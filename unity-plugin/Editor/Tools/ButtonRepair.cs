#if UNITY_EDITOR && UNITY_MCP_HAS_UGUI
using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.EventSystems;
using UnityEngine.UI;
using Map = System.Collections.Generic.Dictionary<string, object>;
using Object = UnityEngine.Object;

namespace UnityMCP
{
    // One persistent call is unambiguous. Never choose between callbacks, invent
    // a receiver or dispatch a project's UnityEvent to find out what it does.
    internal static class ButtonRepair
    {
        const string Call = ControlTraceTools.CallsPath + ".Array.data[0]";
        const string Method = Call + ".m_MethodName";
        const string State = Call + ".m_CallState";

        static object Value(SerializedProperty p)
        {
            switch (p.propertyType)
            {
                case SerializedPropertyType.Boolean: return p.boolValue;
                case SerializedPropertyType.Enum:
                case SerializedPropertyType.Integer: return p.intValue;
                case SerializedPropertyType.String: return p.stringValue;
                default: throw new ArgumentException("Unsupported button field " + p.propertyPath);
            }
        }

        static Map Identity(Component component) => new Map {
            ["instanceId"] = ToolRegistry.GetObjectId(component),
            ["sceneHandle"] = component.gameObject.scene.handle.ToString(),
            ["globalId"] = GlobalObjectId.GetGlobalObjectIdSlow(component).ToString()
        };

        // Include full argument values in the guard, even when trace_control
        // abbreviates a long string. Keep unrelated fields (color, name) out.
        static string CallHash(Button button, bool durable = false)
        {
            using var so = new SerializedObject(button);
            using var calls = so.FindProperty(ControlTraceTools.CallsPath);
            if (calls == null || calls.arraySize != 1) return null;
            using var call = calls.GetArrayElementAtIndex(0);
            var fields = new Map();
            using var end = call.GetEndProperty(true);
            while (call.Next(call.propertyType == SerializedPropertyType.Generic) && !SerializedProperty.EqualContents(call, end))
            {
                if (call.propertyType == SerializedPropertyType.Generic) continue;
                object value;
                if (call.propertyType == SerializedPropertyType.ObjectReference)
                    value = !call.objectReferenceValue ? null : durable ? StableId(call.objectReferenceValue) : ToolRegistry.GetObjectId(call.objectReferenceValue);
                else if (call.propertyType == SerializedPropertyType.Float) value = call.floatValue;
                else value = Value(call);
                fields[call.propertyPath] = new object[] { value, !durable && call.prefabOverride };
            }
            return SceneAuthoringPlan.Hash(fields);
        }

        static string StableId(Object value)
        {
            var id = GlobalObjectId.GetGlobalObjectIdSlow(value);
            if (id.identifierType == 0 || id.assetGUID.Empty() || id.targetObjectId == 0 ||
                GlobalObjectId.GlobalObjectIdentifierToObjectSlow(id) != value)
                throw new ArgumentException("Save the scene and referenced objects before requesting runtime verification.");
            return id.ToString();
        }

        static T Saved<T>(Map expectation, string key) where T : Object
        {
            var id = (string)expectation[key];
            var value = ReviewedSceneChange.Resolve(new Map { ["target"] = new Map { ["globalId"] = id } }, "target") as T;
            if (!value || id != StableId(value)) throw new ArgumentException("The saved " + key + " has changed.");
            return value;
        }

        static Map Listener(Button button)
        {
            using var so = new SerializedObject(button);
            using var call = so.FindProperty(Call);
            return ControlTraceTools.Listener(call, 0, new HashSet<(Object, string)>());
        }

        static bool Bound(Map listener) => Equals(((Map)listener["binding"])["status"], "compiledCandidate");

