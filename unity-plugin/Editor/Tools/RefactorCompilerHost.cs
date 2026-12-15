#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using UnityEditor;
using UnityEditor.Compilation;
using PackageInfo = UnityEditor.PackageManager.PackageInfo;
using UnityEngine;
using Map = System.Collections.Generic.Dictionary<string, object>;

namespace UnityMCP
{
    internal static class RefactorCompilerHost
    {
        internal sealed class Invocation
        {
            internal string Root, Contents, Source, Input, Owner;
        }

        internal static Invocation Capture(string script, string type, string oldName, string newName,
            bool callers = false, string[] parameterTypes = null)
        {
            var owner = SourceFreshness.NormalizeAssemblyName(CompilationPipeline.GetAssemblyNameFromScriptPath(script));
            if (string.IsNullOrEmpty(owner)) throw new ArgumentException("The selected script has no active Editor assembly.");
            var assemblies = CompilationPipeline.GetAssemblies(AssembliesType.Editor)
                .Where(a => a.name == owner || a.assemblyReferences.Any(r => r.name == owner))
                .OrderBy(a => a.name == owner ? 0 : 1).ThenBy(a => a.name, StringComparer.Ordinal).ToArray();
            if (assemblies.Length == 0 || assemblies[0].name != owner) throw new ArgumentException("The owning assembly is unavailable.");
            var package = PackageInfo.FindForAssembly(typeof(RefactorCompilerHost).Assembly);
            if (package == null) throw new InvalidOperationException("The Unity MCP Editor package location is unavailable.");
            var root = Path.GetDirectoryName(Application.dataPath);
            var assetKinds = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".cs", ".anim", ".unity", ".prefab", ".asset", ".controller", ".playable" };
            var assets = callers ? Array.Empty<string>() : AssetDatabase.GetAllAssetPaths().Where(p => p.StartsWith("Assets/", StringComparison.Ordinal) &&
                assetKinds.Contains(Path.GetExtension(p)) && File.Exists(p)).OrderBy(p => p, StringComparer.Ordinal).ToArray();
            var inputs = assemblies.Take(callers ? 32 : assemblies.Length).Select(a => (object)new Map
            {
                ["Name"] = a.name, ["Sources"] = a.sourceFiles.Select(PhysicalPath).ToArray(), ["Defines"] = a.defines
            }).ToArray();
            return new Invocation
            {
                Root = root, Contents = EditorApplication.applicationContentsPath, Owner = owner,
                Source = Path.Combine(package.resolvedPath, "Editor", "Tools", "RefactorCompiler.cs.txt"),
                Input = MiniJSON.Serialize(new Map
                {
                    ["Script"] = script, ["Owner"] = owner, ["Type"] = type, ["Old"] = oldName, ["New"] = newName,
                    ["Callers"] = callers, ["ParameterTypes"] = parameterTypes, ["AssemblyCount"] = assemblies.Length,
                    ["Assemblies"] = inputs, ["Assets"] = assets,
                    ["MigrationAssembly"] = typeof(UnityEngine.Serialization.FormerlySerializedAsAttribute).Assembly.GetName().Name
                })
            };
        }

        private static string PhysicalPath(string source)
        {
            var path = source.Replace('\\', '/');
            if (path.StartsWith("Packages/", StringComparison.Ordinal))
            {
                var info = PackageInfo.FindForAssetPath(path);
                if (info != null && path.StartsWith(info.assetPath + "/", StringComparison.Ordinal))
                    return Path.Combine(info.resolvedPath, path.Substring(info.assetPath.Length + 1));
            }
            return Path.GetFullPath(path);
        }

        private static string Quote(string path)
        {
            if (path.IndexOfAny(new[] { '"', '\r', '\n' }) >= 0) throw new IOException("Unsupported compiler path.");
            return "\"" + path + "\"";
        }

