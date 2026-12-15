# Unity package EditMode CI

The **Unity package EditMode** workflow compiles the package and runs the full `UnityMCP.Editor.Tests` assembly on Linux. It uses the Editor version and package versions from the Observatory example, currently Unity 6000.6.4f1 and Test Framework 1.8.0. Each run starts with an empty Assets directory and embeds a fresh copy of the package in a disposable project. The project enables both input backends so the tests can exercise Input System devices. Its manifest lists `com.mcp.unity-mcp` in `testables`. [Unity project manifest reference](https://docs.unity3d.com/6000.0/Documentation/Manual/upm-manifestPrj.html)

## Run on GitHub

Pushes to `main` trigger the workflow when the package, host inputs, CI scripts or workflow change. Maintainers can also select **Actions → Unity package EditMode → Run workflow → main**. Pull requests touching those paths run the host-generation and NUnit validation fixtures without Unity credentials. To run the fixtures locally, use `python scripts/test-unity-editmode.py`.

Configure repository Actions secrets `UNITY_EMAIL` and `UNITY_PASSWORD`, plus `UNITY_LICENSE` for a Personal license or `UNITY_SERIAL` for a Professional license. If the required combination is missing, the configuration job records the skip in the summary and the compile/test job shows as skipped. Use the local run below to verify such a revision. [GameCI activation](https://game.ci/docs/github/activation/) · [GameCI Test Runner](https://game.ci/docs/github/test-runner/)

The `unity-editmode` artifact retains the NUnit XML and Editor log for seven days when the runner produces them. A passing job requires at least one passing package test, zero failures and zero inconclusive tests. The summary gives the package's passed and skipped counts. Platform- and package-specific tests may skip.

## Run locally

Use Python 3.9+ and an activated Editor matching `examples/observatory/ProjectSettings/ProjectVersion.txt`. Run the commands from the repository root, with `UNITY_EDITOR` set to the Editor executable. Each invocation uses a fresh directory because the suite creates and deletes project assets.

The commands below scope `UNITY_MCP_STUDIO_DISPOSABLE_PROJECT` to that fresh project so the Studio tests can save its temporary startup scene. Use this flag only for disposable test projects. Leave graphics enabled for rendering tests.

### Bash

```bash
set -e
mkdir -p artifacts
run_dir=$(mktemp -d "$PWD/artifacts/editmode-XXXXXXXX")
python3 scripts/unity-editmode.py prepare "$run_dir/host"
UNITY_MCP_STUDIO_DISPOSABLE_PROJECT="$run_dir/host" \
  "$UNITY_EDITOR" -batchmode -projectPath "$run_dir/host" -runTests \
  -testPlatform EditMode -assemblyNames UnityMCP.Editor.Tests \
  -testResults "$run_dir/results.xml" -logFile "$run_dir/editor.log"
python3 scripts/unity-editmode.py verify "$run_dir/results.xml"
```

### Windows PowerShell

```powershell
$runDir = Join-Path (Get-Location) ("artifacts/editmode-" + [guid]::NewGuid())
$project = Join-Path $runDir 'host'
$xml = Join-Path $runDir 'results.xml'
$log = Join-Path $runDir 'editor.log'
python scripts/unity-editmode.py prepare $project
if ($LASTEXITCODE) { throw 'Could not prepare the host' }
$arguments = "-batchmode -projectPath `"$project`" -runTests -testPlatform EditMode -assemblyNames UnityMCP.Editor.Tests -testResults `"$xml`" -logFile `"$log`""
$previous = $env:UNITY_MCP_STUDIO_DISPOSABLE_PROJECT
try {
    $env:UNITY_MCP_STUDIO_DISPOSABLE_PROJECT = $project
    $editor = Start-Process $env:UNITY_EDITOR -ArgumentList $arguments -WindowStyle Hidden -Wait -PassThru
} finally {
    $env:UNITY_MCP_STUDIO_DISPOSABLE_PROJECT = $previous
}
if ($editor.ExitCode) { throw "Unity exited with code $($editor.ExitCode). See $log" }
python scripts/unity-editmode.py verify $xml
if ($LASTEXITCODE) { throw "EditMode results failed validation. See $xml" }
```
