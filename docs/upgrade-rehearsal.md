# Rehearse Editor and package upgrades

`unity_upgrade_rehearsal` prepares an independent project copy from the current assets, packages and project settings, including uncommitted changes. It records content hashes, checks embedded-package minimum Editor versions and previews exact registry pins. Relative local package references can point to embedded folders in `Packages/`. Other local packages, embedded packages overriding a requested registry upgrade, and Editor downgrades need attention before staging.

```json
{
  "action": "plan",
  "targetEditor": "6000.0.84f1",
  "packages": {"com.unity.test-framework": "1.5.1"}
}
```

Provide either an Editor change, a direct package change, or both. Review the issues and repeat with `"action":"stage"` and the plan's `reviewToken` in `approve`. The inputs must match the reviewed bytes. Stage returns a run ID, a disposable project path and an argument array for the selected Unity executable. It copies `Assets`, `Packages` and `ProjectSettings` under `Library/UnityMCP/UpgradeRehearsals/`, with independent files. Package changes are applied to the copy's manifest. The copy retains its source Editor version so the target Editor can run its normal migrations.

Run the target Unity executable with the returned `editorArgs`. These select the isolated copy, enable API updating, run the full EditMode suite, and write the Editor log and NUnit results beside the copy. Upgrading a project may execute its Editor scripts and resolve packages from its configured registries. Use the same dependencies and environment as the intended migration.

After Unity exits, call `{"action":"validate","runId":"<staged run ID>"}` against the original project. The report lists changed authoring files and package pins, missing or duplicate asset GUIDs, package resolution or compiler errors, and the test summary. A validated run requires evidence for the target Editor, migrated project version, expected package pins, the staged batch command and a completed nonempty EditMode run. Skipped tests are counted. Missing, stale or mismatched evidence is reported as incomplete.

The copy excludes generated caches, Git metadata and files outside the three Unity project directories. Projects with linked inputs, files over 128 MiB, more than 40,000 entries or more than 512 MiB of inputs exceed the supported scope. Source control, custom external build steps and deployment migrations remain project responsibilities. Retain the run directory to inspect changes or remove it once review is complete.
