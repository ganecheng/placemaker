using System;
using System.Collections.Generic;
using System.Linq;
using Placemaker.Core.City;
using Placemaker.Core.Layers.Common;
using Unity.Mathematics;
using Xunit;

namespace Placemaker.Tests
{
    public class LandUseTests
    {
        private static CitySite FlatSite(float2 center, float size, float cell = 8f)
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

        private static CityLayout Tile(CitySite site = null) =>
            CityLayout.Plan(site ?? FlatSite(float2.zero, 600f), CityScope.Tile(float2.zero));

        [Fact]
        public void TileLandUseHasRingsIndustryReserveAndZoningStrips()
        {
            var layout = Tile();
            var lu = layout.LandUse;
            var st = layout.Stats;
            Assert.Equal(36, layout.Blocks.Count);
            // V5: 1/4 of the non-industrial blocks are reserved for services & parks (was 1/9 in V3)
            Assert.Equal(3, lu.BlockClass.Count(c => c == CityLandClass.Core));
            Assert.Equal(7, lu.BlockClass.Count(c => c == CityLandClass.Inner));
            Assert.Equal(18, lu.BlockClass.Count(c => c == CityLandClass.Outer));
            Assert.Equal(2, lu.BlockClass.Count(c => c == CityLandClass.Industrial));
            Assert.Equal(6, lu.BlockClass.Count(c => c == CityLandClass.Reserved));
            Assert.Equal(6, st.ReservedBlocks);
            Assert.Equal(st.ReservedBlocks, lu.BlockFamily.Count(f => f == CityBlockFamily.Reserved));

            Assert.True(st.ZoningCells > 2000, "tile zoning cells " + st.ZoningCells);
            Assert.True(st.ZoningCells < 3960, "tile zoning cells " + st.ZoningCells);
            Assert.True(st.ZoningQuads > 60, "tile zoning strips " + st.ZoningQuads);
            Assert.True(st.ZoneKindCells.ContainsKey(ZoneKinds.ResidentialLow));
            Assert.True(st.ZoneKindCells.ContainsKey(ZoneKinds.ResidentialMedium));
            // the core has high-density frontage, industry only on industrial blocks, reserved blocks are never zoned
            Assert.True(st.ZoneKindCells.ContainsKey(ZoneKinds.CommercialHigh));
            Assert.True(st.ZoneKindCells.ContainsKey(ZoneKinds.Mixed));
            Assert.True(st.ZoneKindCells.ContainsKey(ZoneKinds.Industrial));
            Assert.False(st.ZoneKindCells.ContainsKey(ZoneKinds.OfficeHigh)); // the tile grid has no arterials
            foreach (var q in lu.Quads)
            {
                var c = lu.BlockClass[q.Block];
                if (c == CityLandClass.Industrial) Assert.Equal(ZoneKinds.Industrial, q.Kind);
                if (c == CityLandClass.Outer) Assert.True(q.Kind == ZoneKinds.ResidentialLow || q.Kind == ZoneKinds.CommercialLow);
                Assert.NotEqual(CityLandClass.Reserved, c);
            }

            // deterministic
            var again = Tile();
            Assert.Equal(st.ZoningCells, again.Stats.ZoningCells);
            Assert.Equal(st.ZoningQuads, again.Stats.ZoningQuads);
            Assert.Equal(st.ZoneKindCells.OrderBy(k => k.Key).Select(k => k.Key + "=" + k.Value), again.Stats.ZoneKindCells.OrderBy(k => k.Key).Select(k => k.Key + "=" + k.Value));
        }

        [Fact]
        public void RegionLandUseHasAllFamiliesAndPlannedCellsMatchChunkPlans()
        {
            var site = FlatSite(new float2(1000f, 2000f), 1800f, 16f);
            var layout = CityLayout.Plan(site, CityScope.Region(new float2(1000f, 2000f)));
            var st = layout.Stats;
            var families = new HashSet<CityBlockFamily>(layout.LandUse.Quads.Select(q => LandUse.FamilyOfKind(q.Kind)));
            Assert.Contains(CityBlockFamily.Residential, families);
            Assert.Contains(CityBlockFamily.Commercial, families);
            Assert.Contains(CityBlockFamily.Office, families);
            Assert.Contains(CityBlockFamily.Mixed, families);
            Assert.Contains(CityBlockFamily.Industrial, families);
            Assert.True(st.ReservedBlocks > 0);
            Assert.True(st.ZoningCells > 10_000, "region zoning cells " + st.ZoningCells);

            var plans = CityChunkPlans.Build(layout);
            Assert.Equal(st.ZoningCells, plans.Sum(p => p.ZoneCells));
            Assert.Equal(st.ZoningQuads, plans.Sum(p => p.ZoneQuads));
            Assert.All(plans, p => Assert.Equal(p.ZoneQuads, p.Plan.Layers[0].Zoning.Count));
            foreach (var p in plans)
            {
                var work = Placemaker.Core.Build.PlanWork.Flatten(p.Plan, null);
                Assert.Equal(p.ZoneQuads, work.Zoning.Count);
                Assert.Equal(p.Items, work.DefinitionCount);   // zone cells are not road definitions
                Assert.All(work.Zoning, w => Assert.Equal("zone", w.Category));
                Assert.All(p.Plan.Layers[0].Zoning, z => Assert.False(string.IsNullOrEmpty(z.ZoneId)));
                Assert.True(p.Plan.Layers[0].Zoning.All(z => math.all(math.isfinite(z.A)) && math.all(math.isfinite(z.C))));
            }
        }

