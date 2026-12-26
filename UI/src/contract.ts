// UI ↔ C# binding contract. Authoritative: C# (Game/UI/PlacemakerUISystem.cs + UiModels.cs)
// mirrors these shapes exactly. Group: "Placemaker". All JSON values are sent via
// RawValueBinding / ValueBinding<string> (never string[] — that broke mod load in PLT).
//
// Few, structured bindings instead of hundreds: the UI is schema-driven, so a new layer type
// needs zero UI code.

export const GROUP = "Placemaker";

/**
 * (s15) UI ↔ DLL contract version; C# sends it as state.protocol (Core/Tool/UiModels.Protocol). Bump both
 * together. The game reloads this UI file from disk but loads the DLL only at start, so right after an
 * update they can disagree: the panel then shows "Restart the game" (absent = a DLL older than s15).
 */
export const PROTOCOL = 32;

// ─────────────────────────── Values (C# → UI) ───────────────────────────

/** Workflow stages. The player can always click back to an earlier stage; nothing is lost. */
export type Stage = "area" | "design" | "review" | "building" | "manage";
/** "blockPaint" (s11): a brush fenced to the city block under the cursor; uses the same brush settings as "paint". */
export type AreaMode = "draw" | "block" | "paint" | "perimeter" | "blockPaint";
export type BrushShape = "round" | "square";

/** Block paint brush rules (s11; plain Paint ignores them). Persisted in the mod settings. */
export interface BrushRules {
  roads: boolean;        // stop at the curb, keep the stroke's side of a road
  buildings: boolean;
  lots: boolean;         // parks, other Placemaker areas, other lots
  zoned: boolean;        // zoned cells with a building on them (s49); vacant zoned land is paintable
  /** (s49) also keep off zoned cells nobody built on yet (default off) */
  allZoned?: boolean;
  emptyZones: boolean;   // the empty zone grid along roads
  water: boolean;
  stayInBlock: boolean;  // lock a stroke to the closed block it starts in
  /** (s27) other Placemaker builds (owner lot + zone blocks), never the group being edited */
  builds?: boolean;
  /** (s27) "Paint over anything": every stop and the block lock off */
  anything?: boolean;
  /** (s27) Draw / Roads / Block outlines are clipped to free land (the polygon stops) */
  drawClip?: boolean;
  snap: number;          // m, 0 = off (default 6)
  smoothing: number;     // 0–6 passes (default 1; Paint uses 6)
  /** (s43, PROTOCOL 22) What the Paint bucket treats as a wall; setBrushRules({ walls: { paths: false } }) merges per key. */
  walls?: BucketWalls;
}

/** (s43) Paint bucket walls: lines (roads, paths, bikes, tracks) trace the block, areas (water, lots, zoned) cut it. */
export interface BucketWalls {
  roads: boolean;   // every car road: alleys, gravel, one-way, pedestrian streets (default on)
  paths: boolean;   // pedestrian paths (default on)
  bikes: boolean;   // bicycle-only paths (default on)
  tracks: boolean;  // train / tram tracks at ground level (default on)
  water: boolean;   // water edge (default on)
  lots: boolean;    // buildings, other lots, other Placemaker builds (default off)
  zoned: boolean;   // zoned cells (default off)
}

export interface LocText { key: string; args?: (string | number)[] }

export interface PrimaryAction {
  /** What pressing the main button (or Enter) does now. */
  action: "none" | "toDesign" | "toReview" | "build" | "placeMarkers" | "cancelBuild" | "finishEdit";
  label: LocText;
  enabled: boolean;
  /** Why disabled, shown as tooltip and inline hint. */
  reason?: LocText;
  /** Additive (FEEDBACK-4b), action "placeMarkers" only: the step that still needs entrances and the kind to
   *  place. Disabled ("Add at least one entrance"), yet pressing it starts placement there (C# Primary). */
  stepPath?: string;
  markerKind?: string;
}

export interface AreaInfo {
  valid: boolean;
  closed: boolean;
  pointCount: number;
  areaM2: number;
  perimeterM: number;
  /** Problem with the current shape, e.g. self-intersection or too small for the recipe. */
  problem?: LocText;
}

export interface Hint { text: LocText; keys?: string[] }   // e.g. keys ["Ctrl","Z"]

