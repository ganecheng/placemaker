// Placemaker — land use and zoning strips for the whole-city design (GPL-3.0).
//
// Pure: every block is reserved for city services/utilities or assigned one land-use element so
// the planned mix matches the CityDesign weights (offices/commercial/high-rise prefer the core and
// arterial frontage, industry prefers the outer ring near the highway, farms/forestry/mining/oil
// prefer the edges, low-density housing spreads over the rest). Each kept grid road side facing a
// block becomes one marquee zoning strip of up to 6 rows (48 m) of 8 m zone cells.
// First strip to claim an 8 m cell owns it (the game's marquee rule).

using System;
using System.Collections.Generic;
using Placemaker.Core.Geometry;
using Unity.Mathematics;

namespace Placemaker.Core.City
{
    public enum CityBlockFamily
    {
        None = 0,
        ResidentialLow = 1,
        ResidentialMedium = 2,
        ResidentialHigh = 3,
        Commercial = 4,
        Office = 5,
        Industrial = 6,
        Agriculture = 7,
        Forestry = 8,
        Ore = 9,
        Oil = 10,
        Reserved = 11,
    }

    /// <summary>One zoning strip (axis-aligned marquee rectangle) belonging to a chunk.</summary>
    public sealed class CityZoneQuad
    {
        public int Chunk;
        public int Block;
        public int Row, Col;
        /// <summary>0 = +x side of a vertical road, 1 = -x, 2 = +z side of a horizontal road, 3 = -z.</summary>
        public int Side;
        /// <summary>Zone-cell rows (8 m each) from the road edge, inclusive.</summary>
        public int DepthFrom, DepthTo;
        public CityRoadClass Road;
        /// <summary>Kept grid road edge index (CityLayout.Roads) this strip faces: its utility service region.</summary>
        public int Edge = -1;
        /// <summary>Land-use element id (CityElementIds) this strip zones.</summary>
        public string Element = "";
        /// <summary>Vanilla zone prefab id planned for this strip.</summary>
        public string ZoneId = "";
        public float3 A, B, C, D;
        public float2 Min, Max;
        /// <summary>Planned 8 m cells inside the strip that no earlier strip claimed.</summary>
        public int Cells;
    }

    public sealed class CityLandUse
    {
        public float2 Core;
        public float MaxDist = 1f;
        public string[] BlockElement = Array.Empty<string>();
        public CityBlockFamily[] BlockFamily = Array.Empty<CityBlockFamily>();
        public bool[] Reserved = Array.Empty<bool>();
        public List<CityZoneQuad> Quads = new List<CityZoneQuad>();
        public int ReservedBlocks;
        /// <summary>Blocks left unzoned (no water source, no facility frontage, or explicitly skipped).</summary>
        public int UndevelopedBlocks;

        public bool IsReserved(int block) => block >= 0 && block < Reserved.Length && Reserved[block];
    }

    public static class LandUse
    {
        public const int ZoneCell = 8;
        public const int MaxRows = 6;

        // Allocation order: the more specific / central uses pick first, low-density housing fills the rest.
        private static readonly string[] Order =
        {
            CityElementIds.Office, CityElementIds.Commercial, CityElementIds.ResidentialHigh,
            CityElementIds.Industrial, CityElementIds.ResidentialMedium,
            CityElementIds.Agriculture, CityElementIds.Forestry, CityElementIds.Ore, CityElementIds.Oil,
            CityElementIds.ResidentialLow,
        };

        public static CityBlockFamily FamilyOfElement(string element)
        {
            switch (element)
            {
                case CityElementIds.ResidentialLow: return CityBlockFamily.ResidentialLow;
                case CityElementIds.ResidentialMedium: return CityBlockFamily.ResidentialMedium;
                case CityElementIds.ResidentialHigh: return CityBlockFamily.ResidentialHigh;
                case CityElementIds.Commercial: return CityBlockFamily.Commercial;
                case CityElementIds.Office: return CityBlockFamily.Office;
                case CityElementIds.Industrial: return CityBlockFamily.Industrial;
                case CityElementIds.Agriculture: return CityBlockFamily.Agriculture;
                case CityElementIds.Forestry: return CityBlockFamily.Forestry;
                case CityElementIds.Ore: return CityBlockFamily.Ore;
                case CityElementIds.Oil: return CityBlockFamily.Oil;
                default: return CityBlockFamily.None;
            }
        }

