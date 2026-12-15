// MenuWaitTests — execute_menu_item waits: the pure end-of-wait policy
// (cancel, a throwing item, artifacts during play mode), artifact freshness
// against the pre-invocation baseline, the v3 ledger record, and live waits
// that are canceled, whose item throws (synchronously, from async void, or
// only logs a handled exception), and a wrong artifact path.

#if UNITY_EDITOR

using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using UnityEditor;

using UnityEngine;
using UnityEngine.TestTools;

using Debug = UnityEngine.Debug;

namespace UnityMCP.Tests
{
    public class MenuWaitTests
    {
        private const string BumpItem = "Tools/UnityMcpTests/MenuWait Bump";
        private const string WriteThenThrowItem = "Tools/UnityMcpTests/MenuWait Write Then Throw";
        private const string ThrowImmediatelyItem = "Tools/UnityMcpTests/MenuWait Throw Immediately";
        private const string ThrowAsyncVoidItem = "Tools/UnityMcpTests/MenuWait Throw Async Void";
        private const string HandledThenWriteLaterItem = "Tools/UnityMcpTests/MenuWait Handled Then Write Later";
        private const string UnrelatedExceptionItem = "Tools/UnityMcpTests/MenuWait Unrelated Exception";
        private const string CreateThenThrowItem = "Tools/UnityMcpTests/MenuWait Create Then Throw";
        private const string WriteSameNameItem = "Tools/UnityMcpTests/MenuWait Write Same Name In Library";

        private const string ArtifactRel = "Library/UnityMcpMenuWaitArtifact.txt";
        private const string SameNameFile = "UnityMcpMenuWaitSameName.txt";
        private const string CreatedName = "UnityMcpMenuWaitCreated";

        private static int s_Bumps;
        private static bool s_Throw = true;

        [MenuItem(BumpItem)]
        private static void Bump() => s_Bumps++;

        [MenuItem(WriteThenThrowItem)]
        private static void WriteThenThrow()
        {
            File.WriteAllText(ArtifactRel, "{\"passed\":false}");
            throw new InvalidOperationException("menuwait write-then-throw");
        }

        [MenuItem(ThrowImmediatelyItem)]
        private static void ThrowImmediately() => DeleteReport();

        // A helper frame below the item, as when a menu item's own helper method throws.
        private static void DeleteReport() => throw new DirectoryNotFoundException("menuwait throw-immediately");

        [MenuItem(ThrowAsyncVoidItem)]
        private static async void ThrowAsyncVoid()
        {
            if (s_Throw) throw new InvalidOperationException("menuwait async-void");
            await Task.Yield();
        }

        [MenuItem(HandledThenWriteLaterItem)]
        private static void HandledThenWriteLater()
        {
            try { throw new InvalidOperationException("menuwait handled"); }
            catch (Exception ex) { Debug.LogException(ex); }
            var due = DateTime.UtcNow.AddSeconds(3);
            EditorApplication.CallbackFunction write = null;
            write = () =>
            {
                if (DateTime.UtcNow < due) return;
                EditorApplication.update -= write;
                File.WriteAllText(ArtifactRel, "{\"passed\":true}");
            };
            EditorApplication.update += write;
        }

        [MenuItem(UnrelatedExceptionItem)]
        private static void UnrelatedException()
        {
            ImporterLikeCallback();
            s_Bumps++;
        }

        // What an importer / OnValidate failure looks like: thrown and logged by other code.
        private static void ImporterLikeCallback()
        {
            try { throw new ArgumentException("menuwait unrelated"); }
            catch (Exception ex) { Debug.LogException(ex); }
        }

        [MenuItem(CreateThenThrowItem)]
        private static void CreateThenThrow()
        {
            var go = new GameObject(CreatedName);
            Undo.RegisterCreatedObjectUndo(go, "Create " + CreatedName);
            throw new InvalidOperationException("menuwait create-then-throw");
        }

        [MenuItem(WriteSameNameItem)]
        private static void WriteSameName() => File.WriteAllText(Path.Combine("Library", SameNameFile), "report");

        private Func<string, string> _get;
        private Action<string, string> _set;
        private Action<string> _erase;
        private Dictionary<string, string> _store;

        [SetUp]
        public void SetUp()
        {
            s_Bumps = 0;
            s_Throw = true;
            _get = MenuInvocationLedger.Get;
            _set = MenuInvocationLedger.Set;
            _erase = MenuInvocationLedger.Erase;
            _store = new Dictionary<string, string>();
            MenuInvocationLedger.Get = k => _store.TryGetValue(k, out var v) ? v : null;
            MenuInvocationLedger.Set = (k, v) => _store[k] = v;
            MenuInvocationLedger.Erase = k => _store.Remove(k);
            DeleteFiles();
        }

