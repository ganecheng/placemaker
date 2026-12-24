// Placemaker — registration of the city-mode workstream (V1). Called once from Mod.OnLoad.
// UIUpdate ticks every frame, also while the simulation is paused; the director must run before the
// UI system pushes the state JSON.

using Game;

namespace Placemaker.Game.City
{
    public static class CityRegistration
    {
        public static void Register(UpdateSystem updateSystem)
        {
            updateSystem.UpdateBefore<CityDirectorSystem, Placemaker.Game.UI.PlacemakerUISystem>(SystemUpdatePhase.UIUpdate);
            // spawns the utility buildings as permanent game entities (their prefab sub-nets and child objects included),
            // in Modification1 right before GenerateObjectsSystem consumes the definitions (runs while the game is paused)
            updateSystem.UpdateBefore<CityUtilitySpawnSystem, global::Game.Tools.GenerateObjectsSystem>(SystemUpdatePhase.Modification1);
        }
    }
}
