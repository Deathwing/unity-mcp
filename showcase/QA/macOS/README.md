# Last Ferry native macOS QA

Use an activated Unity 6 Editor matching `showcase/ProjectSettings/ProjectVersion.txt`, its macOS standalone module, Node 22, npm and the standard macOS command-line utilities. npm and Unity need access to the pinned dependencies or their caches. From the Unity MCP checkout, run

```sh
bash "showcase/QA/macOS/Last Ferry QA.command"
```

In an exported kit, run `bash "Last Ferry QA.command"` in the kit directory. Set `FERRY_UNITY` to an alternate installation's Unity executable if needed. The script creates a fresh private directory under the system temporary directory, prints its receipt path on exit, and leaves detailed logs and player artifacts there. Copy the receipt before the system purges temporary files.

The launcher stages the current working bytes of the exact paths in `source-files.txt`, including relevant files that have not been committed. The list includes the two public QA runners, required TypeScript sources, Unity package, showcase assets, package manifests and three project settings files. It excludes generated Ferry scenes, user settings, Lab manifests and imported caches. Update the inventory when required source dependencies change. The source fingerprint identifies the staged relative paths and file contents; line-ending conversions change it.

The run imports the showcase, verifies four required EditMode fixtures, builds both apps, reads each bundle's executable name, hashes the executable and verifies its complete archive through Playtest Lab. It checks three solo policies, a fixed save/resume, the deliberate regression and repaired replay, and a two-process crew handoff during a simulated disconnect. A failed stage or a mismatch between a report and the pinned builds produces a failing exit status.

**Export a standalone source kit.** With Node 22, run this from the checkout. The destination must be new and its parent must exist.

```sh
node showcase/QA/macOS/stage.mjs export . ../Last-Ferry-Mac-QA
```

The exporter places the launcher, README and `source.sha256` next to `unity-mcp/`. Keep that layout when zipping. On a POSIX host the exporter makes the root launcher executable. A recipient of a Windows-created zip can always start it with the Bash command above. The exported launcher checks the staged source digest against the supplied checksum before installing dependencies. For local checks of the receipt validator, run `node --test showcase/QA/macOS/receipt.test.mjs` in the checkout.

**Share the receipt.** `run.json` follows the [mission report run schema](../../../docs/mission-report.md) and can be copied into a report bundle's manifest directory and listed under `runs`. It includes the source fingerprint, reported component versions, hardware model, architecture, RAM, tested archive digests and checked outcomes. It omits hostnames, usernames, filesystem paths, raw player records and credentials. Logs and raw campaign reports remain local.
