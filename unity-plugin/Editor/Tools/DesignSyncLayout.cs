#if UNITY_EDITOR && UNITY_MCP_HAS_UGUI
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEngine;
using UnityEngine.UI;
using Map = System.Collections.Generic.Dictionary<string, object>;
using A = UnityMCP.GraphAuthoringApi;

namespace UnityMCP
{
    internal static partial class DesignSyncTools
    {
        // LayoutGroups iterate every child. Never let a revision move unrelated objects
        // or silently lay out siblings in a different order than the incoming design.
        static void CheckOrder(List<Layer> layers, List<object> conflicts = null)
        {
            // uGUI draws later siblings on top. Existing objects retain their
            // order and newly created objects append, even in a plain frame.
            foreach (var stack in layers.Where(l => !l.Controlled).GroupBy(l => l.Parent))
            {
                var existing = stack.Where(l => l.Rect).OrderBy(l => l.Rect.GetSiblingIndex()).ToList();
                var projected = existing.Concat(stack.Where(l => !l.Rect)).ToList();
                if (projected.SequenceEqual(stack)) continue;
                string message = "Existing layers retain their order. Reorder mapped siblings manually or append new layers at the end.";
                A.Require(conflicts != null, message);
                conflicts.Add(new Map {
                    ["key"] = stack.Key?.Key, ["field"] = "siblingOrder", ["message"] = message,
                    ["current"] = existing.Select(l => l.Key).ToArray(),
                    ["projected"] = projected.Select(l => l.Key).ToArray(),
                    ["incoming"] = stack.Select(l => l.Key).ToArray()
                });
            }
            foreach (var group in layers.Where(l => l.Direction != null))
            {
                var items = layers.Where(l => l.Parent == group).ToList();
                A.Require(items.Count > 0, $"Flow '{group.Key}' requires children.");
                if (!group.Rect) continue;
                int index = 0;
                foreach (var item in items)
                {
                    if (item.Rect) A.Require(item.Rect.GetSiblingIndex() == index, $"Check sibling order in '{group.Key}'.");
                    index++;
                }
                A.Require(group.Rect.childCount == items.Count(l => l.Rect), $"Unmapped children in '{group.Key}'.");
            }
        }

        sealed partial class Layer
        {
            public string Direction;
            public bool Controlled => Parent?.Direction != null;
            bool HugX, HugY;
            bool Fit => !Controlled && (HugX || HugY);
            public string LayoutShape => $"{Direction}/{Controlled}/{Fit && HugX}/{Fit && HugY}";

            public void ParseLayout(Map data, float[] anchors)
            {
                if (data.TryGetValue("flow", out var raw))
                {
                    var flow = A.Obj(raw);
                    Direction = A.Str(flow, "direction");
                    A.Require(Kind != "text" && (Direction == "row" || Direction == "column") && flow.Count == 4,
                        "Use flow {direction:row|column,padding:[left,top,right,bottom],spacing,alignment:[x,y]} on containers.");
                    float Number(object value, bool integer)
                    {
                        float n = (float)A.ConvertValue(value, typeof(float));
                        A.Require(Mathf.Abs(n) <= 100000 && (!integer || n >= 0 && n == (int)n), "Invalid spacing or padding.");
                        return n;
                    }
                    var pad = flow.TryGetValue("padding", out var p) ? p as List<object> : null;
                    var align = flow.TryGetValue("alignment", out var a) ? a as List<object> : null;
                    A.Require(pad?.Count == 4 && align?.Count == 2 && flow.ContainsKey("spacing"), "Invalid flow fields.");
                    int Alignment(object v)
                    {
                        int n = System.Array.IndexOf(new[] { "MIN", "CENTER", "MAX" }, v as string);
                        A.Require(n >= 0, "Use MIN, CENTER or MAX alignment.");
                        return n;
                    }
                    GroupFields(Fields, Number(flow["spacing"], false), new RectOffset((int)Number(pad[0], true),
                        (int)Number(pad[2], true), (int)Number(pad[1], true), (int)Number(pad[3], true)),
                        (TextAnchor)(Alignment(align[0]) + 3 * Alignment(align[1])));
                }
                if (!data.TryGetValue("sizing", out var modes))
                {
                    A.Require(!Controlled, $"Supply sizing for '{Key}' inside a flow.");
                    return;
                }
                var list = modes as List<object>;
                A.Require(list?.Count == 2 && list.All(m => m is string s && (s == "fixed" || s == "fill" || s == "hug")),
                    "Supply sizing [horizontal,vertical] using fixed, fill or hug.");
                HugX = (string)list[0] == "hug";
                HugY = (string)list[1] == "hug";
                A.Require(!(HugX || HugY) || Kind == "text" || Direction != null, "Hug requires text or a flow.");
                if (Controlled)
                {
                    A.Require(!data.ContainsKey("anchors"), "A flow drives its children's anchors.");
                    foreach (var key in new[] { "x", "y", "anchorLeft", "anchorRight", "anchorTop", "anchorBottom" }) Fields.Remove(key);
                    // Native LayoutElement preferred values. Negative delegates to
                    // Text or a nested group. Zero reserves only a flexible share.
                    float Preferred(int axis, bool parentHugs)
                    {
                        if ((string)list[axis] == "fixed") return Size[axis];
                        if ((string)list[axis] == "hug") return -1;
                        A.Require(!parentHugs, "Cannot fill a hugging parent on the same axis.");
                        return 0;
                    }
                    Fields["width"] = Preferred(0, Parent.HugX);
                    Fields["height"] = Preferred(1, Parent.HugY);
                }
                else
                {
                    A.Require(!list.Contains("fill") && (!HugX || anchors[0] == anchors[2]) && (!HugY || anchors[1] == anchors[3]),
                        "Outside a flow, use anchors to stretch and keep hugging axes pinned.");
                    if (HugX) Fields.Remove("width");
                    if (HugY) Fields.Remove("height");
                }
            }

