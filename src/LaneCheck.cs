using System;
using System.Collections.Generic;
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
    // Post-apply acceptance: does a car actually have somewhere to go?
    // The game links lanes exactly where one lane's end PathNode equals the
    // next lane's start PathNode, so a lane that ends on a key no lane starts
    // from is a dead end on the game's own path graph. Two things look the
    // same there, and only one is a defect:
    //   stub        the road itself stops at that node (a dangling ramp end)
    //   unlinked    another edge starts at that node but no lane links them:
    //               geometry says joined, lanes say no
    internal static class LaneCheck
    {
        internal static JObject Evaluate(EntityManager em, ICollection<Entity> edges)
        {
            var owners = new HashSet<Entity>();
            foreach (Entity edge in edges)
            {
                if (!em.Exists(edge) || !em.HasComponent<Game.Net.Edge>(edge)) continue;
                owners.Add(edge);
                var pair = em.GetComponentData<Game.Net.Edge>(edge);
                if (pair.m_Start != Entity.Null) owners.Add(pair.m_Start);
                if (pair.m_End != Entity.Null) owners.Add(pair.m_End);
            }

            // Every lane in the city, with the direction it leaves its start
            // point. A two-way road's opposite lane starts on the same path
            // node a forward lane ends on, so key equality alone would call a
            // dead end connected; a real continuation carries on forward.
            var starts = new Dictionary<PathNode, List<float2>>();
            using (var q = em.CreateEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<Game.Net.Lane>() },
                None = new[] { ComponentType.ReadOnly<Temp>(), ComponentType.ReadOnly<Deleted>() }
            }))
            using (var all = q.ToEntityArray(Allocator.Temp))
            {
                foreach (Entity laneEntity in all)
                {
                    Game.Net.Lane lane = em.GetComponentData<Game.Net.Lane>(laneEntity);
                    if (!starts.TryGetValue(lane.m_StartNode, out var list))
                        starts[lane.m_StartNode] = list = new List<float2>(2);
                    list.Add(StartDirection(em, laneEntity));
                }
            }

            int count = 0, deadEnds = 0, stubs = 0, unlinked = 0, nodeLanes = 0;
            var places = new JArray();
            foreach (Entity owner in owners)
            {
                if (!em.Exists(owner) || !em.HasBuffer<Game.Net.SubLane>(owner)) continue;
                bool isEdge = em.HasComponent<Game.Net.Edge>(owner);
                foreach (Game.Net.SubLane sub in em.GetBuffer<Game.Net.SubLane>(owner, true))
                {
                    Entity laneEntity = sub.m_SubLane;
                    if (!em.Exists(laneEntity) || !em.HasComponent<Game.Net.Lane>(laneEntity)) continue;
                    if ((sub.m_PathMethods & PathMethod.Road) == 0 || !em.HasComponent<Game.Net.CarLane>(laneEntity)) continue;
                    Game.Net.Lane lane = em.GetComponentData<Game.Net.Lane>(laneEntity);
                    count++;
                    if (Continues(starts, lane.m_EndNode, EndDirection(em, laneEntity))) continue;
                    deadEnds++;

                    // A junction connection lane has no edge of its own to judge.
                    if (!isEdge) { nodeLanes++; continue; }

                    Entity node = EndNode(em, owner, laneEntity);
                    bool outgoing = node != Entity.Null && HasOutgoingEdge(em, node, owner);
                    if (!outgoing)
                    {
                        stubs++;
                        continue;
                    }
                    unlinked++;
                    if (places.Count >= 16) continue;
                    JObject row = new JObject { ["lane"] = laneEntity.Index, ["edge"] = owner.Index };
                    if (em.HasComponent<Game.Net.Curve>(laneEntity))
                    {
                        float3 end = MathUtils.Position(em.GetComponentData<Game.Net.Curve>(laneEntity).m_Bezier, 1f);
                        row["at"] = new JObject { ["x"] = end.x, ["y"] = end.y, ["z"] = end.z };
                    }
                    places.Add(row);
                }
            }

            return new JObject
            {
                ["lanes"] = count,
                ["deadEnds"] = deadEnds,
                ["stubs"] = stubs,
                ["unlinked"] = unlinked,
                ["junctionLanes"] = nodeLanes,
                ["ok"] = count == 0 ? (JToken)JValue.CreateNull() : unlinked == 0,
                ["state"] = count == 0 ? "lanes_not_generated"
                    : unlinked > 0 ? "lane_breaks"
                    : deadEnds == 0 ? "drivable" : "dangling_ends_only",
                ["places"] = places
            };
        }

        // A successor must leave its node roughly the way this lane arrives;
        // turning back down the opposite carriage of a two-way road is not
        // driving through. A missing curve counts as "unknown" and connects.
        private static bool Continues(Dictionary<PathNode, List<float2>> starts, PathNode end, float2 direction)
        {
            if (!starts.TryGetValue(end, out var list)) return false;
            if (direction.Equals(float2.zero)) return true;
            foreach (float2 candidate in list)
                if (candidate.Equals(float2.zero) || math.dot(candidate, direction) > 0.1f) return true;
            return false;
        }

        private static float2 StartDirection(EntityManager em, Entity lane)
        {
            if (!em.HasComponent<Game.Net.Curve>(lane)) return float2.zero;
            Bezier4x3 c = em.GetComponentData<Game.Net.Curve>(lane).m_Bezier;
            return math.normalizesafe(c.b.xz - c.a.xz);
        }

        private static float2 EndDirection(EntityManager em, Entity lane)
        {
            if (!em.HasComponent<Game.Net.Curve>(lane)) return float2.zero;
            Bezier4x3 c = em.GetComponentData<Game.Net.Curve>(lane).m_Bezier;
            return math.normalizesafe(c.d.xz - c.c.xz);
        }

        // Which node of the edge the lane leaves by: the nearer end of its curve.
        private static Entity EndNode(EntityManager em, Entity edge, Entity lane)
        {
            if (!em.HasComponent<Game.Net.Edge>(edge) || !em.HasComponent<Game.Net.Curve>(edge)) return Entity.Null;
            var pair = em.GetComponentData<Game.Net.Edge>(edge);
            if (!em.HasComponent<Game.Net.Curve>(lane)) return pair.m_End;
            Bezier4x3 edgeCurve = em.GetComponentData<Game.Net.Curve>(edge).m_Bezier;
            float3 end = MathUtils.Position(em.GetComponentData<Game.Net.Curve>(lane).m_Bezier, 1f);
            float toStart = math.distance(end.xz, edgeCurve.a.xz);
            float toEnd = math.distance(end.xz, edgeCurve.d.xz);
            return toStart < toEnd ? pair.m_Start : pair.m_End;
        }

        // An edge that starts here can be driven away from the node; an edge
        // that also ends here leaves the road going nowhere.
        private static bool HasOutgoingEdge(EntityManager em, Entity node, Entity self)
        {
            if (!em.HasBuffer<ConnectedEdge>(node)) return false;
            foreach (ConnectedEdge connected in em.GetBuffer<ConnectedEdge>(node, true))
            {
                Entity other = connected.m_Edge;
                if (other == self || !em.Exists(other) || em.HasComponent<Deleted>(other) || em.HasComponent<Temp>(other)) continue;
                if (!em.HasComponent<Game.Net.Edge>(other)) continue;
                if (em.GetComponentData<Game.Net.Edge>(other).m_Start == node) return true;
            }
            return false;
        }
    }
}
