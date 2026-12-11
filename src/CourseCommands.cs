using System;
using System.Collections.Generic;
using System.Linq;
using Game;
using Game.City;
using Game.Common;
using Game.Net;
using Game.Prefabs;
using Game.Rendering;
using Game.Simulation;
using Game.Tools;
using Newtonsoft.Json.Linq;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;
using Colossal.Mathematics;
using UnityEngine.Scripting;

namespace CitiesIIAgentBridge
{
    // One exact net course, as it will be written to NetCourse before Apply.
    internal sealed class CourseSpec
    {
        internal Entity Prefab;
        internal Bezier4x3 Curve;
        internal ControlPoint StartPoint;
        internal ControlPoint EndPoint;
        internal bool HasStart, HasEnd;
        internal float MaxLength;
        internal int MaxGradePermille = 60; // -1 = no check
        internal float MinRadius;
        internal bool SubElevation = true;
        internal string ForceElevated = "auto";
        internal CompositionFlags Upgrades;
        internal bool Ground;

        // CreationDefinition fields (all optional; create-new keeps them null).
        internal Entity Original, Owner, Attached, SubPrefab;
        internal CreationFlags CreationFlags;
        internal int RandomSeed;
        internal bool HasRandomSeed;
        internal int FixedIndex = -1;
        internal bool HasCourseElevation;
        internal float2 CourseElevation;

        // CoursePos extras.
        internal CoursePosFlags StartExtraFlags, EndExtraFlags;
        internal int StartParentMesh = -1, EndParentMesh = -1;
        internal bool HasStartHeight, HasEndHeight;
        internal float StartHeight, EndHeight;

        // Definition-level buffers/components.
        internal List<SubReplacement> SubReplacements;
        internal bool HasCustomColor;
        internal ColorSet CustomColor;
    }

    // Emits exact NetCourse definitions and lets the game's own Apply pipeline build
    // them. This is the Interchange Architect/PlaceMaker cadence: a tool that owns
    // applyMode, definitions written one frame, Apply the next, no post-Apply curve
    // patching. Straight and curved pieces therefore go through the same path.
    public sealed class BridgeCourseTool : ToolBaseSystem
    {
        public override string toolID => "CitiesIIAgentCourse";

        private string operation;
        private int stage, frames;
        private string pendingError;
        private DateTime deadline;
        private int maxCost;
        private List<CourseSpec> specs = new List<CourseSpec>();
        private HashSet<Entity> before;
        private HashSet<Entity> expectedPrefabs;
        private List<Entity> createdEdges;
        private List<Entity> modifiedEdges;
        private ToolBaseSystem previousTool;

        public override PrefabBase GetPrefab() => null;
        public override bool TrySetPrefab(PrefabBase prefab) => false;

        internal void Begin(List<CourseSpec> courses, int budget, string existing)
        {
            operation = ConstructionAccess.Begin("courses", existing);
            specs = courses;
            maxCost = budget;
            stage = 0; frames = 0;
            pendingError = null;
            deadline = DateTime.UtcNow.AddSeconds(45);
            before = ConstructionAccess.Roads(EntityManager);
            expectedPrefabs = new HashSet<Entity>(courses.Select(c => c.Prefab));
            createdEdges = null;
            modifiedEdges = null;
            previousTool = m_ToolSystem.activeTool;
            applyMode = ApplyMode.Clear;
            m_ToolSystem.activeTool = this;
            ConstructionAccess.Results[operation]["courses"] = courses.Count;
        }

        public override void InitializeRaycast()
        {
            base.InitializeRaycast();
            m_ToolRaycastSystem.typeMask = Game.Common.TypeMask.None;
        }

        protected override void OnStopRunning()
        {
            if (operation != null)
            {
                ConstructionAccess.Finish(operation, "interrupted", "active_tool_changed");
                operation = null;
            }
            applyMode = ApplyMode.None;
            base.OnStopRunning();
        }

