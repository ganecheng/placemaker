// Placemaker — City mode (V1): the director that runs one city job (GPL-3.0).
//
// A job = a CityJob (V1 demo: one 600 m tile -> 4 blocks, each built with the existing roads
// recipe). The director:
//   * switches the sandbox on (all unlocked, unlimited money, all map tiles; docs/CITY-RESEARCH.md §2);
//   * pauses the simulation and remembers the previous speed (restored on done / cancel / failure);
//   * plans each block on the PreviewWorker (Composer), counts its items (PlanWork.Flatten);
//   * builds the blocks one at a time through the existing BuildService, isolating failures;
//   * keeps CityProgress (Core) current and logs a heartbeat + per-block times in Placemaker.log.
//
// Phase: UIUpdate before PlacemakerUISystem — runs every frame, also while the simulation is paused.

using System;
using System.Collections.Generic;
using Colossal.Serialization.Entities;
using Game;
using Game.City;
using Game.Prefabs;
using Game.Rendering;
using Game.Simulation;
using Placemaker.Core;
using Placemaker.Core.Build;
using Placemaker.Core.City;
using Placemaker.Core.Tool;
using Placemaker.Game.Build;
using Placemaker.Game.Preview;
using Placemaker.Game.Tool;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine.Scripting;

namespace Placemaker.Game.City
{
    public sealed partial class CityDirectorSystem : GameSystemBase, ICityService
    {
        private const double HeartbeatSeconds = 1.0;
        private const double PlanTimeoutSeconds = 12.0;
        private const float MapHalfExtent = 7168f;   // 14 336 m map: -7168 .. +7168 (docs/CITY-RESEARCH.md §6)

        private CityConfigurationSystem _cityConfig;
        private global::Game.Prefabs.UnlockAllSystem _unlockAll;
        private CitySystem _citySystem;
        private MapTilePurchaseSystem _mapTilePurchase;
        private SimulationSystem _sim;
        private PlacemakerToolSystem _tool;
        private SiteCapture _site;
        private PreviewWorker _worker;

        private bool _view;
        private CityJob _job;
        private CityProgress _progress;
        private int _version;

        // planning
        private readonly Dictionary<int, ComposedPlan> _plans = new Dictionary<int, ComposedPlan>();
        private readonly Dictionary<int, Recipe> _recipes = new Dictionary<int, Recipe>();
        private readonly Dictionary<int, AreaShape> _shapes = new Dictionary<int, AreaShape>();
        private readonly Dictionary<int, int> _planItems = new Dictionary<int, int>();
        private int _nextPlanIndex;
        private int _planningIndex = -1;
        private int _planRevision;
        private double _planStartedAt;
        private double _lastPlanMs;
        private bool _planBusy;

        // building
        private int _buildIndex = -1;
        private bool _buildActive;
        private double _blockStartedAt;
        private bool _cancelPending;

        // simulation speed
        private float _savedSpeed;
        private bool _paused;

        private double _heartbeatAt;
        private double _lastFrameAt;

        // ───────────────────────── ICityService ─────────────────────────

        public bool ViewOpen => _view;
        public bool Busy => _progress != null && _progress.Active;
        public int Version => _version;

        public string StateJson()
        {
            try
            {
                return CityUi.State(_progress, _view,
                    _cityConfig != null && _cityConfig.unlockAll,
                    _cityConfig != null && _cityConfig.unlimitedMoney,
                    _cityConfig != null && _cityConfig.unlockMapTiles,
                    UiModels.Protocol).ToString();
            }
            catch (Exception e)
            {
                Mod.Log.Warn("Placemaker city: state JSON failed: " + e.Message);
                return "{\"protocol\":" + UiModels.Protocol + ",\"view\":" + (_view ? "true" : "false") + ",\"stage\":\"idle\",\"total\":0,\"done\":0,\"failed\":0,\"remaining\":0,\"percent\":0,\"blocks\":[],\"categories\":[]}";
            }
        }

        public void SetView(bool open)
        {
            if (_view == open) return;
            _view = open;
            Touch();
        }