/** state — changes often (every interaction). */
export interface ToolState {
  open: boolean;           // tool active
  stage: Stage;
  /** Stages the player may jump to right now (others are greyed). */
  reachable: Stage[];
  areaMode: AreaMode;
  /** rules: sent by s11+ C# (absent = older DLL). */
  brush: { shape: BrushShape; size: number; angle: number; rules?: BrushRules };
  area: AreaInfo;
  primary: PrimaryAction;
  canUndo: boolean;
  canRedo: boolean;
  undoLabel?: LocText;
  redoLabel?: LocText;
  /** Marker placement mode active (entrances/access points/split line) and for which step path. */
  markerMode?: { stepPath: string; kind: string; label: LocText };
  hints: Hint[];
  /** Non-null while the composer is planning in the background. */
  planning: boolean;
  /** Build progress 0..1 while stage === "building". */
  buildProgress?: number;
  /** When editing an existing build, its group id. */
  editingGroup?: number;
  /** Anarchy mod detected → show its toggle. */
  anarchy?: { available: boolean; enabled: boolean };
  panelCollapsed: boolean;
  /** "sketch" = fast overlay lines/dots; "ghost" = real translucent game models + surfaces (Review uses ghost by default). */
  previewMode?: "sketch" | "ghost";
  /** True while the ghost is being (re)built after a change. */
  ghostPending?: boolean;
  /** (s15) Contract version of the DLL (see PROTOCOL); absent = older than s15. */
  protocol?: number;
  /** (s15) Every selection mode the DLL handles, and whether it can be used now (absent = older DLL). */
  areaModes?: { mode: AreaMode; enabled: boolean; reason?: LocText }[];
  /** Rough planning progress 0..1 while planning (updated ~10 Hz). */
  planningProgress?: number;
  /** Additive (s22): preview layers the player showed / hid with the legend (layer id → visible). Absent = every
   *  layer at its default (LegendEntry.defaultOff). Kept for the game session. */
  legendVisibility?: Record<string, boolean>;
}

/** One control, mirrors Core.ControlSchema. */
export interface Control {
  id: string;
  kind: "slider" | "toggle" | "choice" | "asset" | "assetMulti" | "markers" | "arrangement";
  tier: "essential" | "more";
  group: string;
  label: string;            // localisation key
  tooltip?: string;         // localisation key
  /** Additive (s16): one visible line under the label saying what the control is FOR (localisation key). */
  description?: string;
  icon?: string;
  min?: number; max?: number; step?: number; unit?: string;
  options?: ControlOptionView[];
  assetCategory?: string;
  markerKinds?: string[];
  /** Applies only when "otherId=value" (s15: shown greyed out with a reason while it does not, unless hideWhenOff). */
  visibleWhen?: string;
  /** (s15) Hide instead of greying out while visibleWhen is false (the documented exceptions). */
  hideWhenOff?: boolean;
  /** (s15) Enabled only when (visibleWhen syntax); otherwise shown greyed out with disabledReason. */
  enabledWhen?: string;
  /** (s15) Localisation key of the greyed-out reason; absent = worded from the condition. */
  disabledReason?: string;
  cheap?: boolean;
  /** Default value (for per-control reset). */
  default?: SettingValue;
}

/** One option of a choice control. */
export interface ControlOptionView {
  value: string;
  label: string;            // localisation key
  icon?: string;
  tooltip?: string;
  /** Additive (s16): a visible line under the option label, e.g. "Streets: Two-Lane · Avenues: Four-Lane" (localisation key). */
  detail?: string;
  /** Additive (s16): a tiny generated picture of the option — stripes by role in their colours and real widths (road mixes). */
  swatch?: SwatchStripe[];
}

/** One stripe of an option swatch (C# Core.OptionSwatch). */
export interface SwatchStripe {
  role: string;             // roads: "street" | "avenue" | "local" | "roundabout" | "perimeter" | "carFree"; (s18) ground palettes: "field" | "border" | "focal" | "path" | "inlay"
  color: string;            // "#rrggbb"
  width: number;            // real metres; draw relative to the other stripes
  green?: boolean;          // trees / grass verges
  bike?: boolean;           // bike lanes
}

/** Additive (s16): what an asset control really places in the latest plan ("Automatic · Two-Lane Road"). */
export interface ResolvedAsset {
  id: string;               // prefab name
  name?: string;            // localised display name (absent until the game catalog knows it)
  icon?: string;            // thumbnail url
  /** The current layout does not use this control: id is what Automatic WOULD place (e.g. avenues in a layout without avenues). */
  unused?: boolean;
}

/** Additive (s16): the roads a step's plan places, by role — the map legend (same colours as the preview). */
export interface NetLegendEntry {
  role: string;             // "street" | "avenue" | "local" | "roundabout" | "perimeter" | "carFree"
  label: string;            // localisation key ("Placemaker.Roads.Role.street")
  color: string;            // "#rrggbb", identical to the in-game preview line colour
  count: number;            // segments
  lengthM: number;          // total length, metres
  assetId?: string;         // main prefab of the role
  assetName?: string;       // its localised display name
  control?: string;         // the asset control that picks this role's road
}

/**
 * Additive (s22): one layer of the map preview (C# Core/Build/PreviewLegend). Every element the overlay draws belongs
 * to exactly one layer. Ids: "paths", "road:<role>" (s16 roles), "features", "trees", "planting", "water",
 * "surfaces", "objects", "parking", "entrances", "terrain", "cutouts", "blocked", "decals".
 */
