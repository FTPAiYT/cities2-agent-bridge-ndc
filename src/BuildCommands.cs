using System;
using System.Linq;
using Colossal.Mathematics;
using Game.Net;
using Game.Prefabs;
using Game.Tools;
using Game.Zones;
using Newtonsoft.Json.Linq;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

namespace CitiesIIAgentBridge
{
    public sealed partial class Mod
    {
        // Locked is enableable: unlocked prefabs retain the component with its bit disabled.
        private static bool IsPrefabLocked(EntityManager em, Entity entity) =>
            em.HasComponent<Locked>(entity) && em.IsComponentEnabled<Locked>(entity);

        private static Snap ParseSnap(JToken token)
        {
            Snap mask = Snap.None;
            if (token is JArray arr)
                foreach (JToken t in arr)
                    mask |= (Snap)Enum.Parse(typeof(Snap), (string)t, true);
            else
                mask = (Snap)Enum.Parse(typeof(Snap), (string)token, true);
            return mask;
        }

        private static NetToolSystem.Mode ParseMode(string value) =>
            (NetToolSystem.Mode)Enum.Parse(typeof(NetToolSystem.Mode), value, true);

        private JObject BuildPrefabs(JObject args)
        {
            var w = RequireCity(); var em = w.EntityManager; var ps = w.GetExistingSystemManaged<PrefabSystem>(); var rows = new JArray();
            string filter = (string)args["filter"] ?? "";
            string category = (string)args["kind"] ?? "";
            var page = new QueryPage(args, 4096, 20000); int total = 0;
            using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<PrefabData>()))
            using (var es = q.ToEntityArray(Allocator.Temp)) foreach (var e in es.OrderBy(e=>e.Index).ThenBy(e=>e.Version))
            {
                if (!ps.TryGetPrefab<PrefabBase>(e, out var p) || p == null) continue;
                string kind = p is ZonePrefab ? "zone" : p is BuildingPrefab ? "building" : p is ServicePrefab ? "service" : p is NetPrefab ? "network" : em.HasComponent<TreeData>(e) ? "tree" : p is StaticObjectPrefab ? "prop" : p is SurfacePrefab ? "surface" : "other";
                if (kind == "other" && category != "all" && category != "other") continue;
                if (category != "" && category != "all" && !kind.Equals(category, StringComparison.OrdinalIgnoreCase)) continue;
                if (p.name.IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0) continue;
                if (page.Contains(total++)) rows.Add(new JObject { ["index"] = e.Index, ["version"] = e.Version, ["name"] = p.name, ["kind"] = kind, ["prefabType"] = p.GetType().FullName, ["locked"] = IsPrefabLocked(em, e), ["bridgePlacementSupported"] = p is BuildingPrefab || p is NetPrefab || p is ZonePrefab });
            }
            var result = page.Result("prefabs", rows, total); result["citySession"] = citySession; return result;
        }
        private T BuildPrefab<T>(World w, JObject args) where T : PrefabBase
        {
            var em = w.EntityManager; var e = new Entity { Index = RequiredInt(args, "prefabIndex"), Version = RequiredInt(args, "prefabVersion") };
            if (!em.Exists(e) || IsPrefabLocked(em, e)) throw new ArgumentException("prefab_stale_or_locked");
            if (!w.GetExistingSystemManaged<PrefabSystem>().TryGetPrefab<T>(e, out var p)) throw new ArgumentException("incorrect_prefab_type");
            return p;
        }
        private ControlPoint BuildPoint(World w, JObject args)
        {
            if (args == null) throw new ArgumentException("point_required");
            Entity entity = Entity.Null;
            float curvePosition = 0;
            float3 pos;
            if (args["index"] != null)
            {
                entity = new Entity { Index = RequiredInt(args, "index"), Version = RequiredInt(args, "version") };
                if (!w.EntityManager.Exists(entity) || w.EntityManager.HasComponent<Game.Common.Deleted>(entity))
                    throw new ArgumentException("stale_point_entity");
                if (w.EntityManager.HasComponent<Game.Net.Node>(entity))
                {
                    pos = w.EntityManager.GetComponentData<Game.Net.Node>(entity).m_Position;
                }
                else if (w.EntityManager.HasComponent<Game.Net.Curve>(entity))
                {
                    curvePosition = RequiredFloat(args,"curvePosition"); if (curvePosition < 0 || curvePosition > 1) throw new ArgumentException("curvePosition_must_be_0_to_1");
                    var c = w.EntityManager.GetComponentData<Game.Net.Curve>(entity).m_Bezier;
                    float t = curvePosition, u = 1-t; pos = u*u*u*c.a + 3*u*u*t*c.b + 3*u*t*t*c.c + t*t*t*c.d;
                }
                else if (w.EntityManager.HasComponent<Block>(entity))
                {
                    // A zone block still needs an explicit x/z; attached net
                    // endpoints get their position from the node or edge.
                    pos = new float3(RequiredFloat(args, "x"), args["y"] == null ? 0 : RequiredFloat(args, "y"), RequiredFloat(args, "z"));
                    if (args["y"] == null) { var terrain = w.GetExistingSystemManaged<Game.Simulation.TerrainSystem>().GetHeightData(); pos.y = Game.Simulation.TerrainUtils.SampleHeight(ref terrain,pos); }
                }
                else throw new ArgumentException("point_entity_must_be_node_edge_or_zone_block");
            }
            else
            {
                if (args["x"] == null || args["z"] == null) throw new ArgumentException("point_requires_xz");
                pos = new float3(RequiredFloat(args, "x"), args["y"] == null ? 0 : RequiredFloat(args, "y"), RequiredFloat(args, "z"));
                if (args["y"] == null) { var terrain = w.GetExistingSystemManaged<Game.Simulation.TerrainSystem>().GetHeightData(); pos.y = Game.Simulation.TerrainUtils.SampleHeight(ref terrain,pos); }
            }
            if (math.any(math.abs(pos.xz) > 14000) || pos.y < -1000 || pos.y > 5000) throw new ArgumentException("point_out_of_bounds");
            var cp = new ControlPoint { m_Position = pos, m_HitPosition = pos, m_OriginalEntity = entity, m_CurvePosition = curvePosition, m_Rotation = quaternion.identity };
            // CoursePos/Course elevation is height above ground, not the absolute
            // y. Without this the preview's inner control points sit at 0 m and
            // the bridge/embankment transition and its piers are placed wrong.
            if (pos.y != 0)
            {
                var terrain = w.GetExistingSystemManaged<Game.Simulation.TerrainSystem>().GetHeightData();
                cp.m_Elevation = pos.y - Game.Simulation.TerrainUtils.SampleHeight(ref terrain, pos);
            }
            if (args["direction"] is JObject dir)
            {
                float dx = RequiredFloat(dir, "x"), dz = RequiredFloat(dir, "z");
                cp.m_Direction = new float2(dx, dz);
                cp.m_HitDirection = new float3(dx, 0, dz);
            }
            if (args["hitDirection"] is JObject hit)
            {
                float hx = RequiredFloat(hit, "x"), hz = RequiredFloat(hit, "z");
                cp.m_HitDirection = new float3(hx, 0, hz);
            }
            if (args["snapPriority"] is JObject pri)
                cp.m_SnapPriority = new float2(RequiredFloat(pri, "x"), RequiredFloat(pri, "y"));
            if (args["elementIndex"] is JObject idx)
                cp.m_ElementIndex = new int2(RequiredInt(idx, "x"), RequiredInt(idx, "y"));
            return cp;
        }
        private void CheckBuildTool(World w)
        {
            var tools = w.GetExistingSystemManaged<ToolSystem>();
            if (!(tools.activeTool is DefaultToolSystem)) throw new InvalidOperationException("finish_or_cancel_current_tool_first");
            if (tools.ignoreErrors) throw new InvalidOperationException("disable_ignore_errors_before_building");
        }
        private JObject StartRoad(JObject args, string operation = null)
        {
            var w = RequireCity(); CheckBuildTool(w);
            var p = BuildPrefab<NetPrefab>(w, args); var a = BuildPoint(w, args["start"] as JObject); var b = BuildPoint(w, args["end"] as JObject);
            float length = math.distance(a.m_Position, b.m_Position);
            // An end attached near the tip of an existing edge moves the endpoints
            // together, so judge the requested curve, not the shrunken chord. The
            // reference has 15.7 m junctions whose endpoints sit 2 m inside the
            // neighbouring curves.
            if (args["curve"] is JArray cvLength && cvLength.Count == 4)
            {
                var lp = new float3[4];
                for (int i = 0; i < 4; i++) lp[i] = BuildPoint(w, cvLength[i] as JObject).m_Position;
                length = MathUtils.Length(new Bezier4x3(lp[0], lp[1], lp[2], lp[3]));
            }
            if (length < 8 || length > 1000) throw new ArgumentException("road_length_must_be_8_to_1000_metres");
            int budget = RequiredInt(args, "maxCost"); if (budget < 1) throw new ArgumentException("invalid_budget");
            var roadTool = w.GetExistingSystemManaged<BridgeRoadTool>();
            roadTool.ExtraPoints = null; roadTool.RequestedMode = NetToolSystem.Mode.Straight;
            float elevation = args["elevation"] == null ? 0 : RequiredFloat(args,"elevation");
            float elev0 = args["elevationStart"] == null ? elevation : RequiredFloat(args,"elevationStart");
            float elev1 = args["elevationEnd"] == null ? elevation : RequiredFloat(args,"elevationEnd");
            if (elevation < -100 || elevation > 100 || elev0 < -100 || elev0 > 100 || elev1 < -100 || elev1 > 100)
                throw new ArgumentException("elevation_out_of_range");
            string composition = (string)args["composition"] ?? "auto";
            if (composition != "auto" && composition != "ground" && composition != "elevated"
                && composition != "retaining" && composition != "tunnel")
                throw new ArgumentException("composition_must_be_auto_ground_elevated_retaining_tunnel");
            float bridgeLimit = args["bridgeLimit"] == null ? 4f : RequiredFloat(args, "bridgeLimit");
            if (bridgeLimit < 0f || bridgeLimit > 50f) throw new ArgumentException("bridge_limit_out_of_range");
            string pillarPolicy = (string)args["pillarPolicy"] ?? "auto";
            if (pillarPolicy != "auto" && pillarPolicy != "allow" && pillarPolicy != "forbid")
                throw new ArgumentException("pillar_policy_must_be_auto_allow_forbid");
            bool forceElevated = pillarPolicy == "allow" || composition == "elevated";
            bool forceGround = pillarPolicy == "forbid" || composition == "ground";
            if (forceElevated)
            {
                elev0 = Math.Max(elev0, bridgeLimit);
                elev1 = Math.Max(elev1, bridgeLimit);
            }
            else if (forceGround)
            {
                elev0 = Math.Min(elev0, bridgeLimit - 0.01f);
                elev1 = Math.Min(elev1, bridgeLimit - 0.01f);
            }
            roadTool.RequestedComposition = composition;
            roadTool.RequestedBridgeLimit = bridgeLimit;
            roadTool.RequestedPillarPolicy = pillarPolicy;
            roadTool.RequestedIgnoreSelfOverlap = (bool?)args["ignoreSelfOverlap"] == true;
            roadTool.RequestedForceCourseElevation = (bool?)args["forceCourseElevation"] == true;
            roadTool.RequestedOwnEdges.Clear();
            if (args["ownEdges"] is JArray ownEdges)
                foreach (var item in ownEdges)
                {
                    if (!(item is JObject o)) continue;
                    var entity = new Entity { Index = RequiredInt(o, "index"), Version = RequiredInt(o, "version") };
                    if (w.EntityManager.Exists(entity)) roadTool.RequestedOwnEdges.Add(entity);
                }
            roadTool.RequestedElevation = elevation;
            roadTool.RequestedElevationStart = elev0;
            roadTool.RequestedElevationEnd = elev1;
            // The native snap pass lifts a free endpoint to the tool-level
            // elevation, so use that endpoint's own target height. A snapped
            // node keeps its own height regardless.
            roadTool.RequestedElevationFree =
                b.m_OriginalEntity == Entity.Null ? elev1 :
                a.m_OriginalEntity == Entity.Null ? elev0 : 0f;
            roadTool.RequestedNoSubElevation = (bool?)args["noSubElevation"] == true;
            a.m_Elevation = elev0; b.m_Elevation = elev1;
            // A point snapped to an existing node or edge is already at that height.
            // A free end without an explicit y rises by its requested elevation above
            // the terrain; with an explicit y the caller already gave the absolute height.
            bool aHasY = (args["start"] as JObject)?["y"] != null;
            bool bHasY = (args["end"] as JObject)?["y"] != null;
            if (a.m_OriginalEntity == Entity.Null && !aHasY) { a.m_HitPosition.y += elev0; a.m_Position.y += elev0; }
            if (b.m_OriginalEntity == Entity.Null && !bHasY) { b.m_HitPosition.y += elev1; b.m_Position.y += elev1; }
            roadTool.ExtraPoints = null; roadTool.RequestedMode = NetToolSystem.Mode.Straight;
            roadTool.HasBezier = false;
            roadTool.RequestedParallelCount = (int?)args["parallelCount"] ?? 0;
            roadTool.RequestedParallelOffset = (float?)args["parallelOffset"] ?? 0f;
            ConstructionAccess.Field(typeof(NetToolSystem), roadTool, "<upgradeOnly>k__BackingField", (bool?)args["upgradeOnly"] == true);
            ConstructionAccess.Field(typeof(NetToolSystem), roadTool, "<allowReplace>k__BackingField", (bool?)args["allowReplace"] == true);
            if (args["snapOn"] != null)
            {
                Snap on = ParseSnap(args["snapOn"]);
                roadTool.selectedSnap = on;
                ConstructionAccess.Field(typeof(ToolBaseSystem), roadTool, "m_SnapOnMask", on);
            }
            if (args["snapOff"] != null)
                ConstructionAccess.Field(typeof(ToolBaseSystem), roadTool, "m_SnapOffMask", ParseSnap(args["snapOff"]));
            if (args["curve"] is JArray cv)
            {
                if (cv.Count != 4) throw new ArgumentException("curve_must_have_4_points");
                var pts = new float3[4];
                for (int i = 0; i < 4; i++)
                    pts[i] = BuildPoint(w, cv[i] as JObject).m_Position;
                roadTool.RequestedBezier = new Bezier4x3(pts[0], pts[1], pts[2], pts[3]);
                roadTool.HasBezier = true;
                // Any ExtraPoint is an intermediate stop: the native course job
                // emits one edge per stop. Keep the preview to the bare chord and
                // let ApplyBezier write the exact cubic onto the single edge.
                roadTool.ExtraPoints = null;
                roadTool.RequestedMode = NetToolSystem.Mode.Straight;
            }
            else if (args["controls"] is JArray cs)
            {
                if (cs.Count < 1 || cs.Count > 8) throw new ArgumentException("controls_must_be_1_to_8_points");
                var extra = new ControlPoint[cs.Count];
                for (int i = 0; i < cs.Count; i++) extra[i] = BuildPoint(w, cs[i] as JObject);
                roadTool.ExtraPoints = extra;
                roadTool.RequestedMode = cs.Count >= 2 ? NetToolSystem.Mode.ComplexCurve : NetToolSystem.Mode.SimpleCurve;
            }
            else if (args["control"] is JObject c) { roadTool.ExtraPoints = new[] { BuildPoint(w, c) }; roadTool.RequestedMode = NetToolSystem.Mode.SimpleCurve; }
            if (args["mode"] != null) roadTool.RequestedMode = ParseMode((string)args["mode"]);
            roadTool.ExistingOperation = operation;
            roadTool.SuppressLaneCheck = operation != null;
            ConstructionAccess.PendingRequest = args;
            roadTool.Begin(p, a, b, budget);
            return ConstructionAccess.Status(ConstructionAccess.Active);
        }
        private JObject StartZone(JObject args)
        {
            var w = RequireCity(); CheckBuildTool(w);
            var p = BuildPrefab<ZonePrefab>(w, args); var a = BuildPoint(w, args["start"] as JObject); var b = BuildPoint(w, args["end"] as JObject);
            if (math.distance(a.m_Position, b.m_Position) > 20000) throw new ArgumentException("zoning_rectangle_too_large");
            var zoneTool = w.GetExistingSystemManaged<BridgeZoneTool>(); zoneTool.Dezone = (bool?)args["dezone"] == true; ConstructionAccess.PendingRequest = args; zoneTool.Begin(p, a, b);
            return ConstructionAccess.Status(ConstructionAccess.Active);
        }
        private JObject GetNetPrefab(JObject args)
        {
            var w = RequireCity(); var em = w.EntityManager;
            var entity = new Entity { Index = RequiredInt(args, "index"), Version = RequiredInt(args, "version") };
            if (!em.Exists(entity)) throw new ArgumentException("prefab_stale");
            if (!em.HasComponent<NetGeometryData>(entity)) throw new ArgumentException("prefab_has_no_net_geometry");
            var g = em.GetComponentData<NetGeometryData>(entity);
            var row = new JObject
            {
                ["flags"] = g.m_Flags.ToString(),
                ["elevationLimit"] = g.m_ElevationLimit,
                ["elevatedLength"] = g.m_ElevatedLength,
                ["maxSlopeSteepness"] = g.m_MaxSlopeSteepness,
                ["defaultWidth"] = g.m_DefaultWidth,
                ["elevatedWidth"] = g.m_ElevatedWidth,
                ["edgeLengthMin"] = g.m_EdgeLengthRange.min,
                ["edgeLengthMax"] = g.m_EdgeLengthRange.max,
                ["minNodeOffset"] = g.m_MinNodeOffset,
                ["hanging"] = g.m_Hanging
            };
            if (em.HasComponent<PlaceableNetData>(entity))
            {
                var p = em.GetComponentData<PlaceableNetData>(entity);
                row["elevationRangeMin"] = p.m_ElevationRange.min;
                row["elevationRangeMax"] = p.m_ElevationRange.max;
                row["snapDistance"] = p.m_SnapDistance;
                row["placementFlags"] = p.m_PlacementFlags.ToString();
            }
            return row;
        }

        private JObject PatchNetPrefab(JObject args)
        {
            var w = RequireCity(); var em = w.EntityManager;
            var entity = new Entity { Index = RequiredInt(args, "index"), Version = RequiredInt(args, "version") };
            if (!em.Exists(entity)) throw new ArgumentException("prefab_stale");
            if (!em.HasComponent<NetGeometryData>(entity)) throw new ArgumentException("prefab_has_no_net_geometry");
            var g = em.GetComponentData<NetGeometryData>(entity);
            var before = GetNetPrefab(args);
            var set = ParseFlags<Game.Net.GeometryFlags>(args["flagsSet"]);
            var clear = ParseFlags<Game.Net.GeometryFlags>(args["flagsClear"]);
            g.m_Flags = (g.m_Flags | set) & ~clear;
            if (args["elevationLimit"] != null) g.m_ElevationLimit = Range(args, "elevationLimit", 0.1f, 50f);
            if (args["elevatedLength"] != null) g.m_ElevatedLength = Range(args, "elevatedLength", 4f, 1000f);
            if (args["maxSlopeSteepness"] != null) g.m_MaxSlopeSteepness = Range(args, "maxSlopeSteepness", 0.01f, 1f);
            if (args["defaultWidth"] != null) g.m_DefaultWidth = Range(args, "defaultWidth", 1f, 200f);
            if (args["elevatedWidth"] != null) g.m_ElevatedWidth = Range(args, "elevatedWidth", 1f, 200f);
            if (args["edgeLengthMin"] != null) g.m_EdgeLengthRange.min = Range(args, "edgeLengthMin", 0f, 1000f);
            if (args["edgeLengthMax"] != null) g.m_EdgeLengthRange.max = Range(args, "edgeLengthMax", 1f, 2000f);
            if (args["minNodeOffset"] != null) g.m_MinNodeOffset = Range(args, "minNodeOffset", 0f, 100f);
            if (args["hanging"] != null) g.m_Hanging = Range(args, "hanging", -50f, 50f);
            em.SetComponentData(entity, g);
            if (em.HasComponent<PlaceableNetData>(entity))
            {
                var p = em.GetComponentData<PlaceableNetData>(entity);
                if (args["elevationRangeMin"] != null) p.m_ElevationRange.min = Range(args, "elevationRangeMin", -1000f, 1000f);
                if (args["elevationRangeMax"] != null) p.m_ElevationRange.max = Range(args, "elevationRangeMax", -1000f, 1000f);
                if (args["snapDistance"] != null) p.m_SnapDistance = Range(args, "snapDistance", 1f, 32f);
                em.SetComponentData(entity, p);
            }
            var after = GetNetPrefab(args);
            return new JObject { ["before"] = before, ["after"] = after };
        }

        private static float Range(JObject args, string key, float min, float max)
        {
            float value = RequiredFloat(args, key);
            if (value < min || value > max) throw new ArgumentException(key + "_out_of_range");
            return value;
        }

        private JObject PrefabSubNets(JObject args)
        {
            var w = RequireCity(); var em = w.EntityManager; var ps = w.GetExistingSystemManaged<PrefabSystem>();
            var entity = new Entity { Index = RequiredInt(args, "index"), Version = RequiredInt(args, "version") };
            if (!em.Exists(entity)) throw new ArgumentException("prefab_stale");
            var rows = new JArray();
            if (em.HasBuffer<Game.Prefabs.SubNet>(entity))
            {
                foreach (var n in em.GetBuffer<Game.Prefabs.SubNet>(entity, true))
                {
                    var row = new JObject
                    {
                        ["prefab"] = em.HasComponent<PrefabRef>(n.m_Prefab) ? ps.GetPrefabName(n.m_Prefab) : null,
                        ["prefabId"] = NativeBuild.Id(n.m_Prefab),
                        ["curve"] = new JArray(Vector(n.m_Curve.a), Vector(n.m_Curve.b), Vector(n.m_Curve.c), Vector(n.m_Curve.d)),
                        ["nodeIndex"] = new JArray(n.m_NodeIndex.x, n.m_NodeIndex.y),
                        ["parentMesh"] = new JArray(n.m_ParentMesh.x, n.m_ParentMesh.y),
                        ["snapping"] = new JArray(n.m_Snapping.x, n.m_Snapping.y),
                        ["invertMode"] = n.m_InvertMode.ToString(),
                        ["upgrades"] = new JObject
                        {
                            ["general"] = n.m_Upgrades.m_General.ToString(),
                            ["left"] = n.m_Upgrades.m_Left.ToString(),
                            ["right"] = n.m_Upgrades.m_Right.ToString()
                        }
                    };
                    rows.Add(row);
                }
            }
            return new JObject { ["prefab"] = ps.GetPrefabName(entity), ["subNets"] = rows };
        }
        private JObject PatchPrefabSubNets(JObject args)
        {
            var w = RequireCity(); var em = w.EntityManager;
            var entity = new Entity { Index = RequiredInt(args, "index"), Version = RequiredInt(args, "version") };
            if (!em.Exists(entity)) throw new ArgumentException("prefab_stale");
            if (!em.HasBuffer<Game.Prefabs.SubNet>(entity)) throw new ArgumentException("prefab_has_no_subnets");
            var rows = args["subnets"] as JArray;
            if (rows == null || rows.Count < 1 || rows.Count > 256) throw new ArgumentException("subnets_must_be_1_to_256");
            var buffer = em.GetBuffer<Game.Prefabs.SubNet>(entity);
            int changed = 0;
            foreach (var token in rows)
            {
                if (!(token is JObject row)) throw new ArgumentException("subnet_must_be_object");
                int i = RequiredInt(row, "index");
                if (i < 0 || i >= buffer.Length) throw new ArgumentException("subnet_index_out_of_range");
                var n = buffer[i];
                if (row["curve"] is JArray cv)
                {
                    if (cv.Count != 4) throw new ArgumentException("subnet_curve_must_have_4_points");
                    var p = new float3[4];
                    for (int k = 0; k < 4; k++) p[k] = BuildPoint(w, cv[k] as JObject).m_Position;
                    n.m_Curve = new Bezier4x3(p[0], p[1], p[2], p[3]);
                }
                if (row["prefabIndex"] != null)
                {
                    var prefab = BuildPrefab<NetPrefab>(w, row);
                    n.m_Prefab = w.GetExistingSystemManaged<PrefabSystem>().GetEntity(prefab);
                }
                if (row["nodeIndex"] is JArray ni && ni.Count == 2) n.m_NodeIndex = new int2((int)ni[0], (int)ni[1]);
                if (row["parentMesh"] is JArray pm && pm.Count == 2) n.m_ParentMesh = new int2((int)pm[0], (int)pm[1]);
                if (row["snapping"] is JArray sn && sn.Count == 2) n.m_Snapping = new bool2((bool)sn[0], (bool)sn[1]);
                if (row["invertMode"] != null) n.m_InvertMode = ParseEnum<NetInvertMode>(row["invertMode"], n.m_InvertMode);
                if (row["upgrades"] is JObject up)
                {
                    var flags = n.m_Upgrades;
                    flags.m_General |= ParseFlags<CompositionFlags.General>(up["general"]);
                    flags.m_Left |= ParseFlags<CompositionFlags.Side>(up["left"]);
                    flags.m_Right |= ParseFlags<CompositionFlags.Side>(up["right"]);
                    n.m_Upgrades = flags;
                }
                buffer[i] = n; changed++;
            }
            return new JObject { ["changed"] = changed };
        }
        private JObject Network(JObject args)
        {
            var w = RequireCity(); var em = w.EntityManager; var rows = new JArray();
            var center = new float3(RequiredFloat(args, "x"), 0, RequiredFloat(args, "z"));
            float radius = RequiredFloat(args, "radius"); if (radius <= 0 || radius > 20000) throw new ArgumentException("radius_must_be_0_to_1000");
            using (var q = em.CreateEntityQuery(new EntityQueryDesc { All = new[] { ComponentType.ReadOnly<Game.Net.Node>() }, None = new[] { ComponentType.ReadOnly<Temp>(), ComponentType.ReadOnly<Game.Common.Deleted>(), ComponentType.ReadOnly<Game.Common.Owner>() } }))
            using (var es = q.ToEntityArray(Allocator.Temp)) foreach (var e in es)
            {
                var n = em.GetComponentData<Game.Net.Node>(e); if (math.distance(n.m_Position.xz, center.xz) > radius) continue;
                var edges = new JArray();
                if (em.HasBuffer<Game.Net.ConnectedEdge>(e)) foreach (var edge in em.GetBuffer<Game.Net.ConnectedEdge>(e, true))
                    edges.Add(new JObject { ["index"] = edge.m_Edge.Index, ["version"] = edge.m_Edge.Version });
                rows.Add(new JObject { ["index"] = e.Index, ["version"] = e.Version, ["position"] = Vector(n.m_Position), ["edges"] = edges });
                if (rows.Count >= 512) break;
            }
            return new JObject { ["nodes"] = rows };
        }
        private JObject ZoneCells(JObject args)
        {
            var w = RequireCity(); var em = w.EntityManager; var rows = new JArray();
            int offset=(int?)args["offset"]??0,limit=(int?)args["limit"]??2048,total=0;
            if(offset<0||limit<1||limit>65536)throw new ArgumentException("invalid_zoning_page");
            float2 center = new float2(RequiredFloat(args, "x"), RequiredFloat(args, "z")); float radius = RequiredFloat(args, "radius");
            if (radius <= 0 || radius > 20000) throw new ArgumentException("invalid_radius");
            using (var q = em.CreateEntityQuery(new EntityQueryDesc { All = new[] { ComponentType.ReadOnly<Block>(), ComponentType.ReadOnly<Cell>() }, None = new[] { ComponentType.ReadOnly<Temp>(), ComponentType.ReadOnly<Game.Common.Deleted>() } }))
            using (var es = q.ToEntityArray(Allocator.Temp)) foreach (var e in es.ToArray().OrderBy(e=>e.Index))
            {
                var block = em.GetComponentData<Block>(e); var cells = em.GetBuffer<Cell>(e, true);
                for (int y = 0; y < block.m_Size.y; y++) for (int x = 0; x < block.m_Size.x; x++)
                {
                    float3 position = ZoneUtils.GetCellPosition(block, new int2(x, y));
                    if (math.distance(position.xz, center) > radius) continue;
                    int ordinal=total++; if(ordinal<offset||rows.Count>=limit)continue;
                    var cell = cells[y * block.m_Size.x + x];
                    rows.Add(new JObject { ["blockIndex"] = e.Index, ["blockVersion"] = e.Version, ["x"] = x, ["y"] = y, ["position"] = Vector(position), ["zone"] = cell.m_Zone.m_Index, ["flags"] = cell.m_State.ToString() });
                }
            }
            return new JObject { ["cells"] = rows, ["limit"] = limit, ["offset"] = offset,["total"] = total,["truncated"] = offset+rows.Count<total,["nextOffset"] = offset+rows.Count<total ? (int?)(offset+rows.Count):null };
        }
    }
}
