#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using Map = System.Collections.Generic.Dictionary<string, object>;
using Object = UnityEngine.Object;

namespace UnityMCP
{
    // Runs on the Editor main thread. A token is only meaningful in this scripting
    // domain. Losing the reply or reloading never makes a stale token valid.
    internal static class TeamTools
    {
        private sealed class Resource
        {
            public GameObject Root;
            public string Guid;
            public string NewPath;
            public bool Live
            {
                get
                {
                    if (NewPath != null)
                    {
                        var imported = AssetDatabase.AssetPathToGUID(NewPath);
                        if (string.IsNullOrEmpty(imported)) return true;
                        Guid = imported;
                        NewPath = null;
                    }
                    return Guid != null ? Path.Length > 0 :
                        Root && Root.scene.isLoaded && !EditorSceneManager.IsPreviewScene(Root.scene);
                }
            }
            public string Path => NewPath ?? (Guid != null ? AssetDatabase.GUIDToAssetPath(Guid) : Root.scene.path);
            public string Key => NewPath != null ? "new:" + NewPath : Guid != null ? Path : ToolRegistry.GetObjectId(Root);
            public bool Covers(Resource other)
            {
                if (NewPath != null || other.NewPath != null)
                    return string.Equals(Path, other.Path, StringComparison.OrdinalIgnoreCase);
                if (Guid != null) return Guid == other.Guid ||
                    (other.Guid == null && Path == other.Path && Path.EndsWith(".unity", StringComparison.OrdinalIgnoreCase));
                return other.Guid == null && other.Root.transform.IsChildOf(Root.transform);
            }
            public Map Snapshot()
            {
                var info = new Map { ["key"] = Key, ["path"] = Path };
                if (NewPath != null) return info;
                if (Guid != null)
                {
                    info["guid"] = Guid;
                    info["dependency"] = AssetDatabase.GetAssetDependencyHash(Path).ToString();
                    var scene = SceneManager.GetSceneByPath(Path);
                    if (scene.IsValid()) info["dirty"] = scene.isDirty;
                }
                else
                {
                    var p = Root.transform.position;
                    info["name"] = Root.name;
                    info["active"] = Root.activeInHierarchy;
                    info["dirty"] = Root.scene.isDirty;
                    info["position"] = new object[] { p.x, p.y, p.z };
                    var r = Root.transform.rotation;
                    var scale = Root.transform.localScale;
                    info["rotation"] = new object[] { r.x, r.y, r.z, r.w };
                    info["scale"] = new object[] { scale.x, scale.y, scale.z };
                    info["children"] = Root.transform.childCount;
                }
                return info;
            }
        }

        private sealed class Lease
        {
            public string Actor, Token;
            public double Until;
            public Resource[] Items;
            public bool Exclusive;
        }

        private static readonly List<Lease> Leases = new List<Lease>();
        private static readonly Queue<Map> Events = new Queue<Map>();
        private static int sequence;
        private static readonly string Domain = Guid.NewGuid().ToString("N");
        private static int edits;
        private static double Now => EditorApplication.timeSinceStartup;

        private static void Record(string actor, string action, int count)
        {
            if (Events.Count == 128) Events.Dequeue();
            Events.Enqueue(new Map { ["sequence"] = ++sequence, ["actor"] = actor,
                ["action"] = action, ["count"] = count, ["utc"] = DateTime.UtcNow.ToString("o") });
        }

        private static void Expire()
        {
            for (int i = Leases.Count - 1; i >= 0; i--)
            {
                var lease = Leases[i];
                if (lease.Until > Now && lease.Items.All(x => x.Live)) continue;
                Record(lease.Actor, "expired", lease.Items.Length);
                Leases.RemoveAt(i);
                EndExclusive(lease);
                PublishDeadline();
            }
        }

        private static void BeforeReload()
        {
            foreach (var lease in Leases) EndExclusive(lease);
        }

        private static void EndExclusive(Lease lease)
        {
            if (!lease.Exclusive) return;
            AssemblyReloadEvents.beforeAssemblyReload -= BeforeReload;
            EditorApplication.update -= Expire;
            AssetDatabase.AllowAutoRefresh();
        }

        private static string NewToken()
        {
            var bytes = new byte[32];
            using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(bytes);
            return BitConverter.ToString(bytes).Replace("-", "").ToLowerInvariant();
        }

