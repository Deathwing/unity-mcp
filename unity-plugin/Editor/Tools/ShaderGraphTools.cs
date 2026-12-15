// ShaderGraphTools — manage_shader_graph: create Shader Graph assets from the
// package's own creation path (GraphData.AddContexts / InitializeOutputs /
// FileUtilities.WriteShaderGraphToDisk via reflection — exactly what the
// Assets > Create > Shader Graph menu items run, minus the rename UI and the
// "open on creation?" prompt), inspect graphs (exposed properties, keywords,
// targets, sub-graph dependencies, compile messages), create materials from
// them, and change a property's default by editing that one field of the
// graph JSON (ShaderGraphFile), validated by reimport. shader_info inspects
// ANY shader and works without Shader Graph. Node-graph authoring uses the
// installed package's GraphData model. Shader Graph is optional: com.unity.shadergraph is bound by
// reflection (UNITY_MCP_HAS_SHADERGRAPH only gates the advertised install
// state), so a project without it compiles and answers NOT_SUPPORTED.

#if UNITY_EDITOR

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;

using UnityEditor;
using UnityEditor.Rendering;

using UnityEngine;
using UnityEngine.Rendering;

namespace UnityMCP
{
    internal static partial class ShaderGraphTools
    {
        private const string InstallHint = "Shader Graph ships with URP/HDRP: manage_packages {action:'add', packageId:'com.unity.render-pipelines.universal'} (or com.unity.shadergraph on its own).";
        private const string ArrayOrObject = "{\"type\":[\"array\",\"object\",\"number\",\"string\",\"boolean\",\"null\"]}";

        public static readonly string[] Templates = { "unlit", "lit", "sprite_unlit", "fullscreen", "blank" };

        [MCPTool("manage_shader_graph",
            Description = "Inspect shaders, edit Shader Graph nodes and edges, and render compiled graph previews. Close graph windows before edits. Use get_graph for IDs, dryRun to preview, and overwrite plus confirm for replacements. File writes are outside Undo.",
            Details = "Shader Graph assets (com.unity.shadergraph, optional; shader_info works without it). Actions: create / create_subgraph, info (exposed properties, keywords, targets, the generated shader's errors), create_material, " +
                          "set_property_default (rewrites one default in the graph JSON; not undoable), shader_info (ANY shader: properties, passes, keywords, errors, SRP Batcher compatibility), list_node_types, get_graph (node IDs, slots, edges, sha256), " +
                          "edit_graph (ordered operations validated by Shader Graph itself; errors restore the file). Close the graph in the Shader Graph window first or its next save overwrites the change. dryRun writes nothing; overwriting needs overwrite + confirm." + "\n\n" +
                "create {path, template: unlit|lit|sprite_unlit|fullscreen|blank, pipeline: auto|urp|builtin}: writes a new .shadergraph through the package's own creation code, optional properties adds exposed blackboard properties; wire them with PropertyNode configuration in edit_graph. create_subgraph {path,outputs?} creates a reusable .shadersubgraph with typed output ports. " +
                          "info {asset}: exposed properties (display + reference name, type, default, float mode/range, HDR), keywords (type, definition, scope, entries), active targets/sub-targets (unavailable ones flagged), sub-graph/HLSL dependencies, the generated shader's errors/warnings. " +
                          "create_material {asset (graph or any shader name/path), path (.mat), properties {referenceName: value}, assignTo?}: material asset with property values (floats, [r,g,b,a]/'#hex' colors, vectors, texture paths) and optional assignment to a renderer (one Ctrl+Z step for the assignment). " +
                          "set_property_default {asset, property (display or reference name), value} (or properties {name: value}): rewrites ONLY that property's default in the graph JSON (Float/Vector2-4/Color/Boolean/Texture2D), reimports and verifies the generated shader's default; close the graph in the Shader Graph window first or its next save overwrites the change. Not undoable; dryRun previews. " +
                          "shader_info {shader (name, asset path or material)}: ANY shader — properties, subshaders/passes (LightMode), keywords, errors/warnings (ShaderUtil.GetShaderMessages), SRP Batcher compatibility. " +
                          "list_node_types {filter?}: installed concrete node types. get_graph {asset}: persistent node IDs, typed input/output slots, values, edges and sha256. " +
                          "edit_graph {asset (.shadergraph/.shadersubgraph), operations, expectedSha256?}: add_property {id?,property:{name,type,reference?,default?}}, add_node {id,type,configuration?}, configure_node {node,configuration}, set_slot {node,slot,value}, connect/disconnect {from:{node,slot},to:{node,slot}}, remove_node {node}. PropertyNode configuration:{property:id|reference|name}; SubGraphNode:{asset:subgraphPath}; CustomFunctionNode:{sourceType:String|File,functionName,functionBody?|functionSource?,slots:[{id,name,type:Vector1|Vector2|Vector3|Vector4|Boolean|Matrix2|Matrix3|Matrix4|Texture2D|SamplerState,direction:Input|Output,default?}]}. Function name has no precision suffix; File HLSL defines Name_float/Name_half. Nodes/properties select inspected IDs or earlier aliases. Additional operations: add/update/remove_keyword (Boolean/Enum, 2-8 entries), update/remove_property, move_node, configure_target (supported surface/blend/cull/depth/shadow settings), apply_preset (opaque/transparent/pulse). KeywordNode configuration:{keyword:id|reference|name}. Numeric values must be finite; inputs cannot be removed while referenced. Native GraphData validation and import; errors restore the file. Close graph windows first. dryRun writes nothing. operations: configure_target {settings}, apply_preset {preset:opaque|transparent|pulse,id?}; keyword fields: name,reference,type:Boolean|Enum,definition,scope,value,entries:[{name,reference}]; removals need the operation's confirm:true; use inspected IDs or earlier aliases.",
            Destructive = true,
            Tags = new[] { "materials/shaders" })]
        [MCPParam("action", Required = true, EnumValues = new[] { "create", "create_subgraph", "info", "create_material", "set_property_default", "shader_info", "list_node_types", "get_graph", "edit_graph", "render_preview" }, Description = "Action to perform")]
        [MCPParam("surface", EnumValues = new[] { "sphere", "quad", "cube" }, Description = "render_preview geometry; default sphere. properties optionally overrides temporary material values.")]
        [MCPParam("size", Type = "integer", Description = "render_preview square PNG edge length (64–512, default 256).")]
        [MCPParam("filter", Description = "list_node_types: case-insensitive type-name substring.")]
        [MCPParam("operations", Type = "array", ItemType = "object", Description = "edit_graph (max 200, in order): add/update/remove_property, add/update/remove_keyword, add_node, configure_node, move_node, set_slot, connect, disconnect, splice_edge {from,to,node,inputSlot,outputSlot}, remove_node, configure_target, apply_preset. A removal needs the operation's confirm:true.")]
        [MCPParam("expectedSha256", Description = "edit_graph: optional get_graph sha256; rejects stale edits.")]
        [MCPParam("outputs", Type = "array", ItemType = "object", Description = "create_subgraph: [{type:Vector1|Vector2|Vector3|Vector4|Boolean,name?}]; default one Vector1 output. Wire its input with edit_graph.")]
        [MCPParam("path", Description = "create: NEW .shadergraph path; create_material: NEW .mat path (authoring-root confined; bare paths relative to it).")]
        [MCPParam("template", EnumValues = new[] { "unlit", "lit", "sprite_unlit", "fullscreen", "blank" }, Description = "create: graph template (default lit). sprite_unlit/fullscreen need URP; blank has no target.")]
        [MCPParam("pipeline", EnumValues = new[] { "auto", "urp", "builtin" }, Description = "create: target pipeline (auto = URP when installed, else Built-in).")]
        [MCPParam("asset", Description = "info/set_property_default: .shadergraph asset (path or guid). create_material: the graph, a shader asset path, or a shader name ('Universal Render Pipeline/Lit').")]
        [MCPParam("shader", Description = "shader_info: shader name, shader/.shadergraph asset path or guid, or a material path.")]
        [MCPParam("property", Description = "set_property_default: property display name or reference name ('_BaseColor').")]
        [MCPParam("value", JsonSchema = ArrayOrObject, Description = "set_property_default: new default — number, bool, [x,y,z,w], [r,g,b,a] / '#RRGGBB', texture asset path (null clears).")]
        [MCPParam("properties", JsonSchema = "{\"type\":[\"object\",\"array\"]}", Description = "create: exposed blackboard properties [{name, type: float|color|vector2|vector3|vector4|boolean|texture2d, default, reference?, range:[min,max] (float slider), hdr?}]. create_material: {referenceName: value}. set_property_default: {property: value} for several at once.")]
        [MCPParam("assignTo", JsonSchema = ReflectionTools.TargetSchema, Description = "create_material: GameObject/Renderer handle whose renderer gets the new material (slot 0).")]
        [MCPParam("overwrite", Type = "boolean", Description = "create/create_material: replace an existing asset (requires confirm:true).")]
        [MCPParam("confirm", Type = "boolean", Description = "Required with overwrite:true.")]
        [MCPParam("dryRun", Type = "boolean", Description = "create/create_material/set_property_default/edit_graph: validate and preview without writing.")]
        internal static object ManageShaderGraph(Dictionary<string, object> args)
        {
            var action = ToolRegistry.GetString(args, "action");
            if (action == "render_preview") return RenderGraphPreview(args);
            if (action == "list_node_types" || action == "get_graph" || action == "edit_graph" || action == "create_subgraph") return AuthorGraph(action, args);
            if (action == "shader_info") return ShaderInfoAction(args);
            if (action != "create" && action != "info" && action != "create_material" && action != "set_property_default")
                return ToolError.InvalidArgs($"Unknown action: {action}");
            if (action == "create_material")
                return CreateMaterial(args);
            if (!SG.Available)
                return ToolError.NotSupported("Shader Graph (com.unity.shadergraph) is not installed in this project. shader_info still works for any shader.", InstallHint);
            switch (action)
            {
                case "create": return Create(args);
                case "info": return Info(args);
                default: return SetPropertyDefault(args);
            }
        }

