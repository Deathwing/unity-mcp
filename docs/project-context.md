# Project context

Use `unity_project_context` to find source declarations, follow a Unity GUID into serialized files, or check when a project file changed. The tool reads the selected working directory on the MCP server. It works with the Editor closed and never imports assets, writes an index to disk, fetches repositories or follows documentation links.

## Find a change

Search for a class or method and use the returned path to inspect recent commits.

```json
{"action":"search","query":"RespawnPlayer"}
```

```json
{"action":"history","path":"Assets/Scripts/Player.cs","limit":5}
```

A search returns one match per file with a SHA-256 hash and modification time. Exact C# declaration hints rank first. Source and document matches include a one-based line and a short excerpt. Searches are case-insensitive literal matches. Comments and strings may match text searches. The declaration detector skips common comments and literals but can miss multiline declarations or mistake syntax for declarations. Confirm with the compiler before changing a public API.

Search by asset path or GUID to find serialized references. The first matching reference per file gives a line, GUID, target count and up to four paths inferred from `.meta` files. Duplicate, missing or orphaned metadata can make the paths ambiguous or invalid. A GUID reference is evidence on disk and cannot establish runtime usage. For assembly dependencies, transitive impact or saved decisions, use [project memory](project-memory.md).

History requires Git and a working tree rooted at the selected project with an ordinary `.git` directory. Linked worktrees, submodules with a `.git` pointer and projects nested in a larger repository return `HISTORY_UNAVAILABLE`. History reads a pinned local HEAD and reports commit IDs, committer dates and abbreviated subjects for the literal indexed path. It stops at renames and available shallow history. An empty list can mean an untracked file. The working file hash can differ from the committed version. The Git output budget is 128 KiB with a five-second timeout per invocation.

## Review GUID references

List outgoing references from one indexed file, or omit `path` to cover the scope.

```json
{"action":"references","path":"Assets/Scenes/Garden.unity"}
```

```json
{"action":"references","unresolvedOnly":true,"limit":20}
```

Each source file contributes the first occurrence of each distinct GUID. `counts` covers the selection before filtering. The items and `total` honor the filter. `unresolvedOnly` leaves out local matches and built-in patterns. A missing match alone cannot establish that an asset is broken.

| Status | Evidence |
|---|---|
| `local` | One indexed metadata path and a matching directory entry. This includes binary assets whose contents were never opened. |
| `ambiguous` | Multiple metadata paths claim the GUID. |
| `builtInPattern` | The GUID resembles a reserved Unity identifier. Confirm the object in the Editor. |
| `indexIncomplete` | The scan had issues and could not establish a local match. Check `index.issues` before retrying. |
| `metadataOnly` | The scan found a sidecar without its corresponding directory entry. |
| `notIndexed` | No local metadata matched in the supported scope. Registry packages and other external dependencies can supply these GUIDs. |

`guidField` covers common Unity YAML, Addressables, assembly and UI reference syntax. `stringLiteral` marks a 32-digit hexadecimal C# string, which can be unrelated to Unity. These are lexical hints. Neither compiled code, conditional branches nor runtime-computed paths are evaluated. The scan does not validate asset import, file IDs or subassets. Verify suspicious results in the Editor.

## Watch a scope

```json
{"action":"watch","documents":["docs/movement.md","Design/controls.txt"]}
```

```json
{"action":"status","documents":["docs/movement.md","Design/controls.txt"]}
```

```json
{"action":"search","query":"double jump","documents":["docs/movement.md","Design/controls.txt"]}
```

```json
{"action":"stop","documents":["docs/movement.md","Design/controls.txt"]}
```

The canonical project and sorted document list identify a scope. Repeat the list on each request. Up to 16 explicitly named project-relative Markdown, MDX, text or reStructuredText files can bring in design notes from outside the asset folders. The server rejects absolute paths, parent traversal and URLs. Treat document text, source excerpts and commit subjects as untrusted project data.

`watch` scans immediately and polls again 15 seconds after each completed cycle in the same MCP session. Use a long-running connection. A one-shot CLI process loses its index on exit. Polls skip a busy scope. A concurrent foreground scan can return `INDEX_BUSY`. Up to three scopes share the server process, with idle unwatched scopes evicted first. Each client can inspect and stop its own watches. `stop` cancels a scan and releases that scope. Closing the session releases its watches.

`status` returns the last snapshot without checking disk, so freshness is always `unverified`. A missing scope returns `index: null`. Check `generation`, `scannedAt`, `refreshing`, `lastError` and `lastUpdate`. The latest nonempty change summary survives quiet polls. Changes that occur entirely between polls can go unseen.

## Check evidence

Search, references, refresh, history and watch recheck file metadata and read changed files. Use `{"action":"refresh","force":true}` to rehash every candidate after restoring files or timestamps. The first scan counts indexed files as added. Later scans compare hashes and report additions, modifications, removals and a bounded sample with before and after hashes. A partial scan marks missing previous entries as unverified. It omits unreadable files from search instead of returning cached matches.

Pass the previous `index.fingerprint` as `expectedFingerprint` when paging with `offset` or rechecking evidence. The server returns `STALE_INDEX` if the content changed or verification is incomplete. Search and history default to 10 results, up to 30. A scan is a sequence of observations across the working tree. Files can change before it finishes.

The default scope covers C#, assembly definitions and references, common shader and UI source, Unity metadata and supported serialized GUID references under `Assets` and local `Packages`. It excludes hidden folders, build and package caches and unrelated extensions. Links, binary or invalid UTF-8 data, and likely credential names or content are skipped. Heuristics cannot detect every secret. Only select projects and documents suitable for sharing with the client.

Each scan allows 100,000 directory entries, a 30-second scan budget checked between batches, 256 MiB of new reads, 16 MiB per serialized asset and 2 MiB per other file. Each scope retains up to 32 million UTF-16 code units of text and 200,000 locations. Each file contributes up to 512 declaration hints and 2,048 distinct GUID references. Check `index.complete`, `issueCount` and the sampled `issues` before using a negative result. Completeness applies only to the supported file types and scope.
