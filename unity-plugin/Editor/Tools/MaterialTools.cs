// MaterialTools — manage_material tool implementation.

#if UNITY_EDITOR

using System;
using System.Collections.Generic;
using System.Linq;

using UnityEditor;

using UnityEngine;
using UnityEngine.Rendering;

namespace UnityMCP
{
    internal static class MaterialTools
    {
        [MCPTool("manage_material", Description = "Create material assets, inspect shader properties, change shaders, set properties/colors/textures/keywords, or assign materials to renderers", Destructive = true, Tags = new[] { "materials" })]
        [MCPParam("action", Required = true, EnumValues = new[] { "create", "get_info", "set_shader", "set_property", "set_color", "assign" }, Description = "Action to perform")]
        [MCPParam("assetPath", Description = "Material asset path (e.g. 'Assets/Materials/Wood.mat'). create: a NEW path — bare paths ('Materials/Wood') resolve under the authoring root and get '.mat' appended.")]
        [MCPParam("overwrite", Type = "boolean", Description = "create: replace an existing material in place (GUID kept; also requires confirm:true).")]
        [MCPParam("confirm", Type = "boolean", Description = "Required with overwrite:true.")]
        [MCPParam("dryRun", Type = "boolean", Description = "create: validate and preview without writing.")]
        [MCPParam("instanceId", Type = "string", Description = "Instance ID of the material (for get_info/set_*) or of the GameObject (for assign)")]
        [MCPParam("shader", Description = "Shader name (for create/set_shader; create default: URP Lit if found, else Standard)")]
        [MCPParam("copyFrom", Description = "Existing material asset path to copy from (for create)")]
        [MCPParam("property", Description = "Shader property name (e.g. '_BaseColor') for set_property/set_color")]
        [MCPParam("colorValue", Type = "array", ItemType = "number", Description = "Color as [r, g, b] or [r, g, b, a] floats (0-1)")]
        [MCPParam("floatValue", Type = "number", Description = "Float value for set_property")]
        [MCPParam("vectorValue", Type = "array", ItemType = "number", Description = "Vector as array of up to 4 floats for set_property")]
        [MCPParam("textureAssetPath", Description = "Texture asset path to assign for set_property")]
        [MCPParam("keyword", Description = "Shader keyword to enable/disable for set_property (with keywordEnabled)")]
        [MCPParam("keywordEnabled", Type = "boolean", Description = "Whether to enable (true) or disable (false) the keyword")]
        [MCPParam("target", Description = ReflectionTools.TargetHandle + " Preferred over name/instanceId.")]
        [MCPParam("name", Description = "GameObject name or path (for assign)")]
        [MCPParam("materialAssetPath", Description = "Material asset path to assign (for assign)")]
        [MCPParam("slot", Type = "number", Description = "Material slot index on the renderer (for assign; default 0)")]
        [MCPParam("mode", EnumValues = new[] { "shared", "instance" }, Description = "Assign to sharedMaterials (default) or instantiate via materials (for assign)")]
        internal static object ManageMaterial(Dictionary<string, object> args)
        {
            var action = ToolRegistry.GetString(args, "action");

