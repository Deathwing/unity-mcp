// CommandReplayCache — makes tool-call retries idempotent.
//
// When the TS bridge loses the connection mid-request (typically a domain
// reload triggered by the request itself, e.g. a script edit), it re-sends the
// request with the same requestId after reconnecting. This cache remembers
// completed responses so the re-send returns the original result instead of
// executing the tool twice (which would duplicate GameObjects, edits, …).
//
// Backed by SessionState so it survives the domain reload — the in-memory
// dictionary alone would be wiped exactly when it's needed most.
//
// Threading model: the in-memory structures (guarded by _gate) are the
// authoritative store within a session and are safe to touch from any thread.
// SessionState is main-thread-only (UnityEditor API), so all SessionState
// access happens on the main thread: reads once via Preload() (called from
// MCPServer's static ctor, which runs on the main thread), writes via
// PersistScheduler (MCPServer routes them through its main-thread queue).
// Persistence is best-effort; a lost write only costs replay protection
// across a domain reload.

#if UNITY_EDITOR

using System;
using System.Collections.Generic;
using System.Text;

using UnityEditor;

namespace UnityMCP
{
    internal static class CommandReplayCache
    {
        private const string IndexKey = "UnityMCP.ReplayCache.Index";
        private const string EntryKeyPrefix = "UnityMCP.ReplayCache.";
        private const string SignatureKeyPrefix = "UnityMCP.ReplayCacheSignature.";
        private const int MaxEntries = 50;
        private const int MaxMemoryBytes = 8 * 1024 * 1024;
        private const int MaxPersistedResponseBytes = 256 * 1024;

        // Authoritative in-session store; SessionState is the durable copy.
        private static readonly Dictionary<string, string> _memory = new();
        private static readonly Dictionary<string, string> _signatures = new();
        private static readonly Dictionary<string, int> _memorySizes = new();
        private static readonly LinkedList<string> _memoryOrder = new();
        private static readonly object _gate = new();
        private static int _memoryBytes;
        private static bool _preloaded;

        // Persist actions that have been scheduled onto the main-thread queue
        // but have not run yet. A domain reload (play-mode enter, script
        // compile) cancels that queue — exactly when persistence matters most:
        // without the SessionState write, the post-reload retry finds an empty
        // cache and RE-EXECUTES the tool (observed as a custom play-test tool
        // replying "Already in Play mode" because the first execution had
        // already started play mode). FlushPendingPersists() runs the
        // stragglers synchronously from beforeAssemblyReload, on the main thread.
        private static readonly List<Action> _pendingPersists = new();

        /// <summary>
        /// Routes SessionState writes onto the Unity main thread. Set by
        /// MCPServer at startup; when unset, writes run inline as a
        /// best-effort fallback (swallowing failures).
        /// </summary>
        internal static Action<Action> PersistScheduler;

        /// <summary>
        /// Loads persisted entries into memory. Must run on the main thread
        /// (SessionState is main-thread-only); called once from MCPServer's
        /// static ctor so state written before a domain reload is restored.
        /// </summary>
        public static void Preload()
        {
            lock (_gate)
            {
                if (_preloaded) return;
                _preloaded = true;

                var index = SessionState.GetString(IndexKey, "");
                if (string.IsNullOrEmpty(index)) return;

                var evicted = new List<string>();
                foreach (var id in index.Split('\u0001'))
                {
                    if (string.IsNullOrEmpty(id)) continue;
                    var entry = SessionState.GetString(EntryKeyPrefix + id, null);
                    if (string.IsNullOrEmpty(entry)) continue;

                    StoreInMemory(id, entry, evicted);
                    if (_memory.ContainsKey(id))
                    {
                        var signature = SessionState.GetString(SignatureKeyPrefix + id, null);
                        if (signature != null) _signatures[id] = signature;
                    }
                }

                // Already on the main thread — erase evictions directly and
                // rewrite the index to match what actually stayed resident.
                foreach (var evictedId in evicted)
                {
                    SessionState.EraseString(EntryKeyPrefix + evictedId);
                    SessionState.EraseString(SignatureKeyPrefix + evictedId);
                }
                SessionState.SetString(IndexKey, string.Join("\u0001", _memoryOrder));
            }
        }

        /// <summary>Returns the cached response JSON for a requestId, or null. Thread-safe, memory-only.</summary>
        public static string TryGet(string requestId)
        {
            lock (_gate)
            {
                return _memory.TryGetValue(requestId, out var cached) ? cached : null;
            }
        }

