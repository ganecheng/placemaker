// City mode (V2) panel — choose scope -> plan (background) -> review plan -> build -> summary.
// Shown inside the Placemaker panel frame while the player is on the city page or a plan/build runs.
import React from "react";
import classNames from "classnames";
import { CityBuildView, CityChunkView, CityDensity, CityOptionsView, CityPlanView, CityScopeKind, CityState, CityStyle } from "../contract";
import { act } from "../lib/bindings";
import { useT } from "../lib/l10n";
import { Btn, Segmented } from "../components/common";
import s from "./city.module.scss";

/** Seconds -> "m:ss". */
function clock(seconds: number): string {
    const total = Math.max(0, Math.floor((seconds || 0) + 0.0001));
    const m = Math.floor(total / 60);
    const ss = total % 60;
    return `${m}:${ss < 10 ? "0" : ""}${ss}`;
}

function num(v: number): string {
    return Math.round(v || 0).toLocaleString("en-US");
}

function dec(v: number, digits = 1): string {
    const k = Math.pow(10, digits);
    return (Math.round((v || 0) * k) / k).toLocaleString("en-US", { minimumFractionDigits: digits, maximumFractionDigits: digits });
}

function scopeSizeM(kind: CityScopeKind): number {
    return kind === "map" ? 14336 : kind === "region" ? 1800 : kind === "two" ? 1200 : 600;
}

