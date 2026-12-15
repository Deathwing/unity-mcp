# Domain guides — index

Task-oriented companions to `SKILL.md` (tool rules) and `../tools.md` (tool
table). The cross-cutting references sit one folder up: `../errors.md`,
`../jobs-and-waiting.md`, `../compilation.md`, `../run-command.md`
(run_command, reflection, edit-mode idioms), `../dialogs.md` (modal dialogs)
and the others that SKILL.md's "Reference files" table lists, each with when
to read it.
Unity 6 (6000.x) + URP unless a guide says otherwise. Read only the guide(s)
your task touches; each is self-contained.

Conventions used in every guide:

- Tool names drop the `unity_` prefix; calls are written
  `tool {action:"x", key:value}`. Every editor tool is also reachable as
  `unity_call {tool, params}`.
- If a tool named here is missing from `unity_list_tools`, this build lacks it
  (optional package not installed → `NOT_SUPPORTED` + install hint, or an older
  plugin). Fall back to `get_object_data` + `manage_gameobject set_properties`
  for components, `manage_scriptable_object` for assets, and `run_command`
  (builder pattern, `reflect` the API first) for everything else.
- Text assets that are not C# (`.uss`, `.uxml`, `.shader`, `.hlsl`, `.json`,
  `.inputactions`): `manage_script` handles only `.cs`/`.asmdef`/`.asmref`.
  Create them with the domain tool or your own file tools, edit with
  `edit_script` / `apply_text_edits`, then `manage_asset {action:"import", path}`
  and read the console — import errors land there, not in the tool result.
- **Verify loop** (every guide ends with its own variant):
  1. *Compile* — script tools return `compilation.success`; nothing counts
     while `compilationFailed` is true.
  2. *Console* — snapshot `read_console {count:1}` (`lastIndex` + `session`)
     before acting; afterwards read `{afterIndex, session, filter:"error"}`
     and `"warning"`.
  3. *Look* — `camera_capture` / `capture_multi_angle` (`maxResolution:768`),
     `capture_editor_window` for Inspector/windows, then pin the result:
     `visual_baseline save` once, `check` after every change.
  4. *Behave* — play-test loop (`playtesting.md`) or `run_tests`.

| Guide | Read when |
|---|---|
| `playtesting.md` | Driving the game in play mode: simulated input, UI clicks, waits, recording, visual baselines |
| `ui-toolkit.md` | UXML/USS screens, UIDocument + PanelSettings, runtime data binding, UITK click-testing |
| `ugui.md` | Canvas/RectTransform UI, TextMeshPro, EventSystem, uGUI layout and raycast problems |
| `urp-and-post-processing.md` | URP asset/renderer setup, Volumes and overrides, renderer features, Render Graph, BiRP → URP |
| `lighting-and-baking.md` | Light setup, shadows, lightmaps, probes (APV), bake jobs, "too dark/too bright" bugs |
| `2d-sprites-and-tilemaps.md` | Sprite import/slicing, atlases, pixel-perfect, sorting, 2D lights, Tilemaps and Rule Tiles |
| `animation-and-timeline.md` | Animator controllers, clips, blend trees, root motion, Timeline, animation events |
| `audio.md` | AudioSources, mixers, snapshots, import settings, spatial audio, audio performance |
| `physics.md` | Rigidbodies, colliders, layers/collision matrix, triggers, queries, 2D physics |
| `input-system.md` | Input Actions, PlayerInput, active input handling, UI input modules, simulated input |
| `navigation-ai.md` | NavMeshSurface baking, agents, obstacles, links, AI movement checks |
| `performance-profiling.md` | Frame-time problems, draw calls, CPU/GPU markers, frame debugger, batching |
| `memory.md` | GC allocations, texture/mesh/audio memory, snapshots, leaks, asset budgets |
| `testing-and-ci.md` | EditMode/PlayMode tests, asmdefs for tests, headless runs, visual regression in CI |
| `builds-and-platforms.md` | Build settings/profiles, player settings, platform switches, IL2CPP, web and mobile |
| `addressables-and-assets.md` | Asset import pipeline, Addressables groups/labels/builds, Resources, asset hygiene, owned Asset Store packs (.unitypackage import) |
| `shaders-and-materials.md` | URP shaders, materials, Shader Graph, keywords/variants, pink-material fixes |
| `cameras-and-cinemachine.md` | Camera stacking, Cinemachine 3 cameras, follow/aim rigs, blends, impulse |
| `vfx-and-particles.md` | Particle System (Shuriken) and VFX Graph authoring, performance, capture |
| `terrain-and-world.md` | Terrain creation, heightmaps, layers, trees/details, world streaming basics |
| `prefabs-and-scriptableobjects.md` | Prefab/variant architecture, nested prefabs, overrides, data-driven SO design |
| `scene-and-project-organization.md` | Folder layout, asmdefs, multi-scene setups, naming, version-control hygiene |
| `multiplayer-netcode.md` | Choosing NGO vs Entities netcode, Multiplayer Services, testing multiple players |
| `localization.md` | com.unity.localization tables, locales, smart strings, localized assets/fonts |