export interface LegendEntry {
  id: string;
  label: string;            // localisation key ("Placemaker.Legend.trees", roads "Placemaker.Roads.Role.street")
  color: string;            // "#rrggbb", the overlay colour of the layer
  /** Second colour (terrain: cut; color = fill). */
  color2?: string;
  count: number;            // elements (segments, objects, cells, heat-map pieces…)
  lengthM?: number;         // nets: total length
  areaM2?: number;          // surfaces, water, terrain change, cells
  /** Terrain: deepest cut / highest fill, metres. */
  minDelta?: number;
  maxDelta?: number;
  /** (s61) Issues: how many of the markers are red (left out / blocked); the rest are orange warnings. */
  blocked?: number;
  /** Hidden unless the player shows it (blocked cells, decals). */
  defaultOff?: boolean;
  /** "roads" for the road roles (shown as one group). */
  group?: string;
  assetId?: string;         // roads: main prefab of the role
  assetName?: string;       // its localised display name
  control?: string;         // roads: the asset control that picks it
}

export interface LayerType {
  id: string;
  name: string;             // localisation key
  icon: string;
  kind: "fill" | "split" | "addOn";
  accepts: string[];        // region tags it can run in ([] = any)
  emits: string[];          // region tags it produces
  controls: Control[];
  presets: PresetView[];
  /** Not offered as its own card in the Make row (split, pond): used by recipes / features only. */
  hidden?: boolean;
}

export interface RecipeInfo {
  id: string;
  name: string;             // localisation key, or literal when custom === true
  icon: string;
  custom: boolean;
  /** Short description key for the Make row tooltip. */
  description?: string;
  /** Make-row group declared by the type ("parks", "gardens", "squares", "sports", "water", "nature", "farms", "events", "industrial", "transport", "parking", "commercial", "roads"). */
  group?: string;
  /** (core) The Make-row category the central shelf puts it in (Recipes/shelf/<category>.json: "parks", "beach", "shops", …). */
  category?: string;
  /** (core) Hidden by the shelf (its category is hidden or the category hides it): not in the picker or its search. */
  shelved?: boolean;
}

/** (core) A Make-row category of the central shelf, in Make-row order. */
export interface CategoryInfo {
  id: string;
  /** Localisation key ("Placemaker.UI.MakeGroup.Parks"). */
  name: string;
  /** English label (used when the key has no translation). */
  en: string;
  order: number;
  /** The whole category is hidden (industry, transport). */
  hidden?: boolean;
}

/** catalog — changes rarely (load, mods/assets change). */
export interface Catalog {
  layers: LayerType[];
  recipes: RecipeInfo[];    // built-in "types" (park, plaza, parking, roads, roads+parks…) + player recipes
  /** (core) The central shelf's categories in Make-row order (absent: every type group is its own category). */
  categories?: CategoryInfo[];
}

export type SettingValue = number | boolean | string | string[];

/** A recipe step as the UI sees it (mirrors Core.RecipeStep, paths address steps: "0", "0/1", "0/1@block:3"). */
/** A built-in feature of a fill layer, shown as a toggle (mirrors Core.FeatureInfo). */
export interface FeatureView {
  layer: string;            // feature layer id
  label: string;            // localisation key
  icon: string;
  enabled: boolean;
  /** Path of the child step when enabled (its controls are shown under the toggle, collapsed by default). */
  path?: string;
  /** Tooltip key (explanation lives here, labels stay short). */
  tooltip?: string;
  /** Ids of the PARENT step's controls that belong to this feature (e.g. park plaza shape / position / size):
   *  render them under the toggle while it is on, and hide them from the parent's own groups. */
  options?: string[];
  /** On by default for new designs. */
  defaultOn?: boolean;
  /** Additive (FEEDBACK-4b #8): did the enabled feature fit in the latest plan? Absent = not known yet
   *  (no plan, feature off, or a stale plan that has not run it). */
  status?: FeatureFit;
  /** (s15) The feature cannot be used for this area, and why (toggle shown greyed out; turning it off still works). */
  disabled?: LocText;
}

/** Fit of an enabled feature in the latest plan (C# UiModels.FeatureFit). */
export interface FeatureFit {
  /** ok = placed as asked; reduced = placed smaller / fewer / only in some places; failed = nothing placed (no room). */
  kind: "ok" | "reduced" | "failed";
  /** Why: the feature layer's own issue, or Placemaker.UI.Feature.NoRoom / .SomeMissing. Absent for ok. */
  text?: LocText;
  /** Judged from the previous plan while a new one is pending. */
  stale?: boolean;
}

