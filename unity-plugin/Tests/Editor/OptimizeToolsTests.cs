#if UNITY_EDITOR
using NUnit.Framework;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;
using Map=System.Collections.Generic.Dictionary<string,object>;
namespace UnityMCP.Tests
{
    public class OptimizeToolsTests
    {
        [Test] public void BenchmarkRejectsNoiseAndLocalizedImageRegressions()
        {
            double[] baseline={10,10,10,10,10};
            double[] win={8,7.99,8.05,8,11};
            Assert.AreEqual("improved",OptimizeTools.Score(baseline,win,.001,.01,.05,.1)["verdict"]);
            Assert.AreEqual("visual-regression",OptimizeTools.Score(baseline,win,.001,.01,.5,.1)["verdict"]);
            Assert.AreEqual("inconclusive",OptimizeTools.Score(baseline,new[]{8.0,12,9,13,9},0,.01,0,.1)["verdict"]);
            Assert.AreEqual("inconclusive",OptimizeTools.Score(baseline,new[]{9.9,9.9,9.9,9.9,9.9},0,.01,0,.1)["verdict"]);
        }

        [Test] public void BenchmarkComparesThreeAlternativesAndRestoresEveryProperty()
        {
            if (SystemInfo.graphicsDeviceType==GraphicsDeviceType.Null || GraphicsSettings.currentRenderPipeline)
                Assert.Ignore("The comparison needs a built-in pipeline camera.");
            var cube=GameObject.CreatePrimitive(PrimitiveType.Cube);
            var rig=new GameObject("Paired measurement camera");
            try
            {
                var camera=rig.AddComponent<Camera>();
                camera.enabled=false;
                camera.transform.position=Vector3.back*5;
                camera.clearFlags=CameraClearFlags.Color;
                var r=cube.GetComponent<Renderer>();
                r.receiveShadows=true;
                r.reflectionProbeUsage=ReflectionProbeUsage.BlendProbes;
                r.shadowCastingMode=ShadowCastingMode.On;
                var args=new Map { ["camera"]=ToolRegistry.GetObjectId(camera), ["target"]=ToolRegistry.GetObjectId(cube),
                    ["action"]="benchmark", ["timingSamples"]=5 };
                var result=(Map)OptimizeTools.Run(args);
                TestContext.WriteLine("Benchmark: "+MiniJSON.Serialize(result));
                Assert.IsFalse(result.ContainsKey("error"),MiniJSON.Serialize(result));
                var trials=(List<Map>)result["trials"];
                Assert.AreEqual(3,trials.Count);
                foreach (var t in trials)
                {
                    Assert.AreEqual(5,((double[])t["baselineMs"]).Length);
                    Assert.AreEqual(5,((double[])t["trialMs"]).Length);
                    Assert.IsTrue(t.ContainsKey("maxChannelError"));
                }
                Assert.AreEqual(true,r.receiveShadows);
                Assert.AreEqual(ReflectionProbeUsage.BlendProbes,r.reflectionProbeUsage);
                Assert.AreEqual(ShadowCastingMode.On,r.shadowCastingMode);
                Assert.IsNull(camera.targetTexture);
                args["action"]="preview";
                args["strategy"]="receiveShadows";
                var preview=(Map)OptimizeTools.Run(args);
                args["action"]="apply";
                args["expectedPlanHash"]=preview["planHash"];
                args["strategy"]="reflectionProbeUsage";
                Assert.AreEqual("STALE_PLAN",((Map)OptimizeTools.Run(args))["code"]);
                args.Remove("strategy");
                args["action"]="preview";
                args["maxChannelError"]=0.03;
                var legacy=(Map)OptimizeTools.Run(args);
                Assert.AreEqual(.03,((Map)legacy["plan"])["maxChannelError"]);
                args["action"]="apply";
                args["expectedPlanHash"]=legacy["planHash"];
                void ChangeView(Camera c) { if (c==camera) c.cullingMask=0; }
                Camera.onPostRender+=ChangeView;
                try { Assert.AreEqual("STALE_PLAN",((Map)OptimizeTools.Run(args))["code"]); }
                finally { Camera.onPostRender-=ChangeView; }
                Assert.AreEqual(ShadowCastingMode.On,r.shadowCastingMode);
            }
            finally { Object.DestroyImmediate(cube); Object.DestroyImmediate(rig); }
        }

