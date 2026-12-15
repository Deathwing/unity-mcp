#if UNITY_EDITOR
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using UnityEditor;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.SceneManagement;
using Map = System.Collections.Generic.Dictionary<string, object>;
using Object = UnityEngine.Object;

namespace UnityMCP
{
    // Read imported prefab assets and loaded scenes. Never open a scene, invoke
    // listeners, call project properties or rebuild the UnityEvent invocation list.
    internal sealed class RefactorCallers
    {
        const BindingFlags Declared = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly;
        readonly MethodInfo method;
        readonly bool runtime;
        readonly List<object> bindings = new List<object>(), registrations = new List<object>();
        readonly Dictionary<Type,FieldInfo[]> fields = new Dictionary<Type,FieldInfo[]>();
        int objects, components, events, slots, skipped, prefabs, runtimeUnknown;
        bool truncated;

        internal RefactorCallers(MethodInfo method, bool runtime)
        {
            this.method = method;
            this.runtime = runtime;
        }

        static string TypeName(Type type)
        {
            if (type.IsByRef) return TypeName(type.GetElementType());
            if (type.IsArray) return TypeName(type.GetElementType()) + "[" + new string(',',type.GetArrayRank()-1) + "]";
            if (type.IsGenericType) return type.GetGenericTypeDefinition().FullName.Split('`')[0].Replace('+','.') +
                "<" + string.Join(", ",type.GetGenericArguments().Select(TypeName)) + ">";
            return (type.FullName ?? type.Name).Replace('+','.');
        }

        static string Parameter(ParameterInfo p) => (p.ParameterType.IsByRef ? p.IsOut ? "out " : p.IsIn ? "in " : "ref " : "") + TypeName(p.ParameterType);
        static void Stable(bool playing)
        {
            if (EditorApplication.isCompiling || EditorApplication.isUpdating || BuildPipeline.isBuildingPlayer ||
                EditorApplication.isPlaying != playing || EditorApplication.isPlayingOrWillChangePlaymode != playing)
                throw new InvalidOperationException("Wait for a stable Editor before inspecting callers.");
        }

        internal static async Task<object> Find(Map args, string path)
        {
            bool playing = EditorApplication.isPlaying;
            Stable(playing);
            string type = ToolRegistry.GetString(args,"typeName",""), name = ToolRegistry.GetString(args,"method","");
            if (string.IsNullOrWhiteSpace(type) || string.IsNullOrWhiteSpace(name) || name.Length > 256 || type.Length > 512)
                throw new ArgumentException("Supply typeName and method for callers.");
            string folder = ToolRegistry.GetString(args,"bindingRoot","Assets").TrimEnd('/');
            if (!(folder == "Assets" || folder.StartsWith("Assets/",StringComparison.Ordinal)) ||
                folder.Contains("\\") || folder.Split('/').Any(s=>s=="" || s==".." || s==".") || !AssetDatabase.IsValidFolder(folder))
                throw new ArgumentException("bindingRoot must be a folder inside Assets.");
            string[] requested = null;
            if (args.TryGetValue("parameterTypes",out var raw))
            {
                if (!(raw is IList values) || values.Count > 32 || values.Cast<object>().Any(v=>!(v is string s) || s.Length>512))
                    throw new ArgumentException("parameterTypes requires up to 32 type names.");
                requested = values.Cast<string>().ToArray();
            }
            var invocation = RefactorCompilerHost.Capture(path,type,name,null,true,requested);
            var token = McpCancellation.Token;
            var result = await Task.Run(()=>RefactorCompilerHost.Analyze(invocation,token));
            token.ThrowIfCancellationRequested();
            Stable(playing);
            result["execution"] = "unobserved";
            result["coverage"] = "Active Editor sources and direct consumers. Generated code, compiled clients, computed names, closed scenes and nested event fields may be absent. Registrations and static sites cannot prove execution.";
            if (!(bool)result["resolved"]) return result;
            var signature = ((List<object>)result["parameterTypes"]).Cast<string>().ToArray();
            var loaded = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a=>a.GetName().Name==invocation.Owner)?.GetType(type,false);
            var matches = loaded?.GetMethods(Declared | BindingFlags.Static).Where(m=>m.Name==name &&
                m.GetParameters().Select(Parameter).SequenceEqual(signature)).ToArray();
            if (EditorUtility.scriptCompilationFailed || matches == null || matches.Length!=1)
            {
                result["truncated"] = true;
                result["bindingWarning"] = "No unique current compiled signature. Recompile or inspect the method manually.";
                return result;
            }
            var scan = new RefactorCallers(matches[0],ToolRegistry.GetBool(args,"includeRuntime"));
            var summary = scan.Scan(folder);
            result["bindings"] = summary;
            if ((bool)summary["truncated"]) result["truncated"] = true;
            return result;
        }

