// PlayerBridge — NDJSON TCP bridge inside a development Player build.
//
// Inspired by Unity's com.unity.pipeline runtime component: a dev build
// exposes a localhost-only API so scripts and AI agents can pull live logs,
// query runtime state and invoke project-defined commands in a running game.
//
// Security model mirrors the Editor bridge: loopback-only listener, a random
// per-run session token written to a discovery file in the user's temp dir
// (created owner-only, mode 0600, on macOS and Linux: OwnerOnlyFile). Lines
// are bounded before any JSON is parsed: 4096 bytes until the hello has
// authenticated, 4 MiB after. Managed Release omits the runtime assembly.
// Other managed variants still require an Editor or native development player
// before any listener, token, discovery file or command table can be created.
//
// Discovery: one file PER PROCESS, unity-mcp-player.{productHash}.{pid}.port
// (JSON: port/token/pid/playerId/product/company/…, protocol 3 adds
// processStartedAt and executable). Two copies of the same build never
// overwrite each other, and a player deletes only its own file on exit. A
// force-killed player cannot, so the server verifies every file (handshake,
// OS process start time) and prunes the proven-dead ones; this bridge helps
// by touching its file every 10 s from a background thread (a heartbeat a
// dead process stops) and, once it holds a port, deleting other files that
// still claim that port. The old per-product file
// (unity-mcp-player.{productHash}.port) is still mirrored for servers that
// only scan that name — last starter wins there, and it is deleted only by
// the process whose token it holds. Discovery files are read without blocking
// and only up to 64 KB (ReadDiscoveryFile), because in a shared /tmp another
// account can create an entry under any of these names. playerId is the
// launch label `-mcpPlayerId <id>` (or the UNITY_MCP_PLAYER_ID environment
// variable), else "player-<pid>".
//
// Accept and handshake run on the thread pool, so a paused player (unfocused
// with Run In Background off, a long load) still answers the handshake and
// its listen backlog never fills. Commands still run on the main thread, and
// their results are serialized there too (see RunCommandAsync). The welcome is
// serialized once at start (the command table is fixed then), and every reply
// frame carries `timing`: queue wait, run time, frames spanned and
// serialization, so a slow call shows which layer took the time.
//
// Project code can expose its own commands (the [CliCommand] idea):
//
//   public static class MyCommands
//   {
//       [MCPPlayerCommand("give_coins", Description = "Grant coins to the player")]
//       public static object GiveCoins(Dictionary<string, object> args)
//       {
//           var amount = args.TryGetValue("amount", out var a) ? Convert.ToInt32(a) : 100;
//           Wallet.Add(amount);
//           return new Dictionary<string, object> { { "balance", Wallet.Balance } };
//       }
//   }
//
// Discovery is automatic (reflection over loaded assemblies); commands run on
// the main thread. A handler may return a Task / Task<T> to finish over later
// frames (the built-in UI/input/capture commands do); the bridge awaits it.
//
// The return value is sent as JSON data (JsonValue, on the main thread):
// dictionaries, lists/arrays, anonymous objects (`new { ok = true, rows }`),
// DTO classes and structs (their fields; no getter runs), Unity structs
// (Vector3 → {x,y,z}) and Unity objects ({name, type, instanceId} handles);
// other Unity engine classes (VisualElement, InputAction …) send their text
// form and scalar fields only. Every integral type is a number (uint counters
// included); integers beyond 2^53 are decimal strings. Cycles, depth beyond
// 64, results beyond ~8 MB and types without a JSON form become explicit
// "$truncated" / "$unsupported" markers; a result that still cannot be
// written comes back as PLAYER_RESULT_NOT_SERIALIZABLE (the command did run).
// A thrown
// exception is reported with its innermost cause, exceptionType, HResult and
// exceptionChain.

using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using UnityEngine;

using UnityMCP; // MiniJSON lives in the shared UnityMCP namespace

namespace UnityMCP.Runtime
{
    /// <summary>
    /// Marks a static method as a player-bridge command.
    /// Signature: static object MethodName(Dictionary&lt;string, object&gt; args)
    /// </summary>
    [AttributeUsage(AttributeTargets.Method)]
    public sealed class MCPPlayerCommandAttribute : Attribute
    {
        public string Name { get; }
        public string Description { get; set; } = "";
        /// <summary>
        /// The command only reads state (no side effects, answers synchronously), so it
        /// may be sampled on every captured frame as player_capture / player_capture_burst telemetry.
        /// </summary>
        public bool ReadOnly { get; set; }
        public MCPPlayerCommandAttribute(string name) => Name = name;
    }

    /// <summary>A command failure with a machine-readable code (sent as {error, code}).</summary>
    internal sealed class PlayerCommandException : Exception
    {
        public string Code { get; }
        public Dictionary<string, object> Details { get; }
        public PlayerCommandException(string code, string message, Dictionary<string, object> details = null) : base(message)
            => (Code, Details) = (code, details);
    }

    /// <summary>
    /// Loopback NDJSON bridge for development Player builds. Auto-starts in
    /// development builds only; never compiled into release players.
    /// </summary>
    public static class PlayerBridge
    {
        private const string Tag = "[UnityMCP.Player]";
        private const int DefaultPort = 52730;
        private const int MaxPortAttempts = 20;
        private const int ListenBacklog = 16;
        /// <summary>Longest request line after the handshake (the Editor bridge's request limit).</summary>
        internal const int MaxLineBytes = 4 * 1024 * 1024;
        /// <summary>Longest first line: a hello carries only the session token.</summary>
        internal const int MaxHelloLineBytes = 4096;

        /// <summary>How long a new connection may take to send its hello before it is closed, as in the Editor. Tests shorten it.</summary>
        internal static TimeSpan HelloTimeout = TimeSpan.FromSeconds(5);

