// PlayerActionDiagnosticsTests — player_input_actions: what an
// InputAction consumed, kept apart from what its devices hold. Parameter
// parsing, selector matching (unknown and ambiguous names, the enabled match
// taken over disabled copies), action values as JSON and the game's opt-in
// projections are pure. With the Input System package (UNITY_MCP_HAS_INPUTSYSTEM)
// real actions are read through several pointer devices, a click's edges follow
// the input update, and an event that changes nothing is a device update
// without any action edge. player_input exclusive:true hands pointer actions
// to the virtual pointer: refused while a virtual button is held, and a touch
// in progress ends canceled.

#if UNITY_EDITOR

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

using NUnit.Framework;

using UnityEngine;
#if UNITY_MCP_HAS_INPUTSYSTEM
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.LowLevel;
#endif

using UnityMCP.Runtime;

namespace UnityMCP.Tests
{
    public class PlayerActionDiagnosticsTests
    {
        private readonly List<IDisposable> _registrations = new List<IDisposable>();

        [TearDown]
        public void TearDown()
        {
            foreach (var r in _registrations) r.Dispose();
            _registrations.Clear();
#if UNITY_MCP_HAS_INPUTSYSTEM
            TearDownInput();
#endif
        }

        private static Dictionary<string, object> Dict(object o) => (Dictionary<string, object>)o;
        private static List<object> List(object o) => (List<object>)o;

        // ─── Parameters ────────────────────────────────────────────────

        [Test]
        public void Args_RejectUnknownParameters_EmptyNames_AndOutOfRangeValues()
        {
            var ex = Assert.Throws<PlayerCommandException>(() => PlayerActionArgs.Parse(new Dictionary<string, object> { { "actions", "Gameplay/Point" }, { "diagnose", true } }));
            Assert.AreEqual("INVALID_ARGS", ex.Code);
            StringAssert.Contains("diagnose", ex.Message);
            Assert.Throws<PlayerCommandException>(() => PlayerActionArgs.Parse(new Dictionary<string, object>()), "neither actions nor projections");
            Assert.Throws<PlayerCommandException>(() => PlayerActionArgs.Parse(new Dictionary<string, object> { { "actions", "A/B" }, { "observeFrames", 121.0 } }));
            Assert.Throws<PlayerCommandException>(() => PlayerActionArgs.Parse(new Dictionary<string, object> { { "projections", "capture" }, { "asset", "Controls" } }), "asset narrows actions only");
            Assert.Throws<PlayerCommandException>(() => PlayerActionArgs.Parse(new Dictionary<string, object> { { "actions", new List<object> { "A/B", "" } } }));
            Assert.Throws<PlayerCommandException>(() => PlayerActionArgs.Parse(new Dictionary<string, object> { { "actions", new List<object> { 3.0 } } }), "names are strings");
            Assert.Throws<PlayerCommandException>(() => PlayerActionArgs.Parse(new Dictionary<string, object> { { "actions", Enumerable.Range(0, 17).Select(i => (object)("Map/A" + i)).ToList() } }));
            Assert.Throws<PlayerCommandException>(() => PlayerActionArgs.Parse(new Dictionary<string, object> { { "actions", "Gameplay/" } }));

            var parsed = PlayerActionArgs.Parse(new Dictionary<string, object>
            {
                { "actions", new List<object> { "Gameplay/Point", "Click" } },
                { "observeFrames", 5.0 },
                { "ui", false },
                { PlayerArgs.TimeoutKey, 30000 }
            });
            Assert.AreEqual(2, parsed.Actions.Count);
            Assert.AreEqual("Gameplay", parsed.Actions[0].Map);
            Assert.AreEqual("Point", parsed.Actions[0].Name);
            Assert.IsNull(parsed.Actions[1].Map, "a bare name matches any map");
            Assert.AreEqual(5, parsed.ObserveFrames);
            Assert.IsTrue(parsed.Devices);
            Assert.IsFalse(parsed.Ui);
        }

        [Test]
        public void Selector_ReadsMapAndAction_OrAnId()
        {
            var s = PlayerActionSelector.Parse(" Gameplay/Point ");
            Assert.AreEqual("Gameplay/Point", s.Text);
            Assert.AreEqual("Gameplay", s.Map);
            Assert.AreEqual("Point", s.Name);
            Assert.IsNull(s.Id);

            var id = PlayerActionSelector.Parse("{B1F3C5A2-0D44-4C1F-9A10-7E8C1F0A2002}");
            Assert.AreEqual("b1f3c5a2-0d44-4c1f-9a10-7e8c1f0a2002", id.Id);
            Assert.IsNull(id.Name);
            Assert.IsTrue(id.Matches(new PlayerActionCandidate { Map = "Gameplay", Name = "Point", Id = "b1f3c5a2-0d44-4c1f-9a10-7e8c1f0a2002" }));
            Assert.IsTrue(PlayerActionSelector.Parse("gameplay/point").Matches(new PlayerActionCandidate { Map = "Gameplay", Name = "Point" }), "case-insensitive, as FindAction");
            Assert.IsFalse(s.Matches(new PlayerActionCandidate { Map = "UI", Name = "Point" }));
        }

        // ─── Selection ─────────────────────────────────────────────────

        private static PlayerActionCandidate Candidate(string map, string name, bool enabled = true, string asset = null, string assetId = null, string id = null) =>
            new PlayerActionCandidate { Map = map, Name = name, Enabled = enabled, Asset = asset, AssetInstanceId = assetId, Id = id };

        private static bool Resolve(IList<PlayerActionCandidate> all, string asset, out List<PlayerActionMatch> chosen, out Dictionary<string, object> error, params string[] selectors) =>
            PlayerActionSelection.TryResolve(selectors.Select(PlayerActionSelector.Parse).ToList(), all, asset, new Dictionary<string, object>(), out chosen, out error);

        [Test]
        public void Selection_UnknownName_IsActionNotFound_WithSimilarNames()
        {
            var all = new[] { Candidate("Gameplay", "Point"), Candidate("Gameplay", "Click"), Candidate("UI", "Navigate") };
            Assert.IsFalse(Resolve(all, null, out _, out var error, "Gameplay/Pointt"));
            Assert.AreEqual("ACTION_NOT_FOUND", error["code"]);
            Assert.AreEqual("Gameplay/Pointt", error["selector"]);
            var similar = List(error["similar"]);
            Assert.AreEqual("Gameplay/Point", similar[0], "the name it contains first");
            CollectionAssert.Contains(similar, "Gameplay/Click", "then the rest of its map");
            CollectionAssert.DoesNotContain(similar, "UI/Navigate");
            Assert.IsTrue(error.ContainsKey("searched"));

            Assert.IsFalse(Resolve(all, null, out _, out error, "Jump"));
            CollectionAssert.AreEquivalent(new[] { "Gameplay/Point", "Gameplay/Click", "UI/Navigate" }, List(error["enabledActions"]), "nothing similar: the enabled actions instead");
        }

        [Test]
        public void Selection_SeveralEnabledMatches_AreAmbiguous_NeverAPick()
        {
            var all = new[] { Candidate("Gameplay", "Point"), Candidate("UI", "Point", asset: "DefaultInputActions", assetId: "11") };
            Assert.IsFalse(Resolve(all, null, out var chosen, out var error, "Point"));
            Assert.IsEmpty(chosen);
            Assert.AreEqual("AMBIGUOUS_ACTION", error["code"]);
            CollectionAssert.AreEquivalent(new[] { "Gameplay/Point", "UI/Point" }, List(error["candidates"]).Select(c => Dict(c)["action"]));
            StringAssert.Contains("2 of them enabled", (string)error["error"]);

            Assert.IsTrue(Resolve(all, null, out chosen, out _, "UI/Point", "Gameplay/Point"));
            Assert.AreEqual(new[] { "UI/Point", "Gameplay/Point" }, chosen.Select(m => m.Candidate.Key).ToArray(), "in the order asked");
        }

