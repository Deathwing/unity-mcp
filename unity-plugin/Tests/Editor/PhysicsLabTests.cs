#if UNITY_EDITOR
using NUnit.Framework;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;
using System.Collections;
using System.Threading.Tasks;
using static UnityMCP.Tests.PrefabAuthoringTests;
using Map = System.Collections.Generic.Dictionary<string, object>;

namespace UnityMCP.Tests
{
    public class PhysicsLabTests
    {
        [TestCase("drop")]
        [TestCase("breakage")]
        [TestCase("joint")]
        [TestCase("vehicle")]
        public void PlanNormalizesTrialWithoutStartingSimulation(string trial)
        {
            var result=Exec("physics_lab",("action","plan"),("trial",trial),("steps",20),("dt",.01));
            AssertOk(result);
            Assert.AreEqual(trial,result["trial"]);
            Assert.That((float)result["seconds"],Is.EqualTo(.2f).Within(.00001));
            Assert.That((float)result["mass"],Is.GreaterThan(0));
            if (!Application.isPlaying)
                AssertError(Exec("physics_lab",("action","simulate"),("trial",trial)),"NOT_SUPPORTED");
        }
        [UnityTest]
        public IEnumerator FixedJointRespondsToLoadAndCleansUp()
        {
            yield return new EnterPlayMode();
            var scenes = SceneManager.sceneCount;
            foreach (var force in new[] { 1f, 1000f })
            {
                var job = PhysicsLabTools.Run(new Map { ["action"]="simulate", ["trial"]="breakage",
                    ["breakForce"]=force, ["load"]=100, ["steps"]=15, ["dt"]=.02 }) as Task<object>;
                Assert.IsNotNull(job);
                float deadline = Time.realtimeSinceStartup + 20;
                while (!job.IsCompleted && Time.realtimeSinceStartup < deadline) yield return null;
                Assert.IsTrue(job.IsCompleted, "Timed out waiting for isolated scene cleanup.");
                var result = (Map)job.GetAwaiter().GetResult();
                Assert.AreEqual(scenes, SceneManager.sceneCount);
                Assert.AreEqual(force==1f, result["releaseObserved"]);
                if (force==1f)
                {
                    Assert.That((int)result["firstReleaseStep"],Is.InRange(1,15));
                    Assert.That((float)result["maxTravel"],Is.GreaterThan(.1f));
                }
                else Assert.AreEqual(-1,result["firstReleaseStep"]);
            }
        }

        [UnityTearDown]
        public IEnumerator LeavePlayMode()
        {
            if (Application.isPlaying) yield return new ExitPlayMode();
        }

        [Test] public void InvalidInputsNeverStartScene()
        {
            AssertError(Exec("physics_lab",("action","plan"),("trial","breakage"),("breakForce",-1)),"INVALID_ARGS");
            AssertError(Exec("physics_lab",("action","simulate"),("trial","vehicle"),("dt",1)),"INVALID_ARGS");
            AssertError(Exec("physics_lab",("action","plan"),("trial","vehicle"),("shape","sphere")),"INVALID_ARGS");
        }
    }
}
#endif
