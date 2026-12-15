#if UNITY_EDITOR && UNITY_MCP_HAS_UGUI
using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.Events;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;
using UnityMCP.Missions;
using static UnityMCP.Tests.PrefabAuthoringTests;
using Map = System.Collections.Generic.Dictionary<string, object>;

namespace UnityMCP.Tests
{
    public class ControlTraceTests
    {
        const string Call = "m_OnClick.m_PersistentCalls.m_Calls.Array.data[0]";
        readonly List<GameObject> roots = new List<GameObject>();
        string folder;

        GameObject Track(GameObject go) { roots.Add(go); return go; }

        Button Create(string name)
        {
            var go = Track(new GameObject(name, typeof(RectTransform), typeof(Button)));
            var caption = new GameObject("Caption", typeof(RectTransform), typeof(Text));
            caption.transform.SetParent(go.transform, false);
            caption.GetComponent<Text>().text = "Trace Continue";
            return go.GetComponent<Button>();
        }

        static Map Target(Object obj) => D(("instanceId", ToolRegistry.GetObjectId(obj)));

        [TearDown]
        public void Cleanup()
        {
            foreach (var go in roots) if (go != null) Object.DestroyImmediate(go);
            roots.Clear();
            if (folder != null) AssetDatabase.DeleteAsset(folder);
            folder = null;
        }

        [Test]
        public void DuplicateLabelsIncludeInactiveControlsAndSelectionResolvesFromChild()
        {
            var one = Create("Twin");
            var two = Create("Twin");
            two.gameObject.SetActive(false);
            var result = Exec("trace_control", ("label", "Trace Continue"));
            AssertError(result, "AMBIGUOUS_CONTROL");
            Assert.AreEqual(2, ((List<object>)result["candidates"]).Count);
            AssertError(Exec("trace_control", ("target", "/Twin")), "AMBIGUOUS_CONTROL");
            AssertError(Exec("trace_control", ("label", "Trace Continue"), ("target", Target(one))), "INVALID_ARGS");
            var previous = Selection.objects;
            try
            {
                Selection.activeGameObject = two.transform.GetChild(0).gameObject;
                var selected = Exec("trace_control");
                AssertOk(selected);
                Assert.AreEqual(ToolRegistry.GetObjectId(two), ((Map)selected["button"])["instanceId"]);
                Assert.AreEqual(false, selected["activeInHierarchy"]);
            }
            finally { Selection.objects = previous; }
        }

        [Test]
        public void RuntimeCallbacksAreUnknownAndNeverInvoked()
        {
            var button = Create("Play");
            int invoked = 0;
            button.onClick.AddListener(() => invoked++);
            var result = Exec("trace_control", ("label", "Trace Continue"));
            AssertOk(result);
            Assert.AreEqual(0, result["listenerCount"]);
            Assert.AreEqual("unknown", result["runtimeListeners"]);
            Assert.AreEqual("unobserved", result["execution"]);
            Assert.AreEqual(0, invoked);
            AssertError(Exec("trace_control", ("target", Target(button)), ("limit", 0)), "INVALID_ARGS");
        }

        [Test]
        public void RuntimeSnapshotSeparatesPersistentAndRemovedRegistrationsWithoutDispatch()
        {
            var button = Create("Play");
            var runner = button.gameObject.AddComponent<MissionRunner>();
            UnityEventTools.AddPersistentListener(button.onClick, runner.Restart);
            button.onClick.AddListener(runner.Restart);
            int invoked = 0;
            for (int i = 0; i < 8; i++) button.onClick.AddListener(() => invoked++);
            Map Read()
            {
                var result = Exec("trace_control", ("target", Target(button)), ("includeRuntime", true));
                AssertOk(result);
                Assert.AreEqual(1, result["listenerCount"]);
                return (Map)result["runtimeListeners"];
            }
            var snapshot = Read();
            Assert.AreEqual("observedRegistrations", snapshot["status"]);
            Assert.AreEqual(9, snapshot["registrations"]);
            Assert.AreEqual(true, snapshot["truncated"]);
            var entries = (List<object>)snapshot["callbacks"];
            Assert.AreEqual(8, entries.Count);
            var first = (Map)entries[0];
            Assert.AreEqual("Restart", first["method"]);
            Assert.AreEqual(ToolRegistry.GetObjectId(runner), ((Map)first["target"])["instanceId"]);
            StringAssert.EndsWith("MissionRunner.cs", (string)((Map)first["source"])["path"]);
            button.onClick.RemoveAllListeners();
            Assert.AreEqual(0, Read()["registrations"]);
            Assert.AreEqual(0, invoked);
        }

