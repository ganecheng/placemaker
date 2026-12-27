// Placemaker — whole-city designer flow: design → preview → build, one game element after another (GPL-3.0).
//
//   * Design: built-in city templates (Shenzhen tech, Suzhou industry, Sanya tourism, Xinyang
//     agriculture, Zhengzhou transport, Wuhan water, Shanghai port) + custom saved templates; the
//     player edits the element weights/levels, seed and border margin.
//   * Preview: capture the whole map in streamed frames, plan roads, land use, utilities and
//     services on the worker thread, then show the skeleton overlay and element counts.
//   * Build: enable sandbox (all unlocked, unlimited money, all tiles), pause the simulation
//     (speed restored afterwards), then add the planned elements in order — roads, water, sewage,
//     power, zoning, education, healthcare, fire, police, garbage, deathcare, parks — while the
//     panel shows total / built / remaining progress.
//
// Runs in UIUpdate before PlacemakerUISystem (every frame, also while paused).

using System;
using System.Collections.Generic;
using System.IO;
using Colossal.Collections;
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
using Placemaker.Core;
using Placemaker.Core.City;
using Placemaker.Core.Common;
using Placemaker.Game.Build;
using Placemaker.Game.Settings;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine.Scripting;
using AppBuild = Placemaker.Game.Services;

namespace Placemaker.Game.City
{
    public sealed partial class CityDirectorSystem : GameSystemBase, ICityService
    {
        private const double HeartbeatSeconds = 1.0;
        private const double CaptureFrameBudgetMs = 5.0;
        private const int SpawnTimeoutFrames = 600;
        private const int SpawnKeyBase = 100000;

        private sealed class SpawnTarget
        {
            public string PrefabName = "";
            public Entity Prefab;
            public float3 Position;
            public float Yaw;
            public CityUtilityKind Kind;
            public bool Service;
        }

        // game systems / helpers
        private CityConfigurationSystem _cityConfig;
        private global::Game.Prefabs.UnlockAllSystem _unlockAll;
        private CitySystem _citySystem;
        private MapTilePurchaseSystem _mapTilePurchase;
        private SimulationSystem _sim;
        private WaterSystem _water;
        private CitySiteCaptureService _citySite;
        private CityPlanWorker _planWorker;

        // panel / templates / design
        private bool _view;
        private int _version;
        private string _stage = "design";
        private List<CityTemplate> _builtIn = new List<CityTemplate>();
        private List<CityTemplate> _custom = new List<CityTemplate>();
        private string _selectedTemplateId = "";
        private CityDesign _design = new CityDesign();
        private bool _modified;

        // preview planning
        private bool _planning;
        private bool _capturing;
        // Water depth reaches the CPU only after the water simulation has run a readback (~30 sim frames).
        // A paused fresh game has none yet; briefly warm it so a whole-map plan never thinks a bay is dry land.
        private bool _warming;
        private bool _warmed;
        private bool _waterReady;
        private bool _forcedSpeed;
        private int _warmFrames;
        private int _lastWet;
        private int _warmStable;
        private float _warmRestoreSpeed;
        private CityCaptureJob _captureJob;
        private int _planRequestId;
        private CityLayoutSettings _planSettings;
        private CityScope _pendingScope;
        private double _planStartedAt;
        private double _siteMs;
        private CityLayout _layout;
        private List<CityChunkPlan> _chunkPlans;
        private double _planSeconds;
        private int _previewVersion;
        private string _errorKey = "";
        private object[] _errorArgs;

        // ordered build
        private CityProgress _progress;
        private string _activeStageId = "";
        private int _activeStageIndex = -1;
        private bool _chunkRunActive;
        private int _chunkCursor;
        private int _chunkIndexRunning = -1;
        private int _chunkPlanned;
        private double _chunkStartedAt;
        private int _stageBuilt, _stageFailed, _stageSkipped;
        private double _stageStartedAt;
        private List<SpawnTarget> _spawnTargets;
        private int _spawnKey;
        private int _spawnWaitFrames;
        private bool _cancelPending;
        private float _savedSpeed;
        private bool _paused;
        private double _lastFrameAt;
        private double _heartbeatAt;

        // ───────────────────────── ICityService ─────────────────────────

        public bool ViewOpen => _view;
        public bool Busy => _progress != null && _progress.Active;
        public bool Planning => _planning;
        public int Version => _version;
        public CityLayout PreviewLayout => _view && _layout != null && _stage != "design" ? _layout : null;
        public int PreviewVersion => _previewVersion;
        /// <summary>(V11) Overlay heat-map toggle: blocks coloured by service coverage instead of land use.</summary>
        public bool OverlayHeat { get; private set; }

        public void ToggleOverlayHeat()
        {
            OverlayHeat = !OverlayHeat;
            _previewVersion++;
            Touch();
        }

        public string StateJson()
        {
            try
            {
                double now = Now();
                var t = CurrentTemplate();
                double? progress = null;
                if (_planning)
                {
                    if (_warming) progress = Math.Min(0.1, _warmFrames / 90.0 * 0.1);
                    else if (_capturing && _captureJob != null) progress = (_warmed ? 0.1 : 0.0) + (_warmed ? 0.05 : 0.15) * Math.Max(0, Math.Min(1, _captureJob.Progress));
                    else progress = 0.15 + 0.85 * Math.Max(0, Math.Min(1, _planWorker.Progress));
                }
                var input = new CityUiInput
                {
                    View = _view,
                    Stage = _stage,
                    Templates = AllTemplates(),
                    TemplateId = _selectedTemplateId,
                    TemplateName = t?.Name ?? "",
                    TemplateNameKey = t != null && t.BuiltIn ? t.NameKey : "",
                    TemplateDesc = t?.Desc ?? "",
                    TemplateDescKey = t != null && t.BuiltIn ? t.DescKey : "",
                    Modified = _modified,
                    Design = _design,
                    PlanningProgress = progress,
                    PlanningElapsed = _planning ? now - _planStartedAt : 0.0,
                    Plan = _layout,
                    PlanSeconds = _planSeconds,
                    ErrorKey = _errorKey,
                    ErrorArgs = _errorArgs,
                    Build = _progress,
                    OverlayHeat = OverlayHeat,
                };
                return CityUi.StateJson(input);
            }
            catch (Exception e)
            {
                Mod.Log.Warn("Placemaker city: state JSON failed: " + e.Message);
                return "{\"protocol\":" + CityUi.Protocol + ",\"view\":" + (_view ? "true" : "false") + ",\"stage\":\"design\"}";
            }
        }

        public void SetView(bool open)
        {
            if (_view == open) return;
            _view = open;
            Touch();
        }

        public void SelectTemplate(string id)
        {
            if (Busy || _planning) return;
            var t = FindTemplate(id);
            if (t == null) return;
            _selectedTemplateId = t.Id;
            _design = t.Design.Clone().Sanitize();
            _modified = false;
            ClearPlan();
            ClearBuild();
            _stage = "design";
            _errorKey = "";
            _errorArgs = null;
            Mod.Log.Info($"Placemaker city: template selected — {t.Id} ({t.Name})");
            Touch();
        }

        public void SetDesign(string json)
        {
            if (Busy || string.IsNullOrWhiteSpace(json)) return;
            if (!JsonValue.TryParse(json, out var jv, out var parseError))
            {
                _errorKey = "Placemaker.UI.Error.BadDesign";
                _errorArgs = null;
                Mod.Log.Warn("Placemaker city: design JSON rejected: " + parseError);
                Touch();
                return;
            }
            var parsed = CityDesign.FromJson(jv, _design).Sanitize();
            if (DesignEquals(parsed, _design)) return;
            if (_planning) CancelPlanningInternal();
            _design = parsed;
            var t = CurrentTemplate();
            _modified = t == null || !DesignEquals(_design, t.Design);
            ClearPlan();
            ClearBuild();
            _stage = "design";
            _errorKey = "";
            _errorArgs = null;
            Touch();
        }

