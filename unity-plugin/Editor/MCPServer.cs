// UnityMCP — TCP server running inside the Unity Editor.
// Receives tool calls from the MCP server and executes them on the main thread.

#if UNITY_EDITOR

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.IO;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Runtime.Serialization.Json;
using System.Xml;
using System.Xml.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using UnityEditor;

using UnityEngine;

namespace UnityMCP
{
    [InitializeOnLoad]
    public static class MCPServer
    {
        private const string Tag = "[UnityMCP]";
        private const int DefaultPort = 52719;
        private const int DefaultMaxClients = 8;
        private static readonly (int limit, string source) ClientCapacity = (DefaultMaxClients, "default");
        private static int MaxClients => ClientCapacity.limit;
        private static Dictionary<string, object> DescribeClientCapacity(int? occupied)
        {
            var capacity = new Dictionary<string, object> { { "limit", MaxClients }, { "source", ClientCapacity.source } };
            if (occupied.HasValue) capacity["occupied"] = occupied.Value;
            return capacity;
        }

        private static Dictionary<string, object> DescribeClientCapacity()
        {
            lock (_clients) return DescribeClientCapacity(_clients.Count);
        }
        private const int MaxConcurrentRequests = 32;
        private const int MaxMainThreadQueueLength = 128;
        private const int MaxMainThreadActionsPerUpdate = 8;
        private const int MaxRequestLineBytes = 4 * 1024 * 1024;
        // A hello carries a token, a reconnect key and a tools hash: a few hundred bytes.
        private const int MaxHelloLineBytes = 4096;
        private const int MaxRequestIdChars = 128;
        // Interval between "working" heartbeats sent while a request executes
        // on the main thread, so the TS side never times out long operations.
        private const int HeartbeatIntervalMs = 1500;
        // When the main thread stays blocked (modal dialog / hung editor) for
        // this long, pending requests fail fast with an actionable error
        // instead of heartbeating forever. Generous enough for the modal
        // watchdog's auto-dismiss to kick in first.
        private const int BlockedFailAfterMs = 15_000;
        private static TcpListener _listener;
        private static CancellationTokenSource _cts;
        private static readonly ConcurrentQueue<QueuedMainThreadWork> _mainThreadQueue = new();
        private static readonly SemaphoreSlim _requestSlots = new(MaxConcurrentRequests, MaxConcurrentRequests);
        private static readonly ConcurrentDictionary<string, InFlightToolCall> _inFlightToolCalls = new();
        private static readonly List<TcpClient> _clients = new();
        // Guarded by _clients. Legacy clients count toward admission too.
        private static readonly Dictionary<TcpClient, string> _admitted = new();
        private static readonly HashSet<string> _reserved = new(StringComparer.Ordinal);
        private static string[] _transitionClients = Array.Empty<string>();
        private static readonly System.Diagnostics.Stopwatch _transitionAge = new();
        private static long _reservationDeadline;
        private static bool _startReservationWindow;
        private const string ReservationKey = "UnityMCP.PlayReconnectKeys";
        private const string ReservationDeadlineKey = "UnityMCP.PlayReconnectDeadline";
        private static readonly ConcurrentDictionary<NetworkStream, SemaphoreSlim> _welcomedClients = new();
        private static int _mainThreadQueueCount;
        // Queued tool calls / resource reads (not housekeeping): only these
        // make an undrained main-thread queue a stall.
        private static int _pendingToolWork;
        private static bool _running;
        private static readonly object _lifecycleLock = new();
        private static MainThreadPump _pump;
        private static EditorModalWatchdog _modalWatchdog;
        private static SynchronizationContext _mainContext;
        public static int ActivePort { get; private set; }

        // Plugin version (from package.json via PackageInfo — main thread only,
        // so resolved once in the static ctor) and the optional descriptor
        // `info` hint, both advertised in the port file and the welcome.
        private static string _pluginVersion = "";
        private static string _welcomeProject, _welcomeUnityVersion;
        private static string _launchInfo = "";
        private static Dictionary<string, object> _editorSession;

        /// <summary>
        /// Optional wire features this server understands. Clients read them
        /// from the port file (zero extra requests) and from the welcome.
        /// </summary>
        internal static readonly string[] Capabilities =
        {
            "editor_state",
            "editor_quitting_event",
            "auto_tick",
            "structured_errors",
            "main_thread_free_actions",
            "catalog_tags",
            "cooperative_cancel",
            "progress",
            "dialog_events",
            "dialogs_during_execution",
            "detached_jobs",
            "wait_for",
            "batch",
            "object_ref",
            "confirm_gate",
            "authoring_root",
            "source_freshness"
        };

        // ─── Session token ──────────────────────────────────────────────
        //
        // Zero-friction auth: a random token is generated once per editor
        // session (stable across domain reloads via SessionState) and written
        // into the port-discovery file in the temp folder. PortFileWriter
        // keeps other people's accounts from reading that file (mode 0600 on
        // macOS and Linux, where /tmp is shared; on Windows the temp folder's
        // entries minus broad groups, so sandbox accounts granted the temp
        // folder still read it). The TS bridge reads it from there
        // automatically — no user setup, no approval dialogs — but a process
        // that cannot read the file cannot talk to the editor.
        //
        // Earlier packages wrote the token into a file every account could read,
        // and kept it under the old key. The new key means that updating the
        // package inside a running editor starts a new token instead of keeping
        // one that may have leaked. Clients reconnect after that domain reload
        // and read the new token from the port file.
        private const string TokenSessionKey = "UnityMCP.SessionToken.Restricted";
        private const string LegacyTokenSessionKey = "UnityMCP.SessionToken";
        private static string _sessionToken;

        private static string SessionToken
        {
            get
            {
                if (string.IsNullOrEmpty(_sessionToken))
                {
                    _sessionToken = SessionState.GetString(TokenSessionKey, null);
                    if (string.IsNullOrEmpty(_sessionToken))
                    {
                        _sessionToken = Guid.NewGuid().ToString("N");
                        SessionState.SetString(TokenSessionKey, _sessionToken);
                        SessionState.EraseString(LegacyTokenSessionKey);
                    }
                }
                return _sessionToken;
            }
        }

        static MCPServer()
        {
            // Asset-import workers and other secondary editor processes load
            // this assembly too ([InitializeOnLoad] runs there as well). They
            // must NOT start a server: they'd fight over the port and
            // overwrite the port file with their own session token, breaking
            // the real editor's handshake.
            if (!IsMainEditorProcess()) return;

            // Opt-outs: UNITY_MCP_DISABLE=1, and CI test runs (-batchmode
            // -runTests) unless UNITY_MCP_PORT asks for a server explicitly.
            if (!ShouldStartServer(Environment.GetEnvironmentVariable(DisableEnvVar), Environment.GetEnvironmentVariable("UNITY_MCP_PORT"),
                    UnityEngine.Application.isBatchMode, Environment.GetCommandLineArgs(), out var skipReason))
            {
                Debug.Log($"{Tag} Server not started: {skipReason}");
                return;
            }

            // Static ctor runs on the main thread — capture its sync context
            // for the focus-independent pump.
            _mainContext = SynchronizationContext.Current;
            // The project denylist restores its last good list from SessionState here,
            // on the main thread, before any client can connect; so does the list of
            // calls a reload cut off, which a disabled tool must not hide.
            ToolDenylist.Initialize();
            CaptureLedgerIds();
            ClientCapacity = ResolveClientCapacity(Environment.GetCommandLineArgs(),
                Environment.GetEnvironmentVariable("UNITY_MCP_MAX_CLIENTS"),
                Path.Combine(Path.GetDirectoryName(Application.dataPath), "ProjectSettings", "UnityMCP.json"),
                message => Debug.LogWarning($"{Tag} {message}"));

            // Replay cache: restore persisted entries now (SessionState is
            // main-thread-only, and we're on the main thread here), and route
            // its future persistence writes through the main-thread queue.
            CommandReplayCache.PersistScheduler = persist =>
            {
                if (TryEnqueueMainThread(persist)) return;
                // Queue full or server stopping — post to the captured main
                // context so the write still lands on the main thread.
                var context = _mainContext;
                if (context != null) context.Post(_ => persist(), null);
            };
            CommandReplayCache.Preload();

            try
            {
                var pkg = UnityEditor.PackageManager.PackageInfo.FindForAssembly(typeof(MCPServer).Assembly);
                _pluginVersion = pkg?.version ?? "";
            }
            catch { _pluginVersion = ""; }
            _launchInfo = ComputeLaunchInfo();
            // Read Unity APIs on the Editor thread. A launcher correlation id is
            // sufficient to identify an owned child without disclosing its arguments.
            using (var process = System.Diagnostics.Process.GetCurrentProcess())
            {
                _editorSession = new Dictionary<string, object> { { "pid", process.Id } };
                try { _editorSession["startedAtMs"] = new DateTimeOffset(process.StartTime).ToUnixTimeMilliseconds(); } catch { }
                _editorSession["editorPath"] = EditorApplication.applicationPath;
                _editorSession["batchMode"] = Application.isBatchMode;
                var arguments = Environment.GetCommandLineArgs();
                var logIndex = Array.FindIndex(arguments, argument => string.Equals(argument, "-logFile", StringComparison.OrdinalIgnoreCase));
                if (logIndex >= 0 && logIndex + 1 < arguments.Length && arguments[logIndex + 1] == "-")
                    _editorSession["logTarget"] = "stdout";
                else try { _editorSession["logPath"] = Application.consoleLogPath; } catch { }
                var id = Environment.GetEnvironmentVariable("UNITY_MCP_EDITOR_LAUNCH_ID");
                if (Guid.TryParseExact(id, "D", out _)) _editorSession["launchId"] = id;
            }

            // The main-thread heartbeat must not mistake a synchronous MCP tool
            // that keeps the main thread busy on purpose for a stall. Only
            // proof counts here (inside a call's synchronous section, or fresh
            // McpProgress); an async call merely in flight is judged by
            // EditorBusy with a bound.
            HeartbeatMonitor.McpWorkExecuting = () =>
            {
                foreach (var call in _inFlightToolCalls.Values)
                    if (call.IsExecuting && (call.InSyncSection || IsProgressFresh(call.RequestId))) return true;
                return false;
            };
            EditorBusy.GatherCalls = DescribeExecutingWork;
            // A stall set/cleared or a play-mode transition starting/ending
            // reaches get_status at once, not on the next 10 s rewrite.
            EditorHealth.Changed = WritePortFile;
            PlayModeTransitionMarker.Changed = OnTransitionChanged;

            // Detached jobs the last domain reload cut off are adopted BEFORE
            // the listener opens, so a status poll never reads the bare status
            // file (a stale "failed"/"interrupted") of a job about to resume.
            AdoptDetachedJobs();
            _reserved.UnionWith(ReloadReservations(Array.Empty<string>(),
                SessionState.GetString(ReservationKey, "").Split(','), MaxClients));
            SessionState.EraseString(ReservationKey);
            var deadline = SessionState.GetString(ReservationDeadlineKey, "");
            SessionState.EraseString(ReservationDeadlineKey);
            // Fresh Play reloads (including data from older packages) begin their
            // window when this listener is ready. Other reloads keep the deadline.
            _startReservationWindow = _reserved.Count > 0 && deadline.Length == 0;
            long.TryParse(deadline, out _reservationDeadline);
            Start();
            if (!_running)
                JobRegistry.AbandonAdopted("the Unity MCP server did not start in this domain, so nothing picks the job up again");
            // Dispatch them once every [InitializeOnLoad] of this domain has run
            // (tools need the reloaded ToolRegistry).
            TryEnqueueMainThread(ResumeDetachedJobs);
            // Cross-platform "keep ticking while unfocused" — see EditorAutoTick.
            EditorAutoTick.Restore();
            // Mirror UnityEditor.Progress into the working heartbeats.
            McpProgress.HookAmbient();
            EditorApplication.update += ProcessMainThreadQueue;
            AssemblyReloadEvents.beforeAssemblyReload += BeforeReload;
            AssemblyReloadEvents.afterAssemblyReload += OnAssemblyReload;
            // Delete the port file on editor exit. Stop() (assembly-reload
            // path) also deletes it, but a plain quit doesn't reload the
            // domain — without this, stale port files accumulate and clients
            // can hang handshaking a REUSED port with the wrong token.
            // Stop() also tears down the listener, the port-file timer (which
            // could otherwise re-create the file after it was deleted), the
            // main-thread pump and the modal watchdog timer.
            EditorApplication.quitting += () =>
            {
                // Domain reloads call Stop without emitting this lifecycle event.
                // Never hold Editor shutdown on a slow/disconnected client.
                try
                {
                    var frame = MiniJSON.Serialize(new Dictionary<string, object> {
                        { "type", "editor_quitting" }, { "pid", _editorSession["pid"] }
                    });
                    var sends = _welcomedClients.Select(client => Task.Run(async () =>
                    {
                        try { await WriteLineAsync(client.Key, client.Value, frame, _cts.Token); }
                        catch { /* best-effort witness; the host reports an unknown cause without it */ }
                    })).ToArray();
                    Task.WaitAll(sends, 100);
                }
                catch { }
                try { Stop(); } catch { }
                try { lock (_portFileLock) System.IO.File.Delete(PortFilePath); } catch { }
            };
        }

