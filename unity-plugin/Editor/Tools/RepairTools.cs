#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;
using Map = System.Collections.Generic.Dictionary<string, object>;
using Object = UnityEngine.Object;

namespace UnityMCP
{
    // A checkpoint owns a single scalar on one live scene object. Undoing a checkpoint
    // directly never rewinds unrelated Unity Undo groups.
    internal static class ReviewedSceneChange
    {
        const string Prefix = "UnityMCP.ReviewedSceneChange.";
        internal static Object Resolve(Map args, string key)
        {
            if (!args.TryGetValue(key, out var raw)) throw new ArgumentException(key + " is required.");
            var handle = ObjectRefResolver.ParseHandle(raw);
            if (handle.Kind != "globalId" && handle.Kind != "instanceId" && handle.Kind != "hierarchyPath")
                throw new ArgumentException(key + " requires an instanceId, globalId or exact hierarchyPath.");
            if (handle.Kind == "hierarchyPath")
            {
                var wanted = "/" + handle.HierarchyPath.TrimStart('/');
                var matches = 0;
                for (int i=0; i<UnityEngine.SceneManagement.SceneManager.sceneCount; i++)
                {
                    var scene=UnityEngine.SceneManagement.SceneManager.GetSceneAt(i);
                    if (!scene.isLoaded || EditorSceneManager.IsPreviewScene(scene)) continue;
                    foreach (var root in scene.GetRootGameObjects())
                    foreach (var child in root.GetComponentsInChildren<Transform>(true))
                        if (ObjectRefResolver.HierarchyPath(child.gameObject)==wanted && ++matches>1)
                            throw new ArgumentException("Hierarchy path is ambiguous. Use the intended object's instanceId or globalId.");
                }
            }
            var obj = ObjectRefResolver.Resolve(handle, out var reason);
            var go = Owner(obj);
            if (!go || !go.scene.IsValid() || !go.scene.isLoaded || EditorUtility.IsPersistent(go) ||
                EditorSceneManager.IsPreviewScene(go.scene) || PrefabStageUtility.GetPrefabStage(go) != null)
                throw new ArgumentException("Expected a loaded scene target outside Prefab Mode. " + reason);
            return obj;
        }
        internal static GameObject Owner(Object obj) => obj as GameObject ?? (obj as Component)?.gameObject;
        internal static T One<T>(Object obj) where T : Component
        {
            if (obj is T exact) return exact;
            if (!(obj is GameObject go)) throw new ArgumentException("Select the exact "+typeof(T).Name+" component or its GameObject.");
            var matches = go.GetComponents<T>();
            if (matches.Length != 1) throw new ArgumentException("Select exactly one "+typeof(T).Name+" component by its handle.");
            return matches[0];
        }
        internal static Map Plan(Object obj, string property, int after)
        {
            return new Map {
                ["targetId"] = ToolRegistry.GetObjectId(obj), ["globalId"] = GlobalObjectId.GetGlobalObjectIdSlow(obj).ToString(),
                ["sceneHandle"] = Owner(obj).scene.handle.ToString(), ["property"] = property, ["before"] = Read(obj,property), ["after"] = after
            };
        }
        internal static int Read(Object obj, string property)
        {
            switch (property)
            {
                case "activeSelf": return ((GameObject)obj).activeSelf ? 1 : 0;
                case "renderer.enabled": return ((Renderer)obj).enabled ? 1 : 0;
                case "collider.enabled": return ((Collider)obj).enabled ? 1 : 0;
                case "shadowCastingMode": return (int)((Renderer)obj).shadowCastingMode;
                case "receiveShadows": return ((Renderer)obj).receiveShadows ? 1 : 0;
                case "reflectionProbeUsage": return (int)((Renderer)obj).reflectionProbeUsage;
                default: throw new ArgumentException("Unknown checkpoint property.");
            }
        }
        internal static void Write(Object obj, string property, int value)
        {
            const string label = "Reviewed scene change";
            Undo.RecordObject(obj,label);
            switch (property)
            {
                case "activeSelf": ((GameObject)obj).SetActive(value != 0); break;
                case "renderer.enabled": ((Renderer)obj).enabled = value != 0; break;
                case "collider.enabled": ((Collider)obj).enabled = value != 0; break;
                case "shadowCastingMode": ((Renderer)obj).shadowCastingMode = (ShadowCastingMode)value; break;
                case "receiveShadows": ((Renderer)obj).receiveShadows = value!=0; break;
                case "reflectionProbeUsage": ((Renderer)obj).reflectionProbeUsage = (ReflectionProbeUsage)value; break;
                default: throw new ArgumentException("Unknown checkpoint property.");
            }
            PrefabUtility.RecordPrefabInstancePropertyModifications(obj);
            EditorSceneManager.MarkSceneDirty(Owner(obj).scene);
            if (Read(obj,property) != value) throw new InvalidOperationException("The selected property did not retain the requested value.");
        }
        internal static string Store(string tool, Map plan, bool eligible)
        {
            var token = Guid.NewGuid().ToString("N");
            var snapshot = new Map(plan) { ["eligible"] = eligible };
            SessionState.SetString(Prefix+tool+token,MiniJSON.Serialize(snapshot));
            return token;
        }
        internal static object Finish(string tool, string action, Map args)
        {
            var token = ToolRegistry.GetString(args,"checkpoint");
            if (!Guid.TryParseExact(token,"N",out _)) return ToolError.InvalidArgs("Pass the checkpoint from apply.");
            string key = Prefix+tool+token;
            var raw = SessionState.GetString(key,"");
            if (string.IsNullOrEmpty(raw)) return ToolError.Make("CHECKPOINT_NOT_FOUND","Checkpoint expired or already closed.");
            var plan = (Map)MiniJSON.Deserialize(raw);
#if UNITY_MCP_HAS_UGUI
            if (action=="verifyPlay" && plan.ContainsKey("buttonPlan")) return ButtonRepair.VerifyPlay(plan,args,key,token);
            if (plan.ContainsKey("buttonPlan")) return ButtonRepair.Finish(plan, action, key, token);
#endif
            if (action=="verifyPlay") return ToolError.InvalidArgs("Pass a button checkpoint with an expected transition.");
            if (!ObjectRefResolver.TryParseId((string)plan["targetId"],out var id))
                return ToolError.Make("STALE_CHECKPOINT","The target ID is no longer available.");
            var obj = ToolRegistry.ObjectFromId(id);
            var go = Owner(obj);
            if (!go || EditorUtility.IsPersistent(go) || EditorSceneManager.IsPreviewScene(go.scene) || PrefabStageUtility.GetPrefabStage(go) != null ||
                go.scene.handle.ToString() != (string)plan["sceneHandle"] || GlobalObjectId.GetGlobalObjectIdSlow(obj).ToString() != (string)plan["globalId"])
                return ToolError.Make("STALE_CHECKPOINT","The original scene object is no longer loaded.");
            var property = (string)plan["property"];
            if (tool == "optimize" && action == "revert")
            {
                var reservation = TeamTools.Guard(args, new[] { obj });
                if (reservation != null) return reservation;
            }
            if (Read(obj,property) != Convert.ToInt32(plan["after"]))
                return ToolError.Make("STALE_CHECKPOINT","The target property changed after apply. Inspect it before continuing.");
            if (action == "accept" && !Equals(plan["eligible"],true))
                return ToolError.Make("OBJECTIVE_NOT_MET","Measured results missed the requested budget. Revert this checkpoint.");
            if (action == "revert")
                SceneAuthoringPlan.WithUndo("Revert reviewed change",()=>Write(obj,property,Convert.ToInt32(plan["before"])));
            SessionState.EraseString(key);
            return new Map { ["action"] = action, ["checkpoint"] = token, ["targetId"] = plan["targetId"], ["value"] = Read(obj,property) };
        }
    }