        /// <summary>
        /// The request id of a line that did not parse, read from the text before `params`, where the
        /// server writes it (`{"type":"tool_call","id":...,"params":...}`), so an `id` inside params is never taken.
        /// </summary>
        private static readonly System.Text.RegularExpressions.Regex LeadingRequestId = new System.Text.RegularExpressions.Regex(
            @"""id""\s*:\s*""([A-Za-z0-9._-]{1,128})""", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

        internal static string RequestIdOfUnparsedLine(string line)
        {
            var head = line.Length > 512 ? line.Substring(0, 512) : line;
            var paramsAt = head.IndexOf("\"params\"", StringComparison.Ordinal);
            if (paramsAt >= 0) head = head.Substring(0, paramsAt);
            var match = LeadingRequestId.Match(head);
            return match.Success ? match.Groups[1].Value : null;
        }

        private const int LogBufferSize = 1000;
        /// <summary>Longest a main-thread command waits to be picked up before the caller is told the player loop is stalled.</summary>
        private const int MainThreadPickupMs = 15000;
        /// <summary>How often the discovery file is touched; servers treat a protocol-3 file quiet for 60 s as a dead player.</summary>
        internal const int HeartbeatMs = 10000;
        /// <summary>Consecutive accept failures after which the endpoint is torn down instead of advertised dead.</summary>
        internal const int MaxAcceptFailures = 30;
        internal const string PortFilePrefix = "unity-mcp-player.";
        internal const int ProtocolVersion = 3;
        // Keep this release number in sync with the package manifest (src/versions.test.ts).
        private const string PackageVersion = "1.6.3";

        private static TcpListener _listener;
        private static CancellationTokenSource _cts;
        private static string _sessionToken;
        private static DateTime? _processBirth;
        private static readonly Guid ProfilerProofMessage = new Guid("6607c28b-59b6-4e42-9740-fab965883ce4");
        private static string _profileProof;
        private static byte[] _profileMetadata;
        private static double _profileExpires;
        private static int _activePort;
        private static string _portFilePath;
        private static string _playerId;
        private static DateTime _startedUtc;
        private static double _uptimeAtStartSeconds;
        private static PlayerBridgeBehaviour _host;
        // Application.* is main-thread only; the welcome is written from the thread pool.
        private static string _productName, _companyName, _version, _platformName, _unityVersion;
        private static string _discoveryJson;
        private static Timer _heartbeat;
        private static string _heartbeatPath;
        private static readonly object _heartbeatLock = new object();
        private static readonly ConcurrentQueue<Action> _mainThreadQueue = new ConcurrentQueue<Action>();
        private static readonly ConcurrentQueue<Dictionary<string, object>> _logBuffer = new ConcurrentQueue<Dictionary<string, object>>();
        private static int _logCount;
        private static Dictionary<string, CommandInfo> _commands;

        // Main-thread facts mirrored for the socket threads (Application.* is main-thread only).
        private static volatile bool _isFocused = true;
        private static volatile bool _runInBackground;
        private static int _frameCount;
        private static long _lastFrameUtcTicks;
        private static int _mainThreadId = -1;

        private static readonly List<KeyValuePair<int, TaskCompletionSource<bool>>> _frameWaiters = new List<KeyValuePair<int, TaskCompletionSource<bool>>>();
        private static readonly List<KeyValuePair<int, TaskCompletionSource<bool>>> _lateWaiters = new List<KeyValuePair<int, TaskCompletionSource<bool>>>();
        private static readonly List<EndOfFrameJob> _endOfFrameJobs = new List<EndOfFrameJob>();

        /// <summary>Runs once per frame on the main thread while the bridge is up (input idle release, …).</summary>
        internal static event Action Tick;
        /// <summary>Runs when the bridge stops (application quit included): restore anything the commands changed.</summary>
        internal static event Action Stopping;

        private sealed class CommandInfo
        {
            public string Name;
            public string Description;
            public Func<Dictionary<string, object>, object> Handler;
            public bool RunsOffMainThread;
            public bool Builtin;
            public bool ReadOnly;
        }

        /// <summary>The call a main-thread command handler is running for (null outside one): its time budget and whether its client is still connected.</summary>
        internal sealed class CallContext
        {
            public int TimeoutMs;
            /// <summary>Time the call already spent before its handler ran (queue pickup).</summary>
            public double ElapsedMs;
            /// <summary>Cancelled when the client's connection closes (it stopped waiting).</summary>
            public CancellationToken ClientGone;
            /// <summary>The settle frames the command waits after its last event (its own default included), for the reply's timing; -1 = none.</summary>
            public int SettleFrames = -1;
        }

        /// <summary>Set on the main thread while a command handler runs.</summary>
        internal static CallContext CurrentCall { get; private set; }

        /// <summary>A registered command (null when unknown), for telemetry sampling.</summary>
        internal static PlayerCommandView FindCommand(string name)
        {
            if (string.IsNullOrEmpty(name) || _commands == null || !_commands.TryGetValue(name, out var c)) return null;
            return new PlayerCommandView { Name = c.Name, ReadOnly = c.ReadOnly, Builtin = c.Builtin, Handler = c.Handler };
        }

        /// <summary>Runs a coroutine on the bridge host; false when the bridge is stopped.</summary>
        internal static bool StartHostCoroutine(IEnumerator routine)
        {
            if (_host == null) return false;
            _host.StartCoroutine(routine);
            return true;
        }

        private sealed class EndOfFrameJob
        {
            public int DeadlineFrame;
            public TaskCompletionSource<object> Tcs;
            public Func<object> OnTimeout;
        }

#if !UNITY_EDITOR
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        private static void AutoStart()
        {
            if (!Debug.isDebugBuild) return;
            Start();
        }
#endif

        // Managed diagnostics do not grant native-player development privileges.
        internal static bool IsRuntimeAllowed(bool isEditor, bool nativeDevelopment) => isEditor || nativeDevelopment;

        public static string PlayerId => _playerId;
        internal static string FlightProcessStart => _processBirth?.ToString("o");
        public static int Port => _activePort;

        /// <summary>Starts the bridge (idempotent). Safe to call manually from project code.</summary>
        public static void Start()
        {
            if (!IsRuntimeAllowed(Application.isEditor, Debug.isDebugBuild)) return;
            if (_listener != null) return;

            var sessionToken = Guid.NewGuid().ToString("N");
            _sessionToken = sessionToken;
            var pid = System.Diagnostics.Process.GetCurrentProcess().Id;
            _playerId = ResolvePlayerId(Environment.GetCommandLineArgs(), Environment.GetEnvironmentVariable("UNITY_MCP_PLAYER_ID"), pid);
            _startedUtc = DateTime.UtcNow;
            _uptimeAtStartSeconds = Time.realtimeSinceStartupAsDouble;
            _processBirth = PlausibleProcessStart(ProcessStartedUtc(), _startedUtc, _uptimeAtStartSeconds);
            _productName = Application.productName;
            _companyName = Application.companyName;
            _version = Application.version;
            _platformName = Application.platform.ToString();
            _unityVersion = Application.unityVersion;
            _mainThreadId = Thread.CurrentThread.ManagedThreadId;
            RefreshMainThreadState();
            DiscoverCommands();
            var welcomeFrame = EncodeLine(WelcomeLine(pid, Application.buildGUID));
            Application.logMessageReceivedThreaded += CaptureLog;
            Application.quitting += Stop;

            // The preferred range first (predictable for firewall rules), then any free port:
            // the port is read from the discovery file, so several instances never collide.
            for (int attempt = 0; attempt <= MaxPortAttempts; attempt++)
            {
                int port = attempt < MaxPortAttempts ? DefaultPort + attempt : 0;
                try
                {
                    _cts = new CancellationTokenSource();
                    _listener = new TcpListener(IPAddress.Loopback, port);
                    _listener.Start(ListenBacklog);
                    _activePort = ((IPEndPoint)_listener.LocalEndpoint).Port;
                    _portFilePath = Path.Combine(Path.GetTempPath(), PortFileName(_companyName, _productName, pid));
                    // This process holds the port now, so any other record claiming it was left by a player
                    // that is gone (force-killed players never delete theirs) — and its token must not reach us.
                    RemoveStalePortClaims(Path.GetTempPath(), _activePort, _sessionToken);
                    WritePortFile(pid);
                    StartHeartbeat();

                    var go = new GameObject("UnityMCP.PlayerBridge") { hideFlags = HideFlags.HideAndDontSave };
                    UnityEngine.Object.DontDestroyOnLoad(go);
                    _host = go.AddComponent<PlayerBridgeBehaviour>();
                    go.AddComponent<PlayerBridgeLateBehaviour>();

                    var listener = _listener;
                    var ct = _cts.Token;
                    _ = Task.Run(() => AcceptClientsAsync(listener, sessionToken, welcomeFrame, ct));
                    Debug.Log($"{Tag} Listening on 127.0.0.1:{_activePort} (playerId {_playerId}, pid {pid})");
                    return;
                }
                catch (SocketException)
                {
                    try { _listener?.Stop(); } catch { }
                    _listener = null;
                }
                catch (Exception ex)
                {
                    // Never leave a bound port and a discovery file behind that promise an endpoint nobody serves.
                    Debug.LogWarning($"{Tag} Failed to start: {ex.Message}");
                    _cts?.Cancel();
                    try { _listener?.Stop(); } catch { }
                    _listener = null;
                    StopHeartbeat();
                    DeleteOwnFiles();
                    return;
                }
            }
            Debug.LogWarning($"{Tag} No free loopback port found");
        }

        public static void Stop()
        {
            if (_listener == null && _host == null && _portFilePath == null) return;
            try { Stopping?.Invoke(); }
            catch (Exception ex) { Debug.LogWarning($"{Tag} Cleanup on stop failed: {ex.Message}"); }
            _cts?.Cancel();
            try { _listener?.Stop(); } catch { }
            _listener = null;
            _profileProof = null;
            Application.logMessageReceivedThreaded -= CaptureLog;
            Application.quitting -= Stop;
            StopHeartbeat();
            DeleteOwnFiles();
            if (_host != null) UnityEngine.Object.Destroy(_host.gameObject);
            _host = null;
            CancelFrameWaiters();
            foreach (var j in _endOfFrameJobs) j.Tcs.TrySetCanceled();
            _endOfFrameJobs.Clear();
        }

        /// <summary>Cancels every pending WaitFrames / LateInFrame (bridge stop; tests end the calls they left waiting).</summary>
        internal static void CancelFrameWaiters()
        {
            var waiters = _frameWaiters.Concat(_lateWaiters).ToList();
            _frameWaiters.Clear();
            _lateWaiters.Clear();
            foreach (var w in waiters) w.Value.TrySetCanceled();
        }

        /// <summary>
        /// Completes every pending WaitFrames / LateInFrame as if its frame had come; returns how many (tests: edit mode
        /// advances no frame, so a call waiting for frames runs on only through this). A wait scheduled meanwhile stays
        /// for the next call.
        /// </summary>
        internal static int CompleteFrameWaiters()
        {
            var waiters = _frameWaiters.Concat(_lateWaiters).ToList();
            _frameWaiters.Clear();
            _lateWaiters.Clear();
            foreach (var w in waiters) w.Value.TrySetResult(true);
            return waiters.Count;
        }

        // ─── Discovery file ─────────────────────────────────────────

        /// <summary>FNV-1a of "company/product": groups the files of one build.</summary>
        internal static uint ProductHash(string company, string product)
        {
            var identity = company + "/" + product;
            uint hash = 2166136261;
            foreach (var c in identity) { hash ^= c; hash *= 16777619; }
            return hash;
        }

        internal static string PortFileName(string company, string product, int pid) =>
            $"{PortFilePrefix}{ProductHash(company, product):x8}.{pid}.port";

        /// <summary>The per-product file older servers scan (last starter wins, as before per-process files).</summary>
        private static string LegacyPortFilePath =>
            Path.Combine(Path.GetTempPath(), $"{PortFilePrefix}{ProductHash(_companyName, _productName):x8}.port");

        private static readonly System.Text.RegularExpressions.Regex DiscoveryFileName =
            new System.Text.RegularExpressions.Regex(@"^unity-mcp-player\.[0-9a-f]{8}(\.\d+)?\.port$");

        /// <summary>Discovery files longer than this are not read (the server's limit too); a record is well under 1 KB.</summary>
        internal const int MaxDiscoveryFileBytes = 64 * 1024;

        /// <summary>
        /// The text of a discovery file, or null when it is missing, unreadable or too long. Any account
        /// can create an entry under a discovery file's name in a shared /tmp, so the read never blocks
        /// (a FIFO answers at once), never follows a link and never reads more than
        /// <see cref="MaxDiscoveryFileBytes"/> on macOS and Linux (OwnerOnlyFile.ReadAtMost).
        /// </summary>
        internal static string ReadDiscoveryFile(string path) => OwnerOnlyFile.ReadAtMost(path, MaxDiscoveryFileBytes);

        /// <summary>
        /// Deletes the discovery files in <paramref name="dir"/> that claim <paramref name="port"/> with
        /// another token: the caller holds that port, so they were left by players that are gone. A file
        /// is deleted only if it still has the content that was judged (another player may rewrite it).
        /// Returns the deleted file names. Runs on the main thread at startup: every read goes through
        /// <see cref="ReadDiscoveryFile"/>, so an entry another account planted cannot stall it.
        /// </summary>
        internal static List<string> RemoveStalePortClaims(string dir, int port, string ownToken)
        {
            var removed = new List<string>();
            string[] files;
            try { files = Directory.GetFiles(dir, PortFilePrefix + "*"); }
            catch { return removed; }
            foreach (var file in files)
            {
                var name = Path.GetFileName(file);
                if (!DiscoveryFileName.IsMatch(name)) continue;
                try
                {
                    var text = ReadDiscoveryFile(file);
                    if (!(MiniJSON.Deserialize(text) is Dictionary<string, object> record)) continue;
                    if (!record.TryGetValue("port", out var p) || Convert.ToInt64(p) != port) continue;
                    if ((record.TryGetValue("token", out var t) ? t?.ToString() : null) == ownToken) continue;
                    if (ReadDiscoveryFile(file) != text) continue;
                    File.Delete(file);
                    removed.Add(name);
                }
                catch { /* unreadable, locked or already gone: leave it */ }
            }
            return removed;
        }

        /// <summary>The discovery record (protocol 3: with the OS process start time and executable, so servers can tell a reused pid).</summary>
        internal static Dictionary<string, object> DiscoveryRecord(int port, string token, int pid, string playerId, string product, string company,
            string version, string platform, string unityVersion, DateTime startedUtc, DateTime? processStartedUtc, string executable)
        {
            var record = new Dictionary<string, object>
            {
                { "port", port },
                { "token", token },
                { "pid", pid },
                { "playerId", playerId },
                { "product", product },
                { "company", company },
                { "version", version },
                { "platform", platform },
                { "unityVersion", unityVersion },
                { "startedAt", startedUtc.ToString("o") },
                { "protocol", ProtocolVersion }
            };
            if (processStartedUtc.HasValue) record["processStartedAt"] = processStartedUtc.Value.ToUniversalTime().ToString("o");
            if (!string.IsNullOrEmpty(executable)) record["executable"] = executable;
            return record;
        }

        /// <summary>When the OS started this process (null where the runtime cannot tell, e.g. some IL2CPP targets).</summary>
        private static DateTime? ProcessStartedUtc()
        {
            try
            {
                using (var process = System.Diagnostics.Process.GetCurrentProcess())
                {
#if UNITY_STANDALONE_WIN || UNITY_EDITOR_WIN
                    if (GetProcessTimes(process.Handle, out long created, out _, out _, out _))
                        return DateTime.FromFileTimeUtc(created);
#endif
                    return process.StartTime.ToUniversalTime();
                }
            }
            catch { return null; }
        }

#if UNITY_STANDALONE_WIN || UNITY_EDITOR_WIN
        [System.Runtime.InteropServices.DllImport("kernel32.dll")]
        private static extern bool GetProcessTimes(IntPtr process, out long created, out long exited, out long kernel, out long user);
#endif

        /// <summary>Largest gap allowed between the reported process start and the one implied by the engine's uptime.</summary>
        internal static readonly TimeSpan ProcessStartSlack = TimeSpan.FromMinutes(5);

        /// <summary>
        /// <paramref name="reportedUtc"/> when it agrees with the engine's own clock, else null. Servers compare
        /// processStartedAt with the OS creation time to tell a reused pid, so a default, epoch or
        /// time-zone-shifted value from the runtime must be left out (they fall back to startedAt).
        /// <paramref name="uptimeSeconds"/> is Time.realtimeSinceStartup at bridge start (negative: unknown).
        /// </summary>
        internal static DateTime? PlausibleProcessStart(DateTime? reportedUtc, DateTime bridgeStartedUtc, double uptimeSeconds)
        {
            if (!reportedUtc.HasValue) return null;
            var started = reportedUtc.Value;
            if (started.Year < 2000 || started > bridgeStartedUtc + TimeSpan.FromMinutes(1)) return null;
            try
            {
                if (uptimeSeconds >= 0 && (started - (bridgeStartedUtc - TimeSpan.FromSeconds(uptimeSeconds))).Duration() > ProcessStartSlack) return null;
            }
            catch { return null; } // an absurd uptime: nothing to vouch for the value
            return started;
        }

        private static string ExecutablePath()
        {
            try { return System.Diagnostics.Process.GetCurrentProcess().MainModule?.FileName; }
            catch { }
            try { var args = Environment.GetCommandLineArgs(); return args.Length > 0 ? args[0] : null; }
            catch { return null; }
        }

        /// <summary>
        /// One heartbeat: touch this player's discovery file, or rewrite it when it went missing (pruned
        /// while the process was suspended, temp cleaned). Returns "touched", "rewritten" or "foreign"
        /// (the name holds another record, or an entry that cannot be read, which is left alone).
        /// </summary>
        internal static string Heartbeat(string path, string token, string json, DateTime nowUtc)
        {
            if (!File.Exists(path))
            {
                WriteAtomically(path, json);
                return "rewritten";
            }
            var text = ReadDiscoveryFile(path);
            if (text == null || !text.Contains(token)) return "foreign";
            File.SetLastWriteTimeUtc(path, nowUtc);
            return "touched";
        }

        // A System.Threading.Timer, not the player loop: a paused player must keep its heartbeat.
        private static void StartHeartbeat()
        {
            lock (_heartbeatLock)
            {
                _heartbeat?.Dispose();
                _heartbeatPath = _portFilePath;
                var token = _sessionToken;
                var json = _discoveryJson;
                if (_heartbeatPath == null || json == null) return;
                _heartbeat = new Timer(_ =>
                {
                    lock (_heartbeatLock)
                    {
                        if (_heartbeatPath == null) return; // stopped while this tick was queued
                        try { Heartbeat(_heartbeatPath, token, json, DateTime.UtcNow); }
                        catch { /* temp dir briefly locked: the next tick retries */ }
                    }
                }, null, HeartbeatMs, HeartbeatMs);
            }
        }

        private static void StopHeartbeat()
        {
            lock (_heartbeatLock)
            {
                _heartbeatPath = null;
                _heartbeat?.Dispose();
                _heartbeat = null;
            }
        }

        /// <summary>
        /// Only this process's own files: another instance of the same build keeps its record. Runs on the
        /// main thread at quit, so the names (predictable, in a shared /tmp) are read through
        /// <see cref="ReadDiscoveryFile"/>: an entry another account put there cannot hang the quit.
        /// </summary>
        private static void DeleteOwnFiles()
        {
            if (_portFilePath == null) return;
            DeleteIfOwn(_portFilePath);
            DeleteIfOwn(LegacyPortFilePath);
            _portFilePath = null;
        }

        private static void DeleteIfOwn(string path)
        {
            try
            {
                var text = ReadDiscoveryFile(path);
                if (text != null && text.Contains(_sessionToken)) File.Delete(path);
            }
            catch { }
        }

        /// <summary>Letters, digits, '.', '_' and '-' only (max 64); null when nothing usable is left.</summary>
        internal static string SanitizePlayerId(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return null;
            var sb = new StringBuilder();
            foreach (var c in raw.Trim())
            {
                if (char.IsLetterOrDigit(c) || c == '.' || c == '_' || c == '-') sb.Append(c);
                if (sb.Length >= 64) break;
            }
            return sb.Length > 0 ? sb.ToString() : null;
        }

        /// <summary>-mcpPlayerId &lt;id&gt; / -mcpPlayerId=&lt;id&gt; on the command line, else the environment value, else "player-&lt;pid&gt;".</summary>
        internal static string ResolvePlayerId(string[] commandLine, string environmentValue, int pid)
        {
            const string flag = "-mcpPlayerId";
            if (commandLine != null)
            {
                for (int i = 0; i < commandLine.Length; i++)
                {
                    var a = commandLine[i] ?? "";
                    string value = null;
                    if (string.Equals(a, flag, StringComparison.OrdinalIgnoreCase) && i + 1 < commandLine.Length) value = commandLine[i + 1];
                    else if (a.StartsWith(flag + "=", StringComparison.OrdinalIgnoreCase)) value = a.Substring(flag.Length + 1);
                    var id = SanitizePlayerId(value);
                    if (id != null) return id;
                }
            }
            return SanitizePlayerId(environmentValue) ?? "player-" + pid;
        }

        private static void WritePortFile(int pid)
        {
            try
            {
                var json = MiniJSON.Serialize(DiscoveryRecord(_activePort, _sessionToken, pid, _playerId, _productName, _companyName,
                    _version, _platformName, _unityVersion, _startedUtc, _processBirth, ExecutablePath()));
                _discoveryJson = json;
                WriteAtomically(_portFilePath, json);
                // Mirror for MCP servers that only know the per-product name; newer servers dedupe
                // it by pid + port. Stop() deletes it only while it still holds this process's token.
                try { WriteAtomically(LegacyPortFilePath, json); } catch { }
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"{Tag} Could not write the discovery file: {ex.Message}");
            }
        }

