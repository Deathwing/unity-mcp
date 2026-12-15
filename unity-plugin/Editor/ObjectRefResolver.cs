// ObjectRefResolver — one way to hand a Unity object to a tool and one way to
// get its identity back (borrowed from the pipeline package's ObjectRef /
// AuthoringResult pair).
//
// Input: a `target` handle — an object {globalId | assetPath/path | guid (+fileId)
// | instanceId | hierarchyPath | name} or a plain string classified by shape:
//   "GlobalObjectId_V1-…"  → globalId (stable across domain reloads AND sessions)
//   "/Root/Child"          → hierarchyPath (leading slash)
//   "123456" / "-42"       → instanceId
//   32 hex chars           → asset guid
//   "Assets/…", "Packages/…", or anything with a file extension that the
//                            AssetDatabase knows → assetPath
//   otherwise              → GameObject name (active first, then any loaded scene)
// Output: Describe(obj) → {type, name, instanceId, globalId, hierarchyPath?,
// scene?, assetPath?, guid?, fileId?} so the next call can reference it by the
// handle that survives what the agent is about to do.

#if UNITY_EDITOR

using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

using UnityEditor;

using UnityEngine;
using UnityEngine.SceneManagement;

namespace UnityMCP
{
    internal sealed class ObjectHandle
    {
        public string GlobalId;
        public string AssetPath;
        public string Guid;
        public long? FileId;
        public long? InstanceId;
        public string HierarchyPath;
        public string Name;
        /// <summary>Which field the handle was classified into (for error messages).</summary>
        public string Kind = "";

        public bool IsEmpty =>
            GlobalId == null && AssetPath == null && Guid == null && InstanceId == null && HierarchyPath == null && Name == null;

        public override string ToString() => Kind.Length > 0 ? $"{Kind}:{Describe()}" : Describe();

        private string Describe() =>
            GlobalId ?? AssetPath ?? (Guid != null ? Guid + (FileId.HasValue ? "@" + FileId : "") : null) ??
            (InstanceId.HasValue ? InstanceId.Value.ToString() : null) ?? HierarchyPath ?? Name ?? "";
    }

    internal static class ObjectRefResolver
    {
        private static readonly Regex GuidPattern = new Regex("^[0-9a-fA-F]{32}$", RegexOptions.Compiled);
        private static readonly Regex IntPattern = new Regex("^-?[0-9]+$", RegexOptions.Compiled);

        // ── Parsing (pure) ─────────────────────────────────────────────

        /// <summary>Classify a raw handle value. Pure: never touches the AssetDatabase (see <see cref="Resolve"/> for the asset-vs-name tie-break).</summary>
        public static ObjectHandle ParseHandle(object raw)
        {
            var h = new ObjectHandle();
            if (raw == null) return h;

            if (raw is Dictionary<string, object> d)
            {
                h.GlobalId = Str(d, "globalId");
                h.AssetPath = Str(d, "assetPath") ?? Str(d, "path");
                h.Guid = Str(d, "guid");
                h.HierarchyPath = Str(d, "hierarchyPath");
                h.Name = Str(d, "name");
                if (d.TryGetValue("fileId", out var f) && f != null && long.TryParse(f.ToString(), out var fileId)) h.FileId = fileId;
                var idRaw = d.TryGetValue("instanceId", out var i1) ? i1 : d.TryGetValue("instanceID", out var i2) ? i2 : null;
                if (idRaw != null && TryParseId(idRaw.ToString(), out var id)) h.InstanceId = id;
                h.Kind = h.GlobalId != null ? "globalId" : h.AssetPath != null ? "assetPath" : h.Guid != null ? "guid"
                    : h.InstanceId.HasValue ? "instanceId" : h.HierarchyPath != null ? "hierarchyPath" : h.Name != null ? "name" : "";
                return h;
            }

            var s = raw is double dbl ? ((long)dbl).ToString() : raw.ToString().Trim();
            if (s.Length == 0) return h;
            if (s.StartsWith("GlobalObjectId_V1-", StringComparison.Ordinal)) { h.GlobalId = s; h.Kind = "globalId"; return h; }
            if (s.StartsWith("/", StringComparison.Ordinal)) { h.HierarchyPath = s; h.Kind = "hierarchyPath"; return h; }
            if (IntPattern.IsMatch(s) && TryParseId(s, out var id2)) { h.InstanceId = id2; h.Kind = "instanceId"; return h; }
            if (GuidPattern.IsMatch(s)) { h.Guid = s; h.Kind = "guid"; return h; }
            var slashed = s.Replace('\\', '/');
            if (slashed.StartsWith("Assets/", StringComparison.Ordinal) || slashed.StartsWith("Packages/", StringComparison.Ordinal))
            {
                h.AssetPath = slashed; h.Kind = "assetPath"; return h;
            }
            // "Player.001" is a plausible scene name and "Materials/Floor.mat" a plausible
            // asset path: keep both and let Resolve decide with the AssetDatabase.
            h.Name = s;
            if (LooksLikeAssetPath(slashed)) h.AssetPath = slashed;
            h.Kind = h.AssetPath != null ? "assetPathOrName" : "name";
            return h;
        }