        [Test]
        public void Selection_TakesTheOnlyEnabledMatch_AndReportsTheDisabledCopies()
        {
            // The game's map built in code (enabled) and a loaded legacy asset with the same names (never enabled).
            var live = Candidate("Gameplay", "Point");
            var legacy = Candidate("Gameplay", "Point", enabled: false, asset: "SpaceGamePlayerControls", assetId: "4242");
            var all = new[] { legacy, live };
            Assert.IsTrue(Resolve(all, null, out var chosen, out _, "Gameplay/Point"));
            Assert.AreSame(live, chosen[0].Candidate);
            Assert.AreEqual(new[] { legacy }, chosen[0].AlsoMatched.ToArray());

            Assert.IsTrue(Resolve(all, "spacegameplayercontrols", out chosen, out _, "Gameplay/Point"), "asset by name, case-insensitive");
            Assert.AreSame(legacy, chosen[0].Candidate);
            Assert.IsEmpty(chosen[0].AlsoMatched);
            Assert.IsTrue(Resolve(all, "4242", out chosen, out _, "Gameplay/Point"), "asset by instance id");
            Assert.AreSame(legacy, chosen[0].Candidate);

            Assert.IsFalse(Resolve(all, "OtherControls", out _, out var error, "Gameplay/Point"));
            Assert.AreEqual("ACTION_NOT_FOUND", error["code"]);
            Assert.AreEqual(2, List(error["outsideAsset"]).Count, "the matches the asset filter left out");
        }

        [Test]
        public void Selection_OnlyADisabledLoadedAssetCopy_IsTakenWithANote()
        {
            // The game's map built in code is disabled for a moment (a rebind): only the legacy asset's copy is found.
            var legacy = Candidate("Gameplay", "Point", enabled: false, asset: "SpaceGamePlayerControls", assetId: "4242");
            legacy.Sources.Add("loadedAsset");
            Assert.IsTrue(Resolve(new[] { legacy }, null, out var chosen, out _, "Gameplay/Point"));
            Assert.AreSame(legacy, chosen[0].Candidate);
            StringAssert.Contains("found only while it is enabled", chosen[0].Note);

            var live = Candidate("Gameplay", "Point");
            live.Sources.Add("enabled");
            Assert.IsTrue(Resolve(new[] { live }, null, out chosen, out _, "Gameplay/Point"));
            Assert.IsNull(chosen[0].Note);
            var projectWide = Candidate("Gameplay", "Point", enabled: false, asset: "InputSystem_Actions", assetId: "7");
            projectWide.Sources.Add("projectWide");
            projectWide.Sources.Add("loadedAsset");
            Assert.IsTrue(Resolve(new[] { projectWide }, null, out chosen, out _, "Gameplay/Point"));
            Assert.IsNull(chosen[0].Note, "a disabled project-wide action is the one game code reads");
        }

        [Test]
        public void Selection_TwoDisabledCopies_AreAmbiguous_UntilAnAssetIdPicksOne()
        {
            const string id = "b1f3c5a2-0d44-4c1f-9a10-7e8c1f0a2002";
            // A PlayerInput clones its asset for a second player: same names, same ids, another instance.
            var first = Candidate("Gameplay", "Click", enabled: false, asset: "Controls", assetId: "201", id: id);
            var clone = Candidate("Gameplay", "Click", enabled: false, asset: "Controls(Clone)", assetId: "202", id: id);
            var all = new[] { first, clone };
            Assert.IsFalse(Resolve(all, null, out _, out var error, id));
            Assert.AreEqual("AMBIGUOUS_ACTION", error["code"]);
            StringAssert.Contains("none of them enabled", (string)error["error"]);
            Assert.IsTrue(Resolve(all, "202", out var chosen, out _, id));
            Assert.AreSame(clone, chosen[0].Candidate);
        }

        // ─── Values ────────────────────────────────────────────────────

        [Test]
        public void Values_AreTypedJson()
        {
            var v = Dict(PlayerActionValue.ToJson(new Vector2(0.123456f, -2f)));
            Assert.AreEqual(0.1235, (double)v["x"], 1e-9, "4 decimals");
            Assert.AreEqual(-2.0, (double)v["y"], 1e-9);
            Assert.AreEqual(1.0, (double)PlayerActionValue.ToJson(1f), 1e-9);
            Assert.AreEqual(true, PlayerActionValue.ToJson(true));
            Assert.AreEqual(3, PlayerActionValue.ToJson(3));
            Assert.IsNull(PlayerActionValue.ToJson(null), "no control drives the action");
            Assert.AreEqual("NaN", PlayerActionValue.ToJson(float.NaN));
            Assert.AreEqual(3, Dict(PlayerActionValue.ToJson(new Vector3(1, 2, 3))).Count);
        }

        // ─── Projections ───────────────────────────────────────────────

        private void Register(string name, Func<object> projection) => _registrations.Add(PlayerDiagnostics.Register(name, projection));

        [Test]
        public void Projections_ReturnTheGameValue_AndReportFailuresPerProjection()
        {
            Register("mcp-test.capture", () => new { eligible = true, heldSeconds = 0.25f });
            Register("mcp-test.broken", () => throw new InvalidOperationException("sampler not ready"));
            var read = PlayerDiagnostics.Read(new[] { "mcp-test.capture", "MCP-TEST.BROKEN", "mcp-test.missing" }, PlayerDiagnostics.SnapshotBytes, withStack: true);

            var capture = Dict(Dict(read["mcp-test.capture"])["value"]);
            Assert.AreEqual(true, capture["eligible"]);
            Assert.AreEqual(0.25, Convert.ToDouble(capture["heldSeconds"]), 1e-6);

            var broken = Dict(read["MCP-TEST.BROKEN"]);
            Assert.AreEqual("PROJECTION_FAILED", broken["code"], "names match case-insensitively; the throw stays in its own entry");
            StringAssert.Contains("sampler not ready", (string)broken["error"]);
            Assert.AreEqual(typeof(InvalidOperationException).FullName, broken["exceptionType"]);

            var missing = Dict(read["mcp-test.missing"]);
            Assert.AreEqual("PROJECTION_NOT_REGISTERED", missing["code"]);
            CollectionAssert.Contains(List(missing["registered"]), "mcp-test.capture");
        }

        [Test]
        public void Projections_AreBounded_AndAreNeverAwaited()
        {
            Register("mcp-test.big", () => Enumerable.Range(0, 5000).ToList());
            Register("mcp-test.async", () => Task.FromResult<object>(1));
            var read = PlayerDiagnostics.Read(new[] { "mcp-test.big", "mcp-test.async" }, PlayerDiagnostics.ObservedBytes, withStack: false);
            var big = Dict(read["mcp-test.big"]);
            Assert.Greater(Convert.ToInt32(big["truncated"]), 0);
            Assert.Less(MiniJSON.Serialize(big).Length, 4 * PlayerDiagnostics.ObservedBytes, "capped near ObservedBytes");
            Assert.AreEqual("PROJECTION_ASYNC", Dict(read["mcp-test.async"])["code"]);
        }

        [Test]
        public void Projections_AHandleNeverRemovesANewerRegistration_AndNamesAreChecked()
        {
            var first = PlayerDiagnostics.Register("mcp-test.p", () => 1);
            _registrations.Add(first);
            Register("mcp-test.p", () => 2);
            first.Dispose();
            Assert.AreEqual(2L, Convert.ToInt64(Dict(PlayerDiagnostics.Read(new[] { "mcp-test.p" }, PlayerDiagnostics.SnapshotBytes, false)["mcp-test.p"])["value"]));
            CollectionAssert.Contains(PlayerDiagnostics.Names, "mcp-test.p");
            Assert.IsTrue(PlayerDiagnostics.Unregister("mcp-test.p"));
            Assert.IsFalse(PlayerDiagnostics.Unregister("mcp-test.p"));

            Assert.Throws<ArgumentException>(() => PlayerDiagnostics.Register("not a name!", () => 1));
            Assert.Throws<ArgumentException>(() => PlayerDiagnostics.Register(new string('x', PlayerDiagnostics.MaxNameLength + 1), () => 1));
            Assert.Throws<ArgumentNullException>(() => PlayerDiagnostics.Register("mcp-test.null", null));
        }

        // ─── The command ───────────────────────────────────────────────