        public bool SaveTemplate(string name)
        {
            if (Busy || _planning) return false;
            string clean = CityTemplates.CleanName(name);
            if (string.IsNullOrEmpty(clean)) return false;
            CityTemplate existing = null;
            foreach (var t in _custom)
                if (string.Equals(t.Name, clean, StringComparison.Ordinal)) { existing = t; break; }
            CityTemplate saved;
            if (existing != null)
            {
                existing.Design = _design.Clone().Sanitize();
                saved = existing;
            }
            else
            {
                saved = CityTemplates.MakeCustom(CityTemplates.NewCustomId(), clean, _design);
                _custom.Add(saved);
            }
            _selectedTemplateId = saved.Id;
            _design = saved.Design.Clone().Sanitize();
            _modified = false;
            _errorKey = "";
            _errorArgs = null;
            SaveCustomToDisk();
            Mod.Log.Info($"Placemaker city: custom template saved — '{saved.Name}' ({saved.Id})");
            Touch();
            return true;
        }

        public bool DeleteTemplate(string id)
        {
            if (Busy || _planning || string.IsNullOrEmpty(id)) return false;
            int idx = _custom.FindIndex(t => string.Equals(t.Id, id, StringComparison.Ordinal) || string.Equals(t.Name, id, StringComparison.Ordinal));
            if (idx < 0) return false;
            if (string.Equals(_custom[idx].Id, _selectedTemplateId, StringComparison.Ordinal)) return false; // do not delete the active one
            string name = _custom[idx].Name;
            _custom.RemoveAt(idx);
            SaveCustomToDisk();
            Mod.Log.Info($"Placemaker city: custom template deleted — '{name}' ({id})");
            Touch();
            return true;
        }

