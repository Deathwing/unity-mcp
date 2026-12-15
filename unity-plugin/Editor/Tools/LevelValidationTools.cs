#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using UnityEngine;
using UnityEngine.SceneManagement;
#if UNITY_MCP_HAS_AI
using UnityEngine.AI;
#endif
using Map = System.Collections.Generic.Dictionary<string, object>;

namespace UnityMCP
{
    internal static partial class LevelValidationTools
    {
        [MCPTool("validate_level", Description = "Check objective routes and movement constraints. Analyze recorded playtest sightlines, exploration density and traversal bottlenecks in the active 3D physics world.",
            Details = "Name foot positions, a start and objectives. Supply directed walk, jump, NavMesh or scheduled platform links, or generate nearby walk links. Checks clearance, ground samples, slopes, jump arcs, optional baked paths and periodic boarding/passage windows. Timed links report conditional reachability. Returns failing geometry and earliest routes through ordered checkpoints. Optional route lines show the evaluated paths.",
            ReadOnly = true, Tags = new[] { "physics", "level-design" })]
        [MCPParam("action", EnumValues = new[] { "routes", "playtest_analysis" }, Description = "Default routes. playtest_analysis analyzes recorded player movement against current scene geometry.")]
        [MCPParam("runs", Type = "array", ItemType = "object", Description = "playtest_analysis: 1–8 {id,scene?,journey} (run-* folder from flight recorder export), or inline events instead of journey. Sample data.position, optional rotation, ms and frame.")]
        [MCPParam("landmarks", Type = "array", ItemType = "object", Description = "playtest_analysis: up to 16 {id,position:[x,y,z]} or {id,targetId} for facing and occlusion checks.")]
        [MCPParam("analysis", Type = "object", Description = "playtest_analysis: cellSize, eyeHeight, viewConeDegrees, layerMask, slowSpeed, stallSeconds, maxGapSeconds, maxSegmentDistance, maxRows, region:{min,max}.")]
        [MCPParam("nodes", Type = "array", ItemType = "object", Description = "routes: 2–64 unique {id,position:[x,y,z]} or {id,target:sceneHandle} foot anchors.")]
        [MCPParam("start", Description = "routes: starting node ID.")]
        [MCPParam("objectives", Type = "array", ItemType = "string", Description = "routes: 1–16 distinct destination IDs.")]
        [MCPParam("checkpoints", Type = "array", ItemType = "string", Description = "Up to 12 node IDs required in order on every objective route. Reports paths that bypass them.")]
        [MCPParam("links", Type = "array", ItemType = "object", Description = "Up to 256 directed {from,to,kind?} links. kind walk (default), jump, navmesh or platform. Optional via for walk. Timed links accept window:{period,opens,duration}, obstacle handle, and platform links require platform handle and rideSeconds.")]
        [MCPParam("autoLinkDistance", Type = "number", Description = "Add straight walk links between nearby nodes in each direction. Requires room under 256 links.")]
        [MCPParam("profile", Type = "object", Description = "World units: radius, height, speed, stepHeight, maxSlope (degrees), groundTolerance, sampleSpacing, footingWidth, jumpSpeed, gravity, layerMask, agentTypeId, areaMask, navSnap.")]
        [MCPParam("startTime", Type = "number", Description = "Clock seconds at departure for periodic windows (default 0).")]
        [MCPParam("visualize", Type = "boolean", Description = "Return a standalone annotated SVG under routeMap.svg, per-link polylines, and ten seconds of Scene view route lines.")]
        internal static object Run(Map args)
        {
            try
            {
                var scene = SceneManager.GetActiveScene();
                if (!scene.IsValid() || !scene.isLoaded) return ToolError.NotSupported("An active, loaded scene is required.");
                var action = ToolRegistry.GetString(args,"action","routes");
                if (action == "playtest_analysis") return PlaytestAnalysis(args,scene);
                if (action != "routes") return ToolError.InvalidArgs("Use routes or playtest_analysis.");
                var run = new RunState(scene, args);
                Physics.SyncTransforms();
                return run.Evaluate();
            }
            catch (ArgumentException e) { return ToolError.InvalidArgs(e.Message); }
        }

        static float[] V(Vector3 p) => new[] { p.x, p.y, p.z };
        static double Num(Map args, string key, double fallback, double min, double max)
        {
            if (!args.TryGetValue(key, out var o)) return fallback;
            if (o is string || !SerializedEdit.TryDouble(o, out var n) || !(n >= min && n <= max))
                throw new ArgumentException($"{key} must be a number in [{min}, {max}].");
            return n;
        }
        static int Int(Map args, string key, int fallback)
        {
            var n = Num(args, key, fallback, int.MinValue, int.MaxValue);
            if (n != Math.Truncate(n)) throw new ArgumentException(key + " must be an integer.");
            return (int)n;
        }
        static Map Fields(object raw, string key, params string[] allowed)
        {
            if (!(raw is Map obj) || obj.Keys.Except(allowed).Any()) throw new ArgumentException(key + " accepts " + string.Join(", ", allowed) + ".");
            return obj;
        }
        static List<object> ArrayArg(Map args, string key, int min, int max)
        {
            if (!args.TryGetValue(key, out var raw) && min == 0) return new List<object>();
            if (!(raw is List<object> list) || list.Count < min || list.Count > max)
                throw new ArgumentException($"{key} requires {min}–{max} entries.");
            return list;
        }
        static Vector3 Position(object raw)
        {
            if (!(raw is List<object> arr && arr.Count == 3 || raw is Map m && m.Count == 3 &&
                m.ContainsKey("x") && m.ContainsKey("y") && m.ContainsKey("z")) ||
                !SerializedEdit.TryVector3(raw, Vector3.zero, out var p, out _) ||
                !(Mathf.Abs(p.x) <= 100000 && Mathf.Abs(p.y) <= 100000 && Mathf.Abs(p.z) <= 100000))
                throw new ArgumentException("Positions require three finite coordinates within ±100000.");
            return p;
        }

