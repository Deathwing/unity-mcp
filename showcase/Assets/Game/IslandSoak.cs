#if UNITY_EDITOR || DEBUG || UNITY_INCLUDE_INSTRUMENTATION || UNITY_ENABLE_CHECKS
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using UnityEngine;
using UnityMCP.Runtime;
#if ENABLE_INPUT_SYSTEM
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.LowLevel;
#endif

// Created only on the first soak request. Ordinary expedition play has no extra update or sockets.
[DefaultExecutionOrder(1000)]
public sealed class IslandSoak : MonoBehaviour
{
    IslandExpedition game;
    string session, lastRestored;
    double lastRequest;
    static double Now => Time.realtimeSinceStartupAsDouble;
    static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;

    static IslandSoak Instance(bool create)
    {
        var expedition = UnityEngine.Object.FindAnyObjectByType<IslandExpedition>();
        if (!expedition) throw new InvalidOperationException("Open the expedition scene first.");
        var component = expedition.GetComponent<IslandSoak>();
        if (!component && create) component = expedition.gameObject.AddComponent<IslandSoak>();
        if (!component) throw new InvalidOperationException("The survey session has not started.");
        component.game = expedition;
        return component;
    }

    static string SessionId(Dictionary<string,object> args)
    {
        if (!args.TryGetValue("runId", out var value) || !(value is string id) || !Guid.TryParseExact(id, "D", out var parsed))
            throw new ArgumentException("Expected a run UUID.");
        return parsed.ToString("D");
    }

    [MCPPlayerCommand("isle_soak_control", Description="Exercise a local survey session, gamepad field guide or reduced motion profile.")]
    public static object Control(Dictionary<string,object> args)
    {
        string id = SessionId(args);
        if (!args.TryGetValue("operation", out var value) || !(value is string operation)) throw new ArgumentException("Expected an operation.");
        int window = 0;
        switch (operation) {
            case "inputTiming":
                if (!args.TryGetValue("windowMs", out var rawWindow) ||
                    !(rawWindow is int || rawWindow is long || rawWindow is double || rawWindow is float))
                    throw new ArgumentException("windowMs must be an integer from 16 to 3000.");
                double requested = Convert.ToDouble(rawWindow, Invariant);
                if (!(requested >= 16 && requested <= 3000) || requested != Math.Truncate(requested))
                    throw new ArgumentOutOfRangeException("windowMs", "Expected an integer from 16 to 3000.");
                window = (int)requested;
                goto case "controller";
            case "controller":
#if ENABLE_INPUT_SYSTEM
                break;
#else
                throw new InvalidOperationException("Enable the Unity Input System to run the field-guide gamepad test.");
#endif
            case "join": case "disconnect": case "reconnect": case "reducedMotion": case "restore":
                break;
            default: throw new ArgumentException("Unknown survey operation.");
        }
        var soak = Instance(true);
        if (soak.session != null && soak.session != id) throw new InvalidOperationException("Another survey session is active.");
        if (operation == "restore") {
            soak.Restore();
            soak.lastRestored = id;
        } else {
            soak.session = id;
            soak.lastRestored = null;
            soak.lastRequest = Now;
            try {
                switch (operation) {
                    case "join": case "reconnect": soak.Join(); break;
                    case "disconnect": soak.Disconnect(); break;
                    case "controller": soak.StartGamepad(true, 0); break;
                    case "inputTiming": soak.StartGamepad(false, window); break;
                    case "reducedMotion": soak.StartReducedMotion(); break;
                }
            } catch {
                soak.Restore();
                throw;
            }
        }
        return new Dictionary<string,object> { { "accepted", true } };
    }

