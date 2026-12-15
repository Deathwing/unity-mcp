// UitkPanels — UI Toolkit panels outside the Game view: themes, PanelSettings
// assets, and offscreen rendering.
//
//   Offscreen panel   a transient PanelSettings with targetTexture = a
//                     RenderTexture; the UXML is instantiated into the panel's
//                     visual tree, laid out with the panel's own Update and drawn
//                     with UIElementsRuntimeUtility.RenderPanel — the same calls
//                     the player loop makes, just synchronously (internal API,
//                     reached by reflection; a missing member is NOT_SUPPORTED).
//   Live document     the document's PanelSettings is pointed at a temporary
//                     RenderTexture for one synchronous render and restored in
//                     finally, so runtime changes (modify_element, C# built UI)
//                     show exactly as they are. Every document sharing those
//                     PanelSettings is part of the same panel and of the image.
//   Themes            the project's ThemeStyleSheet (Unity's default runtime
//                     theme 'UnityDefaultRuntimeTheme.tss' when present), created
//                     on demand like Create > UI Toolkit > Panel Settings does;
//                     renders without a project theme fall back to the editor's
//                     built-in default theme without creating anything.

#if UNITY_EDITOR

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;

using UnityEditor;

using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.UIElements;

namespace UnityMCP
{
    internal static class UitkPanels
    {
        private const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
        public const string StandardThemePath = "Assets/UI Toolkit/UnityThemes/UnityDefaultRuntimeTheme.tss";
        private const string BuiltinThemeResource = "StyleSheets/Generated/Default.tss.asset";

        // ── Themes ────────────────────────────────────────────────────

        /// <summary>The project's ThemeStyleSheet: UnityDefaultRuntimeTheme.tss first, then any under the authoring root, then any.</summary>
        public static ThemeStyleSheet FindProjectTheme()
        {
            var paths = AssetDatabase.FindAssets("t:ThemeStyleSheet").Select(AssetDatabase.GUIDToAssetPath)
                .Where(p => p.StartsWith("Assets/", StringComparison.Ordinal)).ToList();
            if (paths.Count == 0) return null;
            var root = ProjectPathResolver.AuthoringRoot + "/";
            var best = paths.FirstOrDefault(p => p.EndsWith("/UnityDefaultRuntimeTheme.tss", StringComparison.Ordinal))
                ?? paths.FirstOrDefault(p => p.StartsWith(root, StringComparison.Ordinal))
                ?? paths.OrderBy(p => p, StringComparer.Ordinal).First();
            return AssetDatabase.LoadAssetAtPath<ThemeStyleSheet>(best);
        }

        /// <summary>The editor's built-in default runtime theme (not an Assets/ file; never assign it to a PanelSettings that ships).</summary>
        public static ThemeStyleSheet BuiltinTheme()
        {
            try
            {
                var path = BuiltinThemeResource;
                var registry = FindType("UnityEditor.UIElements.StyleSheets.ThemeRegistry");
                var p = registry?.GetProperty("k_DefaultStyleSheetPath", Any)?.GetValue(null) as string;
                if (!string.IsNullOrEmpty(p)) path = p;
                return EditorGUIUtility.Load(path) as ThemeStyleSheet;
            }
            catch { return null; }
        }

        /// <summary>Content Unity writes into a new runtime theme file.</summary>
        public static string ThemeTemplate()
        {
            try
            {
                var creator = FindType("UnityEditor.UIElements.PanelSettingsCreator");
                if (creator?.GetMethod("GetTssTemplateContent", Any)?.Invoke(null, null) is string s && s.Length > 0) return s;
            }
            catch { }
            return "@import url(\"unity-theme://default\");\nVisualElement {}\n";
        }

