// ProBuilderTools — manage_probuilder tool implementation.
//
// IMPORTANT: The UnityMCP asmdef must NOT depend on com.unity.probuilder — the
// package is optional. Everything here goes through reflection against the
// "Unity.ProBuilder" runtime assembly (types under UnityEngine.ProBuilder),
// mirroring how ViewTools.RunTests reflects against UnityEditor.TestRunner.
// When the package is missing every action returns a clear install hint.

#if UNITY_EDITOR

using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

using UnityEditor;

using UnityEngine;

namespace UnityMCP
{
    internal static class ProBuilderTools
    {
        private const string NotInstalledError =
            "ProBuilder package not installed. Install com.unity.probuilder via manage_packages.";

        // ─── Cached reflection lookups (lazy; reset by domain reload) ─────

        private static Type _pbMeshType;          // UnityEngine.ProBuilder.ProBuilderMesh
        private static Type _shapeGeneratorType;  // UnityEngine.ProBuilder.ShapeGenerator
        private static Type _shapeTypeEnum;       // UnityEngine.ProBuilder.ShapeType
        private static Type _faceType;            // UnityEngine.ProBuilder.Face
        private static Type _extrudeElementsType; // UnityEngine.ProBuilder.MeshOperations.ExtrudeElements
        private static Type _extrudeMethodEnum;   // UnityEngine.ProBuilder.ExtrudeMethod
        private static Type _deleteElementsType;  // UnityEngine.ProBuilder.MeshOperations.DeleteElements
        private static Type _meshImporterType;    // UnityEngine.ProBuilder.MeshOperations.MeshImporter

        private static MethodInfo _toMeshMethod;
        private static MethodInfo _refreshMethod;
        private static PropertyInfo _facesProperty;
        private static PropertyInfo _positionsProperty;
        private static PropertyInfo _faceIndexesProperty;

        private static bool EnsureProBuilder()
        {
            if (_pbMeshType != null) return true;

            _pbMeshType = Type.GetType("UnityEngine.ProBuilder.ProBuilderMesh, Unity.ProBuilder");
            if (_pbMeshType == null) return false;

            _shapeGeneratorType = Type.GetType("UnityEngine.ProBuilder.ShapeGenerator, Unity.ProBuilder");
            _shapeTypeEnum = Type.GetType("UnityEngine.ProBuilder.ShapeType, Unity.ProBuilder");
            _faceType = Type.GetType("UnityEngine.ProBuilder.Face, Unity.ProBuilder");
            _extrudeElementsType = Type.GetType("UnityEngine.ProBuilder.MeshOperations.ExtrudeElements, Unity.ProBuilder");
            _extrudeMethodEnum = Type.GetType("UnityEngine.ProBuilder.ExtrudeMethod, Unity.ProBuilder");
            _deleteElementsType = Type.GetType("UnityEngine.ProBuilder.MeshOperations.DeleteElements, Unity.ProBuilder");
            _meshImporterType = Type.GetType("UnityEngine.ProBuilder.MeshOperations.MeshImporter, Unity.ProBuilder");

            // Instance members on ProBuilderMesh. ToMesh/Refresh have optional
            // parameters (MeshTopology / RefreshMask) — pick the overload with
            // the fewest parameters and fill defaults at invoke time.
            _toMeshMethod = _pbMeshType.GetMethods(BindingFlags.Public | BindingFlags.Instance)
                .Where(m => m.Name == "ToMesh")
                .OrderBy(m => m.GetParameters().Length)
                .FirstOrDefault();
            _refreshMethod = _pbMeshType.GetMethods(BindingFlags.Public | BindingFlags.Instance)
                .Where(m => m.Name == "Refresh")
                .OrderBy(m => m.GetParameters().Length)
                .FirstOrDefault();
            _facesProperty = _pbMeshType.GetProperty("faces");
            _positionsProperty = _pbMeshType.GetProperty("positions");
            _faceIndexesProperty = _faceType?.GetProperty("indexes");

            return true;
        }

        // ─── Tool entry point ─────────────────────────────────────

