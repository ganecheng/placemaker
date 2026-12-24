# Placemaker architecture & working rules

Read with `DESIGN.md` (UX) and `RESEARCH-NOTES.md` (CS2 engine rules — **mandatory checklist**).

## Big idea: recipes of layers

An area runs a **recipe**: a tree of layers (`Core/Composition.cs`).

| Layer kind | Examples | Does |
|---|---|---|
| Fill | park, plaza, parking, roads, campground | turns a region into something; may emit sub-regions (`block`, `green`, `edge`, `core`…) |
| Split | split (divider line / ratio) | cuts a region into `part:0`, `part:1`… |
| AddOn | fountain, playground, restrooms, big trees, edge zoning, picnic area | adds to a filled region, avoiding `ReservedSpace` |

Built-in "types" in the Make row are shipped recipes (`Recipes/*.json`): Parking, Plaza, Park,
Roads, Roads + Parks, Park | Plaza split… Player recipes later = same JSON saved in ModsData.

**Adding a new type** = one class implementing `IAreaGenerator` with `[AreaGenerator(order)]`,
its `Lang/en-US.<layer>.json` keys, optionally a shipped recipe JSON. Nothing else changes:
registry, schema-driven UI, undo, presets, receipts and composer pick it up.

## Folder layout and ownership

```
Core/                  engine-free (.NET + Unity.Mathematics ONLY). Unit-tested on net9 without the game.
  Contracts.cs         IAreaGenerator, AreaInput/AreaPlan, schema, ReservedSpace      (owner: lead)
  Composition.cs       Recipe, Composer, Seeds, Pricing                                (owner: lead)
  AssetCategories.cs   shared asset vocabulary                                          (owner: lead)
  GeneratorRegistry.cs                                                                  (owner: lead)
  Geometry/            polygon math, surface acceptance, offset, brush mask, net graph  (owner: geometry)
  Layers/Park/  Layers/Plaza/  Layers/AddOns/  Layers/Split/                           (owner: park-plaza)
  Layers/Roads/  Layers/AddOns/EdgeZoning*                                            (owner: roads)
  Layers/Parking/                                                                       (owner: parking)
Game/                  CS2 systems (Game.*, Unity.Entities)
  Abstractions.cs      IBuildService, IGroupRegistry, IAssetCatalog, Services           (owner: lead)
  Tool/  Selection/  Overlay/  Preview/  UI/  Settings/  Localization/                 (owner: game-tool)
  Build/  Groups/  Assets/  Economy/                                                    (owner: game-build)
UI/src/                React panel, schema-driven; contract.ts is authoritative          (owner: ui)
UI/mock/               browser harness: real panel + mock backend; Playwright             (owner: ui)
Lang/en-US.<area>.json one file per area so parallel work never conflicts; loader merges Lang/<locale>*.json
Recipes/*.json         shipped recipes                                                  (owner: each layer)
Tests/Placemaker.Tests xUnit, links Core/**                                             (all; one file per area)
```

Only edit files you own. Need a contract change? Don't edit `Contracts.cs`/`Composition.cs`/
`Abstractions.cs`/`contract.ts` — write the proposal in `docs/proposals/<you>.md` and work
around it; the lead merges contract changes.

## Code rules

1. **Core is pure.** No `Game.*`, `Colossal.*`, `Unity.Entities`, `UnityEngine` in `Core/`. Only `Unity.Mathematics`.
   C# 9 / net48-compatible (no `Span` tricks needing net core, no `init`, no records, no default interface methods).
2. **Layers are deterministic and cancellable.** Same input → same plan. Check `cancel` between phases.
   Never throw for bad geometry; return `PlanIssue`s. Budget: < 250 ms for a 5 ha area on one core.
3. **Never emit a surface CS2 will silently drop.** Every `PlannedSurface`/`PlannedArea` ring passes
   `Core/Geometry/SurfaceAcceptance` (0.1 m inset + ear-clip check, no edges < 0.3 m, no needles).
4. **Respect `input.Reserved`** (add-ons especially) and register what you place in your plan so the composer reserves it.
5. **No game asset names hard-coded as the only option.** Use `AssetRef(id, fallbacks…)` + categories; empty id = automatic.
6. **Localisation keys only** in plans/issues/schema (`Placemaker.<Area>.<Name>`), English text in `Lang/en-US.<area>.json`.
7. **Settings stability:** control ids and layer ids are save format. Never rename; add new ones.
8. Game layer: follow every rule in `RESEARCH-NOTES.md`. No Harmony unless unavoidable (and then guarded with `HarmonyPrepare` + try/catch at install). No debug hotkeys in release.
9. **No `SystemAPI`, `IJobEntity`, aspects** (we must compile without the Entities source generators). Use `EntityQuery`, `ComponentLookup`, `IJobChunk` or main-thread loops.
10. Comments explain *why* (engine constraints, measured numbers), not what. English only.
11. Every Core feature ships with tests in `Tests/Placemaker.Tests/<Area>Tests.cs`.

