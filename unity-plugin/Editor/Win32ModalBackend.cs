// Win32ModalBackend — the Windows implementation of IModalBackend, moved
// unchanged in behaviour out of EditorModalWatchdog when the platform seam was
// introduced. Verified on real editors (6000.3.12f1, 6000.6.4f1).
//
// A blocking modal is a visible native dialog (#32770) owned by this process
// WHILE its owner window is disabled (modal dialogs disable their owner — this
// distinguishes them from progress bars). Win32 window inspection and
// PostMessage(BM_CLICK) work fine while the main thread sits in the modal's
// message loop, which is what lets manage_dialog answer a wedged editor.
//
// Unity-drawn modals. EditorWindow.ShowModal (Package Manager's "Unofficial
// Unity source" prompt, many package/importer prompts) is NOT a #32770: Unity
// draws it in one of its own container windows. The buttons are not native
// controls, so it cannot be answered — but it can be SEEN: while it runs,
// the main editor window is disabled (IsWindowEnabled == false), which an
// ordinary floating/utility editor window never causes. Such a window is
// reported as kind "unity-modal", answerable:false (Win32ModalClassifier);
// Unity 6.6's package trust prompt ("Missing signature") additionally gets
// category "package_trust" + securityPrompt, a decision left to the user.
//
// Window text is read with SendMessageTimeout(WM_GETTEXT, SMTO_ABORTIFHUNG,
// 500 ms) rather than GetWindowText: a cross-thread WM_GETTEXT to a window
// whose thread is hung would otherwise block the scanning thread forever.
//
// Compiled on every platform (DllImport binds lazily, at first call) but only
// ever constructed on Windows — see ModalBackendSelector.

#if UNITY_EDITOR

using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;

namespace UnityMCP
{
    /// <summary>The facts about one top-level window of the editor process that decide whether it is a Unity-drawn modal.</summary>
    internal sealed class Win32TopWindow
    {
        public long Handle;
        public string Title = "";
        public string ClassName = "";
        /// <summary>GW_OWNER; 0 when unowned.</summary>
        public long Owner;
        /// <summary>IsWindowEnabled(owner); true when unowned.</summary>
        public bool OwnerEnabled = true;
        public bool Visible = true;
        public bool Enabled = true;
    }

    /// <summary>Pure decision: which top-level window (if any) is a Unity-drawn modal. Unit-testable anywhere.</summary>
    internal static class Win32ModalClassifier
    {
        public const string DialogClass = "#32770";

        /// <summary>System helper windows that are never a dialog.</summary>
        private static readonly string[] IgnoredClasses =
            { "IME", "MSCTFIME UI", "tooltips_class32", "#32768", "ComboLBox", "SysShadow", "Ghost", "ConsoleWindowClass" };

        public static bool IsBusyIndicator(string title) => UnityModalWindows.IsBusyIndicator(title);

        /// <summary>
        /// The Unity-drawn modal among <paramref name="windows"/> (the
        /// editor's visible top-level windows in Z-order, front first), or
        /// null. Only while the main editor window is DISABLED — the one
        /// signal a modal loop gives and a normal floating/utility window
        /// (owned by the main window, which stays enabled) does not. A
        /// candidate is enabled, visible, not the main window, not a native
        /// #32770 dialog (the regular scan handles those), not a system
        /// helper or busy indicator, and owned by a disabled window — or
        /// unowned with a title. Preference: the foreground window, then
        /// owned candidates, then Z-order.
        /// </summary>
        public static Win32TopWindow FindUnityModal(IList<Win32TopWindow> windows, long mainWindow, bool mainEnabled, long foreground = 0)
        {
            if (windows == null || mainWindow == 0 || mainEnabled) return null;

            var candidates = windows.Where(w =>
                w != null && w.Visible && w.Enabled &&
                w.Handle != mainWindow &&
                w.ClassName != DialogClass &&
                !IgnoredClasses.Contains(w.ClassName) &&
                (w.ClassName ?? "").IndexOf("Tooltip", StringComparison.OrdinalIgnoreCase) < 0 &&
                (w.ClassName ?? "").IndexOf("Popup", StringComparison.OrdinalIgnoreCase) < 0 &&
                !IsBusyIndicator(w.Title) &&
                (w.Owner != 0 ? !w.OwnerEnabled : !string.IsNullOrWhiteSpace(w.Title))).ToList();
            if (candidates.Count == 0) return null;

            return candidates.FirstOrDefault(w => foreground != 0 && w.Handle == foreground)
                   ?? candidates.FirstOrDefault(w => w.Owner != 0)
                   ?? candidates[0];
        }

