using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;

public static class Build
{
    // Batch entry point: every shader under Assets goes into one D3D11 bundle.
    public static void Bundle()
    {
        PlayerSettings.SetUseDefaultGraphicsAPIs(BuildTarget.StandaloneWindows64, false);
        PlayerSettings.SetGraphicsAPIs(BuildTarget.StandaloneWindows64, new[] { GraphicsDeviceType.Direct3D11 });
        var guids = AssetDatabase.FindAssets("t:Shader t:ComputeShader", new[] { "Assets" });
        var build = new AssetBundleBuild
        {
            assetBundleName = "regraphiced",
            assetNames = System.Array.ConvertAll(guids, AssetDatabase.GUIDToAssetPath)
        };
        System.IO.Directory.CreateDirectory("bin");
        var m = BuildPipeline.BuildAssetBundles("bin", new[] { build },
            BuildAssetBundleOptions.ForceRebuildAssetBundle | BuildAssetBundleOptions.StrictMode,
            BuildTarget.StandaloneWindows64);
        if (m == null) throw new System.Exception("bundle build failed");
    }
}
