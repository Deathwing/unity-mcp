// TextureTools — manage_texture: procedural texture creation + import settings.

#if UNITY_EDITOR

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;

using UnityEditor;

using UnityEngine;

namespace UnityMCP
{
    internal static class TextureTools
    {
        [MCPTool("manage_texture", Description = "Author textures. Create PNGs/sprites or edit import settings. Preview creation with dryRun. Replacement needs overwrite and confirm.", Details = "Create procedural PNG textures (solid, checkerboard, stripes, dots, grid, brick, gradients, noise), create prototype sprites, or get/set texture import settings", Destructive = true, Tags = new[] { "assets" })]
        [MCPParam("action", Required = true, EnumValues = new[] { "create", "create_sprite", "set_import_settings", "get_info" })]
        [MCPParam("assetPath", Required = true, Description = "Asset path. Bare creation paths add .png under authoring root.")]
        [MCPParam("overwrite", Type = "boolean", Description = "Replace PNG, keeping GUID and settings. Requires confirm:true.")]
        [MCPParam("confirm", Type = "boolean", Description = "Required with overwrite:true.")]
        [MCPParam("dryRun", Type = "boolean", Description = "Preview creation")]
        [MCPParam("width", Type = "number", Description = "Create px 1..4096 (256)")]
        [MCPParam("height", Type = "number", Description = "Create px 1..4096 (256)")]
        [MCPParam("fill", EnumValues = new[] { "solid", "checkerboard", "stripes", "dots", "grid", "brick", "gradient_linear", "gradient_radial", "noise" }, Description = "Default solid")]
        [MCPParam("colorA", JsonSchema = "{\"type\":[\"array\",\"string\",\"object\"]}", Description = "#RRGGBB(AA), name, RGB(A) array or object 0..1 (white)")]
        [MCPParam("colorB", JsonSchema = "{\"type\":[\"array\",\"string\",\"object\"]}", Description = "Second color (black)")]
        [MCPParam("cellSize", Type = "number", Description = "Cell/stripe/brick width or grid/dot spacing px (32)")]
        [MCPParam("angle", Type = "number", Description = "Stripe/gradient degrees (0)")]
        [MCPParam("noiseScale", Type = "number", Description = "Perlin frequency (8)")]
        [MCPParam("seed", Type = "number", Description = "Noise offset (0)")]
        [MCPParam("spritePixelsPerUnit", Type = "number", Description = "Default 100")]
        [MCPParam("filterMode", EnumValues = new[] { "Point", "Bilinear", "Trilinear" }, Description = "Sprite default Bilinear")]
        [MCPParam("textureType", EnumValues = new[] { "Default", "Sprite", "NormalMap" }, Description = "Import type")]
        [MCPParam("spritePivot", EnumValues = new[] { "Center", "TopLeft", "TopCenter", "TopRight", "LeftCenter", "RightCenter", "BottomLeft", "BottomCenter", "BottomRight" }, Description = "Import alignment")]
        [MCPParam("pivotX", Type = "number", Description = "Custom 0..1 with pivotY overrides spritePivot")]
        [MCPParam("pivotY", Type = "number", Description = "Custom 0..1")]
        [MCPParam("wrapMode", EnumValues = new[] { "Repeat", "Clamp", "Mirror" }, Description = "Import wrap")]
        [MCPParam("maxSize", Type = "number", Description = "Snaps to power of two 32..8192")]
        [MCPParam("compression", EnumValues = new[] { "None", "LowQuality", "NormalQuality", "HighQuality" }, Description = "Import compression")]
        [MCPParam("sRGB", Type = "boolean", Description = "Color data")]
        [MCPParam("alphaIsTransparency", Type = "boolean", Description = "Import alpha")]
        [MCPParam("readable", Type = "boolean", Description = "CPU read/write")]
        internal static object ManageTexture(Dictionary<string, object> args)
        {
            var action = ToolRegistry.GetString(args, "action");

            switch (action)
            {
                case "create":
                    return CreateTexture(args, asSprite: false);

                case "create_sprite":
                    return CreateTexture(args, asSprite: true);

                case "set_import_settings":
                    return SetImportSettings(args);

                case "get_info":
                    return GetInfo(args);

                default:
                    return new Dictionary<string, object> { { "error", $"Unknown action: {action}" } };
            }
        }

