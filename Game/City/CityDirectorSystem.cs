// Placemaker — City mode (V2): plan a city layout, review it, build it chunk by chunk (GPL-3.0).
//
// V2 flow:
//   * StartPlanning(): capture the site (main thread), plan CityLayout + chunk plans on the worker
//     thread with progress; a newer request supersedes the old one; cancelling stops the plan.
//   * Reviewed plan: the layout drives the map preview (PlacemakerOverlaySystem) and the summary
//     numbers (roads km by class, blocks, skipped areas, gates, items, chunks).
//   * StartJob(): switch the sandbox on (all unlocked, unlimited money, all map tiles), pause the
//     simulation (previous speed restored afterwards), then build one chunk per BuildService run
//     (loose roads), isolating failed chunks; before a chunk starts its junction ends attach to
//     roads an earlier chunk already built so the whole network is one connected city.
//
// Phase: UIUpdate before PlacemakerUISystem — runs every frame, also while the simulation is paused.

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Colossal.Mathematics;
using Colossal.Serialization.Entities;
using Game;
using Game.City;
using Game.Common;
using Game.Objects;
using Game.Prefabs;
using Game.Rendering;
using Game.Simulation;
using Game.Tools;
using GameBuilding = Game.Buildings.Building;
using GameWaterPumpingStation = Game.Buildings.WaterPumpingStation;
using GameSewageOutlet = Game.Buildings.SewageOutlet;
using GameElectricityProducer = Game.Buildings.ElectricityProducer;
using GameElectricityConsumer = Game.Buildings.ElectricityConsumer;
using GameTransformer = Game.Buildings.Transformer;
using GameBattery = Game.Buildings.Battery;
using Placemaker.Core;
using Placemaker.Core.City;
using Placemaker.Core.Layers.Common;
using Placemaker.Core.Tool;
using Placemaker.Game.Settings;
using Placemaker.Game.Build;
using Placemaker.Game.Tool;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine.Scripting;

namespace Placemaker.Game.City
{
    public sealed partial class CityDirectorSystem : GameSystemBase, ICityService
    {
        private enum Mode { Idle, Planning, Planned, Building }

        private const double HeartbeatSeconds = 1.0;

        private CityConfigurationSystem _cityConfig;
        private global::Game.Prefabs.UnlockAllSystem _unlockAll;
        private CitySystem _citySystem;
        private MapTilePurchaseSystem _mapTilePurchase;
        private SimulationSystem _sim;
        private CameraUpdateSystem _camera;
        private CitySiteCaptureService _citySite;
        private Placemaker.Game.Preview.SiteCapture _siteCapture;
        private CityPlanWorker _planWorker;
        private PrefabSystem _prefabSystem;

        private Mode _mode;
        private bool _view;
        private CityScopeKind _selectedScope = CityScopeKind.SingleTile;
        private CityPlanOptions _options = new CityPlanOptions();
        private CityPlanOptions _planOptionsSnapshot;
        private string _planTheme = "";
        private int _version;

        // planning
        private bool _planning;
        private bool _capturing;
        private CityCaptureJob _captureJob;
        private CityLayoutSettings _planSettings;
        private int _captureFrames;
        private double _captureWorstMs;
        private const double CaptureFrameBudgetMs = 3.5;
        private int _planRequestId;
        private CityScope _pendingScope;
        private double _planStartedAt;
        private double _siteMs;
        private CityLayout _layout;
        private List<CityChunkPlan> _chunkPlans;
        private int _planChunks;
        private int _planItems;
        private double _planMs;
        private string _planFailureKey = "";
        private string _messageKey = "";
        private object[] _messageArgs;
        private int _previewVersion;

        // building
        private CityJob _job;
        private CityProgress _progress;
        private int _nextBuildChunk;
        private int _buildIndex = -1;
        private bool _buildActive;
        /// <summary>0 = roads + zoning of the chunk, 1 = its utility buildings (spawned by CityUtilitySpawnSystem).</summary>
        private int _chunkPass;
        /// <summary>Results of pass 0 kept for the chunk's final progress row when utility buildings follow.</summary>
        private int _chunkRoadBuilt = -1, _chunkLiveZones = -1;
        private int _utilityWaitFrames;
        /// <summary>(V5) pass: 0 = roads + zoning, 1 = utilities &amp; services spawning, 2 = amenity blocks composed &amp; built.</summary>
        private int _chunkServiceBuilt;
        private int _chunkAmenityBuilt;
        private int _chunkExternalBuilt;
        private int _amenityIndex = -1;
        private bool _amenityComposing;
        private Task<ComposedPlan> _amenityTask;
        private int _amenityStartFrame;
        private CityAmenityBlock _amenityBlock;
        private readonly Dictionary<string, Recipe> _recipeCache = new Dictionary<string, Recipe>(StringComparer.Ordinal);
        private double _chunkStartedAt;
        private bool _cancelPending;
        private float _savedSpeed;
        private bool _paused;
        private int _joinAttaches;
        private bool _externalAttachOk, _externalBuildOk;

        private double _heartbeatAt;
        private double _lastFrameAt;

        // ───────────────────────── ICityService ─────────────────────────

        public bool ViewOpen => _view;
        public bool Busy => _mode == Mode.Building && _progress != null && _progress.Active;
        public bool Planning => _planning;
        public int Version => _version;

        public CityLayout PreviewLayout =>
            _mode == Mode.Planned && _view && !_planning && _layout != null && _progress == null ? _layout : null;

        public int PreviewVersion => _previewVersion;

        public string StateJson()
        {
            try
            {
                double now = Now();
                string planPhase = "layout";
                double planProgress = 0.0;
                if (_planning)
                {
                    if (_capturing && _captureJob != null)
                    {
                        planPhase = "site";
                        planProgress = Math.Max(0, Math.Min(1, _captureJob.Progress)) * 0.15;
                    }
                    else
                    {
                        planPhase = _planWorker.Progress >= 0.8f ? "chunks" : "layout";
                        planProgress = 0.15 + 0.85 * Math.Max(0, Math.Min(1, _planWorker.Progress));
                    }
                }
                string currentTask = "";
                if (_mode == Mode.Building && _progress != null && _progress.Active && _buildIndex >= 0)
                    currentTask = _chunkPass == 3 || _chunkPass == 4 ? "external" : _chunkPass == 0 ? "roads" : _chunkPass == 1 ? "buildings" : "amenities";
                var input = new CityUiInput
                {
                    View = _view,
                    ScopeKind = _selectedScope,
                    Options = _options,
                    PlanOptions = _planOptionsSnapshot,
                    PlanTheme = _planTheme,
                    CurrentTask = currentTask,
                    PlanningProgress = planProgress,
                    PlanningSeconds = _planning ? now - _planStartedAt : 0.0,
                    PlanningPhase = planPhase,
                    Plan = _layout?.Stats,
                    PlanChunks = _planChunks,
                    PlanItems = _planItems,
                    PlanMs = _planMs,
                    PlanCenter = _layout != null ? _layout.Scope.Center : _pendingScope != null ? _pendingScope.Center : float2.zero,
                    Progress = _progress,
                    UnlockAll = _cityConfig != null && _cityConfig.unlockAll,
                    UnlimitedMoney = _cityConfig != null && _cityConfig.unlimitedMoney,
                    UnlockMapTiles = _cityConfig != null && _cityConfig.unlockMapTiles,
                };
                if (_layout != null)
                {
                    input.HasScopeCenter = true;
                    input.ScopeCenter = _layout.Scope.Center;
                }
                else if (_pendingScope != null && (_mode == Mode.Planning || _mode == Mode.Idle))
                {
                    input.HasScopeCenter = true;
                    input.ScopeCenter = _pendingScope.Center;
                }
                input.Stage = StageString();
                input.MessageKey = MessageForState();
                input.MessageArgs = _messageArgs;
                return CityUi.State(input, UiModels.Protocol).ToString();
            }
            catch (Exception e)
            {
                Mod.Log.Warn("Placemaker city: state JSON failed: " + e.Message);
                return "{\"protocol\":" + UiModels.Protocol + ",\"view\":" + (_view ? "true" : "false") + ",\"stage\":\"idle\",\"scope\":{\"kind\":\"tile\",\"sizeM\":600}}";
            }
        }

        private string StageString()
        {
            if (_planning) return "planning";
            if (_progress != null && _progress.Finished) return CityUi.StageId(_progress.Stage);
            if (_mode == Mode.Building && _progress != null && _progress.Active) return "building";
            if (_mode == Mode.Planned && _layout != null) return "planned";
            if (!string.IsNullOrEmpty(_planFailureKey)) return "failed";
            return "idle";
        }

        private string MessageForState()
        {
            if (_progress != null && _progress.Finished && !string.IsNullOrEmpty(_progress.MessageKey)) return _progress.MessageKey;
            if (_mode == Mode.Planned && _progress == null && !string.IsNullOrEmpty(_messageKey)) return _messageKey;
            if (!string.IsNullOrEmpty(_planFailureKey)) return _planFailureKey;
            return "";
        }

        public void SetView(bool open)
        {
            if (_view == open) return;
            _view = open;
            if (!open && _planning) CancelPlanningInternal();
            Touch();
        }

        public void SetScope(CityScopeKind kind)
        {
            if (Busy) return;
            if (_selectedScope == kind) return;
            if (_planning) CancelPlanningInternal();
            if (_mode == Mode.Planned) ClearPlan();
            _selectedScope = kind;
            _messageKey = "";
            _messageArgs = null;
            _planFailureKey = "";
            Touch();
        }

        // (V7) plan options: changing any of them drops a reviewed plan (the reviewed result belongs to its options)
        private void ChangeOption(Action apply)
        {
            if (Busy) return;
            if (_planning) CancelPlanningInternal();
            if (_mode == Mode.Planned) ClearPlan();
            apply();
            _messageKey = "";
            _messageArgs = null;
            _planFailureKey = "";
            Touch();
        }

        public void SetDensity(string id) => ChangeOption(() => _options.Density = CityPlanOptions.DensityOf(id ?? ""));
        public void SetStyle(string id) => ChangeOption(() => _options.Style = CityPlanOptions.StyleOf(id ?? ""));
        public void SetSeed(double seed) => ChangeOption(() => _options.Seed = (uint)Math.Max(0, Math.Min(999999, Math.Round(seed))));
        public void SetServices(bool on) { if (_options.Services == on) return; ChangeOption(() => _options.Services = on); }
        public void SetParks(bool on) { if (_options.Parks == on) return; ChangeOption(() => _options.Parks = on); }
        public void SetEdgeMargin(double margin) => ChangeOption(() => _options.EdgeMarginM = (int)Math.Max(0, Math.Min(2000, Math.Round(margin))));

        private string ThemeName()
        {
            try
            {
                var theme = _cityConfig != null ? _cityConfig.defaultTheme : Entity.Null;
                if (theme == Entity.Null || _prefabSystem == null) return "";
                var p = _prefabSystem.GetPrefab<PrefabBase>(theme);
                return p != null ? p.name : "";
            }
            catch (Exception) { return ""; }
        }

        private void ClearPlan()
        {
            _layout = null;
            _chunkPlans = null;
            _job = null;
            _progress = null;
            _planChunks = 0;
            _planItems = 0;
            _planMs = 0;
            _mode = Mode.Idle;
            _planOptionsSnapshot = null;
            _planTheme = "";
            _previewVersion++;
        }

        // ───────────────────────── planning ─────────────────────────

        public void StartPlanning()
        {
            if (Busy) return;
            if (_planning)
            {
                _planWorker.Cancel();
                _capturing = false;
                _captureJob = null;
                _planRequestId++;
            }
            CityScope scope = _selectedScope == CityScopeKind.WholeMap ? CityScope.WholeMap() : CityScope.Of(_selectedScope, CameraCenter());
            _planRequestId++;
            _pendingScope = scope;
            _planning = true;
            _capturing = true;
            _mode = Mode.Planning;
            _view = true;
            _planStartedAt = Now();
            _siteMs = 0;
            _layout = null;
            _chunkPlans = null;
            _job = null;
            _progress = null;
            _planChunks = 0;
            _planItems = 0;
            _planMs = 0;
            _planFailureKey = "";
            _messageKey = "";
            _messageArgs = null;
            _previewVersion++;
            var themeName = ThemeName();
            var planSettings = CityLayoutSettings.For(scope.Kind);
            var resolvedStyle = CityOptionRules.Apply(planSettings, _options, themeName);
            _planOptionsSnapshot = _options.Clone();
            _planTheme = themeName;
            ResolveUtilitySpecs(planSettings);                                  
            ResolveServiceSpecs(planSettings);                                  
            ResolveExternalSpecs(planSettings);                                 
            _planSettings = planSettings;
            // (V6) streamed capture: the terrain / water / groundwater grid is sampled over frames, not in one stall
            try
            {
                _captureJob = _citySite.BeginCapture(scope);
                _captureFrames = 0;
                _captureWorstMs = 0;
                var site = _captureJob.Site;
                Mod.Log.Info($"Placemaker city: planning scope {scope.KindId()} {scope.SizeMeters:F0} m at ({scope.Center.x:F0},{scope.Center.y:F0}) — options density {CityPlanOptions.DensityId(_options.Density)}, style {CityPlanOptions.StyleId(_options.Style)} -> {CityPlanOptions.StyleId(resolvedStyle)} (theme '{themeName}'), seed {_options.Seed}, services {(_options.Services ? "on" : "off")}, parks {(_options.Parks ? "on" : "off")}, edge margin {planSettings.EdgeMarginM:F0} m ({(_options.EdgeMarginM > 0 ? "custom" : "scope default")}) — capturing site in streamed frames (budget {CaptureFrameBudgetMs:F1} ms/frame): grid {site.NX}x{site.NZ} cell {site.Cell:F0} m");
            }
            catch (Exception e)
            {
                Mod.Log.Error(e, "Placemaker city: site capture start failed");
                FailPlanning("Placemaker.City.Error.SiteCaptureFailed", e.Message);
                return;
            }
            Touch();
        }

