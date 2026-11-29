using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using BepInEx.Configuration;
using Engine.Source.Blueprints.Effects;
using FlowCanvas;
using HarmonyLib;
using UnityEngine;

namespace Pathologic2WorldTuner
{
    /// <summary>
    /// Screen effects on the player (hits, falls, low health, infection, dreams, twyrine...). Each one is a small blueprint
    /// graph that writes named channels (Saturation, Contrast, Exposure, Temperature, Tint, Fov, Blur, WaveDistortion,
    /// ChromaticAbberation) through FloatOutputParameterNode, and the red/black vignette through VignetteOutputParameterNode;
    /// the effect mixer adds them up every frame [code]. 89 such graphs were found in the assets (2026-11-29 census); their
    /// GameObject names tell the source (NPCPunch..., PlayerFallDamage..., "Health", "Diseased Region", TvirinEffect...).
    /// Postfixes on the nodes' Value getters scale the value by source x channel. The source of a node (its graph's
    /// GameObject) and its channel are looked up once per node. Installed only while a value is not 1 or the tab is open
    /// (to show which effects are active now).
    /// </summary>
    internal static class ScreenFx
    {
        internal sealed class Source
        {
            public string Label, Key, Hint;
            public string[] Prefixes;
            public ConfigEntry<float> Scale;
            public float Default = 1f; // the mod's default (the game's value is always 1)
            public float LastSeen = -100f;
        }

        internal sealed class Channel
        {
            public string Label, Key;
            public string[] Names;
            public ConfigEntry<float> Scale;
        }

        // Source GameObject name prefixes (a "(Clone)" suffix is ignored). PlayerEndJump is the Landing camera push setting.
        internal static readonly Source[] Sources =
        {
            S("Hits taken", "HitsTaken", "blur, field-of-view kick and vignette when an NPC hits or stabs you",
                "NPCPunch", "NPCStab", "NPCKnife", "NPCStagger", "NPCKnockDown"),
            S("Your hits", "OwnHits", "field-of-view kick and blur of your own punches and knife hits", "PlayerPunch", "PlayerKnife", "PunchEffect"),
            S("Fall damage", "FallDamage", "blur, field-of-view kick and vignette when hurt by a fall", "PlayerFallDamage"),
            S("Low health", "LowHealth", "pulsing reddish vignette and colour while health is low (stays until healed)", "Health"),
            // Off by default: low stamina is normal in this game, and the grey filter only gets in the way of the picture.
            new Source { Label = "Low stamina", Key = "LowStamina", Hint = "grey, colder and darker picture while stamina is low",
                Prefixes = new[] { "Stamina" }, Default = 0f },
            S("Infected district", "InfectedDistrict", "colour shift while in an infected district", "Diseased Region"),
            S("Closed district", "ClosedDistrict", "colour shift while in a closed (blocked) district", "Blocked Region"),
            S("Diseased people nearby", "DiseasedNearby", "blur and vignette near diseased people", "NPCDiseasedEffect"),
            S("Infection", "Infection", "colour, darkening and blur when the infection strikes", "PlayerTumorEffect"),
            S("Twyrine", "Twyrine", "waves, colour and field of view from twyrine", "TvirinEffect"),
            S("Dizziness", "Dizziness", "blur, colour and vignette of dizziness", "DizzyEffect"),
            S("Dreams", "Dreams", "blur and colour of dreams", "DreamEffect", "TutorialDreamEffect"),
            S("Focus mode", "FocusMode", "colour and aberration of the focus (investigation) mode", "Focus Mode"),
            S("Stealth", "Stealth", "vignette while sneaking", "Stealth"),
            S("Morning and evening", "DayStartEnd", "colour at the start and the end of a day", "TheMorningOfTheDay", "TheEndOfTheDay"),
            S("Time stop", "TimeStop", "colour and aberration when time stops", "TimeStoppingVisualEffect", "MN_TimeStoppingEffect"),
            S("Earth healing", "EarthHealing", "blur, colour and vignette of the earth's healing", "EarthHealing"),
            S("Conversations", "Conversations", "fade of small talk", "FadeInSmallTalk"),
            S("Death", "Death", "vignette of death", "Dead_"),
            S("Pause menu", "PauseMenu", "grey picture behind the pause menu", "PauseEffect")
        };

