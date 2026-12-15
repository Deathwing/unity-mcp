#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;
using Map = System.Collections.Generic.Dictionary<string, object>;
using A = UnityMCP.GraphAuthoringApi;
#if UNITY_6000_6_OR_NEWER
using Unity.PlayMode.Editor;
using Manager = Unity.PlayMode.Editor.PlayModeScenarioManager;
#endif

namespace UnityMCP
{
    internal static class MultiplayerTools
    {
        [MCPTool("multiplayer_playmode", Tags = new[] { "testing", "multiplayer" }, StrictParameters = true,
            Description = "Discover this Editor and control native Multiplayer Play Mode scenarios. Preview the exact Host and clients before creating or launching.",
            Details = "status returns Editor identity, tags, scene and scenario lifecycle. list and inspect read native scenarios. Unity 6.6+ create writes a new .asset in an existing Assets folder with Host and zero to three Clients. start activates an inspected scenario and can launch additional Editors. Preview create/start first, then repeat with confirm and expectedPlanHash. stop affects only the session started here. Once idle, restore returns to the previous selection. A role is not a network connection. See docs/multiplayer.md.")]
        [MCPParam("action", Required = true, EnumValues = new[] { "status", "list", "inspect", "create", "start", "stop", "restore", "invoke" })]
        [MCPParam("pid", Type = "integer", Description = "Editor process from status.")]
        [MCPParam("session", Description = "Current Play Mode session from status.")]
        [MCPParam("tag", Description = "Optional exact tag check on invoke.")]
        [MCPParam("command", Description = "A [multiplayer] command advertised by status.")]
        [MCPParam("args", Type = "object", Description = "Project command input.")]
        [MCPParam("path", Description = "Canonical Assets/... .asset for create, inspect or start.")]
        [MCPParam("clients", Type = "integer", Description = "Virtual clients on create, 0 to 3. Default 1.")]
        [MCPParam("confirm", Type = "boolean", Description = "Approve the preview, or confirm stop or restore.")]
        [MCPParam("expectedPlanHash", Description = "Exact create/start preview hash.")]
        [MCPParam("dryRun", Type = "boolean", Description = "Never mutate.")]
        internal static object Run(Map args)
        {
            try
            {
                string action = A.Str(args, "action");
                if (action == "status") return Status();
                if (action == "invoke") return Invoke(args);
#if UNITY_6000_6_OR_NEWER
                if (action == "list")
                {
                    var all = AssetDatabase.FindAssets("t:OrchestratedScenario", new[] {"Assets"});
                    return new Map { ["paths"] = all.Select(AssetDatabase.GUIDToAssetPath)
                        .OrderBy(x => x, StringComparer.Ordinal).Take(128).ToArray(), ["total"] = all.Length };
                }
                bool commit = ToolRegistry.GetBool(args, "confirm") && !ToolRegistry.GetBool(args, "dryRun");
                if (action == "stop" || action == "restore") return Finish(action == "stop", commit);
                A.Require(action == "create" || action == "inspect" || action == "start", "Unknown multiplayer action.");
                string path = A.Str(args, "path");
                A.Require(path.StartsWith("Assets/", StringComparison.Ordinal) && path.EndsWith(".asset", StringComparison.Ordinal) &&
                    path.Length < 240 && !path.Contains("\\") && !path.Contains("//"), "Use a canonical Assets path ending in .asset.");
                A.Require(ProjectPathResolver.TryResolveWriteTarget(path, out var full, out var assetPath, out _, out var why), why);
                A.Require(path == assetPath, "Use a canonical Assets path.");
                if (action == "create")
                {
                    int clients = ToolRegistry.GetInt(args, "clients", 1);
                    A.Require(clients >= 0 && clients <= 3, "Use 0–3 virtual clients.");
                    Vacant(path, full);
                    var plan = Plan(action, path, Preset(clients), "");
                    if (!commit) return plan;
                    Check(args, plan);
                    var created = Build(clients);
                    try
                    {
                        Vacant(path, full);
                        AssetDatabase.CreateAsset(created, path);
                        A.Require(AssetDatabase.GetAssetPath(created) == path, "Unity did not create the asset.");
                        AssetDatabase.SaveAssetIfDirty(created);
                        var saved = AssetDatabase.LoadAssetAtPath<PlayModeScenario>(path);
                        A.Require(saved && Matches(saved, clients), "Unity could not verify the saved scenario.");
                        plan["guid"] = AssetDatabase.AssetPathToGUID(path);
                        plan["applied"] = true;
                        return plan;
                    }
                    catch
                    {
                        if (created && AssetDatabase.GetAssetPath(created) == path) AssetDatabase.DeleteAsset(path);
                        else if (created && !EditorUtility.IsPersistent(created)) UnityEngine.Object.DestroyImmediate(created);
                        throw;
                    }
                }
                var scenario = AssetDatabase.LoadAssetAtPath<PlayModeScenario>(path);
                A.Require(scenario && scenario.GetType().FullName == ScenarioName && AssetDatabase.GetAssetPath(scenario) == path,
                    "Choose a saved Multiplayer Play Mode scenario from list.");
                var rows = Players(scenario);
                string guid = AssetDatabase.AssetPathToGUID(path);
                var result = Plan(action, path, rows, guid + AssetDatabase.GetAssetDependencyHash(path) + A.Hash(EditorJsonUtility.ToJson(scenario)));
                if (action == "inspect") return result;
                A.Require(rows.Count >= 1 && rows.Count <= 4 && Matches(scenario, rows.Count - 1),
                    "Launch supports Host and Client Editor presets only. Use create for a compatible scenario.");
                A.Require(!EditorUtility.IsDirty(scenario), "Save the scenario before launching.");
                A.Require(!HasSelection, "Restore the previous scenario selection first.");
                RequireIdle();
                A.Require(PlayModeInstalled, "Enable com.unity.multiplayer.playmode in Package Manager before launching.");
                A.Require(!UnityEditor.SceneManagement.EditorSceneManager.playModeStartScene,
                    "Clear the Play Mode start scene override before launching the open scenes.");
                var previous = Manager.ActiveScenario;
                A.Require(!previous || previous == scenario || previous.GetType().FullName == "Unity.PlayMode.Editor.DefaultScenario",
                    "Select the default scenario first. Switching from another multiplayer scenario can terminate existing players.");
                A.Require(!UnityEditor.SceneManagement.EditorSceneManager.GetSceneManagerSetup().Any(s => string.IsNullOrEmpty(s.path)) &&
                    !Enumerable.Range(0, UnityEngine.SceneManagement.SceneManager.sceneCount)
                        .Any(i => UnityEngine.SceneManagement.SceneManager.GetSceneAt(i).isDirty), "Save open scenes first.");
                if (!commit) return result;
                Check(args, result);
                string old = previous ? AssetDatabase.GetAssetPath(previous) : "";
                SessionState.SetString(Previous, old == "" ? "" : AssetDatabase.AssetPathToGUID(old));
                SessionState.SetString(Selected, guid);
                try
                {
                    if (scenario != previous) Manager.ActiveScenario = scenario;
                    A.Require(Manager.ActiveScenario == scenario, "Unity refused the selected scenario.");
                    Manager.Start();
                    A.Require(Manager.State == PlayModeScenarioState.Starting || Manager.State == PlayModeScenarioState.Running,
                        "Unity did not start the scenario.");
                    SessionState.SetBool(Launched, true);
                    TrackLaunch();
                    result["applied"] = true;
                    result["state"] = Manager.State.ToString();
                    return result;
                }
                catch
                {
                    if (Idle)
                    {
                        if (Manager.ActiveScenario != previous) Manager.ActiveScenario = previous;
                        Clear();
                    }
                    throw;
                }
#else
                return ToolError.NotSupported("Native scenario management requires Unity 6000.6 or newer. Use status or a development-player scenario.");
#endif
            }
            catch (ArgumentException ex) { return ToolError.InvalidArgs(ex.Message); }
            catch (Exception ex) { return ToolError.Make(ToolErrorCodes.ToolException, "Multiplayer Play Mode failed. " + ex.GetBaseException().Message); }
        }

