#if UNITY_EDITOR
using System.Collections.Generic;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
#if UNITY_MCP_HAS_UGUI
using UnityEditor.Events;
using UnityEngine.Events;
using UnityEngine.EventSystems;
using UnityEngine.UI;
using UnityEditor.SceneManagement;
using UnityEngine.SceneManagement;
#endif
using Map = System.Collections.Generic.Dictionary<string,object>;
namespace UnityMCP.Tests
{
    public class RepairToolsTests
    {
        GameObject target;
        [SetUp] public void SetUp() { target=new GameObject("Repair fixture"); }
        [Test] public void BuildAuditBoundsMissingScenesAndNeverEditsSettings()
        {
            var disabled=new EditorBuildSettingsScene("Assets/Unused.unity",false);
            var empty=RepairTools.InspectBuildScenes(new[]{disabled});
            Assert.AreEqual("no_enabled_scenes",((List<Map>)empty["findings"])[0]["issue"]);
            var entries=new EditorBuildSettingsScene[66];
            entries[0]=disabled;
            for(int i=1;i<entries.Length;i++) entries[i]=new EditorBuildSettingsScene("Assets/__MissingMcpFixture.unity",true);
            var missing=RepairTools.InspectBuildScenes(entries);
            Assert.AreEqual(65,missing["findingCount"]);
            Assert.AreEqual(64,((List<Map>)missing["findings"]).Count);
            Assert.AreEqual(true,missing["truncated"]);
            Assert.AreEqual("missing_scene",((List<Map>)missing["findings"])[0]["issue"]);
            var report=(Map)RepairTools.Run(new Map { ["action"]="checkBuildScenes" });
            Assert.AreEqual(false,report["applied"]);
        }
        [TearDown] public void TearDown() { if (target) Object.DestroyImmediate(target); }
        Map Request(string repair) => new Map { ["target"]=new Map{["instanceId"]=ToolRegistry.GetObjectId(target)}, ["repair"]=repair };
        [Test] public void ActivationCanBeRevertedWithoutRevertingAnUnrelatedEdit()
        {
            target.SetActive(false);
            var args=Request("activate");
            var preview=(Map)RepairTools.Run(args);
            Assert.IsFalse(target.activeSelf);
            args["action"]="apply"; args["expectedPlanHash"]=preview["planHash"];
            var applied=(Map)RepairTools.Run(args);
            Assert.IsTrue(target.activeSelf);
            target.name="Keep this edit";
            var revert=(Map)RepairTools.Run(new Map{["action"]="revert",["checkpoint"]=applied["checkpoint"]});
            Assert.IsFalse(revert.ContainsKey("error"),MiniJSON.Serialize(revert));
            Assert.IsFalse(target.activeSelf);
            Assert.AreEqual("Keep this edit",target.name);
        }
        [Test] public void StalePreviewAndAmbiguousColliderAreRejected()
        {
            var collider=target.AddComponent<BoxCollider>(); collider.enabled=false;
            var args=Request("enableCollider");
            args["expectedPlanHash"]=((Map)RepairTools.Run(args))["planHash"];
            args["action"]="apply"; collider.enabled=true;
            Assert.AreEqual("STALE_PLAN",((Map)RepairTools.Run(args))["code"]);
            target.AddComponent<SphereCollider>();
            Assert.IsTrue(((Map)RepairTools.Run(args)).ContainsKey("error"));
        }
        [Test] public void MissingMeshIsReportedWithoutAssignment()
        {
            var mesh=target.AddComponent<MeshFilter>();
            var args=Request("activate"); args.Remove("repair");
            var report=(Map)RepairTools.Run(args);
            Assert.IsTrue(((List<string>)report["findings"]).Exists(x=>x.Contains("no mesh")));
            Assert.IsNull(mesh.sharedMesh);
        }
#if UNITY_MCP_HAS_UGUI
        const string Method = "m_OnClick.m_PersistentCalls.m_Calls.Array.data[0].m_MethodName";

