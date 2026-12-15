#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using UnityEditor;
using UnityEditor.Animations;
using UnityEngine;
#if UNITY_MCP_HAS_SPRITE_EDITOR
using UnityEditor.U2D.Sprites;
#endif
using Map = System.Collections.Generic.Dictionary<string, object>;

namespace UnityMCP
{
    internal static class SpriteSheetTools
    {
        [MCPTool("manage_sprite_sheet", Description = "Slice a source texture into named sprite subassets or create sprite animation clips and a controller.", Destructive = true, Tags = new[] { "assets", "animation" })]
        [MCPParam("action", Required = true, EnumValues = new[] { "slice", "create_animation" }, Description = "slice uses the 2D Sprite package. create_animation consumes existing sprites.")]
        [MCPParam("assetPath", Required = true, Description = "Existing imported texture under the authoring root.")]
        [MCPParam("frames", Type = "array", ItemType = "object", Description = "slice: entire desired sheet as [{name,x,y,width,height}] in integer source pixels from the bottom left. Names identify retained frames.")]
        [MCPParam("grid", Type = "object", Description = "slice: alternative to frames. {columns,rows,prefix?} divides the sheet evenly, naming cells prefix_0, prefix_1, ... in reading order from the top left (default prefix: frame).")]
        [MCPParam("clips", Type = "array", ItemType = "object", Description = "create_animation: [{assetPath,frames:[sprite names in playback order],fps:12,loop:true}]. Clip filenames become state names. The first is the default state.")]
        [MCPParam("controllerPath", Description = "create_animation: path for a new .controller. A retry recognizes matching clips and states. Existing assets are never overwritten.")]
        [MCPParam("dryRun", Type = "boolean", Description = "Preview the plan. For a re-slice, report frame changes, direct project asset dependencies and matching clip keys.")]
        [MCPParam("scope", Description = "Re-slice preview: imported folder for dependency discovery (default Assets). Check referenceScan.complete before interpreting an empty list.")]
        [MCPParam("maxCandidates", Type = "number", Description = "Re-slice preview: maximum candidate assets (1–10000, default 1000).")]
        [MCPParam("maxResults", Type = "number", Description = "Re-slice preview: maximum potentially affected paths (1–500, default 100).")]
        [MCPParam("timeoutMs", Type = "number", Description = "Re-slice preview: shared budget for dependency and clip inspection (1–30000, default 3000), checked between Unity calls.")]
        [MCPParam("confirm", Type = "boolean", Description = "Confirm replacing an existing sprite layout.")]
        internal static object Execute(Map args)
        {
            if (!ProjectPathResolver.TryResolveAuthoringPath(ToolRegistry.GetString(args, "assetPath"), false, out var full, out var error))
                return ToolError.Make(ToolErrorCodes.PathOutsideRoot, error);
            var path = ProjectPathResolver.ToAssetPath(full);
            if (!(AssetImporter.GetAtPath(path) is TextureImporter importer))
                return ToolError.InvalidArgs("assetPath must select an imported texture.");
            try
            {
                switch (ToolRegistry.GetString(args, "action"))
                {
                    case "create_animation": return Animate(args, path);
                    case "slice":
#if UNITY_MCP_HAS_SPRITE_EDITOR
                        return Slice(args, path, importer);
#else
                        return ToolError.Make(ToolErrorCodes.NotSupported, "Slicing requires the com.unity.2d.sprite package.");
#endif
                    default: return ToolError.InvalidArgs("Unknown sprite sheet action.");
                }
            }
            catch (ArgumentException ex) { return ToolError.InvalidArgs(ex.Message); }
        }

        private static List<object> Items(Map args, string key)
        {
            if (args.TryGetValue(key, out var value) && value is List<object> list && list.Count > 0) return list;
            throw new ArgumentException(key + " must be a nonempty array.");
        }

        private static string Name(Map args)
        {
            if (args.TryGetValue("name", out var raw) && raw is string name && !string.IsNullOrWhiteSpace(name)) return name;
            throw new ArgumentException("Each frame needs a nonempty name.");
        }

