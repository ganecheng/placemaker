// Placemaker — City mode (V5): city services and amenities on the reserved blocks (GPL-3.0).
//
// Services: fire, police, health, education (elementary + high school), garbage, deathcare and parks.
// Every service region (the connected street-grid parts without highways — the same regions as the V4
// utilities) estimates its residents and jobs from the planned zoning, turns them into a demand per
// service, and places enough small service buildings on its own reserved blocks: along a block side
// (front edge at the road edge + margin, lot depth into the block, flat enough ground, no overlap
// with utilities or earlier services, nearest to the region's demand centre). Capacities and ranges
// come from the real prefabs: the game layer reads BuildingData / CoverageData / the service data
// before planning and replaces the defaults below.
//
// Amenities: reserved blocks that stay free after utilities and services are handed to existing
// recipes (park, plaza, parking, high street …), up to settings.AmenitiesPerChunk per chunk. The
// game layer composes them with the existing SiteCapture + Composer once the chunk's roads exist
// and builds them through the existing build pipeline (one grouped build per block).
//
// Demand model (same planning units as Utilities.PerCell: residents + jobs per zone cell):
//   fire / police / garbage  = residents + jobs
//   health / park            = residents
//   education elementary     = residents × 0.20, high school = residents × 0.10
//   deathcare                = residents × 0.25
// A kind with demand > 0 needs at least one building; more when demand exceeds the capacity.

using System;
using System.Collections.Generic;
using Unity.Mathematics;

namespace Placemaker.Core.City
{
    public enum CityServiceKind { Fire = 0, Police = 1, Health = 2, Education = 3, Garbage = 4, Deathcare = 5, Park = 6 }

    public sealed class CityServiceSpec
    {
        public CityServiceKind Kind;
        /// <summary>Sub-kind for education ("elementary" / "high"); empty otherwise.</summary>
        public string Role = "";
        public string Prefab = "";
        /// <summary>Lot size in 4 m cells (resolved from the real BuildingData before planning).</summary>
        public int LotX, LotY;
        /// <summary>Coverage / facility capacity in the same units as the kind's demand.</summary>
        public int Capacity;
        /// <summary>Coverage range in metres (0 = distance does not limit this service).</summary>
        public float Range;

        public static CityServiceSpec[] Defaults() => new[]
        {
            new CityServiceSpec { Kind = CityServiceKind.Fire, Prefab = "FireHouse02", LotX = 3, LotY = 4, Capacity = 25000, Range = 5000f },
            new CityServiceSpec { Kind = CityServiceKind.Police, Prefab = "PoliceStation02", LotX = 5, LotY = 5, Capacity = 20000, Range = 5000f },
            new CityServiceSpec { Kind = CityServiceKind.Health, Prefab = "MedicalClinic02", LotX = 5, LotY = 5, Capacity = 7500, Range = 2500f },
            new CityServiceSpec { Kind = CityServiceKind.Education, Role = "elementary", Prefab = "ElementarySchool02", LotX = 9, LotY = 6, Capacity = 7500, Range = 1500f },
            new CityServiceSpec { Kind = CityServiceKind.Education, Role = "high", Prefab = "HighSchool02", LotX = 12, LotY = 8, Capacity = 15000, Range = 3500f },
            new CityServiceSpec { Kind = CityServiceKind.Garbage, Prefab = "Landfill01", LotX = 17, LotY = 15, Capacity = 500000, Range = 0f },
            new CityServiceSpec { Kind = CityServiceKind.Deathcare, Prefab = "Crematorium01", LotX = 8, LotY = 10, Capacity = 100, Range = 0f },
            new CityServiceSpec { Kind = CityServiceKind.Park, Prefab = "BasketballCourt01", LotX = 3, LotY = 4, Capacity = 1500, Range = 3500f },
        };
    }

    public sealed class CityServiceBuilding
    {
        public CityServiceKind Kind;
        public string Role = "";
        public string Prefab = "";
        /// <summary>Lot back-edge centre (the building's transform origin), y = terrain height.</summary>
        public float3 Position;
        public float Yaw;
        public int Block = -1, Side, Chunk;
        public int Capacity;
        public float Range;
        public float2 Min, Max;
        /// <summary>Farthest corner of the scope from this building (metres); compared with Range.</summary>
        public float Reach;
        public bool CoversScope => Range <= 0f || Reach <= Range + 1e-3f;
    }

    public sealed class CityServiceLine
    {
        public CityServiceKind Kind;
        public string Role = "";
        public string Prefab = "";
        public float Demand;
        /// <summary>(V6) demand units within the coverage range of a placed building of this line (same service region).</summary>
        public float Covered;
        public int Need, Count, Capacity, Unmet;
        /// <summary>True when every placed building of this line covers the whole scope within its range.</summary>
        public bool InRange = true;
    }

