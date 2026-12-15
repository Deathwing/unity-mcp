// BatchToolsTests — the `batch` tool end to end through ToolRegistry.Execute:
// one real transactional run that must roll back, a dry run that must mutate
// nothing, and the up-front transactional rejection.

#if UNITY_EDITOR

using System.Collections.Generic;
using System.Linq;

using NUnit.Framework;

using UnityEngine;

namespace UnityMCP.Tests
{
    public class BatchToolsTests
    {
        private const string TestObjectName = "BatchTestGO";

        private static Dictionary<string, object> Op(string tool, Dictionary<string, object> p, string id = null)
        {
            var op = new Dictionary<string, object> { { "tool", tool }, { "params", p } };
            if (id != null) op["id"] = id;
            return op;
        }

        private static Dictionary<string, object> P(params (string key, object value)[] entries)
        {
            var d = new Dictionary<string, object>();
            foreach (var (k, v) in entries) d[k] = v;
            return d;
        }

        private static Dictionary<string, object> Run(Dictionary<string, object> args) =>
            (Dictionary<string, object>)ToolRegistry.Execute("batch", args);

        private static List<Dictionary<string, object>> Results(Dictionary<string, object> batch) =>
            ((List<object>)batch["results"]).Cast<Dictionary<string, object>>().ToList();

        private static void Cleanup()
        {
            GameObject leftover;
            var guard = 0;
            while ((leftover = GameObject.Find(TestObjectName)) != null && guard++ < 16)
                Object.DestroyImmediate(leftover);
        }

        [SetUp]
        public void SetUp() => Cleanup();

        [Test]
        public void TransactionalBatch_RollsBackOnFailure()
        {
            try
            {
                var batch = Run(new Dictionary<string, object>
                {
                    { "operations", new List<object>
                        {
                            Op("manage_gameobject", P(("action", "create"), ("name", TestObjectName)), id: "go"),
                            Op("unity_manage_gameobject", P(("action", "add_component"), ("instanceId", "$go.instanceId"), ("componentType", "Rigidbody"))),
                            Op("no_such_tool", P(("x", "$0.instanceId"))),
                            Op("manage_gameobject", P(("action", "set_active"), ("instanceId", "$0.instanceId"), ("active", false))),
                        }
                    }
                });

                // An op failure must read as a failed call (top-level error → MCP isError).
                Assert.IsTrue(ToolError.IsError(batch, out var batchCode), "a failed op must surface as a batch-level error: " + MiniJSON.Serialize(batch));
                Assert.AreEqual(BatchTools.BatchFailedCode, batchCode);
                StringAssert.Contains("rolled back", (string)batch["error"]);
                var failedOp = (Dictionary<string, object>)batch["failedOp"];
                Assert.AreEqual(2, failedOp["index"]);
                Assert.AreEqual("no_such_tool", failedOp["tool"]);
                Assert.AreEqual(true, batch["reverted"]);
                Assert.AreEqual(true, batch["transactional"]);
                Assert.AreEqual("abort", batch["onError"]);
                Assert.AreEqual(2, batch["applied"]);
                Assert.IsTrue(batch.ContainsKey("undoGroup"));
                Assert.IsTrue(batch.ContainsKey("elapsedMs"));

                var results = Results(batch);
                Assert.AreEqual(4, results.Count);

                Assert.AreEqual(true, results[0]["success"]);
                Assert.AreEqual("go", results[0]["id"]);
                Assert.AreEqual(0, results[0]["index"]);
                Assert.AreEqual("manage_gameobject", results[0]["tool"]);
                var created = (Dictionary<string, object>)results[0]["result"];
                Assert.AreEqual(TestObjectName, created["created"]);
                Assert.IsInstanceOf<string>(created["instanceId"]);

                Assert.AreEqual(true, results[1]["success"], MiniJSON.Serialize(results[1]));
                Assert.AreEqual("manage_gameobject", results[1]["tool"], "unity_ prefix stripped");
                Assert.AreEqual("Rigidbody", ((Dictionary<string, object>)results[1]["result"])["added"]);

                Assert.AreEqual(false, results[2]["success"]);
                Assert.AreEqual(ToolErrorCodes.UnknownTool, results[2]["code"]);
                StringAssert.Contains("no_such_tool", (string)results[2]["error"]);
                Assert.IsFalse(results[2].ContainsKey("skipped"));

                Assert.AreEqual(false, results[3]["success"]);
                Assert.AreEqual(true, results[3]["skipped"]);

                Assert.IsNull(GameObject.Find(TestObjectName), "the created GameObject must have been reverted");
            }
            finally
            {
                Cleanup();
            }
        }