        /// <summary>
        /// Instance/entity id text → long. On 6000.5+ ids are EntityId.ToULong
        /// values that may exceed long.MaxValue; those round-trip through an
        /// unchecked cast (ToolRegistry.ObjectFromId casts back to ulong).
        /// </summary>
        internal static bool TryParseId(string s, out long id)
        {
            id = 0;
            if (string.IsNullOrEmpty(s)) return false;
            s = s.Trim();
            if (long.TryParse(s, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out id)) return true;
            if (ulong.TryParse(s, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var u)) { id = unchecked((long)u); return true; }
            return false;
        }

        /// <summary>Has a file extension and no leading slash — a candidate asset path.</summary>
        internal static bool LooksLikeAssetPath(string s)
        {
            if (string.IsNullOrEmpty(s) || s.StartsWith("/", StringComparison.Ordinal)) return false;
            var lastSlash = s.LastIndexOf('/');
            var lastDot = s.LastIndexOf('.');
            return lastDot > lastSlash + 0 && lastDot < s.Length - 1 && lastDot > 0;
        }

        private static string Str(Dictionary<string, object> d, string key) =>
            d.TryGetValue(key, out var v) && v != null && v.ToString().Length > 0 ? v.ToString() : null;

        // ── Resolution (main thread) ──────────────────────────────────

        /// <summary>
        /// Resolve the `target` argument when present, else the legacy
        /// `instanceId` / `assetPath` / `name` arguments — exactly the order
        /// <see cref="ToolRegistry.FindGameObject"/> used before. Returns a
        /// structured OBJECT_NOT_FOUND error naming what was tried.
        /// </summary>
        public static bool TryResolve(Dictionary<string, object> args, out UnityEngine.Object obj, out Dictionary<string, object> error)
        {
            obj = null;
            error = null;
            var tried = new List<string>();

            if (args != null && args.TryGetValue("target", out var raw) && raw != null)
            {
                var handle = ParseHandle(raw);
                if (handle.IsEmpty)
                {
                    error = ToolError.InvalidArgs("target must be an object handle ({globalId|assetPath|guid|instanceId|hierarchyPath|name}) or a string.");
                    return false;
                }
                obj = Resolve(handle, out var why);
                if (obj != null) return true;
                tried.Add(handle.ToString() + (why != null ? $" ({why})" : ""));
            }

            if (args != null)
            {
                var legacy = new ObjectHandle();
                if (args.TryGetValue("instanceId", out var idRaw) && idRaw != null && TryParseId(idRaw.ToString(), out var id) && id != 0)
                    legacy.InstanceId = id;
                var assetPath = ToolRegistry.GetString(args, "assetPath");
                if (!string.IsNullOrEmpty(assetPath)) legacy.AssetPath = assetPath;
                var name = ToolRegistry.GetString(args, "name");
                if (!string.IsNullOrEmpty(name)) legacy.Name = name;
                if (!legacy.IsEmpty)
                {
                    obj = Resolve(legacy, out var why);
                    if (obj != null) return true;
                    tried.Add(legacy.ToString() + (why != null ? $" ({why})" : ""));
                }
            }

            error = ToolError.NotFound("Object", tried,
                tried.Count == 0
                    ? "Pass target ({globalId|assetPath|guid|instanceId|hierarchyPath|name} or a string), or the legacy instanceId/name/assetPath."
                    : "Check the handle with find_scene_objects / manage_gameobject find; prefer the globalId a previous result returned — it survives domain reloads.");
            return false;
        }

