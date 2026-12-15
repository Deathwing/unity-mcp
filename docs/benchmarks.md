# Compare prefab readers

How much of a saved hierarchy can a client recover from one request? Run the Editor-backed [prefab resources](resources.md#read-a-compact-hierarchy) and offline MCP parsers on the same fixtures. Unity records the expected answers from the original authoring objects before saving them. No reader supplies the answer key.

## Run the standard cases

1. Use Node 22 and run `npm ci` at this repository's root. Open a disposable Unity 6 project with text serialization, the matching Editor package and its bridge enabled.
2. Review a separate local checkout of [Unity Prefab Parser MCP 1.1.0](https://github.com/luckynee/unity-prefab-parser-mcp/tree/6cd4ecda76c90abf0c593fba5fcfcecb2fdaf773) at commit `6cd4ecda76c90abf0c593fba5fcfcecb2fdaf773`. Inside it run `npm ci --ignore-scripts` and `npm run build`. The driver starts local servers and loads the parser's YAML dependency. Only run code you trust.
3. Copy [PrefabCases.cs](../benchmarks/PrefabCases.cs) to `Assets/Editor` in the disposable project. Choose **Tools → Unity MCP → Generate prefab benchmark**. This creates eight prefabs in a new `Assets/PrefabCases_…` folder and writes `Library/PrefabCases.json`. To reproduce the same object trees, set `UNITY_MCP_CASE_SEED` to the recorded integer before starting Unity in a fresh project.
4. Leave Unity open. Run the following from the server repository root, replacing the absolute paths.

```sh
node benchmarks/prefab-read.mjs "/path/to/project" "/path/to/unity-prefab-parser-mcp" > results.json
```

## Add a third server and fifteen challenges

1. Review [Unity Open MCP](https://github.com/seokh1213/unity-my-mcp/tree/05b1f900f884c763b9ac307691a5e813ea9d29ce/mcp-server) at commit `05b1f900f884c763b9ac307691a5e813ea9d29ce`. In its `mcp-server` folder run `npm ci --ignore-scripts` and `npx --no-install tsc -p tsconfig.json`.
2. Copy [PrefabChallenges.cs](../benchmarks/PrefabChallenges.cs) to `Assets/Editor` and choose **Tools → Unity MCP → Generate prefab challenges**. Set `UNITY_MCP_CHALLENGE_SEED` before starting Unity for a specific seed. The generators refuse to overwrite a fixture folder. A new seed replaces the corresponding answer key, so archive it with each report.
3. Add the peer's server folder as the last argument. Keep both keys, the JSON report and the exact revisions used.

```sh
node benchmarks/prefab-read.mjs "/path/to/project" "/path/to/unity-prefab-parser-mcp" "/path/to/unity-my-mcp/mcp-server" > results.json
```

| Family | Cases | What changes |
| --- | ---: | --- |
| Standard | 8 | Random trees of 6–17 uniquely named objects |
| Wide | 3 | 64, 80 or 96 objects with mixed active states and layers |
| Duplicates | 3 | Same-name siblings with different children and colliders |
| Deep | 3 | Chains of 9–11 objects |
| Nested | 3 | An intact child prefab instance and a sibling |
| Variant | 3 | A real variant with a renamed root and an added child |

The driver verifies the connected project and starts the two offline readers with access to matching asset copies in a fresh `Library/ReaderCopy-…` folder. This folder contains a minimal project and the fixtures with their original GUIDs. The driver checks hashes of each prefab and its metadata in both locations after the run. The separate folder keeps the offline index small. It is not a security sandbox.

## Read the score

Each asset request has a single locator and reader settings. Unity MCP reads `hierarchy` and `hierarchy/compact`, Unity Prefab Parser MCP calls `parse_unity_file` with standard and compact presets, and Unity Open MCP calls `unity_open_mcp_read_asset` with full and compact profiles. The driver checks for offline responses from the latter. The order rotates and reverses across fixtures and rounds. Profiles of the same server share a process and may share caches.

A fact earns one point only if it matches across the entire prefab. The six facts are node count, root identity, all names, child and parent name pairs, ordered children at each sibling-index path, and name and collider-type pairs. Unordered comparisons preserve multiplicity. For duplicate names, exchanging two colliders on otherwise identical siblings can leave the pair counts unchanged. Sibling order has its own check. The compact decoder also verifies **every** field against the full Unity resource, including original row order, active state, layer and truncation flags.

`correct` scores the first pass out of 48 or 138. `correctRepeat` scores two further passes out of 96 or 276. Inspect `errors`, `failed`, `families` and `lossless`. A request or decode error scores zero. A variant delta may describe only changes. This test asks for the complete resolved hierarchy in a single call, so a useful delta can earn a partial score.

`setupMs` measures each stdio startup through the MCP handshake. `medianFirstMs` and `medianWarmMs` measure round trips before local decoding. The first request may benefit from Unity's import cache. `medianTextBytes` counts the first response text block, while `medianResultBytes` includes the serialized MCP result object. Neither counts model tokens. Offline replies may contain additional Inspector data. These tests cover text-serialized prefabs on one machine. They do not measure model decisions, editing, Unity startup time or general product quality.
