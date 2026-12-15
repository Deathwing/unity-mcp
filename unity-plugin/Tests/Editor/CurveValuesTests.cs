// CurveValuesTests — JSON <-> AnimationCurve / Gradient / MinMaxCurve /
// MinMaxGradient coercion (pure parsing plus round trips through real
// serialized properties: a LineRenderer's width curve / color gradient and a
// ParticleSystem's MinMax structs).

#if UNITY_EDITOR

using System.Collections.Generic;
using System.Linq;

using NUnit.Framework;

using UnityEditor;

using UnityEngine;

using static UnityMCP.Tests.PrefabAuthoringTests;

namespace UnityMCP.Tests
{
    public class CurveValuesTests
    {
        private readonly List<GameObject> _objects = new List<GameObject>();

        [TearDown]
        public void TearDown()
        {
            foreach (var go in _objects)
                if (go != null) Object.DestroyImmediate(go);
            _objects.Clear();
        }

        private GameObject Make(string name)
        {
            var go = new GameObject(name);
            _objects.Add(go);
            return go;
        }

        // ── AnimationCurve ────────────────────────────────────────────

        [Test]
        public void Curve_NumberIsFlat_PresetsAndKeyLists()
        {
            Assert.IsTrue(CurveValues.TryParseCurve(2.5, out var flat, out var e), e);
            Assert.AreEqual(2, flat.length);
            Assert.AreEqual(2.5f, flat.Evaluate(0.5f), 1e-4f);

            Assert.IsTrue(CurveValues.TryParseCurve("fadeOut", out var fade, out e), e);
            Assert.AreEqual(1f, fade.Evaluate(0f), 1e-4f);
            Assert.AreEqual(0f, fade.Evaluate(1f), 1e-4f);

            Assert.IsTrue(CurveValues.TryParseCurve(L(L(1.0, 0.0), L(0.0, 1.0)), out var keyed, out e), e);
            Assert.AreEqual(0f, keyed.keys[0].time, "keys are sorted by time");
            Assert.AreEqual(1f, keyed.keys[0].value);

            Assert.IsTrue(CurveValues.TryParseCurve(D(("keys", L(D(("time", 0.0), ("value", 0.0)), D(("t", 1.0), ("v", 2.0)))), ("tangents", "linear")), out var linear, out e), e);
            Assert.AreEqual(1f, linear.Evaluate(0.5f), 1e-3f, "linear tangents interpolate linearly");

            Assert.IsFalse(CurveValues.TryParseCurve("fadeOt", out _, out e));
            StringAssert.Contains("fadeOut", e, "did-you-mean on preset names");
            Assert.IsFalse(CurveValues.TryParseCurve(L(L(0.0, 1.0, 2.0)), out _, out e));
            Assert.IsFalse(CurveValues.TryParseCurve(D(("tangents", "wobbly"), ("keys", L(L(0.0, 1.0)))), out _, out e));
        }

        [Test]
        public void Curve_ToJsonRoundTrips()
        {
            Assert.IsTrue(CurveValues.TryParseCurve(L(L(0.0, 0.2), L(0.4, 1.0), L(1.0, 0.0)), out var curve, out var e), e);
            var json = CurveValues.CurveToJson(curve);
            Assert.IsTrue(CurveValues.TryParseCurve(json, out var again, out e), e);
            Assert.AreEqual(curve.length, again.length);
            for (var i = 0; i < curve.length; i++)
            {
                Assert.AreEqual(curve.keys[i].time, again.keys[i].time, 1e-3f);
                Assert.AreEqual(curve.keys[i].value, again.keys[i].value, 1e-3f);
                Assert.AreEqual(curve.keys[i].inTangent, again.keys[i].inTangent, 1e-3f);
                Assert.AreEqual(curve.keys[i].outTangent, again.keys[i].outTangent, 1e-3f);
            }
        }

        // ── Gradient ──────────────────────────────────────────────────

