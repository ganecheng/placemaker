using System;
using System.Collections.Generic;
using System.Linq;
using Placemaker.Core.City;
using Unity.Mathematics;
using Xunit;

namespace Placemaker.Tests
{
    public class CityFacilitiesTests
    {
        private static string PrefabFor(CityServiceKind kind, string role, int level)
        {
            var d = new CityDesign();
            d.Fire = d.Police = d.Healthcare = d.Education = d.Garbage = d.Deathcare = d.Parks = level;
            var active = Services.ActiveSpecs(CityServiceSpec.Defaults(), d);
            return active.Where(s => s.Kind == kind && (s.Role ?? "") == role).Select(s => s.Prefab).FirstOrDefault() ?? "";
        }

        [Fact]
        public void ServiceLevelsSelectProgressivelyLargerFacilityPrefabs()
        {
            Assert.Equal("FireHouse02", PrefabFor(CityServiceKind.Fire, "", 1));
            Assert.Equal("FireHouse01", PrefabFor(CityServiceKind.Fire, "", 2));
            Assert.Equal("FireStation01", PrefabFor(CityServiceKind.Fire, "", 3));

            Assert.Equal("PoliceStation02", PrefabFor(CityServiceKind.Police, "", 1));
            Assert.Equal("PoliceStation01", PrefabFor(CityServiceKind.Police, "", 2));
            Assert.Equal("PoliceHeadquarters01", PrefabFor(CityServiceKind.Police, "", 3));

            Assert.Equal("MedicalClinic02", PrefabFor(CityServiceKind.Health, "", 1));
            Assert.Equal("MedicalClinic01", PrefabFor(CityServiceKind.Health, "", 2));
            Assert.Equal("Hospital01", PrefabFor(CityServiceKind.Health, "", 3));

            Assert.Equal("Landfill01", PrefabFor(CityServiceKind.Garbage, "", 1));
            Assert.Equal("RecyclingCenter01", PrefabFor(CityServiceKind.Garbage, "", 2));
            Assert.Equal("IncinerationPlant01", PrefabFor(CityServiceKind.Garbage, "", 3));

            Assert.Equal("Crematorium01", PrefabFor(CityServiceKind.Deathcare, "", 1));
            Assert.Equal("Cemetery02", PrefabFor(CityServiceKind.Deathcare, "", 2));
            Assert.Equal("Cemetery01", PrefabFor(CityServiceKind.Deathcare, "", 3));

            Assert.Equal("BasketballCourt01", PrefabFor(CityServiceKind.Park, "", 1));
            Assert.Equal("BicyclePark01", PrefabFor(CityServiceKind.Park, "", 2));
            Assert.Equal("BotanicalGarden01", PrefabFor(CityServiceKind.Park, "", 3));
            Assert.Equal("", PrefabFor(CityServiceKind.Park, "plaza", 1));
            Assert.Equal("CityPark02", PrefabFor(CityServiceKind.Park, "plaza", 2));
            Assert.Equal("SunkenPlaza01", PrefabFor(CityServiceKind.Park, "plaza", 3));

            Assert.Equal("ElementarySchool02", PrefabFor(CityServiceKind.Education, "elementary", 1));
            Assert.Equal("HighSchool02", PrefabFor(CityServiceKind.Education, "high", 1));
            Assert.Equal("", PrefabFor(CityServiceKind.Education, "college", 2));
            Assert.Equal("College01", PrefabFor(CityServiceKind.Education, "college", 3));
        }

