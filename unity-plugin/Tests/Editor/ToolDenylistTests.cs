// ToolDenylistTests — `disabledTools` in ProjectSettings/UnityMCP.json: the
// Editor refuses those tools for every client (direct calls, batch ops) and
// leaves them out of the tool metadata. Without the field nothing changes. A
// file that breaks keeps the last good list, across domain reloads too; with
// none known, a broken file that names the field refuses every tool.

#if UNITY_EDITOR

using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

using NUnit.Framework;

using UnityEngine;
using UnityEngine.TestTools;

namespace UnityMCP.Tests
{
    public class ToolDenylistTests
    {
        private const string Probe = "evaluate_expression";

        [TearDown]
        public void TearDown() => ToolDenylist.TestOverride = null;

        private static HashSet<string> ReadJson(string json, List<string> warnings)
        {
            var file = Path.Combine(Path.GetTempPath(), System.Guid.NewGuid().ToString("N") + ".json");
            try
            {
                File.WriteAllText(file, json, new System.Text.UTF8Encoding(true));
                return ToolDenylist.Read(file, warnings.Add);
            }
            finally { File.Delete(file); }
        }

        [Test]
        public void ReadNormalizesNamesAndTreatsAMissingFileOrFieldAsEmpty()
        {
            var warnings = new List<string>();
            var missing = Path.Combine(Path.GetTempPath(), System.Guid.NewGuid().ToString("N") + ".json");
            Assert.AreEqual(0, ToolDenylist.Read(missing, warnings.Add).Count);
            Assert.AreEqual(0, ReadJson("{\"maxClients\":12}", warnings).Count);
            CollectionAssert.AreEquivalent(new[] { "run_command", "manage_build" },
                ReadJson("{\"maxClients\":12,\"disabledTools\":[\"run_command\",\" unity_manage_build \",\"\"]}", warnings));
            Assert.AreEqual(0, warnings.Count);
        }

        [TestCase("{")]
        [TestCase("[\"run_command\"]")]
        [TestCase("{\"disabledTools\":\"run_command\"}")]
        [TestCase("{\"disabledTools\":[\"run_command\",1]}")]
        public void UnreadableSettingsWarnAndReturnNull(string json)
        {
            var warnings = new List<string>();
            Assert.IsNull(ReadJson(json, warnings));
            Assert.AreEqual(1, warnings.Count);
        }

        /// <summary>Points the denylist at a temp UnityMCP.json of its own for the test, with no saved list.</summary>
        private static void WithProjectFile(System.Action<string> test)
        {
            var previous = ToolDenylist.ProjectFile;
            var file = Path.Combine(Path.GetTempPath(), System.Guid.NewGuid().ToString("N") + ".json");
            ToolDenylist.ForgetSession(file);
            try
            {
                ToolDenylist.ProjectFile = file;
                test(file);
            }
            finally
            {
                ToolDenylist.ForgetSession(file);
                ToolDenylist.ProjectFile = previous;
                File.Delete(file);
            }
        }

        [Test]
        public void CurrentFollowsFileEditsAndKeepsTheLastGoodListWhenTheFileBreaks() => WithProjectFile(file =>
        {
            Assert.IsFalse(ToolDenylist.IsDisabled("run_command"), "no file: nothing is disabled");

            File.WriteAllText(file, "{\"disabledTools\":[\"run_command\"]}");
            Assert.IsTrue(ToolDenylist.IsDisabled("run_command"));
            Assert.IsTrue(ToolDenylist.IsDisabled("unity_run_command"));

            File.WriteAllText(file, "{\"disabledTools\":[\"manage_build\",\"run_tests\"]}");
            Assert.IsFalse(ToolDenylist.IsDisabled("run_command"), "an edit applies without a domain reload");
            Assert.IsTrue(ToolDenylist.IsDisabled("manage_build"));

            LogAssert.Expect(LogType.Warning, new Regex("Could not read disabledTools.*keeps the tools it disabled before", RegexOptions.Singleline));
            File.WriteAllText(file, "{\"disabledTools\":[\"manage_build\"");
            Assert.IsTrue(ToolDenylist.IsDisabled("run_tests"), "a broken file keeps the last good list");
            Assert.IsFalse(ToolDenylist.IsDisabled("run_command"));

            File.Delete(file);
            Assert.IsFalse(ToolDenylist.IsDisabled("manage_build"), "removing the file re-enables the tools");
        });

