// CompilationWaiter — awaits a script compilation pass and collects compiler
// messages.
//
// Domain reloads are deliberately NOT locked (LockReloadAssemblies can defer
// the compile itself indefinitely in an unfocused editor). Instead:
//   1. write file(s) + AssetDatabase.Refresh()
//   2. await WaitForCompilationAsync() — get errors/warnings
//   3a. compile FAILED → no reload happens → respond directly
//   3b. compile SUCCEEDED → the reload usually cuts the connection first; the
//       outcome is recorded in CompileHistory (survives the reload), the client
//       re-sends the request, the rewrite is a no-op, and TryGetOutcomeSince
//       (the re-sent call's original start) supplies the compile it caused.

#if UNITY_EDITOR

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

using UnityEditor;
using UnityEditor.Compilation;

namespace UnityMCP
{
    internal sealed class CompilationOutcome
    {
        /// <summary>Whether a compilation pass actually ran (for this request).</summary>
        public bool Compiled;
        public bool Success = true;
        // List<object> (not List<Dictionary>) so MiniJSON can serialize them.
        public List<object> Errors = new();
        public List<object> Warnings = new();
        /// <summary>Editor assemblies the pass rebuilt (names, no extension).</summary>
        public List<string> Assemblies = new();

        public Dictionary<string, object> ToDict()
        {
            var d = new Dictionary<string, object>
            {
                { "compiled", Compiled },
                { "success", Success }
            };
            if (Compiled) d["compiledAssemblies"] = Assemblies.Cast<object>().ToList();
            if (Errors.Count > 0) d["errors"] = Errors;
            if (Warnings.Count > 0) d["warnings"] = Warnings;
            // compiled:false + success:true reads as "compile succeeded" but
            // means "nothing compiled" — the previously loaded assembly is
            // still live, which silently poisons mutation-test style loops.
            if (!Compiled && Success)
                d["note"] = "NO compilation ran for this call (no code change detected) — the previously loaded assemblies are still live. Do not treat this as a fresh compile of your edit. If you expected a compile, verify the file content actually changed; manage_editor {action:'refresh_assets'} imports and compiles every changed script (force:true always requests a compile).";
            else if (!Compiled && !Success)
                d["note"] = "Nothing was recompiled, but the editor reports scripts STILL have compile errors from an earlier compilation (EditorUtility.scriptCompilationFailed). The last successfully compiled assemblies remain loaded. Fix the listed errors (read_console filter:error shows them) before trusting any run_command / menu result.";
            else if (Compiled && !Success)
                d["note"] = "Compilation FAILED — Unity keeps the last successfully compiled assemblies loaded, so run_command / menu items still execute the OLD code until the errors are fixed.";
            return d;
        }
    }

    internal static class CompilationWaiter
    {
        private const int MaxWarnings = 20;
        // How long the editor must stay idle (no compile running or started)
        // before concluding that no compile is coming.
        private const double CompileStartGraceSeconds = 3.0;

        private static int _activeWaits;

        /// <summary>
        /// True while at least one compile-wait is in flight. The MainThreadPump
        /// uses this to keep nudging the editor loop so compilation progresses
        /// promptly even when the Editor window is unfocused.
        /// </summary>
        public static bool HasActiveWaits => _activeWaits > 0;

        /// <summary>
        /// The merged outcome of the editor compiles that started at or after
        /// <paramref name="notBeforeUtc"/> (CompileHistory, survives domain reloads),
        /// or null. A re-sent call passes its original start time, so it gets the
        /// compile its first attempt caused — never another tool's or agent's.
        /// </summary>
        public static CompilationOutcome TryGetOutcomeSince(DateTime notBeforeUtc) => CompileHistory.Since(notBeforeUtc);

        private static bool IsBuildingPlayer()
        {
            try { return BuildPipeline.isBuildingPlayer; } catch { return false; }
        }

        /// <summary>Waits until no compile is running (bounded), keeping an unfocused editor ticking meanwhile.</summary>
        public static async Task WaitWhileCompilingAsync(int timeoutSeconds)
        {
            System.Threading.Interlocked.Increment(ref _activeWaits);
            try
            {
                var start = DateTime.UtcNow;
                while (EditorApplication.isCompiling && (DateTime.UtcNow - start).TotalSeconds < timeoutSeconds)
                    await Task.Delay(250);
            }
            finally { System.Threading.Interlocked.Decrement(ref _activeWaits); }
        }

