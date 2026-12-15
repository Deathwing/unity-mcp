#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using Map = System.Collections.Generic.Dictionary<string, object>;
using Obj = UnityEngine.Object;

namespace UnityMCP
{
    internal static class SessionTools
    {
        const string Prefix = "UnityMCP.Watch.v1.";
        const string UndoName = "Apply reviewed scene changes";
        static string Scope => Hash128.Compute(Application.dataPath).ToString();

        static string Key(Map handle)
        {
            if (handle == null || ToolRegistry.GetString(handle, "project") != Scope)
                throw new ArgumentException("Supply a handle from this project.");
            var id = ToolRegistry.GetString(handle, "globalId");
            if (string.IsNullOrEmpty(id) || !GlobalObjectId.TryParse(id, out var gid) || gid.assetGUID.Empty() || gid.targetObjectId == 0)
                throw new ArgumentException("Expected a saved scene identity.");
            return id;
        }

        static Map Bind(Map args)
        {
            var obj = ReviewedSceneChange.Resolve(args, "target");
            var owner = ReviewedSceneChange.Owner(obj);
            var gid = GlobalObjectId.GetGlobalObjectIdSlow(obj);
            if (string.IsNullOrEmpty(owner.scene.path) || owner.scene.isDirty || gid.assetGUID.Empty() || gid.targetObjectId == 0 ||
                GlobalObjectId.GlobalObjectIdentifierToObjectSlow(gid) != obj)
                throw new ArgumentException("Save the scene and its object before binding it.");
            return new Map { ["project"] = Scope, ["globalId"] = gid.ToString(), ["type"] = obj.GetType().AssemblyQualifiedName };
        }

        static Obj Resolve(Map handle)
        {
            var id = Key(handle);
            GlobalObjectId.TryParse(id, out var gid);
            var obj = GlobalObjectId.GlobalObjectIdentifierToObjectSlow(gid);
            if (!obj) return null;
            var go = ReviewedSceneChange.Owner(obj);
            if (!go || !go.scene.IsValid() || !go.scene.isLoaded || EditorSceneManager.IsPreviewScene(go.scene) ||
                EditorUtility.IsPersistent(obj) || GlobalObjectId.GetGlobalObjectIdSlow(obj).ToString() != id ||
                obj.GetType().AssemblyQualifiedName != ToolRegistry.GetString(handle, "type"))
                throw new ArgumentException("Handle has a different object identity or type.");
            return obj;
        }

        static Map Observe(Map handle)
        {
            var obj = Resolve(handle);
            var state = new Map { ["handle"] = handle, ["available"] = obj != null };
            if (obj)
            {
                var go = ReviewedSceneChange.Owner(obj);
                var p = go.transform.position;
                state["instanceId"] = ToolRegistry.GetObjectId(obj);
                state["path"] = ObjectRefResolver.HierarchyPath(go);
                state["active"] = go.activeSelf;
                state["activeInHierarchy"] = go.activeInHierarchy;
                state["position"] = new List<object> {p.x,p.y,p.z};
                state["scene"] = go.scene.path;
                // Hash only this target. Serialized contents stay inside the Editor.
                state["serializedHash"] = Hash128.Compute(EditorJsonUtility.ToJson(obj)).ToString();
            }
            state["revision"] = SceneAuthoringPlan.Hash(state);
            return state;
        }

        static List<object> Items(Map args, string key)
        {
            if (!args.TryGetValue(key,out var raw) || !(raw is List<object> items) || items.Count < 1 || items.Count > 64)
                throw new ArgumentException("Supply 1–64 entries in " + key + ".");
            return items;
        }

        static Map Watch(Map args, string action)
        {
            var id = ToolRegistry.GetString(args,"watch");
            Map saved;
            if (action == "subscribe")
            {
                id = Guid.NewGuid().ToString("N");
                saved = new Map { ["handles"] = Items(args,"handles"), ["revisions"] = new Map(), ["cursor"] = 0L };
            }
            else
            {
                if (!Guid.TryParseExact(id,"N",out _)) throw new ArgumentException("Use the watch token from subscribe.");
                string json = SessionState.GetString(Prefix + id, "");
                if (string.IsNullOrEmpty(json)) throw new ArgumentException("Watch not found. Subscribe again after an Editor restart.");
                if (action == "unsubscribe")
                {
                    SessionState.EraseString(Prefix + id);
                    return new Map { ["removed"] = true };
                }
                saved = (Map)MiniJSON.Deserialize(json);
            }
            var rev = (Map)saved["revisions"];
            var cursor = Convert.ToInt64(saved["cursor"]);
            var requested = args.TryGetValue("cursor",out var token) ? Convert.ToInt64(token) : cursor;
            bool resync = requested != cursor;
            var keys = new HashSet<string>();
            var updates = new List<object>();
            foreach (var item in Items(saved,"handles"))
            {
                var handle = item as Map;
                var key = Key(handle);
                if (!keys.Add(key)) throw new ArgumentException("Duplicate handle.");
                var now = Observe(handle);
                if (resync || !rev.TryGetValue(key,out var previous) || !Equals(previous,now["revision"])) updates.Add(now);
                rev[key] = now["revision"];
            }
            if (updates.Count != 0) saved["cursor"] = ++cursor;
            var serialized = MiniJSON.Serialize(saved);
            if (serialized.Length > 65536) throw new ArgumentException("Watch data exceeds 64 KiB.");
            SessionState.SetString(Prefix + id,serialized);
            return new Map { ["watch"] = id, ["cursor"] = cursor, ["resync"] = resync, ["changed"] = updates };
        }

