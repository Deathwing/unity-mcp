#if UNITY_EDITOR
using System;
using System.Linq;
using NUnit.Framework;
using UnityEngine;
using UnityEditor;
using UnityMCP.Missions;
using Map = System.Collections.Generic.Dictionary<string, object>;

namespace UnityMCP.Tests
{
    public class MissionTests
    {
        static MissionValue V(string value) => new MissionValue("key", value);
        static MissionRules Rules() => new MissionRules
        {
            id = "garden", revision = 1, deadline = 6,
            facts = new[] { new MissionFact { id = "key", choices = new[] { "shed", "bag", "gate", "lost" }, initial = "shed" } },
            actions = new[]
            {
                new MissionAction { id = "walk", label = "Walk", ticks = 6, requires = new[] { V("shed") }, changes = new[] { V("bag") } },
                new MissionAction { id = "take", label = "Pick up", ticks = 1, requires = new[] { V("shed") }, changes = new[] { V("bag") } },
                new MissionAction { id = "open", actor = "gardener", label = "Open", ticks = 3, requires = new[] { V("bag") }, changes = new[] { V("gate") } },
                new MissionAction { id = "lose", label = "Lose", ticks = 1, requires = new[] { V("bag") }, changes = new[] { V("lost") } }
            },
            forbidden = new[] { new MissionExclusion { id = "lost_key", when = new[] { V("lost") } } },
            goal = new[] { V("gate") }
        };

        [Test]
        public void SearchModelsTheSameCostsActorsAndInvariantsAsPlay()
        {
            var rules = Rules();
            var game = new MissionSession(rules);
            var plan = game.FindRoute();
            CollectionAssert.AreEqual(new[] { "take", "open" }, plan.actions);
            Assert.AreEqual(4, plan.arrivalTick);
            Assert.AreEqual("budget", game.FindRoute(1).outcome);
            Assert.AreEqual(0, game.Sequence);
            Assert.IsFalse(game.TryApply("open", "gardener", 0, out var reason));
            Assert.AreEqual("prerequisite", reason);
            Assert.IsTrue(game.TryApply("take", "", 0, out _));
            Assert.IsFalse(game.TryApply("lose", "", 1, out reason));
            Assert.AreEqual("lost_key", reason);
            Assert.IsFalse(game.TryApply("open", "", 1, out reason));
            Assert.AreEqual("wrong_actor", reason);
            Assert.IsFalse(game.TryApply("open", "gardener", 0, out reason));
            Assert.AreEqual("stale_sequence", reason);
            Assert.AreEqual("bag", game["key"]);
            Assert.IsTrue(game.TryApply(plan.actions[1], plan.actors[1], 1, out _));
            Assert.IsTrue(game.Won);
            Assert.AreEqual(plan.arrivalTick, game.Tick);
            Assert.AreEqual(0, game.Available("gardener").Length);
            rules.actions[1].ticks = 5;
            var changed = new MissionSession(rules);
            Assert.AreEqual("unreachable", changed.FindRoute().outcome);
            Assert.IsTrue(changed.TryApply("take", "", 0, out _));
            Assert.IsFalse(changed.TryApply("open", "gardener", 1, out reason));
            Assert.AreEqual("deadline", reason);
            Assert.AreNotEqual(changed.Fingerprint, game.Fingerprint);
            Assert.Throws<ArgumentException>(() => changed.Restore(game.Save()));
        }

        [Test]
        public void BadSavesCannotChangeLiveState()
        {
            var game = new MissionSession(Rules());
            Assert.IsTrue(game.TryApply("take", "", 0, out _));
            var good = game.Save();
            var broken = game.Snapshot();
            foreach (var values in new[] { Array.Empty<MissionValue>(), new[] { V("bag"), V("shed") }, new[] { V("lost") },
                new[] { V("unknown") }, new[] { new MissionValue("other", "bag") } })
            {
                broken.values = values;
                Assert.Throws<ArgumentException>(() => game.Restore(JsonUtility.ToJson(broken)));
                Assert.AreEqual(good, game.Save());
            }
            var restored = new MissionSession(Rules());
            restored.Restore(good);
            Assert.AreEqual(good, restored.Save());
            Assert.IsTrue(restored.TryApply("open", "gardener", 1, out _));
            Assert.IsTrue(restored.Won);
        }

        [Test]
        public void ClockAndLiveGenerationSurviveRejectedCheckpoints()
        {
            var rules = Rules();
            foreach (var action in rules.actions) action.ticks = 2;
            var game = new MissionSession(rules);
            var initial = game.Save();
            var generation = game.Generation;
            Assert.AreEqual(32, generation.Length);
            CollectionAssert.AreEqual(new[] { "walk", "take", "lose" }, game.ActionIds());
            Assert.IsTrue(game.TryApply("take", "", 0, out _));
            var saved = game.Save();
            foreach (var clock in new[] { 1, 3 })
            {
                var invalid = game.Snapshot();
                invalid.tick = clock;
                Assert.Throws<ArgumentException>(() => game.Restore(JsonUtility.ToJson(invalid)));
                Assert.AreEqual(saved, game.Save());
                Assert.AreEqual(generation, game.Generation);
            }
            Assert.Throws<ArgumentException>(() => game.Restore(initial.Replace("\"tick\":0,", "")));
            Assert.Throws<ArgumentException>(() => game.Restore(initial.Replace("\"sequence\":0,", "")));
            Assert.AreEqual(saved, game.Save());
            game.Restore(saved);
            Assert.AreEqual(saved, game.Save());
            Assert.AreNotEqual(generation, game.Generation);
        }

