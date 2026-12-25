using System.Collections.Generic;
using System.Linq;
using Placemaker.Core;
using Placemaker.Core.Build;
using Placemaker.Core.City;
using Placemaker.Core.Layers.Common;
using Unity.Mathematics;
using Xunit;

namespace Placemaker.Tests
{
    public class UtilitiesTests
    {
        private static CitySite FlatSite(float2 center, float size, float cell = 8f, float groundwater = 0f)
        {
            float h = size * 0.5f;
            var site = CitySite.Create(center - new float2(h), center + new float2(h), cell);
            if (groundwater > 0f)
                for (int j = 0; j < site.NZ; j++)
                    for (int i = 0; i < site.NX; i++)
                        site.SetGround(i, j, groundwater);
            return site;
        }

        /// <summary>Flat tile with a lake over the easternmost grid cell (water from x = 200 to the edge).</summary>
        private static CitySite LakeSite(float groundwater = 0f)
        {
            var site = FlatSite(float2.zero, 600f, 8f, groundwater);
            for (int j = 0; j < site.NZ; j++)
            {
                float z = -300f + j * 8f;
                for (int i = 0; i < site.NX; i++)
                {
                    float x = -300f + i * 8f;
                    if (x >= 200f) site.SetWater(i, j, 1.2f);
                }
            }
            return site;
        }

        private static CityLayout Tile(CitySite site) => CityLayout.Plan(site, CityScope.Tile(float2.zero));

        private static bool Overlap(CityUtilityBuilding a, CityUtilityBuilding b) =>
            a.Min.x < b.Max.x - 1e-3f && a.Max.x > b.Min.x + 1e-3f && a.Min.y < b.Max.y - 1e-3f && a.Max.y > b.Min.y + 1e-3f;

        private static void AssertNoOverlaps(IList<CityUtilityBuilding> list)
        {
            for (int i = 0; i < list.Count; i++)
                for (int k = i + 1; k < list.Count; k++)
                    Assert.False(Overlap(list[i], list[k]), $"utilities {i} and {k} overlap");
        }

        /// <summary>The front edge (0.5-7 m from the road) is dry, the back edge in water: the game's shoreline rule.</summary>
        private static void AssertShoreline(CitySite site, CityUtilityBuilding ub)
        {
            Assert.True(ub.Shoreline);
            Assert.Equal(-1, ub.Block);
            float W = (ub.Side == 0 || ub.Side == 1) ? ub.Max.x - ub.Min.x : ub.Max.y - ub.Min.y;
            float D = (ub.Side == 0 || ub.Side == 1) ? ub.Max.y - ub.Min.y : ub.Max.x - ub.Min.x;
            int lotX = ub.Kind == CityUtilityKind.Water ? 4 : 2;
            int lotY = ub.Kind == CityUtilityKind.Water ? 6 : 2;
            Assert.Equal(lotX * 4f, W, 3);
            Assert.Equal(lotY * 4f, D, 3);
            bool alongX = ub.Side == 2 || ub.Side == 3;   // vertical road: width runs along z
            float frontLine = alongX ? (ub.Side == 3 ? ub.Min.x : ub.Max.x) : (ub.Side == 0 ? ub.Min.y : ub.Max.y);
            float backLine = alongX ? (ub.Side == 3 ? ub.Max.x : ub.Min.x) : (ub.Side == 0 ? ub.Max.y : ub.Min.y);
            float w0 = alongX ? ub.Min.y : ub.Min.x, w1 = alongX ? ub.Max.y : ub.Max.x;
            for (int s = 0; s < 9; s++)
            {
                float t = math.lerp(w0 + 0.1f, w1 - 0.1f, s / 8f);
                float2 pf = alongX ? new float2(frontLine, t) : new float2(t, frontLine);
                float2 pb = alongX ? new float2(backLine, t) : new float2(t, backLine);
                Assert.True(site.WaterAt(pf) < 0.2f, $"front edge wet at {pf}");
                Assert.True(site.WaterAt(pb) >= 0.25f, $"back edge dry at {pb}");
            }
        }

