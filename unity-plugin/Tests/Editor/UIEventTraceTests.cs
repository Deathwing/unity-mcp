#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using UnityEngine;
using UnityMCP.Runtime;
#if UNITY_MCP_HAS_UGUI
using UButton = UnityEngine.UI.Button;
#endif
#if UNITY_MCP_HAS_UITK
using UnityEngine.UIElements;
#endif
using Map = System.Collections.Generic.Dictionary<string, object>;
using Object = UnityEngine.Object;

namespace UnityMCP.Tests
{
    public class UIEventTraceTests
    {
        readonly List<Object> created = new List<Object>();
        string session;
        int calls;

        [TearDown]
        public void TearDown()
        {
            UIEventTrace.Reset();
            for (int i = created.Count - 1; i >= 0; --i)
                if (created[i]) Object.DestroyImmediate(created[i]);
            created.Clear();
            calls = 0;
        }

        static Map Run(Map args) => (Map)UIEventTrace.Command(args);
        Map Act(string action) => Run(new Map { ["action"] = action, ["session"] = session });
        List<Map> Entries() => (List<Map>)Act("read")["entries"];
        void ContinueGame() => calls++;

        [Test]
        public void EditorRequiresPlayAndRejectsBadStartBeforeAttaching()
        {
            var args = new Map { ["action"] = "start", ["system"] = "ugui", ["target"] = "/menu", ["seconds"] = 1.5 };
            Assert.AreEqual("PLAY_MODE_REQUIRED", ((Map)UIEventTraceTools.Run(args))["code"]);
            Assert.AreEqual("INVALID_ARGS", Assert.Throws<PlayerCommandException>(() => Run(args)).Code);
            args["seconds"] = 120;
            args["extra"] = true;
            Assert.AreEqual("INVALID_ARGS", Assert.Throws<PlayerCommandException>(() => Run(args)).Code);
        }

#if UNITY_MCP_HAS_UGUI
        UButton NewButton()
        {
            var go = new GameObject("MCP_TraceTest", typeof(RectTransform), typeof(UButton));
            created.Add(go);
            return go.GetComponent<UButton>();
        }

        static Map StartButton() => Run(new Map {
            ["action"] = "start", ["system"] = "ugui", ["target"] = "/MCP_TraceTest",
            [PlayerArgs.TimeoutKey] = 1000
        });

        [Test]
        public void OnlyWrappedExecutionIsCreditedAndStopPreservesTheGameListeners()
        {
            var button = NewButton();
            button.onClick.AddListener(ContinueGame);
            var traced = UIEventTrace.WrapClick(button, ContinueGame);
            button.onClick.AddListener(traced);
            session = (string)StartButton()["session"];
            Assert.IsEmpty(Entries());
            Assert.Zero(calls);
            Assert.AreEqual("TRACE_BUSY", Assert.Throws<PlayerCommandException>(() => StartButton()).Code);
            button.onClick.Invoke();
            Assert.AreEqual(2, calls);
            var rows = Entries();
            Assert.AreEqual(2, rows.Count);
            Assert.AreEqual("callback", rows[0]["kind"]);
            Assert.AreEqual(nameof(ContinueGame), rows[0]["method"]);
            Assert.AreEqual("returned", rows[0]["outcome"]);
            Assert.GreaterOrEqual((double)rows[0]["durationMs"], 0);
            Assert.AreEqual("delivery", rows[1]["kind"]);
            Assert.IsFalse(rows[1].ContainsKey("method"));
            Assert.AreEqual("stopped", Act("stop")["stopReason"]);
            button.onClick.Invoke();
            Assert.AreEqual(4, calls);
            Assert.AreEqual(2, Entries().Count);
            button.onClick.RemoveListener(traced);
            Assert.AreEqual(true, Act("clear")["cleared"]);
            Assert.AreEqual("TRACE_SESSION_MISMATCH", Assert.Throws<PlayerCommandException>(() => Act("read")).Code);
        }

        [Test]
        public void ExceptionsAreRethrownWithoutMessagesAndCanPreventDelivery()
        {
            var button = NewButton();
            var failure = new InvalidOperationException("private details");
            button.onClick.AddListener(UIEventTrace.WrapClick(button, () => throw failure));
            button.onClick.AddListener(UIEventTrace.WrapClick(button, ContinueGame));
            session = (string)StartButton()["session"];
            Assert.AreSame(failure, Assert.Throws<InvalidOperationException>(() => button.onClick.Invoke()));
            Assert.Zero(calls);
            var row = Entries().Single();
            Assert.AreEqual("threw", row["outcome"]);
            Assert.AreEqual(typeof(InvalidOperationException).FullName, row["exceptionType"]);
            StringAssert.DoesNotContain("private details", MiniJSON.Serialize(row));
        }