        [Preserve]
        protected override JobHandle OnUpdate(JobHandle inputDependencies)
        {
            if (operation == null) return inputDependencies;
            try
            {
                inputDependencies.Complete();
                if (m_ToolSystem.activeTool != this)
                    throw new InvalidOperationException("interrupted_by_tool_change");
                if (ConstructionAccess.Allowed?.Invoke() != true || DateTime.UtcNow > deadline)
                    throw new InvalidOperationException("construction_stopped_or_timed_out");

                if (stage == 0)
                {
                    // Clear the previous tool's preview, give the game two frames,
                    // then write every course in one frame.
                    applyMode = ApplyMode.Clear;
                    if (++frames < 2) return inputDependencies;
                    Emit();
                    applyMode = ApplyMode.None;
                    stage = 1; frames = 0;
                    ConstructionAccess.Results[operation]["status"] = "validating";
                    return inputDependencies;
                }

                if (stage == 1)
                {
                    applyMode = ApplyMode.None;
                    frames++;
                    int count = TemporaryEdges();
                    if (frames < 4) return inputDependencies;
                    if (count == 0)
                    {
                        if (frames < 90) return inputDependencies;
                        throw new InvalidOperationException("no_temporary_courses");
                    }
                    var errors = ConstructionAccess.Errors(EntityManager);
                    if (errors.Count > 0)
                    {
                        ConstructionAccess.Results[operation]["placementErrors"] = errors;
                        throw new InvalidOperationException("game_rejected_placement");
                    }
                    // ToolBaseSystem.GetAllowApply() also checks the game's
                    // OriginalDeletedSystem, which matters for Upgrade/Delete.
                    if (!GetAllowApply())
                    {
                        if (frames < 30) return inputDependencies;
                        throw new InvalidOperationException("no_valid_course_preview");
                    }
                    int cost = 0;
                    using (var q = EntityManager.CreateEntityQuery(ComponentType.ReadOnly<Temp>()))
                    using (var ts = q.ToComponentDataArray<Temp>(Allocator.Temp))
                        foreach (var t in ts) cost = checked(cost + Math.Max(0, t.m_Cost));
                    ConstructionAccess.Results[operation]["previewCost"] = cost;
                    if (cost > maxCost || cost > World.GetExistingSystemManaged<CitySystem>().moneyAmount)
                        throw new InvalidOperationException("cost_exceeds_budget");
                    ConstructionAccess.Results[operation]["status"] = "applying";
                    applyMode = ApplyMode.Apply;
                    stage = 2; frames = 0;
                    return inputDependencies;
                }

                if (stage == 2)
                {
                    applyMode = ApplyMode.Clear;
                    if (++frames < 4) return inputDependencies;
                    var created = new JArray();
                    createdEdges = new List<Entity>();
                    foreach (var entity in ConstructionAccess.Roads(EntityManager))
                        if (!before.Contains(entity) && EntityManager.HasComponent<PrefabRef>(entity) &&
                            expectedPrefabs.Contains(EntityManager.GetComponentData<PrefabRef>(entity).m_Prefab))
                        {
                            created.Add(new JObject { ["index"] = entity.Index, ["version"] = entity.Version });
                            createdEdges.Add(entity);
                        }
                    ConstructionAccess.Results[operation]["createdRoads"] = created;
                    var modified = new JArray();
                    modifiedEdges = new List<Entity>();
                    foreach (var spec in specs)
                    {
                        if (spec.Original == Entity.Null) continue;
                        Entity original = spec.Original;
                        if (!EntityManager.Exists(original) || EntityManager.HasComponent<Deleted>(original) ||
                            !EntityManager.HasComponent<Edge>(original)) continue;
                        modified.Add(new JObject { ["index"] = original.Index, ["version"] = original.Version });
                        modifiedEdges.Add(original);
                    }
                    if (modified.Count > 0) ConstructionAccess.Results[operation]["updatedRoads"] = modified;
                    if (created.Count == 0 && modified.Count == 0)
                        throw new InvalidOperationException("network_change_not_observed");
                    var changed = new List<Entity>(createdEdges);
                    foreach (var entity in modifiedEdges) if (!changed.Contains(entity)) changed.Add(entity);
                    if (changed.Count > 0)
                        ConstructionAccess.Results[operation]["laneCheck"] = LaneCheck.Evaluate(EntityManager, changed);
                    ConstructionAccess.Results[operation]["status"] = "complete";
                    stage = 3; frames = 0;
                    return inputDependencies;
                }

                if (stage == 3)
                {
                    applyMode = ApplyMode.Clear;
                    if (++frames < 2) return inputDependencies;
                    Finish("complete");
                    return inputDependencies;
                }

                if (stage == 4)
                {
                    applyMode = ApplyMode.Clear;
                    if (++frames < 2) return inputDependencies;
                    Finish("failed", pendingError);
                }
            }
            catch (Exception e)
            {
                ConstructionAccess.AttachDiagnostics(World, operation);
                pendingError = e.Message;
                stage = 4; frames = 0;
                applyMode = ApplyMode.Clear;
            }
            return inputDependencies;
        }

        private int TemporaryEdges()
        {
            using (var q = EntityManager.CreateEntityQuery(ComponentType.ReadOnly<Edge>(), ComponentType.ReadOnly<Temp>()))
                return q.CalculateEntityCount();
        }

