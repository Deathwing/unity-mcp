#if UNITY_EDITOR && UNITY_MCP_HAS_UGUI
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEngine;
using A = UnityMCP.GraphAuthoringApi;
using Plan = UnityMCP.SceneAuthoringPlan;
using Map = System.Collections.Generic.Dictionary<string, object>;

namespace UnityMCP
{
    internal static partial class DesignSyncTools
    {
        // A revision is immutable. It never contains a PSD, a caller-supplied path,
        // or a command to execute. The pixels and scene have separate approvals.
        const string RecipeFormat = "unity-mcp/psd-effects-v1";
        const int MaxRecipeFile = 96 * 1024;
        static readonly Encoding RecipeUtf8 = new UTF8Encoding(false, true);

        static string RecipeHash(byte[] bytes)
        {
            using (var sha = SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", "").ToLowerInvariant();
        }

        static string RecipeText(Map row, string key)
        {
            A.Require(row.TryGetValue(key, out var value) && value is string, "Expected string " + key + ".");
            return (string)value;
        }

        static string RecipeSha(Map row, string key)
        {
            var value = RecipeText(row, key);
            A.Require(Regex.IsMatch(value, @"\A[a-f0-9]{64}\z"), "Expected a lowercase SHA-256 for " + key + ".");
            return value;
        }

        // Match the server's v1 edit format. Validate on both write and reopen.
        static void ValidateStyle(object raw)
        {
            var e = A.Obj(raw);
            string type = RecipeText(e, "type"), mode = RecipeText(e, "mode");
            A.Require(e.TryGetValue("enabled", out var enabled) && enabled is bool &&
                (mode == "normal" || mode == "multiply" || mode == "screen"), "Invalid effect switch or blend mode.");
            double Number(Map m, string key, double lo, double hi)
            {
                A.Require(m.ContainsKey(key), "Missing " + key);
                return Plan.Number(m, key, 0, lo, hi);
            }
            int Integer(string key, int lo, int hi)
            {
                A.Require(e.ContainsKey(key), "Missing " + key);
                return Plan.Integer(e, key, 0, lo, hi);
            }
            List<object> Color(Map m, string key = "rgb")
            {
                var rgb = Plan.List(m, key, 3, 3);
                foreach (var channel in rgb)
                    A.Require(!(channel is string) && SerializedEdit.TryDouble(channel, out var v) && v >= 0 && v <= 255,
                        "Invalid RGB channel.");
                return rgb;
            }
            Number(e, "opacity", 0, 1);
            if (type == "bevel")
            {
                A.Require(e.Count == 13 && mode == "normal" && e.TryGetValue("down", out var down) && down is bool,
                    "Invalid bevel. Use normal mode and a boolean down flag.");
                Number(e, "angle", -360, 360);
                Number(e, "altitude", 0, 90);
                Number(e, "depth", 1, 1000);
                Integer("radius", 1, 32);
                Color(e, "highlight");
                Color(e, "shade");
                Number(e, "highlightOpacity", 0, 1);
                Number(e, "shadeOpacity", 0, 1);
                return;
            }
            // Every required field is checked, so an exact count also rejects unknown fields.
            if (type == "gradient")
            {
                Plan.Fields(e, "gradient", "type", "enabled", "mode", "opacity", "angle", "stops", "kind", "scale");
                if (e.ContainsKey("kind"))
                {
                    var kind = RecipeText(e, "kind");
                    A.Require(kind == "linear" || kind == "radial" || kind == "reflected" || kind == "diamond",
                        "Invalid gradient kind.");
                }
                if (e.ContainsKey("scale")) Number(e, "scale", 1, 1000);
                Number(e, "angle", -360, 360);
                var stops = Plan.List(e, "stops", 2, 8);
                double previous = -1;
                foreach (var item in stops)
                {
                    var stop = Plan.Fields(item, "stop", "at", "rgb");
                    double at = Number(stop, "at", 0, 1);
                    A.Require(previous < 0 ? at == 0 : at > previous, "Gradient stops must increase from zero.");
                    previous = at;
                    Color(stop);
                }
                A.Require(previous == 1, "The last stop must be at one.");
                return;
            }
            var paint = Color(e);
            switch (type)
            {
                case "overlay":
                    A.Require(e.Count == 5, "Invalid overlay.");
                    break;
                case "stroke":
                    int width = Integer("inside", 0, 16) + Integer("outside", 0, 16);
                    A.Require(mode == "normal" && e.Count == 7 && width >= 1 && width <= 16, "Invalid stroke.");
                    break;
                case "shadow": case "innerShadow": case "satin":
                    Integer("dx", -128, 128);
                    Integer("dy", -128, 128);
                    Integer("radius", 0, 32);
                    if (type == "satin")
                        A.Require(e.Count == 9 && e.TryGetValue("invert", out var invert) && invert is bool, "Invalid satin.");
                    else
                        A.Require(e.Count == 8 && (type == "innerShadow" || mode == "normal" ||
                            mode == "multiply" && paint.All(x => Convert.ToDouble(x) == 0)), "Invalid shadow.");
                    break;
                case "outerGlow": case "innerGlow":
                    Integer("radius", 0, 32);
                    A.Require(e.Count == 6 && (type == "innerGlow" || mode == "normal" ||
                        mode == "screen" && paint.All(x => Convert.ToDouble(x) == 255)), "Invalid glow.");
                    break;
                default: throw new ArgumentException("Unsupported Photoshop effect type.");
            }
        }

        static Map ValidateRecipe(Map design, Map sprites)
        {
            A.Require(design.ContainsKey("effectRecipe"), "Supply effectRecipe from unity_design_import.");
            var recipe = Plan.Fields(design["effectRecipe"], "effectRecipe", "version", "sourceSha256", "layers");
            A.Require(Plan.Integer(recipe, "version", 0, 1, 1) == 1 &&
                RecipeUtf8.GetByteCount(MiniJSON.Serialize(recipe)) <= 65536, "Use a version 1 recipe up to 64 KiB.");
            RecipeSha(recipe, "sourceSha256");
            var keys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in Plan.List(recipe, "layers", 1, 32))
            {
                var layer = Plan.Fields(item, "recipe layer", "key", "effects");
                string key = RecipeText(layer, "key");
                A.Require(key.Length > 0 && key.Length <= 96 && keys.Add(key), "Use distinct artwork keys.");
                foreach (var effect in Plan.List(layer, "effects", 0, 8)) ValidateStyle(effect);
            }
            foreach (var kv in sprites)
                A.Require(keys.Contains(kv.Key) && kv.Value is string s &&
                    Regex.IsMatch(s, @"\A[0-9a-f]{32}:-?[1-9][0-9]{0,18}\z") && long.TryParse(s.Substring(33), out _),
                    "Map only recipe layers to exact Sprite GUID:localFileId values.");
            return recipe;
        }

