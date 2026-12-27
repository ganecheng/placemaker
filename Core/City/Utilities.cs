// Placemaker — City mode V4: water, sewage and electricity (GPL-3.0).
//
// Pure: estimates the water / sewage / power demand from the planned zone cells and places the
// utility buildings the game accepts:
//   * power: a coal power plant (large lot) on a reserved block along a kept road; it feeds the
//     road's low-voltage grid (RequireRoad, HasLowVoltageNode);
//   * water: a groundwater pump on a reserved block where the ground holds enough groundwater
//     (game: m_Amount >= 500; a cell with 4000+ gives full capacity), or, where there is no/weak
//     groundwater, a surface water pump on the shoreline of a lake;
//   * sewage: a sewage outlet on the shoreline (its prefab is RoadSide, OnGround, Shoreline).
// Shoreline lots (surface pump / sewage outlet) follow the game's validation: the front edge
// (toward the road) is dry land and the whole back edge is in water (0.2 m+ deep); the lot sits on
// the water side of a kept grid road whose other side has no block (the skipped water cell), so it
// never eats zoning strips, faces the road (front 0.5-7 m from the road edge, inside the game's
// 8.4 m road-connection reach) and its back reaches into the water. The transform origin is the
// lot's back edge centre, local +Z faces the road (BuildingUtils.CalculateFrontPosition).
// Ordinary roads carry water, sewage and low-voltage power, so no extra pipes or lines are needed.
// Buildings belong to the chunk of their frontage road (built in a second pass after its roads).

using System;
using System.Collections.Generic;
using Unity.Mathematics;

namespace Placemaker.Core.City
{
    public enum CityUtilityKind { Water = 0, Sewage = 1, Power = 2 }

    /// <summary>One utility building prefab and the lot / capacity the planner uses for it.</summary>
    public sealed class CityUtilitySpec
    {
        public CityUtilityKind Kind;
        public string Prefab = "";
        public int LotX = 2, LotY = 2;     // game lot cells of 4 m: width along the frontage, depth into the block
        public int Capacity;               // water/sewage units or electricity units (0 = unknown: never placed)
        /// <summary>The game requires the lot to straddle a shoreline (front edge on land, back edge in water).</summary>
        public bool Shoreline;
        /// <summary>Local (x, z) offsets of the prefab's water intake sub-objects: the game samples the water depth
        /// there for a surface pump's capacity (empty = estimate from the lot's back edge).</summary>
        public float2[] WaterSourceOffsets;
    }

    public sealed class CityUtilityBuilding
    {
        public int Index;
        public CityUtilityKind Kind;
        public string Prefab = "";
        public string CategoryId => Kind == CityUtilityKind.Power ? "power" : Kind == CityUtilityKind.Sewage ? "sewage" : "water";
        /// <summary>Transform origin (lot back edge centre; see file header).</summary>
        public float3 Position;
        public float Yaw;
        public int Block;
        /// <summary>0 = road at -z, 1 = +z, 2 = -x, 3 = +x.</summary>
        public int Side;
        public int Chunk;
        public bool Shoreline;
        public int Capacity;
        public int Yield;
        public float Groundwater;
        public float HeightRange;
        public float2 Min, Max;
    }

    /// <summary>A connected region of the planned street grid (highways carry no water/sewage pipes and cut the
    /// low-voltage grid): every region needs its own water, sewage and power facilities.</summary>
    public sealed class CityServiceRegion
    {
        public int Index;
        public int Edges;
        public double RoadM;
        public float2 Min, Max;
        public float WaterDemand, PowerDemand;
        public int Water, Sewage, Power;
        public int WaterCapacity, SewageCapacity, PowerCapacity;
    }

    public sealed class CityUtilities
    {
        public List<CityUtilityBuilding> Buildings = new List<CityUtilityBuilding>();
        /// <summary>Blocks of a demand region where not a single water facility could be sited (no groundwater, no shoreline).</summary>
        public readonly HashSet<int> WaterlessBlocks = new HashSet<int>();
        /// <summary>Connected service regions of the street network (without highways); empty when nothing is planned.</summary>
        public List<CityServiceRegion> Regions = new List<CityServiceRegion>();
        public float WaterDemand, SewageDemand, PowerDemand;
        public float WaterCapacity, SewageCapacity, PowerCapacity;
        public int WaterNeed, SewageNeed, PowerNeed;
        public int WaterMissing, SewageMissing, PowerMissing;
        public string Note = "";
    }

    public static class Utilities
    {
        public const int LotCell = 4;
        private const int MaxPerKind = 256;
        private const float FrontDry = 0.18f;    // game: a water sample 0.2 m+ deep makes the front "in water"

        /// <summary>Residents / jobs one planned zone cell stands for (rough planning units; calibrated with the game).</summary>
        public static (float residents, float jobs) PerCell(string element, string zoneId) => CityZones.PerCell(element, zoneId);