        [Test] public void RgbErrorUsesAllChannelsAndIgnoresAlpha()
        {
            Assert.AreEqual(1.0/3,OptimizeTools.MeanError(new[]{new Color32(0,0,0,0)},new[]{new Color32(255,0,0,255)}),1e-10);
        }

        [Test] public void RevertGuardsNewerPropertyValueAndBudgetGuardsAcceptance()
        {
            var go=GameObject.CreatePrimitive(PrimitiveType.Cube);
            try
            {
                var renderer=go.GetComponent<Renderer>();
                var plan=ReviewedSceneChange.Plan(renderer,"shadowCastingMode",(int)ShadowCastingMode.Off);
                renderer.shadowCastingMode=ShadowCastingMode.Off;
                string token=ReviewedSceneChange.Store("optimize",plan,false);
                var args=new Map{["action"]="accept",["checkpoint"]=token};
                Assert.AreEqual("OBJECTIVE_NOT_MET",((Map)OptimizeTools.Run(args))["code"]);
                renderer.shadowCastingMode=ShadowCastingMode.TwoSided;
                args["action"]="revert";
                Assert.AreEqual("STALE_CHECKPOINT",((Map)OptimizeTools.Run(args))["code"]);
                Assert.AreEqual(ShadowCastingMode.TwoSided,renderer.shadowCastingMode);
                renderer.shadowCastingMode=ShadowCastingMode.Off;
                Assert.IsFalse(((Map)OptimizeTools.Run(args)).ContainsKey("error"));
                Assert.AreEqual(ShadowCastingMode.On,renderer.shadowCastingMode);
            }
            finally { Object.DestroyImmediate(go); }
        }

        [Test] public void CameraTrialMeasuresCastersAndRestoresOriginalRenderTarget()
        {
            if (SystemInfo.graphicsDeviceType==GraphicsDeviceType.Null || GraphicsSettings.currentRenderPipeline)
                Assert.Ignore("This test requires a graphics device and the built-in pipeline.");
            var cube=GameObject.CreatePrimitive(PrimitiveType.Cube);
            var rig=new GameObject("Measurement camera");
            try
            {
                var camera=rig.AddComponent<Camera>(); camera.enabled=false;
                camera.transform.position=cube.transform.position-Vector3.forward*5;
                camera.clearFlags=CameraClearFlags.Color;
                var args=new Map { ["camera"]=ToolRegistry.GetObjectId(camera), ["target"]=ToolRegistry.GetObjectId(cube), ["maxMeanPixelError"]=1.0 };
                args["timingSamples"]=10;
                Assert.IsTrue(((Map)OptimizeTools.Run(args)).ContainsKey("error"));
                args["timingSamples"]=3;
                var preview=(Map)OptimizeTools.Run(args);
                Assert.IsFalse(preview.ContainsKey("error"),MiniJSON.Serialize(preview));
                args["action"]="apply"; args["expectedPlanHash"]=preview["planHash"];
                args["timingSamples"]=2;
                Assert.AreEqual("STALE_PLAN",((Map)OptimizeTools.Run(args))["code"]);
                args["timingSamples"]=3;
                var result=(Map)OptimizeTools.Run(args);
                Assert.IsFalse(result.ContainsKey("error"),MiniJSON.Serialize(result));
                Assert.AreEqual(true,result["eligibleToAccept"]);
                Assert.AreEqual(3,((double[])result["baselineSamplesMs"]).Length);
                Assert.AreEqual(3,((double[])result["trialSamplesMs"]).Length);
                Assert.GreaterOrEqual((double)result["baselineMedianMs"],0);
                Assert.AreEqual((double)result["trialMedianMs"]-(double)result["baselineMedianMs"],(double)result["medianDeltaMs"]);
                Assert.IsNull(camera.targetTexture);
                Assert.IsTrue((double)result["meanPixelError"]>=0);
                Assert.IsFalse(((Map)OptimizeTools.Run(new Map{["action"]="accept",["checkpoint"]=result["checkpoint"]})).ContainsKey("error"));
            }
            finally { Object.DestroyImmediate(rig); Object.DestroyImmediate(cube); }
        }
    }
}
#endif
