using System;
using UnityEngine;
using UnityEngine.UIElements;
using UnityMCP.ScreenFlows;
using UnityMCP.Missions;

[RequireComponent(typeof(FerryGame))]
public sealed class FerryUI : MonoBehaviour
{
    [Tooltip("Keep the reading size between sessions on this device.")]
    public bool persistReadingSize = true;
    FerryGame game;
    ScreenNavigator nav;
    UIDocument document;
    PanelSettings panel;
    VisualElement surface;
    ScreenFocus focus;
    Rect safe;
    Vector2Int size;
    bool largeText;
    bool ready;
    bool wasTraveling;
    bool navigatedDuringTravel;
    const string NewCrewWatch = "For another crossing, relaunch the captain and issue a fresh invite to each guest.";
    int confirmSave;
    FerryGame.CrewHud crewHud;
    double nextCrewRefresh;
    int copiedInvite = -1;

    void Start() { ready = true; Attach(); }
    void OnEnable() { if (ready) Attach(); }
    void OnDisable()
    {
        if (game)
        {
            game.Changed -= GameChanged;
            game.Performed -= GamePerformed;
            if (nav != null && nav.Current.id != "hud" && nav.Current.id != "ending") game.Paused = false;
        }
        if (nav != null) nav.Changed -= PageChanged;
        focus?.Dispose();
        if (document) Destroy(document.gameObject);
        if (panel) Destroy(panel);
        surface = null;
    }

    void Attach()
    {
        game = GetComponent<FerryGame>();
        nav = new ScreenNavigator(JsonUtility.FromJson<FlowLayout>(Resources.Load<TextAsset>("FerryFlow").text));
        panel = Instantiate(Resources.Load<PanelSettings>("FerryPanel"));
        var child = new GameObject("Ferry interface");
        child.SetActive(false);
        child.transform.SetParent(transform, false);
        document = child.AddComponent<UIDocument>();
        document.panelSettings = panel;
        child.SetActive(true);
        var root = document.rootVisualElement;
        root.pickingMode = PickingMode.Ignore;
        surface = new VisualElement { name = "ferry-interface", pickingMode = PickingMode.Ignore };
        surface.AddToClassList("ferry");
        surface.styleSheets.Add(Resources.Load<StyleSheet>("FerryStyle"));
        root.Add(surface);
        // Register before ScreenFocus, which consumes directional events on this root.
        surface.RegisterCallback<NavigationMoveEvent>(_ => NoteNavigation(), TrickleDown.TrickleDown);
        surface.RegisterCallback<PointerDownEvent>(_ => NoteNavigation(), TrickleDown.TrickleDown);
        surface.RegisterCallback<KeyDownEvent>(evt => { if (evt.keyCode == KeyCode.Tab) NoteNavigation(); }, TrickleDown.TrickleDown);
        focus = new ScreenFocus(surface, nav, Back);
        nav.Changed += PageChanged;
        game.Changed += GameChanged;
        game.Performed += GamePerformed;
        largeText = persistReadingSize && !game.IsolatedProfile && PlayerPrefs.GetInt("asterion.ferry.largeText", 0) != 0;
        crewHud = game.ReadCrewHud();
        UpdateLayout();
        GameChanged();
    }

    void Update()
    {
        if (surface == null) return;
        if (safe != Screen.safeArea || size.x != Screen.width || size.y != Screen.height) UpdateLayout();
        if (!game.CrewMode || Time.unscaledTimeAsDouble < nextCrewRefresh) return;
        nextCrewRefresh = Time.unscaledTimeAsDouble + .2;
        var current = game.ReadCrewHud();
        if (current.Equals(crewHud)) return;
        crewHud = current;
        if (nav.Current.id == "hud") Draw();
    }

    void UpdateLayout()
    {
        safe = Screen.safeArea;
        size = new Vector2Int(Screen.width, Screen.height);
        ScreenFocus.SafeArea(surface, safe, size.x, size.y);
        surface.EnableInClassList("compact", safe.width < safe.height * 1.15f);
    }

    void Back()
    {
        if (confirmSave != 0) { confirmSave = 0; Draw(); return; }
        if (!nav.Back() && nav.Current.id == "hud") nav.Navigate("pause");
    }

