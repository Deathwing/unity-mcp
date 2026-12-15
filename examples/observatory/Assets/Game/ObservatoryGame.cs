using System;
using UnityEngine;
using UnityMCP.Missions;

namespace NorthRidge.Observatory
{
    [RequireComponent(typeof(MissionRunner))]
    public sealed class ObservatoryGame : MonoBehaviour
    {
        [Serializable]
        public sealed class Logbook
        {
            public int schema;
            public string catalogueRevision;
            public int minute;
            public long entry;
            public string lensCustodian;
            public string domePosition;
            public string imagePlate;
        }

        public MissionRunner Runner => GetComponent<MissionRunner>();
        public static readonly string[] Actions = { "sign_out", "mount", "open_dome", "expose" };
        public static readonly string[] Actors = { "keeper", "optician", "operator" };
        MissionDefinition definition;
        string checkpoint;

        void Awake() => Configure();
        public void Configure()
        {
            if (Runner.definition) return;
            definition = ScriptableObject.CreateInstance<MissionDefinition>();
            definition.rules = JsonUtility.FromJson<MissionRules>(Resources.Load<TextAsset>("ObservatoryRules").text);
            Runner.definition = definition;
        }

        void OnDestroy()
        {
            if (!definition) return;
            if (Application.isPlaying) Destroy(definition);
            else DestroyImmediate(definition);
        }

        void OnGUI()
        {
            var session = Runner.Session;
            GUILayout.BeginArea(new Rect(30, 30, 480, 340), GUI.skin.box);
            GUILayout.Label("North Ridge Observatory");
            GUILayout.Label("Sign out the objective lens, mount it and record a night-sky exposure.");
            GUILayout.Label("Minute " + session.Tick + " / 6     Lens: " + session["lens"] + "     Dome: " + session["shutter"]);
            foreach (var actor in Actors)
                foreach (var id in session.Available(actor))
                    if (GUILayout.Button(actor + "   " + session.Label(id))) Runner.TryApply(id, actor, session.Sequence, out _);
            if (session.Won) GUILayout.Label("Image recorded.");
            if (GUILayout.Button("Record logbook checkpoint")) checkpoint = WriteLogbook(session);
            if (checkpoint != null && GUILayout.Button("Resume logbook checkpoint")) Runner.Restore(DecodeLogbook(session, checkpoint));
            GUILayout.EndArea();
        }

        public static string WriteLogbook(MissionSession session) => JsonUtility.ToJson(new Logbook {
            schema = 1, catalogueRevision = session.Fingerprint, minute = session.Tick, entry = session.Sequence,
            lensCustodian = session["lens"], domePosition = session["shutter"], imagePlate = session["image"]
        });

        public static void ReadLogbook(MissionSession session, string json) => session.Restore(DecodeLogbook(session, json));

        static string DecodeLogbook(MissionSession session, string json)
        {
            if (string.IsNullOrEmpty(json) || json.Length > 65536) throw new ArgumentException("Invalid logbook size.");
            var log = JsonUtility.FromJson<Logbook>(json);
            if (log == null || log.schema != 1 || string.IsNullOrEmpty(log.lensCustodian)) throw new ArgumentException("Logbook is missing lensCustodian.");
            var save = new MissionSave { format = 1, mission = session.Id, fingerprint = log.catalogueRevision, tick = log.minute, sequence = log.entry,
                values = new[] { new MissionValue("lens", log.lensCustodian), new MissionValue("shutter", log.domePosition), new MissionValue("image", log.imagePlate) } };
            return JsonUtility.ToJson(save);
        }
    }
}
