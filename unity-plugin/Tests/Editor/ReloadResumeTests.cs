// ReloadResumeTests — calls that a domain reload interrupts: the
// ExecutionLedger record and INTERRUPTED answer, edit_script /
// apply_text_edits re-sends decided by the pre/post-edit hashes (never
// applied twice), closestMatch and joined-line diagnostics, console clears
// refilled with identical lines, and execute_menu_item waits that end on
// settle (synchronous items), after the last play-mode cycle, or on an
// artifact, and a strict (ensureFresh) call that continues a retained
// verification checkpoint across a domain reload.
//
// Shared-project note: the edit_script / apply_text_edits tests write files
// under Assets/__UnityMcpTestsResume (created on first use, deleted in
// TearDown), and those tools run a full asset refresh, which also imports any
// other pending change in the project. They are in the
// TestCategories.WritesProjectAssets category: leave them out with
// -testCategory "!WritesProjectAssets" (batchmode) or
// excludeCategories:["WritesProjectAssets"] (run_tests). No other test here
// refreshes the asset database (the read_console test passes
// refreshAssets:false), and the execute_menu_item tests write only under
// Library/. ReadConsole_ClearByProjectCode_RefilledWithTheSameLines_ResetsTheCursor
// clears the Editor's Console window.

#if UNITY_EDITOR

using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using UnityEditor;

using UnityEngine;
using UnityEngine.TestTools;

namespace UnityMCP.Tests
{
    public class ReloadResumeTests
    {
        private const string Root = "Assets/__UnityMcpTestsResume";
        private const string ArtifactItem = "Tools/UnityMcpTests/Write Resume Artifact";
        private static readonly string ArtifactPath = Path.Combine("Library", "UnityMcpResumeArtifact.txt");

        [MenuItem(ArtifactItem)]
        private static void WriteArtifact() => File.WriteAllText(ArtifactPath, "done " + DateTime.UtcNow.Ticks);

        private Func<string, string> _get;
        private Action<string, string> _set;
        private Action<string> _erase;
        private Dictionary<string, string> _store;

        [SetUp]
        public void SetUp()
        {
            _get = ExecutionLedger.Get;
            _set = ExecutionLedger.Set;
            _erase = ExecutionLedger.Erase;
            _store = new Dictionary<string, string>();
            ExecutionLedger.Get = k => _store.TryGetValue(k, out var v) ? v : null;
            ExecutionLedger.Set = (k, v) => _store[k] = v;
            ExecutionLedger.Erase = k => _store.Remove(k);
        }

        [TearDown]
        public void TearDown()
        {
            ExecutionLedger.Get = _get;
            ExecutionLedger.Set = _set;
            ExecutionLedger.Erase = _erase;
            if (AssetDatabase.IsValidFolder(Root)) AssetDatabase.DeleteAsset(Root);
            try { if (File.Exists(ArtifactPath)) File.Delete(ArtifactPath); } catch { }
        }

        /// <summary>A file path under <see cref="Root"/>, which is created on first use (only tests in the WritesProjectAssets category call this).</summary>
        private static string ProjectFile(string name)
        {
            if (!AssetDatabase.IsValidFolder(Root)) AssetDatabase.CreateFolder("Assets", "__UnityMcpTestsResume");
            return Root + "/" + name;
        }

        private static string Sha(string s)
        {
            using var sha = System.Security.Cryptography.SHA256.Create();
            return string.Concat(sha.ComputeHash(System.Text.Encoding.UTF8.GetBytes(s)).Select(b => b.ToString("x2")));
        }