export interface StepView {
  /** Built-in features this (fill) step offers. */
  features?: FeatureView[];
  path: string;
  layer: string;
  target: string;           // "" = same region; tag; or region key
  enabled: boolean;
  values: Record<string, SettingValue>;
  locked: string[];         // ids set explicitly by the player
  markers: { kind: string; count: number }[];
  /** Every placed marker in placement order (index = removeMarker index). */
  markerList?: { kind: string; index: number; position: [number, number, number] }[];
  /** Marker kinds this step accepts, in display order (e.g. entrance, entry, exit, alley, footpath). */
  markerKinds?: { kind: string; label: string; icon?: string; tooltip?: string }[];
  /** Minimum markers needed before Build (0 = optional). */
  markersRequired?: number;
  /** Readiness from IAreaGenerator.CheckReady for this step. */
  ready: boolean;
  nextStep?: LocText;
  children: StepView[];
  /** region key → override step */
  overrides: Record<string, StepView>;
  /** Regions this step produced in the latest plan (for "then fill blocks with…" and per-region overrides). */
  regions: { key: string; tags: string[]; areaM2: number }[];
  /** Additive (s16): asset control id → the prefab the latest plan uses for it (what "Automatic" became). */
  resolvedAssets?: Record<string, ResolvedAsset>;
  /** Additive (s16): the plan's roads by role (only roles present), for the legend. */
  netLegend?: NetLegendEntry[];
  /** (s15) Controls that do not apply to the current area: control id → why (shown greyed out). */
  disabled?: Record<string, LocText>;
}

/** design — the recipe being edited. */
/** A preset (subtype) of a type: built-in, a player's override of a built-in, or a player's own. */
export interface PresetView {
  id: string;
  /** Localisation key for built-ins; literal text when custom. */
  name: string;
  icon?: string;
  /** Player-made preset (★). */
  custom?: boolean;
  /** Built-in preset the player saved over ("Reset to default" available). */
  overridden?: boolean;
  /** For custom presets: the built-in it was derived from (display only). */
  basedOn?: string;
  /** (core) Hidden by the central shelf: not in the picker or its search (shown only while it is the active style). */
  shelved?: boolean;
}

/** The preset currently applied to the focused fill step. */
export interface ActivePreset {
  id: string;               // "" = none (manual settings)
  layer: string;
  /** Current settings/features differ from the preset as saved. */
  modified: boolean;
  /** Save (overwrite) allowed: custom presets and built-ins (creates an override). */
  canSave: boolean;
}

export interface DesignState {
  /** Active preset of the root fill step (drives Save / Save as / Reset in the browser). */
  activePreset?: ActivePreset;
  /** Absolute path of ModsData/Placemaker/presets.json (shown after export). */
  presetsFile?: string;
  recipeId: string;         // which Make entry is selected
  modified: boolean;        // differs from the recipe's shipped/saved version
  root: StepView | null;
  /** Step currently focused in the panel (its controls are shown). */
  focus: string;
}

export interface Stat { key: string; value: number; unit: string }
/** (s61) The setting behind an issue: control id, its label key and its value as shown ("120 m", "On"). */
export interface IssueCause { id: string; label: string; value: string }
export interface Issue {
  severity: "info" | "warning" | "error";
  text: LocText;
  stepPath?: string;
  at?: [number, number, number];
  /** (s61) The setting that caused it (named in the chip, one click to change it). */
  cause?: IssueCause;
  /** (s61) Something was left out / blocked: red marker and chip (orange = a warning). */
  dropped?: boolean;
}

/** (s53) One reason a planned piece was not built (or was kept despite a collision). */
export interface AuditReason { id: string; label: string; arg: string; count: number; kept: boolean; top: string }
export interface BuildAudit { leftOut: number; kept: number; reasons: AuditReason[] }

/** summary — the review card. Always reflects the latest finished plan. */
export interface Summary {
  ready: boolean;           // a plan exists for the current area + design
  stale: boolean;           // inputs changed, new plan pending
  stats: Stat[];            // merged across layers ("trees", "stalls", "roadLength"…)
  cost: number;             // one-off construction cost (money)
  upkeep: number;           // per month
  canAfford: boolean;
  /** Per-layer breakdown for the review stage. */
  layers: { stepPath: string; layer: string; regionKey: string; stats: Stat[]; cost: number; upkeep: number }[];
  issues: Issue[];
  /** Permanent effects the player must acknowledge (e.g. lake excavation). */
  permanent: LocText[];
  /** True once the player ticked the permanent-effects box for exactly these effects. */
  permanentAcknowledged?: boolean;
  /** Additive (s53): what the last build left out, by reason (C# Core/Build/BuildAudit.ToUi). Absent = nothing to report. */
  audit?: BuildAudit;
  /** (s33, PROTOCOL 21) False when the permanent effects are ground paint only: listed as one info line, no tick needed.
   *  Absent (older DLL) = every permanent effect needs the tick. */
  permanentNeedsAck?: boolean;

