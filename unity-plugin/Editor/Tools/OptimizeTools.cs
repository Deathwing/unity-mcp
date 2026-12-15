#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;
using Map = System.Collections.Generic.Dictionary<string, object>;
using Object = UnityEngine.Object;

namespace UnityMCP
{
    internal static class OptimizeTools
    {
        const int Width=160, Height=90;
        internal static double MeanError(Color32[] a, Color32[] b)
        {
            if (a.Length != b.Length || a.Length==0) throw new ArgumentException("Expected equally sized nonempty RGB frames.");
            long error=0;
            for (int i=0;i<a.Length;i++)
                error+=Math.Abs(a[i].r-b[i].r)+Math.Abs(a[i].g-b[i].g)+Math.Abs(a[i].b-b[i].b);
            return error/(a.Length*3.0*255.0);
        }

        // Time only the render and synchronous readback. Allocation and image
        // analysis are separate from the measured operation.
        static Color32[] Capture(Camera camera, int samples, Map report, string phase)
        {
            var previous=RenderTexture.active;
            var oldTarget=camera.targetTexture;
            var rt=RenderTexture.GetTemporary(Width,Height,24,RenderTextureFormat.ARGB32);
            Texture2D texture=null;
            try
            {
                camera.targetTexture=rt;
                texture=new Texture2D(Width,Height,TextureFormat.RGB24,false);
                var elapsed=new double[samples];
                var timer=new System.Diagnostics.Stopwatch();
                for(int i=-1;i<samples;i++)
                {
                    timer.Restart();
                    camera.Render();
                    RenderTexture.active=rt;
                    texture.ReadPixels(new Rect(0,0,Width,Height),0,0,false);
                    timer.Stop();
                    if(i>=0) elapsed[i]=timer.Elapsed.TotalMilliseconds;
                }
                if(samples>0)
                {
                    report[phase+"SamplesMs"]=elapsed;
                    var sorted=elapsed.OrderBy(t=>t).ToArray();
                    report[phase+"MedianMs"]=(sorted[samples/2]+sorted[(samples-1)/2])*0.5;
                }
                return texture.GetPixels32();
            }
            finally
            {
                if (camera) camera.targetTexture=oldTarget;
                RenderTexture.active=previous;
                if (texture) Object.DestroyImmediate(texture);
                RenderTexture.ReleaseTemporary(rt);
            }
        }

        static Map Counters(Camera camera,Renderer selected)
        {
            int visible=0,casters=0;
            bool selectedVisible=false;
            var planes=GeometryUtility.CalculateFrustumPlanes(camera);
            foreach (var root in selected.gameObject.scene.GetRootGameObjects())
            foreach (var renderer in root.GetComponentsInChildren<Renderer>(false))
            {
                if (!renderer.enabled || renderer.forceRenderingOff || (camera.cullingMask & (1<<renderer.gameObject.layer))==0 ||
                    !GeometryUtility.TestPlanesAABB(planes,renderer.bounds)) continue;
                visible++;
                if (renderer==selected) selectedVisible=true;
                if (renderer.shadowCastingMode!=ShadowCastingMode.Off) casters++;
            }
            return new Map { ["frustumRenderers"]=visible, ["frustumShadowCasters"]=casters, ["targetInFrustum"]=selectedVisible };
        }

        // A/B and B/A alternate to expose warm-up and order effects. A positive
        // paired saving is favourable. Never use a caster count as a timing proxy.
        internal static Map Score(double[] baseline, double[] trial, double error, double budget, double peak, double limit)
        {
            if (baseline.Length != trial.Length || baseline.Length < 3)
                throw new ArgumentException("At least three paired timings are required.");
            double Median(IEnumerable<double> numbers)
            {
                var a=numbers.OrderBy(v=>v).ToArray();
                return (a[a.Length/2]+a[(a.Length-1)/2])*0.5;
            }
            var savings=baseline.Zip(trial,(b,t)=>b-t).ToArray();
            double saved=Median(savings), spread=Median(savings.Select(d=>Math.Abs(d-saved)));
            double floor=Math.Max(0.05,Math.Max(2*spread,0.05*Median(baseline)));
            int wins=savings.Count(d=>d>0);
            bool fidelity=error<=budget && peak<=limit;
            bool faster=saved>floor && wins*4>=3*savings.Length;
            return new Map { ["baselineMs"]=baseline, ["trialMs"]=trial, ["medianSavedMs"]=saved,
                ["noiseFloorMs"]=floor, ["wins"]=wins, ["maxMeanError"]=error, ["maxChannelError"]=peak,
                ["verdict"]=!fidelity?"visual-regression":faster?"improved":"inconclusive" };
        }

