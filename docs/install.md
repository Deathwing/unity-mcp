# Installation

Install the server once in your MCP client and add the matching Unity package to each project. For a desktop client that supports MCPB, start with the [desktop bundle](#desktop-bundle-mcpb) and pair it with [OpenUPM](#openupm). For Claude Code, use the [plugin](#claude-code-plugin). Any stdio client can use a [clone](#clone).

## Requirements

- Node.js 20 or newer. A compatible runtime supplied by your client works for the bundle. The plugin and clone also need npm.
- Unity 2022.3 or newer. Unity 6 (6000.x) is recommended.
- An MCP client. Twelve hosts are configured automatically (see [Manual MCP config per host](#manual-mcp-config-per-host)); any other client works with the stdio command below.
- Git on `PATH`, for the git URL route (`source: "github"`, or a git URL in the Package Manager). Unity runs Git to fetch the package.

## 1. Get the server

Choose one method per client to avoid running a second server. The npm package named `unity-mcp` belongs to a different project.

### Desktop bundle (MCPB)

The [official MCP Registry](https://registry.modelcontextprotocol.io/?q=io.github.Deathwing%2Funity-mcp) lists this server as `io.github.Deathwing/unity-mcp`. The [1.6.3 desktop release](https://github.com/Deathwing/unity-mcp/releases/tag/mcpb-1.6.3) includes the bundle and its checksum. The bundle contains the server and its Node dependencies for Windows, macOS and Linux on x64 and arm64.

1. [Download unity-mcp-1.6.3.mcpb](https://github.com/Deathwing/unity-mcp/releases/download/mcpb-1.6.3/unity-mcp-1.6.3.mcpb) and import it in an MCPB-compatible client. In [Claude Desktop](https://support.claude.com/en/articles/10949351-getting-started-with-local-mcp-servers-on-claude-desktop), open **Settings → Desktop app**, select **Manage** next to **Extensions**, then **Advanced settings → Install Extension**.
2. If you have several Editors open, set **Unity project directory** to the project root containing `Assets` and `Packages`. This sets `UNITY_PROJECT_PATH` for the server.
3. Add the Editor package through [OpenUPM](#openupm) or a [Git URL](#git-url). Both keep the project independent of the client's extension folder. The client already starts the server, so skip manual MCP registration.

### Claude Code plugin

```
/plugin marketplace add Deathwing/unity-mcp
/plugin install unity-mcp@unity-mcp
```

The plugin registers the `unity-mcp` MCP server and the bundled skill (`/unity-mcp:unity-mcp`) for every project you open, so there is no `.mcp.json` to write. In a session, `/plugin install` opens the plugin's details so you can choose a scope and confirm. Start a new session afterwards, or run `/reload-plugins --force`: a plain `/reload-plugins` can decline to add a plugin's MCP server to a running session.

The marketplace pins both plugins, unity-mcp and unity-mcp-ui, to the release tag `v<version>`. An install or an update gets a released version, never unreleased work on `main`.

A plugin config is global, so it cannot set `UNITY_PROJECT_PATH` per project. Open the session in the Unity project folder, or see [Several editors and project scoping](#several-editors-and-project-scoping).

Claude Code does not install the plugin's npm dependencies: the `overrides` entry in `package.json` makes it skip its automatic dependency install for this plugin. The launcher installs them on the first start and whenever an update adds a missing dependency (`npm install --include=dev` in the plugin folder, output on stderr; see [What the launcher does](#what-the-launcher-does)). That first start takes longer and needs npm and network access. If the install fails, the start ends with exit code 82, see [troubleshooting.md](troubleshooting.md#launcher-exit-codes).

The plugin is for Claude Code. claude.ai and Cowork do not install plugins that have a top-level `bin/` folder, which this one has.

Claude Code runs the plugin from its plugin cache, one folder per plugin version (`<config folder>/plugins/cache/unity-mcp/unity-mcp/<version>`, where the config folder is `~/.claude` or `$CLAUDE_CONFIG_DIR`). It removes an old version's folder some days after a plugin update. See [From the Claude Code plugin](#from-the-claude-code-plugin) for what that means for the Unity package.

### Clone

```bash
git clone https://github.com/Deathwing/unity-mcp
```

Your MCP host starts the server with:

```bash
node /absolute/path/to/unity-mcp/bin/launch.cjs
```

### What the launcher does

`bin/launch.cjs` checks the runtime dependencies and the `tsx` launcher at startup. If any are missing, as on the first run from a clone, it runs `npm install --include=dev` in the server folder. It reports progress on stderr and reserves stdout for MCP messages. It then starts `src/server.ts` and passes the host's working directory on, so the server can tell which Unity project the session belongs to.

| Launcher argument | Effect |
|---|---|
| (none) | stdio server |
| `--http`, `--http <port>`, `--http=<port>` | Shared HTTP endpoint, see [Shared HTTP endpoint](#shared-http-endpoint) |
| `--stdio` | Forces stdio even when `UNITY_MCP_HTTP` is set |
| `--preflight` | Checks every start requirement, prints a JSON report and exits. Starts and installs nothing. See [troubleshooting.md](troubleshooting.md#launcher-exit-codes) |

`bin/cli.cjs` is a second launcher for the out-of-band command line (`list`, `call`, `doctor`, `editors`, `skill`). It reaches the editor without an MCP client. If a runtime dependency is missing, it exits with code 82 and identifies the missing file. Run `npm install --include=dev` in the server folder or start the server launcher to install it. See [troubleshooting.md](troubleshooting.md#when-a-client-hides-tools).

## 2. Add the Unity package

Choose [OpenUPM](#openupm), [agent setup](#agent-setup) or a [Git URL](#git-url). Once Unity finishes compiling, ask your agent to run `unity_get_status`. Check that `bridgeConnected` is `true`, `connectedEditor.project` identifies your project and `pluginVersion` matches the server version. Run `unity_doctor` if the Editor does not connect.

### OpenUPM

The [OpenUPM package](https://openupm.com/packages/com.mcp.unity-mcp/) installs the Editor bridge. From the project root, run the following command with npm and Node.js 22.9+ or 20.17–20.x.

```bash
npx openupm-cli add com.mcp.unity-mcp@1.6.3
```

If you already have the [OpenUPM CLI](https://github.com/openupm/openupm-cli#add-packages), use `openupm add com.mcp.unity-mcp@1.6.3`. Both commands add the registry scope and pin the package in `Packages/manifest.json`.

**Using Unity's Package Manager without the CLI**

1. Open **Edit → Project Settings → Package Manager → Scoped Registries**. Select the registry for `https://package.openupm.com` if it exists. Otherwise add a registry named `OpenUPM` with that URL.
2. Add `com.mcp.unity-mcp` to **Scope(s)** and keep the existing scopes. Select **Save** for a new registry or **Apply** for an existing one.
3. In the Package Manager window, open **+** and choose **Install package by name** (**Add package by name** in Unity 2022.3). Enter `com.mcp.unity-mcp` as the name and `1.6.3` as the version.

For a shared project, commit `Packages/manifest.json` and `Packages/packages-lock.json` after Unity resolves the package. If you also use the agent setup below, omit `source` to keep the registry pin.

### Agent setup

Ask your agent to call `unity_install_package` with `projectPath` set to the Unity project, for example `C:/Projects/SpaceGame`. The tool is outside the default tool list, so the agent runs it through `unity_call`. One call does three things:

1. Adds the package `com.mcp.unity-mcp` to `Packages/manifest.json`.
2. Writes the MCP config entry for each selected host.
3. Installs the agent skill in each selected host's format, and the `UnityWorker` agent file where the host needs one.

Set `dryRun: true` to preview these changes. If a desktop bundle already registers the server, use `configureWorkspaceMcp: false` to avoid a second entry.

| Parameter | Default | Meaning |
|---|---|---|
| `projectPath` | required | The Unity project folder |
| `source` | `local`; `github` from the Claude Code plugin | `local` writes a `file:` path from the project's `Packages` folder to the server's `unity-plugin` folder, see [File paths](#file-paths). `github` writes the git URL pinned to this server's release, see [Git URL](#git-url). Without `source`, a project that already installs the package from a registry, from a git URL or embedded under `Packages/` keeps that install, and `notes` says how to change it |
| `hosts` | `auto` | Which hosts to configure: `auto`, `all`, or one or more host ids. A string or an array |
| `hostRoot` | see below | Folder that receives the project-level host config |
| `configureWorkspaceMcp` | `true` | Merge the `unity-mcp` entry into each selected host's MCP config |
| `installAgentSkill` | `true` | Install the bundled skill for each selected host |
| `installWorkerAgent` | `true` | Copy `UnityWorker.agent.md` into `.github/agents/` (VS Code and Copilot CLI). Never overwrites an existing file |
| `dryRun` | `false` | Write nothing. Report the manifest change, each host's config path and the entry that would be written (`mcpPreview`), plus coexistence findings |
| `force` | `false` | Replace an existing `unity-mcp` entry that points at a different install in a project-level config, and let `updateEmbedded` downgrade a newer embedded package |
| `allowDuplicate` | `false` | Write the Claude Code `.mcp.json` entry and `.claude/skills` copy even though the unity-mcp plugin is enabled and already provides both |
| `updateEmbedded` | `false` | Replace a copy embedded under `Packages/` with the version bundled with this server |
| `backupLegacyPlugin` | `true` | Move an existing `Assets/Plugins/UnityMCP` folder into `.unity-mcp-backups` |

### File paths

`source: "local"` writes a path relative to the project's `Packages` folder, for example `file:../../unity-mcp/unity-plugin`. On Windows, when the Unity project and the server are on different drives, no relative path exists. The installer then writes an absolute path with forward slashes, for example `file:D:/Tools/unity-mcp/unity-plugin`, and adds a warning: that reference works only on this machine. Use `source: "github"` for a project that others check out.

### Git URL

`source: "github"` writes the package's git URL pinned to the release of the server that runs the install. The tag is `v` plus the server version, and the `path` parameter comes before the revision:

```
https://github.com/Deathwing/unity-mcp.git?path=unity-plugin#v1.6.3
```

A git URL works in every checkout of the project, so it suits a team and CI. Unity records the commit it resolved in `Packages/packages-lock.json` and keeps it until the package is updated, see [Updating](#updating).

To add the package by hand, open the Package Manager, click **+** and choose **Install package from git URL** (Unity 6; **Add package from git URL** in Unity 2022.3). Enter the URL above with the tag of your server's version. Without a `#` revision Unity installs the newest commit of the default branch. The git URL route needs Git on `PATH`.

The installer recognizes the URL in other spellings too: with or without `.git`, a trailing `/`, `path=/unity-plugin`, and any revision after `#`. Such an entry counts as a git URL install in `unity_get_status`, `unity_doctor` and `unity_install_package`. When it is not pinned to the running server's release, `notes` says that `source: "github"` moves it there. If the manifest already has this release's tag, `source: "github"` leaves the entry as it is written.

### From the Claude Code plugin

The plugin runs from a per-version folder that Claude Code removes some days after a plugin update (see [Claude Code plugin](#claude-code-plugin)). A `file:` path into that folder would break then. So when the server runs from the plugin cache and the project has no install to keep, `unity_install_package` without `source` writes this release's git URL and says so in `notes`.

An explicit `source: "local"` still writes the `file:` path into the plugin folder, with a warning. Run `unity_install_package` with `source: "local"` again after each plugin update in that case. MCP entries the installer writes for other hosts also start the server from that folder, and get the same warning. Run the install again with the same `hosts` after a plugin update: an entry that starts the server from another version folder of the plugin counts as this server's, so the install repoints it at the new version in place, also in a machine-wide file. Until then `unity_doctor` warns about it (check suffix `:plugin-cache`). Or point those hosts at a clone.

### Which hosts are configured

- `auto` uses the host connected to the server (from the client name it reports), then host markers in the folder that receives the project-level config (see below), then markers in the home folder, and falls back to VS Code.
- `all` means every project-level host.
- Machine-wide hosts (`windsurf`, `cline`, `claude-desktop`, `copilot-cli`) are written only when named.
- Aliases such as `vscode-insiders`, `claude-code` and `devin` are accepted. An unknown host id is an error.

### Where config is written

Project-level config goes to the git repository root that contains the Unity project, because that is the folder the editor opens. Without a repository it goes to the Unity project folder. `hostRoot` overrides both.

The entry the installer writes is `node <server folder>/bin/launch.cjs` with `UNITY_PROJECT_PATH` set to the project, using forward slashes. Other entries in the file, and other keys of an existing `unity-mcp` entry such as your own `env` values, are kept.

| Case | Behavior |
|---|---|
| Project-level file | The entry is always named `unity-mcp` |
| Existing `unity-mcp` entry that points at a different install | Left alone with a warning unless `force: true` |
| Claude Code with the unity-mcp plugin enabled | The `.mcp.json` entry and the skill copy are skipped unless `allowDuplicate: true` |
| JSON config with `//` comments | The file is re-serialized, which drops comments. The original is saved as `<file>.unity-mcp.bak`, or under a timestamped name (`<file>.unity-mcp.<timestamp>.bak`) when a `.unity-mcp.bak` with different content already exists, and the result carries a warning |
| Codex `.codex/config.toml` | Edited in place; comments and other tables are kept. A file that cannot be parsed, or an entry written as an inline table, is left alone with a warning |

### Machine-wide configs and backups

Windsurf, Cline, Claude Desktop and Copilot CLI keep one config file per user.

- The file is written only when the host is named in `hosts`.
- Before its first change the file is copied to `<file>.unity-mcp.bak`. That backup is made once; later installs leave it alone.
- Files are replaced atomically (write, then rename).
- The entry pins `UNITY_PROJECT_PATH`. If `unity-mcp` is free or already pinned to this project it is reused; if it serves another project, the new entry is named `unity-mcp-<folder>`. Claude Desktop always gets a per-project name. An entry that serves another project is left as it is.

### Embedded packages

A project can embed the package as a folder under `Packages/`. Without `updateEmbedded`, an outdated embedded copy is only reported as a warning. With it:

- The copy is made to match the version bundled with the server. New and changed files are written and get the time of the install, files the new version dropped are deleted, and files whose bytes already match are left as they are, with their file times. The editor then recompiles only the assemblies whose files changed, and those that depend on them. `embeddedPackage.files` counts the files written, removed and left unchanged, and names the first 20 written and removed. With `dryRun: true` it counts what an update would change.
- A newer embedded copy is not downgraded unless `force: true`.
- A copy that already matches is left alone: nothing is written and nothing is backed up.
- A copy that is tracked and clean in git is updated in place. Otherwise (local edits, untracked files, no repository) the old copy is first saved to `.unity-mcp-backups` in the project folder.
- A `Packages/` entry that is a link (symlink or junction) to another folder is left alone with a warning; update that checkout instead. A link inside the copy is left as it is and reported.

To preview an embedded update, set `updateEmbedded: true` and `dryRun: true`. The `lineEndingOnly` count shows how many planned writes change only LF or CRLF line endings in UTF-8 files. `lineEndingOnlyPaths` lists up to 20 examples. If no files match, both fields are omitted. Applying the update rewrites those files to match the shipped bytes.

Releases have LF line endings on every platform, so a copy can be compared with its release byte for byte. In a clone of the unity-mcp repository, extract the release's package and compare:

```bash
mkdir release && git archive v<version> unity-plugin | tar -x -C release
diff -r release/unity-plugin <project>/Packages/com.mcp.unity-mcp
```

`git archive` writes the tag's files with LF for every release whose `.gitattributes` sets `eol=lf`. For an earlier release, git on Windows writes CRLF: add `-c core.autocrlf=false -c core.eol=lf` before `archive`. The version names the tag; `unity_get_status` `serverProcess.sourceHash` fingerprints the server's own code, see [Updating](#updating).

## Manual MCP config per host

`unity_install_package` writes these files for you. Use this section when you configure a host by hand.

| Host (`hosts` id) | Scope | MCP config file | Server list key | Agent skill | Notes |
|---|---|---|---|---|---|
| VS Code + Copilot (`vscode`) | project | `.vscode/mcp.json` | `servers` | `.github/skills/unity-mcp/` and `.github/agents/UnityWorker.agent.md` | Entry carries `"type": "stdio"` |
| Cursor (`cursor`) | project | `.cursor/mcp.json` | `mcpServers` | `.cursor/rules/unity-mcp.mdc` (`alwaysApply: false`), references in `.cursor/unity-mcp/references` | Absolute paths |
| Claude Code (`claude`) | project | `.mcp.json`, or the plugin | `mcpServers` | `.claude/skills/unity-mcp/`, or the plugin | Entry carries `"type": "stdio"`. Claude Code asks for approval the first time it loads a project `.mcp.json` |
| Kiro (`kiro`) | project | `.kiro/settings/mcp.json` | `mcpServers` | `.kiro/steering/unity-mcp.md` (`inclusion: manual`, pull it in with `#unity-mcp`), references in `.kiro/unity-mcp/references` | Absolute paths |
| OpenAI Codex (`codex`) | project, trusted | `.codex/config.toml` | TOML table `mcp_servers` | `.agents/skills/unity-mcp/` | Codex reads the project file only in a trusted project and gives MCP servers a minimal environment, so `UNITY_PROJECT_PATH` goes into the entry's `env` table |
| Gemini CLI (`gemini`) | project | `.gemini/settings.json` | `mcpServers` | `.agents/skills/unity-mcp/` | Subject to Gemini's Trusted Folders |
| Google Antigravity (`antigravity`) | project | `.agents/mcp_config.json` | `mcpServers` | `.agents/skills/unity-mcp/` | |
| Zed (`zed`) | project, trusted | `.zed/settings.json` | `context_servers` | `.agents/skills/unity-mcp/` | Zed starts project servers only after you trust the folder |
| Windsurf / Devin Desktop (`windsurf`) | machine-wide | `%APPDATA%\devin\mcp_config.json` (Windows) or `$XDG_CONFIG_HOME/devin/mcp_config.json` (macOS and Linux, by default `~/.config/devin/`). The legacy `~/.codeium/windsurf/mcp_config.json` is used only when it is the sole one on disk | `mcpServers` | `.agents/skills/unity-mcp/` | Windsurf caps the number of MCP tools at 100 |
| Cline (`cline`) | machine-wide | `~/.cline/data/settings/cline_mcp_settings.json` (overridden by `CLINE_MCP_SETTINGS_PATH`, `CLINE_DATA_DIR` or `CLINE_DIR`) | `mcpServers` | `.agents/skills/unity-mcp/` | |
| Claude Desktop (`claude-desktop`) | machine-wide | `claude_desktop_config.json` in `%APPDATA%\Claude\` (Windows; for the Microsoft Store app `%LOCALAPPDATA%\Packages\Claude_*\LocalCache\Roaming\Claude\`), `~/Library/Application Support/Claude/` (macOS) or `$XDG_CONFIG_HOME/Claude/` (Linux) | `mcpServers` | None on disk; upload the skill in the app | Starts servers without a useful working directory, so the entry must pin `UNITY_PROJECT_PATH`. Restart the app after a change |
| GitHub Copilot CLI (`copilot-cli`) | machine-wide | `$COPILOT_HOME/mcp-config.json`, by default `~/.copilot/mcp-config.json` | `mcpServers` | `.github/skills/unity-mcp/` and `.github/agents/UnityWorker.agent.md` | Entry carries `"type": "local"` and `"tools": ["*"]` |

Use forward slashes in paths, on Windows too. `UNITY_PROJECT_PATH` is optional when the host starts the server inside the Unity project folder, and required when the config sits elsewhere or several editors are open.

### VS Code

`.vscode/mcp.json`:

```json
{
  "servers": {
    "unity-mcp": {
      "type": "stdio",
      "command": "node",
      "args": ["/absolute/path/to/unity-mcp/bin/launch.cjs"],
      "env": { "UNITY_PROJECT_PATH": "C:/Projects/SpaceGame" }
    }
  }
}
```

VS Code substitutes `${userHome}` in `cwd` but not inside `args`. For a home-relative path, set `"cwd": "${userHome}/unity-mcp"` and `"args": ["bin/launch.cjs"]`.

### Cursor

`.cursor/mcp.json`:

```json
{
  "mcpServers": {
    "unity-mcp": {
      "command": "node",
      "args": ["/absolute/path/to/unity-mcp/bin/launch.cjs"],
      "env": { "UNITY_PROJECT_PATH": "C:/Projects/SpaceGame" }
    }
  }
}
```

Kiro, Gemini CLI, Antigravity, Windsurf, Cline and Claude Desktop use the same shape in their own file. Zed uses it under `context_servers`.

### Claude Code

`.mcp.json` at the root of the folder Claude Code is started in:

```json
{
  "mcpServers": {
    "unity-mcp": {
      "type": "stdio",
      "command": "node",
      "args": ["/absolute/path/to/unity-mcp/bin/launch.cjs"],
      "env": { "UNITY_PROJECT_PATH": "C:/Projects/SpaceGame" }
    }
  }
}
```

### Codex

`.codex/config.toml` in a trusted project:

```toml
[mcp_servers.unity-mcp]
command = "node"
args = ["/absolute/path/to/unity-mcp/bin/launch.cjs"]

[mcp_servers.unity-mcp.env]
UNITY_PROJECT_PATH = "C:/Projects/SpaceGame"
```

Or register it from the command line and check the result:

```bash
codex mcp add unity-mcp -- node "/absolute/path/to/unity-mcp/bin/launch.cjs"
codex mcp get unity-mcp --json
```

Restart the Codex session afterwards so it loads the tools. A Claude Code plugin does not register the server with Codex.

## Shared HTTP endpoint

stdio is the default: each MCP client starts its own server process, and each process holds one connection to the editor. To let several clients share one server and one editor connection, run the server over Streamable HTTP:

```bash
node /absolute/path/to/unity-mcp/bin/launch.cjs --http
```

It serves `http://127.0.0.1:8765/mcp`. Choose another port with `--http 9000` or `UNITY_MCP_HTTP_PORT`; `UNITY_MCP_HTTP=1` enables HTTP without the flag. Each client gets its own session with its own tool profile, workspace roots and client identity.

| Rule | Detail |
|---|---|
| Bind address | `127.0.0.1` by default. Binding another interface with `UNITY_MCP_HTTP_HOST` is refused unless `UNITY_MCP_HTTP_TOKEN` is set |
| Token | At least 16 characters. Clients send `Authorization: Bearer <token>`. With a token set, every request needs it, `/health` included; only CORS preflight (`OPTIONS`) requests are answered without it |
| Host header | Must name the server. Loopback names are accepted by default; `UNITY_MCP_HTTP_ALLOWED_HOSTS` adds names |
| Origin header | A request with an `Origin` header is rejected unless the origin is listed in `UNITY_MCP_HTTP_ALLOWED_ORIGINS` or the request carries the token. A loopback origin is not accepted by itself |
| `GET /health` | Reports the Unity connection and the sessions. The project path is included only when a token is configured |
| Limits | 16 sessions, 4 MiB request bodies, 30 minutes idle timeout by default. See [configuration.md](configuration.md#shared-http-endpoint) |

Invalid HTTP settings end the server with exit code 2.

Client entries for the HTTP endpoint. At startup the server prints the entries for Claude Code, VS Code, Cursor, Windsurf and Codex on stderr. The other rows follow each host's own configuration format; check them against that host's documentation:

| Host | HTTP entry |
|---|---|
| Claude Code (`.mcp.json`) | `"unity-mcp": {"type": "http", "url": "http://127.0.0.1:8765/mcp"}`, or `claude mcp add --transport http unity-mcp http://127.0.0.1:8765/mcp` |
| VS Code (`.vscode/mcp.json`, under `servers`) | `"unity-mcp": {"type": "http", "url": "http://127.0.0.1:8765/mcp"}` |
| Cursor, Kiro, Zed | `"unity-mcp": {"url": "http://127.0.0.1:8765/mcp"}` (Zed: under `context_servers`) |
| Codex (`.codex/config.toml`) | `[mcp_servers.unity-mcp]` with `url = "http://127.0.0.1:8765/mcp"`. With a token: `bearer_token_env_var = "UNITY_MCP_HTTP_TOKEN"` |
| Gemini CLI (`.gemini/settings.json`) | `"unity-mcp": {"httpUrl": "http://127.0.0.1:8765/mcp"}` (`url` would mean SSE) |
| Antigravity, Windsurf | `"unity-mcp": {"serverUrl": "http://127.0.0.1:8765/mcp"}` |
| Cline | `"unity-mcp": {"type": "streamableHttp", "url": "http://127.0.0.1:8765/mcp"}` (a bare `url` means SSE) |
| Copilot CLI | `"unity-mcp": {"type": "http", "url": "http://127.0.0.1:8765/mcp", "tools": ["*"]}` |
| Claude Desktop | Not supported. Keep stdio |

## Several editors and project scoping

Every editor listens on its own port (52719, or the next free one of the following nine) and writes its own port file. A server process talks to one project's editor. It picks the project in this order:

| `projectScope.source` | Rule |
|---|---|
| `explicit` | `UNITY_PROJECT_PATH` in the server's environment, or `--project` on the `bin/cli.cjs` command line. The CLI reads a leading `~` in `--project` and in its own `UNITY_PROJECT_PATH` as the home folder; the server takes `UNITY_PROJECT_PATH` as written |
| `cwd` | The server's working directory is a Unity project or lies inside one (a folder with `Assets/` and `ProjectSettings/`) |
| `workspace-root` | The host's workspace roots are, or lie inside, exactly one Unity project |
| `first-editor` | Otherwise the first editor the server connects to |

Once bound, a server does not move to another project's editor while its own editor reloads. An `explicit`, `cwd` or `workspace-root` binding also stays when that editor exits or restarts. A `first-editor` binding is released when its editor's process exits; the server then adopts the next editor that connects, which can belong to another project.

- `unity_get_status` reports the binding under `projectScope`.
- Every answer from a Unity tool names the editor it went to: `routedTo {project, port, pid}`.
- With several editors running and none matching the scope, calls fail with `AMBIGUOUS_EDITOR`. The error lists `candidates` with `project`, `port`, `pid` and `state`. Set `UNITY_PROJECT_PATH` for that workspace, or open the session in the project folder.
- If the folder of a `cwd`, `workspace-root` or `first-editor` binding disappears or stops being a Unity project (a deleted test project) and neither the working directory nor a workspace root names another project, calls fail with `PROJECT_SCOPE_RELEASED` and nothing is sent. This lasts until the working directory or a workspace root names a Unity project again, or the server is restarted with `UNITY_PROJECT_PATH`. An `explicit` binding is never released.

From a terminal:

```bash
node /absolute/path/to/unity-mcp/bin/cli.cjs editors
node /absolute/path/to/unity-mcp/bin/cli.cjs --project C:/Projects/SpaceGame call unity_get_status
```

## Connection limit

Each editor accepts 8 bridge connections at a time by default. Every stdio server process uses one, as does the out-of-band CLI while it runs. A connection beyond the limit is refused with `EDITOR_CLIENT_LIMIT`.

The limit is an integer from 1 to 64, resolved in this order when the package starts (at editor startup and after each domain reload):

| Source | How |
|---|---|
| Launch argument | `-unityMcpMaxClients 12` on the Unity command line, or `maxClients` on `unity_open_project` |
| Environment | `UNITY_MCP_MAX_CLIENTS` in the editor's environment |
| Project file | `ProjectSettings/UnityMCP.json` with `{ "maxClients": 12 }`, shared with everyone who works on the project |
| Default | 8 |

An invalid value is ignored with a warning in the Unity Console. `unity_get_status` reports the effective limit and its source under `clientCapacity`.

To use fewer connections, share one server through the [HTTP endpoint](#shared-http-endpoint).

## Claude Code UI mod

`unity-mcp-ui` is an optional Claude Code mod in the `claude-ui` folder. It shows the editor's state in the Claude Code interface and makes no tool calls: it reads the editors' port files and the bound project's detached-job files (`Temp/UnityMCP/job-*.json`). It needs a Claude Code version that supports mods; the version CI validates the mod with is pinned as `CLAUDE_CODE_VERSION` in `.github/workflows/ci.yml`.

Install it in one of two ways.

Marketplace:

```
/plugin install unity-mcp-ui@unity-mcp
```

From a clone, in the server folder (`npm.cmd` in Windows PowerShell):

```bash
npm run setup:claude-ui
```

The setup script adds the `claude-ui` folder to `CLAUDE_CODE_PLUGIN_DIRS` in the `env` block of `~/.claude/settings.json` (`$CLAUDE_CONFIG_DIR/settings.json` when that variable is set). Folders already listed stay. The file is replaced atomically, and the first install keeps the original as `settings.json.unity-mcp-ui.bak`.

| Command | Effect |
|---|---|
| `npm run setup:claude-ui` | Add the entry. A second run changes nothing |
| `npm run setup:claude-ui -- --dry-run` | Print the result without writing |
| `npm run setup:claude-ui -- --uninstall` | Remove this entry only |

Start a new Claude Code session afterwards. Do not list the server folder itself in `CLAUDE_CODE_PLUGIN_DIRS`: its plugin manifest would start a second unity-mcp server.

The mod is active only when the working directory is inside a Unity project, or the project `.mcp.json` has a server whose name starts with `unity-mcp`. It then provides:

- A row above the prompt while the editor is not idle, for example `Unity · SpaceGame · compiling 14s`. In VS Code it shows as the plugin's status line.
- A pane (`/unity-pane`) with every running editor, which one the session follows and why, detached jobs and recent state changes.
- Toasts for a dialog only the user can answer, compilation starting to fail, the editor exiting and a detached job ending.
- One editor-state line for Claude beside each prompt you type.
- A confirmation before Edit or Write touches Unity-serialized YAML in a project whose editor is open.

## Updating

| Install | Update |
|---|---|
| MCPB desktop bundle | Import the updated `.mcpb` in your client's extension settings and check **Unity project directory** |
| Unity package from OpenUPM | Choose the matching version in Package Manager, or run `npx openupm-cli add com.mcp.unity-mcp@<version>` from the project root, replacing `<version>` with the server version |
| Claude Code plugin | `claude plugin update unity-mcp@unity-mcp` in a shell, or open the plugin on the Installed tab of `/plugin` and select "Update now" |
| Clone | `git pull`. The launcher installs dependencies only when they are missing, so run `npm install --include=dev` in the server folder when a new version changes them |
| Unity package, `source: "local"`, from a clone | Nothing to do: the project references the clone's `unity-plugin` folder, and the editor imports the new files |
| Unity package from the Claude Code plugin | Without `source`, the installer wrote this release's git URL: update it as in the next row. An explicit `source: "local"` points into one plugin version's folder, which Claude Code removes after an update: run `unity_install_package` with `source: "local"` again after each plugin update |
| Unity package, `source: "github"` | Unity does not update a git URL package by itself: it keeps the commit locked in `Packages/packages-lock.json`. For a pinned URL, run `unity_install_package` with `source: "github"` after updating the server, or change the `#v<version>` tag in `Packages/manifest.json`. For an unpinned URL, select the package in the Package Manager and click **Update** (Unity 6), or enter the git URL again |
| Unity package embedded under `Packages/` | `unity_install_package` with `updateEmbedded: true` |

After a server update, restart the MCP client so it starts the new server. Until then, the running server answers with the code it loaded at its start, while the versions it reads from disk already name the update: `unity_get_status` `serverProcess.restartNeeded: true` (its `status` says so too) and the `unity_doctor` check `server-process` say when that is the case, also for a Claude Code session that still runs a plugin version an update replaced. `serverProcess.sourceHash` fingerprints the code the server runs. The CLI loads the files on disk at every call. `unity_doctor` warns when an embedded package is older than the one the server bundles (check `package-installed`), and when the connected editor runs another package version than the server bundles (check `plugin-version`). A development player has the bridge compiled in, so rebuild it after updating the package.

## Uninstalling

| What | How |
|---|---|
| MCPB desktop bundle | Remove Unity MCP from the client's extension settings |
| Claude Code plugin | `/plugin uninstall unity-mcp@unity-mcp` |
| UI mod | `/plugin uninstall unity-mcp-ui@unity-mcp`, or `npm run setup:claude-ui -- --uninstall` |
| MCP config | Remove the `unity-mcp` entry from the host's config file. For machine-wide files the original is still next to the file as `<file>.unity-mcp.bak` |
| Unity package | Remove `com.mcp.unity-mcp` in Package Manager or from `Packages/manifest.json`. For OpenUPM, remove its package scope if unused and keep any scopes needed by other packages |
| Agent skill | Delete the skill folder or file listed for your host in the table above |
| Clone | Delete the folder |