        /// <summary>Where a new default theme goes: Unity's standard location when the authoring root allows it, else &lt;root&gt;/UI/.</summary>
        public static bool TryNewThemePath(out string assetPath, out Dictionary<string, object> error)
        {
            error = null;
            if (ProjectPathResolver.TryResolveAuthoringPath(StandardThemePath, false, out _, out _))
            {
                assetPath = StandardThemePath;
                return true;
            }
            return AuthoringAssets.TryResolveNewAssetPath("UI/UnityDefaultRuntimeTheme.tss", ".tss", "theme", out assetPath, out error);
        }

        /// <summary>Find the project theme or create Unity's default runtime theme file (asset write).</summary>
        public static ThemeStyleSheet EnsureProjectTheme(out string createdPath, out Dictionary<string, object> error)
        {
            createdPath = null;
            error = null;
            var theme = FindProjectTheme();
            if (theme != null) return theme;
            if (!TryNewThemePath(out var path, out error)) return null;
            if (!AuthoringAssets.EnsureParentFolders(path, out var folderError))
            {
                error = ToolError.Make(ToolErrorCodes.ToolError, folderError);
                return null;
            }
            File.WriteAllText(path, ThemeTemplate());
            AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceSynchronousImport);
            theme = AssetDatabase.LoadAssetAtPath<ThemeStyleSheet>(path);
            if (theme == null)
            {
                error = ToolError.Make(ToolErrorCodes.ToolError, $"Created '{path}' but it did not import as a ThemeStyleSheet.");
                return null;
            }
            createdPath = path;
            return theme;
        }

        // ── PanelSettings ─────────────────────────────────────────────

        /// <summary>
        /// ScriptableObject.CreateInstance&lt;PanelSettings&gt; without side effects: in the
        /// editor PanelSettings.Reset() asks the static GetOrCreateDefaultTheme hook,
        /// which WRITES Assets/UI Toolkit/UnityThemes/UnityDefaultRuntimeTheme.tss when
        /// the project has no theme. The hook is pointed at <paramref name="theme"/>
        /// for the duration of the call.
        /// </summary>
        public static PanelSettings NewPanelSettings(ThemeStyleSheet theme)
        {
            var hook = typeof(PanelSettings).GetField("GetOrCreateDefaultTheme", Any);
            object previous = null;
            var swapped = false;
            try
            {
                if (hook != null && hook.IsStatic && hook.FieldType == typeof(Func<ThemeStyleSheet>))
                {
                    previous = hook.GetValue(null);
                    hook.SetValue(null, (Func<ThemeStyleSheet>)(() => theme));
                    swapped = true;
                }
                var ps = ScriptableObject.CreateInstance<PanelSettings>();
                ps.themeStyleSheet = theme;
                return ps;
            }
            finally
            {
                if (swapped) hook.SetValue(null, previous);
            }
        }

        /// <summary>First PanelSettings asset in the project (under the authoring root first).</summary>
        public static PanelSettings FindProjectPanelSettings()
        {
            var paths = AssetDatabase.FindAssets("t:PanelSettings").Select(AssetDatabase.GUIDToAssetPath)
                .Where(p => p.StartsWith("Assets/", StringComparison.Ordinal)).OrderBy(p => p, StringComparer.Ordinal).ToList();
            if (paths.Count == 0) return null;
            var root = ProjectPathResolver.AuthoringRoot + "/";
            var best = paths.FirstOrDefault(p => p.StartsWith(root, StringComparison.Ordinal)) ?? paths[0];
            return AssetDatabase.LoadAssetAtPath<PanelSettings>(best);
        }

        /// <summary>
        /// The error <see cref="Configure"/> would report for these args, without touching any
        /// PanelSettings (so callers can validate before writing assets); null when valid.
        /// </summary>
        public static string ValidateConfigure(Dictionary<string, object> args)
        {
            if (args == null) return null;
            if (args.TryGetValue("scaleMode", out var sm) && sm != null)
            {
                var s = sm.ToString();
                if (s != "constant_pixel" && s != "constant_physical" && s != "scale_with_screen")
                    return $"scaleMode must be constant_pixel, scale_with_screen or constant_physical (got '{sm}').";
            }
            if (args.TryGetValue("referenceResolution", out var rr) && rr != null && !TryVector2Int(rr, out _))
                return "referenceResolution must be {x, y} or [width, height].";
            if (args.TryGetValue("match", out var m) && m != null && !SerializedEdit.TryDouble(m, out _))
                return "match must be a number between 0 (width) and 1 (height).";
            return null;
        }

