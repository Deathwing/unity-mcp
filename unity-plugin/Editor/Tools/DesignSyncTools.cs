#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
#if UNITY_MCP_HAS_UGUI
using UnityEngine.UI;
#endif
using Map = System.Collections.Generic.Dictionary<string, object>;
using A = UnityMCP.GraphAuthoringApi;

namespace UnityMCP
{
    internal static partial class DesignSyncTools
    {
        [MCPTool("design_sync", Tags = new[] { "ui/ugui", "authoring" }, StrictParameters = true,
            Description = "Preview or apply a local design to editable uGUI layers. Merge against the previous design, preserving Unity-only edits and event handlers.",
            Details = "Edit Mode. For extracted PSD pixels, pass spriteImport as design with spriteFolder and preview_sprites, then apply_sprites with expectedPlanHash. Creates new Sprite PNGs only. Preview the returned design separately. For editable PSDs use preview_recipe and apply_recipe with spriteFolder and design:{name,effectRecipe,spriteMap?}. Reopen with read_recipe, spriteFolder and design:{name,revision}. See docs/psd-recipes.md. For scene edits supply a Canvas or panel by instanceId or globalId. Design format {layers:[{key,kind,name?,parent?,x,y,width,height,anchors?,flow?,sizing?,sprite?,color?,text?,fontSize?}]}. List parents before children. kind: frame, image, button or text. Positive y goes down from top left in parent units. Optional normalized anchors [left,top,right,bottom] use the same origin. Use unity_design_import with layoutMode dynamic for native groups and hug sizing. Graphics require #RRGGBB[AA] color. Images and buttons accept sprite GUID:localFileId. Text requires text and fontSize. Existing children match by exact name (default key) under their mapped parent. Include the last accepted design as previous for updates. No deletions, renames or reparenting. Preview first, then apply with expectedPlanHash. One Undo step. See docs/design-sync.md.")]
        [MCPParam("action", Required = true, EnumValues = new[] { "preview", "apply", "preview_sprites", "apply_sprites", "preview_recipe", "apply_recipe", "read_recipe" })]
        [MCPParam("target", JsonSchema = ReflectionTools.TargetSchema, Description = "Required for scene preview/apply. Canvas or panel by instanceId or globalId.")]
        [MCPParam("spriteFolder", Description = "Existing Assets folder for Sprite or recipe operations.")]
        [MCPParam("design", Required = true, Type = "object", Description = "Layer handoff or PSD recipe request.")]
        [MCPParam("previous", Type = "object", Description = "Last accepted handoff. Omit only on first import or exact match.")]
        [MCPParam("expectedPlanHash", Description = "Required on apply. Use the planHash from preview.")]
        [MCPParam("dryRun", Type = "boolean", Description = "Force preview even for apply.")]
        internal static object Run(Map args)
        {
#if !UNITY_MCP_HAS_UGUI
            return ToolError.NotSupported("Install com.unity.ugui to sync a design.");
#else
            try
            {
                A.Require(!EditorApplication.isPlayingOrWillChangePlaymode && !EditorApplication.isCompiling,
                    "Sync the design in stable Edit Mode.");
                string action = A.Str(args, "action");
                if (action == "preview_recipe" || action == "apply_recipe" || action == "read_recipe")
                    return EffectRecipe(args, action);
                if (action == "preview_sprites" || action == "apply_sprites")
                    return ImportSprites(args, action == "apply_sprites");
                A.Require(args.ContainsKey("target") && !args.ContainsKey("spriteFolder"),
                    "Supply a target and omit spriteFolder for scene operations.");
                var handle = ObjectRefResolver.ParseHandle(args["target"]);
                A.Require(handle.InstanceId.HasValue || handle.GlobalId != null, "Use a scene instanceId or globalId for target.");
                var obj = ObjectRefResolver.Resolve(handle, out var reason);
                var go = obj as GameObject ?? (obj as Component)?.gameObject;
                if (!go) return ToolError.NotFound("Scene target. " + reason);
                var root = go.transform as RectTransform;
                A.Require(root && go.scene.IsValid() && go.scene.isLoaded && !EditorUtility.IsPersistent(go) &&
                    !EditorSceneManager.IsPreviewScene(go.scene) && PrefabStageUtility.GetPrefabStage(go) == null &&
                    root.GetComponentInParent<Canvas>(true), "Target a Canvas or panel in a loaded scene outside Prefab Mode.");
                A.Require(A.Str(args, "action") == "preview" || A.Str(args, "action") == "apply", "Use preview or apply.");

                var layers = Parse(args["design"]);
                var previous = args.TryGetValue("previous", out var raw) ? Parse(raw, false) : new List<Layer>();
                var byKey = layers.ToDictionary(l => l.Key);
                foreach (var old in previous)
                {
                    A.Require(byKey.TryGetValue(old.Key, out var next) && next.Kind == old.Kind &&
                        next.Name == old.Name && next.Parent?.Key == old.Parent?.Key,
                        $"Keep key, kind, name and parent of '{old.Key}'. Structural changes require manual review.");
                    A.Require(next.LayoutShape == old.LayoutShape, $"Changing layout components on '{old.Key}' requires manual review.");
                    next.Base = old.Fields;
                }

                bool preview = A.Str(args, "action") == "preview" || ToolRegistry.GetBool(args, "dryRun");
                var conflicts = new List<object>();
                foreach (var layer in layers) layer.Plan(root, conflicts);
                CheckOrder(layers, conflicts);
                var result = new Map {
                    ["dryRun"] = preview, ["canApply"] = conflicts.Count == 0,
                    ["create"] = layers.Count(l => !l.Rect), ["update"] = layers.Count(l => l.Rect && l.Write.Count > 0),
                    ["unchanged"] = layers.Count(l => l.Rect && l.Write.Count == 0),
                    ["layers"] = layers.Select(l => l.Report).ToList(), ["conflicts"] = conflicts
                };
                if (conflicts.Count > 0)
                    return preview ? result : ToolError.Make("DESIGN_CONFLICT", "Competing changes. No layers written.",
                        "Review conflicts and reconcile the design or scene before previewing again.", false, result);

                string hash = A.Hash(ToolRegistry.GetObjectId(root) + "\n" + MiniJSON.Serialize(result["layers"]));
                result["planHash"] = hash;
                if (preview) return result;
                if (A.Str(args, "expectedPlanHash") != hash)
                    return ToolError.Make("STALE_DESIGN_PLAN", "Preview this exact design and scene again before applying.");
                if (layers.All(l => l.Write.Count == 0)) return result;

                using (new AuthoringUndoScope("MCP sync uGUI design"))
                {
                    foreach (var layer in layers) layer.Apply(root);
                    foreach (var layer in layers) layer.Verify(root);
                    CheckOrder(layers);
                }
                return result;
            }
            catch (ArgumentException ex) { return ToolError.InvalidArgs(ex.Message); }
            catch (Exception ex) { return ToolError.Make(ToolErrorCodes.ToolException, "Design sync failed. " + ex.Message); }
#endif
        }

#if UNITY_MCP_HAS_UGUI
        static readonly Vector2 TopLeft = new Vector2(0, 1);

