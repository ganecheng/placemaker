// Game runner: city mode (V2) steps.
// Actions: open (enter the city page), scope (tile|region|map), plan (start planning; latest wins),
// planwait (until the plan is ready; checks monotonic progress), plancancel, read (state JSON + the
// panel's visible numbers), start (build the plan; optional speed before it), wait (until the build
// ends; checks the progress invariants and that the game stays paused), cancel (optional done count),
// back (to the area tool).

using System;
using System.Collections;
using System.Collections.Generic;
using Newtonsoft.Json.Linq;
using Placemaker.Core.City;
using Placemaker.Game.City;
using UnityEngine;

namespace Placemaker.Game.Suite
{
    public sealed partial class SuiteRunner
    {
        /// <summary>(V6) Frame-time and memory statistics collected while a city step waits (main-thread hitch evidence).</summary>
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
        private CityDirectorSystem CityDir => _cityDir ?? (_cityDir = _world.GetOrCreateSystemManaged<CityDirectorSystem>());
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

        private IEnumerator StepCity(ScenarioState st, JObject step, JObject rec)
        {
            string action = ((string)step["action"] ?? "").Trim().ToLowerInvariant();
            double timeout = step["timeout"] != null ? CityNum(step["timeout"], 120.0) : 120.0;
            switch (action)
            {
                case "open":
                    yield return OpenTool();
                    yield return UiAct(st, rec, "city open", "city-open", "cityView", new object[] { true },
                        () => CityDir.ViewOpen, () => CityDir.SetView(true));
                    break;
                case "scope":
                {
                    string kind = ((string)step["kind"] ?? "tile").Trim().ToLowerInvariant();
                    if (kind != "tile" && kind != "two" && kind != "region" && kind != "map") { rec["error"] = "city scope: unknown kind '" + kind + "'"; break; }
                    yield return UiAct(st, rec, "city scope " + kind, "city-scope-" + kind, "cityScope", new object[] { kind },
                        () => CityStr(CityStateObj(CityDir.StateJson())["scope"]?["kind"]) == kind,
                        () => CityDir.SetScope(CityScope.KindOf(kind)));
                    break;
                }
                case "options":
                {
                    var before = CityStateObj(CityDir.StateJson())["options"] as JObject;
                    if (step["density"] != null) CityDir.SetDensity(CityStr(step["density"]));
                    if (step["style"] != null) CityDir.SetStyle(CityStr(step["style"]));
                    if (step["seed"] != null) CityDir.SetSeed(CityNum(step["seed"]));
                    if (step["services"] != null) CityDir.SetServices((bool?)step["services"] ?? true);
                    if (step["parks"] != null) CityDir.SetParks((bool?)step["parks"] ?? true);
                    if (step["edgeMargin"] != null) CityDir.SetEdgeMargin(CityNum(step["edgeMargin"]));
                    yield return Frames(6);
                    rec["before"] = before;
                    rec["after"] = CityStateObj(CityDir.StateJson())["options"] as JObject;
                    Say("city options: " + rec["after"]?.ToString(Newtonsoft.Json.Formatting.None));
                    break;
                }
                case "plan":
                {
                    int pv = CityDir.PreviewVersion;
                    yield return UiAct(st, rec, "city plan", "city-plan", "cityPlan", null,
                        () => CityDir.PreviewVersion != pv || CityDir.Planning, () => CityDir.StartPlanning(), effectFrames: 40);
                    break;
                }
                case "planwait":
                    yield return CityPlanWait(rec, timeout);
                    break;
                case "plancancel":
                {
                    int pv = CityDir.PreviewVersion;
                    yield return UiAct(st, rec, "city plan for cancel", "city-plan", "cityPlan", null,
                        () => CityDir.PreviewVersion != pv || CityDir.Planning, () => CityDir.StartPlanning(), effectFrames: 40);
                    yield return null;
                    rec["planningBeforeCancel"] = CityDir.Planning;
                    if (CityDir.Planning)
                    {
                        rec["progressBeforeCancel"] = CityNum(CityStateObj(CityDir.StateJson())["planning"]?["progress"]);
                        yield return UiAct(st, rec, "cancel plan", "city-plan-cancel", "cityPlanCancel", null,
                            () => !CityDir.Planning && CityStr(CityStateObj(CityDir.StateJson())["stage"]) != "planned",
                            () => CityDir.CancelPlanning(), effectFrames: 120);
                    }
                    else
                    {
                        rec["note"] = "plan finished before the cancel was pressed";
                        Say("city plancancel: the plan finished before the cancel could be pressed");
                    }
                    rec["stageAfterCancel"] = CityStr(CityStateObj(CityDir.StateJson())["stage"]);
                    break;
                }
                case "read":
                    yield return CityRead(rec);
                    break;
                case "start":
                    if (step["speed"] != null)
                    {
                        Sim.selectedSpeed = (float)CityNum(step["speed"], 4);
                        yield return Frames(3);
                    }
                    rec["speedBefore"] = Sim.selectedSpeed;
                    yield return UiAct(st, rec, "city start", "city-start", "cityStart", null,
                        () => CityDir.Busy, () => CityDir.StartJob(), effectFrames: 40);
                    rec["speedPaused"] = Sim.selectedSpeed;
                    if (CityDir.Busy && Sim.selectedSpeed != 0f && rec["error"] == null)
                        rec["error"] = $"city start: the simulation was not paused (speed {Sim.selectedSpeed})";
                    break;
                case "wait":
                    yield return CityWait(rec, timeout);
                    break;
                case "cancel":
                    if (step["done"] != null)
                    {
                        double need = CityNum(step["done"], 0);
                        float t0 = Time.realtimeSinceStartup;
                        while (Time.realtimeSinceStartup - t0 < 90f)
                        {
                            var cs = CityStateObj(CityDir.StateJson());
                            if (!CityDir.Busy || CityNum(cs["build"]?["done"]) >= need) break;
                            yield return null;
                        }
                        rec["doneBeforeCancel"] = (int)CityNum(CityStateObj(CityDir.StateJson())["build"]?["done"]);
                    }
                    yield return UiAct(st, rec, "city cancel", "city-cancel", "cityCancel", null,
                        () => !CityDir.Busy, () => CityDir.CancelJob(), effectFrames: 360);
                    rec["speedAfter"] = Sim.selectedSpeed;
                    break;
                case "back":
                    yield return UiAct(st, rec, "city back", "city-back", "cityView", new object[] { false },
                        () => !CityDir.ViewOpen, () => CityDir.SetView(false));
                    break;
                default:
                    rec["error"] = "city: unknown action '" + action + "'";
                    break;
            }
            yield return Frames(2);
        }

