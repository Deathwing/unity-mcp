using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using UnityEngine;
using UnityEngine.SceneManagement;
using Row = System.Collections.Generic.Dictionary<string, object>;

namespace UnityMCP.Runtime
{
    // Structural evidence only. Never invoke game scripts or custom inspectors.
    internal static class PlayerWorld
    {
        public const string Description = "Survey gameplay objects. Optional scene, actor, destination or seek:goal|pickup. verify watches an exact active-state path. multi:true tracks candidates. memory:true adds build and landmark evidence. No input.";
        const int Limit = 12000;
        const int PathLimit = 384;
        // Token boundaries keep Aggregate, Keyboard and PlayerCameraRig from
        // becoming automatic waypoints or actors via substring matching.
        static readonly Regex Words = new Regex(@"[A-Z]+(?=[A-Z][a-z]|[^A-Za-z]|$)|[A-Z]?[a-z]+");
        static readonly string[] Goals = { "exit", "goal", "portal", "finish", "checkpoint", "door", "gate", "destination", "objective", "beacon", "waypoint" };
        static readonly string[] Pickups = { "pickup", "collect", "collectible", "coin", "gem", "key", "treasure" };
        static readonly string[] Switches = { "switch", "lever", "plate", "pedal", "trigger", "pad" };
        static readonly string[] Hazards = { "hazard", "lava", "spike", "spikes", "trap", "enemy", "danger" };
        static string Match(string name, string[] terms)
        {
            foreach (Match word in Words.Matches(name))
                if (terms.Contains(word.Value, StringComparer.OrdinalIgnoreCase)) return word.Value;
            return null;
        }

        // Keep replay assertions small even with several long paths. Include
        // identities and positions as well as which child indicators are active.
        static string Digest(object data)
        {
            using (var hash = SHA256.Create())
                return BitConverter.ToString(hash.ComputeHash(Encoding.UTF8.GetBytes(MiniJSON.Serialize(data))))
                    .Replace("-", "").ToLowerInvariant();
        }

        // Stable across launches of this build. Do not include process IDs or
        // object handles. Actor position and indicator state are checked separately.
        static string Shape(GameObject go, bool includePosition)
        {
            var t = go.transform;
            var evidence = new List<object> { go.scene.path, go.layer, go.tag,
                go.GetComponents<Component>().Select(c => c ? c.GetType().FullName : null).ToArray() };
            if (includePosition)
            {
                var p = t.localPosition;
                evidence.Add(new[] { p.x, p.y, p.z });
            }
            for (int i = 0; i < t.childCount; i++) evidence.Add(t.GetChild(i).name);
            return Digest(evidence);
        }

