using System;
using System.Collections.Generic;
using UnityEngine;
#if UNITY_MCP_HAS_UGUI
using UButton = UnityEngine.UI.Button;
using UnityEngine.Events;
#endif
#if UNITY_MCP_HAS_UITK
using UnityEngine.UIElements;
#endif
using Map = System.Collections.Generic.Dictionary<string, object>;

namespace UnityMCP.Runtime
{
    /// <summary>
    /// Main-thread UI tracing in Play Mode and development players. Wrap a single
    /// callback at registration time and retain the result for unregistration.
    /// No replacement of existing listeners or inspection of argument values.
    /// </summary>
    public static class UIEventTrace
    {
        internal const string Description = "Observe delivery and wrapped callback execution. action:start, system:ugui|uitk, target:/Root/Control (Button or UIDocument), name for UITK, seconds 1–120. Pass returned session to read (afterSeq, limit), stop or clear.";
        internal const int Capacity = 128;
        static Session current;
        static int nextRegistration;

        static string Clip(string value) => value?.Length > 128 ? value.Substring(0, 128) : value;

        // A multicast delegate could throw before reaching its last method.
        // Never credit the entire chain to Delegate.Method.
        sealed class Callback
        {
            readonly int registration = ++nextRegistration;
            readonly object owner;
            readonly string type, method, eventName;

            public Callback(object owner, Delegate handler, string eventName)
            {
                this.owner = owner ?? throw new ArgumentNullException(nameof(owner));
                if (handler == null) throw new ArgumentNullException(nameof(handler));
                if (handler.GetInvocationList().Length != 1)
                    throw new ArgumentException("Wrap one callback at a time.", nameof(handler));
                this.eventName = Clip(eventName);
                type = Clip(handler.Method.DeclaringType?.FullName);
                method = Clip(handler.Method.Name);
            }

            public void Invoke(Action body, string phase = null)
            {
                var trace = current;
                if (trace == null || !ReferenceEquals(trace.Target, owner) || !trace.Recording)
                {
                    body();
                    return;
                }
                var row = trace.Record("callback", eventName, phase);
                row["registration"] = registration;
                row["declaringType"] = type;
                row["method"] = method;
                row["depth"] = trace.Depth++;
                double start = Time.realtimeSinceStartupAsDouble;
                try
                {
                    body();
                    row["outcome"] = "returned";
                }
                catch (Exception ex)
                {
                    row["outcome"] = "threw";
                    row["exceptionType"] = Clip(ex.GetType().FullName);
                    throw;
                }
                finally
                {
                    trace.Depth--;
                    row["durationMs"] = Math.Round((Time.realtimeSinceStartupAsDouble - start) * 1000, 3);
                }
            }
        }

#if UNITY_MCP_HAS_UGUI
        /// <summary>Register the returned delegate with this Button's onClick.</summary>
        public static UnityAction WrapClick(UButton button, UnityAction handler)
        {
            var callback = new Callback(button, handler, "onClick");
            return () =>
            {
                // UnityEvent normally skips a listener whose Unity target was destroyed.
                if (handler.Target is UnityEngine.Object target && !target) return;
                callback.Invoke(handler.Invoke);
            };
        }
#endif
#if UNITY_MCP_HAS_UITK
        /// <summary>Subscribe the returned delegate to this Button's clicked event.</summary>
        public static Action WrapClick(Button button, Action handler)
        {
            var callback = new Callback(button, handler, "clicked");
            return () => callback.Invoke(handler);
        }

        /// <summary>Register the result on this element, keeping the original propagation phase.</summary>
        public static EventCallback<T> WrapEvent<T>(VisualElement element, EventCallback<T> handler) where T : EventBase<T>, new()
        {
            var callback = new Callback(element, handler, typeof(T).Name);
            return evt =>
            {
                if (current == null) handler(evt);
                else callback.Invoke(() => handler(evt), evt.propagationPhase.ToString());
            };
        }
#endif

        internal sealed class Session
        {
            internal readonly string Id = Guid.NewGuid().ToString("N");
            internal object Target;
            internal int Depth;
            readonly Queue<Map> rows = new Queue<Map>();
            readonly Func<double> clock;
            readonly double started, deadline;
            Func<bool> detached;
            Action unsubscribe;
            int seq;
            string reason;

            internal Session(int seconds, Func<double> clock)
            {
                this.clock = clock;
                started = clock();
                deadline = started + seconds;
            }

            internal bool Recording => reason == null && clock() < deadline;

            internal Map Record(string kind, string eventName, string phase)
            {
                var row = new Map {
                    ["seq"] = ++seq, ["kind"] = kind, ["event"] = eventName, ["frame"] = Time.frameCount,
                    ["elapsedMs"] = Math.Round((clock() - started) * 1000, 3)
                };
                if (phase != null) row["phase"] = phase;
                if (rows.Count == Capacity) rows.Dequeue();
                rows.Enqueue(row);
                return row;
            }

