// Placemaker — City mode (V4): spawn the planned utility buildings as ordinary game buildings.
//
// The game's pipe / power grid only connects a service building through the marker sub-nets and
// child objects its prefab carries (WaterPipeBuildingGraphSystem looks for them in the building's
// SubNet buffer; the water pump draws from the WaterSource child objects). A plain ObjectDefinition
// from the build tool does not bring them, so these buildings are spawned the same way the game's
// ZoneSpawnSystem spawns growables: Permanent CreationDefinition + ObjectDefinition definitions in
// the simulation phase; the prefab's SubNet buffer becomes permanent marker net definitions with
// the same OwnerDefinition (GenerateObjects/GenerateNodes/GenerateEdges make them and attach them
// to the building), then the prefab's SubObject children become Permanent + Attach definitions
// parented to the live building (attached sub-objects register in the building's SubObject buffer).

using System;
using System.Collections.Generic;
using Colossal.Mathematics;
using Game;
using Game.Buildings;
using Game.City;
using Game.Common;
using Game.Net;
using Game.Objects;
using Game.Prefabs;
using Game.Simulation;
using Game.Tools;
using Placemaker.Core;
using Placemaker.Core.City;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine.Scripting;
using Transform = Game.Objects.Transform;

namespace Placemaker.Game.City
{
    public sealed class CityUtilitySpawnSystem : GameSystemBase
    {
        public struct Request
        {
            public Entity Prefab;
            public float3 Position;
            public float Yaw;
            public CityUtilityKind Kind;
            public int Chunk;
            /// <summary>(V5) A city service building (fire / police / health / school / garbage / deathcare / park).</summary>
            public bool Service;
            /// <summary>Log label (utility kind or service prefab name).</summary>
            public string Label;
        }

        private sealed class Item
        {
            public Request Req;
            public int State;           // 0 = emit building, 1 = wait for the building entity, 2 = emit its children, 3 = settle, 4 = done
            public int Frames;
            public int DoneFrame;
            public Entity Building;
        }

        private static CityUtilitySpawnSystem _instance;
        private readonly List<Item> _items = new List<Item>();
        private EntityArchetype _defArch;
        private TerrainSystem _terrain;
        private CityConfigurationSystem _city;
        private uint _seed;

        /// <summary>Queue utility buildings for spawning (main thread).</summary>
        public static void Enqueue(List<Request> requests)
        {
            var s = _instance;
            if (s == null || requests == null) return;
            foreach (var r in requests) s._items.Add(new Item { Req = r, State = 0 });
        }

        /// <summary>True while a chunk still waits for its buildings / children to be emitted and settled.</summary>
        public static bool BusyForChunk(int chunk)
        {
            var s = _instance;
            if (s == null) return false;
            foreach (var it in s._items)
                if (it.Req.Chunk == chunk && it.State < 4) return true;
            return false;
        }

        [Preserve]
        protected override void OnCreate()
        {
            base.OnCreate();
            _instance = this;
            _defArch = EntityManager.CreateArchetype(typeof(CreationDefinition), typeof(ObjectDefinition), typeof(Updated));
            _terrain = World.GetOrCreateSystemManaged<TerrainSystem>();
            _city = World.GetOrCreateSystemManaged<CityConfigurationSystem>();
        }

        [Preserve]
        protected override void OnDestroy()
        {
            if (_instance == this) _instance = null;
            base.OnDestroy();
        }

