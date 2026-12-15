using System;
using System.Collections.Generic;
using UnityEngine;
#if ENABLE_INPUT_SYSTEM
using UnityEngine.InputSystem;
#endif

public sealed class IslandExpedition : MonoBehaviour
{
    public static readonly string[] Names = { "amber", "jade", "frost" };
    public static readonly Vector3 CameraOffset = new Vector3(0,8,-14);
    public Transform traveler, portal;
    public Camera lens;
    public GameObject bridge;
    public Transform[] crystals, birds, falls;

    static readonly Vector2 West = new Vector2(-23,-11.6f);
    static readonly Vector2 East = new Vector2(-10.2f,-6.27f);
    readonly Queue<Vector2> route = new Queue<Vector2>();
    readonly HashSet<string> collected = new HashSet<string>();
    Vector3 spawn;
    Vector3[] birdOrigins;
    bool won, blocked, bridgeBroken;
    static Vector2 Flat(Vector3 value) => new Vector2(value.x,value.z);
    void Awake()
    {
        if (Debug.isDebugBuild && !Application.isEditor) Application.runInBackground = true;
        spawn = traveler.position;
        birdOrigins = Array.ConvertAll(birds, bird => bird.position);
        bool missingDeck = !bridge.activeSelf;
        ResetTrip();
        if (missingDeck) SetBridge(true);
    }

    public void ResetTrip()
    {
        route.Clear(); collected.Clear();
        won = blocked = bridgeBroken = false;
        bridge.SetActive(true);
        foreach (var crystal in crystals) crystal.gameObject.SetActive(true);
        traveler.position = spawn;
        Step(Flat(spawn));
        lens.transform.position = traveler.position + CameraOffset;
    }

    public void SetBridge(bool broken)
    {
        bridgeBroken = broken;
        blocked = false;
        bridge.SetActive(!broken);
    }

    public void WalkTo(string target)
    {
        int index = Array.IndexOf(Names,target);
        if (index < 0 && target != "portal") throw new ArgumentException("Expected amber, jade, frost or portal");
        Vector2 goal = Flat(index < 0 ? portal.position : crystals[index].position);
        Vector2 position = Flat(traveler.position);
        route.Clear();
        blocked = false;
        // Guide the surveyor along the deck when changing islands.
        bool headingWest = goal.x < West.x + 1;
        if (headingWest && position.x > West.x + 1) {
            if (position.x >= East.x) route.Enqueue(East);
            route.Enqueue(West);
        }
        else if (!headingWest && position.x < East.x) {
            if (position.x <= West.x) route.Enqueue(West);
            route.Enqueue(East);
        }
        route.Enqueue(goal);
    }

    public void Guide()
    {
        if (won || route.Count>0) return;
        WalkTo(Array.Find(Names, name=>!collected.Contains(name)) ?? "portal");
    }

    public Dictionary<string,object> State() => new Dictionary<string,object>{
        {"collected",collected.Count},{"collectedTargets",Array.FindAll(Names,collected.Contains)},
        {"moving",route.Count>0},{"won",won},{"blocked",blocked},{"bridgeBroken",bridgeBroken},
        {"position",new[]{traveler.position.x,traveler.position.y,traveler.position.z}}
    };

    bool Step(Vector2 next)
    {
        Vector2 deck = East-West;
        float t = Mathf.Clamp01(Vector2.Dot(next-West,deck)/deck.sqrMagnitude);
        float y;
        bool onDeck = Vector2.Distance(next,West+t*deck)<.95f;
        if (onDeck && !bridgeBroken)
            y = Mathf.Lerp(1.15f,.94f,t)-Mathf.Sin(t*Mathf.PI)*.74f+.10f;
        else if (Physics.Raycast(new Vector3(next.x,8,next.y),Vector3.down,out var hit,12,1<<8))
            y = hit.point.y;
        else return false;
        float plazaDistance = Vector2.Distance(next, Flat(portal.position));
        if (plazaDistance < 4.1f) y = Mathf.Max(y,portal.position.y-3.44f);
        traveler.position = new Vector3(next.x,y,next.y);
        return true;
    }