        static string SpriteKey(Sprite sprite)
        {
            if (!sprite) return "";
            if (AssetDatabase.TryGetGUIDAndLocalFileIdentifier(sprite, out string guid, out long localId))
                return guid + ":" + localId.ToString(System.Globalization.CultureInfo.InvariantCulture);
            return "scene:" + ToolRegistry.GetObjectId(sprite);
        }

        static Sprite ResolveSprite(string key)
        {
            string path = AssetDatabase.GUIDToAssetPath(key.Substring(0, 32));
            A.Require(path.StartsWith("Assets/", StringComparison.Ordinal), $"Sprite '{key}' must be an existing project asset.");
            var matches = AssetLoadSafety.LoadAllAssetsOrMain(path).OfType<Sprite>().Where(s => SpriteKey(s) == key).Take(2).ToList();
            A.Require(matches.Count == 1, $"Expected exactly one Sprite with identity '{key}' in {path}.");
            return matches[0];
        }

        static List<Layer> Parse(object raw, bool resolve = true)
        {
            var design = A.Obj(raw);
            A.Require(design.Count == 1 && design.ContainsKey("layers"), "Supply {layers:[...]}.");
            var rows = design["layers"] as List<object>;
            A.Require(rows != null && rows.Count >= 1 && rows.Count <= 64, "Supply 1–64 layers.");
            var layers = new List<Layer>();
            foreach (var row in rows)
            {
                var data = A.Obj(row);
                string Get(string field, int limit = 96)
                {
                    A.Require(data.TryGetValue(field, out var value) && value is string s && s.Length <= limit &&
                        !s.Contains('\0') && (field == "text" || !string.IsNullOrWhiteSpace(s)),
                        $"Expected {field} string of at most {limit} characters.");
                    return (string)value;
                }
                float Number(string field, bool positive = false)
                {
                    A.Require(data.TryGetValue(field, out var n), $"Missing {field}.");
                    float f = (float)A.ConvertValue(n, typeof(float));
                    A.Require(Mathf.Abs(f) <= 100000 && (!positive || f > 0), $"Invalid {field}.");
                    return f;
                }
                var layer = new Layer { Key = Get("key"), Kind = Get("kind") };
                A.Require(!layers.Any(l => l.Key == layer.Key), $"Duplicate key '{layer.Key}'.");
                layer.Name = data.ContainsKey("name") ? Get("name") : layer.Key;
                A.Require(!layer.Name.Contains('/') && !layer.Name.Any(char.IsControl), "Use simple child names without '/'.");
                if (data.ContainsKey("parent"))
                {
                    string key = Get("parent");
                    layer.Parent = layers.Find(l => l.Key == key);
                    A.Require(layer.Parent != null, $"List parent '{key}' before '{layer.Key}'.");
                }
                A.Require(!layers.Any(l => l.Name == layer.Name && l.Parent == layer.Parent), $"Duplicate child name '{layer.Name}'.");
                A.Require(new[] { "frame", "image", "button", "text" }.Contains(layer.Kind), "Use kind frame, image, button or text.");
                var fields = layer.Fields;
                layer.Size = new Vector2(Number("width", true), Number("height", true));
                var a = new float[4];
                if (data.TryGetValue("anchors", out var anchors))
                {
                    var values = anchors as List<object>;
                    A.Require(values != null && values.Count == 4, "Supply anchors [left,top,right,bottom].");
                    for (int i = 0; i < 4; i++)
                    {
                        a[i] = (float)A.ConvertValue(values[i], typeof(float));
                        A.Require(a[i] >= 0 && a[i] <= 1, "Use normalized anchors.");
                    }
                    A.Require(a[0] <= a[2] && a[1] <= a[3], "Anchors must be ordered.");
                }
                // Compare native values so a Canvas resize never looks like a local edit.
                var reference = layer.Parent?.Size ?? layer.Size;
                fields["anchorLeft"] = a[0];
                fields["anchorTop"] = 1 - a[1];
                fields["anchorRight"] = a[2];
                fields["anchorBottom"] = 1 - a[3];
                fields["x"] = Number("x") - a[0] * reference.x;
                fields["y"] = Number("y") - a[1] * reference.y;
                fields["width"] = layer.Size.x - (a[2] - a[0]) * reference.x;
                fields["height"] = layer.Size.y - (a[3] - a[1]) * reference.y;
                if (data.ContainsKey("sprite"))
                {
                    A.Require(layer.Kind == "image" || layer.Kind == "button", "Only images and buttons accept sprites.");
                    string sprite = Get("sprite");
                    A.Require(System.Text.RegularExpressions.Regex.IsMatch(sprite, @"\A[0-9a-f]{32}:-?[1-9][0-9]{0,18}\z") &&
                        long.TryParse(sprite.Substring(33), out _), "Use sprite GUID:localFileId.");
                    fields["sprite"] = sprite;
                    if (resolve) layer.Asset = ResolveSprite(sprite);
                }
                if (layer.Kind != "frame")
                {
                    string hex = Get("color");
                    A.Require(ColorUtility.TryParseHtmlString(hex, out var color) && hex[0] == '#' && (hex.Length == 7 || hex.Length == 9),
                        "Supply #RRGGBB or #RRGGBBAA for color.");
                    fields["color"] = "#" + ColorUtility.ToHtmlStringRGBA(color);
                }
                if (layer.Kind == "text")
                {
                    fields["text"] = Get("text", 512);
                    float size = Number("fontSize", true);
                    A.Require(size <= 300 && size == (int)size, "Use an integer fontSize from 1 to 300.");
                    fields["fontSize"] = (int)size;
                }
                foreach (string field in data.Keys.Except(new[] { "key", "kind", "name", "parent", "anchors", "flow", "sizing" }))
                    A.Require(!field.StartsWith("anchor", StringComparison.Ordinal) && fields.ContainsKey(field), $"Unsupported {layer.Kind} property '{field}'.");
                layer.ParseLayout(data, a);
                layers.Add(layer);
            }
            return layers;
        }

