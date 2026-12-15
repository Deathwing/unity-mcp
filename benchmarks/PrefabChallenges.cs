#if UNITY_EDITOR
using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

// Run in a disposable scene. The answer key records live authoring objects,
// independently of any reader. The original eight cases remain intact.
public static class PrefabChallenges
{
    [Serializable] public class Suite { public int seed; public List<Case> cases = new List<Case>(); }
    [Serializable] public class Case {
        public string family, file, guid;
        public List<Node> nodes = new List<Node>();
    }
    [Serializable] public class Node { public string name, component; public int parentIndex; }

    [MenuItem("Tools/Unity MCP/Generate prefab challenges")]
    public static void Generate()
    {
        if (!File.Exists("Library/PrefabCases.json")) throw new IOException("Generate the standard cases first.");
        int seed = int.TryParse(Environment.GetEnvironmentVariable("UNITY_MCP_CHALLENGE_SEED"), out int supplied)
            ? supplied : Guid.NewGuid().GetHashCode();
        var suite = new Suite {seed = seed};
        var random = new System.Random(seed);
        string folder = "Assets/PrefabChallenges_" + seed.ToString("x8");
        if (Directory.Exists(folder)) throw new IOException("Choose a fresh challenge seed.");
        AssetDatabase.CreateFolder("Assets", folder.Substring(7));
        var types = new[] {typeof(BoxCollider), typeof(SphereCollider), typeof(CapsuleCollider)};
        GameObject Make(string name, Transform parent, int type)
        {
            var obj = new GameObject(name, types[type % types.Length]);
            obj.transform.SetParent(parent, false);
            return obj;
        }
        GameObject Save(string family, GameObject root)
        {
            var row = new Case {family = family, file = folder + "/" + root.name + ".prefab"};
            void Capture(Transform current, int parent)
            {
                int index = row.nodes.Count;
                row.nodes.Add(new Node {name = current.name, parentIndex = parent,
                    component = current.GetComponents<Collider>().Single().GetType().Name});
                for (int i = 0; i < current.childCount; i++) Capture(current.GetChild(i), index);
            }
            Capture(root.transform, -1);
            var asset = PrefabUtility.SaveAsPrefabAsset(root, row.file, out bool ok);
            if (!ok || !asset) throw new IOException("Failed to save challenge prefab.");
            row.guid = AssetDatabase.AssetPathToGUID(row.file);
            suite.cases.Add(row);
            return asset;
        }
        for (int batch = 0; batch < 3; batch++)
        {
            GameObject root = null;
            try
            {
                string key = "N" + batch + "_" + random.Next(10000, 99999);
                root = Make(key + "_wide", null, batch);
                for (int i = 1; i < 64 + 16 * batch; i++)
                {
                    var child = Make("Tile_" + i, root.transform, random.Next(3));
                    child.SetActive(i % 4 != 0);
                    child.layer = i % 2;
                }
                Save("wide", root);
                Object.DestroyImmediate(root);
                root = Make(key + "_names", null, batch);
                for (int i = 0; i < 4; i++)
                {
                    var child = Make("Entry", root.transform, i + batch);
                    Make("Label " + i, child.transform, i + 1);
                }
                Save("duplicates", root);
                Object.DestroyImmediate(root);
                root = Make(key + "_base", null, batch);
                Transform tip = root.transform;
                for (int i = 0; i < 8 + batch; i++)
                    tip = Make("Joint_" + i, tip, random.Next(3)).transform;
                var source = Save("deep", root);
                Object.DestroyImmediate(root);
                root = Make(key + "_nested", null, batch);
                var instance = (GameObject)PrefabUtility.InstantiatePrefab(source);
                instance.transform.SetParent(root.transform, false);
                Make("Anchor", root.transform, batch + 1);
                Save("nested", root);
                Object.DestroyImmediate(root);
                root = (GameObject)PrefabUtility.InstantiatePrefab(source);
                root.name = key + "_variant";
                PrefabUtility.RecordPrefabInstancePropertyModifications(root);
                Make("Override", root.transform, batch + 1);
                var variant = Save("variant", root);
                if (PrefabUtility.GetPrefabAssetType(variant) != PrefabAssetType.Variant)
                    throw new IOException("Expected a genuine prefab variant.");
            }
            finally { if (root) Object.DestroyImmediate(root); }
        }
        File.WriteAllText("Library/PrefabChallenges.json", JsonUtility.ToJson(suite, true));
    }
}
#endif
