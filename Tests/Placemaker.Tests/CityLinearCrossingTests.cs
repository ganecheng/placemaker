using System;
using System.Collections.Generic;
using System.Linq;
using Placemaker.Core.City;
using Unity.Mathematics;
using Xunit;

namespace Placemaker.Tests
{
    // V10: grid roads tunnel under existing roads / rail tracks and pass under overhead power lines.
    public class CityLinearCrossingTests
    {
        private static CitySiteNet Net(float x0, float z0, float x1, float z1, float width, bool rail = false, bool power = false)
        {
            float3 a = new float3(x0, 0f, z0), d = new float3(x1, 0f, z1);
            return new CitySiteNet
            {
                A = a,
                B = math.lerp(a, d, 1f / 3f),
                C = math.lerp(a, d, 2f / 3f),
                D = d,
                Width = width,
                IsRoad = !rail && !power,
                IsTrainTrack = rail,
                IsPowerLine = power,
                PassUnder = power,
            };
        }

        private static CitySite FlatSite(CitySiteNet[] nets)
        {
            var site = CitySite.Create(new float2(-350f), new float2(350f), 8f);
            for (int j = 0; j < site.NZ; j++)
                for (int i = 0; i < site.NX; i++)
                    site.SetHeight(i, j, 100f);
            if (nets != null) site.Nets.AddRange(nets);
            return site;
        }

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
        public void SiteClassifiesRailAsTunnelUnderAndPowerLineAsPassUnder()
        {
            // vertical rail at x = 72, vertical power line at x = -72
            var rail = Net(72f, -330f, 72f, 330f, 12f, rail: true);
            var power = Net(-72f, -330f, -72f, 330f, 30f, power: true);
            var site = FlatSite(new[] { rail, power });

            // hard occupancy ignores both (a road edge can cross them; power lines need no tunnel)
            Assert.False(site.HardOccupied(new float2(72f, 10f), 4f));
            Assert.False(site.HardOccupied(new float2(-72f, 10f), 4f));
            // junctions avoid the rail (tunnel portal cannot sit on a grid node) but not the power line
            Assert.True(site.NodeOccupied(new float2(72f, 10f), 4f));
            Assert.False(site.NodeOccupied(new float2(-72f, 10f), 4f));
            Assert.True(site.Occupied(new float2(-72f, 10f), 4f));

            var crossings = new List<CitySite.NetCrossing>();
            site.CollectTunnelCrossings(new float2(0f, 10f), new float2(140f, 10f), 8f, 0.5f, crossings);
            Assert.NotEmpty(crossings);
            Assert.All(crossings, c =>
            {
                Assert.InRange(c.S, 60f, 84f);
                Assert.InRange(c.Sin, 0.95f, 1.0f);
                Assert.InRange(c.Half, 6f, 7f);   // rail half width 6 + clearance 0.5
                Assert.True(c.Rail);
            });

            // a power line below the same edge is not a tunnel crossing
            crossings.Clear();
            site.CollectTunnelCrossings(new float2(-140f, 10f), new float2(0f, 10f), 8f, 0.5f, crossings);
            Assert.Empty(crossings);
        }