            switch (action)
            {
                case "create":
                    {
                        // Same path rules as every other creator: bare paths resolve under the
                        // authoring root, '.mat' is appended, an existing asset needs
                        // overwrite:true + confirm:true (the GUID is kept).
                        if (!AuthoringAssets.TryResolveNewAssetPath(ToolRegistry.GetString(args, "assetPath"), ".mat", "assetPath", out var assetPath, out var pathError))
                            return pathError;
                        var existingAsset = AssetDatabase.LoadMainAssetAtPath(assetPath);
                        var exists = AuthoringAssets.Exists(assetPath);
                        if (exists && !ToolRegistry.GetBool(args, "overwrite"))
                            return AuthoringAssets.ExistsError(assetPath, "assetPath", "references to the material keep working (same GUID)");
                        if (exists && !(existingAsset is Material))
                            return ToolError.InvalidArgs($"'{assetPath}' exists and is not a Material; refusing to replace it.");
                        var matGate = MutationGate.Check(args, "create", exists ? $"REPLACE the material '{assetPath}' (GUID kept)" : $"create material '{assetPath}'", requiresConfirm: exists,
                            preview: () => new Dictionary<string, object> { { "assetPath", assetPath }, { "exists", exists } });
                        if (matGate != null) return matGate;

                        Material material;
                        var copyFrom = ToolRegistry.GetString(args, "copyFrom");
                        if (!string.IsNullOrEmpty(copyFrom))
                        {
                            var source = AssetDatabase.LoadAssetAtPath<Material>(copyFrom);
                            if (source == null)
                                return new Dictionary<string, object> { { "error", $"copyFrom material not found at '{copyFrom}'" } };
                            material = new Material(source);
                        }
                        else
                        {
                            var shaderName = ToolRegistry.GetString(args, "shader");
                            Shader shader;
                            if (!string.IsNullOrEmpty(shaderName))
                            {
                                shader = Shader.Find(shaderName);
                                if (shader == null)
                                    return new Dictionary<string, object> { { "error", $"Shader not found: '{shaderName}'" } };
                            }
                            else
                            {
                                shader = Shader.Find("Universal Render Pipeline/Lit") ?? Shader.Find("Standard");
                                if (shader == null)
                                    return new Dictionary<string, object> { { "error", "No default shader found (tried 'Universal Render Pipeline/Lit' and 'Standard'); specify 'shader'" } };
                            }
                            material = new Material(shader);
                        }

                        if (!EnsureParentFolders(assetPath, out var folderError))
                        {
                            UnityEngine.Object.DestroyImmediate(material);
                            return new Dictionary<string, object> { { "error", folderError } };
                        }

                        if (existingAsset is Material existingMaterial)
                        {
                            // Overwrite in place: the asset (and its GUID) stays, its content is replaced.
                            EditorUtility.CopySerialized(material, existingMaterial);
                            existingMaterial.name = System.IO.Path.GetFileNameWithoutExtension(assetPath);
                            UnityEngine.Object.DestroyImmediate(material);
                            material = existingMaterial;
                            SaveMaterial(material);
                        }
                        else
                        {
                            AssetDatabase.CreateAsset(material, assetPath);
                            AssetDatabase.SaveAssetIfDirty(material);
                        }

                        return new Dictionary<string, object>
                    {
                        { "created", assetPath },
                        { "overwritten", exists },
                        { "object", ObjectRefResolver.Describe(material) },
                        { "shader", material.shader != null ? material.shader.name : null },
                        { "copiedFrom", string.IsNullOrEmpty(copyFrom) ? null : copyFrom },
                        { "instanceId", ToolRegistry.GetObjectId(material) }
                    };
                    }

                case "get_info":
                    {
                        var material = FindMaterial(args, out var findError);
                        if (material == null) return new Dictionary<string, object> { { "error", findError } };

                        var shader = material.shader;
                        var properties = new List<object>();
                        if (shader != null)
                        {
                            var count = shader.GetPropertyCount();
                            for (int i = 0; i < count; i++)
                            {
                                var propName = shader.GetPropertyName(i);
                                var propType = shader.GetPropertyType(i);
                                properties.Add(new Dictionary<string, object>
                                {
                                    { "name", propName },
                                    { "type", propType.ToString() },
                                    { "value", GetPropertyValue(material, propName, propType) }
                                });
                            }
                        }

                        return new Dictionary<string, object>
                    {
                        { "material", material.name },
                        { "assetPath", AssetDatabase.GetAssetPath(material) },
                        { "instanceId", ToolRegistry.GetObjectId(material) },
                        { "shader", shader != null ? shader.name : null },
                        { "renderQueue", material.renderQueue },
                        { "enabledKeywords", material.shaderKeywords.ToList() },
                        { "properties", properties }
                    };
                    }

                case "set_shader":
                    {
                        var material = FindMaterial(args, out var findError);
                        if (material == null) return new Dictionary<string, object> { { "error", findError } };

                        var shaderName = ToolRegistry.GetString(args, "shader");
                        if (string.IsNullOrEmpty(shaderName))
                            return new Dictionary<string, object> { { "error", "shader is required" } };

                        var shader = Shader.Find(shaderName);
                        if (shader == null)
                            return new Dictionary<string, object> { { "error", $"Shader not found: '{shaderName}'. Use the exact shader name as shown in the shader dropdown (e.g. 'Universal Render Pipeline/Lit', 'Standard', 'Unlit/Color')" } };

                        Undo.RecordObject(material, "MCP Set Shader");
                        material.shader = shader;
                        SaveMaterial(material);

                        return new Dictionary<string, object>
                    {
                        { "material", material.name },
                        { "shader", shader.name },
                        { "renderQueue", material.renderQueue }
                    };
                    }

                case "set_property":
                    {
                        var material = FindMaterial(args, out var findError);
                        if (material == null) return new Dictionary<string, object> { { "error", findError } };

                        // Keyword toggling doesn't reference a shader property.
                        var keyword = ToolRegistry.GetString(args, "keyword");
                        if (!string.IsNullOrEmpty(keyword))
                        {
                            var enabled = ToolRegistry.GetBool(args, "keywordEnabled", true);
                            Undo.RecordObject(material, "MCP Set Material Keyword");
                            var notes = new List<object>();
                            if (enabled)
                            {
                                material.EnableKeyword(keyword);
                                if (keyword == "_EMISSION") KeepEmissionEnabled(material, notes);
                            }
                            else
                            {
                                material.DisableKeyword(keyword);
                                if (keyword == "_EMISSION") KeepEmissionDisabled(material);
                            }
                            // Run the shader's own material validation (what the inspector does on every
                            // change): URP/Lit recomputes keywords such as _EMISSION from properties, and
                            // would otherwise silently undo the change the next time it validates.
                            var validator = ValidateWithShaderGui(material);
                            SaveMaterial(material);

                            var actual = material.IsKeywordEnabled(keyword);
                            var keywordResult = new Dictionary<string, object>
                        {
                            { "material", material.name },
                            { "keyword", keyword },
                            { "requested", enabled },
                            { "enabled", actual },
                            { "enabledKeywords", material.shaderKeywords.ToList() }
                        };
                            if (validator != null) keywordResult["validatedBy"] = validator;
                            if (notes.Count > 0) keywordResult["notes"] = notes;
                            if (actual != enabled)
                                keywordResult["warning"] = $"The shader's material validation{(validator != null ? $" ({validator})" : "")} keeps '{keyword}' {(actual ? "enabled" : "disabled")}: it derives that keyword from material properties — set those instead (e.g. _EmissionColor / surface options).";
                            return keywordResult;
                        }

                        var property = ToolRegistry.GetString(args, "property");
                        if (string.IsNullOrEmpty(property))
                            return new Dictionary<string, object> { { "error", "property is required (or keyword for keyword toggling)" } };
                        if (!material.HasProperty(property))
                            return new Dictionary<string, object>
                        {
                            { "error", $"Material has no property '{property}'" },
                            { "validProperties", GetPropertyNames(material.shader) }
                        };

                        Undo.RecordObject(material, "MCP Set Material Property");

                        object applied;
                        if (args.ContainsKey("colorValue"))
                        {
                            if (!TryParseFloats(args["colorValue"], out var c) || c.Count < 3 || c.Count > 4)
                                return new Dictionary<string, object> { { "error", "colorValue must be an array of [r, g, b] or [r, g, b, a] floats" } };
                            var color = new Color(c[0], c[1], c[2], c.Count > 3 ? c[3] : 1f);
                            material.SetColor(property, color);
                            applied = ColorToDict(color);
                        }
                        else if (args.ContainsKey("floatValue"))
                        {
                            var f = ToolRegistry.GetFloat(args, "floatValue");
                            material.SetFloat(property, f);
                            applied = f;
                        }
                        else if (args.ContainsKey("vectorValue"))
                        {
                            if (!TryParseFloats(args["vectorValue"], out var v) || v.Count < 1 || v.Count > 4)
                                return new Dictionary<string, object> { { "error", "vectorValue must be an array of 1 to 4 floats" } };
                            var vec = new Vector4(
                                v.Count > 0 ? v[0] : 0f,
                                v.Count > 1 ? v[1] : 0f,
                                v.Count > 2 ? v[2] : 0f,
                                v.Count > 3 ? v[3] : 0f);
                            material.SetVector(property, vec);
                            applied = Vec4ToDict(vec);
                        }
                        else if (args.ContainsKey("textureAssetPath"))
                        {
                            var texPath = ToolRegistry.GetString(args, "textureAssetPath");
                            var texture = AssetDatabase.LoadAssetAtPath<Texture>(texPath);
                            if (texture == null)
                                return new Dictionary<string, object> { { "error", $"Texture not found at '{texPath}'" } };
                            material.SetTexture(property, texture);
                            applied = texPath;
                        }
                        else
                        {
                            return new Dictionary<string, object> { { "error", "One of colorValue, floatValue, vectorValue, or textureAssetPath is required" } };
                        }

                        var propValidator = ValidateWithShaderGui(material);
                        SaveMaterial(material);

                        var propResult = new Dictionary<string, object>
                    {
                        { "material", material.name },
                        { "property", property },
                        { "value", applied },
                        { "enabledKeywords", material.shaderKeywords.ToList() }
                    };
                        if (propValidator != null) propResult["validatedBy"] = propValidator;
                        return propResult;
                    }

                case "set_color":
                    {
                        var material = FindMaterial(args, out var findError);
                        if (material == null) return new Dictionary<string, object> { { "error", findError } };

                        var property = ToolRegistry.GetString(args, "property");
                        if (string.IsNullOrEmpty(property))
                        {
                            if (material.HasProperty("_BaseColor")) property = "_BaseColor";
                            else if (material.HasProperty("_Color")) property = "_Color";
                            else
                                return new Dictionary<string, object>
                            {
                                { "error", "Material has neither '_BaseColor' nor '_Color'; specify 'property'" },
                                { "validProperties", GetPropertyNames(material.shader) }
                            };
                        }
                        else if (!material.HasProperty(property))
                        {
                            return new Dictionary<string, object>
                        {
                            { "error", $"Material has no property '{property}'" },
                            { "validProperties", GetPropertyNames(material.shader) }
                        };
                        }

                        if (!args.ContainsKey("colorValue") || !TryParseFloats(args["colorValue"], out var c) || c.Count < 3 || c.Count > 4)
                            return new Dictionary<string, object> { { "error", "colorValue is required as an array of [r, g, b] or [r, g, b, a] floats" } };

                        var color = new Color(c[0], c[1], c[2], c.Count > 3 ? c[3] : 1f);
                        Undo.RecordObject(material, "MCP Set Material Color");
                        material.SetColor(property, color);
                        var colorValidator = ValidateWithShaderGui(material);
                        SaveMaterial(material);

                        var colorResult = new Dictionary<string, object>
                    {
                        { "material", material.name },
                        { "property", property },
                        { "color", ColorToDict(color) },
                        { "enabledKeywords", material.shaderKeywords.ToList() }
                    };
                        if (colorValidator != null) colorResult["validatedBy"] = colorValidator;
                        return colorResult;
                    }

                case "assign":
                    {
                        var go = ToolRegistry.FindGameObject(args);
                        if (go == null) return ObjectRefResolver.NotFound(args);

                        var renderer = go.GetComponent<Renderer>();
                        if (renderer == null)
                            return new Dictionary<string, object> { { "error", $"GameObject '{go.name}' has no Renderer component" } };

                        var materialAssetPath = ToolRegistry.GetString(args, "materialAssetPath");
                        if (string.IsNullOrEmpty(materialAssetPath))
                            return new Dictionary<string, object> { { "error", "materialAssetPath is required" } };

                        var material = AssetDatabase.LoadAssetAtPath<Material>(materialAssetPath);
                        if (material == null)
                            return new Dictionary<string, object> { { "error", $"Material not found at '{materialAssetPath}'" } };

                        var mode = ToolRegistry.GetString(args, "mode", "shared");
                        var slot = ToolRegistry.GetInt(args, "slot", 0);
                        var slotCount = renderer.sharedMaterials.Length;
                        if (slot < 0 || slot >= slotCount)
                            return new Dictionary<string, object> { { "error", $"slot {slot} is out of range (renderer has {slotCount} material slot(s))" } };

                        Undo.RecordObject(renderer, "MCP Assign Material");
                        if (mode == "instance")
                        {
                            var materials = renderer.materials;
                            materials[slot] = material;
                            renderer.materials = materials;
                        }
                        else
                        {
                            var materials = renderer.sharedMaterials;
                            materials[slot] = material;
                            renderer.sharedMaterials = materials;
                        }
                        EditorUtility.SetDirty(renderer);

                        return new Dictionary<string, object>
                    {
                        { "gameObject", ToolRegistry.GetGameObjectPath(go) },
                        { "renderer", renderer.GetType().Name },
                        { "assigned", materialAssetPath },
                        { "slot", slot },
                        { "mode", mode }
                    };
                    }

                default:
                    return new Dictionary<string, object> { { "error", $"Unknown action: {action}" } };
            }
        }

