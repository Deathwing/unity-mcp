// TestRunCancelTests — run_tests cancel uses TestRunnerApi.CancelTestRun(guid)
// (Test Framework 1.3+; CancelAllTestRuns never shipped), with the job guid
// remembered per runId in SessionState.

#if UNITY_EDITOR

using System.Collections;
using System.Collections.Generic;
using System.Linq;

using NUnit.Framework;

using UnityEditor.TestTools.TestRunner.Api;
using TestMode = UnityEditor.TestTools.TestRunner.Api.TestMode;

using UnityEngine;
using UnityEngine.TestTools;

namespace UnityMCP.Tests
{
    public class TestRunCancelTests
    {
        [TestCase(null, null, 1, 2)]
        [TestCase("filter", "UnityMCP.Editor.Tests", 3, 0)]
        [TestCase("exactNames", "Own.A", 3, 0)]
        public void OwnTests_AreLeftOutOnlyWithoutAFilter(string key, string value, int left, int skipped)
        {
            var args = new Dictionary<string, object>();
            if (key != null)
                args[key] = key == "exactNames" ? new[] { value } : (object)value;

            var leaves = new List<TestRunTools.LeafInfo>
            {
                new TestRunTools.LeafInfo { FullName = "Own.A", Assembly = "UnityMCP.Editor.Tests" },
                new TestRunTools.LeafInfo { FullName = "Own.B", Assembly = "unitymcp.editor.tests" },
                new TestRunTools.LeafInfo { FullName = "Game.A", Assembly = "Game.UnityMCP.Editor.Tests" },
            };
            var spec = TestRunTools.FilterSpec.From(args);
            spec.SkipOwnTests(leaves);
            var described = new Dictionary<string, object>();
            spec.Describe(described);

            Assert.AreEqual(left, leaves.Count);
            Assert.AreEqual(skipped, described.TryGetValue("skippedOwnTests", out var count) ? count : 0);
        }

        [Test]
        public void UnfilteredExecution_ExcludesThePackageTestEvenWhenFullNamesCollide()
        {
            var root = new NUnit.Framework.Internal.TestSuite("Root");
            root.Properties.Set("EditorOnly", true);
            NUnit.Framework.Internal.TestMethod AddMethod(System.Type type, string name)
            {
                var fixture = new NUnit.Framework.Internal.TestFixture(new NUnit.Framework.Internal.TypeWrapper(type));
                root.Add(fixture);
                var method = new NUnit.Framework.Internal.TestMethod(new NUnit.Framework.Internal.MethodWrapper(type, name), fixture);
                fixture.Add(method);
                return method;
            }

            var packageType = typeof(ExplicitSampleFixture);
            var packageAssembly = packageType.Assembly.GetName().Name;
            Assert.AreEqual("UnityMCP.Editor.Tests", packageAssembly);
            var packageTest = AddMethod(packageType, nameof(ExplicitSampleFixture.Kept));

            // Use an existing type from another assembly and give its test node the package test's full name.
            var projectType = typeof(object);
            var projectAssembly = projectType.Assembly.GetName().Name;
            var projectTest = AddMethod(projectType, nameof(object.ToString));
            projectTest.FullName = packageTest.FullName;
            var names = new[] { packageTest.FullName };
            var unrestricted = BuildNUnitFilter(new Filter { testMode = TestMode.EditMode, testNames = names });
            Assert.IsTrue(unrestricted.Pass(packageTest));
            Assert.IsTrue(unrestricted.Pass(projectTest));

            var spec = TestRunTools.FilterSpec.From(new Dictionary<string, object>());
            var leaves = new List<TestRunTools.LeafInfo>
            {
                Leaf(packageTest.FullName, packageAssembly, null),
                Leaf(projectTest.FullName, projectAssembly, null),
            };
            spec.SkipOwnTests(leaves);
            CollectionAssert.AreEqual(new[] { projectAssembly }, leaves.Select(leaf => leaf.Assembly));
            Assert.IsNull(spec.UnsafeSelectionError(leaves));

            var filter = BuildNUnitFilter(spec.ExecutionFilters(TestMode.EditMode, leaves, names));
            Assert.IsTrue(filter.Pass(projectTest));
            Assert.IsFalse(filter.Pass(packageTest));
        }

        [Test]
        public void UnfilteredExecution_PreservesNameAndCategoryExclusions()
        {
            var spec = TestRunTools.FilterSpec.From(new Dictionary<string, object>
            {
                { "excludeNames", new[] { "Game.Named" } },
                { "excludeCategories", new[] { "Slow" } },
            });
            var leaves = new List<TestRunTools.LeafInfo>();
            spec.Select(Leaf("Game.Kept", "Game.Tests", null), true, leaves);
            spec.Select(Leaf("Game.Named", "Game.Tests", null), true, leaves);
            spec.Select(Leaf("Game.Categorized", "Game.Tests", null, "Slow"), true, leaves);
            spec.Select(Leaf("Package.Kept", "UnityMCP.Editor.Tests", null), true, leaves);
            spec.SkipOwnTests(leaves);

            Assert.IsNull(spec.UnmatchedExclusionError("edit"));
            Assert.IsNull(spec.UnsafeSelectionError(leaves));
            Assert.AreEqual(2, spec.ExcludedCount);
            CollectionAssert.AreEqual(new[] { "Game.Named", "Game.Categorized" }, (string[])spec.ExcludedReport()["tests"]);
            var names = leaves.Select(leaf => leaf.FullName).ToArray();
            CollectionAssert.AreEqual(new[] { "Game.Kept" }, names);
            var filters = spec.ExecutionFilters(TestMode.EditMode, leaves, names);
            Assert.AreEqual(1, filters.Length);
            CollectionAssert.AreEqual(new[] { "Game.Tests" }, filters[0].assemblyNames);
            CollectionAssert.AreEqual(names, filters[0].testNames);
        }

