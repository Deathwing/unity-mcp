// EditorWindowCapture — PNG capture of any open EditorWindow (Inspector,
// Console, Hierarchy, Project, Animator, custom tools, …) without focusing
// anything, for the capture_editor_window tool.
//
//   grab (preferred): the window's host GUIView is repainted immediately and
//       its back buffer read with the internal GUIView.GrabPixels(RenderTexture,
//       Rect) — the call Unity's own InternalEditorUtility.CaptureEditorWindow
//       makes (that wrapper refuses unless the window has focus; we call the
//       grab directly). The view renders into its own swap chain, so this
//       works while Unity is in the background or covered by other apps.
//   os (Windows fallback): Win32 PrintWindow(PW_CLIENTONLY |
//       PW_RENDERFULLCONTENT) of the view's own top-level container window
//       (matched by process + container rect + title, never by "whatever
//       window covers the view"), cropped to the view. Also focus-free; fails
//       (black) only for minimized windows.
//
// A docked tab that is hidden behind a sibling tab has no pixels, so it is
// made the selected tab for the grab and switched back right after (DockArea
// .selected — an in-editor tab switch, not an OS focus change).
//
// Never calls SetForegroundWindow / EditorWindow.Focus: this project never
// steals focus. Rects: GUI points; pixel sizes = points × pixelsPerPoint.

#if UNITY_EDITOR

using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

using UnityEditor;

using UnityEngine;

namespace UnityMCP
{
    internal static class EditorWindowCapture
    {
        private const BindingFlags AnyInstance = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
        private const BindingFlags AnyStatic = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;

        private static readonly Assembly EditorAssembly = typeof(EditorWindow).Assembly;
        private static readonly Type GuiViewType = EditorAssembly.GetType("UnityEditor.GUIView");
        private static readonly Type ViewType = EditorAssembly.GetType("UnityEditor.View");
        private static readonly Type HostViewType = EditorAssembly.GetType("UnityEditor.HostView");
        private static readonly Type DockAreaType = EditorAssembly.GetType("UnityEditor.DockArea");
        private static readonly Type ContainerWindowType = EditorAssembly.GetType("UnityEditor.ContainerWindow");
        private static readonly FieldInfo ParentField = typeof(EditorWindow).GetField("m_Parent", AnyInstance);

        // ─── Pure helpers (unit-tested) ──────────────────────────────────

        /// <summary>Identity of an open window for matching.</summary>
        internal struct Candidate
        {
            public string Type;
            public string FullType;
            public string Title;
        }

        /// <summary>
        /// Indices of the candidates matching <paramref name="query"/>, best tier only:
        /// exact full type name → exact short type name → exact title →
        /// type/title without a "Window" suffix → unique-ish substring of title or type.
        /// All comparisons are case-insensitive. Empty when nothing matches.
        /// </summary>
        internal static List<int> Match(IList<Candidate> candidates, string query, out string tier)
        {
            tier = null;
            var result = new List<int>();
            if (candidates == null || string.IsNullOrWhiteSpace(query)) return result;
            var q = query.Trim();
            var qBare = StripWindowSuffix(q);

            var tiers = new (string name, Func<Candidate, bool> test)[]
            {
                ("fullType", c => Eq(c.FullType, q)),
                ("type", c => Eq(c.Type, q)),
                ("title", c => Eq((c.Title ?? "").Trim(), q)),
                ("bareName", c => Eq(StripWindowSuffix(c.Type), qBare) || Eq(StripWindowSuffix((c.Title ?? "").Trim()), qBare)),
                ("contains", c => q.Length >= 3 && (Contains(c.Title, q) || Contains(c.Type, q))),
            };
            foreach (var (name, test) in tiers)
            {
                for (var i = 0; i < candidates.Count; i++)
                    if (test(candidates[i])) result.Add(i);
                if (result.Count > 0)
                {
                    tier = name;
                    return result;
                }
            }
            return result;
        }

        private static bool Eq(string a, string b) => string.Equals(a ?? "", b ?? "", StringComparison.OrdinalIgnoreCase);

        private static bool Contains(string hay, string needle) =>
            !string.IsNullOrEmpty(hay) && hay.IndexOf(needle, StringComparison.OrdinalIgnoreCase) >= 0;

        internal static string StripWindowSuffix(string s)
        {
            if (string.IsNullOrEmpty(s)) return s ?? "";
            s = s.Trim();
            return s.Length > 6 && s.EndsWith("Window", StringComparison.OrdinalIgnoreCase) ? s.Substring(0, s.Length - 6).TrimEnd() : s;
        }