        internal static Map Analyze(Invocation invocation, CancellationToken token)
        {
            var roots = new[] { invocation.Contents, Path.Combine(invocation.Contents, "Resources", "Scripting") };
            string dotnet = null, compiler = null;
            var executable = Path.DirectorySeparatorChar == '\\' ? "dotnet.exe" : "dotnet";
            foreach (var root in roots)
            {
                var sdk = Path.Combine(root, "DotNetSdk");
                var versions = Path.Combine(sdk, "sdk");
                if (Directory.Exists(versions))
                {
                    compiler = Directory.GetDirectories(versions).OrderByDescending(p => p, StringComparer.Ordinal)
                        .Select(p => Path.Combine(p, "Roslyn", "bincore", "csc.dll")).FirstOrDefault(File.Exists);
                    dotnet = Path.Combine(sdk, executable);
                    if (compiler != null && File.Exists(dotnet)) break;
                }
                compiler = Path.Combine(root, "DotNetSdkRoslyn", "csc.dll");
                dotnet = Path.Combine(root, "NetCoreRuntime", executable);
                if (File.Exists(compiler) && File.Exists(dotnet)) break;
            }
            if (!File.Exists(compiler) || !File.Exists(dotnet)) throw new IOException("Cannot locate the Editor's bundled Roslyn compiler and .NET runtime.");
            var tmp = Path.Combine(Path.GetTempPath(), "unity-mcp-refactor-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tmp);
            try
            {
                var compilerDir = Path.GetDirectoryName(compiler);
                var runtimes = Path.Combine(Path.GetDirectoryName(dotnet), "shared", "Microsoft.NETCore.App");
                var runtime = Directory.GetDirectories(runtimes).OrderByDescending(p => p, StringComparer.Ordinal).First();
                string output = Path.Combine(tmp, "Refactor.dll"), response = Path.Combine(tmp, "compile.rsp");
                var args = new List<string> { "/nologo", "/nostdlib+", "/t:exe", "/langversion:latest", "/out:" + Quote(output) };
                // Mono cannot inspect some CoreCLR ReadyToRun images. The dotnet
                // runtime's own dependency manifest distinguishes managed and native DLLs.
                var manifest = (Map)MiniJSON.Deserialize(File.ReadAllText(Path.Combine(runtime, "Microsoft.NETCore.App.deps.json")));
                var target = (string)((Map)manifest["runtimeTarget"])["name"];
                var libraries = (Map)((Map)manifest["targets"])[target];
                foreach (var library in libraries.Values.Cast<Map>())
                    if (library.TryGetValue("runtime", out var managed))
                        foreach (var name in ((Map)managed).Keys)
                            args.Add("/r:" + Quote(Path.Combine(runtime, name)));
                foreach (var name in new[] { "Microsoft.CodeAnalysis.dll", "Microsoft.CodeAnalysis.CSharp.dll" })
                {
                    var path = Path.Combine(compilerDir, name);
                    args.Add("/r:" + Quote(path));
                    File.Copy(path, Path.Combine(tmp, name));
                }
                args.Add(Quote(invocation.Source));
                File.WriteAllLines(response, args);
                Run(dotnet, "exec " + Quote(compiler) + " /noconfig " + Quote("@" + response), invocation.Root, token);
                File.Copy(Path.Combine(compilerDir, "csc.runtimeconfig.json"), Path.Combine(tmp, "Refactor.runtimeconfig.json"));
                var input = Path.Combine(tmp, "request.json");
                File.WriteAllText(input, invocation.Input);
                var answer = Run(dotnet, Quote(output) + " " + Quote(input), invocation.Root, token);
                return MiniJSON.Deserialize(answer) as Map ?? throw new IOException("The compiler produced an unreadable plan.");
            }
            finally
            {
                try { Directory.Delete(tmp, true); } catch (IOException) { }
            }
        }

        private static string Run(string exe, string args, string root, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            using (var process = Process.Start(new ProcessStartInfo
            {
                FileName = exe, Arguments = args, WorkingDirectory = root, CreateNoWindow = true,
                UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
            }))
            {
                var stdout = process.StandardOutput.ReadToEndAsync();
                var stderr = process.StandardError.ReadToEndAsync();
                var timer = Stopwatch.StartNew();
                while (!process.WaitForExit(200))
                {
                    if (!token.IsCancellationRequested && timer.Elapsed < TimeSpan.FromMinutes(2)) continue;
                    TimedProcess.KillQuietly(process);
                    token.ThrowIfCancellationRequested();
                    throw new TimeoutException("Roslyn analysis exceeded two minutes.");
                }
                var output = stdout.GetAwaiter().GetResult();
                var error = stderr.GetAwaiter().GetResult();
                if (process.ExitCode != 0) throw new InvalidOperationException((error + " " + output).Trim());
                return output;
            }
        }
    }
}
#endif