        static Map Inspect(Button button, Map args)
        {
            var edits = new List<object>();
            var blockers = new List<string>();
            var groups = new List<object>();
            var plan = new Map {
                ["button"] = Identity(button), ["path"] = ObjectRefResolver.HierarchyPath(button.gameObject),
                ["enabled"] = button.enabled, ["interactable"] = button.interactable,
                ["groups"] = groups, ["edits"] = edits, ["blockers"] = blockers
            };
            if (args.ContainsKey("observe") || args.ContainsKey("expectActive"))
            {
                if (!args.TryGetValue("expectActive", out var raw) || !(raw is bool expected) ||
                    !(ReviewedSceneChange.Resolve(args, "observe") is GameObject observed))
                    throw new ArgumentException("Specify observe (a saved scene GameObject) and expectActive (boolean).");
                plan["expectation"] = new Map {
                    ["button"] = StableId(button), ["observe"] = StableId(observed),
                    ["path"] = ObjectRefResolver.HierarchyPath(observed), ["expectActive"] = expected,
                    ["dispatch"] = "Button.OnPointerClick including runtime listeners"
                };
                CallHash(button, true); // Require stable receiver and argument references before changing anything.
            }
            void Change(Component owner, string path, object after)
            {
                using var so = new SerializedObject(owner);
                using var field = so.FindProperty(path);
                if (field == null || !field.editable) { blockers.Add("Cannot edit " + path); return; }
                var before = Value(field);
                if (before is int && after is bool flag) after = flag ? 1 : 0;
                if (Equals(before, after)) return;
                var source = PrefabUtility.GetCorrespondingObjectFromSource(owner);
                var edit = new Map {
                    ["target"] = Identity(owner), ["path"] = ObjectRefResolver.HierarchyPath(owner.gameObject),
                    ["property"] = path, ["before"] = before, ["after"] = after,
                    ["prefabOverride"] = field.prefabOverride
                };
                if (source)
                {
                    using var original = new SerializedObject(source);
                    using var inherited = original.FindProperty(path);
                    if (inherited == null) { blockers.Add("Cannot resolve prefab field " + path); return; }
                    edit["source"] = GlobalObjectId.GetGlobalObjectIdSlow(source).ToString();
                    edit["inherited"] = Value(inherited);
                }
                edits.Add(edit);
            }

            if (!button.gameObject.activeInHierarchy) blockers.Add("Review inactive objects separately before repairing the button.");
            if (!button.enabled) Change(button, "m_Enabled", true);
            if (!button.interactable) Change(button, "m_Interactable", true);
            foreach (var group in button.GetComponentsInParent<CanvasGroup>(true))
            {
                if (!group.enabled) continue;
                if (groups.Count == 12) { blockers.Add("Too many inherited CanvasGroups to verify."); break; }
                var info = new Map {
                    ["target"] = Identity(group), ["interactable"] = group.interactable,
                    ["blocksRaycasts"] = group.blocksRaycasts, ["ignoreParentGroups"] = group.ignoreParentGroups
                };
                groups.Add(info);
                if (!group.interactable || !group.blocksRaycasts)
                {
                    var children = group.GetComponentsInChildren<Transform>(true);
                    info["subtreeSize"] = children.Length;
                    info["subtreeHash"] = SceneAuthoringPlan.Hash(new Map {
                        ["objects"] = children.Select(t => ToolRegistry.GetObjectId(t)).ToList()
                    });
                    if (!group.interactable) Change(group, "m_Interactable", true);
                    if (!group.blocksRaycasts) Change(group, "m_BlocksRaycasts", true);
                }
                if (group.ignoreParentGroups) break;
            }

            var hash = CallHash(button);
            if (hash == null) blockers.Add("Require exactly one persistent onClick listener. Inspect trace_control.");
            else
            {
                var listener = Listener(button);
                listener.Remove("fields");
                listener.Remove("sourceLayers");
                listener.Remove("methodHistory");
                plan["listener"] = listener;
                plan["callHash"] = hash;
                if (!Bound(listener))
                {
                    // Only recover an overridden name from a corresponding
                    // prefab call with the same target and argument signature.
                    var source = PrefabUtility.GetCorrespondingObjectFromSource(button);
                    using var so = new SerializedObject(button);
                    using var name = so.FindProperty(Method);
                    var receiver = button.onClick.GetPersistentTarget(0);
                    var original = source && CallHash(source) != null ? Listener(source) : null;
                    if (original != null && Bound(original) && name.prefabOverride && receiver &&
                        Equals(listener["mode"], original["mode"]) &&
                        Equals(ToolRegistry.GetString(listener, "argumentType"), ToolRegistry.GetString(original, "argumentType")) &&
                        (receiver == source.onClick.GetPersistentTarget(0) ||
                         PrefabUtility.GetCorrespondingObjectFromSource(receiver) == source.onClick.GetPersistentTarget(0)))
                        Change(button, Method, original["method"]);
                    else blockers.Add("No valid binding or unambiguous prefab method to restore.");
                }
                if (Equals(listener["callState"], "Off")) Change(button, State, (int)UnityEventCallState.RuntimeOnly);
                else if (!Equals(listener["callState"], "RuntimeOnly") && !Equals(listener["callState"], "EditorAndRuntime"))
                    blockers.Add("Unknown listener state.");
            }
            if (args.ContainsKey("x") || args.ContainsKey("y"))
            {
                var hit = ControlTraceTools.TracePoint(args, ref button);
                if (hit.ContainsKey("error")) throw new ArgumentException("Use x and y within the Game view in screen pixels.");
                plan["hitTest"] = hit;
            }
            return plan;
        }