    void Update()
    {
        Vector2 input = Vector2.zero;
        bool reset = false, guide = false, quit = false;
#if ENABLE_INPUT_SYSTEM
#if UNITY_ANDROID && !UNITY_EDITOR
        var touch = Touchscreen.current?.primaryTouch;
        if (touch != null && touch.press.wasReleasedThisFrame &&
            touch.phase.ReadValue() == UnityEngine.InputSystem.TouchPhase.Ended)
        {
            Vector2 drag = touch.position.ReadValue() - touch.startPosition.ReadValue();
            guide = drag.magnitude < Mathf.Min(Screen.width,Screen.height)*.07f;
            reset = drag.x < -Screen.width*.28f && -drag.x > Mathf.Abs(drag.y)*1.5f;
        }
#endif
        var k = Keyboard.current;
        if (k != null) {
            input.x = (k.dKey.isPressed || k.rightArrowKey.isPressed ? 1:0) - (k.aKey.isPressed || k.leftArrowKey.isPressed ? 1:0);
            input.y = (k.wKey.isPressed || k.upArrowKey.isPressed ? 1:0) - (k.sKey.isPressed || k.downArrowKey.isPressed ? 1:0);
            reset |= k.rKey.wasPressedThisFrame;
            guide |= k.spaceKey.wasPressedThisFrame;
            quit = k.escapeKey.wasPressedThisFrame;
        }
        var pad = Gamepad.current;
        if (pad != null && pad.native) {
            if (input.sqrMagnitude==0) input = pad.leftStick.ReadValue();
            guide |= pad.buttonSouth.wasPressedThisFrame;
            reset |= pad.startButton.wasPressedThisFrame;
        }
#elif ENABLE_LEGACY_INPUT_MANAGER
        input = new Vector2(Input.GetAxisRaw("Horizontal"), Input.GetAxisRaw("Vertical"));
        reset = Input.GetKeyDown(KeyCode.R);
        guide = Input.GetKeyDown(KeyCode.Space);
        quit = Input.GetKeyDown(KeyCode.Escape);
#endif
        if (quit && !Application.isEditor) Application.Quit();
        if (reset) ResetTrip();
        else if (guide) Guide();
        if (input.sqrMagnitude>0) { route.Clear(); blocked=false; }
        Vector2 here = Flat(traveler.position);
        float stride = 6 * Time.deltaTime;
        Vector2 next = route.Count>0 ? Vector2.MoveTowards(here,route.Peek(),stride) : here+input.normalized*stride;
        if (!won && next != here) {
            if (Step(next)) traveler.rotation = Quaternion.LookRotation(new Vector3(next.x-here.x,0,next.y-here.y));
            else { route.Clear(); blocked=true; }
        }
        if (route.Count>0 && Vector2.Distance(Flat(traveler.position),route.Peek())<.025f) route.Dequeue();
        for (int i=0;i<crystals.Length;i++) {
            Transform crystal=crystals[i];
            crystal.Rotate(Vector3.up,60*Time.deltaTime);
            if (Vector2.Distance(Flat(traveler.position),Flat(crystal.position))<.8f && collected.Add(Names[i]))
                crystal.gameObject.SetActive(false);
        }
        if (collected.Count==3 && Vector2.Distance(Flat(traveler.position),Flat(portal.position))<.9f) {
            won=true; route.Clear();
        }
        float time=Time.time;
        Shader.SetGlobalFloat("_FilmTime",time);
        Shader.SetGlobalFloat("_Opening",collected.Count==3?1.02f:.08f);
        for (int i=0;i<birds.Length;i++) {
            float phase=time*.28f+i*.2f;
            birds[i].position=birdOrigins[i]+new Vector3(6*Mathf.Sin(phase),.46f*Mathf.Sin(phase*1.35f),2.4f*Mathf.Cos(phase));
            birds[i].rotation=Quaternion.LookRotation(new Vector3(6*Mathf.Cos(phase),0,-2.4f*Mathf.Sin(phase)));
        }
        for (int i=0;i<falls.Length;i++) {
            Vector3 p=falls[i].localPosition;
            p.y=.07f-9.4f*Mathf.Repeat(time*.34f+i*.381966f,1);
            p.z=-10.715f+.19f*Mathf.Cos(p.x*2)+Mathf.Min(0,p.y)*.12f;
            falls[i].localPosition=p;
        }
        lens.transform.position=Vector3.Lerp(lens.transform.position,traveler.position+CameraOffset,1-Mathf.Exp(-5*Time.deltaTime));
        lens.transform.LookAt(traveler.position+Vector3.up);
    }

    GUIStyle title, goalText, legend;
    static void Panel(Rect area,Color color)
    {
        var previous=GUI.color;
        GUI.color=color;
        GUI.DrawTexture(area,Texture2D.whiteTexture);
        GUI.color=previous;
    }
    void OnGUI()
    {
        if (title==null)
        {
            title=new GUIStyle(GUI.skin.label) { fontStyle=FontStyle.Bold, fontSize=12 };
            goalText=new GUIStyle(GUI.skin.label) { fontSize=16 };
            legend=new GUIStyle(GUI.skin.label) { fontSize=12 };
            title.normal.textColor=new Color(.49f,.95f,.88f);
            goalText.normal.textColor=Color.white;
            legend.normal.textColor=new Color(.86f,.91f,.93f);
        }
        var matrix=GUI.matrix;
        float scale=Mathf.Min(Screen.width/396f,Mathf.Clamp(Screen.height/720f,.75f,1.8f));
        GUI.matrix=Matrix4x4.Scale(new Vector3(scale,scale,1));
        string goal=won?"Passage restored. Expedition complete.":blocked?"Path blocked. Try a different route.":collected.Count==3?"Enter the luminous ring on the plateau.":"Gather the three survey prisms.";
        Panel(new Rect(18,18,360,144),new Color(.018f,.098f,.14f,.92f));
        GUI.Label(new Rect(34,28,325,21),"ASTERION    /    FIELD SURVEY                "+collected.Count+"  OF  3",title);
        GUI.Label(new Rect(34,50,335,28),goal,goalText);
        for(int i=0;i<Names.Length;i++)
        {
            float left=38+i*108;
            var tint=i==0?new Color(1f,.65f,.24f):i==1?new Color(.24f,.89f,.6f):new Color(.56f,.84f,1f);
            Panel(new Rect(left,85,11,11),tint);
            if(!collected.Contains(Names[i])) Panel(new Rect(left+2,87,7,7),new Color(.02f,.10f,.14f));
            GUI.Label(new Rect(left+15,79,86,22),Names[i].ToUpperInvariant(),legend);
        }
#if UNITY_ANDROID && ENABLE_INPUT_SYSTEM && !UNITY_EDITOR
        GUI.Label(new Rect(34,108,328,20),"Tap to walk to the next objective",legend);
        GUI.Label(new Rect(34,128,328,20),"Swipe left to restart the survey",legend);
#else
        GUI.Label(new Rect(34,108,328,20),"Move   WASD / arrows / stick       Guide   Space / A",legend);
        GUI.Label(new Rect(34,128,328,20),"Restart   R / Start                           Quit   Esc",legend);
#endif
        GUI.matrix=matrix;
    }
}