  /** Additive (s17, docs/PARK-STATS.md): park stats of the planned build. Absent = not a park type (parking,
   *  roads, industrial) or no plan yet. */
  parkStats?: ParkStatsView;
  /** Additive (s45, PROTOCOL 22): the cost by friendly category ("planting" | "paths" | "roads" | "parking" | "shops" |
   *  "water" | "play" | "ground" | "extras" | "other"), most expensive first; adds up to cost. Absent = older DLL. */
  costBuckets?: { id: string; cost: number; upkeep: number }[];
  /** Additive (s22): the preview layers of the plan, in display order (the legend window). Absent = no plan. */
  legend?: LegendEntry[];
}

/** s17 park stat ids (save format, never renamed). */
export type ParkStatId = "attractiveness" | "leisure" | "coverageRange" | "coverageCapacity" | "entertainment" | "upkeep";

/** One stat the player can tune in Review (C# Core/Build/ParkStats.cs ParkStatEstimate). */
export interface ParkStatView {
  id: ParkStatId;
  /** What the build gets (override or suggested; clamped to [bandMin, bandMax] while keepVanilla). */
  value: number;
  /** Placemaker's estimate, already inside the vanilla range. */
  suggested: number;
  /** Range vanilla parks of a comparable size use, scaled to this size. */
  bandMin: number;
  bandMax: number;
  /** Hard limits (slider range while keepVanilla is off). */
  min: number;
  max: number;
  step: number;
  unit: "count" | "money" | "";
  /** The game uses this value for the build today (attractiveness → tourism). Others are shown and saved only. */
  applied: boolean;
  overridden: boolean;
  /** The set value was outside the vanilla range and got clamped. */
  clamped: boolean;
  /** How it is calculated, one line each (C# LocText, numbers in args). */
  formula: LocText[];
  /** Comparable vanilla parks: game name key ("Assets.NAME[id]") with an English fallback, lot area and their real value. */
  similar: { id: string; name: string; nameKey: string; areaM2: number; value: number }[];
}

export interface ParkStatsView {
  kind: "park" | "plaza" | "playground" | "sports" | "nature";
  /** Kind of leisure citizens get (vanilla LeisureType CityPark / CityBeach). */
  leisureType: "park" | "beach";
  /** "Keep within vanilla range" (default true). */
  keepVanilla: boolean;
  /** s17 companion park building: "yes" = every stat is real (hidden park building at the road edge), "noRoad" = the
   *  setting is on but no road frontage was found (only attractiveness applies), "off" = setting off (attractiveness only). */
  companion?: "yes" | "noRoad" | "off";
  /** Quality multiplier 0.55–2 (trees, water, landmarks, amenities, play, seating). */
  quality: number;
  stats: ParkStatView[];
}

export interface AssetItem {
  id: string;               // prefab name
  name: string;             // localised display name (already translated by C#)
  icon: string;             // thumbnail url or ""
  tags?: string[];
  cost?: number;
}

/** assets — category → items; filled on demand via requestAssets. */
export type AssetLists = Record<string, AssetItem[]>;

/** manage — a built group under the cursor/selected (stage "manage"), or null. */
export interface ManagedGroup {
  id: number;
  recipeName: LocText;
  customName?: string;
  stats: Stat[];
  upkeep: number;
  canEdit: boolean;
}

// ─────────────────────────── City mode (V2, PROTOCOL 25) ───────────────────────────
// The city panel is a separate view inside the same panel frame:
//   choose scope -> plan (background, live progress) -> review the plan (map preview + summary) ->
//   build (chunks, paused game, live progress) -> summary.
// Values: "city" (CityState). Triggers: cityView, cityScope, cityPlan, cityPlanCancel, cityStart, cityCancel.

export type CityStage = "idle" | "planning" | "planned" | "building" | "done" | "cancelled" | "failed";
export type CityScopeKind = "tile" | "two" | "region" | "map";
export type CityChunkPhase = "waiting" | "building" | "done" | "failed" | "cancelled";

export type CityDensity = "sparse" | "balanced" | "dense";
export type CityStyle = "auto" | "balanced" | "compact" | "garden";

export interface CityOptionsView {
  density: CityDensity;
  style: CityStyle;          // auto = follow the city theme (European -> compact, otherwise balanced)
  seed: number;              // 0 = default; other values vary reserved/industrial blocks and amenity recipes
  services: boolean;         // city services on/off
  parks: boolean;            // parks service + amenity blocks (squares / parks / parking) on/off
  edgeMarginM: number;       // (V8) edge margin in metres; 0 = the selected scope's default (whole map 500 / region 100 / 2x2 80 / tile 30)
}

export interface CityScopeView {
  kind: CityScopeKind;
  sizeM: number;             // side of the scope, metres (600 / 1200 / 1800 / 14336)
  center?: [number, number]; // chosen centre (tile / two / region around the camera); absent for the whole map
}

