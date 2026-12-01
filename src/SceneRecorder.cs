using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;
using AssetDatabases;
using BepInEx;
using BepInEx.Configuration;
using Engine.Common.Services;
using Engine.Impl.Services;
using Engine.Services.Engine.Assets;
using Engine.Source.Components;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Profiling;
using UnityEngine.SceneManagement;

namespace Pathologic2WorldTuner
{
    /// <summary>
    /// Records what the game loads while you walk, to find out what makes the hitches and what would be worth loading ahead.
    /// How the game loads a house or district [code]: StaticModelComponent -> AssetLoader.CreateSceneAsset -> SceneAsset.Update
    /// -> AssetDatabaseBuild.LoadSceneAsync (SceneManager.LoadSceneAsync, additive) -> sceneLoaded -> StaticModelComponent.OnLoad
    /// binds the game's entities to the scene objects one per frame. Unloading: SceneAsset.Update -> SceneManager.UnloadSceneAsync.
    /// Street NPCs and props come from prefabs: Resources.LoadAsync, then DynamicModelComponent.OnLoad instantiates them.
    /// The hooks are installed only while recording (own Harmony instance). Output: BepInEx\WorldTunerRecordings\&lt;time&gt;\
    /// frames.csv (every frame and what ran in it), events.csv, scenes.csv (per scene, written every 30 s and on stop), scripts.csv.
    /// </summary>
    [DefaultExecutionOrder(-31999)]
    internal sealed class SceneRecorder : MonoBehaviour
    {
        internal static ConfigEntry<bool> ScanAssets, PhaseTiming;
        internal static ConfigEntry<KeyboardShortcut> Key;

        internal static bool Recording { get; private set; }
        internal static string Folder { get; private set; }
        internal static float StartedAt;
        internal static int LoadsSeen, UnloadsSeen, HitchesSeen, SpikesSeen, UiSpikesSeen;

        // ---------------------------------------------------------------- game windows (map, inventory, ...)
        // Opening and closing a window costs 10-30 ms of scripts (110 ms the first time): those frames are marked so that
        // they can be told apart from what happens while walking. UIService.Active / IsTransition are read once a frame.
        private static UIService ui;
        private static float nextUiLookup;
        private static string lastWindow = "";
        private static int windowChangedFrame = -1000;
        internal const int UiFrames = 10; // frames after a window change that count as "window"

        private static string WindowState(int frame, out bool uiFrame)
        {
            if (Time.unscaledTime >= nextUiLookup)
            {
                nextUiLookup = Time.unscaledTime + 1f;
                try
                {
                    ui = ServiceLocator.GetService<UIService>();
                }
                catch
                {
                    ui = null;
                }
            }
            string name = "";
            bool transition = false;
            try
            {
                if (ui != null && ui.IsInitialize)
                {
                    object active = ui.Active;
                    name = active != null ? active.GetType().Name : "";
                    transition = ui.IsTransition;
                }
            }
            catch
            {
            }
            if (name != lastWindow)
            {
                Event("window", name, 0, "was " + (lastWindow.Length > 0 ? lastWindow : "none"), false);
                lastWindow = name;
                windowChangedFrame = frame;
            }
            if (transition)
            {
                windowChangedFrame = frame;
            }
            uiFrame = transition || frame - windowChangedFrame <= UiFrames;
            return transition ? name + " (switching)" : name;
        }
        internal static string LastError;

        private static SceneRecorder instance;
        private static Harmony harmony;

        // ---------------------------------------------------------------- per-frame bucket
        private sealed class Bucket
        {
            public int Frame = -1;
            public double LoaderMs, BindMs, SyncLoadMs, InstantiateMs, ScanMs, RequestMs, UnloadCallMs;
            public int Loaded, Unloaded, Requests, PrefabRequests, SyncLoads, Instantiates, SoundOn, SoundOff, StreamOn, StreamOff;
            public readonly List<string> LoadedPaths = new List<string>();
            public readonly List<string> UnloadedPaths = new List<string>();
            public readonly StringBuilder Notes = new StringBuilder();
            // Scene components waking up or going away (Awake/OnEnable/Start/OnDisable/OnDestroy), by hooked method index.
            public readonly List<int> WakeIdx = new List<int>();
            public double[] WakeMsBy = new double[0];
            public int[] WakeCallsBy = new int[0];
            public double WakeMs;
            public readonly FrameTimes Sys = new FrameTimes(); // the game's systems (IUpdatable.ComputeUpdate), self time

            public void Reset(int frame)
            {
                Frame = frame;
                foreach (int i in WakeIdx) { WakeMsBy[i] = 0; WakeCallsBy[i] = 0; }
                WakeIdx.Clear();
                WakeMs = 0;
                Sys.Reset();
                LoaderMs = BindMs = SyncLoadMs = InstantiateMs = ScanMs = RequestMs = UnloadCallMs = 0;
                Loaded = Unloaded = Requests = PrefabRequests = SyncLoads = Instantiates = SoundOn = SoundOff = StreamOn = StreamOff = 0;
                LoadedPaths.Clear();
                UnloadedPaths.Clear();
                Notes.Length = 0;
            }
        }

        private static Bucket cur = new Bucket(), prev = new Bucket();

        private static Bucket B
        {
            get
            {
                int f = Time.frameCount;
                if (cur.Frame != f)
                {
                    Bucket t = prev;
                    prev = cur;
                    cur = t;
                    cur.Reset(f);
                }
                return cur;
            }
        }

        // ---------------------------------------------------------------- per-scene summary
        private sealed class SceneStats
        {
            public string Path, Kind;
            public int Loads, Unloads, Scans;
            public double LatencySum, LatencyMax;
            public double LoadFrameMax, LoadFrameFirst = -1, LoadExtraSum;
            public double UnloadFrameMax, UnloadCallMax;
            public double BindSum, BindMaxFrame, BindCur;
            public int BindFramesCur, BindFramesSum, BindsDone;
            public int Objects, Renderers, Materials, Scripts, ScriptTypes;
            public int NewTextures, NewMeshes, NewMaterials, NewAudio, NewVariants;
            public long NewTextureBytes, NewMeshBytes, NewAudioBytes;
            public double ScanMs;
            public float RequestedAt = -1f;
        }

        private static readonly Dictionary<string, SceneStats> scenes = new Dictionary<string, SceneStats>();
        private static readonly Dictionary<string, int> prefabRequests = new Dictionary<string, int>();

        // Assets that were in memory: instance ids (no references, so nothing is kept alive), rebuilt after every unload of unused assets.
        private static readonly HashSet<int> seenTextures = new HashSet<int>(), seenMeshes = new HashSet<int>(),
            seenMaterials = new HashSet<int>(), seenAudio = new HashSet<int>();
        private static readonly HashSet<string> seenVariants = new HashSet<string>();
        private static bool rebaselinePending;
        private static int rebaselineAtFrame;

        private struct PendingScan
        {
            public Scene Scene;
            public string Path;
            public int Frame;
        }

        private static readonly Queue<PendingScan> scanQueue = new Queue<PendingScan>();

        // ---------------------------------------------------------------- output
        private static StreamWriter framesOut, eventsOut;
        private static readonly double TickMs = 1000.0 / Stopwatch.Frequency;
        private static long lastFrameTs;
        private static float nextFlush, nextSummary;
        private static int lastGc;
        private static bool lastCleanup;
        private static readonly float[] recent = new float[121];
        private static int recentCount, recentPos;
        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        internal static void BindConfig(ConfigFile cfg)
        {
            ScanAssets = cfg.Bind("Recorder", "ScanAssets", true,
                "While recording, list each loaded scene's objects, scripts, textures, meshes, materials and shader variants " +
                "(a few frames after the scene appears; the time it takes is written in its own column).");
            Key = cfg.Bind("Recorder", "Key", KeyboardShortcut.Empty, "Key to start and stop recording without the window (none by default).");
            PhaseTiming = cfg.Bind("Recorder", "FramePhases", true,
                "While recording, split every frame into the engine's steps (physics, scripts, animation, rendering, asset " +
                "loading...) and name the steps that made each long frame long (phases.csv, the spike column of frames.csv).");
        }

        // ---------------------------------------------------------------- frame phases
        // Columns of frames.csv: a group is the sum of its segments (by top-level system or by name).
        private static readonly string[] GroupColumns =
        {
            "wait_ms", "early_ms", "preload_ms", "fixed_ms", "physics_ms", "update_ms", "scripts_ms", "coroutines_ms",
            "prelate_ms", "animation_ms", "late_scripts_ms", "postlate_ms", "render_ms", "present_ms", "other_ms"
        };

        private static int[][] groups; // segment indices per column
        private static double[] ema = new double[0]; // typical time of each segment, from frames that are not spikes
        private static double[] spikeExcess = new double[0], segSum = new double[0], segMax = new double[0];
        private static int[] spikeMain = new int[0], spikeInvolved = new int[0];
        private static long phaseFrames;
        private static readonly List<int> order = new List<int>();