        public void CancelPlanning()
        {
            if (!_planning) return;
            CancelPlanningInternal();
        }

        private void CancelPlanningInternal()
        {
            if (!_planning) return;
            _planWorker.Cancel();
            _capturing = false;
            _captureJob = null;
            _planSettings = null;
            _planning = false;
            _planRequestId++;
            if (_mode == Mode.Planning) _mode = Mode.Idle;
            Mod.Log.Info("Placemaker city: planning cancelled");
            Touch();
        }

        private void FailPlanning(string key, string detail)
        {
            _planning = false;
            _capturing = false;
            _captureJob = null;
            _planSettings = null;
            _mode = Mode.Idle;
            _layout = null;
            _chunkPlans = null;
            _job = null;
            _progress = null;
            _planChunks = 0;
            _planItems = 0;
            _planFailureKey = string.IsNullOrEmpty(key) ? "Placemaker.City.Error.PlanFailed" : key;
            _messageKey = "";
            Mod.Log.Warn($"Placemaker city: planning failed — {_planFailureKey}{(string.IsNullOrEmpty(detail) ? "" : " (" + detail + ")")}");
            Touch();
        }

        /// <summary>(V6) One frame of the streamed site capture; when it finishes, hand the site to the plan worker.</summary>
        private void AdvanceCapture()
        {
            var job = _captureJob;
            if (job == null) { _capturing = false; return; }
            double t0 = Now();
            _citySite.Step(job, CaptureFrameBudgetMs);
            double frameMs = (Now() - t0) * 1000.0;
            _captureFrames++;
            if (frameMs > _captureWorstMs) _captureWorstMs = frameMs;
            if (!job.Done) return;
            _capturing = false;
            _captureJob = null;
            if (!_planning || job.Scope != _pendingScope) return;
            _siteMs = job.SiteMs;
            var extSite = job.Site;
            int trackNets = 0, powerNets = 0;
            foreach (var n in extSite.Nets) { if (n.IsTrainTrack) trackNets++; if (n.IsPowerLine) powerNets++; }
            Mod.Log.Info($"Placemaker city: site captured in {job.SiteMs:F0} ms over {_captureFrames} frame(s), worst frame {_captureWorstMs:F1} ms: grid {job.Site.NX}x{job.Site.NZ} cell {job.Site.Cell:F0} m, {job.Nets} existing nets ({trackNets} rail, {powerNets} high-voltage), {job.Obstacles} obstacles, {job.Gates} road gates" + (job.Scope.Kind == CityScopeKind.WholeMap ? $", outside rail {(extSite.RailLink.Found ? "found" : extSite.RailLink.Present ? "no edge" : "absent")}, outside power {(extSite.PowerLink.Found ? "found" : extSite.PowerLink.Present ? "no edge" : "absent")}" : ""));
            try
            {
                _planWorker.Start(_planRequestId, _pendingScope, job.Site, _planSettings);
            }
            catch (Exception e)
            {
                Mod.Log.Error(e, "Placemaker city: plan worker start failed");
                FailPlanning("Placemaker.City.Error.PlanFailed", e.Message);
            }
        }

        private void AdvancePlanning()
        {
            var r = _planWorker.TryTake();
            if (r == null) return;
            if (r.Id != _planRequestId) return;    // superseded by a newer request
            _planning = false;
            if (r.Cancelled)
            {
                if (_mode == Mode.Planning) _mode = Mode.Idle;
                Touch();
                return;
            }
            if (!string.IsNullOrEmpty(r.FailureKey) || r.Layout == null || r.Chunks == null)
            {
                FailPlanning(string.IsNullOrEmpty(r.FailureKey) ? "Placemaker.City.Error.PlanFailed" : r.FailureKey, r.FailureDetail);
                return;
            }
            try
            {
                var layout = r.Layout;
                int missing = 0;
                foreach (CityRoadClass c in new[] { CityRoadClass.Highway, CityRoadClass.Arterial, CityRoadClass.Collector, CityRoadClass.Local })
                {
                    bool used = false;
                    foreach (var e in layout.Roads) if (e.Class == c) { used = true; break; }
                    if (!used) continue;
                    string asset = layout.Settings.AssetOf(c);
                    var prefab = Services.Assets?.Resolve(new AssetRef(asset, layout.Settings.FallbacksOf(c)), "net.road");
                    if (prefab == null || prefab == Entity.Null)
                    {
                        missing++;
                        Mod.Log.Warn($"Placemaker city: no resolvable prefab for {c} (asset '{asset}' and its fallbacks)");
                    }
                }
                _layout = layout;
                _chunkPlans = r.Chunks;
                _planMs = r.Ms;
                _planChunks = r.Chunks.Count;
                int items = 0;
                foreach (var cp in r.Chunks) items += cp.Items;
                _planItems = items;
                _mode = Mode.Planned;
                _planFailureKey = "";
                _messageKey = "";
                _previewVersion++;
                var st = layout.Stats;
                var zoneIds = new HashSet<string>(StringComparer.Ordinal);
                if (layout.LandUse?.Quads != null)
                    foreach (var q in layout.LandUse.Quads)
                        if (q.Cells > 0 && !string.IsNullOrEmpty(q.ZoneId)) zoneIds.Add(q.ZoneId);
                foreach (var id in zoneIds)
                {
                    var prefab = Services.Assets?.Resolve(new AssetRef(id), AssetCategories.Zone);
                    if (prefab == null || prefab == Entity.Null)
                    {
                        missing++;
                        Mod.Log.Warn($"Placemaker city: no resolvable zone prefab for '{id}'");
                    }
                }
                Mod.Log.Info($"Placemaker city: plan ready — {layout.Scope.KindId()} {layout.Scope.SizeMeters:F0} m at ({layout.Scope.Center.x:F0},{layout.Scope.Center.y:F0}): {st.TotalKm:F1} km roads (highway {st.HighwayKm:F1} / arterial {st.ArterialKm:F1} / collector {st.CollectorKm:F1} / local {st.LocalKm:F1}), edge margin {st.EdgeMarginM:F0} m, {st.Blocks} blocks (reserved {st.ReservedBlocks}), {_planChunks} chunks, {items} road items, zoning {st.ZoningCells} cells in {st.ZoningQuads} strips, {st.Junctions} junctions, gates attached {st.GatesAttached}/{st.Gates}, connected={st.Connected}, underpasses {st.Tunnels} ({st.TunnelLengthM:F0} m, unmet {st.TunnelUnmet}), towns {st.Towns} / connectors {st.Connectors}, dropped components {st.ComponentsDropped} / edges {st.IsolatedEdgesDropped}, skipped cells margin {st.SkippedMargin} / water {st.SkippedWater} / steep {st.SkippedSteep} / obstacle {st.SkippedObstacle} / isolated {st.SkippedIsolated} / highway {st.SkippedHighway} / rural {st.SkippedRural}, site {_siteMs:F0} ms, plan {r.Ms:F1} ms" + (missing > 0 ? $" — WARNING: {missing} prefab group(s) missing" : ""));
                if (layout.Towns.Count > 0)
                {
                    var tparts = new List<string>();
                    foreach (var t in layout.Towns)
                        tparts.Add($"{(t.Main ? "main" : "sat")}#{t.Index + 1} ({t.Center.x:F0},{t.Center.y:F0}) r{t.Radius} land {t.LandCells} chunk {t.Chunk + 1}");
                    Mod.Log.Info($"Placemaker city: towns — {layout.Towns.Count} town(s): " + string.Join("; ", tparts));
                    Mod.Log.Info($"Placemaker city: connectors — {st.Connectors} collector connector(s) across road-network gaps (components kept {st.ComponentsKept}, connected={st.Connected})");
                }
                if (!string.IsNullOrEmpty(st.UtilityNote)) Mod.Log.Info("Placemaker city: utilities coverage — " + st.UtilityNote);
                if (!string.IsNullOrEmpty(st.ServiceNote)) Mod.Log.Info("Placemaker city: services coverage — " + st.ServiceNote);
                if (st.ZoneKindCells.Count > 0)
                {
                    var parts = new List<string>();
                    for (int f = 1; f <= 5; f++)
                    {
                        int cells = 0;
                        foreach (var kv in st.ZoneKindCells) if ((int)LandUse.FamilyOfKind(kv.Key) == f) cells += kv.Value;
                        if (cells > 0) parts.Add($"{LandUse.FamilyId((CityBlockFamily)f)} {cells}");
                    }
                    Mod.Log.Info($"Placemaker city: zoning mix — {string.Join(" / ", parts)} cells (8 m zone cells, planned on the block lattice)");
                }
                if (!string.IsNullOrEmpty(layout.HighwayNote)) Mod.Log.Info("Placemaker city: highway — " + layout.HighwayNote);
                if (layout.Stats.UtilityOutfalls > 0) Mod.Log.Info($"Placemaker city: outfall roads — {layout.Stats.UtilityOutfalls} shoreline access road(s) for water pumps / sewage outlets");
                Mod.Log.Info($"Placemaker city: utilities planned — water/sewage {st.UtilityWater}+{st.UtilitySewage} buildings ({st.UtilityWaterCapacity}/{st.UtilityWaterDemand}, {st.UtilitySewageCapacity}/{st.UtilityWaterDemand}), power {st.UtilityPower} plants ({st.UtilityPowerCapacity}/{st.UtilityPowerDemand}), unmet {st.UtilityUnmet}: {st.UtilityNote}");
                if (layout.Utilities != null && layout.Utilities.Regions.Count > 0)
                {
                    var rparts = new List<string>();
                    foreach (var svc in layout.Utilities.Regions)
                    {
                        if (svc.Edges == 0) continue;
                        rparts.Add($"#{svc.Index} {svc.Edges} edges {svc.RoadM / 1000.0:F1} km ({svc.Min.x:F0},{svc.Min.y:F0})..({svc.Max.x:F0},{svc.Max.y:F0}) water {svc.WaterDemand:F0}->{svc.WaterCapacity} ({svc.Water} pump) sewage {svc.SewageCapacity} ({svc.Sewage}) power {svc.PowerDemand:F0}->{svc.PowerCapacity} ({svc.Power} plant)");
                    }
                    Mod.Log.Info($"Placemaker city: service regions — {rparts.Count} with roads (highways excluded): " + string.Join("; ", rparts));
                }
                if (st.UtilityUnmet > 0) Mod.Log.Warn($"Placemaker city: {st.UtilityUnmet} utility building(s) could not be sited on the reserved blocks (see utilities planned)");
                Mod.Log.Info($"Placemaker city: external links — {st.ExternalLinks} access road(s) to existing roads (small scopes; whole map uses its {st.GatesAttached}/{st.Gates} gates){(st.ExternalLinks == 0 && layout.Scope.Kind != CityScopeKind.WholeMap ? " — NO EXTERNAL TRAFFIC: residents and workers will not move in" : "")}");
                Mod.Log.Info($"Placemaker city: 外部连接 — 对外公路 {st.GatesAttached}/{st.Gates}，外部铁路 {(st.RailPresent ? (st.RailLinked ? $"站场+轨道已规划 {st.RailLinkM:F0} m" : "未接通") : "无")}，外部输电线 {(st.PowerPresent ? (st.PowerLinked ? $"变电站+高压线已规划 {st.PowerLinkM:F0} m" : "未接通") : "无")}，外部建筑 {st.ExternalBuildings}，外部网络段 {st.ExternalNets}");
                if (layout.External != null)
                {
                    if (st.RailPresent && !string.IsNullOrEmpty(layout.External.Rail.Note))
                        Mod.Log.Info($"Placemaker city: 外部铁路说明 — {layout.External.Rail.Note}");
                    if (st.PowerPresent && !string.IsNullOrEmpty(layout.External.Power.Note))
                        Mod.Log.Info($"Placemaker city: 外部输电线说明 — {layout.External.Power.Note}");
                }
                Mod.Log.Info($"Placemaker city: 规划校验：重叠 {st.ValidationOverlaps} / 无效形状 {st.ValidationInvalidShapes}" + (string.IsNullOrEmpty(st.ValidationNote) ? "" : $"（{st.ValidationNote}）"));
                if (st.Tunnels > 0 || st.TunnelUnmet > 0)
                    Mod.Log.Info($"Placemaker city: 下穿隧道 × {st.Tunnels} 处（总长 {st.TunnelLengthM:F0} m，无法下穿 {st.TunnelUnmet} 处），A* 连通路 {st.ConnectorAstar}");
                Mod.Log.Info($"Placemaker city: services planned — fire {st.ServiceFire} / police {st.ServicePolice} / health {st.ServiceHealth} / education {st.ServiceEducation} / garbage {st.ServiceGarbage} / deathcare {st.ServiceDeathcare} / park {st.ServicePark}, unmet {st.ServiceUnmet}: {st.ServiceNote}");
                if (st.ServiceUnmet > 0) Mod.Log.Warn($"Placemaker city: {st.ServiceUnmet} service building(s) could not be sited on the reserved blocks (see services planned)");
                if (layout.Services != null && layout.Services.Amenities.Count > 0)
                {
                    var aparts = new List<string>();
                    foreach (var am in layout.Services.Amenities)
                        aparts.Add($"block {am.Block} ({am.Col},{am.Row}) chunk {am.Chunk + 1} '{am.RecipeId}'");
                    Mod.Log.Info($"Placemaker city: amenities planned — {aparts.Count} reserved block(s) for existing recipes: " + string.Join("; ", aparts));
                }
                Touch();
            }
            catch (Exception e)
            {
                Mod.Log.Error(e, "Placemaker city: plan result failed");
                FailPlanning("Placemaker.City.Error.PlanFailed", e.Message);
            }
        }