        /// <summary>Resolve one handle to a live object (null + reason when not found).</summary>
        public static UnityEngine.Object Resolve(ObjectHandle h, out string reason)
        {
            reason = null;
            if (h == null || h.IsEmpty) { reason = "empty handle"; return null; }

            if (h.GlobalId != null)
            {
                if (GlobalObjectId.TryParse(h.GlobalId, out var gid))
                {
                    var o = GlobalObjectId.GlobalObjectIdentifierToObjectSlow(gid);
                    if (o != null) return o;
                    reason = gid.assetGUID.Empty()
                        ? "globalId belongs to an object in an UNSAVED scene (no scene GUID) and cannot resolve — save the scene, or address it by hierarchyPath / instanceId"
                        : "globalId does not resolve (object destroyed, or its scene/asset is not loaded)";
                }
                else reason = "malformed globalId";
                return null;
            }

            if (h.InstanceId.HasValue)
            {
                var o = ToolRegistry.ObjectFromId(h.InstanceId.Value);
                if (o != null) return o;
                reason = "no object with that instanceId (ids change on domain reload — use globalId)";
                return null;
            }

            if (h.Guid != null)
            {
                var path = AssetDatabase.GUIDToAssetPath(h.Guid);
                if (string.IsNullOrEmpty(path)) { reason = "unknown asset guid"; return null; }
                if (h.FileId.HasValue)
                {
                    foreach (var sub in AssetLoadSafety.LoadAllAssetsOrMain(path))
                    {
                        if (sub != null && AssetDatabase.TryGetGUIDAndLocalFileIdentifier(sub, out _, out long fid) && fid == h.FileId.Value)
                            return sub;
                    }
                }
                var main = AssetDatabase.LoadMainAssetAtPath(path);
                if (main != null) return main;
                reason = "asset at that guid could not be loaded";
                return null;
            }

            if (h.HierarchyPath != null)
            {
                var go = FindByHierarchyPath(h.HierarchyPath);
                if (go != null) return go;
                reason = "no GameObject at that hierarchy path in the loaded scenes";
                return null;
            }

            if (h.AssetPath != null)
            {
                var main = AssetDatabase.LoadMainAssetAtPath(h.AssetPath);
                if (main != null) return main;
                if (h.Name == null) { reason = "no asset at that path"; return null; }
                // fall through: it was only a candidate asset path
            }

            if (h.Name != null)
            {
                var go = GameObject.Find(h.Name) ?? FindByHierarchyPath(h.Name) ?? FindByNameIncludingInactive(h.Name);
                if (go != null) return go;
                reason = h.AssetPath != null ? "neither an asset at that path nor a GameObject with that name" : "no GameObject with that name in the loaded scenes";
            }
            return null;
        }

        /// <summary>"/Root/Child/Leaf" (leading slash optional) across all loaded scenes, including inactive objects.</summary>
        public static GameObject FindByHierarchyPath(string path)
        {
            if (string.IsNullOrEmpty(path)) return null;
            var trimmed = path.TrimStart('/');
            var active = GameObject.Find(trimmed);
            if (active != null) return active;
            var segments = trimmed.Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length == 0) return null;
            for (var i = 0; i < SceneManager.sceneCount; i++)
            {
                var scene = SceneManager.GetSceneAt(i);
                if (!scene.isLoaded) continue;
                foreach (var root in scene.GetRootGameObjects())
                {
                    if (root.name != segments[0]) continue;
                    var current = root.transform;
                    var ok = true;
                    for (var s = 1; s < segments.Length && ok; s++)
                    {
                        Transform next = null;
                        for (var c = 0; c < current.childCount; c++)
                        {
                            var child = current.GetChild(c);
                            if (child.name == segments[s]) { next = child; break; }
                        }
                        if (next == null) ok = false; else current = next;
                    }
                    if (ok) return current.gameObject;
                }
            }
            return null;
        }