        sealed class Node
        {
            internal string Id;
            internal Vector3 Position, Feet;
            internal Map Problem;
            internal bool MovableGround;
        }

        sealed class Edge
        {
            internal int Index;
            internal Node From, To;
            internal string Kind;
            internal double Seconds, Period, Opens, OpenDuration;
            internal GameObject Moving;
            internal bool Conditional, Generated;
            internal Map Problem;
            internal readonly List<Vector3> Via = new List<Vector3>(), Geometry = new List<Vector3>();
            internal readonly Map Details = new Map();
            internal double Wait(double arrival)
            {
                if (Period == 0) return 0;
                var phase = (arrival - Opens) % Period;
                if (phase < 0) phase += Period;
                return phase + (Kind == "platform" ? 0 : Seconds) <= OpenDuration ? 0 : Period - phase;
            }
        }

        sealed class RouteDiagram
        {
            const int Width = 900, PanelHeight = 290;
            readonly StringBuilder body = new StringBuilder();
            readonly List<Node> nodes;
            readonly List<Edge> edges;
            readonly List<Node> checkpoints, goals;
            readonly HashSet<int> route;
            readonly Node start;
            readonly string scene;
            int y;

            internal RouteDiagram(string scene, IEnumerable<Node> nodes, List<Edge> edges, Node start,
                List<Node> checkpoints, List<Node> goals, HashSet<int> route)
            {
                this.scene = scene;
                this.nodes = nodes.ToList();
                this.edges = edges;
                this.start = start;
                this.checkpoints = checkpoints;
                this.goals = goals;
                this.route = route;
            }
            static string F(float n) => n.ToString("0.#", CultureInfo.InvariantCulture);
            // Scene and node names are author-controlled. Only XML text content is accepted.
            static string Text(string s)
            {
                var b = new StringBuilder(s.Length);
                for (int i = 0; i < s.Length; ++i)
                {
                    if (char.IsSurrogatePair(s, i)) { b.Append(s[i]).Append(s[++i]); continue; }
                    b.Append(System.Xml.XmlConvert.IsXmlChar(s[i]) && !char.IsControl(s[i]) ? s[i] : ' ');
                }
                return System.Security.SecurityElement.Escape(b.ToString());
            }
            void Label(int x, int baseline, string label, int size = 14, bool bold = false)
            {
                body.Append($"<text x='{x}' y='{baseline}' font-size='{size}'{(bold ? " font-weight='bold'" : "")}>{Text(label)}</text>");
            }
            internal Map Render()
            {
                Label(24, 34, "Traversal map", 24, true);
                Label(24, 57, scene + "   ·   " + nodes.Count + " nodes   ·   " + edges.Count + " directed links");
                y = 81;
                var bounds = new Bounds(nodes[0].Feet, Vector3.zero);
                foreach (var n in nodes) bounds.Encapsulate(n.Feet);
                foreach (var e in edges) foreach (var p in e.Geometry) bounds.Encapsulate(p);
                Panel(bounds, 0, 2, "Top view   ·   X right, Z up");
                if (bounds.size.y > .05f)
                {
                    int axis = bounds.size.x >= bounds.size.z ? 0 : 2;
                    Panel(bounds, axis, 1, "Elevation   ·   " + (axis == 0 ? "X" : "Z") + " right, Y up");
                }
                Label(24, y + 20, "Solid green   Passable", 13);
                Label(207, y + 20, "Dashed amber   Conditional", 13);
                Label(432, y + 20, "Dotted red / ×   Failed link", 13);
                if (route.Count > 0) Label(24, y + 43, "Bold route   Earliest itinerary to " + goals[0].Id, 13);
                y += route.Count > 0 ? 72 : 54;
                Label(24, y, "Node key", 17, true);
                y += 24;
                for (var i = 0; i < nodes.Count; i += 2)
                {
                    var lines = 1;
                    for (int col = 0; col < 2 && i + col < nodes.Count; ++col)
                    {
                        var n = nodes[i + col];
                        var roles = new List<string>();
                        if (n == start) roles.Add("start");
                        if (goals.Contains(n)) roles.Add("objective");
                        var cp = checkpoints.IndexOf(n);
                        if (cp >= 0) roles.Add("checkpoint " + (cp + 1));
                        if (n.Problem != null) roles.Add((string)n.Problem["code"]);
                        int x = 24 + col * 438;
                        var label = (i + col + 1) + "   " + n.Id + (roles.Count > 0 ? "  [" + string.Join(", ", roles) + "]" : "");
                        // Keep long Unicode names intact when splitting the legend.
                        var chunks = new List<string>();
                        var part = new StringBuilder();
                        var elements = StringInfo.GetTextElementEnumerator(label);
                        while (elements.MoveNext())
                        {
                            part.Append(elements.GetTextElement());
                            if (part.Length >= 41) { chunks.Add(part.ToString()); part.Clear(); }
                        }
                        if (part.Length > 0) chunks.Add(part.ToString());
                        for (int j = 0; j < chunks.Count; ++j) Label(x, y + 17 * j, chunks[j], 13);
                        lines = Math.Max(lines, chunks.Count);
                    }
                    y += lines * 17 + 5;
                }
                var failed = edges.Where(e => e.Problem != null).ToList();
                if (failed.Count > 0)
                {
                    y += 14;
                    Label(24, y, "Failed links", 17, true);
                    y += 22;
                    foreach (var e in failed.Take(12))
                    {
                        Label(24, y, $"× L{e.Index}   Node {nodes.IndexOf(e.From) + 1} → {nodes.IndexOf(e.To) + 1}   ·   {e.Problem["code"]}", 13);
                        y += 18;
                    }
                    if (failed.Count > 12) { Label(24, y, $"{failed.Count - 12} more failures in the links array.", 13); y += 18; }
                }
                var header = $"<svg xmlns='http://www.w3.org/2000/svg' width='{Width}' height='{y + 16}' viewBox='0 0 {Width} {y + 16}' role='img'>" +
                    "<title>Level traversal map</title><desc>Numbered scene nodes and tested routes, with checkpoint and failure keys.</desc>" +
                    "<rect width='100%' height='100%' fill='#ffffff'/><g font-family='system-ui,sans-serif' fill='#172c33'>";
                return new Map { ["mimeType"] = "image/svg+xml", ["width"] = Width, ["height"] = y + 16, ["svg"] = header + body + "</g></svg>" };
            }
            void Panel(Bounds b, int xAxis, int upAxis, string caption)
            {
                Label(24, y, caption, 15, true);
                int top = y + 12;
                body.Append($"<rect x='24' y='{top}' width='852' height='{PanelHeight}' rx='6' fill='#f4f7f5' stroke='#d3ded7'/>");
                var scale = Mathf.Min(784 / Mathf.Max(b.size[xAxis], .001f), (PanelHeight - 60) / Mathf.Max(b.size[upAxis], .001f));
                Vector2 Project(Vector3 p) => new Vector2(Width / 2f + (p[xAxis] - b.center[xAxis]) * scale,
                    top + PanelHeight / 2f - (p[upAxis] - b.center[upAxis]) * scale);
                foreach (var e in edges.OrderBy(e => route.Contains(e.Index)))
                {
                    var points = e.Geometry.Select(Project).ToArray();
                    var color = e.Problem != null ? "#ad3734" : e.Conditional ? "#935c09" : "#1d7555";
                    var dash = e.Problem != null ? " stroke-dasharray='2 5'" : e.Conditional ? " stroke-dasharray='7 5'" : "";
                    var coords = string.Join(" ", points.Select(p => F(p.x) + "," + F(p.y)));
                    body.Append($"<polyline points='{coords}' fill='none' stroke='{color}' stroke-width='{(route.Contains(e.Index) ? 5 : 2)}'{dash}><title>" +
                        Text($"L{e.Index} {e.From.Id} → {e.To.Id} ({e.Kind})") + "</title></polyline>");
                    // Draw a direction chevron on the longest visible segment, away from the node badge.
                    var longest = 0f;
                    Vector2 mid = default, dir = default;
                    for (int i = 1; i < points.Length; i++)
                    {
                        var delta = points[i] - points[i - 1];
                        if (delta.sqrMagnitude <= longest) continue;
                        longest = delta.sqrMagnitude;
                        mid = Vector2.Lerp(points[i - 1], points[i], .62f);
                        dir = delta.normalized;
                    }
                    if (longest > 160)
                    {
                        var normal = new Vector2(-dir.y, dir.x) * 4;
                        var a = mid - dir * 7 + normal;
                        var c = mid - dir * 7 - normal;
                        body.Append($"<path d='M{F(a.x)} {F(a.y)} L{F(mid.x)} {F(mid.y)} L{F(c.x)} {F(c.y)}' fill='none' stroke='{color}' stroke-width='2'/>");
                    }
                    if (e.Problem != null && e.Problem["position"] is float[] xyz)
                    {
                        var at = Project(new Vector3(xyz[0], xyz[1], xyz[2]));
                        body.Append($"<path d='M{F(at.x - 4)} {F(at.y - 4)}l8 8m-8 0l8 -8' stroke='{color}' stroke-width='3'/>");
                        Label((int)at.x + 5, (int)at.y - 11, "L" + e.Index, 11, true);
                    }
                }
                var badges = new List<Vector2>();
                for (int i = 0; i < nodes.Count; ++i)
                {
                    var n = nodes[i];
                    var anchor = Project(n.Feet);
                    var p = anchor;
                    for (int k = 1; k < 64 && badges.Any(q => (q - p).sqrMagnitude < 450); k++)
                    {
                        float angle = k * 2.4f, r = 9 * Mathf.Sqrt(k);
                        p = anchor + new Vector2(Mathf.Cos(angle), Mathf.Sin(angle)) * r;
                        p.x = Mathf.Clamp(p.x, 36, Width - 36);
                        p.y = Mathf.Clamp(p.y, top + 12, top + PanelHeight - 12);
                    }
                    badges.Add(p);
                    var color = n.Problem != null ? "#ad3734" : n == start ? "#1d6848" : goals.Contains(n) ? "#684788" :
                        checkpoints.Contains(n) ? "#245b83" : "#344851";
                    body.Append($"<line x1='{F(anchor.x)}' y1='{F(anchor.y)}' x2='{F(p.x)}' y2='{F(p.y)}' stroke='{color}'/>" +
                        $"<circle cx='{F(p.x)}' cy='{F(p.y)}' r='10' stroke='white' fill='{color}'><title>{Text(n.Id)}</title></circle>" +
                        $"<text x='{F(p.x)}' y='{F(p.y + 4)}' text-anchor='middle' fill='white' font-size='11'>{i + 1}</text>");
                }
                y = top + PanelHeight + 24;
            }
        }

