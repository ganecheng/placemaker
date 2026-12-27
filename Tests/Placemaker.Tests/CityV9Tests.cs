using System;
using System.Collections.Generic;
using System.Linq;
using Placemaker.Core;
using Placemaker.Core.Build;
using Placemaker.Core.City;
using Unity.Mathematics;
using Xunit;

namespace Placemaker.Tests
{
    // V9: underpasses (ramp / tunnel / ramp) where ordinary city roads cross the highway corridor.
    public class CityV9Tests
    {
        private static CityEdgeTerrain FlatEdge(float length, Func<float, float> height = null)
        {
            var t = new CityEdgeTerrain { Length = length, H = new float[(int)Math.Ceiling(length) + 1] };
            for (int i = 0; i < t.H.Length; i++)
            {
                float s = length * i / (t.H.Length - 1);
                t.H[i] = height != null ? height(s) : 100f;
            }
            return t;
        }

        private static List<CityUnderpass.Crossing> TwoCarriageways(float center, float sin, float offset = 10f)
        {
            return new List<CityUnderpass.Crossing>
            {
                new CityUnderpass.Crossing(center - offset / sin, sin),
                new CityUnderpass.Crossing(center + offset / sin, sin),
            };
        }

        private static CityLayoutSettings V9Settings()
        {
            var s = CityLayoutSettings.ForDesign(new CityDesign());
            s.EdgeMarginM = 500f; // V9 underpass expectations use the layout they were calibrated on
            return s;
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
        public void UnderpassConstantsLeaveRoomForTheTunnelMesh()
        {
            var st = CityLayoutSettings.ForDesign(new CityDesign());
            Assert.InRange(st.TunnelMaxGrade, 0.05f, 0.2f);         // the road prefab clamps at 0.20
            Assert.True(st.TunnelCover >= 8.2f, "cover " + st.TunnelCover); // tunnel mesh 6.0 + highway underside -1.8 = 7.8
            Assert.True(st.TunnelPortalSpacing > 0f && st.TunnelPortalSpacing < st.TunnelMaxLength);
            Assert.True(st.TunnelJunctionLead >= 0f);
            Assert.True(st.HighwayPrefabWidth >= 8f);
        }

        [Fact]
        public void UnderpassProfileOnAFlatEdgeIsOrderedAndRespectsTheConstants()
        {
            var st = CityLayoutSettings.ForDesign(new CityDesign());
            // (V13) 20 m depth at an 11 % grade needs ~182 m of ramp on each side of the crossing corridor.
            const float len = 440f;
            var terrain = FlatEdge(len);
            var cr = TwoCarriageways(len * 0.5f, 1f);
            bool ok = CityUnderpass.TryBuild(st.WidthOf(CityRoadClass.Local), terrain, cr, st, out var pieces, out string why, out float coverMin);
            Assert.True(ok, "profile should fit a mid-edge perpendicular crossing: " + why);
            Assert.NotNull(pieces);
            Assert.True(pieces.Length >= 5, "pieces " + pieces.Length);
            float prev = 0f;
            foreach (var p in pieces)
            {
                Assert.True(p.T0 >= prev - 1e-4f && p.T1 > p.T0, "ordered pieces");
                Assert.True(p.T0 >= -1e-4f && p.T1 <= 1f + 1e-4f, "inside the edge");
                if (p.Tunnel)
                {
                    float slope = Math.Abs(p.Y1 - p.Y0) / Math.Max(0.01f, (p.T1 - p.T0) * len);
                    Assert.True(slope <= st.TunnelMaxGrade + 0.01f, $"ramp grade {slope:F3}");
                    Assert.True(Math.Min(p.Y0, p.Y1) < terrain.At(0.5f * len) - 1f, "tunnel piece is below ground");
                }
                prev = p.T1;
            }
            Assert.Equal(1f, pieces[pieces.Length - 1].T1, 3);
            Assert.True(pieces[0].Tunnel == false && pieces[pieces.Length - 1].Tunnel == false, "ground at both ends");
            Assert.Contains(pieces, p => p.Tunnel);
            float portals = pieces.Where(p => p.Tunnel).Sum(p => (p.T1 - p.T0) * len);
            Assert.InRange(portals, st.TunnelPortalSpacing, st.TunnelMaxLength);
            Assert.True(coverMin >= st.TunnelCover - 0.01f, "cover " + coverMin);
        }

        [Fact]
        public void UnderpassProfileRefusesNearJunctionShortEdgeAndSteepTerrain()
        {
            var st = CityLayoutSettings.ForDesign(new CityDesign());
            const float len = 185.2f;
            var flat = FlatEdge(len);
            // near the junction: the ramp cannot reach the ground before the edge end
            Assert.False(CityUnderpass.TryBuild(st.WidthOf(CityRoadClass.Local), flat, TwoCarriageways(25f, 1f), st, out _, out string why1, out _), "near junction");
            Assert.False(string.IsNullOrEmpty(why1));
            // short edge
            Assert.False(CityUnderpass.TryBuild(st.WidthOf(CityRoadClass.Local), FlatEdge(90f), TwoCarriageways(45f, 1f), st, out _, out _, out _), "short edge");
            // terrain descending toward the crossing: the ramp has to dive much deeper in the world
            var slope = FlatEdge(len, s => 100f - 0.09f * s);
            Assert.False(CityUnderpass.TryBuild(st.WidthOf(CityRoadClass.Local), slope, TwoCarriageways(len * 0.5f, 1f), st, out _, out _, out _), "steep descent");
            // a very shallow crossing angle widens the corridor beyond what the edge can hold
            Assert.False(CityUnderpass.TryBuild(st.WidthOf(CityRoadClass.Local), flat, TwoCarriageways(len * 0.5f, 0.25f), st, out _, out _, out _), "shallow angle");
        }

        private static bool SegCross(float2 p, float2 p2, float2 q, float2 q2, out float t)
        {
            t = 0f;
            float2 r = p2 - p, s = q2 - q;
            float denom = r.x * s.y - r.y * s.x;
            if (Math.Abs(denom) < 1e-6f) return false;
            float2 qp = q - p;
            t = (qp.x * s.y - qp.y * s.x) / denom;
            float u = (qp.x * r.y - qp.y * r.x) / denom;
            return t > 0.001f && t < 0.999f && u > 0.001f && u < 0.999f;
        }

        [Fact]
        public void WholeMapHighwayIsCrossedByUnderpassesOnly()
        {
            var site = FlatWholeMap();
            var layout = CityLayout.Plan(site, CityScope.WholeMap(), V9Settings());
            var st = layout.Stats;
            Assert.True(st.Tunnels > 0, $"tunnels {st.Tunnels} unmet {st.TunnelUnmet} note {layout.HighwayNote}");
            Assert.Equal(0, st.TunnelUnmet);
            Assert.True(st.Connected);
            Assert.True(st.GatesAttached >= st.Gates, $"gates {st.GatesAttached}/{st.Gates}");
            var tunnels = layout.Roads.Where(e => e.TunnelProfile != null).ToList();
            Assert.Equal(st.Tunnels, tunnels.Count);
            foreach (var e in tunnels)
            {
                Assert.True(e.GridKind >= 0);
                Assert.True(e.Class != CityRoadClass.Highway);
                var t = e.TunnelProfile;
                // (V12) a profile is sliced onto each edge of a multi-edge run, so an edge may be fully tunnel
                // (ramp / deep / ramp / ground pieces come from the whole run); it must cover the edge in order.
                Assert.True(t.Length >= 1, "profile shape");
                Assert.Equal(0f, t[0].T0, 3);
                Assert.Equal(1f, t[t.Length - 1].T1, 3);
                for (int k = 1; k < t.Length; k++)
                    Assert.True(t[k].T0 >= t[k - 1].T1 - 1e-4f && t[k].T1 > t[k].T0, "profile ordered");
            }
            // the highway is no longer split at crossings and no grid road is cut short around it
            var highway = layout.Roads.Where(e => e.Class == CityRoadClass.Highway).ToList();
            Assert.True(highway.Count >= 20, "highway edges " + highway.Count);
            Assert.All(highway, h => Assert.True(h.LengthM >= 1f));
            // every kept ordinary road that intersects a highway carriageway has an underpass and the crossing lies
            // in the deep covered tunnel section (the highway stays at grade above it)
            int crossings = 0;
            foreach (var r in layout.Roads)
            {
                // grid roads only: margin access links and stitched connectors are not grid crossings
                if (r.Class == CityRoadClass.Highway || r.MarginLink || r.GridKind < 0) continue;
                foreach (var h in highway)
                {
                    if (!SegCross(r.StartXZ, r.EndXZ, h.StartXZ, h.EndXZ, out float tr)) continue;
                    crossings++;
                    Assert.True(r.TunnelProfile != null, $"{r.Class} at ({r.Mid.x:F0},{r.Mid.y:F0}) crosses the highway without an underpass");
                    float s = tr * r.LengthM;
                    bool covered = false;
                    foreach (var pc in r.TunnelProfile)
                        if (pc.Deep && pc.T0 * r.LengthM - 0.5f <= s && s <= pc.T1 * r.LengthM + 0.5f) covered = true;
                    Assert.True(covered, $"{r.Class} at ({r.Mid.x:F0},{r.Mid.y:F0}) crosses the highway outside the deep tunnel section");
                }
            }
            Assert.True(crossings > 0, "the flat map highway crosses some kept grid roads");
            Assert.True(st.ValidationOverlaps == 0, "overlaps " + st.ValidationOverlaps + " " + st.ValidationNote);
            Assert.True(st.ValidationInvalidShapes == 0, "invalid " + st.ValidationInvalidShapes + " " + st.ValidationNote);
            // the validator catches a tunnel piece that would come out of the ground
            var first = tunnels[0];
            var saved = first.TunnelProfile;
            var bad = (CityTunnelPiece[])saved.Clone();
            int ti = Array.FindIndex(saved, pc => pc.Tunnel);
            Assert.True(ti >= 0, "a tunnel edge has a tunnel piece");
            bad[ti].Y0 = 1000f; bad[ti].Y1 = 1000f;
            first.TunnelProfile = bad;
            var second = new CityLayoutStats();
            CityPlanValidator.Run(layout, second);
            Assert.True(second.ValidationInvalidShapes > 0, "a broken profile must be reported");
            first.TunnelProfile = saved;
        }

        [Fact]
        public void ChunkPlanEmitsPlannedTunnelProfiles()
        {
            var site = FlatWholeMap();
            var layout = CityLayout.Plan(site, CityScope.WholeMap(), V9Settings());
            var plans = CityChunkPlans.Build(layout);
            var profileEdges = layout.Roads.Where(e => e.TunnelProfile != null).ToList();
            Assert.NotEmpty(profileEdges);
            int tunnelNets = 0;
            foreach (var cp in plans)
            {
                if (cp.RoadItems <= 0) continue;
                var plan = CityChunkPlans.EnsureRoads(layout, cp);
                Assert.NotNull(plan);
                var nets = plan.Layers[0].Nets;
                Assert.Equal(nets.Count, cp.RoadItems);
                foreach (var n in nets)
                {
                    if (!n.Tunnel) continue;
                    tunnelNets++;
                    Assert.False(n.FollowTerrain);
                    // (V13) no forced Tunnel upgrade: the negative planned heights let the game's elevation
                    // classifier pick the lowered ramp / tunnel portal / tunnel compositions itself
                    Assert.Empty(n.Upgrades ?? Array.Empty<string>());
                }
            }
            int expected = profileEdges.Sum(e => e.TunnelProfile.Count(p => p.Tunnel));
            Assert.Equal(expected, tunnelNets);
            Assert.True(tunnelNets >= 2, "each crossing road gets tunnel pieces");
        }
    }
}