        [Test]
        public void ExpiryAndCursorReportLostEntriesAndRejectStaleClear()
        {
            var button = NewButton();
            double now = 0;
            session = (string)UIEventTrace.Start(1, () => now, s => s.Observe(button))["session"];
            for (int i = 0; i < UIEventTrace.Capacity + 5; i++) button.onClick.Invoke();
            now = 1;
            button.onClick.Invoke();
            var page = Run(new Map { ["action"] = "read", ["session"] = session, ["afterSeq"] = 2L, ["limit"] = 2L });
            Assert.AreEqual("expired", page["stopReason"]);
            Assert.AreEqual(5, page["dropped"]);
            Assert.AreEqual(3, page["missed"]);
            Assert.AreEqual(7, page["nextAfterSeq"]);
            Assert.AreEqual(true, page["more"]);
            var replacement = (string)StartButton()["session"];
            Assert.AreEqual("TRACE_SESSION_MISMATCH", Assert.Throws<PlayerCommandException>(() => Act("clear")).Code);
            session = replacement;
            button.onClick.Invoke();
            Assert.AreEqual("delivery", Entries().Single()["kind"]);
            button.onClick = new UButton.ButtonClickedEvent();
            Assert.AreEqual("detached", Act("read")["stopReason"]);
        }

        [Test]
        public void RejectsDuplicateActivePaths()
        {
            NewButton();
            NewButton();
            Assert.AreEqual("AMBIGUOUS_CONTROL", Assert.Throws<PlayerCommandException>(() => StartButton()).Code);
        }
#endif

#if UNITY_MCP_HAS_UITK
        [Test]
        public void WrappedCallbacksKeepOrderAndFilterByOwner()
        {
            var button = new Button { name = "continue" };
            var other = new Button { name = "continue" };
            var inner = UIEventTrace.WrapClick(button, ContinueGame);
            var outer = UIEventTrace.WrapEvent<ClickEvent>(button, evt => inner());
            session = (string)UIEventTrace.Start(10, () => 0, s => s.Observe(button))["session"];
            UIEventTrace.WrapClick(other, ContinueGame)();
            using (var click = ClickEvent.GetPooled()) outer(click);
            var rows = Entries();
            Assert.AreEqual(2, calls);
            Assert.AreEqual(2, rows.Count);
            Assert.AreEqual("ClickEvent", rows[0]["event"]);
            Assert.AreEqual(0, rows[0]["depth"]);
            Assert.AreEqual("clicked", rows[1]["event"]);
            Assert.AreEqual(1, rows[1]["depth"]);
            Assert.AreNotEqual(rows[0]["registration"], rows[1]["registration"]);
            Assert.Throws<ArgumentException>(() => UIEventTrace.WrapClick(button, inner + inner));
            var root = new VisualElement();
            root.Add(button);
            root.Add(other);
            Assert.AreEqual("AMBIGUOUS_CONTROL", Assert.Throws<PlayerCommandException>(() =>
                UIEventTrace.FindElement(root, "continue")).Code);
        }

        [Test]
        public void LiveSubmitSeparatesDeliveryFromCallbackAndOmitsValues()
        {
            var settings = ScriptableObject.CreateInstance<PanelSettings>();
            created.Add(settings);
            var go = new GameObject("MCP_TraceDocument", typeof(UIDocument));
            created.Add(go);
            var doc = go.GetComponent<UIDocument>();
            doc.panelSettings = settings;
            if (doc.rootVisualElement?.panel == null) Assert.Ignore("No live panel in this editor state.");
            var button = new Button { name = "continue", text = "private caption" };
            doc.rootVisualElement.Add(button);
            button.clicked += UIEventTrace.WrapClick(button, ContinueGame);
            session = (string)Run(new Map {
                ["action"] = "start", ["system"] = "uitk", ["target"] = "/" + go.name, ["name"] = button.name
            })["session"];
            using (var submit = NavigationSubmitEvent.GetPooled())
            {
                submit.target = button;
                button.SendEvent(submit);
            }
            var rows = Entries();
            Assert.AreEqual(1, calls);
            Assert.IsTrue(rows.Any(r => (string)r["kind"] == "delivery" && (string)r["event"] == "clicked"));
            Assert.IsTrue(rows.Any(r => (string)r["kind"] == "callback" && (string)r["method"] == nameof(ContinueGame)));
            StringAssert.DoesNotContain("private caption", MiniJSON.Serialize(rows));
            button.RemoveFromHierarchy();
            Assert.AreEqual("detached", Act("read")["stopReason"]);
        }
#endif
    }
}
#endif
