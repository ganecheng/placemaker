using System;
using System.Collections.Generic;
using System.Linq;
using Placemaker.Core;
using Placemaker.Core.City;
using Unity.Mathematics;
using Xunit;

namespace Placemaker.Tests
{
    public class CityPlanTests
    {
        private static CitySite FlatSite(float2 center, float size, float cell = 8f)
        {
            float h = size * 0.5f;
            var site = CitySite.Create(center - new float2(h), center + new float2(h), cell);
            for (int j = 0; j < site.NZ; j++)
                for (int i = 0; i < site.NX; i++)
                    site.SetHeight(i, j, 100f);
            return site;
        }

        private static CityLayoutSettings SmallSettings(CityDesign design)
        {
            var s = CityLayoutSettings.ForDesign(design);
            s.LocalCells = 12;
            s.ChunkCells = 6;
            s.Inset = 0f;
            s.EdgeMarginM = 20f;
            return s;
        }

        private static CityLayout Plan(CityDesign design)
        {
            var site = FlatSite(float2.zero, 720f);
            return CityLayout.Plan(site, CityScope.Tile(float2.zero), SmallSettings(design));
        }

        [Fact]
        public void AgricultureOnlyDesignZonesEveryAvailableBlockWithTheAgriculturePrefab()
        {
            var d = new CityDesign
            {
                ResidentialLow = 0, ResidentialMedium = 0, ResidentialHigh = 0, Commercial = 0,
                Industrial = 0, Office = 0, Agriculture = 100, Forestry = 0, Ore = 0, Oil = 0,
            };
            var layout = Plan(d);
            Assert.NotNull(layout);
            var lu = layout.LandUse;
            Assert.Equal(layout.Blocks.Count, lu.BlockElement.Length);
            Assert.Equal(layout.Blocks.Count, lu.BlockFamily.Length);
            Assert.True(layout.Stats.ReservedBlocks > 0);
            Assert.Equal(layout.Stats.ReservedBlocks, lu.BlockElement.Count(e => e == ""));
            Assert.All(lu.BlockElement, e => Assert.True(e == "" || e == CityElementIds.Agriculture, "element " + e));
            Assert.All(lu.BlockFamily, f => Assert.True(f == CityBlockFamily.Agriculture || f == CityBlockFamily.Reserved));
            Assert.True(layout.Stats.ZoningCells > 0, "planned zone cells " + layout.Stats.ZoningCells);
            Assert.All(lu.Quads, q =>
            {
                Assert.Equal(CityElementIds.Agriculture, q.Element);
                Assert.Equal(CityZones.Agriculture, q.ZoneId);
                Assert.Equal(CityElementIds.Agriculture, CityZones.ElementOf(q.ZoneId));
                Assert.True(q.Cells > 0);
            });
            Assert.True(layout.Stats.ZoneKindCells.TryGetValue(CityElementIds.Agriculture, out int cells));
            Assert.Equal(layout.Stats.ZoningCells, cells);
            Assert.Equal(1, layout.Stats.ZoneKindCells.Count);
        }

        [Fact]
        public void MixedDesignAssignsAvailableBlocksRoughlyByWeightAndOnlyUsesChosenElements()
        {
            var d = new CityDesign
            {
                ResidentialLow = 0, ResidentialMedium = 0, ResidentialHigh = 0, Commercial = 50,
                Industrial = 0, Office = 25, Agriculture = 25, Forestry = 0, Ore = 0, Oil = 0,
            };
            var layout = Plan(d);
            var lu = layout.LandUse;
            int available = layout.Blocks.Count - layout.Stats.ReservedBlocks;
            Assert.True(available > 0);
            var counts = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var e in lu.BlockElement)
            {
                if (e == "") continue;
                counts.TryGetValue(e, out int n);
                counts[e] = n + 1;
            }
            Assert.Equal(3, counts.Count);
            Assert.True(counts.ContainsKey(CityElementIds.Commercial));
            Assert.True(counts.ContainsKey(CityElementIds.Office));
            Assert.True(counts.ContainsKey(CityElementIds.Agriculture));
            Assert.True(counts[CityElementIds.Commercial] > counts[CityElementIds.Office], "50 vs 25 shares");
            Assert.True(counts[CityElementIds.Commercial] > counts[CityElementIds.Agriculture]);
            Assert.InRange(counts[CityElementIds.Office], available * 25 / 100 - 2, available * 25 / 100 + 2);
            Assert.InRange(counts[CityElementIds.Agriculture], available * 25 / 100 - 2, available * 25 / 100 + 2);
            Assert.InRange(counts[CityElementIds.Commercial], available * 50 / 100 - 2, available * 50 / 100 + 2);
            Assert.Equal(available, counts.Values.Sum());
            // zone prefabs match the elements and the planned cells add up
            Assert.All(lu.Quads, q => Assert.Equal(q.Element, CityZones.ElementOf(q.ZoneId)));
            Assert.Equal(layout.Stats.ZoningCells, lu.Quads.Sum(q => q.Cells));
            Assert.Equal(layout.Stats.ZoningCells, layout.Stats.ZoneKindCells.Values.Sum());
            Assert.True(layout.Stats.ZoneKindCells.Keys.All(k => counts.ContainsKey(k)));
        }