        [Fact]
        public void DryTileSitesPowerAndReportsMissingShorelineUtilities()
        {
            var layout = Tile(FlatSite(float2.zero, 600f));
            var st = layout.Stats;
            Assert.Equal(1, st.UtilityPower);
            Assert.Equal(0, st.UtilityWater);
            Assert.Equal(0, st.UtilitySewage);
            Assert.Equal(2, st.UtilityUnmet);
            Assert.Equal(200_000, st.UtilityPowerCapacity);
            Assert.Equal(0, st.UtilityWaterCapacity);
            Assert.True(st.UtilityWaterDemand > 0 && st.UtilityPowerDemand > 0);
            Assert.Equal(CityLandClass.Reserved, layout.LandUse.BlockClass[layout.Utilities.Buildings[0].Block]);
            AssertNoOverlaps(layout.Utilities.Buildings);
        }

        [Fact]
        public void GroundwaterPumpFillsWaterWithoutAShore()
        {
            var layout = Tile(FlatSite(float2.zero, 600f, 8f, 6000f));
            var st = layout.Stats;
            Assert.Equal(1, st.UtilityWater);
            Assert.Equal(75_000, st.UtilityWaterCapacity);
            Assert.Equal(0, st.UtilitySewage);
            Assert.Equal(1, st.UtilityPower);
            Assert.Equal(1, st.UtilityUnmet);   // only the sewage outlet needs a shoreline
            var pump = layout.Utilities.Buildings.Single(b => b.Kind == CityUtilityKind.Water);
            Assert.False(pump.Shoreline);
            Assert.True(pump.Block >= 0);
            Assert.Equal(6000f, pump.Groundwater, 1);
            Assert.Equal(75_000, pump.Yield);
            Assert.Equal(CityLandClass.Reserved, layout.LandUse.BlockClass[pump.Block]);

            // weak groundwater: half output; the planner adds pumps until demand is covered
            var weak = CityLayout.Plan(FlatSite(new float2(1000f, 2000f), 1800f, 16f, 2000f), CityScope.Region(new float2(1000f, 2000f)));
            Assert.True(weak.Stats.UtilityWater >= 2, "pumps " + weak.Stats.UtilityWater);
            Assert.True(weak.Stats.UtilityWaterCapacity >= weak.Stats.UtilityWaterDemand, $"{weak.Stats.UtilityWaterCapacity} < {weak.Stats.UtilityWaterDemand}");
            Assert.All(weak.Utilities.Buildings.Where(b => b.Kind == CityUtilityKind.Water), b => Assert.Equal(37_500, b.Yield));
            AssertNoOverlaps(weak.Utilities.Buildings);
        }

        [Fact]
        public void LakeTileSitesPumpAndSewageOutletOnTheShoreline()
        {
            var site = LakeSite();
            var layout = Tile(site);
            var st = layout.Stats;
            Assert.Equal(1, st.UtilityWater);
            Assert.Equal(1, st.UtilitySewage);
            Assert.Equal(1, st.UtilityPower);
            Assert.Equal(0, st.UtilityUnmet);
            var pump = layout.Utilities.Buildings.Single(b => b.Kind == CityUtilityKind.Water);
            var outlet = layout.Utilities.Buildings.Single(b => b.Kind == CityUtilityKind.Sewage);
            Assert.Equal("WaterPumpingStation01", pump.Prefab);
            Assert.Equal("SewageOutlet01", outlet.Prefab);
            AssertShoreline(site, pump);
            AssertShoreline(site, outlet);
            AssertNoOverlaps(layout.Utilities.Buildings);

            // the pump's lot backs into water 1.2 m deep: 30% of 100k; capacity covers the tile's estimated demand
            Assert.Equal(30_000, pump.Yield);
            Assert.Equal(30_000, st.UtilityWaterCapacity);
            Assert.Equal(100_000, st.UtilitySewageCapacity);
            Assert.True(st.UtilityWaterCapacity >= st.UtilityWaterDemand, $"{st.UtilityWaterCapacity} < {st.UtilityWaterDemand}");
            Assert.True(st.UtilitySewageCapacity >= st.UtilityWaterDemand);
            Assert.Equal(200_000, st.UtilityPowerCapacity);

            // the shoreline lots sit on the water side of the east grid road line x = 180 (tile column 5 is skipped water)
            Assert.All(layout.Utilities.Buildings.Where(b => b.Shoreline), b =>
            {
                Assert.Equal(3, b.Side);
                Assert.True(b.Min.x >= 180f + 8f + 0.5f - 1e-3f, "front must start at the road edge");
                Assert.True(b.Max.x <= 270f + 1e-3f, "lot inside the inner rectangle");
                Assert.Equal(-math.PI * 0.5f, b.Yaw, 3);
            });

            // deterministic
            var again = Tile(LakeSite());
            Assert.Equal(
                layout.Utilities.Buildings.Select(b => $"{b.Kind}:{b.Prefab}:{b.Yield}:{b.Position.x:F2},{b.Position.z:F2}:{b.Yaw:F2}:{b.Side}:{b.Shoreline}"),
                again.Utilities.Buildings.Select(b => $"{b.Kind}:{b.Prefab}:{b.Yield}:{b.Position.x:F2},{b.Position.z:F2}:{b.Yaw:F2}:{b.Side}:{b.Shoreline}"));
        }

