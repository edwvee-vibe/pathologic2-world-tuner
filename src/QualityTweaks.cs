using System;
using BepInEx.Configuration;
using HarmonyLib;
using UnityEngine;

namespace Pathologic2WorldTuner
{
    internal enum AoSamples
    {
        Game,
        Low,
        Medium,
        High,
        VeryHigh
    }

    internal enum ShadowMapSize
    {
        Game,
        Size2048,
        Size4096,
        Size8192
    }

    internal enum AnisoMode
    {
        Game,
        Forced16x
    }

    /// <summary>
    /// Tab "Render Quality": the quality of effects the game's menu only switches on and off. The values live in the scene
    /// (level1, camera "[Camera] Main") and no code of the game changes them:
    /// - Amplify Occlusion (menu: SSAO): SampleCount Low, Intensity 0.8, Radius 1.5, PowerExponent 4, blur 1 pass of radius 2,
    ///   fade from 100 m over 50 m to nothing;
    /// - NGSS contact shadows (menu: Contact shadows): 16 ray samples, length 1, softness 0.25, ray width 0.1;
    /// - NGSS soft sun shadows: filter/blocker samples come from the menu's shadow quality (at most 24/12), the shadow map size
    ///   is Unity's (up to 4096 at Very high);
    /// - volumetric light: VolumetricLight sets 3 samples per ray every frame;
    /// - anisotropic filtering: the menu's switch is ForceEnable with Unity's default levels.
    /// Every value is -1 / Game = as in the game. The game's values are taken from each object the first time it is seen
    /// (a new camera after loading is taken again) and put back when a setting returns to Game.
    /// </summary>
    internal static class QualityTweaks
    {
        internal static ConfigEntry<AoSamples> AoSampleCount;
        internal static ConfigEntry<float> AoIntensity, AoRadius, AoPower, AoBlurPasses, AoBlurRadius, AoBlurSharpness, AoFadeStart, AoFadeLength;
        internal static ConfigEntry<float> ContactSamples, ContactLength, ContactSoftness, ContactWidth;
        internal static ConfigEntry<ShadowMapSize> SunShadowMap;
        internal static ConfigEntry<float> SunFilterSamples, SunBlockerSamples;
        internal static ConfigEntry<float> VolumetricSamples;
        internal static ConfigEntry<AnisoMode> Anisotropic;

        /// <summary>A/B comparison: while on, the game's values are shown (not saved).</summary>
        internal static bool CompareWithGame;

        private static bool touched;

        internal static void BindConfig(ConfigFile cfg)
        {
            const string ao = "Quality.AO", cs = "Quality.ContactShadows", sun = "Quality.SunShadows", vol = "Quality.VolumetricLight",
                tex = "Quality.Textures";
            AoSampleCount = cfg.Bind(ao, "Samples", AoSamples.Game,
                "Ambient occlusion (Amplify Occlusion, the menu's SSAO) sample count: Game (Low), Low, Medium, High, VeryHigh.");
            AoIntensity = Bind(cfg, ao, "Intensity", 0f, 1f, "Strength of the darkening. -1 = as in the game (0.8).");
            AoRadius = Bind(cfg, ao, "Radius", 0.1f, 8f, "Radius of the occlusion in metres. -1 = as in the game (1.5).");
            AoPower = Bind(cfg, ao, "PowerExponent", 0.5f, 8f, "Contrast of the occlusion (power exponent). -1 = as in the game (4).");
            AoBlurPasses = Bind(cfg, ao, "BlurPasses", 1f, 4f, "Bilateral blur passes (noise smoothing). -1 = as in the game (1).");
            AoBlurRadius = Bind(cfg, ao, "BlurRadius", 1f, 4f, "Bilateral blur radius. -1 = as in the game (2).");
            AoBlurSharpness = Bind(cfg, ao, "BlurSharpness", 0f, 20f, "Bilateral blur edge sharpness. -1 = as in the game (10).");
            AoFadeStart = Bind(cfg, ao, "FadeStart", 10f, 1000f, "Distance (m) where the occlusion starts to fade out. -1 = as in the game (100).");
            AoFadeLength = Bind(cfg, ao, "FadeLength", 10f, 1000f, "Length (m) of the fade-out. -1 = as in the game (50).");

            ContactSamples = Bind(cfg, cs, "RaySamples", 16f, 128f, "Contact shadow ray samples: fewer gaps in thin shadows. -1 = as in the game (16).");
            ContactLength = Bind(cfg, cs, "Length", 1f, 4f, "Contact shadow length. -1 = as in the game (1).");
            ContactSoftness = Bind(cfg, cs, "Softness", 0.01f, 1f, "Contact shadow softness. -1 = as in the game (0.25).");
            ContactWidth = Bind(cfg, cs, "RayWidth", 0.01f, 1f, "Contact shadow thickness (ray width). -1 = as in the game (0.1).");

            SunShadowMap = cfg.Bind(sun, "ShadowMapSize", ShadowMapSize.Game,
                "Size of the sun's shadow map: Game (Unity's, up to 4096 at Very high), Size2048, Size4096, Size8192.");
            SunFilterSamples = Bind(cfg, sun, "FilterSamples", 4f, 128f,
                "NGSS soft shadow filter samples: smoother shadow edges. -1 = as in the game (menu shadow quality: up to 24).");
            SunBlockerSamples = Bind(cfg, sun, "BlockerSamples", 2f, 64f,
                "NGSS blocker search samples (how soft each shadow edge is). -1 = as in the game (menu shadow quality: up to 12).");

            VolumetricSamples = Bind(cfg, vol, "Samples", 3f, 32f, "Volumetric light samples per ray: less noise and banding in light shafts. -1 = as in the game (3).");

            Anisotropic = cfg.Bind(tex, "Anisotropic", AnisoMode.Game, "Anisotropic filtering: Game (the menu's switch), Forced16x (16x on every texture).");
        }

