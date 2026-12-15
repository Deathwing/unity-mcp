#if UNITY_EDITOR

using System.Collections.Generic;

using NUnit.Framework;

namespace UnityMCP.Tests
{
    public class ModalDialogTests
    {
        // Wording/buttons as Unity's Windows dialogs actually present them.
        private static readonly List<string> SaveSceneButtons =
            new List<string> { "Save", "Don't Save", "Cancel" };

        private const string SaveSceneTitle = "Scene(s) Have Been Modified";
        private const string SaveSceneBody =
            "Do you want to save the changes you made in the scenes:\nAssets/Scenes/Main.unity\nYour changes will be lost if you don't save them.";

        [Test]
        public void NoDialogNote_BlindDetector_NeverClaimsNothingIsBlocking()
        {
            var blind = DialogTools.NoDialogNote("ACCESSIBILITY_PERMISSION_REQUIRED", "macOS has not granted the Unity editor the Accessibility permission.", "Open System Settings > Privacy & Security > Accessibility.");
            Assert.That(blind, Does.Not.Contain("No modal dialog is blocking"));
            Assert.That(blind, Does.Contain("ACCESSIBILITY_PERMISSION_REQUIRED"));
            Assert.That(blind, Does.Contain("Privacy & Security > Accessibility"));
            Assert.That(blind, Does.Contain("may be open"));
            Assert.That(DialogTools.NoDialogNote(null, null, null), Does.StartWith("No modal dialog is blocking the editor."));
        }

        [Test]
        public void Classify_SaveScenePrompt_IsSaveChanges()
        {
            Assert.AreEqual(ModalKind.SaveChanges,
                ModalDialogs.Classify(SaveSceneTitle, SaveSceneBody, SaveSceneButtons));
        }

        [Test]
        public void Classify_ExternalChangePromptWins_OverSaveWording()
        {
            // This prompt also says "modified" and offers a save-ish answer;
            // it must not be treated as the save-changes prompt.
            var kind = ModalDialogs.Classify(
                "Unity",
                "Scene 'Main' has been modified externally. Reload the scene from disk?",
                new List<string> { "Reload", "Ignore" });
            Assert.AreEqual(ModalKind.ExternalChange, kind);
        }

        [Test]
        public void Classify_UnrecognizedDialog_IsUnknown()
        {
            Assert.AreEqual(ModalKind.Unknown,
                ModalDialogs.Classify("Import Warning", "This asset uses an obsolete format.", new List<string> { "OK" }));
        }

        [Test]
        public void Classify_PrefabStageUnsavedChanges_IsSaveChanges()
        {
            var kind = ModalDialogs.Classify(
                "Unsaved Changes",
                "Prefab has unsaved changes. Do you want to save?",
                new List<string> { "Save", "Discard Changes", "Cancel" });
            Assert.AreEqual(ModalKind.SaveChanges, kind);
        }

        [Test]
        public void Normalize_StripsAcceleratorsAndCurlyApostrophe()
        {
            Assert.AreEqual("don't save", ModalDialogs.Normalize(" &Don’t Save "));
        }

        [Test]
        public void ResolveAutoAnswer_SaveChangesDefaultsToAsking()
        {
            Assert.IsNull(ModalDialogs.ResolveAutoAnswer(
                ModalKind.SaveChanges, SaveSceneButtons, ModalPolicy.Ask, ModalPolicy.Reload));
        }

        [Test]
        public void ResolveAutoAnswer_HonorsSaveAndDiscardPolicies()
        {
            Assert.AreEqual("save", ModalDialogs.ResolveAutoAnswer(
                ModalKind.SaveChanges, SaveSceneButtons, ModalPolicy.Save, ModalPolicy.Reload));
            Assert.AreEqual("don't save", ModalDialogs.ResolveAutoAnswer(
                ModalKind.SaveChanges, SaveSceneButtons, ModalPolicy.Discard, ModalPolicy.Reload));
        }

        [Test]
        public void ResolveAutoAnswer_ExternalChangeReloadsByDefaultAndRespectsAsk()
        {
            var buttons = new List<string> { "Reload", "Ignore" };
            Assert.AreEqual("reload", ModalDialogs.ResolveAutoAnswer(
                ModalKind.ExternalChange, buttons, ModalPolicy.Ask, ModalPolicy.Reload));
            Assert.IsNull(ModalDialogs.ResolveAutoAnswer(
                ModalKind.ExternalChange, buttons, ModalPolicy.Ask, ModalPolicy.Ask));
        }