        private static void PreparePhases()
        {
            int n = FramePhases.Count + FramePhases.Extra;
            ema = new double[n];
            spikeExcess = new double[n];
            segSum = new double[n];
            segMax = new double[n];
            spikeMain = new int[n];
            spikeInvolved = new int[n];
            phaseFrames = 0;
            groups = new int[GroupColumns.Length][];
            groups[0] = Seg("TimeUpdate.WaitForLastPresentationAndUpdateTime");
            groups[1] = Top("EarlyUpdate");
            groups[2] = Seg("EarlyUpdate.UpdatePreloading");
            groups[3] = Top("FixedUpdate");
            groups[4] = Seg("FixedUpdate.PhysicsFixedUpdate");
            groups[5] = Top("Update"); // without the recorder's own listing (separate slot)
            groups[6] = Seg("Update.ScriptRunBehaviourUpdate");
            groups[7] = Seg("Update.ScriptRunDelayedDynamicFrameRate");
            groups[8] = Top("PreLateUpdate");
            groups[9] = Seg("PreLateUpdate.DirectorUpdateAnimationBegin", "PreLateUpdate.DirectorUpdateAnimationEnd");
            groups[10] = Seg("PreLateUpdate.ScriptRunBehaviourLateUpdate");
            groups[11] = Top("PostLateUpdate");
            groups[12] = Seg("PostLateUpdate.FinishFrameRendering");
            groups[13] = Seg("PostLateUpdate.PresentAfterDraw");
            var other = new List<int>();
            for (int i = 0; i < FramePhases.Count; i++)
            {
                string p = FramePhases.Phase[i];
                if (p != "EarlyUpdate" && p != "FixedUpdate" && p != "Update" && p != "PreLateUpdate" && p != "PostLateUpdate" &&
                    FramePhases.Names[i] != "TimeUpdate.WaitForLastPresentationAndUpdateTime")
                {
                    other.Add(i);
                }
            }
            groups[14] = other.ToArray();
            audioSeg = FramePhases.Find("PostLateUpdate.UpdateAudio");
            AudioSpikesSeen = 0;
        }

        private static int[] Seg(params string[] names)
        {
            var l = new List<int>();
            foreach (string n in names)
            {
                int i = FramePhases.Find(n);
                if (i >= 0) l.Add(i);
            }
            return l.ToArray();
        }

        private static int[] Top(string phase)
        {
            var l = new List<int>();
            for (int i = 0; i < FramePhases.Count; i++)
            {
                if (FramePhases.Phase[i] == phase) l.Add(i);
            }
            return l.ToArray();
        }

        /// <summary>From the player loop marker at the start of a frame: the frame that has just ended.</summary>
        private static void OnLoopFrame(double[] seg, int fixedSteps, double total, int frame)
        {
            if (!Recording) return;
            Bucket b = cur.Frame == frame ? cur : prev.Frame == frame ? prev : null;
            if (b != null)
            {
                // The recorder lists scene assets inside its own Update: move that time out of the game's script update.
                int scripts = groups[6].Length > 0 ? groups[6][0] : -1;
                if (scripts >= 0 && b.ScanMs > 0)
                {
                    double moved = Math.Min(seg[scripts], b.ScanMs);
                    seg[scripts] -= moved;
                    seg[FramePhases.ScanSlot] += moved;
                }
            }
            CloseFrame(frame, (float)total, b, seg, fixedSteps);
            if (b != null)
            {
                b.Frame = -2; // closed: events that still arrive with this frame number start a new (unwritten) bucket
            }
        }

        internal static void Attach(GameObject host)
        {
            instance = host.AddComponent<SceneRecorder>();
            instance.enabled = false;
        }

        internal static void Toggle()
        {
            if (Recording)
            {
                Stop();
            }
            else
            {
                Start();
            }
        }