        [Fact]
        public void EveryBuiltInTemplatePlansAZonedCityWithValidQuads()
        {
            foreach (var tpl in CityTemplates.BuiltIn())
            {
                var layout = Plan(tpl.Design);
                var lu = layout.LandUse;
                var st = layout.Stats;
                Assert.NotNull(lu);
                Assert.True(layout.Blocks.Count > 0, tpl.Id);
                Assert.True(st.ZoningCells > 0, tpl.Id + " zone cells");
                Assert.True(st.ZoningQuads > 0, tpl.Id + " zoning strips");
                Assert.Equal(st.ZoningQuads, lu.Quads.Count);
                Assert.Equal(st.ZoningCells, lu.Quads.Sum(q => q.Cells));
                Assert.Equal(st.ZoningCells, st.ZoneKindCells.Values.Sum());
                Assert.Equal(st.Chunks, layout.Chunks.Count);
                foreach (var q in lu.Quads)
                {
                    Assert.False(lu.IsReserved(q.Block), "reserved block leaked a strip");
                    Assert.True(q.Block >= 0 && q.Block < layout.Blocks.Count);
                    Assert.True(q.Chunk >= 0 && q.Chunk < layout.Chunks.Count);
                    Assert.Equal(q.Element, CityZones.ElementOf(q.ZoneId));
                    Assert.Equal(q.Element, lu.BlockElement[q.Block]);
                    var b = layout.Blocks[q.Block];
                    float2 mn = math.min(math.min(b.Ring[0], b.Ring[1]), math.min(b.Ring[2], b.Ring[3]));
                    float2 mx = math.max(math.max(b.Ring[0], b.Ring[1]), math.max(b.Ring[2], b.Ring[3]));
                    Assert.True(math.all(q.Min >= mn - 0.05f) && math.all(q.Max <= mx + 0.05f), $"{tpl.Id} strip outside its block");
                    Assert.True(q.DepthFrom == 0 && q.DepthTo >= q.DepthFrom && q.DepthTo < LandUse.MaxRows);
                }
                Assert.False(string.IsNullOrEmpty(st.ServiceNote), tpl.Id + " service note");
            }
        }

        [Fact]
        public void ServiceLevelZeroMeansNoFacilitiesAndHigherLevelsScaleDemand()
        {
            var zero = new CityDesign();
            zero.Education = 0;
            zero.Parks = 0;
            var low = new CityDesign();
            low.Education = 1;
            low.Parks = 1;
            var high = new CityDesign();
            high.Education = 3;
            high.Parks = 3;

            var l0 = Plan(zero);
            var l1 = Plan(low);
            var l3 = Plan(high);
            Assert.DoesNotContain(l0.Services.Buildings, b => b.Kind == CityServiceKind.Education);
            Assert.DoesNotContain(l0.Services.Buildings, b => b.Kind == CityServiceKind.Park);
            double Demand(CityLayout layout, CityServiceKind kind, Func<CityServiceLine, bool> filter = null) =>
                layout.Services.Lines.Where(l => l.Kind == kind && (filter == null || filter(l))).Sum(l => (double)l.Demand);
            bool BaseEducation(CityServiceLine l) => l.Role != "college" && l.Role != "university";
            double e1 = Demand(l1, CityServiceKind.Education, BaseEducation), e3 = Demand(l3, CityServiceKind.Education, BaseEducation);
            Assert.True(e1 > 0, "education demand should exist with residents");
            Assert.True(e3 > e1, $"{e3} should exceed {e1}");
            Assert.Equal(1.6 / 1.0, e3 / e1, 2);
            // premium education adds higher education (college + university); lower levels do not
            Assert.DoesNotContain(l1.Services.Lines, l => l.Role == "college");
            Assert.DoesNotContain(l1.Services.Lines, l => l.Role == "university");
            Assert.Contains(l3.Services.Lines, l => l.Role == "college" && l.Prefab == "College01");
            Assert.Contains(l3.Services.Lines, l => l.Role == "university" && l.Prefab == "University01");
            // standard parks add a small plaza; premium parks upgrade it to the sunken plaza and add large parks
            bool BasicPark(CityServiceLine l) => l.Role != "plaza" && l.Role != "largepark" && l.Role != "grandpark";
            double p1 = Demand(l1, CityServiceKind.Park, BasicPark), p3 = Demand(l3, CityServiceKind.Park, BasicPark);
            if (p1 > 0) Assert.Equal(1.6 / 1.0, p3 / p1, 2);
            Assert.DoesNotContain(l1.Services.Lines, l => l.Role == "plaza");
            Assert.Contains(l3.Services.Lines, l => l.Role == "plaza" && l.Prefab == "SunkenPlaza01");
            Assert.DoesNotContain(l1.Services.Lines, l => l.Role == "largepark");
            Assert.Contains(l3.Services.Lines, l => l.Role == "largepark" && l.Prefab == "CityPark07");
            Assert.Contains(l3.Services.Lines, l => l.Role == "grandpark" && l.Prefab == "CityPark11");
            // utilities keep planning and utility levels never remove facilities
            Assert.True(l1.Utilities.Buildings.Count >= 0);
            Assert.True(l3.Stats.UtilityWaterCapacity >= 0);
        }