        private static int _ownerOnlyWarned;

        /// <summary>
        /// Write-then-rename so a scanning server never reads a half-written file. The file holds the
        /// session token: on macOS and Linux it is created owner-only (mode 0600) before the token is
        /// written (OwnerOnlyFile). Where that is unavailable (libc cannot be bound), one warning is
        /// logged and the file is written with default permissions, so discovery keeps working.
        /// </summary>
        internal static void WriteAtomically(string path, string content) => WriteAtomically(path, content, OwnerOnlyFile.Write);

        internal static void WriteAtomically(string path, string content, Func<string, string, OwnerOnlyFile.Result> ownerOnly)
        {
            var result = ownerOnly(path, content);
            if (result == OwnerOnlyFile.Result.Written) return;
            if (result == OwnerOnlyFile.Result.Unavailable && Interlocked.Exchange(ref _ownerOnlyWarned, 1) == 0)
                Debug.LogWarning($"{Tag} The discovery file could not be created owner-only ({OwnerOnlyFile.UnavailableReason ?? "libc not found"}); " +
                    "it is written with default permissions, so other accounts on this machine may read its session token.");
            var tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllText(tmp, content);
            if (File.Exists(path)) File.Delete(path);
            File.Move(tmp, path);
        }

        /// <summary>Tests: the next unavailable owner-only write warns again.</summary>
        internal static void ResetOwnerOnlyWarning() => Interlocked.Exchange(ref _ownerOnlyWarned, 0);

