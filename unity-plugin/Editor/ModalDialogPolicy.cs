// ModalDialogPolicy — classification, button matching and auto-answer policy
// for native modal dialogs that block the Unity Editor main thread.
//
// Split out of EditorModalWatchdog so the decision logic is pure (no Win32, no
// Unity API, no threading) and therefore unit-testable — the watchdog only
// supplies window text and button labels, and applies the answer this class
// picks.
//
// TWO LAYERS, and it matters which is which:
//
//   1. REPORTING (never guesses). Everything the manage_dialog tool hands an
//      agent is read off the live dialog: the title, the message, and every
//      button with its position, its Win32 control id and whether it is the
//      default. An agent can answer ANY dialog — localized, third-party,
//      never-seen-before — by picking a button INDEX, with no help from this
//      file. That path has no hardcoded vocabulary in it at all.
//
//   2. NAMING (best effort, English). The word lists below recognize the two
//      prompts an agent-driven editor actually trips over, so that (a) the
//      dialog can be labeled with a `kind` and its buttons with roles, and
//      (b) an UNATTENDED session can auto-answer them from a policy. Unity
//      ships localized editors and can raise dialogs nobody enumerated here;
//      when the words do not match, classification yields "unknown", no
//      button is auto-clicked, and the dialog is reported for the agent to
//      answer by index. Failing into "ask a human/agent" is the only safe
//      direction, so the lists are allowed to be incomplete — they must never
//      become the sole path to answering a dialog.
//
// The two named prompts:
//   * "external change" — "Scene(s) have been modified externally. Reload?"
//     Answered with Reload by default (disk wins; the agent edits files on
//     disk and expects the editor to follow).
//   * "save changes"    — "Scene(s) Have Been Modified / Do you want to save
//     the changes you made in the scenes…", raised by builds, play-mode tests,
//     File/* menu items and prefab-stage exits. There is no safe default here
//     (saving commits work the agent may not want committed; discarding throws
//     work away), so the default policy is "ask".

#if UNITY_EDITOR

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;

namespace UnityMCP
{
    /// <summary>Recognized kinds of blocking modal dialog.</summary>
    internal static class ModalKind
    {
        public const string ExternalChange = "external_change";
        public const string SaveChanges = "save_changes";
        public const string Unknown = "unknown";
        /// <summary>
        /// A modal window Unity draws itself (EditorWindow.ShowModal — e.g.
        /// Package Manager's "Unofficial Unity source"): visible and blocking,
        /// but its buttons are not native controls, so it is reported, never
        /// answered.
        /// </summary>
        public const string UnityModal = "unity-modal";
    }

    /// <summary>
    /// Finer naming of a <see cref="ModalKind.UnityModal"/> window. The kind
    /// stays "unity-modal" (it is still a window nothing here can press); the
    /// category says what it is about.
    /// </summary>
    internal static class ModalCategory
    {
        /// <summary>Unity 6.6+'s package signature prompt ("Missing signature" / "Invalid signature"): a security decision that belongs to the user.</summary>
        public const string PackageTrust = "package_trust";

        /// <summary>categoryBasis: the window's own (English) title names it.</summary>
        public const string ByTitle = "title";
        /// <summary>
        /// categoryBasis: inferred only because a package import was running when it opened
        /// (a localized title says nothing). Probably the trust prompt, but Unity's own
        /// import progress window under a localized title matches too.
        /// </summary>
        public const string ByImportInFlight = "import_in_flight";

        private static readonly string[] TrustTitleWords = { "signature", "unsigned", "untrusted" };

        /// <summary>
        /// Titles of Unity's package trust window (6000.6: "Missing signature",
        /// "Invalid signature"). English only; a package import in flight is
        /// the language-independent signal (<see cref="LongOperations.PackageImport"/>).
        /// </summary>
        public static bool IsPackageTrustTitle(string title)
        {
            var t = (title ?? "").ToLowerInvariant();
            return TrustTitleWords.Any(w => t.Contains(w));
        }
    }

    /// <summary>
    /// What a button does, as far as the English word lists can tell. "other"
    /// covers both genuinely unclassifiable buttons and every button of a
    /// localized dialog — it means "no opinion", not "harmless".
    /// </summary>
    internal static class ModalButtonRole
    {
        public const string Save = "save";
        public const string Discard = "discard";
        public const string Cancel = "cancel";
        public const string Reload = "reload";
        public const string Other = "other";
    }