        public static void Apply(CityLayout layout)
        {
            var u = new CityUtilities();
            layout.Utilities = u;
            var stats = layout.Stats;
            var blocks = layout.Blocks;
            if (layout == null || blocks.Count == 0 || layout.GridN <= 0 || layout.LandUse == null) return;
            var settings = layout.Settings;
            var site = layout.Site;

            // 0. service regions: connected components of the kept street grid without highways (highways carry no
            //    water/sewage pipes and corridor cuts stop locals/collectors short of them). Every region needs its
            //    own water supply, sewage outlets and power plant.
            int maxNode = 0;
            foreach (var e in layout.Roads)
            {
                if (e.Class == CityRoadClass.Highway) continue;
                if (e.StartNode >= 0) maxNode = math.max(maxNode, e.StartNode + 1);
                if (e.EndNode >= 0) maxNode = math.max(maxNode, e.EndNode + 1);
            }
            var uf = new int[math.max(1, maxNode)];
            for (int k = 0; k < uf.Length; k++) uf[k] = k;
            int Find(int x)
            {
                while (uf[x] != x) { uf[x] = uf[uf[x]]; x = uf[x]; }
                return x;
            }
            foreach (var e in layout.Roads)
            {
                if (e.Class == CityRoadClass.Highway) continue;
                if (e.StartNode >= 0 && e.EndNode >= 0)
                {
                    int a = Find(e.StartNode), b = Find(e.EndNode);
                    if (a != b) uf[b] = a;
                }
            }
            var compOfEdge = new int[layout.Roads.Count];
            var rootToComp = new Dictionary<int, int>();
            int compCount = 0;
            for (int k = 0; k < layout.Roads.Count; k++)
            {
                var e = layout.Roads[k];
                compOfEdge[k] = -1;
                if (e.Class == CityRoadClass.Highway) continue;
                int key = e.StartNode >= 0 ? Find(e.StartNode) : e.EndNode >= 0 ? Find(e.EndNode) : -1 - k;
                if (!rootToComp.TryGetValue(key, out int ci)) { ci = compCount++; rootToComp[key] = ci; }
                compOfEdge[k] = ci;
            }
            var regions = new List<CityServiceRegion>(compCount);
            for (int k = 0; k < compCount; k++)
                regions.Add(new CityServiceRegion { Index = k, Min = new float2(float.MaxValue), Max = new float2(float.MinValue) });
            var cWater = new float[compCount];
            var cPower = new float[compCount];
            foreach (var q in layout.LandUse.Quads)
            {
                if (q.Cells <= 0) continue;
                int ci = q.Edge >= 0 && q.Edge < compOfEdge.Length ? compOfEdge[q.Edge] : -1;
                if (ci < 0) continue;
                var (qr, qj) = CityZones.PerCell(q.Element, q.ZoneId);
                cWater[ci] += q.Cells * (qr * settings.UtilityWaterPerResident + qj * settings.UtilityWaterPerJob);
                cPower[ci] += q.Cells * (qr * settings.UtilityPowerPerResident + qj * settings.UtilityPowerPerJob);
            }

            // 1. demand from the planned land use (sum of the per-region totals)
            float totWater = 0f, totPower = 0f;
            for (int k = 0; k < compCount; k++) { totWater += cWater[k]; totPower += cPower[k]; }
            u.WaterDemand = totWater;
            u.SewageDemand = u.WaterDemand;
            u.PowerDemand = totPower;
            stats.UtilityWaterDemand = (int)Math.Ceiling(u.WaterDemand);
            stats.UtilityPowerDemand = (int)Math.Ceiling(u.PowerDemand);

            int n = layout.GridN, n1 = n + 1;
            float2 gMin = layout.GridMin, S2 = layout.GridStep;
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
                int ci = compOfEdge[k];
                if (ci >= 0)
                {
                    var reg = regions[ci];
                    reg.Edges++;
                    reg.RoadM += e.LengthM;
                    reg.Min = math.min(reg.Min, math.min(e.A.xz, e.D.xz));
                    reg.Max = math.max(reg.Max, math.max(e.A.xz, e.D.xz));
                }
                if (e.Chunk < 0) continue;
                if (e.GridKind == 0 && e.GridI >= 0 && e.GridI < n1 && e.GridJ >= 0 && e.GridJ < n && vChunk[e.GridI * n + e.GridJ] < 0) { vChunk[e.GridI * n + e.GridJ] = e.Chunk; vEdge[e.GridI * n + e.GridJ] = k; }
                else if (e.GridKind == 1 && e.GridJ >= 0 && e.GridJ < n1 && e.GridI >= 0 && e.GridI < n && hChunk[e.GridJ * n + e.GridI] < 0) { hChunk[e.GridJ * n + e.GridI] = e.Chunk; hEdge[e.GridJ * n + e.GridI] = k; }
            }

            var roadBlocked = CityObstacles.BlockedBlocksByNonGridRoads(layout);
            var blockRoads = CityObstacles.RoadsNearBlocks(layout);
            var nonGridRoads = new List<CityRoadEdge>();
            foreach (var e in layout.Roads) if (e.GridKind < 0) nonGridRoads.Add(e);
            var campusBlocks = layout.CampusBlocks ?? new HashSet<int>();
            var reserved = new List<CityBlock>();
            foreach (var b in blocks)
                if (layout.LandUse.IsReserved(b.Index) && !campusBlocks.Contains(b.Index)
                    && (b.Index >= roadBlocked.Length || !roadBlocked[b.Index])) reserved.Add(b);

            var design = settings.Design ?? new CityDesign();
            var surfaceSpec = settings.ActiveWaterSurface(design);
            var sewageSpec = settings.ActiveSewage(design);
            int maxWaterCap = math.max(settings.UtilityWater.Capacity, math.max(settings.UtilityWaterSurface.Capacity, surfaceSpec.Capacity));
            int maxSewCap = math.max(settings.UtilitySewage.Capacity, sewageSpec.Capacity);

            // Residential reference point per street region: power plants (coal) and other polluting utilities
            // prefer reserved blocks far from where people live.
            var resSum = new float2[compCount];
            var resCount = new int[compCount];
            if (layout.LandUse?.BlockFamily != null)
            {
                foreach (var b in blocks)
                {
                    var fam = b.Index >= 0 && b.Index < layout.LandUse.BlockFamily.Length ? layout.LandUse.BlockFamily[b.Index] : CityBlockFamily.None;
                    if (fam != CityBlockFamily.ResidentialLow && fam != CityBlockFamily.ResidentialMedium && fam != CityBlockFamily.ResidentialHigh) continue;
                    int cL = b.Col < n ? vEdge[b.Col * n + b.Row] : -1;
                    int cR = vEdge[(b.Col + 1) * n + b.Row];
                    int cB = hEdge[b.Row * n + b.Col];
                    int cT = hEdge[(b.Row + 1) * n + b.Col];
                    int ci = -1;
                    foreach (int se in new[] { cL, cR, cB, cT }) if (se >= 0 && compOfEdge[se] >= 0) { ci = compOfEdge[se]; break; }
                    if (ci < 0) continue;
                    resSum[ci] += b.Center;
                    resCount[ci]++;
                }
            }