        static object Apply(Map args)
        {
            if (EditorApplication.isPlayingOrWillChangePlaymode || EditorApplication.isCompiling || EditorApplication.isUpdating)
                return ToolError.NotSupported("Scene transactions require a stable Edit mode.");
            var changes = new List<(GameObject go, bool active, string key)>();
            var ids = new HashSet<string>();
            foreach (var item in Items(args,"changes"))
            {
                if (!(item is Map row) || !row.TryGetValue("handle",out var raw) || !(raw is Map h) ||
                    !row.TryGetValue("active",out var active) || !(active is bool value))
                    return ToolError.InvalidArgs("Use {handle, expectedRevision, active} for each GameObject.");
                if (!(Resolve(h) is GameObject go) || !ids.Add(Key(h))) return ToolError.InvalidArgs("Select unique, loaded GameObjects.");
                if (!Equals(Observe(h)["revision"],ToolRegistry.GetString(row,"expectedRevision")))
                    return ToolError.Make("STALE_EDIT","A scene target changed. Resolve it again before applying.");
                if ((go.hideFlags & HideFlags.NotEditable) != 0) return ToolError.NotSupported("Target is read-only.");
                if (go.activeSelf != value) changes.Add((go,value,Key(h)));
            }
            if (MutationGate.IsDryRun(args) || changes.Count == 0) return new Map { ["applied"]=false, ["changes"]=changes.Count };
            Undo.IncrementCurrentGroup();
            int group = Undo.GetCurrentGroup();
            Undo.SetCurrentGroupName(UndoName);
            try
            {
                Undo.RegisterCompleteObjectUndo(changes.Select(c=>(Obj)c.go).ToArray(),UndoName);
                foreach (var change in changes)
                {
                    change.go.SetActive(change.active);
                    PrefabUtility.RecordPrefabInstancePropertyModifications(change.go);
                    EditorSceneManager.MarkSceneDirty(change.go.scene);
                }
                if (changes.Any(c=>!c.go || c.go.activeSelf != c.active || GlobalObjectId.GetGlobalObjectIdSlow(c.go).ToString()!=c.key))
                    throw new InvalidOperationException("A callback invalidated a scene edit.");
                Undo.CollapseUndoOperations(group);
                return new Map { ["applied"]=true, ["changes"]=changes.Count, ["rollback"]="undo", ["sceneSaved"]=false };
            }
            catch
            {
                Undo.RevertAllDownToGroup(group);
                throw;
            }
            finally { Undo.IncrementCurrentGroup(); }
        }

        [MCPTool("scene_session", Description="Track saved objects across reloads and apply reviewed active-state changes.",
            Details="Bind a saved scene target. Resolve returns a revision. Subscribe to 1–64 handles and poll the cursor for differences. Apply validates every revision before starting one Undo group.",
            Tags=new[]{"gameobjects","observability"})]
        [MCPParam("action",Required=true,EnumValues=new[]{"bind","resolve","subscribe","poll","unsubscribe","apply"})]
        [MCPParam("target",Type="object",Description="Bind by hierarchyPath, instanceId or globalId.")]
        [MCPParam("handle",Type="object",Description="Identity returned by bind.")]
        [MCPParam("handles",Type="array",ItemType="object")]
        [MCPParam("watch")]
        [MCPParam("cursor",Type="integer")]
        [MCPParam("changes",Type="array",ItemType="object",Description="GameObject changes {handle,expectedRevision,active}.")]
        [MCPParam("dryRun",Type="boolean")]
        internal static object Run(Map args)
        {
            try
            {
                switch (ToolRegistry.GetString(args,"action"))
                {
                    case "bind": return Observe(Bind(args));
                    case "resolve": return Observe(args.TryGetValue("handle",out var h) ? h as Map : null);
                    case "subscribe": return Watch(args,"subscribe");
                    case "poll": return Watch(args,"poll");
                    case "unsubscribe": return Watch(args,"unsubscribe");
                    case "apply": return Apply(args);
                    default: return ToolError.InvalidArgs("Use bind, resolve, subscribe, poll, unsubscribe or apply.");
                }
            }
            catch (Exception ex) when (ex is ArgumentException || ex is FormatException || ex is OverflowException || ex is InvalidCastException)
            { return ToolError.InvalidArgs(ex.Message); }
            catch (Exception ex) { return ToolError.Make(ToolErrorCodes.ToolException,ex.Message); }
        }
    }
}
#endif
