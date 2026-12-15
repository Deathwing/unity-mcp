#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;
using A = UnityMCP.GraphAuthoringApi;
using Plan = UnityMCP.SceneAuthoringPlan;
using Map = System.Collections.Generic.Dictionary<string, object>;
using Object = UnityEngine.Object;

namespace UnityMCP
{
    internal static partial class VfxGraphTools
    {
        internal static long SdfBudget(int resolution,int triangles)
        {
            A.Require(resolution == 16 || resolution == 32 || resolution == 64, "Use SDF resolution 16, 32 or 64.");
            A.Require(triangles > 0 && triangles <= 40000, "SDF requires 1–40000 triangles.");
            // Allow space for simultaneous voxel textures, sort/prefix buffers,
            // triangle lists, readback and CPU verification, not just RHalf storage.
            long n=resolution;
            return 160*n*n*n + 256L*triangles + 4*Math.Max(30L*triangles,n*n*(long)Math.Ceiling(Math.Sqrt(triangles)));
        }

        internal static Map SdfEvidence(Texture3D texture, Vector3 center, float extent)
        {
            int n=texture.width;
            A.Require(n>=2 && n<=64 && n==texture.height && n==texture.depth && texture.isReadable,
                "Expected a readable cubic distance field.");
            var pixels=texture.GetPixels(0);
            int min=0, max=0, inside=0, surface=0, crossing=-1;
            for(int i=0;i<pixels.Length;i++)
            {
                float d=pixels[i].r;
                A.Require(!float.IsNaN(d) && !float.IsInfinity(d),"Invalid distance field voxel.");
                if(d < pixels[min].r) min=i;
                if(d > pixels[max].r) max=i;
                if(d < 0) inside++;
                if(Mathf.Abs(d)<=1f/n) surface++;
                if(i%n > 0 && d<0 && pixels[i-1].r>=0 && crossing<0) crossing=i;
            }
            A.Require(inside>0 && pixels[max].r>0 && crossing>0,
                "No resolved interior/exterior crossing. Check mesh winding and thickness or increase resolution.");
            Vector3 Point(int i) => center + extent * ((new Vector3(i%n,i/n%n,i/n/n)+Vector3.one*.5f)/n - Vector3.one*.5f);
            Map Sample(int i) => new Map { ["position"]=MeshTopologyAuthoring.V(Point(i)),
                ["normalized"]=pixels[i].r, ["localDistance"]=pixels[i].r*extent };
            float u=Mathf.InverseLerp(pixels[crossing-1].r,pixels[crossing].r,0);
            return new Map { ["inside"]=Sample(min),["outside"]=Sample(max),["insideVoxels"]=inside,
                ["nearSurfaceVoxels"]=surface, ["centerSample"]=texture.GetPixelBilinear(.5f,.5f,.5f).r,
                ["zeroCrossing"]=MeshTopologyAuthoring.V(Vector3.Lerp(Point(crossing-1),Point(crossing),u)) };
        }