        public static string FamilyId(CityBlockFamily f)
        {
            switch (f)
            {
                case CityBlockFamily.ResidentialLow: return CityElementIds.ResidentialLow;
                case CityBlockFamily.ResidentialMedium: return CityElementIds.ResidentialMedium;
                case CityBlockFamily.ResidentialHigh: return CityElementIds.ResidentialHigh;
                case CityBlockFamily.Commercial: return CityElementIds.Commercial;
                case CityBlockFamily.Office: return CityElementIds.Office;
                case CityBlockFamily.Industrial: return CityElementIds.Industrial;
                case CityBlockFamily.Agriculture: return CityElementIds.Agriculture;
                case CityBlockFamily.Forestry: return CityElementIds.Forestry;
                case CityBlockFamily.Ore: return CityElementIds.Ore;
                case CityBlockFamily.Oil: return CityElementIds.Oil;
                case CityBlockFamily.Reserved: return "reserved";
                default: return "none";
            }
        }

        public static string ZoneIdFor(string element, bool coreLike, CityRoadClass front)
        {
            switch (element)
            {
                case CityElementIds.ResidentialLow: return CityZones.ResidentialLow;
                case CityElementIds.ResidentialMedium: return CityZones.ResidentialMedium;
                case CityElementIds.ResidentialHigh: return CityZones.ResidentialHigh;
                case CityElementIds.Commercial: return coreLike || front == CityRoadClass.Arterial ? CityZones.CommercialHigh : CityZones.CommercialLow;
                case CityElementIds.Office: return coreLike || front == CityRoadClass.Arterial ? CityZones.OfficeHigh : CityZones.OfficeLow;
                case CityElementIds.Industrial: return CityZones.Industrial;
                case CityElementIds.Agriculture: return CityZones.Agriculture;
                case CityElementIds.Forestry: return CityZones.Forestry;
                case CityElementIds.Ore: return CityZones.Ore;
                case CityElementIds.Oil: return CityZones.Oil;
                default: return CityZones.ResidentialLow;
            }
        }

        private static int Hash(int row, int col, uint seed, int salt)
        {
            unchecked
            {
                uint h = (uint)(row * 374761393 + col * 668265263) ^ (uint)salt * 2246822519u;
                if (seed != 0) h ^= seed * 2654435761u;
                h = (h ^ (h >> 13)) * 1274126177u;
                return (int)((h ^ (h >> 16)) & 0x7fffffff);
            }
        }

        private static float Hash01(int row, int col, uint seed, int salt) => (Hash(row, col, seed, salt) & 0xffff) / 65535f;

        private static bool NearHighway(List<CityRoadEdge> roads, float2 p, float range)
        {
            float r2 = range * range;
            foreach (var e in roads)
            {
                if (e.Class != CityRoadClass.Highway) continue;
                float2 a = e.A.xz, b = e.D.xz, ab = b - a;
                float t = math.clamp(math.dot(p - a, ab) / math.max(1e-6f, math.dot(ab, ab)), 0f, 1f);
                if (math.distancesq(p, a + ab * t) <= r2) return true;
            }
            return false;
        }

