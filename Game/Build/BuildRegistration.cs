// Placemaker — system registration of the build engine (the whole-city designer builds through
// BuildService) and the asset catalog the planner resolves prefabs with (GPL-3.0).

using Game;
using Placemaker.Game.Assets;
using Placemaker.Game.Groups;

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
            updateSystem.UpdateBefore<DecalOpacitySystem, global::Game.Prefabs.PrefabInitializeSystem>(SystemUpdatePhase.PrefabUpdate);
            updateSystem.UpdateBefore<OwnerAreaPrefabSystem, global::Game.Prefabs.PrefabInitializeSystem>(SystemUpdatePhase.PrefabUpdate);

            // ── Catalog ──────────────────────────────────────────────────────────────
            // UIUpdate ticks while the simulation is paused; AssetCatalogSystem resolves prefabs for planning.
            updateSystem.UpdateAt<AssetCatalogSystem>(SystemUpdatePhase.UIUpdate);

            // ── Build transaction ───────────────────────────────────────────────────────
            // ToolUpdate: tools run here and ToolOutputSystem reads the active tool's applyMode right
            // after. The service decides first, then the build tool hands the mode to the game.
            updateSystem.UpdateAt<BuildToolSystem>(SystemUpdatePhase.ToolUpdate);
            updateSystem.UpdateBefore<BuildService, BuildToolSystem>(SystemUpdatePhase.ToolUpdate);
            // Ghost preview: temporary surfaces are created in Modification1 and triangulated before ModificationEnd;
            // tagging them there (still Updated) lets AreaBatchSystem (PreCulling) render their material.
            updateSystem.UpdateAt<GhostSurfaceSystem>(SystemUpdatePhase.ModificationEnd);

            // ── Groups ─────────────────────────────────────────────────────────────────
            // Removal marks Deleted in PreTool: SubElementDeleteSystem (PostTool) cascades and
            // Game.Net.ReferencesSystem (Modification2B) clears node references in the same frame
            // (RESEARCH-NOTES 11–12).
            updateSystem.UpdateAt<GroupRemovalSystem>(SystemUpdatePhase.PreTool);
            // ModificationEnd: deleted members of this frame still exist (CleanUp is at frame end), so
            // carrier SubNet links are dropped before anything reads them next frame; runs while paused.
            updateSystem.UpdateAt<GroupRegistrySystem>(SystemUpdatePhase.ModificationEnd);
        }
    }
}
