// UguiRectMathTests — anchor preset names, the inspector's keep-rect math and
// Alt-snap, on plain RectTransforms (no uGUI package needed).

#if UNITY_EDITOR

using NUnit.Framework;

using UnityEngine;

namespace UnityMCP.Tests
{
    public class UguiRectMathTests
    {
        private static void AssertV(Vector2 expected, Vector2 actual, string what = null)
        {
            Assert.AreEqual(expected.x, actual.x, 1e-3, what + ".x");
            Assert.AreEqual(expected.y, actual.y, 1e-3, what + ".y");
        }

        [Test]
        public void Presets_AnchorsAndPivots()
        {
            Assert.IsTrue(UguiRectMath.TryPreset("top-left", out var mn, out var mx, out var pv));
            AssertV(new Vector2(0, 1), mn); AssertV(new Vector2(0, 1), mx); AssertV(new Vector2(0, 1), pv);
            Assert.IsTrue(UguiRectMath.TryPreset("bottom-right", out mn, out mx, out pv));
            AssertV(new Vector2(1, 0), mn); AssertV(new Vector2(1, 0), mx); AssertV(new Vector2(1, 0), pv);
            Assert.IsTrue(UguiRectMath.TryPreset("middle-center", out mn, out mx, out pv));
            AssertV(new Vector2(0.5f, 0.5f), mn); AssertV(new Vector2(0.5f, 0.5f), pv);
            Assert.IsTrue(UguiRectMath.TryPreset("stretch", out mn, out mx, out pv));
            AssertV(Vector2.zero, mn); AssertV(Vector2.one, mx); AssertV(new Vector2(0.5f, 0.5f), pv);
            Assert.IsTrue(UguiRectMath.TryPreset("top-stretch", out mn, out mx, out pv));
            AssertV(new Vector2(0, 1), mn); AssertV(new Vector2(1, 1), mx); AssertV(new Vector2(0.5f, 1), pv);
            Assert.IsTrue(UguiRectMath.TryPreset("stretch-left", out mn, out mx, out pv));
            AssertV(new Vector2(0, 0), mn); AssertV(new Vector2(0, 1), mx); AssertV(new Vector2(0, 0.5f), pv);
            Assert.IsFalse(UguiRectMath.TryPreset("upper-leftish", out _, out _, out _));
        }

        [Test]
        public void Presets_SynonymsAndReverseLookup()
        {
            Assert.AreEqual("middle-center", UguiRectMath.Normalize("center"));
            Assert.AreEqual("middle-center", UguiRectMath.Normalize("Middle_Centre"));
            Assert.AreEqual("stretch", UguiRectMath.Normalize("fill"));
            Assert.AreEqual("stretch", UguiRectMath.Normalize("stretch-stretch"));
            Assert.AreEqual("top-left", UguiRectMath.Normalize("TOP LEFT"));
            foreach (var n in UguiRectMath.PresetNames)
            {
                UguiRectMath.TryPreset(n, out var mn, out var mx, out _);
                Assert.AreEqual(n, UguiRectMath.PresetOf(mn, mx), n);
            }
            Assert.IsNull(UguiRectMath.PresetOf(new Vector2(0.2f, 0.2f), new Vector2(0.3f, 0.3f)));
        }

        [Test]
        public void KeepRect_PreservesCorners()
        {
            var parent = new Vector2(800, 600);
            // A 200x100 rect centered in the parent with center anchors.
            var oldMin = new Vector2(0.5f, 0.5f);
            var oldMax = new Vector2(0.5f, 0.5f);
            var offMin = new Vector2(-100, -50);
            var offMax = new Vector2(100, 50);
            var before = UguiRectMath.RectIn(parent, oldMin, oldMax, offMin, offMax);
            UguiRectMath.KeepRect(parent, oldMin, oldMax, offMin, offMax, Vector2.zero, Vector2.one, out var nMin, out var nMax);
            AssertV(new Vector2(300, 250), nMin, "offsetMin");
            AssertV(new Vector2(-300, -250), nMax, "offsetMax");
            var after = UguiRectMath.RectIn(parent, Vector2.zero, Vector2.one, nMin, nMax);
            Assert.AreEqual(before, after);
        }

        [Test]
        public void Snap_PointAxesKeepSize_StretchedAxesFill()
        {
            UguiRectMath.Snap(new Vector2(160, 30), new Vector2(0, 1), new Vector2(0, 1), out var sd, out var ap);
            AssertV(new Vector2(160, 30), sd);
            AssertV(Vector2.zero, ap);
            UguiRectMath.Snap(new Vector2(160, 30), new Vector2(0, 0), new Vector2(1, 0), out sd, out ap);
            AssertV(new Vector2(0, 30), sd, "stretched x fills, y keeps its height");
            UguiRectMath.Snap(new Vector2(160, 30), Vector2.zero, Vector2.one, out sd, out _);
            AssertV(Vector2.zero, sd);
        }

        [Test]
        public void RealRectTransform_KeepRectMatchesWorldCorners()
        {
            var parentGo = new GameObject("__McpRectParent", typeof(RectTransform));
            var childGo = new GameObject("__McpRectChild", typeof(RectTransform));
            try
            {
                var parent = (RectTransform)parentGo.transform;
                parent.sizeDelta = new Vector2(800, 600);
                var child = (RectTransform)childGo.transform;
                child.SetParent(parent, false);
                child.sizeDelta = new Vector2(200, 100);
                child.anchoredPosition = new Vector2(30, -40);
                var before = new Vector3[4];
                child.GetWorldCorners(before);

                UguiRectMath.TryPreset("top-right", out var mn, out var mx, out var pv);
                UguiRectMath.KeepRect(parent.rect.size, child.anchorMin, child.anchorMax, child.offsetMin, child.offsetMax, mn, mx, out var oMin, out var oMax);
                child.anchorMin = mn;
                child.anchorMax = mx;
                child.pivot = pv;
                child.offsetMin = oMin;
                child.offsetMax = oMax;
                var after = new Vector3[4];
                child.GetWorldCorners(after);
                for (var i = 0; i < 4; i++) Assert.AreEqual(0f, Vector3.Distance(before[i], after[i]), 1e-3, "corner " + i);
            }
            finally
            {
                Object.DestroyImmediate(childGo);
                Object.DestroyImmediate(parentGo);
            }
        }
    }
}

#endif
