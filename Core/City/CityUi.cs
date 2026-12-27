// Placemaker — whole-city designer UI state (GPL-3.0).
//
// Pure JSON snapshots of the three-step flow (design → preview → build) for the React panel:
// templates + design, planning progress, the preview skeleton's element counts, and the ordered
// build progress with total / built / remaining numbers. No engine types.

using System;
using System.Collections.Generic;
using System.Linq;
using Placemaker.Core.Common;

namespace Placemaker.Core.City
{
    public sealed class CityUiInput
    {
        public bool View;
        /// <summary>"design" | "preview" | "build".</summary>
        public string Stage = "design";
        public IReadOnlyList<CityTemplate> Templates;
        public string TemplateId = "";
        public string TemplateName = "";
        public string TemplateNameKey = "";
        public string TemplateDesc = "";
        public string TemplateDescKey = "";
        public bool Modified;
        public CityDesign Design = new CityDesign();

        /// <summary>Set while the whole-map plan is being computed (preview stage).</summary>
        public double? PlanningProgress;
        public double PlanningElapsed;

        /// <summary>The planned layout for the current design (preview stage and while building).</summary>
        public CityLayout Plan;
        public double PlanSeconds;

        /// <summary>A planning / validation failure to show in the panel.</summary>
        public string ErrorKey = "";
        public object[] ErrorArgs;

        public CityProgress Build;

        /// <summary>(V11) Overlay mode: blocks coloured by service coverage instead of land use.</summary>
        public bool OverlayHeat;
    }

    public static class CityUi
    {
        public const int Protocol = 42;

        public static string StateJson(CityUiInput input) => BuildState(input).Write(false);

        public static JsonValue BuildState(CityUiInput input)
        {
            input = input ?? new CityUiInput();
            var root = JsonValue.Obj()
                .Set("protocol", Protocol)
                .Set("view", input.View)
                .Set("stage", string.IsNullOrEmpty(input.Stage) ? "design" : input.Stage)
                .Set("templates", TemplatesJson(input.Templates))
                .Set("design", DesignJson(input))
                .Set("overlayHeat", input.OverlayHeat);

            if (input.PlanningProgress.HasValue)
            {
                root.Set("planning", JsonValue.Obj()
                    .Set("progress", Round(input.PlanningProgress.Value, 3))
                    .Set("elapsedSeconds", Round(input.PlanningElapsed, 2)));
            }
            else root.Set("planning", JsonValue.Null);

            root.Set("plan", input.Plan != null ? PlanJson(input.Plan, input.PlanSeconds) : JsonValue.Null);

            if (!string.IsNullOrEmpty(input.ErrorKey))
            {
                var err = JsonValue.Obj().Set("key", input.ErrorKey);
                if (input.ErrorArgs != null && input.ErrorArgs.Length > 0)
                {
                    var a = JsonValue.Arr();
                    foreach (var x in input.ErrorArgs) AddScalar(a, x);
                    err.Set("args", a);
                }
                root.Set("error", err);
            }
            else root.Set("error", JsonValue.Null);

            root.Set("build", input.Build != null ? BuildJson(input.Build) : JsonValue.Null);
            return root;
        }

        private static JsonValue TemplatesJson(IReadOnlyList<CityTemplate> templates)
        {
            var arr = JsonValue.Arr();
            if (templates == null) return arr;
            foreach (var t in templates)
            {
                if (t == null) continue;
                arr.Add(JsonValue.Obj()
                    .Set("id", t.Id ?? "")
                    .Set("name", t.Name ?? "")
                    .Set("nameKey", t.NameKey ?? "")
                    .Set("desc", t.Desc ?? "")
                    .Set("descKey", t.DescKey ?? "")
                    .Set("trait", t.Trait ?? "")
                    .Set("builtin", t.BuiltIn));
            }
            return arr;
        }

        private static JsonValue DesignJson(CityUiInput input)
        {
            var d = (input.Design ?? new CityDesign()).Sanitize();
            var o = d.ToJson();
            o.Set("templateId", input.TemplateId ?? "")
             .Set("name", input.TemplateName ?? "")
             .Set("nameKey", input.TemplateNameKey ?? "")
             .Set("desc", input.TemplateDesc ?? "")
             .Set("descKey", input.TemplateDescKey ?? "")
             .Set("modified", input.Modified);
            return o;
        }