        /// <summary>The dialog model for a Unity-drawn modal window (<see cref="UnityModalWindows.ToInfo"/>).</summary>
        public static ModalDialogInfo ToInfo(Win32TopWindow w, bool packageImportInFlight = false)
        {
            var info = UnityModalWindows.ToInfo("win32-unity:0x" + w.Handle.ToString("x"), ModalBackendSelector.Win32, w.Title, packageImportInFlight);
            info.NativeId = w.Handle;
            return info;
        }
    }

    internal sealed class Win32ModalBackend : IModalBackend
    {
        public string Name => ModalBackendSelector.Win32;
        public bool Experimental => false;
        public bool Authoritative => true;
        public bool CanPressButtons => true;

        private readonly int _pid;

        public Win32ModalBackend()
        {
            using var proc = System.Diagnostics.Process.GetCurrentProcess();
            _pid = proc.Id;
        }

        public ModalBackendHealth Probe() => ModalBackendHealth.Healthy;

        public List<ModalDialogInfo> Scan()
        {
            var result = new List<ModalDialogInfo>();
            var dlg = FindBlockingModalDialog(_pid, out var progress);
            if (dlg != null)
            {
                result.Add(dlg);
                return result;
            }
            // Only when no native dialog explains the disabled main window.
            var unityModal = FindUnityModal(_pid);
            if (unityModal != null) result.Add(Win32ModalClassifier.ToInfo(unityModal, LongOperations.PackageImport));
            else if (progress != null) result.Add(progress);
            return result;
        }

        public ModalPressOutcome PressButton(ModalDialogInfo dialog, ModalButtonInfo button)
        {
            if (button == null || button.Handle == IntPtr.Zero)
                return ModalPressOutcome.Fail("the button has no window handle");
            return PostMessage(button.Handle, BM_CLICK, IntPtr.Zero, IntPtr.Zero)
                ? ModalPressOutcome.Ok("BM_CLICK")
                : ModalPressOutcome.Fail("PostMessage(BM_CLICK) failed (error " + Marshal.GetLastWin32Error() + ")");
        }

        /// <summary>
        /// Never reached through NativeDialogs (this backend presses buttons;
        /// key intents are mapped onto a button first). Implemented for
        /// completeness: Win32 dialog key handling maps Escape to IDCANCEL,
        /// which on Unity's save prompt is the DON'T SAVE button (control ids
        /// follow DisplayDialogComplex's parameter slots), so this refuses.
        /// </summary>
        public ModalPressOutcome PressKey(ModalDialogInfo dialog, string key) =>
            ModalPressOutcome.Fail("the win32 backend answers by button; key intents are mapped onto a button first");

