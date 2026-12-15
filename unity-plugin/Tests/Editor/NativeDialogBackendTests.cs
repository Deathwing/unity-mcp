// NativeDialogBackendTests — the platform seam for modal dialogs: backend
// selection per OS/environment, the shared answer logic (driven through a fake
// backend), watchdog → DialogTracker publication and policy auto-answer, the
// merge with EditorDialogEvents, and manage_dialog routing to the active
// backend. Everything here runs on any OS: no real dialog, no native call
// except the "Windows never loads mac/X11 libraries" guards.

using System;
using System.Collections.Generic;
using System.Linq;

using NUnit.Framework;

using UnityMCP;

namespace UnityMCP.Tests
{
    /// <summary>Scriptable IModalBackend: a list of "open" dialogs and a log of what was pressed.</summary>
    internal sealed class FakeModalBackend : IModalBackend
    {
        public string Name { get; set; } = "fake";
        public bool Experimental { get; set; }
        public bool Authoritative { get; set; }
        public bool CanPressButtons { get; set; } = true;
        public ModalBackendHealth Health = ModalBackendHealth.Healthy;
        public readonly List<ModalDialogInfo> Dialogs = new List<ModalDialogInfo>();
        public readonly List<string> Pressed = new List<string>();
        public bool CloseOnPress = true;
        /// <summary>Report the press as an error the input may still have survived (macOS AXPress ending a modal).</summary>
        public bool UncertainPress;

        public ModalBackendHealth Probe() => Health;
        public List<ModalDialogInfo> Scan() => Dialogs.ToList();

        public ModalPressOutcome PressButton(ModalDialogInfo dialog, ModalButtonInfo button)
        {
            Pressed.Add($"button:{button.Index}:{button.Label}");
            if (CloseOnPress) Dialogs.RemoveAll(d => d.Id == dialog.Id);
            return UncertainPress ? ModalPressOutcome.Uncertain("fake-click", "fake press error") : ModalPressOutcome.Ok("fake-click");
        }

        public ModalPressOutcome PressKey(ModalDialogInfo dialog, string key)
        {
            Pressed.Add("key:" + key);
            if (CloseOnPress) Dialogs.RemoveAll(d => d.Id == dialog.Id);
            return ModalPressOutcome.Ok("fake-key:" + key);
        }

        public static ModalDialogInfo SavePrompt(string id = "fake:1")
        {
            var info = new ModalDialogInfo
            {
                Present = true,
                Id = id,
                Source = "fake",
                Title = "Scene(s) Have Been Modified",
                Message = "Do you want to save the changes you made in the scenes:\nAssets/Scenes/Main.unity\nYour changes will be lost if you don't save them.",
                Buttons = new List<ModalButtonInfo>
                {
                    new ModalButtonInfo { Index = 0, Label = "Save", Role = ModalButtonRole.Save, IsDefault = true },
                    new ModalButtonInfo { Index = 1, Label = "Cancel", Role = ModalButtonRole.Cancel },
                    new ModalButtonInfo { Index = 2, Label = "Don't Save", Role = ModalButtonRole.Discard }
                }
            };
            info.Kind = ModalDialogs.Classify(info.Title, info.Message, info.Labels);
            info.Paths = ModalDialogs.ExtractPaths(info.Message);
            info.Subject = ModalDialogs.SubjectOf(info.Paths);
            return info;
        }

        /// <summary>What the X11 backend reports: a title, nothing else.</summary>
        public static ModalDialogInfo TitleOnly(string title, string id = "x11:0x3a00007") => new ModalDialogInfo
        {
            Present = true, Id = id, Source = "x11", Title = title, TextComplete = false,
            Kind = ModalDialogs.Classify(title, "", new List<string>())
        };
    }

    public class ModalBackendSelectorTests
    {
        private static Func<string, string> Env(params (string key, string value)[] vars)
        {
            var d = vars.ToDictionary(v => v.key, v => v.value);
            return k => d.TryGetValue(k, out var v) ? v : null;
        }

        [Test]
        public void Windows_DefaultsToVerifiedWin32InAnswerMode()
        {
            var s = ModalBackendSelector.Select(HostOs.Windows, Env());
            Assert.AreEqual("win32", s.BackendName);
            Assert.AreEqual(NativeDialogMode.Answer, s.Mode);
            Assert.IsFalse(s.Experimental);
            Assert.AreEqual("", s.Code);
            StringAssert.Contains("verified", s.PlatformSupport);
        }

        [Test]
        public void MacOS_IsVerifiedDetectOnlyByDefault_AndOptInAnswers()
        {
            var s = ModalBackendSelector.Select(HostOs.MacOS, Env());
            Assert.AreEqual("macos-ax", s.BackendName);
            Assert.AreEqual(NativeDialogMode.Detect, s.Mode);
            Assert.IsFalse(s.Experimental);
            StringAssert.Contains("verified", s.PlatformSupport);
            StringAssert.Contains("responsible for the editor", s.PlatformSupport);

            Assert.AreEqual(NativeDialogMode.Answer, ModalBackendSelector.Select(HostOs.MacOS, Env(("UNITY_MCP_NATIVE_DIALOGS", "1"))).Mode);
        }

        [Test]
        public void LinuxX11_IsOffByDefault_AndOptInDetectsOrAnswers()
        {
            // Regression: the X11 backend used to scan by default, swapping
            // Xlib's process-wide error handler from a timer thread every 2 s
            // while GTK used Xlib on the main thread. It is opt-in now.
            var s = ModalBackendSelector.Select(HostOs.Linux, Env(("DISPLAY", ":0"), ("XDG_SESSION_TYPE", "x11")));
            Assert.AreEqual(NativeDialogMode.Off, s.Mode);
            Assert.AreEqual("", s.BackendName, "no backend is even constructed");
            Assert.AreEqual("DISABLED", s.Code);
            StringAssert.Contains("UNITY_MCP_NATIVE_DIALOGS=detect", s.Reason);
            StringAssert.Contains("crash", s.Reason);
            Assert.IsTrue(s.Experimental);
            StringAssert.Contains("OFF by default", s.PlatformSupport);

            var detect = ModalBackendSelector.Select(HostOs.Linux, Env(("DISPLAY", ":0"), ("UNITY_MCP_NATIVE_DIALOGS", "detect")));
            Assert.AreEqual("x11", detect.BackendName);
            Assert.AreEqual(NativeDialogMode.Detect, detect.Mode);
            Assert.AreEqual("", detect.Code);

            var answer = ModalBackendSelector.Select(HostOs.Linux, Env(("DISPLAY", ":0"), ("UNITY_MCP_NATIVE_DIALOGS", "1")));
            Assert.AreEqual("x11", answer.BackendName);
            Assert.AreEqual(NativeDialogMode.Answer, answer.Mode);

            // Garbage is not an opt-in.
            Assert.AreEqual(NativeDialogMode.Off, ModalBackendSelector.Select(HostOs.Linux, Env(("DISPLAY", ":0"), ("UNITY_MCP_NATIVE_DIALOGS", "maybe"))).Mode);
        }

        [Test]
        public void MacOS_DefaultStaysDetect()
        {
            // AX is IPC with no process-global Xlib-style state: unchanged.
            Assert.AreEqual(NativeDialogMode.Detect, ModalBackendSelector.Select(HostOs.MacOS, Env()).Mode);
        }

        [Test]
        public void LinuxWayland_IsNotSupported_EvenWithXWaylandDisplay()
        {
            var s = ModalBackendSelector.Select(HostOs.Linux, Env(("XDG_SESSION_TYPE", "wayland"), ("WAYLAND_DISPLAY", "wayland-0"), ("DISPLAY", ":0")));
            Assert.AreEqual("", s.BackendName);
            Assert.AreEqual("NOT_SUPPORTED", s.Code);
            StringAssert.Contains("Wayland", s.Reason);
            StringAssert.Contains("GDK_BACKEND=x11", s.Reason);
            Assert.IsTrue(s.Experimental);

            var noX = ModalBackendSelector.Select(HostOs.Linux, Env(("WAYLAND_DISPLAY", "wayland-0")));
            Assert.AreEqual("NOT_SUPPORTED", noX.Code);
            StringAssert.Contains("Wayland", noX.Reason);
        }

        [Test]
        public void LinuxWayland_WithGdkBackendX11_UsesTheX11Backend()
        {
            var s = ModalBackendSelector.Select(HostOs.Linux, Env(("XDG_SESSION_TYPE", "wayland"), ("DISPLAY", ":1"), ("GDK_BACKEND", "x11"), ("UNITY_MCP_NATIVE_DIALOGS", "detect")));
            Assert.AreEqual("x11", s.BackendName);
            Assert.AreEqual("", s.Code);
        }