            float gwMin = settings.UtilityGroundwaterMin;
            float gwFull = math.max(1f, settings.UtilityGroundwaterFull);
            float margin = settings.UtilityMargin;
            float minShore = math.max(0.2f, settings.UtilityShoreDepthMin);
            var placed = new List<CityUtilityBuilding>();

            bool Overlaps(float rx0, float rz0, float rx1, float rz1, float gap)
            {
                foreach (var pl in placed)
                    if (rx0 < pl.Max.x + gap && rx1 > pl.Min.x - gap && rz0 < pl.Max.y + gap && rz1 > pl.Min.y - gap) return true;
                return false;
            }

            // A surface pump's capacity follows the water depth at its intake sub-objects
            // (WaterPumpingStationAISystem: sum of clamp(depth / effective depth) * capacity, capped).
            int ShoreYield(CityUtilitySpec spec, float px, float pz, float yaw, float backDepth)
            {
                float full = settings.UtilitySurfaceDepthFull;
                float sum = 0f;
                if (spec.WaterSourceOffsets != null && spec.WaterSourceOffsets.Length > 0)
                {
                    float cy = math.cos(yaw), sy = math.sin(yaw);
                    for (int i = 0; i < spec.WaterSourceOffsets.Length; i++)
                    {
                        var o = spec.WaterSourceOffsets[i];
                        float wx = px + o.x * cy + o.y * sy;
                        float wz = pz - o.x * sy + o.y * cy;
                        sum += math.clamp(site.WaterAt(new float2(wx, wz)) / full, 0f, 1f);
                    }
                }
                else sum = math.clamp(backDepth / full, 0f, 1f);
                return (int)math.clamp((int)Math.Round(spec.Capacity * math.clamp(sum, 0f, 1f)), 1, spec.Capacity);
            }

            // 2a. a lot on a reserved block along a kept road of service region `comp` (groundwater pump / power plant).
            //     water: deepest groundwater; otherwise flattest ground. Ties keep the first candidate.
            CityUtilityBuilding TryPlaceBlock(CityUtilitySpec spec, bool preferGroundwater, int comp, List<CityBlock> pool = null,
                bool avoidResidential = false, float2 awayFrom = default)
            {
                if (spec == null || spec.Capacity <= 0) return null;
                var search = pool ?? reserved;
                if (search.Count == 0) return null;
                float W = spec.LotX * LotCell, D = spec.LotY * LotCell;
                float flatLimit = math.max(0.8f, settings.UtilityMaxGrade * 1.6f * math.max(W, D));
                CityUtilityBuilding best = null;
                float bestScore = float.MaxValue;
                bool done = false;
                foreach (var b in search)
                {
                    if (done) break;
                    // A block crossed by a non-grid road is not skipped as a whole: the exact lot-vs-road test
                    // below places the building on one of its free frontages when there is room.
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

                    for (int side = 0; side < 4 && !done; side++)
                    {
                        int chunk = side == 0 ? cB : side == 1 ? cT : side == 2 ? cL : cR;
                        if (chunk < 0) continue;
                        int sideEdge = side == 0 ? hEdge[b.Row * n + b.Col] : side == 1 ? hEdge[(b.Row + 1) * n + b.Col] : side == 2 ? vEdge[b.Col * n + b.Row] : vEdge[(b.Col + 1) * n + b.Row];
                        if (sideEdge < 0 || compOfEdge[sideEdge] != comp) continue;
                        bool alongX = side == 0 || side == 1;
                        float lo = alongX ? ix0 + margin : iz0 + margin;
                        float hi = alongX ? ix1 - margin : iz1 - margin;
                        float room = alongX ? iz1 - iz0 : ix1 - ix0;
                        if (hi - lo < W || room < D + 2f * margin) continue;
                        float mid = (lo + hi) * 0.5f;
                        int steps = (int)math.floor((hi - lo - W) * 0.5f / LotCell);
                        for (int k = 0; k <= steps && !done; k++)
                        {
                            float off = k == 0 ? 0f : ((k & 1) == 1 ? 1f : -1f) * (((k + 1) / 2) * LotCell);
                            float at = mid + off;
                            float rx0, rx1, rz0, rz1, px, pz, yaw;
                            if (side == 0)
                            {
                                rx0 = at - W * 0.5f; rx1 = at + W * 0.5f; rz0 = iz0 + margin; rz1 = rz0 + D;
                                px = at; pz = rz1; yaw = math.PI;
                            }
                            else if (side == 1)
                            {
                                rx0 = at - W * 0.5f; rx1 = at + W * 0.5f; rz1 = iz1 - margin; rz0 = rz1 - D;
                                px = at; pz = rz0; yaw = 0f;
                            }
                            else if (side == 2)
                            {
                                rz0 = at - W * 0.5f; rz1 = at + W * 0.5f; rx0 = ix0 + margin; rx1 = rx0 + D;
                                px = rx1; pz = at; yaw = -math.PI * 0.5f;
                            }
                            else
                            {
                                rz0 = at - W * 0.5f; rz1 = at + W * 0.5f; rx1 = ix1 - margin; rx0 = rx1 - D;
                                px = rx0; pz = at; yaw = math.PI * 0.5f;
                            }
                            if (rx0 < ix0 + 0.02f || rx1 > ix1 - 0.02f || rz0 < iz0 + 0.02f || rz1 > iz1 - 0.02f) continue;
                            if (Overlaps(rx0, rz0, rx1, rz1, margin)) continue;
                            if (b.Index >= 0 && b.Index < blockRoads.Length
                                && CityObstacles.OverlapsRoad(blockRoads[b.Index], new float2(rx0, rz0), new float2(rx1, rz1), 0.15f)) continue;
                            // the game samples the groundwater at the building transform (the lot's back edge centre)
                            float gw = spec.Kind == CityUtilityKind.Water && !spec.Shoreline ? site.GroundwaterAt(new float2(px, pz)) : 0f;
                            if (spec.Kind == CityUtilityKind.Water && !spec.Shoreline && gw < gwMin) continue;

                            float hmin = float.MaxValue, hmax = float.MinValue;
                            for (int sz = 0; sz <= 2; sz++)
                                for (int sx = 0; sx <= 2; sx++)
                                {
                                    float h = site.HeightAt(new float2(math.lerp(rx0 + 0.5f, rx1 - 0.5f, sx * 0.5f), math.lerp(rz0 + 0.5f, rz1 - 0.5f, sz * 0.5f)));
                                    hmin = Math.Min(hmin, h);
                                    hmax = Math.Max(hmax, h);
                                }
                            float range = hmax - hmin;
                            if (range > math.max(0.8f, settings.UtilityMaxGrade * 1.6f * math.max(W, D))) continue;
                            float score = preferGroundwater ? (1f - math.clamp(gw / gwFull, 0f, 1f)) * 1000000f + range : range;
                            if (avoidResidential && !preferGroundwater)
                            {
                                float away = math.distance(b.Center, awayFrom);
                                score += math.max(0f, 1f - math.clamp(away / 600f, 0f, 1f)) * flatLimit * 0.9f;
                            }
                            if (best != null && score >= bestScore - 1e-5f) continue;
                            bestScore = score;
                            best = new CityUtilityBuilding
                            {
                                Kind = spec.Kind, Prefab = spec.Prefab,
                                Position = new float3(px, site.HeightAt(new float2(px, pz)), pz), Yaw = yaw,
                                Block = b.Index, Side = side, Chunk = chunk, Capacity = spec.Capacity,
                                Groundwater = gw, HeightRange = range,
                                Min = new float2(rx0, rz0), Max = new float2(rx1, rz1),
                            };
                            if (bestScore <= 1e-3f) done = true;
                        }
                    }
                }
                if (best != null)
                {
                    best.Yield = spec.Kind == CityUtilityKind.Water && !spec.Shoreline
                        ? (int)Math.Round(spec.Capacity * math.clamp(best.Groundwater / gwFull, 0f, 1f))
                        : spec.Capacity;
                    placed.Add(best);
                }
                return best;
            }

