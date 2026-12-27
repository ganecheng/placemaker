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
        /// <summary>(V10) Overhead power lines, underground pipes and invisible markers: a road may pass under / over them at grade.</summary>
        public bool PassUnder;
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
        /// <summary>(V11) Water surface velocity (world xz, m/s) per node from the game water flow; zero when not captured.</summary>
        public float[] FlowX = Array.Empty<float>();
        public float[] FlowZ = Array.Empty<float>();

        public List<CitySiteNet> Nets = new List<CitySiteNet>();
        public List<CitySiteQuad> Obstacles = new List<CitySiteQuad>();
        public List<CityGate> Gates = new List<CityGate>();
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
                FlowX = new float[nx * nz], FlowZ = new float[nx * nz],
            };
        }

        public void SetHeight(int i, int j, float h) => Height[j * NX + i] = h;
        public void SetWater(int i, int j, float depth) => Water[j * NX + i] = depth;
        public void SetGround(int i, int j, float amount) => Ground[j * NX + i] = amount;
        public void SetFlow(int i, int j, float2 v)
        {
            if (FlowX.Length != Ground.Length) { FlowX = new float[NX * NZ]; FlowZ = new float[NX * NZ]; }
            FlowX[j * NX + i] = v.x;
            FlowZ[j * NX + i] = v.y;
        }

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
        /// <summary>(V11) Water flow velocity at p (world xz); zero when the capture had no flow data.</summary>
        public float2 FlowAt(float2 p)
        {
            if (FlowX == null || FlowZ == null || FlowX.Length == 0) return float2.zero;
            return new float2(Bilinear(FlowX, NX, NZ, Cell, Min, p), Bilinear(FlowZ, NX, NZ, Cell, Min, p));
        }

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
        private byte[] _segKind;     // 0 = hard net, 1 = pass-under (power line / pipe / marker), 2 = road / rail (tunnel under)
        private bool[] _segRail;
        private int[] _segStamp;
        private int _stamp;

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
            var segKind = new List<byte>();
            var segRail = new List<bool>();
            foreach (var net in Nets)
            {
                float len = math.distance(net.A.xz, net.D.xz);
                int steps = math.clamp((int)math.ceil(len / 14f), 2, 24);
                float half = math.max(net.Width * 0.5f, 2f);
                byte kind = net.PassUnder ? (byte)1 : ((net.IsRoad || net.IsTrainTrack) ? (byte)2 : (byte)0);
                float2 prev = Bezier(net.A, net.B, net.C, net.D, 0f);
                for (int k = 1; k <= steps; k++)
                {
                    float2 cur = Bezier(net.A, net.B, net.C, net.D, k / (float)steps);
                    if (math.distancesq(prev, cur) > 1e-4f)
                    {
                        int si = segA.Count;
                        segA.Add(prev); segB.Add(cur); segHalf.Add(half); segKind.Add(kind); segRail.Add(net.IsTrainTrack);
                        InsertSegment(_netBuckets, prev, cur, half + IndexMargin, si);
                    }
                    prev = cur;
                }
            }
            _segA = segA.ToArray(); _segB = segB.ToArray(); _segHalf = segHalf.ToArray(); _segKind = segKind.ToArray();
            _segRail = segRail.ToArray();
            _segStamp = new int[segA.Count];
            _stamp = 0;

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
        public bool Occupied(float2 p, float radius) => OccupiedMask(p, radius, 0xFF);

        /// <summary>(V10) Obstacles and nets a road cannot pass under or through (skips power lines, pipes and route markers).</summary>
        public bool HardOccupied(float2 p, float radius) => OccupiedMask(p, radius, 1 << 0);

        /// <summary>(V10) What a road junction / node must stay clear of: hard obstacles plus at-grade roads and rail tracks; overhead lines and pipes are fine.</summary>
        public bool NodeOccupied(float2 p, float radius) => OccupiedMask(p, radius, (1 << 0) | (1 << 2));

        /// <summary>(V10) Road occupancy: obstacles and hard nets always; existing roads / rail tracks unless the road is inside a tunnel piece; overhead lines and pipes never.</summary>
        public bool RoadOccupied(float2 p, float radius, bool inTunnel) => OccupiedMask(p, radius, (byte)((1 << 0) | (inTunnel ? 0 : (1 << 2))));

        private bool OccupiedMask(float2 p, float radius, byte mask)
        {
            if (Nets.Count == 0 && Obstacles.Count == 0) return false;
            EnsureIndex();
            if (radius > IndexMargin) return ScanOccupied(p, radius, mask);
            int bx = BucketX(p.x), bz = BucketZ(p.y);
            var nb = _netBuckets[bz * _bnx + bx];
            if (nb != null)
                foreach (int si in nb)
                    if ((mask & (1 << _segKind[si])) != 0 && DistancePointSegment(p, _segA[si], _segB[si]) <= _segHalf[si] + radius) return true;
            var ob = _obsBuckets[bz * _bnx + bx];
            if (ob != null)
                foreach (int q in ob)
                    if (DistancePointQuad(p, Obstacles[q]) <= radius) return true;
            return false;
        }

        private bool ScanOccupied(float2 p, float radius, byte mask)
        {
            for (int si = 0; si < _segA.Length; si++)
                if ((mask & (1 << _segKind[si])) != 0 && DistancePointSegment(p, _segA[si], _segB[si]) <= _segHalf[si] + radius) return true;
            foreach (var q in Obstacles)
                if (DistancePointQuad(p, q) <= radius) return true;
            return false;
        }

        /// <summary>(V10) Where a straight road edge crosses an existing road / rail track (or runs alongside it).</summary>
        public struct NetCrossing
        {
            /// <summary>Station along the road edge from a, in metres.</summary>
            public float S;
            /// <summary>Sine of the crossing angle, clamped to 0.05..1 (small = near parallel / overlap).</summary>
            public float Sin;
            /// <summary>Half-width of the crossed corridor in metres (existing net half width + clearance).</summary>
            public float Half;
            /// <summary>True when the crossed net is a rail track (its tunnel cover can be lower than a road's).</summary>
            public bool Rail;
        }

        /// <summary>
        /// (V10) Collect the existing roads and rail tracks a straight road edge has to dive under (the game
        /// keeps them at grade). Overhead power lines, underground pipes and markers are ignored. A near-parallel
        /// overlap within the combined corridor is reported with a very small sine so the tunnel builder rejects
        /// the edge instead of building a road along the track.
        /// </summary>
        public void CollectTunnelCrossings(float2 a, float2 b, float edgeHalf, float pad, List<NetCrossing> into)
        {
            if (into == null || Nets.Count == 0) return;
            EnsureIndex();
            float2 ab = b - a;
            float abLen = math.length(ab);
            if (abLen < 1e-3f) return;
            float reach = edgeHalf + pad + 56f;   // broad phase: net half widths + IndexMargin
            int x0 = BucketX(math.min(a.x, b.x) - reach), x1 = BucketX(math.max(a.x, b.x) + reach);
            int z0 = BucketZ(math.min(a.y, b.y) - reach), z1 = BucketZ(math.max(a.y, b.y) + reach);
            int stamp = ++_stamp;
            if (stamp <= 0) { Array.Clear(_segStamp, 0, _segStamp.Length); stamp = _stamp = 1; }
            for (int z = z0; z <= z1; z++)
                for (int x = x0; x <= x1; x++)
                {
                    var list = _netBuckets[z * _bnx + x];
                    if (list == null) continue;
                    for (int k = 0; k < list.Count; k++)
                    {
                        int si = list[k];
                        if (_segKind[si] != 2 || _segStamp[si] == stamp) continue;
                        _segStamp[si] = stamp;
                        float2 c = _segA[si], d = _segB[si];
                        float2 cd = d - c;
                        float cdLen2 = math.lengthsq(cd);
                        if (cdLen2 < 1e-8f) continue;
                        float cdLen = math.sqrt(cdLen2);
                        float den = ab.x * cd.y - ab.y * cd.x;
                        float sin = math.abs(den) / math.max(1e-6f, abLen * cdLen);
                        float2 ca = c - a;
                        float t, dist;
                        if (math.abs(den) > 1e-5f * abLen * cdLen)
                        {
                            t = (ca.x * cd.y - ca.y * cd.x) / den;
                            float u = (ca.x * ab.y - ca.y * ab.x) / den;
                            if (t >= -0.02f && t <= 1.02f && u >= -0.02f && u <= 1.02f)
                            {
                                t = math.clamp(t, 0f, 1f);
                                dist = 0f;
                            }
                            else
                            {
                                ClosestSegments(a, b, ab, c, d, cd, cdLen2, out t, out dist);
                            }
                        }
                        else
                        {
                            ClosestSegments(a, b, ab, c, d, cd, cdLen2, out t, out dist);
                        }
                        float half = _segHalf[si];
                        if (dist > half + edgeHalf + pad + 0.05f) continue;
                        into.Add(new NetCrossing { S = t * abLen, Sin = math.clamp(sin, 0.05f, 1f), Half = half + pad, Rail = _segRail[si] });
                    }
                }
        }

        private static void ClosestSegments(float2 a, float2 b, float2 ab, float2 c, float2 d, float2 cd, float cdLen2, out float tEdge, out float dist)
        {
            float abLen2 = math.max(1e-8f, math.lengthsq(ab));
            float2 p = a + ab * math.clamp(math.dot(c - a, ab) / abLen2, 0f, 1f);
            tEdge = math.clamp(math.dot(p - a, ab) / abLen2, 0f, 1f);
            dist = math.distance(p, c);
            p = a + ab * math.clamp(math.dot(d - a, ab) / abLen2, 0f, 1f);
            float td = math.clamp(math.dot(p - a, ab) / abLen2, 0f, 1f);
            float dd = math.distance(p, d);
            if (dd < dist) { dist = dd; tEdge = td; }
            float ua = math.clamp(math.dot(a - c, cd) / cdLen2, 0f, 1f);
            float da = math.distance(a, c + cd * ua);
            if (da < dist) { dist = da; tEdge = 0f; }
            float ub = math.clamp(math.dot(b - c, cd) / cdLen2, 0f, 1f);
            float db = math.distance(b, c + cd * ub);
            if (db < dist) { dist = db; tEdge = 1f; }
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