        [Test]
        public void Linux_WithoutDisplay_IsNotSupported()
        {
            var s = ModalBackendSelector.Select(HostOs.Linux, Env());
            Assert.AreEqual("NOT_SUPPORTED", s.Code);
            StringAssert.Contains("DISPLAY", s.Reason);
        }

        [Test]
        public void OtherOs_IsNotSupported()
        {
            var s = ModalBackendSelector.Select(HostOs.Other, Env());
            Assert.AreEqual("", s.BackendName);
            Assert.AreEqual("NOT_SUPPORTED", s.Code);
        }

        [Test]
        public void Off_DisablesScanningOnEveryPlatform()
        {
            foreach (var os in new[] { HostOs.Windows, HostOs.MacOS })
            {
                var s = ModalBackendSelector.Select(os, Env(("UNITY_MCP_NATIVE_DIALOGS", "0"), ("DISPLAY", ":0")));
                Assert.AreEqual(NativeDialogMode.Off, s.Mode, os.ToString());
                Assert.AreEqual("", s.BackendName, os.ToString());
                Assert.AreEqual("DISABLED", s.Code, os.ToString());
            }
            Assert.AreEqual(NativeDialogMode.Detect,
                ModalBackendSelector.Select(HostOs.Windows, Env(("UNITY_MCP_NATIVE_DIALOGS", "detect"))).Mode);
        }

        [Test]
        public void ParseMode_AcceptsSynonymsAndIgnoresGarbage()
        {
            Assert.AreEqual(NativeDialogMode.Answer, ModalBackendSelector.ParseMode(" ON "));
            Assert.AreEqual(NativeDialogMode.Answer, ModalBackendSelector.ParseMode("true"));
            Assert.AreEqual(NativeDialogMode.Detect, ModalBackendSelector.ParseMode("read-only"));
            Assert.AreEqual(NativeDialogMode.Off, ModalBackendSelector.ParseMode("off"));
            Assert.IsNull(ModalBackendSelector.ParseMode("maybe"));
            Assert.IsNull(ModalBackendSelector.ParseMode(""));
            // Garbage falls back to the platform default rather than to "off".
            Assert.AreEqual(NativeDialogMode.Detect, ModalBackendSelector.Select(HostOs.MacOS, Env(("UNITY_MCP_NATIVE_DIALOGS", "maybe"))).Mode);
        }

        [Test]
        public void ThisEditor_SelectsTheBackendForItsOwnOs()
        {
            var expected = ModalBackendSelector.Select(ModalBackendSelector.CurrentOs(), Environment.GetEnvironmentVariable);
            Assert.AreEqual(expected.BackendName, NativeDialogs.Selection.BackendName);
            Assert.AreEqual(expected.Mode, NativeDialogs.Selection.Mode);
            if (ModalBackendSelector.CurrentOs() == HostOs.Windows && expected.Mode != NativeDialogMode.Off)
                Assert.IsInstanceOf<Win32ModalBackend>(NativeDialogs.Backend);
        }

        [Test]
        public void ForeignBackends_ReportNotSupportedInsteadOfCrashing_WhenTheirLibrariesAreMissing()
        {
            // On Windows (where this suite runs) the macOS framework and libX11
            // do not exist: DllImport binds lazily, so constructing is safe and
            // probing must turn the load failure into a structured status.
            if (ModalBackendSelector.CurrentOs() != HostOs.Windows) Assert.Ignore("Windows-only guard.");
            var mac = new MacAxModalBackend().Probe();
            Assert.IsFalse(mac.Ok);
            Assert.AreEqual("NOT_SUPPORTED", mac.Code);

            var x11 = new X11ModalBackend();
            var probe = x11.Probe();
            Assert.IsFalse(probe.Ok);
            Assert.AreEqual("NOT_SUPPORTED", probe.Code);
            Assert.AreEqual(0, NativeDialogs.ScanSafe(x11).Count);
            Assert.AreEqual(0, NativeDialogs.ScanSafe(new MacAxModalBackend()).Count);
        }
    }

    public class NativeDialogServiceTests
    {
        private string _savePolicy, _externalPolicy;
        private IDisposable _quiet;

        [SetUp]
        public void SetUp()
        {
            // Keep the real watchdog (MCPServer's) from re-publishing real
            // scans over the state these tests assert on.
            _quiet = EditorModalWatchdog.SuppressProductionForTests();
            DialogTracker.ResetForTests();
            _savePolicy = ModalPolicy.SaveChanges;
            _externalPolicy = ModalPolicy.ExternalChange;
        }

        [TearDown]
        public void TearDown()
        {
            DialogTracker.ResetForTests();
            var hook = ModalPolicy.PersistRequested;
            ModalPolicy.PersistRequested = null;
            ModalPolicy.Restore(_savePolicy, _externalPolicy);
            ModalPolicy.PersistRequested = hook;
            _quiet?.Dispose();
        }

        private static void SetPolicy(string save, string external)
        {
            var hook = ModalPolicy.PersistRequested;
            ModalPolicy.PersistRequested = null;
            try { Assert.IsNull(ModalPolicy.Apply(save, external)); }
            finally { ModalPolicy.PersistRequested = hook; }
        }

        // ── Inspect / Answer through the active backend ───────────────

        [Test]
        public void Inspect_ReturnsTheBackendsFirstDialog()
        {
            var fake = new FakeModalBackend();
            fake.Dialogs.Add(FakeModalBackend.SavePrompt());
            using (NativeDialogs.OverrideForTests(fake, NativeDialogMode.Answer))
            {
                var info = NativeDialogs.Inspect();
                Assert.IsTrue(info.Present);
                Assert.AreEqual("fake:1", info.Id);
                fake.Dialogs.Clear();
                Assert.IsFalse(NativeDialogs.Inspect().Present);
            }
        }

        [Test]
        public void Answer_ByIndex_PressesThatButtonAndReportsClosure()
        {
            var fake = new FakeModalBackend();
            fake.Dialogs.Add(FakeModalBackend.SavePrompt());
            using (NativeDialogs.OverrideForTests(fake, NativeDialogMode.Answer))
            {
                var r = NativeDialogs.Answer(null, 2, null);
                Assert.AreEqual("clicked", r.Status, r.Note);
                CollectionAssert.AreEqual(new[] { "button:2:Don't Save" }, fake.Pressed);
                Assert.AreEqual("fake-click", r.Via);
                StringAssert.Contains("DISCARDED", r.Note);
            }
        }

        [Test]
        public void Answer_ByIntentWord_MatchesTheLabel()
        {
            var fake = new FakeModalBackend();
            fake.Dialogs.Add(FakeModalBackend.SavePrompt());
            using (NativeDialogs.OverrideForTests(fake, NativeDialogMode.Answer))
            {
                Assert.AreEqual("clicked", NativeDialogs.Answer("discard", -1, null).Status);
                CollectionAssert.AreEqual(new[] { "button:2:Don't Save" }, fake.Pressed);
            }
        }

        [Test]
        public void Answer_ByKey_OnAButtonBackend_PressesTheDefaultOrCancelButton()
        {
            var fake = new FakeModalBackend();
            using (NativeDialogs.OverrideForTests(fake, NativeDialogMode.Answer))
            {
                fake.Dialogs.Add(FakeModalBackend.SavePrompt("a"));
                Assert.AreEqual("clicked", NativeDialogs.Answer(null, -1, "default").Status);
                fake.Dialogs.Add(FakeModalBackend.SavePrompt("b"));
                Assert.AreEqual("clicked", NativeDialogs.Answer(null, -1, "cancel").Status);
                CollectionAssert.AreEqual(new[] { "button:0:Save", "button:1:Cancel" }, fake.Pressed);

                // No button marked default → refuse rather than guess.
                var noDefault = FakeModalBackend.SavePrompt("c");
                noDefault.Buttons.ForEach(b => b.IsDefault = false);
                fake.Dialogs.Add(noDefault);
                Assert.AreEqual("unknown_button", NativeDialogs.Answer(null, -1, "default").Status);
                Assert.AreEqual(2, fake.Pressed.Count);
            }
        }

        [Test]
        public void Answer_UnknownButtonAndOutOfRangeIndex_PressNothing()
        {
            var fake = new FakeModalBackend();
            fake.Dialogs.Add(FakeModalBackend.SavePrompt());
            using (NativeDialogs.OverrideForTests(fake, NativeDialogMode.Answer))
            {
                Assert.AreEqual("unknown_button", NativeDialogs.Answer("reload", -1, null).Status);
                Assert.AreEqual("unknown_button", NativeDialogs.Answer(null, 7, null).Status);
                Assert.AreEqual("unknown_button", NativeDialogs.Answer(null, -1, "sideways").Status);
                Assert.AreEqual(0, fake.Pressed.Count);
            }
        }

