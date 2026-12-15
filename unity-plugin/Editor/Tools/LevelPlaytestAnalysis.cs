#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.Linq;
using System.IO;
using UnityEngine;
using UnityEngine.SceneManagement;
using A = UnityMCP.GraphAuthoringApi;
using Plan = UnityMCP.SceneAuthoringPlan;
using Map = System.Collections.Generic.Dictionary<string, object>;

namespace UnityMCP
{
    internal static partial class LevelValidationTools
    {
        sealed class VisitedCell
        {
            public Vector3Int Key;
            public readonly HashSet<string> Runs = new HashSet<string>();
            public int Samples, Visits, Reentries;
            public double Seconds, SlowSeconds, LongestStall, Distance;
            public readonly List<Map> Evidence = new List<Map>();
        }

        sealed class Landmark
        {
            public string Id;
            public Vector3 Position;
            public Transform Target;
            public int Samples, Blocked, Facing, FacingKnown, Visible;
            public Map FirstClear, FirstBlocked;
        }

        static object PlaytestAnalysis(Map args,Scene scene)
        {
            var settings=args.TryGetValue("analysis",out var options) ? Fields(options,"analysis","cellSize","eyeHeight",
                "viewConeDegrees","layerMask","slowSpeed","stallSeconds","maxGapSeconds","maxSegmentDistance","maxRows","region") : new Map();
            float size=(float)Num(settings,"cellSize",4,.25,1000), eye=(float)Num(settings,"eyeHeight",1.6,0,20);
            float cone=(float)Num(settings,"viewConeDegrees",100,1,360), cos=Mathf.Cos(cone*.5f*Mathf.Deg2Rad);
            double slow=Num(settings,"slowSpeed",.35,0,100), stall=Num(settings,"stallSeconds",1.5,.1,120);
            double gap=Num(settings,"maxGapSeconds",2,.01,120), jump=Num(settings,"maxSegmentDistance",20,.1,10000);
            int mask=Int(settings,"layerMask",Physics.DefaultRaycastLayers), maxRows=Plan.Integer(settings,"maxRows",64,1,256);
            Vector3Int Cell(Vector3 p)=>Vector3Int.FloorToInt(p/size);
            var cells=new Dictionary<Vector3Int,VisitedCell>();
            var landmarks=new List<Landmark>();
            foreach (var raw in ArrayArg(args,"landmarks",0,16))
            {
                var fields=Fields(raw,"landmark","id","targetId","position");
                var item=new Landmark { Id=Plan.Name(A.Str(fields,"id"),"landmark id") };
                A.Require(!landmarks.Any(l=>l.Id==item.Id) && fields.ContainsKey("position")!=fields.ContainsKey("targetId"),
                    "Landmarks need unique IDs and one of position or targetId.");
                if (fields.TryGetValue("targetId",out var id))
                {
                    var target=LabInputs.Id(id);
                    A.Require(target && target.scene==scene,"Select a landmark in the active scene.");
                    item.Target=target.transform; item.Position=item.Target.position;
                }
                else item.Position=Position(fields["position"]);
                landmarks.Add(item);
            }
            var physics=scene.GetPhysicsScene();
            Physics.SyncTransforms();
            var reports=new List<Map>();
            var ids=new HashSet<string>();
            int totalSamples=0;
            long totalBytes=0;
            foreach (var input in ArrayArg(args,"runs",1,8))
            {
                var run=Fields(input,"run","id","events","journey","scene");
                string id=Plan.Name(A.Str(run,"id"),"run id");
                A.Require(ids.Add(id),"Run IDs must be unique.");
                if (run.ContainsKey("scene")) A.Require(A.Str(run,"scene")==scene.path,"Recorded scene must match the active scene asset path.");
                A.Require(run.ContainsKey("events")!=run.ContainsKey("journey"),"Supply events or the exported journey folder name for each run.");
                var source=run;
                string journey=null;
                if (run.ContainsKey("journey"))
                {
                    journey=A.Str(run,"journey");
                    A.Require(journey.Length<=80 && journey.StartsWith("run-",StringComparison.Ordinal) &&
                        journey.All(c=>c=='-' || c=='_' || char.IsLetterOrDigit(c)), "journey requires the run-* directory name from a flight recorder export.");
                    string path=Path.GetFullPath(Path.Combine(Application.dataPath,".."));
                    foreach (var part in new[]{"Library","UnityMCP","Journeys",journey,"timeline.json"})
                    {
                        path=Path.Combine(path,part);
                        A.Require((File.Exists(path) || Directory.Exists(path)) && (File.GetAttributes(path)&FileAttributes.ReparsePoint)==0,
                            "Missing or redirected flight recorder export.");
                    }
                    var length=new FileInfo(path).Length;
                    totalBytes+=length;
                    A.Require(length<=10*1024*1024 && totalBytes<=32*1024*1024,"Recording file size limit exceeded.");
                    source=MiniJSON.Deserialize(File.ReadAllText(path)) as Map;
                    A.Require(source!=null && Plan.Integer(source,"version",-1,1,1)==1,"Unsupported flight recorder export version.");
                }
                var events=ArrayArg(source,"events",2,4096);
                int count=0, breaks=0, missing=0, visits=0;
                double distance=0, seconds=0, streak=0, previousMs=-1, lastEventMs=-1;
                Vector3 previousPosition=default;
                VisitedCell previous=null;
                var visited=new HashSet<Vector3Int>();
                foreach (var entry in events)
                {
                    var row=A.Obj(entry);
                    string kind=A.Str(row,"kind");
                    if (kind!="gap" && kind!="sample") continue;
                    if (kind=="gap") { previous=null; streak=0; breaks++; continue; }
                    var data=row.TryGetValue("data",out var val) ? A.Obj(val) : null;
                    A.Require(data!=null,"Sample requires data.");
                    A.Require(row.ContainsKey("ms") && row.ContainsKey("frame"),"Sample requires recorder ms and frame.");
                    double ms=Num(row,"ms",0,0,1e12);
                    A.Require(ms>=lastEventMs,"Recorded sample timestamps must be nondecreasing.");
                    lastEventMs=ms;
                    int frame=Plan.Integer(row,"frame",0,0,int.MaxValue);
                    if (!data.TryGetValue("position",out var raw))
                    { missing++; previous=null; streak=0; continue; }
                    var pos=Position(raw);
                    A.Require(++totalSamples<=8192,"Playtest analysis supports 8192 position samples per call.");
                    var key=Cell(pos);
                    if (!cells.TryGetValue(key,out var cell)) cells.Add(key,cell=new VisitedCell{Key=key});
                    count++; cell.Samples++; cell.Runs.Add(id);
                    double dt=(ms-previousMs)/1000d;
                    float moved=Vector3.Distance(pos,previousPosition);
                    if (previous!=null && (dt<=0 || dt>gap || moved>jump)) { previous=null; streak=0; breaks++; }
                    if (previous!=null)
                    {
                        seconds+=dt; distance+=moved; previous.Distance+=moved; previous.Seconds+=dt;
                        if (moved/dt<=slow)
                        {
                            streak+=dt;
                            previous.SlowSeconds+=dt;
                            previous.LongestStall=Math.Max(previous.LongestStall,streak);
                        }
                        else streak=0;
                    }
                    if (previous!=cell)
                    {
                        streak=0; cell.Visits++; visits++;
                        if (!visited.Add(key) && previous!=null) cell.Reentries++;
                        if (cell.Evidence.Count<8) cell.Evidence.Add(new Map{["run"]=id,["frame"]=frame,["ms"]=ms});
                    }
                    bool orientation=data.TryGetValue("rotation",out var rotation);
                    var q=Quaternion.identity;
                    if (orientation)
                    {
                        A.Require(SerializedEdit.TryQuaternion(rotation,Quaternion.identity,out q,out _) &&
                            LabInputs.Finite(Quaternion.Dot(q,q)) && Quaternion.Dot(q,q)>.00001f,"Invalid sample rotation.");
                        q=Quaternion.Normalize(q);
                    }
                    var origin=pos+eye*Vector3.up;
                    foreach (var l in landmarks)
                    {
                        l.Samples++;
                        var ray=l.Position-origin;
                        bool blocked=ray.magnitude>.001f && physics.Raycast(origin,ray.normalized,out var hit,ray.magnitude,mask,
                            QueryTriggerInteraction.Ignore) && !(l.Target && (hit.transform==l.Target || hit.transform.IsChildOf(l.Target)));
                        bool facing=orientation && (ray.sqrMagnitude<.000001f || Vector3.Dot(q*Vector3.forward,ray.normalized)>=cos);
                        if (orientation) l.FacingKnown++;
                        if (facing) l.Facing++;
                        if (blocked) l.Blocked++;
                        if (facing && !blocked) l.Visible++;
                        if (blocked && l.FirstBlocked==null || !blocked && l.FirstClear==null)
                        {
                            var evidence=new Map{["run"]=id,["frame"]=frame,["ms"]=ms,["position"]=V(pos)};
                            if (blocked) l.FirstBlocked=evidence; else l.FirstClear=evidence;
                        }
                    }
                    previous=cell; previousPosition=pos; previousMs=ms;
                }
                A.Require(count>=2,"Run "+id+" needs at least two recorded samples with target positions.");
                reports.Add(new Map{["id"]=id,["journey"]=journey,["sceneMatched"]=run.ContainsKey("scene"),["samples"]=count,["missingPositions"]=missing,
                    ["discontinuities"]=breaks,["observedSeconds"]=seconds,["distance"]=distance,["occupiedCells"]=visited.Count,["visits"]=visits});
            }
            Map Describe(VisitedCell c)=>new Map {["cell"]=new[]{c.Key.x,c.Key.y,c.Key.z},["center"]=V(((Vector3)c.Key+Vector3.one*.5f)*size),
                ["runs"]=c.Runs.Count,["samples"]=c.Samples,["visits"]=c.Visits,["reentries"]=c.Reentries,["seconds"]=c.Seconds,
                ["distance"]=c.Distance,["slowSeconds"]=c.SlowSeconds,["longestSlowInterval"]=c.LongestStall,["evidence"]=c.Evidence};
            var ordered=cells.Values.OrderByDescending(c=>c.Seconds).ThenByDescending(c=>c.Samples).ThenBy(c=>c.Key.x).ThenBy(c=>c.Key.y).ThenBy(c=>c.Key.z).ToList();
            var candidates=ordered.Where(c=>c.LongestStall>=stall || c.Reentries>=2).OrderByDescending(c=>c.Runs.Count)
                .ThenByDescending(c=>c.LongestStall).ThenByDescending(c=>c.Reentries).ToList();
            var result=new Map{["scene"]=scene.path,["physicsEvidence"]="current_scene_colliders",["cellSize"]=size,["runs"]=reports,
                ["occupiedCells"]=cells.Count,["cells"]=ordered.Take(maxRows).Select(Describe).ToList(),["cellsOmitted"]=Math.Max(0,cells.Count-maxRows),
                ["bottleneckCandidates"]=candidates.Take(maxRows).Select(Describe).ToList(),["candidatesOmitted"]=Math.Max(0,candidates.Count-maxRows),
                ["landmarks"]=landmarks.Select(l=>new Map{["id"]=l.Id,["position"]=V(l.Position),["samples"]=l.Samples,
                    ["clearSamples"]=l.Samples-l.Blocked,["blockedSamples"]=l.Blocked,["facingKnown"]=l.FacingKnown,["inViewCone"]=l.Facing,
                    ["clearAndFacing"]=l.Visible,["firstClear"]=l.FirstClear,["firstBlocked"]=l.FirstBlocked}).ToList()};
            if (settings.TryGetValue("region",out var region))
            {
                var bounds=Fields(region,"region","min","max");
                var min=LabInputs.Point(bounds,"min"); var max=LabInputs.Point(bounds,"max");
                A.Require(max.x>min.x && max.y>min.y && max.z>min.z && min.magnitude<=200000 && max.magnitude<=200000,
                    "Region requires bounded world-space min and max corners with positive extents.");
                var lo=Cell(min); var hi=Vector3Int.CeilToInt(max/size)-Vector3Int.one;
                long capacity=(hi.x-lo.x+1L)*(hi.y-lo.y+1L)*(hi.z-lo.z+1L);
                int occupied=cells.Keys.Count(k=>k.x>=lo.x && k.y>=lo.y && k.z>=lo.z && k.x<=hi.x && k.y<=hi.y && k.z<=hi.z);
                result["region"]=new Map{["cells"]=capacity,["occupied"]=occupied,["occupiedFraction"]=occupied/(double)capacity};
            }
            return result;
        }
    }
}
#endif