            void Delivery(string eventName, string phase = null)
            {
                if (Recording) Record("delivery", eventName, phase);
            }

#if UNITY_MCP_HAS_UGUI
            internal void Observe(UButton button)
            {
                Target = button;
                var source = button.onClick;
                if (source == null) throw new PlayerCommandException("NOT_FOUND", "Button has no onClick event.");
                void Delivered() => Delivery("onClick");
                source.AddListener(Delivered);
                unsubscribe = () => source.RemoveListener(Delivered);
                detached = () => !button || !ReferenceEquals(button.onClick, source);
            }
#endif
#if UNITY_MCP_HAS_UITK
            internal void Observe(VisualElement element)
            {
                Target = element;
                var panel = element.panel;
                detached = () => element.panel != panel;
                ObserveEvent<PointerDownEvent>(element);
                ObserveEvent<PointerUpEvent>(element);
                ObserveEvent<ClickEvent>(element);
                ObserveEvent<NavigationSubmitEvent>(element);
                if (element is Button button && button.clickable != null)
                {
                    var clickable = button.clickable;
                    void Activated() => Delivery("clicked");
                    clickable.clicked += Activated;
                    unsubscribe += () => clickable.clicked -= Activated;
                    detached = () => element.panel != panel || button.clickable != clickable;
                }
            }

            void ObserveEvent<T>(VisualElement element) where T : EventBase<T>, new()
            {
                void Trickle(T evt) => Delivery(typeof(T).Name, "trickleDown");
                void Bubble(T evt) => Delivery(typeof(T).Name, "bubbleUp");
                element.RegisterCallback<T>(Trickle, TrickleDown.TrickleDown);
                unsubscribe += () => element.UnregisterCallback<T>(Trickle, TrickleDown.TrickleDown);
                element.RegisterCallback<T>(Bubble);
                unsubscribe += () => element.UnregisterCallback<T>(Bubble);
            }
#endif

            internal void Check()
            {
                if (reason != null) return;
                if (!Recording) Stop("expired");
                else if (detached?.Invoke() == true) Stop("detached");
            }

            internal void Stop(string why)
            {
                if (reason != null) return;
                reason = why;
                PlayerBridge.Tick -= Check;
                Target = null;
                detached = null;
                unsubscribe?.Invoke();
                unsubscribe = null;
            }

            internal Map Status()
            {
                var result = new Map {
                    ["session"] = Id, ["active"] = reason == null, ["lastSeq"] = seq,
                    ["dropped"] = seq - rows.Count, ["capacity"] = Capacity,
                    ["executionCoverage"] = "wrappedCallbacksOnly"
                };
                if (reason != null) result["stopReason"] = reason;
                return result;
            }

            internal Map Read(int after, int limit)
            {
                if (after > seq) throw Invalid("afterSeq exceeds this session's lastSeq.");
                var result = Status();
                var entries = new List<Map>();
                int next = after;
                foreach (var row in rows)
                {
                    if ((int)row["seq"] <= after) continue;
                    entries.Add(row);
                    next = (int)row["seq"];
                    if (entries.Count == limit) break;
                }
                result["entries"] = entries;
                result["nextAfterSeq"] = next;
                result["more"] = next < seq;
                result["missed"] = Math.Max(0, seq - rows.Count - after);
                return result;
            }
        }

        internal static void Reset()
        {
            current?.Stop("reset");
            current = null;
            PlayerBridge.Stopping -= Reset;
        }

        internal static void Tick() => current?.Check();

        static PlayerCommandException Invalid(string message) => new PlayerCommandException("INVALID_ARGS", message);

        static string Required(Map args, string key, int max)
        {
            if (args != null && args.TryGetValue(key, out var value) && value is string s &&
                !string.IsNullOrWhiteSpace(s) && s.Length <= max) return s;
            throw Invalid($"Pass a nonempty {key} of up to {max} characters.");
        }

        static int Number(Map args, string key, int fallback, int min, int max)
        {
            if (!args.TryGetValue(key, out var value)) return fallback;
            if (value is int || value is long || value is double || value is float)
            {
                double d = Convert.ToDouble(value);
                if (d >= min && d <= max && d == Math.Truncate(d)) return (int)d;
            }
            throw Invalid($"Expected {key} to be an integer from {min} to {max}.");
        }

