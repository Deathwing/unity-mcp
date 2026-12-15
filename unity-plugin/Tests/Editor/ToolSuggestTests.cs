// ToolSuggestTests — recovering from a wrong call: UNKNOWN_TOOL names the
// complete next call when an action was sent as the tool (refresh →
// manage_editor refresh_assets, is_playing) without regressing plain name
// suggestions (material, build, prefab, reflct); argWarnings reach failed
// calls; reflect accepts invoke_member's type/member spelling and explains a
// missing argument with a full example; play/stop hints name the whole call.

#if UNITY_EDITOR

using System.Collections.Generic;
using System.Linq;

using NUnit.Framework;

namespace UnityMCP.Tests
{
    public class ToolSuggestTests
    {
        private static Dictionary<string, object> Exec(string tool, params (string key, object value)[] args)
        {
            var d = new Dictionary<string, object>();
            foreach (var (k, v) in args) d[k] = v;
            return (Dictionary<string, object>)ToolRegistry.Execute(tool, d);
        }

        private static string Dump(Dictionary<string, object> r) => MiniJSON.Serialize(r);

        // ─── UNKNOWN_TOOL ───────────────────────────────────────────

        [Test]
        public void AnActionSentAsTheTool_GetsTheCompleteCall()
        {
            var refresh = Exec("refresh");
            Assert.AreEqual("UNKNOWN_TOOL", refresh["code"]);
            Assert.AreEqual("manage_editor", refresh["didYouMean"], Dump(refresh));
            var call = (Dictionary<string, object>)refresh["didYouMeanCall"];
            Assert.AreEqual("manage_editor", call["tool"]);
            Assert.AreEqual("refresh_assets", ((Dictionary<string, object>)call["params"])["action"]);
            StringAssert.Contains("manage_editor {action:\"refresh_assets\"}", (string)refresh["suggestion"]);

            var playing = Exec("is_playing");
            Assert.AreEqual("manage_editor", playing["didYouMean"], Dump(playing));
            Assert.AreEqual("is_playing", ((Dictionary<string, object>)((Dictionary<string, object>)playing["didYouMeanCall"])["params"])["action"]);
        }

        [Test]
        public void PlainNameSuggestions_DoNotRegress()
        {
            Assert.AreEqual("reflect", Exec("reflct")["didYouMean"]);
            Assert.AreEqual("manage_material", Exec("material")["didYouMean"]);
            Assert.AreEqual("manage_build", Exec("build")["didYouMean"]);
            Assert.AreEqual("manage_prefab", Exec("prefab")["didYouMean"]);
            Assert.AreEqual("manage_scene", Exec("scene")["didYouMean"]);
            Assert.IsFalse(Exec("material").ContainsKey("didYouMeanCall"), "a tool match is not an action call");
        }

        [Test]
        public void AnActionSharedByManyTools_ListsCandidates_WithoutGuessing()
        {
            var status = Exec("status");
            Assert.AreEqual("UNKNOWN_TOOL", status["code"]);
            Assert.IsFalse(status.ContainsKey("didYouMean"), Dump(status));
            var candidates = ((List<object>)status["candidates"]).Cast<Dictionary<string, object>>().ToList();
            Assert.GreaterOrEqual(candidates.Count, 2);
            Assert.IsTrue(candidates.All(c => (string)c["action"] == "status"));
        }

        [Test]
        public void TheResolverRanking_OnASyntheticTable()
        {
            var table = new Dictionary<string, string[]>
            {
                { "manage_editor", new[] { "play", "stop", "is_playing", "refresh_assets" } },
                { "manage_rendering", new[] { "bake_lighting", "bake_status" } },
                { "manage_animation_import", new[] { "bake_clip" } },
                { "reflect", new[] { "get_type" } },
            };
            var refresh = ToolSuggest.Resolve("unity_refresh", table);
            Assert.AreEqual(("manage_editor", "refresh_assets"), (refresh.Tool, refresh.Action));
            var bake = ToolSuggest.Resolve("bake", table);
            Assert.IsNull(bake.Tool, "several actions start with bake_");
            Assert.AreEqual(3, bake.Candidates.Count);
            Assert.IsTrue(ToolSuggest.Resolve("teleport", table).IsEmpty);
        }