        /// <summary>Returns the canonical request signature stored with a response, or null for legacy entries. Thread-safe, memory-only.</summary>
        public static string TryGetSignature(string requestId)
        {
            lock (_gate)
            {
                return _signatures.TryGetValue(requestId, out var signature) ? signature : null;
            }
        }

        /// <summary>Stores a completed response JSON under its requestId. Thread-safe; persistence is scheduled onto the main thread.</summary>
        public static void Store(string requestId, string requestSignature, string responseJson)
        {
            string persistedValue;
            string indexSnapshot;
            var evicted = new List<string>();
            lock (_gate)
            {
                var responseBytes = Encoding.UTF8.GetByteCount(responseJson);
                var tombstone = MiniJSON.Serialize(new Dictionary<string, object>
                {
                    { "id", requestId },
                    { "error", "This request already completed, but its response was too large to retain across a Unity domain reload. Use a new request id only for a new operation." }
                });

                StoreInMemory(requestId, responseBytes <= MaxMemoryBytes ? responseJson : tombstone, evicted);
                if (_memory.ContainsKey(requestId)) _signatures[requestId] = requestSignature;

                persistedValue = responseBytes <= MaxPersistedResponseBytes ? responseJson : tombstone;
                // Memory order is the authoritative bounded FIFO; snapshot it
                // in the legacy delimiter format for the persisted index.
                indexSnapshot = string.Join("\u0001", _memoryOrder);
            }

            SchedulePersist(() =>
            {
                SessionState.SetString(EntryKeyPrefix + requestId, persistedValue);
                SessionState.SetString(SignatureKeyPrefix + requestId, requestSignature);
                foreach (var evictedId in evicted)
                {
                    SessionState.EraseString(EntryKeyPrefix + evictedId);
                    SessionState.EraseString(SignatureKeyPrefix + evictedId);
                }
                SessionState.SetString(IndexKey, indexSnapshot);
            });
        }

        private static void SchedulePersist(Action persist)
        {
            // Best-effort: never let a persistence failure surface to callers.
            void Safe()
            {
                try { persist(); }
                catch { /* memory remains authoritative for this session */ }
            }

            // Run-once wrapper shared between the scheduled main-thread work
            // and FlushPendingPersists(): whichever executes first removes the
            // entry, the other becomes a no-op.
            Action entry = null;
            entry = () =>
            {
                bool shouldRun;
                lock (_gate) shouldRun = _pendingPersists.Remove(entry);
                if (shouldRun) Safe();
            };
            lock (_gate) _pendingPersists.Add(entry);

            var scheduler = PersistScheduler;
            if (scheduler != null)
            {
                try { scheduler(entry); return; }
                catch { /* fall through to inline */ }
            }
            entry();
        }

        /// <summary>
        /// Synchronously runs all scheduled-but-not-yet-executed SessionState
        /// persists. MUST be called on the main thread (SessionState is
        /// main-thread-only) — MCPServer calls it from beforeAssemblyReload,
        /// before the main-thread queue is drained/cancelled, so responses
        /// cached just before a reload survive into the next domain.
        /// </summary>
        public static void FlushPendingPersists()
        {
            List<Action> pending;
            lock (_gate)
            {
                if (_pendingPersists.Count == 0) return;
                pending = new List<Action>(_pendingPersists);
            }
            foreach (var entry in pending)
            {
                try { entry(); }
                catch { /* best-effort */ }
            }
        }

        // Caller must hold _gate. Ids removed by the size/count budget are
        // appended to evicted (the replace-in-place removal of requestId
        // itself is not an eviction).
        private static void StoreInMemory(string requestId, string responseJson, List<string> evicted)
        {
            RemoveFromMemory(requestId);

            var size = Encoding.UTF8.GetByteCount(responseJson);
            _memory[requestId] = responseJson;
            _memorySizes[requestId] = size;
            _memoryOrder.AddLast(requestId);
            _memoryBytes += size;

            while ((_memoryBytes > MaxMemoryBytes || _memoryOrder.Count > MaxEntries) && _memoryOrder.First != null)
            {
                evicted.Add(_memoryOrder.First.Value);
                RemoveFromMemory(_memoryOrder.First.Value);
            }
        }

        // Caller must hold _gate.
        private static void RemoveFromMemory(string requestId)
        {
            if (_memorySizes.TryGetValue(requestId, out var size))
            {
                _memoryBytes -= size;
                _memorySizes.Remove(requestId);
            }
            _memory.Remove(requestId);
            _signatures.Remove(requestId);
            _memoryOrder.Remove(requestId);
        }
    }
}

#endif
