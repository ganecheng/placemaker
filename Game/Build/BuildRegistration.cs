// Placemaker — system registration of the build engine (the whole-city designer builds through
// BuildService) and the asset catalog the planner resolves prefabs with (GPL-3.0).

using Game;
using Placemaker.Game.Assets;

namespace Placemaker.Game.Build
{
    public static class BuildRegistration
    {
        public static void Register(UpdateSystem updateSystem)
        {
            // ── Prefabs ──────────────────────────────────────────────────────────────
            // Runtime prefabs must be added in PrefabUpdate BEFORE PrefabInitializeSystem, or they
            // miss Initialize/LateInitialize and never get an archetype (RESEARCH-NOTES 1).
            updateSystem.UpdateBefore<SurfaceCloneSystem, global::Game.Prefabs.PrefabInitializeSystem>(SystemUpdatePhase.PrefabUpdate);

            // ── Catalog ──────────────────────────────────────────────────────────────
            // UIUpdate ticks while the simulation is paused; AssetCatalogSystem resolves prefabs for planning.
            updateSystem.UpdateAt<AssetCatalogSystem>(SystemUpdatePhase.UIUpdate);

            // ── Build transaction ───────────────────────────────────────────────────────
            // ToolUpdate: tools run here and ToolOutputSystem reads the active tool's applyMode right
            // after. The service decides first, then the build tool hands the mode to the game.
            updateSystem.UpdateAt<BuildToolSystem>(SystemUpdatePhase.ToolUpdate);
            updateSystem.UpdateBefore<BuildService, BuildToolSystem>(SystemUpdatePhase.ToolUpdate);
        }
    }
}
