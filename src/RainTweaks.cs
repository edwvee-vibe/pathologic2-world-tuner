using System;
using System.Collections.Generic;
using BepInEx.Configuration;
using HarmonyLib;
using UnityEngine;

namespace Pathologic2WorldTuner
{
    /// <summary>
    /// The look of the rain, not its amount (that is Sky.Elements.Rain). The game draws rain in two parts [code + shaders]:
    /// - Rain.Wall, the "curtain": a cylinder of 25 m radius that follows the camera, with a scrolling streak texture
    ///   (shader Rain/Wall, alpha blended, coloured by the ambient cubemap). Per pixel it compares the scene depth with its own:
    ///   the first layer fades in from 1x to 2x its distance (25-50 m), a second layer at half the size from 2x to 4x (50-100 m).
    ///   So only what is farther than 25 m gets the streaks, which is where the fog is; with a lighter fog the start of the
    ///   curtain shows as a band. Opacity = texture alpha (~0.7) x _Color.a x _Params.z, and Wall.LateUpdate writes
    ///   _Params.z = rain intensity every frame.
    /// - Rain.Drops: 64 meshes of falling streaks and splashes within 10-25 m (shader Rain/Drops), drops = intensity x
    ///   maxParticles (8096). Alpha = texture alpha x _StreakTint.a (streaks, texture alpha up to 0.17) or _SplashTint.a
    ///   (splashes, texture alpha up to 1). Each drop is placed by a ray (DropsMesh: raycastLength 175 in the asset, starting
    ///   87.5 m above the camera) down to the first collider in RainManager.rainColliders, which is only layer 0 Default in the
    ///   game's asset; the drop falls from 50 m above the hit down to it (_Streak.z). The city ground (TerrainCollider) is on
    ///   layer 23 Terrain and landmarks on 20 Key Building, so over bare ground the ray misses and the game puts the drop's end
    ///   87.5 m below the camera: its whole fall is 37.5-87.5 m underground, so neither the streak nor the splash is ever seen.
    ///   Near rain shows only where a Default collider happens to be (paving, porches, roofs), in patches.
    /// Options: curtain opacity (a LateUpdate postfix, installed only while not x1, rewrites _Params.z, capped at 1 so the
    /// blend never gets alpha above 1), curtain lightness (_Color.rgb), curtain distance (the cylinder's scale), drops opacity
    /// (tint alphas; the splashes capped at x1), drops density (maxParticles) and FixPatchyDrops (on by default; adds Terrain and Key Building
    /// to rainColliders).
    /// </summary>
    internal static class RainTweaks
    {
        internal static ConfigEntry<float> CurtainOpacity, CurtainLightness, CurtainDistance, DropsOpacity, DropsDensity;
        internal static ConfigEntry<bool> FixPatchyDrops;

        private const int TerrainLayer = 23, KeyBuildingLayer = 20;
        private static Rain.RainManager manager;
        private static int managerMask;

        private static Harmony harmony;
        private static bool lateUpdatePatched;
        private static bool dirty = true;

        private static Rain.Wall wall;
        private static Vector3 wallScale;
        private static Color wallColor;
        internal static float GameCurtainDistance = 25f;
        internal const float MinCurtainDistance = 0.5f;

        private static readonly AccessTools.FieldRef<Rain.Wall, MeshRenderer> wallRenderer = AccessTools.FieldRefAccess<Rain.Wall, MeshRenderer>("_renderer");
        private static readonly AccessTools.FieldRef<Rain.Wall, Material> wallMaterial = AccessTools.FieldRefAccess<Rain.Wall, Material>("_material");
        private static readonly AccessTools.FieldRef<Rain.Drops, Material> dropsMaterial = AccessTools.FieldRefAccess<Rain.Drops, Material>("_material");

        private sealed class DropsOriginal
        {
            public Rain.Drops Drops;
            public int MaxParticles;
            public Color StreakTint, SplashTint;
            public bool HasTints;
        }

        private static readonly List<DropsOriginal> drops = new List<DropsOriginal>();
        private static readonly int ParamsId = Shader.PropertyToID("_Params");
        private static readonly int ColorId = Shader.PropertyToID("_Color");
        private static readonly int StreakTintId = Shader.PropertyToID("_StreakTint");
        private static readonly int SplashTintId = Shader.PropertyToID("_SplashTint");

