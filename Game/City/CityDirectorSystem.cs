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
using Colossal.Mathematics;
using Colossal.Serialization.Entities;
using Game;
using Game.City;
using Game.Common;
using Game.Rendering;
using Game.Simulation;
using Game.Tools;
using Placemaker.Core;
using Placemaker.Core.City;
using Placemaker.Core.Layers.Common;
using Placemaker.Core.Tool;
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
        private CityPlanWorker _planWorker;

        private Mode _mode;
        private bool _view;
        private CityScopeKind _selectedScope = CityScopeKind.SingleTile;
        private int _version;

        // planning
        private bool _planning;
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
        private double _chunkStartedAt;
        private bool _cancelPending;
        private float _savedSpeed;
        private bool _paused;
        private int _joinAttaches;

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
                var input = new CityUiInput
                {
                    View = _view,
                    ScopeKind = _selectedScope,
                    PlanningProgress = _planning ? _planWorker.Progress : 0.0,
                    PlanningSeconds = _planning ? now - _planStartedAt : 0.0,
                    PlanningPhase = _planning && _planWorker.Progress >= 0.8f ? "chunks" : "layout",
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
            _previewVersion++;
        }

        // ───────────────────────── planning ─────────────────────────

        public void StartPlanning()
        {
            if (Busy) return;
            if (_planning)
            {
                _planWorker.Cancel();
                _planRequestId++;
            }
            CityScope scope = _selectedScope == CityScopeKind.WholeMap ? CityScope.WholeMap() : CityScope.Of(_selectedScope, CameraCenter());
            CitySite site;
            double siteMs;
            int nets, obstacles, gates;
            try
            {
                site = _citySite.Capture(scope, out siteMs, out nets, out obstacles, out gates);
            }
            catch (Exception e)
            {
                Mod.Log.Error(e, "Placemaker city: site capture failed");
                FailPlanning("Placemaker.City.Error.SiteCaptureFailed", e.Message);
                return;
            }
            _planRequestId++;
            _pendingScope = scope;
            _planning = true;
            _mode = Mode.Planning;
            _view = true;
            _planStartedAt = Now();
            _siteMs = siteMs;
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
            _planWorker.Start(_planRequestId, scope, site, CityLayoutSettings.For(scope.Kind));
            Mod.Log.Info($"Placemaker city: planning scope {scope.KindId()} {scope.SizeMeters:F0} m at ({scope.Center.x:F0},{scope.Center.y:F0}) — site captured in {siteMs:F0} ms: grid {site.NX}x{site.NZ} cell {site.Cell:F0} m, {nets} existing nets, {obstacles} obstacles, {gates} road gates");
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
            _planning = false;
            _planRequestId++;
            if (_mode == Mode.Planning) _mode = Mode.Idle;
            Mod.Log.Info("Placemaker city: planning cancelled");
            Touch();
        }

        private void FailPlanning(string key, string detail)
        {
            _planning = false;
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
                Mod.Log.Info($"Placemaker city: plan ready — {layout.Scope.KindId()} {layout.Scope.SizeMeters:F0} m at ({layout.Scope.Center.x:F0},{layout.Scope.Center.y:F0}): {st.TotalKm:F1} km roads (highway {st.HighwayKm:F1} / arterial {st.ArterialKm:F1} / collector {st.CollectorKm:F1} / local {st.LocalKm:F1}), {st.Blocks} blocks (reserved {st.ReservedBlocks}), {_planChunks} chunks, {items} road items, zoning {st.ZoningCells} cells in {st.ZoningQuads} strips, {st.Junctions} junctions, gates attached {st.GatesAttached}/{st.Gates}, connected={st.Connected}, dropped components {st.ComponentsDropped} / edges {st.IsolatedEdgesDropped}, skipped cells water {st.SkippedWater} / steep {st.SkippedSteep} / obstacle {st.SkippedObstacle} / isolated {st.SkippedIsolated} / highway {st.SkippedHighway}, site {_siteMs:F0} ms, plan {r.Ms:F1} ms" + (missing > 0 ? $" — WARNING: {missing} prefab group(s) missing" : ""));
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
            _cancelPending = false;
            _joinAttaches = 0;
            ApplySandbox();
            PauseSimulation();
            Mod.Log.Info($"Placemaker city: job started — {job.Total} chunks, {job.TotalRoadItems} road items + {job.TotalZoneCells} zone cells = {job.TotalItems} tasks, sandbox on, speed {_savedSpeed:F0} -> 0");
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
            _unlockAll = World.GetOrCreateSystemManaged<global::Game.Prefabs.UnlockAllSystem>();
            _citySystem = World.GetOrCreateSystemManaged<CitySystem>();
            _mapTilePurchase = World.GetOrCreateSystemManaged<MapTilePurchaseSystem>();
            _sim = World.GetOrCreateSystemManaged<SimulationSystem>();
            _camera = World.GetExistingSystemManaged<CameraUpdateSystem>();
            _citySite = new CitySiteCaptureService(EntityManager, World);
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
                AdvancePlanning();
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
                        CompleteChunk(_buildIndex, st, now);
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
                    _progress.CancelCurrent();
                    FinishJob("cancelled");
                }
                return;
            }

            if (_buildActive && _buildIndex >= 0)
            {
                var st = Services.Build.Status;
                switch (st.Phase)
                {
                    case BuildPhase.Done:
                        CompleteChunk(_buildIndex, st, now);
                        break;
                    case BuildPhase.Failed:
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
                        FailChunk(_buildIndex, "Placemaker.City.Error.BuildInterrupted", null, now);
                        break;
                    default:
                        _progress.UpdateChunkFraction(st.Progress);
                        break;
                }
            }

            if (_buildActive || _progress.Finished) return;

            while (_nextBuildChunk < _job.Total)
            {
                int idx = _nextBuildChunk++;
                _progress.BeginChunk(idx);
                if (TryStartChunk(idx))
                {
                    _buildActive = true;
                    _buildIndex = idx;
                    _chunkStartedAt = Now();
                    Touch();
                    return;
                }
            }
            _progress.Finish();
            FinishJob(_progress.Stage == CityJobStage.Failed ? "failed" : "done");
        }

        private int ResolveChunkJoins(CityChunkPlan cp)
        {
            var layers = cp.Plan?.Layers;
            if (layers == null || layers.Count == 0) return 0;
            var nets = layers[0].Nets;
            if (nets == null || cp.EdgeIndices == null || cp.EdgeIndices.Length != nets.Count) return 0;
            List<CitySiteNet> live = null;
            int joins = 0;
            float2 pad = new float2(4f);
            for (int k = 0; k < nets.Count; k++)
            {
                var net = nets[k];
                var edge = cp.Edges[k];
                if (net.StartAttach < 0 && edge.StartNode >= 0)
                {
                    if (live == null) live = _citySite.QueryNets(cp.Min - pad, cp.Max + pad, 6000);
                    long hit = NearestRoad(live, net.A.xz, 2.5f);
                    if (hit >= 0) { net.StartAttach = hit; joins++; }
                }
                if (net.EndAttach < 0 && edge.EndNode >= 0)
                {
                    if (live == null) live = _citySite.QueryNets(cp.Min - pad, cp.Max + pad, 6000);
                    long hit = NearestRoad(live, net.D.xz, 2.5f);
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

        private void CompleteChunk(int idx, BuildStatus st, double now)
        {
            double sec = Math.Max(0, now - _chunkStartedAt);
            var cp = _chunkPlans[idx];
            int planned = cp.Items;
            int built = st.Audit != null ? st.Audit.Built : planned;
            built = math.clamp(built, 0, planned);
            int liveZones = cp.ZoneQuads > 0 ? CountZonedCells(cp) : 0;
            int zonesBuilt = math.clamp(liveZones, 0, cp.ZoneCells);
            _progress.ChunkDone(idx, st.GroupId, built, zonesBuilt, sec);
            try { Services.Build.Acknowledge(); } catch (Exception) { }
            _buildActive = false;
            _buildIndex = -1;
            Mod.Log.Info($"Placemaker city: chunk {idx + 1}/{_job.Total} built — {built}/{planned} road items, {zonesBuilt}/{cp.ZoneCells} zone cells (live {liveZones} in {cp.ZoneQuads} strips), {cp.Edges.Length} roads, {cp.RoadM:F0} m, {sec:F2} s; chunks done {_progress.Done}/{_progress.Total}, elapsed {_progress.ElapsedSeconds:F1} s");
            Touch();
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
            Mod.Log.Warn($"Placemaker city: chunk {idx + 1}/{_job.Total} FAILED ({key}) after {sec:F2} s — continuing; failed {_progress.Failed}/{_progress.Total}");
            Touch();
        }

        private void FinishJob(string how)
        {
            RestoreSimulation();
            if (how == "done") VerifyGateLinks();
            var p = _progress;
            if (p != null)
            {
                string tasks = p.Categories.Count > 0 ? CatLine(p) : "";
                Mod.Log.Info($"Placemaker city: job {how} — chunks done {p.Done}/{p.Total}, failed {p.Failed}, remaining {p.Remaining}, tasks{tasks}, elapsed {p.ElapsedSeconds:F1} s, joins {_joinAttaches}");
            }
            _cancelPending = false;
            _mode = Mode.Planned;
            Touch();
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
                    if (ours) linked++;
                }
                Mod.Log.Info($"Placemaker city: gate links in game — {linked}/{total} road outside connections have a new road beside them (plan attach ids {_layout.Stats.GatesAttached}/{_layout.Stats.Gates})");
            }
            catch (Exception e) { Mod.Log.Warn("Placemaker city: gate link check failed: " + e.Message); }
        }
    }
}