        // ─── create / create_sprite ───────────────────────────────

        private static object CreateTexture(Dictionary<string, object> args, bool asSprite)
        {
            // A NEW file: bare paths resolve under the authoring root (like every other creator).
            if (!AuthoringAssets.TryResolveNewAssetPath(ToolRegistry.GetString(args, "assetPath"), ".png", "assetPath", out var unityPath, out var pathError))
                return pathError;
            if (!ProjectPathResolver.TryResolveProjectPath(unityPath, false, out var fullPath, out var fullError))
                return ToolError.Make(ToolErrorCodes.PathOutsideRoot, fullError);

            if (!TryGetColor(args, "colorA", Color.white, out var colorA, out var colorError) || !TryGetColor(args, "colorB", Color.black, out var colorB, out colorError))
                return ToolError.InvalidArgs(colorError, null, "Colors: '#RRGGBB', '#RRGGBBAA', a name ('red'), [r,g,b(,a)] or {r,g,b,a} with 0–1 floats.");

            var exists = AuthoringAssets.Exists(unityPath);
            if (exists && !ToolRegistry.GetBool(args, "overwrite"))
                return AuthoringAssets.ExistsError(unityPath, "assetPath", "the texture keeps its GUID and import settings");
            var width = Mathf.Clamp(ToolRegistry.GetInt(args, "width", 256), 1, 4096);
            var height = Mathf.Clamp(ToolRegistry.GetInt(args, "height", 256), 1, 4096);
            var fill = ToolRegistry.GetString(args, "fill", "solid");
            var gate = MutationGate.Check(args, asSprite ? "create_sprite" : "create",
                $"{(exists ? "REPLACE" : "write")} the {width}x{height} '{fill}' PNG '{unityPath}'", requiresConfirm: exists,
                preview: () => new Dictionary<string, object> { { "assetPath", unityPath }, { "exists", exists } });
            if (gate != null) return gate;
            var cellSize = Mathf.Max(1, ToolRegistry.GetInt(args, "cellSize", 32));
            var angle = ToolRegistry.GetFloat(args, "angle", 0f);
            var noiseScale = Mathf.Max(0.01f, ToolRegistry.GetFloat(args, "noiseScale", 8f));
            var seed = ToolRegistry.GetInt(args, "seed", 0);

            var pixels = GeneratePixels(fill, width, height, colorA, colorB, cellSize, angle, noiseScale, seed, out var patternError);
            if (pixels == null)
                return new Dictionary<string, object> { { "error", patternError } };

            var texture = new Texture2D(width, height, TextureFormat.RGBA32, false);
            byte[] png;
            try
            {
                texture.SetPixels32(pixels);
                texture.Apply(false);
                png = texture.EncodeToPNG();
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(texture);
            }

            if (!AuthoringAssets.EnsureParentFolders(unityPath, out var folderError))
                return ToolError.Make(ToolErrorCodes.ToolError, folderError);
            File.WriteAllBytes(fullPath, png);
            AssetDatabase.ImportAsset(unityPath, ImportAssetOptions.ForceUpdate);

            if (asSprite)
            {
                var importer = AssetImporter.GetAtPath(unityPath) as TextureImporter;
                if (importer == null)
                    return new Dictionary<string, object> { { "error", $"No TextureImporter for {unityPath} after import" } };

                importer.textureType = TextureImporterType.Sprite;
                importer.spriteImportMode = SpriteImportMode.Single;
                importer.spritePixelsPerUnit = Mathf.Max(0.01f, ToolRegistry.GetFloat(args, "spritePixelsPerUnit", 100f));
                importer.filterMode = ParseFilterMode(ToolRegistry.GetString(args, "filterMode", "Bilinear"));
                importer.SaveAndReimport();
            }

            var created = new Dictionary<string, object>
            {
                { "assetPath", unityPath },
                { "width", width },
                { "height", height },
                { "pattern", fill },
                { "sprite", asSprite },
                { "colorA", ColorJson(colorA) },
                { "colorB", ColorJson(colorB) },
                { "overwritten", exists }
            };
            var asset = AssetDatabase.LoadMainAssetAtPath(unityPath);
            if (asset != null) created["object"] = ObjectRefResolver.Describe(asset);
            return created;
        }

