// Placemaker — City mode: per-chunk build plans for the existing build pipeline (GPL-3.0).
//
// A city layout is cut into chunks (superblocks). Each chunk becomes one ComposedPlan with a
// single "city" AreaPlan of road net courses (Straight cubic per CityRoadEdge, explicit prefab
// names resolved by the asset catalog). The plan is loose (no owner lot / group: roads are just
// roads). Chunk plans are pure Core data: they are built on the planning worker thread and then
// handed to Game/City/CityDirectorSystem, which builds one chunk at a time.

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
        public ComposedPlan Plan;
        /// <summary>V4: utility buildings (water / sewage / power) of this chunk; null when none. Built in a second pass once the chunk's roads are permanent.</summary>
        public ComposedPlan UtilityPlan;
        public int[] EdgeIndices = Array.Empty<int>();
        public CityRoadEdge[] Edges = Array.Empty<CityRoadEdge>();
        public CityUtilityBuilding[] Utilities = Array.Empty<CityUtilityBuilding>();
        /// <summary>(V5) service buildings of this chunk (spawned as permanent buildings after its utilities).</summary>
        public CityServiceBuilding[] Services = Array.Empty<CityServiceBuilding>();
        /// <summary>(V5) amenity blocks of this chunk: composed with the chosen recipe &amp; built after its services.</summary>
        public CityAmenityBlock[] Amenities = Array.Empty<CityAmenityBlock>();
        /// <summary>Road net items (PlanWork.Flatten definition count).</summary>
        public int Items;
        /// <summary>Planned zone cells (8 m) of this chunk's zoning strips; counted in the job's task total.</summary>
        public int ZoneCells;
        public int ZoneQuads;
        /// <summary>Utility building items of this chunk: water &amp; sewage ("water" category), power plants ("power").</summary>
        public int WaterItems, PowerItems;
        /// <summary>(V5) service building items ("services") and amenity blocks ("amenities") of this chunk.</summary>
        public int ServiceItems, AmenityItems;
        /// <summary>(V8) synthetic last chunk for outside rail / power links: external buildings + link net pieces.</summary>
        public bool IsExternal;
        public CityExternalBuilding[] ExternalBuildings = Array.Empty<CityExternalBuilding>();
        public CityExternalNet[] ExternalNets = Array.Empty<CityExternalNet>();
        public int ExternalItems;
        public float RoadM;
    }

    public static class CityChunkPlans
    {
        public const string CategoryId = "roads";
        private static readonly string[] TunnelUpgrades = { "Tunnel" };

        public static AreaShape Shape(CityLayout layout, float2 min, float2 max)
        {
            var ring = new[]
            {
                new float3(min.x, layout.Site.HeightAt(min), min.y),
                new float3(max.x, layout.Site.HeightAt(new float2(max.x, min.y)), min.y),
                new float3(max.x, layout.Site.HeightAt(max), max.y),
                new float3(min.x, layout.Site.HeightAt(new float2(min.x, max.y)), max.y),
            };
            return new AreaShape { Ring = ring, Source = AreaSource.Drawn };
        }

        public static List<CityChunkPlan> Build(CityLayout layout, CancellationToken cancel = default, Action<double> progress = null, bool lazy = false)
        {
            if (layout == null) throw new ArgumentNullException(nameof(layout));
            var byChunk = new List<CityRoadEdge>[layout.Chunks.Count];
            foreach (var e in layout.Roads)
                if (e.Chunk >= 0 && e.Chunk < byChunk.Length)
                    (byChunk[e.Chunk] ?? (byChunk[e.Chunk] = new List<CityRoadEdge>())).Add(e);

            // Zoning strips grouped by chunk (layout.LandUse.Quads is already ordered: chunk, class, front rows).
            var quadsByChunk = new List<CityZoneQuad>[layout.Chunks.Count];
            if (layout.LandUse?.Quads != null)
                foreach (var q in layout.LandUse.Quads)
                    if (q.Chunk >= 0 && q.Chunk < quadsByChunk.Length)
                        (quadsByChunk[q.Chunk] ?? (quadsByChunk[q.Chunk] = new List<CityZoneQuad>())).Add(q);

            // V4 utility buildings grouped by the chunk of their frontage road.
            var utilsByChunk = new List<CityUtilityBuilding>[layout.Chunks.Count];
            if (layout.Utilities?.Buildings != null)
                foreach (var ub in layout.Utilities.Buildings)
                    if (ub.Chunk >= 0 && ub.Chunk < utilsByChunk.Length)
                        (utilsByChunk[ub.Chunk] ?? (utilsByChunk[ub.Chunk] = new List<CityUtilityBuilding>())).Add(ub);

            // V5 service buildings and amenity blocks grouped by their chunk.
            var svcByChunk = new List<CityServiceBuilding>[layout.Chunks.Count];
            if (layout.Services?.Buildings != null)
                foreach (var sb in layout.Services.Buildings)
                    if (sb.Chunk >= 0 && sb.Chunk < svcByChunk.Length)
                        (svcByChunk[sb.Chunk] ?? (svcByChunk[sb.Chunk] = new List<CityServiceBuilding>())).Add(sb);
            var amenByChunk = new List<CityAmenityBlock>[layout.Chunks.Count];
            if (layout.Services?.Amenities != null)
                foreach (var ab in layout.Services.Amenities)
                    if (ab.Chunk >= 0 && ab.Chunk < amenByChunk.Length)
                        (amenByChunk[ab.Chunk] ?? (amenByChunk[ab.Chunk] = new List<CityAmenityBlock>())).Add(ab);

            var result = new List<CityChunkPlan>(layout.Chunks.Count);
            var settings = layout.Settings;
            for (int ci = 0; ci < layout.Chunks.Count; ci++)
            {
                cancel.ThrowIfCancellationRequested();
                var chunk = layout.Chunks[ci];
                var edges = byChunk[ci] ?? new List<CityRoadEdge>();
                var indices = new int[edges.Count];
                for (int k = 0; k < edges.Count; k++) indices[k] = edges[k].Index;
                int zoneCells = 0, zoneQuads = 0;
                var zq = quadsByChunk[ci];
                if (zq != null)
                    foreach (var q in zq)
                    {
                        zoneCells += q.Cells;
                        zoneQuads++;
                    }
                // Lazy chunk plans (V6 streaming): keep only the tiny metadata here; the ComposedPlan is
                // materialised by EnsurePlan when this chunk's build starts, so a whole-map plan does not
                // hold every chunk's plan objects at once. The count is the same: one net item per edge.
                ComposedPlan plan = null;
                int items = edges.Count;
                if (!lazy)
                {
                    plan = BuildPlan(layout, edges, zq);
                    try { items = PlanWork.Flatten(plan, null).DefinitionCount; } catch (Exception) { }
                }
                float roadM = 0f;
                foreach (var e in edges) roadM += e.LengthM;

                // utility buildings: a second plan of plain objects (built after the roads above are permanent)
                var ubList = utilsByChunk[ci];
                ComposedPlan utilityPlan = null;
                int waterItems = 0, powerItems = 0;
                if (ubList != null && ubList.Count > 0)
                {
                    utilityPlan = new ComposedPlan();
                    var uArea = new AreaPlan { GeneratorId = CityLayout.GeneratorId, StepPath = "city-utilities" };
                    foreach (var ub in ubList)
                    {
                        uArea.Objects.Add(new PlannedObject
                        {
                            Position = ub.Position,
                            Yaw = ub.Yaw,
                            Role = ObjectRole.Utility,
                            Asset = new AssetRef(ub.Prefab),
                            Category = AssetCategories.Building,
                        });
                        if (ub.Kind == CityUtilityKind.Power) powerItems++; else waterItems++;
                    }
                    utilityPlan.Layers.Add(uArea);
                }
                result.Add(new CityChunkPlan
                {
                    Index = ci,
                    Col = chunk.Col, Row = chunk.Row,
                    Min = chunk.Min, Max = chunk.Max, Center = chunk.Center,
                    Plan = plan,
                    UtilityPlan = utilityPlan,
                    EdgeIndices = indices,
                    Edges = edges.ToArray(),
                    Utilities = ubList != null ? ubList.ToArray() : Array.Empty<CityUtilityBuilding>(),
                    Services = svcByChunk[ci] != null ? svcByChunk[ci].ToArray() : Array.Empty<CityServiceBuilding>(),
                    Amenities = amenByChunk[ci] != null ? amenByChunk[ci].ToArray() : Array.Empty<CityAmenityBlock>(),
                    Items = items,
                    ZoneCells = zoneCells,
                    ZoneQuads = zoneQuads,
                    WaterItems = waterItems,
                    PowerItems = powerItems,
                    ServiceItems = svcByChunk[ci] != null ? svcByChunk[ci].Count : 0,
                    AmenityItems = amenByChunk[ci] != null ? amenByChunk[ci].Count : 0,
                    RoadM = roadM,
                });
                progress?.Invoke((ci + 1) / (double)layout.Chunks.Count);
            }

            // (V8) synthetic final chunk: outside station / transformer + the dedicated rail / power link pieces.
            var ext = layout.External;
            if (ext != null && (ext.Buildings.Count > 0 || ext.Nets.Count > 0))
            {
                cancel.ThrowIfCancellationRequested();
                var nets = ext.Nets.ToArray();
                var blds = ext.Buildings.ToArray();
                float2 mn = new float2(float.MaxValue), mx = new float2(float.MinValue);
                foreach (var n in nets)
                {
                    mn = math.min(mn, math.min(n.A.xz, n.D.xz));
                    mx = math.max(mx, math.max(n.A.xz, n.D.xz));
                }
                foreach (var b in blds)
                {
                    mn = math.min(mn, b.Min); mx = math.max(mx, b.Max);
                    var tp = b.Position.xz; mn = math.min(mn, tp); mx = math.max(mx, tp);
                }
                if (mn.x > mx.x) { mn = mx = float2.zero; }
                float pad = 12f;
                result.Add(new CityChunkPlan
                {
                    Index = result.Count,
                    Col = -1, Row = -1,
                    Min = mn - new float2(pad), Max = mx + new float2(pad),
                    Center = (mn + mx) * 0.5f,
                    Plan = BuildExternalPlan(nets),
                    IsExternal = true,
                    ExternalBuildings = blds,
                    ExternalNets = nets,
                    ExternalItems = nets.Length + blds.Length,
                    EdgeIndices = Array.Empty<int>(),
                    Edges = Array.Empty<CityRoadEdge>(),
                });
            }
            return result;
        }

        private static ComposedPlan BuildExternalPlan(IReadOnlyList<CityExternalNet> nets)
        {
            var plan = new ComposedPlan();
            var area = new AreaPlan { GeneratorId = CityLayout.GeneratorId, StepPath = "city-external" };
            if (nets != null)
                foreach (var n in nets)
                {
                    area.Nets.Add(new PlannedNet
                    {
                        A = n.A, B = n.B, C = n.C, D = n.D,
                        Role = NetRole.Street,
                        Asset = new AssetRef(n.Asset, n.Fallbacks),
                        Category = n.Category,
                        FollowTerrain = true,
                        StartAttach = n.StartAttach,
                        EndAttach = n.EndAttach,
                    });
                }
            plan.Layers.Add(area);
            return plan;
        }

        /// <summary>Compose one chunk's road + zoning plan from the layout's edges and zoning quads.</summary>
        private static ComposedPlan BuildPlan(CityLayout layout, IReadOnlyList<CityRoadEdge> edges, IReadOnlyList<CityZoneQuad> quads)
        {
            var settings = layout.Settings;
            var plan = new ComposedPlan();
            var area = new AreaPlan { GeneratorId = CityLayout.GeneratorId, StepPath = "city" };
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
                            Tunnel = pc.Tunnel,
                            Upgrades = pc.Tunnel ? TunnelUpgrades : Array.Empty<string>(),
                            StartAttach = p == 0 ? e.StartAttach : -1,
                            EndAttach = p == prof.Length - 1 ? e.EndAttach : -1,
                        });
                    }
                }
            if (quads != null)
                foreach (var q in quads)
                    area.Zoning.Add(new PlannedZoning { A = q.A, B = q.B, C = q.C, D = q.D, ZoneId = q.ZoneId });
            plan.Layers.Add(area);
            return plan;
        }

        /// <summary>(V6 streaming) Materialise a lazy chunk plan (no-op when it is already built).</summary>
        public static ComposedPlan EnsurePlan(CityLayout layout, CityChunkPlan cp)
        {
            if (layout == null || cp == null) return cp?.Plan;
            if (cp.Plan != null) return cp.Plan;
            if (cp.IsExternal) { cp.Plan = BuildExternalPlan(cp.ExternalNets); return cp.Plan; }
            var quads = new List<CityZoneQuad>();
            if (layout.LandUse?.Quads != null)
                foreach (var q in layout.LandUse.Quads)
                    if (q.Chunk == cp.Index) quads.Add(q);
            cp.Plan = BuildPlan(layout, cp.Edges, quads);
            return cp.Plan;
        }
    }
}
