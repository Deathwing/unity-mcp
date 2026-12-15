// StatusFileStore — small JSON status files under <project>/Temp/UnityMCP/
// for the async trigger→status pattern (tests, builds, platform switches,
// detached jobs). Written atomically from any thread; readable from a
// request thread while the main thread is blocked; survive the domain reload
// a build or play-mode test run causes; wiped with Temp/ at editor launch,
// which is exactly the session scope wanted.

#if UNITY_EDITOR

using System;
using System.Collections.Generic;
using System.IO;

using UnityEditor;

namespace UnityMCP
{
    [InitializeOnLoad]
    internal static class StatusFileStore
    {
        private static readonly object s_Lock = new object();
        private static string s_Dir;

        static StatusFileStore()
        {
            // Application.dataPath is main-thread only — capture once here.
            try
            {
                var projectRoot = Path.GetDirectoryName(UnityEngine.Application.dataPath);
                s_Dir = Path.Combine(projectRoot ?? ".", "Temp", "UnityMCP");
            }
            catch { s_Dir = Path.Combine(".", "Temp", "UnityMCP"); }
        }

        /// <summary>Directory the files live in (tests may point it elsewhere).</summary>
        public static string Directory
        {
            get { lock (s_Lock) return s_Dir; }
            internal set { lock (s_Lock) s_Dir = value; }
        }

        public static string PathFor(string name) => Path.Combine(Directory, SafeName(name) + ".json");

        /// <summary>Atomically replace the file with <paramref name="data"/> (any thread). Never throws.</summary>
        public static bool Write(string name, Dictionary<string, object> data)
        {
            try
            {
                var path = PathFor(name);
                var json = MiniJSON.Serialize(data ?? new Dictionary<string, object>());
                lock (s_Lock)
                {
                    System.IO.Directory.CreateDirectory(Path.GetDirectoryName(path));
                    var tmp = path + ".tmp";
                    File.WriteAllText(tmp, json);
                    BeforeSwapForTests?.Invoke();
                    Swap(tmp, path);
                }
                return true;
            }
            catch { return false; }
        }

        /// <summary>Tests: runs between the temp write and the swap (throw to simulate a crash there).</summary>
        internal static Action BeforeSwapForTests;

        // File.Replace swaps in one step, so a crash or a thread abort during a
        // domain unload never leaves the name missing (a lost detached-job file
        // means JOB_NOT_FOUND and no resume). Delete+Move only when Replace is
        // unavailable; File.Move's overwrite overload is not in Unity's profiles.
        private static void Swap(string tmp, string path)
        {
            if (File.Exists(path))
            {
                try { File.Replace(tmp, path, null); return; }
                catch (PlatformNotSupportedException) { }
                catch (IOException) { }
                if (File.Exists(path)) File.Delete(path);
            }
            File.Move(tmp, path);
        }

        /// <summary>Merge <paramref name="fields"/> into the existing file (or create it).</summary>
        public static bool Update(string name, Dictionary<string, object> fields)
        {
            lock (s_Lock)
            {
                var current = Read(name) ?? new Dictionary<string, object>();
                foreach (var kv in fields) current[kv.Key] = kv.Value;
                return Write(name, current);
            }
        }

        /// <summary>The parsed file, or null when absent/malformed (any thread).</summary>
        public static Dictionary<string, object> Read(string name)
        {
            try
            {
                var path = PathFor(name);
                string json;
                lock (s_Lock)
                {
                    if (!File.Exists(path)) return null;
                    json = File.ReadAllText(path);
                }
                return MiniJSON.Deserialize(json) as Dictionary<string, object>;
            }
            catch { return null; }
        }

        public static bool Delete(string name)
        {
            try
            {
                lock (s_Lock)
                {
                    var path = PathFor(name);
                    if (!File.Exists(path)) return false;
                    File.Delete(path);
                    return true;
                }
            }
            catch { return false; }
        }

        /// <summary>Parsed files whose name starts with <paramref name="prefix"/> (any thread; unreadable files are skipped).</summary>
        public static List<Dictionary<string, object>> ReadAll(string prefix)
        {
            var found = new List<Dictionary<string, object>>();
            try
            {
                string[] paths;
                lock (s_Lock)
                {
                    if (!System.IO.Directory.Exists(Directory)) return found;
                    paths = System.IO.Directory.GetFiles(Directory, SafeName(prefix) + "*.json");
                }
                foreach (var path in paths)
                {
                    var data = Read(Path.GetFileNameWithoutExtension(path));
                    if (data != null) found.Add(data);
                }
            }
            catch { /* best effort */ }
            return found;
        }

        private static string SafeName(string name)
        {
            var chars = (name ?? "status").ToCharArray();
            for (var i = 0; i < chars.Length; i++)
                if (Array.IndexOf(Path.GetInvalidFileNameChars(), chars[i]) >= 0 || chars[i] == '/' || chars[i] == '\\')
                    chars[i] = '_';
            return new string(chars);
        }
    }
}

#endif
