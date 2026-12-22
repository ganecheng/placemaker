// Placemaker — City mode: the job description (GPL-3.0).
//
// A CityJob is the immutable list of blocks a city run builds, in order. V1's "demo" job is a
// 600 m tile cut into four blocks, each filled by the existing roads recipe: enough separate
// builds to prove the job engine (preparing, queueing, progress, pause, cancel, failure
// isolation) before V2 adds a real city planner that produces the same block list.

using System;
using System.Collections.Generic;
using Unity.Mathematics;

namespace Placemaker.Core.City
{
    public sealed class CityBlockSpec
    {
        public int Index;
        public string Id = "";          // "A".."D" in the V1 demo
        public float2 Center;
        public float2 Size;             // metres (square)
        public string RecipeId = "";    // built-in recipe id ("roads")
        public string CategoryId = "";  // progress category the block's items count under ("roads")

        public float2 Min => Center - Size * 0.5f;
        public float2 Max => Center + Size * 0.5f;
    }

    public sealed class CityJob
    {
        public const string DemoRecipeId = "roads";
        public const string DemoCategoryId = "roads";
        public const int DemoGrid = 2;
        public const int DemoBlockCount = DemoGrid * DemoGrid;
        /// <summary>Gap between neighbouring demo blocks (m): their perimeter roads must not overlap.</summary>
        public const float DemoGapMeters = 24f;
        /// <summary>Side of one demo block (m): (600 - 24) / 2 = 288 m.</summary>
        public const float DemoBlockSizeMeters = (CityScope.TileSizeMeters - DemoGapMeters) / DemoGrid;

        private static readonly string[] DemoIds = { "A", "B", "C", "D" };

        private readonly List<CityBlockSpec> _blocks;
        private readonly List<string> _categories;

        public CityScope Scope { get; }
        public IReadOnlyList<CityBlockSpec> Blocks => _blocks;
        public IReadOnlyList<string> Categories => _categories;
        public int Total => _blocks.Count;

        public CityJob(CityScope scope, IEnumerable<CityBlockSpec> blocks, IEnumerable<string> categories)
        {
            Scope = scope ?? throw new ArgumentNullException(nameof(scope));
            _blocks = new List<CityBlockSpec>(blocks ?? Array.Empty<CityBlockSpec>());
            _categories = new List<string>(categories ?? Array.Empty<string>());
        }

        /// <summary>
        /// V1 demo: the tile split 2×2 into blocks with a gap, each built with the existing roads
        /// recipe. Deterministic: block index runs row by row from (-x,-z) to (+x,+z).
        /// </summary>
        public static CityJob CreateDemo(CityScope scope)
        {
            if (scope == null) throw new ArgumentNullException(nameof(scope));
            float size = DemoBlockSizeMeters;
            float offset = (size + DemoGapMeters) * 0.5f;
            var blocks = new List<CityBlockSpec>(DemoBlockCount);
            int n = 0;
            for (int row = 0; row < DemoGrid; row++)
            {
                for (int col = 0; col < DemoGrid; col++)
                {
                    float2 center = scope.Center + new float2(col == 0 ? -offset : offset, row == 0 ? -offset : offset);
                    blocks.Add(new CityBlockSpec
                    {
                        Index = n,
                        Id = DemoIds[n],
                        Center = center,
                        Size = new float2(size, size),
                        RecipeId = DemoRecipeId,
                        CategoryId = DemoCategoryId,
                    });
                    n++;
                }
            }
            return new CityJob(scope, blocks, new[] { DemoCategoryId });
        }
    }
}