        // ─── Log capture ────────────────────────────────────────────

        private static void CaptureLog(string message, string stackTrace, LogType type)
        {
            var entry = new Dictionary<string, object>
            {
                { "seq", Interlocked.Increment(ref _logCount) },
                { "time", DateTime.UtcNow.ToString("o") },
                { "type", type.ToString() },
                { "message", message.Length > 4000 ? message.Substring(0, 4000) : message }
            };
            if ((type == LogType.Error || type == LogType.Exception) && !string.IsNullOrEmpty(stackTrace))
                entry["stackTrace"] = stackTrace.Length > 2000 ? stackTrace.Substring(0, 2000) : stackTrace;
            _logBuffer.Enqueue(entry);
            PlayerFlightRecorder.Log(entry, type, FrameNow());
            while (_logBuffer.Count > LogBufferSize && _logBuffer.TryDequeue(out _)) { }
        }

        // ─── Command registry ───────────────────────────────────────

        // Match the Editor registry: Unity 6.6 excludes unloaded assemblies and
        // provides the supported snapshot API; older editors retain AppDomain.
        internal static IEnumerable<Assembly> LoadedAssemblies()
        {
#if UNITY_6000_6_OR_NEWER
            return UnityEngine.Assemblies.CurrentAssemblies.GetLoadedAssemblies();
#else
            return AppDomain.CurrentDomain.GetAssemblies();
#endif
        }

        private static void DiscoverCommands()
        {
            _commands = new Dictionary<string, CommandInfo>();

            // Built-ins
            AddBuiltin("player_profiler_proof", "Pair this standalone development player's native profiler stream with unity_profile_player.", ProfilerProof, runsOffMainThread: false);
            AddBuiltin("player_info", "Runtime status: playerId, pid, product, platform, scene, fps, uptime, resolution, window focus / Run In Background, which built-in UI / input / capture commands this build supports, and uiInputRoute (the EventSystem input module UI follows, with a warning when injected Input System input cannot reach the UI).", PlayerInfo, runsOffMainThread: false, readOnly: true);
            AddBuiltin("player_logs", "Recent console logs from the running player (ring buffer of last " + LogBufferSize + "). Params: count (int, default 50), afterSeq (int, only logs with seq > afterSeq), types (array of Log/Warning/Error/Exception/Assert).", PlayerLogs, runsOffMainThread: true, readOnly: true);
            AddBuiltin("player_network", "Temporary loss, jitter and disconnects on an opted-in MCPNetworkLink. Use unity_network_simulation.", MCPNetworkLink.Control, runsOffMainThread: false);
            AddBuiltin("player_network_status", "List registered simulated transport channels or read counters for channel.", MCPNetworkLink.Status, runsOffMainThread: false, readOnly: true);
            AddBuiltin("player_inspect", PlayerInspector.Description, PlayerInspector.Read, runsOffMainThread: false, readOnly: true);
            AddBuiltin("player_world", PlayerWorld.Description, PlayerWorld.Read, runsOffMainThread: false, readOnly: true);
            AddBuiltin("player_ui_events", UIEventTrace.Description, UIEventTrace.Command, runsOffMainThread: false);
            AddBuiltin("player_physics_events", PhysicsEventTrace.Description, PhysicsEventTrace.Command, runsOffMainThread: false);
            AddBuiltin("player_flight_recorder", PlayerFlightRecorder.Description, PlayerFlightRecorder.Command, runsOffMainThread: false);
            AddBuiltin("player_ui_query", PlayerUi.QueryDescription, PlayerUi.Query, runsOffMainThread: false, readOnly: true);
            AddBuiltin("player_ui_click", PlayerUi.ClickDescription, PlayerUi.Click, runsOffMainThread: false);
#if UNITY_MCP_HAS_UGUI
            AddBuiltin("player_ugui_query", PlayerUgui.ButtonQueryDescription, PlayerUgui.QueryButtons, runsOffMainThread: false, readOnly: true);
            AddBuiltin("player_ugui_click", PlayerUgui.ButtonClickDescription, PlayerUgui.ClickButton, runsOffMainThread: false);
#endif
            AddBuiltin("player_ui_scroll", PlayerUi.ScrollDescription, PlayerUi.Scroll, runsOffMainThread: false);
            AddBuiltin("player_ui_key", PlayerUi.KeyDescription, PlayerUi.Key, runsOffMainThread: false);
            AddBuiltin("player_ui_pointer", PlayerUi.PointerDescription, PlayerUi.Pointer, runsOffMainThread: false);
            AddBuiltin("player_input", PlayerInput.Description, PlayerInput.Run, runsOffMainThread: false);
            AddBuiltin("player_input_actions", PlayerActionDiagnostics.Description, PlayerActionDiagnostics.Run, runsOffMainThread: false, readOnly: true);
            AddBuiltin("player_capture", PlayerCapture.Description, PlayerCapture.Capture, runsOffMainThread: false);
            AddBuiltin("player_capture_offscreen", PlayerOffscreenCapture.Description, PlayerOffscreenCapture.Capture, runsOffMainThread: false);
            AddBuiltin("player_capture_burst", PlayerCaptureBurst.Description, PlayerCaptureBurst.Start, runsOffMainThread: false);

            // Project commands via [MCPPlayerCommand]
            var handlerType = typeof(Func<Dictionary<string, object>, object>);
            foreach (var assembly in LoadedAssemblies())
            {
                if (assembly.IsDynamic) continue;
                Type[] types;
                try { types = assembly.GetTypes(); }
                catch (ReflectionTypeLoadException ex) { types = ex.Types.Where(t => t != null).ToArray(); }
                catch { continue; }

                foreach (var type in types)
                {
                    if (!type.IsClass) continue;
                    foreach (var method in type.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static))
                    {
                        var attr = method.GetCustomAttribute<MCPPlayerCommandAttribute>();
                        if (attr == null) continue;
                        try
                        {
                            var handler = (Func<Dictionary<string, object>, object>)method.CreateDelegate(handlerType);
                            if (_commands.ContainsKey(attr.Name))
                            {
                                Debug.LogWarning($"{Tag} Duplicate player command '{attr.Name}' — keeping the first registration{(_commands[attr.Name].Builtin ? " (the built-in)" : "")}.");
                                continue;
                            }
                            _commands[attr.Name] = new CommandInfo
                            {
                                Name = attr.Name,
                                Description = attr.Description,
                                Handler = handler,
                                RunsOffMainThread = false,
                                ReadOnly = attr.ReadOnly
                            };
                        }
                        catch (Exception ex)
                        {
                            Debug.LogWarning($"{Tag} Failed to bind player command '{attr.Name}': {ex.Message}");
                        }
                    }
                }
            }
        }