        static string RecipeDependency(string id)
        {
            string path = AssetDatabase.GetAssetPath(ResolveSprite(id));
            return AssetDatabase.GetAssetDependencyHash(path).ToString();
        }

        static string RecipeFile(string folder, string name, string revision) =>
            folder + "/PSD_" + name + "_" + revision.Substring(0, 20) + ".json";

        static string CheckedRecipePath(string path, bool exists)
        {
            A.Require(ProjectPathResolver.TryResolveWriteTarget(path, out var full, out var resolved, out var found, out var why), why);
            A.Require(resolved == path && found == exists && !Directory.Exists(full), exists
                ? "Expected an existing recipe in the authoring folder." : "Choose a new revision or reopen the existing recipe.");
            A.Require(ProjectPathResolver.TryResolveAssetsPath(path.Substring(7) + ".meta", false, out var meta, out why), why);
            A.Require(!Directory.Exists(meta) && (exists || !File.Exists(meta)), "Unexpected recipe metadata.");
            return full;
        }

        static byte[] CheckedRecipeBytes(string path, string revision)
        {
            string full = CheckedRecipePath(path, true);
            using (var stream = File.OpenRead(full))
            {
                A.Require(stream.Length > 0 && stream.Length <= MaxRecipeFile, "Invalid recipe size.");
                var bytes = new byte[(int)stream.Length];
                for (int i = 0; i < bytes.Length;)
                {
                    int read = stream.Read(bytes, i, bytes.Length - i);
                    A.Require(read > 0, "Recipe changed while reading.");
                    i += read;
                }
                A.Require(stream.ReadByte() == -1 && RecipeHash(bytes) == revision, "Recipe no longer matches this revision.");
                return bytes;
            }
        }

        static object ReadRecipe(string path, string name, string revision)
        {
            var file = Plan.Fields(MiniJSON.Deserialize(RecipeUtf8.GetString(CheckedRecipeBytes(path, revision))),
                "recipe file", "format", "name", "effectRecipe", "spriteMap", "dependencies");
            A.Require(RecipeText(file, "format") == RecipeFormat && RecipeText(file, "name") == name &&
                file.ContainsKey("spriteMap") && file.ContainsKey("dependencies"), "Unexpected recipe header.");
            var sprites = A.Obj(file["spriteMap"]);
            var recipe = ValidateRecipe(file, sprites);
            var dependencies = A.Obj(file["dependencies"]);
            var stale = new List<string>();
            foreach (var key in sprites.Keys.ToList())
            {
                try
                {
                    if (dependencies.TryGetValue(key, out var hash) && Equals(hash, RecipeDependency((string)sprites[key]))) continue;
                }
                catch (ArgumentException) { /* Deleted or moved outside the project. Re-render this layer. */ }
                stale.Add(key);
                sprites.Remove(key);
            }
            return new Map { ["name"] = name, ["revision"] = revision, ["path"] = path,
                ["effectRecipe"] = recipe, ["spriteMap"] = sprites, ["staleSpriteKeys"] = stale };
        }

