// Placemaker — whole-city design: game elements the player sets at city scale (GPL-3.0).
//
// Pure data: land-use weights (relative shares of the zoned blocks), levels of the city
// services and utilities, road density and city density, seed and border margin. The
// designer UI edits a CityDesign; templates fill it; the planner reads it. No engine types.

using System;
using System.Collections.Generic;
using Placemaker.Core.Common;

namespace Placemaker.Core.City
{
    /// <summary>Element ids shared by the core, the planner and the UI.</summary>
    public static class CityElementIds
    {
        // Land use (weights, relative shares)
        public const string ResidentialLow = "residentialLow";
        public const string ResidentialMedium = "residentialMedium";
        public const string ResidentialHigh = "residentialHigh";
        public const string Commercial = "commercial";
        public const string Industrial = "industrial";
        public const string Office = "office";
        public const string Agriculture = "agriculture";
        public const string Forestry = "forestry";
        public const string Ore = "ore";
        public const string Oil = "oil";

        // Service levels 0..3 (0 = not planned, 1 = basic, 2 = standard, 3 = premium)
        public const string Education = "education";
        public const string Healthcare = "healthcare";
        public const string Fire = "fire";
        public const string Police = "police";
        public const string Garbage = "garbage";
        public const string Deathcare = "deathcare";
        public const string Parks = "parks";
        /// <summary>(V11) Public transport: bus / subway / train stations, harbour and airport.</summary>
        public const string Transit = "transit";
        /// <summary>(V11) Telecom network (cell towers).</summary>
        public const string Telecom = "telecom";
        /// <summary>(V11) Landmark buildings (observation tower, bell tower, grand plaza).</summary>
        public const string Landmarks = "landmarks";
        /// <summary>(V11) City policies enabled after the build (no buildings of their own).</summary>
        public const string Policies = "policies";
        /// <summary>(V11) Terrain pad levelling for facility lots (0 = off, 1 = on).</summary>
        public const string Terraform = "terraform";

        // Utility levels 1..3 (capacity margin 0 % / 25 % / 50 % over demand)
        public const string Water = "water";
        public const string Power = "power";

        public static readonly string[] LandOrder =
        {
            ResidentialLow, ResidentialMedium, ResidentialHigh, Commercial, Industrial, Office,
            Agriculture, Forestry, Ore, Oil,
        };

        public static readonly string[] ServiceOrder =
        {
            Education, Healthcare, Fire, Police, Garbage, Deathcare, Parks, Transit, Telecom, Landmarks, Policies,
        };

        public static readonly string[] UtilityOrder = { Water, Power };

        public static readonly string[] All = BuildAll();

        private static string[] BuildAll()
        {
            var a = new List<string>();
            a.AddRange(LandOrder);
            a.AddRange(ServiceOrder);
            a.AddRange(UtilityOrder);
            return a.ToArray();
        }
    }

    /// <summary>One editable element of the city design.</summary>
    public sealed class CityElementDef
    {
        public string Id = "";
        /// <summary>"land", "service" or "utility".</summary>
        public string Group = "";
        public int Min, Max, Default;
    }

    /// <summary>The whole-city design the player composes (or a template fills).</summary>
    public sealed class CityDesign
    {
        public int Seed = 1;
        /// <summary>Border margin in metres reserved as unbuilt land; 0 = none.</summary>
        public int EdgeMarginM = 800;
        /// <summary>Road density: 1 = sparse, 2 = standard, 3 = dense.</summary>
        public int Roads = 2;
        /// <summary>City density: 1 = low, 2 = balanced, 3 = high.</summary>
        public int Density = 2;

        // Land-use weights (relative; normalised over their sum when planning).
        public int ResidentialLow = 10;
        public int ResidentialMedium = 20;
        public int ResidentialHigh = 12;
        public int Commercial = 18;
        public int Industrial = 10;
        public int Office = 10;
        public int Agriculture = 8;
        public int Forestry = 8;
        public int Ore = 2;
        public int Oil = 2;

