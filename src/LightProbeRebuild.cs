using System;
using System.Diagnostics;
using System.Threading;
using BepInEx.Configuration;
using Engine.Common.Services;
using Engine.Source.Services;
using UnityEngine;

namespace Pathologic2WorldTuner
{
    /// <summary>
    /// Light probes of additively loaded scenes. Unity 2022 does not rebuild the probe tetrahedralization when a scene with
    /// light probes is loaded or unloaded additively; it raises LightProbes.needsRetetrahedralization and expects the game to call
    /// LightProbes.Tetrahedralize. The game never does, so objects lit by probes (interior props: boards, crates, furniture; they are
    /// not lightmapped) keep the light of whatever probe set was built last (in a test run: the railway carriages streamed in from
    /// the street) and look flat-white. Only interiors have light probes, and they load through doors, so the events come when a
    /// house is entered or left (see .claude/notes/world-tuner.md).
    ///
    /// In every frame that had such events the probes are rebuilt once: synchronously (about 13 ms for ~2000 probes) or
    /// asynchronously (LightProbes.TetrahedralizeAsync on a worker thread; the old set is used until it completes).
    /// </summary>
    internal static class LightProbeRebuild
    {
        internal static ConfigEntry<bool> RebuildOnChange, Async, LogEvents;

        private static int pendingEvents;
        private static int pendingSince = -1;

        // Asynchronous rebuild in flight. The completion event may come from another thread: it only stores the time.
        private static bool inFlight;
        private static long inFlightStart;       // Stopwatch ticks
        private static int inFlightFrame;
        private static double inFlightCallMs;
        private static string inFlightReason;
        private static long completedAt;         // Stopwatch ticks, 0 = not yet (written by the completion event)

        internal static int Events { get; private set; }
        internal static int Rebuilds { get; private set; }
        internal static double LastMs { get; private set; }
        internal static double MaxMs { get; private set; }
        internal static double TotalMs { get; private set; }
        internal static int LastProbes { get; private set; }
        internal static bool LastAsync { get; private set; }
        internal static double LastCallMs { get; private set; }
        internal static int LastFrames { get; private set; }

        internal static void BindConfig(ConfigFile cfg)
        {
            RebuildOnChange = cfg.Bind("LightProbes", "RebuildOnChange", true,
                "Rebuild the light probe tetrahedralization in every frame in which a scene with light probes was loaded or unloaded " +
                "(in practice: entering or leaving a house). Fixes interior props that look flat-white.");
            Async = cfg.Bind("LightProbes", "Async", true,
                "Rebuild on a worker thread (LightProbes.TetrahedralizeAsync): no hitch, but for a few frames after entering a house " +
                "the props keep the old light. false = synchronous (LightProbes.Tetrahedralize, about 13 ms for ~2000 probes).");
            LogEvents = cfg.Bind("LightProbes", "LogEvents", true,
                "Write every light probe change and rebuild (probe count, time in ms, indoors or not) to the BepInEx log.");
        }

        internal static void Install()
        {
            LightProbes.needsRetetrahedralization += OnNeedsRetetrahedralization;
            LightProbes.tetrahedralizationCompleted += OnTetrahedralizationCompleted;
        }

        private static void OnNeedsRetetrahedralization()
        {
            Events++;
            if (pendingEvents++ == 0)
            {
                pendingSince = Time.frameCount;
            }
        }

        private static void OnTetrahedralizationCompleted()
        {
            if (inFlight)
            {
                Interlocked.Exchange(ref completedAt, Stopwatch.GetTimestamp());
            }
        }

        /// <summary>The frame tick is needed: events to handle or an asynchronous rebuild to finish.</summary>
        internal static bool Pending => pendingEvents > 0 || inFlight;

        internal static bool Busy => inFlight;

        internal static void FrameTick()
        {
            if (inFlight)
            {
                long done = Interlocked.Read(ref completedAt);
                if (done == 0)
                {
                    return; // still building; new events wait for it and start another rebuild after
                }
                FinishAsync(done);
            }
            if (pendingEvents == 0)
            {
                return;
            }
            int events = pendingEvents;
            int frames = Time.frameCount - pendingSince;
            pendingEvents = 0;
            pendingSince = -1;
            if (RebuildOnChange.Value)
            {
                Rebuild($"{events} change event(s)");
            }
            else if (LogEvents.Value)
            {
                Plugin.Log.LogInfo($"Light probes changed: {events} event(s) in {frames + 1} frame(s), {ProbeCount()} probes, " +
                                   $"{Where()}; not rebuilt (RebuildOnChange = false)");
            }
        }

        /// <summary>Rebuild now with the configured mode (also the window button). An asynchronous one already running is waited for.</summary>
        internal static void Rebuild(string reason)
        {
            if (inFlight)
            {
                pendingEvents++; // another rebuild after the current one
                return;
            }
            if (Async.Value)
            {
                Interlocked.Exchange(ref completedAt, 0);
                inFlight = true;
                inFlightReason = reason;
                inFlightFrame = Time.frameCount;
                inFlightStart = Stopwatch.GetTimestamp();
                LightProbes.TetrahedralizeAsync();
                inFlightCallMs = (Stopwatch.GetTimestamp() - inFlightStart) * 1000.0 / Stopwatch.Frequency;
                return;
            }
            var sw = Stopwatch.StartNew();
            LightProbes.Tetrahedralize();
            sw.Stop();
            Record(false, sw.Elapsed.TotalMilliseconds, sw.Elapsed.TotalMilliseconds, 0, reason);
        }

        private static void FinishAsync(long done)
        {
            inFlight = false;
            double ms = (done - inFlightStart) * 1000.0 / Stopwatch.Frequency;
            Record(true, ms, inFlightCallMs, Time.frameCount - inFlightFrame, inFlightReason);
        }

        private static void Record(bool async, double ms, double callMs, int frames, string reason)
        {
            Rebuilds++;
            LastAsync = async;
            LastMs = ms;
            LastCallMs = callMs;
            LastFrames = frames;
            MaxMs = Math.Max(MaxMs, ms);
            TotalMs += ms;
            LastProbes = ProbeCount();
            if (!LogEvents.Value)
            {
                return;
            }
            string how = async
                ? $"async: ready after {ms:0.0} ms / {frames} frame(s), the call took {callMs:0.00} ms on the main thread"
                : $"sync: {ms:0.0} ms on the main thread";
            Plugin.Log.LogInfo($"Light probes rebuilt ({reason}): {LastProbes} probes, {how}, {Where()}, frame {Time.frameCount}");
        }

        internal static int ProbeCount()
        {
            LightProbes probes = LightmapSettings.lightProbes;
            return probes != null ? probes.count : 0;
        }

        private static string Where()
        {
            try
            {
                InsideIndoorListener l = ServiceLocator.GetService<InsideIndoorListener>();
                if (l == null) return "location unknown";
                return l.InsideIndoor ? "indoors" : "outdoors";
            }
            catch (Exception)
            {
                return "location unknown";
            }
        }
    }
}
