using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEngine;

namespace UnityMCP
{
    internal sealed class StudioWindow : EditorWindow
    {
        private Vector2 scroll;
        private string error;
        internal string LastError => error;
        private PreviewRenderUtility preview;
        private StudioReview review;
        private Dictionary<string, object>[] checks;
        private List<StudioStore.Entry> history;
        private bool showHistory;
        private Vector2 historyScroll;
        private string search = "";

        [MenuItem("Window/Unity MCP/Studio")]
        internal static void ShowStudio() => GetWindow<StudioWindow>("Unity MCP Studio");

        internal static void Refresh()
        {
            foreach (var window in Resources.FindObjectsOfTypeAll<StudioWindow>()) window.Reload();
        }

        private void OnEnable() { Reload(); }
        private void OnDisable() { preview?.Cleanup(); preview = null; }
        private void OnHierarchyChange() => Repaint();
        private void Reload()
        {
            checks = null;
            try { review = StudioStore.Load(out history); error = null; }
            catch (Exception ex) { review = null; history = null; error = ex.Message; }
            Repaint();
        }

        private void OnGUI()
        {
            if (history != null && history.Count > 0)
            {
                showHistory = GUILayout.Toolbar(showHistory ? 1 : 0, new[] { "Review", "History (" + history.Count + ")" }) == 1;
                if (showHistory) { DrawHistory(); return; }
            }
            if (review == null || review.state == "closed")
            {
                EditorGUILayout.HelpBox(error ?? "Prepare alternatives with studio_review to compare changes here.",
                    error == null ? MessageType.Info : MessageType.Warning);
                return;
            }
            scroll = EditorGUILayout.BeginScrollView(scroll);
            try
            {
                if (!string.IsNullOrEmpty(review.title)) EditorGUILayout.LabelField(review.title, EditorStyles.boldLabel);
                EditorGUILayout.LabelField("Review " + review.reviewId.Substring(0, 8) + " · r" + review.revision, review.state);
                if (review.Interrupted)
                    EditorGUILayout.HelpBox("Interrupted operation. Inspect current values and reconcile all targets manually before closing.", MessageType.Warning);
                if (GUILayout.Button("Check current values"))
                    checks = review.Checks(review.state == "accepted" || review.state == "reverting").ToArray();
                using (new EditorGUI.DisabledScope(review.state != "pending"))
                {
                    int selected = EditorGUILayout.Popup("Alternative", review.selected, review.alternatives.Select(o => o.name).ToArray());
                    if (selected != review.selected) Command("select", "alternative", review.alternatives[selected].name);
                }
                var choice = review.Choice;
                EditorGUILayout.LabelField("Edit scope", choice.moves.Length + " transforms, " + choice.sources.Length + " source files");
                if (choice.moves.Length > 0)
                {
                    float distance = choice.CombinedMovement;
                    EditorGUILayout.LabelField("Combined movement", distance.ToString("G5") + " world units");
                    DrawPreview();
                }
                foreach (var move in choice.moves)
                {
                    EditorGUILayout.BeginVertical(EditorStyles.helpBox);
                    if (GUILayout.Button(move.hierarchy, EditorStyles.linkLabel))
                    {
                        SelectObject(move.globalId);
                    }
                    EditorGUILayout.LabelField(move.scene);
                    if (!string.IsNullOrEmpty(move.prefab)) EditorGUILayout.LabelField("Prefab instance", move.prefab);
                    EditorGUILayout.LabelField("Local position", move.before.ToString("G6") + " → " + move.after.ToString("G6"));
                    LastCheck(move.globalId);
                    Lock(move.globalId);
                    EditorGUILayout.EndVertical();
                }
                foreach (var source in choice.sources)
                {
                    EditorGUILayout.BeginVertical(EditorStyles.helpBox);
                    if (GUILayout.Button(source.path, EditorStyles.linkLabel)) Selection.activeObject = AssetDatabase.LoadAssetAtPath<MonoScript>(source.path);
                    SourceDiff(source);
                    LastCheck(source.path);
                    Lock(source.path);
                    EditorGUILayout.EndVertical();
                }
                if (review.state == "pending")
                {
                    if (GUILayout.Button("Accept selected group")) Command("accept");
                    if (GUILayout.Button("Reject review")) Command("reject");
                }
                if (review.state == "accepted" && GUILayout.Button("Revert accepted group")) Command("revert");
                if (review.state != "pending" && GUILayout.Button("Close review"))
                {
                    if ((review.state != "accepted" && !review.Interrupted) || EditorUtility.DisplayDialog("Close Studio review?", "Closing discards the receipt used to recover or revert this group.", "Close", "Keep review")) Command("close");
                }
                if (!string.IsNullOrEmpty(error)) EditorGUILayout.HelpBox(error, MessageType.Warning);
            }
            finally { EditorGUILayout.EndScrollView(); }
        }

