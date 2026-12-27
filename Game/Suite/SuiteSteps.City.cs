// Game runner: whole-city designer steps (GPL-3.0).
//
// Actions (use {"do":"city","action":"..."}):
//   open | close | template id | design fields | saveTemplate name | deleteTemplate id |
//   preview | previewwait | plancancel | build | buildwait | cancel | back | read
//
// previewwait / buildwait sample the same state JSON the panel binds to and check the progress
// invariants (monotonic percent, total = built + failed + skipped + remaining, paused while
// building); they never judge whether the city looks right — the logs and pictures show that.

using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;
using Placemaker.Core;
using Placemaker.Core.City;
using Placemaker.Core.Common;
using Placemaker.Game.City;
using Game.Prefabs;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine;

namespace Placemaker.Game.Suite
{
    public sealed partial class SuiteRunner
    {
        private sealed class CityFrameMeter
        {
            private readonly List<double> _ms = new List<double>();
            private double _sum;
            public int Frames => _ms.Count;
            public double MaxMs { get; private set; }
            public int Over16 { get; private set; }
            public int Over50 { get; private set; }
            public double ManagedStartMb { get; }
            public double ManagedPeakMb { get; private set; }
            public double ReservedPeakMb { get; private set; }

            private static double Mb(long bytes) => Math.Round(bytes / 1048576.0, 1);
            private static long ReservedBytes()
            {
                try { return UnityEngine.Profiling.Profiler.GetTotalReservedMemoryLong(); }
                catch (Exception) { return 0; }
            }

            public CityFrameMeter()
            {
                ManagedStartMb = Mb(GC.GetTotalMemory(false));
                ManagedPeakMb = ManagedStartMb;
                ReservedPeakMb = Mb(ReservedBytes());
            }

            public void Frame(double ms)
            {
                if (ms <= 0 || double.IsNaN(ms) || double.IsInfinity(ms)) return;
                _ms.Add(ms);
                _sum += ms;
                if (ms > MaxMs) MaxMs = ms;
                if (ms > 16.67) Over16++;
                if (ms > 50.0) Over50++;
            }

            public void Memory()
            {
                double m = Mb(GC.GetTotalMemory(false));
                if (m > ManagedPeakMb) ManagedPeakMb = m;
                double r = Mb(ReservedBytes());
                if (r > ReservedPeakMb) ReservedPeakMb = r;
            }

            public JObject FramesJson()
            {
                int n = _ms.Count;
                double p95 = 0;
                if (n > 0)
                {
                    var arr = _ms.ToArray();
                    Array.Sort(arr);
                    p95 = arr[Math.Min(n - 1, (int)Math.Floor((n - 1) * 0.95))];
                }
                return new JObject
                {
                    ["frames"] = n,
                    ["maxMs"] = Math.Round(MaxMs, 2),
                    ["avgMs"] = n > 0 ? Math.Round(_sum / n, 2) : 0,
                    ["p95Ms"] = Math.Round(p95, 2),
                    ["over16"] = Over16,
                    ["over50"] = Over50,
                };
            }

            public JObject MemoryJson() => new JObject
            {
                ["managedStartMb"] = ManagedStartMb,
                ["managedEndMb"] = Mb(GC.GetTotalMemory(false)),
                ["managedPeakMb"] = ManagedPeakMb,
                ["reservedPeakMb"] = ReservedPeakMb,
            };
        }

        private CityDirectorSystem _cityDir;
        private CityDirectorSystem CityDir => _cityDir ?? (_cityDir = _world.GetExistingSystemManaged<CityDirectorSystem>());
        private global::Game.Simulation.SimulationSystem Sim => _world.GetOrCreateSystemManaged<global::Game.Simulation.SimulationSystem>();

        private static JObject CityStateObj(string json)
        {
            try { return JObject.Parse(string.IsNullOrEmpty(json) ? "{}" : json); }
            catch (Exception) { return new JObject(); }
        }

        private static double CityNum(JToken t, double fallback = 0)
        {
            try { return t != null && t.Type != JTokenType.Null && t.Type != JTokenType.Undefined ? (double)t : fallback; }
            catch (Exception) { return fallback; }
        }

