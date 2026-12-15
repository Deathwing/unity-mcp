#if UNITY_EDITOR && UNITY_MCP_HAS_UGUI
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using UnityEditor;
using UnityEngine;
using A = UnityMCP.GraphAuthoringApi;
using Plan = UnityMCP.SceneAuthoringPlan;
using Map = System.Collections.Generic.Dictionary<string, object>;

namespace UnityMCP
{
    internal static partial class DesignSyncTools
    {
        // Asset creation has its own approval and recovery path. Never make a
        // change to a scene merely because the caller approved the PNG files.
        static string DesignAssetFolder(Map args)
        {
            A.Require(!args.ContainsKey("target") && !args.ContainsKey("previous"),
                "Omit target and previous for asset operations.");
            A.Require(!args.TryGetValue("dryRun", out var dry) || dry is bool, "dryRun requires a boolean.");
            string folder = A.Str(args, "spriteFolder");
            A.Require(folder.Length <= 180 && (folder == "Assets" || folder.StartsWith("Assets/", StringComparison.Ordinal)) &&
                !folder.Contains('\\') && !folder.Contains(':') && !folder.Any(char.IsControl) &&
                !folder.Split('/').Any(s => s == "" || s == "." || s == ".." || s.Trim() != s) &&
                AssetDatabase.IsValidFolder(folder), "Choose an existing folder under the Assets authoring root.");
            return folder;
        }

        static object ImportSprites(Map args, bool apply)
        {
            string folder = DesignAssetFolder(args);
            var source = Plan.Fields(args["design"], "design", "layers", "rasters");
            var rows = Plan.List(source, "layers", 1, 64).Select(row => (object)new Map(A.Obj(row))).ToList();
            var design = new Map { ["layers"] = rows };
            var layers = Parse(design);
            var rasters = Plan.List(source, "rasters", 1, 32);
            var files = new List<SpriteFile>();
            var mappings = new Map();
            var dependencies = new Map();
            var inputs = new Dictionary<string, string>();
            foreach (var raw in rasters)
            {
                var r = Plan.Fields(raw, "raster", "key", "rgbaBase64");
                A.Require(r.TryGetValue("key", out var id) && id is string && !inputs.ContainsKey((string)id) &&
                    r.TryGetValue("rgbaBase64", out var value) && value is string, "Supply one RGBA raster per unmapped artwork key.");
                inputs.Add((string)id, (string)r["rgbaBase64"]);
            }
            int remaining = 655360;
            for (int i = 0; i < layers.Count; i++)
            {
                var layer = layers[i];
                if (layer.Kind == "frame") continue;
                A.Require(layer.Kind == "image" || layer.Kind == "button", "Use PSD frames, images and buttons.");
                if (layer.Asset)
                {
                    mappings[layer.Key] = SpriteKey(layer.Asset);
                    string path = AssetDatabase.GetAssetPath(layer.Asset);
                    dependencies[path] = AssetDatabase.GetAssetDependencyHash(path).ToString();
                    continue;
                }
                A.Require(inputs.TryGetValue(layer.Key, out var encoded), "Missing raster for " + layer.Key);
                inputs.Remove(layer.Key);
                var row = (Map)rows[i];
                int width = Plan.Integer(row, "width", 0, 1, 2048);
                int height = Plan.Integer(row, "height", 0, 1, 2048);
                remaining -= width * height;
                A.Require(remaining >= 0 && encoded.Length == ((width * height * 4 + 2) / 3) * 4,
                    "Expected RGBA bytes within the 655360 pixel budget.");
                byte[] rgba;
                try { rgba = Convert.FromBase64String(encoded); }
                catch (FormatException) { throw new ArgumentException("Expected base64 RGBA pixels."); }
                A.Require(rgba.Length == width * height * 4 && Convert.ToBase64String(rgba) == encoded,
                    "Invalid raster length or noncanonical base64.");
                files.Add(new SpriteFile(folder, layer.Key, width, height, rgba, row));
            }
            A.Require(inputs.Count == 0, "Unused or already mapped raster key.");
            var plan = new Map {
                ["kind"] = "designSprites", ["project"] = A.Hash(Application.dataPath),
                ["folderGuid"] = AssetDatabase.AssetPathToGUID(folder),
                ["mappedDependencies"] = dependencies,
                ["layers"] = rows.Select(r => new Map((Map)r)).ToList(),
                ["outputs"] = files.Select(f => f.Evidence).ToList()
            };
            return ReviewedAssetOutput.Review(args, plan, apply && !ToolRegistry.GetBool(args, "dryRun"),
                report => CreateSprites(files, report, design, mappings, dependencies));
        }

