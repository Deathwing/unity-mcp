using UnityEngine;

// The view interpolates committed state. No progression or save data lives in the scenery.
public sealed class FerryView : MonoBehaviour
{
    public FerryGame game;
    public Camera cameraRig;
    public Transform surveyor, cell, lighthouse;
    public GameObject gangway;
    public Transform cellRack, craneSocket, lanternSocket, ferry;
    public GameObject beaconGlow;
    public Transform craneArm;
    public static readonly Vector3 Pier = new Vector3(-10.2f, 1.04f, -6.27f);
    public static readonly Vector3 Head = new Vector3(-23f, 1.25f, -11.6f);
    float travel, direction, time, arrival;
    bool cliff;
    string Fact(string name) => game.runner.Session[name];

    public static Vector3 Crossing(float t, bool high)
    {
        var p = Vector3.Lerp(Pier, Head, t);
        float arc = Mathf.Sin(t * Mathf.PI);
        if (!high) return p - Vector3.up * (arc * .74f);
        return p + new Vector3(-2.2f, 2.5f, 6.1f) * arc;
    }

    void Start()
    {
        game.Performed += Act;
        Snap();
    }

    void OnDestroy()
    {
        if (game) game.Performed -= Act;
    }

    void Snap()
    {
        travel = Fact("location") == "headland" ? 1f : 0f;
        cliff = Fact("path") == "cliff";
        direction = 0;
        arrival = game.runner.Session.Won ? 1f : 0f;
        Refresh(true);
    }

    void Act(string action)
    {
        if (action == "restore" || action == "restart") { Snap(); return; }
        if (action == "walk_dock" || action == "walk_cliff")
        {
            cliff = action == "walk_cliff";
            direction = 1;
            game.SetTraveling(true);
        }
        else if (action == "return_pier")
        {
            direction = -1;
            game.SetTraveling(true);
        }
        Refresh(false);
    }

    void LateUpdate()
    {
        if (game.Paused) return;
        time += Time.deltaTime;
        if (direction != 0)
        {
            float end = direction > 0 ? 1 : 0;
            travel = Mathf.MoveTowards(travel, end, Time.deltaTime / (cliff ? 3.2f : 2.4f));
            var delta = Crossing(Mathf.Min(1, travel + .005f), cliff) - Crossing(Mathf.Max(0, travel - .005f), cliff);
            if (delta.sqrMagnitude > .00001f)
                surveyor.rotation = Quaternion.LookRotation(Vector3.ProjectOnPlane(delta, Vector3.up) * direction);
            if (travel == end)
            {
                direction = 0;
                game.SetTraveling(false);
            }
        }
        if (game.runner.Session.Won) arrival = Mathf.MoveTowards(arrival, 1f, Time.deltaTime * .15f);
        Refresh(false);
    }

    void Refresh(bool instant)
    {
        float speed = instant ? 1 : 1 - Mathf.Exp(-7f * Time.deltaTime);
        float step = direction == 0 ? 0 : Mathf.Abs(Mathf.Sin(time * 10)) * .09f;
        surveyor.position = Crossing(travel, cliff) + Vector3.up * step;
        bool lowered = Fact("gangway") == "lowered";
        if (gangway.activeSelf != lowered) gangway.SetActive(lowered);
        if (craneArm)
            craneArm.localRotation = Quaternion.Slerp(craneArm.localRotation, Quaternion.Euler(0, lowered ? 36 : 0, 0), speed);
        bool beacon = Fact("battery") == "beacon";
        if (beaconGlow && beaconGlow.activeSelf != beacon) beaconGlow.SetActive(beacon);
        var holder = beacon ? lanternSocket : Fact("battery") == "crane" ? craneSocket : Fact("battery") == "store" ? cellRack : null;
        Vector3 target = holder ? holder.position : surveyor.position + new Vector3(.42f, 1.63f, 0);
        cell.position = Vector3.Lerp(cell.position, target + Vector3.up * (.09f * Mathf.Sin(time * 2)), speed);
        cell.rotation = Quaternion.Euler(0, time * 42f, 0);
        if (ferry)
        {
            ferry.position = Vector3.Lerp(new Vector3(-43, -3, -22), new Vector3(-29, .2f, -17.6f), Mathf.SmoothStep(0, 1, arrival))
                + Vector3.up * (Mathf.Sin(time * 1.6f) * .14f);
            ferry.rotation = Quaternion.Euler(1.7f * Mathf.Sin(time), 68, 3f * Mathf.Cos(time * 1.42f));
        }

        Vector3 anchor = surveyor.position + Vector3.up * (1.45f + travel * .8f);
        Vector3 offset = Vector3.Lerp(new Vector3(5, 5.2f, -10.6f), new Vector3(8, 6.3f, -11.2f), travel);
        if (game.runner.Session.Won && ferry)
        {
            anchor = Vector3.Lerp(anchor, ferry.position + Vector3.up * 2f, .29f);
            offset = new Vector3(9, 8, -17);
        }
        cameraRig.transform.position = Vector3.Lerp(cameraRig.transform.position, anchor + offset, speed);
        cameraRig.transform.LookAt(anchor);
    }
}
