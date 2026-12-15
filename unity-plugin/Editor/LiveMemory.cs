// LiveMemory — analyze_memory live_memory: what the loaded Unity objects
// cost right now, without the Memory Profiler package. Every object from
// Resources.FindObjectsOfTypeAll is sized with Profiler.GetRuntimeMemorySizeLong,
// grouped by type and split by origin: project assets, package assets,
// scene objects, runtime-created objects, editor internals and built-in
// resources (Classify is the pure, unit-tested heuristic).

#if UNITY_EDITOR

using System;
using System.Collections.Generic;
using System.Linq;

using UnityEditor;
using UnityEditor.SceneManagement;

using UnityEngine;
using UnityEngine.Profiling;

namespace UnityMCP
{
    internal static class LiveMemory
    {
        public const string Assets = "assets";
        public const string Packages = "packages";
        public const string Scene = "scene";
        public const string Runtime = "runtime";
        public const string Editor = "editor";
        public const string Builtin = "builtin";

        public static readonly string[] Categories = { Assets, Packages, Scene, Runtime, Editor, Builtin };

        public static readonly Dictionary<string, string> CategoryHelp = new Dictionary<string, string>
        {
            { Assets, "assets loaded from the project's Assets/ folder" },
            { Packages, "assets loaded from packages (Packages/…)" },
            { Scene, "GameObjects/components of loaded scenes (incl. DontDestroyOnLoad in play mode)" },
            { Runtime, "objects created by code at runtime (new Texture2D/Mesh/Material, Instantiate'd non-scene objects, RenderTextures) — leak candidates" },
            { Editor, "editor internals: editor windows, inspectors, preview scenes, editor resources, DontSaveInEditor objects" },
            { Builtin, "Unity built-in resources (default shaders, fonts, materials)" }
        };