    /// <summary>
    /// One button of a modal dialog. Index/ControlId/IsDefault come from the
    /// window itself and are language-independent; Role is a guess.
    /// </summary>
    internal sealed class ModalButtonInfo
    {
        /// <summary>
        /// 0-based position in the dialog as DRAWN (top-to-bottom, then
        /// left-to-right) — the value an agent answers with. Deliberately not
        /// the child-window order, which on Unity's save prompt differs from
        /// what the user sees.
        /// </summary>
        public int Index;
        public string Label = "";
        public string Role = ModalButtonRole.Other;
        /// <summary>
        /// True for BS_DEFPUSHBUTTON — the button Enter would press. Windows
        /// moves this style with keyboard focus, so it is not a fixed property
        /// of the dialog: the same prompt reported no default button when read
        /// from another process and Save as the default when read in-process
        /// while focused. Informational, never a decision input.
        /// </summary>
        public bool IsDefault;
        /// <summary>
        /// True when the dialog itself names this its cancel button (macOS
        /// AXCancelButton — the button Escape triggers). Never set from Win32
        /// control ids, which are not semantic (see RoleOf).
        /// </summary>
        public bool IsCancel;
        /// <summary>Win32 dialog control id. Reported for diagnosis only — see ModalDialogs.RoleOf.</summary>
        public int ControlId;
        /// <summary>Live window handle (Win32 only); not part of the tool payload.</summary>
        public IntPtr Handle;
        /// <summary>Screen position, used only to sort buttons into reading order.</summary>
        public int Top, Left;
    }

    internal static class ModalDialogs
    {
        /// <summary>
        /// Canonical form of a Win32 button label: accelerator ampersands
        /// removed, curly apostrophe folded to ASCII, trimmed, lowercased.
        /// ("&amp;Don’t Save" → "don't save")
        /// </summary>
        public static string Normalize(string label)
        {
            if (string.IsNullOrEmpty(label)) return "";
            return label.Replace("&", "").Replace('’', '\'').Trim().ToLowerInvariant();
        }

        /// <summary>
        /// Matching form of a label: <see cref="Normalize"/>, inner whitespace
        /// collapsed, a trailing ellipsis/colon dropped ("Save As…" → "save as").
        /// </summary>
        public static string Canonical(string label)
        {
            var s = Normalize(label);
            if (s.Length == 0) return s;
            s = Regex.Replace(s, @"\s+", " ");
            while (s.EndsWith("…", StringComparison.Ordinal) || s.EndsWith(".", StringComparison.Ordinal) || s.EndsWith(":", StringComparison.Ordinal))
                s = s.Substring(0, s.Length - 1).TrimEnd();
            return s;
        }

        // English labels of the prompts named above, as Unity renders them on
        // Windows. Used for naming and for the unattended auto-answer only.
        //
        // "Yes"/"No" are deliberately NOT here: a Yes/No dialog is not a save
        // prompt ("File already exists — replace?" also says Yes/No), so
        // reading Yes as Save would let a saveChanges:"save" policy click Yes
        // on whatever Yes/No dialog happens to be open.
        private static readonly string[] SaveLabels =
            { "save", "save changes", "save all", "save and continue" };

        private static readonly string[] DiscardLabels =
            { "don't save", "dont save", "do not save", "discard changes", "discard" };

        /// <summary>
        /// Wording that only Unity's genuine save-changes prompts use (title or
        /// body, lowercase): "Scene(s) Have Been Modified", "Do you want to
        /// save the changes you made in the scenes", "Prefab has been modified",
        /// "Unsaved changes".
        /// </summary>
        private static readonly string[] SavePromptPhrases =
        {
            "scene(s) have been modified", "scenes have been modified", "scene has been modified",
            "prefab has been modified", "prefab has unsaved changes", "unsaved changes",
            "want to save the changes", "save the changes you made", "do you want to save"
        };

        /// <summary>Words an agent may use to mean "the Save button" (requests only — never read off a dialog).</summary>
        private static readonly string[] SaveRequestAliases = { "yes" };

        private static readonly string[] CancelLabels =
            { "cancel", "abort" };

        private static readonly string[] ReloadLabels =
            { "reload", "reload from disk" };

