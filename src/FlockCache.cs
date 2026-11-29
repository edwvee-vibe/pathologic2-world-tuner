using System;
using BepInEx.Configuration;
using HarmonyLib;
using UnityEngine;

namespace Pathologic2WorldTuner
{
    /// <summary>
    /// Birds: district scenes have bird landing spot controllers (LandingSpotController) whose flock controller is not set in
    /// the scene. Every time a district scene appears, each of them looks for one with Object.FindObjectOfType, which walks
    /// through every object in memory (3.8 ms per call on average in a recording, 36 calls in 5 minutes of walking, most of it
    /// in the frames where a district appears), and writes a line to Player.log. This remembers the controller found the
    /// first time and gives it to the others; if it is gone (destroyed), it is looked up again. Same result, no search.
    /// </summary>
    internal static class FlockCache
    {
        internal static ConfigEntry<bool> Enabled;
        internal static int Searches, Reused;

        private static Harmony harmony;
        private static bool patched;
        private static FlockController cached;

        internal static void BindConfig(ConfigFile cfg)
        {
            Enabled = cfg.Bind("Loading", "RememberFlockController", true,
                "Birds' landing spots in district scenes look for the flock controller through every object in memory each time " +
                "a district appears (about 4 ms in that frame). Remember it instead. Same result; false = as in the game.");
            Enabled.SettingChanged += (s, e) => Refresh();
        }

        internal static void Refresh()
        {
            try
            {
                harmony = harmony ?? new Harmony(Plugin.Guid + ".flock");
                if (Enabled.Value && !patched)
                {
                    harmony.PatchAll(typeof(FlockPatches));
                    patched = true;
                }
                else if (!Enabled.Value && patched)
                {
                    harmony.UnpatchSelf();
                    patched = false;
                    cached = null;
                }
            }
            catch (Exception e)
            {
                Plugin.LogOnce("flock", "Flock controller cache: " + e);
            }
        }

        [HarmonyPatch(typeof(LandingSpotController), nameof(LandingSpotController.Start))]
        private static class FlockPatches
        {
            private static void Prefix(LandingSpotController __instance)
            {
                if (__instance._flock != null)
                {
                    return; // set in the scene: the game does not search
                }
                if (cached == null) // also true when the remembered one was destroyed
                {
                    cached = UnityEngine.Object.FindObjectOfType<FlockController>();
                    Searches++;
                }
                if (cached != null)
                {
                    __instance._flock = cached; // the game's Start then skips its own search and log line
                    Reused++;
                }
            }
        }
    }
}