        static object EffectRecipe(Map args, string action)
        {
            string folder = DesignAssetFolder(args);
            bool read = action == "read_recipe";
            var design = read ? Plan.Fields(args["design"], "design", "name", "revision")
                : Plan.Fields(args["design"], "design", "name", "effectRecipe", "spriteMap");
            string name = RecipeText(design, "name");
            A.Require(Regex.IsMatch(name, @"\A[A-Za-z][A-Za-z0-9_-]{0,39}\z"), "Use a short recipe name beginning with a letter.");
            if (read)
            {
                string id = RecipeSha(design, "revision");
                return ReadRecipe(RecipeFile(folder, name, id), name, id);
            }
            var sprites = design.TryGetValue("spriteMap", out var raw) ? A.Obj(raw) : new Map();
            var recipe = ValidateRecipe(design, sprites);
            var dependencies = new Map();
            foreach (var kv in sprites) dependencies[kv.Key] = RecipeDependency((string)kv.Value);
            var file = new Map { ["format"] = RecipeFormat, ["name"] = name,
                ["effectRecipe"] = recipe, ["spriteMap"] = sprites, ["dependencies"] = dependencies };
            // Object member order may change between clients. Layer, effect and stop order matter.
            object Ordered(object value)
            {
                if (value is Map m) return m.OrderBy(k => k.Key, StringComparer.Ordinal).ToDictionary(k => k.Key, k => Ordered(k.Value));
                if (value is List<object> items) return items.Select(Ordered).ToList();
                return value;
            }
            var bytes = RecipeUtf8.GetBytes(MiniJSON.Serialize(Ordered(file)));
            A.Require(bytes.Length <= MaxRecipeFile, "Recipe file is too large.");
            string revision = RecipeHash(bytes), path = RecipeFile(folder, name, revision);
            string full = CheckedRecipePath(path, false);
            var plan = new Map { ["kind"] = "designEffectRecipe", ["path"] = path, ["revision"] = revision,
                ["bytes"] = bytes.Length, ["sourceSha256"] = recipe["sourceSha256"], ["mapped"] = sprites.Count,
                ["project"] = A.Hash(Application.dataPath), ["folderGuid"] = AssetDatabase.AssetPathToGUID(folder),
                ["layers"] = Plan.List(recipe, "layers", 1, 32).Select(x => new Map {
                    ["key"] = A.Obj(x)["key"], ["effects"] = Plan.List(A.Obj(x), "effects", 0, 8).Count }).ToList() };
            return ReviewedAssetOutput.Review(args, plan, action == "apply_recipe" && !ToolRegistry.GetBool(args, "dryRun"),
                report => WriteRecipe(report, full, path, name, revision, bytes));
        }

        static object WriteRecipe(Map report, string full, string path, string name, string revision, byte[] bytes)
        {
            McpCancellation.ThrowIfCancellationRequested();
            var snapshot = (Map)AssetCheckpointTools.Run(new Map { ["action"] = "create", ["paths"] = new List<object> {path},
                ["label"] = "Save " + path, ["expectedCurrentSha256"] = new Map { [path] = null, [path+".meta"] = null } });
            if (snapshot.ContainsKey("error")) return snapshot;
            report["checkpoint"] = snapshot["checkpoint"];
            bool created = false;
            string metadata = null;
            try
            {
                A.Require(Plan.Stable && CheckedRecipePath(path, false) == full, "Recipe destination changed.");
                using (var stream = new FileStream(full, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    created = true;
                    stream.Write(bytes, 0, bytes.Length);
                }
                AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceSynchronousImport);
                var check = (Map)ReadRecipe(path, name, revision);
                var asset = AssetDatabase.LoadAssetAtPath<TextAsset>(path);
                A.Require(asset && asset.bytes.SequenceEqual(bytes) && ((List<string>)check["staleSpriteKeys"]).Count == 0,
                    "Imported recipe or referenced Sprite changed.");
                metadata = RecipeHash(File.ReadAllBytes(full + ".meta"));
                McpCancellation.ThrowIfCancellationRequested();
                report["sha256"] = new Map { [path] = revision, [path + ".meta"] = metadata };
                report["applied"] = true;
                return report;
            }
            catch (Exception ex)
            {
                if (created) report["recovery"] = AssetGenerateTools.Recover(snapshot["checkpoint"], path, bytes, metadata);
                return ToolError.Make("ASSET_CREATION_FAILED", ex.Message, extra: report);
            }
        }
    }
}
#endif
