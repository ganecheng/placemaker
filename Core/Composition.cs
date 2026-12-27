// Recipes: composable layers. A recipe is data (serialisable), so built-in types are just
// shipped recipes and player-made recipes later are just saved files.
//
//   Park                     = park
//   Park + restrooms         = park ─┬─ restrooms (add-on, same region)
//   Roads with parks         = roads ─ park (target "block")
//   Split park | plaza       = split ─┬─ park  (target "part:0")
//                                     └─ plaza (target "part:1")
//   Plaza with edge zoning   = plaza ─ edgeZoning (target "edge")
//   Park with central plaza  = park ─ plaza (target "place:plaza"; the park carves the place out
//                              because a child targets it — see AreaInput.ChildTargets)

using System;
using System.Collections.Generic;
using System.Threading;
using Unity.Mathematics;

namespace Placemaker.Core
{
    public sealed class RecipeStep
    {
        /// <summary>IAreaGenerator.Id of the layer.</summary>
        public string Layer = "";
        public SettingsBag Settings = new SettingsBag();
        /// <summary>Ids of settings the player set explicitly (Randomize must not touch them).</summary>
        public HashSet<string> Locked = new HashSet<string>(StringComparer.Ordinal);
        public uint Seed;
        /// <summary>
        /// Which regions of the parent this step runs in. "" = the parent's own region (add-ons).
        /// Otherwise a tag ("block") or an exact region key ("part:1", "block:3").
        /// </summary>
        public string Target = "";
        public bool Enabled = true;
        /// <summary>Markers placed by the player for this step (entrances, access points, split lines…).</summary>
        public List<EdgeMarker> Markers = new List<EdgeMarker>();
        public List<RecipeStep> Children = new List<RecipeStep>();
        /// <summary>
        /// Per-region replacement: region key → step that runs there instead of the matching child.
        /// Lets the player turn "block:3" of a road grid into a plaza while other blocks stay parks.
        /// </summary>
        public Dictionary<string, RecipeStep> RegionOverrides = new Dictionary<string, RecipeStep>(StringComparer.Ordinal);

        public RecipeStep Clone()
        {
            var c = new RecipeStep
            {
                Layer = Layer, Settings = Settings.Clone(), Seed = Seed, Target = Target, Enabled = Enabled,
                Locked = new HashSet<string>(Locked, StringComparer.Ordinal),
                Markers = new List<EdgeMarker>(Markers),
            };
            foreach (var ch in Children) c.Children.Add(ch.Clone());
            foreach (var kv in RegionOverrides) c.RegionOverrides[kv.Key] = kv.Value.Clone();
            return c;
        }
    }

    public sealed class Recipe
    {
        /// <summary>Stable id for shipped recipes ("park", "roads-with-parks"); a GUID for player recipes.</summary>
        public string Id = "";
        public string NameKey = "";
        /// <summary>Player-facing name for player recipes (NameKey empty).</summary>
        public string Name = "";
        public string Icon = "";
        public int FormatVersion = 1;
        public RecipeStep Root = new RecipeStep();

        public Recipe Clone() => new Recipe { Id = Id, NameKey = NameKey, Name = Name, Icon = Icon, FormatVersion = FormatVersion, Root = Root.Clone() };
    }