        private void DrawHistory()
        {
            EditorGUILayout.HelpBox("Last " + StudioStore.Limit + " Studio transitions only. Actor labels are self-reported. Manual edits and Undo are not recorded.", MessageType.Info);
            search = EditorGUILayout.TextField("Search history", search);
            var matches = history.AsEnumerable().Reverse().Where(e => Matches(e, search)).ToArray();
            using (new EditorGUI.DisabledScope(matches.Length == 0))
                if (GUILayout.Button("Copy " + matches.Length + " matching entries as JSON"))
                    EditorGUIUtility.systemCopyBuffer = "[" + string.Join(",", matches.Select(e => JsonUtility.ToJson(e))) + "]";
            historyScroll = EditorGUILayout.BeginScrollView(historyScroll);
            foreach (var e in matches)
            {
                EditorGUILayout.BeginVertical(EditorStyles.helpBox);
                EditorGUILayout.LabelField(e.action + " → " + e.state + " · r" + e.revision, EditorStyles.boldLabel);
                GUILayout.Label(e.utc + " · " + (string.IsNullOrEmpty(e.origin) ? "unknown" : e.origin) +
                    (string.IsNullOrEmpty(e.actor) ? "" : " · actor: " + e.actor), EditorStyles.wordWrappedLabel);
                GUILayout.Label((string.IsNullOrEmpty(e.title) ? "" : e.title + " / ") + e.alternative + " · " + e.reviewId,
                    EditorStyles.wordWrappedLabel);
                if (!string.IsNullOrEmpty(e.target)) GUILayout.Label(e.target, EditorStyles.wordWrappedLabel);
                if (e.hasScope)
                    GUILayout.Label(e.transforms + " transforms, " + e.sourceFiles + " source files, " + e.locks + " locks");
                EditorGUILayout.EndVertical();
            }
            EditorGUILayout.EndScrollView();
        }

        internal static bool Matches(StudioStore.Entry entry, string query) =>
            string.IsNullOrEmpty(query) || new[] { entry.utc, entry.action, entry.state, entry.title, entry.alternative,
                entry.reviewId, entry.actor, entry.origin, entry.target }.Any(s => s?.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0);

        private void LastCheck(string target)
        {
            var check = checks?.FirstOrDefault(c => (string)c["target"] == target);
            if (check == null) return;
            if (check["current"] is float[] xyz)
                EditorGUILayout.LabelField("Last checked", new Vector3(xyz[0], xyz[1], xyz[2]).ToString("G6"));
            else if (check["current"] is string digest)
                EditorGUILayout.LabelField("Last SHA-256", digest);
            string conflict = (string)check["conflict"];
            if (!string.IsNullOrEmpty(conflict)) EditorGUILayout.HelpBox(conflict, MessageType.Warning);
        }

        private static void SourceDiff(StudioSource source)
        {
            string[] oldLines = source.before.Split('\n'), newLines = source.after.Split('\n');
            int first = 0, endOld = oldLines.Length, endNew = newLines.Length;
            while (first < endOld && first < endNew && oldLines[first] == newLines[first]) first++;
            while (endOld > first && endNew > first && oldLines[endOld - 1] == newLines[endNew - 1]) { endOld--; endNew--; }
            EditorGUILayout.LabelField("Line " + (first + 1), (endOld - first) + " removed, " + (endNew - first) + " added");
            for (int i = first; i < endOld; i++) GUILayout.Label("− " + oldLines[i], EditorStyles.wordWrappedLabel);
            for (int i = first; i < endNew; i++) GUILayout.Label("+ " + newLines[i], EditorStyles.wordWrappedLabel);
        }

        private void Lock(string id)
        {
            using (new EditorGUI.DisabledScope(review.state != "pending"))
            {
                bool was = review.locks.Contains(id);
                bool next = EditorGUILayout.ToggleLeft("Lock target", was);
                if (was != next) Command(next ? "lock" : "unlock", "target", id);
            }
        }

        internal bool SelectObject(string globalId)
        {
            try
            {
                Selection.activeGameObject = StudioReview.Resolve(globalId);
                return true;
            }
            catch (Exception ex) { error = ex.Message; return false; }
        }