        internal const string DisableEnvVar = "UNITY_MCP_DISABLE";

        internal static (int limit, string source) ResolveClientCapacity(string[] args, string environment,
            string projectFile, Action<string> warn)
        {
            bool Valid(string value, out int limit) =>
                int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out limit) && limit >= 1 && limit <= 64;

            int index = Array.FindIndex(args, arg => string.Equals(arg, "-unityMcpMaxClients", StringComparison.OrdinalIgnoreCase));
            if (index >= 0)
            {
                if (index + 1 < args.Length && Valid(args[index + 1], out var limit)) return (limit, "argument");
                warn("-unityMcpMaxClients requires an integer from 1 to 64. Ignoring this override.");
            }
            if (environment != null)
            {
                if (Valid(environment, out var limit)) return (limit, "environment");
                warn("UNITY_MCP_MAX_CLIENTS requires an integer from 1 to 64. Ignoring this override.");
            }
            try
            {
                var json = Encoding.UTF8.GetBytes(File.ReadAllText(projectFile));
                using var reader = JsonReaderWriterFactory.CreateJsonReader(json, new XmlDictionaryReaderQuotas());
                var root = XDocument.Load(reader).Root;
                if ((string)root?.Attribute("type") != "object") throw new FormatException("Expected a JSON object.");
                var field = root.Elements("maxClients").SingleOrDefault();
                if (field != null)
                {
                    if ((string)field.Attribute("type") == "number" && Valid(field.Value, out var limit) &&
                        field.Value == limit.ToString(CultureInfo.InvariantCulture)) return (limit, "project");
                    throw new FormatException("maxClients requires an integer from 1 to 64.");
                }
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
            catch (Exception ex) { warn($"Ignoring {projectFile}: {ex.Message}"); }
            return (DefaultMaxClients, "default");
        }

        /// <summary>
        /// Pure start policy. UNITY_MCP_DISABLE=1/true/yes → never start. A
        /// headless test run (-batchmode + -runTests) does not open a listener
        /// unless UNITY_MCP_PORT is set explicitly (CI runs then stay
        /// port-free; this repo's own suite sets it to exercise the server).
        /// </summary>
        internal static bool ShouldStartServer(string disableEnv, string portEnv, bool isBatchMode, string[] args, out string reason)
        {
            reason = null;
            var d = (disableEnv ?? "").Trim();
            if (d == "1" || d.Equals("true", StringComparison.OrdinalIgnoreCase) || d.Equals("yes", StringComparison.OrdinalIgnoreCase))
            {
                reason = $"{DisableEnvVar}={d} is set.";
                return false;
            }
            if (isBatchMode && string.IsNullOrWhiteSpace(portEnv) && args != null)
            {
                foreach (var a in args)
                    if (string.Equals(a, "-runTests", StringComparison.OrdinalIgnoreCase))
                    {
                        reason = "headless test run (-batchmode -runTests) without an explicit UNITY_MCP_PORT.";
                        return false;
                    }
            }
            return true;
        }

        /// <summary>
        /// Corrective guidance for clients (mirrors the pipeline descriptor's
        /// `info`): an interactive editor that was not launched with -automated
        /// can stall on a modal dialog; batch/automated editors cannot.
        /// </summary>
        private static string ComputeLaunchInfo()
        {
            try
            {
                if (UnityEngine.Application.isBatchMode) return "";
                foreach (var a in Environment.GetCommandLineArgs())
                    if (a.Equals("-automated", StringComparison.OrdinalIgnoreCase)) return "";
                return "Interactive editor not launched with -automated: a modal dialog can block the main thread until answered. " +
                       "Watch state=blocked_by_dialog in unity_get_status and answer it with unity_manage_dialog (Windows; macOS opt-in via UNITY_MCP_NATIVE_DIALOGS=1; Linux X11 experimental and opt-in).";
            }
            catch { return ""; }
        }

        /// <summary>
        /// True only in the actual interactive Unity Editor — false in asset
        /// import workers (-adb2) and other headless slave processes that also
        /// load editor assemblies.
        /// </summary>
        internal static bool IsMainEditorProcess()
        {
            try
            {
                if (UnityEditor.MPE.ProcessService.level != UnityEditor.MPE.ProcessLevel.Main)
                    return false;
            }
            catch { /* MPE API unavailable — fall through to arg check */ }

            var args = Environment.GetCommandLineArgs();
            foreach (var a in args)
            {
                // AssetImportWorker / background helpers.
                if (a.Equals("-adb2", StringComparison.OrdinalIgnoreCase)) return false;
                if (a.StartsWith("-assetImportWorker", StringComparison.OrdinalIgnoreCase)) return false;
            }
            return true;
        }

        private static void OnAssemblyReload()
        {
            ToolRegistry.Reload();
            // Notify connected TS server that tools may have changed
            NotifyToolsChanged();
        }

        private static void NotifyToolsChanged()
        {
            lock (_clients)
            {
                foreach (var client in _clients)
                {
                    try
                    {
                        if (!client.Connected) continue;
                        var msg = MiniJSON.Serialize(new Dictionary<string, object>
                        {
                            { "type", "tools_changed" }
                        }) + "\n";
                        var bytes = Encoding.UTF8.GetBytes(msg);
                        client.GetStream().Write(bytes, 0, bytes.Length);
                    }
                    catch { }
                }
            }
        }

        /// <summary>
        /// Writes (or re-asserts) the discovery file. Runs periodically because
        /// stray processes running older plugin versions (e.g. asset-import
        /// workers before the IsMainEditorProcess guard) could clobber it.
        /// </summary>
        // Serializes port-file writes with Stop()'s delete: a timer callback that
        // already passed its _running check must not re-create the file after
        // Stop() removed it (stale port files make clients handshake a dead
        // or reused port).
        private static readonly object _portFileLock = new object();

        private static void WritePortFile()
        {
            lock (_portFileLock)
            {
                if (!_running) return;
                WritePortFileLocked();
            }
        }

        private static void WritePortFileLocked()
        {
            try
            {
                var data = new Dictionary<string, object>
                {
                    { "port", ActivePort },
                    { "token", SessionToken },
                    { "clientCapacity", DescribeClientCapacity() },
                    { "pid", System.Diagnostics.Process.GetCurrentProcess().Id },
                    { "project", System.IO.Path.GetDirectoryName(UnityEngine.Application.dataPath) }
                };
                // Health: lets the TS bridge report a blocked editor (modal
                // dialog etc.) even when no request is in flight. Written from
                // a timer thread, so it stays fresh while the main thread hangs.
                if (EditorHealth.Blocked)
                {
                    data["blocked"] = EditorHealth.Describe();
                    // Lets the bridge advise "answer it" only for a dialog that can be answered.
                    foreach (var kv in EditorHealth.DescribeFields()) data[kv.Key] = kv.Value;
                }
                // Editor state model (additive keys; old bridges ignore them).
                var snapshot = EditorStateSampler.Snapshot();
                data["state"] = EditorStateModel.Derive(snapshot, EditorHealth.ModalPresent, EditorHealth.AnyStall);
                data["stateAgeMs"] = snapshot.Sampled ? snapshot.AgeMs : -1;
                data["compilationFailed"] = snapshot.ScriptCompilationFailed;
                // Known work holding the main thread (not a stall) and a
                // play-mode transition in progress; writtenAt lets readers
                // judge how fresh the health fields are.
                var busy = EditorHealth.Busy;
                if (busy != null) data["busyWith"] = busy.ToDict();
                var transition = PlayModeTransitionMarker.Current;
                if (transition != null) data["transition"] = new Dictionary<string, object> { { "kind", transition.Kind }, { "elapsedMs", transition.ElapsedMs } };
                var playFrozen = EditorStateSampler.DescribePlayFrozen();
                if (playFrozen != null) data["playFrozen"] = playFrozen;
                data["writtenAt"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                // Script-source freshness from the background sweep, so status
                // checks can tell "ready" from "running the code on disk".
                var sources = SourceFreshness.Describe(SourceFreshness.Cached, sample: 3);
                if (sources != null) { sources.Remove("note"); data["sources"] = sources; }
                if (!string.IsNullOrEmpty(_pluginVersion)) data["pluginVersion"] = _pluginVersion;
                data["capabilities"] = new List<object>(Capabilities);
                if (!string.IsNullOrEmpty(_launchInfo)) data["info"] = _launchInfo;
                var json = MiniJSON.Serialize(data);
                // The file carries the session token: other people's accounts must not read it.
                try { PortFileWriter.Write(PortFilePath, json); }
                catch (Exception ex) when (ex is DllNotFoundException || ex is EntryPointNotFoundException)
                {
                    // This system lacks the native file API: write as earlier packages did.
                    System.IO.File.WriteAllText(PortFilePath, json);
                    if (!_portFileUnrestrictedReported)
                    {
                        _portFileUnrestrictedReported = true;
                        Debug.LogWarning($"{Tag} The port file {PortFilePath} carries the session token but its permissions could not be restricted ({ex.Message}). It was written with default permissions.");
                    }
                }
                _portFileFailing = false;
            }
            catch (Exception ex)
            {
                // Retried on the next rewrite (10 s or a health change). Say so once per failure streak.
                if (!_portFileFailing)
                {
                    _portFileFailing = true;
                    Debug.LogWarning($"{Tag} Could not write the port file {PortFilePath}; MCP clients cannot find this Editor until it is written. {ex.Message}");
                }
            }
        }

        private static bool _portFileFailing;
        private static bool _portFileUnrestrictedReported;

        private static Timer _portFileTimer;

        // Shared temp-file path so the TypeScript bridge can discover the active port.
        // The filename includes an 8-char MD5 hash of the project path so multiple
        // simultaneous Unity instances each get their own file.
        private static string PortFilePath
        {
            get
            {
                var projectPath = System.IO.Path.GetDirectoryName(UnityEngine.Application.dataPath);
                using var md5 = System.Security.Cryptography.MD5.Create();
                var hashBytes = md5.ComputeHash(System.Text.Encoding.UTF8.GetBytes(projectPath ?? string.Empty));
                var hash = BitConverter.ToString(hashBytes, 0, 4).Replace("-", "").ToLowerInvariant();
                return System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"unity-mcp.{hash}.port");
            }
        }

        public static void Start()
        {
            if (_running) return;

            _welcomeProject = Path.GetDirectoryName(Application.dataPath);
            _welcomeUnityVersion = Application.unityVersion;
            try { ToolRegistry.AddWelcomeCatalog(new Dictionary<string, object>(), null); }
            catch (Exception ex) { Debug.LogWarning($"{Tag} Could not prepare the Editor tool catalog: {ex.Message}"); }

            int startPort = DefaultPort;
            var envPort = Environment.GetEnvironmentVariable("UNITY_MCP_PORT");
            if (!string.IsNullOrEmpty(envPort) && int.TryParse(envPort, out int p))
                startPort = p;

            // Try up to 10 consecutive ports in case the preferred one is reserved.
            const int maxAttempts = 10;
            for (int attempt = 0; attempt < maxAttempts; attempt++)
            {
                int port = startPort + attempt;
                try
                {
                    _cts = new CancellationTokenSource();
                    _listener = new TcpListener(IPAddress.Loopback, port);
                    // NOTE: deliberately NO SO_REUSEADDR — on Windows it lets a
                    // second process bind an already-used port and silently
                    // steal connections. Port fallback below handles conflicts.
                    _listener.Start(MaxClients);
                    lock (_lifecycleLock) _running = true;
                    ActivePort = port;

                    // Write the active port + session token so the TypeScript
                    // bridge can discover both. Re-asserted every 10s in case
                    // another process overwrites the file.
                    WritePortFile();
                    _portFileTimer?.Dispose();
                    _portFileTimer = new Timer(_ => WritePortFile(), null, 10_000, 10_000);

                    // Detects (and, per policy, answers) modal dialogs that
                    // block the main thread — see EditorModalWatchdog.
                    RestoreModalPolicy();
                    _modalWatchdog?.Dispose();
                    _modalWatchdog = new EditorModalWatchdog();

                    // Script-source freshness sweep (get_state sourceFresh, the
                    // port file's sources): only while the server runs.
                    SourceFreshness.StartBackground(_mainContext, WritePortFile);

                    if (port != startPort)
                        Debug.LogWarning($"{Tag} Port {startPort} unavailable, using {port} instead.");
                    Debug.Log($"{Tag} Listening on 127.0.0.1:{port}");

                    // Focus-independent pump: drains the queue even while the
                    // editor is unfocused (EditorApplication.update is throttled).
                    if (_mainContext != null)
                    {
                        _pump?.Dispose();
                        _pump = new MainThreadPump(
                            _mainContext,
                            // Also stay hot while a compile-wait is in flight, so
                            // EditorApplication.update (which CompilationWaiter
                            // relies on) keeps firing when the editor is unfocused —
                            // and while a `record` session captures or flushes or simulated input runs.
                            hasPendingWork: () => _running && (!_mainThreadQueue.IsEmpty || CompilationWaiter.HasActiveWaits || WaitRegistry.HasActiveWaits || RecordingRegistry.HasActive || InputSimActivity.IsActive || EditorAutoTick.NeedsAsyncWake),
                            drain: ProcessMainThreadQueue,
                            // Housekeeping (job resume, handshake metadata,
                            // persistence) wakes the loop but is never a stall
                            // by itself: right after a play-mode reload it always
                            // waits behind the scene load.
                            hasStallRelevantWork: () => _running && (Volatile.Read(ref _pendingToolWork) > 0 || CompilationWaiter.HasActiveWaits || WaitRegistry.HasActiveWaits));
                    }

                    // Escape the Unity synchronization context: launched from
                    // the main thread, every await in the accept/read/write
                    // chain would otherwise post its continuation back to the
                    // main thread — so a tool blocking that thread would also
                    // freeze request reads (cancel frames!), heartbeats, and
                    // even ping replies. Task.Run gives the network stack a
                    // null context (thread pool); anything that truly needs
                    // the main thread is routed explicitly via
                    // TryEnqueueMainThread.
                    var acceptToken = _cts.Token;
                    if (_startReservationWindow)
                    {
                        _reservationDeadline = System.Diagnostics.Stopwatch.GetTimestamp()
                            + 30L * System.Diagnostics.Stopwatch.Frequency;
                        _startReservationWindow = false;
                    }
                    _ = Task.Run(() => AcceptClientsAsync(acceptToken));
                    return;
                }
                catch (SocketException ex) when (attempt < maxAttempts - 1)
                {
                    Debug.LogWarning($"{Tag} Port {port} failed ({ex.Message}), trying next…");
                    _listener = null;
                }
                catch (Exception ex)
                {
                    Debug.LogError($"{Tag} Failed to start on port {port}: {ex.Message}");
                    return;
                }
            }
        }