        // ── Reflection bindings (lazy; reset by domain reload) ────────

        private static class SG
        {
            private static bool s_Resolved;
            private static Type s_GraphData, s_Target, s_BlockFieldDescriptor, s_CategoryData, s_FileUtilities;

            public static bool Available
            {
                get
                {
                    Resolve();
                    return s_GraphData != null && s_Target != null && s_FileUtilities != null && s_BlockFieldDescriptor != null;
                }
            }

            public static Type Find(string fullName)
            {
                foreach (var asm in ToolRegistry.LoadedAssemblies())
                {
                    Type t = null;
                    try { t = asm.GetType(fullName, false); } catch { }
                    if (t != null) return t;
                }
                return null;
            }

            private static void Resolve()
            {
                if (s_Resolved) return;
                s_Resolved = true;
                s_GraphData = Find("UnityEditor.ShaderGraph.GraphData");
                s_Target = Find("UnityEditor.ShaderGraph.Target");
                s_BlockFieldDescriptor = Find("UnityEditor.ShaderGraph.BlockFieldDescriptor");
                s_CategoryData = Find("UnityEditor.ShaderGraph.CategoryData");
                s_FileUtilities = Find("UnityEditor.ShaderGraph.FileUtilities");
            }

            private const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;

            /// <summary>The method <paramref name="name"/> with <paramref name="paramCount"/> parameters (-1 = any); throws a readable error when missing.</summary>
            private static MethodInfo Method(Type t, string name, int paramCount)
            {
                var m = t.GetMethods(Any).FirstOrDefault(x => x.Name == name && (paramCount < 0 || x.GetParameters().Length == paramCount));
                if (m == null) throw new MissingMethodException(t.FullName, name);
                return m;
            }

            public static object Block(string context, string name)
            {
                var t = Find("UnityEditor.ShaderGraph.BlockFields+" + context);
                var f = t?.GetField(name, Any);
                return f?.GetValue(null);
            }

            /// <summary>New Target of <paramref name="targetType"/> with <paramref name="subTargetType"/> active (as the URP/Built-in menu items do).</summary>
            public static object MakeTarget(Type targetType, Type subTargetType, out string error)
            {
                error = null;
                var target = Activator.CreateInstance(targetType, true);
                var set = targetType.GetMethod("TrySetActiveSubTarget", Any, null, new[] { typeof(Type) }, null);
                if (set == null) { error = $"{targetType.Name}.TrySetActiveSubTarget not found."; return null; }
                if (!(bool)set.Invoke(target, new object[] { subTargetType })) { error = $"{targetType.Name} rejected sub-target {subTargetType.Name}."; return null; }
                return target;
            }

            /// <summary>The body of Shader Graph's NewGraphAction.Action (without the selection/open prompt).</summary>
            public static readonly string[] PropertyKinds = { "float", "color", "vector2", "vector3", "vector4", "boolean", "texture2d" };

            /// <summary>
            /// A new blackboard property (UnityEditor.ShaderGraph.Internal.*ShaderProperty, public
            /// types) from a {name, type, default, reference?, range?, hdr?} spec.
            /// </summary>
            public static object MakeProperty(Dictionary<string, object> spec, out string error)
            {
                error = null;
                var name = spec.TryGetValue("name", out var n) ? n?.ToString() : null;
                var kind = (spec.TryGetValue("type", out var t) ? t?.ToString() : "float")?.ToLowerInvariant();
                if (string.IsNullOrWhiteSpace(name)) { error = "property name is required"; return null; }
                if (kind == "texture") kind = "texture2d";
                if (kind == "bool") kind = "boolean";
                if (!PropertyKinds.Contains(kind)) { error = $"type must be one of {string.Join(", ", PropertyKinds)}"; return null; }
                var typeName = kind == "float" ? "Vector1" : kind == "texture2d" ? "Texture2D" : char.ToUpperInvariant(kind[0]) + kind.Substring(1);
                var type = Find("UnityEditor.ShaderGraph.Internal." + typeName + "ShaderProperty");
                if (type == null) { error = $"{typeName}ShaderProperty is not available in this Shader Graph version"; return null; }
                var prop = Activator.CreateInstance(type, true);
                type.GetProperty("displayName", Any)?.SetValue(prop, name.Trim());
                spec.TryGetValue("default", out var def);
                var valueProp = type.GetProperty("value", Any);
                switch (kind)
                {
                    case "float":
                        if (def != null)
                        {
                            if (!SerializedEdit.TryDouble(def, out var f) || double.IsNaN(f) || double.IsInfinity(f) || float.IsInfinity((float)f)) { error = "default must be a number"; return null; }
                            valueProp.SetValue(prop, (float)f);
                        }
                        if (spec.TryGetValue("range", out var rr) && rr != null)
                        {
                            if (!SerializedEdit.TryFloats(rr, new[] { "x", "y" }, new[] { 0f, 1f }, out var r, out var rerr)) { error = "range " + rerr; return null; }
                            if (r.Any(x=>float.IsNaN(x)||float.IsInfinity(x)) || r[0]>=r[1]) { error="range must be finite and increasing"; return null; }
                            var floatType = Find("UnityEditor.ShaderGraph.Internal.FloatType");
                            type.GetProperty("floatType", Any)?.SetValue(prop, Enum.Parse(floatType, "Slider"));
                            type.GetProperty("rangeValues", Any)?.SetValue(prop, new Vector2(r[0], r[1]));
                        }
                        break;
                    case "boolean":
                        if (def != null)
                        {
                            if (!SerializedEdit.TryBool(def, out var b)) { error = "default must be true/false"; return null; }
                            valueProp.SetValue(prop, b);
                        }
                        break;
                    case "color":
                        {
                            if (def != null)
                            {
                                if (!SerializedEdit.TryColor(def, Color.white, out var c, out var cerr)) { error = "default " + cerr; return null; }
                                if(new[]{c.r,c.g,c.b,c.a}.Any(x=>float.IsNaN(x)||float.IsInfinity(x))) { error="Color defaults must be finite.";return null; }
                                valueProp.SetValue(prop, c);
                            }
                            if (spec.TryGetValue("hdr", out var hdr) && SerializedEdit.TryBool(hdr, out var isHdr) && isHdr)
                            {
                                var colorMode = Find("UnityEditor.ShaderGraph.Internal.ColorMode");
                                type.GetProperty("colorMode", Any)?.SetValue(prop, Enum.Parse(colorMode, "HDR"));
                            }
                            break;
                        }
                    case "vector2":
                    case "vector3":
                    case "vector4":
                        if (def != null)
                        {
                            var count = kind[6] - '0';
                            if (!SerializedEdit.TryFloats(def, new[] { "x", "y", "z", "w" }.Take(count).ToArray(), new float[count], out var v, out var verr)) { error = "default " + verr; return null; }
                            if(v.Any(x=>float.IsNaN(x)||float.IsInfinity(x))) {error="Vector defaults must be finite.";return null;}
                            var v4 = new Vector4(v[0], count > 1 ? v[1] : 0, count > 2 ? v[2] : 0, count > 3 ? v[3] : 0);
                            valueProp.SetValue(prop, v4);
                        }
                        break;
                    case "texture2d":
                        if (def != null)
                        {
                            var path = ResolveAssetPath(def.ToString());
                            var tex = path != null ? AssetDatabase.LoadAssetAtPath<Texture2D>(path) : null;
                            if (tex == null) { error = $"default '{def}' is not a Texture2D asset"; return null; }
                            var holder = valueProp.GetValue(prop);
                            holder?.GetType().GetProperty("texture", Any)?.SetValue(holder, tex);
                        }
                        break;
                }
                if (spec.TryGetValue("reference", out var reference) && reference is string rs && rs.Length > 0)
                {
                    var field = Find("UnityEditor.ShaderGraph.Internal.ShaderInput")?.GetField("m_OverrideReferenceName", Any);
                    field?.SetValue(prop, rs);
                }
                return prop;
            }

