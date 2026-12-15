# run_command, reflection and editor-mode testing — details

Companion to SKILL.md's `run_command` section (public-API-only rule, builder
pattern, defines, compile-only `dryRun`). Read this when you write more than a
one-liner, need private state, or test behaviour in edit mode.

## The basics

- Default mode: statements in a method body, `return <value>;`, common usings
  imported (add others via `usings`). Only **public** API is visible (separate
  assembly) — `typeof(InternalType)` fails with CS0122; use `reflect` /
  `invoke_member`, or reflection in code.
- **Builder pattern for anything beyond a one-liner.** Put the code in a file
  OUTSIDE `Assets/` (no import, no domain reload), run it with `codePath` +
  `raw:true` + `entry:"Ns.Type.Method"`, iterate by editing the file. A
  compile+run costs ~1–2 s vs 15–60 s for an `Assets/` script edit + reload.
  The file is read verbatim, so escaping can't mangle it; keep inline `code`
  for genuine one-liners.
- `dryRun:true` compiles only and returns `diagnostics` (file/line/column).
- The project's active scripting defines apply by default (`#if UNITY_EDITOR`,
  platform and version symbols behave like project code);
  `useProjectDefines:false` opts out, `defines:["MY_FLAG"]` adds more.
- `toolHints` on a result = a native tool already does this; prefer it.
- The return value arrives as JSON (anonymous objects, DTOs, `Task<T>`,
  collections, Unity structs keep their data). Inline `result` keeps 1000
  entries per collection, 10 000 per flat list of strings (asset paths), ~200
  KB. **Check `resultTruncated` before using `result`**: a cut result says so
  BEFORE `result` (`resultNote`, `resultTruncations [{path, kept,
  originalCount, omitted}]`; a detached run's `unity_job` answer repeats
  `resultTruncated` / `resultNote` / `resultPath` at its top), and a recorded run's complete conversion is in
  the file `resultPath` (read it; `resultPathComplete:false` when the
  conversion itself was cut at depth 32 / 100 000 entries / 32 MB: return
  less; or an enumeration threw part-way: catch per item).
  `record:false` writes no `resultPath` file (`resultPathUnavailable`
  says so); it skips the history, but a run that became a job (`detach:true`,
  or `EDITOR_BUSY` with a `jobId`) keeps a job status file under
  `Temp/UnityMCP` holding its params until the job ends, then its response. Write your own
  receipts with `UnityMCP.JsonValue.Serialize(obj)`; `JsonUtility` cannot see
  `[Serializable]` types declared in the command — use project types.
  Failures name the innermost cause, with `exceptionChain` and
  `ioError`/`hResult` (messages can be in the OS language).
  Return shapes, exceptions, `args` coercion, async entries, history/replay,
  reflection and edit-mode testing idioms: the sections below.

## run_command details

- `args`: a JSON array coerced to the entry's parameter types — numbers,
  strings, bools, enums (name or number), `string[]`, Vector2/3/4, Color,
  Quaternion (`{x,y,z,w}` / `[x,y,z]`), and `UnityEngine.Object` handles as an
  instanceId, `{instanceId}`, `{assetPath}`, `{hierarchyPath}`, `{name}`, a
  globalId, guid, `/hierarchy/path` or asset path (a GameObject handle
  converts to the requested Component). Overloads pick by argument count.
  Supply every required argument, including nullable parameters. Trailing optional
  parameters use their declared defaults, and an omitted `params` array is empty.
- `entry`: `"Ns.Type.Method"` (`Type.Method` / `Method` also work). The default
  prefers `Run` on the public global `McpCommand` type, then a `Run` matching
  the supplied argument count, the sole public static method, or a matching
  `Main`. Pass a qualified entry for ambiguous candidates.
- `raw:true` compiles the code as a whole compilation unit and ignores
  `usings` — put the `using` lines in the file.