        internal static void Start()
        {
            if (Recording || instance == null)
            {
                return;
            }
            LastError = null;
            try
            {
                Folder = Path.Combine(Path.Combine(Paths.BepInExRootPath, "WorldTunerRecordings"), DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss"));
                Directory.CreateDirectory(Folder);
                framesOut = new StreamWriter(Path.Combine(Folder, "frames.csv"), false, new UTF8Encoding(false), 1 << 16);
                RenderStats.Start(Folder);
                eventsOut = new StreamWriter(Path.Combine(Folder, "events.csv"), false, new UTF8Encoding(false), 1 << 16);
                framesOut.WriteLine("frame,clock,t_s,frame_ms," + string.Join(",", GroupColumns) + ",fixed_steps," +
                                    "loader_ms,bind_ms,sync_load_ms,spawn_ms,recorder_scan_ms," +
                                    "scene_requests,scenes_loaded,scenes_unloaded,resource_requests,sync_loads,spawns,sound_on,sound_off,stream_on,stream_off,components_ms,systems_ms,mem_mono_mb,mem_unity_mb,mem_textures_mb,gc,cleanup,window,window_change,spike,notes");
                eventsOut.WriteLine("clock,t_s,frame,game_time,kind,name,ms,info,x,y,z");
            }
            catch (Exception e)
            {
                LastError = e.Message;
                Plugin.Log.LogError("Recorder: cannot create the output files: " + e);
                CloseFiles();
                return;
            }

            scenes.Clear();
            prefabRequests.Clear();
            scanQueue.Clear();
            seenVariants.Clear();
            LoadsSeen = UnloadsSeen = HitchesSeen = SpikesSeen = UiSpikesSeen = 0;
            lastWindow = "";
            windowChangedFrame = -1000;
            recentCount = recentPos = 0;
            Rebaseline();

            string phases = "off";
            if (PhaseTiming.Value && FramePhases.Install())
            {
                PreparePhases();
                FramePhases.FrameDone = OnLoopFrame;
                phases = $"{FramePhases.Count} markers";
            }
            else
            {
                groups = null;
            }

            // PatchAll(type) handles only that class, not its nested ones: every hook class is patched on its own, so one
            // failure (a game update) loses only its part of the data.
            harmony = harmony ?? new Harmony(Plugin.Guid + ".recorder");
            var hooked = new List<string>();
            foreach (Type t in typeof(RecorderPatches).GetNestedTypes(BindingFlags.NonPublic | BindingFlags.Public))
            {
                try
                {
                    harmony.CreateClassProcessor(t).Patch();
                    hooked.Add(t.Name);
                }
                catch (Exception e)
                {
                    Plugin.Log.LogError($"Recorder: hook {t.Name} failed, the recording will miss that part: {e}");
                    Event("error", t.Name, 0, e.GetType().Name + ": " + e.Message, false);
                }
            }
            Plugin.Log.LogInfo("Recorder: hooks " + string.Join(", ", hooked.ToArray()));

            Recording = true;
            StartedAt = Time.realtimeSinceStartup;
            MemStartUnity = -1;
            nextMemory = 0f;
            lastFrameTs = Stopwatch.GetTimestamp();
            lastGc = GC.CollectionCount(0);
            lastCleanup = MemoryTweaks.CleanupRunning;
            nextFlush = Time.unscaledTime + 5f;
            // The first summary 1 s in, not 30 s: writing it the first time (compiling that code, creating the files) took
            // ~7 ms on the main thread, which showed up as a script hitch at ~28 s of every recording. The first seconds
            // are left out of the analysis anyway.
            nextSummary = Time.unscaledTime + 1f;
            cur.Reset(Time.frameCount);
            prev.Reset(-1);
            instance.enabled = true;
            Event("start", Application.version, 0, $"scan assets: {ScanAssets.Value}; frame phases: {phases}; baseline: {seenTextures.Count} textures, " +
                $"{seenMeshes.Count} meshes, {seenMaterials.Count} materials, {seenAudio.Count} audio clips in memory", true);
            Plugin.ShowMessage("Recording loads: " + Folder);
        }

        internal static void Stop()
        {
            if (!Recording)
            {
                return;
            }
            Recording = false;
            FramePhases.FrameDone = null;
            FramePhases.Uninstall();
            if (instance != null)
            {
                instance.enabled = false;
            }
            try
            {
                harmony?.UnpatchSelf();
            }
            catch (Exception e)
            {
                Plugin.Log.LogError("Recorder: unpatching failed: " + e);
            }
            Event("stop", "", 0, $"{LoadsSeen} scenes loaded, {UnloadsSeen} unloaded, {SpikesSeen} spikes, {HitchesSeen} hitches; " +
                $"Unity memory {MemStartUnity / 1048576} MB at the start, {Profiler.GetTotalAllocatedMemoryLong() / 1048576} MB now", false);
            WriteSummary();
            CloseFiles();
            scanQueue.Clear();
            Plugin.ShowMessage($"Recording stopped: {LoadsSeen} scenes loaded, {HitchesSeen} hitches. Files: {Folder}");
        }

        private static void CloseFiles()
        {
            try { framesOut?.Dispose(); } catch { }
            RenderStats.Stop();
            try { eventsOut?.Dispose(); } catch { }
            framesOut = eventsOut = null;
        }

        private void OnDestroy()
        {
            if (Recording)
            {
                Stop();
            }
        }

        // ---------------------------------------------------------------- frame loop

        private void Update()
        {
            RenderStats.Sample();
            long now = Stopwatch.GetTimestamp();
            float ms = (float)((now - lastFrameTs) * TickMs);
            lastFrameTs = now;
            int frame = Time.frameCount;

            Bucket b = B; // rolls the buckets: prev is now the frame that has just ended (if anything happened in it)
            if (!FramePhases.Active) // otherwise frames are closed by the player loop marker at the start of the next frame
            {
                try
                {
                    CloseFrame(frame - 1, ms, prev.Frame == frame - 1 ? prev : null, null, 0);
                }
                catch (Exception e)
                {
                    Plugin.LogOnce("recorder.frame", "Recorder: " + e);
                }
            }

            if (rebaselinePending && frame >= rebaselineAtFrame && !MemoryTweaks.CleanupRunning)
            {
                rebaselinePending = false;
                Rebaseline();
                Event("rebaseline", "", 0, $"{seenTextures.Count} textures, {seenMeshes.Count} meshes in memory after unloading unused assets", false);
            }

            if (scanQueue.Count > 0 && scanQueue.Peek().Frame + 3 <= frame)
            {
                PendingScan p = scanQueue.Dequeue();
                long t0 = Stopwatch.GetTimestamp();
                try
                {
                    if (p.Scene.IsValid() && p.Scene.isLoaded)
                    {
                        Scan(p.Scene, p.Path);
                    }
                }
                catch (Exception e)
                {
                    Plugin.LogOnce("recorder.scan", "Recorder: scene scan failed: " + e);
                }
                double scanMs = (Stopwatch.GetTimestamp() - t0) * TickMs;
                b.ScanMs += scanMs;
                if (scenes.TryGetValue(p.Path, out SceneStats s))
                {
                    s.ScanMs += scanMs;
                }
            }

            if (Time.unscaledTime >= nextFlush)
            {
                nextFlush = Time.unscaledTime + 5f;
                framesOut?.Flush();
                eventsOut?.Flush();
            }
            if (Time.unscaledTime >= nextSummary)
            {
                nextSummary = Time.unscaledTime + 30f;
                WriteSummary();
            }
        }

        private static void CloseFrame(int frame, float ms, Bucket b, double[] seg, int fixedSteps)
        {
            int gc = GC.CollectionCount(0);
            int gcDelta = gc - lastGc;
            lastGc = gc;
            bool cleanup = MemoryTweaks.CleanupRunning;
            if (cleanup != lastCleanup)
            {
                Event(cleanup ? "cleanup-start" : "cleanup-end", "", 0, "the game's memory cleanup", false);
                if (!cleanup)
                {
                    RequestRebaseline();
                }
            }
            bool cleanupFrame = cleanup || lastCleanup;
            lastCleanup = cleanup;

            float baseline = Median();
            Push(ms);

            // A spike: clearly longer than the frames around it (the rule used for the first recording), or over the hitch threshold.
            bool hitch = ms >= HitchMonitor.ThresholdMs.Value && frame > 1;
            bool spike = recentCount > 20 && (ms >= Math.Max(2f * baseline, baseline + 8f) || hitch);
            string window = WindowState(frame, out bool uiFrame);
            string breakdown = seg != null ? Phases(seg, spike, uiFrame) : "";

            if (framesOut != null)
            {
                StringBuilder sb = Line;
                sb.Length = 0;
                sb.Append(frame).Append(',').Append(DateTime.Now.ToString("HH:mm:ss.fff", Inv)).Append(',')
                    .Append(F(Time.realtimeSinceStartup - StartedAt, "0.000")).Append(',').Append(F(ms, "0.00")).Append(',');
                for (int g = 0; g < GroupColumns.Length; g++)
                {
                    if (seg != null && groups != null)
                    {
                        double v = 0;
                        foreach (int i in groups[g]) v += seg[i];
                        sb.Append(F(v));
                    }
                    sb.Append(',');
                }
                sb.Append(seg != null ? fixedSteps.ToString(Inv) : "").Append(',');
                if (b != null)
                {
                    sb.Append(F(b.LoaderMs)).Append(',').Append(F(b.BindMs)).Append(',').Append(F(b.SyncLoadMs)).Append(',')
                        .Append(F(b.InstantiateMs)).Append(',').Append(F(b.ScanMs)).Append(',')
                        .Append(b.Requests).Append(',').Append(b.Loaded).Append(',').Append(b.Unloaded).Append(',')
                        .Append(b.PrefabRequests).Append(',').Append(b.SyncLoads).Append(',').Append(b.Instantiates).Append(',')
                        .Append(b.SoundOn).Append(',').Append(b.SoundOff).Append(',').Append(b.StreamOn).Append(',').Append(b.StreamOff).Append(',')
                        .Append(F(b.WakeMs)).Append(',').Append(F(b.Sys.Total)).Append(',');
                }
                else
                {
                    sb.Append("0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,");
                }
                MemoryColumns(sb);
                sb.Append(gcDelta).Append(',').Append(cleanupFrame ? 1 : 0).Append(',')
                    .Append(Csv(window)).Append(',').Append(uiFrame ? 1 : 0).Append(',');
                sb.Append(Csv(breakdown)).Append(',');
                if (b != null && b.Notes.Length > 0)
                {
                    sb.Append(Csv(b.Notes.ToString()));
                }
                framesOut.WriteLine(sb.ToString());
            }

            string components = b != null && b.WakeIdx.Count > 0 ? WakeFrame(b, spike && !uiFrame) : "";
            RecorderPatches.WakeHooks.ResetDepth();
            string systems = b != null && b.Sys.Idx.Count > 0 ? Systems.Frame(b.Sys, spike && !uiFrame, 0.5, 8) : "";
            RecorderPatches.SystemHooks.ResetDepth();

            if (b != null)
            {
                foreach (string path in b.LoadedPaths)
                {
                    SceneStats s = Stats(path);
                    if (s.LoadFrameFirst < 0)
                    {
                        s.LoadFrameFirst = ms;
                    }
                    s.LoadFrameMax = Math.Max(s.LoadFrameMax, ms);
                    s.LoadExtraSum += Math.Max(0f, ms - baseline);
                }
                foreach (string path in b.UnloadedPaths)
                {
                    SceneStats s = Stats(path);
                    s.UnloadFrameMax = Math.Max(s.UnloadFrameMax, ms);
                }
            }

            if (hitch)
            {
                HitchesSeen++;
            }
            if (spike)
            {
                SpikesSeen++;
                if (uiFrame) UiSpikesSeen++;
                string what = b == null ? "nothing hooked ran"
                    : FormattableString.Invariant($"loader {b.LoaderMs:0.0} ms (binding {b.BindMs:0.0}), sync loads {b.SyncLoadMs:0.0} ms, ") +
                      FormattableString.Invariant($"spawns {b.InstantiateMs:0.0} ms, recorder scan {b.ScanMs:0.0} ms; scenes loaded {b.Loaded}, unloaded {b.Unloaded}");
                if (gcDelta > 0) what += $"; garbage collection x{gcDelta}";
                if (cleanupFrame) what += "; game memory cleanup";
                if (seg != null) what += $"; fixed steps {fixedSteps}";
                if (uiFrame) what += "; window opened or closed: " + window;
                if (breakdown.Length > 0) what += "; longer than usual: " + breakdown;
                if (components.Length > 0) what += "; scene components: " + components;
                if (systems.Length > 0) what += "; game systems: " + systems;
                Event(hitch ? "hitch" : "spike", "", ms, what + FormattableString.Invariant($"; typical frame {baseline:0.0} ms"), true);
                if (seg != null && audioSeg >= 0 && seg[audioSeg] - ema[audioSeg] >= 2.0)
                {
                    AudioStarts(seg[audioSeg] - ema[audioSeg]);
                }
            }
        }

        // ---------------------------------------------------------------- audio
        // PostLateUpdate.UpdateAudio caused about half of the spike time while walking (second walk, 2026-11-29), mostly when
        // a district scene appears, and the game's own sound log does not show those sounds. After such a frame the active
        // audio sources that have just started (or whose clip is still loading) are listed. FindObjectsByType is slow, but runs
        // only after such a spike, outside the measured frame.
        private static int audioSeg = -1;
        internal static int AudioSpikesSeen;

        private static void AudioStarts(double excess)
        {
            AudioSpikesSeen++;
            AudioSource[] all;
            try
            {
                all = UnityEngine.Object.FindObjectsByType<AudioSource>(FindObjectsSortMode.None);
            }
            catch (Exception e)
            {
                Plugin.LogOnce("recorder.audio", "Recorder: listing audio sources failed: " + e);
                return;
            }
            int playing = 0, started = 0;
            var names = new Dictionary<string, int>();
            foreach (AudioSource s in all)
            {
                if (s == null || !s.isActiveAndEnabled) continue;
                bool isPlaying = s.isPlaying;
                if (isPlaying) playing++;
                AudioClip c = s.clip;
                bool loading = c != null && c.loadState == AudioDataLoadState.Loading;
                if (!(isPlaying && s.time <= 0.3f) && !loading) continue;
                started++;
                string scene = s.gameObject.scene.name;
                string key = c == null ? "(no clip)" :
                    c.name + " [" + c.loadType + (c.loadInBackground ? ", background" : "") + ", " + c.loadState + ", " +
                    F(c.length, "0.0") + " s" + (s.loop ? ", loop" : "") + (s.playOnAwake ? ", play on awake" : "") + "]";
                key = key + " in " + scene + "/" + s.gameObject.name;
                names.TryGetValue(key, out int n);
                names[key] = n + 1;
            }
            var list = new List<KeyValuePair<string, int>>(names);
            list.Sort((a, c) => c.Value.CompareTo(a.Value));
            var sb = new StringBuilder();
            for (int i = 0; i < list.Count && i < 10; i++)
            {
                if (sb.Length > 0) sb.Append("; ");
                sb.Append(list[i].Value > 1 ? list[i].Value + "x " : "").Append(list[i].Key);
            }
            if (list.Count > 10) sb.Append("; and ").Append(list.Count - 10).Append(" more");
            Event("audio", "", excess, $"{all.Length} audio sources, {playing} playing, {started} just started or loading: " + sb, false);
        }

        /// <summary>
        /// Per-segment statistics; for a spike, the segments that took longer than usual (time over their typical time,
        /// then the time itself), the largest first. Typical = moving average over frames that are not spikes.
        /// </summary>
        private static string Phases(double[] seg, bool spike, bool uiFrame)
        {
            int n = seg.Length;
            phaseFrames++;
            bool first = phaseFrames == 1;
            for (int i = 0; i < n; i++)
            {
                segSum[i] += seg[i];
                if (seg[i] > segMax[i]) segMax[i] = seg[i];
            }
            if (uiFrame && !first)
            {
                // A game window opening or closing: named in frames.csv, but kept out of the typical times and of
                // phases.csv, which describe walking.
                return spike ? Breakdown(seg) : "";
            }
            if (!spike || first)
            {
                for (int i = 0; i < n; i++)
                {
                    ema[i] = first ? seg[i] : ema[i] * 0.97 + seg[i] * 0.03;
                }
                return "";
            }
            int main = -1;
            double best = 0;
            for (int i = 0; i < n; i++)
            {
                double ex = seg[i] - ema[i];
                if (ex <= 0) continue;
                spikeExcess[i] += ex;
                if (ex >= 2.0) spikeInvolved[i]++;
                if (ex > best)
                {
                    best = ex;
                    main = i;
                }
            }
            if (main >= 0) spikeMain[main]++;
            return Breakdown(seg);
        }

        /// <summary>The segments over their typical time by 0.5 ms or more, the largest first: "step +extra (time)".</summary>
        private static string Breakdown(double[] seg)
        {
            order.Clear();
            for (int i = 0; i < seg.Length; i++)
            {
                if (seg[i] - ema[i] >= 0.5) order.Add(i);
            }
            order.Sort((a, c) => (seg[c] - ema[c]).CompareTo(seg[a] - ema[a]));
            var sb = new StringBuilder();
            for (int k = 0; k < order.Count && k < 6; k++)
            {
                int i = order[k];
                if (sb.Length > 0) sb.Append("; ");
                sb.Append(FramePhases.Names[i]).Append(" +").Append(F(seg[i] - ema[i], "0.0")).Append(" (").Append(F(seg[i], "0.0")).Append(')');
            }
            return sb.ToString();
        }

        private static readonly StringBuilder Line = new StringBuilder(256);

        private static void Push(float ms)
        {
            recent[recentPos] = ms;
            recentPos = (recentPos + 1) % recent.Length;
            if (recentCount < recent.Length) recentCount++;
        }

        private static readonly float[] sorted = new float[121];

        private static float Median()
        {
            if (recentCount == 0) return 0f;
            Array.Copy(recent, sorted, recentCount);
            Array.Sort(sorted, 0, recentCount);
            return sorted[recentCount / 2];
        }

        // ---------------------------------------------------------------- events from the game

        internal static void OnSceneLoaded(Scene scene)
        {
            if (!Recording) return;
            string path = scene.path;
            Bucket b = B;
            b.Loaded++;
            b.LoadedPaths.Add(path);
            Note(b, "+" + scene.name);
            LoadsSeen++;
            SceneStats s = Stats(path);
            s.Loads++;
            string info = "";
            if (s.RequestedAt >= 0f)
            {
                double latency = Time.realtimeSinceStartup - s.RequestedAt;
                s.LatencySum += latency;
                s.LatencyMax = Math.Max(s.LatencyMax, latency);
                s.RequestedAt = -1f;
                info = FormattableString.Invariant($"{latency:0.000} s after the request");
            }
            else
            {
                info = "not requested through the game's loader";
            }
            Event("loaded", path, 0, info + "; load #" + s.Loads, true);
            if (ScanAssets.Value)
            {
                scanQueue.Enqueue(new PendingScan { Scene = scene, Path = path, Frame = Time.frameCount });
            }
        }

        internal static void OnSceneUnloaded(Scene scene)
        {
            if (!Recording) return;
            string path = scene.path;
            Bucket b = B;
            b.Unloaded++;
            b.UnloadedPaths.Add(path);
            Note(b, "-" + scene.name);
            UnloadsSeen++;
            Stats(path).Unloads++;
            Event("unloaded", path, 0, "", false);
        }

        internal static void OnSceneRequested(string path, double callMs)
        {
            Bucket b = B;
            b.Requests++;
            b.RequestMs += callMs;
            SceneStats s = Stats(path);
            s.RequestedAt = Time.realtimeSinceStartup;
            Event("request", path, callMs, "", true);
        }

        internal static void OnUnloadRequested(string path, double callMs)
        {
            Bucket b = B;
            b.UnloadCallMs += callMs;
            SceneStats s = Stats(path);
            s.UnloadCallMax = Math.Max(s.UnloadCallMax, callMs);
            if (s.BindCur > 0 || s.BindFramesCur > 0)
            {
                FinishBind(s, "unloaded before binding finished");
            }
            Event("unload-request", path, callMs, "", true);
        }

        internal static void OnLoaderUpdate(double ms)
        {
            B.LoaderMs += ms;
        }

        internal static void OnBindStep(string path, double ms, bool done)
        {
            B.BindMs += ms;
            if (path == null) return;
            SceneStats s = Stats(path);
            s.BindCur += ms;
            s.BindFramesCur++;
            s.BindMaxFrame = Math.Max(s.BindMaxFrame, ms);
            if (done)
            {
                FinishBind(s, "");
            }
        }

        private static void FinishBind(SceneStats s, string info)
        {
            s.BindSum += s.BindCur;
            s.BindFramesSum += s.BindFramesCur;
            s.BindsDone++;
            Event("bound", s.Path, s.BindCur, $"{s.BindFramesCur} steps {info}".Trim(), false);
            s.BindCur = 0;
            s.BindFramesCur = 0;
        }

        internal static void OnResourceAsync(string path)
        {
            Bucket b = B;
            b.PrefabRequests++;
            prefabRequests.TryGetValue(path ?? "", out int n);
            prefabRequests[path ?? ""] = n + 1;
            if (n == 0)
            {
                Event("resource-request", path, 0, "first request this recording", false);
            }
        }

        internal static void OnSyncLoad(string path, double ms)
        {
            Bucket b = B;
            b.SyncLoads++;
            b.SyncLoadMs += ms;
            if (ms >= 1.0)
            {
                Note(b, "sync " + Short(path) + " " + F(ms, "0.0") + "ms");
                Event("sync-load", path, ms, "Resources.Load (blocks the frame)", false);
            }
        }

        // ---------------------------------------------------------------- scene components waking up
        // A district scene appearing costs 14 ms in EarlyUpdate.UpdatePreloading (second walk): Unity creates 1800-3100 objects
        // and runs Awake/OnEnable of about 1000 scripts in one frame. The hooked methods are those of the game's components
        // found in district scenes (WakeHooks); time is counted for the outermost call only (base.OnEnable is part of it).
        internal static string[] WakeNames = new string[0];
        private static double[] wakeTotalMs = new double[0], wakeSpikeMs = new double[0], wakeMaxFrame = new double[0];
        private static long[] wakeTotalCalls = new long[0];
        private static readonly List<int> wakeOrder = new List<int>();

        // ---------------------------------------------------------------- the game's systems
        // UpdateService runs about 30 updaters that call IUpdatable.ComputeUpdate of the game's systems (NPC behaviour,
        // navigation, crowds, the quest machine, the messenger boys' teleports...). Self time per system type
        // (SystemHooks), to find what makes the script spikes that have no other cause.
        internal static readonly TimedGroup Systems = new TimedGroup();

        internal static void PrepareSystems(string[] names)
        {
            Systems.Prepare(names);
            cur.Sys.Ensure(names.Length);
            prev.Sys.Ensure(names.Length);
        }

        internal static void OnSystem(int index, double ms)
        {
            if (!Recording) return;
            B.Sys.Add(index, ms);
        }

        // Memory, once a second (empty columns in the other frames): Mono heap in use, Unity's allocations, textures.
        private static float nextMemory;
        internal static long MemStartUnity = -1;

        private static void MemoryColumns(StringBuilder sb)
        {
            if (Time.unscaledTime < nextMemory)
            {
                sb.Append(",,,");
                return;
            }
            nextMemory = Time.unscaledTime + 1f;
            long unity = Profiler.GetTotalAllocatedMemoryLong();
            if (MemStartUnity < 0) MemStartUnity = unity;
            sb.Append(F(Profiler.GetMonoUsedSizeLong() / 1048576.0, "0")).Append(',')
                .Append(F(unity / 1048576.0, "0")).Append(',')
                .Append(F(Texture.currentTextureMemory / 1048576.0, "0")).Append(',');
        }

        internal static void PrepareWake(string[] names)
        {
            int n = names.Length;
            WakeNames = names;
            wakeTotalMs = new double[n];
            wakeSpikeMs = new double[n];
            wakeMaxFrame = new double[n];
            wakeTotalCalls = new long[n];
            foreach (Bucket bk in new[] { cur, prev })
            {
                bk.WakeIdx.Clear();
                bk.WakeMsBy = new double[n];
                bk.WakeCallsBy = new int[n];
                bk.WakeMs = 0;
            }
        }

        internal static void OnWake(int index, double ms)
        {
            if (!Recording) return;
            Bucket b = B;
            if (index >= b.WakeMsBy.Length) return;
            if (b.WakeCallsBy[index] == 0) b.WakeIdx.Add(index);
            b.WakeMsBy[index] += ms;
            b.WakeCallsBy[index]++;
            b.WakeMs += ms;
        }

        /// <summary>Adds the frame to the totals; for a spike, the components that took 0.5 ms or more: "Type.Method ms (calls)".</summary>
        private static string WakeFrame(Bucket b, bool spike)
        {
            foreach (int i in b.WakeIdx)
            {
                wakeTotalMs[i] += b.WakeMsBy[i];
                wakeTotalCalls[i] += b.WakeCallsBy[i];
                if (b.WakeMsBy[i] > wakeMaxFrame[i]) wakeMaxFrame[i] = b.WakeMsBy[i];
                if (spike) wakeSpikeMs[i] += b.WakeMsBy[i];
            }
            if (!spike) return "";
            wakeOrder.Clear();
            foreach (int i in b.WakeIdx)
            {
                if (b.WakeMsBy[i] >= 0.5) wakeOrder.Add(i);
            }
            wakeOrder.Sort((x, y) => b.WakeMsBy[y].CompareTo(b.WakeMsBy[x]));
            var sb = new StringBuilder();
            sb.Append(F(b.WakeMs, "0.0")).Append(" ms in all");
            for (int k = 0; k < wakeOrder.Count && k < 8; k++)
            {
                int i = wakeOrder[k];
                sb.Append("; ").Append(WakeNames[i]).Append(' ').Append(F(b.WakeMsBy[i], "0.0")).Append(" (").Append(b.WakeCallsBy[i]).Append(')');
            }
            return sb.ToString();
        }

        /// <summary>SoundPlayer switched its audio source on or off by distance to the player (every SoundUpdateDelay, 1.5 s).</summary>
        internal static void OnSoundToggle(AudioSource source, bool on, bool wasPlaying, double ms)
        {
            if (!Recording || source == null) return;
            Bucket b = B;
            AudioClip c = source.clip;
            bool stream = c != null && c.loadType == AudioClipLoadType.Streaming;
            if (on) { b.SoundOn++; if (stream) b.StreamOn++; }
            else { b.SoundOff++; if (stream) b.StreamOff++; }
            string clip = c == null ? "(no clip yet)" : c.name + " [" + c.loadType + ", " + c.loadState + "]";
            if (stream || ms >= 0.5)
            {
                Note(b, (on ? "sound on " : "sound off ") + clip + (wasPlaying ? " (was playing)" : "") + " " + F(ms, "0.0") + "ms");
            }
            Event(on ? "sound-on" : "sound-off", clip, ms, (wasPlaying ? "was playing; " : "") + source.gameObject.scene.name + "/" + source.gameObject.name, false);
        }

        internal static void OnWindowStep(string name, double ms)
        {
            if (!Recording) return;
            if (ms >= 0.2)
            {
                Note(B, name + " " + F(ms, "0.0") + "ms");
            }
            Event("window-step", name, ms, "", false);
        }

        internal static void OnInstantiate(string name, double ms)
        {
            Bucket b = B;
            b.Instantiates++;
            b.InstantiateMs += ms;
            if (ms >= 1.0)
            {
                Note(b, "spawn " + Short(name) + " " + F(ms, "0.0") + "ms");
                Event("spawn", name, ms, "prefab instantiated", false);
            }
        }

        internal static void RequestRebaseline()
        {
            rebaselinePending = true;
            rebaselineAtFrame = Time.frameCount + 2;
        }

        // ---------------------------------------------------------------- scan of a loaded scene

        private static readonly List<GameObject> roots = new List<GameObject>();
        private static readonly List<Transform> transforms = new List<Transform>(4096);
        private static readonly List<Renderer> renderers = new List<Renderer>(2048);
        private static readonly List<Material> mats = new List<Material>(16);
        private static readonly List<MeshFilter> filters = new List<MeshFilter>(2048);
        private static readonly List<MeshCollider> colliders = new List<MeshCollider>(512);
        private static readonly List<AudioSource> audio = new List<AudioSource>(64);
        private static readonly List<MonoBehaviour> behaviours = new List<MonoBehaviour>(2048);
        private static readonly List<int> texIds = new List<int>(16);
        private static readonly HashSet<int> sceneMats = new HashSet<int>();
        private static readonly Dictionary<string, int> scriptCounts = new Dictionary<string, int>();

        private static void Scan(Scene scene, string path)
        {
            SceneStats s = Stats(path);
            bool first = s.Scans == 0;
            s.Scans++;
            int objects = 0, rendererCount = 0, newTex = 0, newMesh = 0, newMat = 0, newAudio = 0, newVar = 0;
            long texBytes = 0, meshBytes = 0, audioBytes = 0;
            sceneMats.Clear();
            scriptCounts.Clear();
            int scriptCount = 0;

            scene.GetRootGameObjects(roots);
            foreach (GameObject root in roots)
            {
                root.GetComponentsInChildren(true, transforms);
                objects += transforms.Count;

                root.GetComponentsInChildren(true, renderers);
                rendererCount += renderers.Count;
                foreach (Renderer r in renderers)
                {
                    r.GetSharedMaterials(mats);
                    foreach (Material m in mats)
                    {
                        if (m == null || !sceneMats.Add(m.GetInstanceID())) continue;
                        if (seenMaterials.Add(m.GetInstanceID())) newMat++;
                        Shader sh = m.shader;
                        string variant = (sh != null ? sh.name : "?") + "|" + string.Join(" ", Sorted(m.shaderKeywords));
                        if (seenVariants.Add(variant)) newVar++;
                        m.GetTexturePropertyNameIDs(texIds);
                        foreach (int id in texIds)
                        {
                            Texture t = m.GetTexture(id);
                            if (t != null && seenTextures.Add(t.GetInstanceID()))
                            {
                                newTex++;
                                texBytes += TextureBytes(t);
                            }
                        }
                    }
                    if (r is SkinnedMeshRenderer smr && smr.sharedMesh != null && seenMeshes.Add(smr.sharedMesh.GetInstanceID()))
                    {
                        newMesh++;
                        meshBytes += MeshBytes(smr.sharedMesh);
                    }
                }

                root.GetComponentsInChildren(true, filters);
                foreach (MeshFilter f in filters)
                {
                    Mesh mesh = f.sharedMesh;
                    if (mesh != null && seenMeshes.Add(mesh.GetInstanceID()))
                    {
                        newMesh++;
                        meshBytes += MeshBytes(mesh);
                    }
                }
                root.GetComponentsInChildren(true, colliders);
                foreach (MeshCollider c in colliders)
                {
                    Mesh mesh = c.sharedMesh;
                    if (mesh != null && seenMeshes.Add(mesh.GetInstanceID()))
                    {
                        newMesh++;
                        meshBytes += MeshBytes(mesh);
                    }
                }
                root.GetComponentsInChildren(true, audio);
                foreach (AudioSource a in audio)
                {
                    AudioClip clip = a.clip;
                    if (clip != null && seenAudio.Add(clip.GetInstanceID()))
                    {
                        newAudio++;
                        audioBytes += Bytes(clip, 0);
                    }
                }
                if (first)
                {
                    root.GetComponentsInChildren(true, behaviours);
                    foreach (MonoBehaviour mb in behaviours)
                    {
                        if (mb == null) continue; // missing script
                        string type = mb.GetType().FullName;
                        scriptCounts.TryGetValue(type, out int n);
                        scriptCounts[type] = n + 1;
                        scriptCount++;
                    }
                }
            }
            roots.Clear();
            transforms.Clear();
            renderers.Clear();
            filters.Clear();
            colliders.Clear();
            audio.Clear();
            behaviours.Clear();

            s.Objects = objects;
            s.Renderers = rendererCount;
            s.Materials = sceneMats.Count;
            s.NewTextures += newTex;
            s.NewTextureBytes += texBytes;
            s.NewMeshes += newMesh;
            s.NewMeshBytes += meshBytes;
            s.NewMaterials += newMat;
            s.NewAudio += newAudio;
            s.NewAudioBytes += audioBytes;
            s.NewVariants += newVar;
            if (first)
            {
                s.Scripts = scriptCount;
                s.ScriptTypes = scriptCounts.Count;
                WriteScripts(path);
            }
            Event("scan", path, 0, $"{objects} objects, {rendererCount} renderers, {sceneMats.Count} materials; new: {newTex} textures " +
                $"{Mb(texBytes)}, {newMesh} meshes {Mb(meshBytes)}, {newMat} materials, {newVar} shader variants, {newAudio} audio {Mb(audioBytes)}", false);
        }

        private static string[] Sorted(string[] a)
        {
            if (a.Length > 1) Array.Sort(a, StringComparer.Ordinal);
            return a;
        }

        private static long Bytes(UnityEngine.Object o, long estimate)
        {
            long n = 0;
            try { n = Profiler.GetRuntimeMemorySizeLong(o); } catch { }
            return n > 0 ? n : estimate;
        }

        private static long TextureBytes(Texture t)
        {
            long est = 0;
            try
            {
                GraphicsFormat fmt = t.graphicsFormat;
                int faces = t is Cubemap ? 6 : 1;
                int mips = t is Texture2D t2 ? t2.mipmapCount : t is Cubemap c ? c.mipmapCount : 1;
                int w = t.width, h = t.height;
                for (int i = 0; i < mips; i++)
                {
                    est += GraphicsFormatUtility.ComputeMipmapSize(Math.Max(1, w >> i), Math.Max(1, h >> i), fmt) * (long)faces;
                }
            }
            catch
            {
                est = (long)t.width * t.height * 4;
            }
            return Bytes(t, est);
        }

        private static long MeshBytes(Mesh m)
        {
            long est = 0;
            try
            {
                int v = m.vertexCount;
                for (int i = 0; i < m.vertexBufferCount; i++)
                {
                    est += (long)m.GetVertexBufferStride(i) * v;
                }
                int ib = m.indexFormat == UnityEngine.Rendering.IndexFormat.UInt16 ? 2 : 4;
                for (int i = 0; i < m.subMeshCount; i++)
                {
                    est += (long)m.GetIndexCount(i) * ib;
                }
            }
            catch
            {
            }
            return Bytes(m, est);
        }

        private static void Rebaseline()
        {
            seenTextures.Clear();
            seenMeshes.Clear();
            seenMaterials.Clear();
            seenAudio.Clear();
            try
            {
                foreach (Texture t in Resources.FindObjectsOfTypeAll<Texture>()) seenTextures.Add(t.GetInstanceID());
                foreach (Mesh m in Resources.FindObjectsOfTypeAll<Mesh>()) seenMeshes.Add(m.GetInstanceID());
                foreach (Material m in Resources.FindObjectsOfTypeAll<Material>()) seenMaterials.Add(m.GetInstanceID());
                foreach (AudioClip a in Resources.FindObjectsOfTypeAll<AudioClip>()) seenAudio.Add(a.GetInstanceID());
            }
            catch (Exception e)
            {
                Plugin.LogOnce("recorder.baseline", "Recorder: listing loaded assets failed: " + e);
            }
        }

        // ---------------------------------------------------------------- files

        private static SceneStats Stats(string path)
        {
            path = path ?? "";
            if (!scenes.TryGetValue(path, out SceneStats s))
            {
                s = new SceneStats { Path = path, Kind = KindOf(path) };
                scenes[path] = s;
            }
            return s;
        }

        internal static string KindOf(string path)
        {
            string n = System.IO.Path.GetFileNameWithoutExtension(path ?? "");
            if (n.EndsWith("_Outdoor", StringComparison.OrdinalIgnoreCase)) return "house outside";
            if (n.IndexOf("Furniture", StringComparison.OrdinalIgnoreCase) >= 0) return "furniture";
            if (n.IndexOf("Indoor", StringComparison.OrdinalIgnoreCase) >= 0 || (path ?? "").IndexOf("/Indoor", StringComparison.OrdinalIgnoreCase) >= 0) return "inside";
            if (n.EndsWith("_MN_Region", StringComparison.OrdinalIgnoreCase)) return "district (MN)";
            if (n.EndsWith("_Region", StringComparison.OrdinalIgnoreCase) || n.EndsWith("_Regions", StringComparison.OrdinalIgnoreCase)) return "district";
            if (n.EndsWith("_Addons", StringComparison.OrdinalIgnoreCase)) return "district addons";
            if (n.EndsWith("_Diseased", StringComparison.OrdinalIgnoreCase)) return "district diseased";
            if (n.EndsWith("_Plague_Zone", StringComparison.OrdinalIgnoreCase)) return "plague zone";
            if (n.IndexOf("_Sound", StringComparison.OrdinalIgnoreCase) >= 0) return "sound";
            if (n.IndexOf("Rock", StringComparison.OrdinalIgnoreCase) >= 0) return "rocks";
            return "other";
        }

        private static void WriteSummary()
        {
            if (Folder == null) return;
            try
            {
                var sb = new StringBuilder();
                sb.AppendLine("path,kind,loads,unloads,avg_request_to_loaded_s,max_request_to_loaded_s,first_load_frame_ms,max_load_frame_ms," +
                              "avg_load_frame_extra_ms,avg_bind_ms,avg_bind_steps,max_bind_step_ms,max_unload_frame_ms,max_unload_call_ms," +
                              "objects,renderers,materials,scripts,script_types,new_textures,new_texture_mb,new_meshes,new_mesh_mb," +
                              "new_materials,new_shader_variants,new_audio,new_audio_mb,recorder_scan_ms");
                var list = new List<SceneStats>(scenes.Values);
                list.Sort((a, c) => c.LoadFrameMax.CompareTo(a.LoadFrameMax));
                foreach (SceneStats s in list)
                {
                    int lat = Math.Max(1, s.Loads);
                    sb.Append(Csv(s.Path)).Append(',').Append(s.Kind).Append(',').Append(s.Loads).Append(',').Append(s.Unloads).Append(',')
                        .Append(F(s.LatencySum / lat, "0.000")).Append(',').Append(F(s.LatencyMax, "0.000")).Append(',')
                        .Append(F(Math.Max(0, s.LoadFrameFirst))).Append(',').Append(F(s.LoadFrameMax)).Append(',')
                        .Append(F(s.LoadExtraSum / lat)).Append(',')
                        .Append(F(s.BindsDone > 0 ? s.BindSum / s.BindsDone : 0)).Append(',')
                        .Append(F(s.BindsDone > 0 ? (double)s.BindFramesSum / s.BindsDone : 0, "0.0")).Append(',')
                        .Append(F(s.BindMaxFrame)).Append(',').Append(F(s.UnloadFrameMax)).Append(',').Append(F(s.UnloadCallMax)).Append(',')
                        .Append(s.Objects).Append(',').Append(s.Renderers).Append(',').Append(s.Materials).Append(',')
                        .Append(s.Scripts).Append(',').Append(s.ScriptTypes).Append(',')
                        .Append(s.NewTextures).Append(',').Append(F(s.NewTextureBytes / 1048576.0)).Append(',')
                        .Append(s.NewMeshes).Append(',').Append(F(s.NewMeshBytes / 1048576.0)).Append(',')
                        .Append(s.NewMaterials).Append(',').Append(s.NewVariants).Append(',')
                        .Append(s.NewAudio).Append(',').Append(F(s.NewAudioBytes / 1048576.0)).Append(',')
                        .Append(F(s.ScanMs)).AppendLine();
                }
                File.WriteAllText(Path.Combine(Folder, "scenes.csv"), sb.ToString(), new UTF8Encoding(false));

                var pb = new StringBuilder("path,requests\n");
                var plist = new List<KeyValuePair<string, int>>(prefabRequests);
                plist.Sort((a, c) => c.Value.CompareTo(a.Value));
                foreach (var kv in plist)
                {
                    pb.Append(Csv(kv.Key)).Append(',').Append(kv.Value).Append('\n');
                }
                File.WriteAllText(Path.Combine(Folder, "resources.csv"), pb.ToString(), new UTF8Encoding(false));

                if (Systems.Names.Length > 0)
                {
                    Systems.WriteCsv(Path.Combine(Folder, "systems.csv"), "system");
                }
                if (WakeNames.Length > 0)
                {
                    var cb = new StringBuilder("method,calls,total_ms,avg_us,max_in_one_frame_ms,ms_in_spikes\n");
                    var idx = new List<int>();
                    for (int i = 0; i < WakeNames.Length; i++)
                    {
                        if (wakeTotalCalls[i] > 0) idx.Add(i);
                    }
                    idx.Sort((a, c) => wakeTotalMs[c].CompareTo(wakeTotalMs[a]));
                    foreach (int i in idx)
                    {
                        cb.Append(WakeNames[i]).Append(',').Append(wakeTotalCalls[i]).Append(',').Append(F(wakeTotalMs[i], "0.0")).Append(',')
                            .Append(F(wakeTotalMs[i] * 1000.0 / wakeTotalCalls[i], "0.0")).Append(',').Append(F(wakeMaxFrame[i])).Append(',')
                            .Append(F(wakeSpikeMs[i], "0.0")).Append('\n');
                    }
                    File.WriteAllText(Path.Combine(Folder, "components.csv"), cb.ToString(), new UTF8Encoding(false));
                }

                if (groups != null && phaseFrames > 0)
                {
                    // One line per engine step, the ones that made spikes longest first.
                    var hb = new StringBuilder("step,phase,avg_ms,max_ms,spike_excess_total_ms,spikes_main_cause,spikes_over_2ms,share_of_all_spike_excess\n");
                    int n = FramePhases.Count + FramePhases.Extra;
                    double all = 0;
                    for (int i = 0; i < n; i++) all += spikeExcess[i];
                    var idx = new List<int>();
                    for (int i = 0; i < n; i++) idx.Add(i);
                    idx.Sort((a, c) => spikeExcess[c].CompareTo(spikeExcess[a]) != 0 ? spikeExcess[c].CompareTo(spikeExcess[a]) : segSum[c].CompareTo(segSum[a]));
                    foreach (int i in idx)
                    {
                        hb.Append(Csv(FramePhases.Names[i])).Append(',').Append(FramePhases.Phase[i]).Append(',')
                            .Append(F(segSum[i] / phaseFrames, "0.000")).Append(',').Append(F(segMax[i])).Append(',')
                            .Append(F(spikeExcess[i], "0.0")).Append(',').Append(spikeMain[i]).Append(',').Append(spikeInvolved[i]).Append(',')
                            .Append(F(all > 0 ? spikeExcess[i] / all * 100 : 0, "0.0")).Append('\n');
                    }
                    File.WriteAllText(Path.Combine(Folder, "phases.csv"), hb.ToString(), new UTF8Encoding(false));
                }
            }
            catch (Exception e)
            {
                Plugin.LogOnce("recorder.summary", "Recorder: writing scenes.csv failed: " + e);
            }
        }

        private static void WriteScripts(string path)
        {
            try
            {
                string file = Path.Combine(Folder, "scripts.csv");
                var sb = new StringBuilder();
                if (!File.Exists(file))
                {
                    sb.Append("scene,kind,script,count\n");
                }
                string kind = KindOf(path);
                foreach (var kv in scriptCounts)
                {
                    sb.Append(Csv(path)).Append(',').Append(kind).Append(',').Append(Csv(kv.Key)).Append(',').Append(kv.Value).Append('\n');
                }
                File.AppendAllText(file, sb.ToString(), new UTF8Encoding(false));
            }
            catch (Exception e)
            {
                Plugin.LogOnce("recorder.scripts", "Recorder: writing scripts.csv failed: " + e);
            }
        }

        private static void Event(string kind, string name, double ms, string info, bool withPosition)
        {
            if (eventsOut == null) return;
            try
            {
                string pos = ",,";
                if (withPosition)
                {
                    Camera cam = DistanceTweaks.GameCam ?? Camera.main;
                    if (cam != null)
                    {
                        Vector3 p = cam.transform.position;
                        pos = F(p.x, "0.0") + "," + F(p.y, "0.0") + "," + F(p.z, "0.0");
                    }
                }
                eventsOut.WriteLine(DateTime.Now.ToString("HH:mm:ss.fff", Inv) + "," + F(Time.realtimeSinceStartup - StartedAt, "0.000") + "," +
                                    Time.frameCount + "," + GameTime() + "," + kind + "," + Csv(name) + "," + F(ms) + "," + Csv(info) + "," + pos);
            }
            catch (Exception e)
            {
                Plugin.LogOnce("recorder.event", "Recorder: " + e);
            }
        }

        private static string GameTime()
        {
            try
            {
                TimeService ts = ServiceLocator.GetService<TimeService>();
                if (ts == null) return "";
                TimeSpan t = ts.GameTime;
                return $"day {(int)t.TotalDays} {t.Hours:00}:{t.Minutes:00}";
            }
            catch
            {
                return "";
            }
        }

        private static void Note(Bucket b, string text)
        {
            if (b.Notes.Length > 600) return;
            if (b.Notes.Length > 0) b.Notes.Append("; ");
            b.Notes.Append(text);
        }

        private static string Short(string path)
        {
            if (string.IsNullOrEmpty(path)) return "?";
            int i = path.LastIndexOf('/');
            return i >= 0 ? path.Substring(i + 1) : path;
        }

        private static string F(double v, string format = "0.00") => v.ToString(format, Inv);

        private static string Mb(long bytes) => (bytes / 1048576.0).ToString("0.0", Inv) + " MB";

        private static string Csv(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            if (s.IndexOfAny(new[] { ',', '"', '\n', '\r' }) < 0) return s;
            return "\"" + s.Replace("\"", "\"\"").Replace('\n', ' ').Replace('\r', ' ') + "\"";
        }
    }