        private static Resource Resolve(string key)
        {
            if (key == null || key.Length > 240) return null;
            if (key.StartsWith("new:Assets/", StringComparison.Ordinal))
            {
                var wanted = key.Substring(4);
                var resource = FileResource(wanted);
                return resource?.NewPath == wanted && !System.IO.File.Exists(wanted) ? resource : null;
            }
            if (key.StartsWith("Assets/", StringComparison.Ordinal) && !key.Contains("\\") &&
                !key.Any(char.IsControl) && key.Split('/').All(p => p.Length != 0 && p != "." && p != ".."))
            {
                var guid = AssetDatabase.AssetPathToGUID(key);
                if (!string.IsNullOrEmpty(guid) && AssetDatabase.GUIDToAssetPath(guid) == key && !AssetDatabase.IsValidFolder(key))
                    return new Resource { Guid = guid };
            }
            if (ObjectRefResolver.TryParseId(key, out var id) && ToolRegistry.ObjectFromId(id) is GameObject go &&
                ToolRegistry.GetObjectId(go) == key && SceneQueryTools.Editable(go.transform))
                return new Resource { Root = go };
            return null;
        }

        private static Lease Conflict(IEnumerable<Resource> targets, Lease except = null) =>
            Leases.FirstOrDefault(l => l != except && (l.Exclusive || l.Items.Any(r => targets.Any(o => r.Covers(o) || o.Covers(r)))));

        private static Map Held(Lease lease, string actor)
        {
            Record(actor, "blocked", 1);
            return ToolError.Make("RESOURCE_HELD", "Reserved by " + lease.Actor + ". Inspect team status before trying again.");
        }

        private static Resource ObjectResource(Object value)
        {
            if (!value) return null;
            if (EditorUtility.IsPersistent(value)) return Resolve(AssetDatabase.GetAssetPath(value));
            var go = value as GameObject ?? (value as Component)?.gameObject;
            return go && go.scene.IsValid() ? new Resource { Root = go } : null;
        }

        // Resolve paths through the same authoring-root rules as the operation.
        // Folders and metadata affect other assets; leave them to the global guard.
        private static Resource FileResource(string path)
        {
            if (!ProjectPathResolver.TryResolveAuthoringPath(path, false, out var full, out _)) return null;
            var canonical = ProjectPathResolver.ToAssetPath(full);
            if (string.IsNullOrEmpty(canonical) || !canonical.StartsWith("Assets/", StringComparison.Ordinal) ||
                canonical.EndsWith(".meta", StringComparison.OrdinalIgnoreCase) || System.IO.Directory.Exists(full)) return null;
            switch (System.IO.Path.GetExtension(canonical).ToLowerInvariant())
            {
                case ".cs": case ".asmdef": case ".asmref": case ".dll": case ".rsp":
                    return null;
            }
            var guid = AssetDatabase.AssetPathToGUID(canonical);
            if (!string.IsNullOrEmpty(guid)) return new Resource { Guid = guid };
            return new Resource { NewPath = canonical };
        }

        private static Map CheckTargets(Resource[] items, Lease mine)
        {
            if (items.Any(x => x == null)) return GlobalGuard(mine);
            var held = Conflict(items, mine);
            if (held != null) return Held(held, mine?.Actor ?? "unclaimed");
            if (mine != null && !items.All(x => mine.Items.Any(y => y.Covers(x))))
                return ToolError.Make("OUTSIDE_RESERVATION", "Every target must belong to this reservation.");
            return null;
        }

        private static Map GlobalGuard(Lease mine)
        {
            var other = Leases.FirstOrDefault(l => l != mine);
            return other != null ? Held(other, mine?.Actor ?? "unclaimed") :
                ToolError.Make("OUTSIDE_RESERVATION", "This operation has an unbounded write scope. Release active claims before proceeding.");
        }

        // Modal tools run off-thread. They cannot inspect Unity objects or expire
        // main-thread leases; publish a conservative snapshot for dialog writes.
        private static long lastDeadline;
        private static void PublishDeadline()
        {
            double remaining = Leases.Count == 0 ? 0 : Math.Max(0, Leases.Max(l => l.Until) - Now);
            var deadline = System.Diagnostics.Stopwatch.GetTimestamp() + (long)(remaining * System.Diagnostics.Stopwatch.Frequency);
            System.Threading.Interlocked.Exchange(ref lastDeadline, deadline);
        }