        private static List<object> ColorJson(Color c) => new List<object> { Math.Round(c.r, 4), Math.Round(c.g, 4), Math.Round(c.b, 4), Math.Round(c.a, 4) };

        // ─── set_import_settings ──────────────────────────────────

        private static object SetImportSettings(Dictionary<string, object> args)
        {
            if (!TryResolveTexturePath(args, requirePng: false, out _, out var unityPath, out var error))
                return new Dictionary<string, object> { { "error", error } };

            var importer = AssetImporter.GetAtPath(unityPath) as TextureImporter;
            if (importer == null)
                return new Dictionary<string, object> { { "error", $"No texture found at: {unityPath}" } };

            if (args.ContainsKey("textureType"))
            {
                switch (ToolRegistry.GetString(args, "textureType"))
                {
                    case "Default": importer.textureType = TextureImporterType.Default; break;
                    case "Sprite":
                        importer.textureType = TextureImporterType.Sprite;
                        if (importer.spriteImportMode == SpriteImportMode.None)
                            importer.spriteImportMode = SpriteImportMode.Single;
                        break;
                    case "NormalMap": importer.textureType = TextureImporterType.NormalMap; break;
                    default:
                        return new Dictionary<string, object> { { "error", $"Unknown textureType: {ToolRegistry.GetString(args, "textureType")}" } };
                }
            }

            if (args.ContainsKey("spritePixelsPerUnit"))
                importer.spritePixelsPerUnit = Mathf.Max(0.01f, ToolRegistry.GetFloat(args, "spritePixelsPerUnit", 100f));

            if (args.ContainsKey("pivotX") || args.ContainsKey("pivotY") || args.ContainsKey("spritePivot"))
            {
                var settings = new TextureImporterSettings();
                importer.ReadTextureSettings(settings);

                if (args.ContainsKey("pivotX") || args.ContainsKey("pivotY"))
                {
                    settings.spriteAlignment = (int)SpriteAlignment.Custom;
                    settings.spritePivot = new Vector2(
                        Mathf.Clamp01(ToolRegistry.GetFloat(args, "pivotX", 0.5f)),
                        Mathf.Clamp01(ToolRegistry.GetFloat(args, "pivotY", 0.5f)));
                }
                else
                {
                    var pivotName = ToolRegistry.GetString(args, "spritePivot");
                    if (!TryParseAlignment(pivotName, out var alignment))
                        return new Dictionary<string, object> { { "error", $"Unknown spritePivot: {pivotName}" } };
                    settings.spriteAlignment = (int)alignment;
                }

                importer.SetTextureSettings(settings);
            }

            if (args.ContainsKey("wrapMode"))
            {
                switch (ToolRegistry.GetString(args, "wrapMode"))
                {
                    case "Repeat": importer.wrapMode = TextureWrapMode.Repeat; break;
                    case "Clamp": importer.wrapMode = TextureWrapMode.Clamp; break;
                    case "Mirror": importer.wrapMode = TextureWrapMode.Mirror; break;
                    default:
                        return new Dictionary<string, object> { { "error", $"Unknown wrapMode: {ToolRegistry.GetString(args, "wrapMode")}" } };
                }
            }

            if (args.ContainsKey("filterMode"))
                importer.filterMode = ParseFilterMode(ToolRegistry.GetString(args, "filterMode", "Bilinear"));

            Dictionary<string, object> adjusted = null;
            if (args.ContainsKey("maxSize"))
            {
                var requested = ToolRegistry.GetInt(args, "maxSize", 2048);
                var applied = MaxTextureSizeFor(requested);
                importer.maxTextureSize = applied;
                if (applied != requested)
                    adjusted = new Dictionary<string, object>
                    {
                        { "maxSize", new Dictionary<string, object> { { "requested", requested }, { "applied", applied }, { "reason", "the importer only takes powers of two from 32 to 8192 (nearest one used)" } } }
                    };
            }

