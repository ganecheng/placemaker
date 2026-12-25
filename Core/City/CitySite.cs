// Placemaker — City mode: the site snapshot the city-scale planner reads (GPL-3.0).
//
// Everything here is plain data and pure math (Unity.Mathematics only): Game/City/CitySiteCapture
// copies the terrain height grid, water depths, existing nets, building footprints and outside road
// connections into a CitySite on the main thread; Core/City/CityLayout then plans on a worker thread.

using System;
using System.Collections.Generic;
using Unity.Mathematics;

namespace Placemaker.Core.City
{
    /// <summary>An outside road connection: where a highway leaves the map, and the existing net edge to attach to.</summary>
    public sealed class CityGate
    {
        public string Name = "";
        public float2 Point;
        /// <summary>Packed entity id (EntityIds / NetRefs) of the existing outside-connection edge or node; -1 = none found.</summary>
        public long AttachId = -1;
        public bool HasAttach => AttachId >= 0;
    }

    /// <summary>(V8) An outside train / power connection: the connection object and the existing external
    /// net it belongs to (captured in the game layer).</summary>
    public sealed class CityOutsideNet
    {
        /// <summary>"rail" or "power".</summary>
        public string Kind = "";
        /// <summary>True when the map has an outside connection object of this kind.</summary>
        public bool Present;
        public string Name = "";
        /// <summary>Outside connection object position.</summary>
        public float2 Point;
        /// <summary>Inland endpoint of the existing external edge (rail track / high-voltage line).</summary>
        public float2 InlandPoint;
        /// <summary>(V8) unit direction pointing from the existing edge's inland endpoint further into the map.</summary>
        public float2 InlandTangent;
        public float Width;
        /// <summary>Packed entity id of that existing edge; -1 = not found.</summary>
        public long AttachId = -1;
        public string NetPrefab = "";
        public bool Found => AttachId >= 0;
    }

    /// <summary>An existing net edge near the site (road, path, track): its cubic curve and full width.</summary>
    public struct CitySiteNet
    {
        public long Id;
        public float3 A, B, C, D;
        public float Width;
        public bool IsRoad;
        public bool IsOneWay;
        public bool IsTrainTrack;
        public bool IsPowerLine;
        public bool IsMarker;
        /// <summary>(V8) packed start / end node entity ids of the existing edge (existing road network connectivity).</summary>
        public long StartNodeId, EndNodeId;
        /// <summary>(V8) composition node offset: attachments closer than this to an existing edge end snap to its node.</summary>
        public float NodeOffset;
    }

    /// <summary>An existing building footprint (or lot) as an oriented quad.</summary>
    public struct CitySiteQuad
    {
        public float2 A, B, C, D;
    }

    public sealed class CitySite
    {
        public const float IndexMargin = 32f;

        public float2 Min, Max;
        /// <summary>Node grid: NX × NZ nodes, node (i, j) at Min + (i·Cell, j·Cell).</summary>
        public int NX, NZ;
        public float Cell;
        public float[] Height = Array.Empty<float>();
        public float[] Water = Array.Empty<float>();
        /// <summary>V4: groundwater amount per node (game GroundWater.m_Amount, 0..10000; 0 = none).</summary>
        public float[] Ground = Array.Empty<float>();

        public List<CitySiteNet> Nets = new List<CitySiteNet>();
        public List<CitySiteQuad> Obstacles = new List<CitySiteQuad>();
        public List<CityGate> Gates = new List<CityGate>();
        /// <summary>(V8) Outside rail / power connections (Present stays false on maps / scopes without them).</summary>
        public CityOutsideNet RailLink = new CityOutsideNet { Kind = "rail" };
        public CityOutsideNet PowerLink = new CityOutsideNet { Kind = "power" };
        public bool LeftHandTraffic;

        public float2 Size => Max - Min;

        public static CitySite Create(float2 min, float2 max, float cell)
        {
            cell = math.max(1f, cell);
            int nx = math.max(2, (int)math.ceil((max.x - min.x) / cell) + 1);
            int nz = math.max(2, (int)math.ceil((max.y - min.y) / cell) + 1);
            return new CitySite
            {
                Min = min, Max = max, Cell = cell, NX = nx, NZ = nz,
                Height = new float[nx * nz], Water = new float[nx * nz], Ground = new float[nx * nz],
            };
        }

