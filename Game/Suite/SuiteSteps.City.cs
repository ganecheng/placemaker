// Game runner: city mode (V1) steps. Actions: open (enter the city page), start, read (state JSON + the panel's
// visible numbers), wait (until the job ends; checks the progress invariants), cancel, back (to the area tool).

using System;
using System.Collections;
using Newtonsoft.Json.Linq;
using Placemaker.Game.City;
using UnityEngine;

namespace Placemaker.Game.Suite
{
    public sealed partial class SuiteRunner
    {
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
                case "start":
                    // optional "speed": set the simulation speed first (e.g. 4) to prove the job pauses it and
                    // restores exactly that speed afterwards.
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
                case "cancel":
                    // optional "done": wait until that many blocks finished (and the job still runs), then cancel.
                    if (step["done"] != null)
                    {
                        double need = CityNum(step["done"], 0);
                        float t0 = Time.realtimeSinceStartup;
                        while (Time.realtimeSinceStartup - t0 < 30f)
                        {
                            var cs = CityStateObj(CityDir.StateJson());
                            if (!CityDir.Busy || CityNum(cs["done"]) >= need) break;
                            yield return null;
                        }
                        rec["doneBeforeCancel"] = (int)CityNum(CityStateObj(CityDir.StateJson())["done"]);
                    }
                    yield return UiAct(st, rec, "city cancel", "city-cancel", "cityCancel", null,
                        () => !CityDir.Busy, () => CityDir.CancelJob(), effectFrames: 300);
                    rec["speedAfter"] = Sim.selectedSpeed;
                    break;
                case "back":
                    yield return UiAct(st, rec, "city back", "city-back", "cityView", new object[] { false },
                        () => !CityDir.ViewOpen, () => CityDir.SetView(false));
                    break;
                case "read":
                    yield return CityRead(rec);
                    break;
                case "wait":
                    yield return CityWait(rec, timeout);
                    break;
                default:
                    rec["error"] = "city: unknown action '" + action + "' (open, start, read, wait, cancel, back)";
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
                         "city-stage", "city-percent", "city-total", "city-done", "city-remaining", "city-failed", "city-current",
                         "city-elapsed", "city-eta", "city-result", "city-message", "city-sandbox", "city-cat-roads",
                     })
            {
                JObject reply = null;
                yield return UiRun(SuiteUiSystem.ElementJs(id, click: false), r => reply = r);
                var v = reply?["value"] as JObject;
                if (v != null && ((bool?)v["found"] ?? false)) text[id] = (string)v["text"] ?? "";
            }
            rec["uiText"] = text;
            rec["speed"] = Sim.selectedSpeed;
            Say($"city read: stage {state["stage"]} done {state["done"]}/{state["total"]} failed {state["failed"]} remaining {state["remaining"]} {CityNum(state["percent"]):F0}% speed {Sim.selectedSpeed} | ui {text.ToString(Newtonsoft.Json.Formatting.None)}");
        }

        private IEnumerator CityWait(JObject rec, double timeoutSeconds)
        {
            float t0 = Time.realtimeSinceStartup;
            int frames = 0, samples = 0;
            double lastPercent = -1, lastDone = -1;
            bool invariantOk = true;
            string lastLog = "";
            var history = new JArray();
            JObject finalState = null;
            while (Time.realtimeSinceStartup - t0 < timeoutSeconds)
            {
                var s = CityStateObj(CityDir.StateJson());
                int total = (int)CityNum(s["total"]), done = (int)CityNum(s["done"]), failed = (int)CityNum(s["failed"]), remaining = (int)CityNum(s["remaining"]);
                double pct = CityNum(s["percent"]);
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
                if (done + failed < lastDone)
                {
                    invariantOk = false;
                    Say($"city wait: INVARIANT processed blocks went down: {lastDone} -> {done + failed}");
                }
                lastPercent = pct;
                lastDone = done + failed;
                string stage = (string)s["stage"] ?? "";
                string cur = s["current"] != null ? $"{(string)s["current"]["id"]} {CityNum(s["current"]["progress"]) * 100:F0}%" : "";
                string eta = s["etaSeconds"] != null ? $"{CityNum(s["etaSeconds"]):F1}s" : "-";
                string line = $"stage {stage} done {done}/{total} failed {failed} remaining {remaining} {pct:F0}% planned {(int)CityNum(s["planned"])} eta {eta} {cur}";
                if (line != lastLog)
                {
                    Say("city wait: " + line);
                    history.Add(s);
                    lastLog = line;
                    samples++;
                }
                frames++;
                if (!CityDir.Busy) { finalState = s; break; }
                if (Sim.selectedSpeed != 0f && invariantOk)
                {
                    invariantOk = false;
                    Say($"city wait: INVARIANT simulation not paused while the job runs (speed {Sim.selectedSpeed})");
                }
                yield return null;
            }
            rec["speedAfter"] = Sim.selectedSpeed;
            rec["samples"] = samples;
            rec["frames"] = frames;
            rec["seconds"] = Math.Round(Time.realtimeSinceStartup - t0, 2);
            rec["invariantOk"] = invariantOk;
            if (!invariantOk && rec["error"] == null) rec["error"] = "city wait: progress invariants failed (see Placemaker.log)";
            if (finalState == null)
            {
                if (rec["error"] == null) rec["error"] = $"city wait: still busy after {timeoutSeconds:F0} s";
                Say("city wait: TIMEOUT " + lastLog);
            }
            else
            {
                rec["final"] = finalState;
                rec["history"] = history;
                Say($"city wait: finished in {Time.realtimeSinceStartup - t0:F2} s, stage {(string)finalState["stage"]}, done {(int)CityNum(finalState["done"])}/{(int)CityNum(finalState["total"])}, failed {(int)CityNum(finalState["failed"])}");
            }
        }
    }
}