        private static string CityStr(JToken t)
        {
            try { return t != null && t.Type != JTokenType.Null ? (string)t ?? "" : ""; }
            catch (Exception) { return ""; }
        }

        private static string CityDesignJson(JObject step)
        {
            var design = new JObject();
            var elements = step["elements"] as JObject;
            foreach (var p in step.Properties())
            {
                if (p.Name.StartsWith("_") || p.Name == "do" || p.Name == "action" || p.Name == "timeout") continue;
                if (p.Name == "elements") continue;
                switch (p.Name)
                {
                    case "template": case "name": case "id": case "done": case "seconds": case "speed": continue;
                }
                design[p.Name] = p.Value.DeepClone();
            }
            if (elements != null)
                foreach (var p in elements.Properties()) design[p.Name] = p.Value.DeepClone();
            return design.ToString(Newtonsoft.Json.Formatting.None);
        }

        private IEnumerator StepCity(ScenarioState st, JObject step, JObject rec)
        {
            string action = ((string)step["action"] ?? "").Trim().ToLowerInvariant();
            double timeout = step["timeout"] != null ? CityNum(step["timeout"], 180.0) : 180.0;
            switch (action)
            {
                case "open":
                    yield return UiAct(st, rec, "city open", "city-open", "cityView", new object[] { true },
                        () => CityDir.ViewOpen, () => CityDir.SetView(true));
                    break;
                case "close":
                    yield return UiAct(st, rec, "city close", null, "cityView", new object[] { false },
                        () => !CityDir.ViewOpen, () => CityDir.SetView(false));
                    break;
                case "heat":
                    CityDir.ToggleOverlayHeat();
                    yield return Frames(3);
                    rec["overlayHeat"] = CityStateObj(CityDir.StateJson())["overlayHeat"];
                    break;
                case "template":
                {
                    string id = CityStr(step["template"]);
                    yield return UiAct(st, rec, "template " + id, "city-template-" + id, "cityTemplate", new object[] { id },
                        () => CityStr(CityStateObj(CityDir.StateJson())["design"]?["templateId"]) == id,
                        () => CityDir.SelectTemplate(id));
                    break;
                }
                case "design":
                {
                    string json = CityDesignJson(step);
                    var before = CityStateObj(CityDir.StateJson())["design"]?.ToString(Newtonsoft.Json.Formatting.None) ?? "";
                    yield return UiAct(st, rec, "design edit", null, "cityDesign", new object[] { json },
                        () => (CityStateObj(CityDir.StateJson())["design"]?.ToString(Newtonsoft.Json.Formatting.None) ?? "") != before
                              && CityStr(CityStateObj(CityDir.StateJson())["stage"]) == "design",
                        () => CityDir.SetDesign(json), effectFrames: 30);
                    rec["design"] = CityStateObj(CityDir.StateJson())["design"];
                    Say("city design: " + rec["design"]?.ToString(Newtonsoft.Json.Formatting.None));
                    break;
                }
                case "savetemplate":
                {
                    string name = CityStr(step["name"]);
                    yield return UiAct(st, rec, "save template " + name, "city-save-template", "citySaveTemplate", new object[] { name },
                        () => CityStateObj(CityDir.StateJson())["templates"] is JArray ts && ts.OfType<JObject>().Any(t => CityStr(t["name"]) == name && !((bool?)t["builtin"] ?? false)),
                        () => CityDir.SaveTemplate(name), effectFrames: 30);
                    break;
                }
                case "deletetemplate":
                {
                    string id = CityStr(step["id"] ?? step["template"] ?? step["name"]);
                    yield return UiAct(st, rec, "delete template " + id, null, "cityDeleteTemplate", new object[] { id },
                        () => !(CityStateObj(CityDir.StateJson())["templates"] is JArray ts && ts.OfType<JObject>().Any(t => CityStr(t["id"]) == id || CityStr(t["name"]) == id)),
                        () => CityDir.DeleteTemplate(id), effectFrames: 30);
                    break;
                }
                case "preview":
                    yield return UiAct(st, rec, "city preview", "city-preview", "cityPreview", null,
                        () => CityDir.Planning, () => CityDir.StartPlanning(), effectFrames: 40);
                    break;
                case "previewwait":
                    yield return CityPlanWait(rec, timeout);
                    break;
                case "plancancel":
                {
                    yield return UiAct(st, rec, "city preview for cancel", "city-preview", "cityPreview", null,
                        () => CityDir.Planning, () => CityDir.StartPlanning(), effectFrames: 40);
                    yield return null;
                    rec["planningBeforeCancel"] = CityDir.Planning;
                    if (CityDir.Planning)
                    {
                        rec["progressBeforeCancel"] = CityNum(CityStateObj(CityDir.StateJson())["planning"]?["progress"]);
                        yield return UiAct(st, rec, "cancel plan", "city-plan-cancel", "cityPlanCancel", null,
                            () => !CityDir.Planning && CityStr(CityStateObj(CityDir.StateJson())["stage"]) == "design",
                            () => CityDir.CancelPlanning(), effectFrames: 120);
                    }
                    else rec["note"] = "plan finished before the cancel was pressed";
                    rec["stageAfterCancel"] = CityStr(CityStateObj(CityDir.StateJson())["stage"]);
                    break;
                }
                case "build":
                    if (step["speed"] != null)
                    {
                        Sim.selectedSpeed = (float)CityNum(step["speed"], 3);
                        yield return Frames(3);
                    }
                    rec["speedBefore"] = Sim.selectedSpeed;
                    yield return UiAct(st, rec, "city build", "city-build", "cityBuild", null,
                        () => CityDir.Busy, () => CityDir.StartJob(), effectFrames: 40);
                    rec["speedPaused"] = Sim.selectedSpeed;
                    if (CityDir.Busy && Sim.selectedSpeed != 0f && rec["error"] == null)
                        rec["error"] = $"city build: the simulation was not paused (speed {Sim.selectedSpeed})";
                    st.Built = CityDir.Busy;
                    break;
                case "buildwait":
                    yield return CityWait(rec, timeout);
                    break;
                case "cancel":
                    if (step["done"] != null)
                    {
                        double need = CityNum(step["done"], 0);
                        float tc = Time.realtimeSinceStartup;
                        while (Time.realtimeSinceStartup - tc < 90f)
                        {
                            var cs = CityStateObj(CityDir.StateJson());
                            if (!CityDir.Busy || CityNum(cs["build"]?["done"]) >= need) break;
                            yield return null;
                        }
                        rec["doneBeforeCancel"] = (int)CityNum(CityStateObj(CityDir.StateJson())["build"]?["done"]);
                    }
                    yield return UiAct(st, rec, "city cancel", "city-build-cancel", "cityBuildCancel", null,
                        () => !CityDir.Busy, () => CityDir.CancelJob(), effectFrames: 360);
                    rec["speedAfter"] = Sim.selectedSpeed;
                    break;
                case "back":
                    yield return UiAct(st, rec, "city back to design", "city-to-design", "cityToDesign", null,
                        () => CityStr(CityStateObj(CityDir.StateJson())["stage"]) == "design" && !CityDir.Busy,
                        () => CityDir.EnterDesign(), effectFrames: 30);
                    break;
                case "read":
                    yield return CityRead(rec);
                    break;
                case "grow":
                    yield return Grow((float)CityNum(step["seconds"], 20.0), "city grow", (bool?)step["fast"] ?? false, 8f);
                    rec["grow"] = _summary["city grow"];
                    break;
                case "facts":
                    yield return Frames(5);
                    rec["facts"] = GrowFacts();
                    Say("city facts: " + rec["facts"].ToString(Newtonsoft.Json.Formatting.None));
                    Mod.Log.Info("Placemaker suite city facts: " + rec["facts"].ToString(Newtonsoft.Json.Formatting.None));
                    break;
                case "prefab":
                    rec["prefab"] = PrefabProbe(step);
                    Say("city prefab: " + rec["prefab"].ToString(Newtonsoft.Json.Formatting.None));
                    Mod.Log.Info("Placemaker suite city prefab: " + rec["prefab"].ToString(Newtonsoft.Json.Formatting.None));
                    break;
                default:
                    rec["error"] = "city: unknown action '" + action + "'";
                    break;
            }
            yield return Frames(2);
        }