        Button MakeButton()
        {
            target.AddComponent<RectTransform>();
            var button = target.AddComponent<Button>();
            var receiver = new GameObject("Receiver");
            receiver.transform.SetParent(target.transform);
            UnityEventTools.AddBoolPersistentListener(button.onClick, receiver.SetActive, false);
            button.onClick.SetPersistentListenerState(0, UnityEventCallState.EditorAndRuntime);
            return button;
        }

        static Map Apply(Map args)
        {
            var preview = (Map)RepairTools.Run(args);
            Assert.AreEqual(true, preview["wouldChange"], MiniJSON.Serialize(preview));
            args["action"] = "apply";
            args["expectedPlanHash"] = preview["planHash"];
            return (Map)RepairTools.Run(args);
        }

        static Map Close(Map applied, string action = "revert") => (Map)RepairTools.Run(new Map {
            ["action"] = action, ["checkpoint"] = applied["checkpoint"]
        });

        [Test]
        public void RepairsGatesAndDeliversRealClickOnlyWhenExplicitlyDispatched()
        {
            var button = MakeButton();
            var receiver = target.transform.GetChild(0).gameObject;
            var panel = new GameObject("Panel", typeof(CanvasGroup));
            try
            {
                target.transform.SetParent(panel.transform);
                var group = panel.GetComponent<CanvasGroup>();
                group.interactable = false;
                group.blocksRaycasts = false;
                button.interactable = false;
                button.enabled = false;
                int runtimeClicks = 0;
                button.onClick.AddListener(() => runtimeClicks++);
                void Click() => button.OnPointerClick(new PointerEventData(null) { button = PointerEventData.InputButton.Left });
                Click();
                Assert.IsTrue(receiver.activeSelf);
                var applied = Apply(Request("button"));
                Assert.IsFalse(applied.ContainsKey("error"), MiniJSON.Serialize(applied));
                Assert.AreEqual(1, ((Map)applied["verification"])["isolatedClicks"]);
                Assert.IsTrue(receiver.activeSelf);
                Assert.AreEqual(0, runtimeClicks);
                Assert.IsTrue(group.blocksRaycasts && group.interactable && button.enabled && button.interactable);
                Click();
                Assert.AreEqual(1, runtimeClicks);
                Assert.IsFalse(receiver.activeSelf);
                target.name = "Keep this change";
                group.alpha = 0.6f;
                var restored = Close(applied);
                Assert.IsFalse(restored.ContainsKey("error"), MiniJSON.Serialize(restored));
                Assert.IsFalse(group.blocksRaycasts || group.interactable || button.enabled || button.interactable);
                Assert.AreEqual("Keep this change", target.name);
                Assert.AreEqual(0.6f, group.alpha);
                Assert.IsFalse(receiver.activeSelf);
                Assert.AreEqual("CHECKPOINT_NOT_FOUND", Close(applied)["code"]);
            }
            finally { Object.DestroyImmediate(panel); }
        }

        [Test]
        public void DisabledListenerRequiresFreshApprovalAndRevertsToOff()
        {
            var button = MakeButton();
            button.onClick.SetPersistentListenerState(0, UnityEventCallState.Off);
            var args = Request("button");
            args["expectedPlanHash"] = ((Map)RepairTools.Run(args))["planHash"];
            args["action"] = "apply";
            using (var so = new SerializedObject(button))
            {
                so.FindProperty(ControlTraceTools.CallsPath + ".Array.data[0].m_Arguments.m_BoolArgument").boolValue = true;
                so.ApplyModifiedPropertiesWithoutUndo();
            }
            Assert.AreEqual("STALE_PLAN", ((Map)RepairTools.Run(args))["code"]);
            var applied = Apply(Request("button"));
            Assert.IsFalse(applied.ContainsKey("error"), MiniJSON.Serialize(applied));
            Assert.AreEqual(UnityEventCallState.RuntimeOnly, button.onClick.GetPersistentListenerState(0));
            Assert.IsFalse(Close(applied).ContainsKey("error"));
            Assert.AreEqual(UnityEventCallState.Off, button.onClick.GetPersistentListenerState(0));
        }