        public void CancelJob()
        {
            if (!Busy) return;
            if (_cancelPending) return;
            _cancelPending = true;
            Mod.Log.Info($"Placemaker city: cancel requested ({StageName()} done {_progress.Done}/{_progress.Total})");
            if (_progress.Stage == CityJobStage.Preparing)
            {
                try { _worker?.Cancel(); } catch (Exception e) { Mod.Log.Warn("Placemaker city: cancel plan failed: " + e.Message); }
                _planBusy = false;
                _planningIndex = -1;
                _progress.CancelCurrent();
                FinishJob("cancelled");
                return;
            }
            if (_buildActive)
            {
                try { Services.Build?.Cancel(); } catch (Exception e) { Mod.Log.Warn("Placemaker city: cancel build failed: " + e.Message); }
            }
            else
            {
                // between blocks: nothing is running, finish at once
                _progress.CancelCurrent();
                FinishJob("cancelled");
            }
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
            _tool = World.GetOrCreateSystemManaged<PlacemakerToolSystem>();
            _site = new SiteCapture(EntityManager, World);
            _worker = new PreviewWorker { TimeoutSeconds = PlanTimeoutSeconds };
            Services.City = this;
        }

        [Preserve]
        protected override void OnDestroy()
        {
            try { _worker?.Dispose(); } catch (Exception) { }
            if (ReferenceEquals(Services.City, this)) Services.City = null;
            base.OnDestroy();
        }

        protected override void OnGamePreload(Purpose purpose, GameMode mode)
        {
            base.OnGamePreload(purpose, mode);
            // The world is being replaced: forget the job, do not touch the simulation / tool systems.
            try { _worker?.Cancel(); } catch (Exception) { }
            _job = null;
            _progress = null;
            _plans.Clear(); _recipes.Clear(); _shapes.Clear(); _planItems.Clear();
            _planBusy = false; _planningIndex = -1; _nextPlanIndex = 0;
            _buildActive = false; _buildIndex = -1; _cancelPending = false;
            _paused = false;
            _lastFrameAt = 0;
            _version++;
        }

        private void Touch() => _version++;

        // ───────────────────────── start ─────────────────────────

        public bool StartJob()
        {
            if (Busy) return false;
            var job = CityJob.CreateDemo(CityScope.Tile(CameraCenter()));
            _job = job;
            _progress = new CityProgress(job);
            _progress.Begin();
            _plans.Clear(); _recipes.Clear(); _shapes.Clear(); _planItems.Clear();
            _nextPlanIndex = 0; _planningIndex = -1; _planBusy = false; _lastPlanMs = 0;
            _buildActive = false; _buildIndex = -1; _cancelPending = false;
            _view = true;
            _version++;

            try { _worker?.Cancel(); } catch (Exception) { }
            if (Services.Build == null)
            {
                AbortJob("Placemaker.City.Error.BuildUnavailable");
                return false;
            }
            if (Services.Assets == null || !Services.Assets.Ready)
            {
                AbortJob("Placemaker.City.Error.CatalogNotReady");
                return false;
            }
            if (RecipeFor(0) == null)
            {
                AbortJob("Placemaker.City.Error.NoRecipe", CityJob.DemoRecipeId);
                return false;
            }

            ApplySandbox();
            PauseSimulation();
            Mod.Log.Info($"Placemaker city: job started — tile 600 m at ({job.Scope.Center.x:F0},{job.Scope.Center.y:F0}), {job.Total} blocks, recipe '{CityJob.DemoRecipeId}', sandbox on, speed {_savedSpeed:F0} -> 0");
            _heartbeatAt = Now() + HeartbeatSeconds;
            return true;
        }

        private void AbortJob(string key, params object[] args)
        {
            _progress?.Abort(key, args);
            _view = true;
            Touch();
            Mod.Log.Warn("Placemaker city: job refused — " + key);
        }

        private static double Now() => UnityEngine.Time.realtimeSinceStartup;