        sealed partial class Layer
        {
            public string Key, Kind, Name;
            public Layer Parent;
            public RectTransform Rect;
            public Vector2 Size;
            public Sprite Asset;
            public Map Fields = new Map(), Base, Report, Write = new Map();
            readonly Map expected = new Map();

            // Only inspect direct children. A missing mapped parent must never redirect a lookup to the root.
            RectTransform Locate(RectTransform root)
            {
                var parent = Parent == null ? root : Parent.Rect;
                if (!parent) return null;
                A.Require(Controlled || !parent.GetComponent<LayoutGroup>(), $"A LayoutGroup controls the children of '{parent.name}'.");
                var matches = parent.Cast<Transform>().Where(t => t.name == Name).Take(2).ToList();
                if (matches.Count == 0) return null;
                A.Require(matches.Count == 1, $"Ambiguous child '{Name}' under '{parent.name}'.");
                var rt = matches[0] as RectTransform;
                A.Require(rt && rt.pivot.Equals(TopLeft), $"'{Key}' needs a RectTransform with a top-left pivot.");
                CheckLayout(rt, parent);
                var graphic = rt.GetComponent<Graphic>();
                bool button = rt.GetComponent<Button>();
                A.Require(button == (Kind == "button") &&
                    (Kind == "frame" ? !graphic : Kind == "text" ? graphic is Text : graphic is Image),
                    $"Child '{Name}' has incompatible components for {Kind}.");
                return rt;
            }