        /// <summary>
        /// The capture rect inside a host view, in GUI points with a bottom-left
        /// origin (what GUIView.GrabPixels expects). The tab strip sits above the
        /// window content, so the content is the bottom-left contentW × contentH
        /// of the view; includeTab captures the whole view.
        /// </summary>
        internal static Rect GrabRect(float viewW, float viewH, float contentW, float contentH, bool includeTab)
        {
            if (includeTab || contentW <= 0 || contentH <= 0) return new Rect(0, 0, Mathf.Max(1, viewW), Mathf.Max(1, viewH));
            return new Rect(0, 0, Mathf.Max(1, Mathf.Min(viewW, contentW)), Mathf.Max(1, Mathf.Min(viewH, contentH)));
        }

        /// <summary>True when a sparse 16×16 sample of the image is a single colour (failed / blank grab).</summary>
        internal static bool IsUniform(Color32[] px, int width, int height)
        {
            if (px == null || px.Length == 0 || width <= 0 || height <= 0) return true;
            var first = px[0];
            const int Steps = 16;
            for (var iy = 0; iy < Steps; iy++)
            {
                var y = (int)((long)(height - 1) * iy / (Steps - 1));
                for (var ix = 0; ix < Steps; ix++)
                {
                    var x = (int)((long)(width - 1) * ix / (Steps - 1));
                    var c = px[y * width + x];
                    if (Math.Abs(c.r - first.r) > 1 || Math.Abs(c.g - first.g) > 1 || Math.Abs(c.b - first.b) > 1) return false;
                }
            }
            return true;
        }

        /// <summary>One native top-level window, as enumerated for the PrintWindow fallback (screen pixels).</summary>
        internal struct NativeWindowRecord
        {
            public long Handle;
            public uint ProcessId;
            public bool Visible;
            public bool Minimized;
            public string Title;
            public string ClassName;
            /// <summary>Client area, screen pixels.</summary>
            public int ClientX, ClientY, ClientW, ClientH;
            /// <summary>Outer window rect (incl. frame), screen pixels.</summary>
            public int OuterX, OuterY, OuterW, OuterH;
        }

        /// <summary>What the PrintWindow fallback must find: the editor's own container window that hosts the view.</summary>
        internal struct NativeWindowTarget
        {
            public uint ProcessId;
            /// <summary>A screen pixel inside the view (its centre).</summary>
            public int PointX, PointY;
            /// <summary>The host ContainerWindow's screen rect in pixels (when known).</summary>
            public bool HasContainerRect;
            public int RectX, RectY, RectW, RectH;
            /// <summary>Titles the native window may carry (the EditorWindow's title, the container's title).</summary>
            public string[] Titles;
            /// <summary>The view lives in the main editor window (not a floating container).</summary>
            public bool IsMain;
        }

