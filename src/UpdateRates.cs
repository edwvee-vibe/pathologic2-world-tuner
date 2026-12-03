using System;
using System.Reflection;
using BepInEx.Configuration;
using Engine.Common;
using Engine.Common.Services;
using Engine.Services.Engine;
using Engine.Source.Commons;
using UnityEngine;

namespace Pathologic2WorldTuner
{
    /// <summary>
    /// The game runs some visible things through throttled updaters of UpdateService, with delays from
    /// ExternalOptimizationSettings.xml that are copied into the updaters when the service is created [code]:
    /// - the sun: TimeService advances the solar time every frame, but EnvironmentService copies it into TOD_Sky only from
    ///   EnvironmentUpdater = DelayUpdater(EnvironmentUpdateDelay 0.2 s), so the sun and every sun shadow move 5 times a
    ///   second (TOD_Sky itself, and its light, update every frame: Light.UpdateInterval is 0 in level1). The same call moves
    ///   the rain and falling leaves areas after the player;
    /// - weather changes: WeatherController copies the blended weather (fog, clouds, sky colours) into the sky from
    ///   WeatherUpdater = DelayUpdater(WeatherUpdateDelay 0.2 s);
    /// - birds of the random flocks: FlockChild flies (turn, speed, position) from FlockMoveUpdater =
    ///   SmoothUpdater(FlockMoveDelay 0.033 s): every bird moves 30 times a second, different birds in different frames.
    /// A delay of 0 makes either kind of updater run everything every frame. A DelayUpdater also skips frames the game marks
    /// as hitches (OptimizationService.FrameHasSpike, set while assets and behaviour trees load); with "every frame" the mod
    /// makes up for those frames itself (LateCatchUp). All three calls only copy state, so running them again is harmless.
    /// </summary>
    internal static class UpdateRates
    {
        internal sealed class Rate
        {
            internal readonly string Title;
            internal readonly string GameField; // the field in ExternalOptimizationSettings.xml
            internal readonly Func<UpdateService, IUpdater> Get;
            internal readonly float Fallback; // the game's delay if it cannot be read
            internal ConfigEntry<float> Entry;
            internal object Seen; // the updater the delays were read from (a new one in a new game session)
            internal float GameDelay = -1f;
            internal float Now = -1f;

            internal Rate(string title, string gameField, float fallback, Func<UpdateService, IUpdater> get)
            {
                Title = title;
                GameField = gameField;
                Fallback = fallback;
                Get = get;
            }

            internal float Game => GameDelay >= 0f ? GameDelay : Fallback;
            internal bool EveryFrame => Entry.Value == 0f;
        }

        internal const float MaxDelay = 2f;

        internal static readonly Rate Sun = new Rate("Sun and sun shadows", "EnvironmentUpdateDelay", 0.2f, us => us.EnvironmentUpdater);
        internal static readonly Rate Weather = new Rate("Weather changes", "WeatherUpdateDelay", 0.2f, us => us.WeatherUpdater);
        internal static readonly Rate Birds = new Rate("Bird flight", "FlockMoveDelay", 0.033f, us => us.FlockMoveUpdater);
        internal static readonly Rate[] All = { Sun, Weather, Birds };

        private static bool dirty;
        private static LateCatchUp catchUp;

        private static readonly FieldInfo delayUpdaterDelay = typeof(DelayUpdater).GetField("delay", BindingFlags.NonPublic | BindingFlags.Instance);
        private static readonly FieldInfo smoothUpdaterProxy = typeof(SmoothUpdater).GetField("updater", BindingFlags.NonPublic | BindingFlags.Instance);
        private static readonly FieldInfo proxyDelay = smoothUpdaterProxy?.FieldType.GetField("delay", BindingFlags.NonPublic | BindingFlags.Instance);

        internal static void BindConfig(ConfigFile cfg)
        {
            Sun.Entry = Bind(cfg, "SunInterval",
                "How often the time of day reaches the sky, seconds: the sun, the moon and their shadows (also the rain and falling " +
                "leaves areas following the player). 0 = every frame (default), -1 = the game's (0.2 s, 5 times a second). Costs next to nothing.");
            Weather.Entry = Bind(cfg, "WeatherInterval",
                "How often a weather change in progress reaches the sky and the fog, seconds. 0 = every frame (default), -1 = " +
                "the game's (0.2 s). Costs something only while the weather is changing.");
            Birds.Entry = Bind(cfg, "BirdInterval",
                "How often each bird of the random flocks moves, seconds. 0 = every frame (default; " +
                "all ~500 birds, a little CPU time), -1 = the game's (0.033 s, 30 times a second).");
            foreach (Rate r in All)
            {
                r.Entry.SettingChanged += (s, e) => dirty = true;
            }
            dirty = true;
        }