        [MCPTool("manage_probuilder", Description = "Edit ProBuilder and mesh topology.",
            Details = "Topology works without ProBuilder. Preview then supply topology.expectedPlanHash for a new .asset, outside Undo. Optional name places a copy with collider. See docs/mesh-topology.md.", Destructive = true, Tags = new[] { "modeling" })]
        [MCPParam("target", Description = ReflectionTools.TargetHandle + " Preferred over name/instanceId.")]
        [MCPParam("action", Required = true, EnumValues = new[] { "create_shape", "get_mesh_info", "extrude_faces", "set_face_material", "delete_faces", "convert_to_probuilder", "topology" }, Description = "Action to perform")]
        [MCPParam("topology", Type = "object", Description = "{op:status|inspect|opening|bevel|bridge|subdivide|export,source?,path?,width?,height?,sill?,offset?,bevel?,first?,second?,expectedPlanHash?}")]
        [MCPParam("dryRun", Type = "boolean", Description = "topology: force preview.")]
        [MCPParam("shape", EnumValues = new[] { "Cube", "Cylinder", "Sphere", "Cone", "Torus", "Arch", "Stairs", "Door", "Plane", "Pipe", "Prism" }, Description = "Shape type for create_shape")]
        [MCPParam("size", Type = "array", ItemType = "number", Description = "XYZ scale or new topology box dimensions.")]
        [MCPParam("position", Type = "array", ItemType = "number", Description = "World position [x, y, z] (default [0,0,0])")]
        [MCPParam("rotation", Type = "array", ItemType = "number", Description = "Euler rotation [x, y, z] (default [0,0,0])")]
        [MCPParam("name", Description = "New object name or existing target path.")]
        [MCPParam("instanceId", Type = "string", Description = "Instance ID of the target GameObject")]
        [MCPParam("faceIndexes", Type = "array", ItemType = "number", Description = "Face indexes (as reported by get_mesh_info) for extrude_faces/set_face_material/delete_faces")]
        [MCPParam("distance", Type = "number", Description = "Extrude distance along face normals (extrude_faces, default 0.5)")]
        [MCPParam("materialAssetPath", Description = "Material for faces or trim.")]
        internal static object ManageProBuilder(Dictionary<string, object> args)
        {
            var action = ToolRegistry.GetString(args, "action");
            if (action == "topology") return MeshTopologyAuthoring.Run(args);
            if (args.ContainsKey("dryRun")) return ToolError.InvalidArgs("dryRun is supported by topology only.");

            if (!EnsureProBuilder())
                return Error(NotInstalledError);

            try
            {
                switch (action)
                {
                    case "create_shape": return CreateShape(args);
                    case "get_mesh_info": return GetMeshInfo(args);
                    case "extrude_faces": return ExtrudeFaces(args);
                    case "set_face_material": return SetFaceMaterial(args);
                    case "delete_faces": return DeleteFaces(args);
                    case "convert_to_probuilder": return ConvertToProBuilder(args);
                    default: return Error($"Unknown action: {action}");
                }
            }
            catch (TargetInvocationException tie)
            {
                return Error($"ProBuilder operation failed: {(tie.InnerException ?? tie).Message}");
            }
            catch (Exception ex)
            {
                return Error($"ProBuilder operation failed: {ex.Message}");
            }
        }

        // ─── create_shape ─────────────────────────────────────────

        // MCP-facing names → ProBuilder ShapeType enum names that differ.
        private static readonly Dictionary<string, string> ShapeAliases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            { "Stairs", "Stair" },
            { "Plane", "Sprite" }
        };

        private static object CreateShape(Dictionary<string, object> args)
        {
            if (_shapeGeneratorType == null || _shapeTypeEnum == null)
                return Error("ProBuilder ShapeGenerator API not resolved in this ProBuilder version");

            var shapeName = ToolRegistry.GetString(args, "shape", "Cube");
            if (ShapeAliases.TryGetValue(shapeName, out var alias) && !Enum.IsDefined(_shapeTypeEnum, shapeName))
                shapeName = alias;

            object shapeValue;
            try { shapeValue = Enum.Parse(_shapeTypeEnum, shapeName, true); }
            catch { return Error($"Unknown shape '{shapeName}'. Available: {string.Join(", ", Enum.GetNames(_shapeTypeEnum))}"); }

