// DialogTools — inspect and answer the modal dialog that is blocking the editor.
//
// This is the ONE tool that must work while the Unity main thread is wedged, so
// it is marked MainThreadFree: MCPServer runs it directly on the request thread
// instead of queueing it behind the very work the dialog is blocking. Nothing
// here may touch a Unity API — only NativeDialogs (the platform backend: Win32,
// macOS Accessibility, or the EXPERIMENTAL Linux X11 backend), DialogTracker
// and the plain static fields of ModalPolicy.

#if UNITY_EDITOR

using System.Collections.Generic;
using System.Linq;

namespace UnityMCP
{
    internal static class DialogTools
    {
        [MCPTool("manage_dialog", MainThreadFree = true, Description =
            "Inspect and answer the native modal dialog that is blocking the Unity Editor main thread (e.g. \"Scene(s) Have Been Modified — do you want to save the changes?\"). While such a dialog is open, EVERY other Unity tool call stalls until it is answered; this tool still works. Action 'get' reads the live dialog: title, message, any asset paths it names, and every button with its index, label, role and default flag, plus 'answerable' and the platform 'backend'. Then 'answer' clicks one — by 'button' label (e.g. 'Save', \"Don't Save\", 'Cancel'), by 'buttonIndex' for any dialog whose wording is unfamiliar or localized, or by 'key' ('default' = what Return does, 'cancel' = what Escape does). 'set_policy' makes future prompts answer themselves. Windows: verified; a modal window Unity draws itself (EditorWindow.ShowModal, e.g. Package Manager prompts) is reported as kind 'unity-modal', answerable:false — ask the user to press its button; Unity 6.6's package signature prompt ('Missing signature') also carries category 'package_trust' and securityPrompt:true: that decision is the user's, never answer it (categoryBasis 'import_in_flight': inferred from a running package import under a localized title, so only probable). userActionRequired:true means only the user can clear the dialog. macOS (Accessibility API): verified; detect-only unless the editor runs with UNITY_MCP_NATIVE_DIALOGS=1; Unity-drawn modal windows are kind 'unity-modal' as on Windows; needs the Accessibility permission for the app macOS holds responsible for the editor (Unity when started on its own, as unity_open_project does; else the app that spawned it) — 'backend' names it when missing. Linux X11 (title only, answers by key): EXPERIMENTAL and OFF unless UNITY_MCP_NATIVE_DIALOGS=detect or =1. Wayland: not supported. An unknown or ambiguous button is an INVALID_ARGS error listing the real buttons; nothing is ever clicked on a guess.", Tags = new[] { "editor" })]
        [MCPParam("action", Required = true, EnumValues = new[] { "get", "answer", "get_policy", "set_policy" },
            Description = "get: report the blocking dialog (if any). answer: click a button on it. get_policy/set_policy: read or change how future prompts are auto-answered.")]
        [MCPParam("button", Description = "For action 'answer': the button to click, as shown by 'get' — e.g. 'Save', \"Don't Save\", 'Cancel', 'Reload'. Intent words work too ('discard' clicks \"Don't Save\").")]
        [MCPParam("buttonIndex", Type = "number", Description = "For action 'answer': the button's 0-based 'index' from 'get'. Addresses the button directly, so it works for dialogs whose labels are localized or otherwise unrecognized. Wins over 'button' if both are given.")]
        [MCPParam("key", EnumValues = new[] { "default", "cancel" },
            Description = "For action 'answer': answer by intent instead of by button — 'default' presses the dialog's default button (what Return does), 'cancel' its cancel response (what Escape does). The only way to answer on Linux/X11, where buttons cannot be read; there 'cancel' (Escape) is refused on save prompts and three-button dialogs, because Unity maps Escape to their middle slot (\"Don't Save\" on the save prompt). Wins over 'button'/'buttonIndex'.")]
        [MCPParam("saveChanges", EnumValues = new[] { "ask", "save", "discard" },
            Description = "For 'set_policy': how to answer \"do you want to save your changes?\" prompts. ask (default) = leave it open and report it so you decide; save = always Save; discard = always Don't Save (UNSAVED WORK IS LOST — only set this when the user asked for it).")]
        [MCPParam("externalChange", EnumValues = new[] { "ask", "reload" },
            Description = "For 'set_policy': how to answer \"modified externally — reload?\" prompts. reload (default) = load the on-disk version; ask = leave it open.")]
        internal static object ManageDialog(Dictionary<string, object> args)
        {
            var action = ToolRegistry.GetString(args, "action", "get");

