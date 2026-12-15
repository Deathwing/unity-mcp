# Contributing to unity-mcp

Bug reports, fixes and new tools are welcome. This document describes how to set up a checkout, where things live, how to add a tool, and what a pull request needs before it can be merged.

- Bugs and feature requests: use the issue forms.
- Ask installation and usage questions in [Q&A](https://github.com/Deathwing/unity-mcp/discussions/categories/q-a). Mark the reply that solves your problem as the answer.
- Discuss early proposals in [Ideas](https://github.com/Deathwing/unity-mcp/discussions/categories/ideas) and share projects in [Show and tell](https://github.com/Deathwing/unity-mcp/discussions/categories/show-and-tell).
- Security problems: do not open a public issue. Follow [SECURITY.md](SECURITY.md).

Follow the [Code of Conduct](CODE_OF_CONDUCT.md). Before sharing a project or a log, remove personal details and check that you have permission to publish it. Git records both a name and an email address on each commit. Check both before opening a pull request if you use a pseudonym.

For a larger change (a new tool family, a protocol change, a new host integration) open an issue first so the approach can be agreed before you write the code.

## Development setup

You need:

- Node.js 22 (the version CI uses; `package.json` accepts 20 or newer) and npm.
- Git.
- For changes to the Unity package: Unity 6 (6000.x), and a Unity 2022.3 editor if the change touches code that must keep compiling there.

```bash
git clone https://github.com/Deathwing/unity-mcp.git
cd unity-mcp
npm ci
npm run typecheck
npm test
```

In Windows PowerShell, `npm.cmd` and `npx.cmd` invoke the Windows launchers.

Text files have LF line endings in every checkout and archive, whatever `core.autocrlf` says (`.gitattributes`: `* text=auto eol=lf`; `src/line-endings.test.ts` guards it). A Windows clone made before that rule still has CRLF files: commit or stash your work, then run `git rm -r --cached -q . && git reset -q --hard` once to rewrite the working tree.

To run the server from your checkout, register `node <checkout>/bin/launch.cjs` as a stdio MCP server in your client. The out-of-band CLI talks to the Editor without an MCP client:

```bash
node bin/cli.cjs doctor
node bin/cli.cjs editors
node bin/cli.cjs list --filter material
node bin/cli.cjs call run_command '{"code":"return Application.unityVersion;"}'
node bin/cli.cjs call run_command @params.json    # params from a file ('@params.json' in PowerShell); '-' reads standard input
```

To use the Unity package from your checkout in a Unity project, call `unity_install_package` with that project's `projectPath`. With the default `source: "local"` it writes a `file:` reference to `unity-plugin/` into the project's `Packages/manifest.json`.

## Repository layout

| Path | Contents |
|---|---|
| `src/` | The TypeScript MCP server. `server.ts` is the entry point, `server-core.ts` the server without its transport, `unity-bridge.ts` the TCP client to the Editor, `local-tools.ts` the tools implemented in the server, `http-server.ts` the optional Streamable HTTP endpoint, `cli.ts` the CLI. Tests sit next to the sources as `*.test.ts`. |
| `bin/` | `launch.cjs` starts the server (it installs npm dependencies on the first run and reports a failed start) and `cli.cjs` starts the CLI. |
| `scripts/` | `gen-readme-tools.ts` (generated tool tables) and the live validation scripts, which need a running Editor. |
| `skills/unity-mcp/` | The agent skill. `SKILL.md` loads whole whenever the skill triggers, so it holds only short forms; detail goes into a file under `references/` that SKILL.md's "Reference files" table names with when to read it. Reference files link to each other relative to their own folder. `references/tools.md` is generated. |
| `docs/` | The documentation pages for people: installation, configuration, architecture and more. |
| `website/` | The documentation site, a VitePress project without content of its own. It is built from `README.md`, `docs/`, the skill references, `CHANGELOG.md`, `CONTRIBUTING.md` and `SECURITY.md`. |
| `host-assets/copilot/` | `UnityWorker.agent.md`, the Copilot worker subagent that `unity_install_package` installs into a project's `.github/agents/`. |
| `claude-ui/` | The optional Claude Code UI mod (`unity-mcp-ui`). |
| `.claude-plugin/` | Claude Code plugin and marketplace manifests. |
| `unity-plugin/` | The Unity package `com.mcp.unity-mcp`. |
| `unity-plugin/Editor/` | Editor assembly `UnityMCP`: the TCP listener (`MCPServer.cs`), tool discovery (`ToolRegistry.cs`) and the tools in `Editor/Tools/`. |
| `unity-plugin/Runtime/` | Assembly `UnityMCP.Runtime`: the development-player bridge (`PlayerBridge.cs`). It compiles only in the Editor and in development builds. |
| `unity-plugin/Tests/Editor/` | EditMode tests (assembly `UnityMCP.Editor.Tests`). |

## Adding or changing a tool

There are two kinds of tools.

### Unity Editor tool (C#)

A tool that needs Unity APIs is a static method in `unity-plugin/Editor/Tools/`:

```csharp
[MCPTool("manage_example", Description = "What the tool does and what it returns.", Tags = new[] { "editor" })]
[MCPParam("action", Required = true, EnumValues = new[] { "get", "set" }, Description = "Action to perform.")]
[MCPParam("value", Type = "number", Description = "set: the new value.")]
public static object ManageExample(Dictionary<string, object> args)
{
    // ...
}
```

- The method signature is `static object Name(Dictionary<string, object> args)`. `ToolRegistry` discovers the attribute by reflection after every assembly reload; nothing else has to be registered. MCP clients see the tool as `unity_<name>`.
- `MCPToolAttribute.cs` documents every attribute property. Set `ReadOnly`, `Destructive` or `Idempotent` only when the hint is true for every action of the tool.
- Tools run on the Editor main thread. `MainThreadFree` is reserved for tools that touch no Unity API.
- Return errors with `ToolError.Make` and a code from `ToolErrorCodes`, so agents get a machine-readable code.
- If the tool, or one of its actions, must not run inside `batch` (it is asynchronous, can open a modal dialog, or changes state that Undo cannot revert), add a rule to `Editor/BatchPolicy.cs`.
- Code that needs an optional Unity package goes behind the matching `UNITY_MCP_HAS_*` define from `Editor/UnityMCP.asmdef`, or uses reflection. The package must compile without any optional package installed.
- Unity needs a `.meta` file next to every file in a package. Let the Editor create it for a new file and commit it together with the file.
- Add EditMode tests in `unity-plugin/Tests/Editor/`.

### Local tool (TypeScript)

A tool that runs in the Node.js server (setup, diagnostics, anything that must work without a connected Editor) is an entry in the `definitions` array of `createLocalToolRegistry` in `src/local-tools.ts`: a `tool` (name with the `unity_` prefix, description, JSON `inputSchema`) and a `handler`. Add its tags to `LOCAL_TOOL_TAGS` in `src/tool-catalog.ts` and a test in `src/`.

### Stability

A new tool starts as experimental: add its name, with the `unity_` prefix, to `EXPERIMENTAL_TOOLS` in `src/tool-stability.ts`. The generated tables mark it, and `unity_list_tools` reports it with `stability: "experimental"` where it returns whole descriptions. `src/tool-stability.test.ts` fails for a tool that is in neither that list nor its own list of stable tools. Take a tool out of `EXPERIMENTAL_TOOLS` in the release that declares it stable, add it to the test's list, regenerate the tool tables and name it in the changelog. From then on, list a change that can break a caller under *Changed*.

### Regenerate the tool tables

After any change to the tool catalog (a tool added, removed or renamed, or a changed description, tag, action list or stability), run:

```bash
npm run gen:readme
```

It rewrites the tool table in `README.md` (between the `unity-mcp-tools` markers) and `skills/unity-mcp/references/tools.md` from the `[MCPTool]` attributes and the local tool registry. Commit the result. `npm run gen:readme -- --check` exits with status 1 when either file is out of date; CI runs it, and `npm test` makes the same comparison.

## Testing

### Node tests

`npm test` runs every `src/*.test.ts` with Node's test runner. The tests need no Unity installation; they use fake editors.

- Start every test file with `import "./test-temp.js";` before any other import. It moves the process's temp directory to a private folder, so the port files of fake editors are never picked up by a unity-mcp server running on the same machine. `src/test-isolation.test.ts` enforces this.
- Run one file with `npx tsx --test src/http-server.test.ts`.
- CI runs the suite on Linux, Windows and macOS. Skip a test that cannot run on a platform explicitly, with the reason, instead of letting it fail.

The `claude-ui` mod has its own checks, which need the Claude Code CLI:

```bash
claude plugin validate --strict claude-ui
claude plugin test claude-ui
```

### Unity EditMode tests

Changes to `unity-plugin/` need the EditMode tests. Run them in a disposable Unity project, never in a project you care about: the tests create and delete assets and scenes.

1. Add the package from your checkout to the disposable project (see Development setup).
2. Add `"testables": ["com.mcp.unity-mcp"]` to that project's `Packages/manifest.json` so Unity discovers the package's tests.
3. Run the whole suite headless:

```bash
Unity -batchmode -projectPath <project> -runTests -testPlatform EditMode \
      -testResults <project>/results-edit.xml -logFile <project>/edit.log
```

Do not pass `-quit` together with `-runTests`. The results file is NUnit XML; check that the total test count is not zero and that nothing failed.

In `SourceFreshnessTests` and `ReloadResumeTests`, the tests that write to the project are in the NUnit category `WritesProjectAssets`, defined once in `Tests/Editor/TestCategories.cs`. These tests create files under `Assets/`, or run a full asset refresh that also imports other pending changes. The other tests in those two fixtures neither write under `Assets/` nor refresh the asset database: they go through test seams, and the `read_console` test passes `refreshAssets:false`. Give the category to any new test in those fixtures that writes project assets or refreshes the asset database. To run the two fixtures in a project other people are editing, leave the category out: pass `-testCategory "!WritesProjectAssets"` in batchmode, or `excludeCategories:["WritesProjectAssets"]` to `unity_run_tests`. Even then, one `ReloadResumeTests` test clears the Editor's Console window, and the `execute_menu_item` tests write a file under `Library/`. The other fixtures create assets and scenes without the category, so run the full suite in a disposable project.

Unity 6 (6000.x) is the priority for features and verification. The package declares Unity 2022.3 as its minimum version, so shared code must keep compiling there: guard newer APIs with version defines or `#if UNITY_6000_0_OR_NEWER`, and say in the pull request which Unity versions you ran.

The `test:*:live` scripts in `package.json` drive a real Editor through the MCP server. They need an open disposable Unity project (the header of each script in `scripts/` names the packages and environment variables it expects, usually `UNITY_PROJECT_PATH`) and are not part of CI. `test:dialogs:live` runs on Windows only.

### Platforms

unity-mcp is developed on Windows and also used on macOS, and CI runs the Node tests on Linux, Windows and macOS. Some features are limited by platform, and the tool descriptions say so. Examples: `unity_focus_editor` and `unity_player_firewall` work on Windows only, and answering native modal dialogs is on by default on Windows and opt-in on macOS and Linux (`UNITY_MCP_NATIVE_DIALOGS=1` in the Editor's environment). When you change platform-specific code, say in the pull request which platforms you tested.

## Documentation

Edit the Markdown sources (`README.md`, `docs/`, `skills/unity-mcp/`), not the copies the site generates under `website/`. To check a documentation change, build the site:

```bash
cd website
npm ci
npm run build
```

The build fails on a dead link between pages. `website/README.md` describes the site.

## Coding rules

- **stdout is the protocol channel.** On stdio the server's stdout carries only MCP protocol messages. Write diagnostics to stderr (`process.stderr.write`, `console.error`); a stray `console.log` corrupts the protocol stream.
- TypeScript is checked in strict mode. `npm run typecheck` covers `src/`.
- Keep a tool's description accurate. Agents read it as the tool's documentation, and the generated tables are built from it.
- Do not weaken the checks described in [SECURITY.md](SECURITY.md) (loopback binding, the session token handshake, the HTTP Host, Origin and token checks) without discussing it in an issue first.
- Keep changes focused. Unrelated reformatting makes a pull request hard to review.

## Reporting a bug

A useful bug report contains:

- the output of `unity_doctor` (ask your agent to call it, or run `node bin/cli.cjs doctor`),
- the unity-mcp server version (`version` in `package.json`) and the Unity package version (Package Manager, or `pluginVersion` in `unity_get_status`),
- the Unity version, for example `6000.0.84f1`,
- the operating system,
- the MCP client and its version (Claude Code, VS Code, Cursor, Codex, ...),
- the tool call that failed, with its arguments and the complete answer,
- what you expected and what happened instead,
- the relevant part of `Editor.log` when the Editor misbehaved.

Remove anything private (project paths, user names, tokens) before you post logs.

## Pull requests

All changes to `main` go through a pull request, including changes by maintainers. The six required checks cover the Claude Code plugins and the Node test matrix (Linux on Node 20, 22 and 24, Windows and macOS on Node 22). There is no minimum approval count.

For Unity package changes, include the result of a local EditMode run. The [Unity CI guide](docs/unity-ci.md) explains how to prepare a disposable project and how the licensed workflow runs on trusted revisions of `main`.

Before you open a pull request:

- [ ] `npm run typecheck` passes.
- [ ] `npm test` passes.
- [ ] `npm run gen:readme -- --check` passes (run `npm run gen:readme` if the tool catalog changed).
- [ ] For C# changes: the EditMode tests ran in a disposable project, and the description names the Unity version(s) used.
- [ ] New behaviour has a test; a bug fix has a test that fails without the fix.
- [ ] User-visible changes have a line under `## [Unreleased]` in `CHANGELOG.md`, in the matching `Added`, `Changed` or `Fixed` group. Describe the change from the user's side.
- [ ] The description says what changed, why, and how you verified it.

Contributions are accepted under the [MIT License](LICENSE) of this repository.

## Releasing

The server, the Unity package and the `unity-mcp-ui` mod share one version number. A maintainer releases them together:

1. Bump the version in `package.json`, `package-lock.json` (the top-level `version` and the one under `packages[""]`), `.claude-plugin/plugin.json`, `unity-plugin/package.json` and `claude-ui/.claude-plugin/plugin.json`. Set `PackageVersion` in `unity-plugin/Runtime/PlayerBridge.cs` to the same version and both `ref` values in `.claude-plugin/marketplace.json` to the new tag `v<version>`. Update the pinned tag in the git URL in `README.md`, `docs/install.md` and `unity-plugin/README.md`, and the server version in `showcase/README.md`. `src/versions.test.ts` fails when any of them disagree.
2. In `CHANGELOG.md`, rename `## [Unreleased]` to `## [<version>] — <YYYY-MM-DD>` and add a new, empty `## [Unreleased]` above it. At the end of the file, point the `[Unreleased]` link at the new tag and add a link for the new version.
3. Run `npm run typecheck`, `npm test` and `npm run gen:readme -- --check`. Run the [EditMode suite](docs/unity-ci.md) locally on Unity 6 before tagging, and on Unity 2022.3 when shared code changed. Build the documentation with `npm ci` and `npm run build` in `website/`.
4. Open a release pull request against `main`. Bring the release branch up to date with `main` and wait for the checks on the final revision. Repeat the affected tests if the candidate changes.
5. Tag the exact tested pull request head as `v<version>` and push only that tag. Verify the remote tag points to the tested commit before merging. The marketplace on `main` and `unity_install_package` with `source: "github"` both depend on that tag. Squash-merge the unchanged pull request through GitHub. Verify that the merged tree matches the tagged tree before packaging. The two commits can have different IDs.
6. Install the plugins from the marketplace in a clean Claude Code config folder (`CLAUDE_CONFIG_DIR`) and check that both install at the new version.
7. Create the GitHub release for the tag, with the version's section of `CHANGELOG.md` as its notes. Links in the notes must be absolute (`https://github.com/Deathwing/unity-mcp/blob/v<version>/…`), because a relative link does not resolve on a release page. Attach the source as `Unity-MCP-<version>.zip` (`git archive --format=zip v<version>`), the Unity package as `com.mcp.unity-mcp-<version>.tgz` (`npm pack` in `unity-plugin/` of a clean export of the tag) and their SHA-256 sums as `SHA256SUMS.txt`. Releases are immutable: once published, the tag cannot move, so a mistake is fixed with a new patch release.