        [UnityTest]
        public IEnumerator DetachedStrictCheckpoint_ReloadBeforeInvocationRechecks_AfterInvocationKeepsReplayProtection()
        {
            foreach (var tool in new[] { "run_command", "execute_menu_item" })
            {
                var id = "strict-" + tool;
                var signature = "same-args";
                int invocations = 0;
                Dictionary<string, object> Retain() => new Dictionary<string, object>
                {
                    { "code", ToolErrorCodes.FreshnessCheckIncomplete }, { "checkpointRetained", true }
                };
                object Invoke()
                {
                    Assert.That(ExecutionLedger.TryGet(id)?.Signature, Is.EqualTo(signature), "persist before mutation");
                    invocations++;
                    return new Dictionary<string, object>();
                }

                ExecutionLedger.Begin(id, tool, signature, DateTime.UtcNow);
                using var firstDomain = new CancellationTokenSource();
                Task<object> old;
                using (ExecutionLedger.Enter(id, null))
                using (McpCancellation.Enter(id, firstDomain, true, tool))
                    old = (Task<object>)SourceFreshness.GuardStrict(Retain, Invoke, true, true);
                Assert.That(ExecutionLedger.TryGet(id), Is.Null, "the new domain sees an uninvoked job");
                firstDomain.Cancel(); // Discard the first domain's continuation without a second Editor.
                while (!old.IsCompleted) yield return null;
                Assert.That(old.IsCanceled, Is.True);
                Assert.That(invocations, Is.Zero);

                // Job adoption takes the same fresh-dispatch path for both tool policies.
                ExecutionLedger.Begin(id, tool, signature, DateTime.UtcNow);
                int checks = 0;
                Task<object> adopted;
                using (ExecutionLedger.Enter(id, null))
                    adopted = (Task<object>)SourceFreshness.GuardStrict(() => ++checks == 1 ? Retain() : null, Invoke, true, true);
                while (!adopted.IsCompleted) yield return null;
                Assert.That(((Dictionary<string, object>)adopted.Result)["sourceFreshAtInvocation"], Is.True);
                Assert.That(checks, Is.EqualTo(2));
                Assert.That(invocations, Is.EqualTo(1));
                var after = ExecutionLedger.TryGet(id);
                Assert.That(after.Tool, Is.EqualTo(tool));
                using (ExecutionLedger.Enter(id, after))
                    Assert.That(ExecutionLedger.Resumed, Is.SameAs(after), "normal replay rules apply after first invocation");
            }
        }

        [UnityTest]
        public IEnumerator SynchronousStrictCheckpoint_ReloadBeforeInvocationRechecks_AfterInvocationKeepsReplayProtection()
        {
            // Not detached: the call continues a retained checkpoint within its budget,
            // with its ledger record held back exactly like a detached call.
            foreach (var tool in new[] { "run_command", "execute_menu_item" })
            {
                var id = "strict-sync-" + tool;
                var signature = "same-args";
                int invocations = 0;
                Dictionary<string, object> Retain() => new Dictionary<string, object>
                {
                    { "code", ToolErrorCodes.FreshnessCheckIncomplete }, { "checkpointRetained", true }
                };
                object Invoke()
                {
                    Assert.That(ExecutionLedger.TryGet(id)?.Signature, Is.EqualTo(signature), "persist before mutation");
                    invocations++;
                    return new Dictionary<string, object>();
                }

                ExecutionLedger.Begin(id, tool, signature, DateTime.UtcNow);
                using var firstDomain = new CancellationTokenSource();
                Task<object> old;
                using (ExecutionLedger.Enter(id, null))
                using (McpCancellation.Enter(id, firstDomain, false, tool))
                    old = (Task<object>)SourceFreshness.GuardStrict(Retain, Invoke, false, true);
                Assert.That(ExecutionLedger.TryGet(id), Is.Null, "the bridge's re-send after a reload is a fresh call that checks again");
                firstDomain.Cancel(); // Discard the first domain's continuation without a second Editor.
                while (!old.IsCompleted) yield return null;
                Assert.That(old.IsCanceled, Is.True);
                Assert.That(invocations, Is.Zero);

                ExecutionLedger.Begin(id, tool, signature, DateTime.UtcNow);
                int checks = 0;
                Task<object> resent;
                using (ExecutionLedger.Enter(id, null))
                    resent = (Task<object>)SourceFreshness.GuardStrict(() => ++checks == 1 ? Retain() : null, Invoke, false, true);
                while (!resent.IsCompleted) yield return null;
                Assert.That(((Dictionary<string, object>)resent.Result)["sourceFreshAtInvocation"], Is.True);
                Assert.That(checks, Is.EqualTo(2));
                Assert.That(invocations, Is.EqualTo(1));
                var after = ExecutionLedger.TryGet(id);
                Assert.That(after.Tool, Is.EqualTo(tool));
                using (ExecutionLedger.Enter(id, after))
                    Assert.That(ExecutionLedger.Resumed, Is.SameAs(after), "normal replay rules apply after first invocation");
            }
        }