        private float2 CameraCenter()
        {
            float2 c = float2.zero;
            try
            {
                var cams = World.GetExistingSystemManaged<CameraUpdateSystem>();
                var p = cams?.gamePlayController;
                if (p != null)
                {
                    var v = p.pivot;
                    c = new float2(v.x, v.z);
                }
            }
            catch (Exception e) { Mod.Log.Warn("Placemaker city: camera centre failed: " + e.Message); }
            const float limit = MapHalfExtent - CityScope.TileSizeMeters * 0.5f;
            return math.clamp(c, new float2(-limit), new float2(-limit) * -1f);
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
                _cancelPending = false;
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

        // ───────────────────────── frame ─────────────────────────

        [Preserve]
        protected override void OnUpdate()
        {
            double now = Now();
            double dt = _lastFrameAt > 0 ? now - _lastFrameAt : 0.0;
            _lastFrameAt = now;
            if (_progress == null) return;
            try
            {
                if (_progress.Active && dt > 0) _progress.Tick(dt);
                if (_progress.Stage == CityJobStage.Preparing) AdvancePreparing(now);
                else if (_progress.Stage == CityJobStage.Building) AdvanceBuilding(now);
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
                    _worker?.Cancel();
                    if (_buildActive) Services.Build?.Cancel();
                    _progress?.Abort("Placemaker.City.Error.Internal");
                    FinishJob("failed");
                }
                catch (Exception) { }
            }
        }

        private string StageName()
        {
            if (_progress == null) return "idle";
            return CityUi.StageId(_progress.Stage);
        }

        private void LogHeartbeat()
        {
            if (_progress == null) return;
            var p = _progress;
            var c = p.Categories.Count > 0 ? p.Categories[0] : null;
            string cat = c != null ? $" {c.Id} {c.Built}/{c.Planned}(-{c.Skipped})" : "";
            var eta = p.EtaSeconds;
            string cur = p.CurrentIndex >= 0 ? $" block {p.CurrentId}({p.CurrentIndex + 1}/{p.Total}) {p.CurrentFraction * 100:F0}%" : "";
            Mod.Log.Info($"Placemaker city: heartbeat stage={StageName()} done {p.Done}/{p.Total} failed {p.Failed} remaining {p.Remaining} {p.Percent * 100:F0}%{cur}{cat} elapsed {p.ElapsedSeconds:F1}s" + (eta.HasValue ? $" eta {eta.Value:F1}s" : ""));
        }

        // ───────────────────────── preparing ─────────────────────────

        private Recipe RecipeFor(int index)
        {
            if (_job == null || index < 0 || index >= _job.Total) return null;
            try
            {
                var store = _tool?.Recipes;
                if (store == null) return null;
                if (store.Entries.Count == 0) _tool.ReloadRecipes();
                var spec = _job.Blocks[index];
                uint seed = (uint)(9176 + spec.Index * 7919);
                return store.Instantiate(spec.RecipeId, seed);
            }
            catch (Exception e)
            {
                Mod.Log.Warn("Placemaker city: recipe failed: " + e.Message);
                return null;
            }
        }

        private AreaShape ShapeFor(CityBlockSpec b)
        {
            float2 min = b.Min, max = b.Max;
            var pts = new[]
            {
                new float2(min.x, min.y), new float2(max.x, min.y), new float2(max.x, max.y), new float2(min.x, max.y),
            };
            var ring = new float3[4];
            for (int i = 0; i < 4; i++) ring[i] = new float3(pts[i].x, _site.SampleHeight(pts[i]), pts[i].y);
            return new AreaShape { Ring = ring, Source = AreaSource.Drawn };
        }

