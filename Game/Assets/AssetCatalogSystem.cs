// Placemaker — asset catalog (GPL-3.0).
//
// Resolves prefab names to loaded prefab entities and collects the real asset data the city
// planner and the build audit read (footprint bounds, costs, net width, zone blocks).
//
// Phase: UIUpdate. GameSimulation does not tick while paused, and the catalog must be ready in
// the editor-like pause the player uses to plan. Rescans when the prefab count changes (asset
// packs/mods load late) and after every game load.

using System;
using System.Collections.Generic;
using System.Text;
using Colossal.Serialization.Entities;
using Game;
using Game.Common;
using Game.Prefabs;
using Placemaker.Core;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine.Scripting;

namespace Placemaker.Game.Assets
{
    public sealed class AssetCatalogSystem : GameSystemBase, IAssetCatalog
    {
        private const int RecheckFrames = 120;
        private static readonly IReadOnlyList<CatalogItem> Empty = Array.Empty<CatalogItem>();

        private PrefabSystem _prefabs;
        private EntityQuery _prefabQuery;
        private int _lastPrefabCount = -1;
        private int _framesSinceCheck;
        private bool _scanRequested = true;
        private bool _ready;
        private int _version;

        private readonly Dictionary<string, Entity> _allPrefabsByName = new Dictionary<string, Entity>(StringComparer.Ordinal);
        private Dictionary<string, AssetInfo> _infoMap = new Dictionary<string, AssetInfo>(StringComparer.Ordinal);

        public bool Ready => _ready;
        public int Version => _version;

