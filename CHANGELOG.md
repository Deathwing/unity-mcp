# Changelog

Since 1.0.0, one version number covers the server, the Unity package and unity-mcp-ui. See the [pre-1.0 development history](docs/pre-1.0-history.md) for earlier releases.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.0.0/).

## [Unreleased]

### Changed

- Shortened descriptions for 11 tools in the default core profile. The full catalog and named schema lookups retain the complete reference.
- Short searches such as `hierarchy`, `ui`, `execute code` and `profiler` now prioritize relevant tools in `unity_list_tools` and `unity_recommend`. Use `unity_get_status {compact:true}` for smaller connected checks.

### Fixed

- Frame-time and allocation requests now lead to a guided Unity Profiler comparison in `unity_recommend`. Explicit MCP latency requests still use call history.

## [1.6.3] — 2026-12-15

### Public release

- Install the server, Unity package and optional Claude Code UI from the same public tag. The package ID remains `com.mcp.unity-mcp`.
- If a project uses a Git URL from an earlier build, update its package reference to `#v1.6.3` and let Unity resolve the dependency again. See the [installation guide](docs/install.md). Earlier release notes are preserved below.
- Contributors can run the [Unity EditMode suite](docs/unity-ci.md) in a disposable project. The [release guides](docs/README.md) describe the features introduced in each release.

## 1.6.2 — 2026-12-15

### Fixed