        /// <summary>First GameObject named <paramref name="name"/> in the loaded scenes, inactive ones included (depth-first, scene order).</summary>
        public static GameObject FindByNameIncludingInactive(string name)
        {
            if (string.IsNullOrEmpty(name) || name.IndexOf('/') >= 0) return null;
            for (var i = 0; i < SceneManager.sceneCount; i++)
            {
                var scene = SceneManager.GetSceneAt(i);
                if (!scene.isLoaded) continue;
                foreach (var root in scene.GetRootGameObjects())
                {
                    var hit = FindInChildren(root.transform, name);
                    if (hit != null) return hit.gameObject;
                }
            }
            return null;
        }

        private static Transform FindInChildren(Transform t, string name)
        {
            if (t.name == name) return t;
            for (var c = 0; c < t.childCount; c++)
            {
                var hit = FindInChildren(t.GetChild(c), name);
                if (hit != null) return hit;
            }
            return null;
        }

        // ── Identity output ───────────────────────────────────────────

        /// <summary>The structured OBJECT_NOT_FOUND envelope for a call whose GameObject lookup failed (reports what was tried).</summary>
        public static Dictionary<string, object> NotFound(Dictionary<string, object> args)
        {
            TryResolve(args, out _, out var error);
            return error ?? ToolError.NotFound("GameObject", null, "Pass target (globalId / '/hierarchy/path' / instanceId / name) or the legacy name/instanceId.");
        }

        /// <summary>Leading-slash hierarchy path ("/Root/Child"), matching find_scene_objects' path= syntax.</summary>
        public static string HierarchyPath(GameObject go) => go == null ? null : "/" + ToolRegistry.GetGameObjectPath(go);

        /// <summary>Identity block for a result: everything the agent needs to reference this object in the next call.</summary>
        public static Dictionary<string, object> Describe(UnityEngine.Object obj)
        {
            if (obj == null) return null;
            var d = new Dictionary<string, object>
            {
                { "type", obj.GetType().Name },
                { "name", obj.name },
                { "instanceId", ToolRegistry.GetObjectId(obj) }
            };
            var go = obj as GameObject ?? (obj as Component)?.gameObject;
            // GlobalObjectId only round-trips for assets and for objects in a SAVED
            // scene (an untitled scene has no GUID, so the id resolves to nothing).
            // Omit it there rather than hand the agent a handle that will not work.
            var sceneSaved = go == null || (go.scene.IsValid() && !string.IsNullOrEmpty(go.scene.path));
            if (sceneSaved || EditorUtility.IsPersistent(obj))
            {
                // Runtime-created objects (new Texture2D(), CreateInstance…) that are
                // neither assets nor scene objects get the null id
                // "GlobalObjectId_V1-0-000…-0-0" — it resolves to nothing, so omit it.
                try
                {
                    var id = GlobalObjectId.GetGlobalObjectIdSlow(obj);
                    if (id.identifierType != 0) d["globalId"] = id.ToString();
                    else if (go == null) d["note"] = "In-memory object (not an asset or scene object): address it by instanceId.";
                }
                catch { }
            }
            if (go != null)
            {
                d["hierarchyPath"] = HierarchyPath(go);
                if (go.scene.IsValid()) d["scene"] = string.IsNullOrEmpty(go.scene.path) ? go.scene.name : go.scene.path;
                if (!sceneSaved && !EditorUtility.IsPersistent(obj)) d["note"] = "Scene not saved: no globalId (it would not resolve); address this object by hierarchyPath or instanceId until the scene is saved.";
                if (obj is Component) d["gameObject"] = go.name;
            }
            if (EditorUtility.IsPersistent(obj))
            {
                var path = AssetDatabase.GetAssetPath(obj);
                if (!string.IsNullOrEmpty(path))
                {
                    d["assetPath"] = path;
                    if (AssetDatabase.TryGetGUIDAndLocalFileIdentifier(obj, out string guid, out long fileId))
                    {
                        d["guid"] = guid;
                        // A string: local file ids use all 64 bits and a JSON number
                        // loses precision in the JS client, so the handle would miss.
                        d["fileId"] = fileId.ToString(System.Globalization.CultureInfo.InvariantCulture);
                    }
                }
            }
            return d;
        }
    }
}

#endif