        private static void OnTransitionChanged()
        {
            // A client can lose its socket between ExitingEditMode and the assembly
            // reload. Capture admitted identities before publishing the transition.
            lock (_clients)
            {
                _transitionClients = PlayModeTransitionMarker.Current == null
                    ? Array.Empty<string>()
                    : _admitted.Values.Where(IsReconnectKey).Distinct().ToArray();
                _transitionAge.Restart();
            }
            WritePortFile();
        }

        internal static string[] ReloadReservations(IEnumerable<string> admitted, IEnumerable<string> earlier, int limit = DefaultMaxClients)
        {
            // Preserve currently admitted clients first if membership changed during
            // the transition. A legacy (keyless) client also occupies a place.
            var active = admitted.ToArray();
            var keyed = active.Where(IsReconnectKey).Distinct().ToArray();
            return keyed.Concat(earlier.Where(IsReconnectKey).Except(keyed)
                .Take(Math.Max(0, limit - active.Length))).Take(limit).ToArray();
        }

        private static void BeforeReload()
        {
            lock (_clients)
            {
                // A restored transition marker can outlive the first reload. Only
                // a transition observed in this domain grants a fresh window.
                bool newTransition = _transitionAge.IsRunning && PlayModeTransitionMarker.Current != null;
                if (newTransition || !ReservationsExpired)
                {
                    var earlier = PendingTransitionClients;
                    if (!ReservationsExpired)
                        earlier = earlier.Concat(_reserved);
                    SessionState.SetString(ReservationKey, string.Join(",", ReloadReservations(_admitted.Values, earlier, MaxClients)));
                    if (!newTransition)
                        SessionState.SetString(ReservationDeadlineKey, _reservationDeadline.ToString());
                }
            }
            Stop();
        }

        private static bool ReservationsExpired =>
            System.Diagnostics.Stopwatch.GetTimestamp() >= _reservationDeadline;

        private static bool IsReconnectKey(string key) =>
            key != null && key.Length == 64 && key.All(c => (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f'));

        private static IEnumerable<string> PendingTransitionClients =>
            _transitionAge.Elapsed.TotalSeconds < 30 ? _transitionClients : Array.Empty<string>();

        internal static bool TryTakeTransitionSlot(ICollection<string> admitted, HashSet<string> reserved,
            IEnumerable<string> transitionClients, string key, bool expired, int limit = DefaultMaxClients)
        {
            if (expired) reserved.Clear();
            var pending = new HashSet<string>(reserved);
            pending.UnionWith(transitionClients.Except(admitted));
            if (!TryTakeSlot(admitted.Count, pending, key, false, limit)) return false;
            reserved.Remove(key);
            return true;
        }

        internal static bool TryTakeSlot(int admitted, HashSet<string> reserved, string key, bool expired, int limit = DefaultMaxClients)
        {
            if (expired) reserved.Clear();
            if (admitted >= limit) return false;
            if (key != null && reserved.Remove(key)) return true;
            return admitted + reserved.Count < limit;
        }

        public static void Stop()
        {
            if (!_running) return;

            // Persist any replay-cache entries whose scheduled SessionState
            // write has not run yet. Stop() is called from beforeAssemblyReload
            // on the main thread — the queue drain below would cancel those
            // writes, and losing them makes post-reload retries re-execute
            // tools (e.g. a play-mode-entering tool then reports "already in
            // play mode" even though its first execution succeeded).
            CommandReplayCache.FlushPendingPersists();

            lock (_lifecycleLock)
            {
                _running = false;
                _cts?.Cancel();
            }

            while (true)
            {
                QueuedMainThreadWork queuedWork;
                lock (_lifecycleLock)
                {
                    if (!_mainThreadQueue.TryDequeue(out queuedWork)) break;
                    Interlocked.Decrement(ref _mainThreadQueueCount);
                    if (queuedWork.ToolWork) Interlocked.Decrement(ref _pendingToolWork);
                }
                queuedWork.Cancel();
            }

            // Timers first, then the port file (under the write lock, so an
            // in-flight timer write cannot resurrect it).
            _portFileTimer?.Dispose();
            _portFileTimer = null;

            _modalWatchdog?.Dispose();
            _modalWatchdog = null;

            SourceFreshness.StopBackground();

            _pump?.Dispose();
            _pump = null;
            EditorAutoTick.EndTaskTracking();

            _listener?.Stop();

            lock (_clients)
            {
                foreach (var c in _clients)
                {
                    try { c.Close(); } catch { }
                }
                _clients.Clear();
                _admitted.Clear();
            }

            try { lock (_portFileLock) System.IO.File.Delete(PortFilePath); } catch { }

            Debug.Log($"{Tag} Stopped");
        }

        private static async Task AcceptClientsAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    var client = await _listener.AcceptTcpClientAsync();
                    var accepted = false;
                    int occupied;
                    lock (_clients)
                    {
                        occupied = _clients.Count;
                        if (occupied < MaxClients)
                        {
                            _clients.Add(client);
                            accepted = true;
                        }
                    }
                    if (!accepted)
                    {
                        // Publish the current sample before the refused client reads status.
                        WritePortFile();
                        await RejectClientAtCapacityAsync(client, ct, occupied);
                        continue;
                    }
                    Debug.Log($"{Tag} Client connected");
                    ObserveBackgroundTask(HandleClientAsync(client, ct), "Client handler");
                }
                catch (ObjectDisposedException) { break; }
                catch (SocketException) when (ct.IsCancellationRequested) { break; }
                catch (Exception ex)
                {
                    Debug.LogError($"{Tag} Accept error: {ex.Message}");
                }
            }
        }