        const string PeerSession = "UnityMCP.MPPM.peerSession";

        [InitializeOnLoadMethod]
        static void ConfigureSession()
        {
            EditorApplication.playModeStateChanged += change =>
            {
                if (change == PlayModeStateChange.ExitingEditMode || change == PlayModeStateChange.ExitingPlayMode)
                    SessionState.EraseString(PeerSession);
            };
        }

        static string Session()
        {
            var id = SessionState.GetString(PeerSession, "");
            if (id.Length == 0) SessionState.SetString(PeerSession, id = Guid.NewGuid().ToString("N"));
            return id;
        }

        // Opt in separately from development-player discovery. Only explicitly marked
        // project methods with the exact synchronous command signature are eligible.
        static IEnumerable<(System.Reflection.MethodInfo method, Runtime.MCPPlayerCommandAttribute attr)> Commands()
        {
            return TypeCache.GetMethodsWithAttribute<Runtime.MCPPlayerCommandAttribute>()
                .Where(m => m.IsStatic && !m.ContainsGenericParameters && m.ReturnType == typeof(object) &&
                    m.GetParameters().Length == 1 && m.GetParameters()[0].ParameterType == typeof(Map))
                .Select(m => (method: m, attr: (Runtime.MCPPlayerCommandAttribute)Attribute.GetCustomAttribute(m, typeof(Runtime.MCPPlayerCommandAttribute))))
                .Where(p => p.attr?.Description?.StartsWith("[multiplayer]", StringComparison.Ordinal) == true &&
                    !string.IsNullOrEmpty(p.attr.Name) && p.attr.Name.Length <= 96)
                .GroupBy(p => p.attr.Name, StringComparer.Ordinal).Where(g => g.Count() == 1).Select(g => g.Single())
                .OrderBy(p => p.attr.Name, StringComparer.Ordinal).Take(64);
        }

