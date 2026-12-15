#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.Serialization;
using PackageInfo = UnityEditor.PackageManager.PackageInfo;
using Map = System.Collections.Generic.Dictionary<string, object>;

namespace UnityMCP.Tests
{
    internal class RefactorTests
    {
        [Serializable]
        private class Data
        {
#pragma warning disable 0649
            public int speed;
            [FormerlySerializedAs("oldLabel")] public string label;
            [NonSerialized] public int transient;
#pragma warning restore 0649
        }

        [Test]
        public void FieldSelectionRejectsAliasesAndTransientFields()
        {
            Assert.DoesNotThrow(() => RefactorTools.CheckField(typeof(Data), "speed", "travelSpeed"));
            Assert.Throws<ArgumentException>(() => RefactorTools.CheckField(typeof(Data), "speed", "oldLabel"));
            Assert.Throws<ArgumentException>(() => RefactorTools.CheckField(typeof(Data), "transient", "saved"));
        }

        // Synthetic Bee responses use the installed compiler. Only a temporary directory
        // is touched. No script is imported and no Unity compilation is requested.
        [TestCase(false)]
        [TestCase(true)]
        public void CompilerBindsAcrossAssembliesAndRefusesCapture(bool shadow)
        {
            var root = Path.Combine(Path.GetTempPath(), "unity-mcp-refactor-test-" + Guid.NewGuid().ToString("N"));
            var assets = Directory.CreateDirectory(Path.Combine(root, "Assets")).FullName;
            var bee = Directory.CreateDirectory(Path.Combine(root, "Library", "Bee", "artifacts", "Editor.dag")).FullName;
            try
            {
                const string oldName = "speed", newName = "travelSpeed";
                var source = "namespace UnityEngine.Serialization { public class FormerlySerializedAsAttribute : System.Attribute { public FormerlySerializedAsAttribute(string name) {} } }\r\n" +
                    "namespace Demo { public class Motor { public int speed; public int Read() { " + (shadow ? "int travelSpeed = 5; " : "") +
                    "return speed; } } public class Other { public int speed; } }\r\n";
                File.WriteAllText(Path.Combine(assets, "Motor.cs"), source, new UTF8Encoding(true));
                File.WriteAllText(Path.Combine(assets, "Consumer.cs"), "namespace Demo { class Consumer { int Read(Motor m, Other o) => m.speed + o.speed; string Path => \"speed\"; } }");
                File.WriteAllText(Path.Combine(assets, "Animation.anim"), "%YAML 1.1\n  attribute: speed\n");
                var system = "-r:\"" + typeof(object).Assembly.Location + "\"";
                var inputs = new List<object>();
                foreach (var name in new[] { "Motor", "Consumer" })
                {
                    var path = "Assets/" + name + ".cs";
                    var options = new List<string> { "-target:library", "-out:" + name + ".dll", "-define:UNITY_EDITOR", system, path };
                    if (name == "Consumer") options.Add("-r:Motor.ref.dll");
                    File.WriteAllLines(Path.Combine(bee, name + ".rsp"), options);
                    inputs.Add(new Map { ["Name"] = name, ["Sources"] = new[] { path }, ["Defines"] = new[] { "UNITY_EDITOR" } });
                }
                var compiler = new RefactorCompilerHost.Invocation
                {
                    Root = root, Contents = EditorApplication.applicationContentsPath,
                    Source = Path.Combine(PackageInfo.FindForAssembly(typeof(RefactorTools).Assembly).resolvedPath, "Editor", "Tools", "RefactorCompiler.cs.txt"),
                    Input = MiniJSON.Serialize(new Map { ["Owner"] = "Motor", ["Type"] = "Demo.Motor", ["Script"] = "Assets/Motor.cs",
                        ["Old"] = oldName, ["New"] = newName, ["Assemblies"] = inputs, ["MigrationAssembly"] = "Motor", ["Assets"] = new[] { "Assets/Animation.anim" } })
                };
                if (shadow)
                {
                    var ex = Assert.Throws<InvalidOperationException>(() => RefactorCompilerHost.Analyze(compiler, CancellationToken.None));
                    StringAssert.Contains("change another binding", ex.Message);
                    return;
                }
                var plan = RefactorCompilerHost.Analyze(compiler, CancellationToken.None);
                Assert.That(Convert.ToInt32(plan["referenceCount"]), Is.EqualTo(3));
                Assert.That(Convert.ToInt32(plan["bindingRiskCount"]), Is.EqualTo(2));
                var files = ((List<object>)plan["files"]).Cast<Map>().ToDictionary(f => (string)f["path"],
                    f => Encoding.UTF8.GetString(Convert.FromBase64String((string)f["postimage"])));
                StringAssert.Contains("[global::UnityEngine.Serialization.FormerlySerializedAs(\"speed\")] public int travelSpeed", files["Assets/Motor.cs"]);
                StringAssert.Contains("m.travelSpeed + o.speed", files["Assets/Consumer.cs"]);
                StringAssert.StartsWith("\uFEFF", files["Assets/Motor.cs"]);
                StringAssert.Contains("\r\n", files["Assets/Motor.cs"]);
                Assert.That(File.ReadAllText(Path.Combine(assets, "Motor.cs")), Is.EqualTo(source));
            }
            finally { Directory.Delete(root, true); }
        }

