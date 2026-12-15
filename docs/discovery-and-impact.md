# Finding actions and tracing asset references

`unity_list_tools` searches tool names, action enums, tags and descriptions. Spaces, underscores, camel case and word order are handled. Exact action matches rank first. For example, this request finds the owners of the player and Addressables build status actions.

```json
{"query":"build status","compact":true,"limit":5}
```

Each matching tool includes up to three `matchingActions` with a `callTemplate` and relevant parameter names. Replace angle-bracket placeholders with actual arguments. A `required` list means this action has a known minimal contract. For other actions the template contains the selector and globally required arguments. Consult the tool description for conditional requirements. Add `includeSchemas:true` to see the matched parameter schemas, or restrict the query to one owner with `tools:["manage_build"]`. Tool activation and advertisement filters also apply to searches as usual.

`unity_inspect_references` traces incoming asset dependencies to serialized object references. For example, to find the fields using a material, call it with

```json
{"path":"Assets/Art/Panel.mat","scope":"Assets/UI","maxResults":50}
```

Each edge names its owner file, object identity, serialized property path and target identity. A renderer on a nested prefab child might return `m_Materials.Array.data[0]`. A prefab instance or variant can also report the corresponding source asset and whether Unity marks this property as an override. Pass a target `fileId` string to distinguish subassets sharing the same file.

Discovery examines up to `maxCandidates` imported entries and 64 transitive owner candidates. Pass `owners:["Assets/UI/Panel.prefab"]` to inspect specific files, including owners whose changes have yet to enter the import index. Unloaded scenes appear in `unresolvedOwners`. Set `openClosedScenes:true` in Edit mode to open closed candidates additively during inspection. Scene callbacks will run. The tool closes scenes it opened and preserves the previous active scene. A loaded dirty scene is inspected in memory and reported as partial.

Check `complete`, `stopReason`, and `unresolvedOwners` before using an empty result. Candidate, owner, property, result and time limits bound the work. Native calls can finish after the time budget. Native importer links and transitive paths can identify a candidate without yielding an exact serialized property. Runtime lookups by string, address or generated code fall outside the serialized graph. Narrow the scope or specify owners to investigate partial results.
