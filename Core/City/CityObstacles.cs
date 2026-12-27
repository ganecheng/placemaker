// Placemaker — small planar helpers the city planner uses to keep facilities off roads and to test
// rectangles against roads (GPL-3.0). Pure.

using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Unity.Mathematics;

namespace Placemaker.Core.City
{
    public static class Out
    {
        public const float Eps = 0.05f;

        public static bool Overlap(float2 amin, float2 amax, float2 bmin, float2 bmax, float eps = Eps)
            => amin.x < bmax.x - eps && amax.x > bmin.x + eps && amin.y < bmax.y - eps && amax.y > bmin.y + eps;

        public static float Cross(float2 a, float2 b) => a.x * b.y - a.y * b.x;

        public static bool SegmentsIntersect(float2 a, float2 b, float2 c, float2 d)
        {
            float2 r = b - a, s = d - c;
            float rxs = Cross(r, s);
            float cx = Cross(c - a, s);
            float qpxr = Cross(c - a, r);
            if (math.abs(rxs) < 1e-6f)
            {
                if (math.abs(qpxr) > 1e-6f) return false;
                return math.max(a.x, b.x) >= math.min(c.x, d.x) - 1e-5f && math.min(a.x, b.x) <= math.max(c.x, d.x) + 1e-5f
                    && math.max(a.y, b.y) >= math.min(c.y, d.y) - 1e-5f && math.min(a.y, b.y) <= math.max(c.y, d.y) + 1e-5f;
            }
            float t = cx / rxs;
            float u = qpxr / rxs;
            return t >= -1e-4f && t <= 1f + 1e-4f && u >= -1e-4f && u <= 1f + 1e-4f;
        }

        public static float PointSegmentDistance(float2 p, float2 a, float2 b)
        {
            float2 ab = b - a;
            float l2 = math.lengthsq(ab);
            float t = l2 > 1e-8f ? math.clamp(math.dot(p - a, ab) / l2, 0f, 1f) : 0f;
            return math.distance(p, a + ab * t);
        }

        public static bool PointInRect(float2 p, float2 min, float2 max)
            => p.x >= min.x && p.x <= max.x && p.y >= min.y && p.y <= max.y;

        public static float PointRectDistance(float2 p, float2 min, float2 max)
        {
            float dx = math.max(0f, math.max(min.x - p.x, p.x - max.x));
            float dz = math.max(0f, math.max(min.y - p.y, p.y - max.y));
            return math.sqrt(dx * dx + dz * dz);
        }

        /// <summary>Distance between a segment and an axis-aligned rectangle (0 when they touch / intersect).</summary>
        public static float SegmentRectDistance(float2 a, float2 b, float2 min, float2 max)
        {
            if (PointInRect(a, min, max) || PointInRect(b, min, max)) return 0f;
            float dx = b.x - a.x, dy = b.y - a.y;
            float t0 = 0f, t1 = 1f;
            if (!Clip(-dx, a.x - min.x, ref t0, ref t1) || !Clip(dx, max.x - a.x, ref t0, ref t1)
                || !Clip(-dy, a.y - min.y, ref t0, ref t1) || !Clip(dy, max.y - a.y, ref t0, ref t1))
            {
                float best = PointRectDistance(a, min, max);
                best = math.min(best, PointRectDistance(b, min, max));
                var c0 = new float2(min.x, min.y);
                var c1 = new float2(max.x, min.y);
                var c2 = new float2(max.x, max.y);
                var c3 = new float2(min.x, max.y);
                best = math.min(best, PointSegmentDistance(c0, a, b));
                best = math.min(best, PointSegmentDistance(c1, a, b));
                best = math.min(best, PointSegmentDistance(c2, a, b));
                best = math.min(best, PointSegmentDistance(c3, a, b));
                return best;
            }
            return 0f;
        }

        private static bool Clip(float p, float q, ref float t0, ref float t1)
        {
            if (math.abs(p) < 1e-9f) return q >= 0f;
            float r = q / p;
            if (p < 0f)
            {
                if (r > t1) return false;
                if (r > t0) t0 = r;
            }
            else
            {
                if (r < t0) return false;
                if (r < t1) t1 = r;
            }
            return true;
        }

