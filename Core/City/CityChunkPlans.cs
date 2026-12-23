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
        public int[] EdgeIndices = Array.Empty<int>();
        public CityRoadEdge[] Edges = Array.Empty<CityRoadEdge>();
        public int Items;
        public float RoadM;
    }

    public static class CityChunkPlans
    {
        public const string CategoryId = "roads";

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

        public static List<CityChunkPlan> Build(CityLayout layout, CancellationToken cancel = default, Action<double> progress = null)
        {
            if (layout == null) throw new ArgumentNullException(nameof(layout));
            var byChunk = new List<CityRoadEdge>[layout.Chunks.Count];
            foreach (var e in layout.Roads)
                if (e.Chunk >= 0 && e.Chunk < byChunk.Length)
                    (byChunk[e.Chunk] ?? (byChunk[e.Chunk] = new List<CityRoadEdge>())).Add(e);

            var result = new List<CityChunkPlan>(layout.Chunks.Count);
            var settings = layout.Settings;
            for (int ci = 0; ci < layout.Chunks.Count; ci++)
            {
                cancel.ThrowIfCancellationRequested();
                var chunk = layout.Chunks[ci];
                var edges = byChunk[ci] ?? new List<CityRoadEdge>();
                var plan = new ComposedPlan();
                var area = new AreaPlan { GeneratorId = CityLayout.GeneratorId, StepPath = "city" };
                var indices = new int[edges.Count];
                for (int k = 0; k < edges.Count; k++)
                {
                    var e = edges[k];
                    indices[k] = e.Index;
                    area.Nets.Add(new PlannedNet
                    {
                        A = e.A, B = e.B, C = e.C, D = e.D,
                        Role = e.Class == CityRoadClass.Highway || e.Class == CityRoadClass.Arterial ? NetRole.Avenue : NetRole.Street,
                        Asset = new AssetRef(e.Asset, settings.FallbacksOf(e.Class)),
                        FollowTerrain = true,
                        StartAttach = e.StartAttach,
                        EndAttach = e.EndAttach,
                    });
                }
                plan.Layers.Add(area);
                int items = 0;
                try { items = PlanWork.Flatten(plan, null).DefinitionCount; } catch (Exception) { }
                float roadM = 0f;
                foreach (var e in edges) roadM += e.LengthM;
                result.Add(new CityChunkPlan
                {
                    Index = ci,
                    Col = chunk.Col, Row = chunk.Row,
                    Min = chunk.Min, Max = chunk.Max, Center = chunk.Center,
                    Plan = plan,
                    EdgeIndices = indices,
                    Edges = edges.ToArray(),
                    Items = items,
                    RoadM = roadM,
                });
                progress?.Invoke((ci + 1) / (double)layout.Chunks.Count);
            }
            return result;
        }
    }
}
