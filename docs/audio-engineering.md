# Audio engineering

Use `unity_audio_engineering` in the Editor to analyze decoded audio, check scene playback, and author mixer routing and snapshot gain. Install the updated Unity package with the Audio module enabled.

## Measure a clip

```json
{"action":"analyze_clip","assetPath":"Assets/Audio/Impact.wav","offsetFrame":0,"frames":65536}
```

Each channel has a sample peak, RMS amplitude, RMS dBFS, DC offset, and count of samples within 0.001 of full scale. Silent channels have a null dBFS value. Near-full-scale samples flag passages to inspect for clipping. PCM measurements cover the returned sample-frame window and exclude mixer effects, source gain and spatial attenuation. Continue at `offsetFrame + framesAnalyzed` for another window. Unity must have loaded the clip with decompressed sample data.

PCM errors report `loadType` and `loadState`. Use a clip imported as Decompress On Load. If the clip is unloaded and Load In Background is disabled, pass `"temporaryLoad":true` to load its data synchronously for the measurement and return it to its original unloaded state. The response includes `loadStateBefore` and `loadStateAfter` when the tool attempted a temporary load. `AUDIO_RESTORE_FAILED` reports a clip that Unity could not return to `Unloaded`. Analysis leaves importer settings and playback alone.

## Diagnose scene audio

```json
{"action":"audit_scene","limit":200}
```

Check active listener count, then inspect each source's assigned resource, mixer group, mute state and spatial range. `missingResourceReference` is a broken serialized reference. `noAssignedResource` also covers sources that receive clips from scripts at runtime. Unity 6 sources can use Audio Resources. Listener distance is available with exactly one active listener. `beyondMaxDistance` identifies where the rolloff curve reaches its maximum distance. Actual audibility also depends on the curve, source volume and mixer.

## Author a mixer and route a scene source

1. Preview a new mixer with `{"action":"create_mixer","assetPath":"GameAudio.mixer","dryRun":true}`. Remove `dryRun` to create the default master group and snapshot under the configured authoring root. Use the returned asset path for subsequent calls.
2. Call `inspect_mixer` with that path. The result lists group names, snapshots and exposed parameter names. Create a child bus using `{"action":"add_group","assetPath":"Assets/Audio/GameAudio.mixer","groupName":"Master","newGroupName":"Music"}`. Add `dryRun:true` to preview it.
3. Use `{"action":"set_group_volume","assetPath":"Assets/Audio/GameAudio.mixer","groupName":"Master","snapshotName":"Snapshot","volumeDb":-6,"dryRun":true}` to read the current fader and preview its change. Remove `dryRun` and pass the reported `beforeDb` as `expectedDb` to save the snapshot.
4. Route a scene source with `{"action":"route_source","assetPath":"Assets/Audio/GameAudio.mixer","groupName":"Master","target":{"hierarchyPath":"/Audio/Music"},"dryRun":true}`. Remove `dryRun` to apply. Use the source component's handle if the GameObject hosts several sources. The scene change supports Undo and an explicit scene save.

Mixer creation and snapshot fader authoring require their respective Editor mixer APIs. An Editor missing one of those APIs returns `NOT_SUPPORTED`.
