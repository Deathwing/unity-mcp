// MacAxDialogMapperTests — the pure half of the macOS backend: accessibility
// attribute snapshots (as AXUIElementCopyAttributeValue returns them, keyed by
// AX attribute name) → the dialog model. StackedAlert and UnityDrawnModal match
// what Unity 6000.6 on macOS 27 exposes for its save prompt and for an
// EditorWindow.ShowModal window.

using System.Collections.Generic;
using System.Linq;

using NUnit.Framework;

using UnityMCP;

namespace UnityMCP.Tests
{
    public class MacAxDialogMapperTests
    {
        private static AxNode Node(Dictionary<string, object> attributes, params AxNode[] children) =>
            AxNode.FromAttributes(attributes, children);

        private static AxNode Text(string value) =>
            Node(new Dictionary<string, object> { { "AXRole", "AXStaticText" }, { "AXValue", value } });

        private static AxNode Button(string title, double x, double y, bool isDefault = false, bool isCancel = false, bool enabled = true, string subrole = "") =>
            Node(new Dictionary<string, object>
            {
                { "AXRole", "AXButton" }, { "AXSubrole", subrole }, { "AXTitle", title }, { "AXEnabled", enabled },
                { "AXPosition", new[] { x, y } }, { "_isDefault", isDefault }, { "_isCancel", isCancel }
            });

        private const string SaveTitle = "Scene(s) Have Been Modified";
        private const string SaveBody = "Do you want to save the changes you made in the scenes:\nAssets/Scenes/Main.unity\n\nYour changes will be lost if you don't save them.";

        /// <summary>NSAlert app-modal panel, macOS 11+ layout: buttons stacked vertically, default on top.</summary>
        private static AxNode StackedAlert() =>
            Node(new Dictionary<string, object> { { "AXRole", "AXWindow" }, { "AXSubrole", "AXDialog" }, { "AXTitle", "" }, { "AXModal", true } },
                Node(new Dictionary<string, object> { { "AXRole", "AXImage" } }),
                Text(SaveTitle),
                Text(SaveBody),
                Button("Save", 600, 400, isDefault: true),
                Button("Don’t Save", 600, 432),
                Button("Cancel", 600, 464, isCancel: true));

        [Test]
        public void ModalAlert_MapsTitleMessageButtonsAndRoles()
        {
            var mapped = AxDialogMapper.MapAll(new[] { StackedAlert() });
            Assert.AreEqual(1, mapped.Count);
            var d = mapped[0].Info;

            Assert.IsTrue(d.Present);
            Assert.AreEqual("macos-ax", d.Source);
            Assert.AreEqual(SaveTitle, d.Title, "NSAlert has no window title: messageText becomes the title");
            Assert.AreEqual(SaveBody, d.Message);
            Assert.IsTrue(d.TextComplete);
            StringAssert.StartsWith("ax:", d.Id);

            CollectionAssert.AreEqual(new[] { "Save", "Don’t Save", "Cancel" }, d.Labels);
            CollectionAssert.AreEqual(new[] { 0, 1, 2 }, d.Buttons.Select(b => b.Index).ToArray());
            CollectionAssert.AreEqual(new[] { ModalButtonRole.Save, ModalButtonRole.Discard, ModalButtonRole.Cancel }, d.Buttons.Select(b => b.Role).ToArray());
            Assert.IsTrue(d.Buttons[0].IsDefault);
            Assert.IsTrue(d.Buttons[2].IsCancel);
            Assert.IsFalse(d.Buttons[1].IsDefault || d.Buttons[1].IsCancel);

            Assert.AreEqual(ModalKind.SaveChanges, d.Kind);
            CollectionAssert.AreEqual(new[] { "Assets/Scenes/Main.unity" }, d.Paths);
            Assert.AreEqual("scenes", d.Subject);

            // Button nodes stay aligned with the reported indices (Press uses them).
            CollectionAssert.AreEqual(d.Labels, mapped[0].ButtonNodes.Select(AxDialogMapper.LabelOf).ToList());
        }

