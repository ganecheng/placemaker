// Game runner: scenario loop and step dispatch for the whole-city designer (GPL-3.0).
//
// A scenario is a list of steps that drive the real panel and the real services: "city" actions
// (open, template, design, saveTemplate, deleteTemplate, preview, previewwait, build, buildwait,
// cancel, back, read), plus camera / shot / terrain / wait / setting. The runner judges nothing:
// it records progress invariants and writes the logs and pictures the person reads.

using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Placemaker.Core.City;
using Placemaker.Core.Suite;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine;

namespace Placemaker.Game.Suite
{
    public sealed partial class SuiteRunner
    {
        private sealed class ScenarioState
        {
            public Scenario S;
            public JObject Result = new JObject();
            public int Group;
            public bool Built, Deleted;
            public float2[] Ring;
            public float3 Focus;
            public float Radius = 80f;
            public int FileIndex;
            public readonly List<(float3 At, string Kind, string Path)> Markers = new List<(float3, string, string)>();
            public JObject Shots => Result["shots"] as JObject ?? (JObject)(Result["shots"] = new JObject());
            public bool Stop;
            public string Pace = "human";
            public int BuildCount;
            public int StepIndex;
        }

        private readonly Dictionary<string, ScenarioState> _byId = new Dictionary<string, ScenarioState>(StringComparer.Ordinal);
        private EntityQuery _tempQuery;
        private string _abortBatch;

        // what happened last (for the settle gate's wall-clock floor)
        private float _eventAt;
        private string _event = "load";

        private void Event(string what)
        {
            _event = what;
            _eventAt = Time.realtimeSinceStartup;
        }

        // ───────────── defaults: one-line scenarios become step lists ─────────────

        private static List<JObject> DefaultSteps(Scenario s)
        {
            var steps = new List<JObject>();
            steps.Add(new JObject { ["do"] = "city", ["action"] = "open" });
            if (!string.IsNullOrEmpty(s.Layer))
                steps.Add(new JObject { ["do"] = "city", ["action"] = "template", ["template"] = s.Layer });
            steps.Add(new JObject { ["do"] = "city", ["action"] = "preview" });
            steps.Add(new JObject { ["do"] = "city", ["action"] = "previewwait" });
            steps.Add(new JObject { ["do"] = "city", ["action"] = "read" });
            steps.Add(new JObject { ["do"] = "shot", ["name"] = "plan", ["camera"] = new JObject { ["target"] = "overview", ["view"] = "top" }, ["shotMode"] = "overlay" });
            steps.Add(new JObject { ["do"] = "city", ["action"] = "build" });
            steps.Add(new JObject { ["do"] = "city", ["action"] = "buildwait" });
            steps.Add(new JObject { ["do"] = "city", ["action"] = "read" });
            steps.Add(new JObject { ["do"] = "shot", ["name"] = "built", ["camera"] = new JObject { ["target"] = "overview", ["view"] = "oblique" }, ["shotMode"] = "render" });
            steps.Add(new JObject { ["do"] = "shot", ["name"] = "top", ["camera"] = new JObject { ["target"] = "overview", ["view"] = "top" }, ["shotMode"] = "render" });
            steps.Add(new JObject { ["do"] = "terrain", ["name"] = "terrain" });
            return steps;
        }

        // ───────────── one scenario ─────────────

