#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEditor.PackageManager;
using UnityEngine;
using A=UnityMCP.GraphAuthoringApi;
namespace UnityMCP
{
    internal static class CapabilityTools
    {
        [Serializable] private class Check { public string feature;public bool passed;public string detail; }
        [Serializable] private class Receipt {public string unityVersion;public string fingerprint;public string source;public string recordedUtc;public Check[] checks;}
        private static string FilePath=>Path.Combine(Path.GetDirectoryName(Application.dataPath),"Library","MCPValidation.json");
        [MCPTool("manage_capabilities",Tags=new[]{"editor"},ReadOnly=false,Description="Report this editor's exact Unity/package versions and feature availability probes separately from recorded live-test evidence. get probes installed APIs; record_validation stores caller-supplied suite results, bound to current compiled plugin and package versions. Evidence is invalidated by code/package/version changes. API presence alone is never reported as runtime validation.")]
        [MCPParam("action",EnumValues=new[]{"get","record_validation"},Description="Default get.")]
        [MCPParam("source",Description="record_validation: test suite/evidence path or command.")]
        [MCPParam("checks",Type="array",ItemType="object",Description="record_validation: [{feature,passed:boolean,detail}]; feature names from get.")]
        internal static object Run(Dictionary<string,object> a)
        {
            try {
                var packages=UnityEditor.PackageManager.PackageInfo.GetAllRegisteredPackages().Where(p=>p.name.StartsWith("com.unity.")||p.name=="com.mcp.unity-mcp").OrderBy(p=>p.name).ToDictionary(p=>p.name,p=>p.version);
                var fingerprint=A.Hash(Application.unityVersion+"|"+typeof(CapabilityTools).Assembly.ManifestModule.ModuleVersionId+"|"+string.Join("|",packages.Select(p=>p.Key+"="+p.Value)));
                var availability=new Dictionary<string,bool>{{"shader_graph",ToolRegistry.FindType("UnityEditor.ShaderGraph.GraphData")!=null},{"vfx_graph",ToolRegistry.FindType("UnityEditor.VFX.VFXGraph")!=null},{"asset_preview",true},{"animation_import",true},{"animation_playback",true},{"timeline_signals",ToolRegistry.FindType("UnityEngine.Timeline.SignalReceiver")!=null},{"cinemachine_shots",ToolRegistry.FindType("Unity.Cinemachine.CinemachineTrack")!=null},{"asset_recovery",true},{"physics",true}};
                Receipt receipt=null;
                if(A.Str(a,"action")=="record_validation") {var source=A.Str(a,"source");A.Require(source.Length>0,"Evidence source required.");A.Require(a.ContainsKey("checks"),"checks required.");var seen=new HashSet<string>();var checks=A.Items(a["checks"]).Select(raw=>{var check=A.Obj(raw);var feature=A.Str(check,"feature");A.Require(availability.ContainsKey(feature)&&seen.Add(feature),"Unknown/duplicate feature.");var passed=(bool)A.ConvertValue(check["passed"],typeof(bool));A.Require(!passed||availability[feature],"Unavailable feature cannot pass validation.");return new Check{feature=feature,passed=passed,detail=A.Str(check,"detail")};}).ToArray();A.Require(checks.Length>0,"checks cannot be empty.");receipt=new Receipt{unityVersion=Application.unityVersion,fingerprint=fingerprint,source=source,recordedUtc=DateTime.UtcNow.ToString("o"),checks=checks};File.WriteAllText(FilePath,JsonUtility.ToJson(receipt));}
                else {A.Require(A.Str(a,"action")==""||A.Str(a,"action")=="get","Unknown action.");if(File.Exists(FilePath))receipt=JsonUtility.FromJson<Receipt>(File.ReadAllText(FilePath));}
                var current=receipt!=null&&receipt.fingerprint==fingerprint;
                return new Dictionary<string,object>{{"unityVersion",Application.unityVersion},{"packages",packages},{"fingerprint",fingerprint},{"availabilityBasis","Installed API probes; runtime verification requires recorded live tests."},{"evidenceProvenance","Caller-supplied suite results; source is shown for review."},{"features",availability.Select(f=>(object)new Dictionary<string,object>{{"feature",f.Key},{"available",f.Value},{"validation",!current?"unverified":receipt.checks.Any(c=>c.feature==f.Key&&c.passed)?"passed":receipt.checks.Any(c=>c.feature==f.Key)?"failed":"unverified"}}).ToList()},{"evidence",receipt==null?null:new Dictionary<string,object>{{"current",current},{"source",receipt.source},{"recordedUtc",receipt.recordedUtc},{"checks",receipt.checks.Select(c=>(object)new Dictionary<string,object>{{"feature",c.feature},{"passed",c.passed},{"detail",c.detail}}).ToList()}}}};
            }catch(Exception ex){return ToolError.InvalidArgs("Capabilities: "+ex.Message);}
        }
    }
}
#endif