        [Test]
        public void HorizontalLayout_IsReadLeftToRight()
        {
            // Classic NSAlert: [Don't Save]      [Cancel] [Save] on one row.
            var alert = Node(new Dictionary<string, object> { { "AXRole", "AXWindow" }, { "AXSubrole", "AXDialog" }, { "AXModal", true } },
                Text(SaveTitle), Text(SaveBody),
                Button("Save", 690, 300, isDefault: true),
                Button("Cancel", 600, 300, isCancel: true),
                Button("Don't Save", 420, 300));
            var d = AxDialogMapper.Map(alert).Info;
            CollectionAssert.AreEqual(new[] { "Don't Save", "Cancel", "Save" }, d.Labels);
            Assert.IsTrue(d.Buttons[2].IsDefault);
            Assert.AreEqual(ModalKind.SaveChanges, d.Kind);
            // Policy integration: the reused word lists pick the right button.
            Assert.AreEqual("save", ModalDialogs.ResolveAutoAnswer(d.Kind, d.Labels, ModalPolicy.Save, ModalPolicy.Reload));
            Assert.AreEqual("don't save", ModalDialogs.ResolveAutoAnswer(d.Kind, d.Labels, ModalPolicy.Discard, ModalPolicy.Reload));
        }

        [Test]
        public void SheetOnTheEditorWindow_IsTheDialog_NotTheWindow()
        {
            var main = Node(new Dictionary<string, object> { { "AXRole", "AXWindow" }, { "AXSubrole", "AXStandardWindow" }, { "AXTitle", "Main - Unity 6" }, { "AXModal", false } },
                Button("", 10, 10, subrole: "AXCloseButton"),
                Node(new Dictionary<string, object> { { "AXRole", "AXSheet" } },
                    Text("Reload Assets?"),
                    Text("Assets/Scenes/Main.unity has been modified externally. Reload it from disk?"),
                    Button("Reload", 500, 200, isDefault: true),
                    Button("Ignore", 400, 200, isCancel: true)));

            var nodes = AxDialogMapper.FindDialogNodes(new[] { main });
            Assert.AreEqual(1, nodes.Count);
            Assert.AreEqual("AXSheet", nodes[0].Role);

            var d = AxDialogMapper.Map(nodes[0]).Info;
            Assert.AreEqual("Reload Assets?", d.Title);
            CollectionAssert.AreEqual(new[] { "Ignore", "Reload" }, d.Labels);
            Assert.AreEqual(ModalKind.ExternalChange, d.Kind);
            Assert.AreEqual("reload", ModalDialogs.ResolveAutoAnswer(d.Kind, d.Labels, ModalPolicy.Ask, ModalPolicy.Reload));
        }

        [Test]
        public void OrdinaryWindows_AreNotDialogs()
        {
            var windows = new[]
            {
                Node(new Dictionary<string, object> { { "AXRole", "AXWindow" }, { "AXSubrole", "AXStandardWindow" } }),
                Node(new Dictionary<string, object> { { "AXRole", "AXWindow" }, { "AXSubrole", "AXFloatingWindow" } }),
                Node(new Dictionary<string, object> { { "AXRole", "AXWindow" }, { "AXSubrole", "AXDialog" }, { "AXModal", false } }),
                Node(new Dictionary<string, object> { { "AXRole", "AXGroup" }, { "AXModal", true } }),
            };
            Assert.AreEqual(0, AxDialogMapper.FindDialogNodes(windows).Count);
            Assert.IsFalse(AxDialogMapper.IsBlockingDialog(null));
        }

        [Test]
        public void DialogSubrole_WithoutAXModal_CountsAsBlocking()
        {
            Assert.IsTrue(AxDialogMapper.IsBlockingDialog(Node(new Dictionary<string, object> { { "AXRole", "AXWindow" }, { "AXSubrole", "AXDialog" } })));
            Assert.IsTrue(AxDialogMapper.IsBlockingDialog(Node(new Dictionary<string, object> { { "AXRole", "AXWindow" }, { "AXSubrole", "AXSystemDialog" } })));
            Assert.IsTrue(AxDialogMapper.IsBlockingDialog(Node(new Dictionary<string, object> { { "AXRole", "AXWindow" }, { "AXSubrole", "AXStandardWindow" }, { "AXModal", true } })));
        }