            public static void WriteNewGraph(string assetPath, object[] targets, object[] blocks, List<object> properties = null)
            {
                Resolve();
                var graph = Activator.CreateInstance(s_GraphData, true);
                Method(s_GraphData, "AddContexts", 0).Invoke(graph, null);
                Array targetArray = null, blockArray = null;
                if (targets != null)
                {
                    targetArray = Array.CreateInstance(s_Target, targets.Length);
                    for (var i = 0; i < targets.Length; i++) targetArray.SetValue(targets[i], i);
                }
                if (blocks != null)
                {
                    blockArray = Array.CreateInstance(s_BlockFieldDescriptor, blocks.Length);
                    for (var i = 0; i < blocks.Length; i++) blockArray.SetValue(blocks[i], i);
                }
                Method(s_GraphData, "InitializeOutputs", 2).Invoke(graph, new object[] { targetArray, blockArray });
                System.Collections.IList children = null;
                if (properties != null && properties.Count > 0)
                {
                    var shaderInput = Find("UnityEditor.ShaderGraph.Internal.ShaderInput");
                    children = (System.Collections.IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(shaderInput));
                    var addInput = Method(s_GraphData, "AddGraphInput", 2);
                    foreach (var p in properties)
                    {
                        addInput.Invoke(graph, new[] { p, (object)(-1) });
                        children.Add(p);
                    }
                }
                var defaultCategory = s_CategoryData != null ? Method(s_CategoryData, "DefaultCategory", -1) : null;
                var addCategory = Method(s_GraphData, "AddCategory", 1);
                if (defaultCategory != null && addCategory != null)
                {
                    var ps = defaultCategory.GetParameters();
                    var callArgs = ps.Length == 0 ? null : new object[ps.Length];
                    if (callArgs != null) callArgs[0] = children;
                    var cat = defaultCategory.Invoke(null, callArgs);
                    addCategory.Invoke(graph, new[] { cat });
                }
                var pathProp = s_GraphData.GetProperty("path", Any);
                pathProp?.SetValue(graph, "Shader Graphs");
                var write = Method(s_FileUtilities, "WriteShaderGraphToDisk", 2);
                write.Invoke(null, new[] { assetPath, graph });
            }
        }

        // ── create ────────────────────────────────────────────────────

        private static readonly string[] VertexBlocks = { "Position", "Normal", "Tangent" };

        private static object Create(Dictionary<string, object> args)
        {
            var template = ToolRegistry.GetString(args, "template", "lit");
            if (!Templates.Contains(template)) return ToolError.InvalidArgs($"template must be one of {string.Join(", ", Templates)}.");
            var pipeline = ToolRegistry.GetString(args, "pipeline", "auto");
            var urpTarget = SG.Find("UnityEditor.Rendering.Universal.ShaderGraph.UniversalTarget");
            var builtinTarget = SG.Find("UnityEditor.Rendering.BuiltIn.ShaderGraph.BuiltInTarget");
            if (pipeline == "auto") pipeline = urpTarget != null ? "urp" : "builtin";
            if (pipeline == "urp" && urpTarget == null)
                return ToolError.NotSupported("The URP Shader Graph target is not available (com.unity.render-pipelines.universal is not installed).", "Use pipeline:'builtin', or install URP.");

            if (!AuthoringAssets.TryResolveNewAssetPath(ToolRegistry.GetString(args, "path"), ".shadergraph", "path", out var assetPath, out var pathError))
                return pathError;
            var exists = AuthoringAssets.Exists(assetPath);
            if (exists && !ToolRegistry.GetBool(args, "overwrite"))
                return AuthoringAssets.ExistsError(assetPath, "path", "materials using it keep working when the GUID is kept");

            object[] targets = null;
            object[] blocks = null;
            string targetName = null, subTargetName = null;
            if (template != "blank")
            {
                Type targetType, subType;
                string[] fragment;
                string ns = pipeline == "urp" ? "UnityEditor.Rendering.Universal.ShaderGraph." : "UnityEditor.Rendering.BuiltIn.ShaderGraph.";
                targetType = pipeline == "urp" ? urpTarget : builtinTarget;
                string subName;
                switch (template)
                {
                    case "unlit": subName = pipeline == "urp" ? "UniversalUnlitSubTarget" : "BuiltInUnlitSubTarget"; fragment = new[] { "BaseColor" }; break;
                    case "lit": subName = pipeline == "urp" ? "UniversalLitSubTarget" : "BuiltInLitSubTarget"; fragment = new[] { "BaseColor", "NormalTS", "Metallic", "Smoothness", "Emission", "Occlusion" }; break;
                    case "sprite_unlit": subName = "UniversalSpriteUnlitSubTarget"; fragment = new[] { "BaseColor", "Alpha" }; break;
                    default: subName = "UniversalFullscreenSubTarget"; fragment = new[] { "BaseColor", "Alpha" }; break;
                }
                if (pipeline == "builtin" && (template == "sprite_unlit" || template == "fullscreen"))
                    return ToolError.NotSupported($"Template '{template}' needs URP (the Built-in target has no {template.Replace("_", " ")} sub-target).", "Use pipeline:'urp' with URP installed, or template unlit/lit.");
                subType = SG.Find(ns + subName);
                if (targetType == null || subType == null)
                    return ToolError.NotSupported($"Shader Graph target {ns}{subName} is not available in this project.", InstallHint);
                var target = SG.MakeTarget(targetType, subType, out var targetError);
                if (target == null) return ToolError.Make(ToolErrorCodes.ToolError, targetError);
                targets = new[] { target };
                var blockList = new List<object>();
                if (template != "fullscreen")
                    foreach (var b in VertexBlocks) blockList.Add(SG.Block("VertexDescription", b));
                foreach (var b in fragment) blockList.Add(SG.Block("SurfaceDescription", b));
                if (blockList.Any(b => b == null))
                    return ToolError.Make(ToolErrorCodes.ToolError, "Shader Graph BlockFields were not found (unexpected package version).");
                blocks = blockList.ToArray();
                targetName = targetType.Name;
                subTargetName = subType.Name;
            }