    [MCPPlayerCommand("isle_soak_state", ReadOnly=true, Description="Observe actual survey replication, field-guide focus and presentation state.")]
    public static object Observe(Dictionary<string,object> args)
    {
        string id = SessionId(args);
        var soak = Instance(false);
        if (soak.session != null && soak.session != id) throw new InvalidOperationException("Another survey session is active.");
        if (soak.session == id) soak.lastRequest = Now;
        return new Dictionary<string,object> {
            {"runId",soak.session ?? soak.lastRestored ?? ""}, {"networkError", soak.networkError ?? ""}, {"connected",soak.client != null && Now-soak.lastSnapshot < 1.25},
            {"memberCount",soak.memberCount}, {"sharedRevision",soak.receivedRevision}, {"replicatedPrisms",soak.prismSum},
            {"controllerOnly",soak.gamepadOnly}, {"focusAdvanced",soak.focusAdvanced}, {"activated",soak.activated},
            {"selectedSurvey",IslandExpedition.Names[soak.selection]}, {"windowMs",soak.inputWindow},
            {"inputAccepted",soak.inputAccepted}, {"inputLatencyMs",soak.latencyMs},
            {"reducedMotion",soak.motionFrames>=2}, {"cameraShake",!soak.cameraStable}, {"transitionMotion",!soak.sceneryStable},
            {"restored",soak.session == null && soak.lastRestored == id}
        };
    }

    // One session member owns the local relay. Its own gameplay client can leave independently.
    sealed class Member { public int prisms, x, z; public double lastSeen; }
    readonly Dictionary<IPEndPoint,Member> members = new Dictionary<IPEndPoint,Member>();
    readonly List<IPEndPoint> stale = new List<IPEndPoint>();
    UdpClient relay, client;
    IPEndPoint relayAddress;
    int revision, receivedRevision, memberCount, prismSum;
    double nextSend, lastSnapshot = double.NegativeInfinity;
    string networkError;
    static UdpClient Bind(int port)
    {
        var udp = new UdpClient(AddressFamily.InterNetwork);
        try {
            udp.ExclusiveAddressUse = true;
            udp.Client.Bind(new IPEndPoint(IPAddress.Loopback, port));
            udp.Client.Blocking = false;
            return udp;
        } catch { udp.Dispose(); throw; }
    }
    void Join()
    {
        if (client != null) return;
        if (relayAddress == null) {
            var bytes = Guid.Parse(session).ToByteArray();
            relayAddress = new IPEndPoint(IPAddress.Loopback, 42100 + ((bytes[0] * 256 + bytes[1]) % 10000));
            try { relay = Bind(relayAddress.Port); }
            catch (SocketException e) when (e.SocketErrorCode == SocketError.AddressAlreadyInUse || e.SocketErrorCode == SocketError.AccessDenied) {
                // A competing role can win the bind on Windows with SO_EXCLUSIVEADDRUSE.
            }
        }
        client = Bind(0);
        lastSnapshot = double.NegativeInfinity;
        receivedRevision = -1;
        nextSend = 0;
    }
    static void Send(UdpClient socket, IPEndPoint to, string message)
    {
        byte[] bytes = Encoding.ASCII.GetBytes(message);
        socket.Send(bytes, bytes.Length, to);
    }
    void Disconnect()
    {
        if (client == null) return;
        try { Send(client, relayAddress, session + "|leave"); }
        catch (SocketException) { /* Remote leases also expire when heartbeats stop. */ }
        finally { client.Dispose(); client = null; }
        lastSnapshot = double.NegativeInfinity;
        memberCount = prismSum = 0;
    }
    bool Number(string value, out int n) => int.TryParse(value, NumberStyles.Integer, Invariant, out n);
    void PumpRelay()
    {
        for (int i=0; i<32 && relay.Available>0; i++) {
            IPEndPoint from = new IPEndPoint(IPAddress.Any,0);
            byte[] data = relay.Receive(ref from);
            if (!IPAddress.IsLoopback(from.Address) || data.Length>160) continue;
            var parts = Encoding.ASCII.GetString(data).Split('|');
            if (parts.Length<2 || parts[0]!=session) continue;
            if (parts.Length==2 && parts[1]=="leave") {
                if (members.Remove(from)) revision++;
                continue;
            }
            if (parts.Length!=5 || parts[1]!="survey" || !Number(parts[2],out int p) || p<0 || p>3 ||
                !Number(parts[3],out int x) || !Number(parts[4],out int z)) continue;
            if (!members.TryGetValue(from,out var member)) {
                if (members.Count>=8) continue;
                member = new Member();
                members.Add(from,member);
                revision++;
            }
            if (member.prisms!=p || member.x!=x || member.z!=z) revision++;
            member.prisms=p; member.x=x; member.z=z; member.lastSeen=Now;
        }
        stale.Clear();
        foreach (var m in members) if (Now-m.Value.lastSeen>1.0) stale.Add(m.Key);
        foreach (var key in stale) { members.Remove(key); revision++; }
    }
    void Network()
    {
        if (relay!=null) PumpRelay();
        if (client!=null) {
            for (int i=0; i<16 && client.Available>0; i++) {
                IPEndPoint from = new IPEndPoint(IPAddress.Any,0);
                var data = client.Receive(ref from);
                if (!from.Equals(relayAddress) || data.Length>160) continue;
                var parts=Encoding.ASCII.GetString(data).Split('|');
                if (parts.Length!=5 || parts[0]!=session || parts[1]!="snapshot" || !Number(parts[2],out int count) ||
                    count<1 || count>8 || !Number(parts[3],out int rev) || rev<receivedRevision || !Number(parts[4],out int total)) continue;
                receivedRevision=rev; memberCount=count; prismSum=total; lastSnapshot=Now;
            }
        }
        if (Now<nextSend) return;
        nextSend=Now+.08;
        if (client!=null) {
            var pos=game.traveler.position;
            int prisms=0;
            foreach (var crystal in game.crystals) if (!crystal.gameObject.activeSelf) prisms++;
            Send(client,relayAddress,FormattableString.Invariant($"{session}|survey|{prisms}|{Mathf.RoundToInt(pos.x*10)}|{Mathf.RoundToInt(pos.z*10)}"));
        }
        if (relay!=null) {
            int total=0;
            foreach (var m in members.Values) total+=m.prisms;
            string snapshot=FormattableString.Invariant($"{session}|snapshot|{members.Count}|{revision}|{total}");
            foreach (var endpoint in members.Keys) Send(relay,endpoint,snapshot);
        }
    }