        public static void Apply(CityLayout layout, ISet<int> skipBlocks = null)
        {
            var lu = new CityLandUse();
            layout.LandUse = lu;
            var blocks = layout.Blocks;
            var stats = layout.Stats;
            if (layout == null || blocks.Count == 0 || layout.GridN <= 0) return;

            int n = layout.GridN, n1 = n + 1;
            float2 gMin = layout.GridMin, S2 = layout.GridStep;
            var settings = layout.Settings;
            var site = layout.Site;
            var design = settings.Design ?? new CityDesign();

            var blockAt = new int[n * n];
            for (int k = 0; k < blockAt.Length; k++) blockAt[k] = -1;
            foreach (var b in blocks) blockAt[b.Row * n + b.Col] = b.Index;

            // Kept grid sides and the chunk / edge index of the road pieces that build their cells.
            var vChunk = new int[n1 * n];
            var hChunk = new int[n1 * n];
            var vEdge = new int[n1 * n];
            var hEdge = new int[n1 * n];
            for (int k = 0; k < vChunk.Length; k++) { vChunk[k] = -1; hChunk[k] = -1; vEdge[k] = -1; hEdge[k] = -1; }
            for (int ei = 0; ei < layout.Roads.Count; ei++)
            {
                var e = layout.Roads[ei];
                if (e.Chunk < 0) continue;
                if (e.GridKind == 0 && e.GridI >= 0 && e.GridI < n1 && e.GridJ >= 0 && e.GridJ < n)
                {
                    vChunk[e.GridI * n + e.GridJ] = e.Chunk;
                    vEdge[e.GridI * n + e.GridJ] = ei;
                }
                else if (e.GridKind == 1 && e.GridJ >= 0 && e.GridJ < n1 && e.GridI >= 0 && e.GridI < n)
                {
                    hChunk[e.GridJ * n + e.GridI] = e.Chunk;
                    hEdge[e.GridJ * n + e.GridI] = ei;
                }
            }

            // 1. centrality t (1 = core, 0 = outskirts) from the town squares, or from the mean block centre.
            var tArr = new float[blocks.Count];
            var townOf = new int[blocks.Count];
            var towns = layout.Towns;
            bool townsMode = towns != null && towns.Count > 0;
            float2 core = float2.zero;
            if (townsMode)
            {
                var blockDist = new float[blocks.Count];
                var townMax = new float[towns.Count];
                for (int k = 0; k < blocks.Count; k++)
                {
                    var b = blocks[k];
                    int ti = 0;
                    float bestScore = float.MaxValue, bestDist = float.MaxValue;
                    for (int t = 0; t < towns.Count; t++)
                    {
                        var tw = towns[t];
                        float d = math.distance(b.Center, tw.Center);
                        bool inside = math.abs(b.Row - tw.Row) <= tw.Radius && math.abs(b.Col - tw.Col) <= tw.Radius;
                        float score = inside ? d - 1e7f : d;
                        if (score < bestScore) { bestScore = score; bestDist = d; ti = t; }
                    }
                    blockDist[k] = bestDist;
                    townOf[k] = ti;
                    townMax[ti] = math.max(townMax[ti], bestDist);
                }
                for (int k = 0; k < blocks.Count; k++)
                {
                    int ti = townOf[k];
                    float maxD = math.max(1f, townMax[ti]);
                    tArr[k] = math.clamp(1f - blockDist[k] / maxD, 0f, 1f);
                }
                core = towns[0].Center;
            }
            else
            {
                foreach (var b in blocks) core += b.Center;
                core /= blocks.Count;
                float maxDist = 1f;
                var dist = new float[blocks.Count];
                for (int k = 0; k < blocks.Count; k++)
                {
                    dist[k] = math.distance(blocks[k].Center, core);
                    maxDist = math.max(maxDist, dist[k]);
                }
                for (int k = 0; k < blocks.Count; k++) tArr[k] = math.clamp(1f - dist[k] / maxDist, 0f, 1f);
            }
            lu.Core = core;
            lu.MaxDist = 1f;

            // 2. reserve blocks for services & utilities, then assign the remaining blocks to land uses.
            // Every connected road component keeps reserved blocks proportional to its blocks and at least two
            // usable ones: a reserved block only has one or two road-front sides, so all seven services + the
            // utilities of a component need more frontage than a single block provides, and every part of the
            // component must lie within the smallest service range of one of its reserved blocks.
            int reserveMod = math.max(2, settings.ReserveMod);
            var reserved = new bool[blocks.Count];
            var element = new string[blocks.Count];
            var available = new List<int>(blocks.Count);
            var roadBlocked = CityObstacles.BlockedBlocksByNonGridRoads(layout);
            var undeveloped = new HashSet<int>();
            if (skipBlocks != null) foreach (int k in skipBlocks) undeveloped.Add(k);
            // A stray block with only one grid frontage and no other block nearby cannot rely on a shared
            // reserved block for its services (the facility has to sit on the block itself); leave it out
            // instead of creating unserviceable demand. The same applies to a component with no clear block.
            for (int k = 0; k < blocks.Count; k++)
            {
                if (undeveloped.Contains(k)) continue;
                var b = blocks[k];
                int sides = 0;
                if (b.Col < n && vChunk[b.Col * n + b.Row] >= 0) sides++;
                if (vChunk[(b.Col + 1) * n + b.Row] >= 0) sides++;
                if (hChunk[b.Row * n + b.Col] >= 0) sides++;
                if (hChunk[(b.Row + 1) * n + b.Col] >= 0) sides++;
                if (sides > 1) continue;
                bool nearby = false;
                for (int j = 0; j < blocks.Count && !nearby; j++)
                {
                    if (j == k) continue;
                    if (math.distancesq(blocks[j].Center, b.Center) <= 600f * 600f) nearby = true;
                }
                if (!nearby) undeveloped.Add(k);
            }
            var componentGroups = new Dictionary<int, List<int>>();
            for (int k = 0; k < blocks.Count; k++)
            {
                if (undeveloped.Contains(k)) continue;
                int key = blocks[k].Component >= 0 ? blocks[k].Component : 0;
                if (!componentGroups.TryGetValue(key, out var list)) componentGroups[key] = list = new List<int>();
                list.Add(k);
            }
            foreach (var kv in componentGroups)
            {
                var group = kv.Value;
                var candidates = new List<int>(group.Count);
                bool anyClear = false;
                foreach (int k in group)
                    if (k >= roadBlocked.Length || !roadBlocked[k]) { candidates.Add(k); anyClear = true; }
                if (!anyClear)
                {
                    // No block of this component has a road-free frontage for a facility: leave the whole
                    // component unzoned rather than creating demand that cannot be served.
                    foreach (int k in group) undeveloped.Add(k);
                    continue;
                }
                int desired = Math.Min(candidates.Count, Math.Max(2, (int)Math.Ceiling(group.Count / (double)reserveMod)));
                int selected = 0;
                foreach (int k in candidates)
                {
                    var b = blocks[k];
                    if (Hash(b.Row, b.Col + 12, settings.Seed, 0) % reserveMod != 0) continue;
                    reserved[k] = true;
                    selected++;
                }
                if (selected < desired)
                {
                    var extra = new List<int>();
                    foreach (int k in candidates) if (!reserved[k]) extra.Add(k);
                    extra.Sort((a, b) =>
                    {
                        var ba = blocks[a];
                        var bb = blocks[b];
                        int ha = Hash(ba.Row, ba.Col, settings.Seed, 77);
                        int hb = Hash(bb.Row, bb.Col, settings.Seed, 77);
                        int c = hb.CompareTo(ha);
                        if (c != 0) return c;
                        return (ba.Row * 131 + ba.Col).CompareTo(bb.Row * 131 + bb.Col);
                    });
                    for (int i = 0; i < extra.Count && selected < desired; i++)
                    {
                        reserved[extra[i]] = true;
                        selected++;
                    }
                }
            }
            // (V11) university campus blocks are reserved (never zoned) and handled by the campus placement
            if (layout.CampusBlocks != null)
                foreach (int k in layout.CampusBlocks)
                    if (k >= 0 && k < reserved.Length && !undeveloped.Contains(k)) reserved[k] = true;
            for (int k = 0; k < blocks.Count; k++)
            {
                if (reserved[k]) lu.ReservedBlocks++;
                else if (!undeveloped.Contains(k)) available.Add(k);
            }

            // effective weights: all-zero design falls back to the default mix
            int totalWeight = design.LandWeightTotal;
            CityDesign weights = design;
            if (totalWeight <= 0) { weights = new CityDesign(); totalWeight = weights.LandWeightTotal; }

            int availCount = available.Count;
            // (V11) real simulation demand (0..100 per group): a higher demand shifts the element mix toward
            // that group (0.5×..1.5× weight); with no demand snapshot the design weights are used as-is.
            bool haveDemand = settings.DemandResidential >= 0f || settings.DemandCommercial >= 0f
                || settings.DemandIndustrial >= 0f || settings.DemandOffice >= 0f;
            float DemandOf(string id)
            {
                switch (id)
                {
                    case CityElementIds.ResidentialLow:
                    case CityElementIds.ResidentialMedium:
                    case CityElementIds.ResidentialHigh: return settings.DemandResidential;
                    case CityElementIds.Commercial: return settings.DemandCommercial;
                    case CityElementIds.Office: return settings.DemandOffice;
                    case CityElementIds.Industrial:
                    case CityElementIds.Agriculture:
                    case CityElementIds.Forestry:
                    case CityElementIds.Ore:
                    case CityElementIds.Oil: return settings.DemandIndustrial;
                    default: return -1f;
                }
            }
            if (haveDemand && layout?.Stats != null)
            {
                var st0 = layout.Stats;
                st0.DemandFromSim = true;
                st0.DemandRes = (int)Math.Round(Math.Max(0f, settings.DemandResidential));
                st0.DemandCom = (int)Math.Round(Math.Max(0f, settings.DemandCommercial));
                st0.DemandInd = (int)Math.Round(Math.Max(0f, settings.DemandIndustrial));
                st0.DemandOff = (int)Math.Round(Math.Max(0f, settings.DemandOffice));
            }
            var eff = new Dictionary<string, double>(StringComparer.Ordinal);
            double totalEff = 0;
            foreach (var id in Order)
            {
                double w = Math.Max(0, CityDesign.Get(weights, id));
                if (haveDemand && w > 0)
                {
                    float d = DemandOf(id);
                    if (d >= 0f) w *= 0.5 + math.clamp(d, 0f, 100f) / 100.0;
                }
                eff[id] = w;
                totalEff += w;
            }
            if (totalEff <= 0)
            {
                totalEff = 0;
                foreach (var id in Order) { eff[id] = Math.Max(0, CityDesign.Get(weights, id)); totalEff += eff[id]; }
            }
            var target = new Dictionary<string, int>(StringComparer.Ordinal);
            var fraction = new List<(string id, double frac)>();
            int assignedTargets = 0;
            foreach (var id in Order)
            {
                double exact = totalEff > 0 ? eff[id] / totalEff * availCount : 0;
                int floor = (int)Math.Floor(exact);
                target[id] = floor;
                assignedTargets += floor;
                fraction.Add((id, exact - floor));
            }
            fraction.Sort((a, b) =>
            {
                int c = b.frac.CompareTo(a.frac);
                return c != 0 ? c : Array.IndexOf(Order, a.id).CompareTo(Array.IndexOf(Order, b.id));
            });
            for (int i = 0; assignedTargets < availCount && i < fraction.Count; i++)
            {
                target[fraction[i].id]++;
                assignedTargets++;
            }

            // per-block features
            float industrialRange = 1.5f * math.max(S2.x, S2.y);
            var nearHwy = new bool[blocks.Count];
            var front = new CityRoadClass[blocks.Count];
            var edge = new bool[blocks.Count];
            for (int k = 0; k < blocks.Count; k++)
            {
                var b = blocks[k];
                nearHwy[k] = NearHighway(layout.Roads, b.Center, industrialRange);
                edge[k] = b.Row == 0 || b.Col == 0 || b.Row == n - 1 || b.Col == n - 1;
                var f = CityRoadClass.Local;
                void See(CityRoadClass c) { if (c > f) f = c; }
                See(settings.LineClass(math.clamp(b.Col, 0, n)));
                See(settings.LineClass(math.clamp(b.Col + 1, 0, n)));
                See(settings.LineClass(math.clamp(b.Row, 0, n)));
                See(settings.LineClass(math.clamp(b.Row + 1, 0, n)));
                front[k] = f;
            }

            float Score(string id, int k, int salt)
            {
                float t = tArr[k];
                float art = front[k] == CityRoadClass.Arterial ? 1f : 0f;
                float col = front[k] == CityRoadClass.Collector ? 1f : 0f;
                float hwy = nearHwy[k] ? 1f : 0f;
                float ed = edge[k] ? 1f : 0f;
                float j = Hash01(blocks[k].Row, blocks[k].Col, settings.Seed, salt);
                switch (id)
                {
                    case CityElementIds.Office: return t * 0.90f + art * 0.20f + col * 0.08f + j * 0.14f;
                    case CityElementIds.Commercial: return t * 0.75f + art * 0.35f + col * 0.20f + j * 0.16f;
                    case CityElementIds.ResidentialHigh: return t * 0.90f + (art + col) * 0.08f + j * 0.14f;
                    case CityElementIds.Industrial: return (1f - t) * 0.55f + hwy * 0.45f + ed * 0.10f + j * 0.16f;
                    case CityElementIds.ResidentialMedium: return (1f - Math.Abs(t - 0.50f) * 1.7f) * 0.80f + col * 0.12f + j * 0.20f;
                    case CityElementIds.Agriculture: return (1f - t) * 0.75f + ed * 0.25f + j * 0.22f;
                    case CityElementIds.Forestry: return (1f - t) * 0.60f + ed * 0.30f + j * 0.32f;
                    case CityElementIds.Ore: return (1f - t) * 0.50f + ed * 0.20f + j * 0.46f;
                    case CityElementIds.Oil: return (1f - t) * 0.45f + ed * 0.15f + j * 0.52f;
                    default: return (1f - t) * 0.60f + ed * 0.20f + j * 0.32f;
                }
            }

            var remaining = new List<int>(available);
            for (int oi = 0; oi < Order.Length; oi++)
            {
                string id = Order[oi];
                int want = target[id];
                if (want <= 0 || remaining.Count == 0) continue;
                want = math.min(want, remaining.Count);
                var scored = new List<(int k, float score)>(remaining.Count);
                foreach (int k in remaining) scored.Add((k, Score(id, k, 101 + oi * 17)));
                scored.Sort((a, b) =>
                {
                    int c = b.score.CompareTo(a.score);
                    if (Math.Abs(c) > 0) return c;
                    int ai = blocks[a.k].Row * n1 + blocks[a.k].Col, bi = blocks[b.k].Row * n1 + blocks[b.k].Col;
                    return ai.CompareTo(bi);
                });
                var taken = new HashSet<int>();
                for (int i = 0; i < want && i < scored.Count; i++)
                {
                    int k = scored[i].k;
                    element[k] = id;
                    taken.Add(k);
                }
                if (taken.Count > 0) remaining.RemoveAll(k => taken.Contains(k));
            }

            // Any unassigned block (should not happen) becomes low-density housing; reserved blocks stay blank.
            foreach (int k in remaining) element[k] = CityElementIds.ResidentialLow;
            foreach (int k in undeveloped)
                if (k >= 0 && k < element.Length) element[k] = "";
            for (int k = 0; k < element.Length; k++) if (element[k] == null) element[k] = "";

            var family = new CityBlockFamily[blocks.Count];
            for (int k = 0; k < blocks.Count; k++)
                family[k] = reserved[k] ? CityBlockFamily.Reserved : FamilyOfElement(element[k] ?? CityElementIds.ResidentialLow);
            lu.Reserved = reserved;
            lu.BlockElement = element;
            lu.BlockFamily = family;

            // 3. zoning strips per kept road side facing a block
            var quads = new List<CityZoneQuad>();

            void AddQuad(int bi, int side, CityRoadClass road, int chunk, int edgeIdx, string elem, string zoneId,
                int r0, int r1, float2 p0, float2 p1, float2 p2, float2 p3)
            {
                var ring = Poly.EnsureCcw(new[] { p0, p1, p2, p3 });
                float3 P(float2 v) => new float3(v.x, site.HeightAt(v), v.y);
                quads.Add(new CityZoneQuad
                {
                    Chunk = chunk,
                    Block = bi,
                    Row = blocks[bi].Row,
                    Col = blocks[bi].Col,
                    Side = side,
                    Road = road,
                    Edge = edgeIdx,
                    DepthFrom = r0,
                    DepthTo = r1,
                    Element = elem,
                    ZoneId = zoneId,
                    A = P(ring[0]), B = P(ring[1]), C = P(ring[2]), D = P(ring[3]),
                    Min = math.min(math.min(ring[0], ring[1]), math.min(ring[2], ring[3])),
                    Max = math.max(math.max(ring[0], ring[1]), math.max(ring[2], ring[3])),
                });
            }

            void Bands(int bi, int side, CityRoadClass road, int chunk, int edgeIdx, int maxRows, float hw, float line, float along0, float along1)
            {
                if (maxRows <= 0 || bi < 0) return;
                if (reserved[bi]) return;
                string elem = element[bi];
                if (string.IsNullOrEmpty(elem)) return;
                bool coreLike = tArr[bi] >= settings.CoreThreshold;
                string zoneId = ZoneIdFor(elem, coreLike, road);
                int r0 = 0, r1 = maxRows - 1;
                float d0 = hw + ZoneCell * r0, d1 = hw + ZoneCell * (r1 + 1);
                if (side == 0)
                    AddQuad(bi, side, road, chunk, edgeIdx, elem, zoneId, r0, r1, new float2(line + d0, along0), new float2(line + d1, along0), new float2(line + d1, along1), new float2(line + d0, along1));
                else if (side == 1)
                    AddQuad(bi, side, road, chunk, edgeIdx, elem, zoneId, r0, r1, new float2(line - d0, along0), new float2(line - d1, along0), new float2(line - d1, along1), new float2(line - d0, along1));
                else if (side == 2)
                    AddQuad(bi, side, road, chunk, edgeIdx, elem, zoneId, r0, r1, new float2(along0, line + d0), new float2(along1, line + d0), new float2(along1, line + d1), new float2(along0, line + d1));
                else
                    AddQuad(bi, side, road, chunk, edgeIdx, elem, zoneId, r0, r1, new float2(along0, line - d0), new float2(along1, line - d0), new float2(along1, line - d1), new float2(along0, line - d1));
            }

            // vertical road sides (line i, cell row j)
            for (int i = 0; i < n1; i++)
            {
                var road = settings.LineClass(i);
                float hw = settings.WidthOf(road) * 0.5f;
                float xLine = gMin.x + i * S2.x;
                float half = S2.x * 0.5f;
                int maxRows = math.clamp((int)math.floor((half - hw) / ZoneCell + 1e-4f), 0, MaxRows);
                if (maxRows <= 0) continue;
                for (int j = 0; j < n; j++)
                {
                    int row = j;
                    int chunk = vChunk[i * n + row];
                    if (chunk < 0) continue;
                    int edgeIdx = vEdge[i * n + row];
                    float z0 = gMin.y + row * S2.y, z1 = z0 + S2.y;
                    bool crossLo = (i > 0 && hChunk[row * n + (i - 1)] >= 0) || (i < n && hChunk[row * n + i] >= 0);
                    bool crossHi = (i > 0 && hChunk[(row + 1) * n + (i - 1)] >= 0) || (i < n && hChunk[(row + 1) * n + i] >= 0);
                    float za = z0 + (crossLo ? settings.WidthOf(settings.LineClass(row)) * 0.5f : 0f);
                    float zb = z1 - (crossHi ? settings.WidthOf(settings.LineClass(row + 1)) * 0.5f : 0f);
                    if (zb - za < settings.MinPieceMeters) continue;
                    if (i < n)
                    {
                        int bi = blockAt[row * n + i];
                        if (bi >= 0) Bands(bi, 0, road, chunk, edgeIdx, maxRows, hw, xLine, za, zb);
                    }
                    if (i > 0)
                    {
                        int bi = blockAt[row * n + i - 1];
                        if (bi >= 0) Bands(bi, 1, road, chunk, edgeIdx, maxRows, hw, xLine, za, zb);
                    }
                }
            }

            // horizontal road sides (line j, cell col i)
            for (int j = 0; j < n1; j++)
            {
                var road = settings.LineClass(j);
                float hw = settings.WidthOf(road) * 0.5f;
                float zLine = gMin.y + j * S2.y;
                float half = S2.y * 0.5f;
                int maxRows = math.clamp((int)math.floor((half - hw) / ZoneCell + 1e-4f), 0, MaxRows);
                if (maxRows <= 0) continue;
                for (int i = 0; i < n; i++)
                {
                    int col = i, line = j;
                    int chunk = hChunk[line * n + col];
                    if (chunk < 0) continue;
                    int edgeIdx = hEdge[line * n + col];
                    float x0 = gMin.x + col * S2.x, x1 = x0 + S2.x;
                    bool crossLo = (line > 0 && vChunk[col * n + (line - 1)] >= 0) || (line < n && vChunk[col * n + line] >= 0);
                    bool crossHi = (line > 0 && vChunk[(col + 1) * n + (line - 1)] >= 0) || (line < n && vChunk[(col + 1) * n + line] >= 0);
                    float xa = x0 + (crossLo ? settings.WidthOf(settings.LineClass(col)) * 0.5f : 0f);
                    float xb = x1 - (crossHi ? settings.WidthOf(settings.LineClass(col + 1)) * 0.5f : 0f);
                    if (xb - xa < settings.MinPieceMeters) continue;
                    if (line < n)
                    {
                        int bi = blockAt[line * n + col];
                        if (bi >= 0) Bands(bi, 2, road, chunk, edgeIdx, maxRows, hw, zLine, xa, xb);
                    }
                    if (line > 0)
                    {
                        int bi = blockAt[(line - 1) * n + col];
                        if (bi >= 0) Bands(bi, 3, road, chunk, edgeIdx, maxRows, hw, zLine, xa, xb);
                    }
                }
            }

            // 4. order: chunk, then road class (arterials first), then front rows first; mirrors first-wins zoning
            static int Rank(CityZoneQuad q) => q.Road == CityRoadClass.Arterial ? 0 : q.Road == CityRoadClass.Collector ? 1 : 2;
            quads.Sort((a, b) =>
            {
                int c = a.Chunk.CompareTo(b.Chunk);
                if (c != 0) return c;
                c = Rank(a).CompareTo(Rank(b));
                if (c != 0) return c;
                c = a.DepthFrom.CompareTo(b.DepthFrom);
                if (c != 0) return c;
                c = a.Block.CompareTo(b.Block);
                if (c != 0) return c;
                c = a.Side.CompareTo(b.Side);
                if (c != 0) return c;
                return a.DepthTo.CompareTo(b.DepthTo);
            });

            // 5. planned cells: an 8 m lattice inside each block, claimed by the first strip covering a centre
            var claimed = new HashSet<long>();
            var elementCells = new Dictionary<string, int>(StringComparer.Ordinal);
            int total = 0;
            foreach (var q in quads)
            {
                var b = blocks[q.Block];
                float x0 = gMin.x + b.Col * S2.x, z0 = gMin.y + b.Row * S2.y;
                int nu = math.max(0, (int)math.floor(b.Size.x / ZoneCell + 1e-4f));
                int nv = math.max(0, (int)math.floor(b.Size.y / ZoneCell + 1e-4f));
                int u0 = math.clamp((int)math.floor((q.Min.x - x0) / ZoneCell), 0, nu);
                int u1 = math.clamp((int)math.ceil((q.Max.x - x0) / ZoneCell) - 1, -1, nu - 1);
                int v0 = math.clamp((int)math.floor((q.Min.y - z0) / ZoneCell), 0, nv);
                int v1 = math.clamp((int)math.ceil((q.Max.y - z0) / ZoneCell) - 1, -1, nv - 1);
                for (int v = v0; v <= v1; v++)
                    for (int u = u0; u <= u1; u++)
                    {
                        float cx = x0 + u * ZoneCell + ZoneCell * 0.5f, cz = z0 + v * ZoneCell + ZoneCell * 0.5f;
                        if (cx < q.Min.x || cx >= q.Max.x || cz < q.Min.y || cz >= q.Max.y) continue;
                        long key = ((long)q.Block << 32) | ((long)(uint)u << 16) | (uint)v;
                        if (!claimed.Add(key)) continue;
                        q.Cells++;
                        total++;
                        elementCells.TryGetValue(q.Element, out int ec);
                        elementCells[q.Element] = ec + 1;
                    }
            }

            lu.Quads = quads;
            lu.UndevelopedBlocks = undeveloped.Count;
            stats.ZoningCells = total;
            stats.ZoningQuads = quads.Count;
            stats.ReservedBlocks = lu.ReservedBlocks;
            stats.UndevelopedBlocks = undeveloped.Count;
            stats.ZoneKindCells = elementCells;
        }
    }
}
