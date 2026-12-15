using System;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using UnityEngine;
#if UNITY_EDITOR || DEBUG || UNITY_INCLUDE_INSTRUMENTATION || UNITY_ENABLE_CHECKS
using UnityMCP.Runtime;
#endif

// Each guest is issued a separate seat key. Only the captain has the key from which seats are derived.
internal sealed class FerryCrewTransport : IDisposable
{
    const int Header = 36, Limit = 8192;
    internal const int Version = 1;
    [Serializable]
    internal sealed class Frame
    {
        public string kind, instance, session, fingerprint, action, save;
        public long revision, sequence, request, serial;
        public int target, controller, seats, online, transfers, moves;
        public bool accepted;
    }

    internal sealed class Seat : IDisposable
    {
        internal byte[] Up, Down;
        internal IPEndPoint Endpoint;
        internal string Instance;
        internal double LastSeen;
        internal long LastRequest, Serial;
        internal bool Accepted;
        readonly Action<byte[]> deliver;
#if UNITY_EDITOR || DEBUG || UNITY_INCLUDE_INSTRUMENTATION || UNITY_ENABLE_CHECKS
        readonly MCPNetworkLink link;
#endif
        internal Seat(int index, byte[] key, UdpClient socket, bool host)
        {
            Up = Derive(key, "up"); Down = Derive(key, "down");
            deliver = data => { if (Endpoint != null) socket.Send(data, data.Length, Endpoint); };
#if UNITY_EDITOR || DEBUG || UNITY_INCLUDE_INSTRUMENTATION || UNITY_ENABLE_CHECKS
            link = new MCPNetworkLink(host ? "ferry_down_" + index : "ferry_up", deliver);
#endif
        }
        internal void Send(byte[] packet)
        {
#if UNITY_EDITOR || DEBUG || UNITY_INCLUDE_INSTRUMENTATION || UNITY_ENABLE_CHECKS
            link.Send(packet);
#else
            deliver(packet);
#endif
        }
        public void Dispose()
        {
#if UNITY_EDITOR || DEBUG || UNITY_INCLUDE_INSTRUMENTATION || UNITY_ENABLE_CHECKS
            link.Dispose();
#endif
        }
    }

    internal readonly int LocalSeat, Count, Port;
    internal readonly bool Host;
    internal readonly Seat[] Peers;
    readonly UdpClient socket;
    readonly byte[] master;

    internal static byte[] RandomKey()
    {
        var key = new byte[32];
        using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(key);
        return key;
    }
    internal static byte[] Key(string value)
    {
        byte[] key;
        try { key = Convert.FromBase64String(value ?? ""); } catch (FormatException) { throw new ArgumentException("Expected a base64 seat credential."); }
        if (key.Length != 32) throw new ArgumentException("Crew credentials must contain 32 random bytes.");
        return key;
    }
    static byte[] Derive(byte[] key, string scope)
    {
        using (var mac = new HMACSHA256(key)) return mac.ComputeHash(Encoding.ASCII.GetBytes("last-ferry/crew/v1/" + scope));
    }
    internal string Invite(int seat) => Host && seat > 0 && seat < Count ? Convert.ToBase64String(Derive(master, "seat/" + seat)) : null;
    internal static bool LocalAddress(IPAddress ip)
    {
        if (ip == null || ip.AddressFamily != AddressFamily.InterNetwork) return false;
        byte[] n = ip.GetAddressBytes();
        return IPAddress.IsLoopback(ip) || n[0] == 10 || n[0] == 192 && n[1] == 168 || n[0] == 172 && n[1] >= 16 && n[1] <= 31;
    }

