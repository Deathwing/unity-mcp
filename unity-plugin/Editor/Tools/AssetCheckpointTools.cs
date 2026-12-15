#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using UnityEditor;
using UnityEngine;
using A=UnityMCP.GraphAuthoringApi;
namespace UnityMCP
{
    internal static class AssetCheckpointTools
    {
        [Serializable] private class Entry { public string path; public bool exists; public string data; public bool metaExists; public string meta; }
        [Serializable] private class Snapshot { public string id; public string label; public string created; public Entry[] entries; }
        private static string Folder=>Path.Combine(Path.GetDirectoryName(Application.dataPath),"Library","MCPCheckpoints");
        [MCPTool("manage_asset_checkpoint",Tags=new[]{"assets"},Description="Checkpoint asset files and metadata for recovery.", Details="Include existing or future assets and their .meta files. create {paths} (1–200, max 256 MiB); get/list; restore {checkpoint,confirm:true,expectedCurrentSha256?:{assetOrMetaPath:hash|null}}; delete {checkpoint,confirm:true}. Stored in project Library/MCPCheckpoints; survives domain reloads/restarts until Library is deleted. Create and restore reject a target with unsaved in-memory changes (a dirty loaded scene, a dirty open prefab stage, dirty assets); restore also rejects open graph editors. Scene files are never loaded to check this. This restores disk assets, not unsaved scene state or package/project settings.")]
        [MCPParam("action",Required=true,EnumValues=new[]{"create","get","list","restore","delete"})]
        [MCPParam("paths",Type="array",ItemType="string")]
        [MCPParam("checkpoint")]
        [MCPParam("label")]
        [MCPParam("expectedCurrentSha256",Type="object",Description="Create checks the bytes captured for the snapshot. Restore checks current files. Keys can name assets or metadata. A null value requires an absent file.")]
        [MCPParam("confirm",Type="boolean")]
        [MCPParam("dryRun",Type="boolean")]
        internal static object Run(Dictionary<string,object> a)
        {
            try {
                var action=A.Str(a,"action");A.Require(!EditorApplication.isPlayingOrWillChangePlaymode&&!EditorApplication.isCompiling,"Checkpoint operations require stable edit mode.");
                if(action=="list")return new Dictionary<string,object>{{"checkpoints",Directory.Exists(Folder)?Directory.GetFiles(Folder,"*.json").Select(p=>(object)Info(JsonUtility.FromJson<Snapshot>(File.ReadAllText(p)))).ToList():new List<object>()}};
                if(action=="create") {
                    A.Require(a.ContainsKey("paths"),"paths required.");var paths=A.Items(a["paths"]);A.Require(paths.Count>=1&&paths.Count<=200,"paths must have 1–200 files.");var entries=new List<Entry>();long size=0;var unique=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    var pendingHashes = a.TryGetValue("expectedCurrentSha256", out var requestedHashes)
                        ? new Dictionary<string, object>(A.Obj(requestedHashes), StringComparer.Ordinal) : null;
                    foreach(var raw in paths) {
                        A.Require(raw is string,"paths must be strings.");var path=Resolve((string)raw);A.Require(unique.Add(path),"Duplicate path.");var full=SafeFull(path);SafeFull(path+".meta");
                        var unsaved=UnsavedChangesFor(path);A.Require(unsaved==null,unsaved);
                        size+=(File.Exists(full)?new FileInfo(full).Length:0)+(File.Exists(full+".meta")?new FileInfo(full+".meta").Length:0);A.Require(size<=256L*1024*1024,"Checkpoint exceeds 256 MiB.");
                        var data=File.Exists(full)?File.ReadAllBytes(full):null;var meta=File.Exists(full+".meta")?File.ReadAllBytes(full+".meta"):null;
                        CheckCapturedHash(pendingHashes, path, data);
                        CheckCapturedHash(pendingHashes, path + ".meta", meta);
                        entries.Add(new Entry{path=path,exists=data!=null,data=data==null?null:Convert.ToBase64String(data),metaExists=meta!=null,meta=meta==null?null:Convert.ToBase64String(meta)});
                    }
                    A.Require(pendingHashes == null || pendingHashes.Count == 0, "Hash path is not in this checkpoint.");
                    var gate=MutationGate.Check(a,action,"snapshot "+entries.Count+" asset files",false);if(gate!=null)return gate;
                    var snapshot=new Snapshot{id=Guid.NewGuid().ToString("N"),label=A.Str(a,"label"),created=DateTime.UtcNow.ToString("o"),entries=entries.ToArray()};Directory.CreateDirectory(Folder);File.WriteAllText(Path.Combine(Folder,snapshot.id+".json"),JsonUtility.ToJson(snapshot));return Info(snapshot);
                }
                var id=A.Str(a,"checkpoint");A.Require(Guid.TryParseExact(id,"N",out _),"Invalid checkpoint ID.");var file=Path.Combine(Folder,id+".json");A.Require(File.Exists(file),"Checkpoint not found.");var saved=JsonUtility.FromJson<Snapshot>(File.ReadAllText(file));A.Require(saved.id==id&&saved.entries!=null,"Invalid checkpoint manifest.");if(action=="get")return Info(saved);
                A.Require(action=="delete"||action=="restore","Unknown action.");
                if(action=="restore") {
                    foreach(var entry in saved.entries)
                    {
                        A.Require(entry.path.StartsWith("Assets/",StringComparison.Ordinal)&&!entry.path.EndsWith(".meta",StringComparison.OrdinalIgnoreCase)&&Path.GetExtension(entry.path).Length>0,"Invalid checkpoint path.");
                        SafeFull(entry.path);
                        SafeFull(entry.path+".meta");
                        string unsaved = UnsavedChangesFor(entry.path);
                        A.Require(unsaved == null, unsaved);
                        A.Require(!ResourcesOpenGraph(entry.path),"Close the graph editor before restoring: "+entry.path);
                    }
                    if(a.TryGetValue("expectedCurrentSha256",out var hashes))
                    {
                        foreach(var kv in A.Obj(hashes))
                        {
                            A.Require(saved.entries.Any(e => e.path == kv.Key || e.path + ".meta" == kv.Key),"Hash path is not in this checkpoint.");
                            A.Require(Equals(Hash(kv.Key),kv.Value),"Asset changed since inspection: "+kv.Key);
                        }
                    }
                }
                var mutation=MutationGate.Check(a,action,action+" checkpoint "+id,true);if(mutation!=null)return mutation;
                if(action=="delete"){File.Delete(file);return new Dictionary<string,object>{{"deleted",id}};}
                // Predecode everything before writing; rollback protects against a partial I/O failure.
                var bytes=saved.entries.Select(e=>new{entry=e,data=e.exists?Convert.FromBase64String(e.data):null,meta=e.metaExists?Convert.FromBase64String(e.meta):null}).ToList();
                var before=saved.entries.Select(e=>{var full=SafeFull(e.path);return new Entry{path=e.path,exists=File.Exists(full),data=File.Exists(full)?Convert.ToBase64String(File.ReadAllBytes(full)):null,metaExists=File.Exists(full+".meta"),meta=File.Exists(full+".meta")?Convert.ToBase64String(File.ReadAllBytes(full+".meta")):null};}).ToArray();
                AssetDatabase.StartAssetEditing();try {foreach(var item in bytes){Write(item.entry.path,item.data);Write(item.entry.path+".meta",item.meta);}}catch{foreach(var entry in before){Write(entry.path,entry.exists?Convert.FromBase64String(entry.data):null);Write(entry.path+".meta",entry.metaExists?Convert.FromBase64String(entry.meta):null);}throw;}finally{AssetDatabase.StopAssetEditing();AssetDatabase.Refresh(ImportAssetOptions.ForceSynchronousImport|ImportAssetOptions.ForceUpdate);}
                return new Dictionary<string,object>{{"restored",id},{"files",saved.entries.Length},{"sha256",saved.entries.ToDictionary(e=>e.path,e=>(object)Hash(e.path))}};
            }catch(Exception ex){return ToolError.InvalidArgs("Asset checkpoint: "+ex.Message);}
        }
        private static string Resolve(string raw){A.Require(!raw.EndsWith(".meta",StringComparison.OrdinalIgnoreCase),"Select the asset file; .meta is included automatically.");A.Require(ProjectPathResolver.TryResolveWriteTarget(raw,out var full,out var path,out _,out var why),why);A.Require(!Directory.Exists(full)&&Path.GetExtension(path).Length>0&&path.StartsWith("Assets/",StringComparison.Ordinal),"Select an Assets file with an extension.");return path;}
        private static string SafeFull(string path){A.Require(path.StartsWith("Assets/",StringComparison.Ordinal),"Path must be under Assets.");A.Require(ProjectPathResolver.TryResolveAssetsPath(path.Substring(7),false,out var full,out var why),why);A.Require(ProjectPathResolver.ToAssetPath(full)==path,"Path must be canonical.");return full;}
        private static void Write(string path,byte[] bytes){path=SafeFull(path);if(bytes==null){if(File.Exists(path))File.Delete(path);}else{Directory.CreateDirectory(Path.GetDirectoryName(path));File.WriteAllBytes(path,bytes);}}
        private static void CheckCapturedHash(Dictionary<string, object> pendingHashes, string path, byte[] bytes)
        {
            if (pendingHashes == null || !pendingHashes.TryGetValue(path, out var expected)) return;
            string hash = null;
            if (bytes != null)
                using (var sha = SHA256.Create())
                    hash = BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", "").ToLowerInvariant();
            A.Require(Equals(hash, expected), "Asset changed since inspection: " + path);
            pendingHashes.Remove(path);
        }