        [Test]
        public void DryRun_ValidatesWithoutExecuting()
        {
            try
            {
                var batch = Run(new Dictionary<string, object>
                {
                    { "dryRun", true },
                    { "operations", new List<object>
                        {
                            Op("manage_gameobject", P(("action", "create"), ("name", TestObjectName)), id: "go"),
                            Op("manage_gameobject", P(("action", "add_component"), ("instanceId", "$go.instanceId"), ("componentType", "Rigidbody"))),
                            Op("manage_transform", P(("action", "set"), ("instanceId", "$9.instanceId"))),
                            Op("manage_gameobject", P(("name", "x"))),
                            Op("no_such_tool", P()),
                            Op("manage_scene", P(("action", "load"), ("scenePath", "Assets/Nope.unity"))),
                            Op("unity_get_status", P()),
                            Op("manage_asset", P(("action", "delete"), ("path", "Assets/Nope.png"))),
                        }
                    }
                });

                Assert.AreEqual(true, batch["dryRun"]);
                Assert.AreEqual(false, batch["valid"]);
                Assert.IsTrue(ToolError.IsError(batch, out var dryCode), "an invalid dry run must be a top-level error");
                Assert.AreEqual(BatchTools.BatchInvalidCode, dryCode);
                Assert.AreEqual(2, ((Dictionary<string, object>)batch["failedOp"])["index"]);
                Assert.AreEqual(0, batch["applied"]);
                Assert.AreEqual(false, batch["reverted"]);
                Assert.IsFalse(batch.ContainsKey("undoGroup"));

                var results = Results(batch);
                Assert.AreEqual(8, results.Count);
                Assert.AreEqual(true, results[0]["success"]);
                Assert.AreEqual(true, results[1]["success"]);

                Assert.AreEqual(false, results[2]["success"]);
                StringAssert.Contains("unknown op '9'", (string)results[2]["error"]);

                Assert.AreEqual(false, results[3]["success"]);
                StringAssert.Contains("'action' is required", (string)results[3]["error"]);

                Assert.AreEqual(false, results[4]["success"]);
                StringAssert.Contains("Unknown tool", (string)results[4]["error"]);
                Assert.AreEqual("unknownTool", results[4]["kind"]);

                Assert.AreEqual(false, results[5]["success"]);
                Assert.AreEqual("undo_stack_wipe", results[5]["kind"]);

                Assert.AreEqual(false, results[6]["success"]);
                Assert.AreEqual("not_batchable", results[6]["kind"]);
                StringAssert.Contains("local tool", (string)results[6]["error"]);

                Assert.AreEqual(false, results[7]["success"]);
                Assert.AreEqual("not_batchable_transactional", results[7]["kind"]);

                Assert.IsNull(GameObject.Find(TestObjectName), "dry run must not create anything");
            }
            finally
            {
                Cleanup();
            }
        }

