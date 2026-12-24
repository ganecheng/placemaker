// Placemaker — City mode: main-thread snapshot of the world for the city-scale planner (GPL-3.0).
//
// Copies what Core/City/CityLayout needs into a plain CitySite: a terrain height grid and a
// water-depth grid over the scope, existing ground nets (as cubic curves with widths), building
// footprints, and (whole map) the four road outside connections with the nearest outside net
// edge to attach a highway to. Runs on the main thread once per plan request; QueryNets is also
// used while building chunks to attach new roads to roads an earlier chunk already built.

using System;
using System.Collections.Generic;
using Colossal.Collections;
using Colossal.Mathematics;
using Game.City;
using Game.Common;
using Game.Net;
using Game.Objects;
using Game.Prefabs;
using Game.Simulation;
using Game.Tools;
using Placemaker.Core;
using Placemaker.Core.City;
using Placemaker.Game.Selection;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

namespace Placemaker.Game.City
{
    public sealed class CitySiteCaptureService
    {
        private const int SiteNetCap = 8000;
        private const int ObstacleCap = 4000;

        private readonly EntityManager _em;
        private readonly World _world;
        private readonly TerrainSystem _terrain;
        private readonly WaterSystem _water;
        private readonly global::Game.Net.SearchSystem _netSearch;
        private readonly global::Game.Objects.SearchSystem _objectSearch;
        private readonly CityConfigurationSystem _cityConfig;

        public CitySiteCaptureService(EntityManager em, World world)
        {
            _em = em;
            _world = world;
            _terrain = world.GetOrCreateSystemManaged<TerrainSystem>();
            _water = world.GetOrCreateSystemManaged<WaterSystem>();
            _netSearch = world.GetOrCreateSystemManaged<global::Game.Net.SearchSystem>();
            _objectSearch = world.GetOrCreateSystemManaged<global::Game.Objects.SearchSystem>();
            _cityConfig = world.GetOrCreateSystemManaged<CityConfigurationSystem>();
        }

        public CitySite Capture(CityScope scope, out double siteMs, out int nets, out int obstacles, out int gates)
        {
            double t0 = UnityEngine.Time.realtimeSinceStartupAsDouble;
            var rect = scope.Bounds;
            float size = scope.SizeMeters;
            float cell = math.max(8f, size / 512f);
            var site = CitySite.Create(rect.Min, rect.Max, cell);

            try
            {
                var heights = _terrain.GetHeightData();
                for (int j = 0; j < site.NZ; j++)
                {
                    float z = rect.Min.y + j * cell;
                    for (int i = 0; i < site.NX; i++)
                        site.SetHeight(i, j, TerrainUtils.SampleHeight(ref heights, new float3(rect.Min.x + i * cell, 0f, z)));
                }
            }
            catch (Exception e)
            {
                Mod.Log.Warn("Placemaker city: height capture failed: " + e.Message);
            }
            try
            {
                var surfaces = _water.GetSurfacesData(out var deps);
                deps.Complete();
                for (int j = 0; j < site.NZ; j++)
                {
                    float z = rect.Min.y + j * cell;
                    for (int i = 0; i < site.NX; i++)
                        site.SetWater(i, j, WaterUtils.SampleDepth(ref surfaces, new float3(rect.Min.x + i * cell, 0f, z)));
                }
            }
            catch (Exception e)
            {
                Mod.Log.Warn("Placemaker city: water capture failed (" + e.Message + "); assuming dry ground");
            }
            try
            {
                var ground = _world.GetOrCreateSystemManaged<GroundWaterSystem>();
                var map = ground.GetMap(true, out var gdeps);
                gdeps.Complete();
                float maxGw = 0f;
                int wet = 0;
                for (int j = 0; j < site.NZ; j++)
                {
                    float z = rect.Min.y + j * cell;
                    for (int i = 0; i < site.NX; i++)
                    {
                        var gw = GroundWaterSystem.GetGroundWater(new float3(rect.Min.x + i * cell, 0f, z), map);
                        float amount = gw.m_Amount;
                        site.SetGround(i, j, amount);
                        if (amount > maxGw) maxGw = amount;
                        if (amount > 500f) wet++;
                    }
                }
                Mod.Log.Info($"Placemaker city: groundwater {site.NX}x{site.NZ}: max amount {maxGw:F0}, {wet} nodes above 500 (of {site.NX * site.NZ})");
            }
            catch (Exception e)
            {
                Mod.Log.Warn("Placemaker city: groundwater capture failed (" + e.Message + "); assuming no groundwater");
            }

            float margin = scope.Kind == CityScopeKind.WholeMap ? 250f : 150f;   // V5: nearby roads within external reach
            var netList = QueryNets(rect.Min - new float2(margin), rect.Max + new float2(margin), SiteNetCap);
            site.Nets.AddRange(netList);
            nets = site.Nets.Count;
            obstacles = CaptureObstacles(rect.Min, rect.Max, site);
            gates = 0;
            if (scope.Kind == CityScopeKind.WholeMap)
            {
                CaptureGates(site);
                gates = site.Gates.Count;
            }
            site.LeftHandTraffic = _cityConfig != null && _cityConfig.leftHandTraffic;
            siteMs = (UnityEngine.Time.realtimeSinceStartupAsDouble - t0) * 1000.0;
            return site;
        }

