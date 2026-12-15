#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.Reflection;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;
#if UNITY_MCP_HAS_URP
using UnityEngine.Rendering.Universal;
#endif
using Map = System.Collections.Generic.Dictionary<string, object>;

namespace UnityMCP
{
    internal static class RenderResources
    {
        const string StatsUri = "unity://rendering/stats";
        const string FeaturesUri = "unity://pipeline/renderer-features";
        const string VolumesUri = "unity://scene/volumes";

        internal static Map Describe(string uri)
        {
            if (uri != FeaturesUri && uri != VolumesUri && uri != StatsUri)
                return Unsupported("Unknown rendering resource.");
            if (ToolDenylist.IsDisabled("manage_rendering")) return ToolDenylist.Error("manage_rendering");
            if (uri == StatsUri && ToolDenylist.IsDisabled("manage_profiler")) return ToolDenylist.Error("manage_profiler");
            try
            {
                if (uri == StatsUri) return Stats();
                return uri == FeaturesUri ? Features() : Volumes();
            }
            catch (Exception e)
            {
                return Unsupported("Unity could not provide this snapshot (" + e.GetType().Name + ").");
            }
        }

        static Map Unsupported(string reason) => new Map { ["supported"] = false, ["reason"] = reason };
        static string Clip(string s) => s?.Length > 128 ?
            s.Substring(0, char.IsHighSurrogate(s[127]) ? 127 : 128) + "…" : s;
        static object Number(double value) => double.IsNaN(value) || double.IsInfinity(value) ? null : (object)value;

        static Map Stats()
        {
            if (SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null)
                return Unsupported("No graphics device. Open a graphical Editor session.");
            // Unity 6.6 removed the public batches property. Categories can overlap
            // and cannot reconstruct a total. Never start a profiler or capture.
            var batches = typeof(UnityStats).GetProperty("batches", BindingFlags.Static | BindingFlags.Public);
            var result = new Map {
                ["supported"] = true, ["source"] = "UnityStats", ["scope"] = "latest Editor counters, possibly stale",
                ["drawCalls"] = UnityStats.drawCalls, ["setPassCalls"] = UnityStats.setPassCalls,
                ["triangles"] = UnityStats.triangles, ["vertices"] = UnityStats.vertices,
                ["shadowCasters"] = UnityStats.shadowCasters, ["batches"] = batches?.GetValue(null),
                ["dynamicBatches"] = UnityStats.dynamicBatches, ["staticBatches"] = UnityStats.staticBatches,
                ["instancedBatches"] = UnityStats.instancedBatches, ["timing"] = "unavailable"
            };
            var unavailable = new List<object>();
            if (result["batches"] == null) unavailable.Add("batches");
            try
            {
                var samples = new FrameTiming[1];
                if (FrameTimingManager.GetLatestTimings(1, samples) == 1)
                {
                    var sample = samples[0];
                    result["timing"] = "latest FrameTimingManager sample, may differ from counters";
                    if (sample.cpuFrameTime > 0) result["cpuFrameMs"] = Number(sample.cpuFrameTime);
                    if (sample.gpuFrameTime > 0) result["gpuFrameMs"] = Number(sample.gpuFrameTime);
                }
            }
            catch (Exception) { /* Frame timings are optional. Keep the rendering counters. */ }
            foreach (var key in new[] { "cpuFrameMs", "gpuFrameMs" })
                if (!result.TryGetValue(key, out var value) || value == null) unavailable.Add(key);
            result["unavailable"] = unavailable;
            return result;
        }

        static Map Features()
        {
#if !UNITY_MCP_HAS_URP
            return Unsupported("Renderer feature inspection requires Universal RP 17 or newer.");
#else
            if (!(GraphicsSettings.currentRenderPipeline is UniversalRenderPipelineAsset asset))
                return Unsupported("The current quality setting does not use Universal RP.");

            // Read only the pipeline's two known fields. Avoid constructing renderers,
            // serializing custom features or calling their configuration methods.
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
            var type = typeof(UniversalRenderPipelineAsset);
            if (!(type.GetField("m_RendererDataList", flags)?.GetValue(asset) is ScriptableRendererData[] data) ||
                !(type.GetField("m_DefaultRendererIndex", flags)?.GetValue(asset) is int defaultIndex))
                return Unsupported("The installed URP renderer list layout is unavailable.");
            var rows = new List<object>();
            int remaining = 64;
            bool truncated = data.Length > 16;
            for (int i = 0; i < Math.Min(16, data.Length); i++)
            {
                var renderer = data[i];
                var row = new Map { ["index"] = i, ["default"] = i == defaultIndex, ["missing"] = renderer == null };
                rows.Add(row);
                if (renderer == null) continue;
                row["name"] = Clip(renderer.name);
                row["type"] = Clip(renderer.GetType().Name);
                var features = renderer.rendererFeatures;
                var items = new List<object>();
                row["features"] = items;
                row["featureCount"] = features.Count;
                for (int j = 0; j < features.Count && remaining > 0; j++, remaining--)
                {
                    var f = features[j];
                    items.Add(f == null ? new Map { ["index"] = j, ["missing"] = true } :
                        new Map { ["index"] = j, ["name"] = Clip(f.name), ["type"] = Clip(f.GetType().Name),
                            ["active"] = f.isActive });
                }
                truncated |= items.Count < features.Count;
            }
            return new Map { ["supported"] = true, ["pipeline"] = Clip(asset.name), ["defaultRendererIndex"] = defaultIndex,
                ["rendererCount"] = data.Length, ["renderers"] = rows, ["truncated"] = truncated };
#endif
        }

        static Map Volumes()
        {
#if !UNITY_MCP_HAS_SRP_CORE
            return Unsupported("Volume inspection requires SRP Core 17 or newer.");
#else
            var all = ScreenGeometry.FindAll<Volume>(includeInactive: true);
            var rows = new List<object>();
            int remaining = 128;
            bool truncated = all.Length > 48;
            for (int i = 0; i < Math.Min(all.Length, 48); i++)
            {
                var v = all[i];
                if (v == null) continue;
                var go = v.gameObject;
                // Volume.profile would instantiate a private copy. Report only
                // the shared asset and whether an instance already exists.
                var shared = v.sharedProfile;
                var overrides = new List<object>();
                var row = new Map { ["instanceId"] = ToolRegistry.GetObjectId(v), ["name"] = Clip(go.name),
                    ["scene"] = Clip(go.scene.name), ["layer"] = go.layer, ["enabled"] = v.isActiveAndEnabled,
                    ["mode"] = v.isGlobal ? "global" : "local", ["priority"] = Number(v.priority),
                    ["weight"] = Number(v.weight), ["blendDistance"] = Number(v.blendDistance),
                    ["hasInstantiatedProfile"] = v.HasInstantiatedProfile(),
                    ["sharedProfile"] = shared == null ? null : Clip(shared.name), ["sharedOverrides"] = overrides };
                rows.Add(row);
                if (shared == null) continue;
                var components = shared.components;
                row["overrideCount"] = components.Count;
                for (int j = 0; j < components.Count && remaining > 0; j++, remaining--)
                {
                    var component = components[j];
                    overrides.Add(component == null ? new Map { ["missing"] = true } :
                        new Map { ["type"] = Clip(component.GetType().Name), ["active"] = component.active });
                }
                truncated |= overrides.Count < components.Count;
            }
            return new Map { ["supported"] = true, ["count"] = all.Length, ["volumes"] = rows,
                ["pipelineActive"] = GraphicsSettings.currentRenderPipeline != null, ["truncated"] = truncated };
#endif
        }
    }
}
#endif
