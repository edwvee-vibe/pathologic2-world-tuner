using System;
using BepInEx.Configuration;
using UnityEngine;

namespace Pathologic2WorldTuner
{
    /// <summary>Tab "Render Quality": quality of the effects the game's graphics menu only switches on and off.</summary>
    internal static partial class Menu
    {
        private static float qualityInspectAt;
        private static float frameMs = 16f, gpuMs;
        private static readonly FrameTiming[] frameTimings = new FrameTiming[1];

        private static readonly AoSamples[] AoChoices = { AoSamples.Game, AoSamples.Low, AoSamples.Medium, AoSamples.High, AoSamples.VeryHigh };
        private static readonly ShadowMapSize[] MapChoices = { ShadowMapSize.Game, ShadowMapSize.Size2048, ShadowMapSize.Size4096, ShadowMapSize.Size8192 };
        private static readonly AnisoMode[] AnisoChoices = { AnisoMode.Game, AnisoMode.Forced16x };
        private static readonly DialogShadows[] DialogShadowChoices = { DialogShadows.Game, DialogShadows.Hard, DialogShadows.Soft };
        private static readonly SpotMapSize[] SpotMapChoices = { SpotMapSize.Game, SpotMapSize.Size256, SpotMapSize.Size512, SpotMapSize.Size1024, SpotMapSize.Size2048, SpotMapSize.Size4096 };