        public static bool IsSave(string normalized) => SaveLabels.Contains(Canonical(normalized));
        public static bool IsDiscard(string normalized) => DiscardLabels.Contains(Canonical(normalized));
        public static bool IsCancel(string normalized) => CancelLabels.Contains(Canonical(normalized));
        public static bool IsReload(string normalized) => ReloadLabels.Contains(Canonical(normalized));

        /// <summary>
        /// True for a label that negates an action ("Don't Save", "Do not
        /// reload", "Not now", "Never") — never the same button as its
        /// positive counterpart, however much text they share.
        /// </summary>
        public static bool IsNegated(string label)
        {
            var c = Canonical(label);
            return c == "don't" || c == "dont" || c == "never" ||
                   c.StartsWith("don't ", StringComparison.Ordinal) || c.StartsWith("dont ", StringComparison.Ordinal) ||
                   c.StartsWith("do not ", StringComparison.Ordinal) || c.StartsWith("not ", StringComparison.Ordinal) ||
                   c.StartsWith("never ", StringComparison.Ordinal) || c.StartsWith("no ", StringComparison.Ordinal) ||
                   c.StartsWith("no, ", StringComparison.Ordinal);
        }

        /// <summary>True when the title/body uses wording only Unity's save-changes prompts use.</summary>
        public static bool HasSavePromptWording(string title, string body)
        {
            var text = ((title ?? "") + "\n" + (body ?? "")).ToLowerInvariant().Replace('’', '\'');
            return SavePromptPhrases.Any(p => text.Contains(p));
        }

        /// <summary>
        /// Best-effort role of a button from its label.
        ///
        /// Deliberately does NOT infer roles from the Win32 control id, even
        /// though that would be language-independent. Measured on Unity 6.3
        /// (6000.3.12f1), the save prompt numbers its buttons by the slot of
        /// EditorUtility.DisplayDialogComplex's parameters, not by meaning:
        ///
        ///     Save = 1 (IDOK)   Don't Save = 2 (IDCANCEL)   Cancel = 3 (IDABORT)
        ///
        /// So the standard reading of id 2 as "cancel" would click DON'T SAVE
        /// and throw the user's work away. The id is reported to the agent as
        /// raw data and never interpreted.
        /// </summary>
        public static string RoleOf(string label)
        {
            var normalized = Normalize(label);
            if (IsSave(normalized)) return ModalButtonRole.Save;
            if (IsDiscard(normalized)) return ModalButtonRole.Discard;
            if (IsCancel(normalized)) return ModalButtonRole.Cancel;
            if (IsReload(normalized)) return ModalButtonRole.Reload;
            return ModalButtonRole.Other;
        }

        /// <summary>
        /// Classifies a dialog from its title, body text and button labels.
        /// The external-change prompt is checked first: it is also a
        /// "modified"/"save-ish" dialog, but it has its own answer.
        /// Returns <see cref="ModalKind.Unknown"/> whenever the wording is not
        /// recognized — including on a localized editor.
        /// </summary>
        public static string Classify(string title, string body, IEnumerable<string> buttons)
        {
            var text = ((title ?? "") + "\n" + (body ?? "")).ToLowerInvariant();
            var labels = (buttons ?? Enumerable.Empty<string>()).Select(Normalize).ToList();

            var externalChange =
                (text.Contains("modified") || text.Contains("changed")) &&
                (text.Contains("extern") || text.Contains("outside") || text.Contains("disk"));
            if (externalChange) return ModalKind.ExternalChange;

            // A real save prompt: a Save button AND a Don't Save/Discard button
            // (Cancel optional), or Unity's own save-prompt wording. A bare
            // Yes/No dialog is NOT one — "File already exists… replace?" must
            // never be answered by a saveChanges policy.
            if (labels.Any(IsSave) && labels.Any(IsDiscard)) return ModalKind.SaveChanges;
            if (HasSavePromptWording(title, body)) return ModalKind.SaveChanges;

            return ModalKind.Unknown;
        }