        private static void AddBuiltin(string name, string description, Func<Dictionary<string, object>, object> handler, bool runsOffMainThread, bool readOnly = false)
        {
            Func<Dictionary<string, object>, object> dispatch = handler;
            if (PlayerFlightRecorder.IsInput(name))
                dispatch = args => PlayerFlightRecorder.Input(name, args, handler);
            _commands[name] = new CommandInfo { Name = name, Description = description, Handler = dispatch, RunsOffMainThread = runsOffMainThread, Builtin = true, ReadOnly = readOnly };
        }

        private static object ProfilerProof(Dictionary<string, object> args)
        {
            var proof = PlayerArgs.Str(args, "proof");
            if (proof == null || proof.Length != 64 || proof.Any(c => !(c >= '0' && c <= '9' || c >= 'a' && c <= 'f')))
                throw new PlayerCommandException("INVALID_ARGS", "Expected a 64-character lowercase hex proof.");
            var action = PlayerArgs.Str(args, "action", "arm");
            if (action != "arm" && action != "stop")
                throw new PlayerCommandException("INVALID_ARGS", "Expected profiler proof action arm or stop.");
            if (action == "stop")
            {
                if (_profileProof == proof) _profileProof = null;
                return new { stopped = true };
            }
            int pid;
            using (var process = System.Diagnostics.Process.GetCurrentProcess()) pid = process.Id;
            var started = _processBirth?.ToString("o");
            if (Application.isEditor || !Debug.isDebugBuild || started == null ||
                PlayerArgs.IntStrict(args, "playerPid", 0, 1, int.MaxValue) != pid ||
                PlayerArgs.Str(args, "processStartedAt") != started)
                throw new PlayerCommandException("PLAYER_IDENTITY_MISMATCH", "The selected standalone development process and birth must match.");
            var duration = PlayerArgs.IntStrict(args, "timeoutSeconds", 20, 1, 60);
            if (_profileProof != null && Time.realtimeSinceStartupAsDouble < _profileExpires)
                throw new PlayerCommandException("PLAYER_PROFILER_BUSY", "Another capture owns this player's profiler marker.");
            var connection = UnityEngine.Networking.PlayerConnection.PlayerConnection.instance;
            var receipt = new Dictionary<string, object> { { "playerPid", pid }, { "processStartedAt", started }, { "proof", proof } };
            if (!connection.isConnected || !connection.TrySend(ProfilerProofMessage, Encoding.UTF8.GetBytes(MiniJSON.Serialize(receipt))))
                throw new PlayerCommandException("NATIVE_PLAYER_CONNECTION_REQUIRED", "Connect this development player's native PlayerConnection to the intended Unity Editor (Autoconnect Profiler), then retry.");
            _profileProof = proof;
            _profileMetadata = Encoding.ASCII.GetBytes(proof);
            _profileExpires = Time.realtimeSinceStartupAsDouble + duration + 10;
            return receipt;
        }

        private static object PlayerInfo(Dictionary<string, object> args)
        {
            var scene = UnityEngine.SceneManagement.SceneManager.GetActiveScene();
            return new Dictionary<string, object>
            {
                { "playerId", _playerId },
                { "pid", System.Diagnostics.Process.GetCurrentProcess().Id },
                { "port", _activePort },
                { "product", Application.productName },
                { "company", Application.companyName },
                { "version", Application.version },
                { "unityVersion", Application.unityVersion },
                { "platform", Application.platform.ToString() },
                { "activeScene", scene.name },
                { "activeScenePath", scene.path },
                { "timeSinceStartup", Time.realtimeSinceStartup },
                { "frameCount", Time.frameCount },
                { "fps", Time.smoothDeltaTime > 0 ? Math.Round(1.0 / Time.smoothDeltaTime, 1) : 0 },
                { "targetFrameRate", Application.targetFrameRate },
                { "screenWidth", Screen.width },
                { "screenHeight", Screen.height },
                { "isPaused", Time.timeScale == 0f },
                { "timeScale", Time.timeScale },
                { "isFocused", Application.isFocused },
                { "runInBackground", Application.runInBackground },
                { "window", PlayerWindow.Describe() },
                { "uiInputRoute", UiInputRoute.Describe() },
                { "systemMemoryMB", SystemInfo.systemMemorySize },
                { "graphicsDevice", SystemInfo.graphicsDeviceName },
                { "graphicsDeviceType", SystemInfo.graphicsDeviceType.ToString() },
                { "features", new Dictionary<string, object>
                    {
                        { "uiToolkit", PlayerUi.Available },
                        { "ugui", PlayerUgui.Available },
                        { "inputSystem", PlayerInput.Available },
                        { "screenCaptureModule", PlayerCapture.ScreenCaptureModule },
                        { "imageConversionModule", PlayerCapture.ImageConversionModule },
                        { "captureTelemetry", true },
                        { "captureBurst", true },
                        { "uiKeyTypeText", PlayerUi.Available },
                        { "inputKeysSet", PlayerInput.Available },
                        { "inputGamepad", PlayerInput.Available },
                        { "inputActionDiagnostics", PlayerActionDiagnostics.Available },
                        { "runtimeInspection", true },
                        { "replyTiming", true }
                    }
                }
            };
        }

        private static object PlayerLogs(Dictionary<string, object> args)
        {
            int count = 50;
            if (args != null && args.TryGetValue("count", out var c))
                try { count = Math.Max(1, Math.Min(LogBufferSize, Convert.ToInt32(c))); } catch { }
            long afterSeq = -1;
            if (args != null && args.TryGetValue("afterSeq", out var a))
                try { afterSeq = Convert.ToInt64(a); } catch { }
            HashSet<string> typeFilter = null;
            if (args != null && args.TryGetValue("types", out var t) && t is List<object> typeList)
                typeFilter = new HashSet<string>(typeList.Select(x => x?.ToString()), StringComparer.OrdinalIgnoreCase);

            var snapshot = _logBuffer.ToArray();
            var filtered = snapshot
                .Where(e => afterSeq < 0 || Convert.ToInt64(e["seq"]) > afterSeq)
                .Where(e => typeFilter == null || typeFilter.Contains(e["type"]?.ToString()))
                .ToList();
            var tail = filtered.Skip(Math.Max(0, filtered.Count - count)).Cast<object>().ToList();
            return new Dictionary<string, object>
            {
                { "logs", tail },
                { "totalCaptured", _logCount },
                { "returned", tail.Count }
            };
        }

        internal static List<object> GetCommandMetadata()
        {
            return _commands.Values
                .Select(c => (object)new Dictionary<string, object>
                {
                    { "name", c.Name },
                    { "description", c.Description },
                    { "builtin", c.Builtin },
                    { "readOnly", c.ReadOnly }
                })
                .ToList();
        }

        /// <summary>The welcome frame (identity and every command with its description, tens of KB in a large project).</summary>
        private static string WelcomeLine(int pid, string buildGuid) => MiniJSON.Serialize(new Dictionary<string, object>
        {
            { "type", "welcome" },
            { "product", _productName },
            { "playerId", _playerId },
            { "pid", pid },
            { "packageVersion", PackageVersion },
            { "buildGuid", buildGuid },
            { "applicationVersion", _version },
            { "protocol", ProtocolVersion },
            { "unityVersion", _unityVersion },
            { "platform", _platformName },
            { "commands", GetCommandMetadata() }
        });

        // ─── TCP server ─────────────────────────────────────────────

        /// <summary>Delay before retrying after <paramref name="consecutiveFailures"/> failed accepts, or -1 to give up.</summary>
        internal static int AcceptRetryDelayMs(int consecutiveFailures) =>
            consecutiveFailures > MaxAcceptFailures ? -1 : Math.Min(2000, 50 << Math.Min(Math.Max(consecutiveFailures, 1) - 1, 6));

