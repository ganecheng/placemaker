using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using Placemaker.Core;
using Placemaker.Core.Build;
using Placemaker.Core.City;
using Placemaker.Core.Layers.Common;
using Placemaker.Core.Tool;
using Unity.Mathematics;
using Xunit;

namespace Placemaker.Tests
{
    public class CityTests
    {
        // ───────────── helpers ─────────────

        private static CitySite FlatSite(float2 center, float size, float cell = 16f)
        {
            float h = size * 0.5f;
            return CitySite.Create(center - new float2(h), center + new float2(h), cell);
        }

        private static void Fill(CitySite site, Func<float2, float> height)
        {
            for (int j = 0; j < site.NZ; j++)
                for (int i = 0; i < site.NX; i++)
                    site.SetHeight(i, j, height(site.NodeAt(i, j)));
        }

        private static void Water(CitySite site, Func<float2, bool> wet)
        {
            for (int j = 0; j < site.NZ; j++)
                for (int i = 0; i < site.NX; i++)
                    site.SetWater(i, j, wet(site.NodeAt(i, j)) ? 1.5f : 0f);
        }

        private static void AssertLayoutInvariants(CityLayout layout)
        {
            Assert.NotNull(layout);
            Assert.All(layout.Roads, e =>
            {
                Assert.True(e.LengthM >= 1f);
                Assert.True(e.Chunk >= 0 && e.Chunk < layout.Chunks.Count, "edge chunk index");
                Assert.False(string.IsNullOrEmpty(e.Asset));
            });
            Assert.All(layout.Blocks, b => Assert.True(b.Chunk >= 0 && b.Chunk < layout.Chunks.Count, "block chunk index"));
            var st = layout.Stats;
            Assert.Equal(layout.Roads.Count, st.EdgesHighway + st.EdgesArterial + st.EdgesCollector + st.EdgesLocal);
            Assert.Equal(layout.Blocks.Count, st.Blocks);
            Assert.Equal(layout.Chunks.Count, st.Chunks);
            Assert.True(st.SkippedWater >= 0 && st.SkippedSteep >= 0 && st.SkippedObstacle >= 0 && st.SkippedIsolated >= 0 && st.SkippedHighway >= 0);
            Assert.Equal(st.SkippedCells * st.CellSizeM * st.CellSizeM, st.SkippedAreaM2, 1);
            // V3 land use: zoning strips sit inside their blocks, use real zone prefabs, and their cells add up
            var lu = layout.LandUse;
            Assert.NotNull(lu);
            Assert.Equal(layout.Blocks.Count, lu.BlockClass.Length);
            Assert.Equal(layout.Blocks.Count, lu.BlockFamily.Length);
            Assert.Equal(st.ReservedBlocks, lu.BlockClass.Count(c => c == CityLandClass.Reserved));
            Assert.Equal(st.ZoningQuads, lu.Quads.Count);
            Assert.Equal(st.ZoningCells, lu.Quads.Sum(q => q.Cells));
            Assert.Equal(st.ZoningCells, st.ZoneKindCells.Values.Sum());
            int zoned = 0;
            foreach (var q in lu.Quads)
            {
                Assert.True(q.Block >= 0 && q.Block < layout.Blocks.Count, "quad block");
                Assert.True(q.Chunk >= 0 && q.Chunk < layout.Chunks.Count, "quad chunk");
                Assert.True(q.DepthFrom >= 0 && q.DepthTo < LandUse.MaxRows && q.DepthFrom <= q.DepthTo, "quad rows");
                Assert.NotEqual(CityLandClass.Reserved, lu.BlockClass[q.Block]);
                Assert.Equal(ZoneKinds.PrefabId(q.Kind), q.ZoneId);
                Assert.NotEqual(CityBlockFamily.None, LandUse.FamilyOfKind(q.Kind));
                var b = layout.Blocks[q.Block];
                float2 mn = math.min(math.min(b.Ring[0], b.Ring[1]), math.min(b.Ring[2], b.Ring[3]));
                float2 mx = math.max(math.max(b.Ring[0], b.Ring[1]), math.max(b.Ring[2], b.Ring[3]));
                Assert.True(math.all(q.Min >= mn - 0.05f) && math.all(q.Max <= mx + 0.05f), $"quad {q.Block} outside its block");
                zoned += q.Cells;
            }
            Assert.Equal(zoned, st.ZoningCells);
        }

        private static string Fingerprint(CityLayout l)
        {
            var sb = new System.Text.StringBuilder();
            foreach (var e in l.Roads)
                sb.Append(e.Class).Append(':').Append((int)e.A.x).Append(',').Append((int)e.A.z).Append('>').Append((int)e.D.x).Append(',').Append((int)e.D.z).Append(';');
            return sb.ToString();
        }

        // ───────────── layout: tile / region / whole map ─────────────

        [Fact]
        public void TileLayoutBuildsAConnectedSixBySixGrid()
        {
            var site = FlatSite(float2.zero, 600f, 8f);
            var scope = CityScope.Tile(float2.zero);
            var layout = CityLayout.Plan(site, scope);
            AssertLayoutInvariants(layout);

            var st = layout.Stats;
            Assert.Equal(6, CityLayoutSettings.For(CityScopeKind.SingleTile).LocalCells);
            Assert.Equal(84, layout.Roads.Count);                 // 2 × 7 lines × 6 segments
            Assert.Equal(36, st.Blocks);                          // 6 × 6 cells of land
            Assert.Equal(1, st.Chunks);                           // the whole tile is one chunk
            Assert.Equal(1, layout.Chunks.Count);
            Assert.Equal(0, st.EdgesHighway);
            Assert.Equal(0, st.EdgesArterial);
            Assert.Equal(36, st.EdgesCollector);                  // lines 0, 3, 6
            Assert.Equal(48, st.EdgesLocal);
            Assert.Equal(30f, st.EdgeMarginM, 2);                  // V8 tile default edge margin
            Assert.Equal(8, st.SkippedMargin);
            Assert.Equal(8, st.SkippedCells);                     // margin cells reported in skipped cells
            Assert.Equal(7_560.0, st.RoadM, 1);                   // 84 × 540/6 m
            Assert.Equal(45, st.Junctions);                       // 5×5 degree-4 + 20 boundary degree-3
            Assert.Equal(0, st.Gates);
            Assert.True(st.Connected);
            Assert.Equal(600 * 600, st.AreaM2);
            Assert.Equal(540.0 / 6.0, st.CellSizeM, 3);
            Assert.All(layout.Roads, e => Assert.Equal(0, e.Chunk));
            Assert.All(layout.Blocks, b => Assert.Equal(0, b.Chunk));

            // deterministic
            var again = CityLayout.Plan(site, scope);
            Assert.Equal(Fingerprint(layout), Fingerprint(again));
            Assert.Equal(st.Blocks, again.Stats.Blocks);
        }

        [Fact]
        public void TileChunkPlanCarriesEveryRoadWithExplicitAssets()
        {
            var site = FlatSite(float2.zero, 600f, 8f);
            var layout = CityLayout.Plan(site, CityScope.Tile(float2.zero));
            var chunks = CityChunkPlans.Build(layout);
            Assert.Single(chunks);
            var cp = chunks[0];
            Assert.Equal(0, cp.Index);
            Assert.Equal(84, cp.Edges.Length);
            Assert.Equal(84, cp.Items);
            Assert.Equal(84, cp.EdgeIndices.Length);
            Assert.Equal(7_560f, cp.RoadM, 1);
            var layer = cp.Plan.Layers[0];
            Assert.Equal(CityLayout.GeneratorId, layer.GeneratorId);
            Assert.Equal(84, layer.Nets.Count);
            foreach (var n in layer.Nets)
            {
                Assert.True(n.FollowTerrain);
                Assert.True(n.Asset.Id == "Small Road" || n.Asset.Id == "Medium Road", "asset " + n.Asset.Id);
                Assert.True(n.Asset.Fallbacks != null && n.Asset.Fallbacks.Length > 0);
                Assert.True(n.Role == NetRole.Street || n.Role == NetRole.Avenue);
            }
            Assert.Contains(layer.Nets, n => n.Asset.Id == "Medium Road");
            Assert.Contains(layer.Nets, n => n.Asset.Id == "Small Road" && n.Role == NetRole.Street);
            // Flatten counts and marks the whole plan loose (ordinary roads, no group)
            var work = PlanWork.Flatten(cp.Plan, null);
            Assert.Equal(84, work.DefinitionCount);
            Assert.True(work.AllLoose);
            Assert.All(work.Nets, w => Assert.Equal("net.road", w.Category));
        }

