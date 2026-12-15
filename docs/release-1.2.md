# Unity MCP 1.2 release guide

Version 1.2 shipped sixteen workflows. Each checked item has tests and documentation. The verification notes record the hardware and projects used for this release. The default tool profile exposes advanced schemas on demand.

## First six workflows

- [x] **Runtime Inspector** — browse a live development player, inspect exposed fields, compare clients, sample changes and collect state on failed assertions.
- [x] **Playtest Lab** — launch trusted development builds in isolated profiles, run seeded scenarios with multiple clients and repeated trials, keep evidence and clean up.
- [x] **Causal debugging** — locate managed writers, trace instrumented assignments with source and stack evidence, and separate observations from possible causes.
- [x] **Model migration** — preview renderer and bone mappings, preserve references, check materials, attachments and dimensions, apply a reviewed plan with rollback.
- [x] **Level validation** — test routes, objectives and required checkpoints for character profiles, check baked navigation and show traversal evidence.
- [x] **Regression hunting** — replay an ordered range of builds, distinguish flaky results from failures and correlate a transition with revision changes.

## Additional capabilities

- [x] **Audio engineering** — mixer routing and controls, signal analysis, missing clips and spatial diagnostics.
- [x] **Animation diagnostics** — sample clips for foot sliding, bone jitter, discontinuities, IK targets and root motion.
- [x] **Network simulation** — apply latency, loss and disconnects through an opted-in transport, exercise recovery and restore settings.
- [x] **Automated balancing** — seeded encounter simulations, difficulty curves and resource-economy analysis.
- [x] **Device testing** — target a specific Android device, deploy an approved build, exercise touch and record performance.
- [x] **Accessibility testing** — simulate color vision differences, check contrast, text readability and navigation.
- [x] **Lighting diagnostics** — inspect lightmaps, shadow risks, exposure and lighting changes.
- [x] **Procedural world authoring** — distribute assets deterministically by biome and placement rules, with a reviewable preview.
- [x] **2D world authoring** — paint tilemaps, check collisions and evaluate platformer routes.
- [x] **Localization testing** — check translation coverage, missing glyphs, overflow and layout per locale.

## Integration and verification

- [x] Register workflows, enforce disabled-tool and batch policies, generate the catalog and check its size.
- [x] Run TypeScript checks and Node tests on Node 22.
- [x] Run the package EditMode suites in disposable Unity 6 and Unity 2022.3 projects.
- [x] Rebuild and exercise a development player, including the authenticated runtime commands.
- [x] Document any remaining project, device or platform prerequisites and the evidence collected.

## Verification notes

The Windows test run used Node 22.14.0, Unity 6000.6.4f1 and Unity 2022.3.62f2. Both complete EditMode suites finished with zero failures. The Unity 6 run passed 2,230 tests and skipped 54. The 2022.3 run passed 2,192 tests and skipped 31. See the [tool guides](README.md) for request examples.

Two Windows development players exposed a door with different collider and owner states. The [Runtime Inspector](runtime-inspect.md) detected both differences. A game-provided link delivered, delayed and dropped test packets, then recovered after a simulated disconnect. The [Playtest Lab](playtest-lab.md) ran two seeded multiplayer trials in distinct profiles. A deliberate failure produced a video and state evidence.

Two builds with the same executable hash and different game assemblies produced distinct archive fingerprints. [Bisection](bisect.md) isolated the broken collider in repeated trials. Replaying the saved reports identified the same failing build. The search uses supplied archives or evidence. It leaves source checkouts and build pipelines alone.

## Coverage still to collect

- [ ] Run the Android workflow against a dedicated enrolled device. Current tests use recorded command shapes and simulated responses.
- [ ] Verify desktop launch, rendering and cleanup on macOS and Linux. The live player tests ran on Windows.
- [ ] Validate each adopting game's save isolation, reset and transport adapters with its own scenarios. The included player controls require game opt-in.
- [ ] Confirm conditional routes with each game's movement controller. Compare balance predictions with observed play data and review layout and lighting findings on target hardware.

Restart the MCP host to load the server changes. Update the Unity package for the Editor tools and rebuild development players for the new runtime commands.