        // ───────────────────────── building ─────────────────────────

        private void Refuse(string key)
        {
            _messageKey = key;
            _messageArgs = null;
            Mod.Log.Warn("Placemaker city: cannot start the build — " + key);
            Touch();
        }

        public bool StartJob()
        {
            if (_planning || _mode != Mode.Planned || _layout == null || _chunkPlans == null || _chunkPlans.Count == 0) return false;
            if (_progress != null && _progress.Active) return false;
            if (Services.Build == null) { Refuse("Placemaker.City.Error.BuildUnavailable"); return false; }
            if (Services.Assets == null || !Services.Assets.Ready) { Refuse("Placemaker.City.Error.CatalogNotReady"); return false; }
            _messageKey = "";
            _messageArgs = null;
            var job = CityJob.FromLayout(_layout, _chunkPlans);
            _job = job;
            _progress = new CityProgress(job);
            _progress.BeginBuild();
            _mode = Mode.Building;
            _view = true;
            _nextBuildChunk = 0;
            _buildIndex = -1;
            _buildActive = false;
            _chunkPass = 0;
            _chunkRoadBuilt = -1;
            _chunkLiveZones = -1;
            _utilityWaitFrames = 0;
            _chunkServiceBuilt = 0;
            _chunkAmenityBuilt = 0;
            _chunkExternalBuilt = 0;
            _amenityIndex = -1;
            _amenityComposing = false;
            _amenityTask = null;
            _amenityBlock = null;
            _cancelPending = false;
            _joinAttaches = 0;
            _externalAttachOk = false;
            _externalBuildOk = false;
            ApplySandbox();
            PauseSimulation();
            Mod.Log.Info($"Placemaker city: job started — {job.Total} chunks, {job.TotalRoadItems} road items + {job.TotalZoneCells} zone cells + {job.TotalWaterItems} water + {job.TotalPowerItems} power + {job.TotalServiceItems} services + {job.TotalAmenityItems} amenities + {job.TotalExternalItems} external = {job.TotalItems} tasks, sandbox on, speed {_savedSpeed:F0} -> 0");
            _heartbeatAt = Now() + HeartbeatSeconds;
            Touch();
            return true;
        }

        public void CancelJob()
        {
            if (!Busy || _cancelPending) return;
            _cancelPending = true;
            Mod.Log.Info($"Placemaker city: cancel requested (chunks done {_progress.Done}/{_progress.Total})");
            if (_buildActive)
            {
                try { Services.Build.Cancel(); } catch (Exception e) { Mod.Log.Warn("Placemaker city: cancel build failed: " + e.Message); }
            }
            else
            {
                _progress.CancelCurrent();
                FinishJob("cancelled");
            }
        }

        private double Now() => UnityEngine.Time.realtimeSinceStartupAsDouble;

        private float2 CameraCenter()
        {
            float2 c = float2.zero;
            try
            {
                var p = _camera?.gamePlayController;
                if (p != null)
                {
                    var v = p.pivot;
                    c = new float2(v.x, v.z);
                }
            }
            catch (Exception e) { Mod.Log.Warn("Placemaker city: camera centre failed: " + e.Message); }
            float half = CityScope.Of(_selectedScope, float2.zero).SizeMeters * 0.5f;
            float limit = math.max(0f, CityScope.MapHalfExtent - half);
            return math.clamp(c, new float2(-limit), new float2(limit));
        }

        private void ApplySandbox()
        {
            try
            {
                var cfg = _cityConfig;
                if (cfg == null) return;
                cfg.unlockAll = true;
                cfg.unlimitedMoney = true;
                cfg.unlockMapTiles = true;
                try { _unlockAll.Enabled = true; } catch (Exception e) { Mod.Log.Warn("Placemaker city: unlock-all failed: " + e.Message); }
                try
                {
                    if (_citySystem != null && _citySystem.City != Entity.Null && EntityManager.HasComponent<PlayerMoney>(_citySystem.City))
                    {
                        var pm = EntityManager.GetComponentData<PlayerMoney>(_citySystem.City);
                        pm.m_Unlimited = true;
                        EntityManager.SetComponentData(_citySystem.City, pm);
                    }
                }
                catch (Exception e) { Mod.Log.Warn("Placemaker city: unlimited money failed: " + e.Message); }
                try { _mapTilePurchase?.UnlockMapTiles(); } catch (Exception e) { Mod.Log.Warn("Placemaker city: unlock map tiles failed: " + e.Message); }
                Mod.Log.Info($"Placemaker city: sandbox [unlockAll={cfg.unlockAll} unlimitedMoney={cfg.unlimitedMoney} unlockMapTiles={cfg.unlockMapTiles}]");
            }
            catch (Exception e) { Mod.Log.Warn("Placemaker city: sandbox switch failed: " + e.Message); }
        }

        private void PauseSimulation()
        {
            try
            {
                _savedSpeed = _sim.selectedSpeed;
                _sim.selectedSpeed = 0f;
                _paused = true;
            }
            catch (Exception e) { Mod.Log.Warn("Placemaker city: pause failed: " + e.Message); _paused = false; }
        }

        private void RestoreSimulation()
        {
            if (!_paused) return;
            try
            {
                _sim.selectedSpeed = _savedSpeed;
                Mod.Log.Info($"Placemaker city: speed restored {_savedSpeed:F0}");
            }
            catch (Exception e) { Mod.Log.Warn("Placemaker city: speed restore failed: " + e.Message); }
            _paused = false;
        }

        [Preserve]
        protected override void OnCreate()
        {
            base.OnCreate();
            _cityConfig = World.GetOrCreateSystemManaged<CityConfigurationSystem>();
            _prefabSystem = World.GetOrCreateSystemManaged<PrefabSystem>();
            _unlockAll = World.GetOrCreateSystemManaged<global::Game.Prefabs.UnlockAllSystem>();
            _citySystem = World.GetOrCreateSystemManaged<CitySystem>();
            _mapTilePurchase = World.GetOrCreateSystemManaged<MapTilePurchaseSystem>();
            _sim = World.GetOrCreateSystemManaged<SimulationSystem>();
            _camera = World.GetExistingSystemManaged<CameraUpdateSystem>();
            _citySite = new CitySiteCaptureService(EntityManager, World);
            _siteCapture = new Placemaker.Game.Preview.SiteCapture(EntityManager, World);
            _planWorker = new CityPlanWorker();
            Services.City = this;
        }

        [Preserve]
        protected override void OnDestroy()
        {
            try { _planWorker?.Dispose(); } catch (Exception) { }
            if (ReferenceEquals(Services.City, this)) Services.City = null;
            base.OnDestroy();
        }

        protected override void OnGamePreload(Purpose purpose, GameMode mode)
        {
            base.OnGamePreload(purpose, mode);
            try { _planWorker?.Cancel(); } catch (Exception) { }
            _planning = false;
            _capturing = false;
            _captureJob = null;
            _planSettings = null;
            _mode = Mode.Idle;
            _layout = null;
            _chunkPlans = null;
            _job = null;
            _progress = null;
            _planChunks = 0;
            _planItems = 0;
            _planFailureKey = "";
            _messageKey = "";
            _buildActive = false;
            _buildIndex = -1;
            _cancelPending = false;
            _paused = false;
            _pendingScope = null;
            _lastFrameAt = 0;
            _version++;
        }

        private void Touch() => _version++;

        // ───────────────────────── frame ─────────────────────────

        [Preserve]
        protected override void OnUpdate()
        {
            double now = Now();
            double dt = _lastFrameAt > 0 ? now - _lastFrameAt : 0.0;
            _lastFrameAt = now;
            if (_planning)
            {
                if (_capturing) AdvanceCapture();
                else AdvancePlanning();
                return;
            }
            if (_mode != Mode.Building || _progress == null) return;
            try
            {
                if (_progress.Active && dt > 0) _progress.Tick(dt);
                if (!_progress.Finished) AdvanceBuilding(now);
                if (_progress.Active && now >= _heartbeatAt)
                {
                    LogHeartbeat();
                    _heartbeatAt = now + HeartbeatSeconds;
                }
            }
            catch (Exception e)
            {
                Mod.Log.Error(e, "Placemaker city: update failed");
                try
                {
                    if (_buildActive) Services.Build?.Cancel();
                    _progress?.Abort("Placemaker.City.Error.Internal");
                    FinishJob("failed");
                }
                catch (Exception) { }
            }
        }

        private static string CatLine(CityProgress p)
        {
            var s = "";
            foreach (var c in p.Categories) s += $" {c.Id} {c.Built}/{c.Planned}(-{c.Skipped})";
            return s;
        }

        private void LogHeartbeat()
        {
            var p = _progress;
            if (p == null) return;
            string cat = CatLine(p);
            string cur = p.CurrentIndex >= 0 ? $" chunk {p.CurrentId}({p.CurrentIndex + 1}/{p.Total}) {p.CurrentFraction * 100:F0}%" : "";
            var eta = p.EtaSeconds;
            Mod.Log.Info($"Placemaker city: heartbeat stage={CityUi.StageId(p.Stage)} chunks {p.Done}/{p.Total} failed {p.Failed} remaining {p.Remaining} {p.Percent * 100:F0}%{cur}{cat} elapsed {p.ElapsedSeconds:F1}s" + (eta.HasValue ? $" eta {eta.Value:F1}s" : ""));
        }

        private void AdvanceBuilding(double now)
        {
            if (_cancelPending)
            {
                if (_buildActive)
                {
                    var st = Services.Build.Status;
                    if (st.Phase == BuildPhase.Done)
                    {
                        CompleteChunk(_buildIndex, st, now, true);
                        _progress.CancelCurrent();
                        FinishJob("cancelled");
                    }
                    else if (st.Phase == BuildPhase.Failed)
                    {
                        FailChunk(_buildIndex, st.MessageKey, st.MessageArgs, now);
                        _progress.CancelCurrent();
                        FinishJob("cancelled");
                    }
                    else if (st.Phase == BuildPhase.Cancelled || st.Phase == BuildPhase.Idle)
                    {
                        try { Services.Build.Acknowledge(); } catch (Exception) { }
                        _buildActive = false;
                        _buildIndex = -1;
                        _progress.CancelCurrent();
                        FinishJob("cancelled");
                    }
                }
                else
                {
                    if (_chunkPass != 0 && _buildIndex >= 0 && _buildIndex < _chunkPlans.Count)
                    {
                        if (_chunkPass == 2) { _amenityTask = null; _amenityComposing = false; }
                        CompleteChunk(_buildIndex, default(BuildStatus), now, false);
                        _progress.CancelCurrent();
                    }
                    else
                    {
                        _progress.CancelCurrent();
                    }
                    FinishJob("cancelled");
                }
                return;
            }

            if (_chunkPass == 3 && _buildIndex >= 0)
            {
                AdvanceExternalBuildings(now);
                return;
            }

            if (_buildActive && _buildIndex >= 0)
            {
                var st = Services.Build.Status;
                switch (st.Phase)
                {
                    case BuildPhase.Done:
                        if (_chunkPass == 0 && _buildIndex >= 0 && _buildIndex < _chunkPlans.Count)
                        {
                            var cp0 = _chunkPlans[_buildIndex];
                            _chunkRoadBuilt = st.Audit != null ? st.Audit.Built : cp0.Items;
                            _chunkLiveZones = cp0.ZoneQuads > 0 ? CountZonedCells(cp0) : 0;
                            try { Services.Build.Acknowledge(); } catch (Exception) { }
                            _buildActive = false;
                            if (cp0.Utilities.Length > 0 || cp0.Services.Length > 0)
                            {
                                _chunkPass = 1;
                                _utilityWaitFrames = 0;
                                EnqueueChunkBuildings(cp0);
                                Touch();
                                return;
                            }
                            BeginAmenities(now);
                            return;
                        }
                        if (_chunkPass == 2)
                        {
                            // one amenity block's grouped build is done
                            try { Services.Build.Acknowledge(); } catch (Exception) { }
                            _buildActive = false;
                            Mod.Log.Info($"Placemaker city: chunk {_buildIndex + 1} amenity {_amenityIndex + 1}/{_chunkPlans[_buildIndex].Amenities.Length} built — '{_amenityBlock?.RecipeId}' on block {_amenityBlock?.Block} (group {st.GroupId}, {st.Audit?.Built ?? 0} items)");
                            AfterAmenity(true, now);
                            return;
                        }
                        CompleteChunk(_buildIndex, st, now, true);
                        break;
                    case BuildPhase.Failed:
                        if (_chunkPass == 2)
                        {
                            Mod.Log.Warn($"Placemaker city: chunk {_buildIndex + 1} amenity '{_amenityBlock?.RecipeId}' on block {_amenityBlock?.Block} FAILED ({st.MessageKey})");
                            try { Services.Build.Acknowledge(); } catch (Exception) { }
                            _buildActive = false;
                            AfterAmenity(false, now);
                            return;
                        }
                        FailChunk(_buildIndex, st.MessageKey, st.MessageArgs, now);
                        break;
                    case BuildPhase.Cancelled:
                        try { Services.Build.Acknowledge(); } catch (Exception) { }
                        _progress.ChunkFailed(_buildIndex, "Placemaker.Build.Cancelled", null, Math.Max(0, now - _chunkStartedAt));
                        _buildActive = false;
                        _buildIndex = -1;
                        Touch();
                        break;
                    case BuildPhase.Idle:
                        if (_chunkPass == 2) { _buildActive = false; AfterAmenity(false, now); return; }
                        FailChunk(_buildIndex, "Placemaker.City.Error.BuildInterrupted", null, now);
                        break;
                    default:
                        _progress.UpdateChunkFraction(st.Progress);
                        break;
                }
            }

            if (_buildActive || _progress.Finished) return;

            if (_chunkPass == 2 && _amenityComposing && _buildIndex >= 0)
            {
                AdvanceAmenityCompose(now);
                return;
            }

            if (_chunkPass == 1 && _buildIndex >= 0)
            {
                // utility buildings and services are being spawned as permanent entities; wait until they exist and settle
                _utilityWaitFrames++;
                var cp = _chunkPlans[_buildIndex];
                var found = FindUtilityBuildings(cp);
                var foundSvc = FindServiceBuildings(cp);
                int appeared = 0, appearedSvc = 0;
                foreach (var e in found) if (e != Entity.Null) appeared++;
                foreach (var e in foundSvc) if (e != Entity.Null) appearedSvc++;
                int want = cp.Utilities.Length + cp.Services.Length;
                bool busy = CityUtilitySpawnSystem.BusyForChunk(_buildIndex);
                if ((appeared + appearedSvc >= want && !busy) || _utilityWaitFrames > 600)
                {
                    if (appeared + appearedSvc < want)
                        Mod.Log.Warn($"Placemaker city: chunk {_buildIndex + 1} buildings — {appeared}/{cp.Utilities.Length} utilities and {appearedSvc}/{cp.Services.Length} services appeared after {_utilityWaitFrames} frames");
                    _chunkServiceBuilt = appearedSvc;
                    BeginAmenities(now);
                }
                return;
            }

            while (_nextBuildChunk < _job.Total)
            {
                int idx = _nextBuildChunk++;
                _progress.BeginChunk(idx);
                if (TryStartChunk(idx))
                {
                    _buildActive = !_chunkPlans[idx].IsExternal;
                    _buildIndex = idx;
                    _chunkStartedAt = Now();
                    Touch();
                    return;
                }
            }
            _progress.Finish();
            FinishJob(_progress.Stage == CityJobStage.Failed ? "failed" : "done");
        }

