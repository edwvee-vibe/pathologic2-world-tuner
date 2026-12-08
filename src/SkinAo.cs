using System;
using System.Collections.Generic;
using System.IO;
using BepInEx.Configuration;
using UnityEngine;
using UnityEngine.Rendering;

namespace Pathologic2WorldTuner
{
    /// <summary>
    /// Ambient occlusion on skin only. NPC skin (faces, hands, bare bodies) uses a forward-only shader (Skin/PreIntegratedSkinShaderV2.0_UnityStandard),
    /// drawn after the G-buffer where the game's SSAO (Amplify Occlusion, Deferred) puts its darkening, so skin gets none.
    /// A command buffer after the forward opaque objects of the game camera (and of the dialog camera):
    /// 1. draws the visible skin renderers again into a mask (smooth camera-space normal + eye depth; depth-tested against the
    ///    camera's depth, so skin hidden by hair, collars or walls is not in it);
    /// 2. computes occlusion for mask pixels from the depth texture plus the mask depth (so the nose and the hat brim count);
    /// 3. blurs it inside the mask and multiplies the image there, before fog and the image effects.
    /// The shader is built with the game's Unity version (unity\ folder, build-shaders.ps1) into an AssetBundle embedded in the DLL.
    /// </summary>
    internal static class SkinAo
    {
        internal static ConfigEntry<bool> Enabled;
        internal static ConfigEntry<float> Intensity, Radius, Samples, MaxDistance;
        internal static ConfigEntry<bool> ShowOcclusion, InDialogs;

        // Subtle on purpose: stronger occlusion reads as a darker skin tone, not as shade.
        private const float DefaultIntensity = 0.54f, DefaultRadius = 0.12f, DefaultMaxDistance = 50f;

        private const string SkinShaderPart = "PreIntegratedSkin";
        private const CameraEvent Event = CameraEvent.AfterForwardOpaque;
        private const int PassMask = 0, PassAo = 1, PassBlurH = 2, PassBlurV = 3, PassComposite = 4, PassDebug = 5;

        private static Material material;
        private static bool loadTried;
        internal static string LoadError;

        private struct SkinRenderer
        {
            public Renderer Renderer;
            public int[] Submeshes;
        }

        private static readonly List<SkinRenderer> skin = new List<SkinRenderer>();
        private static readonly Dictionary<int, bool> skinMaterial = new Dictionary<int, bool>();
        private static readonly List<int> submeshBuffer = new List<int>();
        private static float scanAt;
        internal static int Found, LastDrawn;
        internal static float ScanMs;

        private class CamState
        {
            public Camera Camera;
            public CommandBuffer Buffer;
            public bool AddedDepth;
        }

        private static readonly Dictionary<int, CamState> cams = new Dictionary<int, CamState>();
        private static readonly Dictionary<int, bool> camAccepted = new Dictionary<int, bool>();
        private static bool hooked;

        private static readonly int MaskId = Shader.PropertyToID("_SkinAO_Mask");
        private static readonly int AoA = Shader.PropertyToID("_SkinAO_A");
        private static readonly int AoB = Shader.PropertyToID("_SkinAO_B");
        private static readonly int WorldToCameraId = Shader.PropertyToID("_SkinAO_WorldToCamera");
        private static readonly int ProjId = Shader.PropertyToID("_SkinAO_Proj");
        private static readonly int ParamsId = Shader.PropertyToID("_SkinAO_Params");
        private static readonly int Params2Id = Shader.PropertyToID("_SkinAO_Params2");

        internal static void BindConfig(ConfigFile cfg)
        {
            const string s = "Quality.SkinAO";
            Enabled = cfg.Bind(s, "Enabled", false,
                "Ambient occlusion on NPC skin (faces, hands, bare bodies), which the game's SSAO does not reach. Only skin pixels change.");
            Intensity = cfg.Bind(s, "Intensity", DefaultIntensity, new ConfigDescription("Strength of the darkening (0 = none).", new AcceptableValueRange<float>(0f, 3f)));
            Radius = cfg.Bind(s, "Radius", DefaultRadius, new ConfigDescription("Radius of the occlusion in metres.", new AcceptableValueRange<float>(0.02f, 0.5f)));
            Samples = cfg.Bind(s, "Samples", 12f, new ConfigDescription("Samples per pixel (less noise, more cost).", new AcceptableValueRange<float>(4f, 32f)));
            MaxDistance = cfg.Bind(s, "MaxDistance", DefaultMaxDistance, new ConfigDescription("Skin farther than this (m) is skipped; the last 25% fade out.", new AcceptableValueRange<float>(5f, 150f)));
            InDialogs = cfg.Bind(s, "InDialogs", false,
                "Also in dialog close-ups (the speaker's own camera). Off: the close-ups stay as in the game.");
            ShowOcclusion = cfg.Bind(s, "ShowOcclusion", false, "Debug: paint the skin with its occlusion (white = none), to see the mask and the noise.");
        }

        internal static bool Active => Enabled.Value && !QualityTweaks.CompareWithGame && Intensity.Value > 0f;