        private IEnumerator RunScenario(ScenarioState st)
        {
            var s = st.S;
            var res = st.Result;
            var errMark = ErrorMark();
            res["id"] = s.Id;
            if (!string.IsNullOrEmpty(s.Layer)) res["layer"] = s.Layer;
            if (!string.IsNullOrEmpty(s.Preset)) res["preset"] = s.Preset;
            res["note"] = s.Note;
            res["git"] = _cfg.git;
            res["assembly"] = AssemblyVersion();
            st.Pace = (s.Pace ?? _cfg.pace ?? "human").ToLowerInvariant();
            res["pace"] = st.Pace;
            res["seed"] = s.Seed;
            if (s.Block == null) { res["status"] = "no-block"; res["siteNote"] = s.SiteNote; yield break; }
            var b = s.Block;
            res["block"] = new JObject
            {
                ["id"] = b.Id, ["kind"] = b.Kind.ToString(), ["requested"] = s.Site,
                ["size"] = $"{b.X1 - b.X0:F0} x {b.Z1 - b.Z0:F0} m between road centre lines",
            };
            Say($"scenario {s.Id} on {b.Id} ({b.Kind}), pace {st.Pace}");
            _byId[s.Id] = st;
            _look?.Reassert();

            yield return OpenTool();
            yield return Idle(res);
            if ((string)res["status"] == "tool-not-idle") yield break;

            var steps = s.Steps ?? DefaultSteps(s);
            var outSteps = new JArray();
            res["steps"] = outSteps;
            res["status"] = "running";
            for (int i = 0; i < steps.Count && !st.Stop; i++)
            {
                var step = steps[i];
                string what = ((string)step["do"] ?? "").Trim();
                var rec = new JObject { ["i"] = i, ["do"] = what };
                foreach (var p in step.Properties()) if (p.Name != "do" && p.Name != "shot" && p.Name != "camera" && !p.Name.StartsWith("_")) rec[p.Name] = p.Value.DeepClone();
                outSteps.Add(rec);
                st.StepIndex = i;
                _scenario = s.Id + "#" + i + ":" + what;
                var bad = Schema.CheckStep(step);
                if (bad != null) { rec["error"] = bad; if (IsHard(what)) st.Stop = true; continue; }
                float t0 = Time.realtimeSinceStartup;
                OpenWindow(i, what);
                yield return Guard(Step(st, step, rec), e => { rec["error"] = "suite error: " + e.GetType().Name + ": " + e.Message; rec["suiteError"] = true; Say($"step {i} {what} threw: {e}"); });
                rec["ms"] = Math.Round((Time.realtimeSinceStartup - t0) * 1000f);
                string shot = (string)step["shot"];
                if (!string.IsNullOrEmpty(shot) && what != "shot" && what != "camera")
                {
                    var sstep = ShotOptions(step);
                    sstep["camera"] = step["camera"] as JObject ?? new JObject { ["target"] = "overview", ["view"] = "top" };
                    var srec = new JObject();
                    yield return Guard(StepShot(st, sstep, srec, shot), e => srec["error"] = "suite error: " + e.Message);
                    rec["shotRecord"] = srec;
                    if (srec["error"] != null && rec["error"] == null) rec["shotError"] = srec["error"];
                }
                rec["frames"] = CloseWindow();
                Say($"step {i} {what}: {rec["ms"]} ms, worst frame {rec["frames"]?["maxMs"]} ms" + (rec["shot"] != null ? $", shot {rec["shot"]}" : rec["shotRecord"]?["shot"] != null ? $", shot {rec["shotRecord"]?["shot"]}" : "") + (rec["error"] != null ? " — " + rec["error"] : ""));
                if (rec["error"] != null && IsHard(what) && !((bool?)rec["suiteError"] ?? false)) st.Stop = true;
            }
            _scenario = s.Id;
            yield return Frames(30);
            res["errors"] = ErrorsSince(errMark);
            if ((string)res["status"] == "running") res["status"] = st.Deleted ? "deleted" : st.Built ? "built" : "designed";
            Totals(res);
            // (V11) automatic verdict: a scenario passes when it reached a valid end state with no step/shot
            // errors and no Placemaker error/exception lines in the log during the scenario.
            {
                var reasons = new JArray();
                string status = (string)res["status"] ?? "";
                if (status == "error" || status == "refused" || status == "no-block" || status == "tool-not-idle")
                    reasons.Add("status " + status);
                int stepErrors = 0, shotErrors = 0;
                if (res["steps"] is JArray stArr)
                    foreach (var x in stArr.OfType<JObject>())
                    {
                        if (x["error"] != null) stepErrors++;
                        if (x["shotError"] != null) shotErrors++;
                    }
                if (stepErrors > 0) reasons.Add($"{stepErrors} step error(s)");
                if (shotErrors > 0) reasons.Add($"{shotErrors} shot error(s)");
                var errs = res["errors"] as JObject;
                int hard = (errs?["errors"]?.Value<int>() ?? 0) + (errs?["exceptions"]?.Value<int>() ?? 0);
                if (hard > 0) reasons.Add($"{hard} game error line(s)");
                res["verdict"] = reasons.Count == 0 ? "PASS" : "FAIL";
                res["verdictReasons"] = reasons;
                Say(reasons.Count == 0
                    ? $"scenario {s.Id} verdict: PASS"
                    : $"scenario {s.Id} verdict: FAIL — {string.Join("; ", reasons.Select(r => (string)r))}");
            }
        }