            // CreateShape(ShapeType [, PivotLocation]) — signature varies across
            // ProBuilder versions; match on first param and default-fill the rest.
            var createMethod = _shapeGeneratorType
                .GetMethods(BindingFlags.Public | BindingFlags.Static)
                .Where(m => m.Name == "CreateShape")
                .FirstOrDefault(m =>
                {
                    var ps = m.GetParameters();
                    return ps.Length >= 1 && ps[0].ParameterType == _shapeTypeEnum;
                });
            if (createMethod == null)
                return Error("ShapeGenerator.CreateShape not found in this ProBuilder version");

            var pbMesh = InvokeFillingDefaults(createMethod, null, shapeValue) as Component;
            if (pbMesh == null)
                return Error("ShapeGenerator.CreateShape returned no mesh");

            var go = pbMesh.gameObject;
            go.name = ToolRegistry.GetString(args, "name", shapeName);
            go.transform.position = GetVector3(args, "position", Vector3.zero);
            go.transform.eulerAngles = GetVector3(args, "rotation", Vector3.zero);
            go.transform.localScale = GetVector3(args, "size", Vector3.one);

            Undo.RegisterCreatedObjectUndo(go, "MCP ProBuilder Create Shape");

            var result = new Dictionary<string, object>
            {
                { "created", go.name },
                { "shape", shapeName },
                { "instanceId", ToolRegistry.GetObjectId(go) },
                { "path", ToolRegistry.GetGameObjectPath(go) }
            };
            AddMeshCounts(result, pbMesh);
            return result;
        }

        // ─── get_mesh_info ────────────────────────────────────────

        private const int MaxFacesListed = 200;

        private static object GetMeshInfo(Dictionary<string, object> args)
        {
            var (pbMesh, go, error) = FindProBuilderMesh(args);
            if (error != null) return Error(error);

            var result = new Dictionary<string, object>
            {
                { "gameObject", go.name },
                { "instanceId", ToolRegistry.GetObjectId(go) }
            };
            AddMeshCounts(result, pbMesh);

            var meshFilter = go.GetComponent<MeshFilter>();
            if (meshFilter != null && meshFilter.sharedMesh != null)
            {
                var b = meshFilter.sharedMesh.bounds;
                result["bounds"] = new Dictionary<string, object>
                {
                    { "center", VectorToList(b.center) },
                    { "size", VectorToList(b.size) }
                };
            }

            // Per-face info: approximate normal from the first triangle of each
            // face (positions + indexes via reflection), labeled by dominant
            // world axis. If the reflective member layout differs in this
            // ProBuilder version, degrade gracefully to counts + bounds.
            var faces = GetFacesList(pbMesh);
            var positions = GetPositionsList(pbMesh);
            if (faces == null || positions == null || _faceIndexesProperty == null)
            {
                result["note"] = "Per-face details unavailable in this ProBuilder version (faces/positions/indexes not reflectable); returning counts and bounds only.";
                return result;
            }

            var faceInfos = new List<object>();
            for (int i = 0; i < faces.Count && i < MaxFacesListed; i++)
            {
                var info = new Dictionary<string, object> { { "index", i } };
                try
                {
                    var indexes = _faceIndexesProperty.GetValue(faces[i]) as IEnumerable;
                    var tri = new List<int>();
                    if (indexes != null)
                    {
                        foreach (var idx in indexes)
                        {
                            tri.Add(Convert.ToInt32(idx));
                            if (tri.Count == 3) break;
                        }
                    }

                    if (tri.Count == 3 && tri.All(t => t >= 0 && t < positions.Count))
                    {
                        var a = positions[tri[0]];
                        var bPos = positions[tri[1]];
                        var c = positions[tri[2]];
                        var localNormal = Vector3.Cross(bPos - a, c - a).normalized;
                        var worldNormal = go.transform.TransformDirection(localNormal).normalized;
                        info["normal"] = VectorToList(worldNormal);
                        info["direction"] = DirectionLabel(worldNormal);
                    }
                }
                catch
                {
                    // Leave this face as index-only rather than failing the whole call.
                }
                faceInfos.Add(info);
            }

