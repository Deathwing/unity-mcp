using System;
using UnityEngine;
using UnityEngine.Events;

namespace UnityMCP.Missions
{
    // Projects can bind their component methods to committed actions in the Inspector,
    // or drive a MissionSession directly and keep their own presentation/save format.
    [DisallowMultipleComponent]
    public sealed class MissionRunner : MonoBehaviour
    {
        public MissionDefinition definition;
        public UnityEvent<string> onAction = new UnityEvent<string>();
        public UnityEvent onRestored = new UnityEvent();
        public UnityEvent onComplete = new UnityEvent();
        MissionSession session;
        public string Generation => Session.Generation;
        public MissionSession Session => session ?? (session = definition ? definition.Open() :
            throw new InvalidOperationException("Assign a mission definition."));

        public void Restart()
        {
            session = definition.Open();
            onRestored.Invoke();
        }

        public bool TryApply(string id, string actor, long expectedSequence, out string reason)
        {
            var active = Session;
            if (!active.TryApply(id, actor, expectedSequence, out reason)) return false;
            bool won = active.Won;
            onAction.Invoke(id);
            if (won) onComplete.Invoke();
            return true;
        }

        public void Apply(string id)
        {
            if (!TryApply(id, "", Session.Sequence, out var reason))
                throw new InvalidOperationException(id + " rejected: " + reason);
        }

        public void Restore(string json)
        {
            Session.Restore(json);
            onRestored.Invoke();
        }
    }
}
