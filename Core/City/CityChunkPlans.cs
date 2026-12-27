// Placemaker — per-chunk build plans for the whole-city design (GPL-3.0).
//
// A city layout is cut into chunks (superblocks). Each chunk has two independent loose plans:
//   * Roads  — the road net courses (with underpass tunnel pieces where a road crosses the highway);
//   * Zoning — the marquee zone quads of its land-use strips, built after all roads exist.
// Both are plain ComposedPlan data without an owner lot or group. The game layer builds every
// chunk's road plan first (element "roads") and every chunk's zoning plan later (element "zoning"),
// so the city grows element by element.

using System;
using System.Collections.Generic;
using System.Threading;
using Placemaker.Core.Build;
using Unity.Mathematics;

namespace Placemaker.Core.City
{
    public sealed class CityChunkPlan
    {
        public int Index;
        public int Col, Row;
        public float2 Min, Max, Center;
        public int[] EdgeIndices = Array.Empty<int>();
        public CityRoadEdge[] Edges = Array.Empty<CityRoadEdge>();
        /// <summary>Road net work items (one per edge or tunnel piece).</summary>
        public int RoadItems;
        /// <summary>Planned 8 m zone cells of this chunk.</summary>
        public int ZoneCells;
        public int ZoneQuads;
        public float RoadM;
        /// <summary>Lazy road-only and zoning-only plans; materialised by EnsureRoads / EnsureZoning.</summary>
        public ComposedPlan Roads;
        public ComposedPlan Zoning;
    }

    public static class CityChunkPlans
    {
        public const string CategoryId = "roads";

        public static List<CityChunkPlan> Build(CityLayout layout, CancellationToken cancel = default, Action<double> progress = null)
        {
            if (layout == null) throw new ArgumentNullException(nameof(layout));
            var byChunk = new List<CityRoadEdge>[layout.Chunks.Count];
            foreach (var e in layout.Roads)
                if (e.Chunk >= 0 && e.Chunk < byChunk.Length)
                    (byChunk[e.Chunk] ?? (byChunk[e.Chunk] = new List<CityRoadEdge>())).Add(e);

            var quadsByChunk = new List<CityZoneQuad>[layout.Chunks.Count];
            if (layout.LandUse?.Quads != null)
                foreach (var q in layout.LandUse.Quads)
                    if (q.Chunk >= 0 && q.Chunk < quadsByChunk.Length)
                        (quadsByChunk[q.Chunk] ?? (quadsByChunk[q.Chunk] = new List<CityZoneQuad>())).Add(q);

            var result = new List<CityChunkPlan>(layout.Chunks.Count);
            for (int ci = 0; ci < layout.Chunks.Count; ci++)
            {
                cancel.ThrowIfCancellationRequested();
                var chunk = layout.Chunks[ci];
                var edges = byChunk[ci] ?? new List<CityRoadEdge>();
                var indices = new int[edges.Count];
                int roadItems = 0;
                float roadM = 0f;
                for (int k = 0; k < edges.Count; k++)
                {
                    var e = edges[k];
                    indices[k] = e.Index;
                    roadItems += e.TunnelProfile != null && e.TunnelProfile.Length > 0 ? e.TunnelProfile.Length : 1;
                    roadM += e.LengthM;
                }
                int zoneCells = 0, zoneQuads = 0;
                var zq = quadsByChunk[ci];
                if (zq != null)
                    foreach (var q in zq)
                    {
                        zoneCells += q.Cells;
                        zoneQuads++;
                    }
                result.Add(new CityChunkPlan
                {
                    Index = ci,
                    Col = chunk.Col,
                    Row = chunk.Row,
                    Min = chunk.Min,
                    Max = chunk.Max,
                    Center = chunk.Center,
                    EdgeIndices = indices,
                    Edges = edges.ToArray(),
                    RoadItems = roadItems,
                    ZoneCells = zoneCells,
                    ZoneQuads = zoneQuads,
                    RoadM = roadM,
                });
                progress?.Invoke((ci + 1) / (double)layout.Chunks.Count);
            }
            return result;
        }

        public static ComposedPlan EnsureRoads(CityLayout layout, CityChunkPlan cp)
        {
            if (layout == null || cp == null) return cp?.Roads;
            if (cp.Roads != null) return cp.Roads;
            // (V11) terrain pads: when design terraform is on, flatten every facility lot of this chunk
            var pads = new List<PlannedTerraform>();
            if ((layout.Settings.Design?.Terraform ?? 0) > 0 && layout.Site != null)
            {
                if (layout.Utilities?.Buildings != null)
                    foreach (var b in layout.Utilities.Buildings) if (b.Chunk == cp.Index) AddPad(layout, b.Min, b.Max, pads);
                if (layout.Services?.Buildings != null)
                    foreach (var b in layout.Services.Buildings) if (b.Chunk == cp.Index) AddPad(layout, b.Min, b.Max, pads);
            }
            cp.Roads = BuildRoadsPlan(layout.Settings, cp.Edges, pads.Count > 0 ? pads : null);
            return cp.Roads;
        }