        /// <summary>Reads everything a client needs to decide, straight off the dialog window.</summary>
        private static ModalDialogInfo Read(IntPtr dlg)
        {
            var info = new ModalDialogInfo
            {
                Present = true,
                Id = "win32:0x" + dlg.ToInt64().ToString("x"),
                Source = ModalBackendSelector.Win32,
                NativeId = dlg.ToInt64(),
                Title = GetWindowTextSafe(dlg),
                Message = CollectBodyText(dlg),
                Buttons = CollectButtons(dlg)
            };
            if (info.IsCompilerProgress)
            {
                // CollectButtons lists only named push buttons. A checkbox, an
                // unnamed button or an editable choice is still an interactive dialog.
                EnumChildWindows(dlg, (child, _) =>
                {
                    if (!IsWindowVisible(child) || !IsWindowEnabled(child)) return true;
                    var cls = GetClassNameSafe(child);
                    if (cls != "Button" && cls != "ComboBox" && cls != "ListBox" &&
                        (cls != "Edit" || (GetWindowLong(child, GWL_STYLE) & 0x0800) != 0)) return true;
                    info.HasInteractiveControl = true;
                    return false;
                }, IntPtr.Zero);
            }
            info.Kind = ModalDialogs.Classify(info.Title, info.Message, info.Labels);
            info.Paths = ModalDialogs.ExtractPaths(info.Message);
            info.Subject = ModalDialogs.SubjectOf(info.Paths);
            return info;
        }

        // ── Win32 window inspection ─────────────────────────────────────

        /// <summary>
        /// Returns a visible native dialog (#32770) belonging to this process
        /// whose owner window is disabled — the definitive sign of a modal
        /// loop. Process.MainWindowHandle is NOT used — it can point at the
        /// dialog itself when the dialog has focus.
        /// </summary>
        private static ModalDialogInfo FindBlockingModalDialog(int pid, out ModalDialogInfo progress)
        {
            ModalDialogInfo found = null;
            ModalDialogInfo compiler = null;
            EnumWindows((hWnd, _) =>
            {
                if (!IsWindowVisible(hWnd)) return true;
                GetWindowThreadProcessId(hWnd, out uint windowPid);
                if (windowPid != pid) return true;
                if (GetClassNameSafe(hWnd) != "#32770") return true;

                var owner = GetWindow(hWnd, GW_OWNER);
                var blocking = owner != IntPtr.Zero && !IsWindowEnabled(owner);
                if (blocking || GetWindowTextSafe(hWnd) == "Compiling Scripts")
                {
                    var info = Read(hWnd);
                    if (info.IsCompilerProgress) compiler = info;
                    else if (blocking)
                    {
                        found = info;
                        return false;
                    }
                }
                return true;
            }, IntPtr.Zero);
            progress = compiler;
            return found;
        }

        /// <summary>
        /// The Unity-drawn modal window of this process, if any: every visible
        /// top-level window of the process, in Z-order, judged by
        /// <see cref="Win32ModalClassifier.FindUnityModal"/>. Cheap when the
        /// main window is enabled (the normal case): titles are read only
        /// once the main window is found disabled.
        /// </summary>
        private Win32TopWindow FindUnityModal(int pid)
        {
            var main = MainEditorWindow(pid);
            if (main == IntPtr.Zero || IsWindowEnabled(main)) return null;

            var windows = new List<Win32TopWindow>();
            EnumWindows((hWnd, _) =>
            {
                if (!IsWindowVisible(hWnd)) return true;
                GetWindowThreadProcessId(hWnd, out uint windowPid);
                if (windowPid != pid) return true;
                var owner = GetWindow(hWnd, GW_OWNER);
                windows.Add(new Win32TopWindow
                {
                    Handle = hWnd.ToInt64(),
                    ClassName = GetClassNameSafe(hWnd),
                    Owner = owner.ToInt64(),
                    OwnerEnabled = owner == IntPtr.Zero || IsWindowEnabled(owner),
                    Visible = true,
                    Enabled = IsWindowEnabled(hWnd)
                });
                return true;
            }, IntPtr.Zero);

            // Titles only for plausible candidates (each read is a message to the window's thread).
            foreach (var w in windows)
                if (w.Handle != main.ToInt64() && w.Enabled && w.ClassName != Win32ModalClassifier.DialogClass)
                    w.Title = GetWindowTextSafe((IntPtr)w.Handle);

            return Win32ModalClassifier.FindUnityModal(windows, main.ToInt64(), mainEnabled: false, GetForegroundWindow().ToInt64());
        }

