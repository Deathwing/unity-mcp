# Unity MCP 1.4 release guide

**Asterion and the Last Ferry**

13 December 2026 • [Changelog](../CHANGELOG.md)

A checked box requires a test or a recorded demonstration. The release covers 32 of 33 items. Item 28 records partial coverage. Physical Android testing was skipped for this release.

## The promise

Give an agent an empty Unity 6 project, an approved art kit and a short mission brief. It should build a playable mission, show its work in the Editor, prove that a player can finish it, and leave the designer with ordinary editable Unity assets. A second project should be able to use the testing and debugging features without adopting the example game's code.

## The demo

A storm cuts power to Asterion’s harbor. Two players need to bring the last ferry home. There is one battery, a lighthouse and a dock crane. The players can power the crane to clear a shortcut or reach the lighthouse by the cliff path. Both routes must still let them recover the battery and signal the ferry. A solo player can finish both routes too.

During the demo, save immediately after installing the battery in the crane. Quit and reload. An intentionally faulty build forgets which socket holds the battery. The faulty checkpoint omits the cell. The loader rejects it before it can corrupt the running mission. Show the last correct state, the first missing value and the affected save mapping. Preview a fix in an isolated copy, replay the same save, retrieve the battery and bring the ferry in. Retain the failing save as a regression fixture.

**The design rule** is that every feature below must solve a problem a second game could have. Keep harbor names, assets and mission rules in the showcase.

## What changes from 1.3

| Area | Starting point in 1.3 | Proof required for 1.4 |
|---|---|---|
| Playable systems | Quest, save and economy checks use offline fixtures. | The checker and the running mission read the same authored rules. Swapping the price or a prerequisite changes both. |
| Art direction | Level recipes, world scattering and individual asset edits. | A designer approves one kit revision across two areas with a hand-edited prefab override preserved. |
| UI flows | Element editing, interaction and screenshot checks. | A mission event updates the HUD, save, pause and resume flows. A controller and a touchscreen can each complete the journey. |
| Playtesting | The play agent visits named collectibles and an exit using a game adapter. | A player can plan alternative routes, spend and recover a scarce resource and resume after being interrupted. |
| Debugging | Replay compares observations at actions. Other tools inspect state and trace selected writes. | Selecting a failed moment reveals the first observed difference, related evidence and a reproducible test. |
| Review | Current repairs handle a few activation and enablement changes. | Compare several coordinated code, scene and asset changes in isolation, then accept the verified subset or reject it without touching unrelated edits. |
| Hardware and multiplayer | Android checks, desktop players and two-client showcase tests exist. | Two real clients share mission state across a disconnect. The same test runs on a second machine and reports the exact builds and evidence. |

## Delivery checklist

### 1. Make one playable rule work end to end

- [x] **01** Define a small set of game actions, requirements, state changes and invariants. Begin with pick up, install, remove, save and restore.
- [x] **02** Generate editable Unity components, ScriptableObjects and prefab references. Provide a mapping to existing game code so adopting teams can keep their own systems.
- [x] **03** Make example gameplay independent of the MCP connection and development builds. Keep automation commands out of normal players.
- [x] **04** Generate the first playable scenario and failure fixture from the same rules. A battery must have exactly one owner before and after reload.

**Stop and evaluate** if the first loop needs hand-written island-specific changes to the MCP package.

### 2. Give the designer a review window inside Unity

- [x] **05** Show the proposed hierarchy, changed prefab properties, source edits, costs and fixed-camera previews in an Editor window.
- [x] **06** Let the designer click a changed object, lock it, compare alternatives and accept or reject a coherent group of changes.
- [x] **07** Apply reviewed edits only if the underlying files and object identities still match the proposal. Block conflicts and keep unrelated edits intact.
- [x] **08** Demonstrate two dock layouts in disposable copies. Verify the selected change and reverse it. Preserve a manual edit made during the review.

### 3. Turn individual assets into a reusable environment kit