    internal FerryCrewTransport(IPEndPoint bind, IPEndPoint captain, int localSeat, int seats, byte[] credential)
    {
        Host = captain == null; Count = seats; LocalSeat = localSeat;
        if (!LocalAddress(bind.Address) || seats < 2 || seats > 8 || localSeat < 0 || localSeat >= seats || (localSeat == 0) != Host ||
            (!Host && (!LocalAddress(captain.Address) || captain.Port < 1))) throw new ArgumentException("Invalid crew binding or seat.");
        Peers = new Seat[seats];
        master = Host ? credential : null;
        socket = new UdpClient(AddressFamily.InterNetwork);
        try {
            socket.ExclusiveAddressUse = true;
            socket.Client.Bind(bind);
            Port = ((IPEndPoint)socket.Client.LocalEndPoint).Port;
            if (Host) {
                for (int i = 1; i < seats; i++) Peers[i] = new Seat(i, Derive(master, "seat/" + i), socket, true);
            } else Peers[localSeat] = new Seat(localSeat, credential, socket, false) { Endpoint = captain };
        } catch { Dispose(); throw; }
    }

    // Magic, version, seat, 32-byte MAC, bounded JSON. Directional keys prevent reflecting a reply as an input.
    static byte[] Encode(int seat, byte[] key, Frame frame)
    {
        var body = Encoding.UTF8.GetBytes(JsonUtility.ToJson(frame));
        if (body.Length > Limit - Header) throw new InvalidOperationException("Crew snapshot exceeds its datagram budget.");
        var packet = new byte[Header + body.Length];
        packet[0] = 70; packet[1] = 67; packet[2] = Version; packet[3] = (byte)seat;
        Buffer.BlockCopy(body, 0, packet, Header, body.Length);
        using (var mac = new HMACSHA256(key)) Buffer.BlockCopy(mac.ComputeHash(body), 0, packet, 4, 32);
        return packet;
    }
    static bool HeaderValid(byte[] packet, int count) => packet.Length > Header && packet.Length <= Limit &&
        packet[0] == 70 && packet[1] == 67 && packet[2] == Version && packet[3] > 0 && packet[3] < count;

    static bool Authentic(byte[] packet, byte[] key)
    {
        using (var mac = new HMACSHA256(key)) {
            var expected = mac.ComputeHash(packet, Header, packet.Length - Header);
            int different = 0;
            for (int i = 0; i < expected.Length; i++) different |= packet[i + 4] ^ expected[i];
            return different == 0;
        }
    }
    internal void Send(int seat, Frame frame)
    {
        var peer = Peers[seat];
        peer.Send(Encode(seat, Host ? peer.Down : peer.Up, frame));
    }

    internal void Poll(Action<int, Frame, IPEndPoint> receive)
    {
        for (int n = 0; n < 32 && socket.Client.Poll(0, SelectMode.SelectRead); n++) {
            IPEndPoint from = null;
            var packet = socket.Receive(ref from);
            if (!HeaderValid(packet, Count) || !LocalAddress(from.Address)) continue;
            int seat = packet[3];
            var peer = Peers[seat];
            if (peer == null || (!Host && !from.Equals(peer.Endpoint)) || !Authentic(packet, Host ? peer.Up : peer.Down)) continue;
            Frame frame;
            try { frame = JsonUtility.FromJson<Frame>(Encoding.UTF8.GetString(packet, Header, packet.Length - Header)); }
            catch (ArgumentException) { continue; }
            if (frame != null) receive(seat, frame, from);
        }
    }

    // Local contract checks, with fresh throwaway keys and no socket access.
    internal static bool CheckEnvelope()
    {
        var secret = RandomKey();
        var packet = Encode(1, secret, new Frame { kind = "hello" });
        if (!HeaderValid(packet, 2) || !Authentic(packet, secret) || Authentic(packet, Derive(secret, "wrong-seat"))) return false;
        packet[2]++;
        if (HeaderValid(packet, 2)) return false;
        packet[2]--; packet[3] = 2;
        if (HeaderValid(packet, 2)) return false;
        packet[3] = 1; packet[Header] ^= 1;
        return !Authentic(packet, secret);
    }
    public void Dispose()
    {
        if (Peers != null) foreach (var peer in Peers) peer?.Dispose();
        socket?.Close();
    }
}
