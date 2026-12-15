#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityMCP.Missions;
using Map = System.Collections.Generic.Dictionary<string, object>;

namespace UnityMCP
{
    // Public entry point for project build scripts. Identical to the registered tool:
    // generation requires a preview, runs only in stable Edit mode, and never overwrites.
    public static class MissionTools
    {
        [MCPTool("mission_authoring", Tags = new[] { "authoring", "gameplay" }, StrictParameters = true,
            Description = "Check mission rules and generate a playable, editable definition and runner prefab.",
            Details = "inspect accepts a JSON source or existing definition. preview and generate accept an Assets JSON source and an output path for the .asset and sibling .prefab. No overwrites. Generate requires the returned planHash as expectedPlanHash.")]
        [MCPParam("action", Required = true, EnumValues = new[] { "inspect", "preview", "generate" })]
        [MCPParam("source", Required = true, Description = "Assets path to a .json rules file or, for inspect, a MissionDefinition .asset.")]
        [MCPParam("output", Description = "New MissionDefinition path under the authoring root.")]
        [MCPParam("expectedPlanHash", Description = "Hash from preview.")]
        [MCPParam("dryRun", Type = "boolean", Description = "Force a preview for generate.")]
        public static object Run(Map args)
        {
            try
            {
                string action = ToolRegistry.GetString(args, "action");
                if (action != "inspect" && action != "preview" && action != "generate")
                    return ToolError.InvalidArgs("Use inspect, preview or generate.");
                if (action != "inspect" && !SceneAuthoringPlan.Stable)
                    return ToolError.NotSupported("Generation requires stable Edit mode.");
                string source = ToolRegistry.GetString(args, "source");
                if (!source.StartsWith("Assets/", StringComparison.Ordinal))
                    return ToolError.InvalidArgs("source must be an Assets path.");
                if (!ProjectPathResolver.TryResolveAssetsPath(source.Substring(7), false, out var full, out string why))
                    return ToolError.InvalidArgs(why);
                if (ProjectPathResolver.ToAssetPath(full) != source || !File.Exists(full))
                    return ToolError.InvalidArgs("Use an existing, canonical Assets path.");
                MissionRules rules;
                if (action == "inspect" && source.EndsWith(".asset", StringComparison.OrdinalIgnoreCase))
                {
                    var existing = AssetDatabase.LoadAssetAtPath<MissionDefinition>(source);
                    if (!existing) return ToolError.InvalidArgs("source must be a MissionDefinition.");
                    rules = existing.rules;
                }
                else
                {
                    if (!source.EndsWith(".json", StringComparison.OrdinalIgnoreCase) || new FileInfo(full).Length > 131072)
                        return ToolError.InvalidArgs("Use a JSON rules file of at most 128 KiB.");
                    var json = File.ReadAllText(full);
                    Shape(json);
                    rules = JsonUtility.FromJson<MissionRules>(json);
                }
                var game = new MissionSession(rules);
                var route = game.FindRoute();
                var result = new Map {
                    ["mission"] = game.Id, ["revision"] = rules.revision, ["fingerprint"] = game.Fingerprint,
                    ["initial"] = MiniJSON.Deserialize(game.Save()), ["route"] = MiniJSON.Deserialize(JsonUtility.ToJson(route)),
                    ["actionCount"] = rules.actions.Length
                };
                if (action == "inspect") return result;
                if (!AuthoringAssets.TryResolveNewAssetPath(ToolRegistry.GetString(args, "output"), ".asset",
                    "output", out string path, out var error)) return error;
                string prefabPath = Path.ChangeExtension(path, ".prefab").Replace('\\', '/');
                if (!AuthoringAssets.TryResolveNewAssetPath(prefabPath, ".prefab", "output", out var checkedPath, out error)) return error;
                if (checkedPath != prefabPath) return ToolError.InvalidArgs("Unexpected prefab path.");
                var asset = AssetDatabase.LoadAssetAtPath<MissionDefinition>(path);
                var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(prefabPath);
                bool same = asset && prefab && prefab.TryGetComponent<MissionRunner>(out var runner) &&
                    runner.definition == asset && asset.Open().Fingerprint == game.Fingerprint;
                if (!same && (Occupied(path) || Occupied(prefabPath)))
                    return ToolError.InvalidArgs("Output already occupied or edited. Choose a new path. No asset was overwritten.");
                string status = same ? "unchanged" : "create";
                string hash = MissionSession.Digest(string.Join("\n", new[] { source, game.Fingerprint, path, prefabPath, status }));
                result["asset"] = path;
                result["prefab"] = prefabPath;
                result["status"] = status;
                result["planHash"] = hash;
                if (action == "preview" || ToolRegistry.GetBool(args, "dryRun"))
                {
                    result["dryRun"] = true;
                    return result;
                }
                if (ToolRegistry.GetString(args, "expectedPlanHash") != hash)
                    return ToolError.Make("STALE_PLAN", "Preview this exact source and destination first.");
                if (same) return result;
                if (route.outcome != "found")
                    return ToolError.InvalidArgs("No proven route. Inspect the search outcome before generating.");
                if (!AuthoringAssets.EnsureParentFolders(path, out why)) return ToolError.InvalidArgs(why);
                if (Occupied(path) || Occupied(prefabPath)) return ToolError.InvalidArgs("Destination changed during preview.");
                Create(path, prefabPath, rules, game.Fingerprint);
                result["status"] = "created";
                return result;
            }
            catch (Exception ex) when (ex is IOException || ex is ArgumentException || ex is UnauthorizedAccessException ||
                ex is FormatException || ex is InvalidOperationException || ex is OverflowException)
            {
                return ToolError.InvalidArgs(ex.Message);
            }
        }