        [Test]
        public void ExactNames_SelectLiteralLeavesAcrossFixturesAndAssemblies()
        {
            const string parameterized = "First.Fixture.Case(\"a.[b]+\")";
            const string other = "Second.Fixture.Other";
            var spec = TestRunTools.FilterSpec.From(new Dictionary<string, object>
            {
                { "exactNames", new[] { parameterized, other, parameterized } }
            });
            var candidates = new[]
            {
                new TestRunTools.LeafInfo { FullName = parameterized, Assembly = "First" },
                new TestRunTools.LeafInfo { FullName = other, Assembly = "Second" },
                new TestRunTools.LeafInfo { FullName = other + "Extra", Assembly = "Second" },
                new TestRunTools.LeafInfo { FullName = other.ToLowerInvariant(), Assembly = "Second" }
            };
            var selected = candidates.Where(spec.Matches).ToList();
            Assert.IsNull(spec.Error);
            Assert.IsNull(spec.UnmatchedError(selected));
            Assert.AreEqual(2, selected.Count);
            var filters = spec.ExecutionFilters(TestMode.EditMode, selected, selected.Select(l => l.FullName).ToArray());
            Assert.AreEqual(2, filters.Length);
            CollectionAssert.AreEqual(new[] { "First" }, filters[0].assemblyNames);
            CollectionAssert.AreEqual(new[] { parameterized }, filters[0].testNames);
            CollectionAssert.AreEqual(new[] { "Second" }, filters[1].assemblyNames);
            CollectionAssert.AreEqual(new[] { other }, filters[1].testNames);
        }

        [Test]
        public void ExactNames_LeadingBangMatchesOnlyLiteralFullNamesInItsAssembly()
        {
            const string bang = "!First.Fixture.Case(\"a.[b]+\")";
            const string other = "Second.Fixture.Case";
            var names = new[] { bang, other };
            var spec = TestRunTools.FilterSpec.From(new Dictionary<string, object> { { "exactNames", names } });
            var leaves = names.Select(name => new TestRunTools.LeafInfo { FullName = name, Assembly = "Tests" }).ToList();
            var filter = spec.ExecutionFilters(TestMode.EditMode, leaves, names).Single();
            Assert.IsNull(filter.testNames);
            CollectionAssert.AreEqual(new[] { "Tests" }, filter.assemblyNames);
            foreach (var candidate in new[] { bang, other, bang.Substring(1), other + "Extra", other + "\n" })
            {
                bool matches = filter.groupNames.Any(pattern =>
                    System.Text.RegularExpressions.Regex.IsMatch(candidate, pattern));
                Assert.AreEqual(names.Contains(candidate), matches, candidate);
            }
        }

        [Test]
        public void ExactNames_RefuseSameAssemblyCollisionsButAllowOtherAssemblies()
        {
            const string name = "Fixture.Duplicate";
            var spec = TestRunTools.FilterSpec.From(new Dictionary<string, object>
            {
                { "exactNames", new[] { name } }, { "filterType", "category" }, { "filter", "Wanted" }
            });
            var first = new TestRunTools.LeafInfo { FullName = name, Assembly = "First", Categories = new List<string> { "Wanted" } };
            var second = new TestRunTools.LeafInfo { FullName = name, Assembly = "Second", Categories = new List<string> { "Wanted" } };
            var selected = new List<TestRunTools.LeafInfo> { first, second };
            Assert.IsNull(spec.UnsafeSelectionError(selected));
            spec.RecordNonSelectable("Other", name);
            Assert.IsNull(spec.UnsafeSelectionError(selected));
            // A suite or a category-excluded duplicate in First would match the same UTF filter.
            spec.RecordNonSelectable("First", name);
            var error = (Dictionary<string, object>)spec.UnsafeSelectionError(selected);
            CollectionAssert.AreEqual(new[] { name }, (string[])error["ambiguousNames"]);
            Assert.IsNull(spec.UnsafeSelectionError(new List<TestRunTools.LeafInfo> { second }));
            second.Assembly = "!Second";
            Assert.IsNotNull(spec.UnsafeSelectionError(new List<TestRunTools.LeafInfo> { second }));
        }

        [Test]
        public void ExactNames_ReportEveryUnmatchedNameBeforeExecution()
        {
            var spec = TestRunTools.FilterSpec.From(new Dictionary<string, object>
            {
                { "exactNames", new[] { "Fixture.Keep", "Fixture.Excluded", "Fixture.Missing" } },
                { "filterType", "assembly" }, { "filter", "Wanted" }
            });
            var leaves = new[]
            {
                new TestRunTools.LeafInfo { FullName = "Fixture.Keep", Assembly = "Wanted" },
                new TestRunTools.LeafInfo { FullName = "Fixture.Excluded", Assembly = "Other" }
            };
            var error = (Dictionary<string, object>)spec.UnmatchedError(leaves.Where(spec.Matches).ToList());
            Assert.AreEqual(ToolErrorCodes.InvalidArgs, error["code"]);
            CollectionAssert.AreEquivalent(new[] { "Fixture.Excluded", "Fixture.Missing" }, (string[])error["unmatchedNames"]);
        }

        [Test]
        public void ExactNames_InvalidSelectionsCannotStartAnUnfilteredRun()
        {
            foreach (var value in new object[] { null, "Fixture.Test", new object[0], new object[] { " " }, new object[] { "Fixture.Test", 3 } })
            {
                var result = (Dictionary<string, object>)TestRunTools.RunTests(new Dictionary<string, object>
                {
                    { "action", "run" }, { "exactNames", value }
                });
                Assert.AreEqual(ToolErrorCodes.InvalidArgs, result["code"]);
            }
        }

        // ── excludeNames / excludeCategories ─────────────────────────

        private static TestRunTools.LeafInfo Leaf(string fullName, string assembly, string[] suites, params string[] categories) =>
            new TestRunTools.LeafInfo
            {
                FullName = fullName,
                Assembly = assembly,
                Suites = new List<string>(suites ?? new string[0]),
                Categories = new List<string>(categories)
            };