    /// <summary>Hooks installed only while recording.</summary>
    internal static class RecorderPatches
    {
        private static readonly double TickMs = 1000.0 / Stopwatch.Frequency;

        // --- the game's loader: everything it does in a frame (requests, unloads, binding)
        [HarmonyPatch(typeof(AssetLoader), nameof(AssetLoader.ComputeUpdate))]
        internal static class LoaderUpdate
        {
            private static void Prefix(out long __state) => __state = Stopwatch.GetTimestamp();
            private static void Postfix(long __state) => SceneRecorder.OnLoaderUpdate((Stopwatch.GetTimestamp() - __state) * TickMs);
        }

        // --- a scene requested
        [HarmonyPatch(typeof(AssetDatabaseBuild), nameof(AssetDatabaseBuild.LoadSceneAsync))]
        internal static class SceneRequest
        {
            private static void Prefix(out long __state) => __state = Stopwatch.GetTimestamp();
            private static void Postfix(string path, long __state) => SceneRecorder.OnSceneRequested(path, (Stopwatch.GetTimestamp() - __state) * TickMs);
        }

        // --- a scene unloaded by the game's loader (SceneAsset.Update calls SceneManager.UnloadSceneAsync)
        [HarmonyPatch(typeof(SceneAsset), nameof(SceneAsset.Update))]
        internal static class SceneAssetUpdate
        {
            private struct State
            {
                public string Path;
                public long Ts;
            }

