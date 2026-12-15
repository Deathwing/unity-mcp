# Standalone Windows UI test

This optional fixture checks the production UI and save code across restarts without a development player bridge. It uses synthetic UI Toolkit events. Keep the fixture out of any player that you intend to distribute.

## Prepare a disposable copy

1. Open a fresh Windows copy of [the showcase](../../README.md) with its adjacent package. Prepare the Last Ferry mission. Close the Editor.
2. Copy `QA/Standalone/FerryStandaloneQA.cs` to `Assets/Ferry/` and `QA/Standalone/FerryStandaloneQABuild.cs` to `Assets/Editor/` in that copy.
3. In the copy of `Assets/Ferry/FerryGame.cs`, replace the single line assigning `saveFolder` from `Application.persistentDataPath` with this block. It prevents the test player from using personal save slots or reading preferences.

```csharp
#if FERRY_STANDALONE_QA && UNITY_STANDALONE_WIN && !UNITY_EDITOR
        saveFolder = FerryStandaloneQA.IsolatedBerthDirectory;
        IsolatedProfile = true;
#else
        saveFolder = Path.Combine(Application.persistentDataPath, "LastFerry");
#endif
```

## Run the four processes

Use PowerShell in the disposable showcase root. Select the Windows x64 target and Mono scripting backend. Set `UNITY_EDITOR` to the Unity 6000.6.4f1 executable. The launcher requires Python 3.10 or later. Each build needs an unused output path.

```powershell
$project = (Get-Location).Path
& $env:UNITY_EDITOR -batchmode -quit -projectPath $project -executeMethod FerryStandaloneQABuild.Build -logFile "$project/Library/standalone-build.log" | Out-Host
if ($LASTEXITCODE) { throw 'Unity build failed' }
$workspace = Join-Path "$project/Library" ("ferry-watch-" + [guid]::NewGuid().ToString("N"))
New-Item -ItemType Directory -Path $workspace | Out-Null
python QA/Standalone/run.py Builds/LastFerry/StandaloneQA/LastFerry.exe $workspace
if ($LASTEXITCODE) { throw 'Standalone test failed' }
```

The driver waits for the real crossing animation before saving at the lighthouse. A new process reloads that berth, checks the checkpoint digest and restored facts, and finishes the route. Dock finishes at tick 7 and cliff at tick 6. The test records the executable and full build tree digests in `summary.json` alongside four phase receipts. Raw Unity logs may contain local paths. This test leaves physical input and verification of the unmodified distribution binary to a separate playthrough.