        private IntPtr _mainWindow;

        /// <summary>
        /// The main editor window: unowned, visible, not a #32770, of this
        /// process. Process.MainWindowHandle is only a hint — it can name the
        /// dialog itself while that has focus — so it is validated, and when
        /// it does not qualify the largest unowned Unity container window
        /// is used. Cached while it remains valid.
        /// </summary>
        private IntPtr MainEditorWindow(int pid)
        {
            if (IsMainCandidate(_mainWindow, pid)) return _mainWindow;
            _mainWindow = IntPtr.Zero;
            try
            {
                using var proc = System.Diagnostics.Process.GetCurrentProcess();
                var hint = proc.MainWindowHandle;
                if (IsMainCandidate(hint, pid) && GetClassNameSafe(hint) == UnityContainerClass) return _mainWindow = hint;
            }
            catch { }

            var best = IntPtr.Zero;
            long bestArea = -1;
            EnumWindows((hWnd, _) =>
            {
                if (!IsMainCandidate(hWnd, pid) || GetClassNameSafe(hWnd) != UnityContainerClass) return true;
                GetWindowRect(hWnd, out var r);
                long area = (long)(r.Right - r.Left) * (r.Bottom - r.Top);
                if (area > bestArea) { bestArea = area; best = hWnd; }
                return true;
            }, IntPtr.Zero);
            return _mainWindow = best;
        }

        private const string UnityContainerClass = "UnityContainerWndClass";

        private static bool IsMainCandidate(IntPtr hWnd, int pid)
        {
            if (hWnd == IntPtr.Zero || !IsWindow(hWnd) || !IsWindowVisible(hWnd)) return false;
            GetWindowThreadProcessId(hWnd, out uint windowPid);
            if (windowPid != pid) return false;
            if (GetWindow(hWnd, GW_OWNER) != IntPtr.Zero) return false;
            return GetClassNameSafe(hWnd) != Win32ModalClassifier.DialogClass;
        }

        /// <summary>
        /// The dialog's body text. Verified against Unity 6.3 (6000.3.12f1):
        /// the message of "Scene(s) Have Been Modified" lives in an **Edit**
        /// control (ctrlId 1019); the only Static child is the empty icon
        /// placeholder. Both classes are read.
        /// </summary>
        private static string CollectBodyText(IntPtr parent)
        {
            var sb = new StringBuilder();
            EnumChildWindows(parent, (hWnd, _) =>
            {
                var cls = GetClassNameSafe(hWnd);
                if (cls != "Static" && cls != "Edit") return true;

                // Edit controls hold the whole message (a long asset list on
                // the save prompt), so allow more than a title's worth.
                var text = GetWindowTextSafe(hWnd, cls == "Edit" ? 16384 : 4096);
                if (!string.IsNullOrWhiteSpace(text))
                {
                    if (sb.Length > 0) sb.Append('\n');
                    // Edit controls hand back CRLF; normalize so line-based
                    // path extraction and single-line logging behave.
                    sb.Append(text.Replace("\r\n", "\n").Replace('\r', '\n').Trim());
                }
                return true;
            }, IntPtr.Zero);
            return sb.ToString();
        }