        /// <summary>Finds a material by 'assetPath' or 'instanceId' argument.</summary>
        private static Material FindMaterial(Dictionary<string, object> args, out string error)
        {
            error = null;

            var assetPath = ToolRegistry.GetString(args, "assetPath");
            if (!string.IsNullOrEmpty(assetPath))
            {
                var material = AssetDatabase.LoadAssetAtPath<Material>(assetPath);
                if (material == null) error = $"Material not found at '{assetPath}'";
                return material;
            }

            if (args.ContainsKey("instanceId"))
            {
                var id = ToolRegistry.GetLong(args, "instanceId");
                var material = ToolRegistry.ObjectFromId(id) as Material;
                if (material == null) error = $"No material with instanceId {id}";
                return material;
            }

            error = "assetPath or instanceId is required";
            return null;
        }

        /// <summary>Creates any missing parent folders of an 'Assets/...' path (shared with the other asset-creating tools).</summary>
        private static bool EnsureParentFolders(string assetPath, out string error) =>
            AuthoringAssets.EnsureParentFolders(assetPath, out error);

        private static void SaveMaterial(Material material)
        {
            EditorUtility.SetDirty(material);
            AssetDatabase.SaveAssetIfDirty(material);
        }

        /// <summary>The inverse: emission off in the flags too, so validation keeps _EMISSION disabled.</summary>
        internal static void KeepEmissionDisabled(Material material) =>
            material.globalIlluminationFlags = (material.globalIlluminationFlags & ~MaterialGlobalIlluminationFlags.AnyEmissive) | MaterialGlobalIlluminationFlags.EmissiveIsBlack;

