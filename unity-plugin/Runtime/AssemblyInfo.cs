using System.Runtime.CompilerServices;

// The pure helpers behind the built-in player commands are unit-tested from the Editor tests.
[assembly: InternalsVisibleTo("UnityMCP.Editor.Tests")]
// The editor tools share the result normalizer's hooks, the exception report and the UI selector
// grammar (UiSelector, used by ui_interact / manage_uitk) with the player bridge; ui_interact /
// simulate_input also share the UI Toolkit dispatch and focus-gate helpers.
[assembly: InternalsVisibleTo("UnityMCP")]