            Map Read()
            {
                var state = new Map {
                    ["anchorLeft"] = Rect.anchorMin.x, ["anchorTop"] = Rect.anchorMax.y,
                    ["anchorRight"] = Rect.anchorMax.x, ["anchorBottom"] = Rect.anchorMin.y,
                    ["x"] = Rect.anchoredPosition.x, ["y"] = -Rect.anchoredPosition.y,
                    ["width"] = Rect.sizeDelta.x, ["height"] = Rect.sizeDelta.y
                };
                if (Kind != "frame")
                {
                    var graphic = Rect.GetComponent<Graphic>();
                    if (Fields.ContainsKey("sprite")) state["sprite"] = SpriteKey(((Image)graphic).sprite);
                    Color color = graphic.color;
                    string hex = "#" + ColorUtility.ToHtmlStringRGBA(color);
                    // An inspector color may carry HDR or extra precision. Never equate it with a rounded swatch.
                    ColorUtility.TryParseHtmlString(hex, out var rounded);
                    state["color"] = color.Equals(rounded) ? hex : A.JsonValue(color);
                    if (graphic is Text text)
                    {
                        state["text"] = text.text;
                        state["fontSize"] = text.fontSize;
                    }
                }
                ReadLayout(state);
                return state;
            }

            public void Plan(RectTransform root, List<object> conflicts)
            {
                Rect = Locate(root);
                A.Require(Rect || Base == null, $"Previously mapped child '{Key}' is missing. Check its name and parent.");
                var current = Rect ? Read() : null;
                var kept = new List<string>();
                // Offsets and size deltas change meaning when their anchors change.
                // A competing edit anywhere on that axis requires a human decision.
                void CheckAxis(string start, string end, string position, string size)
                {
                    if (Controlled || Base == null || current == null) return;
                    var keys = Fields.ContainsKey(size) ? new[] { start, end, position, size } : new[] { start, end, position };
                    object[] Axis(Map values) => keys.Select(k => values[k]).ToArray();
                    var before = Axis(Base);
                    var live = Axis(current);
                    var incoming = Axis(Fields);
                    if (!live.SequenceEqual(before) && !incoming.SequenceEqual(before) && !live.SequenceEqual(incoming) &&
                        (!Equals(current[start], Fields[start]) || !Equals(current[end], Fields[end])))
                        conflicts.Add(new Map { ["key"] = Key, ["field"] = position + "Axis",
                            ["previous"] = before, ["current"] = live, ["incoming"] = incoming });
                }
                CheckAxis("anchorLeft", "anchorRight", "x", "width");
                CheckAxis("anchorTop", "anchorBottom", "y", "height");
                foreach (var pair in Fields)
                {
                    string field = pair.Key;
                    object before = Base == null ? null : Base.TryGetValue(field, out var baseline) ? baseline : "";
                    object incoming = pair.Value, live = current?[field];
                    expected[field] = incoming;
                    if (Equals(live, incoming)) continue;
                    if (!Rect || Equals(live, before)) Write[field] = incoming;
                    else if (Equals(incoming, before))
                    {
                        kept.Add(field);
                        expected[field] = live;
                    }
                    else conflicts.Add(new Map {
                        ["key"] = Key, ["field"] = field, ["previous"] = before, ["current"] = live, ["incoming"] = incoming
                    });
                }
                Report = new Map {
                    ["key"] = Key, ["name"] = Name, ["kind"] = Kind, ["parent"] = Parent?.Key,
                    ["instanceId"] = Rect ? ToolRegistry.GetObjectId(Rect.gameObject) : null,
                    ["current"] = current, ["write"] = Write, ["preserve"] = kept
                };
                if (Direction != null) Report["direction"] = Direction;
                if (Controlled)
                {
                    Report["layoutElement"] = true;
                    // Two valid edits can combine into a sizing cycle. Check
                    // the effective parent and child after preservation.
                    foreach (string axis in new[] { "width", "height" })
                    {
                        bool parentHugs = Parent.Controlled ? (float)Parent.expected[axis] == -1 :
                            axis == "width" ? Parent.HugX : Parent.HugY;
                        if (parentHugs && (float)expected[axis] == 0)
                            conflicts.Add(new Map { ["key"] = Key, ["field"] = "sizing", ["axis"] = axis,
                                ["parent"] = Parent.Key, ["message"] = "A child cannot fill a hugging parent on the same axis." });
                    }
                }
                if (Fit) Report["contentSizeFitter"] = new[] { HugX, HugY };
                if (Rect && Base?.ContainsKey("sprite") == true && !Fields.ContainsKey("sprite"))
                {
                    var sprite = Rect.GetComponent<Image>().sprite;
                    if (sprite)
                    {
                        Report["retainedSprite"] = SpriteKey(sprite);
                        Report["warning"] = "The handoff omitted sprite. Clear it manually in Unity for an untinted solid fill.";
                    }
                }
            }