- Async entry points (`Task` / `Task<T>`) are awaited while the editor keeps
  pumping, bounded by `timeoutMs` (default 30000; a `detach:true` run without
  `timeoutMs` waits up to 30 min). On expiry the answer is `TIMEOUT` with
  `taskStillRunning:true` and `continuationJobId`: the Task keeps running and
  is tracked — `unity_job {action:"wait", jobId:<continuationJobId>}` returns
  its real result once it settles (`settledAfterTimeout`; `running` +
  `awaitTimedOut` with `waitTimedOut:true` until then — call `wait` again);
  never re-run it. `unity_job cancel` signals `McpCancellation.Token`, which
  also ends the await at once (`canceled`, `taskMayStillRun`). Later logs go
  to the console only. A misspelled key (`timeout`) shows in `argWarnings`.
- Awaiting keeps `EditorApplication.update` firing, but update events are not
  full editor turns: in an unfocused editor `EditorApplication.delayCall`,
  `OnInspectorUpdate` and repaint-driven callbacks can be held back under any
  auto-tick mode, also between MCP calls (measured on Windows: a delayCall
  queued before ~100 updates never ran, and a `TaskCompletionSource` completed
  inside one timed out). For follow-up work use a one-shot
  `EditorApplication.update` callback (remove it when it runs), not delayCall.
- Cooperative cancel: call `UnityMCP.McpCancellation.ThrowIfCancellationRequested()`
  in long loops so `unity_cancel` can stop the run; report progress with
  `UnityMCP.McpProgress.Report(title, info, current, total)`.
- Results carry `compileMs`, `executeMs`, `assemblyName`, captured
  `Debug.Log` output and the return value; changes are wrapped in an Undo
  group. Compiler messages arrive in the editor's OS locale.
- **Return shapes** (`result` is JSON): dictionaries, lists/arrays, anonymous
  objects (`return new { methods, rows };`), DTO classes/structs/records
  (their fields, auto-properties included; no getter runs), the `T` of a
  `Task<T>`, Unity structs (`Vector3` → `{x,y,z}`, `Bounds`, `Matrix4x4`,
  `Color`), enums as names, and Unity objects as `{name, type, instanceId}`.
  Other Unity engine classes (`VisualElement`, `InputAction`, `PackageInfo`)
  arrive as `{"$type", "$value": ToString(), scalar fields}` with an
  `"engine object"` marker — their private graphs are not walked, so return
  the properties you need (`new { el.name, el.childCount }`).
  Every integral type is a number (`uint` too); integers beyond 2^53 (ulong
  ids, EntityIds) are decimal strings — pass them back as strings in `args`
  (a `long` / `ulong` parameter parses them exactly). Types with no JSON
  form become `{"$type", "$unsupported"}`, never a silent type-name string.
