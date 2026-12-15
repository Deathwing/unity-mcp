#if UNITY_EDITOR && UNITY_6000_0_OR_NEWER
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using UnityEditor;
using UnityEditor.Networking.PlayerConnection;
using UnityEditorInternal;
using UnityEngine.Networking.PlayerConnection;
using UnityEngine.Profiling;

namespace UnityMCP
{
    [InitializeOnLoad]
    internal sealed class StandaloneProfilerWindow
    {
        private static readonly Guid WireId = new Guid("6607c28b-59b6-4e42-9740-fab965883ce4");
        private static readonly MethodInfo Local = typeof(ProfilerDriver).GetMethod("IsIdentifierOnLocalhost", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static, null, new[] { typeof(int) }, null);
        internal sealed class Receipt
        {
            public int NativeId, Pid;
            public long Birth;
            public double Time;
            public bool Ambiguous;

            internal void Observe(int nativeId, int pid, long birth)
            {
                Ambiguous |= NativeId != nativeId || Pid != pid || Birth != birth;
            }
        }
        private static readonly Dictionary<string, Receipt> Receipts = new Dictionary<string, Receipt>();
        private static StandaloneProfilerWindow current;
        internal static bool Active => current != null;

        static StandaloneProfilerWindow()
        {
            EditorConnection.instance.Register(WireId, OnProof);
            AssemblyReloadEvents.beforeAssemblyReload += Shutdown;
            EditorApplication.quitting += Shutdown;
        }