        static double PeakError(Color32[] a,Color32[] b)
        {
            double peak=0;
            for (int j=0;j<a.Length;j++)
                peak=Math.Max(peak,Math.Max(Math.Abs(a[j].r-b[j].r),Math.Max(Math.Abs(a[j].g-b[j].g),Math.Abs(a[j].b-b[j].b)))/255.0);
            return peak;
        }

        static int Value(Renderer target,string property) => ReviewedSceneChange.Read(target,property);
        static void SetTrial(Renderer target,string property,int value)
        {
            switch(property)
            {
                case "shadowCastingMode": target.shadowCastingMode=(ShadowCastingMode)value; break;
                case "receiveShadows": target.receiveShadows=value!=0; break;
                case "reflectionProbeUsage": target.reflectionProbeUsage=(ReflectionProbeUsage)value; break;
                default: throw new ArgumentException("Unsupported optimization.");
            }
        }

        static string Signature(Camera camera,Renderer renderer)
        {
            if (!camera || !renderer || camera.gameObject.scene!=renderer.gameObject.scene ||
                !SceneQueryTools.Editable(renderer) || !SceneAuthoringPlan.Stable)
                throw new InvalidOperationException("The selected renderer or camera changed scene during the trial.");
            var bg=camera.backgroundColor;
            return SceneAuthoringPlan.Hash(new Map {
                ["camera"]=ToolRegistry.GetObjectId(camera), ["renderer"]=ToolRegistry.GetObjectId(renderer),
                ["view"]=MatrixValues(camera.worldToCameraMatrix), ["projection"]=MatrixValues(camera.projectionMatrix),
                ["object"]=MatrixValues(renderer.localToWorldMatrix), ["layer"]=renderer.gameObject.layer,
                ["active"]=renderer.gameObject.activeInHierarchy && renderer.enabled && !renderer.forceRenderingOff,
                ["mask"]=camera.cullingMask, ["clear"]=(int)camera.clearFlags, ["color"]=new[]{bg.r,bg.g,bg.b,bg.a},
                ["materials"]=renderer.sharedMaterials.Select(m=>m?ToolRegistry.GetObjectId(m):null).ToArray()
            });
        }

        static Map Compare(Camera camera,Renderer renderer,string property,int samples,double budget,double peakLimit)
        {
            int original=Value(renderer,property);
            string expected=Signature(camera,renderer);
            var baseline=new double[samples];
            var trial=new double[samples];
            double error=0,peak=0;
            Color32[] Measure(bool alternative,int i)
            {
                McpCancellation.ThrowIfCancellationRequested();
                if (!SceneAuthoringPlan.Stable || !renderer || !camera || Value(renderer,property)!=original)
                    throw new InvalidOperationException("The selected object or Editor changed during the benchmark.");
                var data=new Map();
                try
                {
                    if (alternative) SetTrial(renderer,property,0);
                    var pixels=Capture(camera,1,data,"render");
                    if (Signature(camera,renderer)!=expected || Value(renderer,property)!=(alternative?0:original))
                        throw new InvalidOperationException("The renderer changed during a measurement.");
                    (alternative?trial:baseline)[i]=(double)data["renderMedianMs"];
                    return pixels;
                }
                finally
                {
                    if (alternative && renderer && Value(renderer,property)==0) SetTrial(renderer,property,original);
                }
            }

            for(int i=0;i<samples;i++)
            {
                var a=Measure(i%2!=0,i);
                var b=Measure(i%2==0,i);
                error=Math.Max(error,MeanError(a,b));
                peak=Math.Max(peak,PeakError(a,b));
            }
            var score=Score(baseline,trial,error,budget,peak,peakLimit);
            score["property"]=property;
            score["before"]=original;
            score["after"]=0;
            return score;
        }

