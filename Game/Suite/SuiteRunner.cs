// Game runner: boot → main menu → window at the shot size → new game on a vanilla map → the readable, deterministic
// look (SuiteLook) → the set is read, checked against the schema and the grid sized for it → fixture (heightmap, road
// grid, zoning, plops, pre-grow only when a scenario wants grown housing) → exposure and noise-floor calibration →
// pinned Placemaker settings → every scenario's steps on its own block, with its pictures → summary.json / summary.md /
// contact.html → the queue (optional) → the game's own clean quit. It does what the steps say and takes the pictures;
// it judges nothing (the logs are the evidence). If the game is closed early, the quit hook writes what is known,
// marked incomplete. A MonoBehaviour with coroutines; exists only when SuiteGate opened (command-line token + armed
// run.json).

using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Colossal.IO.AssetDatabase;
using Colossal.Logging;
using Colossal.Serialization.Entities;
using Game;
using Game.City;
using Game.Common;
using Game.SceneFlow;
using Game.Simulation;
using Game.Tools;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Placemaker.Core;
using Placemaker.Core.Suite;
using Placemaker.Core.Tool;
using Placemaker.Game.Tool;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine;

namespace Placemaker.Game.Suite
{
    public sealed partial class SuiteRunner : MonoBehaviour
    {
        private SuiteRunConfig _cfg;
        private string _out, _shots, _results;
        private string _phase = "boot", _scenario = "";
        private int _index, _total;
        private DateTime _processStart;
        private float _lastBeat = -10f;
        private bool _started;
        private readonly JObject _timeline = new JObject();
        private readonly JObject _summary = new JObject();
        private readonly List<ScenarioState> _states = new List<ScenarioState>();
        private StreamWriter _log;
        private SuiteLook _look;
        private SuiteSchema Schema;
        private bool _pregrown;

        // frame times: each frame is charged to the step that was running when it started, minus the suite's own work
        private readonly List<(float Ms, float Suite, int Frame)> _window = new List<(float, float, int)>(4096);
        private bool _windowOpen, _openAtFrameStart, _tracing;
        private float _lastFrameMs, _worstRecentMs, _worstRecentAt;
        private float _suiteMsThisFrame;
        private string _windowStep = "";

        // errors (UnityLogger events can come from worker threads)
        private readonly object _errLock = new object();
        private int _errors, _exceptions, _otherErrors;
        private readonly List<string> _errorLines = new List<string>();
        private readonly List<string> _otherLines = new List<string>();

        /// <summary>Errors are Placemaker's when its log, message or stack names it; every other error is counted too.</summary>
        private static bool Ours(ILog log, string message, Exception e) =>
            (log?.name ?? "").IndexOf("Placemaker", StringComparison.OrdinalIgnoreCase) >= 0
            || (message ?? "").IndexOf("Placemaker", StringComparison.OrdinalIgnoreCase) >= 0
            || (e?.StackTrace ?? "").IndexOf("Placemaker", StringComparison.Ordinal) >= 0;

        /// <summary>Known noise of a clean profile that no scenario causes.</summary>
        private static bool Whitelisted(string line) =>
            line.IndexOf("ModsSettings", StringComparison.OrdinalIgnoreCase) >= 0 && line.IndexOf("C2VM", StringComparison.OrdinalIgnoreCase) >= 0;

        private World _world;
        private PlacemakerToolSystem _tool;
        private SuiteFixture _fixture;
        private SuiteLookup _lookup;

        // ───────────── lifecycle ─────────────

        private void Start()
        {
            _cfg = SuiteGate.Config;
            _out = _cfg.outDir;
            _shots = Path.Combine(_out, "shots");
            _results = Path.Combine(_out, "scenarios");
            Directory.CreateDirectory(_shots);
            Directory.CreateDirectory(_results);
            try { _log = new StreamWriter(Path.Combine(_out, "suite.log"), true) { AutoFlush = true }; } catch (Exception) { }
            try { _processStart = System.Diagnostics.Process.GetCurrentProcess().StartTime.ToUniversalTime(); } catch (Exception) { _processStart = DateTime.UtcNow; }
            _timeline["processStartUtc"] = _processStart.ToString("o");
            _timeline["runnerStartSec"] = Since();
            UnityLogger.OnErrorOrHigher += OnLogError;
            UnityLogger.OnException += OnLogException;
            Application.wantsToQuit += OnWantsToQuit;
            Application.quitting += OnQuitting;
            Schema = SuiteSchema.Load(_cfg.schemaFile);
            if (Schema.LoadError != null) Say("schema: " + Schema.LoadError);
            OwnDllHash();   // read at boot: the file the game loaded
            Say($"runner up: run {_cfg.runId}, set {_cfg.set}, git {_cfg.git}, assembly {AssemblyVersion()}, dll {OwnDllHash()}");
        }

        private void OnDestroy()
        {
            UnityLogger.OnErrorOrHigher -= OnLogError;
            UnityLogger.OnException -= OnLogException;
            Application.wantsToQuit -= OnWantsToQuit;
            Application.quitting -= OnQuitting;
            try { _log?.Dispose(); } catch (Exception) { }
        }

        private bool OnWantsToQuit()
        {
            if (_phase != "quit")
            {
                string fg = "";
                try { fg = System.Diagnostics.Process.GetCurrentProcess().MainWindowTitle; } catch (Exception) { }
                Say($"QUIT REQUESTED FROM OUTSIDE the suite in phase {_phase} (scenario '{_scenario}'), window '{fg}': {Environment.StackTrace.Replace("\n", " | ")}");
            }
            return true;
        }

        /// <summary>The game is going away: if the suite did not ask for it, record what is known as an incomplete run.</summary>
        private void OnQuitting()
        {
            if (_phase == "quit") return;
            try
            {
                _summary["aborted"] = new JObject { ["phase"] = _phase, ["scenario"] = _scenario, ["utc"] = DateTime.UtcNow.ToString("o"), ["why"] = "the game quit without the suite asking (window closed, Alt+F4, crash handler)" };
                foreach (var st in _states)
                {
                    if ((string)st.Result["status"] == "running") st.Result["status"] = "incomplete";
                    WriteScenario(st, st.FileIndex);
                }
                _phase = "aborted";
                WriteSummary();
                Beat();
            }
            catch (Exception) { }
        }

        private void OnLogError(ILog log, Level level, string message, Exception e, UnityEngine.Object context)
        {
            lock (_errLock)
            {
                string line = $"[{_scenario}] {log?.name}: {Trim(message)}{(e != null ? " | " + e.GetType().Name + ": " + Trim(e.Message) : "")}";
                if (Ours(log, message, e)) { _errors++; if (_errorLines.Count < 400) _errorLines.Add(line); }
                else if (!Whitelisted(line)) { _otherErrors++; if (_otherLines.Count < 400) _otherLines.Add(line); }
            }
        }

        private void OnLogException(Exception e, UnityEngine.Object context)
        {
            lock (_errLock)
            {
                string line = $"[{_scenario}] EXCEPTION {e?.GetType().Name}: {Trim(e?.Message)} @ {Trim((e?.StackTrace ?? "").Split('\n').FirstOrDefault())}";
                if (Ours(null, null, e)) { _exceptions++; if (_errorLines.Count < 400) _errorLines.Add(line); }
                else if (!Whitelisted(line)) { _otherErrors++; if (_otherLines.Count < 400) _otherLines.Add(line); }
            }
        }

        private static string Trim(string s) => s == null ? "" : s.Length > 300 ? s.Substring(0, 300) : s.Replace("\n", " | ");

        private void Update()
        {
            float ms = Time.unscaledDeltaTime * 1000f;   // the frame that just ended
            _lastFrameMs = ms;
            // the suite work done in the coroutines of the frame that just ended belongs to that frame
            float overhead = _suiteMsThisFrame;
            _suiteMsThisFrame = 0f;
            if (_openAtFrameStart) _window.Add((ms, overhead, Time.frameCount - 1));
            _openAtFrameStart = _windowOpen;
            if (_tracing) Say($"frame {Time.frameCount} {ms:F1} ms sim {_world?.GetExistingSystemManaged<SimulationSystem>()?.frameIndex}");
            if (ms > _worstRecentMs || Time.realtimeSinceStartup - _worstRecentAt > 10f) { _worstRecentMs = ms; _worstRecentAt = Time.realtimeSinceStartup; }
            if (!_started && GameManager.instance != null)
            {
                _started = true;
                StartCoroutine(Guard(Main(), e => Fatal("main", e)));
            }
            if (Time.realtimeSinceStartup - _lastBeat >= 2f) { _lastBeat = Time.realtimeSinceStartup; Beat(); }
        }

        private float Since() => (float)Math.Round((DateTime.UtcNow - _processStart).TotalSeconds, 1);

        private void Mark(string key) { _timeline[key] = Since(); Say($"timeline {key} = {_timeline[key]} s"); }

        private void Say(string s)
        {
            Mod.Log.Info("Placemaker suite: " + s);
            try { _log?.WriteLine($"{DateTime.UtcNow:HH:mm:ss.fff} [{_phase}/{_scenario}] {s}"); } catch (Exception) { }
        }

        /// <summary>heartbeat.json, written whole (temp file, then swapped) so a reader never sees half of it.</summary>
        private void Beat()
        {
            try
            {
                int err, exc;
                lock (_errLock) { err = _errors; exc = _exceptions; }
                var o = new JObject
                {
                    ["runId"] = _cfg.runId, ["pid"] = System.Diagnostics.Process.GetCurrentProcess().Id, ["phase"] = _phase, ["scenario"] = _scenario, ["index"] = _index, ["total"] = _total,
                    ["utc"] = DateTime.UtcNow.ToString("o"), ["sinceStart"] = Since(), ["frame"] = Time.frameCount,
                    ["frameMs"] = Math.Round(_lastFrameMs, 1), ["worstFrameMs10s"] = Math.Round(_worstRecentMs, 1), ["errors"] = err, ["exceptions"] = exc, ["otherErrors"] = _otherErrors,
                    ["gameMode"] = GameManager.instance != null ? GameManager.instance.gameMode.ToString() : "",
                };
                AtomicWrite(Path.Combine(_out, "heartbeat.json"), o.ToString(Formatting.None));
            }
            catch (Exception) { }
        }

        private static void AtomicWrite(string path, string text)
        {
            string tmp = path + ".tmp";
            File.WriteAllText(tmp, text);
            if (File.Exists(path)) File.Replace(tmp, path, null);
            else File.Move(tmp, path);
        }

        private static string AssemblyVersion()
        {
            try
            {
                var a = typeof(SuiteRunner).Assembly;
                var info = (System.Reflection.AssemblyInformationalVersionAttribute)Attribute.GetCustomAttribute(a, typeof(System.Reflection.AssemblyInformationalVersionAttribute));
                return info?.InformationalVersion ?? a.GetName().Version.ToString();
            }
            catch (Exception) { return "?"; }
        }

        private static string _dllHash;