            private static void Prefix(SceneAsset __instance, out State __state)
            {
                __state = default;
                if (__instance.IsDisposed && __instance.IsLoaded && __instance.Scene.IsValid())
                {
                    __state.Path = __instance.Scene.path;
                    __state.Ts = Stopwatch.GetTimestamp();
                }
            }

            private static void Postfix(SceneAsset __instance, State __state)
            {
                if (__state.Path != null && !__instance.Scene.IsValid())
                {
                    SceneRecorder.OnUnloadRequested(__state.Path, (Stopwatch.GetTimestamp() - __state.Ts) * TickMs);
                }
            }
        }

        // --- binding the game's entities to the objects of a loaded scene, one step per MoveNext
        [HarmonyPatch]
        internal static class Bind
        {
            private static FieldInfo thisField;

            private static MethodBase TargetMethod()
            {
                MethodInfo onLoad = AccessTools.Method(typeof(StaticModelComponent), "OnLoad");
                MethodInfo moveNext = AccessTools.EnumeratorMoveNext(onLoad);
                thisField = moveNext != null ? AccessTools.Field(moveNext.DeclaringType, "<>4__this") : null;
                return moveNext;
            }

            private static void Prefix(out long __state) => __state = Stopwatch.GetTimestamp();

            private static void Postfix(object __instance, bool __result, long __state)
            {
                double ms = (Stopwatch.GetTimestamp() - __state) * TickMs;
                string path = null;
                try
                {
                    var owner = thisField?.GetValue(__instance) as StaticModelComponent;
                    SceneAsset asset = owner?.SceneAsset;
                    if (asset != null && asset.IsValid)
                    {
                        path = asset.Path;
                    }
                }
                catch
                {
                }
                SceneRecorder.OnBindStep(path, ms, !__result);
            }
        }

