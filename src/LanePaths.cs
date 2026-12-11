using System;
using System.Collections.Generic;
using System.Linq;
using Colossal.Mathematics;
using Game.Common;
using Game.Net;
using Game.Pathfind;
using Game.Prefabs;
using Game.Tools;
using Newtonsoft.Json.Linq;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

namespace CitiesIIAgentBridge
{
    // Lane-level path graph dump. The game links lanes exactly where one
    // lane's end PathNode equals the next lane's start PathNode (see
    // Game.Net.Lane), so a directed graph built from those keys is the same
    // graph the game's pathfinder walks. This exposes the raw lanes; the
    // reachability check itself lives outside the game.
    public sealed partial class Mod
    {
        private JObject LanePaths(JObject args)
        {
            World w = RequireCity();
            EntityManager em = w.EntityManager;
            PrefabSystem prefabs = w.GetExistingSystemManaged<PrefabSystem>();
            float x = RequiredFloat(args, "x"), z = RequiredFloat(args, "z");
            float radius = RequiredFloat(args, "radius");
            if (radius <= 0 || radius > 2000) throw new ArgumentException("radius_must_be_0_to_2000");
            int laneLimit = args["laneLimit"] != null ? RequiredInt(args, "laneLimit") : 6000;
            if (laneLimit < 1 || laneLimit > 20000) throw new ArgumentException("laneLimit_must_be_1_to_20000");
            float2 center = new float2(x, z);

            JArray edges = new JArray();
            JArray lanes = new JArray();
            int totalLanes = 0;

            // Junction lane connections live on the NODE, not on the edge, and
            // the game links lanes by exact PathNode equality. Enumerating only
            // edges loses every junction link and reports false dead ends.
            var nodeSet = new HashSet<Entity>();
            var emitted = new HashSet<Entity>();

            using (var q = em.CreateEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<Game.Net.Edge>() },
                None = new[] { ComponentType.ReadOnly<Temp>(), ComponentType.ReadOnly<Deleted>() }
            }))
            using (var all = q.ToEntityArray(Allocator.Temp))
            {
                foreach (Entity edge in all.ToArray().OrderBy(v => v.Index))
                {
                    Bezier4x3 curve = em.GetComponentData<Curve>(edge).m_Bezier;
                    if (MathUtils.Distance(curve.xz, center, out _) > radius) continue;
                    if (!em.HasBuffer<Game.Net.SubLane>(edge)) continue;

                    var pair = em.GetComponentData<Game.Net.Edge>(edge);
                    JObject edgeRow = new JObject
                    {
                        ["index"] = edge.Index,
                        ["version"] = edge.Version,
                        ["startNode"] = new JObject { ["index"] = pair.m_Start.Index, ["version"] = pair.m_Start.Version },
                        ["endNode"] = new JObject { ["index"] = pair.m_End.Index, ["version"] = pair.m_End.Version },
                        ["curve"] = CurveRow(curve)
                    };
                    if (em.HasComponent<PrefabRef>(edge))
                        edgeRow["prefab"] = prefabs.GetPrefabName(em.GetComponentData<PrefabRef>(edge).m_Prefab);
                    edges.Add(edgeRow);

                    nodeSet.Add(pair.m_Start);
                    nodeSet.Add(pair.m_End);
                    AddOwnerLanes(em, prefabs, lanes, emitted, ref totalLanes, laneLimit, edge, "edge");
                }
            }

            foreach (Entity node in nodeSet.OrderBy(v => v.Index))
            {
                if (node == Entity.Null || !em.Exists(node) || !em.HasComponent<Game.Net.Node>(node)) continue;
                AddOwnerLanes(em, prefabs, lanes, emitted, ref totalLanes, laneLimit, node, "node");
            }

            return new JObject
            {
                ["center"] = new JObject { ["x"] = x, ["z"] = z },
                ["radius"] = radius,
                ["edges"] = edges,
                ["lanes"] = lanes,
                ["laneTotal"] = totalLanes,
                ["truncated"] = totalLanes > lanes.Count,
                ["laneLinks"] = "lane start PathNode == previous lane end PathNode (Game.Net.Lane)"
            };
        }

        // Force a directed lane link across a junction. The game's path graph
        // joins lanes by exact PathNode equality; this writes the same key to
        // the incoming lane's end and the outgoing lane's start. Use it only
        // for lanes that meet at the given node.
        private JObject ConnectLanes(JObject args)
        {
            World w = RequireCity();
            EntityManager em = w.EntityManager;
            Entity node = EntityRef(args["node"], "node");
            if (!em.Exists(node) || !em.HasComponent<Game.Net.Node>(node))
                throw new ArgumentException("node_stale_or_not_a_node");
            JArray pairs = args["pairs"] as JArray;
            if (pairs == null || pairs.Count < 1 || pairs.Count > 512)
                throw new ArgumentException("pairs_must_be_1_to_512");

            int laneIndex = 1;
            if (em.HasBuffer<Game.Net.SubLane>(node))
            {
                var subs = em.GetBuffer<Game.Net.SubLane>(node, true);
                for (int i = 0; i < subs.Length; i++)
                {
                    Entity lane = subs[i].m_SubLane;
                    if (!em.Exists(lane) || !em.HasComponent<Game.Net.Lane>(lane)) continue;
                    var data = em.GetComponentData<Game.Net.Lane>(lane);
                    laneIndex = Math.Max(laneIndex, data.m_StartNode.GetLaneIndex() + 1);
                    laneIndex = Math.Max(laneIndex, data.m_EndNode.GetLaneIndex() + 1);
                }
            }

            JArray rows = new JArray();
            var touched = new HashSet<Entity>();
            foreach (JToken token in pairs)
            {
                if (!(token is JObject pair)) throw new ArgumentException("pair_must_be_object");
                Entity from = EntityRef(pair["from"], "from");
                Entity to = EntityRef(pair["to"], "to");
                if (!em.Exists(from) || !em.HasComponent<Game.Net.Lane>(from))
                    throw new ArgumentException("from_lane_stale");
                if (!em.Exists(to) || !em.HasComponent<Game.Net.Lane>(to))
                    throw new ArgumentException("to_lane_stale");
                if (!em.HasComponent<Game.Net.CarLane>(from) || !em.HasComponent<Game.Net.CarLane>(to))
                    throw new ArgumentException("connect_lanes_only_supports_car_lanes");

                Game.Net.Lane fromData = em.GetComponentData<Game.Net.Lane>(from);
                Game.Net.Lane toData = em.GetComponentData<Game.Net.Lane>(to);
                PathNode shared = new PathNode(node, (ushort)laneIndex, 0f);
                PathNode oldFrom = fromData.m_EndNode;
                PathNode oldTo = toData.m_StartNode;
                fromData.m_EndNode = shared;
                toData.m_StartNode = shared;
                em.SetComponentData(from, fromData);
                em.SetComponentData(to, toData);

                if (em.HasComponent<Game.Common.Owner>(from))
                    touched.Add(em.GetComponentData<Game.Common.Owner>(from).m_Owner);
                if (em.HasComponent<Game.Common.Owner>(to))
                    touched.Add(em.GetComponentData<Game.Common.Owner>(to).m_Owner);

                rows.Add(new JObject
                {
                    ["from"] = new JObject { ["index"] = from.Index, ["version"] = from.Version },
                    ["to"] = new JObject { ["index"] = to.Index, ["version"] = to.Version },
                    ["key"] = PathNodeKey(shared),
                    ["oldFrom"] = PathNodeKey(oldFrom),
                    ["oldTo"] = PathNodeKey(oldTo)
                });
                laneIndex++;
            }

            // Rebuild the pathfinding graph without asking LaneSystem to
            // recreate the lanes (Updated would do that and undo this edit).
            touched.Add(node);
            foreach (Entity owner in touched)
            {
                if (owner == Entity.Null || !em.Exists(owner)) continue;
                if (!em.HasComponent<PathfindUpdated>(owner))
                    em.AddComponent<PathfindUpdated>(owner);
            }

            return new JObject { ["node"] = new JObject { ["index"] = node.Index, ["version"] = node.Version }, ["connected"] = rows.Count, ["pairs"] = rows };
        }

        private static Entity EntityRef(JToken token, string name)
        {
            if (!(token is JObject obj)) throw new ArgumentException(name + "_required");
            return new Entity { Index = RequiredInt(obj, "index"), Version = RequiredInt(obj, "version") };
        }

        private void AddOwnerLanes(EntityManager em, PrefabSystem prefabs, JArray lanes, HashSet<Entity> emitted,
            ref int totalLanes, int laneLimit, Entity owner, string kind)
        {
            if (!em.HasBuffer<Game.Net.SubLane>(owner)) return;
            var subs = em.GetBuffer<Game.Net.SubLane>(owner, true);
            for (int i = 0; i < subs.Length; i++)
            {
                Entity lane = subs[i].m_SubLane;
                if (!em.Exists(lane) || !em.HasComponent<Game.Net.Lane>(lane)) continue;
                totalLanes++;
                if (!emitted.Add(lane)) continue;
                if (lanes.Count >= laneLimit) continue;
                lanes.Add(LanePathRow(em, prefabs, owner, kind, lane, subs[i].m_PathMethods));
            }
        }

        private JObject LanePathRow(EntityManager em, PrefabSystem prefabs, Entity owner, string kind, Entity lane, PathMethod methods)
        {
            Game.Net.Lane data = em.GetComponentData<Game.Net.Lane>(lane);
            JObject row = new JObject
            {
                ["index"] = lane.Index,
                ["version"] = lane.Version,
                ["owner"] = new JObject { ["kind"] = kind, ["index"] = owner.Index, ["version"] = owner.Version },
                ["edge"] = kind == "edge"
                    ? new JObject { ["index"] = owner.Index, ["version"] = owner.Version }
                    : JValue.CreateNull(),
                ["pathMethods"] = methods.ToString(),
                ["start"] = PathNodeRow(data.m_StartNode),
                ["end"] = PathNodeRow(data.m_EndNode)
            };
            if (em.HasComponent<PrefabRef>(lane))
                row["prefab"] = prefabs.GetPrefabName(em.GetComponentData<PrefabRef>(lane).m_Prefab);
            if (em.HasComponent<Game.Net.CarLane>(lane))
            {
                Game.Net.CarLane car = em.GetComponentData<Game.Net.CarLane>(lane);
                row["carLaneFlags"] = car.m_Flags.ToString();
                row["speedLimit"] = car.m_SpeedLimit;
            }
            if (em.HasComponent<EdgeLane>(lane))
            {
                EdgeLane edgeLane = em.GetComponentData<EdgeLane>(lane);
                row["edgeDelta"] = new JArray(edgeLane.m_EdgeDelta.x, edgeLane.m_EdgeDelta.y);
            }
            if (em.HasComponent<Curve>(lane))
                row["curve"] = CurveRow(em.GetComponentData<Curve>(lane).m_Bezier);
            return row;
        }

        private static JObject PathNodeRow(PathNode node)
        {
            return new JObject
            {
                ["owner"] = node.GetOwnerIndex(),
                ["lane"] = node.GetLaneIndex(),
                ["curve"] = node.GetCurvePos(),
                ["secondary"] = node.IsSecondary(),
                ["key"] = PathNodeKey(node)
            };
        }

        private static string PathNodeKey(PathNode node)
        {
            return node.GetOwnerIndex() + ":" + node.GetLaneIndex() + ":" +
                   (int)math.round(node.GetCurvePos() * 32767f) + ":" + (node.IsSecondary() ? 1 : 0);
        }

        private static JArray CurveRow(Bezier4x3 curve)
        {
            return new JArray(Vector3Row(curve.a), Vector3Row(curve.b), Vector3Row(curve.c), Vector3Row(curve.d));
        }

        private static JObject Vector3Row(float3 value)
        {
            return new JObject { ["x"] = value.x, ["y"] = value.y, ["z"] = value.z };
        }
    }
}
