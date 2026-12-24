// Placemaker — City mode: the build job description (GPL-3.0).
//
// V2/V3/V4: a CityJob is the list of build chunks a planned CityLayout is built in (one per
// non-empty superblock), with the road items, planned zone cells and utility buildings each chunk
// carries. The layout was already planned and reviewed; the job only knows what the progress panel
// needs. TotalItems is the whole task count: road items + zone cells + utility buildings (water /
// sewage counted as "water", power plants as "power").

using System;
using System.Collections.Generic;
using Unity.Mathematics;

namespace Placemaker.Core.City
{
    public sealed class CityChunkSpec
    {
        public int Index;
        public string Id = "";
        public float2 Min, Max, Center;
        public int ItemsPlanned;
        public int ZoneCellsPlanned;
        public int WaterItemsPlanned;
        public int PowerItemsPlanned;
        public float RoadM;
    }

    public sealed class CityJob
    {
        public const string RoadsCategoryId = CityChunkPlans.CategoryId;
        public const string ZonesCategoryId = "zones";
        public const string WaterCategoryId = "water";
        public const string PowerCategoryId = "power";

        private readonly List<CityChunkSpec> _chunks;

        public CityScope Scope { get; }
        public string CategoryId => RoadsCategoryId;
        public IReadOnlyList<CityChunkSpec> Chunks => _chunks;
        public int Total => _chunks.Count;
        public int TotalRoadItems { get; }
        public int TotalZoneCells { get; }
        public int TotalWaterItems { get; }
        public int TotalPowerItems { get; }
        /// <summary>All planned tasks: road items + zone cells + utility buildings.</summary>
        public int TotalItems => TotalRoadItems + TotalZoneCells + TotalWaterItems + TotalPowerItems;

        public CityJob(CityScope scope, IEnumerable<CityChunkSpec> chunks)
        {
            Scope = scope ?? throw new ArgumentNullException(nameof(scope));
            _chunks = new List<CityChunkSpec>(chunks ?? Array.Empty<CityChunkSpec>());
            int items = 0, zones = 0, water = 0, power = 0;
            foreach (var c in _chunks)
            {
                items += Math.Max(0, c.ItemsPlanned);
                zones += Math.Max(0, c.ZoneCellsPlanned);
                water += Math.Max(0, c.WaterItemsPlanned);
                power += Math.Max(0, c.PowerItemsPlanned);
            }
            TotalRoadItems = items;
            TotalZoneCells = zones;
            TotalWaterItems = water;
            TotalPowerItems = power;
        }

        /// <summary>Build job over a planned layout: one chunk spec per chunk plan, in layout order.</summary>
        public static CityJob FromLayout(CityLayout layout, IReadOnlyList<CityChunkPlan> plans)
        {
            if (layout == null) throw new ArgumentNullException(nameof(layout));
            if (plans == null) throw new ArgumentNullException(nameof(plans));
            var chunks = new List<CityChunkSpec>(plans.Count);
            for (int i = 0; i < plans.Count; i++)
            {
                var p = plans[i];
                chunks.Add(new CityChunkSpec
                {
                    Index = i,
                    Id = (i + 1).ToString(),
                    Min = p.Min,
                    Max = p.Max,
                    Center = p.Center,
                    ItemsPlanned = p.Items,
                    ZoneCellsPlanned = p.ZoneCells,
                    WaterItemsPlanned = p.WaterItems,
                    PowerItemsPlanned = p.PowerItems,
                    RoadM = p.RoadM,
                });
            }
            return new CityJob(layout.Scope, chunks);
        }
    }
}
