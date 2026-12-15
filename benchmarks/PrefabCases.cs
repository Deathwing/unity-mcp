#if UNITY_EDITOR
using System;
using System.IO;
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;

// Copy into Assets/Editor only in a disposable project. Generate the answer
// key from the objects before serialization. No tested protocol is involved.
public static class PrefabCases
{
    [Serializable] public class Suite { public int seed; public List<Case> cases = new List<Case>(); }
    [Serializable] public class Case {
        public string file, guid;
        public List<Node> nodes = new List<Node>();
    }
    [Serializable] public class Node { public string name, parent, component; }

    [MenuItem("Tools/Unity MCP/Generate prefab benchmark")]
    public static void Generate()
    {
        var seed = int.TryParse(Environment.GetEnvironmentVariable("UNITY_MCP_CASE_SEED"), out int supplied)
            ? supplied : Guid.NewGuid().GetHashCode();
        var random = new System.Random(seed);
        var suite = new Suite { seed = seed };
        var dir = "Assets/PrefabCases_" + seed.ToString("x8");
        if (Directory.Exists(dir)) throw new IOException("Use a fresh seed or a new scratch project.");
        AssetDatabase.CreateFolder("Assets", dir.Substring(7));
        for (int k = 0; k < 8; k++)
        {
            var c = new Case();
            var objects = new List<GameObject>();
            try
            {
                int count = 6 + random.Next(12);
                for (int i = 0; i < count; i++)
                {
                    int parent = i == 0 ? -1 : random.Next(objects.Count);
                    var go = new GameObject("N" + i + "_" + random.Next(10000, 99999));
                    if (parent >= 0) go.transform.SetParent(objects[parent].transform, false);
                    objects.Add(go);
                    Component part;
                    switch (random.Next(3))
                    {
                        case 0: part = go.AddComponent<BoxCollider>(); break;
                        case 1: part = go.AddComponent<SphereCollider>(); break;
                        default: part = go.AddComponent<CapsuleCollider>(); break;
                    }
                    c.nodes.Add(new Node { name = go.name, parent = parent < 0 ? "" : objects[parent].name,
                        component = part.GetType().Name });
                }
                c.file = dir + "/" + objects[0].name + ".prefab";
                PrefabUtility.SaveAsPrefabAsset(objects[0], c.file, out bool ok);
                if (!ok) throw new IOException("Cannot save the benchmark fixture.");
                c.guid = AssetDatabase.AssetPathToGUID(c.file);
                suite.cases.Add(c);
            }
            finally { if (objects.Count > 0) UnityEngine.Object.DestroyImmediate(objects[0]); }
        }
        File.WriteAllText("Library/PrefabCases.json", JsonUtility.ToJson(suite, true));
    }
}
#endif
