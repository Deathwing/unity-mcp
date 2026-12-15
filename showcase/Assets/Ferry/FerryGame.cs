using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEngine;
using UnityMCP.Missions;

[RequireComponent(typeof(MissionRunner))]
public sealed partial class FerryGame : MonoBehaviour
{
    public MissionRunner runner;
    public string Message { get; private set; } = "";
    // Keep forward progress first without changing the route planner's costs.
    public string[] Actions => runner.Session.Available()
        .OrderBy(id => id == "return_pier" || id == "remove_beacon" ? 1 : 0).ToArray();
    public bool Busy { get; private set; }
    public bool Paused { get; set; }
    public event Action Changed;
    public event Action<string> Performed;

    string saveFolder;
    public bool IsolatedProfile { get; private set; }

#if UNITY_EDITOR || DEBUG || UNITY_INCLUDE_INSTRUMENTATION || UNITY_ENABLE_CHECKS
    // Treat a launcher-supplied profile as an identity, never as a path to write.
    static string ProfileName(string lab, string survey)
    {
        if (!string.IsNullOrEmpty(lab))
        {
            using var sha = System.Security.Cryptography.SHA256.Create();
            byte[] hash = sha.ComputeHash(System.Text.Encoding.UTF8.GetBytes(lab));
            return "lab-" + BitConverter.ToString(hash, 0, 16).Replace("-", "");
        }
        if (string.IsNullOrEmpty(survey)) return null;
        if (survey.Length <= 40 && survey.All(c => (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '-'))
            return "trial-" + survey;
        return "trial-" + Guid.NewGuid().ToString("N");
    }
#endif

    partial void ObserveInput(string name);
    partial void ObserveMapping(MissionSave save);
    partial void ObserveState(string name);

    void Awake()
    {
        if (!runner) runner = GetComponent<MissionRunner>();
        saveFolder = Path.Combine(Application.persistentDataPath, "LastFerry");
#if UNITY_EDITOR || DEBUG || UNITY_INCLUDE_INSTRUMENTATION || UNITY_ENABLE_CHECKS
        string profile = ProfileName(Environment.GetEnvironmentVariable("UNITY_MCP_LAB_PROFILE"),
            Environment.GetEnvironmentVariable("ASTERION_SURVEY_PROFILE"));
        IsolatedProfile = profile != null;
        if (IsolatedProfile) saveFolder = Path.Combine(saveFolder, profile);
#endif
        StartCrew();
        Refresh("");
    }

    void Refresh(string message)
    {
        Message = message;
        Changed?.Invoke();
    }

    public void Choose(string id)
    {
        if (CrewMode) { CrewOrder(id); return; }
        Step(id, "", runner.Session.Sequence, runner.Session.Fingerprint);
    }

    public bool Step(string id, string actor, long expectedSequence, string fingerprint)
    {
        if ((CrewMode && !crewApplying) || Busy || Paused) return false;
        if (fingerprint != runner.Session.Fingerprint)
        {
            Refresh("This action belongs to another mission revision.");
            return false;
        }
        ObserveInput(id);
        if (!runner.TryApply(id, actor, expectedSequence, out var reason))
        {
            Refresh("Unavailable (" + reason + ")");
            return false;
        }
        ObserveState("applied");
        Performed?.Invoke(id);
        Refresh(id switch {
            "pick_up" => "Power cell secured.",
            "install_crane" => "Gangway lowered. The crane can release the cell.",
            "remove_crane" => "Cell recovered. Both crossings are open.",
            "walk_dock" => "Gangway crossing · 2 ticks",
            "walk_cliff" => "Cliff crossing · 3 ticks",
            "return_pier" => "Return crossing · 3 ticks",
            "install_beacon" => "Beacon lit. The ferry is in range.",
            "remove_beacon" => "Cell recovered.",
            "signal_ferry" => "The ferry is home.",
            _ => ""
        });
        return true;
    }

    public void Restart()
    {
        if (CrewMode || Busy) return;
        Paused = false;
        ObserveInput("restart");
        runner.Restart();
        ObserveState("restarted");
        Performed?.Invoke("restart");
        Refresh("The storm is closing in.");
    }

    string Slot(int slot)
    {
        if (slot < 1 || slot > 3) throw new ArgumentOutOfRangeException(nameof(slot));
        return Path.Combine(saveFolder, "berth-" + slot + ".json");
    }

    public bool HasSave(int slot) => File.Exists(Slot(slot));

    public void Save(int slot)
    {
        if (CrewMode || Busy) return;
        string path = Slot(slot);
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(saveFolder);
            try
            {
                string json = EncodeSave();
                File.WriteAllText(temporary, json);
                if (File.Exists(path)) File.Replace(temporary, path, path + ".bak");
                else File.Move(temporary, path);
            }
            finally
            {
                if (File.Exists(temporary)) File.Delete(temporary);
            }
            Performed?.Invoke("save");
            Refresh("Saved to berth " + slot + ".");
        }
        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is NotSupportedException)
        {
            Refresh("Could not save this berth. Check available storage.");
        }
    }

    public void Load(int slot)
    {
        if (CrewMode || Busy) return;
        string path = Slot(slot);
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length > 65536) throw new InvalidDataException("Invalid checkpoint.");
            RestoreSave(File.ReadAllText(path));
        }
        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException || ex is InvalidDataException)
        {
            Refresh("The checkpoint is unreadable or belongs to a different mission. Progress preserved.");
        }
    }

    public string EncodeSave()
    {
        ObserveInput("save");
        var save = runner.Session.Snapshot();
#if ASTERION_BROKEN_SAVE && (UNITY_EDITOR || DEBUG || UNITY_INCLUDE_INSTRUMENTATION || UNITY_ENABLE_CHECKS)
        // The regression build deliberately drops one mapping at the crane.
        if (runner.Session["battery"] == "crane")
            save.values = save.values.Where(v => v.key != "battery").ToArray();
#endif
        ObserveMapping(save);
        return JsonUtility.ToJson(save);
    }

    public void RestoreSave(string json)
    {
        if (CrewMode) throw new InvalidOperationException("Leave crew mode to restore a solo save.");
        if (Busy) throw new InvalidOperationException("Wait for the current action to finish.");
        ObserveInput("restore");
        runner.Restore(json);
        ObserveState("restored");
        Paused = false;
        Performed?.Invoke("restore");
        Refresh("Checkpoint restored.");
    }

    // Only the presentation can delay acceptance of the next interaction.
    public void SetTraveling(bool traveling)
    {
        if (Busy == traveling) return;
        Busy = traveling;
        Changed?.Invoke();
    }
}