            var properties = new List<object>();
            var propertyNames = new List<object>();
            if (args.TryGetValue("properties", out var rawProps) && rawProps != null)
            {
                if (!(rawProps is List<object> specs))
                    return ToolError.InvalidArgs("create: properties must be a list of {name, type, default, reference?, range?, hdr?}.");
                var problems = new List<object>();
                foreach (var specRaw in specs)
                {
                    if (!(specRaw is Dictionary<string, object> spec)) { problems.Add("each property must be an object {name, type, default}"); continue; }
                    var p = SG.MakeProperty(spec, out var perr);
                    if (p == null) problems.Add(new Dictionary<string, object> { { "property", spec.TryGetValue("name", out var pn) ? pn : null }, { "error", perr } });
                    else { properties.Add(p); propertyNames.Add(spec["name"]); }
                }
                if (problems.Count > 0)
                    return ToolError.Make(ToolErrorCodes.InvalidArgs, $"create: nothing was written — {problems.Count} property problem(s).", $"Property types: {string.Join(", ", SG.PropertyKinds)}.", false,
                        new Dictionary<string, object> { { "propertyProblems", problems } });
            }

            var gate = MutationGate.Check(args, "create", $"create {template} Shader Graph '{assetPath}' ({(template == "blank" ? "no target" : targetName + "/" + subTargetName)})" + (properties.Count > 0 ? $" with {properties.Count} exposed propert{(properties.Count == 1 ? "y" : "ies")}" : "") + (exists ? " REPLACING the existing file" : ""), exists);
            if (gate != null) return gate;
            if (!AuthoringAssets.EnsureParentFolders(assetPath, out var folderError))
                return ToolError.Make(ToolErrorCodes.ToolError, folderError);
            try
            {
                SG.WriteNewGraph(assetPath, targets, blocks, properties);
            }
            catch (TargetInvocationException ex)
            {
                return ToolError.Make(ToolErrorCodes.ToolError, $"Shader Graph refused to create the graph: {ex.InnerException?.Message ?? ex.Message}");
            }
            catch (MissingMethodException ex)
            {
                return ToolError.NotSupported($"This Shader Graph version does not expose the expected creation API ({ex.Message}).", "Create the graph via Assets > Create > Shader Graph, then use info / create_material / set_property_default.");
            }
            AssetDatabase.ImportAsset(assetPath, ImportAssetOptions.ForceUpdate | ImportAssetOptions.ForceSynchronousImport);
            var shader = AssetDatabase.LoadAssetAtPath<Shader>(assetPath);
            var messages = shader != null ? Messages(shader) : new List<object>();
            var hasErrors = shader == null || ShaderUtil.ShaderHasError(shader);
            var result = new Dictionary<string, object>
            {
                { "created", assetPath },
                { "template", template },
                { "pipeline", template == "blank" ? null : pipeline },
                { "target", targetName },
                { "subTarget", subTargetName },
                { "guid", AssetDatabase.AssetPathToGUID(assetPath) },
                { "shader", shader != null ? shader.name : null },
                { "importedAsShader", shader != null },
                { "hasErrors", hasErrors },
                { "messages", messages },
                { "properties", propertyNames },
                { "overwritten", exists }
            };
            if (template == "blank") result["note"] = "A blank graph has no active target: add one in the Graph Inspector before it renders anything.";
            if (shader != null) result["object"] = ObjectRefResolver.Describe(shader);
            return result;
        }

        // ── info ──────────────────────────────────────────────────────

        private static bool LoadGraph(Dictionary<string, object> args, out string assetPath, out SgGraph graph, out Dictionary<string, object> error, bool forWrite = false, bool allowSubGraph = false)
        {
            graph = null;
            error = null;
            var handle = ToolRegistry.GetString(args, "asset");
            assetPath = ResolveAssetPath(handle);
            if (string.IsNullOrEmpty(handle)) { error = ToolError.InvalidArgs("asset is required (.shadergraph path or guid)."); return false; }
            if (forWrite)
            {
                // The graph file is rewritten: it must be a project file inside Assets/ (or an
                // embedded package) — never an absolute / '..' path outside the project.
                if (!ProjectPathResolver.TryResolveExistingFileForWrite(assetPath, out _, out var projectPath, out var notFound, out var why))
                {
                    error = notFound ? ToolError.NotFound($"Asset '{handle}'") : ToolError.Make(ToolErrorCodes.PathOutsideRoot, $"asset: {why}", "Pass the graph's 'Assets/…' path or its guid.", false);
                    return false;
                }
                assetPath = projectPath;
            }
            if (assetPath == null || !File.Exists(assetPath)) { error = ToolError.NotFound($"Asset '{handle}'"); return false; }
            if (!assetPath.EndsWith(".shadergraph", StringComparison.OrdinalIgnoreCase) && !(allowSubGraph && assetPath.EndsWith(".shadersubgraph", StringComparison.OrdinalIgnoreCase)))
            {
                error = ToolError.InvalidArgs($"'{assetPath}' is not a .shadergraph" + (assetPath.EndsWith(".shadersubgraph", StringComparison.OrdinalIgnoreCase) ? " (sub graphs are not supported here)." : ".") ,
                    null, "For any other shader use shader_info.");
                return false;
            }
            graph = ShaderGraphFile.Parse(File.ReadAllText(assetPath), out var parseError);
            if (graph == null) { error = ToolError.Make(ToolErrorCodes.ToolError, $"Could not read '{assetPath}': {parseError}"); return false; }
            return true;
        }

        private static string ResolveAssetPath(string handle)
        {
            if (string.IsNullOrWhiteSpace(handle)) return null;
            var h = handle.Trim();
            var byGuid = AssetDatabase.GUIDToAssetPath(h);
            if (!string.IsNullOrEmpty(byGuid)) return byGuid;
            return h.Replace('\\', '/');
        }

        private static object Info(Dictionary<string, object> args)
        {
            if (!LoadGraph(args, out var assetPath, out var graph, out var error)) return error;
            var root = graph.Root.Data;
            var properties = graph.RootList("m_Properties").Select(p => (object)PropertyInfo(p)).ToList();
            var keywords = graph.RootList("m_Keywords").Select(k => (object)KeywordInfo(k)).ToList();
            var dropdowns = graph.RootList("m_Dropdowns").Select(d => (object)new Dictionary<string, object> { { "name", ShaderGraphFile.DisplayName(d) }, { "referenceName", ShaderGraphFile.ReferenceName(d) } }).ToList();
            var targets = new List<object>();
            foreach (var t in graph.RootList("m_ActiveTargets"))
            {
                var entry = new Dictionary<string, object> { { "target", t.ShortType }, { "available", SG.Find(t.Type) != null } };
                if (t.Data.TryGetValue("m_ActiveSubTarget", out var sub) && SgGraph.Ref(sub) is string sid && graph.ById.TryGetValue(sid, out var so))
                {
                    entry["subTarget"] = so.ShortType;
                    entry["subTargetAvailable"] = SG.Find(so.Type) != null;
                }
                foreach (var k in new[] { "m_SurfaceType", "m_AlphaClip", "m_RenderFace", "m_CastShadows", "m_ReceiveShadows", "m_AllowMaterialOverride" })
                    if (t.Data.TryGetValue(k, out var v)) entry[k.Substring(2, 1).ToLowerInvariant() + k.Substring(3)] = v;
                targets.Add(entry);
            }
            var deps = AssetDatabase.GetDependencies(assetPath, false).Where(d => d != assetPath).ToList();
            var shader = AssetDatabase.LoadAssetAtPath<Shader>(assetPath);
            var result = new Dictionary<string, object>
            {
                { "asset", assetPath },
                { "guid", AssetDatabase.AssetPathToGUID(assetPath) },
                { "shaderName", shader != null ? shader.name : null },
                { "graphPath", root.TryGetValue("m_Path", out var gp) ? gp : null },
                { "properties", properties },
                { "keywords", keywords },
                { "dropdowns", dropdowns },
                { "targets", targets },
                { "subGraphs", deps.Where(d => d.EndsWith(".shadersubgraph", StringComparison.OrdinalIgnoreCase)).Cast<object>().ToList() },
                { "includes", deps.Where(d => d.EndsWith(".hlsl", StringComparison.OrdinalIgnoreCase) || d.EndsWith(".cginc", StringComparison.OrdinalIgnoreCase)).Cast<object>().ToList() },
                { "otherDependencies", deps.Where(d => !d.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) && !d.EndsWith(".shadersubgraph", StringComparison.OrdinalIgnoreCase) && !d.EndsWith(".hlsl", StringComparison.OrdinalIgnoreCase) && !d.EndsWith(".cginc", StringComparison.OrdinalIgnoreCase)).Cast<object>().ToList() },
                { "nodeCount", graph.Objects.Count(o => o.Data.ContainsKey("m_Slots") && o.Data.ContainsKey("m_DrawState")) },
                { "objectCount", graph.Objects.Count }
            };
            if (shader != null)
            {
                result["hasErrors"] = ShaderUtil.ShaderHasError(shader);
                result["hasWarnings"] = ShaderUtil.ShaderHasWarnings(shader);
                result["messages"] = Messages(shader);
                result["passCount"] = shader.passCount;
            }
            else result["warning"] = "The graph did not import as a Shader (see the Console / editor log).";
            return result;
        }