- **Large results are cut inline, never silently.** The inline `result` keeps
  1000 entries per collection, 10 000 per flat list of strings (asset paths,
  GUIDs: a few thousand typical asset paths fit; lists of numbers or bools
  keep the 1000 cap), ~200 KB in all.
  A cut leaves a `{"$truncated": reason, kept, originalCount, omitted}` marker
  as the last element of the cut list (`$kept` / `$originalCount` / `$omitted`
  keys in a cut dictionary) — so **never count a list's elements to learn its
  size** — and the response reports it BEFORE `result`, on every path (plain
  call, `detach` job status, a timed-out Task's late result, and the history
  entry: `resultTruncated` / `resultNote` / `resultPath` before its
  `resultPreview`). A sequence whose enumeration threw ends in
  `{"$truncated": "error", kept, detail}` after the items it produced (no
  entry; `kept` is how many came before the throw; a dictionary gets
  `$truncated: "error"`, `$kept`, `$error`), and `resultNote` says what is
  missing after it (`PARTIAL result: enumerating stopped at an exception …`):
  ```json
  { "success": true, "resultTruncated": true,
    "resultNote": "PARTIAL result: the inline copy was cut to fit the response ($.deps: 1000 of 1852 entries kept (max elements)). The complete result is in the file resultPath: …",
    "resultTruncations": [{ "path": "$.deps", "reason": "max elements", "kept": 1000, "originalCount": 1852, "omitted": 852 }],
    "resultPath": "<project>/Library/UnityMCP/run-command-results/<stamp>.json",
    "result": { "deps": [ …1000 rows…, { "$truncated": "max elements", "kept": 1000, "originalCount": 1852, "omitted": 852 } ] } }
  ```
  Check `resultTruncated` before using `result`. When the inline copy was
  cut, a recorded run writes the complete conversion to `resultPath`
  (`{complete, resultTruncations?, result}`; newest 20 files kept) — read
  that file instead. `record:false` writes no `resultPath` file (and no
  history entry), so `resultPathUnavailable` says why there is none (likewise
  if writing failed). It is not "nothing on disk": a run that became a job —
  `detach:true`, or an `EDITOR_BUSY` answer with a `jobId` — still has its job
  status file under `<project>/Temp/UnityMCP`, holding its params (code,
  args) until the job ends (they resume it after a domain reload), then its
  response for about an hour; a Task that only outlived `timeoutMs` gets one
  with its response alone. Cuts of the conversion itself (depth 32, 100 000
  entries per collection, 1,000,000 visited values for recorded runs or 500,000
  for unrecorded runs, ~32 MiB estimated size, engine objects) are final,
  in the file too (`resultPathComplete:false`, `complete:false`;
  `originalCount` names the real size when the collection knows it — a lazy
  sequence, such as a LINQ query, has none): return a narrower value. An
  enumeration that threw part-way sets both flags too (the file holds what it
  produced before the throw); `resultNote` says its later items are in neither copy. For exhaustive evidence (ledgers,
  receipts) you can also write the data to a file in your code and return its
  path, count and hash. The first 1,024 outer fields are inspected for inexpensive
  scalar values before the serializer visits bulky sample collections. A recorded
  inline cut streams the conversion to disk with a hard 64 MiB encoded limit.
  `resultPathComplete` is true for a complete file and false for a partial file.
  A write exceeding the limit returns `resultPathUnavailable`.
- **Writing JSON yourself** (receipts, reports): `UnityMCP.JsonValue.Serialize(obj)`
  follows the same rules (anonymous objects, DTOs, nested lists);
  `UnityMCP.MiniJSON.Serialize` / `Deserialize` handle Dictionary / List data.
  Both are always referenced. No other JSON library is guaranteed —
  `Newtonsoft.Json` only exists if the project has `com.unity.nuget.newtonsoft-json`.
- **Unity's serializer cannot see types declared in the command** (the
  assembly is loaded from memory): `JsonUtility` / `EditorJsonUtility`
  `ToJson` / `FromJson` on a `[Serializable]` class from your code fills its
  scalar fields but leaves arrays / lists of your own types null (or drops
  them) without an error, and
  `ScriptableObject.CreateInstance` / `SerializedObject` need project types too.
  Use a `[Serializable]` type defined in the project, or Dictionary / List data
  with MiniJSON. The static warning recognizes direct scratch types and simple
  typed variables. For a review payload such as
  `{"schemaVersion":1,"recipes":[{"name":"Ice","sources":["A","B"]}]}`,
  validate the array and fields before using them in an authoring operation:

  ```csharp
  var doc = UnityMCP.MiniJSON.Deserialize(json) as Dictionary<string, object>;
  if (doc == null || !doc.TryGetValue("schemaVersion", out var version)
      || !(version is int || version is long) || Convert.ToInt64(version) != 1
      || !doc.TryGetValue("recipes", out var rawRecipes) || !(rawRecipes is List<object> recipes))
      throw new InvalidDataException("Invalid recipe manifest");
  foreach (var item in recipes)
  {
      if (!(item is Dictionary<string, object> row)
          || !row.TryGetValue("name", out var name) || !(name is string)
          || !row.TryGetValue("sources", out var sources) || !(sources is List<object> paths)
          || paths.Any(path => !(path is string)))
          throw new InvalidDataException("Invalid recipe row");
  }
  ```

