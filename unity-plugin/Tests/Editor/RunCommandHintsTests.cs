// RunCommandHintsTests — the "a native tool already does this" rule table:
// positive/negative matches, literal/comment handling, de-duplication and the
// cap, and a live-registry audit that every referenced tool, action and
// example argument exists.

#if UNITY_EDITOR

using System;
using System.Collections.Generic;
using System.Linq;

using NUnit.Framework;

namespace UnityMCP.Tests
{
    public class RunCommandHintsTests
    {
        private static List<string> Keys(string code) => RunCommandHints.Keys(RunCommandHints.Match(code));

        [TestCase("var go = GameObject.Find(\"A\"); PrefabUtility.SaveAsPrefabAsset(go, \"Assets/A.prefab\");", "manage_prefab create")]
        [TestCase("PrefabUtility.SaveAsPrefabAssetAndConnect(go, path, InteractionMode.UserAction);", "manage_prefab create")]
        [TestCase("var root = PrefabUtility.LoadPrefabContents(path); PrefabUtility.UnloadPrefabContents(root);", "manage_prefab edit_contents")]
        [TestCase("using (var scope = new PrefabUtility.EditPrefabContentsScope(path)) { }", "manage_prefab edit_contents")]
        [TestCase("PrefabUtility.ApplyPrefabInstance(go, InteractionMode.UserAction);", "manage_prefab apply")]
        [TestCase("PrefabUtility.UnpackPrefabInstance(go, PrefabUnpackMode.Completely, InteractionMode.UserAction);", "manage_prefab unpack")]
        [TestCase("Undo.PerformUndo();", "manage_undo undo")]
        [TestCase("UnityEditor.Undo.PerformRedo();", "manage_undo redo")]
        [TestCase("UnityEditorInternal.InternalEditorUtility.AddTag(\"Enemy\");", "manage_project_settings add_tag")]
        [TestCase("return InternalEditorUtility.tags;", "manage_project_settings list_tags")]
        [TestCase("var so = new SerializedObject(AssetDatabase.LoadAllAssetsAtPath(\"ProjectSettings/TagManager.asset\")[0]);", "manage_project_settings set_layer")]
        [TestCase("PlayerSettings.companyName = \"Acme\";", "manage_project_settings set")]
        [TestCase("Time.fixedDeltaTime = 0.01f;", "manage_project_settings set")]
        [TestCase("QualitySettings.vSyncCount = 0;", "manage_project_settings set")]
        [TestCase("return PlayerSettings.productName;", "manage_project_settings get")]
        [TestCase("var f = t.GetField(\"m_Hp\", BindingFlags.NonPublic | BindingFlags.Instance); return f.GetValue(c);", "reflect get_value")]
        [TestCase("t.GetMethod(\"Reset\", BindingFlags.NonPublic | BindingFlags.Instance).Invoke(c, null);", "invoke_member call")]
        [TestCase("t.GetField(\"m_Hp\", BindingFlags.NonPublic | BindingFlags.Instance).SetValue(c, 5);", "invoke_member set_value")]
        [TestCase("var cfg = ScriptableObject.CreateInstance<EnemyConfig>(); AssetDatabase.CreateAsset(cfg, \"Assets/E.asset\");", "manage_scriptable_object create")]
        [TestCase("var m = new Material(Shader.Find(\"Standard\")); AssetDatabase.CreateAsset(m, \"Assets/M.mat\");", "manage_material create")]
        [TestCase("AssetDatabase.MoveAsset(\"Assets/A.mat\", \"Assets/B/A.mat\");", "manage_asset move")]
        [TestCase("AssetDatabase.CopyAsset(a, b);", "manage_asset copy")]
        [TestCase("AssetDatabase.DeleteAsset(\"Assets/A.mat\");", "manage_asset delete")]
        [TestCase("EditorSceneManager.OpenScene(\"Assets/Scenes/Main.unity\");", "manage_scene load")]
        [TestCase("UnityEditor.SceneManagement.EditorSceneManager.SaveScene(scene);", "manage_scene save")]
        [TestCase("Physics.Raycast(Vector3.up * 10, Vector3.down, out var hit);", "manage_physics raycast")]
        [TestCase("Selection.activeObject = go;", "set_selection")]
        [TestCase("return Selection.activeGameObject.name;", "get_selection")]
        [TestCase("ScreenCapture.CaptureScreenshot(\"shot.png\");", "camera_capture")]
        [TestCase("cam.targetTexture = rt; cam.Render(); tex.ReadPixels(r, 0, 0); File.WriteAllBytes(p, tex.EncodeToPNG());", "camera_capture")]
        [TestCase("EditorApplication.isPlaying = true;", "manage_editor play")]
        [TestCase("EditorApplication.isPlaying = false;", "manage_editor stop")]
        [TestCase("EditorApplication.EnterPlaymode();", "manage_editor play")]
        [TestCase("var t = Type.GetType(\"UnityEditor.LogEntries, UnityEditor\");", "read_console")]
        [TestCase("mat.SetColor(\"_BaseColor\", Color.red); var m = AssetDatabase.LoadAssetAtPath<Material>(p);", "manage_material set_color")]
        [TestCase("renderer.sharedMaterial.SetFloat(\"_Smoothness\", 0.2f);", "manage_material set_property")]
        [TestCase("var rb = go.AddComponent<Rigidbody>();", "manage_gameobject add_component")]
        [TestCase("var so = new SerializedObject(comp); so.FindProperty(\"speed\").floatValue = 2; so.ApplyModifiedProperties();", "manage_gameobject set_properties")]
        [TestCase("go.transform.position = new Vector3(0, 1, 0);", "manage_transform set")]
        [TestCase("BuildPipeline.BuildPlayer(opts);", "manage_build build")]
        [TestCase("File.WriteAllText(\"Assets/Scripts/Foo.cs\", src);", "manage_script create")]
        [TestCase("Lightmapping.BakeAsync();", "manage_rendering bake_lighting")]
        [TestCase("GraphicsSettings.defaultRenderPipeline = urp;", "manage_rendering set_pipeline_asset")]
        [TestCase("var bloom = profile.Add<Bloom>(true); bloom.intensity.Override(2f);", "manage_rendering add_override")]
        [TestCase("rendererData.rendererFeatures.Add(feature);", "manage_rendering add_renderer_feature")]
        [TestCase("RenderSettings.fog = true; RenderSettings.fogColor = Color.gray;", "manage_rendering set_lighting")]
        public void Pattern_HintsTheNativeTool(string code, string expected)
        {
            CollectionAssert.Contains(Keys(code), expected, "code: " + code);
        }

