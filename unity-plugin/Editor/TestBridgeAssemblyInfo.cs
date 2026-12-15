// The optional UnityMCP.TestBridge assembly (compiled only when
// com.unity.test-framework is installed) uses the same internal helpers as the
// tools in this assembly (ToolError, StatusFileStore, MutationGate).

#if UNITY_EDITOR

using System.Runtime.CompilerServices;

[assembly: InternalsVisibleTo("UnityMCP.TestBridge")]

#endif