        /// <summary>The Placemaker.dll the game loaded at boot (Mods/Placemaker; the assembly itself has no file location in CS2).</summary>
        private static string DllPath()
        {
            string loc = typeof(SuiteRunner).Assembly.Location;
            if (!string.IsNullOrEmpty(loc) && File.Exists(loc)) return loc;
            return Path.Combine(Colossal.PSI.Environment.EnvPath.kUserDataPath, "Mods", "Placemaker", "Placemaker.dll");
        }

        /// <summary>First 8 hex digits of the SHA-256 of the Placemaker.dll this game loaded.</summary>
        private static string OwnDllHash()
        {
            if (_dllHash != null) return _dllHash;
            try
            {
                using (var sha = System.Security.Cryptography.SHA256.Create())
                using (var f = File.OpenRead(DllPath()))
                    _dllHash = BitConverter.ToString(sha.ComputeHash(f)).Replace("-", "").Substring(0, 8).ToLowerInvariant();
            }
            catch (Exception) { _dllHash = "?"; }
            return _dllHash;
        }

        // ───────────── coroutine helpers ─────────────

        /// <summary>Runs a coroutine tree (nested IEnumerators), turning an exception into onError instead of a dead coroutine.</summary>
        private IEnumerator Guard(IEnumerator root, Action<Exception> onError)
        {
            var stack = new Stack<IEnumerator>();
            stack.Push(root);
            while (stack.Count > 0)
            {
                var top = stack.Peek();
                bool moved;
                object current = null;
                try
                {
                    moved = top.MoveNext();
                    if (moved) current = top.Current;
                }
                catch (Exception e)
                {
                    onError(e);
                    yield break;
                }
                if (!moved) { stack.Pop(); continue; }
                if (current is IEnumerator nested) { stack.Push(nested); continue; }
                yield return current;
            }
        }

        private static IEnumerator Frames(int n)
        {
            for (int i = 0; i < n; i++) yield return null;
        }

        private static IEnumerator Seconds(float s)
        {
            float until = Time.realtimeSinceStartup + s;
            while (Time.realtimeSinceStartup < until) yield return null;
        }

        private bool _timedOut;

        private IEnumerator Until(Func<bool> cond, float timeout, string what)
        {
            _timedOut = false;
            float until = Time.realtimeSinceStartup + timeout;
            while (true)
            {
                bool ok;
                try { ok = cond(); } catch (Exception) { ok = false; }
                if (ok) yield break;
                if (Time.realtimeSinceStartup > until)
                {
                    _timedOut = true;
                    Say($"timeout after {timeout:F0} s waiting for {what}");
                    yield break;
                }
                yield return null;
            }
        }

        private void OpenWindow(int step = -1, string what = "")
        {
            _window.Clear();
            _windowOpen = true;
            _windowStep = step + ":" + what;
        }

        /// <summary>Frame stats of the step: each frame minus the suite's own synchronous work (captures) in it.</summary>
        private JObject CloseWindow()
        {
            _windowOpen = false;
            var net = _window.Select(f => math.max(0f, f.Ms - f.Suite)).ToList();
            var (max, p95, n) = SuiteStats.FrameStats(net);
            int over250 = net.Count(f => f > 250f), over1000 = net.Count(f => f > 1000f);
            int maxFrame = -1;
            float maxSuite = 0f;
            for (int i = 0; i < _window.Count; i++) if (net[i] >= max - 1e-3f) { maxFrame = _window[i].Frame; maxSuite = _window[i].Suite; break; }
            var top = new JArray(_window.Select((f, i) => (f, net[i])).OrderByDescending(x => x.Item2).Take(3).Select(x => new JArray(x.f.Frame, Math.Round(x.f.Ms, 1), Math.Round(x.f.Suite, 1))));
            return new JObject
            {
                ["frames"] = n, ["maxMs"] = Math.Round(max, 1), ["p95Ms"] = Math.Round(p95, 1), ["over250"] = over250, ["over1000"] = over1000,
                ["maxFrame"] = maxFrame, ["maxSuiteMs"] = Math.Round(maxSuite, 1), ["suiteMsTotal"] = Math.Round(_window.Sum(f => f.Suite)), ["top"] = top,
            };
        }

        private (int Errors, int Exceptions, int Other, int Lines, int OtherLines) ErrorMark()
        {
            lock (_errLock) return (_errors, _exceptions, _otherErrors, _errorLines.Count, _otherLines.Count);
        }

        private JObject ErrorsSince((int Errors, int Exceptions, int Other, int Lines, int OtherLines) mark)
        {
            lock (_errLock)
            {
                var lines = new JArray();
                for (int i = mark.Lines; i < _errorLines.Count && lines.Count < 15; i++) lines.Add(_errorLines[i]);
                for (int i = mark.OtherLines; i < _otherLines.Count && lines.Count < 25; i++) lines.Add("(other) " + _otherLines[i]);
                return new JObject { ["errors"] = _errors - mark.Errors, ["exceptions"] = _exceptions - mark.Exceptions, ["otherErrors"] = _otherErrors - mark.Other, ["lines"] = lines };
            }
        }

        private void Fatal(string where, Exception e)
        {
            Say($"FATAL in {where}: {e}");
            _summary["fatal"] = where + ": " + e.GetType().Name + ": " + e.Message;
            WriteSummary();
            if (_cfg.quit) StartCoroutine(Quit());
        }

        // ───────────── main ─────────────

        private IEnumerator Main()
        {
            _phase = "menu";
            yield return Until(() => GameManager.instance.gameMode == GameMode.MainMenu && !GameManager.instance.isGameLoading, 900f, "main menu");
            Mark("mainMenuSec");
            RecordBuildIdentity();
            try
            {
                var gm = GameManager.instance;
                _summary["commandLine"] = string.Join(" ", (gm.cmdLine ?? new string[0]).Skip(1).Where(a => a.IndexOf("token", StringComparison.OrdinalIgnoreCase) < 0 && a.IndexOf("userid", StringComparison.OrdinalIgnoreCase) < 0));
                _summary["disableModding"] = gm.configuration.disableModding;
                _summary["disableCodeModding"] = gm.configuration.disableCodeModding;
                var mods = new JArray();
                if (gm.modManager != null) foreach (var m in gm.modManager) mods.Add(m.name + (m.isLoaded ? "" : " (not loaded)"));
                _summary["codeMods"] = mods;
                Say($"code mods loaded: {mods.Count}: {string.Join(", ", mods.Take(10))}{(mods.Count > 10 ? " ..." : "")}");
            }
            catch (Exception e) { Say("mod list: " + e.Message); }
            yield return Frames(10);
            _world = World.DefaultGameObjectInjectionWorld;
            _tool = _world.GetExistingSystemManaged<PlacemakerToolSystem>();
            if (_tool == null) throw new Exception("PlacemakerToolSystem missing");
            _look = new SuiteLook(_world, _cfg);
            _summary["look"] = _look.Record;
            yield return _look.Window(Say);

            _phase = "newgame";
            yield return NewGame();
            if (GameManager.instance.gameMode != GameMode.Game) throw new Exception("new game did not load (mode " + GameManager.instance.gameMode + ")");
            if (!_look.WindowOk) yield return _look.Window(Say);   // loading can re-apply the graphics settings
            _look.Apply(Say);

            // the set first: the grid is sized for it
            ScenarioSet set = null;
            List<Scenario> scenarios = null;
            if (!_cfg.fixtureOnly && _cfg.set != "queue")
            {
                set = LoadSet();
                scenarios = Expand(set);
                if (_cfg.maxScenarios > 0 && scenarios.Count > _cfg.maxScenarios) scenarios = scenarios.Take(_cfg.maxScenarios).ToList();
            }

            _phase = "fixture";
            PlacemakerToolSystem.SuiteInputOnly = true;   // from here the tool hears only the suite's scripted mouse and keys
            int nx = _cfg.nx, nz = _cfg.nz;
            if (scenarios != null && nx == 0) nx = GridFor(scenarios, set, nz);
            _fixture = new SuiteFixture(_world, nx, nz) { Spacing = _cfg.spacing ?? "checker" };
            _lookup = new SuiteLookup(_world);
            if (scenarios != null)
                foreach (var s in scenarios.Where(x => x.Plot != null)) _fixture.AddPlot(s.Plot);
            if (_fixture.Layout.Plots.Count > 0)
                _summary["plots"] = new JArray(_fixture.Layout.Plots.Select(p => $"{p.Name}: {p.Shape} {p.Size.x:F0} x {p.Size.y:F0} m, ground {p.Ground}, roads {(p.RoadsAround ? "around" : "none")}"));
            _summary["grid"] = $"{_fixture.Layout.NX} x {_fixture.Layout.NZ} blocks, spacing {_fixture.Spacing}";
            _summary["capacity"] = new JObject { ["flat"] = _fixture.Capacity(SuiteBlockKind.Flat), ["zoned"] = _fixture.Capacity(SuiteBlockKind.Zoned), ["slope"] = _fixture.Capacity(SuiteBlockKind.Slope), ["rough"] = _fixture.Capacity(SuiteBlockKind.Rough), ["survive"] = _fixture.Capacity(SuiteBlockKind.Survive) };
            // a queue-only session grows the housing when its first zoned scenario arrives (RunOne), not at launch
            bool wantsZoned = scenarios == null ? _cfg.set != "queue" : scenarios.Any(s => string.Equals(s.Site, "zoned", StringComparison.OrdinalIgnoreCase));
            yield return Guard(BuildFixture(wantsZoned), e => { Say("fixture failed: " + e); _summary["fixtureError"] = e.Message; });
            yield return Guard(LookCalibrate(), e => Say("look calibration failed: " + e.Message));
            PinSettings(set);
            WriteSummary();

            if (_cfg.playground)
            {
                yield return Playground();
                yield break;
            }

            if (scenarios != null)
            {
                _total = scenarios.Count;
                _summary["scenarioCount"] = scenarios.Count;
                Say($"{scenarios.Count} scenarios: {string.Join(", ", scenarios.Select(s => s.Id))}");
                _phase = "scenarios";
                for (int i = 0; i < scenarios.Count; i++)
                {
                    _index = i + 1;
                    if (_abortBatch != null) { Say("batch stopped: " + _abortBatch); _summary["batchStopped"] = _abortBatch; break; }
                    yield return RunOne(scenarios[i]);
                }
                _scenario = "";
                Mark("scenariosDoneSec");
                yield return Guard(CloseTool(), e => Say("close tool: " + e.Message));
                WriteSummary();
            }
            if (_cfg.queue || _cfg.set == "queue")
            {
                yield return QueueLoop();
                Mark("queueDoneSec");
            }
            _phase = "done";
            Mark("doneSec");
            WriteSummary();
            if (_cfg.quit) yield return Quit();
        }