    /// <summary>A reserved block handed to an existing recipe (composed and built by the game layer).</summary>
    public sealed class CityAmenityBlock
    {
        public int Block, Row, Col, Chunk;
        public string RecipeId = "";
        public float2 Min, Max;
        /// <summary>Block interior rectangle (CCW, terrain heights): the area the recipe composes in.</summary>
        public float3[] Ring;
    }

    public sealed class CityServices
    {
        public List<CityServiceBuilding> Buildings = new List<CityServiceBuilding>();
        public List<CityServiceLine> Lines = new List<CityServiceLine>();
        public List<CityAmenityBlock> Amenities = new List<CityAmenityBlock>();
        public float Residents, Jobs;
        public int Unmet;
        public string Note = "";
    }

    public static class Services
    {
        private const float LotCell = 4f;

        /// <summary>Demand of one service spec for a region with <paramref name="residents"/> residents and <paramref name="jobs"/> jobs.</summary>
        public static float DemandOf(CityServiceSpec spec, float residents, float jobs)
        {
            switch (spec.Kind)
            {
                case CityServiceKind.Fire:
                case CityServiceKind.Police:
                case CityServiceKind.Garbage: return residents + jobs;
                case CityServiceKind.Health: return residents;
                case CityServiceKind.Park: return residents * 0.20f;
                case CityServiceKind.Education: return spec.Role == "high" ? residents * 0.10f : residents * 0.20f;
                case CityServiceKind.Deathcare: return residents * 0.005f;
                default: return 0f;
            }
        }

        public static string KindId(CityServiceKind kind)
        {
            switch (kind)
            {
                case CityServiceKind.Fire: return "fire";
                case CityServiceKind.Police: return "police";
                case CityServiceKind.Health: return "health";
                case CityServiceKind.Education: return "education";
                case CityServiceKind.Garbage: return "garbage";
                case CityServiceKind.Deathcare: return "deathcare";
                default: return "park";
            }
        }

