using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using UnityEngine;
using Frame = FerryCrewTransport.Frame;

public sealed partial class FerryGame
{
    FerryCrewTransport crew;
    internal bool CrewMode { get; private set; }
    bool crewApplying;
    string crewError, crewSession, crewInstance, crewNotice, crewLastMove;
    Frame crewPending;
    int crewController, crewMask = 1, crewMoves, crewTransfers, crewDuplicates;
    long crewRevision = -1, crewRequest, crewSerial;
    double crewNext, crewSubmitted, crewLastState;
    int savedFrameLimit;
    bool changedFrameLimit;
    static double CrewTime => Time.realtimeSinceStartupAsDouble;

    static string Flag(string[] args, string name, string fallback = null)
    {
        int index = Array.IndexOf(args, name);
        if (index < 0) return fallback;
        if (index + 1 == args.Length || args[index + 1].StartsWith("-") || Array.LastIndexOf(args, name) != index)
            throw new ArgumentException("Supply one value for " + name + ".");
        return args[index + 1];
    }

    void StartCrew()
    {
        var args = Environment.GetCommandLineArgs();
        bool host = args.Contains("-ferryCrewHost"), join = args.Contains("-ferryCrewJoin");
        CrewMode = host || join;
        if (!CrewMode) return;
        try {
            if (host == join) throw new ArgumentException("Select host or join for this crew session.");
            int seats = int.Parse(Flag(args, "-ferryCrewSeats", "2"));
            int seat = host ? 0 : int.Parse(Flag(args, "-ferryCrewSeat"));
            var bindIP = IPAddress.Parse(Flag(args, "-ferryCrewBind", "127.0.0.1"));
            IPEndPoint captain = null;
            if (join) {
                var endpoint = Flag(args, "-ferryCrewJoin").Split(':');
                if (endpoint.Length != 2) throw new ArgumentException("Join an explicit IPv4 address and port.");
                captain = new IPEndPoint(IPAddress.Parse(endpoint[0]), int.Parse(endpoint[1]));
                if (IPAddress.IsLoopback(bindIP) != IPAddress.IsLoopback(captain.Address))
                    throw new ArgumentException("Choose a local LAN address with -ferryCrewBind when joining a LAN host.");
            }
            int port = host ? int.Parse(Flag(args, "-ferryCrewHost")) : 0;
            var configured = Environment.GetEnvironmentVariable(host ? "FERRY_CREW_HOST_KEY" : "FERRY_CREW_SEAT_KEY");
            var key = host && string.IsNullOrEmpty(configured) ? FerryCrewTransport.RandomKey() : FerryCrewTransport.Key(configured);
            crew = new FerryCrewTransport(new IPEndPoint(bindIP, port), captain, seat, seats, key);
            crewInstance = Guid.NewGuid().ToString("N");
            if (host) { crewSession = Guid.NewGuid().ToString("N"); crewRevision = 0; }
            if (Application.isBatchMode && Application.targetFrameRate <= 0) {
                savedFrameLimit = Application.targetFrameRate;
                Application.targetFrameRate = 30;
                changedFrameLimit = true;
            }
        } catch (Exception ex) { crewError = ex.Message; }
    }

    int Online()
    {
        if (!crew.Host) return crewMask;
        int mask = 1;
        for (int i = 1; i < crew.Count; i++)
            if (crew.Peers[i].Instance != null && CrewTime - crew.Peers[i].LastSeen < 5) mask |= 1 << i;
        return mask;
    }

    void Update()
    {
        if (crew == null) return;
        try {
            crew.Poll(HandleCrew);
            if (CrewTime < crewNext) return;
            crewNext = CrewTime + .15;
            if (crew.Host) {
                for (int i = 1; i < crew.Count; i++) {
                    var peer = crew.Peers[i];
                    if (peer.Instance == null || CrewTime - peer.LastSeen > 10) continue;
                    crew.Send(i, new Frame { kind = "state", instance = peer.Instance, session = crewSession,
                        serial = ++peer.Serial, fingerprint = runner.Session.Fingerprint, revision = crewRevision,
                        sequence = runner.Session.Sequence, controller = crewController, seats = crew.Count, online = Online(),
                        request = peer.LastRequest, accepted = peer.Accepted, transfers = crewTransfers, moves = crewMoves,
                        action = crewLastMove, save = runner.Session.Save() });
                }
            } else {
                // Expired input remains pending until its receipt; the user can see its uncertain outcome.
                var packet = crewPending != null && CrewTime - crewSubmitted <= 20 ? crewPending :
                    new Frame { kind = "hello", instance = crewInstance, session = crewSession, fingerprint = runner.Session.Fingerprint };
                crew.Send(crew.LocalSeat, packet);
            }
        } catch (SocketException) { crewNotice = "Waiting for crew transport."; }
    }