        private static double Number(Map args, string key)
        {
            if (!args.TryGetValue(key, out var n) || !(n is long || n is int || n is float || n is double))
                throw new ArgumentException(key + " must be a number.");
            var v = Convert.ToDouble(n);
            if (double.IsNaN(v) || double.IsInfinity(v)) throw new ArgumentException(key + " must be finite.");
            return v;
        }

        private static Dictionary<string, Sprite> Sprites(string path) =>
            AssetDatabase.LoadAllAssetsAtPath(path).OfType<Sprite>().ToDictionary(s => s.name, StringComparer.Ordinal);

#if UNITY_MCP_HAS_SPRITE_EDITOR
        private static int Pixel(Map frame, string key)
        {
            var n = Number(frame, key);
            if (n < 0 || n > int.MaxValue || n != Math.Truncate(n)) throw new ArgumentException(key + " must be a nonnegative integer.");
            return (int)n;
        }

        private static ISpriteEditorDataProvider Provider(TextureImporter importer)
        {
            var factories = new SpriteDataProviderFactories();
            factories.Init();
            var provider = factories.GetSpriteEditorDataProviderFromObject(importer);
            provider.InitSpriteEditorDataProvider();
            return provider;
        }

        private static long LocalId(Sprite sprite)
        {
            if (AssetDatabase.TryGetGUIDAndLocalFileIdentifier(sprite, out string _, out long id)) return id;
            throw new InvalidOperationException("Cannot resolve local file ID for " + sprite.name);
        }

        private static async Task<object> PreviewReferences(Map args, Map preview, string path, HashSet<string> changed)
        {
            var timer = System.Diagnostics.Stopwatch.StartNew();
            var request = new Map(args) { ["path"] = path };
            var scan = (Map)await (Task<object>)AssetTools.FindAssetReferences(request);
            if (scan.ContainsKey("error")) return scan;
            var dependencies = (List<string>)scan["referrers"];
            var clipKeys = new List<object>();
            int timeout = ToolRegistry.GetInt(args, "timeoutMs", 3000);
            int bindings = 0, keys = 0;
            long lastYield = timer.ElapsedMilliseconds;
            string stop = null;
            string Budget() => McpCancellation.IsCancellationRequested ? "cancelled" :
                timer.ElapsedMilliseconds >= timeout ? "timeoutMs" : null;
            foreach (var candidate in dependencies)
            {
                if ((stop = Budget()) != null) break;
                foreach (var clip in AssetDatabase.LoadAllAssetsAtPath(candidate).OfType<AnimationClip>())
                {
                    if ((stop = Budget()) != null) break;
                    foreach (var binding in AnimationUtility.GetObjectReferenceCurveBindings(clip))
                    {
                        if ((stop = Budget()) != null) break;
                        if (bindings++ >= 1024) { stop = "maxBindings"; break; }
                        foreach (var key in AnimationUtility.GetObjectReferenceCurve(clip, binding))
                        {
                            if ((stop = Budget()) != null) break;
                            if (keys++ >= 8192) { stop = "maxKeys"; break; }
                            if (key.value is Sprite sprite && changed.Contains(sprite.name) && AssetDatabase.GetAssetPath(sprite) == path)
                                clipKeys.Add(new Map { ["assetPath"] = candidate, ["clip"] = clip.name, ["bindingPath"] = binding.path,
                                    ["property"] = binding.propertyName, ["frame"] = sprite.name, ["time"] = key.time });
                            if (clipKeys.Count >= 256) { stop = "maxKeyResults"; break; }
                            if (timer.ElapsedMilliseconds - lastYield >= 12)
                            {
                                await Task.Yield();
                                lastYield = timer.ElapsedMilliseconds;
                            }
                        }
                        if (stop != null) break;
                    }
                    if (stop != null) break;
                }
                if (stop != null) break;
                if (timer.ElapsedMilliseconds - lastYield >= 12) { await Task.Yield(); lastYield = timer.ElapsedMilliseconds; }
            }
            preview["possibleDirectDependents"] = dependencies;
            preview["affectedClipKeys"] = clipKeys;
            scan.Remove("referrers");
            scan["dependencySearchComplete"] = scan["complete"];
            scan["clipScanStopReason"] = stop;
            scan["complete"] = (bool)scan["complete"] && stop == null;
            scan["stopReason"] = scan["stopReason"] ?? stop;
            scan["elapsedMs"] = timer.ElapsedMilliseconds;
            preview["referenceScan"] = scan;
            return preview;
        }

