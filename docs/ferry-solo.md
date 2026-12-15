# Last Ferry solo player QA

Run these commands from the package checkout with Node 22 and its development dependencies installed. Supply a disposable Last Ferry project and the names of verified desktop player builds in its Playtest Lab manifest. Both builds need the development-player bridge and the Ferry mission commands. Replace the sample project path and build names with your own.

On macOS, select the Mac standalone build target in the showcase and build both apps. `FerryBuild.BuildMac` writes `Builds/LastFerry/Mac/LastFerry.app`; `FerryBuild.BuildMacRegression` writes `Builds/LastFerry/MacReproduction/LastFerry.app`. In each bundle, read `CFBundleExecutable` from `Contents/Info.plist`. Configure `Development` and `Reproduction` in the [Playtest Lab manifest](playtest-lab.md) using the respective project-relative executable path ending in `Contents/MacOS/<CFBundleExecutable>` and the SHA-256 of that file. Windows uses `FerryBuild.BuildDevelopment` and `FerryBuild.BuildRegression` with `Builds/LastFerry/Development/LastFerry.exe` and `Builds/LastFerry/Reproduction/LastFerry.exe`.

```sh
node --import tsx scripts/ferry-solo.mts trials /path/to/LastFerry Development 100 1
node --import tsx scripts/ferry-solo.mts invariant /path/to/LastFerry Reproduction
node --import tsx scripts/ferry-solo.mts invariant /path/to/LastFerry Development
node --import tsx scripts/ferry-solo.mts compare /path/to/LastFerry Reproduction Development
```

**Seeded trials.** The final two arguments select the number of trials (1–100) and first seed. Their defaults run seeds 1–100. Each seed gets a fresh player with a private profile. The report records each seed's outcome and retains the shortest observed action prefix for each failure group. A setup failure or cancellation can leave seeds marked as unrun.

**Single-build invariant.** The player picks up the battery, installs it in the crane, and captures a checkpoint. A fresh player restores the captured bytes and attempts to recover the battery, walk back to the dock and win. The reproduction build should fail when its checkpoint omits the battery owner. The development build should pass. Exit code 0 means the check passed, 1 means it failed, and 2 means the runner could not establish a verdict.

**Regression comparison.** Supply the reproduction build first and the fixed build second. The comparison checks both invariants, compares their mission traces and requires the first divergent checkpoint to show the missing battery owner. It then writes a separate repaired copy, verifies it against the fixed encoding and resumes it in another fresh player. The runner retains the original failing save and verifies its SHA-256 digest.

The command prints the path to `solo-report.json` in the project's `Library/UnityMCP/Journeys` directory. Each recorded mission replay has a byte-for-byte copy next to the report. Resolve `relativeReplayPath` from the directory containing `solo-report.json`. Checkpoint captures expose `relativeFile` and `relativeTrace`; comparison results identify the original save and repaired copy by `relativePath` and digest. Copy the top-level JSON files together to move the report and its evidence. Absolute path fields identify the original run on the source machine.