        [Preserve]
        protected override void OnUpdate()
        {
            if (_items.Count == 0) return;
            try
            {
                var heights = _terrain.GetHeightData(true);
                var geomLookup = GetComponentLookup<NetGeometryData>(true);
                bool lefthand = _city.leftHandTraffic;

                EntityQuery bq = default;
                NativeArray<Entity> buildings = default;
                bool haveQuery = false;
                var used = new HashSet<Entity>();

                for (int i = 0; i < _items.Count; i++)
                {
                    var it = _items[i];
                    it.Frames++;
                    if (it.State == 0)
                    {
                        EmitBuilding(it, ref heights, lefthand, ref geomLookup);
                        it.State = 1;
                    }
                    else if (it.State == 1)
                    {
                        if (!haveQuery)
                        {
                            bq = EntityManager.CreateEntityQuery(ComponentType.ReadOnly<global::Game.Buildings.Building>(), ComponentType.ReadOnly<PrefabRef>(), ComponentType.ReadOnly<Transform>(), ComponentType.Exclude<Deleted>(), ComponentType.Exclude<Temp>());
                            buildings = bq.ToEntityArray(Allocator.Temp);
                            haveQuery = true;
                        }
                        Entity hit = Entity.Null;
                        for (int k = 0; k < buildings.Length && hit == Entity.Null; k++)
                        {
                            var e = buildings[k];
                            if (used.Contains(e) || EntityManager.GetComponentData<PrefabRef>(e).m_Prefab != it.Req.Prefab) continue;
                            var tr = EntityManager.GetComponentData<Transform>(e);
                            if (math.distance(new float2(tr.m_Position.x, tr.m_Position.z), new float2(it.Req.Position.x, it.Req.Position.z)) <= 12f)
                                hit = e;
                        }
                        if (hit == Entity.Null)
                        {
                            if (it.Frames > 180) { Mod.Log.Warn($"Placemaker city: " + (it.Req.Service ? "service" : "utility") + $" building '{it.Req.Label}' at ({it.Req.Position.x:F0},{it.Req.Position.z:F0}) did not appear"); it.State = 4; }
                            continue;
                        }
                        used.Add(hit);
                        it.Building = hit;
                        var trh = EntityManager.GetComponentData<Transform>(hit);
                        Mod.Log.Info($"Placemaker city: " + (it.Req.Service ? "service" : "utility") + $" spawned — {it.Req.Label} at ({trh.m_Position.x:F0},{trh.m_Position.z:F0})");
                        it.State = 2;
                    }
                    else if (it.State == 2)
                    {
                        int kids = EmitSubObjects(it);
                        Mod.Log.Info($"Placemaker city: " + (it.Req.Service ? "service" : "utility") + $" children — {kids} sub-object(s) for {it.Req.Label} at ({it.Req.Position.x:F0},{it.Req.Position.z:F0})");
                        it.State = 3;
                        it.DoneFrame = UnityEngine.Time.frameCount + 3;
                    }
                    else if (it.State == 3)
                    {
                        if (UnityEngine.Time.frameCount >= it.DoneFrame) it.State = 4;
                    }
                }
                if (haveQuery) buildings.Dispose();
                _items.RemoveAll(x => x.State >= 4);
            }
            catch (Exception e)
            {
                Mod.Log.Warn("Placemaker city: utility spawn failed: " + e.Message);
                _items.Clear();
            }
        }

        private uint NextSeed()
        {
            _seed = _seed * 1664525u + 1013904223u;
            return _seed;
        }