        // The native baker's approximate sign passes can leave large exterior
        // islands through the center of closed, axis-aligned solids. Rasterize
        // +X ray crossings independently and retain the GPU distance magnitudes.
        internal static int ResolveSdfSigns(Mesh source,int n,Vector3 center,float extent,ushort[] values)
        {
            var flips=new bool[values.Length];
            var vertices=source.vertices;
            for(int i=0;i<vertices.Length;i++)
                vertices[i]=(vertices[i]-center)*(n/extent)+Vector3.one*(n*.5f);
            var triangles=source.triangles;
            long work=0;
            for(int t=0;t<triangles.Length;t+=3)
            {
                var a=vertices[triangles[t]];
                var b=vertices[triangles[t+1]];
                var c=vertices[triangles[t+2]];
                double by=(double)b.y-a.y, bz=(double)b.z-a.z, cy=(double)c.y-a.y, cz=(double)c.z-a.z;
                double det=by*cz-bz*cy;
                if(det==0) continue;
                int y0=Mathf.FloorToInt(Mathf.Min(a.y,b.y,c.y)), y1=Mathf.FloorToInt(Mathf.Max(a.y,b.y,c.y));
                int z0=Mathf.FloorToInt(Mathf.Min(a.z,b.z,c.z)), z1=Mathf.FloorToInt(Mathf.Max(a.z,b.z,c.z));
                work+=(long)(y1-y0+1)*(z1-z0+1);
                A.Require(work<=16000000,"SDF sign check exceeds the work limit. Lower resolution or simplify the mesh.");
                for(int z=z0;z<=z1;z++)
                for(int y=y0;y<=y1;y++)
                {
                    // Offset the rays by tiny, unequal fractions of a voxel to
                    // avoid vertex and diagonal ties on regular triangulations.
                    double py=y+.50003141-a.y, pz=z+.50007283-a.z;
                    double u=(py*cz-pz*cy)/det, v=(by*pz-bz*py)/det;
                    if(u<0 || v<0 || u+v>1) continue;
                    int x=(int)Math.Ceiling(a.x+u*((double)b.x-a.x)+v*((double)c.x-a.x)-.5);
                    A.Require(x>0 && x<n && y>=0 && y<n && z>=0 && z<n,"The input extends outside the padded SDF grid.");
                    flips[x+n*(y+n*z)]^=true;
                }
            }
            int changes=0;
            bool inside=false;
            for(int i=0;i<values.Length;i++)
            {
                inside^=flips[i];
                int magnitude=values[i]&0x7fff;
                if(magnitude!=0 && inside!=((values[i]&0x8000)!=0)) changes++;
                values[i]=(ushort)(magnitude | (inside ? 0x8000 : 0));
                if(i%n==n-1) A.Require(!inside,"Unpaired surface crossings. Check the mesh for intersections.");
            }
            return changes;
        }

#if UNITY_MCP_HAS_VFXGRAPH
        static void DisposeSdfBaker(IDisposable baker)
        {
#if UNITY_MCP_VFXGRAPH_14
            // VFX 14's Dispose unconditionally calls Destroy three times, even
            // for null materials, which Unity rejects in Edit mode. This baker
            // owns its command buffer (we pass null) and uses our scratch mesh.
            // Leave the mesh, shader and shared VFX resources to their owners.
            void Release(Object obj)
            {
                if(!obj || EditorUtility.IsPersistent(obj)) return;
                if(obj is RenderTexture rt) rt.Release();
                Object.DestroyImmediate(obj);
            }
            foreach(var field in baker.GetType().GetFields(BindingFlags.Instance|BindingFlags.NonPublic|BindingFlags.DeclaredOnly))
            {
                switch(field.GetValue(baker))
                {
                    case GraphicsBuffer buffer: buffer.Release(); break;
                    case CommandBuffer commands when field.Name=="m_Cmd": commands.Release(); break;
                    case RenderTexture texture: Release(texture); break;
                    case RenderTexture[] views when field.Name=="m_RenderTextureViews":
                        foreach(var view in views) Release(view);
                        break;
                    case Material[] materials when field.Name=="m_Material":
                        foreach(var material in materials) Release(material);
                        break;
                }
            }
            GC.SuppressFinalize(baker);
#else
            baker.Dispose();
#endif
        }

        static Texture3D DistanceField(Type bakerType, Mesh source,int n,Vector3 center,float extent,Map report)
        {
            // The package changes mesh vertex/index buffer flags. Supply an
            // isolated, packed position stream with contiguous triangle indices.
            var mesh=new Mesh { indexFormat=IndexFormat.UInt32 };
            Texture3D texture=null;
            try
            {
                mesh.vertices=source.vertices;
                mesh.triangles=source.triangles;
                var baker=(IDisposable)Activator.CreateInstance(bakerType,new object[] {
                    Vector3.one*extent,center,n,mesh,1,.5f,0f,null });
                try
                {
                    A.Call(baker,"BakeSDF");
                    var rt=(RenderTexture)A.Get(baker,"SdfTexture");
                    A.Require(rt && rt.width==n && rt.height==n && rt.volumeDepth==n &&
                        ((Vector3)A.Call(baker,"GetActualBoxSize")-Vector3.one*extent).sqrMagnitude<1e-8f,
                        "Baker returned different dimensions.");
                    var read=AsyncGPUReadback.Request(rt,0,TextureFormat.RHalf);
                    read.WaitForCompletion();
                    A.Require(!read.hasError,"SDF GPU readback failed.");
                    // GetData defaults to layer zero. Depending on the graphics
                    // backend a 3D readback can expose one layer per depth slice.
                    var values=new ushort[n*n*n];
                    A.Require(read.layerCount>0 && (long)read.layerDataSize*read.layerCount==values.Length*2L,
                        $"Unexpected SDF readback: {read.layerCount} layers of {read.layerDataSize} bytes for {n} cubed.");
                    int offset=0;
                    for(int layer=0;layer<read.layerCount;layer++)
                    {
                        var data=read.GetData<ushort>(layer);
                        for(int i=0;i<data.Length;i++) values[offset++]=data[i];
                    }
                    A.Require(offset==values.Length,"Incomplete SDF readback.");
                    report["signCorrections"]=ResolveSdfSigns(source,n,center,extent,values);
                    report["signMethod"]="meshParity";
                    texture=new Texture3D(n,n,n,TextureFormat.RHalf,false)
                        { wrapMode=TextureWrapMode.Clamp,filterMode=FilterMode.Bilinear };
                    texture.SetPixelData(values,0);
                    texture.Apply(false,false);
                }
                finally { DisposeSdfBaker(baker); }
                return texture;
            }
            catch { if(texture) Object.DestroyImmediate(texture); throw; }
            finally { Object.DestroyImmediate(mesh); }
        }