        public static JsonValue PlanJson(CityLayout layout, double seconds)
        {
            var st = layout?.Stats ?? new CityLayoutStats();
            var settings = layout?.Settings ?? new CityLayoutSettings();
            var design = settings.Design ?? new CityDesign();

            var summary = JsonValue.Obj()
                .Set("areaKm2", Round((layout?.Scope?.SizeMeters ?? 0) * (layout?.Scope?.SizeMeters ?? 0) / 1e6, 1))
                .Set("blocks", st.Blocks)
                .Set("reservedBlocks", st.ReservedBlocks)
                .Set("undevelopedBlocks", st.UndevelopedBlocks)
                .Set("marginM", st.EdgeMarginM)
                .Set("chunks", st.Chunks)
                .Set("roadKm", Round(st.TotalKm, 1))
                .Set("highwayKm", Round(st.HighwayKm, 1))
                .Set("arterialKm", Round(st.ArterialKm, 1))
                .Set("collectorKm", Round(st.CollectorKm, 1))
                .Set("localKm", Round(st.LocalKm, 1))
                .Set("roadItems", RoadItems(layout))
                .Set("zoneCells", st.ZoningCells)
                .Set("zoningQuads", st.ZoningQuads)
                .Set("gates", st.Gates)
                .Set("gatesAttached", st.GatesAttached)
                .Set("connected", st.Connected)
                .Set("components", st.ComponentCount)
                .Set("tunnels", st.Tunnels)
                .Set("tunnelsExtended", st.TunnelExtended)
                .Set("tunnelUnmet", st.TunnelUnmet)
                .Set("tunnelSkipped", st.TunnelSkipped)
                .Set("tunnelLengthM", Round(st.TunnelLengthM, 0))
                .Set("ramps", st.HighwayRamps)
                .Set("demandFromSim", st.DemandFromSim)
                .Set("demandRes", st.DemandRes)
                .Set("demandCom", st.DemandCom)
                .Set("demandInd", st.DemandInd)
                .Set("demandOff", st.DemandOff)
                .Set("skippedCells", st.SkippedCells)
                .Set("skippedWater", st.SkippedWater)
                .Set("skippedSteep", st.SkippedSteep)
                .Set("skippedObstacle", st.SkippedObstacle)
                .Set("skippedMargin", st.SkippedMargin)
                .Set("serviceRegions", st.UtilityRegions)
                .Set("residents", st.ServiceResidents)
                .Set("jobs", st.ServiceJobs)
                .Set("validationOverlaps", st.ValidationOverlaps)
                .Set("validationInvalid", st.ValidationInvalidShapes);

            // land use: planned zone cells per design element
            int totalCells = Math.Max(0, st.ZoningCells);
            var land = JsonValue.Arr();
            var cellMap = st.ZoneKindCells ?? new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var id in CityElementIds.LandOrder)
            {
                cellMap.TryGetValue(id, out int cells);
                land.Add(JsonValue.Obj()
                    .Set("id", id)
                    .Set("weight", CityDesign.Get(design, id))
                    .Set("cells", cells)
                    .Set("share", totalCells > 0 ? Round(cells / (double)totalCells, 3) : 0));
            }

