#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using Map=System.Collections.Generic.Dictionary<string,object>;
using Object=UnityEngine.Object;

namespace UnityMCP
{
    internal static class AssetPipelineTools
    {
        static float[] V(Vector3 p)=>new[]{p.x,p.y,p.z};
        static bool Bool(Map args,string key)
        {
            if (!args.TryGetValue(key,out var value) || !(value is bool b)) throw new ArgumentException(key+" requires a boolean.");
            return b;
        }
        internal static Map Geometry(Mesh mesh)
        {
            long triangles=0,otherIndices=0;
            for (int i=0;i<mesh.subMeshCount;i++)
            {
                if (mesh.GetTopology(i)==MeshTopology.Triangles) triangles+=mesh.GetIndexCount(i)/3;
                else otherIndices+=mesh.GetIndexCount(i);
            }
            var report=new Map { ["name"]=mesh.name, ["vertices"]=mesh.vertexCount, ["triangles"]=triangles, ["nonTriangleIndices"]=otherIndices,
                ["submeshes"]=mesh.subMeshCount, ["boundsCenter"]=V(mesh.bounds.center), ["boundsSize"]=V(mesh.bounds.size),
                ["readable"]=mesh.isReadable, ["hasNormals"]=mesh.HasVertexAttribute(UnityEngine.Rendering.VertexAttribute.Normal),
                ["hasUv0"]=mesh.HasVertexAttribute(UnityEngine.Rendering.VertexAttribute.TexCoord0) };
            if(mesh.isReadable && mesh.vertexCount<=250000)
            {
                int bad=0;
                foreach(var v in mesh.vertices)
                    if(float.IsNaN(v.x)||float.IsNaN(v.y)||float.IsNaN(v.z)||float.IsInfinity(v.x)||float.IsInfinity(v.y)||float.IsInfinity(v.z)) bad++;
                report["nonFiniteVertices"]=bad;
            }
            return report;
        }
        static string ReadPath(Map args)
        {
            var path=ToolRegistry.GetString(args,"path");
            if (string.IsNullOrWhiteSpace(path) || !path.StartsWith("Assets/",StringComparison.Ordinal) || path.Contains("..") || !File.Exists(path))
                throw new ArgumentException("Expected an existing Assets/ path.");
            return path;
        }

        static object Model(Map args,bool apply)
        {
            string path=ReadPath(args);
            if(!ProjectPathResolver.TryResolveExistingFileForWrite(path,out _,out path,out _,out var why)) throw new ArgumentException(why);
            var importer=AssetImporter.GetAtPath(path) as ModelImporter;
            if(!importer) throw new ArgumentException("Expected an asset with ModelImporter.");
            var settings=SceneAuthoringPlan.Fields(args.TryGetValue("settings",out var raw)?raw:null,"settings","isReadable","generateSecondaryUV","importBlendShapes");
            if(settings.Count==0) throw new ArgumentException("Choose at least one model import setting.");
            var before=new Map { ["isReadable"]=importer.isReadable,["generateSecondaryUV"]=importer.generateSecondaryUV,["importBlendShapes"]=importer.importBlendShapes };
            var after=new Map(before);
            foreach(string key in settings.Keys) after[key]=Bool(settings,key);
            var plan=new Map { ["operation"]="modelImport",["path"]=path,["dependencyHash"]=AssetDatabase.GetAssetDependencyHash(path).ToString(),["before"]=before,["after"]=after };
            return ReviewedAssetOutput.Review(args,plan,apply,report=>{
                if(before.All(kv=>Equals(after[kv.Key],kv.Value))) return ToolError.Make("NO_CHANGE","Model import settings already match.",extra:report);
                var backup=ReviewedAssetOutput.Checkpoint(path,"Model import preparation");
                if(backup.ContainsKey("error")) return backup;
                report["checkpoint"]=backup["checkpoint"];
                try
                {
                    importer.isReadable=(bool)after["isReadable"]; importer.generateSecondaryUV=(bool)after["generateSecondaryUV"]; importer.importBlendShapes=(bool)after["importBlendShapes"];
                    importer.SaveAndReimport();
                    var saved=AssetImporter.GetAtPath(path) as ModelImporter;
                    if (!saved || saved.isReadable!=(bool)after["isReadable"] || saved.generateSecondaryUV!=(bool)after["generateSecondaryUV"] || saved.importBlendShapes!=(bool)after["importBlendShapes"])
                        throw new InvalidOperationException("Reimport did not retain the requested model settings.");
                    report["applied"]=true; report["meshCount"]=AssetDatabase.LoadAllAssetsAtPath(path).OfType<Mesh>().Count();
                    return report;
                }
                catch(Exception e)
                {
                    report["recovery"]=AssetCheckpointTools.Run(new Map{["action"]="restore",["confirm"]=true,["checkpoint"]=backup["checkpoint"]});
                    return ToolError.Make("IMPORT_FAILED",e.Message,extra:report);
                }
            });
        }