        /// <summary>
        /// Sorts buttons into the order a reader sees them (top-to-bottom,
        /// then left-to-right; stable for ties) and renumbers Index — the
        /// value an agent answers with, identical in meaning on every backend.
        /// </summary>
        public static void SortIntoReadingOrder(List<ModalButtonInfo> buttons)
        {
            if (buttons == null) return;
            var ordered = buttons
                .Select((b, i) => (b, i))
                .OrderBy(t => t.b.Top).ThenBy(t => t.b.Left).ThenBy(t => t.i)
                .Select(t => t.b)
                .ToList();
            buttons.Clear();
            buttons.AddRange(ordered);
            for (var i = 0; i < buttons.Count; i++) buttons[i].Index = i;
        }

        private static readonly string[] AssetExtensions =
            { ".unity", ".prefab", ".asset", ".mat", ".controller", ".anim" };

        /// <summary>
        /// Asset paths named in the dialog body — Unity's save prompt lists one
        /// per line ("Assets/Scenes/Main.unity"), which tells the agent exactly
        /// WHAT would be saved or discarded. Line-based rather than regex so
        /// paths containing spaces survive.
        /// </summary>
        public static List<string> ExtractPaths(string body)
        {
            var paths = new List<string>();
            if (string.IsNullOrEmpty(body)) return paths;

            foreach (var raw in body.Split('\n'))
            {
                var line = raw.Trim().TrimEnd('.', ',', ';');
                if (line.Length == 0) continue;
                if (AssetExtensions.Any(ext => line.EndsWith(ext, StringComparison.OrdinalIgnoreCase)) &&
                    !paths.Contains(line))
                    paths.Add(line);
            }
            return paths;
        }

        /// <summary>
        /// What the listed paths are: "scenes", "prefabs", "assets", or "" when
        /// the dialog named nothing.
        /// </summary>
        public static string SubjectOf(IEnumerable<string> paths)
        {
            var list = (paths ?? Enumerable.Empty<string>()).Where(p => !string.IsNullOrEmpty(p)).ToList();
            if (list.Count == 0) return "";
            if (list.All(p => p.EndsWith(".unity", StringComparison.OrdinalIgnoreCase))) return "scenes";
            if (list.All(p => p.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase))) return "prefabs";
            return "assets";
        }

        /// <summary>
        /// Picks the button label to click for <paramref name="kind"/> under the
        /// current policy, or null when nothing should be clicked automatically
        /// (policy "ask", an unrecognized dialog, or the wanted button absent).
        /// Cancel is never chosen automatically — cancelling aborts whatever the
        /// editor was doing (a build, a scene load) with no way to tell the agent.
        /// </summary>
        public static string ResolveAutoAnswer(
            string kind,
            IEnumerable<string> buttons,
            string saveChangesPolicy,
            string externalChangePolicy)
        {
            var labels = (buttons ?? Enumerable.Empty<string>()).Select(Normalize).ToList();

            if (kind == ModalKind.ExternalChange)
                return externalChangePolicy == ModalPolicy.Reload
                    ? labels.FirstOrDefault(IsReload)
                    : null;

            if (kind == ModalKind.SaveChanges)
            {
                if (saveChangesPolicy == ModalPolicy.Save)
                    return labels.FirstOrDefault(IsSave);
                if (saveChangesPolicy == ModalPolicy.Discard)
                    return labels.FirstOrDefault(IsDiscard);
                return null; // "ask" — the agent decides
            }

            return null;
        }

        /// <summary>
        /// Maps a requested button (from an agent) onto one of the dialog's
        /// actual labels, returning its <see cref="Normalize"/>d form; null when
        /// nothing matches OR the request is ambiguous (see
        /// <see cref="ResolveButton"/> to tell the two apart).
        /// </summary>
        public static string MatchButton(string requested, IEnumerable<string> buttons) =>
            ResolveButton(requested, buttons).Label;