        public void StartPlanning()
        {
            if (Busy) return;
            if (_planning) CancelPlanningInternal();
            ClearPlan();
            ClearBuild();
            _errorKey = "";
            _errorArgs = null;
            _stage = "preview";
            _view = true;
            // Whole-map planning needs the whole map active (map tiles unlocked) before the terrain/water
            // snapshot: locked tiles leave the water surface data empty, which would plan a city across a bay
            // and leave a shoreline region without a sewage outlet. Sandbox is part of the whole-city workflow.
            ApplySandbox();
            _planStartedAt = Now();
            _planRequestId++;
            _siteMs = 0;
            _planSeconds = 0;
            if (AppBuild.Assets == null || !AppBuild.Assets.Ready)
            {
                FailPlanning("Placemaker.City.Error.CatalogNotReady", "");
                return;
            }
            try
            {
                var scope = CityScope.WholeMap();
                _pendingScope = scope;
                var settings = CityLayoutSettings.ForDesign(_design);
                SnapshotDemand(settings);
                ResolveUtilitySpecs(settings);
                ResolveServiceSpecs(settings);
                _planSettings = settings;
                _planning = true;
                _warmed = false;
                _forcedSpeed = false;
                Mod.Log.Info($"Placemaker city: preview planning — template '{_selectedTemplateId}' seed {_design.Seed}, density {_design.Density}, roads {_design.Roads}, margin {_design.EdgeMarginM} m, land {_design.LandWeightTotal}, services edu {_design.Education} health {_design.Healthcare} fire {_design.Fire} police {_design.Police} garbage {_design.Garbage} death {_design.Deathcare} parks {_design.Parks}, water {_design.Water} power {_design.Power}; capturing whole map");
                if (_waterReady && WaterProbe().wet > 0) BeginCaptureNow();
                else
                {
                    _warming = true;
                    _warmFrames = 0;
                    _lastWet = 0;
                    _warmHash = 0;
                    _warmStable = 0;
                    _warmRestoreSpeed = _sim != null ? _sim.selectedSpeed : 0f;
                    if (_sim != null && _sim.selectedSpeed < 3f)
                    {
                        // (V11) run the simulation at full speed while the water readback waves arrive, so the
                        // warm-up takes a fraction of the real time; the old speed is restored after the capture.
                        _sim.selectedSpeed = 3f;
                        _forcedSpeed = true;
                        Mod.Log.Info($"Placemaker city: water surface data not ready (speed {_warmRestoreSpeed:F0}) — warming at 3x until the readback settles");
                    }
                    else Mod.Log.Info("Placemaker city: water surface data not settled yet — waiting for the readback to settle");
                }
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
            ClearPlan();
            _stage = "design";
            _errorKey = "";
            _errorArgs = null;
            Touch();
        }

        public bool StartJob()
        {
            if (Busy || _planning || _stage != "preview" || _layout == null || _chunkPlans == null) return false;
            if (AppBuild.Build == null) { _errorKey = "Placemaker.City.Error.BuildUnavailable"; Touch(); return false; }
            if (AppBuild.Assets == null || !AppBuild.Assets.Ready) { _errorKey = "Placemaker.City.Error.CatalogNotReady"; Touch(); return false; }
            var planned = PlannedForLayout(_layout);
            _progress = new CityProgress(planned);
            if (_progress.Total <= 0)
            {
                _progress = null;
                _errorKey = "Placemaker.UI.Error.NothingToBuild";
                Touch();
                return false;
            }
            _progress.BeginBuild();
            _stage = "build";
            _view = true;
            _errorKey = "";
            _errorArgs = null;
            _activeStageId = "";
            _activeStageIndex = -1;
            _chunkRunActive = false;
            _chunkCursor = 0;
            _chunkIndexRunning = -1;
            _spawnTargets = null;
            _spawnWaitFrames = 0;
            _cancelPending = false;
            _stageBuilt = _stageFailed = _stageSkipped = 0;
            _paused = false;
            ApplySandbox();
            PauseSimulation();
            ApplyPolicies(_design.Policies);
            var parts = new List<string>();
            foreach (var s in _progress.Stages)
                if (s.Planned > 0) parts.Add($"{s.Id} {s.Planned}");
            Mod.Log.Info($"Placemaker city: build started — {_progress.Total} planned item(s) in {parts.Count} element(s): {string.Join(", ", parts)}; sandbox on (speed {_savedSpeed:F0} -> 0)");
            _heartbeatAt = Now() + HeartbeatSeconds;
            Touch();
            return true;
        }

        public void CancelJob()
        {
            if (_progress == null || !_progress.Active || _cancelPending) return;
            Mod.Log.Info($"Placemaker city: cancel requested (built {_progress.Done}/{_progress.Total}, failed {_progress.Failed}, remaining {_progress.Remaining})");
            if (_chunkRunActive)
            {
                _cancelPending = true;
                try { AppBuild.Build?.Cancel(); }
                catch (Exception e) { Mod.Log.Warn("Placemaker city: cancel build failed: " + e.Message); }
            }
            else
            {
                CityUtilitySpawnSystem.CancelAll();
                _progress.Cancel();
                FinishBuild("cancelled");
            }
            Touch();
        }

        public void EnterDesign()
        {
            if (Busy) return;
            if (_planning) CancelPlanningInternal();
            ClearPlan();
            ClearBuild();
            _stage = "design";
            _errorKey = "";
            _errorArgs = null;
            Touch();
        }

        // ───────────────────────── templates ─────────────────────────

        private CityTemplate CurrentTemplate()
        {
            if (string.IsNullOrEmpty(_selectedTemplateId)) return null;
            foreach (var t in _builtIn) if (t.Id == _selectedTemplateId) return t;
            foreach (var t in _custom) if (t.Id == _selectedTemplateId) return t;
            return null;
        }

        private CityTemplate FindTemplate(string id)
        {
            if (string.IsNullOrEmpty(id)) return null;
            foreach (var t in _builtIn) if (t.Id == id) return t;
            foreach (var t in _custom) if (t.Id == id) return t;
            return null;
        }

        private List<CityTemplate> AllTemplates()
        {
            var list = new List<CityTemplate>(_builtIn.Count + _custom.Count);
            list.AddRange(_builtIn);
            list.AddRange(_custom);
            return list;
        }

        private static bool DesignEquals(CityDesign a, CityDesign b)
        {
            if (a == null || b == null) return ReferenceEquals(a, b);
            return string.Equals(a.ToJson().Write(false), b.ToJson().Write(false), StringComparison.Ordinal);
        }

        private string TemplatesPath => Path.Combine(ModPaths.DataFolder, "templates.json");

        private void LoadTemplates()
        {
            _builtIn = CityTemplates.BuiltIn();
            _custom = new List<CityTemplate>();
            try
            {
                if (File.Exists(TemplatesPath))
                    _custom = CityTemplates.ParseCustom(JsonValue.Parse(File.ReadAllText(TemplatesPath)));
            }
            catch (Exception e)
            {
                Mod.Log.Warn("Placemaker city: templates.json unreadable, using built-ins: " + e.Message);
                _custom = new List<CityTemplate>();
            }
            if (_builtIn.Count > 0)
            {
                _selectedTemplateId = _builtIn[0].Id;
                _design = _builtIn[0].Design.Clone().Sanitize();
            }
            else
            {
                _selectedTemplateId = "";
                _design = new CityDesign();
            }
            _modified = false;
            Mod.Log.Info($"Placemaker city: templates loaded — {_builtIn.Count} built-in, {_custom.Count} custom; selected '{_selectedTemplateId}'");
        }

        private void SaveCustomToDisk()
        {
            try { ModPaths.WriteAllTextAtomic(TemplatesPath, CityTemplates.CustomToJson(_custom).Write(true)); }
            catch (Exception e) { Mod.Log.Warn("Placemaker city: templates.json save failed: " + e.Message); }
        }

        // ───────────────────────── lifecycle ─────────────────────────

        [Preserve]
        protected override void OnCreate()
        {
            base.OnCreate();
            _cityConfig = World.GetOrCreateSystemManaged<CityConfigurationSystem>();
            _unlockAll = World.GetOrCreateSystemManaged<global::Game.Prefabs.UnlockAllSystem>();
            _citySystem = World.GetOrCreateSystemManaged<CitySystem>();
            _mapTilePurchase = World.GetOrCreateSystemManaged<MapTilePurchaseSystem>();
            _sim = World.GetOrCreateSystemManaged<SimulationSystem>();
            _water = World.GetOrCreateSystemManaged<WaterSystem>();
            _citySite = new CitySiteCaptureService(EntityManager, World);
            _planWorker = new CityPlanWorker();
            LoadTemplates();
            Placemaker.Game.Services.City = this;
        }

        [Preserve]
        protected override void OnDestroy()
        {
            try { RestoreForcedSpeed(); } catch (Exception) { }
            try { _planWorker?.Dispose(); } catch (Exception) { }
            if (ReferenceEquals(Placemaker.Game.Services.City, this)) Placemaker.Game.Services.City = null;
            base.OnDestroy();
        }

        protected override void OnGamePreload(Purpose purpose, GameMode mode)
        {
            base.OnGamePreload(purpose, mode);
            try { _planWorker?.Cancel(); } catch (Exception) { }
            _planning = false;
            _capturing = false;
            _warming = false;
            _warmed = false;
            _waterReady = false;
            _forcedSpeed = false;
            _captureJob = null;
            _planSettings = null;
            _pendingScope = null;
            _layout = null;
            _chunkPlans = null;
            _progress = null;
            _stage = "design";
            _errorKey = "";
            _errorArgs = null;
            _activeStageId = "";
            _activeStageIndex = -1;
            _chunkRunActive = false;
            _chunkIndexRunning = -1;
            _spawnTargets = null;
            _cancelPending = false;
            _paused = false;
            _lastFrameAt = 0;
            _previewVersion++;
            _version++;
        }

        private void Touch() => _version++;

        private static double Now() => UnityEngine.Time.realtimeSinceStartupAsDouble;

        [Preserve]
        protected override void OnUpdate()
        {
            double now = Now();
            double dt = _lastFrameAt > 0 ? now - _lastFrameAt : 0.0;
            _lastFrameAt = now;
            try
            {
                if (_planning)
                {
                    if (_warming) AdvanceWarmup();
                    else if (_capturing) AdvanceCapture();
                    else AdvancePlanning();
                }
                else if (_progress != null && _progress.Active)
                {
                    _progress.Tick(dt);
                    AdvanceBuilding(now);
                    if (_progress != null && _progress.Active && now >= _heartbeatAt)
                    {
                        LogHeartbeat();
                        _heartbeatAt = now + HeartbeatSeconds;
                    }
                }
            }
            catch (Exception e)
            {
                Mod.Log.Error(e, "Placemaker city: update failed");
                try
                {
                    if (_chunkRunActive) AppBuild.Build?.Cancel();
                    if (_progress != null && _progress.Active)
                    {
                        _progress.Abort("Placemaker.City.Error.Internal");
                        FinishBuild("failed");
                    }
                    if (_planning) FailPlanning("Placemaker.City.Error.PlanFailed", e.Message);
                }
                catch (Exception) { }
            }
        }

        // ───────────────────────── preview planning ─────────────────────────

        private void CancelPlanningInternal()
        {
            try { _planWorker?.Cancel(); } catch (Exception) { }
            RestoreForcedSpeed();
            _warming = false;
            _warmed = false;
            _planning = false;
            _capturing = false;
            _captureJob = null;
            _planSettings = null;
            _pendingScope = null;
            _planRequestId++;
            Mod.Log.Info("Placemaker city: planning cancelled");
        }

        private void FailPlanning(string key, string detail)
        {
            RestoreForcedSpeed();
            _planning = false;
            _warming = false;
            _warmed = false;
            _capturing = false;
            _captureJob = null;
            _planSettings = null;
            _pendingScope = null;
            _errorKey = string.IsNullOrEmpty(key) ? "Placemaker.City.Error.PlanFailed" : key;
            _errorArgs = null;
            _stage = "preview";
            Mod.Log.Warn($"Placemaker city: planning failed — {_errorKey}{(string.IsNullOrEmpty(detail) ? "" : " (" + detail + ")")}");
            Touch();
        }

        /// <summary>Water probe: wet nodes on a 64×64 map sample plus a depth/velocity checksum (so partial
        /// readback waves are detected even when they do not change the wet count). Uses the same surface data
        /// the site capture reads (depth + flow velocity).</summary>
        private (int wet, long hash) WaterProbe()
        {
            try
            {
                if (_water == null) return (-1, 0);
                var surfaces = _water.GetSurfaceData(out var deps);
                deps.Complete();
                int wet = 0;
                long hash = 17;
                // (V11) 192×192 boolean water mask (75 m spacing): detects any late GPU readback tile arriving
                // anywhere on the map, without depending on the water surface values that keep rippling while
                // the river / sea simulation runs.
                const int Grid = 192;
                for (int gz = 0; gz < Grid; gz++)
                    for (int gx = 0; gx < Grid; gx++)
                    {
                        float x = -7168f + (gx + 0.5f) / Grid * 14336f;
                        float z = -7168f + (gz + 0.5f) / Grid * 14336f;
                        float depth = WaterUtils.SampleDepth(ref surfaces, new float3(x, 0f, z));
                        bool isWet = depth > 0.05f;
                        if (depth > 0.1f) wet++;
                        hash = hash * 31 + (isWet ? 1 : 0);
                    }
                return (wet, hash);
            }
            catch (Exception) { return (-1, 0); }
        }

        private void RestoreForcedSpeed()
        {
            if (!_forcedSpeed) return;
            try { if (_sim != null) _sim.selectedSpeed = _warmRestoreSpeed; } catch (Exception) { }
            _forcedSpeed = false;
        }

        private long _warmHash;

        private void AdvanceWarmup()
        {
            _warmFrames++;
            var (wet, hash) = WaterProbe();
            if (wet > 0 && wet == _lastWet && hash == _warmHash) _warmStable++;
            else { _lastWet = wet; _warmHash = hash; _warmStable = 0; }
            // The depth texture and its tile readbacks arrive in waves over the first seconds after a map loads.
            // (V11) the simulation runs at 3x during the warm-up; the boolean water mask (192×192 points) must
            // stay identical for 180 frames after the first water arrives (more than one full GPU readback
            // cycle), so the capture sees the same settled tiles on every preview. A dry map gets 240 frames.
            bool settled = wet > 0
                ? (_warmFrames >= 220 && _warmStable >= 180) || _warmFrames >= 2400
                : _warmFrames >= 240;
            if (!settled) return;
            _warming = false;
            _warmed = true;
            _waterReady = wet > 0;
            Mod.Log.Info($"Placemaker city: water warm-up done after {_warmFrames} frame(s): {wet} wet of 36864 samples, stable {_warmStable} frame(s), hash {hash:x}");
            if (_planning) BeginCaptureNow();
        }

        private void BeginCaptureNow()
        {
            // (V11) freeze the simulation while the site is captured: the water readback arrays then hold the
            // same values for the whole capture, so two previews of the same city get the same water snapshot
            // (even if the water surface was still rippling slightly after the warm-up mask settled).
            if (_sim != null)
            {
                if (!_forcedSpeed) { _warmRestoreSpeed = _sim.selectedSpeed; _forcedSpeed = true; }
                _sim.selectedSpeed = 0f;
            }
            _captureJob = _citySite.BeginCapture(_pendingScope);
            _capturing = true;
        }

        private void AdvanceCapture()
        {
            var job = _captureJob;
            if (job == null) { _capturing = false; return; }
            _citySite.Step(job, CaptureFrameBudgetMs);
            if (!job.Done) return;
            _capturing = false;
            _captureJob = null;
            if (_forcedSpeed)
            {
                RestoreForcedSpeed();
                Mod.Log.Info($"Placemaker city: speed restored to {_warmRestoreSpeed:F0} after the water/terrain capture");
            }
            if (!_planning || job.Scope != _pendingScope) return;
            _siteMs = job.SiteMs;
            int wetNodes = 0;
            if (job.Site.Water != null)
                for (int w = 0; w < job.Site.Water.Length; w++) if (job.Site.Water[w] > 0.1f) wetNodes++;
            int nRoad = 0, nRail = 0, nPower = 0, nPassUnder = 0;
            if (job.Site.Nets != null)
                foreach (var net in job.Site.Nets)
                {
                    if (net.IsRoad) nRoad++;
                    if (net.IsTrainTrack) nRail++;
                    if (net.IsPowerLine || net.PassUnder) nPassUnder++;
                    if (net.IsPowerLine) nPower++;
                }
            Mod.Log.Info($"Placemaker city: site captured in {job.SiteMs:F0} ms: grid {job.Site.NX}x{job.Site.NZ} cell {job.Site.Cell:F0} m, water nodes {wetNodes}, {job.Nets} existing nets (roads {nRoad}, rail {nRail}, power {nPower}, pass-under {nPassUnder}), {job.Obstacles} obstacles, {job.Gates} road gates");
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
            if (r == null || r.Id != _planRequestId) return;
            _planning = false;
            if (r.Cancelled) { Touch(); return; }
            if (!string.IsNullOrEmpty(r.FailureKey) || r.Layout == null || r.Chunks == null)
            {
                FailPlanning(string.IsNullOrEmpty(r.FailureKey) ? "Placemaker.City.Error.PlanFailed" : r.FailureKey, r.FailureDetail);
                return;
            }
            _layout = r.Layout;
            _chunkPlans = r.Chunks;
            _planSeconds = r.Ms / 1000.0;
            _stage = "preview";
            _errorKey = "";
            _errorArgs = null;
            _previewVersion++;
            LogPlan(_layout, _chunkPlans, r.Ms);
            Touch();
        }

        private void LogPlan(CityLayout layout, List<CityChunkPlan> chunks, double planMs)
        {
            var st = layout.Stats;
            int roadItems = 0, zoneQuads = 0;
            foreach (var cp in chunks) { roadItems += cp.RoadItems; zoneQuads += cp.ZoneQuads; }
            Mod.Log.Info($"Placemaker city: plan ready — {st.TotalKm:F1} km roads (highway {st.HighwayKm:F1} / arterial {st.ArterialKm:F1} / collector {st.CollectorKm:F1} / local {st.LocalKm:F1}), margin {st.EdgeMarginM:F0} m, {st.Blocks} blocks (reserved {st.ReservedBlocks}, undeveloped {st.UndevelopedBlocks}), {chunks.Count} chunks, {roadItems} road items, zoning {st.ZoningCells} cells in {zoneQuads} strips, outfalls {st.UtilityOutfalls} (shore up/down {st.ShoreUpRoads}/{st.ShoreDownRoads}), gates {st.GatesAttached}/{st.Gates}, connected={st.Connected}, ramps {st.HighwayRamps}, campuses {st.Campuses}, underpasses {st.Tunnels} ({st.TunnelLengthM:F0} m, extended {st.TunnelExtended}, unmet {st.TunnelUnmet}, skipped {st.TunnelSkipped}), skipped margin {st.SkippedMargin} / water {st.SkippedWater} / steep {st.SkippedSteep} / obstacle {st.SkippedObstacle}, site {_siteMs:F0} ms, plan {planMs:F1} ms (phases {st.PhaseMs})");
            if (st.ZoneKindCells != null && st.ZoneKindCells.Count > 0)
            {
                var parts = new List<string>();
                foreach (var id in CityElementIds.LandOrder)
                    if (st.ZoneKindCells.TryGetValue(id, out int cells) && cells > 0) parts.Add($"{id} {cells}");
                Mod.Log.Info($"Placemaker city: land use — {string.Join(" / ", parts)} cells (8 m zone cells)");
            }
            Mod.Log.Info("Placemaker city: utilities planned — " + st.UtilityNote);
            Mod.Log.Info("Placemaker city: services planned — " + st.ServiceNote);
            if (st.UtilityUnmet > 0)
            {
                Mod.Log.Warn($"Placemaker city: {st.UtilityUnmet} utility facility(ies) could not be sited");
            }
            if (st.ServiceUnmet > 0) Mod.Log.Warn($"Placemaker city: {st.ServiceUnmet} service building(s) could not be sited");
            Mod.Log.Info($"Placemaker city: 规划校验：重叠 {st.ValidationOverlaps} / 无效形状 {st.ValidationInvalidShapes}" + (string.IsNullOrEmpty(st.ValidationNote) ? "" : $"（{st.ValidationNote}）"));
            if (st.TunnelUnmet > 0) Mod.Log.Warn($"Placemaker city: {st.TunnelUnmet} underpass(es) could not be routed");
            if ((st.TunnelUnmet > 0 || st.TunnelSkipped > 0) && !string.IsNullOrEmpty(layout.HighwayNote))
                Mod.Log.Info("Placemaker city: underpass note — " + layout.HighwayNote);
        }

        private void ClearPlan()
        {
            if (_layout != null || _chunkPlans != null) _previewVersion++;
            _layout = null;
            _chunkPlans = null;
            _planSeconds = 0;
            _siteMs = 0;
        }

        private void ClearBuild()
        {
            _progress = null;
            _activeStageId = "";
            _activeStageIndex = -1;
            _chunkRunActive = false;
            _chunkCursor = 0;
            _chunkIndexRunning = -1;
            _spawnTargets = null;
            _spawnWaitFrames = 0;
            _cancelPending = false;
            _stageBuilt = _stageFailed = _stageSkipped = 0;
        }

        // ───────────────────────── prefab specs ─────────────────────────

        private void ResolveUtilitySpecs(CityLayoutSettings settings)
        {
            if (settings == null) return;
            foreach (var spec in new[] { settings.UtilityWater, settings.UtilityWaterSurface, settings.UtilitySewage, settings.UtilityPower,
                                         settings.UtilityWaterSurfacePremium, settings.UtilitySewagePremium })
            {
                if (spec == null || string.IsNullOrEmpty(spec.Prefab)) continue;
                var prefab = AppBuild.Assets?.Resolve(new AssetRef(spec.Prefab), AssetCategories.Building) ?? Entity.Null;
                if (prefab == Entity.Null)
                {
                    Mod.Log.Warn($"Placemaker city: utility prefab '{spec.Prefab}' not found");
                    continue;
                }
                try
                {
                    if (EntityManager.HasComponent<BuildingData>(prefab))
                    {
                        var lot = EntityManager.GetComponentData<BuildingData>(prefab).m_LotSize;
                        if (lot.x > 0 && lot.y > 0) { spec.LotX = lot.x; spec.LotY = lot.y; }
                    }
                    if (EntityManager.HasComponent<PlaceableObjectData>(prefab))
                        spec.Shoreline = (EntityManager.GetComponentData<PlaceableObjectData>(prefab).m_Flags & PlacementFlags.Shoreline) != 0;
                    if (spec.Kind == CityUtilityKind.Water && EntityManager.HasComponent<WaterPumpingStationData>(prefab))
                    {
                        var d = EntityManager.GetComponentData<WaterPumpingStationData>(prefab);
                        spec.Capacity = d.m_Capacity;
                        if (EntityManager.HasBuffer<global::Game.Prefabs.SubObject>(prefab))
                        {
                            var subs = EntityManager.GetBuffer<global::Game.Prefabs.SubObject>(prefab, true);
                            var offs = new List<float2>();
                            for (int k = 0; k < subs.Length; k++)
                            {
                                var sp = subs[k].m_Prefab;
                                if (EntityManager.HasComponent<global::Game.Simulation.WaterSourceData>(sp)) offs.Add(subs[k].m_Position.xz);
                            }
                            if (offs.Count > 0) spec.WaterSourceOffsets = offs.ToArray();
                        }
                    }
                    else if (spec.Kind == CityUtilityKind.Sewage && EntityManager.HasComponent<SewageOutletData>(prefab))
                        spec.Capacity = EntityManager.GetComponentData<SewageOutletData>(prefab).m_Capacity;
                    else if (spec.Kind == CityUtilityKind.Power && EntityManager.HasComponent<PowerPlantData>(prefab))
                        spec.Capacity = EntityManager.GetComponentData<PowerPlantData>(prefab).m_ElectricityProduction;
                    Mod.Log.Info($"Placemaker city: utility {spec.Kind} '{spec.Prefab}' — lot {spec.LotX}x{spec.LotY} cells, capacity {spec.Capacity}{(spec.Shoreline ? ", shoreline" : "")}");
                }
                catch (Exception e) { Mod.Log.Warn("Placemaker city: utility prefab read failed: " + e.Message); }
            }
        }

        // (V11) read the real city simulation demand (0..100) so the planner can bias the land-use mix
        private void SnapshotDemand(CityLayoutSettings settings)
        {
            if (settings == null) return;
            try
            {
                var rd = World.GetOrCreateSystemManaged<global::Game.Simulation.ResidentialDemandSystem>();
                var cd = World.GetOrCreateSystemManaged<global::Game.Simulation.CommercialDemandSystem>();
                var id = World.GetOrCreateSystemManaged<global::Game.Simulation.IndustrialDemandSystem>();
                if (rd != null)
                {
                    var bd = rd.buildingDemand;
                    settings.DemandResidential = (bd.x + bd.y + bd.z) / 3f;
                }
                if (cd != null) settings.DemandCommercial = cd.buildingDemand;
                if (id != null)
                {
                    settings.DemandIndustrial = Math.Max(id.industrialBuildingDemand, id.storageBuildingDemand);
                    settings.DemandOffice = id.officeBuildingDemand;
                }
                if (settings.DemandResidential >= 0f || settings.DemandCommercial >= 0f || settings.DemandIndustrial >= 0f || settings.DemandOffice >= 0f)
                    Mod.Log.Info($"Placemaker city: simulation demand — residential {settings.DemandResidential:F0}, commercial {settings.DemandCommercial:F0}, industrial {settings.DemandIndustrial:F0}, office {settings.DemandOffice:F0}");
            }
            catch (Exception e) { Mod.Log.Warn("Placemaker city: demand snapshot failed: " + e.Message); }
        }

        private void ResolveServiceSpecs(CityLayoutSettings settings)
        {
            if (settings?.Services == null) return;
            foreach (var spec in settings.Services)
            {
                if (spec == null || string.IsNullOrEmpty(spec.Prefab)) continue;
                var prefab = AppBuild.Assets?.Resolve(new AssetRef(spec.Prefab), AssetCategories.Building) ?? Entity.Null;
                if (prefab == Entity.Null)
                {
                    // (V11) a prefab that is not in this game version is dropped from the plan (capacity 0 = skip)
                    spec.Capacity = 0;
                    Mod.Log.Warn($"Placemaker city: service prefab '{spec.Prefab}' not found — {Placemaker.Core.City.Services.KindId(spec.Kind)}-{(string.IsNullOrEmpty(spec.Role) ? "default" : spec.Role)} left out");
                    continue;
                }
                try
                {
                    if (EntityManager.HasComponent<BuildingData>(prefab))
                    {
                        var lot = EntityManager.GetComponentData<BuildingData>(prefab).m_LotSize;
                        if (lot.x > 0 && lot.y > 0) { spec.LotX = lot.x; spec.LotY = lot.y; }
                    }
                    if (EntityManager.HasComponent<ObjectGeometryData>(prefab))
                    {
                        var geo = EntityManager.GetComponentData<ObjectGeometryData>(prefab);
                        spec.Height = geo.m_Size.y;
                    }
                    if (EntityManager.HasComponent<CoverageData>(prefab))
                    {
                        var c = EntityManager.GetComponentData<CoverageData>(prefab);
                        if (c.m_Capacity > 0f) spec.Capacity = (int)Math.Round(c.m_Capacity);
                        if (c.m_Range > 0f) spec.Range = c.m_Range;
                    }
                    if (spec.Kind == CityServiceKind.Education && spec.Role == "university" && EntityManager.HasComponent<SchoolData>(prefab))
                    {
                        // (V11) only the university uses the real student capacity; the planning capacities of
                        // elementary / high schools and colleges stay the tuned whole-city planning values
                        // (the raw prefab capacity would ask for hundreds of schools).
                        var sd = EntityManager.GetComponentData<SchoolData>(prefab);
                        if (sd.m_StudentCapacity > 0) spec.Capacity = sd.m_StudentCapacity;
                    }
                    else if (spec.Kind == CityServiceKind.Telecom && EntityManager.HasComponent<TelecomFacilityData>(prefab))
                    {
                        var tc = EntityManager.GetComponentData<TelecomFacilityData>(prefab);
                        if (tc.m_Range > 0f) spec.Range = tc.m_Range;
                        if (tc.m_NetworkCapacity > 0f) spec.Capacity = Math.Max(1, (int)Math.Round(tc.m_NetworkCapacity));
                    }
                    else if (spec.Kind == CityServiceKind.Garbage && EntityManager.HasComponent<GarbageFacilityData>(prefab))
                    {
                        var g = EntityManager.GetComponentData<GarbageFacilityData>(prefab);
                        if (g.m_GarbageCapacity > 0) spec.Capacity = g.m_GarbageCapacity;
                    }
                    else if (spec.Kind == CityServiceKind.Deathcare && EntityManager.HasComponent<DeathcareFacilityData>(prefab))
                    {
                        var d = EntityManager.GetComponentData<DeathcareFacilityData>(prefab);
                        if (d.m_ProcessingRate > 0f) spec.Capacity = Math.Max(1, (int)Math.Round(d.m_ProcessingRate));
                        else if (d.m_StorageCapacity > 0) spec.Capacity = Math.Max(1, d.m_StorageCapacity);
                    }
                    Mod.Log.Info($"Placemaker city: service {Placemaker.Core.City.Services.KindId(spec.Kind)}{(string.IsNullOrEmpty(spec.Role) ? "" : "-" + spec.Role)} '{spec.Prefab}' — lot {spec.LotX}x{spec.LotY} cells, capacity {spec.Capacity}, range {spec.Range:F0} m, height {spec.Height:F1} m");
                }
                catch (Exception e) { Mod.Log.Warn("Placemaker city: service prefab read failed: " + e.Message); }
            }
        }

        // (V11) enable the design's city policies through the game's Policy Modify event (the same path the UI uses)
        private void ApplyPolicies(int level)
        {
            var names = CityPolicies.ForLevel(level);
            if (names == null || names.Length == 0) return;
            try
            {
                var em = World.DefaultGameObjectInjectionWorld.EntityManager;
                var city = World.GetOrCreateSystemManaged<global::Game.Simulation.CitySystem>().City;
                if (city == Entity.Null) { Mod.Log.Warn("Placemaker city: policies — city entity not found"); return; }
                var prefabs = World.GetOrCreateSystemManaged<global::Game.Prefabs.PrefabSystem>();
                var byName = new Dictionary<string, Entity>(StringComparer.Ordinal);
                using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<global::Game.Prefabs.PolicyData>()))
                using (var ents = q.ToEntityArray(Allocator.Temp))
                {
                    for (int i = 0; i < ents.Length; i++)
                    {
                        string pn = "";
                        try { pn = prefabs.GetPrefabName(ents[i]); } catch (Exception) { }
                        if (string.IsNullOrEmpty(pn))
                            try { var pb = prefabs.GetPrefab<global::Game.Prefabs.PrefabBase>(ents[i]); if (pb != null) pn = pb.name; } catch (Exception) { }
                        if (!string.IsNullOrEmpty(pn)) byName[pn] = ents[i];
                    }
                }
                var arch = em.CreateArchetype(
                    ComponentType.ReadWrite<global::Game.Common.Event>(),
                    ComponentType.ReadWrite<global::Game.Policies.Modify>());
                int applied = 0;
                var appliedNames = new List<string>();
                foreach (var n in names)
                {
                    if (!byName.TryGetValue(n, out var pe)) { Mod.Log.Warn($"Placemaker city: policy '{n}' not found in this game"); continue; }
                    var ev = em.CreateEntity(arch);
                    em.SetComponentData(ev, new global::Game.Policies.Modify(city, pe, true, 0f));
                    applied++;
                    appliedNames.Add(n);
                }
                Mod.Log.Info($"Placemaker city: enabled {applied}/{names.Length} city policies (level {level}): {string.Join(", ", appliedNames)}");
            }
            catch (Exception e) { Mod.Log.Warn("Placemaker city: policies failed: " + e.Message); }
        }

