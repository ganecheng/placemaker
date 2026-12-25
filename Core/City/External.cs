// Placemaker — City mode (V8): edge margin and outside connections (rail + high-voltage power).
//
// For a whole-map plan the site capture carries the map's outside rail connection and outside power
// connection. This pure Core planner picks a station / transformer site inside the inner buildable
// rectangle (the map minus the edge margin), facing a kept city road, then routes a dedicated
// connecting track / high-voltage line from the captured external edge to the station's own track
// marker / the transformer's high-voltage marker. Anything the route crosses is carved out of the
// planned grid first (never the station's / transformer's own frontage road), so the shared
// "no overlap / no invalid shape" validation can stay at zero.

using System;
using System.Collections.Generic;
using System.Threading;
using Unity.Mathematics;

namespace Placemaker.Core.City
{
    public enum CityExternalKind
    {
        Rail = 0,
        Power = 1,
    }

    public enum CityExternalBuildingKind
    {
        TrainStation = 0,
        Transformer = 1,
    }

    /// <summary>External building prefab geometry: lot in 4 m cells, station track marker endpoints or
    /// transformer high-voltage marker, in the prefab's local frame (origin = lot back-edge centre, +z to the road).</summary>
    public sealed class CityExternalBuildingSpec
    {
        public string Prefab = "";
        public string[] Fallbacks = Array.Empty<string>();
        public int LotX, LotY;
        /// <summary>Station track marker segment in local metres (a = one end, d = the other).</summary>
        public float2 TrackLocalA, TrackLocalD;
        /// <summary>Half width of the station track marker corridor (m).</summary>
        public float TrackHalfWidth = 6f;
        /// <summary>Transformer high-voltage marker local point.</summary>
        public float2 MarkerLocal;
        public float MarkerRadius = 2f;

        public static CityExternalBuildingSpec DefaultTrainStation() => new CityExternalBuildingSpec
        {
            Prefab = "TrainStation02",
            Fallbacks = new[] { "TrainStation03", "TrainStation01" },
            LotX = 25, LotY = 4,
            TrackLocalA = new float2(-106f, -4f),
            TrackLocalD = new float2(106f, -4f),
            TrackHalfWidth = 6f,
        };

        public static CityExternalBuildingSpec DefaultTransformer() => new CityExternalBuildingSpec
        {
            Prefab = "TransformerStation02",
            Fallbacks = new[] { "TransformerStation01" },
            LotX = 3, LotY = 4,
            MarkerLocal = new float2(0f, -16f),
            MarkerRadius = 2f,
        };
    }

    /// <summary>An axis-aligned rectangle occupied by a V8 external object (lot, track marker, power line corridor).</summary>
    public sealed class CityExternalBox
    {
        public float2 Min, Max;
        public string Label = "";
    }

    public sealed class CityExternalBuilding
    {
        public int Index;
        public CityExternalBuildingKind Kind;
        public string Prefab = "";
        /// <summary>Building transform origin (lot back-edge centre), y = terrain height.</summary>
        public float3 Position;
        public float Yaw;
        /// <summary>Lot rectangle (axis-aligned; all external buildings face grid roads).</summary>
        public float2 Min, Max;
        /// <summary>Station track marker world endpoints (zero for a transformer).</summary>
        public float2 TrackA, TrackB;
        /// <summary>Transformer high-voltage marker world point (zero for a station).</summary>
        public float2 MarkerPoint;
        public int Block = -1, Chunk = -1;
        /// <summary>Frontage road the building faces (kept; never carved by its own link).</summary>
        public CityRoadEdge Frontage;
        public bool InsideMargin;
    }

    public sealed class CityExternalNet
    {
        public CityExternalKind Kind;
        public float3 A, B, C, D;
        public string Asset = "";
        public string[] Fallbacks = Array.Empty<string>();
        /// <summary>AssetCategory used to resolve the prefab (net.rail / net.power).</summary>
        public string Category = "";
        public long StartAttach = -1;
        /// <summary>-2 on the last segment: attach to the spawned station track / transformer HV marker when built.</summary>
        public long EndAttach = -1;
        public const long AttachToBuilding = -2;
        public float HalfWidth = 5f;
        public float LengthM;
        public float2 Min, Max;
    }

    public sealed class CityExternalLink
    {
        public string Kind = "";
        public bool Present, Connected;
        public string Name = "";
        public long AttachId = -1;
        public float2 ConnectionPoint, InlandPoint, TargetPoint;
        public float2 InlandTangent;
        public float Width;
        /// <summary>Attach junction stub length skipped by the existing-object occupancy check.</summary>
        public float StartSkip;
        public float LengthM;
        public string Note = "";
    }

    public sealed class CityExternals
    {
        public CityExternalLink Rail = new CityExternalLink { Kind = "rail" };
        public CityExternalLink Power = new CityExternalLink { Kind = "power" };
        public List<CityExternalBuilding> Buildings = new List<CityExternalBuilding>();
        public List<CityExternalNet> Nets = new List<CityExternalNet>();
        /// <summary>Blocks touched by an external lot / track / route; LandUse keeps them unzoned and
        /// utilities / services / amenities leave them alone.</summary>
        public HashSet<int> ClaimedBlocks = new HashSet<int>();
        /// <summary>Footprint boxes of external buildings, track markers, HV markers and link corridors.</summary>
        public List<CityExternalBox> Boxes = new List<CityExternalBox>();
        public string Note = "";

        public bool Blocked(float2 min, float2 max, float gap = 0.5f)
        {
            for (int i = 0; i < Boxes.Count; i++)
            {
                var b = Boxes[i];
                if (Out.Overlap(min, max, b.Min, b.Max, -gap)) return true;
            }
            return false;
        }
    }

    /// <summary>Small 2D geometry helpers shared by the external planner and the validation baseline.</summary>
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
                // collinear: check bounding-box overlap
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

