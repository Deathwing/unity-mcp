#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using UnityEditor;
using UnityEngine;
using UnityEngine.Serialization;
using Map = System.Collections.Generic.Dictionary<string, object>;

namespace UnityMCP
{
    internal static class RefactorTools
    {
        private const BindingFlags Fields = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;
        private const string Prefix = "UnityMCP.Refactor.";
        private const string Coverage = "Active Editor compilation and direct source consumers. String and YAML matches are candidates. Other build configurations, compiled clients, generated sources, binary assets and runtime-computed names need separate review.";

        [MCPTool("refactor", Description = "Find C# callers and UnityEvents or rename a serialized field.", Tags = new[] { "scripts", "assets/references" }, Destructive = true,
            Details = "preview {scriptPath,typeName,oldName,newName} resolves the field and C# references with the active Unity compiler, checks the edited bindings and reports string and serialized-property candidates. apply {planId,confirm:true,acknowledgeRisks?:true} rebuilds the preview and checks script and metadata hashes before a checkpointed write. validate {planId} checks disk hashes and the compiled migration attribute after Unity reloads. Assets scripts only. Preview and validate are read-only for project assets. Receipts survive domain reload in this Editor session.")]
        [MCPParam("action", EnumValues = new[] { "preview", "apply", "validate", "callers" }, Description = "Default preview.")]
        [MCPParam("method", Description = "callers: declared method name.")]
        [MCPParam("parameterTypes", Type = "array", ItemType = "string", Description = "callers: exact types e.g. [] or [System.Int32].")]
        [MCPParam("bindingRoot", Description = "callers: prefab folder under Assets.")]
        [MCPParam("includeRuntime", Type = "boolean", Description = "callers: inspect nonpersistent event registrations.")]
        [MCPParam("scriptPath", Description = "Preview requires the declaring Assets/*.cs path.")]
        [MCPParam("typeName", Description = "Fully qualified declaring type, with + for a nested type.")]
        [MCPParam("oldName", Description = "Serialized instance field name.")]
        [MCPParam("newName", Description = "New C# identifier.")]
        [MCPParam("planId", Description = "Copy the SHA-256 plan ID from preview.")]
        [MCPParam("confirm", Type = "boolean", Description = "Apply the reviewed plan.")]
        [MCPParam("acknowledgeRisks", Type = "boolean", Description = "Accept reported binding candidates or incomplete asset coverage.")]
        [MCPParam("dryRun", Type = "boolean", Description = "Recheck the plan without writing.")]
        internal static object Run(Map args) => Execute(args);