        internal static Color32[] Pack(Color32[][] layers,int length)
        {
            var output=new Color32[length];
            for(int i=0;i<length;i++) output[i]=new Color32(layers[0]?[i].r??0,layers[1]?[i].r??0,layers[2]?[i].r??0,layers[3]?[i].r??255);
            return output;
        }
        static object Channels(Map args,bool apply)
        {
            var path=ReviewedAssetOutput.NewPath(args,".png",out var full);
            var channels=SceneAuthoringPlan.Fields(args.TryGetValue("channels",out var raw)?raw:null,"channels","r","g","b","a");
            if(channels.Count==0) throw new ArgumentException("Specify at least one input channel.");
            string[] keys={"r","g","b","a"};
            var textures=new Texture2D[4];
            var inputs=new Map();
            int width=0,height=0;
            for(int i=0;i<keys.Length;i++)
            {
                if(!channels.TryGetValue(keys[i],out var value)) continue;
                if (!(value is string src) || !src.StartsWith("Assets/",StringComparison.Ordinal)) throw new ArgumentException("Channels require Assets/ texture paths.");
                var texture=AssetDatabase.LoadAssetAtPath<Texture2D>(src);
                if(!texture || !texture.isReadable) throw new ArgumentException(src+" must be a readable Texture2D.");
                if(texture.width>2048 || texture.height>2048) throw new ArgumentException("Maximum channel packing dimensions are 2048 × 2048.");
                if(width!=0 && (width!=texture.width || height!=texture.height)) throw new ArgumentException("All source dimensions must match.");
                width=texture.width; height=texture.height; textures[i]=texture;
                inputs[keys[i]]=new Map { ["path"]=src, ["hash"]=AssetDatabase.GetAssetDependencyHash(src).ToString() };
            }
            var plan=new Map{["operation"]="packChannels",["path"]=path,["channels"]=inputs,["width"]=width,["height"]=height};
            return ReviewedAssetOutput.Review(args,plan,apply,report=>{
                var texture=new Texture2D(width,height,TextureFormat.RGBA32,false,true);
                byte[] png;
                try
                {
                    var layers=textures.Select(t=>t?t.GetPixels32():null).ToArray();
                    texture.SetPixels32(Pack(layers,width*height)); texture.Apply();
                    png=texture.EncodeToPNG();
                }
                finally{ Object.DestroyImmediate(texture); }
                return ReviewedAssetOutput.Create(full,path,png,report,()=>{
                    var importer=AssetImporter.GetAtPath(path) as TextureImporter;
                    if(!importer) throw new InvalidOperationException("Packed texture could not be imported.");
                    importer.sRGBTexture=false; importer.textureCompression=TextureImporterCompression.Uncompressed;
                    importer.npotScale=TextureImporterNPOTScale.None;
                    importer.mipmapEnabled=false; importer.alphaIsTransparency=false;
                    importer.SaveAndReimport();
                    var imported=AssetDatabase.LoadAssetAtPath<Texture2D>(path);
                    if(!imported || imported.width!=width || imported.height!=height) throw new InvalidOperationException("Packed texture dimensions changed on import.");
                    return new Map {["width"]=width,["height"]=height,["linear"]=!importer.sRGBTexture};
                });
            });
        }

