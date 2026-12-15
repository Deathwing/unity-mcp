#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using UnityEditor;
using UnityEngine;
using Map = System.Collections.Generic.Dictionary<string, object>;
using Plan = UnityMCP.SceneAuthoringPlan;

namespace UnityMCP
{
    internal static class AssetGenerateTools
    {
        const int Rate = 44100;

        [MCPTool("asset_generate", Description = "Generate local tileable PNG textures with optional normal maps, sprites or synthesized WAV effects.",
            Details = "Preview includes output hashes and thumbnailPngBase64 or peakEnvelope. Apply regenerates, compares expectedPlanHash, checkpoints and verifies imported assets. Stable Edit mode only. No overwrite.",
            StrictParameters = true, Tags = new[] { "assets" })]
        [MCPParam("action", EnumValues = new[] { "preview", "apply" }, Description = "Defaults to preview.")]
        [MCPParam("kind", Required = true, EnumValues = new[] { "texture", "sprite", "sound" })]
        [MCPParam("path", Required = true, Description = "New .png or .wav in an existing folder under the Assets authoring root.")]
        [MCPParam("seed", Type = "integer", Description = "Noise seed, 0–2147483647. Default 1.")]
        [MCPParam("pattern", EnumValues = new[] { "noise", "waves", "checker" }, Description = "Texture or sprite. Default noise.")]
        [MCPParam("size", Type = "integer", Description = "Square PNG edge, power of two 16–1024. Default 256.")]
        [MCPParam("tiles", Type = "integer", Description = "Periods per edge, 1–64 (noise 2–64) and at most size/4. Default 4.")]
        [MCPParam("lowColor", Description = "PNG gradient start, #RRGGBB or #RRGGBBAA. Default #162644.")]
        [MCPParam("highColor", Description = "PNG gradient end, #RRGGBB or #RRGGBBAA. Default #73E8CC.")]
        [MCPParam("normalStrength", Type = "number", Description = "Texture only. 0 (default) disables, up to 16 adds _Normal.png.")]
        [MCPParam("waveform", EnumValues = new[] { "sine", "triangle", "square", "noise" }, Description = "Sound only. Default sine.")]
        [MCPParam("duration", Type = "number", Description = "Sound length in seconds, 0.02–5. Default 0.25.")]
        [MCPParam("attack", Type = "number", Description = "Fade-in seconds, at least 0.001. Default 0.005.")]
        [MCPParam("release", Type = "number", Description = "Fade-out seconds, at least 0.001. Default half the clip. Total fades must fit.")]
        [MCPParam("volume", Type = "number", Description = "Peak amplitude, 0.01–1. Default 0.5.")]
        [MCPParam("startHz", Type = "number", Description = "Initial pitch for tonal waves, 20–8000 Hz. Default 440.")]
        [MCPParam("endHz", Type = "number", Description = "Final pitch for tonal waves, 20–8000 Hz. Defaults to startHz.")]
        [MCPParam("dryRun", Type = "boolean", Description = "Force preview even for apply.")]
        [MCPParam("expectedPlanHash", Description = "Required on apply. Use the reviewed preview's planHash.")]
        internal static object Run(Map args)
        {
            if (!Plan.Stable) return ToolError.NotSupported("Generation requires stable Edit mode.");
            try
            {
                var action = ToolRegistry.GetString(args, "action", "preview");
                var kind = ToolRegistry.GetString(args, "kind");
                if (action != "preview" && action != "apply") return ToolError.InvalidArgs("Use preview or apply.");
                if (kind != "texture" && kind != "sprite" && kind != "sound") return ToolError.InvalidArgs("Choose texture, sprite or sound.");
                if (args.TryGetValue("dryRun", out var dry) && !(dry is bool)) return ToolError.InvalidArgs("dryRun requires a boolean.");
                var main = new Output(args, kind);
                var files = new List<Output> { main };
                int seed = Plan.Integer(args, "seed", 1, 0, int.MaxValue);
                var plan = new Map { ["kind"] = kind, ["seed"] = seed };
                if (kind == "sound")
                {
                    Reject(args, "size", "pattern", "tiles", "lowColor", "highColor", "normalStrength");
                    Sound(args, plan, main, seed);
                }
                else
                {
                    Reject(args, "waveform", "duration", "attack", "release", "volume", "startHz", "endHz");
                    if (kind == "sprite") Reject(args, "normalStrength");
                    Image(args, plan, files, seed);
                }
                plan["outputs"] = files.Select(f => new Map {
                    ["path"] = f.Path, ["kind"] = f.Kind, ["bytes"] = f.Bytes.Length, ["sha256"] = Digest(f.Bytes)
                }).ToList();
                return ReviewedAssetOutput.Review(args, plan, action == "apply" && !ToolRegistry.GetBool(args, "dryRun"),
                    report => Create(files, report));
            }
            catch (ArgumentException e) { return ToolError.InvalidArgs(e.Message); }
            catch (Exception e) { return ToolError.Make(ToolErrorCodes.ToolException, e.Message); }
        }

