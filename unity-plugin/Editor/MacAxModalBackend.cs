// MacAxModalBackend — macOS implementation of IModalBackend through the
// Accessibility API (AXUIElement, ApplicationServices.framework).
//
// Verified on Unity 6000.6 / macOS 27 (Apple silicon): save prompts read and
// answered, Unity-drawn modal windows reported as "unity-modal". Detect-only
// by default; answering needs UNITY_MCP_NATIVE_DIALOGS=1 (see
// ModalBackendSelector).
//
// How it works:
//   * AXUIElementCreateApplication(own pid) → kAXWindowsAttribute.
//   * A blocking dialog is an AXSheet (attached to an editor window), or an
//     AXWindow whose AXModal is true — or, when AXModal is not reported, whose
//     subrole is AXDialog / AXSystemDialog. EditorUtility.DisplayDialog* is an
//     app-modal NSAlert. A modal window with no AXButton is one Unity draws
//     itself (EditorWindow.ShowModal): kind "unity-modal", never answerable.
//   * Text: AXStaticText / AXTextArea values in tree order. NSAlert's window
//     has no AXTitle; its first text (messageText = Unity's title) becomes the
//     title and the rest (informativeText = Unity's message) the message, so
//     it matches what EditorDialogEvents reports for the same dialog.
//   * Buttons: AXButton descendants (window-chrome subroles and disabled
//     buttons skipped), sorted into reading order by AXPosition; the window's
//     AXDefaultButton / AXCancelButton mark isDefault / isCancel.
//   * Answer: AXUIElementPerformAction(button, kAXPressAction). A press that
//     ends the modal session reports kAXErrorFailure; the close poll decides.
//
// Threading: AX requests to our own process are serviced by the main thread's
// run loop. A modal NSAlert keeps that run loop spinning (in the modal panel
// mode, which the AX port is registered in — that is how VoiceOver reads
// alerts), so queries from this background thread are answered while the
// main thread is "blocked". A main thread stuck in non-run-loop work (a long
// import) does not answer: the messaging timeout turns that into an empty
// scan. AXUIElementSetMessagingTimeout applies to the ONE element it is set
// on (every other element keeps the ~6 s system default), so it is set on
// every element before it is queried, and the first timed-out query aborts
// the rest of the scan — a scan holds s_Lock for at most about one timeout.
// Never call this backend from the main thread.
//
// Permission: macOS only answers AX queries from a process the user trusted
// under System Settings > Privacy & Security > Accessibility — and that
// includes queries a process makes about ITSELF. AXIsProcessTrusted() is
// checked before every scan and reported as ACCESSIBILITY_PERMISSION_REQUIRED.
// macOS checks the app responsible for the process: an editor that another
// app spawned as its child (an MCP host, a terminal) needs THAT app's grant,
// so the report names it.

#if UNITY_EDITOR

using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;

namespace UnityMCP
{
    /// <summary>
    /// A snapshot of one accessibility element: the attributes the mapper
    /// needs, its children, and (live scans only) the element reference,
    /// valid only inside the scan that produced it.
    /// </summary>
    internal sealed class AxNode
    {
        public string Role = "";
        public string Subrole = "";
        public string Title = "";
        public string Value = "";
        public string Description = "";
        public bool? Modal;
        public bool? Enabled;
        public bool HasPosition;
        public double X, Y;
        /// <summary>The enclosing dialog's AXDefaultButton is this element.</summary>
        public bool IsDefaultButton;
        /// <summary>The enclosing dialog's AXCancelButton is this element.</summary>
        public bool IsCancelButton;
        public List<AxNode> Children = new List<AxNode>();
        /// <summary>Live AXUIElementRef (unretained; owned by the scan's CfScope). Zero in recorded fixtures.</summary>
        internal IntPtr Element;