- **Exceptions:** `error` is the innermost real cause (reflection
  `TargetInvocationException` and single-inner `AggregateException` wrappers
  are stripped; your own wrapper exceptions stay), `stackTrace` its frames
  (snippet-relative lines), plus `exceptionType` (full name), `hResult` /
  `hResultHex`, `fileName` / `paramName` / `data` when present, and
  `exceptionChain` [outer → inner, each with its stack] when it was wrapped.
  Exception and OS messages can arrive in the OS language, and IO messages
  may carry no path (`File.Replace` onto a locked file does not name it):
  key on `win32Error` / `ioError` (`not_found`,
  `access_denied`, `sharing_violation`, `lock_violation`, `already_exists`,
  `disk_full`, `dir_not_empty`, `path_too_long`, `replace_remove_failed`,
  `replace_move_failed`, `user_mapped_file`) and wrap your own IO calls with
  the path you used.
- **Your snippet calls the LOADED project assemblies**, not the files on disk.
  `ready` / `compilationFailed:false` does not prove that a script edited
  outside the editor is loaded (an unfocused editor imports on focus). A
  `staleSources {count, sample}` field on the result means the project code
  it called may have been the previous version: run `manage_editor
  {action:"refresh_assets"}` and re-run. `ensureFresh:true` refuses instead
  (`STALE_ASSEMBLIES`, nothing ran) and starts the import and compile;
  re-send once `get_state` shows `ready` + `sourceFresh:true` (with
  `compilationFailed:true`, fix the errors first). Same on
  `execute_menu_item` and `run_tests`.
- `staleSources` with `count:0`, `reloadPending:false` and `truncated` or
  `inventoryPending` means the check did not finish, not that sources
  changed. With `reloadPending:true` the previous code ran: a compile rebuilt
  an assembly that is not loaded yet. `unchecked` (of `inputs`) and
  `uncheckedSample` = script inputs the scan budget did not reach;
  `unscannedFolder` = where the scan for new, unimported scripts stopped;
  `inventoryPending:true` = the script list was just rebuilt (after a reload,
  import or compile) and that scan has not run yet. The check uses the same
  budget as `get_state`. To be sure before code runs, pass `ensureFresh:true`:
  it checks every input first and refuses when one is stale or the check
  cannot finish.
- **`toolHints`** on a result means a native tool already does what the code
  did (PrefabUtility → `manage_prefab`, Undo.PerformUndo → `manage_undo`,
  PlayerSettings writes → `manage_project_settings`, NonPublic reflection →
  `reflect` / `invoke_member`, …) — prefer it next time (`hints:false` hides).
- `ensureFresh:true` checks script compilation inputs, including assembly
  definitions and references, for execution and dry runs. If it refuses before
  invocation, `invoked:false` and `retryable` distinguish a refresh wait from a
  test outcome. On Unity 6.6 and later it also compares the sources with the
  checksums in the compiled symbols, in slices. A large project can take tens
  of seconds, so the call continues that verification itself for its
  `timeoutMs` (30 s without one) and only then refuses with
  `FRESHNESS_CHECK_INCOMPLETE` (`checkpointRetained:true`, `verificationMs`,
  `verificationBudgetMs`). The run still gets its whole `timeoutMs` after the
  verification (a replay without one: the recorded `timeoutMs`), and both must
  fit the server's 10-minute deadline with a minute to spare, so the budget is
  at most 9 min minus that `timeoutMs`: 300000 leaves 240 s, and 540000 or
  more leaves none (the call checks one slice, then refuses). Send the same
  call again to continue from the checkpoint (kept 60 s), or send it with
  `detach:true`: a detached call finishes the verification and then runs once.
  After an external move into Resources, use
  `manage_editor {action:"refresh_assets", paths:["Assets/Resources/Defaults.json"]}`
  before relying on `Resources.Load<TextAsset>` at the new path.