        private static readonly string[] SuitesOfA = { "Game", "Game.Tests", "Game.Tests.A" };

        [Test]
        public void Exclusions_DropLeavesByNameFixtureParameterizedTestNamespaceAndCategory()
        {
            var spec = TestRunTools.FilterSpec.From(new Dictionary<string, object>
            {
                { "excludeNames", new object[] { "Game.Tests.A.Leaf", "Game.Tests.B", "Game.Tests.A.Case", "Game.Other" } },
                { "excludeCategories", new object[] { "writesassets" } }
            });
            Assert.IsNull(spec.Error);
            var leaves = new[]
            {
                Leaf("Game.Tests.A.Leaf", "Tests", SuitesOfA),
                Leaf("Game.Tests.A.Kept", "Tests", SuitesOfA, "Uncategorized"),
                Leaf("Game.Tests.A.Case(1)", "Tests", SuitesOfA.Concat(new[] { "Game.Tests.A.Case" }).ToArray()),
                Leaf("Game.Tests.A.Case(2)", "Tests", SuitesOfA.Concat(new[] { "Game.Tests.A.Case" }).ToArray()),
                Leaf("Game.Tests.B.Any", "Tests", new[] { "Game", "Game.Tests", "Game.Tests.B" }),
                // A fixture's category reaches its leaves through the Test Framework's inherited categories.
                Leaf("Game.Tests.C.Writes", "Tests", new[] { "Game", "Game.Tests", "Game.Tests.C" }, "WritesAssets"),
                // A namespace entry matches only through the suites above the leaf.
                Leaf("Game.Other.Deep.Fixture.Test", "Tests", new[] { "Game", "Game.Other", "Game.Other.Deep", "Game.Other.Deep.Fixture" }),
                Leaf("Game.Tests.A.Leafy", "Tests", SuitesOfA)
            };
            var kept = new List<TestRunTools.LeafInfo>();
            foreach (var leaf in leaves) spec.Select(leaf, true, kept);

            CollectionAssert.AreEqual(new[] { "Game.Tests.A.Kept", "Game.Tests.A.Leafy" }, kept.Select(l => l.FullName).ToArray(),
                "excludeNames entries are full names, not prefixes");
            Assert.IsNull(spec.UnmatchedExclusionError("edit"));
            Assert.AreEqual(6, spec.ExcludedCount);
            var described = new Dictionary<string, object>();
            spec.Describe(described);
            CollectionAssert.AreEquivalent(new[] { "Game.Tests.A.Leaf", "Game.Tests.B", "Game.Tests.A.Case", "Game.Other" }, (string[])described["excludeNames"]);
            CollectionAssert.AreEqual(new[] { "writesassets" }, (string[])described["excludeCategories"]);
            var excluded = (Dictionary<string, object>)described["excluded"];
            Assert.AreEqual(6, excluded["count"]);
            CollectionAssert.AreEqual(new[]
            {
                "Game.Tests.A.Leaf", "Game.Tests.A.Case(1)", "Game.Tests.A.Case(2)", "Game.Tests.B.Any",
                "Game.Tests.C.Writes", "Game.Other.Deep.Fixture.Test"
            }, (string[])excluded["tests"], "in tree order");
            Assert.IsFalse(excluded.ContainsKey("testsOmitted"));
        }

        [Test]
        public void Exclusions_UnmatchedEntriesRefuseBeforeExecution()
        {
            var spec = TestRunTools.FilterSpec.From(new Dictionary<string, object>
            {
                { "filter", "Wanted" },
                { "excludeNames", new object[] { "Game.Tests.Missing", "Game.Other.Fixture.Test", "Game.Explicit.Test", "game.wanted.fixture.slow" } },
                { "excludeCategories", new object[] { "NoSuchCategory", "Outside" } }
            });
            var kept = new List<TestRunTools.LeafInfo>();
            spec.Select(Leaf("Game.Wanted.Fixture.Slow", "Tests", new[] { "Game", "Game.Wanted", "Game.Wanted.Fixture" }), true, kept);
            // Outside the filter, or explicit without includeExplicit: not selected, but the entries still name real tests.
            spec.Select(Leaf("Game.Other.Fixture.Test", "Tests", new[] { "Game", "Game.Other", "Game.Other.Fixture" }, "Outside"), true, kept);
            spec.Select(Leaf("Game.Explicit.Test", "Tests", new[] { "Game", "Game.Explicit" }), false, kept);

            Assert.AreEqual(1, kept.Count, "excludeNames is case-sensitive");
            Assert.AreEqual(0, spec.ExcludedCount, "only selected tests count as excluded");
            var error = (Dictionary<string, object>)spec.UnmatchedExclusionError("edit");
            Assert.AreEqual(ToolErrorCodes.InvalidArgs, error["code"]);
            StringAssert.Contains("edit", (string)error["error"]);
            CollectionAssert.AreEquivalent(new[] { "Game.Tests.Missing", "game.wanted.fixture.slow" }, (string[])error["unmatchedExcludeNames"]);
            CollectionAssert.AreEquivalent(new[] { "NoSuchCategory" }, (string[])error["unmatchedExcludeCategories"]);
        }

        [Test]
        public void Exclusions_InvalidValuesCannotStartARun()
        {
            foreach (var key in new[] { "excludeNames", "excludeCategories" })
            foreach (var value in new object[] { null, "Fixture.Test", new object[0], new object[] { " " }, new object[] { "Fixture.Test", 3 } })
            {
                var result = (Dictionary<string, object>)TestRunTools.RunTests(new Dictionary<string, object>
                {
                    { "action", "run" }, { key, value }
                });
                Assert.AreEqual(ToolErrorCodes.InvalidArgs, result["code"], key + " " + MiniJSON.Serialize(value));
                StringAssert.Contains(key, (string)result["error"]);
            }
        }

