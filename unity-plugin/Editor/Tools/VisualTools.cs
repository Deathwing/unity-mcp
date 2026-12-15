// VisualTools — visual regression tooling: visual_compare (numeric image
// diff + heatmap), visual_baseline (save/check/list/delete reference
// screenshots), capture_ab (render with/without objects: footprint,
// contribution, noise floor, isolate) and capture_buffers (depth / normals).
//
// All renders are synchronous offscreen camera renders (source:"screen" is
// the play-mode Game view grab) and restore every touched state in finally
// blocks; nothing here dirties the scene. Diff math lives in VisualDiff
// (pure, unit-tested); rendering helpers in VisualCapture /
// RenderBufferCapture; baseline file layout in VisualBaselineStore.

#if UNITY_EDITOR

using System;
using System.Collections.Generic;
using System.IO;

using UnityEditor;

using UnityEngine;

namespace UnityMCP
{
    internal static class VisualTools
    {
        private const string HandleSchema = @"{""anyOf"":[{""type"":""string""},{""type"":""object""}],""description"":""Camera handle: '/Hierarchy/Path', name, instanceId, globalId, or an object {globalId|hierarchyPath|instanceId|name}. Overrides view.""}";

        private const string ImageSourceSchema = @"{
  ""anyOf"": [
    { ""type"": ""string"", ""description"": ""Path of a PNG/JPG (absolute, or relative to the project root)."" },
    { ""type"": ""object"", ""description"": ""{path} to load a file, or a capture spec rendered now: {view: scene|game, camera: <handle>, source: camera|screen, width, height}."",
      ""properties"": {
        ""path"": { ""type"": ""string"" },
        ""view"": { ""type"": ""string"", ""enum"": [""scene"", ""game""] },
        ""camera"": { ""anyOf"": [{ ""type"": ""string"" }, { ""type"": ""object"" }] },
        ""source"": { ""type"": ""string"", ""enum"": [""camera"", ""screen""] },
        ""width"": { ""type"": ""number"" },
        ""height"": { ""type"": ""number"" }
      } }
  ]
}";

        private const string RegionsSchema = @"{""type"":""array"",""items"":{""type"":""object"",""properties"":{""x"":{""type"":""number""},""y"":{""type"":""number""},""width"":{""type"":""number""},""height"":{""type"":""number""}},""required"":[""x"",""y"",""width"",""height""]},""description"":""Rects excluded from every metric, in pixels of the (first/baseline) image, top-left origin: [{x,y,width,height}].""}";

        private const string TargetsSchema = @"{""type"":""array"",""items"":{""anyOf"":[{""type"":""string""},{""type"":""object""}]},""description"":""Several object handles (same forms as target).""}";

