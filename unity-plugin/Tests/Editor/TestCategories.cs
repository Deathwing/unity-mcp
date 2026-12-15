// TestCategories — NUnit category names shared by the EditMode fixtures.

#if UNITY_EDITOR

namespace UnityMCP.Tests
{
    internal static class TestCategories
    {
        /// <summary>
        /// Tests that write to the open project: they create, import, move or
        /// delete assets in a temporary folder under Assets/ (the fixture deletes
        /// it again), and some run a full asset refresh, which also imports any
        /// other pending change in the project and can start a compile. Leave them
        /// out in a project others are editing: -testCategory "!WritesProjectAssets"
        /// in batchmode, or excludeCategories:["WritesProjectAssets"] in run_tests.
        /// </summary>
        public const string WritesProjectAssets = "WritesProjectAssets";
    }
}

#endif
