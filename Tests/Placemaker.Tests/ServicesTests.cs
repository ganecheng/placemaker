using System.Collections.Generic;
using System.Linq;
using Placemaker.Core.City;
using Placemaker.Core.Layers.Common;
using Unity.Mathematics;
using Xunit;

namespace Placemaker.Tests
{
    public class ServicesTests
    {
        private static CitySite FlatSite(float2 center, float size, float cell = 8f)
        {
            float h = size * 0.5f;
            return CitySite.Create(center - new float2(h), center + new float2(h), cell);
        }

        private static CitySite LakeSite(float2 center, float size, float waterFromXOffset)
        {
            var site = FlatSite(center, size);
            float h = size * 0.5f;
            for (int j = 0; j < site.NZ; j++)
                for (int i = 0; i < site.NX; i++)
                {
                    float x = -h + i * site.Cell;
                    if (x >= waterFromXOffset) site.SetWater(i, j, 1.2f);
                }
            return site;
        }

        private static bool Overlaps(float2 aMin, float2 aMax, float2 bMin, float2 bMax, float gap) =>
            aMin.x < bMax.x + gap && aMax.x > bMin.x - gap && aMin.y < bMax.y + gap && aMax.y > bMin.y - gap;

        private static void AssertClearsEverything(CityLayout layout, float gap = 0.5f)
        {
            var rects = new List<(string Name, float2 Min, float2 Max)>();
            foreach (var ub in layout.Utilities.Buildings) rects.Add(("utility " + ub.Kind, ub.Min, ub.Max));
            foreach (var sb in layout.Services.Buildings) rects.Add(("service " + sb.Kind + " " + sb.Prefab, sb.Min, sb.Max));
            for (int i = 0; i < rects.Count; i++)
                for (int k = i + 1; k < rects.Count; k++)
                    Assert.False(Overlaps(rects[i].Min, rects[i].Max, rects[k].Min, rects[k].Max, gap - 0.01f),
                        $"{rects[i].Name} and {rects[k].Name} overlap");
        }

        private static void AssertServicesSitOnReservedBlocks(CityLayout layout)
        {
            var reserved = new HashSet<int>();
            for (int i = 0; i < layout.LandUse.BlockClass.Length; i++)
                if (layout.LandUse.BlockClass[i] == CityLandClass.Reserved) reserved.Add(i);
            foreach (var sb in layout.Services.Buildings)
            {
                Assert.Contains(sb.Block, reserved);
                Assert.True(sb.Min.x < sb.Max.x && sb.Min.y < sb.Max.y);
                Assert.True(sb.Chunk >= 0 && sb.Chunk < layout.Chunks.Count);
                Assert.False(string.IsNullOrEmpty(sb.Prefab));
                var b = layout.Blocks[sb.Block];
                float2 c = b.Center, hs = b.Size * 0.5f;
                Assert.True(sb.Min.x >= c.x - hs.x - 0.05f && sb.Max.x <= c.x + hs.x + 0.05f && sb.Min.y >= c.y - hs.y - 0.05f && sb.Max.y <= c.y + hs.y + 0.05f,
                    $"service {sb.Kind} outside its reserved block {sb.Block}");
            }
            foreach (var am in layout.Services.Amenities)
            {
                Assert.Contains(am.Block, reserved);
                Assert.False(string.IsNullOrEmpty(am.RecipeId));
                Assert.Equal(4, am.Ring.Length);
                Assert.True(am.Chunk >= 0 && am.Chunk < layout.Chunks.Count);
            }
        }