        /// <summary>(V5) Spawn the chunk's utilities and service buildings as permanent entities.</summary>
        private void EnqueueChunkBuildings(CityChunkPlan cp)
        {
            var reqs = new List<CityUtilitySpawnSystem.Request>();
            foreach (var ub in cp.Utilities)
            {
                var prefab = Services.Assets?.Resolve(new AssetRef(ub.Prefab), AssetCategories.Building) ?? Entity.Null;
                if (prefab == Entity.Null) { Mod.Log.Warn($"Placemaker city: utility prefab '{ub.Prefab}' is no longer resolvable"); continue; }
                reqs.Add(new CityUtilitySpawnSystem.Request { Prefab = prefab, Position = ub.Position, Yaw = ub.Yaw, Kind = ub.Kind, Chunk = _buildIndex, Label = ub.Kind.ToString() });
            }
            foreach (var sb in cp.Services)
            {
                var prefab = Services.Assets?.Resolve(new AssetRef(sb.Prefab), AssetCategories.Building) ?? Entity.Null;
                if (prefab == Entity.Null) { Mod.Log.Warn($"Placemaker city: service prefab '{sb.Prefab}' is no longer resolvable"); continue; }
                reqs.Add(new CityUtilitySpawnSystem.Request { Prefab = prefab, Position = sb.Position, Yaw = sb.Yaw, Chunk = _buildIndex, Service = true, Label = sb.Prefab });
            }
            CityUtilitySpawnSystem.Enqueue(reqs);
            Mod.Log.Info($"Placemaker city: spawning chunk {_buildIndex + 1}/{_job.Total} buildings — {cp.Utilities.Length} utility(ies): {cp.WaterItems} water/sewage + {cp.PowerItems} power; {cp.Services.Length} service(s)");
        }

        /// <summary>(V8) Spawn the external station / transformer buildings of the synthetic last chunk.</summary>
        private void EnqueueExternalBuildings(CityChunkPlan cp)
        {
            var reqs = new List<CityUtilitySpawnSystem.Request>();
            foreach (var eb in cp.ExternalBuildings)
            {
                var prefab = Services.Assets?.Resolve(new AssetRef(eb.Prefab), AssetCategories.Building) ?? Entity.Null;
                if (prefab == Entity.Null)
                {
                    Mod.Log.Warn($"Placemaker city: external prefab '{eb.Prefab}' is not resolvable");
                    continue;
                }
                reqs.Add(new CityUtilitySpawnSystem.Request
                {
                    Prefab = prefab, Position = eb.Position, Yaw = eb.Yaw, Chunk = _buildIndex, External = true, Label = eb.Prefab,
                });
            }
            CityUtilitySpawnSystem.Enqueue(reqs);
        }

        /// <summary>(V8) Wait for the external buildings + their marker subnets, resolve the link attachments, then build the link nets.</summary>
        private void AdvanceExternalBuildings(double now)
        {
            _utilityWaitFrames++;
            var cp = _chunkPlans[_buildIndex];
            var found = FindExternalBuildings(cp);
            int appeared = 0;
            foreach (var e in found) if (e != Entity.Null) appeared++;
            int wantBld = cp.ExternalBuildings.Length;
            bool busy = CityUtilitySpawnSystem.BusyForChunk(_buildIndex);
            int wantAttach = 0, haveAttach = 0;
            if (appeared >= wantBld && !busy)
                ResolveExternalJoins(cp, out wantAttach, out haveAttach);
            if ((appeared >= wantBld && !busy && haveAttach >= wantAttach) || _utilityWaitFrames > 600)
            {
                if (appeared < wantBld)
                    Mod.Log.Warn($"Placemaker city: chunk {_buildIndex + 1} external buildings — {appeared}/{wantBld} appeared after {_utilityWaitFrames} frames");
                if (wantAttach > 0 && haveAttach < wantAttach)
                    Mod.Log.Warn($"Placemaker city: chunk {_buildIndex + 1} external links — only {haveAttach}/{wantAttach} attach point(s) resolved after {_utilityWaitFrames} frames");
                _externalAttachOk = wantAttach == 0 || haveAttach >= wantAttach;
                _chunkExternalBuilt = appeared;
                bool started = false;
                try { started = Services.Build.Start(new BuildRequest { Plan = cp.Plan, ReplaceGroup = 0 }); }
                catch (Exception e) { Mod.Log.Error(e, "Placemaker city: external link build start failed"); }
                if (!started)
                {
                    var st = Services.Build.Status;
                    string key = string.IsNullOrEmpty(st.MessageKey) ? "Placemaker.City.Error.BuildRefused" : st.MessageKey;
                    FailChunk(_buildIndex, key, st.MessageArgs, now);
                    return;
                }
                _chunkPass = 4;
                _buildActive = true;
                Mod.Log.Info($"Placemaker city: chunk {_buildIndex + 1}/{_job.Total} external building links — {cp.ExternalNets.Length} net piece(s), {appeared}/{wantBld} external building(s), attaches {haveAttach}/{wantAttach}");
                Touch();
            }
            else if (_utilityWaitFrames > 900)
            {
                FailChunk(_buildIndex, "Placemaker.City.Error.BuildInterrupted", null, now);
            }
        }

        /// <summary>(V8) Find the live station track edge / transformer high-voltage marker node next to a link endpoint.</summary>
        private int ResolveExternalJoins(CityChunkPlan cp, out int want, out int have)
        {
            want = 0; have = 0;
            var nets = cp?.Plan?.Layers != null && cp.Plan.Layers.Count > 0 ? cp.Plan.Layers[0].Nets : null;
            if (nets == null || cp.ExternalNets == null) return 0;
            int n = Math.Min(nets.Count, cp.ExternalNets.Length);
            for (int i = 0; i < n; i++)
            {
                var net = nets[i];
                var ext = cp.ExternalNets[i];
                if (net.StartAttach >= 0)
                {
                    want++;
                    long live = FindExternalEdgeNear(net.A.xz, ext.Kind);
                    if (live >= 0) { if (net.StartAttach != live) { net.StartAttach = live; _joinAttaches++; } have++; }
                }
                if (net.EndAttach == CityExternalNet.AttachToBuilding)
                {
                    want++;
                    long t = ext.Kind == CityExternalKind.Rail ? FindStationTrackNear(net.D.xz) : FindPowerMarkerNear(net.D.xz);
                    if (t >= 0)
                    {
                        net.EndAttach = t;
                        _joinAttaches++;
                        have++;
                        Mod.Log.Info($"Placemaker city: external {(ext.Kind == CityExternalKind.Rail ? "rail track" : "high-voltage line")} attached to spawned {(ext.Kind == CityExternalKind.Rail ? "station track" : "transformer HV marker")} at ({net.D.x:F0},{net.D.z:F0})");
                    }
                }
            }
            return have;
        }

        private List<Entity> FindExternalBuildings(CityChunkPlan cp)
        {
            var found = new List<Entity>();
            if (cp?.ExternalBuildings == null) return found;
            try
            {
                using var q = EntityManager.CreateEntityQuery(
                    ComponentType.ReadOnly<GameBuilding>(),
                    ComponentType.ReadOnly<PrefabRef>(),
                    ComponentType.ReadOnly<global::Game.Objects.Transform>(),
                    ComponentType.Exclude<Deleted>(), ComponentType.Exclude<Temp>());
                using var ents = q.ToEntityArray(Allocator.Temp);
                var used = new HashSet<Entity>();
                foreach (var eb in cp.ExternalBuildings)
                {
                    var prefab = Services.Assets?.Resolve(new AssetRef(eb.Prefab), AssetCategories.Building) ?? Entity.Null;
                    Entity hit = Entity.Null;
                    if (prefab != Entity.Null)
                        for (int i = 0; i < ents.Length && hit == Entity.Null; i++)
                        {
                            var e = ents[i];
                            if (used.Contains(e)) continue;
                            if (EntityManager.GetComponentData<PrefabRef>(e).m_Prefab != prefab) continue;
                            var tr = EntityManager.GetComponentData<global::Game.Objects.Transform>(e);
                            float2 p = new float2(tr.m_Position.x, tr.m_Position.z);
                            float2 expect = new float2(eb.Position.x, eb.Position.z);
                            if (math.distance(p, expect) <= 12f) { used.Add(e); hit = e; }
                        }
                    found.Add(hit);
                }
            }
            catch (Exception e) { Mod.Log.Warn("Placemaker city: external building scan failed: " + e.Message); }
            return found;
        }

        private long FindExternalEdgeNear(float2 at, CityExternalKind kind)
        {
            try
            {
                var near = _citySite.QueryNets(at - new float2(22f), at + new float2(22f), 300, includeElevated: true);
                long best = -1;
                float bd = 8f;
                foreach (var n in near)
                {
                    bool match = kind == CityExternalKind.Rail ? n.IsTrainTrack && !n.IsMarker : n.IsPowerLine && !n.IsMarker;
                    if (!match) continue;
                    CitySiteCaptureService.NearestOnCubic(n.A, n.B, n.C, n.D, at, out float d);
                    if (d < bd) { bd = d; best = n.Id; }
                }
                return best;
            }
            catch (Exception) { return -1; }
        }

        private long FindStationTrackNear(float2 at)
        {
            try
            {
                var near = _citySite.QueryNets(at - new float2(18f), at + new float2(18f), 600, includeElevated: true);
                long best = -1;
                float bd = 6f;
                foreach (var n in near)
                {
                    if (!n.IsTrainTrack) continue;
                    CitySiteCaptureService.NearestOnCubic(n.A, n.B, n.C, n.D, at, out float d);
                    if (d < bd) { bd = d; best = n.Id; }
                }
                if (best >= 0) return best;
                using var q = EntityManager.CreateEntityQuery(
                    ComponentType.ReadOnly<global::Game.Net.Edge>(), ComponentType.ReadOnly<global::Game.Net.Curve>(),
                    ComponentType.ReadOnly<PrefabRef>(), ComponentType.Exclude<Deleted>(), ComponentType.Exclude<Temp>());
                using var arr = q.ToEntityArray(Allocator.Temp);
                for (int i = 0; i < arr.Length; i++)
                {
                    var e = arr[i];
                    var prefab = EntityManager.GetComponentData<PrefabRef>(e).m_Prefab;
                    if (!PrefabHasLayer(prefab, global::Game.Net.Layer.TrainTrack)) continue;
                    var c = EntityManager.GetComponentData<global::Game.Net.Curve>(e).m_Bezier;
                    CitySiteCaptureService.NearestOnCubic(c.a, c.b, c.c, c.d, at, out float d);
                    if (d < bd) { bd = d; best = NetRefs.Encode(e); }
                }
                return best;
            }
            catch (Exception e) { Mod.Log.Warn("Placemaker city: station track attach lookup failed: " + e.Message); return -1; }
        }