        [Test]
        public void Gradient_StopsKeysAndRoundTrip()
        {
            Assert.IsTrue(CurveValues.TryParseGradient(L(L(0.0, "#FF0000"), L(1.0, "#0000FF00")), out var g, out var e), e);
            Assert.AreEqual(2, g.colorKeys.Length);
            Assert.AreEqual(Color.red, g.Evaluate(0f));
            Assert.AreEqual(1f, g.Evaluate(0f).a, 1e-3f);
            Assert.AreEqual(0f, g.Evaluate(1f).a, 1e-3f, "stop alpha becomes an alpha key");

            Assert.IsTrue(CurveValues.TryParseGradient("#00FF00", out var flat, out e), e);
            Assert.AreEqual(Color.green, flat.Evaluate(0.5f));

            Assert.IsTrue(CurveValues.TryParseGradient(D(("colorKeys", L(L(0.0, "#FFFFFF"), L(1.0, "#000000"))), ("alphaKeys", L(L(0.0, 1.0), L(0.5, 0.25), L(1.0, 1.0))), ("mode", "Fixed")), out var full, out e), e);
            Assert.AreEqual(GradientMode.Fixed, full.mode);
            Assert.AreEqual(3, full.alphaKeys.Length);

            var json = CurveValues.GradientToJson(full);
            Assert.IsTrue(CurveValues.TryParseGradient(json, out var again, out e), e);
            Assert.AreEqual(full.mode, again.mode);
            Assert.AreEqual(full.colorKeys.Length, again.colorKeys.Length);
            Assert.AreEqual(full.alphaKeys[1].alpha, again.alphaKeys[1].alpha, 1e-3f);

            var nine = Enumerable.Range(0, 9).Select(i => (object)L(i / 8.0, "#FFFFFF")).ToList();
            Assert.IsFalse(CurveValues.TryParseGradient(nine, out _, out e));
            StringAssert.Contains("at most 8", e);
            Assert.IsFalse(CurveValues.TryParseGradient(D(("mode", "Smooth"), ("colorKeys", L("#FFF"))), out _, out e));
        }

        [Test]
        public void SerializedEdit_WritesCurvesAndGradients_AndSnapshotsThemCompactly()
        {
            var lr = Make("CurveLine").AddComponent<LineRenderer>();
            var so = new SerializedObject(lr);
            var changes = new List<object>();
            var problems = new List<object>();
            Assert.IsTrue(SerializedEdit.TryApply(so, D(
                ("m_Parameters.widthCurve", L(L(0.0, 1.0), L(1.0, 0.25))),
                ("m_Parameters.colorGradient", L("#FF0000", "#0000FF"))), changes, problems), SerializedEdit.Summarize(problems));
            so.ApplyModifiedPropertiesWithoutUndo();
            Assert.AreEqual(0.25f, lr.widthCurve.Evaluate(1f), 1e-3f);
            Assert.AreEqual(Color.blue, lr.colorGradient.Evaluate(1f));

            var after = (Dictionary<string, object>)((Dictionary<string, object>)changes[0])["after"];
            Assert.IsTrue(after.ContainsKey("keys"), "AnimationCurve snapshots as {keys:[…]}");
        }

#if UNITY_MCP_HAS_PARTICLESYSTEM
        // ── MinMaxCurve / MinMaxGradient ──────────────────────────────

        private SerializedProperty PsProp(out SerializedObject so, string path)
        {
            var ps = Make("CurvePS").AddComponent<ParticleSystem>();
            so = new SerializedObject(ps);
            return so.FindProperty(path);
        }

        private static object AssignAndRead(SerializedProperty p, object value)
        {
            Assert.IsTrue(SerializedEdit.TryAssign(p, value, out var e), e);
            return CurveValues.MinMaxToJson(p);
        }

        [Test]
        public void MinMaxCurve_AllModes_RoundTrip()
        {
            var p = PsProp(out var so, "InitialModule.startLifetime");
            Assert.IsTrue(CurveValues.IsMinMax(p));

            Assert.AreEqual(5.0, (double)AssignAndRead(p, 5.0), 1e-4);
            Assert.AreEqual(CurveValues.CurveConstant, p.FindPropertyRelative("minMaxState").intValue);

            var two = (Dictionary<string, object>)AssignAndRead(p, L(2.0, 4.0));
            Assert.AreEqual(2.0, (double)two["min"], 1e-4);
            Assert.AreEqual(4.0, (double)two["max"], 1e-4);
            Assert.AreEqual(two["max"], ((Dictionary<string, object>)AssignAndRead(p, two))["max"], "the {min,max} output parses back");

            var curve = (Dictionary<string, object>)AssignAndRead(p, D(("curve", L(L(0.0, 0.0), L(1.0, 1.0))), ("multiplier", 3.0)));
            Assert.AreEqual(CurveValues.CurveCurve, p.FindPropertyRelative("minMaxState").intValue);
            Assert.AreEqual(3.0, (double)curve["multiplier"], 1e-4);
            var curveAgain = (Dictionary<string, object>)AssignAndRead(p, curve);
            Assert.AreEqual(MiniJSON.Serialize(curve), MiniJSON.Serialize(curveAgain), "curve mode round trips");

            var twoCurves = (Dictionary<string, object>)AssignAndRead(p, D(("curveMin", "fadeOut"), ("curveMax", "one")));
            Assert.AreEqual(CurveValues.CurveTwoCurves, p.FindPropertyRelative("minMaxState").intValue);
            Assert.IsTrue(twoCurves.ContainsKey("curveMin") && twoCurves.ContainsKey("curveMax"));
            Assert.AreEqual(MiniJSON.Serialize(twoCurves), MiniJSON.Serialize(AssignAndRead(p, twoCurves)));

            AssignAndRead(p, "bell");
            Assert.AreEqual(CurveValues.CurveCurve, p.FindPropertyRelative("minMaxState").intValue, "a preset name is a curve");

            AssignAndRead(p, D(("minMaxState", 3L), ("minScalar", 1.0), ("scalar", 9.0)));
            Assert.AreEqual(9f, p.FindPropertyRelative("scalar").floatValue, "raw serialized fields pass through");

            Assert.IsFalse(SerializedEdit.TryAssign(p, D(("mode", "twoCurvez")), out var err));
            StringAssert.Contains("twoCurves", err);
            Assert.IsFalse(SerializedEdit.TryAssign(p, D(("constnt", 1.0)), out err));
            StringAssert.Contains("constant", err);

            so.ApplyModifiedPropertiesWithoutUndo();
        }