    int selection, displayed = -1, phase, inputWindow;
    bool gamepadOnly, focusAdvanced, activated, inputAccepted;
    double latencyMs, queuedAt;
#if ENABLE_INPUT_SYSTEM
    Gamepad pad, previousPad;
    string padLayout;
    InputActionMap map;
#endif
    void StartGamepad(bool navigation, int window)
    {
        StopGamepad();
        selection = 0; displayed = -1;
        focusAdvanced = activated = inputAccepted = gamepadOnly = false;
        latencyMs = 0; inputWindow = window;
#if ENABLE_INPUT_SYSTEM
        previousPad = Gamepad.current;
        // A software Gamepad has no native backend to report background support. An
        // unfocused development player disables it at AddDevice under the default policy.
        padLayout = "AsterionSoakPad" + Guid.NewGuid().ToString("N");
        InputSystem.RegisterLayout(@"{""extend"":""Gamepad"",""runInBackground"":""enabled""}", padLayout);
        pad = (Gamepad)InputSystem.AddDevice(padLayout);
        if (!pad.enabled || !pad.canRunInBackground)
            throw new InvalidOperationException("The private survey gamepad is disabled by the player input focus policy.");
        map = new InputActionMap("Field guide");
        map.devices = new UnityEngine.InputSystem.Utilities.ReadOnlyArray<InputDevice>(new InputDevice[]{pad});
        var next = map.AddAction("Next survey", InputActionType.Button, "<Gamepad>/dpad/right");
        var open = map.AddAction("Open survey", InputActionType.Button, "<Gamepad>/buttonSouth");
        next.performed += c => {
            if (c.control.device != pad) return;
            selection = (selection+1)%IslandExpedition.Names.Length;
            focusAdvanced = selection != 0;
        };
        open.performed += c => {
            if (c.control.device != pad) return;
            latencyMs = (Now-queuedAt)*1000.0;
            inputAccepted = navigation || latencyMs <= window;
            if (!inputAccepted) return;
            displayed=selection;
            gamepadOnly=true; activated=true;
        };
        map.Enable();
        phase=navigation ? 1 : 3;
#else
        throw new InvalidOperationException("Enable the Unity Input System to run the field-guide gamepad test.");
#endif
    }
    void PumpGamepad()
    {
#if ENABLE_INPUT_SYSTEM
        if (pad == null || phase==0) return;
        if (phase==1) InputSystem.QueueStateEvent(pad, new GamepadState().WithButton(GamepadButton.DpadRight));
        else if (phase==3) {
            queuedAt=Now;
            InputSystem.QueueStateEvent(pad, new GamepadState().WithButton(GamepadButton.South));
        } else InputSystem.QueueStateEvent(pad, new GamepadState());
        phase = phase==4 ? 0 : phase+1;
#endif
    }
    void StopGamepad()
    {
#if ENABLE_INPUT_SYSTEM
        if (map!=null) { map.Disable(); map.Dispose(); map=null; }
        if (pad!=null) {
            InputSystem.RemoveDevice(pad);
            if (previousPad!=null && previousPad.added) previousPad.MakeCurrent();
            pad=null; previousPad=null;
        }
        if (padLayout!=null) {
            InputSystem.RemoveLayout(padLayout);
            padLayout=null;
        }
#endif
        phase=0;
    }
    void OnGUI()
    {
        if (session==null || (!activated && phase==0)) return;
        GUILayout.BeginArea(new Rect(18,172,330,150),GUI.skin.box);
        GUILayout.Label("EXPEDITION FIELD GUIDE");
        for (int i=0; i<IslandExpedition.Names.Length; i++)
            GUILayout.Label((selection==i ? "> " : "   ") + IslandExpedition.Names[i]);
        if (displayed>=0) {
            float distance = Vector3.Distance(game.traveler.position, game.crystals[displayed].position);
            GUILayout.Label($"Survey beacon distance: {distance:F1} m");
        }
        GUILayout.EndArea();
    }

