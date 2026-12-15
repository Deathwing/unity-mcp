// DialogTracker — one source-agnostic view of "which modal dialog is blocking
// the editor", fed by two detectors and published into EditorHealth:
//
//   * the native watchdog (EditorModalWatchdog + an IModalBackend): a live
//     window, so the dialog is ANSWERABLE when the backend runs in answer
//     mode — "win32" and "macos-ax" (verified), "x11" (experimental), 2 s scans;
//   * UnityEditor.EditorDialogEvents (EditorDialogEventsMirror): the editor
//     itself announcing a dialog before it blocks — every platform, instant,
//     the authoritative REPORT (title, message, button labels as Unity passed
//     them), but nothing to click.
//
// Identical dialogs reported by both collapse into one entry: the native one
// (it is what can be answered), with any text the native backend could not
// read (X11 sees only a window title) filled in from the events entry. A ring
// buffer of recent show/dismiss events lets a tool result say which dialogs
// opened (and were answered) while it ran.

#if UNITY_EDITOR

using System;
using System.Collections.Generic;
using System.Linq;

namespace UnityMCP
{
    internal sealed class DialogInfo
    {
        public string Id = "";
        /// <summary>"win32" | "macos-ax" | "x11" | "editor-events".</summary>
        public string Source = "";
        public string Title = "";
        public string Message = "";
        /// <summary>Best-effort naming from ModalDialogs.Classify.</summary>
        public string Kind = "";
        public string Level = "";
        public List<string> Buttons = new List<string>();
        public DateTime OpenedAtUtc;
        public DateTime? DismissedAtUtc;
        /// <summary>Backend-specific id of a natively detected dialog ("" for editor-events entries).</summary>
        public string NativeId = "";
        /// <summary>True when manage_dialog can answer it (a native backend in answer mode sees it).</summary>
        public bool CanAnswer;
        /// <summary>False when the native backend could not read message/buttons (X11).</summary>
        public bool TextComplete = true;
        /// <summary>Detectors that reported this (merged) entry.</summary>
        public List<string> ReportedBy = new List<string>();
        /// <summary>ModalCategory of a unity-modal window ("" when none applies).</summary>
        public string Category = "";
        /// <summary>Why the category was given: ModalCategory.ByTitle / ByImportInFlight ("" without one).</summary>
        public string CategoryBasis = "";
        /// <summary>A security decision (package trust prompt) that only the user may take.</summary>
        public bool SecurityPrompt;

        public bool Answerable => CanAnswer;
        /// <summary>Only the user can clear it: nothing here can answer it, or it is a security decision.</summary>
        public bool UserActionRequired => !CanAnswer || SecurityPrompt;
        public bool IsNative => !string.IsNullOrEmpty(NativeId);

        public Dictionary<string, object> Describe()
        {
            var d = new Dictionary<string, object>
            {
                { "id", Id },
                { "source", Source },
                { "title", Title },
                { "message", Message },
                { "buttons", Buttons.Cast<object>().ToList() },
                { "answerable", Answerable },
                { "userActionRequired", UserActionRequired },
                { "openedAt", OpenedAtUtc.ToString("o") }
            };
            if (!string.IsNullOrEmpty(Category)) d["category"] = Category;
            if (!string.IsNullOrEmpty(CategoryBasis)) d["categoryBasis"] = CategoryBasis;
            if (SecurityPrompt) d["securityPrompt"] = true;
            if (!string.IsNullOrEmpty(Kind)) d["kind"] = Kind;
            if (!string.IsNullOrEmpty(Level)) d["level"] = Level;
            if (ReportedBy.Count > 1) d["reportedBy"] = ReportedBy.Cast<object>().ToList();
            if (DismissedAtUtc.HasValue) d["dismissedAt"] = DismissedAtUtc.Value.ToString("o");
            return d;
        }

