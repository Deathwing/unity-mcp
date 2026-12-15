#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.Linq;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;
using Map = System.Collections.Generic.Dictionary<string, object>;
using A = UnityMCP.GraphAuthoringApi;
using Plan = UnityMCP.SceneAuthoringPlan;
using Object = UnityEngine.Object;

namespace UnityMCP
{
    internal static partial class MeshTopologyAuthoring
    {
        internal static float[] V(Vector3 p) => new[] { p.x,p.y,p.z };
        static bool Finite(float f) => !float.IsNaN(f) && !float.IsInfinity(f);
        static bool Finite(Vector3 v) => Finite(v.x) && Finite(v.y) && Finite(v.z);

        internal static void Available(string path)
        {
            A.Require(!AuthoringAssets.Exists(path) && !File.Exists(path + ".meta") && !Directory.Exists(path) &&
                string.IsNullOrEmpty(AssetDatabase.AssetPathToGUID(path, AssetPathToGUIDOptions.OnlyExistingAssets)),
                "Choose a new asset path without an existing asset or meta file.");
        }

        // Match coincident vertices across split UV and normal seams. Each
        // undirected edge needs two opposite uses; each vertex needs one fan.
        internal static Map Audit(Mesh mesh, bool closed, bool attributes, bool box = false)
        {
            A.Require(mesh && mesh.isReadable && mesh.vertexCount >= 3 && mesh.vertexCount <= 120000 &&
                mesh.subMeshCount >= 1 && mesh.subMeshCount <= 32, "Use a readable mesh with up to 120000 vertices and 32 submeshes.");
            int count = 0;
            for (int i=0;i<mesh.subMeshCount;i++)
            {
                A.Require(mesh.GetTopology(i) == MeshTopologyType && mesh.GetIndexCount(i) > 0 && mesh.GetIndexCount(i) <= 120000,
                    "Use populated triangle submeshes.");
                count += (int)mesh.GetIndexCount(i);
            }
            A.Require(count <= 120000, "Limit the source to 40000 triangles.");
            var vertices = mesh.vertices;
            var normals = mesh.normals;
            var uv = mesh.uv;
            A.Require(vertices.All(p => Finite(p) && p.magnitude < 100000), "Invalid or oversized local coordinates.");
            var bounds = new Bounds(vertices[0],Vector3.zero);
            foreach (var p in vertices) bounds.Encapsulate(p);
            var ids = new Dictionary<Vector3,int>();
            var edges = new Dictionary<(int,int),int>();
            var links = new Dictionary<int,Dictionary<int,int>>();
            int Index(Vector3 p)
            {
                if (!ids.TryGetValue(p,out var i)) ids.Add(p,i=ids.Count);
                return i;
            }
            void Edge(int a, int b, int c)
            {
                var key = (Math.Min(a,b),Math.Max(a,b));
                edges.TryGetValue(key,out var uses);
                int sense = a < b ? 1 : -1;
                A.Require(uses == 0 || uses == -sense, "Non-manifold edge or inconsistent face winding.");
                edges[key] = uses == 0 ? sense : 2;
                if (!links.TryGetValue(a,out var ring)) links.Add(a,ring=new Dictionary<int,int>());
                ring.Add(b,c);
            }
            double volume = 0;
            bool normalOk = normals.Length == vertices.Length, uvOk = uv.Length == vertices.Length;
            using (var buffer = new MemoryStream())
            using (var w = new BinaryWriter(buffer))
            using (var sha = SHA256.Create())
            {
                void Write(Vector3 v) { w.Write(v.x); w.Write(v.y); w.Write(v.z); }
                w.Write(vertices.Length);
                foreach(var v in vertices) Write(v);
                w.Write(normals.Length);
                foreach(var n in normals) Write(n);
                w.Write(uv.Length);
                foreach(var u in uv) { w.Write(u.x); w.Write(u.y); }
                for (int slot=0;slot<mesh.subMeshCount;slot++)
                {
                    var indices = mesh.GetTriangles(slot);
                    w.Write(indices.Length);
                    foreach(var index in indices) w.Write(index);
                    for (int i=0;i<indices.Length;i+=3)
                    {
                        int ia=indices[i],ib=indices[i+1],ic=indices[i+2];
                        var a=vertices[ia]; var b=vertices[ib]; var c=vertices[ic];
                        var cross=Vector3.Cross(b-a,c-a);
                        A.Require(Finite(cross) && cross.sqrMagnitude > 1e-14f, "Degenerate or invalid triangle.");
                        if (box)
                        {
                            bool plane = false;
                            for (int k=0;k<3;k++) plane |= a[k] == b[k] && b[k] == c[k] &&
                                (a[k] == bounds.min[k] || a[k] == bounds.max[k]);
                            A.Require(plane,"This operation requires an axis-aligned solid box in mesh-local coordinates.");
                        }
                        int x=Index(a),y=Index(b),z=Index(c);
                        Edge(x,y,z); Edge(y,z,x); Edge(z,x,y);
                        volume += Vector3.Dot(a-bounds.center,cross)/6.0;
                        if (normalOk) normalOk = Vector3.Dot(cross,normals[ia]) > 0 && Vector3.Dot(cross,normals[ib]) > 0 &&
                            Vector3.Dot(cross,normals[ic]) > 0;
                        if (uvOk)
                        {
                            var u=uv[ib]-uv[ia]; var v=uv[ic]-uv[ia];
                            float area = u.x*v.y-u.y*v.x;
                            uvOk = Finite(area) && Mathf.Abs(area) > 1e-9f;
                        }
                    }
                }
                int boundary=edges.Values.Count(n => n!=2);
                if (closed)
                {
                    A.Require(boundary == 0 && volume > 0,"Use a closed outward-facing mesh with positive volume.");
                    foreach (var ring in links.Values)
                    {
                        int start=ring.Keys.First(), current=start, n=0;
                        do {
                            A.Require(ring.TryGetValue(current,out current) && ++n <= ring.Count,"Disconnected vertex fan.");
                        } while(current != start);
                        A.Require(n == ring.Count,"Non-manifold vertex shared by disconnected fans.");
                    }
                }
                if (box)
                {
                    var size=bounds.size;
                    float expected=size.x*size.y*size.z;
                    A.Require(Math.Abs(volume-expected) < .00001*expected,"Source does not fill the box.");
                }
                normalOk &= normals.All(n => Finite(n) && Mathf.Abs(n.sqrMagnitude-1)<.002f);
                A.Require(!attributes || (normalOk && uvOk), "Invalid output normals or UV triangles.");
                return new Map { ["vertices"]=vertices.Length, ["triangles"]=count/3, ["submeshes"]=mesh.subMeshCount,
                    ["edges"]=edges.Count, ["boundaryEdges"]=boundary, ["volume"]=volume, ["normalsValid"]=normalOk,
                    ["uvValid"]=uvOk, ["center"]=V(bounds.center), ["size"]=V(bounds.size),
                    ["meshHash"]=BitConverter.ToString(sha.ComputeHash(buffer.ToArray())).Replace("-","").ToLowerInvariant() };
            }
        }

