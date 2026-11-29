using System;
using System.Collections.Generic;
using System.Diagnostics;
using UnityEngine;
using UnityEngine.LowLevel;

namespace Pathologic2WorldTuner
{
    /// <summary>
    /// Splits every frame into the engine's PlayerLoop steps (physics, scripts, animation, rendering, asset loading...).
    /// A marker system is inserted before every second-level system of the player loop and after the last one of every
    /// top-level system; the time between two consecutive markers belongs to the system that runs between them.
    /// Profiler markers are not available in a release build, so this is the way to see what a long frame spent its time on.
    /// Installed only while recording; about 130 markers, each a timestamp read.
    /// </summary>
    internal static class FramePhases
    {
        /// <summary>Type of the inserted systems, used to find and remove them again.</summary>
        private struct RecorderMark
        {
        }

        internal static bool Active { get; private set; }

        /// <summary>Segment names ("PostLateUpdate.FinishFrameRendering"), one per marker, plus the extra slots.</summary>
        internal static string[] Names = new string[0];
        /// <summary>Top-level system of each segment ("PostLateUpdate"), "between" for the gaps after a top-level system.</summary>
        internal static string[] Phase = new string[0];
        internal static int Count; // markers; Names/Phase/acc have Count + Extra slots

        /// <summary>Extra slot: the recorder's own listing of scene assets, taken out of the script update it runs in.</summary>
        internal const int Extra = 1;
        internal static int ScanSlot => Count;

        private static double[] acc = new double[0];
        private static int lastIdx = -1;
        private static long lastTs;
        private static bool started;
        private static int fixedFirst = -1, updateFirst = -1, fixedSteps, frameId;
        private static readonly double TickMs = 1000.0 / Stopwatch.Frequency;

        /// <summary>Called at the start of every frame with the previous one: segment times (ms), fixed steps, total ms, frame number.</summary>
        internal static Action<double[], int, double, int> FrameDone;

        internal static int Find(string name)
        {
            for (int i = 0; i < Count; i++)
            {
                if (Names[i] == name) return i;
            }
            return -1;
        }

        internal static bool Install()
        {
            if (Active) return true;
            try
            {
                PlayerLoopSystem root = PlayerLoop.GetCurrentPlayerLoop();
                if (root.subSystemList == null) return false;
                var names = new List<string>();
                var phases = new List<string>();
                PlayerLoopSystem[] tops = root.subSystemList;
                for (int t = 0; t < tops.Length; t++)
                {
                    PlayerLoopSystem top = tops[t];
                    string topName = top.type != null ? top.type.Name : "?";
                    var list = new List<PlayerLoopSystem>();
                    if (top.subSystemList != null)
                    {
                        foreach (PlayerLoopSystem sub in top.subSystemList)
                        {
                            if (sub.type == typeof(RecorderMark)) continue; // left over (should not happen)
                            list.Add(Marker(names.Count));
                            names.Add(topName + "." + (sub.type != null ? sub.type.Name : "?"));
                            phases.Add(topName);
                            list.Add(sub);
                        }
                    }
                    list.Add(Marker(names.Count));
                    names.Add("(after " + topName + ")");
                    phases.Add("between");
                    top.subSystemList = list.ToArray();
                    tops[t] = top;
                }
                root.subSystemList = tops;

                Count = names.Count;
                names.Add("(recorder: listing scene assets)");
                phases.Add("Update");
                Names = names.ToArray();
                Phase = phases.ToArray();
                acc = new double[Count + Extra];
                fixedFirst = FirstOf("FixedUpdate");
                updateFirst = FirstOf("Update");
                lastIdx = -1;
                started = false;

                PlayerLoop.SetPlayerLoop(root);
                Active = true;
                return true;
            }
            catch (Exception e)
            {
                Plugin.Log.LogError("Recorder: cannot insert frame phase markers: " + e);
                return false;
            }
        }

        internal static void Uninstall()
        {
            if (!Active) return;
            Active = false;
            try
            {
                PlayerLoopSystem root = PlayerLoop.GetCurrentPlayerLoop();
                PlayerLoopSystem[] tops = root.subSystemList;
                for (int t = 0; t < tops.Length; t++)
                {
                    PlayerLoopSystem top = tops[t];
                    if (top.subSystemList == null) continue;
                    var list = new List<PlayerLoopSystem>(top.subSystemList.Length);
                    foreach (PlayerLoopSystem sub in top.subSystemList)
                    {
                        if (sub.type != typeof(RecorderMark)) list.Add(sub);
                    }
                    top.subSystemList = list.ToArray();
                    tops[t] = top;
                }
                root.subSystemList = tops;
                PlayerLoop.SetPlayerLoop(root);
            }
            catch (Exception e)
            {
                Plugin.Log.LogError("Recorder: cannot remove frame phase markers: " + e);
            }
        }

        private static int FirstOf(string top)
        {
            for (int i = 0; i < Count; i++)
            {
                if (Phase[i] == top) return i;
            }
            return -1;
        }

        private static PlayerLoopSystem Marker(int index)
        {
            return new PlayerLoopSystem
            {
                type = typeof(RecorderMark),
                updateDelegate = () => Mark(index)
            };
        }

        private static void Mark(int idx)
        {
            long now = Stopwatch.GetTimestamp();
            if (lastIdx >= 0)
            {
                acc[lastIdx] += (now - lastTs) * TickMs;
            }
            if (idx == 0)
            {
                if (started)
                {
                    double total = 0;
                    for (int i = 0; i < Count; i++) total += acc[i];
                    try
                    {
                        FrameDone?.Invoke(acc, fixedSteps, total, frameId);
                    }
                    catch (Exception e)
                    {
                        Plugin.LogOnce("recorder.phases", "Recorder: " + e);
                    }
                }
                Array.Clear(acc, 0, acc.Length);
                fixedSteps = 0;
                started = true;
                now = Stopwatch.GetTimestamp(); // the recorder's own work on the old frame is not counted in the new one
            }
            if (idx == fixedFirst) fixedSteps++;
            if (idx == updateFirst) frameId = Time.frameCount;
            lastIdx = idx;
            lastTs = now;
        }
    }
}