        internal static readonly Channel[] Channels =
        {
            C("Blur", "Blur", "Blur"),
            C("Waves", "Waves", "WaveDistortion"),
            C("Field-of-view kicks", "Fov", "Fov"),
            C("Chromatic aberration", "Chromatic", "ChromaticAbberation"),
            C("Colour shifts", "Colour", "Saturation", "Contrast", "Exposure", "Temperature", "Tint"),
            C("Vignette", "Vignette", "Vignette")
        };

        private static Source S(string label, string key, string hint, params string[] prefixes) =>
            new Source { Label = label, Key = key, Hint = hint, Prefixes = prefixes };

        private static Channel C(string label, string key, params string[] names) => new Channel { Label = label, Key = key, Names = names };

        private sealed class NodeInfo
        {
            public Source Source;
            public Channel Channel;
        }

        private static readonly ConditionalWeakTable<object, NodeInfo> infos = new ConditionalWeakTable<object, NodeInfo>();
        private static readonly AccessTools.FieldRef<FloatOutputParameterNode, ValueInput<string>> floatName =
            AccessTools.FieldRefAccess<FloatOutputParameterNode, ValueInput<string>>("nameInput");
        private static readonly AccessTools.FieldRef<VignetteOutputParameterNode, ValueInput<string>> vignetteName =
            AccessTools.FieldRefAccess<VignetteOutputParameterNode, ValueInput<string>>("nameInput");

        private static Harmony harmony;
        private static bool patched;
        internal static bool Watching; // the tab is open: keep the hooks to show which effects are active

        internal static void BindConfig(ConfigFile cfg)
        {
            foreach (Source s in Sources)
            {
                s.Scale = cfg.Bind("ScreenFx.Sources", s.Key, s.Default, new ConfigDescription(
                    $"{s.Label}: {s.Hint}. Multiplier, 1 = as in the game, 0 = off." + (s.Default != 1f ? $" The mod's default: {s.Default:0.##}." : ""),
                    new AcceptableValueRange<float>(0f, 3f)));
                s.Scale.SettingChanged += (o, e) => Refresh();
            }
            foreach (Channel c in Channels)
            {
                c.Scale = cfg.Bind("ScreenFx.Channels", c.Key, 1f, new ConfigDescription(
                    $"{c.Label} of every screen effect: multiplier, 1 = as in the game, 0 = off.", new AcceptableValueRange<float>(0f, 3f)));
                c.Scale.SettingChanged += (o, e) => Refresh();
            }
        }

        private static bool AnyChanged
        {
            get
            {
                foreach (Source s in Sources)
                {
                    if (Math.Abs(s.Scale.Value - 1f) > 0.0001f) return true;
                }
                foreach (Channel c in Channels)
                {
                    if (Math.Abs(c.Scale.Value - 1f) > 0.0001f) return true;
                }
                return false;
            }
        }

        internal static void Refresh()
        {
            bool need = AnyChanged || Watching;
            if (need == patched)
            {
                return;
            }
            try
            {
                harmony = harmony ?? new Harmony(Plugin.Guid + ".screenfx");
                if (need)
                {
                    harmony.PatchAll(typeof(ScreenFxPatches));
                    harmony.PatchAll(typeof(ScreenFxVignettePatch));
                    patched = true;
                }
                else
                {
                    harmony.UnpatchSelf();
                    patched = false;
                }
            }
            catch (Exception e)
            {
                Plugin.LogOnce("screenfx", "Screen effects: " + e);
            }
        }