            if (args.ContainsKey("compression"))
            {
                switch (ToolRegistry.GetString(args, "compression"))
                {
                    case "None": importer.textureCompression = TextureImporterCompression.Uncompressed; break;
                    case "LowQuality": importer.textureCompression = TextureImporterCompression.CompressedLQ; break;
                    case "NormalQuality": importer.textureCompression = TextureImporterCompression.Compressed; break;
                    case "HighQuality": importer.textureCompression = TextureImporterCompression.CompressedHQ; break;
                    default:
                        return new Dictionary<string, object> { { "error", $"Unknown compression: {ToolRegistry.GetString(args, "compression")}" } };
                }
            }

            if (args.ContainsKey("sRGB"))
                importer.sRGBTexture = ToolRegistry.GetBool(args, "sRGB", true);

            if (args.ContainsKey("alphaIsTransparency"))
                importer.alphaIsTransparency = ToolRegistry.GetBool(args, "alphaIsTransparency", false);

            if (args.ContainsKey("readable"))
                importer.isReadable = ToolRegistry.GetBool(args, "readable", false);

            importer.SaveAndReimport();

            var settingsResult = new Dictionary<string, object>
            {
                { "assetPath", unityPath },
                { "settings", DescribeImporter(importer) }
            };
            if (adjusted != null) settingsResult["adjusted"] = adjusted;
            return settingsResult;
        }

        /// <summary>The importer's max size for a requested value: clamped to 32..8192, nearest power of two.</summary>
        internal static int MaxTextureSizeFor(int requested) => Mathf.ClosestPowerOfTwo(Mathf.Clamp(requested, 32, 8192));

        // ─── get_info ─────────────────────────────────────────────

        private static object GetInfo(Dictionary<string, object> args)
        {
            if (!TryResolveTexturePath(args, requirePng: false, out _, out var unityPath, out var error))
                return new Dictionary<string, object> { { "error", error } };

            var importer = AssetImporter.GetAtPath(unityPath) as TextureImporter;
            if (importer == null)
                return new Dictionary<string, object> { { "error", $"No texture found at: {unityPath}" } };

            var result = new Dictionary<string, object>
            {
                { "assetPath", unityPath },
                { "settings", DescribeImporter(importer) }
            };

            var texture = AssetDatabase.LoadAssetAtPath<Texture2D>(unityPath);
            if (texture != null)
            {
                result["width"] = texture.width;
                result["height"] = texture.height;
                result["format"] = texture.format.ToString();
                result["mipmapCount"] = texture.mipmapCount;
            }

            return result;
        }

        // ─── Pattern generation ───────────────────────────────────

