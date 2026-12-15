using System;
using System.IO;
using UnityEngine;
using UnityEngine.Rendering;
using Map = System.Collections.Generic.Dictionary<string, object>;

namespace UnityMCP.Runtime
{
    internal static class PlayerOffscreenCapture
    {
        internal const string Description = "Render an active camera into a temporary texture, even in a hidden development player. Params: camera (absolute hierarchy path), width/height (64–2048, default 640x360), outputPath, includeInlineImage, allowBlank. Camera-space/world content only; screen overlays, IMGUI and screen-space UI Toolkit panels are excluded. Requires graphics and a supported render pipeline.";
        internal static object Capture(Map args)
        {
            foreach (string key in args.Keys)
                if (key != "camera" && key != "width" && key != "height" && key != "outputPath" &&
                    key != "allowBlank" && key != "includeInlineImage" && key != PlayerArgs.TimeoutKey)
                    throw new PlayerCommandException("INVALID_ARGS", "Unknown camera capture parameter: " + key);
            string cameraPath = PlayerArgs.Str(args,"camera");
            if (cameraPath == null || !cameraPath.StartsWith("/",StringComparison.Ordinal) || cameraPath.Length > 384)
                throw new PlayerCommandException("INVALID_ARGS","Provide an absolute camera hierarchy path up to 384 characters.");
            int width = Dimension(args,"width",640), height = Dimension(args,"height",360);
            string output = PlayerArgs.Str(args,"outputPath");
            if (output != null && !Path.IsPathRooted(output)) throw new PlayerCommandException("INVALID_ARGS","outputPath must be absolute in the player.");
            bool inline = output == null || PlayerArgs.Bool(args,"includeInlineImage",false);
#if !UNITY_MCP_HAS_IMAGECONVERSION
            return PlayerArgs.Error("MODULE_MISSING","Enable the Image Conversion module and rebuild the development player.");
#else
            if (SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null)
                return PlayerArgs.Error("NO_GRAPHICS","Offscreen rendering requires a graphics device. Launch with graphics enabled and Run In Background.");
            var camera = PhysicsEventTrace.Resolve(cameraPath).GetComponent<Camera>();
            if (!camera) throw new PlayerCommandException("CAMERA_NOT_FOUND","No Camera component at " + cameraPath);
            var priorTarget = camera.targetTexture;
            var priorActive = RenderTexture.active;
            RenderTexture rt = null;
            Texture2D texture = null;
            try
            {
                rt = RenderTexture.GetTemporary(width,height,24,RenderTextureFormat.ARGB32,RenderTextureReadWrite.Default,1);
                RenderTexture.active = rt;
                GL.Clear(true,true,Color.black);
                string method;
                if (GraphicsSettings.currentRenderPipeline == null)
                {
                    camera.targetTexture = rt;
                    camera.Render();
                    method = "Camera.Render";
                }
                else
                {
                    var request = new RenderPipeline.StandardRequest { destination = rt };
                    if (!RenderPipeline.SupportsRenderRequest(camera,request))
                        return PlayerArgs.Error("OFFSCREEN_PIPELINE_UNSUPPORTED","This render pipeline does not support a standard render request for the selected camera.");
                    RenderPipeline.SubmitRenderRequest(camera,request);
                    method = "RenderPipeline.StandardRequest";
                }
                RenderTexture.active = rt;
                texture = new Texture2D(width,height,TextureFormat.RGB24,false);
                texture.ReadPixels(new Rect(0,0,width,height),0,0,false);
                texture.Apply(false);
                var stats = PixelStats.Analyze(texture.GetPixels32());
                if (stats.Uniform && !PlayerArgs.Bool(args,"allowBlank",false))
                    return PlayerArgs.Error("CAPTURE_BLANK","Offscreen camera rendered a uniform frame.",null,
                        new Map { ["camera"] = cameraPath, ["uniformColor"] = stats.UniformHex, ["frame"] = Time.frameCount });
                var png = texture.EncodeToPNG();
                if (inline && png.Length > 4 * 1024 * 1024) return PlayerArgs.Error("INLINE_TOO_LARGE","Use outputPath without an inline copy, or reduce the capture dimensions.");
                var result = new Map {
                    ["ok"] = true, ["source"] = "offscreen-camera", ["camera"] = cameraPath,
                    ["frame"] = Time.frameCount, ["method"] = method, ["width"] = width, ["height"] = height,
                    ["bytes"] = png.Length, ["blank"] = stats.Uniform, ["window"] = PlayerWindow.Describe(),
                    ["screenOverlaysIncluded"] = false
                };
                if (output != null)
                {
                    var directory = Path.GetDirectoryName(output);
                    if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
                    File.WriteAllBytes(output,png);
                    result["outputPath"] = output;
                }
                if (inline)
                {
                    result["image"] = Convert.ToBase64String(png);
                    result["format"] = "png"; result["encoding"] = "base64";
                    result["inlineWidth"] = width; result["inlineHeight"] = height;
                }
                return result;
            }
            finally
            {
                if (camera && camera.targetTexture != priorTarget) camera.targetTexture = priorTarget;
                RenderTexture.active = priorActive;
                if (texture) UnityEngine.Object.Destroy(texture);
                if (rt) RenderTexture.ReleaseTemporary(rt);
            }
#endif
        }

        static int Dimension(Map args, string name, int fallback)
        {
            if (!args.TryGetValue(name,out var raw)) return fallback;
            if (raw is int || raw is long || raw is float || raw is double)
            {
                var value = Convert.ToDouble(raw);
                if (value >= 64 && value <= 2048 && value == Math.Truncate(value)) return (int)value;
            }
            throw new PlayerCommandException("INVALID_ARGS",name + " must be an integer from 64 through 2048.");
        }
    }
}