        // Runs on the thread pool (Task.Run + ConfigureAwait(false)): accepting and the handshake never
        // wait for the player loop, so a paused player still answers and its backlog never fills.
        private static async Task AcceptClientsAsync(TcpListener listener, string sessionToken, byte[] welcomeFrame, CancellationToken ct)
        {
            var failures = 0;
            while (!ct.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await listener.AcceptTcpClientAsync().ConfigureAwait(false);
                    failures = 0;
                }
                catch (ObjectDisposedException) { break; }
                catch (Exception ex)
                {
                    if (ct.IsCancellationRequested) break;
                    // A transient failure (a connection reset before it was accepted, a handle limit)
                    // must not end the loop for good while the discovery file still advertises the port.
                    var delay = AcceptRetryDelayMs(++failures);
                    if (delay < 0) break;
                    Debug.LogWarning($"{Tag} Accepting a connection failed ({ex.GetType().Name}: {ex.Message}); retrying in {delay} ms.");
                    try { await Task.Delay(delay, ct).ConfigureAwait(false); }
                    catch (OperationCanceledException) { break; }
                    continue;
                }
                _ = HandleClientAsync(client, sessionToken, welcomeFrame, ct);
            }
            // Stop() cancels first. Ending any other way would leave a port and a discovery file that
            // promise an endpoint nobody serves: release both so servers stop routing here.
            if (!ct.IsCancellationRequested) AbandonEndpoint(listener, failures);
        }

        private static void AbandonEndpoint(TcpListener listener, int failures)
        {
            Debug.LogWarning($"{Tag} The bridge stopped accepting connections{(failures > 0 ? $" after {failures} consecutive failures" : "")}; " +
                "its discovery file is removed. Call PlayerBridge.Stop() then Start() to bring it back.");
            try { listener.Stop(); } catch { }
            StopHeartbeat();
            DeleteOwnFiles();
        }

        internal static async Task HandleClientAsync(TcpClient client, string sessionToken, byte[] welcomeFrame, CancellationToken ct)
        {
            var writeLock = new SemaphoreSlim(1, 1);
            var authenticated = false;
            // Cancelled when this client disconnects: a long command (a capture burst) stops
            // instead of working on for a caller that gave up.
            var connection = new CancellationTokenSource();

            try
            {
                // Each frame is written whole and answered: Nagle's algorithm would only hold the last segment back.
                client.NoDelay = true;
                var stream = client.GetStream();
                // Bounded before the handshake as the Editor's hello is, and after it as the Editor's requests are.
                var reader = new PlayerLineReader(stream, new UTF8Encoding(false, true), MaxHelloLineBytes);
                // A connection that sends no hello (or only empty lines) is closed, so idle sockets cannot pile up.
                using var helloDeadline = new CancellationTokenSource(HelloTimeout);
                using var abortHello = helloDeadline.Token.Register(() => { try { client.Close(); } catch { } });
                while (!ct.IsCancellationRequested && client.Connected)
                {
                    var read = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                    if (read.Status == PlayerLineReader.ReadStatus.EndOfStream) break;
                    if (read.Status != PlayerLineReader.ReadStatus.Success)
                    {
                        Debug.LogWarning(read.Status == PlayerLineReader.ReadStatus.TooLong
                            ? $"{Tag} Closed a connection: a line was longer than {reader.MaxLineBytes} bytes{(authenticated ? "" : " before the handshake")}."
                            : $"{Tag} Closed a connection: a line was not valid UTF-8.");
                        break;
                    }
                    var trimmed = read.Line.Trim();
                    if (trimmed.Length == 0) continue;

                    Dictionary<string, object> msg;
                    string parseError = null;
                    try { msg = MiniJSON.Deserialize(trimmed) as Dictionary<string, object>; }
                    catch (Exception ex) { msg = null; parseError = ex.Message; } // malformed, or nested deeper than MiniJSON.MaxDepth

                    if (!authenticated)
                    {
                        var helloType = msg != null && msg.TryGetValue("type", out var ht) ? ht?.ToString() : null;
                        var token = msg != null && msg.TryGetValue("token", out var tok) ? tok?.ToString() : null;
                        if (helloType != "hello" || token != sessionToken)
                        {
                            Debug.LogWarning($"{Tag} Rejected connection: bad handshake");
                            break;
                        }
                        authenticated = true;
                        helloDeadline.CancelAfter(Timeout.Infinite);
                        reader.MaxLineBytes = MaxLineBytes;
                        await WriteFrameAsync(stream, writeLock, welcomeFrame, ct).ConfigureAwait(false);
                        continue;
                    }

                    if (msg == null)
                    {
                        // Answered, so the caller learns at once that the command never ran instead of waiting out its timeout.
                        if (parseError != null)
                            await WriteLineAsync(stream, writeLock, MiniJSON.Serialize(new Dictionary<string, object>
                            {
                                { "id", RequestIdOfUnparsedLine(trimmed) },
                                { "error", "Request is not valid JSON: " + parseError },
                                { "code", "INVALID_REQUEST" }
                            }), ct).ConfigureAwait(false);
                        continue;
                    }
                    var type = msg.TryGetValue("type", out var tv) ? tv?.ToString() : null;

                    if (type == "ping")
                    {
                        var id = msg.TryGetValue("id", out var pi) ? pi?.ToString() : null;
                        await WriteLineAsync(stream, writeLock, MiniJSON.Serialize(new Dictionary<string, object>
                        {
                            { "type", "pong" }, { "id", id }
                        }), ct).ConfigureAwait(false);
                        continue;
                    }

                    if (type == "tool_call")
                    {
                        var id = msg.TryGetValue("id", out var iv) ? iv?.ToString() : null;
                        var tool = msg.TryGetValue("tool", out var tl) ? tl?.ToString() : null;
                        var @params = msg.TryGetValue("params", out var pv) ? pv as Dictionary<string, object> : null;
                        var timeoutMs = 30000;
                        if (msg.TryGetValue("timeoutMs", out var tmo)) try { timeoutMs = Convert.ToInt32(tmo); } catch { }
                        _ = ProcessCommandAsync(id, tool, @params ?? new Dictionary<string, object>(), timeoutMs, stream, writeLock, ct, connection.Token);
                    }
                }
            }
            catch { /* client gone */ }
            finally
            {
                try { connection.Cancel(); } catch { }
                try { client.Close(); } catch { }
            }
        }

        private static async Task ProcessCommandAsync(string id, string tool, Dictionary<string, object> args, int timeoutMs, NetworkStream stream, SemaphoreSlim writeLock, CancellationToken ct,
            CancellationToken clientGone = default)
        {
            var received = System.Diagnostics.Stopwatch.StartNew();
            string reply;
            if (string.IsNullOrEmpty(tool) || _commands == null || !_commands.TryGetValue(tool, out var command))
            {
                reply = new CommandTiming(received).Reply(id, new Dictionary<string, object>
                {
                    { "id", id },
                    { "error", $"Unknown player command: {tool}. Available: {string.Join(", ", _commands?.Keys ?? Enumerable.Empty<string>())}" }
                }, args);
            }
            else
            {
                // Built-ins bound long holds / gestures by it: once picked up a command runs to completion, even after the caller gave up.
                if (command.Builtin) args[PlayerArgs.TimeoutKey] = timeoutMs;
                // Project commands return arbitrary objects: they are normalized to JSON data (JsonValue).
                // Built-ins already return JSON data (and large capture strings), so they pass as-is.
                reply = await RunCommandAsync(id, command.Handler, command.RunsOffMainThread, args, timeoutMs, ct, normalize: !command.Builtin, received: received, clientGone: clientGone).ConfigureAwait(false);
            }

            try
            {
                await WriteLineAsync(stream, writeLock, reply, ct).ConfigureAwait(false);
            }
            catch { /* client gone */ }
        }

        /// <summary>
        /// Runs one command and returns its reply line. A main-thread command's result is normalized on the
        /// main thread as well, and so is the awaited result of a returned Task: normalizing enumerates lazy
        /// sequences and reads Unity objects (main-thread only), so a handler may return a LINQ query over
        /// scene objects. Only the waits stay on the calling (pool) thread; the normalized data is written there.
        /// The line carries the call's timing (CommandTiming).
        /// </summary>
        internal static async Task<string> RunCommandAsync(string id, Func<Dictionary<string, object>, object> handler, bool runsOffMainThread,
            Dictionary<string, object> args, int timeoutMs, CancellationToken ct, bool normalize = true,
            System.Diagnostics.Stopwatch received = null, CancellationToken clientGone = default)
        {
            var timing = new CommandTiming(received);
            object payload;
            try
            {
                object result;
                if (runsOffMainThread)
                {
                    timing.Started(onMainThread: false);
                    result = handler(args);
                    if (normalize && !(result is Task)) result = NormalizeResult(result);
                }
                else
                {
                    var tcs = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
                    // 0 = queued, 1 = running, 2 = abandoned: a command the caller gave up on
                    // must never run later (a stale click or key press when frames resume).
                    var state = 0;
                    _mainThreadQueue.Enqueue(() =>
                    {
                        if (Interlocked.CompareExchange(ref state, 1, 0) != 0) return;
                        var call = new CallContext { TimeoutMs = timeoutMs, ElapsedMs = timing.ElapsedMs, ClientGone = clientGone };
                        try
                        {
                            timing.Started(onMainThread: true);
                            CurrentCall = call;
                            var raw = handler(args);
                            var value = normalize && !(raw is Task) ? NormalizeResult(raw) : raw;
                            // Before the result is handed over: the reply is written from another thread.
                            timing.SettleFrames = call.SettleFrames;
                            if (!(raw is Task)) timing.Ended();
                            tcs.TrySetResult(value);
                        }
                        catch (Exception ex)
                        {
                            timing.SettleFrames = call.SettleFrames;
                            timing.Ended();
                            tcs.TrySetException(ex);
                        }
                        finally { CurrentCall = null; }
                    });
                    var pickupMs = Math.Max(1000, Math.Min(MainThreadPickupMs, timeoutMs - 1000));
                    var first = await Task.WhenAny(tcs.Task, Task.Delay(pickupMs, ct)).ConfigureAwait(false);
                    if (first != tcs.Task && Interlocked.CompareExchange(ref state, 2, 0) == 0)
                    {
                        timing.NeverPickedUp();
                        throw new PlayerCommandException("PLAYER_MAIN_THREAD_STALLED", StalledMessage(pickupMs));
                    }
                    result = await tcs.Task.ConfigureAwait(false);
                }
                // Any Task (Task<T> of a value or DTO type included) is awaited for its result.
                if (result is Task pending)
                {
                    await pending.ConfigureAwait(false);
                    result = JsonValue.TaskResult(pending);
                    if (normalize) result = await NormalizeOnMainThreadAsync(result, timeoutMs).ConfigureAwait(false);
                }
                payload = ReplyPayload(id, result);
            }
            catch (Exception ex) { payload = ErrorPayload(id, ex); }
            return timing.Reply(id, payload, args);
        }

        private static Dictionary<string, object> ReplyPayload(string id, object result) => new Dictionary<string, object> { { "id", id }, { "result", result } };

        /// <summary>The {id, result} line; a result that cannot be written becomes a coded error instead of no reply at all.</summary>
        internal static string SerializeReply(string id, object result) => SerializePayload(id, ReplyPayload(id, result));

        /// <summary>Time.frameCount on the main thread; on another thread the frame whose Update ran last (Time is main-thread only).</summary>
        private static int FrameNow() =>
            Thread.CurrentThread.ManagedThreadId == Volatile.Read(ref _mainThreadId) ? Time.frameCount : Volatile.Read(ref _frameCount);

        /// <summary>
        /// One call's timing on the player, sent as the reply frame's `timing` (PlayerReplyTiming): queuedMs (receipt →
        /// main-thread pickup), runMs (pickup → result ready, awaited frames included), startFrame / endFrame / frames,
        /// settleFrames, serializeMs and startRealtime (Time.realtimeSinceStartup at pickup).
        /// </summary>
        private sealed class CommandTiming
        {
            private readonly System.Diagnostics.Stopwatch m_Clock;
            private double m_QueuedMs = -1, m_RunMs = -1, m_StartRealtime = -1;
            private int m_StartFrame = -1, m_EndFrame = -1;
            private bool m_NeverRan;
            /// <summary>What the command reported through CallContext.SettleFrames (-1: the requested value, if any).</summary>
            public int SettleFrames = -1;

            public CommandTiming(System.Diagnostics.Stopwatch received) => m_Clock = received ?? System.Diagnostics.Stopwatch.StartNew();

            public double ElapsedMs => m_Clock.Elapsed.TotalMilliseconds;

            public void Started(bool onMainThread)
            {
                m_QueuedMs = ElapsedMs;
                m_StartFrame = onMainThread ? Time.frameCount : Volatile.Read(ref _frameCount);
                if (onMainThread) m_StartRealtime = Time.realtimeSinceStartupAsDouble;
            }

            /// <summary>The main thread never picked the command up (PLAYER_MAIN_THREAD_STALLED): queuedMs is the time it waited.</summary>
            public void NeverPickedUp()
            {
                m_QueuedMs = ElapsedMs;
                m_NeverRan = true;
            }

            /// <summary>A main-thread command finished synchronously (or threw): its frame, read where it ran.</summary>
            public void Ended()
            {
                m_RunMs = ElapsedMs - m_QueuedMs;
                m_EndFrame = Time.frameCount;
            }

            /// <summary>The serialized frame with its timing; a payload that cannot be written becomes the coded error SerializePayload makes.</summary>
            public string Reply(string id, object payload, Dictionary<string, object> args)
            {
                // A Task result ends here, when its value is ready to be written.
                var runMs = m_RunMs >= 0 ? m_RunMs : m_QueuedMs >= 0 && !m_NeverRan ? ElapsedMs - m_QueuedMs : -1;
                var endFrame = m_EndFrame >= 0 ? m_EndFrame : m_StartFrame >= 0 ? FrameNow() : -1;
                var serialize = System.Diagnostics.Stopwatch.StartNew();
                var line = SerializePayload(id, payload);
                var serializeMs = serialize.Elapsed.TotalMilliseconds;
                var settle = SettleFrames >= 0 ? SettleFrames : PlayerReplyTiming.RequestedSettleFrames(args);
                return PlayerReplyTiming.AppendMember(line, "timing",
                    MiniJSON.Serialize(PlayerReplyTiming.Json(m_QueuedMs, runMs, serializeMs, m_StartFrame, endFrame, settle, m_StartRealtime)));
            }
        }

        /// <summary>
        /// A project command's return value as JSON data (anonymous objects, DTOs, Unity
        /// structs, uint counters …). The whole value goes over the socket and back to the
        /// agent, so it is capped at ~8 MB / 250 000 values (explicit markers beyond).
        /// </summary>
        internal static object NormalizeResult(object result) =>
            new JsonValue { MaxDepth = 64, MaxElements = 100_000, MaxNodes = 250_000, MaxBytes = 8L * 1024 * 1024 }.ToJson(result);

        /// <summary>Normalizes an awaited result on the main thread (Unity objects are main-thread only); off-thread if frames stall.</summary>
        private static async Task<object> NormalizeOnMainThreadAsync(object result, int timeoutMs)
        {
            var tcs = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
            var state = 0;
            _mainThreadQueue.Enqueue(() =>
            {
                if (Interlocked.CompareExchange(ref state, 1, 0) != 0) return;
                // A throw here must reach ErrorPayload: the stall fallback no longer runs once state is 1.
                try { tcs.TrySetResult(NormalizeResult(result)); }
                catch (Exception ex) { tcs.TrySetException(ex); }
            });
            var waitMs = Math.Max(1000, Math.Min(MainThreadPickupMs, timeoutMs - 1000));
            var first = await Task.WhenAny(tcs.Task, Task.Delay(waitMs));
            if (first != tcs.Task && Interlocked.CompareExchange(ref state, 2, 0) == 0)
                return NormalizeResult(result); // Unity-object reads then become explicit error markers
            return await tcs.Task;
        }

        /// <summary>
        /// {id, error, code?} plus the actionable exception's type, HResult / ioError,
        /// stack and — when it was wrapped — exceptionChain. Expected failures
        /// (PlayerCommandException) return their own code, message and optional diagnostic fields.
        /// </summary>
        internal static Dictionary<string, object> ErrorPayload(string id, Exception ex)
        {
            var err = new Dictionary<string, object> { { "id", id } };
            var actionable = ExceptionReport.Actionable(ex) ?? ex;
            if (actionable is PlayerCommandException pce)
            {
                err["error"] = pce.Message;
                err["code"] = pce.Code;
                if (pce.Details != null) err["details"] = pce.Details;
                return err;
            }
            err["error"] = ExceptionReport.Headline(actionable);
            var stack = ExceptionReport.TrimStack(ExceptionReport.StackOf(actionable), 20);
            if (stack != null) err["stackTrace"] = stack;
            ExceptionReport.AddTo(err, ex);
            return err;
        }

        /// <summary>The frame's JSON; a value that cannot be serialized becomes a PLAYER_RESULT_NOT_SERIALIZABLE reply instead of no reply.</summary>
        internal static string SerializePayload(string id, object payload)
        {
            try { return MiniJSON.Serialize(payload); }
            catch (Exception ex)
            {
                var actionable = ExceptionReport.Actionable(ex) ?? ex;
                return MiniJSON.Serialize(new Dictionary<string, object>
                {
                    { "id", id },
                    { "error", "The command ran, but its result could not be converted to JSON (" + ExceptionReport.Headline(actionable) + ")." },
                    { "code", "PLAYER_RESULT_NOT_SERIALIZABLE" },
                    { "hint", "Return a Dictionary<string, object> / List<object> of numbers, strings and bools (or an anonymous object / DTO)." }
                });
            }
        }

        private static string StalledMessage(int waitedMs)
        {
            var lastFrameAgo = (DateTime.UtcNow.Ticks - Interlocked.Read(ref _lastFrameUtcTicks)) / TimeSpan.TicksPerMillisecond;
            var why = !_isFocused && !_runInBackground
                ? " The window is not focused and Application.runInBackground is false, so the player loop is paused: enable Player Settings > Resolution and Presentation > Run In Background for multi-instance or background tests (or focus the window)."
                : " The main thread is blocked (long load, breakpoint, modal dialog) or the player is suspended.";
            return $"The player's main loop did not pick up the command within {waitedMs} ms (last frame {lastFrameAgo} ms ago, frame {Volatile.Read(ref _frameCount)}, focused {_isFocused}, runInBackground {_runInBackground}).{why}";
        }

        internal static byte[] EncodeLine(string json) => Encoding.UTF8.GetBytes(json + "\n");

        private static Task WriteLineAsync(NetworkStream stream, SemaphoreSlim writeLock, string json, CancellationToken ct) =>
            WriteFrameAsync(stream, writeLock, EncodeLine(json), ct);

        private static async Task WriteFrameAsync(NetworkStream stream, SemaphoreSlim writeLock, byte[] bytes, CancellationToken ct)
        {
            await writeLock.WaitAsync(ct).ConfigureAwait(false);
            try { await stream.WriteAsync(bytes, 0, bytes.Length, ct).ConfigureAwait(false); }
            finally { writeLock.Release(); }
        }

        // ─── Main-thread pump & frame scheduling ────────────────────

        internal static void DrainMainThreadQueue()
        {
            Volatile.Write(ref _mainThreadId, Thread.CurrentThread.ManagedThreadId);
            int budget = 16;
            while (budget-- > 0 && _mainThreadQueue.TryDequeue(out var action))
            {
                try { action(); }
                catch (Exception ex) { Debug.LogError($"{Tag} Main-thread action failed: {ex}"); }
            }
        }

        private static void RefreshMainThreadState()
        {
            _isFocused = Application.isFocused;
            _runInBackground = Application.runInBackground;
            Volatile.Write(ref _frameCount, Time.frameCount);
            Interlocked.Exchange(ref _lastFrameUtcTicks, DateTime.UtcNow.Ticks);
        }

        /// <summary>Completes after <paramref name="frames"/> more frames have started (main thread only).</summary>
        internal static Task WaitFrames(int frames)
        {
            if (frames <= 0) return Task.CompletedTask;
            var tcs = new TaskCompletionSource<bool>();
            _frameWaiters.Add(new KeyValuePair<int, TaskCompletionSource<bool>>(Time.frameCount + frames, tcs));
            return tcs.Task;
        }

        /// <summary>
        /// Completes at the late point of frame Time.frameCount + <paramref name="frames"/> (0 = this frame): the bridge
        /// host's LateUpdate, after every script's Update (and after the LateUpdates of scripts with a lower execution
        /// order), so a read there sees what game code computed in that frame's Update. Without the host (bridge stopped, Editor tests) it
        /// completes like WaitFrames.
        /// </summary>
        internal static Task LateInFrame(int frames)
        {
            if (_host == null) return WaitFrames(frames);
            var tcs = new TaskCompletionSource<bool>();
            _lateWaiters.Add(new KeyValuePair<int, TaskCompletionSource<bool>>(Time.frameCount + Math.Max(0, frames), tcs));
            return tcs.Task;
        }

        /// <summary>
        /// Runs <paramref name="work"/> at the end of the current frame (after
        /// cameras and overlay UI rendered). If end of frame is not reached within
        /// <paramref name="maxFrames"/> frames (no rendering), <paramref name="onTimeout"/> supplies the result.
        /// </summary>
        internal static Task<object> RunAtEndOfFrame(Func<object> work, int maxFrames, Func<object> onTimeout)
        {
            var tcs = new TaskCompletionSource<object>();
            if (_host == null)
            {
                tcs.SetException(new PlayerCommandException("PLAYER_BRIDGE_STOPPED", "The player bridge host object is gone (bridge stopped)."));
                return tcs.Task;
            }
            _endOfFrameJobs.Add(new EndOfFrameJob { DeadlineFrame = Time.frameCount + Math.Max(2, maxFrames), Tcs = tcs, OnTimeout = onTimeout });
            _host.StartCoroutine(EndOfFrame(work, tcs));
            return tcs.Task;
        }

        private static IEnumerator EndOfFrame(Func<object> work, TaskCompletionSource<object> tcs)
        {
            yield return new WaitForEndOfFrame();
            if (tcs.Task.IsCompleted) yield break;
            try { tcs.TrySetResult(work()); }
            catch (Exception ex) { tcs.TrySetException(ex); }
        }

        private static void PumpFrames()
        {
            if (_frameWaiters.Count > 0)
            {
                // Collect first: a continuation may schedule the next wait while we complete these.
                var frame = Time.frameCount;
                var due = _frameWaiters.Where(w => w.Key <= frame).ToList();
                if (due.Count > 0)
                {
                    _frameWaiters.RemoveAll(w => w.Key <= frame);
                    foreach (var w in due) w.Value.TrySetResult(true);
                }
            }
            if (_endOfFrameJobs.Count > 0)
            {
                var frame = Time.frameCount;
                var expired = _endOfFrameJobs.Where(j => j.Tcs.Task.IsCompleted || j.DeadlineFrame <= frame).ToList();
                foreach (var j in expired)
                {
                    _endOfFrameJobs.Remove(j);
                    if (j.Tcs.Task.IsCompleted) continue;
                    try { j.Tcs.TrySetResult(j.OnTimeout != null ? j.OnTimeout() : null); }
                    catch (Exception ex) { j.Tcs.TrySetException(ex); }
                }
            }
        }

        /// <summary>Completes the LateInFrame waiters due by <paramref name="frame"/> (the host's LateUpdate).</summary>
        private static void PumpLate(int frame)
        {
            PlayerFlightRecorder.LateFrame(frame);
            if (_lateWaiters.Count == 0) return;
            // Collect first: a continuation may wait for the next frame's late point while these complete.
            var due = _lateWaiters.Where(w => w.Key <= frame).ToList();
            if (due.Count == 0) return;
            _lateWaiters.RemoveAll(w => w.Key <= frame);
            foreach (var w in due) w.Value.TrySetResult(true);
        }

        /// <summary>Hidden host MonoBehaviour that pumps queued commands each frame.</summary>
        private sealed class PlayerBridgeBehaviour : MonoBehaviour
        {
            private void Update()
            {
                RefreshMainThreadState();
                DrainMainThreadQueue();
                if (_profileProof != null)
                {
                    if (Time.realtimeSinceStartupAsDouble >= _profileExpires) _profileProof = null;
                    else
                    {
                        UnityEngine.Profiling.Profiler.BeginSample("UnityMCP.PlayerWindow");
                        UnityEngine.Profiling.Profiler.EmitFrameMetaData(ProfilerProofMessage, 1, _profileMetadata);
                        UnityEngine.Profiling.Profiler.EndSample();
                    }
                }
                PumpFrames();
                try { Tick?.Invoke(); }
                catch (Exception ex) { Debug.LogWarning($"{Tag} Tick failed: {ex.Message}"); }
            }

            private void OnApplicationFocus(bool focus) => _isFocused = focus;
            private void OnDestroy() { /* bridge outlives scene loads; Stop() handles teardown */ }
            private void OnApplicationQuit() => Stop();
        }

        /// <summary>
        /// The host's late point (LateInFrame): its LateUpdate runs after every script's Update, and after the LateUpdates
        /// of scripts with a lower execution order. A separate component, so the command pump in
        /// PlayerBridgeBehaviour.Update keeps its place in the frame.
        /// </summary>
        [DefaultExecutionOrder(LateExecutionOrder)]
        private sealed class PlayerBridgeLateBehaviour : MonoBehaviour
        {
            private void LateUpdate() => PumpLate(Time.frameCount);
        }

        /// <summary>The last slot the Script Execution Order settings offer.</summary>
        private const int LateExecutionOrder = 32000;
    }
}
