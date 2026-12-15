#if UNITY_EDITOR
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.Animations;
using UnityEngine;
using UnityEngine.TestTools;
using static UnityMCP.Tests.PrefabAuthoringTests;

namespace UnityMCP.Tests
{
    public class SpriteSheetToolsTests
    {
        private const string Sheet = Root + "/Sheet.png";
        private const string Clip = Root + "/Walk.anim";
        private const string Controller = Root + "/Hero.controller";

        [SetUp]
        public void Setup()
        {
            EnsureRoot();
            AssertOk(Exec("manage_texture", ("action", "create"), ("assetPath", Sheet), ("width", 16), ("height", 8)));
        }

        [TearDown]
        public void Cleanup() => AssetDatabase.DeleteAsset(Root);

        private static Dictionary<string, object> Grid()
        {
            var result = Exec("manage_sprite_sheet", ("action", "slice"), ("assetPath", Sheet),
                ("grid", D(("columns", 2), ("rows", 1))), ("confirm", true));
            if (result.TryGetValue("code", out var code) && Equals(code, ToolErrorCodes.NotSupported))
                Assert.Ignore("Requires com.unity.2d.sprite");
            AssertOk(result);
            return result;
        }

        private static Dictionary<string, object> Animate(string secondFrame) =>
            Exec("manage_sprite_sheet", ("action", "create_animation"), ("assetPath", Sheet), ("controllerPath", Controller),
                ("clips", L(D(("assetPath", Clip), ("frames", L("frame_0", secondFrame)), ("fps", 8)))));

        [UnityTest]
        public System.Collections.IEnumerator PreviewAndInvalidInputsPreserveMetadataAndOutputs()
        {
            var bytes = File.ReadAllBytes(Sheet + ".meta");
            var preview = ToolRegistry.Execute("manage_sprite_sheet", D(("action", "slice"), ("assetPath", Sheet),
                ("grid", D(("columns", 2), ("rows", 1))), ("dryRun", true), ("scope", Root)));
            if (preview is Task<object> scan)
            {
                while (!scan.IsCompleted) yield return null;
                preview = scan.GetAwaiter().GetResult();
            }
            var result = (Dictionary<string, object>)preview;
            if (result.TryGetValue("code", out var code) && Equals(code, ToolErrorCodes.NotSupported))
                Assert.Ignore("Requires com.unity.2d.sprite");
            AssertOk(result);
            AssertError(Exec("manage_sprite_sheet", ("action", "slice"), ("assetPath", Sheet),
                ("grid", D(("columns", 3), ("rows", 1)))), ToolErrorCodes.InvalidArgs);
            CollectionAssert.AreEqual(bytes, File.ReadAllBytes(Sheet + ".meta"));
            Grid();
            AssertError(Animate("absent"), ToolErrorCodes.InvalidArgs);
            Assert.IsFalse(File.Exists(Clip));
            Assert.IsFalse(File.Exists(Controller));
        }

        [UnityTest]
        public System.Collections.IEnumerator ReslicePreservesClipReferencesAndRetriesLeaveAuthoredAssetsIntact()
        {
            var initial = Grid();
            AssertOk(Animate("frame_1"));
            var controller = AssetDatabase.LoadAssetAtPath<AnimatorController>(Controller);
            var clip = AssetDatabase.LoadAssetAtPath<AnimationClip>(Clip);
            Assert.AreEqual(clip, controller.layers[0].stateMachine.defaultState.motion);
            Assert.AreEqual(true, Animate("frame_1")["alreadyExists"]);
            AssertError(Animate("frame_0"), ToolErrorCodes.InvalidArgs);
            var frames = L(D(("name", "frame_0"), ("x", 0), ("y", 0), ("width", 7), ("height", 8)),
                D(("name", "frame_1"), ("x", 8), ("y", 0), ("width", 8), ("height", 8)));
            var previewArgs = D(("action", "slice"), ("assetPath", Sheet), ("frames", frames), ("dryRun", true), ("scope", Root), ("timeoutMs", 30000));
            var pending = (Task<object>)ToolRegistry.Execute("manage_sprite_sheet", previewArgs);
            while (!pending.IsCompleted) yield return null;
            var preview = (Dictionary<string, object>)pending.GetAwaiter().GetResult();
            AssertOk(preview);
            Assert.AreEqual(true, ((Dictionary<string, object>)preview["referenceScan"])["complete"]);
            Assert.AreEqual(1, ((List<object>)preview["affectedClipKeys"]).Count);
            AssertError(Exec("manage_sprite_sheet", ("action", "slice"), ("assetPath", Sheet), ("frames", frames)), ToolErrorCodes.ConfirmRequired);
            var changed = Exec("manage_sprite_sheet", ("action", "slice"), ("assetPath", Sheet), ("frames", frames), ("confirm", true));
            AssertOk(changed);
            CollectionAssert.AreEquivalent((Dictionary<string, object>)initial["localIds"], (Dictionary<string, object>)changed["localIds"]);
            var keys = AnimationUtility.GetObjectReferenceCurve(clip, EditorCurveBinding.PPtrCurve("", typeof(SpriteRenderer), "m_Sprite"));
            Assert.AreEqual(7f, ((Sprite)keys[0].value).rect.width);
            Assert.AreEqual("frame_1", keys[1].value.name);
        }
    }
}
#endif
