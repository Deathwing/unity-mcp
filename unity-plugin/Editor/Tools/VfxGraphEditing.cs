#if UNITY_EDITOR && UNITY_MCP_HAS_VFXGRAPH
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;
using A = UnityMCP.GraphAuthoringApi;
namespace UnityMCP
{
    internal static partial class VfxGraphTools
    {
        private static object CreateVfxSubgraph(Dictionary<string,object> args)
        {
            var kind = A.Str(args,"kind"); A.Require(kind == "operator" || kind == "block","kind must be operator or block.");
            var extension = kind == "operator" ? ".vfxoperator" : ".vfxblock";
            A.Require(AuthoringAssets.TryResolveNewAssetPath(A.Str(args,"path"),extension,"path",out var path,out var error),error != null ? error["error"].ToString() : "Invalid path.");
            A.Require(!AuthoringAssets.Exists(path),"Asset already exists.");
            var source = TemplateFolder + (kind == "operator" ? "/DefaultSubgraphOperator.vfxoperator" : "/DefaultSubgraphBlock.vfxblock");
            A.Require(File.Exists(source),"This package has no default " + kind + " subgraph template.");
            var gate = MutationGate.Check(args,"create_subgraph","create " + path,false); if (gate != null) return gate;
            if (!AuthoringAssets.EnsureParentFolders(path,out var why)) return ToolError.InvalidArgs(why);
            A.Require(AssetDatabase.CopyAsset(source,path),"Unity could not copy its subgraph template.");
            AssetDatabase.ImportAsset(path,ImportAssetOptions.ForceSynchronousImport | ImportAssetOptions.ForceUpdate);
            return new Dictionary<string,object>{{"created",path},{"kind",kind}};
        }
        private static object DescribeSystem(object model)
        {
            if (!VType("VFXContext").IsInstanceOfType(model)) return null;
            var data = A.Call(model,"GetData"); if (data == null) return null;
            return new Dictionary<string,object>{{"type",data.GetType().FullName},
                {"space",data.GetType().GetProperty("space",A.Flags)?.GetValue(data)?.ToString()},
                {"settings",VSettings(data).Select(s=>(object)new Dictionary<string,object>{{"name",A.Get(s,"name")},{"value",A.JsonValue(A.Get(s,"value"))}}).ToList()}};
        }
        private static bool ApplyExtendedVfxOperation(object graph, Dictionary<string,object> op, Dictionary<string,object> nodes, Dictionary<string,object> aliases, List<UnityEngine.Object> detached)
        {
            var kind = A.Str(op,"op");
            if (kind == "add_subgraph")
            {
                var path = A.Str(op,"asset"); var guidPath = AssetDatabase.GUIDToAssetPath(path); if (guidPath.Length > 0) path = guidPath;
                var extension = Path.GetExtension(path).ToLowerInvariant(); var typeName = extension == ".vfxoperator" ? "VFXSubgraphOperator" : extension == ".vfxblock" ? "VFXSubgraphBlock" : extension == ".vfx" ? "VFXSubgraphContext" : null;
                A.Require(typeName != null && AssetDatabase.LoadMainAssetAtPath(path) != null,"Subgraph asset not found.");
                var resource=A.Call(graph,"GetResource"); var current=resource.GetType().GetProperty("assetPathString",A.Flags)!=null?A.Get(resource,"assetPathString").ToString():AssetDatabase.GetAssetPath((UnityEngine.Object)A.Get(resource,"visualEffectObject")); A.Require(path != current && !AssetDatabase.GetDependencies(path,true).Contains(current),"Subgraph dependency cycle rejected.");
                var id = A.Str(op,"id"); A.Require(id.Length > 0 && !aliases.ContainsKey(id) && !nodes.ContainsKey(id),"add_subgraph needs a unique id.");
                var node = ScriptableObject.CreateInstance(VType(typeName)); detached.Add(node); SetSetting(node,"m_Subgraph",path);
                var parent = A.Str(op,"parent"); A.Require(typeName != "VFXSubgraphBlock" || parent.Length > 0,"Block subgraphs require a parent context.");
                A.Call(parent.Length == 0 ? graph : Model(nodes,aliases,parent),"AddChild",node); detached.Remove(node); aliases.Add(id,node); return true;
            }
            if (kind == "configure_system")
            {
                var context = Model(nodes,aliases,A.Str(op,"node")); A.Require(VType("VFXContext").IsInstanceOfType(context),"node must be a context.");
                var data = A.Call(context,"GetData"); A.Require(data != null,"Context has no system data.");
                if (op.ContainsKey("space"))
                {
                    var space = A.Str(op,"space");
                    A.Require((space == "Local" || space == "World") && (bool)A.Get(context,"spaceable"),
                        "Select a spaceable context and choose Local or World.");
                    // Set this through the context to invalidate dependent slots.
                    A.Set(context,"space",space);
                }
                if (op.TryGetValue("settings",out var raw)) foreach (var kv in A.Obj(raw)) { A.Require(new[]{"capacity","stripCapacity","particlePerStripCount","boundsMode","dataType"}.Contains(kv.Key),"Unsupported system setting."); if (kv.Key.Contains("Capacity") || kv.Key == "capacity" || kv.Key == "particlePerStripCount") A.Require((uint)A.ConvertValue(kv.Value,typeof(uint)) > 0,"Capacity must be positive."); SetSetting(data,kv.Key,kv.Value); }
                if (op.TryGetValue("bounds",out var bounds))
                {
                    var b = A.Obj(bounds); A.Require(b.ContainsKey("center") && b.ContainsKey("size"),"Bounds need center and size."); var size = (Vector3)A.ConvertValue(b["size"],typeof(Vector3)); A.Require(size.x > 0 && size.y > 0 && size.z > 0,"Bounds size must be positive.");
                    SetSetting(data,"boundsMode","Manual"); var slot = SlotMap(context,false).Values.FirstOrDefault(s=>A.Get(s,"name").ToString() == "bounds"); A.Require(slot != null,"Select the Initialize context to set bounds.");
                    // Compound VFX slots serialize their leaves, not the cached parent value.
                    var center = (Vector3)A.ConvertValue(b["center"],typeof(Vector3));
                    var children = A.Items(A.Get(slot,"children"));
                    foreach (var child in children) {
                        var vector = A.Get(child,"name").ToString() == "center" ? center : size;
                        var leaves = A.Items(A.Get(child,"children"));
                        if (leaves.Count == 3) for (var axis=0;axis<3;axis++) A.Set(leaves[axis],"value",vector[axis]);
                        else A.Set(child,"value",vector);
                    }
                }
                return true;
            }
            if (kind == "replace_output")
            {
                var old = Model(nodes,aliases,A.Str(op,"node")); var type = VNodeTypes().SingleOrDefault(t=>t.Name == A.Str(op,"type") || t.FullName == A.Str(op,"type"));
                A.Require(type != null && VType("VFXContext").IsAssignableFrom(type) && VType("VFXContext").IsInstanceOfType(old) && A.Get(old,"contextType").ToString() == "Output","Select an Output context and a context type.");
                var id = A.Str(op,"id"); A.Require(id.Length > 0 && !nodes.ContainsKey(id) && !aliases.ContainsKey(id),"replace_output needs a unique id.");
                var replacement = ScriptableObject.CreateInstance(type); detached.Add(replacement); A.Require(A.Get(replacement,"contextType").ToString() == "Output","Replacement must be an Output context.");
                A.Call(graph,"AddChild",replacement); detached.Remove(replacement);
                if (op.TryGetValue("settings",out var settings)) foreach (var kv in A.Obj(settings)) SetSetting(replacement,kv.Key,kv.Value);
                // Include contexts added earlier in this same operation list.
                // The inspection snapshot does not contain those alias-only nodes.
                foreach (var src in ModelMap(graph).Values.Where(n=>VType("VFXContext").IsInstanceOfType(n))) { var fi=0; foreach (var flow in A.Items(A.Get(src,"outputFlowSlot"))) { foreach (var link in A.Items(A.Get(flow,"link")).Where(l=>ReferenceEquals(A.Get(l,"context"),old)).ToList()) { var ti=(int)A.Get(link,"slotIndex"); A.Call(src,"UnlinkTo",old,fi,ti); A.Require((bool)A.Call(VType("VFXContext"),"CanLink",src,replacement,fi,ti),"Replacement has incompatible system data."); A.Call(src,"LinkTo",replacement,fi,ti); } fi++; } }
                A.Call(VType("VFXModel"),"UnlinkModel",old); A.Call(old,"Detach"); detached.Add((UnityEngine.Object)old); var removed=new HashSet<object>();CollectModels(old,removed);foreach (var key in nodes.Where(kv=>removed.Contains(kv.Value)).Select(kv=>kv.Key).ToList()) nodes.Remove(key);foreach(var key in aliases.Where(kv=>removed.Contains(kv.Value)).Select(kv=>kv.Key).ToList())aliases.Remove(key); aliases.Add(id,replacement); return true;
            }
            return false;
        }
    }
}
#endif