        [Test]
        public void ResolveAutoAnswer_NeverPicksCancelOrAnswersUnknownDialogs()
        {
            Assert.IsNull(ModalDialogs.ResolveAutoAnswer(
                ModalKind.Unknown, new List<string> { "OK", "Cancel" }, ModalPolicy.Save, ModalPolicy.Reload));
            // A save policy on a dialog with no save button clicks nothing at all.
            Assert.IsNull(ModalDialogs.ResolveAutoAnswer(
                ModalKind.SaveChanges, new List<string> { "Cancel" }, ModalPolicy.Save, ModalPolicy.Reload));
        }

        [Test]
        public void MatchButton_ExactAndIntentAliases()
        {
            Assert.AreEqual("don't save", ModalDialogs.MatchButton("Don't Save", SaveSceneButtons));
            Assert.AreEqual("don't save", ModalDialogs.MatchButton("discard", SaveSceneButtons));
            Assert.AreEqual("save", ModalDialogs.MatchButton("yes", SaveSceneButtons));
            Assert.AreEqual("cancel", ModalDialogs.MatchButton("abort", SaveSceneButtons));
            Assert.AreEqual("discard changes",
                ModalDialogs.MatchButton("don't save", new List<string> { "Save", "Discard Changes", "Cancel" }));
        }

        [Test]
        public void MatchButton_PrefixMatchAndMisses()
        {
            Assert.AreEqual("save selected",
                ModalDialogs.MatchButton("save sel", new List<string> { "Save Selected", "Cancel" }));
            Assert.IsNull(ModalDialogs.MatchButton("reload", SaveSceneButtons));
            Assert.IsNull(ModalDialogs.MatchButton("", SaveSceneButtons));
            Assert.IsNull(ModalDialogs.MatchButton("save", new List<string>()));
        }

        [Test]
        public void RoleOf_NamesKnownButtonsAndAdmitsIgnoranceOtherwise()
        {
            Assert.AreEqual(ModalButtonRole.Save, ModalDialogs.RoleOf("Save"));
            Assert.AreEqual(ModalButtonRole.Discard, ModalDialogs.RoleOf("&Don’t Save"));
            Assert.AreEqual(ModalButtonRole.Cancel, ModalDialogs.RoleOf("Cancel"));
            Assert.AreEqual(ModalButtonRole.Reload, ModalDialogs.RoleOf("Reload"));
            // A localized or unfamiliar label must read as "no opinion" rather
            // than being forced into one of the known roles.
            Assert.AreEqual(ModalButtonRole.Other, ModalDialogs.RoleOf("保存しない"));
            Assert.AreEqual(ModalButtonRole.Other, ModalDialogs.RoleOf("Export Anyway"));
        }

        [Test]
        public void Classify_LocalizedDialogIsUnknownAndIsNeverAutoAnswered()
        {
            var buttons = new List<string> { "保存", "保存しない", "キャンセル" };
            var kind = ModalDialogs.Classify("シーンが変更されています", "変更を保存しますか?", buttons);
            Assert.AreEqual(ModalKind.Unknown, kind);
            // Even with an explicit save policy, an unrecognized dialog is left
            // for the agent to answer by index.
            Assert.IsNull(ModalDialogs.ResolveAutoAnswer(kind, buttons, ModalPolicy.Save, ModalPolicy.Reload));
        }

        [Test]
        public void ExtractPaths_ListsTheScenesAtStakeAndIgnoresProse()
        {
            var paths = ModalDialogs.ExtractPaths(SaveSceneBody);
            Assert.AreEqual(1, paths.Count);
            Assert.AreEqual("Assets/Scenes/Main.unity", paths[0]);
            Assert.AreEqual("scenes", ModalDialogs.SubjectOf(paths));
        }