        [Fact]
        public void PremiumUtilitySpecsUseLargerPlantsAndFallbackToStandard()
        {
            var d2 = new CityDesign { Water = 2 };
            var s2 = CityLayoutSettings.ForDesign(d2);
            Assert.Equal("WaterPumpingStation01", s2.ActiveWaterSurface(s2.Design).Prefab);
            Assert.Equal("SewageOutlet01", s2.ActiveSewage(s2.Design).Prefab);

            var d3 = new CityDesign { Water = 3 };
            var s3 = CityLayoutSettings.ForDesign(d3);
            var surface = s3.ActiveWaterSurface(s3.Design);
            var sewage = s3.ActiveSewage(s3.Design);
            Assert.Equal("DesalinationPlant01", surface.Prefab);
            Assert.Equal("WastewaterTreatmentPlant01", sewage.Prefab);
            Assert.True(surface.Capacity > s3.UtilityWaterSurface.Capacity);
            Assert.True(sewage.Capacity > s3.UtilitySewage.Capacity);
            Assert.True(surface.Shoreline);
            Assert.True(sewage.Shoreline);
        }

        [Fact]
        public void RoadSpatialIndexAgreesWithBruteForceQueries()
        {
            var rng = new System.Random(4711);
            var layout = new CityLayout();
            for (int i = 0; i < 48; i++)
            {
                float x = (float)(rng.NextDouble() * 1000.0 - 500.0);
                float z = (float)(rng.NextDouble() * 1000.0 - 500.0);
                float ang = (float)(rng.NextDouble() * Math.PI * 2.0);
                float len = 20f + (float)rng.NextDouble() * 380f;
                layout.Roads.Add(new CityRoadEdge
                {
                    Index = i,
                    A = new float3(x, 0f, z),
                    D = new float3(x + (float)Math.Cos(ang) * len, 0f, z + (float)Math.Sin(ang) * len),
                    Width = 8f + (float)rng.NextDouble() * 22f,
                    GridKind = i % 3 == 0 ? -1 : 1,
                });
            }
            for (int i = 0; i < 24; i++)
            {
                float x = (float)(rng.NextDouble() * 900.0 - 450.0);
                float z = (float)(rng.NextDouble() * 900.0 - 450.0);
                layout.Blocks.Add(new CityBlock
                {
                    Index = i, Row = i, Col = 0,
                    Center = new float2(x, z),
                    Size = new float2(80f, 80f),
                });
            }

            for (int q = 0; q < 300; q++)
            {
                float x = (float)(rng.NextDouble() * 1000.0 - 500.0);
                float z = (float)(rng.NextDouble() * 1000.0 - 500.0);
                float w = 10f + (float)rng.NextDouble() * 120f;
                float h = 10f + (float)rng.NextDouble() * 120f;
                var mn = new float2(x, z);
                var mx = new float2(x + w, z + h);
                bool expect = CityObstacles.OverlapsRoad(layout.Roads, mn, mx, 0.15f);
                Assert.Equal(expect, CityObstacles.OverlapsRoad(layout, mn, mx, 0.15f));
            }

            var near = CityObstacles.RoadsNearBlocks(layout);
            for (int b = 0; b < layout.Blocks.Count; b++)
            {
                var blk = layout.Blocks[b];
                float2 hs = blk.Size * 0.5f;
                var expect = new List<int>();
                foreach (var e in layout.Roads)
                {
                    float r = math.max(e.Width * 0.5f, 2f) + 2f;
                    if (Out.SegmentRectDistance(e.A.xz, e.D.xz, blk.Center - hs, blk.Center + hs) < r + 0.5f) expect.Add(e.Index);
                }
                Assert.Equal(expect, near[b].Select(e => e.Index).OrderBy(x => x).ToList());
            }

            var blocked = CityObstacles.BlockedBlocksByNonGridRoads(layout);
            for (int b = 0; b < layout.Blocks.Count; b++)
            {
                var blk = layout.Blocks[b];
                float2 hs = blk.Size * 0.5f;
                bool expect = false;
                foreach (var e in layout.Roads)
                {
                    if (e.GridKind >= 0) continue;
                    float r = math.max(e.Width * 0.5f, 2f) + 1f;
                    if (Out.SegmentRectDistance(e.A.xz, e.D.xz, blk.Center - hs, blk.Center + hs) < r) { expect = true; break; }
                }
                Assert.Equal(expect, blocked[b]);
            }
        }
    }
}