        private static void DrawQuality()
        {
            float now = Time.unscaledTime;
            if (now >= qualityInspectAt)
            {
                qualityInspectAt = now + 0.5f;
                QualityTweaks.Inspect();
            }
            DrawPresets(Presets.Quality);
            DrawFrameCost();

            // --- ambient occlusion
            GUILayout.Space(8);
            GUILayout.Label("Ambient occlusion (darkening in corners and contacts)", headerStyle);
            AmplifyOcclusionEffect ao = QualityTweaks.Ao;
            QualityTweaks.AoValues g = QualityTweaks.GameAo;
            ComponentStatus(ao, "SSAO");
            string gameSamples = g.Valid ? $"Game ({g.Samples})" : "Game";
            ChoiceRow("Samples", QualityTweaks.AoSampleCount, AoChoices, new[] { gameSamples, "Low", "Medium", "High", "Very high" });
            FloatRow("Intensity", QualityTweaks.AoIntensity, 0f, 1f, 0.05f, Mode.Absolute, g.Valid ? g.Intensity : 0.8f, v => $"{v:0.00}", QualityTweaks.Apply);
            FloatRow("Radius", QualityTweaks.AoRadius, 0.1f, 8f, 0.1f, Mode.Absolute, g.Valid ? g.Radius : 1.5f, v => $"{v:0.0} m", QualityTweaks.Apply);
            FloatRow("Contrast", QualityTweaks.AoPower, 0.5f, 8f, 0.1f, Mode.Absolute, g.Valid ? g.Power : 4f, v => $"{v:0.0}", QualityTweaks.Apply);
            FloatRow("Blur passes", QualityTweaks.AoBlurPasses, 1f, 4f, 1f, Mode.Absolute, g.Valid ? g.BlurPasses : 1f, v => $"{v:0}", QualityTweaks.Apply);
            FloatRow("Blur radius", QualityTweaks.AoBlurRadius, 1f, 4f, 1f, Mode.Absolute, g.Valid ? g.BlurRadius : 2f, v => $"{v:0}", QualityTweaks.Apply);
            FloatRow("Blur edge sharpness", QualityTweaks.AoBlurSharpness, 0f, 20f, 0.5f, Mode.Absolute, g.Valid ? g.BlurSharpness : 10f, v => $"{v:0.0}", QualityTweaks.Apply);
            FloatRow("Fades out from", QualityTweaks.AoFadeStart, 10f, 1000f, 10f, Mode.AbsoluteLog, g.Valid ? g.FadeStart : 100f, Meters, QualityTweaks.Apply);
            FloatRow("Fade length", QualityTweaks.AoFadeLength, 10f, 1000f, 10f, Mode.AbsoluteLog, g.Valid ? g.FadeLength : 50f, Meters, QualityTweaks.Apply);
            GUILayout.Label("Amplify Occlusion (HBAO-like), switched on by SSAO in the game's menu. The game uses the lowest sample count: " +
                            "noisy, blotchy corners that the single blur pass smears. High costs about twice Low, Very high more; a second " +
                            "blur pass hides what noise is left. Contrast (power exponent) 4 gives the game's dark, hard edges; lower is softer. " +
                            "Fades out: the game drops the occlusion between 100 and 150 m. It does not reach NPC skin: see the next section.", hintStyle);

            // --- skin occlusion
            GUILayout.Space(8);
            GUILayout.Label("Skin occlusion (all NPC skin: faces, hands, bare bodies)", headerStyle);
            GUILayout.Label(SkinAo.Describe(), SkinAo.LoadError != null ? warnStyle : valueStyle);
            Toggle(" Occlusion on skin", SkinAo.Enabled);
            if (SkinAo.Enabled.Value)
            {
                SliderRow("Intensity", SkinAo.Intensity, 0f, 3f, v => $"{v:0.00}");
                SliderRow("Radius", SkinAo.Radius, 0.02f, 0.5f, v => $"{v * 100f:0} cm");
                SliderRow("Samples", SkinAo.Samples, 4f, 32f, v => $"{Mathf.Round(v):0}", 1f);
                SliderRow("Up to distance", SkinAo.MaxDistance, 5f, 150f, Meters, 1f);
                Toggle(" Also in dialog close-ups", SkinAo.InDialogs);
                Toggle(" Show only the occlusion (debug: skin painted white to black)", SkinAo.ShowOcclusion);
            }
            GUILayout.Label("NPC skin (faces, hands, bare bodies) uses a forward-only skin shader, drawn after the G-buffer where the game's SSAO puts " +
                            "its darkening, so it gets none and looks washed out in shade (most in overcast weather, when the sky light " +
                            "dominates). This draws the visible skin once more into a mask and computes its own occlusion there, with " +
                            "smooth normals and with what is around (nose, collar, hat brim, hair): only skin pixels change, the rest of " +
                            "the frame stays as the game draws it. It darkens the whole lighting of the skin, sunlit parts too (the " +
                            "game's skin shader cannot be told to darken only its sky light). Radius: 10-15 cm suits faces (eye sockets, " +
                            "nose, lips); larger also darkens necks under collars and hands near the body. Dialog close-ups (the speaker's own camera, " +
                            "lit by its own spot lights) are left alone unless switched on.", hintStyle);

            // --- contact shadows
            GUILayout.Space(8);
            GUILayout.Label("Contact shadows (small shadows where things touch)", headerStyle);
            NGSS_ContactShadows cs = QualityTweaks.Contact;
            QualityTweaks.ContactValues c = QualityTweaks.GameContact;
            ComponentStatus(cs, "Contact shadows");
            FloatRow("Ray samples", QualityTweaks.ContactSamples, 16f, 128f, 4f, Mode.Absolute, c.Valid ? c.Samples : 16f, v => $"{v:0}", QualityTweaks.Apply);
            FloatRow("Length", QualityTweaks.ContactLength, 1f, 4f, 0.1f, Mode.Absolute, c.Valid ? c.Length : 1f, v => $"{v:0.0}", QualityTweaks.Apply);
            FloatRow("Softness", QualityTweaks.ContactSoftness, 0.01f, 1f, 0.01f, Mode.Absolute, c.Valid ? c.Softness : 0.25f, v => $"{v:0.00}", QualityTweaks.Apply);
            FloatRow("Thickness", QualityTweaks.ContactWidth, 0.01f, 1f, 0.01f, Mode.Absolute, c.Valid ? c.Width : 0.1f, v => $"{v:0.00}", QualityTweaks.Apply);
            GUILayout.Label("NGSS screen-space shadows of the sun. The game traces 16 samples per ray (NGSS's own default is 64): thin " +
                            "shadows break into gaps. Cost grows with the samples.", hintStyle);

            // --- sun shadows
            GUILayout.Space(8);
            GUILayout.Label("Sun shadows", headerStyle);
            QualityTweaks.SunValues s = QualityTweaks.GameSun;
            Light sun = QualityTweaks.Sun;
            GUILayout.Label(sun == null ? "The sun is not found (main menu or loading)."
                : $"Now: {QualitySettings.shadows}, {QualitySettings.shadowResolution}, {QualitySettings.shadowCascades} cascades, " +
                  $"map {(sun.shadowCustomResolution > 0 ? sun.shadowCustomResolution.ToString() : "chosen by Unity")}" +
                  (QualityTweaks.Ngss != null ? $", NGSS samples {QualityTweaks.Ngss.NGSS_FILTER_SAMPLERS}/{QualityTweaks.Ngss.NGSS_TEST_SAMPLERS}" : ""),
                valueStyle);
            ChoiceRow("Shadow map size", QualityTweaks.SunShadowMap, MapChoices,
                new[] { s.MapSize > 0 ? $"Game ({s.MapSize})" : "Game (Unity)", "2048", "4096", "8192" });
            FloatRow("Filter samples", QualityTweaks.SunFilterSamples, 4f, 128f, 1f, Mode.Absolute, s.Valid ? s.Filter : 24f, v => $"{v:0}", QualityTweaks.Apply);
            FloatRow("Blocker samples", QualityTweaks.SunBlockerSamples, 2f, 64f, 1f, Mode.Absolute, s.Valid ? s.Blocker : 12f, v => $"{v:0}", QualityTweaks.Apply);
            GUILayout.Label("Shadow map: Unity picks up to 4096 at the menu's highest shadow quality; 8192 makes shadows sharper and " +
                            "steadier far from the camera, costs about 128-256 MB of video memory and more time drawing shadow casters. " +
                            "NGSS soft shadows: the menu's highest shadow quality gives 24 filter / 12 blocker samples (NGSS's own default " +
                            "48 / 16); more samples = smoother penumbra with less noise. The game writes its samples again whenever the " +
                            "graphics menu is applied; the mod puts its own back right after.", hintStyle);

            // --- volumetric light
            GUILayout.Space(8);
            GUILayout.Label("Volumetric light (light shafts, glow around lamps)", headerStyle);
            VolumetricLightRenderer vr = QualityTweaks.Volumetric;
            GUILayout.Label(vr == null ? "Not found (main menu or loading)."
                : vr.enabled ? $"On in the game's menu, resolution {vr.Resolution}." : "Off in the game's menu (Volumetric lighting): these settings do nothing until it is on.",
                vr != null && !vr.enabled ? warnStyle : valueStyle);
            FloatRow("Samples per ray", QualityTweaks.VolumetricSamples, 3f, 32f, 1f, Mode.Absolute, 3f, v => $"{v:0}", QualityTweaks.Apply);
            GUILayout.Label("The game marches every light ray in only 3 steps and hides the banding with noise and blur, so shafts " +
                            "shimmer. 6-12 is calmer; the cost grows with the samples (and with the menu's resolution). " +
                            "This one is set every frame by a small hook, installed only while the value is not Game.", hintStyle);

            // --- dialog close-ups
            GUILayout.Space(8);
            GUILayout.Label("Dialog close-ups (lights of the speaker)", headerStyle);
            GUILayout.Label(DialogLighting.Describe(), DialogLighting.Open ? valueStyle : hintStyle);
            ChoiceRow("Key and back light shadows", DialogLighting.Shadows, DialogShadowChoices, new[] { "Game", "Hard", "Soft" });
            ChoiceRow("Shadow map size", DialogLighting.MapSize, SpotMapChoices, new[] { "Game (Unity)", "256", "512", "1024", "2048", "4096" });
            bool fill = GUILayout.Toggle(DialogLighting.FillShadows.Value, " The fill light casts shadows too (the game: none)");
            if (fill != DialogLighting.FillShadows.Value)
            {
                DialogLighting.FillShadows.Value = fill;
                QualityTweaks.Apply();
                Plugin.RequestSave();
            }
            GUILayout.Label("In a dialog the speaker is drawn by a camera of its own and lit by three spot lights that light only " +
                            "the speaker: key (warm, from the front side), back (cold rim from behind) and a weak fill. The key and " +
                            "back lights are set to hard shadows, which hardly show in the game. Soft goes through the game's NGSS " +
                            "lighting shader: the shadows of the nose and hair strands appear, thin and sharp. A coarse map (256-512) " +
                            "makes their edges wide and blurry, a fine one (2048-4096) sharper still. The settings of the sections above do not reach the speaker: that camera has no AO or contact shadows.", hintStyle);

            // --- textures
            GUILayout.Space(8);
            GUILayout.Label("Textures", headerStyle);
            ChoiceRow("Anisotropic filtering", QualityTweaks.Anisotropic, AnisoChoices,
                new[] { $"Game ({QualityTweaksAnisoText()})", "16x everywhere" });
            GUILayout.Label("Sharper ground and walls at grazing angles. The menu's switch forces Unity's default level (9x) on textures " +
                            "that have none; this forces 16x. Almost free on any modern GPU. Texture streaming (memory budget, mip " +
                            "reduction) is on the Memory & Loading tab.", hintStyle);

            GUILayout.Space(8);
            GUILayout.BeginHorizontal();
            if (GUILayout.Button("All to game values", GUILayout.Width(170)))
            {
                pending.Clear();
                QualityTweaks.ResetAll();
                DialogLighting.ResetAll();
                SkinAo.ResetAll();
                QualityTweaks.Apply();
                Plugin.RequestSave();
            }
            GUILayout.EndHorizontal();
            GUILayout.Label("Everything here is changed in memory and applied again after loading and after the game's graphics menu. " +
                            "The game's menu still switches each effect on and off.", hintStyle);
        }

