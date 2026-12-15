# Validation

This page describes how unity-mcp is tested: the Node unit tests, the EditMode tests of the Unity package, the live validation scripts that drive a real editor, and the Unity and package versions those ran against.

## Overview

| Layer | Command | Needs Unity |
|---|---|---|
| Type check | `npm run typecheck` | no |
| Node unit tests | `npm test` | no |
| Generated tool tables | `npm run gen:readme -- --check` | no |
| EditMode tests of the Unity package | Unity Test Runner, assembly `UnityMCP.Editor.Tests` | yes |
| Live validation scripts | `npm run test:authoring:live` and three more | yes, an open editor |

Run the npm commands in the repository root after `npm ci`. The contributor workflow around them is in [CONTRIBUTING.md](../CONTRIBUTING.md).

## Node unit tests

`npm test` runs every `src/*.test.ts` file with Node's test runner through tsx, with a timeout of 120 seconds per test. The tests need no Unity installation.

`npm run gen:readme -- --check` fails when the tool table in `README.md` or the tool list in `skills/unity-mcp/references/tools.md` no longer matches the tool catalog. Run `npm run gen:readme` to regenerate them.

## EditMode tests

The [Unity CI guide](unity-ci.md) provides commands for a disposable local project and explains when GitHub Actions runs the licensed Unity job. A skipped Unity job does not verify C# compilation or test results.

The package's tests live in `unity-plugin/Tests/Editor/`, in the assembly `UnityMCP.Editor.Tests`. They are compiled only when Unity includes tests for the package.

Use a disposable project. The tests create and delete assets and scenes.

1. Add the package to the project (see [install.md](install.md)).
2. Add the package to `testables` in the project's `Packages/manifest.json`:

   ```json
   {
     "dependencies": { },
     "testables": ["com.mcp.unity-mcp"]
   }
   ```

3. Let Unity resolve packages, then run the tests in one of two ways:

| Way | How |
|---|---|
| From an agent, in the open editor | `unity_run_tests {action:"run", mode:"edit", filter:"UnityMCP.Editor.Tests", filterType:"assembly"}` |
| Headless | `Unity -batchmode -projectPath <project> -runTests -testPlatform EditMode -testResults <file> -logFile <file>` |

Check that the total test count is not zero. A run that found no tests reports no failures either.

Two VFX Graph authoring tests need an active HDRP or URP asset and are skipped without one. To cover them in a new project, create and assign a URP asset, for example with `unity_manage_rendering` (`create_urp_asset`, then `set_pipeline_asset` with `qualityLevel:"all"`).

Two fixtures can run in a project others are editing. In `SourceFreshnessTests` and `ReloadResumeTests`, the tests that write to the open project are in the NUnit category `WritesProjectAssets`: they create a temporary folder under `Assets/`, or run a full asset refresh that also imports any other pending change in the project. The other tests in these two fixtures neither write under `Assets/` nor refresh the asset database (they go through test seams, and the `read_console` test passes `refreshAssets:false`), so you can run the two fixtures there if you leave the category out:

| Way | How |
|---|---|
| From an agent | `unity_run_tests {action:"run", mode:"edit", filter:"UnityMCP.Tests.SourceFreshnessTests", excludeCategories:["WritesProjectAssets"]}` |
| Headless | `Unity -batchmode -projectPath <project> -runTests -testPlatform EditMode -testFilter "UnityMCP.Tests.SourceFreshnessTests" -testCategory "!WritesProjectAssets" -testResults <file> -logFile <file>` |

Use `UnityMCP.Tests.ReloadResumeTests` the same way. One of its tests clears the Editor's Console window, and its `execute_menu_item` tests write a file under `Library/`. The other fixtures create and delete assets and scenes without the category, so run the full suite in a disposable project.

An editor started with `-batchmode -runTests` does not open the unity-mcp listener unless `UNITY_MCP_PORT` is set in its environment, so headless test runs occupy no port.

## Live validation scripts

These scripts start the real stdio server through `bin/launch.cjs`, connect to it as an MCP client and drive an open editor with actual tool calls. They are not part of `npm test`.

Use a disposable project that is open in the editor. The scripts create assets in it.

