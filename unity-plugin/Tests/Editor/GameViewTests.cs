using System;
using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using Map = System.Collections.Generic.Dictionary<string, object>;

namespace UnityMCP.Tests
{
    // Never open a tab or change the user's resolution or simulator settings.
    public class GameViewTests
    {
        sealed class View : GameViewAdapter
        {
            internal bool IsSimulator, ThrowOnce, FailRemoval, Closed, Clamp, ChangeScreen;
            internal int Index, Rotation, Writes, Screen;
            internal List<Map> Presets = new List<Map> { Preset(800, 600), Preset(1280, 720) };
            internal override bool Simulator => IsSimulator;
            internal override string WindowId => "123";
            static Map Preset(int w, int h) => new Map {
                ["kind"] = "FixedResolution", ["width"] = w, ["height"] = h, ["label"] = "same"
            };
            internal override ViewState Read() => Closed ? throw new InvalidOperationException("closed") : new ViewState {
                Group = this, GroupName = Simulator ? "Simulator" : "Standalone",
                Rows = Presets.Select(r => new Map(r)).ToArray(), Items = Presets.Cast<object>().ToArray(),
                Index = Index, Rotation = Rotation, Actual = new Map { ["screenIndex"] = Screen,
                    ["width"] = Clamp ? 512 : Presets[Index]["width"], ["height"] = Presets[Index]["height"] }
            };
            internal override object Create(int width, int height, string label) => Preset(width, height);
            internal override void Append(object preset) { Writes++; Presets.Add((Map)preset); }
            internal override void Remove(int index)
            {
                Writes++;
                Presets.RemoveAt(index);
                if (FailRemoval) throw new InvalidOperationException("Failed after removal");
            }
            internal override void Select(int index, int rotation)
            {
                Writes++;
                Index = index;
                Rotation = rotation;
                if (ChangeScreen) Screen = 1;
                if (ThrowOnce) { ThrowOnce = false; throw new InvalidOperationException("Failed after selection"); }
            }
        }

        View view;
        GameViewSession session;
        Map args;

        [SetUp]
        public void SetUp()
        {
            view = new View();
            session = new GameViewSession();
            args = new Map { ["width"] = 791, ["height"] = 557 };
        }

        Map Preview()
        {
            var preview = session.Run(view, args, "set");
            Assert.AreEqual(false, preview["applied"]);
            Assert.AreEqual(0, view.Writes);
            args["expectedPlanHash"] = preview["planHash"];
            return preview;
        }

        [Test]
        public void CustomPresetIsRemovedOnlyWithMatchingToken()
        {
            Assert.AreEqual(true, Preview()["temporaryPreset"]);
            var applied = session.Run(view, args, "set");
            Assert.AreEqual(2, view.Index);
            Assert.AreEqual(3, view.Presets.Count);
            Assert.AreEqual("VIEW_BUSY", session.Run(view, args, "set")["code"]);
            Assert.AreEqual("INVALID_RESTORE_TOKEN", session.Restore("wrong")["code"]);
            Assert.AreEqual(2, view.Index);
            string token = (string)applied["restoreToken"];
            Assert.AreEqual(true, session.Restore(token)["restored"]);
            Assert.AreEqual(0, view.Index);
            Assert.AreEqual(2, view.Presets.Count);
            Assert.AreEqual("INVALID_RESTORE_TOKEN", session.Restore(token)["code"]);
        }

        [Test]
        public void ExistingPresetIsReusedAndRestoredBeforeReload()
        {
            args["width"] = 1280;
            args["height"] = 720;
            Assert.AreEqual(false, Preview()["temporaryPreset"]);
            session.Run(view, args, "set");
            Assert.AreEqual(1, view.Index);
            session.TryRestore();
            Assert.AreEqual(0, view.Index);
            Assert.AreEqual(2, view.Writes);
        }

        [Test]
        public void IdenticalReplacementOrDifferentRequestInvalidatesPlan()
        {
            Preview();
            args["height"] = 558;
            Assert.AreEqual("STALE_PLAN", session.Run(view, args, "set")["code"]);
            args["height"] = 557;
            view.Presets[1] = new Map(view.Presets[1]);
            Assert.AreEqual("STALE_PLAN", session.Run(view, args, "set")["code"]);
            Assert.AreEqual(0, view.Writes);
        }

        [Test]
        public void RestoreRefusesToDeleteReplacedTemporaryPreset()
        {
            Preview();
            var applied = session.Run(view, args, "set");
            view.Presets[2] = new Map(view.Presets[2]);
            Assert.AreEqual("VIEW_RESTORE_FAILED", session.Restore((string)applied["restoreToken"])["code"]);
            Assert.AreEqual(2, view.Index);
            Assert.AreEqual(3, view.Presets.Count);
        }