        [Test]
        public void InheritedGatesStopAtIgnoreParentButInactiveAncestorsStillMatter()
        {
            var button = Create("Play");
            var outer = Track(new GameObject("Outer", typeof(CanvasGroup)));
            outer.GetComponent<CanvasGroup>().interactable = false;
            var panel = Track(new GameObject("Panel", typeof(CanvasGroup)));
            panel.transform.SetParent(outer.transform, false);
            button.transform.SetParent(panel.transform, false);
            var group = panel.GetComponent<CanvasGroup>();
            group.blocksRaycasts = false;
            List<object> Groups(Map interaction) => (List<object>)interaction["canvasGroups"];
            Map Read() => (Map)Exec("trace_control", ("target", Target(button)))["interaction"];
            var groups = Groups(Read());
            Assert.AreEqual(2, groups.Count);
            Assert.AreEqual(false, ((Map)groups[0])["blocksRaycasts"]);
            Assert.AreEqual(false, ((Map)groups[1])["interactable"]);
            group.ignoreParentGroups = true;
            Assert.AreEqual(1, Groups(Read()).Count);
            outer.SetActive(false);
            Assert.AreEqual("Outer", ((Map)Read()["inactiveObject"])["name"]);
            group.enabled = false;
            Assert.AreEqual(false, ((Map)Groups(Read()).Single())["interactable"]);
        }

        // Keep raycast order deterministic without relying on a rendered frame in batch mode.
        public class TraceRaycaster : BaseRaycaster
        {
            public GameObject[] Hits;
            public override Camera eventCamera => null;
            public override int sortOrderPriority => int.MaxValue;
            public override void Raycast(PointerEventData data, List<RaycastResult> results)
            {
                if (Hits == null) return;
                foreach (var go in Hits)
                    results.Add(new RaycastResult { module = this, gameObject = go, index = results.Count, sortingOrder = -results.Count });
            }
        }

        [Test]
        public void PointFollowsFirstHandlerAndRetainsBlockersForAnIntendedTarget()
        {
            var intended = Create("Same");
            var covering = Create("Same");
            int invoked = 0;
            covering.onClick.AddListener(() => invoked++);
            var caster = Track(new GameObject("Probe")).AddComponent<TraceRaycaster>();
            var caption = covering.transform.GetChild(0).gameObject;
            caster.Hits = new[] { caption, intended.gameObject };
            var point = Exec("trace_control", ("x", 0.5), ("y", 0.5), ("space", "viewport"));
            AssertOk(point);
            Assert.AreEqual(ToolRegistry.GetObjectId(covering), ((Map)point["button"])["instanceId"]);
            var expected = Exec("trace_control", ("x", 0), ("y", 0), ("space", "image"), ("target", Target(intended)));
            AssertOk(expected);
            var hit = (Map)expected["hitTest"];
            Assert.AreEqual(false, hit["buttonIsClickReceiver"]);
            Assert.AreEqual(ToolRegistry.GetObjectId(covering), ((Map)hit["otherButton"])["instanceId"]);
            Assert.AreEqual(ToolRegistry.GetObjectId(intended), ((Map)expected["button"])["instanceId"]);
            caster.Hits = new[] { caster.gameObject, intended.gameObject };
            var blocked = Exec("trace_control", ("x", 0), ("y", 0));
            AssertError(blocked, "NO_BUTTON_RECEIVER");
            Assert.IsNotEmpty((List<object>)((Map)blocked["hitTest"])["hits"]);
            Assert.AreEqual(0, invoked);
            AssertError(Exec("trace_control", ("x", 1)), "INVALID_ARGS");
            AssertError(Exec("trace_control", ("space", "image")), "INVALID_ARGS");
            AssertError(Exec("trace_control", ("space", "viewport"), ("x", -1), ("y", 0)), "INVALID_ARGS");
        }

        [Test]
        public void RelatedDistinguishesTheSameMethodOnAnotherInstance()
        {
            var one = Create("One");
            var two = Create("Two");
            var a = one.gameObject.AddComponent<MissionRunner>();
            var b = two.gameObject.AddComponent<MissionRunner>();
            UnityEventTools.AddPersistentListener(one.onClick, a.Restart);
            UnityEventTools.AddPersistentListener(two.onClick, b.Restart);
            var result = Exec("trace_control", ("target", Target(one)));
            AssertOk(result);
            var related = (Map)result["related"];
            Assert.IsEmpty((List<object>)related["buttons"]);
            var match = (Map)((List<object>)related["otherReceivers"]).Single();
            Assert.AreEqual("Restart", match["method"]);
            Assert.AreEqual(ToolRegistry.GetObjectId(b), ((Map)match["target"])["instanceId"]);
        }

