using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using UnityEngine.SceneManagement;
using Map = System.Collections.Generic.Dictionary<string, object>;
using Object = UnityEngine.Object;

namespace UnityMCP.Runtime
{
    internal static class PhysicsEventTrace
    {
        internal const string Description = "Trace one collider pair. start: target, other, dimension 3d|2d, seconds. read/stop/clear: session. stop can assert expect {kind,enter,stay,exit,ticks?}.";
        const int Capacity = 128;
        static Session current;
        static PlayerCommandException Invalid(string why) => new PlayerCommandException("INVALID_ARGS",why);
        static string Text(Map args,string key)
        {
            if (args.TryGetValue(key,out var v) && v is string text && !string.IsNullOrWhiteSpace(text) && text.Length<=384) return text;
            throw Invalid("Pass a nonempty "+key+" up to 384 characters.");
        }
        static int Number(Map args,string key,int min,int max,int fallback=-1)
        {
            if (!args.TryGetValue(key,out var v) && fallback>=0) return fallback;
            if (v is int || v is long || v is float || v is double)
            {
                var n=Convert.ToDouble(v);
                if (n>=min && n<=max && n==Math.Truncate(n)) return (int)n;
            }
            throw Invalid("Expected "+key+" between "+min+" and "+max+".");
        }

        static PlayerCommandException Limit() => new PlayerCommandException("PHYSICS_SCAN_INCOMPLETE","Collider search exceeds 12000 objects or 96 levels.");
        internal static GameObject Resolve(string path)
        {
            if (!path.StartsWith("/",StringComparison.Ordinal)) throw Invalid("Use absolute hierarchy paths.");
            GameObject match=null;
            var stack=new Stack<(Transform node,string parent,int depth)>();
            int count=0;
            for (int i=0;i<SceneManager.sceneCount;i++)
            {
                var scene=SceneManager.GetSceneAt(i);
                if (!scene.isLoaded) continue;
                if (scene.rootCount>12000-count) throw Limit();
                foreach (var root in scene.GetRootGameObjects()) stack.Push((root.transform,"",0));
                while (stack.Count>0)
                {
                    var (node,parent,depth)=stack.Pop();
                    if (++count>12000 || depth>96) throw Limit();
                    if (!node || !node.gameObject.activeInHierarchy) continue;
                    var name=parent+"/"+node.name.Replace("~","~0").Replace("/","~1");
                    if (name==path)
                    {
                        if (match) throw new PlayerCommandException("AMBIGUOUS_TARGET","Duplicate active path: "+path);
                        match=node.gameObject;
                    }
                    if (!path.StartsWith(name+"/",StringComparison.Ordinal)) continue;
                    if (node.childCount>12000-count-stack.Count) throw Limit();
                    for (int j=0;j<node.childCount;j++) stack.Push((node.GetChild(j),name,depth+1));
                }
            }
            if (!match) throw new PlayerCommandException("NOT_FOUND","No active object at "+path);
            return match;
        }

        static Component ColliderOf(GameObject go,string dimension)
        {
            if (dimension=="3d")
            {
#if UNITY_MCP_INSPECT_PHYSICS
                var found=go.GetComponents<Collider>();
                if (found.Length==1 && found[0].enabled) return found[0];
#else
                throw new PlayerCommandException("NOT_SUPPORTED","Requires the 3D physics module.");
#endif
            }
            else if (dimension=="2d")
            {
#if UNITY_MCP_INSPECT_PHYSICS2D
                var found=go.GetComponents<Collider2D>();
                if (found.Length==1 && found[0].enabled) return found[0];
#else
                throw new PlayerCommandException("NOT_SUPPORTED","Requires the 2D physics module.");
#endif
            }
            else throw Invalid("Choose dimension 3d or 2d.");
            throw Invalid("Each selected object must have exactly one enabled collider of that dimension.");
        }

        static bool Ready(Component component)
        {
            if (!component || !component.gameObject.activeInHierarchy) return false;
#if UNITY_MCP_INSPECT_PHYSICS
            if (component is Collider a) return a.enabled && Physics.simulationMode==SimulationMode.FixedUpdate &&
                (!a.attachedRigidbody || a.attachedRigidbody.gameObject==a.gameObject);
#endif
#if UNITY_MCP_INSPECT_PHYSICS2D
            if (component is Collider2D b) return b.enabled && Physics2D.simulationMode==SimulationMode2D.FixedUpdate &&
                (!b.attachedRigidbody || (b.attachedRigidbody.gameObject==b.gameObject && b.attachedRigidbody.simulated));
#endif
            return false;
        }