        private static Dictionary<string, object> PropertyInfo(SgObject p)
        {
            var d = p.Data;
            var kind = ShaderGraphFile.PropertyKind(p);
            var info = new Dictionary<string, object>
            {
                { "name", ShaderGraphFile.DisplayName(p) },
                { "referenceName", ShaderGraphFile.ReferenceName(p) },
                { "type", kind },
                { "exposed", !d.TryGetValue("m_GeneratePropertyBlock", out var gpb) || !(gpb is bool b) || b },
                { "hidden", d.TryGetValue("m_Hidden", out var h) && h is bool hb && hb }
            };
            d.TryGetValue("m_Value", out var value);
            switch (kind)
            {
                case "Texture2D":
                case "Texture2DArray":
                case "Texture3D":
                case "Cubemap":
                    {
                        var guid = ShaderGraphFile.TextureGuid(value);
                        info["default"] = guid != null ? (AssetDatabase.GUIDToAssetPath(guid) is string tp && tp.Length > 0 ? tp : "guid:" + guid) : null;
                        if (d.TryGetValue("m_DefaultType", out var dt)) info["defaultType"] = dt;
                        break;
                    }
                default:
                    info["default"] = value;
                    break;
            }
            if (kind == "Float" && d.TryGetValue("m_FloatType", out var ft) && SerializedEdit.TryLong(ft, out var fti))
            {
                info["floatMode"] = fti >= 0 && fti < ShaderGraphFile.FloatModes.Length ? ShaderGraphFile.FloatModes[fti] : fti.ToString();
                if (fti == 1 && d.TryGetValue("m_RangeValues", out var rv)) info["range"] = rv;
            }
            if (kind == "Color" && d.TryGetValue("m_ColorMode", out var cm)) info["hdr"] = SerializedEdit.TryLong(cm, out var cmi) && cmi == 1;
            return info;
        }

        private static Dictionary<string, object> KeywordInfo(SgObject k)
        {
            var d = k.Data;
            long type = 0, def = 0, scope = 0;
            if (d.TryGetValue("m_KeywordType", out var t)) SerializedEdit.TryLong(t, out type);
            if (d.TryGetValue("m_KeywordDefinition", out var df)) SerializedEdit.TryLong(df, out def);
            if (d.TryGetValue("m_KeywordScope", out var sc)) SerializedEdit.TryLong(sc, out scope);
            var info = new Dictionary<string, object>
            {
                { "name", ShaderGraphFile.DisplayName(k) },
                { "referenceName", ShaderGraphFile.ReferenceName(k) },
                { "type", type == 1 ? "Enum" : "Boolean" },
                { "definition", def >= 0 && def < ShaderGraphFile.KeywordDefinitions.Length ? ShaderGraphFile.KeywordDefinitions[def] : def.ToString() },
                { "scope", scope == 1 ? "Global" : "Local" },
                { "default", d.TryGetValue("m_Value", out var v) ? v : null }
            };
            if (type == 1 && d.TryGetValue("m_Entries", out var e) && e is List<object> entries)
                info["entries"] = entries.OfType<Dictionary<string, object>>().Select(x => (object)new Dictionary<string, object>
                {
                    { "id", x.TryGetValue("id", out var id) ? id : null },
                    { "displayName", x.TryGetValue("displayName", out var dn) ? dn : null },
                    { "referenceName", x.TryGetValue("referenceName", out var rn) ? rn : null }
                }).ToList();
            return info;
        }

        // ── set_property_default ──────────────────────────────────────

        private static object SetPropertyDefault(Dictionary<string, object> args)
        {
            if (!LoadGraph(args, out var assetPath, out var graph, out var error, forWrite: true)) return error;
            var edits = new Dictionary<string, object>();
            if (args.TryGetValue("properties", out var props) && props is Dictionary<string, object> pd)
                foreach (var kv in pd) edits[kv.Key] = kv.Value;
            var single = ToolRegistry.GetString(args, "property");
            if (!string.IsNullOrEmpty(single))
            {
                if (!args.ContainsKey("value")) return ToolError.InvalidArgs("value is required with property (null clears a texture).");
                edits[single] = args["value"];
            }
            if (edits.Count == 0) return ToolError.InvalidArgs("Pass property + value, or properties {name: value}.");

            var graphProps = graph.RootList("m_Properties");
            var text = graph.Text;
            var changes = new List<object>();
            var problems = new List<object>();
            var plan = new List<(SgObject prop, string json, object after)>();
            foreach (var kv in edits)
            {
                var prop = graphProps.FirstOrDefault(p => string.Equals(ShaderGraphFile.ReferenceName(p), kv.Key, StringComparison.Ordinal))
                    ?? graphProps.FirstOrDefault(p => string.Equals(ShaderGraphFile.DisplayName(p), kv.Key, StringComparison.Ordinal))
                    ?? graphProps.FirstOrDefault(p => string.Equals(ShaderGraphFile.ReferenceName(p), kv.Key, StringComparison.OrdinalIgnoreCase) || string.Equals(ShaderGraphFile.DisplayName(p), kv.Key, StringComparison.OrdinalIgnoreCase));
                if (prop == null)
                {
                    var names = graphProps.SelectMany(p => new[] { ShaderGraphFile.DisplayName(p), ShaderGraphFile.ReferenceName(p) }).ToList();
                    var s = StringSuggest.Closest(kv.Key, names);
                    problems.Add(new Dictionary<string, object> { { "property", kv.Key }, { "error", "no such property" + (s != null ? $"; did you mean '{s}'?" : "") }, { "available", graphProps.Select(p => (object)ShaderGraphFile.ReferenceName(p)).ToList() } });
                    continue;
                }
                if (!BuildValueJson(prop, kv.Value, out var json, out var after, out var why))
                {
                    problems.Add(new Dictionary<string, object> { { "property", kv.Key }, { "type", ShaderGraphFile.PropertyKind(prop) }, { "error", why } });
                    continue;
                }
                plan.Add((prop, json, after));
                prop.Data.TryGetValue("m_Value", out var before);
                changes.Add(new Dictionary<string, object>
                {
                    { "property", ShaderGraphFile.DisplayName(prop) },
                    { "referenceName", ShaderGraphFile.ReferenceName(prop) },
                    { "type", ShaderGraphFile.PropertyKind(prop) },
                    { "before", PropertyInfo(prop)["default"] },
                    { "after", after }
                });
            }
            if (problems.Count > 0)
                return ToolError.Make(ToolErrorCodes.InvalidArgs, $"set_property_default: nothing was changed — {problems.Count} problem(s).", "Fix the listed properties (names/types: manage_shader_graph info) and retry.", false,
                    new Dictionary<string, object> { { "propertyProblems", problems } });