        [Test]
        public void FailedScreenHitAutomaticallyRollsBackAllFields()
        {
            var button = MakeButton();
            button.interactable = false;
            button.onClick.SetPersistentListenerState(0, UnityEventCallState.Off);
            var args = Request("button");
            args["x"] = 1;
            args["y"] = 1;
            var result = Apply(args);
            Assert.AreEqual("VERIFICATION_FAILED", result["code"], MiniJSON.Serialize(result));
            Assert.AreEqual(true, result["rolledBack"]);
            Assert.IsFalse(result.ContainsKey("checkpoint"));
            Assert.IsFalse(button.interactable);
            Assert.AreEqual(UnityEventCallState.Off, button.onClick.GetPersistentListenerState(0));
        }

        [Test]
        public void AcceptRechecksAndRevertRejectsConflictingWritesBeforeChangingAnything()
        {
            var button = MakeButton();
            button.interactable = false;
            button.enabled = false;
            var applied = Apply(Request("button"));
            Assert.IsFalse(applied.ContainsKey("error"), MiniJSON.Serialize(applied));
            button.interactable = false;
            Assert.AreEqual("STALE_CHECKPOINT", Close(applied)["code"]);
            Assert.IsTrue(button.enabled);
            button.interactable = true;
            target.SetActive(false);
            Assert.AreEqual("OBJECTIVE_NOT_MET", Close(applied, "accept")["code"]);
            target.SetActive(true);
            Assert.IsFalse(Close(applied, "accept").ContainsKey("error"));
            Assert.AreEqual("CHECKPOINT_NOT_FOUND", Close(applied)["code"]);
        }

        [Test]
        public void BrokenPrefabMethodRestoresSourceAndRevertKeepsOtherOverrides()
        {
            MakeButton();
            var path = AssetDatabase.GenerateUniqueAssetPath("Assets/McpButtonRepair.prefab");
            try
            {
                var asset = PrefabUtility.SaveAsPrefabAsset(target, path);
                Object.DestroyImmediate(target);
                target = (GameObject)PrefabUtility.InstantiatePrefab(asset);
                var button = target.GetComponent<Button>();
                using (var so = new SerializedObject(button))
                {
                    so.FindProperty(Method).stringValue = "ObsoleteCallback";
                    so.ApplyModifiedPropertiesWithoutUndo();
                    PrefabUtility.RecordPrefabInstancePropertyModifications(button);
                }
                var applied = Apply(Request("button"));
                Assert.IsFalse(applied.ContainsKey("error"), MiniJSON.Serialize(applied));
                using (var so = new SerializedObject(button)) Assert.IsFalse(so.FindProperty(Method).prefabOverride);
                var receiver = target.transform.GetChild(0).gameObject;
                Assert.IsTrue(receiver.activeSelf);
                button.OnPointerClick(new PointerEventData(null) { button = PointerEventData.InputButton.Left });
                Assert.IsFalse(receiver.activeSelf);
                button.transition = Selectable.Transition.None;
                PrefabUtility.RecordPrefabInstancePropertyModifications(button);
                var reverted = Close(applied);
                Assert.IsFalse(reverted.ContainsKey("error"), MiniJSON.Serialize(reverted));
                Assert.AreEqual("ObsoleteCallback", button.onClick.GetPersistentMethodName(0));
                Assert.AreEqual(Selectable.Transition.None, button.transition);
                Assert.AreEqual("SetActive", asset.GetComponent<Button>().onClick.GetPersistentMethodName(0));
            }
            finally
            {
                if (target) Object.DestroyImmediate(target);
                AssetDatabase.DeleteAsset(path);
            }
        }