        internal DialogInfo Clone() => new DialogInfo
        {
            Id = Id, Source = Source, Title = Title, Message = Message, Kind = Kind, Level = Level,
            Buttons = new List<string>(Buttons), OpenedAtUtc = OpenedAtUtc, DismissedAtUtc = DismissedAtUtc,
            NativeId = NativeId, CanAnswer = CanAnswer, TextComplete = TextComplete, ReportedBy = new List<string>(ReportedBy),
            Category = Category, CategoryBasis = CategoryBasis, SecurityPrompt = SecurityPrompt
        };
    }

    internal static class DialogTracker
    {
        private const int HistoryCapacity = 32;
        private static readonly object s_Lock = new object();
        private static DialogInfo s_Native;
        private static readonly List<DialogInfo> s_Events = new List<DialogInfo>();
        private static readonly List<DialogInfo> s_History = new List<DialogInfo>();
        private static int s_NextSyntheticId;

        // ── Native detector (any backend) ─────────────────────────────

        /// <summary>
        /// A native backend sees <paramref name="nativeId"/>. Re-reports of the
        /// same id refresh the entry and keep its identity / opened time.
        /// </summary>
        public static void OnShownNative(string source, string nativeId, string title, string message, string kind,
            IEnumerable<string> buttons, bool answerable, bool textComplete = true, string category = "", bool securityPrompt = false, string categoryBasis = "")
        {
            lock (s_Lock)
            {
                if (s_Native != null && s_Native.NativeId == nativeId && s_Native.Source == source)
                {
                    s_Native.Title = title ?? "";
                    s_Native.Message = message ?? "";
                    s_Native.Kind = kind ?? "";
                    s_Native.Buttons = buttons?.ToList() ?? new List<string>();
                    s_Native.CanAnswer = answerable;
                    s_Native.TextComplete = textComplete;
                    s_Native.Category = category ?? "";
                    s_Native.CategoryBasis = categoryBasis ?? "";
                    s_Native.SecurityPrompt = securityPrompt;
                }
                else
                {
                    if (s_Native != null) s_Native.DismissedAtUtc = DateTime.UtcNow;
                    s_Native = new DialogInfo
                    {
                        Id = (string.IsNullOrEmpty(source) ? "native" : source) + "-" + (++s_NextSyntheticId),
                        Source = source ?? "",
                        NativeId = string.IsNullOrEmpty(nativeId) ? "native-" + s_NextSyntheticId : nativeId,
                        Title = title ?? "",
                        Message = message ?? "",
                        Kind = kind ?? "",
                        Buttons = buttons?.ToList() ?? new List<string>(),
                        OpenedAtUtc = DateTime.UtcNow,
                        CanAnswer = answerable,
                        TextComplete = textComplete,
                        Category = category ?? "",
                        CategoryBasis = categoryBasis ?? "",
                        SecurityPrompt = securityPrompt
                    };
                    Remember(s_Native);
                }
                Publish();
            }
        }

        /// <summary>Events-only entries older than this with no native sighting are dropped when an AUTHORITATIVE scan finds nothing.</summary>
        internal const double EventsOnlyGraceSeconds = 5.0;

        /// <summary>
        /// The native backend's latest scan found nothing (or it is blind).
        /// <paramref name="authoritative"/>: the backend would certainly have
        /// seen a real modal (Win32 only) — then editor-events entries it
        /// never saw are stale (missed dismiss event / answered before the
        /// first scan) and are dropped after a grace period so the editor is
        /// not reported blocked forever. Non-authoritative backends (macOS, X11)
        /// pass false: their silence proves nothing, and EditorDialogEvents
        /// stays the authority on what is open.
        /// </summary>
        public static void OnClearedNative(bool authoritative)
        {
            lock (s_Lock)
            {
                if (s_Native != null)
                {
                    s_Native.DismissedAtUtc = DateTime.UtcNow;
                    s_Native = null;
                }
                if (authoritative)
                {
                    var now = DateTime.UtcNow;
                    for (var i = s_Events.Count - 1; i >= 0; i--)
                    {
                        if ((now - s_Events[i].OpenedAtUtc).TotalSeconds > EventsOnlyGraceSeconds)
                        {
                            s_Events[i].DismissedAtUtc = now;
                            s_Events.RemoveAt(i);
                        }
                    }
                }
                Publish();
            }
        }