        private static ConfigEntry<float> Bind(ConfigFile cfg, string section, string key, float min, float max, string description)
        {
            return cfg.Bind(section, key, -1f, new ConfigDescription(description, new AcceptableValueRange<float>(-1f, max)));
        }

        private static bool Set(ConfigEntry<float> e) => e.Value >= 0f;

        internal static bool Active =>
            AoSampleCount.Value != AoSamples.Game || Set(AoIntensity) || Set(AoRadius) || Set(AoPower) || Set(AoBlurPasses) ||
            Set(AoBlurRadius) || Set(AoBlurSharpness) || Set(AoFadeStart) || Set(AoFadeLength) ||
            Set(ContactSamples) || Set(ContactLength) || Set(ContactSoftness) || Set(ContactWidth) ||
            SunShadowMap.Value != ShadowMapSize.Game || Set(SunFilterSamples) || Set(SunBlockerSamples) ||
            Set(VolumetricSamples) || Anisotropic.Value != AnisoMode.Game;

        /// <summary>The value to use: the setting, or the game's (Game or while comparing).</summary>
        private static float Pick(ConfigEntry<float> e, float game) => !CompareWithGame && e.Value >= 0f ? e.Value : game;

        private static int PickInt(ConfigEntry<float> e, int game) => !CompareWithGame && e.Value >= 0f ? Mathf.RoundToInt(e.Value) : game;

        internal static void ResetAll()
        {
            AoSampleCount.Value = AoSamples.Game;
            foreach (ConfigEntry<float> e in new[] { AoIntensity, AoRadius, AoPower, AoBlurPasses, AoBlurRadius, AoBlurSharpness, AoFadeStart,
                         AoFadeLength, ContactSamples, ContactLength, ContactSoftness, ContactWidth, SunFilterSamples, SunBlockerSamples,
                         VolumetricSamples })
            {
                e.Value = -1f;
            }
            SunShadowMap.Value = ShadowMapSize.Game;
            Anisotropic.Value = AnisoMode.Game;
        }

        // ------------------------------------------------------------ the game's values

        internal struct AoValues
        {
            public bool Valid;
            public AmplifyOcclusionBase.SampleCountLevel Samples;
            public float Intensity, Radius, Power, BlurSharpness, FadeStart, FadeLength;
            public int BlurPasses, BlurRadius;
        }

        internal struct ContactValues
        {
            public bool Valid;
            public int Samples;
            public float Length, Softness, Width;
        }

        internal struct SunValues
        {
            public bool Valid;
            public int Filter, Blocker, MapSize;
        }

        internal static AoValues GameAo;
        internal static ContactValues GameContact;
        internal static SunValues GameSun;
        private static int aoId, contactId, ngssId, lightId;
        private static AnisotropicFiltering gameAniso;
        private static bool gameAnisoKnown, anisoTouched;

        // What the window shows about the objects (filled by Apply and Inspect).
        internal static AmplifyOcclusionEffect Ao;
        internal static NGSS_ContactShadows Contact;
        internal static NGSS_Directional Ngss;
        internal static Light Sun;
        internal static VolumetricLightRenderer Volumetric;