        [Fact]
        public void DeepLakePumpIsStrongerAndNeedsFewerPumps()
        {
            var shallow = LakeSite();
            var deep = LakeSite();
            for (int j = 0; j < deep.NZ; j++)
                for (int i = 0; i < deep.NX; i++)
                    if (-300f + i * 8f >= 210f) deep.SetWater(i, j, 4.0f);
            var a = Tile(shallow).Utilities.Buildings.Single(b => b.Kind == CityUtilityKind.Water);
            var b = Tile(deep).Utilities.Buildings.Single(b => b.Kind == CityUtilityKind.Water);
            Assert.True(b.Yield > a.Yield, $"deep {b.Yield} vs shallow {a.Yield}");
            Assert.True(b.Yield >= 50_000, "deep yield " + b.Yield);
        }

        [Fact]
        public void SurfacePumpYieldFollowsTheWaterIntakes()
        {
            // water deepens eastward from 0.3 m at x = 228 to 4 m at x = 265
            CitySite Graded()
            {
                var site = FlatSite(float2.zero, 600f, 8f);
                for (int j = 0; j < site.NZ; j++)
                {
                    for (int i = 0; i < site.NX; i++)
                    {
                        float x = -300f + i * 8f;
                        if (x >= 196f) site.SetWater(i, j, math.clamp(0.3f + (x - 196f) * 0.1f, 0f, 4f));
                    }
                }
                return site;
            }

            // the lot's back edge is in shallow water; the intake sub-objects 50 m out into the lake sample 4 m+
            var settings = CityLayoutSettings.For(CityScopeKind.SingleTile);
            settings.UtilityWaterSurface.WaterSourceOffsets = new[] { new float2(0f, -50f) };
            var layout = CityLayout.Plan(Graded(), CityScope.Tile(float2.zero), settings);
            var pump = layout.Utilities.Buildings.Single(b => b.Kind == CityUtilityKind.Water);
            Assert.True(pump.Shoreline);
            Assert.Equal(100_000, pump.Yield);
            Assert.Equal(100_000, layout.Stats.UtilityWaterCapacity);
            AssertNoOverlaps(layout.Utilities.Buildings);

            // without intake data the yield falls back to the water depth at the lot's back edge
            var plain = Tile(Graded());
            var backEdgePump = plain.Utilities.Buildings.Single(b => b.Kind == CityUtilityKind.Water);
            Assert.InRange(backEdgePump.Yield, 1, 50_000);
            Assert.True(pump.Yield > backEdgePump.Yield);
        }