        sealed class SpriteFile
        {
            internal readonly string Path, Full, Key;
            internal readonly byte[] Bytes;
            internal readonly Map Evidence, Row;
            internal string MetadataHash;
            internal object Checkpoint;
            readonly int width, height;

            internal SpriteFile(string folder, string key, int w, int h, byte[] rgba, Map row)
            {
                width = w;
                height = h;
                Key = key;
                Row = row;
                // PSD rows go down. Unity's SetPixels32 starts at bottom left.
                // Only encode known dimensions and decoded bytes. Never import
                // a caller-supplied PNG or derive a path from a raw layer name.
                Bytes = Encode(rgba, w, h);
                string hash = Digest(Bytes);
                Path = folder + "/PSD_" + A.Hash(key).Substring(0, 12) + "_" + hash.Substring(0, 20) + ".png";
                Full = NewFile();
                int step = (Math.Max(w, h) + 31) / 32;
                Evidence = new Map {
                    ["key"] = key, ["path"] = Path, ["width"] = w, ["height"] = h,
                    ["sha256"] = hash, ["bytes"] = Bytes.Length,
                    ["thumbnailPngBase64"] = Convert.ToBase64String(step == 1 ? Bytes : Encode(rgba, w, h, step))
                };
            }

            internal string NewFile()
            {
                string path = ReviewedAssetOutput.NewPath(new Map { ["path"] = Path }, ".png", out var full);
                A.Require(path == Path && AssetDatabase.IsValidFolder(path.Substring(0, path.LastIndexOf('/'))),
                    "Expected a new Sprite in an existing authoring folder.");
                A.Require(ProjectPathResolver.TryResolveAssetsPath(path.Substring(7) + ".meta", false, out var meta, out var why), why);
                A.Require(!Directory.Exists(meta) && !File.Exists(meta), "Sprite metadata already exists.");
                return full;
            }

            static byte[] Encode(byte[] rgba, int w, int h, int step = 1)
            {
                int width = (w + step - 1) / step, height = (h + step - 1) / step;
                var pixels = new Color32[width * height];
                for (int y = 0; y < height; y++)
                    for (int x = 0; x < width; x++)
                    {
                        int offset = (y * step * w + x * step) * 4;
                        pixels[(height - 1 - y) * width + x] = new Color32(rgba[offset], rgba[offset + 1], rgba[offset + 2], rgba[offset + 3]);
                    }
                var texture = new Texture2D(width, height, TextureFormat.RGBA32, false, true);
                try
                {
                    texture.SetPixels32(pixels);
                    return texture.EncodeToPNG() ?? throw new InvalidOperationException("PNG encoding failed.");
                }
                finally { UnityEngine.Object.DestroyImmediate(texture); }
            }

            static string Digest(byte[] bytes)
            {
                using (var sha = SHA256.Create())
                    return BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", "").ToLowerInvariant();
            }

            string CheckSource()
            {
                A.Require(ProjectPathResolver.TryResolveAssetsPath(Path.Substring(7), false, out var source, out var error), error);
                A.Require(ProjectPathResolver.TryResolveAssetsPath(Path.Substring(7) + ".meta", false, out var meta, out error), error);
                A.Require(source == Full && new FileInfo(source).Length == Bytes.Length && File.ReadAllBytes(source).SequenceEqual(Bytes),
                    "PNG changed during import: " + Path);
                return meta;
            }