        static Map SdfGraph(string path,string texture,Vector3 center,float extent)
        {
            Map Graph(string action,Map request)
            {
                request["asset"]=path;
                var r=(Map)AuthorGraph(action,request);
                if (r.ContainsKey("error")) throw new ArgumentException("SDF graph: "+r["error"]);
                return r;
            }
            var before=Graph("get_graph",new Map());
            var nodes=((List<object>)before["nodes"]).Cast<Map>().ToList();
            string Context(string type) => (string)nodes.Single(n=>A.Str(n,"type").EndsWith("."+type,StringComparison.Ordinal))["id"];
            string init=Context("VFXBasicInitialize");
            string update=Context("VFXBasicUpdate");
            var ops=new List<object> {
                new Map { ["op"]="add_parameter",["id"]="field",["name"]="SurfaceField",["type"]="Texture3D",["value"]=texture },
                new Map { ["op"]="configure_system",["node"]=init,["space"]="Local",["bounds"]=new Map {
                    ["center"]=MeshTopologyAuthoring.V(center).Cast<object>().ToList(),
                    ["size"]=MeshTopologyAuthoring.V(Vector3.one*(extent+4)).Cast<object>().ToList() } }
            };
            void Add(string id,string type,string parent,string input)
            {
                var nodeType=VNodeTypes().Single(t=>t.FullName=="UnityEditor.VFX.Block."+type);
                var scratch=ScriptableObject.CreateInstance(nodeType);
                try
                {
                    SetSetting(scratch,"shape","SignedDistanceField");
                    var slots=SlotMap(scratch,false);
                    string Slot(string key) => slots.Single(kv=>!kv.Key.Contains("/") &&
                        string.Equals(A.Get(A.Get(kv.Value,"property"),"name").ToString(),key,StringComparison.OrdinalIgnoreCase)).Key;
                    ops.Add(new Map { ["op"]="add_node",["id"]=id,["type"]=nodeType.FullName,["parent"]=parent,
                        ["settings"]=new Map { ["shape"]="SignedDistanceField" } });
                    ops.Add(new Map { ["op"]="connect",["from"]=new Map { ["node"]="field",["slot"]="0" },
                        ["to"]=new Map { ["node"]=id,["slot"]=Slot(input) } });
                    var transform=Slot("FieldTransform");
                    for(int axis=0;axis<3;axis++)
                    {
                        ops.Add(new Map { ["op"]="set_slot",["node"]=id,["slot"]=transform+"/0/"+axis,["value"]=center[axis] });
                        ops.Add(new Map { ["op"]="set_slot",["node"]=id,["slot"]=transform+"/2/"+axis,["value"]=extent });
                    }
                }
                finally { Object.DestroyImmediate(scratch); }
            }
            Add("emission","PositionShape",init,"SDF");
            Add("collision","CollisionShape",update,"DistanceField");
            Graph("edit_graph",new Map { ["expectedSha256"]=before["sha256"],["operations"]=ops });
            var after=Graph("get_graph",new Map());
            var links=((List<object>)after["links"]).Cast<Map>().ToList();
            var models=((List<object>)after["nodes"]).Cast<Map>().ToList();
            var system=(Map)models.Single(m=>A.Str(m,"type").EndsWith(".VFXBasicInitialize",StringComparison.Ordinal))["system"];
            A.Require(Equals(system["space"],"Local"),"The generated SDF effect needs local particle space.");
            // Snapshot paths may change on reimport. Follow the saved field
            // parameter's links instead of assuming the preview IDs survived.
            var field=models.Single(m=>m["parameter"] is Map p && Equals(p["name"],"SurfaceField"));
            var parameter=(Map)field["parameter"];
            A.Require(Equals(parameter["value"],texture),"The graph lost its default SDF texture.");
            var aliases=new Map { ["field"]=field["id"] };
            foreach(var id in new[] { "emission","collision" })
            {
                string type="UnityEditor.VFX.Block."+(id=="emission" ? "PositionShape" : "CollisionShape");
                var block=models.SingleOrDefault(m=>Equals(m["type"],type) &&
                    links.Any(l=>Equals(((Map)l["from"])["node"],field["id"]) && Equals(((Map)l["to"])["node"],m["id"])));
                A.Require(block!=null && ((List<object>)block["settings"]).Cast<Map>().Any(s=>
                    Equals(s["name"],"shape") && Equals(s["value"],"SignedDistanceField")),
                    "The saved graph lost its "+id+" SDF binding.");
                aliases[id]=block["id"];
            }
            return new Map { ["asset"]=path,["sha256"]=after["sha256"],["parameter"]="SurfaceField",
                ["surfaceEmission"]=true,["collision"]=true,["space"]=system["space"],["nodes"]=aliases };
        }