        // Service levels 0..3.
        public int Education = 2;
        public int Healthcare = 2;
        public int Fire = 2;
        public int Police = 2;
        public int Garbage = 2;
        public int Deathcare = 2;
        public int Parks = 2;
        // (V11) new service-like elements (0 = not planned, 1..3 = level; templates turn them on).
        public int Transit = 0;
        public int Telecom = 0;
        public int Landmarks = 0;
        public int Policies = 0;
        /// <summary>(V11) 1 = flatten terrain pads under planned facility lots during the build.</summary>
        public int Terraform = 0;

        // Utility levels 1..3 (capacity margin).
        public int Water = 2;
        public int Power = 2;

        public CityDesign Clone() => (CityDesign)MemberwiseClone();

        /// <summary>Clamps every value into its range; keeps the design always plannable.</summary>
        public CityDesign Sanitize()
        {
            Seed = Clamp(Seed, 0, 999999);
            EdgeMarginM = Clamp(EdgeMarginM, 0, 2000);
            Roads = Clamp(Roads, 1, 3);
            Density = Clamp(Density, 1, 3);
            ResidentialLow = Clamp(ResidentialLow, 0, 100);
            ResidentialMedium = Clamp(ResidentialMedium, 0, 100);
            ResidentialHigh = Clamp(ResidentialHigh, 0, 100);
            Commercial = Clamp(Commercial, 0, 100);
            Industrial = Clamp(Industrial, 0, 100);
            Office = Clamp(Office, 0, 100);
            Agriculture = Clamp(Agriculture, 0, 100);
            Forestry = Clamp(Forestry, 0, 100);
            Ore = Clamp(Ore, 0, 100);
            Oil = Clamp(Oil, 0, 100);
            Education = Clamp(Education, 0, 3);
            Healthcare = Clamp(Healthcare, 0, 3);
            Fire = Clamp(Fire, 0, 3);
            Police = Clamp(Police, 0, 3);
            Garbage = Clamp(Garbage, 0, 3);
            Deathcare = Clamp(Deathcare, 0, 3);
            Parks = Clamp(Parks, 0, 3);
            Transit = Clamp(Transit, 0, 3);
            Telecom = Clamp(Telecom, 0, 3);
            Landmarks = Clamp(Landmarks, 0, 3);
            Policies = Clamp(Policies, 0, 3);
            Terraform = Clamp(Terraform, 0, 1);
            Water = Clamp(Water, 1, 3);
            Power = Clamp(Power, 1, 3);
            return this;
        }

        public static CityElementDef[] Elements()
        {
            var list = new List<CityElementDef>();
            foreach (var id in CityElementIds.LandOrder)
                list.Add(new CityElementDef { Id = id, Group = "land", Min = 0, Max = 40, Default = Get(new CityDesign(), id) });
            foreach (var id in CityElementIds.ServiceOrder)
                list.Add(new CityElementDef { Id = id, Group = "service", Min = 0, Max = 3, Default = Get(new CityDesign(), id) });
            foreach (var id in CityElementIds.UtilityOrder)
                list.Add(new CityElementDef { Id = id, Group = "utility", Min = 1, Max = 3, Default = Get(new CityDesign(), id) });
            return list.ToArray();
        }

        public static int Get(CityDesign d, string id)
        {
            if (d == null) return 0;
            switch (id)
            {
                case CityElementIds.ResidentialLow: return d.ResidentialLow;
                case CityElementIds.ResidentialMedium: return d.ResidentialMedium;
                case CityElementIds.ResidentialHigh: return d.ResidentialHigh;
                case CityElementIds.Commercial: return d.Commercial;
                case CityElementIds.Industrial: return d.Industrial;
                case CityElementIds.Office: return d.Office;
                case CityElementIds.Agriculture: return d.Agriculture;
                case CityElementIds.Forestry: return d.Forestry;
                case CityElementIds.Ore: return d.Ore;
                case CityElementIds.Oil: return d.Oil;
                case CityElementIds.Education: return d.Education;
                case CityElementIds.Healthcare: return d.Healthcare;
                case CityElementIds.Fire: return d.Fire;
                case CityElementIds.Police: return d.Police;
                case CityElementIds.Garbage: return d.Garbage;
                case CityElementIds.Deathcare: return d.Deathcare;
                case CityElementIds.Parks: return d.Parks;
                case CityElementIds.Transit: return d.Transit;
                case CityElementIds.Telecom: return d.Telecom;
                case CityElementIds.Landmarks: return d.Landmarks;
                case CityElementIds.Policies: return d.Policies;
                case CityElementIds.Terraform: return d.Terraform;
                case CityElementIds.Water: return d.Water;
                case CityElementIds.Power: return d.Power;
                default: return 0;
            }
        }