        sealed class RunState
        {
            const int MaxSamples = 16000, MaxLinkSamples = 512;
            readonly Scene scene;
            readonly PhysicsScene world;
            readonly Dictionary<string, Node> nodes = new Dictionary<string, Node>(StringComparer.Ordinal);
            readonly List<Edge> edges = new List<Edge>();
            readonly Node start;
            readonly List<Node> goals, checkpoints;
            readonly float radius, height, speed, step, slope, tolerance, spacing, width, jump, gravity, navSnap;
            readonly int mask, agentType, areaMask;
            readonly bool visualize;
            readonly double startTime;
            int samples;
            readonly Collider[] overlaps = new Collider[32];
            readonly RaycastHit[] hits = new RaycastHit[32];
            readonly Map profile;

            internal RunState(Scene scene, Map args)
            {
                this.scene = scene;
                world = scene.GetPhysicsScene();
                var p = args.TryGetValue("profile", out var raw) ? Fields(raw, "profile", "radius", "height", "speed",
                    "stepHeight", "maxSlope", "groundTolerance", "sampleSpacing", "footingWidth", "jumpSpeed", "gravity",
                    "layerMask", "agentTypeId", "areaMask", "navSnap") : new Map();
                radius = (float)Num(p, "radius", .3, .01, 20);
                height = (float)Num(p, "height", 1.8, .02, 100);
                if (height < 2 * radius) throw new ArgumentException("height must be at least twice radius.");
                speed = (float)Num(p, "speed", 4, .01, 200);
                step = (float)Num(p, "stepHeight", .25, 0, 5);
                slope = (float)Num(p, "maxSlope", 45, 0, 85);
                tolerance = (float)Num(p, "groundTolerance", .15, .001, 5);
                spacing = (float)Num(p, "sampleSpacing", .25, .02, 5);
                width = (float)Num(p, "footingWidth", 0, 0, 40);
                jump = (float)Num(p, "jumpSpeed", 6, .01, 100);
                gravity = (float)Num(p, "gravity", 9.81, .1, 200);
                navSnap = (float)Num(p, "navSnap", .3, .01, 5);
                mask = Int(p, "layerMask", -1);
                agentType = Int(p, "agentTypeId", 0);
                areaMask = Int(p, "areaMask", -1);
                profile = new Map { ["radius"] = radius, ["height"] = height, ["speed"] = speed, ["stepHeight"] = step,
                    ["maxSlope"] = slope, ["groundTolerance"] = tolerance, ["sampleSpacing"] = spacing, ["footingWidth"] = width,
                    ["jumpSpeed"] = jump, ["gravity"] = gravity, ["layerMask"] = mask, ["agentTypeId"] = agentType,
                    ["areaMask"] = areaMask, ["navSnap"] = navSnap };
                visualize = ToolRegistry.GetBool(args, "visualize");
                startTime = Num(args, "startTime", 0, 0, 10000000);
                foreach (var item in ArrayArg(args, "nodes", 2, 64))
                {
                    var m = Fields(item, "node", "id", "position", "target");
                    if (!(m.TryGetValue("id", out var idRaw) && idRaw is string id && id.Length <= 80 && !string.IsNullOrWhiteSpace(id)) ||
                        nodes.ContainsKey(id)) throw new ArgumentException("Node IDs must be unique nonempty strings of at most 80 characters.");
                    if (m.ContainsKey("position") == m.ContainsKey("target")) throw new ArgumentException("Give each node one position or target.");
                    var pos = m.TryGetValue("position", out var posRaw) ? Position(posRaw) : ObjectAt(m["target"]).transform.position;
                    nodes.Add(id, new Node { Id = id, Position = pos, Feet = pos });
                }
                start = Named(ToolRegistry.GetString(args, "start"));
                goals = Names(args, "objectives", 1, 16);
                checkpoints = Names(args, "checkpoints", 0, 12);
                foreach (var item in ArrayArg(args, "links", 0, 256)) AddLink(item);
                float auto = (float)Num(args, "autoLinkDistance", 0, .01, 10000);
                if (auto > 0)
                    foreach (var a in nodes.Values)
                        foreach (var b in nodes.Values)
                            if (a != b && Vector3.Distance(a.Position, b.Position) <= auto && !edges.Any(e => e.From == a && e.To == b))
                                Add(new Edge { From = a, To = b, Kind = "walk", Generated = true });
                if (edges.Count == 0 && !args.ContainsKey("links") && auto == 0) throw new ArgumentException("Supply links or autoLinkDistance.");
            }

