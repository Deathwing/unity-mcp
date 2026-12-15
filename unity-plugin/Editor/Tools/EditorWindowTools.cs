// EditorWindowTools — capture_editor_window: PNG of any open EditorWindow
// without focusing it (see EditorWindowCapture for the mechanics).

#if UNITY_EDITOR

using System;
using System.Collections.Generic;
using System.Linq;

using UnityEditor;

using UnityEngine;

namespace UnityMCP
{
    internal static class EditorWindowTools
    {
        [MCPTool("capture_editor_window", Description = "Capture an open Editor window. Supports background capture.", Details = "Capture any open Editor window (Inspector, Console, Hierarchy, Scene, Animator, custom tool windows …) as PNG from its GUI back buffer, even while Unity is in the background; never focuses or raises anything. list:true returns the open windows. `window` takes a type name or a tab title (did-you-mean on a miss). Output like camera_capture. " + "list:true returns the open windows {type, title, docked, floating, visible, rect}. `window` takes a type name ('InspectorWindow', 'UnityEditor.ConsoleWindow') or a title ('Inspector', 'Console', 'Hierarchy'); unknown names answer with did-you-mean. A docked tab hidden behind a sibling tab is shown for the capture and switched back right after (revealTab:false refuses instead). method:auto (default) reads the view's back buffer (internal GUIView.GrabPixels) and on Windows falls back to Win32 PrintWindow of the editor window when that yields nothing. Output like camera_capture: inline PNG without outputPath; with outputPath the file is written and returned inline only with includeInlineImage:true; maxResolution caps the inline copy.", ReadOnly = true, Tags = new[] { "capture" })]
        [MCPParam("window", Description = "Type name (short or full, e.g. 'InspectorWindow', 'MyCompany.MyToolWindow') or tab title ('Inspector', 'Console', 'Game'); case-insensitive: exact type, exact title, name without 'Window', then substring.")]
        [MCPParam("list", Type = "boolean", Description = "Return the open windows instead of capturing: type, fullType, title, docked, floating, visible (the shown tab of its dock area), focused, rect (screen points).")]
        [MCPParam("index", Type = "number", Description = "Which window when several match (e.g. two Inspectors), 0-based in list order (default 0; visible tabs first).")]
        [MCPParam("includeTab", Type = "boolean", Description = "Capture the whole dock area including its tab strip instead of just the window content (default false).")]
        [MCPParam("revealTab", Type = "boolean", Description = "When the window is a hidden tab, temporarily make it the shown tab for the capture and switch back afterwards (default true). This is an in-editor tab switch, never an OS focus change.")]
        [MCPParam("method", EnumValues = new[] { "auto", "grab", "os" }, Description = "auto (default): back-buffer grab, then PrintWindow if the grab fails or is blank. grab: back buffer only. os: Win32 PrintWindow of the editor window only (Windows; not for minimized windows).")]
        [MCPParam("outputPath", Description = "Where to write the PNG. Absolute, or relative to the project root (parent of Assets/). Parent folders are created. When set, the inline image is omitted unless includeInlineImage:true.")]
        [MCPParam("includeInlineImage", Type = "boolean", Description = "When outputPath is set, ALSO return the image inline (default: false). Without outputPath the image is always inline.")]
        [MCPParam("maxResolution", Type = "number", Description = "Cap on the longest edge of the INLINE image in pixels, aspect preserved (default: 0 = off). The file at outputPath keeps the full resolution.")]
        internal static object CaptureEditorWindow(Dictionary<string, object> args)
        {
            var windows = EditorWindowCapture.OpenWindows();
            // Visible tabs first so index 0 prefers what the user sees.
            windows = windows.OrderByDescending(w => (bool)EditorWindowCapture.Describe(w)["visible"]).ToList();

