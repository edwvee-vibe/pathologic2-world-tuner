using System.IO;
using UnityEditor;
using UnityEngine;

/// <summary>
/// Builds the mod's shaders into one AssetBundle for Windows: ..\..\res\worldtuner-shaders (embedded into the plugin DLL).
/// Run: Unity.exe -batchmode -quit -projectPath unity -executeMethod BuildShaders.Build -logFile build-shaders.log
/// </summary>
public static class BuildShaders
{
    public static void Build()
    {
        string outDir = Path.GetFullPath(Path.Combine(Application.dataPath, "..", "..", "res"));
        Directory.CreateDirectory(outDir);
        // The game runs on Direct3D 11; Vulkan and D3D12 are included in case the game is started with -force-*.
        PlayerSettings.SetUseDefaultGraphicsAPIs(BuildTarget.StandaloneWindows64, false);
        PlayerSettings.SetGraphicsAPIs(BuildTarget.StandaloneWindows64, new[]
        {
            UnityEngine.Rendering.GraphicsDeviceType.Direct3D11,
            UnityEngine.Rendering.GraphicsDeviceType.Direct3D12,
            UnityEngine.Rendering.GraphicsDeviceType.Vulkan
        });
        var bundle = new AssetBundleBuild
        {
            assetBundleName = "worldtuner-shaders",
            assetNames = new[] { "Assets/WorldTuner/SkinAO.shader" }
        };
        AssetBundleManifest manifest = BuildPipeline.BuildAssetBundles(outDir, new[] { bundle },
            BuildAssetBundleOptions.ChunkBasedCompression | BuildAssetBundleOptions.StrictMode, BuildTarget.StandaloneWindows64);
        if (manifest == null)
        {
            throw new System.Exception("Bundle build failed");
        }
        Debug.Log("WorldTuner shaders built into " + outDir);
    }
}