        static Map Invoke(Map args)
        {
            A.Require(EditorApplication.isPlaying && EditorApplication.isPlayingOrWillChangePlaymode && !EditorApplication.isCompiling,
                "This command requires stable Play Mode.");
            var status = Status();
            string tag = A.Str(args, "tag");
            A.Require(ToolRegistry.GetInt(args, "pid") == (int)status["pid"] && A.Str(args, "session") == (string)status["session"] &&
                (tag.Length == 0 || ((string[])status["tags"]).Contains(tag)), "Wrong Editor, session or player tag.");
            var command = Commands().SingleOrDefault(p => p.attr.Name == A.Str(args, "command"));
            A.Require(command.method != null, "Select a unique [multiplayer] command advertised by status.");
            A.Require(command.attr.ReadOnly || ToolRegistry.GetBool(args, "confirm"), "Mutating game commands require confirm:true.");
            if (ToolRegistry.GetBool(args, "dryRun")) return new Map { ["wouldCall"] = command.attr.Name };
            var input = args.TryGetValue("args", out var value) ? A.Obj(value) : new Map();
            var handler = (Func<Map, object>)command.method.CreateDelegate(typeof(Func<Map, object>));
            try
            {
                return new Map {
                    ["pid"] = status["pid"], ["session"] = status["session"], ["command"] = command.attr.Name,
                    ["result"] = JsonValue.Normalize(handler(input))
                };
            }
            catch (Exception ex)
            {
                return ToolError.Make("PEER_COMMAND_FAILED", "Project command started. Check state before retrying. " + ex.GetBaseException().Message);
            }
        }

