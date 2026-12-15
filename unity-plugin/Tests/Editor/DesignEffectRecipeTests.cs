#if UNITY_EDITOR && UNITY_MCP_HAS_UGUI
using System.Collections.Generic;
using System.IO;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using static UnityMCP.Tests.PrefabAuthoringTests;
using Map = System.Collections.Generic.Dictionary<string, object>;

namespace UnityMCP.Tests
{
    public class DesignEffectRecipeTests
    {
        static Map Style() => D(("type","overlay"), ("mode","normal"), ("enabled",true),
            ("rgb",L(128,0,255)), ("opacity",0.75));

        static Map Recipe(params object[] styles) =>
            D(("sourceSha256",new string('a',64)), ("version",1),
                ("layers",L(D(("key","7"), ("effects",L(styles))))));

        static Map Request(Map recipe, string folder = "Assets") =>
            D(("action","preview_recipe"), ("spriteFolder",folder), ("design",D(("name","Panel"), ("effectRecipe",recipe))));

        static Map Run(Map args) => (Map)ToolRegistry.Execute("design_sync",args);

        [Test]
        public void LayerKeysEffectsAndSourceAreCheckedBeforeWriting()
        {
            var recipe = Recipe();
            recipe["sourceSha256"] = "untied";
            AssertError(Run(Request(recipe)), "INVALID_ARGS");
            recipe = Recipe();
            ((List<object>)recipe["layers"]).Add(D(("key","7"), ("effects",L())));
            AssertError(Run(Request(recipe)), "INVALID_ARGS");
            var style = Style();
            style["opacity"] = "0.5";
            AssertError(Run(Request(Recipe(style))), "INVALID_ARGS");
            style["opacity"] = 1;
            style["type"] = "gradient";
            AssertError(Run(Request(Recipe(style))), "INVALID_ARGS");
            var args = Request(Recipe());
            ((Map)args["design"])["name"] = "../Elsewhere";
            AssertError(Run(args), "INVALID_ARGS");
            args = Request(Recipe());
            ((Map)args["design"])["spriteMap"] = D(("8","bad"));
            AssertError(Run(args), "INVALID_ARGS");
            args = Request(Recipe());
            args["target"] = D();
            AssertError(Run(args), "INVALID_ARGS");
        }

        static Map Bevel() => D(("type","bevel"), ("mode","normal"), ("enabled",true), ("opacity",1),
            ("down",false), ("depth",125), ("radius",4), ("angle",120), ("altitude",30),
            ("highlight",L(255,255,255)), ("highlightOpacity",0.9), ("shade",L(0,0,0)), ("shadeOpacity",0.6));

        static Map Satin() => D(("type","satin"), ("mode","multiply"), ("enabled",true), ("opacity",0.65),
            ("rgb",L(40,25,100)), ("dx",-2), ("dy",4), ("radius",3), ("invert",true));

        static Map Gradient(string kind) => D(("type","gradient"), ("angle",90), ("enabled",true), ("opacity",1),
            ("mode","normal"), ("kind",kind), ("scale",70),
            ("stops",L(D(("at",0),("rgb",L(0,0,0))), D(("at",1),("rgb",L(0,255,255))))));

        [Test]
        public void BevelLightAndSatinDirectionAreBoundToApproval()
        {
            var bevel = Bevel();
            var satin = Satin();
            var args = Request(Recipe(bevel,satin));
            var preview = Run(args);
            Assert.IsFalse(preview.ContainsKey("error"), MiniJSON.Serialize(preview));
            args["action"] = "apply_recipe";
            args["expectedPlanHash"] = preview["planHash"];
            bevel["highlightOpacity"] = 0.1;
            AssertError(Run(args), "STALE_PLAN");
            bevel["highlightOpacity"] = 0.9;
            satin["invert"] = false;
            AssertError(Run(args), "STALE_PLAN");
        }

        [Test]
        public void RefuseMalformedStylesBeforeAssetCreation()
        {
            foreach (var field in D(("depth",0), ("mode","screen"), ("radius",1.5), ("down","false"),
                ("altitude",91), ("highlight",L(5,6)), ("shadeOpacity",-0.1), ("shade",L(0,0,256)), ("extra",1)))
            {
                var b = Bevel();
                b[field.Key] = field.Value;
                AssertError(Run(Request(Recipe(b))), "INVALID_ARGS");
            }
            var satin = Satin();
            satin["invert"] = 1;
            AssertError(Run(Request(Recipe(satin))), "INVALID_ARGS");
            var gradient = Gradient("linear");
            gradient["scale"] = 0;
            AssertError(Run(Request(Recipe(gradient))), "INVALID_ARGS");
            AssertError(Run(Request(Recipe(Gradient("unknown")))), "INVALID_ARGS");
        }

        [Test]
        public void GradientKindsAndScalesRemainDistinct()
        {
            var plans = new HashSet<string>();
            foreach (var kind in new[]{"linear","radial","reflected","diamond"})
            {
                var gradient = Gradient(kind);
                foreach (var scale in new[]{1,70,1000})
                {
                    gradient["scale"] = scale;
                    var result = Run(Request(Recipe(gradient)));
                    Assert.IsFalse(result.ContainsKey("error"), MiniJSON.Serialize(result));
                    Assert.IsTrue(plans.Add((string)result["planHash"]));
                }
            }
        }