        private static Dictionary<string, object> Exec(string tool, Dictionary<string, object> args) =>
            (Dictionary<string, object>)ToolRegistry.Execute(tool, args);

        /// <summary>Runs <paramref name="tool"/> as the re-send of a call whose ledger record carries <paramref name="note"/>.</summary>
        private static Dictionary<string, object> ExecResumed(string tool, Dictionary<string, object> args, string note)
        {
            var record = new ExecutionLedger.Record { StartedUtc = DateTime.UtcNow.AddSeconds(-5), Tool = tool, Signature = "sig", Note = note };
            using (ExecutionLedger.Enter("req-resume", record))
                return Exec(tool, args);
        }

        private static string Note(string before, string after, int n) =>
            ExecutionLedger.FormatNote(new Dictionary<string, string> { { "pre", Sha(before) }, { "post", Sha(after) }, { "n", n.ToString() } });

        // ── ExecutionLedger ─────────────────────────────────────────

        [Test]
        public void Ledger_RoundTripsAndFinishes()
        {
            var now = DateTime.UtcNow;
            ExecutionLedger.Begin("r1", "edit_script", "abc", now);
            var r = ExecutionLedger.TryGet("r1");
            Assert.IsNotNull(r);
            Assert.AreEqual("edit_script", r.Tool);
            Assert.AreEqual("abc", r.Signature);
            Assert.AreEqual(now.Ticks, r.StartedUtc.Ticks);
            Assert.IsFalse(r.Finished);

            using (ExecutionLedger.Enter("r1", null))
                ExecutionLedger.Annotate("pre=a;post=b|c");
            ExecutionLedger.MarkFinished("r1");
            r = ExecutionLedger.TryGet("r1");
            Assert.IsTrue(r.Finished);
            Assert.AreEqual("pre=a;post=b|c", r.Note, "a note may contain the field separator");
            Assert.AreEqual("b|c", ExecutionLedger.ParseNote(r.Note)["post"]);
            Assert.IsNull(ExecutionLedger.TryGet("other"));
        }

        [Test]
        public void Ledger_AnnotateOutsideATrackedCall_IsANoOp()
        {
            ExecutionLedger.Begin("r2", "edit_script", "abc", DateTime.UtcNow);
            ExecutionLedger.Annotate("pre=x");
            Assert.AreEqual("", ExecutionLedger.TryGet("r2").Note);
        }

        [Test]
        public void Ledger_Attachment_SurvivesTheResumeAndIsPrunedWithItsRecord()
        {
            ExecutionLedger.Begin("a0", "manage_asset_store", "s", DateTime.UtcNow);
            ExecutionLedger.Attach("outside a call");
            Assert.IsFalse(_store.ContainsKey(ExecutionLedger.KeyPrefix + "a0" + ExecutionLedger.AttachmentSuffix), "no-op outside a tracked call");
            using (ExecutionLedger.Enter("a0", null))
            {
                ExecutionLedger.Attach("{\"plan\":1}");
                ExecutionLedger.Annotate("import=started");
            }
            using (ExecutionLedger.Enter("a0", ExecutionLedger.TryGet("a0")))
                Assert.AreEqual("{\"plan\":1}", ExecutionLedger.Attachment(), "the re-send after a reload reads it back");
            using (ExecutionLedger.Enter("a0", ExecutionLedger.TryGet("a0")))
                Assert.AreEqual("{\"plan\":1}", ExecutionLedger.Attachment(), "reading does not consume it (a second reload still finds it)");
            using (ExecutionLedger.Enter("other", null))
                Assert.IsNull(ExecutionLedger.Attachment());

            for (var i = 1; i < 40; i++) ExecutionLedger.Begin("a" + i, "t", "s", DateTime.UtcNow);
            Assert.IsNull(ExecutionLedger.TryGet("a0"));
            Assert.IsFalse(_store.ContainsKey(ExecutionLedger.KeyPrefix + "a0" + ExecutionLedger.AttachmentSuffix), "pruned together with its record");
        }