        private IEnumerator CityRead(JObject rec)
        {
            var state = CityStateObj(CityDir.StateJson());
            rec["state"] = state;
            var text = new JObject();
            foreach (var id in new[]
                     {
                         "city-stage", "city-scope-size", "city-plan-progress", "city-plan-phase", "city-plan-elapsed", "city-plan-title",
                         "city-sum-scope", "city-sum-center", "city-sum-options", "city-sum-margin", "city-sum-roads", "city-sum-roads-by", "city-sum-blocks", "city-sum-reserved", "city-sum-chunks",
                         "city-sum-items", "city-sum-zones", "city-sum-zones-by", "city-sum-towns", "city-sum-estimate", "city-sum-water", "city-sum-sewage", "city-sum-power", "city-sum-unmet",
                         "city-sum-services", "city-sum-service-note", "city-sum-service-unmet", "city-sum-amenities",
                         "city-sum-junctions", "city-sum-skipped", "city-sum-gates", "city-sum-connectivity", "city-sum-connected", "city-sum-ms",
                         "city-sum-rail", "city-sum-powerline", "city-sum-check", "city-sum-underpass",
                         "city-percent", "city-phase", "city-total", "city-done", "city-remaining", "city-failed", "city-current",
                         "city-cat-roads", "city-cat-zones", "city-cat-water", "city-cat-power", "city-cat-services", "city-cat-amenities", "city-cat-external", "city-elapsed", "city-eta", "city-result", "city-message", "city-sandbox", "city-failures",
                         "city-options", "city-edge-margin", "city-help", "city-overview", "city-overview-result", "city-overview-city", "city-overview-warnings",
                     })
            {
                JObject reply = null;
                yield return UiRun(SuiteUiSystem.ElementJs(id, click: false), r => reply = r);
                var v = reply?["value"] as JObject;
                if (v != null && ((bool?)v["found"] ?? false)) text[id] = (string)v["text"] ?? "";
            }
            rec["uiText"] = text;
            rec["speed"] = Sim.selectedSpeed;
            Say($"city read: stage {CityStr(state["stage"])} scope {CityStr(state["scope"]?["kind"])} plan {(state["plan"] != null ? "yes" : "no")} build {(state["build"] != null ? "yes" : "no")} speed {Sim.selectedSpeed} | ui {text.ToString(Newtonsoft.Json.Formatting.None)}");
        }