        internal static bool ValidProof(string value) => value != null && value.Length == 64 &&
            value.All(c => (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f'));

        #if UNITY_EDITOR_WIN
        [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetProcessTimes(IntPtr handle, out long created, out long exited, out long kernel, out long user);

        [DllImport("iphlpapi.dll")]
        private static extern uint GetExtendedTcpTable(IntPtr table, ref int size, int sort, int family, int tableClass, uint reserved);

        // MIB_TCPROW_OWNER_PID. Ports are kept in the same network byte order for both rows.
        [StructLayout(LayoutKind.Sequential)]
        internal struct TcpRow
        {
            public uint State, LocalAddress, LocalPort, RemoteAddress, RemotePort, Pid;
        }

        internal static (uint, uint, uint, uint)? FindLoopbackPair(IList<TcpRow> rows, int editor, int player)
        {
            (uint, uint, uint, uint)? found = null;
            foreach (var a in rows)
            {
                if (a.State != 5 || a.Pid != editor || (a.LocalAddress & 255) != 127 ||
                    (a.RemoteAddress & 255) != 127 || a.LocalPort == 0 || a.RemotePort == 0) continue;
                foreach (var b in rows)
                {
                    if (b.State != 5 || b.Pid != player || a.LocalAddress != b.RemoteAddress ||
                        a.RemoteAddress != b.LocalAddress || a.LocalPort != b.RemotePort || a.RemotePort != b.LocalPort) continue;
                    if (found.HasValue) return null;
                    found = (a.LocalAddress, a.LocalPort, a.RemoteAddress, a.RemotePort);
                }
            }
            return found;
        }

        private (uint, uint, uint, uint)? directPair;
        private int editorPid;
        private double nextPairCheck;
        private bool directPairUnverified;
        private (uint, uint, uint, uint)? CurrentLoopbackPair()
        {
            int size = 0;
            // AF_INET, TCP_TABLE_OWNER_PID_CONNECTIONS. Unrelated connections can grow
            // the table between sizing and reading it; retry with the reported size.
            if (GetExtendedTcpTable(IntPtr.Zero, ref size, 0, 2, 4, 0) != 122) return null;
            for (int attempt = 0; attempt < 3 && size >= 4 && size <= 16 * 1024 * 1024; attempt++)
            {
                int capacity = size;
                IntPtr buffer = Marshal.AllocHGlobal(capacity);
                try
                {
                    uint status = GetExtendedTcpTable(buffer, ref size, 0, 2, 4, 0);
                    if (status == 122) continue;
                    if (status != 0) return null;
                    int count = Marshal.ReadInt32(buffer), stride = Marshal.SizeOf<TcpRow>();
                    if (count < 0 || count > (capacity - 4) / stride) return null;
                    var peers = new List<TcpRow>();
                    for (int i = 0; i < count; i++)
                    {
                        var row = Marshal.PtrToStructure<TcpRow>(IntPtr.Add(buffer, 4 + stride * i));
                        if (row.Pid == editorPid || row.Pid == pid) peers.Add(row);
                    }
                    return FindLoopbackPair(peers, editorPid, pid);
                }
                finally { Marshal.FreeHGlobal(buffer); }
            }
            return null;
        }
        #endif

        private static long ProcessBirth(Process player)
        {
#if UNITY_EDITOR_WIN
            if (!GetProcessTimes(player.Handle, out var created, out _, out _, out _))
                throw new InvalidOperationException("Windows could not verify process creation time.");
            return new DateTimeOffset(DateTime.FromFileTimeUtc(created)).ToUnixTimeMilliseconds();
#else
            return new DateTimeOffset(player.StartTime.ToUniversalTime()).ToUnixTimeMilliseconds();
#endif
        }

        private static long Birth(string value)
        {
            return DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var stamp)
                ? stamp.ToUnixTimeMilliseconds() : -1;
        }

        private static void OnProof(MessageEventArgs e)
        {
            if (e.data == null || e.data.Length > 1024) return;
            try
            {
                var args = MiniJSON.Deserialize(Encoding.UTF8.GetString(e.data)) as Dictionary<string, object>;
                if (args == null) return;
                string proof = ToolRegistry.GetString(args, "proof");
                if (!ValidProof(proof)) return;
                int pid = ToolRegistry.GetInt(args, "playerPid");
                long birth = Birth(ToolRegistry.GetString(args, "processStartedAt"));
                // The handshake cache expires independently. Keep observing the admitted
                // receipt for the whole capture, including duplicates arriving after ten seconds.
                if (current?.activeReceipt != null && current.proof == proof)
                {
                    current.activeReceipt.Observe(e.playerId, pid, birth);
                    return;
                }
                double now = EditorApplication.timeSinceStartup;
                foreach (var old in Receipts.Where(p => now - p.Value.Time > 10).Select(p => p.Key).ToArray()) Receipts.Remove(old);
                if (Receipts.TryGetValue(proof, out var prior))
                    prior.Observe(e.playerId, pid, birth);
                else if (Receipts.Count < 64)
                    Receipts.Add(proof, new Receipt { NativeId = e.playerId, Pid = pid, Birth = birth, Time = now });
            }
            catch (Exception) { /* Invalid wire data cannot establish an attachment. */ }
        }

        private static void Shutdown()
        {
            current?.Finish("editor_shutdown");
            EditorConnection.instance.Unregister(WireId, OnProof);
        }

        private readonly TaskCompletionSource<object> done = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly CancellationToken cancellation = McpCancellation.Token;
        private readonly Stopwatch clock = Stopwatch.StartNew();
        private readonly List<object> rows = new List<object>();
        private readonly List<object> stacks = new List<object>();
        private string proof, marker;
        private Receipt activeReceipt;
        private int pid, goal, seconds, target, originalTarget, nextFrame, markerCount, allocCount;
        private int firstObserved = -1, lastObserved = -1, inspected;
        private long birth;
        private bool gc, touched, selected, originalCpu, originalProfileEditor;
        private ProfilerMemoryRecordMode originalMemory;
        private Process process;
        private string snapshotPath;
        private ProfilerComparison.Builder comparison;

        internal static object Start(Dictionary<string, object> args)
        {
            var w = new StandaloneProfilerWindow {
                proof = ToolRegistry.GetString(args, "proof"), marker = ToolRegistry.GetString(args, "marker"),
                pid = ToolRegistry.GetInt(args, "playerPid"), birth = Birth(ToolRegistry.GetString(args, "processStartedAt")),
                goal = ToolRegistry.GetInt(args, "frames", 60), seconds = ToolRegistry.GetInt(args, "timeoutSeconds", 20),
                gc = ToolRegistry.GetBool(args, "gcCallStacks")
            };
            if (!ValidProof(w.proof) || w.pid < 1 || w.birth < 0 || w.goal < 1 || w.goal > 300 || w.seconds < 1 || w.seconds > 60 || (w.marker?.Length ?? 0) > 512)
                return ToolError.InvalidArgs("Expected exact player identity, 64-character lowercase hex proof, 1–300 frames and 1–60 seconds.");
            if (args.ContainsKey("snapshotPath"))
            {
                var error = ProfilerComparison.OutputPath(ToolRegistry.GetString(args, "snapshotPath"), out w.snapshotPath);
                if (error != null) return error;
                w.comparison = new ProfilerComparison.Builder();
            }
            if (Active || Busy())
                return ToolError.Make("PROFILER_BUSY", "Profiler is recording or has existing native frame history.", "Save and clear existing frames explicitly before capture.", false);
            try
            {
                w.process = Process.GetProcessById(w.pid);
                using (var editor = Process.GetCurrentProcess())
                    if (editor.Id == w.pid || ProcessBirth(w.process) != w.birth)
                        throw new InvalidOperationException();
            }
            catch (Exception)
            {
                w.process?.Dispose();
                return ToolError.InvalidArgs("The local process does not match the supplied PID and start time.");
            }
            current = w;
            EditorApplication.update += w.Tick;
            return w.done.Task;
        }

        private static bool Busy() => ProfilerSession.McpSessionActive || ProfilerDriver.enabled || ProfilerFrameData.HasFrames;

        private void Tick()
        {
            try
            {
                if (cancellation.IsCancellationRequested) { Finish("cancelled"); return; }
                if (process.HasExited) { Finish("player_exited"); return; }
                if (activeReceipt?.Ambiguous == true) { Finish("native_proof_mismatch"); return; }
                if (clock.Elapsed.TotalSeconds >= seconds) { Finish(touched ? "frame_timeout" : "native_proof_timeout"); return; }
                if (!touched)
                {
                    if (!Receipts.TryGetValue(proof, out var r)) return;
                    if (r.Ambiguous || r.Pid != pid || r.Birth != birth || EditorApplication.timeSinceStartup - r.Time > 10)
                    { Finish("native_proof_mismatch"); return; }
                    activeReceipt = r;
                    target = r.NativeId;
                    if (target == 0 || !EditorConnection.instance.ConnectedPlayers.Any(p => p.playerId == target))
                    { Finish("native_target_unavailable"); return; }
                    bool available = Local != null && (bool)Local.Invoke(null, new object[] { target }) &&
                        ProfilerDriver.GetAvailableProfilers().Contains(target) &&
                        (ProfilerDriver.connectedProfiler == target || ProfilerDriver.IsIdentifierConnectable(target));
#if UNITY_EDITOR_WIN
                    // A Direct IP session can be the selected and authenticated native peer while
                    // Unity omits it from discovery and reports it as non-local. Verify its OS connection.
                    if (!available && ProfilerDriver.connectedProfiler == target)
                    {
                        using (var editor = Process.GetCurrentProcess()) editorPid = editor.Id;
                        directPair = CurrentLoopbackPair();
                        available = directPair.HasValue;
                    }
#endif
                    if (!available) { Finish("native_target_unavailable"); return; }
                    if (Busy()) { Finish("profiler_busy"); return; }
                    originalTarget = ProfilerDriver.connectedProfiler;
                    originalProfileEditor = ProfilerDriver.profileEditor;
                    originalMemory = ProfilerDriver.memoryRecordMode;
                    originalCpu = ProfilerDriver.IsAreaEnabled(ProfilerArea.CPU);
                    touched = true;
                    if (originalTarget != target) ProfilerDriver.connectedProfiler = target;
                    if (ProfilerDriver.connectedProfiler != target) { Finish("target_selection_failed"); return; }
                    selected = true;
                    ProfilerDriver.SetAreaEnabled(ProfilerArea.CPU, true);
                    if (gc) ProfilerDriver.memoryRecordMode = originalMemory | ProfilerMemoryRecordMode.GCAlloc;
                    ProfilerDriver.enabled = true;
                    nextFrame = Math.Max(0, ProfilerDriver.lastFrameIndex + 1);
                    return;
                }
                if (!OwnsTarget() || !ProfilerDriver.enabled)
                { Finish("target_changed"); return; }
                int first = ProfilerDriver.firstFrameIndex;
                if (rows.Count > 0 && nextFrame < first) { Finish("frame_history_gap"); return; }
                int last = ProfilerDriver.lastFrameIndex;
                if (first < 0 || last < first) return;
                if (firstObserved < 0) firstObserved = first;
                lastObserved = last;
                nextFrame = ReadCursor(nextFrame, first, last, rows.Count);
                for (int n = 0; n < 4 && nextFrame <= last; n++, nextFrame++)
                {
                    inspected++;
                    if (!Read(nextFrame) && rows.Count > 0) { Finish("proof_frame_gap"); return; }
                    if (rows.Count == goal)
                    {
                        Finish(!string.IsNullOrEmpty(marker) && markerCount == 0 ? "requested_marker_missing" : "complete");
                        return;
                    }
                }
            }
            catch (Exception ex) { Finish("native_error", ex.Message); }
        }

        // Before the fresh challenge appears, buffered startup frames do not belong
        // to this window. Keep up with a producer that outruns the Editor's polls.
        internal static int ReadCursor(int cursor, int first, int last, int verified) =>
            Math.Max(Math.Max(cursor, first), verified == 0 ? last - 3 : first);

        internal static bool MatchesSample(int sampleId, int targetId, string dynamicName, string expectedName) =>
            sampleId >= 0 ? sampleId == targetId :
                expectedName != null && string.Equals(dynamicName, expectedName, StringComparison.Ordinal);

        internal static bool MatchesFrameProof(Unity.Collections.NativeArray<byte> nonce, string expected)
        {
            if (nonce.Length != expected.Length) return false;
            for (int i = 0; i < nonce.Length; i++)
                if (nonce[i] != (byte)expected[i]) return false;
            return true;
        }

        private bool Read(int index)
        {
            using (var raw = ProfilerDriver.GetRawFrameDataView(index, 0))
            {
                if (raw == null || !raw.valid) return false;
                if (raw.GetFrameMetaDataCount(WireId, 1) != 1) return false;
                var nonce = raw.GetFrameMetaData<byte>(WireId, 1, 0);
                if (!MatchesFrameProof(nonce, proof)) return false;
                const string proofMarker = "UnityMCP.PlayerWindow";
                int proofId = raw.GetMarkerId(proofMarker);
                int wanted = string.IsNullOrEmpty(marker) ? -1 : raw.GetMarkerId(marker);
                int alloc = raw.GetMarkerId("GC.Alloc");
                bool verified = false;
                int hits = 0, allocations = 0;
                double markerMs = 0;
                if (raw.sampleCount > 200000) throw new InvalidOperationException("Main-thread frame exceeds the sample scan limit.");
                var stackSamples = new List<int>();
                for (int i = 0; i < raw.sampleCount; i++)
                {
                    int id = raw.GetSampleMarkerId(i);
                    string dynamicName = id < 0 ? raw.GetSampleName(i) : null;
                    if (MatchesSample(id, proofId, dynamicName, proofMarker)) verified = true;
                    if (!string.IsNullOrEmpty(marker) && MatchesSample(id, wanted, dynamicName, marker)) { hits++; markerMs += raw.GetSampleTimeMs(i); }
                    if (alloc >= 0 && id == alloc)
                    {
                        allocations++;
                        if (gc && stacks.Count + stackSamples.Count < 8) stackSamples.Add(i);
                    }
                }
                if (!verified) return false;
                comparison?.AddFrame(index, raw);
                foreach (int sample in stackSamples)
                {
                    var addresses = new List<ulong>();
                    raw.GetSampleCallstack(sample, addresses);
                    if (addresses.Count > 0) stacks.Add(new { frameIndex = index, methods = addresses.Take(32).Select(a => raw.ResolveMethodInfo(a).methodName ?? a.ToString("x")).ToArray() });
                }
                markerCount += hits;
                allocCount += allocations;
                rows.Add(new { frameIndex = index, mainThreadFrameMs = raw.frameTimeMs, markerHits = hits, markerMs, gcAllocSamples = allocations });
                return true;
            }
        }

        private bool OwnsTarget(bool finalCheck = false)
        {
            if (ProfilerDriver.connectedProfiler != target) return false;
#if UNITY_EDITOR_WIN
            if (directPair.HasValue)
            {
                if (process.HasExited || !EditorConnection.instance.ConnectedPlayers.Any(p => p.playerId == target)) return false;
                double now = clock.Elapsed.TotalSeconds;
                if (finalCheck || now >= nextPairCheck)
                {
                    nextPairCheck = now + 0.5;
                    var observed = CurrentLoopbackPair();
                    directPairUnverified = !observed.HasValue;
                    return directPair.Equals(observed);
                }
            }
#endif
            return true;
        }

        private void Finish(string outcome, string detail = null)
        {
            EditorApplication.update -= Tick;
            Receipts.Remove(proof);
            var failures = new List<string>();
            void Restore(Action operation) { try { operation(); } catch (Exception ex) { failures.Add(ex.Message); } }
            bool ownsSelection = !selected;
            if (selected) Restore(() => ownsSelection = OwnsTarget(true));
            if (!ownsSelection)
            {
#if UNITY_EDITOR_WIN
                if (directPairUnverified)
                    failures.Add("The owned loopback connection could not be verified during restoration. The current Profiler settings were preserved.");
                else
#endif
                    failures.Add("The original Profiler target is no longer owned. Its current selection and recording settings were preserved.");
            }
            else if (touched)
            {
                Restore(() => ProfilerDriver.enabled = false);
                Restore(() => ProfilerDriver.memoryRecordMode = originalMemory);
                Restore(() => ProfilerDriver.SetAreaEnabled(ProfilerArea.CPU, originalCpu));
                Restore(() => { if (ProfilerDriver.connectedProfiler != originalTarget) ProfilerDriver.connectedProfiler = originalTarget; });
                Restore(() => { if (ProfilerDriver.profileEditor != originalProfileEditor) ProfilerDriver.profileEditor = originalProfileEditor; });
                Restore(() => {
                    if (ProfilerDriver.enabled || ProfilerDriver.connectedProfiler != originalTarget || ProfilerDriver.profileEditor != originalProfileEditor ||
                        ProfilerDriver.memoryRecordMode != originalMemory || ProfilerDriver.IsAreaEnabled(ProfilerArea.CPU) != originalCpu)
                        throw new InvalidOperationException("Profiler settings readback differs from the pre-capture state.");
                });
            }
            process?.Dispose();
            current = null;
            string saved = null;
            if (comparison != null && outcome == "complete" && failures.Count == 0)
            {
                try
                {
                    var mode = gc ? originalMemory | ProfilerMemoryRecordMode.GCAlloc : originalMemory;
                    ProfilerComparison.Save(comparison.Finish(mode.ToString()), snapshotPath);
                    saved = snapshotPath;
                }
                catch (Exception ex) { outcome = "snapshot_write_failed"; detail = ex.Message; }
            }
            done.TrySetResult(new { success = outcome == "complete" && failures.Count == 0, outcome, detail, playerPid = pid,
                snapshotPath = saved,
                threadScope = "main_thread", nativePlayerId = selected ? (int?)target : null, requestedFrames = goal, verifiedFrames = rows.Count, frames = rows,
                marker, markerHits = markerCount, gcAllocSamples = allocCount, gcCallStacksRequested = gc, gcCallStacks = stacks,
                nativeFirstFrameObserved = firstObserved, nativeLastFrameObserved = lastObserved, nativeFramesInspected = inspected,
                gcEvidence = !gc ? "not_requested" : rows.Count == 0 ? "no_verified_frames" : allocCount == 0 ? "no_alloc_samples" : stacks.Count == 0 ? "no_stack_data" : "stacks_observed",
                settingsRestored = failures.Count == 0, restorationErrors = failures });
        }
    }
}
#endif