        internal static Map GuardDispatch(string name, Map args, string token, System.Reflection.MethodInfo handler, bool readOnly)
        {
            string action = ToolRegistry.GetString(args, "action");
            var owner = handler.DeclaringType;
            bool packageHandler = owner?.Assembly == typeof(ToolRegistry).Assembly;
            if (ToolRegistry.IsMainThreadFree(name, args))
            {
                bool observation = packageHandler && (
                    (name == "manage_dialog" && (action == "get" || action == "get_policy")) ||
                    (name == "manage_editor" && action == "get_state") ||
                    (name == "manage_build" && (action == "build_status" || action == "switch_status" || action == "build_report")) ||
                    (name == "manage_addressables" && action == "build_status"));
                // Test Framework is optional. Its status handler reads the recorder
                // in the package's separate TestBridge assembly.
                if (name == "run_tests" && action == "status" && handler.Name == "RunTests" &&
                    owner?.FullName == "UnityMCP.TestRunTools" && owner.Assembly.GetName().Name == "UnityMCP.TestBridge")
                    return null;
                if (!observation && (System.Diagnostics.Stopwatch.GetTimestamp() < System.Threading.Interlocked.Read(ref lastDeadline) || token != null))
                    return ToolError.Make("RESOURCE_HELD", "Release active reservations before this off-thread operation.");
                return null;
            }
            if (name == "team" && packageHandler) return null;
            Expire();
            if (Leases.Count == 0 && token == null) return null;
            var mine = token == null ? null : Leases.Find(l => l.Token == token);
            if (token != null && mine == null)
                return ToolError.Make("RESERVATION_EXPIRED", "Claim the targets again before editing.");
            var exclusive = Leases.Find(l => l.Exclusive);
            if (exclusive != null && (!packageHandler || !readOnly || name == "capture_ab" ||
                (name == "reflect" && action == "get_value") || args.ContainsKey("outputPath") || args.ContainsKey("savePath")))
                return Held(exclusive, mine?.Actor ?? "unclaimed");
            if (!packageHandler) return GlobalGuard(mine);
            if (name == "batch" || name == "scene_query_edit") return null;
            // Preview, apply, benchmark and revert resolve their targets inside the handler.
            if (name == "optimize" && action != "accept") return null;
            // Captures can write files even when their observation is read-only.
            if (readOnly && name != "capture_ab" && !(name == "reflect" && action == "get_value") &&
                !args.ContainsKey("outputPath") && !args.ContainsKey("savePath")) return null;
            switch (name)
            {
                case "manage_transform":
                    if (action == "get" || action == "local_to_world" || action == "world_to_local") return null;
                    if (action == "set" || action == "look_at" || action == "reset")
                        return CheckTargets(new[] { ObjectResource(ToolRegistry.FindGameObject(args)) }, mine);
                    break;
                case "manage_gameobject":
                    if (action == "find" || action == "get_components" || action == "get_properties") return null;
                    if (action == "destroy" || action == "set_active" || action == "set_properties" ||
                        action == "add_component" || action == "remove_component")
                        return CheckTargets(new[] { ObjectResource(ToolRegistry.FindGameObject(args)) }, mine);
                    if (action == "set_parent")
                    {
                        var moved = ObjectResource(ToolRegistry.FindGameObject(args));
                        var parentName = ToolRegistry.GetString(args, "parentName");
                        return string.IsNullOrEmpty(parentName) ? CheckTargets(new[] { moved }, mine) :
                            CheckTargets(new[] { moved, ObjectResource(GameObject.Find(parentName)) }, mine);
                    }
                    break;
                case "manage_input_actions":
                    if (action == "" || action == "query" || action == "validate") return null;
                    return CheckTargets(new[] { FileResource(ToolRegistry.GetString(args, "path")) }, mine);
                case "navigation":
                    if (action == "agents" || action == "route") return null;
                    var anchor = ObjectResource(ToolRegistry.FindGameObject(args));
                    if (action == "apply_link" || action == "preview_link") return CheckTargets(new[] { anchor }, mine);
                    if (action == "apply_surface" || action == "preview_surface")
                    {
                        var valid = AuthoringAssets.TryResolveNewAssetPath(ToolRegistry.GetString(args, "assetPath"), ".asset",
                            "assetPath", out var path, out _);
                        return CheckTargets(new[] { anchor, valid ? FileResource(path) : null }, mine);
                    }
                    break;
                case "manage_asset":
                    if (action == "find" || action == "get_info" || action == "get_dependencies") return null;
                    if (action == "copy") return CheckTargets(new[] { FileResource(ToolRegistry.GetString(args, "destination")) }, mine);
                    if (action == "delete" || action == "import")
                        return CheckTargets(new[] { FileResource(ToolRegistry.GetString(args, "path")) }, mine);
                    if (action == "move") return CheckTargets(new[] { FileResource(ToolRegistry.GetString(args, "path")),
                        FileResource(ToolRegistry.GetString(args, "destination")) }, mine);
                    break;
                case "edit_script":
                case "apply_text_edits":
                    if (ProjectPathResolver.TryResolveExistingFileForWrite(ToolRegistry.GetString(args, "path"),
                        out _, out var assetPath, out _, out _) && assetPath.StartsWith("Assets/", StringComparison.Ordinal))
                        return CheckTargets(new[] { FileResource(assetPath) }, mine);
                    break;
                case "manage_script":
                    if (action == "read" || action == "list") return null;
                    // Compilation and assembly reload invalidate every lease.
                    break;
                case "manage_scene":
                    if (action == "get_hierarchy" || action == "get_open_scenes") return null;
                    break;
                case "manage_editor":
                    if (action == "get_authoring_root" || action == "is_compiling" || action == "get_project_info") return null;
                    break;
                case "run_tests":
                    if (action == "" || action == "list") return null;
                    break;
                case "manage_capabilities":
                    if (action == "get") return null;
                    break;
            }
            return GlobalGuard(mine);
        }