            if (ToolRegistry.GetBool(args, "list"))
            {
                var rows = windows.Select(w => (object)EditorWindowCapture.Describe(w)).ToList();
                return new Dictionary<string, object>
                {
                    { "windows", rows },
                    { "count", rows.Count },
                    { "pixelsPerPoint", EditorGUIUtility.pixelsPerPoint },
                    { "note", "Capture one with capture_editor_window {window:'<title or type>'}. visible:false tabs are revealed for the capture and switched back." },
                };
            }

            var query = ToolRegistry.GetString(args, "window", "").Trim();
            if (query.Length == 0)
                return ToolError.InvalidArgs("`window` is required (or pass list:true).", null,
                    "Open windows: " + string.Join(", ", windows.Select(w => EditorWindowCapture.ToCandidate(w).Title).Distinct().Take(20)));

            var candidates = windows.Select(EditorWindowCapture.ToCandidate).ToList();
            var matches = EditorWindowCapture.Match(candidates, query, out var tier);
            if (matches.Count == 0)
            {
                var names = candidates.Select(c => c.Title).Concat(candidates.Select(c => c.Type)).Where(n => !string.IsNullOrEmpty(n)).Distinct().ToList();
                var didYouMean = StringSuggest.Closest(query, names);
                var error = ToolError.NotFound($"Editor window '{query}'", null,
                    (didYouMean != null ? $"Did you mean '{didYouMean}'? " : "") + "capture_editor_window {list:true} lists the open windows; open a window first (e.g. execute_menu_item 'Window/General/Console').");
                if (didYouMean != null) error["didYouMean"] = didYouMean;
                error["available"] = candidates.Select(c => (object)(c.Title + " (" + c.Type + ")")).Distinct().Take(40).ToList();
                return error;
            }

            var index = ToolRegistry.GetInt(args, "index", 0);
            if (index < 0 || index >= matches.Count)
                return ToolError.InvalidArgs($"`index` {index} is out of range: '{query}' matches {matches.Count} window(s).", null,
                    "Use an index from 0 to " + (matches.Count - 1) + ", or list:true to see them.");

            var window = windows[matches[index]];
            var output = CaptureCore.ReadOutputOptions(args);
            var request = new EditorWindowCapture.CaptureRequest
            {
                IncludeTab = ToolRegistry.GetBool(args, "includeTab"),
                RevealTab = ToolRegistry.GetBool(args, "revealTab", true),
                Method = ToolRegistry.GetString(args, "method", "auto"),
            };
#if !UNITY_EDITOR_WIN
            if (string.Equals(request.Method, "os", StringComparison.OrdinalIgnoreCase))
                return ToolError.NotSupported("method:'os' (Win32 PrintWindow) is Windows-only.", "Use method:'auto' or 'grab'.");
#endif

            EditorWindowCapture.CaptureResult capture = null;
            try
            {
                capture = EditorWindowCapture.Capture(window, request);
                if (capture.Error != null)
                    return CaptureCore.Error(capture.ErrorCode ?? ToolErrorCodes.ToolError, capture.Error,
                        Application.isBatchMode ? "Batch-mode editors have no window back buffers; capture from an interactive editor." : null);

                var result = CaptureCore.EncodeResult(capture.Texture, output.OutputPath, output.IncludeInline, output.MaxResolution);
                result["window"] = EditorWindowCapture.Describe(window);
                result["method"] = capture.Method;
                if (matches.Count > 1) result["matches"] = matches.Count;
                if (tier == "contains") result["matchedBy"] = "substring";
                if (capture.RevealedTab) result["revealedTab"] = true;
                if (capture.Blank)
                    result["warning"] = "The capture is a single colour — the window may be empty, minimized or not yet rendered" +
                                        (capture.Notes.Count > 0 ? " (" + string.Join("; ", capture.Notes) + ")" : "") + ".";
                return result;
            }
            catch (Exception ex)
            {
                return CaptureCore.Error(ToolErrorCodes.ToolError, ex.Message);
            }
            finally
            {
                if (capture?.Texture != null) UnityEngine.Object.DestroyImmediate(capture.Texture);
            }
        }
    }
}

#endif
