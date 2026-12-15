#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.Presets;
using Map = System.Collections.Generic.Dictionary<string, object>;
using Items = System.Collections.Generic.List<object>;

namespace UnityMCP.Tests
{
    [Category("WritesProjectAssets")]
    public class InputActionsTests
    {
        string folder, path;
        readonly List<object> checkpoints = new List<object>();

        void Start()
        {
            if (InputActionsTools.AssetType == null) Assert.Ignore("Native import requires com.unity.inputsystem 1.7+.");
            var name = "__InputActions_" + Guid.NewGuid().ToString("N");
            AssetDatabase.CreateFolder("Assets", name);
            folder = "Assets/" + name;
            path = folder + "/Controls.inputactions";
        }

        [TearDown]
        public void TearDown()
        {
            foreach (var id in checkpoints)
                AssetCheckpointTools.Run(new Map { ["action"] = "delete", ["checkpoint"] = id, ["confirm"] = true });
            checkpoints.Clear();
            if (folder != null) AssetDatabase.DeleteAsset(folder);
            folder = path = null;
        }

        Map Call(string mode, Items edits = null, object hash = null)
        {
            var args = new Map { ["action"] = mode, ["path"] = path };
            if (edits != null) args["edits"] = edits;
            if (hash != null) args["expectedPlanHash"] = hash;
            return (Map)ToolRegistry.Execute("manage_input_actions", args);
        }

        static Map Ok(Map result)
        {
            Assert.IsFalse(result.ContainsKey("error"), MiniJSON.Serialize(result));
            return result;
        }

        Map Apply(Items edits)
        {
            var plan = Ok(Call("preview", edits));
            var hash = plan["planHash"];
            Assert.AreEqual(hash, Ok(Call("preview", edits))["planHash"]);
            Assert.AreEqual("STALE_PLAN", Call("apply", edits, "wrong")["code"]);
            var result = Call("apply", edits, hash);
            if (result.TryGetValue("checkpoint", out var id)) checkpoints.Add(id);
            Assert.AreEqual(true, Ok(result)["applied"]);
            return result;
        }

        static Map AddMap(string name) => new Map { ["op"] = "add_map", ["name"] = name };
        static Map Action(string map, string name) => new Map { ["op"] = "add_action", ["map"] = map, ["name"] = name };
        static Map Binding(string map, string action, string control, string groups) => new Map {
            ["op"] = "add_binding", ["map"] = map, ["action"] = action, ["path"] = control, ["groups"] = groups };
        static Map Rebind(string id, string control) => new Map { ["op"] = "rebind", ["map"] = "Game", ["id"] = id, ["path"] = control };
        static Map Part(string name, string key) => new Map { ["name"] = name, ["path"] = "<Keyboard>/" + key };

        Map ImportedMap()
        {
            var asset = AssetDatabase.LoadAssetAtPath(path, InputActionsTools.AssetType);
            Assert.IsNotNull(asset);
            var json = (string)asset.GetType().GetMethod("ToJson", Type.EmptyTypes).Invoke(asset, null);
            return (Map)((Items)((Map)MiniJSON.Deserialize(json))["maps"])[0];
        }

        [Test]
        public void CatalogReportsPackageAvailability()
        {
            path = "Assets/__InputActionsMissing_" + Guid.NewGuid().ToString("N") + ".inputactions";
            Assert.AreEqual(InputActionsTools.AssetType == null ? "NOT_SUPPORTED" : "INVALID_ARGS", Call("query")["code"]);
            Assert.IsFalse(File.Exists(path));
        }

        [Test]
        public void CreatesAndImportsAnOrderedComposite()
        {
            Start();
            var move = Action("Game", "Move");
            move["type"] = "Value";
            move["expectedControlType"] = "Vector2";
            var edits = new Items {
                AddMap("Game"), move, new Map {
                    ["op"] = "add_composite", ["map"] = "Game", ["action"] = "Move", ["path"] = "2DVector", ["groups"] = "Keyboard",
                    ["parts"] = new Items { Part("up", "w"), Part("down", "s"), Part("left", "a"), Part("right", "d") }
                }
            };
            var hash = Ok(Call("preview", edits))["planHash"];
            Assert.IsFalse(File.Exists(path));
            Apply(edits);
            var native = ImportedMap();
            Assert.AreEqual("Move", ((Map)((Items)native["actions"])[0])["name"]);
            var bindings = ((Items)native["bindings"]).Cast<Map>().ToArray();
            Assert.AreEqual(5, bindings.Length);
            Assert.AreEqual(true, bindings[0]["isComposite"]);
            Assert.AreEqual("2DVector", bindings[0]["path"]);
            Assert.IsTrue(bindings.Skip(1).All(b => Equals(true, b["isPartOfComposite"]) && Equals("Keyboard", b["groups"])));
            CollectionAssert.AreEqual(new[] { "up", "down", "left", "right" }, bindings.Skip(1).Select(b => (string)b["name"]));
            Assert.AreEqual(5, bindings.Select(b => Guid.Parse((string)b["id"])).Distinct().Count());
            Assert.AreEqual(true, Ok(Call("validate"))["valid"]);
            var before = File.ReadAllBytes(path);
            Assert.IsTrue(Call("apply", edits, hash).ContainsKey("error"));
            CollectionAssert.AreEqual(before, File.ReadAllBytes(path));
        }

