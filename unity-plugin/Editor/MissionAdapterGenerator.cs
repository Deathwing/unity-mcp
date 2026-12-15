using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEngine;
using UnityMCP.Runtime;

namespace UnityMCP
{
    public sealed class MissionAdapterGenerator : EditorWindow
    {
        const string TemplateGuid = "936d26c2794b4daf8ab39222ff37c5f6";
        static readonly Regex Prefix = new Regex(@"\A[a-z][a-z0-9_]{0,31}\z", RegexOptions.CultureInvariant);
        string prefix = "mygame";
        string message;

        [MenuItem("Tools/Unity MCP/Missions/Create Player Adapter")]
        static void Open() => GetWindow<MissionAdapterGenerator>("Mission adapter");

        void OnGUI()
        {
            prefix = EditorGUILayout.TextField("Command prefix", prefix);
            EditorGUILayout.HelpBox("Create a project-owned adapter script, then attach it alongside a MissionRunner and select its allowed actions.", MessageType.Info);
            if (GUILayout.Button("Create adapter script"))
            {
                try { message = Generate(prefix); }
                catch (Exception ex) { message = ex.Message; }
            }
            if (!string.IsNullOrEmpty(message)) EditorGUILayout.HelpBox(message, MessageType.None);
        }

        /// <summary>Create one new project script under Assets/UnityMCPMissionAdapters.</summary>
        public static string Generate(string prefix)
        {
            string source = Render(prefix);
            var commands = new[] { prefix + "_inspect", prefix + "_step", prefix + "_restart" };
            foreach (var method in TypeCache.GetMethodsWithAttribute<MCPPlayerCommandAttribute>())
                if (commands.Contains(method.GetCustomAttribute<MCPPlayerCommandAttribute>().Name, StringComparer.OrdinalIgnoreCase))
                    throw new InvalidOperationException("A loaded player command already uses this prefix.");
            string typeName = "UnityMCP.Generated.MissionAdapter_" + prefix;
            if (TypeCache.GetTypesDerivedFrom<MonoBehaviour>().Any(t => t.FullName == typeName))
                throw new InvalidOperationException("An adapter component already uses this name.");
            string relative = "Assets/UnityMCPMissionAdapters/MissionAdapter_" + prefix + ".cs";
            WriteNew(Application.dataPath, prefix, source);
            AssetDatabase.ImportAsset(relative);
            return relative;
        }

        internal static string Render(string prefix)
        {
            if (prefix == null || !Prefix.IsMatch(prefix) || prefix == "player")
                throw new ArgumentException("Choose a non-reserved prefix of 1–32 lowercase letters, digits or underscores starting with a letter.");
            var asset = AssetDatabase.LoadAssetAtPath<TextAsset>(AssetDatabase.GUIDToAssetPath(TemplateGuid));
            if (!asset || !asset.text.Contains("__PREFIX__")) throw new FileNotFoundException("Missing mission adapter template.");
            return asset.text.Replace("__PREFIX__", prefix);
        }

        internal static void WriteNew(string assets, string prefix, string source)
        {
            if (prefix == null || !Prefix.IsMatch(prefix) || prefix == "player") throw new ArgumentException("Invalid adapter prefix.");
            string folder = Path.Combine(assets, "UnityMCPMissionAdapters");
            if ((File.GetAttributes(assets) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Choose a project with an ordinary Assets directory.");
            Directory.CreateDirectory(folder);
            if ((File.GetAttributes(folder) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("The adapter folder must be an ordinary project directory.");
            string destination = Path.Combine(folder, "MissionAdapter_" + prefix + ".cs");
            if (File.Exists(destination + ".meta")) throw new IOException("The adapter's project metadata already exists.");
            string temporary = Path.Combine(folder, "." + Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                using (var writer = new StreamWriter(stream, new UTF8Encoding(false))) writer.Write(source);
                File.Move(temporary, destination);
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }
    }
}