        private static string Hash(string path)
        {
            path = SafeFull(path);
            if (!File.Exists(path)) return null;
            using (var stream = File.OpenRead(path))
            using (var sha = SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "").ToLowerInvariant();
        }
        private static object Info(Snapshot s)=>new Dictionary<string,object>{{"checkpoint",s.id},{"label",s.label},{"created",s.created},{"paths",s.entries.Select(e=>(object)new Dictionary<string,object>{{"path",e.path},{"existed",e.exists},{"currentSha256",Hash(e.path)}}).ToList()}};
        /// <summary>Why <paramref name="path"/> cannot be snapshotted now (unsaved in-memory edits), or null. A scene file is never loaded: LoadAllAssetsAtPath on a .unity deserializes it and logs ReadObjectThreaded errors, and would read the disk file instead of the open scene anyway.</summary>
        internal static string UnsavedChangesFor(string path)
        {
            if(AssetLoadSafety.IsScenePath(path)){var s=UnityEngine.SceneManagement.SceneManager.GetSceneByPath(path);return s.IsValid()&&s.isLoaded&&s.isDirty?"Save or discard the dirty scene before checkpoint: "+path:null;}
            if(DirtyPrefabStage(path))return "Save or close the open prefab stage before checkpoint: "+path;
            return AssetDatabase.LoadAllAssetsAtPath(path).Any(o=>o!=null&&EditorUtility.IsDirty(o))?"Save or discard dirty target assets before checkpoint: "+path:null;
        }
        private static bool DirtyPrefabStage(string path){var stage=UnityEditor.SceneManagement.PrefabStageUtility.GetCurrentPrefabStage();return stage!=null&&string.Equals(stage.assetPath,path,StringComparison.OrdinalIgnoreCase)&&stage.scene.isDirty;}
        private static bool ResourcesOpenGraph(string path){return UnityEngine.Resources.FindObjectsOfTypeAll<EditorWindow>().Any(w=>{if(w.GetType().Name=="VFXViewWindow")return path.EndsWith(".vfx")||path.EndsWith(".vfxoperator")||path.EndsWith(".vfxblock");if(w.GetType().FullName!="UnityEditor.ShaderGraph.Drawing.MaterialGraphEditWindow")return false;try{return A.Get(w,"assetGuid").ToString()==AssetDatabase.AssetPathToGUID(path);}catch{return true;}});}
    }
}
#endif