        [TestCase("return 1 + 2;")]
        [TestCase("var list = new List<int> { 1, 2, 3 }; return list.Sum();")]
        [TestCase("Debug.Log(\"hello\"); return Application.unityVersion;")]
        [TestCase("var x = Mathf.Clamp(5, 0, 3); return x * 2;")]
        [TestCase("return string.Join(\",\", Enumerable.Range(0, 5));")]
        public void UnrelatedCode_HasNoHints(string code)
        {
            CollectionAssert.IsEmpty(Keys(code), "code: " + code);
            CollectionAssert.IsEmpty(RunCommandHints.Build(code));
        }

        [Test]
        public void StringsAndComments_DoNotTrigger()
        {
            CollectionAssert.IsEmpty(Keys("Debug.Log(\"PrefabUtility.SaveAsPrefabAsset Undo.PerformUndo()\");"));
            CollectionAssert.IsEmpty(Keys("// Undo.PerformUndo();\n/* EditorSceneManager.OpenScene(p); */ return 1;"));
            CollectionAssert.IsEmpty(Keys("var s = @\"Physics.Raycast(a, b)\"; return s;"));
        }

        [Test]
        public void LookalikesAndComparisons_DoNotTrigger()
        {
            CollectionAssert.DoesNotContain(Keys("Physics2D.Raycast(a, b);"), "manage_physics raycast");
            CollectionAssert.DoesNotContain(Keys("if (EditorApplication.isPlaying == true) return 1;"), "manage_editor play");
            CollectionAssert.DoesNotContain(Keys("var same = Selection.activeObject == go;"), "set_selection");
            CollectionAssert.DoesNotContain(Keys("var prop = block; prop.SetColor(\"_Tint\", c);"), "manage_material set_color");
            CollectionAssert.DoesNotContain(Keys("var asm = typeof(Foo).Assembly; return asm.GetTypes().Length;"), "reflect get_value");
        }

        [Test]
        public void Hints_AreDeduplicatedAndCapped()
        {
            var code = "Undo.PerformUndo(); Undo.PerformUndo(); PrefabUtility.SaveAsPrefabAsset(a, p); " +
                       "AssetDatabase.MoveAsset(a, b); EditorSceneManager.OpenScene(s); Physics.Raycast(o, d); Selection.activeObject = x;";
            var keys = Keys(code);
            Assert.AreEqual(keys.Count, keys.Distinct().Count(), "one hint per tool+action");
            Assert.GreaterOrEqual(keys.Count, 6);
            var payload = RunCommandHints.Build(code);
            Assert.AreEqual(RunCommandHints.MaxHints, payload.Count);
            // Table order: the prefab rule outranks the undo rule.
            var first = (Dictionary<string, object>)payload[0];
            Assert.AreEqual("manage_prefab", first["tool"]);
        }