        /// <summary>Find the objects (for the window; twice a second at most while the tab is shown).</summary>
        internal static void Inspect()
        {
            Camera cam = DistanceTweaks.GameCam;
            Ao = cam != null ? cam.GetComponent<AmplifyOcclusionEffect>() : null;
            Contact = cam != null ? cam.GetComponent<NGSS_ContactShadows>() : null;
            Volumetric = cam != null ? cam.GetComponent<VolumetricLightRenderer>() : null;
            Ngss = MonoBehaviourInstance<NGSS_Directional>.Instance;
            Sun = Ngss != null ? Ngss.GetComponent<Light>() : null;
            Capture();
        }

        /// <summary>Remember the game's values of objects seen for the first time (before the mod changes them).</summary>
        private static void Capture()
        {
            if (Ao != null && Ao.GetInstanceID() != aoId)
            {
                aoId = Ao.GetInstanceID();
                GameAo = new AoValues
                {
                    Valid = true, Samples = Ao.SampleCount, Intensity = Ao.Intensity, Radius = Ao.Radius, Power = Ao.PowerExponent,
                    BlurPasses = Ao.BlurPasses, BlurRadius = Ao.BlurRadius, BlurSharpness = Ao.BlurSharpness, FadeStart = Ao.FadeStart,
                    FadeLength = Ao.FadeLength
                };
            }
            if (Contact != null && Contact.GetInstanceID() != contactId)
            {
                contactId = Contact.GetInstanceID();
                GameContact = new ContactValues
                {
                    Valid = true, Samples = Contact.m_raySamples, Length = Contact.m_shadowsDistance, Softness = Contact.m_shadowsSoftness,
                    Width = Contact.m_rayWidth
                };
            }
            if (Ngss != null && Ngss.GetInstanceID() != ngssId)
            {
                ngssId = Ngss.GetInstanceID();
                GameSun.Valid = true;
                GameSun.Filter = Ngss.NGSS_FILTER_SAMPLERS;
                GameSun.Blocker = Ngss.NGSS_TEST_SAMPLERS;
            }
            if (Sun != null && Sun.GetInstanceID() != lightId)
            {
                lightId = Sun.GetInstanceID();
                GameSun.MapSize = Sun.shadowCustomResolution;
            }
            if (!gameAnisoKnown)
            {
                gameAnisoKnown = true;
                gameAniso = QualitySettings.anisotropicFiltering;
            }
        }

        /// <summary>
        /// Called after GraphicsSettingsApplier.ApplyQualitySettings: the menu has just written the NGSS samples (shadow quality)
        /// and the anisotropic filtering, so those are the game's values now.
        /// </summary>
        internal static void OnGameQualityApplied()
        {
            NGSS_Directional ngss = MonoBehaviourInstance<NGSS_Directional>.Instance;
            if (ngss != null)
            {
                ngssId = ngss.GetInstanceID();
                GameSun.Valid = true;
                GameSun.Filter = ngss.NGSS_FILTER_SAMPLERS;
                GameSun.Blocker = ngss.NGSS_TEST_SAMPLERS;
            }
            gameAnisoKnown = true;
            gameAniso = QualitySettings.anisotropicFiltering;
            Apply(); // ours on top again
        }

        // ------------------------------------------------------------ applying

        /// <summary>Twice a second and after every change: the camera may be new (loading) and the menu may have rewritten values.</summary>
        internal static void Tick()
        {
            Apply();
        }

        internal static void Apply()
        {
            if (AoSampleCount == null)
            {
                return; // still binding
            }
            DialogLighting.Apply();
            SkinAo.Apply();
            bool active = Active;
            if (!active && !touched)
            {
                RefreshVolumetricPatch();
                return;
            }
            touched = active;
            Inspect();
            ApplyAo();
            ApplyContact();
            ApplySun();
            ApplyAniso();
            RefreshVolumetricPatch();
        }

        private static void ApplyAo()
        {
            if (Ao == null || !GameAo.Valid)
            {
                return;
            }
            AmplifyOcclusionBase.SampleCountLevel samples = !CompareWithGame && AoSampleCount.Value != AoSamples.Game
                ? (AmplifyOcclusionBase.SampleCountLevel)(AoSampleCount.Value - 1)
                : GameAo.Samples;
            if (Ao.SampleCount != samples) Ao.SampleCount = samples;
            Ao.Intensity = Pick(AoIntensity, GameAo.Intensity);
            Ao.Radius = Pick(AoRadius, GameAo.Radius);
            Ao.PowerExponent = Pick(AoPower, GameAo.Power);
            Ao.BlurPasses = PickInt(AoBlurPasses, GameAo.BlurPasses);
            Ao.BlurRadius = PickInt(AoBlurRadius, GameAo.BlurRadius);
            Ao.BlurSharpness = Pick(AoBlurSharpness, GameAo.BlurSharpness);
            Ao.FadeStart = Pick(AoFadeStart, GameAo.FadeStart);
            Ao.FadeLength = Pick(AoFadeLength, GameAo.FadeLength);
        }