        // --- resources (prefabs, sounds, blueprints) through the virtual ResourcesAPI: Resources.Load/LoadAsync are tiny
        // wrappers that the JIT may inline into the game's code, the virtual calls behind them cannot be.
        [HarmonyPatch(typeof(ResourcesAPI), "LoadAsync", typeof(string), typeof(Type))]
        internal static class ResourceAsync
        {
            private static void Postfix(string path) => SceneRecorder.OnResourceAsync(path);
        }

        [HarmonyPatch(typeof(ResourcesAPI), "Load", typeof(string), typeof(Type))]
        internal static class ResourceSync
        {
            private static void Prefix(out long __state) => __state = Stopwatch.GetTimestamp();
            private static void Postfix(string path, long __state) => SceneRecorder.OnSyncLoad(path, (Stopwatch.GetTimestamp() - __state) * TickMs);
        }

        // --- street NPCs and props: DynamicModelComponent.OnLoad instantiates the loaded prefab (one MoveNext)
        [HarmonyPatch]
        internal static class Spawn
        {
            private static FieldInfo thisField, assetField, pathField;

            private static MethodBase TargetMethod()
            {
                MethodInfo onLoad = AccessTools.Method(typeof(DynamicModelComponent), "OnLoad");
                MethodInfo moveNext = AccessTools.EnumeratorMoveNext(onLoad);
                thisField = moveNext != null ? AccessTools.Field(moveNext.DeclaringType, "<>4__this") : null;
                assetField = AccessTools.Field(typeof(DynamicModelComponent), "prefabAsset");
                pathField = AccessTools.Field(typeof(PrefabAsset), "path");
                return moveNext;
            }