        /// <summary>
        /// Builds a node from recorded attributes, keyed by their AX names:
        /// AXRole, AXSubrole, AXTitle, AXValue, AXDescription (strings),
        /// AXModal, AXEnabled (bool), AXPosition (double[] {x, y}). Two
        /// pseudo-attributes record what a live scan resolves by identity:
        /// "_isDefault" / "_isCancel" = the window's AXDefaultButton /
        /// AXCancelButton is this element.
        /// </summary>
        public static AxNode FromAttributes(IDictionary<string, object> attributes, params AxNode[] children)
        {
            var n = new AxNode();
            if (attributes != null)
            {
                n.Role = Str(attributes, "AXRole");
                n.Subrole = Str(attributes, "AXSubrole");
                n.Title = Str(attributes, "AXTitle");
                n.Value = Str(attributes, "AXValue");
                n.Description = Str(attributes, "AXDescription");
                n.Modal = Bool(attributes, "AXModal");
                n.Enabled = Bool(attributes, "AXEnabled");
                if (attributes.TryGetValue("AXPosition", out var p) && p is double[] xy && xy.Length >= 2)
                {
                    n.HasPosition = true;
                    n.X = xy[0];
                    n.Y = xy[1];
                }
                n.IsDefaultButton = Bool(attributes, "_isDefault") == true;
                n.IsCancelButton = Bool(attributes, "_isCancel") == true;
            }
            if (children != null) n.Children.AddRange(children.Where(c => c != null));
            return n;
        }

        private static string Str(IDictionary<string, object> a, string k) =>
            a.TryGetValue(k, out var v) && v != null ? v.ToString() : "";

        private static bool? Bool(IDictionary<string, object> a, string k) =>
            a.TryGetValue(k, out var v) && v is bool b ? b : (bool?)null;
    }

    /// <summary>Pure mapping of an accessibility snapshot onto the dialog model — no AX calls, unit-testable anywhere.</summary>
    internal static class AxDialogMapper
    {
        public const int MaxDepth = 6;

        private static readonly string[] ChromeSubroles =
            { "AXCloseButton", "AXMinimizeButton", "AXZoomButton", "AXFullScreenButton", "AXToolbarButton" };

        private static readonly string[] TextRoles = { "AXStaticText", "AXTextArea" };

        internal sealed class Mapped
        {
            public AxNode Node;
            public ModalDialogInfo Info;
            /// <summary>Element nodes aligned with Info.Buttons (same index).</summary>
            public List<AxNode> ButtonNodes = new List<AxNode>();
        }

        /// <summary>True for an element that blocks the editor: a sheet, or a modal window.</summary>
        public static bool IsBlockingDialog(AxNode n)
        {
            if (n == null) return false;
            if (n.Role == "AXSheet") return true;
            if (n.Role != "AXWindow") return false;
            if (n.Modal.HasValue) return n.Modal.Value;
            return n.Subrole == "AXDialog" || n.Subrole == "AXSystemDialog";
        }

        /// <summary>
        /// Blocking dialogs among the application's windows (front-most first,
        /// the order kAXWindowsAttribute uses), including sheets attached to an
        /// ordinary window.
        /// </summary>
        public static List<AxNode> FindDialogNodes(IEnumerable<AxNode> windows)
        {
            var found = new List<AxNode>();
            foreach (var w in windows ?? Enumerable.Empty<AxNode>())
            {
                if (w == null) continue;
                // A sheet on this window blocks it first.
                foreach (var c in w.Children)
                    if (c != null && c.Role == "AXSheet" && !found.Contains(c)) found.Add(c);
                if (IsBlockingDialog(w) && !found.Contains(w)) found.Add(w);
            }
            return found;
        }

        /// <summary>Maps every dialog; one entry per Id (a sheet can be listed both as a window and as a window's child).</summary>
        public static List<Mapped> MapAll(IEnumerable<AxNode> windows, bool packageImportInFlight = false) =>
            FindDialogNodes(windows).Select(d => Map(d, packageImportInFlight)).Where(m => m != null).GroupBy(m => m.Info.Id).Select(g => g.First()).ToList();