        [Test]
        public void TransactionalBatch_RejectsNonRevertibleOpsUpFront()
        {
            try
            {
                var result = Run(new Dictionary<string, object>
                {
                    { "operations", new List<object>
                        {
                            Op("manage_gameobject", P(("action", "create"), ("name", TestObjectName))),
                            Op("manage_asset", P(("action", "delete"), ("path", "Assets/Nope.png")), id: "del"),
                        }
                    }
                });

                Assert.IsTrue(ToolError.IsError(result, out var code));
                Assert.AreEqual(ToolErrorCodes.InvalidArgs, code);
                var problems = ((List<object>)result["argProblems"]).Cast<Dictionary<string, object>>().ToList();
                Assert.AreEqual(1, problems.Count);
                Assert.AreEqual("not_batchable_transactional", problems[0]["kind"]);
                Assert.AreEqual(1, problems[0]["index"]);
                Assert.AreEqual("del", problems[0]["id"]);
                Assert.AreEqual("manage_asset", problems[0]["tool"]);
                Assert.AreEqual("delete", problems[0]["action"]);
                StringAssert.Contains("transactional:false", (string)problems[0]["suggestion"]);

                Assert.IsNull(GameObject.Find(TestObjectName), "nothing may run when the batch is rejected up front");
            }
            finally
            {
                Cleanup();
            }
        }

        [Test]
        public void ValidDryRun_IsNotAnError()
        {
            var batch = Run(new Dictionary<string, object>
            {
                { "dryRun", true },
                { "operations", new List<object> { Op("manage_gameobject", P(("action", "find"), ("query", "x"))) } }
            });
            Assert.AreEqual(true, batch["valid"]);
            Assert.IsFalse(batch.ContainsKey("error"), MiniJSON.Serialize(batch));
        }

        [Test]
        public void ReferencedAction_IsReclassifiedAfterResolution_AndRefusedBeforeExecuting()
        {
            // op0's result carries the string "load"; op1 smuggles it in as its
            // action. The up-front verdict saw "$go.created" (no rule matches) —
            // the resolved "load" is an Undo-stack wipe and must be refused.
            try
            {
                var batch = Run(new Dictionary<string, object>
                {
                    { "operations", new List<object>
                        {
                            Op("manage_gameobject", P(("action", "create"), ("name", "load")), id: "go"),
                            Op("manage_scene", P(("action", "$go.created"), ("scenePath", "Assets/__UnityMcpTestsNope.unity"))),
                        }
                    }
                });

                Assert.IsTrue(ToolError.IsError(batch, out var code), MiniJSON.Serialize(batch));
                Assert.AreEqual(BatchTools.BatchFailedCode, code);
                var results = Results(batch);
                Assert.AreEqual(false, results[1]["success"]);
                Assert.AreEqual("undo_stack_wipe", results[1]["kind"]);
                Assert.AreEqual(true, results[1]["resolvedAfterReferences"]);
                StringAssert.Contains("manage_scene load", (string)results[1]["error"]);
                Assert.AreEqual(true, batch["reverted"]);
                Assert.IsNull(GameObject.Find("load"), "op0 must have been rolled back");
            }
            finally
            {
                var go = GameObject.Find("load");
                if (go != null) Object.DestroyImmediate(go);
            }
        }

        [Test]
        public void ReferencedPredicateArg_IsReclassifiedAfterResolution()
        {
            // camera_capture source:"$go.created" looks harmless up front; it
            // resolves to "screen" (an async Game-view grab) and must be refused.
            try
            {
                var batch = Run(new Dictionary<string, object>
                {
                    { "operations", new List<object>
                        {
                            Op("manage_gameobject", P(("action", "create"), ("name", "screen")), id: "go"),
                            Op("camera_capture", P(("source", "$go.created"))),
                        }
                    }
                });
                Assert.IsTrue(ToolError.IsError(batch, out _), MiniJSON.Serialize(batch));
                var results = Results(batch);
                Assert.AreEqual("not_batchable", results[1]["kind"], MiniJSON.Serialize(results[1]));
                Assert.AreEqual(true, results[1]["resolvedAfterReferences"]);
                Assert.IsNull(GameObject.Find("screen"), "op0 must have been rolled back");
            }
            finally
            {
                var go = GameObject.Find("screen");
                if (go != null) Object.DestroyImmediate(go);
            }
        }

