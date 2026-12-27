// Placemaker UI entry: the whole-city designer panel (Design → Preview → Build) and its toolbar
// launcher. Each registration is isolated so one failure does not cost the other.
import { ModRegistrar } from "cs2/modding";
import { initializeVanilla } from "./lib/vanilla";
import { PlacemakerRoot } from "./components/CityPanel";
import { Launcher } from "./components/Launcher";

const register: ModRegistrar = (moduleRegistry) => {
    try {
        initializeVanilla(moduleRegistry);
    } catch (e) {
        console.error("[Placemaker] vanilla component lookup failed; using built-in fallbacks.", e);
    }
    try {
        moduleRegistry.append("Game", PlacemakerRoot);
    } catch (e) {
        console.error("[Placemaker] could not add the panel.", e);
    }
    try {
        moduleRegistry.append("GameTopLeft", Launcher);
    } catch (e) {
        console.error("[Placemaker] could not add the toolbar button.", e);
    }
};

export default register;
