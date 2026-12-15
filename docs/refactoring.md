# Find method callers and rename serialized fields

## Find callers and UnityEvent bindings

Use the read-only `callers` action of `unity_refactor` to investigate one declared C# method. Select its script and fully qualified type. Use `+` between nested types. For example, this request finds a parameterless callback, checks prefabs under one folder and inspects loaded scenes.

```json
{
  "action": "callers",
  "scriptPath": "Assets/Scripts/Receiver.cs",
  "typeName": "Demo.Receiver",
  "method": "Accept",
  "parameterTypes": [],
  "bindingRoot": "Assets/Menus",
  "includeRuntime": true
}
```

Omit `parameterTypes` to discover overloads. If several match, `resolved:false` returns up to 32 signatures. Copy one of the returned arrays, such as `["System.Int32"]`, to select that overload. Generic methods distinguished only by type parameter count can remain ambiguous. Run after Unity finishes compiling.

| Result | What it shows |
|---|---|
| `callers` | Compiler-bound sites with path, line, column, containing symbol and bound method. A method reference or `listenerRegistrationSite` describes source code. |
| `relationships` | Target, contracts, implementations and overrides. Calls through an interface or base type may reach different receivers. Query the interface declaration to find implementations. |
| `likelyTests` | Matching sites under a Tests folder or in methods with NUnit or UnityTest attributes. Verify the tests separately. |
| `risks` | Reflection and computed names, matching strings, inactive conditional text and ambiguous or dynamic references. Computed names can be unrelated. |
| `bindings.serialized` | Top-level UnityEvent fields on MonoBehaviours. Check the asset, object, event, index, mode, enabled call state and receiver. A variant may inherit the same method from its source prefab. |
| `bindings.runtimeRegistrations` | With `includeRuntime:true`, current nonpersistent delegates on loaded scene controls that match the signature. Unknown internal layouts are counted. |

Execution remains `unobserved` even when all these sources agree. Use [UI event tracing](event-tracing.md) with a wrapped callback to observe an invocation. This query sends no inputs, subscribes no listeners, opens no scenes and edits no assets.

Check `truncated`, `incomplete`, `omittedAssemblies` and `bindings.skipped` before drawing conclusions. The compiler considers the active Editor owner and direct source consumers, up to 32 assemblies, 10,000 files and 96 MiB of source. It returns up to 256 sites, 128 related methods, 64 test sites and 128 risks. Incomplete compilations may still yield partial results. A missing or ambiguous loaded signature prevents the binding scan.

The binding scan checks up to 64 imported prefabs under `bindingRoot` (default `Assets`), then loaded scenes. It stops at 2,048 objects, 8,192 scripts, 4,096 event fields, 8,192 listener slots, 128 persistent matches or 64 live registrations. Nested event fields, closed scenes, generated code, compiled consumers, unobserved listeners and other build configurations need independent checks.

## Rename a serialized field

Use `unity_refactor` to rename an instance field on a Unity component, ScriptableObject or serializable data type. The tool resolves references with the Roslyn compiler shipped with the active Editor. It inserts a fully qualified `FormerlySerializedAs` attribute so Unity can deserialize the old field name.

## Preview

```json
{
  "action": "preview",
  "scriptPath": "Assets/Scripts/Motor.cs",
  "typeName": "Game.Motor",
  "oldName": "speed",
  "newName": "travelSpeed"
}
```

The preview includes the declaration and bound C# references with paths, lines and columns. It lists each affected script with before and after SHA-256 hashes. The tool tests the proposed edits in memory and rejects compiler errors, identifier capture, serialized alias conflicts and edits outside `Assets/`. Split a multi-variable field declaration before renaming one of its members. Give anonymous object or tuple members explicit names when they infer their names from the field.

Review `bindingRisks` for reflection strings, inactive conditional code, serialized field keys, prefab override paths and animation bindings. The tool leaves these candidates for manual review because the same spelling can identify another field. The preview includes up to 256 reference positions and 128 binding candidates. Use `referenceCount` and `bindingRiskCount` for totals. `skippedAssets` counts binary or over-budget candidate files.

## Apply and verify

```json
{"action":"apply","planId":"<from preview>","confirm":true,"acknowledgeRisks":true}
```

Apply recomputes the plan, requires matching source and metadata hashes and creates an asset checkpoint. `acknowledgeRisks` is required when the preview identifies binding candidates or skipped assets. Use `dryRun:true` to recheck before applying. Files retain their original encoding and line endings. The receipt includes a checkpoint restore call guarded by the expected hashes of scripts and their metadata.

After Unity compiles and reloads, verify the migration in the same Editor session.

```json
{"action":"validate","planId":"<from preview>"}
```

`verified:true` requires matching file hashes, a successful current compilation and a loaded renamed field with the old name recorded in its migration attribute. A compiler error or hash mismatch appears in the receipt. Recovery checkpoints survive an Editor restart in `Library/MCPCheckpoints`. Plan IDs and validation receipts last until the Editor exits.

## Coverage

Unity must have compiled the active Editor configuration with Bee. Analysis uses the declaring assembly and its direct source consumers, matching compiler response files against Unity's source lists and active defines. Analyzer and source generator code is excluded from the analysis. If the source needs generated definitions to compile, the preview refuses the rename. Run Unity's normal compilation and relevant play or build checks for each shipping platform. Compiled plug-ins, constructed strings, binary assets, custom serialization and inactive build configurations need independent review.

Asset binding discovery reads text in `.cs`, `.anim`, `.unity`, `.prefab`, `.asset`, `.controller` and `.playable` files under `Assets/`. Its budget is 128 MiB across these candidates and 16 MiB per file. A transaction supports up to 200 changed scripts and 24 MiB of post-edit source. The tool requires the updated Editor package. A development player is unnecessary.