        [Test]
        public void NeverChoosesBetweenListeners()
        {
            var button = MakeButton();
            UnityEventTools.AddBoolPersistentListener(button.onClick, target.SetActive, false);
            button.interactable = false;
            var preview = (Map)RepairTools.Run(Request("button"));
            Assert.AreEqual(false, preview["wouldChange"]);
            Assert.IsNotEmpty((List<string>)((Map)preview["plan"])["blockers"]);
            Assert.IsFalse(button.interactable);
        }
#endif
    }

#if UNITY_MCP_HAS_UGUI
    [Category("WritesProjectAssets")]
    public class ButtonRepairPlayTests
    {
        const string Prefix = "UnityMCP.ButtonRepairPlayTests.";

        static Map Id(Object obj) => new Map { ["instanceId"] = ToolRegistry.GetObjectId(obj) };
        static Map Run(Map args) => (Map)RepairTools.Run(args);
        static Map Checkpoint(int index, string action, bool approve = false) => Run(new Map {
            ["action"] = action, ["checkpoint"] = SessionState.GetString(Prefix + index, ""), ["confirmClick"] = approve
        });

        static void Prepare()
        {
            var mode = NewSceneMode.Additive;
            for (int i = 0; i < SceneManager.sceneCount; i++)
            {
                var existing = SceneManager.GetSceneAt(i);
                if (!string.IsNullOrEmpty(existing.path)) continue;
                var disposable = System.Environment.GetEnvironmentVariable("UNITY_MCP_STUDIO_DISPOSABLE_PROJECT");
                var project = System.IO.Path.GetFullPath(System.IO.Path.Combine(Application.dataPath, ".."));
                bool dedicated = !string.IsNullOrEmpty(disposable) && System.IO.Path.IsPathRooted(disposable) &&
                    System.IO.Path.GetFullPath(disposable) == project;
                if (!Application.isBatchMode || SceneManager.sceneCount != 1 || (existing.isDirty && !dedicated))
                    Assert.Ignore("Use a saved scene or a disposable batch project for Play Mode button repair.");
                mode = NewSceneMode.Single;
            }
            var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, mode);
            var path = AssetDatabase.GenerateUniqueAssetPath("Assets/McpButtonProof.unity");
            SessionState.SetString(Prefix + "path", path);
            var root = new GameObject("Button proof");
            UnityEngine.SceneManagement.SceneManager.MoveGameObjectToScene(root, scene);
            for (int i = 0; i < 3; i++)
            {
                var control = new GameObject("Continue", typeof(RectTransform), typeof(Button));
                control.transform.SetParent(root.transform, false);
                var caption = new GameObject("Caption", typeof(RectTransform), typeof(Text));
                caption.transform.SetParent(control.transform, false);
                caption.GetComponent<Text>().text = "Continue";
                var panel = new GameObject("Panel");
                panel.transform.SetParent(control.transform, false);
                panel.SetActive(false);
                var button = control.GetComponent<Button>();
                button.interactable = false;
                UnityEventTools.AddBoolPersistentListener(button.onClick, panel.SetActive, true);
            }
            Assert.IsTrue(UnityEditor.SceneManagement.EditorSceneManager.SaveScene(scene, path));
            for (int i = 0; i < 3; i++)
            {
                var args = new Map {
                    ["repair"] = "button", ["target"] = Id(root.transform.GetChild(i).gameObject),
                    ["observe"] = Id(root.transform.GetChild(i == 1 ? 2 : i).GetChild(1).gameObject),
                    ["expectActive"] = true
                };
                var preview = Run(args);
                Assert.IsFalse(preview.ContainsKey("error"), MiniJSON.Serialize(preview));
                args["action"] = "apply";
                args["expectedPlanHash"] = preview["planHash"];
                var applied = Run(args);
                Assert.IsFalse(applied.ContainsKey("error"), MiniJSON.Serialize(applied));
                SessionState.SetString(Prefix + i, (string)applied["checkpoint"]);
                Assert.AreEqual("OBJECTIVE_NOT_MET", Checkpoint(i, "accept")["code"]);
                Assert.AreEqual("NOT_SUPPORTED", Checkpoint(i, "verifyPlay", true)["code"]);
            }
        }