        private void Emit()
        {
            var terrain = World.GetExistingSystemManaged<Game.Simulation.TerrainSystem>().GetHeightData();
            var random = new Unity.Mathematics.Random(0x51A9C0DEu);
            foreach (var spec in specs)
            {
                var pieces = Cut(spec);
                for (int i = 0; i < pieces.Count; i++)
                {
                    var curve = pieces[i];
                    bool first = i == 0, last = i == pieces.Count - 1;
                    var start = new CoursePos();
                    var end = new CoursePos();
                    Attach(ref curve, true, spec.StartPoint, first && spec.HasStart, out start);
                    Attach(ref curve, false, spec.EndPoint, last && spec.HasEnd, out end);
                    start.m_Flags |= CoursePosFlags.IsFirst;
                    end.m_Flags |= CoursePosFlags.IsLast;
                    // Apply the force-elevation policy after the endpoints are final.
                    ApplyElevation(ref start, spec, true, curve.a, MathUtils.StartTangent(curve), terrain);
                    ApplyElevation(ref end, spec, false, curve.d, MathUtils.EndTangent(curve), terrain);
                    if (spec.ForceElevated != "never" && !spec.Ground)
                    {
                        float midHeight = MathUtils.Position(curve, 0.5f).y -
                            Game.Simulation.TerrainUtils.SampleHeight(ref terrain, MathUtils.Position(curve, 0.5f));
                        if (midHeight > 0.75f)
                        {
                            start.m_Flags |= CoursePosFlags.ForceElevatedEdge;
                            end.m_Flags |= CoursePosFlags.ForceElevatedEdge;
                        }
                    }
                    // Explicit per-endpoint flags win over the automatic policy.
                    start.m_Flags |= spec.StartExtraFlags;
                    end.m_Flags |= spec.EndExtraFlags;
                    if (spec.FixedIndex >= 0)
                    {
                        start.m_Flags |= CoursePosFlags.IsFixed;
                        end.m_Flags |= CoursePosFlags.IsFixed;
                    }
                    start.m_ParentMesh = spec.StartParentMesh;
                    end.m_ParentMesh = spec.EndParentMesh;
                    if (spec.HasStartHeight) start.m_Elevation = new float2(spec.StartHeight);
                    if (spec.HasEndHeight) end.m_Elevation = new float2(spec.EndHeight);
                    var definition = EntityManager.CreateEntity();
                    EntityManager.AddComponentData(definition, new CreationDefinition
                    {
                        m_Prefab = spec.Prefab,
                        m_SubPrefab = spec.SubPrefab,
                        m_Original = spec.Original,
                        m_Owner = spec.Owner,
                        m_Attached = spec.Attached,
                        m_RandomSeed = spec.HasRandomSeed ? spec.RandomSeed : random.NextInt(),
                        m_Flags = spec.CreationFlags
                    });
                    EntityManager.AddComponent<Updated>(definition);
                    EntityManager.AddComponentData(definition, new NetCourse
                    {
                        m_Curve = curve,
                        m_Length = MathUtils.Length(curve),
                        m_FixedIndex = spec.FixedIndex,
                        m_Elevation = spec.HasCourseElevation ? spec.CourseElevation : float2.zero,
                        m_StartPosition = start,
                        m_EndPosition = end
                    });
                    if (!spec.Upgrades.Equals(default(CompositionFlags)))
                        EntityManager.AddComponentData(definition, new Upgraded { m_Flags = spec.Upgrades });
                    if (spec.SubReplacements != null && spec.SubReplacements.Count > 0)
                    {
                        var buffer = EntityManager.AddBuffer<SubReplacement>(definition);
                        foreach (var replacement in spec.SubReplacements) buffer.Add(replacement);
                    }
                    if (spec.HasCustomColor)
                        EntityManager.AddComponentData(definition, new ColorVariationDefinition { m_ColorSet = spec.CustomColor });
                }
            }
        }

        private static List<Bezier4x3> Cut(CourseSpec spec)
        {
            var result = new List<Bezier4x3>();
            float length = MathUtils.Length(spec.Curve);
            if (spec.MaxLength <= 0f || length <= spec.MaxLength || length < 1f)
            {
                result.Add(spec.Curve);
                return result;
            }
            int count = Math.Max(1, (int)math.ceil(length / spec.MaxLength));
            for (int i = 0; i < count; i++)
            {
                float t0 = i / (float)count, t1 = (i + 1) / (float)count;
                result.Add(MathUtils.Cut(spec.Curve, new float2(t0, t1)));
            }
            return result;
        }

        private void Attach(ref Bezier4x3 curve, bool atStart, ControlPoint point, bool hasPoint, out CoursePos pos)
        {
            pos = new CoursePos { m_Entity = Entity.Null, m_ParentMesh = -1, m_SplitPosition = 0f };
            float3 endpoint = atStart ? curve.a : curve.d;
            float3 target = endpoint;
            if (hasPoint)
            {
                Entity entity = point.m_OriginalEntity;
                if (entity != Entity.Null && EntityManager.HasComponent<Game.Net.Node>(entity))
                {
                    target = EntityManager.GetComponentData<Game.Net.Node>(entity).m_Position;
                    pos.m_Entity = entity;
                }
                else if (entity != Entity.Null && EntityManager.HasComponent<Game.Net.Edge>(entity) &&
                    EntityManager.HasComponent<Game.Net.Curve>(entity))
                {
                    var road = EntityManager.GetComponentData<Game.Net.Curve>(entity).m_Bezier;
                    float t = math.clamp(point.m_CurvePosition, 0f, 1f);
                    target = MathUtils.Position(road, t);
                    pos.m_Entity = entity;
                    pos.m_SplitPosition = t;
                }
                else if (entity == Entity.Null)
                {
                    // A free start/end is an authoritative endpoint just like
                    // curve.a/curve.d. Move the curve if it was not exact.
                    target = point.m_Position;
                }
            }
            pos.m_Position = target;
            if (math.distance(target, endpoint) > 0.001f)
            {
                float3 delta = target - endpoint;
                if (atStart) { curve.a = target; curve.b += delta; }
                else { curve.d = target; curve.c += delta; }
            }
            pos.m_Rotation = NetUtils.GetNodeRotation(atStart ? MathUtils.StartTangent(curve) : MathUtils.EndTangent(curve));
            pos.m_CourseDelta = atStart ? 0f : 1f;
            pos.m_Flags = CoursePosFlags.IsLeft | CoursePosFlags.IsRight;
        }