        [Test]
        public void WindowTitle_ChromeDisabledButtonsAndNestedGroups()
        {
            var dialog = Node(new Dictionary<string, object> { { "AXRole", "AXWindow" }, { "AXSubrole", "AXDialog" }, { "AXTitle", "Import Package" }, { "AXModal", true } },
                Button("", 5, 5, subrole: "AXCloseButton"),
                Node(new Dictionary<string, object> { { "AXRole", "AXGroup" } },
                    Node(new Dictionary<string, object> { { "AXRole", "AXGroup" } },
                        Text("The package contains 3 files."))),
                Node(new Dictionary<string, object> { { "AXRole", "AXTextArea" }, { "AXValue", "Assets/A.prefab\r\nAssets/B.prefab" } }),
                Button("Import", 300, 200, isDefault: true),
                Button("Import All", 200, 200, enabled: false),
                Node(new Dictionary<string, object> { { "AXRole", "AXButton" }, { "AXDescription", "Cancel" }, { "AXPosition", new[] { 100.0, 200.0 } } }));

            var d = AxDialogMapper.Map(dialog).Info;
            Assert.AreEqual("Import Package", d.Title);
            Assert.AreEqual("The package contains 3 files.\nAssets/A.prefab\nAssets/B.prefab", d.Message);
            CollectionAssert.AreEqual(new[] { "Cancel", "Import" }, d.Labels, "chrome and disabled buttons are skipped; AXDescription labels an untitled button");
            Assert.AreEqual("prefabs", d.Subject);
        }

        [Test]
        public void LocalizedDialog_IsUnknown_ButAXCancelButtonStillNamesCancel()
        {
            var dialog = Node(new Dictionary<string, object> { { "AXRole", "AXWindow" }, { "AXSubrole", "AXDialog" }, { "AXModal", true } },
                Text("Les scènes ont été modifiées"),
                Text("Voulez-vous enregistrer les modifications ?"),
                Button("Enregistrer", 300, 100, isDefault: true),
                Button("Ne pas enregistrer", 300, 130),
                Button("Annuler", 300, 160, isCancel: true));
            var d = AxDialogMapper.Map(dialog).Info;
            Assert.AreEqual(ModalKind.Unknown, d.Kind);
            CollectionAssert.AreEqual(new[] { ModalButtonRole.Other, ModalButtonRole.Other, ModalButtonRole.Cancel }, d.Buttons.Select(b => b.Role).ToArray());
            Assert.IsNull(ModalDialogs.ResolveAutoAnswer(d.Kind, d.Labels, ModalPolicy.Save, ModalPolicy.Reload), "unknown dialogs are never auto-answered");
            Assert.AreSame(d.Buttons[2], NativeDialogs.ButtonForKey(d, ModalKey.Cancel));
            Assert.AreSame(d.Buttons[0], NativeDialogs.ButtonForKey(d, ModalKey.Default));
        }

        [Test]
        public void Id_IsStableForSameContent_AndChangesWithIt()
        {
            var a = AxDialogMapper.Map(StackedAlert()).Info.Id;
            var b = AxDialogMapper.Map(StackedAlert()).Info.Id;
            Assert.AreEqual(a, b);

            var changed = StackedAlert();
            changed.Children[2] = Text("Something else");
            Assert.AreNotEqual(a, AxDialogMapper.Map(changed).Info.Id);
        }

        [Test]
        public void SheetListedTwice_IsReportedOnce()
        {
            var sheet = Node(new Dictionary<string, object> { { "AXRole", "AXSheet" } }, Text("T"), Button("OK", 1, 1));
            var sheetAgain = Node(new Dictionary<string, object> { { "AXRole", "AXSheet" } }, Text("T"), Button("OK", 1, 1));
            var main = Node(new Dictionary<string, object> { { "AXRole", "AXWindow" }, { "AXSubrole", "AXStandardWindow" } }, sheet);
            Assert.AreEqual(1, AxDialogMapper.MapAll(new[] { main, sheetAgain }).Count);
        }

        [Test]
        public void ButtonsWithoutPositions_KeepTreeOrder()
        {
            var dialog = Node(new Dictionary<string, object> { { "AXRole", "AXSheet" } },
                Text("Title"),
                Node(new Dictionary<string, object> { { "AXRole", "AXButton" }, { "AXTitle", "B" } }),
                Node(new Dictionary<string, object> { { "AXRole", "AXButton" }, { "AXTitle", "A" } }));
            CollectionAssert.AreEqual(new[] { "B", "A" }, AxDialogMapper.Map(dialog).Info.Labels);
        }

        /// <summary>EditorWindow.ShowModal as 6000.6 exposes it: a modal window whose IMGUI buttons are no AXButtons.</summary>
        private static AxNode UnityDrawnModal(string title) =>
            Node(new Dictionary<string, object> { { "AXRole", "AXWindow" }, { "AXSubrole", "AXStandardWindow" }, { "AXTitle", title }, { "AXModal", true } },
                Button("", 10, 10, subrole: "AXCloseButton"),
                Text(title));