            public void Apply(RectTransform root)
            {
                if (Write.Count == 0) return;
                if (!Rect)
                {
                    var parent = Parent == null ? root : Parent.Rect;
                    var go = new GameObject(Name, typeof(RectTransform)) { layer = parent.gameObject.layer };
                    try
                    {
                        Rect = (RectTransform)go.transform;
                        Rect.SetParent(parent, false);
                        Rect.anchorMin = Rect.anchorMax = Rect.pivot = TopLeft;
                        if (Kind == "text")
                        {
                            var text = go.AddComponent<Text>();
                            text.font = Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf");
                            text.alignment = TextAnchor.MiddleCenter;
                            text.raycastTarget = false;
                            text.supportRichText = false;
                        }
                        if (Kind == "image" || Kind == "button")
                        {
                            var image = go.AddComponent<Image>();
                            image.raycastTarget = Kind == "button";
                            if (Kind == "button") go.AddComponent<Button>().targetGraphic = image;
                        }
                        SetFields(false);
                        Undo.RegisterCreatedObjectUndo(go, "Create design layer");
                        Report["instanceId"] = ToolRegistry.GetObjectId(go);
                    }
                    catch
                    {
                        UnityEngine.Object.DestroyImmediate(go);
                        throw;
                    }
                }
                else SetFields(true);
            }