## Build & test

```
dotnet build Placemaker.csproj -c Release -p:SkipUI=true -p:Deploy=false   # compile check vs installed game DLLs
dotnet test Tests/Placemaker.Tests                                         # Core unit tests, no game needed
cd UI && npm run build                                                     # UI bundle
```
`Deploy` defaults to on: copies to `%USERPROFILE%\AppData\LocalLow\Colossal Order\Cities Skylines II\Mods\Placemaker`.
With the official toolchain installed (Options → Modding), the csproj switches to Mod.props/Mod.targets automatically.

## Runtime flow

```
ToolSystem (stage machine) ─ Selection (draw|block|paint|perimeter) → AreaShape
      │                       History (shape + recipe edits, one stack)
      ├─ SiteCapture (main thread snapshot: heights, nearby nets, obstacles, AssetInfo)
      ├─ PreviewWorker: Composer.Compose(recipe, area, site) on a worker; latest request wins
      ├─ Overlay + FilledPreview draw the ComposedPlan; Summary = stats + Pricing
      └─ primary(build) → IBuildService.Start(plan) → definitions → Temp → validate → apply → group
UI ⇄ PlacemakerUISystem: 6 JSON values (state, catalog, design, summary, assets, managed) + triggers (contract.ts)
```

## City mode (V0–V7)

The city builder fills a chosen scope with a whole planned city instead of one area. Everything it plans or builds is
ordinary game content so it stays in the save: loose roads, vanilla zoning, permanent utility / service buildings and
regular Placemaker recipe groups for parks and squares.

```
Core/City/
  CityScope.cs          tile (600 m) / two tiles (1.2 km) / region (1.8 km) / whole map (14.3 km) bounds
  CitySite.cs           plain snapshot: height / water / groundwater grid, existing nets, obstacles, road gates
  CityOptions.cs        V7 plan options: density (sparse/balanced/dense), style (auto/balanced/compact/garden),
                        seed, city services on/off, parks on/off; Apply() maps them to CityLayoutSettings
  CityLayout.cs         planner: grid -> highway & gates -> crossings -> connectors -> connectivity prune ->
                        blocks -> chunks; whole map uses 3 x 3 town slots (main + satellites), local streets only
                        around towns, collector connectors (V6) stitch road components; generators step 7-9:
  LandUse.cs            land use rings (density thresholds per options), industrial / reserved blocks (seed,
                        1/ReserveMod), zoning bands with grid-facing edges
  Utilities.cs          water / sewage / power per non-highway road component on reserved blocks
  Services.cs           demand per block; greedy coverage + capacity per service region, amenities per chunk (seed)
  CityChunkPlans.cs     per-chunk ComposedPlan; lazy=true keeps only counts until EnsurePlan() materialises a chunk
  CityJob.cs / CityProgress.cs / CityUi.cs   totals, progress, failure list, JSON state (PROTOCOL 30)
Game/City/
  CitySiteCaptureService.cs   frame-budgeted stream (BeginCapture / Step ~3.5 ms: heights -> water -> groundwater
                              -> nets -> obstacles -> gates); Capture() runs it synchronously
  CityPlanWorker.cs           Task.Run plan worker (CityLayout.Plan + lazy CityChunkPlans.Build)
  CityUtilitySpawnSystem.cs   permanent utility / service spawning: root + all marker subnets atomic in one frame
                              (GenerateObjectsSystem consumes them in the same phase); children batched 96/frame;
                              buildings scheduled within 1.5 ms/frame
  CityDirectorSystem.cs       UIUpdate state machine: streamed capture -> plan -> paused sandbox build chunk by
                              chunk (roads+zoning, buildings, amenities) -> done/cancelled/failed; lazy EnsurePlan,
                              connector / boundary attachment (ResolveChunkJoins), failure isolation, progress JSON
  CityRegistration.cs         system ordering (CityDirectorSystem before PlacemakerUISystem, spawner in Modification1)
UI/src/stages/CityStage.tsx   setup (scope + V7 options + help), planning, reviewed plan, building, result overview
```

**Suite**: `suite/scenarios/city.json` (single tile / region cancel / hills), `city-v5.json` (tile + two tiles with
lake), `city-map.json` (whole map), `city-grow.json` / `city-map-grow.json` / `city-full.json` (long grow) and
`city-maps.json` (whole-map check for every built-in map, run with `-Opt "world=map:<map name>"`). `SuiteSteps.City.cs`
drives the real UI triggers for scope / plan / options / start / cancel and records frame-time and memory metrics.

## Visual check (mandatory for layout work)

Render before you claim a layout is good:
`dotnet run -c Release --project Tests/Placemaker.Gallery -- --out docs/gallery` (≈35 s, real planners + real asset
footprints). Read the PNGs of the types/presets you touched and iterate until they look right. Renders are not
committed (ignored); `docs/gallery/REVIEW.md` holds known visual problems.