        [Fact]
        public void RegionLayoutHasFourChunksAndHierarchySpacing()
        {
            var site = FlatSite(new float2(1000f, 2000f), 1800f, 16f);
            var layout = CityLayout.Plan(site, CityScope.Region(new float2(1000f, 2000f)));
            AssertLayoutInvariants(layout);
            var st = layout.Stats;
            Assert.Equal(312, layout.Roads.Count);                // 2 × 13 lines × 12 segments
            Assert.Equal(144, st.Blocks);                         // 12 × 12
            Assert.Equal(4, st.Chunks);
            Assert.Equal(4, layout.Chunks.Count);
            Assert.Equal(96, st.EdgesArterial);                   // lines 0,4,8,12
            Assert.Equal(72, st.EdgesCollector);                  // lines 2,6,10
            Assert.Equal(144, st.EdgesLocal);
            Assert.Equal(100f, st.EdgeMarginM, 2);
            Assert.Equal(41_600.0, st.RoadM, 1);                  // 312 × 1600/12 m
            Assert.True(st.Connected);
            Assert.All(layout.Chunks, c => Assert.True(c.EdgeCount > 0));
            Assert.Equal(layout.Roads.Count, layout.Chunks.Sum(c => c.EdgeCount));

            var plans = CityChunkPlans.Build(layout);
            Assert.Equal(4, plans.Count);
            Assert.Equal(312, plans.Sum(p => p.Items));
            Assert.All(plans, p => Assert.InRange(p.Items, 72, 84));
            foreach (var p in plans)
            {
                Assert.InRange(p.Center.x, 1000f - 900f, 1000f + 900f);
                Assert.InRange(p.Center.y, 2000f - 900f, 2000f + 900f);
            }
            var job = CityJob.FromLayout(layout, plans);
            Assert.Equal(4, job.Total);
            Assert.Equal(312, job.TotalRoadItems);
            Assert.Equal(plans.Sum(p => p.ZoneCells), job.TotalZoneCells);
            Assert.True(job.TotalZoneCells > 0, "region zoning cells");
            Assert.Equal(plans.Sum(p => p.WaterItems), job.TotalWaterItems);
            Assert.Equal(plans.Sum(p => p.PowerItems), job.TotalPowerItems);
            Assert.Equal(0, job.TotalWaterItems);      // dry flat site: no groundwater, no shoreline
            Assert.True(job.TotalPowerItems > 0, "region power plants");
            Assert.Equal(job.TotalRoadItems + job.TotalZoneCells + job.TotalWaterItems + job.TotalPowerItems + job.TotalServiceItems + job.TotalAmenityItems, job.TotalItems);
            Assert.Equal(new[] { "1", "2", "3", "4" }, job.Chunks.Select(c => c.Id));
            Assert.Equal(CityScopeKind.Region, job.Scope.Kind);
        }

        [Fact]
        public void WholeMapLayoutConnectsGatesWithHighwayAndBuildsInThirtySixChunks()
        {
            var site = FlatSite(float2.zero, CityScope.MapSizeMeters, 112f);
            var rect = CityScope.WholeMap().Bounds;
            site.Gates.Add(new CityGate { Name = "E-south", Point = new float2(rect.Max.x + 4f, -999f), AttachId = 101 });
            site.Gates.Add(new CityGate { Name = "E-north", Point = new float2(rect.Max.x + 1f, -979f), AttachId = 102 });
            site.Gates.Add(new CityGate { Name = "W-south", Point = new float2(rect.Min.x - 6f, -2831f), AttachId = 103 });
            site.Gates.Add(new CityGate { Name = "W-north", Point = new float2(rect.Min.x - 4f, -2811f), AttachId = 104 });

            var sw = Stopwatch.StartNew();
            var layout = CityLayout.Plan(site, CityScope.WholeMap());
            sw.Stop();
            AssertLayoutInvariants(layout);
            Assert.True(sw.ElapsedMilliseconds < 15_000, "map layout took " + sw.ElapsedMilliseconds + " ms");
            var st = layout.Stats;

            Assert.Equal(4, st.Gates);
            Assert.Equal(4, st.GatesAttached);
            Assert.Equal(36, st.Chunks);
            Assert.Equal(36, layout.Chunks.Count);
            Assert.True(st.EdgesHighway >= 20, "highway edges " + st.EdgesHighway);
            Assert.True(st.RoadMHighway >= 25_000.0, "highway m " + st.RoadMHighway);
            Assert.True(st.EdgesArterial > 1_700, "arterial edges " + st.EdgesArterial);
            Assert.True(st.EdgesCollector > 3_000, "collector edges " + st.EdgesCollector);
            Assert.True(st.Blocks > 700, "blocks " + st.Blocks);
            // V6 multi-town: 3 × 3 towns, rural cells between them left unbuilt
            Assert.Equal(9, st.Towns);
            Assert.Equal(9, layout.Towns.Count);
            Assert.True(st.SkippedRural > 4_000, "rural cells " + st.SkippedRural);
            Assert.Contains(layout.Towns, t => t.Main);
            Assert.Equal(1, layout.Towns.Count(t => t.Main));
            // V8 edge margin leaves the border unbuilt and reports its skipped cells
            Assert.Equal(500f, st.EdgeMarginM, 2);
            Assert.True(st.SkippedMargin > 500, "margin cells " + st.SkippedMargin);
            Assert.Equal(st.SkippedMargin, st.SkippedCells);
            Assert.True(st.Connected);
            Assert.Equal(0, st.SkippedWater);
            Assert.Equal(0, st.SkippedSteep);
            Assert.Equal(0, st.SkippedObstacle);
            Assert.Equal(0, st.SkippedHighway);
            Assert.True(st.SkippedRural > 0);
            // (V9) each gate attach id sits on exactly one highway end; gate access roads also attach to the gate
            // (the highway makes no at-grade junction with the grid, so the grid reaches the gates by its own roads)
            var attaches = layout.Roads.SelectMany(e => new[] { e.StartAttach, e.EndAttach }).Where(a => a >= 0).ToList();
            foreach (long id in new long[] { 101, 102, 103, 104 })
            {
                Assert.Equal(1, layout.Roads.Count(e => e.Class == CityRoadClass.Highway && (e.StartAttach == id || e.EndAttach == id)));
                Assert.True(attaches.Count(a => a == id) >= 1, "gate " + id + " attach");
            }
            Assert.All(layout.Chunks, c => Assert.True(c.EdgeCount > 0));
            Assert.True(st.Tunnels > 0, "V9 underpasses " + st.Tunnels);
            Assert.Equal(0, st.TunnelUnmet);

            var plans = CityChunkPlans.Build(layout);
            Assert.Equal(36, plans.Count);
            int extraTunnelNets = layout.Roads.Where(e => e.TunnelProfile != null).Sum(e => e.TunnelProfile.Length - 1);
            Assert.True(extraTunnelNets > 0, "tunnel pieces " + extraTunnelNets);
            Assert.Equal(layout.Roads.Count + extraTunnelNets, plans.Sum(p => p.Items));
            var job = CityJob.FromLayout(layout, plans);
            Assert.Equal(36, job.Total);
            Assert.Equal(layout.Roads.Count + extraTunnelNets, job.TotalRoadItems);
            Assert.True(job.TotalZoneCells > 0, "whole-map zoning cells");
            Assert.Equal(0, job.TotalWaterItems);      // dry map: no groundwater, no shoreline
            Assert.True(job.TotalPowerItems > 0, "whole-map power plants");
            Assert.Equal(job.TotalRoadItems + job.TotalZoneCells + job.TotalWaterItems + job.TotalPowerItems + job.TotalServiceItems + job.TotalAmenityItems, job.TotalItems);

            // deterministic
            var again = CityLayout.Plan(site, CityScope.WholeMap());
            Assert.Equal(st.RoadM, again.Stats.RoadM, 3);
            Assert.Equal(st.EdgesHighway, again.Stats.EdgesHighway);
            Assert.Equal(st.GatesAttached, again.Stats.GatesAttached);
            Assert.Equal(Fingerprint(layout), Fingerprint(again));
        }