        private static void Toggle(string label, ConfigEntry<bool> entry)
        {
            bool v = GUILayout.Toggle(entry.Value, label);
            if (v != entry.Value)
            {
                entry.Value = v;
                QualityTweaks.Apply();
                Plugin.RequestSave();
            }
        }

        /// <summary>A plain slider for a setting with no "game" value (the skin occlusion is the mod's own).</summary>
        private static void SliderRow(string label, ConfigEntry<float> entry, float min, float max, Func<float, string> text, float step = 0f)
        {
            GUILayout.BeginHorizontal();
            GUILayout.Label(label, GUILayout.Width(LabelWidth));
            float v = GUILayout.HorizontalSlider(entry.Value, min, max, GUILayout.Width(SliderWidth));
            if (step > 0f)
            {
                v = Mathf.Round(v / step) * step;
            }
            GUILayout.Label(text(v), valueStyle, GUILayout.Width(ValueWidth));
            GUILayout.FlexibleSpace();
            GUILayout.EndHorizontal();
            if (!Mathf.Approximately(v, entry.Value))
            {
                entry.Value = v;
                QualityTweaks.Apply();
                Plugin.RequestSave();
            }
        }

        private static string QualityTweaksAnisoText() =>
            QualitySettings.anisotropicFiltering == AnisotropicFiltering.Disable ? "off" : "menu";