        internal bool Command(string action, string key = null, string value = null)
        {
            var args = new Dictionary<string, object> { { "action", action }, { "reviewId", review.reviewId },
                { "expectedRevision", review.revision }, { "confirm", true } };
            if (key != null) args[key] = value;
            var result = StudioTools.FromWindow(args) as Dictionary<string, object>;
            if (result == null || !result.ContainsKey("reviewId"))
            {
                error = result != null && result.TryGetValue("error", out var message) ? message as string : "Missing Studio receipt.";
                return false;
            }
            return true;
        }

        private void DrawPreview()
        {
            EditorGUILayout.LabelField("Fixed camera · static meshes of reviewed roots", EditorStyles.boldLabel);
            Rect rect = GUILayoutUtility.GetRect(120, 230, GUILayout.ExpandWidth(true));
            if (Event.current.type != EventType.Repaint || rect.width < 2 || rect.height < 2) return;
            try
            {
                var meshes = Frame(rect, Pose.Selected);
                preview.BeginPreview(rect, GUIStyle.none);
                Texture texture;
                try { Paint(meshes); }
                finally { texture = preview.EndPreview(); }
                GUI.DrawTexture(rect, texture);
            }
            catch (Exception ex) { GUI.Label(rect, "Preview unavailable: " + ex.Message); }
        }

        internal enum Pose { Selected, Baseline, Live }

        // The film export and window use the same camera, mesh list, framing and render pass.
        internal Texture2D Capture(int width, int height, Pose pose)
        {
            var rect = new Rect(0, 0, width, height);
            var meshes = Frame(rect, pose);
            preview.BeginStaticPreview(rect);
            try { Paint(meshes); }
            catch
            {
                var failed = preview.EndStaticPreview();
                if (failed) DestroyImmediate(failed);
                throw;
            }
            return preview.EndStaticPreview();
        }

        private List<Tuple<Mesh, Material[], Matrix4x4>> Frame(Rect rect, Pose pose)
        {
            if (preview == null) preview = new PreviewRenderUtility();
            var meshes = new List<Tuple<Mesh, Material[], Matrix4x4>>();
            var bounds = new Bounds();
            bool hasBounds = false;
            foreach (var group in review.alternatives.SelectMany(o => o.moves).GroupBy(m => m.globalId))
            {
                var first = group.First();
                var root = StudioReview.Resolve(first.globalId);
                var selected = review.Choice.moves.FirstOrDefault(m => m.globalId == first.globalId);
                Vector3 origin = root.transform.position;
                Vector3 target = pose == Pose.Live ? origin : pose == Pose.Baseline || selected == null ? first.worldBefore : selected.worldAfter;
                foreach (var filter in root.GetComponentsInChildren<MeshFilter>(true))
                {
                    var renderer = filter.GetComponent<MeshRenderer>();
                    if (!renderer || !filter.sharedMesh || !renderer.enabled || !renderer.gameObject.activeInHierarchy) continue;
                    if (meshes.Count >= 512) throw new InvalidOperationException("Preview exceeds 512 mesh instances.");
                    meshes.Add(Tuple.Create(filter.sharedMesh, renderer.sharedMaterials,
                        Matrix4x4.Translate(target - origin) * filter.transform.localToWorldMatrix));
                    foreach (var point in group.Select(m => m.worldAfter).Append(first.worldBefore))
                    {
                        var shifted = renderer.bounds;
                        shifted.center += point - origin;
                        if (!hasBounds) { bounds = shifted; hasBounds = true; }
                        else bounds.Encapsulate(shifted);
                    }
                }
            }
            if (!hasBounds) throw new InvalidOperationException("No active static meshes on these roots.");
            float radius = Mathf.Max(bounds.extents.magnitude, 0.1f);
            var cam = preview.camera;
            cam.clearFlags = CameraClearFlags.SolidColor;
            cam.backgroundColor = new Color(.07f, .14f, .18f);
            cam.orthographic = true;
            cam.orthographicSize = radius * 1.12f * Mathf.Max(1f, rect.height / rect.width);
            cam.transform.rotation = Quaternion.Euler(30, -35, 0);
            cam.transform.position = bounds.center - cam.transform.forward * radius * 3;
            cam.nearClipPlane = radius * 0.01f;
            cam.farClipPlane = radius * 6;
            preview.lights[0].intensity = 1.3f;
            preview.lights[0].transform.rotation = Quaternion.Euler(40, -40, 0);
            return meshes;
        }

        private void Paint(List<Tuple<Mesh, Material[], Matrix4x4>> meshes)
        {
            foreach (var entry in meshes)
                for (int i = 0; i < Mathf.Min(entry.Item1.subMeshCount, entry.Item2.Length); i++)
                    if (entry.Item2[i]) preview.DrawMesh(entry.Item1, entry.Item3, entry.Item2[i], i);
            preview.Render(true);
        }
    }
}