        /// <summary>The dialog model, or null for a busy/progress window Unity shows on purpose.</summary>
        public static Mapped Map(AxNode dialog, bool packageImportInFlight = false)
        {
            var texts = new List<string>();
            var buttons = new List<AxNode>();
            foreach (var c in dialog.Children) Walk(c, 1, texts, buttons);

            string title, message;
            if (!string.IsNullOrWhiteSpace(dialog.Title))
            {
                title = dialog.Title.Trim();
                message = string.Join("\n", texts);
            }
            else if (texts.Count > 0)
            {
                title = texts[0];
                message = string.Join("\n", texts.Skip(1));
            }
            else
            {
                title = "";
                message = "";
            }

            // Unity draws an EditorWindow.ShowModal window itself, so it exposes no AXButton.
            if (buttons.Count == 0 && dialog.Role == "AXWindow")
            {
                var windowTitle = string.IsNullOrWhiteSpace(dialog.Title) ? title : dialog.Title.Trim();
                if (UnityModalWindows.IsBusyIndicator(windowTitle)) return null;
                var unityModal = UnityModalWindows.ToInfo("", ModalBackendSelector.MacAx, windowTitle, packageImportInFlight);
                unityModal.Id = "ax-unity:" + Fnv1a64(dialog.Role + "\u001f" + windowTitle).ToString("x16");
                return new Mapped { Node = dialog, Info = unityModal };
            }

            var infos = new List<ModalButtonInfo>();
            var byInfo = new Dictionary<ModalButtonInfo, AxNode>();
            foreach (var b in buttons)
            {
                var label = LabelOf(b);
                var role = ModalDialogs.RoleOf(label);
                // AXCancelButton is semantic (the button Escape triggers), so
                // it may name a role the English word lists cannot.
                if (role == ModalButtonRole.Other && b.IsCancelButton) role = ModalButtonRole.Cancel;
                var info = new ModalButtonInfo
                {
                    Label = label,
                    Role = role,
                    IsDefault = b.IsDefaultButton,
                    IsCancel = b.IsCancelButton,
                    Top = b.HasPosition ? (int)Math.Round(b.Y) : 0,
                    Left = b.HasPosition ? (int)Math.Round(b.X) : 0
                };
                infos.Add(info);
                byInfo[info] = b;
            }
            ModalDialogs.SortIntoReadingOrder(infos);

            var result = new ModalDialogInfo
            {
                Present = true,
                Source = ModalBackendSelector.MacAx,
                Title = title,
                Message = message,
                Buttons = infos
            };
            result.Kind = ModalDialogs.Classify(result.Title, result.Message, result.Labels);
            result.Paths = ModalDialogs.ExtractPaths(result.Message);
            result.Subject = ModalDialogs.SubjectOf(result.Paths);
            result.Id = IdOf(dialog.Role, result);

            return new Mapped { Node = dialog, Info = result, ButtonNodes = infos.Select(i => byInfo[i]).ToList() };
        }

        private static void Walk(AxNode n, int depth, List<string> texts, List<AxNode> buttons)
        {
            if (n == null) return;
            if (n.Role == "AXSheet") return; // a nested sheet is its own dialog
            if (n.Role == "AXButton")
            {
                if (ChromeSubroles.Contains(n.Subrole)) return;
                if (n.Enabled == false) return;
                if (LabelOf(n).Length == 0) return;
                buttons.Add(n);
                return;
            }
            if (TextRoles.Contains(n.Role))
            {
                var t = (string.IsNullOrWhiteSpace(n.Value) ? n.Title : n.Value) ?? "";
                t = t.Replace("\r\n", "\n").Replace('\r', '\n').Trim();
                if (t.Length > 0) texts.Add(t);
                return;
            }
            if (depth >= MaxDepth) return;
            foreach (var c in n.Children) Walk(c, depth + 1, texts, buttons);
        }

        internal static string LabelOf(AxNode b)
        {
            var label = !string.IsNullOrWhiteSpace(b.Title) ? b.Title : b.Description;
            return (label ?? "").Trim();
        }

        /// <summary>Stable while the dialog's content is unchanged (AX has no handle that survives a scan).</summary>
        internal static string IdOf(string role, ModalDialogInfo info)
        {
            var key = (role ?? "") + "\u001f" + info.Title + "\u001f" + info.Message + "\u001f" + string.Join("\u001e", info.Labels);
            return "ax:" + Fnv1a64(key).ToString("x16");
        }

        internal static ulong Fnv1a64(string s)
        {
            const ulong offset = 14695981039346656037UL;
            const ulong prime = 1099511628211UL;
            var hash = offset;
            foreach (var b in Encoding.UTF8.GetBytes(s ?? ""))
            {
                hash ^= b;
                hash *= prime;
            }
            return hash;
        }
    }

    /// <summary>
    /// The live AX side. Selected only on macOS; never call from the main thread.
    /// </summary>
    internal sealed class MacAxModalBackend : IModalBackend
    {
        public const string PermissionCode = "ACCESSIBILITY_PERMISSION_REQUIRED";