        [Test]
        public void Ledger_IsBounded()
        {
            for (var i = 0; i < 40; i++) ExecutionLedger.Begin("b" + i, "t", "s", DateTime.UtcNow);
            Assert.IsNull(ExecutionLedger.TryGet("b0"), "the oldest records are dropped");
            Assert.IsNotNull(ExecutionLedger.TryGet("b39"));
        }

        [Test]
        public void Interrupted_IsNotRetryable_AndSaysWhetherItFinished()
        {
            var prior = new ExecutionLedger.Record { StartedUtc = DateTime.UtcNow.AddSeconds(-3), Tool = "batch" };
            var e = ExecutionLedger.Interrupted("batch", prior, DateTime.UtcNow);
            Assert.IsTrue(ToolError.IsError(e, out var code));
            Assert.AreEqual(ToolErrorCodes.Interrupted, code);
            Assert.AreEqual(false, e["retryable"]);
            Assert.AreEqual(false, e["finished"]);
            StringAssert.Contains("NOT run again", (string)e["error"]);

            prior.Finished = true;
            StringAssert.Contains("response was lost", (string)ExecutionLedger.Interrupted("batch", prior, DateTime.UtcNow)["error"]);
        }

        [Test]
        public void Registry_TracksMutatingCalls_AndKnowsWhichResume()
        {
            Assert.IsTrue(ToolRegistry.TracksExecution("edit_script", new Dictionary<string, object>()));
            Assert.IsFalse(ToolRegistry.TracksExecution("read_console", new Dictionary<string, object>()), "read-only tools are re-run freely");
            Assert.IsTrue(ToolRegistry.ResumesAfterReload("edit_script", null));
            Assert.IsTrue(ToolRegistry.ResumesAfterReload("apply_text_edits", null));
            Assert.IsTrue(ToolRegistry.ResumesAfterReload("execute_menu_item", null));
            Assert.IsTrue(ToolRegistry.ResumesAfterReload("manage_script", new Dictionary<string, object> { { "action", "update" } }));
            Assert.IsFalse(ToolRegistry.ResumesAfterReload("manage_script", new Dictionary<string, object> { { "action", "delete" } }));
            Assert.IsTrue(ToolRegistry.ResumesAfterReload("manage_editor", new Dictionary<string, object> { { "action", "refresh_assets" } }));
            Assert.IsFalse(ToolRegistry.ResumesAfterReload("manage_editor", new Dictionary<string, object> { { "action", "pause" } }), "pause toggles: a second run undoes the first");
            Assert.IsFalse(ToolRegistry.ResumesAfterReload("batch", null));
        }

        // ── edit_script / apply_text_edits re-sends ─────────────────

        [Test]
        [Category(TestCategories.WritesProjectAssets)]
        public void EditScript_ReSentDeletion_IsNotAnError()
        {
            // The deletion landed, the compile reloaded the domain, and the
            // re-send answered "oldString not found".
            var path = ProjectFile("Delete.txt");
            const string before = "keep 1\ndrop me\nkeep 2\n";
            const string after = "keep 1\nkeep 2\n";
            File.WriteAllText(path, after);
            var r = ExecResumed("edit_script", new Dictionary<string, object> { { "path", path }, { "oldString", "drop me\n" }, { "newString", "" } }, Note(before, after, 1));
            Assert.IsFalse(ToolError.IsError(r, out _), MiniJSON.Serialize(r));
            Assert.AreEqual(true, r["resumedAfterDomainReload"]);
            Assert.AreEqual(after, File.ReadAllText(path));
        }