- VFX Graph status and `.vfx` edits now agree on the active render pipeline. Custom pipeline assets, including those with “Universal” or “HighDefinition” in their names, no longer pass as URP or HDRP. Unsupported edits and previews stop before modifying the graph. Graph inspection remains available.
- Mesh SDF baking on Unity 2022.3 with VFX Graph 14 now releases temporary materials in Edit Mode without triggering errors in the Unity console.
- The [1.6 upgrade guide](docs/release-1.6.md#what-to-update) explains which changes need a server restart, a Unity package update or a player rebuild. Install the updated Unity package for the VFX Graph fixes.

## 1.6.1 — 2026-12-14

### Added

- The tool list marks the 85 tools added after 1.0.1 as *Experimental*: their parameters and results may still change in a minor release. `unity_list_tools` reports them with `stability: "experimental"` when it returns whole descriptions. The other 91 tools, the 25-tool core among them, are the stable set. Restart the MCP host to see the field.

### Changed

- `unity_get_status` and `unity_list_tools` carry the MCP read-only hint, so a host that asks before every tool call can let them through.
- The `unity_pipeline` description and the skill point NavMesh surfaces, links and routes to `unity_navigation`, which 1.6.0 added. Before, they named the optional pipeline package for NavMesh baking.

### Fixed

- `manage_vfx_graph` `edit_graph` refuses to change a `.vfx` graph while no HDRP or URP asset is active, and says so. The error points to `manage_rendering` `set_pipeline_asset` and, for URP 17 or newer, `create_urp_asset`. Before, on Unity 6 the edit failed with only the message that native VFX compilation failed. Needs the updated Unity package.
- The EditMode suite passes in a project that has URP installed but no pipeline asset assigned. Two VFX Graph tests are skipped there, and the Shader Graph preview test leaves out its pixel comparison.
- The `unity-mcp-ui` tests run on Claude Code 2.1.346, which CI now uses. They include the band's `isCollapsed` property and accept the engine's own band before or after the mod's row.

## 1.6.0 — 2026-12-14

### Added

- Recover [flight recordings](docs/flight-recorder.md#recover-after-a-player-exits) from opt-in local desktop checkpoints. Run the [crew comparison](docs/crew.md#verify-two-through-eight-local-player-processes) through a disconnect and an abrupt guest exit.
- Collect protected [execution receipts](docs/execution-queue.md) across host restarts, including paged results. [Project rollback](docs/change-review.md) reserves the Editor, compensates for interrupted writes and offers recovery from retained backups.
- [Coordinate Editor edits](docs/reservations.md) across connections, [queue selected tests and desktop builds](docs/execution-queue.md) through an opted-in host and [resume reviewed workflows](docs/workflow-recovery.md) from their original job receipts.
- [Review saved project changes and restore selected files](docs/change-review.md), [discover ordered task examples](docs/agent-discovery.md) and [compare call latency and response sizes](docs/activity-history.md#measure-a-workflow) with optional table packing.

- [Author Input System maps and bindings](docs/input-actions.md) with reviewed changes and stable IDs. [Bake NavMesh surfaces, add links and verify routes](docs/navigation.md) for a selected agent.
- [Find moved or scaled artwork](docs/visual-journeys.md#find-an-icon-after-it-moves) in player checkpoints. [Measure which changed lines tests exercised](docs/check-plan.md#measure-coverage-on-changed-lines) from OpenCover reports and use verified test references to prioritize checks.

- [Record gameplay incidents](docs/flight-recorder.md), compare [simulation ticks](docs/tick-divergence.md), capture [offscreen camera output](docs/offscreen-capture.md) and generate [standalone PlayMode regressions](docs/regression-test.md).
- [Share Editor checks and reserve resources](docs/collaboration.md), [merge Unity text assets](docs/semantic-merge.md) or [rehearse an upgrade](docs/upgrade-rehearsal.md) in a separate project.
- [Grade terrain along spline roads](docs/spline-road-grading.md), [analyze recorded routes](docs/validate-level.md) and [evaluate animated Timeline shots](docs/cinematic-director.md). [Splice and render Shader Graph nodes](docs/shader-graph-preview.md) and [benchmark renderer alternatives](docs/optimize.md).

- [Project memory](docs/project-memory.md) ranks visual asset matches and supports [versioned contrast reviews](docs/project-rules.md). [Callers](docs/refactoring.md) connect method signatures to serialized Unity events.
- [World exploration](docs/game-explorer.md) can revalidate routes after a restart. Development players can [record physics events](docs/physics-events.md) and [check rendered text](docs/visual-journeys.md).
- [RenderDoc replay](docs/pixel-history.md) traces pixel writes and rejected draws. [Retaining paths](docs/retainers.md) follow snapshot references to supported roots.
- Author [banked spline roads](docs/level-builder.md), [mesh openings and trim](docs/mesh-topology.md), [distance fields for VFX](docs/mesh-sdf.md) and [weighted biped prefabs](docs/character-rig.md).

- [Gameplay exploration](docs/game-explorer.md) discovers a player, measures permitted movement and tests up to four pickups or switches. Optional [controlled comparisons](docs/game-explorer.md#compare-a-route-with-and-without-each-visit) omit one interaction at a time after a verified reset. The original route must succeed again before the explorer reports which visits mattered on that route.
- [Design import](docs/design-sync.md) supports dynamic Figma layouts and reviewed PSD-to-Sprite creation. [Editable recipes](docs/psd-recipes.md) preserve ordered effect stacks and Sprite mappings across revisions. Import supported closed vector masks, smooth inner bevel, satin and four gradient shapes, or use a saved composite.
- [Animation retargeting](docs/animation-retarget.md) maps generic curves and samples local or world rest poses. Two-bone contact correction plants feet on terrain and colliders. [Moving platforms](docs/animation-retarget.md#ride-a-moving-platform) can follow explicit keys or a Transform clip. Review relative sliding, penetration and slope alignment before writing.
- [Compact responses](docs/resources.md) share field names across repeated rows in `unity_call` and component types across prefab hierarchy rows. [Prefab comparison](docs/benchmarks.md) covers three readers, including duplicate names, wide hierarchies, nested instances and variants.
- [Scene query edits](docs/scene-query.md) can preview and apply typed properties on matched components or explicit native assets with value preconditions, a reviewed plan hash and a single Undo step.
- [UI event tracing](docs/event-tracing.md) records uGUI and UI Toolkit delivery in Play Mode and development players. Opt-in callback wrappers report individual calls, timing and exceptions.
- [Editor resources](docs/resources.md) add paged component fields, cached test inventories and a redacted local Editor list. A [reproducible benchmark](docs/benchmarks.md) checks two prefab readers against the same generated hierarchies.

- [Editor resources](docs/resources.md) expose selection, menu paths, scene cameras, object details, components, saved prefab hierarchies, rendering information and asset metadata. MCP clients can subscribe to changes. Project providers can return binary data.
- [Console totals](docs/console-totals.md) track observed message counts across Console clears and flag possible gaps after assembly reloads.
- [Activity history](docs/activity-history.md) lists completed calls and summarizes timings and outcomes within one session without keeping arguments or result bodies.
- [Scene queries](docs/scene-query.md) follow serialized references and support alternative conditions. Preview and apply bounded Renderer or Collider changes with a plan hash and Undo.
- [UI Toolkit traces](docs/control-trace.md) show candidate targets, overlapping elements, ancestor routes and available callback metadata.
- [Game view controls](docs/game-view.md) preview and restore resolution or Simulator changes. [Recording analysis](docs/playtesting.md) locates motion, still frames and regions that return to earlier colors.

- [Native multiplayer](docs/multiplayer.md) creates and inspects Host and Client scenarios on Unity 6000.6. Address each running Editor by PID and play session, with optional tag verification and commands explicitly exposed by the project.
- [Gameplay exploration](docs/game-explorer.md) discovers game adapters, records blocked routes and learns paths to goals. Replays stop on unexpected game errors.
- [Project context](docs/project-context.md) searches source, reference evidence and selected documentation, reads local Git history and watches for changes within a client session.
- [Button repairs](docs/repair.md) check prefab bindings and interaction gates. A reviewed repair can require an observed effect from one real Play Mode click before acceptance.
- [Figma import](docs/design-sync.md) supports responsive constraints, fixed and fill layouts and exact Sprite identities. [Blender](docs/blender.md) supports live selection inspection and optional export of animated skins.
- [Local asset generation](docs/asset-generate.md) previews seeded textures, normal maps, sprites and sound effects. An optional [image provider](docs/asset-provider.md) stages one approved PNG at a time.
- [Scene queries](docs/scene-query.md) can exclude component types, match name prefixes, compare serialized values and summarize numeric fields across pages. [Control traces](docs/control-trace.md) can compare a screen hit with an intended button and report CanvasGroup gates and runtime registrations.
- [Canvas exploration](docs/exploration.md) surveys uGUI Buttons in a development player and rechecks the center hit before a synthetic click. Both menu systems can save route candidates and use previous branch coverage to prioritize unexplored actions. [Demonstrations](docs/demonstrations.md) support Canvas controls and named text checks.
- [Project memory](docs/project-memory.md) follows saved assets into embedded packages. [Test planning](docs/check-plan.md) accepts Unity test lists and results and follows assembly references. The [Git helper](docs/check-changes.md) can inspect working tree changes.
- [Design import](docs/design-sync.md) converts a supported Figma frame into an editable uGUI handoff offline. The optional [Blender exporter](docs/model-revision.md) stages a fresh static FBX with a preview request and manifest. Mesh reviews suggest renderer matches and check socket rotation, placement and retained colliders.
- [Studio](docs/studio.md) adds named reviews, compact inspection, a searchable transition history, origin tracking and optional actor labels.
- Editor projects can publish bounded [MCP resources and URI templates](docs/custom-tools.md#editor-resources) through attributed C# methods.

### Changed

- Shorter tool summaries keep startup and discovery within the existing size limits. Use `unity_list_tools` with specific names for full instructions.

- Longer command guidance is available through targeted tool discovery. The default profile still advertises 25 tools.

### Fixed

- OpenCover reports can identify a source by the selected project path or its canonical path, including the two spellings of macOS temporary folders.
- Package preflight keeps both symlink flags and the launcher status visible even when the installation path is long.
- Player identity and Bug Reporter checks request separate process columns so older Linux versions of `ps` return start times and executable details.
- Workflow steps interrupted before submission can resume when the Editor is ready. Ambiguous submissions still require inspection.
- Launchers check for missing runtime dependencies after an in-place package upgrade.
- Editor import workers leave another process's queued or active player build alone during reload. A genuinely interrupted build pauses the [execution queue](docs/execution-queue.md) for inspection.
- Scenario replay preserves the last observed mismatch if a polling timer wakes after the step deadline. A canceled or expired run still reports its own outcome.
- [Strict CLI commands](docs/troubleshooting.md#cold-imports-and-strict-commands) can continue a retained source check inside the same request using the CLI wait budget, subject to the Editor deadline and execution reserve. Older Editors keep the previous behavior.
- [Waiting for a scene object](docs/troubleshooting.md#waiting-for-a-scene-object) now suggests `tolerateMissing` on a transient lookup failure and warns when a caller uses `timeoutMs` instead of `timeoutSeconds`.
- Queued test runs retain the initial stale-source warning when queried later, including after a domain reload.

## 1.5.0 — 2026-12-13

### Added

- [Scene queries](docs/scene-query.md) filter loaded objects and read selected serialized fields across components in one call. [Control traces](docs/control-trace.md) connect a uGUI button to persistent listeners, candidate methods and prefab overrides.
- [Design sync](docs/design-sync.md) previews editable uGUI layers, preserves independent Unity edits and identifies competing layout changes. [Model revisions](docs/model-revision.md) compare staged static meshes, attachment points, LODs, bounds and passage clearance before applying a reviewed update.
- [Demonstrations](docs/demonstrations.md) turn recorded interactions into reviewable gameplay scenarios with remapped controls and an explicit goal.
- [Check planning](docs/check-plan.md) ranks known tests and verified scenarios by saved asset dependencies. A [Git example](docs/check-changes.md) compares that plan with full run results and reports missed failures.
- [Studio](docs/studio.md) can resume a review after a scene save and Editor restart. Inspection shows before, proposed and current values. Revision guards and a bounded history support handoffs between agents.

### Changed

- Studio mutations and model revisions require standalone calls so batch Undo cannot report an incomplete rollback as successful. Disabling model migration also disables the revision wrapper.
- The default catalog still advertises 25 tools. Shorter discovery summaries leave room for five new opt-in tools.

## 1.4.0 — 2026-12-13

### Added

- [Mission rules](docs/missions.md) generate editable assets and a runner prefab. Runtime checks and route planning share requirements, action costs, deadlines, ownership and invariants.
- [Studio](docs/studio.md) compares proposed scene moves and source changes, renders fixed-camera previews and supports locks, conflict checks and reversal in a disposable copy.
- [Environment kits](docs/environment-kit.md) place approved prefab variants at named anchors. [Screen flows](docs/screen-flows.md) bind UI Toolkit navigation and focus to mission events.
- [Goal-directed play](docs/mission-agent.md), [bounded mission traces](docs/mission-trace.md) and replay diagnosis connect a failed step to its observed state and recorded writes.
- The Last Ferry adds two playable routes, a deliberately faulty save build, [crew handoffs](docs/crew.md) and [local QA reports](docs/mission-report.md).
- [Shared verification](docs/verification-relay.md) gives an opted-in local CLI read-only access when Editor client slots are full. Doctor checks versions across the server, Editor and development player.

### Fixed

- [Audio analysis](docs/audio-engineering.md) distinguishes unloaded clips from unsupported compression and can temporarily load eligible audio and restore its previous state.
- The bridge recognizes an executing `run_command` within its explicit time budget when the Editor heartbeat is overdue. The CLI waits for the existing job and preserves its identity.
- Status and doctor distinguish client admission from Editor readiness. A refused call reports capacity without waiting through the reconnect window. Reconnects for previously sent requests continue.
- Authenticated Editor handshakes serve the current domain's tool catalog during long calls. Changes to tool visibility invalidate the snapshot.
- Studio rolls back earlier group edits if a source replacement fails verification. A cleanup failure identifies the retained backup.
- Mission reports preserve replay and screenshot links when a folder has an alias, including macOS temporary folders. Reports written through links to folders outside the bundle withhold those paths.

## 1.3.0 — 2026-12-13

Thanks to Savi for the Play Mode wait fix, scene preflight and test selection safeguards. These changes require the updated Editor package.

### Added

- [Asterion](showcase/README.md), a playable Unity 6 project with an editable island scene, a missing-bridge test, three collectibles and a reproducible camera sequence.
- [Gameplay agent](docs/play-agent.md), [replay](docs/replay.md) and [soak tests](docs/soak.md) for opt-in player adapters. Capture route decisions, compare recorded states, detect blocked progress and test multiplayer recovery, controller input, timing and reduced motion.
- [Scene sessions](docs/session.md), [workflow coordination](docs/workflow-session.md) and [project-aware recommendations](docs/agent-discovery.md). Bind objects, poll for changes, coordinate project work, recover interrupted steps and export local HTML reports.
- [Scene perception](docs/scene-perception.md), [level construction](docs/level-builder.md), [characters](docs/character-lab.md), [navigation](docs/npc-lab.md), [physics experiments](docs/physics-lab.md) and [cinematic direction](docs/cinematic-director.md).
- [Shader comparisons](docs/shader-lab.md), [asset preparation](docs/asset-pipeline.md), [reviewed repairs](docs/repair.md) and [shadow trials](docs/optimize.md) with image measurements.
- [Quest, save and economy analysis](docs/game-systems.md) for JSON fixtures and a [build matrix](docs/build-matrix.md) for size budgets and platform reports.
- Custom Editor tools can set `StrictParameters = true` to reject undeclared arguments, including on tools with no parameters.

### Changed

- Asset transactions accept guarded prefab edits and a final group of reviewed scene activations. Uncertain replies require inspection before recovery.
- The default advertised profile stays at 25 tools. The optional full catalog and on-demand summary include the new workflows.
- With the Unity Test Framework installed, `unity_run_tests` rejects unknown arguments before starting tests. A run without `filter` or `exactNames` skips the package’s own test assembly and reports `skippedOwnTests`. Use `filterType:"assembly"` and `filter:"UnityMCP.Editor.Tests"` to run it in a disposable project.
- Test runs check for unsaved scene and Prefab Mode changes before opening the runner. The default response lists `dirtyScenes`. Explicit save or discard options override the dialog policy. See [configuration](docs/configuration.md).

### Fixed

- Android device tests read the focused window's full frame on devices that omit compact bounds and confirm in-flight frame timestamps before scoring a run.
- A wait for `UnityEditor.EditorApplication.isPlaying` or `isPlayingOrWillChangePlaymode` to become false can now complete when Play Mode ends. A domain reload still interrupts pending waits.
- Embedded package previews distinguish line-ending-only changes from other writes while installing the exact shipped bytes.
- At the Editor client limit, status indicates occupied slots and distinguishes a matching port file's unverified version from a live handshake. Update the Editor package for occupancy samples.

## 1.2.0 — 2026-12-12

### Added

- [Runtime Inspector](docs/runtime-inspect.md) compares live development players, monitors exposed values and collects object snapshots when a scenario fails.
- [Playtest Lab](docs/playtest-lab.md) launches trusted desktop builds with per-role profiles, seeded resets, failure clips and archive fingerprints. [Regression bisection](docs/bisect.md) searches archived builds or recorded gameplay and performance evidence.
- [Write tracing](docs/trace-writes.md) locates possible writers and records instrumented assignments in the Editor with call stacks and source lines.
- [Model migration](docs/asset-migrate.md) previews compatible mesh and skeleton changes and applies a reviewed plan with Undo. [Level validation](docs/validate-level.md) checks traversal, checkpoint bypasses and scheduled links with an annotated route map.
- [Audio engineering](docs/audio-engineering.md), [animation diagnostics](docs/animation-diagnostics.md) and [lighting diagnostics](docs/lighting-diagnostics.md) cover mixer authoring, motion analysis and lighting comparisons.
- [Network simulation](docs/network-simulation.md) exercises game-provided transport links with delay, loss and disconnection. [Balance simulation](docs/balance.md) compares seeded encounter and economy models. [Android device testing](docs/android-device.md) runs approved APK and touch tests on enrolled devices.
- [Accessibility](docs/accessibility.md) checks contrast, focus paths and color previews. [Localization](docs/localization.md) checks coverage, placeholders, glyphs and per-locale layout.
- [World authoring](docs/world-authoring.md) distributes prefabs by biome and placement rules. [Tilemap authoring](docs/tilemap-authoring.md) paints cells and checks collisions and platformer routes.

### Changed

- The default advertised profile stays at 25 tools. Shorter summaries keep the expanded catalog within the existing listing budget. Request exact names and schemas through `unity_list_tools` for full details.
- Restart the MCP server to load the new workflows. Update the Unity package for the Editor tools and rebuild development players for live inspection and simulated transport links.

## 1.1.1 — 2026-12-12

### Fixed
- Concurrent calls to `unity_project_memory` in the same server now share a single save for identical records. This prevents intermittent Windows write failures and preserves the original creation time. Restart the MCP host to load the fix.
- On Unity 2022.3, `player_ui_key` with `focus: true` now keeps the caret and selection when the targeted UI Toolkit text field is already being edited. Rebuild development players with the updated package to pick up the fix.
- The EditMode suite runs the player handshake checks on the Unity 2022.3 test runner. Build and Asset Store checks now use the installed Editor's options, subtargets and package capabilities. UI Toolkit tests account for legacy mouse events and text layout before the first repaint.

## 1.1.0 — 2026-12-12

### Added
- [Investigation](docs/investigate.md) with `unity_investigate` captures a failed gameplay assertion and a replay. With a deterministic reset it confirms the symptom and trims the steps that reproduce it.
- [Semantic diff](docs/semantic-diff.md) with `unity_semantic_diff` translates Git changes into objects, components, properties, prefab overrides, importer settings and reference risks.
- [Project memory](docs/project-memory.md) with `unity_project_memory` keeps decisions and evidence in the selected project, flags changed sources and traces asset and assembly dependencies.
- [Spatial solving](docs/spatial-solving.md) with `unity_spatial_solve` ranks candidate placements using the current scene's colliders, sightlines, paths and jump constraints. This requires the updated Editor package.
- [Performance regression analysis](docs/performance-regression.md) with `unity_performance_regression` checks budgets against ordered CPU snapshots, identifies the first failing sample and ranks marker changes per frame.
- [Project audits](docs/quality-audit.md) with `unity_quality_audit` check serialized asset links, scripts, GUIDs, assembly names, layer policies and component budgets offline.
- The CLI supports `node bin/cli.cjs --preflight`. It checks startup requirements without contacting an Editor and reports structured results and an exit code.
- `unity_get_status` compares the running server's version and source hash with the installed files. `serverProcess.restartNeeded` and the new `unity_doctor` server-process check flag outdated processes.
- Embedded package updates and dry runs report written, removed and unchanged file counts and sample paths. `unity_editor_log` includes reload and refresh counts, omission counts and a configurable `maxEvents`.
- `run_tests` supports `excludeNames` and `excludeCategories`, validates exclusions before running and reports audio mute and restoration state. Console entries record the UTC time on the original logging thread.
- `unity_gameplay_scenario` replays development-player commands with range and equality checks, stable observations, screenshots and recorded values. `unity_multiplayer_scenario` coordinates named roles and checks agreement across peers.
- `unity_explore` surveys UI Toolkit menus, follows selected buttons and focus directions, and saves evidence and replay paths. These three workflows require a server restart and a player advertising the requested commands.
- `unity_debug_session` captures C# breakpoints, selected locals, callers and exceptions in a Windows Unity Editor with Debug code optimization. Restart the server to use it.
- `unity_visual_pick` maps camera pixels or regions to opaque mesh renderers, material slots and prefab ancestry. `unity_refactor` previews and applies semantic serialized-field renames and verifies the result after reload. Both require the updated Editor package.
- `unity_explain` traces serialized properties through prefab overrides, identifies possible animation and layout drivers, compares material variants with shader defaults, and shows UI Toolkit declarations on Editors with compatible style matching.
- `unity_debug_timeline` records a rolling Play mode history of named watches, logs, optional button edges and markers. A condition can retain samples on either side of a transition and capture a PNG.
- `unity_inspect_references` identifies incoming references by owner, component, serialized property and subasset. Bounded scans report unresolved owners. Opening closed scenes requires opt-in.
- `unity_guarded_edit` previews and applies changes only when expected serialized values still match. Scene changes use Undo. Prefab writes return a recovery checkpoint guarded by hashes of the prefab and its metadata. These four tools need the updated Editor package.
- `unity_player_journey` can capture named checkpoints, compare reviewed PNGs, check UI visibility and center hits, and return a contact sheet and pixel differences. Install the updated server dependencies and restart the server. No player code changed.

### Changed
- The unfiltered discovery summary caps descriptions at 96 characters. Request individual schemas for full parameter descriptions.
- CLI output includes launcher paths, PowerShell guidance and startup diagnostics. `unity_get_status` replaces the ambiguous `hosts[].entryPresent` with `foreignEntry: true` for a different installation. Reload reports always include `inProgress`.
- On Unity 6.6 and later, `ensureFresh` continues incomplete checks within the call budget before running commands, menu items or tests once. Incomplete checks report timing and how to detach.
- Asset-writing EditMode tests have the `WritesProjectAssets` category. Run the full suite in a disposable project.
- Text files use LF across clones and archives. Updating a Windows embedded copy or skill may rewrite its text files once. Projects pointing directly to the package may recompile once.
- `unity_list_tools` matches multiword searches against action names, ranks matches and returns action templates and parameter hints. This requires a server restart.

### Fixed
- CLI project and skill paths expand a leading tilde, and unknown commands fail before Editor discovery.
- Embedded package and skill installs leave matching files untouched. Package updates preserve linked files and record actual write times for changed files.
- Source freshness checks avoid redundant reimports after a large update. Reload reasons survive licensing messages and stay associated with the correct reload.
- Transactional batches reject sprite-sheet writes and guarded prefab writes. Asynchronous reference scans and active trace controls run outside batches. Restoring a checkpoint checks for dirty assets and can verify metadata hashes.

## 1.0.3 — 2026-12-12

### Fixed
- A start that Node stops at a folder this process may not read now reports `package-path-denied` (exit 90) and the `--preserve-symlinks --preserve-symlinks-main` command also when a link (a symbolic link or a Windows junction) lies above that folder. Past such a link Node names the folder under the link's target, so the launchers, the startup line and `--preflight` reported `package-unreadable` (exit 83) instead (the startup line `temp-not-writable`, exit 86, when that folder lies in the temp folder), and `--preflight` failed with both flags given where it should only warn. For the same reason, the startup line now reports a file or folder of the package that Node names under the link's target as `package-unreadable` (exit 83), not as `temp-not-writable` (exit 86), `server-crash` (exit 80) or, for a missing module of its `src` folder, `dependencies-missing` (exit 82). A folder reached through a link inside the package, such as a linked `node_modules` folder, is not counted as on the path to the package.
- The startup line reads a path with a quote in it, such as `C:\Users\O'Brien\…`, in full from Node's error. It cut the path at the quote, so a start that failed there was reported as `server-crash` (exit 80) or `dependencies-missing` (exit 82) instead of its class, such as `package-path-denied` or `temp-not-writable`.
- On Windows, the startup line hides the account name whole where tsx names its temp folder after it (`tsx-<user>`), also a name with a quote, a space, a `)` or a backtick in it, such as `John Smith`. Before, it hid the name only up to such a character and showed the rest.

## 1.0.2 — 2026-12-12

### Added
- `node bin/cli.cjs call <tool>` reads its params from a file (`call <tool> '@params.json'`, relative to the current folder) or from standard input (`call <tool> -`), as UTF-8 or as UTF-16 with a byte-order mark. Use them in Windows PowerShell 5.1, which removes the double quotes inside an inline JSON argument. A 5.1 pipe sends ASCII unless `$OutputEncoding` is set to UTF-8 first; the CLI's help and errors show that line.

### Changed
- The CLI checks a call's params before it looks for an editor, and sends nothing when they do not parse. When inline JSON arrives without its double quotes, the error names Windows PowerShell 5.1 and cmd.exe and the file and standard-input forms. Extra arguments after the params are refused instead of ignored.
- CLI exit code 4 means that Unity accepted the call and still holds it as a job: do not send it again, wait for it with `call unity_job '{"action":"wait","jobId":"<id>"}'`. It replaces exit 1 for an `EDITOR_BUSY` answer with a `jobId` and for a `run_command` `TIMEOUT` with a `continuationJobId`.

### Fixed
- `node bin/cli.cjs call` no longer gives up on a call the Editor queued behind other work. When the Editor answers `EDITOR_BUSY` with a `jobId` for a queued call, the CLI waits for that job on the same Editor, for up to 10 minutes. When the job ends, it prints the tool's own answer, or on stderr the error the job recorded, with `followedJob`. When the outcome cannot be known (a domain reload interrupted the job, the Editor exited, the job is gone, or nothing was recorded), it prints `jobId`, `jobState`, `terminal:true` and `resultKnown:false` on stderr and exits 1. `--job-wait <ms>` changes the limit; `--job-wait 0` returns at once with exit 4. A call held behind a dialog or a stalled Editor still returns at once with exit 4.
- In a sandbox that lets a process read the unity-mcp folder but not a folder above it, Node stops with its own `EPERM … lstat` error before `bin/cli.cjs`, `bin/launch.cjs` or `--preflight` runs. Starting Node with `--preserve-symlinks --preserve-symlinks-main` now works, because both launchers pass the flags on. A start that still fails on such a folder reports the new class `package-path-denied` (exit 90) instead of `server-crash`, and `--preflight` warns about it. The troubleshooting guide describes the error and the command to use.
- Entering Play mode no longer reports unchanged scripts as changed (`sourceFresh:false`, or `STALE_ASSEMBLIES` from `unity_run_command`). When Play mode starts, Unity lists the project's scripts again as imported. The Unity package now records each script's time and size when an editor compile starts. When no compile on record covers the loaded code (the Editor opened without compiling, or the package did not see the compile), it records them after the domain loads (in a large project over several editor ticks), keeping only scripts older than the loaded build of their assembly. A script in Unity's Play-mode list with the recorded time and size, and not newer than the last compile that rebuilt its assembly or the session start, no longer counts as changed. A script edited during Play, and any other import, is reported as before. Needs the updated Unity package.
- `unity_run_command`, `unity_execute_menu_item` and `unity_run_tests` check script freshness with the same time budget as `unity_manage_editor` `get_state`, so they no longer report an incomplete check while `get_state` reports fresh sources. When a check cannot finish, `staleSources` says how many inputs were not checked, names some of them or the folder where the scan stopped, and points to `ensureFresh:true`. Needs the updated Unity package.
- `unity_editor_log` `section:"reload"` no longer reports a finished domain reload as still running when hundreds of log lines, such as Burst output, come between its begin and end lines. It also reads the end line that Unity 2022.3 and later write, so `completedSeconds` appears on those versions and a development player's reload no longer shows as in progress.

## 1.0.1 — 2026-12-11

### Fixed
- Reinstalling the agent skill with `unity_install_package` or `node bin/cli.cjs skill install` now makes the skill's `references/` folder match the release, so reference files the release no longer ships are removed. Hosts that take a skill folder (Claude Code, VS Code, Codex and the other `.agents/skills` hosts) kept them before, because the installer only copied the new files over the old ones. Files and folders you keep at the top of the skill folder stay; files added inside `references/` do not. A file that would be removed but is in use is reported, and a later reinstall removes it.
- The skill installer no longer writes through or replaces links in skill folders. A skill folder that links to a copy outside the project's own skill folders, such as a development clone, is left as it is, and so is a link inside one, unless it sits in a folder inside `references/` that the release does not ship. `unity_install_package` reports what it left, and its `dryRun` preview reports a skill folder it would leave. A skill folder linked to another host's skill folder in the same project, such as `.claude/skills/unity-mcp` linked to `.agents/skills/unity-mcp`, is still updated, and that folder is created if it does not exist yet.

## 1.0.0 — 2026-12-11

First public release. From this version on, the server, the Unity package and unity-mcp-ui share one version number. The changes below are relative to the last private build (server 2.22.0, Unity package 0.22.0).

### Added
- A documentation site, built with VitePress from the repository's own Markdown and published with GitHub Pages: the guides, the agent skill's domain guides and the generated tool list.
- `npx tsx scripts/tool-size.ts` measures the tool list the server advertises, per profile and per tool, without a Unity Editor. A test keeps both profiles and the largest tool within fixed limits, and the README states the size of each profile.
- A tool can keep reference text apart from its description: `Details` on `[MCPTool]` in the Unity package, `details` on local tools. `tools/list` carries the description and the pointer `Full reference: unity_list_tools {tools:["<name>"]}.`; `unity_list_tools` appends the reference text to full descriptions and searches it with `query`. An older server ignores the field, so Unity tools lose their reference text until the server is updated too.
- `disabledTools` in `ProjectSettings/UnityMCP.json` lists tools that the Editor refuses for every client, including the CLI and servers started without `UNITY_MCP_DISABLED_TOOLS`. Calls get `TOOL_DISABLED`, a batch operation fails with `TOOL_DISABLED` as its code, and the Editor leaves the tools out of its tool list. A call that already ran or was cut off by a domain reload keeps its real answer when re-sent. An edit applies to the next call. A file that cannot be read keeps the last list read in the Editor session, across domain reloads too; with none read yet, a file that mentions `disabledTools` makes the Editor refuse every tool call until it is fixed. The list covers tools the Unity package runs: tools the server runs itself (`unity_cli`, `unity_open_project`, `unity_install_package`, `unity_pipeline`, `unity_player_command` and the like) can only be blocked with `UNITY_MCP_DISABLED_TOOLS`. Without the field nothing changes. Needs the updated Unity package.
- `unity_doctor` check `plugin-version` warns when an editor runs another Unity package version than the server bundles. The detail names that editor's project, and the fix follows how that project installs the package. When the project already asks for the bundled version, it says Unity has not resolved or imported it yet.
- `unity_doctor` warns, as `workspace-mcp:<host>:plugin-cache` or `user-mcp:<host>:plugin-cache`, about a host entry that starts the server from an earlier version folder of the Claude Code plugin.

- Icons: the Claude Code plugins unity-mcp and unity-mcp-ui have listing icons (`.claude-plugin/icon.png`), and the documentation site has a matching favicon, PNG and touch icons, a social card for link previews, per-page link-preview titles and a sitemap. The SVG masters are in `website/brand/`.

### Changed
- The server advertises a 25-tool core by default instead of all 91 tools: about 12,500 tokens of tool definitions per session instead of about 61,700. Besides the tools of the earlier `core` profile, it includes `unity_open_project`, `unity_apply_text_edits`, `unity_find_in_file`, `unity_manage_transform`, `unity_find_scene_objects`, `unity_find_project_assets` and `unity_camera_capture`. Every other tool stays callable through `unity_call`, and `unity_manage_tools` advertises more during a session. Set `UNITY_MCP_PROFILE=full` to advertise every tool, as before.
- Tool results are compact JSON on one line, which costs fewer tokens. Set `UNITY_MCP_PRETTY_RESULTS=1` for indented results. The CLI still prints indented JSON.
- `unity_list_tools` returns one-line summaries unless it is given tool names; `descriptions:"full"` or `"summary"` chooses either way. Hints appear only when they apply, and a summary says when it shortened a description.
- The agent skill's `SKILL.md` keeps the short forms and rules; the detail moved into reference files the agent reads when a task needs them. Cursor and Kiro keep copies of these files in the project: run `unity_install_package` again to refresh them.
- The Claude Code plugin declares its MCP server in `.claude-plugin/plugin.json`. The package root no longer has a `.mcp.json`.
- The package reads its repository and documentation links from `package.json`, which names https://github.com/Deathwing/unity-mcp, and the plugin installs as `unity-mcp@unity-mcp` from the repository's own marketplace. The marketplace pins both plugins to the release tag, so an install or an update gets a released version, never unreleased work on `main`.
- `unity_install_package` with `source:"github"` writes the git URL pinned to the server's release tag, `https://github.com/Deathwing/unity-mcp.git?path=unity-plugin#v<version>`, so a server installs the Unity package of its own release. An equivalent URL that already has that tag is left as it is written. `unity_get_status` reports the pinned URL as `githubPackageReference`.
- When the server runs from Claude Code's plugin cache, `unity_install_package` without `source` installs the release's git URL instead of a `file:` path into the per-version plugin folder, which Claude Code removes some days after a plugin update. An explicit `source:"local"` there, and MCP entries written for other hosts, get a warning. Running it again after a plugin update repoints those entries at the new version instead of adding a second entry, and removes a working folder (`cwd`) that pointed into the replaced version. A session that still runs a version Claude Code has replaced (its folder holds `.orphaned_at`) leaves entries of the current version alone, and its `unity_doctor` does not flag them. Anything it does write gets a warning that it stops working once that folder is removed, with the advice to restart Claude Code and run the install again.
- The Copilot worker agent moved from `agents/` to `host-assets/copilot/`, so Claude Code no longer loads it as a plugin subagent. Installs still copy it to `.github/agents/`.
- The agent skill pre-approves the unity-mcp tools with server-level rules, which also match the tool names of the Claude Code plugin, so plugin users no longer get a permission prompt per tool while the skill is active.
- The Unity package manifest links the documentation site, the changelog and the license, which the Package Manager shows.
- `node bin/cli.cjs --help` and the CLI's hints name `node bin/cli.cjs` instead of `cli.ts`.
- `unity_pipeline` no longer lists animation and Timeline authoring among the commands it adds: `unity_manage_animation` and `unity_manage_timeline` cover them natively.
- Shorter tool descriptions: the default `core` list shrinks from 64 KB to 50 KB (about 16,000 to 12,500 tokens), the `full` list from 315 KB to 247 KB (about 78,800 to 61,700 tokens), and the no-filter `unity_list_tools` answer under `core` from 20.9 KB to 19.8 KB. Worked examples, result shapes, edge cases and long option lists moved into each tool's reference text. Every action name, every required parameter and the `confirm` and `dryRun` rules stay in the advertised schema, and object-handle parameters share one wording.
- macOS: `unity_open_project` starts the editor through LaunchServices (`open -n`) instead of as a child of the MCP server, so Unity's own Accessibility grant applies to it rather than the MCP host's (which native dialog detection needs). The environment is passed with `--env` and the pid is looked up after the launch; the editor's exit code is no longer observed.
- macOS native dialog support (Accessibility API) is no longer marked experimental. Verified on Unity 6000.6 / macOS 27: reading save prompts, answering by label, `buttonIndex` and `key`, unknown labels refused, `set_policy`, Unity-drawn modal windows and a soak with the watchdog polling. Answering stays opt-in (`UNITY_MCP_NATIVE_DIALOGS=1`).

### Fixed
- Running `unity_install_package` again without `source` keeps a git URL install instead of replacing it with a `file:` path, and says how to move it to the running release.
- Git URLs of the Unity package are recognised in every spelling Unity accepts (any case in scheme and host, https, http, git:// and ssh forms, with or without `.git` or a trailing slash, `path=/unity-plugin`, any `#` revision) by `unity_get_status`, `unity_doctor` and `unity_install_package`.
- On Windows, when the Unity project and the server are on different drives, `source:"local"` writes an absolute `file:` path with a warning instead of an invalid reference.
- `unity_doctor`'s `package-installed` check fails when the folder a `file:` reference points to no longer holds the package.
- With `CLAUDE_CONFIG_DIR` set, `unity_install_package` reads Claude Code's user settings from `$CLAUDE_CONFIG_DIR/settings.json`, so an enabled unity-mcp plugin no longer gets a duplicate `.mcp.json` entry and skill copy. The check for other Unity MCP servers reads user- and local-scope servers from `$CLAUDE_CONFIG_DIR/.claude.json`.
- Host entries that start unity-mcp from a Claude Code plugin cache folder are reported as another unity-mcp install. Paths written with backslashes, as in a config written on Windows, are recognised on macOS and Linux too.
- The Editor and development players answer a request whose JSON does not parse with an `INVALID_REQUEST` error that carries the request id, instead of leaving it unanswered until the caller's timeout. Needs the updated Unity package; rebuild development players.
- `unity_install_package` recognises a hand-written entry whose path starts with a home-folder variable (`${userHome}`, `~`, `$HOME`, `%USERPROFILE%`) when the server is cloned directly in the home folder. Such an entry was not taken for this install before.
- Unity package tests that need the Input System skip when Active Input Handling excludes it, instead of failing.
- macOS: piped CLI output (`skill show`, `list --schemas`) no longer stops at 64 KiB; the CLI exits only after stdout and stderr drain.
- macOS: explicit player discovery directories under `$TMPDIR` are accepted (`/var` and `/tmp` link to `/private/…`).
- macOS: process-identity lookups no longer come back empty when a listed pid is above 99999.
- macOS: editor start times are read from `ps`, so status and doctor recognise an editor `unity_open_project` launched and the initial-import check has a start time.
- Safe Mode is reported when Unity enters it without CS errors (a startup compile the build system cancelled), and no longer after 'Exit Safe Mode' was clicked.
- UI Toolkit text input: Ctrl/Cmd + a letter no longer types the letter into the field (macOS inserted it).
- `manage_dialog get` no longer says no dialog is blocking the editor when native detection is unavailable (macOS without the Accessibility permission).
- Play mode that produces no frames while the editor keeps ticking is reported as `playFrozen` by `unity_get_status`, `unity_doctor` and `manage_editor is_playing`. On macOS, Unity pauses play when the editor loses focus with Run In Background off; the report says so and gives the resume that works (`Application.runInBackground` from false to true; `manage_project_settings` does not resume it). `manage_editor play` warns when it starts in a background editor with the setting off, and `simulate_input`'s frame-stall error gives the same cause.
- macOS: `record` notes on start and stop that a background editor renders only about 10 frames a second, so a higher capture rate skips slots.
- Status and doctor name a script compile that Unity's build system failed ("Internal build system error", no CS errors) when it leaves the editor without its scripts, instead of "may still be loading".
- macOS: an answer through the Accessibility API is reported as `clicked` when the dialog closes. A button that ends the modal session makes AXPress report `kAXErrorFailure`, which was returned as a failed answer although the button took effect.
- macOS: a modal window Unity draws itself (`EditorWindow.ShowModal`) is reported as kind `unity-modal`, `answerable:false`, as on Windows, instead of an answerable dialog without buttons.
- macOS: without the Accessibility permission, the report names the app macOS checks. That is the app that started the editor as its child process (e.g. a terminal), and the fix gives the `open -n -a` command that starts the editor on its own. The restart advice is gone (a grant applies to the running editor). In answer mode an editor started on its own asks macOS once to add it to the Accessibility list.
- `manage_dialog` errors from the editor keep their code and fields on macOS and Linux (an unknown button is `INVALID_ARGS` with `availableButtons`), instead of `LOCAL_TOOL_ERROR` with the editor's answer as text. In detect mode the refusal carries `answerable:false` and `userActionRequired:true`.
- `unity_player_journey`, `unity_profile_player`, `unity_preview_asset` and `unity_asset_transaction` report a constituent tool that `UNITY_MCP_DISABLED_TOOLS` or the Editor's `disabledTools` blocks as `TOOL_DISABLED`, instead of a generic local tool error.

### Security
- Other users' accounts can no longer read the Editor's port file, which carries the session token. Earlier packages wrote it with default permissions, so on Linux every local account could read the token from `/tmp`. The file now has mode 0600 on macOS and Linux. On Windows it keeps the temp folder's access entries except those for broad groups such as Everyone and Users, so sandbox accounts that were given the temp folder, such as Codex's, still read it. The file grants the current user alone when those entries cannot be trusted: a broad group may change the folder's permissions or rename it (as in a shared `C:\Temp`); a link on the way to the folder was made by another account, or a broad group may change or delete it, with every junction and symbolic link followed hop by hop to the real folder; a drive letter on the way is mapped to a folder with `subst`; the temp folder is on a network share; or something on the way cannot be read or followed. The checks run just before the file is created, so an account that may rename a folder above the temp folder, or swap a folder on the path in between, is not covered (see SECURITY.md). Each rewrite goes to a new file that is renamed into place, so readers never see a partial file. Updating the package inside a running Editor starts a new session token, so a token an earlier package wrote into a readable file stops working. Needs the updated Unity package.
- On macOS and Linux the server, the CLI and the launcher's startup check skip, unread, port files that another account owns or that are not regular files, so a file planted under a project's name is never used.
- `unity_doctor` no longer fails its discovery-access check over another account's port file in a shared temp folder when an editor was found. It still fails, with the sandbox advice, when the unreadable file is the project's own (it names both uids on macOS and Linux), or when nothing was readable.
- A rejected handshake no longer logs the first 8 characters of the supplied and the expected session token. The console line names short SHA-256 fingerprints instead. Needs the updated Unity package.
- The Unity package refuses JSON nested deeper than 128 levels. Before, a short line of brackets from any local process, sent before authenticating, overflowed the stack and ended the Editor or a development player. Needs the updated Unity package; rebuild development players.
- The Editor reads at most 4096 bytes of a connection's first line before the handshake, instead of up to 4 MiB. Needs the updated Unity package.
- Development players read at most 4096 bytes per line before the handshake and 4 MiB after it, close a connection whose first line is over-long, not valid UTF-8 or not a valid hello, and close one that has not completed the handshake within 5 seconds. Rebuild development players.
- On macOS and Linux, development players create their discovery file, which holds the session token, owner-only (mode 0600). Where libc cannot be bound they log one warning and write it as before. They read discovery files only up to 64 KB and, where libc can be bound, without blocking and without following links, so an entry another account creates under a discovery file's name in a shared `/tmp` cannot freeze the player at startup or exit. Rebuild development players.
- On macOS and Linux the server skips, unread, player discovery files that another account owns or that are not regular files.
- Lockfile refreshes of the MCP SDK's dependencies for the open advisories: `cross-spawn` 7.0.6 → 7.1.2, `hono` 4.13.14 → 4.13.24 and `@hono/node-server` 2.1.5 → 2.1.11.
- Documentation site: `vite` is pinned to `^6.4.6` with an npm override (VitePress 1.6.4 asks for Vite 5, which has no patched release), which also brings `esbuild` 0.25.12. The built pages are unchanged.

## Before 1.0.0

Earlier server and Unity package versions are listed in the [pre-1.0 development history](docs/pre-1.0-history.md).

[Unreleased]: https://github.com/Deathwing/unity-mcp/compare/v1.6.3...HEAD
[1.6.3]: https://github.com/Deathwing/unity-mcp/releases/tag/v1.6.3