        static bool SameMethod(MethodInfo a,MethodInfo b) => a.Equals(b) ||
            (a.DeclaringType!=null && a.DeclaringType==b.DeclaringType && a.Module==b.Module && a.MetadataToken==b.MetadataToken);

        bool Matches(MethodInfo candidate, Type receiver)
        {
            if (candidate == null || candidate.ContainsGenericParameters) return false;
            if (SameMethod(candidate,method)) return true;
            if (!method.DeclaringType.IsInterface)
                return SameMethod(candidate.GetBaseDefinition(),method);
            if (receiver == null || !method.DeclaringType.IsAssignableFrom(receiver)) return false;
            var map = receiver.GetInterfaceMap(method.DeclaringType);
            int i = Array.IndexOf(map.InterfaceMethods,method);
            return i>=0 && SameMethod(map.TargetMethods[i],candidate);
        }

        internal Map Scan(string folder)
        {
            var paths = AssetDatabase.FindAssets("t:Prefab",new[] { folder }).Select(AssetDatabase.GUIDToAssetPath)
                .Where(p=>p.EndsWith(".prefab",StringComparison.OrdinalIgnoreCase)).OrderBy(p=>p,StringComparer.Ordinal).Take(65).ToArray();
            if (paths.Length > 64) truncated = true;
            foreach (var path in paths.Take(64))
            {
                if (Exhausted()) break;
                McpCancellation.Token.ThrowIfCancellationRequested();
                var asset = AssetDatabase.LoadAssetAtPath<GameObject>(path);
                if (!asset) { skipped++; continue; }
                prefabs++;
                Walk(asset.transform,path,PrefabUtility.GetPrefabAssetType(asset)==PrefabAssetType.Variant);
            }
            for (int i=0; i<SceneManager.sceneCount && !Exhausted(); i++)
            {
                var scene = SceneManager.GetSceneAt(i);
                if (!scene.isLoaded) continue;
                if (scene.rootCount>2048) { truncated=true; continue; }
                foreach (var root in scene.GetRootGameObjects())
                {
                    if (Exhausted()) break;
                    Walk(root.transform,null,false);
                }
            }
            return new Map { ["serialized"]=bindings, ["prefabs"]=prefabs, ["objects"]=objects,
                ["skipped"]=skipped, ["truncated"]=truncated || skipped>0 || runtimeUnknown>0,
                ["runtimeRequested"]=runtime, ["runtimeRegistrations"]=registrations, ["unknownRuntimeLayouts"]=runtimeUnknown,
                ["scope"]="Top-level UnityEvent fields on MonoBehaviours in loaded scenes and imported prefabs under "+folder };
        }

        bool Exhausted()
        {
            if (objects<2048 && components<8192 && events<4096 && slots<8192 && bindings.Count<128 && registrations.Count<64) return false;
            truncated = true;
            return true;
        }