    void PageChanged()
    {
        NoteNavigation();
        confirmSave = 0;
        // A crew menu belongs to this seat. The captain must keep servicing remote orders.
        game.Paused = !game.CrewMode && nav.Current.id != "hud" && nav.Current.id != "ending";
        if (nav.Current.id == "hud" && game.runner.Session.Won) { nav.Reset("ending"); return; }
        Draw();
    }

    void GamePerformed(string action)
    {
        if (game.CrewMode && action == "restore") return;
        if (action == "restart" || action == "restore")
            nav.Reset(game.runner.Session.Won ? "ending" : "hud");
    }

    void GameChanged()
    {
        if (!game.runner || !game.runner.definition) { Draw(); return; }
        bool arrived = wasTraveling && !game.Busy;
        if (!wasTraveling && game.Busy) navigatedDuringTravel = false;
        wasTraveling = game.Busy;
        if (arrived && !navigatedDuringTravel && nav.Current.id == "hud")
        {
            var actions = game.Actions;
            if (actions.Length > 0 && (!game.CrewMode || game.ReadCrewHud().CanOrder))
                nav.RememberFocus("mission-" + actions[0]);
        }
        if (game.runner.Session.Won && nav.Current.id == "hud") nav.Reset("ending");
        else Draw();
    }

    void NoteNavigation()
    {
        if (game.Busy) navigatedDuringTravel = true;
    }

    static VisualElement Box(string style)
    {
        var box = new VisualElement();
        box.AddToClassList(style);
        return box;
    }

    static void Text(VisualElement parent, string text, string style)
    {
        var label = new Label(text);
        label.AddToClassList(style);
        parent.Add(label);
    }

    void Draw()
    {
        if (surface == null) return;
        focus.Begin();
        surface.Clear();
        surface.EnableInClassList("large", largeText);
        var top = Box("topbar");
        surface.Add(top);
        var mast = Box("mast");
        top.Add(mast);
        Text(mast, "ASTERION  /  HARBOR", "eyebrow");
        var session = game.runner && game.runner.definition ? game.runner.Session : null;
        Text(mast, session == null ? "The Last Ferry" : session["location"] == "pier" ? "South Pier" : "The Headland", "place");
        if (session == null) { Text(mast, "Preparing crossing…", "status"); return; }
        var page = nav.Current;
        var actions = page.id == "hud" ? game.Actions : Array.Empty<string>();
        bool stranded = page.id == "hud" && !session.Won && actions.Length == 0;
        if (page.id == "hud")
        {
            var links = Box("top-actions"); top.Add(links);
            foreach (var control in page.controls) Control(links, control);
        }
        var panelBox = Box("panel");
        if (page.id != "hud") panelBox.AddToClassList("menu");
        surface.Add(panelBox);
        var scroll = new ScrollView(ScrollViewMode.Vertical) { name = "content-" + page.id };
        scroll.horizontalScrollerVisibility = ScrollerVisibility.Hidden;
        panelBox.Add(scroll);
        if (page.id == "hud")
        {
            int limit = game.runner.definition.rules.deadline;
            string watch = session.Tick.ToString("00") + (limit > 0 ? " / " + limit : "");
            Text(scroll, "THE LAST FERRY    /    WATCH " + watch, "eyebrow");
            Text(scroll, stranded ? "The watch has ended" : Objective(session), "title");
            Text(scroll, Status(session), "status");
            if (stranded) Text(scroll, game.CrewMode ? "The tide has turned. " + NewCrewWatch :
                "The tide has turned. Start a new watch or return to an earlier berth.", "body");
            var choices = Box("choices");
            scroll.Add(choices);
            if (game.CrewMode) crewHud = game.ReadCrewHud();
            if (stranded && !game.CrewMode)
            {
                AddButton(choices, "restart-crossing", "Restart crossing", game.Restart, !game.Busy, true);
                AddButton(choices, "load-berth", "Load berth", () => nav.Navigate("slots"),
                    !game.Busy && (game.HasSave(1) || game.HasSave(2) || game.HasSave(3)));
            }
            foreach (string actionId in actions)
                AddButton(choices, "mission-" + actionId, session.Label(actionId), () => game.Choose(actionId), !game.Busy && (!game.CrewMode || crewHud.CanOrder), choices.childCount == 0);
            if (game.CrewMode && !stranded) CrewControls(scroll);
        }
        else
        {
            Text(scroll, "THE LAST FERRY", "eyebrow");
            Text(scroll, page.title, "title");
            if (page.id == "map") Chart(scroll, session);
            if (page.id == "slots") Slots(scroll);
            if (page.id == "ending") Text(scroll, "The beacon held. The last ferry is home after " + session.Tick + " ticks on the " + Route(session) + ".", "body");
            if (game.CrewMode && page.id == "ending") Text(scroll, NewCrewWatch, "body");
            if (game.Busy && !game.CrewMode && (page.id == "pause" || page.id == "slots"))
                Text(scroll, "Resume the crossing and wait until you arrive to save or load a berth.", "body");
            if (page.id == "settings") Text(scroll, "Choose a reading size for mission text and controls.", "body");
            foreach (var control in page.controls)
            {
                if (game.CrewMode && (control.to == "slots" || control.command == "restart")) continue;
                Control(scroll, control);
            }
            if (game.CrewMode && page.id == "ending")
            {
                AddButton(scroll, "map", "Harbor chart", () => nav.Navigate("map"));
                AddButton(scroll, "settings", "Settings", () => nav.Navigate("settings"));
            }
        }
        if (!stranded && !string.IsNullOrWhiteSpace(game.Message) && (page.id == "hud" || page.id == "slots")) Text(scroll, game.Message, "status");
        string preferred = actions.Length > 0 ? "mission-" + actions[0] : stranded && !game.CrewMode ? "restart-crossing" : null;
        focus.Restore(preferred);
    }