        static Map Status()
        {
            var scene = UnityEngine.SceneManagement.SceneManager.GetActiveScene();
            var info = new Map {
                ["pid"] = System.Diagnostics.Process.GetCurrentProcess().Id, ["project"] = Path.GetDirectoryName(Application.dataPath),
                ["playing"] = EditorApplication.isPlaying, ["scene"] = scene.path, ["native"] = false,
                ["kind"] = "editor", ["tags"] = Array.Empty<string>()
            };
            if (EditorApplication.isPlaying)
            {
                info["session"] = Session();
                info["commands"] = Commands().Select(p => new Map {
                    ["name"] = p.attr.Name, ["readOnly"] = p.attr.ReadOnly
                }).ToList();
            }
            var clones = Type.GetType("ParrelSync.ClonesManager, ParrelSync") ??
                Type.GetType("ParrelSync.ClonesManager, ParrelSync.Editor") ??
                Type.GetType("ParrelSync.ClonesManager, Assembly-CSharp-Editor");
            if (clones != null && (bool)A.Call(clones, "IsClone"))
            {
                info["kind"] = "parrelSync";
                info["origin"] = (string)A.Call(clones, "GetOriginalProjectPath");
            }
#if UNITY_6000_6_OR_NEWER
            info["native"] = true;
            info["packageEnabled"] = PlayModeInstalled;
            info["state"] = Manager.State.ToString();
            info["active"] = Active;
            info["restorePending"] = HasSelection;
            info["canStop"] = Owner && SessionState.GetBool(Launched, false) && !Idle;
            if (EditorApplication.isPlaying)
            {
                try
                {
                    if (!Unity.Multiplayer.PlayMode.CurrentPlayer.IsMainEditor) info["kind"] = "virtual";
                    info["tags"] = Unity.Multiplayer.PlayMode.CurrentPlayer.Tags.Take(32).ToArray();
                }
                catch (NullReferenceException)
                {
                    info["tagStatus"] = "Multiplayer Play Mode has not supplied player identity.";
                }
            }
#endif
            return info;
        }

#if UNITY_6000_6_OR_NEWER
        const string ScenarioName = "Unity.Multiplayer.PlayMode.Editor.OrchestratedScenario";
        const string Previous = "UnityMCP.MPPM.previous";
        const string Selected = "UnityMCP.MPPM.selected";
        const string Launched = "UnityMCP.MPPM.started";
        static string Active => Manager.ActiveScenario ? AssetDatabase.GetAssetPath(Manager.ActiveScenario) : "";
        static bool Idle => Manager.State == PlayModeScenarioState.Idle;
        static bool PlayModeInstalled => UnityEditor.PackageManager.PackageInfo.GetAllRegisteredPackages()
            .Any(p => p.name == "com.unity.multiplayer.playmode");
        static bool HasSelection => SessionState.GetString(Selected, "") != "";
        static bool Owner => HasSelection && Active != "" && AssetDatabase.AssetPathToGUID(Active) == SessionState.GetString(Selected, "");

        [InitializeOnLoadMethod]
        static void Observe()
        {
            if (SessionState.GetBool(Launched, false)) TrackLaunch();
            EditorApplication.playModeStateChanged += change =>
            {
                if (change == PlayModeStateChange.EnteredEditMode) SessionState.SetBool(Launched, false);
            };
        }

        static void TrackLaunch()
        {
            EditorApplication.update -= CheckLaunch;
            EditorApplication.update += CheckLaunch;
        }

        static void CheckLaunch()
        {
            if (SessionState.GetBool(Launched, false) && !Idle && Owner) return;
            SessionState.EraseBool(Launched);
            EditorApplication.update -= CheckLaunch;
        }

        static void Clear()
        {
            SessionState.EraseString(Selected);
            SessionState.EraseString(Previous);
            SessionState.EraseBool(Launched);
        }

