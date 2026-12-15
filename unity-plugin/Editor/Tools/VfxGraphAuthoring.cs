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
        private static Type VType(string name)
        {
            var type = ToolRegistry.LoadedAssemblies().Select(asm => asm.GetType("UnityEditor.VFX." + name, false)).FirstOrDefault(t => t != null);
            if (type == null) throw new NotSupportedException("Installed VFX package lacks UnityEditor.VFX." + name); return type;
        }
        private static List<Type> VNodeTypes() => VType("VFXModel").Assembly.GetTypes().Where(t => !t.IsAbstract && !t.ContainsGenericParameters && (VType("VFXContext").IsAssignableFrom(t) || VType("VFXOperator").IsAssignableFrom(t) || VType("VFXBlock").IsAssignableFrom(t))).OrderBy(t => t.FullName).ToList();
        private static Dictionary<string, object> ModelMap(object graph)
        {
            var result = new Dictionary<string, object>(); WalkModels(graph, "", result); return result;
        }
        private static void WalkModels(object parent, string path, Dictionary<string, object> result)
        {
            var index = 0;
            foreach (var child in A.Items(A.Get(parent, "children")))
            {
                var id = path.Length == 0 ? index.ToString() : path + "/" + index; result.Add(id, child); index++;
                WalkModels(child, id, result);
            }
        }
        private static Dictionary<string, object> SlotMap(object node, bool output)
        {
            var map = new Dictionary<string, object>();
            if (!VType("IVFXSlotContainer").IsInstanceOfType(node)) return map;
            var index = 0;
            foreach (var slot in A.Items(A.Get(node, output ? "outputSlots" : "inputSlots")))
            { var id = index++.ToString(); map.Add(id, slot); WalkModels(slot, id, map); }
            return map;
        }
        private static object Model(Dictionary<string, object> nodes, Dictionary<string, object> aliases, string id)
        {
            if (aliases.TryGetValue(id, out var model)) return model;
            A.Require(nodes.TryGetValue(id, out model), "Node not found: " + id + ". Use get_graph paths or add_node aliases."); return model;
        }
        private static object VSlot(Dictionary<string, object> nodes, Dictionary<string, object> aliases, Dictionary<string, object> spec, bool output)
        {
            var slots = SlotMap(Model(nodes, aliases, A.Str(spec, "node")), output);
            A.Require(slots.TryGetValue(A.Str(spec, "slot"), out var slot), "Slot not found. Use get_graph slot paths (strings)."); return slot;
        }
        private static void SetSetting(object node, string name, object value)
        {
            var setting = VSettings(node).SingleOrDefault(s => (string)A.Get(s, "name") == name);
            A.Require(setting != null, "Unknown node setting: " + name);
            var field = (System.Reflection.FieldInfo)A.Get(setting, "field");
            A.Call(node, "SetSettingValue", name, A.ConvertValue(value, field.FieldType));
        }
        private static List<object> VSettings(object node) => A.Items(A.Call(node, "GetSettings", true, Enum.Parse(VType("VFXSettingAttribute+VisibleFlags"), "Default")));
        private static object VDescribe(object graph, string path, string text)
        {
            var nodes = ModelMap(graph); var outputSlots = new Dictionary<object, object>();
            foreach (var n in nodes) foreach (var s in SlotMap(n.Value, true)) outputSlots[s.Value] = new Dictionary<string, object> { { "node", n.Key }, { "slot", s.Key } };
            var links = new List<object>();
            foreach (var n in nodes) foreach (var s in SlotMap(n.Value, false)) foreach (var linked in A.Items(A.Get(s.Value, "LinkedSlots")))
                if (outputSlots.TryGetValue(linked, out var from)) links.Add(new Dictionary<string, object> { { "from", from }, { "to", new Dictionary<string, object> { { "node", n.Key }, { "slot", s.Key } } } });
            return new Dictionary<string, object>
            {
                { "asset", path }, { "sha256", A.Hash(text) }, { "idScope", "snapshot paths; use expectedSha256 and inspect again after edits" }, { "links", links },
                { "nodes", nodes.Select(n => (object)new Dictionary<string, object>
                {
                    { "id", n.Key }, { "type", n.Value.GetType().FullName }, { "name", A.Get(n.Value, "name") },
                    { "parameter", n.Value.GetType().Name == "VFXParameter" ? new Dictionary<string, object> { { "name", A.Get(n.Value, "exposedName") }, { "exposed", A.Get(n.Value, "exposed") }, { "isOutput", A.Get(n.Value,"isOutput") }, { "type", ((Type)A.Get(n.Value, "type")).Name }, { "value", A.JsonValue(A.Get(n.Value, "value")) } } : null },
                    { "settings", VSettings(n.Value).Select(s => (object)new Dictionary<string, object> { { "name", A.Get(s, "name") }, { "type", ((System.Reflection.FieldInfo)A.Get(s, "field")).FieldType.Name }, { "value", A.JsonValue(A.Get(s, "value")) } }).ToList() },
                    { "system", DescribeSystem(n.Value) },
                    { "compilable", VType("VFXContext").IsInstanceOfType(n.Value) ? A.Call(n.Value,"CanBeCompiled") : null },
                    { "inputs", VSlotsDescription(n.Value, false) }, { "outputs", VSlotsDescription(n.Value, true) },
                    { "flowOutputs", VFlowDescription(n.Value, nodes) }
                }).ToList() }
            };
        }
        private static object VFlowDescription(object model, Dictionary<string, object> nodes)
        {
            if (!VType("VFXContext").IsInstanceOfType(model)) return new List<object>();
            var result = new List<object>(); var index = 0;
            foreach (var flow in A.Items(A.Get(model, "outputFlowSlot")))
            {
                foreach (var link in A.Items(A.Get(flow, "link")))
                { var context = A.Get(link, "context"); result.Add(new Dictionary<string, object> { { "fromIndex", index }, { "to", nodes.FirstOrDefault(n => ReferenceEquals(n.Value, context)).Key }, { "toIndex", A.Get(link, "slotIndex") } }); }
                index++;
            }
            return result;
        }
        private static object VSlotsDescription(object node, bool output) => SlotMap(node, output).Select(s => (object)new Dictionary<string, object>
        { { "id", s.Key }, { "name", A.Get(A.Get(s.Value, "property"), "name") }, { "type", ((Type)A.Get(A.Get(s.Value, "property"), "type")).Name }, { "value", A.JsonValue(A.Get(s.Value, "value")) } }).ToList();
        private static Dictionary<string, object> ApplyOperations(object graph, List<object> operations, List<UnityEngine.Object> detached)
        {
            var nodes = ModelMap(graph); var aliases = new Dictionary<string, object>();
            foreach (var raw in operations)
            {
                var op = A.Obj(raw); var kind = A.Str(op, "op");
                if (kind == "add_parameter")
                {
                    var id = A.Str(op, "id"); var name = A.Str(op, "name"); A.Require(id.Length > 0 && !nodes.ContainsKey(id) && !aliases.ContainsKey(id) && name.Length > 0, "add_parameter needs a unique id and nonempty name.");
                    A.Require(!ModelMap(graph).Values.Any(n => n.GetType().Name == "VFXParameter" && (string)A.Get(n, "exposedName") == name), "Parameter name already exists.");
                    var types = new Dictionary<string, Type>(StringComparer.OrdinalIgnoreCase) { { "float", typeof(float) }, { "int", typeof(int) }, { "uint", typeof(uint) }, { "bool", typeof(bool) }, { "Vector2", typeof(Vector2) }, { "Vector3", typeof(Vector3) }, { "Vector4", typeof(Vector4) }, { "Color", typeof(Color) }, { "AnimationCurve", typeof(AnimationCurve) }, { "Gradient", typeof(Gradient) }, { "Texture2D", typeof(Texture2D) }, { "Texture3D", typeof(Texture3D) }, { "Mesh", typeof(Mesh) } };
                    A.Require(types.TryGetValue(A.Str(op, "type"), out var type), "Unsupported parameter type.");
                    var parameter = ScriptableObject.CreateInstance(VType("VFXParameter")); detached.Add(parameter); A.Call(parameter, "Init", type);
                    A.Call(parameter, "SetSettingValue", "m_ExposedName", name); A.Call(parameter, "SetSettingValue", "m_Exposed", op.TryGetValue("exposed", out var exposed) ? A.ConvertValue(exposed, typeof(bool)) : true);
                    if (op.ContainsKey("value")) A.Set(parameter, "value", A.ConvertValue(op["value"], type));
                    if (op.ContainsKey("isOutput")) A.Set(parameter,"isOutput",op["isOutput"]);
                    A.Call(graph, "AddChild", parameter); A.Call(parameter, "AddNode", Vector2.zero); detached.Remove(parameter); aliases.Add(id, parameter);
                }
                else if (kind == "set_parameter")
                {
                    var parameter = Model(nodes, aliases, A.Str(op, "node")); A.Require(parameter.GetType().Name == "VFXParameter", "node must select a VFXParameter.");
                    if (op.ContainsKey("value")) A.Set(parameter, "value", A.ConvertValue(op["value"], (Type)A.Get(parameter, "type")));
                    if (op.ContainsKey("exposed")) A.Call(parameter, "SetSettingValue", "m_Exposed", A.ConvertValue(op["exposed"], typeof(bool)));
                    if (op.ContainsKey("name")) { var name = A.Str(op, "name"); A.Require(name.Length > 0 && !ModelMap(graph).Values.Any(n => !ReferenceEquals(n, parameter) && n.GetType().Name == "VFXParameter" && (string)A.Get(n, "exposedName") == name), "Parameter name is empty or duplicate."); A.Call(parameter, "SetSettingValue", "m_ExposedName", name); }
                }
                else if (kind == "add_node")
                {
                    var name = A.Str(op, "type"); var type = VNodeTypes().SingleOrDefault(t => t.FullName == name || t.Name == name);
                    A.Require(type != null, "Unknown node type: " + name + ". Use list_node_types.");
                    var id = A.Str(op, "id"); A.Require(id.Length > 0 && !aliases.ContainsKey(id) && !nodes.ContainsKey(id), "add_node needs a unique nonempty id alias.");
                    var node = ScriptableObject.CreateInstance(type); detached.Add(node);
                    if (op.TryGetValue("settings", out var settings)) foreach (var kv in A.Obj(settings)) SetSetting(node, kv.Key, kv.Value);
                    var parent = A.Str(op, "parent"); var owner = parent.Length == 0 ? graph : Model(nodes, aliases, parent);
                    A.Call(owner, "AddChild", node); detached.Remove(node); aliases.Add(id, node);
                }
                else if (kind == "set_setting")
                { A.Require(op.ContainsKey("value"), "value is required."); SetSetting(Model(nodes, aliases, A.Str(op, "node")), A.Str(op, "setting"), op["value"]); }
                else if (kind == "set_slot")
                { A.Require(op.ContainsKey("value"), "value is required."); var slot = VSlot(nodes, aliases, op, false); var type = (Type)A.Get(A.Get(slot, "property"), "type"); A.Set(slot, "value", A.ConvertValue(op["value"], type)); }
                else if (kind == "connect" || kind == "disconnect")
                {
                    A.Require(op.ContainsKey("from") && op.ContainsKey("to"), "from and to are required.");
                    var from = VSlot(nodes, aliases, A.Obj(op["from"]), true); var to = VSlot(nodes, aliases, A.Obj(op["to"]), false);
                    if (kind == "connect") A.Require((bool)A.Call(to, "Link", from), "Data link rejected (types, cycle, or direction).");
                    else { A.Require(A.Items(A.Get(to, "LinkedSlots")).Contains(from), "Data link not found."); A.Call(to, "Unlink", from); }
                }
                else if (kind == "link_flow" || kind == "unlink_flow")
                {
                    var from = Model(nodes, aliases, A.Str(op, "from")); var to = Model(nodes, aliases, A.Str(op, "to"));
                    A.Require(VType("VFXContext").IsInstanceOfType(from) && VType("VFXContext").IsInstanceOfType(to), "Flow links require contexts.");
                    var fi = op.TryGetValue("fromIndex", out var f) ? (int)A.ConvertValue(f, typeof(int)) : 0; var ti = op.TryGetValue("toIndex", out var t) ? (int)A.ConvertValue(t, typeof(int)) : 0;
                    A.Require(fi >= 0 && fi < A.Items(A.Get(from, "outputFlowSlot")).Count && ti >= 0 && ti < A.Items(A.Get(to, "inputFlowSlot")).Count, "Flow slot index out of range.");
                    A.Require(kind != "link_flow" || (bool)A.Call(VType("VFXContext"), "CanLink", from, to, fi, ti), "Incompatible flow contexts.");
                    A.Call(from, kind == "link_flow" ? "LinkTo" : "UnlinkTo", to, fi, ti);
                }
                else if (kind == "remove_node")
                {
                    var node = Model(nodes, aliases, A.Str(op, "node")); var removed=new HashSet<object>();CollectModels(node,removed); A.Call(VType("VFXModel"), "UnlinkModel", node); A.Call(node, "Detach"); detached.Add((UnityEngine.Object)node);
                    foreach (var key in nodes.Where(kv => removed.Contains(kv.Value)).Select(kv => kv.Key).ToList()) nodes.Remove(key);
                    foreach (var key in aliases.Where(kv => removed.Contains(kv.Value)).Select(kv => kv.Key).ToList()) aliases.Remove(key);
                }
                else if (!ApplyExtendedVfxOperation(graph, op, nodes, aliases, detached)) throw new ArgumentException("Unknown graph operation: " + kind);
            }
            return aliases;
        }
        private static object AuthorGraph(string action, Dictionary<string, object> args)
        {
            object resource = null;
            var extensions = VType("VisualEffectResourceExtensions");
            var detached = new List<UnityEngine.Object>();
            var retained = new HashSet<ScriptableObject>();
            try
            {
                if (action == "create_subgraph") return CreateVfxSubgraph(args);
                if (action == "list_node_types")
                {
                    var filter = A.Str(args, "filter");
                    return new Dictionary<string, object> { { "types", VNodeTypes().Where(t => t.FullName.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0).Select(t => (object)new Dictionary<string, object> { { "type", t.FullName }, { "kind", VType("VFXContext").IsAssignableFrom(t) ? "context" : VType("VFXBlock").IsAssignableFrom(t) ? "block" : "operator" } }).ToList() } };
                }
                var handle = A.Str(args, "asset"); var path = AssetDatabase.GUIDToAssetPath(handle); if (string.IsNullOrEmpty(path)) path = handle;
                A.Require(new[]{".vfx",".vfxoperator",".vfxblock"}.Contains(Path.GetExtension(path).ToLowerInvariant()), "asset must select a .vfx, .vfxoperator or .vfxblock asset.");
                if (!ProjectPathResolver.TryResolveExistingFileForWrite(path, out _, out path, out _, out var why)) throw new ArgumentException(why);
                var original = File.ReadAllText(path); A.CheckHash(args, original);
                if (action == "edit_graph") A.Require(!Resources.FindObjectsOfTypeAll<EditorWindow>().Any(w => w.GetType().Name == "VFXViewWindow"), "Close VFX Graph windows before edit_graph.");
                if (action == "edit_graph" && string.Equals(Path.GetExtension(path), ".vfx", StringComparison.OrdinalIgnoreCase))
                    A.Require(SupportsVfxGraph(), NoPipelineAsset);
                if (!VType("VisualEffectResource").GetMethods(A.Flags).Any(m=>m.Name=="GetResourceAtPathAndForget")) return AuthorLegacyVfxGraph(action,args,path,original,extensions,detached,retained);
                resource = A.Call(VType("VisualEffectResource"), "GetResourceAtPathAndForget", path);
                A.Require(resource != null, "VFX resource could not be loaded."); A.Set(resource, "assetPathString", path);
                var graph = A.Call(extensions, "GetGraph", resource); A.Require(graph != null, "VFX graph could not be loaded.");
                if (action == "get_graph") return VDescribe(graph, path, original);
                var operations = A.Operations(args);
                var aliases = ApplyOperations(graph, operations, detached);
                ValidateVfxGraph(graph,path);
                var preview = (Dictionary<string, object>)VDescribe(graph, path, original);
                var finalNodes = ModelMap(graph); preview["created"] = aliases.ToDictionary(kv => kv.Key, kv => (object)finalNodes.First(n => ReferenceEquals(n.Value, kv.Value)).Key);
                if (ToolRegistry.GetBool(args, "dryRun")) { preview["dryRun"] = true; return preview; }
                A.Require(File.ReadAllText(path) == original, "VFX asset changed during editing; inspect again.");
                // Disk hashes cannot detect unsaved editor changes. Reject before
                // entering the rollback/import handler, which would discard them.
                var liveResource = A.Call(VType("VisualEffectResource"), "GetResourceAtPath", path);
                var liveGraph = A.Call(extensions, "GetGraph", liveResource);
                A.Require(liveGraph != null, "Live VFX graph could not be loaded.");
                A.Require(!EditorUtility.IsDirty((UnityEngine.Object)liveGraph), "Save or discard dirty VFX graph before editing.");
                try
                {
                    var backup = A.Call(liveGraph, "Backup");
                    try
                    {
                        ApplyOperations(liveGraph, operations, detached);
                        ValidateVfxGraph(liveGraph,path);
                        A.Call(extensions, "WriteAssetWithSubAssets", liveResource);
                    }
                    catch { A.Call(liveGraph, "Restore", backup); throw; }
                    AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceSynchronousImport | ImportAssetOptions.ForceUpdate);
                }
                catch { File.WriteAllText(path, original); AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceSynchronousImport | ImportAssetOptions.ForceUpdate); throw; }
                finally { var live=A.Call(extensions,"GetGraph",A.Call(VType("VisualEffectResource"),"GetResourceAtPath",path));if(live!=null){retained.Add((ScriptableObject)live);A.Call(live,"CollectDependencies",retained,true);} }
                preview["sha256"] = A.Hash(File.ReadAllText(path)); preview["saved"] = true; return preview;
            }
            catch (Exception ex)
            {
                while (ex is System.Reflection.TargetInvocationException && ex.InnerException != null) ex = ex.InnerException;
                var error = ToolError.InvalidArgs("VFX Graph authoring: " + ex.Message); error["detail"] = ex.StackTrace; return error;
            }
            finally
            {
                // The transient resource owns its remaining models and shared
                // data. Its native deep cleanup must be their only destructor.
                if(resource!=null){var transient=A.Call(extensions,"GetGraph",resource);if(transient!=null){retained.Add((ScriptableObject)transient);A.Call(transient,"CollectDependencies",retained,true);}}
                var dependencies = new HashSet<ScriptableObject>();
                foreach (var obj in detached) if (obj != null && !EditorUtility.IsPersistent(obj)) { A.Call(obj, "CollectDependencies", dependencies, true); if (obj is ScriptableObject scriptable) dependencies.Add(scriptable); }
                foreach (var obj in dependencies) if (obj != null && !EditorUtility.IsPersistent(obj) && !retained.Contains(obj)) UnityEngine.Object.DestroyImmediate(obj);
                if (resource != null) A.Call(extensions, "DestroyTransientResourceDeep", resource);
            }
        }
        private static void CollectModels(object model,HashSet<object> result){if(!result.Add(model))return;foreach(var child in A.Items(A.Get(model,"children")))CollectModels(child,result);}
        // VFX 14/17.0 has no transient resource loader. Its own memory backup
        // restores the live graph for rejected edits and dry runs before any disk write.
        private static object AuthorLegacyVfxGraph(string action,Dictionary<string,object> args,string path,string original,Type extensions,List<UnityEngine.Object> detached,HashSet<ScriptableObject> retained)
        {
            var resource=A.Call(VType("VisualEffectResource"),"GetResourceAtPath",path);
            A.Require(resource!=null,"VFX resource could not be loaded.");
            var graph=A.Call(extensions,"GetOrCreateGraph",resource);
            if(action=="get_graph")return VDescribe(graph,path,original);
            A.Require(!EditorUtility.IsDirty((UnityEngine.Object)graph),"Save or discard dirty VFX graph before editing.");
            var resourceSettings=new Dictionary<string,object>();foreach(var key in new[]{"cullingFlags","compileInitialVariants"})if(resource.GetType().GetProperty(key,A.Flags)?.CanWrite==true)resourceSettings[key]=A.Get(resource,key);
            var backup=A.Call(graph,"Backup");var saved=false;
            try {
                var aliases=ApplyOperations(graph,A.Operations(args),detached);ValidateVfxGraph(graph,path);
                var preview=(Dictionary<string,object>)VDescribe(graph,path,original);var map=ModelMap(graph);
                preview["created"]=aliases.ToDictionary(kv=>kv.Key,kv=>(object)map.First(n=>ReferenceEquals(n.Value,kv.Value)).Key);
                if(ToolRegistry.GetBool(args,"dryRun")){preview["dryRun"]=true;return preview;}
                A.Require(File.ReadAllText(path)==original,"VFX asset changed during editing; inspect again.");
                if(extensions.GetMethods(A.Flags).Any(m=>m.Name=="WriteAssetWithSubAssets"))A.Call(extensions,"WriteAssetWithSubAssets",resource);
                else{A.Call(extensions,"UpdateSubAssets",resource);A.Call(resource,"WriteAsset");}
                AssetDatabase.ImportAsset(path,ImportAssetOptions.ForceSynchronousImport|ImportAssetOptions.ForceUpdate);
                saved=true;preview["saved"]=true;preview["sha256"]=A.Hash(File.ReadAllText(path));return preview;
            } finally {
                if(!saved){A.Call(graph,"Restore",backup);foreach(var setting in resourceSettings)A.Set(resource,setting.Key,setting.Value);EditorUtility.ClearDirty((UnityEngine.Object)graph);if(File.ReadAllText(path)!=original)File.WriteAllText(path,original);AssetDatabase.ImportAsset(path,ImportAssetOptions.ForceSynchronousImport|ImportAssetOptions.ForceUpdate);}
                var restored=A.Call(extensions,"GetOrCreateGraph",A.Call(VType("VisualEffectResource"),"GetResourceAtPath",path));retained.Add((ScriptableObject)restored);A.Call(restored,"CollectDependencies",retained,true);
            }
        }
        // VFX Graph compiles for HDRP or URP only, and Unity does not report a missing pipeline asset as the cause.
        private const string NoPipelineAsset = "VFX Graph needs an active HDRP or URP asset. Assign one with manage_rendering set_pipeline_asset {asset}, or with URP 17 or newer create one with create_urp_asset {assetPath, activate:true}.";
        private static void ValidateVfxGraph(object graph,string path)
        {
            if(graph.GetType().GetProperty("errorManager",A.Flags)==null&&graph.GetType().GetField("errorManager",A.Flags)==null){ValidateVfx14(graph,path);return;}
            var modern=graph.GetType().GetMethods(A.Flags).Any(m=>m.Name=="PrepareGraph"&&m.GetParameters().Length==0);
            A.Call(graph,modern?"PrepareGraph":"SanitizeForImport");var manager=A.Get(graph,"errorManager");A.Call(manager,"RefreshCompilationReport");
            var models=ModelMap(graph).Values.ToList();foreach(var model in models)A.Call(manager,"RefreshInvalidateReport",model);
            if(path.EndsWith(".vfx",StringComparison.OrdinalIgnoreCase)) {
                var compile=graph.GetType().GetMethods(A.Flags).FirstOrDefault(m=>m.Name=="Compile"&&m.GetParameters().Length==0);
                if(compile!=null){var output=compile.Invoke(graph,null);A.Require((bool)A.Get(output,"success"),"Native VFX compilation failed; edit was not saved.");}
                else {
                    var logged=new List<string>();Application.LogCallback listener=(message,stack,type)=>{if(type==LogType.Error||type==LogType.Exception||type==LogType.Assert)logged.Add(message);};
                    Application.logMessageReceived+=listener;try{A.Call(graph,"CompileForImport");}finally{Application.logMessageReceived-=listener;}
                    A.Require(logged.Count==0,"Native VFX compilation failed: "+string.Join("; ",logged));
                }
            }
            A.Call(manager,"GenerateErrors");var errors=new List<string>();foreach(var name in new[]{"errorReporter","compileReporter"}){var reporter=A.Get(manager,name);if(reporter==null)continue;foreach(var model in models)foreach(var error in A.Items(A.Call(reporter,"GetDirtyModelErrors",model)))if(A.Get(error,"type").ToString()=="Error")errors.Add(A.Get(error,"description").ToString());}
            A.Require(errors.Count==0,"Native VFX validation failed: "+string.Join("; ",errors));
        }
        private static void ValidateVfx14(object graph,string path)
        {
            A.Call(graph,"SanitizeForImport");var manager=Activator.CreateInstance(VType("VFXErrorManager"),true);var field=manager.GetType().GetField("onRegisterError",A.Flags);A.Require(field!=null,"Unsupported VFX error callback API.");
            var errors=new List<string>();Action<object,object,string,object,string> collect=(model,origin,id,kind,message)=>{if(kind.ToString()=="Error")errors.Add(message);};
            var parameters=field.FieldType.GetMethod("Invoke").GetParameters().Select(p=>System.Linq.Expressions.Expression.Parameter(p.ParameterType,p.Name)).ToArray();
            var arguments=parameters.Select((p,i)=>(System.Linq.Expressions.Expression)System.Linq.Expressions.Expression.Convert(p,collect.GetType().GetMethod("Invoke").GetParameters()[i].ParameterType));
            var callback=System.Linq.Expressions.Expression.Lambda(field.FieldType,System.Linq.Expressions.Expression.Invoke(System.Linq.Expressions.Expression.Constant(collect),arguments),parameters).Compile();
            var previous=(Delegate)field.GetValue(manager);var compileField=graph.GetType().GetField("compileReporter",A.Flags);A.Require(compileField!=null,"Unsupported VFX compile reporter API.");var previousCompile=compileField.GetValue(null);
            Application.LogCallback logger=(message,stack,type)=>{if(type==LogType.Error||type==LogType.Exception||type==LogType.Assert)errors.Add(message);};
            field.SetValue(manager,Delegate.Combine(previous,callback));Application.logMessageReceived+=logger;
            try {
                foreach(var model in ModelMap(graph).Values){var reporter=Activator.CreateInstance(VType("VFXInvalidateErrorReporter"),new[]{manager,model});try{A.Call(model,"GenerateErrors",reporter);}finally{((IDisposable)reporter).Dispose();}}
                if(path.EndsWith(".vfx",StringComparison.OrdinalIgnoreCase)){compileField.SetValue(null,Activator.CreateInstance(VType("VFXCompileErrorReporter"),new[]{manager}));A.Call(graph,"CompileForImport");}
            }finally{field.SetValue(manager,previous);compileField.SetValue(null,previousCompile);Application.logMessageReceived-=logger;}
            A.Require(errors.Count==0,"Native VFX validation failed: "+string.Join("; ",errors));
        }
    }
}
#endif