        [Test]
        public void Answer_NoDialog()
        {
            using (NativeDialogs.OverrideForTests(new FakeModalBackend(), NativeDialogMode.Answer))
                Assert.AreEqual("no_dialog", NativeDialogs.Answer("save", -1, null).Status);
        }

        [Test]
        public void Answer_StillOpen_WhenTheDialogIgnoresTheClick()
        {
            var fake = new FakeModalBackend { CloseOnPress = false, Experimental = true };
            fake.Dialogs.Add(FakeModalBackend.SavePrompt());
            using (NativeDialogs.OverrideForTests(fake, NativeDialogMode.Answer, experimental: true))
            {
                var r = NativeDialogs.Answer("save", -1, null);
                Assert.AreEqual("still_open", r.Status);
                StringAssert.Contains("experimental", r.Note);
            }
        }

        [Test]
        public void Answer_UncertainPress_CountsOnlyWhenTheDialogCloses()
        {
            var fake = new FakeModalBackend { UncertainPress = true };
            fake.Dialogs.Add(FakeModalBackend.SavePrompt());
            using (NativeDialogs.OverrideForTests(fake, NativeDialogMode.Answer))
            {
                var closed = NativeDialogs.Answer(null, 2, null);
                Assert.AreEqual("clicked", closed.Status, closed.Note);
                StringAssert.Contains("(the platform reported fake press error); the dialog closed", closed.Note);

                fake.CloseOnPress = false;
                fake.Dialogs.Add(FakeModalBackend.SavePrompt("fake:2"));
                var open = NativeDialogs.Answer(null, 2, null);
                Assert.AreEqual("failed", open.Status);
                Assert.AreEqual(ToolErrorCodes.ToolError, open.Code);
                StringAssert.Contains("fake press error", open.Note);
            }
        }

        [Test]
        public void MacAxPress_ModalEndingErrorsWaitForTheCloseAndOthersFail()
        {
            Assert.IsTrue(MacAxModalBackend.PressOutcome(0).Sent);
            Assert.IsTrue(MacAxModalBackend.PressOutcome(-25200).Unconfirmed, "kAXErrorFailure");
            Assert.IsTrue(MacAxModalBackend.PressOutcome(-25204).Unconfirmed, "kAXErrorCannotComplete");
            var apiDisabled = MacAxModalBackend.PressOutcome(-25211);
            Assert.IsFalse(apiDisabled.Sent || apiDisabled.Unconfirmed);
            StringAssert.Contains("kAXErrorAPIDisabled", apiDisabled.Error);
        }

        [Test]
        public void Answer_InDetectMode_IsRefusedWithoutPressing()
        {
            var fake = new FakeModalBackend { Experimental = true };
            fake.Dialogs.Add(FakeModalBackend.SavePrompt());
            using (NativeDialogs.OverrideForTests(fake, NativeDialogMode.Detect, experimental: true))
            {
                var r = NativeDialogs.Answer("save", -1, null);
                Assert.AreEqual("answering_disabled", r.Status);
                StringAssert.Contains("UNITY_MCP_NATIVE_DIALOGS=1", r.Fix);
                Assert.AreEqual(0, fake.Pressed.Count);
                Assert.IsTrue(r.Dialog.Present, "the refusal still describes the dialog");
            }
        }

        [Test]
        public void Answer_WhenPermissionIsMissing_ReportsTheCodeAndFix()
        {
            var fake = new FakeModalBackend
            {
                Health = ModalBackendHealth.Problem(MacAxModalBackend.PermissionCode, "no AX trust", "System Settings > Privacy & Security > Accessibility")
            };
            fake.Dialogs.Add(FakeModalBackend.SavePrompt());
            using (NativeDialogs.OverrideForTests(fake, NativeDialogMode.Answer))
            {
                var r = NativeDialogs.Answer("save", -1, null);
                Assert.AreEqual("unsupported", r.Status);
                Assert.AreEqual("ACCESSIBILITY_PERMISSION_REQUIRED", r.Code);
                StringAssert.Contains("Privacy & Security", r.Fix);
                Assert.AreEqual(0, fake.Pressed.Count);
                Assert.IsFalse(NativeDialogs.Inspect().Present, "an unhealthy backend reports nothing rather than guessing");
            }
        }

        [Test]
        public void Answer_WithNoBackend_IsUnsupported()
        {
            using (NativeDialogs.OverrideForTests(null, NativeDialogMode.Off))
            {
                var r = NativeDialogs.Answer("save", -1, null);
                Assert.AreEqual("unsupported", r.Status);
                Assert.AreEqual("NOT_SUPPORTED", r.Code);
            }
        }

        [Test]
        public void KeyOnlyBackend_SendsKeysAndMapsOnlyCancelRequests()
        {
            var fake = new FakeModalBackend { Name = "x11", CanPressButtons = false, Experimental = true };
            var labels = new List<string> { "OK", "Cancel" };
            using (NativeDialogs.OverrideForTests(fake, NativeDialogMode.Answer, experimental: true))
            {
                fake.Dialogs.Add(FakeModalBackend.TitleOnly("Scene(s) Have Been Modified", "x11:0x1"));
                Assert.AreEqual("clicked", NativeDialogs.Answer(null, -1, "default").Status);

                // Two known buttons, not a save prompt: Escape is the Cancel button.
                fake.Dialogs.Add(FakeModalBackend.TitleOnly("Import Settings", "x11:0x2"));
                Assert.AreEqual("clicked", NativeDialogs.Answer("Cancel", -1, null, labels).Status);

                fake.Dialogs.Add(FakeModalBackend.TitleOnly("Import Settings", "x11:0x3"));
                Assert.AreEqual("clicked", NativeDialogs.Answer(null, 1, null, labels).Status, "index 1 is Cancel per the events labels");

                CollectionAssert.AreEqual(new[] { "key:default", "key:cancel", "key:cancel" }, fake.Pressed);

                // A specific non-cancel button cannot be reached by key: refused, nothing sent.
                fake.Dialogs.Add(FakeModalBackend.TitleOnly("Import Settings", "x11:0x4"));
                var r = NativeDialogs.Answer("OK", -1, null, labels);
                Assert.AreEqual("unsupported_button", r.Status);
                Assert.AreEqual("NOT_SUPPORTED", r.Code);
                StringAssert.Contains("key:'default'", r.Note);
                Assert.AreEqual("unsupported_button", NativeDialogs.Answer(null, 0, null, labels).Status);
                Assert.AreEqual(3, fake.Pressed.Count);
            }
        }

        [Test]
        public void KeyOnlyBackend_CancelOnASavePrompt_IsRefused_NeverSentAsEscape()
        {
            // Regression: Unity maps Escape to the save prompt's "Don't Save"
            // slot, so an X11 "Cancel" (sent as Escape) DISCARDED the work.
            var fake = new FakeModalBackend { Name = "x11", CanPressButtons = false, Experimental = true };
            var labels = new List<string> { "Save", "Don't Save", "Cancel" };
            using (NativeDialogs.OverrideForTests(fake, NativeDialogMode.Answer, experimental: true))
            {
                fake.Dialogs.Add(FakeModalBackend.TitleOnly("Scene(s) Have Been Modified", "x11:0x1"));

                var byLabel = NativeDialogs.Answer("Cancel", -1, null, labels);
                Assert.AreEqual("unsupported_button", byLabel.Status);
                Assert.AreEqual("NOT_SUPPORTED", byLabel.Code);
                StringAssert.Contains("Don't Save", byLabel.Note);
                StringAssert.Contains("yourself in the editor", byLabel.Note);

                Assert.AreEqual("NOT_SUPPORTED", NativeDialogs.Answer(null, 2, null, labels).Code, "by index");
                Assert.AreEqual("NOT_SUPPORTED", NativeDialogs.Answer(null, -1, "cancel", labels).Code, "explicit key:'cancel'");
                Assert.AreEqual("NOT_SUPPORTED", NativeDialogs.Answer(null, -1, "cancel").Code, "save prompt recognised from its title alone");

                // Unknown buttons, or three of them, are refused too (Escape = the middle slot).
                fake.Dialogs.Clear();
                fake.Dialogs.Add(FakeModalBackend.TitleOnly("Something", "x11:0x2"));
                Assert.AreEqual("NOT_SUPPORTED", NativeDialogs.Answer(null, -1, "cancel").Code, "labels unknown");
                Assert.AreEqual("NOT_SUPPORTED", NativeDialogs.Answer(null, -1, "cancel", new List<string> { "Apply", "Revert", "Cancel" }).Code, "three buttons");

                Assert.AreEqual(0, fake.Pressed.Count, "no key was sent");
            }
        }

        // ── Watchdog → tracker, policy auto-answer ────────────────────

