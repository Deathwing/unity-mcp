// Lets the EditMode tests reach the TestBridge internals (TestRunCancel).

#if UNITY_EDITOR

using System.Runtime.CompilerServices;

[assembly: InternalsVisibleTo("UnityMCP.Editor.Tests")]

#endif