        private void RecordBuildIdentity()
        {
            string own = OwnDllHash();
            _summary["dllHash"] = own;
            _summary["hostDllHash"] = _cfg.dllHash;
            if (!string.IsNullOrEmpty(_cfg.dllHash) && !string.Equals(_cfg.dllHash, own, StringComparison.OrdinalIgnoreCase))
            {
                _summary["wrongBuild"] = $"the game loaded Placemaker.dll {own}, the host deployed {_cfg.dllHash}";
                _abortBatch = "wrong build: " + _summary["wrongBuild"];
                Say("WRONG BUILD: " + _summary["wrongBuild"]);
            }
            string asm = AssemblyVersion();
            int plus = asm.IndexOf('+');
            string asmHash = plus >= 0 ? asm.Substring(plus + 1) : "";
            string git = (_cfg.git ?? "").Replace("-dirty", "");
            if (asmHash.Length > 0 && git.Length > 0 && !asmHash.StartsWith(git, StringComparison.OrdinalIgnoreCase) && !git.StartsWith(asmHash, StringComparison.OrdinalIgnoreCase))
                _summary["gitMismatch"] = $"the run is labelled git {_cfg.git} but the assembly says {asm}";
        }

        /// <summary>The user's playground: frame the grid at 45°, hand the mouse and keys back, unpause, and stay out of the way.</summary>
        private IEnumerator Playground()
        {
            _phase = "playground";
            var L = _fixture.Layout;
            var pivot = new float3((L.LineX(0) + L.LineX(L.NX)) * 0.5f, L.Base, (L.LineZ(0) + L.LineZ(L.NZ)) * 0.5f);
            float span = math.max(math.abs(L.LineX(L.NX) - L.LineX(0)), math.abs(L.LineZ(L.NZ) - L.LineZ(0)));
            var rec = new JObject();
            yield return Guard(CameraTo(pivot, 25f, 45f, math.max(400f, span * 0.9f), rec, null), e => Say("playground camera: " + e.Message));
            PlacemakerToolSystem.SuiteInputOnly = false;   // the user's mouse and keys work again
            try { _world.GetOrCreateSystemManaged<SimulationSystem>().selectedSpeed = 1f; } catch (Exception e) { Say("playground speed: " + e.Message); }
            _summary["playground"] = rec;
            Say("playground ready: the grid is framed, the controls are yours; the suite does nothing more");
            WriteSummary();
            while (true)
            {
                Beat();
                yield return new WaitForSecondsRealtime(5f);
            }
        }

        private IEnumerator Quit()
        {
            _phase = "quit";
            Mark("quitRequestedSec");
            WriteSummary();
            Beat();
            yield return Frames(2);
            GameManager.QuitGame();
        }

        /// <summary>The grid's width so every scenario gets a block of the kind it asked for (rows stay the layout's).</summary>
        private int GridFor(List<Scenario> scenarios, ScenarioSet set, int nz)
        {
            var need = new Dictionary<SuiteBlockKind, int>();
            foreach (var s in scenarios.Where(x => x.On == null && x.Plot == null && x.LandError == null))
            {
                var k = SuiteFixture.KindOf(s.Site) ?? SuiteBlockKind.Flat;
                need[k] = (need.TryGetValue(k, out int n) ? n : 0) + 1;
            }
            for (int nx = 9; nx <= 40; nx++)
            {
                var probe = new SuiteFixture(_world, nx, nz) { Spacing = _cfg.spacing ?? "checker" };
                bool ok = need.All(kv => kv.Key == SuiteBlockKind.Survive || probe.Capacity(kv.Key) >= kv.Value);
                if (ok)
                {
                    _summary["blocksNeeded"] = JObject.FromObject(need.ToDictionary(kv => kv.Key.ToString(), kv => kv.Value));
                    return nx;
                }
            }
            _summary["blocksNeeded"] = JObject.FromObject(need.ToDictionary(kv => kv.Key.ToString(), kv => kv.Value));
            return 40;
        }

        // ───────────── new game on a vanilla map ─────────────

        /// <summary>
        /// A new game on a vanilla map, set up the way the main menu's New Game does (MenuUISystem.NewGame: map name and
        /// prefab references, the starting year, city options). The map-less world is not usable (runs boot2-boot5).
        /// </summary>
        private IEnumerator NewGame()
        {
            string world = _cfg.world ?? "";
            if (!world.StartsWith("map:", StringComparison.OrdinalIgnoreCase)) throw new Exception("world must be map:<name>, not '" + world + "'");
            string want = world.Substring(4);
            global::Game.Assets.MapMetadata map = null;
            var names = new List<string>();
            foreach (var m in AssetDatabase.global.GetAssets<global::Game.Assets.MapMetadata>())
            {
                string name;
                try { name = m.target?.displayName ?? m.name; } catch (Exception) { name = m.name; }
                names.Add(name);
                if (map == null && string.Equals(name, want, StringComparison.OrdinalIgnoreCase)) map = m;
            }
            if (map == null) throw new Exception($"map '{want}' not found (maps: {string.Join(", ", names)})");
            var info = map.target;

            var city = _world.GetOrCreateSystemManaged<CityConfigurationSystem>();
            city.overrideLoadedOptions = true;
            city.overrideCityName = "Placemaker Suite";
            city.overrideThemeName = null;
            city.overrideLeftHandTraffic = false;
            city.overrideNaturalDisasters = false;
            city.overrideUnlockAll = true;
            city.overrideUnlimitedMoney = true;
            city.overrideUnlockMapTiles = true;
            var meta = _world.GetOrCreateSystemManaged<global::Game.UI.MapMetadataSystem>();
            meta.mapName = info.displayName;
            meta.prefabReferences = info.prefabReferences;
            _world.GetOrCreateSystemManaged<TimeSystem>().startingYear = info.startingYear != -1 ? info.startingYear : DateTime.Now.Year;
            try { SharedSettingsTweaks(); } catch (Exception e) { Say("settings tweaks: " + e.Message); }

            float t0 = Time.realtimeSinceStartup;
            Say($"loading a new game on map {info.displayName}");
            var task = GameManager.instance.Load(GameMode.Game, Purpose.NewGame, map);
            yield return Until(() => task.IsCompleted, 600f, "new game load task");
            bool ok = task.IsCompleted && !task.IsFaulted && task.Result;
            yield return Until(() => GameManager.instance.gameMode == GameMode.Game && !GameManager.instance.isGameLoading, 300f, "game mode");
            _timeline["newGameLoadSec"] = Math.Round(Time.realtimeSinceStartup - t0, 1);
            Mark("worldReadySec");
            _summary["map"] = info.displayName;
            Say($"new game load: ok={ok} mode={GameManager.instance.gameMode}");
            yield return Frames(30);
            var sim = _world.GetOrCreateSystemManaged<SimulationSystem>();
            sim.selectedSpeed = 0f;
            try
            {
                var theme = city.defaultTheme;
                _summary["theme"] = theme != Entity.Null ? _world.GetOrCreateSystemManaged<global::Game.Prefabs.PrefabSystem>().GetPrefab<global::Game.Prefabs.PrefabBase>(theme)?.name : "none";
            }
            catch (Exception e) { _summary["theme"] = "? " + e.Message; }
            _summary["leftHandTraffic"] = city.leftHandTraffic;
            _summary["unlimitedMoney"] = true;
            _summary["unlockAll"] = true;
            Event("load");
        }

        private static void SharedSettingsTweaks()
        {
            var s = global::Game.Settings.SharedSettings.instance;
            if (s == null) return;
            s.gameplay.showTutorials = false;
            s.gameplay.pausedAfterLoading = true;
        }

        /// <summary>Exposure calibrated on a flat block (target brightness), the sun recorded, the capture noise floor measured.</summary>
        private IEnumerator LookCalibrate()
        {
            var flat = _fixture.Blocks.FirstOrDefault(b => b.Kind == SuiteBlockKind.Flat) ?? _fixture.Blocks[0];
            var zoned = _fixture.Blocks.FirstOrDefault(b => b.Kind == SuiteBlockKind.Zoned) ?? flat;
            var rec = new JObject();
            yield return CameraTo(FocusOf(flat), 25f, 60f, 320f, rec, null);
            yield return Seconds(1f);
            if (rec["timeouts"] != null) { _look.Record["calibrationCameraTimeout"] = rec["timeouts"]; Say("look calibration: the camera did not arrive; exposure and noise floor may be off"); }
            if (_look.Enabled && _look.HasExposure) yield return _look.CalibrateExposure(Say);
            _look.RecordSun();
            yield return CalibrateNoise(FocusOf(zoned));
            Mark("lookDoneSec");
        }

        /// <summary>Placemaker's settings for the run: its defaults (unless -UserModSettings), the set's pins, all recorded.</summary>
        private void PinSettings(ScenarioSet set)
        {
            var s = ToolRegistration.Settings;
            if (s == null) { _summary["placemakerSettings"] = "unavailable"; return; }
            var user = new JObject();
            var props = s.GetType().GetProperties().Where(p => p.CanRead && p.CanWrite && (p.PropertyType.IsPrimitive || p.PropertyType.IsEnum || p.PropertyType == typeof(string))).ToList();
            foreach (var p in props) { try { user[p.Name] = JToken.FromObject(p.GetValue(s) ?? ""); } catch (Exception) { } }
            if (!_cfg.userModSettings)
            {
                try { s.SetDefaults(); } catch (Exception e) { Say("settings defaults: " + e.Message); }
            }
            if (set?.settings != null)
                foreach (var kv in set.settings)
                {
                    var p = s.GetType().GetProperty(kv.Key);
                    if (p == null) { Say("set setting unknown: " + kv.Key); continue; }
                    try { p.SetValue(s, JToken.FromObject(kv.Value).ToObject(p.PropertyType)); } catch (Exception e) { Say($"set setting {kv.Key}: {e.Message}"); }
                }
            try { s.ApplyAndSave(); } catch (Exception) { }
            var eff = new JObject();
            var differs = new JObject();
            foreach (var p in props)
            {
                try
                {
                    var v = JToken.FromObject(p.GetValue(s) ?? "");
                    eff[p.Name] = v;
                    if (user[p.Name] != null && !JToken.DeepEquals(user[p.Name], v)) differs[p.Name] = $"user {user[p.Name]} -> run {v}";
                }
                catch (Exception) { }
            }
            _summary["placemakerSettings"] = new JObject { ["source"] = _cfg.userModSettings ? "the user's" : "Placemaker defaults (pinned)", ["effective"] = eff, ["differsFromUser"] = differs };
            _tool.ReloadRecipes();
        }

        // ───────────── fixture ─────────────

        private SuiteFixtureToolSystem FixtureTool => _world.GetExistingSystemManaged<SuiteFixtureToolSystem>();

        /// <summary>Activates the fixture tool, runs <paramref name="emit"/> inside its update, applies, gives the slot back.</summary>
        private IEnumerator ApplyWithFixtureTool(Func<SuiteFixtureToolSystem, int> emit, string what)
        {
            var ft = FixtureTool;
            var ts = ft.Tools;
            ts.activeTool = ft;
            yield return Until(() => ts.activeTool == ft && ft.Updates > 0, 10f, "fixture tool active");
            yield return Frames(2);
            ft.Requested = ApplyMode.Clear;
            yield return Frames(3);
            int emitted = 0;
            ft.Enqueue(() => emitted = emit(ft));
            yield return Frames(6);
            ft.Requested = ApplyMode.Apply;
            yield return Frames(6);
            int destroyed = ft.DestroyDefinitions();
            yield return Frames(2);
            ts.activeTool = ft.DefaultTool;
            yield return Frames(30);
            Say($"{what}: {emitted} definitions applied ({destroyed} cleaned up)");
        }