        internal static async Task RejectClientAtCapacityAsync(TcpClient client, CancellationToken ct, int? occupied = null)
        {
            string message = $"Unity Editor client limit ({MaxClients}) reached. Close an unused connection or retry when a slot is free.";
            // Unity captures informational Debug logs in BuildReports too. Report this expected refusal on the wire.

            using (client)
            using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                deadline.CancelAfter(TimeSpan.FromMilliseconds(500));
                using var abort = deadline.Token.Register(client.Close);
                try
                {
                    var stream = client.GetStream();
                    using var reader = new BoundedLineReader(stream, new UTF8Encoding(false, true), MaxHelloLineBytes);
                    // Consume the eager hello before closing so Windows can deliver the reply.
                    // The accept loop handles at most one overflow socket, with no session or tool access.
                    var hello = await reader.ReadLineAsync(deadline.Token);
                    if (hello.Status != BoundedLineReader.ReadStatus.Success) return;

                    using var writeLock = new SemaphoreSlim(1, 1);
                    await WriteCapacityReply(stream, writeLock, message, deadline.Token, occupied);
                }
                catch (OperationCanceledException) when (deadline.IsCancellationRequested) { }
                catch (ObjectDisposedException) when (deadline.IsCancellationRequested) { }
                catch (IOException) { } // The overflow client closed before reading the reply.
                catch (SocketException) { }
            }
        }

        internal static Dictionary<string, object> CapacityRefusal(string message, int? occupied, bool reservedSlot)
        {
            var reply = new Dictionary<string, object> {
                { "type", "rejected" }, { "code", "EDITOR_CLIENT_LIMIT" }, { "error", message },
                { "clientCapacity", DescribeClientCapacity(occupied) }
            };
            if (reservedSlot) reply["reservedSlot"] = true;
            return reply;
        }

        private static Task WriteCapacityReply(NetworkStream stream, SemaphoreSlim writeLock, string message,
            CancellationToken ct, int? occupied, bool reservedSlot = false) =>
            WriteLineAsync(stream, writeLock, MiniJSON.Serialize(CapacityRefusal(message, occupied, reservedSlot)), ct);

        private static async Task HandleClientAsync(TcpClient client, CancellationToken ct)
        {
            var stream = client.GetStream();
            // The handshake line is read with the small hello limit, so an unauthenticated
            // client cannot make the Editor buffer a 4 MiB line; raised after the hello.
            using var reader = new BoundedLineReader(stream, new UTF8Encoding(false, true), MaxHelloLineBytes);
            // Serializes writes so heartbeats and responses from concurrent
            // requests never interleave on the wire. Not disposed: in-flight
            // requests may still hold it after the client disconnects.
            var writeLock = new SemaphoreSlim(1, 1);
            var authenticated = false;
            using var helloDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            using var abortHello = helloDeadline.Token.Register(client.Close);

            try
            {
                while (!ct.IsCancellationRequested && client.Connected)
                {
                    var read = await reader.ReadLineAsync(ct);
                    if (read.Status == BoundedLineReader.ReadStatus.EndOfStream) break;
                    if (read.Status == BoundedLineReader.ReadStatus.TooLong)
                    {
                        if (!authenticated)
                        {
                            Debug.LogWarning($"{Tag} Rejected connection: first message is longer than {MaxHelloLineBytes} bytes");
                            break;
                        }
                        await WriteProtocolErrorAsync(stream, writeLock, null,
                            $"Request line exceeds the {MaxRequestLineBytes}-byte limit; split or reduce the request payload.", ct, ToolErrorCodes.InvalidRequest);
                        break;
                    }
                    if (read.Status == BoundedLineReader.ReadStatus.InvalidEncoding)
                    {
                        await WriteProtocolErrorAsync(stream, writeLock, null, "Request line is not valid UTF-8.", ct, ToolErrorCodes.InvalidRequest);
                        break;
                    }

                    var trimmed = read.Line.Trim();
                    if (string.IsNullOrEmpty(trimmed)) continue;

                    // ── Handshake: the FIRST message must be a "hello" carrying
                    // the session token from the port file. On success the reply
                    // is an eager "welcome" with the full tool metadata + hash,
                    // saving the client a discovery round-trip. Anything else
                    // (or a bad token) closes the connection.
                    if (!authenticated)
                    {
                        if (!TryAuthenticate(trimmed, out var clientToolsHash, out var reconnectKey))
                        {
                            Debug.LogWarning($"{Tag} Rejected connection: bad or missing handshake");
                            break;
                        }
                        helloDeadline.CancelAfter(Timeout.Infinite);
                        reader.MaxLineBytes = MaxRequestLineBytes;
                        int otherClients;
                        lock (_clients)
                        {
                            otherClients = _clients.Count(c => c != client);
                            authenticated = TryTakeTransitionSlot(_admitted.Values, _reserved,
                                PendingTransitionClients, reconnectKey, ReservationsExpired, MaxClients);
                            if (authenticated) _admitted[client] = reconnectKey;
                        }
                        if (!authenticated)
                        {
                            await WriteCapacityReply(stream, writeLock,
                                $"Unity Editor client limit ({MaxClients}): remaining slots are reserved for clients reconnecting after Play mode reload. Retry shortly.", ct, otherClients, reservedSlot: true);
                            break;
                        }
                        await SendWelcomeAsync(stream, writeLock, clientToolsHash, ct);
                        _welcomedClients[stream] = writeLock;
                        continue;
                    }

                    // Await admission in this connection's read loop. This
                    // applies TCP backpressure without creating an unbounded
                    // collection of tasks waiting for a global request slot.
                    await _requestSlots.WaitAsync(ct);
                    var requestTask = ProcessRequestAsync(trimmed, stream, writeLock, ct);
                    ObserveRequestTask(requestTask, trimmed);
                }
            }
            catch (OperationCanceledException)
            {
                // Server shutdown / domain reload tearing the socket down — routine.
            }
            catch (Exception ex)
            {
                // Teardown (Stop() during a domain reload) aborts every client
                // socket at once — logging each would spam N lines of noise.
                bool running;
                lock (_lifecycleLock) running = _running;
                if (running)
                    // NoStacktrace: the trace contains "IOException"/"SocketException"
                    // frames that trip substring-based console-error classifiers.
                    Debug.LogFormat(LogType.Log, LogOption.NoStacktrace, null,
                        "{0} Client disconnected: {1}", Tag, ex.Message);
            }
            finally
            {
                lock (_clients)
                {
                    _clients.Remove(client);
                    _admitted.Remove(client);
                }
                _welcomedClients.TryRemove(stream, out _);
                try { client.Close(); } catch { }
            }
        }

        /// <summary>
        /// Validates the first message of a connection: {"type":"hello","token":…}.
        /// Also extracts the client's cached toolsHash (optional) so the welcome
        /// can omit the tool list when nothing changed. A first line longer than
        /// <see cref="MaxHelloLineBytes"/> is refused unparsed; malformed JSON, or JSON
        /// nested deeper than <see cref="MiniJSON.MaxDepth"/>, is refused as well.
        /// </summary>
        internal static bool TryAuthenticate(string json, out string clientToolsHash, out string reconnectKey)
        {
            clientToolsHash = null;
            reconnectKey = null;
            if (json == null || json.Length > MaxHelloLineBytes || Encoding.UTF8.GetByteCount(json) > MaxHelloLineBytes)
            {
                Debug.LogWarning($"{Tag} Handshake: first message is longer than {MaxHelloLineBytes} bytes");
                return false;
            }
            try
            {
                if (MiniJSON.Deserialize(json) is not Dictionary<string, object> dict)
                {
                    Debug.LogWarning($"{Tag} Handshake: first message is not a JSON object");
                    return false;
                }
                if (dict.TryGetValue("type", out var t) && t?.ToString() != "hello")
                {
                    Debug.LogWarning($"{Tag} Handshake: first message type '{t}' ≠ hello");
                    return false;
                }
                if (!dict.TryGetValue("token", out var tok))
                {
                    Debug.LogWarning($"{Tag} Handshake: hello carried no token");
                    return false;
                }
                if (dict.TryGetValue("toolsHash", out var h)) clientToolsHash = h?.ToString();
                // Constant-time-ish comparison is unnecessary here (loopback,
                // random 128-bit value), a plain equality check suffices.
                var supplied = tok?.ToString() ?? "";
                if (supplied != SessionToken)
                {
                    // An empty token almost always means the bridge could not find
                    // this session's port file (it carries the token) — point the
                    // reader straight at the fix instead of leaving them to dig.
                    var hint = string.IsNullOrEmpty(supplied)
                        ? $" The client sent no token, which usually means it did not read this session's port file ({PortFilePath}). " +
                          "Make sure the MCP server is configured with UNITY_PROJECT_PATH pointing at this project, or update the bridge (newer versions auto-discover port files)."
                        : string.Empty;
                    Debug.LogWarning($"{Tag} Handshake: {DescribeTokenMismatch(supplied, SessionToken)}{hint}");
                    return false;
                }
                if (dict.TryGetValue("reconnectKey", out var key) && key is string value && IsReconnectKey(value))
                    reconnectKey = value;
                return true;
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"{Tag} Handshake: parse error {ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// True when a tool_call is refused up front because the project disables its tool:
        /// not for a request id that already completed (replay cache), is still running
        /// (in-flight join), or that a domain reload cut off (its ExecutionLedger record),
        /// whose real answer the client gets instead. ToolRegistry.Execute still refuses
        /// a fresh run.
        /// </summary>
        internal static bool RefusesAsDisabled(string tool, string requestId) =>
            ToolDenylist.IsDisabled(tool) && CommandReplayCache.TryGet(requestId) == null &&
            !_inFlightToolCalls.ContainsKey(requestId) && !_ledgerIdsAtLoad.ContainsKey(requestId);

        // Request ids the ExecutionLedger knew when this domain loaded: calls a reload cut
        // off. Their re-send must reach RunGuarded (INTERRUPTED, or a resume) instead of
        // being told the tool is disabled as if it never ran. The ledger lives in
        // SessionState, which only the main thread may read, so the ids are copied here
        // before the listener opens.
        private static readonly ConcurrentDictionary<string, byte> _ledgerIdsAtLoad = new();

        /// <summary>Copies the ExecutionLedger's request ids. Main thread only.</summary>
        internal static void CaptureLedgerIds()
        {
            _ledgerIdsAtLoad.Clear();
            foreach (var requestId in ExecutionLedger.RecordedIds()) _ledgerIdsAtLoad[requestId] = 0;
        }

        /// <summary>
        /// The console line for a rejected token. It names fingerprints, never token
        /// characters: the console and Editor.log are read back by MCP tools and pasted
        /// into reports. Equal fingerprints still show that the client sent this
        /// session's token, and different ones show a stale or foreign one.
        /// </summary>
        internal static string DescribeTokenMismatch(string supplied, string expected) =>
            $"token mismatch (got fingerprint {TokenFingerprint(supplied)}, expected {TokenFingerprint(expected)}).";

        /// <summary>The first 8 hex characters of the token's SHA-256, or "&lt;empty&gt;".</summary>
        internal static string TokenFingerprint(string token)
        {
            if (string.IsNullOrEmpty(token)) return "<empty>";
            using var sha = System.Security.Cryptography.SHA256.Create();
            var bytes = sha.ComputeHash(Encoding.UTF8.GetBytes(token));
            return BitConverter.ToString(bytes, 0, 4).Replace("-", "").ToLowerInvariant();
        }

        private static Task SendWelcomeAsync(NetworkStream stream, SemaphoreSlim writeLock, string clientToolsHash, CancellationToken ct) =>
            WriteLineAsync(stream, writeLock, MiniJSON.Serialize(BuildWelcome(clientToolsHash)), ct);

        internal static Dictionary<string, object> BuildWelcome(string clientToolsHash)
        {
            var welcome = new Dictionary<string, object>
            {
                { "type", "welcome" },
                { "clientCapacity", DescribeClientCapacity() },
                { "unityVersion", _welcomeUnityVersion },
                { "project", _welcomeProject },
                { "state", EditorStateSampler.CurrentState() },
                { "capabilities", new List<object>(Capabilities) }
            };
            if (!string.IsNullOrEmpty(_pluginVersion)) welcome["pluginVersion"] = _pluginVersion;
            welcome["editorSession"] = _editorSession;
            if (!string.IsNullOrEmpty(_launchInfo)) welcome["info"] = _launchInfo;
            if (EditorHealth.ModalPresent)
                welcome["dialog"] = new Dictionary<string, object>
                {
                    { "title", EditorHealth.ModalTitle },
                    { "message", EditorHealth.ModalText },
                    { "buttons", EditorHealth.ModalButtons }
                };
            try { ToolRegistry.AddWelcomeCatalog(welcome, clientToolsHash); }
            catch (Exception)
            {
                // A faulty catalog still permits authenticated main-thread-free
                // diagnostics. Never confirm a stale hash or bypass policy here.
                welcome["toolsHash"] = "";
                welcome["toolsError"] = true;
            }
            return welcome;
        }

        // The bridge writes the request id as the last key ({…,"id":"…"}).
        private static readonly System.Text.RegularExpressions.Regex TrailingRequestIdPattern = new System.Text.RegularExpressions.Regex(
            "\"id\"\\s*:\\s*\"([A-Za-z0-9._-]{1," + MaxRequestIdChars + "})\"\\s*\\}\\s*$",
            System.Text.RegularExpressions.RegexOptions.CultureInvariant);

        /// <summary>
        /// The id a request line that did not parse ends with, or null: its parse error then
        /// answers the call waiting for it. Only the end of the line is searched.
        /// </summary>
        internal static string TrailingRequestId(string line)
        {
            if (string.IsNullOrEmpty(line)) return null;
            var tail = line.Length > 512 ? line.Substring(line.Length - 512) : line;
            var match = TrailingRequestIdPattern.Match(tail);
            return match.Success ? match.Groups[1].Value : null;
        }

        private static async Task ProcessRequestAsync(string json, NetworkStream stream, SemaphoreSlim writeLock, CancellationToken ct)
        {
            Dictionary<string, object> dict;
            string parseError = null;
            // Malformed JSON, or JSON nested deeper than MiniJSON.MaxDepth, is answered
            // like any other bad request instead of failing the request task unanswered.
            try { dict = MiniJSON.Deserialize(json) as Dictionary<string, object>; }
            catch (Exception ex) { dict = null; parseError = ex.Message; }
            if (parseError != null)
            {
                await WriteProtocolErrorAsync(stream, writeLock, TrailingRequestId(json), $"Request is not valid JSON: {parseError}", ct, ToolErrorCodes.InvalidRequest);
                return;
            }
            if (dict == null)
            {
                await WriteProtocolErrorAsync(stream, writeLock, null, "Request must be a JSON object.", ct, ToolErrorCodes.InvalidRequest);
                return;
            }

            var id = dict.ContainsKey("id") ? dict["id"]?.ToString() : null;
            if (!IsValidRequestId(id))
            {
                await WriteProtocolErrorAsync(stream, writeLock, null,
                    $"Request id must be 1-{MaxRequestIdChars} ASCII letters, digits, dots, underscores, or hyphens.", ct, ToolErrorCodes.InvalidRequest);
                return;
            }

            var type = dict.ContainsKey("type") ? dict["type"]?.ToString() : "";
            var tool = dict.ContainsKey("tool") ? dict["tool"]?.ToString() : "";
            var prms = dict.ContainsKey("params") ? dict["params"] as Dictionary<string, object> : new Dictionary<string, object>();

            if (type == "ping")
            {
                await WriteLineAsync(stream, writeLock, MiniJSON.Serialize(new Dictionary<string, object>
                {
                    { "id", id },
                    { "type", "pong" }
                }), ct);
                return;
            }

            if (type == "cancel")
            {
                var targetId = dict.ContainsKey("targetId") ? dict["targetId"]?.ToString() : null;
                await WriteLineAsync(stream, writeLock, MiniJSON.Serialize(new Dictionary<string, object>
                {
                    { "id", id },
                    { "result", CancelRequest(targetId) }
                }), ct);
                return;
            }

            if (type == "job_status" || type == "job_cancel" || type == "job_list")
            {
                object payload;
                if (type == "job_list")
                {
                    payload = new Dictionary<string, object> { { "jobs", JobRegistry.List() } };
                }
                else
                {
                    var jobId = dict.ContainsKey("jobId") ? dict["jobId"]?.ToString() : null;
                    if (string.IsNullOrEmpty(jobId))
                    {
                        await WriteProtocolErrorAsync(stream, writeLock, id, "jobId is required.", ct, ToolErrorCodes.InvalidArgs);
                        return;
                    }
                    if (type == "job_cancel")
                    {
                        CancelJob(jobId, out var status);
                        var described = JobRegistry.Describe(jobId);
                        described["cancel"] = status;
                        payload = described;
                    }
                    else payload = JobRegistry.Describe(jobId);
                }
                await WriteLineAsync(stream, writeLock, MiniJSON.Serialize(new Dictionary<string, object>
                {
                    { "id", id },
                    { "result", payload }
                }), ct);
                return;
            }

            if (type == "_get_tools_metadata")
            {
                var metadata = ToolRegistry.GetToolsMetadata();
                await WriteLineAsync(stream, writeLock, MiniJSON.Serialize(new Dictionary<string, object>
                {
                    { "id", id },
                    { "result", metadata }
                }), ct);
                return;
            }

            if (type == "list_tools")
            {
                var tools = ToolRegistry.GetToolNames().Where(name => !ToolDenylist.IsHidden(name)).ToList();
                await WriteLineAsync(stream, writeLock, MiniJSON.Serialize(new Dictionary<string, object>
                {
                    { "id", id },
                    { "result", tools }
                }), ct);
                return;
            }

            if (type == "list_resources")
            {
                await RunOnMainThreadAndRespondAsync(id, stream, writeLock, () => ResourceRegistry.ListResources(), ct);
                return;
            }

            if (type == "resource_versions")
            {
                var uris = dict.TryGetValue("uris", out var value) ? value as List<object> : null;
                await RunOnMainThreadAndRespondAsync(id, stream, writeLock, () => ResourceVersions.Read(uris), ct);
                return;
            }

            if (type == "read_resource")
            {
                var uri = dict.ContainsKey("uri") ? dict["uri"]?.ToString() : "";
                await RunOnMainThreadAndRespondAsync(id, stream, writeLock, () => ResourceRegistry.ReadResource(uri), ct);
                return;
            }

            if (type == "tool_call" && !string.IsNullOrEmpty(tool))
            {
                // A tool the project disables is refused for every client, before the
                // settle and dialog gates, so the answer is final rather than "retry".
                // A re-sent id that already ran, is still running or was cut off by a
                // reload keeps its real answer (replay cache, in-flight join, or
                // INTERRUPTED from RunGuarded through the ExecutionLedger): it is not
                // told "disabled" as if it never ran (RefusesAsDisabled).
                // ToolRegistry.Execute refuses fresh executions too.
                if (RefusesAsDisabled(tool, id))
                {
                    await WriteLineAsync(stream, writeLock, MiniJSON.Serialize(new Dictionary<string, object>
                    {
                        { "id", id },
                        { "result", ToolDenylist.Error(tool) }
                    }), ct);
                    return;
                }

                // Main-thread-free tools (manage_dialog) run right here on the
                // request thread: queueing them would put them behind the very
                // blockage they exist to clear. They touch no Unity API, so no
                // marshalling is needed — and no replay-cache entry either,
                // since re-running one is a fresh look at live window state
                // rather than a repeated mutation of the project.
                if (ToolRegistry.IsMainThreadFree(tool, prms))
                {
                    string offThreadResponse;
                    try
                    {
                        offThreadResponse = MiniJSON.Serialize(new Dictionary<string, object>
                        {
                            { "id", id },
                            { "result", ToolRegistry.Execute(tool, prms) }
                        });
                    }
                    catch (Exception ex)
                    {
                        offThreadResponse = SerializeError(id, ex.Message, ToolErrorCodes.ToolException);
                    }
                    await WriteLineAsync(stream, writeLock, offThreadResponse, ct);
                    return;
                }

                // Settle gate (borrowed from Unity's pipeline package): on a cold
                // project import the editor cannot service main-thread work yet.
                // Refuse fast with a retryable, structured error instead of
                // queueing into a wall — the TS bridge retries settling errors
                // transparently. One-way per session, so this never fires for a
                // mid-session domain reload. Not replay-cached: the tool never ran.
                if (!EditorStateSampler.Settled)
                {
                    var snapshot = EditorStateSampler.Snapshot();
                    var state = EditorStateModel.DeriveCurrent(snapshot);
                    var importing = state == EditorStates.Reloading && snapshot.IsUpdating && !EditorStateModel.IsStale(snapshot);
                    var busyData = new Dictionary<string, object> { { "busyReason", EditorStates.Settling }, { "state", state } };
                    if (importing) busyData["startupPhase"] = "importing";
                    await WriteLineAsync(stream, writeLock, SerializeError(id,
                        importing ? "Unity is importing assets during startup. Retry the readiness probe once the editor is ready." :
                        "The Unity editor is still settling after startup (importing assets / compiling scripts), so main-thread tools cannot run yet. Retry shortly, or poll unity_get_status until state is 'ready'.",
                        ToolErrorCodes.EditorBusy, retryable: true,
                        data: busyData), ct);
                    return;
                }

                // Dialog gate: a modal dialog owns the main thread. Queueing a
                // NEW call behind it only adds a 15s stall before the same
                // answer; refuse immediately with the dialog attached so the
                // agent can answer it (unity_manage_dialog) and retry. Calls
                // that were already queued when the dialog appeared still
                // execute by themselves once it closes.
                if (EditorHealth.ModalPresent)
                {
                    var busyData = WithBlockFields(new Dictionary<string, object>
                    {
                        { "busyReason", EditorStates.BlockedByDialog },
                        { "state", EditorStateSampler.CurrentState() }
                    });
                    var primary = DialogTracker.Primary();
                    if (primary != null) busyData["dialog"] = primary.Describe();
                    await WriteLineAsync(stream, writeLock, SerializeError(id, EditorHealth.Describe(),
                        ToolErrorCodes.EditorBusy, retryable: true, data: busyData), ct);
                    return;
                }

                // Detached execution: the call is queued like any other but the
                // client gets {jobId} right away and fetches the result later via
                // job_status (unity_job). `detach` may ride on the frame or, for
                // agents, inside the params — it is never seen by the tool.
                var detach = dict.TryGetValue("detach", out var detachFrame) && detachFrame is bool df && df;
                if (prms != null && prms.TryGetValue("detach", out var detachParam))
                {
                    if (detachParam is bool dp && dp) detach = true;
                    else if (detachParam is string ds && string.Equals(ds, "true", StringComparison.OrdinalIgnoreCase)) detach = true;
                    prms = new Dictionary<string, object>(prms);
                    prms.Remove("detach");
                }

                var privateReservation = PrivateReservationCall(tool, prms);
                if (detach && privateReservation)
                {
                    await WriteProtocolErrorAsync(stream, writeLock, id, "Send reservation credentials and claims synchronously.", ct, ToolErrorCodes.InvalidArgs);
                    return;
                }
                var signature = BuildToolCallSignature(tool, prms);
                // Idempotent retries: if this requestId already completed (e.g.
                // the response was lost to a domain reload and the client
                // re-sent), replay the cached response instead of re-executing.
                var cached = CommandReplayCache.TryGet(id);
                if (cached != null)
                {
                    var cachedSignature = CommandReplayCache.TryGetSignature(id);
                    if (cachedSignature != null && !SignatureMatches(cachedSignature, signature, tool, prms))
                    {
                        await WriteProtocolErrorAsync(stream, writeLock, id,
                            "Request id already completed with a different tool or params; use a new request id.", ct, ToolErrorCodes.RequestIdConflict);
                        return;
                    }
                    await WriteLineAsync(stream, writeLock, cached, ct);
                    return;
                }

                var candidate = new InFlightToolCall(signature, id, tool, prms, ct, detach);
                var inFlight = _inFlightToolCalls.GetOrAdd(id, candidate);
                if (!string.Equals(inFlight.Signature, signature, StringComparison.Ordinal))
                {
                    await WriteProtocolErrorAsync(stream, writeLock, id,
                        "Request id is already in flight with a different tool or params; use a new request id.", ct, ToolErrorCodes.RequestIdConflict);
                    return;
                }

                // TOCTOU guard: the TryGet above can miss while the original
                // execution is finishing. ExecuteOnMainThreadAsync stores the
                // response in the replay cache BEFORE its task completes, and
                // the in-flight entry is only removed in a continuation AFTER
                // that task completes — so cache-store strictly precedes
                // in-flight removal. Therefore, if the original's entry was
                // already gone at GetOrAdd time (we won insertion with our own
                // candidate), its response is already visible in the cache;
                // this re-check catches it and replays instead of executing
                // the tool a second time. If the entry was still present, we
                // lost insertion and simply await the original's task below.
                if (ReferenceEquals(inFlight, candidate))
                {
                    var replay = CommandReplayCache.TryGet(id);
                    if (replay != null)
                    {
                        // Value-matched removal: only drop OUR candidate, never
                        // a newer in-flight entry registered under the same id.
                        ((ICollection<KeyValuePair<string, InFlightToolCall>>)_inFlightToolCalls)
                            .Remove(new KeyValuePair<string, InFlightToolCall>(id, candidate));

                        var replaySignature = CommandReplayCache.TryGetSignature(id);
                        if (replaySignature != null && !SignatureMatches(replaySignature, signature, tool, prms))
                        {
                            await WriteProtocolErrorAsync(stream, writeLock, id,
                                "Request id already completed with a different tool or params; use a new request id.", ct, ToolErrorCodes.RequestIdConflict);
                            return;
                        }
                        await WriteLineAsync(stream, writeLock, replay, ct);
                        return;
                    }
                }

                var responseTask = inFlight.GetResponseTask();
                if (inFlight.JobCapacityRejected)
                {
                    inFlight.EnsureCleanup(responseTask);
                    await WriteLineAsync(stream, writeLock, await responseTask, ct);
                    return;
                }
                if (detach && TrackDetached(id, tool, prms, inFlight, responseTask, null, resumed: false))
                {
                    await WriteLineAsync(stream, writeLock, MiniJSON.Serialize(new Dictionary<string, object>
                    {
                        { "id", id },
                        { "result", DetachAck(id, tool) }
                    }), ct);
                    return;
                }
                inFlight.BeginRelay();
                inFlight.EnsureCleanup(responseTask);
                // A relay that stops waiting (dialog, stall, or queued behind
                // known work) first turns the call into a job under its request
                // id, so its eventual result stays reachable via unity_job.
                await RelayExecutionAsync(id, responseTask, inFlight.AfterResponse, stream, writeLock, ct, inFlight,
                    () => !privateReservation && TrackDetached(id, tool, prms, inFlight, responseTask, null, resumed: false));
                return;
            }

            await WriteProtocolErrorAsync(stream, writeLock, id, $"Unknown request type: {type}", ct, ToolErrorCodes.UnknownRequestType);
        }

        internal static bool PrivateReservationCall(string tool, Dictionary<string, object> args)
        {
            if (args == null) return false;
            if (ContainsReservationToken(args)) return true;
            if (tool == "team") return args.ContainsKey("token") || ToolRegistry.GetString(args, "action") == "claim";
            if (tool == "batch" && args.TryGetValue("operations", out var raw) && raw is List<object> operations)
                foreach (var item in operations)
                    if (item is Dictionary<string, object> op &&
                        (BatchPolicy.NormalizeToolName(ToolRegistry.GetString(op, "tool")) == "team" ||
                        BatchPolicy.NormalizeToolName(ToolRegistry.GetString(op, "command")) == "team"))
                        return true;
            return false;
        }

        private static bool ContainsReservationToken(object node)
        {
            if (node is Dictionary<string, object> fields)
                return fields.ContainsKey("teamToken") || fields.Values.Any(ContainsReservationToken);
            if (node is List<object> items) return items.Any(ContainsReservationToken);
            return false;
        }

        // A retry must not run a completed mutation twice. Retain the receipt
        // under its request signature without retaining a private response.
        internal static string PrivateReservationReceipt(string id) =>
            SerializeError(id, "This reservation call already ran. Its private response was not retained. Inspect team status.",
                "RESERVATION_RESPONSE_PRIVATE");

        /// <summary>The immediate answer to a detached call: a job description like any other (terminal:false).</summary>
        internal static Dictionary<string, object> DetachAck(string id, string tool) => new Dictionary<string, object>
        {
            { "jobId", id },
            { "tool", tool },
            { "state", JobStates.Queued },
            { "terminal", false },
            { "note", "Detached: wait for the result with unity_job {action:'wait', jobId} (retained for 1 hour; a domain reload picks the job up again in the new domain), unity_job {action:'cancel', jobId} to stop it." }
        };

        /// <summary>Records a detached call in the JobRegistry and completes the record when the call finishes.</summary>
        private static bool TrackDetached(string id, string tool, Dictionary<string, object> prms, InFlightToolCall inFlight,
            Task<string> responseTask, DateTime? submittedAtUtc, bool resumed)
        {
            // Once per call: a re-sent detach, or a second relay giving up on the same call, keeps the record.
            if (!inFlight.TryRegisterJob(prms, submittedAtUtc, resumed)) return false;
            if (!inFlight.TryMarkTracked()) return true;
            inFlight.EnsureCleanup(responseTask);
            ObserveBackgroundTask(responseTask.ContinueWith(done =>
            {
                if (done.IsFaulted) { _ = done.Exception; JobRegistry.Complete(id, SerializeError(id, done.Exception?.GetBaseException().Message ?? "job failed", ToolErrorCodes.ToolException)); }
                // SERVER_STOPPING while the server really stops = the reload's queue
                // drop cut the job off before it ran: it stays "reloading" for the next domain.
                else JobRegistry.Complete(id, done.Result, serverStopping: !IsRunning);
                // The post-response hook (e.g. unlocking a deferred reload) must still run.
                inFlight.AfterResponse.MarkExecutionTerminal();
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default), "Detached job completion");
            return true;
        }

        private static bool IsRunning
        {
            get { lock (_lifecycleLock) return _running; }
        }

        /// <summary>
        /// Static ctor, before the listener opens: adopt the detached jobs the
        /// last domain reload cut off (JobRegistry.AdoptInterrupted). A job whose
        /// response reached the replay cache just before the reload completes
        /// right away (Preload already ran).
        /// </summary>
        private static void AdoptDetachedJobs()
        {
            try
            {
                foreach (var record in JobRegistry.AdoptInterrupted(DateTime.UtcNow))
                {
                    var cached = CommandReplayCache.TryGet(record.Id);
                    if (cached != null) JobRegistry.Complete(record.Id, cached);
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"{Tag} Could not adopt detached jobs after the reload: {ex.Message}");
            }
        }

        /// <summary>
        /// After a domain reload: the adopted detached jobs are dispatched again
        /// under their own id. Nobody else re-sends them (the client already
        /// holds a jobId), and this path gives them the same treatment as a bridge
        /// re-send: a job that never ran runs now, a tool that can resume resumes
        /// (execute_menu_item keeps waiting for its runner), and any other mutating
        /// call answers INTERRUPTED through the ExecutionLedger. Each record is
        /// re-checked right before dispatch: a job canceled, completed, or
        /// superseded by a bridge re-send since adoption is skipped.
        /// </summary>
        private static void ResumeDetachedJobs()
        {
            if (!_running || _cts == null) return;
            foreach (var record in JobRegistry.TakeAdopted())
            {
                try
                {
                    if (!(MiniJSON.Deserialize(record.ParamsJson ?? "") is Dictionary<string, object> prms)) continue;
                    var cached = CommandReplayCache.TryGet(record.Id);
                    if (cached != null)
                    {
                        // It completed just before the reload; only the job record missed it.
                        JobRegistry.Complete(record.Id, cached);
                        continue;
                    }
                    var signature = BuildToolCallSignature(record.Tool, prms);
                    var call = new InFlightToolCall(signature, record.Id, record.Tool, prms, _cts.Token, detached: true, submittedAtUtc: record.SubmittedAtUtc, resumed: true);
                    if (!_inFlightToolCalls.TryAdd(record.Id, call))
                    {
                        // A bridge re-send under this id runs it already: the job follows that
                        // call to its result instead of staying "reloading" (and re-adopted) forever.
                        if (_inFlightToolCalls.TryGetValue(record.Id, out var resent) && JobRegistry.TryClaimAdopted(record))
                            TrackDetached(record.Id, record.Tool, prms, resent, resent.GetResponseTask(), record.SubmittedAtUtc, resumed: true);
                        continue;
                    }
                    // Added first, claimed second: a job_cancel in between finds it in flight.
                    if (!JobRegistry.TryClaimAdopted(record))
                    {
                        ((ICollection<KeyValuePair<string, InFlightToolCall>>)_inFlightToolCalls)
                            .Remove(new KeyValuePair<string, InFlightToolCall>(record.Id, call));
                        continue;
                    }
                    TrackDetached(record.Id, record.Tool, prms, call, call.GetResponseTask(), record.SubmittedAtUtc, resumed: true);
                    Debug.Log($"{Tag} Picked up detached job {record.Id} ({record.Tool}) after the domain reload.");
                }
                catch (Exception ex)
                {
                    Debug.LogWarning($"{Tag} Could not pick up detached job {record.Id} after the reload: {ex.Message}");
                }
            }
        }

        /// <summary>
        /// unity_cancel's `cancel` request: {targetId, status, note}. The same
        /// job-aware path as unity_job cancel, so a call that is (or became) a
        /// job records the cancel and a domain reload never dispatches it again,
        /// and an adopted job still waiting to be picked up after a reload is
        /// canceled too (it is in no queue yet).
        /// </summary>
        internal static Dictionary<string, object> CancelRequest(string targetId)
        {
            string status, note;
            if (string.IsNullOrEmpty(targetId))
            {
                status = "error";
                note = "targetId is required.";
            }
            else if (JobRegistry.TryCancelContinuation(targetId))
            {
                status = "cancel_requested";
                note = $"The request answered TIMEOUT but its Task keeps running; McpCancellation.Token was canceled so code that checks it stops. Its final result lands in unity_job {{action:'wait', jobId:'{targetId}'}}.";
            }
            else if (CommandReplayCache.TryGet(targetId) != null)
            {
                status = "already_completed";
                note = "The request already finished; its cached response replays on retry.";
            }
            else if (TryCancelInFlight(targetId, out status) || TryCancelAdopted(targetId, out status))
            {
                note = status == "canceled"
                    ? "The request was still queued (or waiting to be picked up again after a domain reload) and will NOT execute."
                    : "The request is already executing on the Unity main thread, which cannot be aborted. A cooperative cancellation was requested: tools with cooperative checks (wait_for polls, batch op boundaries, execute_menu_item waits, run_command code that calls UnityMCP.McpCancellation.ThrowIfCancellationRequested(), …) stop at their next check and report canceled; a tool without one runs to completion. Verify editor state afterwards rather than assuming it did not happen.";
            }
            else
            {
                status = "not_found";
                note = "No queued or in-flight request with that id.";
            }
            return new Dictionary<string, object> { { "targetId", targetId }, { "status", status }, { "note", note } };
        }

        /// <summary>
        /// unity_job cancel. <paramref name="status"/>: canceled (it will not
        /// run), cancel_requested (running: cooperative token signaled),
        /// already_completed or not_found.
        /// </summary>
        private static void CancelJob(string jobId, out string status)
        {
            if (TryCancelInFlight(jobId, out status) || TryCancelAdopted(jobId, out status)) return;
            // run_command answered TIMEOUT but its Task is still tracked.
            if (JobRegistry.TryCancelContinuation(jobId)) { status = "cancel_requested"; return; }
            status = CommandReplayCache.TryGet(jobId) != null ? "already_completed" : "not_found";
        }

        /// <summary>
        /// An adopted job not dispatched yet never runs again; one claimed for
        /// dispatch in between is in flight by now and canceled there.
        /// </summary>
        private static bool TryCancelAdopted(string jobId, out string status)
        {
            status = null;
            if (JobRegistry.CancelAdopted(jobId, out var adopted))
            {
                // A bridge re-send under the same id (its answer lost to the reload) must not run it either.
                if (MiniJSON.Deserialize(adopted.ParamsJson ?? "") is Dictionary<string, object> prms)
                    CancelMarkers.Record(jobId, adopted.Tool, BuildToolCallSignature(adopted.Tool, prms), wasExecuting: !adopted.NeverRan, DateTime.UtcNow);
                status = "canceled";
                return true;
            }
            return TryCancelInFlight(jobId, out status);
        }

        private static bool TryCancelInFlight(string jobId, out string status)
        {
            status = null;
            if (!_inFlightToolCalls.TryGetValue(jobId, out var running)) return false;
            status = running.TryCancel();
            // Persisted before the cancel is answered: a domain reload that cuts the
            // call off drops its token, and the bridge's re-send would otherwise
            // resume (or run) it. Same for unity_cancel and unity_job cancel.
            CancelMarkers.Record(jobId, running.Tool, running.Signature, wasExecuting: status == "cancel_requested", DateTime.UtcNow);
            if (status == "canceled") JobRegistry.MarkCanceled(jobId);
            // Remembered in the status file: a reload never dispatches it again.
            else JobRegistry.MarkCancelRequested(jobId);
            return true;
        }

        private static bool IsProgressFresh(string requestId)
        {
            var age = McpProgress.ExplicitAgeMs(requestId);
            return age >= 0 && age < EditorBusy.ProgressFreshMs;
        }

        /// <summary>Executing MCP calls and adopted detached jobs, for EditorBusy (any thread).</summary>
        private static List<ActiveWork> DescribeExecutingWork()
        {
            var work = new List<ActiveWork>();
            foreach (var call in _inFlightToolCalls.Values)
            {
                if (!call.IsExecuting) continue;
                work.Add(new ActiveWork
                {
                    Kind = ActiveWork.McpTool,
                    Tool = call.Tool,
                    JobId = call.RequestId,
                    Detached = call.Detached || call.Tracked,
                    State = "executing",
                    ElapsedMs = call.ExecutingForMs,
                    InSyncSection = call.InSyncSection,
                    ProgressAgeMs = McpProgress.ExplicitAgeMs(call.RequestId),
                    Progress = McpProgress.Describe(call.RequestId)
                });
            }
            work.AddRange(JobRegistry.ResumingWork());
            return work;
        }

        /// <summary>
        /// Enqueues <paramref name="work"/> onto the main thread, streams
        /// "working" heartbeats to the client while it runs (so slow operations
        /// like builds, imports, or compile-and-wait never trip the client
        /// timeout), then writes the final result/error response.
        ///
        /// Async tools: if the work returns a <see cref="Task"/>, the response
        /// is deferred until that task completes (heartbeats keep flowing).
        ///
        /// Post-response hook: a result dictionary may carry an
        /// <c>"__afterResponse"</c> <see cref="Action"/> that is executed on the
        /// main thread only after the response has been written — used e.g. to
        /// unlock a deferred domain reload after compile-and-wait.
        /// </summary>
        private static async Task RunOnMainThreadAndRespondAsync(string id, NetworkStream stream, SemaphoreSlim writeLock, Func<object> work, CancellationToken ct)
        {
            Action afterResponse = null;
            var responseTask = ExecuteOnMainThreadAsync(id, work, null, action => afterResponse = action, null);
            var coordinator = new AfterResponseCoordinator(() => afterResponse, ct);
            coordinator.BeginRelay();
            ObserveBackgroundTask(responseTask.ContinueWith(_ => coordinator.MarkExecutionTerminal(),
                CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default), "Post-response coordination");
            await RelayExecutionAsync(id, responseTask, coordinator, stream, writeLock, ct);
        }

        /// <param name="cancelRequested">The call's cooperative token was canceled (unity_cancel / unity_job cancel).</param>
        private static async Task<string> ExecuteOnMainThreadAsync(
            string id,
            Func<object> work,
            string successfulResponseSignature,
            Action<Action> setAfterResponse,
            Func<bool> cancelRequested, bool privateReservation = false)
        {
            var startedUtc = DateTime.UtcNow;
            var tcs = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
            // Set only when the server's queue drop canceled the work before it ran.
            var dropped = new StrongBox<bool>();
            if (!TryEnqueueMainThread(() =>
            {
                try
                {
                    var r = work();
                    if (r is Task t)
                    {
                        // Relay completion is independent of socket lifetime, including detached jobs and cancellation cleanup.
                        EditorAutoTick.Track(t);
                        // Async tool — complete when its task does.
                        t.ContinueWith(done =>
                        {
                            if (done.IsFaulted)
                                tcs.TrySetException(done.Exception?.InnerException ?? done.Exception);
                            else if (done.IsCanceled)
                                tcs.TrySetException(new TaskCanceledException("Tool execution was canceled"));
                            else
                                tcs.TrySetResult(done.GetType().GetProperty("Result")?.GetValue(done));
                        }, TaskScheduler.Default);
                    }
                    else
                    {
                        tcs.TrySetResult(r);
                    }
                }
                catch (Exception ex) { tcs.TrySetException(ex); }
            }, () => { Volatile.Write(ref dropped.Value, true); tcs.TrySetCanceled(); }, toolWork: true))
            {
                // Do NOT cache this: the work never executed, so a transient
                // queue-full failure must not become the permanent replay for
                // this request id (that would wedge legitimate retries).
                return SerializeError(id,
                    $"Unity main-thread queue is full ({MaxMainThreadQueueLength} actions); retry after the editor catches up.",
                    ToolErrorCodes.QueueFull, retryable: true);
            }

            try
            {
                var result = await tcs.Task;

                // Extract the post-response hook before serialization.
                if (result is Dictionary<string, object> resultDict &&
                    resultDict.TryGetValue("__afterResponse", out var hook) && hook is Action action)
                {
                    setAfterResponse(action);
                    resultDict.Remove("__afterResponse");
                }

                // Dialogs that opened (and were answered) while this call ran —
                // the agent learns about them without polling manage_dialog.
                if (result is Dictionary<string, object> dialogsDict && !dialogsDict.ContainsKey("dialogsDuringExecution"))
                {
                    var seen = DialogTracker.EventsSince(startedUtc);
                    if (seen.Count > 0)
                    {
                        var list = new List<object>();
                        foreach (var d in seen) list.Add(d.Describe());
                        dialogsDict["dialogsDuringExecution"] = list;
                    }
                }

                var responseJson = MiniJSON.Serialize(new Dictionary<string, object>
                {
                    { "id", id },
                    { "result", result }
                });

                // Cache before writing: if the write is cut off by a domain
                // reload, the client's retry replays this exact response.
                if (successfulResponseSignature != null)
                    CommandReplayCache.Store(id, successfulResponseSignature, privateReservation ? PrivateReservationReceipt(id) : responseJson);
                return responseJson;
            }
            catch (Exception ex)
            {
                var errorJson = FailureFrame(id, ex, Volatile.Read(ref dropped.Value), cancelRequested != null && cancelRequested(), out var cacheable);
                // Cache genuine outcomes so a retry replays them instead of
                // re-executing; never a drop (the tool did not run: the
                // client's post-reload retry must be able to execute it).
                if (cacheable && successfulResponseSignature != null)
                    CommandReplayCache.Store(id, successfulResponseSignature, privateReservation ? PrivateReservationReceipt(id) : errorJson);
                return errorJson;
            }
        }

        /// <summary>Adds blockedKind / blockedAnswerable / userActionRequired / securityPrompt for a blocking dialog.</summary>
        private static Dictionary<string, object> WithBlockFields(Dictionary<string, object> data)
        {
            foreach (var kv in EditorHealth.DescribeFields()) data[kv.Key] = kv.Value;
            return data;
        }

        /// <summary>
        /// The response for a call whose work threw. A cancellation is only
        /// SERVER_STOPPING when the server's queue drop canceled the work before
        /// it ran (<paramref name="dropped"/>); an async tool's Task that ended
        /// canceled after unity_cancel / unity_job cancel is a user cancel
        /// (canceled:true — never dispatched again after a reload); any other
        /// exception is a TOOL_EXCEPTION.
        /// </summary>
        internal static string FailureFrame(string id, Exception ex, bool dropped, bool cancelRequested, out bool cacheable)
        {
            cacheable = true;
            if (ex is OperationCanceledException && dropped)
            {
                cacheable = false;
                return SerializeError(id,
                    "Tool execution was canceled because the Unity MCP server stopped before the tool ran (domain reload).",
                    ToolErrorCodes.ServerStopping, retryable: true, data: new Dictionary<string, object> { { "executed", false } });
            }
            if (ex is OperationCanceledException && cancelRequested)
                return MiniJSON.Serialize(new Dictionary<string, object>
                {
                    { "id", id },
                    { "result", new Dictionary<string, object>
                        {
                            { "canceled", true },
                            { "error", "Canceled by client request while executing — the tool stopped at a cooperative check; verify editor state." },
                            { "code", ToolErrorCodes.Canceled }
                        } }
                });
            return SerializeError(id, ex.Message, ToolErrorCodes.ToolException,
                data: new Dictionary<string, object> { { "exceptionType", ex.GetType().Name } });
        }

        /// <summary>
        /// Streams "working" heartbeats until the response is ready, then writes
        /// it. Stops waiting (EDITOR_BUSY, retryable:false) when the editor is
        /// blocked by a dialog or a real stall for <see cref="BlockedFailAfterMs"/>,
        /// or — for a call still queued — when known work (EditorBusy) holds the
        /// main thread that long. A call that is itself executing is never
        /// reported as stuck behind itself. Before giving up, a tool call is
        /// turned into a job under its request id (<paramref name="trackAsJob"/>),
        /// so its eventual result stays reachable through unity_job.
        /// </summary>
        private static async Task RelayExecutionAsync(
            string id,
            Task<string> responseTask,
            AfterResponseCoordinator afterResponse,
            NetworkStream stream,
            SemaphoreSlim writeLock,
            CancellationToken ct,
            InFlightToolCall call = null,
            Func<bool> trackAsJob = null)
        {
            try
            {
                var blockedSinceTick = 0;
                var startedTick = Environment.TickCount;
                while (true)
                {
                    var completed = await Task.WhenAny(responseTask, Task.Delay(HeartbeatIntervalMs, ct));
                    if (completed == responseTask) break;

                    var now = Environment.TickCount;
                    if (EditorHealth.Blocked) { if (blockedSinceTick == 0) blockedSinceTick = now; }
                    else blockedSinceTick = 0;
                    var executing = call != null && call.IsExecuting;
                    var busy = EditorHealth.Busy;
                    var decision = DecideGiveUp(executing, EditorHealth.ModalPresent, EditorHealth.AnyStall, busy != null,
                        blockedSinceTick == 0 ? 0 : unchecked(now - blockedSinceTick), unchecked(now - startedTick), trackAsJob != null);
                    if (decision != RelayGiveUp.KeepWaiting && (trackAsJob == null || trackAsJob()))
                    {
                        var verdict = decision == RelayGiveUp.Busy ? busy : EditorHealth.PumpStallContext ?? EditorHealth.HeartbeatStallContext;
                        var text = decision == RelayGiveUp.Busy ? busy.Summary : EditorHealth.Describe();
                        await WriteLineAsync(stream, writeLock, BuildGiveUpFrame(id, decision, executing, trackAsJob != null, text, verdict, EditorStateSampler.CurrentState(),
                            decision == RelayGiveUp.Busy ? null : EditorHealth.DescribeFields()), ct);
                        return;
                    }

                    var working = new Dictionary<string, object>
                    {
                        { "id", id },
                        { "type", "working" },
                        { "elapsedMs", unchecked(now - startedTick) }
                    };
                    var progress = McpProgress.Describe(id);
                    if (progress != null) working["progress"] = progress;
                    if (busy != null) working["activeWork"] = busy.ToDict()["activeWork"];
                    await WriteLineAsync(stream, writeLock, MiniJSON.Serialize(working), ct);
                }

                await WriteLineAsync(stream, writeLock, await responseTask, ct);
                afterResponse.FinalResponseWritten();
            }
            finally
            {
                afterResponse.EndRelay();
            }
        }

        internal enum RelayGiveUp { KeepWaiting, Dialog, Stalled, Busy }

        /// <summary>busyReason for a call queued behind known work (additive: never an editor state).</summary>
        internal const string BusyReasonBusy = "busy";

        /// <summary>
        /// Pure relay policy. A dialog or a real stall (known work never sets the
        /// stall flags) ends the wait after <see cref="BlockedFailAfterMs"/> — also
        /// for a call that is itself executing, so manage_dialog stays reachable.
        /// A call still QUEUED behind known work gets a handle after the same
        /// time, if it can be tracked as a job; one that is executing keeps
        /// heartbeating (it is the work).
        /// </summary>
        internal static RelayGiveUp DecideGiveUp(bool selfExecuting, bool modalPresent, bool stalled, bool knownBusy, long blockedForMs, long waitingForMs, bool canTrack)
        {
            if (modalPresent || stalled)
                return blockedForMs > BlockedFailAfterMs ? (modalPresent ? RelayGiveUp.Dialog : RelayGiveUp.Stalled) : RelayGiveUp.KeepWaiting;
            if (!selfExecuting && knownBusy && canTrack && waitingForMs > BlockedFailAfterMs) return RelayGiveUp.Busy;
            return RelayGiveUp.KeepWaiting;
        }

        internal static string BuildGiveUpFrame(string id, RelayGiveUp reason, bool executing, bool tracked, string text, BusyVerdict verdict, string state,
            Dictionary<string, object> blockFields = null)
        {
            string tail;
            if (tracked)
                tail = $" This call {(executing ? "is still executing" : "stays queued and runs once the editor gets to it")}; it is now tracked as job '{id}': " +
                       $"wait for its result with unity_job {{action:'wait', jobId:'{id}'}} (the job survives a domain reload), unity_job {{action:'cancel', jobId:'{id}'}} stops it. Do NOT re-send the call.";
            else
                tail = " The request stays queued in Unity and will still execute once the editor is unblocked — do NOT retry it blindly.";
            var data = new Dictionary<string, object>
            {
                { "busyReason", reason == RelayGiveUp.Dialog ? EditorStates.BlockedByDialog : reason == RelayGiveUp.Busy ? BusyReasonBusy : EditorStates.Stalled },
                { "queued", !executing },
                { "executing", executing },
                { "state", state }
            };
            if (tracked)
            {
                // A job now: the job contract's fields. "state" above stays the EDITOR's state.
                data["jobId"] = id;
                data["jobState"] = executing ? JobStates.Running : JobStates.Queued;
                data["terminal"] = false;
            }
            if (verdict != null && verdict.Work.Count > 0) data["activeWork"] = verdict.ToDict()["activeWork"];
            // blockedKind / blockedAnswerable / userActionRequired / securityPrompt of the blocking dialog.
            if (blockFields != null) foreach (var kv in blockFields) data[kv.Key] = kv.Value;
            return SerializeError(id, (text ?? "") + tail, ToolErrorCodes.EditorBusy, retryable: false, data: data);
        }

        internal static string BuildToolCallSignature(string tool, Dictionary<string, object> prms)
        {
            var canonical = tool + "\n" + MiniJSON.Serialize(Canonicalize(prms));
            using var sha = System.Security.Cryptography.SHA256.Create();
            var digest = sha.ComputeHash(Encoding.UTF8.GetBytes(canonical));
            return BitConverter.ToString(digest).Replace("-", "").ToLowerInvariant();
        }

        private static bool SignatureMatches(
            string cachedSignature,
            string digestSignature,
            string tool,
            Dictionary<string, object> prms)
        {
            if (IsSha256Digest(cachedSignature))
                return string.Equals(cachedSignature, digestSignature, StringComparison.Ordinal);

            // Compatibility with cache entries written before signatures became digests.
            var legacySignature = tool + "\n" + MiniJSON.Serialize(Canonicalize(prms));
            return string.Equals(cachedSignature, legacySignature, StringComparison.Ordinal);
        }

        private static bool IsSha256Digest(string value)
        {
            if (value.Length != 64) return false;
            foreach (var character in value)
            {
                if ((character >= '0' && character <= '9') ||
                    (character >= 'a' && character <= 'f') ||
                    (character >= 'A' && character <= 'F'))
                    continue;
                return false;
            }
            return true;
        }

        private static object Canonicalize(object value)
        {
            if (value is IDictionary<string, object> dict)
            {
                var sorted = new SortedDictionary<string, object>(StringComparer.Ordinal);
                foreach (var pair in dict) sorted[pair.Key] = Canonicalize(pair.Value);
                return sorted;
            }
            if (value is System.Collections.IList list)
            {
                var canonical = new List<object>(list.Count);
                foreach (var item in list) canonical.Add(Canonicalize(item));
                return canonical;
            }
            return value;
        }

        private static bool IsValidRequestId(string id)
        {
            if (string.IsNullOrEmpty(id) || id.Length > MaxRequestIdChars) return false;
            foreach (var c in id)
            {
                if ((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') ||
                    (c >= '0' && c <= '9') || c == '.' || c == '_' || c == '-')
                    continue;
                return false;
            }
            return true;
        }

        private static Task WriteProtocolErrorAsync(NetworkStream stream, SemaphoreSlim writeLock, string id, string message, CancellationToken ct, string code = null)
        {
            var response = new Dictionary<string, object>
            {
                { "error", message },
                { "code", code ?? ToolErrorCodes.InvalidRequest }
            };
            if (!string.IsNullOrEmpty(id)) response["id"] = id;
            return WriteLineAsync(stream, writeLock, MiniJSON.Serialize(response), ct);
        }

        /// <summary>
        /// Wire-level error frame. `error` stays a plain string (older bridges
        /// render it as-is); `code`, `retryable` and the `data` keys ride as
        /// siblings so a current bridge can branch on them.
        /// </summary>
        private static string SerializeError(string id, string message, string code = null, bool? retryable = null, Dictionary<string, object> data = null)
        {
            var frame = new Dictionary<string, object>
            {
                { "id", id },
                { "error", message },
                { "code", code ?? ToolErrorCodes.ToolException }
            };
            if (retryable.HasValue) frame["retryable"] = retryable.Value;
            if (data != null)
                foreach (var kv in data) frame[kv.Key] = kv.Value;
            return MiniJSON.Serialize(frame);
        }

        // Modal auto-answer policy: changed from a request thread (manage_dialog
        // must work while the main thread is blocked), so the values live in
        // plain statics and are mirrored into SessionState — main-thread only,
        // hence the enqueue — to survive domain reloads within this session.
        private const string ModalPolicySaveKey = "UnityMCP.ModalPolicy.SaveChanges";
        private const string ModalPolicyExternalKey = "UnityMCP.ModalPolicy.ExternalChange";

        private static void RestoreModalPolicy()
        {
            ModalPolicy.Restore(
                SessionState.GetString(ModalPolicySaveKey, ""),
                SessionState.GetString(ModalPolicyExternalKey, ""));

            ModalPolicy.PersistRequested = () =>
            {
                var saveChanges = ModalPolicy.SaveChanges;
                var externalChange = ModalPolicy.ExternalChange;
                // Best effort: if the queue is full or the main thread is still
                // blocked, the in-memory policy is already in force and only the
                // across-reload persistence is lost.
                TryEnqueueMainThread(() =>
                {
                    SessionState.SetString(ModalPolicySaveKey, saveChanges);
                    SessionState.SetString(ModalPolicyExternalKey, externalChange);
                });
            };
        }

        /// <param name="toolWork">A tool call / resource read someone waits on (vs. housekeeping): only these make an undrained queue a stall.</param>
        private static bool TryEnqueueMainThread(Action action, Action cancel = null, CancellationToken generationToken = default, bool toolWork = false)
        {
            lock (_lifecycleLock)
            {
                if (!_running || _cts == null || _cts.IsCancellationRequested) return false;
                if (generationToken.CanBeCanceled && generationToken != _cts.Token) return false;
                var count = Interlocked.Increment(ref _mainThreadQueueCount);
                if (count > MaxMainThreadQueueLength)
                {
                    Interlocked.Decrement(ref _mainThreadQueueCount);
                    return false;
                }
                if (toolWork) Interlocked.Increment(ref _pendingToolWork);
                _mainThreadQueue.Enqueue(new QueuedMainThreadWork(action, cancel, _cts.Token, toolWork));
                return true;
            }
        }

        private static void ScheduleAfterResponse(Action action, CancellationToken generationToken)
        {
            if (action == null) return;
            if (!TryEnqueueMainThread(() =>
            {
                lock (_lifecycleLock)
                {
                    if (_running) action();
                }
            }, generationToken: generationToken))
            {
                SynchronizationContext context;
                lock (_lifecycleLock)
                {
                    context = _running && _cts != null && generationToken == _cts.Token
                        ? _mainContext
                        : null;
                }
                if (context != null)
                {
                    Debug.LogWarning($"{Tag} Main-thread queue full while scheduling __afterResponse; posting it to the editor context.");
                    context.Post(_ =>
                    {
                        lock (_lifecycleLock)
                        {
                            if (_running && _cts != null && generationToken == _cts.Token)
                                action();
                        }
                    }, null);
                }
            }
        }

        private static void ObserveRequestTask(Task task, string requestJson)
        {
            task.ContinueWith(done =>
            {
                _requestSlots.Release();
                if (done.IsFaulted)
                {
                    _ = done.Exception;
                    var baseException = done.Exception?.GetBaseException();
                    if (IsRoutineTeardown(baseException))
                        Debug.LogFormat(LogType.Log, LogOption.NoStacktrace, null,
                            "{0} Request ended by disconnect: {1}", Tag, baseException.Message);
                    else
                        Debug.LogError($"{Tag} Request error: {baseException?.Message}\nLine: {requestJson.Substring(0, Math.Min(200, requestJson.Length))}");
                }
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }

        private static void ObserveBackgroundTask(Task task, string operation)
        {
            task.ContinueWith(done =>
            {
                _ = done.Exception;
                var baseException = done.Exception?.GetBaseException();
                if (IsRoutineTeardown(baseException))
                    Debug.LogFormat(LogType.Log, LogOption.NoStacktrace, null,
                        "{0} {1} ended: {2}", Tag, operation, baseException.Message);
                else
                    Debug.LogError($"{Tag} {operation} error: {baseException?.Message}");
            }, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }

        /// <summary>Exceptions expected when a socket dies under a domain reload or a client goes away.</summary>
        private static bool IsRoutineTeardown(Exception exception) => exception
            is OperationCanceledException
            or System.IO.IOException
            or SocketException
            or ObjectDisposedException;

        private static async Task WriteLineAsync(NetworkStream stream, SemaphoreSlim writeLock, string json, CancellationToken ct)
        {
            var bytes = Encoding.UTF8.GetBytes(json + "\n");
            await writeLock.WaitAsync(ct);
            try
            {
                await stream.WriteAsync(bytes, 0, bytes.Length, ct);
                await stream.FlushAsync(ct);
            }
            finally
            {
                writeLock.Release();
            }
        }

        private static void ProcessMainThreadQueue()
        {
            for (var processed = 0; processed < MaxMainThreadActionsPerUpdate; processed++)
            {
                QueuedMainThreadWork queuedWork;
                // Dequeue + decrement under the same lock as the enqueue-side
                // increment so the counter can never transiently over-report
                // near MaxMainThreadQueueLength and cause a false queue-full.
                lock (_lifecycleLock)
                {
                    if (!_mainThreadQueue.TryDequeue(out queuedWork)) break;
                    Interlocked.Decrement(ref _mainThreadQueueCount);
                    if (queuedWork.ToolWork) Interlocked.Decrement(ref _pendingToolWork);
                }
                try
                {
                    queuedWork.Run();
                }
                catch (Exception ex)
                {
                    Debug.LogError($"{Tag} Main thread error: {ex}");
                }
            }
        }

        private sealed class QueuedMainThreadWork
        {
            private readonly Action _action;
            private readonly Action _cancel;
            private readonly CancellationToken _token;

            public QueuedMainThreadWork(Action action, Action cancel, CancellationToken token, bool toolWork)
            {
                _action = action;
                _cancel = cancel;
                _token = token;
                ToolWork = toolWork;
            }

            public bool ToolWork { get; }

            public void Run()
            {
                if (_token.IsCancellationRequested)
                {
                    Cancel();
                    return;
                }
                _action();
            }

            public void Cancel()
            {
                try { _cancel?.Invoke(); }
                catch (Exception ex) { Debug.LogError($"{Tag} Main-thread queue cancellation error: {ex}"); }
            }
        }

        internal sealed class AfterResponseCoordinator
        {
            private readonly object _gate = new();
            private readonly Func<Action> _getAction;
            private readonly CancellationToken _generationToken;
            private int _activeRelays;
            private bool _executionTerminal;
            private bool _scheduled;

            public AfterResponseCoordinator(Func<Action> getAction, CancellationToken generationToken)
            {
                _getAction = getAction;
                _generationToken = generationToken;
            }

            public void BeginRelay()
            {
                lock (_gate) _activeRelays++;
            }

            public void MarkExecutionTerminal()
            {
                Action action = null;
                lock (_gate)
                {
                    _executionTerminal = true;
                    if (_activeRelays == 0) action = TakeActionForScheduling();
                }
                ScheduleAfterResponse(action, _generationToken);
            }

            public void FinalResponseWritten()
            {
                Action action;
                lock (_gate)
                {
                    _executionTerminal = true;
                    action = TakeActionForScheduling();
                }
                ScheduleAfterResponse(action, _generationToken);
            }

            public void EndRelay()
            {
                Action action = null;
                lock (_gate)
                {
                    _activeRelays--;
                    if (_executionTerminal && _activeRelays == 0)
                        action = TakeActionForScheduling();
                }
                ScheduleAfterResponse(action, _generationToken);
            }

            private Action TakeActionForScheduling()
            {
                if (_scheduled) return null;
                _scheduled = true;
                return _getAction();
            }
        }

        // method.Invoke may start after Roslyn's asynchronous compile returned control
        // to the Editor. Only the synchronous prefix owns the main thread; an awaited
        // Task needs its own progress. A hung method eventually becomes actionable.
        internal sealed class SynchronousCommandScope : IDisposable
        {
            internal const long StrongEvidenceMs = 120_000;
            private static readonly System.Diagnostics.Stopwatch Clock = System.Diagnostics.Stopwatch.StartNew();
            private static volatile SynchronousCommandScope current;
            private readonly SynchronousCommandScope outer;
            private readonly string requestId;
            private readonly long startedMs;

            internal SynchronousCommandScope(string id)
            {
                requestId = id;
                startedMs = Clock.ElapsedMilliseconds;
                outer = current;
                current = this;
            }

            internal static bool HoldsThread(string id, bool dispatchSection, long? atMs = null)
            {
                var owner = current;
                if (owner == null) return dispatchSection;
                return id == owner.requestId && (atMs ?? Clock.ElapsedMilliseconds) - owner.startedMs < StrongEvidenceMs;
            }

            public void Dispose()
            {
                if (ReferenceEquals(current, this)) current = outer;
            }
        }

        internal sealed class InFlightToolCall
        {
            private const int StatePending = 0;
            private const int StateExecuting = 1;
            private const int StateCanceled = 2;

            private readonly string _requestId;
            private readonly DateTime _submittedAtUtc;
            private readonly Lazy<Task<string>> _responseTask;
            private readonly AfterResponseCoordinator _afterResponseCoordinator;
            private readonly CancellationTokenSource _cts = new CancellationTokenSource();
            private Action _afterResponse;
            private int _cleanupAttached;
            private int _executionState;
            private int _executingSinceTick;
            private int _tracked;
            private readonly object _registrationLock = new object();
            private bool _registered;
            public bool JobCapacityRejected { get; private set; }

            // The call whose synchronous section (ToolRegistry.Execute up to its
            // first await) the main thread is running right now: the busy
            // classifier's strongest evidence that MCP work holds the thread.
            private static volatile InFlightToolCall s_SyncSection;

            public InFlightToolCall(string signature, string id, string tool, Dictionary<string, object> prms, CancellationToken generationToken, bool detached = false, DateTime? submittedAtUtc = null, bool resumed = false)
            {
                Signature = signature;
                _submittedAtUtc = submittedAtUtc ?? DateTime.UtcNow;
                _requestId = id;
                Tool = tool;
                Detached = detached;
                _afterResponseCoordinator = new AfterResponseCoordinator(() => _afterResponse, generationToken);
                _responseTask = new Lazy<Task<string>>(
                    () =>
                    {
                        if (detached && !TryRegisterJob(prms, submittedAtUtc, resumed))
                        {
                            JobCapacityRejected = true;
                            return Task.FromResult(SerializeError(id, "Detached job capacity is full while canceled jobs finish cleanup. The call did not execute.", ToolErrorCodes.QueueFull, retryable: true));
                        }
                        return ExecuteOnMainThreadAsync(id, () => RunGuarded(tool, prms), signature, SetAfterResponse, () => _cts.IsCancellationRequested, PrivateReservationCall(tool, prms));
                    },
                    LazyThreadSafetyMode.ExecutionAndPublication);
            }

            public string Signature { get; }
            public string RequestId => _requestId;
            public string Tool { get; }
            /// <summary>Sent with detach:true (or dispatched again after a reload): nobody waits on the response.</summary>
            public bool Detached { get; }
            /// <summary>Registered in the JobRegistry (detached, or turned into a job by a relay that stopped waiting).</summary>
            public bool Tracked => Volatile.Read(ref _tracked) != 0;
            public bool TryRegisterJob(Dictionary<string, object> prms, DateTime? submittedAtUtc, bool resumed)
            {
                lock (_registrationLock)
                {
                    if (!_registered)
                        _registered = JobRegistry.Submit(_requestId, Tool, () => IsExecuting, prms, submittedAtUtc ?? _submittedAtUtc, resumed) != null;
                    return _registered;
                }
            }
            public bool TryMarkTracked() => Interlocked.Exchange(ref _tracked, 1) == 0;
            public AfterResponseCoordinator AfterResponse => _afterResponseCoordinator;
            /// <summary>True once the tool started running on the main thread (and has not been marked canceled).</summary>
            public bool IsExecuting => Volatile.Read(ref _executionState) == StateExecuting;
            /// <summary>The main thread is inside this call's synchronous section right now.</summary>
            public bool InSyncSection => SynchronousCommandScope.HoldsThread(_requestId, ReferenceEquals(s_SyncSection, this));
            public long ExecutingForMs => IsExecuting ? unchecked(Environment.TickCount - Volatile.Read(ref _executingSinceTick)) : 0;

            public Task<string> GetResponseTask() => _responseTask.Value;
            public void BeginRelay() => _afterResponseCoordinator.BeginRelay();

            /// <summary>
            /// Cancels the call if it has not started executing yet. Main-thread
            /// work that already began cannot be aborted safely — instead its
            /// cooperative token is canceled (see McpCancellation) and the
            /// caller is told to expect the tool to stop at its next check.
            /// </summary>
            public string TryCancel()
            {
                // A repeated cancel of a call dropped from the queue: it still never runs.
                if (Interlocked.CompareExchange(ref _executionState, StateCanceled, StatePending) != StateExecuting)
                    return "canceled";
                try { _cts.Cancel(); } catch { }
                return "cancel_requested";
            }

            private object RunGuarded(string tool, Dictionary<string, object> prms)
            {
                Volatile.Write(ref _executingSinceTick, Environment.TickCount);
                if (Interlocked.CompareExchange(ref _executionState, StateExecuting, StatePending) != StatePending)
                {
                    // Canceled while queued in THIS domain: it did not run here, but a
                    // bridge re-send may carry a call an earlier domain already started
                    // (its ExecutionLedger record, or a cancel that reached it executing).
                    var queuedPrior = ToolRegistry.TracksExecution(tool, prms) ? ExecutionLedger.TryGet(_requestId) : null;
                    if (queuedPrior != null && !string.Equals(queuedPrior.Signature, Signature, StringComparison.Ordinal)) queuedPrior = null;
                    var answer = CancelMarkers.DecideQueued(CancelMarkers.TryGet(_requestId), tool, Signature, queuedPrior, DateTime.UtcNow);
                    CancelMarkers.Clear(_requestId);
                    return answer;
                }
                // A re-send of a mutating call that already started before a
                // domain reload must not apply it a second time: only tools that
                // verify what already happened may run again (ExecutionLedger).
                var tracked = ToolRegistry.TracksExecution(tool, prms);
                ExecutionLedger.Record prior = null;
                if (tracked)
                {
                    prior = ExecutionLedger.TryGet(_requestId);
                    if (prior != null && !string.Equals(prior.Signature, Signature, StringComparison.Ordinal)) prior = null;
                }
                // A cancel answered before a domain reload cut this call off
                // wins over resuming it: the token it signaled died with that domain.
                var canceledBeforeReload = CancelMarkers.Decide(CancelMarkers.TryGet(_requestId), tool, Signature, prior, DateTime.UtcNow);
                if (canceledBeforeReload != null)
                {
                    CancelMarkers.Clear(_requestId);
                    return canceledBeforeReload;
                }
                if (tracked)
                {
                    // A call that started before the reload but whose tool the project has
                    // disabled since is not resumed: say it may have applied, not "disabled".
                    if (prior != null && (!ToolRegistry.ResumesAfterReload(tool, prms) || ToolDenylist.IsDisabled(tool)))
                        return ExecutionLedger.Interrupted(tool, prior, DateTime.UtcNow);
                    if (prior == null) ExecutionLedger.Begin(_requestId, tool, Signature, DateTime.UtcNow);
                }
                // The call context (request id + cooperative token) flows into
                // async continuations via the ExecutionContext.
                using (McpCancellation.Enter(_requestId, _cts, Detached, tool))
                using (tracked ? ExecutionLedger.Enter(_requestId, prior) : null)
                {
                    var outer = s_SyncSection;
                    s_SyncSection = this;
                    try
                    {
                        var result = ToolRegistry.Execute(tool, prms, tracked);
                        if (tracked) MarkFinishedWhenDone(result);
                        return result;
                    }
                    catch (OperationCanceledException) when (_cts.IsCancellationRequested)
                    {
                        return new Dictionary<string, object>
                        {
                            { "canceled", true },
                            { "error", "Canceled by client request while executing — the tool stopped at a cooperative check; verify editor state." },
                            { "code", "CANCELED" }
                        };
                    }
                    finally { s_SyncSection = outer; }
                }
            }

            private void MarkFinishedWhenDone(object result)
            {
                if (!(result is Task task))
                {
                    ExecutionLedger.MarkFinished(_requestId);
                    return;
                }
                // SessionState is main-thread-only: finish on Unity's context.
                try
                {
                    var id = _requestId;
                    task.ContinueWith(_ => ExecutionLedger.MarkFinished(id), CancellationToken.None,
                        TaskContinuationOptions.None, TaskScheduler.FromCurrentSynchronizationContext());
                }
                catch (InvalidOperationException) { /* no main-thread context: the record stays unfinished */ }
            }

            private void SetAfterResponse(Action action) => _afterResponse = action;

            public void EnsureCleanup(Task<string> responseTask)
            {
                if (Interlocked.Exchange(ref _cleanupAttached, 1) != 0) return;
                responseTask.ContinueWith(done =>
                {
                    if (done.IsFaulted) _ = done.Exception;
                    McpProgress.ClearFor(_requestId);
                    _afterResponseCoordinator.MarkExecutionTerminal();
                    ((ICollection<KeyValuePair<string, InFlightToolCall>>)_inFlightToolCalls)
                        .Remove(new KeyValuePair<string, InFlightToolCall>(_requestId, this));
                }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
        }
    }
}

#endif