        [Test]
        [Category(TestCategories.WritesProjectAssets)]
        public void EditScript_ReSentInsertion_IsNotAppliedTwice()
        {
            // newString contains oldString, so matching again would insert a second copy.
            var path = ProjectFile("Insert.txt");
            const string before = "void A() {}\n";
            const string after = "void A() {}\nvoid B() {}\n";
            File.WriteAllText(path, after);
            var r = ExecResumed("edit_script", new Dictionary<string, object> { { "path", path }, { "oldString", "void A() {}\n" }, { "newString", "void A() {}\nvoid B() {}\n" } }, Note(before, after, 1));
            Assert.IsFalse(ToolError.IsError(r, out _), MiniJSON.Serialize(r));
            Assert.AreEqual(after, File.ReadAllText(path), "exactly one copy of the inserted block");
            Assert.AreEqual(1, Convert.ToInt32(r["replacements"]));
        }

        [Test]
        [Category(TestCategories.WritesProjectAssets)]
        public void EditScript_ReSentBeforeTheWrite_AppliesNormally()
        {
            var path = ProjectFile("NotYet.txt");
            const string before = "alpha\n";
            File.WriteAllText(path, before);
            var r = ExecResumed("edit_script", new Dictionary<string, object> { { "path", path }, { "oldString", "alpha" }, { "newString", "beta" } }, Note(before, "beta\n", 1));
            Assert.IsFalse(ToolError.IsError(r, out _), MiniJSON.Serialize(r));
            Assert.AreEqual("beta\n", File.ReadAllText(path));
        }

        [Test]
        [Category(TestCategories.WritesProjectAssets)]
        public void EditScript_ReSentAfterAnotherChange_IsRefused()
        {
            var path = ProjectFile("Changed.txt");
            File.WriteAllText(path, "somebody else wrote this\n");
            var r = ExecResumed("edit_script", new Dictionary<string, object> { { "path", path }, { "oldString", "alpha" }, { "newString", "beta" } }, Note("alpha\n", "beta\n", 1));
            Assert.IsTrue(ToolError.IsError(r, out var code));
            Assert.AreEqual(ToolErrorCodes.Interrupted, code);
            Assert.AreEqual("somebody else wrote this\n", File.ReadAllText(path), "nothing was written");
        }

        [Test]
        [Category(TestCategories.WritesProjectAssets)]
        public void EditScript_FirstExecution_RecordsTheHashesBeforeWriting()
        {
            var path = ProjectFile("Record.txt");
            File.WriteAllText(path, "one\ntwo\n");
            ExecutionLedger.Begin("req-first", "edit_script", "sig", DateTime.UtcNow);
            using (ExecutionLedger.Enter("req-first", null))
                Exec("edit_script", new Dictionary<string, object> { { "path", path }, { "oldString", "two" }, { "newString", "three" } });
            var note = ExecutionLedger.ParseNote(ExecutionLedger.TryGet("req-first").Note);
            Assert.AreEqual(Sha("one\ntwo\n"), note["pre"]);
            Assert.AreEqual(Sha(File.ReadAllText(path)), note["post"]);
            Assert.AreEqual("1", note["n"]);
        }

        [Test]
        [Category(TestCategories.WritesProjectAssets)]
        public void ApplyTextEdits_ReSentDeletion_DoesNotDeleteTheNextLines()
        {
            // A 48-line delete re-applied by line numbers removed the next 48 lines.
            var path = ProjectFile("Lines.txt");
            const string before = "1\n2\n3\n4\n5\n6\n";
            const string after = "1\n4\n5\n6\n";
            File.WriteAllText(path, after);
            var r = ExecResumed("apply_text_edits", new Dictionary<string, object>
            {
                { "path", path },
                { "edits", new List<object> { new Dictionary<string, object> { { "startLine", 2L }, { "endLine", 3L }, { "newText", "" } } } }
            }, Note(before, after, 1));
            Assert.IsFalse(ToolError.IsError(r, out _), MiniJSON.Serialize(r));
            Assert.AreEqual(true, r["resumedAfterDomainReload"]);
            Assert.AreEqual(after, File.ReadAllText(path));
        }

