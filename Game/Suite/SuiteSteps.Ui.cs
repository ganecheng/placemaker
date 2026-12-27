// Game runner: driving the city designer panel like a person does (GPL-3.0).
//
// UiAct looks for the panel element by data-testid (clicking it through the UI view), else fires the panel's
// own trigger (engine.trigger('Placemaker.<name>', ...)), and falls back to the service call only when no UI
// view is available. Each action records which path it took under rec["ui"].

using System;
using System.Collections;
using Newtonsoft.Json.Linq;
using Placemaker.Core.Suite;
using Placemaker.Game.UI;
using Unity.Mathematics;
using UnityEngine;

namespace Placemaker.Game.Suite
{
    public sealed partial class SuiteRunner
    {
        private float2 Pt(JToken t, SuiteBlock b, bool abs) =>
            t is JArray a && a.Count >= 2 ? (abs ? new float2((float)a[0], (float)a[1]) : b.Center + new float2((float)a[0], (float)a[1])) : b.Center;

        private float3 P3(float2 p) => new float3(p.x, _fixture.H(p.x, p.y), p.y);

        private static (float2 Min, float2 Max) Bounds(float2[] ring, float margin)
        {
            float2 min = ring[0], max = ring[0];
            foreach (var p in ring) { min = math.min(min, p); max = math.max(max, p); }
            return (min - margin, max + margin);
        }

        private IEnumerator UiRun(string body, Action<JObject> done, int frames = 40)
        {
            var ui = SuiteUiSystem.Instance;
            if (ui == null) { done(null); yield break; }
            int id = ui.Run(body);
            if (id < 0) { done(null); yield break; }
            for (int i = 0; i < frames; i++)
            {
                yield return null;
                var r = ui.Take(id);
                if (r != null) { done(r); yield break; }
            }
            done(null);
        }

        private IEnumerator UiAct(ScenarioState st, JObject rec, string label, string testId, string trigger, object[] args,
            Func<bool> effect, Action direct, bool mustChange = true, int effectFrames = 20)
        {
            var log = rec["ui"] as JArray ?? (JArray)(rec["ui"] = new JArray());
            var entry = new JObject { ["action"] = label };
            log.Add(entry);
            if (effect != null && effect())
            {
                entry["path"] = "none (already so)";
                yield break;
            }
            if (SuiteUiSystem.Available)
            {
                if (testId != null)
                {
                    JObject reply = null;
                    yield return UiRun(SuiteUiSystem.ElementJs(testId, click: false), r => reply = r);
                    var v = reply?["value"] as JObject;
                    if (v != null && ((bool?)v["found"] ?? false))
                    {
                        entry["element"] = testId;
                        entry["shown"] = (string)v["text"];
                        if ((bool?)v["disabled"] ?? false) entry["shownDisabled"] = true;
                        JObject clicked = null;
                        yield return UiRun(SuiteUiSystem.ElementJs(testId, click: true), r => clicked = r);
                        entry["click"] = (string)clicked?["value"]?["clicked"];
                        for (int i = 0; i < effectFrames && (effect == null || !effect()); i++) yield return null;
                        if (effect == null || effect()) { entry["path"] = "click"; yield break; }
                        entry["clickNoEffect"] = true;
                        if ((bool?)entry["shownDisabled"] == true)
                        {
                            entry["path"] = "click (greyed, no effect)";
                            if (mustChange) rec["error"] = $"'{label}' is greyed out in the panel and pressing it does nothing: {(string)v["text"]}";
                            yield break;
                        }
                    }
                    else if (v != null) entry["element"] = testId + " (not on screen)";
                }
                if (trigger != null && SuiteUiSystem.Available)
                {
                    JObject reply = null;
                    yield return UiRun(SuiteUiSystem.TriggerJs(trigger, args ?? Array.Empty<object>()), r => reply = r);
                    if (reply != null && ((bool?)reply["ok"] ?? false))
                    {
                        for (int i = 0; i < effectFrames && (effect == null || !effect()); i++) yield return null;
                        if (effect == null || effect()) { entry["path"] = "trigger"; yield break; }
                        entry["triggerNoEffect"] = true;
                    }
                    else entry["trigger"] = reply == null ? "no reply" : (string)reply["error"];
                }
            }
            if (direct != null)
            {
                direct();
                for (int i = 0; i < effectFrames && (effect == null || !effect()); i++) yield return null;
                entry["path"] = SuiteUiSystem.Available ? "direct (the panel path had no effect)" : "direct (UI view unavailable)";
            }
            if (effect != null && !effect() && mustChange)
                rec["error"] = $"'{label}' changed nothing" + ((bool?)entry["shownDisabled"] == true ? $" (the panel shows it disabled: {(string)entry["shown"]})" : "");
        }

        /// <summary>A Placemaker option (the Options page), set through the settings object and read back.</summary>
        private IEnumerator StepSetting(ScenarioState st, JObject step, JObject rec)
        {
            string name = (string)step["name"];
            var s = UiRegistration.Settings;
            var prop = s?.GetType().GetProperty(name ?? "");
            if (s == null || prop == null || !prop.CanWrite) { rec["error"] = $"unknown setting '{name}'"; yield break; }
            try
            {
                var v = step["value"].ToObject(prop.PropertyType);
                prop.SetValue(s, v);
                s.ApplyAndSave();
                var got = prop.GetValue(s);
                rec["effective"] = JToken.FromObject(got);
                if (!Equals(got, v)) rec["error"] = $"setting {name} reads {got} after setting {v}";
            }
            catch (Exception e) { rec["error"] = $"setting {name}: {e.Message}"; }
            yield return Frames(2);
        }
    }
}