        [Test]
        public void Exclusions_ExecutionFiltersNameOnlyTheKeptLeavesPerAssembly()
        {
            var spec = TestRunTools.FilterSpec.From(new Dictionary<string, object> { { "excludeCategories", new object[] { "Slow" } } });
            var kept = new List<TestRunTools.LeafInfo>();
            foreach (var leaf in new[]
            {
                Leaf("A.Keep", "First", null),
                Leaf("A.Slow", "First", null, "Slow"),
                Leaf("!Bang.Slow", "First", null, "Slow"),
                Leaf("B.Keep", "Second", null),
                Leaf("!C.Keep", "Third", null),
                Leaf("C.Slow", "Third", null, "Slow"),
                Leaf("D.Slow", "Fourth", null, "Slow")
            }) spec.Select(leaf, true, kept);
            Assert.IsNull(spec.UnsafeSelectionError(kept));

            var filters = spec.ExecutionFilters(TestMode.EditMode, kept, kept.Select(l => l.FullName).ToArray());
            Assert.AreEqual(3, filters.Length, "an assembly whose tests are all excluded gets no filter");
            CollectionAssert.AreEqual(new[] { "First" }, filters[0].assemblyNames);
            CollectionAssert.AreEqual(new[] { "A.Keep" }, filters[0].testNames, "no negation: it would stop explicit tests from running");
            Assert.IsNull(filters[0].groupNames);
            CollectionAssert.AreEqual(new[] { "Second" }, filters[1].assemblyNames);
            CollectionAssert.AreEqual(new[] { "B.Keep" }, filters[1].testNames);
            CollectionAssert.AreEqual(new[] { "Third" }, filters[2].assemblyNames);
            Assert.IsNull(filters[2].testNames);
            Assert.AreEqual(1, filters[2].groupNames.Length);
            Assert.IsTrue(System.Text.RegularExpressions.Regex.IsMatch("!C.Keep", filters[2].groupNames[0]));
            Assert.IsFalse(System.Text.RegularExpressions.Regex.IsMatch("C.Slow", filters[2].groupNames[0]));
        }

        // Plain classes without NUnit attributes, so the Test Framework does not discover them: the test below builds
        // their NUnit test tree itself.
        private sealed class ExplicitSampleFixture
        {
            public void Kept() { }
            public void Slow() { }
            public void Manual() { }
        }

        private sealed class ExplicitSampleSuite
        {
            public void A() { }
            public void B() { }
        }

        private static NUnit.Framework.Interfaces.ITestFilter BuildNUnitFilter(params Filter[] filters)
        {
            // The NUnit filter the Test Framework builds from the run's filters (internal in Test Framework 1.1 to 1.8).
            var build = typeof(ExecutionSettings).GetMethod("BuildNUnitFilter",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic,
                null, System.Type.EmptyTypes, null);
            if (build == null) Assert.Ignore("This Test Framework version has no ExecutionSettings.BuildNUnitFilter.");
            return (NUnit.Framework.Interfaces.ITestFilter)build.Invoke(new ExecutionSettings(filters), null);
        }

        [Test]
        public void Exclusions_KeptExplicitTestsStillRunWithIncludeExplicit()
        {
            var root = new NUnit.Framework.Internal.TestSuite("Root");
            root.Properties.Set("EditorOnly", true); // what the Test Framework sets on an EditMode assembly
            var fixture = new NUnit.Framework.Internal.TestFixture(new NUnit.Framework.Internal.TypeWrapper(typeof(ExplicitSampleFixture)));
            var explicitFixture = new NUnit.Framework.Internal.TestFixture(new NUnit.Framework.Internal.TypeWrapper(typeof(ExplicitSampleSuite)));
            explicitFixture.RunState = NUnit.Framework.Interfaces.RunState.Explicit;
            root.Add(fixture);
            root.Add(explicitFixture);
            NUnit.Framework.Internal.TestMethod AddMethod(NUnit.Framework.Internal.TestSuite suite, System.Type type, string name)
            {
                var method = new NUnit.Framework.Internal.TestMethod(new NUnit.Framework.Internal.MethodWrapper(type, name), suite);
                suite.Add(method);
                return method;
            }
            var keep = AddMethod(fixture, typeof(ExplicitSampleFixture), nameof(ExplicitSampleFixture.Kept));
            var slow = AddMethod(fixture, typeof(ExplicitSampleFixture), nameof(ExplicitSampleFixture.Slow));
            var manual = AddMethod(fixture, typeof(ExplicitSampleFixture), nameof(ExplicitSampleFixture.Manual));
            manual.RunState = NUnit.Framework.Interfaces.RunState.Explicit;
            var a = AddMethod(explicitFixture, typeof(ExplicitSampleSuite), nameof(ExplicitSampleSuite.A));
            var b = AddMethod(explicitFixture, typeof(ExplicitSampleSuite), nameof(ExplicitSampleSuite.B));

            // includeExplicit:true with an exclusion in the same assembly: both kinds of explicit test are kept.
            var assembly = typeof(ExplicitSampleFixture).Assembly.GetName().Name;
            var spec = TestRunTools.FilterSpec.From(new Dictionary<string, object>
            {
                { "excludeNames", new object[] { b.FullName } }, { "excludeCategories", new object[] { "Slow" } }
            });
            var kept = new List<TestRunTools.LeafInfo>();
            spec.Select(Leaf(keep.FullName, assembly, new[] { fixture.FullName }), true, kept);
            spec.Select(Leaf(slow.FullName, assembly, new[] { fixture.FullName }, "Slow"), true, kept);
            spec.Select(Leaf(manual.FullName, assembly, new[] { fixture.FullName }), true, kept);
            spec.Select(Leaf(a.FullName, assembly, new[] { explicitFixture.FullName }), true, kept);
            spec.Select(Leaf(b.FullName, assembly, new[] { explicitFixture.FullName }), true, kept);
            CollectionAssert.AreEqual(new[] { keep.FullName, manual.FullName, a.FullName }, kept.Select(l => l.FullName).ToArray());
            Assert.IsNull(spec.UnsafeSelectionError(kept));

            var filters = spec.ExecutionFilters(TestMode.EditMode, kept, kept.Select(l => l.FullName).ToArray());
            var filter = BuildNUnitFilter(filters);

            // The Test Framework runs an [Explicit] test or fixture only when the filter matches it explicitly.
            Assert.IsTrue(filter.IsExplicitMatch(manual), "a kept [Explicit] test");
            Assert.IsTrue(filter.IsExplicitMatch(explicitFixture), "the [Explicit] fixture of a kept test");
            Assert.IsTrue(filter.IsExplicitMatch(a));
            Assert.IsTrue(filter.Pass(keep));
            Assert.IsFalse(filter.Pass(slow), "left out by category");
            Assert.IsFalse(filter.Pass(b), "left out by name");
        }