        public static void Set(CityDesign d, string id, int value)
        {
            if (d == null) return;
            switch (id)
            {
                case CityElementIds.ResidentialLow: d.ResidentialLow = value; break;
                case CityElementIds.ResidentialMedium: d.ResidentialMedium = value; break;
                case CityElementIds.ResidentialHigh: d.ResidentialHigh = value; break;
                case CityElementIds.Commercial: d.Commercial = value; break;
                case CityElementIds.Industrial: d.Industrial = value; break;
                case CityElementIds.Office: d.Office = value; break;
                case CityElementIds.Agriculture: d.Agriculture = value; break;
                case CityElementIds.Forestry: d.Forestry = value; break;
                case CityElementIds.Ore: d.Ore = value; break;
                case CityElementIds.Oil: d.Oil = value; break;
                case CityElementIds.Education: d.Education = value; break;
                case CityElementIds.Healthcare: d.Healthcare = value; break;
                case CityElementIds.Fire: d.Fire = value; break;
                case CityElementIds.Police: d.Police = value; break;
                case CityElementIds.Garbage: d.Garbage = value; break;
                case CityElementIds.Deathcare: d.Deathcare = value; break;
                case CityElementIds.Parks: d.Parks = value; break;
                case CityElementIds.Transit: d.Transit = value; break;
                case CityElementIds.Telecom: d.Telecom = value; break;
                case CityElementIds.Landmarks: d.Landmarks = value; break;
                case CityElementIds.Policies: d.Policies = value; break;
                case CityElementIds.Terraform: d.Terraform = value; break;
                case CityElementIds.Water: d.Water = value; break;
                case CityElementIds.Power: d.Power = value; break;
            }
        }

        public int LandWeightTotal =>
            Math.Max(0, ResidentialLow) + Math.Max(0, ResidentialMedium) + Math.Max(0, ResidentialHigh) +
            Math.Max(0, Commercial) + Math.Max(0, Industrial) + Math.Max(0, Office) +
            Math.Max(0, Agriculture) + Math.Max(0, Forestry) + Math.Max(0, Ore) + Math.Max(0, Oil);

        /// <summary>Normalised share (0..1) of one land-use element; falls back to the default mix when all weights are 0.</summary>
        public double LandShare(string elementId)
        {
            int total = LandWeightTotal;
            if (total <= 0)
            {
                var d = new CityDesign();
                int defTotal = d.LandWeightTotal;
                return defTotal > 0 ? Get(d, elementId) / (double)defTotal : 0;
            }
            return Get(this, elementId) / (double)total;
        }

        /// <summary>Demand scale of a service level: 0 = not planned, then 1.0 / 1.25 / 1.6.</summary>
        public static float ServiceScale(int level) => level <= 0 ? 0f : level == 1 ? 1.0f : level == 2 ? 1.25f : 1.6f;

        public static float UtilityMargin(int level) => level <= 1 ? 1.0f : level == 2 ? 1.25f : 1.5f;

        public float ServiceScale(string elementId)
        {
            switch (elementId)
            {
                case CityElementIds.Education: return ServiceScale(Education);
                case CityElementIds.Healthcare: return ServiceScale(Healthcare);
                case CityElementIds.Fire: return ServiceScale(Fire);
                case CityElementIds.Police: return ServiceScale(Police);
                case CityElementIds.Garbage: return ServiceScale(Garbage);
                case CityElementIds.Deathcare: return ServiceScale(Deathcare);
                case CityElementIds.Parks: return ServiceScale(Parks);
                case CityElementIds.Transit: return ServiceScale(Transit);
                case CityElementIds.Telecom: return ServiceScale(Telecom);
                case CityElementIds.Landmarks: return ServiceScale(Landmarks);
                case CityElementIds.Policies: return ServiceScale(Policies);
                default: return 0f;
            }
        }

