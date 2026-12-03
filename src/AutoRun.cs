using System;
using System.IO;
using System.Linq;
using BepInEx.Configuration;
using Engine.Common;
using Engine.Common.Components.Parameters;
using Engine.Common.Services;
using Engine.Impl.Services;
using Engine.Source.Components;
using Engine.Source.Services;
using Engine.Source.Services.Profiles;
using Engine.Source.UI.Menu.Main;
using PLVirtualMachine.Common.EngineAPI;
using PLVirtualMachine.Time;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace Pathologic2WorldTuner
{
    /// <summary>
    /// For unattended test runs with [Route] AutoReplay: load a chosen save from the main menu (as the Continue button does
    /// with the last one), and once it is loaded make the player immortal (the game's 'set -player immortal true') and move
    /// the game time forward to a given hour (GameTimeManager.AddTime, what the game's scripts use: quest events of the
    /// skipped time run and the sun moves with it). The game does not take game time backwards, so a save already past
    /// that hour keeps its time.
    /// </summary>
    internal static class AutoRun
    {
        internal static ConfigEntry<string> LoadSave;
        internal static ConfigEntry<float> LoadSaveDelay, GameHour;
        internal static ConfigEntry<bool> Immortal;
        internal static ConfigEntry<int> Runs;

        private static bool loadDone, prepared;
        private static int runsDone;
        private static string savePath;
        internal static bool AwaitingReload;
        private static float menuSince = -1f;

        internal static void Bind(ConfigFile cfg)
        {
            LoadSave = cfg.Bind("Route", "AutoLoadSave", "",
                "For unattended test runs: in the main menu, load this save of the current profile (its folder name or the " +
                "beginning of it, e.g. 03-08-00) AutoLoadSaveDelay seconds after the menu appears, instead of a click. Empty = off.");
            LoadSaveDelay = cfg.Bind("Route", "AutoLoadSaveDelay", 20f, "Seconds in the main menu before AutoLoadSave loads the save.");
            GameHour = cfg.Bind("Route", "AutoReplayGameHour", -1f, new ConfigDescription(
                "With AutoReplay: right after the save is loaded, move the game time forward to this hour of the current day " +
                "(as the game's own time skip: quest events of the skipped time run, the sun moves too). Only forward: a save " +
                "already past this hour keeps its time. -1 = off.", new AcceptableValueRange<float>(-1f, 23.99f)));
            Runs = cfg.Bind("Route", "AutoReplayRuns", 1, new ConfigDescription(
                "With AutoLoadSave: how many times to play the route in one game session. After each playback the same save is " +
                "loaded again in the running game (as the console's load_game), without restarting it.", new AcceptableValueRange<int>(1, 20)));
            Immortal = cfg.Bind("Route", "AutoReplayImmortal", false,
                "With AutoReplay: make the player immortal right after the save is loaded (the game's 'set -player immortal true').");
        }

        /// <summary>Every frame: the automatic save load from the main menu.</summary>
        internal static void MenuTick()
        {
            if (loadDone || string.IsNullOrEmpty(LoadSave.Value)) return;
            bool menu = SceneManager.GetSceneByName("Main").isLoaded;
            try
            {
                menu &= ServiceLocator.GetService<ISimulation>()?.Player == null;
            }
            catch (Exception)
            {
            }
            if (!menu)
            {
                menuSince = -1f;
                return;
            }
            if (menuSince < 0f)
            {
                menuSince = Time.realtimeSinceStartup;
                return;
            }
            if (Time.realtimeSinceStartup - menuSince < Mathf.Max(1f, LoadSaveDelay.Value)) return;
            loadDone = true;
            try
            {
                ProfilesService profiles = ServiceLocator.GetService<ProfilesService>();
                string profile = profiles?.Current?.Name;
                if (string.IsNullOrEmpty(profile))
                {
                    Plugin.Log.LogWarning("Route: AutoLoadSave: no current profile");
                    return;
                }
                string want = LoadSave.Value.Trim();
                string[] saves = Directory.GetDirectories(ProfilesUtility.ProfilePath(profile)).Select(Path.GetFileName).OrderBy(n => n).ToArray();
                string save = saves.FirstOrDefault(n => n == want) ?? saves.FirstOrDefault(n => n.StartsWith(want, StringComparison.Ordinal));
                if (save == null)
                {
                    Plugin.Log.LogWarning($"Route: AutoLoadSave: no save starting with '{want}' in profile {profile}");
                    return;
                }
                Plugin.Log.LogInfo($"Route: loading save {save} (profile {profile})");
                savePath = ProfilesUtility.SavePath(profile, save);
                CoroutineService.Instance.Route(LoadGameUtility.StartGameWithSave(savePath));
            }
            catch (Exception e)
            {
                Plugin.Log.LogError("Route: AutoLoadSave failed: " + e);
            }
        }

        /// <summary>After an automatic playback and its recording: load the save again for the next run, if runs are left.
        /// Returns true when it did (the caller then waits for the new load).</summary>
        internal static bool AfterRun()
        {
            runsDone++;
            if (savePath == null || runsDone >= Runs.Value)
            {
                if (savePath != null) Plugin.Log.LogInfo($"Route: all {runsDone} runs done");
                return false;
            }
            try
            {
                Plugin.Log.LogInfo($"Route: run {runsDone} of {Runs.Value} done; loading the save again");
                prepared = false;
                AwaitingReload = true;
                CoroutineService.Instance.Route(LoadGameUtility.RestartGameWithSave(savePath)); // as the in-game Load menu
                return true;
            }
            catch (Exception e)
            {
                AwaitingReload = false;
                Plugin.Log.LogError("Route: loading the save again failed: " + e);
                return false;
            }
        }

        /// <summary>Which reflection probes render the scene at run time, and what (layers, interval, time slicing).</summary>
        private static void LogReflections()
        {
            try
            {
                TOD_Sky sky = TOD_Sky.Instance;
                if (sky != null && sky.Reflection != null)
                {
                    TOD_ReflectionParameters r = sky.Reflection;
                    Plugin.Log.LogInfo($"Reflections: sky probe mode {r.Mode}, layers {Layers(r.CullingMask.value)}, time slicing {r.TimeSlicing}, " +
                                       $"every {r.UpdateInterval:0.###} s, clip {r.NearClipPlane:0.##}-{r.FarClipPlane:0.#} m, clear {r.ClearFlags}");
                }
                foreach (ReflectionProbe p in UnityEngine.Object.FindObjectsOfType<ReflectionProbe>())
                {
                    if (p.mode != UnityEngine.Rendering.ReflectionProbeMode.Realtime && p.mode != UnityEngine.Rendering.ReflectionProbeMode.Custom) continue;
                    Plugin.Log.LogInfo($"Reflections: probe '{p.name}' mode {p.mode}, refresh {p.refreshMode}, slicing {p.timeSlicingMode}, " +
                                       $"layers {Layers(p.cullingMask)}, clip {p.nearClipPlane:0.##}-{p.farClipPlane:0.#} m, resolution {p.resolution}");
                }
            }
            catch (Exception e)
            {
                Plugin.Log.LogWarning("Reflections: " + e.Message);
            }
        }

        private static string Layers(int mask)
        {
            if (mask == -1) return "all";
            var names = Enumerable.Range(0, 32).Where(i => (mask & (1 << i)) != 0).Select(i => string.IsNullOrEmpty(LayerMask.LayerToName(i)) ? i.ToString() : LayerMask.LayerToName(i));
            return "[" + string.Join(", ", names.ToArray()) + "]";
        }

        /// <summary>Once, when the player of a loaded save can first move (before the automatic playback's wait).</summary>
        internal static void Prepare()
        {
            if (prepared) return;
            prepared = true;
            LogReflections();
            if (Immortal.Value)
            {
                try
                {
                    IEntity player = ServiceLocator.GetService<ISimulation>().Player;
                    var p = player?.GetComponent<ParametersComponent>()?.GetByName<bool>(ParameterNameEnum.Immortal);
                    if (p != null)
                    {
                        p.Value = true;
                        Plugin.Log.LogInfo("Route: the player is immortal");
                    }
                    else
                    {
                        Plugin.Log.LogWarning("Route: the player has no Immortal parameter");
                    }
                }
                catch (Exception e)
                {
                    Plugin.Log.LogError("Route: making the player immortal failed: " + e);
                }
            }
            if (GameHour.Value >= 0f)
            {
                try
                {
                    TimeService ts = ServiceLocator.GetService<TimeService>();
                    TimeSpan now = ts.GameTime;
                    TimeSpan target = TimeSpan.FromDays(Math.Floor(now.TotalDays)) + TimeSpan.FromHours(GameHour.Value);
                    if (target > now)
                    {
                        TimeSpan add = target - now;
                        GameTimeManager.AddTime(new GameTime((ulong)Math.Round(add.TotalSeconds)));
                        Plugin.Log.LogInfo($"Route: game time moved forward from day {(int)now.TotalDays} {now.Hours:00}:{now.Minutes:00} " +
                                           $"by {add.TotalHours:0.##} h; now day {(int)ts.GameTime.TotalDays} {ts.GameTime.Hours:00}:{ts.GameTime.Minutes:00}, " +
                                           $"sun {ts.SolarTime.Hours:00}:{ts.SolarTime.Minutes:00}");
                    }
                    else
                    {
                        Plugin.Log.LogInfo($"Route: game time day {(int)now.TotalDays} {now.Hours:00}:{now.Minutes:00} is already past " +
                                           $"{GameHour.Value:0.##} h; not changed");
                    }
                }
                catch (Exception e)
                {
                    Plugin.Log.LogError("Route: moving the game time failed: " + e);
                }
            }
        }
    }
}
