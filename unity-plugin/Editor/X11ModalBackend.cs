// X11ModalBackend — Linux/X11 implementation of IModalBackend.
//
// *** EXPERIMENTAL — UNTESTED ON REAL HARDWARE. ***
// Written on a Windows-only machine. The pure parts (property decoding,
// dialog classification, XEvent byte layout) are unit-tested on Windows with
// recorded byte arrays; the libX11/libXtst P/Invoke part has only been
// compiled, never run. OFF by default: it runs only when the editor's
// environment sets UNITY_MCP_NATIVE_DIALOGS=detect (report) or =1 (answer)
// (see ModalBackendSelector).
//
// What X11 can and cannot see. Unity's Linux editor is believed to show
// EditorUtility.DisplayDialog* as GTK message dialogs (the editor links
// libgtk-3; the prompts look like GtkMessageDialog) — unverified. GTK draws a
// dialog's label and buttons INSIDE one X11 window, so from X11:
//   * detection works: the dialog is a top-level window of this process
//     (_NET_WM_PID) that the window manager marks modal (_NET_WM_STATE_MODAL,
//     which GTK sets for modal windows), or — for WMs that publish no state at
//     all — a _NET_WM_WINDOW_TYPE_DIALOG with WM_TRANSIENT_FOR;
//   * the TITLE is readable (_NET_WM_NAME / WM_NAME) — it may be empty;
//   * the MESSAGE and BUTTONS are not (no child windows to read). On Unity
//     6000.7+ EditorDialogEvents supplies both; DialogTracker merges them.
//   * answering is by KEY only: Return activates the dialog's default
//     button, Escape its cancel response. Clicking a specific button would
//     need Tab-cycling through GTK's focus chain from an unknown start —
//     a wrong guess on a save prompt discards work — so it is not done.
//     (AT-SPI over D-Bus could read and press GTK buttons; out of scope.)
//
// Keys are delivered with XTest when the dialog really has the input focus
// (after asking the WM to activate it via _NET_ACTIVE_WINDOW), otherwise with
// XSendEvent addressed to the dialog window (GTK3 accepts synthetic key
// events; some toolkits ignore them — reported as `via`).
//
// X errors: Xlib's default error handler EXITS the process, and a window can
// vanish between listing it and reading its properties (BadWindow), so a
// handler that swallows errors on OUR Display is required. The handler is
// process-global and GTK swaps it on the main thread around its own error
// traps; without XInitThreads nothing serializes XSetErrorHandler. So it is
// NEVER swapped from the timer/request thread: EditorModalWatchdog installs
// a chaining handler ONCE on the main thread when the backend starts (errors
// on our Display are counted and swallowed; anything else is forwarded to
// the previous handler, e.g. GDK's) and removes it on the main thread before
// the domain unloads (MCPServer.Stop, beforeAssemblyReload). Without the
// handler the backend refuses to touch X at all.
//
// One X connection is kept open and reused (opening one per scan mutates
// Xlib's global display list every 2 s). When the display cannot be opened,
// retries back off 5 s → 10 s → 20 s → 40 s → 60 s (X11Retry) instead of
// giving up until the next domain reload.
//
// Wayland: not supported (see ModalBackendSelector.LinuxProblem).

#if UNITY_EDITOR