        public float UtilityCapacityMargin => UtilityMargin(Water);

        // ── JSON ─────────────────────────────────────────────────────────────────

        public JsonValue ToJson()
        {
            return JsonValue.Obj()
                .Set("seed", Seed)
                .Set("edgeMarginM", EdgeMarginM)
                .Set("roads", Roads)
                .Set("density", Density)
                .Set(CityElementIds.ResidentialLow, ResidentialLow)
                .Set(CityElementIds.ResidentialMedium, ResidentialMedium)
                .Set(CityElementIds.ResidentialHigh, ResidentialHigh)
                .Set(CityElementIds.Commercial, Commercial)
                .Set(CityElementIds.Industrial, Industrial)
                .Set(CityElementIds.Office, Office)
                .Set(CityElementIds.Agriculture, Agriculture)
                .Set(CityElementIds.Forestry, Forestry)
                .Set(CityElementIds.Ore, Ore)
                .Set(CityElementIds.Oil, Oil)
                .Set(CityElementIds.Education, Education)
                .Set(CityElementIds.Healthcare, Healthcare)
                .Set(CityElementIds.Fire, Fire)
                .Set(CityElementIds.Police, Police)
                .Set(CityElementIds.Garbage, Garbage)
                .Set(CityElementIds.Deathcare, Deathcare)
                .Set(CityElementIds.Parks, Parks)
                .Set(CityElementIds.Transit, Transit)
                .Set(CityElementIds.Telecom, Telecom)
                .Set(CityElementIds.Landmarks, Landmarks)
                .Set(CityElementIds.Policies, Policies)
                .Set(CityElementIds.Terraform, Terraform)
                .Set(CityElementIds.Water, Water)
                .Set(CityElementIds.Power, Power);
        }

        /// <summary>Reads a design JSON; missing/invalid fields keep the values of <paramref name="basis"/> (or a default design).</summary>
        public static CityDesign FromJson(JsonValue o, CityDesign basis = null)
        {
            var d = (basis?.Clone() ?? new CityDesign());
            if (o == null || !o.IsObject) return d;
            int Int(string key, int fallback) => o.Has(key) && o[key].Kind == JsonKind.Number ? (int)Math.Round(o[key].AsNumber(fallback)) : fallback;
            d.Seed = Int("seed", d.Seed);
            d.EdgeMarginM = Int("edgeMarginM", d.EdgeMarginM);
            d.Roads = Int("roads", d.Roads);
            d.Density = Int("density", d.Density);
            d.ResidentialLow = Int(CityElementIds.ResidentialLow, d.ResidentialLow);
            d.ResidentialMedium = Int(CityElementIds.ResidentialMedium, d.ResidentialMedium);
            d.ResidentialHigh = Int(CityElementIds.ResidentialHigh, d.ResidentialHigh);
            d.Commercial = Int(CityElementIds.Commercial, d.Commercial);
            d.Industrial = Int(CityElementIds.Industrial, d.Industrial);
            d.Office = Int(CityElementIds.Office, d.Office);
            d.Agriculture = Int(CityElementIds.Agriculture, d.Agriculture);
            d.Forestry = Int(CityElementIds.Forestry, d.Forestry);
            d.Ore = Int(CityElementIds.Ore, d.Ore);
            d.Oil = Int(CityElementIds.Oil, d.Oil);
            d.Education = Int(CityElementIds.Education, d.Education);
            d.Healthcare = Int(CityElementIds.Healthcare, d.Healthcare);
            d.Fire = Int(CityElementIds.Fire, d.Fire);
            d.Police = Int(CityElementIds.Police, d.Police);
            d.Garbage = Int(CityElementIds.Garbage, d.Garbage);
            d.Deathcare = Int(CityElementIds.Deathcare, d.Deathcare);
            d.Parks = Int(CityElementIds.Parks, d.Parks);
            d.Transit = Int(CityElementIds.Transit, d.Transit);
            d.Telecom = Int(CityElementIds.Telecom, d.Telecom);
            d.Landmarks = Int(CityElementIds.Landmarks, d.Landmarks);
            d.Policies = Int(CityElementIds.Policies, d.Policies);
            d.Terraform = Int(CityElementIds.Terraform, d.Terraform);
            d.Water = Int(CityElementIds.Water, d.Water);
            d.Power = Int(CityElementIds.Power, d.Power);
            return d.Sanitize();
        }

