#if UNITY_EDITOR && UNITY_MCP_HAS_TERRAIN
using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using A = UnityMCP.GraphAuthoringApi;
using Plan = UnityMCP.SceneAuthoringPlan;
using Map = System.Collections.Generic.Dictionary<string, object>;
using Object = UnityEngine.Object;

namespace UnityMCP
{
    internal static partial class SplineRoadTools
    {
        sealed class CorridorSurface
        {
            public readonly Map Report = new Map();
            readonly List<Action> writes = new List<Action>();
            public bool Changed => writes.Count > 0;
            public Object[] UndoTargets { get; }

            public CorridorSurface(Map args,TerrainData data,List<Frame> path,Vector3 local,float half,float shoulder,Rect bounds)
            {
                foreach (string flag in new[]{"clearTrees","clearDetails"})
                    A.Require(!args.ContainsKey(flag) || args[flag] is bool,flag+" requires a boolean.");
                bool paint=args.ContainsKey("paintLayer"), trees=ToolRegistry.GetBool(args,"clearTrees"), details=ToolRegistry.GetBool(args,"clearDetails");
                UndoTargets=paint ? new Object[]{data}.Concat(data.alphamapTextures).ToArray() : new Object[]{data};
                long work=0;
                float Influence(float x,float z)
                {
                    if (x<bounds.xMin || x>bounds.xMax || z<bounds.yMin || z>bounds.yMax) return 0;
                    work+=path.Count;
                    A.Require(work<=8000000,"Corridor surface sampling exceeds the work limit. Shorten the road or reduce its width.");
                    float best=0;
                    for (int i=1;i<path.Count;i++)
                    {
                        var a=path[i-1]; var b=path[i];
                        var line=new Vector2(b.P.x-a.P.x,b.P.z-a.P.z);
                        var offset=new Vector2(x-local.x-a.P.x,z-local.z-a.P.z);
                        float t=Mathf.Clamp01(Vector2.Dot(offset,line)/line.sqrMagnitude);
                        float distance=(offset-t*line).magnitude;
                        var right=Vector3.Lerp(a.R,b.R,t);
                        float deck=half*new Vector2(right.x,right.z).magnitude;
                        if (distance<=deck) return 1;
                        if (shoulder>0) best=Mathf.Max(best,1-(distance-deck)/shoulder);
                    }
                    return best;
                }
                RectInt Window(int width,int height)
                {
                    int x=Mathf.Clamp(Mathf.FloorToInt(bounds.xMin/data.size.x*width),0,width-1);
                    int z=Mathf.Clamp(Mathf.FloorToInt(bounds.yMin/data.size.z*height),0,height-1);
                    int endX=Mathf.Clamp(Mathf.CeilToInt(bounds.xMax/data.size.x*width),x+1,width);
                    int endZ=Mathf.Clamp(Mathf.CeilToInt(bounds.yMax/data.size.z*height),z+1,height);
                    return new RectInt(x,z,endX-x,endZ-z);
                }
                if (paint)
                {
                    int index=Plan.Integer(args,"paintLayer",-1,0,data.alphamapLayers-1);
                    var layer=data.terrainLayers[index];
                    A.Require(layer,"paintLayer selects an empty terrain layer.");
                    int w=data.alphamapWidth,h=data.alphamapHeight;
                    var rect=Window(w,h);
                    A.Require((long)rect.width*rect.height*data.alphamapLayers<=1048576,"Paint window exceeds one million layer samples.");
                    var values=data.GetAlphamaps(rect.x,rect.y,rect.width,rect.height);
                    string before=Grading.Fingerprint(values);
                    int painted=0;
                    for (int z=0;z<rect.height;z++)
                    for (int x=0;x<rect.width;x++)
                    {
                        float target=Influence((rect.x+x+.5f)*data.size.x/w,(rect.y+z+.5f)*data.size.z/h);
                        float old=values[z,x,index];
                        if (target-old<=1/255f) continue;
                        float scale=(1-target)/(1-old);
                        for (int k=0;k<data.alphamapLayers;k++) values[z,x,k]=k==index ? target : values[z,x,k]*scale;
                        painted++;
                    }
                    Report["paint"]=new Map {["layer"]=index,["layerId"]=ToolRegistry.GetObjectId(layer),["beforeHash"]=before,["changedTexels"]=painted};
                    if (painted>0) writes.Add(()=>data.SetAlphamaps(rect.x,rect.y,values));
                }
                if (trees)
                {
                    A.Require(data.treeInstanceCount<=250000,"Tree clearing supports up to 250000 terrain trees.");
                    var kept=new List<TreeInstance>();
                    var removed=new List<float[]>();
                    foreach (var tree in data.treeInstances)
                    {
                        if (Influence(tree.position.x*data.size.x,tree.position.z*data.size.z)<1) kept.Add(tree);
                        else removed.Add(new[]{tree.position.x,tree.position.y,tree.position.z,(float)tree.prototypeIndex,tree.widthScale,tree.heightScale,tree.rotation});
                    }
                    Report["trees"]=new Map { ["removed"]=removed.Count,["removedHash"]=Plan.Hash(new Map{["trees"]=removed}) };
                    if (removed.Count>0) writes.Add(()=>data.SetTreeInstances(kept.ToArray(),false));
                }
                if (details && data.detailPrototypes.Length>0)
                {
                    int w=data.detailWidth,h=data.detailHeight;
                    A.Require(w>0 && h>0,"Terrain detail map has no resolution.");
                    var rect=Window(w,h);
                    A.Require((long)rect.width*rect.height*data.detailPrototypes.Length<=1048576,"Detail window exceeds one million layer samples.");
                    var mask=new bool[rect.height,rect.width];
                    for (int z=0;z<rect.height;z++)
                        for (int x=0;x<rect.width;x++)
                            mask[z,x]=Influence((rect.x+x+.5f)*data.size.x/w,(rect.y+z+.5f)*data.size.z/h)>=1;
                    var changes=new List<Map>();
                    for (int i=0;i<data.detailPrototypes.Length;i++)
                    {
                        int index=i;
                        var values=data.GetDetailLayer(rect.x,rect.y,rect.width,rect.height,index);
                        string before=Grading.Fingerprint(values);
                        int cleared=0;
                        for (int z=0;z<rect.height;z++)
                            for (int x=0;x<rect.width;x++)
                                if (mask[z,x] && values[z,x]!=0) { values[z,x]=0; cleared++; }
                        changes.Add(new Map{["layer"]=index,["clearedCells"]=cleared,["beforeHash"]=before});
                        if (cleared>0) writes.Add(()=>data.SetDetailLayer(rect.x,rect.y,index,values));
                    }
                    Report["details"]=changes;
                }
            }

            public void Apply() { foreach(var write in writes) write(); }
        }
    }
}
#endif