        [Fact]
        public void TilePlansEveryServiceOnReservedBlocksAndOneParkBlock()
        {
            var layout = CityLayout.Plan(FlatSite(float2.zero, 600f), CityScope.Tile(float2.zero));
            var st = layout.Stats;
            var svc = layout.Services;
            Assert.Equal(1, st.UtilityRegions);
            Assert.Equal(2886, st.ServiceResidents);
            Assert.Equal(1100, st.ServiceJobs);
            // one of each small service, two schools (elementary + high): 8 buildings, nothing missing
            Assert.Equal(1, st.ServiceFire);
            Assert.Equal(1, st.ServicePolice);
            Assert.Equal(1, st.ServiceHealth);
            Assert.Equal(2, st.ServiceEducation);
            Assert.Equal(1, st.ServiceGarbage);
            Assert.Equal(1, st.ServiceDeathcare);
            Assert.Equal(1, st.ServicePark);
            Assert.Equal(0, st.ServiceUnmet);
            Assert.Equal(8, svc.Buildings.Count);
            Assert.Equal(8, svc.Lines.Sum(l => l.Count));
            Assert.Equal(8, svc.Lines.Sum(l => l.Need));
            Assert.All(svc.Lines, l => Assert.Equal(0, l.Unmet));
            Assert.All(svc.Buildings, b => Assert.True(b.CoversScope, $"{b.Kind} reaches {b.Reach:F0} > {b.Range:F0}"));
            Assert.All(svc.Lines, l => Assert.True(l.InRange, $"{l.Kind}-{l.Role} out of range"));
            // every kind keeps to its spec lot size (4 m cells) and capacity
            foreach (var b in svc.Buildings)
            {
                var spec = layout.Settings.Services.First(s => s.Kind == b.Kind && s.Prefab == b.Prefab);
                float w = b.Max.x - b.Min.x, d = b.Max.y - b.Min.y;
                bool alongX = b.Side == 0 || b.Side == 1;
                Assert.Equal((alongX ? spec.LotX : spec.LotY) * 4f, w, 3);
                Assert.Equal((alongX ? spec.LotY : spec.LotX) * 4f, d, 3);
                Assert.Equal(spec.Capacity, b.Capacity);
            }
            // one amenity block handed to the first recipe (park)
            Assert.Equal(1, st.AmenityBlocks);
            Assert.Single(svc.Amenities);
            Assert.Equal("park", svc.Amenities[0].RecipeId);
            AssertServicesSitOnReservedBlocks(layout);
            AssertClearsEverything(layout);
            // deterministic
            var again = CityLayout.Plan(FlatSite(float2.zero, 600f), CityScope.Tile(float2.zero));
            Assert.Equal(svc.Buildings.Select(b => $"{b.Prefab}@{b.Position.x:F2},{b.Position.z:F2}:{b.Yaw:F2}"),
                again.Services.Buildings.Select(b => $"{b.Prefab}@{b.Position.x:F2},{b.Position.z:F2}:{b.Yaw:F2}"));
            Assert.Equal(svc.Amenities.Select(a => $"{a.Block}:{a.RecipeId}"), again.Services.Amenities.Select(a => $"{a.Block}:{a.RecipeId}"));
        }

        [Fact]
        public void LakeTileFitsServicesAlongsideUtilities()
        {
            var site = LakeSite(float2.zero, 600f, 230f);
            var layout = CityLayout.Plan(site, CityScope.Tile(float2.zero));
            var st = layout.Stats;
            Assert.True(st.UtilityWater + st.UtilitySewage + st.UtilityPower > 0, "utilities planned");
            Assert.True(layout.Utilities.Buildings.Count >= 2, "utilities " + layout.Utilities.Buildings.Count);
            Assert.True(st.ServiceFire + st.ServicePolice + st.ServiceHealth + st.ServiceEducation + st.ServiceGarbage + st.ServiceDeathcare + st.ServicePark >= 7,
                "services planned on the smaller lake grid");
            Assert.Equal(0, st.ServiceUnmet);
            Assert.True(st.AmenityBlocks >= 1, "amenity blocks");
            AssertServicesSitOnReservedBlocks(layout);
            AssertClearsEverything(layout);
            // utilities keep their own categories / capacities
            Assert.True(layout.Utilities.WaterCapacity >= layout.Utilities.WaterDemand);
            Assert.True(layout.Utilities.PowerCapacity >= layout.Utilities.PowerDemand);
        }