        const UnityEngine.MeshTopology MeshTopologyType = UnityEngine.MeshTopology.Triangles;

        internal static Mesh Source(Map args, Map options)
        {
            A.Require(!(args.ContainsKey("target") && options.ContainsKey("source")), "Choose target or source.");
            if (options.ContainsKey("source"))
            {
                var path = A.Str(options,"source");
                A.Require(path.StartsWith("Assets/",StringComparison.Ordinal) && !path.Contains("..") &&
                    path.EndsWith(".asset",StringComparison.OrdinalIgnoreCase), "Use an Assets/*.asset Mesh source.");
                var asset=AssetDatabase.LoadMainAssetAtPath(path) as Mesh;
                A.Require(asset,"Mesh asset not found.");
                return asset;
            }
            A.Require(args.ContainsKey("target"),"Select a static MeshFilter target or Mesh source asset.");
            var go=Plan.SceneObject(args["target"]);
            var mf=go.GetComponent<MeshFilter>();
            A.Require(mf && mf.sharedMesh,"Select a GameObject with a MeshFilter.");
            return mf.sharedMesh;
        }

        static Map Capabilities()
        {
            var csg=Type.GetType("UnityEngine.ProBuilder.Csg.CSG, Unity.ProBuilder.Csg");
            return new Map { ["operations"]=new[] { "inspect","opening","bevel","subdivide","bridge","export" },
                ["proBuilder"]=Type.GetType("UnityEngine.ProBuilder.ProBuilderMesh, Unity.ProBuilder")!=null,
                ["booleanBackend"]=csg?.GetMethod("Subtract",BindingFlags.Public | BindingFlags.Static,null,
                    new[] { typeof(GameObject),typeof(GameObject) },null)!=null, ["generalBoolean"]=false };
        }