        static bool Occupied(string path) => AuthoringAssets.Exists(path) || Directory.Exists(path) || File.Exists(path + ".meta");

        static void Create(string path, string prefabPath, MissionRules rules, string fingerprint)
        {
            var preview = EditorSceneManager.NewPreviewScene();
            var definition = ScriptableObject.CreateInstance<MissionDefinition>();
            GameObject root = null;
            GameObject saved = null;
            try
            {
                definition.rules = rules;
                AssetDatabase.CreateAsset(definition, path);
                if (AssetDatabase.GetAssetPath(definition) != path || definition.Open().Fingerprint != fingerprint)
                    throw new InvalidOperationException("Could not verify the mission definition.");
                if (Occupied(prefabPath)) throw new InvalidOperationException("Prefab path became occupied.");
                root = EditorUtility.CreateGameObjectWithHideFlags(Path.GetFileNameWithoutExtension(prefabPath), HideFlags.HideAndDontSave);
                SceneManager.MoveGameObjectToScene(root, preview);
                root.hideFlags = HideFlags.None;
                root.AddComponent<MissionRunner>().definition = definition;
                saved = PrefabUtility.SaveAsPrefabAsset(root, prefabPath, out bool ok);
                if (!ok || !saved || !saved.TryGetComponent<MissionRunner>(out var runner) || runner.definition != definition)
                    throw new InvalidOperationException("Could not verify the generated prefab.");
            }
            catch
            {
                if (saved && AssetDatabase.GetAssetPath(saved) == prefabPath) AssetDatabase.DeleteAsset(prefabPath);
                if (definition && AssetDatabase.GetAssetPath(definition) == path) AssetDatabase.DeleteAsset(path);
                throw;
            }
            finally
            {
                if (root) UnityEngine.Object.DestroyImmediate(root);
                EditorSceneManager.ClosePreviewScene(preview);
                if (definition && !EditorUtility.IsPersistent(definition)) UnityEngine.Object.DestroyImmediate(definition);
            }
        }

        // JsonUtility silently discards unknown fields. In particular a misspelled
        // prerequisite must never turn a guarded action into an unconditional one.
        static void Shape(string json)
        {
            void Check(object value, Type type, string field)
            {
                if (type.IsArray && value is List<object> array)
                {
                    foreach (var item in array) Check(item, type.GetElementType(), field + "[]");
                    return;
                }
                if (type == typeof(string) && value is string) return;
                if (type == typeof(int) && (value is int || value is long n && n >= int.MinValue && n <= int.MaxValue)) return;
                if (value is Map map && type.Namespace == typeof(MissionRules).Namespace && !type.IsArray)
                {
                    foreach (var pair in map)
                    {
                        var member = type.GetField(pair.Key);
                        if (member == null) throw new ArgumentException("Unknown property " + field + "." + pair.Key + ".");
                        Check(pair.Value, member.FieldType, field + "." + pair.Key);
                    }
                    return;
                }
                throw new ArgumentException("Invalid value at " + field + ".");
            }
            Check(MiniJSON.Deserialize(json), typeof(MissionRules), "rules");
        }
    }
}
#endif
