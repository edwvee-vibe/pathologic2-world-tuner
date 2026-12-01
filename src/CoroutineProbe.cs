using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using BepInEx.Configuration;
using HarmonyLib;
using UnityEngine;

namespace Pathologic2WorldTuner
{
    /// <summary>
    /// Diagnostics: which coroutines of the game make a frame long. Every compiler-made iterator (coroutine body) of
    /// Assembly-CSharp gets a timed MoveNext; in a frame where they took more than ThresholdMs in all, LogOutput.log gets one
    /// line with the frame number (the "frame" column of the recorder's files) and the slowest ones with their owner (the
    /// game object, or the blueprint's object for blueprint nodes). Off by default; takes effect at the next game start.
    /// </summary>
    internal static class CoroutineProbe
    {
        internal static ConfigEntry<bool> Enabled;
        internal static ConfigEntry<float> ThresholdMs;

        private sealed class Entry
        {
            public string Name;
            public double Ms;
            public int Count;
        }

        private static readonly Dictionary<Type, FieldInfo> thisFields = new Dictionary<Type, FieldInfo>();
        private static readonly Dictionary<string, Entry> frameEntries = new Dictionary<string, Entry>();
        private static readonly List<Entry> sorted = new List<Entry>();
        private static int frame = -1, depth, resumes;
        private static double frameTotalMs;
        private static readonly double tickMs = 1000.0 / Stopwatch.Frequency;

        internal static void BindConfig(ConfigFile cfg)
        {
            Enabled = cfg.Bind("Debug", "ProfileCoroutines", false,
                "Diagnostics: time every coroutine of the game; in frames where they take more than CoroutineThresholdMs, write " +
                "the slowest ones with their owners to LogOutput.log. Takes effect at the next game start.");
            ThresholdMs = cfg.Bind("Debug", "CoroutineThresholdMs", 3f, "See ProfileCoroutines.");
        }

        internal static void Install(Harmony harmony)
        {
            if (!Enabled.Value) return;
            var prefix = new HarmonyMethod(typeof(CoroutineProbe), nameof(Prefix));
            var finalizer = new HarmonyMethod(typeof(CoroutineProbe), nameof(Finalizer));
            int patched = 0, failed = 0;
            var watch = Stopwatch.StartNew();
            Type[] types;
            try
            {
                types = typeof(NodeCanvas.Framework.Node).Assembly.GetTypes();
            }
            catch (ReflectionTypeLoadException e)
            {
                types = Array.FindAll(e.Types, t => t != null);
            }
            foreach (Type t in types)
            {
                if (t.DeclaringType == null || !t.Name.StartsWith("<") || !typeof(IEnumerator).IsAssignableFrom(t)) continue;
                if (t.IsGenericTypeDefinition) continue;
                MethodInfo move = t.GetMethod("MoveNext", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                if (move == null) continue;
                try
                {
                    harmony.Patch(move, prefix, finalizer: finalizer);
                    patched++;
                }
                catch (Exception)
                {
                    failed++;
                }
            }
            Plugin.Log.LogInfo($"Coroutine probe: {patched} coroutine bodies timed ({failed} could not be patched) in {watch.Elapsed.TotalSeconds:0.0} s; " +
                               $"frames over {ThresholdMs.Value} ms are logged");
        }

        private static void Prefix(out long __state)
        {
            int f = Time.frameCount;
            if (f != frame) Flush(f);
            depth++;
            __state = Stopwatch.GetTimestamp();
        }

        // A finalizer, not a postfix: it also runs when the coroutine throws (the game's do), so the nesting count stays right.
        private static Exception Finalizer(Exception __exception, object __instance, long __state)
        {
            Measure(__instance, __state);
            return __exception;
        }

        private static void Measure(object __instance, long __state)
        {
            double ms = (Stopwatch.GetTimestamp() - __state) * tickMs;
            depth--;
            if (depth == 0)
            {
                frameTotalMs += ms;
                resumes++;
            }
            if (ms < 0.2) return; // only the noticeable ones are named
            string name = Describe(__instance);
            if (!frameEntries.TryGetValue(name, out Entry e))
            {
                e = new Entry { Name = name };
                frameEntries[name] = e;
            }
            e.Ms += ms;
            e.Count++;
        }

        private static void Flush(int newFrame)
        {
            if (frame >= 0 && frameTotalMs >= ThresholdMs.Value)
            {
                sorted.Clear();
                sorted.AddRange(frameEntries.Values);
                sorted.Sort((a, b) => b.Ms.CompareTo(a.Ms));
                var sb = new System.Text.StringBuilder();
                sb.Append($"Coroutines: frame {frame}, {frameTotalMs:0.0} ms in {resumes} resumes:");
                for (int i = 0; i < sorted.Count && i < 12; i++)
                {
                    Entry e = sorted[i];
                    sb.Append(i == 0 ? " " : "; ").Append(e.Name).Append($" {e.Ms:0.00} ms");
                    if (e.Count > 1) sb.Append($" x{e.Count}");
                }
                Plugin.Log.LogInfo(sb.ToString());
            }
            frame = newFrame;
            depth = 0; // a new frame starts outside every coroutine
            frameTotalMs = 0;
            resumes = 0;
            frameEntries.Clear();
        }

        private static string Describe(object it)
        {
            Type t = it.GetType();
            string method = t.Name;
            int a = method.IndexOf('<'), b = method.IndexOf('>');
            if (a >= 0 && b > a) method = method.Substring(a + 1, b - a - 1);
            string name = t.DeclaringType.Name + "." + method;
            if (!thisFields.TryGetValue(t, out FieldInfo f))
            {
                f = t.GetField("<>4__this", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                thisFields[t] = f;
            }
            object owner = null;
            try
            {
                owner = f?.GetValue(it);
            }
            catch (Exception)
            {
            }
            string who = null;
            try
            {
                if (owner is Component c && c != null) who = c.gameObject.name;
                else if (owner is NodeCanvas.Framework.Node n)
                {
                    Component agent = n.graphAgent;
                    who = (agent != null ? agent.gameObject.name : "?") + " / " + n.name;
                }
            }
            catch (Exception)
            {
            }
            return who != null ? name + " [" + who + "]" : name;
        }
    }
}