            Node Named(object id) => id is string s && nodes.TryGetValue(s, out var n) ? n : throw new ArgumentException("Unknown node ID: " + id);
            List<Node> Names(Map args, string key, int min, int max)
            {
                var names = ArrayArg(args, key, min, max).Select(Named).ToList();
                if (names.Distinct().Count() != names.Count) throw new ArgumentException("Duplicate IDs in " + key + ".");
                return names;
            }
            GameObject ObjectAt(object handle)
            {
                var obj = ObjectRefResolver.Resolve(ObjectRefResolver.ParseHandle(handle), out var why);
                var go = obj as GameObject ?? (obj as Component)?.gameObject;
                if (go == null || !go.scene.IsValid() || !go.scene.isLoaded || go.scene.GetPhysicsScene() != world)
                    throw new ArgumentException("Handle must resolve in the active physics world. " + why);
                return go;
            }
            void Add(Edge edge)
            {
                if (edges.Count >= 256) throw new ArgumentException("More than 256 links. Reduce autoLinkDistance or the explicit graph.");
                edge.Index = edges.Count;
                edges.Add(edge);
            }
            void AddLink(object raw)
            {
                var m = Fields(raw, "link", "from", "to", "kind", "via", "window", "platform", "obstacle", "rideSeconds");
                var e = new Edge { From = Named(ToolRegistry.GetString(m, "from")), To = Named(ToolRegistry.GetString(m, "to")),
                    Kind = ToolRegistry.GetString(m, "kind", "walk") };
                if (e.From == e.To || !new[] { "walk", "jump", "navmesh", "platform" }.Contains(e.Kind))
                    throw new ArgumentException("A link connects two different nodes by walk, jump, navmesh or platform.");
                if (m.ContainsKey("via"))
                {
                    if (e.Kind != "walk") throw new ArgumentException("via requires a walk link.");
                    e.Via.AddRange(ArrayArg(m, "via", 1, 16).Select(Position));
                }
                if (m.TryGetValue("window", out var rawWindow))
                {
                    var w = Fields(rawWindow, "window", "period", "opens", "duration");
                    e.Period = Num(w, "period", -1, .01, 86400);
                    e.Opens = Num(w, "opens", 0, 0, 86400);
                    e.OpenDuration = Num(w, "duration", -1, .001, 86400);
                    if (e.Period <= 0 || e.OpenDuration <= 0 || e.Opens >= e.Period || e.OpenDuration > e.Period)
                        throw new ArgumentException("window requires period, duration <= period, and opens in [0,period).");
                    e.Conditional = true;
                }
                if (e.Kind == "platform")
                {
                    if (e.Period == 0 || !m.TryGetValue("platform", out var h) || !m.ContainsKey("rideSeconds") || m.ContainsKey("obstacle"))
                        throw new ArgumentException("platform requires platform, rideSeconds and window.");
                    e.Moving = ObjectAt(h);
                    e.Seconds = Num(m, "rideSeconds", 0, .01, 86400);
                }
                else
                {
                    if (m.ContainsKey("platform") || m.ContainsKey("rideSeconds")) throw new ArgumentException("platform and rideSeconds require a platform link.");
                    if (m.TryGetValue("obstacle", out var h))
                    {
                        if (e.Period == 0) throw new ArgumentException("An obstacle handle requires its open window.");
                        e.Moving = ObjectAt(h);
                    }
                }
                if (e.Moving != null && !e.Moving.GetComponentsInChildren<Collider>().Any(c => c.enabled && !c.isTrigger && c.gameObject.activeInHierarchy))
                    throw new ArgumentException("The scheduled scene object requires an active solid collider.");
                Add(e);
            }