        static Component Resolve(Map id)
        {
            if (id.ContainsKey("saved")) return Saved<Component>(id, "globalId");
            var obj = ReviewedSceneChange.Resolve(new Map {
                ["target"] = new Map { ["instanceId"] = id["instanceId"] }
            }, "target") as Component;
            if (!obj || !Equals(obj.gameObject.scene.handle.ToString(), id["sceneHandle"]) ||
                !Equals(GlobalObjectId.GetGlobalObjectIdSlow(obj).ToString(), id["globalId"]))
                throw new ArgumentException("Scene identity changed.");
            return obj;
        }

        static bool Matches(SerializedProperty field, object expected)
        {
            var value = Value(field);
            return value is int n ? n == Convert.ToInt32(expected) : Equals(value, expected);
        }

        static void Write(Map edit, bool revert)
        {
            var owner = Resolve((Map)edit["target"]);
            var path = (string)edit["property"];
            var desired = edit[revert ? "before" : "after"];
            using var so = new SerializedObject(owner);
            using var field = so.FindProperty(path);
            if (!Matches(field, edit[revert ? "after" : "before"])) throw new InvalidOperationException("Conflicting " + path);
            // Returning an inherited field to its source value also removes
            // the override. Never revert the whole component or prefab.
            if (field.prefabOverride && edit.TryGetValue("inherited", out var inherited) &&
                (revert ? !Equals(edit["prefabOverride"], true) : Equals(desired, inherited)))
                PrefabUtility.RevertPropertyOverride(field, InteractionMode.UserAction);
            else
            {
                if (desired is bool flag) field.boolValue = flag;
                else if (desired is string text) field.stringValue = text;
                else field.intValue = Convert.ToInt32(desired);
                so.ApplyModifiedProperties();
            }
            so.Update();
            using var check = so.FindProperty(path);
            if (!Matches(check, desired) || (revert && check.prefabOverride != (bool)edit["prefabOverride"]))
                throw new InvalidOperationException("Could not retain " + path);
        }

        static Map Verify(Button button, Map args)
        {
            var evidence = Inspect(button, args);
            var result = new Map {
                ["verified"] = false, ["projectCallback"] = "unobserved",
                ["scope"] = args.ContainsKey("x") ? "bindingAndIsolatedClickAtHit" : "bindingAndIsolatedClick",
                ["isolatedClicks"] = 0, ["isInteractable"] = button.IsInteractable(),
                ["blockers"] = evidence["blockers"]
            };
            if (evidence.TryGetValue("listener", out var listener)) result["listener"] = listener;
            if (evidence.TryGetValue("hitTest", out var hit))
            {
                result["hitTest"] = hit;
                if (!Equals(((Map)hit)["buttonIsClickReceiver"], true)) return result;
            }
            if (((List<string>)evidence["blockers"]).Count != 0 || ((List<object>)evidence["edits"]).Count != 0 ||
                !button.isActiveAndEnabled || !button.IsInteractable()) return result;

            // Standard Button only. OnPointerClick runs synchronously. No
            // ExecuteEvents (which would reach other components) and no frame
            // or serialization boundary while the isolated event is installed.
            var original = button.onClick;
            int count = 0;
            var probe = new Button.ButtonClickedEvent();
            probe.AddListener(() => count++);
            try
            {
                button.onClick = probe;
                button.OnPointerClick(new PointerEventData(null) { button = PointerEventData.InputButton.Left });
            }
            finally { button.onClick = original; }
            result["isolatedClicks"] = count;
            result["verified"] = count == 1;
            return result;
        }

