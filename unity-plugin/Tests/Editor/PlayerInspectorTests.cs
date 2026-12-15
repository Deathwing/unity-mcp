using System;
using System.Collections.Generic;
using NUnit.Framework;
using UnityEngine;
using UnityMCP.Runtime;
using Row = System.Collections.Generic.Dictionary<string, object>;

namespace UnityMCP.Tests
{
    public class PlayerInspectorTests
    {
        [Test]
        public void ReadsDisabledCollidersInInactiveChildrenAndEscapesPath()
        {
            var root = new GameObject("MCP~Root");
            try
            {
                var door = new GameObject("Door/1");
                door.transform.SetParent(root.transform);
                door.AddComponent<BoxCollider>().enabled = false;
                root.SetActive(false);
                var args = new Row { ["path"] = "/MCP~0Root/Door~11", ["component"] = "BoxCollider" };
                List<Row> Read() => (List<Row>)((Row)PlayerInspector.Read(args))["objects"];
                var rows = Read();
                Assert.AreEqual(1, rows.Count);
                Assert.AreEqual(false, rows[0]["activeInHierarchy"]);
                Assert.AreEqual(true, rows[0]["activeSelf"]);
                var components = (List<Row>)rows[0]["components"];
                Assert.AreEqual(false, components[1]["enabled"]);
                args["includeInactive"] = false;
                Assert.IsEmpty(Read());
            }
            finally { UnityEngine.Object.DestroyImmediate(root); }
        }

        [Test]
        public void PagedDuplicateNamesResolveToDistinctObjectIds()
        {
            var root = new GameObject("MCPTwins");
            try
            {
                for (int i = 0; i < 2; i++) new GameObject("MCPChild").transform.SetParent(root.transform);
                var args = new Row { ["name"] = "MCPChild", ["limit"] = 1 };
                var a = (Row)PlayerInspector.Read(args);
                Assert.AreEqual(1, a["nextOffset"]);
                args["offset"] = 1;
                var b = (Row)PlayerInspector.Read(args);
                Assert.IsNull(b["nextOffset"]);
                Assert.AreNotEqual(((List<Row>)a["objects"])[0]["id"], ((List<Row>)b["objects"])[0]["id"]);
                args["limit"] = 65;
                Assert.Throws<PlayerCommandException>(() => PlayerInspector.Read(args));
            }
            finally { UnityEngine.Object.DestroyImmediate(root); }
        }

        [Test]
        public void ExposedFieldsRejectInvalidOrUnboundedValues()
        {
            var fields = new MCPFields();
            fields.Add("owner", "host");
            fields.Add("health", 3);
            fields.Add("connected", false);
            Assert.AreEqual(3, fields.Data.Count);
            Assert.Throws<ArgumentException>(() => fields.Add("owner", "duplicate"));
            Assert.Throws<ArgumentException>(() => fields.Add("nested.path", true));
            Assert.Throws<ArgumentOutOfRangeException>(() => fields.Add("x", double.NaN));
            Assert.Throws<ArgumentOutOfRangeException>(() => fields.Add("x", new string('a', 257)));
        }
    }
}
