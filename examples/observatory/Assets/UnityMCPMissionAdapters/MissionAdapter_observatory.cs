using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using UnityMCP.Missions;
#if UNITY_EDITOR || DEBUG || UNITY_INCLUDE_INSTRUMENTATION || UNITY_ENABLE_CHECKS
using UnityMCP.Runtime;
using Map = System.Collections.Generic.Dictionary<string, object>;
#endif

namespace UnityMCP.Generated
{
    [DisallowMultipleComponent, RequireComponent(typeof(MissionRunner))]
    public sealed class MissionAdapter_observatory : MonoBehaviour
    {
        [Tooltip("Only these declared mission action IDs can be performed through this adapter.")]
        public string[] allowedActions = Array.Empty<string>();
        [Tooltip("Permit these named actors in addition to the unassigned actor.")]
        public string[] allowedActors = Array.Empty<string>();
        [Tooltip("Allow the runner to reset this isolated development mission in memory.")]
        public bool allowRestart;
        // Set this while your game is paused, animating, or waiting for an external participant.
        public bool Busy { get; set; }

#if UNITY_EDITOR || DEBUG || UNITY_INCLUDE_INSTRUMENTATION || UNITY_ENABLE_CHECKS
        MissionRunner Runner => GetComponent<MissionRunner>();
        static MissionAdapter_observatory Target()
        {
            if (!Application.isPlaying) throw new InvalidOperationException("A playing development session is required.");
            var found = Resources.FindObjectsOfTypeAll<MissionAdapter_observatory>()
                .Where(c => c && c.isActiveAndEnabled && c.gameObject.scene.IsValid() && c.gameObject.scene.isLoaded).Take(2).ToArray();
            if (found.Length != 1) throw new InvalidOperationException("Enable exactly one observatory mission adapter in the loaded game.");
            return found[0];
        }

        string[] Actors => new[] { "" }.Concat(allowedActors ?? Array.Empty<string>()).Distinct().ToArray();
        bool Approved(string action) => Array.IndexOf(allowedActions ?? Array.Empty<string>(), action) >= 0;
        string[] Available(MissionSession session) => Actors.SelectMany(actor => session.Available(actor))
            .Where(Approved).Distinct().ToArray();

        [MCPPlayerCommand("observatory_inspect", ReadOnly = true)]
        public static object Inspect(Map args)
        {
            var target = Target();
            var session = target.Runner.Session;
            return new Map { ["success"] = true, ["rules"] = JsonUtility.FromJson<MissionRules>(session.RulesJson),
                ["generation"] = target.Runner.Generation, ["capabilities"] = new Map {
                    ["actions"] = (target.allowedActions ?? Array.Empty<string>()).Distinct().ToArray(), ["actors"] = target.Actors },
                ["save"] = session.Snapshot(), ["won"] = session.Won, ["available"] = target.Available(session), ["busy"] = target.Busy };
        }

        bool Accept(MissionSession session, Map args, Func<string, string, long, bool> apply)
        {
            if (Busy || !args.TryGetValue("generation", out var expected) || !(expected is string nonce) || nonce != session.Generation ||
                !args.TryGetValue("action", out var action) || !(action is string id) || !Approved(id) ||
                !args.TryGetValue("actor", out var by) || !(by is string actor) || !Actors.Contains(actor) ||
                !args.TryGetValue("expectedSequence", out var seq) || !(seq is int || seq is long) || Convert.ToInt64(seq) != session.Sequence ||
                !args.TryGetValue("fingerprint", out var fp) || !(fp is string fingerprint) || fingerprint != session.Fingerprint ||
                !session.Available(actor).Contains(id)) return false;
            return apply(id, actor, session.Sequence);
        }

        [MCPPlayerCommand("observatory_step")]
        public static object Step(Map args)
        {
            var target = Target();
            var runner = target.Runner;
            bool accepted = target.Accept(runner.Session, args, (id, actor, seq) => runner.TryApply(id, actor, seq, out _));
            return new Map { ["success"] = accepted };
        }

        [MCPPlayerCommand("observatory_restart")]
        public static object Restart(Map args)
        {
            var target = Target();
            if (!target.allowRestart || target.Busy || !args.TryGetValue("seed", out var seed) ||
                !(seed is int || seed is long) || Convert.ToInt64(seed) < int.MinValue || Convert.ToInt64(seed) > int.MaxValue)
                return new Map { ["success"] = false };
            // These rules are deterministic. Games with randomness can initialize their isolated run from seed here.
            target.Runner.Restart();
            return new Map { ["success"] = true };
        }

#if UNITY_EDITOR
        [ContextMenu("Test Mission Adapter")]
        public void TestConformance()
        {
            if (Busy || !Runner.definition) throw new InvalidOperationException("Assign a definition and use an idle adapter.");
            var isolated = Runner.definition.Open();
            var first = (from actor in Actors from id in isolated.Available(actor) where Approved(id) select new { actor, id }).FirstOrDefault();
            if (first == null) throw new InvalidOperationException("Approve an eligible starting action for the conformance test.");
            var input = new Map { ["generation"] = isolated.Generation, ["actor"] = first.actor, ["action"] = first.id, ["fingerprint"] = isolated.Fingerprint, ["expectedSequence"] = -1L };
            bool Apply(string id, string actor, long seq) => isolated.TryApply(id, actor, seq, out _);
            if (Accept(isolated, input, Apply)) throw new InvalidOperationException("Accepted a stale sequence.");
            input["expectedSequence"] = isolated.Sequence;
            input["fingerprint"] = "";
            if (Accept(isolated, input, Apply)) throw new InvalidOperationException("Accepted a different revision.");
            input["fingerprint"] = isolated.Fingerprint;
            isolated = Runner.definition.Open();
            if (Accept(isolated, input, Apply)) throw new InvalidOperationException("Accepted a command from a prior session.");
            input["generation"] = isolated.Generation;
            isolated.Restore(isolated.Save());
            if (Accept(isolated, input, Apply)) throw new InvalidOperationException("Accepted a command from before restore.");
            input["generation"] = isolated.Generation;
            if (!Accept(isolated, input, Apply) || isolated.Sequence != 1 || Accept(isolated, input, Apply))
                throw new InvalidOperationException("Expected one accepted input and rejection of its replay.");
            var restored = Runner.definition.Open();
            restored.Restore(isolated.Save());
            if (restored.Save() != isolated.Save()) throw new InvalidOperationException("Checkpoint round trip differed.");
            Debug.Log("observatory mission adapter passed conformance on an isolated session.", this);
        }
#endif
#endif
    }
}