        private static void ApplyElevation(ref CoursePos pos, CourseSpec spec, bool atStart, float3 point, float3 tangent, TerrainHeightData terrain)
        {
            float height = atStart && spec.HasStartHeight ? spec.StartHeight
                : !atStart && spec.HasEndHeight ? spec.EndHeight
                : point.y - Game.Simulation.TerrainUtils.SampleHeight(ref terrain, point);
            // Negative values are valid: they select Side.Lowered / Tunnel in
            // NetCompositionHelpers.GetElevationFlags. Do not clamp to zero.
            pos.m_Elevation = new float2(height);
            if (spec.ForceElevated == "always" || (spec.ForceElevated == "auto" && height > 0.75f && !spec.Ground))
                pos.m_Flags |= CoursePosFlags.ForceElevatedNode;
            else if (spec.ForceElevated == "never" || spec.Ground)
                pos.m_Flags &= ~CoursePosFlags.ForceElevatedNode;
        }

        private void Finish(string status, string error = null)
        {
            applyMode = ApplyMode.None;
            var tool = m_ToolSystem;
            string id = operation;
            operation = null;
            ConstructionAccess.Finish(id, status, error);
            if (tool.activeTool == this)
                tool.activeTool = previousTool != null && previousTool != this && previousTool.World == World
                    ? previousTool : m_DefaultToolSystem;
        }
    }

    public sealed partial class Mod
    {
        private static void SnapCourseEndpoint(EntityManager em, ref Bezier4x3 curve, bool atStart, ControlPoint point)
        {
            float3 endpoint = atStart ? curve.a : curve.d;
            float3 target = endpoint;
            Entity entity = point.m_OriginalEntity;
            if (entity == Entity.Null)
            {
                target = point.m_Position;
            }
            else if (em.HasComponent<Game.Net.Node>(entity))
            {
                target = em.GetComponentData<Game.Net.Node>(entity).m_Position;
            }
            else if (em.HasComponent<Game.Net.Edge>(entity) && em.HasComponent<Game.Net.Curve>(entity))
            {
                var road = em.GetComponentData<Game.Net.Curve>(entity).m_Bezier;
                target = MathUtils.Position(road, math.clamp(point.m_CurvePosition, 0f, 1f));
            }
            if (math.distance(target, endpoint) <= 0.001f) return;
            float3 delta = target - endpoint;
            if (atStart) { curve.a = target; curve.b += delta; }
            else { curve.d = target; curve.c += delta; }
        }

        private static void RequireCourseEndpoint(World w, ControlPoint point, string name)
        {
            if (point.m_OriginalEntity == Entity.Null) return;
            var em = w.EntityManager;
            if (!em.HasComponent<Game.Net.Node>(point.m_OriginalEntity) &&
                !em.HasComponent<Game.Net.Edge>(point.m_OriginalEntity))
                throw new ArgumentException(name + "_must_be_node_or_edge");
        }

        private static T ParseEnum<T>(JToken token, T fallback) where T : struct, Enum
        {
            if (token == null) return fallback;
            if (token.Type == JTokenType.Integer) return (T)Enum.ToObject(typeof(T), (int)token);
            string text = (string)token;
            if (!Enum.TryParse(text, true, out T value))
                throw new ArgumentException("invalid_" + typeof(T).Name + ": " + text);
            return value;
        }

        private static T ParseFlags<T>(JToken token) where T : struct, Enum
        {
            if (token == null) return default;
            try
            {
                uint value = 0;
                if (token is JArray array)
                {
                    foreach (var item in array)
                    {
                        if (item.Type == JTokenType.Integer) value |= (uint)(int)item;
                        else value |= Convert.ToUInt32(Enum.Parse(typeof(T), (string)item, true));
                    }
                }
                else if (token.Type == JTokenType.Integer) value = (uint)(int)token;
                else value = Convert.ToUInt32(Enum.Parse(typeof(T), (string)token, true));
                return (T)Enum.ToObject(typeof(T), unchecked((int)value));
            }
            catch (Exception)
            {
                throw new ArgumentException("invalid_" + typeof(T).Name + "_flag: " + token.ToString());
            }
        }

        private static Entity ParseEntity(World w, JToken token, string name, bool required)
        {
            if (token == null)
            {
                if (required) throw new ArgumentException(name + "_required");
                return Entity.Null;
            }
            if (!(token is JObject row)) throw new ArgumentException(name + "_must_be_object");
            var entity = new Entity { Index = RequiredInt(row, "index"), Version = RequiredInt(row, "version") };
            if (!w.EntityManager.Exists(entity) || w.EntityManager.HasComponent<Game.Common.Deleted>(entity))
                throw new ArgumentException(name + "_stale_entity");
            return entity;
        }

        private static UnityEngine.Color CheckColor(UnityEngine.Color color)
        {
            var values = new[] { color.r, color.g, color.b, color.a };
            foreach (float value in values)
            {
                if (float.IsNaN(value) || float.IsInfinity(value) || value < 0f || value > 1f)
                    throw new ArgumentException("color_channel_must_be_0_to_1");
            }
            return color;
        }

        private static UnityEngine.Color ParseColor(JToken token, UnityEngine.Color fallback)
        {
            if (token == null) return fallback;
            if (token is JArray array)
            {
                if (array.Count < 3 || array.Count > 4) throw new ArgumentException("color_array_must_be_rgb_or_rgba");
                return CheckColor(new UnityEngine.Color(
                    (float)array[0], (float)array[1], (float)array[2],
                    array.Count == 4 ? (float)array[3] : 1f));
            }
            if (token is JObject row)
            {
                ValidateKeys(row, ColorKeys, "color");
                return CheckColor(new UnityEngine.Color(
                    RequiredFloat(row, "r"), RequiredFloat(row, "g"), RequiredFloat(row, "b"),
                    row["a"] == null ? 1f : RequiredFloat(row, "a")));
            }
            throw new ArgumentException("color_must_be_array_or_object");
        }