        // A trigger callback identifies only the other collider. For an actor
        // with compound shapes the local shape could not be established.
        static bool Single(Component owner)
        {
            int visited=0;
            var nodes=new Stack<Transform>();
            nodes.Push(owner.transform);
            while (nodes.Count>0)
            {
                var node=nodes.Pop();
                if (++visited>2048 || node.childCount>2048-visited-nodes.Count) return false;
#if UNITY_MCP_INSPECT_PHYSICS
                if (owner is Collider && node.GetComponents<Collider>().Any(c=>c!=owner)) return false;
#endif
#if UNITY_MCP_INSPECT_PHYSICS2D
                if (owner is Collider2D && node.GetComponents<Collider2D>().Any(c=>c!=owner)) return false;
#endif
                for (int i=0;i<node.childCount;i++) nodes.Push(node.GetChild(i));
            }
            return true;
        }

        internal sealed class Session
        {
            internal readonly string Id=Guid.NewGuid().ToString("N");
            readonly Queue<Map> rows=new Queue<Map>(Capacity);
            readonly Func<double> clock;
            readonly double deadline;
            readonly Map pair;
            readonly string targetId,otherId;
            Component target,other;
            internal PhysicsTraceObserver Observer;
            internal string Reason { get; private set; }
            int seq,tick;
            bool uncertain;

            internal Session(Map pair,Component target,Component other,int seconds,Func<double> clock)
            {
                this.pair=pair; this.target=target; this.other=other;
                targetId=(string)pair["targetId"]; otherId=(string)pair["otherId"];
                this.clock=clock; deadline=clock()+seconds;
            }

            internal void Check()
            {
                if (Reason!=null) return;
                if (clock()>=deadline) Stop("expired");
                else if (!Observer || !Observer.isActiveAndEnabled || !Ready(target) || !Ready(other)) Stop("detached");
            }
            internal void Advance() { if (Reason==null) tick++; }
            internal void Observe(Component hit,string kind,string phase)
            {
                if (Reason!=null || clock()>=deadline || !hit || hit!=other) return;
                if (!Ready(target) || !Ready(other) || tick==0 || !Time.inFixedTimeStep) uncertain=true;
                Record(kind,phase);
            }
            internal void Record(string kind,string phase)
            {
                if (Reason!=null || clock()>=deadline) return;
                if (rows.Count==Capacity) rows.Dequeue();
                var row=new Map { ["seq"]=++seq,["tick"]=tick,["frame"]=Time.frameCount,
                    ["fixedTime"]=Time.fixedTimeAsDouble,["kind"]=kind,["phase"]=phase,
                    ["targetId"]=targetId,["otherId"]=otherId };
                rows.Enqueue(row);
                PlayerFlightRecorder.Physics(row);
            }
            internal void Stop(string reason)
            {
                if (Reason!=null) return;
                Reason=reason;
                PlayerBridge.Tick-=Check;
                target=other=null;
                if (Observer)
                {
                    Observer.Trace=null;
                    if (Application.isPlaying) Object.Destroy(Observer);
                    else Object.DestroyImmediate(Observer);
                    Observer=null;
                }
            }
            internal Map Status()
            {
                var result=new Map(pair) { ["session"]=Id,["active"]=Reason==null,["lastSeq"]=seq,
                    ["dropped"]=seq-rows.Count,["capacity"]=Capacity,["ticks"]=tick,
                    ["uncertain"]=uncertain,["stopReason"]=Reason };
                return result;
            }
            internal Map Read(int after,int limit)
            {
                if (after>seq) throw Invalid("afterSeq exceeds lastSeq.");
                var result=Status();
                var entries=rows.Where(r=>(int)r["seq"]>after).Take(limit).ToArray();
                int next=entries.Length==0 ? after : (int)entries.Last()["seq"];
                result["entries"]=entries;
                result["nextAfterSeq"]=next;
                result["more"]=next<seq;
                result["missed"]=Math.Max(0,seq-rows.Count-after);
                return result;
            }
            internal Map Finish(Map expect)
            {
                if (expect==null) { Stop("stopped"); return Status(); }
                if (expect.Keys.Any(k=>k!="kind" && k!="enter" && k!="stay" && k!="exit" && k!="ticks"))
                    throw Invalid("Unexpected physics assertion field.");
                var kind=Text(expect,"kind");
                if (kind!="collision" && kind!="trigger") throw Invalid("Use kind collision or trigger.");
                int enter=Number(expect,"enter",0,Capacity),stay=Number(expect,"stay",0,Capacity),exit=Number(expect,"exit",0,Capacity);
                int? ticks=expect.ContainsKey("ticks") ? (int?)Number(expect,"ticks",0,int.MaxValue) : null;
                if (ticks.HasValue && (enter!=1 || exit!=1)) throw Invalid("ticks requires one enter and one exit.");
                if (target && other && (!Single(target) || !Single(other))) uncertain=true;
                Stop("stopped");
                var selected=rows.Where(r=>(string)r["kind"]==kind).ToArray();
                int Count(string p)=>selected.Count(r=>(string)r["phase"]==p);
                int a=Count("enter"),b=Count("stay"),c=Count("exit");
                int? elapsed=a==1 && c==1 && (string)selected.First()["phase"]=="enter" && (string)selected.Last()["phase"]=="exit" ?
                    (int?)((int)selected.Last()["tick"]-(int)selected.First()["tick"]) : null;
                var result=Status();
                bool passed=a==enter && b==stay && c==exit && (!ticks.HasValue || ticks==elapsed);
                result["assertion"]=new Map { ["kind"]=kind,["enter"]=a,["stay"]=b,["exit"]=c,["ticks"]=elapsed,
                    ["status"]=seq>rows.Count || uncertain || Reason!="stopped" || tick==0 ? "inconclusive" : passed ? "passed" : "failed" };
                return result;
            }
        }