        // ───────────────────────── nets ─────────────────────────

        /// <summary>Ground nets intersecting the box (plain snapshot; call on the main thread).</summary>
        public List<CitySiteNet> QueryNets(float2 min, float2 max, int cap)
        {
            var result = new List<CitySiteNet>();
            if (_netSearch == null) return result;
            var tree = _netSearch.GetNetSearchTree(true, out var deps);
            deps.Complete();
            var results = new NativeList<Entity>(64, Allocator.Temp);
            try
            {
                var it = new NetIterator { Bounds = new Bounds2(min, max), Results = results };
                tree.Iterate(ref it);
                var seen = new HashSet<Entity>();
                for (int i = 0; i < results.Length && result.Count < cap; i++)
                {
                    var e = results[i];
                    if (!seen.Add(e) || !_em.HasComponent<Edge>(e) || !_em.HasComponent<Curve>(e)) continue;
                    if (_em.HasComponent<Temp>(e) || _em.HasComponent<Deleted>(e)) continue;
                    var c = _em.GetComponentData<Curve>(e).m_Bezier;
                    float width = 8f;
                    bool elevated = false;
                    if (_em.HasComponent<Composition>(e))
                    {
                        var comp = _em.GetComponentData<Composition>(e).m_Edge;
                        if (comp != Entity.Null && _em.HasComponent<NetCompositionData>(comp))
                        {
                            var data = _em.GetComponentData<NetCompositionData>(comp);
                            width = data.m_Width;
                            if ((data.m_Flags.m_General & (CompositionFlags.General.Elevated | CompositionFlags.General.Tunnel)) != 0) elevated = true;
                        }
                    }
                    if (elevated) continue;
                    var prefab = _em.HasComponent<PrefabRef>(e) ? _em.GetComponentData<PrefabRef>(e).m_Prefab : Entity.Null;
                    bool isRoad = _em.HasComponent<Road>(e);
                    bool oneWay = false;
                    if (isRoad && prefab != Entity.Null && _em.HasComponent<RoadData>(prefab))
                    {
                        var flags = _em.GetComponentData<RoadData>(prefab).m_Flags;
                        oneWay = (flags & (global::Game.Prefabs.RoadFlags.DefaultIsForward | global::Game.Prefabs.RoadFlags.DefaultIsBackward)) != 0;
                    }
                    result.Add(new CitySiteNet
                    {
                        Id = EntityIds.Pack(e),
                        A = c.a, B = c.b, C = c.c, D = c.d,
                        Width = width,
                        IsRoad = isRoad,
                        IsOneWay = oneWay,
                    });
                }
            }
            finally { results.Dispose(); }
            return result;
        }

        private struct NetIterator : INativeQuadTreeIterator<Entity, QuadTreeBoundsXZ>
        {
            public Bounds2 Bounds;
            public NativeList<Entity> Results;
            public bool Intersect(QuadTreeBoundsXZ bounds) => MathUtils.Intersect(bounds.m_Bounds.xz, Bounds);
            public void Iterate(QuadTreeBoundsXZ bounds, Entity e)
            {
                if (MathUtils.Intersect(bounds.m_Bounds.xz, Bounds)) Results.Add(e);
            }
        }

        // ───────────────────────── obstacles (existing buildings) ─────────────────────────