        internal static void BindConfig(ConfigFile cfg)
        {
            CurtainOpacity = cfg.Bind("Rain", "CurtainOpacity", 1f, new ConfigDescription(
                "Opacity of the distant rain curtain (the streaks drawn over everything farther than CurtainDistance; seen mostly " +
                "against fog). 1 = as in the game, 0 = hidden. Capped so the curtain is never more opaque than in the heaviest rain.",
                new AcceptableValueRange<float>(0f, 3f)));
            CurtainLightness = cfg.Bind("Rain", "CurtainLightness", 1f, new ConfigDescription(
                "Multiplier of the colour of the distant rain curtain (it is tinted by the sky's ambient light). Lower = darker streaks, " +
                "higher = lighter. Against a dark background this works almost like opacity; against bright fog it makes the streaks " +
                "darker or lighter than the fog. 1 = as in the game.", new AcceptableValueRange<float>(0f, 3f)));
            CurtainDistance = cfg.Bind("Rain", "CurtainDistance", -1f, new ConfigDescription(
                "Where the distant rain curtain starts, metres (it fades in up to twice that distance; a finer layer from 2x to 4x). " +
                "0.5 at least (nearer, the curtain disappears). -1 = as in the game (25 m).",
                new AcceptableValueRange<float>(-1f, 200f)));
            DropsOpacity = cfg.Bind("Rain", "DropsOpacity", 1f, new ConfigDescription(
                "Opacity of the near rain (falling streaks and splashes within ~25 m). 1 = as in the game, 0 = hidden. " +
                "Splashes are not made more opaque than in the game.", new AcceptableValueRange<float>(0f, 5f)));
            DropsDensity = cfg.Bind("Rain", "DropsDensity", 1f, new ConfigDescription(
                "Number of near rain drops. 1 = as in the game (8096 in the heaviest rain). Costs frame rate: every drop is a ray cast " +
                "when its mesh is rebuilt (one of 64 meshes each frame) and is drawn as 9 vertices. Applies over about a second.",
                new AcceptableValueRange<float>(0f, 4f)));
            FixPatchyDrops = cfg.Bind("Rain", "FixPatchyDrops", true,
                "Fix for patchy near rain: the drops land on the ground and on landmarks too, with splashes everywhere. In the game " +
                "they hit only colliders of the Default layer (paving, porches, roofs), so over bare ground they fall through without " +
                "a splash and the rain looks patchy. false = as in the game.");
            FixPatchyDrops.SettingChanged += (s, e) => ApplyMask();
            CurtainOpacity.SettingChanged += (s, e) => dirty = true;
            CurtainLightness.SettingChanged += (s, e) => dirty = true;
            CurtainDistance.SettingChanged += (s, e) => dirty = true;
            DropsOpacity.SettingChanged += (s, e) => dirty = true;
            DropsDensity.SettingChanged += (s, e) => dirty = true;
        }

        private static bool IsOne(float v) => Math.Abs(v - 1f) < 0.0001f;

        internal static bool AnyChanged => FixPatchyDrops.Value || !IsOne(CurtainOpacity.Value) || !IsOne(CurtainLightness.Value) || CurtainDistance.Value >= 0f ||
                                           !IsOne(DropsOpacity.Value) || !IsOne(DropsDensity.Value);

        /// <summary>Twice a second: applies changed settings; finds the rain objects if their Start was missed.</summary>
        internal static void Tick()
        {
            if (Rain.RainManager.Instance != manager)
            {
                ApplyMask();
            }
            if (!dirty)
            {
                return;
            }
            if (wall == null && drops.Count == 0 && !AnyChanged)
            {
                return; // nothing to apply and nothing to put back; dirty stays for when the rain appears
            }
            dirty = false;
            if (wall == null)
            {
                Rain.Wall w = UnityEngine.Object.FindObjectOfType<Rain.Wall>();
                if (w != null && wallMaterial(w) != null)
                {
                    Register(w);
                }
            }
            if (drops.Count == 0)
            {
                foreach (Rain.Drops d in UnityEngine.Object.FindObjectsOfType<Rain.Drops>())
                {
                    if (dropsMaterial(d) != null)
                    {
                        Register(d);
                    }
                }
            }
            ApplyWall();
            ApplyDrops();
        }

