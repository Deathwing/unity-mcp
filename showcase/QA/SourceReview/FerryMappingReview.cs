// Copied by run.mjs only into a new disposable showcase, outside the user project.
using System;
using System.IO;
using System.Linq;
using System.Globalization;
using System.Security.Cryptography;
using UnityEditor;
using UnityEditor.Build.Reporting;
using UnityEngine;
using UnityMCP;
using Map = System.Collections.Generic.Dictionary<string, object>;

public static class FerryMappingReview
{
    const string Source = "Assets/Ferry/FerryGame.cs";
    const string Scene = "Assets/Ferry/Generated/LastFerry.unity";
    const string Define = "ASTERION_BROKEN_SAVE";
    const string Folder = "Library/MappingReview";

    [Serializable]
    sealed class Receipt
    {
        public string reviewId, before, accepted, reverted, find, replace;
    }

    static void Check(bool ok, string why)
    {
        if (!ok) throw new InvalidOperationException(why);
    }

    static void RequireStage()
    {
        string project = Path.GetFullPath(Directory.GetCurrentDirectory());
        Check(Application.isBatchMode && project == Environment.GetEnvironmentVariable("FERRY_REVIEW_PROJECT") &&
            File.ReadAllText("Library/MappingReview/nonce") == Environment.GetEnvironmentVariable("FERRY_REVIEW_NONCE"),
            "Run in the private source review copy created by run.mjs.");
    }

    static string Hash(byte[] bytes)
    {
        using var sha = SHA256.Create();
        return BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", "").ToLowerInvariant();
    }

    static Map Review(Map args, string expectedState)
    {
        var result = ToolRegistry.Execute("studio_review", args) as Map;
        Check(result != null, "Studio did not return a review.");
        if (result.TryGetValue("error", out var error)) throw new InvalidOperationException(error.ToString());
        Check((string)result["state"] == expectedState, "Unexpected Studio state.");
        return result;
    }

    static string Snapshot(string name)
    {
        byte[] bytes = File.ReadAllBytes(Source);
        string file = Folder + "/" + name + ".txt";
        using (var stream = new FileStream(file, FileMode.CreateNew, FileAccess.Write))
            stream.Write(bytes, 0, bytes.Length);
        return Hash(bytes);
    }

    public static void Capture()
    {
        RequireStage();
        FerryBuild.Prepare();
        var text = File.ReadAllText(Source);
        const string start = "// The regression build deliberately drops one mapping at the crane.";
        const string end = "save.values = save.values.Where(v => v.key != \"battery\").ToArray();";
        int a = text.IndexOf(start, StringComparison.Ordinal), b = text.IndexOf(end, StringComparison.Ordinal);
        Check(a > 0 && b > a && b - a < 220 && text.Contains("#if " + Define), "The save fixture changed.");
        var proof = new Receipt {
            before = Snapshot("before"), find = text.Substring(a, b + end.Length - a),
            replace = "// Keep the owner's entry from the validated snapshot."
        };
        var source = new Map { ["path"] = Source, ["find"] = proof.find, ["replace"] = proof.replace };
        var proposal = new Map { ["name"] = "Preserve the crane owner", ["sources"] = new object[] { source } };
        var pending = Review(new Map { ["action"] = "prepare", ["alternatives"] = new object[] { proposal } }, "pending");
        proof.reviewId = (string)pending["reviewId"];
        var request = new Map { ["reviewId"] = proof.reviewId, ["action"] = "inspect" };
        Review(request, "pending");
        Check(File.ReadAllText(Source) == text, "Preparing the review changed the source.");
        request["confirm"] = true;
        request["action"] = "accept";
        Review(request, "accepted");
        proof.accepted = Snapshot("accepted");
        Check(File.ReadAllText(Source) == text.Replace(proof.find, proof.replace), "Unexpected accepted mapping.");
        // Importing the edit schedules compilation. Keep the Editor session alive
        // until Studio can validate the original receipt in the new domain.
        SessionState.SetString(ReviewKey, JsonUtility.ToJson(proof));
        SessionState.SetString(DeadlineKey, (EditorApplication.timeSinceStartup + 180).ToString("R", CultureInfo.InvariantCulture));
        EditorApplication.update += AfterImport;
    }

    const string ReviewKey = "LastFerry.Studio.Captured";
    const string DeadlineKey = "LastFerry.Studio.Deadline";
    static bool reloaded;

    [InitializeOnLoadMethod]
    static void Resume()
    {
        if (!Application.isBatchMode || SessionState.GetString(ReviewKey, "") == "") return;
        reloaded = true;
        EditorApplication.update += AfterImport;
    }

    static void AfterImport()
    {
        try
        {
            double deadline = double.Parse(SessionState.GetString(DeadlineKey, "0"), CultureInfo.InvariantCulture);
            Check(EditorApplication.timeSinceStartup < deadline, "Timed out waiting for the accepted source to reload.");
            if (!reloaded || EditorApplication.isCompiling || EditorApplication.isUpdating) return;
            EditorApplication.update -= AfterImport;
            RequireStage();
            var proof = JsonUtility.FromJson<Receipt>(SessionState.GetString(ReviewKey, ""));
            var args = new Map { ["action"] = "inspect", ["reviewId"] = proof.reviewId };
            Review(args, "accepted");
            Check(Hash(File.ReadAllBytes(Source)) == proof.accepted, "Reviewed source changed during compilation.");
            SessionState.EraseString(ReviewKey);
            SessionState.EraseString(DeadlineKey);
            args["action"] = "revert";
            args["confirm"] = true;
            Review(args, "reverted");
            proof.reverted = Snapshot("reverted");
            Check(proof.before == proof.reverted && proof.accepted != proof.before, "Studio reversal mismatch.");
            File.WriteAllText(Folder + "/review.json", JsonUtility.ToJson(proof, true));
            EditorApplication.Exit(0);
        }
        catch (Exception ex)
        {
            Debug.LogException(ex);
            EditorApplication.Exit(1);
        }
    }

    public static void Build()
    {
        RequireStage();
        string stage = Environment.GetEnvironmentVariable("FERRY_REVIEW_LANE");
        Check(new[] { "before", "accepted", "reverted", "linux" }.Contains(stage), "Unknown source lane.");
        bool linux = stage == "linux";
        var target = linux ? BuildTarget.StandaloneLinux64 : BuildTarget.StandaloneWindows64;
        Check(EditorUserBuildSettings.activeBuildTarget == target, "Wrong target.");
        var proof = JsonUtility.FromJson<Receipt>(File.ReadAllText(Folder + "/review.json"));
        var expected = linux || stage == "accepted" ? proof.accepted : stage == "before" ? proof.before : proof.reverted;
        Check(Hash(File.ReadAllBytes(Source)) == expected, "Source does not match Studio receipt.");
        FerryBuild.VerifyScene(Scene);
        var report = BuildPipeline.BuildPlayer(new BuildPlayerOptions {
            scenes = new[] { Scene }, target = target,
            subtarget = (int)(linux ? StandaloneBuildSubtarget.Server : StandaloneBuildSubtarget.Player),
            locationPathName = "Builds/Review/" + stage + (linux ? "/LastFerry" : "/LastFerry.exe"),
            options = BuildOptions.Development,
            extraScriptingDefines = new[] { Define }
        });
        Check(report.summary.result == BuildResult.Succeeded && Hash(File.ReadAllBytes(Source)) == expected,
            "Build did not finish with the reviewed input.");
        File.WriteAllText(Folder + "/" + stage + ".build", expected + "\n" + Define + "\n" + report.summary.guid);
    }
}