        static Transform Root() => UnityEngine.SceneManagement.SceneManager.GetSceneByPath(
            SessionState.GetString(Prefix + "path", "")).GetRootGameObjects()[0].transform;

        static void Exercise()
        {
            var root = Root();
            int clicks = 0;
            for (int i = 0; i < 3; i++)
                root.GetChild(i).GetComponent<Button>().onClick.AddListener(() => clicks++);
            Assert.AreEqual("CONFIRM_REQUIRED", Checkpoint(0, "verifyPlay")["code"]);
            Assert.AreEqual(0, clicks);
            var success = Checkpoint(0, "verifyPlay", true);
            Assert.IsFalse(success.ContainsKey("error"), MiniJSON.Serialize(success));
            var proof = (Map)success["runtimeVerification"];
            Assert.AreEqual(false, proof["before"]);
            Assert.AreEqual(true, proof["after"]);
            Assert.AreEqual(true, Checkpoint(0, "verifyPlay", true)["cached"]);
            Assert.AreEqual(1, clicks);
            Assert.IsTrue(root.GetChild(0).GetChild(1).gameObject.activeSelf);
            Assert.IsFalse(root.GetChild(1).GetChild(1).gameObject.activeSelf);

            var missed = Checkpoint(1, "verifyPlay", true);
            Assert.AreEqual("OBJECTIVE_NOT_MET", missed["code"]);
            Assert.AreEqual("unchanged", ((Map)missed["runtimeVerification"])["status"]);
            Assert.AreEqual(true, Checkpoint(1, "verifyPlay", true)["cached"]);
            Assert.AreEqual(2, clicks);

            root.GetChild(2).GetComponent<Button>().onClick.SetPersistentListenerState(0, UnityEventCallState.Off);
            var changed = Checkpoint(2, "verifyPlay", true);
            Assert.AreEqual("OBJECTIVE_NOT_MET", changed["code"]);
            Assert.AreEqual(false, ((Map)changed["runtimeVerification"])["dispatchStarted"]);
            Assert.AreEqual(2, clicks);
        }

        [UnityEngine.TestTools.UnityTest]
        public System.Collections.IEnumerator RequiresObservedTransitionAcrossPlayModeAndNeverReplays()
        {
            Prepare();
            yield return new UnityEngine.TestTools.EnterPlayMode();
            Exercise();
            yield return new UnityEngine.TestTools.ExitPlayMode();
            var accepted = Checkpoint(0, "accept");
            Assert.IsFalse(accepted.ContainsKey("error"), MiniJSON.Serialize(accepted));
            Assert.AreEqual("observed", ((Map)accepted["runtimeVerification"])["status"]);
            Assert.AreEqual("OBJECTIVE_NOT_MET", Checkpoint(1, "accept")["code"]);
            for (int i = 1; i < 3; i++)
            {
                var result = Checkpoint(i, "revert");
                Assert.IsFalse(result.ContainsKey("error"), MiniJSON.Serialize(result));
                Assert.IsFalse(Root().GetChild(i).GetComponent<Button>().interactable);
            }
        }

        [UnityEngine.TestTools.UnityTearDown]
        public System.Collections.IEnumerator Cleanup()
        {
            if (Application.isPlaying) yield return new UnityEngine.TestTools.ExitPlayMode();
            var path = SessionState.GetString(Prefix + "path", "");
            if (path.Length > 0)
            {
                var scene = UnityEngine.SceneManagement.SceneManager.GetSceneByPath(path);
                if (scene.IsValid() && SceneManager.sceneCount == 1) EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                else if (scene.IsValid()) EditorSceneManager.CloseScene(scene, true);
                AssetDatabase.DeleteAsset(path);
                SessionState.EraseString(Prefix + "path");
            }
            for (int i = 0; i < 3; i++) SessionState.EraseString(Prefix + i);
        }
    }
#endif
}
#endif
