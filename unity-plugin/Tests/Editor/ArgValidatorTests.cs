// ArgValidatorTests — the central argument validation every tool now shares.

using System.Collections.Generic;
using System.Linq;

using NUnit.Framework;

using UnityMCP;

namespace UnityMCP.Tests
{
    public class ArgValidatorTests
    {
        private static MCPParamAttribute Param(string name, string type = "string", bool required = false, string[] enumValues = null, string jsonSchema = null) =>
            new MCPParamAttribute(name) { Type = type, Required = required, EnumValues = enumValues, JsonSchema = jsonSchema };

        private static readonly MCPParamAttribute[] Params =
        {
            Param("action", required: true, enumValues: new[] { "create", "delete", "list" }),
            Param("count", type: "number"),
            Param("force", type: "boolean"),
            Param("items", type: "array"),
            Param("settings", type: "object"),
            Param("payload", type: "string", jsonSchema: "{\"type\":\"object\"}"),
        };

        [Test]
        public void SpawnWaitGivesSecondsAndNeverTranslatesAnUnknownTimeout()
        {
            var parameters = new[] { Param("timeoutSeconds", type: "number") };
            var args = new Dictionary<string, object> { ["timeoutMs"] = 5000L };
            var result = ArgValidator.Validate(parameters, args, tool: "wait_for");
            Assert.IsTrue(result.Ok);
            var warning = result.Warnings.Cast<Dictionary<string, object>>().Single();
            Assert.AreEqual("timeoutSeconds", warning["suggestion"]);
            StringAssert.Contains("in seconds", (string)warning["message"]);
            StringAssert.Contains("5000 ms", (string)warning["message"]);
            Assert.IsFalse(result.Args.ContainsKey("timeoutSeconds"));
            var other = ArgValidator.Validate(parameters, args, tool: "other");
            StringAssert.DoesNotContain("5000 ms", (string)((Dictionary<string, object>)other.Warnings.Single())["message"]);
        }

        [Test]
        public void MissingRequired_IsAProblem()
        {
            var v = ArgValidator.Validate(Params, new Dictionary<string, object>());
            Assert.IsFalse(v.Ok);
            var p = v.Problems.Cast<Dictionary<string, object>>().Single();
            Assert.AreEqual("missingRequired", p["kind"]);
            Assert.AreEqual("action", p["name"]);
        }

        [Test]
        public void EnumCasing_IsNormalizedNotRejected()
        {
            var v = ArgValidator.Validate(Params, new Dictionary<string, object> { { "action", "Delete" } });
            Assert.IsTrue(v.Ok, v.Summary());
            Assert.AreEqual("delete", v.Args["action"]);
        }

        [Test]
        public void InvalidEnum_ListsAllowedAndSuggests()
        {
            var v = ArgValidator.Validate(Params, new Dictionary<string, object> { { "action", "delte" } });
            Assert.IsFalse(v.Ok);
            var p = v.Problems.Cast<Dictionary<string, object>>().Single();
            Assert.AreEqual("invalidEnum", p["kind"]);
            Assert.AreEqual("delete", p["suggestion"]);
            CollectionAssert.AreEqual(new object[] { "create", "delete", "list" }, (List<object>)p["allowed"]);
            StringAssert.Contains("did you mean 'delete'", v.Summary());
        }

        [Test]
        public void TypeMismatch_ObjectForNumber_IsAProblem()
        {
            var v = ArgValidator.Validate(Params, new Dictionary<string, object>
            {
                { "action", "list" },
                { "count", new Dictionary<string, object>() },
            });
            Assert.IsFalse(v.Ok);
            var p = v.Problems.Cast<Dictionary<string, object>>().Single();
            Assert.AreEqual("typeMismatch", p["kind"]);
            Assert.AreEqual("count", p["name"]);
            Assert.AreEqual("object", p["givenType"]);
        }

        [Test]
        public void NumericStrings_AndBooleanStrings_AreAccepted()
        {
            var v = ArgValidator.Validate(Params, new Dictionary<string, object>
            {
                { "action", "list" },
                { "count", "12" },
                { "force", "true" },
            });
            Assert.IsTrue(v.Ok, v.Summary());
        }

        [Test]
        public void ArrayForObject_AndObjectForArray_AreProblems()
        {
            var v = ArgValidator.Validate(Params, new Dictionary<string, object>
            {
                { "action", "list" },
                { "items", new Dictionary<string, object>() },
                { "settings", new List<object>() },
            });
            Assert.AreEqual(2, v.Problems.Count, v.Summary());
        }

        [Test]
        public void JsonSchemaOverride_SkipsTypeChecks()
        {
            var v = ArgValidator.Validate(Params, new Dictionary<string, object>
            {
                { "action", "list" },
                { "payload", new Dictionary<string, object> { { "x", 1L } } },
            });
            Assert.IsTrue(v.Ok, v.Summary());
        }

        [Test]
        public void UnknownName_IsAWarningWithSuggestion_NeverAProblem()
        {
            var v = ArgValidator.Validate(Params, new Dictionary<string, object>
            {
                { "action", "list" },
                { "cnt", 3L },
            });
            Assert.IsTrue(v.Ok);
            var w = v.Warnings.Cast<Dictionary<string, object>>().Single();
            Assert.AreEqual("unknownName", w["kind"]);
            Assert.AreEqual("cnt", w["name"]);
            Assert.AreEqual("count", w["suggestion"]);
        }