        internal static Map Guard(Map args, IEnumerable<Object> targets)
        {
            Expire();
            bool explicitToken = args.TryGetValue("teamToken", out var value);
            if (!explicitToken && Leases.Count == 0) return null;
            var mine = explicitToken ? Leases.Find(l => l.Token == value as string) : null;
            if (explicitToken && mine == null)
                return ToolError.Make("RESERVATION_EXPIRED", "Claim the targets again before editing.");
            return CheckTargets(targets.Select(ObjectResource).ToArray(), mine);
        }

        internal static void RecordEdit(Map args, int count)
        {
            edits++;
            if (args.TryGetValue("teamToken", out var token))
            {
                var lease = Leases.Find(l => l.Token == token as string);
                if (lease != null) Record(lease.Actor, "applied", count);
            }
        }

        private static Map Check()
        {
            var scenes = EditorBuildSettings.scenes.Where(s => s.enabled).ToArray();
            var missing = scenes.Where(s => string.IsNullOrEmpty(AssetDatabase.AssetPathToGUID(s.path)) ||
                AssetDatabase.GetMainAssetTypeAtPath(s.path) != typeof(SceneAsset)).Select(s => s.path).ToArray();
            var dirty = Enumerable.Range(0, SceneManager.sceneCount).Select(SceneManager.GetSceneAt)
                .Where(s => s.isDirty).Select(s => s.path).ToArray();
            return new Map { ["platform"] = EditorUserBuildSettings.activeBuildTarget.ToString(),
                ["enabledScenes"] = scenes.Length, ["missing"] = missing.Take(16).ToArray(), ["missingCount"] = missing.Length,
                ["dirty"] = dirty.Take(16).ToArray(), ["dirtyCount"] = dirty.Length,
                ["compilationFailed"] = EditorUtility.scriptCompilationFailed,
                ["clean"] = scenes.Length > 0 && missing.Length == 0 && dirty.Length == 0 && !EditorUtility.scriptCompilationFailed };
        }

