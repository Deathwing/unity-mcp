// SceneViewToolsTests — manage_scene_view: bounds math for frame, and the
// look_through / frame / set round trip when a Scene view can exist (with
// graphics); under -nographics the tool answers NOT_SUPPORTED.

#if UNITY_EDITOR

using System.Collections.Generic;

using NUnit.Framework;

using UnityEditor;

using UnityEngine;

using static UnityMCP.Tests.PrefabAuthoringTests;

namespace UnityMCP.Tests
{
    public class SceneViewToolsTests
    {
        private readonly List<GameObject> _objects = new List<GameObject>();

        /// <summary>The did-you-mean of a tool error, or of the argument validator's enum check.</summary>
        internal static string DidYouMean(Dictionary<string, object> r)
        {
            if (r.TryGetValue("didYouMean", out var d)) return d as string;
            if (r.TryGetValue("argProblems", out var p) && p is List<object> l && l.Count > 0 && l[0] is Dictionary<string, object> first && first.TryGetValue("suggestion", out var s))
                return s as string;
            return null;
        }

        [TearDown]
        public void TearDown()
        {
            foreach (var go in _objects)
                if (go != null) Object.DestroyImmediate(go);
            _objects.Clear();
        }

        [Test]
        public void BoundsOf_EncapsulatesRenderersAndFallsBackToPositions()
        {
            var a = GameObject.CreatePrimitive(PrimitiveType.Cube);
            var b = GameObject.CreatePrimitive(PrimitiveType.Cube);
            _objects.Add(a);
            _objects.Add(b);
            b.transform.position = new Vector3(4, 0, 0);
            var bounds = SceneViewTools.BoundsOf(new[] { a, b });
            Assert.AreEqual(new Vector3(2, 0, 0), bounds.center);
            Assert.AreEqual(5f, bounds.size.x, 1e-4f);

            var empty = new GameObject("EmptyFrame");
            _objects.Add(empty);
            empty.transform.position = new Vector3(0, 3, 0);
            var eb = SceneViewTools.BoundsOf(new[] { empty });
            Assert.AreEqual(new Vector3(0, 3, 0), eb.center);

            // A renderer with nothing to draw (no mesh / no live particles) counts by its position.
            var hollow = new GameObject("HollowRenderer");
            _objects.Add(hollow);
            hollow.AddComponent<MeshRenderer>();
            hollow.transform.position = new Vector3(10, 0, 0);
            var hb = SceneViewTools.BoundsOf(new[] { a, hollow });
            Assert.Greater(hb.max.x, 10f, "the empty renderer's object is still framed");
        }

        [Test]
        public void LookThroughFrameSet_OrNotSupportedWithoutGraphics()
        {
            var camGo = new GameObject("LookCam");
            _objects.Add(camGo);
            var cam = camGo.AddComponent<Camera>();
            camGo.transform.SetPositionAndRotation(new Vector3(3, 4, -5), Quaternion.Euler(20, -30, 0));

            var r = Exec("manage_scene_view", ("action", "look_through"), ("camera", "/LookCam"));
            if (SystemInfo.graphicsDeviceType == UnityEngine.Rendering.GraphicsDeviceType.Null && SceneView.lastActiveSceneView == null)
            {
                AssertError(r, "NOT_SUPPORTED");
                return;
            }
            AssertOk(r);
            var view = SceneView.lastActiveSceneView ?? (SceneView)SceneView.sceneViews[0];
            Assert.Less(Quaternion.Angle(view.rotation, camGo.transform.rotation), 0.5f);
            var camPos = view.pivot - view.rotation * Vector3.forward * view.cameraDistance;
            Assert.Less(Vector3.Distance(camPos, camGo.transform.position), 0.05f, "the view camera sits where the camera is");

            AssertOk(Exec("manage_scene_view", ("action", "frame"), ("target", "/LookCam")));
            var set = Exec("manage_scene_view", ("action", "set"), ("pivot", L(1.0, 2.0, 3.0)), ("size", 4.0));
            AssertOk(set);
            Assert.AreEqual(new Vector3(1, 2, 3), view.pivot);
            AssertError(Exec("manage_scene_view", ("action", "frame")), "INVALID_ARGS");
            var bad = Exec("manage_scene_view", ("action", "look_thru"));
            AssertError(bad, "INVALID_ARGS");
            Assert.AreEqual("look_through", DidYouMean(bad));
        }

        private static bool NoSceneView(Dictionary<string, object> r)
        {
            if (SystemInfo.graphicsDeviceType != UnityEngine.Rendering.GraphicsDeviceType.Null || SceneView.lastActiveSceneView != null) return false;
            AssertError(r, "NOT_SUPPORTED");
            return true;
        }

        [Test]
        public void Set_InvalidSize_ChangesNothing()
        {
            var probe = Exec("manage_scene_view", ("action", "get"));
            if (NoSceneView(probe)) return;
            var view = SceneView.lastActiveSceneView ?? (SceneView)SceneView.sceneViews[0];
            var ortho = view.orthographic;
            var size = view.size;
            var r = Exec("manage_scene_view", ("action", "set"), ("orthographic", !ortho), ("size", -1.0));
            AssertError(r, "INVALID_ARGS");
            Assert.AreEqual(ortho, view.orthographic, "projection untouched when the size is invalid");
            Assert.AreEqual(size, view.size);
        }

#if UNITY_MCP_HAS_CINEMACHINE
        [Test]
        public void AlignCamera_MovesTheCinemachineCameraItself()
        {
            var vcam = new GameObject("FixVcam");
            _objects.Add(vcam);
            vcam.AddComponent<Unity.Cinemachine.CinemachineCamera>();
            var probe = Exec("manage_scene_view", ("action", "get"));
            if (NoSceneView(probe)) return;
            var view = SceneView.lastActiveSceneView ?? (SceneView)SceneView.sceneViews[0];
            AssertOk(Exec("manage_scene_view", ("action", "set"), ("pivot", L(5.0, 6.0, 7.0)), ("rotation", L(30.0, 45.0, 0.0)), ("size", 3.0)));

            Undo.IncrementCurrentGroup();
            var r = Exec("manage_scene_view", ("action", "align_camera"), ("camera", "/FixVcam"));
            AssertOk(r);
            Assert.Less(Vector3.Distance(view.camera.transform.position, vcam.transform.position), 1e-3f, "the CinemachineCamera moved, not a hidden stand-in");
            Assert.Less(Quaternion.Angle(view.camera.transform.rotation, vcam.transform.rotation), 0.1f);
            Assert.AreEqual("FixVcam", ((Dictionary<string, object>)r["camera"])["name"]);
            Undo.PerformUndo();
            Assert.AreEqual(Vector3.zero, vcam.transform.position, "one Ctrl+Z");
        }
#endif
    }
}

#endif
