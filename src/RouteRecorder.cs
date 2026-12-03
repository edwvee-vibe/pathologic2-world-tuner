using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using BepInEx;
using BepInEx.Configuration;
using Engine.Behaviours.Components;
using Engine.Common;
using Engine.Common.Services;
using Engine.Source.Commons;
using Engine.Source.Components;
using Engine.Source.Components.Regions;
using Engine.Source.Services.CameraServices;
using Engine.Source.Utility;
using HarmonyLib;
using UnityEngine;

namespace Pathologic2WorldTuner
{
    /// <summary>
    /// Records the player's route (position, facing, camera pitch, every frame) and plays it back, so that the same walk
    /// can be repeated for comparing recordings: same places, same order of district and house loads, same speed.
    ///
    /// Playback does not press keys. It puts the player at the recorded point for the time since the playback started
    /// (interpolated between the recorded frames), just before the game's first-person camera updates; the game's own walking
    /// (PlayerMoveController.FixedUpdate: input, gravity, falling) is skipped meanwhile, so nothing fights it. At the end the
    /// walking controller is switched off and on (that resets its falling state: no fall damage from the jump back).
    ///
    /// Files: BepInEx\WorldTunerRoutes\route_yyyy-MM-dd_HH-mm-ss.csv ("t_s,x,y,z,yaw,pitch"); playback uses the newest one.
    /// Optional automatic playback after a save is loaded (with the load recorder), for unattended test runs.
    /// </summary>
    internal sealed class RouteRecorder : MonoBehaviour
    {
        internal static ConfigEntry<bool> AutoReplay, RecordLoadsWithReplay, ThereAndBack;
        internal static ConfigEntry<float> AutoReplayDelay;
        internal static ConfigEntry<KeyboardShortcut> RecordKey, ReplayKey;

        internal static bool Recording { get; private set; }
        internal static bool Replaying { get; private set; }
        internal static bool Teleporting { get; private set; }
        internal static string LastFile { get; private set; }
        internal static float ReplayLength => points.Count > 0 ? points[points.Count - 1].T : 0f;
        internal static float ReplayTime => Replaying ? Time.realtimeSinceStartup - replayStart : 0f;
        internal static float RecordedSeconds => Recording ? Time.realtimeSinceStartup - recordStart : 0f;

        private struct Point
        {
            public float T, X, Y, Z, Yaw, Pitch;
        }

        private static readonly List<Point> points = new List<Point>();
        private static RouteRecorder instance;
        private static Harmony harmony;
        private static float recordStart, replayStart, stopRecorderAt = -1f;
        private static int cursor;
        private static bool autoDone, recorderStartedByReplay;
        private static float controllableSince = -1f, teleportedAt, arrivedSince = -1f;
        private const float TeleportDistance = 30f;

        private static readonly AccessTools.FieldRef<FirstPersonCameraController, float> pitchField =
            AccessTools.FieldRefAccess<FirstPersonCameraController, float>("xRotationAngle");

        private static string Dir => Path.Combine(BepInEx.Paths.BepInExRootPath, "WorldTunerRoutes");

        internal static void BindConfig(ConfigFile cfg)
        {
            AutoReplay = cfg.Bind("Route", "AutoReplay", false,
                "For unattended test runs: after a save is loaded and the player can move, wait AutoReplayDelay seconds and play " +
                "the newest recorded route once (with the load recorder if RecordLoadsWithReplay). Writes 'Route: replay finished' " +
                "to LogOutput.log at the end.");
            AutoReplayDelay = cfg.Bind("Route", "AutoReplayDelay", 5f, "Seconds to wait before the automatic playback.");
            ThereAndBack = cfg.Bind("Route", "ThereAndBack", false,
                "Play the route to its end and then back the same way to its start (facing the other way), e.g. to see scenes " +
                "loaded again on the way back.");
            RecordKey = cfg.Bind("Route", "RecordKey", new KeyboardShortcut(KeyCode.F11), "Start / stop recording the route.");
            ReplayKey = cfg.Bind("Route", "ReplayKey", new KeyboardShortcut(KeyCode.F11, KeyCode.LeftShift),
                "Play the newest route / stop the playback.");
            AutoRun.Bind(cfg);
            RecordLoadsWithReplay = cfg.Bind("Route", "RecordLoadsWithReplay", true,
                "Start the load recorder (Memory & Loading) together with a route playback and stop it 2 s after the route ends.");
        }

        internal static void Attach(GameObject host)
        {
            instance = host.AddComponent<RouteRecorder>();
            instance.enabled = true; // light: a few checks per frame
        }

        // ---------------------------------------------------------------- recording

        internal static void ToggleRecording()
        {
            if (Recording) StopRecording(); else StartRecording();
        }