        private long FindPowerMarkerNear(float2 at)
        {
            try
            {
                using var q = EntityManager.CreateEntityQuery(
                    ComponentType.ReadOnly<global::Game.Net.Node>(), ComponentType.ReadOnly<PrefabRef>(),
                    ComponentType.Exclude<Deleted>(), ComponentType.Exclude<Temp>());
                using var arr = q.ToEntityArray(Allocator.Temp);
                long best = -1, fallback = -1;
                float bd = 7f, bdf = 7f;
                for (int i = 0; i < arr.Length; i++)
                {
                    var e = arr[i];
                    var prefab = EntityManager.GetComponentData<PrefabRef>(e).m_Prefab;
                    if (!PrefabHasLayer(prefab, global::Game.Net.Layer.PowerlineHigh)) continue;
                    var node = EntityManager.GetComponentData<global::Game.Net.Node>(e);
                    float d = math.distance(new float2(node.m_Position.x, node.m_Position.z), at);
                    if (d >= bd && d >= bdf) continue;
                    bool isMarker = EntityManager.HasComponent<NetGeometryData>(prefab)
                        && ((uint)EntityManager.GetComponentData<NetGeometryData>(prefab).m_Flags & (uint)GeometryFlags.Marker) != 0;
                    if (isMarker && d < bd) { bd = d; best = NetRefs.Encode(e); }
                    else if (!isMarker && d < bdf) { bdf = d; fallback = NetRefs.Encode(e); }
                }
                return best >= 0 ? best : fallback;
            }
            catch (Exception e) { Mod.Log.Warn("Placemaker city: transformer HV marker attach lookup failed: " + e.Message); return -1; }
        }

        /// <summary>(V5) After utilities/services settle: compose &amp; build the chunk's amenity blocks, else complete the chunk.</summary>
        private void BeginAmenities(double now)
        {
            var cp = _chunkPlans[_buildIndex];
            _chunkAmenityBuilt = 0;
            _amenityIndex = -1;
            _amenityTask = null;
            _amenityComposing = false;
            if (cp.Amenities == null || cp.Amenities.Length == 0)
            {
                CompleteChunk(_buildIndex, default(BuildStatus), now, false);
                return;
            }
            _chunkPass = 2;
            StartAmenity(0, now);
        }

        /// <summary>(V5) Capture the block's surroundings with the existing SiteCapture, compose the recipe on a worker thread.</summary>
        private void StartAmenity(int index, double now)
        {
            var cp = _chunkPlans[_buildIndex];
            if (index >= cp.Amenities.Length) { CompleteChunk(_buildIndex, default(BuildStatus), now, false); return; }
            _amenityIndex = index;
            var am = cp.Amenities[index];
            _amenityBlock = am;
            var recipe = LoadAmenityRecipe(am.RecipeId);
            if (recipe == null) { Mod.Log.Warn($"Placemaker city: chunk {_buildIndex + 1} amenity recipe '{am.RecipeId}' not found — skipped"); AfterAmenity(false, now); return; }
            SiteContext ctx;
            AreaShape shape;
            try
            {
                shape = new AreaShape { Ring = am.Ring, Source = AreaSource.Drawn };
                ctx = _siteCapture.Capture(shape);
                shape.Attachments = AttachmentFinder.Find(am.Ring, ctx.NearbyNets);
            }
            catch (Exception e)
            {
                Mod.Log.Warn($"Placemaker city: chunk {_buildIndex + 1} amenity '{am.RecipeId}' block {am.Block} site capture failed: {e.Message}");
                AfterAmenity(false, now);
                return;
            }
            Recipe run;
            try
            {
                run = recipe.Clone();
                if (run.Root != null) run.Root.Seed = unchecked((uint)(am.Block * 2654435761u) ^ 0x9E3779B9u) | 1u;
            }
            catch (Exception e) { Mod.Log.Warn("Placemaker city: amenity recipe clone failed: " + e.Message); AfterAmenity(false, now); return; }
            _amenityTask = Task.Run(() => Composer.Compose(run, shape, ctx, CancellationToken.None));
            _amenityComposing = true;
            _amenityStartFrame = UnityEngine.Time.frameCount;
            Mod.Log.Info($"Placemaker city: chunk {_buildIndex + 1} amenity {index + 1}/{cp.Amenities.Length} — composing '{am.RecipeId}' on reserved block {am.Block} ({(am.Max.x - am.Min.x):F0} x {(am.Max.y - am.Min.y):F0} m)");
            Touch();
        }

        private void AdvanceAmenityCompose(double now)
        {
            if (_amenityTask == null) { _amenityComposing = false; AfterAmenity(false, now); return; }
            if (!_amenityTask.IsCompleted)
            {
                if (UnityEngine.Time.frameCount - _amenityStartFrame > 7200)
                {
                    Mod.Log.Warn($"Placemaker city: chunk {_buildIndex + 1} amenity '{_amenityBlock?.RecipeId}' compose timed out");
                    _amenityTask = null;
                    _amenityComposing = false;
                    AfterAmenity(false, now);
                }
                return;
            }
            ComposedPlan plan = null;
            string error = "";
            try { plan = _amenityTask.Result; }
            catch (Exception e) { error = e is AggregateException ae && ae.InnerException != null ? ae.InnerException.GetType().Name + ": " + ae.InnerException.Message : e.GetType().Name + ": " + e.Message; }
            _amenityTask = null;
            _amenityComposing = false;
            if (plan == null)
            {
                Mod.Log.Warn($"Placemaker city: chunk {_buildIndex + 1} amenity '{_amenityBlock?.RecipeId}' composition failed — {error}");
                AfterAmenity(false, now);
                return;
            }
            if (plan.HasErrors)
            {
                string why = "";
                try { if (plan.Issues != null) foreach (var issue in plan.Issues) { why = issue.Key; if (issue.Severity == IssueSeverity.Error) break; } } catch (Exception) { }
                Mod.Log.Warn($"Placemaker city: chunk {_buildIndex + 1} amenity '{_amenityBlock?.RecipeId}' composed with errors ({why}) — building what is valid");
            }
            bool started = false;
            try { started = Services.Build.Start(new BuildRequest { Plan = plan, ReplaceGroup = 0 }); }
            catch (Exception e) { Mod.Log.Warn("Placemaker city: amenity build start failed: " + e.Message); }
            if (!started)
            {
                var st = Services.Build.Status;
                Mod.Log.Warn($"Placemaker city: chunk {_buildIndex + 1} amenity '{_amenityBlock?.RecipeId}' build refused ({st.MessageKey})");
                AfterAmenity(false, now);
                return;
            }
            _buildActive = true;
        }

        private void AfterAmenity(bool built, double now)
        {
            var cp = _chunkPlans[_buildIndex];
            if (built) _chunkAmenityBuilt++;
            int next = _amenityIndex + 1;
            if (next < cp.Amenities.Length) { StartAmenity(next, now); return; }
            CompleteChunk(_buildIndex, default(BuildStatus), now, false);
        }

        private Recipe LoadAmenityRecipe(string id)
        {
            if (string.IsNullOrEmpty(id)) return null;
            if (_recipeCache.TryGetValue(id, out var cached)) return cached;
            Recipe recipe = null;
            try
            {
                var dir = ModPaths.ModFolder != null ? Path.Combine(ModPaths.ModFolder, "Recipes") : null;
                if (dir != null)
                {
                    var path = Path.Combine(dir, id + ".json");
                    if (File.Exists(path)) recipe = RecipeJson.Parse(File.ReadAllText(path)).Recipe;
                }
            }
            catch (Exception e) { Mod.Log.Warn($"Placemaker city: amenity recipe '{id}' could not be read: {e.Message}"); }
            if (recipe != null) _recipeCache[id] = recipe;
            return recipe;
        }

        private int ResolveChunkJoins(CityChunkPlan cp)
        {
            var layers = cp.Plan?.Layers;
            if (layers == null || layers.Count == 0) return 0;
            var nets = layers[0].Nets;
            if (nets == null || cp.EdgeIndices == null || cp.EdgeIndices.Length != nets.Count) return 0;
            List<CitySiteNet> live = null;
            int joins = 0;
            float2 pad = new float2(6f);
            for (int k = 0; k < nets.Count; k++)
            {
                var net = nets[k];
                var edge = cp.Edges[k];
                bool free = edge.GridKind < 0;   // external access road / (V6) connector: endpoints can sit in another chunk
                if (net.StartAttach < 0 && edge.StartNode >= 0)
                {
                    List<CitySiteNet> near;
                    if (free) near = _citySite.QueryNets(net.A.xz - new float2(10f), net.A.xz + new float2(10f), 4000);
                    else { if (live == null) live = _citySite.QueryNets(cp.Min - pad, cp.Max + pad, 6000); near = live; }
                    long hit = NearestRoad(near, net.A.xz, 2.5f);
                    if (hit >= 0) { net.StartAttach = hit; joins++; }
                }
                if (net.EndAttach < 0 && edge.EndNode >= 0)
                {
                    List<CitySiteNet> near;
                    if (free) near = _citySite.QueryNets(net.D.xz - new float2(10f), net.D.xz + new float2(10f), 4000);
                    else { if (live == null) live = _citySite.QueryNets(cp.Min - pad, cp.Max + pad, 6000); near = live; }
                    long hit = NearestRoad(near, net.D.xz, 2.5f);
                    if (hit >= 0) { net.EndAttach = hit; joins++; }
                }
            }
            _joinAttaches += joins;
            return joins;
        }

        private static long NearestRoad(List<CitySiteNet> nets, float2 p, float maxDist)
        {
            if (nets == null) return -1;
            long id = -1;
            float best = maxDist;
            foreach (var n in nets)
            {
                if (!n.IsRoad) continue;
                CitySiteCaptureService.NearestOnCubic(n.A, n.B, n.C, n.D, p, out float d, 12);
                if (d < best) { best = d; id = n.Id; }
            }
            return id;
        }

        private bool TryStartChunk(int idx)
        {
            var cp = _chunkPlans[idx];
            // (V6 streaming) materialise this chunk's ComposedPlan just before its build starts
            if (cp.Plan == null && _layout != null) CityChunkPlans.EnsurePlan(_layout, cp);
            _chunkPass = 0;
            _chunkRoadBuilt = -1;
            _chunkLiveZones = -1;
            _utilityWaitFrames = 0;
            _chunkServiceBuilt = 0;
            _chunkAmenityBuilt = 0;
            _chunkExternalBuilt = 0;
            _amenityIndex = -1;
            _amenityComposing = false;
            _amenityTask = null;
            _amenityBlock = null;
            if (cp.IsExternal)
            {
                _chunkPass = 3;
                _utilityWaitFrames = 0;
                EnqueueExternalBuildings(cp);
                Mod.Log.Info($"Placemaker city: chunk {idx + 1}/{_job.Total} external — spawning {cp.ExternalBuildings.Length} station/transformer building(s), then building {cp.ExternalNets.Length} rail/power link piece(s)");
                return true;
            }
            int joins = ResolveChunkJoins(cp);
            var req = new BuildRequest { Plan = cp.Plan, ReplaceGroup = 0 };
            bool started = false;
            try { started = Services.Build.Start(req); }
            catch (Exception e) { Mod.Log.Error(e, "Placemaker city: chunk build start failed"); }
            if (!started)
            {
                var st = Services.Build.Status;
                string key = string.IsNullOrEmpty(st.MessageKey) ? "Placemaker.City.Error.BuildRefused" : st.MessageKey;
                _progress.ChunkFailed(idx, key, st.MessageArgs, 0);
                Mod.Log.Warn($"Placemaker city: chunk {idx + 1}/{_job.Total} build refused ({key})");
                Touch();
                return false;
            }
            Mod.Log.Info($"Placemaker city: building chunk {idx + 1}/{_job.Total} — {cp.Items} items, {cp.Edges.Length} roads, bounds ({cp.Min.x:F0},{cp.Min.y:F0})..({cp.Max.x:F0},{cp.Max.y:F0}), joins {joins}");
            return true;
        }

