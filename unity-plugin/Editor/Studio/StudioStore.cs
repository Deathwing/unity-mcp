using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using Map = System.Collections.Generic.Dictionary<string, object>;

namespace UnityMCP
{
    // The receipt and its transition log commit together. There is only one writer
    // (the Editor main thread) and the project lock excludes a second Editor.
    internal static class StudioStore
    {
        internal const int Limit = 64;
        internal static string FileName = "review";
        internal static string Location => Path.GetFullPath("Library/UnityMCP/Studio/" + FileName + ".receipt");

        [Serializable]
        internal class Entry
        {
            public string cursor, utc, action, reviewId, state, alternative;
            public string title, origin, actor, target;
            public int revision;
            public bool hasScope;
            public int transforms, sourceFiles, locks;
        }

        [Serializable]
        private class Snapshot
        {
            public int format = 1;
            public StudioReview review;
            public List<Entry> events = new List<Entry>();
            public bool truncated;
        }

        private static string Digest(string json)
        {
            using var sha = SHA256.Create();
            return Convert.ToBase64String(sha.ComputeHash(Encoding.UTF8.GetBytes(json)));
        }

        private static Snapshot Read() => Read(out _);

        private static Snapshot Read(out string original)
        {
            original = null;
            string path = Location;
            if (!File.Exists(path))
            {
                // Allow finishing a review prepared by the previous package before reload.
                var legacy = SessionState.GetString("UnityMCP.StudioReview.1", "");
                return new Snapshot { review = string.IsNullOrEmpty(legacy) ? null : JsonUtility.FromJson<StudioReview>(legacy) };
            }
            if (new FileInfo(path).Length > 8388608) throw new IOException("Oversized Studio receipt: " + path);
            string content = File.ReadAllText(path);
            original = content;
            int split = content.IndexOf('\n');
            if (split != 44 || content.Substring(0, split) != Digest(content.Substring(split + 1)))
                throw new IOException("Damaged Studio receipt. Recover the file before continuing: " + path);
            var snapshot = JsonUtility.FromJson<Snapshot>(content.Substring(split + 1));
            if (snapshot?.format != 1 || snapshot.events == null || snapshot.events.Count == 0)
                throw new IOException("Unsupported Studio receipt: " + path);
            if (snapshot.events.Last().state == "closed") snapshot.review = null;
            else if (snapshot.review?.reviewId != snapshot.events.Last().reviewId)
                throw new IOException("Inconsistent Studio receipt: " + path);
            return snapshot;
        }

        internal static StudioReview Current => Load(out _);

        internal static StudioReview Load(out List<Entry> events)
        {
            var snapshot = Read();
            events = snapshot.events;
            return snapshot.review;
        }

        internal static Map History(string cursor, string reviewId = "", string actor = "", string title = "")
        {
            var snapshot = Read();
            var events = snapshot.events;
            int found = events.FindIndex(e => e.cursor == cursor);
            // Advance over the entire interval, even if none of its rows matched.
            var matches = events.Skip(found + 1).Where(e =>
                (string.IsNullOrEmpty(reviewId) || e.reviewId == reviewId) &&
                (string.IsNullOrEmpty(actor) || e.actor == actor) &&
                (string.IsNullOrEmpty(title) || e.title == title)).ToArray();
            return new Map {
                ["scope"] = "Studio transitions only. Manual changes and Undo are not tracked.",
                ["author"] = "unknown", ["truncated"] = snapshot.truncated,
                ["attribution"] = "Actor labels are self-reported. Origin identifies the action path only.",
                ["scanned"] = events.Count - found - 1,
                ["actionCounts"] = matches.GroupBy(e => e.action).ToDictionary(g => g.Key, g => g.Count()),
                ["cursorExpired"] = !string.IsNullOrEmpty(cursor) && found < 0,
                ["cursor"] = events.LastOrDefault()?.cursor ?? "",
                ["events"] = matches.Select(e => MiniJSON.Deserialize(JsonUtility.ToJson(e))).ToArray()
            };
        }

