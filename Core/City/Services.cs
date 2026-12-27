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
    public enum CityServiceKind { Fire = 0, Police = 1, Health = 2, Education = 3, Garbage = 4, Deathcare = 5, Park = 6, Transit = 7, Telecom = 8, Landmark = 9 }

    public sealed class CityServiceSpec
    {
        public CityServiceKind Kind;
        /// <summary>Sub-kind for education ("elementary" / "high" / "college"); empty otherwise.</summary>
        public string Role = "";
        public string Prefab = "";
        /// <summary>Design level that activates this prefab tier (0 = every level; 1..3 = basic / standard / premium).</summary>
        public int Tier;
        /// <summary>Lot size in 4 m cells (resolved from the real BuildingData before planning).</summary>
        public int LotX, LotY;
        /// <summary>Coverage / facility capacity in the same units as the kind's demand.</summary>
        public int Capacity;
        /// <summary>Coverage range in metres (0 = distance does not limit this service).</summary>
        public float Range;
        /// <summary>(V11) Real prefab geometry height (m) for the preview columns (0 = unknown).</summary>
        public float Height;

        public static CityServiceSpec[] Defaults() => new[]
        {
            new CityServiceSpec { Kind = CityServiceKind.Fire, Tier = 1, Prefab = "FireHouse02", LotX = 3, LotY = 4, Capacity = 25000, Range = 5000f },
            new CityServiceSpec { Kind = CityServiceKind.Fire, Tier = 2, Prefab = "FireHouse01", LotX = 5, LotY = 5, Capacity = 25000, Range = 5000f },
            new CityServiceSpec { Kind = CityServiceKind.Fire, Tier = 3, Prefab = "FireStation01", LotX = 14, LotY = 18, Capacity = 100000, Range = 10000f },
            new CityServiceSpec { Kind = CityServiceKind.Police, Tier = 1, Prefab = "PoliceStation02", LotX = 5, LotY = 5, Capacity = 20000, Range = 5000f },
            new CityServiceSpec { Kind = CityServiceKind.Police, Tier = 2, Prefab = "PoliceStation01", LotX = 12, LotY = 7, Capacity = 25000, Range = 5000f },
            new CityServiceSpec { Kind = CityServiceKind.Police, Tier = 3, Prefab = "PoliceHeadquarters01", LotX = 18, LotY = 20, Capacity = 100000, Range = 10000f },
            new CityServiceSpec { Kind = CityServiceKind.Health, Tier = 1, Prefab = "MedicalClinic02", LotX = 5, LotY = 5, Capacity = 7500, Range = 2500f },
            new CityServiceSpec { Kind = CityServiceKind.Health, Tier = 2, Prefab = "MedicalClinic01", LotX = 11, LotY = 6, Capacity = 15000, Range = 5000f },
            new CityServiceSpec { Kind = CityServiceKind.Health, Tier = 3, Prefab = "Hospital01", LotX = 23, LotY = 10, Capacity = 50000, Range = 7500f },
            new CityServiceSpec { Kind = CityServiceKind.Education, Role = "elementary", Prefab = "ElementarySchool02", LotX = 9, LotY = 6, Capacity = 7500, Range = 1500f },
            new CityServiceSpec { Kind = CityServiceKind.Education, Role = "high", Prefab = "HighSchool02", LotX = 12, LotY = 8, Capacity = 15000, Range = 3500f },
            new CityServiceSpec { Kind = CityServiceKind.Education, Role = "college", Tier = 3, Prefab = "College01", LotX = 22, LotY = 16, Capacity = 30000, Range = 6000f },
            new CityServiceSpec { Kind = CityServiceKind.Garbage, Tier = 1, Prefab = "Landfill01", LotX = 17, LotY = 15, Capacity = 500000, Range = 0f },
            new CityServiceSpec { Kind = CityServiceKind.Garbage, Tier = 2, Prefab = "RecyclingCenter01", LotX = 22, LotY = 18, Capacity = 300000, Range = 0f },
            new CityServiceSpec { Kind = CityServiceKind.Garbage, Tier = 3, Prefab = "IncinerationPlant01", LotX = 25, LotY = 27, Capacity = 800000, Range = 0f },
            new CityServiceSpec { Kind = CityServiceKind.Deathcare, Tier = 1, Prefab = "Crematorium01", LotX = 8, LotY = 10, Capacity = 100, Range = 0f },
            new CityServiceSpec { Kind = CityServiceKind.Deathcare, Tier = 2, Prefab = "Cemetery02", LotX = 14, LotY = 6, Capacity = 500, Range = 0f },
            new CityServiceSpec { Kind = CityServiceKind.Deathcare, Tier = 3, Prefab = "Cemetery01", LotX = 16, LotY = 25, Capacity = 1500, Range = 0f },
            new CityServiceSpec { Kind = CityServiceKind.Park, Tier = 1, Prefab = "BasketballCourt01", LotX = 3, LotY = 4, Capacity = 1500, Range = 3500f },
            new CityServiceSpec { Kind = CityServiceKind.Park, Tier = 2, Prefab = "BicyclePark01", LotX = 4, LotY = 4, Capacity = 1000, Range = 2500f },
            new CityServiceSpec { Kind = CityServiceKind.Park, Tier = 3, Prefab = "BotanicalGarden01", LotX = 12, LotY = 16, Capacity = 9000, Range = 5000f },
            new CityServiceSpec { Kind = CityServiceKind.Park, Role = "plaza", Tier = 2, Prefab = "CityPark02", LotX = 6, LotY = 6, Capacity = 1200, Range = 4000f },
            new CityServiceSpec { Kind = CityServiceKind.Park, Role = "plaza", Tier = 3, Prefab = "SunkenPlaza01", LotX = 8, LotY = 10, Capacity = 3000, Range = 6000f },
            // (V11) large public parks join the premium park level: multipurpose park (8×16) and winding park (12×12)
            new CityServiceSpec { Kind = CityServiceKind.Park, Role = "largepark", Tier = 3, Prefab = "CityPark07", LotX = 8, LotY = 16, Capacity = 1000, Range = 3600f },
            new CityServiceSpec { Kind = CityServiceKind.Park, Role = "grandpark", Tier = 3, Prefab = "CityPark11", LotX = 12, LotY = 12, Capacity = 500, Range = 2000f },
            // (V11) university campus: 40×28 lot only fits a merged campus parcel (see CityLayout.Campuses)
            new CityServiceSpec { Kind = CityServiceKind.Education, Role = "university", Tier = 3, Prefab = "University01", LotX = 40, LotY = 28, Capacity = 15000, Range = 14000f },
            // (V11) public transport: bus (T1..T3), subway and rail (T2..T3), harbour and airport (T3)
            new CityServiceSpec { Kind = CityServiceKind.Transit, Role = "bus", Tier = 1, Prefab = "BusStation02", LotX = 4, LotY = 6, Capacity = 20000, Range = 7000f },
            new CityServiceSpec { Kind = CityServiceKind.Transit, Role = "bus", Tier = 2, Prefab = "BusStation03", LotX = 8, LotY = 10, Capacity = 30000, Range = 8000f },
            new CityServiceSpec { Kind = CityServiceKind.Transit, Role = "bus", Tier = 3, Prefab = "BusStation01", LotX = 13, LotY = 13, Capacity = 45000, Range = 9000f },
            new CityServiceSpec { Kind = CityServiceKind.Transit, Role = "metro", Tier = 2, Prefab = "SubwayStation01", LotX = 3, LotY = 2, Capacity = 25000, Range = 6000f },
            new CityServiceSpec { Kind = CityServiceKind.Transit, Role = "metro", Tier = 3, Prefab = "SubwayStation02", LotX = 21, LotY = 6, Capacity = 40000, Range = 7000f },
            new CityServiceSpec { Kind = CityServiceKind.Transit, Role = "rail", Tier = 2, Prefab = "TrainStation03", LotX = 25, LotY = 5, Capacity = 30000, Range = 9000f },
            new CityServiceSpec { Kind = CityServiceKind.Transit, Role = "rail", Tier = 3, Prefab = "TrainStation01", LotX = 25, LotY = 14, Capacity = 50000, Range = 10000f },
            new CityServiceSpec { Kind = CityServiceKind.Transit, Role = "ferry", Tier = 3, Prefab = "Harbor01", LotX = 38, LotY = 11, Capacity = 25000, Range = 9000f },
            new CityServiceSpec { Kind = CityServiceKind.Transit, Role = "air", Tier = 3, Prefab = "Airport01", LotX = 142, LotY = 47, Capacity = 60000, Range = 16000f },
            // (V11) telecom towers cover the whole map; level scales the planned demand
            new CityServiceSpec { Kind = CityServiceKind.Telecom, Tier = 1, Prefab = "TelecomTower01", LotX = 7, LotY = 7, Capacity = 20000, Range = 5000f },
            // (V11) landmarks unlock progressively: observation tower (1) → cathedral (2) → bell tower (3)
            new CityServiceSpec { Kind = CityServiceKind.Landmark, Role = "tower", Tier = 1, Prefab = "ObservationTower01", LotX = 19, LotY = 14, Capacity = 8000, Range = 7500f },
            new CityServiceSpec { Kind = CityServiceKind.Landmark, Role = "cathedral", Tier = 2, Prefab = "NotreDame", LotX = 10, LotY = 25, Capacity = 15000, Range = 10000f },
            new CityServiceSpec { Kind = CityServiceKind.Landmark, Role = "bell", Tier = 3, Prefab = "XianBellTower", LotX = 16, LotY = 16, Capacity = 15000, Range = 10000f },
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
        /// <summary>(V11) Real prefab geometry height (m) for the preview columns.</summary>
        public float Height;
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
        public float Range;
        public float Demand;
        /// <summary>(V6) demand units within the coverage range of a placed building of this line (same service region).</summary>
        public float Covered;
        public int Need, Count, Capacity, Unmet;
        /// <summary>True when every placed building of this line covers the whole scope within its range.</summary>
        public bool InRange = true;
    }

    public sealed class CityServices
    {
        public List<CityServiceBuilding> Buildings = new List<CityServiceBuilding>();
        public List<CityServiceLine> Lines = new List<CityServiceLine>();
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
                case CityServiceKind.Park: return residents * (spec.Role == "plaza" ? 0.05f : 0.20f);
                case CityServiceKind.Education:
                    return spec.Role == "university" ? residents * 0.03f
                        : spec.Role == "college" ? residents * 0.05f
                        : spec.Role == "high" ? residents * 0.10f : residents * 0.20f;
                case CityServiceKind.Deathcare: return residents * 0.005f;
                case CityServiceKind.Transit:
                    switch (spec.Role)
                    {
                        case "bus": return (residents + jobs) * 0.04f;
                        case "metro": return (residents + jobs) * 0.025f;
                        case "rail": return (residents + jobs) * 0.02f;
                        case "ferry": return (residents + jobs) * 0.004f;
                        case "air": return (residents + jobs) * 0.003f;
                        default: return (residents + jobs) * 0.01f;
                    }
                case CityServiceKind.Telecom: return residents * 0.03f;
                case CityServiceKind.Landmark: return residents * 0.002f;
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
                case CityServiceKind.Transit: return "transit";
                case CityServiceKind.Telecom: return "telecom";
                case CityServiceKind.Landmark: return "landmark";
                default: return "park";
            }
        }

        public static int ServiceLevel(CityDesign design, CityServiceKind kind)
        {
            if (design == null) return 0;
            switch (kind)
            {
                case CityServiceKind.Fire: return design.Fire;
                case CityServiceKind.Police: return design.Police;
                case CityServiceKind.Health: return design.Healthcare;
                case CityServiceKind.Education: return design.Education;
                case CityServiceKind.Garbage: return design.Garbage;
                case CityServiceKind.Deathcare: return design.Deathcare;
                case CityServiceKind.Transit: return design.Transit;
                case CityServiceKind.Telecom: return design.Telecom;
                case CityServiceKind.Landmark: return design.Landmarks;
                default: return design.Parks;
            }
        }

        /// <summary>
        /// The service prefabs active for the design's service levels. Specs with Tier 0 (elementary / high
        /// school) are always included; for grouped specs with tiers (fire house / station, clinic / hospital,
        /// landfill / recycling / incineration, …) the highest tier not above the design level is chosen.
        /// </summary>
        public static CityServiceSpec[] ActiveSpecs(CityServiceSpec[] all, CityDesign design)
        {
            all = all ?? CityServiceSpec.Defaults();
            design = (design ?? new CityDesign()).Sanitize();
            var result = new List<CityServiceSpec>();
            var groups = new Dictionary<string, List<CityServiceSpec>>(StringComparer.Ordinal);
            var groupOrder = new List<string>();
            foreach (var spec in all)
            {
                if (spec == null) continue;
                string key = ((int)spec.Kind) + "|" + (spec.Role ?? "");
                if (!groups.TryGetValue(key, out var list))
                {
                    list = new List<CityServiceSpec>();
                    groups[key] = list;
                    groupOrder.Add(key);
                }
                list.Add(spec);
            }
            foreach (var key in groupOrder)
            {
                var list = groups[key];
                bool tiered = false;
                foreach (var spec in list) if (spec.Tier > 0) { tiered = true; break; }
                if (!tiered) { result.AddRange(list); continue; }
                int level = ServiceLevel(design, list[0].Kind);
                int bestTier = 0;
                foreach (var spec in list)
                    if (spec.Tier > 0 && spec.Tier <= level && spec.Tier > bestTier) bestTier = spec.Tier;
                if (bestTier <= 0) continue;
                foreach (var spec in list)
                    if (spec.Tier == bestTier) result.Add(spec);
            }
            return result.ToArray();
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
                var (qr, qj) = CityZones.PerCell(q.Element, q.ZoneId);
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
            var roadBlocked = CityObstacles.BlockedBlocksByNonGridRoads(layout);
            var blockRoads = CityObstacles.RoadsNearBlocks(layout);
            var campusBlocks = layout.CampusBlocks ?? new HashSet<int>();
            var reserved = new List<CityBlock>();
            var allBlocks = new List<CityBlock>(blocks.Count);
            foreach (var b in blocks)
            {
                if (campusBlocks.Contains(b.Index)) continue;
                allBlocks.Add(b);
                if (layout.LandUse.IsReserved(b.Index)
                    && (b.Index >= roadBlocked.Length || !roadBlocked[b.Index])) reserved.Add(b);
            }
            var placed = new List<(float2 Min, float2 Max)>();
            float margin = settings.UtilityMargin;
            // (V11) per-block occupancy index: a candidate lot lies inside one block, so its overlap test only
            // needs the buildings of that block (plus loose campus / shoreline lots placed across blocks).
            var blockPlaced = new List<(float2 Min, float2 Max)>[blocks.Count];
            var loosePlaced = new List<(float2 Min, float2 Max)>();
            bool OverlapsBlock(int bi, float x0, float z0, float x1, float z1)
            {
                if (bi >= 0 && bi < blockPlaced.Length && blockPlaced[bi] != null)
                    foreach (var p in blockPlaced[bi])
                        if (x0 < p.Max.x + margin && x1 > p.Min.x - margin && z0 < p.Max.y + margin && z1 > p.Min.y - margin) return true;
                foreach (var p in loosePlaced)
                    if (x0 < p.Max.x + margin && x1 > p.Min.x - margin && z0 < p.Max.y + margin && z1 > p.Min.y - margin) return true;
                return false;
            }
            foreach (var ub in layout.Utilities.Buildings)
                if (ub.Min.x <= ub.Max.x && ub.Min.y <= ub.Max.y)
                {
                    placed.Add((ub.Min, ub.Max));
                    if (ub.Block >= 0 && ub.Block < blockPlaced.Length)
                    {
                        var pl0 = blockPlaced[ub.Block] ?? (blockPlaced[ub.Block] = new List<(float2 Min, float2 Max)>());
                        pl0.Add((ub.Min, ub.Max));
                    }
                    else loosePlaced.Add((ub.Min, ub.Max));
                }
            bool Overlaps(float rx0, float rz0, float rx1, float rz1)
            {
                foreach (var pl in placed)
                    if (rx0 < pl.Max.x + margin && rx1 > pl.Min.x - margin && rz0 < pl.Max.y + margin && rz1 > pl.Min.y - margin) return true;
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

            // a service building on a block side of service region `comp`, nearest `at` first
            // (flat ground: the first fitting spot wins; slopes: the flattest up to UtilityMaxGrade × long side)
            CityServiceBuilding TryPlaceSingle(CityServiceSpec spec, int comp, float2 at)
            {
                // A facility only serves blocks within its coverage range, so look for a spot that is actually
                // in range: an isolated block may be far from every reserved block, but it can still host a
                // facility on its own frontage.
                float range = spec.Range > 0f ? spec.Range : math.max(100f, settings.ServiceFallbackRange);
                var placedBuilding = TryPlaceFrom(reserved, spec, comp, at, range);
                // If the reserved blocks of this component are full, any block of the component can host the
                // facility (services are direct-spawned; the map stays playable instead of leaving a gap).
                if (placedBuilding == null) placedBuilding = TryPlaceFrom(allBlocks, spec, comp, at, range);
                return placedBuilding;
            }

            // (V11) shoreline service lot (harbour): the water side of a shore access road, front dry, back wet
            CityServiceBuilding TryPlaceServiceShore(CityServiceSpec spec, int comp, float2 at)
            {
                float W = spec.LotX * LotCell, D = spec.LotY * LotCell;
                float2 innerMin = layout.BuildMin, innerMax = layout.BuildMax;
                CityServiceBuilding best = null;
                float bestDist = float.MaxValue;
                foreach (var e in layout.Roads)
                {
                    if (e.Class == CityRoadClass.Highway || e.GridKind >= 0 || !e.ShoreAccess) continue;
                    if (e.Index < 0 || e.Index >= compOfEdge.Length || compOfEdge[e.Index] != comp) continue;
                    float2 d0 = new float2(e.D.x - e.A.x, e.D.z - e.A.z);
                    float len = math.length(d0);
                    if (len < W + 2f * margin) continue;
                    float2 tan = d0 / len;
                    float2 nrm = new float2(tan.y, -tan.x);
                    float hw = settings.WidthOf(e.Class) * 0.5f;
                    float lo = margin + W * 0.5f, hi = len - margin - W * 0.5f;
                    if (hi < lo) continue;
                    for (int side = 0; side < 2; side++)
                    {
                        float sgn = side == 0 ? 1f : -1f;
                        float2 outward = nrm * sgn;
                        float yaw = math.atan2(-outward.x, -outward.y);
                        for (float along = lo; along <= hi + 1e-3f; along += LotCell)
                        {
                            float2 rp = new float2(e.A.x, e.A.z) + tan * along;
                            float2 front = rp + outward * (hw + 0.5f);
                            float2 back = front + outward * D;
                            // (V11) a natural shoreline is not a straight line: allow up to two wet front samples
                            // (small coves at a corner of the 152 m harbour lot) and require most of the back
                            // edge to lie in the water, instead of demanding all 9 samples on a perfect strip.
                            int frontWet = 0, backWet = 0;
                            for (int s = 0; s < 9; s++)
                            {
                                float off = math.lerp(-(W * 0.5f - 0.05f), W * 0.5f - 0.05f, s / 8f);
                                if (site.WaterAt(front + tan * off) >= 0.15f) frontWet++;
                                if (site.WaterAt(back + tan * off) >= 0.05f) backWet++;
                            }
                            if (frontWet > 2 || backWet < 5) continue;
                            float2 ctr = (front + back) * 0.5f;
                            float hx = math.abs(tan.x) * W * 0.5f + math.abs(outward.x) * D * 0.5f;
                            float hz = math.abs(tan.y) * W * 0.5f + math.abs(outward.y) * D * 0.5f;
                            float rx0 = ctr.x - hx, rx1 = ctr.x + hx, rz0 = ctr.y - hz, rz1 = ctr.y + hz;
                            if (rx0 < innerMin.x || rz0 < innerMin.y || rx1 > innerMax.x || rz1 > innerMax.y) continue;
                            if (Overlaps(rx0, rz0, rx1, rz1)) continue;
                            if (CityObstacles.OverlapsRoad(layout, new float2(rx0, rz0), new float2(rx1, rz1), 0.15f)) continue;
                            float dist = math.distance(ctr, at);
                            if (best != null && dist >= bestDist) continue;
                            bestDist = dist;
                            best = new CityServiceBuilding
                            {
                                Kind = spec.Kind, Role = spec.Role ?? "", Prefab = spec.Prefab,
                                Position = new float3(back.x, site.HeightAt(back), back.y), Yaw = yaw,
                                Block = -1, Side = side == 0 ? 3 : 2, Chunk = e.Chunk,
                                Capacity = spec.Capacity, Range = spec.Range, Height = spec.Height,
                                Min = new float2(rx0, rz0), Max = new float2(rx1, rz1),
                                Reach = ReachOf(ctr),
                            };
                            break;
                        }
                    }
                }
                if (best != null)
                {
                    placed.Add((best.Min, best.Max));
                    loosePlaced.Add((best.Min, best.Max));
                }
                return best;
            }

            CityServiceBuilding TryPlace(CityServiceSpec spec, List<CityServiceSpec> fallbacks, int comp, float2 at)
            {
                CityServiceBuilding pl = spec.Role == "university" || spec.Role == "air" ? TryPlaceCampus(spec, comp, at) : null;
                if (pl == null && spec.Role == "ferry") pl = TryPlaceServiceShore(spec, comp, at);
                if (pl == null) pl = TryPlaceSingle(spec, comp, at);
                if (pl != null) return pl;
                if (fallbacks != null)
                    for (int i = 0; i < fallbacks.Count; i++)
                    {
                        pl = TryPlaceSingle(fallbacks[i], comp, at);
                        if (pl != null) return pl;
                    }
                return null;
            }

            CityServiceBuilding TryPlaceFrom(List<CityBlock> source, CityServiceSpec spec, int comp, float2 at, float maxDist = float.MaxValue)
            {
                if (spec == null || string.IsNullOrEmpty(spec.Prefab) || source.Count == 0) return null;
                if (comp < 0) return null;
                float W = spec.LotX * LotCell, D = spec.LotY * LotCell;
                // V7: buildings are spawned directly (no tool placement validation), so a mildly sloping reserve lot
                // is acceptable; this finds room on hilly maps where 6 % grade left none.
                float maxRange = math.max(0.8f, settings.UtilityMaxGrade * 2f * math.max(W, D));
                var order = new List<CityBlock>(source);
                order.Sort((a, b) =>
                {
                    float da = math.distance(a.Center, at), db = math.distance(b.Center, at);
                    if (math.abs(da - db) > 1e-3f) return da.CompareTo(db);
                    return (a.Row * n1 + a.Col).CompareTo(b.Row * n1 + b.Col);
                });
                foreach (var b in order)
                {
                    if (math.distance(b.Center, at) > maxDist + 1e-3f) break;
                    // A block crossed by a non-grid road is not skipped as a whole: the exact lot-vs-road test
                    // below places the building on one of its free frontages when there is room.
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
                            if (OverlapsBlock(b.Index, rx0, rz0, rx1, rz1)) continue;
                            if (b.Index >= 0 && b.Index < blockRoads.Length
                                && CityObstacles.OverlapsRoad(blockRoads[b.Index], new float2(rx0, rz0), new float2(rx1, rz1), 0.15f)) continue;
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
                                Capacity = spec.Capacity, Range = spec.Range, Height = spec.Height,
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
                        if (best.Block >= 0 && best.Block < blockPlaced.Length)
                        {
                            var list = blockPlaced[best.Block] ?? (blockPlaced[best.Block] = new List<(float2 Min, float2 Max)>());
                            list.Add((best.Min, best.Max));
                        }
                        else loosePlaced.Add((best.Min, best.Max));
                        return best;
                    }
                }
                return null;
            }

            // (V11) a university campus sits on two adjacent reserved blocks merged into one parcel: the
            // shared local street between them was left out of the road plan (layout.Campuses).
            CityServiceBuilding TryPlaceCampus(CityServiceSpec spec, int comp, float2 at)
            {
                if (layout.Campuses == null || layout.Campuses.Count == 0) return null;
                float W = spec.LotX * LotCell, D = spec.LotY * LotCell;
                float maxRange = math.max(0.8f, settings.UtilityMaxGrade * 2f * math.max(W, D));
                CityServiceBuilding bestAll = null;
                float bestAllFlat = float.MaxValue, bestAllDist = float.MaxValue;
                foreach (var cp in layout.Campuses)
                {
                    if (cp == null || cp.BlockA < 0) continue;
                    int row = cp.Row, col = cp.Col, pw = math.max(1, cp.W), ph = math.max(1, cp.H);
                    if (col < 0 || row < 0 || col + pw > n || row + ph > n) continue;
                    float cellX = gMin.x + col * S2.x, cellX1 = cellX + pw * S2.x;
                    float cellZ = gMin.y + row * S2.y, cellZ1 = cellZ + ph * S2.y;
                    int cL = col < n ? vChunk[col * n + row] : -1;
                    int cR = col + pw <= n ? vChunk[(col + pw) * n + row] : -1;
                    int cB = row < n ? hChunk[row * n + col] : -1;
                    int cT = row + ph <= n ? hChunk[(row + ph) * n + col] : -1;
                    for (int rr = row + 1; rr < row + ph && rr < n; rr++)
                    {
                        cL = math.max(cL, col < n ? vChunk[col * n + rr] : -1);
                        cR = math.max(cR, col + pw <= n ? vChunk[(col + pw) * n + rr] : -1);
                    }
                    for (int cc = col + 1; cc < col + pw && cc < n; cc++)
                    {
                        cB = math.max(cB, hChunk[row * n + cc]);
                        cT = math.max(cT, row + ph <= n ? hChunk[(row + ph) * n + cc] : -1);
                    }
                    float hwL = cL >= 0 ? settings.WidthOf(settings.LineClass(col)) * 0.5f : 0.5f;
                    float hwR = cR >= 0 ? settings.WidthOf(settings.LineClass(col + pw)) * 0.5f : 0.5f;
                    float hwB = cB >= 0 ? settings.WidthOf(settings.LineClass(row)) * 0.5f : 0.5f;
                    float hwT = cT >= 0 ? settings.WidthOf(settings.LineClass(row + ph)) * 0.5f : 0.5f;
                    float ix0 = cellX + hwL, ix1 = cellX1 - hwR, iz0 = cellZ + hwB, iz1 = cellZ1 - hwT;
                    if (ix1 - ix0 < W + 2f * margin || iz1 - iz0 < D + 2f * margin) continue;
                    CityServiceBuilding best = null;
                    float bestFlat = float.MaxValue, bestDist = float.MaxValue;
                    for (int side = 0; side < 4; side++)
                    {
                        int chunk;
                        int sideEdge;
                        sideEdge = -1;
                        if (side == 0)
                        {
                            chunk = cB;
                            for (int cc = col; cc < col + pw; cc++)
                            {
                                int ee = hEdge[row * n + cc];
                                if (ee < 0) continue;
                                sideEdge = ee;
                                if (!sharedNetwork || compOfEdge[ee] == comp) break;
                            }
                        }
                        else if (side == 1)
                        {
                            chunk = cT;
                            for (int cc = col; cc < col + pw; cc++)
                            {
                                int ee = hEdge[(row + ph) * n + cc];
                                if (ee < 0) continue;
                                sideEdge = ee;
                                if (!sharedNetwork || compOfEdge[ee] == comp) break;
                            }
                        }
                        else if (side == 2)
                        {
                            chunk = cL;
                            for (int rr = row; rr < row + ph; rr++)
                            {
                                int ee = vEdge[col * n + rr];
                                if (ee < 0) continue;
                                sideEdge = ee;
                                if (!sharedNetwork || compOfEdge[ee] == comp) break;
                            }
                        }
                        else
                        {
                            chunk = cR;
                            for (int rr = row; rr < row + ph; rr++)
                            {
                                int ee = vEdge[(col + pw) * n + rr];
                                if (ee < 0) continue;
                                sideEdge = ee;
                                if (!sharedNetwork || compOfEdge[ee] == comp) break;
                            }
                        }
                        if (chunk < 0 || sideEdge < 0) continue;
                        if (!sharedNetwork && compOfEdge[sideEdge] != comp) continue;
                        bool alongX = side == 0 || side == 1;
                        float lo = alongX ? ix0 + margin : iz0 + margin;
                        float hi = alongX ? ix1 - margin : iz1 - margin;
                        float room = alongX ? iz1 - iz0 : ix1 - ix0;
                        if (hi - lo < W || room < D + 2f * margin) continue;
                        float maxOff = (hi - lo - W) * 0.5f;
                        float mid = (lo + hi) * 0.5f;
                        for (int k = 0; k < 512; k++)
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
                            bool roadHit = false;
                            var cpBlocks = cp.Blocks != null && cp.Blocks.Length > 0 ? cp.Blocks : new[] { cp.BlockA, cp.BlockB };
                            foreach (int bi in cpBlocks)
                                if (bi >= 0 && bi < blockRoads.Length
                                    && CityObstacles.OverlapsRoad(blockRoads[bi], new float2(rx0, rz0), new float2(rx1, rz1), 0.15f)) { roadHit = true; break; }
                            if (roadHit) continue;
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
                                Block = cp.BlockA, Side = side, Chunk = chunk,
                                Capacity = spec.Capacity, Range = spec.Range, Height = spec.Height,
                                Min = new float2(rx0, rz0), Max = new float2(rx1, rz1),
                                Reach = ReachOf(new float2((rx0 + rx1) * 0.5f, (rz0 + rz1) * 0.5f)),
                            };
                        }
                    }
                    if (best != null && (bestAll == null
                        || bestFlat < bestAllFlat - 1e-3f
                        || (math.abs(bestFlat - bestAllFlat) <= 1e-3f && bestDist < bestAllDist - 1e-3f)))
                    {
                        bestAll = best;
                        bestAllFlat = bestFlat;
                        bestAllDist = bestDist;
                    }
                }
                if (bestAll != null)
                {
                    placed.Add((bestAll.Min, bestAll.Max));
                    loosePlaced.Add((bestAll.Min, bestAll.Max));
                }
                return bestAll;
            }

            // ── V6 coverage: whole map = towns (one town = one walkable district); smaller scopes = the scope ──
            //    Every demand block is covered by a facility of its own service region within the prefab range
            //    (distance-free services use ServiceFallbackRange); capacity is topped up near overloaded blocks.
            var design = settings.Design ?? new CityDesign();
            var allSpecs = settings.Services ?? CityServiceSpec.Defaults();
            var specs = ActiveSpecs(allSpecs, design);
            var fallbacks = new List<CityServiceSpec>[specs.Length];
            for (int si = 0; si < specs.Length; si++)
            {
                var sp = specs[si];
                if (sp.Tier <= 0) continue;
                var lower = new List<CityServiceSpec>();
                foreach (var cand in allSpecs)
                {
                    if (cand == null || cand.Kind != sp.Kind || (cand.Role ?? "") != (sp.Role ?? "")) continue;
                    if (cand.Tier <= 0 || cand.Tier >= sp.Tier) continue;
                    if (cand.Prefab == sp.Prefab) continue;
                    lower.Add(cand);
                }
                if (sp.Role == "university")
                {
                    // a campus lot that does not fit falls back to the college building
                    foreach (var cand in allSpecs)
                        if (cand != null && cand.Kind == CityServiceKind.Education && cand.Role == "college"
                            && !string.IsNullOrEmpty(cand.Prefab) && cand.Prefab != sp.Prefab)
                        {
                            lower.Add(cand);
                            break;
                        }
                }
                if (lower.Count == 0) continue;
                lower.Sort((a, b) => b.Tier.CompareTo(a.Tier));
                fallbacks[si] = lower;
            }
            var order = new List<int>();
            for (int k = 0; k < specs.Length; k++)
                if (specs[k] != null) order.Add(k);
            order.Sort((a, b) =>
            {
                long areaA = (long)specs[a].LotX * specs[a].LotY, areaB = (long)specs[b].LotX * specs[b].LotY;
                return areaA != areaB ? areaB.CompareTo(areaA) : a.CompareTo(b);
            });
            var lines = new CityServiceLine[specs.Length];
            for (int oi = 0; oi < order.Count; oi++)
            {
                int si = order[oi];
                lines[si] = new CityServiceLine { Kind = specs[si].Kind, Role = specs[si].Role ?? "", Prefab = specs[si].Prefab, Range = specs[si].Range };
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
                float scale = spec.Kind == CityServiceKind.Park ? design.ServiceScale(CityElementIds.Parks)
                    : spec.Kind == CityServiceKind.Fire ? design.ServiceScale(CityElementIds.Fire)
                    : spec.Kind == CityServiceKind.Police ? design.ServiceScale(CityElementIds.Police)
                    : spec.Kind == CityServiceKind.Health ? design.ServiceScale(CityElementIds.Healthcare)
                    : spec.Kind == CityServiceKind.Education ? design.ServiceScale(CityElementIds.Education)
                    : spec.Kind == CityServiceKind.Garbage ? design.ServiceScale(CityElementIds.Garbage)
                    : spec.Kind == CityServiceKind.Deathcare ? design.ServiceScale(CityElementIds.Deathcare)
                    : spec.Kind == CityServiceKind.Transit ? design.ServiceScale(CityElementIds.Transit)
                    : spec.Kind == CityServiceKind.Telecom ? design.ServiceScale(CityElementIds.Telecom)
                    : spec.Kind == CityServiceKind.Landmark ? design.ServiceScale(CityElementIds.Landmarks) : 0f;
                if (spec.Capacity <= 0 || scale <= 0f) continue;
                float totalDemand = 0f;
                for (int k = 0; k < blocks.Count; k++)
                {
                    demand[k] = blockComp[k] >= 0 ? DemandOf(spec, blockRes[k], blockJobs[k]) * scale : 0f;
                    totalDemand += demand[k];
                    cover[k] = -1;
                    failed[k] = false;
                    overHandled[k] = false;
                }
                if (totalDemand <= 0f) continue;
                float baseRange = spec.Range > 0f ? spec.Range : math.max(100f, settings.ServiceFallbackRange);
                var facs = new List<CityServiceBuilding>();
                var facComp = new List<int>();
                var facPos = new List<float2>();
                var facCap = new List<int>();
                var facRange = new List<float>();
                int failedFacilities = 0;
                void AddFacility(CityServiceBuilding pl, int comp)
                {
                    facs.Add(pl);
                    facComp.Add(comp);
                    facPos.Add(new float2((pl.Min.x + pl.Max.x) * 0.5f, (pl.Min.y + pl.Max.y) * 0.5f));
                    facCap.Add(pl.Capacity);
                    facRange.Add(pl.Range > 0f ? pl.Range : baseRange);
                }
                void CoverAround(int fi)
                {
                    var fp = facPos[fi];
                    int fc = facComp[fi];
                    float fr = facRange[fi];
                    for (int k = 0; k < blocks.Count; k++)
                        if (demand[k] > 0f && cover[k] < 0 && (sharedNetwork || blockComp[k] == fc) && math.distance(blocks[k].Center, fp) <= fr + 1e-3f)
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
                    var pl = TryPlace(spec, fallbacks[si], blockComp[pick], blocks[pick].Center);
                    // (V11) a failed placement is retried only in other road components (a campus / shoreline lot
                    // may exist in a different component); all blocks of the failed component are skipped so the
                    // whole placement scan never repeats for every uncovered block.
                    if (pl == null)
                    {
                        failedFacilities++;
                        int pc = blockComp[pick];
                        if (sharedNetwork) { for (int k = 0; k < blocks.Count; k++) failed[k] = true; break; }
                        for (int k = 0; k < blocks.Count; k++) if (blockComp[k] == pc) failed[k] = true;
                        continue;
                    }
                    AddFacility(pl, blockComp[pick]);
                    int fi = facs.Count - 1;
                    // the new facility is at the block itself; mark every block inside its range
                    CoverAround(fi);
                    if (cover[pick] < 0) cover[pick] = fi;   // its own block is served even on a tight lot
                }
                // 2. capacity: assign each covered block to its nearest covering facility of the same region;
                //    overloaded facilities get an extra one near the farthest assigned block (until it fits or fails).
                //    (V11) stop when an added facility does not reduce the largest overload, so a placement that
                //    cannot get closer to the overloaded demand never floods the plan with hundreds of copies.
                int lastOverF = -1; float lastExcess = float.MaxValue; int stuck = 0;
                for (int iter = 0; iter < 256; iter++)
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
                            if (d > facRange[f] + 1e-3f) continue;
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
                    if (overF == lastOverF && overExcess >= lastExcess - 1e-3f)
                    {
                        if (++stuck >= 2) break;
                    }
                    else stuck = 0;
                    lastOverF = overF;
                    lastExcess = overExcess;
                    int pick = -1; float far = -1f;
                    for (int k = 0; k < blocks.Count; k++)
                    {
                        if (assign[k] != overF || overHandled[k]) continue;
                        float d = math.distance(blocks[k].Center, facPos[overF]);
                        if (pick < 0 || d > far + 1e-4f) { pick = k; far = d; }
                    }
                    if (pick < 0) break;
                    var pl = TryPlace(spec, fallbacks[si], blockComp[pick], blocks[pick].Center);
                    if (pl == null)
                    {
                        failedFacilities++;
                        if (sharedNetwork) break;
                        for (int k = 0; k < blocks.Count; k++) if (assign[k] == overF) overHandled[k] = true;
                        continue;
                    }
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
                        if (d > facRange[f] + 1e-3f) continue;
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
            int fire = 0, police = 0, health = 0, education = 0, garbage = 0, deathcare = 0, park = 0, transit = 0, telecom = 0, landmark = 0, unmet = 0;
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
                    case CityServiceKind.Transit: transit += line.Count; break;
                    case CityServiceKind.Telecom: telecom += line.Count; break;
                    case CityServiceKind.Landmark: landmark += line.Count; break;
                    default: park += line.Count; break;
                }
                if (line.Demand > 0f)
                {
                    float pct = line.Demand > 1e-3f ? line.Covered / line.Demand * 100f : 100f;
                    parts.Add($"{KindId(line.Kind)}{(string.IsNullOrEmpty(line.Role) ? "" : "-" + line.Role)} {line.Count}/{line.Need} ({line.Capacity} cap, cover {pct:F0}%{(line.InRange && line.Unmet == 0 ? "" : " — GAP")})");
                }
            }
            u.Unmet = unmet;

            var st = layout.Stats;
            st.ServiceFire = fire; st.ServicePolice = police; st.ServiceHealth = health; st.ServiceEducation = education;
            st.ServiceGarbage = garbage; st.ServiceDeathcare = deathcare; st.ServicePark = park;
            st.ServiceTransit = transit; st.ServiceTelecom = telecom; st.ServiceLandmark = landmark;
            st.ServiceUnmet = unmet;
            st.ServiceResidents = (int)Math.Round(totalRes);
            st.ServiceJobs = (int)Math.Round(totalJobs);
            st.AmenityBlocks = 0;
            string lines0 = parts.Count > 0 ? string.Join("; ", parts) : "no demand";
            st.ServiceNote = $"residents {totalRes:F0}, jobs {totalJobs:F0} — {lines0}";
            u.Note = st.ServiceNote;
            return u;
        }
    }
}
