using System;
using System.Collections.Generic;
using UnityEngine;

namespace UnityMCP
{
    [AddComponentMenu("Unity MCP/Environment Kit Area")]
    [DisallowMultipleComponent]
    public sealed class EnvironmentKitArea : MonoBehaviour
    {
        [Tooltip("Preserve this area and all its children during kit application.")]
        public bool locked;
        [HideInInspector] public List<EnvironmentKitPlacement> placements = new List<EnvironmentKitPlacement>();
    }

    [Serializable]
    public sealed class EnvironmentKitPlacement
    {
        public string kitId, id, activeGuid;
        public Transform root, anchor;
        public Vector3 position, scale;
        public Quaternion rotation;
        public List<EnvironmentKitPrefab> prefabs = new List<EnvironmentKitPrefab>();
    }

    [Serializable]
    public sealed class EnvironmentKitPrefab
    {
        public string guid;
        public GameObject gate, instance;
        public Vector3 position, scale;
        public Quaternion rotation;
    }
}