- [x] **09** Group approved models, materials, lights, audio and effects into an editable kit with source references, anchor points and variation rules.
- [x] **10** Produce day and storm variants for the harbor and lighthouse. Preserve overrides, hand-placed props and locked regions on regeneration.
- [x] **11** Compare the same camera views, route clearance, draw calls, memory and frame times. Include actual hardware and sample counts in comparisons.
- [x] **12** Rebuild the same kit in a blank second scene. A second identical run should produce no unexpected changes.

### 4. Author complete in-game interfaces

- [x] **13** Create a connected screen flow with the HUD, interaction prompt, map, pause, save slots, settings and ending. Start with UI Toolkit and document coverage for existing uGUI projects.
- [x] **14** Bind widgets to mission events and real values. Generate controller focus order, touch navigation and back behavior.
- [x] **15** Exercise narrow and wide layouts, safe areas, long translations and text scaling. Save screenshots tied to the exact failed interaction.
- [x] **16** Prove that switching input devices mid-mission, reloading and returning from settings do not lose focus or progress.

### 5. Play toward goals and find failures

- [x] **17** Expose approved actions, costs, observable outcomes and reset support through a small game adapter. Generate a starter adapter and a conformance test.
- [x] **18** Support alternative routes, resource ownership, timers and cooperative actions. Allow a designer to specify goals rather than a fixed route.
- [x] **19** Run cautious, fast and exploratory policies with known seeds, step limits and isolated saves. Track states visited, routes completed, stuck points and resource losses.
- [x] **20** Run 100 seeded solo trials. Every trial must report an outcome. Preserve unexpected results with the smallest reproducible sequence found and distinguish timeouts from confirmed blockers.

### 6. Explain a bug from the actual run

- [x] **21** Add a bounded recording window for opted-in inputs, tick numbers, game events, selected state, relevant writes and frames. Keep export local by default.
- [x] **22** Link the first differing observation to the most relevant recorded evidence. Distinguish a confirmed write from a suspected cause.
- [x] **23** Restore supported checkpoints in a disposable player. Report what cannot be restored, including untracked physics or external state.
- [x] **24** In the broken battery build, identify the missing save field, preserve the original save, test a fix in a disposable copy and produce a regression test that fails before and passes afterward.
- [x] **25** Repeat on a small unrelated Unity project using its own components and save format.

### 7. Prove it across machines and multiple players

- [x] **26** Start with two clients using a real game transport. Introduce jitter, loss and a disconnect during transfer of the battery. Verify recovery, identical ownership and no duplication.
- [x] **27** Expand to eight clients on approved test hosts. Record measured capacity separately from functional correctness.
- [ ] **28** Run the same mission on Windows and macOS with a Linux headless server and a physical Android client. Windows, macOS and Linux passed. The Android check was skipped. Signed iOS is a separate, optional check.
- [x] **29** Collect a single local report with version fingerprints, device details, failed steps, timing distributions, screenshots and links to replays. Label unavailable platforms explicitly.

## Reliability work alongside the first milestone

- [x] **30** Reuse an opted-in, project-matched Editor session for local verification when all client slots are occupied. Reject mismatched projects and stale Editor identities. Never send an accepted mutation twice.
- [x] **31** Distinguish unloaded audio from unsupported compression. Offer temporary loading with restoration after success, cancellation or failure.
- [x] **32** Check the full release chain from installed server to Editor package and development player. Show which process needs a restart, which package needs updating and which build needs replacing.
- [x] **33** Preserve the small default tool profile. Expand existing commands where the scope is clear. Verify catalog refresh after Editor discovery, reconnects and domain reloads.

## Evidence so far