        [TearDown]
        public void TearDown()
        {
            MenuInvocationLedger.Get = _get;
            MenuInvocationLedger.Set = _set;
            MenuInvocationLedger.Erase = _erase;
            DeleteFiles();
            var created = GameObject.Find(CreatedName);
            if (created != null) UnityEngine.Object.DestroyImmediate(created);
        }

        private static void DeleteFiles()
        {
            foreach (var f in new[] { ArtifactRel, Path.Combine("Library", SameNameFile), SameNameFile })
                try { if (File.Exists(f)) File.Delete(f); } catch { }
        }

        private static object Execute(Dictionary<string, object> args, string requestId = null, CancellationTokenSource cts = null)
        {
            if (requestId == null) return ToolRegistry.Execute("execute_menu_item", args);
            using (McpCancellation.Enter(requestId, cts ?? new CancellationTokenSource()))
                return ToolRegistry.Execute("execute_menu_item", args);
        }

        private static IEnumerator Await(object result, Action<Dictionary<string, object>> done, double timeoutSeconds = 30)
        {
            if (result is Task<object> task)
            {
                var sw = Stopwatch.StartNew();
                while (!task.IsCompleted && sw.Elapsed.TotalSeconds < timeoutSeconds) yield return null;
                Assert.IsTrue(task.IsCompleted, "the wait did not finish in time");
                Assert.AreEqual(TaskStatus.RanToCompletion, task.Status, "a wait must end with a result, never a canceled or faulted Task");
                done(task.Result as Dictionary<string, object>);
            }
            else done(result as Dictionary<string, object>);
        }

        private static string Json(object o) => MiniJSON.Serialize(o);

        // ── MenuWaitPolicy (pure) ───────────────────────────────────

        private static MenuWaitObservation Base(bool waitsForArtifact = true) => new MenuWaitObservation
        {
            SettleSeconds = 2, WaitsForArtifact = waitsForArtifact
        };

        [Test]
        public void Policy_Cancel_WinsOverEverything()
        {
            var o = Base();
            o.CancelRequested = true;
            o.ArtifactFresh = true;
            o.ArtifactStableSeconds = 5;
            o.MenuThrew = true;
            o.TimedOut = true;
            Assert.AreEqual(MenuWaitVerdict.Canceled, MenuWaitPolicy.Evaluate(o));
        }

        [Test]
        public void Policy_StartedInPlayMode_AcceptsAFreshStableArtifactWhilePlaying()
        {
            // A play-mode test menu writes its report and stays in play mode.
            var o = Base();
            o.Playing = true;
            o.SawPlayMode = true;
            o.ArtifactFresh = true;
            o.ArtifactStableSeconds = 1.2;
            o.RequireEditMode = MenuWaitPolicy.RequiresEditMode(MenuArtifactPlayMode.Auto, startedInPlayMode: true);
            Assert.IsFalse(o.RequireEditMode);
            Assert.AreEqual(MenuWaitVerdict.ArtifactWritten, MenuWaitPolicy.Evaluate(o));

            o.ArtifactStableSeconds = 0.5;
            Assert.AreEqual(MenuWaitVerdict.Continue, MenuWaitPolicy.Evaluate(o), "still settling");
        }

        [Test]
        public void Policy_StartedInEditMode_Auto_WaitsForThePlayModeExit()
        {
            var o = Base();
            o.Playing = true;
            o.SawPlayMode = true;
            o.ArtifactFresh = true;
            o.ArtifactStableSeconds = 3;
            o.RequireEditMode = MenuWaitPolicy.RequiresEditMode(MenuArtifactPlayMode.Auto, startedInPlayMode: false);
            Assert.AreEqual(MenuWaitVerdict.Continue, MenuWaitPolicy.Evaluate(o), "a scene runner's report mid-cycle must not end the wait");
            o.Playing = false;
            o.IdleSeconds = 2;
            Assert.AreEqual(MenuWaitVerdict.ArtifactWritten, MenuWaitPolicy.Evaluate(o));
        }

        [Test]
        public void Policy_EditModeAcceptance_WaitsForTheEditorToStayInEditMode()
        {
            // A report written in cycle 1 is fresh and stable
            // through play mode; the short edit-mode gap before cycle 2 (or the
            // moment right after the last exit) must not end the wait.
            var o = Base();
            o.SawPlayMode = true;
            o.ArtifactFresh = true;
            o.ArtifactStableSeconds = 3;
            o.RequireEditMode = true;
            o.IdleSeconds = 0.25;
            Assert.AreEqual(MenuWaitVerdict.Continue, MenuWaitPolicy.Evaluate(o), "the gap between play-mode cycles");
            o.IdleSeconds = 1.5;
            Assert.AreEqual(MenuWaitVerdict.Continue, MenuWaitPolicy.Evaluate(o), "after play mode: settleSeconds (2), not the 1 s stability");
            o.IdleSeconds = 2;
            Assert.AreEqual(MenuWaitVerdict.ArtifactWritten, MenuWaitPolicy.Evaluate(o));

            // An item that never entered play mode: the stability second.
            o.SawPlayMode = false;
            o.IdleSeconds = 0.25;
            Assert.AreEqual(MenuWaitVerdict.Continue, MenuWaitPolicy.Evaluate(o));
            o.IdleSeconds = 1;
            Assert.AreEqual(MenuWaitVerdict.ArtifactWritten, MenuWaitPolicy.Evaluate(o));

            // Accepted in any state: no edit-mode settle.
            o.RequireEditMode = false;
            o.SawPlayMode = true;
            o.IdleSeconds = 0;
            Assert.AreEqual(MenuWaitVerdict.ArtifactWritten, MenuWaitPolicy.Evaluate(o));
        }