        [Fact]
        public void WholeMapConnectorStitchesRoadComponentsAcrossAPassableGap()
        {
            // A thin water band between two grid columns (full height) except a narrow land gap between two
            // grid rows: the grid edges cannot cross the band, but a straight diagonal connector can pass the gap.
            float2 mn = new float2(-7168f), mx = new float2(7168f);
            var site = CitySite.Create(mn, mx, 28f);
            float gMin = -7168f + 500f, S = 13336f / 72f;
            float bandX = gMin + 34.5f * S;
            float row34 = gMin + 34f * S, row35 = gMin + 35f * S;
            float gapLo = row34 + 15f, gapHi = row35 - 13f;
            for (int j = 0; j < site.NZ; j++)
            {
                float z = mn.y + j * site.Cell;
                for (int i = 0; i < site.NX; i++)
                {
                    float x = mn.x + i * site.Cell;
                    if (Math.Abs(x - bandX) < 56f && (z < gapLo || z > gapHi)) site.SetWater(i, j, 5f);
                }
            }
            var layout = CityLayout.Plan(site, CityScope.WholeMap());
            var st = layout.Stats;
            Assert.True(st.Connectors >= 1, "connectors " + st.Connectors);
            Assert.Equal(1, st.ComponentsKept);
            Assert.True(st.Connected);
            Assert.True(st.Towns >= 2 && st.Blocks > 0);
            var connectors = layout.Roads.Where(e => e.GridKind == -1 && e.Class == CityRoadClass.Collector).ToList();
            Assert.NotEmpty(connectors);
            Assert.All(connectors, c => Assert.True(c.StartNode >= 0 && c.EndNode >= 0 && c.LengthM > 12f));

            var again = CityLayout.Plan(site, CityScope.WholeMap());
            Assert.Equal(st.Connectors, again.Stats.Connectors);
            Assert.Equal(layout.Roads.Count, again.Roads.Count);
            Assert.Equal(st.Blocks, again.Stats.Blocks);
        }

        [Fact]
        public void WholeMapLazyChunkPlansMatchEagerAndMaterialiseOnDemand()
        {
            var site = FlatSite(float2.zero, CityScope.MapSizeMeters, 112f);
            var layout = CityLayout.Plan(site, CityScope.WholeMap());
            var eager = CityChunkPlans.Build(layout);
            var lazy = CityChunkPlans.Build(layout, lazy: true);
            Assert.Equal(36, eager.Count);
            Assert.Equal(eager.Count, lazy.Count);
            for (int i = 0; i < eager.Count; i++)
            {
                Assert.NotNull(eager[i].Plan);
                Assert.Null(lazy[i].Plan);
                Assert.Equal(eager[i].Items, lazy[i].Items);
                // (V9) one net item per road edge, plus one per extra underpass piece
                int expectedNets = 0;
                foreach (var e in eager[i].Edges) expectedNets += e.TunnelProfile != null ? e.TunnelProfile.Length : 1;
                Assert.Equal(expectedNets, lazy[i].Items);
                Assert.Equal(expectedNets, eager[i].Plan.Layers[0].Nets.Count);
                Assert.Equal(eager[i].ZoneCells, lazy[i].ZoneCells);
                Assert.Equal(eager[i].ZoneQuads, lazy[i].ZoneQuads);
                Assert.Equal(eager[i].EdgeIndices, lazy[i].EdgeIndices);
                Assert.Equal(eager[i].Utilities.Length, lazy[i].Utilities.Length);
                Assert.Equal(eager[i].Services.Length, lazy[i].Services.Length);
                Assert.Equal(eager[i].Amenities.Length, lazy[i].Amenities.Length);
                Assert.Equal(eager[i].UtilityPlan == null, lazy[i].UtilityPlan == null);
            }
            // job totals are identical from the lightweight metadata alone
            var je = CityJob.FromLayout(layout, eager);
            var jl = CityJob.FromLayout(layout, lazy);
            Assert.Equal(je.TotalRoadItems, jl.TotalRoadItems);
            Assert.Equal(je.TotalZoneCells, jl.TotalZoneCells);
            Assert.Equal(je.TotalWaterItems, jl.TotalWaterItems);
            Assert.Equal(je.TotalPowerItems, jl.TotalPowerItems);
            Assert.Equal(je.TotalServiceItems, jl.TotalServiceItems);
            Assert.Equal(je.TotalAmenityItems, jl.TotalAmenityItems);
            Assert.Equal(je.TotalItems, jl.TotalItems);

            // materialise one town chunk on demand: same nets / zoning as the eager plan, cached afterwards
            int ci = eager.FindIndex(c => c.Items > 0 && c.ZoneQuads > 0);
            Assert.True(ci >= 0, "no chunk with roads and zoning");
            var cp = lazy[ci];
            var plan = CityChunkPlans.EnsurePlan(layout, cp);
            Assert.NotNull(plan);
            Assert.Same(plan, cp.Plan);
            Assert.Same(plan, CityChunkPlans.EnsurePlan(layout, cp));
            var eagerPlan = eager[ci].Plan;
            Assert.Equal(eagerPlan.Layers[0].Nets.Count, plan.Layers[0].Nets.Count);
            Assert.Equal(eagerPlan.Layers[0].Zoning.Count, plan.Layers[0].Zoning.Count);
            Assert.Equal(eagerPlan.Layers[0].Nets[0].Asset.Id, plan.Layers[0].Nets[0].Asset.Id);
            Assert.Equal(eagerPlan.Layers[0].Nets[0].A, plan.Layers[0].Nets[0].A);
            Assert.Equal(eagerPlan.Layers[0].Zoning[0].ZoneId, plan.Layers[0].Zoning[0].ZoneId);

            // deterministic lazy metadata
            var lazy2 = CityChunkPlans.Build(layout, lazy: true);
            for (int i = 0; i < lazy.Count; i++)
            {
                Assert.Equal(lazy[i].Items, lazy2[i].Items);
                Assert.Equal(lazy[i].ZoneCells, lazy2[i].ZoneCells);
                Assert.Equal(lazy[i].EdgeIndices, lazy2[i].EdgeIndices);
            }
        }

        [Fact]
        public void FailedChunksAreIsolatedListedAndShownInUi()
        {
            var p = new CityProgress(FakeJob(4, 10));
            p.BeginBuild();
            p.BeginChunk(0);
            p.ChunkDone(0, 0, 10, 0, 0, 0, 1.0);
            p.BeginChunk(1);
            p.ChunkFailed(1, "Placemaker.Build.Failed", new object[] { "Roads" }, 1.2);
            p.ChunkFailed(1, "Placemaker.Build.Failed", null, 1.3);   // duplicate failure is ignored
            Assert.Single(p.Failures);
            Assert.Equal(1, p.Failures[0].Index);
            Assert.Equal("2", p.Failures[0].Id);
            Assert.Equal("Placemaker.Build.Failed", p.Failures[0].ErrorKey);
            Assert.Equal(1, p.Failed);
            AssertProgressInvariants(p);

            // the job continues after an isolated chunk failure and still finishes Done
            p.BeginChunk(2);
            p.ChunkDone(2, 0, 10, 0, 0, 0, 0.8);
            p.BeginChunk(3);
            p.ChunkDone(3, 0, 10, 0, 0, 0, 0.4);
            p.Finish();
            Assert.Equal(CityJobStage.Done, p.Stage);
            Assert.Equal(3, p.Done);
            Assert.Equal(1, p.Failed);
            Assert.Single(p.Failures);
            AssertProgressInvariants(p);

            var ui = CityUi.State(new CityUiInput { View = true, Stage = "done", ScopeKind = CityScopeKind.Region, Progress = p }, 29);
            var failures = ui["build"]["failures"];
            Assert.NotNull(failures);
            Assert.Equal(1, failures.Items.Count);
            var f0 = failures.Items[0];
            Assert.Equal(1, f0["index"].AsNumber());
            Assert.Equal("2", f0["id"].AsString());
            Assert.Equal("Placemaker.Build.Failed", f0["error"]["key"].AsString());
            Assert.Equal(1.2, f0["seconds"].AsNumber(), 2);

            // streaming capture phase is part of the planning contract
            var sitePhase = CityUi.State(new CityUiInput { View = true, Stage = "planning", PlanningPhase = "site", PlanningProgress = 0.05 }, 29);
            Assert.Equal("site", sitePhase["planning"]["phase"].AsString());
            Assert.Equal(0.05, sitePhase["planning"]["progress"].AsNumber(), 3);
        }

        // ───────────── clipping: water / steep / obstacles / existing nets ─────────────