        private const string AppServices = "/System/Library/Frameworks/ApplicationServices.framework/ApplicationServices";
        private const string CoreFoundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";

        private const int MaxNodes = 800;
        /// <summary>Per-element AX messaging timeout (the system default is ~6 s).</summary>
        internal const float MessagingTimeoutSeconds = 0.75f;
        private const int kAXErrorFailure = -25200;
        private const int kAXErrorCannotComplete = -25204;

        private const string LibSystem = "/usr/lib/libSystem.B.dylib";
        /// <summary>Process environment marker: the permission prompt runs once per editor process, not once per domain reload.</summary>
        private const string PromptedEnv = "UNITY_MCP_AX_PERMISSION_REQUESTED";

        private static readonly object s_Lock = new object();
        private readonly int _pid;
        private readonly bool _requestPermission;

        /// <param name="requestPermission">Answer mode: ask macOS once to add the editor to the Accessibility list when it lacks the permission.</param>
        public MacAxModalBackend(bool requestPermission = false)
        {
            using var proc = System.Diagnostics.Process.GetCurrentProcess();
            _pid = proc.Id;
            _requestPermission = requestPermission;
        }

        public string Name => ModalBackendSelector.MacAx;
        public bool Experimental => false;
        public bool Authoritative => false;
        public bool CanPressButtons => true;

        public ModalBackendHealth Probe()
        {
            try
            {
                if (AXIsProcessTrusted()) return ModalBackendHealth.Healthy;
                var responsible = ResponsiblePid(_pid);
                var own = responsible <= 0 || responsible == _pid;
                // Only for the editor itself: a prompt for the parent app would offer that whole app control of the Mac.
                if (own && _requestPermission && Environment.GetEnvironmentVariable(PromptedEnv) != "1")
                {
                    Environment.SetEnvironmentVariable(PromptedEnv, "1");
                    if (RequestPermission()) return ModalBackendHealth.Healthy;
                }
                return PermissionProblem(_pid, responsible, own ? "" : PathOf(responsible), PathOf(_pid), SafeCurrentDirectory());
            }
            catch (Exception ex) when (ex is DllNotFoundException || ex is EntryPointNotFoundException)
            {
                return ModalBackendHealth.Problem(ModalBackendSelector.CodeNotSupported,
                    "The Accessibility API (ApplicationServices.framework) could not be loaded: " + ex.Message, "");
            }
        }

        /// <summary>What to tell the user when the editor lacks the permission; names the app macOS checks instead when another app started the editor.</summary>
        internal static ModalBackendHealth PermissionProblem(int ownPid, int responsiblePid, string responsiblePath, string ownPath, string projectPath)
        {
            var unity = AppBundleOf(ownPath);
            if (unity.Length == 0) unity = "/Applications/Unity/Hub/Editor/<version>/Unity.app";
            var listIt = $"(if it is not listed, add it with the '+' button below the list: {unity})";
            if (responsiblePid <= 0 || responsiblePid == ownPid || string.IsNullOrEmpty(responsiblePath))
                return ModalBackendHealth.Problem(PermissionCode,
                    "macOS has not granted the Unity editor the Accessibility permission, which the Accessibility API needs even to read the editor's own dialogs.",
                    $"Open System Settings > Privacy & Security > Accessibility and switch on Unity {listIt}. The running editor picks it up within seconds; no restart is needed.");

            var parent = AppBundleOf(responsiblePath);
            if (parent.Length == 0) parent = responsiblePath;
            var name = System.IO.Path.GetFileNameWithoutExtension(parent);
            var project = string.IsNullOrEmpty(projectPath) ? "<project>" : projectPath;
            return ModalBackendHealth.Problem(PermissionCode,
                $"This editor was started by {name} ({parent}) as its child process, so macOS checks {name}'s Accessibility permission for it, not Unity's, and {name} does not have it. The Accessibility API needs it even to read the editor's own dialogs.",
                $"Either switch on {name} under System Settings > Privacy & Security > Accessibility (that lets every program {name} starts control this Mac), or quit the editor and start it on its own so Unity's permission applies, e.g. from a terminal: open -n -a \"{unity}\" --args -projectPath \"{project}\" — and switch on Unity in the same list {listIt}.");
        }