        private static async Task<object> Execute(Map args)
        {
            try
            {
                var action = ToolRegistry.GetString(args, "action", "preview");
                if (action == "callers")
                {
                    var path = ToolRegistry.GetString(args, "scriptPath", "");
                    if (!path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)) throw new ArgumentException("Select an Assets C# script.");
                    Full(path);
                    return await RefactorCallers.Find(args, path);
                }
                var id = ToolRegistry.GetString(args, "planId", "");
                if (action == "validate") return Validate(id);
                if (action != "apply" && action != "preview") return ToolError.InvalidArgs("Use callers, preview, apply or validate.");
                RequireStable();
                Map selector;
                if (action == "apply")
                {
                    selector = Load(id, "selector");
                    if (TryLoad(id, "receipt") != null) return Validate(id);
                }
                else selector = new[] { "scriptPath", "typeName", "oldName", "newName" }
                    .ToDictionary(k => k, k => (object)(ToolRegistry.GetString(args, k, null) ?? throw new ArgumentException(k + " is required.")));

                var script = (string)selector["scriptPath"];
                var type = (string)selector["typeName"];
                var oldName = (string)selector["oldName"];
                var newName = (string)selector["newName"];
                if (!script.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)) throw new ArgumentException("Select an Assets C# script.");
                Full(script);
                var invocation = RefactorCompilerHost.Capture(script, type, oldName, newName);
                var declaring = LoadedType(invocation.Owner, type);
                CheckField(declaring, oldName, newName);
                var token = McpCancellation.Token;
                var plan = await Task.Run(() => RefactorCompilerHost.Analyze(invocation, token));
                token.ThrowIfCancellationRequested();
                RequireStable();
                var images = new Dictionary<string, byte[]>(StringComparer.Ordinal);
                var files = ((List<object>)plan["files"]).Cast<Map>().ToList();
                foreach (var file in files)
                {
                    var path = (string)file["path"];
                    var physical = Full(path);
                    if (HashFile(physical) != (string)file["beforeSha256"])
                        return ToolError.Make("STALE_REFACTOR_PLAN", "Source changed during analysis: " + path);
                    images.Add(path, Convert.FromBase64String((string)file["postimage"]));
                    file.Remove("postimage");
                    file["metaSha256"] = HashFile(Full(path + ".meta", allowMissing: true));
                }
                var computed = Hash(Encoding.UTF8.GetBytes(MiniJSON.Serialize(selector) + MiniJSON.Serialize(plan)));
                if (action == "apply" && id != computed)
                    return ToolError.Make("STALE_REFACTOR_PLAN", "The compiler inputs, reviewed results or file hashes changed. Preview the rename again.");
                plan["planId"] = computed;
                plan["target"] = selector;
                plan["coverage"] = Coverage;
                plan["migrationAttribute"] = "UnityEngine.Serialization.FormerlySerializedAs(" + oldName + ")";
                plan["requiresRiskAcknowledgment"] = Convert.ToInt32(plan["bindingRiskCount"]) != 0 || Convert.ToInt32(plan["skippedAssets"]) != 0;
                if (action == "preview")
                {
                    Save(computed, "selector", selector);
                    // A matching preview proves the reviewed source and metadata preimages
                    // are back, for example after an intentional checkpoint restore.
                    SessionState.EraseString(Prefix + computed + ".receipt");
                    return plan;
                }
                var gate = MutationGate.Check(args, "apply", "Rename a serialized field in " + files.Count + " script(s)", true, () => plan);
                if (gate != null) return gate;
                if ((bool)plan["requiresRiskAcknowledgment"] && !ToolRegistry.GetBool(args, "acknowledgeRisks"))
                    return ToolError.Make("REFACTOR_BINDINGS_REQUIRE_REVIEW", "Review bindingRisks, skippedAssets and coverage before passing acknowledgeRisks:true.");
                return Apply(id, selector, invocation.Owner, files, images);
            }
            catch (OperationCanceledException) { return ToolError.Make(ToolErrorCodes.Canceled, "Refactoring was canceled before apply."); }
            catch (Exception ex) { return ToolError.InvalidArgs(ex.Message); }
        }

        private static void RequireStable()
        {
            if (EditorApplication.isPlayingOrWillChangePlaymode || EditorApplication.isUpdating || EditorApplication.isCompiling ||
                EditorUtility.scriptCompilationFailed || BuildPipeline.isBuildingPlayer)
                throw new InvalidOperationException("Refactoring requires a stable Edit mode project with a successful compilation.");
        }

        private static Type LoadedType(string owner, string type)
        {
            var assembly = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == owner);
            return assembly?.GetType(type, false) ?? throw new ArgumentException("The selected type is absent from the loaded assembly " + owner + ".");
        }

        internal static void CheckField(Type type, string oldName, string newName)
        {
            var field = type.GetField(oldName, Fields);
            if (type.ContainsGenericParameters || field == null || !SerializedField(field) ||
                !(typeof(MonoBehaviour).IsAssignableFrom(type) || typeof(ScriptableObject).IsAssignableFrom(type) || type.IsSerializable))
                throw new ArgumentException("Select a serialized instance field on a concrete script type or serializable data type.");
            var fieldType = field.FieldType;
            if (fieldType.IsArray && fieldType.GetArrayRank() == 1) fieldType = fieldType.GetElementType();
            else if (fieldType.IsGenericType && fieldType.GetGenericTypeDefinition() == typeof(List<>)) fieldType = fieldType.GetGenericArguments()[0];
            bool managed = field.IsDefined(typeof(SerializeReference), false);
            if (managed && (fieldType.IsValueType || fieldType == typeof(string) || typeof(UnityEngine.Object).IsAssignableFrom(fieldType)))
                throw new ArgumentException("SerializeReference requires a managed class or interface.");
            if (fieldType.IsPointer || fieldType.IsArray || fieldType.IsGenericType || typeof(Delegate).IsAssignableFrom(fieldType) ||
                fieldType == typeof(IntPtr) || fieldType == typeof(UIntPtr) ||
                (fieldType.IsEnum && (Enum.GetUnderlyingType(fieldType) == typeof(long) || Enum.GetUnderlyingType(fieldType) == typeof(ulong))) ||
                (!managed && !typeof(UnityEngine.Object).IsAssignableFrom(fieldType) && !(fieldType.IsSerializable &&
                (fieldType.IsPrimitive || fieldType.IsEnum || fieldType == typeof(string) || fieldType.Assembly != typeof(string).Assembly))))
                throw new ArgumentException("The selected field type is outside the supported serialization types.");
            var family = new List<Type> { type };
            for (var baseType = type.BaseType; baseType != null; baseType = baseType.BaseType) family.Add(baseType);
            family.AddRange(TypeCache.GetTypesDerivedFrom(type));
            foreach (var member in family.SelectMany(t => t.GetFields(Fields)).Where(SerializedField))
            {
                if (member.DeclaringType == type && member.Name == oldName) continue;
                if (member.Name == newName || member.GetCustomAttributes<FormerlySerializedAsAttribute>().Any(a => a.oldName == newName || a.oldName == oldName))
                    throw new ArgumentException("A serialized field or migration alias conflicts on " + member.DeclaringType.FullName + "." + member.Name);
            }
        }

        private static bool SerializedField(FieldInfo field) => !field.IsStatic && !field.IsLiteral && !field.IsInitOnly && !field.IsNotSerialized &&
            (field.IsPublic || field.IsDefined(typeof(SerializeField), false) || field.IsDefined(typeof(SerializeReference), false));

        private static object Apply(string id, Map selector, string owner, List<Map> files, Dictionary<string, byte[]> images)
        {
            if (ToolDenylist.IsDisabled("manage_asset_checkpoint")) return ToolError.Make(ToolErrorCodes.ToolDisabled, "Refactoring requires manage_asset_checkpoint.");
            var before = new Map();
            foreach (var file in files)
            {
                var path = (string)file["path"];
                before[path] = file["beforeSha256"];
                before[path + ".meta"] = file["metaSha256"];
            }
            var checkpoint = (Map)AssetCheckpointTools.Run(new Map { ["action"] = "create", ["paths"] = images.Keys.Cast<object>().ToList(), ["expectedCurrentSha256"] = before,
                ["label"] = "Before serialized field rename " + id.Substring(0, 12) });
            if (checkpoint.ContainsKey("error")) return checkpoint;
            var expected = new Map();
            foreach (var file in files)
            {
                var path = (string)file["path"];
                expected[path] = file["afterSha256"];
                expected[path + ".meta"] = file["metaSha256"];
            }
            var recovery = new Map { ["tool"] = "unity_manage_asset_checkpoint", ["params"] = new Map { ["action"] = "restore",
                ["confirm"] = true, ["checkpoint"] = checkpoint["checkpoint"], ["expectedCurrentSha256"] = expected } };
            var receipt = new Map { ["planId"] = id, ["checkpoint"] = checkpoint["checkpoint"], ["recovery"] = recovery,
                ["target"] = selector, ["ownerAssembly"] = owner, ["state"] = "applying" };
            Save(id, "receipt", receipt);
            try
            {
                WriteLocked(files, images);
                receipt["state"] = "awaitingCompilation";
                Save(id, "receipt", receipt);
                AssetDatabase.Refresh();
                receipt["next"] = new Map { ["tool"] = "unity_refactor", ["params"] = new Map { ["action"] = "validate", ["planId"] = id } };
                return receipt;
            }
            catch (Exception ex)
            {
                receipt["state"] = "applyFailed";
                Save(id, "receipt", receipt);
                return ToolError.Make(ToolErrorCodes.ToolException, ex.Message, "Inspect validate and the recovery checkpoint before retrying.", false, receipt);
            }
        }

        // Hold all scripts against writers from the first precondition check through commit
        // or rollback. The durable checkpoint also covers interruption of the Editor itself.
        private static void WriteLocked(List<Map> files, Dictionary<string, byte[]> images)
        {
            var locked = new Dictionary<string, FileStream>();
            var originals = new Dictionary<string, byte[]>();
            var touched = new List<string>();
            try
            {
                foreach (var file in files)
                {
                    var path = (string)file["path"];
                    var stream = new FileStream(Full(path), FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
                    locked.Add(path, stream);
                    using (var buffer = new MemoryStream()) { stream.CopyTo(buffer); originals[path] = buffer.ToArray(); }
                    if (Hash(originals[path]) != (string)file["beforeSha256"] ||
                        HashFile(Full(path + ".meta", true)) != (string)file["metaSha256"])
                        throw new IOException("File or metadata changed before apply: " + path);
                    if (Hash(images[path]) != (string)file["afterSha256"]) throw new IOException("Invalid compiler postimage.");
                }
                foreach (var path in locked.Keys)
                {
                    touched.Add(path);
                    Replace(locked[path], images[path]);
                }
            }
            catch
            {
                var failures = new List<string>();
                foreach (var path in touched)
                {
                    try { Replace(locked[path], originals[path]); }
                    catch (Exception ex) { failures.Add(path + " (" + ex.Message + ")"); }
                }
                if (failures.Count > 0) throw new IOException("Rollback requires inspection of " + string.Join(", ", failures));
                throw;
            }
            finally { foreach (var stream in locked.Values) stream.Dispose(); }
        }

        private static void Replace(FileStream stream, byte[] image)
        {
            stream.Position = 0;
            stream.Write(image, 0, image.Length);
            stream.SetLength(image.Length);
            stream.Flush(true);
        }

        private static Map Validate(string id)
        {
            var receipt = Load(id, "receipt");
            var selector = (Map)receipt["target"];
            var expected = (Map)((Map)((Map)receipt["recovery"])["params"])["expectedCurrentSha256"];
            var changed = expected.Where(p => !Equals(HashFile(Full(p.Key, true)), p.Value)).Select(p => p.Key).ToArray();
            var compiling = EditorApplication.isCompiling || EditorApplication.isUpdating;
            var failed = EditorUtility.scriptCompilationFailed;
            var assembly = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == (string)receipt["ownerAssembly"]);
            var type = assembly?.GetType((string)selector["typeName"], false);
            var field = type?.GetField((string)selector["newName"], Fields);
            var migrated = field != null && type.GetField((string)selector["oldName"], Fields) == null &&
                field.GetCustomAttributes<FormerlySerializedAsAttribute>().Any(a => a.oldName == (string)selector["oldName"]);
            receipt["hashMismatches"] = changed;
            receipt["compiling"] = compiling;
            receipt["compilationFailed"] = failed;
            receipt["compiledMigration"] = migrated;
            receipt["verified"] = !compiling && !failed && migrated && changed.Length == 0;
            if ((bool)receipt["verified"]) receipt["state"] = "verified";
            else if (failed) receipt["state"] = "compilationFailed";
            else if (changed.Length > 0) receipt["state"] = "filesChanged";
            return receipt;
        }

        private static Map TryLoad(string id, string kind)
        {
            if (id == null || id.Length != 64 || id.Any(c => !"0123456789abcdef".Contains(c))) throw new ArgumentException("Use the planId from preview.");
            return MiniJSON.Deserialize(SessionState.GetString(Prefix + id + "." + kind, "")) as Map;
        }

        private static Map Load(string id, string kind) => TryLoad(id, kind) ?? throw new ArgumentException("No " + kind + " for that plan in this Editor session.");
        private static void Save(string id, string kind, Map value) => SessionState.SetString(Prefix + id + "." + kind, MiniJSON.Serialize(value));

        private static string Full(string path, bool allowMissing = false)
        {
            if (!path.StartsWith("Assets/", StringComparison.Ordinal)) throw new ArgumentException("Refactor writes require Assets/ paths.");
            if (!ProjectPathResolver.TryResolveAssetsPath(path.Substring(7), false, out var full, out var error))
                throw new ArgumentException(error);
            if (ProjectPathResolver.ToAssetPath(full) != path || (!allowMissing && !File.Exists(full))) throw new ArgumentException("Expected a canonical asset file: " + path);
            return full;
        }

        private static string HashFile(string path) => File.Exists(path) ? Hash(File.ReadAllBytes(path)) : null;
        private static string Hash(byte[] bytes)
        {
            using (var sha = SHA256.Create()) return BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", "").ToLowerInvariant();
        }
    }
}
#endif
