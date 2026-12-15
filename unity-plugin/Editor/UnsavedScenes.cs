// UnsavedScenes — what to do about loaded scenes with unsaved changes before an
// operation whose Unity code would otherwise open the modal save prompt, which
// blocks the main thread and with it every other tool call. Main thread only.

#if UNITY_EDITOR

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

using UnityEditor;
using UnityEditor.SceneManagement;

using UnityEngine;
using UnityEngine.SceneManagement;

namespace UnityMCP
{
    [InitializeOnLoad]
    internal static class UnsavedScenes
    {
        // Leaving play mode restores the open scenes over a few ticks. Until that is done they are dirty and
        // differ from their files although nobody changed them.
        private const double RestoreSeconds = 3;
        private const int RestorePollMs = 250;

        private static double s_EnteredEditModeAt = double.NegativeInfinity;

        static UnsavedScenes()
        {
            EditorApplication.playModeStateChanged += change =>
            {
                if (change == PlayModeStateChange.EnteredEditMode)
                    s_EnteredEditModeAt = EditorApplication.timeSinceStartup;
            };
        }

        /// <summary>
        /// Loaded scenes with unsaved changes.
        /// </summary>
        internal static List<Scene> Dirty()
        {
            var list = new List<Scene>();
            for (var i = 0; i < SceneManager.sceneCount; i++)
            {
                var scene = SceneManager.GetSceneAt(i);
                if (scene.isDirty)
                    list.Add(scene);
            }

            return list;
        }

        /// <summary>
        /// Null when no scene is dirty (or saveScenes:true saved them), else the refusal.
        /// </summary>
        internal static Dictionary<string, object> EnsureSaved(Dictionary<string, object> args, string what)
        {
            var dirty = Dirty();
            if (dirty.Count == 0)
                return null;

            if (!ToolRegistry.GetBool(args, "saveScenes"))
                return ToolError.Make(ToolErrorCodes.InvalidArgs, $"{what} needs saved scenes: {dirty.Count} loaded scene(s) have unsaved changes.",
                    "Save them (manage_scene save) or pass saveScenes:true.", false, Listed(dirty.Select(Describe)));

            return UntitledError(dirty, what) ?? Save(dirty);
        }

        /// <summary>
        /// Leaves neither a dirty scene nor unsaved Prefab Mode changes behind for a test run, or returns the
        /// refusal, which changes nothing. Scenes whose content equals their files only carry a stale dirty flag:
        /// they are opened again from disk, which clears it. Real changes are refused unless the caller passes
        /// saveScenes:true or discardSceneChanges:true, or the saveChanges dialog policy already answers the prompt
        /// this replaces. <paramref name="note"/> receives what was done, if anything.
        /// </summary>
        internal static async Task<Dictionary<string, object>> ResolveForTestRun(Dictionary<string, object> args, Action<string> note,
            Func<Dictionary<string, object>> recheck = null)
        {
            var refusal = recheck?.Invoke();
            if (refusal != null)
                return refusal;

            var save = ToolRegistry.GetBool(args, "saveScenes");
            var discard = ToolRegistry.GetBool(args, "discardSceneChanges");
            if (save && discard)
                return ToolError.InvalidArgs("saveScenes and discardSceneChanges cannot both be true.");

            var dirty = Dirty();
            var stale = dirty.All(MatchesFile);
            while (!stale && EditorApplication.timeSinceStartup - s_EnteredEditModeAt <= RestoreSeconds)
            {
                await Task.Delay(RestorePollMs);
                refusal = recheck?.Invoke();
                if (refusal != null)
                    return refusal;

                dirty = Dirty();
                stale = dirty.All(MatchesFile);
            }

            if (!save && !discard)
            {
                var policy = ModalPolicy.SaveChanges;
                save = policy == ModalPolicy.Save;
                discard = policy == ModalPolicy.Discard;
            }

            var stage = PrefabStageUtility.GetCurrentPrefabStage();
            if (stage != null && !stage.scene.isDirty)
                stage = null;

            if (dirty.Count == 0 && stage == null)
                return null;

            // RestoreSceneManagerSetup cannot represent an untitled scene. Refuse an
            // automatic reload if it would close an unrelated clean additive scene.
            if (stale && dirty.Count > 0 && !discard &&
                Enumerable.Range(0, SceneManager.sceneCount).Any(i => string.IsNullOrEmpty(SceneManager.GetSceneAt(i).path)))
                stale = false;

            // Named before anything is opened again: a reopened scene's old handle has no path.
            var flagged = string.Join(", ", dirty.Select(Describe));
            var unsaved = stale ? new List<string>() : dirty.Select(Describe).ToList();
            if (stage != null)
                unsaved.Add(stage.assetPath + " (Prefab Mode)");

            if (unsaved.Count > 0 && !save && !discard)
                return ToolError.Make(ToolErrorCodes.InvalidArgs, "Open scenes or the prefab in Prefab Mode have unsaved changes. No tests were started.",
                    "Pass saveScenes:true to save them, or discardSceneChanges:true to drop them.", false, Listed(unsaved));

            if (save && !stale)
            {
                var untitled = UntitledError(dirty, "A test run");
                if (untitled != null)
                    return untitled;
            }

            // The prefab first: opening scenes leaves Prefab Mode, which has a save prompt of its own.
            if (stage != null)
            {
                if (save)
                {
                    PrefabUtility.SaveAsPrefabAsset(stage.prefabContentsRoot, stage.assetPath, out var saved);
                    if (!saved)
                        return ToolError.Make(ToolErrorCodes.ToolError, "Saving the prefab in Prefab Mode failed. No tests were started.", null, true, Listed(unsaved));
                }

                stage.ClearDirtiness();
                StageUtility.GoToMainStage();
            }

            if (save && !stale)
            {
                var failed = Save(dirty);
                if (failed != null)
                    return failed;
            }
            else if (dirty.Count > 0)
                Reopen();

            note(unsaved.Count == 0
                ? "Scenes flagged as modified had no unsaved changes and were opened again from disk: " + flagged + "."
                : $"Unsaved changes were {(save ? "saved" : "discarded")} in: {string.Join(", ", unsaved)}.");
            return null;
        }