| Script | Environment variables | Project needs | Creates in the project | Evidence |
|---|---|---|---|---|
| `npm run test:authoring:live` | `UNITY_PROJECT_PATH` | URP, Shader Graph, VFX Graph | `Assets/AuthoringValidation/<timestamp>` | `artifacts/authoring-live-results.json`, `artifacts/authoring-live.png` |
| `npm run test:authoring:advanced:live` | `UNITY_PROJECT_PATH` | Timeline, URP, Shader Graph, VFX Graph | `Assets/AdvancedAuthoringValidation/<timestamp>` | `artifacts/advanced-authoring-live-results.json`, `artifacts/advanced-authoring-live.png` |
| `npm run test:capabilities:live` | `UNITY_PROJECT_PATH`; optional `UNITY_VALIDATION_OUTPUT` | The Shader Graph, VFX Graph, Timeline and Cinemachine checks run when `unity_manage_capabilities` reports the feature as available; the Shader Graph check creates a URP graph. The recorded runs used URP projects | `Assets/CapabilitySuite/<timestamp>` | `<output>/<project folder name>/evidence.json`; `<output>` defaults to `artifacts/capabilities` |
| `npm run test:dialogs:live` | `UNITY_EDITOR_PATH`, `UNITY_DUPLICATE_TEST_PROJECT` | Windows only | A scratch project in the temp folder | `artifacts/startup-dialogs/` |

Variables:

| Variable | Meaning |
|---|---|
| `UNITY_PROJECT_PATH` | The open disposable project. It also scopes the server that the script starts |
| `UNITY_VALIDATION_OUTPUT` | Folder for capability evidence, one subfolder per project |
| `UNITY_EDITOR_PATH` | An installed Unity editor executable. The dialog script starts further editor processes with it |
| `UNITY_DUPLICATE_TEST_PROJECT` | A disposable project that is already open in an editor. The dialog script opens it a second time to raise the "project already open" dialog |

`test:dialogs:live` checks startup dialog recovery: it raises real startup dialogs, reads and answers them through `unity_manage_dialog`, and verifies that `unity_open_project` reuses a running editor. It stops the editors it started and does not close the editor that was already running. Host-side startup dialog handling exists on Windows only, so the script refuses to run elsewhere.

The `artifacts/` folder is ignored by git.

## Tested Unity and package versions

The table lists the combinations of the last recorded full matrix run. It was run for server release 2.12.0 with Unity package 0.14.0, released on 3 October 2026, before the server and the package shared one version number (see [CHANGELOG.md](../CHANGELOG.md)). The capability suite passed all nine feature checks with 121 MCP calls on each editor, in disposable projects with URP and GPU rendering, and the full EditMode suite had no failures on any of them.

| Unity Editor | Shader Graph / VFX Graph | Timeline | Cinemachine | EditMode passed / skipped |
|---|---|---|---|---|
| 2022.3.62f2 | 14.0.12 | 1.6.2 | 3.1.5 | 1241 / 10 |
| 6000.0.84f1 | 17.0.4 | 1.8.6 | 3.1.5 | 1253 / 6 |
| 6000.6.4f1 | 17.6.0 | 6.6.0 | 6.6.0 | 1225 / 7 |

These are tested combinations, not a claim about every Unity or package release.

- In the same run the 6000.6.4f1 editor also passed the base authoring suite (87 MCP calls) and the advanced authoring suite (109 MCP calls).
- Test counts change from release to release. The release guides record the runs of 1.x releases, and [CHANGELOG.md](../CHANGELOG.md) those of the builds before 1.0.0.
- For 1.6.1 the EditMode suite alone ran on macOS, on 6000.3.24f1 and 6000.6.4f1, with no failures. The [1.6 release guide](release-1.6.md#verification) has the counts.
- Unity 6 (6000.x) is the target for features and verification. The package declares Unity 2022.3 as its minimum version.
- `unity_manage_capabilities {action:"get"}` reports the exact Unity and package versions of the connected editor and which optional features are available there.

## Platforms

The maintainer develops on Windows and also runs unity-mcp on macOS. Platform limits are stated where they apply:

| Limit | Where |
|---|---|
| `test:dialogs:live` runs on Windows only | This page |
| Native dialog answering is on by default on Windows and opt-in on macOS and Linux | [troubleshooting.md](troubleshooting.md#modal-dialogs) |
| Startup dialog handling before the package has loaded, and Safe Mode recovery through `unity_open_project`, are Windows only | [troubleshooting.md](troubleshooting.md#the-editor-does-not-connect) |