            if (MutationGate.IsDryRun(args))
                return new Dictionary<string, object> { { "dryRun", true }, { "asset", assetPath }, { "changes", changes }, { "note", "Nothing was changed. Re-run without dryRun to apply." } };

            // Apply back to front so earlier offsets stay valid.
            foreach (var step in plan.OrderByDescending(x => x.prop.Start))
            {
                text = ShaderGraphFile.ReplaceField(text, step.prop, "m_Value", step.json);
                if (text == null) return ToolError.Make(ToolErrorCodes.ToolError, $"Property '{ShaderGraphFile.DisplayName(step.prop)}' has no m_Value field (unexpected graph format); nothing was written.");
            }
            var reparsed = ShaderGraphFile.Parse(text, out var reparseError);
            if (reparsed == null) return ToolError.Make(ToolErrorCodes.ToolError, "The edited graph did not parse back; nothing was written: " + reparseError);

            // Temp file + replace: a crash or full disk mid-write never leaves a truncated graph.
            if (!AuthoringAssets.TryWriteTextAtomic(assetPath, text, out var writeError))
                return ToolError.Make(ToolErrorCodes.ToolError, $"Could not write '{assetPath}': {writeError}; the original file is unchanged.");
            AssetDatabase.ImportAsset(assetPath, ImportAssetOptions.ForceUpdate | ImportAssetOptions.ForceSynchronousImport);

            // Verify: the generated shader's material default matches.
            var shader = AssetDatabase.LoadAssetAtPath<Shader>(assetPath);
            var verified = shader != null;
            if (shader != null)
            {
                var probe = new Material(shader);
                try
                {
                    foreach (Dictionary<string, object> c in changes)
                    {
                        var refName = (string)c["referenceName"];
                        var ok = VerifyDefault(probe, refName, (string)c["type"], c["after"], out var actual);
                        c["verified"] = ok;
                        if (actual != null) c["shaderDefault"] = actual;
                        verified &= ok;
                    }
                }
                finally { UnityEngine.Object.DestroyImmediate(probe); }
            }
            return new Dictionary<string, object>
            {
                { "asset", assetPath },
                { "changes", changes },
                { "verified", verified },
                { "hasErrors", shader == null || ShaderUtil.ShaderHasError(shader) },
                { "messages", shader != null ? Messages(shader) : new List<object>() }
            };
        }

        /// <summary>Serialize <paramref name="value"/> as the m_Value JSON of property <paramref name="prop"/>.</summary>
        internal static bool BuildValueJson(SgObject prop, object value, out string json, out object after, out string error)
        {
            json = null; after = null; error = null;
            var kind = ShaderGraphFile.PropertyKind(prop);
            prop.Data.TryGetValue("m_Value", out var current);
            switch (kind)
            {
                case "Float":
                    {
                        if (!SerializedEdit.TryDouble(value, out var f)) { error = "expects a number"; return false; }
                        if (prop.Data.TryGetValue("m_FloatType", out var ft) && SerializedEdit.TryLong(ft, out var fti) && fti == 2) f = Math.Round(f);
                        json = ShaderGraphFile.Num(f);
                        after = f;
                        return true;
                    }
                case "Boolean":
                    {
                        if (!SerializedEdit.TryBool(value, out var b)) { error = "expects true/false"; return false; }
                        json = b ? "true" : "false";
                        after = b;
                        return true;
                    }
                case "Vector2":
                case "Vector3":
                case "Vector4":
                    {
                        var keys = new[] { "x", "y", "z", "w" };
                        var cur = keys.Select(k => current is Dictionary<string, object> cd && cd.TryGetValue(k, out var cv) && SerializedEdit.TryDouble(cv, out var dv) ? (float)dv : 0f).ToArray();
                        var n = kind[6] - '0';
                        if (!SerializedEdit.TryFloats(value, keys.Take(n).ToArray(), cur.Take(n).ToArray(), out var f, out var ferr)) { error = ferr; return false; }
                        for (var i = 0; i < n; i++) cur[i] = f[i];
                        json = ShaderGraphFile.Obj(("x", cur[0]), ("y", cur[1]), ("z", cur[2]), ("w", cur[3]));
                        after = cur.Take(n).Select(x => (object)(double)x).ToList();
                        return true;
                    }
                case "Color":
                    {
                        var c0 = current is Dictionary<string, object> cd
                            ? new Color(G(cd, "r"), G(cd, "g"), G(cd, "b"), cd.ContainsKey("a") ? G(cd, "a") : 1f)
                            : Color.white;
                        if (!SerializedEdit.TryColor(value, c0, out var c, out var cerr)) { error = cerr; return false; }
                        json = ShaderGraphFile.Obj(("r", c.r), ("g", c.g), ("b", c.b), ("a", c.a));
                        after = new List<object> { (double)c.r, (double)c.g, (double)c.b, (double)c.a };
                        return true;
                    }
                case "Texture2D":
                    {
                        if (value == null || (value is string es && es.Length == 0))
                        {
                            json = ShaderGraphFile.TextureValue(null, 0);
                            return true;
                        }
                        var path = ResolveAssetPath(value.ToString());
                        var tex = path != null ? AssetDatabase.LoadAssetAtPath<Texture2D>(path) : null;
                        if (tex == null) { error = $"'{value}' is not a Texture2D asset"; return false; }
                        if (!AssetDatabase.TryGetGUIDAndLocalFileIdentifier(tex, out string guid, out long fileId)) { error = "could not read the texture's guid"; return false; }
                        json = ShaderGraphFile.TextureValue(guid, fileId);
                        after = path;
                        return true;
                    }
                default:
                    error = $"setting the default of a {kind} property is not supported (Float, Vector2-4, Color, Boolean, Texture2D are)";
                    return false;
            }
        }

        private static float G(Dictionary<string, object> d, string k) => d.TryGetValue(k, out var v) && SerializedEdit.TryDouble(v, out var f) ? (float)f : 0f;

        private static bool VerifyDefault(Material m, string refName, string kind, object expected, out object actual)
        {
            actual = null;
            if (!m.HasProperty(refName)) return false;
            switch (kind)
            {
                case "Float":
                    {
                        var v = m.GetFloat(refName);
                        actual = v;
                        return Math.Abs(v - Convert.ToDouble(expected)) < 1e-4;
                    }
                case "Boolean":
                    {
                        var v = m.GetFloat(refName);
                        actual = v != 0f;
                        return (v != 0f) == (bool)expected;
                    }
                case "Vector2":
                case "Vector3":
                case "Vector4":
                    {
                        var v = m.GetVector(refName);
                        var e = ((List<object>)expected).Select(Convert.ToDouble).ToList();
                        actual = new List<object> { v.x, v.y, v.z, v.w }.Take(e.Count).ToList();
                        for (var i = 0; i < e.Count; i++) if (Math.Abs(v[i] - e[i]) > 1e-4) return false;
                        return true;
                    }
                case "Color":
                    {
                        // Shader Graph writes the color default as authored; compare in both spaces (HDR/linear handling differs by mode).
                        var c = m.GetColor(refName);
                        actual = new List<object> { c.r, c.g, c.b, c.a };
                        var e = ((List<object>)expected).Select(Convert.ToDouble).ToList();
                        bool Near(Color x) => Math.Abs(x.r - e[0]) < 2e-3 && Math.Abs(x.g - e[1]) < 2e-3 && Math.Abs(x.b - e[2]) < 2e-3 && Math.Abs(x.a - e[3]) < 2e-3;
                        return Near(c) || Near(c.gamma) || Near(c.linear);
                    }
                case "Texture2D":
                    {
                        var t = m.GetTexture(refName);
                        actual = t != null ? AssetDatabase.GetAssetPath(t) : null;
                        return expected == null ? t == null || string.IsNullOrEmpty(AssetDatabase.GetAssetPath(t)) : string.Equals(actual as string, expected as string, StringComparison.Ordinal);
                    }
            }
            return false;
        }