        [Test]
        public void UnknownName_IsAProblemWhenStrict()
        {
            var v = ArgValidator.Validate(Params, new Dictionary<string, object>
            {
                { "action", "list" },
                { "cnt", 3L },
            }, true);

            Assert.IsFalse(v.Ok);
            Assert.IsEmpty(v.Warnings);
            var problem = v.Problems.Cast<Dictionary<string, object>>().Single();
            Assert.AreEqual("unknownName", problem["kind"]);
            Assert.AreEqual("count", problem["suggestion"]);
        }

        [Test]
        public void RunTests_RefusesUnknownParameters_OtherToolsStillWarn()
        {
            var refused = (Dictionary<string, object>)ToolRegistry.Execute("run_tests", new Dictionary<string, object>
            {
                { "action", "status" },
                { "testNames", new List<object> { "A.B" } },
            });
            Assert.AreEqual(ToolErrorCodes.InvalidArgs, refused["code"]);
            StringAssert.Contains("'testNames'", (string)refused["error"]);
            StringAssert.Contains("filterType", (string)refused["error"], "names what it does take");

            var known = (Dictionary<string, object>)ToolRegistry.Execute("run_tests", new Dictionary<string, object>
            {
                { "action", "status" },
                { "runId", "no-such-run" },
            });
            Assert.IsFalse(known.ContainsKey("code"), MiniJSON.Serialize(known));

            var lenient = (Dictionary<string, object>)ToolRegistry.Execute("wait_for", new Dictionary<string, object>
            {
                { "action", "list" },
                { "nonsense", 1L },
            });
            Assert.IsFalse(lenient.ContainsKey("code"));
            Assert.IsTrue(lenient.ContainsKey("argWarnings"));
        }

        [TestCase(true)]
        [TestCase(false)]
        public void StrictParameterlessTool_RejectsAnySuppliedParameter(bool nullSchema)
        {
            var schema = nullSchema ? null : System.Array.Empty<MCPParamAttribute>();
            Assert.IsTrue(ArgValidator.Validate(schema, null, strict: true).Ok);
            Assert.IsTrue(ArgValidator.Validate(schema, new Dictionary<string, object>(), strict: true).Ok);

            var supplied = new Dictionary<string, object> { { "unexpected", null } };
            var validation = ArgValidator.Validate(schema, supplied, strict: true);

            Assert.IsFalse(validation.Ok);
            Assert.IsEmpty(validation.Warnings);
            var problem = validation.Problems.Cast<Dictionary<string, object>>().Single();
            Assert.AreEqual("unknownName", problem["kind"]);
            StringAssert.Contains("'unexpected'", (string)problem["message"]);
        }

        [Test]
        public void ProblemsAccumulate()
        {
            var v = ArgValidator.Validate(Params, new Dictionary<string, object>
            {
                { "action", "nope" },
                { "count", new List<object>() },
                { "force", new Dictionary<string, object>() },
            });
            Assert.AreEqual(3, v.Problems.Count, v.Summary());
        }

        [Test]
        public void NoDeclaredParams_AcceptsAnything()
        {
            var v = ArgValidator.Validate(new MCPParamAttribute[0], new Dictionary<string, object> { { "whatever", 1L } });
            Assert.IsTrue(v.Ok);
            Assert.AreEqual(0, v.Warnings.Count);
        }

        [Test]
        public void ArgsCopy_DoesNotMutateInput()
        {
            var input = new Dictionary<string, object> { { "action", "LIST" } };
            var v = ArgValidator.Validate(Params, input);
            Assert.AreEqual("LIST", input["action"]);
            Assert.AreEqual("list", v.Args["action"]);
        }
    }

    public class StringSuggestTests
    {
        [Test]
        public void Distance_Basics()
        {
            Assert.AreEqual(0, StringSuggest.Distance("abc", "ABC"));
            Assert.AreEqual(1, StringSuggest.Distance("delte", "delete"));
            Assert.AreEqual(3, StringSuggest.Distance("", "abc"));
        }

        [Test]
        public void Closest_PrefersExact_ThenSubstring_ThenEditDistance()
        {
            var names = new[] { "manage_scene", "manage_script", "run_command", "read_console" };
            Assert.AreEqual("run_command", StringSuggest.Closest("Run_Command", names));
            Assert.AreEqual("read_console", StringSuggest.Closest("console", names));
            Assert.AreEqual("manage_script", StringSuggest.Closest("manage_scrpit", names));
        }

        [Test]
        public void Closest_ReturnsNull_WhenNothingIsClose()
        {
            Assert.IsNull(StringSuggest.Closest("zzzz", new[] { "play", "stop" }));
            Assert.IsNull(StringSuggest.Closest("", new[] { "play" }));
        }
    }

    public class ToolErrorTests
    {
        [Test]
        public void Make_ShapesEnvelope()
        {
            var e = ToolError.Make("X", "boom", "try again", true, new Dictionary<string, object> { { "k", "v" } });
            Assert.AreEqual("boom", e["error"]);
            Assert.AreEqual("X", e["code"]);
            Assert.AreEqual("try again", e["suggestion"]);
            Assert.AreEqual(true, e["retryable"]);
            Assert.AreEqual("v", e["k"]);
        }

        [Test]
        public void IsError_AndEnsureCode()
        {
            var legacy = new Dictionary<string, object> { { "error", "old style" } };
            Assert.IsTrue(ToolError.IsError(legacy, out var code));
            Assert.IsNull(code);
            ToolError.EnsureCode(legacy);
            Assert.AreEqual(ToolErrorCodes.ToolError, legacy["code"]);
            Assert.IsFalse(ToolError.IsError(new Dictionary<string, object> { { "errors", new List<object>() } }, out _));
            Assert.IsFalse(ToolError.IsError("text", out _));
        }
    }
}
