# Audio: sources, mixers, import settings — Unity 6

## Tools

| Need | Call |
|---|---|
| AudioSource / AudioListener setup | `manage_gameobject add_component {componentType:"AudioSource"}` + `set_properties` (dump names with `get_object_data` first: the clip is `m_Resource` in Unity 6 (`AudioSource.resource`; older editors `m_audioClip`) — confirm in the dump; `m_Volume`, `m_PlayOnAwake`, `Loop`, `OutputAudioMixerGroup`) |
| Clip import settings | `run_command` on `AudioImporter` (`defaultSampleSettings` struct: `loadType`, `compressionFormat`, `quality`, `sampleRateSetting`; `forceToMono`, `loadInBackground`) → `SaveAndReimport()` |
| Create a mixer asset | `execute_menu_item {menuPath:"Assets/Create/Audio/Audio Mixer"}` with the target folder selected (`set_selection`), or the internal `UnityEditor.Audio.AudioMixerController.CreateMixerControllerAtPath` via `invoke_member call` (`confirm:true` — framework statics are gated) — `reflect get_member` it first |
| Mixer groups / exposed params / snapshots | `run_command` via reflection on the internal `AudioMixerController` (no public authoring API) — or do it once by hand in the Audio Mixer window and drive it from code |
| Project audio settings (DSP buffer, voices, spatializer) | `manage_project_settings get/set {category:"audio"}` |
| Measure | `manage_profiler start {modules:["Audio","CPU"], wait:true}`; `asset_memory` for clip memory |

## Import presets

| Clip kind | Load Type | Format | Notes |
|---|---|---|---|
| Short, frequent SFX (< 1–2 s) | Decompress On Load | ADPCM or Vorbis q≈0.5 | Force To Mono unless stereo matters |
| Medium SFX / voice lines | Compressed In Memory | Vorbis | decoded on play (CPU) |
| Music / ambience loops | Streaming | Vorbis q≈0.6–0.7 | one stream = one file handle + decoder; keep few concurrent |
| UI clicks | Decompress On Load | PCM/ADPCM | lowest latency |

Sample rate: *Optimize Sample Rate* or override to 22050 for SFX on mobile.
*Preload Audio Data* off for rarely used large clips (load on demand),
*Load In Background* for big clips so scene loads don't stall.

## Mixer design

- Groups: Master → Music, SFX (→ UI, World, Footsteps…), Voice, Ambience.
  Every AudioSource outputs to a group — a source with no group bypasses
  user volume sliders.
- Expose `MusicVolume`, `SfxVolume`, … and set them in dB:
  `mixer.SetFloat("MusicVolume", Mathf.Log10(Mathf.Max(v, 0.0001f)) * 20f)`
  — a linear slider mapped straight to dB sounds wrong.
- Snapshots (Default, Paused, Underwater) + `TransitionTo(seconds)` for
  state changes; ducking via Send → Duck Volume on the Music group.
- Exposed parameter values set from code override snapshots for that
  parameter — set them after snapshot transitions or not at all.

## Spatial audio

- `spatialBlend` 1 for world sounds, 0 for UI/music. Rolloff Logarithmic
  for realism, Linear/Custom when the max distance must be exact.
- Exactly one `AudioListener` active (normally on the camera or the player
  for third person); two listeners log a warning each frame.
- Doppler on fast objects can sound broken — set `dopplerLevel` 0 there.

## Verify

1. Console (since snapshot) free of "There are 2 audio listeners" and
   "Audio source not playing, no clip".
2. AudioSource: `get_object_data` — settings as intended. Importer:
   `get_object_data` on the clip's path dumps the AudioClip, NOT its
   importer; read it with `run_command`
   (`((AudioImporter)AssetImporter.GetAtPath(path)).defaultSampleSettings`,
   `forceToMono`, …), or return the importer's `GetInstanceID()` from
   `run_command` and pass it to `get_object_data {instanceId}`.
3. Play mode: `wait_for` on `isPlaying` of the source
   (`findType:"UnityEngine.AudioSource"` when unique, else `reflect get_value
   {target, component:"AudioSource", paths:["isPlaying","time"]}`).
4. Mixer state: `run_command` returning `mixer.GetFloat("MusicVolume", out v)`.
5. Batch-mode editors may have audio disabled; listen-free verification is
   all you get — never claim "it sounds right".

## Performance pitfalls

- Too many simultaneous voices: set `AudioSource.priority`, limit concurrent
  instances per sound in code (pool sources), lower *Max Real Voices* in
  audio settings; profile Audio module "Playing sources".
- Many Streaming clips at once = disk/decoder thrash.
- Decompress On Load on long music = huge memory (PCM). Check with
  `manage_profiler asset_memory`.
- `PlayOneShot` on a pooled source cannot be stopped individually.
- `AudioSource.Play()` in `Awake` before the mixer snapshot is set plays at
  full volume for a frame.