        [Test]
        public void TheLastGoodListSurvivesADomainReload() => WithProjectFile(file =>
        {
            File.WriteAllText(file, "{\"disabledTools\":[\"run_command\"]}");
            Assert.IsTrue(ToolDenylist.IsDisabled("run_command"));

            // A client could force a reload by editing a script, then break the file.
            ToolDenylist.SimulateDomainReload();
            LogAssert.Expect(LogType.Warning, new Regex("Could not read disabledTools.*keeps the tools it disabled before", RegexOptions.Singleline));
            File.WriteAllText(file, "{\"disabledTools\":[");
            Assert.IsTrue(ToolDenylist.IsDisabled("run_command"), "the list saved before the reload still applies");
            Assert.IsTrue(ToolDenylist.IsHidden("run_command"));
            Assert.IsFalse(ToolDenylist.IsDisabled("manage_build"));
        });

        [Test]
        public void WithNoKnownListABrokenFileThatNamesTheFieldRefusesEveryTool() => WithProjectFile(file =>
        {
            LogAssert.Expect(LogType.Warning, new Regex("Could not read disabledTools.*refuses every tool call", RegexOptions.Singleline));
            File.WriteAllText(file, "{\"maxClients\":4,\"disabledTools\":[\"run_command\"");
            ToolDenylist.SimulateDomainReload(); // an Editor that starts with the file broken
            Assert.IsTrue(ToolDenylist.IsDisabled("manage_gameobject"), "fails closed");
            Assert.IsFalse(ToolDenylist.IsHidden("manage_gameobject"), "tool lists stay complete; the calls explain");
            var error = ToolDenylist.Error("manage_gameobject");
            Assert.IsTrue(ToolError.IsError(error, out var code));
            Assert.AreEqual(ToolErrorCodes.ToolDisabled, code);
            Assert.IsFalse(string.IsNullOrEmpty((string)error["configError"]));
            StringAssert.Contains("refuses every tool call", (string)error["error"]);

            LogAssert.Expect(LogType.Warning, new Regex("Could not read disabledTools.*does not mention it", RegexOptions.Singleline));
            File.WriteAllText(file, "{\"maxClients\":");
            Assert.IsFalse(ToolDenylist.IsDisabled("manage_gameobject"), "a broken file that never names the field disables nothing");

            File.WriteAllText(file, "{\"disabledTools\":[\"run_command\"]}");
            Assert.IsFalse(ToolDenylist.IsDisabled("manage_gameobject"), "fixing the file ends the refusal");
            Assert.IsTrue(ToolDenylist.IsDisabled("run_command"));
        });

        [Test]
        public void AFailedReadIsRetriedEvenWhenTheFileKeepsItsStamp() => WithProjectFile(file =>
        {
            File.WriteAllText(file, "{\"disabledTools\":[\"manage_build\"]}");
            Assert.IsTrue(ToolDenylist.IsDisabled("manage_build"));

            // A file caught half-written: same size and time as the finished one.
            const string broken = "{\"disabledTools\":[\"manage_build\"";
            var finished = "{\"disabledTools\":[\"run_tests\"]}".PadRight(broken.Length);
            Assert.AreEqual(broken.Length, finished.Length);
            LogAssert.Expect(LogType.Warning, new Regex("Could not read disabledTools", RegexOptions.Singleline));
            File.WriteAllText(file, broken);
            var stamp = File.GetLastWriteTimeUtc(file);
            Assert.IsTrue(ToolDenylist.IsDisabled("manage_build"));

            File.WriteAllText(file, finished);
            File.SetLastWriteTimeUtc(file, stamp);
            Assert.IsTrue(ToolDenylist.IsDisabled("run_tests"), "the read is retried, not skipped because the stamp matches");
            Assert.IsFalse(ToolDenylist.IsDisabled("manage_build"));
        });

