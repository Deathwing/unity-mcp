#if UNITY_EDITOR
using System;
using System.IO;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;
using A = UnityMCP.GraphAuthoringApi;
using Map = System.Collections.Generic.Dictionary<string, object>;
using Object = UnityEngine.Object;

namespace UnityMCP
{
    internal static partial class ShaderGraphTools
    {
        static object RenderGraphPreview(Map args)
        {
            if (!SG.Available) return ToolError.NotSupported("Shader Graph is required.",InstallHint);
            if (!LoadGraph(args,out var path,out _,out var error)) return error;
            var shader=AssetDatabase.LoadAssetAtPath<Shader>(path);
            if (!shader || ShaderUtil.ShaderHasError(shader)) return ToolError.InvalidArgs("The graph must import as a shader without errors.");
            var hash=A.Hash(File.ReadAllText(path));
            if (args.ContainsKey("expectedSha256") && A.Str(args,"expectedSha256")!=hash)
                return ToolError.Make("STALE_PLAN","The imported graph differs from expectedSha256. Inspect it again.");
            if (SystemInfo.graphicsDeviceType==GraphicsDeviceType.Null || !shader.isSupported)
                return ToolError.NotSupported("Render preview requires a graphics device and a graph supported by the active render pipeline.");
            var material=new Material(shader){hideFlags=HideFlags.HideAndDontSave};
            PreviewRenderUtility preview=null;
            GameObject primitive=null;
            Texture2D texture=null;
            try
            {
                var surface=ToolRegistry.GetString(args,"surface","sphere");
                A.Require(surface=="sphere" || surface=="quad" || surface=="cube","Choose sphere, quad or cube.");
                int size=SceneAuthoringPlan.Integer(args,"size",256,64,512);
                var overrides=args.TryGetValue("properties",out var raw) ? A.Obj(raw) : new Map();
                foreach (var kv in overrides)
                    if (!TrySetMaterialProperty(material,kv.Key,kv.Value,out _,out var problem))
                        return ToolError.InvalidArgs(kv.Key+": "+problem["error"]);
                preview=new PreviewRenderUtility();
                primitive=GameObject.CreatePrimitive(surface=="sphere" ? PrimitiveType.Sphere : surface=="quad" ? PrimitiveType.Quad : PrimitiveType.Cube);
                primitive.hideFlags=HideFlags.HideAndDontSave;
                var mesh=primitive.GetComponent<MeshFilter>().sharedMesh;
                Object.DestroyImmediate(primitive);
                var camera=preview.camera;
                camera.orthographic=true;
                camera.orthographicSize=.8f;
                camera.nearClipPlane=.1f;
                camera.farClipPlane=10;
                camera.clearFlags=CameraClearFlags.SolidColor;
                camera.backgroundColor=new Color(.14f,.16f,.19f,1);
                camera.transform.rotation=surface=="quad" ? Quaternion.identity : Quaternion.Euler(18,-30,0);
                camera.transform.position=-camera.transform.forward*3;
                preview.lights[0].intensity=1.2f;
                preview.lights[0].transform.rotation=Quaternion.Euler(35,-35,0);
                preview.BeginStaticPreview(new Rect(0,0,size,size));
                try { preview.DrawMesh(mesh,Matrix4x4.identity,material,0); preview.Render(true); }
                finally { texture=preview.EndStaticPreview(); }
                var result=CaptureCore.EncodeResult(texture,null,true,0);
                result["asset"]=path; result["sha256"]=hash; result["surface"]=surface;
                result["shader"]=shader.name; result["properties"]=overrides;
                result["pixelHash"]=Hash128.Compute(texture.GetRawTextureData()).ToString();
                return result;
            }
            catch (ArgumentException e) { return ToolError.InvalidArgs(e.Message); }
            finally
            {
                if (texture) Object.DestroyImmediate(texture);
                if (primitive) Object.DestroyImmediate(primitive);
                preview?.Cleanup();
                Object.DestroyImmediate(material);
            }
        }
    }
}
#endif