        [Fact]
        public void TwoTilesIsTwelveHundredMetresWithFourChunksFourAmenitiesAndEveryService()
        {
            Assert.Equal(1200f, CityScope.TwoTiles(float2.zero).SizeMeters);
            Assert.Equal(CityScopeKind.TwoTiles, CityScope.KindOf("two"));
            Assert.Equal("two", CityScope.KindId(CityScopeKind.TwoTiles));
            var layout = CityLayout.Plan(FlatSite(float2.zero, 1200f), CityScope.TwoTiles(float2.zero));
            var st = layout.Stats;
            Assert.Equal(12, layout.GridN);
            Assert.Equal(4, layout.Chunks.Count);
            Assert.Equal(4, layout.Chunks.Max(c => c.Index) + 1);
            Assert.True(st.ServiceFire >= 1 && st.ServicePolice >= 1 && st.ServiceHealth >= 2, "core services " + st.ServiceFire + "/" + st.ServicePolice + "/" + st.ServiceHealth);
            Assert.Equal(2, st.ServiceEducation);
            Assert.True(st.ServiceGarbage >= 1 && st.ServiceDeathcare >= 1 && st.ServicePark >= 2, "garbage/deathcare/park " + st.ServiceGarbage + "/" + st.ServiceDeathcare + "/" + st.ServicePark);
            Assert.Equal(0, st.ServiceUnmet);
            Assert.All(layout.Services.Lines, l => Assert.True(l.InRange, $"{l.Kind}-{l.Role} out of range"));
            Assert.All(layout.Services.Buildings, b => Assert.True(b.CoversScope, $"{b.Kind} reaches {b.Reach:F0} > {b.Range:F0}"));
            // one amenity per chunk, cycling the shipped recipes in order
            Assert.Equal(4, st.AmenityBlocks);
            Assert.Equal(new[] { 0, 1, 2, 3 }, layout.Services.Amenities.Select(a => a.Chunk).OrderBy(x => x).ToArray());
            Assert.Equal(new[] { "highStreet", "park", "parking", "plaza" }, layout.Services.Amenities.Select(a => a.RecipeId).OrderBy(x => x).ToArray());
            AssertServicesSitOnReservedBlocks(layout);
            AssertClearsEverything(layout);

            var plans = CityChunkPlans.Build(layout);
            Assert.Equal(4, plans.Count);
            Assert.Equal(st.ServiceFire + st.ServicePolice + st.ServiceHealth + st.ServiceEducation + st.ServiceGarbage + st.ServiceDeathcare + st.ServicePark,
                plans.Sum(p => p.ServiceItems));
            Assert.Equal(4, plans.Sum(p => p.AmenityItems));
            foreach (var cp in plans)
            {
                Assert.Equal(1, cp.AmenityItems);
                Assert.Equal(1, cp.Amenities.Length);
                Assert.All(cp.Services, sb => Assert.Equal(cp.Index, sb.Chunk));
                Assert.All(cp.Amenities, am => Assert.Equal(cp.Index, am.Chunk));
            }
            var job = CityJob.FromLayout(layout, plans);
            Assert.Equal(plans.Sum(p => p.ServiceItems), job.TotalServiceItems);
            Assert.Equal(4, job.TotalAmenityItems);
            var progress = new CityProgress(job);
            Assert.Equal(job.TotalServiceItems, progress.Category("services").Planned);
            Assert.Equal(4, progress.Category("amenities").Planned);
            progress.BeginBuild();
            progress.BeginChunk(0);
            var cp0 = plans[0];
            progress.ChunkDone(0, 0, cp0.Items, cp0.ZoneCells, cp0.WaterItems, cp0.PowerItems, cp0.ServiceItems, cp0.AmenityItems, 1.0);
            Assert.Equal(cp0.ServiceItems, progress.Chunks[0].ServiceItemsBuilt);
            Assert.Equal(1, progress.Chunks[0].AmenityItemsBuilt);
            Assert.Equal(cp0.ServiceItems, progress.Category("services").Built);
            Assert.Equal(1, progress.Category("amenities").Built);
        }

        [Fact]
        public void ServiceLinesCoverCapacityAndRangePerRegion()
        {
            // tile with a lake: same demand (a bit less land), ranges still cover the whole 600 m tile
            var layout = CityLayout.Plan(FlatSite(float2.zero, 600f), CityScope.Tile(float2.zero));
            foreach (var line in layout.Services.Lines)
            {
                Assert.True(line.Demand > 0);
                Assert.True(line.Count >= 1);
                Assert.True(line.Capacity >= line.Demand - 1e-3f || line.Unmet > 0,
                    $"{line.Kind} capacity {line.Capacity} < demand {line.Demand}");
            }
            var fire = layout.Services.Lines.First(l => l.Kind == CityServiceKind.Fire);
            Assert.Equal(3986f, fire.Demand, 0);
            var police = layout.Services.Lines.First(l => l.Kind == CityServiceKind.Police);
            Assert.Equal(3986f, police.Demand, 0);
            var health = layout.Services.Lines.First(l => l.Kind == CityServiceKind.Health);
            Assert.Equal(2886f, health.Demand, 0);
            var elem = layout.Services.Lines.First(l => l.Kind == CityServiceKind.Education && l.Role == "elementary");
            var high = layout.Services.Lines.First(l => l.Kind == CityServiceKind.Education && l.Role == "high");
            Assert.Equal(2886f * 0.20f, elem.Demand, 0);
            Assert.Equal(2886f * 0.10f, high.Demand, 0);
            Assert.Equal(2886f * 0.20f / 1000f, layout.Services.Lines.First(l => l.Kind == CityServiceKind.Park).Demand / 1000f, 3);
            Assert.Equal("tile", CityUi.State(new CityUiInput { View = true, Stage = "planned", ScopeKind = CityScopeKind.SingleTile, Plan = layout.Stats, PlanChunks = 1, PlanItems = layout.Roads.Count }, 28)["plan"]["scopeKind"].AsString());
        }

