#if UNITY_EDITOR && UNITY_MCP_HAS_UGUI
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.UI;
using Map = System.Collections.Generic.Dictionary<string, object>;
using Object = UnityEngine.Object;

namespace UnityMCP.Tests
{
    [Category("WritesProjectAssets")]
    public sealed class StudioContrastTests
    {
        string folder;

        [SetUp]
        public void Setup() => folder = AssetDatabase.GUIDToAssetPath(
            AssetDatabase.CreateFolder("Assets", "__Contrast" + Guid.NewGuid().ToString("N")));

        [TearDown]
        public void Clean() => AssetDatabase.DeleteAsset(folder);

        string Save(string name, Action<Image,Text> change = null)
        {
            var panel = new GameObject(name, typeof(RectTransform), typeof(Image)).GetComponent<Image>();
            try
            {
                panel.rectTransform.sizeDelta = new Vector2(300,100);
                panel.color = new Color32(16,32,48,255);
                var text = new GameObject("Label",typeof(RectTransform),typeof(Text)).GetComponent<Text>();
                text.transform.SetParent(panel.transform,false);
                text.rectTransform.sizeDelta = new Vector2(220,60);
                text.font = Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf");
                text.text = "Private label value";
                text.color = new Color32(240,232,224,255);
                change?.Invoke(panel,text);
                string path = folder + "/" + name + ".prefab";
                Assert.IsNotNull(PrefabUtility.SaveAsPrefabAsset(panel.gameObject,path));
                return path;
            }
            finally { Object.DestroyImmediate(panel.gameObject); }
        }

        Map Inspect(int offset=0,int limit=16) => StudioContrast.Inspect(new Map {
            ["target"] = folder, ["offset"] = offset, ["limit"] = limit
        });

        static Map Item(Map report)
        {
            Assert.AreEqual(0,report["skipped"],MiniJSON.Serialize(report));
            return (Map)((List<object>)report["items"]).Single();
        }

        [Test]
        public void EvidenceIsSortedBoundedAndNeverIncludesTheLabelText()
        {
            var second = Save("Zulu");
            var first = Save("Alpha");
            var before = File.ReadAllBytes(first);
            var report = Inspect(0,1);
            Assert.AreEqual(2,report["total"]);
            Assert.AreEqual(1,report["nextOffset"]);
            StringAssert.DoesNotContain("Private label value",MiniJSON.Serialize(report));
            var item = Item(report);
            Assert.AreEqual(first,item["path"]);
            Assert.AreEqual(AssetDatabase.AssetPathToGUID(first),item["guid"]);
            Assert.AreEqual("Alpha/Label[0]",item["objectPath"]);
            Assert.AreEqual("#F0E8E0",item["foreground"]);
            Assert.AreEqual("#102030",item["background"]);
            Assert.AreEqual(AssetDatabase.GetAssetDependencyHash(first).ToString(),item["dependencyHash"]);
            CollectionAssert.AreEqual(before,File.ReadAllBytes(first));
            var last = Inspect(1,1);
            Assert.AreEqual(second,Item(last)["path"]);
            Assert.IsFalse(last.ContainsKey("nextOffset"));
            Assert.AreEqual("INVALID_ARGS",Inspect(0,17)["code"]);
            Assert.AreEqual("INVALID_ARGS",Inspect(-1)["code"]);
            Assert.AreEqual("INVALID_ARGS",StudioContrast.Inspect(new Map { ["target"] = "Assets/../Assets" })["code"]);
        }

        [Test]
        public void PrefabEditsInvalidateEvidenceWithoutChangingTheLabelIdentity()
        {
            var path = Save("Panel");
            var first = Item(Inspect());
            var root = PrefabUtility.LoadPrefabContents(path);
            try
            {
                root.GetComponent<Image>().color = Color.white;
                PrefabUtility.SaveAsPrefabAsset(root,path);
            }
            finally { PrefabUtility.UnloadPrefabContents(root); }
            var second = Item(Inspect());
            Assert.AreEqual(first["guid"],second["guid"]);
            Assert.AreEqual(first["objectPath"],second["objectPath"]);
            Assert.AreNotEqual(first["dependencyHash"],second["dependencyHash"]);
            Assert.AreEqual("#FFFFFF",second["background"]);
        }

        [Test]
        public void AmbiguousColorsAndCoverageAreSkipped()
        {
            Save("Alpha",(p,t)=>p.color = new Color(0,0,0,.8f));
            Save("Tint",(p,t)=>t.color = new Color(1,1,1,.6f));
            Save("Group",(p,t)=>p.gameObject.AddComponent<CanvasGroup>().alpha = .5f);
            Save("Coverage",(p,t)=>t.rectTransform.anchoredPosition = new Vector2(200,0));
            Save("Styled",(p,t)=>t.gameObject.AddComponent<Outline>());
            Save("Markup",(p,t)=>t.text = "<color=red>Red</color>");
            Save("Sibling",(p,t)=>new GameObject("Cover",typeof(Image)).transform.SetParent(p.transform,false));
            var result = Inspect();
            Assert.AreEqual(7,result["skipped"],MiniJSON.Serialize(result));
            Assert.IsEmpty((List<object>)result["items"]);
        }
    }
}
#endif
