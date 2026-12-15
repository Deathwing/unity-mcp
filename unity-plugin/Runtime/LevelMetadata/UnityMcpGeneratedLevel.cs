using System.Collections.Generic;
using UnityEngine;

namespace UnityMCP
{
    // The scene serializes these references so regeneration survives reopening the project.
    [AddComponentMenu("")]
    [DisallowMultipleComponent]
    public sealed class UnityMcpGeneratedLevel : MonoBehaviour
    {
        [HideInInspector] public List<GameObject> pieces = new List<GameObject>();
        [HideInInspector] public List<string> keys = new List<string>();
    }
}