        static object Benchmark(Map args,Camera camera,Renderer renderer,int samples,double budget,Map counters)
        {
            if (samples<3) return ToolError.InvalidArgs("Use 3–9 pairs for a benchmark.");
            if (!Equals(counters["targetInFrustum"],true)) return ToolError.Make("NO_CANDIDATE","Select a renderer in the frustum.");
            double peak=SceneAuthoringPlan.Number(args,"maxChannelError",0.15,0,1);
            var trials=new List<Map>();
            foreach (string property in new[]{"shadowCastingMode","receiveShadows","reflectionProbeUsage"})
            {
                if (Value(renderer,property)==0) continue;
                trials.Add(Compare(camera,renderer,property,samples,budget,peak));
            }
            var best=trials.Where(t=>Equals(t["verdict"],"improved"))
                .OrderByDescending(t=>(double)t["medianSavedMs"]).FirstOrDefault();
            return new Map { ["trials"]=trials, ["recommendation"]=best?["property"], ["applied"]=false,
                ["measurement"]="Paired 160x90 Editor camera renders and synchronous CPU readback. Validate in a target build.",
                ["result"]=best!=null?"candidate":trials.Count==0?"no-candidate":"no-verified-win" };
        }

        [MCPTool("optimize",Description="Benchmark renderer alternatives against paired timing and image budgets.",
            Details="Benchmark generates shadow, shadow reception and reflection probe alternatives. Use 3–9 pairs (default 5), maxMeanPixelError and maxChannelError. Preview then apply a strategy with its hash, accept or revert by checkpoint. Timings include CPU readback.",Tags=new[]{"rendering","gameobjects"})]
        [MCPParam("action",EnumValues=new[]{"preview","apply","accept","revert","benchmark"},Description="Default preview.")]
        [MCPParam("strategy",EnumValues=new[]{"shadowCastingMode","receiveShadows","reflectionProbeUsage"})]
        [MCPParam("maxChannelError",Type="number",Description="Peak RGB channel error on benchmark. Default 0.15.")]
        [MCPParam("teamToken",Description="If reserved, pass the target's team token.")]
        [MCPParam("target",JsonSchema=ReflectionTools.TargetSchema,Description="Renderer or sole-renderer GameObject.")]
        [MCPParam("camera",JsonSchema=ReflectionTools.TargetSchema,Description="Explicit camera component or its GameObject in the same scene.")]
        [MCPParam("maxMeanPixelError",Type="number",Description="Maximum normalized mean absolute RGB error, 0 to 1. Default 0.01.")]
        [MCPParam("timingSamples",Type="integer",Description="0–9 timed renders and synchronous readbacks after warm-up per phase. Default 0.")]
        [MCPParam("expectedPlanHash",Description="Repeat the preview hash on apply.")]
        [MCPParam("checkpoint",Description="Token from apply; required for accept/revert.")]
        internal static object Run(Map args)
        {
            if (!SceneAuthoringPlan.Stable) return ToolError.NotSupported("Optimization requires stable Edit mode.");
            try
            {
                var action=ToolRegistry.GetString(args,"action","preview");
                if (action=="accept" || action=="revert") return ReviewedSceneChange.Finish("optimize",action,args);
                if (action!="preview" && action!="apply" && action!="benchmark") return ToolError.InvalidArgs("Use benchmark, preview, apply, accept or revert.");
                var renderer=ReviewedSceneChange.One<Renderer>(ReviewedSceneChange.Resolve(args,"target"));
                var camera=ReviewedSceneChange.One<Camera>(ReviewedSceneChange.Resolve(args,"camera"));
                if (camera.gameObject.scene!=renderer.gameObject.scene) return ToolError.InvalidArgs("Camera and renderer must share a loaded scene.");
                if (GraphicsSettings.currentRenderPipeline || SystemInfo.graphicsDeviceType==GraphicsDeviceType.Null)
                    return ToolError.NotSupported("Image comparison requires the built-in render pipeline and a graphics device.");
                if (!SceneQueryTools.Editable(renderer)) return ToolError.NotSupported("Select an editable renderer.");
                var reservation=TeamTools.Guard(args,new Object[]{renderer});
                if (reservation!=null) return reservation;
                if (camera.clearFlags!=CameraClearFlags.Color && camera.clearFlags!=CameraClearFlags.Skybox)
                    return ToolError.NotSupported("Use a camera that clears its color buffer or renders a skybox.");
                var budget=SceneAuthoringPlan.Number(args,"maxMeanPixelError",.01,0,1);
                var samples=SceneAuthoringPlan.Integer(args,"timingSamples",action=="benchmark"?5:0,0,9);
                if (action=="benchmark") return Benchmark(args,camera,renderer,samples,budget,Counters(camera,renderer));
                string property=ToolRegistry.GetString(args,"strategy","shadowCastingMode");
                if (property!="shadowCastingMode" && property!="receiveShadows" && property!="reflectionProbeUsage")
                    return ToolError.InvalidArgs("Select a supported renderer strategy.");
                bool measured=args.ContainsKey("strategy") || args.ContainsKey("maxChannelError");
                if (measured && !args.ContainsKey("timingSamples")) samples=5;
                if (measured && samples<3) return ToolError.InvalidArgs("Select at least 3 paired measurements.");
                var peak=SceneAuthoringPlan.Number(args,"maxChannelError",0.15,0,1);
                var plan=ReviewedSceneChange.Plan(renderer,property,0);
                if (measured) plan["maxChannelError"]=peak;
                var signature=Signature(camera,renderer);
                plan["viewSignature"]=signature;
                plan["cameraId"]=ToolRegistry.GetObjectId(camera);
                plan["worldToCamera"]=MatrixValues(camera.worldToCameraMatrix);
                plan["projection"]=MatrixValues(camera.projectionMatrix);
                plan["cullingMask"]=camera.cullingMask;
                plan["maxMeanPixelError"]=budget;
                plan["timingSamples"]=samples;
                var baseline=Counters(camera,renderer);
                plan["baselineCounters"]=baseline;
                var hash=SceneAuthoringPlan.Hash(plan);
                var report=new Map { ["plan"]=plan, ["planHash"]=hash, ["applied"]=false,
                    ["measurement"]="160x90 paired camera renders; normalized mean RGB difference and same-scene frustum caster counts. No GPU timing or occlusion measurement." };
                if (action=="apply" && !Equals(hash,ToolRegistry.GetString(args,"expectedPlanHash")))
                    return ToolError.Make("STALE_PLAN","Preview the current target, camera and budget before applying.",extra:report);
                if (!Equals(baseline["targetInFrustum"],true) || Value(renderer,property)==0)
                    return ToolError.Make("NO_CANDIDATE","Select a visible renderer with the proposed setting enabled.",extra:report);
                var before=Capture(camera,samples,report,"baseline");
                long sum=0;
                foreach (var pixel in before) sum+=pixel.r+pixel.g+pixel.b;
                report["baselineMeanRgb"]=sum/(before.Length*3.0*255);
                if (signature!=Signature(camera,renderer) || Value(renderer,property)!=(int)plan["before"])
                    return ToolError.Make("STALE_PLAN","The camera or target changed during baseline measurement.");
                if (action=="preview") return report;
                var trial=measured?Compare(camera,renderer,property,samples,budget,peak):null;
                if (measured)
                {
                    report["paired"]=trial;
                    if (!Equals(trial["verdict"],"improved")) return ToolError.Make("OBJECTIVE_NOT_MET","No verified improvement. Nothing applied.",extra:report);
                }
                reservation=TeamTools.Guard(args,new Object[]{renderer});
                if (reservation!=null) return reservation;
                if (signature!=Signature(camera,renderer) || Value(renderer,property)!=(int)plan["before"] ||
                    SceneAuthoringPlan.Hash(baseline)!=SceneAuthoringPlan.Hash(Counters(camera,renderer)))
                    return ToolError.Make("STALE_PLAN","The target changed during measurement.");
                SceneAuthoringPlan.WithUndo("Trial renderer setting",()=>{
                    ReviewedSceneChange.Write(renderer,property,0);
                    var after=Capture(camera,samples,report,"trial");
                    if(samples>0)
                        report["medianDeltaMs"]=(double)report["trialMedianMs"]-(double)report["baselineMedianMs"];
                    var counters=Counters(camera,renderer);
                    double difference=MeanError(before,after);
                    bool eligible=(property!="shadowCastingMode" || (int)counters["frustumShadowCasters"]<(int)baseline["frustumShadowCasters"]) && difference<=budget;
                    if (signature!=Signature(camera,renderer) || Value(renderer,property)!=0 || (measured && (!eligible || PeakError(before,after)>peak)))
                        throw new InvalidOperationException("The final render failed the reviewed settings or fidelity budget.");
                    report["afterCounters"]=counters; report["meanPixelError"]=difference; report["eligibleToAccept"]=eligible;
                    report["checkpoint"]=ReviewedSceneChange.Store("optimize",plan,eligible);
                });
                TeamTools.RecordEdit(args,1);
                report["applied"]=true;
                return report;
            }
            catch (ArgumentException e) { return ToolError.InvalidArgs(e.Message); }
            catch (Exception e) { return ToolError.Make(ToolErrorCodes.ToolException,e.Message); }
        }
        static float[] MatrixValues(Matrix4x4 matrix)
        {
            var values=new float[16];
            for(int i=0;i<values.Length;i++) values[i]=matrix[i];
            return values;
        }
    }
}
#endif