        private int CaptureObstacles(float2 min, float2 max, CitySite site)
        {
            if (_objectSearch == null) return 0;
            var tree = _objectSearch.GetStaticSearchTree(true, out var deps);
            deps.Complete();
            var results = new NativeList<Entity>(64, Allocator.Temp);
            int count = 0;
            try
            {
                var it = new NetIterator { Bounds = new Bounds2(min, max), Results = results };
                tree.Iterate(ref it);
                var seen = new HashSet<Entity>();
                for (int i = 0; i < results.Length && site.Obstacles.Count < ObstacleCap; i++)
                {
                    var e = results[i];
                    if (!seen.Add(e)) continue;
                    if (!BuildingFootprints.IsBuilding(_em, e)) continue;
                    BuildingFootprints.Of(_em, e, out var lot, out var footprint);
                    if (lot != null)
                    {
                        site.Obstacles.Add(Quad(lot));
                        count++;
                    }
                    if (footprint != null && site.Obstacles.Count < ObstacleCap)
                    {
                        site.Obstacles.Add(Quad(footprint));
                        count++;
                    }
                }
            }
            finally { results.Dispose(); }
            return count;
        }

        private static CitySiteQuad Quad(float2[] q) => new CitySiteQuad { A = q[0], B = q[1], C = q[2], D = q[3] };

        // ───────────────────────── outside road connections (gates) ─────────────────────────

        private void CaptureGates(CitySite site)
        {
            using var q = _em.CreateEntityQuery(ComponentType.ReadOnly<global::Game.Objects.OutsideConnection>(),
                ComponentType.ReadOnly<global::Game.Objects.Transform>(), ComponentType.Exclude<Deleted>());
            using var arr = q.ToEntityArray(Allocator.Temp);
            for (int i = 0; i < arr.Length; i++)
            {
                var e = arr[i];
                if (!_em.HasComponent<PrefabRef>(e)) continue;
                var prefab = _em.GetComponentData<PrefabRef>(e).m_Prefab;
                if (!_em.HasComponent<OutsideConnectionData>(prefab)) continue;
                string type = _em.GetComponentData<OutsideConnectionData>(prefab).m_Type.ToString();
                if (type != "Road") continue;
                var tr = _em.GetComponentData<global::Game.Objects.Transform>(e);
                float2 at = new float2(tr.m_Position.x, tr.m_Position.z);
                var near = QueryNets(at - new float2(90f), at + new float2(90f), 300);
                long bestId = -1;
                float2 bestPoint = at;
                float bestDist = 60f;
                bool bestRoad = false;
                float bestWidth = 0f;
                foreach (var n in near)
                {
                    float2 hit = NearestOnCubic(n, at, out float d);
                    // prefer a real road carrying the outside connection; skip unrelated rails/paths when a road is near
                    if (d < bestDist && (n.IsRoad || !bestRoad))
                    {
                        bestDist = d; bestId = n.Id; bestPoint = hit; bestRoad = n.IsRoad; bestWidth = n.Width;
                    }
                }
                site.Gates.Add(new CityGate
                {
                    Name = "R" + (site.Gates.Count + 1),
                    Point = bestId >= 0 ? bestPoint : at,
                    AttachId = bestId,
                });
                Mod.Log.Info($"Placemaker city: road outside connection at ({at.x:F0},{at.y:F0}) -> net {(bestId >= 0 ? (bestRoad ? "road" : "non-road") : "none")} d={bestDist:F1} m width={bestWidth:F1} attach={(bestId >= 0 ? "yes" : "no")}");
            }
        }

        public static float2 NearestOnCubic(float3 a, float3 b, float3 c, float3 d, float2 p, out float distance, int samples = 24)
        {
            float best = float.MaxValue;
            float2 bestP = a.xz;
            float2 prev = a.xz;
            for (int k = 1; k <= samples; k++)
            {
                float2 cur = Composer.Bezier(a, b, c, d, k / (float)samples).xz;
                float2 ab = cur - prev;
                float l2 = math.lengthsq(ab);
                float t = l2 > 1e-8f ? math.clamp(math.dot(p - prev, ab) / l2, 0f, 1f) : 0f;
                float2 hit = prev + ab * t;
                float dist = math.distance(p, hit);
                if (dist < best) { best = dist; bestP = hit; }
                prev = cur;
            }
            distance = best;
            return bestP;
        }

        private static float2 NearestOnCubic(CitySiteNet n, float2 p, out float distance) => NearestOnCubic(n.A, n.B, n.C, n.D, p, out distance);
    }
}