        [Test]
        public void ExtractPaths_HandlesSpacesMultipleEntriesAndMixedKinds()
        {
            var paths = ModalDialogs.ExtractPaths(
                "Do you want to save the changes you made in the scenes:\nAssets/My Levels/Level 01.unity\nAssets/Prefabs/Enemy.prefab\nYour changes will be lost if you don't save them.");
            Assert.AreEqual(2, paths.Count);
            Assert.AreEqual("Assets/My Levels/Level 01.unity", paths[0]);
            Assert.AreEqual("assets", ModalDialogs.SubjectOf(paths));
            Assert.AreEqual("prefabs", ModalDialogs.SubjectOf(new List<string> { "Assets/Prefabs/Enemy.prefab" }));
            Assert.AreEqual("", ModalDialogs.SubjectOf(new List<string>()));
        }

        // Captured from a live Unity 6.3 (6000.3.12f1) "Scene(s) Have Been
        // Modified" dialog on Windows: the body comes out of an Edit control
        // with CRLF line endings and a blank line before the asset list.
        private const string LiveEditControlBody =
            "Do you want to save the changes you made in the scenes:\r\n\r\nAssets/Scenes/Probe.unity\r\n\r\nYour changes will be lost if you don't save them.";

        [Test]
        public void ExtractPaths_HandlesTheCrLfBodyOfARealEditControl()
        {
            var normalized = LiveEditControlBody.Replace("\r\n", "\n");
            var paths = ModalDialogs.ExtractPaths(normalized);
            Assert.AreEqual(1, paths.Count);
            Assert.AreEqual("Assets/Scenes/Probe.unity", paths[0]);
            Assert.AreEqual("scenes", ModalDialogs.SubjectOf(paths));
            Assert.AreEqual(ModalKind.SaveChanges,
                ModalDialogs.Classify("Scene(s) Have Been Modified", normalized, SaveSceneButtons));
        }

        [Test]
        public void Classify_StillWorksWhenTheBodyCannotBeRead()
        {
            // Before the Edit-control fix the body came back empty; classifying
            // from the buttons alone has to keep working as the fallback.
            Assert.AreEqual(ModalKind.SaveChanges,
                ModalDialogs.Classify("Scene(s) Have Been Modified", "", SaveSceneButtons));
        }

        // ── Review regressions: a Yes/No dialog is not a save prompt ──

        [Test]
        public void Classify_YesNoReplacePrompt_IsUnknown_AndNeverAutoAnswered()
        {
            var buttons = new List<string> { "Yes", "No" };
            var kind = ModalDialogs.Classify("Replace?", "File already exists… replace?", buttons);
            Assert.AreEqual(ModalKind.Unknown, kind);
            Assert.IsNull(ModalDialogs.ResolveAutoAnswer(kind, buttons, ModalPolicy.Save, ModalPolicy.Reload));
            Assert.IsNull(ModalDialogs.ResolveAutoAnswer(kind, buttons, ModalPolicy.Discard, ModalPolicy.Reload));
            // Yes/No carry no save/discard role of their own…
            Assert.AreEqual(ModalButtonRole.Other, ModalDialogs.RoleOf("Yes"));
            Assert.AreEqual(ModalButtonRole.Other, ModalDialogs.RoleOf("No"));
            // …so even a dialog worded like a save prompt is not auto-answered
            // unless it has real Save / Don't Save buttons.
            Assert.IsNull(ModalDialogs.ResolveAutoAnswer(ModalKind.SaveChanges, buttons, ModalPolicy.Save, ModalPolicy.Reload));
            Assert.AreEqual(ModalKind.Unknown, ModalDialogs.Classify("Overwrite?", "Do you want to overwrite the file?", buttons));
        }

        [Test]
        public void Classify_RealSavePrompts_ByButtonsOrByUnityWording()
        {
            Assert.AreEqual(ModalKind.SaveChanges, ModalDialogs.Classify("Untitled", "", SaveSceneButtons), "Save / Don't Save / Cancel");
            Assert.AreEqual(ModalKind.SaveChanges, ModalDialogs.Classify("Prefab has been modified", "", new List<string> { "OK" }));
            Assert.AreEqual(ModalKind.SaveChanges, ModalDialogs.Classify("Unsaved changes", "", new List<string>()));
            Assert.AreEqual(ModalKind.SaveChanges, ModalDialogs.Classify("Scene(s) Have Been Modified", "", new List<string>()), "X11: title only");
            Assert.AreEqual(ModalKind.Unknown, ModalDialogs.Classify("Confirm", "Delete the selected asset?", new List<string> { "Delete", "Cancel" }));
        }