        [Test]
        public void Watchdog_PublishesToTrackerWithTheBackendAsSource()
        {
            var fake = new FakeModalBackend { Name = "macos-ax", Experimental = true };
            fake.Dialogs.Add(FakeModalBackend.SavePrompt("ax:1"));
            using var dog = new EditorModalWatchdog(fake, NativeDialogMode.Detect, startTimer: false);
            dog.RunOnce();

            var open = DialogTracker.CurrentlyOpen();
            Assert.AreEqual(1, open.Count);
            Assert.AreEqual("macos-ax", open[0].Source);
            Assert.IsFalse(open[0].Answerable, "detect mode never claims it can answer");
            Assert.IsTrue(EditorHealth.ModalPresent);
            Assert.AreEqual("macos-ax", EditorHealth.ModalSource);
            Assert.IsFalse(EditorHealth.ModalAnswerable);
            StringAssert.Contains("tell the user", EditorHealth.Describe());

            fake.Dialogs.Clear();
            dog.RunOnce();
            Assert.IsFalse(EditorHealth.ModalPresent);
        }

        [Test]
        public void Watchdog_AutoAnswersPerPolicy_OnlyInAnswerMode()
        {
            SetPolicy("save", null);
            var detectOnly = new FakeModalBackend { CloseOnPress = false };
            detectOnly.Dialogs.Add(FakeModalBackend.SavePrompt());
            using (var dog = new EditorModalWatchdog(detectOnly, NativeDialogMode.Detect, startTimer: false))
                dog.RunOnce();
            Assert.AreEqual(0, detectOnly.Pressed.Count);

            var answering = new FakeModalBackend();
            answering.Dialogs.Add(FakeModalBackend.SavePrompt());
            using (var dog = new EditorModalWatchdog(answering, NativeDialogMode.Answer, startTimer: false))
            {
                dog.RunOnce();
                CollectionAssert.AreEqual(new[] { "button:0:Save" }, answering.Pressed);
                Assert.IsTrue(EditorHealth.AutoDismissAttempted);
            }
        }

        [Test]
        public void Watchdog_AskPolicyAndKeyOnlyBackends_NeverAutoAnswer()
        {
            SetPolicy("ask", "reload");
            var fake = new FakeModalBackend();
            fake.Dialogs.Add(FakeModalBackend.SavePrompt());
            using (var dog = new EditorModalWatchdog(fake, NativeDialogMode.Answer, startTimer: false))
            {
                dog.RunOnce();
                Assert.IsTrue(DialogTracker.Primary().Answerable);
            }
            Assert.AreEqual(0, fake.Pressed.Count);

            var keyOnly = new FakeModalBackend { Name = "x11", CanPressButtons = false };
            keyOnly.Dialogs.Add(FakeModalBackend.TitleOnly("Asset modified externally — reload from disk?"));
            using (var dog = new EditorModalWatchdog(keyOnly, NativeDialogMode.Answer, startTimer: false))
                dog.RunOnce();
            Assert.AreEqual(0, keyOnly.Pressed.Count);
        }

        [Test]
        public void Watchdog_StopsAfterMaxAttemptsForTheSameDialog()
        {
            SetPolicy("discard", null);
            var fake = new FakeModalBackend { CloseOnPress = false };
            fake.Dialogs.Add(FakeModalBackend.SavePrompt());
            using var dog = new EditorModalWatchdog(fake, NativeDialogMode.Answer, startTimer: false);
            for (var i = 0; i < 8; i++) dog.RunOnce();
            Assert.AreEqual(5, fake.Pressed.Count);
            Assert.IsTrue(fake.Pressed.All(p => p == "button:2:Don't Save"));
        }

        [Test]
        public void Watchdog_UnhealthyBackend_IsBlind_NotEmpty()
        {
            DialogTracker.OnShownEvents("e", "x", "Old", "", null, null, DateTime.UtcNow.AddSeconds(-(DialogTracker.EventsOnlyGraceSeconds + 5)));
            var fake = new FakeModalBackend { Authoritative = true, Health = ModalBackendHealth.Problem("ACCESSIBILITY_PERMISSION_REQUIRED", "x", "y") };
            fake.Dialogs.Add(FakeModalBackend.SavePrompt());
            using (var dog = new EditorModalWatchdog(fake, NativeDialogMode.Answer, startTimer: false))
                dog.RunOnce();
            Assert.AreEqual(1, DialogTracker.CurrentlyOpen().Count, "a blind scan must not drop what EditorDialogEvents reported");
            Assert.AreEqual("editor-events", DialogTracker.Primary().Source);
        }

        // ── Merge with EditorDialogEvents ─────────────────────────────

        [Test]
        public void Tracker_FillsTitleOnlyNativeSightingFromEvents()
        {
            DialogTracker.OnShownNative("x11", "x11:0x1", "Scene(s) Have Been Modified", "", ModalKind.Unknown, new string[0], answerable: true, textComplete: false);
            DialogTracker.OnShownEvents("e1", "EditorUtility", "Scene(s) Have Been Modified",
                "Do you want to save the changes you made in the scenes:\nAssets/Scenes/A.unity", new[] { "Save", "Don't Save", "Cancel" }, "Warning", DateTime.UtcNow);

            var open = DialogTracker.CurrentlyOpen();
            Assert.AreEqual(1, open.Count);
            var d = open[0];
            Assert.AreEqual("x11", d.Source);
            Assert.IsTrue(d.Answerable);
            StringAssert.Contains("Assets/Scenes/A.unity", d.Message);
            CollectionAssert.AreEqual(new[] { "Save", "Don't Save", "Cancel" }, d.Buttons);
            Assert.AreEqual(ModalKind.SaveChanges, d.Kind);
            CollectionAssert.AreEqual(new[] { "x11", "editor-events" }, d.ReportedBy);
            Assert.IsTrue(EditorHealth.ModalAnswerable);
            StringAssert.Contains("Assets/Scenes/A.unity", EditorHealth.ModalText);
        }

        [Test]
        public void Tracker_UntitledNativeSighting_MergesOnlyWithASingleEventsEntry()
        {
            DialogTracker.OnShownNative("x11", "x11:0x2", "", "", ModalKind.Unknown, null, answerable: false, textComplete: false);
            DialogTracker.OnShownEvents("e1", "x", "Only", "M", new[] { "OK" }, null, DateTime.UtcNow);
            Assert.AreEqual(1, DialogTracker.CurrentlyOpen().Count);
            Assert.AreEqual("Only", DialogTracker.Primary().Title);

            DialogTracker.OnShownEvents("e2", "x", "Second", "M2", new[] { "OK" }, null, DateTime.UtcNow);
            Assert.AreEqual(3, DialogTracker.CurrentlyOpen().Count, "ambiguous: nothing is merged");
        }

        [Test]
        public void Tracker_CompleteTextNativeSighting_RequiresTitleAndMessage()
        {
            DialogTracker.OnShownNative("macos-ax", "ax:1", "Save?", "Body A", ModalKind.Unknown, new[] { "OK" }, answerable: true);
            DialogTracker.OnShownEvents("e1", "x", "Save?", "Body B", new[] { "OK" }, null, DateTime.UtcNow);
            Assert.AreEqual(2, DialogTracker.CurrentlyOpen().Count);
            DialogTracker.OnShownEvents("e2", "x", "Save?", "Body A", new[] { "OK" }, null, DateTime.UtcNow);
            Assert.AreEqual(2, DialogTracker.CurrentlyOpen().Count, "e2 folds into the native entry; e1 stays separate");
        }

        [Test]
        public void Tracker_OnlyAuthoritativeClearsDropStaleEventsEntries()
        {
            DialogTracker.OnShownEvents("old", "x", "Old", "", null, null, DateTime.UtcNow.AddSeconds(-(DialogTracker.EventsOnlyGraceSeconds + 1)));
            DialogTracker.OnClearedNative(authoritative: false);
            Assert.AreEqual(1, DialogTracker.CurrentlyOpen().Count);
            DialogTracker.OnClearedNative(authoritative: true);
            Assert.AreEqual(0, DialogTracker.CurrentlyOpen().Count);
        }

        [Test]
        public void Tracker_ReSightingKeepsIdentity_NewIdReplaces()
        {
            DialogTracker.OnShownNative("fake", "fake:1", "T", "M", "unknown", new[] { "OK" }, answerable: true);
            var id = DialogTracker.Primary().Id;
            DialogTracker.OnShownNative("fake", "fake:1", "T", "M2", "unknown", new[] { "OK" }, answerable: true);
            Assert.AreEqual(id, DialogTracker.Primary().Id);
            Assert.AreEqual("M2", DialogTracker.Primary().Message);
            DialogTracker.OnShownNative("fake", "fake:2", "T2", "M", "unknown", new[] { "OK" }, answerable: true);
            Assert.AreNotEqual(id, DialogTracker.Primary().Id);
            Assert.AreEqual(2, DialogTracker.EventsSince(DateTime.UtcNow.AddMinutes(-1)).Count);
        }

