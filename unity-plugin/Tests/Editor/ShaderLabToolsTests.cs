#if UNITY_EDITOR
using System;
using System.IO;
using NUnit.Framework;
using UnityEditor;
using UnityEngine.Rendering;
using UnityEngine;
using Map=System.Collections.Generic.Dictionary<string,object>;
namespace UnityMCP.Tests
{
    public class ShaderLabToolsTests
    {
        string root,prior,checkpoint;
        [SetUp] public void SetUp()
        {
            prior=ProjectPathResolver.AuthoringRoot;
            string folder="ShaderLabFixture_"+Guid.NewGuid().ToString("N");
            AssetDatabase.CreateFolder("Assets",folder); root="Assets/"+folder;
            ProjectPathResolver.TrySetAuthoringRoot(root,out _);
        }
        [TearDown] public void TearDown()
        {
            if(checkpoint!=null) AssetCheckpointTools.Run(new Map{["action"]="delete",["checkpoint"]=checkpoint,["confirm"]=true});
            ProjectPathResolver.TrySetAuthoringRoot(prior,out _);
            AssetDatabase.DeleteAsset(root); checkpoint=null;
        }
        [Test] public void CreatesCompilesAndChecksVariantWithoutOverwriting()
        {
            string path=root+"/Lab.shader";
            var args=new Map{["action"]="preview",["template"]="duotone",["path"]=path};
            var preview=(Map)ToolRegistry.Execute("shader_lab",args);
            Assert.IsFalse(preview.ContainsKey("error"),MiniJSON.Serialize(preview));
            Assert.IsFalse(File.Exists(path));
            args["action"]="create"; args["expectedPlanHash"]="old";
            Assert.AreEqual("STALE_PLAN",((Map)ToolRegistry.Execute("shader_lab",args))["code"]);
            args["expectedPlanHash"]=preview["planHash"];
            var created=(Map)ToolRegistry.Execute("shader_lab",args);
            Assert.IsFalse(created.ContainsKey("error"),MiniJSON.Serialize(created));
            checkpoint=(string)created["checkpoint"];
            Assert.IsFalse((bool)((Map)created["verification"])["hasErrors"]);
            var inspect=new Map{["action"]="inspect",["path"]=path,["keywords"]=new System.Collections.Generic.List<object>{"MCP_INVERT"}};
            Assert.IsFalse(((Map)ToolRegistry.Execute("shader_lab",inspect)).ContainsKey("error"));
            inspect["keywords"]=new System.Collections.Generic.List<object>{"MISSING_VARIANT"};
            Assert.IsTrue(((Map)ToolRegistry.Execute("shader_lab",inspect)).ContainsKey("error"));
            Assert.IsTrue(((Map)ToolRegistry.Execute("shader_lab",args)).ContainsKey("error"));
            if(SystemInfo.graphicsDeviceType!=GraphicsDeviceType.Null)
            {
                var compare=(Map)ToolRegistry.Execute("shader_lab",new Map{["action"]="compare",["path"]=path,["againstKeywords"]=new System.Collections.Generic.List<object>{"MCP_INVERT"}});
                Assert.IsFalse(compare.ContainsKey("error"),MiniJSON.Serialize(compare));
                Assert.Greater((double)compare["meanPixelError"],.02);
            }
        }
        [Test] public void RejectsUnknownSourceTemplate()
        {
            Assert.Throws<ArgumentException>(()=>ShaderLabTools.Source("custom code"));
        }
    }
}
#endif
