#if UNITY_EDITOR && UNITY_MCP_HAS_UITK
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;
using UnityMCP.ScreenFlows;
using A = UnityMCP.GraphAuthoringApi;

namespace UnityMCP
{
    internal static class ScreenFlowTools
    {
        [MCPTool("screen_flow", Tags = new[] { "ui", "authoring" }, StrictParameters = true,
            Description = "Validate UI Toolkit screen navigation and generate an editable ScreenFlowDefinition asset. Preview before generation.",
            Details = "Use inspect or preview with layout:{start,pages:[{id,title,controls:[{id,label,to|command|binding}]}]}. Control order is keyboard/controller focus order. Preview and generate require output under the authoring root. Generate requires expectedPlanHash from preview. Existing assets with identical content are reused. Put ScreenFlowPresenter beside a configured UIDocument, assign the definition and bind its onCommand UnityEvent.")]
        [MCPParam("action", Required = true, EnumValues = new[] { "inspect", "preview", "generate" })]
        [MCPParam("layout", Type = "object", Required = true)]
        [MCPParam("output")]
        [MCPParam("expectedPlanHash")]
        [MCPParam("dryRun", Type = "boolean")]
        internal static object Run(Dictionary<string, object> args)
        {
            try
            {
                string action = A.Str(args, "action");
                A.Require(action == "inspect" || action == "preview" || action == "generate", "Unknown screen flow action.");
                A.Require(args.TryGetValue("layout", out var raw) && raw is Dictionary<string, object>, "Supply a screen layout object.");
                string json = MiniJSON.Serialize(raw);
                A.Require(json.Length <= 131072, "Layout exceeds 128 KiB of text.");
                var layout = JsonUtility.FromJson<FlowLayout>(json);
                var nav = new ScreenNavigator(layout);
                string normalized = JsonUtility.ToJson(layout);
                var result = new Dictionary<string, object> {
                    ["start"] = nav.Current.id, ["screens"] = layout.pages.Length,
                    ["focusOrder"] = layout.pages.ToDictionary(p => p.id, p => (object)p.controls.Where(c => string.IsNullOrEmpty(c.binding)).Select(c => c.id).ToArray())
                };
                if (action == "inspect") return result;
                if (!AuthoringAssets.TryResolveNewAssetPath(A.Str(args, "output"), ".asset", "output", out var path, out var error)) return error;
                var existing = AssetDatabase.LoadAssetAtPath<ScreenFlowDefinition>(path);
                bool same = existing && JsonUtility.ToJson(existing.layout) == normalized;
                A.Require(same || !Occupied(path), "Destination is occupied by a different asset.");
                string hash = A.Hash(path + "\n" + normalized + "\n" + same);
                result["asset"] = path;
                result["planHash"] = hash;
                result["status"] = same ? "unchanged" : "create";
                if (action == "preview" || ToolRegistry.GetBool(args, "dryRun"))
                {
                    result["dryRun"] = true;
                    return result;
                }
                A.Require(!EditorApplication.isPlayingOrWillChangePlaymode && !EditorApplication.isCompiling, "Generate in stable edit mode.");
                A.Require(A.Str(args, "expectedPlanHash") == hash, "Preview this exact layout and destination first.");
                if (same) return result;
                A.Require(AuthoringAssets.EnsureParentFolders(path, out var detail), detail);
                A.Require(!Occupied(path), "Destination changed since preview.");
                var asset = ScriptableObject.CreateInstance<ScreenFlowDefinition>();
                try
                {
                    asset.layout = layout;
                    AssetDatabase.CreateAsset(asset, path);
                    A.Require(AssetDatabase.LoadAssetAtPath<ScreenFlowDefinition>(path) == asset, "Could not verify the generated flow asset.");
                    result["status"] = "created";
                }
                finally
                {
                    if (asset && !EditorUtility.IsPersistent(asset)) UnityEngine.Object.DestroyImmediate(asset);
                }
                return result;
            }
            catch (Exception ex) { return ToolError.InvalidArgs("Screen flow: " + ex.Message); }
        }

        static bool Occupied(string path) => AuthoringAssets.Exists(path) || Directory.Exists(path) || File.Exists(path + ".meta");
    }
}
#endif
