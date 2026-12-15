using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using UnityEditor;
using UnityEngine;
using A = UnityMCP.GraphAuthoringApi;
using Map = System.Collections.Generic.Dictionary<string, object>;

namespace UnityMCP
{
    [Serializable]
    internal class StudioMove
    {
        public string globalId, hierarchy, scene, parentId, prefab, sceneHash, prefabHash;
        public Vector3 before, after, worldBefore, worldAfter;
        public Matrix4x4 parentMatrix;
        public int overrideMask, appliedOverrideMask;
    }

    [Serializable]
    internal class StudioSource
    {
        public string path, guid, before, after;
        public bool bom;

        internal string FullPath()
        {
            A.Require(path.StartsWith("Assets/", StringComparison.Ordinal) && path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase), "Choose a C# source file under Assets.");
            A.Require(ProjectPathResolver.TryResolveWriteTarget(path, out var full, out var canonical, out _, out var why), why);
            A.Require(path == canonical && File.Exists(full) && new FileInfo(full).Length <= 65536, "Choose an existing canonical source path under 64 KiB.");
            return full;
        }

        internal string Read(out bool hasBom)
        {
            byte[] data = File.ReadAllBytes(FullPath());
            hasBom = data.Length >= 3 && data[0] == 239 && data[1] == 187 && data[2] == 191;
            int start = hasBom ? 3 : 0;
            return new UTF8Encoding(false, true).GetString(data, start, data.Length - start);
        }

        internal void Write(string expected, string replacement, Action<string> deleteTemporary = null,
            Func<string, byte[]> readDisplaced = null)
        {
            Check(expected);
            string full = FullPath();
            string token = "." + Guid.NewGuid().ToString("N");
            string staged = full + token + ".studio-new~";
            string displaced = full + token + ".studio-original~";
            var encoding = new UTF8Encoding(bom, true);
            byte[] expectedBytes = encoding.GetPreamble().Concat(encoding.GetBytes(expected)).ToArray();
            byte[] replacementBytes = encoding.GetPreamble().Concat(encoding.GetBytes(replacement)).ToArray();
            try
            {
                File.WriteAllBytes(staged, replacementBytes);
                Check(expected);
                File.Replace(staged, full, displaced);
                try
                {
                    byte[] original = (readDisplaced ?? File.ReadAllBytes)(displaced);
                    if (!original.SequenceEqual(expectedBytes))
                        throw new IOException("Concurrent source edit interrupted review: " + path);
                }
                catch (Exception verification)
                {
                    // Restore the actual displaced file, which may contain a newer manual edit.
                    // Keep the outgoing file too until its bytes prove it was our replacement.
                    string outgoing = full + token + ".studio-recovery~";
                    try
                    {
                        Check(replacement);
                        File.Replace(displaced, full, outgoing);
                        if (!File.ReadAllBytes(outgoing).SequenceEqual(replacementBytes))
                            throw new IOException("A newer edit is retained at " + outgoing);
                    }
                    catch (Exception recovery)
                    {
                        throw new IOException(verification.Message + ". Check retained source backups " +
                            displaced + " and " + outgoing + ". " + recovery.Message, verification);
                    }
                    Cleanup(outgoing, deleteTemporary);
                    throw;
                }
                Cleanup(displaced, deleteTemporary);
            }
            finally { Cleanup(staged, deleteTemporary); }
        }

