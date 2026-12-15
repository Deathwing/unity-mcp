using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using Row = System.Collections.Generic.Dictionary<string, object>;

namespace UnityMCP.Runtime
{
    /// <summary>
    /// Main-thread, opt-in adapter for a development transport's outgoing or incoming packets.
    /// Use one named link per direction. A callback receives each delivered packet.
    /// Release builds should use the original transport directly.
    /// </summary>
    public sealed class MCPNetworkLink : IDisposable
    {
        private static readonly Dictionary<string, MCPNetworkLink> Links = new Dictionary<string, MCPNetworkLink>();
        private readonly string channel;
        private readonly Action<byte[]> deliver;
        private readonly Action<bool> connectivity;
        private readonly Func<double> clock;
        private readonly Queue<(double due, byte[] payload)> queue = new Queue<(double, byte[])>();
        private System.Random random;
        private string lease;
        private int latency, jitter, queuedBytes;
        private double loss, expires, reconnectAt, lastDue;
        private bool offline, disposed;
        private int sent, delivered, dropped, interrupted, overflow, errors, discarded;

        public MCPNetworkLink(string channel, Action<byte[]> deliver, Action<bool> connectivity = null)
            : this(channel, deliver, connectivity, () => Time.realtimeSinceStartupAsDouble) { }

        internal MCPNetworkLink(string channel, Action<byte[]> deliver, Action<bool> connectivity, Func<double> clock)
        {
            if (string.IsNullOrWhiteSpace(channel) || channel.Length > 64 || channel.Trim() != channel ||
                Links.ContainsKey(channel) || Links.Count >= 32)
                throw new ArgumentException("Expected a unique short channel name (maximum 32 live channels).");
            this.deliver = deliver ?? throw new ArgumentNullException(nameof(deliver));
            this.channel = channel;
            this.connectivity = connectivity;
            this.clock = clock;
            Links.Add(channel, this);
            PlayerBridge.Tick += Pump;
            PlayerBridge.Stopping += Restore;
        }

        public void Send(byte[] packet)
        {
            if (disposed) throw new ObjectDisposedException(channel);
            if (packet == null) throw new ArgumentNullException(nameof(packet));
            Advance();
            if (lease == null) { deliver(packet); return; }
            sent++;
            if (offline) { interrupted++; return; }
            if (random.NextDouble() * 100 < loss) { dropped++; return; }
            if (queue.Count >= 1024 || packet.Length > 4194304 - queuedBytes) { overflow++; return; }
            int delay = latency + (jitter > 0 ? random.Next(-jitter, jitter + 1) : 0);
            lastDue = Math.Max(lastDue, clock() + delay / 1000.0);
            queue.Enqueue((lastDue, (byte[])packet.Clone()));
            queuedBytes += packet.Length;
        }

        internal void Pump()
        {
            if (disposed || lease == null) return;
            Advance();
            int available = queue.Count;
            while (available-- > 0 && queue.Count > 0 && queue.Peek().due <= clock())
            {
                var packet = queue.Dequeue().payload;
                queuedBytes -= packet.Length;
                try { deliver(packet); delivered++; }
                catch (Exception) { errors++; }
            }
        }

        private void Advance()
        {
            if (lease == null) return;
            double now = clock();
            if (now >= expires) Restore();
            else if (offline && now >= reconnectAt) SetOffline(false);
        }

        private void SetOffline(bool value)
        {
            if (value == offline) return;
            offline = value;
            try { connectivity?.Invoke(!value); }
            catch (Exception) { errors++; }
        }

        private void Restore()
        {
            lease = null;
            discarded += queue.Count;
            queue.Clear();
            queuedBytes = 0;
            SetOffline(false);
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            PlayerBridge.Tick -= Pump;
            PlayerBridge.Stopping -= Restore;
            Links.Remove(channel);
            Restore();
        }

        private static MCPNetworkLink Find(Row args)
        {
            var name = PlayerArgs.Str(args, "channel");
            if (name == null || !Links.TryGetValue(name, out var link))
                throw new PlayerCommandException("ADAPTER_UNAVAILABLE", "Register the requested MCPNetworkLink in this development player.");
            return link;
        }

        internal static object Status(Row args)
        {
            if (!PlayerArgs.Has(args, "channel")) return new Row { ["channels"] = Links.Keys.OrderBy(s => s).ToArray() };
            var link = Find(args);
            return link.Report();
        }

        private Row Report() => new Row
        {
            ["channel"] = channel, ["active"] = lease != null, ["connected"] = !offline,
            ["hasConnectivityHook"] = connectivity != null, ["sent"] = sent, ["delivered"] = delivered,
            ["queued"] = queue.Count, ["lost"] = dropped, ["disconnectedDrops"] = interrupted,
            ["overflow"] = overflow, ["discardedOnRestore"] = discarded, ["callbackErrors"] = errors
        };

        internal static object Control(Row args)
        {
            var link = Find(args);
            var token = PlayerArgs.Str(args, "lease");
            if (!Guid.TryParseExact(token, "N", out _))
                throw new PlayerCommandException("INVALID_ARGS", "Expected a unique 32-digit hexadecimal lease.");
            var action = PlayerArgs.Str(args, "action");
            link.Advance();
            if (action == "restore")
            {
                if (link.lease != null && link.lease != token)
                    throw new PlayerCommandException("SIMULATION_BUSY", "Another run owns this channel.");
                link.Restore();
                return link.Report();
            }
            if (action != "apply") throw new PlayerCommandException("INVALID_ARGS", "Use apply or restore.");
            if (link.lease != null) throw new PlayerCommandException("SIMULATION_BUSY", "Simulation already active.");
            int duration = PlayerArgs.IntStrict(args, "durationMs", 1000, 100, 120000);
            int latency = PlayerArgs.IntStrict(args, "latencyMs", 0, 0, 10000);
            int jitter = PlayerArgs.IntStrict(args, "jitterMs", 0, 0, latency);
            int disconnect = PlayerArgs.IntStrict(args, "disconnectMs", 0, 0, duration - 1);
            int seed = PlayerArgs.IntStrict(args, "seed", 1, 0, int.MaxValue);
            double loss = PlayerArgs.Dbl(args, "lossPercent", 0);
            if (double.IsNaN(loss) || loss < 0 || loss > 100)
                throw new PlayerCommandException("INVALID_ARGS", "lossPercent must be between 0 and 100.");
            double now = link.clock();
            link.sent = link.delivered = link.dropped = link.interrupted = link.overflow = link.errors = link.discarded = 0;
            link.latency = latency;
            link.jitter = jitter;
            link.loss = loss;
            link.random = new System.Random(seed);
            link.lease = token;
            link.expires = now + duration / 1000.0;
            link.reconnectAt = now + disconnect / 1000.0;
            link.lastDue = now;
            link.SetOffline(disconnect > 0);
            return link.Report();
        }
    }
}