        [Test]
        public void MinMaxGradient_AllModes_RoundTrip()
        {
            var p = PsProp(out var so, "InitialModule.startColor");
            Assert.AreEqual("#FF8800", AssignAndRead(p, "#FF8800"));
            Assert.AreEqual(CurveValues.GradColor, p.FindPropertyRelative("minMaxState").intValue);

            var two = (Dictionary<string, object>)AssignAndRead(p, L("#FF0000", "#00FF00"));
            Assert.AreEqual(CurveValues.GradTwoColors, p.FindPropertyRelative("minMaxState").intValue);
            Assert.AreEqual("#FF0000", two["min"]);
            Assert.AreEqual(MiniJSON.Serialize(two), MiniJSON.Serialize(AssignAndRead(p, two)));

            var grad = (Dictionary<string, object>)AssignAndRead(p, D(("gradient", L(L(0.0, "#FFFFFF"), L(1.0, "#FF000000")))));
            Assert.AreEqual(CurveValues.GradGradient, p.FindPropertyRelative("minMaxState").intValue);
            Assert.AreEqual(MiniJSON.Serialize(grad), MiniJSON.Serialize(AssignAndRead(p, grad)));

            var bare = AssignAndRead(p, D(("colorKeys", L(L(0.0, "#00FFFF"), L(1.0, "#FF00FF")))));
            Assert.IsTrue(((Dictionary<string, object>)bare).ContainsKey("gradient"), "a bare gradient object means Gradient mode");

            var twoGrad = (Dictionary<string, object>)AssignAndRead(p, D(("gradientMin", "#000000"), ("gradientMax", L("#FFFFFF", "#000000"))));
            Assert.AreEqual(CurveValues.GradTwoGradients, p.FindPropertyRelative("minMaxState").intValue);
            Assert.AreEqual(MiniJSON.Serialize(twoGrad), MiniJSON.Serialize(AssignAndRead(p, twoGrad)));

            var random = (Dictionary<string, object>)AssignAndRead(p, D(("randomColor", L(L(0.0, "#FF0000"), L(1.0, "#0000FF")))));
            Assert.AreEqual(CurveValues.GradRandomColor, p.FindPropertyRelative("minMaxState").intValue);
            Assert.AreEqual(MiniJSON.Serialize(random), MiniJSON.Serialize(AssignAndRead(p, random)));

            Assert.IsFalse(SerializedEdit.TryAssign(p, D(("gradiant", "#FFF")), out var err));
            StringAssert.Contains("gradient", err);
            so.ApplyModifiedPropertiesWithoutUndo();
        }

        [Test]
        public void GetObjectData_ShowsMinMaxCompactly()
        {
            var go = Make("CurveDataPS");
            var ps = go.AddComponent<ParticleSystem>();
            var main = ps.main;
            main.startLifetime = new ParticleSystem.MinMaxCurve(1.5f, 3f);
            var so = new SerializedObject(ps);
            var v = ToolRegistry.SerializedPropertyToValue(so.FindProperty("InitialModule.startLifetime"));
            var d = (Dictionary<string, object>)v;
            Assert.AreEqual(1.5, (double)d["min"], 1e-4);
            Assert.AreEqual(3.0, (double)d["max"], 1e-4);
        }
#endif
    }
}

#endif