- **01–02.** The MissionTests and FerryTests fixtures cover costs, deadlines, ownership, actor checks, UI callbacks, corrupt saves and both crossings. A generated definition and prefab retained their GUIDs on repeated generation and refused a conflicting edit. The packaged rules and audio fixtures passed on Unity 6 and 2022.3. See [mission authoring](missions.md).
- **03–04.** The Windows non-development build retains Missions and ScreenFlows and excludes the development bridge. The fixture exporter builds both checkpoints from the authored rules and validates the remaining four moves. The two crossings, reload and refusal of the defective save are covered by gameplay tests. A separate [standalone QA build](../showcase/QA/Standalone/README.md) completed both routes through the production UI with synthetic navigation. Four processes reproduced crossing, saving, restarting and loading from disk. Physical input on the regular binary remains a separate release check.
- **05–06.** The graphics-backed Studio run rendered the two candidate layouts. The accepted scene matched its preview and the reverted scene matched the baseline. The workbench callback test reviewed the selected target, locked and rejected proposals, and checked source changes and costs.
- **07–08.** Studio tests cover separate dock scene copies, layout selection and reversal, prefab inheritance, locked targets, unrelated transform edits and source-file changes. Five additional cases exercise source replacement, rollback, cleanup and concurrent edits. The graphics-enabled Unity 6 run passed all 12 Studio cases. See [Studio](studio.md).
- **09–10, 12.** Both [environment kits](environment-kit.md) generated day and storm scenes. A repeated preparation retained all three scenes. EnvironmentKitTests cover a second blank scene, unchanged second application, a locked area, an overridden light and a hand-placed crate.
- **11.** Eight paired camera views and [257 samples](../showcase/QA/Rendering/README.md) per crossing showed at least 1.20 units of clearance from active kit bounds for a walker of radius 0.24. At 1440 × 900 on an i7-9800X and RTX 2080 SUPER, Unity 6 on Direct3D 12 reported 927 day and 929 storm median standard draw calls. Across 300 offscreen samples each after 180 warmup frames, median allocated memory was 149.51 and 150.09 MiB. Wall-clock frame intervals were 1.08 and 1.14 ms at the median, 1.32 and 1.33 ms at p95. This fixed camera excludes the HUD and gameplay controls. No GPU frame timings were available.
- **13–16.** The [screen flow](screen-flows.md) tests completed synthetic controller-only and touch-only journeys, switched input, and verified automatic focus on load. The narrow layout wrapped a German save label at large type and scrolled it fully inside asymmetric safe insets. A deliberate assertion in a disposable copy captured the same panel pixels as the passing controller test. Wide captures use the live camera and UI Toolkit. Physical device input is qualified separately.
- **17–20.** The [mission agent](mission-agent.md) completed 100 seeded solo trials in an isolated Windows development player. All 34 fast, 33 cautious and 33 exploratory trials won. The routes split 65 cliff and 35 dock. A second campaign launched a fresh player for each seed. All 100 action sequences matched the first campaign, all won and all processes exited. Median end-to-end time was 5.015 seconds per seed and p95 was 5.803 seconds including startup and shutdown. There were no unexpected failures to minimize in this set. Unit tests distinguish a timeout from an unreachable goal.
- **21–23, 25.** The [recorder](mission-trace.md) found the missing battery mapping at tick 3 in a regression player. The correct player restored the cell in the crane and won. In a separate [observatory project](../examples/observatory/README.md), three actors completed the mission and the debugger identified a missing lens custodian at tick 2 in its own logbook. The sample documents the rules, handwritten integration and generated adapter separately. Checkpoint restore covers the mission facts and clock. Physics, the camera and network connections remain outside that guarantee.
- **24.** The [solo regression runner](ferry-solo.md) kept the defective save intact and repaired a separate copy using the observed owner. Two clean Windows imports repeated the [Studio source review](../showcase/QA/SourceReview/README.md) with the fault define enabled throughout. After recompilation, reversing the review restored the original source bytes and reproduced the identical broken save. All 20 Windows players exited. A Linux server built from the accepted source produced the same corrected save as Windows. Two fresh servers each rejected the original without changing state, then finished the route with the corrected save or the repaired copy.
- **26–27.** [Crew verification](crew.md) passed with two and eight independently authenticated Windows processes on a single loopback host. Each run committed the handoff while receipts were disconnected and dropped 20 packets during the outage. Each of the latest runs observed 14 repeated requests and one carrier after recovery. A separate two-host test put the captain on a Linux dedicated server and seven guests on Windows. The eight processes agreed at all 16 revisions. The captain committed the return transfer during a disconnect, with 21 dropped packets and 13 repeated requests before recovery. Every guest subsequently carried the cell and the last guest brought the ferry home. The private link carried game datagrams over an SSH stream. It measures correctness under injected loss and jitter. Native WAN UDP throughput remains unmeasured.
- **28.** The x86-64 Linux Dedicated Server completed both crossings after checkpoint restoration. The [macOS kit](../showcase/QA/macOS/README.md) receipt matched the 994-file source fingerprint. All 11 stages passed on arm64 macOS 27.2 with Unity 6000.6.4f1. The run covered 10 EditMode tests, three solo wins across both routes, checkpoint recovery, reproduction and repair of the missing owner, and a two-player handoff during a simulated disconnect on one Mac. The development players ran without graphics. Physical Android testing was skipped for 1.4.0. Signed iOS and physical input on the regular Windows binary remain unverified.
- **29.** The [local HTML report](mission-report.md) includes hardware, versions, timings, checksums, screenshots, replay links and the original Mac receipt. A clean import also generated all three scenes and exported the checkpoint fixtures.
- **30.** [Verification relay](verification-relay.md) tests exercise an occupied Editor, identity, authorization, project mismatch and stale sessions. A real project with all four configured slots occupied refused direct status and state connections. The opted-in relay returned the matched Editor identity and state for both calls. Mutations are excluded. In a separate live check the fifth client received a capacity error in 14 ms, doctor reported the admission failure while the Editor was ready, and a client reconnected when one slot opened.
- **31.** Six audio tests passed on both Editor generations. An unloaded synchronous clip was analyzed and returned to its original state. See [audio engineering](audio-engineering.md).
- **32–33.** The checkout server, loaded process, Editor and a selected development player were verified together. A domain reload disconnected both sessions and reconnected them to the same Editor. Both catalogs survived the reload, with 25 core tools and 147 in the full profile. These preview builds carried the 1.3.0 manifest version. During a separate 68-second synchronous command, a fresh connection received the identical Editor catalog in 27 ms. The command returned the expected result directly. A loopback fixture separately verified the overdue heartbeat continuation and retrieval of its original job without repeating the submission.