        static object Setup(Map args,string operation,bool apply)
        {
            var obj=ReviewedSceneChange.Resolve(args,"target");
            var go=ReviewedSceneChange.Owner(obj);
            var plan=new Map { ["operation"]=operation, ["targetId"]=ToolRegistry.GetObjectId(go), ["scene"]=go.scene.path };
            Action write;
            if(operation=="addBoxCollider")
            {
                if(go.GetComponents<Collider>().Length>0) return ToolError.Make("COLLIDER_EXISTS","The target already has a 3D collider.");
                var filter=ReviewedSceneChange.One<MeshFilter>(obj);
                if(!filter.sharedMesh) return ToolError.InvalidArgs("The selected MeshFilter has no mesh.");
                var bounds=filter.sharedMesh.bounds;
                var size=bounds.size;
                if (!(size.x>0 && size.y>0 && size.z>0 && size.sqrMagnitude<float.PositiveInfinity))
                    return ToolError.InvalidArgs("A box collider needs finite, positive mesh extents on all axes.");
                plan["meshId"]=ToolRegistry.GetObjectId(filter.sharedMesh); plan["center"]=V(bounds.center); plan["size"]=V(size);
                write=()=>{
                    var collider=Undo.AddComponent<BoxCollider>(go); collider.center=bounds.center; collider.size=size;
                    if(collider.center!=bounds.center || collider.size!=size) throw new InvalidOperationException("Collider bounds verification failed.");
                };
            }
            else
            {
                if(go.GetComponent<LODGroup>()) return ToolError.Make("LOD_EXISTS","The target already has an LODGroup.");
                var entries=SceneAuthoringPlan.List(args,"levels",2,8);
                var levels=new List<LOD>();
                var descriptions=new List<Map>();
                var used=new HashSet<Renderer>();
                var claimed=new HashSet<Renderer>(go.scene.GetRootGameObjects().SelectMany(root=>root.GetComponentsInChildren<LODGroup>(true))
                    .SelectMany(group=>group.GetLODs()).SelectMany(level=>level.renderers));
                float previous=1.01f;
                foreach(var item in entries)
                {
                    var entry=SceneAuthoringPlan.Fields(item,"level","height","renderer");
                    var height=(float)SceneAuthoringPlan.Number(entry,"height",-1,.001,1);
                    if(height<=0 || height>=previous) throw new ArgumentException("LOD heights must strictly decrease within [0.001,1].");
                    var renderer=ReviewedSceneChange.One<Renderer>(ReviewedSceneChange.Resolve(entry,"renderer"));
                    if(!renderer.transform.IsChildOf(go.transform) || !used.Add(renderer) || claimed.Contains(renderer))
                        throw new ArgumentException("LOD renderers must be distinct descendants of the selected root and free of existing LOD groups.");
                    levels.Add(new LOD(height,new[]{renderer})); previous=height;
                    descriptions.Add(new Map{["height"]=height,["rendererId"]=ToolRegistry.GetObjectId(renderer)});
                }
                plan["levels"]=descriptions;
                write=()=>{
                    var group=Undo.AddComponent<LODGroup>(go);
                    group.SetLODs(levels.ToArray()); group.RecalculateBounds();
                    if(group.lodCount!=levels.Count) throw new InvalidOperationException("LOD setup verification failed.");
                };
            }
            return ReviewedAssetOutput.Review(args,plan,apply,report=>{
                SceneAuthoringPlan.WithUndo("Prepare scene geometry",()=>{ write(); EditorSceneManager.MarkSceneDirty(go.scene); });
                report["applied"]=true; return report;
            });
        }

        [MCPTool("asset_pipeline",Description="Inspect geometry, prepare model imports, pack texture channels and set up scene LODs or box colliders.",
            Details="Explicit preview/apply plans guard model import settings, pixel-channel packing, geometry bounds and renderer assignments. File operations create recovery checkpoints; scene components use Undo. Inspect reports mesh counts, bounds, channels and available finite vertex checks.",Tags=new[]{"assets","rendering","physics"})]
        [MCPParam("action",Required=true,EnumValues=new[]{"inspect","preview","apply"})]
        [MCPParam("operation",EnumValues=new[]{"modelImport","packChannels","setupLods","addBoxCollider"})]
        [MCPParam("path",Description="Input Assets/ mesh or model; for packing, new PNG under the authoring root.")]
        [MCPParam("settings",Type="object",Description="Chosen model importer booleans: isReadable, generateSecondaryUV, importBlendShapes.")]
        [MCPParam("channels",Type="object",Description="Map output r/g/b/a to readable source texture paths. Samples each source's red channel.")]
        [MCPParam("target",JsonSchema=ReflectionTools.TargetSchema,Description="Explicit target GameObject or mesh filter for scene setup.")]
        [MCPParam("levels",Type="array",ItemType="object",Description="2–8 {height,renderer} entries of decreasing screen-relative transition heights.")]
        [MCPParam("expectedPlanHash",Description="Required on apply.")]
        internal static object Run(Map args)
        {
            if(!SceneAuthoringPlan.Stable) return ToolError.NotSupported("Asset preparation requires stable Edit mode.");
            try
            {
                var action=ToolRegistry.GetString(args,"action");
                if(action=="inspect")
                {
                    var path=ReadPath(args);
                    var type=AssetDatabase.GetMainAssetTypeAtPath(path);
                    if (type!=typeof(Mesh) && !(AssetImporter.GetAtPath(path) is ModelImporter))
                        return ToolError.InvalidArgs("Inspect requires a Mesh asset or a model imported by ModelImporter.");
                    var meshes=AssetDatabase.LoadAllAssetsAtPath(path).OfType<Mesh>().ToArray();
                    return new Map {["path"]=path,["meshCount"]=meshes.Length,["meshes"]=meshes.Take(128).Select(Geometry).ToList(),["truncated"]=meshes.Length>128};
                }
                if(action!="preview" && action!="apply") return ToolError.InvalidArgs("Use inspect, preview or apply.");
                bool apply=action=="apply";
                var operation=ToolRegistry.GetString(args,"operation");
                switch(operation)
                {
                    case "modelImport": return Model(args,apply);
                    case "packChannels":return Channels(args,apply);
                    case "setupLods":case "addBoxCollider":return Setup(args,operation,apply);
                    default:return ToolError.InvalidArgs("Choose a supported preparation operation.");
                }
            }
            catch(ArgumentException e){return ToolError.InvalidArgs(e.Message);}
            catch(Exception e){return ToolError.Make(ToolErrorCodes.ToolException,e.Message);}
        }
    }
}
#endif


