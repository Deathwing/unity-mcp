# Last Ferry rendering benchmark

This opt-in Windows Development Build compares the Day and Storm scenes in a player. It renders from the same fixed pier camera into a render texture on both variants. Each variant checks 257 points along each crossing against a surveyor capsule and the active kit meshes' world-space bounds. This is a conservative clearance test for placed kit geometry.

## 1. Prepare a disposable checkout

Use the Windows Unity 6 Editor with Windows x64 build support and a graphics device. You need write access to the disposable checkout and report directory.

From the root of a Unity MCP checkout at a revision containing this kit, run in PowerShell:

```powershell
$revision = (git rev-parse HEAD).Trim()
$disposable = Join-Path ([IO.Path]::GetTempPath()) "last-ferry-bench-$([guid]::NewGuid().ToString('N'))"
git clone --no-hardlinks --no-checkout . $disposable
if ($LASTEXITCODE) { throw 'Clone failed' }
git -C $disposable checkout --detach $revision
if ($LASTEXITCODE) { throw 'Checkout failed' }

$showcase = Join-Path $disposable 'showcase'
$report = Join-Path $disposable 'bench-report'
New-Item -ItemType Directory -Path $report | Out-Null
$unity = 'C:\Program Files\Unity\Hub\Editor\6000.6.4f1\Editor\Unity.exe'
```

Keep the cloned `unity-plugin` directory beside `showcase` so Unity can resolve the local package. Adjust `$unity` to your installed Editor.

## 2. Generate both variants and build

```powershell
function Invoke-BenchEditor($method) {
    $log = Join-Path $report "$method.log"
    $unityArguments = "-batchmode -quit -projectPath `"$showcase`" -executeMethod $method -logFile `"$log`""
    $process = Start-Process -FilePath $unity -ArgumentList $unityArguments -WindowStyle Hidden -Wait -PassThru
    if ($process.ExitCode) { throw "Unity exited $($process.ExitCode). See $log" }
}

Invoke-BenchEditor 'FerryBuild.Prepare'
Invoke-BenchEditor 'FerryKit.PrepareVariants'

$kit = Join-Path $showcase 'QA\Rendering'
Copy-Item -LiteralPath (Join-Path $kit 'FerryBench.cs') -Destination (Join-Path $showcase 'Assets\Ferry\FerryBench.cs')
Copy-Item -LiteralPath (Join-Path $kit 'FerryBenchBuild.cs') -Destination (Join-Path $showcase 'Assets\Editor\FerryBenchBuild.cs')
Invoke-BenchEditor 'FerryBenchBuild.BuildWindows'
```

The explicit build method writes to `Builds/LastFerry/BenchRT` and includes only the generated Day and Storm scenes, in that order. The helper requires a fresh build directory. The supplied scripts live outside `Assets` for normal showcase use.

## 3. Run and read the report

```powershell
$env:FERRY_BENCH_ENABLE = 'last-ferry-bench-v1'
$env:FERRY_BENCH_OUTPUT = $report
$exe = Join-Path $showcase 'Builds\LastFerry\BenchRT\LastFerryBench.exe'
$log = Join-Path $report 'player.log'
$playerArguments = "-screen-fullscreen 0 -screen-width 1440 -screen-height 900 -ferry-bench-v1 -logFile `"$log`""
$player = Start-Process -FilePath $exe -ArgumentList $playerArguments -Wait -PassThru
$player.ExitCode
Get-Content -LiteralPath (Join-Path $report 'ferry-bench.json')
```

The probe requires the dedicated Windows Development Build, exact scene list, launch switch and opt-in value. The report directory must be an existing absolute local directory with no symlink or junction in its path. Use a fresh directory for each run. Keep the player visible and avoid GPU contention or resizing during measurement.

Defaults are 1440×900, 180 warmup frames and 300 sampled frames per variant. Set `FERRY_BENCH_WIDTH`, `FERRY_BENCH_HEIGHT`, `FERRY_BENCH_WARMUP` or `FERRY_BENCH_SAMPLES` for a different run. Set the launch resolution and the environment to the same size. The report records the measured size, graphics API, hardware and sample counts.

Exit 0 confirms both captures completed with positive draw samples and route clearance. Exit 2 leaves a report with failed or unavailable checks. Exit 1 indicates an output setup or write failure.

Compare the same draw counter across both variants. The legacy and per-path counters can overlap, and a working player may report only `Standard Draw Calls Count` with a positive value. A value of `-1` means the probe had no sample. `lastCompletedFrame` reads after the frame is complete. CPU and GPU timings carry their own Unity timestamps because they can arrive later. The probe disables the HUD and controls, so its frame times describe the benchmark view. [Unity ProfilerRecorder.LastValue](https://docs.unity3d.com/6000.0/Documentation/ScriptReference/Unity.Profiling.ProfilerRecorder.LastValue.html) · [Unity FrameTimingManager](https://docs.unity3d.com/6000.0/Documentation/ScriptReference/FrameTimingManager.html)
