#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using UnityEditor;
using UnityEditor.Events;
using UnityEngine;
using UnityEngine.Events;
using A=UnityMCP.GraphAuthoringApi;
namespace UnityMCP
{
    internal static class TimelineSignals
    {
        internal static readonly string[] Actions={"create_signal","add_signal","update_signal","remove_signal","wire_signal","get_reactions"};
        internal static object Run(Dictionary<string,object> a,object timeline,Dictionary<string,object> tracks)
        {
            var action=A.Str(a,"action");var type=ToolRegistry.FindType("UnityEngine.Timeline.SignalAsset");A.Require(type!=null,"Signals unavailable.");
            if(action=="create_signal") {A.Require(AuthoringAssets.TryResolveNewAssetPath(A.Str(a,"signal"),".signal","signal",out var path,out var error),error!=null?error["error"].ToString():"Invalid path.");A.Require(!AuthoringAssets.Exists(path),"Signal asset exists.");var gate=MutationGate.Check(a,action,"create "+path,false);if(gate!=null)return gate;A.Require(AuthoringAssets.EnsureParentFolders(path,out var why),why);AssetDatabase.CreateAsset(ScriptableObject.CreateInstance(type),path);return new Dictionary<string,object>{{"created",path}};}
            if(action=="wire_signal"||action=="get_reactions")return Receiver(a,type);
            A.Require(tracks.TryGetValue(A.Str(a,"track"),out var track)&&track.GetType().Name=="SignalTrack","Select a SignalTrack.");
            object marker=null;if(action!="add_signal") {var index=a.ContainsKey("markerIndex")?(int)A.ConvertValue(a["markerIndex"],typeof(int)):-1;var markers=A.Items(A.Call(track,"GetMarkers"));A.Require(index>=0&&index<markers.Count,"markerIndex out of range.");marker=markers[index];A.Require(marker.GetType().Name=="SignalEmitter","Marker is not a SignalEmitter.");}
            var signal=action=="remove_signal"?null:(UnityEngine.Object)A.ConvertValue(A.Str(a,"signal"),type);var time=a.ContainsKey("time")?(double)A.ConvertValue(a["time"],typeof(double)):marker!=null?(double)A.Get(marker,"time"):0;A.Require(time>=0,"Signal time must be nonnegative.");foreach(var k in new[]{"emitOnce","retroactive"})if(a.ContainsKey(k))A.ConvertValue(a[k],typeof(bool));
            var mutation=MutationGate.Check(a,action,action+" on "+A.Str(a,"track"),action=="remove_signal");if(mutation!=null)return mutation;
            if(action=="remove_signal")A.Require((bool)A.Call(track,"DeleteMarker",marker),"Marker deletion failed.");else {if(marker==null)marker=A.Call(track,"CreateMarker",ToolRegistry.FindType("UnityEngine.Timeline.SignalEmitter"),time);A.Set(marker,"time",time);A.Set(marker,"asset",signal);foreach(var k in new[]{"emitOnce","retroactive"})if(a.ContainsKey(k))A.Set(marker,k,a[k]);EditorUtility.SetDirty((UnityEngine.Object)marker);}
            EditorUtility.SetDirty((UnityEngine.Object)timeline);EditorUtility.SetDirty((UnityEngine.Object)track);AssetDatabase.SaveAssetIfDirty((UnityEngine.Object)timeline);return new Dictionary<string,object>{{"saved",true},{"markers",DescribeMarkers(track)}};
        }
        internal static object DescribeMarkers(object track)=>A.Items(A.Call(track,"GetMarkers")).Select((m,i)=>(object)new Dictionary<string,object>{{"index",i},{"type",m.GetType().Name},{"time",A.Get(m,"time")},{"signal",m.GetType().Name=="SignalEmitter"?A.JsonValue(A.Get(m,"asset")):null}}).ToList();
        private static object Receiver(Dictionary<string,object> a,Type signalType)
        {
            var go=ToolRegistry.FindGameObject(a);A.Require(go!=null,"Receiver target not found.");var type=ToolRegistry.FindType("UnityEngine.Timeline.SignalReceiver");var receiver=go.GetComponent(type);
            if(A.Str(a,"action")=="get_reactions")return new Dictionary<string,object>{{"reactions",receiver==null?new List<object>():Enumerable.Range(0,(int)A.Call(receiver,"Count")).Select(i=>(object)new Dictionary<string,object>{{"signal",A.JsonValue(A.Call(receiver,"GetSignalAssetAtIndex",i))},{"listeners",((UnityEvent)A.Call(receiver,"GetReactionAtIndex",i)).GetPersistentEventCount()}}).ToList()}};
            var signal=(UnityEngine.Object)A.ConvertValue(A.Str(a,"signal"),signalType);A.Require(ObjectRefResolver.TryResolve(new Dictionary<string,object>{{"target",a["targetObject"]}},out var destination,out _),"Reaction target not found.");
            var method=A.Str(a,"method");var candidates=destination is GameObject targetGo?new[]{destination}.Concat(targetGo.GetComponents<Component>().Cast<UnityEngine.Object>()).ToList():new List<UnityEngine.Object>{destination};
            var dot=method.LastIndexOf('.');if(dot>0){var filter=method.Substring(0,dot);method=method.Substring(dot+1);candidates=candidates.Where(c=>c!=null&&(c.GetType().Name==filter||c.GetType().FullName==filter)).ToList();}
            var hasArg=a.TryGetValue("argument",out var argument);var argumentType=!hasArg?null:argument is bool?typeof(bool):argument is string?typeof(string):argument is long||argument is int?typeof(int):typeof(float);
            var matches=candidates.SelectMany(c=>c.GetType().GetMethods(BindingFlags.Instance|BindingFlags.Public).Where(m=>m.Name==method&&m.ReturnType==typeof(void)&&!m.IsGenericMethod&&m.GetParameters().Length==(hasArg?1:0)&&(!hasArg||m.GetParameters()[0].ParameterType==argumentType)).Select(m=>new{c,m})).ToList();A.Require(matches.Count==1,"Reaction method must match exactly one public void method (zero args or bool/int/float/string argument).");
            var found=matches[0];var evt=receiver==null?null:(UnityEvent)A.Call(receiver,"GetReaction",signal);
            if(hasArg)argument=A.ConvertValue(argument,argumentType);
            if(evt!=null)for(var i=0;i<evt.GetPersistentEventCount();i++)A.Require(evt.GetPersistentTarget(i)!=found.c||evt.GetPersistentMethodName(i)!=method,"Reaction listener already exists.");
            var gate=MutationGate.Check(a,"wire_signal","wire persistent signal reaction",false);if(gate!=null)return gate;if(receiver==null)receiver=Undo.AddComponent(go,type);Undo.RecordObject(receiver,"Wire Timeline signal");if(evt==null){evt=new UnityEvent();A.Call(receiver,"AddReaction",signal,evt);}
            if(!hasArg)UnityEventTools.AddPersistentListener(evt,(UnityAction)Delegate.CreateDelegate(typeof(UnityAction),found.c,found.m));
            else if(argumentType==typeof(bool))UnityEventTools.AddBoolPersistentListener(evt,(UnityAction<bool>)Delegate.CreateDelegate(typeof(UnityAction<bool>),found.c,found.m),(bool)argument);
            else if(argumentType==typeof(string))UnityEventTools.AddStringPersistentListener(evt,(UnityAction<string>)Delegate.CreateDelegate(typeof(UnityAction<string>),found.c,found.m),(string)argument);
            else if(argumentType==typeof(int))UnityEventTools.AddIntPersistentListener(evt,(UnityAction<int>)Delegate.CreateDelegate(typeof(UnityAction<int>),found.c,found.m),(int)A.ConvertValue(argument,typeof(int)));
            else UnityEventTools.AddFloatPersistentListener(evt,(UnityAction<float>)Delegate.CreateDelegate(typeof(UnityAction<float>),found.c,found.m),(float)A.ConvertValue(argument,typeof(float)));
            EditorUtility.SetDirty(receiver);return new Dictionary<string,object>{{"wired",true},{"object",ObjectRefResolver.Describe(receiver)},{"listenerCount",evt.GetPersistentEventCount()}};
        }
    }
}
#endif