    /// <summary>Result of running a recipe: one AreaPlan per executed step × region.</summary>
    public sealed class ComposedPlan
    {
        public List<AreaPlan> Layers = new List<AreaPlan>();
        public List<PlanIssue> Issues = new List<PlanIssue>();
        /// <summary>
        /// Set by Build/Declutter once the objects were fitted with real footprints (runs once per plan,
        /// right after automatic assets are resolved; preview, price and build then agree).
        /// </summary>
        public bool Decluttered;
        /// <summary>
        /// (s15) Existing building lots / footprints nothing planned may touch (Build/SiteSafety). Set by
        /// Compose from the site; Declutter re-checks objects against it after nudging them.
        /// </summary>
        public List<float2[]> Protected = new List<float2[]>();
        /// <summary>
        /// (s59) Existing city roads/paths around the site (captured, ground level, full width with sidewalks). Set by Compose
        /// (SiteSafety.Apply); Declutter keeps objects off them so the game finds nothing of ours on a street or sidewalk.
        /// </summary>
        public List<NearbyNet> ExistingNets = new List<NearbyNet>();
        /// <summary>
        /// (s19) Land the build occupies as one place (CCW rings): the region of every top-most non-loose fill/split
        /// step. Road grids (loose) have none. Build/ZoneGuard blocks the road zone cells on it outside the zoning.
        /// </summary>
        public List<float2[]> Footprints = new List<float2[]>();
        /// <summary>(s19) Rings of the zone-blocking lots (physical lot areas, see Build/ZoneGuard). Set by Compose.</summary>
        public List<float2[]> ZoneBlockers = new List<float2[]>();
        /// <summary>
        /// (core) Kerb strips: thin zone-blocking lots inside the first row of the CITY streets' zone blocks along the build, built
        /// right after Apply and before the zoning refresh, so the city's older blocks lose every column that reaches into the build
        /// and the build's own lanes zone its shop plots (docs/teardown/08 §4.3). Set by ZoneGuard.Apply.
        /// </summary>
        public List<float2[]> KerbBlockers = new List<float2[]>();
        /// <summary>(s19) Zone cells of existing roads the build zones or blocks (preview). Set by Compose.</summary>
        public List<Build.ZoneCellMark> ZoneCells = new List<Build.ZoneCellMark>();
        /// <summary>(s26) The cutout quads before snapping (ZoneGuard.Refresh re-snaps them to the live blocks after Apply).</summary>
        public List<Build.ZoneQuad> ZoneQuads = new List<Build.ZoneQuad>();

        public bool HasErrors
        {
            get
            {
                foreach (var i in Issues) if (i.Severity == IssueSeverity.Error) return true;
                foreach (var l in Layers) if (l.HasErrors) return true;
                return false;
            }
        }

        /// <summary>Stats summed across layers by (key, unit), in first-seen order.</summary>
        public List<PlanStat> MergedStats()
        {
            var order = new List<(string, string)>();
            var sums = new Dictionary<(string, string), double>();
            foreach (var l in Layers)
                foreach (var s in l.Stats)
                {
                    var k = (s.Key, s.Unit ?? "");
                    if (!sums.ContainsKey(k)) { sums[k] = 0; order.Add(k); }
                    sums[k] += s.Value;
                }
            var r = new List<PlanStat>(order.Count);
            foreach (var k in order) r.Add(new PlanStat(k.Item1, sums[k], k.Item2));
            return r;
        }

        public IEnumerable<PlanIssue> AllIssues()
        {
            foreach (var i in Issues) yield return i;
            foreach (var l in Layers) foreach (var i in l.Issues) yield return i;
        }
    }

    /// <summary>Bezier and default-width helpers shared by the city planner and the build engine.</summary>
    public static class Composer
    {
        public static float DefaultHalfWidth(NetRole role)
        {
            switch (role)
            {
                case NetRole.Avenue: return 14f;
                case NetRole.Street: case NetRole.PerimeterRoad: case NetRole.Roundabout: return 8f;
                case NetRole.CulDeSac: return 6f;
                case NetRole.DriveAisle: case NetRole.DriveConnector: case NetRole.Alley: return 3.5f;
                case NetRole.PathwayWide: return 4f;
                case NetRole.Pathway: return 1.5f;
                case NetRole.Fence: return 0.3f;
                default: return 2f;
            }
        }

        public static float DefaultRadius(ObjectRole role)
        {
            switch (role)
            {
                case ObjectRole.Tree: return 2.5f;
                case ObjectRole.Bush: return 1f;
                case ObjectRole.Centerpiece: return 6f;
                default: return 1f;
            }
        }

