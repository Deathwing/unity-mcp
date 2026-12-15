#if FERRY_STANDALONE_QA && UNITY_STANDALONE_WIN && !UNITY_EDITOR
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.UIElements;
using UnityMCP.Missions;

public sealed class FerryStandaloneQA : MonoBehaviour
{
    [Serializable] sealed class EvidenceStep
    {
        public string name, path, battery, location;
        public int tick;
        public long sequence, elapsedMs;
    }
    [Serializable] sealed class Evidence
    {
        public string format = "ferry-standalone-ui-v1";
        public string route, phase, outcome, error, unity, graphics, gpu, checkpointSha256, rulesFingerprint;
        public bool batch, debugBuild, observedTravelBusy, won;
        public List<EvidenceStep> steps = new List<EvidenceStep>();
    }

    static string root, route, phase;
    public static string IsolatedBerthDirectory => root != null
        ? Path.Combine(root, route, "berths")
        : throw new InvalidOperationException("QA workspace initialization failed.");
    static string ReceiptPath(string part) => Path.Combine(root, route, part + ".json");

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
    static void Boot()
    {
        try
        {
            string scratch = Environment.GetEnvironmentVariable("FERRY_QA_WORKSPACE");
            if (string.IsNullOrEmpty(scratch) || !Regex.IsMatch(scratch, @"\A[A-Za-z]:[\\/]") || scratch.StartsWith(@"\\"))
                throw new InvalidOperationException();
            var dir = new DirectoryInfo(scratch);
            if (!Regex.IsMatch(dir.Name, @"\Aferry-watch-[a-f0-9]{32}\z")) throw new InvalidOperationException();
            for (var d = dir; d != null; d = d.Parent)
                if ((d.Attributes & FileAttributes.ReparsePoint) != 0) throw new InvalidOperationException();
            string marker = Path.Combine(dir.FullName, "ferry-qa.marker");
            if (!OrdinaryFile(marker) || File.ReadAllText(marker).Trim() != "ferry-standalone-qa-v1")
                throw new InvalidOperationException();
            string mode = Environment.GetEnvironmentVariable("FERRY_QA_CASE") ?? "";
            if (!Regex.IsMatch(mode, @"\A(dock|cliff)-(save|resume)\z")) throw new InvalidOperationException();
            route = mode.Split('-')[0];
            phase = mode.Split('-')[1];
            string sub = Path.Combine(dir.FullName, route);
            if (phase == "save")
            {
                if (Directory.Exists(sub)) throw new InvalidOperationException();
                Directory.CreateDirectory(sub);
            }
            else
            {
                if (!Directory.Exists(sub) || (File.GetAttributes(sub) & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidOperationException();
                string berths = Path.Combine(sub, "berths");
                if (!Directory.Exists(berths) || (File.GetAttributes(berths) & FileAttributes.ReparsePoint) != 0 ||
                    !OrdinaryFile(Path.Combine(berths, "berth-1.json")) || !OrdinaryFile(Path.Combine(sub, "save.json")) ||
                    File.Exists(Path.Combine(sub, "resume.json"))) throw new InvalidOperationException();
            }
            root = dir.FullName;
            var go = new GameObject("Standalone UI verification");
            DontDestroyOnLoad(go);
            go.AddComponent<FerryStandaloneQA>();
        }
        catch
        {
            UnityEngine.Debug.LogError("QA refused workspace or phase.");
            Application.Quit(2);
        }
    }

    static bool OrdinaryFile(string path) => File.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0;
    readonly Stopwatch clock = Stopwatch.StartNew();
    readonly Stack<IEnumerator> stack = new Stack<IEnumerator>();
    readonly Evidence report = new Evidence();
    FerryGame game;
    VisualElement ui;
    bool finished;
    string stage = "startup";

    void Start()
    {
        Application.runInBackground = true;
        report.route = route;
        report.phase = phase;
        report.batch = Application.isBatchMode;
        report.debugBuild = UnityEngine.Debug.isDebugBuild;
        report.unity = Application.unityVersion;
        report.graphics = SystemInfo.graphicsDeviceType.ToString();
        report.gpu = SystemInfo.graphicsDeviceName;
        stack.Push(Drive());
    }

    // Step nested coroutines explicitly so every assertion produces a receipt and exit code.
    void Update()
    {
        if (finished || stack.Count == 0) return;
        try
        {
            Require(clock.Elapsed.TotalSeconds < 60, "phase timeout");
            var frame = stack.Peek();
            if (frame.MoveNext())
            {
                if (frame.Current is IEnumerator child) stack.Push(child);
            }
            else
            {
                stack.Pop();
                if (stack.Count == 0) Finish(true, null);
            }
        }
        catch (Exception e) { Finish(false, stage + " / " + (e is CheckFailure ? e.Message : e.GetType().Name)); }
    }

    sealed class CheckFailure : Exception { public CheckFailure(string reason) : base(reason) {} }
    static void Require(bool ok, string reason) { if (!ok) throw new CheckFailure(reason); }
    static string Digest(string file)
    {
        using (var h = SHA256.Create())
        using (var stream = File.OpenRead(file))
            return BitConverter.ToString(h.ComputeHash(stream)).Replace("-", "").ToLowerInvariant();
    }
    void Finish(bool pass, string error)
    {
        finished = true;
        report.outcome = pass ? "passed" : "failed";
        report.error = error;
        try
        {
            report.won = game && game.runner && game.runner.Session.Won;
            using (var f = new FileStream(ReceiptPath(phase), FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var w = new StreamWriter(f, new UTF8Encoding(false))) w.Write(JsonUtility.ToJson(report, true));
        }
        catch { pass = false; }
        Application.Quit(pass ? 0 : 1);
    }
    void Record(string name)
    {
        var s = game.runner.Session;
        report.steps.Add(new EvidenceStep { name = name, tick = s.Tick, sequence = s.Sequence,
            battery = s["battery"], path = s["path"], location = s["location"], elapsedMs = clock.ElapsedMilliseconds });
    }
    IEnumerator Submit(string id)
    {
        stage = id;
        Button b;
        while ((b = ui.Q<Button>(id)) == null || !b.enabledInHierarchy || b.panel == null || b.worldBound.width <= 0) yield return null;
        b.Focus();
        using (var e = NavigationSubmitEvent.GetPooled())
        {
            e.target = b;
            b.SendEvent(e);
        }
        Record("submit " + id);
        yield return null;
    }
    IEnumerator Drive()
    {
        Require(report.batch && !report.debugBuild && SystemInfo.graphicsDeviceType != GraphicsDeviceType.Null, "requires graphical batch non-development build");
        while (!(game = UnityEngine.Object.FindAnyObjectByType<FerryGame>())) yield return null;
        Require(!game.CrewMode, "solo mode required");
        while (ui == null)
        {
            var doc = game.GetComponentInChildren<UIDocument>();
            ui = doc ? doc.rootVisualElement.Q("ferry-interface") : null;
            yield return null;
        }
        var s = game.runner.Session;
        report.rulesFingerprint = s.Fingerprint;
        Require(s.Tick == 0 && s.Sequence == 0 && s["battery"] == "store" && !s.Won, "expected fresh mission");
        Record("fresh launch");
        string berth = Path.Combine(IsolatedBerthDirectory, "berth-1.json");
        if (phase == "save")
        {
            Require(!File.Exists(berth), "slot already occupied");
            yield return Submit("mission-pick_up");
            if (route == "dock")
            {
                yield return Submit("mission-install_crane");
                yield return Submit("mission-remove_crane");
            }
            yield return Submit("mission-walk_" + route);
            Require(game.Busy, "travel animation did not start");
            report.observedTravelBusy = true;
            stage = "arrival";
            while (game.Busy) yield return null;
            Record("arrival");
            CheckCheckpoint(s);
            yield return Submit("pause");
            yield return Submit("slots");
            yield return Submit("save-1");
            Require(OrdinaryFile(berth), "missing checkpoint");
            var saved = game.runner.definition.Open();
            saved.Restore(File.ReadAllText(berth));
            Require(saved.Save() == s.Save(), "disk snapshot differs");
            report.checkpointSha256 = Digest(berth);
            Record("disk checkpoint verified");
        }
        else
        {
            var first = JsonUtility.FromJson<Evidence>(File.ReadAllText(ReceiptPath("save")));
            report.checkpointSha256 = Digest(berth);
            Require(first != null && first.route == route && first.phase == "save" && first.outcome == "passed" &&
                first.rulesFingerprint == s.Fingerprint && first.checkpointSha256 == report.checkpointSha256, "checkpoint chain mismatch");
            yield return Submit("pause");
            yield return Submit("slots");
            yield return Submit("load-1");
            CheckCheckpoint(s);
            Require(s.Save() == File.ReadAllText(berth), "resume differs from persisted snapshot");
            Record("persisted crossing restored");
            yield return Submit("mission-install_beacon");
            yield return Submit("mission-signal_ferry");
            stage = "safe harbor";
            while (ui.Q("content-ending") == null) yield return null;
            Require(s.Won && s["ferry"] == "home" && s["path"] == route && s.Tick == (route == "dock" ? 7 : 6) &&
                ui.Query<Label>().ToList().Any(l => l.text == "Safe harbor"), "ending mismatch");
            Record("Safe harbor");
        }
    }
    static void CheckCheckpoint(MissionSession s)
    {
        Require(!s.Won && s["battery"] == "pack" && s["location"] == "headland" && s["path"] == route &&
            s.Tick == (route == "dock" ? 5 : 4) && s.Sequence == (route == "dock" ? 4 : 2), "checkpoint state mismatch");
    }
}
#endif