        /// <summary>The .app bundle an executable belongs to, "" when it is in none.</summary>
        internal static string AppBundleOf(string executable)
        {
            if (string.IsNullOrEmpty(executable)) return "";
            var i = executable.LastIndexOf(".app/Contents/MacOS/", StringComparison.Ordinal);
            return i < 0 ? "" : executable.Substring(0, i + 4);
        }

        private static int ResponsiblePid(int pid)
        {
            try { return responsibility_get_pid_responsible_for_pid(pid); }
            catch (Exception ex) when (ex is DllNotFoundException || ex is EntryPointNotFoundException) { return 0; }
        }

        private static string PathOf(int pid)
        {
            if (pid <= 0) return "";
            try
            {
                var buffer = new byte[4096];
                var n = proc_pidpath(pid, buffer, (uint)buffer.Length);
                return n > 0 ? Encoding.UTF8.GetString(buffer, 0, n) : "";
            }
            catch (Exception ex) when (ex is DllNotFoundException || ex is EntryPointNotFoundException) { return ""; }
        }

        private static string SafeCurrentDirectory()
        {
            try { return System.IO.Directory.GetCurrentDirectory(); } catch { return ""; }
        }

        /// <summary>AXIsProcessTrustedWithOptions with the prompt: macOS adds the editor to the Accessibility list and offers to open it.</summary>
        private static bool RequestPermission()
        {
            var cf = dlopen(CoreFoundation, 1);
            if (cf == IntPtr.Zero) return false;
            var keyCallBacks = dlsym(cf, "kCFTypeDictionaryKeyCallBacks");
            var valueCallBacks = dlsym(cf, "kCFTypeDictionaryValueCallBacks");
            var yes = dlsym(cf, "kCFBooleanTrue");
            if (keyCallBacks == IntPtr.Zero || valueCallBacks == IntPtr.Zero || yes == IntPtr.Zero) return false;
            var options = CFDictionaryCreate(IntPtr.Zero, new[] { CfStr("AXTrustedCheckOptionPrompt") }, new[] { Marshal.ReadIntPtr(yes) }, (IntPtr)1, keyCallBacks, valueCallBacks);
            if (options == IntPtr.Zero) return false;
            try { return AXIsProcessTrustedWithOptions(options); }
            finally { CFRelease(options); }
        }

        public List<ModalDialogInfo> Scan()
        {
            lock (s_Lock)
            {
                using var scope = new CfScope();
                return Snapshot(scope).Select(m => m.Info).ToList();
            }
        }

        public ModalPressOutcome PressButton(ModalDialogInfo dialog, ModalButtonInfo button)
        {
            if (dialog == null || button == null) return ModalPressOutcome.Fail("no dialog/button");
            lock (s_Lock)
            {
                using var scope = new CfScope();
                var mapped = Snapshot(scope).FirstOrDefault(m => m.Info.Id == dialog.Id);
                if (mapped == null) return ModalPressOutcome.Fail("the dialog is no longer open (or its content changed)");
                if (button.Index < 0 || button.Index >= mapped.ButtonNodes.Count)
                    return ModalPressOutcome.Fail($"button index {button.Index} no longer exists");
                var node = mapped.ButtonNodes[button.Index];
                if (AxDialogMapper.LabelOf(node) != button.Label)
                    return ModalPressOutcome.Fail($"button {button.Index} is now '{AxDialogMapper.LabelOf(node)}', not '{button.Label}'");
                if (scope.TimedOut) return ModalPressOutcome.Fail("the editor did not answer the Accessibility query in time");
                scope.Bound(node.Element);
                return PressOutcome(AXUIElementPerformAction(node.Element, CfStr("AXPress")));
            }
        }

        // A press that ends the modal session comes back as kAXErrorFailure (or a timeout) on 6000.6 although the button took effect.
        internal static ModalPressOutcome PressOutcome(int err)
        {
            if (err == 0) return ModalPressOutcome.Ok("AXPress");
            var error = "AXUIElementPerformAction(AXPress) failed: " + AxErrorName(err);
            return err == kAXErrorFailure || err == kAXErrorCannotComplete ? ModalPressOutcome.Uncertain("AXPress", error) : ModalPressOutcome.Fail(error);
        }

        /// <summary>Unused: key intents map onto AXDefaultButton / AXCancelButton buttons (NativeDialogs.ButtonForKey).</summary>
        public ModalPressOutcome PressKey(ModalDialogInfo dialog, string key) =>
            ModalPressOutcome.Fail("the macos-ax backend answers by button; key intents are mapped onto the dialog's default/cancel button first");

