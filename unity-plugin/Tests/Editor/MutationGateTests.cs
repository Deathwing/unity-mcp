// MutationGateTests — the confirm / dryRun convention, plus authoring-root normalization.

using System.Collections.Generic;

using NUnit.Framework;

using UnityMCP;

namespace UnityMCP.Tests
{
    public class MutationGateTests
    {
        private static Dictionary<string, object> Args(bool? confirm = null, bool? dryRun = null)
        {
            var d = new Dictionary<string, object>();
            if (confirm.HasValue) d["confirm"] = confirm.Value;
            if (dryRun.HasValue) d["dryRun"] = dryRun.Value;
            return d;
        }

        [Test]
        public void Proceeds_WhenNothingRequested_AndNoConfirmRequired()
        {
            Assert.IsNull(MutationGate.Check(Args(), "move", "move x", requiresConfirm: false));
        }

        [Test]
        public void Refuses_WhenConfirmRequired_AndMissing()
        {
            var r = MutationGate.Check(Args(), "delete", "delete x", requiresConfirm: true);
            Assert.IsNotNull(r);
            Assert.AreEqual(ToolErrorCodes.ConfirmRequired, r["code"]);
            Assert.AreEqual(false, r["retryable"]);
            Assert.AreEqual("delete", r["action"]);
            StringAssert.Contains("confirm:true", (string)r["suggestion"]);
        }

        [Test]
        public void Proceeds_WhenConfirmGiven()
        {
            Assert.IsNull(MutationGate.Check(Args(confirm: true), "delete", "delete x", requiresConfirm: true));
        }

        [Test]
        public void DryRun_WinsOverConfirm_AndIncludesPreview()
        {
            var r = MutationGate.Check(Args(confirm: true, dryRun: true), "delete", "delete x", requiresConfirm: true,
                preview: () => new Dictionary<string, object> { { "exists", true } });
            Assert.IsNotNull(r);
            Assert.AreEqual(true, r["dryRun"]);
            Assert.AreEqual("delete x", r["would"]);
            Assert.AreEqual(true, r["exists"]);
            Assert.IsFalse(r.ContainsKey("code"));
        }

        [Test]
        public void DryRun_SurvivesAThrowingPreview()
        {
            var r = MutationGate.Check(Args(dryRun: true), "move", "move x", requiresConfirm: false,
                preview: () => throw new System.InvalidOperationException("boom"));
            Assert.AreEqual(true, r["dryRun"]);
            Assert.AreEqual("boom", r["previewError"]);
        }

        [Test]
        public void StringBooleans_AreAccepted()
        {
            Assert.IsNull(MutationGate.Check(new Dictionary<string, object> { { "confirm", "true" } }, "delete", "d", requiresConfirm: true));
            Assert.IsTrue(MutationGate.IsDryRun(new Dictionary<string, object> { { "dryRun", "true" } }));
        }
    }

    public class AuthoringRootTests
    {
        [Test]
        public void Normalize_AcceptsAssetsAndSubfolders()
        {
            Assert.AreEqual("Assets", ProjectPathResolver.NormalizeAuthoringRoot("Assets", out var e1));
            Assert.IsNull(e1);
            Assert.AreEqual("Assets/AgentWork", ProjectPathResolver.NormalizeAuthoringRoot("Assets/AgentWork/", out _));
            Assert.AreEqual("Assets/A/B", ProjectPathResolver.NormalizeAuthoringRoot("Assets\\A\\B", out _));
            Assert.AreEqual("Assets/A", ProjectPathResolver.NormalizeAuthoringRoot("  Assets//A  ", out _));
        }

        [Test]
        public void Normalize_RejectsEscapesRootedAndOutsideAssets()
        {
            Assert.IsNull(ProjectPathResolver.NormalizeAuthoringRoot("Packages/x", out var e1));
            StringAssert.Contains("Assets", e1);
            Assert.IsNull(ProjectPathResolver.NormalizeAuthoringRoot("Assets/../Secrets", out var e2));
            StringAssert.Contains("..", e2);
            Assert.IsNull(ProjectPathResolver.NormalizeAuthoringRoot("C:\\Assets", out _));
            Assert.IsNull(ProjectPathResolver.NormalizeAuthoringRoot("", out _));
            Assert.IsNull(ProjectPathResolver.NormalizeAuthoringRoot("assets", out _), "case matters: Unity's folder is 'Assets'");
        }

        [Test]
        public void ResolveAuthoringPath_BareAndExplicitForms_AgreeUnderDefaultRoot()
        {
            var previous = ProjectPathResolver.AuthoringRoot;
            try
            {
                Assert.AreEqual("Assets", ProjectPathResolver.TrySetAuthoringRoot("Assets", out _));
                Assert.IsTrue(ProjectPathResolver.TryResolveAuthoringPath("Scripts/Foo.cs", false, out var bare, out var e1), e1);
                Assert.IsTrue(ProjectPathResolver.TryResolveAuthoringPath("Assets/Scripts/Foo.cs", false, out var explicitPath, out var e2), e2);
                Assert.AreEqual(bare, explicitPath);
                Assert.AreEqual("Assets/Scripts/Foo.cs", ProjectPathResolver.ToAssetPath(bare));
                Assert.IsFalse(ProjectPathResolver.TryResolveAuthoringPath("../outside.cs", false, out _, out var e3));
                Assert.IsNotNull(e3);
            }
            finally
            {
                ProjectPathResolver.TrySetAuthoringRoot(previous, out _);
            }
        }

        [Test]
        public void ResolveAuthoringPath_ConfinesToNarrowedRoot()
        {
            var previous = ProjectPathResolver.AuthoringRoot;
            try
            {
                Assert.AreEqual("Assets/AgentWork", ProjectPathResolver.TrySetAuthoringRoot("Assets/AgentWork", out _));
                Assert.IsTrue(ProjectPathResolver.TryResolveAuthoringPath("Materials/Stone.mat", false, out var inside, out var e1), e1);
                Assert.AreEqual("Assets/AgentWork/Materials/Stone.mat", ProjectPathResolver.ToAssetPath(inside));
                Assert.IsTrue(ProjectPathResolver.TryResolveAuthoringPath("Assets/AgentWork/X.cs", false, out _, out _));
                Assert.IsFalse(ProjectPathResolver.TryResolveAuthoringPath("Assets/Scripts/Foo.cs", false, out _, out var e2));
                StringAssert.Contains("authoring root", e2);
                Assert.IsFalse(ProjectPathResolver.TryResolveAuthoringPath("Assets/AgentWorkNot/X.cs", false, out _, out _), "segment boundary");
            }
            finally
            {
                ProjectPathResolver.TrySetAuthoringRoot(previous, out _);
            }
        }
    }
}
