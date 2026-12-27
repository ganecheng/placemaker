// Placemaker — contract between the whole-city designer panel and C# (Game/UI/PlacemakerUISystem,
// Game/City/CityDirectorSystem, Core/City/CityUi). Protocol 41: three steps — design, preview, build.

export const PROTOCOL = 42;

export interface TemplateInfo {
    id: string;
    /** English fallback (built-in) or the saved name (custom). */
    name: string;
    nameKey: string;
    desc: string;
    descKey: string;
    /** Short badge id: tech, industry, tourism, agri, transit, water, port, custom. */
    trait: string;
    builtin: boolean;
}

export interface DesignState {
    templateId: string;
    name: string;
    nameKey: string;
    desc: string;
    descKey: string;
    modified: boolean;

    seed: number;
    edgeMarginM: number;
    /** 1 sparse, 2 standard, 3 dense. */
    roads: number;
    /** 1 low, 2 balanced, 3 high. */
    density: number;

    // Land-use weights (relative shares).
    residentialLow: number;
    residentialMedium: number;
    residentialHigh: number;
    commercial: number;
    industrial: number;
    office: number;
    agriculture: number;
    forestry: number;
    ore: number;
    oil: number;

    // Service levels 0..3 and utility levels 1..3.
    education: number;
    healthcare: number;
    fire: number;
    police: number;
    garbage: number;
    deathcare: number;
    parks: number;
    transit: number;
    telecom: number;
    landmarks: number;
    policies: number;
    terraform: number;
    water: number;
    power: number;

    [key: string]: unknown;
}

export interface PlanningView {
    /** 0..1. */
    progress: number;
    elapsedSeconds: number;
}

export interface PlanSummary {
    areaKm2: number;
    blocks: number;
    reservedBlocks: number;
    /** Blocks left unzoned because their street pocket has no reachable water source. */
    undevelopedBlocks: number;
    marginM: number;
    chunks: number;
    roadKm: number;
    highwayKm: number;
    arterialKm: number;
    collectorKm: number;
    localKm: number;
    roadItems: number;
    zoneCells: number;
    zoningQuads: number;
    gates: number;
    gatesAttached: number;
    connected: boolean;
    components: number;
    tunnels: number;
    tunnelsExtended: number;
    tunnelUnmet: number;
    tunnelSkipped: number;
    tunnelLengthM: number;
    ramps: number;
    demandFromSim: boolean;
    demandRes: number;
    demandCom: number;
    demandInd: number;
    demandOff: number;
    skippedCells: number;
    skippedWater: number;
    skippedSteep: number;
    skippedObstacle: number;
    skippedMargin: number;
    serviceRegions: number;
    residents: number;
    jobs: number;
    validationOverlaps: number;
    validationInvalid: number;
}

export interface PlanLand {
    id: string;
    weight: number;
    cells: number;
    share: number;
}

export interface PlanServicePart {
    role: string;
    prefab: string;
    count: number;
    need: number;
    unmet: number;
    capacity: number;
    range: number;
}

export interface PlanService {
    id: string;
    level: number;
    count: number;
    demand: number;
    covered: number;
    capacity: number;
    need: number;
    unmet: number;
    inRange: boolean;
    parts: PlanServicePart[];
}

export interface PlanUtility {
    level: number;
    count: number;
    capacity: number;
    demand: number;
    missing: number;
}

export interface PlanWarning {
    id: string;
    value?: number;
    element?: string;
}

export interface PlanView {
    seconds: number;
    summary: PlanSummary;
    land: PlanLand[];
    services: PlanService[];
    utilities: { water: PlanUtility; sewage: PlanUtility; power: PlanUtility };
    warnings: PlanWarning[];
}

export interface BuildStageView {
    id: string;
    planned: number;
    built: number;
    failed: number;
    skipped: number;
    remaining: number;
    status: "pending" | "running" | "done" | "failed" | "skipped" | "cancelled";
    seconds: number;
}

export interface BuildMessage {
    key: string;
    args?: (string | number)[];
}

export interface BuildView {
    total: number;
    done: number;
    failed: number;
    skipped: number;
    remaining: number;
    percent: number;
    elapsedSeconds: number;
    etaSeconds: number | null;
    currentId: string;
    currentFraction: number;
    outcome: "" | "done" | "cancelled" | "failed";
    message?: BuildMessage | null;
    stages: BuildStageView[];
}

export interface ErrorView {
    key: string;
    args?: (string | number)[];
}

export interface CityState {
    protocol: number;
    view: boolean;
    stage: "design" | "preview" | "build";
    templates: TemplateInfo[];
    design: DesignState;
    planning: PlanningView | null;
    plan: PlanView | null;
    error: ErrorView | null;
    build: BuildView | null;
    overlayHeat: boolean;
}

export interface ElementsPatch {
    seed?: number;
    edgeMarginM?: number;
    roads?: number;
    density?: number;
    residentialLow?: number;
    residentialMedium?: number;
    residentialHigh?: number;
    commercial?: number;
    industrial?: number;
    office?: number;
    agriculture?: number;
    forestry?: number;
    ore?: number;
    oil?: number;
    education?: number;
    healthcare?: number;
    fire?: number;
    police?: number;
    garbage?: number;
    deathcare?: number;
    parks?: number;
    transit?: number;
    telecom?: number;
    landmarks?: number;
    policies?: number;
    terraform?: number;
    water?: number;
    power?: number;
}