        [Test]
        public void RebindPreservesSourceBytesMetadataAndIds()
        {
            Start();
            var mapId = Guid.NewGuid().ToString();
            var actionId = Guid.NewGuid().ToString();
            var bindingId = Guid.NewGuid().ToString();
            var source = "{\r\n  \"name\": \"Controls\", \"unknown\": 90071992547409931234,\r\n" +
                "\"maps\":[{\"id\":\"" + mapId + "\",\"name\":\"Game\",\"actions\":[{\"id\":\"" + actionId +
                "\",\"name\":\"Jump\",\"type\":\"Button\"}],\"bindings\":[{\"id\":\"" + bindingId +
                "\",\"path\" : \"<Keyboard>/space\", \"action\":\"Jump\", \"groups\":\"Keyboard\"}]}],\r\n" +
                "\"controlSchemes\":[{\"name\":\"Keys\",\"bindingGroup\":\"Keyboard\",\"devices\":[]}]}\r\n";
            File.WriteAllText(path, source, new UTF8Encoding(true));
            AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceSynchronousImport);
            var beforeMeta = File.ReadAllBytes(path + ".meta");
            var edits = new Items { Rebind(bindingId, "<Keyboard>/enter") };
            var stale = Ok(Call("preview", edits))["planHash"];
            File.AppendAllText(path, " ");
            Assert.AreEqual("STALE_PLAN", Call("apply", edits, stale)["code"]);
            Apply(edits);
            var expected = new UTF8Encoding(true).GetPreamble().Concat(Encoding.UTF8.GetBytes(source.Replace("space", "enter") + " ")).ToArray();
            CollectionAssert.AreEqual(expected, File.ReadAllBytes(path));
            CollectionAssert.AreEqual(beforeMeta, File.ReadAllBytes(path + ".meta"));
            var map = ImportedMap();
            Assert.AreEqual(mapId, map["id"]);
            Assert.AreEqual(actionId, ((Map)((Items)map["actions"])[0])["id"]);
            var binding = (Map)((Items)map["bindings"])[0];
            Assert.AreEqual(bindingId, binding["id"]);
            Assert.AreEqual("<Keyboard>/enter", binding["path"]);
            Assert.AreEqual("<Keyboard>/enter", ((Map)((Items)((Map)((Items)Ok(Call("query"))["maps"])[0])["bindings"])[0])["path"]);
        }

        [Test]
        public void CollisionChecksRespectMapsAndBindingGroups()
        {
            Start();
            string control = "<Gamepad>/buttonSouth";
            Apply(new Items {
                AddMap("Game"), Action("Game", "Jump"), Binding("Game", "Jump", control, "One;Two"),
                AddMap("UI"), Action("UI", "Accept"), Binding("UI", "Accept", control, "")
            });
            var before = File.ReadAllBytes(path);
            foreach (var groups in new[] { "two;Three", "" })
            {
                var collision = Call("preview", new Items { Binding("Game", "Jump", control.ToLowerInvariant(), groups) });
                Assert.AreEqual("BINDING_COLLISION", collision["code"]);
                StringAssert.Contains("Game", MiniJSON.Serialize(collision["collisions"]));
            }
            CollectionAssert.AreEqual(before, File.ReadAllBytes(path));
            Apply(new Items { Binding("Game", "Jump", control, "Other") });
            Assert.AreEqual(true, Ok(Call("validate"))["valid"]);
            Assert.IsTrue(Call("preview", new Items { AddMap("gAME") }).ContainsKey("error"));
            Assert.IsTrue(Call("preview", new Items { Action("Game", "jUMP") }).ContainsKey("error"));
        }