            result["faces"] = faceInfos;
            if (faces.Count > MaxFacesListed)
                result["facesTruncated"] = $"Showing first {MaxFacesListed} of {faces.Count} faces";
            return result;
        }

        private static string DirectionLabel(Vector3 n)
        {
            var ax = Mathf.Abs(n.x);
            var ay = Mathf.Abs(n.y);
            var az = Mathf.Abs(n.z);
            if (ay >= ax && ay >= az) return n.y >= 0 ? "up" : "down";
            if (az >= ax) return n.z >= 0 ? "north" : "south";
            return n.x >= 0 ? "east" : "west";
        }

        // ─── extrude_faces ────────────────────────────────────────

        private static object ExtrudeFaces(Dictionary<string, object> args)
        {
            if (_extrudeElementsType == null || _extrudeMethodEnum == null)
                return Error("ProBuilder ExtrudeElements API not resolved in this ProBuilder version");

            var (pbMesh, go, error) = FindProBuilderMesh(args);
            if (error != null) return Error(error);

            var (facesArray, selectError) = SelectFaces(pbMesh, args);
            if (selectError != null) return Error(selectError);

            var distance = ToolRegistry.GetFloat(args, "distance", 0.5f);

            // Extrude(ProBuilderMesh, IEnumerable<Face>, ExtrudeMethod, float)
            var extrudeMethod = _extrudeElementsType
                .GetMethods(BindingFlags.Public | BindingFlags.Static)
                .Where(m => m.Name == "Extrude")
                .FirstOrDefault(m =>
                {
                    var ps = m.GetParameters();
                    return ps.Length == 4
                        && ps[0].ParameterType == _pbMeshType
                        && ps[2].ParameterType == _extrudeMethodEnum
                        && ps[3].ParameterType == typeof(float);
                });
            if (extrudeMethod == null)
                return Error("ExtrudeElements.Extrude(mesh, faces, ExtrudeMethod, float) not found in this ProBuilder version");

            object faceNormal;
            try { faceNormal = Enum.Parse(_extrudeMethodEnum, "FaceNormal", true); }
            catch { return Error("ExtrudeMethod.FaceNormal not found in this ProBuilder version"); }

            Undo.RecordObject((UnityEngine.Object)pbMesh, "MCP ProBuilder Extrude Faces");
            var extruded = extrudeMethod.Invoke(null, new[] { pbMesh, facesArray, faceNormal, distance });
            RebuildMesh(pbMesh);

            var extrudedCount = (extruded as Array)?.Length ?? ((Array)facesArray).Length;
            var result = new Dictionary<string, object>
            {
                { "gameObject", go.name },
                { "extrudedFaces", extrudedCount },
                { "distance", distance }
            };
            AddMeshCounts(result, pbMesh);
            return result;
        }

        // ─── set_face_material ────────────────────────────────────

        private static object SetFaceMaterial(Dictionary<string, object> args)
        {
            var (pbMesh, go, error) = FindProBuilderMesh(args);
            if (error != null) return Error(error);

            var materialPath = ToolRegistry.GetString(args, "materialAssetPath");
            if (string.IsNullOrEmpty(materialPath))
                return Error("materialAssetPath is required");

            var material = AssetDatabase.LoadAssetAtPath<Material>(materialPath);
            if (material == null)
                return Error($"Material not found at '{materialPath}'");

            // ProBuilderMesh.SetMaterial(IEnumerable<Face>, Material) exists in
            // ProBuilder 4.x/5.x. If a future version drops it, fall back to
            // applying the material to the whole renderer and say so honestly.
            var setMaterialMethod = _pbMeshType
                .GetMethods(BindingFlags.Public | BindingFlags.Instance)
                .FirstOrDefault(m =>
                {
                    if (m.Name != "SetMaterial") return false;
                    var ps = m.GetParameters();
                    return ps.Length == 2 && ps[1].ParameterType == typeof(Material);
                });