        [Test]
        public void DisabledToolIsRefusedByExecuteAndLeftOutOfMetadata()
        {
            Assert.IsTrue(NamesInMetadata().Contains(Probe), "the probe tool must exist for this test");

            ToolDenylist.TestOverride = new HashSet<string> { Probe };
            var result = ToolRegistry.Execute("unity_" + Probe, new Dictionary<string, object> { { "expression", "Application.unityVersion" } }) as Dictionary<string, object>;
            Assert.IsNotNull(result);
            Assert.IsTrue(ToolError.IsError(result, out var code), MiniJSON.Serialize(result));
            Assert.AreEqual(ToolErrorCodes.ToolDisabled, code);
            Assert.AreEqual(false, result["retryable"]);
            Assert.AreEqual(Probe, result["tool"]);
            StringAssert.Contains("ProjectSettings/UnityMCP.json", (string)result["error"]);
            Assert.IsFalse(NamesInMetadata().Contains(Probe));

            ToolDenylist.TestOverride = new HashSet<string>();
            var allowed = ToolRegistry.Execute(Probe, new Dictionary<string, object> { { "expression", "Application.unityVersion" } }) as Dictionary<string, object>;
            Assert.IsFalse(ToolError.IsError(allowed, out _), MiniJSON.Serialize(allowed));
        }

        [Test]
        public void DisabledToolIsRefusedInsideABatch()
        {
            ToolDenylist.TestOverride = new HashSet<string> { "manage_gameobject" };
            var batch = (Dictionary<string, object>)ToolRegistry.Execute("batch", new Dictionary<string, object>
            {
                { "operations", new List<object> { new Dictionary<string, object>
                    {
                        { "tool", "manage_gameobject" },
                        { "params", new Dictionary<string, object> { { "action", "find" }, { "query", "x" } } }
                    } } }
            });
            Assert.IsTrue(ToolError.IsError(batch, out _), MiniJSON.Serialize(batch));
            var op = ((List<object>)batch["results"]).Cast<Dictionary<string, object>>().First();
            Assert.AreEqual("tool_disabled", op["kind"]);
            Assert.AreEqual(ToolErrorCodes.ToolDisabled, op["code"]);
            StringAssert.Contains("ProjectSettings/UnityMCP.json", (string)op["error"]);
            var failedOp = (Dictionary<string, object>)batch["failedOp"];
            Assert.AreEqual(ToolErrorCodes.ToolDisabled, failedOp["code"]);
        }

        [Test]
        public void ARequestThatAlreadyRanKeepsItsAnswerWhenItsToolIsDisabledLater()
        {
            ToolDenylist.TestOverride = new HashSet<string> { "manage_gameobject" };
            var id = "denylist-replay-" + System.Guid.NewGuid().ToString("N").Substring(0, 8);
            Assert.IsTrue(MCPServer.RefusesAsDisabled("unity_manage_gameobject", id), "a fresh call is refused");
            CommandReplayCache.Store(id, "sig-" + id, "{\"id\":\"" + id + "\",\"result\":{\"ok\":true}}");
            Assert.IsFalse(MCPServer.RefusesAsDisabled("manage_gameobject", id), "a re-sent id gets its cached answer, not TOOL_DISABLED");
            Assert.IsFalse(MCPServer.RefusesAsDisabled("manage_scene", "denylist-other"), "other tools are not refused");
        }

        [Test]
        public void ACallAReloadCutOffIsNotRefusedAsDisabledBeforeItsLedgerIsChecked()
        {
            var ledger = new Dictionary<string, string>();
            var get = ExecutionLedger.Get;
            var set = ExecutionLedger.Set;
            var erase = ExecutionLedger.Erase;
            ExecutionLedger.Get = key => ledger.TryGetValue(key, out var value) ? value : null;
            ExecutionLedger.Set = (key, value) => ledger[key] = value;
            ExecutionLedger.Erase = key => ledger.Remove(key);
            try
            {
                ToolDenylist.TestOverride = new HashSet<string> { "manage_gameobject" };
                ExecutionLedger.Begin("denylist-cut-off", "manage_gameobject", "sig", System.DateTime.UtcNow);
                MCPServer.CaptureLedgerIds(); // what the next domain load does
                Assert.IsFalse(MCPServer.RefusesAsDisabled("manage_gameobject", "denylist-cut-off"), "the re-send reaches RunGuarded, which answers INTERRUPTED");
                Assert.IsTrue(MCPServer.RefusesAsDisabled("manage_gameobject", "denylist-fresh"));
            }
            finally
            {
                ExecutionLedger.Get = get;
                ExecutionLedger.Set = set;
                ExecutionLedger.Erase = erase;
                MCPServer.CaptureLedgerIds();
            }
        }

        private static List<string> NamesInMetadata() =>
            ((List<object>)((Dictionary<string, object>)ToolRegistry.GetToolsMetadata())["tools"])
                .Cast<Dictionary<string, object>>()
                .Select(tool => (string)tool["name"])
                .ToList();
    }
}

#endif
