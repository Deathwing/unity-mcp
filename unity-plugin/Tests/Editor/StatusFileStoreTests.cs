// StatusFileStoreTests — the Temp/UnityMCP status files behind the async
// trigger→status pattern (tests, builds, platform switches).

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

using NUnit.Framework;

using UnityMCP;

namespace UnityMCP.Tests
{
    public class StatusFileStoreTests
    {
        private string _originalDir;
        private string _tempDir;

        [SetUp]
        public void SetUp()
        {
            _originalDir = StatusFileStore.Directory;
            _tempDir = Path.Combine(Path.GetTempPath(), "UnityMCPTests_status_" + Guid.NewGuid().ToString("N"));
            StatusFileStore.Directory = _tempDir;
        }

        [TearDown]
        public void TearDown()
        {
            StatusFileStore.Directory = _originalDir;
            try
            {
                if (Directory.Exists(_tempDir))
                    Directory.Delete(_tempDir, true);
            }
            catch (IOException) { }
        }

        [Test]
        public void Write_ThenRead_RoundTrips()
        {
            var ok = StatusFileStore.Write("t", new Dictionary<string, object>
            {
                { "status", "running" },
                { "count", 42L },
                { "ratio", 0.5 },
                { "flag", true },
                { "list", new List<object> { "a", "b" } },
                { "nested", new Dictionary<string, object> { { "k", "v" } } }
            });
            Assert.IsTrue(ok);

            var read = StatusFileStore.Read("t");
            Assert.IsNotNull(read);
            Assert.AreEqual("running", read["status"]);
            Assert.AreEqual(42L, Convert.ToInt64(read["count"]));
            Assert.AreEqual(0.5, Convert.ToDouble(read["ratio"]), 1e-9);
            Assert.AreEqual(true, read["flag"]);
            CollectionAssert.AreEqual(new object[] { "a", "b" }, (List<object>)read["list"]);
            Assert.AreEqual("v", ((Dictionary<string, object>)read["nested"])["k"]);
        }

        [Test]
        public void Write_CreatesTheDirectory_AndTheFileLivesUnderIt()
        {
            Assert.IsFalse(Directory.Exists(_tempDir));
            StatusFileStore.Write("t", new Dictionary<string, object> { { "a", 1L } });
            Assert.IsTrue(File.Exists(StatusFileStore.PathFor("t")));
            StringAssert.StartsWith(_tempDir, StatusFileStore.PathFor("t"));
        }

        [Test]
        public void Update_MergesIntoExistingFields()
        {
            StatusFileStore.Write("t", new Dictionary<string, object> { { "a", 1L }, { "b", 2L } });
            Assert.IsTrue(StatusFileStore.Update("t", new Dictionary<string, object> { { "b", 3L }, { "c", 4L } }));

            var read = StatusFileStore.Read("t");
            Assert.AreEqual(1L, Convert.ToInt64(read["a"]));
            Assert.AreEqual(3L, Convert.ToInt64(read["b"]));
            Assert.AreEqual(4L, Convert.ToInt64(read["c"]));
        }

        [Test]
        public void Update_CreatesTheFileWhenMissing()
        {
            Assert.IsTrue(StatusFileStore.Update("fresh", new Dictionary<string, object> { { "a", "x" } }));
            Assert.AreEqual("x", StatusFileStore.Read("fresh")["a"]);
        }

        [Test]
        public void Read_Missing_IsNull()
        {
            Assert.IsNull(StatusFileStore.Read("nope"));
        }

        [Test]
        public void Read_Malformed_IsNull()
        {
            Directory.CreateDirectory(_tempDir);
            File.WriteAllText(StatusFileStore.PathFor("bad"), "{not json");
            Assert.IsNull(StatusFileStore.Read("bad"));

            File.WriteAllText(StatusFileStore.PathFor("array"), "[1, 2]");
            Assert.IsNull(StatusFileStore.Read("array"), "a JSON array is not a status record");
        }

        [Test]
        public void Delete_RemovesTheFile_AndReportsWhetherItExisted()
        {
            StatusFileStore.Write("t", new Dictionary<string, object> { { "a", 1L } });
            Assert.IsTrue(StatusFileStore.Delete("t"));
            Assert.IsFalse(File.Exists(StatusFileStore.PathFor("t")));
            Assert.IsNull(StatusFileStore.Read("t"));
            Assert.IsFalse(StatusFileStore.Delete("t"));
        }

        [Test]
        public void Write_ReplacesAtomically_LeavingNoTmpFile()
        {
            StatusFileStore.Write("t", new Dictionary<string, object> { { "v", 1L } });
            StatusFileStore.Write("t", new Dictionary<string, object> { { "v", 2L } });

            Assert.AreEqual(2L, Convert.ToInt64(StatusFileStore.Read("t")["v"]));
            var leftovers = Directory.GetFiles(_tempDir).Where(f => f.EndsWith(".tmp", StringComparison.Ordinal)).ToList();
            Assert.IsEmpty(leftovers);
            Assert.AreEqual(1, Directory.GetFiles(_tempDir).Length);
        }

        [Test]
        public void Write_InterruptedBeforeTheSwap_KeepsThePreviousFile()
        {
            // A crash / thread abort mid-write must never lose a detached
            // job's file (that reads JOB_NOT_FOUND and the job never resumes).
            StatusFileStore.Write("t", new Dictionary<string, object> { { "v", 1L } });
            StatusFileStore.BeforeSwapForTests = () => throw new IOException("simulated crash");
            try
            {
                Assert.IsFalse(StatusFileStore.Write("t", new Dictionary<string, object> { { "v", 2L } }));
            }
            finally { StatusFileStore.BeforeSwapForTests = null; }
            Assert.AreEqual(1L, Convert.ToInt64(StatusFileStore.Read("t")["v"]), "the old content survives until the swap");

            // The next write replaces it (and the stale .tmp) normally.
            Assert.IsTrue(StatusFileStore.Write("t", new Dictionary<string, object> { { "v", 3L } }));
            Assert.AreEqual(3L, Convert.ToInt64(StatusFileStore.Read("t")["v"]));
            Assert.AreEqual(1, Directory.GetFiles(_tempDir).Length);
        }

        [Test]
        public void PathFor_SanitizesPathSeparators()
        {
            var path = StatusFileStore.PathFor("a/b\\c");
            Assert.AreEqual(_tempDir, Path.GetDirectoryName(path));
            Assert.AreEqual("a_b_c.json", Path.GetFileName(path));
        }
    }
}