    Transform[] scenery;
    Vector3[] positions;
    Quaternion[] rotations;
    Vector3 cameraPosition;
    Quaternion cameraRotation;
    float filmTime;
    int motionFrames;
    bool cameraStable, sceneryStable;
    void StartReducedMotion()
    {
        cameraPosition=game.lens.transform.position;
        cameraRotation=game.lens.transform.rotation;
        var objects=new List<Transform>(game.birds);
        objects.AddRange(game.falls); objects.AddRange(game.crystals);
        scenery=objects.ToArray();
        positions=Array.ConvertAll(scenery,t=>t.localPosition);
        rotations=Array.ConvertAll(scenery,t=>t.localRotation);
        filmTime=Shader.GetGlobalFloat("_FilmTime");
        motionFrames=0; cameraStable=sceneryStable=false;
    }
    void LateUpdate()
    {
        if (scenery==null) return;
        game.lens.transform.SetPositionAndRotation(cameraPosition,cameraRotation);
        cameraStable=Vector3.Distance(cameraPosition,game.lens.transform.position)<.001f &&
            Quaternion.Angle(cameraRotation,game.lens.transform.rotation)<.1f;
        sceneryStable=true;
        for (int i=0; i<scenery.Length; i++) {
            scenery[i].SetLocalPositionAndRotation(positions[i],rotations[i]);
            sceneryStable &= Vector3.Distance(scenery[i].localPosition,positions[i])<.001f &&
                Quaternion.Angle(scenery[i].localRotation,rotations[i])<.1f;
        }
        Shader.SetGlobalFloat("_FilmTime",filmTime);
        motionFrames++;
    }
    void Update()
    {
        if (session==null) return;
        if (Now-lastRequest>15) { Restore(); return; }
        PumpGamepad();
        if (client==null && relay==null) return;
        try { Network(); }
        catch (SocketException e) { networkError=e.SocketErrorCode.ToString(); }
    }
    void Restore()
    {
        string previous=session;
        Disconnect();
        if (relay!=null) { relay.Dispose(); relay=null; }
        members.Clear(); relayAddress=null; revision=receivedRevision=memberCount=prismSum=0;
        StopGamepad(); scenery=null; positions=null; rotations=null; motionFrames=0;
        focusAdvanced=activated=inputAccepted=gamepadOnly=false;
        cameraStable=sceneryStable=false; selection=0; displayed=-1; inputWindow=0; latencyMs=0;
        lastRestored=previous; session=null; networkError=null;
    }
    void OnDisable() { if (session != null) Restore(); }
}
#endif
