// Placemaker — City mode, V11: beneficial city policies enabled by the build (GPL-3.0).
//
// The policy prefabs live in the game (Game.Prefabs.PolicyPrefab); these are their prefab names, read
// from the game's own policy list. Level 1..3 enables progressively more of them (design element "policies").

using System.Collections.Generic;

namespace Placemaker.Core.City
{
    public static class CityPolicies
    {
        public static readonly string[] Level1 = { "PreRelease Programs", "Urban Cycling Initiative", "Energy Consumption Awareness" };
        public static readonly string[] Level2 = { "Recycling", "Advanced Pollution Management" };
        public static readonly string[] Level3 = { "City Promotion", "High-Speed Highways", "Paid Outside Services" };

        public static string[] ForLevel(int level)
        {
            var list = new List<string>();
            if (level >= 1) list.AddRange(Level1);
            if (level >= 2) list.AddRange(Level2);
            if (level >= 3) list.AddRange(Level3);
            return list.ToArray();
        }

        public static int CountForLevel(int level) => ForLevel(level).Length;
    }
}