        // ── manage_dialog routes to the active backend ────────────────

        private static Dictionary<string, object> Call(params (string key, object value)[] args) =>
            (Dictionary<string, object>)DialogTools.ManageDialog(args.ToDictionary(a => a.key, a => a.value));

        [Test]
        public void ManageDialogGet_ReportsTheBackendsDialogAndPlatformSupport()
        {
            var fake = new FakeModalBackend { Experimental = true };
            fake.Dialogs.Add(FakeModalBackend.SavePrompt());
            using (NativeDialogs.OverrideForTests(fake, NativeDialogMode.Answer, experimental: true))
            {
                var r = Call(("action", "get"));
                Assert.AreEqual(true, r["dialogPresent"]);
                Assert.AreEqual(true, r["answerable"]);
                Assert.AreEqual("fake", r["source"]);
                Assert.AreEqual("Scene(s) Have Been Modified", r["title"]);
                Assert.AreEqual(3, ((List<object>)r["buttons"]).Count);
                Assert.AreEqual(true, r["experimental"]);
                Assert.IsTrue(r.ContainsKey("platformSupport"));
                var backend = (Dictionary<string, object>)r["backend"];
                Assert.AreEqual("fake", backend["name"]);
                Assert.AreEqual("answer", backend["mode"]);
                Assert.AreEqual(true, backend["healthy"]);
                CollectionAssert.AreEqual(new object[] { "Assets/Scenes/Main.unity" }, (List<object>)r["paths"]);
            }
        }

        [Test]
        public void ManageDialogGet_DetectMode_IsNotAnswerable()
        {
            var fake = new FakeModalBackend { Experimental = true };
            fake.Dialogs.Add(FakeModalBackend.SavePrompt());
            using (NativeDialogs.OverrideForTests(fake, NativeDialogMode.Detect, experimental: true))
            {
                var r = Call(("action", "get"));
                Assert.AreEqual(true, r["dialogPresent"]);
                Assert.AreEqual(false, r["answerable"]);
                Assert.AreEqual("detect", ((Dictionary<string, object>)r["backend"])["mode"]);
                StringAssert.Contains("Tell the user", (string)r["note"]);
            }
        }

        [Test]
        public void ManageDialogGet_PermissionMissing_ExplainsWhyNothingIsSeen()
        {
            var fake = new FakeModalBackend
            {
                Experimental = true,
                Health = ModalBackendHealth.Problem("ACCESSIBILITY_PERMISSION_REQUIRED", "not trusted", "System Settings > Privacy & Security > Accessibility")
            };
            fake.Dialogs.Add(FakeModalBackend.SavePrompt());
            using (NativeDialogs.OverrideForTests(fake, NativeDialogMode.Answer, experimental: true))
            {
                var r = Call(("action", "get"));
                Assert.AreEqual(false, r["dialogPresent"]);
                var backend = (Dictionary<string, object>)r["backend"];
                Assert.AreEqual(false, backend["healthy"]);
                Assert.AreEqual("ACCESSIBILITY_PERMISSION_REQUIRED", backend["code"]);
                StringAssert.Contains("Privacy & Security", (string)backend["fix"]);
                StringAssert.Contains("ACCESSIBILITY_PERMISSION_REQUIRED", (string)r["note"]);

                var a = Call(("action", "answer"), ("button", "Save"));
                Assert.AreEqual("ACCESSIBILITY_PERMISSION_REQUIRED", a["code"]);
                Assert.IsTrue(a.ContainsKey("error"));
                Assert.AreEqual(0, fake.Pressed.Count);
            }
        }

        [Test]
        public void ManageDialogGet_KeyOnlyBackend_FillsTextFromEditorEvents()
        {
            var fake = new FakeModalBackend { Name = "x11", CanPressButtons = false, Experimental = true };
            fake.Dialogs.Add(FakeModalBackend.TitleOnly("Scene(s) Have Been Modified"));
            DialogTracker.OnShownEvents("e1", "EditorUtility", "Scene(s) Have Been Modified",
                "Do you want to save the changes you made in the scenes:\nAssets/Scenes/B.unity", new[] { "Save", "Don't Save", "Cancel" }, null, DateTime.UtcNow);
            using (NativeDialogs.OverrideForTests(fake, NativeDialogMode.Answer, experimental: true))
            {
                var r = Call(("action", "get"));
                Assert.AreEqual("x11", r["source"]);
                Assert.AreEqual(false, r["textComplete"]);
                Assert.AreEqual("editor-events", r["textFrom"]);
                StringAssert.Contains("Assets/Scenes/B.unity", (string)r["message"]);
                Assert.AreEqual(3, ((List<object>)r["buttons"]).Count);
                CollectionAssert.AreEqual(new object[] { "default", "cancel" }, (List<object>)r["answerKeys"]);
                CollectionAssert.AreEqual(new object[] { "Assets/Scenes/B.unity" }, (List<object>)r["paths"]);

                // "Cancel" by label on a save prompt → refused (Escape would be Don't Save).
                var a = Call(("action", "answer"), ("button", "Cancel"));
                Assert.AreEqual("NOT_SUPPORTED", a["code"], (string)a["error"]);
                Assert.AreEqual("unsupported_button", a["status"]);
                Assert.AreEqual(0, fake.Pressed.Count);
            }
        }

        [Test]
        public void ManageDialogAnswer_RoutesToTheActiveBackend()
        {
            var fake = new FakeModalBackend();
            fake.Dialogs.Add(FakeModalBackend.SavePrompt());
            using (NativeDialogs.OverrideForTests(fake, NativeDialogMode.Answer))
            {
                var r = Call(("action", "answer"), ("buttonIndex", 1L));
                Assert.AreEqual("clicked", r["status"], (string)r["note"]);
                Assert.AreEqual(1, r["requestedButtonIndex"]);
                Assert.AreEqual("fake", r["source"]);
                CollectionAssert.AreEqual(new[] { "button:1:Cancel" }, fake.Pressed);
                Assert.IsFalse(EditorHealth.ModalPresent, "the closed dialog is cleared from the tracker");

                fake.Dialogs.Add(FakeModalBackend.SavePrompt("fake:2"));
                var k = Call(("action", "answer"), ("key", "default"));
                Assert.AreEqual("clicked", k["status"]);
                Assert.AreEqual("default", k["requestedKey"]);
                Assert.AreEqual("button:0:Save", fake.Pressed.Last());
            }
        }

        [Test]
        public void ManageDialogAnswer_DetectMode_ReturnsStructuredError()
        {
            var fake = new FakeModalBackend { Experimental = true };
            fake.Dialogs.Add(FakeModalBackend.SavePrompt());
            using (NativeDialogs.OverrideForTests(fake, NativeDialogMode.Detect, experimental: true))
            {
                var r = Call(("action", "answer"), ("button", "Save"));
                Assert.AreEqual("NOT_SUPPORTED", r["code"]);
                Assert.AreEqual("answering_disabled", r["status"]);
                StringAssert.Contains("UNITY_MCP_NATIVE_DIALOGS=1", (string)r["suggestion"]);
                Assert.AreEqual(0, fake.Pressed.Count);
            }
        }

        // ── Review regressions: no guessing, no success-shaped refusals ──

        private static ModalDialogInfo Dialog(string id, string title, string message, params string[] labels)
        {
            var info = new ModalDialogInfo { Present = true, Id = id, Source = "fake", Title = title, Message = message };
            for (var i = 0; i < labels.Length; i++)
                info.Buttons.Add(new ModalButtonInfo { Index = i, Label = labels[i], Role = ModalDialogs.RoleOf(labels[i]) });
            info.Kind = ModalDialogs.Classify(title, message, info.Labels);
            return info;
        }

        [Test]
        public void Watchdog_SavePolicy_NeverAnswersAYesNoReplacePrompt()
        {
            // Regression: any Yes/No dialog was classified as a save prompt, so
            // saveChanges:"save" clicked Yes on "File already exists… replace?".
            SetPolicy("save", null);
            var fake = new FakeModalBackend { CloseOnPress = false };
            fake.Dialogs.Add(Dialog("fake:replace", "Replace?", "File already exists… replace?", "Yes", "No"));
            using (var dog = new EditorModalWatchdog(fake, NativeDialogMode.Answer, startTimer: false))
            {
                dog.RunOnce();
                dog.RunOnce();
            }
            Assert.AreEqual(0, fake.Pressed.Count, "an unknown Yes/No dialog is never auto-answered");
            Assert.AreEqual(ModalKind.Unknown, fake.Dialogs[0].Kind);
            Assert.IsFalse(EditorHealth.AutoDismissAttempted);

            // …while a real save prompt under the same policy is.
            var save = new FakeModalBackend();
            save.Dialogs.Add(FakeModalBackend.SavePrompt());
            using (var dog = new EditorModalWatchdog(save, NativeDialogMode.Answer, startTimer: false))
                dog.RunOnce();
            CollectionAssert.AreEqual(new[] { "button:0:Save" }, save.Pressed);
        }