        // ── create_material ───────────────────────────────────────────

        private static Shader ResolveShader(string handle, out string source)
        {
            source = null;
            if (string.IsNullOrWhiteSpace(handle)) return null;
            var path = ResolveAssetPath(handle);
            if (path != null && (path.StartsWith("Assets/", StringComparison.Ordinal) || path.StartsWith("Packages/", StringComparison.Ordinal)))
            {
                var s = AssetDatabase.LoadAssetAtPath<Shader>(path);
                if (s != null) { source = path; return s; }
                var mat = AssetDatabase.LoadAssetAtPath<Material>(path);
                if (mat != null && mat.shader != null) { source = path + " (material)"; return mat.shader; }
            }
            var byName = Shader.Find(handle.Trim());
            if (byName != null) { source = "Shader.Find"; return byName; }
            return null;
        }

        private static object CreateMaterial(Dictionary<string, object> args)
        {
            var handle = ToolRegistry.GetString(args, "asset");
            if (string.IsNullOrEmpty(handle)) handle = ToolRegistry.GetString(args, "shader");
            var shader = ResolveShader(handle, out var source);
            if (shader == null)
                return ToolError.NotFound($"Shader '{handle}'", null, "Pass a .shadergraph/.shader asset path or guid, or a shader name (e.g. 'Universal Render Pipeline/Lit').");
            if (!AuthoringAssets.TryResolveNewAssetPath(ToolRegistry.GetString(args, "path"), ".mat", "path", out var matPath, out var pathError))
                return pathError;
            var exists = AuthoringAssets.Exists(matPath);
            if (exists && !ToolRegistry.GetBool(args, "overwrite"))
                return AuthoringAssets.ExistsError(matPath, "path", "references to the material keep working (same GUID)");

            Renderer renderer = null;
            if (args.TryGetValue("assignTo", out var at) && at != null)
            {
                if (!ObjectRefResolver.TryResolve(new Dictionary<string, object> { { "target", at } }, out var obj, out var notFound)) return notFound;
                renderer = obj as Renderer ?? (obj as GameObject)?.GetComponent<Renderer>() ?? (obj as Component)?.GetComponent<Renderer>();
                if (renderer == null) return ToolError.InvalidArgs($"assignTo '{obj.name}' has no Renderer.");
            }

            var material = new Material(shader) { name = Path.GetFileNameWithoutExtension(matPath) };
            var keep = false;
            try
            {
                var changes = new List<object>();
                var problems = new List<object>();
                if (args.TryGetValue("properties", out var raw) && raw is Dictionary<string, object> props)
                    foreach (var kv in props)
                    {
                        if (TrySetMaterialProperty(material, kv.Key, kv.Value, out var after, out var why))
                            changes.Add(new Dictionary<string, object> { { "property", kv.Key }, { "value", after } });
                        else problems.Add(why);
                    }
                if (problems.Count > 0)
                    return ToolError.Make(ToolErrorCodes.InvalidArgs, $"create_material: nothing was created — {problems.Count} property problem(s).", "Use shader_info for the shader's property names and types.", false,
                        new Dictionary<string, object> { { "propertyProblems", problems } });

                var gate = MutationGate.Check(args, "create_material",
                    $"create material '{matPath}' with shader '{shader.name}'" + (changes.Count > 0 ? $" and {changes.Count} property value(s)" : "") + (renderer != null ? $", assigned to '{renderer.name}'" : "") + (exists ? " REPLACING the existing material" : ""),
                    exists, () => new Dictionary<string, object> { { "changes", changes } });
                if (gate != null) return gate;
                if (!AuthoringAssets.EnsureParentFolders(matPath, out var folderError))
                    return ToolError.Make(ToolErrorCodes.ToolError, folderError);

                Material asset;
                var existing = exists ? AssetDatabase.LoadAssetAtPath<Material>(matPath) : null;
                if (existing != null)
                {
                    existing.shader = shader;
                    EditorUtility.CopySerialized(material, existing);
                    existing.name = material.name;
                    EditorUtility.SetDirty(existing);
                    AssetDatabase.SaveAssetIfDirty(existing);
                    asset = existing;
                }
                else
                {
                    if (exists) AssetDatabase.DeleteAsset(matPath);
                    AssetDatabase.CreateAsset(material, matPath);
                    AssetDatabase.SaveAssetIfDirty(material);
                    keep = true;
                    asset = material;
                }
                if (renderer != null)
                {
                    using (new AuthoringUndoScope($"MCP assign {asset.name}"))
                    {
                        Undo.RecordObject(renderer, $"MCP assign {asset.name}");
                        var mats = renderer.sharedMaterials;
                        if (mats.Length == 0) mats = new Material[1];
                        mats[0] = asset;
                        renderer.sharedMaterials = mats;
                    }
                }
                return new Dictionary<string, object>
                {
                    { "created", matPath },
                    { "shader", shader.name },
                    { "shaderSource", source },
                    { "changes", changes },
                    { "assignedTo", renderer != null ? ObjectRefResolver.Describe(renderer.gameObject) : null },
                    { "overwritten", exists },
                    { "object", ObjectRefResolver.Describe(asset) }
                };
            }
            finally
            {
                if (!keep) UnityEngine.Object.DestroyImmediate(material);
            }
        }

        /// <summary>Set one material property by its shader type (reusing SerializedEdit's value coercion).</summary>
        internal static bool TrySetMaterialProperty(Material m, string name, object value, out object after, out Dictionary<string, object> problem)
        {
            after = null;
            problem = null;
            var shader = m.shader;
            var idx = shader.FindPropertyIndex(name);
            if (idx < 0)
            {
                var names = Enumerable.Range(0, shader.GetPropertyCount()).Select(i => shader.GetPropertyName(i)).ToList();
                var s = StringSuggest.Closest(name, names);
                problem = new Dictionary<string, object> { { "property", name }, { "error", "not a property of " + shader.name + (s != null ? $"; did you mean '{s}'?" : "") } };
                return false;
            }
            string error = null;
            switch (shader.GetPropertyType(idx))
            {
                case ShaderPropertyType.Float:
                case ShaderPropertyType.Range:
                    if (SerializedEdit.TryDouble(value, out var f) || (SerializedEdit.TryBool(value, out var fb) && (f = fb ? 1 : 0) >= 0))
                    {
                        m.SetFloat(name, (float)f);
                        after = m.GetFloat(name);
                        return true;
                    }
                    error = "expects a number";
                    break;
                case ShaderPropertyType.Int:
                    if (SerializedEdit.TryLong(value, out var l)) { m.SetInteger(name, (int)l); after = m.GetInteger(name); return true; }
                    error = "expects an integer";
                    break;
                case ShaderPropertyType.Color:
                    if (SerializedEdit.TryColor(value, m.GetColor(name), out var c, out error))
                    {
                        m.SetColor(name, c);
                        var cc = m.GetColor(name);
                        after = new List<object> { cc.r, cc.g, cc.b, cc.a };
                        return true;
                    }
                    break;
                case ShaderPropertyType.Vector:
                    {
                        var v = m.GetVector(name);
                        if (SerializedEdit.TryFloats(value, new[] { "x", "y", "z", "w" }, new[] { v.x, v.y, v.z, v.w }, out var vf, out error))
                        {
                            m.SetVector(name, new Vector4(vf[0], vf[1], vf[2], vf[3]));
                            after = vf.Select(x => (object)x).ToList();
                            return true;
                        }
                        break;
                    }
                case ShaderPropertyType.Texture:
                    {
                        if (value == null) { m.SetTexture(name, null); return true; }
                        var p = ResolveAssetPath(value.ToString());
                        var t = p != null ? AssetDatabase.LoadAssetAtPath<Texture>(p) : null;
                        if (t != null) { m.SetTexture(name, t); after = p; return true; }
                        error = $"'{value}' is not a texture asset";
                        break;
                    }
            }
            problem = new Dictionary<string, object> { { "property", name }, { "type", shader.GetPropertyType(idx).ToString() }, { "error", error } };
            return false;
        }

