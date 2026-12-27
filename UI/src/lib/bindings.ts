// Bindings to Game/UI/PlacemakerUISystem: one JSON value "city" (the whole three-step state)
// and the designer's triggers. Every value tolerates a missing or late C# binding.
import { useMemo } from "react";
import { bindValue, trigger, useValue, ValueBinding } from "cs2/api";
import {
    BuildStageView, BuildView, CityState, DesignState, ElementsPatch, PlanService, PlanUtility, PlanView, PlanningView,
    PlanWarning, PROTOCOL, TemplateInfo,
} from "../contract";

const GROUP = "Placemaker";
const LOG = "[Placemaker]";

const DEFAULT_DESIGN: DesignState = {
    templateId: "",
    name: "Balanced city",
    nameKey: "",
    desc: "",
    descKey: "",
    modified: false,
    seed: 1,
    edgeMarginM: 800,
    roads: 2,
    density: 2,
    residentialLow: 10,
    residentialMedium: 20,
    residentialHigh: 12,
    commercial: 18,
    industrial: 10,
    office: 10,
    agriculture: 8,
    forestry: 8,
    ore: 2,
    oil: 2,
    education: 2,
    healthcare: 2,
    fire: 2,
    police: 2,
    garbage: 2,
    deathcare: 2,
    parks: 2,
    transit: 0,
    telecom: 0,
    landmarks: 0,
    policies: 0,
    terraform: 0,
    water: 2,
    power: 2,
};

export const DEFAULT_CITY_STATE: CityState = {
    protocol: PROTOCOL,
    view: false,
    stage: "design",
    templates: [],
    design: DEFAULT_DESIGN,
    planning: null,
    plan: null,
    error: null,
    build: null,
    overlayHeat: false,
};

const NULL_BINDING: ValueBinding<unknown> = {
    value: null,
    subscribe: () => ({ value: null, setChangeListener: () => undefined, dispose: () => undefined }),
    dispose: () => undefined,
};

function bind(): ValueBinding<unknown> | null {
    try {
        return bindValue<unknown>(GROUP, "city", null);
    } catch (e) {
        console.warn(LOG, "binding unavailable: city", e);
        return null;
    }
}

const binding = bind();

const isObj = (v: unknown): v is Record<string, any> => v != null && typeof v === "object" && !Array.isArray(v);
const num = (v: unknown, fallback = 0) => (typeof v === "number" && isFinite(v) ? v : fallback);
const text = (v: unknown, fallback = "") => (typeof v === "string" ? v : fallback);
const arr = <T,>(v: unknown): T[] => (Array.isArray(v) ? (v as T[]) : []);

function parseJson(raw: unknown): unknown {
    if (typeof raw !== "string") return raw;
    if (!raw) return null;
    try {
        return JSON.parse(raw);
    } catch (e) {
        console.warn(LOG, "bad state JSON from C#", e);
        return null;
    }
}

function normalizeDesign(v: unknown): DesignState {
    if (!isObj(v)) return DEFAULT_DESIGN;
    const out: DesignState = { ...DEFAULT_DESIGN };
    out.templateId = text(v.templateId);
    out.name = text(v.name, DEFAULT_DESIGN.name);
    out.nameKey = text(v.nameKey);
    out.desc = text(v.desc);
    out.descKey = text(v.descKey);
    out.modified = v.modified === true;
    for (const key of [
        "seed", "edgeMarginM", "roads", "density", "residentialLow", "residentialMedium", "residentialHigh",
        "commercial", "industrial", "office", "agriculture", "forestry", "ore", "oil",
        "education", "healthcare", "fire", "police", "garbage", "deathcare", "parks",
        "transit", "telecom", "landmarks", "policies", "terraform", "water", "power",
    ] as const) {
        out[key] = num(v[key], DEFAULT_DESIGN[key] as number);
    }
    return out;
}