        [Test]
        public void NestedVariantSuppliesMethodWhileInstanceSuppliesArgument()
        {
            string id = AssetDatabase.CreateFolder("Assets", "ControlTrace_" + System.Guid.NewGuid().ToString("N"));
            folder = AssetDatabase.GUIDToAssetPath(id);
            Assert.IsNotEmpty(folder);
            var original = Create("Continue");
            var runner = original.gameObject.AddComponent<MissionRunner>();
            UnityEventTools.AddStringPersistentListener(original.onClick, runner.Apply, "base");
            var control = PrefabUtility.SaveAsPrefabAsset(original.gameObject, folder + "/Continue.prefab");
            var menu = Track(new GameObject("Menu"));
            var nested = (GameObject)PrefabUtility.InstantiatePrefab(control, menu.transform);
            Assert.IsNotNull(nested);
            var layout = PrefabUtility.SaveAsPrefabAsset(menu, folder + "/Menu.prefab");
            var variantRoot = Track((GameObject)PrefabUtility.InstantiatePrefab(layout));
            Set(variantRoot.GetComponentInChildren<Button>(), ".m_MethodName", "Restore");
            var variant = PrefabUtility.SaveAsPrefabAsset(variantRoot, folder + "/Variant.prefab");
            var instance = Track((GameObject)PrefabUtility.InstantiatePrefab(variant));
            var button = instance.GetComponentInChildren<Button>();
            Set(button, ".m_Arguments.m_StringArgument", "instance");
            var result = Exec("trace_control", ("target", Target(button.transform.GetChild(0))));
            AssertOk(result);
            var listener = (Map)((List<object>)result["listeners"]).Single();
            Assert.AreEqual("Restore", listener["method"]);
            Assert.AreEqual(Call, listener["propertyPath"]);
            Assert.AreEqual("instance", listener["argument"]);
            var sources = (Map)listener["sourceLayers"];
            var layers = (List<object>)result["layers"];
            var methodLayer = (Map)layers[(int)sources["m_MethodName"]];
            Assert.AreEqual(folder + "/Variant.prefab", methodLayer["assetPath"]);
            Assert.AreEqual(0, sources["m_Arguments.m_StringArgument"]);
            Assert.IsTrue(((List<object>)listener["methodHistory"]).Cast<Map>().Any(h => (string)h["method"] == "Apply"));
            var binding = (Map)listener["binding"];
            Assert.AreEqual("compiledCandidate", binding["status"]);
            Assert.AreEqual(typeof(MissionRunner).FullName, binding["declaringType"]);
            var source = (Map)binding["source"];
            StringAssert.EndsWith("MissionRunner.cs", (string)source["path"]);
            Assert.IsNotEmpty((List<object>)source["candidateLines"]);
            Assert.IsTrue(((List<object>)((Map)result["related"])["buttons"]).Cast<Map>()
                .Any(b => (bool)b["sameOriginalPrefabButton"]));
        }

        [Test]
        public void PagesAndReportsStaleBindingsWithoutCallingThem()
        {
            var button = Create("Start");
            var runner = button.gameObject.AddComponent<MissionRunner>();
            UnityEventTools.AddPersistentListener(button.onClick, runner.Restart);
            UnityEventTools.AddPersistentListener(button.onClick, runner.Restart);
            Set(button, ".m_MethodName", "NoSuchHandler");
            var result = Exec("trace_control", ("target", Target(button)), ("limit", 1));
            AssertOk(result);
            Assert.AreEqual(1, result["nextOffset"]);
            var first = (Map)((List<object>)result["listeners"]).Single();
            Assert.AreEqual("noMatchingMethod", ((Map)first["binding"])["status"]);
            result = Exec("trace_control", ("target", Target(button)), ("offset", 1));
            AssertOk(result);
            Assert.IsFalse(result.ContainsKey("nextOffset"));
            var second = (Map)((List<object>)result["listeners"]).Single();
            Assert.AreEqual("Restart", second["method"]);
        }

        static void Set(Button button, string suffix, string value)
        {
            using var so = new SerializedObject(button);
            using var property = so.FindProperty(Call + suffix);
            property.stringValue = value;
            so.ApplyModifiedPropertiesWithoutUndo();
            if (PrefabUtility.IsPartOfPrefabInstance(button))
                PrefabUtility.RecordPrefabInstancePropertyModifications(button);
        }
    }
}
#endif