        // ── edit_script diagnostics ─────────────────────────────────

        [Test]
        [Category(TestCategories.WritesProjectAssets)]
        public void EditScript_NotFound_ReportsTheFirstDifferingLine()
        {
            var path = ProjectFile("Closest.txt");
            File.WriteAllText(path, "class A\n{\n    void Run()\n    {\n        Go(1);\n    }\n}\n");
            var r = Exec("edit_script", new Dictionary<string, object> { { "path", path }, { "oldString", "void Run()\n{\n    Go(2);\n}" }, { "newString", "x" } });
            Assert.IsTrue(ToolError.IsError(r, out _));
            var closest = (Dictionary<string, object>)r["closestMatch"];
            Assert.AreEqual(3, closest["line"]);
            Assert.AreEqual(2, closest["matchedLines"]);
            var diff = (Dictionary<string, object>)closest["firstDifference"];
            Assert.AreEqual(5, diff["fileLine"]);
            Assert.AreEqual("    Go(2);", diff["expected"]);
            Assert.AreEqual("        Go(1);", diff["actual"]);
        }

        [Test]
        public void ClosestMatch_FindsALineThatWasJoinedOntoAnother()
        {
            var closest = ScriptTools.DescribeClosestMatch("a\n// comment    void Run() {}\nb", "// comment\nvoid Run() {}");
            Assert.AreEqual(2, closest["line"]);
            StringAssert.Contains("joined", (string)closest["hint"]);
            Assert.IsNull(ScriptTools.DescribeClosestMatch("a\nb", "zzz"));
        }

        [Test]
        [Category(TestCategories.WritesProjectAssets)]
        public void EditScript_DroppedTrailingNewline_Warns()
        {
            var path = ProjectFile("Join.txt");
            File.WriteAllText(path, "// old\nvoid Run() {}\n");
            var r = Exec("edit_script", new Dictionary<string, object> { { "path", path }, { "oldString", "// old\n" }, { "newString", "// new" } });
            Assert.IsFalse(ToolError.IsError(r, out _), MiniJSON.Serialize(r));
            StringAssert.Contains("joined", (string)r["warning"]);
            Assert.IsNull(ScriptTools.JoinedLineWarning("a\n", "b\n"));
            Assert.IsNull(ScriptTools.JoinedLineWarning("a\n", ""), "a deletion joins nothing");
        }

        [Test]
        [Category(TestCategories.WritesProjectAssets)]
        public void EditScript_NewStringAlreadyPresent_IsReportedAsAlreadyApplied()
        {
            var path = ProjectFile("Already.txt");
            File.WriteAllText(path, "beta\n");
            var r = Exec("edit_script", new Dictionary<string, object> { { "path", path }, { "oldString", "alpha" }, { "newString", "beta" } });
            Assert.IsFalse(ToolError.IsError(r, out _), MiniJSON.Serialize(r));
            Assert.AreEqual(true, r["alreadyApplied"]);
            Assert.AreEqual(0, Convert.ToInt32(r["replacements"]));
        }

        // ── read_console: a clear refilled with the same lines ──────

        [Test]
        public void ConsoleCursor_IdenticalRefill_IsDetectedByTheLastRowTimestamp()
        {
            var before = new ConsoleCursor.State { Session = 0, LastSeenCount = 8, FirstFingerprint = "0:A", LastFingerprint = "[10:00:01]|0:H", TypeTotal = 8 };
            var d = ConsoleCursor.Evaluate(before, new ConsoleCursor.Observation
            {
                Rows = 8, FirstFingerprint = "0:A", PreviousLastRowFingerprint = "[10:00:09]|0:H", LastFingerprint = "[10:00:09]|0:H", TypeTotal = 8, LogsSinceRead = -1
            }, afterIndex: 7, requestedSession: 0);
            Assert.IsTrue(d.Cleared);
            Assert.IsTrue(d.CursorReset);
        }

