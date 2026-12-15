// McpCancellation — cooperative cancellation for tool calls.
//
// Unity's main thread cannot be aborted, so a running tool is never killed.
// Instead every tool call runs inside a call context carrying a
// CancellationToken; `unity_cancel` on an already-executing call cancels that
// token and a tool with cooperative checks stops at its next one — wait_for
// polls, batch op boundaries, execute_menu_item waits, input / profiler /
// record / test-run waits, and any run_command code that calls
// McpCancellation.ThrowIfCancellationRequested(); a tool without such a check
// runs to completion. The context flows through
// awaits (AsyncLocal rides the ExecutionContext), so async tools observe it
// after their continuations resume on the main thread. The token dies with
// the domain; CancelMarkers carries the cancel across a reload.

#if UNITY_EDITOR

using System;
using System.Threading;

namespace UnityMCP
{
    public static class McpCancellation
    {
        private sealed class CallContext
        {
            public string RequestId;
            public CancellationTokenSource Cts;
            public bool Detached;
            public string Tool;
        }

        private static readonly AsyncLocal<CallContext> s_Current = new AsyncLocal<CallContext>();

        /// <summary>Request id of the tool call executing on this logical flow, or null.</summary>
        public static string CurrentRequestId => s_Current.Value?.RequestId;

        /// <summary>Token of the current tool call (None outside a tool call).</summary>
        public static CancellationToken Token => s_Current.Value?.Cts?.Token ?? CancellationToken.None;

        public static bool IsCancellationRequested => Token.IsCancellationRequested;

        /// <summary>
        /// True when the current call runs as a detached job (unity_job): nobody
        /// waits on its response, so tools need not apply a response budget.
        /// </summary>
        public static bool IsDetached => s_Current.Value?.Detached ?? false;

        /// <summary>The top-level tool of the current call (a batch's nested ops see "batch").</summary>
        internal static string CurrentTool => s_Current.Value?.Tool;

        /// <summary>
        /// Cancels the current call's cooperative token later — e.g. from
        /// unity_job cancel after run_command's await budget ran out and the
        /// call itself is gone. Null outside a tool call.
        /// </summary>
        internal static Action CaptureCancel()
        {
            var cts = s_Current.Value?.Cts;
            if (cts == null) return null;
            return () => { try { cts.Cancel(); } catch (ObjectDisposedException) { } };
        }

        /// <summary>Throws OperationCanceledException when unity_cancel asked this call to stop.</summary>
        public static void ThrowIfCancellationRequested() => Token.ThrowIfCancellationRequested();

        /// <summary>
        /// Enter a call context for the duration of the synchronous part of a
        /// handler; async continuations keep the captured context on their own.
        /// Internal plumbing for MCPServer — tools never call this.
        /// </summary>
        internal static IDisposable Enter(string requestId, CancellationTokenSource cts, bool detached = false, string tool = null)
        {
            var previous = s_Current.Value;
            s_Current.Value = new CallContext { RequestId = requestId, Cts = cts, Detached = detached, Tool = tool };
            return new Scope(previous);
        }

        private sealed class Scope : IDisposable
        {
            private readonly CallContext _previous;
            private bool _disposed;
            public Scope(CallContext previous) { _previous = previous; }
            public void Dispose()
            {
                if (_disposed) return;
                _disposed = true;
                s_Current.Value = _previous;
            }
        }
    }
}

#endif