        // ── shader_info ───────────────────────────────────────────────

        private static object ShaderInfoAction(Dictionary<string, object> args)
        {
            var handle = ToolRegistry.GetString(args, "shader");
            if (string.IsNullOrEmpty(handle)) handle = ToolRegistry.GetString(args, "asset");
            if (string.IsNullOrEmpty(handle)) return ToolError.InvalidArgs("shader is required (name, asset path/guid, or a material path).");
            var shader = ResolveShader(handle, out var source);
            if (shader == null)
            {
                var all = ShaderUtil.GetAllShaderInfo().Select(i => i.name).ToList();
                var s = StringSuggest.Closest(handle, all, 6);
                return ToolError.NotFound($"Shader '{handle}'", null, s != null ? $"Did you mean '{s}'?" : "Pass a shader name, a shader/.shadergraph asset path, or a material path.");
            }
            return ShaderInfo(shader, source);
        }

        internal static Dictionary<string, object> ShaderInfo(Shader shader, string source = null)
        {
            var props = new List<object>();
            for (var i = 0; i < shader.GetPropertyCount(); i++)
            {
                var type = shader.GetPropertyType(i);
                var p = new Dictionary<string, object>
                {
                    { "name", shader.GetPropertyName(i) },
                    { "description", shader.GetPropertyDescription(i) },
                    { "type", type.ToString() },
                    { "flags", shader.GetPropertyFlags(i).ToString() }
                };
                switch (type)
                {
                    case ShaderPropertyType.Float: p["default"] = shader.GetPropertyDefaultFloatValue(i); break;
                    case ShaderPropertyType.Range:
                        p["default"] = shader.GetPropertyDefaultFloatValue(i);
                        var r = shader.GetPropertyRangeLimits(i);
                        p["range"] = new List<object> { r.x, r.y };
                        break;
                    case ShaderPropertyType.Int: p["default"] = shader.GetPropertyDefaultIntValue(i); break;
                    case ShaderPropertyType.Color:
                    case ShaderPropertyType.Vector:
                        var v = shader.GetPropertyDefaultVectorValue(i);
                        p["default"] = new List<object> { v.x, v.y, v.z, v.w };
                        break;
                    case ShaderPropertyType.Texture:
                        p["default"] = shader.GetPropertyTextureDefaultName(i);
                        p["dimension"] = shader.GetPropertyTextureDimension(i).ToString();
                        break;
                }
                var attrs = shader.GetPropertyAttributes(i);
                if (attrs != null && attrs.Length > 0) p["attributes"] = attrs.Cast<object>().ToList();
                props.Add(p);
            }

            var subshaders = new List<object>();
            var subCount = shader.subshaderCount;
            for (var s = 0; s < subCount; s++)
            {
                var passes = new List<object>();
                var data = ShaderUtil.GetShaderData(shader);
                var sub = data != null && s < data.SubshaderCount ? data.GetSubshader(s) : null;
                var passCount = shader.GetPassCountInSubshader(s);
                for (var pi = 0; pi < passCount; pi++)
                {
                    var pass = sub != null && pi < sub.PassCount ? sub.GetPass(pi) : null;
                    var lightMode = pass != null ? pass.FindTagValue(new ShaderTagId("LightMode")).name : null;
                    passes.Add(new Dictionary<string, object> { { "index", pi }, { "name", pass?.Name }, { "lightMode", string.IsNullOrEmpty(lightMode) ? null : lightMode } });
                }
                var tags = new Dictionary<string, object>();
                foreach (var tag in new[] { "RenderPipeline", "RenderType", "Queue", "UniversalMaterialType", "ShaderGraphShader", "ShaderGraphTargetId" })
                {
                    var tv = shader.FindSubshaderTagValue(s, new ShaderTagId(tag)).name;
                    if (!string.IsNullOrEmpty(tv)) tags[tag] = tv;
                }
                var entry = new Dictionary<string, object> { { "index", s }, { "tags", tags }, { "passes", passes } };
                var srp = SrpBatcher(shader, s);
                if (srp != null) entry["srpBatcher"] = srp;
                subshaders.Add(entry);
            }

            // Material-overridable (local) keywords first; URP shaders carry hundreds of global ones.
            var allKeywords = shader.keywordSpace.keywords.OrderByDescending(k => k.isOverridable).ThenBy(k => k.name, StringComparer.Ordinal).ToList();
            var keywords = allKeywords.Take(150).Select(k => (object)new Dictionary<string, object>
            {
                { "name", k.name }, { "type", k.type.ToString() }, { "overridable", k.isOverridable }
            }).ToList();

            var assetPath = AssetDatabase.GetAssetPath(shader);
            var result = new Dictionary<string, object>
            {
                { "name", shader.name },
                { "assetPath", string.IsNullOrEmpty(assetPath) ? null : assetPath },
                { "source", source },
                { "isShaderGraph", assetPath != null && assetPath.EndsWith(".shadergraph", StringComparison.OrdinalIgnoreCase) },
                { "isSupported", shader.isSupported },
                { "renderQueue", shader.renderQueue },
                { "passCount", shader.passCount },
                { "subshaderCount", subCount },
                { "hasErrors", ShaderUtil.ShaderHasError(shader) },
                { "hasWarnings", ShaderUtil.ShaderHasWarnings(shader) },
                { "messages", Messages(shader) },
                { "properties", props },
                { "keywordCount", allKeywords.Count },
                { "keywords", keywords },
                { "subshaders", subshaders },
                { "activePipeline", GraphicsSettings.currentRenderPipeline != null ? GraphicsSettings.currentRenderPipeline.GetType().Name : "Built-in" }
            };
            return result;
        }

        internal static List<object> Messages(Shader shader)
        {
            var list = new List<object>();
            ShaderMessage[] msgs;
            try { msgs = ShaderUtil.GetShaderMessages(shader); }
            catch { return list; }
            foreach (var m in msgs.Take(50))
                list.Add(new Dictionary<string, object>
                {
                    { "severity", m.severity.ToString() },
                    { "message", m.message },
                    { "details", string.IsNullOrEmpty(m.messageDetails) ? null : (m.messageDetails.Length > 500 ? m.messageDetails.Substring(0, 500) + "…" : m.messageDetails) },
                    { "file", string.IsNullOrEmpty(m.file) ? null : m.file },
                    { "line", m.line },
                    { "platform", m.platform.ToString() }
                });
            return list;
        }

        /// <summary>SRP Batcher compatibility via the internal ShaderUtil API (null when unavailable).</summary>
        private static Dictionary<string, object> SrpBatcher(Shader shader, int subShader)
        {
            try
            {
                const BindingFlags F = BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;
                var code = typeof(ShaderUtil).GetMethod("GetSRPBatcherCompatibilityCode", F, null, new[] { typeof(Shader), typeof(int) }, null);
                if (code == null) return null;
                var c = (int)code.Invoke(null, new object[] { shader, subShader });
                var d = new Dictionary<string, object> { { "compatible", c == 0 } };
                if (c != 0)
                {
                    var reason = typeof(ShaderUtil).GetMethod("GetSRPBatcherCompatibilityIssueReason", F, null, new[] { typeof(Shader), typeof(int), typeof(int) }, null);
                    if (reason != null) d["reason"] = reason.Invoke(null, new object[] { shader, subShader, c }) as string;
                    d["code"] = c;
                }
                return d;
            }
            catch
            {
                return null;
            }
        }
    }
}

#endif