        private IEnumerator BuildFixture(bool pregrow)
        {
            float t0 = Time.realtimeSinceStartup;
            _fixture.IndexPrefabs();
            var fx = new JObject();
            _summary["fixture"] = fx;

            yield return Settle("after load");
            bool onMap = !string.Equals(_cfg.world ?? "", "null", StringComparison.OrdinalIgnoreCase);
            if (onMap)
            {
                _fixture.ConfigureFromWorld();
                fx["base"] = Math.Round(_fixture.Layout.Base, 2);
                fx["waterSources"] = _fixture.RemoveWaterSources();
                string cleared = "";
                yield return ApplyWithFixtureTool(t => _fixture.EmitClear(t, out cleared), "clear fixture area");
                fx["cleared"] = cleared;
                fx["staticObjectsLeft"] = _fixture.CountInFixture();
            }
            string err = _cfg.noTerrain ? "skipped" : _fixture.ApplyHeightmap();
            fx["heightmap"] = err ?? "replaced";
            if (onMap) _fixture.ResetWater();
            yield return Frames(40);
            float worst = _fixture.CheckTerrain(out var detail);
            if (worst > 1f) { yield return Frames(60); worst = _fixture.CheckTerrain(out detail); }
            fx["terrainWorstErrorM"] = Math.Round(worst, 2);
            fx["terrainProbes"] = detail;
            Mark("heightmapDoneSec");

            yield return Settle("before roads");
            _tracing = _cfg.trace;
            string roads = (_cfg.roads ?? "single").ToLowerInvariant();
            if (roads == "single")
                yield return ApplyWithFixtureTool(t => _fixture.EmitRoads(t, null), "roads all");
            else if (roads != "none")
            {
                for (int i0 = 0; i0 <= _fixture.Layout.NX; i0 += 4)
                {
                    int a = i0, b = i0 + 3;
                    yield return ApplyWithFixtureTool(t => _fixture.EmitRoads(t, s => s.Vertical && s.Line >= a && s.Line <= b), $"roads x{a}-{b}");
                }
                if (roads != "vertical")
                    for (int j0 = 0; j0 <= _fixture.Layout.NZ; j0 += 3)
                    {
                        int a = j0, b = j0 + 2;
                        yield return ApplyWithFixtureTool(t => _fixture.EmitRoads(t, s => !s.Vertical && s.Line >= a && s.Line <= b), $"roads z{a}-{b}");
                    }
            }
            yield return Frames(30);
            _tracing = false;
            yield return Settle("after roads");
            int edges = _fixture.CountEdges(out int temps);
            fx["roadEdges"] = edges;
            fx["roadTemps"] = temps;
            Mark("roadsDoneSec");

            yield return Frames(30);
            yield return ApplyWithFixtureTool(t => _fixture.EmitZoning(t), "zoning");
            yield return Frames(40);
            fx["zonedCells"] = _fixture.CountZonedCells();
            fx["zoning"] = SuiteFixture.ZonePrefab + " (low-rise housing) on the zoned row's south street";

            yield return ApplyWithFixtureTool(t => _fixture.EmitBuildings(t), "plops");
            yield return Frames(20);
            fx["buildingsAfterPlop"] = _fixture.CountAllBuildings();
            Mark("plopsDoneSec");
            yield return FillWater(_fixture.Layout.Plots);   // (rf-beach) the lakes beside land made to order

            if (pregrow && _cfg.pregrowSeconds > 0 && (int)fx["zonedCells"] > 0) yield return Pregrow();
            else fx["pregrow"] = "skipped: no scenario asks for a zoned block";
            fx["fixtureSec"] = Math.Round(Time.realtimeSinceStartup - t0, 1);
            Mark("fixtureDoneSec");
            fx["log"] = new JArray(_fixture.Log);
        }

        private IEnumerator Pregrow()
        {
            if (_pregrown) yield break;
            _pregrown = true;
            yield return Grow(_cfg.pregrowSeconds, "pregrow", true, 3f);
            if (_summary["fixture"] is JObject fx) fx["buildingsAfterPregrow"] = _fixture.CountAllBuildings();
        }

        /// <summary>Waits until frames are quick again (other mods index new prefabs, textures stream in after a load).</summary>
        private IEnumerator Settle(string what, float maxMs = 120f, int count = 30, float timeout = 240f)
        {
            float t0 = Time.realtimeSinceStartup;
            int ok = 0;
            float worst = 0f;
            while (ok < count && Time.realtimeSinceStartup - t0 < timeout)
            {
                yield return null;
                worst = math.max(worst, _lastFrameMs);
                if (_lastFrameMs < maxMs) ok++; else ok = 0;
            }
            float sec = Time.realtimeSinceStartup - t0;
            var settle = _timeline["settle"] as JObject ?? new JObject();
            settle[what] = Math.Round(sec, 1);
            _timeline["settle"] = settle;
            Say($"settle {what}: {sec:F1} s (worst frame {worst:F0} ms){(ok < count ? " — still slow" : "")}");
        }