        /// <summary>Apply scaleMode / referenceResolution / match / sortingOrder from args (only keys present). Returns the changed field names.</summary>
        public static List<object> Configure(PanelSettings ps, Dictionary<string, object> args, out string error)
        {
            error = null;
            var changed = new List<object>();
            if (args.TryGetValue("scaleMode", out var sm) && sm != null)
            {
                switch (sm.ToString())
                {
                    case "constant_pixel": ps.scaleMode = PanelScaleMode.ConstantPixelSize; break;
                    case "constant_physical": ps.scaleMode = PanelScaleMode.ConstantPhysicalSize; break;
                    case "scale_with_screen": ps.scaleMode = PanelScaleMode.ScaleWithScreenSize; break;
                    default: error = $"scaleMode must be constant_pixel, scale_with_screen or constant_physical (got '{sm}')."; return changed;
                }
                changed.Add("scaleMode");
            }
            if (args.TryGetValue("referenceResolution", out var rr) && rr != null)
            {
                if (!TryVector2Int(rr, out var res)) { error = "referenceResolution must be {x, y} or [width, height]."; return changed; }
                ps.referenceResolution = res;
                changed.Add("referenceResolution");
            }
            if (args.TryGetValue("match", out var m) && m != null && SerializedEdit.TryDouble(m, out var match))
            {
                ps.screenMatchMode = PanelScreenMatchMode.MatchWidthOrHeight;
                ps.match = Mathf.Clamp01((float)match);
                changed.Add("match");
            }
            return changed;
        }

        public static bool TryVector2Int(object raw, out Vector2Int v)
        {
            v = default;
            if (raw is List<object> l && l.Count == 2 && SerializedEdit.TryDouble(l[0], out var a) && SerializedEdit.TryDouble(l[1], out var b))
            {
                v = new Vector2Int((int)a, (int)b);
                return true;
            }
            if (raw is Dictionary<string, object> d)
            {
                var hasX = d.TryGetValue("x", out var x) || d.TryGetValue("width", out x);
                var hasY = d.TryGetValue("y", out var y) || d.TryGetValue("height", out y);
                if (hasX && hasY && SerializedEdit.TryDouble(x, out var dx) && SerializedEdit.TryDouble(y, out var dy))
                {
                    v = new Vector2Int((int)dx, (int)dy);
                    return true;
                }
            }
            return false;
        }

        public static Dictionary<string, object> DescribePanelSettings(PanelSettings ps)
        {
            if (ps == null) return null;
            var d = ObjectRefResolver.Describe(ps);
            d["theme"] = ps.themeStyleSheet != null ? AssetDatabase.GetAssetPath(ps.themeStyleSheet) : null;
            d["scaleMode"] = ps.scaleMode.ToString();
            if (ps.scaleMode == PanelScaleMode.ScaleWithScreenSize)
            {
                d["referenceResolution"] = new List<object> { (long)ps.referenceResolution.x, (long)ps.referenceResolution.y };
                d["match"] = Math.Round(ps.match, 3);
            }
            d["sortingOrder"] = (double)ps.sortingOrder;
            return d;
        }

        // ── Internal panel plumbing (reflection) ──────────────────────

        private static Type FindType(string fullName)
        {
            foreach (var asm in ToolRegistry.LoadedAssemblies())
            {
                var t = asm.GetType(fullName, false);
                if (t != null) return t;
            }
            return null;
        }

        private static Type RuntimeUtility => typeof(PanelSettings).Assembly.GetType("UnityEngine.UIElements.UIElementsRuntimeUtility");