        public void SetHeight(int i, int j, float h) => Height[j * NX + i] = h;
        public void SetWater(int i, int j, float depth) => Water[j * NX + i] = depth;
        public void SetGround(int i, int j, float amount) => Ground[j * NX + i] = amount;

        /// <summary>Node world position (i, j): Min + (i·Cell, j·Cell).</summary>
        public float2 NodeAt(int i, int j) => Min + new float2(i * Cell, j * Cell);

        private static float Bilinear(float[] v, int nx, int nz, float cell, float2 origin, float2 p)
        {
            float fx = math.clamp((p.x - origin.x) / cell, 0f, nx - 1.001f);
            float fz = math.clamp((p.y - origin.y) / cell, 0f, nz - 1.001f);
            int i = (int)fx, j = (int)fz;
            float tx = fx - i, tz = fz - j;
            int i1 = math.min(i + 1, nx - 1), j1 = math.min(j + 1, nz - 1);
            float a = v[j * nx + i], b = v[j * nx + i1], c = v[j1 * nx + i], d = v[j1 * nx + i1];
            return math.lerp(math.lerp(a, b, tx), math.lerp(c, d, tx), tz);
        }

        public float HeightAt(float2 p) => Bilinear(Height, NX, NZ, Cell, Min, p);
        public float WaterAt(float2 p) => Bilinear(Water, NX, NZ, Cell, Min, p);
        public float GroundwaterAt(float2 p) => Bilinear(Ground, NX, NZ, Cell, Min, p);

        /// <summary>Ground grade (rise / run) at p from a central difference one cell across.</summary>
        public float SlopeAt(float2 p)
        {
            float d = math.max(1f, Cell);
            float gx = (HeightAt(p + new float2(d, 0f)) - HeightAt(p - new float2(d, 0f))) / (2f * d);
            float gz = (HeightAt(p + new float2(0f, d)) - HeightAt(p - new float2(0f, d))) / (2f * d);
            return math.sqrt(gx * gx + gz * gz);
        }

        // ───────────────────────── occupancy index (thread-safe after first use on one worker) ─────────────────────────

        private bool _indexed;
        private float _bucket, _bMinX, _bMinZ;
        private int _bnx, _bnz;
        private List<int>[] _netBuckets, _obsBuckets;
        private float2[] _segA, _segB;
        private float[] _segHalf;

        private void EnsureIndex()
        {
            if (_indexed) return;
            _indexed = true;
            _bucket = math.max(32f, Cell * 2f);
            float2 lo = Min - new float2(IndexMargin + 8f);
            float2 hi = Max + new float2(IndexMargin + 8f);
            _bMinX = lo.x; _bMinZ = lo.y;
            _bnx = math.max(1, (int)math.ceil((hi.x - lo.x) / _bucket));
            _bnz = math.max(1, (int)math.ceil((hi.y - lo.y) / _bucket));
            _netBuckets = new List<int>[_bnx * _bnz];
            _obsBuckets = new List<int>[_bnx * _bnz];

            var segA = new List<float2>();
            var segB = new List<float2>();
            var segHalf = new List<float>();
            foreach (var net in Nets)
            {
                float len = math.distance(net.A.xz, net.D.xz);
                int steps = math.clamp((int)math.ceil(len / 14f), 2, 24);
                float half = math.max(net.Width * 0.5f, 2f);
                float2 prev = Bezier(net.A, net.B, net.C, net.D, 0f);
                for (int k = 1; k <= steps; k++)
                {
                    float2 cur = Bezier(net.A, net.B, net.C, net.D, k / (float)steps);
                    if (math.distancesq(prev, cur) > 1e-4f)
                    {
                        int si = segA.Count;
                        segA.Add(prev); segB.Add(cur); segHalf.Add(half);
                        InsertSegment(_netBuckets, prev, cur, half + IndexMargin, si);
                    }
                    prev = cur;
                }
            }
            _segA = segA.ToArray(); _segB = segB.ToArray(); _segHalf = segHalf.ToArray();

            for (int q = 0; q < Obstacles.Count; q++)
            {
                var o = Obstacles[q];
                float2 mn = math.min(math.min(o.A, o.B), math.min(o.C, o.D));
                float2 mx = math.max(math.max(o.A, o.B), math.max(o.C, o.D));
                InsertBox(_obsBuckets, mn, mx, IndexMargin, q);
            }
        }