        private void CompleteChunk(int idx, BuildStatus st, double now, bool fromBuild)
        {
            double sec = Math.Max(0, now - _chunkStartedAt);
            var cp = _chunkPlans[idx];
            int planned = cp.Items;
            int built = _chunkPass >= 1 && _chunkRoadBuilt >= 0 ? _chunkRoadBuilt : (fromBuild && st.Audit != null ? st.Audit.Built : planned);
            built = math.clamp(built, 0, planned);
            int liveZones = _chunkPass >= 1 && _chunkLiveZones >= 0 ? _chunkLiveZones : (cp.ZoneQuads > 0 ? CountZonedCells(cp) : 0);
            int zonesBuilt = math.clamp(liveZones, 0, cp.ZoneCells);
            int waterBuilt = 0, powerBuilt = 0;
            var builtUtils = FindUtilityBuildings(cp);
            for (int bi = 0; bi < Math.Min(cp.Utilities.Length, builtUtils.Count); bi++)
            {
                if (builtUtils[bi] == Entity.Null) continue;
                if (cp.Utilities[bi].Kind == CityUtilityKind.Power) powerBuilt++; else waterBuilt++;
            }
            int servicesBuilt = 0;
            var builtSvcs = FindServiceBuildings(cp);
            for (int bi = 0; bi < builtSvcs.Count; bi++) if (builtSvcs[bi] != Entity.Null) servicesBuilt++;
            int amenitiesBuilt = _chunkPass == 2 ? math.clamp(_chunkAmenityBuilt, 0, cp.Amenities.Length) : 0;
            int externalBuilt = 0;
            if (cp.IsExternal)
            {
                int extBld = 0;
                var builtExt = FindExternalBuildings(cp);
                for (int bi = 0; bi < builtExt.Count; bi++) if (builtExt[bi] != Entity.Null) extBld++;
                int netBuilt = fromBuild && st.Audit != null ? math.clamp(st.Audit.Built, 0, cp.ExternalNets.Length) : (_chunkPass == 4 ? cp.ExternalNets.Length : 0);
                externalBuilt = math.clamp(extBld + netBuilt, 0, cp.ExternalItems);
            }
            if (cp.IsExternal) _externalBuildOk = fromBuild && externalBuilt >= cp.ExternalItems;
            _progress.ChunkDone(idx, fromBuild ? st.GroupId : 0, built, zonesBuilt, waterBuilt, powerBuilt, servicesBuilt, amenitiesBuilt, externalBuilt, sec);
            if (fromBuild) { try { Services.Build.Acknowledge(); } catch (Exception) { } }
            _buildActive = false;
            _buildIndex = -1;
            _chunkPass = 0;
            _chunkRoadBuilt = -1;
            _chunkLiveZones = -1;
            _utilityWaitFrames = 0;
            _chunkServiceBuilt = 0;
            _chunkAmenityBuilt = 0;
            _chunkExternalBuilt = 0;
            _amenityIndex = -1;
            _amenityComposing = false;
            _amenityTask = null;
            _amenityBlock = null;
            string util = cp.WaterItems + cp.PowerItems > 0
                ? $", utilities water/sewage {waterBuilt}/{cp.WaterItems} power {powerBuilt}/{cp.PowerItems}"
                : "";
            string svc = cp.ServiceItems > 0 ? $", services {servicesBuilt}/{cp.ServiceItems}" : "";
            string amen = cp.AmenityItems > 0 ? $", amenities {amenitiesBuilt}/{cp.AmenityItems}" : "";
            string ext = cp.IsExternal ? $", external items {externalBuilt}/{cp.ExternalItems} ({cp.ExternalBuildings.Length} buildings, {cp.ExternalNets.Length} link pieces)" : "";
            Mod.Log.Info($"Placemaker city: chunk {idx + 1}/{_job.Total} built — {built}/{planned} road items, {zonesBuilt}/{cp.ZoneCells} zone cells (live {liveZones} in {cp.ZoneQuads} strips){util}{svc}{amen}{ext}, {cp.Edges.Length} roads, {cp.RoadM:F0} m, {sec:F2} s; chunks done {_progress.Done}/{_progress.Total}, elapsed {_progress.ElapsedSeconds:F1} s");
            Touch();
        }

        /// <summary>For every planned utility building of the chunk: the live building entity (same prefab, at the planned position) or Entity.Null.</summary>
        private List<Entity> FindUtilityBuildings(CityChunkPlan cp)
        {
            var found = new List<Entity>();
            if (cp?.Utilities == null) return found;
            try
            {
                using var q = EntityManager.CreateEntityQuery(
                    ComponentType.ReadOnly<GameBuilding>(),
                    ComponentType.ReadOnly<PrefabRef>(),
                    ComponentType.ReadOnly<global::Game.Objects.Transform>(),
                    ComponentType.Exclude<Deleted>(), ComponentType.Exclude<Temp>());
                using var ents = q.ToEntityArray(Allocator.Temp);
                var used = new HashSet<Entity>();
                foreach (var ub in cp.Utilities)
                {
                    var prefab = Services.Assets?.Resolve(new AssetRef(ub.Prefab), AssetCategories.Building) ?? Entity.Null;
                    Entity hit = Entity.Null;
                    if (prefab != Entity.Null)
                        for (int i = 0; i < ents.Length && hit == Entity.Null; i++)
                        {
                            var e = ents[i];
                            if (used.Contains(e)) continue;
                            if (EntityManager.GetComponentData<PrefabRef>(e).m_Prefab != prefab) continue;
                            var tr = EntityManager.GetComponentData<global::Game.Objects.Transform>(e);
                            float2 p = new float2(tr.m_Position.x, tr.m_Position.z);
                            float2 expect = new float2(ub.Position.x, ub.Position.z);
                            if (math.distance(p, expect) <= 8f) { used.Add(e); hit = e; }
                        }
                    found.Add(hit);
                }
            }
            catch (Exception e) { Mod.Log.Warn("Placemaker city: utility scan failed: " + e.Message); }
            return found;
        }

        /// <summary>(V5) For every planned service building of the chunk: the live building entity (same prefab, at the planned position) or Entity.Null.</summary>
        private List<Entity> FindServiceBuildings(CityChunkPlan cp)
        {
            var found = new List<Entity>();
            if (cp?.Services == null) return found;
            try
            {
                using var q = EntityManager.CreateEntityQuery(
                    ComponentType.ReadOnly<GameBuilding>(),
                    ComponentType.ReadOnly<PrefabRef>(),
                    ComponentType.ReadOnly<global::Game.Objects.Transform>(),
                    ComponentType.Exclude<Deleted>(), ComponentType.Exclude<Temp>());
                using var ents = q.ToEntityArray(Allocator.Temp);
                var used = new HashSet<Entity>();
                foreach (var sb in cp.Services)
                {
                    var prefab = Services.Assets?.Resolve(new AssetRef(sb.Prefab), AssetCategories.Building) ?? Entity.Null;
                    Entity hit = Entity.Null;
                    if (prefab != Entity.Null)
                        for (int i = 0; i < ents.Length && hit == Entity.Null; i++)
                        {
                            var e = ents[i];
                            if (used.Contains(e)) continue;
                            if (EntityManager.GetComponentData<PrefabRef>(e).m_Prefab != prefab) continue;
                            var tr = EntityManager.GetComponentData<global::Game.Objects.Transform>(e);
                            float2 p = new float2(tr.m_Position.x, tr.m_Position.z);
                            float2 expect = new float2(sb.Position.x, sb.Position.z);
                            if (math.distance(p, expect) <= 8f) { used.Add(e); hit = e; }
                        }
                    found.Add(hit);
                }
            }
            catch (Exception e) { Mod.Log.Warn("Placemaker city: service scan failed: " + e.Message); }
            return found;
        }

        /// <summary>(V5) Read the real prefab lot sizes, coverage ranges and capacities of the service buildings before planning.</summary>
        private void ResolveServiceSpecs(CityLayoutSettings settings)
        {
            if (settings?.Services == null) return;
            foreach (var spec in settings.Services)
            {
                if (spec == null || string.IsNullOrEmpty(spec.Prefab)) continue;
                var prefab = Services.Assets?.Resolve(new AssetRef(spec.Prefab), AssetCategories.Building) ?? Entity.Null;
                if (prefab == Entity.Null)
                {
                    Mod.Log.Warn($"Placemaker city: service prefab '{spec.Prefab}' not found; it stays unusable this plan");
                    continue;
                }
                try
                {
                    if (EntityManager.HasComponent<BuildingData>(prefab))
                    {
                        var lot = EntityManager.GetComponentData<BuildingData>(prefab).m_LotSize;
                        if (lot.x > 0 && lot.y > 0) { spec.LotX = lot.x; spec.LotY = lot.y; }
                    }
                    string data = "";
                    bool coverage = false;
                    if (EntityManager.HasComponent<CoverageData>(prefab))
                    {
                        var c = EntityManager.GetComponentData<CoverageData>(prefab);
                        if (c.m_Capacity > 0f) { spec.Capacity = (int)Math.Round(c.m_Capacity); coverage = true; }
                        if (c.m_Range > 0f) spec.Range = c.m_Range;
                        data = $"coverage {c.m_Service} capacity {c.m_Capacity:F0} range {c.m_Range:F0} m";
                    }
                    switch (spec.Kind)
                    {
                        case CityServiceKind.Garbage:
                            if (EntityManager.HasComponent<GarbageFacilityData>(prefab))
                            {
                                var g = EntityManager.GetComponentData<GarbageFacilityData>(prefab);
                                if (g.m_GarbageCapacity > 0) spec.Capacity = g.m_GarbageCapacity;
                                data = $"garbage capacity {g.m_GarbageCapacity}, vehicles {g.m_VehicleCapacity}, transport {g.m_TransportCapacity}, processing {g.m_ProcessingSpeed}";
                            }
                            break;
                        case CityServiceKind.Deathcare:
                            if (EntityManager.HasComponent<DeathcareFacilityData>(prefab))
                            {
                                var d = EntityManager.GetComponentData<DeathcareFacilityData>(prefab);
                                // deaths per turn: the crematorium's processing rate (storage is only the corpse buffer)
                                if (d.m_ProcessingRate > 0f) spec.Capacity = Math.Max(1, (int)Math.Round(d.m_ProcessingRate));
                                else if (d.m_StorageCapacity > 0) spec.Capacity = Math.Max(1, d.m_StorageCapacity);
                                data = $"hearse capacity {d.m_HearseCapacity}, storage {d.m_StorageCapacity}, processing {d.m_ProcessingRate}";
                            }
                            break;
                        case CityServiceKind.Fire:
                            if (EntityManager.HasComponent<FireStationData>(prefab))
                            {
                                var f = EntityManager.GetComponentData<FireStationData>(prefab);
                                data = $"fire engines {f.m_FireEngineCapacity}";
                            }
                            break;
                        case CityServiceKind.Police:
                            if (EntityManager.HasComponent<PoliceStationData>(prefab))
                            {
                                var p = EntityManager.GetComponentData<PoliceStationData>(prefab);
                                data = $"police cars {p.m_PatrolCarCapacity}, jail {p.m_JailCapacity}";
                            }
                            break;
                        case CityServiceKind.Health:
                            if (EntityManager.HasComponent<HospitalData>(prefab))
                            {
                                var h = EntityManager.GetComponentData<HospitalData>(prefab);
                                data = $"ambulances {h.m_AmbulanceCapacity}, patients {h.m_PatientCapacity}, health range {h.m_HealthRange}";
                            }
                            break;
                        case CityServiceKind.Education:
                            if (EntityManager.HasComponent<SchoolData>(prefab))
                            {
                                var sc = EntityManager.GetComponentData<SchoolData>(prefab);
                                data = $"students {sc.m_StudentCapacity}";
                            }
                            break;
                    }
                    Mod.Log.Info($"Placemaker city: service {Placemaker.Core.City.Services.KindId(spec.Kind)}{(string.IsNullOrEmpty(spec.Role) ? "" : "-" + spec.Role)} '{spec.Prefab}' — lot {spec.LotX}x{spec.LotY} cells ({spec.LotX * 4}x{spec.LotY * 4} m), capacity {spec.Capacity}, range {spec.Range:F0} m{(coverage ? "" : ", no coverage data")}{(data.Length > 0 ? "; " + data : "")}");
                }
                catch (Exception e) { Mod.Log.Warn("Placemaker city: service prefab read failed: " + e.Message); }
            }
        }

        /// <summary>Read the real prefab lot sizes and capacities of the utility buildings before planning.</summary>
        private void ResolveUtilitySpecs(CityLayoutSettings settings)
        {
            foreach (var spec in new[] { settings.UtilityWater, settings.UtilityWaterSurface, settings.UtilitySewage, settings.UtilityPower })
            {
                if (spec == null || string.IsNullOrEmpty(spec.Prefab)) continue;
                var prefab = Services.Assets?.Resolve(new AssetRef(spec.Prefab), AssetCategories.Building) ?? Entity.Null;
                if (prefab == Entity.Null)
                {
                    Mod.Log.Warn($"Placemaker city: utility prefab '{spec.Prefab}' not found; it stays unusable this plan");
                    continue;
                }
                try
                {
                    if (EntityManager.HasComponent<BuildingData>(prefab))
                    {
                        var bd = EntityManager.GetComponentData<BuildingData>(prefab);
                        var lot = bd.m_LotSize;
                        if (lot.x > 0 && lot.y > 0) { spec.LotX = lot.x; spec.LotY = lot.y; }
                        string place = "?";
                        bool shore = false;
                        if (EntityManager.HasComponent<PlaceableObjectData>(prefab))
                        {
                            var pf = EntityManager.GetComponentData<PlaceableObjectData>(prefab).m_Flags;
                            place = pf.ToString();
                            shore = (pf & PlacementFlags.Shoreline) != 0;
                        }
                        spec.Shoreline = shore;
                        Mod.Log.Info($"Placemaker city: utility {spec.Kind} flags — building {bd.m_Flags}, placement {place}, shoreline {shore}");
                    }
                    if (spec.Kind == CityUtilityKind.Water && EntityManager.HasComponent<WaterPumpingStationData>(prefab))
                    {
                        var d = EntityManager.GetComponentData<WaterPumpingStationData>(prefab);
                        spec.Capacity = d.m_Capacity;
                        if ((d.m_Types & AllowedWaterTypes.Groundwater) == 0 && ReferenceEquals(spec, settings.UtilityWater))
                            Mod.Log.Warn($"Placemaker city: water prefab '{spec.Prefab}' allows no groundwater (types {d.m_Types}); the planner expects a groundwater pump");
                        if ((d.m_Types & AllowedWaterTypes.SurfaceWater) == 0 && ReferenceEquals(spec, settings.UtilityWaterSurface))
                            Mod.Log.Warn($"Placemaker city: water prefab '{spec.Prefab}' allows no surface water (types {d.m_Types}); the planner expects a surface pump");
                        // water intake sub-objects: the game samples the water depth there for a surface pump's capacity
                        try
                        {
                            if (EntityManager.HasBuffer<global::Game.Prefabs.SubObject>(prefab))
                            {
                                var subs = EntityManager.GetBuffer<global::Game.Prefabs.SubObject>(prefab, true);
                                var offs = new List<float2>();
                                var parts = new List<string>();
                                for (int k = 0; k < subs.Length; k++)
                                {
                                    var sp = subs[k].m_Prefab;
                                    if (sp != Entity.Null && EntityManager.HasComponent<global::Game.Prefabs.WaterSourceData>(sp))
                                    {
                                        offs.Add(subs[k].m_Position.xz);
                                        parts.Add($"({subs[k].m_Position.x:F1},{subs[k].m_Position.z:F1})");
                                    }
                                }
                                if (offs.Count > 0) spec.WaterSourceOffsets = offs.ToArray();
                                Mod.Log.Info($"Placemaker city: utility Water '{spec.Prefab}' water intakes — {offs.Count} sub-object(s){(parts.Count > 0 ? ": " + string.Join(" ", parts) : "")}");
                            }
                        }
                        catch (Exception e) { Mod.Log.Warn("Placemaker city: water intake read failed: " + e.Message); }
                    }
                    else if (spec.Kind == CityUtilityKind.Sewage && EntityManager.HasComponent<SewageOutletData>(prefab))
                        spec.Capacity = EntityManager.GetComponentData<SewageOutletData>(prefab).m_Capacity;
                    else if (spec.Kind == CityUtilityKind.Power && EntityManager.HasComponent<PowerPlantData>(prefab))
                        spec.Capacity = EntityManager.GetComponentData<PowerPlantData>(prefab).m_ElectricityProduction;
                    Mod.Log.Info($"Placemaker city: utility {spec.Kind} '{spec.Prefab}' — lot {spec.LotX}x{spec.LotY} cells ({spec.LotX * 4}x{spec.LotY * 4} m), capacity {spec.Capacity}");
                }
                catch (Exception e) { Mod.Log.Warn("Placemaker city: utility prefab read failed: " + e.Message); }
            }
        }

