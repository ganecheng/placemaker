// Placemaker — City mode V3: land use and zoning strips (GPL-3.0).
//
// Pure: every block gets a land-use class from its place in the town (core, inner, outer, industry,
// or reserved for later parks/services), and every kept grid road side that faces a block becomes
// zoning strips. A strip is one marquee quad (PlannedZoning) covering 8 m zone-cell rows from the
// road edge inward, split into depth bands by use: shops/offices on the frontage, homes behind; at
// most 6 rows and never past the block's midline. Only sides facing a kept block are zoned, so
// skipped water / steep / obstacle cells stay unzoned. Strips belong to the chunk of the road that
// builds their cells. Planned cells are counted on an 8 m lattice per block; strips earlier in the
// order (arterials first, front rows first) claim a cell first, matching the game's marquee
// (no Overwrite: the first zone painted stays).

using System;
using System.Collections.Generic;
using Placemaker.Core.Geometry;
using Placemaker.Core.Layers.Common;
using Unity.Mathematics;

namespace Placemaker.Core.City
{
    public enum CityLandClass { Core = 0, Inner = 1, Outer = 2, Industrial = 3, Reserved = 4 }

    public enum CityBlockFamily { None = 0, Residential = 1, Commercial = 2, Office = 3, Mixed = 4, Industrial = 5, Reserved = 6 }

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
        public string Kind = "";
        public string ZoneId = "";
        public float3 A, B, C, D;
        public float2 Min, Max;
        /// <summary>Planned 8 m cells inside the strip that no earlier strip claimed.</summary>
        public int Cells;
    }

    public sealed class CityLandUse
    {
        public float2 Core;
        public float MaxDist;
        public CityLandClass[] BlockClass = Array.Empty<CityLandClass>();
        public CityBlockFamily[] BlockFamily = Array.Empty<CityBlockFamily>();
        public List<CityZoneQuad> Quads = new List<CityZoneQuad>();
        public int ReservedBlocks;
    }

    public static class LandUse
    {
        public const int ZoneCell = 8;
        public const int MaxRows = 6;

        public static CityBlockFamily FamilyOfKind(string kind)
        {
            switch (kind)
            {
                case ZoneKinds.ResidentialLow:
                case ZoneKinds.ResidentialRow:
                case ZoneKinds.ResidentialMedium:
                case ZoneKinds.ResidentialHigh:
                case ZoneKinds.LowRent:
                    return CityBlockFamily.Residential;
                case ZoneKinds.CommercialLow:
                case ZoneKinds.CommercialHigh:
                    return CityBlockFamily.Commercial;
                case ZoneKinds.OfficeLow:
                case ZoneKinds.OfficeHigh:
                    return CityBlockFamily.Office;
                case ZoneKinds.Mixed:
                    return CityBlockFamily.Mixed;
                case ZoneKinds.Industrial:
                    return CityBlockFamily.Industrial;
                default:
                    return CityBlockFamily.None;
            }
        }

        public static string FamilyId(CityBlockFamily f)
        {
            switch (f)
            {
                case CityBlockFamily.Residential: return "residential";
                case CityBlockFamily.Commercial: return "commercial";
                case CityBlockFamily.Office: return "office";
                case CityBlockFamily.Mixed: return "mixed";
                case CityBlockFamily.Industrial: return "industrial";
                case CityBlockFamily.Reserved: return "reserved";
                default: return "none";
            }
        }

        private static int Hash(int row, int col, uint seed = 0)
        {
            unchecked
            {
                uint h = (uint)(row * 374761393 + col * 668265263);
                if (seed != 0) h ^= seed * 2654435761u;
                h = (h ^ (h >> 13)) * 1274126177u;
                return (int)((h ^ (h >> 16)) & 0x7fffffff);
            }
        }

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

        public static void Apply(CityLayout layout)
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

            var blockAt = new int[n * n];
            for (int k = 0; k < blockAt.Length; k++) blockAt[k] = -1;
            foreach (var b in blocks) blockAt[b.Row * n + b.Col] = b.Index;

            // Kept grid sides and the chunk of the road pieces that build their zone cells.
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

            // 1. land-use class per block. (V6) whole-map towns: rings by distance to the nearest town centre; the
            //    main town grades core / inner / outer, satellites only inner (a small centre) / outer (low rise).
            //    Single tiles / regions (no towns): the single centre = mean of the blocks (V3-V5).
            var towns = layout.Towns;
            bool townsMode = towns != null && towns.Count > 0;
            var cls = new CityLandClass[blocks.Count];
            float industrialRange = 1.5f * math.max(S2.x, S2.y);
            float2 core = float2.zero;
            if (townsMode)
            {
                var blockTown = new int[blocks.Count];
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
                    blockTown[k] = ti;
                    blockDist[k] = bestDist;
                    townMax[ti] = math.max(townMax[ti], bestDist);
                }
                for (int k = 0; k < blocks.Count; k++)
                {
                    var b = blocks[k];
                    int ti = blockTown[k];
                    var tw = towns[ti];
                    float maxD = math.max(1f, townMax[ti]);
                    float t = 1f - blockDist[k] / maxD;
                    bool edge = math.abs(b.Row - tw.Row) == tw.Radius || math.abs(b.Col - tw.Col) == tw.Radius;
                    int reserveMod = math.max(2, settings.ReserveMod);
                    bool industrial = t < 0.70f && (NearHighway(layout.Roads, b.Center, industrialRange) || (edge && Hash(b.Row, b.Col, settings.Seed) % 4 == 0));
                    bool reserved = !industrial && Hash(b.Row, b.Col + 12, settings.Seed) % reserveMod == 0;
                    if (industrial) cls[k] = CityLandClass.Industrial;
                    else if (reserved) { cls[k] = CityLandClass.Reserved; lu.ReservedBlocks++; }
                    else if (tw.Main)
                    {
                        if (t >= settings.CoreThreshold) cls[k] = CityLandClass.Core;
                        else if (t >= settings.InnerThreshold) cls[k] = CityLandClass.Inner;
                        else cls[k] = CityLandClass.Outer;
                    }
                    else cls[k] = t >= settings.SatelliteInnerThreshold ? CityLandClass.Inner : CityLandClass.Outer;
                }
                core = towns[0].Center;
            }
            else
            {
                foreach (var b in blocks) core += b.Center;
                core /= blocks.Count;
                var dist = new float[blocks.Count];
                float maxDist = 0f;
                for (int k = 0; k < blocks.Count; k++)
                {
                    dist[k] = math.distance(blocks[k].Center, core);
                    maxDist = math.max(maxDist, dist[k]);
                }
                for (int k = 0; k < blocks.Count; k++)
                {
                    var b = blocks[k];
                    float t = maxDist > 1f ? 1f - dist[k] / maxDist : 1f;
                    bool edge = b.Row == 0 || b.Col == 0 || b.Row == n - 1 || b.Col == n - 1;
                    int reserveMod = math.max(2, settings.ReserveMod);
                    bool industrial = t < 0.70f && (NearHighway(layout.Roads, b.Center, industrialRange) || (edge && Hash(b.Row, b.Col, settings.Seed) % 4 == 0));
                    // (V5) 1/4 of the non-industrial blocks are reserved for the city services and amenity recipes
                    // (was 1/9 in V3; Garden style uses 1/3, V7).
                    bool reserved = !industrial && Hash(b.Row, b.Col + 12, settings.Seed) % reserveMod == 0;
                    if (industrial) cls[k] = CityLandClass.Industrial;
                    else if (reserved) { cls[k] = CityLandClass.Reserved; lu.ReservedBlocks++; }
                    else if (t >= settings.CoreThreshold) cls[k] = CityLandClass.Core;
                    else if (t >= settings.InnerThreshold) cls[k] = CityLandClass.Inner;
                    else cls[k] = CityLandClass.Outer;
                }
            }
            // (V8) reserved blocks of external buildings / rail / power corridors stay unzoned
            var extClaimed = layout.External?.ClaimedBlocks;
            if (extClaimed != null && extClaimed.Count > 0)
            {
                foreach (int bi in extClaimed)
                {
                    if (bi < 0 || bi >= cls.Length) continue;
                    if (cls[bi] != CityLandClass.Reserved) { cls[bi] = CityLandClass.Reserved; lu.ReservedBlocks++; }
                }
            }
            lu.Core = core;
            lu.MaxDist = 1f;
            lu.BlockClass = cls;

            // 2. zoning strips per road side facing a block
            var quads = new List<CityZoneQuad>();

            void AddQuad(int bi, int side, CityRoadClass road, int chunk, int edge, string kind, int r0, int r1,
                float2 p0, float2 p1, float2 p2, float2 p3)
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
                    Edge = edge,
                    DepthFrom = r0,
                    DepthTo = r1,
                    Kind = kind,
                    ZoneId = ZoneKinds.PrefabId(kind),
                    A = P(ring[0]), B = P(ring[1]), C = P(ring[2]), D = P(ring[3]),
                    Min = math.min(math.min(ring[0], ring[1]), math.min(ring[2], ring[3])),
                    Max = math.max(math.max(ring[0], ring[1]), math.max(ring[2], ring[3])),
                });
            }

            void Bands(int bi, int side, CityRoadClass road, int chunk, int edge, int maxRows, float hw, float line, float along0, float along1)
            {
                if (maxRows <= 0) return;
                var c = cls[bi];
                if (c == CityLandClass.Reserved) return;

                void Q(int r0, int r1, string kind)
                {
                    r1 = math.min(r1, maxRows - 1);
                    if (r1 < r0) return;
                    float d0 = hw + ZoneCell * r0, d1 = hw + ZoneCell * (r1 + 1);
                    if (side == 0)
                        AddQuad(bi, side, road, chunk, edge, kind, r0, r1, new float2(line + d0, along0), new float2(line + d1, along0), new float2(line + d1, along1), new float2(line + d0, along1));
                    else if (side == 1)
                        AddQuad(bi, side, road, chunk, edge, kind, r0, r1, new float2(line - d0, along0), new float2(line - d1, along0), new float2(line - d1, along1), new float2(line - d0, along1));
                    else if (side == 2)
                        AddQuad(bi, side, road, chunk, edge, kind, r0, r1, new float2(along0, line + d0), new float2(along1, line + d0), new float2(along1, line + d1), new float2(along0, line + d1));
                    else
                        AddQuad(bi, side, road, chunk, edge, kind, r0, r1, new float2(along0, line - d0), new float2(along1, line - d0), new float2(along1, line - d1), new float2(along0, line - d1));
                }

                switch (c)
                {
                    case CityLandClass.Industrial:
                        Q(0, maxRows - 1, ZoneKinds.Industrial);
                        return;
                    case CityLandClass.Core:
                        if (road == CityRoadClass.Arterial) { Q(0, 1, ZoneKinds.CommercialHigh); Q(2, maxRows - 1, ZoneKinds.OfficeHigh); }
                        else if (road == CityRoadClass.Collector) { Q(0, 1, ZoneKinds.CommercialHigh); Q(2, maxRows - 1, ZoneKinds.Mixed); }
                        else { Q(0, 1, ZoneKinds.Mixed); Q(2, maxRows - 1, ZoneKinds.ResidentialHigh); }
                        return;
                    case CityLandClass.Inner:
                        if (road == CityRoadClass.Arterial) { Q(0, 1, ZoneKinds.CommercialLow); Q(2, maxRows - 1, ZoneKinds.OfficeLow); }
                        else if (road == CityRoadClass.Collector) { Q(0, 1, ZoneKinds.Mixed); Q(2, maxRows - 1, ZoneKinds.ResidentialMedium); }
                        else { Q(0, maxRows - 1, ZoneKinds.ResidentialMedium); }
                        return;
                    default: // Outer
                        if (road == CityRoadClass.Local) { Q(0, maxRows - 1, ZoneKinds.ResidentialLow); }
                        else { Q(0, 1, ZoneKinds.CommercialLow); Q(2, maxRows - 1, ZoneKinds.ResidentialLow); }
                        return;
                }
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
                    int edge = vEdge[i * n + row];
                    float z0 = gMin.y + row * S2.y, z1 = z0 + S2.y;
                    bool crossLo = (i > 0 && hChunk[row * n + (i - 1)] >= 0) || (i < n && hChunk[row * n + i] >= 0);
                    bool crossHi = (i > 0 && hChunk[(row + 1) * n + (i - 1)] >= 0) || (i < n && hChunk[(row + 1) * n + i] >= 0);
                    float za = z0 + (crossLo ? settings.WidthOf(settings.LineClass(row)) * 0.5f : 0f);
                    float zb = z1 - (crossHi ? settings.WidthOf(settings.LineClass(row + 1)) * 0.5f : 0f);
                    if (zb - za < settings.MinPieceMeters) continue;
                    if (i < n)
                    {
                        int bi = blockAt[row * n + i];
                        if (bi >= 0) Bands(bi, 0, road, chunk, edge, maxRows, hw, xLine, za, zb);
                    }
                    if (i > 0)
                    {
                        int bi = blockAt[row * n + i - 1];
                        if (bi >= 0) Bands(bi, 1, road, chunk, edge, maxRows, hw, xLine, za, zb);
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
                    int edge = hEdge[line * n + col];
                    float x0 = gMin.x + col * S2.x, x1 = x0 + S2.x;
                    bool crossLo = (line > 0 && vChunk[col * n + (line - 1)] >= 0) || (line < n && vChunk[col * n + line] >= 0);
                    bool crossHi = (line > 0 && vChunk[(col + 1) * n + (line - 1)] >= 0) || (line < n && vChunk[(col + 1) * n + line] >= 0);
                    float xa = x0 + (crossLo ? settings.WidthOf(settings.LineClass(col)) * 0.5f : 0f);
                    float xb = x1 - (crossHi ? settings.WidthOf(settings.LineClass(col + 1)) * 0.5f : 0f);
                    if (xb - xa < settings.MinPieceMeters) continue;
                    if (line < n)
                    {
                        int bi = blockAt[line * n + col];
                        if (bi >= 0) Bands(bi, 2, road, chunk, edge, maxRows, hw, zLine, xa, xb);
                    }
                    if (line > 0)
                    {
                        int bi = blockAt[(line - 1) * n + col];
                        if (bi >= 0) Bands(bi, 3, road, chunk, edge, maxRows, hw, zLine, xa, xb);
                    }
                }
            }

            // 3. order: chunk, then road class (arterials first), then front rows first; mirrors first-wins zoning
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

            // 4. planned cells: an 8 m lattice inside each block, claimed by the first strip that covers a centre
            var claimed = new HashSet<long>();
            var kindCells = new Dictionary<string, int>(StringComparer.Ordinal);
            var famCells = new int[blocks.Count * 7];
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
                int fam = (int)FamilyOfKind(q.Kind);
                for (int v = v0; v <= v1; v++)
                    for (int u = u0; u <= u1; u++)
                    {
                        float cx = x0 + u * ZoneCell + ZoneCell * 0.5f, cz = z0 + v * ZoneCell + ZoneCell * 0.5f;
                        if (cx < q.Min.x || cx >= q.Max.x || cz < q.Min.y || cz >= q.Max.y) continue;
                        long key = ((long)q.Block << 32) | ((long)(uint)u << 16) | (uint)v;
                        if (!claimed.Add(key)) continue;
                        q.Cells++;
                        total++;
                        kindCells.TryGetValue(q.Kind, out int kc);
                        kindCells[q.Kind] = kc + 1;
                        if (fam >= 1 && fam <= 5) famCells[q.Block * 7 + fam]++;
                    }
            }

            // 5. block family for the map preview (the family with the most planned cells on the block)
            var family = new CityBlockFamily[blocks.Count];
            for (int k = 0; k < blocks.Count; k++)
            {
                if (cls[k] == CityLandClass.Reserved) { family[k] = CityBlockFamily.Reserved; continue; }
                int best = 0, bestN = 0;
                for (int f = 1; f <= 5; f++)
                {
                    int cnt = famCells[k * 7 + f];
                    if (cnt > bestN) { best = f; bestN = cnt; }
                }
                family[k] = (CityBlockFamily)best;
            }

            lu.Quads = quads;
            lu.BlockFamily = family;
            stats.ZoningCells = total;
            stats.ZoningQuads = quads.Count;
            stats.ReservedBlocks = lu.ReservedBlocks;
            stats.ZoneKindCells = kindCells;
        }
    }
}