        [Fact]
        public void WaterCellsAndRoadsOverWaterAreSkipped()
        {
            var site = FlatSite(float2.zero, 600f, 8f);
            Water(site, p => p.x < -100f && p.y < -100f);          // a pond in the south-west corner
            var layout = CityLayout.Plan(site, CityScope.Tile(float2.zero));
            AssertLayoutInvariants(layout);
            var st = layout.Stats;
            Assert.Equal(4, st.SkippedWater);
            Assert.Equal(32, layout.Blocks.Count);
            Assert.True(st.Connected);
            // no kept road sample sits in water
            foreach (var e in layout.Roads)
                for (int k = 0; k <= 8; k++)
                {
                    float2 p = math.lerp(e.A.xz, e.D.xz, k / 8f);
                    Assert.True(site.WaterAt(p) <= 0.26f, $"road in water at {p}");
                }
        }

        [Fact]
        public void RiverSplitsTheGridAndTheDisconnectedSideIsDropped()
        {
            var site = FlatSite(float2.zero, 600f, 8f);
            Water(site, p => math.abs(p.x) <= 40f);                // river straight through the tile
            var layout = CityLayout.Plan(site, CityScope.Tile(float2.zero));
            AssertLayoutInvariants(layout);
            var st = layout.Stats;
            Assert.True(st.SkippedWater >= 4);
            Assert.True(st.ComponentsDropped >= 1);
            Assert.True(st.IsolatedEdgesDropped > 0);
            Assert.True(st.SkippedIsolated > 0);
            Assert.True(st.Blocks > 0 && st.Blocks < 36);
            Assert.True(st.Connected);                             // everything kept is one reachable component
            // kept roads sit on one side only
            Assert.True(layout.Roads.All(e => e.Mid.x < -40f) || layout.Roads.All(e => e.Mid.x > 40f));
        }

        [Fact]
        public void SteepRampCellsAndRoadsAreSkipped()
        {
            var site = FlatSite(float2.zero, 600f, 8f);
            Fill(site, p => 0.5f * math.clamp(p.x, -100f, 100f));  // 50% ramp across the middle
            var layout = CityLayout.Plan(site, CityScope.Tile(float2.zero));
            AssertLayoutInvariants(layout);
            var st = layout.Stats;
            Assert.True(st.SkippedSteep >= 6, "steep cells " + st.SkippedSteep);
            Assert.True(layout.Blocks.Count > 0 && layout.Blocks.Count < 36);
            Assert.True(st.Connected);
            // no kept road sample sits on the ramp
            foreach (var e in layout.Roads)
                for (int k = 0; k <= 8; k++)
                {
                    float2 p = math.lerp(e.A.xz, e.D.xz, k / 8f);
                    Assert.True(site.SlopeAt(p) <= 0.086f, $"road on steep ground at {p} gradient {site.SlopeAt(p)}");
                }
        }

        [Fact]
        public void ObstacleFootprintSkipsItsBlockButKeepsTheGridConnected()
        {
            var site = FlatSite(float2.zero, 600f, 8f);
            site.Obstacles.Add(new CitySiteQuad
            {
                A = new float2(120f, 120f), B = new float2(160f, 120f), C = new float2(160f, 160f), D = new float2(120f, 160f),
            });
            var layout = CityLayout.Plan(site, CityScope.Tile(float2.zero));
            AssertLayoutInvariants(layout);
            var st = layout.Stats;
            Assert.Equal(1, st.SkippedObstacle);
            Assert.Equal(35, layout.Blocks.Count);
            Assert.Equal(84, layout.Roads.Count);
            Assert.True(st.Connected);
        }

        [Fact]
        public void ExistingRoadKeepsNewRoadsClear()
        {
            var site = FlatSite(float2.zero, 600f, 8f);
            site.Nets.Add(new CitySiteNet
            {
                Id = 77,
                A = new float3(0f, 0f, 135f), B = new float3(150f, 0f, 135f), C = new float3(300f, 0f, 135f), D = new float3(450f, 0f, 135f),
                Width = 12f, IsRoad = true,
            });
            var layout = CityLayout.Plan(site, CityScope.Tile(float2.zero));
            AssertLayoutInvariants(layout);
            var st = layout.Stats;
            Assert.Equal(3, st.SkippedObstacle);
            Assert.Equal(33, layout.Blocks.Count);
            Assert.True(st.Connected);
            // no kept grid road within its half width + clearance of the existing net; the V5 access road is the
            // deliberate exception: it ends on the existing road to attach to it
            foreach (var e in layout.Roads)
            {
                if (e.GridKind < 0) continue;
                for (int k = 0; k <= 20; k++)
                {
                    float2 p = math.lerp(e.A.xz, e.D.xz, k / 20f);
                    if (p.x >= 0f && p.x <= 450f)
                        Assert.True(math.abs(p.y - 135f) > e.Width * 0.5f + 2.5f - 1.02f, $"road {e.Index} at {p} overlaps the existing road");
                }
            }
            // V5: one access road leaves a perimeter node and attaches to the existing road
            Assert.Equal(1, st.ExternalLinks);
            var access = layout.Roads.Where(e => e.GridKind < 0).ToList();
            Assert.Single(access);
            Assert.Equal(77, access[0].EndAttach);
            Assert.True(access[0].StartNode >= 0);
            Assert.True(st.Connected);
        }

        // ───────────── job / progress / UI model ─────────────

        private static CityJob FakeJob(int chunks = 4, int items = 10, int zoneCells = 0, int water = 0, int power = 0)
        {
            var specs = new List<CityChunkSpec>();
            for (int i = 0; i < chunks; i++)
                specs.Add(new CityChunkSpec
                {
                    Index = i, Id = (i + 1).ToString(), ItemsPlanned = items, ZoneCellsPlanned = zoneCells,
                    WaterItemsPlanned = water, PowerItemsPlanned = power, Center = new float2(i * 900f, 0f),
                });
            return new CityJob(CityScope.Region(new float2(0f, 0f)), specs);
        }

        private static void AssertProgressInvariants(CityProgress p)
        {
            Assert.Equal(p.Total, p.Done + p.Failed + p.Remaining);
            Assert.InRange(p.Percent, 0.0, 1.0);
            foreach (var c in p.Categories)
            {
                Assert.True(c.Built <= c.Planned);
                Assert.Equal(c.Planned - c.Built, c.Skipped);
            }
        }

        [Fact]
        public void ProgressTotalsStayConsistentAndMonotonic()
        {
            var p = new CityProgress(FakeJob(4, 10));
            Assert.Equal(CityJobStage.Idle, p.Stage);
            Assert.Equal(4, p.Total);
            Assert.Equal(40, p.Category("roads").Planned);
            Assert.Equal(4, p.Remaining);

            p.BeginBuild();
            Assert.Equal(CityJobStage.Building, p.Stage);
            Assert.True(p.Active);
            AssertProgressInvariants(p);
            double last = p.Percent;

            p.BeginChunk(0);
            p.UpdateChunkFraction(0.5);
            Assert.Equal(0.5, p.CurrentFraction, 3);
            Assert.Equal("1", p.CurrentId);
            p.ChunkDone(0, 0, 9, 0, 0, 0, 1.25);                    // one net left out by the game
            Assert.Equal(1, p.Done);
            Assert.Equal(3, p.Remaining);
            Assert.Equal(0.25, p.Percent, 6);
            Assert.True(p.Percent >= last); last = p.Percent;
            Assert.Equal(9, p.Category("roads").Built);
            Assert.Equal(31, p.Category("roads").Skipped);
            Assert.Equal(CityChunkPhase.Done, p.Chunks[0].Phase);
            AssertProgressInvariants(p);

            p.BeginChunk(1);
            p.ChunkFailed(1, "Placemaker.Build.Failed", null, 0.4);
            Assert.Equal(1, p.Failed);
            Assert.Equal(2, p.Remaining);
            Assert.Equal(0.5, p.Percent, 6);
            Assert.True(p.Percent >= last); last = p.Percent;
            Assert.Equal(CityChunkPhase.Failed, p.Chunks[1].Phase);
            Assert.Equal("Placemaker.Build.Failed", p.Chunks[1].ErrorKey);
            Assert.Equal(31, p.Category("roads").Skipped);
            AssertProgressInvariants(p);

            p.BeginChunk(2);
            p.ChunkDone(2, 0, 10, 0, 0, 0, 0.9);
            p.BeginChunk(3);
            p.ChunkDone(3, 0, 10, 0, 0, 0, 0.3);
            Assert.Equal(3, p.Done);
            Assert.Equal(1, p.Failed);
            Assert.Equal(0, p.Remaining);
            Assert.Equal(1.0, p.Percent, 6);
            Assert.Equal(29, p.Category("roads").Built);
            Assert.Equal(11, p.Category("roads").Skipped);  // 10 in the failed chunk + 1 left out in chunk 1
            AssertProgressInvariants(p);

            p.Finish();
            Assert.Equal(CityJobStage.Done, p.Stage);
            Assert.True(p.Finished);
        }

