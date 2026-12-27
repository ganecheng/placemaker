// Placemaker — small planar helpers the city planner uses to keep facilities off roads and to test
// rectangles against roads (GPL-3.0). Pure.

using System;
using System.Collections.Generic;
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

        /// <summary>Per block: the planned roads close enough to touch a building lot inside it.</summary>
        public static List<CityRoadEdge>[] RoadsNearBlocks(CityLayout layout)
        {
            if (layout?.Blocks == null) return Array.Empty<List<CityRoadEdge>>();
            var result = new List<CityRoadEdge>[layout.Blocks.Count];
            for (int i = 0; i < result.Length; i++) result[i] = new List<CityRoadEdge>();
            if (layout.Roads == null) return result;
            foreach (var e in layout.Roads)
            {
                float2 a = e.A.xz, d = e.D.xz;
                float r = math.max(e.Width * 0.5f, 2f) + 2f;
                float2 emin = math.min(a, d) - new float2(r), emax = math.max(a, d) + new float2(r);
                for (int i = 0; i < layout.Blocks.Count; i++)
                {
                    var b = layout.Blocks[i];
                    float2 hs = b.Size * 0.5f;
                    if (emin.x > b.Center.x + hs.x || emax.x < b.Center.x - hs.x
                        || emin.y > b.Center.y + hs.y || emax.y < b.Center.y - hs.y) continue;
                    if (Out.SegmentRectDistance(a, d, b.Center - hs, b.Center + hs) < r + 0.5f) result[i].Add(e);
                }
            }
            return result;
        }

        /// <summary>Blocks crossed by a connector / highway / free road cannot host a side building.</summary>
        public static bool[] BlockedBlocksByNonGridRoads(CityLayout layout)
        {
            if (layout?.Blocks == null) return Array.Empty<bool>();
            var blocked = new bool[layout.Blocks.Count];
            if (layout.Roads == null) return blocked;
            foreach (var e in layout.Roads)
            {
                if (e.GridKind >= 0) continue;
                float r = math.max(e.Width * 0.5f, 2f) + 1f;
                float2 a = e.A.xz, d = e.D.xz;
                for (int i = 0; i < layout.Blocks.Count; i++)
                {
                    if (blocked[i]) continue;
                    var b = layout.Blocks[i];
                    float2 hs = b.Size * 0.5f;
                    if (Out.SegmentRectDistance(a, d, b.Center - hs, b.Center + hs) < r) blocked[i] = true;
                }
            }
            return blocked;
        }
    }
}