        // Win32 entry points kept for existing callers/tests.
        public static void OnShownWin32(string title, string message, string kind, IEnumerable<string> buttons, long handle) =>
            OnShownNative(ModalBackendSelector.Win32, "win32:0x" + handle.ToString("x"), title, message, kind, buttons, answerable: true);

        public static void OnClearedWin32() => OnClearedNative(authoritative: true);

        // ── Editor-events detector ─────────────────────────────────────

        public static void OnShownEvents(string id, string source, string title, string message, IEnumerable<string> buttons, string level, DateTime? openedAtUtc)
        {
            lock (s_Lock)
            {
                var key = string.IsNullOrEmpty(id) ? "events-" + (++s_NextSyntheticId) : id;
                var existing = s_Events.FirstOrDefault(d => d.Id == key);
                if (existing != null)
                {
                    existing.Title = title ?? existing.Title;
                    existing.Message = message ?? existing.Message;
                }
                else
                {
                    var info = new DialogInfo
                    {
                        Id = key,
                        Source = "editor-events",
                        Title = title ?? "",
                        Message = message ?? "",
                        Kind = ModalDialogs.Classify(title ?? "", message ?? "", buttons ?? new List<string>()),
                        Level = level ?? "",
                        Buttons = buttons?.ToList() ?? new List<string>(),
                        OpenedAtUtc = openedAtUtc ?? DateTime.UtcNow
                    };
                    s_Events.Add(info);
                    Remember(info);
                }
                Publish();
            }
        }

        public static void OnDismissedEvents(string id)
        {
            lock (s_Lock)
            {
                var index = s_Events.FindIndex(d => d.Id == id);
                if (index >= 0)
                {
                    s_Events[index].DismissedAtUtc = DateTime.UtcNow;
                    s_Events.RemoveAt(index);
                }
                Publish();
            }
        }

        // ── Queries (any thread) ──────────────────────────────────────

        /// <summary>Open dialogs, merged: an events entry matching the native one is folded into it.</summary>
        public static List<DialogInfo> CurrentlyOpen()
        {
            lock (s_Lock)
            {
                var result = new List<DialogInfo>();
                var match = MatchingEvents(s_Native);
                if (s_Native != null) result.Add(Merge(s_Native, match));
                foreach (var e in s_Events)
                {
                    if (ReferenceEquals(e, match)) continue;
                    result.Add(e.Clone());
                }
                return result;
            }
        }

        public static bool AnyOpen
        {
            get { lock (s_Lock) return s_Native != null || s_Events.Count > 0; }
        }

        /// <summary>The dialog to show first (native wins), or null.</summary>
        public static DialogInfo Primary()
        {
            var open = CurrentlyOpen();
            return open.Count == 0 ? null : open[0];
        }

        /// <summary>Dialogs that were shown or dismissed after <paramref name="sinceUtc"/> (deduplicated across sources).</summary>
        public static List<DialogInfo> EventsSince(DateTime sinceUtc)
        {
            lock (s_Lock)
            {
                var result = new List<DialogInfo>();
                foreach (var h in s_History)
                {
                    var relevant = h.OpenedAtUtc >= sinceUtc || (h.DismissedAtUtc.HasValue && h.DismissedAtUtc.Value >= sinceUtc);
                    if (!relevant) continue;
                    if (result.Any(r => r.Source != h.Source && (r.IsNative ? SameDialog(r, h) : SameDialog(h, r)))) continue;
                    result.Add(h.Clone());
                }
                return result;
            }
        }