        [Fact]
        public void ZoneCellsCountAsTasksWithTheirOwnCategory()
        {
            var job = FakeJob(4, 10, 100);
            Assert.Equal(40, job.TotalRoadItems);
            Assert.Equal(400, job.TotalZoneCells);
            Assert.Equal(440, job.TotalItems);
            var p = new CityProgress(job);
            Assert.Equal(2, p.Categories.Count);
            Assert.Equal(40, p.Category("roads").Planned);
            Assert.Equal(400, p.Category("zones").Planned);

            p.BeginBuild();
            p.BeginChunk(0);
            p.ChunkDone(0, 0, 10, 90, 0, 0, 1.25);
            Assert.Equal(10, p.Category("roads").Built);
            Assert.Equal(90, p.Category("zones").Built);
            Assert.Equal(310, p.Category("zones").Skipped);
            Assert.Equal(100, p.Chunks[0].ZoneCellsPlanned);
            Assert.Equal(90, p.Chunks[0].ZoneCellsBuilt);
            AssertProgressInvariants(p);

            // zone built counts clamp to the chunk's planned cells
            p.BeginChunk(1);
            p.ChunkDone(1, 0, 10, 130, 0, 0, 1.0);
            Assert.Equal(100, p.Chunks[1].ZoneCellsBuilt);
            Assert.Equal(190, p.Category("zones").Built);
            AssertProgressInvariants(p);

            // a failed chunk leaves its zone cells skipped; cancelled chunks do not count as built either
            p.BeginChunk(2);
            p.ChunkFailed(2, "Placemaker.Build.Failed", null, 0.5);
            Assert.Equal(190, p.Category("zones").Built);
            Assert.Equal(210, p.Category("zones").Skipped);
            p.BeginChunk(3);
            p.CancelCurrent();
            Assert.Equal(190, p.Category("zones").Built);
            AssertProgressInvariants(p);
        }

        [Fact]
        public void CancelAndAllFailedAndAbortTransitions()
        {
            // cancel mid-chunk
            var p = new CityProgress(FakeJob(4, 10));
            p.BeginBuild();
            p.BeginChunk(0);
            p.ChunkDone(0, 0, 10, 0, 0, 0, 1.0);
            p.BeginChunk(1);
            p.UpdateChunkFraction(0.6);
            p.CancelCurrent();
            Assert.Equal(CityJobStage.Cancelled, p.Stage);
            Assert.Equal(1, p.Done);
            Assert.Equal(3, p.Remaining);
            Assert.Equal(0.25, p.Percent, 6);
            Assert.Equal(CityChunkPhase.Cancelled, p.Chunks[1].Phase);
            Assert.Equal(CityChunkPhase.Waiting, p.Chunks[2].Phase);
            p.ChunkDone(1, 0, 10, 0, 0, 0, 1.0);                    // late event ignored after cancel
            Assert.Equal(1, p.Done);

            // every chunk failed -> Finish ends Failed with the all-failed message
            var f = new CityProgress(FakeJob(2, 10));
            f.BeginBuild();
            f.BeginChunk(0); f.ChunkFailed(0, "Placemaker.Build.Failed", null, 0.5);
            f.BeginChunk(1); f.ChunkFailed(1, "Placemaker.Build.Failed", null, 0.5);
            Assert.Equal(2, f.Failed);
            f.Finish();
            Assert.Equal(CityJobStage.Failed, f.Stage);
            Assert.Equal("Placemaker.City.Error.AllFailed", f.MessageKey);

            // abort
            var a = new CityProgress(FakeJob(4, 10));
            a.Abort("Placemaker.City.Error.BuildUnavailable");
            Assert.Equal(CityJobStage.Failed, a.Stage);
            Assert.Equal("Placemaker.City.Error.BuildUnavailable", a.MessageKey);
            a.BeginBuild();
            Assert.Equal(CityJobStage.Failed, a.Stage);
        }

        [Fact]
        public void ElapsedCountsOnlyWhileBuildingAndEtaUsesFinishedChunks()
        {
            var p = new CityProgress(FakeJob(4, 10));
            p.Tick(5.0);
            Assert.Equal(0.0, p.ElapsedSeconds);
            p.BeginBuild();
            p.BeginChunk(0);
            p.Tick(4.0);
            Assert.Null(p.EtaSeconds);
            p.ChunkDone(0, 0, 10, 0, 0, 0, 4.0);
            p.Tick(1.0);
            Assert.Equal(5.0, p.ElapsedSeconds, 3);
            Assert.Equal(5.0, p.BuildElapsedSeconds, 3);
            Assert.Equal(15.0, p.EtaSeconds.Value, 3);
            p.BeginChunk(1); p.ChunkDone(1, 0, 10, 0, 0, 0, 1.0);
            p.BeginChunk(2); p.ChunkDone(2, 0, 10, 0, 0, 0, 1.0);
            p.BeginChunk(3); p.ChunkDone(3, 0, 10, 0, 0, 0, 1.0);
            Assert.Equal(0.0, p.EtaSeconds.Value, 3);
            p.Finish();
            Assert.Null(p.EtaSeconds);
            p.Tick(3.0);
            Assert.Equal(5.0, p.ElapsedSeconds, 3);
        }

        // ───────────── UI snapshot (contract.ts CityState, PROTOCOL 25) ─────────────