        private IEnumerator CityPlanWait(JObject rec, double timeoutSeconds)
        {
            float t0 = Time.realtimeSinceStartup;
            double last = -1;
            bool monoOk = true;
            int samples = 0, frames = 0, meterTicks = 0;
            string lastLine = "";
            var history = new JArray();
            JObject final = null;
            var meter = new CityFrameMeter();
            while (Time.realtimeSinceStartup - t0 < timeoutSeconds)
            {
                var s = CityStateObj(CityDir.StateJson());
                string stage = CityStr(s["stage"]);
                if (stage == "planning")
                {
                    double prog = CityNum(s["planning"]?["progress"]);
                    if (last >= 0 && prog + 1e-3 < last)
                    {
                        monoOk = false;
                        Say($"city planwait: progress went down: {last:F3} -> {prog:F3}");
                    }
                    last = Math.Max(last, prog);
                    string line = $"planning {prog * 100:F0}% phase {CityStr(s["planning"]?["phase"])} elapsed {CityNum(s["planning"]?["elapsedSeconds"]):F1}s";
                    if (line != lastLine)
                    {
                        Say("city planwait: " + line);
                        history.Add(s);
                        lastLine = line;
                        samples++;
                    }
                    frames++;
                    meter.Frame(Time.unscaledDeltaTime * 1000.0);
                    if ((++meterTicks % 10) == 0) meter.Memory();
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
            var mj = meter.FramesJson();
            Say($"city planwait: frames {meter.Frames}, worst {meter.MaxMs:F1} ms, avg {CityNum(mj["avgMs"]):F1} ms, p95 {CityNum(mj["p95Ms"]):F1} ms, >16ms {meter.Over16}, >50ms {meter.Over50}; memory managed {meter.ManagedStartMb:F1} -> {meter.ManagedPeakMb:F1} MB (peak), reserved {meter.ReservedPeakMb:F1} MB");
            if (!monoOk && rec["error"] == null) rec["error"] = "city planwait: plan progress went backwards (see Placemaker.log)";
            if (final == null)
            {
                if (rec["error"] == null) rec["error"] = $"city planwait: still planning after {timeoutSeconds:F0} s";
                Say("city planwait: TIMEOUT " + lastLine);
                yield break;
            }
            string st = CityStr(final["stage"]);
            if (st != "planned")
            {
                if (rec["error"] == null) rec["error"] = $"city planwait: expected stage planned, got '{st}'";
                Say($"city planwait: FAILED stage {st} message {final["message"]} ui {rec["uiText"]}");
                yield break;
            }
            rec["state"] = final;
            rec["plan"] = final["plan"];
            var p = final["plan"];
            string mix = "";
            if (p?["zoneMix"] is JArray zm)
                foreach (var z in zm) mix += (mix.Length > 0 ? " / " : "") + $"{CityStr(z["kind"])} {CityNum(z["cells"])}";
            Say($"city planwait: planned in {Time.realtimeSinceStartup - t0:F2} s — roads {CityNum(p?["roadKm"]):F1} km (hwy {CityNum(p?["highwayKm"]):F1} / art {CityNum(p?["arterialKm"]):F1} / col {CityNum(p?["collectorKm"]):F1} / loc {CityNum(p?["localKm"]):F1}), blocks {CityNum(p?["blocks"])} (reserved {CityNum(p?["reservedBlocks"])}), chunks {CityNum(p?["chunks"])}, items {CityNum(p?["items"])}, zoning {CityNum(p?["zoningCells"])} cells in {CityNum(p?["zoningQuads"])} strips [{mix}], utilities water {CityNum(p?["utilityWater"])} sewage {CityNum(p?["utilitySewage"])} power {CityNum(p?["utilityPower"])} (water {CityNum(p?["utilityWaterCapacity"])}/{CityNum(p?["utilityWaterDemand"])} sewage {CityNum(p?["utilitySewageCapacity"])} power {CityNum(p?["utilityPowerCapacity"])}/{CityNum(p?["utilityPowerDemand"])}, unmet {CityNum(p?["utilityUnmet"])}), gates {CityNum(p?["gatesAttached"])}/{CityNum(p?["gates"])}, connected={p?["connected"]}, skipped {CityNum(p?["cells"])} cells (water {CityNum(p?["skippedWater"])} / steep {CityNum(p?["skippedSteep"])} / obstacle {CityNum(p?["skippedObstacle"])} / isolated {CityNum(p?["skippedIsolated"])} / highway {CityNum(p?["skippedHighway"])})");
        }

        private IEnumerator CityWait(JObject rec, double timeoutSeconds)
        {
            float t0 = Time.realtimeSinceStartup;
            int frames = 0, samples = 0, meterTicks = 0;
            double lastPercent = -1, lastProcessed = -1;
            bool invariantOk = true, speedWarned = false;
            string lastLog = "", worstAt = "";
            double worstMs = 0;
            var history = new JArray();
            JObject finalState = null;
            var meter = new CityFrameMeter();
            while (Time.realtimeSinceStartup - t0 < timeoutSeconds)
            {
                var s = CityStateObj(CityDir.StateJson());
                var b = s["build"] as JObject;
                if (b != null)
                {
                    int total = (int)CityNum(b["total"]), done = (int)CityNum(b["done"]), failed = (int)CityNum(b["failed"]), remaining = (int)CityNum(b["remaining"]);
                    double pct = CityNum(b["percent"]);
                    if (total != done + failed + remaining)
                    {
                        invariantOk = false;
                        Say($"city wait: INVARIANT total != done + failed + remaining ({total} vs {done} + {failed} + {remaining})");
                    }
                    if (pct + 1e-6 < lastPercent)
                    {
                        invariantOk = false;
                        Say($"city wait: INVARIANT percent went down: {lastPercent:F1} -> {pct:F1}");
                    }
                    if (done + failed < lastProcessed)
                    {
                        invariantOk = false;
                        Say($"city wait: INVARIANT processed chunks went down: {lastProcessed} -> {done + failed}");
                    }
                    lastPercent = Math.Max(lastPercent, pct);
                    lastProcessed = Math.Max(lastProcessed, done + failed);
                    string catsText = "";
                    if (b["categories"] is JArray cats3)
                        foreach (var c in cats3) catsText += $" {CityStr(c["id"])} {CityNum(c["built"])}/{CityNum(c["planned"])}(-{CityNum(c["skipped"])})";
                    string cur = b["current"] != null ? $"{(string)b["current"]["id"]} {CityNum(b["current"]["progress"]) * 100:F0}%" : "";
                    string eta = b["etaSeconds"] != null ? $"{CityNum(b["etaSeconds"]):F1}s" : "-";
                    string line = $"stage {CityStr(s["stage"])} chunks {done}/{total} failed {failed} remaining {remaining} {pct:F0}%{catsText} eta {eta} {cur}";
                    if (line != lastLog)
                    {
                        Say("city wait: " + line);
                        history.Add(s);
                        lastLog = line;
                        samples++;
                    }
                }
                frames++;
                double dtMs = Time.unscaledDeltaTime * 1000.0;
                if (dtMs > worstMs) { worstMs = dtMs; worstAt = lastLog; }
                meter.Frame(dtMs);
                if ((++meterTicks % 10) == 0) meter.Memory();
                if (!CityDir.Busy) { finalState = s; break; }
                if (Sim.selectedSpeed != 0f && !speedWarned)
                {
                    speedWarned = true;
                    invariantOk = false;
                    Say($"city wait: INVARIANT simulation not paused while the build runs (speed {Sim.selectedSpeed})");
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
            rec["worstMs"] = Math.Round(worstMs, 1);
            rec["worstAt"] = worstAt;
            var mj = meter.FramesJson();
            Say($"city wait: frames {meter.Frames}, worst {meter.MaxMs:F1} ms at [{worstAt}], avg {CityNum(mj["avgMs"]):F1} ms, p95 {CityNum(mj["p95Ms"]):F1} ms, >16ms {meter.Over16}, >50ms {meter.Over50}; memory managed {meter.ManagedStartMb:F1} -> {meter.ManagedPeakMb:F1} MB (peak), reserved {meter.ReservedPeakMb:F1} MB");
            if (!invariantOk && rec["error"] == null) rec["error"] = "city wait: progress invariants failed (see Placemaker.log)";
            if (finalState == null)
            {
                if (rec["error"] == null) rec["error"] = $"city wait: still building after {timeoutSeconds:F0} s";
                Say("city wait: TIMEOUT " + lastLog);
            }
            else
            {
                rec["final"] = finalState;
                rec["history"] = history;
                Say($"city wait: finished in {Time.realtimeSinceStartup - t0:F2} s, stage {CityStr(finalState["stage"])}, chunks {(int)CityNum(finalState["build"]?["done"])}/{(int)CityNum(finalState["build"]?["total"])}, failed {(int)CityNum(finalState["build"]?["failed"])}");
            }
        }
    }
}
