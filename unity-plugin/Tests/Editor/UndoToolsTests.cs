// UndoToolsTests — manage_undo: step clamping, history shape/order (when the
// internal Undo.GetUndoList binds), and a real undo → redo round-trip of a
// recorded change on a throwaway GameObject.

#if UNITY_EDITOR

using System.Collections.Generic;
using System.Linq;

using NUnit.Framework;

using UnityEditor;

using UnityEngine;

namespace UnityMCP.Tests
{
    public class UndoToolsTests
    {
        private GameObject _go;

        [SetUp]
        public void SetUp()
        {
            _go = new GameObject("McpUndoToolsTest");
        }

        [TearDown]
        public void TearDown()
        {
            if (_go != null)
            {
                Undo.ClearUndo(_go.transform);
                Undo.ClearUndo(_go);
                Object.DestroyImmediate(_go);
            }
        }

        private static Dictionary<string, object> Call(params object[] kv)
        {
            var args = new Dictionary<string, object>();
            for (var i = 0; i + 1 < kv.Length; i += 2) args[(string)kv[i]] = kv[i + 1];
            var result = ToolRegistry.Execute("manage_undo", args) as Dictionary<string, object>;
            Assert.IsNotNull(result);
            return result;
        }

        /// <summary>Records one closed undo group that moves the test object.</summary>
        private void RecordMove(string groupName, Vector3 to)
        {
            Undo.IncrementCurrentGroup();
            Undo.SetCurrentGroupName(groupName);
            Undo.RecordObject(_go.transform, groupName);
            _go.transform.position = to;
            Undo.IncrementCurrentGroup();
        }

        [Test]
        public void ClampSteps_DefaultsCapsAndRejects()
        {
            Assert.AreEqual(1, UndoTools.ClampSteps(new Dictionary<string, object>(), out var c0));
            Assert.IsFalse(c0);
            Assert.AreEqual(3, UndoTools.ClampSteps(new Dictionary<string, object> { { "steps", 3.0 } }, out _));
            Assert.AreEqual(UndoTools.MaxSteps, UndoTools.ClampSteps(new Dictionary<string, object> { { "steps", 500.0 } }, out var c1));
            Assert.IsTrue(c1);
            Assert.IsNull(UndoTools.ClampSteps(new Dictionary<string, object> { { "steps", 0.0 } }, out _));
        }

        [Test]
        public void InvalidSteps_IsInvalidArgs()
        {
            var r = Call("action", "undo", "steps", -2);
            Assert.IsTrue(ToolError.IsError(r, out var code));
            Assert.AreEqual(ToolErrorCodes.InvalidArgs, code);
        }

        [Test]
        public void History_HasStableShape()
        {
            var r = Call("action", "history", "limit", 5);
            Assert.IsFalse(ToolError.IsError(r, out _));
            Assert.IsTrue(r.ContainsKey("historyAvailable"));
            Assert.IsTrue(r.ContainsKey("currentGroup"));
            Assert.IsTrue(r.ContainsKey("currentGroupName"));
            Assert.IsTrue(r.ContainsKey("isPlaying"));
            if ((bool)r["historyAvailable"])
            {
                Assert.AreEqual("groups", r["granularity"], "group-level GetUndoList binds on supported versions");
                Assert.LessOrEqual(((List<object>)r["undo"]).Count, 5);
                Assert.LessOrEqual(((List<object>)r["redo"]).Count, 5);
            }
            TestContext.WriteLine("Undo history bound as: " + (UndoHistory.BoundSignature ?? "<unavailable>"));
        }

        [Test]
        public void History_IsNewestFirst()
        {
            if (!UndoHistory.TryReadGroups(out _, out _)) Assert.Ignore("Undo.GetUndoList is not available on this Unity version.");
            RecordMove("MCP test A", new Vector3(1, 0, 0));
            RecordMove("MCP test B", new Vector3(2, 0, 0));

            var h = Call("action", "history");
            var undo = ((List<object>)h["undo"]).Cast<string>().ToList();
            Assert.AreEqual("MCP test B", undo[0]);
            Assert.AreEqual("MCP test A", undo[1]);

            var u = Call("action", "undo", "steps", 2);
            CollectionAssert.AreEqual(new[] { "MCP test B", "MCP test A" }, ((List<object>)u["undone"]).Cast<string>().ToList());
            var redo = ((List<object>)Call("action", "history")["redo"]).Cast<string>().ToList();
            Assert.AreEqual("MCP test A", redo[0], "next redo re-applies the oldest undone group first");
            Assert.AreEqual("MCP test B", redo[1]);
            Assert.AreEqual(Vector3.zero, _go.transform.position);

            var r = Call("action", "redo");
            CollectionAssert.AreEqual(new[] { "MCP test A" }, ((List<object>)r["redone"]).Cast<string>().ToList());
            Assert.AreEqual(new Vector3(1, 0, 0), _go.transform.position, "redo re-applied A (the group redo[0] named)");
            Assert.AreEqual("MCP test B", r["nextRedo"]);
            Assert.AreEqual("MCP test A", r["nextUndo"]);
        }

        [Test]
        public void Undo_RevertsRecordedChange_AndRedoReappliesIt()
        {
            var target = new Vector3(1, 2, 3);
            RecordMove("MCP test move", target);
            Assert.AreEqual(target, _go.transform.position);

            var u = Call("action", "undo");
            Assert.IsFalse(ToolError.IsError(u, out _));
            Assert.AreEqual(Vector3.zero, _go.transform.position, "undo reverted the move");
            Assert.AreEqual(1, u["performed"]);
            if ((bool)u["historyAvailable"])
                CollectionAssert.AreEqual(new[] { "MCP test move" }, ((List<object>)u["undone"]).Cast<string>().ToList());

            var r = Call("action", "redo");
            Assert.IsFalse(ToolError.IsError(r, out _));
            Assert.AreEqual(target, _go.transform.position, "redo re-applied the move");
            if ((bool)r["historyAvailable"])
                CollectionAssert.AreEqual(new[] { "MCP test move" }, ((List<object>)r["redone"]).Cast<string>().ToList());
        }

        [Test]
        public void Redo_WithEmptyRedoStack_ReportsNothingPerformed()
        {
            if (!UndoHistory.TryReadGroups(out _, out _)) Assert.Ignore("Undo.GetUndoList is not available on this Unity version.");
            RecordMove("MCP test clears redo", new Vector3(4, 0, 0)); // a new record clears the redo stack
            var r = Call("action", "redo", "steps", 3);
            Assert.AreEqual(0, r["performed"]);
            StringAssert.Contains("empty", (string)r["note"]);
            Assert.AreEqual(new Vector3(4, 0, 0), _go.transform.position);
        }

        [Test]
        public void BatchPolicy_UndoRedoNotBatchable_HistoryOk()
        {
            Assert.AreEqual(BatchClass.NotBatchable, BatchPolicy.Classify("manage_undo", "undo").Class);
            Assert.AreEqual(BatchClass.NotBatchable, BatchPolicy.Classify("manage_undo", "redo").Class);
            Assert.AreEqual(BatchClass.Ok, BatchPolicy.Classify("manage_undo", "history").Class);
        }
    }
}

#endif
