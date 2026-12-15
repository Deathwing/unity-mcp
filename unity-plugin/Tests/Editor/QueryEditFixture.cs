#if UNITY_EDITOR
using UnityEngine;

namespace UnityMCP.Tests
{
    public sealed class QueryEditFixture : ScriptableObject
    {
        [System.Serializable]
        public struct Tier
        {
            public int cost;
            public Color tint;
        }

        public bool retired;
        public Tier[] tiers = new Tier[2];
    }
}
#endif