        public static bool TryParse(string json, out CityDesign design, out string error)
        {
            design = null;
            error = "";
            if (string.IsNullOrWhiteSpace(json)) { error = "empty design"; return false; }
            if (!JsonValue.TryParse(json, out var v, out error)) return false;
            design = FromJson(v);
            return true;
        }

        private static int Clamp(int v, int lo, int hi) => v < lo ? lo : v > hi ? hi : v;
    }

    /// <summary>Built-in and player-saved city design templates.</summary>
    public sealed class CityTemplate
    {
        public string Id = "";
        /// <summary>Display name; for built-in templates <see cref="NameKey"/> is localised instead.</summary>
        public string Name = "";
        public string NameKey = "";
        public string Desc = "";
        public string DescKey = "";
        /// <summary>Short trait id used by the UI for the template badge ("tech", "industry", …).</summary>
        public string Trait = "";
        public bool BuiltIn;
        public CityDesign Design = new CityDesign();
    }

    public static class CityTemplates
    {
        public const string TechShenzhen = "tech-shenzhen";
        public const string IndustrySuzhou = "industry-suzhou";
        public const string TourismSanya = "tourism-sanya";
        public const string AgriXinyang = "agri-xinyang";
        public const string TransitZhengzhou = "transit-zhengzhou";
        public const string WaterWuhan = "water-wuhan";
        public const string PortShanghai = "port-shanghai";

        public const string CustomPrefix = "custom-";

        public static List<CityTemplate> BuiltIn() => new List<CityTemplate>
        {
            Make(TechShenzhen, "tech", "Tech city · Shenzhen", "Offices and higher education first; a dense, high-rise core with strong power and water.",
                D(101, 3, 3, 800, 4, 14, 22, 16, 8, 28, 4, 4, 0, 0, 3, 3, 2, 2, 2, 2, 2, 3, 3, 3, 3, 2, 3, 1)),
            Make(IndustrySuzhou, "industry", "Industrial city · Suzhou", "Large manufacturing and mining belts with full power, water and garbage services.",
                D(202, 3, 2, 800, 4, 12, 8, 12, 36, 8, 4, 4, 6, 6, 2, 2, 3, 2, 3, 2, 1, 3, 3, 2, 2, 1, 2, 1)),
            Make(TourismSanya, "tourism", "Tourism city · Sanya", "Coastal shops, hotels and many parks; light industry, much forest and clean water.",
                D(303, 2, 2, 800, 10, 18, 8, 30, 2, 4, 6, 22, 0, 0, 2, 2, 2, 2, 2, 2, 3, 3, 2, 2, 2, 3, 2, 0)),
            Make(AgriXinyang, "agri", "Agricultural eco city · Xinyang", "Farms, forestry and low-rise homes across a green, low-density landscape.",
                D(404, 1, 1, 800, 22, 8, 0, 6, 2, 0, 38, 22, 0, 2, 2, 1, 1, 1, 2, 1, 3, 2, 2, 1, 1, 1, 1, 0)),
            Make(TransitZhengzhou, "transit", "Transport hub city · Zhengzhou", "Dense roads and shops, a large rail-like logistics industry and strong public safety.",
                D(505, 3, 3, 800, 4, 18, 14, 26, 12, 12, 8, 2, 2, 2, 2, 2, 2, 3, 2, 2, 1, 3, 3, 3, 2, 1, 3, 1)),
            Make(WaterWuhan, "water", "Water city · Wuhan", "A dense river-city mix of flats, shops and offices with ample water, sewage and education.",
                D(606, 2, 2, 800, 4, 20, 18, 24, 8, 12, 6, 6, 0, 2, 3, 2, 2, 2, 2, 2, 2, 3, 2, 2, 2, 2, 2, 1)),
            Make(PortShanghai, "port", "Port city · Shanghai", "A very dense core of shops, offices and high-rises with a working industrial waterfront.",
                D(707, 3, 3, 800, 2, 12, 24, 28, 12, 18, 0, 2, 0, 2, 3, 3, 2, 2, 3, 2, 2, 3, 3, 3, 3, 3, 3, 1)),
        };