            // 2b. a shoreline lot: the water side of a kept grid road of service region `comp` whose other side has no block.
            //     Front edge dry (the road side), back edge in water; the front sits up to
            //     UtilityShoreOffsetMax from the road edge (the game finds the road within 8.4 m).
            CityUtilityBuilding TryPlaceShore(CityUtilitySpec spec, bool isPump, int comp, bool relaxed = false, int roleFilter = 0)
            {
                if (spec == null || spec.Capacity <= 0) return null;
                float W = spec.LotX * LotCell, D = spec.LotY * LotCell;
                float2 innerMin = layout.BuildMin, innerMax = layout.BuildMax;
                // Relaxed pass (surface pumps only, when no strict shoreline fits): match the game's own 0.2 m
                // shoreline rule with a narrower row/shallower wet check and let ShoreYield size the real output.
                float shoreMin = relaxed ? 0.20f : minShore;
                float dryMax = relaxed ? 0.19f : FrontDry;
                int checks = relaxed ? 5 : 9;
                float t0 = relaxed ? 0.10f : 0.05f;
                float tSpan = relaxed ? 0.80f : 0.90f;
                CityUtilityBuilding best = null;
                float bestScore = float.MinValue;
                bool done = false;
                // Keep sewage outlets away from surface water intakes (same pipe network): pick the shoreline
                // spot farthest from any already placed surface pump, stopping early once it is comfortably away.
                var intakes = new List<float2>();
                if (!isPump)
                {
                    foreach (var pl in placed)
                        if (pl.Kind == CityUtilityKind.Water && pl.Shoreline)
                            intakes.Add(new float2((pl.Min.x + pl.Max.x) * 0.5f, (pl.Min.y + pl.Max.y) * 0.5f));
                }
                bool avoidIntake = !isPump && intakes.Count > 0;
                float spacing = settings.SewageWaterSpacing;
                float IntakeDistance(float2 c)
                {
                    if (!avoidIntake) return 0f;
                    float d = float.MaxValue;
                    for (int q = 0; q < intakes.Count; q++) d = math.min(d, math.distance(c, intakes[q]));
                    return d;
                }

                for (int i = 0; i <= n && !done && roleFilter == 0; i++)
                {
                    float hw = settings.WidthOf(settings.LineClass(i)) * 0.5f;
                    float lineX = gMin.x + i * S2.x;
                    for (int j = 0; j < n && !done; j++)
                    {
                        int chunk = vChunk[i * n + j];
                        if (chunk < 0) continue;
                                                int segEdge = vEdge[i * n + j];
                        if (segEdge < 0 || compOfEdge[segEdge] != comp) continue;
                                                float z0 = gMin.y + j * S2.y, z1 = z0 + S2.y;
                        for (int sd = 0; sd < 2 && !done; sd++)
                        {
                            int col = sd == 0 ? i : i - 1;
                            if (col < 0 || col >= n || blockAt[j * n + col] >= 0) continue;
                                                        float lo = z0 + margin, hi = z1 - margin;
                            if (hi - lo < W) continue;
                                                        float mid = (lo + hi) * 0.5f;
                            int steps = (int)math.floor((hi - lo - W) * 0.5f / LotCell);
                            for (int k = 0; k <= steps && !done; k++)
                            {
                                float off = k == 0 ? 0f : ((k & 1) == 1 ? 1f : -1f) * (((k + 1) / 2) * LotCell);
                                float at = mid + off;
                                float az0 = at - W * 0.5f, az1 = at + W * 0.5f;
                                if (az0 < lo - 1e-3f || az1 > hi + 1e-3f) continue;
                                for (int di = 0; di <= 13 && !done; di++)
                                {
                                    float delta = 0.5f + di * 0.5f;
                                    if (delta > settings.UtilityShoreOffsetMax + 1e-3f) continue;
                                    float rx0, rx1, px, pz, frontX;
                                    if (sd == 0)
                                    {
                                        frontX = lineX + hw + delta;
                                        rx0 = frontX; rx1 = frontX + D; px = rx1; pz = at;
                                    }
                                    else
                                    {
                                        frontX = lineX - hw - delta;
                                        rx1 = frontX; rx0 = frontX - D; px = rx0; pz = at;
                                    }
                                    float rz0 = az0, rz1 = az1;
                                    if (rx0 < innerMin.x || rz0 < innerMin.y || rx1 > innerMax.x || rz1 > innerMax.y) continue;
                                    if (Overlaps(rx0, rz0, rx1, rz1, margin)) continue;

                                    bool ok = true;
                                    float backSum = 0f;
                                    for (int s = 0; s < 9 && ok; s++)
                                    {
                                        float t = 0.05f + 0.9f * s / 8f;
                                        float z = math.lerp(az0 + 0.05f, az1 - 0.05f, t);
                                        if (site.WaterAt(new float2(frontX, z)) >= FrontDry) { ok = false; break; }
                                        float d = site.WaterAt(new float2(sd == 0 ? rx1 : rx0, z));
                                        if (d < minShore) { ok = false; break; }
                                        backSum += d;
                                    }
                                    if (!ok) continue;
                                    if (CityObstacles.OverlapsRoad(layout, new float2(rx0, rz0), new float2(rx1, rz1), 0.15f)) continue;
                                    float depth = backSum / 9f;
                                    float yaw = sd == 0 ? -math.PI * 0.5f : math.PI * 0.5f;
                                    int yld = isPump ? ShoreYield(spec, px, pz, yaw, depth) : spec.Capacity;
                                    float score = isPump ? yld : IntakeDistance(new float2((rx0 + rx1) * 0.5f, (rz0 + rz1) * 0.5f));
                                    if (best != null && score <= bestScore + 1e-5f) continue;
                                    bestScore = score;
                                    best = new CityUtilityBuilding
                                    {
                                        Kind = spec.Kind, Prefab = spec.Prefab,
                                        Position = new float3(px, site.HeightAt(new float2(px, pz)), pz),
                                        Yaw = yaw,
                                        Block = -1, Side = sd == 0 ? 3 : 2, Chunk = chunk, Shoreline = true,
                                        Capacity = spec.Capacity, Yield = yld, Groundwater = 0f, HeightRange = 0f,
                                        Min = new float2(rx0, rz0), Max = new float2(rx1, rz1),
                                    };
                                    done = isPump || !avoidIntake || score >= spacing;
                                }
                            }
                        }
                    }
                }

                for (int j = 0; j <= n && !done && roleFilter == 0; j++)
                {
                    float hw = settings.WidthOf(settings.LineClass(j)) * 0.5f;
                    float lineZ = gMin.y + j * S2.y;
                    for (int i = 0; i < n && !done; i++)
                    {
                        int chunk = hChunk[j * n + i];
                        if (chunk < 0) continue;
                        int segEdge = hEdge[j * n + i];
                        if (segEdge < 0 || compOfEdge[segEdge] != comp) continue;
                        float x0 = gMin.x + i * S2.x, x1 = x0 + S2.x;
                        for (int sd = 0; sd < 2 && !done; sd++)
                        {
                            int row = sd == 0 ? j : j - 1;
                            if (row < 0 || row >= n || blockAt[row * n + i] >= 0) continue;
                            float lo = x0 + margin, hi = x1 - margin;
                            if (hi - lo < W) continue;
                            float mid = (lo + hi) * 0.5f;
                            int steps = (int)math.floor((hi - lo - W) * 0.5f / LotCell);
                            for (int k = 0; k <= steps && !done; k++)
                            {
                                float off = k == 0 ? 0f : ((k & 1) == 1 ? 1f : -1f) * (((k + 1) / 2) * LotCell);
                                float at = mid + off;
                                float ax0 = at - W * 0.5f, ax1 = at + W * 0.5f;
                                if (ax0 < lo - 1e-3f || ax1 > hi + 1e-3f) continue;
                                for (int di = 0; di <= 13 && !done; di++)
                                {
                                    float delta = 0.5f + di * 0.5f;
                                    if (delta > settings.UtilityShoreOffsetMax + 1e-3f) continue;
                                    float rz0, rz1, px, pz, frontZ;
                                    if (sd == 0)
                                    {
                                        frontZ = lineZ + hw + delta;
                                        rz0 = frontZ; rz1 = frontZ + D; px = at; pz = rz1;
                                    }
                                    else
                                    {
                                        frontZ = lineZ - hw - delta;
                                        rz1 = frontZ; rz0 = frontZ - D; px = at; pz = rz0;
                                    }
                                    float rx0 = ax0, rx1 = ax1;
                                    if (rx0 < innerMin.x || rz0 < innerMin.y || rx1 > innerMax.x || rz1 > innerMax.y) continue;
                                    if (Overlaps(rx0, rz0, rx1, rz1, margin)) continue;

                                    bool ok = true;
                                    float backSum = 0f;
                                    for (int s = 0; s < checks && ok; s++)
                                    {
                                                                                float t = t0 + tSpan * s / (checks - 1);
                                        float x = math.lerp(ax0 + 0.05f, ax1 - 0.05f, t);
                                        if (site.WaterAt(new float2(x, frontZ)) >= dryMax) { ok = false; break; }
                                        float d = site.WaterAt(new float2(x, sd == 0 ? rz1 : rz0));
                                        if (isPump)
                                        {
                                            if (relaxed ? (s == checks / 2 && d < 0.12f) : d < shoreMin) { ok = false; break; }
                                        }
                                        else if (d < 0.05f) { ok = false; break; }
                                        backSum += d;
                                    }
                                    if (!ok || (isPump && relaxed && backSum / checks < 0.08f)) continue;
                                    if (CityObstacles.OverlapsRoad(layout, new float2(rx0, rz0), new float2(rx1, rz1), 0.15f)) { continue; }
                                    float depth = backSum / checks;
                                    float yaw = sd == 0 ? math.PI : 0f;
                                    int yld = isPump ? ShoreYield(spec, px, pz, yaw, depth) : spec.Capacity;
                                    float score = isPump ? yld : IntakeDistance(new float2((rx0 + rx1) * 0.5f, (rz0 + rz1) * 0.5f));
                                    if (best != null && score <= bestScore + 1e-5f) continue;
                                    bestScore = score;
                                    best = new CityUtilityBuilding
                                    {
                                        Kind = spec.Kind, Prefab = spec.Prefab,
                                        Position = new float3(px, site.HeightAt(new float2(px, pz)), pz),
                                        Yaw = yaw,
                                        Block = -1, Side = sd == 0 ? 1 : 0, Chunk = chunk, Shoreline = true,
                                        Capacity = spec.Capacity, Yield = yld, Groundwater = 0f, HeightRange = 0f,
                                        Min = new float2(rx0, rz0), Max = new float2(rx1, rz1),
                                    };
                                    done = isPump || !avoidIntake || score >= spacing;
                                }
                            }
                        }
                    }
                }

                // (V7) free roads of this region (shoreline access roads and connectors): scan their sides as well,
                // so a region without a grid road at the water still gets a surface pump / sewage outlet
                foreach (var e in layout.Roads)
                {
                    if (done) break;
                    if (e.Class == CityRoadClass.Highway || e.GridKind >= 0) continue;
                    if (roleFilter != 0 && e.ShoreRole != roleFilter) continue;
                                    if (e.Index < 0 || e.Index >= compOfEdge.Length || compOfEdge[e.Index] != comp) continue;
                                        float2 dir = new float2(e.D.x - e.A.x, e.D.z - e.A.z);
                    float len = math.length(dir);
                    if (len < 8f) continue;
                    float2 tan = dir / len;
                    float2 nrm = new float2(tan.y, -tan.x);
                    float hw = settings.WidthOf(e.Class) * 0.5f;
                    float lo = margin + W * 0.5f;
                    float hi = len - margin - W * 0.5f;
                    if (hi <= lo) continue;
                                        for (int side = 0; side < 2 && !done; side++)
                    {
                        float sgn = side == 0 ? 1f : -1f;
                        float2 outward = nrm * sgn;
                        float yaw = math.atan2(-outward.x, -outward.y);
                        for (float at = hi; at >= lo - 1e-3f && !done; at -= LotCell)
                        {
                            float2 rp = new float2(e.A.x, e.A.z) + tan * at;
                            for (int di = 0; di <= 13 && !done; di++)
                            {
                                float delta = 0.5f + di * 0.5f;
                                if (delta > settings.UtilityShoreOffsetMax + 1e-3f) continue;
                                float2 front = rp + outward * (hw + delta);
                                bool ok = true;
                                float backSum = 0f;
                                for (int s = 0; s < checks && ok; s++)
                                {
                                                                        float t = t0 + tSpan * s / (checks - 1);
                                    float off = math.lerp(-(W * 0.5f - 0.05f), W * 0.5f - 0.05f, t);
                                    float2 fp = front + tan * off;
                                    if (site.WaterAt(fp) >= dryMax) { ok = false; break; }
                                    float d2 = site.WaterAt(fp + outward * D);
                                    // surface pumps need real depth; a sewage outlet only has to sit at the water's
                                    // edge (its pipe is its marker subnet) — shallow lakes are fine
                                    if (isPump)
                                    {
                                        if (relaxed ? (s == checks / 2 && d2 < 0.12f) : d2 < shoreMin) { ok = false; break; }
                                    }
                                    else if (d2 < 0.05f) { ok = false; break; }
                                    backSum += d2;
                                }
                                if (!ok || (isPump && relaxed && backSum / checks < 0.08f)) continue;
                                float2 back = front + outward * D;
                                float2 ctr = (front + back) * 0.5f;
                                float hx = math.abs(tan.x) * W * 0.5f + math.abs(outward.x) * D * 0.5f;
                                float hz = math.abs(tan.y) * W * 0.5f + math.abs(outward.y) * D * 0.5f;
                                float rx0 = ctr.x - hx, rx1 = ctr.x + hx, rz0 = ctr.y - hz, rz1 = ctr.y + hz;
                                if (rx0 < innerMin.x || rz0 < innerMin.y || rx1 > innerMax.x || rz1 > innerMax.y) continue;
                                if (Overlaps(rx0, rz0, rx1, rz1, margin)) { continue; }
                                if (CityObstacles.OverlapsRoad(layout, new float2(rx0, rz0), new float2(rx1, rz1), 0.15f)) { continue; }
                                float depth = backSum / checks;
                                int yld = isPump ? ShoreYield(spec, back.x, back.y, yaw, depth) : spec.Capacity;
                                float score = isPump ? yld : IntakeDistance(ctr);
                                if (best != null && score <= bestScore + 1e-5f) continue;
                                bestScore = score;
                                best = new CityUtilityBuilding
                                {
                                    Kind = spec.Kind, Prefab = spec.Prefab,
                                    Position = new float3(back.x, site.HeightAt(back), back.y), Yaw = yaw,
                                    Block = -1, Side = side == 0 ? 3 : 2, Chunk = e.Chunk, Shoreline = true,
                                    Capacity = spec.Capacity, Yield = yld, Groundwater = 0f, HeightRange = 0f,
                                    Min = new float2(rx0, rz0), Max = new float2(rx1, rz1),
                                };
                                done = isPump || !avoidIntake || score >= spacing;
                            }
                        }
                    }
                }

                if (best != null) placed.Add(best);
                return best;
            }