            internal void Import()
            {
                string meta = CheckSource();
                A.Require(!File.Exists(meta) && !Directory.Exists(meta), "Metadata appeared before import: " + Path);
                AssetDatabase.ImportAsset(Path, ImportAssetOptions.ForceSynchronousImport);
                MetadataHash = Digest(File.ReadAllBytes(CheckSource()));
                var importer = AssetImporter.GetAtPath(Path) as TextureImporter;
                A.Require(importer, "No texture importer for " + Path);
                importer.textureType = TextureImporterType.Sprite;
                importer.spriteImportMode = SpriteImportMode.Single;
                importer.textureCompression = TextureImporterCompression.Uncompressed;
                importer.maxTextureSize = 2048;
                importer.npotScale = TextureImporterNPOTScale.None;
                importer.sRGBTexture = true;
                importer.alphaSource = TextureImporterAlphaSource.FromInput;
                importer.alphaIsTransparency = false;
                importer.wrapMode = TextureWrapMode.Clamp;
                importer.mipmapEnabled = false;
                importer.SaveAndReimport();
                MetadataHash = Digest(File.ReadAllBytes(CheckSource()));
            }

            internal string Verify()
            {
                A.Require(Digest(File.ReadAllBytes(CheckSource())) == MetadataHash, "Sprite metadata changed during import.");
                var importer = AssetImporter.GetAtPath(Path) as TextureImporter;
                var sprite = AssetDatabase.LoadAssetAtPath<Sprite>(Path);
                A.Require(importer && importer.textureType == TextureImporterType.Sprite &&
                    importer.spriteImportMode == SpriteImportMode.Single && importer.sRGBTexture &&
                    importer.textureCompression == TextureImporterCompression.Uncompressed &&
                    importer.alphaSource == TextureImporterAlphaSource.FromInput && !importer.mipmapEnabled &&
                    sprite && sprite.texture.width == width && sprite.texture.height == height &&
                    sprite.rect.width == width && sprite.rect.height == height, "Unexpected Sprite import: " + Path);
                string key = SpriteKey(sprite);
                A.Require(ResolveSprite(key) == sprite, "Could not resolve imported Sprite identity.");
                return key;
            }
        }

        static object CreateSprites(List<SpriteFile> files, Map report, Map design, Map mappings, Map dependencies)
        {
            var checkpoints = new Map();
            report["checkpoints"] = checkpoints;
            var created = new List<SpriteFile>();
            try
            {
                foreach (var file in files)
                {
                    McpCancellation.ThrowIfCancellationRequested();
                    var snapshot = (Map)AssetCheckpointTools.Run(new Map {
                        ["action"] = "create", ["paths"] = new List<object> { file.Path }, ["label"] = "Import " + file.Path,
                        ["expectedCurrentSha256"] = new Map { [file.Path] = null, [file.Path + ".meta"] = null }
                    });
                    if (snapshot.ContainsKey("error")) throw new InvalidOperationException(MiniJSON.Serialize(snapshot));
                    checkpoints[file.Path] = file.Checkpoint = snapshot["checkpoint"];
                    A.Require(Plan.Stable && file.NewFile() == file.Full, "Sprite destination changed.");
                    using (var stream = new FileStream(file.Full, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    {
                        created.Add(file);
                        stream.Write(file.Bytes, 0, file.Bytes.Length);
                    }
                    file.Import();
                }
                var hashes = new Map();
                foreach (var file in files)
                {
                    mappings[file.Key] = file.Row["sprite"] = file.Verify();
                    hashes[file.Path] = file.Evidence["sha256"];
                    hashes[file.Path + ".meta"] = file.MetadataHash;
                }
                Parse(design); // Recheck supplied mappings after project import callbacks.
                foreach (var asset in dependencies)
                    A.Require(Equals(asset.Value, AssetDatabase.GetAssetDependencyHash(asset.Key).ToString()),
                        "A mapped Sprite changed during import: " + asset.Key);
                McpCancellation.ThrowIfCancellationRequested();
                report["sha256"] = hashes;
                report["spriteMap"] = mappings;
                report["design"] = design;
                report["applied"] = true;
                return report;
            }
            catch (Exception e)
            {
                var recovery = new Map();
                foreach (var file in created)
                    recovery[file.Path] = AssetGenerateTools.Recover(file.Checkpoint, file.Path, file.Bytes, file.MetadataHash);
                report["recovery"] = recovery;
                return ToolError.Make("ASSET_CREATION_FAILED", e.Message, extra: report);
            }
        }
    }
}
#endif
