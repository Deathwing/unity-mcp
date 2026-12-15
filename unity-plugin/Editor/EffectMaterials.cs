// EffectMaterials — default materials for particles, lines and trails.
//
//   alpha     the render pipeline's shipped particle material: URP
//             "Packages/com.unity.render-pipelines.universal/Runtime/Materials/
//             ParticlesUnlit.mat" (shader "Universal Render Pipeline/Particles/
//             Unlit"), Built-in "Default-ParticleSystem.mat" ("Particles/Standard
//             Unlit"). Nothing is written to the project.
//   additive  a copy of the alpha material switched to additive blending
//             (fire, sparks, magic). Created ONCE under the authoring root
//             (<root>/Materials/MCP_ParticlesAdditive_<pipeline>.mat) and reused —
//             the only asset the effect tools create on their own.
//
// A pipeline without a shipped particle material (HDRP, custom SRP) gets a
// material asset created from the first available particle/unlit shader.

#if UNITY_EDITOR

using System;
using System.Collections.Generic;

using UnityEditor;

using UnityEngine;
using UnityEngine.Rendering;

namespace UnityMCP
{
    internal static class EffectMaterials
    {
        public const string UrpParticleMaterial = "Packages/com.unity.render-pipelines.universal/Runtime/Materials/ParticlesUnlit.mat";
        public const string UrpParticleShader = "Universal Render Pipeline/Particles/Unlit";
        public const string BuiltinParticleShader = "Particles/Standard Unlit";

        /// <summary>"URP", "HDRP", "BuiltIn" or the pipeline asset type name.</summary>
        public static string Pipeline()
        {
            var rp = GraphicsSettings.currentRenderPipeline;
            if (rp == null) return "BuiltIn";
            var kind = RenderingTools.PipelineKind(rp.GetType());
            return kind == "Custom" ? rp.GetType().Name : kind;
        }

        /// <summary>
        /// The default material for <paramref name="blend"/> ("alpha" | "additive").
        /// <paramref name="created"/> is the asset path when this call had to write one.
        /// </summary>
        public static Material Get(string blend, out string created, out string error)
        {
            created = null;
            error = null;
            var pipeline = Pipeline();
            var baseMat = ShippedAlpha(pipeline);
            if (blend != "additive")
            {
                if (baseMat != null) return baseMat;
                return CreateOrLoad($"MCP_ParticlesAlpha_{pipeline}", null, pipeline, false, out created, out error);
            }
            return CreateOrLoad($"MCP_ParticlesAdditive_{pipeline}", baseMat, pipeline, true, out created, out error);
        }

        private static Material ShippedAlpha(string pipeline)
        {
            if (pipeline == "URP")
            {
                var m = AssetDatabase.LoadAssetAtPath<Material>(UrpParticleMaterial);
                if (m != null) return m;
                return null;
            }
            if (pipeline == "BuiltIn")
            {
                try
                {
                    var m = AssetDatabase.GetBuiltinExtraResource<Material>("Default-ParticleSystem.mat");
                    if (m != null) return m;
                }
                catch { }
                try { return AssetDatabase.GetBuiltinExtraResource<Material>("Default-Particle.mat"); } catch { }
            }
            return null;
        }

        private static Shader FallbackShader(string pipeline)
        {
            var names = pipeline == "URP" ? new[] { UrpParticleShader, "Universal Render Pipeline/Unlit" }
                : pipeline == "HDRP" ? new[] { "HDRP/Unlit", "Shader Graphs/Particles Unlit" }
                : new[] { BuiltinParticleShader, "Legacy Shaders/Particles/Alpha Blended", "Sprites/Default", "Unlit/Transparent" };
            foreach (var n in names)
            {
                var s = Shader.Find(n);
                if (s != null) return s;
            }
            return Shader.Find("Sprites/Default");
        }

        private static Material CreateOrLoad(string fileName, Material template, string pipeline, bool additive, out string created, out string error)
        {
            created = null;
            error = null;
            var root = ProjectPathResolver.AuthoringRoot.TrimEnd('/');
            var assetPath = $"{root}/Materials/{fileName}.mat";
            var existing = AssetDatabase.LoadAssetAtPath<Material>(assetPath);
            if (existing != null) return existing;

            Material mat;
            if (template != null) mat = new Material(template);
            else
            {
                var shader = FallbackShader(pipeline);
                if (shader == null)
                {
                    error = "No particle/unlit shader found for the active render pipeline — pass material explicitly.";
                    return null;
                }
                mat = new Material(shader);
            }
            mat.name = fileName;
            if (additive) MakeAdditive(mat);

            if (!AuthoringAssets.EnsureParentFolders(assetPath, out var folderError))
            {
                UnityEngine.Object.DestroyImmediate(mat);
                error = folderError;
                return null;
            }
            AssetDatabase.CreateAsset(mat, assetPath);
            AssetDatabase.SaveAssetIfDirty(mat);
            created = assetPath;
            return mat;
        }

        /// <summary>Additive blending for URP Particles/Unlit and Built-in Particles/Standard Unlit (both blend with [_SrcBlend][_DstBlend]).</summary>
        public static void MakeAdditive(Material mat)
        {
            void SetF(string n, float v) { if (mat.HasProperty(n)) mat.SetFloat(n, v); }
            SetF("_Surface", 1f);   // URP: Transparent
            SetF("_Blend", 2f);     // URP BlendMode.Additive
            SetF("_Mode", 4f);      // Built-in particle BlendMode.Additive
            SetF("_SrcBlend", (float)BlendMode.SrcAlpha);
            SetF("_DstBlend", (float)BlendMode.One);
            SetF("_SrcBlendAlpha", (float)BlendMode.One);
            SetF("_DstBlendAlpha", (float)BlendMode.One);
            SetF("_ZWrite", 0f);
            mat.EnableKeyword("_SURFACE_TYPE_TRANSPARENT");
            mat.DisableKeyword("_ALPHAPREMULTIPLY_ON");
            mat.renderQueue = (int)RenderQueue.Transparent;
        }

        /// <summary>Resolve a material handle (asset path, guid, name of a .mat …).</summary>
        public static Material Resolve(object handle, out Dictionary<string, object> error)
        {
            error = null;
            var h = ObjectRefResolver.ParseHandle(handle);
            if (h.IsEmpty)
            {
                error = ToolError.InvalidArgs("material must be a material handle (asset path, guid, …).");
                return null;
            }
            var obj = ObjectRefResolver.Resolve(h, out var why);
            var mat = obj as Material;
            if (mat == null && handle is string s && !s.EndsWith(".mat", StringComparison.OrdinalIgnoreCase))
            {
                foreach (var guid in AssetDatabase.FindAssets($"t:Material {s}"))
                {
                    var p = AssetDatabase.GUIDToAssetPath(guid);
                    var candidate = AssetDatabase.LoadAssetAtPath<Material>(p);
                    if (candidate != null && string.Equals(candidate.name, s, StringComparison.OrdinalIgnoreCase)) { mat = candidate; break; }
                }
            }
            if (mat == null)
                error = ToolError.NotFound($"Material {h}", why != null ? new[] { why } : null,
                    "Pass a .mat asset path (manage_material create makes one) or omit material for the pipeline default.");
            return mat;
        }
    }
}

#endif