        private static Dictionary<string, Rect> Layout(Map args, int width, int height)
        {
            var desired = new Dictionary<string, Rect>(StringComparer.Ordinal);
            if (args.TryGetValue("grid", out var raw))
            {
                if (args.ContainsKey("frames") || !(raw is Map grid))
                    throw new ArgumentException("Supply frames or a grid object.");
                var columns = Pixel(grid, "columns");
                var rows = Pixel(grid, "rows");
                if (columns == 0 || rows == 0 || width % columns != 0 || height % rows != 0 || (long)columns * rows > 65536)
                    throw new ArgumentException("Grid columns and rows must divide the source dimensions evenly and contain 1–65536 cells.");
                var prefix = ToolRegistry.GetString(grid, "prefix", "frame");
                if (string.IsNullOrWhiteSpace(prefix)) throw new ArgumentException("grid.prefix must be nonempty.");
                var w = width / columns;
                var h = height / rows;
                for (var row = 0; row < rows; row++)
                    for (var column = 0; column < columns; column++)
                        desired.Add(prefix + "_" + (row * columns + column), new Rect(column * w, height - (row + 1) * h, w, h));
                return desired;
            }
            foreach (var item in Items(args, "frames"))
            {
                if (!(item is Map frame)) throw new ArgumentException("Each frame must be an object.");
                var name = Name(frame);
                var x = Pixel(frame, "x"); var y = Pixel(frame, "y");
                var w = Pixel(frame, "width"); var h = Pixel(frame, "height");
                if (w == 0 || h == 0 || x > width - w || y > height - h)
                    throw new ArgumentException("Frame lies outside the source texture or is empty: " + name);
                if (desired.ContainsKey(name)) throw new ArgumentException("Duplicate frame: " + name);
                desired.Add(name, new Rect(x, y, w, h));
            }
            return desired;
        }