    // Crew revision also advances on handoffs, where the game turn stays the same.
    // Sample only after this process has committed or restored that revision.
    [System.Diagnostics.Conditional("UNITY_EDITOR")]
    [System.Diagnostics.Conditional("DEVELOPMENT_BUILD")]
    void ObserveCrewRevision()
    {
#if UNITY_EDITOR || DEBUG || UNITY_INCLUDE_INSTRUMENTATION || UNITY_ENABLE_CHECKS
        if (crewRevision < 1 || crewRevision > int.MaxValue) return;
        UnityMCP.Runtime.PlayerFlightRecorder.SimulationTick((int)crewRevision, new System.Collections.Generic.Dictionary<string, object> {
            ["session"] = crewSession, ["controller"] = crewController, ["sequence"] = runner.Session.Sequence,
            ["battery"] = runner.Session["battery"], ["moves"] = crewMoves, ["transfers"] = crewTransfers,
            ["save"] = runner.Session.Save()
        });
#endif
    }

    void HandleCrew(int seat, Frame msg, IPEndPoint from)
    {
        if (msg.fingerprint != runner.Session.Fingerprint || !Guid.TryParseExact(msg.instance, "N", out _)) return;
        if (!crew.Host) {
            if (msg.kind != "state" || msg.instance != crewInstance || !Guid.TryParseExact(msg.session, "N", out _) ||
                (crewSession != null && crewSession != msg.session) || msg.serial <= crewSerial || msg.revision < crewRevision ||
                msg.seats != crew.Count || msg.controller < 0 || msg.controller >= crew.Count || msg.sequence < 0) return;
            long previousViewRevision = crewRevision;
            if (msg.revision != crewRevision) {
                if (string.IsNullOrEmpty(msg.save)) return;
                var saved = JsonUtility.FromJson<UnityMCP.Missions.MissionSave>(msg.save);
                if (saved == null || saved.sequence != msg.sequence) return;
                if (crewRevision < 0 || msg.sequence != runner.Session.Sequence) {
                    bool contiguous = crewRevision >= 0 && msg.sequence == runner.Session.Sequence + 1 &&
                        msg.revision == crewRevision + 1 && !string.IsNullOrEmpty(msg.action);
                    try { runner.Restore(msg.save); }
                    catch (ArgumentException) { return; }
                    // A contiguous move plays its normal animation. After lost history, snap to authenticated facts.
                    if (!contiguous) SetTraveling(false);
                    Performed?.Invoke(contiguous ? msg.action : "restore");
                }
            }
            crewSerial = msg.serial; crewSession = msg.session; crewRevision = msg.revision;
            crewController = msg.controller; crewMask = msg.online; crewMoves = msg.moves; crewTransfers = msg.transfers;
            crewLastState = CrewTime;
            if (msg.revision != previousViewRevision) { ObserveCrewRevision(); Refresh("Crew progress synchronized."); }
            if (crewPending != null && crewPending.request == msg.request) {
                crewNotice = msg.accepted ? "Crew order accepted." : "Order rejected at the current revision.";
                crewPending = null;
            }
            return;
        }
        var peer = crew.Peers[seat];
        if (msg.kind == "hello") {
            if (!string.IsNullOrEmpty(msg.session) && msg.session != crewSession) return;
            if (peer.Instance == null) { peer.Instance = msg.instance; peer.Endpoint = from; }
            if (peer.Instance == msg.instance && from.Equals(peer.Endpoint)) peer.LastSeen = CrewTime;
            return;
        }
        if ((msg.kind != "move" && msg.kind != "pass") || msg.session != crewSession || msg.instance != peer.Instance ||
            !from.Equals(peer.Endpoint) || msg.request < 1) return;
        peer.LastSeen = CrewTime;
        if (msg.request == peer.LastRequest) { crewDuplicates++; return; }
        if (msg.request != peer.LastRequest + 1) return;
        // Consume before executing. A retry of an accepted or rejected order only gets the saved receipt.
        peer.LastRequest = msg.request;
        peer.Accepted = ApplyCrewOrder(seat, msg);
    }

    bool ApplyCrewOrder(int sender, Frame order)
    {
        if (sender != crewController || order.revision != crewRevision || order.sequence != runner.Session.Sequence ||
            order.fingerprint != runner.Session.Fingerprint) return false;
        if (order.kind == "pass") {
            if (order.target < 0 || order.target >= crew.Count || order.target == sender || (Online() & 1 << order.target) == 0 ||
                runner.Session["battery"] != "pack") return false;
            crewController = order.target; crewTransfers++; crewRevision++;
            ObserveCrewRevision();
            return true;
        }
        if (order.kind != "move" || !runner.Session.Available().Contains(order.action)) return false;
        long sequence = runner.Session.Sequence;
        crewApplying = true;
        try { Step(order.action, "", sequence, order.fingerprint); }
        finally {
            crewApplying = false;
            // Presentation callbacks run after game state commits; the revision follows the committed state.
            if (runner.Session.Sequence != sequence) { crewLastMove = order.action; crewMoves++; crewRevision++; ObserveCrewRevision(); }
        }
        return runner.Session.Sequence == sequence + 1;
    }