        internal static void ResetAll()
        {
            Enabled.Value = false;
            Intensity.Value = DefaultIntensity;
            Radius.Value = DefaultRadius;
            Samples.Value = 12f;
            MaxDistance.Value = DefaultMaxDistance;
            ShowOcclusion.Value = false;
            InDialogs.Value = false;
        }

        /// <summary>From QualityTweaks.Apply (twice a second and after every change).</summary>
        internal static void Apply()
        {
            if (Enabled == null)
            {
                return;
            }
            bool on = Active && EnsureMaterial();
            if (on && !hooked)
            {
                Camera.onPreRender += OnPreRender;
                hooked = true;
            }
            else if (!on && hooked)
            {
                Camera.onPreRender -= OnPreRender;
                hooked = false;
                RemoveAll();
            }
        }

        // ------------------------------------------------------------ shader

        private static bool EnsureMaterial()
        {
            if (material != null)
            {
                return true;
            }
            if (loadTried)
            {
                return false;
            }
            loadTried = true;
            try
            {
                byte[] bytes;
                using (Stream s = typeof(SkinAo).Assembly.GetManifestResourceStream("worldtuner-shaders"))
                {
                    if (s == null)
                    {
                        throw new Exception("the shader bundle is not embedded in the DLL");
                    }
                    bytes = new byte[s.Length];
                    int read = 0;
                    while (read < bytes.Length)
                    {
                        int n = s.Read(bytes, read, bytes.Length - read);
                        if (n <= 0) break;
                        read += n;
                    }
                }
                AssetBundle bundle = AssetBundle.LoadFromMemory(bytes);
                if (bundle == null)
                {
                    throw new Exception("AssetBundle.LoadFromMemory returned null");
                }
                Shader shader = bundle.LoadAsset<Shader>("SkinAO");
                bundle.Unload(false); // the loaded shader stays
                if (shader == null)
                {
                    throw new Exception("no SkinAO shader in the bundle");
                }
                if (!shader.isSupported)
                {
                    throw new Exception("the shader is not supported on this GPU / graphics API (" + SystemInfo.graphicsDeviceType + ")");
                }
                shader.hideFlags = HideFlags.DontUnloadUnusedAsset;
                material = new Material(shader) { hideFlags = HideFlags.HideAndDontSave };
                LoadError = null;
                Plugin.Log.LogInfo("Skin AO: shader loaded (" + SystemInfo.graphicsDeviceType + ")");
                return true;
            }
            catch (Exception e)
            {
                LoadError = e.Message;
                Plugin.Log.LogWarning("Skin AO: " + e);
                return false;
            }
        }

        // ------------------------------------------------------------ skin renderers

        private static void Scan()
        {
            float t0 = Time.realtimeSinceStartup;
            skin.Clear();
            SkinnedMeshRenderer[] all = UnityEngine.Object.FindObjectsByType<SkinnedMeshRenderer>(FindObjectsSortMode.None);
            foreach (SkinnedMeshRenderer r in all)
            {
                Material[] mats = r.sharedMaterials;
                submeshBuffer.Clear();
                for (int i = 0; i < mats.Length; i++)
                {
                    if (IsSkin(mats[i]))
                    {
                        submeshBuffer.Add(i);
                    }
                }
                if (submeshBuffer.Count > 0)
                {
                    skin.Add(new SkinRenderer { Renderer = r, Submeshes = submeshBuffer.ToArray() });
                }
            }
            Found = skin.Count;
            ScanMs = (Time.realtimeSinceStartup - t0) * 1000f;
        }

        private static bool IsSkin(Material m)
        {
            if (m == null)
            {
                return false;
            }
            int id = m.GetInstanceID();
            if (!skinMaterial.TryGetValue(id, out bool yes))
            {
                yes = m.shader != null && m.shader.name.IndexOf(SkinShaderPart, StringComparison.Ordinal) >= 0;
                skinMaterial[id] = yes;
            }
            return yes;
        }

        // ------------------------------------------------------------ cameras

        private static bool Accept(Camera cam)
        {
            if (cam == DistanceTweaks.GameCam)
            {
                return true;
            }
            int id = cam.GetInstanceID();
            if (!camAccepted.TryGetValue(id, out bool yes))
            {
                yes = cam.name.IndexOf("Dialog", StringComparison.OrdinalIgnoreCase) >= 0;
                camAccepted[id] = yes;
            }
            return yes;
        }

        private static void OnPreRender(Camera cam)
        {
            try
            {
                if (material == null || !Accept(cam) || cam.actualRenderingPath != RenderingPath.DeferredShading)
                {
                    return;
                }
                if (cam != DistanceTweaks.GameCam && !InDialogs.Value)
                {
                    // Dialog camera while switched off for dialogs: empty its buffer, if it has one from before.
                    if (cams.TryGetValue(cam.GetInstanceID(), out CamState off))
                    {
                        off.Buffer.Clear();
                    }
                    return;
                }
                float now = Time.unscaledTime;
                if (now >= scanAt)
                {
                    scanAt = now + 1f;
                    Scan();
                }
                Build(cam, Get(cam));
            }
            catch (Exception e)
            {
                Plugin.LogOnce("skinao", "Skin AO: " + e);
            }
        }