        private void EmitBuilding(Item it, ref TerrainHeightData heights, bool lefthand, ref ComponentLookup<NetGeometryData> geomLookup)
        {
            var prefab = it.Req.Prefab;
            if (prefab == Entity.Null || !EntityManager.HasComponent<BuildingData>(prefab)) return;
            var bd = EntityManager.GetComponentData<BuildingData>(prefab);
            quaternion rot = quaternion.RotateY(it.Req.Yaw);
            float3 pos = it.Req.Position;
            try
            {
                float3 front = BuildingUtils.CalculateFrontPosition(new Transform { m_Position = pos, m_Rotation = rot }, bd.m_LotSize.y);
                float h = TerrainUtils.SampleHeight(ref heights, new float3(front.x, 0f, front.z));
                if (math.isfinite(h)) pos.y = h;
                if (EntityManager.HasComponent<PlaceableObjectData>(prefab))
                {
                    var pod = EntityManager.GetComponentData<PlaceableObjectData>(prefab);
                    if ((pod.m_Flags & (global::Game.Objects.PlacementFlags.Shoreline | global::Game.Objects.PlacementFlags.Floating)) == 0) pos.y += pod.m_PlacementOffset.y;
                }
            }
            catch (Exception) { }

            var def = new CreationDefinition { m_Prefab = prefab, m_RandomSeed = (int)NextSeed() };
            def.m_Flags |= CreationFlags.Permanent;
            var obj = new ObjectDefinition
            {
                m_ParentMesh = -1, m_Position = pos, m_Rotation = rot, m_LocalPosition = pos, m_LocalRotation = rot,
                m_Probability = 100, m_PrefabSubIndex = -1, m_Scale = 1f, m_Intensity = 1f,
            };
            var e = EntityManager.CreateEntity(_defArch);
            EntityManager.SetComponentData(e, def);
            EntityManager.SetComponentData(e, obj);

            var owner = new OwnerDefinition { m_Prefab = prefab, m_Position = pos, m_Rotation = rot };
            // marker sub-nets of the prefab (water pipe / electricity connection nodes): Permanent, same owner
            if (EntityManager.HasBuffer<global::Game.Prefabs.SubNet>(prefab))
            {
                var subNets = EntityManager.GetBuffer<global::Game.Prefabs.SubNet>(prefab, true);
                var nodePositions = new List<float4>();
                for (int i = 0; i < subNets.Length; i++)
                {
                    var sn = subNets[i];
                    if (sn.m_NodeIndex.x >= 0)
                    {
                        while (nodePositions.Count <= sn.m_NodeIndex.x) nodePositions.Add(default);
                        var p = nodePositions[sn.m_NodeIndex.x];
                        p += new float4(sn.m_Curve.a, 1f);
                        nodePositions[sn.m_NodeIndex.x] = p;
                    }
                    if (sn.m_NodeIndex.y >= 0)
                    {
                        while (nodePositions.Count <= sn.m_NodeIndex.y) nodePositions.Add(default);
                        var p = nodePositions[sn.m_NodeIndex.y];
                        p += new float4(sn.m_Curve.d, 1f);
                        nodePositions[sn.m_NodeIndex.y] = p;
                    }
                }
                for (int j = 0; j < nodePositions.Count; j++) { var p = nodePositions[j]; nodePositions[j] = p / math.max(1f, p.w); }
                for (int k = 0; k < subNets.Length; k++)
                {
                    var sn = NetUtils.GetSubNet(subNets, k, lefthand, ref geomLookup);
                    CreateSubNet(sn.m_Prefab, sn.m_Curve, sn.m_NodeIndex, sn.m_ParentMesh, sn.m_Upgrades, nodePositions, pos, rot, owner);
                }
                Mod.Log.Info($"Placemaker city: " + (it.Req.Service ? "service" : "utility") + $" sub-nets — {subNets.Length} marker subnet(s) for {it.Req.Label} at ({pos.x:F0},{pos.z:F0})");
            }
        }