        private static ConfigEntry<float> Bind(ConfigFile cfg, string key, string text) =>
            cfg.Bind("UpdateRates", key, 0f, new ConfigDescription(text, new AcceptableValueRange<float>(-1f, MaxDelay)));

        internal static void Attach(GameObject host)
        {
            catchUp = host.AddComponent<LateCatchUp>();
            catchUp.enabled = false;
        }

        /// <summary>Twice a second.</summary>
        internal static void Tick()
        {
            // UpdateService reads ExternalOptimizationSettings when it is created: only touch it in a running game.
            if (MemoryTweaks.Service == null)
            {
                return;
            }
            UpdateService us = InstanceByRequest<UpdateService>.Instance;
            if (us == null)
            {
                return;
            }
            bool apply = dirty;
            dirty = false;
            bool catchUpNeeded = false;
            foreach (Rate r in All)
            {
                try
                {
                    IUpdater u = r.Get(us);
                    if (u == null)
                    {
                        continue;
                    }
                    bool fresh = !ReferenceEquals(u, r.Seen);
                    if (fresh)
                    {
                        r.Seen = u;
                        r.Now = ReadDelay(u);
                        if (r.GameDelay < 0f && r.Now >= 0f)
                        {
                            r.GameDelay = r.Now; // read before the mod changed anything
                            Plugin.Log.LogInfo($"Update rates: {r.Title.ToLowerInvariant()} every {r.Now:0.###} s (game)");
                        }
                    }
                    if (apply || (fresh && r.Entry.Value >= 0f))
                    {
                        float want = r.Entry.Value >= 0f ? r.Entry.Value : r.Game;
                        if (Math.Abs(r.Now - want) > 0.00001f && WriteDelay(u, want))
                        {
                            r.Now = want;
                            Plugin.Log.LogInfo($"Update rates: {r.Title.ToLowerInvariant()} " +
                                               (want == 0f ? "every frame" : $"every {want:0.###} s") +
                                               (r.Entry.Value < 0f ? " (game)" : ""));
                        }
                    }
                    if (r != Birds && r.EveryFrame && r.Now == 0f)
                    {
                        catchUpNeeded = true;
                    }
                }
                catch (Exception e)
                {
                    Plugin.LogOnce("updaterates" + r.GameField, $"Update rates: {r.Title}: {e}");
                }
            }
            if (catchUp != null && catchUp.enabled != catchUpNeeded)
            {
                catchUp.enabled = catchUpNeeded;
            }
        }

        private static float ReadDelay(IUpdater u)
        {
            if (u is DelayUpdater && delayUpdaterDelay != null)
            {
                return (float)delayUpdaterDelay.GetValue(u);
            }
            if (u is SmoothUpdater && smoothUpdaterProxy != null && proxyDelay != null)
            {
                return (float)proxyDelay.GetValue(smoothUpdaterProxy.GetValue(u));
            }
            return -1f;
        }

        private static bool WriteDelay(IUpdater u, float seconds)
        {
            if (u is DelayUpdater && delayUpdaterDelay != null)
            {
                delayUpdaterDelay.SetValue(u, seconds);
                return true;
            }
            if (u is SmoothUpdater && smoothUpdaterProxy != null && proxyDelay != null)
            {
                object proxy = smoothUpdaterProxy.GetValue(u); // boxed copy of the struct
                proxyDelay.SetValue(proxy, seconds);
                smoothUpdaterProxy.SetValue(u, proxy); // written back into the updater
                return true;
            }
            Plugin.LogOnce("updaterateswrite", $"Update rates: the {u.GetType().Name} delay cannot be set (game updated?)");
            return false;
        }

        /// <summary>
        /// Runs after the game's Update (where UpdateService runs the updaters) and before LateUpdate (where TOD_Sky reads the
        /// time and the game clears the hitch flag). In a frame marked as a hitch the game's DelayUpdaters did nothing, so the
        /// sun and the weather are brought up to date here. Enabled only while one of them is set to every frame.
        /// </summary>
        [DefaultExecutionOrder(32000)]
        internal sealed class LateCatchUp : MonoBehaviour
        {
            internal static int Frames; // hitch frames made up for, for the window

            private void Update()
            {
                IOptimizationService opt = ServiceCache.OptimizationService;
                if (opt == null || !opt.FrameHasSpike)
                {
                    return;
                }
                Frames++;
                try
                {
                    if (Sun.EveryFrame)
                    {
                        ServiceLocator.GetService<EnvironmentService>()?.ComputeUpdate();
                    }
                    if (Weather.EveryFrame)
                    {
                        WeatherTweaks.Controller?.ComputeUpdate();
                    }
                }
                catch (Exception e)
                {
                    Plugin.LogOnce("updateratescatchup", "Update rates: catching up a hitch frame: " + e);
                }
            }
        }
    }
}
