// Placemaker — City mode (V7): player plan options (density, city style / theme adaptation, seed,
// services and parks switches). Pure Core: the game layer reads the city theme and applies the
// resolved options to the layout settings before planning.

using System;
using System.Collections.Generic;

namespace Placemaker.Core.City
{
    public enum CityDensity
    {
        Sparse = 0,
        Balanced = 1,
        Dense = 2,
    }

    public enum CityStyle
    {
        /// <summary>Follow the city's theme: European -> Compact, otherwise Balanced.</summary>
        Auto = 0,
        Balanced = 1,
        /// <summary>Tighter town squares (smaller local grids), a little faster to build.</summary>
        Compact = 2,
        /// <summary>More squares / parks (more amenity blocks per chunk, more reserved blocks).</summary>
        Garden = 3,
    }

    public sealed class CityPlanOptions
    {
        public CityDensity Density = CityDensity.Balanced;
        public CityStyle Style = CityStyle.Auto;
        public uint Seed = 0;
        public bool Services = true;
        public bool Parks = true;
        /// <summary>(V8) Edge margin in metres; 0 = the default of the selected scope (whole map 500 m, region 100 m, 2x2 80 m, tile 30 m).</summary>
        public int EdgeMarginM = 0;

        public CityPlanOptions Clone() => new CityPlanOptions
        {
            Density = Density, Style = Style, Seed = Seed, Services = Services, Parks = Parks, EdgeMarginM = EdgeMarginM,
        };

        public static string DensityId(CityDensity d) =>
            d == CityDensity.Sparse ? "sparse" : d == CityDensity.Dense ? "dense" : "balanced";

        public static CityDensity DensityOf(string id) =>
            id == "sparse" ? CityDensity.Sparse : id == "dense" ? CityDensity.Dense : CityDensity.Balanced;

        public static string StyleId(CityStyle s) =>
            s == CityStyle.Auto ? "auto" : s == CityStyle.Compact ? "compact" : s == CityStyle.Garden ? "garden" : "balanced";

        public static CityStyle StyleOf(string id) =>
            id == "auto" ? CityStyle.Auto : id == "compact" ? CityStyle.Compact : id == "garden" ? CityStyle.Garden : CityStyle.Balanced;

        /// <summary>Normalises a seed string typed in the panel ("1234" -> 1234; junk -> 0).</summary>
        public static uint ParseSeed(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return 0;
            text = text.Trim();
            uint value = 0;
            // FNV-1a over non-numeric seeds too, so a word typed into the seed box still changes the plan
            if (uint.TryParse(text, out value)) return value % 1000000u;
            unchecked
            {
                uint h = 2166136261u;
                foreach (char c in text) { h ^= c; h *= 16777619u; }
                return h % 1000000u;
            }
        }
    }

    public static class CityOptionRules
    {
        /// <summary>Resolve "Auto": European theme -> Compact towns (fits islands and hills better), otherwise Balanced.</summary>
        public static CityStyle ResolveStyle(CityStyle requested, string themeName)
        {
            if (requested != CityStyle.Auto) return requested;
            if (!string.IsNullOrEmpty(themeName) && themeName.IndexOf("euro", StringComparison.OrdinalIgnoreCase) >= 0) return CityStyle.Compact;
            return CityStyle.Balanced;
        }

        /// <summary>Apply the player options on fresh city layout settings (pure; used by the game and tests).</summary>
        public static CityStyle Apply(CityLayoutSettings s, CityPlanOptions options, string themeName = null)
        {
            if (s == null) return CityStyle.Balanced;
            var o = options ?? new CityPlanOptions();
            var style = ResolveStyle(o.Style, themeName);
            s.Density = o.Density;
            s.Style = style;
            s.Seed = o.Seed;
            s.EnableServices = o.Services;
            s.EnableParks = o.Parks;
            if (o.EdgeMarginM > 0) s.EdgeMarginM = Math.Min(2000, o.EdgeMarginM);
            switch (o.Density)
            {
                case CityDensity.Sparse:
                    s.CoreThreshold = 0.85f;
                    s.InnerThreshold = 0.55f;
                    s.SatelliteInnerThreshold = 0.88f;
                    s.TownMainRadius = Math.Max(2, s.TownMainRadius - 1);
                    s.TownSatelliteRadius = Math.Max(2, s.TownSatelliteRadius - 1);
                    break;
                case CityDensity.Dense:
                    s.CoreThreshold = 0.68f;
                    s.InnerThreshold = 0.36f;
                    s.SatelliteInnerThreshold = 0.72f;
                    s.TownMainRadius = Math.Min(8, s.TownMainRadius + 1);
                    s.TownSatelliteRadius = Math.Min(7, s.TownSatelliteRadius + 1);
                    break;
            }
            switch (style)
            {
                case CityStyle.Compact:
                    s.TownMainRadius = Math.Max(2, s.TownMainRadius - 1);
                    s.TownSatelliteRadius = Math.Max(2, s.TownSatelliteRadius - 1);
                    break;
                case CityStyle.Garden:
                    s.ReserveMod = 3;
                    s.AmenitiesPerChunk = Math.Max(s.AmenitiesPerChunk, 2);
                    break;
            }
            return style;
        }
    }
}