        // ------------------------------------------------------------ curtain

        internal static void Register(Rain.Wall w)
        {
            wall = w;
            wallScale = w.transform.localScale;
            Material m = wallMaterial(w);
            wallColor = m != null && m.HasProperty(ColorId) ? m.GetColor(ColorId) : Color.white;
            MeshFilter mf = w.GetComponent<MeshFilter>();
            if (mf != null && mf.sharedMesh != null)
            {
                GameCurtainDistance = mf.sharedMesh.bounds.extents.x * wallScale.x;
            }
            Plugin.Log.LogInfo($"Rain: curtain found (radius {GameCurtainDistance:0.#} m, colour {wallColor})");
            ApplyWall();
        }

        private static void ApplyWall()
        {
            SetHook(!IsOne(CurtainOpacity.Value));
            if (wall == null)
            {
                return;
            }
            Material m = wallMaterial(wall);
            if (m != null)
            {
                float b = CurtainLightness.Value;
                m.SetColor(ColorId, new Color(wallColor.r * b, wallColor.g * b, wallColor.b * b, wallColor.a));
            }
            wall.transform.localScale = wallScale * (CurtainRadius() / Mathf.Max(0.01f, GameCurtainDistance));
        }

        /// <summary>
        /// The curtain's radius: the set one or the game's, at least MinCurtainDistance (at 0 the curtain disappeared in the game;
        /// 0.5 m works) and twice the camera's near clip plane. The cylinder is scaled as a whole: same look, only where it starts.
        /// </summary>
        private static float CurtainRadius()
        {
            float r = CurtainDistance.Value >= 0f ? CurtainDistance.Value : GameCurtainDistance;
            float near = 0.3f;
            GameCamera gc = GameCamera.Instance;
            if (gc != null && gc.Camera != null)
            {
                near = gc.Camera.nearClipPlane;
            }
            return Mathf.Max(r, MinCurtainDistance, 2f * near);
        }

        /// <summary>Postfix of Rain.Wall.LateUpdate: the game has written _Params = (wind x, wind z, intensity, 0).</summary>
        internal static void AfterWallUpdate(Rain.Wall w)
        {
            MeshRenderer r = wallRenderer(w);
            if (r == null || !r.enabled)
            {
                return;
            }
            float k = CurtainOpacity.Value;
            if (k <= 0f)
            {
                r.enabled = false;
                return;
            }
            Rain.RainManager rm = Rain.RainManager.Instance;
            Material m = wallMaterial(w);
            if (rm == null || m == null)
            {
                return;
            }
            Vector2 wind = rm.actualWindVector;
            m.SetVector(ParamsId, new Vector4(wind.x, wind.y, Mathf.Min(1f, rm.actualRainIntensity * k), 0f));
        }

        private static void SetHook(bool need)
        {
            try
            {
                harmony = harmony ?? new Harmony(Plugin.Guid + ".rain");
                if (need && !lateUpdatePatched)
                {
                    harmony.PatchAll(typeof(RainWallPatches));
                    lateUpdatePatched = true;
                }
                else if (!need && lateUpdatePatched)
                {
                    harmony.Unpatch(AccessTools.Method(typeof(Rain.Wall), "LateUpdate"), HarmonyPatchType.All, harmony.Id);
                    lateUpdatePatched = false;
                }
            }
            catch (Exception e)
            {
                Plugin.LogOnce("rainhook", "Rain curtain hook: " + e);
            }
        }

        // ------------------------------------------------------------ drops

        /// <summary>The layers the drops' rays hit: the game's (Default) or with the ground and landmarks added.</summary>
        private static void ApplyMask()
        {
            Rain.RainManager rm = Rain.RainManager.Instance;
            if (rm != manager)
            {
                manager = rm;
                if (rm == null)
                {
                    return;
                }
                managerMask = rm.rainColliders.value;
                Plugin.Log.LogInfo($"Rain: drops hit layer mask 0x{managerMask:X}");
            }
            if (rm == null)
            {
                return;
            }
            int mask = FixPatchyDrops.Value ? managerMask | (1 << TerrainLayer) | (1 << KeyBuildingLayer) : managerMask;
            if (rm.rainColliders.value != mask)
            {
                rm.rainColliders = mask;
                Plugin.Log.LogInfo($"Rain: drops now hit layer mask 0x{mask:X}");
            }
        }