        [Test]
        public void ConsoleCursor_IdenticalRefill_IsDetectedByTheMessageCount()
        {
            // Same rows, same fingerprints (logged within the same second), but 8
            // messages were logged and the console grew by none.
            var before = new ConsoleCursor.State { Session = 2, LastSeenCount = 8, FirstFingerprint = "0:A", LastFingerprint = "t|0:H", TypeTotal = 8 };
            var o = new ConsoleCursor.Observation { Rows = 8, FirstFingerprint = "0:A", PreviousLastRowFingerprint = "t|0:H", LastFingerprint = "t|0:H", TypeTotal = 8, LogsSinceRead = 8 };
            var d = ConsoleCursor.Evaluate(before, o, afterIndex: 7, requestedSession: 2);
            Assert.IsTrue(d.Cleared);
            Assert.IsTrue(d.CursorReset);

            o.Collapsed = true;
            Assert.IsFalse(ConsoleCursor.Evaluate(before, o, 7, 2).Cleared, "Collapse merges repeats, so the count check is off");
        }

        [Test]
        public void ConsoleCursor_GrowthMatchingTheMessages_KeepsTheCursor()
        {
            var before = new ConsoleCursor.State { Session = 1, LastSeenCount = 8, FirstFingerprint = "0:A", LastFingerprint = "t1|0:H", TypeTotal = 8 };
            var d = ConsoleCursor.Evaluate(before, new ConsoleCursor.Observation
            {
                Rows = 11, FirstFingerprint = "0:A", PreviousLastRowFingerprint = "t1|0:H", LastFingerprint = "t2|0:K", TypeTotal = 11, LogsSinceRead = 3
            }, afterIndex: 7, requestedSession: 1);
            Assert.IsFalse(d.Cleared);
            Assert.IsFalse(d.CursorReset);
            Assert.AreEqual("t2|0:K", d.State.LastFingerprint);
            Assert.AreEqual(11, d.State.TypeTotal);
        }

        [Test]
        public void ReadConsole_ClearByProjectCode_RefilledWithTheSameLines_ResetsTheCursor()
        {
            var logEntries = Type.GetType("UnityEditor.LogEntries, UnityEditor");
            var clear = logEntries?.GetMethod("Clear", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
            Assume.That(clear, Is.Not.Null);
            clear.Invoke(null, null);
            LogTheSameLines();
            // refreshAssets:false: the test is about the cursor, and read_console's
            // default refresh would import other pending changes in the project.
            var snapshot = Exec("read_console", new Dictionary<string, object> { { "count", 50 }, { "refreshAssets", false } });
            var session = Convert.ToInt32(snapshot["session"]);
            var lastIndex = Convert.ToInt32(snapshot["lastIndex"]);

            // What the scene smoke runner does: clear by reflection, then log the
            // same lines (same message, same stack trace) again.
            clear.Invoke(null, null);
            LogTheSameLines();
            var r = Exec("read_console", new Dictionary<string, object>
            {
                { "afterIndex", lastIndex }, { "session", session }, { "count", 50 }, { "refreshAssets", false }
            });
            Assert.AreEqual(true, r["cursorReset"], MiniJSON.Serialize(r));
            Assert.AreNotEqual(session, Convert.ToInt32(r["session"]));
            var messages = ((List<object>)r["entries"]).Cast<Dictionary<string, object>>().Select(e => (string)e["message"]).ToList();
            Assert.IsTrue(messages.Any(m => m.Contains("[ReloadResumeTests] line 1")), MiniJSON.Serialize(r));
        }

        private static void LogTheSameLines()
        {
            Debug.Log("[ReloadResumeTests] line 1");
            Debug.Log("[ReloadResumeTests] line 2");
        }

        // ── execute_menu_item waits ─────────────────────────────────

        private static IEnumerator Await(object result, Action<Dictionary<string, object>> done, double timeoutSeconds = 30)
        {
            if (result is Task<object> task)
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                while (!task.IsCompleted && sw.Elapsed.TotalSeconds < timeoutSeconds) yield return null;
                Assert.IsTrue(task.IsCompleted, "the wait did not finish in time");
                done(task.Result as Dictionary<string, object>);
            }
            else done(result as Dictionary<string, object>);
        }