        // Diagnostic: read real prefab data (lot size, geometry bounds, service components) for the given
        // building prefab names, and list every policy prefab with its components.
        private JObject PrefabProbe(JObject step)
        {
            var result = new JObject();
            var em = _world.EntityManager;
            var prefabs = _world.GetOrCreateSystemManaged<PrefabSystem>();
            var buildings = new JObject();
            var names = (step["names"] as JArray)?.Select(t => (string)t).ToArray() ?? new string[0];
            foreach (var name in names)
            {
                if (string.IsNullOrEmpty(name)) continue;
                var row = new JObject();
                Entity ent = Entity.Null;
                try
                {
                    ent = Placemaker.Game.Services.Assets?.Resolve(new AssetRef(name), AssetCategories.Building) ?? Entity.Null;
                }
                catch (Exception e) { row["resolveError"] = e.Message; }
                if (ent == Entity.Null)
                {
                    row["found"] = false;
                    buildings[name] = row;
                    continue;
                }
                row["found"] = true;
                try
                {
                    if (em.HasComponent<BuildingData>(ent))
                    {
                        var lot = em.GetComponentData<BuildingData>(ent).m_LotSize;
                        row["lot"] = new JArray(lot.x, lot.y);
                    }
                    if (em.HasComponent<ObjectGeometryData>(ent))
                    {
                        var g = em.GetComponentData<ObjectGeometryData>(ent);
                        row["size"] = new JArray(Math.Round(g.m_Size.x, 2), Math.Round(g.m_Size.y, 2), Math.Round(g.m_Size.z, 2));
                        row["bounds"] = new JArray(Math.Round(g.m_Bounds.min.x, 1), Math.Round(g.m_Bounds.min.z, 1), Math.Round(g.m_Bounds.max.x, 1), Math.Round(g.m_Bounds.max.z, 1));
                        row["geomFlags"] = g.m_Flags.ToString();
                    }
                    if (em.HasComponent<CoverageData>(ent))
                    {
                        var c = em.GetComponentData<CoverageData>(ent);
                        row["coverage"] = new JArray(Math.Round(c.m_Capacity, 1), Math.Round(c.m_Range, 1));
                    }
                    if (em.HasComponent<SchoolData>(ent))
                    {
                        var sc = em.GetComponentData<SchoolData>(ent);
                        row["school"] = new JArray(sc.m_StudentCapacity, sc.m_EducationLevel);
                    }
                    if (em.HasComponent<TelecomFacilityData>(ent))
                    {
                        var tc = em.GetComponentData<TelecomFacilityData>(ent);
                        row["telecom"] = new JArray(Math.Round(tc.m_Range, 1), Math.Round(tc.m_NetworkCapacity, 1), tc.m_PenetrateTerrain);
                    }
                    if (em.HasComponent<TransportStationData>(ent)) row["transportStation"] = true;
                    if (em.HasComponent<TransportDepotData>(ent))
                    {
                        var td = em.GetComponentData<TransportDepotData>(ent);
                        row["depot"] = new JArray(td.m_TransportType.ToString(), td.m_VehicleCapacity, td.m_SizeClass.ToString());
                    }
                    if (em.HasComponent<ParkData>(ent)) row["park"] = true;
                    if (em.HasComponent<UniqueObjectData>(ent)) row["unique"] = true;
                    if (em.HasComponent<SignatureBuildingData>(ent)) row["signature"] = true;
                    if (em.HasComponent<PlaceableObjectData>(ent)) row["placeableFlags"] = em.GetComponentData<PlaceableObjectData>(ent).m_Flags.ToString();
                    if (em.HasBuffer<SubObject>(ent)) row["subObjects"] = em.GetBuffer<SubObject>(ent, true).Length;
                }
                catch (Exception e) { row["error"] = e.Message; }
                buildings[name] = row;
            }
            result["buildings"] = buildings;

            // policy prefabs: every entity carrying PolicyData (prefab entities)
            var policies = new JArray();
            try
            {
                using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<PolicyData>()))
                using (var ents = q.ToEntityArray(Unity.Collections.Allocator.Temp))
                {
                    for (int i = 0; i < ents.Length; i++)
                    {
                        var e = ents[i];
                        string pn = "";
                        try { pn = prefabs.GetPrefabName(e); } catch (Exception) { }
                        if (string.IsNullOrEmpty(pn))
                            try { var pb = prefabs.GetPrefab<PrefabBase>(e); if (pb != null) pn = pb.name; } catch (Exception) { }
                        var pr = new JObject
                        {
                            ["name"] = pn,
                            ["cityOption"] = em.HasComponent<CityOptionData>(e),
                            ["cityModifier"] = em.HasComponent<CityModifierData>(e),
                            ["slider"] = em.HasComponent<PolicySliderData>(e),
                            ["exclusive"] = em.HasComponent<ExclusivePolicyData>(e),
                            ["locked"] = em.HasComponent<Locked>(e),
                        };
                        policies.Add(pr);
                    }
                }
            }
            catch (Exception e) { result["policiesError"] = e.Message; }
            result["policies"] = policies;
            return result;
        }

        private IEnumerator CityRead(JObject rec)
        {
            var state = CityStateObj(CityDir.StateJson());
            rec["state"] = state;
            rec["speed"] = Sim.selectedSpeed;
            var plan = state["plan"] as JObject;
            var build = state["build"] as JObject;
            string land = "";
            if (plan?["land"] is JArray landArr)
                foreach (var l in landArr.OfType<JObject>())
                {
                    double cells = CityNum(l["cells"]);
                    if (cells > 0) land += (land.Length > 0 ? "/" : "") + CityStr(l["id"]) + " " + (int)cells;
                }
            Say($"city read: stage {CityStr(state["stage"])} template {CityStr(state["design"]?["templateId"])} plan {(plan != null ? "yes" : "no")} build {(build != null ? "yes" : "no")} speed {Sim.selectedSpeed}" +
                (plan != null ? $" | plan {CityNum(plan["seconds"]):F2}s roads {CityNum(plan["summary"]?["roadKm"]):F1}km blocks {CityNum(plan["summary"]?["blocks"])} zone {CityNum(plan["summary"]?["zoneCells"])} [{land}]" : "") +
                (build != null ? $" | build {CityStr(build["outcome"])} total {CityNum(build["total"])} built {CityNum(build["done"])} failed {CityNum(build["failed"])} remaining {CityNum(build["remaining"])} {CityNum(build["percent"]) * 100:F0}%" : ""));
            yield break;
        }

        private IEnumerator CityPlanWait(JObject rec, double timeoutSeconds)
        {
            float t0 = Time.realtimeSinceStartup;
            double last = -1;
            bool monoOk = true;
            int samples = 0, frames = 0;
            var meter = new CityFrameMeter();
            JObject final = null;
            while (Time.realtimeSinceStartup - t0 < timeoutSeconds)
            {
                var s = CityStateObj(CityDir.StateJson());
                if (CityDir.Planning || (s["planning"] != null && s["planning"].Type != JTokenType.Null))
                {
                    double prog = CityNum(s["planning"]?["progress"]);
                    if (last >= 0 && prog + 1e-4 < last) { monoOk = false; Say($"city previewwait: progress went down: {last:F3} -> {prog:F3}"); }
                    last = Math.Max(last, prog);
                    if (++samples % 8 == 1) Say($"city previewwait: planning {prog * 100:F0}% elapsed {CityNum(s["planning"]?["elapsedSeconds"]):F1}s");
                    frames++;
                    meter.Frame(Time.unscaledDeltaTime * 1000.0);
                    if (frames % 10 == 0) meter.Memory();
                    yield return null;
                    continue;
                }
                final = s;
                break;
            }
            rec["planMonoOk"] = monoOk;
            rec["samples"] = samples;
            rec["frames"] = frames;
            rec["seconds"] = Math.Round(Time.realtimeSinceStartup - t0, 2);
            rec["frameMs"] = meter.FramesJson();
            rec["memoryMb"] = meter.MemoryJson();
            Say($"city previewwait: {rec["seconds"]} s, worst frame {meter.MaxMs:F1} ms, >16ms {meter.Over16}, >50ms {meter.Over50}; memory {meter.ManagedStartMb:F1} -> {meter.ManagedPeakMb:F1} MB");
            if (!monoOk && rec["error"] == null) rec["error"] = "city previewwait: plan progress went backwards";
            if (final == null) { if (rec["error"] == null) rec["error"] = $"city previewwait: still planning after {timeoutSeconds:F0} s"; yield break; }
            string stage = CityStr(final["stage"]);
            var plan = final["plan"] as JObject;
            if (final["error"] != null && final["error"].Type != JTokenType.Null) { rec["planError"] = final["error"]; Say("city previewwait: error " + final["error"].ToString(Newtonsoft.Json.Formatting.None)); }
            if (stage != "preview" || plan == null)
            {
                if (rec["error"] == null) rec["error"] = $"city previewwait: expected stage preview with a plan, got stage '{stage}' plan {(plan != null ? "yes" : "no")}";
                yield break;
            }
            rec["state"] = final;
            rec["plan"] = plan;
            var sum = plan["summary"] as JObject;
            Say($"city previewwait: plan ready in {CityNum(plan["seconds"]):F2} s — roads {CityNum(sum?["roadKm"]):F1} km, blocks {CityNum(sum?["blocks"])}, reserved {CityNum(sum?["reservedBlocks"])}, zone cells {CityNum(sum?["zoneCells"])} in {CityNum(sum?["zoningQuads"])} strips, tunnels {CityNum(sum?["tunnels"])} (unmet {CityNum(sum?["tunnelUnmet"])}), gates {CityNum(sum?["gatesAttached"])}/{CityNum(sum?["gates"])}, warnings {((plan["warnings"] as JArray)?.Count ?? 0)}");
            if (plan["land"] is JArray la)
            {
                string mix = "";
                foreach (var l in la.OfType<JObject>()) mix += (mix.Length > 0 ? " / " : "") + CityStr(l["id"]) + " " + (int)CityNum(l["cells"]) + " (" + CityNum(l["share"]) * 100 + "%)";
                Say("city previewwait: land — " + mix);
            }
            if (plan["services"] is JArray sa)
                foreach (var sv in sa.OfType<JObject>())
                    if (CityNum(sv["count"]) > 0 || CityNum(sv["unmet"]) > 0)
                        Say($"city previewwait: service {CityStr(sv["id"])} level {CityNum(sv["level"])} count {CityNum(sv["count"])} unmet {CityNum(sv["unmet"])} demand {CityNum(sv["demand"])} covered {CityNum(sv["covered"])} capacity {CityNum(sv["capacity"])}");
            if (plan["utilities"] is JObject u)
                foreach (var p in u.Properties())
                {
                    var uv = p.Value as JObject;
                    Say($"city previewwait: utility {p.Name} level {CityNum(uv?["level"])} count {CityNum(uv?["count"])} capacity {CityNum(uv?["capacity"])} demand {CityNum(uv?["demand"])} missing {CityNum(uv?["missing"])}");
                }
        }

        private IEnumerator CityWait(JObject rec, double timeoutSeconds)
        {
            float t0 = Time.realtimeSinceStartup;
            int frames = 0, samples = 0;
            double lastPercent = -1, lastProcessed = -1;
            bool invariantOk = true, speedWarned = false;
            string lastLog = "";
            var meter = new CityFrameMeter();
            JObject finalState = null;
            while (Time.realtimeSinceStartup - t0 < timeoutSeconds)
            {
                var s = CityStateObj(CityDir.StateJson());
                var b = s["build"] as JObject;
                if (b != null)
                {
                    int total = (int)CityNum(b["total"]), done = (int)CityNum(b["done"]), failed = (int)CityNum(b["failed"]), skipped = (int)CityNum(b["skipped"]), remaining = (int)CityNum(b["remaining"]);
                    double pct = CityNum(b["percent"]);
                    if (total != done + failed + skipped + remaining)
                    {
                        invariantOk = false;
                        Say($"city buildwait: INVARIANT total != done + failed + skipped + remaining ({total} vs {done}+{failed}+{skipped}+{remaining})");
                    }
                    if (pct + 1e-6 < lastPercent) { invariantOk = false; Say($"city buildwait: INVARIANT percent went down: {lastPercent:F3} -> {pct:F3}"); }
                    if (done + failed + skipped < lastProcessed) { invariantOk = false; Say($"city buildwait: INVARIANT processed units went down"); }
                    lastPercent = Math.Max(lastPercent, pct);
                    lastProcessed = Math.Max(lastProcessed, done + failed + skipped);
                    string line = $"stage {CityStr(s["stage"])} outcome '{CityStr(b["outcome"])}' current {CityStr(b["currentId"])} total {total} done {done} failed {failed} skipped {skipped} remaining {remaining} {pct * 100:F0}% elapsed {CityNum(b["elapsedSeconds"]):F1}s" + (b["etaSeconds"] != null && b["etaSeconds"].Type != JTokenType.Null ? $" eta {CityNum(b["etaSeconds"]):F1}s" : "");
                    if (line != lastLog) { Say("city buildwait: " + line); lastLog = line; samples++; }
                }
                frames++;
                meter.Frame(Time.unscaledDeltaTime * 1000.0);
                if (frames % 10 == 0) meter.Memory();
                if (!CityDir.Busy) { finalState = s; break; }
                if (Sim.selectedSpeed != 0f && !speedWarned)
                {
                    speedWarned = true;
                    invariantOk = false;
                    Say($"city buildwait: INVARIANT simulation not paused while the build runs (speed {Sim.selectedSpeed})");
                }
                yield return null;
            }
            rec["speedAfter"] = Sim.selectedSpeed;
            rec["samples"] = samples;
            rec["frames"] = frames;
            rec["seconds"] = Math.Round(Time.realtimeSinceStartup - t0, 2);
            rec["invariantOk"] = invariantOk;
            rec["frameMs"] = meter.FramesJson();
            rec["memoryMb"] = meter.MemoryJson();
            Say($"city buildwait: {rec["seconds"]} s, worst frame {meter.MaxMs:F1} ms, >16ms {meter.Over16}, >50ms {meter.Over50}; memory {meter.ManagedStartMb:F1} -> {meter.ManagedPeakMb:F1} MB");
            if (!invariantOk && rec["error"] == null) rec["error"] = "city buildwait: progress invariants failed (see Placemaker.log)";
            if (finalState == null) { if (rec["error"] == null) rec["error"] = $"city buildwait: still building after {timeoutSeconds:F0} s"; yield break; }
            var bf = finalState["build"] as JObject;
            rec["build"] = bf;
            string outcome = CityStr(bf?["outcome"]);
            rec["outcome"] = outcome;
            if (outcome != "done" && rec["error"] == null) rec["error"] = $"city buildwait: build ended with outcome '{outcome}'";
            if (bf?["stages"] is JArray sts)
            {
                string rows = "";
                foreach (var sg in sts.OfType<JObject>())
                {
                    if (CityNum(sg["planned"]) <= 0) continue;
                    rows += (rows.Length > 0 ? "; " : "") + CityStr(sg["id"]) + " " + (int)CityNum(sg["built"]) + "/" + (int)CityNum(sg["planned"])
                        + (CityNum(sg["failed"]) > 0 ? " fail " + (int)CityNum(sg["failed"]) : "") + (CityNum(sg["skipped"]) > 0 ? " skip " + (int)CityNum(sg["skipped"]) : "");
                }
                rec["stagesSummary"] = rows;
                Say($"city buildwait: result {outcome} in {CityNum(bf?["elapsedSeconds"]):F1} s — total {CityNum(bf?["total"])}, built {CityNum(bf?["done"])}, failed {CityNum(bf?["failed"])}, skipped {CityNum(bf?["skipped"])}; {rows}");
            }
        }
    }
}