        internal static object Run(Map args, string action, Button button)
        {
            if (button.GetType() != typeof(Button)) return ToolError.NotSupported("Use a standard uGUI Button without custom event overrides.");
            var plan = Inspect(button, args);
            var edits = (List<object>)plan["edits"];
            var hash = SceneAuthoringPlan.Hash(plan);
            bool ready = edits.Count > 0 && ((List<string>)plan["blockers"]).Count == 0;
            var report = new Map { ["plan"] = plan, ["planHash"] = hash, ["applied"] = false, ["wouldChange"] = ready };
            if (action == "preview") return report;
            if (!Equals(hash, ToolRegistry.GetString(args, "expectedPlanHash")))
                return ToolError.Make("STALE_PLAN", "Review the current button plan before applying.", extra: report);
            if (!ready) return ToolError.Make("NO_REPAIR", "No unambiguous change. Inspect blockers or trace_control.", extra: report);
            var point = new Map();
            if (args.ContainsKey("x")) { point["x"] = args["x"]; point["y"] = args["y"]; }
            try
            {
                SceneAuthoringPlan.WithUndo("Repair button", () => {
                    foreach (Map edit in edits) Write(edit, false);
                    var verification = Verify(button, point);
                    report["verification"] = verification;
                    if (!Equals(verification["verified"], true)) throw new InvalidOperationException("Button verification failed.");
                    var snapshot = new Map {
                        ["buttonPlan"] = true, ["button"] = Identity(button), ["edits"] = edits,
                        ["afterCall"] = CallHash(button), ["point"] = point
                    };
                    if (plan.TryGetValue("expectation", out var expectation))
                    {
                        ((Map)snapshot["button"])["saved"] = true;
                        snapshot["edits"] = edits.Cast<Map>().Select(edit => new Map(edit) {
                            ["target"] = new Map((Map)edit["target"]) { ["saved"] = true }
                        }).ToList();
                        snapshot["expectation"] = expectation;
                        snapshot["binding"] = CallHash(button, true);
                        report["requiresPlayVerification"] = true;
                    }
                    report["checkpoint"] = ReviewedSceneChange.Store("repair", snapshot, true);
                });
            }
            catch (Exception e)
            {
                report["rolledBack"] = Equals(hash, SceneAuthoringPlan.Hash(Inspect(button, args)));
                return ToolError.Make("VERIFICATION_FAILED", e.Message, extra: report);
            }
            report["applied"] = true;
            return report;
        }

        // SessionState survives domain reload. Write the attempt before dispatch,
        // so an interrupted/reentrant call can never replay a project callback.
        internal static object VerifyPlay(Map snapshot, Map args, string key, string token)
        {
            if (!snapshot.TryGetValue("expectation", out var raw) || !(raw is Map expected))
                return ToolError.InvalidArgs("Preview and apply with observe and expectActive first.");
            if (snapshot.TryGetValue("attempt", out var previous))
                return Receipt((Map)previous, token, true);
            if (!Application.isPlaying || !EditorApplication.isPlayingOrWillChangePlaymode || EditorApplication.isCompiling)
                return ToolError.NotSupported("Enter Play Mode before verifying this repair.");
            if (!args.TryGetValue("confirmClick", out var approval) || !Equals(approval, true))
                return ToolError.Make(ToolErrorCodes.ConfirmRequired, "confirmClick:true dispatches the actual Button including all runtime listeners.");
            var attempt = new Map {
                ["verified"] = false, ["dispatchStarted"] = false, ["frame"] = Time.frameCount,
                ["expectation"] = expected, ["status"] = "interrupted"
            };
            snapshot["attempt"] = attempt;
            void Save() => SessionState.SetString(key, MiniJSON.Serialize(snapshot));
            Save();
            try
            {
                var button = Saved<Button>(expected, "button");
                var observed = Saved<GameObject>(expected, "observe");
                var point = (Map)snapshot["point"];
                var position = Vector2.zero;
                if (point.Count > 0)
                {
                    var hit = ControlTraceTools.TracePoint(point, ref button);
                    attempt["hitTest"] = hit;
                    if (!hit.TryGetValue("buttonIsClickReceiver", out var receives) || !Equals(receives, true))
                        throw new InvalidOperationException("The button no longer receives the approved hit.");
                    position = new Vector2(ToolRegistry.GetFloat(point, "x"), ToolRegistry.GetFloat(point, "y"));
                }
                // Custom raycasters can run project code. Recheck the approved
                // binding after hit testing and before entering the callback.
                if (!Application.IsPlaying(button) || !Application.IsPlaying(observed) || button.GetType() != typeof(Button) ||
                    !Equals(CallHash(button, true), snapshot["binding"]) || !Bound(Listener(button)))
                    throw new InvalidOperationException("The saved button or persistent binding changed.");
                if (!button.isActiveAndEnabled || !button.IsInteractable())
                    throw new InvalidOperationException("Button is inactive or non-interactable.");
                bool desired = (bool)expected["expectActive"];
                attempt["before"] = observed.activeSelf;
                if (observed.activeSelf == desired)
                    throw new InvalidOperationException("Already at expected state. No transition can be established.");
                attempt["dispatchStarted"] = true;
                Save();
                button.OnPointerClick(new PointerEventData(EventSystem.current) {
                    button = PointerEventData.InputButton.Left, position = position
                });
                if (!observed || observed != Saved<GameObject>(expected, "observe"))
                    throw new InvalidOperationException("Observation target disappeared or changed identity.");
                attempt["after"] = observed.activeSelf;
                attempt["verified"] = observed.activeSelf == desired;
                attempt["status"] = observed.activeSelf == desired ? "observed" : "unchanged";
            }
            catch (Exception e)
            {
                attempt["status"] = "failed";
                attempt["reason"] = e.Message;
            }
            Save();
            return Receipt(attempt, token, false);
        }