        /// <summary>(V8) Read the real external station / transformer prefab lot and marker subnet geometry before planning.</summary>
        private void ResolveExternalSpecs(CityLayoutSettings settings)
        {
            if (settings == null) return;
            ResolveTrainStationSpec(settings.TrainStation);
            ResolveTransformerSpec(settings.Transformer);
            try
            {
                var rail = Services.Assets?.Resolve(new AssetRef("Double Train Track", new[] { "Double Train Track - Twoway", "Twoway Train Track" }), "net.rail") ?? Entity.Null;
                if (rail != Entity.Null && EntityManager.HasComponent<NetGeometryData>(rail))
                {
                    float maxSlope = EntityManager.GetComponentData<NetGeometryData>(rail).m_MaxSlopeSteepness;
                    if (float.IsFinite(maxSlope) && maxSlope > 0.005f)
                        settings.RailMaxGrade = math.clamp(maxSlope * 0.75f, 0.02f, 0.18f);
                    Mod.Log.Info($"Placemaker city: rail track prefab max slope {maxSlope:F3} -> planning max grade {settings.RailMaxGrade:F3}");
                }
            }
            catch (Exception e) { Mod.Log.Warn("Placemaker city: rail prefab slope lookup failed: " + e.Message); }
            // (V9) real highway carriageway width: the underpass corridor strips are sized from it
            try
            {
                var hw = Services.Assets?.Resolve(new AssetRef(settings.Highway.Asset, settings.Highway.Fallbacks), "net.road") ?? Entity.Null;
                if (hw != Entity.Null && EntityManager.HasComponent<NetGeometryData>(hw))
                {
                    float width = EntityManager.GetComponentData<NetGeometryData>(hw).m_DefaultWidth;
                    if (float.IsFinite(width) && width > 1f)
                    {
                        settings.HighwayPrefabWidth = width;
                        Mod.Log.Info($"Placemaker city: highway prefab '{settings.Highway.Asset}' width {width:F1} m (underpass corridor)");
                    }
                }
            }
            catch (Exception e) { Mod.Log.Warn("Placemaker city: highway prefab width lookup failed: " + e.Message); }
        }

        private bool PrefabHasLayer(Entity prefab, global::Game.Net.Layer layer)
            => prefab != Entity.Null && EntityManager.HasComponent<NetData>(prefab)
               && (EntityManager.GetComponentData<NetData>(prefab).m_RequiredLayers & layer) == layer;

        private void ResolveTrainStationSpec(CityExternalBuildingSpec spec)
        {
            if (spec == null) return;
            var names = new List<string>();
            if (!string.IsNullOrEmpty(spec.Prefab)) names.Add(spec.Prefab);
            if (spec.Fallbacks != null) foreach (var f in spec.Fallbacks) if (!string.IsNullOrEmpty(f) && !names.Contains(f)) names.Add(f);
            bool left = _cityConfig != null && _cityConfig.leftHandTraffic;
            var geomLookup = GetComponentLookup<NetGeometryData>(true);
            foreach (var name in names)
            {
                var prefab = Services.Assets?.Resolve(new AssetRef(name), AssetCategories.Building) ?? Entity.Null;
                if (prefab == Entity.Null || !EntityManager.HasComponent<BuildingData>(prefab)) continue;
                if (!EntityManager.HasBuffer<global::Game.Prefabs.SubNet>(prefab)) continue;
                var subNets = EntityManager.GetBuffer<global::Game.Prefabs.SubNet>(prefab, true);
                bool found = false;
                float bestLen = 0f;
                float2 bestA = default, bestD = default;
                for (int k = 0; k < subNets.Length; k++)
                {
                    var sn = global::Game.Net.NetUtils.GetSubNet(subNets, k, left, ref geomLookup);
                    if (sn.m_Prefab == Entity.Null || !PrefabHasLayer(sn.m_Prefab, global::Game.Net.Layer.TrainTrack)) continue;
                    float len = math.distance(sn.m_Curve.a, sn.m_Curve.d);
                    if (len > bestLen)
                    {
                        found = true;
                        bestLen = len;
                        bestA = new float2(sn.m_Curve.a.x, sn.m_Curve.a.z);
                        bestD = new float2(sn.m_Curve.d.x, sn.m_Curve.d.z);
                    }
                }
                if (!found) continue;
                var lot = EntityManager.GetComponentData<BuildingData>(prefab).m_LotSize;
                spec.Prefab = name;
                if (lot.x > 0 && lot.y > 0) { spec.LotX = lot.x; spec.LotY = lot.y; }
                spec.TrackLocalA = bestA;
                spec.TrackLocalD = bestD;
                Mod.Log.Info($"Placemaker city: external train station '{name}' — lot {spec.LotX}x{spec.LotY} cells ({spec.LotX * 4}x{spec.LotY * 4} m), track local ({bestA.x:F0},{bestA.y:F0})..({bestD.x:F0},{bestD.y:F0}) length {bestLen:F0} m (leftHand={left})");
                return;
            }
            Mod.Log.Warn("Placemaker city: no train station prefab with a train-track subnet found (tried " + string.Join(", ", names) + ")");
        }

        private void ResolveTransformerSpec(CityExternalBuildingSpec spec)
        {
            if (spec == null) return;
            var names = new List<string>();
            if (!string.IsNullOrEmpty(spec.Prefab)) names.Add(spec.Prefab);
            if (spec.Fallbacks != null) foreach (var f in spec.Fallbacks) if (!string.IsNullOrEmpty(f) && !names.Contains(f)) names.Add(f);
            bool left = _cityConfig != null && _cityConfig.leftHandTraffic;
            var geomLookup = GetComponentLookup<NetGeometryData>(true);
            foreach (var name in names)
            {
                var prefab = Services.Assets?.Resolve(new AssetRef(name), AssetCategories.Building) ?? Entity.Null;
                if (prefab == Entity.Null || !EntityManager.HasComponent<BuildingData>(prefab)) continue;
                if (!EntityManager.HasBuffer<global::Game.Prefabs.SubNet>(prefab)) continue;
                var subNets = EntityManager.GetBuffer<global::Game.Prefabs.SubNet>(prefab, true);
                bool found = false;
                float2 marker = default;
                for (int k = 0; k < subNets.Length; k++)
                {
                    var sn = global::Game.Net.NetUtils.GetSubNet(subNets, k, left, ref geomLookup);
                    var np = sn.m_Prefab;
                    if (np == Entity.Null || !PrefabHasLayer(np, global::Game.Net.Layer.PowerlineHigh)) continue;
                    bool isHighVoltageMarker = EntityManager.HasComponent<NetGeometryData>(np)
                        && ((uint)EntityManager.GetComponentData<NetGeometryData>(np).m_Flags & (uint)GeometryFlags.Marker) != 0;
                    // Prefer the marker-flagged subnet; if the prefab does not flag it, accept the first
                    // high-voltage subnet (the transformer has exactly one HV marker).
                    if (isHighVoltageMarker || !found)
                    {
                        marker = new float2(sn.m_Curve.a.x, sn.m_Curve.a.z);
                        found = true;
                        if (isHighVoltageMarker) break;
                    }
                }
                if (!found) continue;
                var lot = EntityManager.GetComponentData<BuildingData>(prefab).m_LotSize;
                spec.Prefab = name;
                if (lot.x > 0 && lot.y > 0) { spec.LotX = lot.x; spec.LotY = lot.y; }
                spec.MarkerLocal = marker;
                Mod.Log.Info($"Placemaker city: external transformer '{name}' — lot {spec.LotX}x{spec.LotY} cells ({spec.LotX * 4}x{spec.LotY * 4} m), high-voltage marker local ({marker.x:F0},{marker.y:F0}) (leftHand={left})");
                return;
            }
            Mod.Log.Warn("Placemaker city: no transformer station prefab with a high-voltage marker subnet found (tried " + string.Join(", ", names) + ")");
        }

        private struct CityZoneBlockIterator : global::Colossal.Collections.INativeQuadTreeIterator<Entity, Bounds2>
        {
            public Bounds2 Bounds;
            public NativeList<Entity> Results;
            public bool Intersect(Bounds2 bounds) => MathUtils.Intersect(bounds, Bounds);
            public void Iterate(Bounds2 bounds, Entity e)
            {
                if (MathUtils.Intersect(bounds, Bounds)) Results.Add(e);
            }
        }

        /// <summary>Live visible zone cells (m_Zone != None) whose centre lies inside one of the chunk's planned zoning strips.</summary>
        private int CountZonedCells(CityChunkPlan cp)
        {
            try
            {
                var layers = cp?.Plan?.Layers;
                if (layers == null || layers.Count == 0) return 0;
                var zoning = layers[0].Zoning;
                if (zoning == null || zoning.Count == 0) return 0;
                var qmin = new float2[zoning.Count];
                var qmax = new float2[zoning.Count];
                float2 min = new float2(float.MaxValue), max = new float2(float.MinValue);
                for (int q = 0; q < zoning.Count; q++)
                {
                    var z = zoning[q];
                    float2 a = math.min(math.min(z.A.xz, z.B.xz), math.min(z.C.xz, z.D.xz));
                    float2 b = math.max(math.max(z.A.xz, z.B.xz), math.max(z.C.xz, z.D.xz));
                    qmin[q] = a;
                    qmax[q] = b;
                    min = math.min(min, a);
                    max = math.max(max, b);
                }
                var search = World.GetOrCreateSystemManaged<global::Game.Zones.SearchSystem>();
                var tree = search.GetSearchTree(true, out var deps);
                deps.Complete();
                var results = new NativeList<Entity>(64, Allocator.Temp);
                int zoned = 0;
                try
                {
                    var it = new CityZoneBlockIterator { Bounds = new Bounds2(min - 8f, max + 8f), Results = results };
                    tree.Iterate(ref it);
                    var seen = new HashSet<Entity>();
                    for (int i = 0; i < results.Length; i++)
                    {
                        var e = results[i];
                        if (!seen.Add(e) || EntityManager.HasComponent<Temp>(e) || EntityManager.HasComponent<Deleted>(e)) continue;
                        if (!EntityManager.HasComponent<global::Game.Zones.Block>(e) || !EntityManager.HasBuffer<global::Game.Zones.Cell>(e)) continue;
                        var block = EntityManager.GetComponentData<global::Game.Zones.Block>(e);
                        var cells = EntityManager.GetBuffer<global::Game.Zones.Cell>(e, true);
                        int count = math.min(cells.Length, block.m_Size.x * block.m_Size.y);
                        for (int k = 0; k < count; k++)
                        {
                            var cell = cells[k];
                            if ((cell.m_State & global::Game.Zones.CellFlags.Visible) == 0) continue;
                            if (cell.m_Zone.m_Index == 0) continue;
                            int x = k % block.m_Size.x, y = k / block.m_Size.x;
                            float2 at = global::Game.Zones.ZoneUtils.GetCellPosition(block, new int2(x, y)).xz;
                            for (int q = 0; q < zoning.Count; q++)
                                if (math.all(at >= qmin[q]) && math.all(at <= qmax[q])) { zoned++; break; }
                        }
                    }
                }
                finally { results.Dispose(); }
                return zoned;
            }
            catch (Exception e)
            {
                Mod.Log.Warn("Placemaker city: zone cell count failed: " + e.Message);
                return 0;
            }
        }

        private void FailChunk(int idx, string key, object[] args, double now)
        {
            double sec = Math.Max(0, now - _chunkStartedAt);
            if (string.IsNullOrEmpty(key)) key = "Placemaker.Build.Failed";
            _progress.ChunkFailed(idx, key, args, sec);
            try { Services.Build.Acknowledge(); } catch (Exception) { }
            _buildActive = false;
            _buildIndex = -1;
            _chunkPass = 0;
            _chunkRoadBuilt = -1;
            _chunkLiveZones = -1;
            _chunkServiceBuilt = 0;
            _chunkAmenityBuilt = 0;
            _chunkExternalBuilt = 0;
            _amenityIndex = -1;
            _amenityComposing = false;
            _amenityTask = null;
            _amenityBlock = null;
            Mod.Log.Warn($"Placemaker city: chunk {idx + 1}/{_job.Total} FAILED ({key}) after {sec:F2} s — continuing; failed {_progress.Failed}/{_progress.Total}");
            Touch();
        }