        static Map Finish(bool stop, bool commit)
        {
            A.Require(HasSelection, "No multiplayer selection was made here.");
            if (stop)
            {
                A.Require(Owner && SessionState.GetBool(Launched, false) &&
                    (Manager.State == PlayModeScenarioState.Starting || Manager.State == PlayModeScenarioState.Running),
                    "No running scenario owned by this session.");
                if (commit)
                {
                    Manager.Stop();
                    // Batch mode can leave the main Editor running after the scenario
                    // manager accepted Stop. Never exit a subsequently started session.
                    if (Owner && SessionState.GetBool(Launched, false) && EditorApplication.isPlaying &&
                        EditorApplication.isPlayingOrWillChangePlaymode && Manager.State == PlayModeScenarioState.Running)
                        EditorApplication.ExitPlaymode();
                }
            }
            else
            {
                RequireIdle();
                if (Owner)
                {
                    string id = SessionState.GetString(Previous, "");
                    var prior = id.Length == 0 ? null : AssetDatabase.LoadAssetAtPath<PlayModeScenario>(AssetDatabase.GUIDToAssetPath(id));
                    A.Require(id.Length == 0 || prior, "The previous scenario no longer exists. Change the selection manually first.");
                    if (commit)
                    {
                        if (Manager.ActiveScenario != prior) Manager.ActiveScenario = prior;
                        A.Require(prior ? Manager.ActiveScenario == prior : Active.Length == 0, "Unity did not restore the previous scenario.");
                    }
                }
                if (commit) Clear();
            }
            return StatusWithApplied(commit);
        }

        static Map StatusWithApplied(bool commit)
        {
            var status = Status();
            status["applied"] = commit;
            return status;
        }

        static void RequireIdle() => A.Require(Idle && !EditorApplication.isPlayingOrWillChangePlaymode &&
            !EditorApplication.isCompiling && !EditorApplication.isUpdating, "Wait for idle Edit Mode.");

        static void Vacant(string path, string full)
        {
            A.Require(AssetDatabase.IsValidFolder(path.Substring(0, path.LastIndexOf('/'))) &&
                !File.Exists(full) && !File.Exists(full + ".meta") && !Directory.Exists(full) && AssetDatabase.AssetPathToGUID(path) == "",
                "Use a new scenario path in an existing Assets folder.");
        }

        static Map Plan(string action, string path, List<Map> players, string revision)
        {
            var plan = new Map { ["action"] = action, ["path"] = path, ["players"] = players,
                ["active"] = Active, ["applied"] = false };
            if (action == "start")
                plan["scenes"] = UnityEditor.SceneManagement.EditorSceneManager.GetSceneManagerSetup()
                    .Select(x => new Map { ["scene"] = x.path, ["loaded"] = x.isLoaded, ["active"] = x.isActive,
                        ["revision"] = AssetDatabase.GetAssetDependencyHash(x.path).ToString() }).ToList();
            plan["planHash"] = A.Hash(Application.dataPath + "\n" + revision + "\n" + MiniJSON.Serialize(plan));
            return plan;
        }

        static void Check(Map args, Map plan)
        {
            RequireIdle();
            A.Require(A.Str(args, "expectedPlanHash") == (string)plan["planHash"], "Preview this exact plan before confirming.");
        }

        static List<Map> Preset(int count) => Enumerable.Range(0, count + 1).Select(i => new Map {
            ["name"] = i == 0 ? "Host" : "Player " + (i + 1), ["tag"] = i == 0 ? "Host" : "Client" + i,
            ["controller"] = i == 0 ? "MainEditorController" : "CloneEditorController",
            ["role"] = i == 0 ? "ClientAndServer" : "Client", ["index"] = i, ["control"] = "ScenarioControl"
        }).ToList();

