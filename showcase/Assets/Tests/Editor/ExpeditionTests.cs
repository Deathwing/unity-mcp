using System;
using System.Collections;
using System.Collections.Generic;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine.SceneManagement;
using System.Linq;
using UnityEngine;
using UnityEngine.TestTools;

public class ExpeditionTests
{
    // Exercise the same public commands that the development player exposes.
    static Dictionary<string,object> Call(string name, string key=null, object value=null)
    {
        var args=new Dictionary<string,object>();
        if (key!=null) args[key]=value;
        return (Dictionary<string,object>)Type.GetType("IslandCommands, Assembly-CSharp",true)
            .GetMethod(name).Invoke(null,new object[]{args});
    }

    static IEnumerator Travel(string target)
    {
        Call("Move","target",target);
        float deadline=Time.realtimeSinceStartup+25;
        while ((bool)Call("State")["moving"] && Time.realtimeSinceStartup<deadline) yield return null;
        Assert.That(Call("State")["moving"],Is.False,"Timed out walking to "+target);
    }

    const string RestoreKey = "Asterion.ExpeditionTests.SceneSetup";
    [Serializable] sealed class PreviousScene { public string path; public bool loaded, active; }
    [Serializable] sealed class PreviousSetup { public PreviousScene[] scenes; public string startScene; }

    [SetUp]
    public void PreserveSceneSetup()
    {
        if(!string.IsNullOrEmpty(SessionState.GetString(RestoreKey,""))) return;
        for (int i=0;i<SceneManager.sceneCount;i++)
        {
            var scene=SceneManager.GetSceneAt(i);
            if(scene.isDirty || (!Application.isBatchMode && string.IsNullOrEmpty(scene.path)))
                Assert.Ignore("Save open scenes before running the expedition Play Mode fixture.");
        }
        var previous=new PreviousSetup {
            scenes=EditorSceneManager.GetSceneManagerSetup().Select(s=>new PreviousScene { path=s.path, loaded=s.isLoaded, active=s.isActive }).ToArray(),
            startScene=AssetDatabase.GetAssetPath(EditorSceneManager.playModeStartScene)
        };
        SessionState.SetString(RestoreKey,JsonUtility.ToJson(previous));
        EditorSceneManager.playModeStartScene=null;
    }

    [UnityTearDown]
    public IEnumerator RestoreSceneSetup()
    {
        var saved=SessionState.GetString(RestoreKey,"");
        if(string.IsNullOrEmpty(saved)) yield break;
        if(Application.isPlaying) yield return new ExitPlayMode();
        var previous=JsonUtility.FromJson<PreviousSetup>(saved);
        EditorSceneManager.playModeStartScene=string.IsNullOrEmpty(previous.startScene)?null:AssetDatabase.LoadAssetAtPath<SceneAsset>(previous.startScene);
        if(previous.scenes.Length>0 && previous.scenes.All(s=>!string.IsNullOrEmpty(s.path)))
            EditorSceneManager.RestoreSceneManagerSetup(previous.scenes.Select(s=>new SceneSetup {path=s.path,isLoaded=s.loaded,isActive=s.active}).ToArray());
        else
            EditorSceneManager.NewScene(NewSceneSetup.DefaultGameObjects,NewSceneMode.Single);
        SessionState.EraseString(RestoreKey);
    }

    [UnityTest]
    public IEnumerator CrossBridgeRestorePortalAndRestart()
    {
        EditorSceneManager.OpenScene("Assets/Asterion.unity");
        yield return new EnterPlayMode();
        Call("Reset");
        yield return Travel("amber");
        yield return Travel("jade");
        Call("Bridge","broken",true);
        yield return Travel("frost");
        Assert.That(Call("State")["blocked"],Is.True);
        Assert.That(Call("State")["collected"],Is.EqualTo(2));
        Call("Bridge","broken",false);
        yield return Travel("frost");
        yield return Travel("portal");
        Assert.That(Call("State")["won"],Is.True);
        var reset=Call("Reset");
        Assert.That(reset["ready"],Is.True);
        Assert.That(reset["won"],Is.False);
        Assert.That(reset["collected"],Is.EqualTo(0));
        Assert.That(reset["bridgeBroken"],Is.False);
        var expedition = Type.GetType("IslandExpedition, Assembly-CSharp",true);
        var guide = expedition.GetMethod("Guide");
        var player = UnityEngine.Object.FindAnyObjectByType(expedition);
        for (int step=0;step<4;step++)
        {
            guide.Invoke(player,null);
            float deadline=Time.realtimeSinceStartup+25;
            while ((bool)Call("State")["moving"] && Time.realtimeSinceStartup<deadline) yield return null;
            Assert.That(Call("State")["moving"],Is.False);
            Assert.That(Call("State")["collected"],Is.EqualTo(Math.Min(3,step+1)));
        }
        Assert.That(Call("State")["won"],Is.True);
        yield return new ExitPlayMode();
    }
}