        [Test]
        public void Exclusions_RefuseAKeptLeafThatSharesAnExcludedName()
        {
            var spec = TestRunTools.FilterSpec.From(new Dictionary<string, object> { { "excludeCategories", new object[] { "Slow" } } });
            var kept = new List<TestRunTools.LeafInfo>();
            foreach (var leaf in new[]
            {
                // Duplicates differ only by the suffix the Test Framework adds; its name filter sees one name.
                Leaf("Fixture.T(a GeneratedTestCase1)", "First", null),
                Leaf("Fixture.T(a GeneratedTestCase2)", "First", null, "Slow"),
                Leaf("Fixture.T(a)", "Second", null),
                // A plain overload kept under the name of the parameterized test whose case was left out: its name
                // would select that test's cases too.
                Leaf("Fixture.U", "First", null),
                Leaf("Fixture.U(1)", "First", new[] { "Fixture", "Fixture.U" }, "Slow"),
                // The other way round is safe: a case's name selects only that case.
                Leaf("Fixture.W", "First", null, "Slow"),
                Leaf("Fixture.W(1)", "First", new[] { "Fixture", "Fixture.W" }),
                Leaf("Fixture.V", "First", null)
            }) spec.Select(leaf, true, kept);

            var error = (Dictionary<string, object>)spec.UnsafeSelectionError(kept);
            Assert.AreEqual(ToolErrorCodes.InvalidArgs, error["code"]);
            CollectionAssert.AreEquivalent(new[] { "Fixture.T(a GeneratedTestCase1)", "Fixture.U" }, (string[])error["ambiguousNames"]);
            Assert.IsNull(spec.UnsafeSelectionError(kept.Where(l => l.Assembly == "Second" || l.FullName == "Fixture.V" || l.FullName == "Fixture.W(1)").ToList()),
                "the same name in another assembly is isolated by its own filter");
            Assert.AreEqual("Fixture.T(a)", TestRunTools.FilterSpec.BaseName("Fixture.T(a GeneratedTestCase12)"));
            Assert.AreEqual("Fixture.T", TestRunTools.FilterSpec.BaseName("Fixture.T GeneratedTestCase3"));
            Assert.AreEqual("Fixture.T(GeneratedTestCase)", TestRunTools.FilterSpec.BaseName("Fixture.T(GeneratedTestCase)"));
        }

        [Test]
        public void Exclusions_ReportCapsTheList()
        {
            var spec = TestRunTools.FilterSpec.From(new Dictionary<string, object> { { "excludeNames", new object[] { "Big" } } });
            var kept = new List<TestRunTools.LeafInfo>();
            for (var i = 0; i < 150; i++) spec.Select(Leaf("Big.Fixture.T" + i, "Tests", new[] { "Big", "Big.Fixture" }), true, kept);
            var report = spec.ExcludedReport();
            Assert.AreEqual(150, report["count"]);
            Assert.AreEqual(TestRunTools.FilterSpec.MaxExcludedListed, ((string[])report["tests"]).Length);
            Assert.AreEqual("Big.Fixture.T0", ((string[])report["tests"])[0]);
            Assert.AreEqual(50, report["testsOmitted"]);
        }

        [Test]
        public void Exclusions_OverlapWithExactNamesIsUnmatched()
        {
            var spec = TestRunTools.FilterSpec.From(new Dictionary<string, object>
            {
                { "exactNames", new object[] { "Fixture.T", "Fixture.U" } }, { "excludeNames", new object[] { "Fixture.T" } }
            });
            var kept = new List<TestRunTools.LeafInfo>();
            spec.Select(Leaf("Fixture.T", "Tests", new[] { "Fixture" }), true, kept);
            spec.Select(Leaf("Fixture.U", "Tests", new[] { "Fixture" }), true, kept);
            var error = (Dictionary<string, object>)spec.UnmatchedError(kept);
            CollectionAssert.AreEqual(new[] { "Fixture.T" }, (string[])error["unmatchedNames"]);
            Assert.IsNull(spec.UnmatchedExclusionError("edit"));
        }

        [TestCase(true)]
        [TestCase(false)]
        public void Recorder_PreservesInvocationWarningAcrossReload(bool stale)
        {
            var id = System.Guid.NewGuid().ToString("N");
            var status = "status_" + id;
            var request = "request_" + id;
            var original = SourceFreshness.ProbeOverride;
            var audio = new TestRunAudioMute(() => false, value => { });
            var callbacks = new TestRunRecorder.Callbacks(audio, status, request);
            try
            {
                var report = new SourceFreshness.Report { ScannedTicks = System.DateTime.UtcNow.Ticks };
                if (stale) report.Stale.Add(new SourceFreshness.Finding
                    { Path = "Assets/Old.cs", Assembly = "Game", Kind = SourceFreshness.Kind.Stale });
                SourceFreshness.ProbeOverride = () => report;
                var invocation = new Dictionary<string, object>();
                SourceFreshness.Guard(new Dictionary<string, object>(), () =>
                {
                    StatusFileStore.Write(request, new Dictionary<string, object>(invocation) { { "runId", id } });
                    callbacks.RunStarted(null);
                    return new Dictionary<string, object>();
                }, invocation);
                Assert.AreEqual(stale, StatusFileStore.Read(status).ContainsKey("staleSources"));
                callbacks.BeforeReload();
                callbacks = new TestRunRecorder.Callbacks(audio, status, request);
                callbacks.RunFinished(null);
                var final = StatusFileStore.Read(status);
                Assert.AreEqual("completed", final["status"]);
                Assert.AreEqual(stale, final.ContainsKey("staleSources"));
                if (stale) CollectionAssert.AreEqual(new[] { "Assets/Old.cs" },
                    (List<object>)((Dictionary<string, object>)final["staleSources"])["sample"]);
            }
            finally
            {
                SourceFreshness.ProbeOverride = original;
                callbacks.BeforeReload();
                StatusFileStore.Delete(request);
                StatusFileStore.Delete(status);
            }
        }