        /// <summary>A 5-column grid with two road components separated by an empty column: each has a reserved block
        /// (0 and 2) and a zoned block (1: 100 residential-low cells, 3: 200 industrial cells); the facing roads differ.</summary>
        private static CityLayout TwoRegionLayout(bool wet)
        {
            var site = FlatSite(new float2(750f, 150f), 1700f, 8f, wet ? 6000f : 0f);
            var layout = new CityLayout
            {
                Site = site,
                Settings = new CityLayoutSettings(),
                GridN = 5,
                GridMin = float2.zero,
                GridStep = new float2(300f, 300f),
            };
            var cols = new[] { 0, 1, 3, 4 };
            for (int bi = 0; bi < cols.Length; bi++)
                layout.Blocks.Add(new CityBlock { Index = bi, Row = 0, Col = cols[bi], Center = new float2(cols[bi] * 300f + 150f, 150f), Size = new float2(300f, 300f), Chunk = 0 });
            int edgeIndex = 0;
            void Edge(int gridKind, int gi, int gj, int na, int nb)
            {
                float2 a = new float2(gi * 300f, gj * 300f);
                float2 d = gridKind == 0 ? new float2(a.x, a.y + 300f) : new float2(a.x + 300f, a.y);
                layout.Roads.Add(new CityRoadEdge
                {
                    Index = edgeIndex, Class = CityRoadClass.Local, GridKind = gridKind, GridI = gi, GridJ = gj,
                    StartNode = na, EndNode = nb, A = new float3(a.x, 0f, a.y), D = new float3(d.x, 0f, d.y), LengthM = 300f, Chunk = 0,
                });
                edgeIndex++;
            }
            // region A (columns 0-1), nodes 0..5: road edges 0..3 vertical, 4..7 horizontal
            Edge(0, 0, 0, 0, 1); Edge(0, 1, 0, 2, 3); Edge(0, 2, 0, 4, 5);
            Edge(1, 0, 0, 0, 2); Edge(1, 1, 0, 2, 4);
            Edge(1, 0, 1, 1, 3); Edge(1, 1, 1, 3, 5);
            // region B (columns 3-4), nodes 6..11: road edges 8..10 vertical, 11..14 horizontal
            Edge(0, 3, 0, 6, 7); Edge(0, 4, 0, 8, 9); Edge(0, 5, 0, 10, 11);
            Edge(1, 3, 0, 6, 8); Edge(1, 4, 0, 8, 10);
            Edge(1, 3, 1, 7, 9); Edge(1, 4, 1, 9, 11);
            layout.LandUse = new CityLandUse
            {
                BlockClass = new[] { CityLandClass.Reserved, CityLandClass.Inner, CityLandClass.Reserved, CityLandClass.Inner },
                BlockFamily = new[] { CityBlockFamily.Reserved, CityBlockFamily.Residential, CityBlockFamily.Reserved, CityBlockFamily.Industrial },
                Quads =
                {
                    // facing the bottom road of each zoned block: hEdge[0 * 5 + 1] = edge 4, hEdge[0 * 5 + 4] = edge 11
                    new CityZoneQuad { Chunk = 0, Block = 1, Row = 0, Col = 1, Side = 0, Road = CityRoadClass.Local, Edge = 4, Kind = ZoneKinds.ResidentialLow, ZoneId = ZoneKinds.PrefabId(ZoneKinds.ResidentialLow), Cells = 100 },
                    new CityZoneQuad { Chunk = 0, Block = 3, Row = 0, Col = 4, Side = 0, Road = CityRoadClass.Local, Edge = 11, Kind = ZoneKinds.Industrial, ZoneId = ZoneKinds.PrefabId(ZoneKinds.Industrial), Cells = 200 },
                },
            };
            Utilities.Apply(layout);
            return layout;
        }

        [Fact]
        public void TwoServiceRegionsGetTheirOwnFacilities()
        {
            var dry = TwoRegionLayout(false);
            var st = dry.Stats;
            Assert.Equal(2, st.UtilityRegions);
            Assert.Equal(2, dry.Utilities.Regions.Count);
            Assert.Equal(200f, dry.Utilities.Regions[0].WaterDemand);
            Assert.Equal(300f, dry.Utilities.Regions[1].WaterDemand);
            Assert.Equal(200f, dry.Utilities.Regions[0].PowerDemand);
            Assert.Equal(600f, dry.Utilities.Regions[1].PowerDemand);
            Assert.Equal(500, st.UtilityWaterDemand);
            Assert.Equal(800, st.UtilityPowerDemand);
            // one power plant per region even though one plant could cover both; no water or shoreline on a dry site
            Assert.Equal(2, st.UtilityPower);
            Assert.Equal(0, st.UtilityWater + st.UtilitySewage);
            Assert.Equal(4, st.UtilityUnmet);       // 2 regions x (water missing + sewage missing)
            var plants = dry.Utilities.Buildings.Where(b => b.Kind == CityUtilityKind.Power).ToList();
            Assert.Equal(new[] { 0, 2 }, plants.Select(b => b.Block).OrderBy(x => x).ToArray());

            var wet = TwoRegionLayout(true);
            st = wet.Stats;
            Assert.Equal(2, st.UtilityWater);
            Assert.Equal(0, wet.Utilities.PowerMissing);
            Assert.Equal(150_000, st.UtilityWaterCapacity);
            Assert.Equal(0, wet.Utilities.WaterMissing);
            Assert.Equal(2, wet.Utilities.SewageMissing);     // still no shoreline in either region
            Assert.Equal(2, st.UtilityUnmet);
            var pumps = wet.Utilities.Buildings.Where(b => b.Kind == CityUtilityKind.Water).ToList();
            Assert.Equal(new[] { 0, 2 }, pumps.Select(b => b.Block).OrderBy(x => x).ToArray());
            Assert.All(pumps, p => Assert.Equal(75_000, p.Yield));
            AssertNoOverlaps(wet.Utilities.Buildings);
        }