        private void AdvancePreparing(double now)
        {
            // 1. a finished plan?
            if (_planningIndex >= 0)
            {
                var r = _worker.Pump();
                if (r != null && r.Revision == _planRevision)
                {
                    _planBusy = false;
                    int idx = _planningIndex;
                    _planningIndex = -1;
                    _lastPlanMs = r.Milliseconds;
                    var block = _job.Blocks[idx];
                    if (r.FailureKey != null || r.Plan == null || r.Plan.HasErrors)
                    {
                        string key = r.FailureKey ?? "Placemaker.Issue.PlanFailed";
                        object[] args = null;
                        if (r.Plan != null)
                        {
                            foreach (var issue in r.Plan.Issues)
                            {
                                if (issue != null && issue.Severity == IssueSeverity.Error && !string.IsNullOrEmpty(issue.Key)) { key = issue.Key; args = issue.Args; break; }
                            }
                        }
                        _progress.PlanFailed(idx, key, args);
                        Mod.Log.Warn($"Placemaker city: block {block.Id} plan failed ({key}) in {r.Milliseconds:F0} ms");
                        Touch();
                    }
                    else
                    {
                        try { Services.Assets?.ResolveAutomatic(r.Plan); } catch (Exception e) { Mod.Log.Warn("Placemaker city: resolve assets: " + e.Message); }
                        int items = 0;
                        try { items = PlanWork.Flatten(r.Plan, null).DefinitionCount; } catch (Exception e) { Mod.Log.Warn("Placemaker city: item count: " + e.Message); }
                        _plans[idx] = r.Plan;
                        _planItems[idx] = items;
                        _progress.PlanDone(idx, items);
                        Mod.Log.Info($"Placemaker city: block {block.Id} planned — {items} items in {r.Milliseconds:F0} ms ({idx + 1}/{_job.Total})");
                        Touch();
                    }
                }
                else if (_planBusy)
                {
                    // coarse estimate for the panel's current-block progress
                    double exp = _lastPlanMs > 5 ? _lastPlanMs : 120.0;
                    _progress.UpdatePlanFraction(_planningIndex, Math.Min(0.95, (now - _planStartedAt) * 1000.0 / exp * 0.9));
                    return;
                }
                else return;
            }

            // 2. next block to plan?
            if (_nextPlanIndex < _job.Total)
            {
                int idx = _nextPlanIndex++;
                var block = _job.Blocks[idx];
                var recipe = RecipeFor(idx);
                if (recipe == null)
                {
                    _progress.BeginPlan(idx);
                    _progress.PlanFailed(idx, "Placemaker.City.Error.NoRecipe", new object[] { block.RecipeId });
                    Mod.Log.Warn($"Placemaker city: block {block.Id} has no recipe '{block.RecipeId}'");
                    Touch();
                    return;
                }
                AreaShape shape = ShapeFor(block);
                SiteContext site;
                try { _site.Assets(); site = _site.Capture(shape); }
                catch (Exception e)
                {
                    Mod.Log.Warn("Placemaker city: site capture failed: " + e.Message);
                    site = new SiteContext();
                }
                _recipes[idx] = recipe;
                _shapes[idx] = shape;
                _progress.BeginPlan(idx);
                _planRevision++;
                _planningIndex = idx;
                _planBusy = true;
                _planStartedAt = now;
                try { _worker.Request(_planRevision, recipe, shape, site); }
                catch (Exception e)
                {
                    Mod.Log.Warn("Placemaker city: plan request failed: " + e.Message);
                    _planBusy = false; _planningIndex = -1;
                    _progress.PlanFailed(idx, "Placemaker.Issue.PlanFailed", new object[] { e.GetType().Name });
                }
                Touch();
                return;
            }

            // 3. preparing finished: build the blocks that planned cleanly
            bool anyReady = false;
            for (int i = 0; i < _progress.Blocks.Count; i++) if (_progress.Blocks[i].Phase == CityBlockPhase.Ready) { anyReady = true; break; }
            if (!anyReady)
            {
                _progress.Finish();
                FinishJob(_progress.Stage == CityJobStage.Failed ? "failed" : "done");
                return;
            }
            if (_cancelPending) { _progress.CancelCurrent(); FinishJob("cancelled"); return; }
            _progress.BeginBuild(NextReadyBlock(-1));
            if (_progress.CurrentIndex >= 0) StartBuild(_progress.CurrentIndex);
        }

        // ───────────────────────── building ─────────────────────────

        private int NextReadyBlock(int after)
        {
            if (_progress == null) return -1;
            for (int i = after + 1; i < _progress.Blocks.Count; i++)
                if (_progress.Blocks[i].Phase == CityBlockPhase.Ready) return i;
            return -1;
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
                        CompleteBlock(_buildIndex, st, now);
                        _progress.CancelCurrent();
                        FinishJob("cancelled");
                    }
                    else if (st.Phase == BuildPhase.Failed)
                    {
                        FailBlock(_buildIndex, st.MessageKey, st.MessageArgs, now);
                        _progress.CancelCurrent();
                        FinishJob("cancelled");
                    }
                    else if (st.Phase == BuildPhase.Cancelled || st.Phase == BuildPhase.Idle)
                    {
                        try { Services.Build.Acknowledge(); } catch (Exception) { }
                        _buildActive = false; _buildIndex = -1;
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
                        CompleteBlock(_buildIndex, st, now);
                        break;
                    case BuildPhase.Failed:
                        FailBlock(_buildIndex, st.MessageKey, st.MessageArgs, now);
                        break;
                    case BuildPhase.Cancelled:
                        try { Services.Build.Acknowledge(); } catch (Exception) { }
                        _progress.BlockFailed(_buildIndex, "Placemaker.Build.Cancelled", null, Math.Max(0, now - _blockStartedAt));
                        _buildActive = false; _buildIndex = -1;
                        Touch();
                        break;
                    case BuildPhase.Idle:
                        FailBlock(_buildIndex, "Placemaker.City.Error.BuildInterrupted", null, now);
                        break;
                    default:
                        _progress.UpdateBuildFraction(st.Progress);
                        break;
                }
            }