        private static bool IsHard(string what) => what == "city";

        private IEnumerator Idle(JObject res)
        {
            float t0 = Time.realtimeSinceStartup;
            yield return Until(() => !CityDir.Busy && !CityDir.Planning, 60f, "designer idle");
            res["idleWaitMs"] = Math.Round((Time.realtimeSinceStartup - t0) * 1000f);
            if (_timedOut)
            {
                res["status"] = "tool-not-idle";
                res["refused"] = $"designer not idle after 60 s (busy {CityDir.Busy}, planning {CityDir.Planning})";
            }
        }

        private static void Totals(JObject res)
        {
            var t = new JObject();
            var timeouts = new JArray();
            void Walk(JObject s)
            {
                if (s["waits"] is JObject w) foreach (var p in w.Properties()) t[p.Name] = Math.Round(((double?)t[p.Name] ?? 0) + (double)p.Value);
                if (s["timeouts"] is JArray to) foreach (var x in to) timeouts.Add(x);
                foreach (var key in new[] { "shotRecord" }) if (s[key] is JObject n) Walk(n);
                foreach (var key in new[] { "shots", "placed", "sub" }) if (s[key] is JArray a) foreach (var n in a.OfType<JObject>()) Walk(n);
            }
            if (res["steps"] is JArray steps) foreach (var s in steps.OfType<JObject>()) Walk(s);
            res["waitsMs"] = t;
            res["timeouts"] = timeouts;
        }

        private IEnumerator Step(ScenarioState st, JObject step, JObject rec)
        {
            string what = (string)step["do"] ?? "";
            switch (what)
            {
                case "city": yield return StepCity(st, step, rec); break;
                case "camera": yield return StepCameraAndShot(st, step, rec); break;
                case "terrain": yield return StepTerrainMap(st, step, rec); break;
                case "shot": yield return StepShot(st, step, rec, (string)step["name"] ?? (string)step["shot"] ?? "shot" + rec["i"]); break;
                case "wait":
                    if (step["frames"] != null) yield return Frames((int)step["frames"]);
                    else yield return Seconds((float?)step["seconds"] ?? 1f);
                    break;
                case "setting": yield return StepSetting(st, step, rec); break;
                default: rec["error"] = "unknown step '" + what + "' (supported: city, camera, terrain, shot, wait, setting)"; break;
            }
        }

        // ───────────── readiness waits (recorded) ─────────────

        private IEnumerator WaitFor(JObject rec, string name, Func<bool> ready, float timeout)
        {
            float t0 = Time.realtimeSinceStartup;
            yield return Until(ready, timeout, name);
            Waited(rec, name, Time.realtimeSinceStartup - t0, _timedOut ? timeout : 0f);
        }

        private void Waited(JObject rec, string name, float seconds, float timedOutAfter)
        {
            var w = rec["waits"] as JObject ?? (JObject)(rec["waits"] = new JObject());
            w[name] = Math.Round(((double?)w[name] ?? 0) + seconds * 1000.0);
            if (timedOutAfter > 0f)
            {
                var t = rec["timeouts"] as JArray ?? (JArray)(rec["timeouts"] = new JArray());
                t.Add($"timed out waiting for {name} after {timedOutAfter:F0} s");
            }
        }

        private int TempCount()
        {
            if (_tempQuery == default) _tempQuery = _world.EntityManager.CreateEntityQuery(ComponentType.ReadOnly<global::Game.Tools.Temp>());
            return _tempQuery.CalculateEntityCount();
        }

        private static float StepPause(ScenarioState st) => st == null ? 0f : st.Pace == "human" ? 0.4f : st.Pace == "user" ? 0.05f : 0f;
    }
}