- **History** keeps the newest 50 recorded runs in the Editor session with a
  budget of 1,048,576 serialized characters. The newest entry survives a size
  overrun. The result preview is capped at 1,000 characters, code at 65,536
  characters and serialized arguments at 8,192 characters. History survives
  domain reloads and ends at Editor restart. Use `record:false` for secrets.
  `action:"history"` accepts `query` and `onlyFailed`. Its `retention` object
  gives the oldest and newest retained IDs and timestamps before filtering.
  Missing IDs return the same bounds and a `missingReason`, including
  `evicted` for confirmed retention evictions and `neverRecordedThisSession`
  for IDs above the current session sequence. `get` inspects one entry,
  `replay` accepts overrides for `args` and `dryRun`, and `clear_history`
  removes the entries.
- To save one nonsecret entry before eviction, call
  `run_command {action:"export", id:"rc-12"}` and save the response's
  `entry` object as JSON using its `suggestedFilename`. It contains the
  retained code, arguments and outcome summary, including indicators for
  capped fields. From the package directory the CLI can also save the response
  directly with `node bin/cli.cjs call run_command '{"action":"export","id":"rc-12"}' > run-command-rc-12.json`.
  Windows PowerShell 5.1 breaks that line twice: it strips the double quotes
  from the argument, and its `>` re-encodes what it saves (UTF-16, with
  non-ASCII text garbled unless `[Console]::OutputEncoding` is UTF-8). There,
  put the params in a file and let cmd.exe save node's UTF-8 output as it is:
  `cmd /c 'node bin/cli.cjs call run_command @export.json > run-command-rc-12.json'`
  (`export.json` holds `{"action":"export","id":"rc-12"}`). Or run
  `[Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false)` first,
  then `'{"action":"export","id":"rc-12"}' | node bin/cli.cjs call run_command - | Set-Content -Encoding UTF8 run-command-rc-12.json`,
  which writes UTF-8 with a byte-order mark.