        [Test]
        public void DuplicateIdsAndInvalidPredicatesAreRejected()
        {
            var rules = Rules();
            rules.actions[1].id = "walk";
            Assert.Throws<ArgumentException>(() => new MissionSession(rules));
            rules = Rules();
            rules.actions[0].requires = new[] { V("missing") };
            Assert.Throws<ArgumentException>(() => new MissionSession(rules));
            rules = Rules();
            rules.forbidden[0].when = new[] { V("shed") };
            Assert.Throws<ArgumentException>(() => new MissionSession(rules));
            rules = Rules();
            rules.actions[0].ticks = 0;
            Assert.Throws<ArgumentException>(() => new MissionSession(rules));
        }

        [Test, Category("WritesProjectAssets")]
        public void PreviewGenerateAndRepeatProtectAnEditedPrefab()
        {
            var folder = "Assets/MissionTest" + Guid.NewGuid().ToString("N");
            AssetDatabase.CreateFolder("Assets", folder.Substring(7));
            var source = folder + "/Rules.json";
            var asset = folder + "/Garden.asset";
            var prefab = folder + "/Garden.prefab";
            var args = new Map { ["action"] = "preview", ["source"] = source, ["output"] = asset };
            Map Run() => (Map)MissionTools.Run(args);
            void Write(string text)
            {
                System.IO.File.WriteAllText(source, text);
                AssetDatabase.ImportAsset(source, ImportAssetOptions.ForceSynchronousImport);
            }
            try
            {
                string json = JsonUtility.ToJson(Rules());
                Write(json.Replace("\"requires\":", "\"requries\":"));
                StringAssert.Contains("requries", Run()["error"].ToString());
                Write(json);
                var preview = Run();
                Assert.IsFalse(preview.ContainsKey("error"), MiniJSON.Serialize(preview));
                Assert.AreEqual("create", preview["status"]);
                Assert.IsFalse(System.IO.File.Exists(asset));
                args["action"] = "generate";
                Assert.AreEqual("STALE_PLAN", Run()["code"]);
                args["expectedPlanHash"] = preview["planHash"];
                Write(json.Replace("\"revision\":1", "\"revision\":2"));
                Assert.AreEqual("STALE_PLAN", Run()["code"]);
                Write(json);
                var created = Run();
                Assert.IsFalse(created.ContainsKey("error"), MiniJSON.Serialize(created));
                Assert.AreEqual("created", created["status"]);
                var instance = AssetDatabase.LoadAssetAtPath<GameObject>(prefab);
                var definition = AssetDatabase.LoadAssetAtPath<MissionDefinition>(asset);
                Assert.AreSame(definition, instance.GetComponent<MissionRunner>().definition);
                var oldGuid = AssetDatabase.AssetPathToGUID(prefab);
                args["action"] = "preview";
                var second = Run();
                Assert.AreEqual("unchanged", second["status"]);
                args["expectedPlanHash"] = second["planHash"];
                args["action"] = "generate";
                Assert.AreEqual("unchanged", Run()["status"]);
                Assert.AreEqual(oldGuid, AssetDatabase.AssetPathToGUID(prefab));
                definition.rules.actions[0].label = "Manual edit";
                EditorUtility.SetDirty(definition);
                AssetDatabase.SaveAssetIfDirty(definition);
                Assert.IsTrue(Run().ContainsKey("error"));
                Assert.AreEqual("Manual edit", definition.rules.actions[0].label);
                args["action"] = "inspect";
                args["source"] = asset;
                Assert.AreEqual("garden", Run()["mission"]);
            }
            finally
            {
                AssetDatabase.DeleteAsset(folder);
            }
        }

        [Test]
        public void RunnerCommitsBeforeSendingNotifications()
        {
            var go = EditorUtility.CreateGameObjectWithHideFlags("Garden", HideFlags.HideAndDontSave);
            var asset = ScriptableObject.CreateInstance<MissionDefinition>();
            try
            {
                asset.rules = Rules();
                var runner = go.AddComponent<MissionRunner>();
                runner.definition = asset;
                int actions = 0, restored = 0, won = 0;
                runner.onAction.AddListener(_ => { actions++; Assert.AreEqual(actions, runner.Session.Sequence); });
                runner.onRestored.AddListener(() => restored++);
                runner.onComplete.AddListener(() => won++);
                runner.Apply("take");
                runner.Restore(runner.Session.Save());
                Assert.IsTrue(runner.TryApply("open", "gardener", 1, out _));
                Assert.AreEqual(1, restored);
                Assert.AreEqual(1, won);
                Assert.AreEqual(2, actions);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
                UnityEngine.Object.DestroyImmediate(asset);
            }
        }
    }
}
#endif