        /// <summary>
        /// Pure: pick the native window that IS the view's container — never
        /// just any window over the view's screen rect (an overlapping floating
        /// window of the same process used to win as "smallest containing").
        /// Candidates must belong to this process, be visible and contain the
        /// view's centre. When the container's screen rect is known, only
        /// windows whose client or outer rect matches it (± tolerance) qualify;
        /// ties go to a title match, then to the Unity container window class,
        /// then (main window) to the largest, (floating) to the smallest area.
        /// Returns the index into <paramref name="windows"/>, or -1 with a reason.
        /// </summary>
        internal static int PickNativeWindow(IList<NativeWindowRecord> windows, NativeWindowTarget target, out string why)
        {
            why = null;
            if (windows == null || windows.Count == 0) { why = "no top-level windows were enumerated"; return -1; }
            var candidates = new List<int>();
            var sawMinimized = false;
            for (var i = 0; i < windows.Count; i++)
            {
                var w = windows[i];
                if (w.ProcessId != target.ProcessId || !w.Visible) continue;
                if (w.Minimized) { sawMinimized = true; continue; }
                if (w.ClientW <= 0 || w.ClientH <= 0) continue;
                if (!RectContains(w.ClientX, w.ClientY, w.ClientW, w.ClientH, target.PointX, target.PointY)) continue;
                candidates.Add(i);
            }
            if (candidates.Count == 0)
            {
                why = sawMinimized ? "the editor window is minimized (PrintWindow cannot render a minimized window)"
                    : "no top-level editor window contains the view's screen rect";
                return -1;
            }

            if (target.HasContainerRect)
            {
                var rectMatches = candidates.Where(i => MatchesContainerRect(windows[i], target)).ToList();
                if (rectMatches.Count == 0)
                {
                    // The container rect can be off by the platform's window chrome
                    // (e.g. a maximized main window): fall back to identity — the
                    // container's title, or for the main editor window its
                    // "<project> - … - Unity <version>" caption — never to geometry.
                    rectMatches = candidates.Where(i => TitleMatches(windows[i], target.Titles)).ToList();
                    if (rectMatches.Count == 0 && target.IsMain)
                        rectMatches = candidates.Where(i => Contains(windows[i].Title, "Unity")).ToList();
                }
                if (rectMatches.Count == 0)
                {
                    why = "no top-level window of this process matches the view's container window (rect or title); only other, overlapping windows contain the view";
                    return -1;
                }
                candidates = rectMatches;
            }

            var best = -1;
            var bestScore = int.MinValue;
            long bestArea = 0;
            foreach (var i in candidates)
            {
                var w = windows[i];
                var score = 0;
                if (TitleMatches(w, target.Titles)) score += 2;
                if (string.Equals(w.ClassName, "UnityContainerWndClass", StringComparison.Ordinal)) score += 1;
                var area = (long)w.ClientW * w.ClientH;
                var better = best < 0 || score > bestScore
                    || (score == bestScore && (target.IsMain ? area > bestArea : area < bestArea));
                if (better) { best = i; bestScore = score; bestArea = area; }
            }
            return best;
        }

        private static bool TitleMatches(NativeWindowRecord w, string[] titles) =>
            titles != null && titles.Any(t => !string.IsNullOrWhiteSpace(t) && string.Equals((w.Title ?? "").Trim(), t.Trim(), StringComparison.OrdinalIgnoreCase));

        private static bool RectContains(int x, int y, int w, int h, int px, int py) =>
            px >= x && py >= y && (long)px < (long)x + w && (long)py < (long)y + h;

        private static bool MatchesContainerRect(NativeWindowRecord w, NativeWindowTarget t)
        {
            var tol = Math.Max(12, (int)(0.01 * Math.Max(t.RectW, t.RectH)));
            bool Near(int x, int y, int ww, int hh) =>
                Math.Abs(x - t.RectX) <= tol && Math.Abs(y - t.RectY) <= tol && Math.Abs(ww - t.RectW) <= tol && Math.Abs(hh - t.RectH) <= tol;
            // ContainerWindow.position may describe the client area or the framed window, depending on the platform chrome.
            return Near(w.ClientX, w.ClientY, w.ClientW, w.ClientH) || (w.OuterW > 0 && Near(w.OuterX, w.OuterY, w.OuterW, w.OuterH));
        }

        // ─── Window enumeration ──────────────────────────────────────────

        /// <summary>Open windows that are hosted in a view (closed / never-shown instances are skipped), in a stable order.</summary>
        internal static List<EditorWindow> OpenWindows()
        {
            return Resources.FindObjectsOfTypeAll<EditorWindow>()
                .Where(w => w != null && GetHost(w) != null)
                .OrderBy(w => w.GetType().Name, StringComparer.Ordinal)
                .ThenBy(w => SafeTitle(w), StringComparer.Ordinal)
                .ThenBy(w => w.position.x)
                .ThenBy(w => w.position.y)
                .ToList();
        }

        internal static Candidate ToCandidate(EditorWindow w) => new Candidate
        {
            Type = w.GetType().Name,
            FullType = w.GetType().FullName,
            Title = SafeTitle(w),
        };

        private static string SafeTitle(EditorWindow w)
        {
            try { return w.titleContent?.text ?? ""; }
            catch { return ""; }
        }

        internal static Dictionary<string, object> Describe(EditorWindow w)
        {
            var host = GetHost(w);
            var pos = w.position;
            var d = new Dictionary<string, object>
            {
                { "type", w.GetType().Name },
                { "fullType", w.GetType().FullName },
                { "title", SafeTitle(w) },
                { "docked", IsDocked(w) },
                { "floating", IsFloating(host) },
                { "visible", IsVisibleTab(w, host) },
                { "focused", EditorWindow.focusedWindow == w },
                { "rect", new Dictionary<string, object> { { "x", pos.x }, { "y", pos.y }, { "width", pos.width }, { "height", pos.height } } },
            };
            return d;
        }

