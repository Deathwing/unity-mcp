# Physics lab

`physics_lab` creates repeatable test fixtures from dimensions and physical parameters. Use `action:"plan"` in Edit or Play mode to check a trial's normalized settings. In Play mode, repeat with `action:"simulate"` to construct and manually step an isolated 3D physics scene. Its objects are unloaded when the trial ends. It inherits the project's gravity and PhysX settings.

| Trial | Fixture and measurements |
| --- | --- |
| `drop` | A box, sphere or capsule falls onto a level floor. Samples give body position and velocity, vertical floor gap, peak speed and first estimated support step. |
| `joint` | The chosen body hangs from a world-connected spring joint. `spring` and `damper` tune its response. Samples include extension beyond its one-metre free range. |
| `breakage` | A fixed joint holds the body to a world anchor. Each step applies a horizontal `load` (default 100 N) against its `breakForce` (default 50 N), with gravity disabled. Samples report travel along the load direction in metres. |
| `vehicle` | A box chassis carries four downward raycasts for spring/damper suspension. Each grounded wheel applies load and an optional longitudinal force capped by that load. Samples include grounded wheel count and displacement. |

For a suspension comparison, call `{"action":"simulate","trial":"vehicle","mass":900,"spring":16000,"damper":1400,"drive":900,"steps":180,"dt":0.015,"sampleEvery":6}`. Repeat with one parameter changed. `firstSupportStep` is based on the body's floor gap or a suspension ray contacting the floor, and is -1 when neither condition occurs. This fixture models longitudinal force and vertical suspension. It does not simulate tire slip, steering or a powertrain.

For a breakage comparison, simulate with `{"action":"simulate","trial":"breakage","load":100,"breakForce":50}`, then repeat with `"breakForce":200`. PhysX enforces the joint limit. The trial measures release from body motion. `firstReleaseStep` is the first step with more than 1 mm of travel along the load direction, or -1 if the body stayed within that tolerance. `releaseObserved` and `maxTravel` summarize the full run independently of the sample interval.