        public static float SegmentSegmentDistance(float2 a, float2 b, float2 c, float2 d)
        {
            if (SegmentsIntersect(a, b, c, d)) return 0f;
            float best = PointSegmentDistance(a, c, d);
            best = math.min(best, PointSegmentDistance(b, c, d));
            best = math.min(best, PointSegmentDistance(c, a, b));
            best = math.min(best, PointSegmentDistance(d, a, b));
            return best;
        }
    }

    public static class CityObstacles
    {
        public static bool OverlapsRoad(IReadOnlyList<CityRoadEdge> roads, float2 min, float2 max, float gap)
        {
            if (roads == null) return false;
            for (int i = 0; i < roads.Count; i++)
            {
                var e = roads[i];
                if (Out.SegmentRectDistance(e.A.xz, e.D.xz, min, max) < math.max(e.Width * 0.5f, 2f) + gap) return true;
            }
            return false;
        }

        /// <summary>Spatial grid over a layout's roads, cached per layout (planning reads the same roads many times).</summary>
        private sealed class RoadIndex
        {
            private const float GridCell = 128f, Pad = 44f, SampleStep = 24f;
            private readonly IReadOnlyList<CityRoadEdge> _roads;
            private readonly List<int>[] _cells;
            private readonly float _ox, _oz;
            private readonly int _nx, _nz;
            private readonly int[] _seen;
            private int _stamp;

            public RoadIndex(CityLayout layout)
            {
                _roads = layout.Roads ?? new List<CityRoadEdge>();
                if (_roads.Count == 0)
                {
                    _cells = new List<int>[0]; _seen = new int[0]; _nx = _nz = 0;
                    return;
                }
                float2 mn = new float2(float.MaxValue), mx = new float2(float.MinValue);
                for (int i = 0; i < _roads.Count; i++)
                {
                    var e = _roads[i];
                    mn = math.min(mn, math.min(e.A.xz, e.D.xz));
                    mx = math.max(mx, math.max(e.A.xz, e.D.xz));
                }
                _ox = mn.x - Pad - 1f; _oz = mn.y - Pad - 1f;
                _nx = math.max(1, (int)math.ceil((mx.x - mn.x + 2f * Pad + 2f) / GridCell) + 1);
                _nz = math.max(1, (int)math.ceil((mx.y - mn.y + 2f * Pad + 2f) / GridCell) + 1);
                _cells = new List<int>[_nx * _nz];
                _seen = new int[_roads.Count];
                for (int i = 0; i < _roads.Count; i++)
                {
                    var e = _roads[i];
                    float2 a = e.A.xz, d = e.D.xz;
                    float len = math.distance(a, d);
                    int steps = math.max(1, (int)math.ceil(len / SampleStep));
                    for (int s = 0; s <= steps; s++)
                    {
                        float2 p = math.lerp(a, d, s / (float)steps);
                        int x0 = math.clamp((int)math.floor((p.x - Pad - _ox) / GridCell), 0, _nx - 1);
                        int x1 = math.clamp((int)math.floor((p.x + Pad - _ox) / GridCell), 0, _nx - 1);
                        int z0 = math.clamp((int)math.floor((p.y - Pad - _oz) / GridCell), 0, _nz - 1);
                        int z1 = math.clamp((int)math.floor((p.y + Pad - _oz) / GridCell), 0, _nz - 1);
                        for (int z = z0; z <= z1; z++)
                            for (int x = x0; x <= x1; x++)
                                (_cells[z * _nx + x] ?? (_cells[z * _nx + x] = new List<int>())).Add(i);
                    }
                }
            }

            private int NextStamp()
            {
                if (++_stamp == int.MaxValue) { Array.Clear(_seen, 0, _seen.Length); _stamp = 1; }
                return _stamp;
            }

            private void CellRange(float2 min, float2 max, out int x0, out int x1, out int z0, out int z1)
            {
                x0 = math.clamp((int)math.floor((min.x - _ox) / GridCell), 0, _nx - 1);
                x1 = math.clamp((int)math.floor((max.x - _ox) / GridCell), 0, _nx - 1);
                z0 = math.clamp((int)math.floor((min.y - _oz) / GridCell), 0, _nz - 1);
                z1 = math.clamp((int)math.floor((max.y - _oz) / GridCell), 0, _nz - 1);
            }

