using BepInEx.Configuration;
using UnityEngine;

namespace Pathologic2WorldTuner
{
    /// <summary>Diagnostics: cap the frame rate (Application.targetFrameRate, vSync off) to test the game at a low frame
    /// rate without an external limiter. In memory only; 0 = as the game sets it.</summary>
    internal static class FrameCap
    {
        internal static ConfigEntry<int> Fps;

        internal static void BindConfig(ConfigFile cfg)
        {
            Fps = cfg.Bind("Debug", "FrameRateCap", 0, new ConfigDescription(
                "Diagnostics: limit the frame rate to this (0 = as the game sets it).", new AcceptableValueRange<int>(0, 300)));
        }

        /// <summary>Every frame (the game may set its own target when it applies the graphics settings).</summary>
        internal static void Tick()
        {
            int cap = Fps.Value;
            if (cap <= 0) return;
            if (Application.targetFrameRate != cap) Application.targetFrameRate = cap;
            if (QualitySettings.vSyncCount != 0) QualitySettings.vSyncCount = 0;
        }
    }
}