        static T Find<T>(string path) where T : Behaviour
        {
#if UNITY_6000_4_OR_NEWER
            var candidates = UnityEngine.Object.FindObjectsByType<T>(FindObjectsInactive.Exclude);
#else
            var candidates = UnityEngine.Object.FindObjectsByType<T>(FindObjectsInactive.Exclude, FindObjectsSortMode.None);
#endif
            if (candidates.Length > 20000)
                throw new PlayerCommandException("CONTROL_SEARCH_INCOMPLETE", "More than 20000 candidate controls.");
            T match = null;
            foreach (var candidate in candidates)
            {
                if (!candidate || !candidate.isActiveAndEnabled) continue;
                int end = path.Length;
                for (var t = candidate.transform; t != null; t = t.parent)
                {
                    string part = t.name;
                    end -= part.Length + 1;
                    if (end < 0 || path[end] != '/' || string.CompareOrdinal(path, end + 1, part, 0, part.Length) != 0)
                    {
                        end = -1;
                        break;
                    }
                }
                if (end != 0) continue;
                if (match) throw new PlayerCommandException("AMBIGUOUS_CONTROL", "More than one active control at target.");
                match = candidate;
            }
            if (!match) throw new PlayerCommandException("NOT_FOUND", "No active " + typeof(T).Name + " at target.");
            return match;
        }

#if UNITY_MCP_HAS_UITK
        internal static VisualElement FindElement(VisualElement root, string name)
        {
            VisualElement match = null;
            int visited = 0;
            void Visit(VisualElement element, int depth)
            {
                if (++visited > 4096 || depth >= 64)
                    throw new PlayerCommandException("CONTROL_SEARCH_INCOMPLETE", "Document exceeds 4096 elements or 64 levels.");
                if (element.name == name)
                {
                    if (match != null) throw new PlayerCommandException("AMBIGUOUS_CONTROL", "Duplicate element name in document.");
                    match = element;
                }
                for (int i = 0; i < element.hierarchy.childCount; i++) Visit(element.hierarchy[i], depth + 1);
            }
            Visit(root, 0);
            return match ?? throw new PlayerCommandException("NOT_FOUND", "No element with this name in the document.");
        }
#endif

        static void Attach(Session trace, Map args)
        {
            var path = Required(args, "target", 2048);
            if (!path.StartsWith("/", StringComparison.Ordinal)) throw Invalid("target must start with /.");
            switch (Required(args, "system", 8))
            {
                case "ugui":
#if UNITY_MCP_HAS_UGUI
                    if (args.ContainsKey("name")) throw Invalid("name applies only to uitk.");
                    trace.Observe(Find<UButton>(path));
                    return;
#else
                    throw new PlayerCommandException("NOT_SUPPORTED", "Requires com.unity.ugui.");
#endif
                case "uitk":
#if UNITY_MCP_HAS_UITK
                    var name = Required(args, "name", 128);
                    var root = Find<UIDocument>(path).rootVisualElement;
                    if (root?.panel == null) throw new PlayerCommandException("NOT_FOUND", "Document has no attached panel.");
                    trace.Observe(FindElement(root, name));
                    return;
#else
                    throw new PlayerCommandException("NOT_SUPPORTED", "Requires com.unity.modules.uielements.");
#endif
                default: throw Invalid("Use system ugui or uitk.");
            }
        }

        internal static Map Start(int seconds, Func<double> clock, Action<Session> attach)
        {
            if (current?.Recording == true)
                throw new PlayerCommandException("TRACE_BUSY", "A trace is active. Stop it with its session or wait for expiry.");
            var trace = new Session(seconds, clock);
            try { attach(trace); }
            catch { trace.Stop("failed"); throw; }
            Reset();
            current = trace;
            PlayerBridge.Tick += trace.Check;
            PlayerBridge.Stopping += Reset;
            return trace.Status();
        }

        internal static object Command(Map args)
        {
            Tick();
            string action = Required(args, "action", 8);
            foreach (var key in args.Keys)
            {
                if (key == "action" || key == PlayerArgs.TimeoutKey) continue;
                if (action == "start" && (key == "system" || key == "target" || key == "name" || key == "seconds")) continue;
                if (action == "read" && (key == "limit" || key == "afterSeq")) continue;
                if (action != "start" && key == "session") continue;
                throw Invalid("Unexpected parameter for this trace action.");
            }
            if (action == "start")
                return Start(Number(args, "seconds", 30, 1, 120), () => Time.realtimeSinceStartupAsDouble, trace => Attach(trace, args));
            if (action != "read" && action != "stop" && action != "clear") throw Invalid("Use start, read, stop or clear.");
            string id = Required(args, "session", 32);
            if (current == null || id != current.Id) throw new PlayerCommandException("TRACE_SESSION_MISMATCH", "No matching trace.");
            if (action == "read") return current.Read(Number(args, "afterSeq", 0, 0, int.MaxValue), Number(args, "limit", 16, 1, 32));
            if (action == "stop")
            {
                current.Stop("stopped");
                return current.Status();
            }
            Reset();
            return new Map { ["cleared"] = true };
        }
    }
}