        /// <summary>(V11) A level terrain pad under one facility lot (dry lots only; ring expanded so the 4 m bank stays outside).</summary>
        private static void AddPad(CityLayout layout, float2 min, float2 max, List<PlannedTerraform> pads)
        {
            if (max.x - min.x < 4f || max.y - min.y < 4f) return;
            float2 c = (min + max) * 0.5f;
            if (layout.Site.WaterAt(c) > 0.05f) return;
            float h = layout.Site.HeightAt(c);
            if (!float.IsFinite(h)) return;
            const float grow = 2.5f;
            float x0 = min.x - grow, x1 = max.x + grow, z0 = min.y - grow, z1 = max.y + grow;
            pads.Add(new PlannedTerraform
            {
                Ring = new[]
                {
                    new float3(x0, h, z0), new float3(x1, h, z0),
                    new float3(x1, h, z1), new float3(x0, h, z1),
                },
                Kind = TerraformKind.Level,
                TargetHeight = h,
                Permanent = true,
            });
        }

        public static ComposedPlan EnsureZoning(CityLayout layout, CityChunkPlan cp)
        {
            if (layout == null || cp == null) return cp?.Zoning;
            if (cp.Zoning != null) return cp.Zoning;
            var quads = new List<CityZoneQuad>();
            if (layout.LandUse?.Quads != null)
                foreach (var q in layout.LandUse.Quads)
                    if (q.Chunk == cp.Index && q.Cells > 0) quads.Add(q);
            cp.Zoning = BuildZoningPlan(quads);
            return cp.Zoning;
        }

        private static ComposedPlan BuildRoadsPlan(CityLayoutSettings settings, IReadOnlyList<CityRoadEdge> edges, IReadOnlyList<PlannedTerraform> pads = null)
        {
            var plan = new ComposedPlan();
            var area = new AreaPlan { GeneratorId = CityLayout.GeneratorId, StepPath = "city-roads" };
            if (pads != null) area.Terraform.AddRange(pads);
            if (edges != null)
                for (int k = 0; k < edges.Count; k++)
                {
                    var e = edges[k];
                    var role = e.Class == CityRoadClass.Highway || e.Class == CityRoadClass.Arterial ? NetRole.Avenue : NetRole.Street;
                    if (e.TunnelProfile == null || e.TunnelProfile.Length == 0)
                    {
                        area.Nets.Add(new PlannedNet
                        {
                            A = e.A, B = e.B, C = e.C, D = e.D,
                            Role = role,
                            Asset = new AssetRef(e.Asset, settings.FallbacksOf(e.Class)),
                            FollowTerrain = true,
                            StartAttach = e.StartAttach,
                            EndAttach = e.EndAttach,
                        });
                        continue;
                    }
                    // (V9) underpass: ground / ramp down / deep tunnel / ramp up / ground pieces of the same road edge
                    var prof = e.TunnelProfile;
                    for (int p = 0; p < prof.Length; p++)
                    {
                        var pc = prof[p];
                        float3 a = math.lerp(e.A, e.D, pc.T0), d = math.lerp(e.A, e.D, pc.T1);
                        if (pc.Tunnel) { a.y = pc.Y0; d.y = pc.Y1; }
                        area.Nets.Add(new PlannedNet
                        {
                            A = a, B = math.lerp(a, d, 1f / 3f), C = math.lerp(a, d, 2f / 3f), D = d,
                            Role = role,
                            Asset = new AssetRef(e.Asset, settings.FallbacksOf(e.Class)),
                            FollowTerrain = !pc.Tunnel,
                            // (V13) No forced "Tunnel" upgrade: the negative elevations below the ground feed the game's
                            // own elevation classifier (ground → lowered approach ramp → tunnel portal → deep tunnel).
                            Tunnel = pc.Tunnel,
                            Upgrades = Array.Empty<string>(),
                            StartAttach = p == 0 ? e.StartAttach : -1,
                            EndAttach = p == prof.Length - 1 ? e.EndAttach : -1,
                        });
                    }
                }
            plan.Layers.Add(area);
            return plan;
        }

        private static ComposedPlan BuildZoningPlan(IReadOnlyList<CityZoneQuad> quads)
        {
            var plan = new ComposedPlan();
            var area = new AreaPlan { GeneratorId = CityLayout.GeneratorId, StepPath = "city-zoning" };
            if (quads != null)
                foreach (var q in quads)
                    area.Zoning.Add(new PlannedZoning { A = q.A, B = q.B, C = q.C, D = q.D, ZoneId = q.ZoneId });
            plan.Layers.Add(area);
            return plan;
        }
    }
}