            // 3. facilities per service region: power plants first (biggest lots), then water (groundwater or shore),
            //    then sewage (shore). Each region is its own pipe / low-voltage network in the game, so a region's
            //    facilities must sit on its own roads; a region without a shoreline cannot host a sewage outlet.
            //    Design levels reserve extra capacity: level 2 = 25 %, level 3 = 50 % headroom over demand.
            float waterMargin = CityDesign.UtilityMargin(design.Water);
            float powerMargin = CityDesign.UtilityMargin(design.Power);
            float totalPowerCap = 0f, totalWaterCap = 0f, totalSewCap = 0f;
            int powerMissing = 0, waterMissing = 0, sewageMissing = 0;
            int powerNeedAll = 0, waterNeedAll = 0, sewageNeedAll = 0;
            for (int comp = 0; comp < compCount; comp++)
            {
                var reg = regions[comp];
                float wRaw = cWater[comp], pRaw = cPower[comp];
                float wDem = wRaw * waterMargin, pDem = pRaw * powerMargin;
                reg.WaterDemand = wRaw;
                reg.PowerDemand = pRaw;
                if (wRaw <= 0f && pRaw <= 0f) continue;
                int pNeed = settings.UtilityPower.Capacity > 0 ? math.max(1, (int)Math.Ceiling(pDem / settings.UtilityPower.Capacity)) : 0;
                int wNeed = maxWaterCap > 0 ? math.max(1, (int)Math.Ceiling(wDem / maxWaterCap)) : 0;
                int sNeed = maxSewCap > 0 ? math.max(1, (int)Math.Ceiling(wDem / maxSewCap)) : 0;
                powerNeedAll += pNeed; waterNeedAll += wNeed; sewageNeedAll += sNeed;
                // (V11) dedicated 4-lane shore roads of this region: one upstream (intake) and one downstream (sewage)
                int upEdges = 0, downEdges = 0;
                foreach (var re in layout.Roads)
                {
                    if (re.GridKind >= 0 || re.Index < 0 || re.Index >= compOfEdge.Length || compOfEdge[re.Index] != comp) continue;
                    if (re.ShoreRole == 1) upEdges++;
                    else if (re.ShoreRole == 2) downEdges++;
                }
                int upWant = (upEdges + 1) / 2;     // access edge + shore leg edge = one 4-lane shore road
                int downWant = (downEdges + 1) / 2;
                bool avoidRes = resCount[comp] > 0;
                float2 away = avoidRes ? resSum[comp] / resCount[comp] : default;
                {
                    float cap = 0f; int count = 0;
                    while (count < MaxPerKind && (count < pNeed || cap + 1e-3f < pDem))
                    {
                        var b = TryPlaceBlock(settings.UtilityPower, false, comp, null, avoidRes, away);
                        // V7 fallback: a demand region without a usable reserved block still gets a plant on any
                        // free block along its roads (occupies part of one block, better than a district without power).
                        if (b == null) b = TryPlaceBlock(settings.UtilityPower, false, comp, layout.Blocks, avoidRes, away);
                        if (b == null) break;
                        cap += b.Yield;
                        count++;
                    }
                    reg.Power = count; reg.PowerCapacity = (int)Math.Round(cap);
                    totalPowerCap += cap;
                    powerMissing += cap + 1e-3f < pDem || count < pNeed ? math.max(1, pNeed - count) : 0;
                }
                {
                    float cap = 0f; int count = 0;
                    // (V11) build as many surface intakes as the upstream 4-lane shore roads can take (at least one
                    // per upstream road), on top of covering the region demand; groundwater is the fallback.
                    while (count < MaxPerKind && (count < wNeed || cap + 1e-3f < wDem || count < upWant))
                    {
                        bool premiumSurface = !ReferenceEquals(surfaceSpec, settings.UtilityWaterSurface);
                        CityUtilityBuilding b = null;
                        // upstream river intake road first (4-lane shore road built by CityLayout step 4d)
                        b = TryPlaceShore(surfaceSpec, true, comp, false, 1);
                        if (b == null) b = TryPlaceShore(surfaceSpec, true, comp, true, 1);
                        if (b == null && premiumSurface)
                        {
                            b = TryPlaceShore(surfaceSpec, true, comp);
                            if (b == null) b = TryPlaceShore(surfaceSpec, true, comp, true);
                        }
                        if (b == null) b = TryPlaceBlock(settings.UtilityWater, true, comp);      // groundwater pump on a reserved block
                        // V7: before falling back to a shoreline-outfall road (whose pipe connection is less certain),
                        // a groundwater pump on any free block of the region is preferred (normal grid road).
                        if (b == null) b = TryPlaceBlock(settings.UtilityWater, true, comp, layout.Blocks);
                        if (b == null && !premiumSurface) b = TryPlaceShore(surfaceSpec, true, comp);   // surface pump at a shoreline
                        if (b == null && premiumSurface) b = TryPlaceShore(settings.UtilityWaterSurface, true, comp);
                        if (b == null && !premiumSurface) b = TryPlaceShore(surfaceSpec, true, comp, true);
                        if (b == null && premiumSurface) b = TryPlaceShore(settings.UtilityWaterSurface, true, comp, true);
                        if (b == null) break;
                        cap += b.Yield;
                        count++;
                    }
                    reg.Water = count; reg.WaterCapacity = (int)Math.Round(cap);
                    totalWaterCap += cap;
                    waterMissing += cap + 1e-3f < wDem || count < wNeed ? math.max(1, wNeed - count) : 0;
                    if (count == 0 && wNeed > 0)
                    {
                        for (int k = 0; k < blocks.Count; k++)
                        {
                            var b = blocks[k];
                            int cL = b.Col < n ? vEdge[b.Col * n + b.Row] : -1;
                            int cR = vEdge[(b.Col + 1) * n + b.Row];
                            int cB = hEdge[b.Row * n + b.Col];
                            int cT = hEdge[(b.Row + 1) * n + b.Col];
                            if ((cL >= 0 && compOfEdge[cL] == comp) || (cR >= 0 && compOfEdge[cR] == comp)
                                || (cB >= 0 && compOfEdge[cB] == comp) || (cT >= 0 && compOfEdge[cT] == comp))
                                u.WaterlessBlocks.Add(k);
                        }
                    }
                }
                {
                    float cap = 0f; int count = 0;
                    // (V11) downstream sewage road first, and as many outlets as the downstream 4-lane shore roads
                    // can take (at least one per road), on top of covering the region demand.
                    while (count < MaxPerKind && (count < sNeed || cap + 1e-3f < wDem || count < downWant))
                    {
                        bool premiumSewage = !ReferenceEquals(sewageSpec, settings.UtilitySewage);
                        CityUtilityBuilding b = null;
                        if (sewageSpec.Shoreline) b = TryPlaceShore(sewageSpec, false, comp, false, 2);
                        if (b == null && premiumSewage && settings.UtilitySewage.Shoreline)
                            b = TryPlaceShore(settings.UtilitySewage, false, comp, false, 2);
                        if (b == null)
                            b = sewageSpec.Shoreline
                                ? TryPlaceShore(sewageSpec, false, comp)
                                : TryPlaceBlock(sewageSpec, false, comp);
                        if (b == null && premiumSewage)
                            b = settings.UtilitySewage.Shoreline
                                ? TryPlaceShore(settings.UtilitySewage, false, comp)
                                : TryPlaceBlock(settings.UtilitySewage, false, comp);
                        // Sewage capacity works anywhere on the road pipe network; if a district has no usable
                        // shoreline spot (landlocked / steep bank), place the outlet on a reserved block (then
                        // any free block of the district) so every district can drain.
                        if (b == null) b = TryPlaceBlock(sewageSpec, false, comp);
                        if (b == null && premiumSewage) b = TryPlaceBlock(settings.UtilitySewage, false, comp);
                        if (b == null) b = TryPlaceBlock(sewageSpec, false, comp, layout.Blocks);
                        if (b == null && premiumSewage) b = TryPlaceBlock(settings.UtilitySewage, false, comp, layout.Blocks);
                        if (b == null) break;
                        cap += b.Yield;
                        count++;
                    }
                    reg.Sewage = count; reg.SewageCapacity = (int)Math.Round(cap);
                    totalSewCap += cap;
                    sewageMissing += cap + 1e-3f < wDem || count < sNeed ? math.max(1, sNeed - count) : 0;
                }
            }
            u.PowerCapacity = totalPowerCap;
            u.WaterCapacity = totalWaterCap;
            u.SewageCapacity = totalSewCap;
            u.PowerMissing = powerMissing;
            u.WaterMissing = waterMissing;
            u.SewageMissing = sewageMissing;
            u.PowerNeed = powerNeedAll;
            u.WaterNeed = waterNeedAll;
            u.SewageNeed = sewageNeedAll;
            u.Regions = regions;