            internal Map Evaluate()
            {
                var nodeRows = new List<Map>();
                foreach (var n in nodes.Values)
                {
                    n.Problem = Ground(n.Position, tolerance, null, out n.Feet, out var hit);
                    n.Problem = n.Problem ?? Occupied(n.Feet, null);
                    n.MovableGround = hit.rigidbody != null && !hit.rigidbody.gameObject.isStatic;
                    var row = new Map { ["id"] = n.Id, ["position"] = V(n.Position), ["valid"] = n.Problem == null };
                    if (hit.collider != null) { row["ground"] = ColliderName(hit.collider); row["feet"] = V(n.Feet); row["movableGround"] = n.MovableGround; }
                    if (n.Problem != null) row["failure"] = n.Problem;
                    nodeRows.Add(row);
                }
                var linkRows = new List<Map>();
                foreach (var e in edges)
                {
                    Check(e);
                    var row = new Map { ["index"] = e.Index, ["from"] = e.From.Id, ["to"] = e.To.Id, ["kind"] = e.Kind,
                        ["generated"] = e.Generated, ["passable"] = e.Problem == null, ["conditional"] = e.Conditional, ["details"] = e.Details };
                    if (e.Problem != null) row["failure"] = e.Problem;
                    else row["travelSeconds"] = e.Seconds;
                    if (visualize)
                    {
                        row["polyline"] = e.Geometry.Select(V).ToArray();
                        var color = e.Problem != null ? Color.red : e.Conditional ? Color.yellow : Color.green;
                        for (int i = 1; i < e.Geometry.Count; i++) Debug.DrawLine(e.Geometry[i - 1], e.Geometry[i], color, 10, false);
                    }
                    linkRows.Add(row);
                }
                var reachable = Search(start, startTime);
                var bypassSearches = checkpoints.ToDictionary(cp => cp, cp => Search(start, startTime, exclude: cp));
                var destinations = new List<Map>();
                foreach (var goal in goals)
                {
                    var itinerary = Itinerary(goal, false);
                    var verified = Itinerary(goal, true);
                    var bypasses = new List<Map>();
                    foreach (var cp in checkpoints)
                    {
                        var alternate = bypassSearches[cp];
                        if (alternate.ContainsKey(goal)) bypasses.Add(new Map { ["skips"] = cp.Id, ["route"] = Route(alternate, goal) });
                    }
                    var row = new Map { ["id"] = goal.Id, ["status"] = verified != null ? "reachable" :
                        itinerary != null ? "conditional" : Itinerary(goal, false, true) != null ? "unverified" : "unreachable", ["bypasses"] = bypasses };
                    if (itinerary != null) row["earliestItinerary"] = itinerary;
                    if (verified != null) row["verifiedItinerary"] = verified;
                    destinations.Add(row);
                }
                var stuck = reachable.Keys.Where(n => !goals.Contains(n) && !edges.Any(e => e.From == n &&
                    (e.Problem == null || Unverified(e.Problem)))).Select(n => n.Id).ToArray();
                var result = new Map { ["scene"] = scene.name, ["profile"] = profile, ["start"] = start.Id, ["startTime"] = startTime,
                    ["checkpoints"] = checkpoints.Select(n => n.Id).ToArray(), ["nodes"] = nodeRows, ["links"] = linkRows,
                    ["objectives"] = destinations, ["potentialStuckNodes"] = stuck, ["sampleCount"] = samples,
                    ["allLinksEvaluated"] = edges.All(e => !Unverified(e.Problem)),
                    ["scope"] = "Active 3D physics world and supplied graph. Ground is sampled. Timed passages and platform schedules are conditional on the supplied motion and timing." };
                if (visualize)
                {
                    var selected = new HashSet<int>();
                    if (destinations[0].TryGetValue("earliestItinerary", out var itinerary))
                        foreach (var segment in (List<Map>)itinerary)
                            foreach (var leg in (List<Map>)segment["legs"]) selected.Add((int)leg["link"]);
                    result["routeMap"] = new RouteDiagram(scene.name, nodes.Values, edges, start, checkpoints, goals, selected).Render();
                }
                return result;
            }

