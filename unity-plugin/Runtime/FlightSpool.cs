using System;
using System.IO;
using System.Text;
using System.Threading;
using Map = System.Collections.Generic.Dictionary<string, object>;

namespace UnityMCP.Runtime
{
    // One writer, one replaceable pending snapshot. The caller copies only the
    // window's row references under the recorder lock. Published rows are immutable.
    internal sealed class FlightSpool
    {
        readonly object gate = new object();
        readonly string file, origin, birth, playerId;
        readonly int pid;
        Map pending;
        bool writing, discard;
        long saved, next;
        string fault;
        bool triggered, frozen;

        internal FlightSpool(string directory, string session, string project, int pid, string birth, string playerId)
        {
            if (!Guid.TryParseExact(session, "N", out _) || string.IsNullOrEmpty(birth) || pid <= 0 ||
                string.IsNullOrEmpty(project) || project.Length != 64 || !System.Text.RegularExpressions.Regex.IsMatch(project, @"\A[a-f0-9]{64}\z"))
                throw new ArgumentException("A verified process and project binding are required for disk recording.");
            file = Path.Combine(directory, "unity-mcp-flight." + session + ".json");
            origin = project;
            this.birth = birth;
            this.pid = pid;
            this.playerId = playerId;
        }

        internal void Capture(FlightWindow window, long ms)
        {
            bool nowTriggered = window.Reason != null;
            if (ms < next && nowTriggered == triggered && window.Frozen == frozen) return;
            if (frozen) return;
            next = ms + 1000;
            triggered = nowTriggered;
            frozen = window.Frozen;
            var snapshot = window.Snapshot();
            snapshot["savedAt"] = DateTime.UtcNow.ToString("o");
            snapshot["origin"] = origin;
            snapshot["version"] = 1;
            snapshot["player"] = new Map { ["pid"] = pid, ["processStartedAt"] = birth, ["playerId"] = playerId };
            lock (gate)
            {
                if (discard) return;
                pending = snapshot;
                if (writing) return;
                writing = true;
                try { if (ThreadPool.QueueUserWorkItem(Drain)) return; } catch { }
                writing = false;
                fault = "Recorder writer unavailable.";
            }
        }

        internal Map Status()
        {
            lock (gate) return new Map { ["savedThrough"] = saved, ["writing"] = writing, ["error"] = fault };
        }

        internal void Clear()
        {
            lock (gate)
            {
                discard = true;
                pending = null;
                if (!writing) File.Delete(file);
            }
        }

        void Drain(object _)
        {
            for (;;)
            {
                Map snapshot;
                lock (gate)
                {
                    if (pending == null)
                    {
                        if (discard) { try { File.Delete(file); } catch { fault = "Could not remove the checkpoint."; } }
                        writing = false;
                        return;
                    }
                    snapshot = pending;
                    pending = null;
                }
                try
                {
                    var json = MiniJSON.Serialize(snapshot);
                    if (Encoding.UTF8.GetByteCount(json) > 9 * 1024 * 1024) throw new IOException();
                    var result = OwnerOnlyFile.Write(file, json);
                    if (result == OwnerOnlyFile.Result.Unavailable) throw new IOException();
                    if (result == OwnerOnlyFile.Result.NotApplicable)
                    {
                        var tmp = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
                        try
                        {
                            using (var stream = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                            {
                                var bytes = Encoding.UTF8.GetBytes(json);
                                stream.Write(bytes, 0, bytes.Length);
                                stream.Flush(true);
                            }
                            if (File.Exists(file)) File.Replace(tmp, file, null);
                            else File.Move(tmp, file);
                        }
                        finally { if (File.Exists(tmp)) File.Delete(tmp); }
                    }
                    lock (gate)
                    {
                        saved = Convert.ToInt64(((Map)snapshot["status"])["lastSeq"]);
                        fault = null;
                    }
                }
                catch (Exception e) { lock (gate) fault = "Checkpoint unavailable: " + e.GetType().Name; }
            }
        }
    }
}