            if (setMaterialMethod != null)
            {
                var (facesArray, selectError) = SelectFaces(pbMesh, args);
                if (selectError != null) return Error(selectError);

                var renderer = go.GetComponent<MeshRenderer>();
                if (renderer != null) Undo.RecordObject(renderer, "MCP ProBuilder Set Face Material");
                Undo.RecordObject((UnityEngine.Object)pbMesh, "MCP ProBuilder Set Face Material");

                setMaterialMethod.Invoke(pbMesh, new object[] { facesArray, material });
                RebuildMesh(pbMesh);

                return new Dictionary<string, object>
                {
                    { "gameObject", go.name },
                    { "material", material.name },
                    { "faces", ((Array)facesArray).Length },
                    { "perFace", true }
                };
            }

            // Fallback: whole-renderer material.
            var mr = go.GetComponent<MeshRenderer>();
            if (mr == null) return Error("No MeshRenderer on target");

            Undo.RecordObject(mr, "MCP ProBuilder Set Material");
            var mats = mr.sharedMaterials;
            for (int i = 0; i < mats.Length; i++) mats[i] = material;
            mr.sharedMaterials = mats;

            return new Dictionary<string, object>
            {
                { "gameObject", go.name },
                { "material", material.name },
                { "perFace", false },
                { "note", "ProBuilderMesh.SetMaterial(faces, material) not found in this ProBuilder version; applied material to the entire renderer instead. Per-face materials require the ProBuilder UI." }
            };
        }

        // ─── delete_faces ─────────────────────────────────────────

        private static object DeleteFaces(Dictionary<string, object> args)
        {
            if (_deleteElementsType == null)
                return Error("ProBuilder DeleteElements API not resolved in this ProBuilder version");

            var (pbMesh, go, error) = FindProBuilderMesh(args);
            if (error != null) return Error(error);

            var (facesArray, selectError) = SelectFaces(pbMesh, args);
            if (selectError != null) return Error(selectError);

            var requested = ((Array)facesArray).Length;
            var totalFaces = GetFacesList(pbMesh)?.Count ?? -1;
            if (totalFaces >= 0 && requested >= totalFaces)
                return Error($"Refusing to delete all {totalFaces} faces — use manage_gameobject destroy to remove the whole object");

            // DeleteFaces(ProBuilderMesh, IEnumerable<Face>)
            var deleteMethod = _deleteElementsType
                .GetMethods(BindingFlags.Public | BindingFlags.Static)
                .Where(m => m.Name == "DeleteFaces")
                .FirstOrDefault(m =>
                {
                    var ps = m.GetParameters();
                    return ps.Length == 2
                        && ps[0].ParameterType == _pbMeshType
                        && ps[1].ParameterType.IsAssignableFrom(facesArray.GetType());
                });
            if (deleteMethod == null)
                return Error("DeleteElements.DeleteFaces(mesh, faces) not found in this ProBuilder version");

            Undo.RecordObject((UnityEngine.Object)pbMesh, "MCP ProBuilder Delete Faces");
            deleteMethod.Invoke(null, new[] { pbMesh, facesArray });
            RebuildMesh(pbMesh);

            var result = new Dictionary<string, object>
            {
                { "gameObject", go.name },
                { "deletedFaces", requested }
            };
            AddMeshCounts(result, pbMesh);
            return result;
        }

        // ─── convert_to_probuilder ────────────────────────────────

        private static object ConvertToProBuilder(Dictionary<string, object> args)
        {
            if (_meshImporterType == null)
                return Error("ProBuilder MeshImporter API not resolved in this ProBuilder version");

            var go = ToolRegistry.FindGameObject(args);
            if (go == null) return Error("GameObject not found");

            if (go.GetComponent(_pbMeshType) != null)
                return Error("GameObject already has a ProBuilderMesh component");

            var meshFilter = go.GetComponent<MeshFilter>();
            if (meshFilter == null || meshFilter.sharedMesh == null)
                return Error("GameObject has no MeshFilter with a mesh to convert");

            var sourceMesh = meshFilter.sharedMesh;
            var sourceMaterials = go.GetComponent<MeshRenderer>()?.sharedMaterials ?? Array.Empty<Material>();

            var pbMesh = Undo.AddComponent(go, _pbMeshType);