        [Test]
        public void Recorder_CarriesSelectionAndAudioIntoTheFinalRecord()
        {
            var id = System.Guid.NewGuid().ToString("N");
            var status = "status_" + id;
            var request = "request_" + id;
            var muted = true;
            var callbacks = new TestRunRecorder.Callbacks(new TestRunAudioMute(() => muted, value => muted = value), status, request);
            try
            {
                StatusFileStore.Write(request, new Dictionary<string, object>
                {
                    { "runId", id }, { "muteAudio", false },
                    { "excludeNames", new[] { "Game.Tests.Slow" } }, { "excludeCategories", new[] { "WritesProjectAssets" } },
                    { "excluded", new Dictionary<string, object> { { "count", 1 }, { "tests", new[] { "Game.Tests.Slow.Case" } } } },
                    { "audio", TestRunAudioMute.StartReceipt(false, true) }
                });
                callbacks.RunStarted(null);
                var running = StatusFileStore.Read(status);
                Assert.That(running, Contains.Key("excluded"));
                Assert.That(running, Contains.Key("audio"));
                callbacks.RunFinished(null);

                var final = StatusFileStore.Read(status);
                Assert.AreEqual("completed", final["status"]);
                CollectionAssert.AreEqual(new object[] { "Game.Tests.Slow" }, (List<object>)final["excludeNames"]);
                CollectionAssert.AreEqual(new object[] { "WritesProjectAssets" }, (List<object>)final["excludeCategories"]);
                var excluded = (Dictionary<string, object>)final["excluded"];
                Assert.AreEqual(1, System.Convert.ToInt32(excluded["count"]));
                CollectionAssert.AreEqual(new object[] { "Game.Tests.Slow.Case" }, (List<object>)excluded["tests"]);
                // Not requested: previous and after only, no verdict on a mute nobody asked for.
                var audio = (Dictionary<string, object>)final["audio"];
                Assert.AreEqual(false, audio["requested"]);
                Assert.AreEqual(true, audio["previous"]);
                Assert.AreEqual(false, audio["applied"]);
                Assert.AreEqual(true, audio["after"]);
                Assert.IsFalse(audio.ContainsKey("mutedDuringRun"));
                Assert.IsFalse(audio.ContainsKey("restored"));
                Assert.IsTrue(muted);
            }
            finally
            {
                callbacks.BeforeReload();
                StatusFileStore.Delete(request);
                StatusFileStore.Delete(status);
            }
        }

        private static class OnlyCancelAll
        {
            public static void CancelAllTestRuns() { }
        }

        private static class NoCancelApi
        {
            public static void Something() { }
        }

        [TestCase(true)]
        [TestCase(false)]
        public void AudioMute_RestoresCapturedValueOnlyForOwningRun(bool previous)
        {
            var muted = previous;
            var scope = new TestRunAudioMute(() => muted, value => muted = value);
            scope.Acquire("first");
            scope.Acquire("first");
            Assert.Throws<System.InvalidOperationException>(() => scope.Acquire("second"));
            scope.Release("second");
            Assert.IsTrue(muted);
            scope.Release("first");
            Assert.AreEqual(previous, muted);

            scope.Acquire("second");
            scope.Release("first");
            Assert.IsTrue(muted);
            scope.Restore(); // beforeAssemblyReload
            Assert.AreEqual(previous, muted);
            muted = !previous;
            scope.Restore();
            Assert.AreEqual(!previous, muted, "A released scope must leave later changes alone.");
        }

        [TestCase("completed")]
        [TestCase("failed")]
        [TestCase("canceled")]
        [TestCase("canceledWithoutCallback")]
        [TestCase("abandoned")]
        public void Recorder_MuteThroughReloadAndTeardown(string outcome)
        {
            var id = System.Guid.NewGuid().ToString("N");
            var status = "status_" + id;
            var request = "request_" + id;
            var muted = false;
            TestRunRecorder.Callbacks NewDomain() => new TestRunRecorder.Callbacks(
                new TestRunAudioMute(() => muted, value => muted = value), status, request);
            var callbacks = NewDomain();
            try
            {
                StatusFileStore.Write(request, new Dictionary<string, object>
                {
                    { "runId", id }, { "muteAudio", true }, { "audio", TestRunAudioMute.StartReceipt(true, false) }
                });
                callbacks.RunStarted(null);
                Assert.IsTrue(muted);
                var cancel = outcome.StartsWith("canceled");
                if (cancel) callbacks.CancellationAccepted(id, "now");
                Assert.IsTrue(muted);
                callbacks.BeforeReload();
                Assert.IsFalse(muted);
                callbacks = NewDomain();
                callbacks.TestStarted(null);
                Assert.IsTrue(muted);
                if (cancel) callbacks.CheckCancellation(true);
                Assert.IsTrue(muted);
                switch (outcome)
                {
                    case "canceledWithoutCallback": callbacks.CheckCancellation(false); break;
                    case "abandoned": callbacks.ClearAbandonedRun(); break;
                    case "failed": callbacks.OnError("prebuild failed"); break;
                    default: callbacks.RunFinished(null); break;
                }
                Assert.IsFalse(muted);
                Assert.IsNull(StatusFileStore.Read(request));
                if (cancel) Assert.AreEqual("canceled", StatusFileStore.Read(status)["status"]);

                var audio = (Dictionary<string, object>)StatusFileStore.Read(status)["audio"];
                if (outcome == "abandoned")
                {
                    Assert.IsFalse(audio.ContainsKey("after"), "an abandoned run keeps only its start receipt");
                    return;
                }
                // The reload lifted the mute until the next test callback: reported, not hidden.
                Assert.AreEqual(false, audio["mutedDuringRun"], MiniJSON.Serialize(audio));
                Assert.AreEqual(1, System.Convert.ToInt32(audio["releasedForReloads"]));
                Assert.AreEqual(true, audio["applied"]);
                Assert.AreEqual(true, audio["restored"]);
                Assert.AreEqual(false, audio["after"]);
            }
            finally
            {
                callbacks.BeforeReload();
                StatusFileStore.Delete(request);
                StatusFileStore.Delete(status);
            }
        }