        // Once the replacement is verified, an undeletable backup must not turn
        // a committed change into a failed write outside the group's rollback list.
        static void Cleanup(string file, Action<string> deleteTemporary)
        {
            if (!File.Exists(file)) return;
            try { (deleteTemporary ?? File.Delete)(file); }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                Debug.LogWarning("Studio retained temporary file " + file + ": " + ex.Message);
            }
        }

        internal void Check(string expected)
        {
            string content = Read(out bool currentBom);
            A.Require(currentBom == bom && content == expected && AssetDatabase.AssetPathToGUID(path) == guid,
                "Source changed since review: " + path);
        }
    }

    [Serializable]
    internal class StudioOption
    {
        public string name;
        public StudioMove[] moves;
        public StudioSource[] sources;
        internal float CombinedMovement => moves.Sum(m => Vector3.Distance(m.worldBefore, m.worldAfter));
    }

    [Serializable]
    internal class StudioReview
    {
        public string reviewId, title, state = "pending";
        // Per invocation only. A resumed review must never inherit the previous caller.
        [NonSerialized] internal string actor, origin, eventTarget;
        public StudioOption[] alternatives;
        public int selected, revision;
        public List<string> locks = new List<string>();
        internal StudioOption Choice => alternatives[selected];
        internal static StudioReview Current => StudioStore.Current;
        internal bool Interrupted => state == "applying" || state == "reverting";
        internal void Store(string action = "prepare") => StudioStore.Save(this, action);

        internal static GameObject Resolve(string id)
        {
            A.Require(GlobalObjectId.TryParse(id, out var parsed), "Invalid GameObject globalId.");
            var go = GlobalObjectId.GlobalObjectIdentifierToObjectSlow(parsed) as GameObject;
            A.Require(go && go.scene.IsValid() && go.scene.isLoaded && !string.IsNullOrEmpty(go.scene.path)
                && !EditorUtility.IsPersistent(go) && UnityEditor.SceneManagement.PrefabStageUtility.GetPrefabStage(go) == null,
                "Target must be a saved GameObject in a loaded scene: " + id);
            return go;
        }

        private static string Id(GameObject go) => GlobalObjectId.GetGlobalObjectIdSlow(go).ToString();
        private static string Hierarchy(Transform t) => t.parent ? Hierarchy(t.parent) + "/" + t.name : t.name;
        private static Matrix4x4 Matrix(Transform t) => t.parent ? t.parent.localToWorldMatrix : Matrix4x4.identity;

        internal static string DiskHash(string path, Dictionary<string, string> cache)
        {
            if (string.IsNullOrEmpty(path)) return "";
            if (cache.TryGetValue(path, out var cached)) return cached;
            string full = Path.GetFullPath(path);
            if (!File.Exists(full)) throw new InvalidOperationException("Backing asset is missing: " + path);
            using (var stream = File.OpenRead(full))
            using (var sha = SHA256.Create())
                return cache[path] = Convert.ToBase64String(sha.ComputeHash(stream));
        }

        private static readonly string[] PositionAxes = { "x", "y", "z" };

        private static int OverrideMask(Transform transform)
        {
            if (!PrefabUtility.IsPartOfPrefabInstance(transform)) return 0;
            int result = 0;
            var position = new SerializedObject(transform).FindProperty("m_LocalPosition");
            for (int i = 0; i < PositionAxes.Length; i++)
                if (position.FindPropertyRelative(PositionAxes[i]).prefabOverride) result |= 1 << i;
            return result;
        }

        private static void RestoreOverrideState(Transform target, int originalMask)
        {
            if (!PrefabUtility.IsPartOfPrefabInstance(target)) return;
            foreach (var axis in PositionAxes.Select((name, index) => new { name, index }))
            {
                if ((originalMask & (1 << axis.index)) != 0) continue;
                var so = new SerializedObject(target);
                var property = so.FindProperty("m_LocalPosition." + axis.name);
                if (property.prefabOverride && !property.isDefaultOverride)
                    PrefabUtility.RevertPropertyOverride(property, InteractionMode.AutomatedAction);
            }
            A.Require(OverrideMask(target) == originalMask, "Could not restore the original prefab position override state.");
        }

        internal static StudioMove Capture(string id, Vector3 position, Dictionary<string, string> hashes)
        {
            var go = Resolve(id);
            var t = go.transform;
            string prefab = PrefabUtility.GetPrefabAssetPathOfNearestInstanceRoot(go);
            return new StudioMove { globalId = id, hierarchy = Hierarchy(t), scene = go.scene.path,
                parentId = t.parent ? Id(t.parent.gameObject) : "", parentMatrix = Matrix(t), overrideMask = OverrideMask(t),
                prefab = prefab, sceneHash = DiskHash(go.scene.path, hashes), prefabHash = DiskHash(prefab, hashes), before = t.localPosition,
                after = position, worldBefore = t.position, worldAfter = Matrix(t).MultiplyPoint3x4(position) };
        }

        private static float[] XYZ(Vector3 v) => new[] { v.x, v.y, v.z };

        private static string SourceHash(string text, bool bom)
        {
            using var sha = SHA256.Create();
            return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes((bom ? "\uFEFF" : "") + text)))
                .Replace("-", "").ToLowerInvariant();
        }

        // Inspection and mutation use the same comparisons. A missing scene must
        // still leave the receipt and every other target available for inspection.
        internal IEnumerable<Map> Checks(bool reverse)
        {
            var hashes = new Dictionary<string, string>();
            foreach (var m in Choice.moves)
            {
                var check = new Map {
                    ["target"] = m.globalId, ["property"] = "m_LocalPosition", ["before"] = XYZ(m.before),
                    ["proposed"] = XYZ(m.after), ["current"] = null, ["conflict"] = ""
                };
                try
                {
                    var current = Capture(m.globalId, m.after, hashes);
                    check["current"] = XYZ(current.before);
                    check["currentOverrideMask"] = current.overrideMask;
                    A.Require(!locks.Contains(m.globalId), "Locked: " + m.hierarchy);
                    A.Require(current.parentId == m.parentId && current.scene == m.scene && current.hierarchy == m.hierarchy &&
                        current.parentMatrix.Equals(m.parentMatrix), "Hierarchy or parent changed: " + m.hierarchy);
                    A.Require(current.prefabHash == m.prefabHash && current.prefab == m.prefab, "Prefab changed: " + m.hierarchy);
                    A.Require(current.before.Equals(reverse ? m.after : m.before), "Position changed: " + m.hierarchy);
                    A.Require(current.overrideMask == (reverse ? m.appliedOverrideMask : m.overrideMask), "Overrides changed: " + m.hierarchy);
                    A.Require(current.sceneHash == m.sceneHash, "Unobserved scene file change: " + m.scene);
                }
                catch (Exception ex) { check["conflict"] = ex.Message; }
                yield return check;
            }
            foreach (var s in Choice.sources)
            {
                var check = new Map {
                    ["target"] = s.path, ["property"] = "sha256", ["before"] = SourceHash(s.before, s.bom),
                    ["proposed"] = SourceHash(s.after, s.bom), ["current"] = null, ["conflict"] = ""
                };
                try
                {
                    string current = s.Read(out bool bom);
                    check["current"] = SourceHash(current, bom);
                    A.Require(!locks.Contains(s.path), "Locked: " + s.path);
                    A.Require(current == (reverse ? s.after : s.before) && bom == s.bom && AssetDatabase.AssetPathToGUID(s.path) == s.guid,
                        "Source changed since review: " + s.path);
                }
                catch (Exception ex) { check["conflict"] = ex.Message; }
                yield return check;
            }
        }

        private void Verify(bool reverse)
        {
            foreach (var check in Checks(reverse))
                A.Require((string)check["conflict"] == "", (string)check["conflict"]);
        }

        internal void Validate(bool reverse)
        {
            A.Require(!EditorApplication.isPlayingOrWillChangePlaymode && !EditorApplication.isCompiling && !EditorApplication.isUpdating, "Studio requires stable edit mode.");
            A.Require(state == (reverse ? "accepted" : "pending"), "Review state is " + state);
            Verify(reverse);
        }

        internal void Apply(bool reverse, Action<string> deleteTemporary = null, Func<string, byte[]> readDisplaced = null)
        {
            Validate(reverse);
            string previousState = state;
            var changed = new List<StudioSource>();
            string label = string.IsNullOrEmpty(title) ? Choice.name : title + " / " + Choice.name;
            using var undo = new AuthoringUndoScope("Studio " + (reverse ? "revert " : "accept ") + label);
            string started = reverse ? "reverting" : "applying";
            state = started;
            try { Store(started); }
            catch { state = previousState; throw; }
            try
            {
                AssetDatabase.StartAssetEditing();
                try
                {
                    foreach (var m in Choice.moves)
                    {
                        var t = Resolve(m.globalId).transform;
                        var obj = new SerializedObject(t);
                        var property = obj.FindProperty("m_LocalPosition");
                        property.vector3Value = reverse ? m.before : m.after;
                        obj.ApplyModifiedProperties();
                        if (reverse) RestoreOverrideState(t, m.overrideMask);
                        else m.appliedOverrideMask = OverrideMask(t);
                        A.Require(t.localPosition.Equals(reverse ? m.before : m.after), "Could not verify " + m.hierarchy);
                    }
                    foreach (var s in Choice.sources)
                    {
                        s.Write(reverse ? s.after : s.before, reverse ? s.before : s.after, deleteTemporary, readDisplaced);
                        changed.Add(s);
                        s.Check(reverse ? s.before : s.after);
                        AssetDatabase.ImportAsset(s.path);
                    }
                }
                finally { AssetDatabase.StopAssetEditing(); }
                Verify(!reverse);
                state = reverse ? "reverted" : "accepted";
                Store(reverse ? "revert" : "accept");
            }
            catch (Exception failure)
            {
                state = previousState;
                var rollbackErrors = new List<string>();
                try
                {
                    Undo.FlushUndoRecordObjects();
                    undo.Revert();
                }
                catch (Exception ex) { rollbackErrors.Add("Scene undo: " + ex.Message); }
                foreach (var s in changed.AsEnumerable().Reverse())
                {
                    try
                    {
                        s.Write(reverse ? s.before : s.after, reverse ? s.after : s.before);
                        AssetDatabase.ImportAsset(s.path);
                    }
                    catch (Exception ex) { rollbackErrors.Add(s.path + ": " + ex.Message); }
                }
                try
                {
                    Verify(reverse);
                    if (rollbackErrors.Count == 0) Store("rollback");
                }
                catch (Exception ex) { rollbackErrors.Add(ex.Message); }
                if (rollbackErrors.Count != 0)
                {
                    state = started;
                    throw new IOException(failure.Message + ". Recovery required. Inspect the Studio receipt: " +
                        string.Join(", ", rollbackErrors), failure);
                }
                throw;
            }
        }
    }
}
