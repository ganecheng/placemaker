using System;
using System.Collections.Generic;
using System.Linq;
using Placemaker.Core.City;
using Unity.Mathematics;
using Xunit;

namespace Placemaker.Tests
{
    // V12: deep, long portals; gap-edge tunnels across rejected nodes; one connected street network;
    // dozens of highway access ramps.
    public class CityV12Tests
    {
        private static CityLayoutSettings GridSettings(CityDesign design)
        {
            var s = CityLayoutSettings.ForDesign(design);
            s.LocalCells = 4;
            s.ChunkCells = 4;
            s.Inset = 0f;
            s.EdgeMarginM = 10f;
            return s;
        }

        [Fact]
        public void RiverGapEdgeTunnelsAcrossRejectedNodesAndStaysConnected()
        {
            // river band covering the interior grid line x = 0 on the whole map (nodes on that line are rejected as
            // wet); 16 grid cells leave long land edges on both sides for the 20 m deep ramps.
            var site = CitySite.Create(new float2(-7168f), new float2(7168f), 28f);
            for (int j = 0; j < site.NZ; j++)
                for (int i = 0; i < site.NX; i++)
                {
                    site.SetHeight(i, j, 100f);
                    float x = site.Min.x + i * site.Cell;
                    if (x >= -40f && x <= 40f) site.SetWater(i, j, 6f);
                }
            var cfg = GridSettings(new CityDesign());
            cfg.LocalCells = 16;
            cfg.ChunkCells = 16;
            var layout = CityLayout.Plan(site, CityScope.WholeMap(), cfg);
            var st = layout.Stats;
            Assert.True(st.Tunnels > 0, $"tunnels {st.Tunnels} skipped {st.TunnelSkipped} unmet {st.TunnelUnmet} note {layout.HighwayNote}");
            Assert.Equal(0, st.TunnelUnmet);
            Assert.True(st.ValidationOverlaps == 0, "overlaps " + st.ValidationOverlaps + " " + st.ValidationNote);
            Assert.True(st.ValidationInvalidShapes == 0, "invalid " + st.ValidationInvalidShapes + " " + st.ValidationNote);

            // the horizontal lines bridge the wet line (x = -895 -> 895) with one gap edge, tunneled under the river
            var gaps = layout.Roads.Where(e => e.GapEdge).ToList();
            Assert.NotEmpty(gaps);
            Assert.All(gaps, e =>
            {
                Assert.True(e.GridSpan >= 2, "gap span " + e.GridSpan);
                Assert.True(e.TunnelProfile != null, "gap edge must be tunneled");
                Assert.Contains(e.TunnelProfile, pc => pc.Tunnel && pc.MinCover > 0f);
                Assert.True(e.LengthM >= 200f, "gap length " + e.LengthM);
            });
            Assert.Contains(gaps, e => e.GridKind == 1 && Math.Min(e.StartXZ.x, e.EndXZ.x) <= -894f && Math.Max(e.StartXZ.x, e.EndXZ.x) >= 894f);

            // the street grid on both sides of the river stays one connected piece
            Assert.True(st.Connected, "connected");
            Assert.Equal(1, st.ComponentsKept);
        }

        private static CitySite FlatWholeMap()
        {
            var site = CitySite.Create(new float2(-7168f), new float2(7168f), 112f);
            for (int j = 0; j < site.NZ; j++)
                for (int i = 0; i < site.NX; i++)
                    site.SetHeight(i, j, 100f);
            var rect = CityScope.WholeMap().Bounds;
            site.Gates.Add(new CityGate { Name = "E-south", Point = new float2(rect.Max.x + 4f, -999f), AttachId = 101 });
            site.Gates.Add(new CityGate { Name = "E-north", Point = new float2(rect.Max.x + 1f, -979f), AttachId = 102 });
            site.Gates.Add(new CityGate { Name = "W-south", Point = new float2(rect.Min.x - 6f, -2831f), AttachId = 103 });
            site.Gates.Add(new CityGate { Name = "W-north", Point = new float2(rect.Min.x - 4f, -2811f), AttachId = 104 });
            return site;
        }

        [Fact]
        public void WholeMapKeepsOneConnectedGridWithoutDeadEndStubsAndManyRamps()
        {
            var settings = CityLayoutSettings.ForDesign(new CityDesign());
            settings.EdgeMarginM = 500f;
            var layout = CityLayout.Plan(FlatWholeMap(), CityScope.WholeMap(), settings);
            var st = layout.Stats;
            Assert.True(st.Connected, $"connected false, comps {st.ComponentCount} kept {st.ComponentsKept} note {layout.HighwayNote}");
            Assert.Equal(1, st.ComponentsKept);
            Assert.Equal(0, st.TunnelUnmet);
            Assert.True(st.ValidationOverlaps == 0, "overlaps " + st.ValidationOverlaps + " " + st.ValidationNote);
            Assert.True(st.ValidationInvalidShapes == 0, "invalid " + st.ValidationInvalidShapes + " " + st.ValidationNote);

            // (V13) ramps only attach to T/corner grid nodes (degree 2-3) so junctions stay clean; the flat
            // synthetic WholeMap still yields dozens (the real Plains map gets >100)
            Assert.True(st.HighwayRamps >= 30, "highway ramps " + st.HighwayRamps + " " + layout.HighwayNote);
            Assert.Contains("highway ramp", layout.HighwayNote);

            // no dead-end stubs: every grid node of the kept street network has at least two incident edges
            var deg = new Dictionary<int, int>();
            foreach (var e in layout.Roads)
            {
                if (e.Class == CityRoadClass.Highway || e.GridKind < 0) continue;
                if (e.StartNode >= 0) deg[e.StartNode] = (deg.TryGetValue(e.StartNode, out int d1) ? d1 : 0) + 1;
                if (e.EndNode >= 0) deg[e.EndNode] = (deg.TryGetValue(e.EndNode, out int d2) ? d2 : 0) + 1;
            }
            var stubs = layout.Roads.Where(e =>
                e.Class != CityRoadClass.Highway && e.GridKind >= 0 && !e.MarginLink
                && ((e.StartNode >= 0 && deg[e.StartNode] <= 1) || (e.EndNode >= 0 && deg[e.EndNode] <= 1))).ToList();
            Assert.True(stubs.Count == 0, "dead-end grid stubs: " + string.Join("; ", stubs.Take(8).Select(e => $"{e.Class} ({e.StartXZ.x:F0},{e.StartXZ.y:F0})->({e.EndXZ.x:F0},{e.EndXZ.y:F0}) [prof={e.TunnelProfile != null} gap={e.GapEdge} gk={e.GridKind} gi={e.GridI} gj={e.GridJ} n={e.StartNode}/{e.EndNode} d={deg.GetValueOrDefault(e.StartNode)}/{deg.GetValueOrDefault(e.EndNode)}]")));
        }
    }
}