        private static float2 ParseFloat2(JToken token, string name)
        {
            if (token is JArray array && array.Count == 2)
                return new float2((float)array[0], (float)array[1]);
            if (token is JObject row)
                return new float2(RequiredFloat(row, "x"), RequiredFloat(row, "y"));
            throw new ArgumentException(name + "_must_be_2_numbers");
        }

        private static ColorSet ParseColorSet(JToken token)
        {
            if (!(token is JObject row)) throw new ArgumentException("customColor_must_be_object");
            ValidateKeys(row, ColorSetKeys, "customColor");
            var color = default(ColorSet);
            color.m_Channel0 = ParseColor(row["channel0"], color.m_Channel0);
            color.m_Channel1 = ParseColor(row["channel1"], color.m_Channel1);
            color.m_Channel2 = ParseColor(row["channel2"], color.m_Channel2);
            return color;
        }

        private static void AddComposition(JToken token, ref CompositionFlags flags)
        {
            if (token == null) return;
            if (!(token is JObject row)) throw new ArgumentException("upgradeFlags_must_be_object");
            ValidateKeys(row, UpgradeKeys, "upgradeFlags");
            flags.m_General |= ParseFlags<CompositionFlags.General>(row["general"]);
            flags.m_Left |= ParseFlags<CompositionFlags.Side>(row["left"]);
            flags.m_Right |= ParseFlags<CompositionFlags.Side>(row["right"]);
        }

        private static List<SubReplacement> ParseSubReplacements(World w, JToken token)
        {
            if (token == null) return null;
            if (!(token is JArray array)) throw new ArgumentException("subReplacements_must_be_array");
            if (array.Count > 64) throw new ArgumentException("subReplacements_must_be_0_to_64");
            var result = new List<SubReplacement>();
            foreach (var item in array)
            {
                if (!(item is JObject row)) throw new ArgumentException("subReplacement_must_be_object");
                ValidateKeys(row, SubReplacementKeys, "subReplacement");
                result.Add(new SubReplacement
                {
                    m_Type = ParseEnum(row["type"], Game.Net.SubReplacementType.Tree),
                    m_Side = ParseEnum(row["side"], Game.Net.SubReplacementSide.Middle),
                    m_Prefab = ParseEntity(w, row["prefab"], "subReplacement.prefab", true),
                    m_AgeMask = ParseFlags<Game.Tools.AgeMask>(row["ageMask"])
                });
            }
            return result;
        }

        private static void CheckCourseGeometry(CourseSpec spec, NetGeometryData geometry, TerrainHeightData terrainData)
        {
            float length = MathUtils.Length(spec.Curve);
            if (length < 8f || length > 2000f) throw new ArgumentException("course_length_must_be_8_to_2000_metres");
            if (spec.MaxGradePermille >= 0)
            {
                const int samples = 32;
                float3 previous = MathUtils.Position(spec.Curve, 0f);
                for (int i = 1; i <= samples; i++)
                {
                    float3 point = MathUtils.Position(spec.Curve, i / (float)samples);
                    float run = math.distance(previous.xz, point.xz);
                    if (run > 0.01f && math.abs(point.y - previous.y) / run * 1000f > spec.MaxGradePermille)
                        throw new ArgumentException("course_grade_exceeds_limit");
                    previous = point;
                }
            }
            if (spec.MinRadius > 0f)
            {
                var curve = new Game.Net.Curve { m_Bezier = spec.Curve, m_Length = length };
                float curviness = NetUtils.CalculateCurviness(curve, geometry.m_DefaultWidth);
                if (curviness > 1e-6f && 1f / curviness < spec.MinRadius)
                    throw new ArgumentException("course_radius_below_minRadius");
            }
        }

        private static readonly HashSet<string> CourseTopKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "courses", "maxCost", "stopOnFailure"
        };