export interface CityPlanningView {
  progress: number;          // 0..1 of the running plan request
  elapsedSeconds: number;
  phase: "site" | "layout" | "chunks"; // site = streaming terrain snapshot; layout = road skeleton & blocks; chunks = build plans / item counts
}

/** Plan summary of a reviewed CityLayout (the "plan" value of CityState). */
export interface CityPlanView {
  scopeKind: CityScopeKind;
  roadKm: number;
  highwayKm: number;
  arterialKm: number;
  collectorKm: number;
  localKm: number;
  blocks: number;            // land blocks (grid cells with frontage on the kept network)
  reservedBlocks: number;    // blocks kept unzoned for parks and services in later versions
  chunks: number;            // build chunks (superblocks with roads): the build job's units
  items: number;             // planned road net items over all chunks
  zoningCells: number;       // planned 8 m zone cells over all blocks (counted in the job's tasks)
  zoningQuads: number;       // zoning strips (marquee quads) in the plan
  zoneMix: CityZoneMixView[]; // planned zone cells by land-use family
  utilityWater: number;      // groundwater pumps planned
  utilitySewage: number;     // sewage outlets planned
  utilityPower: number;      // power plants planned
  utilityWaterCapacity: number;   // effective water capacity of the planned pumps
  utilitySewageCapacity: number;  // effective sewage capacity of the planned outlets
  utilityPowerCapacity: number;   // planned electricity production
  utilityWaterDemand: number;     // estimated water (and sewage) need
  utilityPowerDemand: number;     // estimated electricity need
  utilityUnmet: number;           // utility buildings that could not be sited (0 = every block served)
  externalLinks: number;          // (V5) access roads from the grid to existing roads near a small scope (0 = no external traffic)
  servicesFire: number;           // (V5) planned service buildings by kind (education = elementary + high, park = recreation)
  servicesPolice: number;
  servicesHealth: number;
  servicesEducation: number;
  servicesGarbage: number;
  servicesDeathcare: number;
  servicesPark: number;
  serviceUnmet: number;           // service buildings that could not be sited on the reserved blocks
  serviceResidents: number;       // planned residents the service demand was sized for
  serviceJobs: number;            // planned jobs
  amenities: number;              // (V5) reserved blocks handed to existing recipes (park / plaza / parking / shops)
  estimateSeconds: number;   // estimated build time shown on the review page (not a promise)
  junctions: number;
  gates: number;             // road outside connections in scope
  gatesAttached: number;     // of those, how many the highway attaches to
  connected: boolean;        // kept plan is one network and every block borders it
  towns: number;             // (V6) whole-map multi-centre towns (main + satellites); 0 on smaller scopes
  connectors: number;        // (V6) collector connectors stitching road-network components across gaps
  skippedRural: number;      // (V6) cells outside every town left unbuilt on the whole map
  skippedWater: number;      // skipped cells (grid cells of one layout cell size)
  skippedSteep: number;
  skippedObstacle: number;
  skippedIsolated: number;
  skippedHighway: number;
  skippedAreaM2: number;
  areaM2: number;
  cells: number;             // skippedWater + skippedSteep + skippedObstacle + skippedIsolated + skippedHighway
  ms: number;                // planning time of this layout
  center?: [number, number];
  density?: CityDensity;     // (V7) options the plan was made with
  style?: CityStyle;
  seed?: number;
  services?: boolean;
  parks?: boolean;
  theme?: string;            // (V7) city theme name at planning time
  edgeMarginM?: number;      // (V8) resolved edge margin (m)
  skippedMargin?: number;    // (V8) grid cells skipped by the edge margin
  railPresent?: boolean;     // (V8) map has an outside train connection
  railLinked?: boolean;      // (V8) station + connecting track planned
  railLinkM?: number;        // (V8) connecting rail length (m)
  railStationX?: number;     // (V8) station site centre
  railStationY?: number;
  powerPresent?: boolean;    // (V8) map has an outside power connection
  powerLinked?: boolean;     // (V8) transformer + high-voltage line planned
  powerLinkM?: number;       // (V8) connecting power line length (m)
  powerStationX?: number;    // (V8) transformer site centre
  powerStationY?: number;
  externalBuildings?: number; // (V8) station / transformer buildings planned
  externalNets?: number;     // (V8) rail / power net pieces planned
  validationOverlaps?: number;
  validationInvalidShapes?: number;
  tunnels?: number;          // (V9) highway underpasses (ramp / tunnel / ramp) on the kept city roads
  tunnelLengthM?: number;    // (V9) total tunnel length (m)
  tunnelUnmet?: number;      // (V9) crossings that could not get an underpass (cut back instead)
}

export interface CityZoneMixView {
  kind: string;              // "residential" | "commercial" | "office" | "mixed" | "industrial"
  cells: number;
}