            // services: aggregate the per-prefab lines (elementary + high school share "education")
            var agg = new Dictionary<string, (int count, double demand, double covered, double capacity, int need, int unmet, bool inRange)>(StringComparer.Ordinal);
            if (layout?.Services?.Lines != null)
                foreach (var line in layout.Services.Lines)
                {
                    string id = ServiceElementId(line.Kind);
                    if (string.IsNullOrEmpty(id)) continue;
                    if (!agg.TryGetValue(id, out var a)) a = (0, 0, 0, 0, 0, 0, true);
                    a.count += line.Count;
                    a.demand += line.Demand;
                    a.covered += line.Covered;
                    a.capacity += line.Capacity;
                    a.need += line.Need;
                    a.unmet += line.Unmet;
                    a.inRange &= line.InRange;
                    agg[id] = a;
                }
            // building breakdown by actual prefab (a higher tier falls back to a smaller building when a lot doesn't fit)
            var partsByService = new Dictionary<string, Dictionary<string, (string role, int count, int capacity, float range)>>(StringComparer.Ordinal);
            if (layout?.Services?.Buildings != null)
                foreach (var b in layout.Services.Buildings)
                {
                    string id = ServiceElementId(b.Kind);
                    if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(b.Prefab)) continue;
                    if (!partsByService.TryGetValue(id, out var m)) partsByService[id] = m = new Dictionary<string, (string, int, int, float)>(StringComparer.Ordinal);
                    if (!m.TryGetValue(b.Prefab, out var p)) p = (b.Role ?? "", 0, 0, b.Range);
                    m[b.Prefab] = (p.role, p.count + 1, p.capacity + b.Capacity, Math.Max(p.range, b.Range));
                }
            var services = JsonValue.Arr();
            var warnings = JsonValue.Arr();
            foreach (var id in CityElementIds.ServiceOrder)
            {
                if (id == CityElementIds.Policies)
                {
                    // (V11) policies have no buildings: the parts list the policy prefabs enabled by the build
                    int lvl = CityDesign.Get(design, id);
                    var pol = CityPolicies.ForLevel(lvl);
                    var polParts = JsonValue.Arr();
                    foreach (var pn in pol)
                        polParts.Add(JsonValue.Obj().Set("role", "policy").Set("prefab", pn).Set("count", 1).Set("need", 1)
                            .Set("unmet", 0).Set("capacity", 0).Set("range", 0));
                    services.Add(JsonValue.Obj()
                        .Set("id", id).Set("level", lvl).Set("count", pol.Length).Set("demand", 0).Set("covered", 0)
                        .Set("capacity", 0).Set("need", pol.Length).Set("unmet", 0).Set("inRange", true).Set("parts", polParts));
                    continue;
                }
                agg.TryGetValue(id, out var a);
                int level = CityDesign.Get(design, id);
                bool ok = a.inRange && a.unmet <= 0;
                var partsJson = JsonValue.Arr();
                if (partsByService.TryGetValue(id, out var pm))
                {
                    foreach (var kv in pm.OrderByDescending(x => x.Value.count).ThenBy(x => x.Key, StringComparer.Ordinal))
                        partsJson.Add(JsonValue.Obj()
                            .Set("role", kv.Value.role ?? "")
                            .Set("prefab", kv.Key)
                            .Set("count", kv.Value.count)
                            .Set("need", kv.Value.count)
                            .Set("unmet", 0)
                            .Set("capacity", kv.Value.capacity)
                            .Set("range", Round(kv.Value.range, 0)));
                }
                services.Add(JsonValue.Obj()
                    .Set("id", id)
                    .Set("level", level)
                    .Set("count", a.count)
                    .Set("demand", Round(a.demand, 0))
                    .Set("covered", Round(a.covered, 0))
                    .Set("capacity", Round(a.capacity, 0))
                    .Set("need", a.need)
                    .Set("unmet", a.unmet)
                    .Set("inRange", ok)
                    .Set("parts", partsJson));
                if (level > 0 && (a.unmet > 0 || !a.inRange))
                    warnings.Add(JsonValue.Obj().Set("id", "service").Set("element", id).Set("value", Math.Max(1, a.unmet)));
            }

            var u = layout?.Utilities;
            var utilities = JsonValue.Obj()
                .Set("water", UtilityJson(design.Water, st.UtilityWater, st.UtilityWaterCapacity, st.UtilityWaterDemand, u?.WaterMissing ?? 0))
                .Set("sewage", UtilityJson(design.Water, st.UtilitySewage, st.UtilitySewageCapacity, st.UtilityWaterDemand, u?.SewageMissing ?? 0))
                .Set("power", UtilityJson(design.Power, st.UtilityPower, st.UtilityPowerCapacity, st.UtilityPowerDemand, u?.PowerMissing ?? 0));
            if ((u?.WaterMissing ?? 0) > 0) warnings.Add(JsonValue.Obj().Set("id", "water").Set("value", u.WaterMissing));
            if ((u?.SewageMissing ?? 0) > 0) warnings.Add(JsonValue.Obj().Set("id", "sewage").Set("value", u.SewageMissing));
            if ((u?.PowerMissing ?? 0) > 0) warnings.Add(JsonValue.Obj().Set("id", "power").Set("value", u.PowerMissing));
            if (st.TunnelUnmet > 0) warnings.Add(JsonValue.Obj().Set("id", "tunnels").Set("value", st.TunnelUnmet));
            if (st.ValidationOverlaps > 0) warnings.Add(JsonValue.Obj().Set("id", "overlaps").Set("value", st.ValidationOverlaps));
            if (st.Gates > st.GatesAttached) warnings.Add(JsonValue.Obj().Set("id", "disconnected").Set("value", st.Gates - st.GatesAttached));