            switch (action)
            {
                case "get":
                    return Get();

                case "answer":
                {
                    var button = ToolRegistry.GetString(args, "button");
                    var index = args.ContainsKey("buttonIndex") ? ToolRegistry.GetInt(args, "buttonIndex", -1) : -1;
                    var key = ToolRegistry.GetString(args, "key");
                    if (string.IsNullOrEmpty(button) && index < 0 && string.IsNullOrEmpty(key))
                        return ToolError.InvalidArgs(
                            "action 'answer' needs button (label), buttonIndex (0-based, from 'get') or key ('default' | 'cancel').",
                            suggestion: "Call unity_manage_dialog {action:'get'} first to see the dialog's buttons.");

                    // Labels from EditorDialogEvents help a key-only backend (X11)
                    // understand a label/index request it cannot read itself.
                    var tracked = DialogTracker.Primary();
                    var r = NativeDialogs.Answer(button, index, key, tracked?.Buttons);

                    // Nothing was pressed because of the request (unknown /
                    // ambiguous button → INVALID_ARGS with the real labels) or
                    // the platform (NOT_SUPPORTED, permission, disabled): a
                    // structured error, never a success-shaped result.
                    if (r.Status == "unsupported" || r.Status == "answering_disabled" || r.IsError)
                    {
                        var extra = Describe(r.Dialog);
                        if (r.Dialog.Present && (r.Status == "unsupported" || r.Status == "answering_disabled"))
                        {
                            extra["answerable"] = false;
                            extra["userActionRequired"] = true;
                        }
                        extra["status"] = r.Status;
                        extra["backend"] = NativeDialogs.DescribeBackend();
                        AddPlatform(extra);
                        if (r.AvailableButtons.Count > 0) extra["availableButtons"] = r.AvailableButtons.Cast<object>().ToList();
                        if (!string.IsNullOrEmpty(r.DidYouMean)) extra["didYouMean"] = r.DidYouMean;
                        if (!string.IsNullOrEmpty(button)) extra["requestedButton"] = button;
                        if (index >= 0) extra["requestedButtonIndex"] = index;
                        if (!string.IsNullOrEmpty(key)) extra["requestedKey"] = key;
                        if (tracked != null && !r.Dialog.Present) extra["trackedDialog"] = tracked.Describe();
                        var code = string.IsNullOrEmpty(r.Code) ? ToolErrorCodes.NotSupported : r.Code;
                        var suggestion = !string.IsNullOrEmpty(r.Fix)
                            ? r.Fix
                            : code == ToolErrorCodes.InvalidArgs
                                ? "Call unity_manage_dialog {action:'get'} and answer with an exact label from 'buttons' or with buttonIndex."
                                : null;
                        return ToolError.Make(code, r.Note, suggestion, retryable: false, extra: extra);
                    }

                    var result = Describe(r.Dialog);
                    if (!string.IsNullOrEmpty(button)) result["requestedButton"] = button;
                    if (index >= 0) result["requestedButtonIndex"] = index;
                    if (!string.IsNullOrEmpty(key)) result["requestedKey"] = key;
                    result["status"] = r.Status;
                    if (!string.IsNullOrEmpty(r.Via)) result["via"] = r.Via;
                    result["source"] = NativeDialogs.Backend?.Name ?? "";
                    result["note"] = r.Note;
                    AddPlatform(result);
                    AddPolicy(result);
                    return result;
                }

                case "get_policy":
                {
                    var result = new Dictionary<string, object>();
                    AddPolicy(result);
                    return result;
                }

                case "set_policy":
                {
                    var error = ModalPolicy.Apply(
                        ToolRegistry.GetString(args, "saveChanges"),
                        ToolRegistry.GetString(args, "externalChange"));
                    if (error != null)
                        return ToolError.InvalidArgs(error);

                    var autoNote = NativeDialogs.Mode == NativeDialogMode.Answer && (NativeDialogs.Backend?.CanPressButtons ?? false)
                        ? ""
                        : " NOTE: on this editor the native backend cannot click buttons by itself (" +
                          (NativeDialogs.Backend == null ? "no backend" : NativeDialogs.Backend.CanPressButtons ? $"{ModalBackendSelector.EnvVar} is not 1" : "key-only backend") +
                          "), so the policy is stored but nothing is auto-answered.";
                    var result = new Dictionary<string, object>
                    {
                        { "updated", true },
                        { "note", "The policy applies to prompts raised from now on and survives domain reloads for this editor session; it resets when the editor restarts (set UNITY_MCP_MODAL_SAVE_POLICY / UNITY_MCP_MODAL_EXTERNAL_POLICY in the editor's environment for a persistent default). A dialog that is ALREADY open is not retroactively answered — answer it with action 'answer'." + autoNote }
                    };
                    AddPolicy(result);
                    return result;
                }

                default:
                {
                    var actions = new[] { "get", "answer", "get_policy", "set_policy" };
                    var guess = StringSuggest.Closest(action, actions);
                    return ToolError.InvalidArgs($"Unknown action: {action}" + (guess != null ? $" — did you mean '{guess}'?" : "") + $" Valid actions: {string.Join(", ", actions)}.");
                }
            }
        }