            try
            {
                // MeshImporter's constructor changed across ProBuilder versions:
                //   5.x: MeshImporter(GameObject) / MeshImporter(Mesh, Material[], ProBuilderMesh); Import(settings = null)
                //   4.x: MeshImporter(ProBuilderMesh); Import(GameObject, settings = null)
                object importer = null;
                MethodInfo importMethod = null;
                object[] importArgs = null;

                var ctors = _meshImporterType.GetConstructors();

                // NOTE: prefer the (Mesh, Material[], ProBuilderMesh) ctor over
                // MeshImporter(GameObject) — adding the ProBuilderMesh component
                // clears the MeshFilter's sharedMesh, so the GameObject ctor no
                // longer sees a source mesh. We captured it before adding.
                var meshCtor = ctors.FirstOrDefault(c =>
                {
                    var ps = c.GetParameters();
                    return ps.Length == 3 && ps[0].ParameterType == typeof(Mesh) && ps[2].ParameterType == _pbMeshType;
                });
                var pbCtor = ctors.FirstOrDefault(c =>
                    c.GetParameters().Length == 1 && c.GetParameters()[0].ParameterType == _pbMeshType);

                if (meshCtor != null)
                {
                    importer = meshCtor.Invoke(new object[] { sourceMesh, sourceMaterials, pbMesh });
                    importMethod = _meshImporterType.GetMethods(BindingFlags.Public | BindingFlags.Instance)
                        .Where(m => m.Name == "Import" && m.GetParameters().All(p => p.ParameterType != typeof(GameObject)))
                        .OrderBy(m => m.GetParameters().Length)
                        .FirstOrDefault();
                    importArgs = Array.Empty<object>();
                }
                else if (pbCtor != null)
                {
                    importer = pbCtor.Invoke(new object[] { pbMesh });
                    importMethod = _meshImporterType.GetMethods(BindingFlags.Public | BindingFlags.Instance)
                        .Where(m => m.Name == "Import" && m.GetParameters().Length >= 1
                            && m.GetParameters()[0].ParameterType == typeof(GameObject))
                        .OrderBy(m => m.GetParameters().Length)
                        .FirstOrDefault();
                    importArgs = new object[] { go };
                }

                if (importer == null || importMethod == null)
                {
                    UnityEngine.Object.DestroyImmediate(pbMesh);
                    return Error("MeshImporter constructor/Import signature not recognized in this ProBuilder version — convert_to_probuilder unsupported here");
                }

                InvokeFillingDefaults(importMethod, importer, importArgs);
                RebuildMesh(pbMesh);
            }
            catch (Exception ex)
            {
                UnityEngine.Object.DestroyImmediate(pbMesh);
                return Error($"Mesh import failed: {(ex as TargetInvocationException)?.InnerException?.Message ?? ex.Message}");
            }

            var result = new Dictionary<string, object>
            {
                { "converted", go.name },
                { "instanceId", ToolRegistry.GetObjectId(go) }
            };
            AddMeshCounts(result, pbMesh);
            return result;
        }

        // ─── Shared helpers ───────────────────────────────────────

        private static Dictionary<string, object> Error(string message) =>
            new Dictionary<string, object> { { "error", message } };

        /// <summary>Finds the target GameObject and its ProBuilderMesh component.</summary>
        private static (object pbMesh, GameObject go, string error) FindProBuilderMesh(Dictionary<string, object> args)
        {
            var go = ToolRegistry.FindGameObject(args);
            if (go == null) return (null, null, "GameObject not found");

            var pbMesh = go.GetComponent(_pbMeshType);
            if (pbMesh == null)
                return (null, null, $"'{go.name}' has no ProBuilderMesh component. Use convert_to_probuilder or create_shape.");

            return (pbMesh, go, null);
        }

        /// <summary>
        /// Resolves the faceIndexes arg against mesh.faces into a typed Face[]
        /// (required so reflected IEnumerable&lt;Face&gt; parameters bind).
        /// </summary>
        private static (object facesArray, string error) SelectFaces(object pbMesh, Dictionary<string, object> args)
        {
            var faces = GetFacesList(pbMesh);
            if (faces == null) return (null, "ProBuilderMesh.faces not reflectable in this ProBuilder version");

            var indexes = GetIntList(args, "faceIndexes");
            if (indexes.Count == 0) return (null, "faceIndexes is required (get face indexes via get_mesh_info)");

            var invalid = indexes.Where(i => i < 0 || i >= faces.Count).ToList();
            if (invalid.Count > 0)
                return (null, $"Face indexes out of range (mesh has {faces.Count} faces): {string.Join(", ", invalid)}");

            var array = Array.CreateInstance(_faceType, indexes.Count);
            for (int i = 0; i < indexes.Count; i++)
                array.SetValue(faces[indexes[i]], i);
            return (array, null);
        }