    void CrewControls(VisualElement parent)
    {
        var group = Box("crew");
        parent.Add(group);
        var crew = crewHud;
        if (!crew.Ready)
        {
            Text(group, crew.Count == 0 ? crew.Notice ?? "Crew unavailable." : "Waiting for the captain…", "status");
            return;
        }
        string station = crew.HostPort > 0 ? "Captain · UDP " + crew.HostPort : "Your seat " + crew.Seat;
        Text(group, station + "    ·    At the controls: seat " + crew.Controller, "status");
        if (crew.Pending) Text(group, "Waiting for the captain to acknowledge your order.", "body");
        else if (!string.IsNullOrWhiteSpace(crew.Notice)) Text(group, crew.Notice, "body");
        var buttons = Box("choices");
        group.Add(buttons);
        for (int i = 0; i < crew.Count; i++)
        {
            int seat = i;
            if ((crew.PassMask & (1 << seat)) != 0)
                AddButton(buttons, "crew-pass-" + seat, "Pass cell to seat " + seat, () =>
                {
                    game.CrewPass(seat);
                    Draw();
                }, crew.CanOrder && !game.Busy);
            if ((crew.InviteMask & (1 << seat)) != 0)
                AddButton(buttons, "crew-invite-" + seat, copiedInvite == seat ? "Invite copied · seat " + seat : "Copy invite · seat " + seat, () =>
                {
                    if (game.CopyCrewInvite(seat)) copiedInvite = seat;
                    Draw();
                });
        }
    }

    static string Objective(MissionSession s)
    {
        if (s["battery"] == "store") return "Find the power cell";
        if (s["battery"] == "crane") return "Recover the cell";
        if (s["battery"] == "beacon") return "Signal the ferry";
        return s["location"] == "headland" ? "Light the beacon" : "Reach the lighthouse";
    }

    static string Status(MissionSession s)
    {
        string battery = s["battery"] == "pack" ? "aboard" : s["battery"] == "store" ? "in stores" : "at the " + s["battery"];
        return "Cell " + battery + "    ·    Gangway " + s["gangway"];
    }

    static string Route(MissionSession s) => s["path"] == "cliff" ? "cliff path" : s["path"] == "dock" ? "dock crossing" : "harbor approach";

    void Control(VisualElement parent, FlowControl c)
    {
        string label = c.command == "text_size" ? c.label + "   ·   " + (largeText ? "Large" : "Standard") : c.label;
        AddButton(parent, c.id, label, () =>
        {
            if (!string.IsNullOrEmpty(c.to)) nav.Navigate(c.to);
            else if (c.command == "back") Back();
            else if (c.command == "restart") game.Restart();
            else if (c.command == "text_size")
            {
                largeText = !largeText;
                if (persistReadingSize && !game.IsolatedProfile)
                {
                    PlayerPrefs.SetInt("asterion.ferry.largeText", largeText ? 1 : 0);
                    PlayerPrefs.Save();
                }
                Draw();
            }
        });
    }