        /// <summary>Why offscreen rendering cannot work here, or null.</summary>
        public static string RenderUnsupportedReason()
        {
            if (SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null)
                return "the editor runs without a graphics device (-nographics), so nothing can be rendered";
            if (typeof(PanelSettings).GetProperty("panel", Any) == null) return "PanelSettings.panel is not available in this Unity version";
            var ut = RuntimeUtility;
            if (ut?.GetMethod("RenderPanel", Any) == null || ut.GetMethod("RepaintPanel", Any) == null)
                return "UIElementsRuntimeUtility.RenderPanel/RepaintPanel are not available in this Unity version";
            return null;
        }

        public static object PanelOf(PanelSettings ps) => typeof(PanelSettings).GetProperty("panel", Any)?.GetValue(ps);

        public static VisualElement PanelRoot(PanelSettings ps) =>
            typeof(PanelSettings).GetProperty("visualTree", Any)?.GetValue(ps) as VisualElement
            ?? (PanelOf(ps) as IPanel)?.visualTree;

        /// <summary>Layout + styles (panel.Update), no drawing.</summary>
        public static void UpdatePanel(object panel)
        {
            if (panel == null) return;
            panel.GetType().GetMethod("Update", Any, null, Type.EmptyTypes, null)?.Invoke(panel, null);
        }

        private static void RenderPanelNow(object panel)
        {
            UpdatePanel(panel);
            var ut = RuntimeUtility;
            ut.GetMethod("RepaintPanel", Any).Invoke(null, new[] { panel });
            ut.GetMethod("RenderPanel", Any).Invoke(null, new[] { panel, (object)false });
        }

        private static RenderTexture NewTarget(int w, int h)
        {
            var rt = new RenderTexture(w, h, 24, RenderTextureFormat.ARGB32) { hideFlags = HideFlags.HideAndDontSave, name = "UnityMCP_UiRender" };
            rt.Create();
            return rt;
        }

        public static Texture2D ReadBack(RenderTexture rt)
        {
            var prev = RenderTexture.active;
            try
            {
                RenderTexture.active = rt;
                var tex = new Texture2D(rt.width, rt.height, TextureFormat.RGBA32, false) { hideFlags = HideFlags.HideAndDontSave };
                tex.ReadPixels(new Rect(0, 0, rt.width, rt.height), 0, 0);
                tex.Apply();
                return tex;
            }
            finally { RenderTexture.active = prev; }
        }

        /// <summary>A transient panel rendering into its own RenderTexture.</summary>
        internal sealed class Offscreen : IDisposable
        {
            public PanelSettings Settings;
            public RenderTexture Target;
            public object Panel;
            public VisualElement PanelRootElement;
            /// <summary>The instantiated UXML (a TemplateContainer stretched over the panel).</summary>
            public VisualElement Content;

            public static Offscreen Create(int width, int height, PanelSettings template, ThemeStyleSheet theme, Color clear, out string error)
            {
                error = null;
                var o = new Offscreen();
                try
                {
                    o.Settings = template != null ? UnityEngine.Object.Instantiate(template) : NewPanelSettings(theme);
                    o.Settings.hideFlags = HideFlags.HideAndDontSave;
                    o.Settings.name = "UnityMCP_OffscreenPanel";
                    if (template == null) o.Settings.scaleMode = PanelScaleMode.ConstantPixelSize;
                    if (theme != null) o.Settings.themeStyleSheet = theme;
                    else
                    {
                        try { typeof(PanelSettings).GetProperty("disableNoThemeWarning", Any)?.SetValue(o.Settings, true); } catch { }
                    }
                    o.Settings.clearColor = true;
                    o.Settings.colorClearValue = clear;
                    o.Target = NewTarget(width, height);
                    o.Settings.targetTexture = o.Target;
                    o.Panel = PanelOf(o.Settings);
                    o.PanelRootElement = PanelRoot(o.Settings);
                    if (o.Panel == null || o.PanelRootElement == null)
                    {
                        error = "could not create an offscreen UI Toolkit panel (internal PanelSettings.panel/visualTree unavailable)";
                        o.Dispose();
                        return null;
                    }
                    return o;
                }
                catch (Exception ex)
                {
                    error = $"could not create an offscreen panel: {ex.GetBaseException().Message}";
                    o.Dispose();
                    return null;
                }
            }

