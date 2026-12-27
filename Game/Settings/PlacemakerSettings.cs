// Placemaker — minimal mod settings: one rebindable hotkey opening the city designer panel (GPL-3.0).
//
// The hotkey goes through the game's own binding system so a conflict shows in the game's key
// overview instead of a silently dead shortcut. Default: Ctrl+Shift+A.

using System;
using Colossal.IO.AssetDatabase;
using Game.Input;
using Game.Modding;
using Game.Settings;

namespace Placemaker.Game.Settings
{
    [FileLocation("ModsSettings/Placemaker/Placemaker")]
    [SettingsUIGroupOrder(GroupKeys)]
    [SettingsUIShowGroupName(GroupKeys)]
    [SettingsUIKeyboardAction(ActionToggleTool, ActionType.Button)]
    public sealed class PlacemakerSettings : ModSetting
    {
        public const string SectionMain = "Main";
        public const string GroupKeys = "Keys";
        public const string ActionToggleTool = "ToggleTool";

        public PlacemakerSettings(IMod mod) : base(mod) { SetDefaults(); }

        [SettingsUIKeyboardBinding(BindingKeyboard.A, ActionToggleTool, ctrl: true, shift: true)]
        [SettingsUISection(SectionMain, GroupKeys)]
        public ProxyBinding ToggleToolBinding { get; set; }

        public override void SetDefaults() { }

        public override void Apply()
        {
            base.Apply();
        }
    }
}