        private static bool IsDocked(EditorWindow w)
        {
            try { return w.docked; }
            catch { return false; }
        }

        internal static object GetHost(EditorWindow w)
        {
            if (w == null || ParentField == null) return null;
            try
            {
                var host = ParentField.GetValue(w);
                return host is UnityEngine.Object uo && uo == null ? null : host;
            }
            catch { return null; }
        }

        /// <summary>The window's tab is the one its dock area shows (non-dock hosts always show their window).</summary>
        private static bool IsVisibleTab(EditorWindow w, object host)
        {
            if (host == null) return false;
            var actual = HostViewType?.GetProperty("actualView", AnyInstance)?.GetValue(host) as EditorWindow;
            return actual == null || actual == w;
        }

        /// <summary>True when the window lives in its own container window rather than the main editor window.</summary>
        private static bool IsFloating(object host)
        {
            try
            {
                var container = ViewType?.GetProperty("window", AnyInstance)?.GetValue(host);
                if (container == null) return false;
                var isMain = ContainerWindowType?.GetMethod("IsMainWindow", AnyInstance, null, Type.EmptyTypes, null);
                return isMain != null && !(bool)isMain.Invoke(container, null);
            }
            catch { return false; }
        }

        private static object ContainerOf(object host)
        {
            try { return ViewType?.GetProperty("window", AnyInstance)?.GetValue(host); }
            catch { return null; }
        }

        /// <summary>Screen rect (GUI points) of the ContainerWindow hosting the view; default when unknown.</summary>
        private static Rect ContainerScreenRect(object host)
        {
            try
            {
                var container = ContainerOf(host);
                return container != null && ContainerWindowType?.GetProperty("position", AnyInstance)?.GetValue(container) is Rect r ? r : default;
            }
            catch { return default; }
        }

        private static string ContainerTitle(object host)
        {
            try
            {
                var container = ContainerOf(host);
                return container != null ? ContainerWindowType?.GetProperty("title", AnyInstance)?.GetValue(container) as string : null;
            }
            catch { return null; }
        }

        // ─── Capture ─────────────────────────────────────────────────────

        internal sealed class CaptureRequest
        {
            public bool IncludeTab;
            public bool RevealTab = true;
            /// <summary>"auto", "grab" or "os".</summary>
            public string Method = "auto";
        }

        internal sealed class CaptureResult
        {
            public Texture2D Texture;
            public string Method;
            public bool RevealedTab;
            public bool Blank;
            public List<string> Notes = new List<string>();
            public string Error;
            public string ErrorCode;
        }

        /// <summary>Captures <paramref name="w"/>. The caller destroys <see cref="CaptureResult.Texture"/>.</summary>
        internal static CaptureResult Capture(EditorWindow w, CaptureRequest req)
        {
            var result = new CaptureResult();
            var host = GetHost(w);
            if (host == null)
                return Fail(result, ToolErrorCodes.NotSupported, "The window is not shown in any view (closed or never opened).");

            int previousTab = -1;
            object dock = null;
            try
            {
                if (!IsVisibleTab(w, host))
                {
                    if (!req.RevealTab)
                        return Fail(result, ToolErrorCodes.NotSupported,
                            $"'{SafeTitle(w)}' is a docked tab hidden behind another tab, so it has no pixels. Pass revealTab:true to show it for the capture (the previous tab is restored).");
                    if (!TrySelectTab(host, w, out previousTab, out var why))
                        return Fail(result, ToolErrorCodes.NotSupported, $"'{SafeTitle(w)}' is a hidden tab and could not be revealed: {why}");
                    dock = host;
                    result.RevealedTab = true;
                }

                if (RefreshStaleInspector(w)) result.Notes.Add("inspector rebuilt for the current selection");

                var method = (req.Method ?? "auto").ToLowerInvariant();
                if (method == "grab" || method == "auto")
                {
                    result.Texture = TryGrab(w, host, req.IncludeTab, out var grabWhy);
                    result.Method = "grab";
                    if (result.Texture == null) result.Notes.Add("grab: " + grabWhy);
                    else if (IsUniform(result.Texture.GetPixels32(), result.Texture.width, result.Texture.height))
                    {
                        result.Blank = true;
                        result.Notes.Add("grab: the back buffer read back as a single colour");
                    }
                    if (method == "grab" || (result.Texture != null && !result.Blank))
                        return Finish(result, method == "grab" ? grabWhy : null);
                }

                // os: explicit, or auto after a failed / blank grab.
                var osTex = TryPrintWindow(w, host, req.IncludeTab, out var osWhy);
                if (osTex != null)
                {
                    var osBlank = IsUniform(osTex.GetPixels32(), osTex.width, osTex.height);
                    if (result.Texture == null || !osBlank)
                    {
                        if (result.Texture != null) UnityEngine.Object.DestroyImmediate(result.Texture);
                        result.Texture = osTex;
                        result.Method = "os";
                        result.Blank = osBlank;
                    }
                    else
                    {
                        UnityEngine.Object.DestroyImmediate(osTex);
                        result.Notes.Add("os: PrintWindow also read back a single colour");
                    }
                }
                else
                {
                    result.Notes.Add("os: " + osWhy);
                }
                return Finish(result, string.Join("; ", result.Notes));
            }
            finally
            {
                if (dock != null && previousTab >= 0)
                {
                    try
                    {
                        DockAreaType.GetProperty("selected", AnyInstance)?.SetValue(dock, previousTab);
                        RepaintNow(dock);
                    }
                    catch { /* best effort: the tab stays switched */ }
                }
            }
        }