        private static CityLayout TwoRegionServicesLayout()
        {
            // two street components 1 column apart (see UtilitiesTests.TwoRegionLayout): a reserved block in each
            var site = FlatSite(new float2(750f, 150f), 1700f, 8f);
            var layout = new CityLayout
            {
                Site = site,
                Settings = new CityLayoutSettings(),
                Scope = CityScope.Tile(new float2(750f, 150f)),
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
            Edge(0, 0, 0, 0, 1); Edge(0, 1, 0, 2, 3); Edge(0, 2, 0, 4, 5);
            Edge(1, 0, 0, 0, 2); Edge(1, 1, 0, 2, 4);
            Edge(1, 0, 1, 1, 3); Edge(1, 1, 1, 3, 5);
            Edge(0, 3, 0, 6, 7); Edge(0, 4, 0, 8, 9); Edge(0, 5, 0, 10, 11);
            Edge(1, 3, 0, 6, 8); Edge(1, 4, 0, 8, 10);
            Edge(1, 3, 1, 7, 9); Edge(1, 4, 1, 9, 11);
            layout.LandUse = new CityLandUse
            {
                BlockClass = new[] { CityLandClass.Reserved, CityLandClass.Inner, CityLandClass.Reserved, CityLandClass.Inner },
                BlockFamily = new[] { CityBlockFamily.Reserved, CityBlockFamily.Residential, CityBlockFamily.Reserved, CityBlockFamily.Industrial },
                Quads =
                {
                    // region A: 100 residential-low cells facing edge 4; region B: 200 industrial cells facing edge 11
                    new CityZoneQuad { Chunk = 0, Block = 1, Row = 0, Col = 1, Side = 0, Road = CityRoadClass.Local, Edge = 4, Kind = ZoneKinds.ResidentialLow, ZoneId = ZoneKinds.PrefabId(ZoneKinds.ResidentialLow), Cells = 100 },
                    new CityZoneQuad { Chunk = 0, Block = 3, Row = 0, Col = 4, Side = 0, Road = CityRoadClass.Local, Edge = 11, Kind = ZoneKinds.Industrial, ZoneId = ZoneKinds.PrefabId(ZoneKinds.Industrial), Cells = 200 },
                    new CityZoneQuad { Chunk = 0, Block = 1, Row = 0, Col = 1, Side = 0, Road = CityRoadClass.Local, Edge = 4, Kind = ZoneKinds.Industrial, ZoneId = ZoneKinds.PrefabId(ZoneKinds.Industrial), Cells = 1 },
                },
            };
            layout.Chunks.Add(new CityChunkInfo { Index = 0, Min = new float2(0f), Max = new float2(1500f, 300f), Center = new float2(750f, 150f) });
            Utilities.Apply(layout);
            Services.Apply(layout);
            return layout;
        }

        [Fact]
        public void ServicesArePlacedPerServiceRegionOnItsOwnReservedBlock()
        {
            var layout = TwoRegionServicesLayout();
            var svc = layout.Services;
            Assert.Equal(2, layout.Stats.UtilityRegions);
            // region A (residents 100, jobs 1.5) gets its services on reserved block 0; region B (jobs 300) on block 2
            var fire = svc.Buildings.Where(b => b.Kind == CityServiceKind.Fire).ToList();
            Assert.Equal(2, fire.Count);        // both regions need fire coverage (A: 101.5, B: 300 people/jobs)
            Assert.Contains(fire, b => b.Block == 0 && b.Chunk == 0);
            Assert.Contains(fire, b => b.Block == 2 && b.Chunk == 0);
            var health = svc.Buildings.Where(b => b.Kind == CityServiceKind.Health).ToList();
            Assert.Single(health);                     // residents only in region A
            Assert.Equal(0, health[0].Block);
            var park = svc.Buildings.Where(b => b.Kind == CityServiceKind.Park).ToList();
            Assert.Single(park);
            Assert.Equal(0, park[0].Block);
            var garbage = svc.Buildings.Where(b => b.Kind == CityServiceKind.Garbage).ToList();
            Assert.Equal(2, garbage.Count);            // people + jobs in both regions
            Assert.Contains(garbage, b => b.Block == 0);
            Assert.Contains(garbage, b => b.Block == 2);
            foreach (var b in svc.Buildings)
            {
                Assert.True(b.Block == 0 || b.Block == 2, $"{b.Kind} on block {b.Block}");
            }
            Assert.Equal(svc.Lines.Sum(l => l.Need), svc.Lines.Sum(l => l.Count));
            Assert.Equal(0, svc.Unmet);
        }

        [Fact]
        public void ExternalAccessRoadLinksANearbyExistingRoadAndNoneWhenTooFar()
        {
            // existing road 30 m north of the tile's top edge: one access road leaves the nearest perimeter node
            var near = FlatSite(float2.zero, 600f, 8f);
            near.Nets.Add(new CitySiteNet
            {
                Id = 501, A = new float3(-200f, 0f, 330f), B = new float3(-100f, 0f, 330f), C = new float3(100f, 0f, 330f), D = new float3(200f, 0f, 330f),
                Width = 12f, IsRoad = true,
            });
            var layout = CityLayout.Plan(near, CityScope.Tile(float2.zero));
            Assert.Equal(1, layout.Stats.ExternalLinks);
            var access = layout.Roads.Where(e => e.GridKind < 0).ToList();
            Assert.Single(access);
            Assert.Equal(501, access[0].EndAttach);
            Assert.Equal(-1, access[0].StartAttach);
            Assert.True(access[0].StartNode >= 0);
            Assert.Equal(330f, access[0].D.z, 2);
            Assert.InRange(access[0].D.x, -200f, 200f);
            Assert.True(access[0].A.z <= 300.01f);         // starts on the tile boundary (perimeter node)
            Assert.True(layout.Stats.Connected);
            Assert.True(layout.Chunks.Count > 0);
            AssertValidAccessChunks(layout);

            // an existing road further away than ExternalReach (120 m): no access road, and the panel says so
            var far = FlatSite(float2.zero, 600f, 8f);
            far.Nets.Add(new CitySiteNet
            {
                Id = 502, A = new float3(-200f, 0f, 500f), B = new float3(-100f, 0f, 500f), C = new float3(100f, 0f, 500f), D = new float3(200f, 0f, 500f),
                Width = 12f, IsRoad = true,
            });
            var lonely = CityLayout.Plan(far, CityScope.Tile(float2.zero));
            Assert.Equal(0, lonely.Stats.ExternalLinks);
            Assert.Empty(lonely.Roads.Where(e => e.GridKind < 0));
            var ui = CityUi.State(new CityUiInput { View = true, Stage = "planned", ScopeKind = CityScopeKind.SingleTile, Plan = lonely.Stats, PlanChunks = lonely.Chunks.Count, PlanItems = lonely.Roads.Count }, 28);
            Assert.Equal(0, ui["plan"]["externalLinks"].AsNumber());
        }

        private static void AssertValidAccessChunks(CityLayout layout)
        {
            foreach (var e in layout.Roads.Where(e => e.GridKind < 0))
                Assert.True(e.Chunk >= 0 && e.Chunk < layout.Chunks.Count, "access road chunk");
        }

        [Fact]
        public void UiSummaryShowsServicesAmenitiesAndExternalTraffic()
        {
            var site = FlatSite(float2.zero, 1200f, 8f);
            site.Nets.Add(new CitySiteNet { Id = 9, A = new float3(-200f, 0f, 640f), B = new float3(0f, 0f, 640f), C = new float3(200f, 0f, 640f), D = new float3(400f, 0f, 640f), Width = 12f, IsRoad = true });
            var layout = CityLayout.Plan(site, CityScope.TwoTiles(float2.zero));
            var plans = CityChunkPlans.Build(layout);
            var st = layout.Stats;
            var ui = CityUi.State(new CityUiInput
            {
                View = true, Stage = "planned", ScopeKind = CityScopeKind.TwoTiles, HasScopeCenter = true, ScopeCenter = float2.zero,
                Plan = st, PlanChunks = plans.Count, PlanItems = plans.Sum(p => p.Items),
            }, 28);
            var plan = ui["plan"];
            Assert.Equal("two", plan["scopeKind"].AsString());
            Assert.Equal(1, plan["externalLinks"].AsNumber());
            Assert.Equal(st.ServiceFire, plan["servicesFire"].AsNumber());
            Assert.Equal(st.ServicePolice, plan["servicesPolice"].AsNumber());
            Assert.Equal(st.ServiceHealth, plan["servicesHealth"].AsNumber());
            Assert.Equal(st.ServiceEducation, plan["servicesEducation"].AsNumber());
            Assert.Equal(st.ServiceGarbage, plan["servicesGarbage"].AsNumber());
            Assert.Equal(st.ServiceDeathcare, plan["servicesDeathcare"].AsNumber());
            Assert.Equal(st.ServicePark, plan["servicesPark"].AsNumber());
            Assert.Equal(st.ServiceUnmet, plan["serviceUnmet"].AsNumber());
            Assert.Equal(st.AmenityBlocks, plan["amenities"].AsNumber());
            Assert.True(plan["amenities"].AsNumber() >= 4);

            var job = CityJob.FromLayout(layout, plans);
            var progress = new CityProgress(job);
            var ids = progress.Categories.Select(c => c.Id).ToList();
            Assert.Contains("services", ids);
            Assert.Contains("amenities", ids);
            Assert.Equal(job.TotalServiceItems, progress.Category("services").Planned);
            Assert.Equal(job.TotalAmenityItems, progress.Category("amenities").Planned);

            progress.BeginBuild();
            progress.BeginChunk(0);
            var cp0 = plans[0];
            progress.ChunkDone(0, 0, cp0.Items, cp0.ZoneCells, cp0.WaterItems, cp0.PowerItems, cp0.ServiceItems, cp0.AmenityItems, 0.5);
            var building = CityUi.State(new CityUiInput
            {
                View = true, Stage = "building", ScopeKind = CityScopeKind.TwoTiles, Plan = st, PlanChunks = plans.Count,
                PlanItems = plans.Sum(p => p.Items), Progress = progress,
            }, 28);
            var chunk0 = building["build"]["chunks"].Items[0];
            Assert.Equal(cp0.ServiceItems, chunk0["serviceItemsPlanned"].AsNumber());
            Assert.Equal(cp0.ServiceItems, chunk0["serviceItemsBuilt"].AsNumber());
            Assert.Equal(cp0.AmenityItems, chunk0["amenityItemsPlanned"].AsNumber());
            Assert.Equal(cp0.AmenityItems, chunk0["amenityItemsBuilt"].AsNumber());
        }

        [Fact]
        public void WholeMapMultiTownServicesCoverEveryTownOnReservedBlocks()
        {
            var site = FlatSite(float2.zero, CityScope.MapSizeMeters, 112f);
            var layout = CityLayout.Plan(site, CityScope.WholeMap());
            var st = layout.Stats;
            var svc = layout.Services;
            Assert.Equal(9, st.Towns);
            Assert.Equal(0, st.ServiceUnmet);
            Assert.Equal(st.Towns, st.AmenityBlocks);
            Assert.Equal(st.Towns, svc.Amenities.Count);
            Assert.True(svc.Buildings.Count > 0);
            Assert.All(svc.Lines, line =>
            {
                string what = line.Kind + "-" + line.Role;
                Assert.True(line.Demand > 0f, what + " has no demand");
                Assert.True(line.Count >= 1, what + " placed nothing");
                Assert.True(line.InRange, what + " is not fully covered within range");
                Assert.True(line.Covered >= line.Demand - 1e-3f, $"{what} covered {line.Covered:F0} of {line.Demand:F0}");
                Assert.True(line.Capacity >= line.Demand - 1e-3f, $"{what} capacity {line.Capacity} below demand {line.Demand:F0}");
                Assert.Equal(line.Need, line.Count);
                Assert.Equal(0, line.Unmet);
            });
            AssertServicesSitOnReservedBlocks(layout);
            AssertClearsEverything(layout);
            // coverage is deterministic
            var again = CityLayout.Plan(FlatSite(float2.zero, CityScope.MapSizeMeters, 112f), CityScope.WholeMap());
            Assert.Equal(svc.Buildings.Count, again.Services.Buildings.Count);
            Assert.Equal(svc.Lines.Select(l => l.Kind + ":" + l.Count + ":" + l.Need + ":" + System.Math.Round(l.Covered)), again.Services.Lines.Select(l => l.Kind + ":" + l.Count + ":" + l.Need + ":" + System.Math.Round(l.Covered)));
        }
    }
}