        // ── Snapshot ────────────────────────────────────────────────────

        private List<AxDialogMapper.Mapped> Snapshot(CfScope scope)
        {
            var app = AXUIElementCreateApplication(_pid);
            if (app == IntPtr.Zero) return new List<AxDialogMapper.Mapped>();
            scope.Add(app);

            var windowsArray = CopyAttribute(app, "AXWindows", scope);
            if (windowsArray == IntPtr.Zero || CFGetTypeID(windowsArray) != CFArrayGetTypeID())
                return new List<AxDialogMapper.Mapped>();

            var budget = new[] { MaxNodes };
            var windows = new List<AxNode>();
            var count = CFArrayGetCount(windowsArray);
            for (long i = 0; i < count; i++)
            {
                var element = CFArrayGetValueAtIndex(windowsArray, (IntPtr)i);
                if (element == IntPtr.Zero) continue;
                var window = ReadNode(element, scope, budget);
                // Only descend fully into windows that are dialogs; for the rest
                // look one level down for an attached sheet.
                var deep = AxDialogMapper.IsBlockingDialog(window);
                foreach (var child in ReadChildren(element, scope, budget))
                {
                    if (deep || child.Role == "AXSheet")
                    {
                        ReadSubtree(child, 2, scope, budget);
                        window.Children.Add(child);
                    }
                }
                windows.Add(window);
            }

            foreach (var d in AxDialogMapper.FindDialogNodes(windows)) MarkDefaultAndCancel(d, scope);
            // A query timed out: the tree is partial (a dialog without its
            // buttons, say) — report nothing rather than something wrong.
            if (scope.TimedOut) return new List<AxDialogMapper.Mapped>();
            return AxDialogMapper.MapAll(windows, LongOperations.PackageImport);
        }

        private void ReadSubtree(AxNode node, int depth, CfScope scope, int[] budget)
        {
            if (depth > AxDialogMapper.MaxDepth || node.Role == "AXButton" || node.Role == "AXStaticText") return;
            foreach (var child in ReadChildren(node.Element, scope, budget))
            {
                ReadSubtree(child, depth + 1, scope, budget);
                node.Children.Add(child);
            }
        }

        private IEnumerable<AxNode> ReadChildren(IntPtr element, CfScope scope, int[] budget)
        {
            var result = new List<AxNode>();
            var array = CopyAttribute(element, "AXChildren", scope);
            if (array == IntPtr.Zero || CFGetTypeID(array) != CFArrayGetTypeID()) return result;
            var count = CFArrayGetCount(array);
            for (long i = 0; i < count && budget[0] > 0; i++)
            {
                var child = CFArrayGetValueAtIndex(array, (IntPtr)i);
                if (child != IntPtr.Zero) result.Add(ReadNode(child, scope, budget));
            }
            return result;
        }

        private AxNode ReadNode(IntPtr element, CfScope scope, int[] budget)
        {
            budget[0]--;
            var node = new AxNode
            {
                Element = element,
                Role = ReadString(element, "AXRole", scope),
                Subrole = ReadString(element, "AXSubrole", scope),
                Title = ReadString(element, "AXTitle", scope)
            };
            if (node.Role == "AXWindow" || node.Role == "AXSheet")
                node.Modal = ReadBool(element, "AXModal", scope);
            if (node.Role == "AXStaticText" || node.Role == "AXTextArea")
                node.Value = ReadString(element, "AXValue", scope);
            if (node.Role == "AXButton")
            {
                node.Description = ReadString(element, "AXDescription", scope);
                node.Enabled = ReadBool(element, "AXEnabled", scope);
                if (ReadPoint(element, "AXPosition", scope, out var x, out var y))
                {
                    node.HasPosition = true;
                    node.X = x;
                    node.Y = y;
                }
            }
            return node;
        }

        private void MarkDefaultAndCancel(AxNode dialog, CfScope scope)
        {
            var def = CopyAttribute(dialog.Element, "AXDefaultButton", scope);
            var cancel = CopyAttribute(dialog.Element, "AXCancelButton", scope);
            if (def == IntPtr.Zero && cancel == IntPtr.Zero) return;
            Visit(dialog, n =>
            {
                if (n.Role != "AXButton" || n.Element == IntPtr.Zero) return;
                if (def != IntPtr.Zero && CFEqual(n.Element, def)) n.IsDefaultButton = true;
                if (cancel != IntPtr.Zero && CFEqual(n.Element, cancel)) n.IsCancelButton = true;
            });
        }