        [Test]
        public void Policy_ACompileHeldUntilPlayModeExits_IsNotBusyInPlayMode()
        {
            // With 'Recompile After Finished Playing' a script
            // edited during play mode keeps isCompiling true until the exit.
            Assert.IsFalse(MenuWaitPolicy.IsBusy(compiling: true, importing: false, inPlayMode: true, compileDeferredWhilePlaying: true));
            Assert.IsTrue(MenuWaitPolicy.IsBusy(compiling: true, importing: false, inPlayMode: true, compileDeferredWhilePlaying: false), "Recompile And Continue Playing compiles (and reloads) now");
            Assert.IsTrue(MenuWaitPolicy.IsBusy(compiling: true, importing: false, inPlayMode: false, compileDeferredWhilePlaying: true), "in edit mode (or leaving play mode) the compile runs");
            Assert.IsTrue(MenuWaitPolicy.IsBusy(compiling: false, importing: true, inPlayMode: true, compileDeferredWhilePlaying: true), "an import still blocks");
            Assert.IsFalse(MenuWaitPolicy.IsBusy(false, false, false, false));
        }

        [Test]
        public void Policy_AnyAndEditMode_AreExplicit()
        {
            var o = Base();
            o.Playing = true;
            o.ArtifactFresh = true;
            o.ArtifactStableSeconds = 2;
            o.RequireEditMode = MenuWaitPolicy.RequiresEditMode(MenuArtifactPlayMode.Any, startedInPlayMode: false);
            Assert.AreEqual(MenuWaitVerdict.ArtifactWritten, MenuWaitPolicy.Evaluate(o));
            o.RequireEditMode = MenuWaitPolicy.RequiresEditMode(MenuArtifactPlayMode.EditMode, startedInPlayMode: true);
            Assert.AreEqual(MenuWaitVerdict.Continue, MenuWaitPolicy.Evaluate(o));
            o.TimedOut = true;
            Assert.AreEqual(MenuWaitVerdict.Timeout, MenuWaitPolicy.Evaluate(o));
        }

        [Test]
        public void Policy_ParsesArtifactPlayMode_WithoutOverloadingAnExplicitFalse()
        {
            Assert.AreEqual(MenuArtifactPlayMode.Auto, MenuWaitPolicy.ParseArtifactPlayMode(null, waitForPlayModeExit: false),
                "waitForPlayModeExit:false (the documented default, often sent explicitly) stays auto, not 'any'");
            Assert.AreEqual(MenuArtifactPlayMode.EditMode, MenuWaitPolicy.ParseArtifactPlayMode(null, waitForPlayModeExit: true));
            Assert.AreEqual(MenuArtifactPlayMode.Any, MenuWaitPolicy.ParseArtifactPlayMode("ANY", waitForPlayModeExit: true), "an explicit artifactPlayMode wins");
            Assert.AreEqual(MenuArtifactPlayMode.EditMode, MenuWaitPolicy.ParseArtifactPlayMode("edit_mode", waitForPlayModeExit: false));
            // An edit-mode-started runner under auto still requires edit mode.
            Assert.IsTrue(MenuWaitPolicy.RequiresEditMode(MenuWaitPolicy.ParseArtifactPlayMode(null, false), startedInPlayMode: false));
        }

        [Test]
        public void Policy_NeverCompletesWhileCompilingImportingOrSwitchingPlayMode()
        {
            var o = Base();
            o.ArtifactFresh = true;
            o.ArtifactStableSeconds = 3;
            o.Busy = true;
            Assert.AreEqual(MenuWaitVerdict.Continue, MenuWaitPolicy.Evaluate(o));
            o.Busy = false;
            o.Transitioning = true;
            Assert.AreEqual(MenuWaitVerdict.Continue, MenuWaitPolicy.Evaluate(o));
            o.Transitioning = false;
            Assert.AreEqual(MenuWaitVerdict.ArtifactWritten, MenuWaitPolicy.Evaluate(o));
        }