        internal static void Tick() => current?.Check();
        internal static void Reset()
        {
            current?.Stop("reset");
            current=null;
            PlayerBridge.Stopping-=Reset;
        }
        internal static object Command(Map args)
        {
            Tick();
            var action=Text(args,"action");
            foreach (var key in args.Keys)
            {
                if (key=="action" || key==PlayerArgs.TimeoutKey) continue;
                if (action=="start" && (key=="target" || key=="other" || key=="dimension" || key=="seconds")) continue;
                if (action!="start" && key=="session") continue;
                if (action=="read" && (key=="afterSeq" || key=="limit")) continue;
                if (action=="stop" && key=="expect") continue;
                throw Invalid("Unexpected argument for physics trace action.");
            }
            if (action=="start")
            {
                if (current!=null && current.Reason==null) throw new PlayerCommandException("TRACE_BUSY","Stop the active physics trace first.");
                var target=Text(args,"target"); var other=Text(args,"other"); var dimension=Text(args,"dimension");
                var seconds=Number(args,"seconds",1,120,30);
                if (!Application.isPlaying) throw new PlayerCommandException("PLAY_MODE_REQUIRED","Trace physics only in Play Mode or a development player.");
                var a=ColliderOf(Resolve(target),dimension);
                var b=ColliderOf(Resolve(other),dimension);
                if (a==b || !Ready(a) || !Ready(b) || !Single(a) || !Single(b))
                    throw Invalid("Select distinct active single-collider objects with fixed-update simulation and any body on the same object.");
                var pair=new Map { ["target"]=target,["other"]=other,["dimension"]=dimension,
                    ["targetId"]=JsonValue.ObjectId(a.gameObject),["otherId"]=JsonValue.ObjectId(b.gameObject),
                    ["targetCollider"]=JsonValue.ObjectId(a),["otherCollider"]=JsonValue.ObjectId(b) };
                var session=new Session(pair,a,b,seconds,()=>Time.realtimeSinceStartupAsDouble);
                try
                {
                    session.Observer=a.gameObject.AddComponent<PhysicsTraceObserver>();
                    session.Observer.Trace=session;
                    session.Observer.hideFlags=HideFlags.HideInInspector;
                }
                catch { session.Stop("failed"); throw; }
                Reset();
                current=session;
                PlayerBridge.Tick+=session.Check;
                PlayerBridge.Stopping+=Reset;
                return session.Status();
            }
            if (action!="read" && action!="stop" && action!="clear") throw Invalid("Use start, read, stop or clear.");
            var id=Text(args,"session");
            if (current==null || current.Id!=id) throw new PlayerCommandException("TRACE_SESSION_MISMATCH","No matching physics trace.");
            if (action=="read") return current.Read(Number(args,"afterSeq",0,int.MaxValue,0),Number(args,"limit",1,32,16));
            if (action=="stop")
            {
                if (args.TryGetValue("expect",out var raw) && !(raw is Map)) throw Invalid("expect requires an object.");
                return current.Finish(raw as Map);
            }
            Reset();
            return new Map { ["cleared"]=true };
        }
    }
}