            static void GroupFields(Map fields, float spacing, RectOffset padding, TextAnchor alignment)
            {
                fields["spacing"] = spacing;
                fields["paddingLeft"] = padding.left;
                fields["paddingTop"] = padding.top;
                fields["paddingRight"] = padding.right;
                fields["paddingBottom"] = padding.bottom;
                fields["alignment"] = (int)alignment;
            }

            static ContentSizeFitter.FitMode Mode(bool hug) => hug ? ContentSizeFitter.FitMode.PreferredSize : ContentSizeFitter.FitMode.Unconstrained;

            void CheckLayout(RectTransform rect, RectTransform parent)
            {
                var fitter = rect.GetComponent<ContentSizeFitter>();
                var driver = rect.drivenByObject;
                A.Require(!driver || (Controlled && driver == parent.GetComponent<LayoutGroup>()) || (Fit && driver == fitter),
                    $"Unexpected RectTransform driver on '{Key}'.");
                if (!Controlled && !Fit && Direction == null) return;
                var group = rect.GetComponent<HorizontalOrVerticalLayoutGroup>();
                A.Require(rect.GetComponents<ILayoutController>().Length == (Direction == null ? 0 : 1) + (Fit ? 1 : 0) &&
                    (!Fit || fitter && fitter.enabled && fitter.horizontalFit == Mode(HugX) && fitter.verticalFit == Mode(HugY)) &&
                    (Direction == null || group && group.enabled &&
                    group.GetType() == (Direction == "row" ? typeof(HorizontalLayoutGroup) : typeof(VerticalLayoutGroup)) &&
                    group.childControlWidth && group.childControlHeight && !group.childForceExpandWidth && !group.childForceExpandHeight &&
                    !group.childScaleWidth && !group.childScaleHeight && !group.reverseArrangement),
                    $"Unexpected or missing layout controller on '{Key}'.");
                if (!Controlled) return;
                var item = rect.GetComponent<LayoutElement>();
                bool Valid(float min, float preferred, float flexible) =>
                    preferred >= -1 && (preferred == -1 || preferred >= 0) &&
                    min == Mathf.Max(0, preferred) && flexible == (preferred == 0 ? 1 : 0);
                A.Require(item && item.enabled && !item.ignoreLayout && item.layoutPriority == 1 &&
                    rect.GetComponents<ILayoutIgnorer>().Length == 1 &&
                    Valid(item.minWidth, item.preferredWidth, item.flexibleWidth) &&
                    Valid(item.minHeight, item.preferredHeight, item.flexibleHeight), $"Check LayoutElement settings on '{Key}'.");
            }

            void ReadLayout(Map state)
            {
                if (Direction != null)
                {
                    var group = Rect.GetComponent<HorizontalOrVerticalLayoutGroup>();
                    GroupFields(state, group.spacing, group.padding, group.childAlignment);
                }
                if (Controlled)
                {
                    var item = Rect.GetComponent<LayoutElement>();
                    state["width"] = item.preferredWidth;
                    state["height"] = item.preferredHeight;
                }
                if (Controlled || Fit)
                    foreach (var key in state.Keys.Except(Fields.Keys).ToList()) state.Remove(key);
            }

            void SetLayout(bool undo)
            {
                if (!undo && Fit)
                {
                    var fitter = Rect.gameObject.AddComponent<ContentSizeFitter>();
                    fitter.horizontalFit = Mode(HugX);
                    fitter.verticalFit = Mode(HugY);
                }
                if (Direction != null && (!undo || Write.Keys.Any(k => k.StartsWith("padding") || k == "spacing" || k == "alignment")))
                {
                    var group = undo ? Rect.GetComponent<HorizontalOrVerticalLayoutGroup>() :
                        Direction == "row" ? (HorizontalOrVerticalLayoutGroup)Rect.gameObject.AddComponent<HorizontalLayoutGroup>()
                        : Rect.gameObject.AddComponent<VerticalLayoutGroup>();
                    if (undo) Undo.RecordObject(group, "Update design flow");
                    group.childControlWidth = group.childControlHeight = true;
                    group.childForceExpandWidth = group.childForceExpandHeight = false;
                    group.spacing = (float)expected["spacing"];
                    group.padding = new RectOffset((int)expected["paddingLeft"], (int)expected["paddingRight"],
                        (int)expected["paddingTop"], (int)expected["paddingBottom"]);
                    group.childAlignment = (TextAnchor)(int)expected["alignment"];
                    if (undo) PrefabUtility.RecordPrefabInstancePropertyModifications(group);
                }
                if (Controlled && (!undo || Write.ContainsKey("width") || Write.ContainsKey("height")))
                {
                    var item = undo ? Rect.GetComponent<LayoutElement>() : Rect.gameObject.AddComponent<LayoutElement>();
                    if (undo) Undo.RecordObject(item, "Update design size");
                    item.preferredWidth = (float)expected["width"];
                    item.preferredHeight = (float)expected["height"];
                    item.minWidth = Mathf.Max(0, item.preferredWidth);
                    item.minHeight = Mathf.Max(0, item.preferredHeight);
                    item.flexibleWidth = item.preferredWidth == 0 ? 1 : 0;
                    item.flexibleHeight = item.preferredHeight == 0 ? 1 : 0;
                    if (undo) PrefabUtility.RecordPrefabInstancePropertyModifications(item);
                }
            }
        }
    }
}
#endif