        [Fact]
        public void GridRoadsTunnelUnderRailAndStayConnectedWithoutOverlap()
        {
            var site = FlatSite(new[] { Net(72f, -330f, 72f, 330f, 12f, rail: true) });
            var layout = CityLayout.Plan(site, CityScope.Tile(float2.zero), GridSettings(new CityDesign()));
            var st = layout.Stats;
            Assert.True(st.Tunnels > 0, $"tunnels {st.Tunnels} unmet {st.TunnelUnmet} note {layout.HighwayNote}");
            Assert.True(st.TunnelUnmet < st.Tunnels, $"unmet {st.TunnelUnmet} of {st.Tunnels}");
            Assert.True(st.ValidationOverlaps == 0, "overlaps " + st.ValidationOverlaps + " " + st.ValidationNote);
            Assert.True(st.ValidationInvalidShapes == 0, "invalid " + st.ValidationInvalidShapes + " " + st.ValidationNote);

            // grid rows cross the rail with tunnel roads; the road network stays one piece
            var tunnels = layout.Roads.Where(e => e.TunnelProfile != null).ToList();
            Assert.NotEmpty(tunnels);
            Assert.All(tunnels, e =>
            {
                Assert.True(e.GridKind >= 0);
                var p = e.TunnelProfile;
                // (V12) a profile is sliced onto every edge of a multi-edge run: each edge's slice covers the
                // edge in order; ramp / deep / ramp pieces can sit on different edges around the rail.
                Assert.True(p.Length >= 1);
                Assert.Equal(0f, p[0].T0, 3);
                Assert.Equal(1f, p[p.Length - 1].T1, 3);
                for (int k = 1; k < p.Length; k++) Assert.True(p[k].T0 >= p[k - 1].T1 - 1e-4f && p[k].T1 > p[k].T0);
                Assert.All(p.Where(x => x.Deep), x => Assert.True(x.MinCover > 0f && x.MinCover <= 21f));
            });
            Assert.Contains(tunnels.SelectMany(e => e.TunnelProfile), x => x.Deep);
            Assert.True(tunnels.Any(e =>
            {
                float x0 = e.StartXZ.x, x1 = e.EndXZ.x;
                return x0 < 72f - 10f && x1 > 72f + 10f;
            }), "a horizonally crossing tunnel edge should span the rail");
            var nonHighway = layout.Roads.Where(e => e.Class != CityRoadClass.Highway && e.StartNode >= 0 && e.EndNode >= 0).ToList();
            var parent = new Dictionary<int, int>();
            int Find(int x)
            {
                while (parent[x] != x) { parent[x] = parent[parent[x]]; x = parent[x]; }
                return x;
            }
            foreach (var e in nonHighway)
            {
                if (!parent.ContainsKey(e.StartNode)) parent[e.StartNode] = e.StartNode;
                if (!parent.ContainsKey(e.EndNode)) parent[e.EndNode] = e.EndNode;
                int a = Find(e.StartNode), b = Find(e.EndNode);
                if (a != b) parent[b] = a;
            }
            Assert.True(parent.Count > 0);
            Assert.Single(parent.Keys.Select(Find).Distinct());
        }

        [Fact]
        public void RiverSpanGetsAnUnderwaterTunnelProfile()
        {
            // a straight river band x in [-80, -30] crossing every horizontal grid road mid-edge
            var site = FlatSite(null);
            for (int j = 0; j < site.NZ; j++)
                for (int i = 0; i < site.NX; i++)
                {
                    float x = site.Min.x + i * site.Cell;
                    if (x >= -82f && x <= -28f) site.SetWater(i, j, 6f);
                }
            var riverSettings = GridSettings(new CityDesign());
            riverSettings.CollectorEvery = 99;
            riverSettings.ArterialEvery = 99;   // local cross streets may be cleared for an extended tunnel profile
            var layout = CityLayout.Plan(site, CityScope.Tile(float2.zero), riverSettings);
            var st = layout.Stats;
            Assert.True(st.Tunnels > 0, $"tunnels {st.Tunnels} skipped {st.TunnelSkipped} note {layout.HighwayNote}");
            Assert.True(st.ValidationOverlaps == 0, "overlaps " + st.ValidationOverlaps + " " + st.ValidationNote);
            Assert.True(st.ValidationInvalidShapes == 0, "invalid " + st.ValidationInvalidShapes + " " + st.ValidationNote);
            var tunnels = layout.Roads.Where(e => e.TunnelProfile != null).ToList();
            Assert.NotEmpty(tunnels);
            Assert.All(tunnels, e => Assert.True(e.GridKind >= 0));
            var deep = tunnels.SelectMany(e => e.TunnelProfile).Where(x => x.Deep).ToList();
            Assert.NotEmpty(deep);
            Assert.All(deep, x => Assert.True(x.MinCover >= 8.4f));
            Assert.Contains(tunnels, e =>
            {
                float xa = Math.Min(e.StartXZ.x, e.EndXZ.x), xb = Math.Max(e.StartXZ.x, e.EndXZ.x);
                return xa < -82f && xb > -28f;
            });
        }