        [Test]
        public void Answer_Save_NeverResolvesToDontSave()
        {
            var fake = new FakeModalBackend();
            using (NativeDialogs.OverrideForTests(fake, NativeDialogMode.Answer))
            {
                fake.Dialogs.Add(FakeModalBackend.SavePrompt("a"));
                Assert.AreEqual("clicked", NativeDialogs.Answer("save", -1, null).Status);
                fake.Dialogs.Add(FakeModalBackend.SavePrompt("b"));
                Assert.AreEqual("clicked", NativeDialogs.Answer("don't save", -1, null).Status);
                CollectionAssert.AreEqual(new[] { "button:0:Save", "button:2:Don't Save" }, fake.Pressed);

                // Only a negated "save" on the dialog: "save" must not land on it.
                fake.Dialogs.Add(Dialog("c", "Close?", "Close the window?", "Don't Save", "Cancel"));
                var r = NativeDialogs.Answer("save", -1, null);
                Assert.AreEqual("unknown_button", r.Status);
                Assert.AreEqual("INVALID_ARGS", r.Code);
                Assert.AreNotEqual("Don't Save", r.DidYouMean, "never suggest the negation of what was asked");
                Assert.AreEqual(2, fake.Pressed.Count);
            }
        }

        [Test]
        public void ManageDialogAnswer_UnknownButton_IsInvalidArgsListingTheButtons()
        {
            var fake = new FakeModalBackend();
            fake.Dialogs.Add(FakeModalBackend.SavePrompt());
            using (NativeDialogs.OverrideForTests(fake, NativeDialogMode.Answer))
            {
                var r = Call(("action", "answer"), ("button", "Cancle"));
                Assert.AreEqual("INVALID_ARGS", r["code"]);
                Assert.IsTrue(r.ContainsKey("error"));
                Assert.AreEqual("unknown_button", r["status"]);
                CollectionAssert.AreEqual(new object[] { "Save", "Cancel", "Don't Save" }, (List<object>)r["availableButtons"]);
                Assert.AreEqual("Cancel", r["didYouMean"]);
                StringAssert.Contains("[1] 'Cancel'", (string)r["error"]);
                Assert.AreEqual(0, fake.Pressed.Count);

                var oob = Call(("action", "answer"), ("buttonIndex", 9L));
                Assert.AreEqual("INVALID_ARGS", oob["code"]);
                var badKey = Call(("action", "answer"), ("key", "sideways"));
                Assert.AreEqual("INVALID_ARGS", badKey["code"]);
                Assert.AreEqual(0, fake.Pressed.Count);
            }
        }

        [Test]
        public void ManageDialogAnswer_AmbiguousButton_IsInvalidArgs()
        {
            var fake = new FakeModalBackend();
            fake.Dialogs.Add(Dialog("amb", "Export", "What do you want to save?", "Save Scene", "Save Project", "Cancel"));
            using (NativeDialogs.OverrideForTests(fake, NativeDialogMode.Answer))
            {
                var r = Call(("action", "answer"), ("button", "save"));
                Assert.AreEqual("INVALID_ARGS", r["code"]);
                Assert.AreEqual("ambiguous_button", r["status"]);
                StringAssert.Contains("'Save Scene'", (string)r["error"]);
                StringAssert.Contains("'Save Project'", (string)r["error"]);
                Assert.AreEqual(0, fake.Pressed.Count);

                var exact = Call(("action", "answer"), ("button", "save project"));
                Assert.AreEqual("clicked", exact["status"]);
                CollectionAssert.AreEqual(new[] { "button:1:Save Project" }, fake.Pressed);
            }
        }

        [Test]
        public void UnityModal_IsReportedBlockingButNeverAnswerable()
        {
            var fake = new FakeModalBackend { Name = "win32", Authoritative = true };
            fake.Dialogs.Add(Win32ModalClassifier.ToInfo(new Win32TopWindow { Handle = 0x5150, Title = "Unofficial Unity source", ClassName = "UnityContainerWndClass", Owner = 0x100, OwnerEnabled = false }));
            using (NativeDialogs.OverrideForTests(fake, NativeDialogMode.Answer))
            {
                using (var dog = new EditorModalWatchdog(fake, NativeDialogMode.Answer, startTimer: false))
                {
                    dog.RunOnce();
                    Assert.IsTrue(EditorHealth.ModalPresent);
                    Assert.IsFalse(EditorHealth.ModalAnswerable, "a Unity-drawn modal cannot be clicked from here");
                    Assert.AreEqual(ModalKind.UnityModal, EditorHealth.ModalKindName);
                    Assert.AreEqual("Unofficial Unity source", EditorHealth.ModalTitle);
                    StringAssert.Contains("drawn by Unity", EditorHealth.Describe());
                    Assert.AreEqual(0, fake.Pressed.Count);

                    var get = Call(("action", "get"));
                    Assert.AreEqual(true, get["dialogPresent"]);
                    Assert.AreEqual(false, get["answerable"]);
                    Assert.AreEqual("unity-modal", get["kind"]);
                    StringAssert.Contains("press its button in the Unity Editor", (string)get["advice"]);

                    var answer = Call(("action", "answer"), ("buttonIndex", 0L));
                    Assert.AreEqual("NOT_SUPPORTED", answer["code"]);
                    StringAssert.Contains("Unity-drawn modal", (string)answer["error"]);
                    Assert.AreEqual(0, fake.Pressed.Count);

                    // State: a visible unity-modal is blocked_by_dialog even when the heartbeat also stalls.
                    var stale = new EditorStateSnapshot { Settled = true, Sampled = true, AgeMs = 60_000 };
                    Assert.AreEqual(EditorStates.BlockedByDialog, EditorStateModel.Derive(stale, EditorHealth.ModalPresent, true));
                }
            }
        }

        [Test]
        public void PackageTrustPrompt_IsASecurityDecisionForTheUser_NeverAnswered()
        {
            var fake = new FakeModalBackend { Name = "win32", Authoritative = true };
            fake.Dialogs.Add(Win32ModalClassifier.ToInfo(new Win32TopWindow { Handle = 0x5151, Title = "Missing signature", ClassName = "UnityContainerWndClass", Owner = 0x100, OwnerEnabled = false }));
            using (NativeDialogs.OverrideForTests(fake, NativeDialogMode.Answer))
            using (var dog = new EditorModalWatchdog(fake, NativeDialogMode.Answer, startTimer: false))
            {
                dog.RunOnce();
                Assert.IsTrue(EditorHealth.ModalSecurityPrompt);
                Assert.IsTrue(EditorHealth.ModalUserActionRequired);
                Assert.AreEqual(ModalCategory.PackageTrust, EditorHealth.ModalCategoryName);
                Assert.AreEqual(ModalKind.UnityModal, EditorHealth.ModalKindName, "still a unity-modal window");
                var describe = EditorHealth.Describe();
                StringAssert.Contains("security decision for the user", describe);
                StringAssert.DoesNotContain("buttonIndex", describe);
                StringAssert.DoesNotContain("Answer it with", describe);
                StringAssert.DoesNotContain("probably", describe, "the title says so: stated as fact");

                var fields = EditorHealth.DescribeFields();
                Assert.AreEqual(false, fields["blockedAnswerable"]);
                Assert.AreEqual(true, fields["userActionRequired"]);
                Assert.AreEqual(true, fields["securityPrompt"]);
                Assert.AreEqual(ModalCategory.PackageTrust, fields["blockedCategory"]);
                Assert.AreEqual(ModalCategory.ByTitle, fields["blockedCategoryBasis"]);
                Assert.AreEqual(ModalKind.UnityModal, fields["blockedKind"]);

                var get = Call(("action", "get"));
                Assert.AreEqual(false, get["answerable"]);
                Assert.AreEqual(true, get["securityPrompt"]);
                Assert.AreEqual(true, get["userActionRequired"]);
                Assert.AreEqual(ModalCategory.PackageTrust, get["category"]);
                StringAssert.Contains("security decision", (string)get["advice"]);

                var tracked = DialogTracker.Primary().Describe();
                Assert.AreEqual(true, tracked["securityPrompt"]);
                Assert.AreEqual(true, tracked["userActionRequired"]);

                Assert.AreEqual("NOT_SUPPORTED", Call(("action", "answer"), ("buttonIndex", 0L))["code"]);
                Assert.AreEqual(0, fake.Pressed.Count, "nothing is ever pressed on a security prompt");
                Assert.IsNull(ModalDialogs.ResolveAutoAnswer(ModalKind.UnityModal, new List<string>(), "save", "reload"), "no policy answers it");
            }
        }

