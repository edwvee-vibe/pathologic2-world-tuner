using System;
using System.Collections.Generic;
using BepInEx.Configuration;
using Engine.Source.Services.CameraServices;
using HarmonyLib;
using UnityEngine;

namespace Pathologic2WorldTuner
{
    internal enum DialogShadows
    {
        Game,
        Hard,
        Soft
    }

    internal enum SpotMapSize
    {
        Game,
        Size256,
        Size512,
        Size1024,
        Size2048,
        Size4096
    }

    /// <summary>
    /// The lights of dialog close-ups. For a dialog the game moves the speaker to the dialog layer (13), draws it with a camera
    /// of its own ([Camera] Dialog) and lights it with a rig of three spot lights that see only that layer
    /// (DialogCameraController.InternalInitialise, prefab "[Dialog] Rig"): Key (18, warm, hard shadows), Back (30, cold, hard
    /// shadows) and Fill (4, no shadows), range 3 m. A postfix on InternalInitialise remembers the rig; its shadows are set
    /// there and whenever a setting changes while the dialog is open. The rig is created anew for every dialog.
    /// </summary>
    internal static class DialogLighting
    {
        internal static ConfigEntry<DialogShadows> Shadows;
        internal static ConfigEntry<bool> FillShadows;
        internal static ConfigEntry<SpotMapSize> MapSize;

        private static readonly AccessTools.FieldRef<DialogCameraController, Light> keyRef =
            AccessTools.FieldRefAccess<DialogCameraController, Light>("keyLight");
        private static readonly AccessTools.FieldRef<DialogCameraController, Light> backRef =
            AccessTools.FieldRefAccess<DialogCameraController, Light>("backLight");
        private static readonly AccessTools.FieldRef<DialogCameraController, Light> fillRef =
            AccessTools.FieldRefAccess<DialogCameraController, Light>("fillLight");

        private struct GameLight
        {
            public LightShadows Shadows;
            public int Resolution;
        }

        private static Light key, back, fill;
        private static readonly Dictionary<int, GameLight> game = new Dictionary<int, GameLight>();

        internal static void BindConfig(ConfigFile cfg)
        {
            const string s = "Quality.Dialog";
            Shadows = cfg.Bind(s, "Shadows", DialogShadows.Game,
                "Shadows of the key and back lights of dialog close-ups: Game, Hard, Soft. In the game the rig's hard shadows hardly show; " +
                "Soft goes through the game's NGSS lighting shader and makes thin, visible shadows (hair strands, nose).");
            FillShadows = cfg.Bind(s, "FillLightShadows", false,
                "The fill light of dialog close-ups casts shadows too (the game: none). Soft unless Shadows is Hard.");
            MapSize = cfg.Bind(s, "ShadowMapSize", SpotMapSize.Game,
                "Shadow map size of the dialog lights: Game (chosen by Unity), Size256, Size512 (coarser map = wider, blurrier edges with Soft), Size1024, Size2048, Size4096.");
        }

        internal static bool Active => Shadows.Value != DialogShadows.Game || FillShadows.Value || MapSize.Value != SpotMapSize.Game;

        internal static void ResetAll()
        {
            Shadows.Value = DialogShadows.Game;
            FillShadows.Value = false;
            MapSize.Value = SpotMapSize.Game;
        }

        internal static bool Open => key != null || back != null || fill != null;

        /// <summary>Postfix of DialogCameraController.InternalInitialise: a new rig, its lights still as in the prefab.</summary>
        internal static void OnRig(DialogCameraController c)
        {
            game.Clear();
            key = keyRef(c);
            back = backRef(c);
            fill = fillRef(c);
            foreach (Light l in new[] { key, back, fill })
            {
                if (l != null)
                {
                    game[l.GetInstanceID()] = new GameLight { Shadows = l.shadows, Resolution = l.shadowCustomResolution };
                }
            }
            Apply();
        }

        internal static void Apply()
        {
            if (Shadows == null || !Open)
            {
                return;
            }
            bool useGame = QualityTweaks.CompareWithGame;
            LightShadows main = Shadows.Value == DialogShadows.Hard ? LightShadows.Hard : LightShadows.Soft;
            Set(key, useGame || Shadows.Value == DialogShadows.Game ? (LightShadows?)null : main, useGame);
            Set(back, useGame || Shadows.Value == DialogShadows.Game ? (LightShadows?)null : main, useGame);
            Set(fill, !useGame && FillShadows.Value ? (Shadows.Value == DialogShadows.Hard ? LightShadows.Hard : LightShadows.Soft) : (LightShadows?)null,
                useGame);
        }

        private static void Set(Light l, LightShadows? shadows, bool useGame)
        {
            if (l == null || !game.TryGetValue(l.GetInstanceID(), out GameLight g))
            {
                return;
            }
            LightShadows type = shadows ?? g.Shadows;
            if (l.shadows != type)
            {
                l.shadows = type;
            }
            int res = useGame ? g.Resolution : Resolution(MapSize.Value, g.Resolution);
            if (l.shadowCustomResolution != res)
            {
                l.shadowCustomResolution = res;
            }
        }

        private static int Resolution(SpotMapSize s, int gameValue)
        {
            switch (s)
            {
                case SpotMapSize.Size256: return 256;
                case SpotMapSize.Size512: return 512;
                case SpotMapSize.Size1024: return 1024;
                case SpotMapSize.Size2048: return 2048;
                case SpotMapSize.Size4096: return 4096;
                default: return gameValue;
            }
        }

        /// <summary>What the rig of the open dialog has now, for the window.</summary>
        internal static string Describe()
        {
            if (!Open)
            {
                return "No dialog now: the settings are applied when the next one starts (and at once while one is open).";
            }
            return $"Dialog open: key {Text(key)}, back {Text(back)}, fill {Text(fill)}.";
        }

        private static string Text(Light l)
        {
            if (l == null)
            {
                return "-";
            }
            string s = l.shadows == LightShadows.None ? "no shadows" : l.shadows.ToString().ToLowerInvariant() + " shadows";
            return l.shadows != LightShadows.None && l.shadowCustomResolution > 0 ? $"{s} {l.shadowCustomResolution}" : s;
        }
    }

    [HarmonyPatch]
    internal static class DialogPatches
    {
        [HarmonyPatch(typeof(DialogCameraController), "InternalInitialise")]
        [HarmonyPostfix]
        private static void InternalInitialisePostfix(DialogCameraController __instance)
        {
            try
            {
                DialogLighting.OnRig(__instance);
            }
            catch (Exception e)
            {
                Plugin.LogOnce("dialoglights", "Dialog lights: " + e);
            }
        }
    }
}