        private static Dictionary<string, object> UntitledError(List<Scene> dirty, string what)
        {
            if (!dirty.Any(s => string.IsNullOrEmpty(s.path)))
                return null;

            return ToolError.Make(ToolErrorCodes.InvalidArgs, $"{what} needs saved scenes, and an untitled scene cannot be saved without a path.",
                "Save it with manage_scene save {path}, or close it, then retry.", false, Listed(dirty.Select(Describe)));
        }

        private static Dictionary<string, object> Save(List<Scene> dirty)
        {
            var listed = Listed(dirty.Select(Describe));
            if (EditorSceneManager.SaveScenes(dirty.ToArray()))
                return null;

            return ToolError.Make(ToolErrorCodes.ToolError, "Saving the modified scenes failed.", null, true, listed);
        }

        private static Dictionary<string, object> Listed(IEnumerable<string> names) =>
            new Dictionary<string, object> { { "dirtyScenes", names.Cast<object>().ToList() } };

        /// <summary>
        /// True when saving the scene would write what its file already holds (line endings aside).
        /// </summary>
        internal static bool MatchesFile(Scene scene)
        {
            if (!scene.isLoaded || string.IsNullOrEmpty(scene.path) || !File.Exists(scene.path))
                return false;

            // In the project's Temp folder: a copy below Assets would be imported.
            var copy = "Temp/UnityMCP/scene-compare-" + Guid.NewGuid().ToString("N") + ".unity";
            try
            {
                Directory.CreateDirectory("Temp/UnityMCP");
                return EditorSceneManager.SaveScene(scene, copy, true) && SameContent(scene.path, copy);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                return false;
            }
            finally
            {
                try
                {
                    // Unity writes a .meta file next to the copy, here too.
                    File.Delete(copy);
                    File.Delete(copy + ".meta");
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    Debug.LogWarning($"[UnityMCP] Could not delete {copy}: {ex.Message}");
                }
            }
        }

        internal static bool SameContent(string a, string b)
        {
            using (var left = new BufferedStream(File.OpenRead(a), 1 << 16))
            using (var right = new BufferedStream(File.OpenRead(b), 1 << 16))
            {
                // Only Unity YAML allows line-ending conversion. A 0x0d byte can
                // be significant anywhere in the binary representation.
                var yaml = true;
                foreach (var c in "%YAML ")
                {
                    var x = left.ReadByte();
                    if (x != right.ReadByte()) return false;
                    if (x < 0) return true;
                    yaml &= x == c;
                }
                while (true)
                {
                    var x = left.ReadByte();
                    var y = right.ReadByte();
                    if (yaml && x == '\r')
                    {
                        x = left.ReadByte();
                        if (x != '\n') return false;
                    }
                    if (yaml && y == '\r')
                    {
                        y = right.ReadByte();
                        if (y != '\n') return false;
                    }
                    if (x != y) return false;
                    if (x < 0) return true;
                }
            }
        }

        /// <summary>
        /// Opens the loaded scenes again from disk, dropping unsaved changes and untitled scenes without a prompt.
        /// </summary>
        private static void Reopen()
        {
            var setup = EditorSceneManager.GetSceneManagerSetup().Where(s => !string.IsNullOrEmpty(s.path)).ToArray();
            if (!setup.Any(s => s.isLoaded))
            {
                EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                return;
            }

            if (!setup.Any(s => s.isActive))
                setup.First(s => s.isLoaded).isActive = true;

            EditorSceneManager.RestoreSceneManagerSetup(setup);
        }

        private static string Describe(Scene scene)
        {
            if (!string.IsNullOrEmpty(scene.path))
                return scene.path;

            return (string.IsNullOrEmpty(scene.name) ? "Untitled" : scene.name) + " (never saved)";
        }
    }
}

#endif
