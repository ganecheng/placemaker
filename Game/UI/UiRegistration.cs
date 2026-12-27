// Placemaker — registers the whole-city designer UI, the preview overlay and the mod settings
// (options page hotkey + localization). Called once from Mod.OnLoad.

using System;
using System.Collections.Generic;
using Colossal.IO.AssetDatabase;
using Game;
using Game.Input;
using Game.SceneFlow;
using Placemaker.Game.Localization;
using Placemaker.Game.Overlay;
using Placemaker.Game.Settings;

namespace Placemaker.Game.UI
{
    public static class UiRegistration
    {
        public static PlacemakerSettings Settings { get; private set; }

        public static void Register(UpdateSystem updateSystem, Mod mod)
        {
            ModPaths.Initialize(mod);

            Settings = new PlacemakerSettings(mod);
            try { AssetDatabase.global.LoadSettings(nameof(Placemaker), Settings, new PlacemakerSettings(mod)); }
            catch (Exception e) { Mod.Log.Warn("Placemaker: settings not loaded, using defaults: " + e.Message); }
            Settings.RegisterInOptionsUI();
            // Must run before any GetAction() (actions come from the ProxyBinding properties).
            Settings.RegisterKeyBindings();

            LocalizationLoader.Register(SettingsLocale);

            updateSystem.UpdateAt<PlacemakerUISystem>(SystemUpdatePhase.UIUpdate);
            updateSystem.UpdateAt<PlacemakerOverlaySystem>(SystemUpdatePhase.Rendering);
            // (V11) the filled block / lot / heat-map meshes are drawn by FilledPreviewSystem; it must be
            // registered in the rendering phase (after the overlay sets its layers each frame) or nothing fills.
            updateSystem.UpdateAt<FilledPreviewSystem>(SystemUpdatePhase.Rendering);
            Mod.Log.Info("Placemaker UI registered (hotkey Ctrl+Shift+A opens the city designer)");
        }

        public static void Unregister()
        {
            LocalizationLoader.Unregister();
            try { Settings?.UnregisterInOptionsUI(); } catch (Exception) { }
            Settings = null;
        }

        private static Dictionary<string, string> SettingsLocale(Dictionary<string, string> strings)
        {
            var s = Settings;
            var r = new Dictionary<string, string>();
            if (s == null) return r;
            string T(string key, string fallback) => strings.TryGetValue(key, out var v) ? v : fallback;
            r[s.GetSettingsLocaleID()] = T("Placemaker.Name", "Placemaker");
            r[s.GetOptionTabLocaleID(PlacemakerSettings.SectionMain)] = T("Placemaker.Settings.Tab.Main", "Placemaker");
            r[s.GetOptionGroupLocaleID(PlacemakerSettings.GroupKeys)] = T("Placemaker.Settings.Group.Keys", "Keys");
            r[s.GetBindingKeyLocaleID(PlacemakerSettings.ActionToggleTool)] = T("Placemaker.Settings.Action.ToggleTool", "Open / close city designer");
            r[s.GetBindingMapLocaleID()] = T("Placemaker.Name", "Placemaker");
            return r;
        }

        /// <summary>The global hotkey (polled by the UI system, which runs while the panel is closed).</summary>
        internal static ProxyAction ToggleAction
        {
            get
            {
                try { return Settings?.GetAction(PlacemakerSettings.ActionToggleTool); }
                catch (Exception) { return null; }
            }
        }

        internal static bool InGame
        {
            get
            {
                try { return GameManager.instance != null && (GameManager.instance.gameMode & GameMode.Game) != 0; }
                catch (Exception) { return false; }
            }
        }
    }
}