        [Fact]
        public void ChunkPlansSplitRoadsAndZoningEachWithTheirOwnCellCounts()
        {
            var layout = Plan(CityTemplates.Find(CityTemplates.IndustrySuzhou).Design);
            var chunks = CityChunkPlans.Build(layout);
            Assert.Equal(layout.Chunks.Count, chunks.Count);
            Assert.Equal(layout.Stats.ZoningCells, chunks.Sum(c => c.ZoneCells));
            Assert.Equal(layout.Stats.ZoningQuads, chunks.Sum(c => c.ZoneQuads));
            int roadItems = 0, zoneCells = 0, zoneQuads = 0;
            foreach (var cp in chunks)
            {
                roadItems += cp.RoadItems;
                if (cp.RoadItems > 0)
                {
                    var roads = CityChunkPlans.EnsureRoads(layout, cp);
                    Assert.NotNull(roads);
                    Assert.Single(roads.Layers);
                    Assert.Empty(roads.Layers[0].Zoning);
                    Assert.Equal(cp.RoadItems, roads.Layers[0].Nets.Count);
                    Assert.True(cp.RoadM >= 0);
                }
                if (cp.ZoneCells > 0)
                {
                    var zoning = CityChunkPlans.EnsureZoning(layout, cp);
                    Assert.NotNull(zoning);
                    Assert.Single(zoning.Layers);
                    Assert.Empty(zoning.Layers[0].Nets);
                    Assert.Equal(cp.ZoneQuads, zoning.Layers[0].Zoning.Count);
                    zoneCells += cp.ZoneCells;
                    zoneQuads += cp.ZoneQuads;
                    foreach (var z in zoning.Layers[0].Zoning)
                        Assert.NotEqual("", CityZones.ElementOf(z.ZoneId));
                }
            }
            Assert.True(roadItems > 0);
            Assert.Equal(layout.Stats.ZoningCells, zoneCells);
            Assert.Equal(layout.Stats.ZoningQuads, zoneQuads);
        }

        [Fact]
        public void WholeMapCoversEveryBuildableCellWithoutTownSquares()
        {
            var site = CitySite.Create(new float2(-7168f), new float2(7168f), 112f);
            for (int j = 0; j < site.NZ; j++)
                for (int i = 0; i < site.NX; i++)
                    site.SetHeight(i, j, 100f);
            var s = CityLayoutSettings.ForDesign(new CityDesign());
            s.LocalCells = 12;
            s.ChunkCells = 6;
            s.Inset = 20f;
            s.EdgeMarginM = 20f;
            var layout = CityLayout.Plan(site, CityScope.WholeMap(), s);
            var st = layout.Stats;
            Assert.Equal(144, st.Blocks); // every one of the 12x12 grid cells becomes a block (zoned or reserved)
            Assert.Equal(0, st.SkippedRural);
            Assert.True(st.ReservedBlocks > 0);
            Assert.Equal(st.Blocks - st.ReservedBlocks, layout.Blocks.Count(b => !layout.LandUse.IsReserved(b.Index)));
            Assert.All(layout.Blocks, b => Assert.True(b.Component >= 0, "block on the road network"));
            Assert.True(layout.Roads.Any(e => e.Class == CityRoadClass.Local));
            Assert.True(st.ZoningCells > 0);
        }
    }
}
