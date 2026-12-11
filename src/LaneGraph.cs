using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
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
    // Read-only lane graph dump. The bridge's road commands only place prefabs and
    // curves; lane entities and lane-to-lane connections live in separate ECS data.
    // This command exposes that data so a clone can be diffed against its source.
    public sealed partial class Mod
    {
        private static readonly string[] LaneComponentNames =
        {
            "Game.Net.Lane", "Game.Net.CarLane", "Game.Net.EdgeLane",
            "Game.Net.ConnectionLane", "Game.Net.ParkingLane",
            "Game.Net.PedestrianLane", "Game.Net.TrackLane",
            "Game.Net.LaneConnection"
        };

        private JObject EdgeLanes(JObject args)
        {
            World w = RequireCity();
            EntityManager em = w.EntityManager;
            PrefabSystem prefabs = w.GetExistingSystemManaged<PrefabSystem>();
            Entity edge = new Entity { Index = RequiredInt(args, "index"), Version = RequiredInt(args, "version") };
            if (!em.Exists(edge)) throw new ArgumentException("edge_not_found");
            if (!em.HasBuffer<Game.Net.SubLane>(edge)) throw new ArgumentException("edge_has_no_sublanes");
            JArray rows = new JArray();
            var lanes = em.GetBuffer<Game.Net.SubLane>(edge, true);
            for (int i = 0; i < lanes.Length; i++)
            {
                Entity lane = lanes[i].m_SubLane;
                if (!em.Exists(lane)) continue;
                JObject row = new JObject
                {
                    ["laneIndex"] = i,
                    ["index"] = lane.Index,
                    ["version"] = lane.Version,
                    ["pathMethods"] = lanes[i].m_PathMethods.ToString()
                };
                if (em.HasComponent<PrefabRef>(lane))
                    row["prefab"] = prefabs.GetPrefabName(em.GetComponentData<PrefabRef>(lane).m_Prefab);
                if (em.HasComponent<Game.Net.CarLane>(lane))
                {
                    var car = em.GetComponentData<Game.Net.CarLane>(lane);
                    row["carLaneFlags"] = car.m_Flags.ToString();
                    row["speedLimit"] = car.m_SpeedLimit;
                }
                if (em.HasComponent<Game.Net.EdgeLane>(lane))
                {
                    var el = em.GetComponentData<Game.Net.EdgeLane>(lane);
                    row["edgeDelta"] = new JArray(el.m_EdgeDelta.x, el.m_EdgeDelta.y);
                    row["connectedStartCount"] = el.m_ConnectedStartCount;
                    row["connectedEndCount"] = el.m_ConnectedEndCount;
                }
                rows.Add(row);
            }
            return new JObject
            {
                ["edge"] = new JObject { ["index"] = edge.Index, ["version"] = edge.Version },
                ["lanes"] = rows
            };
        }

        private JObject LaneGraph(JObject args)
        {
            World w = RequireCity();
            EntityManager em = w.EntityManager;
            PrefabSystem prefabs = w.GetExistingSystemManaged<PrefabSystem>();
            float x = RequiredFloat(args, "x"), z = RequiredFloat(args, "z");
            float radius = RequiredFloat(args, "radius");
            if (radius <= 0 || radius > 2000) throw new ArgumentException("radius_must_be_0_to_2000");
            float2 center = new float2(x, z);
            JArray nodes = new JArray();

            using (var q = em.CreateEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<Game.Net.Node>() },
                None = new[] { ComponentType.ReadOnly<Temp>(), ComponentType.ReadOnly<Game.Common.Deleted>(), ComponentType.ReadOnly<Game.Common.Owner>() }
            }))
            using (var es = q.ToEntityArray(Allocator.Temp))
            {
                foreach (Entity e in es.ToArray().OrderBy(v => v.Index))
                {
                    Game.Net.Node node = em.GetComponentData<Game.Net.Node>(e);
                    if (math.distance(node.m_Position.xz, center) > radius) continue;
                    JObject row = new JObject
                    {
                        ["index"] = e.Index,
                        ["version"] = e.Version,
                        ["position"] = Vector(node.m_Position),
                        ["lanes"] = new JArray(),
                        ["modifiedLaneConnections"] = new JArray()
                    };
                    if (em.HasBuffer<Game.Net.SubLane>(e))
                    {
                        foreach (Game.Net.SubLane sub in em.GetBuffer<Game.Net.SubLane>(e, true))
                        {
                            Entity lane = sub.m_SubLane;
                            if (!em.Exists(lane)) continue;
                            ((JArray)row["lanes"]).Add(LaneRow(em, prefabs, lane, sub.m_PathMethods));
                        }
                    }
                    ReadTrafficConnections(em, e, (JArray)row["modifiedLaneConnections"]);
                    nodes.Add(row);
                    if (nodes.Count >= 512) break;
                }
            }
            return new JObject
            {
                ["nodes"] = nodes,
                ["trafficAssemblyLoaded"] = AppDomain.CurrentDomain.GetAssemblies().Any(a => a.GetName().Name == "Traffic"),
                ["laneConnections"] = "native Game.Net.LaneConnection plus Traffic ModifiedLaneConnections/GeneratedConnection"
            };
        }

        private JObject LaneRow(EntityManager em, PrefabSystem prefabs, Entity lane, PathMethod methods)
        {
            JObject row = new JObject
            {
                ["index"] = lane.Index,
                ["version"] = lane.Version,
                ["pathMethods"] = methods.ToString(),
                ["components"] = new JArray()
            };
            if (em.HasComponent<PrefabRef>(lane))
                row["prefab"] = prefabs.GetPrefabName(em.GetComponentData<PrefabRef>(lane).m_Prefab);
            JArray comps = (JArray)row["components"];
            foreach (string name in LaneComponentNames)
                if (HasComponentByName(em, lane, name)) comps.Add(name.Replace("Game.Net.", ""));

            if (em.HasComponent<Game.Net.CarLane>(lane))
            {
                Game.Net.CarLane car = em.GetComponentData<Game.Net.CarLane>(lane);
                row["carLaneFlags"] = car.m_Flags.ToString();
                row["speedLimit"] = car.m_SpeedLimit;
                row["carriagewayGroup"] = car.m_CarriagewayGroup;
            }
            if (em.HasComponent<Game.Net.EdgeLane>(lane))
            {
                Game.Net.EdgeLane edge = em.GetComponentData<Game.Net.EdgeLane>(lane);
                row["connectedStartCount"] = edge.m_ConnectedStartCount;
                row["connectedEndCount"] = edge.m_ConnectedEndCount;
                row["edgeDelta"] = new JObject { ["x"] = edge.m_EdgeDelta.x, ["y"] = edge.m_EdgeDelta.y };
            }
            if (em.HasComponent<Game.Net.ConnectionLane>(lane))
            {
                Game.Net.ConnectionLane conn = em.GetComponentData<Game.Net.ConnectionLane>(lane);
                row["connectionFlags"] = conn.m_Flags.ToString();
            }
            if (em.HasComponent<Game.Net.LaneConnection>(lane))
            {
                Game.Net.LaneConnection c = em.GetComponentData<Game.Net.LaneConnection>(lane);
                row["laneConnection"] = ConnectionRow(c);
            }
            return row;
        }

        private static JObject ConnectionRow(Game.Net.LaneConnection c)
        {
            return new JObject
            {
                ["startLane"] = new JObject { ["index"] = c.m_StartLane.Index, ["version"] = c.m_StartLane.Version },
                ["endLane"] = new JObject { ["index"] = c.m_EndLane.Index, ["version"] = c.m_EndLane.Version },
                ["startPosition"] = c.m_StartPosition,
                ["endPosition"] = c.m_EndPosition
            };
        }

        private static bool HasComponentByName(EntityManager em, Entity entity, string fullName)
        {
            Type t = Type.GetType(fullName + ", Game");
            if (t == null) return false;
            try { return em.HasComponent(entity, ComponentType.ReadOnly(t)); }
            catch { return false; }
        }

        // The Traffic mod keeps its manual lane-connector edits in a buffer on the
        // node; each element points at a data entity that owns GeneratedConnection
        // elements. Read it through reflection so the bridge does not take a hard
        // dependency on one Traffic version.
        private void ReadTrafficConnections(EntityManager em, Entity node, JArray output)
        {
            Type mlc = FindType("Traffic.Components.LaneConnections.ModifiedLaneConnections");
            if (mlc == null) return;
            object buffer = GetBuffer(em, node, mlc);
            if (buffer == null) return;
            Type gen = FindType("Traffic.Components.LaneConnections.GeneratedConnection");
            foreach (object item in (IEnumerable)buffer)
            {
                JObject row = Fields(item);
                Entity dataEntity = FieldEntity(item, "modifiedConnections");
                if (gen != null && dataEntity != Entity.Null && em.Exists(dataEntity))
                {
                    object generated = GetBuffer(em, dataEntity, gen);
                    JArray entries = new JArray();
                    if (generated != null)
                        foreach (object g in (IEnumerable)generated)
                            entries.Add(Fields(g));
                    row["generatedConnections"] = entries;
                }
                output.Add(row);
            }
        }

        private static Type FindType(string fullName)
        {
            foreach (Assembly a in AppDomain.CurrentDomain.GetAssemblies())
            {
                Type t = a.GetType(fullName, false);
                if (t != null) return t;
            }
            return null;
        }

        private static object GetBuffer(EntityManager em, Entity entity, Type element)
        {
            MethodInfo m = typeof(EntityManager).GetMethods()
                .FirstOrDefault(v => v.Name == "GetBuffer" && v.IsGenericMethodDefinition
                                     && v.GetParameters().Length == 2);
            if (m == null) return null;
            try { return m.MakeGenericMethod(element).Invoke(em, new object[] { entity, true }); }
            catch { return null; }
        }

        private static JObject Fields(object item)
        {
            JObject row = new JObject();
            if (item == null) return row;
            foreach (FieldInfo f in item.GetType().GetFields(BindingFlags.Public | BindingFlags.Instance))
                row[f.Name] = Value(f.GetValue(item));
            return row;
        }

        private static Entity FieldEntity(object item, string name)
        {
            FieldInfo f = item.GetType().GetField(name, BindingFlags.Public | BindingFlags.Instance);
            if (f != null && f.FieldType == typeof(Entity)) return (Entity)f.GetValue(item);
            return Entity.Null;
        }

        private static JToken Value(object value)
        {
            if (value == null) return JValue.CreateNull();
            if (value is Entity e)
                return new JObject { ["index"] = e.Index, ["version"] = e.Version };
            if (value is int2 i2) return new JArray(i2.x, i2.y);
            if (value is int4 i4) return new JArray(i4.x, i4.y, i4.z, i4.w);
            if (value is float2 f2) return new JArray(f2.x, f2.y);
            if (value is float3 f3) return new JArray(f3.x, f3.y, f3.z);
            if (value is float4 f4) return new JArray(f4.x, f4.y, f4.z, f4.w);
            if (value is float3x2 m) return new JArray(new JArray(m.c0.x, m.c0.y, m.c0.z), new JArray(m.c1.x, m.c1.y, m.c1.z));
            return JToken.FromObject(value);
        }
    }
}