            return JsonValue.Obj()
                .Set("seconds", Round(seconds, 2))
                .Set("summary", summary)
                .Set("land", land)
                .Set("services", services)
                .Set("utilities", utilities)
                .Set("warnings", warnings);
        }

        private static JsonValue UtilityJson(int level, int count, int capacity, int demand, int missing) =>
            JsonValue.Obj()
                .Set("level", level)
                .Set("count", count)
                .Set("capacity", capacity)
                .Set("demand", demand)
                .Set("missing", missing);

        private static int RoadItems(CityLayout layout)
        {
            if (layout?.Roads == null) return 0;
            int items = 0;
            foreach (var e in layout.Roads)
                items += e.TunnelProfile != null && e.TunnelProfile.Length > 0 ? e.TunnelProfile.Length : 1;
            return items;
        }

        private static string ServiceElementId(CityServiceKind kind)
        {
            switch (kind)
            {
                case CityServiceKind.Education: return CityElementIds.Education;
                case CityServiceKind.Health: return CityElementIds.Healthcare;
                case CityServiceKind.Fire: return CityElementIds.Fire;
                case CityServiceKind.Police: return CityElementIds.Police;
                case CityServiceKind.Garbage: return CityElementIds.Garbage;
                case CityServiceKind.Deathcare: return CityElementIds.Deathcare;
                case CityServiceKind.Park: return CityElementIds.Parks;
                case CityServiceKind.Transit: return CityElementIds.Transit;
                case CityServiceKind.Telecom: return CityElementIds.Telecom;
                case CityServiceKind.Landmark: return CityElementIds.Landmarks;
                default: return "";
            }
        }

        public static JsonValue BuildJson(CityProgress p)
        {
            var stages = JsonValue.Arr();
            foreach (var s in p.Stages)
            {
                stages.Add(JsonValue.Obj()
                    .Set("id", s.Id)
                    .Set("planned", s.Planned)
                    .Set("built", s.Built)
                    .Set("failed", s.Failed)
                    .Set("skipped", s.Skipped)
                    .Set("remaining", s.Remaining)
                    .Set("status", StatusId(s.Status))
                    .Set("seconds", Round(s.Seconds, 2)));
            }
            var o = JsonValue.Obj()
                .Set("total", p.Total)
                .Set("done", p.Done)
                .Set("failed", p.Failed)
                .Set("skipped", p.Skipped)
                .Set("remaining", p.Remaining)
                .Set("percent", Round(p.Percent, 4))
                .Set("elapsedSeconds", Round(p.ElapsedSeconds, 1))
                .Set("currentId", p.CurrentId ?? "")
                .Set("currentFraction", Round(p.CurrentFraction, 3))
                .Set("outcome", p.Outcome)
                .Set("stages", stages);
            if (p.EtaSeconds.HasValue) o.Set("etaSeconds", Round(p.EtaSeconds.Value, 1));
            else o.Set("etaSeconds", JsonValue.Null);
            if (!string.IsNullOrEmpty(p.MessageKey))
            {
                var msg = JsonValue.Obj().Set("key", p.MessageKey);
                if (p.MessageArgs != null && p.MessageArgs.Length > 0)
                {
                    var a = JsonValue.Arr();
                    foreach (var x in p.MessageArgs) AddScalar(a, x);
                    msg.Set("args", a);
                }
                o.Set("message", msg);
            }
            else o.Set("message", JsonValue.Null);
            return o;
        }

        private static string StatusId(CityStageStatus s)
        {
            switch (s)
            {
                case CityStageStatus.Running: return "running";
                case CityStageStatus.Done: return "done";
                case CityStageStatus.Failed: return "failed";
                case CityStageStatus.Skipped: return "skipped";
                case CityStageStatus.Cancelled: return "cancelled";
                default: return "pending";
            }
        }

        private static void AddScalar(JsonValue arr, object x)
        {
            if (x == null) { arr.Add(JsonValue.Null); return; }
            if (x is bool b) { arr.Add(JsonValue.Bool(b)); return; }
            if (x is string s) { arr.Add(JsonValue.Str(s)); return; }
            if (x is IConvertible c) { arr.Add(JsonValue.Num(c.ToDouble(System.Globalization.CultureInfo.InvariantCulture))); return; }
            arr.Add(JsonValue.Str(Convert.ToString(x, System.Globalization.CultureInfo.InvariantCulture)));
        }

        /// <summary>Rounds for stable JSON and tests; avoids printing long float tails.</summary>
        public static double Round(double v, int digits)
        {
            if (double.IsNaN(v) || double.IsInfinity(v)) return 0;
            double m = Math.Pow(10, Math.Max(0, digits));
            return Math.Round(v * m, MidpointRounding.AwayFromZero) / m;
        }
    }
}