            private static void Prefix(out long __state) => __state = Stopwatch.GetTimestamp();

            private static void Postfix(object __instance, long __state)
            {
                double ms = (Stopwatch.GetTimestamp() - __state) * TickMs;
                string name = "?";
                try
                {
                    object owner = thisField?.GetValue(__instance);
                    object asset = owner != null ? assetField?.GetValue(owner) : null;
                    if (asset != null && pathField?.GetValue(asset) is string p)
                    {
                        name = p;
                    }
                }
                catch
                {
                }
                SceneRecorder.OnInstantiate(name, ms);
            }
        }

        // --- the game's systems: IUpdatable.ComputeUpdate of every class of the game, self time (nested calls subtracted)
        [HarmonyPatch]
        internal static class SystemHooks
        {
            private static readonly Dictionary<MethodBase, int> index = new Dictionary<MethodBase, int>();
            private const int MaxDepth = 64;
            private static readonly long[] start = new long[MaxDepth], child = new long[MaxDepth];
            private static int depth;

            private static IEnumerable<MethodBase> TargetMethods()
            {
                index.Clear();
                var names = new List<string>();
                var list = new List<MethodBase>();
                Type iface = typeof(Engine.Common.IUpdatable);
                Type[] types;
                try
                {
                    types = typeof(AssetLoader).Assembly.GetTypes();
                }
                catch (ReflectionTypeLoadException e)
                {
                    types = Array.FindAll(e.Types, t => t != null);
                }
                foreach (Type t in types)
                {
                    if (!t.IsClass || t.IsAbstract || t.ContainsGenericParameters || !iface.IsAssignableFrom(t)) continue;
                    MethodInfo mi = t.GetMethod("ComputeUpdate", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly,
                        null, Type.EmptyTypes, null);
                    if (mi == null || mi.IsAbstract || index.ContainsKey(mi)) continue;
                    index[mi] = names.Count;
                    names.Add(t.Name.Replace("_Generated", ""));
                    list.Add(mi);
                }
                SceneRecorder.PrepareSystems(names.ToArray());
                return list;
            }