        /// <summary>City facts for the grow log: buildings, live zoned cells, citizens, abandoned/condemned buildings, zone demands.</summary>
        private JObject GrowFacts()
        {
            var em = _world.EntityManager;
            int citizens, abandoned, condemned, zoneCells = 0;
            using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<global::Game.Citizens.Citizen>(), ComponentType.Exclude<Deleted>(), ComponentType.Exclude<Temp>()))
                citizens = q.CalculateEntityCount();
            using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<global::Game.Buildings.Building>(), ComponentType.ReadOnly<global::Game.Buildings.Abandoned>(), ComponentType.Exclude<Deleted>(), ComponentType.Exclude<Temp>()))
                abandoned = q.CalculateEntityCount();
            using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<global::Game.Buildings.Building>(), ComponentType.ReadOnly<global::Game.Buildings.Condemned>(), ComponentType.Exclude<Deleted>(), ComponentType.Exclude<Temp>()))
                condemned = q.CalculateEntityCount();
            using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<global::Game.Zones.Block>(), ComponentType.ReadOnly<global::Game.Zones.Cell>(), ComponentType.Exclude<Deleted>(), ComponentType.Exclude<Temp>()))
            using (var ents = q.ToEntityArray(Allocator.Temp))
            {
                for (int i = 0; i < ents.Length; i++)
                {
                    var cells = em.GetBuffer<global::Game.Zones.Cell>(ents[i]);
                    for (int k = 0; k < cells.Length; k++)
                        if ((cells[k].m_State & global::Game.Zones.CellFlags.Visible) != 0 && cells[k].m_Zone.m_Index != 0) zoneCells++;
                }
            }
            var demand = new JObject();
            try
            {
                var rd = _world.GetOrCreateSystemManaged<global::Game.Simulation.ResidentialDemandSystem>();
                if (rd != null)
                {
                    var bd = rd.buildingDemand;
                    demand["residentialBuildings"] = new JArray(bd.x, bd.y, bd.z);
                    demand["households"] = rd.householdDemand;
                }
                var cd = _world.GetOrCreateSystemManaged<global::Game.Simulation.CommercialDemandSystem>();
                if (cd != null)
                {
                    demand["commercialBuilding"] = cd.buildingDemand;
                    demand["commercialCompany"] = cd.companyDemand;
                }
                var id = _world.GetOrCreateSystemManaged<global::Game.Simulation.IndustrialDemandSystem>();
                if (id != null)
                {
                    demand["industrialBuilding"] = id.industrialBuildingDemand;
                    demand["storageBuilding"] = id.storageBuildingDemand;
                    demand["officeBuilding"] = id.officeBuildingDemand;
                    demand["officeCompany"] = id.officeCompanyDemand;
                }
            }
            catch (Exception e) { demand["error"] = e.Message; }

            // V4: utility facilities, consumer connections / fulfilment (every building that wants water, sewage or power) and the game statistics
            int pumps, outlets, plants, waterOff = 0, sewageOff = 0, powerOff = 0, wantedWater = 0, wantedPower = 0, shortWater = 0, shortPower = 0, consumers = 0;
            int waterOffWanted = 0, powerOffWanted = 0;
            var waterOffSample = new JArray();
            var powerOffSample = new JArray();
            using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<global::Game.Buildings.Building>(), ComponentType.ReadOnly<global::Game.Buildings.WaterPumpingStation>(), ComponentType.Exclude<Deleted>(), ComponentType.Exclude<Temp>()))
                pumps = q.CalculateEntityCount();
            using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<global::Game.Buildings.Building>(), ComponentType.ReadOnly<global::Game.Buildings.SewageOutlet>(), ComponentType.Exclude<Deleted>(), ComponentType.Exclude<Temp>()))
                outlets = q.CalculateEntityCount();
            using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<global::Game.Buildings.Building>(), ComponentType.ReadOnly<global::Game.Buildings.ElectricityProducer>(), ComponentType.Exclude<Deleted>(), ComponentType.Exclude<Temp>()))
                plants = q.CalculateEntityCount();
            using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<global::Game.Buildings.Building>(), ComponentType.ReadOnly<global::Game.Buildings.WaterConsumer>(), ComponentType.Exclude<Deleted>(), ComponentType.Exclude<Temp>()))
            using (var ents = q.ToEntityArray(Allocator.Temp))
            {
                for (int i = 0; i < ents.Length; i++)
                {
                    var w = em.GetComponentData<global::Game.Buildings.WaterConsumer>(ents[i]);
                    if (!w.waterConnected)
                    {
                        waterOff++;
                        if (w.m_WantedConsumption > 0)
                        {
                            waterOffWanted++;
                            if (waterOffSample.Count < 5)
                            {
                                var d = new JObject { ["wanted"] = w.m_WantedConsumption, ["fulfilled"] = w.m_FulfilledFresh };
                                bool isPump = em.HasComponent<global::Game.Buildings.WaterPumpingStation>(ents[i]);
                                bool isOutlet = em.HasComponent<global::Game.Buildings.SewageOutlet>(ents[i]);
                                bool isPlant = em.HasComponent<global::Game.Buildings.ElectricityProducer>(ents[i]);
                                d["kind"] = isPump ? "pump" : isOutlet ? "outlet" : isPlant ? "plant" : "other";
                                if (em.HasComponent<global::Game.Objects.Transform>(ents[i]))
                                {
                                    var tr = em.GetComponentData<global::Game.Objects.Transform>(ents[i]);
                                    d["at"] = $"{tr.m_Position.x:F0},{tr.m_Position.z:F0}";
                                }
                                d["bconn"] = em.HasComponent<global::Game.Simulation.WaterPipeBuildingConnection>(ents[i]);
                                if (em.HasComponent<global::Game.Simulation.WaterPipeBuildingConnection>(ents[i]))
                                    d["consEdge"] = em.GetComponentData<global::Game.Simulation.WaterPipeBuildingConnection>(ents[i]).m_ConsumerEdge != Entity.Null;
                                if (em.HasBuffer<global::Game.Net.SubNet>(ents[i]))
                                    d["subNets"] = em.GetBuffer<global::Game.Net.SubNet>(ents[i], true).Length;
                                var bld = em.GetComponentData<global::Game.Buildings.Building>(ents[i]);
                                d["road"] = bld.m_RoadEdge != Entity.Null;
                                if (bld.m_RoadEdge != Entity.Null)
                                {
                                    d["roadPipe"] = em.HasComponent<global::Game.Simulation.WaterPipeNodeConnection>(bld.m_RoadEdge);
                                    d["roadBuildings"] = em.HasBuffer<global::Game.Buildings.ConnectedBuilding>(bld.m_RoadEdge) ? em.GetBuffer<global::Game.Buildings.ConnectedBuilding>(bld.m_RoadEdge, true).Length : -1;
                                }
                                waterOffSample.Add(d);
                            }
                        }
                    }
                    if (!w.sewageConnected) sewageOff++;
                    if (w.m_WantedConsumption <= 0) continue;
                    consumers++;
                    wantedWater += w.m_WantedConsumption;
                    if (w.m_FulfilledFresh < w.m_WantedConsumption) shortWater++;
                }
            }
            using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<global::Game.Buildings.Building>(), ComponentType.ReadOnly<global::Game.Buildings.ElectricityConsumer>(), ComponentType.Exclude<Deleted>(), ComponentType.Exclude<Temp>()))
            using (var ents = q.ToEntityArray(Allocator.Temp))
            {
                for (int i = 0; i < ents.Length; i++)
                {
                    var ec = em.GetComponentData<global::Game.Buildings.ElectricityConsumer>(ents[i]);
                    if (!ec.electricityConnected)
                    {
                        powerOff++;
                        if (ec.m_WantedConsumption > 0)
                        {
                            powerOffWanted++;
                            if (powerOffSample.Count < 5)
                            {
                                var d = new JObject { ["wanted"] = ec.m_WantedConsumption, ["fulfilled"] = ec.m_FulfilledConsumption };
                                bool isPump = em.HasComponent<global::Game.Buildings.WaterPumpingStation>(ents[i]);
                                bool isOutlet = em.HasComponent<global::Game.Buildings.SewageOutlet>(ents[i]);
                                bool isPlant = em.HasComponent<global::Game.Buildings.ElectricityProducer>(ents[i]);
                                d["kind"] = isPump ? "pump" : isOutlet ? "outlet" : isPlant ? "plant" : "other";
                                if (em.HasComponent<global::Game.Objects.Transform>(ents[i]))
                                {
                                    var tr = em.GetComponentData<global::Game.Objects.Transform>(ents[i]);
                                    d["at"] = $"{tr.m_Position.x:F0},{tr.m_Position.z:F0}";
                                }
                                d["econn"] = em.HasComponent<global::Game.Simulation.ElectricityBuildingConnection>(ents[i]);
                                if (em.HasComponent<global::Game.Simulation.ElectricityBuildingConnection>(ents[i]))
                                    d["consEdge"] = em.GetComponentData<global::Game.Simulation.ElectricityBuildingConnection>(ents[i]).m_ConsumerEdge != Entity.Null;
                                var bld = em.GetComponentData<global::Game.Buildings.Building>(ents[i]);
                                d["road"] = bld.m_RoadEdge != Entity.Null;
                                if (bld.m_RoadEdge != Entity.Null)
                                {
                                    d["roadElec"] = em.HasComponent<global::Game.Simulation.ElectricityNodeConnection>(bld.m_RoadEdge);
                                    d["roadBuildings"] = em.HasBuffer<global::Game.Buildings.ConnectedBuilding>(bld.m_RoadEdge) ? em.GetBuffer<global::Game.Buildings.ConnectedBuilding>(bld.m_RoadEdge, true).Length : -1;
                                }
                                powerOffSample.Add(d);
                            }
                        }
                    }
                    if (ec.m_WantedConsumption <= 0) continue;
                    wantedPower += ec.m_WantedConsumption;
                    if (ec.m_FulfilledConsumption < ec.m_WantedConsumption) shortPower++;
                }
            }
            var utilityDebug = new JArray();
            try
            {
                using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<global::Game.Buildings.Building>(), ComponentType.ReadOnly<global::Game.Objects.Transform>(), ComponentType.Exclude<Deleted>(), ComponentType.Exclude<Temp>()))
                using (var ents = q.ToEntityArray(Allocator.Temp))
                {
                    for (int i = 0; i < ents.Length && utilityDebug.Count < 8; i++)
                    {
                        var e = ents[i];
                        bool pump = em.HasComponent<global::Game.Buildings.WaterPumpingStation>(e);
                        bool outlet = em.HasComponent<global::Game.Buildings.SewageOutlet>(e);
                        bool plant = em.HasComponent<global::Game.Buildings.ElectricityProducer>(e);
                        if (!pump && !outlet && !plant) continue;
                        var b = em.GetComponentData<global::Game.Buildings.Building>(e);
                        var tr = em.GetComponentData<global::Game.Objects.Transform>(e);
                        var d = new JObject { ["at"] = $"{tr.m_Position.x:F0},{tr.m_Position.z:F0}", ["pump"] = pump, ["outlet"] = outlet, ["plant"] = plant, ["road"] = b.m_RoadEdge != Entity.Null };
                        if (em.HasBuffer<global::Game.Buildings.Efficiency>(e))
                        {
                            var ef = em.GetBuffer<global::Game.Buildings.Efficiency>(e, true);
                            float eff = 1f;
                            string parts = "";
                            for (int k = 0; k < ef.Length; k++)
                            {
                                eff *= math.max(0f, ef[k].m_Efficiency);
                                parts += (parts.Length > 0 ? "," : "") + ef[k].m_Factor + "=" + ef[k].m_Efficiency.ToString("F2");
                            }
                            d["eff"] = eff;
                            d["factors"] = parts;
                        }
                        if (em.HasComponent<global::Game.Simulation.WaterPipeBuildingConnection>(e))
                        {
                            var wc = em.GetComponentData<global::Game.Simulation.WaterPipeBuildingConnection>(e);
                            d["waterProducer"] = wc.m_ProducerEdge != Entity.Null;
                            d["waterConsumer"] = wc.m_ConsumerEdge != Entity.Null;
                            if (wc.m_ProducerEdge != Entity.Null && em.HasComponent<global::Game.Simulation.WaterPipeEdge>(wc.m_ProducerEdge))
                            {
                                var pe = em.GetComponentData<global::Game.Simulation.WaterPipeEdge>(wc.m_ProducerEdge);
                                d["prodEdge"] = new JObject { ["freshCap"] = pe.m_FreshCapacity, ["freshFlow"] = pe.m_FreshFlow, ["sewCap"] = pe.m_SewageCapacity, ["sewFlow"] = pe.m_SewageFlow, ["flags"] = pe.m_Flags.ToString() };
                            }
                        }
                        else d["waterConn"] = false;
                        if (em.HasBuffer<global::Game.Net.SubNet>(e))
                        {
                            var sn = em.GetBuffer<global::Game.Net.SubNet>(e, true);
                            var parts = new List<string>();
                            for (int k = 0; k < sn.Length && k < 4; k++)
                            {
                                var node = sn[k].m_SubNet;
                                int ce = em.HasBuffer<global::Game.Net.ConnectedEdge>(node) ? em.GetBuffer<global::Game.Net.ConnectedEdge>(node, true).Length : -1;
                                int pipeEdges = 0;
                                if (ce > 0)
                                {
                                    var ceb = em.GetBuffer<global::Game.Net.ConnectedEdge>(node, true);
                                    for (int qi = 0; qi < ceb.Length; qi++) if (em.HasComponent<global::Game.Simulation.WaterPipeNodeConnection>(ceb[qi].m_Edge)) pipeEdges++;
                                }
                                bool pipeConn = em.HasComponent<global::Game.Simulation.WaterPipeNodeConnection>(node);
                                string npos = "";
                                if (em.HasComponent<global::Game.Net.Node>(node))
                                {
                                    var nn = em.GetComponentData<global::Game.Net.Node>(node).m_Position;
                                    npos = $" nodeAt=({nn.x:F1},{nn.z:F1})";
                                }
                                parts.Add($"node({node.Index}) pipeConn={pipeConn} ce={ce} roadPipeEdges={pipeEdges}{npos}");
                            }
                            var prefabOf = em.GetComponentData<global::Game.Prefabs.PrefabRef>(e).m_Prefab;
                            if (em.HasComponent<global::Game.Prefabs.BuildingData>(prefabOf))
                            {
                                var lot = em.GetComponentData<global::Game.Prefabs.BuildingData>(prefabOf).m_LotSize;
                                var front = global::Game.Buildings.BuildingUtils.CalculateFrontPosition(tr, lot.y);
                                d["front"] = $"({front.x:F1},{front.z:F1})";
                                d["lot"] = $"{lot.x}x{lot.y}";
                            }
                            d["subNets"] = string.Join("; ", parts);
                        }
                        if (em.HasBuffer<global::Game.Net.SubNet>(e))
                        {
                            // nothing else
                        }
                        if (em.HasComponent<global::Game.Simulation.ElectricityBuildingConnection>(e))
                        {
                            var ec3 = em.GetComponentData<global::Game.Simulation.ElectricityBuildingConnection>(e);
                            d["powerProducer"] = ec3.m_ProducerEdge != Entity.Null;
                            d["powerConsumer"] = ec3.m_ConsumerEdge != Entity.Null;
                            d["transformer"] = ec3.m_TransformerNode != Entity.Null;
                        }
                        else d["powerConn"] = false;
                        if (pump) d["capacity"] = em.GetComponentData<global::Game.Buildings.WaterPumpingStation>(e).m_Capacity;
                        if (outlet) d["capacity"] = em.GetComponentData<global::Game.Buildings.SewageOutlet>(e).m_Capacity;
                        if (plant) d["produced"] = em.GetComponentData<global::Game.Buildings.ElectricityProducer>(e).m_LastProduction;
                        utilityDebug.Add(d);
                    }
                }
            }
            catch (Exception e) { utilityDebug.Add("error: " + e.Message); }

            // V4: connected components of the water pipe flow graph (which suppliers reach which consumers)
            var waterNet = new JArray();
            try
            {
                var flowSys = _world.GetOrCreateSystemManaged<global::Game.Simulation.WaterPipeFlowSystem>();
                Entity srcNode = flowSys != null ? flowSys.sourceNode : Entity.Null;
                Entity snkNode = flowSys != null ? flowSys.sinkNode : Entity.Null;
                var parent = new Dictionary<Entity, Entity>();
                Entity Find(Entity x)
                {
                    if (!parent.TryGetValue(x, out var p)) { parent[x] = x; return x; }
                    if (p == x) return x;
                    var r = Find(p);
                    parent[x] = r;
                    return r;
                }
                void Union(Entity a, Entity b)
                {
                    var ra = Find(a); var rb = Find(b);
                    if (ra != rb) parent[rb] = ra;
                }
                int edgeCount = 0, realEdges = 0;
                using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<global::Game.Simulation.WaterPipeEdge>(), ComponentType.Exclude<Deleted>(), ComponentType.Exclude<Temp>()))
                using (var ents = q.ToEntityArray(Allocator.Temp))
                {
                    edgeCount = ents.Length;
                    for (int i = 0; i < ents.Length; i++)
                    {
                        var pe = em.GetComponentData<global::Game.Simulation.WaterPipeEdge>(ents[i]);
                        if (pe.m_Start == Entity.Null || pe.m_End == Entity.Null) continue;
                        // the shared super source / sink node joins every supplier and every consumer: not a pipe connection
                        if (pe.m_Start == srcNode || pe.m_Start == snkNode || pe.m_End == srcNode || pe.m_End == snkNode) continue;
                        Union(pe.m_Start, pe.m_End);
                        realEdges++;
                    }
                }
                var comps = new Dictionary<Entity, JObject>();
                JObject Comp(Entity root)
                {
                    if (!comps.TryGetValue(root, out var c))
                    {
                        c = new JObject
                        {
                            ["consumers"] = 0, ["wanted"] = 0, ["fresh"] = 0, ["sewage"] = 0,
                            ["pumps"] = 0, ["pumpCap"] = 0, ["outlets"] = 0, ["outletCap"] = 0,
                            ["x"] = new JArray(1e9, -1e9), ["z"] = new JArray(1e9, -1e9),
                        };
                        comps[root] = c;
                    }
                    return c;
                }
                void Bounds(JObject c, float x, float z)
                {
                    c["x"][0] = math.min((double)c["x"][0], x); c["x"][1] = math.max((double)c["x"][1], x);
                    c["z"][0] = math.min((double)c["z"][0], z); c["z"][1] = math.max((double)c["z"][1], z);
                }
                int noRoad = 0;
                using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<global::Game.Buildings.Building>(), ComponentType.ReadOnly<global::Game.Objects.Transform>(), ComponentType.ReadOnly<global::Game.Buildings.WaterConsumer>(), ComponentType.Exclude<Deleted>(), ComponentType.Exclude<Temp>()))
                using (var ents = q.ToEntityArray(Allocator.Temp))
                {
                    for (int i = 0; i < ents.Length; i++)
                    {
                        var e = ents[i];
                        var w = em.GetComponentData<global::Game.Buildings.WaterConsumer>(e);
                        if (w.m_WantedConsumption <= 0) continue;
                        var bld = em.GetComponentData<global::Game.Buildings.Building>(e);
                        var road = bld.m_RoadEdge;
                        if (road == Entity.Null || !em.HasComponent<global::Game.Simulation.WaterPipeNodeConnection>(road)) { noRoad++; continue; }
                        var nc = em.GetComponentData<global::Game.Simulation.WaterPipeNodeConnection>(road);
                        var c = Comp(Find(nc.m_WaterPipeNode));
                        var p = em.GetComponentData<global::Game.Objects.Transform>(e).m_Position;
                        c["consumers"] = (int)c["consumers"] + 1;
                        c["wanted"] = (int)c["wanted"] + w.m_WantedConsumption;
                        c["fresh"] = (int)c["fresh"] + w.m_FulfilledFresh;
                        c["sewage"] = (int)c["sewage"] + w.m_FulfilledSewage;
                        Bounds(c, p.x, p.z);
                    }
                }
                using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<global::Game.Buildings.Building>(), ComponentType.ReadOnly<global::Game.Objects.Transform>(), ComponentType.ReadOnly<global::Game.Simulation.WaterPipeBuildingConnection>(), ComponentType.Exclude<Deleted>(), ComponentType.Exclude<Temp>()))
                using (var ents = q.ToEntityArray(Allocator.Temp))
                {
                    for (int i = 0; i < ents.Length; i++)
                    {
                        var e = ents[i];
                        var conn = em.GetComponentData<global::Game.Simulation.WaterPipeBuildingConnection>(e);
                        if (conn.m_ProducerEdge == Entity.Null || !em.HasComponent<global::Game.Simulation.WaterPipeEdge>(conn.m_ProducerEdge)) continue;
                        var pe = em.GetComponentData<global::Game.Simulation.WaterPipeEdge>(conn.m_ProducerEdge);
                        var c = Comp(Find(pe.m_End));
                        var p = em.GetComponentData<global::Game.Objects.Transform>(e).m_Position;
                        if (em.HasComponent<global::Game.Buildings.WaterPumpingStation>(e))
                        {
                            c["pumps"] = (int)c["pumps"] + 1;
                            c["pumpCap"] = (int)c["pumpCap"] + pe.m_FreshCapacity;
                            Bounds(c, p.x, p.z);
                        }
                        if (em.HasComponent<global::Game.Buildings.SewageOutlet>(e))
                        {
                            c["outlets"] = (int)c["outlets"] + 1;
                            c["outletCap"] = (int)c["outletCap"] + pe.m_SewageCapacity;
                            Bounds(c, p.x, p.z);
                        }
                    }
                }
                var roots = new HashSet<Entity>();
                foreach (var k in parent.Keys.ToList()) roots.Add(Find(k));
                foreach (var c in comps.Values.OrderByDescending(x => (int)x["wanted"]).Take(10))
                {
                    c["total"] = roots.Count;
                    c["named"] = comps.Count;
                    c["noRoad"] = noRoad;
                    c["edges"] = realEdges;
                    c["allEdges"] = edgeCount;
                    waterNet.Add(c);
                }
            }
            catch (Exception e) { waterNet.Add("error: " + e.ToString()); }

            var powerNet = new JArray();
            try
            {
                var esys = _world.GetOrCreateSystemManaged<global::Game.Simulation.ElectricityFlowSystem>();
                Entity esrc = esys != null ? esys.sourceNode : Entity.Null;
                Entity esnk = esys != null ? esys.sinkNode : Entity.Null;
                var pparent = new Dictionary<Entity, Entity>();
                Entity PFind(Entity x)
                {
                    if (!pparent.TryGetValue(x, out var p)) { pparent[x] = x; return x; }
                    if (p == x) return x;
                    var r = PFind(p);
                    pparent[x] = r;
                    return r;
                }
                void PUnion(Entity a, Entity b)
                {
                    var ra = PFind(a); var rb = PFind(b);
                    if (ra != rb) pparent[rb] = ra;
                }
                int pEdges = 0, pReal = 0;
                using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<global::Game.Simulation.ElectricityFlowEdge>(), ComponentType.Exclude<Deleted>(), ComponentType.Exclude<Temp>()))
                using (var ents = q.ToEntityArray(Allocator.Temp))
                {
                    pEdges = ents.Length;
                    for (int i = 0; i < ents.Length; i++)
                    {
                        var pe = em.GetComponentData<global::Game.Simulation.ElectricityFlowEdge>(ents[i]);
                        if (pe.m_Start == Entity.Null || pe.m_End == Entity.Null) continue;
                        if (pe.m_Start == esrc || pe.m_Start == esnk || pe.m_End == esrc || pe.m_End == esnk) continue;
                        PUnion(pe.m_Start, pe.m_End);
                        pReal++;
                    }
                }
                var pcomps = new Dictionary<Entity, JObject>();
                JObject PComp(Entity root)
                {
                    if (!pcomps.TryGetValue(root, out var c))
                    {
                        c = new JObject { ["consumers"] = 0, ["wanted"] = 0, ["fulfilled"] = 0, ["plants"] = 0, ["prodCap"] = 0, ["x"] = new JArray(1e9, -1e9), ["z"] = new JArray(1e9, -1e9) };
                        pcomps[root] = c;
                    }
                    return c;
                }
                void PBounds(JObject c, float x, float z)
                {
                    c["x"][0] = math.min((double)c["x"][0], x); c["x"][1] = math.max((double)c["x"][1], x);
                    c["z"][0] = math.min((double)c["z"][0], z); c["z"][1] = math.max((double)c["z"][1], z);
                }
                int pNoRoad = 0;
                using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<global::Game.Buildings.Building>(), ComponentType.ReadOnly<global::Game.Objects.Transform>(), ComponentType.ReadOnly<global::Game.Buildings.ElectricityConsumer>(), ComponentType.Exclude<Deleted>(), ComponentType.Exclude<Temp>()))
                using (var ents = q.ToEntityArray(Allocator.Temp))
                {
                    for (int i = 0; i < ents.Length; i++)
                    {
                        var e = ents[i];
                        var w = em.GetComponentData<global::Game.Buildings.ElectricityConsumer>(e);
                        if (w.m_WantedConsumption <= 0) continue;
                        var bld = em.GetComponentData<global::Game.Buildings.Building>(e);
                        var road = bld.m_RoadEdge;
                        if (road == Entity.Null || !em.HasComponent<global::Game.Simulation.ElectricityNodeConnection>(road)) { pNoRoad++; continue; }
                        var nc = em.GetComponentData<global::Game.Simulation.ElectricityNodeConnection>(road);
                        var c = PComp(PFind(nc.m_ElectricityNode));
                        var p = em.GetComponentData<global::Game.Objects.Transform>(e).m_Position;
                        c["consumers"] = (int)c["consumers"] + 1;
                        c["wanted"] = (int)c["wanted"] + w.m_WantedConsumption;
                        c["fulfilled"] = (int)c["fulfilled"] + w.m_FulfilledConsumption;
                        PBounds(c, p.x, p.z);
                    }
                }
                using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<global::Game.Buildings.Building>(), ComponentType.ReadOnly<global::Game.Objects.Transform>(), ComponentType.ReadOnly<global::Game.Buildings.ElectricityProducer>(), ComponentType.ReadOnly<global::Game.Simulation.ElectricityBuildingConnection>(), ComponentType.Exclude<Deleted>(), ComponentType.Exclude<Temp>()))
                using (var ents = q.ToEntityArray(Allocator.Temp))
                {
                    for (int i = 0; i < ents.Length; i++)
                    {
                        var e = ents[i];
                        var conn = em.GetComponentData<global::Game.Simulation.ElectricityBuildingConnection>(e);
                        if (conn.m_ProducerEdge == Entity.Null || !em.HasComponent<global::Game.Simulation.ElectricityFlowEdge>(conn.m_ProducerEdge)) continue;
                        var pe = em.GetComponentData<global::Game.Simulation.ElectricityFlowEdge>(conn.m_ProducerEdge);
                        var c = PComp(PFind(pe.m_End));
                        var p = em.GetComponentData<global::Game.Objects.Transform>(e).m_Position;
                        c["plants"] = (int)c["plants"] + 1;
                        c["prodCap"] = (int)c["prodCap"] + pe.m_Capacity;
                        PBounds(c, p.x, p.z);
                    }
                }
                var proots = new HashSet<Entity>();
                foreach (var k in pparent.Keys.ToList()) proots.Add(PFind(k));
                foreach (var c in pcomps.Values.OrderByDescending(x => (int)x["wanted"]).Take(10))
                {
                    c["total"] = proots.Count;
                    c["named"] = pcomps.Count;
                    c["noRoad"] = pNoRoad;
                    c["edges"] = pReal;
                    c["allEdges"] = pEdges;
                    powerNet.Add(c);
                }
            }
            catch (Exception e) { powerNet.Add("error: " + e.ToString()); }

            var water = new JObject();
            var power = new JObject();
            try
            {
                var ws = _world.GetOrCreateSystemManaged<global::Game.Simulation.WaterStatisticsSystem>();
                if (ws != null)
                {
                    water["freshCapacity"] = ws.freshCapacity;
                    water["freshConsumption"] = ws.freshConsumption;
                    water["fulfilledFresh"] = ws.fulfilledFreshConsumption;
                    water["sewageCapacity"] = ws.sewageCapacity;
                    water["sewageConsumption"] = ws.sewageConsumption;
                    water["fulfilledSewage"] = ws.fulfilledSewageConsumption;
                }
                var es = _world.GetOrCreateSystemManaged<global::Game.Simulation.ElectricityStatisticsSystem>();
                if (es != null)
                {
                    power["production"] = es.production;
                    power["consumption"] = es.consumption;
                    power["fulfilled"] = es.fulfilledConsumption;
                    power["batteryCapacity"] = es.batteryCapacity;
                }
            }
            catch (Exception e) { water["error"] = e.Message; }

            // ── (V5) city services, service coverage on roads, city statistics and land value ──
            var services = new JObject();
            try
            {
                int fireN = 0, policeN = 0, hospitalN = 0, schoolN = 0, garbageN = 0, deathcareN = 0, parkN = 0;
                float fireE = 0f, policeE = 0f, hospitalE = 0f, schoolE = 0f, garbageE = 0f, deathcareE = 0f, parkE = 0f;
                using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<global::Game.Buildings.Building>(), ComponentType.ReadOnly<global::Game.Buildings.Efficiency>(), ComponentType.Exclude<Deleted>(), ComponentType.Exclude<Temp>()))
                using (var ents = q.ToEntityArray(Allocator.Temp))
                {
                    for (int i = 0; i < ents.Length; i++)
                    {
                        var e = ents[i];
                        bool isFire = em.HasComponent<global::Game.Buildings.FireStation>(e);
                        bool isPolice = em.HasComponent<global::Game.Buildings.PoliceStation>(e);
                        bool isHospital = em.HasComponent<global::Game.Buildings.Hospital>(e);
                        bool isSchool = em.HasComponent<global::Game.Buildings.School>(e);
                        bool isGarbage = em.HasComponent<global::Game.Buildings.GarbageFacility>(e);
                        bool isDeathcare = em.HasComponent<global::Game.Buildings.DeathcareFacility>(e);
                        bool isPark = em.HasComponent<global::Game.Buildings.Park>(e);
                        if (!(isFire || isPolice || isHospital || isSchool || isGarbage || isDeathcare || isPark)) continue;
                        float eff = 1f;
                        var ef = em.GetBuffer<global::Game.Buildings.Efficiency>(e, true);
                        for (int k = 0; k < ef.Length; k++) eff *= math.max(0f, ef[k].m_Efficiency);
                        if (isFire) { fireN++; fireE += eff; }
                        if (isPolice) { policeN++; policeE += eff; }
                        if (isHospital) { hospitalN++; hospitalE += eff; }
                        if (isSchool) { schoolN++; schoolE += eff; }
                        if (isGarbage) { garbageN++; garbageE += eff; }
                        if (isDeathcare) { deathcareN++; deathcareE += eff; }
                        if (isPark) { parkN++; parkE += eff; }
                    }
                }
                services["fire"] = fireN; services["fireEfficiency"] = fireN > 0 ? fireE / fireN : 0f;
                services["police"] = policeN; services["policeEfficiency"] = policeN > 0 ? policeE / policeN : 0f;
                services["health"] = hospitalN; services["healthEfficiency"] = hospitalN > 0 ? hospitalE / hospitalN : 0f;
                services["education"] = schoolN; services["educationEfficiency"] = schoolN > 0 ? schoolE / schoolN : 0f;
                services["garbage"] = garbageN; services["garbageEfficiency"] = garbageN > 0 ? garbageE / garbageN : 0f;
                services["deathcare"] = deathcareN; services["deathcareEfficiency"] = deathcareN > 0 ? deathcareE / deathcareN : 0f;
                services["park"] = parkN; services["parkEfficiency"] = parkN > 0 ? parkE / parkN : 0f;
            }
            catch (Exception e) { services["error"] = e.Message; }

            var coverage = new JObject();
            try
            {
                // Game.Net.ServiceCoverage buffers on net edges; index = CoverageService:
                // 0 Healthcare, 1 FireRescue, 2 Police, 3 Park, 4 PostService, 5 Education, 6 EmergencyShelter, 7 Welfare
                int edges = 0;
                var covered = new int[8];
                var sum = new float[8];
                var peak = new float[8];
                using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<global::Game.Net.Edge>(), ComponentType.ReadOnly<global::Game.Net.ServiceCoverage>(), ComponentType.Exclude<Deleted>(), ComponentType.Exclude<Temp>()))
                using (var ents = q.ToEntityArray(Allocator.Temp))
                {
                    for (int i = 0; i < ents.Length; i++)
                    {
                        var b = em.GetBuffer<global::Game.Net.ServiceCoverage>(ents[i], true);
                        edges++;
                        for (int k = 0; k < math.min(8, b.Length); k++)
                        {
                            float c = math.csum(b[k].m_Coverage) * 0.5f;
                            if (c > 0.02f) { covered[k]++; sum[k] += c; peak[k] = math.max(peak[k], c); }
                        }
                    }
                }
                coverage["edges"] = edges;
                coverage["healthcare"] = new JArray(covered[0], covered[0] > 0 ? sum[0] / covered[0] : 0f, peak[0]);
                coverage["fire"] = new JArray(covered[1], covered[1] > 0 ? sum[1] / covered[1] : 0f, peak[1]);
                coverage["police"] = new JArray(covered[2], covered[2] > 0 ? sum[2] / covered[2] : 0f, peak[2]);
                coverage["park"] = new JArray(covered[3], covered[3] > 0 ? sum[3] / covered[3] : 0f, peak[3]);
                coverage["education"] = new JArray(covered[5], covered[5] > 0 ? sum[5] / covered[5] : 0f, peak[5]);
            }
            catch (Exception e) { coverage["error"] = e.Message; }

            var stats = new JObject();
            try
            {
                var cs = _world.GetOrCreateSystemManaged<global::Game.Simulation.CityStatisticsSystem>();
                if (cs != null)
                {
                    void Stat(string key, global::Game.City.StatisticType type)
                    {
                        try { stats[key] = cs.GetStatisticValue(type, 0); }
                        catch (Exception e) { stats[key] = "error " + e.GetType().Name; }
                    }
                    Stat("population", global::Game.City.StatisticType.Population);
                    Stat("households", global::Game.City.StatisticType.HouseholdCount);
                    Stat("money", global::Game.City.StatisticType.Money);
                    Stat("income", global::Game.City.StatisticType.Income);
                    Stat("expense", global::Game.City.StatisticType.Expense);
                    Stat("wellbeing", global::Game.City.StatisticType.Wellbeing);
                    Stat("wellbeingLevel", global::Game.City.StatisticType.WellbeingLevel);
                    Stat("health", global::Game.City.StatisticType.Health);
                    Stat("healthLevel", global::Game.City.StatisticType.HealthLevel);
                    Stat("movedIn", global::Game.City.StatisticType.CitizensMovedIn);
                    Stat("movedAway", global::Game.City.StatisticType.CitizensMovedAway);
                    Stat("workers", global::Game.City.StatisticType.WorkerCount);
                    Stat("unemployed", global::Game.City.StatisticType.Unemployed);
                    Stat("homeless", global::Game.City.StatisticType.HomelessCount);
                    Stat("serviceWorkers", global::Game.City.StatisticType.ServiceWorkers);
                    Stat("serviceMaxWorkers", global::Game.City.StatisticType.ServiceMaxWorkers);
                }
            }
            catch (Exception e) { stats["error"] = e.Message; }

            var land = new JObject();
            try
            {
                var lv = _world.GetOrCreateSystemManaged<global::Game.Simulation.LandValueSystem>();
                if (lv != null)
                {
                    var fld = typeof(global::Game.Simulation.CellMapSystem<global::Game.Simulation.LandValueCell>).GetField("m_Map", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
                    if (fld != null && fld.GetValue(lv) is global::Unity.Collections.NativeArray<global::Game.Simulation.LandValueCell> map && map.IsCreated)
                    {
                        float s = 0f, mx = 0f; int n = 0;
                        for (int i = 0; i < map.Length; i++)
                        {
                            float v = map[i].m_LandValue;
                            if (v > 0.01f) { s += v; n++; if (v > mx) mx = v; }
                        }
                        land["cells"] = map.Length;
                        land["valued"] = n;
                        land["average"] = n > 0 ? s / n : 0f;
                        land["max"] = mx;
                    }
                }
            }
            catch (Exception e) { land["error"] = e.Message; }

            return new JObject
            {
                ["buildings"] = _fixture.CountAllBuildings(),
                ["zoneCells"] = zoneCells,
                ["citizens"] = citizens,
                ["abandoned"] = abandoned,
                ["condemned"] = condemned,
                ["demand"] = demand,
                ["utilities"] = new JObject { ["pumps"] = pumps, ["outlets"] = outlets, ["plants"] = plants },
                ["utilityDebug"] = utilityDebug,
                ["waterNet"] = waterNet,
                ["powerNet"] = powerNet,
                ["shortage"] = new JObject
                {
                    ["consumers"] = consumers,
                    ["waterDisconnected"] = waterOff, ["sewageDisconnected"] = sewageOff, ["powerDisconnected"] = powerOff,
                    ["waterOffWanted"] = waterOffWanted, ["powerOffWanted"] = powerOffWanted,
                    ["waterOffSample"] = waterOffSample, ["powerOffSample"] = powerOffSample,
                    ["waterShort"] = shortWater, ["powerShort"] = shortPower,
                    ["wantedWater"] = wantedWater, ["wantedPower"] = wantedPower,
                },
                ["water"] = water,
                ["power"] = power,
                ["services"] = services,
                ["coverage"] = coverage,
                ["stats"] = stats,
                ["landValue"] = land,
            };
        }

        /// <summary>
        /// Grows the city: fast spawn at the configured speed (or plain speed 1 with real demand), until the building count
        /// has not changed for <paramref name="stableSec"/> s, at most <paramref name="seconds"/>. A non-positive
        /// <paramref name="stableSec"/> runs the full <paramref name="seconds"/> (long stability runs). Logs the city
        /// facts (buildings, zoned cells, citizens, abandoned/condemned, demand) every 5 s. Notes it when the simulation
        /// did not run (fewer sim frames than the minimum).
        /// </summary>
        private IEnumerator Grow(float seconds, string what, bool fast = true, float stableSec = 8f)
        {
            var sim = _world.GetOrCreateSystemManaged<SimulationSystem>();
            var spawn = _world.GetOrCreateSystemManaged<ZoneSpawnSystem>();
            int start = _fixture.CountAllBuildings();
            spawn.debugFastSpawn = fast;
            sim.selectedSpeed = fast ? _cfg.speed : 1f;
            float t0 = Time.realtimeSinceStartup, lastChange = t0;
            int last = start;
            uint f0 = sim.frameIndex;
            int polls = 0;
            JObject facts = null;
            while (Time.realtimeSinceStartup - t0 < seconds)
            {
                yield return Seconds(0.5f);
                int n = _fixture.CountAllBuildings();
                if (polls % 10 == 0)
                {
                    facts = GrowFacts();
                    string line = $"{what}: sim frame {sim.frameIndex} (+{sim.frameIndex - f0}), speed {sim.selectedSpeed}/{sim.smoothSpeed:F2}, {facts.ToString(Formatting.None)}";
                    Say(line);
                    if (polls % 120 == 0) Mod.Log.Info("Placemaker suite " + line);
                }
                polls++;
                if (n != last) { last = n; lastChange = Time.realtimeSinceStartup; }
                if (stableSec > 0f && Time.realtimeSinceStartup - lastChange > stableSec && Time.realtimeSinceStartup - t0 > stableSec && sim.frameIndex - f0 >= (uint)Math.Max(0, _cfg.growMinSimFrames)) break;
            }
            sim.selectedSpeed = 0f;
            spawn.debugFastSpawn = false;
            yield return Frames(10);
            Event("grow");
            uint frames = sim.frameIndex - f0;
            var endFacts = GrowFacts();
            var g = new JObject
            {
                ["seconds"] = Math.Round(Time.realtimeSinceStartup - t0, 1), ["buildingsBefore"] = start, ["buildingsAfter"] = (int)endFacts["buildings"],
                ["simFrames"] = frames, ["speed"] = fast ? _cfg.speed : 1f, ["fastSpawn"] = fast, ["demand"] = fast ? "bypassed (debug fast spawn: every zone grows regardless of demand)" : "real",
                ["factsAfter"] = endFacts,
            };
            if (frames < (uint)Math.Max(0, _cfg.growMinSimFrames)) g["failed"] = $"the simulation advanced only {frames} frames (minimum {_cfg.growMinSimFrames})";
            if ((int)endFacts["buildings"] == start) g["nothingGrew"] = true;
            _summary[what] = g;
            string summary = $"{what}: {g.ToString(Formatting.None)}";
            Say(summary);
            Mod.Log.Info("Placemaker suite " + summary);
        }

        // ───────────── scenario sets ─────────────

        private ScenarioSet LoadSet()
        {
            if (string.IsNullOrEmpty(_cfg.scenarioFile) || !File.Exists(_cfg.scenarioFile)) throw new Exception("scenario file missing: " + _cfg.scenarioFile);
            var doc = JObject.Parse(File.ReadAllText(_cfg.scenarioFile));
            CheckSetSchema(doc);
            return doc.ToObject<ScenarioSet>();
        }

        private void CheckSetSchema(JObject doc)
        {
            var bad = new JArray();
            foreach (var sc in (doc["scenarios"] as JArray ?? new JArray()).OfType<JObject>())
            {
                string e = Schema.CheckScenario(sc);
                if (e != null) bad.Add((string)sc["id"] + ": " + e);
                foreach (var step in (sc["steps"] as JArray ?? new JArray()).OfType<JObject>())
                {
                    e = Schema.CheckStep(step);
                    if (e != null) bad.Add((string)sc["id"] + ": " + e);
                }
            }
            if (bad.Count > 0) { _summary["schemaErrors"] = bad; Say("schema errors: " + bad.ToString(Formatting.None)); }
        }

        private List<Scenario> Expand(ScenarioSet set)
        {
            var r = new List<Scenario>();
            var catalog = new JArray();
            var shelf = Placemaker.Game.Recipes.RecipeStore.EnsureShelf();
            foreach (var g in GeneratorRegistry.All)
            {
                if (GeneratorRegistry.IsHidden(g)) continue;
                var grp = GeneratorGroups.Of(g);
                if (string.IsNullOrEmpty(grp)) continue;
                var options = new JArray();
                try
                {
                    foreach (var c in g.Controls ?? new List<ControlSchema>())
                    {
                        var o = new JObject { ["id"] = c.Id, ["kind"] = c.Kind.ToString() };
                        if (c.Kind == ControlKind.Slider) { o["min"] = c.Min; o["max"] = c.Max; o["step"] = c.Step; if (!string.IsNullOrEmpty(c.Unit)) o["unit"] = c.Unit; }
                        if (c.Options != null && c.Options.Count > 0) o["options"] = new JArray(c.Options.Select(x => x.Value));
                        if (c.Default != null) { try { o["default"] = JToken.FromObject(c.Default); } catch (Exception) { } }
                        options.Add(o);
                    }
                }
                catch (Exception) { }
                // (core) The central shelf (Recipes/shelf/*.json): the type's Make-row category, and what the picker hides. Hidden types
                // and styles can still be built here by id; "expand" (types, presets) leaves them out.
                var entry = new JObject { ["layer"] = g.Id, ["group"] = grp, ["category"] = shelf.CategoryOf(g.Id, grp), ["presets"] = new JArray(PresetIds(g)), ["options"] = options };
                if (shelf.IsTypeShelved(g.Id, grp)) entry["shelved"] = true;
                var hiddenStyles = PresetIds(g).Where(p => shelf.IsStyleShelved(g.Id, grp, p)).ToList();
                if (hiddenStyles.Count > 0) entry["shelvedStyles"] = new JArray(hiddenStyles);
                catalog.Add(entry);
            }
            _summary["catalogFile"] = "catalog.json";
            var categories = new JArray();
            foreach (var c in shelf.Categories)
            {
                var co = new JObject { ["id"] = c.Id, ["name"] = c.Name, ["order"] = c.Order, ["groups"] = new JArray(c.Groups) };
                if (c.Hidden) co["hidden"] = true;
                if (c.Types.Count > 0) co["types"] = new JArray(c.Types);
                categories.Add(co);
            }
            try { File.WriteAllText(Path.Combine(_out, "catalog.json"), new JObject { ["generatedBy"] = "the in-game suite from GeneratorRegistry", ["assembly"] = AssemblyVersion(), ["categories"] = categories, ["types"] = catalog }.ToString(Formatting.Indented)); } catch (Exception) { }
            foreach (var spec in set.scenarios)
            {
                string landError = null;
                Scenario Make(string id, string layer, string preset) => new Scenario
                {
                    Id = id, Layer = layer ?? "", Preset = preset ?? "", Site = spec.site ?? "any", BlockId = spec.block, Streets = spec.streets, SiteFallback = spec.siteFallback,
                    Draw = spec.draw, Values = spec.values ?? new List<ValueOverride>(), Seed = spec.seed, Note = spec.note ?? "", Steps = spec.steps, On = spec.on,
                    Pace = spec.pace, BuildWhen = spec.buildWhen, PreviewMode = spec.previewMode,
                    // every scenario with land gets its own plot
                    Plot = spec.land != null ? SuiteLand.Parse(spec.land, out landError) : null, LandError = landError,
                };
                if (spec.steps != null && string.IsNullOrEmpty(spec.expand))
                {
                    string sid = spec.id ?? ("script" + (r.Count + 1));
                    while (r.Any(x => x.Id == sid) || _byId.ContainsKey(sid)) sid += "+";
                    r.Add(Make(sid, spec.layer, spec.preset));
                    continue;
                }
                var items = new List<(string Layer, string Preset)>();
                switch ((spec.expand ?? "").ToLowerInvariant())
                {
                    case "presets":
                        // limit: the first N styles of EACH type
                        foreach (var g in Generators(spec))
                        {
                            var grpOf = GeneratorGroups.Of(g);
                            var ids = PresetIds(g).Where(p => (spec.skip == null || !spec.skip.Contains(p)) && !shelf.IsStyleShelved(g.Id, grpOf, p)).ToList();
                            if (spec.limit > 0) ids = ids.Take(spec.limit).ToList();
                            foreach (var p in ids) items.Add((g.Id, p));
                        }
                        break;
                    case "types":
                        foreach (var g in Generators(spec)) items.Add((g.Id, spec.preset ?? ""));
                        break;
                    default:
                        items.Add((spec.layer, spec.preset ?? ""));
                        break;
                }
                if (spec.limit > 0 && (spec.expand ?? "") != "presets" && items.Count > spec.limit) items = items.Take(spec.limit).ToList();
                foreach (var (layer, preset) in items)
                {
                    if (string.IsNullOrEmpty(layer)) continue;
                    string id = spec.id != null && items.Count == 1 ? spec.id : layer + "-" + (string.IsNullOrEmpty(preset) ? "default" : preset);
                    if (spec.draw != null && spec.id == null) id += "-small";
                    while (r.Any(x => x.Id == id) || _byId.ContainsKey(id)) id += "+";
                    var sc = Make(id, layer, preset);
                    if (spec.steps != null)
                    {
                        // a template: "type" without a layer takes the expanded type and preset
                        sc.Steps = spec.steps.Select(x => (JObject)x.DeepClone()).ToList();
                        foreach (var st in sc.Steps.Where(x => (string)x["do"] == "type" && x["layer"] == null)) { st["layer"] = layer; if (st["preset"] == null) st["preset"] = preset; }
                    }
                    r.Add(sc);
                }
            }
            return r;
        }

        private static IEnumerable<IAreaGenerator> Generators(ScenarioSpec spec)
        {
            foreach (var g in GeneratorRegistry.All)
            {
                if (GeneratorRegistry.IsHidden(g)) continue;
                var grp = GeneratorGroups.Of(g);
                if (!string.IsNullOrEmpty(spec.layer)) { if (g.Id == spec.layer) yield return g; continue; }
                if (!string.IsNullOrEmpty(spec.group)) { if (grp == spec.group) yield return g; continue; }   // a group named on purpose: hidden types too
                if (!string.IsNullOrEmpty(grp) && !Placemaker.Core.Tool.Shelf.Current.IsTypeShelved(g.Id, grp)) yield return g;   // "types": every type offered in the Make row (the shelf's hidden ones left out)
            }
        }

        private static List<string> PresetIds(IAreaGenerator g)
        {
            var r = new List<string>();
            try { if (g.Presets != null) foreach (var p in g.Presets) if (p != null && !string.IsNullOrEmpty(p.Id) && !r.Contains(p.Id)) r.Add(p.Id); }
            catch (Exception) { }
            return r;
        }

        // ───────────── the tool ─────────────

        private IEnumerator OpenTool()
        {
            if (!_tool.IsActive) _tool.Toggle();
            yield return Until(() => _tool.IsActive, 10f, "tool open");
            yield return Frames(3);
        }

        private IEnumerator CloseTool()
        {
            if (_tool.IsActive) _tool.Close();
            yield return Until(() => !_tool.IsActive, 5f, "tool closed");
            if (_tool.IsActive) _tool.Close();
            yield return Frames(5);
        }

        private static string LayerAliasesCanonical(string layer)
        {
            try { return Placemaker.Core.Layers.Common.LayerAliases.Canonical(layer); } catch (Exception) { return layer; }
        }
    }
}