        [Fact]
        public void UiStateIdlePlanningPlannedAndBuilding()
        {
            // idle: setup page
            var idle = CityUi.State(new CityUiInput { ScopeKind = CityScopeKind.SingleTile }, 28);
            Assert.Equal(28, idle["protocol"].AsNumber());
            Assert.False(idle["view"].AsBool());
            Assert.Equal("idle", idle["stage"].AsString());
            Assert.Equal("tile", idle["scope"]["kind"].AsString());
            Assert.Equal(600, idle["scope"]["sizeM"].AsNumber());
            Assert.False(idle.Has("plan"));
            Assert.False(idle.Has("planning"));
            Assert.False(idle.Has("build"));

            // planning: progress + phase
            var planning = CityUi.State(new CityUiInput
            {
                View = true, Stage = "planning", ScopeKind = CityScopeKind.Region, HasScopeCenter = true, ScopeCenter = new float2(10f, 20f),
                PlanningProgress = 0.42, PlanningSeconds = 3.5, PlanningPhase = "chunks",
            }, 28);
            Assert.Equal("planning", planning["stage"].AsString());
            Assert.True(planning["view"].AsBool());
            Assert.Equal("region", planning["scope"]["kind"].AsString());
            Assert.Equal(1800, planning["scope"]["sizeM"].AsNumber());
            Assert.Equal(10, planning["scope"]["center"].Items[0].AsNumber());
            Assert.Equal(20, planning["scope"]["center"].Items[1].AsNumber());
            Assert.Equal(0.42, planning["planning"]["progress"].AsNumber(), 3);
            Assert.Equal(3.5, planning["planning"]["elapsedSeconds"].AsNumber(), 3);
            Assert.Equal("chunks", planning["planning"]["phase"].AsString());

            // planned: plan summary
            var site = FlatSite(float2.zero, 600f, 8f);
            var layout = CityLayout.Plan(site, CityScope.Tile(float2.zero));
            var plans = CityChunkPlans.Build(layout);
            var planned = CityUi.State(new CityUiInput
            {
                View = true, Stage = "planned", ScopeKind = CityScopeKind.SingleTile, HasScopeCenter = true, ScopeCenter = float2.zero,
                Plan = layout.Stats, PlanChunks = plans.Count, PlanItems = plans.Sum(p => p.Items), PlanMs = 123.4,
            }, 28);
            Assert.Equal("planned", planned["stage"].AsString());
            var plan = planned["plan"];
            Assert.Equal("tile", plan["scopeKind"].AsString());
            Assert.Equal(7.56, plan["roadKm"].AsNumber(), 2);
            Assert.Equal(0.0, plan["highwayKm"].AsNumber(), 3);
            Assert.Equal(3.24, plan["collectorKm"].AsNumber(), 2);
            Assert.Equal(4.32, plan["localKm"].AsNumber(), 2);
            Assert.Equal(36, plan["blocks"].AsNumber());
            Assert.Equal(1, plan["chunks"].AsNumber());
            Assert.Equal(84, plan["items"].AsNumber());
            Assert.Equal(layout.Stats.ReservedBlocks, plan["reservedBlocks"].AsNumber());
            Assert.True(plan["zoningCells"].AsNumber() > 1000, "planned zone cells " + plan["zoningCells"].AsNumber());
            Assert.Equal(layout.Stats.ZoningQuads, plan["zoningQuads"].AsNumber());
            var mix = plan["zoneMix"];
            Assert.True(mix.Items.Count >= 2, "zone mix entries");
            int mixSum = mix.Items.Sum(z => (int)z["cells"].AsNumber());
            Assert.True(mixSum > 0 && mixSum <= plan["zoningCells"].AsNumber());
            int planServices = (int)(plan["servicesFire"].AsNumber() + plan["servicesPolice"].AsNumber() + plan["servicesHealth"].AsNumber()
                + plan["servicesEducation"].AsNumber() + plan["servicesGarbage"].AsNumber() + plan["servicesDeathcare"].AsNumber() + plan["servicesPark"].AsNumber());
            Assert.Equal(
                System.Math.Round(CityUi.EstimateBuildSeconds(1, 84, (int)plan["zoningCells"].AsNumber(),
                    (int)(plan["utilityWater"].AsNumber() + plan["utilitySewage"].AsNumber()), (int)plan["utilityPower"].AsNumber(),
                    planServices, (int)plan["amenities"].AsNumber()), 1),
                plan["estimateSeconds"].AsNumber(), 3);
            Assert.True(planServices > 0, "planned services " + planServices);
            Assert.Equal(layout.Stats.ServiceUnmet, plan["serviceUnmet"].AsNumber());
            Assert.True(plan["amenities"].AsNumber() > 0, "planned amenity blocks");
            Assert.Equal(45, plan["junctions"].AsNumber());
            Assert.True(plan["connected"].AsBool());
            Assert.Equal(0, plan["skippedWater"].AsNumber());
            Assert.Equal(360000, plan["areaM2"].AsNumber());
            Assert.Equal(123, plan["ms"].AsNumber());

            // building: chunk units + road items + current chunk
            var job = CityJob.FromLayout(layout, plans);
            var progress = new CityProgress(job);
            progress.BeginBuild();
            progress.BeginChunk(0);
            progress.Tick(2.0);
            progress.UpdateChunkFraction(0.35);
            var building = CityUi.State(new CityUiInput
            {
                View = true, Stage = "building", ScopeKind = CityScopeKind.SingleTile,
                Plan = layout.Stats, PlanChunks = plans.Count, PlanItems = plans.Sum(p => p.Items), Progress = progress,
                UnlockAll = true, UnlimitedMoney = true, UnlockMapTiles = true,
            }, 28);
            var build = building["build"];
            Assert.Equal("building", building["stage"].AsString());
            Assert.Equal(1, build["total"].AsNumber());
            Assert.Equal(0, build["done"].AsNumber());
            Assert.Equal(0, build["failed"].AsNumber());
            Assert.Equal(1, build["remaining"].AsNumber());
            Assert.Equal(0.0, build["percent"].AsNumber());
            Assert.Equal(2.0, build["elapsedSeconds"].AsNumber(), 3);
            Assert.Equal("1", build["current"]["id"].AsString());
            Assert.Equal(0.35, build["current"]["progress"].AsNumber(), 3);
            Assert.Equal(84, build["categories"].Items[0]["planned"].AsNumber());
            Assert.Equal("roads", build["categories"].Items[0]["id"].AsString());
            Assert.Equal(5, build["categories"].Items.Count());   // dry tile: roads, zones, power, services, amenities (no shoreline / groundwater)
            Assert.Equal("zones", build["categories"].Items[1]["id"].AsString());
            Assert.Equal(layout.Stats.ZoningCells, build["categories"].Items[1]["planned"].AsNumber());
            Assert.Equal(0, build["categories"].Items[1]["built"].AsNumber());
            Assert.Equal(0, plan["utilityWater"].AsNumber());
            Assert.Equal(1, plan["utilityPower"].AsNumber());
            Assert.Equal(2, plan["utilityUnmet"].AsNumber());
            Assert.Equal("power", build["categories"].Items[2]["id"].AsString());
            Assert.Equal(plan["utilityPower"].AsNumber(), build["categories"].Items[2]["planned"].AsNumber());
            Assert.Equal(0, build["chunks"].Items[0]["index"].AsNumber());
            Assert.Equal("1", build["chunks"].Items[0]["id"].AsString());
            Assert.Equal("building", build["chunks"].Items[0]["phase"].AsString());
            Assert.Equal(plans[0].ZoneCells, build["chunks"].Items[0]["zoneCellsPlanned"].AsNumber());
            Assert.Equal(0, build["chunks"].Items[0]["zoneCellsBuilt"].AsNumber());
            Assert.Equal(plans[0].WaterItems, build["chunks"].Items[0]["waterItemsPlanned"].AsNumber());
            Assert.Equal(plans[0].PowerItems, build["chunks"].Items[0]["powerItemsPlanned"].AsNumber());
            Assert.True(building["sandbox"]["unlockAll"].AsBool());
            Assert.True(building["sandbox"]["unlimitedMoney"].AsBool());
            Assert.True(building["sandbox"]["unlockMapTiles"].AsBool());

            // failed chunk + summary message
            progress.ChunkFailed(0, "Placemaker.Issue.PlanFailed", new object[] { "Roads" }, 1.5);
            progress.Finish();
            var failed = CityUi.State(new CityUiInput
            {
                View = true, Stage = "failed", ScopeKind = CityScopeKind.SingleTile,
                Plan = layout.Stats, PlanChunks = plans.Count, PlanItems = 84, Progress = progress,
            }, 28);
            Assert.Equal("failed", failed["stage"].AsString());
            Assert.Equal("failed", failed["build"]["chunks"].Items[0]["phase"].AsString());
            Assert.Equal("Placemaker.Issue.PlanFailed", failed["build"]["chunks"].Items[0]["error"]["key"].AsString());
            Assert.Equal("Placemaker.City.Error.AllFailed", failed["message"]["key"].AsString());
            Assert.Equal(1, failed["build"]["failed"].AsNumber());
            Assert.False(failed.Has("planning"));
            Assert.False(failed["build"].Has("etaSeconds"));
        }