- `report:true` returns the opt-in local usage aggregate (enable with
  `UNITY_MCP_USAGE_LOG=1` in the editor's environment), including
  `couldHaveUsed` (native tools that agent code duplicated).

## Reflection idioms (internal / private code)

- **Try the tools first:** `reflect get_value {target, component, paths:
  ["m_State.current", "items[3].name", "lookup[\"k\"]"]}` reads up to 50
  private paths at once (base-class privates too); `reflect list_members`
  shows what exists (`serialized` flag = Undo-safe); `invoke_member call`
  invokes any method (`argTypes` picks an overload, args coerced like
  `run_command`, Tasks awaited); `invoke_member set_value {path, value}`
  writes structs back up the chain. `wait_for` sees private members with
  `condition.includeNonPublic:true`. Reach for `run_command` only for logic.
- **Internal types:** `Type.GetType("My.Ns.TypeName, Assembly-CSharp-Editor")`
  (or the real assembly name) — `typeof()` cannot see them from the
  `run_command` assembly (CS0122).
- **Invoke:** `type.GetMethod(name, BindingFlags.Static | BindingFlags.Public |
  BindingFlags.NonPublic)` → `Invoke(null, args)`. No need to catch
  `TargetInvocationException` yourself: a failure reports the inner cause as
  `error` and the wrapper in `exceptionChain`.
- **Overloads:** a name-only `GetMethod` throws a bare
  `AmbiguousMatchException`. Pass the signature — `GetMethod(name, flags, null,
  new[]{ typeof(A) }, null)` — or filter `GetMethods(flags)`. `reflect
  {action:"get_member", typeName, memberName}` (aliases `type` / `member`, as
  invoke_member spells them) shows the full overload set first.
- **Serialized field names ≠ inspector labels.** Before `FindProperty`, dump
  the real names with `reflect get_type` or `get_object_data`.

## Editor-mode testing idioms

For a project-wide reference audit, report the phase and candidate count
before the first expensive read. Budget elapsed time, files, and bytes.
Search serialized files in byte chunks with overlap for matches that span
a chunk boundary. Batch native dependency queries on the main thread and
yield after a measured time slice. Report completed files and bytes with
`UnityMCP.McpProgress.Report`, and check
`UnityMCP.McpCancellation.ThrowIfCancellationRequested()` between slices.
A canceled or budget-limited search is incomplete and cannot authorize
deletion. An incremental scan needs a verified baseline and must account
for added, changed, and removed files. Compile the real entry point and
provider types when testing an audit before running it.

- **Prefab assets:** use `manage_prefab {action:"edit_contents", operations}`
  (headless, all-or-nothing, `dryRun` on a throwaway copy) instead of
  `PrefabUtility.LoadPrefabContents` → mutate → `SaveAsPrefabAsset` →
  `UnloadPrefabContents` in `run_command`; keep the manual route for logic the
  ops cannot express. `manage_editor refresh_assets` picks up out-of-band
  file swaps (`git checkout`) both ways, and for scripts reports
  `fresh` / `freshness.stillStale` — whether the swapped code is loaded.
- **CharacterController in edit mode:** `controller.Move()` sweeps
  synchronously — collision response IS testable without play mode. But it
  caches its position: assigning `transform.position` between runs is
  silently ignored. Reset with `controller.enabled = false;
  transform.position = start; Physics.SyncTransforms(); controller.enabled =
  true;`.
- **Probe wide, not just the centre:** sweep N lanes across the renderer
  bounds transformed into LOCAL space (`Renderer.bounds` is world-axis-aligned
  and inflates under rotation).
- **`execute_menu_item` success means INVOKED, not finished.** Pass
  `waitForPlayModeExit:true` and check `completion`: `synchronous` (never
  entered play mode, editor idle for `settleSeconds`, default 2),
  `play_mode_exited` (after the LAST cycle of a runner that enters/exits play
  mode several times; `playModeCycles` counts them) or `timeout`
  (`completionMet:false`). A runner that writes a result file:
  `waitForArtifact:"Library/Results.json"` → `artifact_written` once the file
  differs from before the call, was written after it and stayed stable — that
  proves fresh and stable, NOT passed: read the file and check its result.
  `artifactPlayMode` (default `auto`): an item invoked from edit mode is
  accepted once play mode exited and the editor stayed in edit mode for
  `settleSeconds`, one invoked during play mode (a play-mode test that stays
  there) in play mode; `any` accepts mid-play-mode, `edit_mode` only after
  exit. A timeout reports the artifact's exists/fresh/size/mtime and
  `sameNameWrittenElsewhere` (a wrong path, e.g. `Logs/` vs `Library/`).
  Raise `settleSeconds` for runners that pause long between cycles.
  `scriptCompilePending:true` = a script edited during play mode has not
  compiled yet: the item ran the old code.
- **A menu item that throws** (Unity catches and logs it) →
  `success:false`, `code:"MENU_ITEM_THREW"`, `exceptions[]`, `completion` as
  observed (a receipt it wrote first is still `artifact_written`). It ran once:
  work it did before the throw is kept, never re-run. With nothing taking over
  (no play-mode change, no fresh artifact) the wait ends early as
  `invocation_threw`. Handled exceptions and other code's errors logged
  meanwhile are only `otherErrors`. An `async void` item's throw is caught
  only while the call waits. `unity_job cancel` / `unity_cancel` end a wait
  `canceled` (`operationAlreadyInvoked:true`), also when a domain reload cuts
  the wait off first: its re-send answers `canceled` instead of resuming.