        [Fact]
        public void ChunkPlansCarryUtilityObjectsAndTasks()
        {
            var layout = Tile(LakeSite());
            var plans = CityChunkPlans.Build(layout);
            Assert.Equal(3, plans.Sum(p => p.WaterItems + p.PowerItems));
            Assert.Equal(2, plans.Sum(p => p.WaterItems));
            Assert.Equal(1, plans.Sum(p => p.PowerItems));
            foreach (var cp in plans)
            {
                if (cp.WaterItems + cp.PowerItems == 0)
                {
                    Assert.Null(cp.UtilityPlan);
                    continue;
                }
                Assert.NotNull(cp.UtilityPlan);
                var area = cp.UtilityPlan.Layers[0];
                Assert.Equal("city-utilities", area.StepPath);
                Assert.Equal(cp.WaterItems + cp.PowerItems, area.Objects.Count);
                Assert.Equal(cp.Utilities.Length, area.Objects.Count);
                foreach (var o in area.Objects)
                {
                    Assert.Equal(ObjectRole.Utility, o.Role);
                    Assert.Equal(AssetCategories.Building, o.Category);
                    Assert.True(PlanWork.IsFunctional(o.Role));
                    Assert.False(string.IsNullOrEmpty(o.Asset.Id));
                }
                var work = PlanWork.Flatten(cp.UtilityPlan, null);
                Assert.Equal(area.Objects.Count, work.DefinitionCount);
                Assert.Equal(0, work.Zoning.Count);
                Assert.All(work.All(), w => Assert.Equal(AssetCategories.Building, w.Category));
                Assert.Equal(area.Objects.Count, work.Objects.Count());
            }
            Assert.Equal(layout.Roads.Count, plans.Sum(p => p.Items));

            var job = CityJob.FromLayout(layout, plans);
            Assert.Equal(2, job.TotalWaterItems);
            Assert.Equal(1, job.TotalPowerItems);
            Assert.Equal(plans.Sum(p => p.ServiceItems), job.TotalServiceItems);
            Assert.Equal(plans.Sum(p => p.AmenityItems), job.TotalAmenityItems);
            Assert.Equal(job.TotalRoadItems + job.TotalZoneCells + 3 + job.TotalServiceItems + job.TotalAmenityItems, job.TotalItems);
            var p = new CityProgress(job);
            var ids = p.Categories.Select(c => c.Id).ToList();
            Assert.Contains("water", ids);
            Assert.Contains("power", ids);
            Assert.Equal(2, p.Category("water").Planned);
            Assert.Equal(1, p.Category("power").Planned);
            if (job.TotalServiceItems > 0) Assert.Equal(job.TotalServiceItems, p.Category("services").Planned);
            if (job.TotalAmenityItems > 0) Assert.Equal(job.TotalAmenityItems, p.Category("amenities").Planned);
            foreach (var cp in plans)
            {
                if (cp.ServiceItems == 0) { Assert.Empty(cp.Services); continue; }
                Assert.Equal(cp.ServiceItems, cp.Services.Length);
                // each planned service building sits on a reserved block of its chunk, on a road side, inside its block
                foreach (var sb in cp.Services)
                {
                    Assert.Equal(sb.Chunk, cp.Index);
                    Assert.True(layout.LandUse.BlockClass[sb.Block] == CityLandClass.Reserved, "service block is reserved");
                    Assert.False(string.IsNullOrEmpty(sb.Prefab));
                    Assert.True(sb.Min.x < sb.Max.x && sb.Min.y < sb.Max.y);
                }
            }
            foreach (var cp in plans)
                foreach (var am in cp.Amenities)
                {
                    Assert.Equal(am.Chunk, cp.Index);
                    Assert.True(layout.LandUse.BlockClass[am.Block] == CityLandClass.Reserved, "amenity block is reserved");
                    Assert.False(string.IsNullOrEmpty(am.RecipeId));
                    Assert.Equal(4, am.Ring.Length);
                }

            // complete the chunk that carries the utilities
            int idx = plans.FindIndex(c => c.WaterItems + c.PowerItems > 0);
            p.BeginBuild();
            p.BeginChunk(idx);
            var cp2 = plans[idx];
            p.ChunkDone(idx, 0, cp2.Items, cp2.ZoneCells, cp2.WaterItems, cp2.PowerItems, cp2.ServiceItems, cp2.AmenityItems, 1.0);
            Assert.Equal(cp2.WaterItems, p.Chunks[idx].WaterItemsBuilt);
            Assert.Equal(cp2.PowerItems, p.Chunks[idx].PowerItemsBuilt);
            Assert.Equal(cp2.ServiceItems, p.Chunks[idx].ServiceItemsBuilt);
            Assert.Equal(cp2.AmenityItems, p.Chunks[idx].AmenityItemsBuilt);
            Assert.Equal(cp2.WaterItems, p.Category("water").Built);
            Assert.Equal(cp2.PowerItems, p.Category("power").Built);
            if (cp2.ServiceItems > 0) Assert.Equal(cp2.ServiceItems, p.Category("services").Built);
            if (cp2.AmenityItems > 0) Assert.Equal(cp2.AmenityItems, p.Category("amenities").Built);
            AssertProgressInvariants(p);
        }