        private static Dictionary<string, object> Get()
        {
            var backend = NativeDialogs.Backend;
            var info = NativeDialogs.Inspect();
            if (info.IsCompilerProgress && DialogTracker.Primary() != null)
                info = new ModalDialogInfo(); // An independently observed choice takes precedence.
            var canAnswer = NativeDialogs.CanAnswerNow();
            var result = Describe(info);

            // Second detector: the editor's own dialog events (6000.7+, every
            // platform) — the authoritative report of what Unity asked. Fills
            // in whatever the native backend could not read (X11: everything
            // but the title) and reports dialogs no backend can see.
            var tracked = DialogTracker.Primary();
            var trackedMatches = tracked != null && info.Present &&
                                 (tracked.NativeId == info.Id || DialogTracker.SameDialog(new DialogInfo { Title = info.Title, Message = info.Message, TextComplete = info.TextComplete }, tracked));
            if (tracked != null && (!info.Present || (trackedMatches && !info.TextComplete)))
            {
                if (!info.Present)
                {
                    result["kind"] = tracked.Kind;
                    result["title"] = tracked.Title;
                }
                if (string.IsNullOrEmpty(info.Message)) result["message"] = tracked.Message;
                if (info.Buttons.Count == 0 && tracked.Buttons.Count > 0)
                {
                    var labelsOnly = new List<object>();
                    for (var i = 0; i < tracked.Buttons.Count; i++)
                        labelsOnly.Add(new Dictionary<string, object>
                        {
                            { "index", i }, { "label", tracked.Buttons[i] }, { "role", ModalDialogs.RoleOf(tracked.Buttons[i]) }, { "isDefault", false }
                        });
                    result["buttons"] = labelsOnly;
                }
                if (info.Present && !info.TextComplete && (tracked.Source == "editor-events" || tracked.ReportedBy.Contains("editor-events"))) result["textFrom"] = "editor-events";
                if (info.Paths.Count == 0 && result["message"] is string merged && merged.Length > 0)
                {
                    var paths = ModalDialogs.ExtractPaths(merged.Replace("\r\n", "\n"));
                    if (paths.Count > 0)
                    {
                        result["paths"] = new List<object>(paths);
                        result["subject"] = ModalDialogs.SubjectOf(paths);
                    }
                }
            }

            var present = info.Present || tracked != null;
            var answerable = info.Present && canAnswer && info.Answerable && !info.IsCompilerProgress;
            result["dialogPresent"] = present;
            result["answerable"] = answerable;
            var security = info.SecurityPrompt || (tracked?.SecurityPrompt ?? false);
            if (security) result["securityPrompt"] = true;
            if (present) result["userActionRequired"] = !info.IsCompilerProgress && (!answerable || security);
            result["source"] = info.Present ? info.Source : (tracked?.Source ?? "");
            if (info.Present && !info.TextComplete) result["textComplete"] = false;
            if (answerable && backend != null && !backend.CanPressButtons)
                result["answerKeys"] = ModalKey.All.Cast<object>().ToList();
            if (tracked != null)
            {
                result["id"] = tracked.Id;
                if (!string.IsNullOrEmpty(tracked.Level)) result["level"] = tracked.Level;
                result["openedAt"] = tracked.OpenedAtUtc.ToString("o");
            }
            else if (info.Present) result["id"] = info.Id;

            result["backend"] = NativeDialogs.DescribeBackend();
            AddPlatform(result);
            result["detectors"] = new Dictionary<string, object>
            {
                { "win32", backend?.Name == ModalBackendSelector.Win32 },
                { "native", backend?.Name ?? "" },
                { "editorEvents", EditorDialogEventsMirror.Available },
                { "editorEventsNote", EditorDialogEventsMirror.Available ? "" : EditorDialogEventsMirror.BindError }
            };
            result["note"] = NoteFor(info, present, answerable, backend);
            if (info.IsCompilerProgress)
            {
                result["kind"] = "compiler-progress";
                result["note"] = "Unity is compiling scripts. This progress window closes automatically.";
            }
            AddPolicy(result);
            return result;
        }

        /// <summary>The note when no dialog was seen; blindCode names why native detection is unavailable (null: it works).</summary>
        internal static string NoDialogNote(string blindCode, string blindReason, string blindFix)
        {
            if (blindCode == null)
                return "No modal dialog is blocking the editor. If calls are still hanging, the cause is elsewhere — check unity_get_status / unity_doctor (a long import or bake also stalls the main thread).";
            return $"No dialog was seen, but native dialog detection is unavailable here ({blindCode}: {blindReason}{(string.IsNullOrEmpty(blindFix) ? "" : " Fix: " + blindFix)}), so one may be open and blocking the editor. " +
                   "If calls hang or unity_get_status says the editor is stalled, ask the user to look at the Unity Editor; on Unity 6000.7+ EditorDialogEvents still reports dialogs.";
        }