    void AddButton(VisualElement parent, string id, string label, Action click, bool enabled = true, bool primary = false)
    {
        var button = focus.Button(id, label, click, enabled);
        button.AddToClassList("command");
        if (primary) button.AddToClassList("primary");
        parent.Add(button);
    }

    void Slots(VisualElement parent)
    {
        bool allowSave = game.runner.Session.Won || game.Actions.Length > 0;
        for (int i = 1; i <= 3; i++)
        {
            int slot = i;
            var row = Box("slot"); parent.Add(row);
            bool exists = game.HasSave(slot);
            Text(row, "Berth " + slot.ToString("00") + "    ·    " + (exists ? "Entry recorded" : "Empty"), "body");
            var buttons = Box("slot-actions"); row.Add(buttons);
            if (allowSave)
                AddButton(buttons, "save-" + slot, confirmSave == slot ? "Confirm overwrite" : "Save", () =>
                {
                    if (exists && confirmSave != slot) { confirmSave = slot; Draw(); return; }
                    confirmSave = 0;
                    game.Save(slot);
                    Draw();
                }, !game.Busy);
            AddButton(buttons, "load-" + slot, "Load", () => game.Load(slot), exists && !game.Busy);
        }
    }

    static void Chart(VisualElement parent, MissionSession session)
    {
        var chart = Box("chart");
        bool headland = session["location"] == "headland";
        chart.generateVisualContent += ctx =>
        {
            var p = ctx.painter2D;
            float w = chart.contentRect.width, h = chart.contentRect.height;
            Vector2 Point(float x, float y) => new Vector2(w * x, h * y);
            void Line(Color color, float weight, params Vector2[] path)
            {
                p.strokeColor = color; p.lineWidth = weight; p.BeginPath(); p.MoveTo(path[0]);
                for (int i = 1; i < path.Length; i++) p.LineTo(path[i]);
                p.Stroke();
            }
            Color copper = new Color(.86f,.65f,.45f), sea = new Color(.55f,.81f,.75f);
            for (int i = 1; i < 10; i++) Line(new Color(.2f,.34f,.38f), 1, Point(i*.1f, 0), Point(i*.1f, 1));
            Line(copper, 3, Point(.12f,.72f), Point(.33f,.36f), Point(.57f,.24f), Point(.84f,.3f));
            Line(sea, 3, Point(.12f,.72f), Point(.53f,.76f), Point(.84f,.3f));
            Vector2 at = headland ? Point(.84f,.3f) : Point(.12f,.72f);
            p.fillColor = Color.white; p.BeginPath(); p.Arc(at, 6, 0, 360); p.Fill();
        };
        parent.Add(chart);
        Text(parent, "South Pier  →  Headland", "body");
        Text(parent, "Copper  ·  cliff trail     Sea glass  ·  dock crossing", "status");
        Text(parent, "Position: " + (headland ? "Headland" : "South Pier") + "    ·    Gangway " + session["gangway"], "body");
    }
}

// The HUD reads a small view of the local transport without serializing mission saves.
public sealed partial class FerryGame
{
    internal struct CrewHud
    {
        internal int Seat, Controller, Count, PassMask, InviteMask, HostPort;
        internal bool Ready, Pending;
        internal string Notice;
        internal bool CanOrder => Ready && !Pending && Seat == Controller;
    }

    internal CrewHud ReadCrewHud()
    {
        if (crew == null) return new CrewHud { Notice = crewError };
        var hud = new CrewHud {
            Seat = crew.LocalSeat, Controller = crewController, Count = crew.Count, Pending = crewPending != null,
            HostPort = crew.Host ? crew.Port : 0,
            Ready = crewRevision >= 0 && (crew.Host || CrewTime - crewLastState < 5), Notice = crewNotice
        };
        if (hud.Seat == hud.Controller && runner.Session["battery"] == "pack")
            hud.PassMask = Online() & ~(1 << hud.Seat);
        if (crew.Host)
            for (int i = 1; i < crew.Count; i++)
                if (crew.Peers[i].Instance == null) hud.InviteMask |= 1 << i;
        return hud;
    }
}
