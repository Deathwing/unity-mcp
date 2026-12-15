#if UNITY_EDITOR
using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using UnityEngine;
using static UnityMCP.Tests.PrefabAuthoringTests;
using Map = System.Collections.Generic.Dictionary<string, object>;
using Object = UnityEngine.Object;

namespace UnityMCP.Tests
{
    public class ScenePerceptionTests
    {
        Camera camera;
        GameObject front, back;
        const int Layer = 28;
        [SetUp]
        public void SetUp()
        {
            camera = new GameObject("Perception camera").AddComponent<Camera>();
            camera.transform.position = new Vector3(1000, 1000, 1000);
            camera.cullingMask = 1 << Layer;
            camera.aspect = 1;
            camera.orthographic = true;
            camera.orthographicSize = 4;
            front = Cube("Front", 3);
            back = Cube("Back", 8);
        }
        GameObject Cube(string name, float z)
        {
            var obj = GameObject.CreatePrimitive(PrimitiveType.Cube);
            obj.name = name;
            obj.layer = Layer;
            obj.transform.position = camera.transform.position + Vector3.forward * z;
            return obj;
        }
        [TearDown] public void Clean()
        {
            Object.DestroyImmediate(camera.gameObject);
            Object.DestroyImmediate(front);
            Object.DestroyImmediate(back);
        }
        Map Call(string action, params (string key, object value)[] extra)
        {
            var args = D(extra);
            args["cameraId"] = ToolRegistry.GetObjectId(camera);
            args["action"] = action;
            var result = (Map)ToolRegistry.Execute("scene_perception", args);
            AssertOk(result);
            return result;
        }

        [Test] public void InspectSamplesReportOcclusionAndLayerCulling()
        {
            var args = Call("inspect", ("instanceId", ToolRegistry.GetObjectId(back)));
            var row = ((IEnumerable<Map>)args["objects"]).Single();
            Assert.AreEqual(9, row["blockedSamples"]);
            CollectionAssert.Contains((string[])row["blockerIds"], ToolRegistry.GetObjectId(front));
            front.layer = Layer - 1;
            row = ((IEnumerable<Map>)Call("inspect", ("instanceId", ToolRegistry.GetObjectId(back)))["objects"]).Single();
            Assert.AreEqual(0, row["blockedSamples"]);
        }

        [Test] public void ProjectAndPickAgreeOnForegroundObject()
        {
            var point = front.transform.position;
            var projected = (float[])Call("project", ("x", point.x), ("y", point.y), ("z", point.z))["viewport"];
            Assert.That(projected[0], Is.EqualTo(.5f).Within(.0001f));
            var hits = (IEnumerable<Map>)Call("pick", ("x", projected[0]), ("y", projected[1]))["hits"];
            Assert.AreEqual(ToolRegistry.GetObjectId(front), hits.First()["instanceId"]);
            Assert.AreEqual(ToolRegistry.GetObjectId(back), hits.Skip(1).First()["instanceId"]);
            Assert.AreEqual(false, Call("project", ("x", point.x), ("y", point.y), ("z", point.z - 10))["inView"]);
        }
    }
}
#endif