    bool SubmitCrew(string kind, string action, int target)
    {
        if (crew == null || crewRevision < 0 || crewPending != null || crewController != crew.LocalSeat || Busy || Paused ||
            (!crew.Host && CrewTime - crewLastState >= 5)) return false;
        if (kind == "move" && !runner.Session.Available().Contains(action)) return false;
        if (kind == "pass" && (target < 0 || target >= crew.Count || target == crew.LocalSeat || (Online() & 1 << target) == 0 ||
            runner.Session["battery"] != "pack")) return false;
        var frame = new Frame { kind = kind, instance = crewInstance, session = crewSession, action = action, target = target,
            fingerprint = runner.Session.Fingerprint, sequence = runner.Session.Sequence, request = ++crewRequest, revision = crewRevision };
        if (crew.Host) return ApplyCrewOrder(0, frame);
        crewPending = frame; crewSubmitted = CrewTime; crewNext = 0;
        return true;
    }
    internal bool CrewOrder(string action) => SubmitCrew("move", action, 0);
    internal bool CrewPass(int seat) => SubmitCrew("pass", null, seat);
    internal bool CopyCrewInvite(int seat)
    {
        if (crew == null || !crew.Host || seat <= 0 || seat >= crew.Count || crew.Peers[seat].Instance != null) return false;
        GUIUtility.systemCopyBuffer = crew.Invite(seat);
        return true;
    }
    internal bool CrewMatches(string session, long revision, string fingerprint) => crew != null && crewSession != null &&
        crewSession == session && crewRevision == revision && runner.Session.Fingerprint == fingerprint;

    internal Dictionary<string, object> CrewStatus()
    {
        if (crew == null) return new Dictionary<string, object> { ["enabled"] = CrewMode, ["ready"] = false, ["error"] = crewError };
        return new Dictionary<string, object> { ["enabled"] = true, ["ready"] = crewRevision >= 0 && (crew.Host || CrewTime - crewLastState < 5),
            ["protocol"] = FerryCrewTransport.Version, ["session"] = crewSession, ["instance"] = crewInstance,
            ["seat"] = crew.LocalSeat, ["seats"] = crew.Count, ["port"] = crew.Port, ["online"] = Online(), ["revision"] = crewRevision,
            ["controller"] = crewController, ["sequence"] = runner.Session.Sequence, ["battery"] = runner.Session["battery"],
            ["carrierSeat"] = runner.Session["battery"] == "pack" ? (object)crewController : null,
            ["fingerprint"] = runner.Session.Fingerprint, ["save"] = runner.Session.Save(), ["pending"] = crewPending?.request ?? 0L, ["busy"] = Busy || Paused,
            ["transfers"] = crewTransfers, ["moves"] = crewMoves, ["duplicates"] = crewDuplicates, ["notice"] = crewNotice };
    }

    void OnGUI()
    {
        if (!CrewMode || Application.isBatchMode) return;
        if (TryGetComponent<FerryUI>(out var ferryUi) && ferryUi.isActiveAndEnabled) return;
        GUILayout.BeginArea(new Rect(Mathf.Max(8, Screen.width - 292), 8, 284, Mathf.Min(350, Screen.height - 16)), GUI.skin.box);
        if (crew == null) GUILayout.Label(crewError ?? "Crew unavailable.");
        else {
            GUILayout.Label(crew.Host ? "Captain   ·   UDP " + crew.Port : "Crew seat " + crew.LocalSeat);
            GUILayout.Label(crewRevision < 0 ? "Joining the captain…" : "Controls: seat " + crewController + "   ·   Revision " + crewRevision);
            if (crewRevision >= 0 && runner.Session["battery"] == "pack") GUILayout.Label("Battery carrier: seat " + crewController);
            if (crewPending != null) GUILayout.Label("Awaiting receipt for order " + crewPending.request);
            else if (!string.IsNullOrEmpty(crewNotice)) GUILayout.Label(crewNotice);
            int mask = Online();
            for (int i = 0; i < crew.Count; i++) {
                if (crewController == crew.LocalSeat && i != crew.LocalSeat && (mask & 1 << i) != 0 && runner.Session["battery"] == "pack" &&
                    GUILayout.Button("Hand battery controls to seat " + i)) CrewPass(i);
                if (crew.Host && i > 0 && crew.Peers[i].Instance == null && GUILayout.Button("Copy private invite for seat " + i))
                    CopyCrewInvite(i);
            }
        }
        GUILayout.EndArea();
    }

    void OnDestroy()
    {
        crew?.Dispose(); crew = null;
        if (changedFrameLimit && Application.targetFrameRate == 30) Application.targetFrameRate = savedFrameLimit;
    }
}