        /// <summary>
        /// Enabling _EMISSION only sticks when the material's emission state says so: URP/Lit's
        /// validation recomputes the keyword from the lightmap-emission flags (URP 17: any of
        /// Realtime/Baked; older: not EmissiveIsBlack, which FixupEmissiveFlag sets for a black
        /// _EmissionColor). The flags are set like the inspector's Emission toggle, and a black
        /// emission color becomes white (reported in notes), so the keyword survives validation.
        /// </summary>
        internal static void KeepEmissionEnabled(Material material, List<object> notes)
        {
            if (material.HasProperty("_EmissionColor"))
            {
                var c = material.GetColor("_EmissionColor");
                if (c.maxColorComponent < 1f / 255f)
                {
                    material.SetColor("_EmissionColor", Color.white);
                    notes?.Add("_EmissionColor was black, which makes the shader drop _EMISSION: it was set to white — change it with set_color {property:'_EmissionColor'}.");
                }
            }
            // URP 17 derives _EMISSION from the lightmap-emission flags (any of Realtime/Baked), older
            // versions from EmissiveIsBlack: set both the way the inspector's Emission toggle does.
            var flags = material.globalIlluminationFlags & ~MaterialGlobalIlluminationFlags.EmissiveIsBlack;
            if ((flags & MaterialGlobalIlluminationFlags.AnyEmissive) == 0) flags |= MaterialGlobalIlluminationFlags.BakedEmissive;
            material.globalIlluminationFlags = flags;
        }

