using System;
using System.Collections.Generic;
using System.Reflection;
using Game;
using Game.City;
using Game.Simulation;
using Game.Common;
using Game.Net;
using Game.Prefabs;
using Game.Tools;
using Game.Zones;
using Newtonsoft.Json.Linq;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;
using Colossal.Collections;
using Colossal.Mathematics;

namespace CitiesIIAgentBridge
{
    internal static class ConstructionAccess
    {
        internal static Func<bool> Allowed;
        internal static Dictionary<string, JObject> Results = new Dictionary<string, JObject>();
        internal static string Active;
        internal static JObject PendingRequest;
        internal static string Begin(string kind, string existing = null)
        {
            if (existing != null)
            {
                if (!Results.TryGetValue(existing, out var job)) throw new ArgumentException("operation_not_found");
                if (Active != null && Active != existing) throw new InvalidOperationException("construction_busy");
                Active = existing;
                job["status"] = "running";
                return existing;
            }
            if (Active != null) throw new InvalidOperationException("construction_busy");
            string id = Guid.NewGuid().ToString("N");
            Results[id] = new JObject { ["id"] = id, ["kind"] = kind, ["status"] = "queued" };
            if (PendingRequest != null) Results[id]["request"] = PendingRequest.DeepClone();
            Active = id;
            return id;
        }
        internal static Action<string, string> OnFinish;
        internal static JObject Status(string id) => id != null && Results.TryGetValue(id, out var r) ? (JObject)r.DeepClone() : throw new ArgumentException("operation_not_found");
        internal static void Finish(string id, string status, string error = null)
        {
            Results[id]["status"] = status;
            if (error != null) Results[id]["error"] = error;
            if(Active == id) Active = null;
            try { OnFinish?.Invoke(id, status); } catch { }
        }
        internal static object Call(Type type, object target, string name, params object[] args)
        {
            var m = type.GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic, null, Array.ConvertAll(args, a => a.GetType()), null);
            if (m == null) throw new MissingMethodException(type.FullName, name);
            try { return m.Invoke(target, args); } catch (TargetInvocationException e) { throw e.InnerException ?? e; }
        }
        internal static void Field(Type type, object target, string name, object value) => type.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic).SetValue(target, value);
        internal static T Read<T>(Type type, object target, string name) => (T)type.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic).GetValue(target);
        internal static JArray Errors(EntityManager em)
        {
            var result = new JArray();
            using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<Game.Tools.Error>()))
            using (var entities = q.ToEntityArray(Allocator.Temp))
                foreach (var entity in entities)
                {
                    var row = NativeBuild.Id(entity);
                    if(em.HasComponent<PrefabRef>(entity))row["prefab"]=NativeBuild.Id(em.GetComponentData<PrefabRef>(entity).m_Prefab);
                    if(em.HasComponent<Temp>(entity)){var t=em.GetComponentData<Temp>(entity);row["original"]=NativeBuild.Id(t.m_Original);row["flags"]=t.m_Flags.ToString();row["cost"]=t.m_Cost;row["curvePosition"]=t.m_CurvePosition;}
                    if(em.HasComponent<Game.Objects.Transform>(entity)){var p=em.GetComponentData<Game.Objects.Transform>(entity).m_Position;row["position"]=new JObject{["x"]=p.x,["y"]=p.y,["z"]=p.z};}
                    row["components"] = ComponentNames(em, entity);
                    result.Add(row);
                }
            return result;
        }

        internal static JArray ComponentNames(EntityManager em, Entity entity)
        {
            var names = new JArray();
            using (var types = em.GetComponentTypes(entity, Allocator.Temp))
                foreach (var type in types) names.Add(type.GetManagedType()?.FullName ?? type.ToString());
            return names;
        }

        internal static void AttachDiagnostics(World w, string id)
        {
            if (id == null || !Results.ContainsKey(id)) return;
            try { Results[id]["diagnostics"] = Diagnose(w, id); } catch (Exception e) { Results[id]["diagnosticsError"] = e.Message; }
        }

        internal static JObject Diagnose(World w, string id)
        {
            var em = w.EntityManager;
            var result = new JObject();
            var tool = w.GetExistingSystemManaged<Game.Tools.ToolSystem>();
            result["tool"] = new JObject
            {
                ["active"] = tool.activeTool?.toolID,
                ["applyMode"] = tool.applyMode.ToString(),
                ["ignoreErrors"] = tool.ignoreErrors,
                ["frame"] = UnityEngine.Time.frameCount
            };
            if (Results.TryGetValue(id, out var op) && op["request"] != null) result["request"] = op["request"].DeepClone();
            result["errors"] = Errors(em);
            var temps = new JArray();
            int tempCount = 0;
            using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<Temp>()))
            using (var entities = q.ToEntityArray(Allocator.Temp))
                foreach (var entity in entities)
                {
                    tempCount++;
                    if (temps.Count >= 500) continue;
                    var temp = em.GetComponentData<Temp>(entity);
                    var row = NativeBuild.Id(entity);
                    row["flags"] = temp.m_Flags.ToString();
                    row["cost"] = temp.m_Cost;
                    row["original"] = NativeBuild.Id(temp.m_Original);
                    row["components"] = ComponentNames(em, entity);
                    if (em.HasComponent<PrefabRef>(entity)) row["prefab"] = NativeBuild.Id(em.GetComponentData<PrefabRef>(entity).m_Prefab);
                    if (em.HasComponent<Game.Objects.Transform>(entity)) row["position"] = Vector(em.GetComponentData<Game.Objects.Transform>(entity).m_Position);
                    if (em.HasComponent<Game.Tools.NetCourse>(entity))
                    {
                        var c = em.GetComponentData<Game.Tools.NetCourse>(entity);
                        row["course"] = new JObject
                        {
                            ["curve"] = new JArray(Vector(c.m_Curve.a), Vector(c.m_Curve.b), Vector(c.m_Curve.c), Vector(c.m_Curve.d)),
                            ["length"] = c.m_Length,
                            ["elevation"] = new JArray(c.m_Elevation.x, c.m_Elevation.y),
                            ["fixedIndex"] = c.m_FixedIndex,
                            ["start"] = CoursePosRow(c.m_StartPosition),
                            ["end"] = CoursePosRow(c.m_EndPosition)
                        };
                    }
                    if (em.HasComponent<Game.Tools.CreationDefinition>(entity))
                    {
                        var d = em.GetComponentData<Game.Tools.CreationDefinition>(entity);
                        row["definition"] = new JObject
                        {
                            ["prefab"] = NativeBuild.Id(d.m_Prefab),
                            ["subPrefab"] = NativeBuild.Id(d.m_SubPrefab),
                            ["original"] = NativeBuild.Id(d.m_Original),
                            ["owner"] = NativeBuild.Id(d.m_Owner),
                            ["attached"] = NativeBuild.Id(d.m_Attached),
                            ["flags"] = d.m_Flags.ToString(),
                            ["seed"] = d.m_RandomSeed
                        };
                    }
                    if (em.HasComponent<Upgraded>(entity))
                        row["upgraded"] = em.GetComponentData<Upgraded>(entity).m_Flags.ToString();
                    temps.Add(row);
                }
            result["tempCount"] = tempCount;
            result["temps"] = temps;
            var nearby = new JArray();
            var errorPositions = new List<float3>();
            using (var eq = em.CreateEntityQuery(ComponentType.ReadOnly<Game.Tools.Error>()))
            using (var errs = eq.ToEntityArray(Allocator.Temp))
                foreach (var e in errs)
                    if (em.HasComponent<Game.Objects.Transform>(e)) errorPositions.Add(em.GetComponentData<Game.Objects.Transform>(e).m_Position);
            using (var q = em.CreateEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<Game.Net.Edge>(), ComponentType.ReadOnly<Game.Net.Curve>() },
                None = new[] { ComponentType.ReadOnly<Temp>(), ComponentType.ReadOnly<Deleted>() }
            }))
            using (var es = q.ToEntityArray(Allocator.Temp))
                foreach (var e in es)
                {
                    if (nearby.Count >= 100) break;
                    var c = em.GetComponentData<Game.Net.Curve>(e).m_Bezier;
                    float best = float.MaxValue;
                    foreach (var p in errorPositions) best = math.min(best, math.distance(c.a.xz, p.xz));
                    if (best > 120f) continue;
                    var row = NativeBuild.Id(e);
                    row["prefab"] = em.HasComponent<PrefabRef>(e) ? NativeBuild.Id(em.GetComponentData<PrefabRef>(e).m_Prefab) : null;
                    row["curve"] = new JArray(Vector(c.a), Vector(c.b), Vector(c.c), Vector(c.d));
                    row["length"] = em.GetComponentData<Game.Net.Curve>(e).m_Length;
                    nearby.Add(row);
                }
            result["nearbyEdges"] = nearby;
            return result;
        }

        private static JObject Vector(float3 p) => new JObject { ["x"] = p.x, ["y"] = p.y, ["z"] = p.z };

        internal static JObject CoursePosRow(Game.Tools.CoursePos p) => new JObject
        {
            ["entity"] = NativeBuild.Id(p.m_Entity),
            ["position"] = Vector(p.m_Position),
            ["rotation"] = new JArray(p.m_Rotation.value.x, p.m_Rotation.value.y, p.m_Rotation.value.z, p.m_Rotation.value.w),
            ["elevation"] = new JArray(p.m_Elevation.x, p.m_Elevation.y),
            ["delta"] = p.m_CourseDelta,
            ["split"] = p.m_SplitPosition,
            ["flags"] = p.m_Flags.ToString(),
            ["parentMesh"] = p.m_ParentMesh
        };
        internal static HashSet<Entity> Roads(EntityManager em)
        {
            var result = new HashSet<Entity>();
            using (var q = em.CreateEntityQuery(new EntityQueryDesc { All = new[] { ComponentType.ReadOnly<Game.Net.Edge>() }, None = new[] { ComponentType.ReadOnly<Temp>(), ComponentType.ReadOnly<Deleted>() } }))
            using (var es = q.ToEntityArray(Allocator.Temp)) foreach (var e in es) result.Add(e);
            return result;
        }
    }

    // Inherit the game's generated network tool infrastructure; only the input sequence changes.
    public class BridgeRoadTool : NetToolSystem
    {
        public override string toolID => "CitiesIIAgentRoad";
        private string operation;
        private int stage;
        private int frames;
        private ControlPoint start, end;
        internal ControlPoint[] ExtraPoints; internal Mode RequestedMode = Mode.Straight;
        internal float RequestedElevation;
        internal float RequestedElevationStart;
        internal float RequestedElevationEnd;
        internal float RequestedElevationFree;
        internal bool RequestedNoSubElevation;
        internal string RequestedComposition = "auto";
        internal float RequestedBridgeLimit = 4f;
        internal string RequestedPillarPolicy = "auto";
        internal bool RequestedIgnoreSelfOverlap;
        internal bool SuppressLaneCheck;
        internal string ExistingOperation;
        internal bool RequestedForceCourseElevation;
        internal HashSet<Entity> RequestedOwnEdges = new HashSet<Entity>();
        internal bool HasBezier;
        internal Bezier4x3 RequestedBezier;
        internal int RequestedParallelCount;
        internal float RequestedParallelOffset;
        private HashSet<Entity> before;
        private int maxCost;
        internal Entity Replacement;
        private Entity expectedPrefab;
        private List<Entity> createdEdges;
        private DateTime deadline;
        public void Begin(NetPrefab road, ControlPoint a, ControlPoint b, int budget)
        {
            operation = ConstructionAccess.Begin("road", ExistingOperation);
            start = a; end = b; maxCost = budget; stage = 0; frames = 0;
            deadline = DateTime.UtcNow.AddSeconds(20);
            before = ConstructionAccess.Roads(EntityManager);
            Replacement = Entity.Null;
            expectedPrefab = World.GetExistingSystemManaged<PrefabSystem>().GetEntity(road);
            prefab = road; mode = RequestedMode; elevation = RequestedElevationFree;
            parallelCount = RequestedParallelCount; parallelOffset = RequestedParallelOffset;
            World.GetExistingSystemManaged<ToolSystem>().activeTool = this;
        }
        protected override void OnStopRunning()
        {
            if (operation != null) { ConstructionAccess.Finish(operation, "interrupted", "active_tool_changed"); operation = null; }
            base.OnStopRunning();
        }
        protected override JobHandle OnUpdate(JobHandle deps)
        {
            if (operation == null) return deps;
            try
            {
                deps.Complete();
                if (ConstructionAccess.Allowed?.Invoke() != true || DateTime.UtcNow > deadline)
                {
                    ConstructionAccess.Results[operation]["placementErrors"] = ConstructionAccess.Errors(EntityManager);
                    throw new InvalidOperationException("construction_stopped_or_timed_out");
                }
                if (stage == 0)
                {
                    var points = GetControlPoints(out var pointsDeps); pointsDeps.Complete(); points.Clear(); points.Add(start); if (ExtraPoints != null) foreach (var p in ExtraPoints) points.Add(p); points.Add(end);
                    ConstructionAccess.Field(typeof(NetToolSystem), this, "m_Prefab", prefab);
                    applyMode = ApplyMode.Clear;
                    deps = (JobHandle)ConstructionAccess.Call(typeof(NetToolSystem), this, "SnapControlPoints", deps, false);
                    deps = (JobHandle)ConstructionAccess.Call(typeof(NetToolSystem), this, "UpdateCourse", deps, false);
                    ConstructionAccess.Results[operation]["status"] = "validating"; stage = 1; return deps;
                }
                if (stage == 1)
                {
                    applyMode = ApplyMode.None;
                    // Pillars appear a few frames after the deck; judging at frame 4
                    // rejected bridges whose pillar layout was still settling.
                    if (++frames < 12) return deps;
                    if (RequestedNoSubElevation) ClearSubElevation();
                    // Per-course height flags, as PlaceMaker does for its elevated nets:
                    // CoursePos.m_Elevation is height above ground, and the force flags
                    // stop CourseSplitSystem from re-deriving the deck from terrain.
                    if (RequestedForceCourseElevation ||
                        RequestedComposition != "auto" || RequestedPillarPolicy != "auto")
                        ShapeCourses();
                    // A cloned plan builds onto its own earlier edges. The game marks every
                    // temporary Essential, so a piece colliding with our own piece is an
                    // Error; the reference's hand junctions overlap like that. Drop only
                    // those errors, never ones pointing at the surrounding city.
                    if (RequestedIgnoreSelfOverlap)
                    {
                        int dropped = DropSelfOverlapErrors();
                        if (dropped > 0) ConstructionAccess.Results[operation]["selfOverlapErrors"] = dropped;
                    }
                    var errors = ConstructionAccess.Errors(EntityManager);
                    if (errors.Count > 0) { ConstructionAccess.Results[operation]["placementErrors"] = errors; throw new InvalidOperationException("game_rejected_placement"); }
                    if (!GetAllowApply())
                    {
                        if (frames < 30) return deps;
                        ConstructionAccess.Results[operation]["placementErrors"] = ConstructionAccess.Errors(EntityManager);
                        throw new InvalidOperationException("no_valid_road_preview");
                    }
                    int cost = 0;
                    using (var q = EntityManager.CreateEntityQuery(ComponentType.ReadOnly<Temp>()))
                    using (var ts = q.ToComponentDataArray<Temp>(Allocator.Temp)) foreach (var t in ts) cost = checked(cost + Math.Max(0, t.m_Cost));
                    ConstructionAccess.Results[operation]["previewCost"] = cost;
                    if (cost > maxCost || cost > World.GetExistingSystemManaged<CitySystem>().moneyAmount) throw new InvalidOperationException("cost_exceeds_budget");
                    applyMode = ApplyMode.Apply; stage = 2; frames = 0;
                    ConstructionAccess.Results[operation]["status"] = "applying"; return deps;
                }
                if (stage == 2)
                {
                    applyMode = ApplyMode.Clear;
                    if (++frames < 4) return deps;
                    var created = new JArray();
                    var createdEntities = new List<Entity>();
                    foreach (var entity in ConstructionAccess.Roads(EntityManager))
                        if (!before.Contains(entity) && EntityManager.HasComponent<PrefabRef>(entity) && EntityManager.GetComponentData<PrefabRef>(entity).m_Prefab == expectedPrefab)
                        {
                            created.Add(new JObject { ["index"] = entity.Index, ["version"] = entity.Version });
                            createdEntities.Add(entity);
                        }
                    ConstructionAccess.Results[operation]["createdRoads"] = created;
                    bool replaced = Replacement != Entity.Null && EntityManager.Exists(Replacement) && EntityManager.HasComponent<PrefabRef>(Replacement) && EntityManager.GetComponentData<PrefabRef>(Replacement).m_Prefab == expectedPrefab;
                    if (replaced) ConstructionAccess.Results[operation]["upgradedEntity"] = NativeBuild.Id(Replacement);
                    if (created.Count == 0 && !replaced) throw new InvalidOperationException("network_change_not_observed");
                    createdEdges = createdEntities;
                    if (HasBezier && createdEntities.Count > 0)
                    {
                        ApplyBezier(createdEntities);
                        ConstructionAccess.Results[operation]["exactBezier"] = true;
                        stage = 3; frames = 0; return deps;
                    }
                    stage = 4; frames = 0; return deps;
                }
                if (stage == 3)
                {
                    applyMode = ApplyMode.Clear;
                    if (++frames < 4) return deps;
                    stage = 4; frames = 0; return deps;
                }
                if (stage == 4)
                {
                    // Lane entities are generated a few frames after the edges;
                    // judge the build once they are there.
                    applyMode = ApplyMode.Clear;
                    if (++frames < 10) return deps;
                    List<Entity> built = createdEdges != null ? createdEdges : new List<Entity>();
                    if (SuppressLaneCheck)
                    {
                        // A batch runs one lane check over all its pieces at the
                        // end; scanning the city per piece would dominate the run.
                        var made = new JArray();
                        foreach (Entity v in built) made.Add(new JObject { ["index"] = v.Index, ["version"] = v.Version });
                        ConstructionAccess.Results[operation]["createdEdges"] = made;
                    }
                    else
                    {
                        var lanes = built.Count > 0
                            ? LaneCheck.Evaluate(EntityManager, built)
                            : new JObject { ["state"] = "no_new_edges" };
                        ConstructionAccess.Results[operation]["laneCheck"] = lanes;
                    }
                    Finish("complete");
                }
            }
            catch (Exception e) { ConstructionAccess.AttachDiagnostics(World, operation); Finish("failed", e.Message); }
            return deps;
        }
        private void ApplyBezier(List<Entity> edgeEntities)
        {
            var ts = new Dictionary<Entity, float>();
            foreach (Entity edgeEntity in edgeEntities)
            {
                if (!EntityManager.HasComponent<Edge>(edgeEntity) || !EntityManager.HasComponent<Curve>(edgeEntity))
                    continue;
                Edge edge = EntityManager.GetComponentData<Edge>(edgeEntity);
                if (!EntityManager.HasComponent<Node>(edge.m_Start) || !EntityManager.HasComponent<Node>(edge.m_End))
                    continue;
                if (!ts.ContainsKey(edge.m_Start))
                    ts[edge.m_Start] = ClosestT(RequestedBezier,
                        EntityManager.GetComponentData<Node>(edge.m_Start).m_Position);
                if (!ts.ContainsKey(edge.m_End))
                    ts[edge.m_End] = ClosestT(RequestedBezier,
                        EntityManager.GetComponentData<Node>(edge.m_End).m_Position);
            }
            // Put every split node back onto the exact cubic. Intermediate nodes
            // created by the tool sit on the chord, not on the reference curve.
            foreach (var pair in ts)
            {
                if (!EntityManager.HasComponent<Node>(pair.Key)) continue;
                float3 p = MathUtils.Position(RequestedBezier, pair.Value);
                EntityManager.SetComponentData(pair.Key, new Node { m_Position = p });
                Mark(pair.Key);
            }
            foreach (Entity edgeEntity in edgeEntities)
            {
                if (!EntityManager.HasComponent<Edge>(edgeEntity) || !EntityManager.HasComponent<Curve>(edgeEntity))
                    continue;
                Edge edge = EntityManager.GetComponentData<Edge>(edgeEntity);
                if (!ts.ContainsKey(edge.m_Start) || !ts.ContainsKey(edge.m_End)) continue;
                float t0 = ts[edge.m_Start], t1 = ts[edge.m_End];
                if (t1 < t0) { float tmp = t0; t0 = t1; t1 = tmp; }
                if (t1 - t0 < 0.001f) continue;
                Bezier4x3 b = MathUtils.Cut(RequestedBezier, new float2(t0, t1));
                b.a = EntityManager.GetComponentData<Node>(edge.m_Start).m_Position;
                b.d = EntityManager.GetComponentData<Node>(edge.m_End).m_Position;
                EntityManager.SetComponentData(edgeEntity, new Curve { m_Bezier = b, m_Length = MathUtils.Length(b) });
                SetElevation(edgeEntity);
                Mark(edgeEntity);
            }
        }

        // Force the reference's visual form at course level, the way PlaceMaker emits
        // its nets: CoursePos.m_Elevation is height above ground, so the deck keeps the
        // planned height, and ForceElevatedNode/Edge stops CourseSplitSystem from
        // re-deriving it from the terrain. Upgrades (retaining/tunnel) are written on
        // the temp CreationDefinition so CourseSplitSystem copies them onto the edge;
        // writing Upgraded on a finished edge crashed CS2 natively (PlaceMaker, PLT).
        private void ShapeCourses()
        {
            var terrain = World.GetExistingSystemManaged<Game.Simulation.TerrainSystem>().GetHeightData();
            bool elevated = RequestedComposition == "elevated" || RequestedPillarPolicy == "allow";
            bool ground = RequestedComposition == "ground" || RequestedPillarPolicy == "forbid";
            var upgrade = new CompositionFlags();
            if (RequestedComposition == "retaining")
            {
                upgrade.m_Left |= CompositionFlags.Side.Lowered;
                upgrade.m_Right |= CompositionFlags.Side.Lowered;
            }
            else if (RequestedComposition == "tunnel")
            {
                upgrade.m_General |= CompositionFlags.General.Tunnel;
            }
            using (var q = EntityManager.CreateEntityQuery(ComponentType.ReadWrite<NetCourse>(), ComponentType.ReadWrite<CreationDefinition>()))
            using (var es = q.ToEntityArray(Allocator.Temp))
            {
                foreach (var e in es)
                {
                    var def = EntityManager.GetComponentData<CreationDefinition>(e);
                    if (def.m_Prefab != expectedPrefab) continue;
                    var course = EntityManager.GetComponentData<NetCourse>(e);
                    var s = course.m_StartPosition;
                    var t = course.m_EndPosition;
                    if (elevated)
                    {
                        float hs = Math.Max(0f, s.m_Position.y - Game.Simulation.TerrainUtils.SampleHeight(ref terrain, s.m_Position));
                        float he = Math.Max(0f, t.m_Position.y - Game.Simulation.TerrainUtils.SampleHeight(ref terrain, t.m_Position));
                        s.m_Elevation = new float2(hs);
                        t.m_Elevation = new float2(he);
                        if (hs > 0.75f) s.m_Flags |= CoursePosFlags.ForceElevatedNode;
                        if (he > 0.75f) t.m_Flags |= CoursePosFlags.ForceElevatedNode;
                        var mid = MathUtils.Position(course.m_Curve, 0.5f);
                        if (mid.y - Game.Simulation.TerrainUtils.SampleHeight(ref terrain, mid) > 0.75f)
                        {
                            s.m_Flags |= CoursePosFlags.ForceElevatedEdge;
                            t.m_Flags |= CoursePosFlags.ForceElevatedEdge;
                        }
                    }
                    else if (ground)
                    {
                        s.m_Elevation = float2.zero;
                        t.m_Elevation = float2.zero;
                        s.m_Flags &= ~(CoursePosFlags.ForceElevatedNode | CoursePosFlags.ForceElevatedEdge);
                        t.m_Flags &= ~(CoursePosFlags.ForceElevatedNode | CoursePosFlags.ForceElevatedEdge);
                    }
                    course.m_StartPosition = s;
                    course.m_EndPosition = t;
                    EntityManager.SetComponentData(e, course);
                    if (!upgrade.Equals(default(CompositionFlags)))
                    {
                        if (EntityManager.HasComponent<Upgraded>(e))
                        {
                            var u = EntityManager.GetComponentData<Upgraded>(e);
                            u.m_Flags |= upgrade;
                            EntityManager.SetComponentData(e, u);
                        }
                        else EntityManager.AddComponentData(e, new Upgraded { m_Flags = upgrade });
                    }
                }
            }
        }

        // Remove Error verdicts that point at edges this plan created itself. The
        // reference junctions deliberately overlap their own approach edges, and the
        // game only exempts pieces that share a top-level owner (PlaceMaker, Verdicts).
        private int DropSelfOverlapErrors()
        {
            int dropped = 0;
            using (var q = EntityManager.CreateEntityQuery(ComponentType.ReadOnly<Game.Tools.Error>()))
            using (var es = q.ToEntityArray(Allocator.Temp))
            {
                foreach (var e in es)
                {
                    if (!EntityManager.HasComponent<Temp>(e)) continue;
                    var t = EntityManager.GetComponentData<Temp>(e);
                    if (t.m_Original == Entity.Null || !RequestedOwnEdges.Contains(t.m_Original)) continue;
                    EntityManager.RemoveComponent<Game.Tools.Error>(e);
                    dropped++;
                }
            }
            return dropped;
        }

        // The vanilla course job tags every new edge with CreationFlags.SubElevation,
        // which makes elevated edges segment at the prefab's 80 m elevated length.
        // NetworkMultitool omits that flag and gets ~200 m spans; clear it on the
        // temp definitions so long reference arcs stay one edge.
        private void ClearSubElevation()
        {
            using (var q = EntityManager.CreateEntityQuery(ComponentType.ReadWrite<CreationDefinition>()))
            using (var es = q.ToEntityArray(Allocator.Temp))
            {
                foreach (Entity e in es)
                {
                    var d = EntityManager.GetComponentData<CreationDefinition>(e);
                    if ((d.m_Flags & CreationFlags.SubElevation) == 0) continue;
                    d.m_Flags &= ~CreationFlags.SubElevation;
                    EntityManager.SetComponentData(e, d);
                }
            }
        }

        // The native elevation solver adds Elevation when the course is held up,
        // but ApplyBezier rewrites only Curve. Put the component back so a cloned
        // ramp keeps the reference's bridge/viaduct form.
        private void SetElevation(Entity edgeEntity)
        {
            if (!EntityManager.HasComponent<Edge>(edgeEntity)) return;
            Edge edge = EntityManager.GetComponentData<Edge>(edgeEntity);
            if (!EntityManager.HasComponent<Node>(edge.m_Start) ||
                !EntityManager.HasComponent<Node>(edge.m_End)) return;
            var terrain = World.GetExistingSystemManaged<Game.Simulation.TerrainSystem>().GetHeightData();
            float3 p0 = EntityManager.GetComponentData<Node>(edge.m_Start).m_Position;
            float3 p1 = EntityManager.GetComponentData<Node>(edge.m_End).m_Position;
            float h0 = p0.y - Game.Simulation.TerrainUtils.SampleHeight(ref terrain, p0);
            float h1 = p1.y - Game.Simulation.TerrainUtils.SampleHeight(ref terrain, p1);
            var elevation = new Game.Net.Elevation(new float2(h0, h1));
            if (EntityManager.HasComponent<Game.Net.Elevation>(edgeEntity))
                EntityManager.SetComponentData(edgeEntity, elevation);
            else
                EntityManager.AddComponentData(edgeEntity, elevation);
        }

        private static float ClosestT(Bezier4x3 bezier, float3 point)
        {
            float best = 0f; float bestDistance = float.MaxValue;
            for (int i = 0; i <= 200; i++)
            {
                float t = i / 200f;
                float3 p = MathUtils.Position(bezier, t);
                float dx = p.x - point.x, dz = p.z - point.z;
                float distance = dx * dx + dz * dz;
                if (distance < bestDistance) { bestDistance = distance; best = t; }
            }
            return best;
        }
        private void Mark(Entity entity)
        {
            if (!EntityManager.Exists(entity)) return;
            if (!EntityManager.HasComponent<Updated>(entity)) EntityManager.AddComponent<Updated>(entity);
            if (!EntityManager.HasComponent<BatchesUpdated>(entity)) EntityManager.AddComponent<BatchesUpdated>(entity);
        }
        private void Finish(string status, string error = null)
        {
            applyMode = ApplyMode.Clear;
            ConstructionAccess.Finish(operation, status, error); operation = null;
            World.GetExistingSystemManaged<ToolSystem>().activeTool = World.GetExistingSystemManaged<DefaultToolSystem>();
        }
    }

    public class BridgeZoneTool : ZoneToolSystem
    {
        internal bool Dezone;
        public override string toolID => "CitiesIIAgentZone";
        private string operation;
        private int stage, frames;
        private ControlPoint start, end;
        
        private DateTime deadline;
        private Dictionary<string, ushort> before;
        public void Begin(ZonePrefab zone, ControlPoint a, ControlPoint b)
        {
            operation = ConstructionAccess.Begin("zoning"); stage = 0; frames = 0; start = a; end = b;
            deadline = DateTime.UtcNow.AddSeconds(20);
            prefab = zone; mode = Mode.Marquee; overwrite = false;
            before = Cells();
            World.GetExistingSystemManaged<ToolSystem>().activeTool = this;
        }
        protected override void OnStopRunning()
        {
            if (operation != null) { ConstructionAccess.Finish(operation, "interrupted", "active_tool_changed"); operation = null; }
            base.OnStopRunning();
        }
        private Dictionary<string, ushort> Cells()
        {
            var result = new Dictionary<string, ushort>();
            using (var q = EntityManager.CreateEntityQuery(new EntityQueryDesc { All = new[] { ComponentType.ReadOnly<Block>(), ComponentType.ReadOnly<Cell>() }, None = new[] { ComponentType.ReadOnly<Temp>(), ComponentType.ReadOnly<Deleted>() } }))
            using (var es = q.ToEntityArray(Allocator.Temp))
                foreach (var e in es) { var cells = EntityManager.GetBuffer<Cell>(e, true); for (int i = 0; i < cells.Length; i++) result[e.Index + ":" + e.Version + ":" + i] = cells[i].m_Zone.m_Index; }
            return result;
        }
        protected override JobHandle OnUpdate(JobHandle deps)
        {
            if (operation == null) return deps;
            try
            {
                deps.Complete();
                if (ConstructionAccess.Allowed?.Invoke() != true || DateTime.UtcNow > deadline) throw new InvalidOperationException("construction_stopped_or_timed_out");
                if (stage == 0)
                {
                    ConstructionAccess.Field(typeof(ZoneToolSystem), this, "m_RaycastPoint", end);
                    ConstructionAccess.Field(typeof(ZoneToolSystem), this, "m_StartPoint", start);
                    var stateField = typeof(ZoneToolSystem).GetField("m_State", BindingFlags.Instance | BindingFlags.NonPublic);
                    stateField.SetValue(this, Enum.Parse(stateField.FieldType, Dezone ? "Dezoning" : "Zoning"));
                    var snap = ConstructionAccess.Read<NativeValue<ControlPoint>>(typeof(ZoneToolSystem), this, "m_SnapPoint"); snap.value = end;
                    applyMode = ApplyMode.Clear;
                    deps = (JobHandle)ConstructionAccess.Call(typeof(ZoneToolSystem), this, "UpdateDefinitions", deps);
                    stage = 1; ConstructionAccess.Results[operation]["status"] = "validating"; return deps;
                }
                if (stage == 1)
                {
                    applyMode = ApplyMode.None; if (++frames < 4) return deps;
                    if (!GetAllowApply()) throw new InvalidOperationException("game_rejected_zoning");
                    using (var q = EntityManager.CreateEntityQuery(ComponentType.ReadOnly<Block>(), ComponentType.ReadOnly<Temp>()))
                        if (q.IsEmptyIgnoreFilter) throw new InvalidOperationException("no_zone_cells_in_rectangle");
                    applyMode = ApplyMode.Apply; stage = 2; frames = 0; return deps;
                }
                applyMode = ApplyMode.Clear; if (++frames < 4) return deps;
                int changed = 0; foreach (var pair in Cells()) if (before.TryGetValue(pair.Key, out var old) && old != pair.Value) ++changed;
                ConstructionAccess.Results[operation]["changedCells"] = changed;
                if (changed == 0) throw new InvalidOperationException("no_zoning_change_observed");
                Finish("complete");
            }
            catch (Exception e) { Finish("failed", e.Message); }
            return deps;
        }
        private void Finish(string status, string error = null)
        {
            applyMode = ApplyMode.Clear; ConstructionAccess.Finish(operation, status, error); operation = null;
            World.GetExistingSystemManaged<ToolSystem>().activeTool = World.GetExistingSystemManaged<DefaultToolSystem>();
        }
    }
}



