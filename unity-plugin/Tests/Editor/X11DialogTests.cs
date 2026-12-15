// X11DialogTests — the pure half of the EXPERIMENTAL Linux/X11 backend:
// XGetWindowProperty result decoding (fed byte arrays laid out the way Xlib
// returns them on LP64 Linux), the blocking-dialog decision, key intents and
// the hand-built XEvent byte layouts.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

using NUnit.Framework;

using UnityMCP;

namespace UnityMCP.Tests
{
    public class X11DialogTests
    {
        private static byte[] Longs(params long[] values) =>
            values.SelectMany(v => BitConverter.GetBytes(v)).ToArray(); // LE, 8 bytes each (LP64 C long)

        [Test]
        public void DisplayRetry_BacksOffFrom5sTo60s()
        {
            // Regression: one failed XOpenDisplay disabled the backend until the next domain reload.
            CollectionAssert.AreEqual(new[] { 0, 5_000, 10_000, 20_000, 40_000, 60_000, 60_000, 60_000 },
                new[] { 0, 1, 2, 3, 4, 5, 6, 100 }.Select(X11Retry.DelayMs).ToArray());
            Assert.AreEqual(0, X11Retry.DelayMs(-1));
        }

        [Test]
        public void KeyOutcome_AKeyThatWentOutIsSent_EvenWithLaterXErrors()
        {
            // Regression: errors counted earlier in the session (or reported
            // after the key went out) turned a delivered key into "failed".
            var ok = X11ModalBackend.KeyOutcome(true, 0, "xtest:Return");
            Assert.IsTrue(ok.Sent);
            Assert.AreEqual("xtest:Return", ok.Via);

            var withErrors = X11ModalBackend.KeyOutcome(true, 2, "xsendevent:Return");
            Assert.IsTrue(withErrors.Sent);
            StringAssert.Contains("2 error(s)", withErrors.Via);

            Assert.IsFalse(X11ModalBackend.KeyOutcome(false, 0, "xtest:Return").Sent);
        }

        [Test]
        public void X11Backend_RefusesToTouchX_WithoutTheMainThreadErrorHandler()
        {
            // On Windows libX11 is missing (NOT_SUPPORTED either way); the point is
            // that a backend nobody installed the error handler for never scans.
            var probe = new X11ModalBackend().Probe();
            Assert.IsFalse(probe.Ok);
            Assert.AreEqual("NOT_SUPPORTED", probe.Code);
            Assert.AreEqual(0, new X11ModalBackend().Scan().Count);
        }

        [Test]
        public void ItemSize_FollowsXlibsInMemoryLayout()
        {
            Assert.AreEqual(1, X11Props.ItemSize(8, 8));
            Assert.AreEqual(2, X11Props.ItemSize(16, 8));
            Assert.AreEqual(8, X11Props.ItemSize(32, 8), "format 32 comes back as C long — 8 bytes on LP64");
            Assert.AreEqual(4, X11Props.ItemSize(32, 4));
            Assert.AreEqual(0, X11Props.ItemSize(24, 8));
        }

        [Test]
        public void DecodeItems_Format32OnLp64_ReadsLongsAndMasksTo32Bits()
        {
            // _NET_WM_PID = 4242; an atom list whose second long carries sign-extended garbage.
            CollectionAssert.AreEqual(new long[] { 4242 }, X11Props.DecodeItems(Longs(4242), 32, 1));
            CollectionAssert.AreEqual(new long[] { 0x1b5, 0x80000001 },
                X11Props.DecodeItems(Longs(0x1b5, unchecked((long)0xFFFFFFFF80000001UL)), 32, 2));
        }

        [Test]
        public void DecodeItems_Format32On32BitLongs_AndShortData()
        {
            var raw = new byte[] { 0x07, 0x00, 0xa0, 0x03, 0x2a, 0x00, 0x00, 0x00 };
            CollectionAssert.AreEqual(new long[] { 0x03a00007, 42 }, X11Props.DecodeItems(raw, 32, 2, longSize: 4));
            // nitems larger than the data: decode what is there, never overrun.
            CollectionAssert.AreEqual(new long[] { 0x03a00007, 42 }, X11Props.DecodeItems(raw, 32, 5, longSize: 4));
            CollectionAssert.AreEqual(new long[0], X11Props.DecodeItems(null, 32, 1));
            CollectionAssert.AreEqual(new long[0], X11Props.DecodeItems(raw, 32, 0));
        }