            if (_buildActive || _progress.Finished) return;

            int next = NextReadyBlock(_buildIndex);
            if (next < 0)
            {
                _progress.Finish();
                FinishJob(_progress.Stage == CityJobStage.Failed ? "failed" : "done");
                return;
            }
            _progress.BeginBuild(next);
            StartBuild(next);
        }

        private void StartBuild(int idx)
        {
            var block = _job.Blocks[idx];
            var plan = _plans[idx];
            var recipe = _recipes[idx];
            var shape = _shapes[idx];
            BuildRequest request = new BuildRequest
            {
                Plan = plan,
                Recipe = recipe?.Clone(),
                Area = shape,
                ReplaceGroup = 0,
            };
            bool started = false;
            try { started = Services.Build.Start(request); }
            catch (Exception e) { Mod.Log.Error(e, "Placemaker city: build start failed"); }
            if (!started)
            {
                var st = Services.Build.Status;
                string key = string.IsNullOrEmpty(st.MessageKey) ? "Placemaker.City.Error.BuildRefused" : st.MessageKey;
                _progress.BlockFailed(idx, key, st.MessageArgs, 0);
                _buildActive = false; _buildIndex = -1;
                Mod.Log.Warn($"Placemaker city: block {block.Id} build refused ({key})");
                Touch();
                return;
            }
            _buildIndex = idx;
            _buildActive = true;
            _blockStartedAt = Now();
            Mod.Log.Info($"Placemaker city: building block {block.Id} ({_progress.Done + _progress.Failed + 1}/{_job.Total}) — {_planItems[idx]} items planned");
            Touch();
        }

        private void CompleteBlock(int idx, BuildStatus st, double now)
        {
            double sec = Math.Max(0, now - _blockStartedAt);
            int planned = _planItems.ContainsKey(idx) ? _planItems[idx] : 0;
            int built = st.Audit != null ? st.Audit.Built : planned;
            if (built < 0) built = 0;
            if (built > planned) built = planned;
            _progress.BlockDone(idx, st.GroupId, built, sec);
            try { Services.Build.Acknowledge(); } catch (Exception) { }
            _buildActive = false; _buildIndex = -1;
            var block = _job.Blocks[idx];
            Mod.Log.Info($"Placemaker city: block {block.Id} built — group {st.GroupId}, items {built}/{planned}, {sec:F2} s; done {_progress.Done}/{_progress.Total}");
            Touch();
        }

        private void FailBlock(int idx, string key, object[] args, double now)
        {
            double sec = Math.Max(0, now - _blockStartedAt);
            if (string.IsNullOrEmpty(key)) key = "Placemaker.Build.Failed";
            _progress.BlockFailed(idx, key, args, sec);
            try { Services.Build.Acknowledge(); } catch (Exception) { }
            _buildActive = false; _buildIndex = -1;
            var block = _job.Blocks[idx];
            Mod.Log.Warn($"Placemaker city: block {block.Id} FAILED ({key}) after {sec:F2} s — continuing with the next block; failed {_progress.Failed}/{_progress.Total}");
            Touch();
        }

        private void FinishJob(string how)
        {
            RestoreSimulation();
            var p = _progress;
            if (p != null)
            {
                Mod.Log.Info($"Placemaker city: job {how} — done {p.Done}/{p.Total}, failed {p.Failed}, remaining {p.Remaining}, elapsed {p.ElapsedSeconds:F1} s" +
                    (p.Categories.Count > 0 && p.Categories[0] != null ? $", {p.Categories[0].Id} built {p.Categories[0].Built}/{p.Categories[0].Planned}, skipped {p.Categories[0].Skipped}" : ""));
            }
            _cancelPending = false;
            _planBusy = false;
            _planningIndex = -1;
            Touch();
        }
    }
}