        internal static object Read(Row args)
        {
            string Selector(string key)
            {
                if (!args.TryGetValue(key, out var raw)) return null;
                if (!(raw is string value) || string.IsNullOrWhiteSpace(value) || value.Length > PathLimit ||
                    (key != "scene" && value[0] != '/'))
                    throw new PlayerCommandException("INVALID_ARGS", "Use an exact nonempty scene name and /paths of up to 384 characters.");
                return value;
            }
            if (args.Keys.Any(k => k != PlayerArgs.TimeoutKey && k != "scene" && k != "actor" && k != "destination" && k != "seek" && k != "verify" && k != "multi" && k != "memory"))
                throw new PlayerCommandException("INVALID_ARGS", "Expected scene, actor, destination, seek, verify, multi or memory.");
            string scope = Selector("scene"), actor = Selector("actor"), target = Selector("destination");
            string verify = Selector("verify");
            if (args.TryGetValue("multi", out var rawMulti) && (!(rawMulti is bool) || verify == null))
                throw new PlayerCommandException("INVALID_ARGS", "multi requires a boolean and a verify path.");
            bool multi = rawMulti is bool enabled && enabled;
            if (args.TryGetValue("memory", out var rawMemory) && (!(rawMemory is bool) || !multi))
                throw new PlayerCommandException("INVALID_ARGS", "memory requires a boolean and multi:true.");
            bool memory = rawMemory is bool remember && remember;
            string seek = null;
            if (args.TryGetValue("seek", out var mode))
            {
                seek = mode as string;
                if (target != null || (seek != "goal" && seek != "pickup"))
                    throw new PlayerCommandException("INVALID_ARGS", "Use seek:goal or seek:pickup instead of destination.");
            }
            var actors = new List<Row>();
            var targets = new List<Row>();
            var candidates = new List<Row>();
            var alternatives = new List<Row>();
            int markerCount = 0, alternativeCount = 0;
            Row marker = null;
            int visited = 0, omitted = 0, actorCount = 0, targetCount = 0, matchingScenes = 0;
            bool incomplete = false;
            var sceneNames = new HashSet<string>(StringComparer.Ordinal);
            var paths = new HashSet<(string scene, string path)>();
            var duplicates = new HashSet<(string scene, string path)>();
            var work = new Stack<(Transform node, string parent, int depth)>();
            var components = new List<Component>();
            for (int i = 0; i < SceneManager.sceneCount; i++)
            {
                Scene scene = SceneManager.GetSceneAt(i);
                if (!scene.isLoaded || (scope != null && scene.name != scope)) continue;
                matchingScenes++;
                // A name cannot distinguish two additive loads of the same scene.
                if (!sceneNames.Add(scene.name)) incomplete = true;
                if (scene.rootCount > Limit - visited) { incomplete = true; break; }
                var roots = scene.GetRootGameObjects();
                for (int n = roots.Length - 1; n >= 0; n--) work.Push((roots[n].transform, "", 0));
                while (work.Count > 0)
                {
                    if (visited >= Limit) { incomplete = true; break; }
                    var (node, parent, depth) = work.Pop();
                    visited++;
                    if (!node || (verify == null && !node.gameObject.activeInHierarchy)) continue;
                    var go = node.gameObject;
                    string path = parent + "/" + go.name.Replace("~", "~0").Replace("/", "~1");
                    if (depth > 96 || path.Length > PathLimit || scene.name.Length > 160) { incomplete = true; continue; }
                    if (node.childCount > Limit - visited - work.Count) { incomplete = true; break; }
                    for (int j = node.childCount - 1; j >= 0; j--) work.Push((node.GetChild(j), path, depth + 1));
                    // Track the caller's exact outcome even when inactive or under
                    // an inactive parent. Never interpret its name as an objective.
                    if (verify != null)
                    {
                        if (!paths.Add((scene.name, path))) duplicates.Add((scene.name, path));
                        if (path == verify)
                        {
                            markerCount++;
                            marker = new Row {
                                ["id"] = JsonValue.ObjectId(go), ["scene"] = scene.name,
                                ["path"] = path, ["active"] = go.activeInHierarchy
                            };
                            if (memory && markerCount == 1) marker["shape"] = Shape(go, true);
                            continue;
                        }
                    }
                    if (node is RectTransform || !go.activeInHierarchy) continue;
                    if (verify == null && seek != null && !paths.Add((scene.name, path))) duplicates.Add((scene.name, path));
                    var pos = node.position;
                    if (float.IsInfinity(pos.sqrMagnitude) || float.IsNaN(pos.sqrMagnitude)) { incomplete = true; continue; }
                    string lower = go.name.ToLowerInvariant();
                    go.GetComponents(components);
                    bool Has(string type) => components.Exists(c => c && c.GetType().FullName == type);
                    bool tag = go.CompareTag("Player");
                    bool controller = Has("UnityEngine.CharacterController") || Has("UnityEngine.InputSystem.PlayerInput") ||
                        components.Exists(c => c && (c.GetType().Name == "PlayerController" || c.GetType().Name == "PlayerMotor"));
                    bool player = tag || controller || lower == "player" || lower == "hero" || lower == "avatar";
                    bool isActor = actor != null ? path == actor : player;
                    bool finish = go.CompareTag("Finish");
                    string hazard = Match(go.name, Hazards), goalName = Match(go.name, Goals), pickupName = Match(go.name, Pickups);
                    string switchName = verify != null ? Match(go.name, Switches) : null;
                    // A named GateKey or DoorSwitch is a possible interaction,
                    // whereas ExitTrigger may just be the goal itself.
                    if (verify != null && !finish && (pickupName != null ||
                        (switchName != null && !switchName.Equals("trigger", StringComparison.OrdinalIgnoreCase))))
                        goalName = null;
                    string role = player ? "actor" :
                        hazard != null ? "potentialHazard" :
                        finish || goalName != null ? "potentialGoal" :
                        pickupName != null ? "potentialPickup" :
                        switchName != null ? "potentialSwitch" :
                        Has("UnityEngine.Rigidbody") || Has("UnityEngine.Rigidbody2D") ? "body" : null;
                    bool isTarget = target != null ? path == target :
                        seek == "goal" ? role == "potentialGoal" : seek == "pickup" && role == "potentialPickup";
                    if (!isActor && !isTarget && role == null) continue;
                    var row = new Row {
                        ["id"] = JsonValue.ObjectId(go), ["scene"] = scene.name, ["path"] = path,
                        ["position"] = new[] { pos.x, pos.y, pos.z }, ["role"] = role ?? "selected",
                        ["evidence"] = tag ? "Player tag" : controller ? "controller" : player ? "actor name" :
                            hazard != null ? "hazard name: " + hazard : finish ? "Finish tag" :
                            goalName != null ? "goal name: " + goalName : pickupName != null ? "pickup name: " + pickupName :
                            switchName != null ? "switch name: " + switchName :
                            role == "body" ? "rigidbody" : "explicit path"
                    };
                    if (memory && ((isActor && actorCount == 0) || (isTarget && targetCount == 0)))
                        row["shape"] = Shape(go, !isActor);
                    if (isActor) { actorCount++; if (actors.Count < 4) actors.Add(row); }
                    if (isTarget) { targetCount++; if (targets.Count < 4) targets.Add(row); }
                    if (verify != null && !isActor && !isTarget && (role == "potentialPickup" || role == "potentialSwitch"))
                    {
                        alternativeCount++;
                        if (alternatives.Count < 4)
                        {
                            int activeChildren = 0;
                            var ids = multi ? new List<string>() : null;
                            var activeIds = multi ? new List<string>() : null;
                            var indicators = memory ? new List<int>() : null;
                            for (int j = 0; j < node.childCount; j++)
                            {
                                var child = node.GetChild(j).gameObject;
                                string id = multi ? JsonValue.ObjectId(child) : null;
                                ids?.Add(id);
                                if (!child.activeInHierarchy) continue;
                                activeChildren++;
                                activeIds?.Add(id);
                                indicators?.Add(j);
                            }
                            row["activeChildren"] = activeChildren;
                            if (multi)
                            {
                                row["childrenHash"] = Digest(ids);
                                row["activeHash"] = Digest(activeIds);
                            }
                            if (memory)
                            {
                                row["shape"] = Shape(go, true);
                                row["indicators"] = Digest(indicators);
                            }
                            alternatives.Add(row);
                        }
                    }
                    if (candidates.Count < 24) candidates.Add(row); else omitted++;
                }
                if (work.Count > 0) break;
            }
            bool Ambiguous(Row row) => duplicates.Contains(((string)row["scene"], (string)row["path"]));
            bool ambiguous = actors.Any(Ambiguous) || targets.Any(Ambiguous) || alternatives.Any(Ambiguous);
            if (ambiguous) incomplete = true;
            Row chosen = actorCount == 1 && !incomplete ? actors[0] : null;
            Row goal = targetCount == 1 && !incomplete ? targets[0] : null;
            var result = new Row {
                ["visited"] = visited, ["complete"] = !incomplete, ["scenes"] = matchingScenes,
                ["guardedKeys"] = true,
                ["candidates"] = candidates, ["omittedCandidates"] = omitted,
                ["actorCount"] = actorCount, ["destinationCount"] = targetCount,
                ["actor"] = chosen, ["destination"] = goal, ["actorCandidates"] = actors,
                ["paused"] = Time.timeScale == 0, ["frame"] = Time.frameCount
            };
            if (seek != null)
            {
                result["seek"] = seek;
                result["destinationCandidates"] = targets;
                result["ambiguousPaths"] = ambiguous;
            }
            if (verify != null)
            {
                var proof = new Row {
                    ["markerCount"] = markerCount, ["marker"] = markerCount == 1 && !incomplete ? marker : null,
                    ["candidateCount"] = alternativeCount,
                    ["candidate"] = alternativeCount == 1 && !incomplete ? alternatives[0] : null
                };
                if (memory) proof["buildGuid"] = Application.buildGUID;
                if (multi)
                {
                    alternatives.Sort((a,b) => string.CompareOrdinal((string)a["path"], (string)b["path"]));
                    proof["candidates"] = alternatives;
                    // A partial list must never serve as replay evidence.
                    if (!incomplete && alternatives.Count == alternativeCount)
                        proof["candidatesHash"] = Digest(alternatives);
                }
                result["verification"] = proof;
                result["interactionCandidates"] = alternatives;
            }
            if (chosen != null && goal != null)
            {
                var a = (float[])chosen["position"];
                var b = (float[])goal["position"];
                result["distance"] = Math.Sqrt(Enumerable.Range(0, 3).Sum(k => Math.Pow((double)a[k] - b[k], 2)));
            }
            return result;
        }
    }
}