        [Preserve]
        protected override void OnCreate()
        {
            base.OnCreate();
            _prefabs = World.GetOrCreateSystemManaged<PrefabSystem>();
            _prefabQuery = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<PrefabData>() },
                None = new[] { ComponentType.ReadOnly<Deleted>() },
            });
            Services.Assets = this;
        }

        [Preserve]
        protected override void OnDestroy()
        {
            if (ReferenceEquals(Services.Assets, this)) Services.Assets = null;
            base.OnDestroy();
        }

        protected override void OnGameLoadingComplete(Purpose purpose, GameMode mode)
        {
            base.OnGameLoadingComplete(purpose, mode);
            _scanRequested = true;
        }

        public void RequestRescan() => _scanRequested = true;

        /// <summary>
        /// (core) Prefab entities Placemaker registered itself (surface overlay copies, companions, lots). They never
        /// make the catalog rescan: counting the prefab entities it really created keeps the rescan check stable.
        /// </summary>
        private static int s_ownPrefabs;

        /// <summary>
        /// PrefabSystem.AddPrefab for one of our own prefabs, counting the prefab entities it really created (PrefabData, not
        /// Deleted: the same query the rescan check counts), so the next check subtracts them.
        /// </summary>
        public static bool AddOwnPrefab(PrefabSystem prefabs, PrefabBase prefab)
        {
            EntityQuery q = default;
            int before = -1;
            try
            {
                q = prefabs.World.EntityManager.CreateEntityQuery(new EntityQueryDesc
                {
                    All = new[] { ComponentType.ReadOnly<PrefabData>() },
                    None = new[] { ComponentType.ReadOnly<Deleted>() },
                });
                before = q.CalculateEntityCount();
            }
            catch (Exception) { before = -1; }
            bool ok = prefabs.AddPrefab(prefab);
            try
            {
                if (before >= 0) s_ownPrefabs += math.max(0, q.CalculateEntityCount() - before);
                if (before >= 0) q.Dispose();
            }
            catch (Exception) { }
            return ok;
        }

        /// <summary>Our own prefab (registered by Placemaker): never a catalogue item.</summary>
        public static bool IsOwnPrefabName(string name) => name != null && name.StartsWith("Placemaker ", StringComparison.Ordinal);

        [Preserve]
        protected override void OnUpdate()
        {
            if (!_scanRequested && ++_framesSinceCheck < RecheckFrames) return;
            _framesSinceCheck = 0;
            // (core) Our own prefabs (surface copies, companions, lots) never trigger a rescan.
            int count = _prefabQuery.CalculateEntityCount() - s_ownPrefabs;
            if (!_scanRequested && count == _lastPrefabCount) return;
            _scanRequested = false;
            _lastPrefabCount = count;
            try
            {
                Scan();
            }
            catch (Exception e)
            {
                Mod.Log.Error(e, "Placemaker asset scan failed; keeping the previous catalog");
            }
        }

        // ───────────────────────── IAssetCatalog ─────────────────────────

        /// <summary>(V12) The current mod only resolves concrete prefab names (whole-city planner); no asset lists.</summary>
        public IReadOnlyList<CatalogItem> Items(string category) => Empty;

        public Entity Resolve(AssetRef asset, string category)
        {
            var e = ResolveName(asset.Id, category);
            if (e != Entity.Null) return e;
            if (asset.Fallbacks != null)
                foreach (var f in asset.Fallbacks)
                {
                    e = ResolveName(f, category);
                    if (e != Entity.Null) return e;
                }
            return Entity.Null;
        }

        private Entity ResolveName(string name, string category)
        {
            if (string.IsNullOrEmpty(name)) return Entity.Null;
            if (_allPrefabsByName.TryGetValue(name, out var e) && Usable(e) && KindMatches(e, category)) return e;
            return Entity.Null;
        }

        private bool KindMatches(Entity e, string category)
        {
            if (string.IsNullOrEmpty(category)) return true;
            if (category.StartsWith("surface", StringComparison.Ordinal) || category.StartsWith("area.", StringComparison.Ordinal))
                return EntityManager.HasComponent<AreaGeometryData>(e);
            if (category.StartsWith("net.", StringComparison.Ordinal))
                return EntityManager.HasComponent<NetData>(e);
            if (category == AssetCategories.Zone) return EntityManager.HasComponent<ZoneData>(e);
            if (category == AssetCategories.Building) return EntityManager.HasComponent<BuildingData>(e);
            if (category == AssetCategories.Fence) return EntityManager.HasComponent<NetData>(e) || EntityManager.HasComponent<ObjectGeometryData>(e);
            // Objects: must be a real, non-building static object (mesh-less static objects crash).
            return EntityManager.HasComponent<ObjectGeometryData>(e) && !EntityManager.HasComponent<BuildingData>(e)
                && !EntityManager.HasComponent<PlaceholderObjectData>(e);
        }

        private bool Usable(Entity e) => e != Entity.Null && EntityManager.Exists(e) && !EntityManager.HasComponent<Deleted>(e);

        public Dictionary<string, AssetInfo> InfoMap() => new Dictionary<string, AssetInfo>(_infoMap, StringComparer.Ordinal);

        /// <summary>True when any loaded prefab has this name (missing-asset detection).</summary>
        public bool PrefabExists(string name) =>
            !string.IsNullOrEmpty(name) && _allPrefabsByName.TryGetValue(name, out var e) && Usable(e);

        public string NameOf(Entity prefab)
        {
            if (prefab == Entity.Null) return "";
            try { return _prefabs.TryGetPrefab<PrefabBase>(prefab, out var p) && p != null ? p.name : ""; }
            catch (Exception) { return ""; }
        }

        /// <summary>Maximum edge length of a net prefab (0 = unknown). CS2 rejects longer edges.</summary>
        public float MaxEdgeLength(Entity prefab)
        {
            if (prefab == Entity.Null || !EntityManager.HasComponent<NetGeometryData>(prefab)) return 0f;
            float max = EntityManager.GetComponentData<NetGeometryData>(prefab).m_EdgeLengthRange.max;
            return math.isfinite(max) && max > 1f ? max : 0f;
        }

        // ───────────────────────── scan ─────────────────────────

        private void Scan()
        {
            var allByName = new Dictionary<string, Entity>(StringComparer.Ordinal);
            var info = new Dictionary<string, AssetInfo>(StringComparer.Ordinal);
            int failed = 0;
            using var entities = _prefabQuery.ToEntityArray(Allocator.Temp);
            for (int i = 0; i < entities.Length; i++)
            {
                var entity = entities[i];
                try
                {
                    if (!_prefabs.TryGetPrefab<PrefabBase>(entity, out var prefab) || prefab == null || string.IsNullOrWhiteSpace(prefab.name)) continue;
                    if (!allByName.ContainsKey(prefab.name)) allByName[prefab.name] = entity;
                    if (IsOwnPrefabName(prefab.name)) continue;
                    if (EntityManager.HasComponent<ObjectGeometryData>(entity) || EntityManager.HasComponent<NetGeometryData>(entity)
                        || EntityManager.HasComponent<PlaceableNetData>(entity))
                        info[prefab.name] = Info(entity, prefab.name);
                }
                catch (Exception e)
                {
                    if (failed++ < 5) Mod.Log.Warn($"Placemaker skipped prefab {entity} while scanning assets: {e.Message}");
                }
            }
            var changed = !SameContent(allByName);
            _allPrefabsByName.Clear();
            foreach (var kv in allByName) _allPrefabsByName[kv.Key] = kv.Value;
            _infoMap = info;
            if (changed || !_ready) _version++;
            _ready = true;
            Mod.Log.Info($"Placemaker asset catalog v{_version}: {_allPrefabsByName.Count} prefab names, {_infoMap.Count} with geometry ({failed} skipped).");
        }

        private int _lastSignature;

        private bool SameContent(Dictionary<string, Entity> allByName)
        {
            unchecked
            {
                int sig = allByName.Count;
                foreach (var kv in allByName) sig = sig * 31 + kv.Key.GetHashCode() + kv.Value.Index;
                bool same = sig == _lastSignature && _ready;
                _lastSignature = sig;
                return same;
            }
        }

        private AssetInfo Info(Entity e, string name)
        {
            var info = new AssetInfo { Id = name };
            if (EntityManager.HasComponent<ObjectGeometryData>(e))
            {
                var g = EntityManager.GetComponentData<ObjectGeometryData>(e);
                info.BoundsMin = g.m_Bounds.min;
                info.BoundsMax = g.m_Bounds.max;
            }
            if (EntityManager.HasComponent<PlaceableObjectData>(e))
                info.Cost = EntityManager.GetComponentData<PlaceableObjectData>(e).m_ConstructionCost;
            if (EntityManager.HasComponent<NetGeometryData>(e))
                info.NetWidth = EntityManager.GetComponentData<NetGeometryData>(e).m_DefaultWidth;
            // (s26) Does the road carry zone blocks (BlockSystem.CreateBlocks needs RoadData.m_ZoneBlockPrefab)?
            if (EntityManager.HasComponent<global::Game.Prefabs.RoadData>(e))
                info.ZoneBlocks = EntityManager.GetComponentData<global::Game.Prefabs.RoadData>(e).m_ZoneBlockPrefab != Entity.Null ? (byte)1 : (byte)2;
            if (EntityManager.HasComponent<PlaceableNetData>(e))
            {
                // Nets are charged per rounded 8 m cell, max(1, round(len/8)) (NetUtils.GetConstructionCost); the UI's
                // "per km" figure is cost × 125. AssetInfo wants per metre.
                var p = EntityManager.GetComponentData<PlaceableNetData>(e);
                info.Cost = p.m_DefaultConstructionCost / 8f;
                info.Upkeep = p.m_DefaultUpkeepCost / 8f;
            }
            return info;
        }
    }
}
