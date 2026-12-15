# Unity MCP 1.3 release guide

The release exercise is a playable Unity 6 project called Asterion. Collect three survey prisms, cross a suspension bridge and reopen the observatory. A missing deck makes one objective impossible. Record the failed run, inspect the scene, review a repair, then repeat the objective.

The full catalog has 143 tools. A new client sees 25 by default and can request the complete schemas it needs. Each checked item describes the implemented scope. The final section records platform coverage and checks that need a specific game’s data.

## Foundation

- [x] [Installation](install.md) distinguishes line-ending changes from content changes in the preview and preserves the exact package bytes when applied.
- [x] [Connection diagnostics](troubleshooting.md) report occupied slots and flag unverified version information from a matching Editor after a capacity refusal.
- [x] Test runs reject undeclared arguments, check [unsaved scenes and prefabs](configuration.md#unsaved-changes-before-tests) and scope unfiltered runs to project tests. Play Mode exit can satisfy waits on the Editor's play state.
- [x] [Scene handles](session.md) bind persisted object identities to the project. Reject ambiguous and foreign targets. Resolve saved objects across renames and reopens.
- [x] [Scene subscriptions](session.md) poll bounded sets of objects for changes and removals. A stale cursor requests a resynchronization.
- [x] [Agent coordination](workflow-session.md) uses named advisory claims with expiry, revision checks and takeover. Participants must coordinate on the same name.
- [x] Asset transactions checkpoint reviewed asset and prefab operations before a final scene Undo group. Lost replies require inspection before recovery.
- [x] [Project-aware discovery](agent-discovery.md) ranks enabled tools using task terms, package declarations and the connected Editor's registry.
- [x] [Workflow recovery](workflow-session.md) records step outcomes and blocks new steps until an interrupted operation is reconciled.
- [x] Offline HTML reports summarize journal outcomes and user-supplied evidence. Review evidence for sensitive data before sharing.

## Gameplay and creation

- [x] The [play agent](play-agent.md) chooses missing objectives, tries approved alternative waypoints and records stuck states. A compatible development-player adapter is required.
- [x] [Replay](replay.md) records movement commands, outcomes and observations. Scrub or compare recordings offline, then verify the route against a running player. This checks observed states at action boundaries.
- [x] [Scene perception](scene-perception.md) projects world points, picks bounds, estimates occlusion and suggests surface locations.
- [x] [Level construction](level-builder.md) generates editable islands, roads, bridges, interiors, caves and groves. Regeneration protects locked areas.
- [x] [Character inspection](character-lab.md) maps humanoid bones, compares rigs for retargeting, checks skin weights, samples clips and previews two-bone IK.
- [x] [NPC rehearsals](npc-lab.md) evaluate perception, navigation, remembered sightings and decision transitions without moving the observer.
- [x] [Cinematic direction](cinematic-director.md) plans, plays and records camera paths with cuts and transitions. Bake sequences to editable animation clips.
- [x] [Quest analysis](game-systems.md) checks branching dialogue, flag transitions, missing targets and unwinnable routes.

## Engineering and quality

- [x] [Save migrations](game-systems.md) validate JSON schemas, fallback fixtures and corruption detection on private copies.
- [x] [Physics experiments](physics-lab.md) run drop, spring, fixed-joint breakage and vehicle suspension trials in isolated 3D physics scenes.
- [x] [Shader experiments](shader-lab.md) cover template authoring, import diagnostics and visual variant comparisons on the active graphics backend.
- [x] [Accessibility tests](soak.md) exercise gamepad navigation, input timing and reduced motion through opt-in player commands.
- [x] [Build engineering](build-matrix.md) compares platform reports, attributes size changes and evaluates size budgets.
- [x] [Multiplayer testing](soak.md) exercises synchronization, disconnects, recovery and repeated sessions with cleanup.
- [x] [Economy simulation](game-systems.md) compares seeded variants, resource shortages and optional observed clear rates.
- [x] [Asset preparation](asset-pipeline.md) covers import settings, texture packing, geometry checks, LODs and colliders.
- [x] [Optimization](optimize.md) measures a renderer shadow change with paired camera images, caster counts and optional render and readback timings. A guarded checkpoint supports reverting the trial.
- [x] [Repair](repair.md) checks the build scene list and explicit scene targets, previews supported edits and verifies outcomes. Ambiguous asset references require review.

## Showcase and verification

- [x] Editable Unity 6 showcase with a saved scene, procedural source, player commands, sample data, reset and a repeatable Play Mode exercise.
- [x] Windows development-player runs demonstrated a blocked crossing after two prisms and a successful run after reset. Replay matched all five recorded states on the successful route.
- [x] In a separate saved-scene trial, disable the bridge, save and reopen the scene, preview the activation, apply the reviewed hash, accept, save and verify the restored bridge on reopen.
- [x] Two local players completed two multiplayer cycles with disconnect and reconnect, virtual gamepad input, 250 ms and 500 ms timing windows and reduced motion.
- [x] The development preview uses five directed shots from the editable scene. The shots illustrate the tests. The measurements come from the player and Editor runs.
- [x] Node 22 tests, typecheck, generated catalog verification, documentation build and Unity 6 and 2022.3 EditMode suites.
- [x] In a disposable Unity 6 Editor with one client slot, a second CLI process reported the occupied slot, marked the cached version unverified and suggested reusing the existing connection. The first client continued working.
- [x] The same live session rejected a misspelled filter and refused an unsaved scene. An explicit save then ran one project test, excluded a category, skipped 2,355 package tests and restored the Editor mute setting. Stopping Play Mode satisfied a fully qualified wait and interrupted a wait bound to a project type of the same name.
- [x] A live Unity 6 run started the explicit cancellation fixture, canceled it through the Test Framework, verified the final audio state and completed a subsequent project test.

| Development suite | Passed | Skipped | Failed |
| --- | ---: | ---: | ---: |
| Node 22 | 1,136 | 8 | 0 |
| Unity 6000.6.4f1 EditMode | 2,302 | 54 | 0 |
| Unity 2022.3.62f2 EditMode | 2,264 | 31 | 0 |

### Additional package coverage

Separate Windows projects enabled both input backends, Shader Graph, Memory Profiler 1.1.12 and FFmpeg. The Unity 2022.3 project also included 2D Sprite. These focused runs repeat tests from the full suites. The last column counts previously skipped cases that passed by matching their full test names.

| Editor and Input System | Passed | Skipped | Failed | Previously skipped, now passed |
| --- | ---: | ---: | ---: | ---: |
| Unity 6000.6.4f1, Input System 1.20.0 | 141 | 3 | 0 | 49 of 54 |
| Unity 2022.3.62f2, Input System 1.14.2 | 358 | 4 | 0 | 22 of 31 |

With Input System 1.7.0 the Unity 2022.3 run had one failure. A standalone reproduction confirmed an [active binding assertion](troubleshooting.md#input-system-reports-a-missing-active-control) when devices join. The same test and both standalone binding orders passed with 1.14.2. The remaining skips cover platform-specific file handling, interactive Editor UI, API availability and the separately exercised cancellation fixture.

## Release candidate checks

The Windows candidate passed 1,134 Node tests and all 45 UI tests. Two Git checks require a checkout, and eight platform checks ran on macOS. With both input backends, Shader Graph, Memory Profiler and FFmpeg, the full Unity 6 suite passed 2,350 tests with eight skips. Unity 2022.3 passed 2,324 with twelve skips. No tests failed in these final runs.

Shader Graph can install SRP Core without post-processing effects. The rendering tests verify that missing effects leave no partial objects or profiles. All 16 rendering tests passed with core rendering alone and all 22 passed with URP 17.6.0.

## Release, platform and game checks

- [x] [Physical Android testing](android-device.md) on an ARM64 phone running API 37. A native test activity confirmed a tap and swipe. The final 497 Android UI frames met the 24 ms p95 budget with 16 samples and no gaps. The temporary app was removed.
- [x] Asterion passed the Android ARM64 development-player exercise. Four taps produced three pickups and a portal win. A left swipe reset the inventory and win state. The instrumented player recorded nine 180-frame windows. Android UI counters exposed no Unity frames.
- [x] A clean install of the 1.3.0 candidate on Windows confirmed the matching server and Editor package. The standalone showcase resolved its bundled package and passed the Play Mode expedition after extraction.
- [x] On macOS 27.2 arm64 with Node 22.14.0, the candidate passed a fresh install, CLI quest analysis, ten Node checks and four Unity tests. Unity 6000.6.4f1 built a native development player. The authenticated run collected all three prisms, won at the portal and reset successfully.
- [x] On Amazon Linux 2 x86-64, a Unity 6000.6.4f1 Dedicated Server development build passed the headless expedition with a private runtime from the Unity Linux SDK. The player authenticated over loopback, stopped at the missing bridge, crossed after repair, won at the portal and reset. Graphical Linux desktop playback remains untested.
- [ ] Verify a clean install from the published `v1.3.0` tag and confirm the server and Editor package versions.
- [ ] Run larger multiplayer load tests against an adopting game's actual transport. The island uses two loopback clients.
- [ ] Validate each project's save isolation, reset, movement and economy adapters on its own fixtures. Profile target hardware before making frame-rate claims.

## Upgrading to 1.3.0

Use the 1.3.0 server and matching Editor package. Restart long-lived MCP clients or servers to pick up server changes. Rebuild development players after changing the runtime or adding game-specific commands. The regular Windows showcase is for playing the scene. The automation commands require the development build.
