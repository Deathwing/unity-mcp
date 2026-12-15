// LongOperations — the name of the blocking main-thread operation a tool is
// deliberately running (a player build, a platform switch) so the busy
// classifier (EditorBusy) reports "busy: build" instead of "stalled" while it
// waits. Volatile: written on the main thread, read from the relay thread.

#if UNITY_EDITOR

using System;
using System.Threading;

using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;

namespace UnityMCP
{
    internal static class LongOperations
    {
        private static readonly LongOperationSlot s_Slot = new LongOperationSlot();

        /// <summary>"" when nothing long-running is in progress; otherwise a short label such as "build".</summary>
        public static string Current { get => s_Slot.Current; set => s_Slot.Current = value; }

        /// <summary>How long the current operation has been running (0 when none).</summary>
        public static long ElapsedMs => s_Slot.ElapsedMs;

        /// <summary>Own a label until disposed; never close another owner or revive a disposed parent.</summary>
        public static IDisposable Scope(string label) => s_Slot.Scope(label);

        // Counted, not a flag: run_command awaits its code while manage_asset_store may import
        // too, and the first one to finish must not clear the signal for the other.
        private static int s_PackageImports;

        /// <summary>
        /// True while a .unitypackage import runs on the main thread (manage_asset_store
        /// import, or run_command code that calls ImportPackage). A Unity-drawn modal seen
        /// meanwhile is probably Unity's package trust prompt, whatever the editor language.
        /// </summary>
        public static bool PackageImport => Volatile.Read(ref s_PackageImports) > 0;

        /// <summary>Pair every call with <see cref="EndPackageImport"/> in a finally.</summary>
        public static void BeginPackageImport() => Interlocked.Increment(ref s_PackageImports);

        public static void EndPackageImport()
        {
            if (Interlocked.Decrement(ref s_PackageImports) < 0) Interlocked.Exchange(ref s_PackageImports, 0);
        }
    }
    /// <summary>Main-thread ownership with volatile text for background readers.</summary>
    internal sealed class LongOperationSlot
    {
        private volatile string _current = "";
        private int _sinceTick;
        private LabelScope _owner;

        public string Current
        {
            get => _current;
            set
            {
                _owner = null; // Even the same text is a new direct writer.
                SetLabel(value);
            }
        }

        public long ElapsedMs => string.IsNullOrEmpty(_current) ? 0 : unchecked(Environment.TickCount - Volatile.Read(ref _sinceTick));
        public IDisposable Scope(string label) => new LabelScope(this, label);

        private void SetLabel(string value)
        {
            if (!string.IsNullOrEmpty(value) && value != _current) Volatile.Write(ref _sinceTick, Environment.TickCount);
            _current = value ?? "";
        }

        private sealed class LabelScope : IDisposable
        {
            private readonly LongOperationSlot _slot;
            private readonly LabelScope _previousOwner;
            private readonly string _previousLabel;
            private int _disposed;

            public LabelScope(LongOperationSlot slot, string label)
            {
                _slot = slot;
                _previousOwner = slot._owner;
                _previousLabel = slot.Current;
                slot._owner = this;
                slot.SetLabel(label);
            }

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) != 0 || _slot._owner != this) return;
                var owner = _previousOwner;
                string label = _previousLabel;
                while (owner != null && Volatile.Read(ref owner._disposed) != 0)
                {
                    label = owner._previousLabel;
                    owner = owner._previousOwner;
                }
                _slot._owner = owner;
                _slot.SetLabel(label);
            }
        }
    }

    /// <summary>
    /// One main-thread-owned build scope. A different report cannot complete it;
    /// idle observation recovers a failed build that skipped postprocessing.
    /// </summary>
    internal sealed class BuildPipelineOperation : IDisposable
    {
        private readonly Func<string, IDisposable> _scopeFactory;
        private string _buildIdentity;
        private string _jobId;
        private IDisposable _scope;

        internal BuildPipelineOperation(Func<string, IDisposable> scopeFactory = null)
        {
            _scopeFactory = scopeFactory ?? LongOperations.Scope;
        }

        internal bool Active => _buildIdentity != null;

        internal void Started(string buildIdentity)
        {
            if (string.IsNullOrEmpty(buildIdentity)) throw new ArgumentException("A build identity is required.", nameof(buildIdentity));
            if (_buildIdentity == buildIdentity) return;
            // Unity starts one player build at a time. A new report can arrive
            // after an aborted build before the next idle Editor update.
            if (Active) Dispose();
            _buildIdentity = buildIdentity;
            _scope = _scopeFactory("build");
            _jobId = McpCancellation.CurrentRequestId;
            McpProgress.ReportJobPhase(_jobId, "Building player");
        }

        internal void Completed(string buildIdentity)
        {
            if (!Active || !string.Equals(_buildIdentity, buildIdentity, StringComparison.Ordinal)) return;
            McpProgress.ReportJobPhase(_jobId, "Finished player build postprocessing");
            Dispose();
        }

        internal void Observe(bool isBuildingPlayer)
        {
            if (!isBuildingPlayer) Dispose();
        }

        public void Dispose()
        {
            var scope = _scope;
            _scope = null;
            _buildIdentity = null;
            _jobId = null;
            scope?.Dispose();
        }
    }

    // Unity API reads stay on the main thread. The timer only reads the existing
    // volatile LongOperations label; it never polls BuildPipeline from a worker.
    [InitializeOnLoad]
    internal static class BuildPipelineActivity
    {
        internal static readonly BuildPipelineOperation Operation = new BuildPipelineOperation();

        static BuildPipelineActivity()
        {
            EditorApplication.update += Observe;
            AssemblyReloadEvents.beforeAssemblyReload += Operation.Dispose;
            EditorApplication.quitting += Operation.Dispose;
        }

        private static void Observe()
        {
            Operation.Observe(BuildPipeline.isBuildingPlayer);
        }
    }

    // Cover project and run_command builds as well as manage_build. Start before
    // other preprocessors can block, and finish after all ordinary postprocessors.
    internal sealed class BuildPipelineActivityStart : IPreprocessBuildWithReport
    {
        public int callbackOrder => int.MinValue;
        public void OnPreprocessBuild(BuildReport report) => BuildPipelineActivity.Operation.Started(report.summary.guid.ToString());
    }

    internal sealed class BuildPipelineActivityEnd : IPostprocessBuildWithReport
    {
        public int callbackOrder => int.MaxValue;
        public void OnPostprocessBuild(BuildReport report) => BuildPipelineActivity.Operation.Completed(report.summary.guid.ToString());
    }

}

#endif