        [Fact]
        public void PlanOptionsChangeSettingsAndUiContract()
        {
            // rules: density, style, theme resolution, seed, services / parks
            var s = CityLayoutSettings.For(CityScopeKind.SingleTile);
            var dense = new CityPlanOptions { Density = CityDensity.Dense, Seed = 42 };
            Assert.Equal(CityStyle.Balanced, CityOptionRules.Apply(s, dense, "North American"));
            Assert.Equal(42u, s.Seed);
            Assert.Equal(0.68f, s.CoreThreshold, 3);
            Assert.Equal(0.36f, s.InnerThreshold, 3);
            var sAuto = CityLayoutSettings.For(CityScopeKind.WholeMap);
            Assert.Equal(CityStyle.Compact, CityOptionRules.Apply(sAuto, new CityPlanOptions { Style = CityStyle.Auto }, "European"));
            Assert.Equal(4, sAuto.TownMainRadius);
            Assert.Equal(3, sAuto.TownSatelliteRadius);
            var sGarden = CityLayoutSettings.For(CityScopeKind.SingleTile);
            Assert.Equal(CityStyle.Garden, CityOptionRules.Apply(sGarden, new CityPlanOptions { Style = CityStyle.Garden }, "European"));
            Assert.Equal(3, sGarden.ReserveMod);
            Assert.Equal(2, sGarden.AmenitiesPerChunk);
            Assert.Equal(1234u, CityPlanOptions.ParseSeed(" 1234 "));
            Assert.True(CityPlanOptions.ParseSeed("green city") > 0);

            // seed changes the deterministic layout, same seed repeats it
            var siteA = FlatSite(float2.zero, 600f, 8f);
            var s0 = CityLayoutSettings.For(CityScopeKind.SingleTile);
            var l0 = CityLayout.Plan(siteA, CityScope.Tile(float2.zero), s0);
            var s7 = CityLayoutSettings.For(CityScopeKind.SingleTile);
            s7.Seed = 7;
            var l7 = CityLayout.Plan(FlatSite(float2.zero, 600f, 8f), CityScope.Tile(float2.zero), s7);
            var l7b = CityLayout.Plan(FlatSite(float2.zero, 600f, 8f), CityScope.Tile(float2.zero), s7);
            Assert.NotEqual(string.Join("", l0.LandUse.BlockClass), string.Join("", l7.LandUse.BlockClass));
            Assert.Equal(string.Join("", l7.LandUse.BlockClass), string.Join("", l7b.LandUse.BlockClass));

            // services / parks off: only roads, zoning and utilities remain
            var sOff = CityLayoutSettings.For(CityScopeKind.SingleTile);
            CityOptionRules.Apply(sOff, new CityPlanOptions { Services = false, Parks = false });
            var lOff = CityLayout.Plan(FlatSite(float2.zero, 600f, 8f), CityScope.Tile(float2.zero), sOff);
            Assert.Equal(0, lOff.Services.Buildings.Count);
            Assert.Equal(0, lOff.Services.Amenities.Count);
            Assert.Equal(0, lOff.Stats.ServiceFire + lOff.Stats.ServicePark + lOff.Stats.ServiceUnmet);
            Assert.Equal(0, lOff.Stats.AmenityBlocks);
            Assert.Contains("off", lOff.Stats.ServiceNote);
            Assert.True(lOff.Stats.UtilityPower + lOff.Stats.UtilityWater + lOff.Stats.UtilitySewage > 0);

            // UI: selected options and the options snapshot the reviewed plan was made with
            var job = CityJob.FromLayout(l0, CityChunkPlans.Build(l0));
            var prog = new CityProgress(job);
            prog.BeginBuild();
            prog.BeginChunk(0);
            var ui = CityUi.State(new CityUiInput
            {
                View = true, Stage = "building", ScopeKind = CityScopeKind.SingleTile,
                Plan = l0.Stats, PlanChunks = 1, PlanItems = 84, Progress = prog, CurrentTask = "buildings",
                Options = new CityPlanOptions { Density = CityDensity.Dense, Style = CityStyle.Garden, Seed = 9, Services = false, Parks = true },
                PlanOptions = new CityPlanOptions { Density = CityDensity.Sparse, Style = CityStyle.Auto, Seed = 3, Services = true, Parks = false },
                PlanTheme = "European",
            }, 30);
            Assert.Equal(30, ui["protocol"].AsNumber());
            Assert.Equal("dense", ui["options"]["density"].AsString());
            Assert.Equal("garden", ui["options"]["style"].AsString());
            Assert.Equal(9, ui["options"]["seed"].AsNumber());
            Assert.False(ui["options"]["services"].AsBool());
            Assert.True(ui["options"]["parks"].AsBool());
            Assert.Equal("sparse", ui["plan"]["density"].AsString());
            Assert.Equal("auto", ui["plan"]["style"].AsString());
            Assert.Equal(3, ui["plan"]["seed"].AsNumber());
            Assert.Equal("European", ui["plan"]["theme"].AsString());
            Assert.False(ui["plan"]["parks"].AsBool());
            Assert.Equal("buildings", ui["build"]["current"]["task"].AsString());
        }

        [Fact]
        public void WholeMapOutfallRoadsReachShorelineAndSiteShoreFacilities()
        {
            CitySite MakeSite()
            {
                var s = FlatSite(float2.zero, CityScope.MapSizeMeters, 112f);
                for (int j = 0; j < s.NZ; j++)
                    for (int i = 0; i < s.NX; i++)
                    {
                        float x = -7168f + i * s.Cell;
                        if (x > 6000f) s.SetWater(i, j, 5f);
                    }
                return s;
            }
            var layout = CityLayout.Plan(MakeSite(), CityScope.WholeMap());
            var st = layout.Stats;
            Assert.True(st.Towns >= 2, "towns " + st.Towns);
            Assert.True(st.UtilityOutfalls >= 1, "outfall roads " + st.UtilityOutfalls);
            Assert.Contains(layout.Roads, e => e.GridKind < 0 && e.Class == CityRoadClass.Local);
            Assert.True(st.UtilitySewage >= 1, "sewage outlets " + st.UtilitySewage);
            Assert.True(st.UtilityWater >= 1, "water pumps " + st.UtilityWater);
            Assert.Contains(layout.Utilities.Buildings, b => b.Kind == CityUtilityKind.Sewage && b.Shoreline && b.Block == -1);
            Assert.Contains(layout.Utilities.Buildings, b => b.Kind == CityUtilityKind.Water && b.Shoreline);
            // deterministic
            var again = CityLayout.Plan(MakeSite(), CityScope.WholeMap());
            Assert.Equal(st.UtilityOutfalls, again.Stats.UtilityOutfalls);
            Assert.Equal(layout.Utilities.Buildings.Count, again.Utilities.Buildings.Count);
        }

        [Fact]
        public void WholeMapGateAccessRoadConnectsGateWhenPairedHighwayRouteIsBlocked()
        {
            var site = FlatSite(float2.zero, CityScope.MapSizeMeters, 112f);
            for (int j = 0; j < site.NZ; j++)
                for (int i = 0; i < site.NX; i++)
                {
                    float x = -7168f + i * site.Cell;
                    if (Math.Abs(x) < 140f) site.SetWater(i, j, 5f);   // north-south channel splits the map
                }
            site.Gates.Add(new CityGate { Name = "R1", Point = new float2(4600f, 0f), AttachId = 101 });
            site.Gates.Add(new CityGate { Name = "R2", Point = new float2(-4600f, 0f), AttachId = 102 });
            var layout = CityLayout.Plan(site, CityScope.WholeMap());
            var st = layout.Stats;
            Assert.True(st.GatesAttached >= 1, "gates attached " + st.GatesAttached + " / " + st.Gates + " note: " + layout.HighwayNote);
            // the paired highway route is blocked by the channel; the gate gets a normal local access road instead
            Assert.Contains(layout.Roads, e => e.GridKind < 0 && e.Class == CityRoadClass.Local);
            Assert.True(st.Connected);
            Assert.True(st.Blocks > 0);
        }

        // ───────────── V8: edge margin, outside rail / power links, validation baseline ─────────────

        [Fact]
        public void EdgeMarginKeepsNormalGridAndBlocksInsideAndCountsSkippedCells()
        {
            var site = FlatSite(float2.zero, 600f, 8f);
            var layout = CityLayout.Plan(site, CityScope.Tile(float2.zero));
            var st = layout.Stats;
            Assert.Equal(30f, st.EdgeMarginM, 2);
            Assert.True(st.SkippedMargin > 0);
            Assert.Equal(st.SkippedMargin, st.SkippedCells);
            Assert.True(layout.BuildMax.x - layout.BuildMin.x < 600f - 2f * 30f + 1f);
            foreach (var e in layout.Roads.Where(r => r.GridKind >= 0))
            {
                Assert.True(math.all(e.A.xz >= layout.BuildMin - 0.1f) && math.all(e.A.xz <= layout.BuildMax + 0.1f), "grid road A inside margin");
                Assert.True(math.all(e.D.xz >= layout.BuildMin - 0.1f) && math.all(e.D.xz <= layout.BuildMax + 0.1f), "grid road D inside margin");
            }
            foreach (var b in layout.Blocks)
                foreach (var p in b.Ring)
                    Assert.True(math.all(p >= layout.BuildMin - 0.1f) && math.all(p <= layout.BuildMax + 0.1f), "block inside margin");
            Assert.Equal(0, st.ValidationOverlaps);
            Assert.Equal(0, st.ValidationInvalidShapes);
        }

        [Fact]
        public void EdgeMarginOptionOverridesScopeDefault()
        {
            var settings = CityLayoutSettings.For(CityScopeKind.SingleTile);
            Assert.Equal(30f, settings.EdgeMarginM);
            var resolved = CityOptionRules.Apply(settings, new CityPlanOptions { EdgeMarginM = 120 }, "");
            Assert.Equal(CityStyle.Balanced, resolved);
            Assert.Equal(120f, settings.EdgeMarginM);
            var site = FlatSite(float2.zero, 600f, 8f);
            var layout = CityLayout.Plan(site, CityScope.Tile(float2.zero), settings);
            Assert.Equal(120f, layout.Stats.EdgeMarginM, 2);
            Assert.Equal(360f, layout.BuildMax.x - layout.BuildMin.x, 2);
            Assert.True(layout.Stats.SkippedMargin > 16);
            Assert.True(layout.Stats.Blocks > 0);
            Assert.Equal(0, layout.Stats.ValidationOverlaps);
            Assert.Equal(0, layout.Stats.ValidationInvalidShapes);
        }

