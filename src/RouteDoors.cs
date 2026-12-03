using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using Engine.Common;
using Engine.Common.Components.Interactable;
using Engine.Common.Services;
using Engine.Source.Components;
using HarmonyLib;
using UnityEngine;

namespace Pathologic2WorldTuner
{
    /// <summary>
    /// Doors in recorded routes. Entering and leaving a house is an interaction with its door (the game's E: types Indoor,
    /// Outdoor, OpenDoor, CloseDoor, all through InteractableComponent.BeginInteract), not a position, so playing positions
    /// back alone walks through empty house shells. While a route is recorded this notes each such interaction of the player
    /// (time, type, the door's entity) in route_*.doors.csv next to the route; during playback, at the same time, it starts
    /// the same interaction, on the object the player is looking at if that is the same door (as pressing E), else on the
    /// door found by its id. Dialogs, looting and the rest are not recorded.
    /// </summary>
    internal static class RouteDoors
    {
        private struct DoorEvent
        {
            public float T;
            public InteractType Type;
            public Guid Id;
            public string Name;
        }

        private static readonly List<DoorEvent> events = new List<DoorEvent>();
        private static Harmony harmony;
        private static bool recording;
        private static float recordStart;
        private static int cursor;

        private static bool IsDoor(InteractType t) =>
            t == InteractType.Indoor || t == InteractType.Outdoor || t == InteractType.OpenDoor || t == InteractType.CloseDoor;

        internal static int Count => events.Count;

        internal static void BeginRecording(float start)
        {
            events.Clear();
            recordStart = start;
            recording = true;
            try
            {
                if (harmony == null)
                {
                    harmony = new Harmony(Plugin.Guid + ".route-doors");
                    harmony.Patch(AccessTools.Method(typeof(InteractableComponent), nameof(InteractableComponent.BeginInteract)),
                        prefix: new HarmonyMethod(typeof(RouteDoors), nameof(BeginInteractPrefix)));
                }
            }
            catch (Exception e)
            {
                Plugin.Log.LogError("Route: doors are not recorded (patching failed): " + e.Message);
            }
        }

        internal static void EndRecording() => recording = false;

        private static void BeginInteractPrefix(InteractableComponent __instance, IEntity player, InteractType type)
        {
            if (!recording || !IsDoor(type)) return;
            try
            {
                if (player == null || player != ServiceLocator.GetService<ISimulation>().Player) return;
                IEntity owner = __instance.Owner;
                events.Add(new DoorEvent { T = Time.realtimeSinceStartup - recordStart, Type = type, Id = owner.Id, Name = owner.Name ?? "" });
                Plugin.Log.LogInfo($"Route: recorded door {type} at {Time.realtimeSinceStartup - recordStart:0.0} s: {owner.Name}");
            }
            catch (Exception)
            {
            }
        }

        private static string DoorsFile(string routeFile) => Path.ChangeExtension(routeFile, ".doors.csv");

        internal static void Save(string routeFile)
        {
            if (events.Count == 0) return;
            var sb = new StringBuilder("t_s,type,id,name\n");
            foreach (DoorEvent e in events)
            {
                sb.Append(e.T.ToString("0.000", CultureInfo.InvariantCulture)).Append(',').Append(e.Type).Append(',').Append(e.Id)
                  .Append(',').Append(e.Name.Replace(',', ' ')).Append('\n');
            }
            File.WriteAllText(DoorsFile(routeFile), sb.ToString(), new UTF8Encoding(false));
            Plugin.Log.LogInfo($"Route: {events.Count} door interactions saved with the route");
        }

        internal static void Load(string routeFile)
        {
            events.Clear();
            cursor = 0;
            string file = DoorsFile(routeFile);
            if (!File.Exists(file)) return;
            string[] lines = File.ReadAllLines(file);
            for (int i = 1; i < lines.Length; i++)
            {
                string[] p = lines[i].Split(new[] { ',' }, 4);
                if (p.Length < 3) continue;
                try
                {
                    events.Add(new DoorEvent
                    {
                        T = float.Parse(p[0], CultureInfo.InvariantCulture),
                        Type = (InteractType)Enum.Parse(typeof(InteractType), p[1]),
                        Id = new Guid(p[2]),
                        Name = p.Length > 3 ? p[3] : ""
                    });
                }
                catch (Exception)
                {
                }
            }
        }

        /// <summary>
        /// ThereAndBack: the way back passes the same doors in the reverse order, at the mirrored times (2·end − t), each the
        /// other way round: where the player went out (Outdoor) it now goes in (Indoor), an opened door is closed again.
        /// </summary>
        internal static void AppendWayBack(float end)
        {
            for (int i = events.Count - 1; i >= 0; i--)
            {
                DoorEvent e = events[i];
                e.T = 2f * end - e.T;
                e.Type = Opposite(e.Type);
                events.Add(e);
            }
        }

        private static InteractType Opposite(InteractType t)
        {
            switch (t)
            {
                case InteractType.Indoor: return InteractType.Outdoor;
                case InteractType.Outdoor: return InteractType.Indoor;
                case InteractType.OpenDoor: return InteractType.CloseDoor;
                case InteractType.CloseDoor: return InteractType.OpenDoor;
                default: return t;
            }
        }

        /// <summary>Every frame of a playback: the door interactions due by now.</summary>
        internal static void Tick(float elapsed)
        {
            while (cursor < events.Count && events[cursor].T <= elapsed)
            {
                Fire(events[cursor], elapsed);
                cursor++;
            }
        }

        private static void Fire(DoorEvent e, float elapsed)
        {
            string how = "not found";
            try
            {
                IEntity player = ServiceLocator.GetService<ISimulation>().Player;
                InteractableComponent target = null;
                InteractableComponent looked = player?.GetComponent<PlayerInteractableComponent>()?.Interactable;
                if (looked != null && !looked.IsDisposed && looked.Owner != null && looked.Owner.Id == e.Id)
                {
                    target = looked;
                    how = "looked at";
                }
                else
                {
                    target = ServiceLocator.GetService<ISimulation>().Get(e.Id)?.GetComponent<InteractableComponent>();
                    if (target != null) how = "by id";
                }
                target?.BeginInteract(player, e.Type);
            }
            catch (Exception ex)
            {
                how = "failed: " + ex.Message;
            }
            Plugin.Log.LogInfo($"Route: door {e.Type} at {elapsed:0.0} s (recorded {e.T:0.0} s): {e.Name} ({how})");
        }
    }
}