        [Test]
        public void PartialApplyRollsBack()
        {
            Preview();
            view.ThrowOnce = true;
            var failure = session.Run(view, args, "set");
            Assert.AreEqual("VIEW_APPLY_FAILED", failure["code"]);
            Assert.AreEqual(true, ((Map)failure["rollback"])["restored"]);
            Assert.AreEqual(0, view.Index);
            Assert.AreEqual(2, view.Presets.Count);
        }

        [Test]
        public void DeviceAndRotationAreRestoredTogetherAndManualChangesAreRespected()
        {
            view.IsSimulator = true;
            args = new Map { ["index"] = 1, ["rotation"] = 90 };
            Preview();
            var token = (string)session.Run(view, args, "set")["restoreToken"];
            Assert.AreEqual(1, view.Index);
            Assert.AreEqual(90, view.Rotation);
            view.Rotation = 270;
            Assert.AreEqual("VIEW_RESTORE_FAILED", session.Restore(token)["code"]);
            Assert.AreEqual(270, view.Rotation);
            view.Rotation = 90;
            Assert.AreEqual(true, session.Restore(token)["restored"]);
            Assert.AreEqual(0, view.Index);
            Assert.AreEqual(0, view.Rotation);
        }

        [Test]
        public void RetryFinishesCleanupAfterSelectionThrowsWithoutOverwritingManualChanges()
        {
            Preview();
            var token = (string)session.Run(view, args, "set")["restoreToken"];
            view.ThrowOnce = true;
            Assert.AreEqual("VIEW_RESTORE_FAILED", session.Restore(token)["code"]);
            Assert.AreEqual(0, view.Index);
            Assert.AreEqual(3, view.Presets.Count);
            int writes = view.Writes;
            view.Index = 1;
            Assert.AreEqual("VIEW_RESTORE_FAILED", session.Restore(token)["code"]);
            Assert.AreEqual(writes, view.Writes);
            view.Index = 0;
            Assert.AreEqual(true, session.Restore(token)["restored"]);
            Assert.AreEqual(writes + 1, view.Writes);
            Assert.AreEqual(2, view.Presets.Count);
        }

        [Test]
        public void RemovalThatThrowsAfterDeletingIsVerifiedAndReleasesSession()
        {
            Preview();
            var token = (string)session.Run(view, args, "set")["restoreToken"];
            view.FailRemoval = true;
            var result = session.Restore(token);
            Assert.AreEqual(true, result["restored"]);
            Assert.IsTrue(result.ContainsKey("warning"));
            Assert.AreEqual(2, view.Presets.Count);
            Assert.AreEqual("INVALID_RESTORE_TOKEN", session.Restore(token)["code"]);
        }

        [Test]
        public void AbandonRequiresTokenEvenWhenTabIsClosedAndNeverWrites()
        {
            Preview();
            var token = (string)session.Run(view, args, "set")["restoreToken"];
            int writes = view.Writes;
            view.Closed = true;
            Assert.AreEqual("VIEW_RESTORE_FAILED", session.Restore(token)["code"]);
            Assert.AreEqual("INVALID_RESTORE_TOKEN", session.Abandon("wrong")["code"]);
            Assert.AreEqual(true, session.Abandon(token)["abandoned"]);
            Assert.AreEqual(writes, view.Writes);
            Assert.AreEqual(3, view.Presets.Count);
            view = new View();
            args.Remove("expectedPlanHash");
            Preview();
        }

        [Test]
        public void ClampedTargetIsRolledBack()
        {
            Preview();
            view.Clamp = true;
            var result = session.Run(view, args, "set");
            Assert.AreEqual("VIEW_APPLY_FAILED", result["code"]);
            StringAssert.Contains("512x557", (string)result["error"]);
            Assert.AreEqual(true, ((Map)result["rollback"])["restored"]);
            Assert.AreEqual(0, view.Index);
            Assert.AreEqual(2, view.Presets.Count);
        }

        [Test]
        public void ScreenIndexMustBeRestoredAlongWithDeviceAndRotation()
        {
            view.IsSimulator = true;
            args = new Map { ["index"] = 1, ["rotation"] = 90 };
            Preview();
            var token = (string)session.Run(view, args, "set")["restoreToken"];
            view.ChangeScreen = true;
            Assert.AreEqual("VIEW_RESTORE_FAILED", session.Restore(token)["code"]);
            view.Screen = 0;
            Assert.AreEqual(true, session.Restore(token)["restored"]);
        }

        [Test]
        public void InvalidInputsNeverWrite()
        {
            foreach (var invalid in new[] {
                new Map { ["index"] = 0.1 }, new Map { ["width"] = 120 },
                new Map { ["width"] = 8192, ["height"] = 8192 },
                new Map { ["index"] = 1, ["width"] = 200, ["height"] = 200 }
            }) Assert.IsTrue(session.Run(view, invalid, "set").ContainsKey("error"));
            view.IsSimulator = true;
            Assert.IsTrue(session.Run(view, new Map { ["rotation"] = 45 }, "set").ContainsKey("error"));
            Assert.AreEqual(0, view.Writes);
        }
    }
}