        public static float3 Bezier(float3 a, float3 b, float3 c, float3 d, float t)
        {
            float u = 1 - t;
            return u * u * u * a + 3 * u * u * t * b + 3 * u * t * t * c + t * t * t * d;
        }
    }

    /// <summary>Deterministic seed helpers (no System.Random state shared across threads).</summary>
    public static class Seeds
    {
        /// <summary>FNV-1a 32-bit — stable across runtimes (unlike string.GetHashCode).</summary>
        public static uint Hash(string s)
        {
            unchecked
            {
                uint h = 2166136261;
                foreach (char c in s) { h ^= c; h *= 16777619; }
                return h;
            }
        }

        /// <summary>Mix two values into an independent stream seed (splitmix-style finaliser).</summary>
        public static uint Mix(uint a, uint b)
        {
            unchecked
            {
                uint x = a * 0x9E3779B1u ^ (b + 0x7F4A7C15u + (a << 6) + (a >> 2));
                x ^= x >> 16; x *= 0x85EBCA6Bu; x ^= x >> 13; x *= 0xC2B2AE35u; x ^= x >> 16;
                return x == 0 ? 1u : x;
            }
        }

        public static uint Mix(uint a, string salt) => Mix(a, Hash(salt));

        public static Unity.Mathematics.Random Rng(uint seed, string salt) => new Unity.Mathematics.Random(Mix(seed, salt));
    }

    /// <summary>
    /// Price estimate from the catalog's AssetInfo. Units: objects per item, nets per metre,
    /// surfaces/areas per m². Pure, so the UI summary and tests agree.
    /// </summary>
    public static class Pricing
    {
        public struct Estimate { public double Cost; public double Upkeep; }

        public static Estimate Of(ComposedPlan plan, Dictionary<string, AssetInfo> assets)
        {
            var e = new Estimate();
            foreach (var l in plan.Layers)
            {
                foreach (var o in l.Objects) Add(ref e, assets, o.Asset.Id, 1);
                foreach (var n in l.Nets) Add(ref e, assets, n.Asset.Id, BillableNetLength(CurveLength(n)));
                foreach (var s in l.Surfaces) Add(ref e, assets, s.Asset.Id, PolygonArea(s.Ring));
                foreach (var a in l.Areas) Add(ref e, assets, a.Asset.Id, PolygonArea(a.Ring));
            }
            return e;
        }

        private static void Add(ref Estimate e, Dictionary<string, AssetInfo> assets, string id, double qty)
        {
            if (string.IsNullOrEmpty(id) || assets == null || !assets.TryGetValue(id, out var info)) return;
            e.Cost += info.Cost * qty;
            e.Upkeep += info.Upkeep * qty;
        }

        /// <summary>
        /// The game charges nets per (rounded) 8 m cell: NetUtils.GetConstructionCost =
        /// max(1, round(length / 8)) × composition cost (decompiled, CS2 1.6.2). AssetInfo.Cost is per
        /// metre (= cost per cell / 8), so the billable length is whole cells × 8.
        /// </summary>
        public static double BillableNetLength(double length) => Math.Max(1.0, Math.Round(length / 8.0)) * 8.0;

        public static double CurveLength(PlannedNet n)
        {
            double len = 0; float3 prev = n.A;
            for (int i = 1; i <= 8; i++) { var p = Composer.Bezier(n.A, n.B, n.C, n.D, i / 8f); len += math.distance(prev, p); prev = p; }
            return len;
        }

        public static double PolygonArea(float3[] ring)
        {
            double a = 0;
            for (int i = 0, j = ring.Length - 1; i < ring.Length; j = i++)
                a += (double)ring[j].x * ring[i].z - (double)ring[i].x * ring[j].z;
            return Math.Abs(a) * 0.5;
        }
    }
}