        static void Reject(Map args, params string[] keys)
        {
            foreach (var key in keys)
                if (args.ContainsKey(key)) throw new ArgumentException(key + " does not apply to this recipe.");
        }

        static string Digest(byte[] bytes)
        {
            using (var sha = SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", "").ToLowerInvariant();
        }

        // A fixed integer mixer keeps generation independent of UnityEngine.Random and the runtime's System.Random.
        static float Noise(int index, int seed)
        {
            unchecked
            {
                uint h = (uint)index + (uint)seed * 0x9E3779B9u;
                h = (h ^ (h >> 16)) * 0x7FEB352Du;
                h = (h ^ (h >> 15)) * 0x846CA68Bu;
                return (h ^ (h >> 16)) / (float)uint.MaxValue;
            }
        }

        internal static float Height(string pattern, float u, float v, int tiles, int seed)
        {
            if (pattern == "waves")
                return .5f + .25f * (Mathf.Sin(2 * Mathf.PI * u) + Mathf.Cos(2 * Mathf.PI * v));
            if (pattern == "checker")
                return (Mathf.FloorToInt(u * 2) + Mathf.FloorToInt(v * 2)) & 1;
            // Smooth interpolation between lattice samples, wrapping both axes at the tile boundary.
            int x = Mathf.FloorToInt(u), y = Mathf.FloorToInt(v);
            float Sample(int i, int j) => Noise(i % tiles + (j % tiles) * tiles, seed);
            float tx = Mathf.SmoothStep(0, 1, u - x), ty = Mathf.SmoothStep(0, 1, v - y);
            return Mathf.Lerp(Mathf.Lerp(Sample(x, y), Sample(x + 1, y), tx),
                Mathf.Lerp(Sample(x, y + 1), Sample(x + 1, y + 1), tx), ty);
        }

        static Color ParseColor(Map args, string key, string fallback)
        {
            string s = ToolRegistry.GetString(args, key, fallback);
            if ((s.Length != 7 && s.Length != 9) || s[0] != '#' || !ColorUtility.TryParseHtmlString(s, out var color))
                throw new ArgumentException(key + " must be #RRGGBB or #RRGGBBAA.");
            return color;
        }

        static void Image(Map args, Map plan, List<Output> files, int seed)
        {
            var main = files[0];
            int size = Plan.Integer(args, "size", 256, 16, 1024);
            if (!Mathf.IsPowerOfTwo(size)) throw new ArgumentException("size must be a power of two.");
            string pattern = ToolRegistry.GetString(args, "pattern", "noise");
            if (pattern != "waves" && pattern != "checker" && pattern != "noise") throw new ArgumentException("Unknown pattern.");
            int tiles = Plan.Integer(args, "tiles", 4, pattern == "noise" ? 2 : 1, Math.Min(size / 4, 64));
            var low = ParseColor(args, "lowColor", "#162644");
            var high = ParseColor(args, "highColor", "#73E8CC");
            float strength = (float)Plan.Number(args, "normalStrength", 0, 0, 16);
            plan["size"] = main.Count = size;
            plan["tiles"] = tiles;
            plan["pattern"] = pattern;
            plan["lowColor"] = "#" + ColorUtility.ToHtmlStringRGBA(low);
            plan["highColor"] = "#" + ColorUtility.ToHtmlStringRGBA(high);
            plan["normalStrength"] = strength;
            if (strength > 0)
                files.Add(new Output(new Map { ["path"] = main.Path.Substring(0, main.Path.Length - 4) + "_Normal.png" }, "normal") { Count = size });

            var heights = new float[size * size];
            var pixels = new Color32[heights.Length];
            for (int i = 0; i < pixels.Length; i++)
            {
                heights[i] = Height(pattern, (i % size) * tiles / (float)size, (i / size) * tiles / (float)size, tiles, seed);
                pixels[i] = Color.Lerp(low, high, heights[i]);
            }
            main.Bytes = Png(size, pixels);
            int edge = Math.Min(32, size), step = size / edge;
            var thumbnail = new Color32[edge * edge];
            for (int i = 0; i < pixels.Length; i++)
            {
                int x = i % size, y = i / size;
                int t = y / step * edge + x / step;
                // Accumulation below uses the original color ramp to avoid undersampling fine patterns.
                if (x % step != 0 || y % step != 0) continue;
                float sum = 0;
                for (int j = 0; j < step; j++)
                    for (int k = 0; k < step; k++) sum += heights[i + j * size + k];
                thumbnail[t] = Color.Lerp(low, high, sum / (step * step));
            }
            plan["thumbnailPngBase64"] = Convert.ToBase64String(Png(edge, thumbnail));
            if (strength == 0) return;
            float At(int x, int y) => heights[(y + size) % size * size + (x + size) % size];
            for (int i = 0; i < pixels.Length; i++)
            {
                int x = i % size, y = i / size;
                var n = new Vector3(strength * (At(x - 1, y) - At(x + 1, y)),
                    strength * (At(x, y - 1) - At(x, y + 1)), 2).normalized;
                pixels[i] = new Color(.5f + .5f * n.x, .5f + .5f * n.y, .5f + .5f * n.z);
            }
            files[1].Bytes = Png(size, pixels);
        }

        static byte[] Png(int size, Color32[] pixels)
        {
            var texture = new Texture2D(size, size, TextureFormat.RGBA32, false, true);
            try
            {
                texture.SetPixels32(pixels);
                return texture.EncodeToPNG() ?? throw new InvalidOperationException("PNG encoding failed.");
            }
            finally { UnityEngine.Object.DestroyImmediate(texture); }
        }

        static void Sound(Map args, Map plan, Output output, int seed)
        {
            string wave = ToolRegistry.GetString(args, "waveform", "sine");
            if (wave != "sine" && wave != "square" && wave != "triangle" && wave != "noise")
                throw new ArgumentException("Unknown waveform.");
            if (wave == "noise") Reject(args, "startHz", "endHz");
            double duration = Plan.Number(args, "duration", .25, .02, 5);
            double attack = Plan.Number(args, "attack", .005, .001, duration);
            double release = Plan.Number(args, "release", duration / 2, .001, duration);
            if (attack + release > duration + 1e-10) throw new ArgumentException("attack + release exceeds duration.");
            double volume = Plan.Number(args, "volume", .5, .01, 1);
            double start = Plan.Number(args, "startHz", 440, 20, 8000);
            double end = Plan.Number(args, "endHz", start, 20, 8000);
            int count = output.Count = (int)Math.Round(duration * Rate);
            plan["sampleRate"] = Rate;
            plan["samples"] = count;
            plan["waveform"] = wave;
            plan["duration"] = duration;
            plan["attack"] = attack;
            plan["release"] = release;
            plan["volume"] = volume;
            if (wave != "noise")
            {
                plan["startHz"] = start;
                plan["endHz"] = end;
            }
            var peaks = new int[64];
            using (var buffer = new MemoryStream())
            using (var writer = new BinaryWriter(buffer))
            {
                writer.Write("RIFF".ToCharArray());
                writer.Write(36 + count * 2);
                writer.Write("WAVEfmt ".ToCharArray());
                writer.Write(16);
                writer.Write((short)1);
                writer.Write((short)1);
                writer.Write(Rate);
                writer.Write(Rate * 2);
                writer.Write((short)2);
                writer.Write((short)16);
                writer.Write("data".ToCharArray());
                writer.Write(count * 2);
                double phase = 0;
                for (int i = 0; i < count; i++)
                {
                    double sample;
                    switch (wave)
                    {
                        case "square": sample = phase < .5 ? 1 : -1; break;
                        case "triangle": sample = 1 - 4 * Math.Abs(phase - .5); break;
                        case "noise": sample = Noise(i, seed) * 2 - 1; break;
                        default: sample = Math.Sin(phase * 2 * Math.PI); break;
                    }
                    double envelope = Math.Min(1, Math.Min(i / (Rate * attack), (count - 1 - i) / (Rate * release)));
                    short pcm = (short)Math.Round(sample * volume * envelope * short.MaxValue);
                    writer.Write(pcm);
                    int bin = i * peaks.Length / count;
                    peaks[bin] = Math.Max(peaks[bin], Math.Abs((int)pcm));
                    phase = (phase + (start + (end - start) * i / (count - 1)) / Rate) % 1;
                }
                output.Bytes = buffer.ToArray();
            }
            plan["peakEnvelope"] = peaks;
        }

        sealed class Output
        {
            internal readonly string Path, Full, Kind;
            internal byte[] Bytes;
            internal int Count;
            internal object Checkpoint;
            internal string MetadataHash;

            internal Output(Map args, string kind)
            {
                Kind = kind;
                Path = ReviewedAssetOutput.NewPath(args, kind == "sound" ? ".wav" : ".png", out Full);
                if (!AssetDatabase.IsValidFolder(Path.Substring(0, Path.LastIndexOf('/'))))
                    throw new ArgumentException("Choose an existing imported folder.");
                if (!ProjectPathResolver.TryResolveAssetsPath(Path.Substring(7) + ".meta", false, out var meta, out var error))
                    throw new ArgumentException(error);
                if (Directory.Exists(meta) || File.Exists(meta)) throw new ArgumentException("Metadata already exists.");
            }

            internal Map Import()
            {
                if (File.Exists(Full + ".meta") || Directory.Exists(Full + ".meta"))
                    throw new InvalidOperationException("Metadata appeared before import: " + Path);
                AssetDatabase.ImportAsset(Path, ImportAssetOptions.ForceSynchronousImport);
                MetadataHash = Digest(File.ReadAllBytes(Full + ".meta"));
                if (Kind == "sound")
                {
                    var clip = AssetDatabase.LoadAssetAtPath<AudioClip>(Path);
                    if (!clip || clip.channels != 1 || Math.Abs(clip.length - Count / (float)Rate) > .005f)
                        throw new InvalidOperationException("Unexpected audio channels or duration.");
                }
                else
                {
                    var type = Kind == "normal" ? TextureImporterType.NormalMap :
                        Kind == "sprite" ? TextureImporterType.Sprite : TextureImporterType.Default;
                    var wrap = Kind == "sprite" ? TextureWrapMode.Clamp : TextureWrapMode.Repeat;
                    var importer = AssetImporter.GetAtPath(Path) as TextureImporter;
                    if (!importer) throw new InvalidOperationException("No texture importer.");
                    importer.textureType = type;
                    importer.sRGBTexture = Kind != "normal";
                    importer.convertToNormalmap = false;
                    importer.wrapMode = wrap;
                    importer.mipmapEnabled = Kind != "sprite";
                    if (Kind == "sprite") importer.spriteImportMode = SpriteImportMode.Single;
                    importer.SaveAndReimport();
                    MetadataHash = Digest(File.ReadAllBytes(Full + ".meta"));
                    importer = AssetImporter.GetAtPath(Path) as TextureImporter;
                    var tex = AssetDatabase.LoadAssetAtPath<Texture2D>(Path);
                    if (!tex || tex.width != Count || tex.height != Count || !importer || importer.textureType != type ||
                        importer.wrapMode != wrap || (Kind == "sprite" && !AssetDatabase.LoadAssetAtPath<Sprite>(Path)))
                        throw new InvalidOperationException("Unexpected imported image dimensions or type.");
                }
                if (!File.ReadAllBytes(Full).SequenceEqual(Bytes)) throw new InvalidOperationException("Source changed on import.");
                return new Map { ["path"] = Path, ["guid"] = AssetDatabase.AssetPathToGUID(Path), ["kind"] = Kind };
            }
        }

        // A missing metadata hash means metadata must still be absent. Even if a write
        // failed partway through, never delete a source whose bytes we cannot verify.
        internal static object Recover(object checkpoint, string path, byte[] bytes, string metadataHash)
        {
            return AssetCheckpointTools.Run(new Map {
                ["action"] = "restore", ["confirm"] = true, ["checkpoint"] = checkpoint,
                ["expectedCurrentSha256"] = new Map { [path] = Digest(bytes), [path + ".meta"] = metadataHash }
            });
        }

        static object Create(List<Output> files, Map report)
        {
            var checkpoints = new Map();
            report["checkpoints"] = checkpoints;
            foreach (var file in files)
            {
                var snapshot = (Map)AssetCheckpointTools.Run(new Map {
                    ["action"] = "create", ["paths"] = new List<object> { file.Path }, ["label"] = "Generate " + file.Path,
                    ["expectedCurrentSha256"] = new Map { [file.Path] = null, [file.Path + ".meta"] = null }
                });
                if (snapshot.ContainsKey("error")) return snapshot;
                checkpoints[file.Path] = file.Checkpoint = snapshot["checkpoint"];
            }
            var created = new List<Output>();
            try
            {
                foreach (var file in files)
                {
                    using (var stream = new FileStream(file.Full, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    {
                        created.Add(file);
                        stream.Write(file.Bytes, 0, file.Bytes.Length);
                        stream.Flush();
                    }
                }
                report["verification"] = files.Select(file => file.Import()).ToList();
                report["applied"] = true;
                return report;
            }
            catch (Exception e)
            {
                // Separate checkpoints keep a failed exclusive create out of rollback.
                var recovery = new Map();
                foreach (var file in created)
                {
                    recovery[file.Path] = Recover(file.Checkpoint, file.Path, file.Bytes, file.MetadataHash);
                }
                report["recovery"] = recovery;
                return ToolError.Make("ASSET_CREATION_FAILED", e.Message, extra: report);
            }
        }
    }
}
#endif