export const CityStage = ({ city }: { city: CityState }) => {
    const { t, tl } = useT();
    const stage = city.stage;
    const plan = city.plan;
    const build = city.build;
    const planning = city.planning;
    const scope = city.scope;
    const opts: CityOptionsView = city.options ?? { density: "balanced", style: "balanced", seed: 0, services: true, parks: true, edgeMarginM: 0 };
    const [helpOpen, setHelpOpen] = React.useState(false);

    const scopeLabel = (k: CityScopeKind): string =>
        k === "map"
            ? t("Placemaker.UI.City.Scope.mapLabel", "Whole map")
            : k === "region"
              ? t("Placemaker.UI.City.Scope.regionLabel", "Region")
              : k === "two"
                ? t("Placemaker.UI.City.Scope.twoLabel", "2 × 2 tiles")
                : t("Placemaker.UI.City.Scope.tileLabel", "One tile");

    const densityLabel = (d: CityDensity): string =>
        d === "sparse"
            ? t("Placemaker.UI.City.Density.sparse", "Sparse")
            : d === "dense"
              ? t("Placemaker.UI.City.Density.dense", "Dense")
              : t("Placemaker.UI.City.Density.balanced", "Balanced");

    const styleLabel = (s: CityStyle): string =>
        s === "auto"
            ? t("Placemaker.UI.City.Style.auto", "Match theme")
            : s === "compact"
              ? t("Placemaker.UI.City.Style.compact", "Compact")
              : s === "garden"
                ? t("Placemaker.UI.City.Style.garden", "Garden")
                : t("Placemaker.UI.City.Style.balanced", "Balanced");

    const taskLabel = (task: string | undefined): string =>
        task === "external"
            ? t("Placemaker.UI.City.Task.external", "outside rail & power links")
            : task === "buildings"
              ? t("Placemaker.UI.City.Task.buildings", "utilities & services")
              : task === "amenities"
                ? t("Placemaker.UI.City.Task.amenities", "parks & squares")
                : task === "roads"
                  ? t("Placemaker.UI.City.Task.roads", "roads & zoning")
                  : "";

    const km = (v: number): string => t("Placemaker.UI.City.KmValue", "{0} km", [dec(v)]);

    const familyLabel = (id: string): string => {
        switch (id) {
            case "residential":
                return t("Placemaker.UI.City.ZoneGroup.residential", "Homes");
            case "commercial":
                return t("Placemaker.UI.City.ZoneGroup.commercial", "Shops");
            case "office":
                return t("Placemaker.UI.City.ZoneGroup.office", "Offices");
            case "mixed":
                return t("Placemaker.UI.City.ZoneGroup.mixed", "Mixed");
            case "industrial":
                return t("Placemaker.UI.City.ZoneGroup.industrial", "Industry");
            default:
                return id;
        }
    };

    const scopeChooser = (
        <div className={s.scopeBlock}>
            <div className={s.scopeLabel}>{t("Placemaker.UI.City.ScopeLabel", "Area to plan")}</div>
            <Segmented
                value={scope.kind}
                stretch
                testId="city-scope"
                options={[
                    { value: "tile", label: t("Placemaker.UI.City.Scope.tile", "One tile"), description: t("Placemaker.UI.City.Scope.tileTip", "600 m square around the current view.") },
                    { value: "two", label: t("Placemaker.UI.City.Scope.two", "2 × 2 tiles"), description: t("Placemaker.UI.City.Scope.twoTip", "1,200 m square around the current view.") },
                    { value: "region", label: t("Placemaker.UI.City.Scope.region", "Region"), description: t("Placemaker.UI.City.Scope.regionTip", "1,800 m square around the current view.") },
                    { value: "map", label: t("Placemaker.UI.City.Scope.map", "Whole map"), description: t("Placemaker.UI.City.Scope.mapTip", "The whole 14.3 km map; highway to the road connections at the map edge.") },
                ]}
                onChange={(v) => act.setCityScope(v as CityScopeKind)}
            />
            <div className={s.scopeHint} data-testid="city-scope-size">
                {t("Placemaker.UI.City.ScopeSize", "Selected: {0} × {1} m", [num(scope.sizeM), num(scope.sizeM)])}
                {scope.kind !== "map" ? " · " + t("Placemaker.UI.City.ScopeCenter", "centred on the current view") : ""}
            </div>
        </div>
    );

    const optionsBlock = (
        <div className={s.card} data-testid="city-options">
            <div className={s.scopeLabel}>{t("Placemaker.UI.City.OptionsLabel", "Plan options")}</div>
            <div className={s.optRow}>
                <span className={s.rowLabel}>{t("Placemaker.UI.City.OptionDensity", "Density")}</span>
                <Segmented
                    value={opts.density}
                    testId="city-density"
                    options={[
                        { value: "sparse", label: t("Placemaker.UI.City.Density.sparse", "Sparse"), description: t("Placemaker.UI.City.Density.sparseTip", "Smaller town centres, more low-rise outer blocks.") },
                        { value: "balanced", label: t("Placemaker.UI.City.Density.balanced", "Balanced"), description: t("Placemaker.UI.City.Density.balancedTip", "The default mix of cores, inner blocks and outer blocks.") },
                        { value: "dense", label: t("Placemaker.UI.City.Density.dense", "Dense"), description: t("Placemaker.UI.City.Density.denseTip", "Larger town centres with more high-density blocks.") },
                    ]}
                    onChange={(v) => act.setCityDensity(v as CityDensity)}
                />
            </div>
            <div className={s.optRow}>
                <span className={s.rowLabel}>{t("Placemaker.UI.City.OptionStyle", "City style")}</span>
                <Segmented
                    value={opts.style}
                    testId="city-style"
                    options={[
                        { value: "auto", label: t("Placemaker.UI.City.Style.auto", "Match theme"), description: t("Placemaker.UI.City.Style.autoTip", "Follows the city's theme: European -> compact towns, others -> balanced.") },
                        { value: "balanced", label: t("Placemaker.UI.City.Style.balanced", "Balanced"), description: t("Placemaker.UI.City.Style.balancedTip", "Standard town size and one park / square per chunk.") },
                        { value: "compact", label: t("Placemaker.UI.City.Style.compact", "Compact"), description: t("Placemaker.UI.City.Style.compactTip", "Smaller town squares, faster to build.") },
                        { value: "garden", label: t("Placemaker.UI.City.Style.garden", "Garden"), description: t("Placemaker.UI.City.Style.gardenTip", "More reserved blocks and up to two parks / squares per chunk.") },
                    ]}
                    onChange={(v) => act.setCityStyle(v as CityStyle)}
                />
            </div>
            <div className={s.optRow}>
                <span className={s.rowLabel}>{t("Placemaker.UI.City.OptionSeed", "Variation seed")}</span>
                <input
                    className={s.seedInput}
                    data-testid="city-seed"
                    type="number"
                    min={0}
                    max={999999}
                    value={opts.seed}
                    onChange={(e) => act.setCitySeed(Number(e.target.value) || 0)}
                />
            </div>
            <div className={s.optRow}>
                <span className={s.rowLabel}>{t("Placemaker.UI.City.OptionServices", "City services")}</span>
                <Segmented
                    value={opts.services ? "on" : "off"}
                    testId="city-on-services"
                    options={[
                        { value: "on", label: t("Placemaker.UI.City.On", "On") },
                        { value: "off", label: t("Placemaker.UI.City.Off", "Off") },
                    ]}
                    onChange={(v) => act.setCityServices(v === "on")}
                />
            </div>
            <div className={s.optRow}>
                <span className={s.rowLabel}>{t("Placemaker.UI.City.OptionParks", "Parks & squares")}</span>
                <Segmented
                    value={opts.parks ? "on" : "off"}
                    testId="city-on-parks"
                    options={[
                        { value: "on", label: t("Placemaker.UI.City.On", "On") },
                        { value: "off", label: t("Placemaker.UI.City.Off", "Off") },
                    ]}
                    onChange={(v) => act.setCityParks(v === "on")}
                />
            </div>
            <div className={s.optRow}>
                <span className={s.rowLabel}>{t("Placemaker.UI.City.OptionMargin", "Edge margin (m)")}</span>
                <input
                    className={s.seedInput}
                    data-testid="city-edge-margin"
                    type="number"
                    min={0}
                    max={1500}
                    step={10}
                    value={opts.edgeMarginM}
                    title={t("Placemaker.UI.City.OptionMarginTip", "Distance kept clear from the map / scope edge. 0 = scope default: whole map 500 m, region 100 m, 2 × 2 tiles 80 m, one tile 30 m.")}
                    onChange={(e) => act.setCityEdgeMargin(Math.max(0, Math.round(Number(e.target.value) || 0)))}
                />
            </div>
            <div className={s.subRow}>
                {t("Placemaker.UI.City.OptionsNote", "Changing an option clears a reviewed plan. Seed changes industrial / reserved blocks and the park / square mix; edge margin 0 = scope default (whole map 500 m · region 100 m · 2 × 2 80 m · tile 30 m).")}
            </div>
        </div>
    );

    const helpCard = (
        <div className={s.card} data-testid="city-help">
            <div className={s.optRow}>
                <span className={s.rowLabel}>{t("Placemaker.UI.City.HelpTitle", "How City mode works")}</span>
                <Btn
                    className={s.actionBtn}
                    variant="ghost"
                    label={helpOpen ? t("Placemaker.UI.City.HelpHide", "Hide help") : t("Placemaker.UI.City.HelpShow", "Show help")}
                    onClick={() => setHelpOpen(!helpOpen)}
                    testId="city-help-toggle"
                />
            </div>
            {helpOpen ? (
                <>
                    <div className={s.note}>{t("Placemaker.UI.City.HelpScope", "1 · Choose an area: one 600 m tile, 2 × 2 tiles (1.2 km), a 1.8 km region around the camera, or the whole 14.3 km map. The whole map builds a grid of towns joined by collector connectors to the road connections at the map edge.")}</div>
                    <div className={s.note}>{t("Placemaker.UI.City.HelpPlan", "2 · Plan: the planner makes a road skeleton (highway, arterials, collectors, local streets), blocks and their land use, water pumps / sewage outlets / power plants on reserved blocks, city services, and parks / squares. Review the map preview and the summary numbers.")}</div>
                    <div className={s.note}>{t("Placemaker.UI.City.HelpOptions", "3 · Options: density controls how much of each town is high density; city style changes town size / how many parks are kept (Match theme follows the city's theme: European -> compact); seed varies reserved / industrial blocks and the park / square mix; services and parks can be switched off for a roads-and-zones-only city.")}</div>
                    <div className={s.note}>{t("Placemaker.UI.City.HelpBuild", "4 · Build: the sandbox is switched on (all unlocked, unlimited money, all map tiles) and the game pauses. Chunks build one by one — roads and zoning, then utility / service buildings, then parks and squares. Progress shows every chunk and category; a failed chunk is isolated and listed; Cancel keeps the chunks already built and restores the game speed.")}</div>
                    <div className={s.note}>{t("Placemaker.UI.City.HelpGrow", "5 · Grow: after the build the game runs again and the vanilla simulation grows the city. Services and utilities need workers, so give the city time and keep water / power / sewage in mind.")}</div>
                    <div className={s.note}>{t("Placemaker.UI.City.HelpLimits", "Highway underpasses, edge margin, outside rail and outside power: V9 sends ordinary roads under the highway (ramp — tunnel — ramp, the tunnel still carries water, sewage and low-voltage power) while the highway stays continuous with no at-grade crossing; V8 keeps normal roads, blocks and buildings away from the map / scope border, with only dedicated links reaching the outside road, train and high-voltage connections. A planning check reports overlaps / invalid shapes (0 / 0 required). Known limits: V9 has no highway ramps / interchanges and no water bridges, so water-separated fragments that only joined through at-grade highway junctions may be pruned; on steep maps a connector road, shoreline outlet or outside link may not merge into the city network; parks and squares can cause a short frame pause. The city preview and the built result are both reported honestly.")}</div>
                </>
            ) : null}
        </div>
    );

    const roadsRow = (p: CityPlanView) => (
        <>
            <div className={s.row}>
                <span className={s.rowLabel}>{t("Placemaker.UI.City.PlanRoads", "Roads")}</span>
                <span className={s.rowValue} data-testid="city-sum-roads">
                    {km(p.roadKm)}
                </span>
            </div>
            <div className={s.subRow} data-testid="city-sum-roads-by">
                {t("Placemaker.UI.City.PlanRoadsBy", "highway {0} / arterial {1} / collector {2} / local {3}", [
                    km(p.highwayKm),
                    km(p.arterialKm),
                    km(p.collectorKm),
                    km(p.localKm),
                ])}
            </div>
        </>
    );

    const skipText = (p: CityPlanView): string => {
        if (p.cells <= 0) return t("Placemaker.UI.City.SkippedNone", "nothing skipped");
        const area =
            p.skippedAreaM2 >= 1e6
                ? t("Placemaker.UI.City.AreaKm2", "{0} km²", [dec(p.skippedAreaM2 / 1e6, 2)])
                : p.skippedAreaM2 >= 1e4
                  ? t("Placemaker.UI.City.AreaHa", "{0} ha", [dec(p.skippedAreaM2 / 1e4, 1)])
                  : t("Placemaker.UI.City.AreaM2", "{0} m²", [num(p.skippedAreaM2)]);
        return t("Placemaker.UI.City.PlanSkippedDetail", "margin {6} · water {0} · steep {1} · obstacle {2} · isolated {3} · highway {4} cells ({5})", [
            p.skippedWater,
            p.skippedSteep,
            p.skippedObstacle,
            p.skippedIsolated,
            p.skippedHighway,
            area,
            p.skippedMargin ?? 0,
        ]);
    };

    const planCard = (p: CityPlanView) => (
        <div className={s.card} data-testid="city-plan-summary">
            <div className={s.row}>
                <span className={s.rowLabel}>{t("Placemaker.UI.City.PlanScope", "Scope")}</span>
                <span className={s.rowValue} data-testid="city-sum-scope">
                    {scopeLabel(p.scopeKind) + " · " + t("Placemaker.UI.City.ScopeValue", "{0} × {1} m", [num(scopeSizeM(p.scopeKind)), num(scopeSizeM(p.scopeKind))])}
                </span>
            </div>
            {p.center ? (
                <div className={s.row}>
                    <span className={s.rowLabel}>{t("Placemaker.UI.City.PlanCenter", "Centre")}</span>
                    <span className={s.rowValue} data-testid="city-sum-center">
                        ({num(p.center[0])}, {num(p.center[1])})
                    </span>
                </div>
            ) : null}
            {p.density || p.style ? (
                <div className={s.row}>
                    <span className={s.rowLabel}>{t("Placemaker.UI.City.PlanOptions", "Plan options")}</span>
                    <span className={s.rowValue} data-testid="city-sum-options">
                        {[
                            p.density ? densityLabel(p.density) : "",
                            p.style ? styleLabel(p.style) : "",
                            t("Placemaker.UI.City.PlanSeed", "seed {0}", [String(p.seed ?? 0)]),
                            p.services === false ? t("Placemaker.UI.City.OptionServicesOff", "services off") : "",
                            p.parks === false ? t("Placemaker.UI.City.OptionParksOff", "parks off") : "",
                        ]
                            .filter((x) => x.length > 0)
                            .join(" · ")}
                    </span>
                </div>
            ) : null}
            {typeof p.edgeMarginM === "number" && p.edgeMarginM > 0 ? (
                <div className={s.row}>
                    <span className={s.rowLabel}>{t("Placemaker.UI.City.PlanMargin", "Edge margin")}</span>
                    <span className={s.rowValue} data-testid="city-sum-margin">
                        {t("Placemaker.UI.City.MarginValue", "{0} m · {1} margin cells skipped", [num(p.edgeMarginM), num(p.skippedMargin ?? 0)])}
                    </span>
                </div>
            ) : null}
            {roadsRow(p)}
            <div className={s.row}>
                <span className={s.rowLabel}>{t("Placemaker.UI.City.PlanBlocks", "Blocks")}</span>
                <span className={s.rowValue} data-testid="city-sum-blocks">
                    {num(p.blocks)}
                </span>
            </div>
            {p.reservedBlocks > 0 ? (
                <div className={s.row}>
                    <span className={s.rowLabel}>{t("Placemaker.UI.City.PlanReserved", "Reserved for parks / services")}</span>
                    <span className={s.rowValue} data-testid="city-sum-reserved">
                        {t("Placemaker.UI.City.ReservedBlocksValue", "{0} blocks", [num(p.reservedBlocks)])}
                    </span>
                </div>
            ) : null}
            <div className={s.row}>
                <span className={s.rowLabel}>{t("Placemaker.UI.City.PlanChunks", "Build chunks")}</span>
                <span className={s.rowValue} data-testid="city-sum-chunks">
                    {num(p.chunks)}
                </span>
            </div>
            {p.towns > 0 || p.skippedRural > 0 ? (
                <div className={s.row}>
                    <span className={s.rowLabel}>{t("Placemaker.UI.City.PlanTowns", "Towns")}</span>
                    <span className={s.rowValue} data-testid="city-sum-towns">
                        {t("Placemaker.UI.City.TownsValue", "{0} towns · {1} connector(s) · {2} rural cells skipped", [
                            num(p.towns),
                            num(p.connectors),
                            num(p.skippedRural),
                        ])}
                    </span>
                </div>
            ) : null}
            <div className={s.row}>
                <span className={s.rowLabel}>{t("Placemaker.UI.City.PlanItems", "Road items")}</span>
                <span className={s.rowValue} data-testid="city-sum-items">
                    {t("Placemaker.UI.City.ItemsValue", "{0} items", [num(p.items)])}
                </span>
            </div>
            <div className={s.row}>
                <span className={s.rowLabel}>{t("Placemaker.UI.City.PlanZoning", "Zoning")}</span>
                <span className={s.rowValue} data-testid="city-sum-zones">
                    {t("Placemaker.UI.City.ZoneCellsValue", "{0} cells", [num(p.zoningCells)])}
                </span>
            </div>
            {p.zoneMix && p.zoneMix.length > 0
                ? (() => {
                      const total = p.zoneMix.reduce((a, z) => a + z.cells, 0) || 1;
                      return (
                          <div className={s.subRow} data-testid="city-sum-zones-by">
                              {p.zoneMix.map((z, i) => (
                                  <span key={z.kind}>
                                      {i > 0 ? " · " : ""}
                                      {t("Placemaker.UI.City.ZoneShare", "{0} {1}%", [familyLabel(z.kind), dec((z.cells / total) * 100, 0)])}
                                  </span>
                              ))}
                          </div>
                      );
                  })()
                : null}
            {p.utilityWater + p.utilitySewage + p.utilityPower > 0 || p.utilityUnmet > 0 ? (
                <>
                    <div className={s.row}>
                        <span className={s.rowLabel}>{t("Placemaker.UI.City.PlanWaterSupply", "Water supply")}</span>
                        <span className={s.rowValue} data-testid="city-sum-water">
                            {t("Placemaker.UI.City.UtilityWaterValue", "{0} pumps · {1} / {2}", [
                                num(p.utilityWater),
                                num(p.utilityWaterCapacity),
                                num(p.utilityWaterDemand),
                            ])}
                        </span>
                    </div>
                    <div className={s.row}>
                        <span className={s.rowLabel}>{t("Placemaker.UI.City.PlanSewage", "Sewage")}</span>
                        <span className={s.rowValue} data-testid="city-sum-sewage">
                            {t("Placemaker.UI.City.UtilitySewageValue", "{0} outlets · {1} / {2}", [
                                num(p.utilitySewage),
                                num(p.utilitySewageCapacity),
                                num(p.utilityWaterDemand),
                            ])}
                        </span>
                    </div>
                    <div className={s.row}>
                        <span className={s.rowLabel}>{t("Placemaker.UI.City.PlanPower", "Power")}</span>
                        <span className={s.rowValue} data-testid="city-sum-power">
                            {t("Placemaker.UI.City.UtilityPowerValue", "{0} plants · {1} / {2}", [
                                num(p.utilityPower),
                                num(p.utilityPowerCapacity),
                                num(p.utilityPowerDemand),
                            ])}
                        </span>
                    </div>
                    <div className={s.subRow}>{t("Placemaker.UI.City.PlanUtilityNote", "Capacity / estimated need (planning units); ordinary roads carry water, sewage and power.")}</div>
                    {p.utilityUnmet > 0 ? (
                        <div className={classNames(s.subRow, s.bad)} data-testid="city-sum-unmet">
                            {t("Placemaker.UI.City.PlanUtilityUnmet", "{0} utility sites missing", [num(p.utilityUnmet)])}
                        </div>
                    ) : null}
                </>
            ) : null}
            {p.servicesFire + p.servicesPolice + p.servicesHealth + p.servicesEducation + p.servicesGarbage + p.servicesDeathcare + p.servicesPark + p.serviceUnmet > 0 ? (
                <>
                    <div className={s.row}>
                        <span className={s.rowLabel}>{t("Placemaker.UI.City.PlanServices", "City services")}</span>
                        <span className={s.rowValueWrap} data-testid="city-sum-services">
                            {t("Placemaker.UI.City.ServiceValue", "fire {0} · police {1} · health {2} · schools {3} · garbage {4} · deathcare {5} · parks {6}", [
                                num(p.servicesFire),
                                num(p.servicesPolice),
                                num(p.servicesHealth),
                                num(p.servicesEducation),
                                num(p.servicesGarbage),
                                num(p.servicesDeathcare),
                                num(p.servicesPark),
                            ])}
                        </span>
                    </div>
                    <div className={s.subRow} data-testid="city-sum-service-note">
                        {t("Placemaker.UI.City.PlanServiceNote", "Sized for {0} residents and {1} jobs (planning units), placed on reserved blocks.", [
                            num(p.serviceResidents),
                            num(p.serviceJobs),
                        ])}
                    </div>
                    {p.serviceUnmet > 0 ? (
                        <div className={classNames(s.subRow, s.bad)} data-testid="city-sum-service-unmet">
                            {t("Placemaker.UI.City.PlanServiceUnmet", "{0} service buildings could not be sited on reserved blocks", [num(p.serviceUnmet)])}
                        </div>
                    ) : null}
                </>
            ) : null}
            {p.amenities > 0 ? (
                <div className={s.row}>
                    <span className={s.rowLabel}>{t("Placemaker.UI.City.PlanAmenities", "Parks & squares")}</span>
                    <span className={s.rowValue} data-testid="city-sum-amenities">
                        {t("Placemaker.UI.City.AmenitiesValue", "{0} reserved block(s) filled by recipes", [num(p.amenities)])}
                    </span>
                </div>
            ) : null}
            {typeof p.estimateSeconds === "number" ? (
                <div className={s.row}>
                    <span className={s.rowLabel}>{t("Placemaker.UI.City.PlanEstimate", "Estimated build")}</span>
                    <span className={s.rowValue} data-testid="city-sum-estimate">
                        {t("Placemaker.UI.City.EstimateValue", "about {0} s", [dec(p.estimateSeconds, 1)])}
                    </span>
                </div>
            ) : null}
            <div className={s.row}>
                <span className={s.rowLabel}>{t("Placemaker.UI.City.PlanJunctions", "Junctions")}</span>
                <span className={s.rowValue} data-testid="city-sum-junctions">
                    {num(p.junctions)}
                </span>
            </div>
            <div className={s.row}>
                <span className={s.rowLabel}>{t("Placemaker.UI.City.PlanSkipped", "Skipped")}</span>
                <span className={s.rowValueWrap} data-testid="city-sum-skipped">
                    {skipText(p)}
                </span>
            </div>
            <div className={s.row}>
                <span className={s.rowLabel}>{t("Placemaker.UI.City.PlanGates", "Outside traffic")}</span>
                {p.scopeKind === "map" ? (
                    <span className={classNames(s.rowValue, p.gates > 0 && p.gatesAttached > 0 ? s.good : "")} data-testid="city-sum-gates">
                        {p.gates <= 0
                            ? t("Placemaker.UI.City.GatesNone", "none in range")
                            : t("Placemaker.UI.City.GatesLinked", "{0} / {1} linked", [p.gatesAttached, p.gates])}
                    </span>
                ) : (
                    <span className={classNames(s.rowValueWrap, p.externalLinks > 0 ? s.good : s.bad)} data-testid="city-sum-gates">
                        {p.externalLinks > 0
                            ? t("Placemaker.UI.City.ExternalLinked", "{0} link(s) to existing roads", [num(p.externalLinks)])
                            : t("Placemaker.UI.City.ExternalNone", "no external traffic — residents and workers will not move in")}
                    </span>
                )}
            </div>
            {p.scopeKind === "map" ? (
                <>
                    {typeof p.tunnels === "number" ? (
                        <div className={s.row}>
                            <span className={s.rowLabel}>{t("Placemaker.UI.City.PlanUnderpass", "Highway underpasses")}</span>
                            <span className={classNames(s.rowValue, (p.tunnelUnmet ?? 0) === 0 ? s.good : s.bad)} data-testid="city-sum-underpass">
                                {(p.tunnels ?? 0) > 0
                                    ? t("Placemaker.UI.City.UnderpassValue", "{0} underpass(es) · {1} m", [num(p.tunnels ?? 0), num(p.tunnelLengthM ?? 0)])
                                    : t("Placemaker.UI.City.UnderpassNone", "no road crosses the highway")}
                                {(p.tunnelUnmet ?? 0) > 0
                                    ? " · " + t("Placemaker.UI.City.UnderpassUnmet", "{0} could not be built", [num(p.tunnelUnmet ?? 0)])
                                    : ""}
                            </span>
                        </div>
                    ) : null}
                    <div className={s.row}>
                        <span className={s.rowLabel}>{t("Placemaker.UI.City.PlanRail", "Outside rail")}</span>
                        {p.railPresent ? (
                            <span className={classNames(s.rowValue, p.railLinked ? s.good : s.bad)} data-testid="city-sum-rail">
                                {p.railLinked
                                    ? t("Placemaker.UI.City.RailLinked", "{0} m track · station ({1}, {2})", [num(p.railLinkM ?? 0), num(p.railStationX ?? 0), num(p.railStationY ?? 0)])
                                    : t("Placemaker.UI.City.RailFailed", "station / track could not be placed")}
                            </span>
                        ) : (
                            <span className={s.rowValue} data-testid="city-sum-rail">{t("Placemaker.UI.City.RailNone", "no train connection on this map")}</span>
                        )}
                    </div>
                    <div className={s.row}>
                        <span className={s.rowLabel}>{t("Placemaker.UI.City.PlanPowerLine", "Outside power line")}</span>
                        {p.powerPresent ? (
                            <span className={classNames(s.rowValue, p.powerLinked ? s.good : s.bad)} data-testid="city-sum-powerline">
                                {p.powerLinked
                                    ? t("Placemaker.UI.City.PowerLineLinked", "{0} m line · transformer ({1}, {2})", [num(p.powerLinkM ?? 0), num(p.powerStationX ?? 0), num(p.powerStationY ?? 0)])
                                    : t("Placemaker.UI.City.PowerLineFailed", "transformer / line could not be placed")}
                            </span>
                        ) : (
                            <span className={s.rowValue} data-testid="city-sum-powerline">{t("Placemaker.UI.City.PowerLineNone", "no power connection on this map")}</span>
                        )}
                    </div>
                </>
            ) : null}
            <div className={s.row}>
                <span className={s.rowLabel}>{t("Placemaker.UI.City.PlanCheck", "Plan check")}</span>
                <span
                    className={classNames(s.rowValue, (p.validationOverlaps ?? 0) === 0 && (p.validationInvalidShapes ?? 0) === 0 ? s.good : s.bad)}
                    data-testid="city-sum-check"
                >
                    {t("Placemaker.UI.City.CheckValue", "overlaps {0} · invalid shapes {1}", [num(p.validationOverlaps ?? 0), num(p.validationInvalidShapes ?? 0)])}
                </span>
            </div>
            <div className={s.row}>
                <span className={s.rowLabel}>{t("Placemaker.UI.City.PlanConnected", "Connected")}</span>
                <span className={classNames(s.rowValue, p.connected ? s.good : s.bad)} data-testid="city-sum-connected">
                    {p.connected ? t("Placemaker.UI.City.ConnectedYes", "yes — every block reaches the network") : t("Placemaker.UI.City.ConnectedNo", "no — disconnected pieces were dropped")}
                </span>
            </div>
            <div className={s.row}>
                <span className={s.rowLabel}>{t("Placemaker.UI.City.PlanMs", "Planning time")}</span>
                <span className={s.rowValue} data-testid="city-sum-ms">
                    {t("Placemaker.UI.City.MsValue", "{0} ms", [num(p.ms)])}
                </span>
            </div>
        </div>
    );

    const countsRow = (b: CityBuildView) => (
        <div className={s.counts}>
            <div className={s.count}>
                <span className={s.countLabel}>{t("Placemaker.UI.City.Total", "Total")}</span>
                <span className={s.countValue} data-testid="city-total">
                    {b.total}
                </span>
            </div>
            <div className={s.count}>
                <span className={s.countLabel}>{t("Placemaker.UI.City.Done", "Built")}</span>
                <span className={s.countValue} data-testid="city-done">
                    {b.done}
                </span>
            </div>
            <div className={s.count}>
                <span className={s.countLabel}>{t("Placemaker.UI.City.Remaining", "Left")}</span>
                <span className={s.countValue} data-testid="city-remaining">
                    {b.remaining}
                </span>
            </div>
            <div className={classNames(s.count, b.failed > 0 ? s.countBad : "")}>
                <span className={s.countLabel}>{t("Placemaker.UI.City.Failed", "Failed")}</span>
                <span className={s.countValue} data-testid="city-failed">
                    {b.failed}
                </span>
            </div>
        </div>
    );

    const catLabel = (id: string): string =>
        id === "roads"
            ? t("Placemaker.UI.City.Category.roads", "Roads")
            : id === "zones"
              ? t("Placemaker.UI.City.Category.zones", "Zoning")
              : id === "water"
                ? t("Placemaker.UI.City.Category.water", "Water & sewage")
                : id === "power"
                  ? t("Placemaker.UI.City.Category.power", "Power")
                  : id === "services"
                    ? t("Placemaker.UI.City.Category.services", "City services")
                    : id === "amenities"
                      ? t("Placemaker.UI.City.Category.amenities", "Parks & squares")
                      : id === "external"
                        ? t("Placemaker.UI.City.Category.external", "Outside links")
                        : id;

    const catRows = (b: CityBuildView) =>
        b.categories.map((c) => (
            <div className={s.row} key={c.id} data-testid={`city-cat-${c.id}`}>
                <span className={s.rowLabel}>{catLabel(c.id)}</span>
                <span className={s.rowValue}>
                    {c.id === "zones"
                        ? t("Placemaker.UI.City.CatCellsCount", "{0} / {1} zone cells", [num(c.built), num(c.planned)])
                        : t("Placemaker.UI.City.CatCount", "{0} / {1} built", [c.built, c.planned])}
                    {c.skipped > 0 ? " · " + t("Placemaker.UI.City.CatSkipped", "{0} skipped", [c.skipped]) : ""}
                </span>
            </div>
        ));

    const timesRow = (b: CityBuildView, live: boolean) => (
        <div className={s.times}>
            <span data-testid="city-elapsed">{t("Placemaker.UI.City.Elapsed", "Elapsed {0}", [clock(b.elapsedSeconds)])}</span>
            {live ? (
                <span data-testid="city-eta">
                    {b.etaSeconds != null ? t("Placemaker.UI.City.Eta", "about {0} left", [clock(b.etaSeconds)]) : t("Placemaker.UI.City.EtaEstimating", "estimating…")}
                </span>
            ) : null}
        </div>
    );

    const chunkPhaseLabel = (phase: CityChunkView["phase"]): string => {
        switch (phase) {
            case "building":
                return t("Placemaker.UI.City.ChunkPhase.building", "Building…");
            case "done":
                return t("Placemaker.UI.City.ChunkPhase.done", "Built");
            case "failed":
                return t("Placemaker.UI.City.ChunkPhase.failed", "Failed");
            case "cancelled":
                return t("Placemaker.UI.City.ChunkPhase.cancelled", "Cancelled");
            default:
                return t("Placemaker.UI.City.ChunkPhase.waiting", "Waiting");
        }
    };

    const chunkRow = (c: CityChunkView) => (
        <div
            className={classNames(s.blockRow, c.phase === "failed" ? s.blockBad : c.phase === "done" ? s.blockDone : "")}
            key={c.index}
            data-testid={`city-chunk-${c.id}`}
        >
            <span className={s.blockId}>#{c.id}</span>
            <span className={s.blockPhase}>{chunkPhaseLabel(c.phase)}</span>
            <span className={s.blockInfo}>
                {c.itemsPlanned > 0 ? t("Placemaker.UI.City.BlockItems", "{0} / {1}", [c.itemsBuilt, c.itemsPlanned]) : ""}
                {c.zoneCellsPlanned > 0 ? " · " + c.zoneCellsBuilt + "/" + num(c.zoneCellsPlanned) + " " + t("Placemaker.UI.City.ZoneCellsUnit", "cells") : ""}
                {c.externalItemsPlanned && c.externalItemsPlanned > 0 ? " · " + (c.externalItemsBuilt ?? 0) + "/" + c.externalItemsPlanned + " " + t("Placemaker.UI.City.ExternalItemsUnit", "links") : ""}
            </span>
            <span className={s.blockTime}>{c.seconds ? clock(c.seconds) : ""}</span>
        </div>
    );

    const failureList = (b: CityBuildView) => {
        const fails =
            b.failures && b.failures.length > 0
                ? b.failures
                : b.chunks
                      .filter((c) => c.phase === "failed" && c.error)
                      .map((c) => ({ index: c.index, id: c.id, error: c.error!, seconds: c.seconds || 0 }));
        if (fails.length === 0) return null;
        return (
            <div className={s.card} data-testid="city-failures">
                <div className={s.subRow}>{t("Placemaker.UI.City.FailuresTitle", "Failed chunks ({0})", [fails.length])}</div>
                {fails.map((f) => (
                    <div className={s.blockError} key={`e${f.index}`} data-testid={`city-failure-${f.id}`}>
                        #{f.id}: {tl(f.error)}
                        {f.seconds > 0 ? " · " + clock(f.seconds) : ""}
                    </div>
                ))}
            </div>
        );
    };

    const sandboxNote = (
        <div className={s.note} data-testid="city-sandbox">
            {t("Placemaker.UI.City.SandboxOn", "Sandbox on · game paused")}
            {city.sandbox.unlockAll ? " · " + t("Placemaker.UI.City.SandboxUnlocked", "all unlocked") : ""}
            {city.sandbox.unlimitedMoney ? " · " + t("Placemaker.UI.City.SandboxMoney", "unlimited money") : ""}
        </div>
    );

    const backBtn = (
        <Btn className={s.actionBtn} label={t("Placemaker.UI.City.Back", "Back to the area tool")} onClick={() => act.setCityView(false)} testId="city-back" />
    );
    const planBtn = (solid: boolean, label?: string) => (
        <Btn
            className={s.actionBtn}
            variant={solid ? "solid" : "ghost"}
            icon={solid ? "building" : undefined}
            iconSize={14}
            label={label ?? t("Placemaker.UI.City.Plan", "Plan roads")}
            onClick={act.cityPlan}
            testId="city-plan"
        />
    );

    const resultTitle =
        stage === "done"
            ? t("Placemaker.UI.City.ResultDone", "City built")
            : stage === "cancelled"
              ? t("Placemaker.UI.City.ResultCancelled", "Cancelled")
              : t("Placemaker.UI.City.ResultFailed", "Failed");

    const overviewCard = (b: CityBuildView, p?: CityPlanView) => (
        <div className={s.card} data-testid="city-overview">
            <div className={s.row}>
                <span className={s.rowLabel}>{t("Placemaker.UI.City.OverviewResult", "Result")}</span>
                <span className={s.rowValue} data-testid="city-overview-result">
                    {stage === "done"
                        ? t("Placemaker.UI.City.OverviewDone", "{0} of {1} chunks built", [b.done, b.total])
                        : t("Placemaker.UI.City.OverviewStopped", "{0} built, {1} failed, {2} left", [b.done, b.failed, b.remaining])}
                </span>
            </div>
            <div className={s.row}>
                <span className={s.rowLabel}>{t("Placemaker.UI.City.OverviewTime", "Time")}</span>
                <span className={s.rowValue} data-testid="city-overview-time">
                    {clock(b.elapsedSeconds)}
                </span>
            </div>
            {p ? (
                <>
                    <div className={s.row}>
                        <span className={s.rowLabel}>{t("Placemaker.UI.City.OverviewCity", "City overview")}</span>
                        <span className={s.rowValueWrap} data-testid="city-overview-city">
                            {t("Placemaker.UI.City.OverviewCityValue", "{0} km roads · {1} blocks · {2} zone cells · {3} services · {4} parks / squares", [
                                dec(p.roadKm, 1),
                                num(p.blocks),
                                num(p.zoningCells),
                                num(p.servicesFire + p.servicesPolice + p.servicesHealth + p.servicesEducation + p.servicesGarbage + p.servicesDeathcare + p.servicesPark),
                                num(p.amenities),
                            ])}
                        </span>
                    </div>
                    {p.density || p.style ? (
                        <div className={s.row}>
                            <span className={s.rowLabel}>{t("Placemaker.UI.City.PlanOptions", "Plan options")}</span>
                            <span className={s.rowValueWrap}>
                                {densityLabel(p.density ?? "balanced")} · {styleLabel(p.style ?? "balanced")} · {t("Placemaker.UI.City.PlanSeed", "seed {0}", [String(p.seed ?? 0)])}
                            </span>
                        </div>
                    ) : null}
                    {p.utilityUnmet > 0 || p.serviceUnmet > 0 ? (
                        <div className={classNames(s.subRow, s.bad)} data-testid="city-overview-warnings">
                            {t("Placemaker.UI.City.OverviewWarnings", "{0} utility site(s) and {1} service building(s) could not be sited — see the plan details below.", [num(p.utilityUnmet), num(p.serviceUnmet)])}
                        </div>
                    ) : null}
                </>
            ) : null}
            <div className={s.subRow}>
                {t("Placemaker.UI.City.OverviewNote", "The game keeps running after the build; the vanilla simulation grows the city. Buildings, roads and zones stay in your save game.")}
            </div>
        </div>
    );

    return (
        <div className={s.stage} data-testid="city-stage" data-city-stage={stage}>
            {stage !== "building" ? scopeChooser : null}

            {stage === "idle" ? (
                <>
                    <div className={s.title}>{t("Placemaker.UI.City.SetupTitle", "City builder · V9 highway underpasses, edge margin and outside links")}</div>
                    <div className={s.text}>
                        {t(
                            "Placemaker.UI.City.SetupIntro",
                            "Plan a road skeleton (highway, arterials, collectors, local streets), blocks and their land use, water pumps, sewage outlets and power plants, city services, and parks and squares. On the whole map the city grows as a grid of towns (one main town and satellite towns) joined by collector connectors. Choose density, city style (or match the city theme), a variation seed, and switch city services or parks off if you want; review the map preview and the numbers, then build and let the game grow the city.",
                        )}
                    </div>
                    <div className={s.note}>
                        {t(
                            "Placemaker.UI.City.CenterNote",
                            "Tiles and regions are centred on the current view; the whole map is centred on the map. Move the camera before planning to pick another spot.",
                        )}
                    </div>
                    <div className={s.note}>
                        {t(
                            "Placemaker.UI.City.BuildSandboxNote",
                            "Building starts the sandbox (all unlocked, unlimited money, all map tiles), pauses the game and builds chunk by chunk; the previous game speed comes back afterwards.",
                        )}
                    </div>
                    <div className={s.actions}>
                        {planBtn(true, t("Placemaker.UI.City.Plan", "Plan roads"))}
                        {backBtn}
                    </div>
                    {optionsBlock}
                    {helpCard}
                </>
            ) : null}

            {stage === "planning" ? (
                <>
                    <div className={s.headRow}>
                        <div className={s.percent} data-testid="city-plan-progress">
                            {Math.round((planning?.progress ?? 0) * 100)}%
                        </div>
                        <div className={s.phase} data-testid="city-plan-phase">
                            {planning?.phase === "site"
                                ? t("Placemaker.UI.City.PlanningSite", "Reading the terrain…")
                                : planning?.phase === "chunks"
                                  ? t("Placemaker.UI.City.PlanningChunks", "Writing the build plans…")
                                  : t("Placemaker.UI.City.PlanningLayout", "Planning roads and blocks…")}
                        </div>
                    </div>
                    <div className={s.bar}>
                        <div className={s.barFill} style={{ width: `${Math.max(0, Math.min(100, (planning?.progress ?? 0) * 100))}%` }} />
                    </div>
                    <div className={s.times}>
                        <span data-testid="city-plan-elapsed">{t("Placemaker.UI.City.Elapsed", "Elapsed {0}", [clock(planning?.elapsedSeconds ?? 0)])}</span>
                    </div>
                    <div className={s.note}>
                        {t(
                            "Placemaker.UI.City.PlanningNote",
                            "Planning runs in the background. Choosing another area or planning again replaces this request (the latest wins).",
                        )}
                    </div>
                    <div className={s.actions}>
                        {planBtn(false, t("Placemaker.UI.City.PlanAgain", "Plan again"))}
                        <Btn className={s.actionBtn} label={t("Placemaker.UI.City.PlanCancel", "Cancel planning")} onClick={act.cityPlanCancel} testId="city-plan-cancel" />
                    </div>
                </>
            ) : null}

            {stage === "planned" ? (
                <>
                    <div className={s.title} data-testid="city-plan-title">
                        {t("Placemaker.UI.City.PlanReady", "Plan ready")}
                    </div>
                    {optionsBlock}
                    {plan ? planCard(plan) : null}
                    {city.message ? (
                        <div className={s.error} data-testid="city-message">
                            {tl(city.message)}
                        </div>
                    ) : null}
                    <div className={s.note}>
                        {t(
                            "Placemaker.UI.City.PlanPreviewNote",
                            "On the map: orange highway, blue arterials, green collectors, grey local streets; blocks shaded by land use — green homes, blue shops, purple offices, teal mixed, yellow industry, grey reserved.",
                        )}
                    </div>
                    <div className={s.actions}>
                        <Btn
                            className={s.actionBtn}
                            variant="solid"
                            icon="building"
                            iconSize={14}
                            label={t("Placemaker.UI.City.Start", "Start building")}
                            onClick={act.cityStart}
                            testId="city-start"
                        />
                        {planBtn(false, t("Placemaker.UI.City.PlanAgain", "Plan again"))}
                        {backBtn}
                    </div>
                    {helpCard}
                </>
            ) : null}

            {stage === "building" && build ? (
                <>
                    <div className={s.headRow}>
                        <div className={s.percent} data-testid="city-percent">
                            {Math.round(build.percent)}%
                        </div>
                        <div className={s.phase} data-testid="city-phase">
                            {t("Placemaker.UI.City.PhaseBuilding", "Building…")}
                        </div>
                    </div>
                    <div className={s.bar}>
                        <div className={s.barFill} style={{ width: `${Math.max(0, Math.min(100, build.percent))}%` }} />
                    </div>
                    {countsRow(build)}
                    <div className={s.current} data-testid="city-current">
                        {build.current
                            ? t("Placemaker.UI.City.BuildingChunk", "Building chunk {0} ({1} of {2}) · {3}%", [
                                  build.current.id,
                                  build.current.index + 1,
                                  build.total,
                                  Math.round(build.current.progress * 100),
                              ]) +
                              (build.current.task ? " · " + taskLabel(build.current.task) : "")
                            : t("Placemaker.UI.City.BuildDoneCount", "{0} of {1} chunks done", [build.done, build.total])}
                    </div>
                    {catRows(build)}
                    {timesRow(build, true)}
                    {build.chunks.length <= 8 ? <div className={s.card}>{build.chunks.map(chunkRow)}</div> : null}
                    {failureList(build)}
                    {sandboxNote}
                    <div className={s.actions}>
                        <Btn className={s.actionBtn} variant="solid" label={t("Placemaker.UI.City.Cancel", "Cancel")} onClick={act.cityCancel} testId="city-cancel" />
                    </div>
                </>
            ) : null}

            {(stage === "done" || stage === "cancelled" || stage === "failed") && build ? (
                <>
                    <div className={s.title} data-testid="city-result">
                        {resultTitle}
                    </div>
                    {city.message ? (
                        <div className={s.error} data-testid="city-message">
                            {tl(city.message)}
                        </div>
                    ) : null}
                    {countsRow(build)}
                    {catRows(build)}
                    {timesRow(build, false)}
                    {overviewCard(build, plan)}
                    {build.chunks.length <= 8 ? (
                        <div className={s.card}>{build.chunks.map(chunkRow)}</div>
                    ) : build.failed > 0 ? (
                        <div className={s.card}>{build.chunks.filter((c) => c.phase === "failed").map(chunkRow)}</div>
                    ) : null}
                    {failureList(build)}
                    {plan ? planCard(plan) : null}
                    <div className={s.actions}>
                        {planBtn(true, t("Placemaker.UI.City.PlanAgain", "Plan again"))}
                        {backBtn}
                    </div>
                </>
            ) : null}

            {stage === "failed" && !build ? (
                <>
                    <div className={s.title} data-testid="city-result">
                        {t("Placemaker.UI.City.ResultPlanFailed", "Planning failed")}
                    </div>
                    {city.message ? (
                        <div className={s.error} data-testid="city-message">
                            {tl(city.message)}
                        </div>
                    ) : null}
                    <div className={s.actions}>
                        {planBtn(true, t("Placemaker.UI.City.PlanAgain", "Plan again"))}
                        {backBtn}
                    </div>
                </>
            ) : null}
        </div>
    );
};