        private const string BuffersSchema = @"{""type"":""array"",""items"":{""type"":""string"",""enum"":[""color"",""depth"",""normals"",""motion""]},""description"":""Buffers to produce, in strip order (default [\""depth\"",\""normals\""]). color = the normal camera render; depth = linear eye depth (near bright, far dark, empty black) + numeric min/max/mean; normals = view-space (or world, see normalSpace) normals as RGB; motion = NOT_SUPPORTED (no frame history offscreen).""}";

        // ═══ visual_compare ═══════════════════════════════════════════════

        [MCPTool("visual_compare", Description = "Diff images. Compare PNGs, JPEGs or captures for visual regressions.", Details = "Numeric image diff of two images: a and b are each a PNG/JPG path (absolute or project-relative), {path}, or a capture spec {view, camera, source, width, height} rendered now. Returns mismatchedPixels / mismatchPercent (pixels whose largest channel delta exceeds threshold), maxDelta, meanDelta, psnr (dB, 100 = identical), ssim (8x8 grayscale windows, 1 = identical), changedBounds and up to maxBoxes clustered boxes of changed regions (top-left origin), plus a diff image (overlay: faded a + red mismatches + magenta boxes; heatmap: delta magnitude). Without outputPath the diff PNG is returned inline; with outputPath it is written and returned inline only with includeInlineImage. Size mismatch is an error unless resize:\"fit\" (b is resampled to a's size).", ReadOnly = true, Tags = new[] { "capture/visual" })]
        [MCPParam("a", Required = true, JsonSchema = ImageSourceSchema, Description = "First (reference) image: path string, {path}, or capture spec.")]
        [MCPParam("b", Required = true, JsonSchema = ImageSourceSchema, Description = "Second (candidate) image: path string, {path}, or capture spec.")]
        [MCPParam("threshold", Type = "number", Description = "Per-channel tolerance 0–255: a pixel counts as changed when any RGB channel differs by more than this (default: 3, absorbs GPU noise; 0 = exact).")]
        [MCPParam("ignoreRegions", Type = "array", JsonSchema = RegionsSchema, Description = "Rects excluded from every metric, [{x,y,width,height}] in a's pixels, top-left origin.")]
        [MCPParam("ignoreAntialiasing", Type = "boolean", Description = "Do not count pixels that look like anti-aliased edges (reported as antialiasedPixels, drawn yellow). Default: false.")]
        [MCPParam("compareAlpha", Type = "boolean", Description = "Also compare the alpha channel (default: false, RGB only).")]
        [MCPParam("resize", EnumValues = new[] { "error", "fit" }, Description = "When sizes differ: error (default) or fit (bilinear-resample b to a's size).")]
        [MCPParam("maxBoxes", Type = "number", Description = "Maximum changed-region boxes to report (default: 8, 1–64).")]
        [MCPParam("clusterGap", Type = "number", Description = "Changes closer than this many pixels merge into one box (default: auto ≈ long edge / 80, min 4).")]
        [MCPParam("diffStyle", EnumValues = new[] { "overlay", "heatmap" }, Description = "Diff image style (default: overlay).")]
        [MCPParam("outputPath", Description = "Where to write the diff PNG (absolute, or relative to the project root). When set, the inline image is omitted unless includeInlineImage:true.")]
        [MCPParam("includeInlineImage", Type = "boolean", Description = "When outputPath is set, ALSO return the diff inline (default: false).")]
        [MCPParam("maxResolution", Type = "number", Description = "Cap on the longest edge of the INLINE diff image (default: 0 = off). The file keeps full resolution.")]
        internal static object VisualCompare(Dictionary<string, object> args)
        {
            try
            {
                if (!TryReadDiffOptions(args, null, out var options, out var optError)) return optError;
                var resize = ToolRegistry.GetString(args, "resize", "error");
                var style = ToolRegistry.GetString(args, "diffStyle", "overlay");
                var output = CaptureCore.ReadOutputOptions(args);

                args.TryGetValue("a", out var rawA);
                args.TryGetValue("b", out var rawB);
                var a = ResolveImageSource(rawA, "a", out var errA);
                if (a == null) return errA;
                var b = ResolveImageSource(rawB, "b", out var errB);
                if (b == null) return errB;

                var resized = false;
                if (a.Width != b.Width || a.Height != b.Height)
                {
                    if (resize != "fit")
                        return ToolError.InvalidArgs($"Image sizes differ: a is {a.Width}x{a.Height}, b is {b.Width}x{b.Height}.", null,
                            "Pass resize:\"fit\" to resample b to a's size, or capture both at the same width/height.");
                    b = Resample(b, a.Width, a.Height);
                    resized = true;
                }

                var diff = VisualDiff.Compare(a.Pixels, b.Pixels, a.Width, a.Height, options);
                var result = VisualDiff.MetricsToDict(diff);
                result["a"] = DescribeImage(a);
                result["b"] = DescribeImage(b);
                if (resized) result["resized"] = "b resampled to a's size";
                result["diffStyle"] = style;
                MergeImage(result, RenderDiff(a, diff, style), diff.Width, diff.Height, output);
                return result;
            }
            catch (Exception ex)
            {
                return ToolError.Make(ToolErrorCodes.ToolError, "visual_compare failed: " + ex.Message);
            }
        }

        // ═══ visual_baseline ══════════════════════════════════════════════

        [MCPTool("visual_baseline", Description = "Test baselines. Delete requires confirm:true.", Details = "Screenshot baselines for visual regression. Actions: save captures per spec and stores <dir>/<name>.png + .json; check re-captures with the SAME stored spec and diffs (see visual_compare), writing actual/diff images on failure and flagging environment drift; list; delete (confirm:true). dir defaults to <project>/VisualBaselines (env UNITY_MCP_BASELINE_DIR). Play-mode captures are reproducible only while paused, and playing particles / VFX make any capture non-reproducible (the result's determinism says so). " + "Screenshot baselines for visual regression. save: capture per spec (view scene|game, camera, source, width/height — default 1280x720) and store <dir>/<name>.png + <name>.json (spec, Unity version, render pipeline, quality level, color space, graphics API, timestamp, check defaults). Scene-view baselines snapshot the camera pose so checks re-render from the same viewpoint (lockPose). check: re-capture with the SAME stored spec and diff (see visual_compare): pass = mismatchPercent <= maxMismatchPercent (default 0.1) and ssim >= minSsim (if set); on failure writes <name>.actual.png + <name>.diff.png and returns the diff inline; environmentWarnings flag pipeline/quality/API/version drift. list: stored baselines. delete: remove a baseline's files (confirm:true required). dir defaults to <project>/VisualBaselines (or env UNITY_MCP_BASELINE_DIR), always inside the project and outside Library/, Packages/, ProjectSettings/, UserSettings/, Logs/; only *.json files carrying the sidecar schema marker count as baselines. Play-mode captures are only reproducible while paused, and playing particle systems / VFX graphs (also edit-mode previews) make any capture non-reproducible: see determinism {deterministic, nondeterministicSources, advice} in the result.", Destructive = true, Tags = new[] { "capture/visual" })]
        [MCPParam("action", Required = true, EnumValues = new[] { "save", "check", "list", "delete" }, Description = "save | check | list | delete.")]
        [MCPParam("name", Description = "Baseline name for save/check/delete: letters, digits, '_', '-', '.', and '/' for sub-folders (e.g. \"ui/main_menu\").")]
        [MCPParam("dir", Description = "Baseline folder, project-relative (default VisualBaselines, or env UNITY_MCP_BASELINE_DIR); inside the project, outside Library/, Packages/, ProjectSettings/, UserSettings/, Logs/.")]
        [MCPParam("view", EnumValues = new[] { "scene", "game" }, Description = "save: which view to capture when no camera is given (default: scene; game = Camera.main).")]
        [MCPParam("camera", JsonSchema = HandleSchema, Description = "save: camera to render (handle). Stored by hierarchyPath/globalId so check renders the same camera.")]
        [MCPParam("source", EnumValues = new[] { "camera", "screen" }, Description = "save: camera (default, deterministic offscreen render) or screen (composited Game view incl. overlay UI; play mode; size follows the Game view).")]
        [MCPParam("width", Type = "number", Description = "save: capture width (default 1280, 1–4096).")]
        [MCPParam("height", Type = "number", Description = "save: capture height (default 720, 1–4096).")]
        [MCPParam("lockPose", Type = "boolean", Description = "save: store the camera's pose and always re-render from it, even if the camera moves later (default: true for the Scene view, false for scene cameras).")]
        [MCPParam("threshold", Type = "number", Description = "Per-channel tolerance 0–255 (default 3). On save it becomes the baseline's default for check.")]
        [MCPParam("maxMismatchPercent", Type = "number", Description = "check: fail when more than this percent of pixels changed (default 0.1). On save it becomes the baseline's default.")]
        [MCPParam("minSsim", Type = "number", Description = "check: optional extra gate — fail when ssim is below this (0–1). On save it becomes the baseline's default.")]
        [MCPParam("ignoreRegions", Type = "array", JsonSchema = RegionsSchema, Description = "Rects excluded from the diff (baseline pixels, top-left origin). On save they become the baseline's default.")]
        [MCPParam("ignoreAntialiasing", Type = "boolean", Description = "Do not count anti-aliased edge pixels (default false). On save it becomes the baseline's default.")]
        [MCPParam("resize", EnumValues = new[] { "error", "fit" }, Description = "check: when the new capture's size differs from the baseline (e.g. source:screen after a Game view resize): error (default, check fails) or fit (resample).")]
        [MCPParam("diffStyle", EnumValues = new[] { "overlay", "heatmap" }, Description = "check: diff image style (default overlay).")]
        [MCPParam("overwrite", Type = "boolean", Description = "save: replace an existing baseline of the same name (default: false → refused).")]
        [MCPParam("confirm", Type = "boolean", Description = "Required (true) for delete. Without it the call is refused with CONFIRM_REQUIRED and nothing changes.")]
        [MCPParam("dryRun", Type = "boolean", Description = "delete: list the files that would be removed without removing them.")]
        [MCPParam("outputPath", Description = "check: also write the diff PNG here (absolute or project-relative).")]
        [MCPParam("includeInlineImage", Type = "boolean", Description = "save: return the captured image inline. check: return the diff inline (default: only when the check fails).")]
        [MCPParam("maxResolution", Type = "number", Description = "Cap on the longest edge of an inline image (check failure default: 1024; 0 = off).")]
        internal static object VisualBaseline(Dictionary<string, object> args)
        {
            var action = ToolRegistry.GetString(args, "action", "");
            try
            {
                if (!VisualBaselineStore.TryResolveDir(ToolRegistry.GetString(args, "dir", null), out var fullDir, out var relDir, out var dirError))
                    return dirError;
                switch (action)
                {
                    case "save": return BaselineSave(args, fullDir, relDir);
                    case "check": return BaselineCheck(args, fullDir, relDir);
                    case "list": return BaselineList(fullDir, relDir);
                    case "delete": return BaselineDelete(args, fullDir, relDir);
                    default:
                        return ToolError.InvalidArgs($"Unknown action '{action}'. Use save, check, list or delete.");
                }
            }
            catch (Exception ex)
            {
                return ToolError.Make(ToolErrorCodes.ToolError, $"visual_baseline {action} failed: " + ex.Message);
            }
        }

        private static bool TryBaselineFiles(Dictionary<string, object> args, string fullDir, out string name,
            out string png, out string json, out string actual, out string diffPng, out Dictionary<string, object> error)
        {
            png = json = actual = diffPng = null;
            error = null;
            name = ToolRegistry.GetString(args, "name", "").Trim();
            if (!VisualBaselineStore.IsValidName(name, out var why))
            {
                error = ToolError.InvalidArgs("Invalid baseline name: " + why + ".");
                return false;
            }
            if (!VisualBaselineStore.TryFile(fullDir, name, ".png", out png, out why) ||
                !VisualBaselineStore.TryFile(fullDir, name, ".json", out json, out why) ||
                !VisualBaselineStore.TryFile(fullDir, name, ".actual.png", out actual, out why) ||
                !VisualBaselineStore.TryFile(fullDir, name, ".diff.png", out diffPng, out why))
            {
                error = ToolError.Make(ToolErrorCodes.PathOutsideRoot, $"Baseline '{name}' resolves outside the baseline dir: {why}.", null, false);
                return false;
            }
            return true;
        }

        private static object BaselineSave(Dictionary<string, object> args, string fullDir, string relDir)
        {
            if (!TryBaselineFiles(args, fullDir, out var name, out var png, out var json, out var actualPath, out var diffPath, out var error))
                return error;
            if (File.Exists(json) && VisualBaselineStore.ReadSidecar(json) == null)
                return ToolError.InvalidArgs($"'{json}' exists but is not a visual_baseline sidecar (no \"schema\":\"{VisualBaselineStore.Schema}\" marker); refusing to overwrite it.",
                    null, "Choose another baseline name or dir.");
            var exists = File.Exists(png) || File.Exists(json);
            if (exists && !ToolRegistry.GetBool(args, "overwrite"))
                return ToolError.Make(ToolErrorCodes.ConfirmRequired, $"Baseline '{name}' already exists in {relDir}.",
                    "Pass overwrite:true to replace it, or choose another name.", false,
                    new Dictionary<string, object> { { "path", png } });

            if (!CaptureSpec.TryParse(args, out var spec, out var specError)) return ToolError.InvalidArgs(specError);
            if (!TryReadDiffOptions(args, null, out _, out var optError)) return optError;

            Camera cam = null;
            if (!spec.IsScreen)
            {
                cam = VisualCapture.ResolveSpecCamera(spec, out var camError);
                if (cam == null) return camError;
                if (spec.Camera != null) spec.Camera = VisualCapture.DescribeCamera(cam);
                var lockPose = ToolRegistry.GetBool(args, "lockPose", spec.Camera == null && spec.View == "scene");
                if (lockPose) spec.Pose = CameraPose.From(cam);
            }

            var img = VisualCapture.Capture(spec, out var capError);
            if (img == null) return capError;
            VisualCapture.WritePngFile(png, img.Pixels, img.Width, img.Height);

            var defaults = new Dictionary<string, object>();
            foreach (var key in new[] { "threshold", "maxMismatchPercent", "minSsim", "ignoreRegions", "ignoreAntialiasing" })
                if (args.TryGetValue(key, out var v) && v != null) defaults[key] = v;

            var env = VisualCapture.EnvironmentInfo();
            var determinism = VisualCapture.Determinism(spec);
            var sidecar = new Dictionary<string, object>
            {
                { "schema", VisualBaselineStore.Schema },
                { "formatVersion", VisualBaselineStore.FormatVersion },
                { "name", name },
                { "savedAt", DateTime.UtcNow.ToString("o") },
                { "capture", spec.ToDict() },
                { "image", new Dictionary<string, object> { { "width", img.Width }, { "height", img.Height } } },
                { "environment", env },
                { "scene", VisualCapture.ActiveSceneLabel() },
                { "playMode", Application.isPlaying },
                { "defaults", defaults },
            };
            if (cam != null) sidecar["cameraName"] = cam.name;
            VisualBaselineStore.WriteSidecar(json, sidecar);
            // A fresh baseline makes old failure artifacts meaningless.
            TryDelete(actualPath);
            TryDelete(diffPath);

            var result = new Dictionary<string, object>
            {
                { "action", "save" },
                { "name", name },
                { "dir", relDir },
                { "savedTo", png },
                { "sidecar", json },
                { "overwritten", exists },
                { "width", img.Width },
                { "height", img.Height },
                { "capture", spec.ToDict() },
                { "environment", env },
                { "determinism", determinism },
            };
            if (ToolRegistry.GetBool(args, "includeInlineImage"))
            {
                var output = CaptureCore.ReadOutputOptions(args);
                MergeImage(result, img.Pixels, img.Width, img.Height, new CaptureCore.OutputOptions { IncludeInline = true, MaxResolution = output.MaxResolution });
            }
            return result;
        }

        private static object BaselineCheck(Dictionary<string, object> args, string fullDir, string relDir)
        {
            if (!TryBaselineFiles(args, fullDir, out var name, out var png, out var json, out var actualPath, out var diffPath, out var error))
                return error;
            var sidecar = VisualBaselineStore.ReadSidecar(json);
            if (sidecar == null || !File.Exists(png))
                return ToolError.NotFound($"Baseline '{name}'", new[] { png, json }, "Create it first with visual_baseline {action:\"save\", name, …}; visual_baseline {action:\"list\"} shows what exists.");

            var baseline = VisualCapture.LoadImage(png, out var loadError);
            if (baseline == null) return loadError;

            var specDict = sidecar.TryGetValue("capture", out var c) ? c as Dictionary<string, object> : null;
            if (!CaptureSpec.TryParse(specDict, out var spec, out var specError))
                return ToolError.InvalidArgs($"Baseline '{name}' has an invalid stored capture spec: {specError}", null, "Re-save it with overwrite:true.");

            var defaults = sidecar.TryGetValue("defaults", out var dv) ? dv as Dictionary<string, object> : null;
            if (!TryReadDiffOptions(args, defaults, out var options, out var optError)) return optError;
            var maxMismatch = ReadDouble(args, defaults, "maxMismatchPercent", 0.1);
            double? minSsim = HasValue(args, defaults, "minSsim") ? ReadDouble(args, defaults, "minSsim", 0) : (double?)null;

            var actual = VisualCapture.Capture(spec, out var capError);
            if (actual == null) return capError;

            var warnings = VisualCapture.CompareEnvironment(
                sidecar.TryGetValue("environment", out var ev) ? ev as Dictionary<string, object> : null,
                VisualCapture.EnvironmentInfo());
            var result = new Dictionary<string, object>
            {
                { "action", "check" },
                { "name", name },
                { "dir", relDir },
                { "baselinePath", png },
                { "capture", spec.ToDict() },
                { "maxMismatchPercent", maxMismatch },
                { "environmentWarnings", warnings },
                { "determinism", VisualCapture.Determinism(spec) },
            };
            if (minSsim.HasValue) result["minSsim"] = minSsim.Value;
            if (sidecar.TryGetValue("savedAt", out var savedAt)) result["baselineSavedAt"] = savedAt;

            if (actual.Width != baseline.Width || actual.Height != baseline.Height)
            {
                var sizeNote = $"capture is {actual.Width}x{actual.Height}, baseline is {baseline.Width}x{baseline.Height}";
                if (ToolRegistry.GetString(args, "resize", "error") != "fit")
                {
                    VisualCapture.WritePngFile(actualPath, actual.Pixels, actual.Width, actual.Height);
                    TryDelete(diffPath);
                    result["pass"] = false;
                    result["verdict"] = "size_mismatch";
                    result["reason"] = sizeNote + " — pass resize:\"fit\" to resample, or re-save the baseline.";
                    result["actualPath"] = actualPath;
                    return result;
                }
                warnings.Add("size differs (" + sizeNote + "); resampled to the baseline size");
                actual = Resample(actual, baseline.Width, baseline.Height);
            }

            var diff = VisualDiff.Compare(baseline.Pixels, actual.Pixels, baseline.Width, baseline.Height, options);
            var pass = diff.MismatchPercent <= maxMismatch && (!minSsim.HasValue || diff.Ssim >= minSsim.Value);
            foreach (var kv in VisualDiff.MetricsToDict(diff)) result[kv.Key] = kv.Value;
            result["pass"] = pass;
            result["verdict"] = pass ? "pass" : "fail";

            var style = ToolRegistry.GetString(args, "diffStyle", "overlay");
            var diffPx = RenderDiff(baseline, diff, style);
            var output = CaptureCore.ReadOutputOptions(args);
            if (!string.IsNullOrWhiteSpace(output.OutputPath))
                result["outputPath"] = CaptureCore.WritePng(VisualCapture.EncodePng(diffPx, diff.Width, diff.Height), output.OutputPath);

            if (pass)
            {
                TryDelete(actualPath);
                TryDelete(diffPath);
            }
            else
            {
                VisualCapture.WritePngFile(actualPath, actual.Pixels, actual.Width, actual.Height);
                VisualCapture.WritePngFile(diffPath, diffPx, diff.Width, diff.Height);
                result["actualPath"] = actualPath;
                result["diffPath"] = diffPath;
            }

            var inline = ToolRegistry.GetBool(args, "includeInlineImage", !pass);
            if (inline)
            {
                var maxRes = args.ContainsKey("maxResolution") ? output.MaxResolution : 1024;
                MergeImage(result, diffPx, diff.Width, diff.Height, new CaptureCore.OutputOptions { IncludeInline = true, MaxResolution = maxRes });
            }
            return result;
        }

        private static object BaselineList(string fullDir, string relDir)
        {
            var items = new List<object>();
            foreach (var name in VisualBaselineStore.ListNames(fullDir))
            {
                VisualBaselineStore.TryFile(fullDir, name, ".json", out var json, out _);
                VisualBaselineStore.TryFile(fullDir, name, ".png", out var png, out _);
                VisualBaselineStore.TryFile(fullDir, name, ".actual.png", out var actual, out _);
                var sc = json != null ? VisualBaselineStore.ReadSidecar(json) : null;
                var entry = new Dictionary<string, object> { { "name", name }, { "path", png }, { "hasImage", png != null && File.Exists(png) } };
                if (sc != null)
                {
                    if (sc.TryGetValue("savedAt", out var s)) entry["savedAt"] = s;
                    if (sc.TryGetValue("image", out var im)) entry["image"] = im;
                    if (sc.TryGetValue("capture", out var cap)) entry["capture"] = cap;
                    if (sc.TryGetValue("environment", out var env) && env is Dictionary<string, object> envd)
                    {
                        envd.TryGetValue("renderPipeline", out var rp);
                        envd.TryGetValue("unityVersion", out var uv);
                        entry["renderPipeline"] = rp;
                        entry["unityVersion"] = uv;
                    }
                }
                entry["lastCheckFailed"] = actual != null && File.Exists(actual);
                items.Add(entry);
            }
            return new Dictionary<string, object>
            {
                { "action", "list" },
                { "dir", relDir },
                { "fullDir", fullDir },
                { "count", items.Count },
                { "baselines", items },
            };
        }

        private static object BaselineDelete(Dictionary<string, object> args, string fullDir, string relDir)
        {
            if (!TryBaselineFiles(args, fullDir, out var name, out var png, out var json, out var actual, out var diffPath, out var error))
                return error;
            var files = new List<string>();
            foreach (var f in new[] { png, actual, diffPath }) if (File.Exists(f)) files.Add(f);
            // Never delete a same-named *.json that is not a baseline sidecar.
            if (File.Exists(json) && VisualBaselineStore.ReadSidecar(json) != null) files.Insert(Math.Min(1, files.Count), json);
            if (files.Count == 0)
                return ToolError.NotFound($"Baseline '{name}'", new[] { png }, "visual_baseline {action:\"list\"} shows what exists.");

            var gate = MutationGate.Check(args, "delete", $"permanently delete baseline '{name}' ({files.Count} file(s) in {relDir})", true,
                () => new Dictionary<string, object> { { "files", new List<object>(files) } });
            if (gate != null) return gate;

            foreach (var f in files) File.Delete(f);
            return new Dictionary<string, object>
            {
                { "action", "delete" },
                { "name", name },
                { "dir", relDir },
                { "deleted", new List<object>(files) },
            };
        }

        // ═══ capture_ab ═══════════════════════════════════════════════════

        [MCPTool("capture_ab", Description = "Render A/B. Temporary scene changes are restored.", Details = "A/B render to measure what an object contributes to the frame. Renders the camera offscreen twice and diffs the results. mode hide (default): with vs. without the target(s) — footprint = changed pixels (incl. shadows/reflections it casts), contribution = delta stats. mode isolate: only the target(s) visible vs. nothing visible — the object's bare silhouette, and the 'with' image shows it alone. Renderers are hidden via Renderer.forceRenderingOff (runtime-only, restored in finally; never SetActive, the scene is not dirtied); lights and UI are not toggled. Reports footprint {pixels, percent, bounds, boxes}, contribution, projectedBounds (where the renderer bounds land on screen) and visible:false when it projects on screen but changes nothing (occluded / background-coloured). noiseFloor:true renders the unchanged frame twice and reports the baseline noise so you can pick a threshold. output picks the image: diff (default in hide), with (default in isolate), without.", ReadOnly = true, Tags = new[] { "capture/visual" })]
        [MCPParam("target", JsonSchema = @"{""anyOf"":[{""type"":""string""},{""type"":""object""}]}", Description = "Object handle: '/Hierarchy/Path', name, instanceId, globalId, or {globalId|hierarchyPath|instanceId|name}.")]
        [MCPParam("targets", Type = "array", JsonSchema = TargetsSchema, Description = "Several object handles (combined with target).")]
        [MCPParam("mode", EnumValues = new[] { "hide", "isolate" }, Description = "hide (default): full frame vs. frame without the targets. isolate: only the targets vs. empty frame.")]
        [MCPParam("includeChildren", Type = "boolean", Description = "Also toggle renderers on the targets' children (default: true).")]
        [MCPParam("view", EnumValues = new[] { "scene", "game" }, Description = "Which view's camera to render when no camera is given (default: scene; game = Camera.main).")]
        [MCPParam("camera", JsonSchema = HandleSchema, Description = "Camera to render (handle). Overrides view.")]
        [MCPParam("width", Type = "number", Description = "Render width (default 1280, 1–4096).")]
        [MCPParam("height", Type = "number", Description = "Render height (default 720, 1–4096).")]
        [MCPParam("noiseFloor", Type = "boolean", Description = "Also render the unchanged frame twice and report the noise between them (default: false).")]
        [MCPParam("threshold", Type = "number", Description = "Per-channel tolerance 0–255 for counting a pixel as changed (default 3).")]
        [MCPParam("ignoreAntialiasing", Type = "boolean", Description = "Do not count anti-aliased edge pixels (default false).")]
        [MCPParam("maxBoxes", Type = "number", Description = "Maximum footprint boxes (default 8).")]
        [MCPParam("output", EnumValues = new[] { "diff", "with", "without" }, Description = "Image to return/write: diff overlay, the 'with' render (isolate: the object alone), or the 'without' render. Default: diff for hide, with for isolate.")]
        [MCPParam("diffStyle", EnumValues = new[] { "overlay", "heatmap" }, Description = "Style of the diff image (default overlay).")]
        [MCPParam("outputPath", Description = "Where to write the PNG (absolute or project-relative). When set, the inline image is omitted unless includeInlineImage:true.")]
        [MCPParam("includeInlineImage", Type = "boolean", Description = "When outputPath is set, ALSO return the image inline (default: false).")]
        [MCPParam("maxResolution", Type = "number", Description = "Cap on the longest edge of the INLINE image (default 0 = off).")]
        internal static object CaptureAB(Dictionary<string, object> args)
        {
            try
            {
                var mode = ToolRegistry.GetString(args, "mode", "hide");
                if (mode != "hide" && mode != "isolate") return ToolError.InvalidArgs($"mode must be hide or isolate (got '{mode}').");
                if (!CaptureSpec.TryParse(args, out var spec, out var specError)) return ToolError.InvalidArgs(specError);
                if (spec.IsScreen) return ToolError.InvalidArgs("capture_ab renders offscreen twice; source:\"screen\" is not supported.");
                if (!TryReadDiffOptions(args, null, out var options, out var optError)) return optError;
                var output = CaptureCore.ReadOutputOptions(args);
                var outputImage = ToolRegistry.GetString(args, "output", mode == "isolate" ? "with" : "diff");
                var style = ToolRegistry.GetString(args, "diffStyle", "overlay");
                var includeChildren = ToolRegistry.GetBool(args, "includeChildren", true);

                if (!TryResolveTargets(args, out var targets, out var targetError)) return targetError;

                var targetRenderers = new HashSet<Renderer>();
                var targetTerrains = new HashSet<Terrain>();
                foreach (var go in targets)
                {
                    foreach (var r in includeChildren ? go.GetComponentsInChildren<Renderer>(true) : go.GetComponents<Renderer>())
                        targetRenderers.Add(r);
                    foreach (var t in includeChildren ? go.GetComponentsInChildren<Terrain>(true) : go.GetComponents<Terrain>())
                        targetTerrains.Add(t);
                }
                if (targetRenderers.Count == 0 && targetTerrains.Count == 0)
                    return ToolError.InvalidArgs("The target(s) have no Renderer or Terrain" + (includeChildren ? "" : " (includeChildren is false)") + " — nothing to toggle.");

                var cam = VisualCapture.ResolveSpecCamera(spec, out var camError);
                if (cam == null) return camError;
                int w = spec.Width, h = spec.Height;
                var origin = "camera:" + cam.name;

                // Full frame (with warm-up) — also the 'with' image in hide mode.
                var full = VisualCapture.RenderToImage(cam, w, h, true, origin);

                Dictionary<string, object> noise = null;
                if (ToolRegistry.GetBool(args, "noiseFloor"))
                {
                    var again = VisualCapture.RenderToImage(cam, w, h, false, origin);
                    var nd = VisualDiff.Compare(full.Pixels, again.Pixels, w, h, new DiffOptions { Threshold = 0, MaxBoxes = 1 });
                    noise = new Dictionary<string, object>
                    {
                        { "differingPixels", nd.MismatchedPixels },
                        { "differingPercent", VisualDiff.Round(nd.MismatchPercent) },
                        { "maxDelta", nd.MaxDelta },
                        { "meanDelta", VisualDiff.Round(nd.MeanDelta) },
                        { "suggestedThreshold", Math.Max(options.Threshold, nd.MaxDelta) },
                        { "note", nd.MaxDelta == 0 ? "Renders are bit-identical: any threshold works." : $"Two renders of the unchanged frame differ by up to {nd.MaxDelta}/255 per channel — use threshold >= {nd.MaxDelta} to ignore that noise." },
                    };
                }

                VisualImage with, without;
                int toggled;
                using (var scope = new VisualCapture.HideScope())
                {
                    if (mode == "hide")
                    {
                        with = full;
                        foreach (var r in targetRenderers) scope.Hide(r);
                        foreach (var t in targetTerrains) scope.Hide(t);
                        toggled = scope.HiddenRenderers + scope.HiddenTerrains;
                        without = VisualCapture.RenderToImage(cam, w, h, false, origin + " without targets");
                    }
                    else
                    {
                        foreach (var r in VisualCapture.SceneRenderers()) if (!targetRenderers.Contains(r)) scope.Hide(r);
                        foreach (var t in VisualCapture.SceneTerrains()) if (!targetTerrains.Contains(t)) scope.Hide(t);
                        toggled = scope.HiddenRenderers + scope.HiddenTerrains;
                        with = VisualCapture.RenderToImage(cam, w, h, false, origin + " targets only");
                        foreach (var r in targetRenderers) scope.Hide(r);
                        foreach (var t in targetTerrains) scope.Hide(t);
                        without = VisualCapture.RenderToImage(cam, w, h, false, origin + " nothing");
                    }
                }

                var diff = VisualDiff.Compare(with.Pixels, without.Pixels, w, h, options);

                double footprintDelta = 0;
                for (var i = 0; i < diff.Kind.Length; i++)
                    if (diff.Kind[i] == DiffResult.KindMismatch) footprintDelta += diff.Delta[i];

                var boxes = new List<object>();
                foreach (var b in diff.Boxes) boxes.Add(b.ToDict());

                Bounds? worldBounds = null;
                foreach (var r in targetRenderers)
                {
                    if (r == null || !r.enabled || !r.gameObject.activeInHierarchy) continue;
                    if (worldBounds == null) worldBounds = r.bounds;
                    else { var wb = worldBounds.Value; wb.Encapsulate(r.bounds); worldBounds = wb; }
                }
                PixelRect? projected = null;
                var onScreen = false;
                if (worldBounds.HasValue) projected = VisualCapture.ProjectBounds(cam, worldBounds.Value, w, h, out onScreen);

                var result = new Dictionary<string, object>
                {
                    { "mode", mode },
                    { "camera", VisualCapture.DescribeCamera(cam) },
                    { "renderWidth", w },
                    { "renderHeight", h },
                    { "targets", DescribeTargets(targets) },
                    { "targetRenderers", targetRenderers.Count },
                    { "renderersToggled", toggled },
                    { "visible", diff.MismatchedPixels > 0 },
                    { "footprint", new Dictionary<string, object>
                        {
                            { "pixels", diff.MismatchedPixels },
                            { "percent", VisualDiff.Round(diff.MismatchPercent) },
                            { "bounds", diff.Bounds.HasValue ? diff.Bounds.Value.ToDict() : null },
                            { "boxes", boxes },
                        } },
                    { "contribution", new Dictionary<string, object>
                        {
                            { "maxDelta", diff.MaxDelta },
                            { "meanDeltaInFootprint", diff.MismatchedPixels > 0 ? VisualDiff.Round(footprintDelta / diff.MismatchedPixels) : 0.0 },
                            { "meanDeltaOverFrame", VisualDiff.Round(diff.MeanDelta) },
                            { "psnr", VisualDiff.Round(diff.Psnr, 2) },
                            { "ssim", VisualDiff.Round(diff.Ssim, 5) },
                        } },
                    { "threshold", diff.Threshold },
                    { "restored", true },
                };
                if (diff.AntialiasedPixels > 0) result["antialiasedPixels"] = diff.AntialiasedPixels;
                if (projected.HasValue)
                {
                    var pd = projected.Value.ToDict();
                    pd["onScreen"] = onScreen;
                    result["projectedBounds"] = pd;
                }
                else result["projectedBounds"] = null;
                if (noise != null) result["noiseFloor"] = noise;
                if (diff.MismatchedPixels == 0)
                    result["note"] = onScreen
                        ? "The target projects on screen but changes no pixel above threshold: it is occluded, culled by the camera's culling mask, or indistinguishable from what is behind it."
                        : "The target is outside the camera's view.";
                else if (mode == "hide")
                    result["note"] = "Footprint includes indirect effects (shadows/reflections the target casts); mode isolate gives the bare silhouette.";

                Color32[] imgPx;
                switch (outputImage)
                {
                    case "with": imgPx = with.Pixels; break;
                    case "without": imgPx = without.Pixels; break;
                    default: imgPx = RenderDiff(with, diff, style); outputImage = "diff"; break;
                }
                result["output"] = outputImage;
                MergeImage(result, imgPx, w, h, output);
                return result;
            }
            catch (Exception ex)
            {
                return ToolError.Make(ToolErrorCodes.ToolError, "capture_ab failed: " + ex.Message);
            }
        }

        // ═══ capture_buffers ══════════════════════════════════════════════

        [MCPTool("capture_buffers", Description = "Render buffers. Capture depth, normals or color offscreen.", Details = "Render geometry buffers for a camera offscreen (best effort, any pipeline): depth (linear eye depth + numeric min/max/mean/center), normals, color. No scene, material or pipeline-asset changes. Mesh, skinned and terrain renderers are drawn; particles, sprites and VFX are skipped and listed. A buffer that cannot be produced reports NOT_SUPPORTED instead of failing the call. Inline the buffers come as one strip; with outputPath each is written as its own file. " + "Render geometry buffers for a camera offscreen (best effort, any pipeline): depth (linear eye depth, near = bright / far = dark / empty = black, plus numeric minDepth/maxDepth/meanDepth/centerDepth in world units), normals (view-space by default, RGB = n*0.5+0.5, facing the camera), color (the normal render). Drawn with a shipped shader via a command buffer — no scene, material or pipeline-asset changes. MeshRenderer/SkinnedMeshRenderer and Terrain heightmaps are drawn (drawnRenderers / drawnTerrains); particles, sprites, VFX and terrain trees/details are skipped and listed in skippedRenderers (count per type) + skippedReasons; terrain holes, material vertex animation and alpha clipping are not reproduced. motion is reported NOT_SUPPORTED (an offscreen single-frame render has no motion history). Each buffer gets its own entry; one that cannot be produced reports code NOT_SUPPORTED instead of failing the call. Images: with outputPath 'dir/name.png' each buffer is written as dir/name.<buffer>.png (rawDepth:true also writes name.depth.exr with float eye depth); inline, the buffers come as one left-to-right strip (described by the layout field).", ReadOnly = true, Tags = new[] { "capture/visual" })]
        [MCPParam("buffers", Type = "array", JsonSchema = BuffersSchema, Description = "Buffers to produce (default [\"depth\",\"normals\"]): color, depth, normals, motion.")]
        [MCPParam("view", EnumValues = new[] { "scene", "game" }, Description = "Which view's camera to render when no camera is given (default: scene; game = Camera.main).")]
        [MCPParam("camera", JsonSchema = HandleSchema, Description = "Camera to render (handle). Overrides view.")]
        [MCPParam("width", Type = "number", Description = "Render width (default 1280, 1–4096).")]
        [MCPParam("height", Type = "number", Description = "Render height (default 720, 1–4096).")]
        [MCPParam("normalSpace", EnumValues = new[] { "view", "world" }, Description = "Space of the normals buffer (default: view).")]
        [MCPParam("rawDepth", Type = "boolean", Description = "With outputPath, also write <base>.depth.exr (32-bit float linear eye depth, 0 = empty).")]
        [MCPParam("outputPath", Description = "Base path for the per-buffer PNGs (absolute or project-relative): 'Captures/frame.png' → Captures/frame.depth.png, … When set, the inline strip is omitted unless includeInlineImage:true.")]
        [MCPParam("includeInlineImage", Type = "boolean", Description = "When outputPath is set, ALSO return the inline strip (default: false).")]
        [MCPParam("maxResolution", Type = "number", Description = "Cap on the longest edge of the INLINE strip (default 0 = off).")]
        internal static object CaptureBuffers(Dictionary<string, object> args)
        {
            try
            {
                var buffers = new List<string>();
                if (args.TryGetValue("buffers", out var rawBuffers) && rawBuffers != null)
                {
                    var list = rawBuffers as List<object>;
                    if (list == null) return ToolError.InvalidArgs("buffers must be an array of \"color\", \"depth\", \"normals\", \"motion\".");
                    foreach (var o in list)
                    {
                        var s = o?.ToString().Trim().ToLowerInvariant();
                        if (s != "color" && s != "depth" && s != "normals" && s != "motion")
                            return ToolError.InvalidArgs($"Unknown buffer '{o}'. Use color, depth, normals or motion.");
                        if (!buffers.Contains(s)) buffers.Add(s);
                    }
                }
                if (buffers.Count == 0) { buffers.Add("depth"); buffers.Add("normals"); }

                if (!CaptureSpec.TryParse(args, out var spec, out var specError)) return ToolError.InvalidArgs(specError);
                if (spec.IsScreen) return ToolError.InvalidArgs("capture_buffers renders offscreen; source:\"screen\" is not supported.");
                var cam = VisualCapture.ResolveSpecCamera(spec, out var camError);
                if (cam == null) return camError;
                int w = spec.Width, h = spec.Height;
                var normalSpace = ToolRegistry.GetString(args, "normalSpace", "view");
                var output = CaptureCore.ReadOutputOptions(args);
                var basePath = string.IsNullOrWhiteSpace(output.OutputPath) ? null : StripPng(CaptureCore.ResolveOutputPath(output.OutputPath));
                var rawDepth = ToolRegistry.GetBool(args, "rawDepth");

                Shader shader = null;
                string shaderWhy = null;
                if (buffers.Contains("depth") || buffers.Contains("normals")) shader = RenderBufferCapture.LoadShader(out shaderWhy);

                var entries = new List<object>();
                var stripImages = new List<Color32[]>();
                var stripWidths = new List<int>();
                var stripHeights = new List<int>();
                var layout = new List<string>();

                foreach (var buf in buffers)
                {
                    var entry = new Dictionary<string, object> { { "buffer", buf } };
                    entries.Add(entry);
                    try
                    {
                        Color32[] viz = null;
                        switch (buf)
                        {
                            case "color":
                                viz = VisualCapture.RenderToImage(cam, w, h, true, "camera:" + cam.name).Pixels;
                                break;
                            case "motion":
                                MarkNotSupported(entry, "Motion vectors need consecutive rendered frames and the pipeline's per-object history; an offscreen single-frame render has none.",
                                    "Compare two captures (visual_compare) taken a frame apart instead.");
                                continue;
                            default:
                                if (shader == null)
                                {
                                    MarkNotSupported(entry, $"{buf} buffer unavailable: {shaderWhy}.", null);
                                    continue;
                                }
                                var mode = buf == "depth" ? RenderBufferCapture.ModeDepth
                                    : normalSpace == "world" ? RenderBufferCapture.ModeWorldNormals : RenderBufferCapture.ModeViewNormals;
                                var gb = RenderBufferCapture.Render(cam, shader, w, h, mode);
                                viz = gb.Viz;
                                entry["coveragePercent"] = VisualDiff.Round(gb.CoveredPixels * 100.0 / ((long)w * h));
                                entry["drawnRenderers"] = gb.DrawnRenderers;
                                entry["drawnTerrains"] = gb.DrawnTerrains;
                                if (gb.Skipped.Count > 0)
                                {
                                    var skipped = new Dictionary<string, object>();
                                    foreach (var kv in gb.Skipped) skipped[kv.Key] = kv.Value;
                                    entry["skippedRenderers"] = skipped;
                                    var reasons = new Dictionary<string, object>();
                                    foreach (var kv in gb.SkippedReasons) reasons[kv.Key] = kv.Value;
                                    entry["skippedReasons"] = reasons;
                                }
                                foreach (var kv in gb.Stats) entry[kv.Key] = kv.Value;
                                if (buf == "depth")
                                {
                                    entry["units"] = "world units along the camera's forward axis";
                                    entry["near"] = cam.nearClipPlane;
                                    entry["far"] = cam.farClipPlane;
                                    if (rawDepth && basePath != null && gb.Depth != null)
                                    {
                                        var exr = basePath + ".depth.exr";
                                        var dir = Path.GetDirectoryName(exr);
                                        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                                        File.WriteAllBytes(exr, RenderBufferCapture.EncodeDepthExr(gb.Depth, w, h));
                                        entry["rawDepthPath"] = exr;
                                    }
                                }
                                else entry["space"] = normalSpace;
                                break;
                        }

                        entry["status"] = "ok";
                        if (basePath != null)
                        {
                            var file = basePath + "." + buf + ".png";
                            VisualCapture.WritePngFile(file, viz, w, h);
                            entry["savedTo"] = file;
                        }
                        stripImages.Add(viz);
                        stripWidths.Add(w);
                        stripHeights.Add(h);
                        layout.Add(buf);
                    }
                    catch (Exception ex)
                    {
                        entry["status"] = "error";
                        entry["code"] = ToolErrorCodes.ToolError;
                        entry["error"] = ex.Message;
                    }
                }

                var result = new Dictionary<string, object>
                {
                    { "camera", VisualCapture.DescribeCamera(cam) },
                    { "renderWidth", w },
                    { "renderHeight", h },
                    { "renderPipeline", VisualCapture.RenderPipelineName() },
                    { "buffers", entries },
                    { "produced", layout.Count },
                };
                if (layout.Count > 0)
                {
                    result["layout"] = "left to right: " + string.Join(", ", layout);
                    var wantInline = basePath == null || output.IncludeInline;
                    if (wantInline)
                    {
                        var strip = VisualDiff.ConcatHorizontal(stripImages, stripWidths, stripHeights, out var sw, out var sh);
                        var enc = VisualCapture.EncodeImage(strip, sw, sh, null, true, output.MaxResolution);
                        foreach (var key in new[] { "format", "image", "encoding", "inlineWidth", "inlineHeight" })
                            if (enc.TryGetValue(key, out var v)) result[key] = v;
                        result["stripWidth"] = sw;
                        result["stripHeight"] = sh;
                    }
                }
                return result;
            }
            catch (Exception ex)
            {
                return ToolError.Make(ToolErrorCodes.ToolError, "capture_buffers failed: " + ex.Message);
            }
        }

        // ═══ Shared helpers ═══════════════════════════════════════════════

        private static void MarkNotSupported(Dictionary<string, object> entry, string message, string suggestion)
        {
            entry["status"] = "not_supported";
            entry["code"] = ToolErrorCodes.NotSupported;
            entry["error"] = message;
            if (suggestion != null) entry["suggestion"] = suggestion;
        }

        private static string StripPng(string path)
        {
            if (path == null) return null;
            return path.EndsWith(".png", StringComparison.OrdinalIgnoreCase) ? path.Substring(0, path.Length - 4) : path;
        }

        /// <summary>a/b source: path string, {path}, or a capture spec.</summary>
        internal static VisualImage ResolveImageSource(object raw, string label, out Dictionary<string, object> error)
        {
            error = null;
            if (raw == null)
            {
                error = ToolError.InvalidArgs($"'{label}' is required: a PNG/JPG path or a capture spec object.");
                return null;
            }
            if (raw is string path)
            {
                var img = VisualCapture.LoadImage(path, out error);
                return img;
            }
            if (raw is Dictionary<string, object> d)
            {
                var p = ToolRegistry.GetString(d, "path", null);
                if (!string.IsNullOrWhiteSpace(p)) return VisualCapture.LoadImage(p, out error);
                if (!CaptureSpec.TryParse(d, out var spec, out var specError))
                {
                    error = ToolError.InvalidArgs($"'{label}': {specError}");
                    return null;
                }
                return VisualCapture.Capture(spec, out error);
            }
            error = ToolError.InvalidArgs($"'{label}' must be a path string or an object ({{path}} or a capture spec).");
            return null;
        }

        private static Dictionary<string, object> DescribeImage(VisualImage img) => new Dictionary<string, object>
        {
            { "origin", img.Origin },
            { "width", img.Width },
            { "height", img.Height },
        };

        private static VisualImage Resample(VisualImage img, int w, int h) => new VisualImage
        {
            Pixels = VisualDiff.ResizeBilinear(img.Pixels, img.Width, img.Height, w, h),
            Width = w,
            Height = h,
            Origin = img.Origin + $" (resampled from {img.Width}x{img.Height})",
        };

        private static Color32[] RenderDiff(VisualImage baseImage, DiffResult diff, string style) =>
            style == "heatmap" ? VisualDiff.RenderHeatmap(diff) : VisualDiff.RenderOverlay(baseImage.Pixels, diff);

        /// <summary>Encode pixels like camera_capture and merge the image keys (format, width, height, savedTo, image, encoding, inline*) into result.</summary>
        private static void MergeImage(Dictionary<string, object> result, Color32[] px, int w, int h, CaptureCore.OutputOptions output)
        {
            var enc = VisualCapture.EncodeImage(px, w, h, output.OutputPath, output.IncludeInline, output.MaxResolution);
            foreach (var kv in enc) result[kv.Key] = kv.Value;
        }

        private static bool HasValue(Dictionary<string, object> args, Dictionary<string, object> defaults, string key) =>
            (args.TryGetValue(key, out var v) && v != null) || (defaults != null && defaults.TryGetValue(key, out var dv) && dv != null);

        private static double ReadDouble(Dictionary<string, object> args, Dictionary<string, object> defaults, string key, double fallback)
        {
            var src = args.TryGetValue(key, out var v) && v != null ? args : defaults;
            if (src == null || !src.TryGetValue(key, out var raw) || raw == null) return fallback;
            return double.TryParse(Convert.ToString(raw, System.Globalization.CultureInfo.InvariantCulture), System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var d) ? d : fallback;
        }

        /// <summary>threshold / ignoreRegions / ignoreAntialiasing / compareAlpha / maxBoxes / clusterGap, args first, then stored defaults.</summary>
        internal static bool TryReadDiffOptions(Dictionary<string, object> args, Dictionary<string, object> defaults, out DiffOptions options, out Dictionary<string, object> error)
        {
            options = new DiffOptions();
            error = null;
            Dictionary<string, object> Src(string key) =>
                args != null && args.TryGetValue(key, out var v) && v != null ? args
                : defaults != null && defaults.TryGetValue(key, out var dv) && dv != null ? defaults : null;

            var s = Src("threshold");
            if (s != null)
            {
                var t = ToolRegistry.GetFloat(s, "threshold", VisualDiff.DefaultThreshold);
                if (t < 0 || t > 255) { error = ToolError.InvalidArgs($"threshold must be 0–255 (got {t})."); return false; }
                options.Threshold = (int)Math.Round(t);
            }
            s = Src("ignoreAntialiasing");
            if (s != null) options.IgnoreAntialiasing = ToolRegistry.GetBool(s, "ignoreAntialiasing");
            s = Src("compareAlpha");
            if (s != null) options.CompareAlpha = ToolRegistry.GetBool(s, "compareAlpha");
            s = Src("maxBoxes");
            if (s != null) options.MaxBoxes = Math.Max(1, Math.Min(64, ToolRegistry.GetInt(s, "maxBoxes", VisualDiff.DefaultMaxBoxes)));
            s = Src("clusterGap");
            if (s != null) options.ClusterGap = Math.Max(0, ToolRegistry.GetInt(s, "clusterGap", 0));
            s = Src("ignoreRegions");
            if (s != null)
            {
                if (!(s["ignoreRegions"] is List<object> list))
                {
                    error = ToolError.InvalidArgs("ignoreRegions must be an array of {x, y, width, height}.");
                    return false;
                }
                foreach (var item in list)
                {
                    if (!TryParseRect(item, out var rect))
                    {
                        error = ToolError.InvalidArgs("ignoreRegions entries must be {x, y, width, height} (or [x, y, width, height]) with positive width/height.");
                        return false;
                    }
                    options.IgnoreRegions.Add(rect);
                }
            }
            return true;
        }

        internal static bool TryParseRect(object raw, out PixelRect rect)
        {
            rect = default;
            object rx, ry, rw, rh;
            if (raw is Dictionary<string, object> d)
            {
                if (!d.TryGetValue("x", out rx) || !d.TryGetValue("y", out ry) || !d.TryGetValue("width", out rw) || !d.TryGetValue("height", out rh)) return false;
            }
            else if (raw is List<object> l && l.Count == 4)
            {
                rx = l[0]; ry = l[1]; rw = l[2]; rh = l[3];
            }
            else return false;
            if (!TryNumber(rx, out var x) || !TryNumber(ry, out var y) || !TryNumber(rw, out var w) || !TryNumber(rh, out var h)) return false;
            if (!(w > 0) || !(h > 0)) return false;
            // Clamp the EDGES (computed in double), not each field: a region from
            // -1e12 spanning 1e15 still covers the image, while one far off-image
            // becomes empty (ignored) — never wrapped, never an error.
            var x0 = ClampEdge(x);
            var y0 = ClampEdge(y);
            var x1 = ClampEdge(x + w);
            var y1 = ClampEdge(y + h);
            rect = new PixelRect(x0, y0, Math.Max(0, x1 - x0), Math.Max(0, y1 - y0));
            return true;
        }

        /// <summary>Region edges are clamped to ±2^29: far beyond any image (≤ 4096 px), and the difference of two edges (≤ 2^30) never overflows int.</summary>
        internal const int RegionEdgeLimit = 1 << 29;

        private static int ClampEdge(double v)
        {
            if (double.IsNaN(v)) return 0;
            v = Math.Round(v);
            return v >= RegionEdgeLimit ? RegionEdgeLimit : v <= -RegionEdgeLimit ? -RegionEdgeLimit : (int)v;
        }

        /// <summary>Pure: a JSON number (or numeric string) → double. NaN / non-numbers fail; ±Infinity is kept (clamped later).</summary>
        internal static bool TryNumber(object raw, out double d)
        {
            d = 0;
            if (raw == null) return false;
            switch (raw)
            {
                case double dd: d = dd; break;
                case float ff: d = ff; break;
                case long ll: d = ll; break;
                case int ii: d = ii; break;
                default:
                    if (!double.TryParse(Convert.ToString(raw, System.Globalization.CultureInfo.InvariantCulture), System.Globalization.NumberStyles.Float,
                            System.Globalization.CultureInfo.InvariantCulture, out d)) return false;
                    break;
            }
            return !double.IsNaN(d);
        }

        private static bool TryResolveTargets(Dictionary<string, object> args, out List<GameObject> targets, out Dictionary<string, object> error)
        {
            targets = new List<GameObject>();
            error = null;
            var raws = new List<object>();
            if (args.TryGetValue("target", out var t) && t != null) raws.Add(t);
            if (args.TryGetValue("targets", out var ts) && ts is List<object> tl) raws.AddRange(tl);
            if (raws.Count == 0)
            {
                error = ToolError.InvalidArgs("Pass target (an object handle) or targets (an array of handles).");
                return false;
            }
            var missing = new List<string>();
            foreach (var raw in raws)
            {
                var handle = ObjectRefResolver.ParseHandle(raw);
                var obj = handle.IsEmpty ? null : ObjectRefResolver.Resolve(handle, out _);
                var go = obj as GameObject ?? (obj as Component)?.gameObject;
                if (go == null || !go.scene.IsValid()) { missing.Add(handle.ToString()); continue; }
                if (!targets.Contains(go)) targets.Add(go);
            }
            if (missing.Count > 0)
            {
                error = ToolError.NotFound("Target GameObject", missing, "Use a '/Hierarchy/Path', name, instanceId or globalId of a scene object (find_scene_objects lists them).");
                return false;
            }
            return true;
        }

        private static List<object> DescribeTargets(List<GameObject> targets)
        {
            var list = new List<object>();
            foreach (var go in targets)
            {
                var d = new Dictionary<string, object> { { "name", go.name }, { "hierarchyPath", ObjectRefResolver.HierarchyPath(go) } };
                list.Add(d);
            }
            return list;
        }

        private static void TryDelete(string path)
        {
            try { if (!string.IsNullOrEmpty(path) && File.Exists(path)) File.Delete(path); }
            catch (Exception ex) { Debug.LogWarning($"[UnityMCP] could not delete {path}: {ex.Message}"); }
        }
    }
}

#endif