        private static CaptureResult Finish(CaptureResult r, string failureDetail)
        {
            if (r.Texture == null)
                return Fail(r, ToolErrorCodes.ToolError, "Could not capture the window: " + (string.IsNullOrEmpty(failureDetail) ? "no capture method succeeded" : failureDetail));
            return r;
        }

        private static CaptureResult Fail(CaptureResult r, string code, string message)
        {
            if (r.Texture != null) { UnityEngine.Object.DestroyImmediate(r.Texture); r.Texture = null; }
            r.ErrorCode = code;
            r.Error = message;
            return r;
        }

        /// <summary>
        /// While Unity is in the background an Inspector does not rebuild its
        /// editors after a selection change until the editor ticks with focus,
        /// so a capture would show the previous (often empty) state. When the
        /// window's tracker has no editors but something is selected, rebuild it
        /// first. Returns true when a rebuild was forced.
        /// </summary>
        private static bool RefreshStaleInspector(EditorWindow w)
        {
            try
            {
                var trackerProp = w.GetType().GetProperty("tracker", AnyInstance);
                if (trackerProp == null || !typeof(ActiveEditorTracker).IsAssignableFrom(trackerProp.PropertyType)) return false;
                var tracker = trackerProp.GetValue(w) as ActiveEditorTracker;
                if (tracker == null || tracker.isLocked) return false;
                var selected = Selection.activeObject;
                var editors = tracker.activeEditors;
                if (editors.Length > 0)
                {
                    var target = editors[0] != null ? editors[0].target : null;
                    var shown = target is Component c ? c.gameObject : target;
                    if (shown == selected || selected == null) return false;
                }
                else if (Selection.objects.Length == 0)
                {
                    return false;
                }
                tracker.ForceRebuild();
                w.Repaint();
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static bool TrySelectTab(object host, EditorWindow w, out int previous, out string why)
        {
            previous = -1;
            why = null;
            if (DockAreaType == null || !DockAreaType.IsInstanceOfType(host)) { why = "its host is not a dock area"; return false; }
            var selected = DockAreaType.GetProperty("selected", AnyInstance);
            var panes = DockAreaType.GetField("m_Panes", AnyInstance)?.GetValue(host) as IList;
            if (selected == null || panes == null) { why = "DockArea.selected / m_Panes not found in this Unity version"; return false; }
            var index = panes.IndexOf(w);
            if (index < 0) { why = "the window is not one of its dock area's tabs"; return false; }
            previous = (int)selected.GetValue(host);
            selected.SetValue(host, index);
            return true;
        }

        private static void RepaintNow(object view)
        {
            var m = GuiViewType?.GetMethod("RepaintImmediately", AnyInstance, null, Type.EmptyTypes, null);
            m?.Invoke(view, null);
        }

        private static Rect ViewPosition(object host) =>
            ViewType?.GetProperty("position", AnyInstance)?.GetValue(host) is Rect r ? r : default;

        private static Rect ViewScreenPosition(object host) =>
            ViewType?.GetProperty("screenPosition", AnyInstance)?.GetValue(host) is Rect r ? r : default;

        /// <summary>GUIView.GrabPixels path. Returns an upright RGB24 texture or null with a reason.</summary>
        private static Texture2D TryGrab(EditorWindow w, object host, bool includeTab, out string why)
        {
            why = null;
            var grab = GuiViewType?.GetMethod("GrabPixels", AnyInstance, null, new[] { typeof(RenderTexture), typeof(Rect) }, null);
            if (grab == null) { why = "GUIView.GrabPixels(RenderTexture, Rect) not found in this Unity version"; return null; }

            try { RepaintNow(host); }
            catch (Exception ex) { why = "RepaintImmediately failed: " + (ex.InnerException ?? ex).Message; return null; }

            // Read sizes after the repaint: a just-revealed tab lays out during it.
            var view = ViewPosition(host);
            var content = w.position;
            var rect = GrabRect(view.width, view.height, content.width, content.height, includeTab);
            var ppp = Mathf.Max(0.01f, EditorGUIUtility.pixelsPerPoint);
            var pw = Mathf.Clamp(Mathf.RoundToInt(rect.width * ppp), 1, 8192);
            var ph = Mathf.Clamp(Mathf.RoundToInt(rect.height * ppp), 1, 8192);

            var prevActive = RenderTexture.active;
            var rt = RenderTexture.GetTemporary(pw, ph, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB);
            Texture2D tex = null;
            try
            {
                // GrabPixels reads the view's back buffer in PIXELS. Passing the
                // point rect worked only at 100% scaling; at 150% it grabbed the
                // top-left 2/3 of the window and left the rest black.
                var pixelRect = new Rect(rect.x * ppp, rect.y * ppp, pw, ph);
                grab.Invoke(host, new object[] { rt, pixelRect });
                RenderTexture.active = rt;
                tex = new Texture2D(pw, ph, TextureFormat.RGB24, false);
                tex.ReadPixels(new Rect(0, 0, pw, ph), 0, 0);
                tex.Apply();
                // The swap-chain read is display-oriented (top row first) on
                // graphicsUVStartsAtTop APIs (D3D, Metal, Vulkan).
                if (SystemInfo.graphicsUVStartsAtTop) CaptureCore.FlipVertically(tex);
                return tex;
            }
            catch (Exception ex)
            {
                if (tex != null) UnityEngine.Object.DestroyImmediate(tex);
                why = "GrabPixels failed: " + (ex.InnerException ?? ex).Message;
                return null;
            }
            finally
            {
                RenderTexture.active = prevActive;
                RenderTexture.ReleaseTemporary(rt);
            }
        }

        // ─── Win32 PrintWindow fallback ──────────────────────────────────

        private static Texture2D TryPrintWindow(EditorWindow w, object host, bool includeTab, out string why)
        {
#if UNITY_EDITOR_WIN
            why = null;
            if (Application.isBatchMode) { why = "batch mode has no editor windows to print"; return null; }
            try { RepaintNow(host); } catch { /* PrintWindow still shows the last frame */ }

            var ppp = Mathf.Max(0.01f, EditorGUIUtility.pixelsPerPoint);
            var viewScreen = ViewScreenPosition(host);
            if (viewScreen.width < 1 || viewScreen.height < 1) { why = "the host view has no screen rect"; return null; }
            var content = w.position;
            var local = GrabRect(viewScreen.width, viewScreen.height, content.width, content.height, includeTab);
            // Screen rect of the capture in pixels (top-left origin): the content
            // is bottom-aligned inside the view (the tab strip is on top).
            var px = Mathf.RoundToInt(viewScreen.x * ppp);
            var py = Mathf.RoundToInt((viewScreen.y + viewScreen.height - local.height) * ppp);
            var pw = Mathf.Max(1, Mathf.RoundToInt(local.width * ppp));
            var ph = Mathf.Max(1, Mathf.RoundToInt(local.height * ppp));

            var target = new NativeWindowTarget
            {
                ProcessId = (uint)System.Diagnostics.Process.GetCurrentProcess().Id,
                PointX = px + pw / 2,
                PointY = py + ph / 2,
                IsMain = !IsFloating(host),
                Titles = new[] { SafeTitle(w), ContainerTitle(host) },
            };
            var containerRect = ContainerScreenRect(host);
            if (containerRect.width >= 1 && containerRect.height >= 1)
            {
                target.HasContainerRect = true;
                target.RectX = Mathf.RoundToInt(containerRect.x * ppp);
                target.RectY = Mathf.RoundToInt(containerRect.y * ppp);
                target.RectW = Mathf.RoundToInt(containerRect.width * ppp);
                target.RectH = Mathf.RoundToInt(containerRect.height * ppp);
            }
            var windows = Win32Capture.EnumerateTopLevel();
            var index = PickNativeWindow(windows, target, out var findWhy);
            if (index < 0) { why = findWhy; return null; }
            var hwnd = new IntPtr(windows[index].Handle);
            return Win32Capture.PrintClientRegion(hwnd, px - windows[index].ClientX, py - windows[index].ClientY, pw, ph, out why);
#else
            why = "the PrintWindow fallback is Windows-only";
            return null;
#endif
        }

#if UNITY_EDITOR_WIN
        /// <summary>GDI interop for the os capture path. Main thread only; never changes focus or z-order.</summary>
        private static class Win32Capture
        {
            private const uint PW_CLIENTONLY = 0x1;
            private const uint PW_RENDERFULLCONTENT = 0x2;

            [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
            private struct RECT { public int Left, Top, Right, Bottom; }

            [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
            private struct POINT { public int X, Y; }

            [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
            private struct BITMAPINFOHEADER
            {
                public uint biSize;
                public int biWidth;
                public int biHeight;
                public ushort biPlanes;
                public ushort biBitCount;
                public uint biCompression;
                public uint biSizeImage;
                public int biXPelsPerMeter;
                public int biYPelsPerMeter;
                public uint biClrUsed;
                public uint biClrImportant;
            }

            private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

            [System.Runtime.InteropServices.DllImport("user32.dll")]
            private static extern bool EnumWindows(EnumWindowsProc proc, IntPtr lParam);

            [System.Runtime.InteropServices.DllImport("user32.dll")]
            private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);

            [System.Runtime.InteropServices.DllImport("user32.dll")]
            private static extern bool IsWindowVisible(IntPtr hWnd);

            [System.Runtime.InteropServices.DllImport("user32.dll")]
            private static extern bool IsIconic(IntPtr hWnd);

            [System.Runtime.InteropServices.DllImport("user32.dll")]
            private static extern bool GetClientRect(IntPtr hWnd, out RECT rect);

            [System.Runtime.InteropServices.DllImport("user32.dll")]
            private static extern bool ClientToScreen(IntPtr hWnd, ref POINT point);

            [System.Runtime.InteropServices.DllImport("user32.dll")]
            private static extern bool PrintWindow(IntPtr hWnd, IntPtr hdcBlt, uint flags);

            [System.Runtime.InteropServices.DllImport("user32.dll")]
            private static extern IntPtr GetDC(IntPtr hWnd);

            [System.Runtime.InteropServices.DllImport("user32.dll")]
            private static extern int ReleaseDC(IntPtr hWnd, IntPtr hdc);

            [System.Runtime.InteropServices.DllImport("gdi32.dll")]
            private static extern IntPtr CreateCompatibleDC(IntPtr hdc);

            [System.Runtime.InteropServices.DllImport("gdi32.dll")]
            private static extern bool DeleteDC(IntPtr hdc);

            [System.Runtime.InteropServices.DllImport("gdi32.dll")]
            private static extern IntPtr SelectObject(IntPtr hdc, IntPtr obj);

            [System.Runtime.InteropServices.DllImport("gdi32.dll")]
            private static extern bool DeleteObject(IntPtr obj);

            [System.Runtime.InteropServices.DllImport("gdi32.dll")]
            private static extern IntPtr CreateDIBSection(IntPtr hdc, ref BITMAPINFOHEADER bmi, uint usage, out IntPtr bits, IntPtr section, uint offset);

            [System.Runtime.InteropServices.DllImport("user32.dll")]
            private static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);

            [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
            private static extern int GetWindowText(IntPtr hWnd, System.Text.StringBuilder text, int maxCount);

            [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
            private static extern int GetClassName(IntPtr hWnd, System.Text.StringBuilder text, int maxCount);

            /// <summary>Every top-level window of THIS process (identity, title, class, client/outer rects); the pure PickNativeWindow chooses among them.</summary>
            internal static List<NativeWindowRecord> EnumerateTopLevel()
            {
                var pid = (uint)System.Diagnostics.Process.GetCurrentProcess().Id;
                var list = new List<NativeWindowRecord>();
                var sb = new System.Text.StringBuilder(512);
                EnumWindows((h, _) =>
                {
                    GetWindowThreadProcessId(h, out var owner);
                    if (owner != pid) return true;
                    var rec = new NativeWindowRecord { Handle = h.ToInt64(), ProcessId = owner, Visible = IsWindowVisible(h), Minimized = IsIconic(h) };
                    sb.Length = 0;
                    if (GetWindowText(h, sb, sb.Capacity) > 0) rec.Title = sb.ToString();
                    sb.Length = 0;
                    if (GetClassName(h, sb, sb.Capacity) > 0) rec.ClassName = sb.ToString();
                    if (GetClientRect(h, out var rc))
                    {
                        var origin = new POINT();
                        if (ClientToScreen(h, ref origin))
                        {
                            rec.ClientX = origin.X;
                            rec.ClientY = origin.Y;
                            rec.ClientW = rc.Right - rc.Left;
                            rec.ClientH = rc.Bottom - rc.Top;
                        }
                    }
                    if (GetWindowRect(h, out var wr))
                    {
                        rec.OuterX = wr.Left;
                        rec.OuterY = wr.Top;
                        rec.OuterW = wr.Right - wr.Left;
                        rec.OuterH = wr.Bottom - wr.Top;
                    }
                    list.Add(rec);
                    return true;
                }, IntPtr.Zero);
                return list;
            }

            /// <summary>PrintWindow the client area into a DIB and crop (x, y, w, h) client pixels (top-left origin) into an upright RGB24 texture.</summary>
            internal static Texture2D PrintClientRegion(IntPtr hwnd, int x, int y, int w, int h, out string why)
            {
                why = null;
                if (!GetClientRect(hwnd, out var rc)) { why = "GetClientRect failed"; return null; }
                var cw = rc.Right - rc.Left;
                var ch = rc.Bottom - rc.Top;
                // Clamp the crop to the client area.
                var x0 = Math.Max(0, x);
                var y0 = Math.Max(0, y);
                var x1 = Math.Min(cw, x + w);
                var y1 = Math.Min(ch, y + h);
                if (x1 - x0 < 1 || y1 - y0 < 1) { why = $"the view ({x},{y} {w}x{h}) lies outside the window's client area ({cw}x{ch})"; return null; }

                var screenDc = GetDC(IntPtr.Zero);
                var memDc = IntPtr.Zero;
                var bitmap = IntPtr.Zero;
                var old = IntPtr.Zero;
                try
                {
                    memDc = CreateCompatibleDC(screenDc);
                    var bmi = new BITMAPINFOHEADER
                    {
                        biSize = (uint)System.Runtime.InteropServices.Marshal.SizeOf(typeof(BITMAPINFOHEADER)),
                        biWidth = cw,
                        biHeight = -ch, // top-down
                        biPlanes = 1,
                        biBitCount = 32,
                        biCompression = 0, // BI_RGB
                    };
                    bitmap = CreateDIBSection(screenDc, ref bmi, 0, out var bits, IntPtr.Zero, 0);
                    if (bitmap == IntPtr.Zero || bits == IntPtr.Zero) { why = "CreateDIBSection failed"; return null; }
                    old = SelectObject(memDc, bitmap);
                    if (!PrintWindow(hwnd, memDc, PW_CLIENTONLY | PW_RENDERFULLCONTENT)) { why = "PrintWindow failed"; return null; }

                    var stride = cw * 4;
                    var cropW = x1 - x0;
                    var cropH = y1 - y0;
                    var row = new byte[cropW * 4];
                    var px = new Color32[cropW * cropH];
                    for (var r = 0; r < cropH; r++)
                    {
                        System.Runtime.InteropServices.Marshal.Copy(IntPtr.Add(bits, (y0 + r) * stride + x0 * 4), row, 0, row.Length);
                        // Texture rows are bottom-up.
                        var dst = (cropH - 1 - r) * cropW;
                        for (var c = 0; c < cropW; c++)
                            px[dst + c] = new Color32(row[c * 4 + 2], row[c * 4 + 1], row[c * 4], 255); // BGRA
                    }
                    var tex = new Texture2D(cropW, cropH, TextureFormat.RGB24, false);
                    tex.SetPixels32(px);
                    tex.Apply();
                    return tex;
                }
                finally
                {
                    if (old != IntPtr.Zero) SelectObject(memDc, old);
                    if (bitmap != IntPtr.Zero) DeleteObject(bitmap);
                    if (memDc != IntPtr.Zero) DeleteDC(memDc);
                    ReleaseDC(IntPtr.Zero, screenDc);
                }
            }
        }
#endif
    }
}

#endif
