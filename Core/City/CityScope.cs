// Placemaker — City mode: the area a city job builds in (GPL-3.0).
//
// V1: one 600 m tile (a square around a centre point). Region and whole-map scopes are declared
// here so later versions only widen the planner, not the UI / job model.

using Unity.Mathematics;

namespace Placemaker.Core.City
{
    public enum CityScopeKind
    {
        SingleTile = 0,
        Region = 1,
        WholeMap = 2,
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
        /// <summary>Side of the V1 demo tile, metres (the "600 m tile" of docs/CITY.md).</summary>
        public const float TileSizeMeters = 600f;

        public CityScopeKind Kind = CityScopeKind.SingleTile;
        public float2 Center;

        public float SizeMeters => TileSizeMeters;

        public CityRect Bounds => new CityRect(
            Center - new float2(TileSizeMeters * 0.5f),
            Center + new float2(TileSizeMeters * 0.5f));

        public static CityScope Tile(float2 center) => new CityScope { Kind = CityScopeKind.SingleTile, Center = center };
    }
}