        void Walk(Transform node,string asset,bool variant,string parent="",int depth=0)
        {
            McpCancellation.Token.ThrowIfCancellationRequested();
            if (depth>64 || node.name.Length+parent.Length>1024) { truncated=true; return; }
            objects++;
            var path = parent+"/"+node.name.Replace("~","~0").Replace("/","~1");
            foreach (var component in node.GetComponents<MonoBehaviour>())
            {
                if (Exhausted()) return;
                components++;
                if (!component) { skipped++; continue; }
                Type type = component.GetType();
                if (!fields.TryGetValue(type,out var eventFields))
                {
                    var list = new List<FieldInfo>();
                    for (var t=type;t!=null && t!=typeof(MonoBehaviour);t=t.BaseType)
                        list.AddRange(t.GetFields(Declared).Where(f=>typeof(UnityEventBase).IsAssignableFrom(f.FieldType)));
                    fields.Add(type,eventFields=list.ToArray());
                }
                if (eventFields.Length==0) continue;
                using var so = new SerializedObject(component);
                foreach (var field in eventFields)
                {
                    if (Exhausted()) return;
                    events++;
                    Map Site() => new Map { ["asset"]=asset ?? node.gameObject.scene.path, ["object"]=path, ["component"]=type.FullName,
                        ["event"]=field.Name, ["variant"]=variant, ["execution"]="unobserved" };
                    using var calls = so.FindProperty(field.Name+".m_PersistentCalls.m_Calls");
                    if (calls!=null && calls.isArray)
                    {
                        for (int i=0;i<calls.arraySize && !Exhausted();i++)
                        {
                            slots++;
                            using var call = calls.GetArrayElementAtIndex(i);
                            using var name = call.FindPropertyRelative("m_MethodName");
                            if (name?.stringValue!=method.Name) continue;
                            using var target = call.FindPropertyRelative("m_Target");
                            using var mode = call.FindPropertyRelative("m_Mode");
                            using var state = call.FindPropertyRelative("m_CallState");
                            var receiver = target?.objectReferenceValue;
                            var signature = Signature(field.FieldType,mode?.intValue ?? -1,call);
                            if (!receiver || signature==null) { skipped++; continue; }
                            var bound = UnityEventBase.GetValidMethodInfo(receiver,method.Name,signature);
                            if (bound==null) { skipped++; continue; }
                            if (bound.ReturnType!=typeof(void) || !Matches(bound,receiver.GetType())) continue;
                            var entry = Site();
                            entry["index"]=i;
                            entry["propertyPath"]=call.propertyPath;
                            entry["mode"]=mode.intValue;
                            entry["callState"]=state==null ? "unknown" : ((UnityEventCallState)state.intValue).ToString();
                            entry["receiver"]=receiver.GetType().FullName;
                            entry["signature"]=bound.ToString();
                            entry["methodOverride"]=name.prefabOverride;
                            var source = PrefabUtility.GetCorrespondingObjectFromSource(component);
                            if (source) entry["sourcePrefab"]=AssetDatabase.GetAssetPath(source);
                            bindings.Add(entry);
                        }
                    }
                    if (asset==null && runtime && field.GetValue(component) is UnityEventBase evt) Runtime(evt,Site);
                }
            }
            for (int i=0; i<node.childCount && !Exhausted(); i++) Walk(node.GetChild(i),asset,variant,path,depth+1);
        }

        static Type[] Signature(Type type,int mode,SerializedProperty call)
        {
            switch (mode)
            {
                case 0:
                    for (var t=type;t!=null;t=t.BaseType)
                    {
                        if (t==typeof(UnityEvent)) return Type.EmptyTypes;
                        if (t.IsGenericType && t.Assembly==typeof(UnityEvent).Assembly &&
                            t.GetGenericTypeDefinition().FullName.StartsWith("UnityEngine.Events.UnityEvent`",StringComparison.Ordinal))
                            return t.GetGenericArguments();
                    }
                    return null;
                case 1:return Type.EmptyTypes;
                case 2:
                    using (var arg=call.FindPropertyRelative("m_Arguments.m_ObjectArgumentAssemblyTypeName"))
                    {
                        var parts=arg?.stringValue?.Split(',');
                        if (parts==null || parts[0]=="") return new[]{typeof(Object)};
                        var assembly=AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a=>parts.Length>1 && a.GetName().Name==parts[1].Trim());
                        var resolved=assembly?.GetType(parts[0],false);
                        return resolved==null ? null : new[]{resolved};
                    }
                case 3:return new[]{typeof(int)};
                case 4:return new[]{typeof(float)};
                case 5:return new[]{typeof(string)};
                case 6:return new[]{typeof(bool)};
                default:return null;
            }
        }

        static object Private(object owner,string name)
        {
            for (var type=owner?.GetType();type!=null;type=type.BaseType)
            {
                var field=type.GetField(name,Declared);
                if (field!=null) return field.GetValue(owner);
            }
            return null;
        }

        void Runtime(UnityEventBase evt,Func<Map> site)
        {
            if (!(Private(Private(evt,"m_Calls"),"m_RuntimeCalls") is IList listeners)) { runtimeUnknown++; return; }
            foreach (var listener in listeners)
            {
                if (Exhausted()) return;
                slots++;
                if (!(Private(listener,"Delegate") is Delegate handler)) { runtimeUnknown++; continue; }
                foreach (var callback in handler.GetInvocationList())
                {
                    if (Exhausted()) return;
                    if (!Matches(callback.Method,callback.Target?.GetType())) continue;
                    var row=site();
                    row["signature"]=callback.Method.ToString();
                    row["evidence"]="observedRegistration";
                    registrations.Add(row);
                }
            }
        }
    }
}
#endif
