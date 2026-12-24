// Placemaker — City mode: the area a city plan covers (GPL-3.0).
//
// V2 scopes: one 600 m tile, a 1,800 m region (3×3 tiles), or the whole 14,336 m map. A plan's
// geometry always comes from the same layout generator; only the grid size and inset change.

using System;
using Unity.Mathematics;

namespace Placemaker.Core.City
{
    public enum CityScopeKind
    {
        SingleTile = 0,
        Region = 1,
        WholeMap = 2,
        /// <summary>(V5) A 2 × 2 tile town: 1,200 m square.</summary>
        TwoTiles = 3,
    }

    /// <summary>An axis-aligned rectangle in metres (x/z world axes).</summary>
    public struct CityRect
    {
        public float2 Min;
        public float2 Max;

        public CityRect(float2 min, float2 max) { Min = min; Max = max; }

        public float2 Center => (Min + Max) * 0.5f;
        public float2 Size => Max - Min;
        public float Width => Max.x - Min.x;
        public float Depth => Max.y - Min.y;
    }

    public sealed class CityScope
    {
        /// <summary>Side of a single tile, metres (the "600 m tile" of docs/CITY.md).</summary>
        public const float TileSizeMeters = 600f;
        /// <summary>Side of a region: 3 × 3 tiles.</summary>
        public const float RegionSizeMeters = 1800f;
        /// <summary>(V5) Side of a 2 × 2 tile town: 1,200 m.</summary>
        public const float TwoTilesSizeMeters = 1200f;
        /// <summary>Side of the playable map (23 × 23 map tiles, docs/CITY-RESEARCH.md §6).</summary>
        public const float MapSizeMeters = 14336f;
        /// <summary>Half the playable map; the whole-map plan is centred on the world origin.</summary>
        public const float MapHalfExtent = MapSizeMeters * 0.5f;

        public CityScopeKind Kind = CityScopeKind.SingleTile;
        public float2 Center;

        public float SizeMeters => Kind == CityScopeKind.Region ? RegionSizeMeters : Kind == CityScopeKind.TwoTiles ? TwoTilesSizeMeters : Kind == CityScopeKind.WholeMap ? MapSizeMeters : TileSizeMeters;

        public CityRect Bounds
        {
            get
            {
                float2 c = Kind == CityScopeKind.WholeMap ? float2.zero : Center;
                float h = SizeMeters * 0.5f;
                return new CityRect(c - new float2(h), c + new float2(h));
            }
        }

        public static CityScope Tile(float2 center) => new CityScope { Kind = CityScopeKind.SingleTile, Center = center };
        public static CityScope TwoTiles(float2 center) => new CityScope { Kind = CityScopeKind.TwoTiles, Center = center };
        public static CityScope Region(float2 center) => new CityScope { Kind = CityScopeKind.Region, Center = center };
        public static CityScope WholeMap() => new CityScope { Kind = CityScopeKind.WholeMap, Center = float2.zero };

        public static CityScope Of(CityScopeKind kind, float2 center) =>
            kind == CityScopeKind.WholeMap ? WholeMap() : kind == CityScopeKind.Region ? Region(center) : kind == CityScopeKind.TwoTiles ? TwoTiles(center) : Tile(center);

        public static string KindId(CityScopeKind kind) =>
            kind == CityScopeKind.WholeMap ? "map" : kind == CityScopeKind.Region ? "region" : kind == CityScopeKind.TwoTiles ? "two" : "tile";

        public static CityScopeKind KindOf(string id) =>
            id == "map" ? CityScopeKind.WholeMap : id == "region" ? CityScopeKind.Region : id == "two" ? CityScopeKind.TwoTiles : CityScopeKind.SingleTile;

        public string KindId() => KindId(Kind);
    }
}