        [TestCase(false, false)]
        [TestCase(true, false)]
        [TestCase(false, true)]
        public void Recorder_CancelWithoutTerminalCallbackPreservesNextRun(bool manualUnmute, bool replaceRequest)
        {
            var id = System.Guid.NewGuid().ToString("N");
            var status = "status_" + id;
            var request = "request_" + id;
            var muted = false;
            TestRunRecorder.Callbacks NewDomain() => new TestRunRecorder.Callbacks(
                new TestRunAudioMute(() => muted, value => muted = value), status, request);
            var callbacks = NewDomain();
            try
            {
                StatusFileStore.Write(request, new Dictionary<string, object> { { "runId", id }, { "muteAudio", manualUnmute } });
                callbacks.RunStarted(null);
                muted = false;
                callbacks.CancellationAccepted(id, "now");
                callbacks.BeforeReload();
                callbacks = NewDomain();
                callbacks.ResumeCancellation();
                callbacks.CheckCancellation(true);
                Assert.AreEqual(id, StatusFileStore.Read(request)["runId"]);
                if (replaceRequest)
                    StatusFileStore.Write(request, new Dictionary<string, object> { { "runId", "replacement" } });
                callbacks.CheckCancellation(false);
                callbacks.RunStarted(null);
                Assert.AreEqual(replaceRequest ? "replacement" : "external", StatusFileStore.Read(status)["runId"]);
                Assert.IsFalse(muted);
            }
            finally
            {
                callbacks.BeforeReload();
                StatusFileStore.Delete(request);
                StatusFileStore.Delete(status);
            }
        }

        [TestCase(true)]
        [TestCase(false)]
        public void Recorder_ManualUnmuteSurvivesReloadAndCompletion(bool initiallyMuted)
        {
            var id = System.Guid.NewGuid().ToString("N");
            var status = "status_" + id;
            var request = "request_" + id;
            var muted = initiallyMuted;
            var setters = 0;
            TestRunRecorder.Callbacks NewDomain() => new TestRunRecorder.Callbacks(
                new TestRunAudioMute(() => muted, value => { muted = value; setters++; }), status, request);
            var callbacks = NewDomain();
            try
            {
                StatusFileStore.Write(request, new Dictionary<string, object>
                {
                    { "runId", id }, { "muteAudio", true }, { "audio", TestRunAudioMute.StartReceipt(true, initiallyMuted) }
                });
                callbacks.RunStarted(null);
                muted = false;
                callbacks.BeforeReload();
                callbacks = NewDomain();
                callbacks.TestStarted(null);
                callbacks.RunFinished(null);
                Assert.IsFalse(muted);
                Assert.AreEqual(initiallyMuted ? 0 : 1, setters);

                var audio = (Dictionary<string, object>)StatusFileStore.Read(status)["audio"];
                Assert.AreEqual(false, audio["mutedDuringRun"], MiniJSON.Serialize(audio));
                Assert.AreEqual(!initiallyMuted, audio["applied"]);
                Assert.AreEqual(false, audio["after"]);
                Assert.IsFalse(audio.ContainsKey("releasedForReloads"), "the user lifted the mute, not the reload");
                if (initiallyMuted) Assert.IsFalse(audio.ContainsKey("restored"));
                else Assert.AreEqual(true, audio["restored"]);
            }
            finally
            {
                callbacks.BeforeReload();
                StatusFileStore.Delete(request);
                StatusFileStore.Delete(status);
            }
        }

        [Test]
        public void AudioReceipt_StartAndEndFields()
        {
            var applied = TestRunAudioMute.StartReceipt(true, false);
            Assert.AreEqual(true, applied["applied"]);
            var end = TestRunAudioMute.EndReceipt(applied, true, 0, false);
            Assert.AreEqual(true, end["mutedDuringRun"]);
            Assert.AreEqual(true, end["restored"]);
            Assert.AreEqual(false, end["after"]);
            Assert.IsFalse(end.ContainsKey("releasedForReloads"));
            Assert.IsFalse(applied.ContainsKey("after"), "the start receipt is copied, not changed");

            var reloaded = TestRunAudioMute.EndReceipt(applied, true, 2, false);
            Assert.AreEqual(false, reloaded["mutedDuringRun"]);
            Assert.AreEqual(2, reloaded["releasedForReloads"]);
            Assert.AreEqual(false, TestRunAudioMute.EndReceipt(applied, true, 0, true)["restored"], "left muted");

            var alreadyMuted = TestRunAudioMute.EndReceipt(TestRunAudioMute.StartReceipt(true, true), true, 0, true);
            Assert.AreEqual(false, alreadyMuted["applied"]);
            Assert.AreEqual(true, alreadyMuted["mutedDuringRun"]);
            Assert.IsFalse(alreadyMuted.ContainsKey("restored"));
            Assert.AreEqual(true, alreadyMuted["after"]);

            Assert.AreEqual(false, TestRunAudioMute.EndReceipt(applied, false, 0, false)["mutedDuringRun"]);

            var notRequested = TestRunAudioMute.EndReceipt(TestRunAudioMute.StartReceipt(false, false), false, 0, false);
            CollectionAssert.AreEquivalent(new[] { "requested", "previous", "applied", "after" }, notRequested.Keys);
            Assert.AreEqual(false, notRequested["applied"]);

            var startFailed = TestRunAudioMute.EndReceipt(applied, null, 0, false);
            Assert.IsFalse(startFailed.ContainsKey("mutedDuringRun"), "nothing ran");
            Assert.AreEqual(true, startFailed["restored"]);
        }