        /// <summary>
        /// Runs the shader's custom ShaderGUI.ValidateMaterial (URP BaseShaderGUI, …) like the
        /// material inspector does after every edit, so keywords and flags derived from
        /// properties are what Unity will keep. Returns the ShaderGUI type name, or null when the
        /// shader has none (nothing to validate) or it could not be created.
        /// </summary>
        internal static string ValidateWithShaderGui(Material material)
        {
            if (material == null || material.shader == null) return null;
            try
            {
                string editorName = null;
                var getEditor = typeof(ShaderUtil).GetMethod("GetCurrentCustomEditor", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
                if (getEditor != null) editorName = getEditor.Invoke(null, new object[] { material.shader }) as string;
                ShaderGUI gui = null;
                if (!string.IsNullOrEmpty(editorName))
                {
                    var guiType = TypeCache.GetTypesDerivedFrom<ShaderGUI>().FirstOrDefault(t => t.FullName == editorName)
                        ?? TypeCache.GetTypesDerivedFrom<ShaderGUI>().FirstOrDefault(t => t.Name == editorName);
                    if (guiType != null && !guiType.IsAbstract) gui = Activator.CreateInstance(guiType, true) as ShaderGUI;
                }
                MaterialEditor tempEditor = null;
                try
                {
                    if (gui == null)
                    {
                        // No (usable) reflection entry point: let a MaterialEditor resolve the ShaderGUI.
                        tempEditor = Editor.CreateEditor(material) as MaterialEditor;
                        gui = tempEditor != null ? tempEditor.customShaderGUI : null;
                    }
                    if (gui == null) return null;
                    gui.ValidateMaterial(material);
                    return gui.GetType().Name;
                }
                finally
                {
                    if (tempEditor != null) UnityEngine.Object.DestroyImmediate(tempEditor);
                }
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static List<string> GetPropertyNames(Shader shader)
        {
            var names = new List<string>();
            if (shader == null) return names;
            var count = shader.GetPropertyCount();
            for (int i = 0; i < count; i++)
                names.Add(shader.GetPropertyName(i));
            return names;
        }

        private static object GetPropertyValue(Material material, string name, ShaderPropertyType type)
        {
            if (!material.HasProperty(name)) return null;

            switch (type)
            {
                case ShaderPropertyType.Color:
                    return ColorToDict(material.GetColor(name));
                case ShaderPropertyType.Vector:
                    return Vec4ToDict(material.GetVector(name));
                case ShaderPropertyType.Float:
                case ShaderPropertyType.Range:
                    return material.GetFloat(name);
                case ShaderPropertyType.Texture:
                    {
                        var texture = material.GetTexture(name);
                        if (texture == null) return null;
                        var path = AssetDatabase.GetAssetPath(texture);
                        return new Dictionary<string, object>
                        {
                            { "texture", texture.name },
                            { "assetPath", string.IsNullOrEmpty(path) ? null : path }
                        };
                    }
                default:
                    // Int (2021.1+) and any future types — GetFloat is the safest generic read.
                    return material.GetFloat(name);
            }
        }

        /// <summary>Parses a JSON array argument into a list of floats.</summary>
        private static bool TryParseFloats(object value, out List<float> result)
        {
            result = new List<float>();
            if (!(value is List<object> list)) return false;

            foreach (var item in list)
            {
                if (item is double d) result.Add((float)d);
                else if (item is long l) result.Add(l);
                else if (item is int i) result.Add(i);
                else if (item != null && float.TryParse(item.ToString(),
                    System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out var f)) result.Add(f);
                else return false;
            }
            return true;
        }

        private static Dictionary<string, object> ColorToDict(Color c)
        {
            return new Dictionary<string, object> { { "r", c.r }, { "g", c.g }, { "b", c.b }, { "a", c.a } };
        }

        private static Dictionary<string, object> Vec4ToDict(Vector4 v)
        {
            return new Dictionary<string, object> { { "x", v.x }, { "y", v.y }, { "z", v.z }, { "w", v.w } };
        }
    }
}

#endif