            internal static void ResetDepth() => depth = 0;

            private static void Prefix()
            {
                if (depth < MaxDepth)
                {
                    start[depth] = Stopwatch.GetTimestamp();
                    child[depth] = 0;
                }
                depth++;
            }

            private static void Postfix(MethodBase __originalMethod)
            {
                if (depth <= 0) return;
                depth--;
                if (depth >= MaxDepth) return;
                long elapsed = Stopwatch.GetTimestamp() - start[depth];
                if (depth > 0 && depth - 1 < MaxDepth) child[depth - 1] += elapsed;
                if (index.TryGetValue(__originalMethod, out int i))
                {
                    SceneRecorder.OnSystem(i, (elapsed - child[depth]) * TickMs);
                }
            }
        }

        // --- the game's components of district scenes waking up (Awake/OnEnable/Start) and going away (OnDisable/OnDestroy)
        [HarmonyPatch]
        internal static class WakeHooks
        {
            // The game's script types in district scenes (scripts.csv of the second walk, 3 or more in all districts).
            private static readonly string[] TypeNames =
            {
                "CrowdPoint", "EngineGameObject", "SoundPlayer", "CrowdpointGizmo", "POIWall", "LandingSpot", "SpawnpointGizmo",
                "Rain.Puddle", "IdlePresetObject", "POIPlane", "POIBench", "Engine.Source.Controllers.SceneLoadStateController",
                "EntityUtilityBinder", "LoadByDistanceFromSegment", "Rain.PuddleCutter", "Pathologic.Prototype.LightManagable",
                "StorageAnimator", "Engine.Behaviours.DiseaseValueController", "PlagueSpots", "POICilinder", "VolumetricLight",
                "ContainerAnimator", "Spawnpoint", "HerbRootsSpawnPoint", "LightServiceObject", "POIBase", "LightFlicker",
                "VolumetricLightDensity", "GroupActivityObject", "PlagueIntroGrowingSpots",
                "Engine.Behaviours.Engines.EngineTriggerEventBehaviour", "LightCameraDistance", "DeferredProjector", "AOFieldBaker",
                "AOField", "NodeCanvas.Framework.Blackboard", "FlowCanvas.FlowScriptController", "LightCameraShadowDistance",
                "FireLightAnimation", "Engine.Behaviours.SceneObjectContainer", "LoadByDistance", "DisableSoundAtMaxDistance",
                "SphereParticleSystemCuller", "Engine.Behaviours.Engines.PointsOfInterest.LookAtPointOfInterest", "BurnedSurfaceEffect",
                "DontLoad", "LandingSpotController", "HerbRootsTrigger", "HerbRoots", "LandingSpotObject", "PathPart", "RendererBurn",
                "FocusModeInteractable", "FlameTarget", "SplineBendMarker", "CutsceneMecanimEvents", "AttachedGameObject",
                "BodyPoseSetup", "DialogIndication", "TerrainMagnet", "SplineBend", "PatrolPath"
            };

            private static readonly string[] Methods = { "Awake", "OnEnable", "Start", "OnDisable", "OnDestroy" };
            private static readonly Dictionary<MethodBase, int> index = new Dictionary<MethodBase, int>();
            private static int depth;

            private static IEnumerable<MethodBase> TargetMethods()
            {
                index.Clear();
                var names = new List<string>();
                var list = new List<MethodBase>();
                foreach (string tn in TypeNames)
                {
                    for (Type t = AccessTools.TypeByName(tn); t != null && t != typeof(MonoBehaviour) && t != typeof(object); t = t.BaseType)
                    {
                        if (t.Assembly != typeof(SoundPlayer).Assembly) break; // the game's own classes only
                        foreach (string m in Methods)
                        {
                            // Not AccessTools.DeclaredMethod: it logs a warning for every type without the method.
                            MethodInfo mi = t.GetMethod(m, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly,
                                null, Type.EmptyTypes, null);
                            if (mi == null || mi.IsAbstract || mi.IsGenericMethodDefinition || index.ContainsKey(mi)) continue;
                            index[mi] = names.Count;
                            names.Add(t.Name + "." + m);
                            list.Add(mi);
                        }
                    }
                }
                SceneRecorder.PrepareWake(names.ToArray());
                return list;
            }

            private static void Prefix(out long __state)
            {
                depth++;
                __state = Stopwatch.GetTimestamp();
            }

            /// <summary>Once a frame: an exception inside a hooked method skips the postfix, so the nesting is reset.</summary>
            internal static void ResetDepth() => depth = 0;

            private static void Postfix(MethodBase __originalMethod, long __state)
            {
                depth--;
                if (depth > 0) return; // counted in the outer call
                if (depth < 0) depth = 0;
                if (index.TryGetValue(__originalMethod, out int i))
                {
                    SceneRecorder.OnWake(i, (Stopwatch.GetTimestamp() - __state) * TickMs);
                }
            }
        }

        // --- SoundPlayer (1600+ in district scenes) switches its audio source on and off by distance to the player
        [HarmonyPatch(typeof(SoundPlayer), "UpdateEnable")]
        internal static class SoundToggle
        {
            private static readonly AccessTools.FieldRef<SoundPlayer, AudioSource> source =
                AccessTools.FieldRefAccess<SoundPlayer, AudioSource>("audioSource");

            private struct State
            {
                public bool Enabled, Playing;
                public long Ts;
            }

            private static void Prefix(SoundPlayer __instance, out State __state)
            {
                AudioSource s = source(__instance);
                __state = new State { Enabled = s != null && s.enabled, Playing = s != null && s.isPlaying, Ts = Stopwatch.GetTimestamp() };
            }

            private static void Postfix(SoundPlayer __instance, State __state)
            {
                AudioSource s = source(__instance);
                if (s != null && s.enabled != __state.Enabled)
                {
                    SceneRecorder.OnSoundToggle(s, s.enabled, __state.Playing, (Stopwatch.GetTimestamp() - __state.Ts) * TickMs);
                }
            }
        }

        // --- what opening and closing the map, the inventory and the HUD costs, step by step
        [HarmonyPatch]
        internal static class WindowSteps
        {
            private static IEnumerable<MethodBase> TargetMethods()
            {
                var list = new List<MethodBase>();
                void Add(Type t, string name)
                {
                    MethodInfo m = t != null ? AccessTools.DeclaredMethod(t, name) : null;
                    if (m != null) list.Add(m);
                }
                Add(typeof(MapWindow), "OnEnable");
                Add(typeof(MapWindow), "OnDisable");
                Add(typeof(MapWindow), "Build2");
                Add(typeof(MapWindow), "Clear");
                Type inv = typeof(Engine.Impl.UI.Menu.Protagonist.Inventory.ProtagonistWindow);
                Add(inv, "OnEnable");
                Add(inv, "OnDisable");
                Add(inv, "CreateContainers");
                Add(inv, "DestroyContainers");
                Type baseInv = typeof(Engine.Impl.UI.Menu.Protagonist.Inventory.BaseInventoryWindow<>).MakeGenericType(inv);
                Add(baseInv, "Build2");
                Add(baseInv, "Clear");
                Add(baseInv, "OnEnable");
                Add(baseInv, "OnDisable");
                Type hud = typeof(Engine.Impl.UI.Menu.Protagonist.HeadUpDisplay.HudWindow);
                Add(hud, "OnEnable");
                Add(hud, "OnDisable");
                Add(typeof(Engine.Impl.UI.Menu.UIWindow), "set_IsEnabled");
                Add(typeof(Engine.Source.Commons.EngineApplication), "set_IsPaused");
                Add(typeof(Engine.Source.Utility.PlayerUtility), "ShowPlayerHands");
                return list;
            }

            private static void Prefix(out long __state) => __state = Stopwatch.GetTimestamp();

            private static void Postfix(object __instance, MethodBase __originalMethod, long __state)
            {
                double ms = (Stopwatch.GetTimestamp() - __state) * TickMs;
                string owner = __instance != null ? __instance.GetType().Name : __originalMethod.DeclaringType?.Name;
                SceneRecorder.OnWindowStep(owner + "." + __originalMethod.Name, ms);
            }
        }
    }
}