        [Test]
        public void Run_UnknownAction_IsActionNotFound_OrNotSupportedWithoutTheInputSystem()
        {
            var r = Dict(PlayerActionDiagnostics.Run(new Dictionary<string, object>
            {
                { "actions", "McpDiagNoSuchMap/NoSuchAction" }, { "devices", false }, { "ui", false }
            }));
            if (!PlayerActionDiagnostics.Available)
            {
                Assert.AreEqual("NOT_SUPPORTED", r["code"]);
                return;
            }
            Assert.AreEqual("ACTION_NOT_FOUND", r["code"]);
            Assert.AreEqual("McpDiagNoSuchMap/NoSuchAction", r["selector"]);
            Assert.IsTrue(Dict(r["searched"]).ContainsKey("enabledActions"));
        }

        [Test]
        public void Run_ProjectionsAlone_AreReadWithTheFrameClock()
        {
            if (!PlayerActionDiagnostics.Available) Assert.Ignore("No Input System package in this project.");
            Register("mcp-test.capture", () => new { eligible = false });
            var r = Dict(PlayerActionDiagnostics.Run(new Dictionary<string, object> { { "projections", "mcp-test.capture" }, { "devices", false }, { "ui", false } }));
            Assert.AreEqual(true, r["ok"]);
            Assert.IsEmpty(List(r["actions"]));
            Assert.AreEqual(false, Dict(Dict(Dict(r["projections"])["mcp-test.capture"])["value"])["eligible"]);
            var at = Dict(r["readAt"]);
            foreach (var key in new[] { "frame", "unscaledTime", "inputTime", "inputUpdateCount" }) Assert.IsTrue(at.ContainsKey(key), key);
            Assert.IsFalse(r.ContainsKey("devices"));
            Assert.IsFalse(r.ContainsKey("ui"));
        }

        [Test]
        public void AsCaptureTelemetry_OneRead_ObserveFramesIsRefusedBeforeAnythingIsRead()
        {
            if (!PlayerActionDiagnostics.Available) Assert.Ignore("No Input System package in this project.");
            var reads = 0;
            Register("mcp-test.count", () => ++reads);
            var view = new PlayerCommandView { Name = "player_input_actions", ReadOnly = true, Builtin = true, Handler = PlayerActionDiagnostics.Run };
            PlayerCommandView Lookup(string n) => n == view.Name ? view : null;
            Dictionary<string, object> Telemetry(Dictionary<string, object> prms) =>
                TelemetrySpec.Parse(new Dictionary<string, object> { { "command", "player_input_actions" }, { "params", prms } }, Lookup).Sample();

            var once = Telemetry(new Dictionary<string, object> { { "projections", "mcp-test.count" }, { "devices", false }, { "ui", false } });
            Assert.IsFalse(once.ContainsKey("telemetryError"), once.ContainsKey("telemetryError") ? MiniJSON.Serialize(once["telemetryError"]) : null);
            Assert.AreEqual(1, reads);

            // As telemetry no call awaits it: an observer started there would keep reading the game's projections.
            var observe = Telemetry(new Dictionary<string, object> { { "projections", "mcp-test.count" }, { "observeFrames", 30.0 }, { "devices", false }, { "ui", false } });
            var error = Dict(observe["telemetryError"]);
            Assert.AreEqual("INVALID_ARGS", error["code"]);
            StringAssert.Contains("observeFrames", (string)error["error"]);
            Assert.AreEqual(1, reads, "refused before anything was read");
        }

        [Test]
        public void Observe_InItsOwnCall_StopsWhenTheCallsTimeoutRunsOut()
        {
            if (!PlayerActionDiagnostics.Available) Assert.Ignore("No Input System package in this project.");
            Register("mcp-test.capture", () => new { eligible = true });
            var args = new Dictionary<string, object>
            {
                { "projections", "mcp-test.capture" }, { "observeFrames", 5.0 }, { "devices", false }, { "ui", false },
                // What the bridge adds for a built-in: 1.5 s leaves less than the 2 s kept for the reply.
                { PlayerArgs.TimeoutKey, 1500 }
            };
            var reply = Task.Run(() => PlayerBridge.RunCommandAsync("7", PlayerActionDiagnostics.Run, false, args, 1500, System.Threading.CancellationToken.None, normalize: false));
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (!reply.IsCompleted && DateTime.UtcNow < deadline)
            {
                PlayerBridge.DrainMainThreadQueue();
                System.Threading.Thread.Sleep(5);
            }
            Assert.IsTrue(reply.IsCompleted, "the reply was produced");
            var result = Dict(Dict(MiniJSON.Deserialize(reply.Result))["result"]);
            Assert.AreEqual(true, result["ok"]);
            var observed = Dict(result["observed"]);
            Assert.AreEqual(5L, Convert.ToInt64(observed["requested"]));
            Assert.IsEmpty(List(observed["frames"]));
            Assert.AreEqual("timeout", observed["truncated"]);
            StringAssert.Contains("timeoutMs", (string)observed["hint"]);
        }

#if UNITY_MCP_HAS_INPUTSYSTEM
        // ─── Real actions (Input System) ───────────────────────────────

        // Edit mode runs editor input updates only, in which actions never react: InputSystem.Update() runs a
        // player update while this flag is on (TearDown switches it off again; it is never saved).
        private const string PlayerUpdatesInEditMode = "RUN_PLAYER_UPDATES_IN_EDIT_MODE";
        private bool _playerUpdates;
        private readonly List<InputDevice> _devices = new List<InputDevice>();
        private readonly List<InputActionAsset> _assets = new List<InputActionAsset>();

        private void PlayerUpdates()
        {
#if !ENABLE_INPUT_SYSTEM
            Assert.Ignore("Active Input Handling excludes the Input System package (Player Settings > Active Input Handling: Both or Input System Package), so its devices never update.");
#endif
            InputSystem.settings.SetInternalFeatureFlag(PlayerUpdatesInEditMode, true);
            _playerUpdates = true;
        }

        private T Device<T>(string name) where T : InputDevice
        {
            var device = InputSystem.AddDevice<T>(name);
            _devices.Add(device);
            return device;
        }

        /// <summary>Point (Value, &lt;Pointer&gt;/position) and Click (Button, &lt;Mouse&gt;/leftButton), as a typical project binds them.</summary>
        private InputActionAsset Controls(string assetName, string mapName, bool enable, params InputDevice[] devices)
        {
            var asset = ScriptableObject.CreateInstance<InputActionAsset>();
            asset.name = assetName;
            var map = asset.AddActionMap(mapName);
            map.AddAction("Point", InputActionType.Value, "<Pointer>/position", expectedControlLayout: "Vector2");
            map.AddAction("Click", InputActionType.Button, "<Mouse>/leftButton");
            // Only the test's devices: the editor's own mouse, wherever it is, must not drive these actions.
            asset.devices = new UnityEngine.InputSystem.Utilities.ReadOnlyArray<InputDevice>(devices);
            if (enable) asset.Enable();
            _assets.Add(asset);
            return asset;
        }

        private static void MoveMouse(Mouse mouse, Vector2 position, bool left = false)
        {
            InputSystem.QueueStateEvent(mouse, new MouseState { position = position }.WithButton(MouseButton.Left, left));
            InputSystem.Update();
        }

        private void TearDownInput()
        {
            foreach (var asset in _assets)
            {
                asset.Disable();
                UnityEngine.Object.DestroyImmediate(asset);
            }
            _assets.Clear();
            foreach (var device in _devices)
                if (device.added) InputSystem.RemoveDevice(device);
            _devices.Clear();
            if (_playerUpdates) InputSystem.settings.SetInternalFeatureFlag(PlayerUpdatesInEditMode, false);
            _playerUpdates = false;
        }

        private static Dictionary<string, object> Run(Dictionary<string, object> args)
        {
            if (!args.ContainsKey("ui")) args["ui"] = false;
            var r = Dict(PlayerActionDiagnostics.Run(args));
            Assert.IsFalse(r.ContainsKey("error"), r.ContainsKey("error") ? (string)r["error"] : null);
            return r;
        }

        private static Dictionary<string, object> Read(string action) => Run(new Dictionary<string, object> { { "actions", action } });

        private static Dictionary<string, object> First(Dictionary<string, object> result) => Dict(List(result["actions"])[0]);

        private static Dictionary<string, object> RawPointer(Dictionary<string, object> result, string name) =>
            List(Dict(result["devices"])["pointers"]).Cast<Dictionary<string, object>>().Single(p => (string)p["name"] == name);