        private static float2 Bezier(float3 a, float3 b, float3 c, float3 d, float t)
        {
            float u = 1f - t;
            float3 p = a * (u * u * u) + b * (3f * u * u * t) + c * (3f * u * t * t) + d * (t * t * t);
            return p.xz;
        }

        private void InsertSegment(List<int>[] buckets, float2 a, float2 b, float expand, int id)
            => InsertBox(buckets, math.min(a, b), math.max(a, b), expand, id);

        private void InsertBox(List<int>[] buckets, float2 mn, float2 mx, float expand, int id)
        {
            int x0 = BucketX(mn.x - expand), x1 = BucketX(mx.x + expand);
            int z0 = BucketZ(mn.y - expand), z1 = BucketZ(mx.y + expand);
            for (int z = z0; z <= z1; z++)
                for (int x = x0; x <= x1; x++)
                    (buckets[z * _bnx + x] ?? (buckets[z * _bnx + x] = new List<int>())).Add(id);
        }

        private int BucketX(float x) => math.clamp((int)math.floor((x - _bMinX) / _bucket), 0, _bnx - 1);
        private int BucketZ(float z) => math.clamp((int)math.floor((z - _bMinZ) / _bucket), 0, _bnz - 1);

        /// <summary>True when p is within <paramref name="radius"/> metres of any existing net (beyond half its width) or obstacle quad.</summary>
        public bool Occupied(float2 p, float radius)
        {
            if (Nets.Count == 0 && Obstacles.Count == 0) return false;
            EnsureIndex();
            if (radius > IndexMargin) return ScanOccupied(p, radius);
            int bx = BucketX(p.x), bz = BucketZ(p.y);
            var nb = _netBuckets[bz * _bnx + bx];
            if (nb != null)
                foreach (int si in nb)
                    if (DistancePointSegment(p, _segA[si], _segB[si]) <= _segHalf[si] + radius) return true;
            var ob = _obsBuckets[bz * _bnx + bx];
            if (ob != null)
                foreach (int q in ob)
                    if (DistancePointQuad(p, Obstacles[q]) <= radius) return true;
            return false;
        }

        private bool ScanOccupied(float2 p, float radius)
        {
            for (int si = 0; si < _segA.Length; si++)
                if (DistancePointSegment(p, _segA[si], _segB[si]) <= _segHalf[si] + radius) return true;
            foreach (var q in Obstacles)
                if (DistancePointQuad(p, q) <= radius) return true;
            return false;
        }

        private static float DistancePointSegment(float2 p, float2 a, float2 b)
        {
            float2 ab = b - a;
            float l2 = math.lengthsq(ab);
            float t = l2 > 1e-8f ? math.clamp(math.dot(p - a, ab) / l2, 0f, 1f) : 0f;
            return math.distance(p, a + ab * t);
        }

        public static bool PointInQuad(float2 p, float2 a, float2 b, float2 c, float2 d)
        {
            // Convex quad, CCW or CW: p is inside when it lies on the same side of every edge.
            float s1 = Cross(b - a, p - a), s2 = Cross(c - b, p - b), s3 = Cross(d - c, p - c), s4 = Cross(a - d, p - d);
            bool pos = s1 >= 0 && s2 >= 0 && s3 >= 0 && s4 >= 0;
            bool neg = s1 <= 0 && s2 <= 0 && s3 <= 0 && s4 <= 0;
            return pos || neg;
        }

        private static float Cross(float2 a, float2 b) => a.x * b.y - a.y * b.x;

        public static float DistancePointQuad(float2 p, CitySiteQuad q)
        {
            if (PointInQuad(p, q.A, q.B, q.C, q.D)) return 0f;
            float d = DistancePointSegment(p, q.A, q.B);
            d = math.min(d, DistancePointSegment(p, q.B, q.C));
            d = math.min(d, DistancePointSegment(p, q.C, q.D));
            d = math.min(d, DistancePointSegment(p, q.D, q.A));
            return d;
        }
    }
}