        private static NodeInfo InfoOf(object node, ValueInput<string> nameInput, Component agent)
        {
            if (infos.TryGetValue(node, out NodeInfo info))
            {
                return info;
            }
            info = new NodeInfo();
            string channel = nameInput?.value;
            foreach (Channel c in Channels)
            {
                if (Array.IndexOf(c.Names, channel) >= 0)
                {
                    info.Channel = c;
                    break;
                }
            }
            string go = agent != null ? agent.gameObject.name : null;
            if (go != null)
            {
                if (go.EndsWith("(Clone)", StringComparison.Ordinal))
                {
                    go = go.Substring(0, go.Length - 7);
                }
                foreach (Source s in Sources)
                {
                    foreach (string p in s.Prefixes)
                    {
                        if (go.StartsWith(p, StringComparison.Ordinal))
                        {
                            info.Source = s;
                            break;
                        }
                    }
                    if (info.Source != null)
                    {
                        break;
                    }
                }
            }
            infos.Add(node, info);
            return info;
        }

        private static float Factor(NodeInfo info)
        {
            if (info.Source != null)
            {
                info.Source.LastSeen = Time.unscaledTime;
            }
            return (info.Source != null ? info.Source.Scale.Value : 1f) * (info.Channel != null ? info.Channel.Scale.Value : 1f);
        }

        internal static void ScaleFloat(FloatOutputParameterNode node, ref float value)
        {
            NodeInfo info = InfoOf(node, floatName(node), node.graph != null ? node.graph.agent : null);
            float k = Factor(info);
            if (k != 1f)
            {
                value *= k;
            }
        }

        internal static void ScaleVignette(VignetteOutputParameterNode node, ref IntensityParameter<Color> value)
        {
            NodeInfo info = InfoOf(node, vignetteName(node), node.graph != null ? node.graph.agent : null);
            float k = Factor(info);
            if (k != 1f)
            {
                value.Intensity *= k;
            }
        }

        internal static void ResetAll()
        {
            foreach (Source s in Sources) s.Scale.Value = 1f;
            foreach (Channel c in Channels) c.Scale.Value = 1f;
        }
    }

    /// <summary>Installed while a screen-effect multiplier is not 1 or the Screen Effects tab is open.</summary>
    [HarmonyPatch]
    internal static class ScreenFxPatches
    {
        [HarmonyPatch(typeof(FloatOutputParameterNode), nameof(FloatOutputParameterNode.Value), MethodType.Getter)]
        [HarmonyPostfix]
        private static void FloatValue(FloatOutputParameterNode __instance, ref float __result)
        {
            if (__result == 0f)
            {
                return;
            }
            try
            {
                ScreenFx.ScaleFloat(__instance, ref __result);
            }
            catch (Exception e)
            {
                Plugin.LogOnce("screenfx-float", "Screen effects: " + e.Message);
            }
        }

    }

    /// <summary>Installed together with ScreenFxPatches.</summary>
    [HarmonyPatch]
    internal static class ScreenFxVignettePatch
    {
            private static MethodBase TargetMethod()
            {
                // Explicit implementation of IParameter<IntensityParameter<Color>>.Value.
                foreach (MethodInfo m in typeof(VignetteOutputParameterNode).GetMethods(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public))
                {
                    if (m.Name.EndsWith("get_Value", StringComparison.Ordinal) && m.ReturnType == typeof(IntensityParameter<Color>))
                    {
                        return m;
                    }
                }
                return null;
            }

            private static void Postfix(VignetteOutputParameterNode __instance, ref IntensityParameter<Color> __result)
            {
                if (__result.Intensity == 0f)
                {
                    return;
                }
                try
                {
                    ScreenFx.ScaleVignette(__instance, ref __result);
                }
                catch (Exception e)
                {
                    Plugin.LogOnce("screenfx-vignette", "Screen effects: " + e.Message);
                }
            }
    }
}
