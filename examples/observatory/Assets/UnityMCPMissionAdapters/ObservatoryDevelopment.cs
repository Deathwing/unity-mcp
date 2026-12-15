using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityMCP.Generated;
using UnityMCP.Missions;
using UnityMCP.Runtime;

namespace NorthRidge.Observatory
{
    // This assembly is present only in diagnostic builds. No diagnostic component is serialized in the scene.
    public static class ObservatoryDevelopment
    {
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
        static void Register()
        {
            SceneManager.sceneLoaded -= OnScene;
            SceneManager.sceneLoaded += OnScene;
        }
        static void OnScene(Scene scene, LoadSceneMode mode)
        {
            foreach (var root in scene.GetRootGameObjects())
                foreach (var game in root.GetComponentsInChildren<ObservatoryGame>(true)) Attach(game);
        }
        public static MissionAdapter_observatory Attach(ObservatoryGame game)
        {
            var adapter = game.GetComponent<MissionAdapter_observatory>() ?? game.gameObject.AddComponent<MissionAdapter_observatory>();
            adapter.allowedActions = (string[])ObservatoryGame.Actions.Clone();
            adapter.allowedActors = (string[])ObservatoryGame.Actors.Clone();
            adapter.allowRestart = true;
            return adapter;
        }

        [Serializable]
        sealed class IncompleteLogbook
        {
            public int schema;
            public string catalogueRevision;
            public int minute;
            public long entry;
            public string domePosition;
            public string imagePlate;
        }

        public static string OmitCustodian(string json)
        {
            var log = JsonUtility.FromJson<ObservatoryGame.Logbook>(json);
            return JsonUtility.ToJson(new IncompleteLogbook { schema = log.schema, catalogueRevision = log.catalogueRevision,
                minute = log.minute, entry = log.entry, domePosition = log.domePosition, imagePlate = log.imagePlate });
        }

        public static Dictionary<string, object> TraceSave(MissionSession session, bool missing)
        {
            var trace = new MissionTrace("observatory_logbook", 41);
            trace.Record(0, "state", "observatory", new Dictionary<string, string> { ["lens"] = session["lens"] });
            foreach (var pair in new[] { ("sign_out", "keeper"), ("mount", "optician") }) {
                trace.Record(session.Tick, "input", pair.Item1);
                if (!session.TryApply(pair.Item1, pair.Item2, session.Sequence, out var reason)) throw new InvalidOperationException(reason);
                trace.Record(session.Tick, "state", "observatory", new Dictionary<string, string> { ["lens"] = session["lens"] });
            }
            string json = ObservatoryGame.WriteLogbook(session);
            if (missing) json = OmitCustodian(json);
            var stored = JsonUtility.FromJson<ObservatoryGame.Logbook>(json);
            var mapped = new Dictionary<string, string>();
            if (!string.IsNullOrEmpty(stored.lensCustodian)) mapped["lensCustodian"] = stored.lensCustodian;
            trace.Record(session.Tick, "write", "WriteLogbook", new Dictionary<string, string> {
                ["path"] = "lensCustodian", ["before"] = session["lens"], ["after"] = stored.lensCustodian ?? "<missing>" });
            trace.Record(session.Tick, "state", "serialized", mapped);
            try {
                ObservatoryGame.ReadLogbook(session, json);
                trace.Record(session.Tick, "checkpoint", "restored");
            } catch (ArgumentException) {
                trace.Record(session.Tick, "event", "restore_rejected");
                if (!missing) throw;
            }
            return trace.Export();
        }
    }
}