        private static void Visit(AxNode n, Action<AxNode> f)
        {
            f(n);
            foreach (var c in n.Children) Visit(c, f);
        }

        // ── CoreFoundation helpers ──────────────────────────────────────

        /// <summary>Owns every +1 reference a scan creates; releases them together.</summary>
        private sealed class CfScope : IDisposable
        {
            private readonly List<IntPtr> _refs = new List<IntPtr>();
            private readonly HashSet<IntPtr> _bounded = new HashSet<IntPtr>();
            /// <summary>Set by the first query that hit the messaging timeout; every later query is skipped.</summary>
            public bool TimedOut;
            public void Add(IntPtr r) { if (r != IntPtr.Zero) _refs.Add(r); }

            /// <summary>Gives <paramref name="element"/> the short messaging timeout (once per element per scan).</summary>
            public void Bound(IntPtr element)
            {
                if (element == IntPtr.Zero || !_bounded.Add(element)) return;
                AXUIElementSetMessagingTimeout(element, MessagingTimeoutSeconds);
            }
            public void Dispose()
            {
                for (var i = _refs.Count - 1; i >= 0; i--)
                {
                    try { CFRelease(_refs[i]); } catch { }
                }
                _refs.Clear();
            }
        }

        private static readonly Dictionary<string, IntPtr> s_Strings = new Dictionary<string, IntPtr>();

        /// <summary>Interned CFString for an attribute/action name (created once, never released).</summary>
        private static IntPtr CfStr(string s)
        {
            lock (s_Strings)
            {
                if (s_Strings.TryGetValue(s, out var existing)) return existing;
                var bytes = Encoding.UTF8.GetBytes(s);
                var cf = CFStringCreateWithBytes(IntPtr.Zero, bytes, bytes.Length, kCFStringEncodingUTF8, false);
                s_Strings[s] = cf;
                return cf;
            }
        }

        private static IntPtr CopyAttribute(IntPtr element, string attribute, CfScope scope)
        {
            if (element == IntPtr.Zero || scope.TimedOut) return IntPtr.Zero;
            scope.Bound(element);
            var err = AXUIElementCopyAttributeValue(element, CfStr(attribute), out var value);
            if (err == kAXErrorCannotComplete) scope.TimedOut = true;
            if (err != 0 || value == IntPtr.Zero) return IntPtr.Zero;
            scope.Add(value);
            return value;
        }

        private static string ReadString(IntPtr element, string attribute, CfScope scope)
        {
            var v = CopyAttribute(element, attribute, scope);
            return v != IntPtr.Zero && CFGetTypeID(v) == CFStringGetTypeID() ? CfToString(v) : "";
        }

        private static bool? ReadBool(IntPtr element, string attribute, CfScope scope)
        {
            var v = CopyAttribute(element, attribute, scope);
            if (v == IntPtr.Zero || CFGetTypeID(v) != CFBooleanGetTypeID()) return null;
            return CFBooleanGetValue(v);
        }

        private static bool ReadPoint(IntPtr element, string attribute, CfScope scope, out double x, out double y)
        {
            x = y = 0;
            var v = CopyAttribute(element, attribute, scope);
            if (v == IntPtr.Zero || CFGetTypeID(v) != AXValueGetTypeID()) return false;
            if (!AXValueGetValue(v, kAXValueCGPointType, out var p)) return false;
            x = p.X;
            y = p.Y;
            return true;
        }

