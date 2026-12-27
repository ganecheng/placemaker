// Placemaker — UI bindings for the city designer panel (GPL-3.0).
//
// One JSON value ("Placemaker/city") carries the whole three-step state (templates, design,
// planning progress, preview counts, ordered build progress) as a string because CS2's UI
// bindings do not take raw arrays. Triggers drive the designer through Game.Services.City.

using System;
using Colossal.UI.Binding;
using Game;
using Game.UI;
using Placemaker.Game.City;
using Placemaker.Game.Settings;
using UnityEngine.Scripting;

namespace Placemaker.Game.UI
{
    public sealed class PlacemakerUISystem : UISystemBase
    {
        public const string Group = "Placemaker";

        private CityDirectorSystem _city;
        private ValueBinding<string> _cityValue;
        private string _cityJson = "";
        private int _cityVersionStamp = int.MinValue;
        private float _cityPushAt = -10f;
        private int _frame;

        [Preserve]
        protected override void OnCreate()
        {
            base.OnCreate();
            _city = World.GetOrCreateSystemManaged<CityDirectorSystem>();
            AddBinding(_cityValue = new ValueBinding<string>(Group, "city", "{}"));
            Trigger("toggleTool", Toggle);
            Trigger("close", () => SetView(false));
            Trigger<bool>("cityView", SetView);
            Trigger<string>("cityTemplate", id => _city?.SelectTemplate(id));
            Trigger<string>("cityDesign", json => _city?.SetDesign(json));
            Trigger<string>("citySaveTemplate", name => _city?.SaveTemplate(name));
            Trigger<string>("cityDeleteTemplate", id => _city?.DeleteTemplate(id));
            Trigger("cityPreview", () => _city?.StartPlanning());
            Trigger("cityPlanCancel", () => _city?.CancelPlanning());
            Trigger("cityBuild", () => _city?.StartJob());
            Trigger("cityBuildCancel", () => _city?.CancelJob());
            Trigger("cityToDesign", () => _city?.EnterDesign());
            Trigger("cityHeat", () => _city?.ToggleOverlayHeat());
        }

        private void Toggle() => SetView(_city == null || !_city.ViewOpen);

        private void SetView(bool open) => _city?.SetView(open);

        // Every trigger is wrapped: an exception from a UI call must never escape into the binding layer.
        private void Trigger(string name, Action a) =>
            AddBinding(new TriggerBinding(Group, name, () => Safe(name, a)));
        private void Trigger<T>(string name, Action<T> a) =>
            AddBinding(new TriggerBinding<T>(Group, name, x => Safe(name, () => a(x))));

        private static void Safe(string name, Action a)
        {
            try { a(); }
            catch (Exception e) { Mod.Log.Error(e, "Placemaker: UI trigger '" + name + "' failed"); }
        }

        [Preserve]
        protected override void OnUpdate()
        {
            base.OnUpdate();
            _frame++;
            try
            {
                PollHotkey();
                PushCity();
            }
            catch (Exception e)
            {
                if (_frame % 600 == 1) Mod.Log.Error(e, "Placemaker: UI update failed");
            }
        }

        private void PollHotkey()
        {
            var a = UiRegistration.ToggleAction;
            if (a == null) return;
            if (!a.shouldBeEnabled) a.shouldBeEnabled = true;
            if (a.WasPerformedThisFrame() && UiRegistration.InGame) Toggle();
        }

        private void PushCity()
        {
            if (_city == null) return;
            int ver = _city.Version;
            bool changed = ver != _cityVersionStamp;
            float now = UnityEngine.Time.realtimeSinceStartup;
            bool live = _city.Busy || _city.Planning;
            // Push at once on events; while planning/building refresh elapsed / ETA / progress 4×/s.
            if (!changed && !(live && now - _cityPushAt >= 0.25f) && _frame % 30 != 0) return;
            _cityVersionStamp = ver;
            _cityPushAt = now;
            string json = _city.StateJson();
            if (json == _cityJson) return;
            _cityJson = json;
            _cityValue.Update(json);
        }
    }
}