        [Test]
        public void Policy_AThrowingItem_FailsFastOnlyWhenNothingTookOver()
        {
            var o = Base();
            o.MenuThrew = true;
            o.QuietSeconds = 1;
            Assert.AreEqual(MenuWaitVerdict.Continue, MenuWaitPolicy.Evaluate(o), "gives a runner settleSeconds to take over");
            o.QuietSeconds = 2.5;
            Assert.AreEqual(MenuWaitVerdict.InvocationThrew, MenuWaitPolicy.Evaluate(o));

            o.PlayStateChanged = true;
            Assert.AreEqual(MenuWaitVerdict.Continue, MenuWaitPolicy.Evaluate(o), "a runner that entered play mode keeps the normal wait");
            o.PlayStateChanged = false;
            o.ArtifactFresh = true;
            o.ArtifactStableSeconds = 0.2;
            Assert.AreEqual(MenuWaitVerdict.Continue, MenuWaitPolicy.Evaluate(o), "a fresh artifact keeps the normal wait");
            o.ArtifactStableSeconds = 1.5;
            Assert.AreEqual(MenuWaitVerdict.ArtifactWritten, MenuWaitPolicy.Evaluate(o), "the receipt is still reported (success:false comes from the exception)");

            var noThrow = Base();
            noThrow.QuietSeconds = 100;
            noThrow.IdleSeconds = 100;
            Assert.AreEqual(MenuWaitVerdict.Continue, MenuWaitPolicy.Evaluate(noThrow), "an artifact wait never ends on settle alone");
        }

        [Test]
        public void Policy_WithoutArtifact_SettlesAsBefore()
        {
            var o = Base(waitsForArtifact: false);
            o.IdleSeconds = 2.1;
            Assert.AreEqual(MenuWaitVerdict.Synchronous, MenuWaitPolicy.Evaluate(o));
            o.SawPlayMode = true;
            Assert.AreEqual(MenuWaitVerdict.PlayModeExited, MenuWaitPolicy.Evaluate(o));
            o.Playing = true;
            Assert.AreEqual(MenuWaitVerdict.Continue, MenuWaitPolicy.Evaluate(o));
            Assert.IsTrue(MenuWaitPolicy.CompletionMet(MenuWaitVerdict.PlayModeExited));
            Assert.IsFalse(MenuWaitPolicy.CompletionMet(MenuWaitVerdict.Timeout));
            Assert.AreEqual("invocation_threw", MenuWaitPolicy.Completion(MenuWaitVerdict.InvocationThrew));
        }

        // ── Artifact freshness ──────────────────────────────────────

        [Test]
        public void ArtifactFreshness_ComparesWithThePreInvocationBaseline()
        {
            var invoked = new DateTime(2026, 10, 17, 12, 0, 0, DateTimeKind.Utc);
            var written = new ArtifactStamp { Exists = true, Size = 10, MtimeTicks = invoked.AddMilliseconds(300).Ticks };
            Assert.IsTrue(ArtifactStamp.IsFresh(written, new ArtifactStamp(), invoked), "no file before the call → fresh (also when written before the first poll)");
            Assert.IsTrue(ArtifactStamp.IsFresh(written, null, invoked), "no baseline (older record): time only");
            Assert.IsFalse(ArtifactStamp.IsFresh(written, written, invoked), "unchanged since right before the call → not fresh");
            var older = new ArtifactStamp { Exists = true, Size = 10, MtimeTicks = invoked.AddMilliseconds(-400).Ticks };
            Assert.IsTrue(ArtifactStamp.IsFresh(written, older, invoked), "rewritten by the call");
            Assert.IsFalse(ArtifactStamp.IsFresh(new ArtifactStamp { Exists = true, Size = 3, MtimeTicks = invoked.AddMinutes(-5).Ticks }, null, invoked), "a stale report");
            Assert.IsFalse(ArtifactStamp.IsFresh(default, null, invoked));
        }

        // ── Exception attribution ───────────────────────────────────

