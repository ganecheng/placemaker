// Placemaker — City mode: main-thread snapshot of the world for the city-scale planner (GPL-3.0).
//
// Copies what Core/City/CityLayout needs into a plain CitySite: a terrain height grid, a
// water-depth grid, groundwater, existing ground nets (as cubic curves with widths), building
// footprints, and (whole map) the road outside connections with the nearest outside net edge to
// attach a highway to. (V6) Whole-map capture runs as a frame-budgeted stream (BeginCapture /
// Step) so the main thread never stalls for the whole snapshot; QueryNets is also used while
// building chunks to attach new roads to roads an earlier chunk already built.

using System;
using System.Collections.Generic;
using System.Diagnostics;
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
    /// <summary>(V6) One streamed site capture: call Step once per frame until Done.</summary>
    public sealed class CityCaptureJob
    {
        public CityScope Scope;
        public CitySite Site;
        public float2 RectMin, RectMax;
        public float Cell;
        /// <summary>0 heights, 1 water, 2 groundwater, 3 nets, 4 obstacles, 5 gates, 6 done.</summary>
        public int Phase;
        public int Row;
        public int Col;
        public int Box;
        public float Progress;
        public double SiteMs;
        public int Nets, Obstacles, Gates;
        public float MaxGroundwater;
        public int WetGroundwater;
        public bool Done;
        public double StartedAt;
        internal bool HeightFailed, WaterFailed, GroundFailed;
        internal readonly HashSet<long> NetIds = new HashSet<long>();
        internal readonly HashSet<Entity> ObstacleSeen = new HashSet<Entity>();
    }

    public sealed class CitySiteCaptureService
    {
        private const int SiteNetCap = 8000;
        private const int ObstacleCap = 4000;
        private const int BoxesPerAxis = 8;

        private readonly EntityManager _em;
        private readonly World _world;
        private readonly TerrainSystem _terrain;
        private readonly WaterSystem _water;
        private readonly GroundWaterSystem _ground;
        private readonly global::Game.Net.SearchSystem _netSearch;
        private readonly global::Game.Objects.SearchSystem _objectSearch;
        private readonly CityConfigurationSystem _cityConfig;

        public CitySiteCaptureService(EntityManager em, World world)
        {
            _em = em;
            _world = world;
            _terrain = world.GetOrCreateSystemManaged<TerrainSystem>();
            _water = world.GetOrCreateSystemManaged<WaterSystem>();
            _ground = world.GetOrCreateSystemManaged<GroundWaterSystem>();
            _netSearch = world.GetOrCreateSystemManaged<global::Game.Net.SearchSystem>();
            _objectSearch = world.GetOrCreateSystemManaged<global::Game.Objects.SearchSystem>();
            _cityConfig = world.GetOrCreateSystemManaged<CityConfigurationSystem>();
        }

        /// <summary>Blocking capture (tests / small synchronous callers): runs the stream to completion.</summary>
        public CitySite Capture(CityScope scope, out double siteMs, out int nets, out int obstacles, out int gates)
        {
            var job = BeginCapture(scope);
            while (!job.Done) Step(job, 60_000.0);
            siteMs = job.SiteMs;
            nets = job.Nets;
            obstacles = job.Obstacles;
            gates = job.Gates;
            return job.Site;
        }

        public CityCaptureJob BeginCapture(CityScope scope)
        {
            double t0 = UnityEngine.Time.realtimeSinceStartupAsDouble;
            var rect = scope.Bounds;
            float size = scope.SizeMeters;
            float cell = math.max(8f, size / 512f);
            var site = CitySite.Create(rect.Min, rect.Max, cell);
            return new CityCaptureJob
            {
                Scope = scope, Site = site, RectMin = rect.Min, RectMax = rect.Max, Cell = cell,
                Phase = 0, Row = 0, Col = 0, Box = 0, Progress = 0f, StartedAt = t0,
            };
        }

        /// <summary>(V6) Advance a streamed capture for at most ~budgetMs of main-thread work (at least one unit).</summary>
        public void Step(CityCaptureJob job, double budgetMs = 3.5)
        {
            if (job == null || job.Done) return;
            var sw = Stopwatch.StartNew();
            // one unit always makes progress, even if a single unit costs more than the budget
            int guard = 0;
            while (!job.Done && (guard++ == 0 || sw.Elapsed.TotalMilliseconds < budgetMs))
            {
                switch (job.Phase)
                {
                    case 0: StepHeights(job, sw, budgetMs); break;
                    case 1: StepWater(job, sw, budgetMs); break;
                    case 2: StepGround(job, sw, budgetMs); break;
                    case 3: StepNets(job, sw, budgetMs); break;
                    case 4: StepObstacles(job, sw, budgetMs); break;
                    case 5: StepGates(job); break;
                    default: job.Done = true; break;
                }
            }
        }

        private void StepHeights(CityCaptureJob job, Stopwatch sw, double budgetMs)
        {
            var site = job.Site;
            const int slab = 64;
            try
            {
                var heights = _terrain.GetHeightData();
                do
                {
                    float z = job.RectMin.y + job.Row * job.Cell;
                    int end = Math.Min(site.NX, job.Col + slab);
                    for (int i = job.Col; i < end; i++)
                        site.SetHeight(i, job.Row, TerrainUtils.SampleHeight(ref heights, new float3(job.RectMin.x + i * job.Cell, 0f, z)));
                    job.Col = end;
                    if (job.Col >= site.NX) { job.Row++; job.Col = 0; }
                    job.Progress = 0.35f * (float)((job.Row * (double)site.NX + job.Col) / ((double)site.NZ * site.NX));
                } while (job.Row < site.NZ && sw.Elapsed.TotalMilliseconds < budgetMs);
            }
            catch (Exception e)
            {
                if (!job.HeightFailed) Mod.Log.Warn("Placemaker city: height capture failed: " + e.Message);
                job.HeightFailed = true;
                job.Row = site.NZ; job.Col = 0;
            }
            if (job.Row >= site.NZ) { job.Phase = 1; job.Row = 0; job.Col = 0; job.Progress = 0.35f; }
        }

        private void StepWater(CityCaptureJob job, Stopwatch sw, double budgetMs)
        {
            var site = job.Site;
            const int slab = 64;
            try
            {
                var surfaces = _water.GetSurfacesData(out var deps);
                deps.Complete();
                do
                {
                    float z = job.RectMin.y + job.Row * job.Cell;
                    int end = Math.Min(site.NX, job.Col + slab);
                    for (int i = job.Col; i < end; i++)
                        site.SetWater(i, job.Row, WaterUtils.SampleDepth(ref surfaces, new float3(job.RectMin.x + i * job.Cell, 0f, z)));
                    job.Col = end;
                    if (job.Col >= site.NX) { job.Row++; job.Col = 0; }
                    job.Progress = 0.35f + 0.25f * (float)((job.Row * (double)site.NX + job.Col) / ((double)site.NZ * site.NX));
                } while (job.Row < site.NZ && sw.Elapsed.TotalMilliseconds < budgetMs);
            }
            catch (Exception e)
            {
                if (!job.WaterFailed) Mod.Log.Warn("Placemaker city: water capture failed (" + e.Message + "); assuming dry ground");
                job.WaterFailed = true;
                job.Row = site.NZ; job.Col = 0;
            }
            if (job.Row >= site.NZ) { job.Phase = 2; job.Row = 0; job.Col = 0; job.Progress = 0.60f; }
        }

        private void StepGround(CityCaptureJob job, Stopwatch sw, double budgetMs)
        {
            var site = job.Site;
            const int slab = 64;
            try
            {
                var map = _ground.GetMap(true, out var gdeps);
                gdeps.Complete();
                do
                {
                    float z = job.RectMin.y + job.Row * job.Cell;
                    int end = Math.Min(site.NX, job.Col + slab);
                    for (int i = job.Col; i < end; i++)
                    {
                        var gw = GroundWaterSystem.GetGroundWater(new float3(job.RectMin.x + i * job.Cell, 0f, z), map);
                        float amount = gw.m_Amount;
                        site.SetGround(i, job.Row, amount);
                        if (amount > job.MaxGroundwater) job.MaxGroundwater = amount;
                        if (amount > 500f) job.WetGroundwater++;
                    }
                    job.Col = end;
                    if (job.Col >= site.NX) { job.Row++; job.Col = 0; }
                    job.Progress = 0.60f + 0.25f * (float)((job.Row * (double)site.NX + job.Col) / ((double)site.NZ * site.NX));
                } while (job.Row < site.NZ && sw.Elapsed.TotalMilliseconds < budgetMs);
            }
            catch (Exception e)
            {
                if (!job.GroundFailed) Mod.Log.Warn("Placemaker city: groundwater capture failed (" + e.Message + "); assuming no groundwater");
                job.GroundFailed = true;
                job.Row = site.NZ; job.Col = 0;
            }
            if (job.Row >= site.NZ)
            {
                if (!job.GroundFailed)
                    Mod.Log.Info($"Placemaker city: groundwater {site.NX}x{site.NZ}: max amount {job.MaxGroundwater:F0}, {job.WetGroundwater} nodes above 500 (of {site.NX * site.NZ})");
                job.Phase = 3; job.Box = 0; job.Row = 0; job.Col = 0; job.Progress = 0.85f;
            }
        }

        private void StepNets(CityCaptureJob job, Stopwatch sw, double budgetMs)
        {
            var site = job.Site;
            float margin = job.Scope.Kind == CityScopeKind.WholeMap ? 250f : 150f;
            var expMin = job.RectMin - new float2(margin);
            var expMax = job.RectMax + new float2(margin);
            var step = (expMax - expMin) / BoxesPerAxis;
            do
            {
                int bx = job.Box % BoxesPerAxis, by = job.Box / BoxesPerAxis;
                float2 bmin = expMin + new float2(step.x * bx, step.y * by);
                float2 bmax = bmin + step;
                if (site.Nets.Count < SiteNetCap)
                {
                    var list = QueryNets(bmin, bmax, SiteNetCap);
                    foreach (var n in list)
                    {
                        if (site.Nets.Count >= SiteNetCap) break;
                        if (job.NetIds.Add(n.Id)) site.Nets.Add(n);
                    }
                }
                job.Box++;
                job.Progress = 0.85f + 0.10f * job.Box / (BoxesPerAxis * BoxesPerAxis);
            } while (job.Box < BoxesPerAxis * BoxesPerAxis && sw.Elapsed.TotalMilliseconds < budgetMs);
            if (job.Box >= BoxesPerAxis * BoxesPerAxis) { job.Nets = site.Nets.Count; job.Phase = 4; job.Box = 0; job.Progress = 0.95f; }
        }

        private void StepObstacles(CityCaptureJob job, Stopwatch sw, double budgetMs)
        {
            var site = job.Site;
            var size = job.RectMax - job.RectMin;
            var step = size / BoxesPerAxis;
            do
            {
                int bx = job.Box % BoxesPerAxis, by = job.Box / BoxesPerAxis;
                float2 bmin = job.RectMin + new float2(step.x * bx, step.y * by);
                float2 bmax = bmin + step;
                if (site.Obstacles.Count < ObstacleCap)
                    CaptureObstaclesBox(bmin, bmax, site, job.ObstacleSeen);
                job.Box++;
                job.Progress = 0.95f + 0.04f * job.Box / (BoxesPerAxis * BoxesPerAxis);
            } while (job.Box < BoxesPerAxis * BoxesPerAxis && sw.Elapsed.TotalMilliseconds < budgetMs);
            if (job.Box >= BoxesPerAxis * BoxesPerAxis) { job.Obstacles = site.Obstacles.Count; job.Phase = 5; job.Progress = 0.99f; }
        }

        private void StepGates(CityCaptureJob job)
        {
            if (job.Scope.Kind == CityScopeKind.WholeMap)
            {
                CaptureGates(job.Site);
                CaptureExternals(job.Site);
                job.Gates = job.Site.Gates.Count;
            }
            job.Site.LeftHandTraffic = _cityConfig != null && _cityConfig.leftHandTraffic;
            job.SiteMs = (UnityEngine.Time.realtimeSinceStartupAsDouble - job.StartedAt) * 1000.0;
            job.Phase = 6;
            job.Progress = 1f;
            job.Done = true;
        }

        // ───────────────────────── nets ─────────────────────────

        /// <summary>Ground nets intersecting the box (plain snapshot; call on the main thread).</summary>
        public List<CitySiteNet> QueryNets(float2 min, float2 max, int cap, bool includeElevated = false)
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
                    float width = 8f, nodeOffset = 0f;
                    bool elevated = false;
                    if (_em.HasComponent<Composition>(e))
                    {
                        var comp = _em.GetComponentData<Composition>(e).m_Edge;
                        if (comp != Entity.Null && _em.HasComponent<NetCompositionData>(comp))
                        {
                            var data = _em.GetComponentData<NetCompositionData>(comp);
                            width = data.m_Width;
                            nodeOffset = data.m_NodeOffset;
                            if ((data.m_Flags.m_General & (CompositionFlags.General.Elevated | CompositionFlags.General.Tunnel)) != 0) elevated = true;
                        }
                    }
                    var prefab = _em.HasComponent<PrefabRef>(e) ? _em.GetComponentData<PrefabRef>(e).m_Prefab : Entity.Null;
                    bool isRoad = _em.HasComponent<Road>(e);
                    bool oneWay = false;
                    if (isRoad && prefab != Entity.Null && _em.HasComponent<RoadData>(prefab))
                    {
                        var flags = _em.GetComponentData<RoadData>(prefab).m_Flags;
                        oneWay = (flags & (global::Game.Prefabs.RoadFlags.DefaultIsForward | global::Game.Prefabs.RoadFlags.DefaultIsBackward)) != 0;
                    }
                    bool isTrainTrack = false, isPowerLine = false, isMarker = false;
                    if (prefab != Entity.Null)
                    {
                        if (_em.HasComponent<NetData>(prefab))
                        {
                            var layers = _em.GetComponentData<NetData>(prefab).m_RequiredLayers;
                            isTrainTrack = (layers & Layer.TrainTrack) == Layer.TrainTrack;
                            isPowerLine = (layers & Layer.PowerlineHigh) == Layer.PowerlineHigh && _em.HasComponent<PowerLineData>(prefab);
                        }
                        if (!isTrainTrack && _em.HasComponent<TrainTrack>(e)) isTrainTrack = true;
                        isMarker = _em.HasComponent<global::Game.Net.Marker>(e);
                    }
                    // (V8) rail tracks and high-voltage lines are often in an elevated composition layer; the
                    // existing world still has to be visible to the planner's occupancy checks so roads and
                    // outside links stay clear of them.
                    if (elevated && !includeElevated && !isTrainTrack && !isPowerLine && !isRoad) continue;
                    long startNode = -1, endNode = -1;
                    try
                    {
                        if (_em.HasComponent<global::Game.Net.Edge>(e))
                        {
                            var edge = _em.GetComponentData<global::Game.Net.Edge>(e);
                            startNode = EntityIds.Pack(edge.m_Start);
                            endNode = EntityIds.Pack(edge.m_End);
                            if (startNode < 0) startNode = 0;
                            if (endNode < 0) endNode = 0;
                        }
                    }
                    catch (Exception) { }
                    result.Add(new CitySiteNet
                    {
                        Id = EntityIds.Pack(e),
                        A = c.a, B = c.b, C = c.c, D = c.d,
                        Width = width,
                        IsRoad = isRoad,
                        IsOneWay = oneWay,
                        IsTrainTrack = isTrainTrack,
                        IsPowerLine = isPowerLine,
                        IsMarker = isMarker,
                        StartNodeId = startNode,
                        EndNodeId = endNode,
                        NodeOffset = nodeOffset,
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

        private int CaptureObstaclesBox(float2 min, float2 max, CitySite site, HashSet<Entity> seen)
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

        // ───────────────────────── outside rail / power connections (V8) ─────────────────────────

        private void CaptureExternals(CitySite site)
        {
            try
            {
                using var q = _em.CreateEntityQuery(ComponentType.ReadOnly<global::Game.Objects.OutsideConnection>(),
                    ComponentType.ReadOnly<global::Game.Objects.Transform>(), ComponentType.Exclude<Deleted>());
                using var arr = q.ToEntityArray(Allocator.Temp);
                for (int i = 0; i < arr.Length; i++)
                {
                    var e = arr[i];
                    if (!_em.HasComponent<PrefabRef>(e)) continue;
                    var prefab = _em.GetComponentData<PrefabRef>(e).m_Prefab;
                    var tr = _em.GetComponentData<global::Game.Objects.Transform>(e);
                    float2 at = new float2(tr.m_Position.x, tr.m_Position.z);

                    bool isTrain = false;
                    if (_em.HasComponent<OutsideConnectionData>(prefab))
                    {
                        var type = _em.GetComponentData<OutsideConnectionData>(prefab).m_Type;
                        isTrain = (type & OutsideConnectionTransferType.Train) != 0;
                    }
                    if (isTrain && !site.RailLink.Found)
                        CaptureOutsideNet(site.RailLink, "Train", at, true);
                    if (_em.HasComponent<global::Game.Objects.ElectricityOutsideConnection>(e) && !site.PowerLink.Found)
                        CaptureOutsideNet(site.PowerLink, "Power", at, false);
                }
            }
            catch (Exception e) { Mod.Log.Warn("Placemaker city: outside rail/power connection capture failed: " + e.Message); }
        }

        private void CaptureOutsideNet(CityOutsideNet link, string name, float2 at, bool train)
        {
            link.Present = true;
            link.Name = name;
            link.Point = at;
            var near = QueryNets(at - new float2(280f), at + new float2(280f), 500, includeElevated: true);
            CitySiteNet best = default;
            bool have = false;
            float bestD = 260f;
            float2 bestHit = at;
            foreach (var n in near)
            {
                bool match = train ? n.IsTrainTrack && !n.IsMarker : n.IsPowerLine && !n.IsMarker;
                if (!match) continue;
                var hit = NearestOnCubic(n, at, out float d);
                if (d < bestD) { bestD = d; best = n; bestHit = hit; have = true; }
            }
            if (!have)
            {
                link.InlandPoint = at;
                Mod.Log.Warn($"Placemaker city: {(train ? "train" : "power")} outside connection at ({at.x:F0},{at.y:F0}) has no nearby external {(train ? "train track" : "high-voltage line")}");
                return;
            }
            float da = math.distance(best.A.xz, at), dd = math.distance(best.D.xz, at);
            // the inland endpoint is the one farther from the map-edge connection object
            bool inlandIsA = da >= dd;
            float2 inland = inlandIsA ? best.A.xz : best.D.xz;
            float2 other = inlandIsA ? best.D.xz : best.A.xz;
            float2 inward = inland - bestHit;
            if (math.length(inward) < 1.5f) inward = inland - other;
            inward = math.lengthsq(inward) > 1e-5f ? math.normalize(inward) : float2.zero;
            link.InlandPoint = inland;
            link.InlandTangent = inward;
            link.Width = best.Width;
            link.AttachId = best.Id;
            link.NetPrefab = "";
            link.Point = at;
            Mod.Log.Info($"Placemaker city: {(train ? "train" : "power")} outside connection at ({at.x:F0},{at.y:F0}) -> {(train ? "track" : "high-voltage line")} {(best.Id >= 0 ? "found" : "missing")}, hit ({bestHit.x:F0},{bestHit.y:F0}) d={bestD:F1} m, inland ({inland.x:F0},{inland.y:F0}), width {best.Width:F0} m, attach={(best.Id >= 0 ? "yes" : "no")}");
        }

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
                var connType = _em.GetComponentData<OutsideConnectionData>(prefab).m_Type;
                if ((connType & OutsideConnectionTransferType.Road) == 0) continue;
                var tr = _em.GetComponentData<global::Game.Objects.Transform>(e);
                float2 at = new float2(tr.m_Position.x, tr.m_Position.z);
                var near = QueryNets(at - new float2(220f), at + new float2(220f), 600, includeElevated: true);
                long bestId = -1;
                float2 bestPoint = at;
                float bestDist = 180f;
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