        static Map Receipt(Map attempt, string token, bool cached)
        {
            var result = new Map { ["checkpoint"] = token, ["cached"] = cached, ["runtimeVerification"] = attempt };
            return Equals(attempt["verified"], true) ? result :
                ToolError.Make("OBJECTIVE_NOT_MET", "No verified transition. Revert in Edit mode. This checkpoint cannot click again.", extra: result);
        }

        internal static object Finish(Map snapshot, string action, string key, string token)
        {
            var edits = (List<object>)snapshot["edits"];
            Button button;
            try
            {
                button = Resolve((Map)snapshot["button"]) as Button;
                var durable = snapshot.ContainsKey("expectation");
                if (durable && action == "accept") Saved<GameObject>((Map)snapshot["expectation"], "observe");
                if (!button || button.GetType() != typeof(Button) ||
                    !Equals(CallHash(button, durable), snapshot[durable ? "binding" : "afterCall"]))
                    throw new ArgumentException("Button or listener changed.");
                foreach (Map edit in edits)
                {
                    var owner = Resolve((Map)edit["target"]);
                    using var so = new SerializedObject(owner);
                    var path = (string)edit["property"];
                    using var field = so.FindProperty(path);
                    if (field == null || !Matches(field, edit["after"])) throw new ArgumentException("Changed " + path);
                    var source = PrefabUtility.GetCorrespondingObjectFromSource(owner);
                    if (edit.ContainsKey("source") != (source != null)) throw new ArgumentException("Changed prefab connection.");
                    if (!source) continue;
                    using var original = new SerializedObject(source);
                    using var inherited = original.FindProperty(path);
                    if (!Equals(GlobalObjectId.GetGlobalObjectIdSlow(source).ToString(), edit["source"]) ||
                        inherited == null || !Matches(inherited, edit["inherited"])) throw new ArgumentException("Changed prefab source.");
                }
            }
            catch (ArgumentException e) { return ToolError.Make("STALE_CHECKPOINT", e.Message); }
            var result = new Map { ["action"] = action, ["checkpoint"] = token, ["button"] = snapshot["button"] };
            if (snapshot.TryGetValue("attempt", out var attempt)) result["runtimeVerification"] = attempt;
            if (action == "accept" && snapshot.ContainsKey("expectation") &&
                (!(attempt is Map evidence) || !Equals(evidence["verified"], true)))
                return ToolError.Make("OBJECTIVE_NOT_MET", "This checkpoint requires an observed Play Mode transition.", extra: result);
            if (action == "revert")
                SceneAuthoringPlan.WithUndo("Revert button repair", () => {
                    foreach (Map edit in edits.AsEnumerable().Reverse()) Write(edit, true);
                });
            else
            {
                var verification = Verify(button, (Map)snapshot["point"]);
                if (!Equals(verification["verified"], true))
                    return ToolError.Make("OBJECTIVE_NOT_MET", "Button no longer verifies. Revert the checkpoint.", extra: verification);
                result["verification"] = verification;
            }
            SessionState.EraseString(key);
            return result;
        }
    }
}
#endif
