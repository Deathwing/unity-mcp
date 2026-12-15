#if UNITY_EDITOR
using System.Collections.Generic;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using Map = System.Collections.Generic.Dictionary<string,object>;

namespace UnityMCP.Tests
{
    public class SessionToolsTests
    {
        Scene scene;
        string asset;
        GameObject a, b;
        static Map Call(string action, params (string key,object value)[] args)
        {
            var data = new Map { ["action"]=action };
            foreach (var item in args) data[item.key]=item.value;
            return (Map)SessionTools.Run(data);
        }
        static Map Bind(GameObject obj)
        {
            var result=Call("bind",("target",new Map{["instanceId"]=ToolRegistry.GetObjectId(obj)}));
            Assert.IsFalse(result.ContainsKey("error"),MiniJSON.Serialize(result));
            return result;
        }
        [SetUp] public void SetUp()
        {
            if (!Application.isBatchMode && SceneManager.GetActiveScene().isDirty)
                Assert.Ignore("Use a disposable test project without unsaved scene changes.");
            scene=EditorSceneManager.NewScene(NewSceneSetup.EmptyScene,NewSceneMode.Single);
            asset=AssetDatabase.GenerateUniqueAssetPath("Assets/SessionTest.unity");
            a=new GameObject("Alpha"); b=new GameObject("Beta");
            SceneManager.MoveGameObjectToScene(a,scene); SceneManager.MoveGameObjectToScene(b,scene);
            Assert.IsTrue(EditorSceneManager.SaveScene(scene,asset));
        }
        [TearDown] public void TearDown()
        {
            if (string.IsNullOrEmpty(asset)) return;
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene,NewSceneMode.Single);
            AssetDatabase.DeleteAsset(asset);
        }
        [Test] public void SurvivesRenameAndReopenAndRejectsForeignProject()
        {
            var handle=(Map)Bind(a)["handle"];
            a.name="Changed"; EditorSceneManager.MarkSceneDirty(scene);
            Assert.IsTrue(EditorSceneManager.SaveScene(scene));
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene,NewSceneMode.Single);
            Assert.AreEqual(false,Call("resolve",("handle",handle))["available"]);
            scene=EditorSceneManager.OpenScene(asset,OpenSceneMode.Single);
            Assert.AreEqual("/Changed",Call("resolve",("handle",handle))["path"]);
            handle["project"]="foreign";
            Assert.IsTrue(Call("resolve",("handle",handle)).ContainsKey("error"));
        }
        [Test] public void IncrementalSubscriptionAndMissedCursorRecovery()
        {
            var start=Call("subscribe",("handles",new List<object>{Bind(a)["handle"],Bind(b)["handle"]}));
            string id=(string)start["watch"];
            try
            {
                Assert.AreEqual(0,((List<object>)Call("poll",("watch",id))["changed"]).Count);
                a.transform.position=Vector3.one;
                Assert.AreEqual(1,((List<object>)Call("poll",("watch",id))["changed"]).Count);
                var missed=Call("poll",("watch",id),("cursor",start["cursor"]));
                Assert.AreEqual(true,missed["resync"]);
                Assert.AreEqual(2,((List<object>)missed["changed"]).Count);
            }
            finally { Call("unsubscribe",("watch",id)); }
            Assert.IsTrue(Call("poll",("watch",id)).ContainsKey("error"));
        }
        [Test] public void ValidatesEveryRevisionBeforeEditingAndUndoesAsOneGroup()
        {
            Map Change(Map bound)=>new Map{["handle"]=bound["handle"],["expectedRevision"]=bound["revision"],["active"]=false};
            var changes=new List<object>{Change(Bind(a)),Change(Bind(b))};
            Assert.AreEqual(false,Call("apply",("changes",changes),("dryRun",true))["applied"]);
            b.name="Changed";
            Assert.AreEqual("STALE_EDIT",Call("apply",("changes",changes))["code"]);
            Assert.IsTrue(a.activeSelf);
            EditorSceneManager.MarkSceneDirty(scene);
            EditorSceneManager.SaveScene(scene);
            changes=new List<object>{Change(Bind(a)),Change(Bind(b))};
            Assert.AreEqual(true,Call("apply",("changes",changes))["applied"]);
            Assert.IsFalse(a.activeSelf || b.activeSelf);
            Undo.PerformUndo();
            Assert.IsTrue(a.activeSelf && b.activeSelf);
        }
    }
}
#endif