        /// <summary>
        /// Resolves a requested button against the dialog's labels, in order:
        ///   1. exact (case-insensitive, trimmed, ignoring &amp; mnemonics and a
        ///      trailing ellipsis);
        ///   2. intent aliases ("discard" → "Don't Save", "yes" → "Save");
        ///   3. whole-word match ("save" → "Save Scene"), then word prefix
        ///      ("save sel" → "Save Selected").
        /// Steps 3 never cross a negation: "save" can never resolve to
        /// "Don't Save" (nor "reload" to "Do not reload"). More than one
        /// candidate at a step is ambiguous — nothing is picked and the
        /// candidates are reported instead.
        /// </summary>
        public static ButtonMatch ResolveButton(string requested, IEnumerable<string> buttons)
        {
            var result = new ButtonMatch();
            var want = Canonical(requested);
            if (want.Length == 0) return result;

            var entries = (buttons ?? Enumerable.Empty<string>())
                .Where(b => !string.IsNullOrEmpty(b))
                .Select(b => (label: b, norm: Normalize(b), canon: Canonical(b)))
                .Where(e => e.canon.Length > 0)
                .ToList();
            if (entries.Count == 0) return result;

            bool Decide(IEnumerable<(string label, string norm, string canon)> hits)
            {
                var list = hits.GroupBy(h => h.norm).Select(g => g.First()).ToList();
                if (list.Count == 0) return false;
                if (list.Count == 1) result.Label = list[0].norm;
                else result.Ambiguous = list.Select(h => h.label).ToList();
                return true;
            }

            // 1. Exact.
            if (Decide(entries.Where(e => e.canon == want))) return result;

            // 2. Intent aliases — a role word answers the button of that role.
            Func<string, bool> role = null;
            if (IsSave(want) || SaveRequestAliases.Contains(want)) role = IsSave;
            else if (IsDiscard(want)) role = IsDiscard;
            else if (IsCancel(want)) role = IsCancel;
            else if (IsReload(want)) role = IsReload;
            if (role != null && Decide(entries.Where(e => role(e.canon)))) return result;

            // 3. Whole words, then word prefix — never across a negation.
            var negated = IsNegated(want);
            var pattern = new Regex(@"(?<![\w'])" + Regex.Escape(want) + @"(?![\w'])", RegexOptions.CultureInvariant);
            var sameSense = entries.Where(e => IsNegated(e.canon) == negated).ToList();
            if (Decide(sameSense.Where(e => pattern.IsMatch(e.canon)))) return result;
            Decide(sameSense.Where(e => e.canon.StartsWith(want, StringComparison.Ordinal)));
            return result;
        }
    }

    /// <summary>Outcome of <see cref="ModalDialogs.ResolveButton"/>.</summary>
    /// <summary>A modal window Unity draws itself (EditorWindow.ShowModal): its buttons are not native controls, so nothing here reads or presses them.</summary>
    internal static class UnityModalWindows
    {
        /// <summary>Busy/progress windows Unity shows while the main thread works on purpose ("Hold On", import/compile progress) — busy, not a dialog.</summary>
        private static readonly string[] BusyTitlePrefixes =
            { "hold on", "importing", "compiling", "building", "baking", "reloading", "loading", "saving", "progress", "please wait", "updating", "busy" };

        public static bool IsBusyIndicator(string title)
        {
            var t = (title ?? "").Trim().ToLowerInvariant();
            return BusyTitlePrefixes.Any(p => t.StartsWith(p, StringComparison.Ordinal));
        }

        private const string TrustDecision =
            "Whether to import it anyway is the user's security decision — tell the user, never answer it (this tool cannot press it either). When it has closed, check what was imported with manage_asset_store inspect {packagePath}; import packages through manage_asset_store import {packagePath, onlyPaths?}, with confirm:true only after the user's OK. Queued tool calls resume by themselves once it closes.";

        /// <summary>
        /// Title only, never answerable. It is Unity's package trust prompt when the
        /// title says so, and probably so when <paramref name="packageImportInFlight"/>
        /// (a localized title says nothing; categoryBasis tells the two apart).
        /// </summary>
        public static ModalDialogInfo ToInfo(string id, string source, string title, bool packageImportInFlight)
        {
            title = (title ?? "").Trim();
            var named = title.Length > 0 ? $" '{title}'" : "";
            var byTitle = ModalCategory.IsPackageTrustTitle(title);
            var trust = byTitle || packageImportInFlight;
            return new ModalDialogInfo
            {
                Present = true,
                Id = id,
                Source = source,
                Kind = ModalKind.UnityModal,
                Category = trust ? ModalCategory.PackageTrust : "",
                CategoryBasis = !trust ? "" : byTitle ? ModalCategory.ByTitle : ModalCategory.ByImportInFlight,
                SecurityPrompt = trust,
                Title = title,
                Message = "",
                TextComplete = false,
                Answerable = false,
                Advice = byTitle
                    ? $"Unity's package security prompt{named}: a package being imported is unsigned or its signature is invalid. " + TrustDecision
                    : trust
                    ? $"Unity-drawn modal window{named} that opened while a package import runs: probably Unity's package security prompt (a package being imported is unsigned or its signature is invalid; the title is not the English one, so this is inferred). If it is only the import's progress window, it closes by itself. " + TrustDecision
                    : $"Unity-drawn modal window{named}: Unity draws its buttons itself, so this tool cannot read or press them. Ask the user to close it / press its button in the Unity Editor; queued tool calls resume by themselves once it closes."
            };
        }
    }

    internal sealed class ButtonMatch
    {
        /// <summary>The matched label, normalized; null when none or ambiguous.</summary>
        public string Label;
        /// <summary>The original labels that all matched equally well (empty unless ambiguous).</summary>
        public List<string> Ambiguous = new List<string>();
        public bool IsAmbiguous => Ambiguous.Count > 1;
    }

    /// <summary>
    /// Auto-answer policy. Held in static fields so it can be read and changed
    /// from a background thread WHILE the main thread is blocked by the dialog
    /// (Unity APIs such as SessionState are main-thread only). Persistence
    /// across domain reloads is delegated to <see cref="PersistRequested"/>,
    /// which MCPServer wires to a main-thread write.
    /// </summary>
    internal static class ModalPolicy
    {
        public const string Ask = "ask";
        public const string Save = "save";
        public const string Discard = "discard";
        public const string Reload = "reload";

        public static readonly string[] SaveChangesValues = { Ask, Save, Discard };
        public static readonly string[] ExternalChangeValues = { Ask, Reload };

        private static string _saveChanges = FromEnv("UNITY_MCP_MODAL_SAVE_POLICY", SaveChangesValues, Ask);
        private static string _externalChange = FromEnv("UNITY_MCP_MODAL_EXTERNAL_POLICY", ExternalChangeValues, Reload);

        /// <summary>"do you want to save your changes?" → ask (default) | save | discard.</summary>
        public static string SaveChanges => Volatile.Read(ref _saveChanges);

        /// <summary>"modified externally, reload?" → reload (default) | ask.</summary>
        public static string ExternalChange => Volatile.Read(ref _externalChange);

        /// <summary>
        /// Invoked after a change so the host can persist the policy across
        /// domain reloads. Called on whatever thread changed the policy — the
        /// host is responsible for marshalling to the main thread.
        /// </summary>
        public static Action PersistRequested;

        /// <summary>
        /// Applies the given values (null/empty = leave unchanged). Returns an
        /// error message for an invalid value, or null on success.
        /// </summary>
        public static string Apply(string saveChanges, string externalChange)
        {
            var changed = false;

            if (!string.IsNullOrEmpty(saveChanges))
            {
                var v = saveChanges.Trim().ToLowerInvariant();
                if (!SaveChangesValues.Contains(v))
                    return $"Invalid saveChanges policy '{saveChanges}'. Allowed: {string.Join(", ", SaveChangesValues)}.";
                Volatile.Write(ref _saveChanges, v);
                changed = true;
            }

            if (!string.IsNullOrEmpty(externalChange))
            {
                var v = externalChange.Trim().ToLowerInvariant();
                if (!ExternalChangeValues.Contains(v))
                    return $"Invalid externalChange policy '{externalChange}'. Allowed: {string.Join(", ", ExternalChangeValues)}.";
                Volatile.Write(ref _externalChange, v);
                changed = true;
            }

            if (changed) { try { PersistRequested?.Invoke(); } catch { } }
            return null;
        }

        /// <summary>Restores persisted values (invalid/absent values are ignored).</summary>
        public static void Restore(string saveChanges, string externalChange)
        {
            if (!string.IsNullOrEmpty(saveChanges) && SaveChangesValues.Contains(saveChanges))
                Volatile.Write(ref _saveChanges, saveChanges);
            if (!string.IsNullOrEmpty(externalChange) && ExternalChangeValues.Contains(externalChange))
                Volatile.Write(ref _externalChange, externalChange);
        }

        private static string FromEnv(string variable, string[] allowed, string fallback)
        {
            try
            {
                var raw = Environment.GetEnvironmentVariable(variable);
                if (string.IsNullOrEmpty(raw)) return fallback;
                var v = raw.Trim().ToLowerInvariant();
                return allowed.Contains(v) ? v : fallback;
            }
            catch { return fallback; }
        }
    }
}

#endif