        [Test]
        public void Audio_AcquireReturnsTheCapturedValue()
        {
            var muted = true;
            var scope = new TestRunAudioMute(() => muted, value => muted = value);
            Assert.IsTrue(scope.Acquire("run"));
            muted = false;
            Assert.IsTrue(scope.Acquire("run"), "a resumed acquire reports the value captured first");
            Assert.IsFalse(scope.Muted);
        }

        private static void RecorderRun(bool initiallyMuted, bool muteAudio, System.Action<TestRunRecorder.Callbacks, System.Action<bool>> during, System.Action<Dictionary<string, object>, bool> check)
        {
            var id = System.Guid.NewGuid().ToString("N");
            var status = "status_" + id;
            var request = "request_" + id;
            var muted = initiallyMuted;
            var callbacks = new TestRunRecorder.Callbacks(new TestRunAudioMute(() => muted, value => muted = value), status, request);
            try
            {
                StatusFileStore.Write(request, new Dictionary<string, object>
                {
                    { "runId", id }, { "muteAudio", muteAudio }, { "audio", TestRunAudioMute.StartReceipt(muteAudio, initiallyMuted) }
                });
                callbacks.RunStarted(null);
                during(callbacks, value => muted = value);
                callbacks.RunFinished(null);
                check((Dictionary<string, object>)StatusFileStore.Read(status)["audio"], muted);
            }
            finally
            {
                callbacks.BeforeReload();
                StatusFileStore.Delete(request);
                StatusFileStore.Delete(status);
            }
        }

        [Test]
        public void Recorder_EditModeRunWithoutReloadReportsMutedDuringRun()
        {
            RecorderRun(false, true, (callbacks, setMute) =>
            {
                callbacks.TestStarted(null);
                callbacks.TestFinished(null);
            }, (audio, muted) =>
            {
                Assert.AreEqual(true, audio["mutedDuringRun"], MiniJSON.Serialize(audio));
                Assert.IsFalse(audio.ContainsKey("releasedForReloads"));
                Assert.AreEqual(true, audio["restored"]);
                Assert.AreEqual(false, audio["after"]);
                Assert.IsFalse(muted);
            });
        }

        [Test]
        public void Recorder_UnmuteBetweenTestsIsReported()
        {
            RecorderRun(false, true, (callbacks, setMute) =>
            {
                setMute(false);
                callbacks.TestStarted(null);
                setMute(true);
            }, (audio, muted) =>
            {
                Assert.AreEqual(false, audio["mutedDuringRun"], "the mute was on again at the end, but not throughout");
                Assert.AreEqual(true, audio["restored"]);
                Assert.IsFalse(muted);
            });
        }

        [Test]
        public void Recorder_RunWithoutMuteReportsPreviousAndAfter()
        {
            RecorderRun(true, false, (callbacks, setMute) => callbacks.TestStarted(null), (audio, muted) =>
            {
                Assert.AreEqual(false, audio["requested"]);
                Assert.AreEqual(true, audio["previous"]);
                Assert.AreEqual(false, audio["applied"]);
                Assert.AreEqual(true, audio["after"]);
                Assert.IsFalse(audio.ContainsKey("mutedDuringRun"));
                Assert.IsTrue(muted, "a run without muteAudio leaves the mute alone");
            });
        }

        [Test]
        public void Plan_PrefersCancelTestRunByGuid()
        {
            if (typeof(TestRunnerApi).GetMethod("CancelTestRun", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static, null, new[] { typeof(string) }, null) == null)
                Assert.Ignore("This Test Framework has no TestRunnerApi.CancelTestRun(string) (added in 1.4+).");
            var plan = TestRunCancel.Plan(typeof(TestRunnerApi), "abc");
            Assert.IsNotNull(plan.Method, "Test Framework 1.8 has TestRunnerApi.CancelTestRun(string)");
            Assert.AreEqual("CancelTestRun", plan.Method.Name);
            Assert.IsTrue(plan.NeedsGuid);
        }

        [Test]
        public void Plan_FallsBackToCancelAll_ThenToNothing()
        {
            var all = TestRunCancel.Plan(typeof(OnlyCancelAll), null);
            Assert.AreEqual("CancelAllTestRuns", all.Method?.Name);
            Assert.IsFalse(all.NeedsGuid);
            Assert.IsNull(TestRunCancel.Plan(typeof(NoCancelApi), "x").Method);
        }

        [Test]
        public void Guid_IsRememberedPerRun()
        {
            TestRunCancel.RememberGuid("run_test1", "guid-123");
            Assert.AreEqual("guid-123", TestRunCancel.GuidFor("run_test1"));
            Assert.IsNull(TestRunCancel.GuidFor("run_other"), "a guid belongs to its own run only");
            Assert.IsNull(TestRunCancel.GuidFor(null));
        }

        /// <summary>
        /// A long-running dummy for the live cancel check (run_tests run with
        /// testNames=[this] then run_tests cancel). Explicit: never part of a
        /// normal suite run.
        /// </summary>
        [UnityTest, Explicit("live run_tests cancel fixture")]
        public IEnumerator LongRunningDummy_ForCancel()
        {
            var until = Time.realtimeSinceStartup + 120f;
            while (Time.realtimeSinceStartup < until)
                yield return null;
            Assert.Pass();
        }
    }
}

#endif