        [Test]
        public void ResolveButton_SaveIsNeverDontSave_AndAmbiguityIsReported()
        {
            Assert.AreEqual("save", ModalDialogs.MatchButton("save", SaveSceneButtons));
            Assert.AreEqual("save", ModalDialogs.MatchButton("  SAVE ", SaveSceneButtons));
            Assert.AreEqual("don't save", ModalDialogs.MatchButton("don't save", SaveSceneButtons));
            Assert.AreEqual("don't save", ModalDialogs.MatchButton("Don’t Save", SaveSceneButtons), "curly apostrophe");

            // No positive Save on the dialog: "save" finds nothing rather than Don't Save.
            var onlyNegative = new List<string> { "Don't Save", "Cancel" };
            var miss = ModalDialogs.ResolveButton("save", onlyNegative);
            Assert.IsNull(miss.Label);
            Assert.IsFalse(miss.IsAmbiguous);
            Assert.IsNull(ModalDialogs.MatchButton("reload", new List<string> { "Do not reload", "Cancel" }));
            Assert.AreEqual("not now", ModalDialogs.MatchButton("not now", new List<string> { "Update", "Not now" }));
            Assert.IsNull(ModalDialogs.MatchButton("now", new List<string> { "Update", "Not now" }), "a positive word never matches inside a negation");

            // Mnemonics and trailing ellipsis are ignored.
            Assert.AreEqual("save as...", ModalDialogs.MatchButton("save as", new List<string> { "&Save As...", "Cancel" }));
            Assert.AreEqual("save as…", ModalDialogs.MatchButton("Save As...", new List<string> { "Save As…", "Cancel" }));

            // Whole words, then word prefix.
            Assert.AreEqual("save scene", ModalDialogs.MatchButton("scene", new List<string> { "Save Scene", "Cancel" }));
            Assert.IsNull(ModalDialogs.MatchButton("can", new List<string> { "Scan", "OK" }), "no match inside a word");

            // Two equally good candidates → ambiguous, nothing picked.
            var amb = ModalDialogs.ResolveButton("save", new List<string> { "Save Scene", "Save Project", "Cancel" });
            Assert.IsTrue(amb.IsAmbiguous);
            Assert.IsNull(amb.Label);
            CollectionAssert.AreEqual(new[] { "Save Scene", "Save Project" }, amb.Ambiguous);
        }

        [Test]
        public void PolicyApply_RejectsUnknownValuesAndLeavesStateUnchanged()
        {
            var before = ModalPolicy.SaveChanges;
            var error = ModalPolicy.Apply("maybe", null);
            Assert.IsNotNull(error);
            Assert.AreEqual(before, ModalPolicy.SaveChanges);
        }

        [Test]
        public void PolicyApply_SetsValuesAndNotifiesPersistenceOnce()
        {
            var saveChangesBefore = ModalPolicy.SaveChanges;
            var externalBefore = ModalPolicy.ExternalChange;
            var persisted = 0;
            var previousHook = ModalPolicy.PersistRequested;
            ModalPolicy.PersistRequested = () => persisted++;
            try
            {
                Assert.IsNull(ModalPolicy.Apply("Discard", null));
                Assert.AreEqual(ModalPolicy.Discard, ModalPolicy.SaveChanges);
                Assert.AreEqual(externalBefore, ModalPolicy.ExternalChange);
                Assert.AreEqual(1, persisted);

                // No values → no change, no persistence callback.
                Assert.IsNull(ModalPolicy.Apply(null, ""));
                Assert.AreEqual(1, persisted);
            }
            finally
            {
                ModalPolicy.PersistRequested = previousHook;
                ModalPolicy.Restore(saveChangesBefore, externalBefore);
            }
        }

        [Test]
        public void PolicyRestore_IgnoresGarbage()
        {
            var before = ModalPolicy.ExternalChange;
            ModalPolicy.Restore("", "nonsense");
            Assert.AreEqual(before, ModalPolicy.ExternalChange);
        }
    }
}

#endif