        [Test]
        public void Matcher_RecognisesTheItemsFrames_InEveryTraceFormat()
        {
            var method = typeof(MenuWaitTests).GetMethod(nameof(ThrowImmediately), System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
            var asyncMethod = typeof(MenuWaitTests).GetMethod(nameof(ThrowAsyncVoid), System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
            var m = new MenuMethodMatcher(new[] { method, asyncMethod });
            var stateMachine = StateMachineName(asyncMethod);
            Assert.IsTrue(m.TraceMentions("UnityMCP.Tests.MenuWaitTests.DeleteReport () (at Assets/x.cs:1)\nUnityMCP.Tests.MenuWaitTests.ThrowImmediately () (at Assets/x.cs:2)\n"));
            Assert.IsTrue(m.TraceMentions("UnityMCP.Tests.MenuWaitTests:ThrowImmediately () (at Assets/x.cs:2)"), "Debug.Log trace format");
            Assert.IsTrue(m.TraceMentions("  at UnityMCP.Tests.MenuWaitTests.ThrowImmediately () [0x00001] in <abc>:0"), "raw Mono format");
            Assert.IsTrue(m.TraceMentions("UnityMCP.Tests.MenuWaitTests+" + stateMachine + ".MoveNext () (at Assets/x.cs:3)\n--- End of stack trace from previous location ---\nUnityEngine.UnitySynchronizationContext+WorkRequest.Invoke ()"), "async state machine");
            Assert.IsTrue(m.TraceMentions("UnityMCP.Tests.MenuWaitTests/" + stateMachine + ":MoveNext ()"), "async state machine, Debug.Log format");
            Assert.IsFalse(m.TraceMentions("UnityMCP.Tests.MenuWaitTests.ImporterLikeCallback () (at Assets/x.cs:4)"));
            Assert.IsFalse(m.TraceMentions("UnityMCP.Tests.MenuWaitTests+<>c.<ThrowImmediately>b__3_0 ()"), "a lambda defined in the item is not the item");
            Assert.IsFalse(m.TraceMentions("Other.MenuWaitTestsX.ThrowImmediately ()"));
            Assert.IsFalse(m.TraceMentions(""));
            Assert.IsFalse(m.OnLiveStack(), "this test is not running inside the item");
        }

        // A [MenuItem]-shaped method and same-named helpers that are not it.
        private static void Smoke() { }
        private static void Smoke(int attempt) { }
        private static IEnumerator Smoke(string scene) { yield break; }
        private static async void SmokeAsync() { await Task.Yield(); }
        private static async Task SmokeAsync(int attempt) { await Task.Yield(); }
        private static void SmokeCommand(MenuCommand command) { }
        private static void SmokeCommand(string text) { }

        private static System.Reflection.MethodInfo Method(string name, params Type[] parameters) =>
            typeof(MenuWaitTests).GetMethod(name, System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static, null, parameters, null);

        private static string StateMachineName(System.Reflection.MethodInfo method) =>
            (method.GetCustomAttributes(typeof(System.Runtime.CompilerServices.StateMachineAttribute), false).Cast<System.Runtime.CompilerServices.StateMachineAttribute>().First()).StateMachineType.Name;

        [Test]
        public void Matcher_TellsTheItemFromSameNamedOverloadsAndHelpers()
        {
            // A same-named overload, iterator or async helper
            // the item starts is not the item; a handled exception logged from
            // its MoveNext after the item returned must stay informational.
            var m = new MenuMethodMatcher(new[] { Method(nameof(Smoke)), Method(nameof(SmokeAsync)), Method(nameof(SmokeCommand), typeof(MenuCommand)) });
            const string T = "UnityMCP.Tests.MenuWaitTests";
            Assert.IsTrue(m.TraceMentions(T + ".Smoke () (at Assets/x.cs:1)"));
            Assert.IsTrue(m.TraceMentions(T + ":Smoke ()"));
            Assert.IsFalse(m.TraceMentions(T + ".Smoke (System.Int32 attempt) (at Assets/x.cs:2)"), "overload (exception format)");
            Assert.IsFalse(m.TraceMentions(T + ":Smoke (int)"), "overload (Debug.Log format)");
            Assert.IsFalse(m.TraceMentions("  at " + T + ".Smoke (System.String scene) [0x00001] in <abc>:0"), "overload (Mono format)");
            Assert.IsFalse(m.TraceMentions(T + "+" + StateMachineName(Method(nameof(Smoke), typeof(string))) + ".MoveNext () (at Assets/x.cs:3)"), "same-named iterator helper");
            Assert.IsFalse(m.TraceMentions(T + "+" + StateMachineName(Method(nameof(SmokeAsync), typeof(int))) + ".MoveNext () (at Assets/x.cs:4)"), "same-named async helper");
            Assert.IsTrue(m.TraceMentions(T + "+" + StateMachineName(Method(nameof(SmokeAsync))) + ".MoveNext () (at Assets/x.cs:5)"), "the item's own state machine");
            Assert.IsTrue(m.TraceMentions(T + ".SmokeCommand (UnityEditor.MenuCommand command) (at Assets/x.cs:6)"));
            Assert.IsTrue(m.TraceMentions(T + ":SmokeCommand (UnityEditor.MenuCommand)"));
            Assert.IsTrue(m.TraceMentions("   at " + T + ".SmokeCommand(MenuCommand command) in x.cs:line 6"), ".NET format");
            Assert.IsFalse(m.TraceMentions(T + ".SmokeCommand (System.String text) (at Assets/x.cs:7)"));
            Assert.IsFalse(m.TraceMentions(T + ".SmokeCommandRunner () (at Assets/x.cs:8)"), "a longer name is another method");
        }

        [Test]
        public void MenuThrew_ErrorText_SaysWhetherUnityLoggedOrRethrewIt()
        {
            var owned = new List<object> { MenuExceptionCapture.Summarize("InvalidOperationException: boom", "A.B ()") };
            var logged = new Dictionary<string, object> { { "success", true } };
            EditorTools.ApplyMenuThrew(logged, "Tools/X", owned, 1, canceled: false);
            StringAssert.Contains("Unity caught and logged it", (string)logged["error"]);
            var rethrown = new Dictionary<string, object> { { "success", true } };
            EditorTools.ApplyMenuThrew(rethrown, "Tools/X", owned, 1, canceled: false, rethrown: true);
            StringAssert.Contains("rethrown by EditorApplication.ExecuteMenuItem", (string)rethrown["error"]);
            StringAssert.DoesNotContain("logged", (string)rethrown["error"]);
            Assert.AreEqual(false, rethrown["success"]);
            Assert.AreEqual(ToolErrorCodes.MenuItemThrew, rethrown["code"]);
        }

        [Test]
        public void Summarize_SplitsTypeAndMessage()
        {
            var s = MenuExceptionCapture.Summarize("DirectoryNotFoundException: Could not find a part of the path 'x'.", "A.B () (at x.cs:1)");
            Assert.AreEqual("DirectoryNotFoundException", s["type"]);
            Assert.AreEqual("Could not find a part of the path 'x'.", s["message"]);
            Assert.AreEqual("Exception", MenuExceptionCapture.Summarize("something odd: with colon", "")["type"]);
        }

        // ── MenuInvocationLedger v3 ─────────────────────────────────

        [Test]
        public void MenuLedger_V3RoundTrip_KeepsBaselineAndPlayState_AndOlderRecordsDecode()
        {
            var now = DateTime.UtcNow;
            var r = new MenuInvocationLedger.Record
            {
                MenuPath = "Tools/A|B|C", InvokedUtc = now, TimeoutSeconds = 45, SawPlayMode = true, Cycles = 2, StartedInPlayMode = true,
                Baseline = new ArtifactStamp { Exists = true, Size = 1234, MtimeTicks = now.AddSeconds(-30).Ticks }
            };
            Assert.IsTrue(MenuInvocationLedger.TryDecode(MenuInvocationLedger.Encode(r), out var back));
            Assert.AreEqual("Tools/A|B|C", back.MenuPath);
            Assert.AreEqual(now.Ticks, back.InvokedUtc.Ticks);
            Assert.AreEqual(45, back.TimeoutSeconds);
            Assert.IsTrue(back.SawPlayMode);
            Assert.AreEqual(2, back.Cycles);
            Assert.IsTrue(back.StartedInPlayMode);
            Assert.IsTrue(back.Baseline.HasValue && back.Baseline.Value.Exists);
            Assert.AreEqual(1234, back.Baseline.Value.Size);

            r.Baseline = new ArtifactStamp();
            Assert.IsTrue(MenuInvocationLedger.TryDecode(MenuInvocationLedger.Encode(r), out back));
            Assert.IsTrue(back.Baseline.HasValue && !back.Baseline.Value.Exists, "baseline 'no file' survives");
            r.Baseline = null;
            Assert.IsTrue(MenuInvocationLedger.TryDecode(MenuInvocationLedger.Encode(r), out back));
            Assert.IsFalse(back.Baseline.HasValue);

            Assert.IsTrue(MenuInvocationLedger.TryDecode("v2|638000000000000000|30|1|3|Edit/Play|x", out var v2));
            Assert.AreEqual("Edit/Play|x", v2.MenuPath);
            Assert.AreEqual(3, v2.Cycles);
            Assert.IsFalse(v2.StartedInPlayMode);
            Assert.IsFalse(v2.Baseline.HasValue);
            Assert.IsTrue(MenuInvocationLedger.TryDecode("638000000000000000|30|Edit/Play", out var legacy));
            Assert.AreEqual("Edit/Play", legacy.MenuPath);
        }

        [Test]
        public void MenuLedger_KeepsTheItemsExceptions_UntilTheCallCompletes()
        {
            MenuInvocationLedger.Begin("req-ex", BumpItem, 30, DateTime.UtcNow, out _);
            MenuInvocationLedger.SaveExceptions("req-ex", new List<object> { MenuExceptionCapture.Summarize("InvalidOperationException: a|b\nc", new string('x', 5000)) });
            var loaded = MenuInvocationLedger.LoadExceptions("req-ex");
            Assert.AreEqual(1, loaded.Count);
            Assert.AreEqual("InvalidOperationException", ((Dictionary<string, object>)loaded[0])["type"]);
            Assert.AreEqual("a|b\nc", ((Dictionary<string, object>)loaded[0])["message"], "'|' and newlines are safe outside the '|'-separated record");
            MenuInvocationLedger.Complete("req-ex");
            Assert.IsNull(MenuInvocationLedger.LoadExceptions("req-ex"));
            Assert.AreEqual(0, _store.Keys.Count(k => k.EndsWith("req-ex", StringComparison.Ordinal)), "a completed call leaves no record or exceptions behind");
        }

        // ── Cancellation ────────────────────────────────────────────

        [UnityTest]
        public IEnumerator Cancel_EndsAWaitingCallAtOnce_WithTheArtifactDiagnostics()
        {
            // A bare file name resolves to the project root while the
            // runner wrote it under Library/; the caller cancels the wait.
            var cts = new CancellationTokenSource();
            var sw = Stopwatch.StartNew();
            var pending = Execute(new Dictionary<string, object>
            {
                { "menuPath", WriteSameNameItem }, { "waitForArtifact", SameNameFile }, { "timeoutSeconds", 60 }
            }, "req-cancel", cts);
            Assert.IsInstanceOf<Task<object>>(pending);
            while (sw.Elapsed.TotalSeconds < 0.6) yield return null;
            cts.Cancel();
            var canceledAt = sw.Elapsed.TotalSeconds;
            Dictionary<string, object> r = null;
            yield return Await(pending, d => r = d, 10);
            Assert.Less(sw.Elapsed.TotalSeconds - canceledAt, 2, "the wait must stop within a poll, not run to its timeout");
            Assert.AreEqual(true, r["canceled"], Json(r));
            Assert.AreEqual(false, r["success"]);
            Assert.AreEqual(ToolErrorCodes.Canceled, r["code"]);
            Assert.AreEqual("canceled", r["completion"]);
            Assert.AreEqual(false, r["completionMet"]);
            Assert.AreEqual(true, r["invoked"]);
            Assert.AreEqual(true, r["operationAlreadyInvoked"]);
            var artifact = (Dictionary<string, object>)r["artifact"];
            StringAssert.EndsWith(SameNameFile, ((string)artifact["resolvedPath"]).Replace('\\', '/'));
            Assert.AreEqual(artifact["resolvedPath"], artifact["path"], "the existing key stays");
            Assert.AreEqual(SameNameFile, artifact["requested"]);
            Assert.AreEqual(false, artifact["exists"]);
            var elsewhere = (List<object>)r["sameNameWrittenElsewhere"];
            Assert.AreEqual("Library/" + SameNameFile, ((Dictionary<string, object>)elsewhere[0])["path"], Json(r));
            Assert.AreEqual(0, _store.Keys.Count(k => k.StartsWith(MenuInvocationLedger.KeyPrefix + "req-cancel", StringComparison.Ordinal)), "no ledger record is left to replay");
        }

        [UnityTest]
        public IEnumerator Cancel_OfAResumedWait_EndsCanceled_AndNeverInvokesTheItem()
        {
            // The item ran before a domain reload; the job is dispatched again
            // under the same id, then canceled.
            MenuInvocationLedger.Begin("req-resumed-cancel", BumpItem, 60, DateTime.UtcNow.AddSeconds(-4), out _);
            MenuInvocationLedger.RecordInvocation("req-resumed-cancel", false, new ArtifactStamp());
            var cts = new CancellationTokenSource();
            var pending = Execute(new Dictionary<string, object>
            {
                { "menuPath", BumpItem }, { "waitForArtifact", "Library/UnityMcpNeverWritten.txt" }, { "timeoutSeconds", 60 }
            }, "req-resumed-cancel", cts);
            var sw = Stopwatch.StartNew();
            while (sw.Elapsed.TotalSeconds < 0.4) yield return null;
            cts.Cancel();
            Dictionary<string, object> r = null;
            yield return Await(pending, d => r = d, 5);
            Assert.AreEqual(true, r["canceled"], Json(r));
            Assert.AreEqual(true, r["resumedAfterDomainReload"]);
            Assert.AreEqual(0, s_Bumps, "the item must not run again");
        }

        // ── A throwing item ─────────────────────────────────────────

        [UnityTest]
        public IEnumerator ItemThatWritesItsReceiptThenThrows_IsMenuItemThrew_WithTheReceipt()
        {
            LogAssert.Expect(LogType.Exception, new Regex("menuwait write-then-throw"));
            Dictionary<string, object> r = null;
            yield return Await(Execute(new Dictionary<string, object>
            {
                { "menuPath", WriteThenThrowItem }, { "waitForArtifact", ArtifactRel }, { "timeoutSeconds", 20 }
            }, "req-write-throw"), d => r = d);
            Assert.AreEqual(false, r["success"], Json(r));
            Assert.AreEqual(ToolErrorCodes.MenuItemThrew, r["code"]);
            Assert.AreEqual("artifact_written", r["completion"], "the receipt is still reported");
            Assert.Greater(Convert.ToInt64(((Dictionary<string, object>)r["artifact"])["sizeBytes"]), 0);
            var ex = (Dictionary<string, object>)((List<object>)r["exceptions"])[0];
            Assert.AreEqual("InvalidOperationException", ex["type"], Json(r));
            StringAssert.Contains("write-then-throw", (string)r["error"]);
            Assert.IsTrue(r.ContainsKey("console"), "a read_console cursor from before the call");
        }

        [UnityTest]
        public IEnumerator ItemThatThrowsImmediately_FailsFast_InsteadOfWaitingForTheTimeout()
        {
            LogAssert.Expect(LogType.Exception, new Regex("menuwait throw-immediately"));
            var sw = Stopwatch.StartNew();
            Dictionary<string, object> r = null;
            yield return Await(Execute(new Dictionary<string, object>
            {
                { "menuPath", ThrowImmediatelyItem }, { "waitForArtifact", "Library/UnityMcpNeverWritten.txt" }, { "timeoutSeconds", 60 }, { "settleSeconds", 0.5 }
            }, "req-throw-now"), d => r = d);
            Assert.Less(sw.Elapsed.TotalSeconds, 5, "no 60 s wait for a runner that never started");
            Assert.AreEqual(false, r["success"], Json(r));
            Assert.AreEqual(ToolErrorCodes.MenuItemThrew, r["code"]);
            Assert.AreEqual("invocation_threw", r["completion"]);
            Assert.AreEqual("DirectoryNotFoundException", ((Dictionary<string, object>)((List<object>)r["exceptions"])[0])["type"], Json(r));
        }

        [UnityTest]
        public IEnumerator AsyncVoidItemThatThrowsBeforeItsFirstAwait_FailsFastToo()
        {
            LogAssert.Expect(LogType.Exception, new Regex("menuwait async-void"));
            var sw = Stopwatch.StartNew();
            Dictionary<string, object> r = null;
            yield return Await(Execute(new Dictionary<string, object>
            {
                { "menuPath", ThrowAsyncVoidItem }, { "waitForArtifact", "Library/UnityMcpNeverWritten.txt" }, { "timeoutSeconds", 60 }, { "settleSeconds", 0.5 }
            }, "req-async-void"), d => r = d);
            Assert.Less(sw.Elapsed.TotalSeconds, 5);
            Assert.AreEqual(ToolErrorCodes.MenuItemThrew, r["code"], Json(r));
            Assert.AreEqual("invocation_threw", r["completion"]);
        }

        [UnityTest]
        public IEnumerator HandledExceptionThenAReportLater_IsNotCutShort()
        {
            // A runner that logs a handled failure and keeps working (here:
            // writes its report 3 s later from EditorApplication.update).
            LogAssert.Expect(LogType.Exception, new Regex("menuwait handled"));
            Dictionary<string, object> r = null;
            yield return Await(Execute(new Dictionary<string, object>
            {
                { "menuPath", HandledThenWriteLaterItem }, { "waitForArtifact", ArtifactRel }, { "timeoutSeconds", 20 }, { "settleSeconds", 0.5 }
            }, "req-handled"), d => r = d);
            Assert.AreEqual(true, r["success"], Json(r));
            Assert.AreEqual("artifact_written", r["completion"]);
            Assert.IsFalse(r.ContainsKey("exceptions"));
            var other = (Dictionary<string, object>)r["otherErrors"];
            Assert.AreEqual(1, Convert.ToInt32(other["duringInvocation"]), Json(r));
        }

        [Test]
        public void ExceptionLoggedByOtherCodeDuringTheCall_StaysInformational()
        {
            LogAssert.Expect(LogType.Exception, new Regex("menuwait unrelated"));
            var r = (Dictionary<string, object>)Execute(new Dictionary<string, object> { { "menuPath", UnrelatedExceptionItem } });
            Assert.AreEqual(true, r["success"], Json(r));
            Assert.AreEqual(1, s_Bumps);
            Assert.AreEqual(1, Convert.ToInt32(((Dictionary<string, object>)r["otherErrors"])["count"]));
        }

        [Test]
        public void NoWait_ThrowingItem_IsMenuItemThrew_AndKeepsWhatItCreated()
        {
            LogAssert.Expect(LogType.Exception, new Regex("menuwait create-then-throw"));
            var r = (Dictionary<string, object>)Execute(new Dictionary<string, object> { { "menuPath", CreateThenThrowItem } });
            Assert.AreEqual(false, r["success"], Json(r));
            Assert.AreEqual(ToolErrorCodes.MenuItemThrew, r["code"]);
            Assert.AreEqual(true, r["invoked"]);
            Assert.IsNotNull(GameObject.Find(CreatedName), "the error must not revert (Undo) what the item did before it threw");

            var ok = (Dictionary<string, object>)Execute(new Dictionary<string, object> { { "menuPath", BumpItem } });
            Assert.AreEqual(true, ok["success"], Json(ok));
            Assert.AreEqual(true, ok["invoked"]);
            Assert.IsFalse(ok.ContainsKey("exceptions"));
        }

        [Test]
        public void ExceptionLoggedBeforeTheCall_DoesNotCount()
        {
            LogAssert.Expect(LogType.Exception, new Regex("menuwait earlier"));
            Debug.LogException(new InvalidOperationException("menuwait earlier"));
            var r = (Dictionary<string, object>)Execute(new Dictionary<string, object> { { "menuPath", BumpItem } });
            Assert.AreEqual(true, r["success"], Json(r));
            Assert.IsFalse(r.ContainsKey("otherErrors"));
        }
    }
}

#endif
