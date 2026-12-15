# Cinematic director

Plan a camera sequence with two to 64 world-space keys. Each key supplies an increasing time in seconds, a position, and either Euler rotation or a look-at point. Time starts at zero. Pose interpolation uses linear translation, spherical rotation interpolation and a linear field of view. A destination key with `cut:true` holds the previous key's full pose until the cut time.

```json
{
  "action": "plan",
  "keys": [
    {"time":0, "position":[0,3,-8], "lookAt":[0,1,0], "fov":55},
    {"time":2, "position":[4,2,-5], "lookAt":[0,1,0], "fov":45},
    {"time":3, "position":[-3,1,-2], "rotation":[0,40,0], "cut":true}
  ],
  "samples": 7
}
```

* `plan` returns the duration, cut times and uniformly spaced frame poses, including the endpoints.
* `storyboard` renders those poses as an inline PNG contact sheet using a temporary perspective camera. Supply a reference `cameraId` to copy its layer mask and camera settings. `width` and `height` control each panel's pixel dimensions. Frames run left-to-right, top-to-bottom. Scene geometry and lighting are sampled at the current Editor time.
* `play` previews the keys on a selected unparented perspective camera in Edit mode. Supply its `cameraId` with physical camera properties off. Playback acquires its own Animation Mode driver, and restores the camera pose when the track ends, `stop` is requested or the Editor changes mode. `status` reports the session state. An existing animation preview must finish first.
* `record_start` samples the selected perspective camera's actual world position, orientation and field of view while you move it in the Editor or gameplay drives it in Play mode. `sampleHz` is the maximum sample rate (default 5). After 64 keys, sampling stops automatically. `record_stop` returns timestamped keys ready to pass to `plan`, `storyboard`, `save_clip` or `play`. Retrieve a recording before the next domain reload.
* To bake an editable Unity AnimationClip, include a new `assetPath` under the authoring root in a `plan` call. Repeat the keys and path with `action:"save_clip"` and the returned hash as `expectedPlanHash`. The resulting .anim has position, quaternion rotation and camera field-of-view curves. Hard cuts use constant tangents. Rotation segments have intermediate keys at intervals up to eight degrees to approximate the spherical motion in the Animation window. Bind the asset to an unparented camera for the same world-space path.

## Compare a Timeline with planned shots

```json
{
  "action": "timeline_storyboard",
  "directorId": "<PlayableDirector ID>",
  "cameraId": "<animated perspective camera ID>",
  "subjectIds": ["<actor ID>"],
  "cues": [{"name":"Door closes","time":1.5,"tolerance":0.08}],
  "keys": [
    {"time":0,"position":[0,1,-5],"rotation":[0,0,0]},
    {"time":2,"position":[2,1,-5],"rotation":[0,0,0]}
  ],
  "samples": 5
}
```

Use `timeline_audit` for numeric results, including per-sample pose, subject pivot viewport coordinates, frame-edge margins, translation, angular change and unmarked turns of at least 60 degrees between adjacent samples. Framing uses the camera frustum. A subject can still be occluded. Optional reference keys span the Timeline duration and add pose errors in world units and degrees.

`timeline_storyboard` adds a contact sheet. Each sample shows the planned view followed by the evaluated camera view of the same animated scene, with mean absolute RGB error normalized to 0–1. Omit the keys to render only the evaluated views. Cues match an audio clip's Timeline display name or a signal asset name. The closest occurrence supplies the signed timing error in seconds.

The tool evaluates a separate PlayableDirector in a temporary scene with copied animation bindings. It samples built-in Animation and Activation tracks. Audio clips and signal markers contribute timing evidence without playback or receiver calls. Active custom, Control and Cinemachine tracks return their unsupported type. Visual previews copy visible meshes, sprites and skinned meshes under preview lighting. Check `renderers` and `skippedRenderers` for renderer coverage. Game scripts, game lighting, post-processing, terrain, and simulation-dependent motion are outside this preview.