        private static void ApplyContact()
        {
            if (Contact == null || !GameContact.Valid)
            {
                return;
            }
            Contact.m_raySamples = PickInt(ContactSamples, GameContact.Samples);
            Contact.m_shadowsDistance = Pick(ContactLength, GameContact.Length);
            Contact.m_shadowsSoftness = Pick(ContactSoftness, GameContact.Softness);
            Contact.m_rayWidth = Pick(ContactWidth, GameContact.Width);
        }

        private static void ApplySun()
        {
            if (Ngss != null && GameSun.Valid)
            {
                Ngss.NGSS_FILTER_SAMPLERS = PickInt(SunFilterSamples, GameSun.Filter);
                Ngss.NGSS_TEST_SAMPLERS = PickInt(SunBlockerSamples, GameSun.Blocker);
            }
            if (Sun != null)
            {
                int size = CompareWithGame ? GameSun.MapSize : MapSize(SunShadowMap.Value);
                if (Sun.shadowCustomResolution != size)
                {
                    Sun.shadowCustomResolution = size;
                }
            }
        }

        internal static int MapSize(ShadowMapSize s)
        {
            switch (s)
            {
                case ShadowMapSize.Size2048: return 2048;
                case ShadowMapSize.Size4096: return 4096;
                case ShadowMapSize.Size8192: return Mathf.Min(8192, SystemInfo.maxTextureSize);
                default: return GameSun.MapSize;
            }
        }

        private static void ApplyAniso()
        {
            bool on = !CompareWithGame && Anisotropic.Value == AnisoMode.Forced16x;
            if (on)
            {
                // Unity's ForceEnable raises every texture to forcedMin (by default 9); 16 is the most GPUs offer.
                Texture.SetGlobalAnisotropicFilteringLimits(16, 16);
                if (QualitySettings.anisotropicFiltering != AnisotropicFiltering.ForceEnable)
                {
                    QualitySettings.anisotropicFiltering = AnisotropicFiltering.ForceEnable;
                }
                anisoTouched = true;
            }
            else if (anisoTouched)
            {
                anisoTouched = false;
                Texture.SetGlobalAnisotropicFilteringLimits(-1, -1); // Unity's defaults
                QualitySettings.anisotropicFiltering = gameAniso;
            }
        }

        // ------------------------------------------------------------ volumetric light: a postfix only while it is changed

        private static Harmony harmony;
        private static bool volumetricPatched;
        internal static int VolumetricSampleCount = 3;

        private static void RefreshVolumetricPatch()
        {
            bool need = Set(VolumetricSamples) && !CompareWithGame;
            VolumetricSampleCount = Mathf.Clamp(Mathf.RoundToInt(VolumetricSamples.Value), 1, 64);
            if (need == volumetricPatched)
            {
                return;
            }
            try
            {
                harmony = harmony ?? new Harmony(Plugin.Guid + ".quality");
                if (need)
                {
                    harmony.PatchAll(typeof(VolumetricSamplePatch));
                }
                else
                {
                    harmony.UnpatchSelf(); // VolumetricLight sets 3 again in the next frame
                }
                volumetricPatched = need;
            }
            catch (Exception e)
            {
                Plugin.LogOnce("volumetricpatch", "Render quality: volumetric light patch failed: " + e);
            }
        }
    }

    /// <summary>VolumetricLight writes _SampleCount = 3 into its material before every frame; this writes the chosen count after it.</summary>
    [HarmonyPatch]
    internal static class VolumetricSamplePatch
    {
        [HarmonyPatch(typeof(VolumetricLight), "VolumetricLightRenderer_PreRenderEvent")]
        [HarmonyPostfix]
        private static void Postfix(Material ____material)
        {
            if (____material != null)
            {
                ____material.SetInt(SampleCountId, QualityTweaks.VolumetricSampleCount);
            }
        }

        private static readonly int SampleCountId = Shader.PropertyToID("_SampleCount");
    }
}