            static string ColliderName(Collider c) => ToolRegistry.GetGameObjectPath(c.gameObject);
            static bool Unverified(Map issue)
            {
                if (issue == null) return false;
                var code = (string)issue["code"];
                return code.EndsWith("_budget_exceeded", StringComparison.Ordinal) || code.EndsWith("_query_saturated", StringComparison.Ordinal) ||
                    code == "navmesh_module_unavailable" || code == "navmesh_requires_default_physics_world" || code == "unverified_endpoint";
            }
            static Map Failure(string code, Vector3 p, Collider c = null)
            {
                var result = new Map { ["code"] = code, ["position"] = V(p) };
                if (c != null) { result["collider"] = ColliderName(c); result["colliderId"] = ToolRegistry.GetObjectId(c); }
                return result;
            }
            bool Ignore(Collider c, Edge e) => e?.Moving != null && c.transform.IsChildOf(e.Moving.transform);
            Map Ground(Vector3 expected, float band, Edge e, out Vector3 feet, out RaycastHit hit)
            {
                feet = expected;
                hit = default;
                var lift = band + .005f;
                var count = world.Raycast(expected + Vector3.up * lift, Vector3.down, hits, 2 * lift, mask, QueryTriggerInteraction.Ignore);
                if (count == hits.Length) return Failure("ground_query_saturated", expected);
                var nearest = float.PositiveInfinity;
                for (int i = 0; i < count; i++)
                    if (!Ignore(hits[i].collider, e) && hits[i].distance < nearest) { hit = hits[i]; nearest = hit.distance; }
                if (hit.collider == null) return Failure("no_footing", expected);
                if (Vector3.Angle(hit.normal, Vector3.up) > slope + .001f) return Failure("slope_too_steep", hit.point, hit.collider);
                // Lift a capsule resting on a tilted plane to the tangent point.
                feet = hit.point + Vector3.up * (radius / Mathf.Max(.01f, hit.normal.y) - radius);
                return null;
            }
            float CastRadius => radius - Mathf.Min(.002f, radius * .02f);
            Vector3 Low(Vector3 feet) => feet + Vector3.up * radius;
            Vector3 High(Vector3 feet, float margin = 0) => feet + Vector3.up * (height - radius + margin);
            Map Occupied(Vector3 feet, Edge e, float margin = 0)
            {
                var count = world.OverlapCapsule(Low(feet), High(feet, margin), CastRadius, overlaps, mask, QueryTriggerInteraction.Ignore);
                if (count == overlaps.Length) return Failure("clearance_query_saturated", feet);
                for (int i = 0; i < count; i++) if (!Ignore(overlaps[i], e)) return Failure("insufficient_clearance", feet, overlaps[i]);
                return null;
            }
            Map Sweep(Vector3 a, Vector3 b, Edge e, float margin = 0)
            {
                var motion = b - a;
                var distance = motion.magnitude;
                if (distance < .00001f) return null;
                var count = world.CapsuleCast(Low(a), High(a, margin), CastRadius, motion / distance, hits, distance, mask, QueryTriggerInteraction.Ignore);
                if (count == hits.Length) return Failure("sweep_query_saturated", a);
                var closest = float.PositiveInfinity;
                Collider blocker = null;
                for (int i = 0; i < count; ++i)
                    if (!Ignore(hits[i].collider, e) && hits[i].distance < closest) { blocker = hits[i].collider; closest = hits[i].distance; }
                return blocker == null ? null : Failure("route_blocked", a + motion.normalized * closest, blocker);
            }
            void Check(Edge e)
            {
                e.Geometry.Add(e.From.Feet);
                if (e.Period > 0) e.Details["window"] = new Map { ["period"] = e.Period, ["opens"] = e.Opens, ["duration"] = e.OpenDuration };
                if (e.Moving != null)
                {
                    e.Details["scheduledObject"] = ToolRegistry.GetGameObjectPath(e.Moving);
                    e.Details["observedPosition"] = V(e.Moving.transform.position);
                    var c = e.Moving.GetComponentsInChildren<Collider>().Where(x => x.enabled && !x.isTrigger).ToArray();
                    var b = c[0].bounds;
                    foreach (var next in c.Skip(1)) b.Encapsulate(next.bounds);
                    e.Details["observedColliderBounds"] = new Map { ["center"] = V(b.center), ["size"] = V(b.size) };
                }
                if (e.From.Problem != null || e.To.Problem != null)
                {
                    var problems = new[] { e.From.Problem, e.To.Problem }.Where(p => p != null);
                    e.Problem = Failure(problems.All(Unverified) ? "unverified_endpoint" : "invalid_endpoint",
                        e.From.Problem != null ? e.From.Position : e.To.Position);
                }
                else if (e.Kind == "jump") e.Problem = Jump(e);
                else if (e.Kind == "platform") e.Problem = Sweep(e.From.Feet, e.To.Feet, e);
                else
                {
                    if (e.Kind == "navmesh") e.Problem = NavCorners(e);
                    if (e.Problem == null) e.Problem = Walk(e);
                }
                if (e.Problem == null && e.Period > 0 && e.Kind != "platform" && e.Seconds > e.OpenDuration)
                    e.Problem = Failure("passage_window_too_short", e.From.Feet);
                if (e.From.MovableGround || e.To.MovableGround)
                {
                    e.Conditional = true;
                    e.Details["movableEndpoint"] = e.From.MovableGround ? e.From.Id : e.To.Id;
                }
                if (e.Geometry[e.Geometry.Count - 1] != e.To.Feet) e.Geometry.Add(e.To.Feet);
            }