        [Test]
        public void Payload_HasToolActionReasonExampleRule()
        {
            var payload = RunCommandHints.Build("Undo.PerformUndo();");
            Assert.AreEqual(1, payload.Count);
            var hint = (Dictionary<string, object>)payload[0];
            Assert.AreEqual("manage_undo", hint["tool"]);
            Assert.AreEqual("undo", hint["action"]);
            Assert.IsNotEmpty((string)hint["reason"]);
            Assert.AreEqual("undo", ((Dictionary<string, object>)hint["example"])["action"]);
            Assert.AreEqual("undo", hint["rule"]);

            var noAction = (Dictionary<string, object>)RunCommandHints.Build("Selection.activeObject = go;")[0];
            Assert.AreEqual("set_selection", noAction["tool"]);
            Assert.IsFalse(noAction.ContainsKey("action"));
        }

        [Test]
        public void RuleIds_AreUnique()
        {
            var ids = RunCommandHints.Rules.Select(r => r.Id).ToList();
            Assert.AreEqual(ids.Count, ids.Distinct().Count(), "duplicate rule id");
        }

        [Test]
        public void EveryRule_ReferencesALiveToolActionAndDeclaredParams()
        {
            var tools = new HashSet<string>(ToolRegistry.GetToolNames());
            var problems = new List<string>();
            foreach (var rule in RunCommandHints.Rules)
            {
                if (!tools.Contains(rule.Tool))
                {
                    problems.Add($"{rule.Id}: tool '{rule.Tool}' is not registered");
                    continue;
                }
                var parameters = ToolRegistry.GetParams(rule.Tool);
                var actionParam = parameters.FirstOrDefault(p => p.Name == "action");
                if (rule.Action != null)
                {
                    if (actionParam?.EnumValues == null || !actionParam.EnumValues.Contains(rule.Action))
                        problems.Add($"{rule.Id}: {rule.Tool} has no action '{rule.Action}'");
                }
                else if (actionParam != null && actionParam.Required)
                {
                    problems.Add($"{rule.Id}: {rule.Tool} requires an action but the rule names none");
                }
                var declared = new HashSet<string>(parameters.Select(p => p.Name));
                foreach (var key in rule.Example.Keys)
                    if (!declared.Contains(key)) problems.Add($"{rule.Id}: example arg '{key}' is not a parameter of {rule.Tool}");
                if (rule.Action != null && !Equals(rule.Example["action"], rule.Action))
                    problems.Add($"{rule.Id}: example action does not match");
            }
            Assert.IsEmpty(problems, string.Join("\n", problems));
        }

        [Test]
        public void KeepLiterals_StripsOnlyComments()
        {
            var text = RunCommandUsage.StripLiteralsAndComments("var p = \"ProjectSettings/TagManager.asset\"; // TagManager\nvar c = 'x';", true);
            StringAssert.Contains("\"ProjectSettings/TagManager.asset\"", text);
            StringAssert.Contains("'x'", text);
            StringAssert.DoesNotContain("// TagManager", text);
            Assert.AreEqual(RunCommandUsage.StripLiteralsAndComments("a(\"b\");"), RunCommandUsage.StripLiteralsAndComments("a(\"b\");", false));
        }

        [Test]
        public void UsageLog_AggregatesCouldHaveUsed()
        {
            string Line(int day, params string[] hints) =>
                RunCommandUsage.FormatLine(new DateTime(2026, 1, day, 0, 0, 0, DateTimeKind.Utc), true, 1, 1, new List<string>(), hints.ToList());
            var report = RunCommandUsage.Aggregate(new[]
            {
                Line(1, "manage_prefab create", "manage_undo undo"),
                Line(2, "manage_prefab create"),
                Line(3),
            });
            Assert.AreEqual(2, report["hintedRuns"]);
            var ranking = (List<object>)report["couldHaveUsed"];
            Assert.AreEqual(2, ranking.Count);
            var top = (Dictionary<string, object>)ranking[0];
            Assert.AreEqual("manage_prefab", top["tool"]);
            Assert.AreEqual("create", top["action"]);
            Assert.AreEqual(2, top["count"]);
            Assert.AreEqual("2026-01-02T00:00:00.0000000Z", top["lastSeen"]);
            // A line without hints keeps the legacy shape.
            var parsed = (Dictionary<string, object>)MiniJSON.Deserialize(Line(4));
            Assert.IsFalse(parsed.ContainsKey("hints"));
        }
    }
}

#endif