        private static Color32[] GeneratePixels(
            string fill, int width, int height, Color colorA, Color colorB,
            int cellSize, float angle, float noiseScale, int seed, out string error)
        {
            error = null;
            var pixels = new Color32[width * height];
            Color32 a32 = colorA;
            Color32 b32 = colorB;

            switch (fill)
            {
                case "solid":
                    {
                        for (int i = 0; i < pixels.Length; i++)
                            pixels[i] = a32;
                        break;
                    }

                case "checkerboard":
                    {
                        for (int y = 0; y < height; y++)
                        {
                            var row = y / cellSize;
                            for (int x = 0; x < width; x++)
                                pixels[y * width + x] = ((x / cellSize + row) & 1) == 0 ? a32 : b32;
                        }
                        break;
                    }

                case "stripes":
                    {
                        var rad = angle * Mathf.Deg2Rad;
                        var dx = Mathf.Cos(rad);
                        var dy = Mathf.Sin(rad);
                        for (int y = 0; y < height; y++)
                        {
                            for (int x = 0; x < width; x++)
                            {
                                var band = Mathf.FloorToInt((x * dx + y * dy) / cellSize);
                                pixels[y * width + x] = (((band % 2) + 2) % 2) == 0 ? a32 : b32;
                            }
                        }
                        break;
                    }

                case "dots":
                    {
                        var radius = cellSize * 0.3f;
                        var radiusSq = radius * radius;
                        var half = cellSize / 2;
                        for (int y = 0; y < height; y++)
                        {
                            var cy = (y / cellSize) * cellSize + half;
                            var oy = y - cy;
                            for (int x = 0; x < width; x++)
                            {
                                var cx = (x / cellSize) * cellSize + half;
                                var ox = x - cx;
                                pixels[y * width + x] = (ox * ox + oy * oy) <= radiusSq ? a32 : b32;
                            }
                        }
                        break;
                    }

                case "grid":
                    {
                        for (int y = 0; y < height; y++)
                        {
                            var onRow = y % cellSize == 0;
                            for (int x = 0; x < width; x++)
                                pixels[y * width + x] = (onRow || x % cellSize == 0) ? b32 : a32;
                        }
                        break;
                    }

                case "brick":
                    {
                        var brickHeight = Mathf.Max(1, cellSize / 2);
                        var halfBrick = cellSize / 2;
                        for (int y = 0; y < height; y++)
                        {
                            var row = y / brickHeight;
                            var offset = (row & 1) == 1 ? halfBrick : 0;
                            var mortarRow = y % brickHeight == 0;
                            for (int x = 0; x < width; x++)
                            {
                                var mortar = mortarRow || (x + offset) % cellSize == 0;
                                pixels[y * width + x] = mortar ? b32 : a32;
                            }
                        }
                        break;
                    }

                case "gradient_linear":
                    {
                        var rad = angle * Mathf.Deg2Rad;
                        var dx = Mathf.Cos(rad);
                        var dy = Mathf.Sin(rad);
                        // Projection extents over the four corners.
                        var min = float.MaxValue;
                        var max = float.MinValue;
                        for (int cy = 0; cy <= 1; cy++)
                        {
                            for (int cx = 0; cx <= 1; cx++)
                            {
                                var proj = cx * (width - 1) * dx + cy * (height - 1) * dy;
                                if (proj < min) min = proj;
                                if (proj > max) max = proj;
                            }
                        }
                        var range = Mathf.Max(max - min, 1e-5f);
                        for (int y = 0; y < height; y++)
                        {
                            for (int x = 0; x < width; x++)
                            {
                                var t = (x * dx + y * dy - min) / range;
                                pixels[y * width + x] = Color.LerpUnclamped(colorA, colorB, Mathf.Clamp01(t));
                            }
                        }
                        break;
                    }

                case "gradient_radial":
                    {
                        var centerX = (width - 1) * 0.5f;
                        var centerY = (height - 1) * 0.5f;
                        var maxDist = Mathf.Max(Mathf.Sqrt(centerX * centerX + centerY * centerY), 1e-5f);
                        for (int y = 0; y < height; y++)
                        {
                            var oy = y - centerY;
                            for (int x = 0; x < width; x++)
                            {
                                var ox = x - centerX;
                                var t = Mathf.Sqrt(ox * ox + oy * oy) / maxDist;
                                pixels[y * width + x] = Color.LerpUnclamped(colorA, colorB, Mathf.Clamp01(t));
                            }
                        }
                        break;
                    }

                case "noise":
                    {
                        var offsetX = seed * 7.331f;
                        var offsetY = seed * 1.931f;
                        for (int y = 0; y < height; y++)
                        {
                            var ny = offsetY + y * noiseScale / height;
                            for (int x = 0; x < width; x++)
                            {
                                var v = Mathf.PerlinNoise(offsetX + x * noiseScale / width, ny);
                                pixels[y * width + x] = Color.LerpUnclamped(colorA, colorB, Mathf.Clamp01(v));
                            }
                        }
                        break;
                    }

                default:
                    error = $"Unknown fill pattern: {fill}";
                    return null;
            }

            return pixels;
        }

        // ─── Helpers ──────────────────────────────────────────────