        /// <summary>
        /// Origin of a loaded object (pure). Persistent objects are classified by
        /// their file; non-persistent ones by scene membership, editor type and
        /// hide flags — editor tooling marks its transient objects DontSaveInEditor,
        /// game code rarely does.
        /// </summary>
        public static string Classify(bool persistent, string assetPath, bool inLoadedScene, bool inPreviewScene, HideFlags hideFlags, string typeFullName, bool editorAssembly)
        {
            if (persistent)
            {
                var p = (assetPath ?? "").Replace('\\', '/');
                if (p.StartsWith("Assets/", StringComparison.OrdinalIgnoreCase)) return Assets;
                if (p.StartsWith("Packages/", StringComparison.OrdinalIgnoreCase)) return Packages;
                if (p.IndexOf("unity default resources", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    p.IndexOf("unity_builtin_extra", StringComparison.OrdinalIgnoreCase) >= 0) return Builtin;
                return Editor;
            }
            if (inPreviewScene) return Editor;
            if (inLoadedScene) return Scene;
            if (editorAssembly || (typeFullName ?? "").StartsWith("UnityEditor", StringComparison.Ordinal)) return Editor;
            if ((hideFlags & HideFlags.DontSaveInEditor) != 0) return Editor;
            return Runtime;
        }

        private const string NullGlobalId = "GlobalObjectId_V1-0-00000000000000000000000000000000-0-0";

        /// <summary>ObjectRefResolver.Describe without the all-zero globalId it yields for non-scene runtime objects (it resolves to nothing).</summary>
        internal static Dictionary<string, object> Handle(UnityEngine.Object obj)
        {
            var d = ObjectRefResolver.Describe(obj);
            if (d != null && d.TryGetValue("globalId", out var g) && g as string == NullGlobalId) d.Remove("globalId");
            return d;
        }

        private static bool IsEditorAssembly(Type t, Dictionary<System.Reflection.Assembly, bool> cache)
        {
            var asm = t.Assembly;
            if (cache.TryGetValue(asm, out var v)) return v;
            var name = asm.GetName().Name ?? "";
            v = name.StartsWith("UnityEditor", StringComparison.Ordinal) || name.EndsWith(".Editor", StringComparison.Ordinal) ||
                name.EndsWith("-Editor", StringComparison.Ordinal) || name.IndexOf(".Editor.", StringComparison.Ordinal) >= 0 || name == "UnityMCP";
            cache[asm] = v;
            return v;
        }

        private sealed class Agg
        {
            public string Type;
            public long Count, Bytes;
            public readonly Dictionary<string, long> ByCategory = new Dictionary<string, long>();
        }

        public static Dictionary<string, object> Collect(string typeFilter, string category, int limit)
        {
            var objects = Resources.FindObjectsOfTypeAll<UnityEngine.Object>();
            var asmCache = new Dictionary<System.Reflection.Assembly, bool>();
            var catBytes = Categories.ToDictionary(c => c, c => 0L);
            var catCount = Categories.ToDictionary(c => c, c => 0L);
            var types = new Dictionary<string, Agg>(StringComparer.Ordinal);
            var rows = new List<(UnityEngine.Object obj, string cat, long bytes)>();
            long total = 0, matched = 0, matchedBytes = 0;

            foreach (var obj in objects)
            {
                if (obj == null) continue;
                var t = obj.GetType();
                var bytes = Profiler.GetRuntimeMemorySizeLong(obj);
                var persistent = EditorUtility.IsPersistent(obj);
                var go = obj as GameObject ?? (obj as Component)?.gameObject;
                bool inScene = false, inPreview = false;
                if (!persistent && go != null)
                {
                    var scene = go.scene;
                    if (scene.IsValid())
                    {
                        inPreview = EditorSceneManager.IsPreviewScene(scene);
                        inScene = !inPreview;
                    }
                }
                var cat = Classify(persistent, persistent ? AssetDatabase.GetAssetPath(obj) : null, inScene, inPreview, obj.hideFlags, t.FullName, IsEditorAssembly(t, asmCache));
                total += bytes;
                catBytes[cat] += bytes;
                catCount[cat]++;

                if (!string.IsNullOrEmpty(category) && cat != category) continue;
                if (!string.IsNullOrEmpty(typeFilter) && t.FullName.IndexOf(typeFilter, StringComparison.OrdinalIgnoreCase) < 0) continue;
                matched++;
                matchedBytes += bytes;
                if (!types.TryGetValue(t.Name, out var agg)) types[t.Name] = agg = new Agg { Type = t.Name };
                agg.Count++;
                agg.Bytes += bytes;
                agg.ByCategory[cat] = (agg.ByCategory.TryGetValue(cat, out var b) ? b : 0) + bytes;
                rows.Add((obj, cat, bytes));
            }

            var d = new Dictionary<string, object>
            {
                { "objects", objects.Length },
                { "bytes", total },
                { "mb", MemorySnapshotAnalysis.MB(total) },
                { "categories", Categories.Select(c => (object)new Dictionary<string, object>
                    {
                        { "category", c },
                        { "objects", catCount[c] },
                        { "bytes", catBytes[c] },
                        { "mb", MemorySnapshotAnalysis.MB(catBytes[c]) },
                        { "pct", total > 0 ? ProfilerStats.Round(100.0 * catBytes[c] / total, 1) : 0 },
                        { "what", CategoryHelp[c] }
                    }).ToList()
                }
            };
            if (!string.IsNullOrEmpty(typeFilter) || !string.IsNullOrEmpty(category))
            {
                d["filter"] = new Dictionary<string, object> { { "type", typeFilter ?? "" }, { "category", category ?? "" } };
                d["matchedObjects"] = matched;
                d["matchedBytes"] = matchedBytes;
                d["matchedMB"] = MemorySnapshotAnalysis.MB(matchedBytes);
            }
            var orderedTypes = types.Values.OrderByDescending(a => a.Bytes).ThenBy(a => a.Type, StringComparer.Ordinal).ToList();
            d["types"] = orderedTypes.Take(limit).Select(a => (object)new Dictionary<string, object>
            {
                { "type", a.Type },
                { "count", a.Count },
                { "bytes", a.Bytes },
                { "mb", MemorySnapshotAnalysis.MB(a.Bytes) },
                { "byCategoryMB", a.ByCategory.OrderByDescending(kv => kv.Value).ToDictionary(kv => kv.Key, kv => (object)MemorySnapshotAnalysis.MB(kv.Value)) }
            }).ToList();
            d["typeCount"] = orderedTypes.Count;
            d["topObjects"] = rows.OrderByDescending(r => r.bytes).Take(limit).Select(r =>
            {
                var row = new Dictionary<string, object>
                {
                    { "category", r.cat },
                    { "bytes", r.bytes },
                    { "mb", MemorySnapshotAnalysis.MB(r.bytes) },
                    { "object", Handle(r.obj) }
                };
                return (object)row;
            }).ToList();
            d["process"] = new Dictionary<string, object>
            {
                { "totalAllocatedMB", MemorySnapshotAnalysis.MB(Profiler.GetTotalAllocatedMemoryLong()) },
                { "totalReservedMB", MemorySnapshotAnalysis.MB(Profiler.GetTotalReservedMemoryLong()) },
                { "monoUsedMB", MemorySnapshotAnalysis.MB(Profiler.GetMonoUsedSizeLong()) },
                { "graphicsDriverMB", MemorySnapshotAnalysis.MB(Profiler.GetAllocatedMemoryForGraphicsDriver()) }
            };
            d["isPlaying"] = EditorApplication.isPlaying;
            d["note"] = "Sizes are Profiler.GetRuntimeMemorySizeLong (native object memory; in the editor textures/meshes also count their CPU-side copies and editor-only data, so they read larger than in a player). Managed heap objects are not included — use manage_profiler memory_snapshot + analyze_memory for that.";
            return d;
        }
    }
}

#endif