        [Test]
        public void CallersSelectExactOverloadAcrossAssembliesAndFlagPartialCoverage()
        {
            var root = Path.Combine(Path.GetTempPath(), "unity-mcp-callers-" + Guid.NewGuid().ToString("N"));
            var assets = Directory.CreateDirectory(Path.Combine(root,"Assets")).FullName;
            var bee = Directory.CreateDirectory(Path.Combine(root,"Library","Bee","artifacts","Editor.dag")).FullName;
            try
            {
                var source = "namespace Demo { public interface I { void Accept(); } public class Receiver : I { public void Accept(){} public void Accept(int n){} } }";
                File.WriteAllText(Path.Combine(assets,"Motor.cs"),source);
                File.WriteAllText(Path.Combine(assets,"Consumer.cs"),
                    "namespace NUnit.Framework { class TestAttribute:System.Attribute {} } " +
                    "namespace UnityEngine.Events { public class UnityEvent { public void AddListener(System.Action a){} } } " +
                    "namespace Demo { class User { [NUnit.Framework.Test] void Check(Receiver r,I i,UnityEngine.Events.UnityEvent e){" +
                    "r.Accept(1);r.Accept();i.Accept();e.AddListener(r.Accept);typeof(Receiver).GetMethod(\"Accept\");} } }");
                var inputs = new List<object>();
                foreach (var name in new[] {"Motor","Consumer","Missing"})
                {
                    var path = "Assets/"+name+".cs";
                    var opts = new List<string> {"-target:library","-out:"+name+".dll","-define:UNITY_EDITOR",
                        "-r:\""+typeof(object).Assembly.Location+"\"",path};
                    if (name=="Consumer") opts.Add("-r:Motor.ref.dll");
                    if (name!="Missing") File.WriteAllLines(Path.Combine(bee,name+".rsp"),opts);
                    inputs.Add(new Map { ["Name"]=name, ["Sources"]=new[]{path}, ["Defines"]=new[]{"UNITY_EDITOR"} });
                }
                Map Query(string type,string[] signature)
                {
                    var compiler = new RefactorCompilerHost.Invocation {
                        Root=root,Contents=EditorApplication.applicationContentsPath,
                        Source=Path.Combine(PackageInfo.FindForAssembly(typeof(RefactorTools).Assembly).resolvedPath,"Editor","Tools","RefactorCompiler.cs.txt"),
                        Input=MiniJSON.Serialize(new Map { ["Owner"]="Motor",["Type"]=type,["Script"]="Assets/Motor.cs",
                            ["Old"]="Accept",["Callers"]=true,["ParameterTypes"]=signature,["Assemblies"]=inputs })
                    };
                    return RefactorCompilerHost.Analyze(compiler,CancellationToken.None);
                }
                var ambiguous=Query("Demo.Receiver",null);
                Assert.AreEqual(false,ambiguous["resolved"]);
                Assert.AreEqual(2,Convert.ToInt32(ambiguous["overloadCount"]));
                var report=Query("Demo.Receiver",Array.Empty<string>());
                Assert.AreEqual(true,report["truncated"]);
                Assert.AreEqual(1,((List<object>)report["incomplete"]).Count);
                var sites=((List<object>)report["callers"]).Cast<Map>().ToArray();
                Assert.AreEqual(3,sites.Length);
                Assert.AreEqual(3,Convert.ToInt32(report["testCount"]));
                Assert.AreEqual(1,Convert.ToInt32(report["riskCount"]));
                Assert.IsTrue(sites.Any(s=>(string)s["kind"]=="listenerRegistrationSite"));
                Assert.IsTrue(sites.Any(s=>(string)s["relation"]=="interfaceContract"));
                var contract=Query("Demo.I",Array.Empty<string>());
                Assert.IsTrue(((List<object>)contract["relationships"]).Cast<Map>().Any(s=>(string)s["relation"]=="implementation"));
                Assert.AreEqual(source,File.ReadAllText(Path.Combine(assets,"Motor.cs")));
            }
            finally { Directory.Delete(root,true); }
        }

#if UNITY_MCP_HAS_UGUI
        [Test, Category("WritesProjectAssets")]
        public void CallersDistinguishPrefabVariantAndLiveRegistrationWithoutInvoking()
        {
            var folder="McpCallers"+Guid.NewGuid().ToString("N");
            var root=new GameObject(folder,typeof(RectTransform),typeof(UnityEngine.UI.Button));
            GameObject instance=null;
            try
            {
                Assert.IsNotEmpty(AssetDatabase.CreateFolder("Assets",folder));
                var prefix="Assets/"+folder;
                var button=root.GetComponent<UnityEngine.UI.Button>();
                var child=new GameObject("ListenerMustNotDetach");
                child.transform.SetParent(root.transform,false);
                UnityEditor.Events.UnityEventTools.AddPersistentListener(button.onClick,root.transform.DetachChildren);
                var prefab=PrefabUtility.SaveAsPrefabAsset(root,prefix+"/Base.prefab");
                instance=(GameObject)PrefabUtility.InstantiatePrefab(prefab);
                var variant=PrefabUtility.SaveAsPrefabAsset(instance,prefix+"/Variant.prefab");
                Assert.AreEqual(PrefabAssetType.Variant,PrefabUtility.GetPrefabAssetType(variant));
                button.onClick.AddListener(root.transform.DetachChildren);
                var report=new RefactorCallers(typeof(Transform).GetMethod("DetachChildren"),true).Scan(prefix);
                var saved=((List<object>)report["serialized"]).Cast<Map>().ToArray();
                Assert.IsTrue(saved.Any(row=>(string)row["asset"]==prefix+"/Base.prefab"));
                Assert.IsTrue(saved.Any(row=>(string)row["asset"]==prefix+"/Variant.prefab" && (bool)row["variant"]));
                Assert.IsTrue(((List<object>)report["runtimeRegistrations"]).Cast<Map>().Any(row=>
                    (string)row["object"]=="/"+folder && (string)row["execution"]=="unobserved"));
                Assert.AreSame(root.transform,child.transform.parent);
            }
            finally
            {
                if (instance) UnityEngine.Object.DestroyImmediate(instance);
                UnityEngine.Object.DestroyImmediate(root);
                AssetDatabase.DeleteAsset("Assets/"+folder);
            }
        }
#endif
    }
}
#endif
