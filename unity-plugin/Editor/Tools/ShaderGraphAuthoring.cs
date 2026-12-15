#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;
using A = UnityMCP.GraphAuthoringApi;

namespace UnityMCP
{
    internal static partial class ShaderGraphTools
    {
        private static Type NodeBase => SG.Find("UnityEditor.ShaderGraph.AbstractMaterialNode");
        private static Type SlotBase => SG.Find("UnityEditor.ShaderGraph.MaterialSlot");
        private static List<Type> NodeTypes() => NodeBase.Assembly.GetTypes().Where(t => !t.IsAbstract && !t.ContainsGenericParameters && NodeBase.IsAssignableFrom(t) && t.GetConstructor(A.Flags & ~System.Reflection.BindingFlags.Static, null, Type.EmptyTypes, null) != null && t.Name != "BlockNode").OrderBy(t => t.FullName).ToList();
        private static List<object> Nodes(object graph)
        {
            var method = graph.GetType().GetMethods(A.Flags).Single(m => m.Name == "GetNodes" && m.IsGenericMethod);
            return A.Items(method.MakeGenericMethod(NodeBase).Invoke(graph, null));
        }
        private static List<object> Slots(object node)
        {
            var list = Activator.CreateInstance(typeof(List<>).MakeGenericType(SlotBase));
            node.GetType().GetMethods(A.Flags).Single(m => m.Name == "GetSlots" && m.IsGenericMethod).MakeGenericMethod(SlotBase).Invoke(node, new[] { list });
            return A.Items(list);
        }
        private static string NodeId(object node) => (string)A.Get(node, "objectId");
        private static object SlotRef(object graph, Dictionary<string, object> spec, Dictionary<string, object> aliases, bool output)
        {
            var node = SelectNode(graph, A.Str(spec, "node"), aliases);
            A.Require(spec.ContainsKey("slot"), "slot ID is required.");
            var id = (int)A.ConvertValue(spec["slot"], typeof(int));
            var slot = Slots(node).SingleOrDefault(s => (int)A.Get(s, "id") == id);
            A.Require(slot != null, "Slot not found: " + id);
            A.Require((bool)A.Get(slot, "isOutputSlot") == output, output ? "from must select an output slot." : "to must select an input slot.");
            return A.Call(node, "GetSlotReference", id);
        }
        private static object SelectNode(object graph, string id, Dictionary<string, object> aliases)
        {
            if (aliases.TryGetValue(id, out var node)) return node;
            node = Nodes(graph).SingleOrDefault(n => NodeId(n) == id);
            A.Require(node != null, "Node not found: " + id + ". Use get_graph IDs or add_node aliases."); return node;
        }
        private static object DescribeGraph(object graph, string path, string text)
        {
            return new Dictionary<string, object>
            {
                { "asset", path }, { "sha256", A.Hash(text) },
                { "isSubGraph", A.Get(graph, "isSubGraph") },
                { "properties", A.Items(A.Get(graph, "properties")).Select(p => (object)new Dictionary<string, object> { { "id", A.Get(p, "objectId") }, { "name", A.Get(p, "displayName") }, { "reference", A.Get(p, "referenceName") }, { "type", p.GetType().Name }, { "default", PropertyValue(p) } }).ToList() },
                { "keywords", A.Items(A.Get(graph, "keywords")).Select(DescribeKeyword).ToList() },
                { "targets", A.Items(A.Get(graph, "activeTargets")).Select(DescribeTarget).ToList() },
                { "nodes", Nodes(graph).Select(n => (object)new Dictionary<string, object>
                {
                    { "id", NodeId(n) }, { "type", n.GetType().FullName }, { "name", A.Get(n, "name") },
                    { "configuration", NodeConfiguration(n) },
                    { "layout", DescribeLayout(n) },
                    { "slots", Slots(n).Select(s => (object)new Dictionary<string, object>
                    {
                        { "id", A.Get(s, "id") }, { "name", A.Get(s, "displayName") }, { "direction", A.Get(s, "slotType").ToString() },
                        { "type", A.Get(s, "valueType").ToString() }, { "value", SlotValue(s) }
                    }).ToList() }
                }).ToList() },
                { "edges", A.Items(A.Get(graph, "edges")).Select(e => (object)new Dictionary<string, object> { { "from", DescribeSlotRef(A.Get(e, "outputSlot")) }, { "to", DescribeSlotRef(A.Get(e, "inputSlot")) } }).ToList() }
            };
        }
        private static object SlotValue(object slot) { try { return A.JsonValue(A.Get(slot, "value")); } catch (MissingMemberException) { return null; } }
        private static object PropertyValue(object p) { try { var value=A.Get(p,"value");if(p.GetType().Name=="Texture2DShaderProperty")return A.JsonValue(A.Get(value,"texture"));return A.JsonValue(value); } catch (MissingMemberException) { return null; } }
        private static object NodeConfiguration(object node)
        {
            if (node.GetType().Name == "PropertyNode") {var p=A.Get(node,"property");return new Dictionary<string,object>{{"property",p==null?null:A.Get(p,"objectId")}};}
            if (node.GetType().Name == "KeywordNode") {var k=A.Get(node,"keyword");return new Dictionary<string,object>{{"keyword",k==null?null:A.Get(k,"objectId")}};}
            if (node.GetType().Name == "SubGraphNode") return new Dictionary<string, object> { { "asset", AssetDatabase.GUIDToAssetPath((string)A.Get(node, "subGraphGuid")) } };
            if (node.GetType().Name == "CustomFunctionNode") return new Dictionary<string, object> { { "sourceType", A.Get(node, "sourceType").ToString() }, { "functionName", A.Get(node, "functionName") }, { "functionBody", A.Get(node, "functionBody") }, { "functionSource", A.Get(node, "functionSource") } };
            return null;
        }
        private static object DescribeSlotRef(object slot) => new Dictionary<string, object> { { "node", NodeId(A.Get(slot, "node")) }, { "slot", A.Get(slot, "slotId") } };
        private static object AuthorGraph(string action, Dictionary<string, object> args)
        {
            if (!SG.Available) return ToolError.NotSupported("Shader Graph is not installed.", InstallHint);
            try
            {
                if (action == "create_subgraph") return CreateSubGraph(args);
                if (action == "list_node_types")
                {
                    var filter = A.Str(args, "filter");
                    return new Dictionary<string, object> { { "types", NodeTypes().Where(t => t.FullName.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0).Select(t => t.FullName).ToList() } };
                }
                if (!LoadGraph(args, out var path, out _, out var error, action == "edit_graph", true)) return error;
                var original = File.ReadAllText(path);
                var graph = Activator.CreateInstance(SG.Find("UnityEditor.ShaderGraph.GraphData"), true);
                A.Set(graph, "assetGuid", AssetDatabase.AssetPathToGUID(path));
                A.Set(graph, "isSubGraph", path.EndsWith(".shadersubgraph", StringComparison.OrdinalIgnoreCase));
                var multi = SG.Find("UnityEditor.ShaderGraph.Serialization.MultiJson");
                var deserialize = multi.GetMethods(A.Flags).Single(m => m.Name == "Deserialize" && m.IsGenericMethod);
                deserialize.MakeGenericMethod(graph.GetType()).Invoke(null, new object[] { graph, original, null, false });
                if (action == "get_graph") return DescribeGraph(graph, path, original);
                A.CheckHash(args, original);
                // Never compete with the graph editor's unsaved in-memory document.
                var windows = Resources.FindObjectsOfTypeAll<EditorWindow>();
                A.Require(!windows.Any(w => w.GetType().FullName == "UnityEditor.ShaderGraph.Drawing.MaterialGraphEditWindow" && WindowEditsAsset(w, path)), "Close this asset's Shader Graph window before edit_graph.");
                var aliases = new Dictionary<string, object>();
                var propertyAliases = new Dictionary<string, object>();
                var created = new Dictionary<string, object>();
                foreach (var raw in A.Operations(args))
                {
                    var op = A.Obj(raw); var kind = A.Str(op, "op");
                    if (kind == "add_node")
                    {
                        var name = A.Str(op, "type"); var type = NodeTypes().SingleOrDefault(t => t.FullName == name || t.Name == name);
                        A.Require(type != null, "Unknown constructible node type: " + name + ". Use list_node_types.");
                        var id = A.Str(op, "id"); A.Require(id.Length > 0 && !aliases.ContainsKey(id) && !Nodes(graph).Any(n => NodeId(n) == id), "add_node needs a unique nonempty id alias.");
                        var node = Activator.CreateInstance(type, true); A.Call(graph, "AddNode", node);
                        aliases.Add(id, node); created.Add(id, NodeId(node));
                        if (op.TryGetValue("configuration", out var config)) ConfigureNode(graph, node, A.Obj(config), propertyAliases);
                    }
                    else if (kind == "add_property")
                    {
                        var spec = op.TryGetValue("property", out var propertySpec) ? A.Obj(propertySpec) : op;
                        var prop = SG.MakeProperty(spec, out var why); A.Require(prop != null, why);
                        var properties = A.Items(A.Get(graph, "properties"));
                        A.Require(!properties.Any(p => (string)A.Get(p, "displayName") == (string)A.Get(prop, "displayName") || (string)A.Get(p, "referenceName") == (string)A.Get(prop, "referenceName")), "Property name/reference already exists.");
                        UniqueInput(graph,prop);
                        var id = A.Str(op, "id"); A.Require(id.Length == 0 || !propertyAliases.ContainsKey(id)&&!created.ContainsKey(id), "Property alias already exists.");
                        A.Call(graph, "AddGraphInput", prop, -1); if (id.Length > 0) { propertyAliases.Add(id, prop); created.Add(id, A.Get(prop, "objectId")); }
                    }
                    else if (kind == "configure_node") ConfigureNode(graph, SelectNode(graph, A.Str(op, "node"), aliases), op.TryGetValue("configuration", out var c) ? A.Obj(c) : op, propertyAliases);
                    else if (kind == "set_slot")
                    {
                        var reference = SlotRef(graph, op, aliases, false); var slot = A.Get(reference, "slot");
                        A.Require(op.ContainsKey("value"), "set_slot requires value."); A.Set(slot, "value", op["value"]);
                    }
                    else if (kind == "splice_edge")
                    {
                        A.Require(op.ContainsKey("from") && op.ContainsKey("to") && op.ContainsKey("inputSlot") && op.ContainsKey("outputSlot"),
                            "splice_edge requires the existing from/to edge, a middle node, inputSlot and outputSlot.");
                        var from = SlotRef(graph,A.Obj(op["from"]),aliases,true);
                        var to = SlotRef(graph,A.Obj(op["to"]),aliases,false);
                        var middle = SelectNode(graph,A.Str(op,"node"),aliases);
                        A.Require(!ReferenceEquals(middle,A.Get(from,"node")) && !ReferenceEquals(middle,A.Get(to,"node")),
                            "The inserted node must differ from both edge endpoints.");
                        var input = SlotRef(graph,new Dictionary<string,object>{{"node",NodeId(middle)},{"slot",op["inputSlot"]}},aliases,false);
                        var output = SlotRef(graph,new Dictionary<string,object>{{"node",NodeId(middle)},{"slot",op["outputSlot"]}},aliases,true);
                        var edges = A.Items(A.Get(graph,"edges"));
                        var edge = edges.SingleOrDefault(e => A.Get(e,"outputSlot").Equals(from) && A.Get(e,"inputSlot").Equals(to));
                        A.Require(edge != null && !edges.Any(e=>A.Get(e,"inputSlot").Equals(input)),"The specified edge must exist and the inserted input must be free.");
                        A.Require((bool)A.Call(A.Get(from,"slot"),"IsCompatibleWith",A.Get(input,"slot")) &&
                            (bool)A.Call(A.Get(output,"slot"),"IsCompatibleWith",A.Get(to,"slot")),"Incompatible splice slot types.");
                        A.Call(graph,"RemoveEdge",edge);
                        A.Require(A.Call(graph,"Connect",from,input) != null && A.Call(graph,"Connect",output,to) != null,
                            "Graph rejected the splice (cycle or invalid slots).");
                    }
                    else if (kind == "connect" || kind == "disconnect")
                    {
                        A.Require(op.ContainsKey("from") && op.ContainsKey("to"), "from and to are required.");
                        var from = SlotRef(graph, A.Obj(op["from"]), aliases, true); var to = SlotRef(graph, A.Obj(op["to"]), aliases, false);
                        if (kind == "connect")
                        {
                            A.Require((bool)A.Call(A.Get(from, "slot"), "IsCompatibleWith", A.Get(to, "slot")), "Incompatible slot types.");
                            A.Require(A.Call(graph, "Connect", from, to) != null, "Connection rejected (cycle or invalid slots).");
                        }
                        else
                        {
                            var edge = A.Items(A.Get(graph, "edges")).SingleOrDefault(e => A.Get(e, "outputSlot").Equals(from) && A.Get(e, "inputSlot").Equals(to));
                            A.Require(edge != null, "Edge not found."); A.Call(graph, "RemoveEdge", edge);
                        }
                    }
                    else if (kind == "remove_node")
                    {
                        var node = SelectNode(graph, A.Str(op, "node"), aliases);
                        A.Require(node.GetType().Name != "BlockNode" && node.GetType().Name != "SubGraphOutputNode", "Output nodes cannot be removed with remove_node.");
                        A.Call(graph, "RemoveNode", node); foreach (var key in aliases.Where(kv => ReferenceEquals(kv.Value, node)).Select(kv => kv.Key).ToList()) aliases.Remove(key);
                    }
                    else if (!ApplyExtendedGraphOperation(graph, op, aliases, propertyAliases, created)) throw new ArgumentException("Unknown graph operation: " + kind);
                }
                A.Call(graph, "ValidateGraph");
                A.Require(!Nodes(graph).Any(n => (bool)A.Get(n, "hasError")), "Graph validation reported node errors; nothing was written.");
                var serialized = (string)A.Call(multi, "Serialize", graph);
                var preview = (Dictionary<string, object>)DescribeGraph(graph, path, serialized); preview["created"] = created;
                if (ToolRegistry.GetBool(args, "dryRun")) { preview["dryRun"] = true; preview["sha256"] = A.Hash(original); return preview; }
                A.Require(File.ReadAllText(path) == original, "Graph changed while editing; retry from get_graph.");
                try
                {
                    A.Call(SG.Find("UnityEditor.ShaderGraph.FileUtilities"), "WriteShaderGraphToDisk", path, graph);
                    AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceSynchronousImport | ImportAssetOptions.ForceUpdate);
                    ValidateImportedGraph(path);
                }
                catch
                {
                    File.WriteAllText(path, original); AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceSynchronousImport | ImportAssetOptions.ForceUpdate); throw;
                }
                preview["sha256"] = A.Hash(File.ReadAllText(path)); preview["saved"] = true; preview["importValidated"] = true;
                preview["compiled"] = !path.EndsWith(".shadersubgraph", StringComparison.OrdinalIgnoreCase);
                if (!(bool)preview["compiled"]) preview["note"] = "Subgraph import validated; HLSL compilation is checked when used by a parent shader.";
                return preview;
            }
            catch (Exception ex)
            {
                while (ex is System.Reflection.TargetInvocationException && ex.InnerException != null) ex = ex.InnerException;
                return ToolError.InvalidArgs("Shader Graph authoring: " + ex.Message);
            }
        }
        private static void ValidateImportedGraph(string path)
        {
            if (path.EndsWith(".shadersubgraph", StringComparison.OrdinalIgnoreCase))
            {
                var asset = AssetDatabase.LoadAssetAtPath(path, SG.Find("UnityEditor.ShaderGraph.SubGraphAsset"));
                A.Require(asset != null && (bool)A.Get(asset, "isValid"), "Subgraph failed import validation.");
            }
            else { var shader = AssetDatabase.LoadAssetAtPath<Shader>(path); A.Require(shader != null && !ShaderUtil.ShaderHasError(shader), "Generated shader failed compilation."); }
        }
        private static object CreateSubGraph(Dictionary<string, object> args)
        {
            A.Require(AuthoringAssets.TryResolveNewAssetPath(A.Str(args, "path"), ".shadersubgraph", "path", out var path, out var error), error != null ? error["error"].ToString() : "Invalid path.");
            A.Require(!AuthoringAssets.Exists(path), "Asset already exists.");
            var graph = Activator.CreateInstance(SG.Find("UnityEditor.ShaderGraph.GraphData"), true); A.Set(graph, "isSubGraph", true);
            var output = Activator.CreateInstance(SG.Find("UnityEditor.ShaderGraph.SubGraphOutputNode"), true); A.Call(graph, "AddNode", output);
            A.Set(graph, "outputNode", output); A.Set(graph, "path", "Sub Graphs");
            var specs = args.TryGetValue("outputs", out var raw) ? raw as List<object> : new List<object> { new Dictionary<string, object> { { "type", "Vector1" } } };
            A.Require(specs != null && specs.Count > 0 && specs.Count <= 32, "outputs must contain 1–32 slots.");
            foreach (var item in specs)
            {
                var spec = A.Obj(item); var type = Enum.Parse(SG.Find("UnityEditor.ShaderGraph.ConcreteSlotValueType"), A.Str(spec, "type"), true);
                A.Require(new[] { "Vector1", "Vector2", "Vector3", "Vector4", "Boolean" }.Contains(type.ToString()), "Supported subgraph outputs: Vector1–4, Boolean.");
                var id = (int)A.Call(output, "AddSlot", type); if (spec.ContainsKey("name")) A.Set(Slots(output).Single(s => (int)A.Get(s, "id") == id), "displayName", Identifier(A.Str(spec, "name")));
            }
            A.Call(graph, "ValidateGraph"); A.Require(!Nodes(graph).Any(n => (bool)A.Get(n, "hasError")), "Subgraph validation failed.");
            var gate = MutationGate.Check(args, "create_subgraph", "create " + path, false); if (gate != null) return gate;
            if (!AuthoringAssets.EnsureParentFolders(path, out var why)) return ToolError.InvalidArgs(why);
            try
            {
                A.Call(SG.Find("UnityEditor.ShaderGraph.FileUtilities"), "WriteShaderGraphToDisk", path, graph);
                AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceSynchronousImport | ImportAssetOptions.ForceUpdate); ValidateImportedGraph(path);
            }
            catch { if (File.Exists(path)) AssetDatabase.DeleteAsset(path); throw; }
            return DescribeGraph(graph, path, File.ReadAllText(path));
        }
        private static string Identifier(string name)
        { A.Require(name.Length > 0 && (char.IsLetter(name[0]) || name[0] == '_') && name.All(ch => char.IsLetterOrDigit(ch) || ch == '_'), "Expected an identifier: " + name); return name; }
        private static void ConfigureNode(object graph, object node, Dictionary<string, object> config, Dictionary<string, object> properties)
        {
            if (node.GetType().Name == "PropertyNode")
            {
                var id = A.Str(config, "property");
                if (!properties.TryGetValue(id, out var property)) property = A.Items(A.Get(graph, "properties")).SingleOrDefault(p => (string)A.Get(p, "objectId") == id || (string)A.Get(p, "referenceName") == id || (string)A.Get(p, "displayName") == id);
                A.Require(property != null, "Property not found: " + id); A.Set(node, "property", property);
            }
            else if (node.GetType().Name == "KeywordNode") A.Set(node, "keyword", SelectInput(graph, "keywords", A.Str(config, "keyword"), properties));
            else if (node.GetType().Name == "SubGraphNode")
            {
                var path = ResolveAssetPath(A.Str(config, "asset")); A.Require(path != null && path.EndsWith(".shadersubgraph", StringComparison.OrdinalIgnoreCase), "asset must select a .shadersubgraph.");
                A.Require(!string.Equals(AssetDatabase.AssetPathToGUID(path), A.Get(graph, "assetGuid")?.ToString(), StringComparison.OrdinalIgnoreCase), "A subgraph cannot reference itself.");
                var asset = AssetDatabase.LoadAssetAtPath(path, SG.Find("UnityEditor.ShaderGraph.SubGraphAsset")); A.Require(asset != null && (bool)A.Get(asset, "isValid"), "Subgraph is missing or invalid."); A.Set(node, "asset", asset);
            }
            else if (node.GetType().Name == "CustomFunctionNode")
            {
                if (config.ContainsKey("functionName")) A.Set(node, "functionName", Identifier(A.Str(config, "functionName")));
                if (config.ContainsKey("sourceType")) A.Set(node, "sourceType", A.Str(config, "sourceType"));
                if (config.ContainsKey("functionBody")) A.Set(node, "functionBody", A.Str(config, "functionBody"));
                if (config.ContainsKey("functionSource"))
                {
                    var path = ResolveAssetPath(A.Str(config, "functionSource"));
                    A.Require(path != null && File.Exists(path) && new[] { ".hlsl", ".cginc", ".cg" }.Contains(Path.GetExtension(path).ToLowerInvariant()) && !string.IsNullOrEmpty(AssetDatabase.AssetPathToGUID(path)), "functionSource needs a project HLSL include asset.");
                    A.Set(node, "functionSource", AssetDatabase.AssetPathToGUID(path));
                }
                if (config.TryGetValue("slots", out var raw))
                {
                    var specs = raw as List<object>; A.Require(specs != null && specs.Count > 0 && specs.Count <= 64, "slots must contain 1–64 ports.");
                    var ids = new HashSet<int>(); var names = new HashSet<string>(); var prepared = new List<object>();
                    foreach (var item in specs)
                    {
                        var spec = A.Obj(item); A.Require(spec.ContainsKey("id"), "Slot id is required."); var id = (int)A.ConvertValue(spec["id"], typeof(int));
                        var name = Identifier(A.Str(spec, "name")); A.Require(id >= 0 && ids.Add(id) && names.Add(name), "Port IDs and names must be unique.");
                        var type = Enum.Parse(SG.Find("UnityEditor.ShaderGraph.SlotValueType"), A.Str(spec, "type"), true);
                        A.Require(new[] { "Vector1", "Vector2", "Vector3", "Vector4", "Boolean", "Matrix2", "Matrix3", "Matrix4", "Texture2D", "SamplerState" }.Contains(type.ToString()), "Unsupported Custom Function port type.");
                        var direction = Enum.Parse(SG.Find("UnityEditor.Graphing.SlotType"), A.Str(spec, "direction"), true);
                        A.Require(direction.ToString() == "Input" || direction.ToString() == "Output", "Port direction must be Input or Output.");
                        var slot = A.Call(SlotBase, "CreateMaterialSlot", type, id, name, name, direction, Vector4.zero);
                        if (spec.ContainsKey("default")) A.Set(slot, "value", spec["default"]); prepared.Add(slot);
                    }
                    A.Require(prepared.Any(s => (bool)A.Get(s, "isOutputSlot")), "Custom Function needs an output port.");
                    foreach (var slot in Slots(node)) A.Call(node, "RemoveSlot", (int)A.Get(slot, "id"));
                    foreach (var slot in prepared) A.Call(node, "AddSlot", slot);
                }
            }
            else throw new ArgumentException("configure_node supports PropertyNode, SubGraphNode and CustomFunctionNode.");
        }
        private static bool WindowEditsAsset(EditorWindow window, string path)
        {
            try { return string.Equals(A.Get(window, "assetGuid")?.ToString(), AssetDatabase.AssetPathToGUID(path), StringComparison.OrdinalIgnoreCase); }
            catch (MissingMemberException) { return true; } // Older packages: conservatively require closing the graph window.
        }
    }
}
#endif
