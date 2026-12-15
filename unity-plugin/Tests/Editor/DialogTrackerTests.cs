// DialogTrackerTests — merging the Win32 and editor-events detectors.

using System;
using System.Linq;

using NUnit.Framework;

using UnityMCP;

namespace UnityMCP.Tests
{
    public class DialogTrackerTests
    {
        [SetUp]
        public void Reset() => DialogTracker.ResetForTests();

        [TearDown]
        public void Cleanup() => DialogTracker.ResetForTests();

        [Test]
        public void Win32Sighting_PublishesAnswerableDialog()
        {
            DialogTracker.OnShownWin32("Scene(s) Have Been Modified", "Do you want to save?", "save_changes", new[] { "Save", "Cancel", "Don't Save" }, 0x1234);
            var open = DialogTracker.CurrentlyOpen();
            Assert.AreEqual(1, open.Count);
            Assert.IsTrue(open[0].Answerable);
            Assert.AreEqual("win32", open[0].Source);
            Assert.IsTrue(EditorHealth.ModalPresent);
            Assert.AreEqual("win32", EditorHealth.ModalSource);
            Assert.IsTrue(EditorHealth.ModalAnswerable);
            Assert.AreEqual("Save | Cancel | Don't Save", EditorHealth.ModalButtons);
        }

        [Test]
        public void EventsSighting_IsReportOnly()
        {
            DialogTracker.OnShownEvents("d1", "EditorUtility", "Reload?", "modified externally", new[] { "Reload", "Ignore" }, "Info", DateTime.UtcNow);
            var open = DialogTracker.CurrentlyOpen();
            Assert.AreEqual(1, open.Count);
            Assert.IsFalse(open[0].Answerable);
            Assert.AreEqual("editor-events", open[0].Source);
            Assert.IsTrue(EditorHealth.ModalPresent);
            Assert.IsFalse(EditorHealth.ModalAnswerable);
        }

        [Test]
        public void SameDialogFromBothSources_CollapsesPreferringWin32()
        {
            DialogTracker.OnShownEvents("d1", "EditorUtility", "Save?", "Body\r\n", new[] { "Save" }, null, DateTime.UtcNow);
            DialogTracker.OnShownWin32("Save?", "Body", "save_changes", new[] { "Save" }, 0x42);
            var open = DialogTracker.CurrentlyOpen();
            Assert.AreEqual(1, open.Count);
            Assert.AreEqual("win32", open[0].Source);
            Assert.AreEqual("win32", DialogTracker.Primary().Source);
        }

        [Test]
        public void DismissEvents_ClearsOnlyThatEntry()
        {
            DialogTracker.OnShownEvents("a", "x", "A", "", null, null, DateTime.UtcNow);
            DialogTracker.OnShownEvents("b", "x", "B", "", null, null, DateTime.UtcNow);
            DialogTracker.OnDismissedEvents("a");
            var open = DialogTracker.CurrentlyOpen();
            Assert.AreEqual(1, open.Count);
            Assert.AreEqual("B", open[0].Title);
            Assert.IsTrue(EditorHealth.ModalPresent);
            DialogTracker.OnDismissedEvents("b");
            Assert.IsFalse(DialogTracker.AnyOpen);
            Assert.IsFalse(EditorHealth.ModalPresent);
        }

        [Test]
        public void Win32Cleared_DropsStaleEventsOnlyEntries_ButKeepsFreshOnes()
        {
            DialogTracker.OnShownEvents("old", "x", "Old", "", null, null, DateTime.UtcNow.AddSeconds(-(DialogTracker.EventsOnlyGraceSeconds + 1)));
            DialogTracker.OnShownEvents("fresh", "x", "Fresh", "", null, null, DateTime.UtcNow);
            DialogTracker.OnClearedWin32();
            var open = DialogTracker.CurrentlyOpen();
            Assert.AreEqual(1, open.Count);
            Assert.AreEqual("Fresh", open[0].Title);
        }

        [Test]
        public void EventsSince_ReportsShownAndDismissed_Deduplicated()
        {
            var before = DateTime.UtcNow.AddSeconds(-1);
            DialogTracker.OnShownEvents("d1", "x", "Save?", "Body", new[] { "Save" }, null, DateTime.UtcNow);
            DialogTracker.OnShownWin32("Save?", "Body", "save_changes", new[] { "Save" }, 7);
            DialogTracker.OnClearedWin32();
            DialogTracker.OnDismissedEvents("d1");
            var seen = DialogTracker.EventsSince(before);
            Assert.AreEqual(1, seen.Count, "the same dialog seen by both detectors is reported once");
            Assert.IsTrue(seen[0].DismissedAtUtc.HasValue);
            Assert.AreEqual(0, DialogTracker.EventsSince(DateTime.UtcNow.AddMinutes(1)).Count);
        }

        [Test]
        public void Describe_ShapesClientDictionary()
        {
            DialogTracker.OnShownWin32("T", "M", "unknown", new[] { "OK" }, 9);
            var d = DialogTracker.Primary().Describe();
            Assert.AreEqual("T", d["title"]);
            Assert.AreEqual(true, d["answerable"]);
            Assert.AreEqual("win32", d["source"]);
            CollectionAssert.AreEqual(new object[] { "OK" }, (System.Collections.Generic.List<object>)d["buttons"]);
            Assert.IsTrue(d.ContainsKey("openedAt"));
        }
    }
}