        [UnityTest]
        public IEnumerator ExecuteMenuItem_SynchronousItem_ResolvesAfterSettle_NotAfter15s()
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            Dictionary<string, object> r = null;
            yield return Await(ToolRegistry.Execute("execute_menu_item", new Dictionary<string, object>
            {
                { "menuPath", ArtifactItem }, { "waitForPlayModeExit", true }, { "settleSeconds", 0.5 }
            }), d => r = d);
            Assert.IsFalse(ToolError.IsError(r, out _), MiniJSON.Serialize(r));
            Assert.AreEqual("synchronous", r["completion"], MiniJSON.Serialize(r));
            Assert.AreEqual(0, Convert.ToInt32(r["playModeCycles"]));
            Assert.Less(sw.Elapsed.TotalSeconds, 10, "no flat 15 s penalty");
        }

        [UnityTest]
        public IEnumerator ExecuteMenuItem_WaitForArtifact_ResolvesWhenTheFileIsWritten()
        {
            try { if (File.Exists(ArtifactPath)) File.Delete(ArtifactPath); } catch { }
            Dictionary<string, object> r = null;
            yield return Await(ToolRegistry.Execute("execute_menu_item", new Dictionary<string, object>
            {
                { "menuPath", ArtifactItem }, { "waitForArtifact", "Library/UnityMcpResumeArtifact.txt" }, { "timeoutSeconds", 20 }
            }), d => r = d);
            Assert.IsFalse(ToolError.IsError(r, out _), MiniJSON.Serialize(r));
            Assert.AreEqual("artifact_written", r["completion"], MiniJSON.Serialize(r));
            var artifact = (Dictionary<string, object>)r["artifact"];
            Assert.Greater(Convert.ToInt64(artifact["sizeBytes"]), 0);
        }

        [UnityTest]
        public IEnumerator ExecuteMenuItem_WaitForArtifact_TimesOutWhenNothingIsWritten()
        {
            Dictionary<string, object> r = null;
            yield return Await(ToolRegistry.Execute("execute_menu_item", new Dictionary<string, object>
            {
                { "menuPath", ArtifactItem }, { "waitForArtifact", "Library/UnityMcpNeverWritten.txt" }, { "timeoutSeconds", 5 }
            }), d => r = d);
            Assert.AreEqual("timeout", r["completion"], MiniJSON.Serialize(r));
            // A timeout says the condition was not met and what the artifact looked like.
            Assert.AreEqual(true, r["success"], "a non-throwing item still reports success:true");
            Assert.AreEqual(false, r["completionMet"]);
            Assert.AreEqual(true, r["invoked"]);
            var artifact = (Dictionary<string, object>)r["artifact"];
            Assert.AreEqual(false, artifact["exists"]);
            Assert.AreEqual(false, artifact["fresh"]);
            StringAssert.DoesNotContain("may still be working", (string)r["note"]);
        }

        [Test]
        public void MenuLedger_V2RoundTrip_AndLegacyRecords()
        {
            var r = new MenuInvocationLedger.Record { MenuPath = "Tools/A|B", InvokedUtc = DateTime.UtcNow, TimeoutSeconds = 30, SawPlayMode = true, Cycles = 2 };
            Assert.IsTrue(MenuInvocationLedger.TryDecode(MenuInvocationLedger.Encode(r), out var back));
            Assert.AreEqual("Tools/A|B", back.MenuPath);
            Assert.IsTrue(back.SawPlayMode);
            Assert.AreEqual(2, back.Cycles);

            Assert.IsTrue(MenuInvocationLedger.TryDecode("638000000000000000|30|Edit/Play", out var legacy), "records written by the previous plugin version still decode");
            Assert.AreEqual("Edit/Play", legacy.MenuPath);
            Assert.AreEqual(0, legacy.Cycles);
        }
    }
}

#endif