        /// <summary>
        /// Resolves assetPath (with or without a leading 'Assets/') to a validated
        /// absolute path via ProjectPathResolver and the matching 'Assets/…' Unity path.
        /// </summary>
        private static bool TryResolveTexturePath(
            Dictionary<string, object> args, bool requirePng,
            out string fullPath, out string unityPath, out string error)
        {
            fullPath = null;
            unityPath = null;

            var assetPath = ToolRegistry.GetString(args, "assetPath");
            if (string.IsNullOrEmpty(assetPath))
            {
                error = "assetPath is required";
                return false;
            }

            var rel = assetPath.Replace('\\', '/');
            if (rel.StartsWith("Assets/", StringComparison.OrdinalIgnoreCase))
                rel = rel.Substring("Assets/".Length);

            if (requirePng && !rel.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
            {
                error = "assetPath must end with .png";
                return false;
            }

            // Creating a texture is an authoring write: confine it to the
            // authoring root. Importer settings / info on an existing texture are not.
            var ok = requirePng
                ? ProjectPathResolver.TryResolveAuthoringPath("Assets/" + rel, false, out fullPath, out error)
                : ProjectPathResolver.TryResolveAssetsPath(rel, false, out fullPath, out error);
            if (!ok)
                return false;

            unityPath = "Assets/" + rel;
            return true;
        }

        /// <summary>
        /// A color argument through the shared parser (SerializedEdit.TryColor): "#RRGGBB(AA)",
        /// a color name, [r,g,b] / [r,g,b,a] or {r,g,b,a} (0–1). A list of 3 gets alpha 1.
        /// Missing → <paramref name="defaultColor"/>; anything unparseable is an error, never
        /// silently the default.
        /// </summary>
        internal static bool TryGetColor(Dictionary<string, object> args, string key, Color defaultColor, out Color color, out string error)
        {
            color = defaultColor;
            error = null;
            if (!args.TryGetValue(key, out var raw) || raw == null) return true;
            if (raw is List<object> list && list.Count == 3) raw = new List<object>(list) { 1.0 };
            var start = raw is List<object> ? new Color(0f, 0f, 0f, 1f) : defaultColor;
            if (!SerializedEdit.TryColor(raw, start, out color, out var why))
            {
                error = $"{key}: {why}";
                return false;
            }
            color = new Color(Mathf.Clamp01(color.r), Mathf.Clamp01(color.g), Mathf.Clamp01(color.b), Mathf.Clamp01(color.a));
            return true;
        }

        private static FilterMode ParseFilterMode(string name)
        {
            switch (name)
            {
                case "Point": return FilterMode.Point;
                case "Trilinear": return FilterMode.Trilinear;
                default: return FilterMode.Bilinear;
            }
        }

        private static bool TryParseAlignment(string name, out SpriteAlignment alignment)
        {
            switch (name)
            {
                case "Center": alignment = SpriteAlignment.Center; return true;
                case "TopLeft": alignment = SpriteAlignment.TopLeft; return true;
                case "TopCenter": alignment = SpriteAlignment.TopCenter; return true;
                case "TopRight": alignment = SpriteAlignment.TopRight; return true;
                case "LeftCenter": alignment = SpriteAlignment.LeftCenter; return true;
                case "RightCenter": alignment = SpriteAlignment.RightCenter; return true;
                case "BottomLeft": alignment = SpriteAlignment.BottomLeft; return true;
                case "BottomCenter": alignment = SpriteAlignment.BottomCenter; return true;
                case "BottomRight": alignment = SpriteAlignment.BottomRight; return true;
                default: alignment = SpriteAlignment.Center; return false;
            }
        }

        private static Dictionary<string, object> DescribeImporter(TextureImporter importer)
        {
            var settings = new TextureImporterSettings();
            importer.ReadTextureSettings(settings);

            return new Dictionary<string, object>
            {
                { "textureType", importer.textureType.ToString() },
                { "spriteImportMode", importer.spriteImportMode.ToString() },
                { "spritePixelsPerUnit", importer.spritePixelsPerUnit },
                { "spriteAlignment", ((SpriteAlignment)settings.spriteAlignment).ToString() },
                { "spritePivot", new Dictionary<string, object> { { "x", settings.spritePivot.x }, { "y", settings.spritePivot.y } } },
                { "wrapMode", importer.wrapMode.ToString() },
                { "filterMode", importer.filterMode.ToString() },
                { "maxSize", importer.maxTextureSize },
                { "compression", importer.textureCompression.ToString() },
                { "sRGB", importer.sRGBTexture },
                { "alphaIsTransparency", importer.alphaIsTransparency },
                { "readable", importer.isReadable }
            };
        }
    }
}

#endif
