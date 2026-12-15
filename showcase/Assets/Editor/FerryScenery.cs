using System;
using UnityEditor;
using UnityEngine;

public partial class IslandFilm
{
    // Match the island's vertex-colour palette. Keep each mechanism separate
    // so the designer can move the assembly and replace its prefab or material.
    public static void FurnishHarbor(FerryView view, string path)
    {
        if (AssetDatabase.LoadMainAssetAtPath(path) || System.IO.File.Exists(path))
            throw new InvalidOperationException("Keep the authored harbor geometry, or choose a fresh project copy.");
        var archive = ScriptableObject.CreateInstance<IslandArt>();
        AssetDatabase.CreateAsset(archive, path);
        var previous = facets;
        facets = view.gangway.GetComponent<MeshRenderer>().sharedMaterial;
        var pier = FerryView.Pier;
        var head = FerryView.Head;
        Transform Place(Surface mesh, string name, Vector3 position, Transform parent = null)
        {
            var obj = mesh.Bake(name, parent);
            obj.transform.localPosition = position;
            AssetDatabase.AddObjectToAsset(obj.GetComponent<MeshFilter>().sharedMesh, archive);
            return obj.transform;
        }
        Transform Anchor(string name, Vector3 position, Transform parent)
        {
            var anchor = new GameObject(name).transform;
            anchor.SetParent(parent, false);
            anchor.localPosition = position;
            return anchor;
        }
        try
        {
            var dock = new Surface();
            var wood = C("BA8863");
            var deck = C("DBB98B");
            for (int j = 0; j < 19; j++)
                dock.Box(V(0, -.12f, -2.57f + .29f*j), V(4.7f, .22f, .276f), j % 3 == 0 ? wood : deck);
            for (int j = -1; j <= 1; j++)
                for (int k = -1; k <= 1; k += 2)
                {
                    var p = V(k * 2.19f, 0, j * 2.4f);
                    dock.Drum(p - Vector3.up * 3, 3.42f, .17f, .17f, 8, copper);
                    dock.Drum(p + Vector3.up * .39f, .12f, .19f, .19f, 8, bone);
                    dock.Drum(p + Vector3.up * .51f, .06f, .16f, .14f, 8, iron);
                }
            dock.Drum(V(1, 0, -1.5f), .45f, .54f, .49f, 8, iron);
            dock.Drum(V(1, .45f, -1.5f), .1f, .45f, .4f, 8, gold);
            var landing = Place(dock, "Ferry landing", pier);
            view.cellRack = Anchor("Cell rack", V(1, .67f, -1.5f), landing);

            var crane = new Surface();
            crane.Drum(Vector3.zero, .37f, .93f, .78f, 10, iron);
            crane.Drum(V(0, .37f, 0), .45f, .78f, .65f, 10, coral);
            crane.Drum(V(0, .8f, 0), 2.5f, .4f, .27f, 8, gold);
            for (int i = 0; i < 5; i++)
            {
                float a = i * Mathf.PI * .4f;
                crane.Rod(Ring(a, .71f, .71f, .42f), Ring(a, .23f, .23f, 2.74f), .085f, .06f, 6, copper);
            }
            crane.Box(V(0, 1, -.65f), V(1, 1.16f, .46f), iron);
            crane.Box(V(0, 1, -.9f), V(.77f, .85f, .1f), deep);
            var mast = Place(crane, "Signal crane", V(-.8f, 0, 1.78f), landing);
            view.craneSocket = Anchor("Crane socket", V(0, .65f, -1.14f), mast);
            var arm = new Surface();
            arm.Box(V(.38f, 0, 0), V(1.7f, .57f, .8f), coral);
            arm.Box(V(1.1f, -.15f, 0), V(.75f, .7f, 1.03f), iron);
            arm.Beam(Vector3.zero, V(-3, .64f, 0), .37f, .4f, gold);
            arm.Beam(Vector3.zero, V(0, 1.19f, 0), .17f, .2f, copper);
            arm.Rod(V(1.1f, .23f, 0), V(0, 1.19f, 0), .05f, .04f, 5, iron);
            arm.Rod(V(0, 1.19f, 0), V(-3, .64f, 0), .045f, .04f, 5, iron);
            arm.Rod(V(-3, .64f, 0), V(-3, -.84f, 0), .03f, .03f, 5, iron);
            arm.Drum(V(-3, -.96f, 0), .19f, .14f, .15f, 6, coral);
            view.craneArm = Place(arm, "Derrick", V(0, 3.25f, 0), mast);

            var cliff = new Surface();
            for (int i = 0; i <= 24; i++)
            {
                float t = i / 24f;
                var p = FerryView.Crossing(t, true);
                var a = FerryView.Crossing(Mathf.Max(0, t - .021f), true);
                var b = FerryView.Crossing(Mathf.Min(1, t + .021f), true);
                cliff.Beam(a - Vector3.up * .055f, b - Vector3.up * .055f, 1.18f, .12f, i % 4 == 0 ? bone : C("AD9F8E"));
                if (i < 3 || i > 21) continue;
                float r = .84f + .23f * Mathf.Cos(i * 3.323f);
                float depth = 3.9f + 1.15f * Mathf.Cos(i * 2.93f) + 1.9f * Mathf.Sin(t * Mathf.PI);
                var seam = p - V(0, depth * .65f, 0);
                cliff.Drum(seam, depth * .65f - .17f, r * .88f, r, 6, i % 3 == 0 ? slate : basalt, i);
                cliff.Drum(p - V(.12f, depth, .08f), depth * .35f, .045f, r * .88f, 6, i % 3 == 0 ? basalt : slate, i);
                cliff.Drum(p - V(0, .17f, 0), .10f, r, r, 6, moss, i);
                if (i % 3 == 0)
                {
                    cliff.Drum(p + V(0, 0, .72f), .62f, .07f, .05f, 6, copper);
                    cliff.Drum(p + V(0, .62f, .72f), .14f, .1f, .08f, 6, light);
                }
            }
            Place(cliff, "High road", Vector3.zero);

            view.lighthouse.SetParent(null, true);
            view.lighthouse.position = head + V(-2.2f, -.27f, .54f);
            view.lighthouse.localScale = Vector3.one * .73f;
            view.lanternSocket = Anchor("Lantern socket", V(0, 7.63f, 0), view.lighthouse);
            var glow = new Surface();
            glow.Drum(V(0, 6.54f, 0), .85f, 1.88f, 1.81f, 12, light);
            glow.Drum(V(0, 9.25f, 0), 1.4f, .08f, .08f, 8, light);
            view.beaconGlow = Place(glow, "Lighthouse lit", Vector3.zero, view.lighthouse).gameObject;

            var boat = new Surface();
            // Keel, waterline stripe and gunwales share a tapered bow.
            Vector3 Hull(int i, float y, float scale)
            {
                var a = Mathf.PI * i / 7f;
                return V(1.34f * Mathf.Cos(a) * scale, y, 2.86f * Mathf.Sin(a) * scale);
            }
            for (int i = 0; i < 14; i++)
            {
                void Band(float y, float next, float lower, float upper, Color tint)
                {
                    boat.Q(Hull(i,y,lower), Hull(i,next,upper), Hull(i+1,next,upper), Hull(i+1,y,lower), tint);
                }
                Band(-.48f, .26f, .66f, .94f, iron);
                Band(.26f, .50f, .94f, 1, coral);
                Band(.50f, .63f, 1, 1, bone);
                boat.T(V(0,.63f,0), Hull(i+1,.63f,1), Hull(i,.63f,1), deck);
                boat.T(V(0,-.48f,0), Hull(i,-.48f,.66f), Hull(i+1,-.48f,.66f), iron);
                boat.Rod(Hull(i,.63f,1), Hull(i,.97f,1), .035f, .035f, 5, copper);
                boat.Rod(Hull(i,.97f,1), Hull(i+1,.97f,1), .035f, .035f, 5, gold);
            }
            boat.Box(V(0, .99f, -.61f), V(1.94f, .81f, 2.42f), snow);
            boat.Box(V(0, 1.49f, -.61f), V(1.91f, .44f, 2.4f), deep);
            boat.Box(V(0, 1.79f, -.61f), V(2.26f, .17f, 2.7f), gold);
            for (int i = 0; i < 4; i++)
                for (int j = -1; j <= 1; j += 2)
                    boat.Box(V(.96f * j, 1.51f, -1.78f + i * .77f), V(.09f, .49f, .083f), bone);
            boat.Drum(V(0, 1.84f, -1), .76f, .29f, .29f, 8, coral);
            boat.Drum(V(0, 2.52f, -1), .13f, .32f, .32f, 8, iron);
            boat.Drum(V(0, .63f, 1.51f), 1.8f, .049f, .049f, 7, copper);
            boat.Drum(V(0, 2.43f, 1.51f), .23f, .14f, .09f, 8, light);
            // Hand-sewn lifting envelope, brass bands and suspension cables.
            Vector3 Silk(int row, int panel)
            {
                float a = panel * Mathf.PI / 8, latitude = (row - 6) * Mathf.PI / 12;
                float r = Mathf.Cos(latitude);
                return V(1.48f * r * Mathf.Cos(a), 4.55f + 1.37f * r * Mathf.Sin(a), 3.55f * Mathf.Sin(latitude));
            }
            for (int j = 0; j < 16; j++)
            {
                for (int i = 0; i < 12; i++)
                {
                    var color = i == 1 || i == 10 ? gold : j % 4 == 0 ? bone : j % 2 == 0 ? coral : C("E26F45");
                    boat.Q(Silk(i,j), Silk(i,j+1), Silk(i+1,j+1), Silk(i+1,j), color);
                }
                foreach (int i in new[] { 4, 8 })
                    boat.Rod(Silk(i,j), Silk(i,j+1), .04f, .04f, 5, copper);
            }
            foreach (int side in new[] { -1, 1 })
            {
                foreach (int z in new[] { -1, 1 })
                {
                    var cleat = V(side * 1.04f, .9f, z * 1.48f);
                    boat.Rod(cleat, Silk(6+z*2, side>0 ? 15 : 9), .034f, .034f, 5, iron);
                    boat.Drum(cleat, .19f, .095f, .115f, 6, light);
                }
                boat.Beam(V(0,4.52f,-2.62f), V(side * 1.78f,4.55f,-3.36f), .74f, .13f, coral);
            }
            boat.Beam(V(0,4.51f,-2.7f), V(0,5.86f,-3.29f), .16f, .72f, deep);
            view.ferry = Place(boat, "The last ferry", V(-43, -3, -22));
            EditorUtility.SetDirty(archive);
            AssetDatabase.SaveAssetIfDirty(archive);
        }
        finally { facets = previous; }
    }
}
