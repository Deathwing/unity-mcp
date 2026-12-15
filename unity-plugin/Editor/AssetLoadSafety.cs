// AssetLoadSafety — enumerate the objects of an asset file without
// deserializing a scene. AssetDatabase.LoadAllAssetsAtPath on a .unity file
// reads the scene file through ReadObjectThreaded and logs "Do not use
// ReadObjectThreaded on scene objects!" for its objects, which pollutes the
// console of whatever else is running (a test run, a playtest). Scene content
// is not an asset anyway, so a scene file yields only its SceneAsset.

#if UNITY_EDITOR

using System;

using UnityEditor;

namespace UnityMCP
{
    internal static class AssetLoadSafety
    {
        /// <summary>True for a scene file (.unity, or whatever the AssetDatabase types as SceneAsset).</summary>
        public static bool IsScenePath(string path) =>
            !string.IsNullOrEmpty(path) &&
            (path.EndsWith(".unity", StringComparison.OrdinalIgnoreCase) || AssetDatabase.GetMainAssetTypeAtPath(path) == typeof(SceneAsset));

        /// <summary>LoadAllAssetsAtPath, except that a scene file yields only its main SceneAsset (or nothing).</summary>
        public static UnityEngine.Object[] LoadAllAssetsOrMain(string path)
        {
            if (string.IsNullOrEmpty(path)) return Array.Empty<UnityEngine.Object>();
            if (!IsScenePath(path)) return AssetDatabase.LoadAllAssetsAtPath(path);
            var main = AssetDatabase.LoadMainAssetAtPath(path);
            return main != null ? new[] { main } : Array.Empty<UnityEngine.Object>();
        }
    }
}

#endif