        [Fact]
        public void SkippedCellsAreNotZoned()
        {
            var wet = FlatSite(float2.zero, 600f);
            Water(wet, p => p.x < -100f && p.y < -100f);
            var pond = Tile(wet);
            var dry = Tile();
            Assert.Equal(4, pond.Stats.SkippedWater);
            Assert.Equal(32, pond.Blocks.Count);
            Assert.True(pond.Stats.ZoningCells > 0 && pond.Stats.ZoningCells < dry.Stats.ZoningCells);
            // no quad belongs to a skipped cell (its block index is always a real block)
            Assert.All(pond.LandUse.Quads, q => Assert.InRange(q.Block, 0, pond.Blocks.Count - 1));
            Assert.Equal(pond.Stats.ZoningCells, pond.LandUse.Quads.Sum(q => q.Cells));

            var steepSite = FlatSite(float2.zero, 600f);
            Fill(steepSite, p => 0.5f * math.clamp(p.x, -100f, 100f));
            var ramp = Tile(steepSite);
            Assert.True(ramp.Stats.SkippedSteep >= 6);
            Assert.True(ramp.Blocks.Count > 0 && ramp.Blocks.Count < 36);
            Assert.True(ramp.Stats.ZoningCells > 0);
            Assert.All(ramp.LandUse.Quads, q => Assert.InRange(q.Block, 0, ramp.Blocks.Count - 1));
            Assert.True(ramp.Stats.ZoningCells < dry.Stats.ZoningCells);
        }

        [Fact]
        public void WholeMapZoningIsDeterministicAndMapsEveryChunk()
        {
            var site = FlatSite(float2.zero, CityScope.MapSizeMeters, 112f);
            var layout = CityLayout.Plan(site, CityScope.WholeMap());
            var st = layout.Stats;
            Assert.Equal(st.Blocks, layout.LandUse.BlockClass.Length);
            Assert.True(st.ReservedBlocks > 0);
            Assert.Equal(9, st.Towns);
            Assert.True(st.ZoningCells > 200_000, "map zoning cells " + st.ZoningCells);
            Assert.Equal(st.ZoningCells, layout.LandUse.Quads.Sum(q => q.Cells));
            var families = new HashSet<CityBlockFamily>(layout.LandUse.Quads.Select(q => LandUse.FamilyOfKind(q.Kind)));
            Assert.Contains(CityBlockFamily.Residential, families);
            Assert.Contains(CityBlockFamily.Commercial, families);
            Assert.Contains(CityBlockFamily.Office, families);
            Assert.Contains(CityBlockFamily.Mixed, families);
            Assert.Contains(CityBlockFamily.Industrial, families);
            Assert.All(layout.LandUse.Quads, q => Assert.InRange(q.Chunk, 0, layout.Chunks.Count - 1));

            var again = CityLayout.Plan(site, CityScope.WholeMap());
            Assert.Equal(st.ZoningCells, again.Stats.ZoningCells);
            Assert.Equal(st.ZoningQuads, again.Stats.ZoningQuads);
            Assert.Equal(st.ReservedBlocks, again.Stats.ReservedBlocks);
            Assert.Equal(
                st.ZoneKindCells.OrderBy(k => k.Key).Select(k => k.Key + "=" + k.Value),
                again.Stats.ZoneKindCells.OrderBy(k => k.Key).Select(k => k.Key + "=" + k.Value));

            var plans = CityChunkPlans.Build(layout);
            Assert.Equal(st.ZoningCells, plans.Sum(p => p.ZoneCells));
            Assert.All(plans, p => Assert.Equal(p.ZoneQuads, p.Plan.Layers[0].Zoning.Count));
        }

        [Fact]
        public void WholeMapTownDensityGradesMainTownAndKeepsSatellitesLowRise()
        {
            var site = FlatSite(float2.zero, CityScope.MapSizeMeters, 112f);
            var layout = CityLayout.Plan(site, CityScope.WholeMap());
            Assert.Equal(9, layout.Towns.Count);
            var classesByTown = new HashSet<CityLandClass>[layout.Towns.Count];
            for (int t = 0; t < layout.Towns.Count; t++) classesByTown[t] = new HashSet<CityLandClass>();
            foreach (var b in layout.Blocks)
            {
                for (int t = 0; t < layout.Towns.Count; t++)
                {
                    var tw = layout.Towns[t];
                    if (Math.Abs(b.Row - tw.Row) <= tw.Radius && Math.Abs(b.Col - tw.Col) <= tw.Radius)
                    {
                        classesByTown[t].Add(layout.LandUse.BlockClass[b.Index]);
                        break;
                    }
                }
            }
            int main = layout.Towns.FindIndex(t => t.Main);
            Assert.True(main >= 0);
            Assert.Contains(CityLandClass.Core, classesByTown[main]);
            Assert.Contains(CityLandClass.Inner, classesByTown[main]);
            Assert.Contains(CityLandClass.Outer, classesByTown[main]);
            bool anySatelliteInner = false;
            for (int t = 0; t < layout.Towns.Count; t++)
            {
                if (t == main) continue;
                Assert.DoesNotContain(CityLandClass.Core, classesByTown[t]);
                if (classesByTown[t].Contains(CityLandClass.Inner)) anySatelliteInner = true;
                Assert.True(classesByTown[t].Contains(CityLandClass.Outer), "satellite town " + t + " has no outer ring");
            }
            Assert.True(anySatelliteInner, "satellite towns should still have a small inner centre");
        }
    }
}