        [Test]
        public void UnityDrawnModalWindow_IsUnityModal_NeverAnswerable()
        {
            var mapped = AxDialogMapper.MapAll(new[] { UnityDrawnModal("Modal Probe") });
            Assert.AreEqual(1, mapped.Count);
            var d = mapped[0].Info;
            Assert.AreEqual(ModalKind.UnityModal, d.Kind);
            Assert.IsFalse(d.Answerable);
            Assert.IsFalse(d.TextComplete);
            Assert.AreEqual("Modal Probe", d.Title);
            Assert.AreEqual("macos-ax", d.Source);
            StringAssert.StartsWith("ax-unity:", d.Id);
            Assert.AreEqual(d.Id, AxDialogMapper.Map(UnityDrawnModal("Modal Probe")).Info.Id);
            StringAssert.Contains("Unity draws its buttons itself", d.Advice);
            Assert.IsFalse(d.SecurityPrompt);
            Assert.AreEqual(0, mapped[0].ButtonNodes.Count);
        }

        [Test]
        public void UnityDrawnModalWindow_PackageTrustAndBusyWindows()
        {
            var trust = AxDialogMapper.Map(UnityDrawnModal("Missing signature")).Info;
            Assert.IsTrue(trust.SecurityPrompt);
            Assert.AreEqual(ModalCategory.PackageTrust, trust.Category);
            Assert.AreEqual(ModalCategory.ByTitle, trust.CategoryBasis);

            var inferred = AxDialogMapper.Map(UnityDrawnModal("Signatur fehlt"), packageImportInFlight: true).Info;
            Assert.AreEqual(ModalCategory.ByImportInFlight, inferred.CategoryBasis);

            Assert.AreEqual(0, AxDialogMapper.MapAll(new[] { UnityDrawnModal("Hold On") }).Count, "a busy window is not a dialog");
        }

        private const string UnityExe = "/Applications/Unity/Hub/Editor/6000.6.4f1/Unity.app/Contents/MacOS/Unity";

        [Test]
        public void PermissionProblem_ForTheEditorItself_AsksForUnityWithoutARestart()
        {
            var h = MacAxModalBackend.PermissionProblem(100, 100, "", UnityExe, "/p");
            Assert.AreEqual(MacAxModalBackend.PermissionCode, h.Code);
            StringAssert.Contains("switch on Unity", h.Fix);
            StringAssert.Contains("/Applications/Unity/Hub/Editor/6000.6.4f1/Unity.app)", h.Fix);
            StringAssert.Contains("no restart is needed", h.Fix);
            StringAssert.Contains("switch on Unity", MacAxModalBackend.PermissionProblem(100, 0, "", "", "").Fix, "responsibility unknown: the editor itself");
        }

        [Test]
        public void PermissionProblem_ForAnEditorAnotherAppSpawned_NamesThatApp()
        {
            var h = MacAxModalBackend.PermissionProblem(100, 7, "/Applications/Claude.app/Contents/MacOS/Claude", UnityExe, "/Users/me/Game");
            StringAssert.Contains("started by Claude (/Applications/Claude.app)", h.Reason);
            StringAssert.Contains("switch on Claude", h.Fix);
            StringAssert.Contains("open -n -a \"/Applications/Unity/Hub/Editor/6000.6.4f1/Unity.app\" --args -projectPath \"/Users/me/Game\"", h.Fix);

            var bare = MacAxModalBackend.PermissionProblem(100, 7, "/opt/homebrew/bin/node", UnityExe, "");
            StringAssert.Contains("started by node (/opt/homebrew/bin/node)", bare.Reason);
            StringAssert.Contains("-projectPath \"<project>\"", bare.Fix);
        }

        [Test]
        public void AppBundleOf_TrimsToTheInnermostApp()
        {
            Assert.AreEqual("/Applications/Unity/Hub/Editor/6000.6.4f1/Unity.app", MacAxModalBackend.AppBundleOf(UnityExe));
            Assert.AreEqual("/A/Outer.app/Contents/Helpers/Inner.app", MacAxModalBackend.AppBundleOf("/A/Outer.app/Contents/Helpers/Inner.app/Contents/MacOS/inner"));
            Assert.AreEqual("", MacAxModalBackend.AppBundleOf("/usr/bin/node"));
            Assert.AreEqual("", MacAxModalBackend.AppBundleOf(null));
        }

        [Test]
        public void AxErrorNames_AreReadable()
        {
            StringAssert.Contains("APIDisabled", MacAxModalBackend.AxErrorName(-25211));
            StringAssert.Contains("CannotComplete", MacAxModalBackend.AxErrorName(-25204));
            Assert.AreEqual("AXError 42", MacAxModalBackend.AxErrorName(42));
        }
    }
}