            Map Walk(Edge e)
            {
                Vector3 from = e.From.Feet, previous = from;
                int linkSamples = 0;
                foreach (var destination in e.Via.Concat(new[] { e.To.Feet }))
                {
                    var delta = destination - from;
                    var n = Mathf.Max(1, Mathf.CeilToInt(delta.magnitude / spacing));
                    if (n + linkSamples > MaxLinkSamples || n + samples > MaxSamples)
                        return Failure("sample_budget_exceeded", from);
                    linkSamples += n;
                    var side = Vector3.Cross(Vector3.up, delta).normalized * (width / 2);
                    for (int i = 1; i <= n; ++i)
                    {
                        ++samples;
                        var expected = Vector3.Lerp(from, destination, (float)i / n);
                        var failure = Ground(expected, Mathf.Max(tolerance, step), e, out var feet, out var hit);
                        if (failure != null) return failure;
                        if (e.Moving == null && hit.rigidbody != null && !hit.rigidbody.gameObject.isStatic)
                        { e.Conditional = true; e.Details["movableSupport"] = ColliderName(hit.collider); }
                        var planar = Vector3.ProjectOnPlane(feet - previous, Vector3.up).magnitude;
                        var rise = feet.y - previous.y;
                        if (Mathf.Abs(rise) > Mathf.Max(step, Mathf.Tan(slope * Mathf.Deg2Rad) * planar) + .002f)
                            return Failure("step_or_drop_exceeded", feet, hit.collider);
                        if (width > 0 && side.sqrMagnitude > 0)
                            foreach (int sign in BothSides)
                                if (Ground(hit.point + sign * side, Mathf.Max(step, tolerance), e, out _, out _) != null)
                                    return Failure("narrow_footing", hit.point + sign * side);
                        failure = Occupied(feet, e) ?? Sweep(previous, feet, e);
                        if (failure != null && Mathf.Abs(rise) <= step && Mathf.Abs(rise) > .002f)
                        {
                            var top = Mathf.Max(previous.y, feet.y) + .002f;
                            var a = new Vector3(previous.x, top, previous.z);
                            var b = new Vector3(feet.x, top, feet.z);
                            failure = Occupied(feet, e) ?? Sweep(previous, a, e) ?? Sweep(a, b, e) ?? Sweep(b, feet, e);
                        }
                        if (failure != null) return failure;
                        e.Seconds += Vector3.Distance(previous, feet) / speed;
                        previous = feet;
                    }
                    e.Geometry.Add(previous);
                    from = destination;
                }
                return Mathf.Abs(previous.y - e.To.Feet.y) <= .01f ? null : Failure("different_landing_surface", previous);
            }
            static readonly int[] BothSides = { -1, 1 };

