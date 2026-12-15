#if UNITY_EDITOR

using System;
using System.Diagnostics;
using System.IO;
using System.Linq;

using NUnit.Framework;

using UnityEngine;

namespace UnityMCP.Tests
{
    public class ProjectPathResolverTests
    {
        private string _tempRoot;

        [SetUp]
        public void SetUp()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), "UnityMCPTests_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempRoot);
        }

        [TearDown]
        public void TearDown()
        {
            try
            {
                if (Directory.Exists(_tempRoot))
                    Directory.Delete(_tempRoot, true);
            }
            catch (IOException)
            {
            }
        }

        [Test]
        public void ParentTraversal_EscapingRoot_IsRejected()
        {
            var ok = ProjectPathResolver.TryResolveUnderRoot(
                _tempRoot, "../escape.txt", false, out var fullPath, out var error);

            Assert.IsFalse(ok);
            Assert.IsNull(fullPath);
            Assert.IsNotNull(error);
        }

        [Test]
        public void DeepParentTraversal_EscapingRoot_IsRejected()
        {
            var ok = ProjectPathResolver.TryResolveUnderRoot(
                _tempRoot, "sub/../../escape.txt", false, out var fullPath, out var error);

            Assert.IsFalse(ok);
            Assert.IsNull(fullPath);
            Assert.IsNotNull(error);
        }

        [Test]
        public void RootedPath_IsRejected()
        {
            var rooted = Application.platform == RuntimePlatform.WindowsEditor
                ? "C:\\Windows\\System32"
                : "/etc/passwd";

            var ok = ProjectPathResolver.TryResolveUnderRoot(
                _tempRoot, rooted, false, out var fullPath, out var error);

            Assert.IsFalse(ok);
            Assert.IsNull(fullPath);
            StringAssert.Contains("relative", error);
        }

        [Test]
        public void PathWithNulCharacter_IsRejected()
        {
            var ok = ProjectPathResolver.TryResolveUnderRoot(
                _tempRoot, "foo\0bar", false, out var fullPath, out var error);

            Assert.IsFalse(ok);
            Assert.IsNull(fullPath);
            StringAssert.Contains("NUL", error);
        }

        [Test]
        public void NullPath_IsRejected()
        {
            var ok = ProjectPathResolver.TryResolveUnderRoot(
                _tempRoot, null, true, out var fullPath, out var error);

            Assert.IsFalse(ok);
            Assert.IsNull(fullPath);
            Assert.IsNotNull(error);
        }

        [Test]
        public void EmptyPath_WithAllowRoot_ResolvesToRoot()
        {
            var ok = ProjectPathResolver.TryResolveUnderRoot(
                _tempRoot, "", true, out var fullPath, out var error);

            Assert.IsTrue(ok, error);
            Assert.AreEqual(Path.GetFullPath(_tempRoot), fullPath);
        }

        [Test]
        public void EmptyPath_WithoutAllowRoot_IsRejected()
        {
            var ok = ProjectPathResolver.TryResolveUnderRoot(
                _tempRoot, "", false, out var fullPath, out var error);

            Assert.IsFalse(ok);
            Assert.IsNull(fullPath);
            Assert.IsNotNull(error);
        }

        [Test]
        public void DotPath_ResolvingToRoot_HonorsAllowRoot()
        {
            var okDenied = ProjectPathResolver.TryResolveUnderRoot(
                _tempRoot, ".", false, out var deniedPath, out var deniedError);
            Assert.IsFalse(okDenied);
            Assert.IsNull(deniedPath);
            Assert.IsNotNull(deniedError);

            var okAllowed = ProjectPathResolver.TryResolveUnderRoot(
                _tempRoot, ".", true, out var allowedPath, out var allowedError);
            Assert.IsTrue(okAllowed, allowedError);
            Assert.AreEqual(Path.GetFullPath(_tempRoot), allowedPath);
        }

        [Test]
        public void SiblingDirectoryWithRootPrefix_IsRejected()
        {
            // root ".../x/Assets" must not admit ".../x/AssetsEvil/file".
            var root = Path.Combine(_tempRoot, "Assets");
            var evil = Path.Combine(_tempRoot, "AssetsEvil");
            Directory.CreateDirectory(root);
            Directory.CreateDirectory(evil);
            File.WriteAllText(Path.Combine(evil, "file.txt"), "evil");

            var ok = ProjectPathResolver.TryResolveUnderRoot(
                root, "../AssetsEvil/file.txt", false, out var fullPath, out var error);

            Assert.IsFalse(ok);
            Assert.IsNull(fullPath);
            Assert.IsNotNull(error);
        }

        [Test]
        public void ForwardSlashSeparators_ResolveOnAllPlatforms()
        {
            Directory.CreateDirectory(Path.Combine(_tempRoot, "sub"));

            var ok = ProjectPathResolver.TryResolveUnderRoot(
                _tempRoot, "sub/file.txt", false, out var fullPath, out var error);

            Assert.IsTrue(ok, error);
            Assert.AreEqual(Path.GetFullPath(Path.Combine(_tempRoot, "sub", "file.txt")), fullPath);
        }

        [Test]
        public void MixedSeparators_ResolveOnWindows()
        {
            if (Application.platform != RuntimePlatform.WindowsEditor)
                Assert.Ignore("Backslash is a valid file-name character outside Windows.");

            Directory.CreateDirectory(Path.Combine(_tempRoot, "sub", "dir"));

            var ok = ProjectPathResolver.TryResolveUnderRoot(
                _tempRoot, "sub\\dir/file.txt", false, out var fullPath, out var error);

            Assert.IsTrue(ok, error);
            Assert.AreEqual(Path.GetFullPath(Path.Combine(_tempRoot, "sub", "dir", "file.txt")), fullPath);
        }

        [Test]
        public void MixedSeparatorTraversal_IsRejectedOnWindows()
        {
            if (Application.platform != RuntimePlatform.WindowsEditor)
                Assert.Ignore("Backslash is a valid file-name character outside Windows.");

            var ok = ProjectPathResolver.TryResolveUnderRoot(
                _tempRoot, "sub\\..\\..\\escape.txt", false, out var fullPath, out var error);

            Assert.IsFalse(ok);
            Assert.IsNull(fullPath);
            Assert.IsNotNull(error);
        }

        [Test]
        public void ToAssetPath_AssetsRoot_ReturnsAssets()
        {
            var assetsRoot = Path.GetFullPath(Application.dataPath);

            Assert.AreEqual("Assets", ProjectPathResolver.ToAssetPath(assetsRoot));
        }

        [Test]
        public void ToAssetPath_NestedPath_UsesForwardSlashes()
        {
            var assetsRoot = Path.GetFullPath(Application.dataPath);
            var nested = Path.Combine(assetsRoot, "Sub", "Thing.cs");

            Assert.AreEqual("Assets/Sub/Thing.cs", ProjectPathResolver.ToAssetPath(nested));
        }

        [Test]
        public void GetFilesUnderRoot_SkipsSymlinkedDirectories()
        {
            if (Application.platform == RuntimePlatform.WindowsEditor)
                Assert.Ignore("Creating symlinks on Windows requires elevated privileges.");

            var inside = Path.Combine(_tempRoot, "inside");
            Directory.CreateDirectory(inside);
            File.WriteAllText(Path.Combine(inside, "real.txt"), "real");

            var outside = Path.Combine(Path.GetTempPath(), "UnityMCPTests_outside_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(outside);
            try
            {
                File.WriteAllText(Path.Combine(outside, "leaked.txt"), "leaked");

                var linkPath = Path.Combine(_tempRoot, "link");
                if (!TryCreateSymlink(outside, linkPath))
                    Assert.Ignore("Unable to create a symbolic link on this platform.");

                var files = ProjectPathResolver.GetFilesUnderRoot(_tempRoot, "*.txt");

                Assert.AreEqual(1, files.Count, "expected only the real file: " + string.Join(", ", files));
                StringAssert.EndsWith("real.txt", files[0]);
                Assert.IsFalse(files.Any(f => f.Contains("leaked")), "symlinked file must not be listed");
            }
            finally
            {
                try { Directory.Delete(outside, true); } catch (IOException) { }
            }
        }

        private static bool TryCreateSymlink(string target, string linkPath)
        {
            try
            {
                var startInfo = new ProcessStartInfo
                {
                    FileName = "/bin/ln",
                    Arguments = "-s \"" + target + "\" \"" + linkPath + "\"",
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                using (var process = Process.Start(startInfo))
                {
                    if (process == null) return false;
                    process.WaitForExit(5000);
                    return process.HasExited && process.ExitCode == 0 && Directory.Exists(linkPath);
                }
            }
            catch (Exception)
            {
                return false;
            }
        }
    }
}

#endif