            for (int i = 0; i < placed.Count; i++) placed[i].Index = i;
            placed.Sort((a, b) =>
            {
                int c = a.Block.CompareTo(b.Block);
                if (c != 0) return c;
                c = a.Chunk.CompareTo(b.Chunk);
                return c != 0 ? c : a.Index.CompareTo(b.Index);
            });
            for (int i = 0; i < placed.Count; i++) placed[i].Index = i;
            u.Buildings = placed;

            stats.UtilityWater = placed.FindAll(p => p.Kind == CityUtilityKind.Water).Count;
            stats.UtilitySewage = placed.FindAll(p => p.Kind == CityUtilityKind.Sewage).Count;
            stats.UtilityPower = placed.FindAll(p => p.Kind == CityUtilityKind.Power).Count;
            stats.UtilityWaterCapacity = (int)Math.Round(u.WaterCapacity);
            stats.UtilitySewageCapacity = (int)Math.Round(u.SewageCapacity);
            stats.UtilityPowerCapacity = (int)Math.Round(u.PowerCapacity);
            stats.UtilityUnmet = u.WaterMissing + u.SewageMissing + u.PowerMissing;
            int demandRegions = 0, dryRegions = 0;
            foreach (var reg in regions)
                if (reg.WaterDemand > 0f || reg.PowerDemand > 0f)
                {
                    demandRegions++;
                    if (reg.Water == 0) dryRegions++;
                }
            stats.UtilityRegions = demandRegions;
            u.Note = $"water {stats.UtilityWater}/{u.WaterNeed} ({stats.UtilityWaterCapacity}/{stats.UtilityWaterDemand}), "
                + $"sewage {stats.UtilitySewage}/{u.SewageNeed} ({stats.UtilitySewageCapacity}/{stats.UtilityWaterDemand}), "
                + $"power {stats.UtilityPower}/{u.PowerNeed} ({stats.UtilityPowerCapacity}/{stats.UtilityPowerDemand}), "
                + $"{stats.UtilityRegions} service region(s) of {regions.Count} (dry {dryRegions}), {reserved.Count} reserved blocks";
            stats.UtilityNote = u.Note;
        }
    }
}
