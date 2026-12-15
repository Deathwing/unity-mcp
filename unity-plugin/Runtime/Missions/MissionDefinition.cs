using UnityEngine;

namespace UnityMCP.Missions
{
    [CreateAssetMenu(fileName = "Mission", menuName = "Missions/Definition")]
    public sealed class MissionDefinition : ScriptableObject
    {
        public MissionRules rules;
        public MissionSession Open() => new MissionSession(rules);
    }
}
