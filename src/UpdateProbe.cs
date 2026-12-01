using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using BepInEx.Configuration;
using HarmonyLib;
using UnityEngine;

namespace Pathologic2WorldTuner
{
    /// <summary>
    /// Diagnostics: which scripts' Update / LateUpdate make a frame long. Every Update() and LateUpdate() of the game's
    /// MonoBehaviours (Assembly-CSharp) is timed; in a frame where they took more than UpdateThresholdMs in all, LogOutput.log
    /// gets one line with the frame number (the recorder's "frame" column) and the slowest ones with their game object and
    /// scene. Off by default; takes effect at the next game start. Costs some time in every frame while on.
    /// </summary>
    internal static class UpdateProbe
    {
        internal static ConfigEntry<bool> Enabled;
        internal static ConfigEntry<float> ThresholdMs;

        private sealed class Entry
        {
            public string Name;
            public double Ms;
            public int Count;
        }

        private static readonly Dictionary<string, Entry> frameEntries = new Dictionary<string, Entry>();
        private static readonly List<Entry> sorted = new List<Entry>();
        private static int frame = -1, calls;
        private static double frameTotalMs;
        private static readonly double tickMs = 1000.0 / Stopwatch.Frequency;

        internal static void BindConfig(ConfigFile cfg)
        {
            Enabled = cfg.Bind("Debug", "ProfileUpdates", false,
                "Diagnostics: time Update and LateUpdate of every script of the game; in frames where they take more than " +
                "UpdateThresholdMs, write the slowest ones with their objects to LogOutput.log. Takes effect at the next game start.");
            ThresholdMs = cfg.Bind("Debug", "UpdateThresholdMs", 6f, "See ProfileUpdates.");
        }

        internal static void Install(Harmony harmony)
        {
            if (!Enabled.Value) return;
            var prefix = new HarmonyMethod(typeof(UpdateProbe), nameof(Prefix));
            var finalizer = new HarmonyMethod(typeof(UpdateProbe), nameof(Finalizer));
            int patched = 0, failed = 0;
            var watch = Stopwatch.StartNew();
            // The game's code and every BepInEx plugin (mods have Update methods too); not Unity's or the system's.
            var typeList = new List<Type>();
            foreach (Assembly asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                string an = asm.GetName().Name;
                if (an.StartsWith("Unity") || an.StartsWith("System") || an.StartsWith("Mono") || an == "mscorlib" ||
                    an == "netstandard" || an.StartsWith("BepInEx") || an == "0Harmony") continue;
                try
                {
                    typeList.AddRange(asm.GetTypes());
                }
                catch (ReflectionTypeLoadException e)
                {
                    typeList.AddRange(Array.FindAll(e.Types, t => t != null));
                }
                catch (Exception)
                {
                }
            }
            Type[] types = typeList.ToArray();
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
            foreach (Type t in types)
            {
                if (!typeof(MonoBehaviour).IsAssignableFrom(t) || t.ContainsGenericParameters || t == typeof(UpdateProbe)) continue;
                foreach (string name in new[] { "Update", "LateUpdate" })
                {
                    MethodInfo m = t.GetMethod(name, flags, null, Type.EmptyTypes, null);
                    if (m == null || m.IsAbstract) continue;
                    try
                    {
                        harmony.Patch(m, prefix, finalizer: finalizer);
                        patched++;
                    }
                    catch (Exception)
                    {
                        failed++;
                    }
                }
            }
            Plugin.Log.LogInfo($"Update probe: {patched} Update/LateUpdate methods timed ({failed} could not be patched) in " +
                               $"{watch.Elapsed.TotalSeconds:0.0} s; frames over {ThresholdMs.Value} ms are logged");
        }

        private static void Prefix(out long __state)
        {
            int f = Time.frameCount;
            if (f != frame) Flush(f);
            __state = Stopwatch.GetTimestamp();
        }

        private static Exception Finalizer(Exception __exception, MonoBehaviour __instance, MethodBase __originalMethod, long __state)
        {
            double ms = (Stopwatch.GetTimestamp() - __state) * tickMs;
            frameTotalMs += ms;
            calls++;
            if (ms >= 0.3)
            {
                string name;
                try
                {
                    name = __originalMethod.DeclaringType.Assembly.GetName().Name.Replace("Assembly-CSharp", "game") + ":" +
                           __originalMethod.DeclaringType.Name + "." + __originalMethod.Name + " [" + __instance.gameObject.name + " / " +
                           __instance.gameObject.scene.name + "]";
                }
                catch (Exception)
                {
                    name = __originalMethod.DeclaringType.Name + "." + __originalMethod.Name;
                }
                if (!frameEntries.TryGetValue(name, out Entry e))
                {
                    e = new Entry { Name = name };
                    frameEntries[name] = e;
                }
                e.Ms += ms;
                e.Count++;
            }
            return __exception;
        }

        private static void Flush(int newFrame)
        {
            if (frame >= 0 && frameTotalMs >= ThresholdMs.Value)
            {
                sorted.Clear();
                sorted.AddRange(frameEntries.Values);
                sorted.Sort((a, b) => b.Ms.CompareTo(a.Ms));
                var sb = new System.Text.StringBuilder();
                sb.Append($"Updates: frame {frame}, {frameTotalMs:0.0} ms in {calls} calls:");
                for (int i = 0; i < sorted.Count && i < 10; i++)
                {
                    Entry e = sorted[i];
                    sb.Append(i == 0 ? " " : "; ").Append(e.Name).Append($" {e.Ms:0.00} ms");
                    if (e.Count > 1) sb.Append($" x{e.Count}");
                }
                Plugin.Log.LogInfo(sb.ToString());
            }
            frame = newFrame;
            frameTotalMs = 0;
            calls = 0;
            frameEntries.Clear();
        }
    }
}
