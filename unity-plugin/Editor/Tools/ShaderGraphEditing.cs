#if UNITY_EDITOR
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using A = UnityMCP.GraphAuthoringApi;
namespace UnityMCP
{
    internal static partial class ShaderGraphTools
    {
        private static readonly string[] TargetSettings = { "surfaceType", "alphaMode", "renderFace", "alphaClip", "castShadows", "receiveShadows", "allowMaterialOverride", "zTestMode", "zWriteControl" };
        private static object SelectInput(object graph, string collection, string id, Dictionary<string, object> aliases)
        {
            object input;
            if (aliases.TryGetValue(id, out input) && A.Items(A.Get(graph, collection)).Contains(input)) return input;
            input = A.Items(A.Get(graph, collection)).SingleOrDefault(p => (string)A.Get(p, "objectId") == id || (string)A.Get(p, "referenceName") == id || (string)A.Get(p, "displayName") == id);
            A.Require(input != null, collection + " input not found: " + id); return input;
        }
        private static object DescribeKeyword(object k) => new Dictionary<string, object> {
            { "id", A.Get(k,"objectId") }, { "name", A.Get(k,"displayName") }, { "reference", A.Get(k,"referenceName") },
            { "type", A.Get(k,"keywordType").ToString() }, { "definition", A.Get(k,"keywordDefinition").ToString() }, { "scope", A.Get(k,"keywordScope").ToString() }, { "value", A.Get(k,"value") },
            { "entries", A.Items(A.Get(k,"entries")).Select(e => (object)new Dictionary<string,object>{{"name",A.Get(e,"displayName")},{"reference",A.Get(e,"referenceName")}}).ToList() } };
        private static object DescribeTarget(object t)
        {
            var settings = new Dictionary<string, object>();
            foreach (var key in TargetSettings) { try { settings[key] = A.JsonValue(A.Get(t,key)); } catch (MissingMemberException) { } }
            return new Dictionary<string, object> { { "type", t.GetType().FullName }, { "settings", settings } };
        }
        private static object DescribeLayout(object node)
        {
            var state = A.Get(node,"drawState"); var rect = (Rect)A.Get(state,"position");
            return new Dictionary<string,object>{{"x",rect.x},{"y",rect.y},{"width",rect.width},{"height",rect.height},{"expanded",A.Get(state,"expanded")}};
        }
        private static void UniqueInput(object graph, object input)
        {
            var name = (string)A.Get(input,"displayName"); var reference = (string)A.Get(input,"referenceName");
            A.Require(!string.IsNullOrWhiteSpace(name), "Input name must not be empty."); Identifier(reference);
            A.Require(!A.Items(A.Get(graph,"properties")).Concat(A.Items(A.Get(graph,"keywords"))).Any(p => !ReferenceEquals(p,input) && ((string)A.Get(p,"displayName") == name || (string)A.Get(p,"referenceName") == reference)), "Input name/reference already exists.");
        }
        private static bool ApplyExtendedGraphOperation(object graph, Dictionary<string,object> op, Dictionary<string,object> nodes, Dictionary<string,object> inputs, Dictionary<string,object> created)
        {
            var kind = A.Str(op,"op");
            if (kind == "update_property")
            {
                var p = SelectInput(graph,"properties",A.Str(op,"property"),inputs);
                if (op.ContainsKey("name")) A.Set(p,"displayName",A.Str(op,"name"));
                if (op.ContainsKey("reference")) A.Set(p,"overrideReferenceName",Identifier(A.Str(op,"reference")));
                if (op.ContainsKey("exposed")) A.Set(p,"generatePropertyBlock",op["exposed"]);
                if (op.ContainsKey("value")) {
                    var kindName = p.GetType().Name.Replace("ShaderProperty","").ToLowerInvariant();
                    var kindType = kindName == "vector1" ? "float" : kindName;
                    var replacement = SG.MakeProperty(new Dictionary<string,object>{{"name",A.Get(p,"displayName")},{"type",kindType},{"default",op["value"]}},out var valueError);
                    A.Require(replacement != null,valueError); A.Set(p,"value",A.Get(replacement,"value"));
                }
                UniqueInput(graph,p); return true;
            }
            if (kind == "remove_property" || kind == "remove_keyword")
            {
                A.Require(ToolRegistry.GetBool(op,"confirm"), "Input removal requires confirm:true on the operation.");
                var p = SelectInput(graph,kind == "remove_property" ? "properties" : "keywords",A.Str(op,kind == "remove_property" ? "property" : "keyword"),inputs);
                // Native property removal replaces PropertyNodes with constants.
                // Require explicit node removal instead, preserving inspected IDs
                // and aliases as well as the published input-removal contract.
                var nodeType = kind == "remove_property" ? "PropertyNode" : "KeywordNode";
                var inputMember = kind == "remove_property" ? "property" : "keyword";
                A.Require(!Nodes(graph).Any(n => n.GetType().Name == nodeType && ReferenceEquals(A.Get(n,inputMember),p)), "Remove referencing " + nodeType + "s first.");
                A.Call(graph,"RemoveGraphInput",p); foreach (var alias in inputs.Where(kv=>ReferenceEquals(kv.Value,p)).Select(kv=>kv.Key).ToList()) inputs.Remove(alias); return true;
            }
            if (kind == "add_keyword" || kind == "update_keyword")
            {
                var k = kind == "add_keyword" ? Activator.CreateInstance(SG.Find("UnityEditor.ShaderGraph.ShaderKeyword"),true) : SelectInput(graph,"keywords",A.Str(op,"keyword"),inputs);
                foreach (var field in new[]{"name","reference","type","definition","scope","value"}) if (op.ContainsKey(field)) A.Set(k,field == "name" ? "displayName" : field == "reference" ? "overrideReferenceName" : field == "type" ? "keywordType" : field == "definition" ? "keywordDefinition" : field == "scope" ? "keywordScope" : "value", field == "reference" ? Identifier(A.Str(op,field)) : op[field]);
                if (op.ContainsKey("entries"))
                {
                    var entries = op["entries"] as List<object>; A.Require(entries != null && entries.Count >= 2 && entries.Count <= 8,"Enum keywords require 2–8 entries.");
                    var entryType = SG.Find("UnityEditor.ShaderGraph.KeywordEntry"); var list = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(entryType)); var references = new HashSet<string>();
                    foreach (var raw in entries) { var e = A.Obj(raw); var reference = Identifier(A.Str(e,"reference")); var name = A.Str(e,"name"); A.Require(name.Trim().Length > 0 && references.Add(reference),"Entry names must be nonempty and references unique."); var value = Activator.CreateInstance(entryType); A.Set(value,"id",list.Count+1); A.Set(value,"displayName",name); A.Set(value,"referenceName",reference); list.Add(value); }
                    A.Set(k,"entries",list);
                }
                var count = A.Get(k,"keywordType").ToString() == "Boolean" ? 2 : A.Items(A.Get(k,"entries")).Count;
                A.Require(count >= 2 && count <= 8 && (int)A.Get(k,"value") >= 0 && (int)A.Get(k,"value") < count,"Invalid keyword entries/default value."); UniqueInput(graph,k);
                if (kind == "add_keyword") { var id = A.Str(op,"id"); A.Require(id.Length > 0 && !inputs.ContainsKey(id) && !created.ContainsKey(id),"add_keyword needs a unique id."); A.Call(graph,"AddGraphInput",k,-1); inputs.Add(id,k); created.Add(id,A.Get(k,"objectId")); }
                foreach (var n in Nodes(graph).Where(n=>n.GetType().Name == "KeywordNode" && ReferenceEquals(A.Get(n,"keyword"),k))) A.Call(n,"UpdateNode"); return true;
            }
            if (kind == "configure_target" || kind == "apply_preset" && new[]{"opaque","transparent"}.Contains(A.Str(op,"preset")))
            {
                A.Require(!(bool)A.Get(graph,"isSubGraph"),"Subgraphs have no rendering target."); var targets = A.Items(A.Get(graph,"activeTargets")); var selector = A.Str(op,"target");
                var t = targets.SingleOrDefault(x => selector.Length == 0 && targets.Count == 1 || x.GetType().FullName == selector || x.GetType().Name == selector); A.Require(t != null,"Select one active target from get_graph.");
                var settings = kind == "apply_preset" ? new Dictionary<string,object>{{"surfaceType",A.Str(op,"preset") == "opaque" ? "Opaque" : "Transparent"},{"alphaMode","Alpha"}} : A.Obj(op["settings"]);
                foreach (var kv in settings) { A.Require(TargetSettings.Contains(kv.Key),"Unsupported target setting: " + kv.Key); A.Set(t,kv.Key,kv.Value); } return true;
            }
            if (kind == "move_node")
            {
                var n = SelectNode(graph,A.Str(op,"node"),nodes); var state = A.Get(n,"drawState"); var r = (Rect)A.Get(state,"position");
                if (op.ContainsKey("x")) r.x = (float)A.ConvertValue(op["x"],typeof(float)); if (op.ContainsKey("y")) r.y = (float)A.ConvertValue(op["y"],typeof(float));
                if (op.ContainsKey("expanded")) A.Set(state,"expanded",op["expanded"]); A.Set(state,"position",r); A.Set(n,"drawState",state); return true;
            }
            if (kind == "apply_preset" && A.Str(op,"preset") == "pulse")
            {
                var id = A.Str(op,"id"); A.Require(id.Length > 0 && !nodes.ContainsKey(id) && !nodes.ContainsKey(id+"Time") && !created.ContainsKey(id) && !created.ContainsKey(id+"Time"),"Pulse needs a unique id.");
                var time = Activator.CreateInstance(SG.Find("UnityEditor.ShaderGraph.TimeNode"),true); var sine = Activator.CreateInstance(SG.Find("UnityEditor.ShaderGraph.SineNode"),true); A.Call(graph,"AddNode",time); A.Call(graph,"AddNode",sine);
                var from = Slots(time).First(s=>(bool)A.Get(s,"isOutputSlot")); var to = Slots(sine).First(s=>!(bool)A.Get(s,"isOutputSlot")); A.Require(A.Call(graph,"Connect",A.Call(time,"GetSlotReference",A.Get(from,"id")),A.Call(sine,"GetSlotReference",A.Get(to,"id"))) != null,"Pulse connection failed.");
                nodes.Add(id,sine); nodes.Add(id+"Time",time); created.Add(id,NodeId(sine)); created.Add(id+"Time",NodeId(time)); return true;
            }
            return false;
        }
    }
}
#endif