    internal static class RepairTools
    {
        internal static Map InspectBuildScenes(EditorBuildSettingsScene[] scenes)
        {
            var findings=new List<Map>();
            var known=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int enabled=0, usable=0, count=0;
            void Record(int index, string path, string issue)
            {
                count++;
                if (findings.Count<64) findings.Add(new Map { ["index"]=index, ["path"]=path, ["issue"]=issue });
            }
            for(int i=0;i<scenes.Length;i++)
            {
                var scene=scenes[i];
                if (!scene.enabled) continue;
                enabled++;
                var path=scene.path ?? "";
                if (string.IsNullOrEmpty(path) || !AssetDatabase.LoadAssetAtPath<SceneAsset>(path))
                    Record(i,path,"missing_scene");
                else if (!known.Add(path))
                    Record(i,path,"duplicate_scene");
                else usable++;
            }
            if (enabled==0) Record(-1,"","no_enabled_scenes");
            return new Map { ["applied"]=false, ["enabled"]=enabled, ["usable"]=usable,
                ["findings"]=findings, ["findingCount"]=count, ["truncated"]=count>findings.Count };
        }

        [MCPTool("repair", Description="Preview, apply and verify a targeted scene repair with guarded rollback.",
            Details="Preview and apply by hash in Edit mode. Button repair uses an isolated callback. With observe and expectActive, verifyPlay in Play Mode requires explicit approval to click once and check the transition before acceptance. Revert in Edit mode.", Tags=new[]{"gameobjects","level-design","ui/ugui"})]
        [MCPParam("action",EnumValues=new[]{"preview","apply","verifyPlay","accept","revert","checkBuildScenes"},Description="Default preview. checkBuildScenes audits the project's enabled scene list.")]
        [MCPParam("target",JsonSchema=ReflectionTools.TargetSchema,Description="Explicit scene instanceId, globalId or hierarchyPath; exact component handles disambiguate multiples.")]
        [MCPParam("repair",EnumValues=new[]{"activate","enableRenderer","enableCollider","button"},Description="Desired state for the explicit target. Omit for findings only.")]
        [MCPParam("x",Type="number",Description="With y, require the repaired button to receive the hit at this screen pixel.")]
        [MCPParam("y",Type="number",Description="Screen pixel from bottom left with x (button only).")]
        [MCPParam("observe",JsonSchema=ReflectionTools.TargetSchema,Description="Optional saved scene GameObject for Play Mode verification. Pair with expectActive on preview/apply.")]
        [MCPParam("expectActive",Type="boolean",Description="Require activeSelf to change to this value during the actual click.")]
        [MCPParam("confirmClick",Type="boolean",Description="True authorizes verifyPlay to invoke the button including project and runtime listeners once.")]
        [MCPParam("expectedPlanHash",Description="Repeat the reviewed preview hash on apply.")]
        [MCPParam("checkpoint",Description="Token from apply for verifyPlay, accept or revert.")]
        internal static object Run(Map args)
        {
            try
            {
                var action = ToolRegistry.GetString(args,"action","preview");
                if (action=="verifyPlay") return ReviewedSceneChange.Finish("repair",action,args);
                if (!SceneAuthoringPlan.Stable) return ToolError.NotSupported("Repair requires stable Edit mode.");
                if ((args.ContainsKey("observe") || args.ContainsKey("expectActive")) && ToolRegistry.GetString(args,"repair")!="button")
                    return ToolError.InvalidArgs("Play Mode verification requires repair: button.");
                if (action=="checkBuildScenes") return InspectBuildScenes(EditorBuildSettings.scenes);
                if (action=="accept" || action=="revert") return ReviewedSceneChange.Finish("repair",action,args);
                if (action!="preview" && action!="apply") return ToolError.InvalidArgs("Use preview, apply, accept or revert.");
                var obj = ReviewedSceneChange.Resolve(args,"target");
                if (ToolRegistry.GetString(args,"repair")=="button")
                {
#if UNITY_MCP_HAS_UGUI
                    return ButtonRepair.Run(args, action, ReviewedSceneChange.One<UnityEngine.UI.Button>(obj));
#else
                    return ToolError.NotSupported("Install com.unity.ugui to repair a Button.");
#endif
                }
                if (args.ContainsKey("x") || args.ContainsKey("y")) return ToolError.InvalidArgs("Hit verification requires repair: button.");
                var go = ReviewedSceneChange.Owner(obj);
                var findings = new List<string>();
                if (!go.activeSelf) findings.Add("Selected object is inactive.");
                if (go.transform.parent && !go.transform.parent.gameObject.activeInHierarchy) findings.Add("An ancestor is inactive. Inspect the ancestor separately.");
                if (GameObjectUtility.GetMonoBehavioursWithMissingScriptCount(go)>0) findings.Add("Missing scripts require the intended script identity.");
                foreach (var renderer in go.GetComponents<Renderer>())
                {
                    if (!renderer.enabled) findings.Add("A renderer is disabled.");
                    if (renderer.sharedMaterials.Any(m => !m)) findings.Add("A material slot is empty. Select the intended material separately.");
                }
                if (go.GetComponents<MeshFilter>().Any(m => !m.sharedMesh)) findings.Add("A mesh filter has no mesh. Select the intended asset separately.");
                if (go.GetComponents<Collider>().Any(c => !c.enabled)) findings.Add("A 3D collider is disabled.");
                var repair = ToolRegistry.GetString(args,"repair");
                var report = new Map { ["findings"] = findings, ["applied"] = false };
                if (string.IsNullOrEmpty(repair) && action=="preview") return report;
                string property;
                switch (repair)
                {
                    case "activate": obj=go; property="activeSelf"; break;
                    case "enableRenderer": obj=ReviewedSceneChange.One<Renderer>(obj); property="renderer.enabled"; break;
                    case "enableCollider": obj=ReviewedSceneChange.One<Collider>(obj); property="collider.enabled"; break;
                    default: return ToolError.InvalidArgs("Specify activate, enableRenderer, enableCollider or button.");
                }
                var plan=ReviewedSceneChange.Plan(obj,property,1);
                var hash=SceneAuthoringPlan.Hash(plan);
                report["plan"]=plan; report["planHash"]=hash;
                report["wouldChange"]=!Equals(plan["before"],1);
                if (action=="preview") return report;
                if (!Equals(hash,ToolRegistry.GetString(args,"expectedPlanHash"))) return ToolError.Make("STALE_PLAN","Preview the current target before applying.",extra:report);
                if (Equals(plan["before"],1)) return ToolError.Make("NO_CHANGE","The requested property already has the desired value.",extra:report);
                SceneAuthoringPlan.WithUndo("Repair scene target",()=>{
                    ReviewedSceneChange.Write(obj,property,1);
                    report["checkpoint"]=ReviewedSceneChange.Store("repair",plan,true);
                });
                report["applied"]=true; report["activeInHierarchy"]=go.activeInHierarchy; return report;
            }
            catch (ArgumentException e) { return ToolError.InvalidArgs(e.Message); }
            catch (Exception e) { return ToolError.Make(ToolErrorCodes.ToolException,e.Message); }
        }
    }
}
#endif



