#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;
using Map=System.Collections.Generic.Dictionary<string,object>;
using Object=UnityEngine.Object;

namespace UnityMCP
{
    internal static class ReviewedAssetOutput
    {
        internal static string NewPath(Map args,string extension,out string full)
        {
            if (!ProjectPathResolver.TryResolveWriteTarget(ToolRegistry.GetString(args,"path"),out full,out var path,out var exists,out var why))
                throw new ArgumentException(why);
            if (!path.StartsWith("Assets/",StringComparison.Ordinal) || !path.EndsWith(extension,StringComparison.OrdinalIgnoreCase) || exists ||
                File.Exists(full+".meta") || Directory.Exists(full))
                throw new ArgumentException("Expected a new "+extension+" file under the authoring root with no existing asset or metadata.");
            return path;
        }
        internal static Map Checkpoint(string path,string label)
        {
            return (Map)AssetCheckpointTools.Run(new Map { ["action"]="create", ["paths"]=new List<object>{path}, ["label"]=label });
        }
        internal static object Create(string full,string path,byte[] bytes,Map report,Func<object> verify)
        {
            var checkpoint=Checkpoint(path,"Create "+path);
            if (checkpoint.ContainsKey("error")) return checkpoint;
            report["checkpoint"]=checkpoint["checkpoint"];
            bool created=false;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(full));
                using (var stream=new FileStream(full,FileMode.CreateNew,FileAccess.Write,FileShare.None))
                { created=true; stream.Write(bytes,0,bytes.Length); }
                AssetDatabase.ImportAsset(path,ImportAssetOptions.ForceSynchronousImport);
                report["verification"]=verify();
                report["applied"]=true;
                return report;
            }
            catch (Exception ex)
            {
                // A failed exclusive create can mean another writer now owns the path.
                if (created)
                    report["recovery"]=AssetCheckpointTools.Run(new Map{["action"]="restore",["checkpoint"]=checkpoint["checkpoint"],["confirm"]=true});
                return ToolError.Make("ASSET_CREATION_FAILED",ex.Message,extra:report);
            }
        }
        internal static object Review(Map args,Map plan,bool apply,Func<Map,object> run)
        {
            var hash=SceneAuthoringPlan.Hash(plan);
            var report=new Map { ["plan"]=plan, ["planHash"]=hash, ["applied"]=false };
            if (!apply) return report;
            if (!Equals(hash,ToolRegistry.GetString(args,"expectedPlanHash"))) return ToolError.Make("STALE_PLAN","Preview these inputs and use their planHash.",extra:report);
            return run(report);
        }
    }

    internal static class ShaderLabTools
    {
        internal static string Source(string template)
        {
            string body;
            switch(template)
            {
                case "tint": body="sampleColor.rgb * _Tint.rgb"; break;
                case "duotone": body="lerp(float3(0.06,0.12,0.24), _Tint.rgb, dot(sampleColor.rgb, float3(0.2126,0.7152,0.0722)))"; break;
                default: throw new ArgumentException("Choose tint or duotone.");
            }
            return @"Shader ""Custom/MCP/NAME"" {
Properties { _MainTex (""Source"", 2D) = ""white"" {} _Tint (""Tint"", Color) = (0.25,0.78,0.67,1) }
SubShader { Pass {
CGPROGRAM
SHADER_DIRECTIVEpragma vertex vert_img
SHADER_DIRECTIVEpragma fragment frag
SHADER_DIRECTIVEpragma multi_compile_local __ MCP_INVERT
SHADER_DIRECTIVEinclude ""UnityCG.cginc""
sampler2D _MainTex;
float4 _Tint;
fixed4 frag(v2f_img i) : SV_Target {
    fixed4 sampleColor = tex2D(_MainTex, i.uv);
    fixed3 result = BODY;
    SHADER_DIRECTIVEif defined(MCP_INVERT)
    result = 1-result;
    SHADER_DIRECTIVEendif
    return fixed4(result,sampleColor.a);
}
ENDCG
} }
}".Replace("SHADER_DIRECTIVE","#").Replace("BODY",body).Replace("NAME",template);
        }
        static Shader Load(string path)
        {
            if (string.IsNullOrEmpty(path) || !path.StartsWith("Assets/",StringComparison.Ordinal)) throw new ArgumentException("Provide an Assets/ shader path.");
            var shader=AssetDatabase.LoadAssetAtPath<Shader>(path);
            if (!shader) throw new ArgumentException("Shader asset not found: "+path);
            return shader;
        }
        static Map Inspect(Shader shader)
        {
            var messages=ShaderUtil.GetShaderMessages(shader);
            return new Map { ["shader"]=shader.name, ["supported"]=shader.isSupported, ["passes"]=shader.passCount,
                ["hasErrors"]=ShaderUtil.ShaderHasError(shader), ["messageCount"]=messages.Length,
                ["messages"]=messages.Take(64).Select(m=>new Map{["severity"]=m.severity.ToString(),["message"]=m.message,["line"]=m.line,["platform"]=m.platform.ToString()}).ToList(),
                ["declaredKeywords"]=shader.keywordSpace.keywords.Select(k=>k.name).OrderBy(n=>n,StringComparer.Ordinal).ToArray() };
        }
        static string[] Keywords(Map args,string key,Shader shader)
        {
            if (!args.TryGetValue(key,out var raw)) return Array.Empty<string>();
            if (!(raw is List<object> list) || list.Count>16 || list.Any(x=>!(x is string))) throw new ArgumentException(key+" expects up to 16 keyword names.");
            var names=list.Cast<string>().ToArray();
            if (names.Distinct().Count()!=names.Length || names.Any(n=>!shader.keywordSpace.FindKeyword(n).isValid))
                throw new ArgumentException("Duplicate or undeclared shader keyword.");
            return names;
        }
        static Color32[] Swatch(Shader shader,string[] keywords,Texture2D input,out string png)
        {
            const int size=64;
            var material=new Material(shader);
            var previous=RenderTexture.active;
            var target=RenderTexture.GetTemporary(size,size,0,RenderTextureFormat.ARGB32);
            Texture2D cpu=null;
            try
            {
                foreach(var name in keywords) material.EnableKeyword(name);
                if (!material.SetPass(0)) throw new InvalidOperationException("GPU could not bind shader pass zero for the requested keywords.");
                RenderTexture.active=target;
                GL.Clear(false,true,Color.black);
                Graphics.Blit(input,target,material,0);
                RenderTexture.active=target;
                cpu=new Texture2D(size,size,TextureFormat.RGB24,false);
                cpu.ReadPixels(new Rect(0,0,size,size),0,0,false); cpu.Apply();
                png=Convert.ToBase64String(cpu.EncodeToPNG());
                return cpu.GetPixels32();
            }
            finally
            {
                RenderTexture.active=previous;
                RenderTexture.ReleaseTemporary(target);
                Object.DestroyImmediate(material);
                if(cpu) Object.DestroyImmediate(cpu);
            }
        }
        [MCPTool("shader_lab",Description="Create a fixed ShaderLab template and check its imported diagnostics, keyword variants and GPU render differences.",
            Tags=new[]{"rendering","assets"}, Details="Preview/create a tint or duotone shader into a new file under the authoring root. Inspect lists compiler messages and declared keywords; compare renders pass zero for two explicit shader/keyword selections into PNG swatches.")]
        [MCPParam("action",Required=true,EnumValues=new[]{"preview","create","inspect","compare"})]
        [MCPParam("template",EnumValues=new[]{"tint","duotone"},Description="Fixed built-in pipeline shader source.")]
        [MCPParam("path",Description="New shader destination for preview/create; existing Assets/ shader path for inspect/compare.")]
        [MCPParam("against",Description="Optional second shader path; default is path.")]
        [MCPParam("keywords",Type="array",ItemType="string",Description="Keywords to check for the first shader or swatch.")]
        [MCPParam("againstKeywords",Type="array",ItemType="string",Description="Keywords for the second swatch.")]
        [MCPParam("expectedPlanHash",Description="Reviewed preview hash required by create.")]
        internal static object Run(Map args)
        {
            if (!SceneAuthoringPlan.Stable) return ToolError.NotSupported("Shader Lab requires stable Edit mode.");
            try
            {
                var action=ToolRegistry.GetString(args,"action");
                if(action=="preview" || action=="create")
                {
                    var path=ReviewedAssetOutput.NewPath(args,".shader",out var full);
                    var template=ToolRegistry.GetString(args,"template","tint");
                    var source=Source(template).Replace("/"+template+"\"","/"+template+"_"+Hash128.Compute(path).ToString().Substring(0,12)+"\"");
                    var plan=new Map{["path"]=path,["template"]=template,["source"]=source};
                    return ReviewedAssetOutput.Review(args,plan,action=="create",report=>ReviewedAssetOutput.Create(full,path,new UTF8Encoding(false).GetBytes(source),report,()=>{
                        var verification=Inspect(Load(path));
                        if (Equals(verification["hasErrors"],true)) throw new InvalidOperationException("Generated shader reported compiler errors: "+MiniJSON.Serialize(verification["messages"]));
                        return verification;
                    }));
                }
                if(action!="inspect" && action!="compare") return ToolError.InvalidArgs("Use preview, create, inspect or compare.");
                var primary=Load(ToolRegistry.GetString(args,"path"));
                var names=Keywords(args,"keywords",primary);
                if(action=="inspect")
                {
                    var report=Inspect(primary);
                    report["requestedKeywords"]=names;
                    report["keywordsDeclared"]=true;
                    return report;
                }
                if(SystemInfo.graphicsDeviceType==GraphicsDeviceType.Null) return ToolError.NotSupported("GPU render comparison requires a graphics device.");
                var other=args.ContainsKey("against")?Load(ToolRegistry.GetString(args,"against")):primary;
                if(!primary.isSupported || !other.isSupported || ShaderUtil.ShaderHasError(primary) || ShaderUtil.ShaderHasError(other))
                    return ToolError.InvalidArgs("Both shaders must compile and support the active graphics device.");
                var otherKeywords=Keywords(args,"againstKeywords",other);
                var input=new Texture2D(64,64,TextureFormat.RGB24,false);
                try
                {
                    var data=new Color32[64*64];
                    for(int y=0;y<64;y++) for(int x=0;x<64;x++) data[y*64+x]=new Color32((byte)(x*4),(byte)(y*4),(byte)(((x/8+y/8)%2)*255),255);
                    input.SetPixels32(data); input.Apply();
                    var a=Swatch(primary,names,input,out var first);
                    var b=Swatch(other,otherKeywords,input,out var second);
                    return new Map{["width"]=64,["height"]=64,["pass"]=0,["meanPixelError"]=OptimizeTools.MeanError(a,b),["mimeType"]="image/png",["firstPngBase64"]=first,["secondPngBase64"]=second};
                }
                finally{ Object.DestroyImmediate(input); }
            }
            catch(ArgumentException e){return ToolError.InvalidArgs(e.Message);}
            catch(Exception e){return ToolError.Make(ToolErrorCodes.ToolException,e.Message);}
        }
    }
}
#endif