        [Test]
        public void ATrustPromptInferredFromARunningImport_IsReportedAsProbable_NotAsFact()
        {
            // A localized editor: the title says nothing, only the running import does (Unity's own
            // import progress window would match the same way).
            var fake = new FakeModalBackend { Name = "win32", Authoritative = true };
            fake.Dialogs.Add(Win32ModalClassifier.ToInfo(new Win32TopWindow { Handle = 0x5152, Title = "署名がありません", ClassName = "UnityContainerWndClass", Owner = 0x100, OwnerEnabled = false }, packageImportInFlight: true));
            using (NativeDialogs.OverrideForTests(fake, NativeDialogMode.Answer))
            using (var dog = new EditorModalWatchdog(fake, NativeDialogMode.Answer, startTimer: false))
            {
                dog.RunOnce();
                Assert.IsTrue(EditorHealth.ModalSecurityPrompt, "still never answered and left to the user");
                var describe = EditorHealth.Describe();
                StringAssert.Contains("probably Unity's package security prompt", describe);
                StringAssert.Contains("closes by itself", describe);
                StringAssert.Contains("never answer it", describe);
                Assert.AreEqual(ModalCategory.ByImportInFlight, EditorHealth.DescribeFields()["blockedCategoryBasis"]);
                var get = Call(("action", "get"));
                Assert.AreEqual(ModalCategory.ByImportInFlight, get["categoryBasis"]);
                StringAssert.Contains("probably", (string)get["advice"]);
                Assert.AreEqual(ModalCategory.ByImportInFlight, DialogTracker.Primary().Describe()["categoryBasis"]);
            }
        }

        [Test]
        public void PackageImportSignal_IsCounted_SoOverlappingImportsDoNotClearEachOther()
        {
            Assert.IsFalse(LongOperations.PackageImport);
            LongOperations.BeginPackageImport();   // run_command code importing a package…
            LongOperations.BeginPackageImport();   // …while manage_asset_store imports too
            LongOperations.EndPackageImport();
            Assert.IsTrue(LongOperations.PackageImport, "the other import is still running");
            LongOperations.EndPackageImport();
            Assert.IsFalse(LongOperations.PackageImport);
            LongOperations.EndPackageImport();     // an unmatched end never goes negative
            LongOperations.BeginPackageImport();
            Assert.IsTrue(LongOperations.PackageImport);
            LongOperations.EndPackageImport();
            Assert.IsFalse(LongOperations.PackageImport);
        }

        [Test]
        public void AnswerableDialog_PortFieldsSayAnswerable_NoUserActionRequired()
        {
            DialogTracker.OnShownNative("win32", "win32:0x77", "Scene(s) Have Been Modified", "Save?", ModalKind.SaveChanges, new[] { "Save", "Don't Save", "Cancel" }, answerable: true);
            var fields = EditorHealth.DescribeFields();
            Assert.AreEqual(true, fields["blockedAnswerable"]);
            Assert.AreEqual(false, fields["userActionRequired"]);
            Assert.IsFalse(fields.ContainsKey("securityPrompt"));
            StringAssert.Contains("unity_manage_dialog {action:'answer'", EditorHealth.Describe());
            DialogTracker.ResetForTests();
            Assert.AreEqual(0, EditorHealth.DescribeFields().Count, "nothing blocks: no fields");
        }

        [Test]
        public void ManageDialogAnswer_WithoutTarget_IsInvalidArgs()
        {
            var r = Call(("action", "answer"));
            Assert.AreEqual("INVALID_ARGS", r["code"]);
        }
    }

    /// <summary>Unity-drawn modal detection on Windows, as a pure function over a fake window list.</summary>
    public class Win32ModalClassifierTests
    {
        private const long Main = 0x100;

        private static Win32TopWindow W(long handle, string title, string cls = "UnityContainerWndClass", long owner = Main, bool ownerEnabled = false, bool visible = true, bool enabled = true) =>
            new Win32TopWindow { Handle = handle, Title = title, ClassName = cls, Owner = owner, OwnerEnabled = ownerEnabled, Visible = visible, Enabled = enabled };

        private static Win32TopWindow MainWindow(bool enabled) => W(Main, "Proj - Main - Windows - Unity 6000.3", owner: 0, ownerEnabled: true, enabled: enabled);

        [Test]
        public void MainWindowDisabled_OwnedEnabledWindow_IsTheUnityModal()
        {
            var windows = new List<Win32TopWindow> { MainWindow(false), W(0x200, "Unofficial Unity source") };
            var found = Win32ModalClassifier.FindUnityModal(windows, Main, mainEnabled: false);
            Assert.IsNotNull(found);
            Assert.AreEqual(0x200, found.Handle);

            var info = Win32ModalClassifier.ToInfo(found);
            Assert.AreEqual(ModalKind.UnityModal, info.Kind);
            Assert.IsFalse(info.Answerable);
            Assert.AreEqual("Unofficial Unity source", info.Title);
            Assert.AreEqual(0, info.Buttons.Count);
            StringAssert.Contains("ask the user", info.Advice.ToLowerInvariant());
        }

        [Test]
        public void TrustPromptTitles_AreClassifiedAsPackageTrust()
        {
            foreach (var title in new[] { "Missing signature", "Invalid signature", "Missing Signature" })
            {
                var info = Win32ModalClassifier.ToInfo(W(0x210, title));
                Assert.AreEqual(ModalKind.UnityModal, info.Kind, title);
                Assert.AreEqual(ModalCategory.PackageTrust, info.Category, title);
                Assert.IsTrue(info.SecurityPrompt, title);
                Assert.IsFalse(info.Answerable, title);
                StringAssert.Contains("security decision", info.Advice);
                StringAssert.Contains("never answer it", info.Advice);
            }
            var other = Win32ModalClassifier.ToInfo(W(0x211, "Unofficial Unity source"));
            Assert.AreEqual("", other.Category);
            Assert.IsFalse(other.SecurityPrompt);
        }

        [Test]
        public void AnyUnityModal_DuringAPackageImport_IsThePackageTrustPrompt_InAnyLanguage()
        {
            var info = Win32ModalClassifier.ToInfo(W(0x212, "Signatur fehlt"), packageImportInFlight: true);
            Assert.AreEqual(ModalCategory.PackageTrust, info.Category);
            Assert.AreEqual(ModalCategory.ByImportInFlight, info.CategoryBasis);
            Assert.IsTrue(info.SecurityPrompt);
            StringAssert.Contains("probably", info.Advice, "inferred, so not stated as fact");
            StringAssert.Contains("never answer it", info.Advice);
            Assert.AreEqual(ModalCategory.ByTitle, Win32ModalClassifier.ToInfo(W(0x214, "Missing signature"), packageImportInFlight: true).CategoryBasis, "the title wins");
            Assert.IsFalse(Win32ModalClassifier.ToInfo(W(0x213, "Signatur fehlt")).SecurityPrompt, "no import in flight and no English title: unknown");
        }

        [Test]
        public void FloatingUtilityWindows_AreNotModal_WhileTheMainWindowIsEnabled()
        {
            // Normal floating editor windows are owned by the main window, which stays enabled.
            var windows = new List<Win32TopWindow>
            {
                MainWindow(true),
                W(0x200, "Inspector", ownerEnabled: true),
                W(0x300, "Animation", ownerEnabled: true)
            };
            Assert.IsNull(Win32ModalClassifier.FindUnityModal(windows, Main, mainEnabled: true));
            // Even if a stale owner flag said otherwise: the main window being enabled is decisive.
            windows[1].OwnerEnabled = false;
            Assert.IsNull(Win32ModalClassifier.FindUnityModal(windows, Main, mainEnabled: true));
        }

        [Test]
        public void NativeDialogsHiddenDisabledHelpersAndBusyWindows_AreExcluded()
        {
            var windows = new List<Win32TopWindow>
            {
                MainWindow(false),
                W(0x201, "Scene(s) Have Been Modified", cls: "#32770"),   // the regular #32770 scan owns these
                W(0x202, "Hidden", visible: false),
                W(0x203, "Disabled sibling", enabled: false),
                W(0x204, "", cls: "IME"),
                W(0x205, "", cls: "tooltips_class32"),
                W(0x206, "Hold On"),                                      // busy indicator, not a dialog
                W(0x207, "Importing assets"),
                W(0x208, "Floating, owner enabled", owner: 0x999, ownerEnabled: true),
                W(0x209, "", owner: 0)                                    // unowned and untitled
            };
            Assert.IsNull(Win32ModalClassifier.FindUnityModal(windows, Main, mainEnabled: false));
            Assert.IsNull(Win32ModalClassifier.FindUnityModal(new List<Win32TopWindow> { MainWindow(false) }, Main, mainEnabled: false), "the main window itself is never the modal");
            Assert.IsNull(Win32ModalClassifier.FindUnityModal(windows, 0, mainEnabled: false), "unknown main window → no guess");
        }

