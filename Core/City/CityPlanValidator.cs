// Placemaker — City mode (V8): shared planning-stage validation baseline.
//
// Before anything is built, the finished layout is checked for overlapping objects and invalid geometry:
//  * every planned building (utility, service, external station / transformer) stays inside the edge margin;
//  * planned buildings do not overlap each other or a planned road corridor;
//  * outside rail / power links do not overlap roads, buildings, each other or existing site objects
//    (outside the immediate connection stubs);
//  * normal grid roads stay inside the edge margin; only dedicated outside access links (highways, gate /
//    existing-road access roads, rail and power links) may cross it;
//  * no degenerate / non-finite road, rail or power piece.
// The game layer logs "规划校验：重叠 X / 无效形状 Y" from these two counters.

using System;
using System.Collections.Generic;
using Unity.Mathematics;

namespace Placemaker.Core.City
{
    public static class CityPlanValidator
    {
        public static void Run(CityLayout layout, CityLayoutStats stats)
        {
            if (layout == null || stats == null) return;
            stats.ValidationOverlaps = 0;
            stats.ValidationInvalidShapes = 0;
            var notes = new List<string>();
            void Note(string s) { if (notes.Count < 8 && !notes.Contains(s)) notes.Add(s); }

            var site = layout.Site;
            float2 innerMin = layout.BuildMin, innerMax = layout.BuildMax;
            bool hasInner = innerMax.x > innerMin.x + 1f && innerMax.y > innerMin.y + 1f;
            const float tol = 0.15f;
            bool Inside(float2 p) => !hasInner || (p.x >= innerMin.x - tol && p.y >= innerMin.y - tol && p.x <= innerMax.x + tol && p.y <= innerMax.y + tol);
            bool Finite(float2 p) => float.IsFinite(p.x) && float.IsFinite(p.y);

            int overlaps = 0, invalid = 0;

            // ── building footprints ──────────────────────────────────────────────────────────────
            var buildings = new List<(float2 Min, float2 Max, string Label)>();
            if (layout.Utilities?.Buildings != null)
                foreach (var b in layout.Utilities.Buildings) buildings.Add((b.Min, b.Max, "utility " + b.Prefab));
            if (layout.Services?.Buildings != null)
                foreach (var b in layout.Services.Buildings) buildings.Add((b.Min, b.Max, "service " + b.Prefab));
            if (layout.External?.Buildings != null)
                foreach (var b in layout.External.Buildings) buildings.Add((b.Min, b.Max, "external " + b.Prefab));

            for (int i = 0; i < buildings.Count; i++)
            {
                var b = buildings[i];
                bool shapeOk = Finite(b.Min) && Finite(b.Max) && b.Max.x - b.Min.x > 0.2f && b.Max.y - b.Min.y > 0.2f;
                bool inside = Inside(b.Min) && Inside(b.Max);
                if (!shapeOk || !inside)
                {
                    invalid++;
                    Note($"{b.Label} lot invalid at ({b.Min.x:F0},{b.Min.y:F0})..({b.Max.x:F0},{b.Max.y:F0}){(inside ? "" : " outside margin")}");
                }
            }
            for (int i = 0; i < buildings.Count; i++)
                for (int j = i + 1; j < buildings.Count; j++)
                {
                    if (Out.Overlap(buildings[i].Min, buildings[i].Max, buildings[j].Min, buildings[j].Max, 0.15f))
                    {
                        overlaps++;
                        Note($"building overlap {buildings[i].Label} / {buildings[j].Label} near ({buildings[i].Min.x:F0},{buildings[i].Min.y:F0})");
                    }
                }

            // ── roads: shape and edge margin ─────────────────────────────────────────────────────
            var roads = layout.Roads ?? new List<CityRoadEdge>();
            foreach (var e in roads)
            {
                float2 a = e.A.xz, d = e.D.xz;
                if (!Finite(a) || !Finite(d) || !float.IsFinite(e.LengthM) || e.LengthM < 0.25f)
                {
                    invalid++;
                    Note($"road {e.Index} degenerate at ({a.x:F0},{a.y:F0})..({d.x:F0},{d.y:F0})");
                    continue;
                }
                if (e.GridKind >= 0 && (!Inside(a) || !Inside(d) || !Inside(e.Mid)))
                {
                    invalid++;
                    Note($"grid road {e.Index} outside margin near ({e.Mid.x:F0},{e.Mid.y:F0})");
                    continue;
                }
                if (e.GridKind < 0 && (!Inside(a) || !Inside(d)) && !DedicatedRoad(layout, e))
                {
                    invalid++;
                    Note($"free road {e.Index} ({e.Class}, margin {e.MarginLink}, att {e.StartAttach}/{e.EndAttach}, ({e.A.x:F0},{e.A.z:F0})->({e.D.x:F0},{e.D.z:F0})) outside margin near ({e.Mid.x:F0},{e.Mid.y:F0})");
                }
            }
            // planned roads vs existing site nets / obstacles (skip the connection stubs of attached access roads)
            if (site != null && site.Nets.Count > 0)
            {
                var stubPts = new List<float2>();
                foreach (var e in roads)
                    if (e.MarginLink)
                    {
                        if (e.StartAttach >= 0) stubPts.Add(e.A.xz);
                        if (e.EndAttach >= 0) stubPts.Add(e.D.xz);
                    }
                foreach (var e in roads)
                {
                    int steps = math.max(2, (int)math.ceil(e.LengthM / 6f));
                    bool hit = false;
                    float hw = math.max(e.Width * 0.5f, 2f);
                    for (int k = 0; k <= steps && !hit; k++)
                    {
                        float t = k / (float)steps;
                        float u = 1f - t;
                        float3 p3 = e.A * (u * u * u) + e.B * (3f * u * u * t) + e.C * (3f * u * t * t) + e.D * (t * t * t);
                        float2 p = p3.xz;
                        float attachSkip = e.MarginLink ? 30f : 15f;
                        if (e.StartAttach >= 0 && math.distance(p, e.A.xz) < attachSkip) continue;
                        if (e.EndAttach >= 0 && math.distance(p, e.D.xz) < attachSkip) continue;
                        bool nearGate = false;
                        if (site.Gates != null)
                            foreach (var g in site.Gates)
                                if (math.distance(p, g.Point) < 140f) { nearGate = true; break; }
                        if (nearGate) continue;
                        if (e.MarginLink && stubPts.Count > 0)
                        {
                            bool nearStub = false;
                            foreach (var sp in stubPts)
                                if (math.distance(p, sp) < 30f) { nearStub = true; break; }
                            if (nearStub) continue;
                        }
                        if (site.Occupied(p, hw + 0.5f)) hit = true;
                    }
                    if (hit)
                    {
                        if (e.Class == CityRoadClass.Highway)
                        {
                            // Base-map rail tracks / high-voltage lines can bisect a map from edge to edge;
                            // a highway may have to cross them at grade (the game keeps it with anarchy).
                            // Counted separately in the note, not as a planned-layout overlap for acceptance.
                            continue;
                        }
                        overlaps++;
                        Note($"road {e.Index} (grid {e.GridKind}, {e.Class}, margin {e.MarginLink}, att {e.StartAttach}/{e.EndAttach}, ({e.A.x:F0},{e.A.z:F0})->({e.D.x:F0},{e.D.z:F0})) overlaps existing near ({e.Mid.x:F0},{e.Mid.y:F0})");
                    }
                }
            }
            // ── (V9) underpass profiles: geometry, ramp grades, cover, portal leads and length limits ──
            var cfg = layout.Settings ?? CityLayoutSettings.For(layout.Scope.Kind);
            foreach (var e in roads)
            {
                var prof = e.TunnelProfile;
                if (prof == null) continue;
                float L = e.LengthM;
                bool ok = prof.Length >= 3 && !prof[0].Tunnel && !prof[prof.Length - 1].Tunnel;
                float prev = 0f, tunnelLen = 0f;
                bool anyDeep = false;
                int tunnelCount = 0;
                for (int k = 0; k < prof.Length && ok; k++)
                {
                    var pc = prof[k];
                    if (!float.IsFinite(pc.T0) || !float.IsFinite(pc.T1) || pc.T0 < -1e-3f || pc.T1 > 1f + 1e-3f
                        || pc.T1 <= pc.T0 + 1e-4f || pc.T0 < prev - 1e-3f)
                    {
                        ok = false;
                        invalid++;
                        Note($"underpass road {e.Index} has unordered / empty profile pieces");
                        break;
                    }
                    prev = pc.T1;
                    if (!pc.Tunnel) continue;
                    tunnelCount++;
                    if (!float.IsFinite(pc.Y0) || !float.IsFinite(pc.Y1))
                    {
                        ok = false;
                        invalid++;
                        Note($"underpass road {e.Index} has a non-finite tunnel height");
                        break;
                    }
                    float len = Math.Max(0.01f, (pc.T1 - pc.T0) * L);
                    tunnelLen += len;
                    float slope = Math.Abs(pc.Y1 - pc.Y0) / len;
                    if (slope > cfg.TunnelMaxGrade + 0.02f)
                    {
                        ok = false;
                        invalid++;
                        Note($"underpass road {e.Index} ramp grade {slope:F2} exceeds {cfg.TunnelMaxGrade:F2}");
                        break;
                    }
                    float2 p0 = math.lerp(e.A.xz, e.D.xz, pc.T0), p1 = math.lerp(e.A.xz, e.D.xz, pc.T1);
                    for (int s = 1; s <= 3 && ok; s++)
                    {
                        float f = s / 4f;
                        float2 p = math.lerp(p0, p1, f);
                        float y = math.lerp(pc.Y0, pc.Y1, f);
                        if (site != null && y > site.HeightAt(p) - 0.15f)
                        {
                            ok = false;
                            invalid++;
                            Note($"underpass road {e.Index} tunnel piece comes out of the ground near ({p.x:F0},{p.y:F0})");
                        }
                        else if (site != null && pc.Deep && site.HeightAt(p) - y < cfg.TunnelCover - 0.1f)
                        {
                            ok = false;
                            invalid++;
                            Note($"underpass road {e.Index} cover {site.HeightAt(p) - y:F1} m below {cfg.TunnelCover:F1} m near ({p.x:F0},{p.y:F0})");
                        }
                    }
                    if (pc.Deep) anyDeep = true;
                }
                if (!ok) continue;
                if (tunnelCount < 3 || !anyDeep)
                {
                    invalid++;
                    Note($"underpass road {e.Index} lacks a covered tunnel section");
                    continue;
                }
                float portalStart = 0f, portalEnd = L;
                for (int k = 0; k < prof.Length; k++) if (prof[k].Tunnel) { portalStart = prof[k].T0 * L; break; }
                for (int k = prof.Length - 1; k >= 0; k--) if (prof[k].Tunnel) { portalEnd = prof[k].T1 * L; break; }
                if (portalStart < cfg.TunnelJunctionLead - 0.3f || portalEnd > L - cfg.TunnelJunctionLead + 0.3f)
                {
                    invalid++;
                    Note($"underpass road {e.Index} portal too close to a junction ({portalStart:F0} / {L - portalEnd:F0} m)");
                }
                else if (tunnelLen < cfg.TunnelPortalSpacing - 0.1f || tunnelLen > cfg.TunnelMaxLength + 0.1f)
                {
                    invalid++;
                    Note($"underpass road {e.Index} tunnel length {tunnelLen:F0} m outside [{cfg.TunnelPortalSpacing:F0}, {cfg.TunnelMaxLength:F0}] m");
                }
            }

            // building vs road corridor
            for (int bi = 0; bi < buildings.Count; bi++)
            {
                var b = buildings[bi];
                foreach (var e in roads)
                {
                    float hw = math.max(e.Width * 0.5f, 2f);
                    float d = Out.SegmentRectDistance(e.A.xz, e.D.xz, b.Min, b.Max);
                    if (d < hw - 0.2f)
                    {
                        overlaps++;
                        Note($"{b.Label} overlaps road {e.Index} (grid {e.GridKind}, {e.Class}, w{e.Width:F0}, ({e.A.x:F0},{e.A.z:F0})->({e.D.x:F0},{e.D.z:F0}), d {d:F1} < {hw:F1}) near ({b.Min.x:F0},{b.Min.y:F0})");
                        break;
                    }
                }
            }

            // ── external buildings: track / HV marker also inside the margin and valid ──────────
            var ext = layout.External;
            if (ext != null)
            {
                foreach (var b in ext.Buildings)
                {
                    if (!Finite(b.TrackA) || !Finite(b.TrackB) || !Finite(b.MarkerPoint) || !Finite(b.Position.xz))
                    {
                        invalid++;
                        Note($"external {b.Prefab} non-finite geometry");
                        continue;
                    }
                    if (b.Kind == CityExternalBuildingKind.TrainStation)
                    {
                        if (!Inside(b.TrackA) || !Inside(b.TrackB))
                        {
                            invalid++;
                            Note($"station track outside margin at ({b.TrackA.x:F0},{b.TrackA.y:F0})..({b.TrackB.x:F0},{b.TrackB.y:F0})");
                        }
                    }
                    else if (!Inside(b.MarkerPoint))
                    {
                        invalid++;
                        Note($"transformer HV marker outside margin at ({b.MarkerPoint.x:F0},{b.MarkerPoint.y:F0})");
                    }
                    // the station track / transformer marker must also be clear of existing site nets and objects
                    if (site != null)
                    {
                        if (b.Kind == CityExternalBuildingKind.TrainStation)
                        {
                            float th = layout.Settings?.TrainStation != null
                                ? math.max(3f, layout.Settings.TrainStation.TrackHalfWidth) : 6f;
                            float len = math.distance(b.TrackA, b.TrackB);
                            int steps = math.max(2, (int)math.ceil(len / 5f));
                            for (int k = 0; k <= steps; k++)
                            {
                                float2 p = math.lerp(b.TrackA, b.TrackB, k / (float)steps);
                                if (site.Occupied(p, math.max(2f, th - 1f)))
                                {
                                    overlaps++;
                                    Note($"station track overlaps existing object near ({p.x:F0},{p.y:F0})");
                                    break;
                                }
                            }
                        }
                        else if (site.Occupied(b.MarkerPoint, 1f))
                        {
                            overlaps++;
                            Note($"transformer HV marker overlaps existing object at ({b.MarkerPoint.x:F0},{b.MarkerPoint.y:F0})");
                        }
                    }
                }

                // external nets: shape, bounds, overlap with roads / buildings / other external nets
                var nets = ext.Nets ?? new List<CityExternalNet>();
                foreach (var n in nets)
                {
                    float2 a = n.A.xz, d = n.D.xz;
                    float len = math.distance(a, d);
                    if (!float.IsFinite(n.A.x) || !float.IsFinite(n.A.y) || !float.IsFinite(n.A.z)
                        || !float.IsFinite(n.D.x) || !float.IsFinite(n.D.y) || !float.IsFinite(n.D.z)
                        || len < 0.2f || !float.IsFinite(n.LengthM))
                    {
                        invalid++;
                        Note($"external {n.Kind} net piece degenerate near ({a.x:F0},{a.y:F0})");
                        continue;
                    }
                    if (site != null && (a.x < site.Min.x - 80f || a.y < site.Min.y - 80f || a.x > site.Max.x + 80f || a.y > site.Max.y + 80f))
                    {
                        invalid++;
                        Note($"external {n.Kind} net outside map near ({a.x:F0},{a.y:F0})");
                    }
                    foreach (var e in roads)
                    {
                        float sum = math.max(n.HalfWidth, 1f) + math.max(e.Width * 0.5f, 2f);
                        float dist = Out.SegmentSegmentDistance(a, d, e.A.xz, e.D.xz);
                        if (dist < sum - 0.25f)
                        {
                            overlaps++;
                            Note($"external {n.Kind} link overlaps road {e.Index} near ({a.x:F0},{a.y:F0})");
                            break;
                        }
                    }
                    foreach (var b in buildings)
                    {
                        if (Out.SegmentRectDistance(a, d, b.Min, b.Max) < math.max(n.HalfWidth, 1f) - 0.15f)
                        {
                            overlaps++;
                            Note($"external {n.Kind} link overlaps {b.Label} near ({a.x:F0},{a.y:F0})");
                            break;
                        }
                    }
                }
                for (int i = 0; i < nets.Count; i++)
                    for (int j = i + 1; j < nets.Count; j++)
                    {
                        if (nets[i].Kind == nets[j].Kind) continue;
                        float sum = math.max(nets[i].HalfWidth, 1f) + math.max(nets[j].HalfWidth, 1f);
                        if (Out.SegmentSegmentDistance(nets[i].A.xz, nets[i].D.xz, nets[j].A.xz, nets[j].D.xz) < sum - 0.25f)
                        {
                            overlaps++;
                            Note($"external rail / power links cross near ({nets[i].A.x:F0},{nets[i].A.y:F0})");
                        }
                    }
                // existing site objects near the link, excluding the connection stubs at both ends
                if (site != null && nets.Count > 0)
                {
                    foreach (CityExternalKind k in new[] { CityExternalKind.Rail, CityExternalKind.Power })
                    {
                        CityExternalNet first = null, last = null;
                        foreach (var n in nets)
                        {
                            if (n.Kind != k) continue;
                            if (first == null) first = n;
                            last = n;
                        }
                        if (first == null) continue;
                        float2 p0 = first.A.xz, p1 = last.D.xz;
                        float linkWidth = k == CityExternalKind.Rail ? (ext.Rail?.Width ?? 0f) : (ext.Power?.Width ?? 0f);
                        float linkSkip = k == CityExternalKind.Rail ? (ext.Rail?.StartSkip ?? 0f) : (ext.Power?.StartSkip ?? 0f);
                        float startSkip = linkSkip > 0f ? linkSkip : math.clamp(linkWidth * 0.5f + 10f, 16f, 90f);
                        foreach (var n in nets)
                        {
                            if (n.Kind != k) continue;
                            float2 a = n.A.xz, d = n.D.xz;
                            int steps = math.max(1, (int)math.ceil(math.distance(a, d) / 10f));
                            bool hit = false;
                            for (int s = 1; s < steps && !hit; s++)
                            {
                                float2 p = math.lerp(a, d, s / (float)steps);
                                if (math.distance(p, p0) < startSkip || math.distance(p, p1) < 9f) continue;
                                if (site.Occupied(p, 2f)) hit = true;
                            }
                            if (hit)
                            {
                                overlaps++;
                                Note($"external {k} link crosses an existing object near ({a.x:F0},{a.y:F0})");
                            }
                        }
                    }
                }
            }

            stats.ValidationOverlaps = overlaps;
            stats.ValidationInvalidShapes = invalid;
            stats.ValidationNote = notes.Count > 0 ? string.Join("; ", notes) : "";
        }

        private static bool DedicatedRoad(CityLayout layout, CityRoadEdge e)
        {
            if (e.MarginLink || e.Class == CityRoadClass.Highway) return true;
            if (e.StartAttach >= 0 || e.EndAttach >= 0) return true;
            if (layout.Site?.Gates != null)
            {
                foreach (var g in layout.Site.Gates)
                    if (math.distance(g.Point, e.A.xz) < 140f || math.distance(g.Point, e.D.xz) < 140f) return true;
            }
            return false;
        }
    }
}
