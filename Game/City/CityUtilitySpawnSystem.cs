// Placemaker — City mode (V4, V6 frame budget): spawn the planned utility / service buildings as
// ordinary game buildings.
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
//
// V6: one building's root definition and all its marker sub-nets (or all its children) are emitted
// together in one frame — GenerateObjectsSystem consumes them right after this system in the same
// phase, so a building must never be split across frames. Buildings themselves are scheduled one
// by one inside a per-frame main-thread budget, so a chunk with many buildings never stalls.

using System;
using System.Collections.Generic;
using System.Diagnostics;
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
            /// <summary>(V8) An outside-link building (train station / transformer station).</summary>
            public bool External;
            /// <summary>Log label (utility kind or service prefab name).</summary>
            public string Label;
        }

        private sealed class Item
        {
            public Request Req;
            public int State;           // 0 = emit root + marker subnets (atomic), 1 = wait for the building, 2 = emit children (batched), 3 = settle, 4 = done
            public int Frames;
            public int DoneFrame;
            public int WaitFrame = -1;
            public Entity Building;
            public int NextChild;
            public int ChildrenCount;
        }

        private const double SpawnerBudgetMs = 1.5;

        private static CityUtilitySpawnSystem _instance;
        private readonly List<Item> _items = new List<Item>();
        private readonly HashSet<Entity> _claimed = new HashSet<Entity>();
        private readonly Dictionary<Entity, List<Entity>> _byPrefab = new Dictionary<Entity, List<Entity>>();
        private EntityArchetype _defArch;
        private EntityQuery _buildingQuery;
        private TerrainSystem _terrain;
        private CityConfigurationSystem _city;
        private TerrainHeightData _heights;
        private ComponentLookup<NetGeometryData> _geomLookup;
        private bool _leftHand;
        private int _indexFrame = -1;
        private uint _seed;
        private int _runItems;
        private int _runFrames;
        private double _runWorstMs;

        /// <summary>Queue utility buildings for spawning (main thread).</summary>
        public static void Enqueue(List<Request> requests)
        {
            var s = _instance;
            if (s == null || requests == null) return;
            if (s._items.Count == 0)
            {
                s._runItems = 0;
                s._runFrames = 0;
                s._runWorstMs = 0;
                s._claimed.Clear();
            }
            foreach (var r in requests)
            {
                s._items.Add(new Item { Req = r, State = 0 });
                s._runItems++;
            }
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

        /// <summary>Drops every queued / unfinished spawn (build cancelled). Items already emitted stay in the world.</summary>
        public static void CancelAll()
        {
            var s = _instance;
            if (s == null) return;
            s._items.Clear();
            s._claimed.Clear();
            s._runItems = 0;
            s._runFrames = 0;
            s._runWorstMs = 0;
        }

        [Preserve]
        protected override void OnCreate()
        {
            base.OnCreate();
            _instance = this;
            _defArch = EntityManager.CreateArchetype(typeof(CreationDefinition), typeof(ObjectDefinition), typeof(Updated));
            _buildingQuery = EntityManager.CreateEntityQuery(
                ComponentType.ReadOnly<global::Game.Buildings.Building>(),
                ComponentType.ReadOnly<PrefabRef>(),
                ComponentType.ReadOnly<Transform>(),
                ComponentType.Exclude<Deleted>(), ComponentType.Exclude<Temp>());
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
            var sw = Stopwatch.StartNew();
            try
            {
                _heights = _terrain.GetHeightData(true);
                _geomLookup = GetComponentLookup<NetGeometryData>(true);
                _leftHand = _city.leftHandTraffic;

                for (int i = 0; i < _items.Count; i++)
                {
                    if (sw.Elapsed.TotalMilliseconds >= SpawnerBudgetMs) break;
                    var it = _items[i];
                    if (it.State >= 4) continue;
                    if (it.WaitFrame == UnityEngine.Time.frameCount) continue;
                    it.Frames++;
                    switch (it.State)
                    {
                        case 0:
                            EmitBuilding(it);
                            it.State = 1;
                            break;
                        case 1:
                            CheckBuilding(it);
                            break;
                        case 2:
                            EmitSubObjectsBatch(it);
                            break;
                        case 3:
                            if (UnityEngine.Time.frameCount >= it.DoneFrame) it.State = 4;
                            else it.WaitFrame = UnityEngine.Time.frameCount;
                            break;
                    }
                    if (it.State >= 4) continue;
                }
                _runFrames++;
                double frameMs = sw.Elapsed.TotalMilliseconds;
                if (frameMs > _runWorstMs) _runWorstMs = frameMs;
                if (_items.Count > 0 && _items[0].State >= 4)
                {
                    _items.RemoveAll(x => x.State >= 4);
                    if (_items.Count == 0)
                    {
                        Mod.Log.Info($"Placemaker city: spawner drained — {_runItems} building(s) over {_runFrames} frame(s), worst frame {_runWorstMs:F2} ms (budget {SpawnerBudgetMs:F1} ms/frame)");
                        _claimed.Clear();
                        _runItems = 0;
                        _runFrames = 0;
                        _runWorstMs = 0;
                    }
                }
            }
            catch (Exception e)
            {
                Mod.Log.Warn("Placemaker city: utility spawn failed: " + e.Message);
                _items.Clear();
                _claimed.Clear();
            }
        }

        private uint NextSeed()
        {
            _seed = _seed * 1664525u + 1013904223u;
            return _seed;
        }

        private string What(Item it) => it.Req.External ? "external building" : it.Req.Service ? "service" : "utility";

        /// <summary>Emit the root definition and all of its marker sub-nets in one frame (atomic for GenerateObjectsSystem).</summary>
        private void EmitBuilding(Item it)
        {
            var prefab = it.Req.Prefab;
            if (prefab == Entity.Null || !EntityManager.HasComponent<BuildingData>(prefab)) return;
            var bd = EntityManager.GetComponentData<BuildingData>(prefab);
            quaternion rot = quaternion.RotateY(it.Req.Yaw);
            float3 pos = it.Req.Position;
            try
            {
                float3 front = BuildingUtils.CalculateFrontPosition(new Transform { m_Position = pos, m_Rotation = rot }, bd.m_LotSize.y);
                float h = TerrainUtils.SampleHeight(ref _heights, new float3(front.x, 0f, front.z));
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
                    var sn = NetUtils.GetSubNet(subNets, k, _leftHand, ref _geomLookup);
                    CreateSubNet(sn.m_Prefab, sn.m_Curve, sn.m_NodeIndex, sn.m_ParentMesh, sn.m_Upgrades, nodePositions, pos, rot, owner);
                }
                Mod.Log.Info($"Placemaker city: {What(it)} sub-nets — {subNets.Length} marker subnet(s) for {it.Req.Label} at ({pos.x:F0},{pos.z:F0})");
            }
        }

        private void EnsureBuildingIndex()
        {
            int frame = UnityEngine.Time.frameCount;
            if (_indexFrame == frame) return;
            _indexFrame = frame;
            _byPrefab.Clear();
            using var buildings = _buildingQuery.ToEntityArray(Allocator.Temp);
            for (int k = 0; k < buildings.Length; k++)
            {
                var e = buildings[k];
                if (_claimed.Contains(e)) continue;
                var prefab = EntityManager.GetComponentData<PrefabRef>(e).m_Prefab;
                if (!_byPrefab.TryGetValue(prefab, out var list)) _byPrefab[prefab] = list = new List<Entity>();
                list.Add(e);
            }
        }

        /// <summary>Look for the live building this definition produced (once per frame per item).</summary>
        private void CheckBuilding(Item it)
        {
            EnsureBuildingIndex();
            Entity hit = Entity.Null;
            if (_byPrefab.TryGetValue(it.Req.Prefab, out var list))
            {
                float2 expect = new float2(it.Req.Position.x, it.Req.Position.z);
                for (int i = 0; i < list.Count; i++)
                {
                    var e = list[i];
                    if (_claimed.Contains(e)) continue;
                    var tr = EntityManager.GetComponentData<Transform>(e);
                    if (math.distance(new float2(tr.m_Position.x, tr.m_Position.z), expect) <= 12f) { hit = e; break; }
                }
            }
            if (hit == Entity.Null)
            {
                it.WaitFrame = UnityEngine.Time.frameCount;
                if (it.Frames > 180)
                {
                    Mod.Log.Warn($"Placemaker city: {What(it)} building '{it.Req.Label}' at ({it.Req.Position.x:F0},{it.Req.Position.z:F0}) did not appear");
                    it.State = 4;
                }
                return;
            }
            _claimed.Add(hit);
            it.Building = hit;
            var trh = EntityManager.GetComponentData<Transform>(hit);
            Mod.Log.Info($"Placemaker city: {What(it)} spawned — {it.Req.Label} at ({trh.m_Position.x:F0},{trh.m_Position.z:F0})");
            it.State = 2;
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
            if (nodeIndex.x >= 0 && nodePositions != null && nodeIndex.x < nodePositions.Count)
            {
                var p = nodePositions[nodeIndex.x];
                course.m_StartPosition.m_Position = ObjectUtils.LocalToWorld(ownerPos, ownerRot, p.xyz);
            }
            course.m_EndPosition.m_Position = course.m_Curve.d;
            course.m_EndPosition.m_Rotation = NetUtils.GetNodeRotation(MathUtils.EndTangent(course.m_Curve), ownerRot);
            course.m_EndPosition.m_CourseDelta = 1f;
            course.m_EndPosition.m_Elevation = curve.d.y;
            course.m_EndPosition.m_ParentMesh = parentMesh.y;
            if (nodeIndex.y >= 0 && nodePositions != null && nodeIndex.y < nodePositions.Count)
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

        /// <summary>The prefab's child objects (water pump intakes etc.) attached to the live building, at most one batch per frame.</summary>
        private void EmitSubObjectsBatch(Item it)
        {
            const int batch = 96;
            var prefab = it.Req.Prefab;
            if (!EntityManager.HasBuffer<global::Game.Prefabs.SubObject>(prefab))
            {
                Mod.Log.Info($"Placemaker city: {What(it)} children — 0 sub-object(s) for {it.Req.Label} at ({it.Req.Position.x:F0},{it.Req.Position.z:F0})");
                it.State = 3;
                it.DoneFrame = UnityEngine.Time.frameCount + 3;
                it.WaitFrame = UnityEngine.Time.frameCount;
                return;
            }
            var subs = EntityManager.GetBuffer<global::Game.Prefabs.SubObject>(prefab, true);
            var btr = EntityManager.GetComponentData<Transform>(it.Building);
            var ownerTf = new Transform { m_Position = btr.m_Position, m_Rotation = btr.m_Rotation };
            int end = Math.Min(subs.Length, it.NextChild + batch);
            for (int i = it.NextChild; i < end; i++)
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
                it.ChildrenCount++;
            }
            it.NextChild = end;
            if (it.NextChild >= subs.Length)
            {
                Mod.Log.Info($"Placemaker city: {What(it)} children — {it.ChildrenCount} sub-object(s) for {it.Req.Label} at ({it.Req.Position.x:F0},{it.Req.Position.z:F0})");
                it.State = 3;
                it.DoneFrame = UnityEngine.Time.frameCount + 3;
                it.WaitFrame = UnityEngine.Time.frameCount;
            }
        }
    }
}