        [Test]
        public void Preference_ForegroundThenOwnedThenZOrder()
        {
            var unowned = W(0x300, "Some Unowned Window", owner: 0);
            var ownedBack = W(0x400, "Owned Modal");
            var windows = new List<Win32TopWindow> { MainWindow(false), unowned, ownedBack };
            Assert.AreEqual(0x400, Win32ModalClassifier.FindUnityModal(windows, Main, false).Handle, "owned by the disabled main window beats unowned");
            Assert.AreEqual(0x300, Win32ModalClassifier.FindUnityModal(windows, Main, false, foreground: 0x300).Handle, "the foreground candidate wins");
        }

        [Test]
        public void BusyIndicatorTitles()
        {
            Assert.IsTrue(Win32ModalClassifier.IsBusyIndicator("Hold On"));
            Assert.IsTrue(Win32ModalClassifier.IsBusyIndicator("Compiling Scripts"));
            Assert.IsFalse(Win32ModalClassifier.IsBusyIndicator("Unofficial Unity source"));
            Assert.IsFalse(Win32ModalClassifier.IsBusyIndicator(""));
        }
    }

    /// <summary>Main-thread heartbeat → EditorHealth.HeartbeatStalled → derived state.</summary>
    public class HeartbeatTests
    {
        private System.IDisposable _quiet;

        [SetUp]
        public void SetUp()
        {
            _quiet = EditorModalWatchdog.SuppressProductionForTests();
            DialogTracker.ResetForTests();
            EditorHealth.HeartbeatStalled = false;
        }

        [TearDown]
        public void TearDown()
        {
            DialogTracker.ResetForTests();
            EditorHealth.HeartbeatStalled = false;
            _quiet?.Dispose();
        }

        private static EditorStateSnapshot Snap(long ageMs, bool compiling = false, bool updating = false, bool sampled = true) =>
            new EditorStateSnapshot { Settled = true, Sampled = sampled, AgeMs = ageMs, IsCompiling = compiling, IsUpdating = updating };

        [Test]
        public void Evaluate_FreshNudgeStalledAndExemptions()
        {
            Assert.AreEqual(HeartbeatVerdict.Fresh, HeartbeatMonitor.Evaluate(Snap(300), ""));
            Assert.AreEqual(HeartbeatVerdict.Nudge, HeartbeatMonitor.Evaluate(Snap(HeartbeatMonitor.NudgeAfterMs), ""));
            Assert.AreEqual(HeartbeatVerdict.Stalled, HeartbeatMonitor.Evaluate(Snap(HeartbeatMonitor.StallAfterMs), ""));
            Assert.AreEqual(HeartbeatVerdict.Exempt, HeartbeatMonitor.Evaluate(Snap(60_000), "build"), "declared long operation");
            Assert.AreEqual(HeartbeatVerdict.Exempt, HeartbeatMonitor.Evaluate(Snap(60_000, compiling: true), ""), "compiling");
            Assert.AreEqual(HeartbeatVerdict.Exempt, HeartbeatMonitor.Evaluate(Snap(60_000, updating: true), ""), "asset update / reload");
            Assert.AreEqual(HeartbeatVerdict.Exempt, HeartbeatMonitor.Evaluate(Snap(long.MaxValue, sampled: false), ""), "never sampled");
            Assert.AreEqual(HeartbeatVerdict.Exempt, HeartbeatMonitor.Evaluate(Snap(60_000), "", mcpWorkExecuting: true), "an MCP tool is executing");
        }

        [Test]
        public void StaleSnapshot_SetsHeartbeatStalled_AndDerivesStalled_EvenWithoutQueuedWork()
        {
            var snapshot = Snap(500);
            var nudges = 0;
            using (var dog = new EditorModalWatchdog(null, NativeDialogMode.Off, startTimer: false,
                       heartbeat: true, snapshot: () => snapshot, longOperation: () => "", nudge: () => nudges++, mcpWorkExecuting: () => false))
            {
                dog.RunOnce();
                Assert.IsFalse(EditorHealth.HeartbeatStalled);
                Assert.AreEqual(0, nudges);

                snapshot = Snap(3_000);
                dog.RunOnce();
                Assert.IsFalse(EditorHealth.HeartbeatStalled, "an idle editor is woken, not reported");
                Assert.AreEqual(1, nudges);

                snapshot = Snap(12_000);
                dog.RunOnce();
                Assert.IsTrue(EditorHealth.HeartbeatStalled);
                Assert.IsTrue(EditorHealth.AnyStall);
                Assert.IsTrue(EditorHealth.Blocked);
                StringAssert.Contains("has not ticked", EditorHealth.Describe());
                Assert.AreEqual(EditorStates.Stalled, EditorStateModel.Derive(snapshot, EditorHealth.ModalPresent, EditorHealth.AnyStall));
                Assert.AreEqual(EditorStates.Stalled, EditorStateModel.DeriveCurrent(snapshot));

                // Ticking again clears it.
                snapshot = Snap(100);
                dog.RunOnce();
                Assert.IsFalse(EditorHealth.HeartbeatStalled);
                Assert.AreEqual(EditorStates.Ready, EditorStateModel.DeriveCurrent(snapshot));

                // A declared long operation is not a stall.
                snapshot = Snap(30_000);
                using (var busy = new EditorModalWatchdog(null, NativeDialogMode.Off, startTimer: false,
                           heartbeat: true, snapshot: () => snapshot, longOperation: () => "build", nudge: () => { }, mcpWorkExecuting: () => false))
                    busy.RunOnce();
                Assert.IsFalse(EditorHealth.HeartbeatStalled);

                // An MCP tool executing synchronously holds the main thread on
                // purpose: not a stall (it would fail that very request).
                using (var running = new EditorModalWatchdog(null, NativeDialogMode.Off, startTimer: false,
                           heartbeat: true, snapshot: () => snapshot, longOperation: () => "", nudge: () => { }, mcpWorkExecuting: () => true))
                    running.RunOnce();
                Assert.IsFalse(EditorHealth.HeartbeatStalled);

                // Not wired (no MCPServer hook): the heartbeat stays silent.
                var hook = HeartbeatMonitor.McpWorkExecuting;
                HeartbeatMonitor.McpWorkExecuting = null;
                try
                {
                    using (var unwired = new EditorModalWatchdog(null, NativeDialogMode.Off, startTimer: false,
                               heartbeat: true, snapshot: () => snapshot, longOperation: () => "", nudge: () => { }))
                        unwired.RunOnce();
                    Assert.IsFalse(EditorHealth.HeartbeatStalled);
                }
                finally { HeartbeatMonitor.McpWorkExecuting = hook; }
            }
        }

        [Test]
        public void StaleHeartbeatWithAVisibleUnityModal_IsBlockedByDialog()
        {
            var fake = new FakeModalBackend { Name = "win32", Authoritative = true };
            fake.Dialogs.Add(Win32ModalClassifier.ToInfo(new Win32TopWindow { Handle = 0x77, Title = "Unofficial Unity source", Owner = 0x1, OwnerEnabled = false }));
            var snapshot = Snap(20_000);
            using (var dog = new EditorModalWatchdog(fake, NativeDialogMode.Answer, startTimer: false,
                       heartbeat: true, snapshot: () => snapshot, longOperation: () => "", nudge: () => { }, mcpWorkExecuting: () => false))
            {
                dog.RunOnce();
                Assert.IsTrue(EditorHealth.HeartbeatStalled);
                Assert.IsTrue(EditorHealth.ModalPresent);
                Assert.AreEqual(EditorStates.BlockedByDialog, EditorStateModel.DeriveCurrent(snapshot));
                StringAssert.Contains("drawn by Unity", EditorHealth.Describe());
            }
            Assert.IsFalse(EditorHealth.HeartbeatStalled, "disposing the watchdog clears its heartbeat flag");
        }

        [Test]
        public void HeartbeatIsOffForTestWatchdogsByDefault()
        {
            using (var dog = new EditorModalWatchdog(null, NativeDialogMode.Off, startTimer: false))
                dog.RunOnce();
            Assert.IsFalse(EditorHealth.HeartbeatStalled);
        }
    }
}