        private static void AssertDrivenBy(Dictionary<string, object> action, string device, double x, double y, bool virtualDevice = false)
        {
            Assert.IsNotNull(action["activeControl"], $"Point is driven (expected {device})");
            var control = Dict(action["activeControl"]);
            Assert.AreEqual($"/{device}/position", control["path"]);
            Assert.AreEqual(device, Dict(control["device"])["name"]);
            Assert.AreEqual(virtualDevice, Dict(control["device"])["virtual"]);
            var value = Dict(action["value"]);
            Assert.AreEqual(x, Convert.ToDouble(value["x"]), 0.01);
            Assert.AreEqual(y, Convert.ToDouble(value["y"]), 0.01);
            Assert.AreEqual("Vector2", action["valueType"]);
        }

        [Test]
        public void Actions_ThePointAction_IsReadThroughEachPointerDevice_ApartFromTheDevices()
        {
            PlayerUpdates();
            var a = Device<Mouse>("McpDiagMouseA");
            var b = Device<Mouse>("McpDiagMouseB");
            var pen = Device<Pen>("McpDiagPen");
            Controls("McpDiagControls", "McpDiagGameplay", true, a, b, pen);

            // Each pointer lands farther from the bottom-left corner than the last: a larger actuation takes the action over.
            MoveMouse(a, new Vector2(100, 100));
            var point = First(Read("McpDiagGameplay/Point"));
            AssertDrivenBy(point, "McpDiagMouseA", 100, 100);
            Assert.AreEqual(true, point["wasPerformedThisFrame"]);
            Assert.AreEqual("Value", point["type"]);
            Assert.AreEqual("Vector2", point["expectedControlType"]);
            Assert.AreEqual(3, Convert.ToInt32(Dict(point["boundControls"])["count"]), "<Pointer>/position on all three test devices");
            CollectionAssert.AreEquivalent(new[] { "McpDiagMouseA", "McpDiagMouseB", "McpDiagPen" }, List(point["restrictedToDevices"]));
            StringAssert.Contains("3 pointer devices follows the most actuated control", (string)point["conflictResolution"], "the trap is named where it applies");
            StringAssert.Contains("PassThrough", (string)point["conflictResolution"]);
            Assert.IsFalse(First(Read("McpDiagGameplay/Click")).ContainsKey("conflictResolution"), "a Button action bound to one mouse");

            MoveMouse(b, new Vector2(300, 200));
            AssertDrivenBy(First(Read("McpDiagGameplay/Point")), "McpDiagMouseB", 300, 200);

            InputSystem.QueueStateEvent(pen, new PenState { position = new Vector2(500, 450) });
            InputSystem.Update();
            var result = Read("McpDiagGameplay/Point");
            AssertDrivenBy(First(result), "McpDiagPen", 500, 450);

            // devices is raw device state: mouse A still holds its own position, which the action no longer reads.
            var rawA = RawPointer(result, "McpDiagMouseA");
            Assert.AreEqual(100.0, Convert.ToDouble(Dict(rawA["position"])["x"]), 0.01);
            Assert.AreEqual("mouse", rawA["kind"]);
            Assert.AreEqual(false, rawA["virtual"]);
            Assert.AreEqual("pen", RawPointer(result, "McpDiagPen")["kind"]);

            // A smaller actuation from a control that does not drive the action is ignored (Input System conflict
            // resolution): the device moved, the action did not — what a device acknowledgement cannot show.
            MoveMouse(a, new Vector2(120, 110));
            result = Read("McpDiagGameplay/Point");
            point = First(result);
            AssertDrivenBy(point, "McpDiagPen", 500, 450);
            Assert.AreEqual(false, point["wasPerformedThisFrame"]);
            Assert.AreEqual(120.0, Convert.ToDouble(Dict(RawPointer(result, "McpDiagMouseA")["position"])["x"]), 0.01);
        }

        [Test]
        public void Actions_ClickEdges_FollowTheInputUpdate()
        {
            PlayerUpdates();
            var a = Device<Mouse>("McpDiagMouseA");
            var b = Device<Mouse>("McpDiagMouseB");
            Controls("McpDiagControls", "McpDiagGameplay", true, a, b);

            MoveMouse(b, new Vector2(40, 40), left: true);
            var click = First(Read("McpDiagGameplay/Click"));
            Assert.AreEqual(true, click["isPressed"]);
            Assert.AreEqual(true, click["wasPressedThisFrame"]);
            Assert.AreEqual(true, click["wasPerformedThisFrame"]);
            Assert.AreEqual("Performed", click["phase"]);
            Assert.AreEqual(1.0, Convert.ToDouble(click["value"]), 1e-6);
            Assert.AreEqual("/McpDiagMouseB/leftButton", Dict(click["activeControl"])["path"]);

            InputSystem.Update(); // the next update brings nothing: still held, no edge
            click = First(Read("McpDiagGameplay/Click"));
            Assert.AreEqual(true, click["isPressed"]);
            Assert.AreEqual(false, click["wasPressedThisFrame"]);
            Assert.AreEqual(false, click["wasPerformedThisFrame"]);

            MoveMouse(b, new Vector2(40, 40), left: false);
            click = First(Read("McpDiagGameplay/Click"));
            Assert.AreEqual(false, click["isPressed"]);
            Assert.AreEqual(true, click["wasReleasedThisFrame"]);
            Assert.AreNotEqual("Performed", click["phase"]);
            Assert.IsNull(click["value"], "no control drives a released button (ReadValue<float>() returns the default)");
        }

        [Test]
        public void Actions_AnEventThatChangesNothing_UpdatesTheDevice_WithoutAnActionEdge()
        {
            PlayerUpdates();
            var a = Device<Mouse>("McpDiagMouseA");
            var b = Device<Mouse>("McpDiagMouseB");
            Controls("McpDiagControls", "McpDiagGameplay", true, a, b);
            MoveMouse(a, new Vector2(100, 100));
            MoveMouse(b, new Vector2(300, 200));
            var before = Read("McpDiagGameplay/Point");

            // Both again with exactly the state they hold: the events are processed, but no control changes.
            InputSystem.QueueStateEvent(b, new MouseState { position = new Vector2(300, 200) });
            InputSystem.QueueStateEvent(a, new MouseState { position = new Vector2(100, 100) });
            InputSystem.Update();
            var result = Read("McpDiagGameplay/Point");
            var point = First(result);
            Assert.AreEqual(false, point["wasPerformedThisFrame"], "no state change, no performed edge");
            // A driven Value action goes back to Started after each Performed change (the default interaction).
            Assert.AreEqual("Started", point["phase"], "still driven");
            AssertDrivenBy(point, "McpDiagMouseB", 300, 200);
            foreach (var name in new[] { "McpDiagMouseA", "McpDiagMouseB" })
                Assert.Greater(Convert.ToDouble(RawPointer(result, name)["lastEventTime"]), Convert.ToDouble(RawPointer(before, name)["lastEventTime"]), $"{name} received the event");
            // A mouse handles its own state events (IInputStateCallbackReceiver), so even an unchanged one makes it current:
            // Mouse.current names the device that spoke last, not the one driving the action.
            Assert.AreEqual("McpDiagMouseA", Dict(Dict(result["devices"])["current"])["mouse"], "the last mouse event makes its device current, changed or not");
        }