        // 6000.6 has public lifecycle APIs but internal instance settings. Keep the optional
        // adapter narrow. No custom controller, argument strings or method names from input.
        static PlayModeScenario Build(int clients)
        {
            var type = TypeCache.GetTypesDerivedFrom<PlayModeScenario>().SingleOrDefault(t => t.FullName == ScenarioName &&
                t.Assembly.GetName().Name == "UnityEditor.MultiplayerModule");
            A.Require(type != null, "Unity's native Multiplayer Play Mode module is unavailable.");
            var scenario = (PlayModeScenario)ScriptableObject.CreateInstance(type);
            try
            {
                var settings = A.Get(scenario, "m_Settings");
                var items = A.Items(A.Call(settings, "GetAllInstanceItems"));
                A.Require(items.Count == 1, "Unsupported default multiplayer layout.");
                var main = items[0];
                var config = A.Get(main, "m_Settings");
                A.Set(config, "PlayerTag", "Host");
                A.Set(config, "RoleMask", "ClientAndServer");
                A.Set(main, "m_Settings", config);
                A.Set(main, "m_Name", "Host");
                var controller = type.Assembly.GetType(type.Namespace + ".CloneEditorController", true);
                var player = controller.GetNestedType("InstanceSettings", A.Flags);
                var add = settings.GetType().GetMethods(A.Flags).Single(m => m.Name == "AddInstance" &&
                    m.IsGenericMethodDefinition && m.GetParameters().Length == 2).MakeGenericMethod(controller, player);
                for (int i = 1; i <= clients; i++)
                {
                    var clone = Activator.CreateInstance(player);
                    A.Set(clone, "PlayerTag", "Client" + i);
                    A.Set(clone, "RoleMask", "Client");
                    A.Set(clone, "PlayerInstanceIndex", i);
                    A.Set(clone, "StreamLogsToMainEditor", true);
                    add.Invoke(settings, new[] { "Player " + (i + 1), clone });
                }
                A.Set(scenario, "m_Settings", settings);
                A.Require(Matches(scenario, clients), "Unsupported multiplayer layout. No scenario was saved.");
                return scenario;
            }
            catch { UnityEngine.Object.DestroyImmediate(scenario); throw; }
        }

        static bool Matches(PlayModeScenario scenario, int clients)
        {
            if (MiniJSON.Serialize(Players(scenario)) != MiniJSON.Serialize(Preset(clients))) return false;
            using var obj = new SerializedObject(scenario);
            var items = obj.FindProperty("m_Settings.m_InstanceItems");
            var first = items.GetArrayElementAtIndex(0);
            return !first.FindPropertyRelative("m_Settings.InitialScene").objectReferenceValue &&
                obj.FindProperty("m_EnableEditors").boolValue &&
                Enumerable.Range(0, items.arraySize).All(i => items.GetArrayElementAtIndex(i)
                    .FindPropertyRelative("m_Decorators").arraySize == 0);
        }

        static List<Map> Players(PlayModeScenario scenario)
        {
            var rows = new List<Map>();
            var settings = A.Get(scenario, "m_Settings");
            var instances = A.Items(A.Call(settings, "GetAllInstanceItems"));
            A.Require(instances.Count <= 32, "At most 32 multiplayer instances can be inspected.");
            foreach (var item in instances)
            {
                var type = item.GetType().GetGenericArguments().Single(t => t.Name.EndsWith("Controller", StringComparison.Ordinal));
                string name = type.Name;
                bool editor = type.Namespace == scenario.GetType().Namespace && type.Assembly == scenario.GetType().Assembly &&
                    (name == "MainEditorController" || name == "CloneEditorController");
                var data = A.Get(item, "m_Settings");
                rows.Add(new Map {
                    ["name"] = A.Get(item, "m_Name"), ["tag"] = editor ? A.Get(data, "PlayerTag") : null,
                    ["controller"] = editor ? name : type.FullName, ["role"] = editor ? A.Get(data, "RoleMask").ToString() : null,
                    ["index"] = editor && name == "CloneEditorController" ? A.Get(data, "PlayerInstanceIndex") : 0,
                    ["control"] = A.Get(item, "m_RunMode").ToString()
                });
            }
            return rows;
        }
#endif
    }
}
#endif