        private void CreateSubNet(Entity netPrefab, Bezier4x3 curve, int2 nodeIndex, int2 parentMesh, CompositionFlags upgrades, List<float4> nodePositions, float3 ownerPos, quaternion ownerRot, OwnerDefinition owner)
        {
            var def = new CreationDefinition { m_Prefab = netPrefab, m_RandomSeed = (int)NextSeed() };
            def.m_Flags |= CreationFlags.Permanent;
            var course = default(NetCourse);
            course.m_Curve = ObjectUtils.LocalToWorld(ownerPos, ownerRot, curve);
            course.m_StartPosition.m_Position = course.m_Curve.a;
            course.m_StartPosition.m_Rotation = NetUtils.GetNodeRotation(MathUtils.StartTangent(course.m_Curve), ownerRot);
            course.m_StartPosition.m_CourseDelta = 0f;
            course.m_StartPosition.m_Elevation = curve.a.y;
            course.m_StartPosition.m_ParentMesh = parentMesh.x;
            if (nodeIndex.x >= 0 && nodeIndex.x < nodePositions.Count)
            {
                var p = nodePositions[nodeIndex.x];
                course.m_StartPosition.m_Position = ObjectUtils.LocalToWorld(ownerPos, ownerRot, p.xyz);
            }
            course.m_EndPosition.m_Position = course.m_Curve.d;
            course.m_EndPosition.m_Rotation = NetUtils.GetNodeRotation(MathUtils.EndTangent(course.m_Curve), ownerRot);
            course.m_EndPosition.m_CourseDelta = 1f;
            course.m_EndPosition.m_Elevation = curve.d.y;
            course.m_EndPosition.m_ParentMesh = parentMesh.y;
            if (nodeIndex.y >= 0 && nodeIndex.y < nodePositions.Count)
            {
                var p = nodePositions[nodeIndex.y];
                course.m_EndPosition.m_Position = ObjectUtils.LocalToWorld(ownerPos, ownerRot, p.xyz);
            }
            course.m_Length = MathUtils.Length(course.m_Curve);
            course.m_FixedIndex = -1;
            course.m_StartPosition.m_Flags |= CoursePosFlags.IsFirst | CoursePosFlags.DisableMerge;
            course.m_EndPosition.m_Flags |= CoursePosFlags.IsLast | CoursePosFlags.DisableMerge;
            if (course.m_StartPosition.m_Position.Equals(course.m_EndPosition.m_Position))
            {
                course.m_StartPosition.m_Flags |= CoursePosFlags.IsLast;
                course.m_EndPosition.m_Flags |= CoursePosFlags.IsFirst;
            }

            var e = EntityManager.CreateEntity();
            EntityManager.AddComponentData(e, def);
            EntityManager.AddComponentData(e, new Updated());
            EntityManager.AddComponentData(e, owner);
            EntityManager.AddComponentData(e, course);
            if (upgrades != default(CompositionFlags))
                EntityManager.AddComponentData(e, new Upgraded { m_Flags = upgrades });
        }

        /// <summary>The prefab's child objects (water pump intakes etc.) attached to the live building.</summary>
        private int EmitSubObjects(Item it)
        {
            var prefab = it.Req.Prefab;
            if (!EntityManager.HasBuffer<global::Game.Prefabs.SubObject>(prefab)) return 0;
            var subs = EntityManager.GetBuffer<global::Game.Prefabs.SubObject>(prefab, true);
            var btr = EntityManager.GetComponentData<Transform>(it.Building);
            var ownerTf = new Transform { m_Position = btr.m_Position, m_Rotation = btr.m_Rotation };
            int n = 0;
            for (int i = 0; i < subs.Length; i++)
            {
                var sub = subs[i];
                if (sub.m_Prefab == Entity.Null) continue;
                var world = ObjectUtils.LocalToWorld(ownerTf, sub.m_Position, sub.m_Rotation);
                var def = new CreationDefinition
                {
                    m_Prefab = sub.m_Prefab, m_Attached = it.Building,
                    m_Flags = CreationFlags.Permanent | CreationFlags.Attach, m_RandomSeed = (int)NextSeed(),
                };
                var obj = new ObjectDefinition
                {
                    m_ParentMesh = -1, m_Position = world.m_Position, m_Rotation = world.m_Rotation,
                    m_LocalPosition = sub.m_Position, m_LocalRotation = sub.m_Rotation,
                    m_Probability = 100, m_PrefabSubIndex = -1, m_Scale = 1f, m_Intensity = 1f,
                };
                var e = EntityManager.CreateEntity(_defArch);
                EntityManager.SetComponentData(e, def);
                EntityManager.SetComponentData(e, obj);
                n++;
            }
            return n;
        }
    }
}