        [Test]
        public void ABatchDryRun_NamesTheCompleteCallForAnUnknownTool()
        {
            var batch = Exec("batch", ("dryRun", true), ("operations", new List<object>
            {
                new Dictionary<string, object> { { "tool", "refresh" }, { "params", new Dictionary<string, object>() } },
            }));
            var op = (Dictionary<string, object>)((List<object>)batch["results"])[0];
            Assert.AreEqual("unknownTool", op["kind"]);
            StringAssert.Contains("manage_editor {action:\"refresh_assets\"}", (string)op["error"]);
        }

        // ─── argWarnings on failures ────────────────────────────────

        [Test]
        public void AMisspelledKey_IsReported_EvenWhenTheCallFails()
        {
            var r = Exec("reflect", ("action", "get_member"), ("typeNme", "UnityEngine.Object"));
            Assert.AreEqual("INVALID_ARGS", r["code"], Dump(r));
            var warning = (Dictionary<string, object>)((List<object>)r["argWarnings"])[0];
            Assert.AreEqual("typeNme", warning["name"]);
            Assert.AreEqual("typeName", warning["suggestion"]);
        }

        // ─── reflect aliases ────────────────────────────────────────

        [Test]
        public void Reflect_AcceptsTypeAndMember_AsInvokeMemberSpellsThem()
        {
            var canonical = Exec("reflect", ("action", "get_member"), ("typeName", "UnityEngine.Object"), ("memberName", "GetInstanceID"));
            var aliased = Exec("reflect", ("action", "get_member"), ("type", "UnityEngine.Object"), ("member", "GetInstanceID"));
            Assert.IsFalse(ToolError.IsError(aliased, out _), Dump(aliased));
            Assert.IsTrue(canonical.ContainsKey("overloads"), Dump(canonical));
            Assert.AreEqual(MiniJSON.Serialize(canonical["overloads"]), MiniJSON.Serialize(aliased["overloads"]));
            Assert.IsFalse(aliased.ContainsKey("argWarnings"), "type and member are declared spellings");

            var type = Exec("reflect", ("action", "get_type"), ("type", "UnityEngine.Transform"));
            Assert.AreEqual("UnityEngine.Transform", type["fullName"], Dump(type));

            var search = Exec("reflect", ("action", "search"), ("typeName", "Transform"));
            Assert.IsFalse(ToolError.IsError(search, out _), Dump(search));
        }

        [Test]
        public void Reflect_MissingArguments_NameEachOne_WithAFullExample()
        {
            var r = Exec("reflect", ("action", "get_member"));
            Assert.AreEqual("INVALID_ARGS", r["code"], Dump(r));
            var names = ((List<object>)r["argProblems"]).Cast<Dictionary<string, object>>().Select(p => (string)p["name"]).ToList();
            CollectionAssert.AreEqual(new[] { "typeName", "memberName" }, names);
            StringAssert.Contains("reflect {action:\"get_member\", typeName:\"UnityEngine.Object\", memberName:\"GetInstanceID\"}", (string)r["suggestion"]);

            var conflict = Exec("reflect", ("action", "get_type"), ("typeName", "UnityEngine.Transform"), ("type", "UnityEngine.Camera"));
            Assert.AreEqual("INVALID_ARGS", conflict["code"], "two different spellings are refused, not silently picked");

            var shortQuery = Exec("reflect", ("action", "search"), ("query", "ab"));
            Assert.AreEqual("INVALID_ARGS", shortQuery["code"]);
            StringAssert.Contains("reflect {action:\"search\"", (string)shortQuery["suggestion"]);
        }

        // ─── play / stop hints ──────────────────────────────────────

        [Test]
        public void Stop_NamesTheCompletePollCall()
        {
            // Outside play mode stop is a no-op (EditorApplication.isPlaying is already false).
            var r = Exec("manage_editor", ("action", "stop"));
            StringAssert.Contains("manage_editor {action:\"is_playing\"}", (string)r["note"]);
            var poll = (Dictionary<string, object>)r["poll"];
            Assert.AreEqual("manage_editor", poll["tool"]);
            Assert.AreEqual("is_playing", ((Dictionary<string, object>)poll["params"])["action"]);
            Assert.AreEqual(false, ((Dictionary<string, object>)poll["until"])["isPlaying"]);
            Assert.AreEqual(false, ((Dictionary<string, object>)poll["until"])["inTransition"]);
        }
    }
}

#endif
