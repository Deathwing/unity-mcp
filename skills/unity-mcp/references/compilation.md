# Compilation and domain reloads — details

Read this before an edit → compile → test loop, and when a result looks as if
old code ran (`sourceFresh:false`, `staleSources`, `compilationFailed`).

## Golden rule 5 in full

5. **Trust the compile result in the response — and read `compilationFailed`
   AND `sourceFresh`.** Script tools wait for compilation and return errors
   inline; no console polling. `is_compiling`, `get_project_info`,
   `read_console.groundTruth` and `unity_get_status` carry `compilationFailed`:
   the editor's own "scripts still have errors, the OLD assemblies are loaded"
   flag. `ready` + `compilationFailed:false` does NOT prove that scripts edited
   outside the editor (another agent, git, a shell) are loaded — an unfocused
   editor imports them only on focus. `sourceFresh:false` (`get_state`,
   `is_compiling`, `get_project_info`, `read_console.groundTruth`;
   `sourceFreshness.fresh` in `unity_get_status`) and a `staleSources` field on
   `run_command` / menu / `run_tests` results mean script files changed after
   their last compile, so you may have run the PREVIOUS code:
   `manage_editor {action:"refresh_assets"}` first (or pass `ensureFresh:true`).
   With `compilationFailed:true` too, fix the errors first — no compile loads
   them. `sources.omittedFromCompilation` (scripts Unity leaves out of their
   assembly) does not make `sourceFresh` false; refresh_assets repairs them.
   An INCOMPLETE check is not a stale one: `sourceFresh:false` or
   `staleSources` with `pending`/`count` 0, `reloadPending:false` and
   `truncated` or `inventoryPending` means the check did not finish, so
   nothing is known to be stale. With `reloadPending:true` the previous code
   ran (a rebuilt assembly is not loaded yet), whatever the other fields say.
   `unchecked` of `inputs` (examples in `uncheckedSample`) were not
   reached within the scan budget, `unscannedFolder` is where the scan for
   new, unimported scripts stopped, and `inventoryPending` means the script
   list was just rebuilt (after a reload, import or compile) and that scan has
   not run yet; it usually clears within seconds. `get_state` and the check
   before `run_command`, menu items and tests use the same budget. To be sure
   before running code, pass `ensureFresh:true`: it checks every input and
   refuses when one is stale or the check cannot finish.

## Compilation & domain reloads (important!)

Editing/creating a `.cs` file triggers compilation; **success** triggers a
domain reload that briefly cuts the bridge. Handled automatically:

- The call may take 10–60 s and returns `compilation: {compiled, success,
  errors?, warnings?, note?}`.
- The bridge re-sends a call the reload cut off by itself (the pre-reload
  compile outcome is recovered for you): `edit_script` / `apply_text_edits` /
  `manage_script` then answer `resumedAfterDomainReload:true` (checked against
  the file's pre/post-edit hash, never applied twice); other mutating tools
  answer `INTERRUPTED` instead of running a second time. If YOU get a bridge
  error: `transmitted:false` (e.g. `RECONNECT_TIMEOUT`) → retry;
  `resultKnown:false` (`CONNECTION_LOST`, `RESULT_UNKNOWN`) → read the file
  first, because a retry is a new call.
- `edit_script` "oldString not found" carries `closestMatch` (the line where
  the most pattern lines match and the first line that differs, or a line two
  edits joined). A `warning` says when newString dropped oldString's trailing
  newline and joined the next line on.
- Failed compiles do NOT reload; the file stays saved WITH the errors. Fix
  them with another `edit_script`. **Consequence:** `run_command` / menu items
  still execute the LAST GOOD assembly — results can all "pass" against code
  that never loaded. Any edit→test loop checks `compilation.success` first.
- `{compiled:false, success:true}` = **nothing compiled** (no code change), the
  old assembly is still live. Re-writing a line to itself does not force a
  recompile. `compiled` is only ever a compile that started during this call
  (never one from before it).
- **Scripts changed outside the editor** (another agent, git, a shell):
  `manage_editor {action:"refresh_assets"}` finds every source modified after
  its assembly's last compile (the editor's file watcher misses some, e.g.
  while unfocused), force-imports what the compile needs, waits for it and
  answers `{compileRequested, compiled, compiledAssemblies, fresh,
  reloadPending, freshness:{staleBefore, reimported, notReimported?,
  stillStale, repaired, omittedFromCompilation}}`.
  It imports new scripts, changed assembly definitions and one script per
  stale assembly, not every touched file (a force-import rewrites the file's
  time): once a compile after that import succeeds, every script of the
  assembly written before the import counts as loaded, also when the compiler
  found nothing to rebuild (an updated package or a branch switch that
  rewrote files with the same content). One call ends fresh.
  `fresh:false` + `stillStale` → those files still run OLD code;
  `notReimported` → call it again for the rest. `force:true`
  always requests a compile; `paths:[...]` force-imports named files — use
  them when a tool kept an old file timestamp (robocopy, unzip, `cp -p`), which
  hides the edit. A file only touched (same content, e.g. `git stash pop`) that
  Unity did not reimport stays in `sources.pending` until refresh_assets
  imports it or another script of its assembly.
- **A script Unity imported but never compiles** (its partial's members
  "do not exist", yet it is a MonoScript with its own GUID): Unity adds a
  script to its compile list only on its first import, and a new `.cs`
  imported while the domain reloads loses that, so no reimport, Refresh or
  clean compile adds it. `refresh_assets` and `manage_asset import` of the
  file re-register it by default (moved to a temporary name and straight
  back, GUID and content kept): `freshness.repaired` / `script.repair`.
  Still in `omittedFromCompilation` afterwards → rename it with
  `manage_asset move`. An entry with `leftAt` = the move back failed and the
  script sits at that temporary name: move it back as the note says.
  `repairOmitted:false` only reports.
- `{compiled:false, success:false}` = nothing recompiled AND errors from an
  earlier compile are still standing (`compilationFailed`). Fix them
  (`read_console {filter:"error"}`) before trusting any result.
- Each successful `.cs` edit costs a compile + reload: batch edits to one
  file into a single `edit_script` call.