        public static CityTemplate Find(string id)
        {
            foreach (var t in BuiltIn())
                if (t.Id == id) return t;
            return null;
        }

        public static CityTemplate MakeCustom(string id, string name, CityDesign design)
        {
            string clean = CleanName(name);
            if (string.IsNullOrEmpty(id) || !id.StartsWith(CustomPrefix, StringComparison.Ordinal))
                id = NewCustomId();
            return new CityTemplate
            {
                Id = id,
                Name = clean,
                Trait = "custom",
                BuiltIn = false,
                Design = (design?.Clone() ?? new CityDesign()).Sanitize(),
            };
        }

        public static string NewCustomId() => CustomPrefix + Guid.NewGuid().ToString("N").Substring(0, 10);

        public static string CleanName(string name)
        {
            var s = (name ?? "").Trim();
            while (s.Contains("  ")) s = s.Replace("  ", " ");
            if (s.Length > 40) s = s.Substring(0, 40).Trim();
            return s;
        }

        // ── custom template persistence (JSON array in ModsData/Placemaker/templates.json) ──

        public static JsonValue CustomToJson(IEnumerable<CityTemplate> custom)
        {
            var arr = JsonValue.Arr();
            if (custom != null)
                foreach (var t in custom)
                {
                    if (t == null || string.IsNullOrEmpty(t.Name)) continue;
                    arr.Add(JsonValue.Obj()
                        .Set("id", t.Id)
                        .Set("name", t.Name)
                        .Set("design", t.Design.ToJson()));
                }
            return JsonValue.Obj().Set("version", 1).Set("templates", arr);
        }

        public static List<CityTemplate> ParseCustom(JsonValue root)
        {
            var list = new List<CityTemplate>();
            if (root == null) return list;
            var arr = root.IsArray ? root : root["templates"];
            if (arr == null || !arr.IsArray) return list;
            var ids = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in arr.Items)
            {
                if (item == null || !item.IsObject) continue;
                string name = CleanName(item["name"].AsString(""));
                if (string.IsNullOrEmpty(name)) continue;
                string id = item["id"].AsString("");
                if (string.IsNullOrEmpty(id) || !id.StartsWith(CustomPrefix, StringComparison.Ordinal) || !ids.Add(id))
                {
                    id = NewCustomId();
                    ids.Add(id);
                }
                var design = CityDesign.FromJson(item["design"]);
                list.Add(MakeCustom(id, name, design));
            }
            return list;
        }

        private static CityTemplate Make(string id, string trait, string name, string desc, CityDesign design) => new CityTemplate
        {
            Id = id,
            Trait = trait,
            Name = name,
            NameKey = "Placemaker.UI.Template." + id + ".Name",
            Desc = desc,
            DescKey = "Placemaker.UI.Template." + id + ".Desc",
            BuiltIn = true,
            Design = design.Sanitize(),
        };

        private static CityDesign D(int seed, int roads, int density, int edgeMargin,
            int resLow, int resMed, int resHigh, int commercial, int industrial, int office, int agriculture, int forestry, int ore, int oil,
            int education, int healthcare, int fire, int police, int garbage, int deathcare, int parks, int water, int power,
            int transit = 2, int telecom = 2, int landmarks = 1, int policies = 2, int terraform = 0) =>
            new CityDesign
            {
                Seed = seed,
                Roads = roads,
                Density = density,
                EdgeMarginM = edgeMargin,
                ResidentialLow = resLow,
                ResidentialMedium = resMed,
                ResidentialHigh = resHigh,
                Commercial = commercial,
                Industrial = industrial,
                Office = office,
                Agriculture = agriculture,
                Forestry = forestry,
                Ore = ore,
                Oil = oil,
                Education = education,
                Healthcare = healthcare,
                Fire = fire,
                Police = police,
                Garbage = garbage,
                Deathcare = deathcare,
                Parks = parks,
                Transit = transit,
                Telecom = telecom,
                Landmarks = landmarks,
                Policies = policies,
                Terraform = terraform,
                Water = water,
                Power = power,
            };
    }
}