        [MCPTool("team", Description = "Reserve scene subtrees or assets for Editor edits, share inspections and audit activity.",
            Details = "Use an actor label. claim or inspect takes resources (1–16 string GameObject IDs or exact Assets/ paths). Keep the claim token private. Pass teamToken on a scoped Editor edit or batch and token to renew or release. Unclassified and global writes wait for all claims to end. check reviews enabled build scenes, unsaved scenes and compile errors. since is a prior revision. Domain reload drops all leases.",
            Tags = new[] { "editor", "control" }, StrictParameters = true)]
        [MCPParam("action", Required = true, EnumValues = new[] { "status", "claim", "renew", "release", "inspect", "check", "history" })]
        [MCPParam("actor", Required = true)]
        [MCPParam("exclusive", Type = "boolean", Description = "Claim the whole Editor during a saved-file transaction.")]
        [MCPParam("resources", Type = "array", ItemType = "string")]
        [MCPParam("ttlSeconds", Type = "integer")]
        [MCPParam("token")]
        [MCPParam("since")]
        [MCPParam("filterActor")]
        [MCPParam("offset", Type = "integer", Description = "Status page offset. Up to four claims at a time.")]
        internal static object Run(Map args)
        {
            string actor = args.TryGetValue("actor", out var label) ? label as string : null;
            if (actor == null || !Regex.IsMatch(actor, @"\A[A-Za-z0-9_.-]{1,48}\z"))
                return ToolError.InvalidArgs("Use an actor label of 1–48 letters, digits, dot, underscore or dash.");
            var action = ToolRegistry.GetString(args, "action");
            Expire();
            if (action == "history")
            {
                var filter = ToolRegistry.GetString(args, "filterActor", "");
                return new Map { ["lastSequence"] = sequence, ["evicted"] = sequence - Events.Count,
                    ["events"] = Events.Where(e => filter == "" || Equals(e["actor"], filter)).ToArray() };
            }
            if (action == "status")
            {
                var filter = ToolRegistry.GetString(args, "filterActor", "");
                var offset = ToolRegistry.GetInt(args, "offset");
                if (offset < 0 || offset > 32) return ToolError.InvalidArgs("Use an offset from 0 to 32.");
                var page = Leases.Where(l => filter == "" || l.Actor == filter).ToArray();
                return new Map { ["universalReservations"] = true, ["total"] = page.Length, ["offset"] = offset, ["more"] = page.Length > offset+4,
                    ["claims"] = page.Skip(offset).Take(4).Select(l => new Map { ["actor"] = l.Actor,
                    ["exclusive"] = l.Exclusive, ["remainingSeconds"] = Math.Max(0, l.Until - Now), ["resources"] = l.Items.Select(x => x.Key).ToArray() }).ToArray() };
            }
            int ttl = ToolRegistry.GetInt(args, "ttlSeconds", 60);
            if (ttl < 1 || ttl > 600) return ToolError.InvalidArgs("ttlSeconds must be 1–600.");
            if (action == "release" || action == "renew")
            {
                var lease = Leases.Find(l => l.Actor == actor && l.Token == ToolRegistry.GetString(args, "token"));
                if (lease == null) return ToolError.Make("RESERVATION_EXPIRED", "Unknown or expired actor and token.");
                if (action == "release")
                {
                    Leases.Remove(lease);
                    EndExclusive(lease);
                }
                else lease.Until = Now + ttl;
                PublishDeadline();
                Record(actor, action, lease.Items.Length);
                return new Map { ["success"] = true };
            }
            if (!SceneAuthoringPlan.Stable) return ToolError.NotSupported("Wait for stable Edit mode.");
            if (action == "claim" && ToolRegistry.GetBool(args, "exclusive"))
            {
                if (args.ContainsKey("resources")) return ToolError.InvalidArgs("Exclusive claims cover the whole Editor.");
                if (Leases.Count > 0) return Held(Leases[0], actor);
                var lease = new Lease { Actor = actor, Token = NewToken(), Exclusive = true,
                    Items = Array.Empty<Resource>(), Until = Now + ttl };
                AssetDatabase.DisallowAutoRefresh();
                AssemblyReloadEvents.beforeAssemblyReload += BeforeReload;
                EditorApplication.update += Expire;
                Leases.Add(lease);
                PublishDeadline();
                Record(actor, action, 1);
                return new Map { ["token"] = lease.Token, ["exclusive"] = true, ["ttlSeconds"] = ttl };
            }
            Map snapshot;
            if (action == "check") snapshot = Check();
            else
            {
                if (action != "claim" && action != "inspect") return ToolError.InvalidArgs("Unknown team action.");
                if (!args.TryGetValue("resources", out var raw) || !(raw is List<object> keys) || keys.Count == 0 ||
                    keys.Count > 16 || keys.Distinct().Count() != keys.Count)
                    return ToolError.InvalidArgs("Supply 1–16 distinct resource strings.");
                var items = keys.Select(k => Resolve(k as string)).ToArray();
                if (items.Any(i => i == null)) return ToolError.InvalidArgs("Use exact asset paths, new:Assets/ paths for future files, or loaded GameObject ID strings.");
                if (action == "claim")
                {
                    var held = Conflict(items);
                    if (held != null) return Held(held, actor);
                    if (Leases.Count >= 32) return ToolError.Make("TEAM_FULL", "Release unused reservations first.");
                    var lease = new Lease { Actor = actor, Token = NewToken(), Items = items, Until = Now + ttl };
                    Leases.Add(lease);
                    PublishDeadline();
                    Record(actor, action, items.Length);
                    return new Map { ["token"] = lease.Token, ["ttlSeconds"] = ttl };
                }
                snapshot = new Map { ["resources"] = items.Select(i => i.Snapshot()).ToList() };
            }
            Record(actor, action, 1);
            string revision = SceneAuthoringPlan.Hash(new Map { ["snapshot"] = snapshot, ["domain"] = Domain, ["edits"] = edits });
            return Equals(args.TryGetValue("since", out var since) ? since : null, revision)
                ? new Map { ["revision"] = revision, ["unchanged"] = true }
                : new Map { ["revision"] = revision, ["snapshot"] = snapshot };
        }
    }
}
#endif