        static object BakeSdf(Map args)
        {
            Texture3D texture=null;
            string graphGuid=null,textureGuid=null,graphPath=null,path=null;
            try
            {
                A.Require(Plan.Stable,"Bake in stable Edit mode.");
                A.Require(args.TryGetValue("sdf",out var raw),"Supply sdf settings.");
                var spec=Plan.Fields(raw,"sdf","source","resolution","padding","graphPath","expectedPlanHash");
                A.Require(!args.ContainsKey("overwrite"),"SDF baking requires unused paths.");
                var source=MeshTopologyAuthoring.Source(args,spec);
                var audit=MeshTopologyAuthoring.Audit(source,true,false);
                int n=Plan.Integer(spec,"resolution",32,16,64);
                long budget=SdfBudget(n,(int)audit["triangles"]);
                A.Require(budget<=96L*1024*1024,"SDF working set exceeds 96 MiB.");
                int padding=Plan.Integer(spec,"padding",2,2,n/4);
                var bounds=new Bounds(source.vertices[0],Vector3.zero);
                foreach(var p in source.vertices) bounds.Encapsulate(p);
                float extent=Mathf.Max(bounds.size.x,bounds.size.y,bounds.size.z)*n/(n-2*padding);
                A.Require(Mathf.Min(bounds.size.x,bounds.size.y,bounds.size.z)>=2*extent/n,
                    "The shortest mesh dimension must span at least two voxels.");
                if(!AuthoringAssets.TryResolveNewAssetPath(A.Str(args,"path"),".asset","path",out path,out var error)) return error;
                MeshTopologyAuthoring.Available(path);
                var type=Type.GetType("UnityEngine.VFX.SDF.MeshToSDFBaker, Unity.VisualEffectGraph.Runtime");
                if(type==null || !SystemInfo.supportsComputeShaders || !SystemInfo.supports3DTextures ||
                    !SystemInfo.supportsAsyncGPUReadback || SystemInfo.maxTexture3DSize<n || SystemInfo.graphicsDeviceType==GraphicsDeviceType.OpenGLES3 ||
                    !SystemInfo.SupportsTextureFormat(TextureFormat.RHalf) ||
                    new[] { RenderTextureFormat.RHalf,RenderTextureFormat.RFloat,RenderTextureFormat.ARGBHalf }
                        .Any(f=>!SystemInfo.SupportsRandomWriteOnRenderTextureFormat(f)))
                    return ToolError.NotSupported("SDF baking requires MeshToSDFBaker, compute shaders, 3D float textures and GPU readback.");
                string template=null;
                if(spec.ContainsKey("graphPath"))
                {
                    if(!SupportsVfxGraph()) return ToolError.NotSupported("Use an active URP or HDRP asset for an SDF graph, or omit graphPath.");
                    if(!AuthoringAssets.TryResolveNewAssetPath(A.Str(spec,"graphPath"),".vfx","graphPath",out graphPath,out error)) return error;
                    MeshTopologyAuthoring.Available(graphPath);
                    template=TemplatePaths().FirstOrDefault(p=>TemplateKey(Path.GetFileNameWithoutExtension(p))=="Simple_Loop");
                    if(template==null) return ToolError.NotSupported("The installed VFX package lacks the Simple_Loop template.");
                }
                var result=new Map { ["path"]=path,["source"]=audit,["sourceId"]=ToolRegistry.GetObjectId(source),
                    ["resolution"]=n,["padding"]=padding,["estimatedBytes"]=budget,["textureBytes"]=2L*n*n*n,
                    ["center"]=MeshTopologyAuthoring.V(bounds.center),["extent"]=extent,["voxelSize"]=extent/n,
                    ["pipeline"]=EffectMaterials.Pipeline(),["graphPath"]=graphPath,["templateHash"]=template==null ? null : A.Hash(File.ReadAllText(template)) };
                string hash=Plan.Hash(result);
                result["planHash"]=hash;
                result["applied"]=false;
                if(!spec.ContainsKey("expectedPlanHash") || ToolRegistry.GetBool(args,"dryRun")) return result;
                if(A.Str(spec,"expectedPlanHash")!=hash) return ToolError.Make("STALE_PLAN","Preview SDF baking again.",extra:result);
                texture=DistanceField(type,source,n,bounds.center,extent,result);
                texture.name=Path.GetFileNameWithoutExtension(path);
                var evidence=SdfEvidence(texture,bounds.center,extent);
                if(!AuthoringAssets.EnsureParentFolders(path,out var why)) throw new IOException(why);
                MeshTopologyAuthoring.Available(path);
                AssetDatabase.CreateAsset(texture,path);
                textureGuid=AssetDatabase.AssetPathToGUID(path);
                A.Require(AssetDatabase.Contains(texture) && textureGuid.Length>0,"SDF texture could not be saved.");
                AssetDatabase.SaveAssetIfDirty(texture);
                AssetDatabase.ImportAsset(path,ImportAssetOptions.ForceSynchronousImport|ImportAssetOptions.ForceUpdate);
                var saved=AssetDatabase.LoadAssetAtPath<Texture3D>(path);
                A.Require(saved && saved.width==n && saved.format==TextureFormat.RHalf &&
                    Plan.Hash(evidence)==Plan.Hash(SdfEvidence(saved,bounds.center,extent)),"Saved distance field changed during import.");
                result["samples"]=evidence;
                result["guid"]=textureGuid;
                if(graphPath!=null)
                {
                    if(!AuthoringAssets.EnsureParentFolders(graphPath,out why)) throw new IOException(why);
                    MeshTopologyAuthoring.Available(graphPath);
                    A.Require(AssetDatabase.CopyAsset(template,graphPath),"Could not copy VFX template.");
                    graphGuid=AssetDatabase.AssetPathToGUID(graphPath);
                    result["graph"]=SdfGraph(graphPath,path,bounds.center,extent);
                }
                result["applied"]=true;
                textureGuid=graphGuid=null;
                return result;
            }
            catch(ArgumentException e) { return ToolError.InvalidArgs(e.Message); }
            catch(Exception e) { return ToolError.Make(ToolErrorCodes.ToolException,"SDF bake: "+e.GetBaseException().Message); }
            finally
            {
                if(!string.IsNullOrEmpty(graphGuid) && AssetDatabase.AssetPathToGUID(graphPath)==graphGuid) AssetDatabase.DeleteAsset(graphPath);
                if(!string.IsNullOrEmpty(textureGuid) && AssetDatabase.AssetPathToGUID(path)==textureGuid) AssetDatabase.DeleteAsset(path);
                if(texture && !AssetDatabase.Contains(texture)) Object.DestroyImmediate(texture);
            }
        }
#endif
    }
}
#endif