            /// <summary>Instantiate <paramref name="vta"/> (plus extra style sheets) into the panel and lay it out.</summary>
            public void Load(VisualTreeAsset vta, IEnumerable<StyleSheet> extraSheets)
            {
                Content = vta != null ? (VisualElement)vta.Instantiate() : new VisualElement();
                Content.style.flexGrow = 1;
                Content.style.position = Position.Absolute;
                Content.style.left = 0;
                Content.style.top = 0;
                Content.style.right = 0;
                Content.style.bottom = 0;
                if (extraSheets != null) foreach (var s in extraSheets) if (s != null) Content.styleSheets.Add(s);
                PanelRootElement.Add(Content);
                UpdatePanel(Panel);
            }

            public Texture2D Render()
            {
                RenderPanelNow(Panel);
                return ReadBack(Target);
            }

            public void Dispose()
            {
                try
                {
                    if (Settings != null) typeof(PanelSettings).GetMethod("DisposePanel", Any, null, Type.EmptyTypes, null)?.Invoke(Settings, null);
                }
                catch { }
                if (Settings != null) UnityEngine.Object.DestroyImmediate(Settings);
                Settings = null;
                if (Target != null)
                {
                    Target.Release();
                    UnityEngine.Object.DestroyImmediate(Target);
                }
                Target = null;
            }
        }

        /// <summary>True for PanelSettings whose renderMode is a world-space mode (Unity 6.2+).</summary>
        public static bool IsWorldSpace(PanelSettings ps)
        {
            try
            {
                var mode = typeof(PanelSettings).GetProperty("renderMode", Any)?.GetValue(ps);
                return mode != null && mode.ToString().IndexOf("World", StringComparison.OrdinalIgnoreCase) >= 0;
            }
            catch { return false; }
        }

        /// <summary>
        /// Render a live document's panel into a width x height texture: the
        /// PanelSettings' target is swapped to a temporary RenderTexture for one
        /// synchronous render and restored in finally.
        /// </summary>
        public static Texture2D RenderLive(UIDocument doc, int width, int height, Color clear, out string error)
        {
            error = null;
            var ps = doc.panelSettings;
            if (ps == null) { error = "the UIDocument has no PanelSettings"; return null; }
            var rt = NewTarget(width, height);
            var prevTarget = ps.targetTexture;
            var prevClear = ps.clearColor;
            var prevColor = ps.colorClearValue;
            var wasDirty = EditorUtility.IsDirty(ps);
            try
            {
                ps.targetTexture = rt;
                ps.clearColor = true;
                ps.colorClearValue = clear;
                var panel = PanelOf(ps);
                if (panel == null) { error = "the document's panel is not available"; return null; }
                RenderPanelNow(panel);
                return ReadBack(rt);
            }
            catch (Exception ex)
            {
                error = ex.GetBaseException().Message;
                return null;
            }
            finally
            {
                ps.targetTexture = prevTarget;
                ps.clearColor = prevClear;
                ps.colorClearValue = prevColor;
                if (!wasDirty && EditorUtility.IsPersistent(ps)) EditorUtility.ClearDirty(ps);
                try { UpdatePanel(PanelOf(ps)); } catch { }
                rt.Release();
                UnityEngine.Object.DestroyImmediate(rt);
            }
        }

        /// <summary>Documents whose root lives in the same panel as <paramref name="doc"/>.</summary>
        public static List<UIDocument> DocumentsSharingPanel(UIDocument doc)
        {
            var result = new List<UIDocument>();
            foreach (var d in ScreenGeometry.FindAll<UIDocument>())
                if (d != null && d.isActiveAndEnabled && d.panelSettings == doc.panelSettings) result.Add(d);
            return result;
        }
    }
}

#endif