        private static object Slice(Map args, string path, TextureImporter importer)
        {
            importer.GetSourceTextureWidthAndHeight(out var width, out var height);
            var desired = Layout(args, width, height);
            bool multiple = importer.textureType == TextureImporterType.Sprite && importer.spriteImportMode == SpriteImportMode.Multiple;
            var old = multiple ? Provider(importer).GetSpriteRects().ToDictionary(r => r.name) : new Dictionary<string, SpriteRect>();
            var ids = Sprites(path).ToDictionary(p => p.Key, p => LocalId(p.Value));
            var changed = new HashSet<string>(ids.Keys.Where(n => !old.ContainsKey(n) || !desired.ContainsKey(n)));
            var modified = desired.Keys.Where(n => old.TryGetValue(n, out var r) && r.rect != desired[n]).ToList();
            changed.UnionWith(modified);
            var plan = new Map { ["assetPath"] = path, ["added"] = desired.Keys.Except(old.Keys).ToList(),
                ["removed"] = ids.Keys.Where(n => !multiple || !desired.ContainsKey(n)).ToList(),
                ["retained"] = desired.Keys.Intersect(old.Keys).ToList(), ["modified"] = modified, ["previousLocalIds"] = ids.ToDictionary(p => p.Key, p => (object)p.Value.ToString()) };
            var noChange = multiple && desired.Count == old.Count && desired.All(p => old.TryGetValue(p.Key, out var r) && r.rect == p.Value);
            var gate = MutationGate.Check(args, "slice", "Apply the named frame layout to " + path, !noChange && ids.Count > 0, () => plan);
            if (ToolRegistry.GetBool(args, "dryRun"))
            {
                if (changed.Count > 0) return PreviewReferences(args, gate, path, changed);
                gate["possibleDirectDependents"] = new List<string>();
                gate["affectedClipKeys"] = new List<object>();
                gate["referenceScan"] = new Map { ["complete"] = true, ["reason"] = "noChangedExistingFrames" };
            }
            if (gate != null) return gate;
            if (!noChange)
            {
                var metaPath = path + ".meta";
                if (EditorUtility.IsDirty(importer)) return ToolError.InvalidArgs("Apply or revert pending importer changes before slicing.");
                var original = File.ReadAllBytes(metaPath);
                try
                {
                    importer.textureType = TextureImporterType.Sprite;
                    importer.spriteImportMode = SpriteImportMode.Multiple;
                    var provider = Provider(importer);
                    var rows = desired.Select(p =>
                    {
                        var row = old.TryGetValue(p.Key, out var retained) ? retained : new SpriteRect
                            { name = p.Key, spriteID = GUID.Generate(), alignment = SpriteAlignment.Center, pivot = new Vector2(.5f, .5f) };
                        row.rect = p.Value;
                        return row;
                    }).ToArray();
                    provider.SetSpriteRects(rows);
                    provider.GetDataProvider<ISpriteNameFileIdDataProvider>().SetNameFileIdPairs(rows.Select(r => new SpriteNameFileIdPair(r.name, r.spriteID)));
                    provider.Apply();
                    importer.SaveAndReimport();
                    var imported = Sprites(path);
                    if (imported.Count != desired.Count || desired.Keys.Any(n => !imported.ContainsKey(n)) ||
                        old.Keys.Intersect(desired.Keys).Any(n => ids.TryGetValue(n, out var before) && LocalId(imported[n]) != before))
                        throw new InvalidOperationException("Imported frames did not match the requested names or retained IDs.");
                }
                catch (Exception ex)
                {
                    File.WriteAllBytes(metaPath, original);
                    AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceUpdate | ImportAssetOptions.ForceSynchronousImport);
                    return ToolError.Make(ToolErrorCodes.ToolError, "Slice failed. Restored the original importer metadata. " + ex.Message);
                }
            }
            plan["localIds"] = Sprites(path).ToDictionary(p => p.Key, p => (object)LocalId(p.Value).ToString());
            return plan;
        }
#endif

        private static string OutputPath(Map args, string key, string extension)
        {
            if (!AuthoringAssets.TryResolveNewAssetPath(ToolRegistry.GetString(args, key), extension, key, out var path, out var error))
                throw new ArgumentException(error["error"].ToString());
            return path;
        }