        private static string CfToString(IntPtr cfString)
        {
            var length = CFStringGetLength(cfString);
            if (length <= 0) return "";
            var buffer = Marshal.AllocHGlobal((IntPtr)(length * 2));
            try
            {
                CFStringGetCharacters(cfString, new CFRange { Location = 0, Length = length }, buffer);
                return Marshal.PtrToStringUni(buffer, (int)length);
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }

        internal static string AxErrorName(int err)
        {
            switch (err)
            {
                case 0: return "success";
                case -25200: return "kAXErrorFailure";
                case -25201: return "kAXErrorIllegalArgument";
                case -25202: return "kAXErrorInvalidUIElement";
                case -25204: return "kAXErrorCannotComplete (the editor did not answer in time)";
                case -25205: return "kAXErrorAttributeUnsupported";
                case -25206: return "kAXErrorActionUnsupported";
                case -25211: return "kAXErrorAPIDisabled (Accessibility permission missing)";
                case -25212: return "kAXErrorNoValue";
                default: return "AXError " + err;
            }
        }

        // ── P/Invoke ────────────────────────────────────────────────────

        private const uint kCFStringEncodingUTF8 = 0x08000100;
        private const int kAXValueCGPointType = 1;

        [StructLayout(LayoutKind.Sequential)]
        private struct CFRange { public long Location; public long Length; }

        [StructLayout(LayoutKind.Sequential)]
        private struct CGPoint { public double X; public double Y; }

        [DllImport(AppServices)]
        [return: MarshalAs(UnmanagedType.I1)]
        private static extern bool AXIsProcessTrusted();

        [DllImport(AppServices)]
        [return: MarshalAs(UnmanagedType.I1)]
        private static extern bool AXIsProcessTrustedWithOptions(IntPtr options);

        [DllImport(CoreFoundation)]
        private static extern IntPtr CFDictionaryCreate(IntPtr allocator, IntPtr[] keys, IntPtr[] values, IntPtr numValues, IntPtr keyCallBacks, IntPtr valueCallBacks);

        [DllImport(LibSystem)]
        private static extern int responsibility_get_pid_responsible_for_pid(int pid);

        [DllImport(LibSystem)]
        private static extern int proc_pidpath(int pid, byte[] buffer, uint bufferSize);

        [DllImport(LibSystem)]
        private static extern IntPtr dlopen(string path, int mode);

        [DllImport(LibSystem)]
        private static extern IntPtr dlsym(IntPtr handle, string symbol);

        [DllImport(AppServices)]
        private static extern IntPtr AXUIElementCreateApplication(int pid);

        [DllImport(AppServices)]
        private static extern int AXUIElementSetMessagingTimeout(IntPtr element, float timeoutInSeconds);

        [DllImport(AppServices)]
        private static extern int AXUIElementCopyAttributeValue(IntPtr element, IntPtr attribute, out IntPtr value);

        [DllImport(AppServices)]
        private static extern int AXUIElementPerformAction(IntPtr element, IntPtr action);

        [DllImport(AppServices)]
        private static extern IntPtr AXValueGetTypeID();

        [DllImport(AppServices)]
        [return: MarshalAs(UnmanagedType.I1)]
        private static extern bool AXValueGetValue(IntPtr value, int type, out CGPoint point);

        [DllImport(CoreFoundation)]
        private static extern void CFRelease(IntPtr cf);

        [DllImport(CoreFoundation)]
        private static extern IntPtr CFGetTypeID(IntPtr cf);

        [DllImport(CoreFoundation)]
        [return: MarshalAs(UnmanagedType.I1)]
        private static extern bool CFEqual(IntPtr a, IntPtr b);

        [DllImport(CoreFoundation)]
        private static extern IntPtr CFStringGetTypeID();

        [DllImport(CoreFoundation)]
        private static extern IntPtr CFArrayGetTypeID();

        [DllImport(CoreFoundation)]
        private static extern IntPtr CFBooleanGetTypeID();

        [DllImport(CoreFoundation)]
        [return: MarshalAs(UnmanagedType.I1)]
        private static extern bool CFBooleanGetValue(IntPtr boolean);

        [DllImport(CoreFoundation)]
        private static extern long CFArrayGetCount(IntPtr array);

        [DllImport(CoreFoundation)]
        private static extern IntPtr CFArrayGetValueAtIndex(IntPtr array, IntPtr index);

        [DllImport(CoreFoundation)]
        private static extern long CFStringGetLength(IntPtr str);

        [DllImport(CoreFoundation)]
        private static extern void CFStringGetCharacters(IntPtr str, CFRange range, IntPtr buffer);

        [DllImport(CoreFoundation)]
        private static extern IntPtr CFStringCreateWithBytes(IntPtr allocator, byte[] bytes, long numBytes, uint encoding,
            [MarshalAs(UnmanagedType.I1)] bool isExternalRepresentation);
    }
}

#endif