            Map Jump(Edge e)
            {
                var delta = e.To.Feet - e.From.Feet;
                var discriminant = jump * jump - 2 * gravity * delta.y;
                if (discriminant < 0) return Failure("jump_too_high", e.To.Feet);
                float t = (jump + Mathf.Sqrt(discriminant)) / gravity;
                var horizontal = Vector3.ProjectOnPlane(delta, Vector3.up);
                var velocity = horizontal.magnitude / t;
                e.Details["horizontalSpeed"] = velocity;
                e.Details["flightSeconds"] = t;
                if (velocity > speed) return Failure("jump_too_far", e.To.Feet);
                int n = Mathf.Max(12, Mathf.CeilToInt((horizontal.magnitude + jump * t + Mathf.Abs(delta.y)) / spacing));
                if (n > MaxLinkSamples || n + samples > MaxSamples) return Failure("sample_budget_exceeded", e.From.Feet);
                float margin = gravity * (t / n) * (t / n) / 8;
                var previous = e.From.Feet;
                for (int i = 1; i <= n; ++i)
                {
                    ++samples;
                    float fraction = (float)i / n, time = t * fraction;
                    var point = i == n ? e.To.Feet : e.From.Feet + horizontal * fraction + Vector3.up * (jump * time - .5f * gravity * time * time);
                    var issue = Occupied(previous, e, margin) ?? Sweep(previous, point, e, margin);
                    if (issue != null) return issue;
                    if (i % Mathf.Max(1, n / 20) == 0) e.Geometry.Add(point);
                    previous = point;
                }
                e.Seconds = t;
                return null;
            }

            Map NavCorners(Edge e)
            {
#if UNITY_MCP_HAS_AI
                if (world != Physics.defaultPhysicsScene) return Failure("navmesh_requires_default_physics_world", e.From.Feet);
                var filter = new NavMeshQueryFilter { agentTypeID = agentType, areaMask = areaMask };
                if (!NavMesh.SamplePosition(e.From.Feet, out var a, navSnap, filter) ||
                    !NavMesh.SamplePosition(e.To.Feet, out var b, navSnap, filter))
                    return Failure("navmesh_anchor_missing", e.From.Feet);
                var path = new NavMeshPath();
                bool found = NavMesh.CalculatePath(a.position, b.position, filter, path);
                e.Details["pathStatus"] = path.status.ToString();
                if (!found || path.status != NavMeshPathStatus.PathComplete) return Failure("incomplete_navmesh_path", e.To.Feet);
                var corners = path.corners;
                if (corners.Length > 128) return Failure("navmesh_corner_budget_exceeded", e.From.Feet);
                e.Via.AddRange(corners);
                return null;
#else
                return Failure("navmesh_module_unavailable", e.From.Feet);
#endif
            }

            sealed class Visit
            {
                internal Edge Via;
                internal double Arrival, Wait;
            }
            Dictionary<Node, Visit> Search(Node origin, double clock, bool unconditional = false, Node exclude = null, bool allowUnknown = false)
            {
                var table = new Dictionary<Node, Visit>();
                if (origin == exclude || origin.Problem != null && !(allowUnknown && Unverified(origin.Problem))) return table;
                table.Add(origin, new Visit { Arrival = clock });
                var settled = new HashSet<Node>();
                while (true)
                {
                    var next = table.Where(kv => !settled.Contains(kv.Key)).OrderBy(kv => kv.Value.Arrival).FirstOrDefault();
                    if (next.Key == null) return table;
                    settled.Add(next.Key);
                    foreach (var e in edges)
                    {
                        if (e.From != next.Key || e.To == exclude || (e.Problem != null && !(allowUnknown && Unverified(e.Problem))) ||
                            (unconditional && e.Conditional)) continue;
                        var wait = e.Wait(next.Value.Arrival);
                        var arrival = next.Value.Arrival + wait + e.Seconds;
                        if (table.TryGetValue(e.To, out var previous) && previous.Arrival <= arrival) continue;
                        table[e.To] = new Visit { Via = e, Arrival = arrival, Wait = wait };
                    }
                }
            }
            static Map Route(Dictionary<Node, Visit> table, Node goal)
            {
                var legs = new List<Map>();
                var n = goal;
                while (table[n].Via != null)
                {
                    var v = table[n];
                    var e = v.Via;
                    legs.Add(new Map { ["link"] = e.Index, ["from"] = e.From.Id, ["to"] = n.Id, ["waitSeconds"] = v.Wait,
                        ["departAt"] = table[e.From].Arrival + v.Wait, ["arriveAt"] = v.Arrival, ["conditional"] = e.Conditional });
                    n = e.From;
                }
                legs.Reverse();
                return new Map { ["arrivalTime"] = table[goal].Arrival, ["legs"] = legs };
            }
            List<Map> Itinerary(Node goal, bool unconditional, bool allowUnknown = false)
            {
                var result = new List<Map>();
                var origin = start;
                var clock = startTime;
                foreach (var node in checkpoints.Concat(new[] { goal }))
                {
                    var reached = Search(origin, clock, unconditional, allowUnknown: allowUnknown);
                    if (!reached.ContainsKey(node)) return null;
                    result.Add(Route(reached, node));
                    origin = node;
                    clock = reached[node].Arrival;
                }
                return result;
            }
        }
    }
}
#endif