## Compatibility results

| Suite | Passed | Skipped | Failed |
|---|---:|---:|---:|
| Node 22.14.0 | 1,182 | 8 | 0 |
| Unity 6000.6.4f1 on Windows | 2,393 | 14 | 0 |
| Unity 2022.3.62f2 on Windows | 2,317 | 60 | 0 |
| Unity 2022.3.62f2 on Windows without graphics | 2,286 | 91 | 0 |
| Separate Unity 6 observatory project | 3 | 0 | 0 |
| Clean showcase from the Mac kit on Windows | 10 | 0 | 0 |

These results describe the development checkout. The Mac receipt and earlier Windows and Linux captures used the preview source before the version bump. Skips are excluded from pass counts.

## Upgrading to 1.4.0

Update the server and Editor package together and restart long-running MCP hosts. Refresh any generated mission adapters, rebuild development players and use `unity_doctor` with the target player to verify the running versions. Update the optional UI plugin to 1.4.0 as well.

## Release criteria

1. Rebuild the playable mission from a clean checkout and documented inputs. Repeat generation without damaging designer changes.
2. Finish both routes in a normal player with the MCP server closed. Verify save and resume in both routes.
3. Reproduce the seeded failure, review a proposed fix, rerun it on a second target and demonstrate rollback.
4. Demonstrate reuse of the goal runner and debugger on a different game. Record custom integration effort.
5. Pass the server, plugin, documentation and cross-platform checks. Test shared code on Unity 6 and Unity 2022.3. Document version-specific features and unavailable hardware.
6. Ship the editable showcase, the broken and fixed test fixtures, a short setup guide, a reproducible QA report and a launch film showing real Editor and player footage.

## Scope decisions

Start with the battery loop, the review window and one instrumented player. Hold the larger art pass and distributed runs until that loop works. Avoid requiring a separate game engine, universal simulation rewind or automatic changes to a designer’s working scene. A new tool earns a place when an existing workflow cannot express the operation clearly.