            void SetFields(bool undo)
            {
                SetLayout(undo);
                if (!Controlled && Write.Keys.Any(f => f.StartsWith("anchor", StringComparison.Ordinal) || f == "x" || f == "y" || f == "width" || f == "height"))
                {
                    if (undo) Undo.RecordObject(Rect, "Move design layer");
                    Rect.anchorMin = new Vector2((float)expected["anchorLeft"], (float)expected["anchorBottom"]);
                    Rect.anchorMax = new Vector2((float)expected["anchorRight"], (float)expected["anchorTop"]);
                    if (Write.ContainsKey("x") || Write.ContainsKey("y"))
                        Rect.anchoredPosition = new Vector2((float)expected["x"], -(float)expected["y"]);
                    if (Write.ContainsKey("width") || Write.ContainsKey("height"))
                        Rect.sizeDelta = new Vector2(HugX ? Rect.sizeDelta.x : (float)expected["width"], HugY ? Rect.sizeDelta.y : (float)expected["height"]);
                    if (undo) PrefabUtility.RecordPrefabInstancePropertyModifications(Rect);
                }
                if (Write.ContainsKey("sprite") || Write.ContainsKey("color") || Write.ContainsKey("text") || Write.ContainsKey("fontSize"))
                {
                    var graphic = Rect.GetComponent<Graphic>();
                    if (undo) Undo.RecordObject(graphic, "Style design layer");
                    if (Write.ContainsKey("sprite")) ((Image)graphic).sprite = Asset;
                    if (Write.TryGetValue("color", out var hex) && ColorUtility.TryParseHtmlString((string)hex, out var color))
                        graphic.color = color;
                    if (Write.TryGetValue("text", out var value)) ((Text)graphic).text = (string)value;
                    if (Write.TryGetValue("fontSize", out var size)) ((Text)graphic).fontSize = (int)size;
                    if (undo) PrefabUtility.RecordPrefabInstancePropertyModifications(graphic);
                }
            }

            public void Verify(RectTransform root)
            {
                var current = Read();
                if (Locate(root) != Rect || current.Count != expected.Count || expected.Any(pair =>
                    !current.TryGetValue(pair.Key, out var value) || MiniJSON.Serialize(value) != MiniJSON.Serialize(pair.Value)))
                    throw new InvalidOperationException($"Could not verify '{Key}' after applying.");
            }
        }
#endif
    }
}
#endif
