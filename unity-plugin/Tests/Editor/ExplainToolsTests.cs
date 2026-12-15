#if UNITY_EDITOR
using System.Collections.Generic;
using System.IO;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.UIElements;
using static UnityMCP.Tests.PrefabAuthoringTests;
using Map = System.Collections.Generic.Dictionary<string, object>;

namespace UnityMCP.Tests
{
    public class ExplainToolsTests
    {
        [Test]
        public void FollowsComponentOverrideBackToPrefabAndRejectsBadPaths()
        {
            EnsureRoot();
            var root = new GameObject("Root");
            var child = new GameObject("Lens");
            child.transform.SetParent(root.transform, false);
            GameObject instance = null;
            try
            {
                var asset = PrefabUtility.SaveAsPrefabAsset(root, Root + "/Rig.prefab");
                instance = (GameObject)PrefabUtility.InstantiatePrefab(asset);
                var lens = instance.transform.GetChild(0);
                lens.localPosition = Vector3.right * 3;
                PrefabUtility.RecordPrefabInstancePropertyModifications(lens);
                var handle = D(("instanceId", ToolRegistry.GetObjectId(lens.gameObject)));
                var response = Exec("explain", ("target", handle), ("componentType", "Transform"), ("propertyPath", "m_LocalPosition.x"));
                AssertOk(response);
                Assert.AreEqual(true, ((Map)response["source"])["prefabOverride"]);
                var layers = (List<object>)response["layers"];
                Assert.AreEqual(2, layers.Count);
                Assert.AreEqual(Root + "/Rig.prefab", ((Map)layers[1])["assetPath"]);
                Assert.AreEqual(0, ((Map)layers[1])["value"]);
                AssertError(Exec("explain", ("target", handle), ("propertyPath", "wrong")), "INVALID_ARGS");
            }
            finally
            {
                Object.DestroyImmediate(root);
                if (instance != null) Object.DestroyImmediate(instance);
                AssetDatabase.DeleteAsset(Root);
            }
        }

        [Test]
        public void ReportsShaderDefaultAndAuthoredMaterialValue()
        {
            var mat = new Material(Shader.Find("Sprites/Default"));
            try
            {
                mat.SetColor("_Color", Color.red);
                var result = Exec("explain", ("target", D(("instanceId", ToolRegistry.GetObjectId(mat)))), ("propertyPath", "_Color"));
                AssertOk(result);
                Assert.AreEqual("material", result["kind"]);
                var layer = (Map)((List<object>)result["layers"])[0];
                Assert.AreEqual("baseMaterial", layer["origin"]);
                Assert.AreEqual(true, layer["savedProperty"]);
                Assert.AreSame(layer, result["source"]);
                Assert.AreEqual(0, ((Map)result["resolvedValue"])["g"]);
                Assert.IsTrue(result.ContainsKey("shaderDefault"));
            }
            finally { Object.DestroyImmediate(mat); }
        }

        [Test]
        public void InlineDeclarationsAndInvalidLonghands()
        {
            var element = new VisualElement();
            element.style.width = 123;
            var result = ExplainTools.DescribeStyle(element, "width");
            Assert.AreEqual("inline", ((Map)result["source"])["origin"]);
            AssertError(ExplainTools.DescribeStyle(element, "no-such-property"), "INVALID_ARGS");
        }

        [Test]
        public void OffscreenCascadeReportsWinningRuleAndOverriddenDeclaration()
        {
            if (UitkPanels.RenderUnsupportedReason() != null) Assert.Ignore("Offscreen layout requires graphics.");
            EnsureRoot();
            try
            {
                var uss = Root + "/Rules.uss";
                var uxml = Root + "/Menu.uxml";
                File.WriteAllText(uss, "#Launch {width:224px;}\n.button {width:174px;}");
                File.WriteAllText(uxml, "<ui:UXML xmlns:ui=\"UnityEngine.UIElements\"><Style src=\"Rules.uss\"/><ui:Button name=\"Launch\" class=\"button\"/></ui:UXML>");
                AssetDatabase.ImportAsset(uss, ImportAssetOptions.ForceSynchronousImport);
                AssetDatabase.ImportAsset(uxml, ImportAssetOptions.ForceSynchronousImport);
                var response = Exec("explain", ("path", uxml), ("element", "#Launch"), ("propertyPath", "width"));
                AssertOk(response);
                Assert.AreEqual(224, response["resolvedValue"]);
#if UNITY_6000_6_OR_NEWER
                Assert.IsFalse(response.ContainsKey("incomplete"), MiniJSON.Serialize(response));
                var source = (Map)response["source"];
                Assert.AreEqual("#Launch", source["selector"]);
                Assert.AreEqual(uss, source["assetPath"]);
                Assert.AreEqual("224px", source["value"]);
                Assert.AreEqual(1, source["line"]);
                Assert.AreEqual(".button", ((Map)((List<object>)response["layers"])[1])["selector"]);
#endif
            }
            finally { AssetDatabase.DeleteAsset(Root); }
        }
    }
}
#endif