        [Test]
        public void DetectsEnabledWrapperInDefaultImporterPresets()
        {
            Start();
            Apply(new Items { AddMap("Game") });
            var importer = AssetImporter.GetAtPath(path);
            Assert.IsTrue(InputActionsTools.IsInputImporter(new PresetType(importer)), new PresetType(importer).GetManagedTypeName());
            var config = new SerializedObject(importer);
            var wrapper = config.FindProperty("m_GenerateWrapperCode");
            bool was = wrapper.boolValue;
            Preset enabled = null, disabled = null;
            try
            {
                wrapper.boolValue = false;
                config.ApplyModifiedPropertiesWithoutUndo();
                disabled = new Preset(importer);
                wrapper.boolValue = true;
                config.ApplyModifiedPropertiesWithoutUndo();
                enabled = new Preset(importer);
                // Supply real presets without changing the project's global Preset Manager.
                var entry = new DefaultPreset("glob:Assets/Other/**", enabled);
                Assert.Throws<ArgumentException>(() => InputActionsTools.CheckDefaultPresets(new[] { entry }));
                entry.enabled = false;
                Assert.DoesNotThrow(() => InputActionsTools.CheckDefaultPresets(new[] { entry, new DefaultPreset("", disabled) }));
                enabled.excludedProperties = new[] { "m_GenerateWrapperCode" };
                entry.enabled = true;
                Assert.DoesNotThrow(() => InputActionsTools.CheckDefaultPresets(new[] { entry }));
            }
            finally
            {
                wrapper.boolValue = was;
                config.ApplyModifiedPropertiesWithoutUndo();
                if (enabled) UnityEngine.Object.DestroyImmediate(enabled);
                if (disabled) UnityEngine.Object.DestroyImmediate(disabled);
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void FailedImportRecoversOnlyItsObservedMetadata(bool changeAfterImport)
        {
            Start();
            var before = new Map { [path] = null, [path + ".meta"] = null };
            var bytes = Encoding.UTF8.GetBytes("{\"name\":\"Controls\",\"maps\":[],\"controlSchemes\":[]}");
            string FailVerification(string importedPath)
            {
                Assert.IsTrue(File.Exists(importedPath + ".meta"));
                if (changeAfterImport) File.AppendAllText(importedPath + ".meta", "\n");
                return null;
            }
            var result = (Map)InputActionsTools.Apply(path, Path.GetFullPath(path), before, bytes, "expected",
                new Map(), FailVerification);
            if (result.TryGetValue("checkpoint", out var id)) checkpoints.Add(id);
            Assert.AreEqual("INPUT_ASSET_WRITE_FAILED", result["code"]);
            var recovery = (Map)result["recovery"];
            Assert.AreEqual(changeAfterImport, recovery.ContainsKey("error"), MiniJSON.Serialize(recovery));
            Assert.AreEqual(changeAfterImport, File.Exists(path));
            Assert.AreEqual(changeAfterImport, File.Exists(path + ".meta"));
        }
        [Test]
        public void OldReceiptRefusesChangedEditsOrMetadata()
        {
            Start();
            Apply(new Items { AddMap("Game") });
            var edits = new Items { Action("Game", "Jump") };
            var reviewed = Ok(Call("preview", edits))["planHash"];
            var original = File.ReadAllBytes(path);
            Assert.AreEqual("STALE_PLAN", Call("apply", new Items { Action("Game", "Fire") }, reviewed)["code"]);
            var metadata = File.ReadAllBytes(path + ".meta");
            try
            {
                File.AppendAllText(path + ".meta", "\n");
                Assert.AreEqual("STALE_PLAN", Call("apply", edits, reviewed)["code"]);
            }
            finally { File.WriteAllBytes(path + ".meta", metadata); }
            CollectionAssert.AreEqual(original, File.ReadAllBytes(path));
        }

        [Test]
        public void ValidationReportsExistingCollisionAndOrphanedParts()
        {
            Start();
            Apply(new Items { AddMap("Game"), Action("Game", "Jump"),
                Binding("Game", "Jump", "<Keyboard>/space", "Keys"), Binding("Game", "Jump", "<Keyboard>/enter", "Keys") });
            var doc = (Map)MiniJSON.Deserialize(File.ReadAllText(path));
            var map = (Map)((Items)doc["maps"])[0];
            var bindings = (Items)map["bindings"];
            var second = (Map)bindings[1];
            second["path"] = "<Keyboard>/space";
            File.WriteAllText(path, MiniJSON.Serialize(doc));
            var conflict = Ok(Call("validate"));
            Assert.AreEqual(false, conflict["valid"]);
            StringAssert.Contains((string)second["id"], MiniJSON.Serialize(conflict["collisions"]));
            Apply(new Items { Rebind((string)second["id"], "<Keyboard>/escape") });
            Assert.AreEqual(true, Ok(Call("validate"))["valid"]);
            second["isPartOfComposite"] = true;
            File.WriteAllText(path, MiniJSON.Serialize(doc));
            StringAssert.Contains("Composite part", (string)Call("validate")["error"]);
            second["isPartOfComposite"] = false;
            second["isComposite"] = true;
            File.WriteAllText(path, MiniJSON.Serialize(doc));
            StringAssert.Contains("followed by at least one part", (string)Call("validate")["error"]);
        }
        [Test]
        public void RejectsTraversalAndInvalidCompositePartsBeforeWriting()
        {
            Start();
            var edits = new Items { AddMap("Game"), Action("Game", "Move"), new Map {
                ["op"] = "add_composite", ["map"] = "Game", ["action"] = "Move", ["path"] = "2DVector",
                ["parts"] = new Items { Part("northwest", "q") }
            } };
            Assert.IsTrue(Call("preview", edits).ContainsKey("error"));
            Assert.IsFalse(File.Exists(path));
            path = folder + "/../Controls.inputactions";
            Assert.IsTrue(Call("preview", new Items { AddMap("Game") }).ContainsKey("error"));
        }
    }
}
#endif