        private static List<object> GetFacesList(object pbMesh)
        {
            if (_facesProperty == null) return null;
            if (_facesProperty.GetValue(pbMesh) is not IEnumerable enumerable) return null;
            return enumerable.Cast<object>().ToList();
        }

        private static List<Vector3> GetPositionsList(object pbMesh)
        {
            if (_positionsProperty == null) return null;
            if (_positionsProperty.GetValue(pbMesh) is not IEnumerable enumerable) return null;
            try { return enumerable.Cast<object>().Select(v => (Vector3)v).ToList(); }
            catch { return null; }
        }

        /// <summary>Rebuilds the visible Unity mesh after a ProBuilder op (ToMesh + Refresh).</summary>
        private static void RebuildMesh(object pbMesh)
        {
            if (_toMeshMethod != null) InvokeFillingDefaults(_toMeshMethod, pbMesh);
            if (_refreshMethod != null) InvokeFillingDefaults(_refreshMethod, pbMesh);
            EditorUtility.SetDirty((UnityEngine.Object)pbMesh);
        }

        private static void AddMeshCounts(Dictionary<string, object> result, object pbMesh)
        {
            try
            {
                var faceCount = _pbMeshType.GetProperty("faceCount")?.GetValue(pbMesh);
                var vertexCount = _pbMeshType.GetProperty("vertexCount")?.GetValue(pbMesh);
                if (faceCount != null) result["faceCount"] = faceCount;
                if (vertexCount != null) result["vertexCount"] = vertexCount;
            }
            catch
            {
                // Counts are best-effort extras.
            }
        }

        /// <summary>
        /// Invokes a method, filling unsupplied trailing parameters with their
        /// declared defaults (reflection does not apply C# default arguments).
        /// </summary>
        private static object InvokeFillingDefaults(MethodInfo method, object target, params object[] provided)
        {
            var ps = method.GetParameters();
            var full = new object[ps.Length];
            for (int i = 0; i < ps.Length; i++)
            {
                if (i < provided.Length)
                {
                    full[i] = provided[i];
                }
                else if (ps[i].HasDefaultValue)
                {
                    full[i] = ps[i].DefaultValue;
                    // Enum defaults surface as boxed underlying ints — convert
                    // or Invoke throws an argument type mismatch.
                    if (ps[i].ParameterType.IsEnum && full[i] != null && full[i].GetType() != ps[i].ParameterType)
                        full[i] = Enum.ToObject(ps[i].ParameterType, full[i]);
                }
                else
                {
                    full[i] = ps[i].ParameterType.IsValueType ? Activator.CreateInstance(ps[i].ParameterType) : null;
                }
            }
            return method.Invoke(target, full);
        }

        private static Vector3 GetVector3(Dictionary<string, object> args, string key, Vector3 defaultValue)
        {
            if (!args.TryGetValue(key, out var raw) || raw is not List<object> list || list.Count < 3)
                return defaultValue;
            try
            {
                return new Vector3(
                    Convert.ToSingle(list[0], System.Globalization.CultureInfo.InvariantCulture),
                    Convert.ToSingle(list[1], System.Globalization.CultureInfo.InvariantCulture),
                    Convert.ToSingle(list[2], System.Globalization.CultureInfo.InvariantCulture));
            }
            catch
            {
                return defaultValue;
            }
        }

        private static List<int> GetIntList(Dictionary<string, object> args, string key)
        {
            var result = new List<int>();
            if (args.TryGetValue(key, out var raw) && raw is List<object> list)
            {
                foreach (var item in list)
                {
                    try { result.Add(Convert.ToInt32(item)); }
                    catch { /* skip non-numeric entries */ }
                }
            }
            return result;
        }

        private static List<object> VectorToList(Vector3 v) =>
            new List<object> { v.x, v.y, v.z };
    }
}

#endif