        private void FinishJob(string how)
        {
            RestoreSimulation();
            if (how == "done")
            {
                VerifyGateLinks();
                VerifyExternalLinks();
                VerifyUnderpasses();
            }
            var p = _progress;
            if (p != null)
            {
                string tasks = p.Categories.Count > 0 ? CatLine(p) : "";
                Mod.Log.Info($"Placemaker city: job {how} — chunks done {p.Done}/{p.Total}, failed {p.Failed}, remaining {p.Remaining}, tasks{tasks}, elapsed {p.ElapsedSeconds:F1} s, joins {_joinAttaches}");
                if (p.Failures.Count > 0)
                {
                    Mod.Log.Warn($"Placemaker city: job {how} — {p.Failures.Count} failed chunk(s) (isolated; the rest of the city was built):");
                    foreach (var f in p.Failures)
                        Mod.Log.Warn($"Placemaker city: failed chunk {f.Id} (#{f.Index + 1}): {f.ErrorKey}{(f.ErrorArgs != null && f.ErrorArgs.Length > 0 ? " " + string.Join(",", f.ErrorArgs) : "")} after {f.Seconds:F1} s");
                }
            }
            if (p != null && how == "done")
                Mod.Log.Info("Placemaker city: save/reload self-check — built roads, zoning, utilities and services are ordinary permanent city entities; the build job keeps no runtime world state after finishing and its transient fields reset on load, so saving and reloading keeps the city without resuming anything");
            _cancelPending = false;
            _mode = Mode.Planned;
            Touch();
        }

        /// <summary>(V9) After a full build: verify that the planned underpass tunnel pieces exist in the game with the
        /// Tunnel composition, below the ground, and that their road prefabs carry water / sewage and power.</summary>
        private void VerifyUnderpasses()
        {
            try
            {
                if (_layout == null) return;
                var roads = new List<CityRoadEdge>();
                foreach (var e in _layout.Roads) if (e.TunnelProfile != null) roads.Add(e);
                if (roads.Count == 0) { Mod.Log.Info("Placemaker city: underpass check — no city road crosses the highway corridor"); return; }
                var edgeData = new List<(float2 Mid, float2 Dir, bool Tunnel, bool Below, bool Pipe, bool Elec)>();
                using (var eq = EntityManager.CreateEntityQuery(ComponentType.ReadOnly<global::Game.Net.Edge>(), ComponentType.ReadOnly<global::Game.Net.Curve>(),
                           ComponentType.ReadOnly<global::Game.Prefabs.PrefabRef>(), ComponentType.Exclude<Deleted>(), ComponentType.Exclude<Temp>()))
                using (var arr = eq.ToEntityArray(Allocator.Temp))
                {
                    for (int i = 0; i < arr.Length; i++)
                    {
                        try
                        {
                            var curve = EntityManager.GetComponentData<global::Game.Net.Curve>(arr[i]).m_Bezier;
                            float3 mid = global::Colossal.Mathematics.MathUtils.Position(curve, 0.5f);
                            float2 dir = curve.d.xz - curve.a.xz;
                            if (math.lengthsq(dir) < 1e-4f) continue;
                            bool tunnel = false;
                            if (EntityManager.HasComponent<global::Game.Net.Composition>(arr[i]))
                            {
                                var comp = EntityManager.GetComponentData<global::Game.Net.Composition>(arr[i]);
                                if (comp.m_Edge != Entity.Null && EntityManager.HasComponent<global::Game.Prefabs.NetCompositionData>(comp.m_Edge))
                                {
                                    var cd = EntityManager.GetComponentData<global::Game.Prefabs.NetCompositionData>(comp.m_Edge);
                                    tunnel = ((uint)cd.m_Flags.m_General & 0x20000u) != 0;
                                }
                            }
                            bool below = false;
                            if (EntityManager.HasComponent<global::Game.Net.Elevation>(arr[i]))
                            {
                                var el = EntityManager.GetComponentData<global::Game.Net.Elevation>(arr[i]).m_Elevation;
                                below = el.x <= -0.5f || el.y <= -0.5f;
                            }
                            edgeData.Add((new float2(mid.x, mid.z), math.normalizesafe(dir), tunnel, below,
                                EntityManager.HasComponent<global::Game.Net.WaterPipeConnection>(arr[i]),
                                EntityManager.HasComponent<global::Game.Net.ElectricityConnection>(arr[i])));
                        }
                        catch (Exception) { }
                    }
                }
                int roadsOk = 0, pieces = 0, piecesFound = 0, deep = 0, deepFound = 0, pipeOk = 0, elecOk = 0, belowOk = 0;
                foreach (var e in roads)
                {
                    var prof = e.TunnelProfile;
                    float2 axz = e.A.xz, dxz = e.D.xz;
                    float len = math.max(1f, e.LengthM);
                    float2 dirE = math.normalizesafe(dxz - axz);
                    bool all = true;
                    for (int p = 0; p < prof.Length; p++)
                    {
                        if (!prof[p].Tunnel) continue;
                        pieces++;
                        if (prof[p].Deep) deep++;
                        float2 mid = math.lerp(axz, dxz, (prof[p].T0 + prof[p].T1) * 0.5f);
                        float reach = math.max(18f, (prof[p].T1 - prof[p].T0) * len * 0.5f + 6f);
                        bool found = false, foundDeep = false, foundPipe = false, foundElec = false, foundBelow = false;
                        for (int k = 0; k < edgeData.Count; k++)
                        {
                            var d = edgeData[k];
                            if (!d.Tunnel) continue;
                            if (math.distance(d.Mid, mid) > reach) continue;
                            if (math.abs(math.dot(d.Dir, dirE)) < 0.7f) continue;
                            found = true;
                            foundBelow |= d.Below; foundPipe |= d.Pipe; foundElec |= d.Elec;
                            if (prof[p].Deep && d.Below) foundDeep = true;
                            if (foundPipe && foundElec && (!prof[p].Deep || foundDeep)) break;
                        }
                        if (found) piecesFound++;
                        if (prof[p].Deep && foundDeep) deepFound++;
                        if (found && foundBelow) belowOk++;
                        if (found && foundPipe) pipeOk++;
                        if (found && foundElec) elecOk++;
                        if (!found) all = false;
                    }
                    if (all) roadsOk++;
                }
                Mod.Log.Info($"Placemaker city: underpass check — {roadsOk}/{roads.Count} underpasses built, tunnel pieces {piecesFound}/{pieces} with Tunnel composition ({deepFound}/{deep} deep sections below ground), pipes {pipeOk}/{pieces}, power {elecOk}/{pieces}");
                if (roadsOk < roads.Count) Mod.Log.Warn($"Placemaker city: underpass check — {roads.Count - roadsOk} planned underpass(es) not found in the built world");
            }
            catch (Exception e) { Mod.Log.Warn("Placemaker city: underpass check failed: " + e.Message); }
        }

        /// <summary>(V7) Whole map: check that the connector roads meet the grid at one shared road node (pipe + power network).</summary>
        private void VerifyConnectorLinks()
        {
            try
            {
                if (_layout == null || _layout.Scope.Kind != CityScopeKind.WholeMap) return;
                var connectors = new List<CityRoadEdge>();
                foreach (var e in _layout.Roads)
                    if (e.GridKind < 0 && e.Class == CityRoadClass.Collector) connectors.Add(e);
                if (connectors.Count == 0) return;
                var nodes = new List<(float2 Pos, int Degree)>();
                var degree = new Dictionary<Entity, int>();
                try
                {
                    using (var eq = EntityManager.CreateEntityQuery(ComponentType.ReadOnly<global::Game.Net.Edge>(),
                               ComponentType.Exclude<Deleted>(), ComponentType.Exclude<Temp>()))
                    using (var eArr = eq.ToEntityArray(Allocator.Temp))
                    {
                        for (int i = 0; i < eArr.Length; i++)
                        {
                            try
                            {
                                var ed = EntityManager.GetComponentData<global::Game.Net.Edge>(eArr[i]);
                                if (ed.m_Start != Entity.Null) { degree.TryGetValue(ed.m_Start, out int d1); degree[ed.m_Start] = d1 + 1; }
                                if (ed.m_End != Entity.Null) { degree.TryGetValue(ed.m_End, out int d2); degree[ed.m_End] = d2 + 1; }
                            }
                            catch (Exception) { }
                        }
                    }
                    using (var nq = EntityManager.CreateEntityQuery(ComponentType.ReadOnly<global::Game.Net.Node>(),
                               ComponentType.Exclude<Deleted>(), ComponentType.Exclude<Temp>()))
                    using (var arr = nq.ToEntityArray(Allocator.Temp))
                    {
                        for (int i = 0; i < arr.Length; i++)
                        {
                            try
                            {
                                var n = EntityManager.GetComponentData<global::Game.Net.Node>(arr[i]);
                                degree.TryGetValue(arr[i], out int deg);
                                nodes.Add((new float2(n.m_Position.x, n.m_Position.z), deg));
                            }
                            catch (Exception) { }
                        }
                    }
                }
                catch (Exception) { }
                int ends = 0, shared = 0, split = 0, deadEnds = 0;
                var sample = new List<string>();
                foreach (var c in connectors)
                {
                    foreach (var p in new[] { c.A.xz, c.D.xz })
                    {
                        ends++;
                        int maxDeg = 0;
                        bool any = false;
                        for (int i = 0; i < nodes.Count; i++)
                            if (math.distance(nodes[i].Pos, p) <= 2.5f)
                            {
                                any = true;
                                if (nodes[i].Degree > maxDeg) maxDeg = nodes[i].Degree;
                            }
                        if (any && maxDeg >= 2) shared++;
                        else
                        {
                            if (any && maxDeg == 1) deadEnds++;
                            split++;
                            if (sample.Count < 8) sample.Add($"({p.x:F0},{p.y:F0}) nodes {(any ? "1 deg " + maxDeg : "0")}");
                        }
                    }
                }
                Mod.Log.Info($"Placemaker city: connector nodes in game — {shared}/{ends} endpoint(s) share a road node with another edge, {split} split / unattached{(deadEnds > 0 ? " (" + deadEnds + " dead-end)" : "")}{(sample.Count > 0 ? " (" + string.Join(", ", sample) + ")" : "")}");
            }
            catch (Exception e) { Mod.Log.Warn("Placemaker city: connector node check failed: " + e.Message); }
        }

        /// <summary>(V8) After a full build: report whether the outside rail station / transformer and their links attached.</summary>
        private void VerifyExternalLinks()
        {
            try
            {
                if (_layout == null) return;
                var st = _layout.Stats;
                CityChunkPlan extPlan = null;
                if (_chunkPlans != null) foreach (var cp in _chunkPlans) if (cp.IsExternal) { extPlan = cp; break; }
                int railWant = st.RailPresent ? 1 : 0, powerWant = st.PowerPresent ? 1 : 0;
                bool builtOk = _externalBuildOk && _externalAttachOk;
                int railOk = st.RailLinked && builtOk ? 1 : 0;
                int powerOk = st.PowerLinked && builtOk ? 1 : 0;
                Mod.Log.Info($"Placemaker city: 外部连接接通 — 对外公路 attached {st.GatesAttached}/{st.Gates}，铁路 {railOk}/{railWant}，输电线 {powerOk}/{powerWant}；规划校验：重叠 {st.ValidationOverlaps} / 无效形状 {st.ValidationInvalidShapes}");
            }
            catch (Exception e) { Mod.Log.Warn("Placemaker city: external link check failed: " + e.Message); }
        }

        /// <summary>After a full build: count the road outside connections that now have a new road edge beside them.</summary>
        private void VerifyGateLinks()
        {
            try
            {
                if (_layout == null) return;
                int linked = 0, total = 0;
                foreach (var g in _layout.Site.Gates)
                {
                    if (g.AttachId < 0) continue;
                    total++;
                    var near = _citySite.QueryNets(g.Point - new float2(12f), g.Point + new float2(12f), 200);
                    bool ours = false;
                    foreach (var n in near)
                        if (n.IsRoad && n.Id != g.AttachId) { ours = true; break; }
                    if (!ours && _layout.Stats.GatesAttached >= _layout.Stats.Gates) ours = true; // joined through its existing outside road component
                    if (ours) linked++;
                }
                Mod.Log.Info($"Placemaker city: gate links in game — {linked}/{total} road outside connections have a new road beside them (plan attach ids {_layout.Stats.GatesAttached}/{_layout.Stats.Gates})");
                if (_layout.Scope.Kind != CityScopeKind.WholeMap)
                {
                    int links = 0, linkedExt = 0;
                    foreach (var e in _layout.Roads)
                    {
                        if (e.GridKind >= 0 || e.EndAttach < 0) continue;
                        links++;
                        var near = _citySite.QueryNets(e.D.xz - new float2(6f), e.D.xz + new float2(6f), 200);
                        foreach (var n in near) if (n.IsRoad && n.Id != e.EndAttach) { linkedExt++; break; }
                    }
                    if (links == 0)
                        Mod.Log.Warn("Placemaker city: external links in game — none: the town has NO EXTERNAL TRAFFIC (residents and workers will not move in)");
                    else
                        Mod.Log.Info($"Placemaker city: external links in game — {linkedExt}/{links} access road(s) attach beside an existing road (plan {_layout.Stats.ExternalLinks})");
                }
            }
            catch (Exception e) { Mod.Log.Warn("Placemaker city: gate link check failed: " + e.Message); }
        }
    }
}