        [Test]
        public void Actions_SameNames_TakeTheEnabledAction_OrAreAmbiguous()
        {
            var a = Device<Mouse>("McpDiagMouseA");
            Controls("McpDiagControls", "McpDiagGameplay", true, a);
            // A loaded asset with the same names that nothing enabled (like a legacy authored asset next to a map built in code).
            Controls("McpDiagLegacyControls", "McpDiagGameplay", false, a);

            var point = First(Read("McpDiagGameplay/Point"));
            Assert.AreEqual("McpDiagControls", point["asset"]);
            Assert.AreEqual(true, point["enabled"]);
            CollectionAssert.Contains(List(point["sources"]), "enabled");
            var also = Dict(List(point["alsoMatched"]).Single());
            Assert.AreEqual("McpDiagLegacyControls", also["asset"]);
            Assert.AreEqual(false, also["enabled"]);

            var legacy = First(Run(new Dictionary<string, object> { { "actions", "McpDiagGameplay/Point" }, { "asset", "McpDiagLegacyControls" }, { "devices", false } }));
            Assert.AreEqual(false, legacy["enabled"]);
            Assert.AreEqual("Disabled", legacy["phase"]);
            Assert.IsNull(legacy["activeControl"]);
            Assert.IsFalse(legacy.ContainsKey("boundControls"), "a disabled action's bindings are not resolved by a read");

            Controls("McpDiagUiControls", "McpDiagUi", true, a);
            var ambiguous = Dict(PlayerActionDiagnostics.Run(new Dictionary<string, object> { { "actions", "Point" }, { "devices", false }, { "ui", false } }));
            Assert.AreEqual("AMBIGUOUS_ACTION", ambiguous["code"]);
            var keys = List(ambiguous["candidates"]).Select(c => (string)Dict(c)["action"]).ToList();
            CollectionAssert.Contains(keys, "McpDiagGameplay/Point");
            CollectionAssert.Contains(keys, "McpDiagUi/Point");

            var unknown = Dict(PlayerActionDiagnostics.Run(new Dictionary<string, object> { { "actions", "McpDiagGameplay/Pointt" }, { "ui", false } }));
            Assert.AreEqual("ACTION_NOT_FOUND", unknown["code"]);
            CollectionAssert.Contains(List(unknown["similar"]), "McpDiagGameplay/Point");
        }

        [Test]
        public void Actions_Snapshot_CarriesTheInputClock_TheFreshUiProbe_AndProjections()
        {
            var a = Device<Mouse>("McpDiagMouseA");
            Controls("McpDiagControls", "McpDiagGameplay", true, a);
            Register("mcp-test.capture", () => new { eligible = false });
            var r = Run(new Dictionary<string, object>
            {
                { "actions", new List<object> { "McpDiagGameplay/Point", "McpDiagGameplay/Click" } },
                { "projections", "mcp-test.capture" },
                { "ui", true }
            });
            Assert.AreEqual(true, r["ok"]);
            Assert.AreEqual(new[] { "McpDiagGameplay/Point", "McpDiagGameplay/Click" }, List(r["actions"]).Select(x => Dict(x)["selector"]).ToArray());
            Assert.IsTrue(Dict(r["input"]).ContainsKey("updateMode"));
            Assert.IsTrue(Dict(r["readAt"]).ContainsKey("inputUpdateCount"));
            var ui = Dict(r["ui"]);
            Assert.IsTrue(ui.ContainsKey("cachedPointerOverGameObject"), "the EventSystem's cached answer, apart from the fresh hit test");
            Assert.IsTrue(ui.ContainsKey("pointer"));
            Assert.AreEqual(false, Dict(Dict(Dict(r["projections"])["mcp-test.capture"])["value"])["eligible"]);
        }

