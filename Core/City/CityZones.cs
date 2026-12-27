// Placemaker — the zone prefabs the whole-city planner paints and what one zone cell means
// (residents / jobs) when utilities and services are sized (GPL-3.0).

using System;

namespace Placemaker.Core.City
{
    public static class CityZones
    {
        // Themed residents / shops (AssetCatalogSystem.Resolve swaps the EU prefix for the city's theme).
        public const string ResidentialLow = "EU Residential Low";
        public const string ResidentialMedium = "EU Residential Medium";
        public const string ResidentialHigh = "EU Residential High";
        public const string CommercialLow = "EU Commercial Low";
        public const string CommercialHigh = "EU Commercial High";
        // Neutral prefabs (no theme prefix in the vanilla catalog).
        public const string OfficeLow = "Office Low";
        public const string OfficeHigh = "Office High";
        public const string Industrial = "Industrial Manufacturing";
        public const string Agriculture = "Industrial Agriculture";
        public const string Forestry = "Industrial Forestry";
        public const string Ore = "Industrial Ore";
        public const string Oil = "Industrial Oil";

        /// <summary>The design element a zone prefab belongs to (theme prefixes tolerated); "" when unknown.</summary>
        public static string ElementOf(string zoneId)
        {
            string s = zoneId ?? "";
            if (s.EndsWith("Residential Low", StringComparison.Ordinal)) return CityElementIds.ResidentialLow;
            if (s.EndsWith("Residential Medium", StringComparison.Ordinal)) return CityElementIds.ResidentialMedium;
            if (s.EndsWith("Residential High", StringComparison.Ordinal)) return CityElementIds.ResidentialHigh;
            if (s.EndsWith("Commercial Low", StringComparison.Ordinal) || s.EndsWith("Commercial High", StringComparison.Ordinal)) return CityElementIds.Commercial;
            if (s.EndsWith("Office Low", StringComparison.Ordinal) || s.EndsWith("Office High", StringComparison.Ordinal)) return CityElementIds.Office;
            if (s.EndsWith("Industrial Manufacturing", StringComparison.Ordinal)) return CityElementIds.Industrial;
            if (s.EndsWith("Industrial Agriculture", StringComparison.Ordinal)) return CityElementIds.Agriculture;
            if (s.EndsWith("Industrial Forestry", StringComparison.Ordinal)) return CityElementIds.Forestry;
            if (s.EndsWith("Industrial Ore", StringComparison.Ordinal)) return CityElementIds.Ore;
            if (s.EndsWith("Industrial Oil", StringComparison.Ordinal)) return CityElementIds.Oil;
            return "";
        }

        /// <summary>Planning units of one zone cell (residents, jobs).</summary>
        public static (float residents, float jobs) PerCell(string element, string zoneId = null)
        {
            string z = zoneId ?? "";
            switch (element)
            {
                case CityElementIds.ResidentialLow: return (1.0f, 0f);
                case CityElementIds.ResidentialMedium: return (2.0f, 0f);
                case CityElementIds.ResidentialHigh: return (3.0f, 0f);
                case CityElementIds.Commercial: return (0f, z.EndsWith("High", StringComparison.Ordinal) ? 2.0f : 1.0f);
                case CityElementIds.Office: return (0f, z.EndsWith("High", StringComparison.Ordinal) ? 2.0f : 1.0f);
                case CityElementIds.Industrial: return (0f, 1.5f);
                case CityElementIds.Agriculture: return (0f, 0.3f);
                case CityElementIds.Forestry: return (0f, 0.3f);
                case CityElementIds.Ore: return (0f, 0.5f);
                case CityElementIds.Oil: return (0f, 0.5f);
                default: return (0f, 0f);
            }
        }
    }
}