        /// <summary>
        /// Every visible push button, ordered as it APPEARS (top-to-bottom,
        /// then left-to-right), with the language-independent facts about it.
        /// Unity 6.3's save prompt draws Save | Cancel | Don't Save — position
        /// implies nothing about intent; read the labels.
        /// </summary>
        private static List<ModalButtonInfo> CollectButtons(IntPtr parent)
        {
            var buttons = new List<ModalButtonInfo>();
            EnumChildWindows(parent, (hWnd, _) =>
            {
                if (GetClassNameSafe(hWnd) != "Button" || !IsWindowVisible(hWnd)) return true;

                // Skip check boxes / radio buttons: only push buttons dismiss
                // the dialog. Unity's prompt uses plain BS_PUSHBUTTON for all
                // three — including the one Enter triggers.
                var style = GetWindowLong(hWnd, GWL_STYLE);
                var type = style & BS_TYPEMASK;
                if (type != BS_PUSHBUTTON && type != BS_DEFPUSHBUTTON) return true;

                var label = GetWindowTextSafe(hWnd).Replace("&", "").Trim();
                if (string.IsNullOrEmpty(label)) return true;

                GetWindowRect(hWnd, out var rect);
                buttons.Add(new ModalButtonInfo
                {
                    Label = label,
                    Role = ModalDialogs.RoleOf(label),
                    IsDefault = type == BS_DEFPUSHBUTTON,
                    ControlId = GetDlgCtrlID(hWnd),
                    Handle = hWnd,
                    Top = rect.Top,
                    Left = rect.Left
                });
                return true;
            }, IntPtr.Zero);

            ModalDialogs.SortIntoReadingOrder(buttons);
            return buttons;
        }

        private static string GetClassNameSafe(IntPtr hWnd)
        {
            var sb = new StringBuilder(64);
            return GetClassName(hWnd, sb, sb.Capacity) > 0 ? sb.ToString() : "";
        }

        /// <summary>Upper bound for one WM_GETTEXT round trip.</summary>
        private const uint TextTimeoutMs = 500;

        private static string GetWindowTextSafe(IntPtr hWnd, int capacity = 1024)
        {
            // WM_GETTEXT to a window of this process is a cross-thread
            // SendMessage answered by the window's own thread. A modal loop
            // pumps messages, so it is answered while "blocked" — but a HUNG
            // thread would block GetWindowText forever. SMTO_ABORTIFHUNG +
            // a timeout bound every read; a timed-out read is just "".
            var sb = new StringBuilder(capacity);
            var ok = SendMessageTimeout(hWnd, WM_GETTEXT, (IntPtr)sb.Capacity, sb,
                SMTO_ABORTIFHUNG | SMTO_BLOCK, TextTimeoutMs, out var copied);
            if (ok == IntPtr.Zero || copied == IntPtr.Zero) return "";
            return sb.ToString();
        }

        // ── P/Invoke ────────────────────────────────────────────────────

        private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        private const uint BM_CLICK = 0x00F5;
        private const uint GW_OWNER = 4;
        private const int GWL_STYLE = -16;
        private const int BS_PUSHBUTTON = 0x0000;
        private const int BS_DEFPUSHBUTTON = 0x0001;
        private const int BS_TYPEMASK = 0x000F;

        [DllImport("user32.dll")]
        private static extern bool EnumWindows(EnumWindowsProc proc, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern bool EnumChildWindows(IntPtr hWnd, EnumWindowsProc proc, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);

        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool IsWindowEnabled(IntPtr hWnd);

        [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
        private static extern int GetWindowLong(IntPtr hWnd, int index);

        [DllImport("user32.dll")]
        private static extern int GetDlgCtrlID(IntPtr hWnd);

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT { public int Left, Top, Right, Bottom; }

        [DllImport("user32.dll")]
        private static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);

        [DllImport("user32.dll")]
        private static extern IntPtr GetWindow(IntPtr hWnd, uint cmd);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetClassName(IntPtr hWnd, StringBuilder sb, int maxCount);

        private const uint WM_GETTEXT = 0x000D;
        private const uint SMTO_BLOCK = 0x0001;
        private const uint SMTO_ABORTIFHUNG = 0x0002;

        [DllImport("user32.dll", EntryPoint = "SendMessageTimeoutW", CharSet = CharSet.Unicode)]
        private static extern IntPtr SendMessageTimeout(IntPtr hWnd, uint msg, IntPtr wParam, StringBuilder lParam,
            uint flags, uint timeoutMs, out IntPtr result);

        [DllImport("user32.dll")]
        private static extern bool IsWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
    }
}

#endif