        [Test]
        public void DecodeItems_Format16And8()
        {
            CollectionAssert.AreEqual(new long[] { 0xBEEF, 1 }, X11Props.DecodeItems(new byte[] { 0xEF, 0xBE, 0x01, 0x00 }, 16, 2));
            CollectionAssert.AreEqual(new long[] { 0x41, 0xff }, X11Props.DecodeItems(new byte[] { 0x41, 0xff }, 8, 2));
        }

        [Test]
        public void DecodeText_Utf8NetWmName_AndLatin1WmName()
        {
            var utf8 = Encoding.UTF8.GetBytes("Scène modifiée — enregistrer ?").Concat(new byte[] { 0 }).ToArray();
            Assert.AreEqual("Scène modifiée — enregistrer ?", X11Props.DecodeText(utf8, utf8: true));
            Assert.AreEqual("Scène", X11Props.DecodeText(new byte[] { 0x53, 0x63, 0xe8, 0x6e, 0x65 }, utf8: false));
            Assert.AreEqual("first", X11Props.DecodeText(Encoding.ASCII.GetBytes("first\0second"), utf8: false), "stops at the first NUL (WM_CLASS-style lists)");
            Assert.AreEqual("", X11Props.DecodeText(null, true));
        }

        private const long OurPid = 4242;

        private static X11WindowFacts Facts(long pid = OurPid, string[] types = null, string[] states = null, bool hasState = true, long transientFor = 0, string title = "Scene(s) Have Been Modified") =>
            new X11WindowFacts
            {
                Window = 0x3a00007,
                Pid = pid,
                Types = (types ?? new string[0]).ToList(),
                States = (states ?? new string[0]).ToList(),
                HasStateProperty = hasState,
                TransientFor = transientFor,
                Title = title
            };

        [Test]
        public void Classifier_ModalStateOnOurWindow_IsBlocking()
        {
            Assert.IsTrue(X11DialogClassifier.IsBlockingDialog(
                Facts(types: new[] { X11DialogClassifier.TypeDialog }, states: new[] { X11DialogClassifier.StateModal }, transientFor: 0x3a00001), OurPid));
            // GTK modal windows are modal even without the dialog type.
            Assert.IsTrue(X11DialogClassifier.IsBlockingDialog(Facts(states: new[] { X11DialogClassifier.StateModal }), OurPid));
        }

        [Test]
        public void Classifier_RejectsOtherProcessesHiddenAndNonModalWindows()
        {
            var modal = new[] { X11DialogClassifier.StateModal };
            Assert.IsFalse(X11DialogClassifier.IsBlockingDialog(Facts(pid: 1, states: modal), OurPid), "another process");
            Assert.IsFalse(X11DialogClassifier.IsBlockingDialog(Facts(pid: 0, states: modal), OurPid), "no _NET_WM_PID");
            Assert.IsFalse(X11DialogClassifier.IsBlockingDialog(Facts(states: new[] { X11DialogClassifier.StateModal, X11DialogClassifier.StateHidden }), OurPid), "minimized");
            Assert.IsFalse(X11DialogClassifier.IsBlockingDialog(
                Facts(types: new[] { X11DialogClassifier.TypeDialog }, states: new[] { "_NET_WM_STATE_ABOVE" }, transientFor: 0x3a00001), OurPid),
                "a transient dialog the EWMH WM does not call modal is an auxiliary window");
            Assert.IsFalse(X11DialogClassifier.IsBlockingDialog(Facts(types: new[] { "_NET_WM_WINDOW_TYPE_NORMAL" }), OurPid));
            Assert.IsFalse(X11DialogClassifier.IsBlockingDialog(null, OurPid));
        }