            public bool Overlaps(float2 min, float2 max, float gap)
            {
                if (_roads.Count == 0) return false;
                int stamp = NextStamp();
                CellRange(min, max, out int x0, out int x1, out int z0, out int z1);
                for (int z = z0; z <= z1; z++)
                    for (int x = x0; x <= x1; x++)
                    {
                        var list = _cells[z * _nx + x];
                        if (list == null) continue;
                        for (int q = 0; q < list.Count; q++)
                        {
                            int i = list[q];
                            if (_seen[i] == stamp) continue;
                            _seen[i] = stamp;
                            var e = _roads[i];
                            if (Out.SegmentRectDistance(e.A.xz, e.D.xz, min, max) < math.max(e.Width * 0.5f, 2f) + gap) return true;
                        }
                    }
                return false;
            }

            public void Query(float2 min, float2 max, float gap, List<int> hits)
            {
                hits.Clear();
                if (_roads.Count == 0) return;
                int stamp = NextStamp();
                CellRange(min, max, out int x0, out int x1, out int z0, out int z1);
                for (int z = z0; z <= z1; z++)
                    for (int x = x0; x <= x1; x++)
                    {
                        var list = _cells[z * _nx + x];
                        if (list == null) continue;
                        for (int q = 0; q < list.Count; q++)
                        {
                            int i = list[q];
                            if (_seen[i] == stamp) continue;
                            _seen[i] = stamp;
                            var e = _roads[i];
                            if (Out.SegmentRectDistance(e.A.xz, e.D.xz, min, max) < math.max(e.Width * 0.5f, 2f) + gap) hits.Add(i);
                        }
                    }
            }
        }

        private static readonly ConditionalWeakTable<CityLayout, RoadIndex> RoadIndexes = new ConditionalWeakTable<CityLayout, RoadIndex>();

        private static RoadIndex IndexOf(CityLayout layout) => RoadIndexes.GetValue(layout, l => new RoadIndex(l));

        /// <summary>Fast road-overlap test for a layout (uses the cached spatial road index).</summary>
        public static bool OverlapsRoad(CityLayout layout, float2 min, float2 max, float gap)
        {
            if (layout?.Roads == null || layout.Roads.Count == 0) return false;
            return IndexOf(layout).Overlaps(min, max, gap);
        }

        /// <summary>Per block: the planned roads close enough to touch a building lot inside it.</summary>
        public static List<CityRoadEdge>[] RoadsNearBlocks(CityLayout layout)
        {
            if (layout?.Blocks == null) return Array.Empty<List<CityRoadEdge>>();
            var result = new List<CityRoadEdge>[layout.Blocks.Count];
            for (int i = 0; i < result.Length; i++) result[i] = new List<CityRoadEdge>();
            if (layout.Roads == null || layout.Roads.Count == 0) return result;
            var idx = IndexOf(layout);
            var hits = new List<int>();
            foreach (var b in layout.Blocks)
            {
                float2 hs = b.Size * 0.5f;
                idx.Query(b.Center - hs, b.Center + hs, 2.5f, hits);
                if (hits.Count == 0) continue;
                hits.Sort();
                foreach (int i in hits) result[b.Index].Add(layout.Roads[i]);
            }
            return result;
        }

        /// <summary>Blocks crossed by a connector / highway / free road cannot host a side building.</summary>
        public static bool[] BlockedBlocksByNonGridRoads(CityLayout layout)
        {
            if (layout?.Blocks == null) return Array.Empty<bool>();
            var blocked = new bool[layout.Blocks.Count];
            if (layout.Roads == null || layout.Roads.Count == 0) return blocked;
            var idx = IndexOf(layout);
            var hits = new List<int>();
            foreach (var b in layout.Blocks)
            {
                float2 hs = b.Size * 0.5f;
                idx.Query(b.Center - hs, b.Center + hs, 1f, hits);
                for (int q = 0; q < hits.Count; q++)
                {
                    if (layout.Roads[hits[q]].GridKind < 0) { blocked[b.Index] = true; break; }
                }
            }
            return blocked;
        }
    }
}
