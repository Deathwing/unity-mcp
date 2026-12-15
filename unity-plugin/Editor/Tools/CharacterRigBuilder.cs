#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using Map = System.Collections.Generic.Dictionary<string, object>;
using Object = UnityEngine.Object;

namespace UnityMCP
{
    internal static class CharacterRigBuilder
    {
        static void Need(bool condition,string message)
        {
            if (!condition) throw new ArgumentException(message);
        }

        static string NewFile(string path,string extension)
        {
            var resolved=ReviewedAssetOutput.NewPath(new Map { ["path"]=path },extension,out var full);
            Need(path==resolved && AssetDatabase.IsValidFolder(path.Substring(0,path.LastIndexOf('/'))) &&
                !Directory.Exists(full+".meta") && !AuthoringAssets.Exists(path) &&
                string.IsNullOrEmpty(AssetDatabase.AssetPathToGUID(path,AssetPathToGUIDOptions.OnlyExistingAssets)),
                "Choose a new canonical asset path inside an existing authoring folder.");
            return full;
        }

        static string Digest(Stream bytes)
        {
            using (var sha=SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-","").ToLowerInvariant();
        }

        // Include all vertex streams (UVs, tangents, colors, etc.) and index
        // bytes. A script can edit an in-memory mesh without touching the file.
        static string Geometry(Mesh mesh)
        {
            using (var bytes=new MemoryStream())
            using (var writer=new BinaryWriter(bytes))
            using (var snapshot=Mesh.AcquireReadOnlyMeshData(mesh))
            {
                var data=snapshot[0];
                void Add(Unity.Collections.NativeArray<byte> buffer)
                {
                    Need(bytes.Length+buffer.Length<=16*1024*1024,"Limit mesh buffers to 16 MiB.");
                    writer.Write(buffer.Length);
                    writer.Write(buffer.ToArray());
                }
                for (int i=0;i<data.vertexBufferCount;i++) Add(data.GetVertexData<byte>(i));
                Add(data.GetIndexData<byte>());
                for (int i=0;i<data.subMeshCount;i++)
                {
                    var sub=data.GetSubMesh(i);
                    writer.Write(sub.indexStart); writer.Write(sub.indexCount); writer.Write(sub.baseVertex);
                    writer.Write((int)sub.topology);
                }
                writer.Flush();
                bytes.Position=0;
                return Digest(bytes);
            }
        }

        static Map Identity(Object asset)
        {
            if (!asset || !EditorUtility.IsPersistent(asset) || EditorUtility.IsDirty(asset) ||
                !AssetDatabase.TryGetGUIDAndLocalFileIdentifier(asset,out string guid,out long id))
                throw new ArgumentException("Save the mesh and materials as persistent assets first.");
            string path=AssetDatabase.GetAssetPath(asset);
            return new Map { ["path"]=path,["guid"]=guid,["localId"]=id.ToString(),
                ["dependencyHash"]=AssetDatabase.GetAssetDependencyHash(path).ToString() };
        }

        static Map Source(GameObject target,Mesh mesh,MeshRenderer renderer)
        {
            Need(SceneAuthoringPlan.Stable && !EditorApplication.isUpdating && target && renderer && mesh &&
                target.GetComponent<MeshFilter>()?.sharedMesh==mesh,"Source changed or Editor not stable.");
            var slots=renderer.sharedMaterials;
            Need(slots.Length==mesh.subMeshCount && slots.All(m=>m),"Assign one saved material per submesh.");
            var source=Identity(mesh);
            Need(((string)source["path"]).StartsWith("Assets/",StringComparison.Ordinal),"Use a mesh saved in Assets.");
            source["geometrySha256"]=Geometry(mesh);
            source["materials"]=slots.Select(m=>Identity(m)).ToList();
            source["targetId"]=ToolRegistry.GetObjectId(target);
            source["scene"]=target.scene.path;
            source["project"]=GraphAuthoringApi.Hash(Application.dataPath);
            return source;
        }

        static GameObject InScene(string name,Scene scene)
        {
            var go=EditorUtility.CreateGameObjectWithHideFlags(name,HideFlags.HideAndDontSave);
            try
            {
                SceneManager.MoveGameObjectToScene(go,scene);
                go.hideFlags=HideFlags.None;
                return go;
            }
            catch { Object.DestroyImmediate(go); throw; }
        }

        static SkinnedMeshRenderer Build(GameObject root,CharacterRigWeights fit,Mesh mesh,Material[] materials)
        {
            var bones=new Transform[fit.Points.Length];
            for (int i=0;i<bones.Length;i++)
            {
                var bone=InScene(CharacterRigWeights.Names[i],root.scene).transform;
                bone.SetParent(i==0 ? root.transform : bones[CharacterRigWeights.Parents[i]],false);
                bone.position=fit.Points[i];
                bones[i]=bone;
            }
            mesh.bindposes=bones.Select(b=>b.worldToLocalMatrix*root.transform.localToWorldMatrix).ToArray();
            mesh.boneWeights=fit.Weights;
            mesh.bounds=fit.Box;
            var skin=root.AddComponent<SkinnedMeshRenderer>();
            skin.sharedMesh=mesh;
            skin.sharedMaterials=materials;
            skin.bones=bones;
            skin.rootBone=bones[0];
            skin.quality=SkinQuality.Bone4;
            root.AddComponent<Animator>();
            return skin;
        }

        internal static object Run(GameObject target,Map args,bool apply)
        {
            Need(SceneAuthoringPlan.Stable && !EditorApplication.isUpdating && PrefabStageUtility.GetCurrentPrefabStage()==null,
                "Build a rig in stable Edit Mode outside Prefab Mode.");
            var renderer=target.GetComponent<MeshRenderer>();
            var filter=target.GetComponent<MeshFilter>();
            Need(renderer && filter && filter.sharedMesh && !target.GetComponent<SkinnedMeshRenderer>(),
                "Select one unrigged MeshFilter with its MeshRenderer. The generated prefab contains only this mesh.");
            string prefab=ToolRegistry.GetString(args,"assetPath");
            string fullPrefab=NewFile(prefab,".prefab");
            string output=prefab.Substring(0,prefab.Length-7)+"_Skin.asset";
            string fullMesh=NewFile(output,".asset");
            var input=filter.sharedMesh;
            var edits=args.TryGetValue("landmarks",out var raw) ? SceneAuthoringPlan.Fields(raw,"landmarks",CharacterRigWeights.Names) : new Map();
            var fit=new CharacterRigWeights(input,edits);
            var source=Source(target,input,renderer);
            var preview=EditorSceneManager.NewPreviewScene();
            GameObject root=null;
            Mesh mesh=null;
            try
            {
                root=InScene(Path.GetFileNameWithoutExtension(prefab),preview);
                mesh=Object.Instantiate(input);
                mesh.name=Path.GetFileNameWithoutExtension(output);
                var skin=Build(root,fit,mesh,renderer.sharedMaterials);
                var poses=CharacterRigMotion.Sample(skin,fit);
                var plan=new Map {
                    ["kind"]="neutralBipedV1",["source"]=source,["assetPath"]=prefab,["meshPath"]=output,
                    ["folderGuid"]=AssetDatabase.AssetPathToGUID(prefab.Substring(0,prefab.LastIndexOf('/'))),
                    ["landmarks"]=fit.Landmarks(),["boneOrder"]=CharacterRigWeights.Names,
                    ["weights"]=fit.Quality,["poses"]=poses,["issues"]=fit.Issues,["canApply"]=fit.Issues.Count==0,
                    ["scope"]="New Generic rig and static mesh copy. No scene changes, Humanoid Avatar, clips, scripts or source hierarchy."
                };
                if (apply && fit.Issues.Count!=0)
                    return ToolError.Make("UNSAFE_RIG","Review the weight and deformation issues before generating.",extra:new Map { ["plan"]=plan });
                return ReviewedAssetOutput.Review(args,plan,apply,report=>{
                    var paths=new List<object> {output,prefab};
                    var hashes=new Map { [output]=null,[output+".meta"]=null,[prefab]=null,[prefab+".meta"]=null };
                    var checkpoint=(Map)AssetCheckpointTools.Run(new Map { ["action"]="create",["paths"]=paths,
                        ["label"]="Create rig "+prefab,["expectedCurrentSha256"]=hashes });
                    if (checkpoint.ContainsKey("error")) return checkpoint;
                    report["checkpoint"]=checkpoint["checkpoint"];
                    report["sha256"]=hashes;
                    bool created=false;
                    void CheckSource()
                    {
                        McpCancellation.ThrowIfCancellationRequested();
                        Need(SceneAuthoringPlan.Hash(Source(target,input,renderer))==SceneAuthoringPlan.Hash(source),
                            "The source changed during rig generation.");
                    }
                    void Remember(string path,string full)
                    {
                        foreach (var suffix in new[] {"",".meta"})
                        {
                            using (var f=File.OpenRead(full+suffix)) hashes[path+suffix]=Digest(f);
                        }
                    }
                    try
                    {
                        CheckSource();
                        Need(NewFile(output,".asset")==fullMesh && NewFile(prefab,".prefab")==fullPrefab,"Destination changed.");
                        AssetDatabase.CreateAsset(mesh,output);
                        Need(mesh && AssetDatabase.GetAssetPath(mesh)==output,"Unable to save the generated mesh.");
                        created=true;
                        AssetDatabase.SaveAssetIfDirty(mesh);
                        Remember(output,fullMesh);
                        CheckSource();
                        Need(NewFile(prefab,".prefab")==fullPrefab,"Prefab destination changed.");
                        var result=PrefabUtility.SaveAsPrefabAsset(root,prefab,out bool ok);
                        Need(ok && result && AssetDatabase.GetAssetPath(result)==prefab,"Could not save rig prefab.");
                        Remember(prefab,fullPrefab);
                        var reopened=PrefabUtility.LoadPrefabContents(prefab);
                        try
                        {
                            var saved=reopened.GetComponent<SkinnedMeshRenderer>();
                            Need(saved && saved.sharedMesh==mesh && saved.sharedMaterials.SequenceEqual(renderer.sharedMaterials) &&
                                saved.bones.Select(b=>b.name).SequenceEqual(CharacterRigWeights.Names) &&
                                saved.rootBone==saved.bones[0] && mesh.bindposeCount==saved.bones.Length && reopened.GetComponent<Animator>(),
                                "Saved prefab bindings changed.");
                            var verified=CharacterRigMotion.Sample(saved,fit);
                            Need(fit.Issues.Count==0 && verified.Count==poses.Count,"Reopened rig failed the pose checks.");
                            report["reopenedPoseCount"]=verified.Count;
                        }
                        finally { PrefabUtility.UnloadPrefabContents(reopened); }
                        CheckSource();
                        report["prefabGuid"]=AssetDatabase.AssetPathToGUID(prefab);
                        report["meshGuid"]=AssetDatabase.AssetPathToGUID(output);
                        report["applied"]=true;
                        return report;
                    }
                    catch (Exception ex)
                    {
                        if (created)
                            report["recovery"]=AssetCheckpointTools.Run(new Map {
                                ["action"]="restore",["confirm"]=true,["checkpoint"]=checkpoint["checkpoint"],["expectedCurrentSha256"]=hashes });
                        if (ex is OperationCanceledException) throw;
                        return ToolError.Make("RIG_CREATION_FAILED",ex.Message,extra:report);
                    }
                });
            }
            finally
            {
                if (root) Object.DestroyImmediate(root);
                EditorSceneManager.ClosePreviewScene(preview);
                if (mesh && !EditorUtility.IsPersistent(mesh)) Object.DestroyImmediate(mesh);
            }
        }
    }
}
#endif