        [Fact]
        public void WholeMapExternalRailAndPowerLinksArePlannedInsideTheMargin()
        {
            var site = FlatSite(float2.zero, CityScope.MapSizeMeters, 112f);
            site.RailLink = new CityOutsideNet
            {
                Kind = "rail", Present = true, Name = "Train",
                Point = new float2(7160f, -900f), InlandPoint = new float2(7000f, -900f), AttachId = 501,
            };
            site.PowerLink = new CityOutsideNet
            {
                Kind = "power", Present = true, Name = "Power",
                Point = new float2(-7160f, -1600f), InlandPoint = new float2(-7000f, -1600f), AttachId = 502,
            };
            var layout = CityLayout.Plan(site, CityScope.WholeMap());
            AssertLayoutInvariants(layout);
            var st = layout.Stats;
            Assert.True(st.RailPresent && st.RailLinked, "rail link: " + layout.External.Rail.Note);
            Assert.True(st.PowerPresent && st.PowerLinked, "power link: " + layout.External.Power.Note);
            Assert.Equal(2, st.ExternalBuildings);
            Assert.True(st.ExternalNets >= 2, "external net pieces " + st.ExternalNets);
            Assert.Equal(2, layout.External.Buildings.Count);
            Assert.Contains(layout.External.Buildings, b => b.Kind == CityExternalBuildingKind.TrainStation && b.Prefab == "TrainStation02");
            Assert.Contains(layout.External.Buildings, b => b.Kind == CityExternalBuildingKind.Transformer && b.Prefab == "TransformerStation02");
            foreach (var b in layout.External.Buildings)
            {
                Assert.True(math.all(b.Min >= layout.BuildMin - 0.1f) && math.all(b.Max <= layout.BuildMax + 0.1f), "external building inside margin");
                if (b.Kind == CityExternalBuildingKind.TrainStation)
                {
                    Assert.True(math.all(b.TrackA >= layout.BuildMin - 0.1f) && math.all(b.TrackA <= layout.BuildMax + 0.1f), "station track A inside margin");
                    Assert.True(math.all(b.TrackB >= layout.BuildMin - 0.1f) && math.all(b.TrackB <= layout.BuildMax + 0.1f), "station track B inside margin");
                }
                else Assert.True(math.all(b.MarkerPoint >= layout.BuildMin - 0.1f) && math.all(b.MarkerPoint <= layout.BuildMax + 0.1f), "HV marker inside margin");
            }
            Assert.Contains(layout.External.Nets, n => n.Kind == CityExternalKind.Rail && n.Asset == "Double Train Track" && n.Category == "net.rail" && n.StartAttach == 501);
            Assert.Contains(layout.External.Nets, n => n.Kind == CityExternalKind.Power && n.Asset == "High-voltage Line" && n.Category == "net.power" && n.StartAttach == 502);
            Assert.All(layout.External.Nets, n => Assert.True(n.EndAttach == -1 || n.EndAttach == CityExternalNet.AttachToBuilding));
            Assert.Contains(layout.External.Nets, n => n.EndAttach == CityExternalNet.AttachToBuilding);
            Assert.Equal(0, st.ValidationOverlaps);
            Assert.Equal(0, st.ValidationInvalidShapes);

            var plans = CityChunkPlans.Build(layout);
            Assert.Equal(st.Chunks + 1, plans.Count);
            var ep = plans[plans.Count - 1];
            Assert.True(ep.IsExternal);
            Assert.Equal(2, ep.ExternalBuildings.Length);
            Assert.Equal(st.ExternalNets, ep.ExternalNets.Length);
            Assert.Equal(2 + st.ExternalNets, ep.ExternalItems);
            Assert.Equal(layout.External.Nets.Count, ep.Plan.Layers[0].Nets.Count);
            Assert.All(ep.Plan.Layers[0].Nets, n => Assert.Contains(n.Category, new[] { "net.rail", "net.power" }));
            var job = CityJob.FromLayout(layout, plans);
            Assert.Equal(st.Chunks + 1, job.Total);
            Assert.Equal(ep.ExternalItems, job.TotalExternalItems);
            Assert.Equal(ep.ExternalItems, job.Chunks.Last().ExternalItemsPlanned);
            var prog = new CityProgress(job);
            Assert.Equal(ep.ExternalItems, prog.Category(CityJob.ExternalCategoryId).Planned);
            int last = plans.Count - 1;
            prog.BeginBuild();
            prog.BeginChunk(last);
            prog.ChunkDone(last, 0, 0, 0, 0, 0, 0, 0, ep.ExternalItems, 1.0);
            Assert.Equal(ep.ExternalItems, prog.Category(CityJob.ExternalCategoryId).Built);
            Assert.Equal(CityChunkPhase.Done, prog.Chunks[last].Phase);

            // the deterministic planner repeats the same link layout
            var again = CityLayout.Plan(site, CityScope.WholeMap());
            Assert.Equal(st.ExternalBuildings, again.Stats.ExternalBuildings);
            Assert.Equal(st.ExternalNets, again.Stats.ExternalNets);
            Assert.Equal(st.RailLinked, again.Stats.RailLinked);
            Assert.Equal(st.PowerLinked, again.Stats.PowerLinked);
            Assert.Equal(st.ValidationOverlaps, again.Stats.ValidationOverlaps);
            Assert.Equal(st.ValidationInvalidShapes, again.Stats.ValidationInvalidShapes);
        }

        [Fact]
        public void ExternalLinksAreSkippedHonestlyWhenNoSiteFits()
        {
            var site = FlatSite(float2.zero, 600f, 8f);
            // external connections are only captured on whole-map scopes; a whole-map test with water covering
            // the outer ring cannot place a station or transformer and must skip them truthfully.
            Water(site, _ => true);
            site.RailLink = new CityOutsideNet { Kind = "rail", Present = true, Point = new float2(7160f, -900f), InlandPoint = new float2(7000f, -900f), AttachId = 501 };
            var layout = CityLayout.Plan(site, CityScope.WholeMap());
            // No crash, truthful counters, and validation still reports clean shapes/overlaps.
            Assert.True(layout.Stats.RailPresent);
            Assert.False(layout.Stats.RailLinked);
            Assert.Empty(layout.External.Buildings);
            Assert.Equal(0, layout.Stats.ValidationOverlaps);
            Assert.Equal(0, layout.Stats.ValidationInvalidShapes);
        }

        [Fact]
        public void CityPlanValidatorReportsOverlapAndInvalidShape()
        {
            var site = FlatSite(float2.zero, 600f, 8f);
            var layout = new CityLayout
            {
                Site = site,
                Scope = CityScope.Tile(float2.zero),
                Stats = new CityLayoutStats(),
                Settings = CityLayoutSettings.For(CityScopeKind.SingleTile),
                BuildMin = new float2(-200f, -200f),
                BuildMax = new float2(200f, 200f),
                Utilities = new CityUtilities(),
                Services = new CityServices(),
                External = new CityExternals(),
            };
            layout.Utilities.Buildings.Add(new CityUtilityBuilding
            {
                Kind = CityUtilityKind.Power, Prefab = "PowerA",
                Min = new float2(-80f, -80f), Max = new float2(-10f, -10f),
            });
            layout.Services.Buildings.Add(new CityServiceBuilding
            {
                Kind = CityServiceKind.Fire, Prefab = "FireB",
                Min = new float2(-60f, -60f), Max = new float2(20f, 20f),
            });
            layout.External.Buildings.Add(new CityExternalBuilding
            {
                Kind = CityExternalBuildingKind.Transformer, Prefab = "TooFar",
                Min = new float2(210f, 0f), Max = new float2(230f, 16f),
                Position = new float3(220f, 0f, 8f),
                MarkerPoint = new float2(240f, 8f),
            });
            CityPlanValidator.Run(layout, layout.Stats);
            Assert.True(layout.Stats.ValidationOverlaps >= 1, "overlaps " + layout.Stats.ValidationOverlaps);
            Assert.True(layout.Stats.ValidationInvalidShapes >= 1, "invalid " + layout.Stats.ValidationInvalidShapes);
            Assert.False(string.IsNullOrEmpty(layout.Stats.ValidationNote));
        }
    }
}