export interface CityCategoryView {
  id: string;                // "roads" | "zones" | "water" | "power" | "services" | "amenities"; label key Placemaker.UI.City.Category.<id>
  planned: number;           // items planned over all chunks (road nets / zone cells / buildings / amenity blocks)
  built: number;             // items built
  skipped: number;           // planned - built (left out by the game, or in a failed chunk)
}

export interface CityChunkView {
  index: number;
  id: string;                // "1".."N"
  phase: CityChunkPhase;
  itemsPlanned: number;
  itemsBuilt: number;
  zoneCellsPlanned: number;
  zoneCellsBuilt: number;
  waterItemsPlanned?: number;   // utility buildings of the water/sewage category in this chunk
  waterItemsBuilt?: number;
  powerItemsPlanned?: number;   // power plants in this chunk
  powerItemsBuilt?: number;
  serviceItemsPlanned?: number; // (V5) service buildings in this chunk
  serviceItemsBuilt?: number;
  amenityItemsPlanned?: number; // (V5) amenity blocks composed & built in this chunk
  amenityItemsBuilt?: number;
  externalItemsPlanned?: number; // (V8) station / transformer + rail / power pieces of the external chunk
  externalItemsBuilt?: number;
  groupId?: number;
  seconds?: number;
  error?: LocText;
}

export interface CityCurrentView {
  index: number;
  id: string;
  progress: number;          // 0..1 inside the current chunk
  task?: "roads" | "buildings" | "amenities" | "external"; // (V7/V8) current sub-step of the chunk
}

export interface CityFailureView {
  index: number;
  id: string;                // chunk id "1".."N"
  error: LocText;
  seconds: number;
}

export interface CityBuildView {
  total: number;             // chunks
  done: number;              // chunks built
  failed: number;            // chunks failed
  remaining: number;         // total - done - failed
  percent: number;           // 0..100 over finished chunks (done + failed), monotonic
  elapsedSeconds: number;
  etaSeconds?: number;       // absent until one chunk finished
  current?: CityCurrentView;
  categories: CityCategoryView[];
  chunks: CityChunkView[];
  failures: CityFailureView[]; // (V6) failed chunks with their reason (single-chunk failure isolation)
}

export interface CitySandboxView {
  unlockAll: boolean;
  unlimitedMoney: boolean;
  unlockMapTiles: boolean;
}

/** "city" binding — the whole city panel state. Absent fields are tolerated (older DLL). */
export interface CityState {
  protocol?: number;
  view: boolean;             // the player asked for the city page (or a job opened it)
  stage: CityStage;
  scope: CityScopeView;      // currently selected scope
  options?: CityOptionsView; // (V7) selected plan options
  planning?: CityPlanningView;
  plan?: CityPlanView;       // reviewed plan (planned / building / done / cancelled / failed)
  build?: CityBuildView;     // build progress and result (building / done / cancelled / failed)
  message?: LocText;         // overall failure / refusal reason
  sandbox: CitySandboxView;
}

export const Values = {
  state: "state",           // ToolState
  catalog: "catalog",       // Catalog
  design: "design",         // DesignState
  summary: "summary",       // Summary
  assets: "assets",         // AssetLists
  managed: "managed",       // ManagedGroup | null
  city: "city",             // CityState (PROTOCOL 25)
} as const;

// ─────────────────────────── Triggers (UI → C#) ───────────────────────────
// Arguments are primitives; structured args are JSON strings.