        // Windows file watchers can temporarily prevent replacement. Retry only
        // the rename, never the user's scene or source operations. A changed
        // destination, missing temporary file or persistent lock stops the save.
        internal static void Publish(string temp, string path, string original, Action<string, string, string> replace = null)
        {
            if (original == null) { File.Move(temp, path); return; }
            replace ??= File.Replace;
            for (int attempt = 0; ; attempt++)
            {
                if (new FileInfo(path).Length > 8388608 || File.ReadAllText(path) != original)
                    throw new IOException("Studio receipt changed before publication. Inspect it again.");
                try { replace(temp, path, null); return; }
                catch (IOException) when (attempt < 4 && File.Exists(temp) && File.Exists(path))
                {
                    System.Threading.Thread.Sleep(10 << attempt);
                }
            }
        }

        internal static void Save(StudioReview review, string action)
        {
            var snapshot = Read(out var original);
            var current = snapshot.review;
            bool same = current?.reviewId == review.reviewId;
            if (same ? review.revision != current.revision :
                review.revision != 0 || current != null && current.state != "reverted" && current.state != "rejected" && current.state != "closed")
                throw new InvalidOperationException("Stale Studio receipt. Inspect the active review again.");

            int revision = review.revision;
            string path = Location;
            string temp = path + "." + Guid.NewGuid().ToString("N");
            try
            {
                review.revision++;
                snapshot.review = review.state == "closed" ? null : review;
                snapshot.events.Add(new Entry {
                    cursor = Guid.NewGuid().ToString("N"), utc = DateTime.UtcNow.ToString("O"), action = action,
                    reviewId = review.reviewId, revision = review.revision, state = review.state, alternative = review.Choice.name,
                    title = review.title, actor = review.actor, origin = review.origin, target = review.eventTarget,
                    hasScope = true, transforms = review.Choice.moves.Length, sourceFiles = review.Choice.sources.Length,
                    locks = review.locks.Count
                });
                if (snapshot.events.Count > Limit)
                {
                    snapshot.events.RemoveAt(0);
                    snapshot.truncated = true;
                }
                string json = JsonUtility.ToJson(snapshot);
                byte[] bytes = Encoding.UTF8.GetBytes(Digest(json) + "\n" + json);
                if (bytes.Length > 8388608) throw new IOException("Studio receipt exceeds 8 MiB.");
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    stream.Write(bytes, 0, bytes.Length);
                    stream.Flush(true);
                }
                Publish(temp, path, original);
            }
            catch
            {
                review.revision = revision;
                if (File.Exists(temp)) File.Delete(temp);
                throw;
            }
        }

        // Only advance the file guard for an observed save of the same scene.
        // An external replacement, Save As, or interrupted save stays a conflict.
        private static readonly Dictionary<Scene, StudioReview> Saving = new Dictionary<Scene, StudioReview>();

        [InitializeOnLoadMethod]
        private static void Listen()
        {
            EditorSceneManager.sceneSaving += BeforeSave;
            EditorSceneManager.sceneSaved += AfterSave;
        }

        private static void BeforeSave(Scene scene, string path)
        {
            Saving.Remove(scene);
            if (path != scene.path || string.IsNullOrEmpty(path)) return;
            try
            {
                var review = Current;
                if (review?.state != "accepted") return;
                var move = review.Choice.moves.FirstOrDefault(m => m.scene == path);
                if (move != null && move.sceneHash == StudioReview.DiskHash(path, new Dictionary<string, string>()))
                    Saving[scene] = review;
            }
            catch (Exception ex) { Debug.LogWarning("Studio could not verify scene before save: " + ex.Message); }
        }

        private static void AfterSave(Scene scene)
        {
            if (!Saving.TryGetValue(scene, out var review)) return;
            Saving.Remove(scene);
            try
            {
                string hash = StudioReview.DiskHash(scene.path, new Dictionary<string, string>());
                foreach (var move in review.Choice.moves.Where(m => m.scene == scene.path)) move.sceneHash = hash;
                review.origin = "sceneSave";
                review.eventTarget = scene.path;
                review.Store("sceneSaved");
                StudioWindow.Refresh();
            }
            catch (Exception ex) { Debug.LogWarning("Studio could not record scene save: " + ex.Message); }
        }
    }
}