using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace UnityMCP
{
    /// <summary>The X11 facts about one top-level window that decide whether it is a blocking dialog.</summary>
    internal sealed class X11WindowFacts
    {
        public long Window;
        /// <summary>_NET_WM_PID; 0 when unset.</summary>
        public long Pid;
        /// <summary>_NET_WM_WINDOW_TYPE atom names (unknown atoms as "?").</summary>
        public List<string> Types = new List<string>();
        /// <summary>_NET_WM_STATE atom names.</summary>
        public List<string> States = new List<string>();
        /// <summary>True when the window has a _NET_WM_STATE property at all (an EWMH WM manages it).</summary>
        public bool HasStateProperty;
        /// <summary>WM_TRANSIENT_FOR; 0 when unset.</summary>
        public long TransientFor;
        public string Title = "";
    }

    /// <summary>Pure decisions about X11 windows — unit-testable anywhere.</summary>
    internal static class X11DialogClassifier
    {
        public const string TypeDialog = "_NET_WM_WINDOW_TYPE_DIALOG";
        public const string StateModal = "_NET_WM_STATE_MODAL";
        public const string StateHidden = "_NET_WM_STATE_HIDDEN";

        public const long XK_Return = 0xff0d;
        public const long XK_Escape = 0xff1b;

        public static bool IsBlockingDialog(X11WindowFacts f, long ourPid)
        {
            if (f == null || f.Pid == 0 || f.Pid != ourPid) return false;
            if (f.States.Contains(StateHidden)) return false;
            if (f.States.Contains(StateModal)) return true;
            // No EWMH state at all (bare or non-EWMH WM): fall back to the
            // client's own declaration of a transient dialog.
            return !f.HasStateProperty && f.Types.Contains(TypeDialog) && f.TransientFor != 0;
        }

        public static ModalDialogInfo ToInfo(X11WindowFacts f)
        {
            var info = new ModalDialogInfo
            {
                Present = true,
                Id = "x11:0x" + f.Window.ToString("x"),
                Source = ModalBackendSelector.X11,
                NativeId = f.Window,
                Title = (f.Title ?? "").Trim(),
                Message = "",
                TextComplete = false
            };
            info.Kind = ModalDialogs.Classify(info.Title, "", info.Labels);
            return info;
        }

        /// <summary>The X keysym a key intent is sent as; 0 for an unknown intent.</summary>
        public static long KeysymFor(string key)
        {
            switch ((key ?? "").Trim().ToLowerInvariant())
            {
                case ModalKey.Default: return XK_Return;
                case ModalKey.Cancel: return XK_Escape;
                default: return 0;
            }
        }

        public static string KeyName(long keysym) => keysym == XK_Return ? "Return" : keysym == XK_Escape ? "Escape" : "0x" + keysym.ToString("x");
    }

    /// <summary>Back-off schedule for re-opening the X display — pure, unit-tested.</summary>
    internal static class X11Retry
    {
        public const int FirstDelayMs = 5_000;
        public const int MaxDelayMs = 60_000;

        /// <summary>Delay before the next attempt after <paramref name="consecutiveFailures"/> failed opens: 0 → 0, 1 → 5 s, 2 → 10 s, 3 → 20 s, 4 → 40 s, then 60 s.</summary>
        public static int DelayMs(int consecutiveFailures)
        {
            if (consecutiveFailures <= 0) return 0;
            var delay = (long)FirstDelayMs << Math.Min(consecutiveFailures - 1, 10);
            return (int)Math.Min(delay, MaxDelayMs);
        }
    }

    /// <summary>Decoding of XGetWindowProperty results — unit-testable with recorded byte arrays.</summary>
    internal static class X11Props
    {
        /// <summary>
        /// Bytes per item as Xlib RETURNS them (not as they travel on the
        /// wire): format 8 → char, 16 → short, 32 → C long — 8 bytes on LP64
        /// Linux, the classic trap.
        /// </summary>
        public static int ItemSize(int format, int longSize) =>
            format == 8 ? 1 : format == 16 ? 2 : format == 32 ? longSize : 0;

        /// <summary>Numeric items (format 16/32; 8 also accepted), 32-bit values masked to their unsigned range.</summary>
        public static long[] DecodeItems(byte[] raw, int format, int nitems, int longSize = 8)
        {
            var size = ItemSize(format, longSize);
            if (raw == null || size == 0 || nitems <= 0) return new long[0];
            var count = Math.Min(nitems, raw.Length / size);
            var result = new long[count];
            for (var i = 0; i < count; i++)
            {
                var o = i * size;
                switch (size)
                {
                    case 1: result[i] = raw[o]; break;
                    case 2: result[i] = (ushort)(raw[o] | (raw[o + 1] << 8)); break;
                    case 4: result[i] = ReadUInt32(raw, o); break;
                    default: result[i] = ReadUInt32(raw, o); break; // low 32 bits of the LE long
                }
            }
            return result;
        }

        /// <summary>A format-8 text property: UTF-8 (UTF8_STRING) or Latin-1 (STRING); stops at the first NUL.</summary>
        public static string DecodeText(byte[] raw, bool utf8)
        {
            if (raw == null || raw.Length == 0) return "";
            var end = Array.IndexOf(raw, (byte)0);
            var length = end < 0 ? raw.Length : end;
            return utf8
                ? Encoding.UTF8.GetString(raw, 0, length)
                : Latin1(raw, length);
        }

        private static string Latin1(byte[] raw, int length)
        {
            var chars = new char[length];
            for (var i = 0; i < length; i++) chars[i] = (char)raw[i];
            return new string(chars);
        }

        private static long ReadUInt32(byte[] b, int o) =>
            (uint)(b[o] | (b[o + 1] << 8) | (b[o + 2] << 16) | (b[o + 3] << 24));
    }

    /// <summary>
    /// Raw XEvent bytes (LP64 layout: 192-byte union, 8-byte longs/pointers,
    /// little-endian) — built by hand so the layout is unit-testable without
    /// an X server.
    /// </summary>
    internal static class X11EventBytes
    {
        public const int XEventSize = 192;
        public const int KeyPress = 2;
        public const int KeyRelease = 3;
        public const int ClientMessage = 33;

        /// <summary>
        /// XKeyEvent: type@0, serial@8, send_event@16, display@24, window@32,
        /// root@40, subwindow@48, time@56, x@64, y@68, x_root@72, y_root@76,
        /// state@80, keycode@84, same_screen@88.
        /// </summary>
        public static byte[] KeyEvent(int type, long display, long window, long root, uint keycode, uint state = 0)
        {
            var b = new byte[XEventSize];
            WriteInt32(b, 0, type);
            WriteInt64(b, 8, 0);          // serial
            WriteInt32(b, 16, 1);         // send_event
            WriteInt64(b, 24, display);
            WriteInt64(b, 32, window);
            WriteInt64(b, 40, root);
            WriteInt64(b, 48, 0);         // subwindow
            WriteInt64(b, 56, 0);         // time = CurrentTime
            WriteInt32(b, 64, 1);         // x
            WriteInt32(b, 68, 1);         // y
            WriteInt32(b, 72, 1);         // x_root
            WriteInt32(b, 76, 1);         // y_root
            WriteInt32(b, 80, (int)state);
            WriteInt32(b, 84, (int)keycode);
            WriteInt32(b, 88, 1);         // same_screen
            return b;
        }

        /// <summary>
        /// XClientMessageEvent (format 32): type@0, serial@8, send_event@16,
        /// display@24, window@32, message_type@40, format@48, data.l[0..4]@56.
        /// </summary>
        public static byte[] ClientMessageEvent(long display, long window, long messageType, params long[] data)
        {
            var b = new byte[XEventSize];
            WriteInt32(b, 0, ClientMessage);
            WriteInt32(b, 16, 1);
            WriteInt64(b, 24, display);
            WriteInt64(b, 32, window);
            WriteInt64(b, 40, messageType);
            WriteInt32(b, 48, 32);
            for (var i = 0; i < 5 && data != null && i < data.Length; i++)
                WriteInt64(b, 56 + i * 8, data[i]);
            return b;
        }

        internal static void WriteInt32(byte[] b, int o, int v)
        {
            b[o] = (byte)v; b[o + 1] = (byte)(v >> 8); b[o + 2] = (byte)(v >> 16); b[o + 3] = (byte)(v >> 24);
        }

        internal static void WriteInt64(byte[] b, int o, long v)
        {
            for (var i = 0; i < 8; i++) b[o + i] = (byte)(v >> (8 * i));
        }

        internal static long ReadInt64(byte[] b, int o)
        {
            long v = 0;
            for (var i = 7; i >= 0; i--) v = (v << 8) | b[o + i];
            return v;
        }

        internal static int ReadInt32(byte[] b, int o) => b[o] | (b[o + 1] << 8) | (b[o + 2] << 16) | (b[o + 3] << 24);
    }

    /// <summary>
    /// The live libX11 side. EXPERIMENTAL — UNTESTED ON REAL HARDWARE
    /// (compiled on Windows only). Selected only on Linux with an X display.
    /// </summary>
    internal sealed class X11ModalBackend : IModalBackend
    {
        private const string LibX11 = "libX11.so.6";
        private const string LibXtst = "libXtst.so.6";

        private static readonly object s_Lock = new object();
        private readonly long _pid;
        private volatile string _lastError = "";
        private int _libraryState; // 0 unknown, 1 ok, -1 missing

        // The one reused connection (guarded by s_Lock) and the open back-off.
        private static X11Session s_Session;
        private static int s_OpenFailures;
        private static long s_NextOpenAttemptMs;
        private static readonly System.Diagnostics.Stopwatch s_Clock = System.Diagnostics.Stopwatch.StartNew();

        public X11ModalBackend()
        {
            using var proc = System.Diagnostics.Process.GetCurrentProcess();
            _pid = proc.Id;
        }

        public string Name => ModalBackendSelector.X11;
        public bool Experimental => true;
        public bool Authoritative => false;
        public bool CanPressButtons => false;

        public ModalBackendHealth Probe()
        {
            if (_libraryState == 0)
            {
                try { XFree(IntPtr.Zero); _libraryState = 1; } // XFree(NULL) is a no-op that proves the library loads
                catch (Exception ex) when (ex is DllNotFoundException || ex is EntryPointNotFoundException) { _libraryState = -1; _lastError = ex.Message; }
            }
            if (_libraryState < 0)
                return ModalBackendHealth.Problem(ModalBackendSelector.CodeNotSupported,
                    "libX11.so.6 could not be loaded (" + _lastError + ").", "Install the X11 client library (libx11-6) — the editor itself needs it.");
            if (!ErrorTrap.Installed)
                return ModalBackendHealth.Problem(ModalBackendSelector.CodeNotSupported,
                    "The X error handler is not installed (it is installed on the main thread when the MCP server starts with UNITY_MCP_NATIVE_DIALOGS set); without it a vanished window would terminate the editor, so the X11 backend stays idle.",
                    "Restart the MCP server (or the editor) with UNITY_MCP_NATIVE_DIALOGS=detect or =1.");
            var err = _lastError;
            if (!string.IsNullOrEmpty(err) && err.StartsWith("display:", StringComparison.Ordinal))
            {
                var waitMs = Interlocked.Read(ref s_NextOpenAttemptMs) - s_Clock.ElapsedMilliseconds;
                // Past the back-off: report healthy so the next scan retries.
                if (waitMs > 0)
                    return ModalBackendHealth.Problem(ModalBackendSelector.CodeNotSupported,
                        "Cannot connect to the X display " + err.Substring(8) + $" — retrying in {(waitMs + 999) / 1000}s.", "Check DISPLAY in the editor's environment.");
            }
            return ModalBackendHealth.Healthy;
        }

        /// <summary>
        /// Installs the chaining X error handler. MAIN THREAD ONLY (see the
        /// file header). Returns null on success, else why it could not.
        /// </summary>
        internal static string InstallErrorHandler()
        {
            try
            {
                lock (s_Lock) ErrorTrap.Install();
                return null;
            }
            catch (Exception ex) when (ex is DllNotFoundException || ex is EntryPointNotFoundException)
            {
                return "libX11.so.6 could not be loaded (" + ex.Message + ").";
            }
        }

        /// <summary>Closes the shared connection and removes the error handler. MAIN THREAD ONLY.</summary>
        internal static void Shutdown()
        {
            lock (s_Lock)
            {
                try { s_Session?.Close(); } catch { }
                s_Session = null;
                try { ErrorTrap.Remove(); } catch { }
            }
        }

        /// <summary>The shared connection, (re)opened with back-off; null while the display is unreachable. Caller holds s_Lock.</summary>
        private X11Session Session()
        {
            if (s_Session != null) return s_Session;
            var now = s_Clock.ElapsedMilliseconds;
            if (now < Interlocked.Read(ref s_NextOpenAttemptMs)) return null;

            s_Session = X11Session.Open();
            if (s_Session == null)
            {
                s_OpenFailures++;
                Interlocked.Exchange(ref s_NextOpenAttemptMs, now + X11Retry.DelayMs(s_OpenFailures));
                _lastError = "display:" + (Environment.GetEnvironmentVariable("DISPLAY") ?? "(unset)");
                return null;
            }
            s_OpenFailures = 0;
            Interlocked.Exchange(ref s_NextOpenAttemptMs, 0);
            _lastError = "";
            return s_Session;
        }

        public List<ModalDialogInfo> Scan()
        {
            lock (s_Lock)
            {
                if (!ErrorTrap.Installed) return new List<ModalDialogInfo>();
                var x = Session();
                if (x == null) return new List<ModalDialogInfo>();
                x.ResetErrors();
                var result = new List<ModalDialogInfo>();
                foreach (var facts in ReadDialogs(x))
                    result.Add(X11DialogClassifier.ToInfo(facts));
                return result;
            }
        }

        public ModalPressOutcome PressButton(ModalDialogInfo dialog, ModalButtonInfo button) =>
            ModalPressOutcome.Fail("the x11 backend cannot click individual buttons (GTK draws them inside the dialog window); answer with key:'default' or key:'cancel'");

        public ModalPressOutcome PressKey(ModalDialogInfo dialog, string key)
        {
            var keysym = X11DialogClassifier.KeysymFor(key);
            if (keysym == 0) return ModalPressOutcome.Fail($"unknown key intent '{key}'");
            if (dialog == null || dialog.NativeId == 0) return ModalPressOutcome.Fail("no dialog window");

            lock (s_Lock)
            {
                if (!ErrorTrap.Installed) return ModalPressOutcome.Fail("the X error handler is not installed");
                var x = Session();
                if (x == null) return ModalPressOutcome.Fail("cannot open the X display");
                x.ResetErrors();

                var window = (IntPtr)dialog.NativeId;
                // Re-check: never send keys to a window that is no longer our dialog.
                var facts = ReadFacts(x, window);
                if (facts == null || !X11DialogClassifier.IsBlockingDialog(facts, _pid))
                    return ModalPressOutcome.Fail("the dialog window is gone or no longer modal");

                var focused = Activate(x, window);
                var keycode = XKeysymToKeycode(x.Display, (IntPtr)keysym);
                if (keycode == 0) return ModalPressOutcome.Fail("no keycode for " + X11DialogClassifier.KeyName(keysym));
                var name = X11DialogClassifier.KeyName(keysym);

                // Errors raised so far (a BadWindow while walking the focus
                // chain, say) say nothing about the key itself: judge the
                // send by the calls' own results and by errors raised AFTER
                // this point — a key that went out is reported as sent.
                var errorsBefore = x.Errors;

                if (focused && XTestAvailable(x))
                {
                    var down = XTestFakeKeyEvent(x.Display, keycode, true, IntPtr.Zero) != 0;
                    var up = XTestFakeKeyEvent(x.Display, keycode, false, IntPtr.Zero) != 0;
                    XSync(x.Display, false);
                    return KeyOutcome(down && up, x.Errors - errorsBefore, "xtest:" + name);
                }

                var target = focused ? FocusWindow(x, window) : window;
                var root = XDefaultRootWindow(x.Display);
                var sent = SendKey(x, target, root, keycode, X11EventBytes.KeyPress, KeyPressMask) &&
                           SendKey(x, target, root, keycode, X11EventBytes.KeyRelease, KeyReleaseMask);
                XSync(x.Display, false);
                return KeyOutcome(sent, x.Errors - errorsBefore, "xsendevent:" + name + (focused ? "" : " (dialog could not be focused)"));
            }
        }

        /// <summary>
        /// Result of a key send: delivered when the X calls accepted it, even if
        /// the server reported an error afterwards (the caller re-scans to see
        /// whether the dialog closed — sent is not the same as accepted).
        /// </summary>
        internal static ModalPressOutcome KeyOutcome(bool callsSucceeded, int newErrors, string via)
        {
            if (!callsSucceeded) return ModalPressOutcome.Fail($"{via}: the X server did not accept the key event");
            return ModalPressOutcome.Ok(newErrors > 0 ? $"{via} (X reported {newErrors} error(s) after sending)" : via);
        }

        // ── Reading ─────────────────────────────────────────────────────

        private IEnumerable<X11WindowFacts> ReadDialogs(X11Session x)
        {
            var root = XDefaultRootWindow(x.Display);
            var windows = ReadWindowList(x, root, x.Atom("_NET_CLIENT_LIST"));
            if (windows.Count == 0) windows = QueryTreeTwoLevels(x, root);
            // _NET_CLIENT_LIST is in mapping order; the newest dialog matters most.
            windows.Reverse();

            var found = new List<X11WindowFacts>();
            foreach (var w in windows)
            {
                var facts = ReadFacts(x, w);
                if (facts != null && X11DialogClassifier.IsBlockingDialog(facts, _pid)) found.Add(facts);
            }
            return found;
        }

        private X11WindowFacts ReadFacts(X11Session x, IntPtr w)
        {
            var pid = GetProperty(x, w, x.Atom("_NET_WM_PID"), XA_CARDINAL);
            var pidValue = pid.Exists ? X11Props.DecodeItems(pid.Data, pid.Format, pid.Items, IntPtr.Size).FirstOrDefault() : 0;
            if (pidValue != _pid) return new X11WindowFacts { Window = w.ToInt64(), Pid = pidValue };

            var facts = new X11WindowFacts { Window = w.ToInt64(), Pid = pidValue };

            var types = GetProperty(x, w, x.Atom("_NET_WM_WINDOW_TYPE"), XA_ATOM);
            if (types.Exists) facts.Types = X11Props.DecodeItems(types.Data, types.Format, types.Items, IntPtr.Size).Select(x.NameOf).ToList();

            var states = GetProperty(x, w, x.Atom("_NET_WM_STATE"), XA_ATOM);
            facts.HasStateProperty = states.Exists;
            if (states.Exists) facts.States = X11Props.DecodeItems(states.Data, states.Format, states.Items, IntPtr.Size).Select(x.NameOf).ToList();

            var transient = GetProperty(x, w, (IntPtr)XA_WM_TRANSIENT_FOR, XA_WINDOW);
            if (transient.Exists) facts.TransientFor = X11Props.DecodeItems(transient.Data, transient.Format, transient.Items, IntPtr.Size).FirstOrDefault();

            var netName = GetProperty(x, w, x.Atom("_NET_WM_NAME"), x.Atom("UTF8_STRING"));
            if (netName.Exists && netName.Format == 8) facts.Title = X11Props.DecodeText(netName.Data, utf8: true);
            else
            {
                var wmName = GetProperty(x, w, (IntPtr)XA_WM_NAME, IntPtr.Zero);
                if (wmName.Exists && wmName.Format == 8)
                    facts.Title = X11Props.DecodeText(wmName.Data, utf8: wmName.Type == x.Atom("UTF8_STRING"));
            }
            return facts;
        }

        private List<IntPtr> ReadWindowList(X11Session x, IntPtr root, IntPtr property)
        {
            var p = GetProperty(x, root, property, XA_WINDOW);
            if (!p.Exists) return new List<IntPtr>();
            return X11Props.DecodeItems(p.Data, p.Format, p.Items, IntPtr.Size).Select(v => (IntPtr)v).ToList();
        }

        /// <summary>Fallback without EWMH: root's children and, for reparenting WMs, their children (the client windows inside frames).</summary>
        private static List<IntPtr> QueryTreeTwoLevels(X11Session x, IntPtr root)
        {
            var result = new List<IntPtr>();
            foreach (var top in Children(x, root))
            {
                result.Add(top);
                result.AddRange(Children(x, top));
            }
            return result;
        }

        private static List<IntPtr> Children(X11Session x, IntPtr w)
        {
            var list = new List<IntPtr>();
            if (XQueryTree(x.Display, w, out _, out _, out var children, out var count) == 0) return list;
            try
            {
                for (var i = 0; i < count; i++)
                    list.Add(Marshal.ReadIntPtr(children, i * IntPtr.Size));
            }
            finally { if (children != IntPtr.Zero) XFree(children); }
            return list;
        }

        private struct Property
        {
            public bool Exists;
            public IntPtr Type;
            public int Format;
            public int Items;
            public byte[] Data;
        }

        private static Property GetProperty(X11Session x, IntPtr w, IntPtr property, IntPtr requestedType)
        {
            if (property == IntPtr.Zero) return default;
            var status = XGetWindowProperty(x.Display, w, property, IntPtr.Zero, (IntPtr)4096, false, requestedType,
                out var actualType, out var format, out var nitems, out _, out var data);
            try
            {
                if (status != 0 || actualType == IntPtr.Zero || data == IntPtr.Zero) return default;
                var items = (int)nitems.ToInt64();
                var bytes = new byte[X11Props.ItemSize(format, IntPtr.Size) * items];
                if (bytes.Length > 0) Marshal.Copy(data, bytes, 0, bytes.Length);
                return new Property { Exists = true, Type = actualType, Format = format, Items = items, Data = bytes };
            }
            finally { if (data != IntPtr.Zero) XFree(data); }
        }

        // ── Answering ───────────────────────────────────────────────────

        /// <summary>Asks the WM to activate the dialog, then waits briefly for it (or a child) to hold the input focus.</summary>
        private static bool Activate(X11Session x, IntPtr window)
        {
            if (HasFocus(x, window)) return true;
            var root = XDefaultRootWindow(x.Display);
            // data.l: source indication 2 (pager — WMs honour these over focus-stealing
            // prevention), timestamp CurrentTime, requestor's active window none.
            var ev = X11EventBytes.ClientMessageEvent(x.Display.ToInt64(), window.ToInt64(), x.Atom("_NET_ACTIVE_WINDOW").ToInt64(), 2, 0, 0);
            Send(x, root, false, SubstructureRedirectMask | SubstructureNotifyMask, ev);
            XFlush(x.Display);
            for (var waited = 0; waited < 600; waited += 50)
            {
                Thread.Sleep(50);
                if (HasFocus(x, window)) return true;
            }
            return false;
        }

        private static bool HasFocus(X11Session x, IntPtr window) => IsSelfOrDescendant(x, FocusWindowRaw(x), window);

        private static IntPtr FocusWindowRaw(X11Session x)
        {
            XGetInputFocus(x.Display, out var focus, out _);
            return focus;
        }

        /// <summary>Where a synthetic key should go: the focused child of the dialog (GTK2 focus proxy), or the dialog.</summary>
        private static IntPtr FocusWindow(X11Session x, IntPtr window)
        {
            var focus = FocusWindowRaw(x);
            return IsSelfOrDescendant(x, focus, window) ? focus : window;
        }

        private static bool IsSelfOrDescendant(X11Session x, IntPtr candidate, IntPtr ancestor)
        {
            // PointerRoot (1) / None (0) are not windows.
            for (var i = 0; i < 8 && candidate.ToInt64() > 1; i++)
            {
                if (candidate == ancestor) return true;
                if (XQueryTree(x.Display, candidate, out _, out var parent, out var children, out _) == 0) return false;
                if (children != IntPtr.Zero) XFree(children);
                candidate = parent;
            }
            return false;
        }

        private static bool SendKey(X11Session x, IntPtr target, IntPtr root, byte keycode, int type, long mask)
        {
            var ev = X11EventBytes.KeyEvent(type, x.Display.ToInt64(), target.ToInt64(), root.ToInt64(), keycode);
            return Send(x, target, true, mask, ev);
        }

        private static bool Send(X11Session x, IntPtr target, bool propagate, long mask, byte[] ev)
        {
            var buffer = Marshal.AllocHGlobal(ev.Length);
            try
            {
                Marshal.Copy(ev, 0, buffer, ev.Length);
                return XSendEvent(x.Display, target, propagate, (IntPtr)mask, buffer) != 0;
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }

        private static bool XTestAvailable(X11Session x)
        {
            try { return XTestQueryExtension(x.Display, out _, out _, out _, out _); }
            catch (Exception ex) when (ex is DllNotFoundException || ex is EntryPointNotFoundException) { return false; }
        }

        // ── Process-wide error trap (installed/removed on the main thread only) ──

        private static class ErrorTrap
        {
            private static readonly XErrorHandler s_Handler = OnXError;
            private static readonly IntPtr s_HandlerPtr = Marshal.GetFunctionPointerForDelegate(s_Handler);
            private static IntPtr s_Previous;
            private static volatile bool s_Installed;
            private static long s_OurDisplay;
            private static int s_Errors;

            public static bool Installed => s_Installed;
            public static int Errors => Volatile.Read(ref s_Errors);
            public static void ResetErrors() => Volatile.Write(ref s_Errors, 0);
            public static void SetOurDisplay(IntPtr display) => Interlocked.Exchange(ref s_OurDisplay, display.ToInt64());

            /// <summary>MAIN THREAD ONLY.</summary>
            public static void Install()
            {
                if (s_Installed) return;
                var previous = XSetErrorHandler(s_HandlerPtr);
                s_Previous = previous == s_HandlerPtr ? IntPtr.Zero : previous;
                s_Installed = true;
            }

            /// <summary>MAIN THREAD ONLY. Restores the previous handler — unless someone replaced ours meanwhile, in which case theirs stays.</summary>
            public static void Remove()
            {
                if (!s_Installed) return;
                s_Installed = false;
                var current = XSetErrorHandler(s_Previous);
                if (current != s_HandlerPtr) XSetErrorHandler(current);
                s_Previous = IntPtr.Zero;
            }

            private static int OnXError(IntPtr display, IntPtr errorEvent)
            {
                if (display.ToInt64() == Interlocked.Read(ref s_OurDisplay))
                {
                    Interlocked.Increment(ref s_Errors);
                    return 0;
                }
                var previous = s_Previous;
                if (previous != IntPtr.Zero && previous != s_HandlerPtr)
                {
                    try { return Marshal.GetDelegateForFunctionPointer<XErrorHandler>(previous)(display, errorEvent); }
                    catch { }
                }
                return 0;
            }
        }

        // ── The shared display connection (guarded by s_Lock) ───────────

        private sealed class X11Session
        {
            public IntPtr Display { get; private set; }
            public int Errors => ErrorTrap.Errors;
            public void ResetErrors() => ErrorTrap.ResetErrors();

            private readonly Dictionary<string, IntPtr> _atoms = new Dictionary<string, IntPtr>();
            private readonly Dictionary<long, string> _names = new Dictionary<long, string>();

            public static X11Session Open()
            {
                var display = XOpenDisplay(IntPtr.Zero);
                if (display == IntPtr.Zero) return null;
                ErrorTrap.SetOurDisplay(display);
                ErrorTrap.ResetErrors();
                var session = new X11Session { Display = display };
                // Names the classifier compares against (resolved once per connection).
                foreach (var n in new[] { X11DialogClassifier.TypeDialog, X11DialogClassifier.StateModal, X11DialogClassifier.StateHidden, "_NET_WM_WINDOW_TYPE_NORMAL" })
                    session.Atom(n);
                return session;
            }

            public IntPtr Atom(string name)
            {
                if (_atoms.TryGetValue(name, out var a)) return a;
                a = XInternAtom(Display, name, false);
                _atoms[name] = a;
                if (a != IntPtr.Zero) _names[a.ToInt64()] = name;
                return a;
            }

            public string NameOf(long atom) => _names.TryGetValue(atom, out var n) ? n : "?";

            public void Close()
            {
                if (Display == IntPtr.Zero) return;
                try { XSync(Display, false); } catch { }
                XCloseDisplay(Display);
                ErrorTrap.SetOurDisplay(IntPtr.Zero);
                Display = IntPtr.Zero;
            }
        }

        // ── P/Invoke ────────────────────────────────────────────────────

        private static readonly IntPtr XA_ATOM = (IntPtr)4;
        private static readonly IntPtr XA_CARDINAL = (IntPtr)6;
        private static readonly IntPtr XA_WINDOW = (IntPtr)33;
        private const int XA_WM_NAME = 39;
        private const int XA_WM_TRANSIENT_FOR = 68;

        private const long KeyPressMask = 1L << 0;
        private const long KeyReleaseMask = 1L << 1;
        private const long SubstructureNotifyMask = 1L << 19;
        private const long SubstructureRedirectMask = 1L << 20;

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int XErrorHandler(IntPtr display, IntPtr errorEvent);

        [DllImport(LibX11)] private static extern IntPtr XOpenDisplay(IntPtr name);
        [DllImport(LibX11)] private static extern int XCloseDisplay(IntPtr display);
        [DllImport(LibX11)] private static extern IntPtr XDefaultRootWindow(IntPtr display);
        [DllImport(LibX11)] private static extern IntPtr XInternAtom(IntPtr display, string name, bool onlyIfExists);
        [DllImport(LibX11)] private static extern int XFree(IntPtr data);
        [DllImport(LibX11)] private static extern int XFlush(IntPtr display);
        [DllImport(LibX11)] private static extern int XSync(IntPtr display, bool discard);
        [DllImport(LibX11)] private static extern IntPtr XSetErrorHandler(IntPtr handler);

        [DllImport(LibX11)]
        private static extern int XGetWindowProperty(IntPtr display, IntPtr w, IntPtr property, IntPtr longOffset, IntPtr longLength,
            bool delete, IntPtr reqType, out IntPtr actualType, out int actualFormat, out IntPtr nitems, out IntPtr bytesAfter, out IntPtr prop);

        [DllImport(LibX11)]
        private static extern int XQueryTree(IntPtr display, IntPtr w, out IntPtr root, out IntPtr parent, out IntPtr children, out uint nchildren);

        [DllImport(LibX11)] private static extern int XGetInputFocus(IntPtr display, out IntPtr focus, out int revertTo);
        [DllImport(LibX11)] private static extern int XSendEvent(IntPtr display, IntPtr w, bool propagate, IntPtr eventMask, IntPtr eventSend);
        [DllImport(LibX11)] private static extern byte XKeysymToKeycode(IntPtr display, IntPtr keysym);

        [DllImport(LibXtst)] private static extern bool XTestQueryExtension(IntPtr display, out int eventBase, out int errorBase, out int major, out int minor);
        [DllImport(LibXtst)] private static extern int XTestFakeKeyEvent(IntPtr display, uint keycode, bool isPress, IntPtr delay);
    }
}

#endif