        [Test]
        public void ReferencedOutputPath_IsRejectedUpFrontByATransactionalBatch()
        {
            // A $reference outputPath is a non-empty outputPath already: the
            // conservative up-front verdict rejects it before anything runs.
            var batch = Run(new Dictionary<string, object>
            {
                { "operations", new List<object>
                    {
                        Op("manage_gameobject", P(("action", "create"), ("name", TestObjectName)), id: "go"),
                        Op("camera_capture", P(("outputPath", "$go.created"))),
                    }
                }
            });
            Assert.IsTrue(ToolError.IsError(batch, out var code));
            Assert.AreEqual(ToolErrorCodes.InvalidArgs, code);
            Assert.IsNull(GameObject.Find(TestObjectName));
        }

        [Test]
        public void ContinueOnError_WithAFailedOp_IsATopLevelError()
        {
            try
            {
                var batch = Run(new Dictionary<string, object>
                {
                    { "onError", "continue" },
                    { "operations", new List<object>
                        {
                            Op("manage_gameobject", P(("action", "create"), ("name", TestObjectName))),
                            Op("no_such_tool", P()),
                        }
                    }
                });
                Assert.IsTrue(ToolError.IsError(batch, out var code));
                Assert.AreEqual(BatchTools.BatchFailedCode, code);
                Assert.AreEqual(1, batch["applied"]);
                Assert.AreEqual(1, batch["failedCount"]);
                Assert.IsNotNull(GameObject.Find(TestObjectName), "continue mode keeps the successful op");
            }
            finally
            {
                Cleanup();
            }
        }

        [Test]
        public void PolicyRejection_UnderAbort_IsATopLevelError()
        {
            var batch = Run(new Dictionary<string, object>
            {
                { "operations", new List<object>
                    {
                        Op("manage_gameobject", P(("action", "find"), ("query", "x"))),
                        Op("run_tests", P()),
                    }
                }
            });
            Assert.IsTrue(ToolError.IsError(batch, out var code), MiniJSON.Serialize(batch));
            Assert.AreEqual(BatchTools.BatchFailedCode, code);
            StringAssert.Contains("rejected before running", (string)batch["error"]);
            var results = Results(batch);
            Assert.AreEqual("not_batchable", results[1]["kind"], "a bare run_tests is a list, which is async");
        }

        [Test]
        public void DisabledTools_AreRefusedInsideABatch()
        {
            var batch = Run(new Dictionary<string, object>
            {
                { "disabledTools", new List<object> { "unity_manage_gameobject" } },
                { "operations", new List<object> { Op("manage_gameobject", P(("action", "find"), ("query", "x"))) } }
            });
            Assert.IsTrue(ToolError.IsError(batch, out _));
            var results = Results(batch);
            Assert.AreEqual("tool_disabled", results[0]["kind"]);
            StringAssert.Contains("UNITY_MCP_DISABLED_TOOLS", (string)results[0]["error"]);

            var set = BatchTools.DisabledTools(new Dictionary<string, object> { { "disabledTools", "unity_a, b" } }, "unity_c,,d ", readEnv: false);
            CollectionAssert.AreEquivalent(new[] { "a", "b", "c", "d" }, set);
            Assert.AreEqual(0, BatchTools.DisabledTools(null, null, readEnv: false).Count);
        }

        [Test]
        public void StructuralProblems_AreInvalidArgs()
        {
            var empty = Run(new Dictionary<string, object> { { "operations", new List<object>() } });
            Assert.IsTrue(ToolError.IsError(empty, out var code));
            Assert.AreEqual(ToolErrorCodes.InvalidArgs, code);

            var badId = Run(new Dictionary<string, object>
            {
                { "operations", new List<object> { Op("manage_gameobject", P(("action", "find"), ("query", "x")), id: "1bad") } }
            });
            Assert.IsTrue(ToolError.IsError(badId, out _));
            StringAssert.Contains("invalid", (string)badId["error"]);

            var badKey = Run(new Dictionary<string, object>
            {
                { "operations", new List<object> { Op("manage_gameobject", P(("action", "find"), ("query", "x"))) } },
                { "resultFields", new Dictionary<string, object> { { "nope", new List<object> { "count" } } } }
            });
            Assert.IsTrue(ToolError.IsError(badKey, out _));
            StringAssert.Contains("resultFields", (string)badKey["error"]);
        }
    }
}

#endif