        private static object Animate(Map args, string path)
        {
            var sprites = Sprites(path);
            var controllerPath = OutputPath(args, "controllerPath", ".controller");
            var clips = new List<(string path, string name, float fps, bool loop, Sprite[] frames)>();
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var value in Items(args, "clips"))
            {
                if (!(value is Map spec)) throw new ArgumentException("Each clip must be an object.");
                var clipPath = OutputPath(spec, "assetPath", ".anim");
                var name = Path.GetFileNameWithoutExtension(clipPath);
                if (!names.Add(name)) throw new ArgumentException("Duplicate controller state name: " + name);
                var fps = spec.ContainsKey("fps") ? Number(spec, "fps") : 12;
                if (fps < 0.01 || fps > 1000) throw new ArgumentException("fps must be between 0.01 and 1000.");
                if (spec.TryGetValue("loop", out var loop) && !(loop is bool)) throw new ArgumentException("loop must be boolean.");
                var sequence = Items(spec, "frames").Select(f => f is string s && sprites.TryGetValue(s, out var sprite)
                    ? sprite : throw new ArgumentException("Unknown frame in " + name + ": " + f)).ToArray();
                clips.Add((clipPath, name, (float)fps, ToolRegistry.GetBool(spec, "loop", true), sequence));
            }
            var result = new Map { ["assetPath"] = path, ["controllerPath"] = controllerPath,
                ["clips"] = clips.Select(c => c.path).ToList(), ["defaultState"] = clips[0].name };
            var binding = EditorCurveBinding.PPtrCurve("", typeof(SpriteRenderer), "m_Sprite");
            var outputs = clips.Select(c => c.path).Append(controllerPath).ToList();
            var occupied = outputs.Where(p => AuthoringAssets.Exists(p) || Directory.Exists(p) || File.Exists(p + ".meta")).ToList();
            if (occupied.Count > 0)
            {
                var existing = AssetDatabase.LoadAssetAtPath<AnimatorController>(controllerPath);
                var machine = existing != null && existing.layers.Length == 1 ? existing.layers[0].stateMachine : null;
                bool matches = machine != null && machine.defaultState != null && machine.defaultState.name == clips[0].name &&
                    machine.states.Length == clips.Count && clips.All(spec =>
                    {
                        var clip = AssetDatabase.LoadAssetAtPath<AnimationClip>(spec.path);
                        if (clip == null || !Mathf.Approximately(clip.frameRate, spec.fps) ||
                            AnimationUtility.GetAnimationClipSettings(clip).loopTime != spec.loop ||
                            !machine.states.Any(s => s.state.name == spec.name && s.state.motion == clip)) return false;
                        var keys = AnimationUtility.GetObjectReferenceCurve(clip, binding);
                        return keys != null && keys.Length == spec.frames.Length && keys.Select((k, i) =>
                            k.value == spec.frames[i] && Mathf.Approximately(k.time, i / spec.fps)).All(ok => ok);
                    });
                if (!matches) return ToolError.Make(ToolErrorCodes.InvalidArgs, "One or more output paths are already occupied.",
                    "Choose fresh output paths or inspect the existing assets.", extra: new Map { ["existingOutputs"] = occupied });
                result["alreadyExists"] = true;
                if (ToolRegistry.GetBool(args, "dryRun")) result["dryRun"] = true;
                return result;
            }
            var gate = MutationGate.Check(args, "create_animation", "Create sprite animation clips and " + controllerPath, false, () => result);
            if (gate != null) return gate;
            var created = new List<string>();
            try
            {
                foreach (var output in outputs)
                    if (!AuthoringAssets.EnsureParentFolders(output, out var error)) throw new IOException(error);
                var motions = new List<AnimationClip>();
                foreach (var spec in clips)
                {
                    var clip = new AnimationClip { name = spec.name, frameRate = spec.fps };
                    var keys = spec.frames.Select((s, i) => new ObjectReferenceKeyframe { time = i / spec.fps, value = s }).ToArray();
                    AnimationUtility.SetObjectReferenceCurve(clip, binding, keys);
                    var settings = AnimationUtility.GetAnimationClipSettings(clip);
                    settings.loopTime = spec.loop;
                    settings.stopTime = spec.frames.Length / spec.fps;
                    AnimationUtility.SetAnimationClipSettings(clip, settings);
                    AssetDatabase.CreateAsset(clip, spec.path);
                    if (!AssetDatabase.Contains(clip)) throw new IOException("Failed to create " + spec.path);
                    created.Add(spec.path);
                    motions.Add(clip);
                }
                var controller = AnimatorController.CreateAnimatorControllerAtPath(controllerPath);
                if (controller == null) throw new IOException("Failed to create " + controllerPath);
                created.Add(controllerPath);
                var machine = controller.layers[0].stateMachine;
                foreach (var clip in motions)
                {
                    var state = machine.AddState(clip.name);
                    state.motion = clip;
                    if (clip == motions[0]) machine.defaultState = state;
                    EditorUtility.SetDirty(state);
                }
                EditorUtility.SetDirty(machine);
                EditorUtility.SetDirty(controller);
                AssetDatabase.SaveAssetIfDirty(controller);
                return result;
            }
            catch (Exception ex)
            {
                created.Reverse();
                var remaining = created.Where(p => !AssetDatabase.DeleteAsset(p)).ToList();
                return ToolError.Make(ToolErrorCodes.ToolError, ex.Message, extra: new Map { ["remainingOutputs"] = remaining });
            }
        }
    }
}
#endif