function normalizeTemplate(v: unknown): TemplateInfo | null {
    if (!isObj(v) || typeof v.id !== "string" || !v.id) return null;
    return {
        id: v.id,
        name: text(v.name),
        nameKey: text(v.nameKey),
        desc: text(v.desc),
        descKey: text(v.descKey),
        trait: text(v.trait, "custom"),
        builtin: v.builtin === true,
    };
}

function normalizePlanning(v: unknown): PlanningView | null {
    if (!isObj(v)) return null;
    return { progress: num(v.progress), elapsedSeconds: num(v.elapsedSeconds) };
}

function normalizeUtility(v: unknown): PlanUtility {
    const o = isObj(v) ? v : {};
    return {
        level: num(o.level, 2),
        count: num(o.count),
        capacity: num(o.capacity),
        demand: num(o.demand),
        missing: num(o.missing),
    };
}

function normalizePlan(v: unknown): PlanView | null {
    if (!isObj(v) || !isObj(v.summary)) return null;
    const sm = v.summary as Record<string, any>;
    const summary = {
        areaKm2: num(sm.areaKm2), blocks: num(sm.blocks), chunks: num(sm.chunks), reservedBlocks: num(sm.reservedBlocks),
        undevelopedBlocks: num(sm.undevelopedBlocks), marginM: num(sm.marginM),
        roadKm: num(sm.roadKm), highwayKm: num(sm.highwayKm), arterialKm: num(sm.arterialKm),
        collectorKm: num(sm.collectorKm), localKm: num(sm.localKm), roadItems: num(sm.roadItems),
        zoneCells: num(sm.zoneCells), zoningQuads: num(sm.zoningQuads), gates: num(sm.gates),
        gatesAttached: num(sm.gatesAttached), connected: sm.connected === true, components: num(sm.components), tunnels: num(sm.tunnels), tunnelsExtended: num(sm.tunnelsExtended), tunnelUnmet: num(sm.tunnelUnmet), tunnelSkipped: num(sm.tunnelSkipped), tunnelLengthM: num(sm.tunnelLengthM),
        ramps: num(sm.ramps), demandFromSim: sm.demandFromSim === true, demandRes: num(sm.demandRes), demandCom: num(sm.demandCom), demandInd: num(sm.demandInd), demandOff: num(sm.demandOff),
        skippedCells: num(sm.skippedCells), skippedWater: num(sm.skippedWater), skippedSteep: num(sm.skippedSteep),
        skippedObstacle: num(sm.skippedObstacle), skippedMargin: num(sm.skippedMargin),
        serviceRegions: num(sm.serviceRegions), residents: num(sm.residents), jobs: num(sm.jobs),
        validationOverlaps: num(sm.validationOverlaps), validationInvalid: num(sm.validationInvalid),
    };
    const land = arr<any>(v.land)
        .filter(isObj)
        .map((l) => ({ id: text(l.id), weight: num(l.weight), cells: num(l.cells), share: num(l.share) }));
    const services = arr<any>(v.services)
        .filter(isObj)
        .map((s): PlanService => ({
            id: text(s.id), level: num(s.level), count: num(s.count), demand: num(s.demand), covered: num(s.covered),
            capacity: num(s.capacity), need: num(s.need), unmet: num(s.unmet), inRange: s.inRange === true,
            parts: arr<any>(s.parts).filter(isObj).map((p) => ({
                role: text(p.role), prefab: text(p.prefab), count: num(p.count), need: num(p.need),
                unmet: num(p.unmet), capacity: num(p.capacity), range: num(p.range),
            })),
        }));
    const u = isObj(v.utilities) ? v.utilities : {};
    const warnings = arr<any>(v.warnings).filter(isObj).map((w): PlanWarning => ({
        id: text(w.id), value: w.value != null ? num(w.value) : undefined, element: w.element != null ? text(w.element) : undefined,
    }));
    return {
        seconds: num(v.seconds),
        summary,
        land,
        services,
        utilities: { water: normalizeUtility(u.water), sewage: normalizeUtility(u.sewage), power: normalizeUtility(u.power) },
        warnings,
    };
}