        /// <summary>The frame time (and the GPU time, where Unity reports it) and the A/B button.</summary>
        private static void DrawFrameCost()
        {
            if (Event.current.type == EventType.Repaint)
            {
                frameMs = Mathf.Lerp(frameMs, Time.unscaledDeltaTime * 1000f, 0.05f);
                try
                {
                    FrameTimingManager.CaptureFrameTimings();
                    if (FrameTimingManager.GetLatestTimings(1, frameTimings) > 0 && frameTimings[0].gpuFrameTime > 0.0)
                    {
                        gpuMs = Mathf.Lerp(gpuMs <= 0f ? (float)frameTimings[0].gpuFrameTime : gpuMs, (float)frameTimings[0].gpuFrameTime, 0.05f);
                    }
                }
                catch (Exception)
                {
                    gpuMs = 0f; // not available in this build
                }
            }
            GUILayout.BeginHorizontal();
            GUILayout.Label($"Frame {frameMs:0.0} ms ({1000f / Mathf.Max(0.1f, frameMs):0} fps)" + (gpuMs > 0f ? $", GPU {gpuMs:0.0} ms" : ""),
                valueStyle, GUILayout.Width(300));
            GUILayout.FlexibleSpace();
            bool cmp = QualityTweaks.CompareWithGame;
            if (GUILayout.Button(cmp ? "Showing GAME values: click to return" : "Compare with the game (A/B)",
                    cmp ? selectedButton : GUI.skin.button, GUILayout.Width(300)))
            {
                QualityTweaks.CompareWithGame = !cmp;
                QualityTweaks.Apply();
            }
            GUILayout.EndHorizontal();
            GUILayout.Label("A/B puts the game's values back for as long as it is pressed in (not saved; ends when the tab or window " +
                            "is closed). Look at the same view and the frame time to see what a setting gives and costs.", hintStyle);
        }

        private static void ComponentStatus(Behaviour b, string menuName)
        {
            if (b == null)
            {
                GUILayout.Label("Not found (main menu or loading).", hintStyle);
            }
            else if (!b.enabled)
            {
                GUILayout.Label($"Off in the game's graphics menu ({menuName}): these settings take effect once it is on.", warnStyle);
            }
        }

        private static void ChoiceRow<T>(string label, ConfigEntry<T> entry, T[] values, string[] labels)
        {
            GUILayout.BeginHorizontal();
            GUILayout.Label(label, GUILayout.Width(LabelWidth));
            for (int i = 0; i < values.Length; i++)
            {
                bool on = Equals(entry.Value, values[i]);
                if (GUILayout.Button(labels[i], on ? selectedButton : GUI.skin.button) && !on)
                {
                    entry.Value = values[i];
                    QualityTweaks.Apply();
                    Plugin.RequestSave();
                }
            }
            GUILayout.FlexibleSpace();
            GUILayout.EndHorizontal();
        }
    }
}