        /// <summary>Distance between a segment and an axis-aligned rectangle (0 when they touch / intersect).</summary>
        public static float SegmentRectDistance(float2 a, float2 b, float2 min, float2 max)
        {
            if (PointInRect(a, min, max) || PointInRect(b, min, max)) return 0f;
            // Liang-Barsky clipping against the rectangle
            float dx = b.x - a.x, dy = b.y - a.y;
            float t0 = 0f, t1 = 1f;
            if (!Clip(-dx, a.x - min.x, ref t0, ref t1) || !Clip(dx, max.x - a.x, ref t0, ref t1)
                || !Clip(-dy, a.y - min.y, ref t0, ref t1) || !Clip(dy, max.y - a.y, ref t0, ref t1))
            {
                // no intersection: distance from endpoints to rectangle and rectangle corners to segment
                float best = PointRectDistance(a, min, max);
                best = math.min(best, PointRectDistance(b, min, max));
                float2 c0 = new float2(min.x, min.y), c1 = new float2(max.x, min.y), c2 = new float2(max.x, max.y), c3 = new float2(min.x, max.y);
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

        public static float PointRectDistance(float2 p, float2 min, float2 max)
        {
            float dx = math.max(0f, math.max(min.x - p.x, p.x - max.x));
            float dz = math.max(0f, math.max(min.y - p.y, p.y - max.y));
            return math.sqrt(dx * dx + dz * dz);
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

    public static class External
    {
        public const string RailAsset = "Double Train Track";
        public const string RailCategory = "net.rail";
        public const string PowerAsset = "High-voltage Line";
        public const string PowerCategory = "net.power";
        private const float MaxRoutePieceM = 80f;

        private sealed class Index
        {
            public float2 Min, Max;
            public float Bucket = 80f;
            public int Nx, Nz;
            public List<int>[] Roads, Blocks;
            public float2[] BlockMin, BlockMax;
        }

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

        /// <summary>Per block: the planned roads close enough to touch a building lot inside it (its 4 side
        /// roads, adjacent-row road ends at corners and any crossing free road).</summary>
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

        /// <summary>Blocks crossed by a connector / highway / free road cannot host a side building
        /// (grid road sides are handled by the block margins themselves). Computed once per plan.</summary>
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

        public static void Apply(CityLayout layout, CancellationToken cancel = default)
        {
            if (layout == null) return;
            var ext = layout.External ?? (layout.External = new CityExternals());
            ext.Rail = new CityExternalLink { Kind = "rail" };
            ext.Power = new CityExternalLink { Kind = "power" };
            ext.Buildings.Clear();
            ext.Nets.Clear();
            ext.ClaimedBlocks.Clear();
            ext.Boxes.Clear();
            ext.Note = "";

            var site = layout.Site;
            if (site == null) return;
            var rail = site.RailLink;
            var power = site.PowerLink;
            ext.Rail.Present = rail != null && (rail.Present || rail.Found);
            ext.Power.Present = power != null && (power.Present || power.Found);
            if (ext.Rail.Present)
            {
                CopyLink(rail, ext.Rail);
                if (!planLink(layout, ext, CityExternalKind.Rail, layout.Settings.TrainStation, ext.Rail, cancel))
                    ext.Rail.Note = string.IsNullOrEmpty(ext.Rail.Note) ? "no free station site / route" : ext.Rail.Note;
            }
            if (ext.Power.Present)
            {
                CopyLink(power, ext.Power);
                if (!planLink(layout, ext, CityExternalKind.Power, layout.Settings.Transformer, ext.Power, cancel))
                    ext.Power.Note = string.IsNullOrEmpty(ext.Power.Note) ? "no free transformer site / route" : ext.Power.Note;
            }

            layout.Stats.RailPresent = ext.Rail.Present;
            layout.Stats.RailLinked = ext.Rail.Connected;
            layout.Stats.PowerPresent = ext.Power.Present;
            layout.Stats.PowerLinked = ext.Power.Connected;
            layout.Stats.RailLinkM = ext.Rail.Connected ? ext.Rail.LengthM : 0f;
            layout.Stats.PowerLinkM = ext.Power.Connected ? ext.Power.LengthM : 0f;
            foreach (var b in ext.Buildings)
            {
                var c = (b.Min + b.Max) * 0.5f;
                if (b.Kind == CityExternalBuildingKind.TrainStation) { layout.Stats.RailStationX = c.x; layout.Stats.RailStationY = c.y; }
                else { layout.Stats.PowerStationX = c.x; layout.Stats.PowerStationY = c.y; }
            }
            layout.Stats.ExternalBuildings = ext.Buildings.Count;
            layout.Stats.ExternalNets = ext.Nets.Count;
        }

        private static void CopyLink(CityOutsideNet src, CityExternalLink dst)
        {
            dst.Name = src.Name ?? "";
            dst.AttachId = src.AttachId;
            dst.ConnectionPoint = src.Point;
            dst.InlandPoint = src.Found ? src.InlandPoint : src.Point;
            dst.InlandTangent = src.InlandTangent;
            dst.Width = src.Width;
        }

        private static bool planLink(CityLayout layout, CityExternals ext, CityExternalKind kind, CityExternalBuildingSpec spec, CityExternalLink link, CancellationToken cancel)
        {
            if (spec == null || string.IsNullOrEmpty(spec.Prefab) || spec.LotX <= 0 || spec.LotY <= 0)
            {
                link.Note = "missing external prefab spec";
                return false;
            }
            if (link.AttachId < 0)
            {
                link.Note = "outside connection edge not captured";
                return false;
            }
            var site = layout.Site;
            var settings = layout.Settings;
            if (site == null) return false;
            float2 innerMin = layout.BuildMin, innerMax = layout.BuildMax;
            float2 target = link.InlandPoint;
            if (!float.IsFinite(target.x) || !float.IsFinite(target.y)) target = link.ConnectionPoint;

            var idx = BuildIndex(layout);
            var roads = new List<CityRoadEdge>();
            foreach (var e in layout.Roads)
            {
                if (e.Class == CityRoadClass.Highway || e.GridKind < 0) continue;
                roads.Add(e);
            }
            // (V8) the map's existing rail / high-voltage network is the outside network we branch from;
            // prefer frontage roads near it so the new spur is short (and does not need bridges / water
            // crossings on island maps).
            var netNear = new Dictionary<CityRoadEdge, float>(roads.Count);
            foreach (var e in roads)
            {
                var h = NearestNet(site, kind, e.Mid);
                netNear[e] = h != null ? h.Distance : math.distance(e.Mid, target) + 5000f;
            }
            roads.Sort((a, b) =>
            {
                int c = netNear[a].CompareTo(netNear[b]);
                if (c == 0) c = math.distancesq(a.Mid, target).CompareTo(math.distancesq(b.Mid, target));
                return c != 0 ? c : a.Index.CompareTo(b.Index);
            });

            float lotW = spec.LotX * 4f, lotD = spec.LotY * 4f;
            float routeHalf = kind == CityExternalKind.Rail ? math.max(6f, spec.TrackHalfWidth) : 1f;
            float trackHalf = kind == CityExternalKind.Rail ? math.max(3f, spec.TrackHalfWidth) : math.max(1f, spec.MarkerRadius);
            RailPathGrid railGrid = BuildRailPathGrid(layout, routeHalf, kind == CityExternalKind.Rail ? layout.Settings.RailMaxGrade : 0.8f);

            Candidate best = null;
            int evaluated = 0, triedRoutes = 0;
            int maxEdges = kind == CityExternalKind.Power ? 160 : 160;
            int maxRouteTries = kind == CityExternalKind.Power ? 200 : 160;
            int bestEdge = -1;
            int failGeom = 0, failTerrain = 0, failSite = 0, failRoad = 0, failBlock = 0, failRoute = 0;
            var failReasons = new Dictionary<string, int>();
            string routeSample = "";
            bool haveProbe = false;
            float2 probeFrom = default, probeTo = default;
            foreach (var road in roads)
            {
                if (evaluated >= maxEdges || triedRoutes > maxRouteTries) break;
                if (best != null && evaluated - bestEdge >= 28) break;
                cancel.ThrowIfCancellationRequested();
                evaluated++;
                var p0 = road.A.xz;
                var p1 = road.D.xz;
                bool horizontal = math.abs(p1.x - p0.x) >= math.abs(p1.y - p0.y);
                float len = horizontal ? math.abs(p1.x - p0.x) : math.abs(p1.y - p0.y);
                if (len < 24f) continue;
                float a0 = horizontal ? math.min(p0.x, p1.x) : math.min(p0.y, p1.y);
                float a1 = horizontal ? math.max(p0.x, p1.x) : math.max(p0.y, p1.y);
                float mid = (a0 + a1) * 0.5f;
                float hw = math.max(road.Width * 0.5f, 3f);
                float gap = hw + math.max(0f, settings.UtilityMargin);
                float[] shifts = { 0f, len * 0.5f, -len * 0.5f, len * 0.25f, -len * 0.25f };
                foreach (float shift in shifts)
                {
                    float along = mid + shift;
                    foreach (int side in new[] { -1, 1 })
                    {
                        if (!TryCandidateGeometry(layout, ext, idx, kind, spec, road, horizontal, side, along, gap, lotW, lotD, out var cand))
                        { failGeom++; continue; }
                        if (cand.FootMin.x < innerMin.x - 0.05f || cand.FootMin.y < innerMin.y - 0.05f
                            || cand.FootMax.x > innerMax.x + 0.05f || cand.FootMax.y > innerMax.y + 0.05f) { failGeom++; continue; }
                        if (!TerrainOk(layout, cand, kind, spec)) { failTerrain++; continue; }
                        if (!SiteFree(layout, cand, kind, spec)) { failSite++; continue; }
                        if (FootprintHitsRoad(layout, idx, cand, road)) { failRoad++; continue; }
                        if (FootprintBlocked(ext, cand)) { failBlock++; continue; }

                        // connect to the nearest point on the map's existing rail / HV network, then route
                        // that short spur to the station track endpoint / transformer marker.
                        var attachPts = kind == CityExternalKind.Rail
                            ? new[] { cand.TrackA, cand.TrackB }
                            : new[] { cand.MarkerPoint };
                        bool Accept(NetHit hit, float2 end, Route route, float startSkip)
                        {
                            if (kind == CityExternalKind.Rail)
                            {
                                // a spur shorter than this puts the existing rail node and the station track
                                // node on top of each other; the game then flags the overlapping rail pieces
                                if (route.Length < 17f)
                                {
                                    failRoute++;
                                    Bump(failReasons, "short");
                                    return false;
                                }
                                float endY = StationTrackY(site, cand.Building);
                                float dh = math.abs(hit.Y - endY);
                                float maxGrade = math.clamp(settings.RailMaxGrade, 0.015f, 0.18f);
                                // Existing track may be on an embankment or bridge; a high attach point is fine as
                                // long as the gentle spur grade below can climb to it. Only an underground
                                // (tunnel) hit cannot be joined by a surface track.
                                float below = site.HeightAt(hit.Point) - hit.Y;
                                if (below > 4f)
                                {
                                    failRoute++;
                                    Bump(failReasons, "railbelow");
                                    if (routeSample == "")
                                        routeSample = $" firstfail at ({end.x:F0},{end.y:F0}) from ({hit.Point.x:F0},{hit.Point.y:F0}) [railbelow {below:F1} m]";
                                    return false;
                                }
                                if (dh > 0.35f + route.Length * maxGrade)
                                {
                                    failRoute++;
                                    Bump(failReasons, "railheight");
                                    if (routeSample == "")
                                        routeSample = $" firstfail at ({end.x:F0},{end.y:F0}) from ({hit.Point.x:F0},{hit.Point.y:F0}) [railheight {dh:F1} m over {route.Length:F0} m]";
                                    return false;
                                }
                                if (MaxRouteTerrainGrade(layout, route.Points, maxGrade) > maxGrade)
                                {
                                    failRoute++;
                                    Bump(failReasons, "railgrade");
                                    if (routeSample == "")
                                        routeSample = $" firstfail at ({end.x:F0},{end.y:F0}) from ({hit.Point.x:F0},{hit.Point.y:F0}) [railgrade]";
                                    return false;
                                }
                                float clear = MinNetClearance(site, kind, route.Points, hit.Point, end);
                                if (route.Length > 60f && clear < 12f)
                                {
                                    failRoute++;
                                    Bump(failReasons, "railnear");
                                    if (routeSample == "")
                                        routeSample = $" firstfail at ({end.x:F0},{end.y:F0}) from ({hit.Point.x:F0},{hit.Point.y:F0}) [railnear {clear:F1} m]";
                                    return false;
                                }
                            }
                            float score = netNear[road] * 0.35f
                                + route.Length
                                + route.Crossed.Count * 350f
                                + cand.BlockHits * 1200f
                                + route.Blocks.Count * 450f
                                + (route.Waypoint ? 150f : 0f);
                            if (route.MaxSlope > 0.08f) score += (route.MaxSlope - 0.08f) * 8000f;
                            if (best == null || score < best.Score)
                            {
                                cand.Route = route;
                                cand.Target = end;
                                cand.AttachId = hit.Id;
                                cand.AttachPoint = hit.Point;
                                cand.AttachTangent = hit.Tangent;
                                cand.AttachY = hit.Y;
                                cand.AttachWidth = hit.Width;
                                cand.StartSkip = startSkip;
                                cand.Score = score;
                                best = cand;
                                bestEdge = evaluated;
                            }
                            return true;
                        }

                        var hits = new NetHit[attachPts.Length];
                        for (int ai = 0; ai < attachPts.Length; ai++)
                            hits[ai] = NearestNet(site, kind, attachPts[ai]) ?? FallbackHit(link, attachPts[ai]);
                        if (hits.Length == 2 && hits[1].Distance < hits[0].Distance)
                        {
                            var tmpP = attachPts[0]; attachPts[0] = attachPts[1]; attachPts[1] = tmpP;
                            var tmpH = hits[0]; hits[0] = hits[1]; hits[1] = tmpH;
                        }
                        // skip station sites that sit on an island / slope basin with no dry slope-feasible
                        // land route to the rail network at all; they must not eat the routing budget
                        if (kind == CityExternalKind.Rail && railGrid != null
                            && !railGrid.CanReachRail(cand.TrackA) && !railGrid.CanReachRail(cand.TrackB))
                        {
                            Bump(failReasons, "region");
                            continue;
                        }
                        float2 endTangent = float2.zero;
                        for (int ai = 0; ai < attachPts.Length; ai++)
                        {
                            var end = attachPts[ai];
                            var hit = hits[ai];
                            cancel.ThrowIfCancellationRequested();
                            if (++triedRoutes > maxRouteTries) break;
                            if (kind == CityExternalKind.Rail)
                            {
                                float2 otherEnd = math.distancesq(end, cand.TrackA) < math.distancesq(end, cand.TrackB) ? cand.TrackB : cand.TrackA;
                                endTangent = math.lengthsq(otherEnd - end) > 1e-4f ? math.normalize(otherEnd - end) : float2.zero;
                                // reverse A*: from the station track end to the nearest reachable existing rail point
                                if (railGrid != null)
                                {
                                    if (railGrid.TryPathToRail(layout, road, cand, end, out var rpts, out var rhit, out string rvFail))
                                    {
                                        float rskip = math.clamp(rhit.Width * 0.5f + 20f, 14f, 90f);
                                        if (!haveProbe) { haveProbe = true; probeFrom = rhit.Point; probeTo = end; }
                                        if (EvalRoute(layout, ext, idx, kind, spec, road, rpts, cand, routeHalf, rskip, true, out var rroute, out string rf))
                                        {
                                            if (Accept(rhit, end, rroute, rskip)) break;
                                        }
                                        else
                                        {
                                            failRoute++;
                                            Bump(failReasons, "rev:" + RouteFailKey(rf));
                                            if (routeSample == "")
                                                routeSample = $" firstfail at ({end.x:F0},{end.y:F0}) from ({rhit.Point.x:F0},{rhit.Point.y:F0}) [rev:{rf}]";
                                        }
                                    }
                                    else
                                    {
                                        Bump(failReasons, "rev:" + rvFail);
                                        if (rvFail == "region") continue;
                                        if (routeSample == "")
                                            routeSample = $" firstfail at ({end.x:F0},{end.y:F0}) road ({road.Mid.x:F0},{road.Mid.y:F0}) [rev:{rvFail}]";
                                    }
                                }
                            }
                            float startSkip = math.clamp(hit.Width * 0.5f + 20f, 14f, 90f);
                            if (!haveProbe) { haveProbe = true; probeFrom = hit.Point; probeTo = end; }
                            if (!TryRoute(layout, ext, idx, kind, spec, road, hit.Point, end, endTangent, hit.Tangent, cand, routeHalf, trackHalf, startSkip, railGrid, failReasons, out var route, out string routeWhy))
                            {
                                failRoute++;
                                if (routeSample == "")
                                    routeSample = $" firstfail at ({end.x:F0},{end.y:F0}) from ({hit.Point.x:F0},{hit.Point.y:F0}) road ({road.Mid.x:F0},{road.Mid.y:F0}) [{routeWhy}]";
                                continue;
                            }
                            if (Accept(hit, end, route, startSkip)) break;
                        }
                        if (triedRoutes > maxRouteTries) break;
                    }
                    if (triedRoutes > maxRouteTries) break;
                }
            }

            if (best == null)
            {
                var rl = new List<KeyValuePair<string, int>>(failReasons);
                rl.Sort((a, b) => b.Value.CompareTo(a.Value));
                string top = "";
                for (int i = 0; i < rl.Count && i < 8; i++) top += (i == 0 ? " [" : ", ") + rl[i].Key + " " + rl[i].Value + (i == 7 || i == rl.Count - 1 ? "]" : "");
                string probe = "";
                if (haveProbe)
                {
                    int wet = 0, occ = 0; float maxSl = 0f;
                    for (int s = 1; s < 20; s++)
                    {
                        float2 p = math.lerp(probeFrom, probeTo, s / 20f);
                        if (site.WaterAt(p) > settings.WaterDepth) wet++;
                        if (site.SlopeAt(p) > maxSl) maxSl = site.SlopeAt(p);
                        if (site.Occupied(p, kind == CityExternalKind.Rail ? 3f : 2f)) occ++;
                    }
                    probe = $" line {math.distance(probeFrom, probeTo):F0}m wet {wet}/19 slope {maxSl:F2} occ {occ}/19";
                }
                link.Note = $"no free site and route inside the margin (edges {evaluated}: geometry {failGeom}, terrain {failTerrain}, existing {failSite}, road {failRoad}, external {failBlock}, route {failRoute}/{triedRoutes}{top}){routeSample}{probe}";
                return false;
            }

            // the chosen attach edge/point on the existing network
            link.AttachId = best.AttachId;
            link.InlandPoint = best.AttachPoint;
            link.InlandTangent = best.AttachTangent;
            link.Width = best.AttachWidth;
            link.StartSkip = best.StartSkip;

            // split the route into short net pieces; the first attaches to the existing network edge and
            // the last one to the spawned station track / transformer HV marker. Rails use one smooth
            // grade between the existing track node and the station track (terrain is cut/filled).
            float railEndY = kind == CityExternalKind.Rail ? StationTrackY(site, best.Building) : float.NaN;
            var pieces = SplitRoute(layout, kind, best.Route.Points, routeHalf, best.AttachY, railEndY);
            if (pieces.Count == 0)
            {
                link.Note = "empty route";
                return false;
            }

            // carve the grid road pieces crossed by the dedicated link (never the frontage road)
            CarveRoads(layout, best.Route.Crossed);

            // place the building, claimed blocks and occupancy boxes
            int bi = ext.Buildings.Count;
            best.Building.Index = bi;
            ext.Buildings.Add(best.Building);
            foreach (int blk in best.Blocks) ext.ClaimedBlocks.Add(blk);
            foreach (int blk in best.Route.Blocks) ext.ClaimedBlocks.Add(blk);
            if (best.Building.Block >= 0 && best.Building.Block < layout.Blocks.Count)
                best.Building.Chunk = layout.Blocks[best.Building.Block].Chunk;

            foreach (var box in best.FootBoxes)
                ext.Boxes.Add(new CityExternalBox { Min = box.Min, Max = box.Max, Label = best.Building.Kind == CityExternalBuildingKind.TrainStation ? "station" : "transformer" });
            AddRouteBoxes(ext, best.Route.Points, routeHalf, kind == CityExternalKind.Rail ? "rail link" : "power link");

            for (int i = 0; i < pieces.Count; i++)
            {
                var seg = pieces[i];
                seg.StartAttach = i == 0 ? best.AttachId : -1;
                seg.EndAttach = i == pieces.Count - 1 ? CityExternalNet.AttachToBuilding : -1;
                seg.LengthM = math.distance(seg.A.xz, seg.D.xz);
                ext.Nets.Add(seg);
            }
            link.Connected = true;
            link.TargetPoint = best.Target;
            link.LengthM = best.Route.Length;
            link.Note = best.Route.Waypoint ? "via adjacent frontage crossing" : "direct";
            return true;
        }

        private sealed class Candidate
        {
            public CityExternalBuilding Building;
            public float2 FootMin, FootMax;
            public List<CityExternalBox> FootBoxes = new List<CityExternalBox>();
            public float2 TrackA, TrackB, MarkerPoint;
            public List<int> Blocks = new List<int>();
            public int BlockHits => Blocks.Count;
            public Route Route;
            public float2 Target;
            public long AttachId = -1;
            public float2 AttachPoint, AttachTangent;
            public float AttachY;
            public float AttachWidth;
            public float StartSkip;
            public float Score;
        }

        private sealed class NetHit
        {
            public long Id = -1;
            public float2 Point, Tangent;
            public float Y;
            public float Width;
            public float Distance;
        }

        private static bool NetMatches(CitySiteNet n, CityExternalKind kind)
            => kind == CityExternalKind.Rail ? n.IsTrainTrack && !n.IsMarker : n.IsPowerLine && !n.IsMarker;

        private static float3 Cubic3(CitySiteNet n, float t)
        {
            float u = 1f - t;
            return n.A * (u * u * u) + n.B * (3f * u * u * t) + n.C * (3f * u * t * t) + n.D * (t * t * t);
        }

        private static float2 CubicPoint(CitySiteNet n, float t) => Cubic3(n, t).xz;

        private static NetHit NearestNet(CitySite site, CityExternalKind kind, float2 target)
        {
            if (site?.Nets == null) return null;
            NetHit best = null;
            CitySiteNet winner = default;
            bool hasWinner = false;
            foreach (var n in site.Nets)
            {
                if (!NetMatches(n, kind)) continue;
                if (math.distance(n.A.xz, n.D.xz) < 1f && math.distance(n.A.xz, n.C.xz) < 1f) continue;
                const int steps = 16;
                float3 prev3 = Cubic3(n, 0f);
                for (int k = 1; k <= steps; k++)
                {
                    float t = k / (float)steps;
                    float3 cur3 = Cubic3(n, t);
                    float2 prev = prev3.xz, p = cur3.xz;
                    float2 ab = p - prev;
                    float l2 = math.lengthsq(ab);
                    float u = l2 > 1e-8f ? math.clamp(math.dot(target - prev, ab) / l2, 0f, 1f) : 0f;
                    float2 q = prev + ab * u;
                    float d = math.distance(target, q);
                    if (best == null || d < best.Distance)
                    {
                        best = new NetHit
                        {
                            Id = n.Id,
                            Point = q,
                            Tangent = l2 > 1e-8f ? ab / math.sqrt(l2) : new float2(1f, 0f),
                            Y = math.lerp(prev3.y, cur3.y, u),
                            Width = n.Width,
                            Distance = d,
                        };
                        winner = n;
                        hasWinner = true;
                    }
                    prev3 = cur3;
                }
            }
            // refine the winning curved edge with a fine polyline: the planned attach point must sit
            // on the real curve (the game snaps the built piece onto it; a coarse chord shifts it)
            if (hasWinner)
            {
                const int fine = 96;
                float3 prev3 = Cubic3(winner, 0f);
                float total = 0f;
                for (int k = 1; k <= fine; k++)
                {
                    float3 c3 = Cubic3(winner, k / (float)fine);
                    total += math.distance(prev3.xz, c3.xz);
                    prev3 = c3;
                }
                prev3 = Cubic3(winner, 0f);
                float prefix = 0f, bestPrefix = 0f;
                for (int k = 1; k <= fine; k++)
                {
                    float3 cur3 = Cubic3(winner, k / (float)fine);
                    float2 prev = prev3.xz, p = cur3.xz;
                    float2 ab = p - prev;
                    float segLen = math.distance(prev, p);
                    float l2 = segLen * segLen;
                    float u = l2 > 1e-8f ? math.clamp(math.dot(target - prev, ab) / l2, 0f, 1f) : 0f;
                    float2 q = prev + ab * u;
                    float d = math.distance(target, q);
                    if (d < best.Distance)
                    {
                        best.Point = q;
                        best.Tangent = l2 > 1e-8f ? ab / math.sqrt(l2) : new float2(1f, 0f);
                        best.Y = math.lerp(prev3.y, cur3.y, u);
                        best.Distance = d;
                        bestPrefix = prefix + segLen * u;
                    }
                    prefix += segLen;
                    prev3 = cur3;
                }
                // the game snaps a new course end that comes within its own width + the existing
                // node's width of an existing node onto that node instead of splitting the edge;
                // plan the same node so the route and the built piece agree
                float snapR = math.max(winner.NodeOffset, winner.Width > 0.5f ? winner.Width : 8f);
                // rail: attach at an existing track node whenever one is reasonably close, so the game
                // does not have to split an existing rail edge (splitting near a node leaves a short
                // stub the game flags InvalidShape / OverlapExisting)
                if (kind == CityExternalKind.Rail) snapR = math.max(snapR, 80f);
                float2 qBest = best.Point;
                float bestNodeD = snapR + 0.01f;
                bool haveNode = false;
                float3 nodePos = default;
                float2 nodeTan = default;
                foreach (var n2 in site.Nets)
                {
                    if (!NetMatches(n2, kind)) continue;
                    float dA = math.distance(qBest, n2.A.xz);
                    if (dA < bestNodeD) { bestNodeD = dA; nodePos = n2.A; nodeTan = n2.B.xz - n2.A.xz; haveNode = true; }
                    float dD = math.distance(qBest, n2.D.xz);
                    if (dD < bestNodeD) { bestNodeD = dD; nodePos = n2.D; nodeTan = n2.D.xz - n2.C.xz; haveNode = true; }
                }
                if (haveNode)
                {
                    best.Point = nodePos.xz;
                    best.Y = nodePos.y;
                    best.Distance = math.distance(target, best.Point);
                    if (math.lengthsq(nodeTan) > 1e-6f) best.Tangent = math.normalize(nodeTan);
                }
            }
            return best;
        }

        private static float MaxRouteTerrainGrade(CityLayout layout, List<float2> pts, float limit)
        {
            if (layout?.Site == null || pts == null || pts.Count < 2) return 0f;
            var site = layout.Site;
            float total = 0f;
            for (int i = 0; i < pts.Count - 1; i++) total += math.distance(pts[i], pts[i + 1]);
            if (total < 1f) return 0f;
            int pieces = math.max(1, (int)math.ceil(total / 70f));
            float step = total / pieces;
            float2 PointAt(float at)
            {
                float acc = 0f;
                for (int i = 0; i < pts.Count - 1; i++)
                {
                    float d = math.distance(pts[i], pts[i + 1]);
                    if (at <= acc + d || i == pts.Count - 2)
                        return math.lerp(pts[i], pts[i + 1], d > 1e-4f ? math.clamp((at - acc) / d, 0f, 1f) : 0f);
                    acc += d;
                }
                return pts[pts.Count - 1];
            }
            float worst = 0f;
            float2 prev = PointAt(0f);
            float prevH = site.HeightAt(prev);
            for (int k = 1; k <= pieces; k++)
            {
                float2 p = PointAt(k * step);
                float h = site.HeightAt(p);
                float d = math.distance(prev, p);
                if (d > 1f)
                {
                    float g = math.abs(h - prevH) / d;
                    if (g > worst) worst = g;
                }
                prev = p; prevH = h;
            }
            return worst;
        }

        private static float MinNetClearance(CitySite site, CityExternalKind kind, List<float2> pts, float2 from, float2 end)
        {
            if (site?.Nets == null || pts == null || pts.Count < 2) return float.MaxValue;
            var segs = new List<(float2 A, float2 B)>();
            foreach (var n in site.Nets)
            {
                if (!NetMatches(n, kind)) continue;
                float2 prev = CubicPoint(n, 0f);
                for (int k = 1; k <= 4; k++)
                {
                    float2 cur = CubicPoint(n, k / 4f);
                    segs.Add((prev, cur));
                    prev = cur;
                }
            }
            if (segs.Count == 0) return float.MaxValue;
            float min = float.MaxValue;
            for (int i = 0; i < pts.Count - 1; i++)
            {
                float2 a = pts[i], b = pts[i + 1];
                float len = math.distance(a, b);
                int steps = math.max(1, (int)math.ceil(len / 18f));
                for (int s = 0; s <= steps; s++)
                {
                    float2 p = math.lerp(a, b, s / (float)steps);
                    if (math.distance(p, from) < 30f || math.distance(p, end) < 15f) continue;
                    foreach (var sg in segs)
                    {
                        float d = Out.PointSegmentDistance(p, sg.A, sg.B);
                        if (d < min) min = d;
                    }
                }
            }
            return min;
        }

        private sealed class RailPathGrid
        {
            public float Cell;
            public float2 Lo;
            public int Nx, Nz;
            public bool[] Pass, Blocked, NearRoad, RailNear;
            public bool HasRail;
            public float[] H;
            public float MaxGrade;
            // fine obstacle raster (existing nets / obstacles), ~14 m cells: O(1) lookups in A*
            public byte[] Fine;
            public float FineCell = 14f;
            public int Fnx, Fnz;
            public float2 FineLo;

            public bool FineBlocked(float2 p)
            {
                int x = (int)math.floor((p.x - FineLo.x) / FineCell);
                int z = (int)math.floor((p.y - FineLo.y) / FineCell);
                if (x < 0 || z < 0 || x >= Fnx || z >= Fnz) return false;
                return Fine[z * Fnx + x] != 0;
            }
            private int[] _stamp, _parent;
            private float[] _g;
            private byte[] _closed;
            private int _ver;
            private int[] _heapId;
            private float[] _heapF;
            private int _heapN;
            public int ReverseBudget = 48;
            public int ForwardBudget = 48;
            public const int MaxExpand = 2500;
            public const int ReverseMaxExpand = 4500;
            // lower-bound cell steps to the nearest rail-near goal cell (BFS), heuristic for the reverse search
            public int[] RailDist;
            // slope-feasible dry-land region ids (8-connected) and whether a region touches the rail
            public int[] Region;
            public bool[] RegionHasRail;
            // per-cell nearest existing rail sample (fast reverse-A* goal probes; exact hit refined once found)
            public float[] RailSampleDist;
            public float2[] RailSamplePoint;
            public float[] RailSampleY;
            public float[] RailSampleWidth;
            public float2[] RailSampleTangent;
            public long[] RailSampleId;

            /// <summary>Cheap pre-filter: is there any passable cell near p whose dry-land region touches the rail?</summary>
            public bool CanReachRail(float2 p)
            {
                if (Region == null) return true;
                if (!HasRail) return true; // fallback attach target (no existing rail net in the site)
                int cx = math.clamp((int)math.floor((p.x - Lo.x) / Cell), 0, Nx - 1);
                int cz = math.clamp((int)math.floor((p.y - Lo.y) / Cell), 0, Nz - 1);
                for (int r = 0; r <= 1; r++)
                    for (int z = cz - r; z <= cz + r; z++)
                        for (int x = cx - r; x <= cx + r; x++)
                        {
                            if (r > 0 && math.max(math.abs(x - cx), math.abs(z - cz)) != r) continue;
                            if (x < 0 || z < 0 || x >= Nx || z >= Nz) continue;
                            int id = z * Nx + x;
                            if (!Pass[id] || Blocked[id]) continue;
                            int reg = Region[id];
                            if (reg >= 0 && RegionHasRail[reg]) return true;
                        }
                return false;
            }
            public float CheckRadius = 5f;

            public void InitScratch(int n)
            {
                _stamp = new int[n]; _parent = new int[n]; _g = new float[n]; _closed = new byte[n];
                _heapId = new int[n]; _heapF = new float[n];
            }

            public float2 Center(int id) => Lo + new float2((id % Nx + 0.5f) * Cell, (id / Nx + 0.5f) * Cell);

            private bool OkNode(int id, float2 from, float2 to, float startSkip, CityRoadEdge frontage, CityExternalBuilding b, bool allowBlocked = true)
            {
                if (id < 0 || id >= Pass.Length || !Pass[id]) return false;
                if (!allowBlocked && Blocked[id]) return false;
                float2 p = Center(id);
                if (Blocked[id]) return false;
                if (b != null && p.x >= b.Min.x - 2f && p.x <= b.Max.x + 2f && p.y >= b.Min.y - 2f && p.y <= b.Max.y + 2f) return false;
                if (frontage != null)
                {
                    float fw = frontage.Width * 0.5f + 6f;
                    float2 fa = frontage.A.xz, fd = frontage.D.xz, ab = fd - fa;
                    float l2 = math.lengthsq(ab);
                    float tt = l2 > 1e-6f ? math.clamp(math.dot(p - fa, ab) / l2, 0f, 1f) : 0f;
                    if (math.distancesq(p, fa + ab * tt) < fw * fw) return false;
                }
                return true;
            }

            private int FindNode(float2 p, float2 from, float2 to, float startSkip, CityRoadEdge frontage, CityExternalBuilding b)
            {
                int cx = math.clamp((int)math.floor((p.x - Lo.x) / Cell), 0, Nx - 1);
                int cz = math.clamp((int)math.floor((p.y - Lo.y) / Cell), 0, Nz - 1);
                int best = -1; float bd = float.MaxValue;
                for (int pref = 0; pref < 2 && best < 0; pref++)
                    for (int r = 0; r <= 6 && best < 0; r++)
                    {
                        for (int z = cz - r; z <= cz + r; z++)
                            for (int x = cx - r; x <= cx + r; x++)
                            {
                                if (r > 0 && math.max(math.abs(x - cx), math.abs(z - cz)) != r) continue;
                                if (x < 0 || z < 0 || x >= Nx || z >= Nz) continue;
                                int id = z * Nx + x;
                                if (!OkNode(id, from, to, startSkip, frontage, b, pref == 1)) continue;
                                float d = math.distance(Center(id), p);
                                if (d < bd) { bd = d; best = id; }
                            }
                    }
                return best;
            }

            private void HeapPush(int id, float f)
            {
                int i = _heapN++;
                if (i >= _heapId.Length) { Array.Resize(ref _heapId, _heapId.Length * 2); Array.Resize(ref _heapF, _heapF.Length * 2); }
                while (i > 0)
                {
                    int par = (i - 1) >> 1;
                    if (_heapF[par] <= f) break;
                    _heapId[i] = _heapId[par]; _heapF[i] = _heapF[par];
                    i = par;
                }
                _heapId[i] = id; _heapF[i] = f;
            }

            private int HeapPop(out float f)
            {
                int top = _heapId[0]; f = _heapF[0];
                int n = --_heapN;
                if (n > 0)
                {
                    int id = _heapId[n]; float vf = _heapF[n];
                    int i = 0;
                    while (true)
                    {
                        int l = (i << 1) + 1;
                        if (l >= n) break;
                        int r = l + 1;
                        int c = (r < n && _heapF[r] < _heapF[l]) ? r : l;
                        if (_heapF[c] >= vf) break;
                        _heapId[i] = _heapId[c]; _heapF[i] = _heapF[c];
                        i = c;
                    }
                    _heapId[i] = id; _heapF[i] = vf;
                }
                return top;
            }

            public bool TryPath(CityLayout layout, CityRoadEdge frontage, Candidate cand, float2 from, float2 to, float startSkip, out List<float2> pts, out string fail)
            {
                pts = null;
                fail = "";
                var b = cand?.Building;
                int start = FindNode(from, from, to, startSkip, frontage, b);
                int goal = FindNode(to, from, to, startSkip, frontage, b);
                if (start < 0 || goal < 0) { fail = start < 0 ? "start" : "goal"; return false; }
                if (Region != null)
                {
                    int rs = Region[start], rg = Region[goal];
                    if (rs < 0 || rg < 0 || rs != rg) { fail = "region"; return false; }
                }
                if (ForwardBudget-- <= 0) { fail = "budget"; return false; }
                _ver++;
                int ver = _ver;
                _heapN = 0;
                _stamp[start] = ver; _g[start] = 0f; _parent[start] = -1; _closed[start] = 0;
                float2 gpos = Center(goal);
                float Heur(int id) { float2 p = Center(id); return math.distance(p, gpos) / Cell; }
                HeapPush(start, Heur(start));
                int gx = goal % Nx, gz = goal / Nx;
                bool found = false;
                int expanded = 0;
                int[] dxs = { 1, -1, 0, 0, 1, 1, -1, -1 };
                int[] dzs = { 0, 0, 1, -1, 1, -1, 1, -1 };
                while (_heapN > 0)
                {
                    int cur = HeapPop(out _);
                    if (_stamp[cur] == ver && _closed[cur] != 0) continue;
                    if (_stamp[cur] != ver) continue;
                    _closed[cur] = 1;
                    if (cur == goal) { found = true; break; }
                    if (++expanded > MaxExpand) break;
                    int cx = cur % Nx, cz = cur / Nx;
                    for (int d = 0; d < 8; d++)
                    {
                        int x = cx + dxs[d], z = cz + dzs[d];
                        if (x < 0 || z < 0 || x >= Nx || z >= Nz) continue;
                        int nid = z * Nx + x;
                        if (!OkNode(nid, from, to, startSkip, frontage, b)) continue;
                        bool diag = dxs[d] != 0 && dzs[d] != 0;
                        if (diag)
                        {
                            if (!OkNode(cz * Nx + x, from, to, startSkip, frontage, b)
                                || !OkNode(z * Nx + cx, from, to, startSkip, frontage, b)) continue;
                        }
                        float dh = math.abs(H[nid] - H[cur]);
                        float stepM = diag ? Cell * 1.41421356f : Cell;
                        if (dh > MaxGrade * stepM + 0.35f) continue;
                        if (layout.Site != null)
                        {
                            bool clip = false;
                            float2 ca = Center(cur), cb = Center(nid);
                            int es = diag ? 12 : 8;
                            for (int pf = 1; pf <= es && !clip; pf++)
                            {
                                float2 pp = math.lerp(ca, cb, pf / (float)es);// 7-8 m steps: narrow rails cannot be jumped over
                                if (math.distance(pp, from) < startSkip || math.distance(pp, to) < 14f) continue;
                                if (FineBlocked(pp)) clip = true;
                            }
                            if (clip) continue;
                        }
                        float step = diag ? 1.41421356f : 1f;
                        float cost = step * (1f + (NearRoad[nid] ? 2.5f : 0f) + (Blocked[nid] ? 2.0f : 0f))
                            + (dh / math.max(1f, MaxGrade * stepM)) * 0.6f;
                        float ng = _g[cur] + cost;
                        if (_stamp[nid] != ver)
                        {
                            _stamp[nid] = ver; _g[nid] = ng; _parent[nid] = cur; _closed[nid] = 0;
                            HeapPush(nid, ng + Heur(nid));
                        }
                        else if (_closed[nid] == 0 && ng < _g[nid])
                        {
                            _g[nid] = ng; _parent[nid] = cur;
                            HeapPush(nid, ng + Heur(nid));
                        }
                    }
                }
                if (!found) { fail = "nopath"; return false; }
                var cells = new List<float2>();
                for (int id = goal; id >= 0; id = _parent[id])
                {
                    cells.Add(Center(id));
                    if (id == start) break;
                }
                cells.Reverse();
                var raw = new List<float2> { from };
                float rawLen = 0f;
                foreach (var p in cells)
                    if (math.distance(raw[raw.Count - 1], p) > 2f) { rawLen += math.distance(raw[raw.Count - 1], p); raw.Add(p); }
                if (math.distance(raw[raw.Count - 1], to) > 1f) { rawLen += math.distance(raw[raw.Count - 1], to); raw.Add(to); }
                else raw[raw.Count - 1] = to;
                if (rawLen > 3600f) { fail = $"long {rawLen:F0}m/{cells.Count}c"; return false; }
                // Chaikin smoothing keeps the ends fixed and turns grid corners into gentle rail curves.
                // If smoothing cuts into an existing object corridor, fall back to the unsmoothed cells.
                var unsmoothed = new List<float2>(raw);
                var smoothed = raw;
                for (int it = 0; it < 2 && smoothed.Count > 3; it++)
                {
                    var sm = new List<float2> { smoothed[0] };
                    for (int i = 0; i < smoothed.Count - 1; i++)
                    {
                        float2 a = smoothed[i], c = smoothed[i + 1];
                        float2 q = a * 0.75f + c * 0.25f, r = a * 0.25f + c * 0.75f;
                        if (math.distance(sm[sm.Count - 1], q) > 0.5f) sm.Add(q);
                        if (math.distance(sm[sm.Count - 1], r) > 0.5f) sm.Add(r);
                    }
                    if (math.distance(sm[sm.Count - 1], smoothed[smoothed.Count - 1]) > 0.5f) sm.Add(smoothed[smoothed.Count - 1]);
                    smoothed = sm;
                }
                bool PathClear(List<float2> path)
                {
                    for (int i = 0; i < path.Count - 1; i++)
                    {
                        float2 a = path[i], b = path[i + 1];
                        float len = math.distance(a, b);
                        int steps = math.max(2, (int)math.ceil(len / 8f));
                        for (int s = 0; s <= steps; s++)
                        {
                            float2 p = math.lerp(a, b, s / (float)steps);
                            if (math.distance(p, from) < startSkip || math.distance(p, to) < 16f) continue;
                            if (FineBlocked(p)) return false;
                        }
                    }
                    return true;
                }
                if (PathClear(smoothed)) pts = smoothed;
                else if (PathClear(unsmoothed)) pts = unsmoothed;
                else { fail = "clear"; return false; }
                return true;
            }

            /// <summary>Reverse rail spur search: from the station track endpoint to the nearest reachable
            /// point of the existing rail network. This avoids picking a nearest rail point on the far
            /// side of a rail / existing-object barrier.</summary>
            public bool TryPathToRail(CityLayout layout, CityRoadEdge frontage, Candidate cand, float2 stationEnd, out List<float2> pts, out NetHit hit, out string fail)
            {
                pts = null; hit = null; fail = "";
                if (!HasRail) { fail = "norail"; return false; }
                if (layout?.Site == null) { fail = "nosite"; return false; }
                var site = layout.Site;
                var b = cand?.Building;
                int start = -1;
                {
                    int scx = math.clamp((int)math.floor((stationEnd.x - Lo.x) / Cell), 0, Nx - 1);
                    int scz = math.clamp((int)math.floor((stationEnd.y - Lo.y) / Cell), 0, Nz - 1);
                    bool EndLinkClear(float2 cellPos)
                    {
                        float len = math.distance(stationEnd, cellPos);
                        int steps = math.max(2, (int)math.ceil(len / 6f));
                        for (int s = 1; s <= steps; s++)
                        {
                            float2 p = math.lerp(stationEnd, cellPos, s / (float)steps);
                            if (math.distance(p, stationEnd) < 14f) continue;
                            if (FineBlocked(p)) return false;
                            if (b != null && Out.SegmentRectDistance(stationEnd, cellPos, b.Min - new float2(1f), b.Max + new float2(1f)) < 0.5f) return false;
                            if (frontage != null && Out.SegmentSegmentDistance(stationEnd, cellPos, frontage.A.xz, frontage.D.xz) < frontage.Width * 0.5f + 2f) return false;
                        }
                        return true;
                    }
                    float bd = float.MaxValue;
                    for (int pref = 0; pref < 2 && start < 0; pref++)
                        for (int r = 0; r <= 6 && start < 0; r++)
                            for (int z = scz - r; z <= scz + r; z++)
                                for (int x = scx - r; x <= scx + r; x++)
                                {
                                    if (r > 0 && math.max(math.abs(x - scx), math.abs(z - scz)) != r) continue;
                                    if (x < 0 || z < 0 || x >= Nx || z >= Nz) continue;
                                    int id = z * Nx + x;
                                    if (!OkNode(id, stationEnd, stationEnd, 14f, frontage, b)) continue;
                                    if (pref == 0 && (FineBlocked(Center(id)) || !EndLinkClear(Center(id)))) continue;
                                    float d = math.distance(Center(id), stationEnd);
                                    if (d < bd) { bd = d; start = id; }
                                }
                }
                if (start < 0) { fail = "start"; return false; }
                if (Region != null && (Region[start] < 0 || !RegionHasRail[Region[start]])) { fail = "region"; return false; }
                if (ReverseBudget-- <= 0) { fail = "budget"; return false; }
                _ver++;
                int ver = _ver;
                _heapN = 0;
                _stamp[start] = ver; _g[start] = 0f; _parent[start] = -1; _closed[start] = 0;
                float RailH(int id) => RailDist != null && RailDist[id] >= 0 ? RailDist[id] : 0f;
                HeapPush(start, RailH(start));
                int goal = -1;
                int expanded = 0;
                int nearPop = 0, nearFail = 0;
                bool denseAbort = false;
                string nearWhy = "";
                int[] dxs = { 1, -1, 0, 0, 1, 1, -1, -1 };
                int[] dzs = { 0, 0, 1, -1, 1, -1, 1, -1 };
                bool LineClear(float2 p0, float2 p1, float skip0, float2 nearStation, out float2 bad)
                {
                    bad = default;
                    float len = math.distance(p0, p1);
                    int steps = math.max(2, (int)math.ceil(len / 7f));
                    for (int s = 0; s <= steps; s++)
                    {
                        float2 p = math.lerp(p0, p1, s / (float)steps);
                        if (math.distance(p, p0) < skip0 || math.distance(p, nearStation) < 14f) continue;
                        if (FineBlocked(p)) { bad = p; return false; }
                    }
                    return true;
                }
                // the whole approach (attach point -> goal cell -> parents -> station end) must leave
                // the connection stub around the rail clear of every existing object
                bool GoalPathClear(int goalId, NetHit hh)
                {
                    float sk = math.clamp(hh.Width * 0.5f + 20f, 14f, 90f);
                    float2 gp = hh.Point;
                    bool Seg(float2 a, float2 b)
                    {
                        float len = math.distance(a, b);
                        int steps = math.max(2, (int)math.ceil(len / 7f));
                        for (int s = 1; s <= steps; s++)
                        {
                            float2 p = math.lerp(a, b, s / (float)steps);
                            if (math.distance(p, gp) < sk || math.distance(p, stationEnd) < 14f) continue;
                            if (FineBlocked(p)) return false;
                        }
                        return true;
                    }
                    float2 prev = gp;
                    for (int id = goalId; id >= 0; id = _parent[id])
                    {
                        float2 p = Center(id);
                        if (math.distance(prev, p) > 2f && !Seg(prev, p)) return false;
                        prev = p;
                        if (id == start) break;
                    }
                    if (math.distance(prev, stationEnd) > 0.5f && !Seg(prev, stationEnd)) return false;
                    return true;
                }
                while (_heapN > 0)
                {
                    int cur = HeapPop(out _);
                    if (_stamp[cur] != ver || _closed[cur] != 0) continue;
                    _closed[cur] = 1;
                    if (++expanded > ReverseMaxExpand) break;
                    if (RailNear[cur])
                    {
                        if (nearPop >= 24) { denseAbort = true; break; }
                        nearPop++;
                        var h0 = new NetHit
                        {
                            Id = RailSampleId[cur],
                            Point = RailSamplePoint[cur],
                            Tangent = RailSampleTangent[cur],
                            Y = RailSampleY[cur],
                            Width = RailSampleWidth[cur],
                            Distance = RailSampleDist[cur],
                        };
                        if (h0.Distance > 125f) { if (nearWhy == "") nearWhy = $"far {h0.Distance:F0}"; }
                        else
                        {
                            float sk0 = math.clamp(h0.Width * 0.5f + 20f, 14f, 90f);
                            if (LineClear(h0.Point, Center(cur), sk0, stationEnd, out float2 bad))
                            {
                                // refine the coarse rail sample to the exact curve point once the cell looks usable
                                var hExact = NearestNet(site, CityExternalKind.Rail, Center(cur));
                                bool okExact = hExact != null && hExact.Distance <= 125f;
                                if (okExact)
                                {
                                    float skE = math.clamp(hExact.Width * 0.5f + 20f, 14f, 90f);
                                    if (!LineClear(hExact.Point, Center(cur), skE, stationEnd, out _)) okExact = false;
                                    else if (!GoalPathClear(cur, hExact)) okExact = false;
                                }
                                if (okExact) { hit = hExact; goal = cur; break; }
                                nearFail++;
                                if (nearWhy == "")
                                    nearWhy = $"path d{math.distance(h0.Point, Center(cur)):F0} h({h0.Point.x:F0},{h0.Point.y:F0}) c({Center(cur).x:F0},{Center(cur).y:F0})";
                            }
                            else
                            {
                                nearFail++;
                                if (nearWhy == "")
                                    nearWhy = $"clear d{math.distance(h0.Point, Center(cur)):F0} sk{sk0:F0} h({h0.Point.x:F0},{h0.Point.y:F0}) c({Center(cur).x:F0},{Center(cur).y:F0}) bad({bad.x:F0},{bad.y:F0})";
                            }
                        }
                        if (nearFail >= 16) { denseAbort = true; break; }
                    }
                    int cx = cur % Nx, cz = cur / Nx;
                    for (int d = 0; d < 8; d++)
                    {
                        int x = cx + dxs[d], z = cz + dzs[d];
                        if (x < 0 || z < 0 || x >= Nx || z >= Nz) continue;
                        int nid = z * Nx + x;
                        if (!OkNode(nid, stationEnd, stationEnd, 14f, frontage, b)) continue;
                        bool diag = dxs[d] != 0 && dzs[d] != 0;
                        if (diag)
                        {
                            if (!OkNode(cz * Nx + x, stationEnd, stationEnd, 14f, frontage, b)
                                || !OkNode(z * Nx + cx, stationEnd, stationEnd, 14f, frontage, b)) continue;
                        }
                        float dh = math.abs(H[nid] - H[cur]);
                        float stepM = diag ? Cell * 1.41421356f : Cell;
                        if (dh > MaxGrade * stepM + 0.35f) continue;
                        bool clip = false;
                        float2 ca = Center(cur), cb = Center(nid);
                        int es = diag ? 12 : 8;
                        // the rail-near zone's own fine corridor must not fence the rail off: enter it
                        // freely and let the attach stub check (LineClear) and EvalRoute judge the approach
                        if (!RailNear[nid])
                        {
                            for (int pf = 1; pf <= es && !clip; pf++)
                            {
                                float2 pp = math.lerp(ca, cb, pf / (float)es);
                                if (math.distance(pp, stationEnd) < 14f) continue;
                                if (FineBlocked(pp)) clip = true;
                            }
                            if (clip) continue;
                        }
                        float step = diag ? 1.41421356f : 1f;
                        float cost = step * (1f + (NearRoad[nid] ? 2.5f : 0f));
                        float ng = _g[cur] + cost;
                        if (_stamp[nid] != ver)
                        {
                            _stamp[nid] = ver; _g[nid] = ng; _parent[nid] = cur; _closed[nid] = 0;
                            HeapPush(nid, ng + RailH(nid));
                        }
                        else if (_closed[nid] == 0 && ng < _g[nid])
                        {
                            _g[nid] = ng; _parent[nid] = cur;
                            HeapPush(nid, ng + RailH(nid));
                        }
                    }
                    if (goal >= 0) break;
                }
                if (goal < 0 || hit == null)
                {
                    fail = (denseAbort ? "dense" : expanded > ReverseMaxExpand ? "limit" : "nopath")
                        + $" n{nearPop} f{nearFail}";
                    return false;
                }
                // path: rail attachment point -> last free cell (goal) -> ... -> start -> station track end
                var raw = new List<float2> { hit.Point };
                float rawLen = 0f;
                for (int id = goal; id >= 0; id = _parent[id])
                {
                    float2 p = Center(id);
                    if (math.distance(raw[raw.Count - 1], p) > 2f) { rawLen += math.distance(raw[raw.Count - 1], p); raw.Add(p); }
                    if (id == start || goal == start && id == start) break;
                }
                if (math.distance(raw[raw.Count - 1], stationEnd) > 1f) { rawLen += math.distance(raw[raw.Count - 1], stationEnd); raw.Add(stationEnd); }
                else raw[raw.Count - 1] = stationEnd;
                if (rawLen > 3600f) { fail = $"long {rawLen:F0}"; return false; }
                var smoothed = raw;
                for (int it = 0; it < 2 && smoothed.Count > 3; it++)
                {
                    var sm = new List<float2> { smoothed[0] };
                    for (int i = 0; i < smoothed.Count - 1; i++)
                    {
                        float2 a = smoothed[i], c = smoothed[i + 1];
                        float2 q = a * 0.75f + c * 0.25f, r = a * 0.25f + c * 0.75f;
                        if (math.distance(sm[sm.Count - 1], q) > 0.5f) sm.Add(q);
                        if (math.distance(sm[sm.Count - 1], r) > 0.5f) sm.Add(r);
                    }
                    if (math.distance(sm[sm.Count - 1], smoothed[smoothed.Count - 1]) > 0.5f) sm.Add(smoothed[smoothed.Count - 1]);
                    smoothed = sm;
                }
                float skip = math.clamp(hit.Width * 0.5f + 20f, 14f, 90f);
                float2 hitPoint = hit.Point;
                string clearAt = "";
                bool Clear(List<float2> path)
                {
                    for (int i = 0; i < path.Count - 1; i++)
                    {
                        float2 a = path[i], b2 = path[i + 1];
                        float len = math.distance(a, b2);
                        int steps = math.max(2, (int)math.ceil(len / 8f));
                        for (int s = 0; s <= steps; s++)
                        {
                            float2 p = math.lerp(a, b2, s / (float)steps);
                            if (math.distance(p, hitPoint) < skip || math.distance(p, stationEnd) < 14f) continue;
                            if (FineBlocked(p))
                            {
                                clearAt = $"({p.x:F0},{p.y:F0}) dh{math.distance(p, hitPoint):F0} de{math.distance(p, stationEnd):F0}";
                                return false;
                            }
                        }
                    }
                    return true;
                }
                if (Clear(smoothed)) pts = smoothed;
                else if (Clear(raw)) pts = raw;
                else { fail = $"clear {clearAt} hit({hitPoint.x:F0},{hitPoint.y:F0}) p1({raw[Math.Min(1, raw.Count - 1)].x:F0},{raw[Math.Min(1, raw.Count - 1)].y:F0})"; return false; }
                return true;
            }
        }

        private static RailPathGrid BuildRailPathGrid(CityLayout layout, float routeHalf, float maxGrade)
        {
            var site = layout.Site;
            if (site == null) return null;
            const float cell = 56f;
            float2 lo = site.Min;
            int nx = math.max(4, (int)math.ceil((site.Max.x - site.Min.x) / cell));
            int nz = math.max(4, (int)math.ceil((site.Max.y - site.Min.y) / cell));
            var g = new RailPathGrid { Cell = cell, Lo = lo, Nx = nx, Nz = nz, MaxGrade = math.clamp(maxGrade, 0.015f, 1f), CheckRadius = 3.5f };
            // obstacle avoidance is checked exactly along the A* edges (see TryPath), not by coarse cell centers
            int n = nx * nz;
            g.Pass = new bool[n]; g.Blocked = new bool[n]; g.NearRoad = new bool[n]; g.RailNear = new bool[n]; g.H = new float[n];
            for (int z = 0; z < nz; z++)
                for (int x = 0; x < nx; x++)
                {
                    int id = z * nx + x;
                    float2 p = g.Center(id);
                    bool dry = p.x >= site.Min.x && p.y >= site.Min.y && p.x <= site.Max.x && p.y <= site.Max.y
                        && site.WaterAt(p) <= layout.Settings.WaterDepth;
                    g.Pass[id] = dry;
                    if (dry)
                    {
                        g.H[id] = site.HeightAt(p);
                    }
                }
            foreach (var e in layout.Roads)
            {
                float2 a = e.A.xz, b = e.D.xz;
                float len = math.distance(a, b);
                int steps = math.max(1, (int)math.ceil(len / (cell * 0.35f)));
                bool highway = e.Class == CityRoadClass.Highway;
                float clear = e.Width * 0.5f + routeHalf + 1f;
                for (int s = 0; s <= steps; s++)
                {
                    float2 p = math.lerp(a, b, s / (float)steps);
                    int cx = (int)math.floor((p.x - lo.x) / cell), cz = (int)math.floor((p.y - lo.y) / cell);
                    if (cx < 0 || cz < 0 || cx >= nx || cz >= nz) continue;
                    g.NearRoad[cz * nx + cx] = true;
                    if (highway)
                    {
                        for (int dz = -1; dz <= 1; dz++)
                            for (int dx = -1; dx <= 1; dx++)
                            {
                                int xx = cx + dx, zz = cz + dz;
                                if (xx < 0 || zz < 0 || xx >= nx || zz >= nz) continue;
                                int id = zz * nx + xx;
                                if (math.distance(g.Center(id), p) <= clear + cell * 0.6f) g.Blocked[id] = true;
                            }
                    }
                }
            }
            g.FineLo = site.Min;
            g.Fnx = math.max(4, (int)math.ceil((site.Max.x - site.Min.x) / g.FineCell));
            g.Fnz = math.max(4, (int)math.ceil((site.Max.y - site.Min.y) / g.FineCell));
            g.Fine = new byte[g.Fnx * g.Fnz];
            void MarkFine(float2 p, float r)
            {
                int x0 = math.max(0, (int)math.floor((p.x - r - g.FineLo.x) / g.FineCell));
                int x1 = math.min(g.Fnx - 1, (int)math.floor((p.x + r - g.FineLo.x) / g.FineCell));
                int z0 = math.max(0, (int)math.floor((p.y - r - g.FineLo.y) / g.FineCell));
                int z1 = math.min(g.Fnz - 1, (int)math.floor((p.y + r - g.FineLo.y) / g.FineCell));
                for (int z = z0; z <= z1; z++)
                    for (int x = x0; x <= x1; x++)
                    {
                        float2 c = g.FineLo + new float2((x + 0.5f) * g.FineCell, (z + 0.5f) * g.FineCell);
                        if (math.distance(c, p) <= r) g.Fine[z * g.Fnx + x] = 1;
                    }
            }
            if (site.Nets != null)
                foreach (var net in site.Nets)
                {
                    float lenN = math.distance(net.A.xz, net.D.xz);
                    int ns = math.clamp((int)math.ceil(lenN / (g.FineCell * 0.4f)), 2, 512);
                    float rad = math.max(2f, net.Width * 0.5f) + routeHalf + g.FineCell * 0.25f;
                    float2 prevN = CubicPoint(net, 0f);
                    MarkFine(prevN, rad);
                    for (int s = 1; s <= ns; s++)
                    {
                        float2 p = CubicPoint(net, s / (float)ns);
                        // densify long cubic chords so no gap opens in the fine obstacle mask
                        int dens = math.max(1, (int)math.ceil(math.distance(prevN, p) / (g.FineCell * 0.5f)));
                        for (int d = 1; d <= dens; d++) MarkFine(math.lerp(prevN, p, d / (float)dens), rad);
                        prevN = p;
                    }
                }
            if (site.Obstacles != null)
                foreach (var ob in site.Obstacles)
                {
                    float2 mn = math.min(math.min(ob.A, ob.B), math.min(ob.C, ob.D));
                    float2 mx = math.max(math.max(ob.A, ob.B), math.max(ob.C, ob.D));
                    float r = routeHalf + g.FineCell * 0.4f;
                    int x0 = math.max(0, (int)math.floor((mn.x - r - g.FineLo.x) / g.FineCell));
                    int x1 = math.min(g.Fnx - 1, (int)math.floor((mx.x + r - g.FineLo.x) / g.FineCell));
                    int z0 = math.max(0, (int)math.floor((mn.y - r - g.FineLo.y) / g.FineCell));
                    int z1 = math.min(g.Fnz - 1, (int)math.floor((mx.y + r - g.FineLo.y) / g.FineCell));
                    for (int z = z0; z <= z1; z++)
                        for (int x = x0; x <= x1; x++) g.Fine[z * g.Fnx + x] = 1;
                }
            g.RailSampleDist = new float[n];
            g.RailSamplePoint = new float2[n];
            g.RailSampleY = new float[n];
            g.RailSampleWidth = new float[n];
            g.RailSampleTangent = new float2[n];
            g.RailSampleId = new long[n];
            for (int i = 0; i < n; i++) g.RailSampleDist[i] = float.MaxValue;
            if (site.Nets != null)
                foreach (var net in site.Nets)
                {
                    if (net.IsTrainTrack == false || net.IsMarker) continue;
                    g.HasRail = true;
                    for (int k = 0; k <= 48; k++)
                    {
                        float kt = k / 48f;
                        float3 p3 = Cubic3(net, kt);
                        float2 p = p3.xz;
                        float3 t3a = Cubic3(net, math.max(0f, kt - 0.01f)), t3b = Cubic3(net, math.min(1f, kt + 0.01f));
                        float2 tg = t3b.xz - t3a.xz;
                        tg = math.lengthsq(tg) > 1e-6f ? math.normalize(tg) : new float2(1f, 0f);
                        int cx = (int)math.floor((p.x - lo.x) / cell), cz = (int)math.floor((p.y - lo.y) / cell);
                        for (int dz = -1; dz <= 1; dz++)
                            for (int dx = -1; dx <= 1; dx++)
                            {
                                int xx = cx + dx, zz = cz + dz;
                                if (xx < 0 || zz < 0 || xx >= nx || zz >= nz) continue;
                                int id = zz * nx + xx;
                                float d = math.distance(g.Center(id), p);
                                if (d > 50f) continue;
                                g.RailNear[id] = true;
                                if (d < g.RailSampleDist[id])
                                {
                                    g.RailSampleDist[id] = d;
                                    g.RailSamplePoint[id] = p;
                                    g.RailSampleY[id] = p3.y;
                                    g.RailSampleWidth[id] = net.Width;
                                    g.RailSampleTangent[id] = tg;
                                    g.RailSampleId[id] = net.Id;
                                }
                            }
                    }
                }
            g.RailDist = new int[n];
            for (int i = 0; i < n; i++) g.RailDist[i] = -1;
            var q = new Queue<int>();
            for (int i = 0; i < n; i++)
                if (g.RailNear[i] && g.Pass[i] && !g.Blocked[i]) { g.RailDist[i] = 0; q.Enqueue(i); }
            int[] bx = { 1, -1, 0, 0, 1, 1, -1, -1 };
            int[] bz = { 0, 0, 1, -1, 1, -1, 1, -1 };
            while (q.Count > 0)
            {
                int id = q.Dequeue();
                int cx = id % nx, cz = id / nx;
                int nd = g.RailDist[id] + 1;
                for (int d = 0; d < 8; d++)
                {
                    int x = cx + bx[d], z = cz + bz[d];
                    if (x < 0 || z < 0 || x >= nx || z >= nz) continue;
                    int nid = z * nx + x;
                    if (g.RailDist[nid] >= 0) continue;
                    g.RailDist[nid] = nd;
                    q.Enqueue(nid);
                }
            }
            g.Region = new int[n];
            for (int i = 0; i < n; i++) g.Region[i] = -1;
            int regCount = 0;
            int[] rdx = { 1, -1, 0, 0, 1, 1, -1, -1 };
            int[] rdz = { 0, 0, 1, -1, 1, -1, 1, -1 };
            for (int i = 0; i < n; i++)
            {
                if (g.Region[i] >= 0 || !g.Pass[i] || g.Blocked[i]) continue;
                int reg = regCount++;
                g.Region[i] = reg;
                q.Enqueue(i);
                while (q.Count > 0)
                {
                    int id = q.Dequeue();
                    int cx = id % nx, cz = id / nx;
                    for (int d = 0; d < 8; d++)
                    {
                        int x = cx + rdx[d], z = cz + rdz[d];
                        if (x < 0 || z < 0 || x >= nx || z >= nz) continue;
                        int nid = z * nx + x;
                        if (g.Region[nid] >= 0 || !g.Pass[nid] || g.Blocked[nid]) continue;
                        bool diag = rdx[d] != 0 && rdz[d] != 0;
                        float stepM = diag ? cell * 1.41421356f : cell;
                        if (math.abs(g.H[nid] - g.H[id]) > g.MaxGrade * stepM + 0.35f) continue;
                        g.Region[nid] = reg;
                        q.Enqueue(nid);
                    }
                }
            }
            g.RegionHasRail = new bool[regCount];
            for (int i = 0; i < n; i++)
                if (g.RailNear[i] && g.Region[i] >= 0) g.RegionHasRail[g.Region[i]] = true;
            g.InitScratch(n);
            return g;
        }

        private static NetHit FallbackHit(CityExternalLink link, float2 target)
        {
            return new NetHit
            {
                Id = link.AttachId,
                Point = link.InlandPoint,
                Tangent = math.lengthsq(link.InlandTangent) > 1e-4f ? math.normalize(link.InlandTangent) : float2.zero,
                Y = 0f,
                Width = link.Width,
                Distance = math.distance(link.InlandPoint, target),
            };
        }

        private sealed class Route
        {
            public List<float2> Points = new List<float2>();
            public HashSet<CityRoadEdge> Crossed = new HashSet<CityRoadEdge>();
            public HashSet<int> Blocks = new HashSet<int>();
            public bool Waypoint;
            public bool Curved;
            public float Length;
            public float MaxSlope;
        }

        private static bool TryCandidateGeometry(CityLayout layout, CityExternals ext, Index idx, CityExternalKind kind, CityExternalBuildingSpec spec,
            CityRoadEdge road, bool horizontal, int side, float along, float gap, float lotW, float lotD, out Candidate cand)
        {
            cand = null;
            float x0, z0, x1, z1, ox, oz, yaw;
            float line = horizontal ? (road.A.z + road.D.z) * 0.5f : (road.A.x + road.D.x) * 0.5f;
            if (horizontal)
            {
                if (side < 0)
                {
                    x0 = along - lotW * 0.5f; x1 = along + lotW * 0.5f;
                    z1 = line - gap; z0 = z1 - lotD;
                    ox = along; oz = z0; yaw = 0f;
                }
                else
                {
                    x0 = along - lotW * 0.5f; x1 = along + lotW * 0.5f;
                    z0 = line + gap; z1 = z0 + lotD;
                    ox = along; oz = z1; yaw = math.PI;
                }
            }
            else
            {
                if (side < 0)
                {
                    z0 = along - lotW * 0.5f; z1 = along + lotW * 0.5f;
                    x1 = line - gap; x0 = x1 - lotD;
                    ox = x0; oz = along; yaw = math.PI * 0.5f;
                }
                else
                {
                    z0 = along - lotW * 0.5f; z1 = along + lotW * 0.5f;
                    x0 = line + gap; x1 = x0 + lotD;
                    ox = x1; oz = along; yaw = -math.PI * 0.5f;
                }
            }
            var b = new CityExternalBuilding
            {
                Kind = kind == CityExternalKind.Rail ? CityExternalBuildingKind.TrainStation : CityExternalBuildingKind.Transformer,
                Prefab = spec.Prefab,
                Position = new float3(ox, 0f, oz),
                Yaw = yaw,
                Min = new float2(x0, z0), Max = new float2(x1, z1),
                Frontage = road,
            };
            var boxes = new List<CityExternalBox>();
            float2 footMin = new float2(x0, z0), footMax = new float2(x1, z1);
            float2 trackA = float2.zero, trackB = float2.zero, marker = float2.zero;
            if (kind == CityExternalKind.Rail)
            {
                trackA = LocalToWorld(ox, oz, yaw, spec.TrackLocalA);
                trackB = LocalToWorld(ox, oz, yaw, spec.TrackLocalD);
                float hw = math.max(3f, spec.TrackHalfWidth);
                float2 tmin = math.min(trackA, trackB) - new float2(hw);
                float2 tmax = math.max(trackA, trackB) + new float2(hw);
                boxes.Add(new CityExternalBox { Min = tmin, Max = tmax, Label = "station track" });
                footMin = math.min(footMin, tmin); footMax = math.max(footMax, tmax);
            }
            else
            {
                marker = LocalToWorld(ox, oz, yaw, spec.MarkerLocal);
                float r = math.max(1f, spec.MarkerRadius);
                float2 mmin = marker - new float2(r), mmax = marker + new float2(r);
                boxes.Add(new CityExternalBox { Min = mmin, Max = mmax, Label = "hv marker" });
                footMin = math.min(footMin, mmin); footMax = math.max(footMax, mmax);
            }
            boxes.Insert(0, new CityExternalBox { Min = new float2(x0, z0), Max = new float2(x1, z1), Label = "lot" });
            b.Max = new float2(x1, z1);
            b.TrackA = trackA; b.TrackB = trackB; b.MarkerPoint = marker;
            float h = layout.Site.HeightAt(new float2(ox, oz));
            b.Position = new float3(ox, h, oz);

            cand = new Candidate
            {
                Building = b,
                FootMin = footMin, FootMax = footMax,
                FootBoxes = boxes,
                TrackA = trackA, TrackB = trackB, MarkerPoint = marker,
            };
            // blocks touched by the footprint
            var blocks = new List<int>();
            QueryBlocks(idx, footMin, footMax, blocks);
            foreach (int bi in blocks)
            {
                if (bi < 0 || bi >= idx.BlockMin.Length) continue;
                foreach (var box in boxes)
                    if (Out.Overlap(box.Min, box.Max, idx.BlockMin[bi], idx.BlockMax[bi], 0.05f)) { cand.Blocks.Add(bi); break; }
            }
            int lotBlock = -1;
            foreach (int bi in blocks)
                if (bi >= 0 && bi < idx.BlockMin.Length && Out.Overlap(b.Min, b.Max, idx.BlockMin[bi], idx.BlockMax[bi], 0.05f)) { lotBlock = bi; break; }
            b.Block = lotBlock;
            return true;
        }

        private static float2 LocalToWorld(float ox, float oz, float yaw, float2 local)
        {
            float c = math.cos(yaw), s = math.sin(yaw);
            return new float2(ox + local.x * c + local.y * s, oz - local.x * s + local.y * c);
        }

        private static float StationTrackY(CitySite site, CityExternalBuilding b) =>
            site.HeightAt((b.Min + b.Max) * 0.5f);

        private static bool TerrainOk(CityLayout layout, Candidate cand, CityExternalKind kind, CityExternalBuildingSpec spec)
        {
            var site = layout.Site;
            var s = layout.Settings;
            var b = cand.Building;
            // building lot: dry and flat enough for a building lot (3x3 samples)
            for (int j = 0; j <= 2; j++)
                for (int i = 0; i <= 2; i++)
                {
                    float2 p = math.lerp(b.Min, b.Max, new float2(i * 0.5f, j * 0.5f));
                    if (site.WaterAt(p) > s.WaterDepth) return false;
                    if (site.SlopeAt(p) > s.UtilityMaxGrade) return false;
                }
            if (kind == CityExternalKind.Rail)
            {
                // the station prefab's 212 m track subnet sits at the building base height (it does not
                // follow the terrain); keep the whole track strip near the lot height or the rail piece
                // ends up snapping up/down to a track floating over / buried under the hillside
                float baseY = StationTrackY(site, b);
                for (int k = 0; k <= 8; k++)
                {
                    float2 p = math.lerp(cand.TrackA, cand.TrackB, k / 8f);
                    if (site.WaterAt(p) > s.WaterDepth) return false;
                    if (site.SlopeAt(p) > s.MaxGrade * 1.6f) return false;
                    if (math.abs(site.HeightAt(p) - baseY) > 2.5f) return false;
                }
            }
            else
            {
                if (site.WaterAt(cand.MarkerPoint) > s.WaterDepth) return false;
                if (site.SlopeAt(cand.MarkerPoint) > s.MaxGrade * 2.5f) return false;
            }
            return true;
        }

        private static bool SiteFree(CityLayout layout, Candidate cand, CityExternalKind kind, CityExternalBuildingSpec spec)
        {
            var site = layout.Site;
            var b = cand.Building;
            // dense lot sampling (~3 m): the long thin lots (station 100x16 m) must not contain or
            // touch any existing net / obstacle between the corners
            int nx = math.max(2, (int)math.ceil((b.Max.x - b.Min.x) / 3f));
            int nz = math.max(2, (int)math.ceil((b.Max.y - b.Min.y) / 3f));
            for (int j = 0; j <= nz; j++)
                for (int i = 0; i <= nx; i++)
                {
                    float2 p = math.lerp(b.Min, b.Max, new float2(i / (float)nx, j / (float)nz));
                    if (site.Occupied(p, 0.75f)) return false;
                }
            if (kind == CityExternalKind.Rail)
            {
                // the station prefab brings its own 212 m track subnet: keep the full track width
                // clear of every existing rail / road / object, not just a 1.5 m probe
                float trackR = math.max(3f, spec.TrackHalfWidth) + 0.75f;
                float len = math.distance(cand.TrackA, cand.TrackB);
                int steps = math.max(2, (int)math.ceil(len / 4f));
                for (int k = 0; k <= steps; k++)
                    if (site.Occupied(math.lerp(cand.TrackA, cand.TrackB, k / (float)steps), trackR)) return false;
            }
            else if (site.Occupied(cand.MarkerPoint, math.max(1f, spec.MarkerRadius) + 0.5f)) return false;
            return true;
        }

        private static bool FootprintHitsRoad(CityLayout layout, Index idx, Candidate cand, CityRoadEdge ownRoad)
        {
            var near = new List<CityRoadEdge>();
            foreach (var box in cand.FootBoxes)
            {
                near.Clear();
                QueryRoads(idx, layout, box.Min - new float2(4f), box.Max + new float2(4f), near);
                foreach (var e in near)
                {
                    if (ReferenceEquals(e, ownRoad)) continue;
                    float hw = math.max(e.Width * 0.5f, 3f);
                    if (Out.SegmentRectDistance(e.A.xz, e.D.xz, box.Min, box.Max) < hw + 0.15f) return true;
                }
            }
            return false;
        }

        private static bool FootprintBlocked(CityExternals ext, Candidate cand)
        {
            for (int i = 0; i < cand.FootBoxes.Count; i++)
                if (ext.Blocked(cand.FootBoxes[i].Min, cand.FootBoxes[i].Max, 0.5f)) return true;
            return false;
        }

        private static bool TryRoute(CityLayout layout, CityExternals ext, Index idx, CityExternalKind kind, CityExternalBuildingSpec spec,
            CityRoadEdge frontage, float2 from, float2 to, float2 endTangent, float2 fromTangent, Candidate cand, float routeHalf, float trackHalf,
            float startSkip, RailPathGrid railGrid, Dictionary<string, int> reasons, out Route route, out string why)
        {
            route = null;
            why = "";
            // Straight route first (the game accepted it at the outside connection); rails then try a curved
            // final approach or an A* route that follows gentle terrain around obstacles.
            if (kind == CityExternalKind.Rail)
            {
                var directRail = new List<float2> { from, to };
                if (EvalRoute(layout, ext, idx, kind, spec, frontage, directRail, cand, routeHalf, startSkip, false, out route, out string f1))
                    return true;
                Bump(reasons, "direct:" + RouteFailKey(f1));
                why = "direct:" + f1;
                float2 directDir = math.lengthsq(to - from) > 1e-4f ? math.normalize(to - from) : float2.zero;
                var curved = HermitePoints(from, to, directDir, endTangent);
                string f2 = "";
                if (curved.Count >= 2 && EvalRoute(layout, ext, idx, kind, spec, frontage, curved, cand, routeHalf, startSkip, false, out route, out f2))
                {
                    route.Curved = true;
                    return true;
                }
                Bump(reasons, "curve:" + RouteFailKey(f2));
                if (railGrid != null)
                {
                    if (railGrid.TryPath(layout, frontage, cand, from, to, startSkip, out var aPath, out string af))
                    {
                        if (EvalRoute(layout, ext, idx, kind, spec, frontage, aPath, cand, routeHalf, startSkip, true, out route, out string f3))
                            return true;
                        Bump(reasons, "astar:" + RouteFailKey(f3));
                        if (why == "" || why.StartsWith("direct:")) why = "astar:" + f3;
                    }
                    else
                    {
                        Bump(reasons, "astar:" + af);
                        if (why == "" || why.StartsWith("direct:")) why = "astar:" + af;
                    }
                }
                // rail routes end here: the A* path is the general detour; the road-edge waypoint
                // heuristics below exist for straight high-voltage spans and would only add noise here
                return false;
            }
            else
            {
                var direct = new List<float2> { from, to };
                if (EvalRoute(layout, ext, idx, kind, spec, frontage, direct, cand, routeHalf, startSkip, false, out route, out string f3))
                    return true;
                Bump(reasons, "direct:" + RouteFailKey(f3));
                why = "direct:" + f3;
                if (railGrid != null)
                {
                    if (railGrid.TryPath(layout, frontage, cand, from, to, startSkip, out var aPath, out string af))
                    {
                        if (EvalRoute(layout, ext, idx, kind, spec, frontage, aPath, cand, routeHalf, startSkip, true, out route, out string f3a))
                            return true;
                        Bump(reasons, "astar:" + RouteFailKey(f3a));
                        if (why.StartsWith("direct:")) why = "astar:" + f3a;
                    }
                    else
                    {
                        Bump(reasons, "astar:" + af);
                        if (why.StartsWith("direct:")) why = "astar:" + af;
                    }
                }
            }
            // (V8) high-voltage lines often continue past the outside link's inland node as the map's
            // existing HV corridor; leave that corridor perpendicular first so the new line does not
            // run along the existing one.
            bool canDepart = false;
            float2 departNormal = float2.zero;
            if (kind == CityExternalKind.Power && math.lengthsq(fromTangent) > 0.25f)
            {
                float2 t = math.normalize(fromTangent);
                departNormal = new float2(-t.y, t.x);
                canDepart = true;
            }
            // cross a nearby road edge away from the frontage edge's node, then approach the marker from
            // inside the block (needed when a direct line only clips the frontage road near the marker)
            {
                var nearEdges = new List<CityRoadEdge>();
                QueryRoads(idx, layout, to - new float2(360f), to + new float2(360f), nearEdges);
                nearEdges.RemoveAll(e => e.Class == CityRoadClass.Highway || e.GridKind < 0 || ReferenceEquals(e, frontage));
                nearEdges.Sort((a, b) => math.distancesq(MidOf(a), to).CompareTo(math.distancesq(MidOf(b), to)));
                int triedNear = 0;
                foreach (var e in nearEdges)
                {
                    if (triedNear++ >= 3) break;
                    float2 p0 = e.A.xz, p1 = e.D.xz;
                    foreach (float tt in new[] { 0.5f })
                    {
                        float2 wp = math.lerp(p0, p1, tt);
                        if (math.distance(wp, to) < 12f) continue;
                        var via1 = new List<float2> { from, wp, to };
                        if (canDepart)
                        {
                            float side = math.dot(wp - from, departNormal) >= 0f ? 1f : -1f;
                            float2 dep = from + departNormal * (side * 28f);
                            via1 = new List<float2> { from, dep, wp, to };
                        }
                        if (EvalRoute(layout, ext, idx, kind, spec, frontage, via1, cand, routeHalf, startSkip, true, out route, out string fn))
                            return true;
                        Bump(reasons, "near:" + RouteFailKey(fn));
                        if (why == "") why = "near:" + fn;
                    }
                }
            }
            // bend just beyond one end of the frontage road piece (cross an adjacent road piece or empty
            // land outside the frontage segment, then approach the marker from behind the building)
            float2 fa = frontage.A.xz, fb = frontage.D.xz;
            float2 fdir = fb - fa;
            float flen = math.length(fdir);
            if (flen > 1f)
            {
                fdir /= flen;
                float2 fmid0 = (fa + fb) * 0.5f;
                float[] offs = { 55f };
                foreach (float sgn in new[] { -1f, 1f })
                    foreach (float off in offs)
                    {
                        float2 wp = fmid0 + fdir * (sgn * (flen * 0.5f + off));
                        var via0 = new List<float2> { from, wp, to };
                        if (EvalRoute(layout, ext, idx, kind, spec, frontage, via0, cand, routeHalf, startSkip, true, out route, out string fg))
                            return true;
                        Bump(reasons, "bend:" + RouteFailKey(fg));
                        if (why == "") why = "bend:" + fg;
                    }
            }
            // fallback: bend through a crossing point on an adjacent road piece of the same road line
            var line = SameLineEdges(layout, frontage);
            if (line.Count == 0) { Bump(reasons, "no line"); return false; }
            float2 fmid = (frontage.A.xz + frontage.D.xz) * 0.5f;
            line.Sort((a, b) => math.distancesq(MidOf(a), fmid).CompareTo(math.distancesq(MidOf(b), fmid)));
            int tried = 0;
            foreach (var e in line)
            {
                if (tried++ >= 2) break;
                float2 p0 = e.A.xz, p1 = e.D.xz;
                for (int f = 0; f < 1; f++)
                {
                    float t = 0.5f;
                    float2 wp = math.lerp(p0, p1, t);
                    if (math.distancesq(wp, fmid) < 4f) continue;
                    var via = new List<float2> { from, wp, to };
                    if (EvalRoute(layout, ext, idx, kind, spec, frontage, via, cand, routeHalf, startSkip, true, out route, out string f4))
                        return true;
                    Bump(reasons, "via:" + RouteFailKey(f4));
                    if (why == "") why = "via:" + f4;
                }
            }
            return false;
        }

        private static string RouteFailKey(string s)
        {
            if (string.IsNullOrEmpty(s)) return "?";
            int i = s.IndexOf(' ');
            return i > 0 ? s.Substring(0, i) : s;
        }

        private static void Bump(Dictionary<string, int> reasons, string key)
        {
            if (reasons == null) return;
            reasons.TryGetValue(key, out int n);
            reasons[key] = n + 1;
        }

        private static List<float2> HermitePoints(float2 p0, float2 p3, float2 t0, float2 t1)
        {
            var result = new List<float2>();
            float d = math.distance(p0, p3);
            if (d < 1f) return result;
            if (math.lengthsq(t0) < 0.25f) t0 = (p3 - p0) / d;
            if (math.lengthsq(t1) < 0.25f) t1 = (p3 - p0) / d;
            t0 = math.normalize(t0); t1 = math.normalize(t1);
            float k0 = math.min(d * 0.30f, 32f);
            float k1 = math.min(d * 0.30f, 40f);
            float2 p1 = p0 + t0 * k0;
            float2 p2 = p3 - t1 * k1;
            int n = math.clamp((int)math.ceil(d / 24f), 8, 48);
            float2 prev = p0;
            result.Add(p0);
            for (int i = 1; i <= n; i++)
            {
                float t = i / (float)n, u = 1f - t;
                float2 p = p0 * (u * u * u) + p1 * (3f * u * u * t) + p2 * (3f * u * t * t) + p3 * (t * t * t);
                if (math.distance(prev, p) > 0.35f) { result.Add(p); prev = p; }
            }
            if (math.distance(result[result.Count - 1], p3) > 0.05f) result.Add(p3);
            else result[result.Count - 1] = p3;
            return result;
        }

        private static float2 MidOf(CityRoadEdge e) => (e.A.xz + e.D.xz) * 0.5f;

        private static List<CityRoadEdge> SameLineEdges(CityLayout layout, CityRoadEdge frontage)
        {
            var list = new List<CityRoadEdge>();
            if (frontage == null) return list;
            var p0 = frontage.A.xz; var p1 = frontage.D.xz;
            bool horizontal = math.abs(p1.x - p0.x) >= math.abs(p1.y - p0.y);
            float line = horizontal ? (p0.y + p1.y) * 0.5f : (p0.x + p1.x) * 0.5f;
            foreach (var e in layout.Roads)
            {
                if (ReferenceEquals(e, frontage) || e.Class == CityRoadClass.Highway || e.GridKind < 0) continue;
                var q0 = e.A.xz; var q1 = e.D.xz;
                bool h = math.abs(q1.x - q0.x) >= math.abs(q1.y - q0.y);
                if (h != horizontal) continue;
                float l = h ? (q0.y + q1.y) * 0.5f : (q0.x + q1.x) * 0.5f;
                if (math.abs(l - line) > 2f) continue;
                list.Add(e);
            }
            return list;
        }

        private static bool EvalRoute(CityLayout layout, CityExternals ext, Index idx, CityExternalKind kind, CityExternalBuildingSpec spec,
            CityRoadEdge frontage, List<float2> raw, Candidate cand, float routeHalf, float startSkip, bool waypoint,
            out Route route, out string fail)
        {
            route = null;
            fail = "";
                        var site = layout.Site;
            var settings = layout.Settings;
            var pts = new List<float2>();
            foreach (var p in raw)
                if (pts.Count == 0 || math.distance(pts[pts.Count - 1], p) > 0.25f) pts.Add(p);
            if (pts.Count < 2) { fail = "short"; return false; }
            float total = 0f;
            float maxSegM = kind == CityExternalKind.Power ? 8000f : 5000f;
            float maxTotalM = kind == CityExternalKind.Power ? 8000f : 6000f;
            for (int i = 1; i < pts.Count; i++)
            {
                float d = math.distance(pts[i - 1], pts[i]);
                if (d < 0.25f) { fail = "zero"; return false; }
                if (d > maxSegM) { fail = "length"; return false; }
                total += d;
            }
            if (total > maxTotalM) { fail = "long"; return false; }

            var r = new Route { Points = pts, Length = total, Waypoint = waypoint };
            // road crossings / conflicts and corridor checks against planned objects
            foreach (var seg in CandidateSegments(pts, routeHalf))
            {
                var near = new List<CityRoadEdge>();
                QueryRoads(idx, layout, seg.Min - new float2(1f), seg.Max + new float2(1f), near);
                foreach (var e in near)
                {
                    if (e.Class == CityRoadClass.Highway)
                    {
                        float dh = Out.SegmentSegmentDistance(seg.A, seg.B, e.A.xz, e.D.xz);
                        if (dh < routeHalf + e.Width * 0.5f + 0.1f) { fail = "highway"; return false; }
                        continue;
                    }
                    float sum = routeHalf + math.max(e.Width * 0.5f, 3f);
                    float dist = Out.SegmentSegmentDistance(seg.A, seg.B, e.A.xz, e.D.xz);
                    if (dist >= sum) continue;
                    bool crosses = Out.SegmentsIntersect(seg.A, seg.B, e.A.xz, e.D.xz) || dist < 0.15f;
                    if (ReferenceEquals(e, frontage)) { fail = $"frontage#{e.Index} w{e.Width:F0} ({e.A.x:F0},{e.A.z:F0})->({e.D.x:F0},{e.D.z:F0}) seg ({seg.A.x:F0},{seg.A.y:F0})->({seg.B.x:F0},{seg.B.y:F0}) d{dist:F1}<{sum:F1}"; return false; } // never cut / touch the own frontage
                    if (!crosses) { fail = $"parallel#{e.Index} w{e.Width:F0} g{e.GridKind} ({e.A.x:F0},{e.A.z:F0})->({e.D.x:F0},{e.D.z:F0}) seg ({seg.A.x:F0},{seg.A.y:F0})->({seg.B.x:F0},{seg.B.y:F0}) d{dist:F1}<{sum:F1}"; return false; } // parallel overlap too close: reject
                    r.Crossed.Add(e);
                    if (r.Crossed.Count > 6) { fail = "cross>6"; return false; }
                }
                // other external boxes / nets planned so far
                foreach (var box in ext.Boxes)
                {
                    if (Out.SegmentRectDistance(seg.A, seg.B, box.Min, box.Max) < routeHalf + 0.35f) { fail = "external"; return false; }
                }
                // own lot must stay clear (the track endpoint / HV marker lies outside the lot)
                var b = cand.Building;
                if (Out.SegmentRectDistance(seg.A, seg.B, b.Min, b.Max) < routeHalf + 0.15f) { fail = "ownlot"; return false; }
                // blocks touched
                var blocks = new List<int>();
                QueryBlocks(idx, seg.Min, seg.Max, blocks);
                foreach (int bi in blocks)
                    if (bi >= 0 && bi < idx.BlockMin.Length && Out.SegmentRectDistance(seg.A, seg.B, idx.BlockMin[bi], idx.BlockMax[bi]) < routeHalf + 0.25f)
                        r.Blocks.Add(bi);
            }

            // terrain, existing site nets / obstacles, slope
            float step = 4f;
            for (int s = 0; s < pts.Count - 1; s++)
            {
                float2 a = pts[s], b = pts[s + 1];
                float len = math.distance(a, b);
                int n = math.max(1, (int)math.ceil(len / step));
                for (int k = 0; k <= n; k++)
                {
                    float2 p = math.lerp(a, b, k / (float)n);
                    float df = math.distance(p, pts[0]);
                    float dt = math.distance(p, pts[pts.Count - 1]);
                    if (df < startSkip || dt < 8f) continue;
                    if (site.WaterAt(p) > settings.WaterDepth) { fail = "water"; return false; }
                    if (site.SlopeAt(p) > r.MaxSlope) r.MaxSlope = site.SlopeAt(p);
                    float ownHalf = kind == CityExternalKind.Rail ? routeHalf + 0.5f : 2f;
                    if (site.Occupied(p, ownHalf)) { fail = $"existing ({p.x:F0},{p.y:F0}) routed {s}/{pts.Count - 1}"; return false; }
                }
            }
            route = r;
            return true;
        }

        private struct Seg
        {
            public float2 A, B, Min, Max;
        }

        private static IEnumerable<Seg> CandidateSegments(List<float2> pts, float half)
        {
            for (int i = 0; i < pts.Count - 1; i++)
            {
                float2 a = pts[i], b = pts[i + 1];
                yield return new Seg { A = a, B = b, Min = math.min(a, b) - new float2(half), Max = math.max(a, b) + new float2(half) };
            }
        }

        private static void AddRouteBoxes(CityExternals ext, List<float2> pts, float half, string label)
        {
            for (int i = 0; i < pts.Count - 1; i++)
            {
                float2 a = pts[i], b = pts[i + 1];
                float2 mn = math.min(a, b), mx = math.max(a, b);
                ext.Boxes.Add(new CityExternalBox { Min = mn - new float2(half), Max = mx + new float2(half), Label = label });
            }
        }

        private static List<CityExternalNet> SplitRoute(CityLayout layout, CityExternalKind kind, List<float2> pts, float half,
            float startY = float.NaN, float endY = float.NaN)
        {
            var list = new List<CityExternalNet>();
            int segs = pts.Count - 1;
            if (segs < 1) return list;
            var cum = new float[pts.Count];
            float total = 0f;
            for (int i = 0; i < segs; i++) { total += math.distance(pts[i], pts[i + 1]); cum[i + 1] = total; }
            if (total < 0.5f) return list;
            string asset0 = kind == CityExternalKind.Rail ? RailAsset : PowerAsset;
            string category0 = kind == CityExternalKind.Rail ? RailCategory : PowerCategory;
            string[] fallbacks0 = kind == CityExternalKind.Rail
                ? new[] { "Double Train Track - Twoway", "Twoway Train Track" }
                : new[] { "High-voltage Line" };
            if (kind != CityExternalKind.Rail)
            {
                // high-voltage spans stay straight and keep every polyline vertex (waypoint) sharp
                for (int i = 0; i < segs; i++)
                {
                    float2 a0 = pts[i], b0 = pts[i + 1];
                    float segLen = math.distance(a0, b0);
                    if (segLen < 0.25f) continue;
                    int n = math.max(1, (int)math.ceil(segLen / 160f));
                    for (int q = 0; q < n; q++)
                    {
                        float2 a = math.lerp(a0, b0, q / (float)n);
                        float2 b = math.lerp(a0, b0, (q + 1) / (float)n);
                        float3 pa = new float3(a.x, layout.Site.HeightAt(a), a.y);
                        float3 pd = new float3(b.x, layout.Site.HeightAt(b), b.y);
                        list.Add(new CityExternalNet
                        {
                            Kind = kind, A = pa, B = math.lerp(pa, pd, 1f / 3f), C = math.lerp(pa, pd, 2f / 3f), D = pd,
                            Asset = asset0, Category = category0, Fallbacks = fallbacks0, HalfWidth = half,
                        });
                    }
                }
                return list;
            }
            int pieces = math.max(1, (int)math.ceil(total / MaxRoutePieceM));
            float step = total / pieces;

            float2 PointAt(float at)
            {
                at = math.clamp(at, 0f, total);
                int i = 0;
                while (i < segs - 1 && cum[i + 1] < at) i++;
                float segLen = cum[i + 1] - cum[i];
                float t = segLen > 1e-5f ? math.clamp((at - cum[i]) / segLen, 0f, 1f) : 0f;
                return math.lerp(pts[i], pts[i + 1], t);
            }
            float2 TangentAt(float at, bool forward)
            {
                at = math.clamp(at, 0f, total);
                float a0 = math.clamp(at - 3f, 0f, total), a1 = math.clamp(at + 3f, 0f, total);
                float2 d = PointAt(a1) - PointAt(a0);
                if (math.lengthsq(d) > 1e-4f) return math.normalize(d);
                int i = 0;
                while (i < segs - 1 && cum[i + 1] < at - 0.05f) i++;
                if (!forward && i > 0 && cum[i] >= at - 0.05f) i--;
                float2 d2 = pts[i + 1] - pts[i];
                return math.lengthsq(d2) > 1e-6f ? math.normalize(d2) : new float2(1f, 0f);
            }

            string asset = asset0;
            string category = category0;
            string[] fallbacks = fallbacks0;
            for (int k = 0; k < pieces; k++)
            {
                float d0 = k * step, d1 = k == pieces - 1 ? total : (k + 1) * step;
                float2 a = PointAt(d0), b = PointAt(d1);
                float len = math.distance(a, b);
                if (len < 0.25f) continue;
                float2 ta = TangentAt(d0, true);
                float2 tb = TangentAt(k == pieces - 1 ? d1 - 0.01f : d1, false);
                if (kind != CityExternalKind.Rail)
                {
                    ta = tb = (b - a) / len; // straight high-voltage spans
                }
                float ya = layout.Site.HeightAt(a), yd = layout.Site.HeightAt(b);
                if (float.IsFinite(startY) && float.IsFinite(endY) && total > 0.5f)
                {
                    ya = math.lerp(startY, endY, d0 / total);
                    yd = math.lerp(startY, endY, d1 / total);
                }
                float3 pa = new float3(a.x, ya, a.y);
                float3 pd = new float3(b.x, yd, b.y);
                float m = len / 3f;
                float3 pb = new float3(pa.x + ta.x * m, math.lerp(pa.y, pd.y, 1f / 3f), pa.z + ta.y * m);
                float3 pc = new float3(pd.x - tb.x * m, math.lerp(pa.y, pd.y, 2f / 3f), pd.z - tb.y * m);
                list.Add(new CityExternalNet
                {
                    Kind = kind, A = pa, B = pb, C = pc, D = pd,
                    Asset = asset, Category = category, Fallbacks = fallbacks, HalfWidth = half,
                });
            }
            return list;
        }

        private static void CarveRoads(CityLayout layout, HashSet<CityRoadEdge> remove)
        {
            if (remove == null || remove.Count == 0) return;
            // never remove an external building's frontage road
            foreach (var b in layout.External?.Buildings ?? new List<CityExternalBuilding>())
                remove.Remove(b.Frontage);
            if (remove.Count == 0) return;
            layout.Roads.RemoveAll(e => remove.Contains(e));
            for (int i = 0; i < layout.Roads.Count; i++) layout.Roads[i].Index = i;
            RecountRoads(layout);
        }

        public static void RecountRoads(CityLayout layout)
        {
            var st = layout.Stats;
            int eh = 0, ea = 0, ec = 0, el = 0;
            double mh = 0, ma = 0, mc = 0, ml = 0;
            foreach (var ch in layout.Chunks) { ch.EdgeCount = 0; ch.RoadM = 0f; }
            foreach (var e in layout.Roads)
            {
                switch (e.Class)
                {
                    case CityRoadClass.Highway: eh++; mh += e.LengthM; break;
                    case CityRoadClass.Arterial: ea++; ma += e.LengthM; break;
                    case CityRoadClass.Collector: ec++; mc += e.LengthM; break;
                    default: el++; ml += e.LengthM; break;
                }
                if (e.Chunk >= 0 && e.Chunk < layout.Chunks.Count)
                {
                    layout.Chunks[e.Chunk].EdgeCount++;
                    layout.Chunks[e.Chunk].RoadM += e.LengthM;
                }
            }
            st.EdgesHighway = eh; st.EdgesArterial = ea; st.EdgesCollector = ec; st.EdgesLocal = el;
            st.RoadMHighway = mh; st.RoadMArterial = ma; st.RoadMCollector = mc; st.RoadMLocal = ml;
            st.RoadM = mh + ma + mc + ml;
        }

        private static Index BuildIndex(CityLayout layout)
        {
            var site = layout.Site;
            float2 mn = site != null ? site.Min : layout.BuildMin - new float2(800f);
            float2 mx = site != null ? site.Max : layout.BuildMax + new float2(800f);
            mn -= new float2(120f); mx += new float2(120f);
            var idx = new Index { Min = mn, Max = mx, Bucket = 90f };
            idx.Nx = math.max(1, (int)math.ceil((mx.x - mn.x) / idx.Bucket));
            idx.Nz = math.max(1, (int)math.ceil((mx.y - mn.y) / idx.Bucket));
            idx.Roads = new List<int>[idx.Nx * idx.Nz];
            idx.Blocks = new List<int>[idx.Nx * idx.Nz];
            idx.BlockMin = new float2[layout.Blocks.Count];
            idx.BlockMax = new float2[layout.Blocks.Count];
            for (int i = 0; i < layout.Roads.Count; i++)
            {
                var e = layout.Roads[i];
                float2 a = e.A.xz, b = e.D.xz;
                float hw = math.max(e.Width * 0.5f, 3f) + 12f;
                Insert(idx.Roads, idx, math.min(a, b) - new float2(hw), math.max(a, b) + new float2(hw), i);
            }
            for (int i = 0; i < layout.Blocks.Count; i++)
            {
                var b = layout.Blocks[i];
                if (b.Ring == null || b.Ring.Length == 0) { idx.BlockMin[i] = idx.BlockMax[i] = b.Center; continue; }
                float2 bmn = b.Ring[0], bmx = b.Ring[0];
                foreach (var p in b.Ring) { bmn = math.min(bmn, p); bmx = math.max(bmx, p); }
                idx.BlockMin[i] = bmn; idx.BlockMax[i] = bmx;
                Insert(idx.Blocks, idx, bmn - new float2(4f), bmx + new float2(4f), i);
            }
            return idx;
        }

        private static void Insert(List<int>[] buckets, Index idx, float2 mn, float2 mx, int id)
        {
            int x0 = BucketX(idx, mn.x), x1 = BucketX(idx, mx.x), z0 = BucketZ(idx, mn.y), z1 = BucketZ(idx, mx.y);
            for (int z = z0; z <= z1; z++)
                for (int x = x0; x <= x1; x++)
                    (buckets[z * idx.Nx + x] ?? (buckets[z * idx.Nx + x] = new List<int>())).Add(id);
        }

        private static int BucketX(Index i, float x) => math.clamp((int)math.floor((x - i.Min.x) / i.Bucket), 0, i.Nx - 1);
        private static int BucketZ(Index i, float z) => math.clamp((int)math.floor((z - i.Min.y) / i.Bucket), 0, i.Nz - 1);

        private static void QueryRoads(Index idx, CityLayout layout, float2 mn, float2 mx, List<CityRoadEdge> outList)
        {
            var ids = new HashSet<int>();
            int x0 = BucketX(idx, mn.x), x1 = BucketX(idx, mx.x), z0 = BucketZ(idx, mn.y), z1 = BucketZ(idx, mx.y);
            for (int z = z0; z <= z1; z++)
                for (int x = x0; x <= x1; x++)
                {
                    var b = idx.Roads[z * idx.Nx + x];
                    if (b == null) continue;
                    foreach (int id in b)
                        if (id >= 0 && id < layout.Roads.Count && ids.Add(id)) outList.Add(layout.Roads[id]);
                }
        }

        private static void QueryBlocks(Index idx, float2 mn, float2 mx, List<int> outList)
        {
            var seen = new HashSet<int>();
            int x0 = BucketX(idx, mn.x), x1 = BucketX(idx, mx.x), z0 = BucketZ(idx, mn.y), z1 = BucketZ(idx, mx.y);
            for (int z = z0; z <= z1; z++)
                for (int x = x0; x <= x1; x++)
                {
                    var b = idx.Blocks[z * idx.Nx + x];
                    if (b == null) continue;
                    foreach (int id in b) if (seen.Add(id)) outList.Add(id);
                }
        }
    }
}
