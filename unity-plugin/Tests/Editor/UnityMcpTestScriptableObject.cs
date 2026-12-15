// UnityMcpTestScriptableObject — a tiny data type for the manage_scriptable_object
// tests. It must live in a file of the same name so Unity finds its MonoScript
// when the asset is saved.

#if UNITY_EDITOR

using System;
using System.Collections.Generic;

using UnityEngine;

namespace UnityMCP.Tests
{
    [CreateAssetMenu(menuName = "UnityMCP Tests/Test Data", fileName = "TestData")]
    public class UnityMcpTestScriptableObject : ScriptableObject
    {
        public enum Mode { Easy, Normal, Hard }

        [Flags]
        public enum Flavors { None = 0, Sweet = 1, Sour = 2, Salty = 4 }

        [Serializable]
        public struct Stats
        {
            public int hp;
            public float armor;
        }

        public int count;
        public float speed = 1f;
        public string label = "";
        public Mode mode = Mode.Normal;
        public Color tint = Color.white;
        public Vector3 offset;
        public List<int> items = new List<int>();
        public Stats stats;
        public Material material;
        public GameObject prefab;
        public uint bigCount;
        public byte small;
        public Flavors flavors;
    }
}

#endif