        [Fact]
        public void WholeMapUtilityPlanIsDeterministicAndFitsReservedBlocks()
        {
            var site = FlatSite(float2.zero, CityScope.MapSizeMeters, 112f, 6000f);
            var layout = CityLayout.Plan(site, CityScope.WholeMap());
            var st = layout.Stats;
            Assert.True(st.UtilityPower >= 3, "power plants " + st.UtilityPower);
            Assert.True(st.UtilityWater >= 5, "water pumps " + st.UtilityWater);
            Assert.Equal(0, st.UtilitySewage);       // no shoreline on the dry map
            Assert.Equal((int)System.Math.Ceiling(st.UtilityWaterDemand / 100000.0), st.UtilityUnmet); // every outlet is missing
            Assert.True(st.UtilityWaterCapacity >= st.UtilityWaterDemand, $"{st.UtilityWaterCapacity} < {st.UtilityWaterDemand}");
            Assert.True(st.UtilityPowerCapacity >= st.UtilityPowerDemand, $"{st.UtilityPowerCapacity} < {st.UtilityPowerDemand}");
            var all = layout.Utilities.Buildings;
            foreach (var ub in all)
            {
                Assert.False(ub.Shoreline);
                Assert.Equal(CityLandClass.Reserved, layout.LandUse.BlockClass[ub.Block]);
                Assert.Equal(ub.Kind == CityUtilityKind.Power ? CityJob.PowerCategoryId : CityJob.WaterCategoryId, ub.CategoryId);
            }
            AssertNoOverlaps(all);

            var again = CityLayout.Plan(site, CityScope.WholeMap());
            Assert.Equal(st.UtilityWater, again.Stats.UtilityWater);
            Assert.Equal(st.UtilitySewage, again.Stats.UtilitySewage);
            Assert.Equal(st.UtilityPower, again.Stats.UtilityPower);
            Assert.Equal(st.UtilityWaterCapacity, again.Stats.UtilityWaterCapacity);
            Assert.Equal(st.UtilityPowerCapacity, again.Stats.UtilityPowerCapacity);
            Assert.Equal(st.UtilityUnmet, again.Stats.UtilityUnmet);
        }

        private static void AssertProgressInvariants(CityProgress p)
        {
            Assert.Equal(p.Total, p.Done + p.Failed + p.Remaining);
            Assert.InRange(p.Percent, 0.0, 1.0);
            foreach (var c in p.Categories) Assert.InRange(c.Built, 0, c.Planned);
        }
    }
}
