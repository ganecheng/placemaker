// Placemaker — tiny compatibility helpers for the retained build engine after the area-recipe
// layers were removed (GPL-3.0). Only referenced by the low-level engine; the whole-city
// planner never uses these area add-ons / park paths.

using Placemaker.Core;

namespace Placemaker.Core.Layers.AddOns
{
    public static class EdgeZoningAddOn
    {
        public const string LayerId = "addon.edgeZoning";
        public const string KindControl = "kind";
        public const string CutoutSetting = "cutout";
    }
}

namespace Placemaker.Core.Layers.Leisure
{
    public static class SportsParkLayer
    {
        public static int Migrate(RecipeStep step) => 0;
    }
}

namespace Placemaker.Core.Layers.Park
{
    public static class ParkPathNets
    {
        public static global::Placemaker.Core.AssetRef Trail(string id) => new global::Placemaker.Core.AssetRef(id);
    }
}