        internal static void StartRecording()
        {
            if (Recording || Replaying) return;
            if (PlayerTransform(out _, out _) == null)
            {
                Plugin.ShowMessage("Route: no player (load a save first)");
                return;
            }
            points.Clear();
            recordStart = Time.realtimeSinceStartup;
            Recording = true;
            RouteDoors.BeginRecording(recordStart);
            Plugin.ShowMessage($"Recording the route: walk it, then press {RecordKey.Value} (or stop it in F6, Memory & Loading)");
        }

        internal static void StopRecording()
        {
            if (!Recording) return;
            Recording = false;
            RouteDoors.EndRecording();
            if (points.Count < 2)
            {
                Plugin.ShowMessage("Route: nothing recorded");
                return;
            }
            try
            {
                Directory.CreateDirectory(Dir);
                LastFile = Path.Combine(Dir, "route_" + DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss") + ".csv");
                var sb = new StringBuilder(points.Count * 48);
                sb.Append("t_s,x,y,z,yaw,pitch\n");
                foreach (Point p in points)
                {
                    sb.Append(F(p.T)).Append(',').Append(F(p.X)).Append(',').Append(F(p.Y)).Append(',').Append(F(p.Z)).Append(',')
                      .Append(F(p.Yaw)).Append(',').Append(F(p.Pitch)).Append('\n');
                }
                File.WriteAllText(LastFile, sb.ToString(), new UTF8Encoding(false));
                RouteDoors.Save(LastFile);
                Plugin.Log.LogInfo($"Route: recorded {points.Count} points, {ReplayLength:0.0} s: {LastFile}");
                Plugin.ShowMessage($"Route recorded: {ReplayLength:0} s, {Path.GetFileName(LastFile)}");
            }
            catch (Exception e)
            {
                Plugin.Log.LogError("Route: cannot write the file: " + e);
            }
        }

        private static string F(float v) => v.ToString("0.###", CultureInfo.InvariantCulture);

        // ---------------------------------------------------------------- playback

        internal static void ToggleReplay()
        {
            if (Teleporting)
            {
                Teleporting = false;
                Plugin.ShowMessage("Route: playback cancelled");
            }
            else if (Replaying) StopReplay("stopped");
            else StartReplay();
        }

        internal static bool StartReplay()
        {
            if (Recording || Replaying || Teleporting) return false;
            string file = NewestRoute();
            if (file == null)
            {
                Plugin.ShowMessage("Route: no recorded route in " + Dir);
                return false;
            }
            Transform player = PlayerTransform(out _, out _);
            if (player == null)
            {
                Plugin.ShowMessage("Route: no player (load a save first)");
                return false;
            }
            try
            {
                Load(file);
            }
            catch (Exception e)
            {
                Plugin.Log.LogError("Route: cannot read " + file + ": " + e);
                return false;
            }
            if (points.Count < 2) return false;
            LastFile = file;
            Vector3 start = new Vector3(points[0].X, points[0].Y, points[0].Z);
            float far = Vector3.Distance(player.position, start);
            if (far >= TeleportDistance)
            {
                // E.g. right after loading a save (saves are indoors only): the game's own teleport (as the developers' map
                // teleport, with a location change), then the playback starts once the player stands there and can move.
                try
                {
                    IEntity p = ServiceLocator.GetService<ISimulation>().Player;
                    LocationComponent outdoor = RegionUtility.GetRegionByName(ScriptableObjectInstance<GameSettingsData>.Instance.DefaultRegionName)
                        .GetComponent<LocationComponent>();
                    p.GetComponent<NavigationComponent>().TeleportTo(outdoor, start, Quaternion.Euler(0f, points[0].Yaw, 0f));
                }
                catch (Exception e)
                {
                    Plugin.Log.LogError("Route: teleport to the start failed: " + e);
                    return false;
                }
                Teleporting = true;
                teleportedAt = Time.realtimeSinceStartup;
                arrivedSince = -1f;
                Plugin.Log.LogInfo($"Route: the player is {far:0} m from the start: teleporting there first");
                Plugin.ShowMessage("Route: teleporting to the start");
                return true;
            }
            return BeginReplay(far);
        }

        private static bool BeginReplay(float jump)
        {
            string file = LastFile;
            try
            {
                harmony = harmony ?? new Harmony(Plugin.Guid + ".route");
                harmony.PatchAll(typeof(RoutePatches));
            }
            catch (Exception e)
            {
                Plugin.Log.LogError("Route: patching failed, no playback: " + e);
                return false;
            }
            if (RecordLoadsWithReplay.Value && !SceneRecorder.Recording)
            {
                SceneRecorder.Start();
                recorderStartedByReplay = SceneRecorder.Recording;
            }
            cursor = 0;
            replayStart = Time.realtimeSinceStartup;
            Replaying = true;
            Plugin.Log.LogInfo($"Route: replay started, {Path.GetFileName(file)}, {ReplayLength:0.0} s, {points.Count} points, {RouteDoors.Count} door interactions; " +
                               $"the player was {jump:0} m from the start");
            Plugin.ShowMessage($"Playing the route back ({ReplayLength:0} s)");
            return true;
        }

        internal static void StopReplay(string why)
        {
            if (!Replaying) return;
            Replaying = false;
            try
            {
                harmony?.UnpatchSelf();
            }
            catch (Exception e)
            {
                Plugin.Log.LogError("Route: unpatching failed: " + e);
            }
            // The walking controller's falling state is from before the playback: switching it off and on resets it.
            PlayerTransform(out PlayerMoveController move, out _);
            if (move != null && move.enabled)
            {
                move.enabled = false;
                move.enabled = true;
            }
            if (recorderStartedByReplay)
            {
                stopRecorderAt = Time.realtimeSinceStartup + 2f;
            }
            Plugin.Log.LogInfo($"Route: replay finished ({why}) after {Time.realtimeSinceStartup - replayStart:0.0} s");
            Plugin.ShowMessage("Route playback " + why);
        }

        private static void Load(string file)
        {
            points.Clear();
            RouteDoors.Load(file);
            string[] lines = File.ReadAllLines(file);
            for (int i = 1; i < lines.Length; i++)
            {
                string[] p = lines[i].Split(',');
                if (p.Length < 6) continue;
                points.Add(new Point
                {
                    T = P(p[0]), X = P(p[1]), Y = P(p[2]), Z = P(p[3]), Yaw = P(p[4]), Pitch = P(p[5])
                });
            }
            if (ThereAndBack.Value && points.Count >= 2)
            {
                float end = points[points.Count - 1].T;
                for (int i = points.Count - 2; i >= 0; i--)
                {
                    Point q = points[i];
                    q.T = 2f * end - q.T;
                    q.Yaw = q.Yaw + 180f;
                    points.Add(q);
                }
                RouteDoors.AppendWayBack(end);
            }
        }

        private static float P(string s) => float.Parse(s, CultureInfo.InvariantCulture);

        private static string NewestRoute()
        {
            if (!Directory.Exists(Dir)) return null;
            string best = null;
            DateTime bestTime = DateTime.MinValue;
            foreach (string f in Directory.GetFiles(Dir, "route_*.csv"))
            {
                if (f.EndsWith(".doors.csv", StringComparison.OrdinalIgnoreCase)) continue; // the doors of a route, not a route
                DateTime t = File.GetLastWriteTimeUtc(f);
                if (t > bestTime)
                {
                    bestTime = t;
                    best = f;
                }
            }
            return best;
        }

        /// <summary>The recorded point for the playback time (interpolated); false when the route is over.</summary>
        private static bool Sample(float t, out Point s)
        {
            s = points[points.Count - 1];
            if (t >= s.T) return false;
            while (cursor < points.Count - 2 && points[cursor + 1].T <= t) cursor++;
            Point a = points[cursor], b = points[cursor + 1];
            float k = b.T > a.T ? Mathf.Clamp01((t - a.T) / (b.T - a.T)) : 0f;
            s = new Point
            {
                T = t,
                X = Mathf.Lerp(a.X, b.X, k),
                Y = Mathf.Lerp(a.Y, b.Y, k),
                Z = Mathf.Lerp(a.Z, b.Z, k),
                Yaw = Mathf.LerpAngle(a.Yaw, b.Yaw, k),
                Pitch = Mathf.Lerp(a.Pitch, b.Pitch, k)
            };
            return true;
        }

        // ---------------------------------------------------------------- per frame

        private void Update()
        {
            AutoRun.MenuTick();
            try
            {
                // The shortcut with more modifier keys first: Shift+F11 also satisfies a plain F11 shortcut.
                bool replayFirst = ReplayKey.Value.Modifiers.Count() >= RecordKey.Value.Modifiers.Count();
                bool replay = ReplayKey.Value.MainKey != KeyCode.None && ReplayKey.Value.IsDown();
                bool record = RecordKey.Value.MainKey != KeyCode.None && RecordKey.Value.IsDown();
                if (replay && (replayFirst || !record))
                {
                    if (!Recording) ToggleReplay();
                }
                else if (record && !Replaying)
                {
                    ToggleRecording();
                }
            }
            catch (Exception e)
            {
                Plugin.LogOnce("route-keys", "Route: keys: " + e);
            }
        }

        private void LateUpdate()
        {
            if (Recording)
            {
                Transform t = PlayerTransform(out _, out PivotPlayer pivot);
                if (t != null)
                {
                    float pitch = 0f;
                    if (pivot != null && pivot.CameraControllingBone != null)
                    {
                        pitch = pivot.CameraControllingBone.localEulerAngles.x;
                        if (pitch > 180f) pitch -= 360f;
                    }
                    Vector3 p = t.position;
                    points.Add(new Point
                    {
                        T = Time.realtimeSinceStartup - recordStart, X = p.x, Y = p.y, Z = p.z, Yaw = t.eulerAngles.y, Pitch = pitch
                    });
                }
            }
            if (Teleporting)
            {
                WaitForArrival();
            }
            if (stopRecorderAt > 0f && Time.realtimeSinceStartup >= stopRecorderAt)
            {
                stopRecorderAt = -1f;
                recorderStartedByReplay = false;
                SceneRecorder.Stop();
                if (autoDone && AutoRun.AfterRun())
                {
                    autoDone = false;
                    controllableSince = -1f;
                }
            }
            if (AutoReplay.Value && !autoDone && !Replaying && !Recording && !Teleporting)
            {
                bool ready = false;
                try
                {
                    ready = PlayerTransform(out _, out _) != null && PlayerUtility.IsPlayerCanControlling;
                }
                catch
                {
                }
                if (AutoRun.AwaitingReload)
                {
                    // the reload has not taken the old world away yet: wait until the player cannot move (loading screen)
                    if (!ready) AutoRun.AwaitingReload = false;
                    controllableSince = -1f;
                }
                else if (!ready)
                {
                    controllableSince = -1f;
                }
                else if (controllableSince < 0f)
                {
                    controllableSince = Time.realtimeSinceStartup;
                    AutoRun.Prepare();
                }
                else if (Time.realtimeSinceStartup - controllableSince >= Mathf.Max(1f, AutoReplayDelay.Value))
                {
                    autoDone = true;
                    Plugin.Log.LogInfo("Route: automatic playback");
                    StartReplay();
                }
            }
        }

        /// <summary>After the teleport: starts the playback once the player stands at the start and can move (a few seconds).</summary>
        private static void WaitForArrival()
        {
            float now = Time.realtimeSinceStartup;
            if (now - teleportedAt > 120f)
            {
                Teleporting = false;
                Plugin.Log.LogWarning("Route: the teleport to the start did not finish within 2 minutes; no playback");
                return;
            }
            bool there = false;
            try
            {
                Transform t = PlayerTransform(out _, out _);
                there = t != null && PlayerUtility.IsPlayerCanControlling &&
                        Vector3.Distance(t.position, new Vector3(points[0].X, points[0].Y, points[0].Z)) < 3f;
            }
            catch
            {
            }
            if (!there)
            {
                arrivedSince = -1f;
                return;
            }
            if (arrivedSince < 0f)
            {
                arrivedSince = now;
            }
            else if (now - arrivedSince >= Mathf.Max(2f, AutoReplayDelay.Value))
            {
                Teleporting = false;
                Plugin.Log.LogInfo($"Route: at the start after {now - teleportedAt:0.0} s");
                BeginReplay(0f);
            }
        }

        /// <summary>Before the game's first-person camera update (CameraService, LateUpdate): the player at the recorded point.</summary>
        private static void Drive(FirstPersonCameraController controller)
        {
            if (!Replaying) return;
            Transform t = PlayerTransform(out _, out _);
            if (t == null)
            {
                StopReplay("stopped: the player is gone");
                return;
            }
            RouteDoors.Tick(Time.realtimeSinceStartup - replayStart);
            if (!Sample(Time.realtimeSinceStartup - replayStart, out Point s))
            {
                StopReplay("finished");
                return;
            }
            t.SetPositionAndRotation(new Vector3(s.X, s.Y, s.Z), Quaternion.Euler(0f, s.Yaw, 0f));
            pitchField(controller) = s.Pitch;
        }

        private static Transform PlayerTransform(out PlayerMoveController move, out PivotPlayer pivot)
        {
            move = null;
            pivot = null;
            IEntity p = ServiceLocator.GetService<ISimulation>()?.Player;
            GameObject go = p != null ? ((IEntityView)p).GameObject : null;
            if (go == null) return null;
            move = go.GetComponent<PlayerMoveController>();
            pivot = go.GetComponent<PivotPlayer>();
            return go.transform;
        }

        [HarmonyPatch]
        private static class RoutePatches
        {
            [HarmonyPatch(typeof(FirstPersonCameraController), nameof(FirstPersonCameraController.Update))]
            [HarmonyPrefix]
            private static void CameraUpdate(FirstPersonCameraController __instance)
            {
                try
                {
                    Drive(__instance);
                }
                catch (Exception e)
                {
                    Plugin.LogOnce("route-drive", "Route: playback: " + e);
                }
            }

            // The game's own walking (input, gravity, falling) is skipped while the route moves the player.
            [HarmonyPatch(typeof(PlayerMoveController), "FixedUpdate")]
            [HarmonyPrefix]
            private static bool Walk() => !Replaying;
        }
    }
}