        internal static void Register(Rain.Drops d)
        {
            foreach (DropsOriginal o in drops)
            {
                if (o.Drops == d)
                {
                    return;
                }
            }
            drops.RemoveAll(o => o.Drops == null);
            var orig = new DropsOriginal { Drops = d, MaxParticles = d.maxParticles };
            Material m = dropsMaterial(d);
            if (m != null && m.HasProperty(StreakTintId) && m.HasProperty(SplashTintId))
            {
                orig.StreakTint = m.GetColor(StreakTintId);
                orig.SplashTint = m.GetColor(SplashTintId);
                orig.HasTints = true;
            }
            drops.Add(orig);
            Plugin.Log.LogInfo($"Rain: drops found ({orig.MaxParticles} at most, streak tint {orig.StreakTint}, splash tint {orig.SplashTint})");
            Apply(orig);
        }

        private static void ApplyDrops()
        {
            drops.RemoveAll(o => o.Drops == null);
            foreach (DropsOriginal o in drops)
            {
                Apply(o);
            }
        }

        private static void Apply(DropsOriginal o)
        {
            o.Drops.maxParticles = Mathf.RoundToInt(o.MaxParticles * DropsDensity.Value);
            Material m = dropsMaterial(o.Drops);
            if (m == null || !o.HasTints)
            {
                return;
            }
            float k = DropsOpacity.Value;
            Color streak = o.StreakTint, splash = o.SplashTint;
            streak.a *= k;
            splash.a *= Mathf.Min(k, 1f); // the splash texture is already fully opaque in places
            m.SetColor(StreakTintId, streak);
            m.SetColor(SplashTintId, splash);
        }

        /// <summary>For the window.</summary>
        internal static string Status()
        {
            Rain.RainManager rm = Rain.RainManager.Instance;
            if (rm == null)
            {
                return "Rain is not available yet.";
            }
            string s = $"Rain now: {rm.actualRainIntensity * 100f:0}%";
            if (wall != null)
            {
                float r = GameCurtainDistance * wall.transform.localScale.x / Mathf.Max(0.0001f, wallScale.x);
                s += r < 10f ? $", curtain from {r:0.0} m" : $", curtain from {r:0} m";
            }
            if (drops.Count > 0 && drops[0].Drops != null)
            {
                s += $", drops {Mathf.RoundToInt(rm.actualRainIntensity * drops[0].Drops.maxParticles)}";
            }
            return s + ".";
        }
    }

    [HarmonyPatch]
    internal static class RainStartPatches
    {
        [HarmonyPatch(typeof(Rain.Wall), "Start")]
        [HarmonyPostfix]
        private static void WallStart(Rain.Wall __instance)
        {
            try
            {
                RainTweaks.Register(__instance);
            }
            catch (Exception e)
            {
                Plugin.LogOnce("rainwallstart", "Rain curtain: " + e);
            }
        }

        [HarmonyPatch(typeof(Rain.Drops), "Start")]
        [HarmonyPostfix]
        private static void DropsStart(Rain.Drops __instance)
        {
            try
            {
                RainTweaks.Register(__instance);
            }
            catch (Exception e)
            {
                Plugin.LogOnce("raindropsstart", "Rain drops: " + e);
            }
        }
    }

    /// <summary>Installed while the curtain opacity is not x1.</summary>
    [HarmonyPatch]
    internal static class RainWallPatches
    {
        [HarmonyPatch(typeof(Rain.Wall), "LateUpdate")]
        [HarmonyPostfix]
        private static void LateUpdatePostfix(Rain.Wall __instance)
        {
            try
            {
                RainTweaks.AfterWallUpdate(__instance);
            }
            catch (Exception e)
            {
                Plugin.LogOnce("rainwall", "Rain curtain: " + e);
            }
        }
    }
}