        private static CamState Get(Camera cam)
        {
            int id = cam.GetInstanceID();
            if (!cams.TryGetValue(id, out CamState st) || st.Camera == null)
            {
                st = new CamState { Camera = cam, Buffer = new CommandBuffer { name = "World Tuner: skin AO" } };
                cam.AddCommandBuffer(Event, st.Buffer);
                if ((cam.depthTextureMode & DepthTextureMode.Depth) == 0)
                {
                    cam.depthTextureMode |= DepthTextureMode.Depth;
                    st.AddedDepth = true;
                }
                cams[id] = st;
            }
            return st;
        }

        private static void RemoveAll()
        {
            foreach (CamState st in cams.Values)
            {
                if (st.Camera != null)
                {
                    st.Camera.RemoveCommandBuffer(Event, st.Buffer);
                    if (st.AddedDepth)
                    {
                        st.Camera.depthTextureMode &= ~DepthTextureMode.Depth;
                    }
                }
                st.Buffer.Release();
            }
            cams.Clear();
            camAccepted.Clear();
        }

        private static void Build(Camera cam, CamState st)
        {
            CommandBuffer cb = st.Buffer;
            cb.Clear();
            Vector3 camPos = cam.transform.position;
            float maxDist = MaxDistance.Value;
            float maxDistSq = maxDist * maxDist;
            int mask = cam.cullingMask;
            int drawn = 0;
            foreach (SkinRenderer s in skin)
            {
                Renderer r = s.Renderer;
                if (r == null || !r.enabled || !r.isVisible || (mask & (1 << r.gameObject.layer)) == 0 ||
                    (r.bounds.center - camPos).sqrMagnitude > maxDistSq)
                {
                    continue;
                }
                if (drawn == 0)
                {
                    Begin(cam, cb);
                }
                foreach (int sub in s.Submeshes)
                {
                    cb.DrawRenderer(r, material, sub, PassMask);
                }
                drawn++;
            }
            if (cam == DistanceTweaks.GameCam || drawn > 0)
            {
                LastDrawn = drawn;
            }
            if (drawn == 0)
            {
                return; // empty buffer: nothing to do this frame
            }

            RenderTargetIdentifier target = BuiltinRenderTextureType.CameraTarget;
            cb.Blit(MaskId, AoA, material, PassAo);
            cb.Blit(AoA, AoB, material, PassBlurH);
            cb.Blit(AoB, AoA, material, PassBlurV);
            cb.Blit(AoA, target, material, ShowOcclusion.Value ? PassDebug : PassComposite);
            cb.SetRenderTarget(target); // colour and depth back for what the camera draws next
            cb.ReleaseTemporaryRT(AoA);
            cb.ReleaseTemporaryRT(AoB);
            cb.ReleaseTemporaryRT(MaskId);
        }

        private static void Begin(Camera cam, CommandBuffer cb)
        {
            RenderTextureFormat aoFormat = SystemInfo.SupportsRenderTextureFormat(RenderTextureFormat.R8)
                ? RenderTextureFormat.R8 : RenderTextureFormat.ARGB32;
            cb.GetTemporaryRT(MaskId, -1, -1, 0, FilterMode.Point, RenderTextureFormat.ARGBHalf, RenderTextureReadWrite.Linear);
            cb.GetTemporaryRT(AoA, -1, -1, 0, FilterMode.Point, aoFormat, RenderTextureReadWrite.Linear);
            cb.GetTemporaryRT(AoB, -1, -1, 0, FilterMode.Point, aoFormat, RenderTextureReadWrite.Linear);

            Transform t = cam.transform;
            Matrix4x4 worldToCamera = Matrix4x4.TRS(t.position, t.rotation, Vector3.one).inverse;
            Matrix4x4 p = cam.projectionMatrix;
            cb.SetGlobalMatrix(WorldToCameraId, worldToCamera);
            cb.SetGlobalVector(ProjId, new Vector4(p.m00, p.m11, -p.m02, -p.m12));
            float maxDist = MaxDistance.Value;
            cb.SetGlobalVector(ParamsId, new Vector4(Radius.Value, Mathf.Clamp(Mathf.Round(Samples.Value), 1f, 64f), maxDist, maxDist * 0.25f));
            cb.SetGlobalVector(Params2Id, new Vector4(Intensity.Value, 1f, 0f, 0f));

            // Colour into the mask, depth test against the camera's depth (which already holds the skin).
            cb.SetRenderTarget(MaskId, BuiltinRenderTextureType.CameraTarget);
            cb.ClearRenderTarget(false, true, Color.clear);
        }

        internal static string Describe()
        {
            if (LoadError != null)
            {
                return "Shader failed to load: " + LoadError;
            }
            if (!Enabled.Value)
            {
                return "Off.";
            }
            if (QualityTweaks.CompareWithGame)
            {
                return "Off while comparing with the game (A/B).";
            }
            return $"Skin renderers in the scenes: {Found} (scan {ScanMs:0.0} ms), drawn this frame: {LastDrawn}.";
        }
    }
}