        /// <summary>Place the city's service buildings and pick the amenity blocks. Call after Utilities.Apply/land use.</summary>
        public static CityServices Apply(CityLayout layout)
        {
            var u = layout.Services;
            if (layout == null || layout.Settings == null || layout.LandUse == null) return u;
            var settings = layout.Settings;
            var site = layout.Site;
            u.Buildings.Clear();
            u.Lines.Clear();
            u.Amenities.Clear();
            u.Unmet = 0;
            u.Note = "";

            int n = layout.GridN, n1 = n + 1;
            float2 gMin = layout.GridMin, S2 = layout.GridStep;
            if (n <= 0) { layout.Stats.AmenityBlocks = 0; return u; }
            var blocks = layout.Blocks;

            // ── the same grid lookup Utilities uses: road per side, chunk, lot comp, service regions ──
            var vChunk = new int[n1 * n];
            var hChunk = new int[n1 * n];
            var vEdge = new int[n1 * n];
            var hEdge = new int[n1 * n];
            for (int k = 0; k < vChunk.Length; k++) { vChunk[k] = -1; hChunk[k] = -1; vEdge[k] = -1; hEdge[k] = -1; }
            var blockAt = new int[n * n];
            for (int k = 0; k < blockAt.Length; k++) blockAt[k] = -1;
            foreach (var b in blocks) blockAt[b.Row * n + b.Col] = b.Index;
            for (int k = 0; k < layout.Roads.Count; k++)
            {
                var e = layout.Roads[k];
                if (e.Chunk < 0) continue;
                if (e.GridKind == 0 && e.GridI >= 0 && e.GridI < n1 && e.GridJ >= 0 && e.GridJ < n && vChunk[e.GridI * n + e.GridJ] < 0) { vChunk[e.GridI * n + e.GridJ] = e.Chunk; vEdge[e.GridI * n + e.GridJ] = k; }
                else if (e.GridKind == 1 && e.GridJ >= 0 && e.GridJ < n1 && e.GridI >= 0 && e.GridI < n && hChunk[e.GridJ * n + e.GridI] < 0) { hChunk[e.GridJ * n + e.GridI] = e.Chunk; hEdge[e.GridJ * n + e.GridI] = k; }
            }
            int maxNode = 0;
            foreach (var e in layout.Roads)
            {
                if (e.Class == CityRoadClass.Highway) continue;
                if (e.StartNode >= 0) maxNode = math.max(maxNode, e.StartNode + 1);
                if (e.EndNode >= 0) maxNode = math.max(maxNode, e.EndNode + 1);
            }
            var uf = new int[math.max(1, maxNode)];
            for (int k = 0; k < uf.Length; k++) uf[k] = k;
            int Find(int x) { while (uf[x] != x) { uf[x] = uf[uf[x]]; x = uf[x]; } return x; }
            foreach (var e in layout.Roads)
            {
                if (e.Class == CityRoadClass.Highway) continue;
                if (e.StartNode >= 0 && e.EndNode >= 0) { int a = Find(e.StartNode), b = Find(e.EndNode); if (a != b) uf[b] = a; }
            }
            int compCount = 0;
            var rootToComp = new Dictionary<int, int>();
            var compOfEdge = new int[layout.Roads.Count];
            for (int k = 0; k < layout.Roads.Count; k++)
            {
                var e = layout.Roads[k];
                compOfEdge[k] = -1;
                if (e.Class == CityRoadClass.Highway) continue;
                int key = e.StartNode >= 0 ? Find(e.StartNode) : e.EndNode >= 0 ? Find(e.EndNode) : -1 - k;
                if (!rootToComp.TryGetValue(key, out int ci)) { ci = compCount++; rootToComp[key] = ci; }
                compOfEdge[k] = ci;
            }
            // Is the whole kept road network one connected graph (via highways too)? A city layout always is; then
            // service vehicles can reach every district and a service building may use any reserved block in the city.
            // Hand-built layouts with truly separate road systems keep the per-region service placement.
            int maxAll = 0;
            foreach (var e in layout.Roads)
            {
                if (e.StartNode >= 0) maxAll = math.max(maxAll, e.StartNode + 1);
                if (e.EndNode >= 0) maxAll = math.max(maxAll, e.EndNode + 1);
            }
            var ufAll = new int[math.max(1, maxAll)];
            for (int k = 0; k < ufAll.Length; k++) ufAll[k] = k;
            int FindAll(int x) { while (ufAll[x] != x) { ufAll[x] = ufAll[ufAll[x]]; x = ufAll[x]; } return x; }
            foreach (var e in layout.Roads)
                if (e.StartNode >= 0 && e.EndNode >= 0) { int a = FindAll(e.StartNode), b = FindAll(e.EndNode); if (a != b) ufAll[b] = a; }
            var allRoots = new HashSet<int>();
            foreach (var e in layout.Roads)
            {
                if (e.StartNode >= 0) allRoots.Add(FindAll(e.StartNode));
                else if (e.EndNode >= 0) allRoots.Add(FindAll(e.EndNode));
            }
            bool sharedNetwork = allRoots.Count <= 1;

            // ── (V6) demand per block; facilities go near the demand they serve (capacity + coverage range) ──
            var blockRes = new float[blocks.Count];
            var blockJobs = new float[blocks.Count];
            var blockComp = new int[blocks.Count];
            for (int k = 0; k < blocks.Count; k++) blockComp[k] = -1;
            foreach (var q in layout.LandUse.Quads)
            {
                if (q.Cells <= 0 || q.Block < 0 || q.Block >= blocks.Count) continue;
                var (qr, qj) = Utilities.PerCell(q.Kind);
                float w = q.Cells;
                blockRes[q.Block] += w * qr;
                blockJobs[q.Block] += w * qj;
                if (blockComp[q.Block] < 0 && q.Edge >= 0 && q.Edge < compOfEdge.Length) blockComp[q.Block] = compOfEdge[q.Edge];
            }
            float totalRes = 0f, totalJobs = 0f;
            for (int k = 0; k < blocks.Count; k++)
            {
                totalRes += blockRes[k];
                totalJobs += blockJobs[k];
                if (blockRes[k] <= 0f && blockJobs[k] <= 0f) blockComp[k] = -1;
            }
            u.Residents = totalRes;
            u.Jobs = totalJobs;

            // reserved blocks (shared with Utilities, so keep their buildings as occupied rects)
            var roadBlocked = External.BlockedBlocksByNonGridRoads(layout);
            var blockRoads = External.RoadsNearBlocks(layout);
            var reserved = new List<CityBlock>();
            var claimed = layout.External?.ClaimedBlocks;
            foreach (var b in blocks)
                if (layout.LandUse.BlockClass[b.Index] == CityLandClass.Reserved && (claimed == null || !claimed.Contains(b.Index))
                    && (b.Index >= roadBlocked.Length || !roadBlocked[b.Index])) reserved.Add(b);
            var placed = new List<(float2 Min, float2 Max)>();
            foreach (var ub in layout.Utilities.Buildings)
                if (ub.Min.x <= ub.Max.x && ub.Min.y <= ub.Max.y) placed.Add((ub.Min, ub.Max));
            foreach (var eb in layout.External?.Buildings ?? new List<CityExternalBuilding>())
                if (eb.Min.x <= eb.Max.x && eb.Min.y <= eb.Max.y) placed.Add((eb.Min, eb.Max));
            float margin = settings.UtilityMargin;
            bool Overlaps(float rx0, float rz0, float rx1, float rz1)
            {
                foreach (var pl in placed)
                    if (rx0 < pl.Max.x + margin && rx1 > pl.Min.x - margin && rz0 < pl.Max.y + margin && rz1 > pl.Min.y - margin) return true;
                if (layout.External != null && layout.External.Blocked(new float2(rx0, rz0), new float2(rx1, rz1), margin)) return true;
                return false;
            }

            var rectS = layout.Scope.Bounds;
            var scopeCorners = new[]
            {
                new float2(rectS.Min.x, rectS.Min.y), new float2(rectS.Max.x, rectS.Min.y),
                new float2(rectS.Max.x, rectS.Max.y), new float2(rectS.Min.x, rectS.Max.y),
            };
            float ReachOf(float2 at)
            {
                float far = 0f;
                foreach (var c in scopeCorners) far = math.max(far, math.distance(at, c));
                return far;
            }

            // a service building on a reserved block side of service region `comp`, nearest `at` first
            // (flat ground: the first fitting spot wins; slopes: the flattest up to UtilityMaxGrade × long side)
            CityServiceBuilding TryPlace(CityServiceSpec spec, int comp, float2 at)
            {
                if (spec == null || string.IsNullOrEmpty(spec.Prefab) || reserved.Count == 0) return null;
                if (comp < 0) return null;
                float W = spec.LotX * LotCell, D = spec.LotY * LotCell;
                // V7: buildings are spawned directly (no tool placement validation), so a mildly sloping reserve lot
                // is acceptable; this finds room on hilly maps where 6 % grade left none.
                float maxRange = math.max(0.8f, settings.UtilityMaxGrade * 2f * math.max(W, D));
                var order = new List<CityBlock>(reserved);
                order.Sort((a, b) =>
                {
                    float da = math.distance(a.Center, at), db = math.distance(b.Center, at);
                    if (math.abs(da - db) > 1e-3f) return da.CompareTo(db);
                    return (a.Row * n1 + a.Col).CompareTo(b.Row * n1 + b.Col);
                });
                foreach (var b in order)
                {
                    CityServiceBuilding best = null;
                    float bestFlat = float.MaxValue, bestDist = float.MaxValue;
                    float x0 = gMin.x + b.Col * S2.x, z0 = gMin.y + b.Row * S2.y, x1 = x0 + S2.x, z1 = z0 + S2.y;
                    int cL = b.Col < n ? vChunk[b.Col * n + b.Row] : -1;
                    int cR = vChunk[(b.Col + 1) * n + b.Row];
                    int cB = hChunk[b.Row * n + b.Col];
                    int cT = hChunk[(b.Row + 1) * n + b.Col];
                    float hwL = cL >= 0 ? settings.WidthOf(settings.LineClass(b.Col)) * 0.5f : 0.5f;
                    float hwR = cR >= 0 ? settings.WidthOf(settings.LineClass(b.Col + 1)) * 0.5f : 0.5f;
                    float hwB = cB >= 0 ? settings.WidthOf(settings.LineClass(b.Row)) * 0.5f : 0.5f;
                    float hwT = cT >= 0 ? settings.WidthOf(settings.LineClass(b.Row + 1)) * 0.5f : 0.5f;
                    float ix0 = x0 + hwL, ix1 = x1 - hwR, iz0 = z0 + hwB, iz1 = z1 - hwT;
                    if (ix1 - ix0 <= 0f || iz1 - iz0 <= 0f) continue;
                    for (int side = 0; side < 4; side++)
                    {
                        int chunk = side == 0 ? cB : side == 1 ? cT : side == 2 ? cL : cR;
                        if (chunk < 0) continue;
                        int sideEdge = side == 0 ? hEdge[b.Row * n + b.Col] : side == 1 ? hEdge[(b.Row + 1) * n + b.Col] : side == 2 ? vEdge[b.Col * n + b.Row] : vEdge[(b.Col + 1) * n + b.Row];
                        // V7: on one connected road network service vehicles can reach every district, so a service
                        // building may sit on any reserved block (terrain maps often have regions with no usable
                        // reserved block). Separate road systems keep the per-region placement.
                        if (sideEdge < 0) continue;
                        if (!sharedNetwork && compOfEdge[sideEdge] != comp) continue;
                        bool alongX = side == 0 || side == 1;
                        float lo = alongX ? ix0 + margin : iz0 + margin;
                        float hi = alongX ? ix1 - margin : iz1 - margin;
                        float room = alongX ? iz1 - iz0 : ix1 - ix0;
                        if (hi - lo < W || room < D + 2f * margin) continue;
                        float maxOff = (hi - lo - W) * 0.5f;
                        float mid = (lo + hi) * 0.5f;
                        for (int k = 0; k < 256; k++)
                        {
                            float off = k == 0 ? 0f : ((k & 1) == 1 ? 1f : -1f) * (((k + 1) / 2) * LotCell);
                            if (math.abs(off) > maxOff + 1e-3f) break;
                            float at2 = mid + off;
                            float rx0, rx1, rz0, rz1, px, pz, yaw;
                            if (side == 0)
                            {
                                rx0 = at2 - W * 0.5f; rx1 = at2 + W * 0.5f; rz0 = iz0 + margin; rz1 = rz0 + D;
                                px = at2; pz = rz1; yaw = math.PI;
                            }
                            else if (side == 1)
                            {
                                rx0 = at2 - W * 0.5f; rx1 = at2 + W * 0.5f; rz1 = iz1 - margin; rz0 = rz1 - D;
                                px = at2; pz = rz0; yaw = 0f;
                            }
                            else if (side == 2)
                            {
                                rz0 = at2 - W * 0.5f; rz1 = at2 + W * 0.5f; rx0 = ix0 + margin; rx1 = rx0 + D;
                                px = rx1; pz = at2; yaw = -math.PI * 0.5f;
                            }
                            else
                            {
                                rz0 = at2 - W * 0.5f; rz1 = at2 + W * 0.5f; rx1 = ix1 - margin; rx0 = rx1 - D;
                                px = rx0; pz = at2; yaw = math.PI * 0.5f;
                            }
                            if (rx0 < ix0 + 0.02f || rx1 > ix1 - 0.02f || rz0 < iz0 + 0.02f || rz1 > iz1 - 0.02f) continue;
                            if (Overlaps(rx0, rz0, rx1, rz1)) continue;
                            if (b.Index >= 0 && b.Index < blockRoads.Length
                                && External.OverlapsRoad(blockRoads[b.Index], new float2(rx0, rz0), new float2(rx1, rz1), 0.15f)) continue;
                            float hmin = float.MaxValue, hmax = float.MinValue;
                            for (int sz = 0; sz <= 2; sz++)
                                for (int sx = 0; sx <= 2; sx++)
                                {
                                    float h = site.HeightAt(new float2(math.lerp(rx0 + 0.5f, rx1 - 0.5f, sx * 0.5f), math.lerp(rz0 + 0.5f, rz1 - 0.5f, sz * 0.5f)));
                                    hmin = Math.Min(hmin, h);
                                    hmax = Math.Max(hmax, h);
                                }
                            float flat = hmax - hmin;
                            if (flat > maxRange) continue;
                            float dist = math.distance(new float2((rx0 + rx1) * 0.5f, (rz0 + rz1) * 0.5f), at);
                            bool better = best == null
                                || flat < bestFlat - 1e-3f
                                || (math.abs(flat - bestFlat) <= 1e-3f && dist < bestDist - 1e-3f);
                            if (!better) continue;
                            bestFlat = flat;
                            bestDist = dist;
                            best = new CityServiceBuilding
                            {
                                Kind = spec.Kind, Role = spec.Role ?? "", Prefab = spec.Prefab,
                                Position = new float3(px, site.HeightAt(new float2(px, pz)), pz), Yaw = yaw,
                                Block = b.Index, Side = side, Chunk = chunk,
                                Capacity = spec.Capacity, Range = spec.Range,
                                Min = new float2(rx0, rz0), Max = new float2(rx1, rz1),
                                Reach = ReachOf(new float2((rx0 + rx1) * 0.5f, (rz0 + rz1) * 0.5f)),
                            };
                            if (flat <= 1e-3f)
                            {
                                // flat enough on this (nearest fitting) block: keep it only for this block's best spot
                                continue;
                            }
                        }
                    }
                    if (best != null)
                    {
                        placed.Add((best.Min, best.Max));
                        return best;
                    }
                }
                return null;
            }

            // ── V6 coverage: whole map = towns (one town = one walkable district); smaller scopes = the scope ──
            //    Every demand block is covered by a facility of its own service region within the prefab range
            //    (distance-free services use ServiceFallbackRange); capacity is topped up near overloaded blocks.
            var specs = settings.Services ?? CityServiceSpec.Defaults();
            var order = new List<int>();
            for (int k = 0; k < specs.Length; k++)
                if (specs[k] != null && settings.EnableServices && (settings.EnableParks || specs[k].Kind != CityServiceKind.Park)) order.Add(k);
            order.Sort((a, b) =>
            {
                long areaA = (long)specs[a].LotX * specs[a].LotY, areaB = (long)specs[b].LotX * specs[b].LotY;
                return areaA != areaB ? areaB.CompareTo(areaA) : a.CompareTo(b);
            });
            var lines = new CityServiceLine[specs.Length];
            for (int oi = 0; oi < order.Count; oi++)
            {
                int si = order[oi];
                lines[si] = new CityServiceLine { Kind = specs[si].Kind, Role = specs[si].Role ?? "", Prefab = specs[si].Prefab };
            }
            var demand = new float[blocks.Count];
            var cover = new int[blocks.Count];
            var assign = new int[blocks.Count];
            var failed = new bool[blocks.Count];
            var overHandled = new bool[blocks.Count];
            for (int oi = 0; oi < order.Count; oi++)
            {
                int si = order[oi];
                var spec = specs[si];
                var line = lines[si];
                if (spec.Capacity <= 0) continue;
                float totalDemand = 0f;
                for (int k = 0; k < blocks.Count; k++)
                {
                    demand[k] = blockComp[k] >= 0 ? DemandOf(spec, blockRes[k], blockJobs[k]) : 0f;
                    totalDemand += demand[k];
                    cover[k] = -1;
                    failed[k] = false;
                    overHandled[k] = false;
                }
                if (totalDemand <= 0f) continue;
                float range = spec.Range > 0f ? spec.Range : math.max(100f, settings.ServiceFallbackRange);
                var facs = new List<CityServiceBuilding>();
                var facComp = new List<int>();
                var facPos = new List<float2>();
                var facCap = new List<int>();
                int failedFacilities = 0;
                void AddFacility(CityServiceBuilding pl, int comp)
                {
                    facs.Add(pl);
                    facComp.Add(comp);
                    facPos.Add(new float2((pl.Min.x + pl.Max.x) * 0.5f, (pl.Min.y + pl.Max.y) * 0.5f));
                    facCap.Add(pl.Capacity);
                }
                void CoverAround(int fi)
                {
                    var fp = facPos[fi];
                    int fc = facComp[fi];
                    for (int k = 0; k < blocks.Count; k++)
                        if (demand[k] > 0f && cover[k] < 0 && (sharedNetwork || blockComp[k] == fc) && math.distance(blocks[k].Center, fp) <= range + 1e-3f)
                            cover[k] = fi;
                }
                // 1. coverage: pick the largest still-uncovered block, place a facility on the nearest free
                //    reserved block of its region, and mark the blocks its range covers
                int guard = 0;
                while (guard++ < 2048)
                {
                    int pick = -1; float pickDem = 0f;
                    for (int k = 0; k < blocks.Count; k++)
                    {
                        if (demand[k] <= 0f || cover[k] >= 0 || failed[k] || blockComp[k] < 0) continue;
                        if (pick < 0 || demand[k] > pickDem + 1e-4f) { pick = k; pickDem = demand[k]; }
                    }
                    if (pick < 0) break;
                    var pl = TryPlace(spec, blockComp[pick], blocks[pick].Center);
                    if (pl == null) { failed[pick] = true; failedFacilities++; continue; }
                    AddFacility(pl, blockComp[pick]);
                    int fi = facs.Count - 1;
                    // the new facility is at the block itself; mark every block inside its range
                    CoverAround(fi);
                    if (cover[pick] < 0) cover[pick] = fi;   // its own block is served even on a tight lot
                }
                // 2. capacity: assign each covered block to its nearest covering facility of the same region;
                //    overloaded facilities get an extra one near the farthest assigned block (until it fits or fails)
                for (int iter = 0; iter < 512; iter++)
                {
                    int nf = facs.Count;
                    if (nf == 0) break;
                    var load = new float[nf];
                    for (int k = 0; k < blocks.Count; k++)
                    {
                        assign[k] = -1;
                        if (demand[k] <= 0f || blockComp[k] < 0) continue;
                        int bestF = -1; float bestD = float.MaxValue;
                        for (int f = 0; f < nf; f++)
                        {
                            if (!sharedNetwork && facComp[f] != blockComp[k]) continue;
                            float d = math.distance(blocks[k].Center, facPos[f]);
                            if (d > range + 1e-3f) continue;
                            if (bestF < 0 || d < bestD - 1e-4f) { bestF = f; bestD = d; }
                        }
                        assign[k] = bestF;
                        if (bestF >= 0) load[bestF] += demand[k];
                    }
                    int overF = -1; float overExcess = 0f;
                    for (int f = 0; f < nf; f++)
                    {
                        float ex = load[f] - facCap[f];
                        if (ex > 1e-3f && ex > overExcess) { overF = f; overExcess = ex; }
                    }
                    if (overF < 0) break;
                    int pick = -1; float far = -1f;
                    for (int k = 0; k < blocks.Count; k++)
                    {
                        if (assign[k] != overF || overHandled[k]) continue;
                        float d = math.distance(blocks[k].Center, facPos[overF]);
                        if (pick < 0 || d > far + 1e-4f) { pick = k; far = d; }
                    }
                    if (pick < 0) break;
                    var pl = TryPlace(spec, blockComp[pick], blocks[pick].Center);
                    if (pl == null) { failedFacilities++; overHandled[pick] = true; continue; }
                    AddFacility(pl, blockComp[pick]);
                }
                // 3. final coverage / capacity accounting
                int nfFinal = facs.Count;
                var finalLoad = new float[nfFinal];
                float coveredDemand = 0f;
                for (int k = 0; k < blocks.Count; k++)
                {
                    if (demand[k] <= 0f || blockComp[k] < 0) continue;
                    int bestF = -1; float bestD = float.MaxValue;
                    for (int f = 0; f < nfFinal; f++)
                    {
                        if (!sharedNetwork && facComp[f] != blockComp[k]) continue;
                        float d = math.distance(blocks[k].Center, facPos[f]);
                        if (d > range + 1e-3f) continue;
                        if (bestF < 0 || d < bestD - 1e-4f) { bestF = f; bestD = d; }
                    }
                    if (bestF < 0) continue;
                    coveredDemand += demand[k];
                    finalLoad[bestF] += demand[k];
                }
                float totalCap = 0f;
                bool capOk = true;
                for (int f = 0; f < nfFinal; f++)
                {
                    totalCap += facCap[f];
                    if (finalLoad[f] > facCap[f] + 1e-2f) capOk = false;
                }
                bool covOk = coveredDemand >= totalDemand - 1e-3f;
                int unmetHere = failedFacilities + ((!covOk || !capOk) && failedFacilities == 0 ? 1 : 0);
                line.Demand += totalDemand;
                line.Covered += coveredDemand;
                line.Count += nfFinal;
                line.Need += nfFinal + unmetHere;
                line.Capacity += (int)Math.Round(totalCap);
                if (!covOk || !capOk) line.InRange = false;
                u.Buildings.AddRange(facs);
            }
            int fire = 0, police = 0, health = 0, education = 0, garbage = 0, deathcare = 0, park = 0, unmet = 0;
            var parts = new List<string>();
            for (int si = 0; si < specs.Length; si++)
            {
                var line = lines[si];
                if (line == null) continue;
                u.Lines.Add(line);
                line.Unmet = math.max(0, line.Need - line.Count);
                unmet += line.Unmet;
                switch (line.Kind)
                {
                    case CityServiceKind.Fire: fire += line.Count; break;
                    case CityServiceKind.Police: police += line.Count; break;
                    case CityServiceKind.Health: health += line.Count; break;
                    case CityServiceKind.Education: education += line.Count; break;
                    case CityServiceKind.Garbage: garbage += line.Count; break;
                    case CityServiceKind.Deathcare: deathcare += line.Count; break;
                    default: park += line.Count; break;
                }
                if (line.Demand > 0f)
                {
                    float pct = line.Demand > 1e-3f ? line.Covered / line.Demand * 100f : 100f;
                    parts.Add($"{KindId(line.Kind)}{(string.IsNullOrEmpty(line.Role) ? "" : "-" + line.Role)} {line.Count}/{line.Need} ({line.Capacity} cap, cover {pct:F0}%{(line.InRange && line.Unmet == 0 ? "" : " — GAP")})");
                }
            }
            u.Unmet = unmet;

            // ── amenity blocks: reserved blocks left free, up to AmenitiesPerChunk per chunk ──
            var usedBlocks = new HashSet<int>();
            foreach (var ub in layout.Utilities.Buildings) if (ub.Block >= 0) usedBlocks.Add(ub.Block);
            foreach (var sb in u.Buildings) if (sb.Block >= 0) usedBlocks.Add(sb.Block);
            var recipes = settings.AmenityRecipes ?? new string[0];
            int perChunk = settings.EnableParks ? math.max(0, settings.AmenitiesPerChunk) : 0;
            int seedOffset = recipes.Length > 0 ? (int)(settings.Seed % (uint)recipes.Length) : 0;
            int amenityCount = 0;
            if (perChunk > 0 && recipes.Length > 0 && layout.Chunks.Count > 0)
            {
                float2 scopeCentre = layout.Scope.Kind == CityScopeKind.WholeMap ? new float2(0f) : layout.Scope.Center;
                var freeByChunk = new List<CityBlock>[layout.Chunks.Count];
                foreach (var b in reserved)
                {
                    if (usedBlocks.Contains(b.Index) || (claimed != null && claimed.Contains(b.Index)) || b.Chunk < 0 || b.Chunk >= freeByChunk.Length) continue;
                    if (freeByChunk[b.Chunk] == null) freeByChunk[b.Chunk] = new List<CityBlock>();
                    freeByChunk[b.Chunk].Add(b);
                }
                for (int ci = 0; ci < layout.Chunks.Count; ci++)
                {
                    var free = freeByChunk[ci];
                    if (free == null || free.Count == 0) continue;
                    // nearest to the scope centre first (parks & squares in the middle), then row-major
                    free.Sort((a, b) =>
                    {
                        float da = math.distance(a.Center, scopeCentre), db = math.distance(b.Center, scopeCentre);
                        if (math.abs(da - db) > 0.5f) return da.CompareTo(db);
                        int ka = a.Row * n1 + a.Col, kb = b.Row * n1 + b.Col;
                        return ka.CompareTo(kb);
                    });
                    int taken = 0;
                    foreach (var b in free)
                    {
                        if (taken >= perChunk) break;
                        float x0 = gMin.x + b.Col * S2.x, z0 = gMin.y + b.Row * S2.y, x1 = x0 + S2.x, z1 = z0 + S2.y;
                        int cL = b.Col < n ? vChunk[b.Col * n + b.Row] : -1;
                        int cR = vChunk[(b.Col + 1) * n + b.Row];
                        int cB = hChunk[b.Row * n + b.Col];
                        int cT = hChunk[(b.Row + 1) * n + b.Col];
                        float hwL = cL >= 0 ? settings.WidthOf(settings.LineClass(b.Col)) * 0.5f : 0.5f;
                        float hwR = cR >= 0 ? settings.WidthOf(settings.LineClass(b.Col + 1)) * 0.5f : 0.5f;
                        float hwB = cB >= 0 ? settings.WidthOf(settings.LineClass(b.Row)) * 0.5f : 0.5f;
                        float hwT = cT >= 0 ? settings.WidthOf(settings.LineClass(b.Row + 1)) * 0.5f : 0.5f;
                        float ix0 = x0 + hwL, ix1 = x1 - hwR, iz0 = z0 + hwB, iz1 = z1 - hwT;
                        float iw = ix1 - ix0, id = iz1 - iz0;
                        if (iw < 24f || id < 24f) continue;
                        if (site.WaterAt(new float2((ix0 + ix1) * 0.5f, (iz0 + iz1) * 0.5f)) > settings.WaterDepth) continue;
                        var ring = new[]
                        {
                            new float3(ix0, site.HeightAt(new float2(ix0, iz0)), iz0),
                            new float3(ix1, site.HeightAt(new float2(ix1, iz0)), iz0),
                            new float3(ix1, site.HeightAt(new float2(ix1, iz1)), iz1),
                            new float3(ix0, site.HeightAt(new float2(ix0, iz1)), iz1),
                        };
                        u.Amenities.Add(new CityAmenityBlock
                        {
                            Block = b.Index, Row = b.Row, Col = b.Col, Chunk = ci,
                            RecipeId = recipes[(amenityCount + seedOffset) % recipes.Length],
                            Min = new float2(ix0, iz0), Max = new float2(ix1, iz1), Ring = ring,
                        });
                        amenityCount++;
                        taken++;
                    }
                }
            }

            // ── layout stats & log note ──
            var st = layout.Stats;
            st.ServiceFire = fire; st.ServicePolice = police; st.ServiceHealth = health; st.ServiceEducation = education;
            st.ServiceGarbage = garbage; st.ServiceDeathcare = deathcare; st.ServicePark = park;
            st.ServiceUnmet = unmet;
            st.ServiceResidents = (int)Math.Round(totalRes);
            st.ServiceJobs = (int)Math.Round(totalJobs);
            st.AmenityBlocks = u.Amenities.Count;
            string lines0 = !settings.EnableServices ? "city services off"
                : parts.Count > 0 ? string.Join("; ", parts) : "no demand";
            if (!settings.EnableParks) lines0 += "; parks off";
            st.ServiceNote = $"residents {totalRes:F0}, jobs {totalJobs:F0} — {lines0}; amenities {u.Amenities.Count} block(s)";
            u.Note = st.ServiceNote;
            return u;
        }
    }
}