        private static string NoteFor(ModalDialogInfo info, bool present, bool answerable, IModalBackend backend)
        {
            if (!present)
            {
                var health = NativeDialogs.Health();
                return backend == null || !health.Ok ? NoDialogNote(health.Code, health.Reason, health.Fix) : NoDialogNote(null, null, null);
            }

            if (!info.Present)
                return "The editor reported this dialog through EditorDialogEvents, but no native backend can see it here (" +
                       (backend == null ? NativeDialogs.Selection.Reason : $"{backend.Name}: {(NativeDialogs.Health().Ok ? "not found by the scan" : NativeDialogs.Health().Reason)}") +
                       "). This tool cannot answer it — tell the user exactly which button to click (see 'buttons'), then re-check with action 'get'. Queued tool calls resume by themselves once it closes.";

            if (!info.Answerable)
                return (string.IsNullOrEmpty(info.Advice) ? $"Detected by the {backend?.Name} backend, which cannot press this dialog's buttons — ask the user to answer it in the Unity Editor." : info.Advice);

            if (!answerable)
                return $"Detected by the {backend?.Name} backend ({(backend?.Experimental ?? false ? "EXPERIMENTAL, " : "")}{NativeDialogs.Selection.ModeName} mode), which will not answer it — see 'backend' for why. Tell the user exactly which button to click. Queued tool calls resume by themselves once it closes.";

            if (backend != null && !backend.CanPressButtons)
                return $"Detected by the {backend.Name} backend (EXPERIMENTAL), which reads only the window title and answers by key: {{action:'answer', key:'default'}} sends Return (the dialog's default button), {{action:'answer', key:'cancel'}} sends Escape. Button labels shown here (if any) come from EditorDialogEvents. Decide from title/message first. Queued tool calls resume by themselves afterwards.";

            return "The editor main thread is blocked until this dialog is answered. Decide from title/message/paths — 'kind' and button 'role' are best-effort naming and may be unknown for a localized or unfamiliar dialog — then call unity_manage_dialog {action:'answer', buttonIndex:N} (or button:'<label>'). Queued tool calls resume by themselves afterwards — do not re-send a call that failed with a 'blocked' error without checking editor state first." +
                   (backend != null && backend.Experimental ? $" The {backend.Name} backend is EXPERIMENTAL (untested on real hardware): verify with 'get' that the dialog really closed." : "");
        }

        /// <summary>
        /// Everything is read off the live dialog. `kind` and each button's
        /// `role` are best-effort naming that can be "unknown"/"other" (a
        /// localized editor, an unfamiliar prompt); `index`, `isDefault` and
        /// `controlId` are facts. Decide from `title`/`message`/`paths` and
        /// answer by `index` whenever the naming is not conclusive.
        /// </summary>
        private static Dictionary<string, object> Describe(ModalDialogInfo info)
        {
            var buttons = new List<object>();
            foreach (var b in info.Buttons)
            {
                var d = new Dictionary<string, object>
                {
                    { "index", b.Index },
                    { "label", b.Label },
                    { "role", b.Role },
                    { "isDefault", b.IsDefault }
                };
                if (b.IsCancel) d["isCancel"] = true;
                if (info.Source == ModalBackendSelector.Win32) d["controlId"] = b.ControlId;
                buttons.Add(d);
            }

            var result = new Dictionary<string, object>
            {
                { "dialogPresent", info.Present },
                { "kind", info.Kind },
                { "title", info.Title },
                { "message", info.Message },
                { "buttons", buttons }
            };
            if (info.Paths.Count > 0)
            {
                result["paths"] = new List<object>(info.Paths);
                result["subject"] = info.Subject;
            }
            if (info.Present && !info.Answerable && !string.IsNullOrEmpty(info.Advice)) result["advice"] = info.Advice;
            if (!string.IsNullOrEmpty(info.Category)) result["category"] = info.Category;
            if (!string.IsNullOrEmpty(info.CategoryBasis)) result["categoryBasis"] = info.CategoryBasis;
            if (info.SecurityPrompt) result["securityPrompt"] = true;
            if (info.Present) result["userActionRequired"] = !info.Answerable || info.SecurityPrompt;
            return result;
        }

        private static void AddPlatform(Dictionary<string, object> result)
        {
            var selection = NativeDialogs.Selection;
            result["experimental"] = selection.Experimental;
            result["platformSupport"] = selection.PlatformSupport;
        }

        private static void AddPolicy(Dictionary<string, object> result) =>
            result["policy"] = new Dictionary<string, object>
            {
                { "saveChanges", ModalPolicy.SaveChanges },
                { "externalChange", ModalPolicy.ExternalChange }
            };
    }
}

#endif