        /// <summary>Test hook: forget everything.</summary>
        internal static void ResetForTests()
        {
            lock (s_Lock)
            {
                s_Native = null;
                s_Events.Clear();
                s_History.Clear();
                Publish();
            }
        }

        // ── Internals ─────────────────────────────────────────────────

        private static void Remember(DialogInfo info)
        {
            s_History.Add(info);
            if (s_History.Count > HistoryCapacity) s_History.RemoveAt(0);
        }

        /// <summary>
        /// Does events entry <paramref name="b"/> describe the dialog a native
        /// backend reported as <paramref name="a"/>? Title and message must
        /// agree; when the native backend could not read the body (X11), the
        /// title alone decides.
        /// </summary>
        internal static bool SameDialog(DialogInfo a, DialogInfo b)
        {
            var sameTitle = string.Equals(Normalize(a.Title), Normalize(b.Title), StringComparison.Ordinal);
            if (!sameTitle) return false;
            if (string.Equals(Normalize(a.Message), Normalize(b.Message), StringComparison.Ordinal)) return true;
            return !a.TextComplete && Normalize(a.Message).Length == 0 && Normalize(a.Title).Length > 0;
        }

        /// <summary>
        /// The events entry describing the native dialog, if any. An untitled,
        /// text-less native sighting (an X11 GTK dialog without a window title)
        /// is matched to the events entry only when exactly one is open —
        /// otherwise there is no way to tell which it is.
        /// </summary>
        private static DialogInfo MatchingEvents(DialogInfo native)
        {
            if (native == null || s_Events.Count == 0) return null;
            var match = s_Events.FirstOrDefault(e => SameDialog(native, e));
            if (match != null) return match;
            if (!native.TextComplete && Normalize(native.Title).Length == 0 && s_Events.Count == 1) return s_Events[0];
            return null;
        }

        /// <summary>The native entry, with blanks filled from its events twin (the authoritative report of what Unity asked).</summary>
        private static DialogInfo Merge(DialogInfo native, DialogInfo events)
        {
            var merged = native.Clone();
            merged.ReportedBy = new List<string> { native.Source };
            if (events == null) return merged;
            merged.ReportedBy.Add(events.Source);
            if (string.IsNullOrEmpty(merged.Title)) merged.Title = events.Title;
            if (string.IsNullOrEmpty(merged.Message)) merged.Message = events.Message;
            if (merged.Buttons.Count == 0) merged.Buttons = new List<string>(events.Buttons);
            if (string.IsNullOrEmpty(merged.Level)) merged.Level = events.Level;
            if (string.IsNullOrEmpty(merged.Kind) || merged.Kind == ModalKind.Unknown)
                merged.Kind = ModalDialogs.Classify(merged.Title, merged.Message, merged.Buttons);
            return merged;
        }

        private static string Normalize(string s) =>
            (s ?? "").Replace("\r", "").Replace("\n", " ").Trim();

        /// <summary>Fold the merged state into EditorHealth (the flags MCPServer and the port file read).</summary>
        private static void Publish()
        {
            var primary = s_Native != null ? Merge(s_Native, MatchingEvents(s_Native)) : s_Events.FirstOrDefault();
            if (primary == null)
            {
                EditorHealth.Clear();
                return;
            }
            EditorHealth.Set(primary.Title, primary.Message, primary.Kind, primary.Buttons);
            EditorHealth.ModalSource = primary.Source;
            EditorHealth.ModalId = primary.Id;
            EditorHealth.ModalLevel = primary.Level;
            EditorHealth.ModalAnswerable = primary.Answerable;
            EditorHealth.ModalCategoryName = primary.Category ?? "";
            EditorHealth.ModalCategoryBasis = primary.CategoryBasis ?? "";
            EditorHealth.ModalSecurityPrompt = primary.SecurityPrompt;
        }
    }
}

#endif