        internal static object Run(Map args)
        {
            Mesh created = null;
            try
            {
                A.Require(Plan.Stable && PrefabStageUtility.GetCurrentPrefabStage() == null,"Use stable Edit mode outside Prefab Mode.");
                A.Require(args.TryGetValue("topology",out var raw),"Supply topology with an op.");
                var spec=Plan.Fields(raw,"topology","op","source","path","expectedPlanHash","width","height","offset","sill","bevel","first","second");
                string op=A.Str(spec,"op");
                if(op=="status") return Capabilities();
                bool box=op=="opening" || op=="bevel";
                A.Require(box || op=="inspect" || op=="subdivide" || op=="bridge" || op=="export","Unknown topology op.");
                A.Require(!args.ContainsKey("rotation") && !args.ContainsKey("instanceId"),
                    "Use a MeshFilter target and local mesh coordinates. Rotate the new placement separately.");
                foreach (var key in new[] { "width","height","offset","sill","bevel","first","second" })
                    if (spec.ContainsKey(key))
                        A.Require(key=="first" || key=="second" ? op=="bridge" : key=="bevel" ? box : op=="opening",
                            $"{key} is not valid for {op}.");
                var result=new Map { ["op"]=op };
                Mesh source=null;
                Bounds bounds;
                if (args.ContainsKey("size"))
                {
                    A.Require(box && !args.ContainsKey("target") && !spec.ContainsKey("source"),"size is for new boxes only.");
                    var size=Plan.List(args,"size",3,3);
                    A.Require(size.All(v => !(v is string) && SerializedEdit.TryDouble(v,out var n) && n>=.01 && n<=1000),
                        "Supply three box dimensions in [0.01,1000].");
                    bounds=new Bounds(Vector3.zero,new Vector3(Convert.ToSingle(size[0]),Convert.ToSingle(size[1]),Convert.ToSingle(size[2])));
                }
                else
                {
                    source=Source(args,spec);
                    var audit=Audit(source,op!="bridge",false,box);
                    if(op=="inspect") return audit;
                    result["source"]=audit;
                    result["sourceId"]=ToolRegistry.GetObjectId(source);
                    if (op=="export") result["sourceDataHash"]=A.Hash(EditorJsonUtility.ToJson(source));
                    bounds=new Bounds(source.vertices[0],Vector3.zero);
                    foreach(var p in source.vertices) bounds.Encapsulate(p);
                }
                if(!AuthoringAssets.TryResolveNewAssetPath(A.Str(spec,"path"),".asset","topology.path",out var path,out var error)) return error;
                Available(path);
                if(op=="opening") created=Opening(spec,bounds,result);
                else if(op=="bevel") created=Bevel(bounds,spec);
                else if(op=="export") created=Object.Instantiate(source);
                else created=Rebuild(source,spec,op=="bridge");
                created.name=Path.GetFileNameWithoutExtension(path);
                result["mesh"]=Audit(created,true,true);
                result["path"]=path;
                bool place=args.ContainsKey("name");
                A.Require(place || !args.ContainsKey("position"), "Supply name to place the resulting mesh at a position.");
                var scene=SceneManager.GetActiveScene();
                Material trim=null;
                Vector3 position=Vector3.zero;
                if (place)
                {
                    string name=Plan.Name(args["name"],"name");
                    A.Require(scene.IsValid() && scene.isLoaded && !EditorSceneManager.IsPreviewScene(scene) &&
                        !Plan.ChildNamed(scene,null,name),"Choose an unused root name in a loaded scene.");
                    if (args.ContainsKey("position"))
                    {
                        var v=Plan.List(args,"position",3,3);
                        A.Require(v.All(x=>!(x is string) && SerializedEdit.TryDouble(x,out var f) && Math.Abs(f)<=100000),"Invalid position.");
                        position=new Vector3(Convert.ToSingle(v[0]),Convert.ToSingle(v[1]),Convert.ToSingle(v[2]));
                    }
                    result["name"]=name;
                    result["position"]=V(position);
                    result["scene"]=scene.handle;
                }
                if(args.ContainsKey("materialAssetPath"))
                {
                    string materialPath=A.Str(args,"materialAssetPath");
                    trim=AssetDatabase.LoadAssetAtPath<Material>(materialPath);
                    A.Require(trim && place && created.subMeshCount>1,"Assign a trim material to a named multi-slot result.");
                    result["trim"]=materialPath;
                    result["trimHash"]=AssetDatabase.GetAssetDependencyHash(materialPath).ToString();
                }
                string hash=Plan.Hash(result);
                result["planHash"]=hash;
                result["applied"]=false;
                if (!spec.ContainsKey("expectedPlanHash") || ToolRegistry.GetBool(args,"dryRun")) return result;
                if (A.Str(spec,"expectedPlanHash")!=hash)
                    return ToolError.Make("STALE_PLAN","Preview the mesh again.",extra:result);
                if(!AuthoringAssets.EnsureParentFolders(path,out var why)) throw new IOException(why);
                Available(path);
                AssetDatabase.CreateAsset(created,path);
                A.Require(AssetDatabase.Contains(created) && AssetDatabase.GetAssetPath(created)==path,"Could not create mesh.");
                try
                {
                    AssetDatabase.SaveAssetIfDirty(created);
                    var saved=AssetDatabase.LoadAssetAtPath<Mesh>(path);
                    A.Require(Equals(Audit(saved,true,true)["meshHash"],((Map)result["mesh"])["meshHash"]),"Saved mesh differs from preview.");
                    if(place) Plan.WithUndo("Place authored mesh",() => {
                        var go=Plan.Create((string)result["name"],scene,null,"Place authored mesh");
                        go.transform.position=position;
                        Undo.AddComponent<MeshFilter>(go).sharedMesh=saved;
                        var renderer=Undo.AddComponent<MeshRenderer>(go);
                        var pipeline=GraphicsSettings.currentRenderPipeline;
                        var template=pipeline ? pipeline.defaultMaterial : AssetDatabase.GetBuiltinExtraResource<Material>("Default-Material.mat");
                        A.Require(template,"No default render material.");
                        var materials=Enumerable.Repeat(template,saved.subMeshCount).ToArray();
                        if(saved.subMeshCount>1)
                        {
                            if(!trim)
                            {
                                trim=new Material(template) { name="Opening trim",color=new Color(.32f,.38f,.46f) };
                                Undo.RegisterCreatedObjectUndo(trim,"Place authored mesh");
                            }
                            materials[materials.Length-1]=trim;
                        }
                        renderer.sharedMaterials=materials;
                        Undo.AddComponent<MeshCollider>(go).sharedMesh=saved;
                        result["instanceId"]=ToolRegistry.GetObjectId(go);
                        EditorSceneManager.MarkSceneDirty(scene);
                    });
                    result["applied"]=true;
                    result["guid"]=AssetDatabase.AssetPathToGUID(path);
                    return result;
                }
                catch { if(AssetDatabase.LoadMainAssetAtPath(path)==created) AssetDatabase.DeleteAsset(path); throw; }
            }
            catch(ArgumentException e) { return ToolError.InvalidArgs(e.Message); }
            catch(Exception e) { return ToolError.Make(ToolErrorCodes.ToolException,e.Message); }
            finally { if(created && !AssetDatabase.Contains(created)) Object.DestroyImmediate(created); }
        }
    }
}
#endif