function normalizeBuildStage(v: unknown): BuildStageView | null {
    if (!isObj(v) || typeof v.id !== "string") return null;
    const status = ["pending", "running", "done", "failed", "skipped", "cancelled"].includes(v.status) ? v.status : "pending";
    return {
        id: v.id,
        planned: num(v.planned),
        built: num(v.built),
        failed: num(v.failed),
        skipped: num(v.skipped),
        remaining: num(v.remaining),
        status,
        seconds: num(v.seconds),
    };
}

function normalizeBuild(v: unknown): BuildView | null {
    if (!isObj(v)) return null;
    return {
        total: num(v.total),
        done: num(v.done),
        failed: num(v.failed),
        skipped: num(v.skipped),
        remaining: num(v.remaining),
        percent: num(v.percent),
        elapsedSeconds: num(v.elapsedSeconds),
        etaSeconds: typeof v.etaSeconds === "number" && isFinite(v.etaSeconds) ? v.etaSeconds : null,
        currentId: text(v.currentId),
        currentFraction: num(v.currentFraction),
        outcome: v.outcome === "done" || v.outcome === "cancelled" || v.outcome === "failed" ? v.outcome : "",
        message: isObj(v.message) ? { key: text(v.message.key), args: arr(v.message.args) } : null,
        stages: arr<any>(v.stages).map(normalizeBuildStage).filter((x): x is BuildStageView => x != null),
    };
}

export function normalizeCity(raw: unknown): CityState {
    const v = parseJson(raw);
    if (!isObj(v)) return DEFAULT_CITY_STATE;
    const stage = v.stage === "preview" || v.stage === "build" ? v.stage : "design";
    const error = isObj(v.error) && typeof v.error.key === "string"
        ? { key: v.error.key, args: arr<string | number>(v.error.args).map((x) => (typeof x === "number" || typeof x === "string" ? x : String(x))) }
        : null;
    return {
        protocol: num(v.protocol, PROTOCOL),
        view: v.view === true,
        stage,
        templates: arr<any>(v.templates).map(normalizeTemplate).filter((x): x is TemplateInfo => x != null),
        design: normalizeDesign(v.design),
        planning: normalizePlanning(v.planning),
        plan: normalizePlan(v.plan),
        error: error as CityState["error"],
        build: normalizeBuild(v.build),
        overlayHeat: v.overlayHeat === true,
    };
}

/** The whole designer state pushed by C# (one string binding, refreshed on events + 4×/s while busy). */
export function useCity(): CityState {
    const raw = useValue(binding ?? NULL_BINDING);
    return useMemo(() => normalizeCity(raw), [raw]);
}

function fire(name: string, ...args: unknown[]) {
    try {
        trigger(GROUP, name, ...args);
    } catch (e) {
        console.warn(LOG, "trigger failed", name, e);
    }
}

/** Every UI → C# call, typed after the designer triggers. */
export const act = {
    toggleTool: () => fire("toggleTool"),
    close: () => fire("close"),
    setView: (open: boolean) => fire("cityView", open),
    selectTemplate: (id: string) => fire("cityTemplate", id),
    /** Patch the design: the panel sends the changed numeric fields (JSON string). */
    setDesign: (patch: ElementsPatch) => fire("cityDesign", JSON.stringify(patch)),
    saveTemplate: (name: string) => fire("citySaveTemplate", name),
    deleteTemplate: (id: string) => fire("cityDeleteTemplate", id),
    preview: () => fire("cityPreview"),
    cancelPlan: () => fire("cityPlanCancel"),
    build: () => fire("cityBuild"),
    cancelBuild: () => fire("cityBuildCancel"),
    toDesign: () => fire("cityToDesign"),
    toggleHeat: () => fire("cityHeat"),
};

/** Vanilla UI sound through the game's audio binding; silently ignored where it doesn't exist. */
export function playSound(sound: string) {
    try {
        trigger("audio", "playSound", sound, 1);
    } catch {
        /* no audio binding */
    }
}