        private static readonly HashSet<string> CourseKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "prefabIndex", "prefabVersion", "curve", "start", "end", "composition", "upgradeFlags",
            "forceElevated", "flags", "startFlags", "endFlags", "freeHeight", "startHeight", "endHeight",
            "startParentMesh", "endParentMesh", "fixedIndex", "courseElevation", "courseMaxLength",
            "subElevation", "maxGrade", "minRadius", "creationFlags", "original", "owner", "attached",
            "subPrefab", "upgrade", "randomSeed", "subReplacements", "customColor"
        };

        private static readonly HashSet<string> CoursePointKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "x", "y", "z", "index", "version", "curvePosition"
        };

        private static readonly HashSet<string> SubReplacementKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "type", "side", "prefab", "ageMask"
        };

        private static readonly HashSet<string> ColorKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "r", "g", "b", "a"
        };

        private static readonly HashSet<string> ColorSetKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "channel0", "channel1", "channel2"
        };

        private static readonly HashSet<string> UpgradeKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "general", "left", "right"
        };

        private static bool? OptionalBool(JObject row, string key)
        {
            if (row[key] == null) return null;
            if (row[key].Type != JTokenType.Boolean) throw new ArgumentException(key + "_must_be_boolean");
            return (bool)row[key];
        }

        private static void ValidateKeys(JObject row, HashSet<string> allowed, string where)
        {
            foreach (var property in row.Properties())
                if (!allowed.Contains(property.Name))
                    throw new ArgumentException(where + "_unknown_field: " + property.Name);
        }

        private static JObject CourseSchema()
        {
            JObject Field(string type, bool required = false, object min = null, object max = null, string note = null)
            {
                var row = new JObject { ["type"] = type, ["required"] = required };
                if (min != null) row["min"] = JToken.FromObject(min);
                if (max != null) row["max"] = JToken.FromObject(max);
                if (note != null) row["note"] = note;
                return row;
            }
            return new JObject
            {
                ["command"] = "build_courses",
                ["version"] = "1",
                ["topLevel"] = new JObject
                {
                    ["courses"] = Field("array", true, 1, 500, "course objects"),
                    ["maxCost"] = Field("int", true, 1, int.MaxValue),
                    ["stopOnFailure"] = Field("bool", false, null, null, "only true is supported; the batch is a single Apply")
                },
                ["course"] = new JObject
                {
                    ["prefabIndex"] = Field("int", true),
                    ["prefabVersion"] = Field("int", true),
                    ["curve"] = Field("array[4]", true, null, null, "{x,y,z} control points, world units"),
                    ["start"] = Field("endpoint", false),
                    ["end"] = Field("endpoint", false),
                    ["composition"] = Field("enum", false, null, null, "auto|ground|elevated|embankment|retaining|quay|tunnel"),
                    ["upgradeFlags"] = Field("object", false, null, null, "{general:[],left:[],right:[]}"),
                    ["forceElevated"] = Field("enum", false, null, null, "auto|always|never"),
                    ["flags"] = Field("array<CoursePosFlags>", false),
                    ["startFlags"] = Field("array<CoursePosFlags>", false),
                    ["endFlags"] = Field("array<CoursePosFlags>", false),
                    ["freeHeight"] = Field("bool", false),
                    ["startHeight"] = Field("float", false, -1000.0, 1000.0, "height above terrain"),
                    ["endHeight"] = Field("float", false, -1000.0, 1000.0, "height above terrain"),
                    ["startParentMesh"] = Field("int", false, -1, 10000),
                    ["endParentMesh"] = Field("int", false, -1, 10000),
                    ["fixedIndex"] = Field("int", false, -1, 10000, "requires FixedNetElement on the prefab"),
                    ["courseElevation"] = Field("float2", false, -1000.0, 1000.0, "NetCourse.m_Elevation"),
                    ["courseMaxLength"] = Field("float", false, 0.0, 1000.0, "level decks only"),
                    ["subElevation"] = Field("bool", false, null, null, "default true"),
                    ["maxGrade"] = Field("float", false, -1.0, 1.0, "fraction; -1 disables; default 0.06"),
                    ["minRadius"] = Field("float", false, 0.0, 10000.0, "metres; 0 disables"),
                    ["creationFlags"] = Field("array<CreationFlags>", false),
                    ["original"] = Field("entity", false),
                    ["owner"] = Field("entity", false),
                    ["attached"] = Field("entity", false),
                    ["subPrefab"] = Field("entity", false),
                    ["upgrade"] = Field("bool", false),
                    ["randomSeed"] = Field("int", false),
                    ["subReplacements"] = Field("array", false, 0, 64, "{type,side,prefab,ageMask}"),
                    ["customColor"] = Field("object", false, null, null, "{channel0:[r,g,b,a],...}")
                },
                ["endpoint"] = new JObject
                {
                    ["index"] = Field("int", false),
                    ["version"] = Field("int", false),
                    ["curvePosition"] = Field("float", false, 0.0, 1.0, "required when index is an edge"),
                    ["x"] = Field("float", false),
                    ["y"] = Field("float", false),
                    ["z"] = Field("float", false)
                },
                ["enums"] = new JObject
                {
                    ["CoursePosFlags"] = new JArray("IsFirst", "IsLast", "HalfAlign", "IsParallel", "IsRight", "IsLeft", "IsFixed", "FreeHeight", "LeftTransition", "RightTransition", "ForceElevatedNode", "ForceElevatedEdge", "DisableMerge", "IsGrid", "DontCreate"),
                    ["CreationFlags"] = new JArray("Permanent", "Select", "Delete", "Attach", "Upgrade", "Relocate", "Invert", "Align", "Hidden", "Parent", "Dragging", "Recreate", "Optional", "Lowered", "Native", "Construction", "SubElevation", "Duplicate", "Repair", "Stamping"),
                    ["SubReplacementType"] = new JArray("None", "Tree"),
                    ["SubReplacementSide"] = new JArray("Left", "Middle", "Right"),
                    ["AgeMask"] = new JArray("Sapling", "Young", "Mature", "Elderly")
                }
            };
        }

        private JObject StartCourses(JObject args)
        {
            var w = RequireCity();
            CheckBuildTool(w);
            ValidateKeys(args, CourseTopKeys, "request");
            if (OptionalBool(args, "stopOnFailure") == false)
                throw new ArgumentException("stopOnFailure_false_not_supported_single_apply");
            var rows = args["courses"] as JArray;
            if (rows == null || rows.Count < 1 || rows.Count > 500)
                throw new ArgumentException("courses_must_be_1_to_500");
            int budget = RequiredInt(args, "maxCost");
            if (budget < 1) throw new ArgumentException("invalid_budget");
            var specs = new List<CourseSpec>();
            var prefabs = w.GetExistingSystemManaged<PrefabSystem>();
            var terrainData = w.GetExistingSystemManaged<TerrainSystem>().GetHeightData();
            foreach (var token in rows)
            {
                if (!(token is JObject row)) throw new ArgumentException("course_must_be_object");
                ValidateKeys(row, CourseKeys, "course");
                var prefab = BuildPrefab<NetPrefab>(w, row);
                Entity prefabEntity = prefabs.GetEntity(prefab);
                if (!w.EntityManager.HasComponent<NetGeometryData>(prefabEntity))
                    throw new ArgumentException("course_prefab_has_no_net_geometry");
                var cv = row["curve"] as JArray;
                if (cv == null || cv.Count != 4) throw new ArgumentException("course_curve_must_have_4_points");
                var pts = new float3[4];
                for (int i = 0; i < 4; i++)
                {
                    if (!(cv[i] is JObject point)) throw new ArgumentException("curve_point_must_be_object");
                    ValidateKeys(point, CoursePointKeys, "curve");
                    pts[i] = BuildPoint(w, point).m_Position;
                }
                var geometry = w.EntityManager.GetComponentData<NetGeometryData>(prefabEntity);
                float maxGrade = row["maxGrade"] == null ? 0.06f : RequiredFloat(row, "maxGrade");
                if (maxGrade < -1f || maxGrade > 1f) throw new ArgumentException("maxGrade_must_be_-1_to_1");
                var spec = new CourseSpec
                {
                    Prefab = prefabEntity,
                    Curve = new Bezier4x3(pts[0], pts[1], pts[2], pts[3]),
                    MaxLength = row["courseMaxLength"] == null ? 0f : RequiredFloat(row, "courseMaxLength"),
                    MaxGradePermille = maxGrade < 0f ? -1 : (int)Math.Round(maxGrade * 1000f),
                    MinRadius = row["minRadius"] == null ? 0f : RequiredFloat(row, "minRadius"),
                    SubElevation = OptionalBool(row, "subElevation") != false,
                    ForceElevated = (string)row["forceElevated"] ?? "auto",
                    Original = ParseEntity(w, row["original"], "original", false),
                    Owner = ParseEntity(w, row["owner"], "owner", false),
                    Attached = ParseEntity(w, row["attached"], "attached", false),
                    SubPrefab = ParseEntity(w, row["subPrefab"], "subPrefab", false),
                    FixedIndex = row["fixedIndex"] == null ? -1 : RequiredInt(row, "fixedIndex"),
                    StartParentMesh = row["startParentMesh"] == null ? -1 : RequiredInt(row, "startParentMesh"),
                    EndParentMesh = row["endParentMesh"] == null ? -1 : RequiredInt(row, "endParentMesh"),
                    StartExtraFlags = ParseFlags<CoursePosFlags>(row["startFlags"]),
                    EndExtraFlags = ParseFlags<CoursePosFlags>(row["endFlags"]),
                    SubReplacements = ParseSubReplacements(w, row["subReplacements"])
                };
                spec.StartExtraFlags |= ParseFlags<CoursePosFlags>(row["flags"]);
                spec.EndExtraFlags |= ParseFlags<CoursePosFlags>(row["flags"]);
                if (OptionalBool(row, "freeHeight") == true)
                {
                    spec.StartExtraFlags |= CoursePosFlags.FreeHeight;
                    spec.EndExtraFlags |= CoursePosFlags.FreeHeight;
                }
                if (row["startHeight"] != null)
                {
                    spec.HasStartHeight = true;
                    spec.StartHeight = RequiredFloat(row, "startHeight");
                }
                if (row["endHeight"] != null)
                {
                    spec.HasEndHeight = true;
                    spec.EndHeight = RequiredFloat(row, "endHeight");
                }
                if (row["randomSeed"] != null)
                {
                    spec.HasRandomSeed = true;
                    spec.RandomSeed = RequiredInt(row, "randomSeed");
                }
                if (row["courseElevation"] != null)
                {
                    spec.HasCourseElevation = true;
                    spec.CourseElevation = ParseFloat2(row["courseElevation"], "courseElevation");
                    if (math.any(math.abs(spec.CourseElevation) > 1000f))
                        throw new ArgumentException("courseElevation_out_of_range");
                }
                if (row["customColor"] != null)
                {
                    spec.HasCustomColor = true;
                    spec.CustomColor = ParseColorSet(row["customColor"]);
                }
                spec.CreationFlags = ParseFlags<CreationFlags>(row["creationFlags"]);
                if (row["creationFlags"] == null)
                {
                    spec.CreationFlags = spec.SubElevation ? CreationFlags.SubElevation : default;
                    if (spec.Original != Entity.Null && OptionalBool(row, "upgrade") != false)
                        spec.CreationFlags |= CreationFlags.Upgrade;
                }
                else if (OptionalBool(row, "subElevation") != false)
                {
                    spec.CreationFlags |= CreationFlags.SubElevation;
                }
                if (OptionalBool(row, "upgrade") == true) spec.CreationFlags |= CreationFlags.Upgrade;
                if ((spec.CreationFlags & (CreationFlags.Upgrade | CreationFlags.Delete)) != 0 &&
                    spec.Original == Entity.Null)
                    throw new ArgumentException("upgrade_or_delete_requires_original");
                if (spec.Original != Entity.Null && !w.EntityManager.HasComponent<Game.Net.Edge>(spec.Original))
                    throw new ArgumentException("original_must_be_edge");
                if (spec.FixedIndex >= 0)
                {
                    if (!w.EntityManager.HasBuffer<Game.Prefabs.FixedNetElement>(prefabEntity))
                        throw new ArgumentException("fixedIndex_requires_fixed_net_element");
                    var fixedElements = w.EntityManager.GetBuffer<Game.Prefabs.FixedNetElement>(prefabEntity, true);
                    if (spec.FixedIndex >= fixedElements.Length)
                        throw new ArgumentException("fixedIndex_out_of_prefab_range");
                }
                if (spec.ForceElevated != "auto" && spec.ForceElevated != "always" && spec.ForceElevated != "never")
                    throw new ArgumentException("forceElevated_must_be_auto_always_never");
                if (spec.MaxLength < 0 || spec.MaxLength > 1000) throw new ArgumentException("courseMaxLength_out_of_range");
                if (spec.MinRadius < 0 || spec.MinRadius > 10000) throw new ArgumentException("minRadius_out_of_range");
                if (spec.FixedIndex < -1 || spec.FixedIndex > 10000) throw new ArgumentException("fixedIndex_out_of_range");
                if (spec.StartParentMesh < -1 || spec.StartParentMesh > 10000) throw new ArgumentException("startParentMesh_out_of_range");
                if (spec.EndParentMesh < -1 || spec.EndParentMesh > 10000) throw new ArgumentException("endParentMesh_out_of_range");
                if (spec.HasStartHeight && (spec.StartHeight < -1000f || spec.StartHeight > 1000f))
                    throw new ArgumentException("startHeight_out_of_range");
                if (spec.HasEndHeight && (spec.EndHeight < -1000f || spec.EndHeight > 1000f))
                    throw new ArgumentException("endHeight_out_of_range");
                if (row["start"] is JObject start)
                {
                    ValidateKeys(start, CoursePointKeys, "start");
                    spec.StartPoint = BuildPoint(w, start);
                    RequireCourseEndpoint(w, spec.StartPoint, "start");
                    spec.HasStart = true;
                }
                if (row["end"] is JObject end)
                {
                    ValidateKeys(end, CoursePointKeys, "end");
                    spec.EndPoint = BuildPoint(w, end);
                    RequireCourseEndpoint(w, spec.EndPoint, "end");
                    spec.HasEnd = true;
                }
                // Resolve attached endpoints before validation: the node/edge
                // position, not the raw curve control point, is authoritative.
                if (spec.HasStart) SnapCourseEndpoint(w.EntityManager, ref spec.Curve, true, spec.StartPoint);
                if (spec.HasEnd) SnapCourseEndpoint(w.EntityManager, ref spec.Curve, false, spec.EndPoint);
                string composition = (string)row["composition"] ?? "auto";
                switch (composition)
                {
                    case "auto":
                    case "ground":
                        spec.Ground = composition == "ground";
                        break;
                    case "elevated":
                        spec.Upgrades.m_General |= CompositionFlags.General.Elevated;
                        break;
                    case "embankment":
                    case "quay":
                        spec.Upgrades.m_Left |= CompositionFlags.Side.Raised;
                        spec.Upgrades.m_Right |= CompositionFlags.Side.Raised;
                        break;
                    case "retaining":
                        spec.Upgrades.m_Left |= CompositionFlags.Side.Lowered;
                        spec.Upgrades.m_Right |= CompositionFlags.Side.Lowered;
                        break;
                    case "tunnel":
                        spec.Upgrades.m_General |= CompositionFlags.General.Tunnel;
                        break;
                    default:
                        throw new ArgumentException("composition_must_be_auto_ground_elevated_retaining_embankment_quay_tunnel");
                }
                AddComposition(row["upgradeFlags"], ref spec.Upgrades);
                float heightA = spec.Curve.a.y - Game.Simulation.TerrainUtils.SampleHeight(ref terrainData, spec.Curve.a);
                float heightD = spec.Curve.d.y - Game.Simulation.TerrainUtils.SampleHeight(ref terrainData, spec.Curve.d);
                float minHeight = math.min(heightA, heightD);
                float maxHeight = math.max(heightA, heightD);
                if (spec.MaxLength > 0f)
                {
                    if (math.abs(spec.Curve.a.y - spec.Curve.d.y) > 0.1f || minHeight < geometry.m_ElevationLimit * 2f)
                        throw new ArgumentException("courseMaxLength_only_for_level_decks");
                    if (spec.FixedIndex >= 0) throw new ArgumentException("courseMaxLength_cannot_combine_with_fixedIndex");
                    if (spec.HasStartHeight || spec.HasEndHeight)
                        throw new ArgumentException("courseMaxLength_cannot_combine_with_explicit_heights");
                    if (spec.HasCourseElevation)
                        throw new ArgumentException("courseMaxLength_cannot_combine_with_courseElevation");
                }
                if (composition == "elevated" && minHeight < geometry.m_ElevationLimit * 2f &&
                    maxHeight >= geometry.m_ElevationLimit * 2f)
                    throw new ArgumentException("elevated_course_crosses_bridge_threshold_use_auto_or_split");
                CheckCourseGeometry(spec, geometry, terrainData);
                specs.Add(spec);
            }
            var tool = w.GetExistingSystemManaged<BridgeCourseTool>();
            ConstructionAccess.PendingRequest = args;
            tool.Begin(specs, budget, null);
            return ConstructionAccess.Status(ConstructionAccess.Active);
        }

    }
}