export const Triggers = {
  toggleTool: "toggleTool",                 // ()
  close: "close",                           // ()
  setPanelCollapsed: "setPanelCollapsed",   // (collapsed: boolean)

  goToStage: "goToStage",                   // (stage: Stage) — only if in state.reachable
  primary: "primary",                       // () — same as Enter
  undo: "undo",                             // ()
  redo: "redo",                             // ()

  setAreaMode: "setAreaMode",               // (mode: AreaMode)
  setBrush: "setBrush",                     // (shape: BrushShape, size: number, angle: number)
  setBrushRules: "setBrushRules",           // (json: Partial<BrushRules> as a JSON string) — s11
  resetBrushRules: "resetBrushRules",       // () — s11
  clearArea: "clearArea",                   // ()

  selectRecipe: "selectRecipe",             // (recipeId: string)
  focusStep: "focusStep",                   // (path: string)
  addLayer: "addLayer",                     // (parentPath: string, layerId: string, target: string)
  removeStep: "removeStep",                 // (path: string)
  moveStep: "moveStep",                     // (path: string, delta: number)
  setStepEnabled: "setStepEnabled",         // (path: string, enabled: boolean)
  setStepTarget: "setStepTarget",           // (path: string, target: string)
  overrideRegion: "overrideRegion",         // (parentPath: string, regionKey: string, layerId: string | "")  "" removes override

  setValue: "setValue",                     // (path: string, controlId: string, valueJson: string) — commit (undoable)
  previewValue: "previewValue",             // (path: string, controlId: string, valueJson: string) — live while dragging
  endPreview: "endPreview",                 // ()
  resetStep: "resetStep",                   // (path: string)
  applyPreset: "applyPreset",               // (path: string, presetId: string)
  randomize: "randomize",                   // (path: string) — "" = whole recipe; respects locked values
  unlockValue: "unlockValue",               // (path: string, controlId: string)
  startMarkers: "startMarkers",             // (path: string, kind: string) — enter marker placement
  clearMarkers: "clearMarkers",             // (path: string, kind: string)

  saveRecipeAs: "saveRecipeAs",             // (name: string) — player recipe from current design
  deleteRecipe: "deleteRecipe",             // (recipeId: string)
  saveAsDefault: "saveAsDefault",           // (path: string) — this layer's values become defaults

  requestAssets: "requestAssets",           // (category: string)

  manageGroup: "manageGroup",               // (groupId: number)
  editGroup: "editGroup",                   // (groupId: number)
  removeGroup: "removeGroup",               // (groupId: number)
  renameGroup: "renameGroup",               // (groupId: number, name: string)
  setAnarchy: "setAnarchy",                 // (enabled: boolean)
  locate: "locate",                         // (x: number, y: number, z: number) — move camera to an issue
  acknowledgePermanent: "acknowledgePermanent", // (ack: boolean) — required before Build when summary.permanent is non-empty (Enter included)
  setMarkerKind: "setMarkerKind",           // (path: string, kind: string) — which marker type the next click places (entrance types etc.)
  removeMarker: "removeMarker",             // (path: string, index: number)
  setFeature: "setFeature",                 // (path: string, featureLayerId: string, enabled: boolean)
  setPreviewMode: "setPreviewMode",         // (mode: "sketch" | "ghost")
  selectPreset: "selectPreset",             // (layerId: string, presetId: string) — select type (single-layer recipe) + apply preset; undoable
  savePreset: "savePreset",                 // (path: string, presetId: string) — overwrite custom preset, or override a built-in, with the step's current settings+features
  savePresetAs: "savePresetAs",             // (path: string, name: string) — new custom preset from the step's current settings+features; becomes active
  renamePreset: "renamePreset",             // (layerId: string, presetId: string, name: string) — custom only
  deletePreset: "deletePreset",             // (layerId: string, presetId: string) — custom: delete; overridden built-in: reset to default
  exportPresets: "exportPresets",           // () — (re)write presets.json, sets design.presetsFile
  // s17 park stats (Review). Per build: kept with the recipe (undoable) and the build's receipt; never re-plans.
  setParkStat: "setParkStat",               // (id: ParkStatId, valueJson: string) — override one stat
  resetParkStat: "resetParkStat",           // (id: ParkStatId | "") — back to suggested; "" = all
  setParkStatsKeepVanilla: "setParkStatsKeepVanilla", // (keep: boolean) — clamp to the vanilla range
  // s22 preview legend. Hover isolates one layer on the map; show / hide persists for the game session.
  hoverLegend: "hoverLegend",               // (layerId: string) — "" = none
  setLegendVisible: "setLegendVisible",     // (layerId: string, visible: boolean)
  resetLegend: "resetLegend",               // () — every layer back to its default
  // s53 build audit: hover a "Left out" reason to mark where those pieces would have been ("" = none).
  hoverAudit: "hoverAudit",                 // (reasonId: string)
  // City mode (V2, PROTOCOL 25)
  cityView: "cityView",                     // (open: boolean) — show / hide the city page (back to the area tool)
  cityScope: "cityScope",                   // (kind: "tile" | "two" | "region" | "map") — choose the scope, clears a reviewed plan
  cityDensity: "cityDensity",               // (density: CityDensity) — V7
  cityStyle: "cityStyle",                   // (style: CityStyle) — V7
  citySeed: "citySeed",                     // (seed: number) — V7
  cityServices: "cityServices",             // (on: boolean) — V7
  cityParks: "cityParks",                   // (on: boolean) — V7
  cityEdgeMargin: "cityEdgeMargin",         // (metres: number) — V8; 0 = scope default
  cityPlan: "cityPlan",                     // () — plan the selected scope (latest request wins; allowed while planning)
  cityPlanCancel: "cityPlanCancel",         // () — cancel the running plan
  cityStart: "cityStart",                   // () — build the reviewed plan (chunks, paused game)
  cityCancel: "cityCancel",                 // () — cancel the running build (keeps chunks already built)
} as const;

// ─────────────────────────── Localisation ───────────────────────────
// All keys are registered with the game's LocalizationManager by C# (Lang/<locale>.json,
// late community locales supported). UI uses translate(key, fallback). Key prefix: "Placemaker.".