        [Test]
        public void RevisionIgnoresFieldOrderButBindsStackOrderAndColors()
        {
            var a = Style();
            var b = Style();
            b["enabled"] = false;
            var args = Request(Recipe(a,b));
            var first = Run(args);
            Assert.IsFalse(first.ContainsKey("error"), MiniJSON.Serialize(first));
            var ordered = new Map { ["opacity"]=0.75, ["enabled"]=true, ["mode"]="normal",
                ["type"]="overlay", ["rgb"]=L(128,0,255) };
            Assert.AreEqual(first["planHash"], Run(Request(Recipe(ordered,b)))["planHash"]);
            Assert.AreNotEqual(first["planHash"], Run(Request(Recipe(b,a)))["planHash"]);
            a["rgb"] = L(0,0,0);
            args["expectedPlanHash"] = first["planHash"];
            args["action"] = "apply_recipe";
            AssertError(Run(args), "STALE_PLAN");
        }

        [Test, Category(TestCategories.WritesProjectAssets)]
        public void ReopenKeepsEditableSettingsButDropsADeletedSprite()
        {
            string name = "MissingArt_" + System.Guid.NewGuid().ToString("N");
            string folder = "Assets/" + name;
            AssetDatabase.CreateFolder("Assets", name);
            Map created = null, saved = null;
            try
            {
                var art = D(("layers", L(D(("key","7"), ("kind","image"), ("x",0), ("y",0),
                    ("width",1), ("height",1), ("color","#FFFFFFFF")))),
                    ("rasters", L(D(("key","7"), ("rgbaBase64","/wAA/w==")))));
                var args = D(("action","preview_sprites"), ("spriteFolder",folder), ("design",art));
                var preview = Run(args);
                Assert.IsFalse(preview.ContainsKey("error"), MiniJSON.Serialize(preview));
                args["expectedPlanHash"] = preview["planHash"];
                args["action"] = "apply_sprites";
                created = Run(args);
                Assert.IsFalse(created.ContainsKey("error"), MiniJSON.Serialize(created));
                var save = Request(Recipe(Style()),folder);
                ((Map)save["design"])["spriteMap"] = created["spriteMap"];
                var plan = Run(save);
                save["expectedPlanHash"] = plan["planHash"];
                save["action"] = "apply_recipe";
                saved = Run(save);
                Assert.IsFalse(saved.ContainsKey("error"), MiniJSON.Serialize(saved));
                var query = D(("action","read_recipe"), ("spriteFolder",folder),
                    ("design",D(("name","Panel"), ("revision",((Map)saved["plan"])["revision"]))));
                Assert.AreEqual(1, ((Map)Run(query)["spriteMap"]).Count);
                foreach (var path in ((Map)created["checkpoints"]).Keys) Assert.IsTrue(AssetDatabase.DeleteAsset(path));
                var opened = Run(query);
                Assert.AreEqual(0, ((Map)opened["spriteMap"]).Count);
                CollectionAssert.AreEqual(new[]{"7"}, (List<string>)opened["staleSpriteKeys"]);
                Assert.AreEqual(1, ((List<object>)((Map)opened["effectRecipe"])["layers"]).Count);
            }
            finally
            {
                if (saved != null && saved.TryGetValue("checkpoint", out var id))
                    AssetCheckpointTools.Run(D(("action","delete"), ("checkpoint",id), ("confirm",true)));
                if (created != null && created.TryGetValue("checkpoints", out var ids))
                    foreach (var key in ((Map)ids).Values)
                        AssetCheckpointTools.Run(D(("action","delete"), ("checkpoint",key), ("confirm",true)));
                AssetDatabase.DeleteAsset(folder);
            }
        }

        [Test, Category(TestCategories.WritesProjectAssets)]
        public void SaveReopenAndRefuseModifiedOrOccupiedRevision()
        {
            string name = "RecipeTest_" + System.Guid.NewGuid().ToString("N");
            AssetDatabase.CreateFolder("Assets", name);
            string folder = "Assets/" + name;
            Map applied = null;
            try
            {
                var gradient = D(("type","gradient"), ("angle",90), ("enabled",true), ("opacity",1),
                    ("mode","normal"), ("stops",L(D(("at",0),("rgb",L(0,0,0))), D(("at",1),("rgb",L(0,255,255))))));
                var args = Request(Recipe(gradient,Style()),folder);
                var preview = Run(args);
                var plan = (Map)preview["plan"];
                string path = (string)plan["path"];
                Assert.IsFalse(File.Exists(path));
                args["action"] = "apply_recipe";
                args["expectedPlanHash"] = preview["planHash"];
                args["dryRun"] = true;
                Assert.AreEqual(false, Run(args)["applied"]);
                Assert.IsFalse(File.Exists(path));
                args.Remove("dryRun");
                applied = Run(args);
                Assert.IsFalse(applied.ContainsKey("error"), MiniJSON.Serialize(applied));
                Assert.AreEqual(true, applied["applied"]);
                Assert.IsTrue(AssetDatabase.LoadAssetAtPath<TextAsset>(path));
                AssertError(Run(args), "INVALID_ARGS");

                var read = D(("action","read_recipe"), ("spriteFolder",folder),
                    ("design",D(("name","Panel"), ("revision",plan["revision"]))));
                var opened = Run(read);
                Assert.AreEqual(plan["revision"], opened["revision"]);
                var layers = (List<object>)((Map)opened["effectRecipe"])["layers"];
                var effects = (List<object>)((Map)layers[0])["effects"];
                Assert.AreEqual(2,effects.Count);
                Assert.AreEqual("gradient",((Map)effects[0])["type"]);
                Assert.AreEqual("overlay",((Map)effects[1])["type"]);
                File.AppendAllText(path, " ");
                AssertError(Run(read), "INVALID_ARGS");
            }
            finally
            {
                if (applied != null && applied.TryGetValue("checkpoint", out var id))
                    AssetCheckpointTools.Run(D(("action","delete"), ("checkpoint",id), ("confirm",true)));
                AssetDatabase.DeleteAsset(folder);
            }
        }
    }
}
#endif