        // ───────────────────────── sandbox & pause ─────────────────────────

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
                if (_sim == null || _paused) return;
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
                if (_sim != null) _sim.selectedSpeed = _savedSpeed;
                Mod.Log.Info($"Placemaker city: speed restored {_savedSpeed:F0}");
            }
            catch (Exception e) { Mod.Log.Warn("Placemaker city: speed restore failed: " + e.Message); }
            _paused = false;
        }

        // ───────────────────────── ordered build ─────────────────────────

        private Dictionary<string, int> PlannedForLayout(CityLayout layout)
        {
            var d = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var id in CityBuildOrder.StageIds) d[id] = 0;
            if (_chunkPlans != null) foreach (var cp in _chunkPlans) d["roads"] += Math.Max(0, cp.RoadItems);
            d["zoning"] = Math.Max(0, layout.Stats.ZoningCells);
            if (layout.Utilities?.Buildings != null)
                foreach (var ub in layout.Utilities.Buildings)
                {
                    switch (ub.Kind)
                    {
                        case CityUtilityKind.Water: d["water"]++; break;
                        case CityUtilityKind.Sewage: d["sewage"]++; break;
                        default: d["power"]++; break;
                    }
                }
            if (layout.Services?.Buildings != null)
                foreach (var sb in layout.Services.Buildings)
                {
                    string id = ElementOfServiceKind(sb.Kind);
                    if (!string.IsNullOrEmpty(id)) d[id]++;
                }
            return d;
        }

        private static string ElementOfServiceKind(CityServiceKind kind)
        {
            switch (kind)
            {
                case CityServiceKind.Education: return CityElementIds.Education;
                case CityServiceKind.Health: return CityElementIds.Healthcare;
                case CityServiceKind.Fire: return CityElementIds.Fire;
                case CityServiceKind.Police: return CityElementIds.Police;
                case CityServiceKind.Garbage: return CityElementIds.Garbage;
                case CityServiceKind.Deathcare: return CityElementIds.Deathcare;
                case CityServiceKind.Park: return CityElementIds.Parks;
                case CityServiceKind.Transit: return CityElementIds.Transit;
                case CityServiceKind.Telecom: return CityElementIds.Telecom;
                case CityServiceKind.Landmark: return CityElementIds.Landmarks;
                default: return "";
            }
        }

        private static string StageOfServiceElement(string id)
        {
            switch (id)
            {
                case CityElementIds.Education:
                case CityElementIds.Healthcare:
                case CityElementIds.Fire:
                case CityElementIds.Police:
                case CityElementIds.Garbage:
                case CityElementIds.Deathcare:
                case CityElementIds.Parks:
                case CityElementIds.Transit:
                case CityElementIds.Telecom:
                case CityElementIds.Landmarks: return id == CityElementIds.Healthcare ? "healthcare" : id;
                default: return "";
            }
        }

        private void LogHeartbeat()
        {
            var p = _progress;
            if (p == null) return;
            var eta = p.EtaSeconds;
            Mod.Log.Info($"Placemaker city: heartbeat stage={_activeStageId}{(p.CurrentIndex >= 0 ? $"({p.CurrentIndex + 1}/{p.Stages.Count})" : "")} total {p.Total}, built {p.Done}, failed {p.Failed}, skipped {p.Skipped}, remaining {p.Remaining}, {p.Percent * 100:F0}%{(_chunkRunActive ? $" chunk {_chunkIndexRunning + 1} {_progress.CurrentFraction * 100:F0}%" : "")} elapsed {p.ElapsedSeconds:F1}s" + (eta.HasValue ? $" eta {eta.Value:F1}s" : ""));
        }

        private void AdvanceBuilding(double now)
        {
            if (_progress == null || !_progress.Active) return;
            if (_cancelPending)
            {
                if (_chunkRunActive)
                {
                    var st = AppBuild.Build?.Status ?? default;
                    if (st.Phase == BuildPhase.Done || st.Phase == BuildPhase.Failed
                        || st.Phase == BuildPhase.Cancelled || st.Phase == BuildPhase.Idle)
                    {
                        try { AppBuild.Build?.Acknowledge(); } catch (Exception) { }
                        _chunkRunActive = false;
                        _chunkIndexRunning = -1;
                        _progress.Cancel();
                        _cancelPending = false;
                        FinishBuild("cancelled");
                    }
                    return;
                }
                CityUtilitySpawnSystem.CancelAll();
                _progress.Cancel();
                _cancelPending = false;
                FinishBuild("cancelled");
                return;
            }

            if (_progress.CurrentIndex < 0)
            {
                _progress.Finish();
                FinishBuild(_progress.Stage == CityJobStage.Failed ? "failed" : "done");
                return;
            }
            string sid = _progress.CurrentId;
            if (sid != _activeStageId) BeginStage(sid, now);
            if (_activeStageId == "roads" || _activeStageId == "zoning") AdvanceChunkStage(now);
            else AdvanceSpawnStage(now);
        }

        private void BeginStage(string sid, double now)
        {
            _activeStageId = sid;
            _activeStageIndex = _progress.CurrentIndex;
            _stageStartedAt = now;
            _stageBuilt = _stageFailed = _stageSkipped = 0;
            if (sid == "roads" || sid == "zoning")
            {
                _chunkCursor = 0;
                _chunkRunActive = false;
                _chunkIndexRunning = -1;
                Mod.Log.Info($"Placemaker city: element '{sid}' started — {_progress.Stages[_activeStageIndex].Planned} {(sid == "roads" ? "road items" : "zone cells")} across chunks");
                return;
            }
            _spawnKey = SpawnKeyBase + _activeStageIndex;
            _spawnWaitFrames = 0;
            _spawnTargets = BuildSpawnTargets(sid);
            var reqs = new List<CityUtilitySpawnSystem.Request>();
            foreach (var t in _spawnTargets)
            {
                if (t.Prefab == Entity.Null) continue;
                reqs.Add(new CityUtilitySpawnSystem.Request
                {
                    Prefab = t.Prefab, Position = t.Position, Yaw = t.Yaw, Chunk = _spawnKey,
                    Kind = t.Kind, Service = t.Service, Label = t.PrefabName,
                });
            }
            CityUtilitySpawnSystem.Enqueue(reqs);
            Mod.Log.Info($"Placemaker city: element '{sid}' started — spawning {reqs.Count}/{_spawnTargets.Count} building(s)");
        }

        private List<SpawnTarget> BuildSpawnTargets(string sid)
        {
            var list = new List<SpawnTarget>();
            if (_layout?.Utilities?.Buildings != null && (sid == "water" || sid == "sewage" || sid == "power"))
            {
                foreach (var ub in _layout.Utilities.Buildings)
                {
                    bool match = sid == "water" ? ub.Kind == CityUtilityKind.Water
                        : sid == "sewage" ? ub.Kind == CityUtilityKind.Sewage
                        : ub.Kind == CityUtilityKind.Power;
                    if (!match) continue;
                    list.Add(MakeTarget(ub.Prefab, ub.Position, ub.Yaw, ub.Kind, false));
                }
                return list;
            }
            if (_layout?.Services?.Buildings != null)
                foreach (var sb in _layout.Services.Buildings)
                {
                    if (StageOfServiceElement(ElementOfServiceKind(sb.Kind)) != sid) continue;
                    list.Add(MakeTarget(sb.Prefab, sb.Position, sb.Yaw, default, true));
                }
            return list;
        }

        private SpawnTarget MakeTarget(string prefabName, float3 pos, float yaw, CityUtilityKind kind, bool service)
        {
            Entity prefab = Entity.Null;
            try { prefab = AppBuild.Assets?.Resolve(new AssetRef(prefabName), AssetCategories.Building) ?? Entity.Null; }
            catch (Exception) { }
            if (prefab == Entity.Null) Mod.Log.Warn($"Placemaker city: building prefab '{prefabName}' is not resolvable");
            return new SpawnTarget
            {
                PrefabName = prefabName ?? "", Prefab = prefab, Position = pos, Yaw = yaw, Kind = kind, Service = service,
            };
        }

        private bool TryStartChunkPlan(CityChunkPlan cp, ComposedPlan plan, bool roads)
        {
            var req = new BuildRequest { Plan = plan, ReplaceGroup = 0 };
            bool started = false;
            try { started = AppBuild.Build.Start(req); }
            catch (Exception e) { Mod.Log.Error(e, "Placemaker city: chunk build start failed"); }
            if (!started)
            {
                var st = AppBuild.Build.Status;
                string key = string.IsNullOrEmpty(st.MessageKey) ? "Placemaker.City.Error.BuildRefused" : st.MessageKey;
                Mod.Log.Warn($"Placemaker city: {_activeStageId} chunk {cp.Index + 1} refused ({key})");
                return false;
            }
            _chunkRunActive = true;
            _chunkIndexRunning = cp.Index;
            _chunkPlanned = roads ? cp.RoadItems : cp.ZoneCells;
            _chunkStartedAt = Now();
            Mod.Log.Info($"Placemaker city: {_activeStageId} chunk {cp.Index + 1}/{_chunkPlans.Count} — {_chunkPlanned} {(roads ? "road items" : "zone cells")}, bounds ({cp.Min.x:F0},{cp.Min.y:F0})..({cp.Max.x:F0},{cp.Max.y:F0})");
            return true;
        }

        private void AdvanceChunkStage(double now)
        {
            bool roads = _activeStageId == "roads";
            if (_chunkRunActive && _chunkIndexRunning >= 0 && _chunkIndexRunning < _chunkPlans.Count)
            {
                var st = AppBuild.Build.Status;
                switch (st.Phase)
                {
                    case BuildPhase.Done:
                    {
                        int auditBuilt = st.Audit != null ? st.Audit.Built : _chunkPlanned;
                        try { AppBuild.Build.Acknowledge(); } catch (Exception) { }
                        _chunkRunActive = false;
                        var cp = _chunkPlans[_chunkIndexRunning];
                        if (roads)
                        {
                            int built = math.clamp(auditBuilt, 0, _chunkPlanned);
                            _stageBuilt += built;
                            _stageSkipped += _chunkPlanned - built;
                            Mod.Log.Info($"Placemaker city: roads chunk {cp.Index + 1} built — {built}/{_chunkPlanned} road items, {Math.Max(0, now - _chunkStartedAt):F2} s; element built {_stageBuilt}/{_progress.Stages[_activeStageIndex].Planned}");
                        }
                        else
                        {
                            int live = CountZonedCells(cp);
                            int built = math.clamp(live, 0, _chunkPlanned);
                            _stageBuilt += built;
                            _stageSkipped += _chunkPlanned - built;
                            Mod.Log.Info($"Placemaker city: zoning chunk {cp.Index + 1} built — {built}/{_chunkPlanned} zone cells, {Math.Max(0, now - _chunkStartedAt):F2} s; element built {_stageBuilt}/{_progress.Stages[_activeStageIndex].Planned}");
                        }
                        _chunkIndexRunning = -1;
                        Touch();
                        return;
                    }
                    case BuildPhase.Failed:
                    {
                        string key = string.IsNullOrEmpty(st.MessageKey) ? "Placemaker.Build.Failed" : st.MessageKey;
                        try { AppBuild.Build.Acknowledge(); } catch (Exception) { }
                        _chunkRunActive = false;
                        _stageFailed += _chunkPlanned;
                        Mod.Log.Warn($"Placemaker city: {_activeStageId} chunk {_chunkPlans[_chunkIndexRunning].Index + 1} FAILED ({key}) after {Math.Max(0, now - _chunkStartedAt):F2} s; element failed {_stageFailed}");
                        _chunkIndexRunning = -1;
                        Touch();
                        return;
                    }
                    case BuildPhase.Cancelled:
                        try { AppBuild.Build.Acknowledge(); } catch (Exception) { }
                        _chunkRunActive = false;
                        _chunkIndexRunning = -1;
                        if (_cancelPending)
                        {
                            _progress.Cancel();
                            _cancelPending = false;
                            FinishBuild("cancelled");
                        }
                        else
                        {
                            _stageFailed += _chunkPlanned;
                            Touch();
                        }
                        return;
                    case BuildPhase.Idle:
                        _chunkRunActive = false;
                        _stageFailed += _chunkPlanned;
                        _chunkIndexRunning = -1;
                        Touch();
                        return;
                    default:
                        _progress.UpdateFraction(st.Progress);
                        return;
                }
            }

            while (_chunkCursor < _chunkPlans.Count)
            {
                var cp = _chunkPlans[_chunkCursor++];
                int planned = roads ? cp.RoadItems : cp.ZoneCells;
                if (planned <= 0) continue;
                ComposedPlan plan;
                if (roads)
                {
                    plan = CityChunkPlans.EnsureRoads(_layout, cp);
                    if (plan == null || plan.Layers.Count == 0 || plan.Layers[0].Nets.Count == 0)
                    {
                        _stageFailed += planned;
                        continue;
                    }
                    ResolveChunkJoins(cp, plan);
                }
                else
                {
                    plan = CityChunkPlans.EnsureZoning(_layout, cp);
                    if (plan == null || plan.Layers.Count == 0 || plan.Layers[0].Zoning.Count == 0)
                    {
                        _stageSkipped += planned;
                        continue;
                    }
                }
                if (!TryStartChunkPlan(cp, plan, roads))
                {
                    _stageFailed += planned;
                    continue;
                }
                _progress.UpdateFraction(0);
                return;
            }

            var stg = _progress.Stages[_activeStageIndex];
            Mod.Log.Info($"Placemaker city: element '{_activeStageId}' done — built {_stageBuilt}/{stg.Planned}, failed {_stageFailed}, skipped {_stageSkipped}, {Math.Max(0, now - _stageStartedAt):F2} s");
            _progress.StageDone(_activeStageIndex, _stageBuilt, _stageFailed, _stageSkipped);
            _activeStageId = "";
            _activeStageIndex = -1;
            _chunkIndexRunning = -1;
            _chunkRunActive = false;
            Touch();
        }

        private void AdvanceSpawnStage(double now)
        {
            _spawnWaitFrames++;
            bool busy = CityUtilitySpawnSystem.BusyForChunk(_spawnKey);
            if (busy && _spawnWaitFrames < SpawnTimeoutFrames) return;
            int planned = _progress.Stages[_activeStageIndex].Planned;
            int built = math.clamp(CountSpawned(_spawnTargets), 0, planned);
            int failed = Math.Max(0, planned - built);
            if (built < planned)
                Mod.Log.Warn($"Placemaker city: element '{_activeStageId}' — {built}/{planned} building(s) appeared after {_spawnWaitFrames} frame(s) ({failed} missing)");
            else
                Mod.Log.Info($"Placemaker city: element '{_activeStageId}' done — {built}/{planned} building(s) appeared, {Math.Max(0, now - _stageStartedAt):F2} s");
            _progress.StageDone(_activeStageIndex, built, failed, 0);
            _activeStageId = "";
            _activeStageIndex = -1;
            _spawnTargets = null;
            Touch();
        }

        private int CountSpawned(List<SpawnTarget> targets)
        {
            if (targets == null || targets.Count == 0) return 0;
            try
            {
                using var q = EntityManager.CreateEntityQuery(
                    ComponentType.ReadOnly<global::Game.Buildings.Building>(),
                    ComponentType.ReadOnly<PrefabRef>(),
                    ComponentType.ReadOnly<global::Game.Objects.Transform>(),
                    ComponentType.Exclude<Deleted>(), ComponentType.Exclude<Temp>());
                using var arr = q.ToEntityArray(Allocator.Temp);
                var live = new List<(Entity prefab, float2 pos)>(arr.Length);
                for (int i = 0; i < arr.Length; i++)
                {
                    var e = arr[i];
                    var prefab = EntityManager.GetComponentData<PrefabRef>(e).m_Prefab;
                    var tr = EntityManager.GetComponentData<global::Game.Objects.Transform>(e);
                    live.Add((prefab, new float2(tr.m_Position.x, tr.m_Position.z)));
                }
                int built = 0;
                foreach (var t in targets)
                {
                    if (t.Prefab == Entity.Null) continue;
                    int hit = -1;
                    float2 expect = new float2(t.Position.x, t.Position.z);
                    for (int i = 0; i < live.Count; i++)
                    {
                        if (live[i].prefab != t.Prefab) continue;
                        if (math.distance(live[i].pos, expect) <= 12f) { hit = i; break; }
                    }
                    if (hit >= 0) { built++; live.RemoveAt(hit); }
                }
                return built;
            }
            catch (Exception e)
            {
                Mod.Log.Warn("Placemaker city: spawned building scan failed: " + e.Message);
                return 0;
            }
        }

        private void FinishBuild(string outcome)
        {
            RestoreSimulation();
            _cancelPending = false;
            _chunkRunActive = false;
            _chunkIndexRunning = -1;
            _activeStageId = "";
            _activeStageIndex = -1;
            _spawnTargets = null;
            var p = _progress;
            if (p != null)
            {
                var parts = new List<string>();
                foreach (var s in p.Stages)
                {
                    if (s.Planned <= 0) continue;
                    var one = $"{s.Id} {s.Built}/{s.Planned}";
                    if (s.Failed > 0) one += $" ({s.Failed} failed)";
                    if (s.Skipped > 0) one += $" ({s.Skipped} skipped)";
                    parts.Add(one);
                }
                Mod.Log.Info($"Placemaker city: build {outcome} — total {p.Total}, built {p.Done}, failed {p.Failed}, skipped {p.Skipped}, remaining {p.Remaining}, {p.Percent * 100:F0}%, elapsed {p.ElapsedSeconds:F1} s; {string.Join("; ", parts)}");
                if (outcome == "done")
                    Mod.Log.Info("Placemaker city: build finished — every built item is an ordinary city entity; the job keeps no runtime world state");
            }
            Touch();
        }

        private int ResolveChunkJoins(CityChunkPlan cp, ComposedPlan plan)
        {
            if (plan?.Layers == null || plan.Layers.Count == 0 || cp == null) return 0;
            var nets = plan.Layers[0].Nets;
            if (nets == null || nets.Count == 0) return 0;
            List<CitySiteNet> live = null;
            int joins = 0;
            float2 pad = new float2(6f);
            int nk = 0;
            foreach (var e in cp.Edges)
            {
                if (nk >= nets.Count) break;
                int count = e.TunnelProfile != null && e.TunnelProfile.Length > 0 ? e.TunnelProfile.Length : 1;
                for (int p = 0; p < count && nk < nets.Count; p++, nk++)
                {
                    var net = nets[nk];
                    if (p == 0 && net.StartAttach < 0 && e.StartNode >= 0)
                    {
                        if (live == null) live = _citySite.QueryNets(cp.Min - pad, cp.Max + pad, 6000);
                        long hit = NearestRoad(live, net.A.xz, 2.5f);
                        if (hit >= 0) { net.StartAttach = hit; joins++; }
                    }
                    if (p == count - 1 && net.EndAttach < 0 && e.EndNode >= 0)
                    {
                        if (live == null) live = _citySite.QueryNets(cp.Min - pad, cp.Max + pad, 6000);
                        long hit = NearestRoad(live, net.D.xz, 2.5f);
                        if (hit >= 0) { net.EndAttach = hit; joins++; }
                    }
                }
            }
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

        private struct ZoneBlockIterator : INativeQuadTreeIterator<Entity, Bounds2>
        {
            public Bounds2 Bounds;
            public NativeList<Entity> Results;
            public bool Intersect(Bounds2 bounds) => MathUtils.Intersect(bounds, Bounds);
            public void Iterate(Bounds2 bounds, Entity e)
            {
                if (MathUtils.Intersect(bounds, Bounds)) Results.Add(e);
            }
        }

        private int CountZonedCells(CityChunkPlan cp)
        {
            try
            {
                var plan = cp?.Zoning;
                var layers = plan?.Layers;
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
                    var it = new ZoneBlockIterator { Bounds = new Bounds2(min - 8f, max + 8f), Results = results };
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
    }
}
