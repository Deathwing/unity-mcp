using System;
using System.Collections.Generic;
using UnityEngine;

namespace UnityMCP
{
    // Scene data only. Inspector edits become input to the next reviewed rebuild.
    [AddComponentMenu("")]
    [DisallowMultipleComponent]
    public sealed class UnityMcpRoad : MonoBehaviour
    {
        [Serializable]
        public sealed class Knot
        {
            public Vector3 position;
            public float bank;
            public bool manual;
            public Vector3 tangent;
        }

        [Serializable]
        public sealed class Shape
        {
            public List<Knot> knots = new List<Knot>();
            public int samples = 16;
            public float width = 6, maxGrade = .3f, railSpacing = 3, cameraHeight = 2;
            public bool nativeCamera;
            public string railPrefab = "";
        }

        [Serializable]
        public sealed class Piece
        {
            public string key, hash;
            public GameObject instance;
            public Mesh mesh;
            public Vector3 position, scale;
            public Quaternion rotation;
        }

        public Shape shape = new Shape();
        [HideInInspector] public List<Vector3> cameraPoints = new List<Vector3>();
        [HideInInspector] public List<Piece> pieces = new List<Piece>();
        [HideInInspector] public Material[] materials;
    }
}