        [Fact]
        public void TunnelProfileExtendsThroughNeighbourEdgeWhenCrossingIsNearANode()
        {
            // rail 30 m left of the grid node x = 0: the edge ending at that node has no room for a right ramp
            var site = FlatSite(new[] { Net(-30f, -400f, -30f, 400f, 12f, rail: true) });
            var settings = GridSettings(new CityDesign());
            settings.ArterialEvery = 99;
            settings.CollectorEvery = 99;   // every line is a local street so the shared node may be cleared
            var layout = CityLayout.Plan(site, CityScope.Tile(float2.zero), settings);
            var st = layout.Stats;
            Assert.True(st.TunnelExtended > 0, $"extended {st.TunnelExtended} tunnels {st.Tunnels} skipped {st.TunnelSkipped} note {layout.HighwayNote}");
            Assert.True(st.ValidationOverlaps == 0, "overlaps " + st.ValidationOverlaps + " " + st.ValidationNote);
            Assert.True(st.ValidationInvalidShapes == 0, "invalid " + st.ValidationInvalidShapes + " " + st.ValidationNote);
            // collinear horizontal edges around the cleared node carry the two halves of each extended tunnel profile
            Assert.Contains(layout.Roads, e => e.GridKind == 1 && e.TunnelProfile != null && e.StartXZ.x < -30f && e.EndXZ.x > -30f);
            Assert.Contains(layout.Roads, e => e.GridKind == 1 && e.TunnelProfile != null && e.StartXZ.x >= -1f && e.EndXZ.x > 50f);
        }

        [Fact]
        public void NewElementSpecsAndPoliciesAreDefined()
        {
            Assert.Equal(8, CityPolicies.ForLevel(3).Length);
            Assert.Empty(CityPolicies.ForLevel(0));
            var specs = CityServiceSpec.Defaults();
            Assert.Contains(specs, s => s.Kind == CityServiceKind.Education && s.Prefab == "University01" && s.Tier == 3);
            Assert.Contains(specs, s => s.Kind == CityServiceKind.Transit && s.Role == "air" && s.Prefab == "Airport01");
            Assert.Contains(specs, s => s.Kind == CityServiceKind.Transit && s.Role == "ferry" && s.Prefab == "Harbor01");
            Assert.Contains(specs, s => s.Kind == CityServiceKind.Telecom && s.Prefab == "TelecomTower01");
            Assert.Contains(specs, s => s.Kind == CityServiceKind.Landmark && s.Prefab == "NotreDame");
            Assert.Contains(specs, s => s.Kind == CityServiceKind.Park && s.Role == "largepark");
            Assert.All(CityTemplates.BuiltIn(), t =>
            {
                Assert.True(t.Design.Transit >= 1 && t.Design.Telecom >= 1 && t.Design.Landmarks >= 1 && t.Design.Policies >= 1, t.Id);
            });
        }

        [Fact]
        public void GridRoadsPassUnderPowerLinesAtGradeWithoutTunnels()
        {
            var site = FlatSite(new[] { Net(-72f, -330f, -72f, 330f, 30f, power: true) });
            var layout = CityLayout.Plan(site, CityScope.Tile(float2.zero), GridSettings(new CityDesign()));
            var st = layout.Stats;
            Assert.Equal(0, st.Tunnels);
            Assert.Equal(0, st.TunnelUnmet);
            Assert.True(st.ValidationOverlaps == 0, "overlaps " + st.ValidationOverlaps + " " + st.ValidationNote);
            Assert.True(st.ValidationInvalidShapes == 0, "invalid " + st.ValidationInvalidShapes + " " + st.ValidationNote);

            // the horizontal grid edge between x = -145 and x = 0 still spans the power line at x = -72
            var s = GridSettings(new CityDesign());
            var rect = CityScope.Tile(float2.zero).Bounds;
            float gMinX = rect.Min.x + s.EdgeMarginM;
            float stepX = (rect.Max.x - rect.Min.x - 2f * s.EdgeMarginM) / s.LocalCells;
            float xa = gMinX + 1 * stepX, xb = gMinX + 2 * stepX;
            Assert.True(xa < -72f && xb > -72f, $"{xa} .. {xb}");
            Assert.Contains(layout.Roads, e =>
                e.GridKind == 1 && Math.Abs(e.StartXZ.y - e.EndXZ.y) < 0.5f
                && Math.Min(e.StartXZ.x, e.EndXZ.x) <= xa + 1f && Math.Max(e.StartXZ.x, e.EndXZ.x) >= xb - 1f);
        }
    }
}