        /// <summary>Flags a test device as reported by the platform (exclusive:true disables only those); false where the flag is kept elsewhere.</summary>
        private static bool MarkNative(InputDevice device, bool native = true)
        {
            var field = typeof(InputDevice).GetField("m_DeviceFlags", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            if (field == null || !field.FieldType.IsEnum || !Enum.GetNames(field.FieldType).Contains("Native")) return false;
            var flag = Convert.ToInt32(Enum.Parse(field.FieldType, "Native"));
            var flags = Convert.ToInt32(field.GetValue(device));
            field.SetValue(device, Enum.ToObject(field.FieldType, native ? flags | flag : flags & ~flag));
            return device.native == native;
        }

        [Test]
        public void Exclusive_HandsPointToTheVirtualPointer_AndTheReEnabledMouseLeavesNoStaleAction()
        {
            PlayerUpdates();
            var physical = Device<Mouse>("McpDiagPhysicalMouse");
            if (!MarkNative(physical)) Assert.Ignore("InputDevice keeps its native flag elsewhere in this Input System version.");
            // player_input's own virtual mouse, which it finds by name.
            var mouse = Device<Mouse>("UnityMCPMouse");
            var asset = Controls("McpDiagControls", "McpDiagGameplay", true, physical, mouse);
            try
            {
                // The trap: the physical mouse sits farther from the bottom-left corner, so it drives Point.
                MoveMouse(physical, new Vector2(900, 50));
                MoveMouse(mouse, new Vector2(300, 400));
                AssertDrivenBy(First(Read("McpDiagGameplay/Point")), "McpDiagPhysicalMouse", 900, 50);

                // exclusive:true parks the virtual pointer where it already is: no move of its own to hand Point over. status
                // answers once the input update processed it.
                var r = RunFrames(new Dictionary<string, object> { { "action", "status" }, { "exclusive", true }, { "x", 300.0 }, { "y", 400.0 } });
                Assert.AreEqual(true, Dict(r["isolation"])["active"]);
                AssertDrivenBy(First(Read("McpDiagGameplay/Point")), "UnityMCPMouse", 300, 400, virtualDevice: true);
                Assert.IsFalse(physical.enabled, "the physical mouse is muted");
                Assert.AreEqual(Vector2.zero, physical.position.ReadValue(), "and reset, position included: a disabled device keeps its state");

                // Bindings re-resolve whenever a usable device comes or goes (the virtual keyboard joining, say), and every
                // enabled Value action then re-checks its controls: a muted mouse still holding its position would win back.
                asset.devices = new UnityEngine.InputSystem.Utilities.ReadOnlyArray<InputDevice>(new InputDevice[] { physical, mouse });
                InputSystem.Update();
                AssertDrivenBy(First(Read("McpDiagGameplay/Point")), "UnityMCPMouse", 300, 400, virtualDevice: true);

                // Nothing stale competes: a move nearer the bottom-left corner still drives Point.
                MoveMouse(mouse, new Vector2(100, 100));
                AssertDrivenBy(First(Read("McpDiagGameplay/Point")), "UnityMCPMouse", 100, 100, virtualDevice: true);

                // The session ends (release_all / idle release / quit): the virtual mouse goes, the physical one comes back
                // from its default state — no action left on its old position — and its next real event drives Point again.
                UnityMCP.Runtime.PlayerInput.EndSession();
                Assert.IsTrue(physical.enabled);
                InputSystem.Update();
                var released = First(Read("McpDiagGameplay/Point"));
                Assert.IsNull(released["activeControl"], "no stale action on the re-enabled mouse");
                MoveMouse(physical, new Vector2(500, 500));
                AssertDrivenBy(First(Read("McpDiagGameplay/Point")), "McpDiagPhysicalMouse", 500, 500);
            }
            finally
            {
                UnityMCP.Runtime.PlayerInput.EndSession();
                MarkNative(physical, false);
            }
        }

        /// <summary>Runs a player_input call's frames (edit mode advances none): an input update, then the frame waits it registered.</summary>
        private static Dictionary<string, object> RunFrames(Dictionary<string, object> args)
        {
            var call = UnityMCP.Runtime.PlayerInput.Run(args) as Task<object>;
            Assert.IsNotNull(call, $"{args["action"]} runs over frames");
            for (var i = 0; i < 100 && !call.IsCompleted; i++)
            {
                InputSystem.Update();
                PlayerBridge.CompleteFrameWaiters();
            }
            Assert.IsTrue(call.IsCompleted, $"{args["action"]} ended");
            return Dict(call.Result);
        }

        /// <summary>
        /// Starting exclusive resets the pointers: the physical one, which cancels the pass-through pointer actions it shares
        /// with the virtual mouse (UI/Point, UI/Click) and moves them to (0,0), and the virtual one (HandOver), which would end
        /// a press. With a virtual button held it is refused and nothing changes; released, it starts, and the UI's Point is
        /// back on the virtual pointer within the next input update.
        /// </summary>
        [Test]
        public void Exclusive_WhileAVirtualButtonIsHeld_IsRefusedBeforeAnyPointerIsReset()
        {
            PlayerUpdates();
            var physical = Device<Mouse>("McpDiagPhysicalMouse");
            if (!MarkNative(physical)) Assert.Ignore("InputDevice keeps its native flag elsewhere in this Input System version.");
            var mouse = Device<Mouse>("UnityMCPMouse");
            // The UI's own Point: PassThrough, so it follows whichever pointer changed last.
            var asset = ScriptableObject.CreateInstance<InputActionAsset>();
            asset.name = "McpDiagUiControls";
            var point = asset.AddActionMap("McpDiagUi").AddAction("Point", InputActionType.PassThrough, "<Pointer>/position", expectedControlLayout: "Vector2");
            asset.devices = new UnityEngine.InputSystem.Utilities.ReadOnlyArray<InputDevice>(new InputDevice[] { physical, mouse });
            var points = new List<Vector2>();
            point.performed += c => points.Add(c.ReadValue<Vector2>());
            asset.Enable();
            _assets.Add(asset);
            try
            {
                MoveMouse(physical, new Vector2(900, 50));
                var down = RunFrames(new Dictionary<string, object> { { "action", "mouse_down" }, { "x", 300.0 }, { "y", 400.0 }, { "allowOutside", true }, { "settleFrames", 0.0 } });
                Assert.AreEqual(true, down["ok"]);
                CollectionAssert.AreEqual(new object[] { "Left" }, List(Dict(down["held"])["mouseButtons"]));
                Assert.AreEqual(new Vector2(300, 400), points.Last(), "the UI's Point follows the virtual press");

                points.Clear();
                var r = Dict(UnityMCP.Runtime.PlayerInput.Run(new Dictionary<string, object> { { "action", "status" }, { "exclusive", true } }));
                Assert.AreEqual("INPUT_HELD", r.TryGetValue("code", out var code) ? code : null, "refused while the virtual button is held");
                Assert.AreEqual(false, r["ok"]);
                Assert.AreEqual(0, r["eventsQueued"]);
                Assert.AreEqual(false, Dict(r["isolation"])["active"], "exclusive did not start");
                CollectionAssert.AreEqual(new object[] { "Left" }, List(Dict(r["held"])["mouseButtons"]), "the press is untouched");
                StringAssert.Contains("mouse_up", (string)r["hint"]);
                InputSystem.Update();
                Assert.IsTrue(physical.enabled);
                Assert.AreEqual(new Vector2(900, 50), physical.position.ReadValue(), "the physical mouse was not reset");
                CollectionAssert.IsEmpty(points, "no pointer reset reached the UI's Point");
                Assert.IsTrue(mouse.leftButton.isPressed);
                Assert.AreEqual(new Vector2(300, 400), mouse.position.ReadValue());

                // Released, exclusive starts. The resets read (0,0) until the next input update, which brings the virtual
                // pointer's position back; status answers after it.
                Assert.AreEqual(true, RunFrames(new Dictionary<string, object> { { "action", "mouse_up" }, { "settleFrames", 0.0 } })["ok"]);
                points.Clear();
                var status = UnityMCP.Runtime.PlayerInput.Run(new Dictionary<string, object> { { "action", "status" }, { "exclusive", true } }) as Task<object>;
                Assert.IsNotNull(status, "it answers once the input update handed the pointer over");
                CollectionAssert.Contains(points, Vector2.zero, "the resets' default, until the next input update");
                InputSystem.Update();
                PlayerBridge.CompleteFrameWaiters();
                r = Dict(status.Result);
                Assert.AreEqual(true, Dict(r["isolation"])["active"]);
                Assert.AreEqual(new Vector2(300, 400), points.Last(), "the UI's Point is back on the virtual pointer");
                var virtualMouse = List(r["devices"]).Select(Dict).Single(d => (string)d["name"] == "UnityMCPMouse");
                Assert.AreEqual(300.0, Convert.ToDouble(Dict(virtualMouse["position"])["x"]), "the reply reads the virtual pointer where it was handed over");
                Assert.IsFalse(physical.enabled);
            }
            finally
            {
                PlayerBridge.CancelFrameWaiters();
                UnityMCP.Runtime.PlayerInput.EndSession();
                MarkNative(physical, false);
            }
        }

        /// <summary>
        /// A touchscreen is cleared like any pointer when exclusive mutes it, but a touch in progress ends Canceled first (its
        /// own reset), as EnhancedTouch and touch actions expect, instead of jumping straight to None.
        /// </summary>
        [Test]
        public void Exclusive_ATouchInProgress_EndsCanceled_BeforeTheTouchscreenIsCleared()
        {
            PlayerUpdates();
            var touch = Device<Touchscreen>("McpDiagTouchscreen");
            if (!MarkNative(touch)) Assert.Ignore("InputDevice keeps its native flag elsewhere in this Input System version.");
            InputSystem.QueueStateEvent(touch, new TouchState { touchId = 1, phase = UnityEngine.InputSystem.TouchPhase.Began, position = new Vector2(200, 300) });
            InputSystem.Update();
            Assert.IsTrue(touch.primaryTouch.isInProgress, "a finger is down");
            var phases = new List<UnityEngine.InputSystem.TouchPhase>();
            var monitor = InputState.AddChangeMonitor(touch.primaryTouch.phase, (control, time, eventPtr, index) => phases.Add(touch.primaryTouch.phase.ReadValue()));
            try
            {
                var r = RunFrames(new Dictionary<string, object> { { "action", "status" }, { "exclusive", true } });
                Assert.AreEqual(true, Dict(r["isolation"])["active"]);
                Assert.IsFalse(touch.enabled);
                CollectionAssert.AreEqual(new[] { UnityEngine.InputSystem.TouchPhase.Canceled, UnityEngine.InputSystem.TouchPhase.None }, phases, "canceled, then cleared");
                Assert.AreEqual(Vector2.zero, touch.position.ReadValue(), "position included");
            }
            finally
            {
                InputState.RemoveChangeMonitor(touch.primaryTouch.phase, monitor);
                UnityMCP.Runtime.PlayerInput.EndSession();
                MarkNative(touch, false);
            }
        }

        // ─── player_input's virtual devices join before anything is pressed ─

        /// <summary>
        /// An enabled map bound to the virtual devices by name: Click (Button), Move (WASD 2DVector, Value) and Point (Value,
        /// one physical-like mouse and the virtual one). Adding either virtual device re-resolves it.
        /// </summary>
        private InputActionMap VirtualControls(string physicalMouse = null)
        {
            var asset = ScriptableObject.CreateInstance<InputActionAsset>();
            asset.name = "McpDiagJoinControls";
            var map = asset.AddActionMap("McpDiagJoin");
            map.AddAction("Click", InputActionType.Button, "/UnityMCPMouse/leftButton");
            map.AddAction("Move", InputActionType.Value, expectedControlLayout: "Vector2").AddCompositeBinding("2DVector")
                .With("Up", "/UnityMCPKeyboard/w").With("Down", "/UnityMCPKeyboard/s").With("Left", "/UnityMCPKeyboard/a").With("Right", "/UnityMCPKeyboard/d");
            var point = map.AddAction("Point", InputActionType.Value, "/UnityMCPMouse/position", expectedControlLayout: "Vector2");
            if (physicalMouse != null) point.AddBinding($"/{physicalMouse}/position");
            asset.Enable();
            _assets.Add(asset);
            return map;
        }

        /// <summary>Runs player_input calls' frames: per frame an input update, then <paramref name="frame"/> (game code and later calls), then the frame waits.</summary>
        private static void Frames(int count, Action<int> frame)
        {
            for (var i = 1; i <= count; i++)
            {
                InputSystem.Update();
                frame(i);
                PlayerBridge.CompleteFrameWaiters();
            }
        }

        private static Task<object> Input(Dictionary<string, object> args)
        {
            var call = UnityMCP.Runtime.PlayerInput.Run(args) as Task<object>;
            Assert.IsNotNull(call, $"{args["action"]} runs: {MiniJSON.Serialize(UnityMCP.Runtime.PlayerInput.Run(new Dictionary<string, object> { { "action", "status" } }))}");
            return call;
        }

        /// <summary>
        /// The virtual keyboard and mouse join a session together, before anything is pressed. Adding a device makes every
        /// enabled action map that can use it re-resolve its bindings (InputActionState.OnDeviceChange), and an action in
        /// progress comes back in its phase but not pressed (RestoreActionStatesAfterReResolvingBindings keeps the phase,
        /// not the pressed flag): a keyboard joining in the middle of a click left the game's Click released, with no
        /// release edge, for the rest of the hold.
        /// </summary>
        [Test]
        public void VirtualDevices_AKeyCallInTheMiddleOfAClick_LeavesClickPressed()
        {
            PlayerUpdates();
            UnityMCP.Runtime.PlayerInput.EndSession();
            var click = VirtualControls().FindAction("Click");
            var joined = new List<string>();
            Action<InputDevice, InputDeviceChange> onChange = (device, change) =>
            {
                if (change != InputDeviceChange.Added && change != InputDeviceChange.Removed) return;
                var held = InputSystem.devices.OfType<Mouse>().Any(m => m.name == "UnityMCPMouse" && m.leftButton.isPressed);
                joined.Add($"{change} {device.name}{(held ? " while the button is held" : "")}");
            };
            InputSystem.onDeviceChange += onChange;
            try
            {
                var clickCall = Input(new Dictionary<string, object>
                {
                    { "action", "mouse_click" }, { "x", 300.0 }, { "y", 400.0 }, { "allowOutside", true }, { "holdFrames", 12.0 }, { "settleFrames", 0.0 }
                });
                Task<object> keyCall = null;
                var heldFrames = 0;
                Frames(30, frame =>
                {
                    if (frame == 5) keyCall = Input(new Dictionary<string, object> { { "action", "keys_set" }, { "keys", new List<object> { "d" } }, { "settleFrames", 0.0 } });
                    var mouse = InputSystem.devices.OfType<Mouse>().First(m => m.name == "UnityMCPMouse");
                    if (!mouse.leftButton.isPressed) return;
                    heldFrames++;
                    Assert.IsTrue(click.IsPressed(), $"frame {frame}: the virtual button is held, so Click reads pressed (phase {click.phase}); devices: {string.Join(", ", joined)}");
                });
                Assert.Greater(heldFrames, 5, "the click was held across the key call");
                Assert.IsFalse(joined.Any(j => j.EndsWith("while the button is held")), "no device joins or leaves while input is held: " + string.Join(", ", joined));
                Assert.IsTrue(clickCall.IsCompleted && keyCall.IsCompleted);
                Assert.AreEqual(true, Dict(clickCall.Result)["ok"], MiniJSON.Serialize(clickCall.Result));
                Assert.AreEqual(true, Dict(keyCall.Result)["ok"]);
            }
            finally
            {
                InputSystem.onDeviceChange -= onChange;
                PlayerBridge.CancelFrameWaiters();
                UnityMCP.Runtime.PlayerInput.EndSession();
            }
        }

        /// <summary>
        /// The other way round: W held by keys_set, then the session's first mouse call. A mouse joining then re-resolved the
        /// map, and the composite Move read (0,0) until the next input update's initial state check.
        /// </summary>
        [Test]
        public void VirtualDevices_AMouseCallWhileAKeyIsHeld_LeavesMoveSteady()
        {
            PlayerUpdates();
            UnityMCP.Runtime.PlayerInput.EndSession();
            var move = VirtualControls().FindAction("Move");
            try
            {
                var keys = Input(new Dictionary<string, object> { { "action", "keys_set" }, { "keys", new List<object> { "w" } }, { "settleFrames", 0.0 } });
                Frames(3, _ => { });
                Assert.AreEqual(true, Dict(keys.Result)["ok"]);
                Assert.AreEqual(Vector2.up, move.ReadValue<Vector2>());

                Task<object> mouseCall = null;
                Frames(6, frame =>
                {
                    if (frame == 2) mouseCall = Input(new Dictionary<string, object> { { "action", "mouse_move" }, { "x", 300.0 }, { "y", 400.0 }, { "settleFrames", 0.0 } });
                    Assert.AreEqual(Vector2.up, move.ReadValue<Vector2>(), $"frame {frame}: W is held all along (phase {move.phase})");
                });
                Assert.AreEqual(true, Dict(mouseCall.Result)["ok"]);
            }
            finally
            {
                PlayerBridge.CancelFrameWaiters();
                UnityMCP.Runtime.PlayerInput.EndSession();
            }
        }

        /// <summary>
        /// A keyboard-only session still adds the virtual mouse up front, but a device is current only from its first event:
        /// Mouse.current, Pointer.current and a Point action stay on the mouse the game had.
        /// </summary>
        [Test]
        public void VirtualDevices_AKeyboardOnlySession_LeavesTheGamesMouseCurrent()
        {
            PlayerUpdates();
            UnityMCP.Runtime.PlayerInput.EndSession();
            var physical = Device<Mouse>("McpDiagPhysicalMouse");
            var point = VirtualControls("McpDiagPhysicalMouse").FindAction("Point");
            try
            {
                MoveMouse(physical, new Vector2(900, 50));
                Assert.AreSame(physical, Mouse.current);
                Assert.AreEqual(new Vector2(900, 50), point.ReadValue<Vector2>());

                var keys = Input(new Dictionary<string, object> { { "action", "keys_set" }, { "keys", new List<object> { "d" } }, { "settleFrames", 0.0 } });
                Frames(3, _ =>
                {
                    Assert.AreSame(physical, Mouse.current, "the virtual mouse is not current before it sends anything");
                    Assert.AreSame(physical, Pointer.current);
                    Assert.AreEqual(new Vector2(900, 50), point.ReadValue<Vector2>(), "Point stays on the game's mouse");
                });
                var r = Dict(keys.Result);
                Assert.AreEqual(true, r["ok"]);
                Assert.IsTrue(InputSystem.devices.Any(d => d.name == "UnityMCPMouse"), "the session's devices joined together, before anything was pressed");
                Assert.AreEqual("McpDiagPhysicalMouse", Dict(r["ownership"])["mouse"]);
                Assert.AreEqual("UnityMCPKeyboard", Dict(r["ownership"])["keyboard"], "the virtual keyboard is current from its own event");
            }
            finally
            {
                PlayerBridge.CancelFrameWaiters();
                UnityMCP.Runtime.PlayerInput.EndSession();
            }
        }

        /// <summary>
        /// Something else making the game's actions re-resolve their bindings in the middle of a timed hold (a device the game
        /// adds, say) leaves an action in progress Performed but not pressed: the per-frame watch reports it as
        /// INPUT_OVERRIDDEN (cause bindingsReResolved), though the device still reads the key.
        /// </summary>
        [Test]
        public void KeyPress_BindingsReResolvedInTheMiddleOfTheHold_StopsAsOverridden()
        {
            PlayerUpdates();
            UnityMCP.Runtime.PlayerInput.EndSession();
            var map = VirtualControls();
            map.asset.Disable();
            var up = map.AddAction("Up", InputActionType.Button, "/UnityMCPKeyboard/w");
            // A gamepad the game adds later (not a keyboard: that would also take Keyboard.current).
            map.AddAction("Jump", InputActionType.Button, "/McpDiagLateGamepad/buttonSouth");
            map.asset.Enable();
            try
            {
                var call = Input(new Dictionary<string, object> { { "action", "key_press" }, { "key", "w" }, { "holdFrames", 60.0 }, { "settleFrames", 0.0 } });
                var lostWhileHeld = false;
                var frames = 0;
                for (frames = 1; frames <= 100 && !call.IsCompleted; frames++)
                {
                    InputSystem.Update();
                    if (frames == 5)
                    {
                        Assert.IsTrue(up.IsPressed());
                        Device<Gamepad>("McpDiagLateGamepad");
                        var kb = InputSystem.devices.OfType<Keyboard>().First(k => k.name == "UnityMCPKeyboard");
                        lostWhileHeld = kb.wKey.isPressed && !up.IsPressed() && up.phase == InputActionPhase.Performed;
                    }
                    PlayerBridge.CompleteFrameWaiters();
                }
                Assert.IsTrue(lostWhileHeld, "the Input System's own behavior: W still reads pressed, Up stays Performed but not pressed");
                var r = Dict(call.Result);
                Assert.AreEqual(false, r["ok"]);
                Assert.AreEqual("INPUT_OVERRIDDEN", r["code"]);
                Assert.Less(frames, 20, "stopped there, not after the requested 60 frames");
                var overridden = Dict(r["overridden"]);
                Assert.AreEqual("bindingsReResolved", overridden["cause"]);
                CollectionAssert.AreEqual(new object[] { "W" }, List(overridden["readback"]), "the device itself still holds W");
                StringAssert.Contains("re-resolved", (string)r["error"]);
                Assert.AreEqual(true, Dict(List(r["presses"]).Single())["overridden"]);
            }
            finally
            {
                PlayerBridge.CancelFrameWaiters();
                UnityMCP.Runtime.PlayerInput.EndSession();
            }
        }

        /// <summary>Runs <paramref name="call"/>'s frames; at frame 5 a gamepad named <paramref name="gamepad"/> joins (game code, or one plugged in).</summary>
        private Dictionary<string, object> WithGamepadJoining(Task<object> call, string gamepad, Action atJoin = null)
        {
            for (var frame = 1; frame <= 100 && !call.IsCompleted; frame++)
            {
                InputSystem.Update();
                if (frame == 5)
                {
                    Device<Gamepad>(gamepad);
                    atJoin?.Invoke();
                }
                PlayerBridge.CompleteFrameWaiters();
            }
            Assert.IsTrue(call.IsCompleted, "the call ended");
            return Dict(call.Result);
        }

        /// <summary>
        /// The re-resolve a timed hold reports can be another asset's: a gamepad joining re-resolves only the actions that
        /// can use it, and the held key's own action keeps its press. player_input reads no game action, so the error says
        /// the actions MAY have lost the input. keys_set keeps its step's keys held after the stop, and setting them again
        /// would send no new press: its hint says to release them first.
        /// </summary>
        [Test]
        public void BindingsReResolved_MayConcernOtherActions_AndKeysSetIsToldToReleaseFirst()
        {
            PlayerUpdates();
            UnityMCP.Runtime.PlayerInput.EndSession();
            var map = VirtualControls();
            map.asset.Disable();
            var up = map.AddAction("Up", InputActionType.Button, "/UnityMCPKeyboard/w");
            map.asset.Enable();
            // Another asset, bound to gamepads only (a separate UI or menu asset, say).
            var other = ScriptableObject.CreateInstance<InputActionAsset>();
            other.name = "McpDiagGamepadControls";
            other.AddActionMap("McpDiagGamepad").AddAction("Jump", InputActionType.Button, "<Gamepad>/buttonSouth");
            other.Enable();
            _assets.Add(other);
            try
            {
                var upKept = false;
                var r = WithGamepadJoining(Input(new Dictionary<string, object> { { "action", "key_press" }, { "key", "w" }, { "holdFrames", 60.0 }, { "settleFrames", 0.0 } }),
                    "McpDiagLateGamepad", () => upKept = up.IsPressed() && up.phase == InputActionPhase.Performed);
                Assert.IsTrue(upKept, "only the gamepad asset re-resolved: Up keeps its press");
                Assert.AreEqual("INPUT_OVERRIDDEN", r["code"]);
                Assert.AreEqual("bindingsReResolved", Dict(r["overridden"])["cause"]);
                StringAssert.Contains("possibly in actions not bound to this input", (string)r["error"]);
                StringAssert.DoesNotContain("keeps its phase", (string)r["error"], "a bindings change cancels it instead");
                StringAssert.Contains("player_input_actions", (string)r["hint"]);

                // keys_set: the step's W stays held after the stop; the same set again would press nothing.
                r = WithGamepadJoining(Input(new Dictionary<string, object>
                {
                    { "action", "keys_set" }, { "steps", new List<object> { new Dictionary<string, object> { { "keys", new List<object> { "w" } }, { "holdFrames", 60.0 } } } }, { "settleFrames", 0.0 }
                }), "McpDiagLateGamepad2");
                Assert.AreEqual("INPUT_OVERRIDDEN", r["code"]);
                CollectionAssert.AreEqual(new object[] { "W" }, List(Dict(r["held"])["keys"]));
                StringAssert.Contains("keys_set {keys:[]}", (string)r["hint"]);
            }
            finally
            {
                PlayerBridge.CancelFrameWaiters();
                UnityMCP.Runtime.PlayerInput.EndSession();
            }
        }

        /// <summary>
        /// Every session now has a virtual mouse, and removing it at the session's end makes the Input System set another
        /// mouse current — Pointer.current included. A keyboard-only session leaves .current where it was, also once it
        /// ended: a pen that was Pointer.current stays it.
        /// </summary>
        [Test]
        public void VirtualDevices_AKeyboardOnlySession_LeavesThePenCurrent_AlsoAfterItEnds()
        {
            PlayerUpdates();
            UnityMCP.Runtime.PlayerInput.EndSession();
            var physical = Device<Mouse>("McpDiagPhysicalMouse");
            var pen = Device<Pen>("McpDiagPen");
            physical.MakeCurrent();
            pen.MakeCurrent();
            Assert.AreSame(pen, Pointer.current);
            try
            {
                var keys = Input(new Dictionary<string, object> { { "action", "keys_set" }, { "keys", new List<object> { "d" } }, { "settleFrames", 0.0 } });
                Frames(3, _ => { });
                Assert.AreEqual(true, Dict(keys.Result)["ok"]);
                Assert.AreSame(pen, Pointer.current, "during the session");
                var release = Input(new Dictionary<string, object> { { "action", "release_all" } });
                Frames(2, _ => { });
                Assert.IsTrue(release.IsCompleted);
                Assert.AreEqual(2, Convert.ToInt32(Dict(release.Result)["devicesRemoved"]), "both virtual devices removed");
                Assert.AreSame(pen, Pointer.current, "the virtual mouse's removal left Pointer.current alone");
                Assert.AreSame(physical, Mouse.current);

                // Keeping the devices: release_all sends nothing to the idle virtual mouse (a mouse event, changed or not,
                // would make it current, and it would stay so).
                keys = Input(new Dictionary<string, object> { { "action", "keys_set" }, { "keys", new List<object> { "d" } }, { "settleFrames", 0.0 } });
                Frames(3, _ => { });
                release = Input(new Dictionary<string, object> { { "action", "release_all" }, { "removeDevices", false } });
                Frames(2, _ => { });
                Assert.IsTrue(release.IsCompleted);
                Assert.IsTrue(InputSystem.devices.Any(d => d.name == "UnityMCPMouse"), "the devices stay");
                Assert.AreSame(physical, Mouse.current, "the idle virtual mouse got no release event");
                Assert.AreSame(pen, Pointer.current);
                Assert.IsFalse(InputSystem.devices.OfType<Keyboard>().Single(k => k.name == "UnityMCPKeyboard").dKey.isPressed, "D released");
            }
            finally
            {
                PlayerBridge.CancelFrameWaiters();
                UnityMCP.Runtime.PlayerInput.EndSession();
            }
        }

        [Test]
        public void Observe_EachSample_CarriesItsInputUpdate()
        {
            PlayerUpdates();
            var a = Device<Mouse>("McpDiagMouseA");
            Controls("McpDiagControls", "McpDiagGameplay", true, a);
            var all = PlayerActionDiagnostics.Collect(out var searched);
            Assert.IsTrue(PlayerActionSelection.TryResolve(new[] { PlayerActionSelector.Parse("McpDiagGameplay/Click") }, all, null, searched, out var chosen, out _));

            MoveMouse(a, new Vector2(10, 10), left: true);
            var pressed = PlayerActionDiagnostics.Sample(chosen, new string[0]);
            InputSystem.Update();
            var held = PlayerActionDiagnostics.Sample(chosen, new string[0]);

            Assert.Greater(Convert.ToInt64(held["inputUpdateCount"]), Convert.ToInt64(pressed["inputUpdateCount"]));
            var p = Dict(List(pressed["actions"])[0]);
            Assert.AreEqual("McpDiagGameplay/Click", p["selector"]);
            Assert.AreEqual(true, p["wasPressedThisFrame"]);
            Assert.AreEqual("/McpDiagMouseA/leftButton", p["activeControl"], "a sample carries the control path only");
            var h = Dict(List(held["actions"])[0]);
            Assert.AreEqual(true, h["isPressed"]);
            Assert.AreEqual(false, h["wasPressedThisFrame"]);
            Assert.AreEqual("McpDiagMouseA", Dict(pressed["currentPointer"])["device"], "the pointer that changed became current");
        }
#endif
    }
}

#endif