        [Test]
        public void Classifier_WithoutEwmhState_FallsBackToTransientDialogType()
        {
            Assert.IsTrue(X11DialogClassifier.IsBlockingDialog(
                Facts(types: new[] { X11DialogClassifier.TypeDialog }, hasState: false, transientFor: 0x3a00001), OurPid));
            Assert.IsFalse(X11DialogClassifier.IsBlockingDialog(
                Facts(types: new[] { X11DialogClassifier.TypeDialog }, hasState: false, transientFor: 0), OurPid));
        }

        [Test]
        public void ToInfo_ReportsTitleOnly()
        {
            var info = X11DialogClassifier.ToInfo(Facts(states: new[] { X11DialogClassifier.StateModal }, title: "  Asset modified externally  "));
            Assert.IsTrue(info.Present);
            Assert.AreEqual("x11:0x3a00007", info.Id);
            Assert.AreEqual("x11", info.Source);
            Assert.AreEqual(0x3a00007, info.NativeId);
            Assert.AreEqual("Asset modified externally", info.Title);
            Assert.AreEqual("", info.Message);
            Assert.IsFalse(info.TextComplete);
            Assert.AreEqual(0, info.Buttons.Count);
            Assert.AreEqual(ModalKind.ExternalChange, info.Kind, "the title alone can still classify");
        }

        [Test]
        public void KeyIntents_MapToReturnAndEscape()
        {
            Assert.AreEqual(0xff0d, X11DialogClassifier.KeysymFor("default"));
            Assert.AreEqual(0xff1b, X11DialogClassifier.KeysymFor(" Cancel "));
            Assert.AreEqual(0, X11DialogClassifier.KeysymFor("save"));
            Assert.AreEqual("Return", X11DialogClassifier.KeyName(0xff0d));
            Assert.AreEqual("Escape", X11DialogClassifier.KeyName(0xff1b));
        }

        [Test]
        public void KeyEvent_HasTheLp64XKeyEventLayout()
        {
            var b = X11EventBytes.KeyEvent(X11EventBytes.KeyPress, display: 0x5555_0000_1000, window: 0x3a00007, root: 0x1e3, keycode: 36);
            Assert.AreEqual(192, b.Length, "sizeof(XEvent) on LP64");
            Assert.AreEqual(2, X11EventBytes.ReadInt32(b, 0), "type");
            Assert.AreEqual(1, X11EventBytes.ReadInt32(b, 16), "send_event");
            Assert.AreEqual(0x5555_0000_1000, X11EventBytes.ReadInt64(b, 24), "display");
            Assert.AreEqual(0x3a00007, X11EventBytes.ReadInt64(b, 32), "window");
            Assert.AreEqual(0x1e3, X11EventBytes.ReadInt64(b, 40), "root");
            Assert.AreEqual(0, X11EventBytes.ReadInt64(b, 56), "time = CurrentTime");
            Assert.AreEqual(0, X11EventBytes.ReadInt32(b, 80), "state");
            Assert.AreEqual(36, X11EventBytes.ReadInt32(b, 84), "keycode");
            Assert.AreEqual(1, X11EventBytes.ReadInt32(b, 88), "same_screen");
            Assert.AreEqual(3, X11EventBytes.ReadInt32(X11EventBytes.KeyEvent(X11EventBytes.KeyRelease, 1, 2, 3, 9), 0));
        }

        [Test]
        public void ActiveWindowMessage_HasTheLp64ClientMessageLayout()
        {
            var b = X11EventBytes.ClientMessageEvent(display: 0x10, window: 0x3a00007, messageType: 0x150, 2, 0, 0);
            Assert.AreEqual(192, b.Length);
            Assert.AreEqual(33, X11EventBytes.ReadInt32(b, 0), "ClientMessage");
            Assert.AreEqual(0x3a00007, X11EventBytes.ReadInt64(b, 32), "window");
            Assert.AreEqual(0x150, X11EventBytes.ReadInt64(b, 40), "message_type");
            Assert.AreEqual(32, X11EventBytes.ReadInt32(b, 48), "format");
            Assert.AreEqual(2, X11EventBytes.ReadInt64(b, 56), "data.l[0] = source indication (pager)");
            Assert.AreEqual(0, X11EventBytes.ReadInt64(b, 64), "data.l[1] = CurrentTime");
            Assert.IsTrue(b.Skip(96).All(x => x == 0), "the rest of the union is zero");
        }
    }
}