        /// <summary>
        /// Waits (on the main thread, non-blocking) for the compilation this call
        /// caused and returns its compiler messages. Only a compile that STARTED at
        /// or after <paramref name="notBeforeUtc"/> counts (default: the re-sent
        /// call's original start, else now): a compile already running at entry is
        /// waited out but not reported, and player-build compiles are ignored. If
        /// no compilation starts within a grace period, one is requested when
        /// <paramref name="requestIfNoneStarts"/> — AssetDatabase.Refresh() alone
        /// does not reliably start compilation while the editor is unfocused. The
        /// wait is driven by async Task.Delay polling on Unity's
        /// SynchronizationContext (NOT EditorApplication.update, which can stop
        /// ticking entirely in an unfocused editor).
        /// </summary>
        public static async Task<CompilationOutcome> WaitForCompilationAsync(int timeoutSeconds = 120, bool requestIfNoneStarts = true, DateTime? notBeforeUtc = null)
        {
            var since = notBeforeUtc ?? ExecutionLedger.Resumed?.StartedUtc ?? DateTime.UtcNow;
            var outcome = new CompilationOutcome();
            var finished = false;
            var startedHere = false;

            System.Threading.Interlocked.Increment(ref _activeWaits);

            Action<object> onCompilationStarted = _ =>
            {
                if (IsBuildingPlayer()) return;
                startedHere = true;
                outcome.Errors.Clear();
                outcome.Warnings.Clear();
                outcome.Assemblies.Clear();
            };

            Action<string, CompilerMessage[]> onAssemblyFinished = (assembly, messages) =>
            {
                if (!startedHere || !CompileHistory.IsEditorOutput(assembly)) return;
                var failed = false;
                foreach (var m in messages)
                {
                    var entry = new Dictionary<string, object>
                    {
                        { "file", m.file },
                        { "line", m.line },
                        { "message", m.message }
                    };
                    if (m.type == CompilerMessageType.Error)
                    {
                        failed = true;
                        outcome.Errors.Add(entry);
                    }
                    else if (m.type == CompilerMessageType.Warning && outcome.Warnings.Count < MaxWarnings)
                    {
                        outcome.Warnings.Add(entry);
                    }
                }
                var name = System.IO.Path.GetFileNameWithoutExtension(assembly);
                if (!failed && !outcome.Assemblies.Contains(name)) outcome.Assemblies.Add(name);
            };

            Action<object> onCompilationFinished = _ =>
            {
                if (startedHere) finished = true;
            };

            CompilationPipeline.compilationStarted += onCompilationStarted;
            CompilationPipeline.compilationFinished += onCompilationFinished;
            CompilationPipeline.assemblyCompilationFinished += onAssemblyFinished;

            try
            {
                var start = DateTime.UtcNow;
                var lastBusy = start;
                DateTime? compileRequestedAt = null;

                while (!finished)
                {
                    await Task.Delay(250);
                    var now = DateTime.UtcNow;

                    if ((now - start).TotalSeconds > timeoutSeconds)
                    {
                        outcome.Compiled = startedHere;
                        outcome.Success = false;
                        outcome.Errors.Add(new Dictionary<string, object>
                        {
                            { "file", "" },
                            { "line", 0 },
                            { "message", $"Compilation did not finish within {timeoutSeconds}s" }
                        });
                        return outcome;
                    }

                    if (EditorApplication.isCompiling || startedHere)
                    {
                        lastBusy = now;
                        continue;
                    }

                    // Idle. A compile for this request may already have run — it
                    // started inside the caller's Refresh (before this wait
                    // subscribed) or before the domain reload this call resumed
                    // from. Report that one.
                    var recent = TryGetOutcomeSince(since);
                    if (recent != null) return recent;

                    if ((now - lastBusy).TotalSeconds < CompileStartGraceSeconds) continue;
                    if (requestIfNoneStarts && compileRequestedAt == null)
                    {
                        // Unfocused editors often don't start compiling from a
                        // Refresh alone — request it explicitly (same approach
                        // as Unity's own AI Assistant).
                        compileRequestedAt = now;
                        lastBusy = now;
                        CompilationPipeline.RequestScriptCompilation();
                        continue;
                    }

                    // Nothing compiled for this request. Ground truth (borrowed
                    // from the pipeline package's recompile_status fix): "nothing
                    // compiled" is NOT "success" when errors are still standing —
                    // a failed compile leaves the errors in place and suppresses
                    // the reload, so a no-op edit would otherwise read as clean.
                    if (EditorUtility.scriptCompilationFailed)
                    {
                        outcome.Success = false;
                        outcome.Errors.Add(new Dictionary<string, object>
                        {
                            { "file", "" },
                            { "line", 0 },
                            { "message", "Scripts still have compile errors from an earlier compilation (no new compile ran). Use read_console {filter:'error'} for the list." }
                        });
                    }
                    return outcome; // Compiled = false
                }

                outcome.Compiled = true;
                outcome.Success = outcome.Errors.Count == 0;
                return outcome;
            }
            finally
            {
                CompilationPipeline.compilationStarted -= onCompilationStarted;
                CompilationPipeline.compilationFinished -= onCompilationFinished;
                CompilationPipeline.assemblyCompilationFinished -= onAssemblyFinished;
                System.Threading.Interlocked.Decrement(ref _activeWaits);
            }
        }
    }
}

#endif
