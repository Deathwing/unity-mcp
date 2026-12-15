# Security policy

## Reporting a vulnerability

Report security problems privately through GitHub's private vulnerability reporting:

1. Open the [Security tab](https://github.com/Deathwing/unity-mcp/security) of this repository.
2. Choose **Report a vulnerability**.

Do not open a public issue, discussion or pull request for a security problem.

Please include:

- the version of the unity-mcp server and of the Unity package (they share one version number, so they normally match),
- the operating system and the Unity version,
- how the server runs (stdio or the HTTP endpoint) and the relevant environment variables,
- steps to reproduce, or a proof of concept,
- what an attacker gains.

The report is handled in the advisory thread it creates. A fix is published as a new release.

## Supported versions

Security fixes are made for the latest release only. The Node.js server (`package.json`), the Unity package (`unity-plugin/package.json`) and the `unity-mcp-ui` mod share one version number. Update the server and the Unity package together, and rebuild development players after a fix to the player bridge.

## Security model

unity-mcp lets an MCP client drive a Unity Editor on the same machine. Its tools read and change the project, and some of them run code. Access to any endpoint described below is therefore equivalent to running code as the user account that runs Unity. unity-mcp is not a sandbox. What it does is restrict who can reach those endpoints.

```
MCP client --stdio--> Node.js server --TCP 127.0.0.1--> Unity Editor (package, Editor assembly)
MCP client --HTTP (optional)--> Node.js server
Node.js server --TCP 127.0.0.1--> development build (package, Runtime assembly)
```

### Editor listener

Source: `unity-plugin/Editor/MCPServer.cs`.

- The Editor package listens with a `TcpListener` bound to `IPAddress.Loopback` (127.0.0.1). There is no setting that binds it to another interface. The first port tried is 52719 (`UNITY_MCP_PORT` changes it), then the next nine. `SO_REUSEADDR` is deliberately not set.
- A session token (a random GUID, 32 hex digits) is generated once per Editor session and kept in Unity's `SessionState`, so it stays the same across domain reloads. Packages that wrote the port file with default permissions kept the token under another key, so updating to this package inside a running Editor starts a new token.
- The Editor writes the port and the token to a port file, `unity-mcp.<hash>.port`, in the directory returned by `Path.GetTempPath()`. `<hash>` is the first 8 hex digits of the MD5 of the project path. The file also holds the Editor's process id, the project path and the Editor state. It is rewritten every 10 seconds and deleted when the listener stops and when the Editor quits.
- The package keeps other accounts from reading the port file. On macOS and Linux the file has mode 0600. On Windows it gets a protected access list: the entries the temp folder passes on to new files, except those for broad groups (Everyone, Authenticated Users, Users, Guests, Interactive, Domain Users and similar), plus full access for the current user. Accounts that were given the temp folder on purpose, such as SYSTEM, Administrators and the sandbox accounts of Codex (`CodexSandboxUsers`), can still read it. The package computes those entries from the temp folder's security descriptor, read through a handle to the folder, the way Windows does for a new file; no file exists in between that anyone could change. The port file grants the current user alone when:
  - the folder's owner is not the user, SYSTEM, Administrators or TrustedInstaller;
  - a broad group may change the permissions of the folder or of new files in it;
  - a broad group may delete, and so rename, the folder: DELETE on the folder, or delete-child on the parent of the folder the file lands in, after links. A shared `C:\Temp` that Authenticated Users may modify is such a folder;
  - a junction, symbolic link or mount point on the way to the folder was made by another account, or a broad group may change or delete it (write its data or attributes, which repoints it, delete it, or change its permissions). The package follows every link to its target, hop by hop, both through the path as written and through the folder's resolved path, so a link reached through another link counts too;
  - a drive letter on the way is mapped to a folder (`subst`, or a raw device path into a folder), whose own path the package cannot check, or its mapping cannot be read;
  - the folder resolves to a network share;
  - a link on the way cannot be followed (another kind of link, a target that is not a local drive or volume path, or more than 63 links), or a folder or link on the way, the folder itself or its parent cannot be read;
  - or an inherited entry is not marked inherited.

  These checks run just before the file is created. They do not cover an account that may rename the parent of the resolved folder or any folder above it, or one that replaces a folder on the path between the check and the moment the file is created. The restriction is in place before the file holds any content. Each rewrite goes to a new file that is renamed over the old one, so readers never see a partial file. If another account has planted a file under that name in a shared `/tmp`, the rename fails and the token is not written to it.
- The first line of every connection must be a JSON `hello` message that carries the token. A connection whose first message is of another type or has a missing or wrong token is closed, and so is one that has not completed the handshake within 5 seconds. Tool calls are processed only after a successful handshake. The token is compared with plain string equality.
- A first line longer than 4 KiB is refused without being parsed. The JSON parser refuses objects and arrays nested deeper than 128 levels, before and after the handshake, so a short line of brackets cannot overflow the Editor's stack.
- A rejected handshake is logged to the Unity console. For a wrong token the log line contains a fingerprint of the supplied token and of the expected one: the first 8 hex digits of its SHA-256. It contains no characters of either token.
- Limits: 8 simultaneous clients by default (1 to 64, see `UNITY_MCP_MAX_CLIENTS`), 4 MiB per request line, 32 requests in progress.
- The listener does not start in secondary Editor processes such as asset import workers, when `UNITY_MCP_DISABLE` is `1`, `true` or `yes` in the Editor's environment, or in a headless test run (`-batchmode -runTests`) unless `UNITY_MCP_PORT` is set.
- The connection is plain TCP without encryption.

The token keeps out local processes that cannot read the port file. Other users' accounts cannot read it, even where they share the temp directory: `/tmp` on Linux, or on Windows a shared or redirected `TEMP` within the limits of the checks described above. A process running as the same user can read it and is trusted. On Windows, so is an account the temp folder grants access to by name, such as a sandbox account: a sandboxed shell that can read the port file can drive the Editor, and through `run_command` run code as the user who runs Unity. Port files written by earlier package versions have default permissions; on Linux those are readable by every local account.

### Node.js server

Source: `src/server.ts`, `src/unity-bridge.ts`, `src/cli.ts`.

- With stdio, the default transport, the server accepts no network connections. It talks to its MCP client over stdin and stdout and connects to the Editor on 127.0.0.1. The launcher's self-check (`bin/launch.cjs --preflight`, which also runs when a failed start names no specific cause) listens on a loopback port for a moment and connects to it, to test that loopback connections work.
- The server and the CLI (`bin/cli.cjs`) find the Editor through the port file in the temp directory (`os.tmpdir()`), read the token from it and send the `hello` message. On macOS and Linux they skip, unread, a port file that another account owns or that is not a regular file. They check the owner before opening the file and again on the open file, and do not follow links.
- The server finds development players through their discovery files in the same temp directory. It skips a player discovery file that is not a regular file and, on macOS and Linux, one that another account owns.
- The optional Claude Code UI mod (`claude-ui/`) reads the same port files to show the Editor state. It deletes the token from the parsed data immediately and does not pass it on.

### HTTP endpoint

Source: `src/http-server.ts`. The endpoint is off by default; `--http` or `UNITY_MCP_HTTP=1` turns it on.

- It binds 127.0.0.1, port 8765, unless `UNITY_MCP_HTTP_HOST` and `UNITY_MCP_HTTP_PORT` say otherwise.
- A bind address that is not loopback is refused at startup unless `UNITY_MCP_HTTP_TOKEN` is set. The token must be at least 16 characters long. After the socket is listening, its actual address is checked again: a non-loopback address without a token stops the server.
- With a token set, every request, `/health` included, needs `Authorization: Bearer <token>`. The comparison is constant-time. Only CORS preflight requests (`OPTIONS`) are answered without it.
- Without a token, which is possible only on loopback, there is no authentication: every local process can open a session. The protection is the loopback bind plus the two header checks below.
- **Host check.** The `Host` header must name this server and its port: `localhost`, `127.0.0.1`, `::1`, the bind address, or a name listed in `UNITY_MCP_HTTP_ALLOWED_HOSTS`. For a wildcard bind the machine's host name and interface addresses are accepted too. The DNS-rebinding protection of the MCP SDK transport is enabled as a second layer.
- **Origin check.** A request without an `Origin` header is accepted; MCP clients send none. A request with an `Origin` header is refused unless that origin is listed, as an exact match, in `UNITY_MCP_HTTP_ALLOWED_ORIGINS`. A loopback origin is not trusted by itself, because any page served by a local development server has one. With a token set, any `http` or `https` origin passes this check, and the bearer token is still required.
- `/health` reports the server name and version, whether Unity is connected, and the session count. It includes the project path only when a token is configured.
- Limits: 4 MiB per request body (`UNITY_MCP_HTTP_MAX_BODY_BYTES`), 16 sessions (`UNITY_MCP_HTTP_MAX_SESSIONS`), sessions idle for 30 minutes are closed (`UNITY_MCP_HTTP_IDLE_TIMEOUT_MS`), and at the session limit a session that was never used for 60 seconds after its `initialize` is dropped for a new client.
- The endpoint speaks plain HTTP. If you bind it to a network interface, the bearer token and all traffic are unencrypted unless you put TLS in front of it.

### Development player bridge

Source: `unity-plugin/Runtime/PlayerBridge.cs`, `unity-plugin/Runtime/UnityMCP.Runtime.asmdef`.

- The Runtime assembly has the define constraint `UNITY_EDITOR || DEBUG || UNITY_INCLUDE_INSTRUMENTATION || UNITY_ENABLE_CHECKS`. It compiles in the Editor and in development builds and is left out of release builds.
- In a player the bridge starts automatically only when `Debug.isDebugBuild` is true. A manual `PlayerBridge.Start()` call does nothing in a player that is not a development build.
- It listens on 127.0.0.1 only: port 52730 first, then the next 19, then any free port.
- Every start generates a new random token. The player writes the port and the token to a discovery file, `unity-mcp-player.<productHash>.<pid>.port`, in the temp directory, and mirrors it to `unity-mcp-player.<productHash>.port`. It deletes these files on exit when they still hold its own token.
- On macOS and Linux the player creates the discovery files owner-only (mode 0600), so other accounts cannot read the token, even in a shared `/tmp`. Where owner-only creation is unavailable, the player logs a warning and writes the files with default permissions, as earlier packages did. On Windows the files get the permissions the temp folder passes on to new files. Unlike the Editor's port file, broad groups are not removed, so with a shared or redirected `TEMP` (such as a `C:\Temp` that Users may read) other accounts can read the token. The player reads discovery files (its stale-file cleanup, its heartbeat and its cleanup at exit) only up to 64 KB, and on macOS and Linux, where libc can be bound (the same condition as owner-only creation), without blocking and without following links, so an entry another account creates under a discovery file's name in a shared `/tmp` cannot stall it.
- The first message of a connection must be `hello` with the token; otherwise the connection is closed, and so is one that has not completed the handshake within 5 seconds. Before the handshake a line longer than 4 KiB closes the connection; after it, the limit is 4 MiB. The JSON parser refuses objects and arrays nested deeper than 128 levels, so a short line of brackets cannot overflow the player's stack.
- The bridge offers built-in commands (player information, logs, UI queries and input, screen capture, profiler pairing) and the static methods that project code marks with `[MCPPlayerCommand]`. It has no command that compiles or evaluates code. What a project command does is up to the project.

A development build keeps this listener wherever it runs. Give development builds only to people and machines you trust with it.

### Tools that run code by design

These tools exist to run code or arbitrary Editor functions. That is their documented purpose:

- `unity_run_command` compiles C# and executes it inside the Editor.
- `unity_invoke_member` calls any method or assigns any member through reflection, non-public members included.
- `unity_execute_menu_item`, and the `execute_menu_item` action of `unity_manage_editor`, run any Editor menu item, including items defined by project code.

Other tools have comparable reach. `unity_manage_script`, `unity_edit_script` and `unity_apply_text_edits` write C# files that Unity then compiles and loads, `unity_manage_packages` adds and removes packages, `unity_open_project` starts a Unity Editor and `unity_cli` runs the Unity CLI.

Whoever can call tools can therefore run code as the user that runs Unity. Which calls an agent makes is decided by the MCP client and its permission prompts, not by unity-mcp. Text that an agent reads through the tools (console logs, asset and object names, file contents) is data from the project; whether the agent follows instructions found in it is a matter of the client and the model.

### Restricting tools

`UNITY_MCP_DISABLED_TOOLS` in the server's environment is a comma-separated list of tool names, with or without the `unity_` prefix. A listed tool is removed from the tool list, refused with `TOOL_DISABLED` when it is called directly or through `unity_call`, and rejected as an operation inside `unity_batch`. The CLI honours the variable as well.

- To remove direct code execution, list `run_command`, `invoke_member` and `execute_menu_item`. The denylist works on whole tools, so the `execute_menu_item` action of `manage_editor` stays available unless `manage_editor` is listed too.
- `UNITY_MCP_DISABLED_TOOLS` is enforced by the Node.js server and the CLI. The Editor listener applies the variable only to the operations of a batch. A process that connects to the listener directly with the token is not bound by it.
- `disabledTools` in the project's `ProjectSettings/UnityMCP.json` is enforced by the Editor itself, for every client: a direct call or a batch operation is refused with `TOOL_DISABLED`, and the tool is left out of the tool list the Editor reports. An edit to the file applies to the next call. If the file cannot be read, the Editor keeps the last list it read in this Editor session, across domain reloads too. With none read yet, a file that mentions `disabledTools` makes the Editor refuse every tool call until it is fixed.
- `disabledTools` covers the tools the Unity package runs. Tools the server runs itself, such as `unity_cli`, `unity_open_project`, `unity_install_package`, `unity_pipeline` and `pipeline:*` commands, or `unity_player_command`, can only be blocked with `UNITY_MCP_DISABLED_TOOLS`.
- Neither list is a sandbox. While `run_command`, `invoke_member`, `execute_menu_item` or the script-writing tools remain allowed, a client with the token can still run code.

The following are not security controls:

- Tool profiles (`UNITY_MCP_PROFILE`, `unity_manage_tools`) only choose which tools a client's list advertises. Hidden tools stay callable.
- The `confirm` and `dryRun` parameters of destructive actions guard against accidents. The caller supplies them.
- The authoring root (`UNITY_MCP_AUTHORING_ROOT`) confines the paths of authoring tools. It does not confine `run_command`.

## Network access

unity-mcp has no telemetry. It sends no usage data, analytics or crash reports anywhere. The tables list every connection the server, the CLI and the Unity package make, and what starts each one.

On this machine:

| Connection | Started by |
|---|---|
| Server and CLI to the Unity Editor's listener on 127.0.0.1 | Connecting to an editor and every Unity tool call. `UNITY_MCP_HOST` changes the address the server dials; the Editor listens on 127.0.0.1 only |
| Server and CLI to a development player's listener on 127.0.0.1 | `unity_list_players`, `unity_player_command`, `unity_player_journey` and `unity_profile_player` |
| Server to the command server of `com.unity.pipeline` on 127.0.0.1, ports 7800 to 7849 | `unity_pipeline` and `pipeline:*` commands, in a project that has that package |
| The launcher to a loopback port it opens itself | The self-check `bin/launch.cjs --preflight`, which also runs when a failed start names no cause |
| The Editor's Profiler to a development player on the same machine, over Unity's own player connection | `unity_profile_player` |

The Editor listener and the player bridge accept connections on 127.0.0.1 only. The optional HTTP endpoint binds 127.0.0.1 unless it is configured otherwise, as described above.

Beyond this machine:

| Destination | Started by |
|---|---|
| `docs.unity3d.com`, and pages it redirects to | `unity_docs`, which fetches a page of Unity's scripting reference |
| `assetstore.unity.com` and the Asset Store's search service, `unitytechnologiesproductionmkahteav.org.coveo.com` | `unity_manage_asset_store` with `search_store`, and the price and rating that `details` adds. The Editor gets an anonymous search token from the Asset Store website and sends the search to the search service the website uses. No account, cookie or credential is sent |
| Unity's Asset Store services, through the Package Manager's own Asset Store client and the Editor's signed-in session | `unity_manage_asset_store` with `search_owned`, `details` and `download`. unity-mcp never reads or returns the session's token |
| The package registries in the project's manifest (the Unity registry by default), through Unity's Package Manager | `unity_manage_packages` with `add`, `remove` and `search`. `list` and `info` read the Package Manager's offline data |
| GitHub, through Unity's Package Manager and Git | A git URL in `Packages/manifest.json`, which Unity fetches when it resolves packages. `unity_install_package` writes one with `source: "github"`, and by default when the server runs as a Claude Code plugin |
| The npm registry that npm is configured for (`registry.npmjs.org` by default) | The launcher, `bin/launch.cjs`, which runs `npm install` when the server's dependencies are missing, normally on the first start only |
| Whatever Unity's own programs contact | `unity_cli` runs the official Unity CLI, and `unity_open_project` starts the Unity Editor, which signs in through Unity Hub when Hub is running. Editor downloads, sign-in and licensing are up to those programs |

unity-mcp makes no other connections. Code that a tool runs by design, such as the C# given to `unity_run_command`, can open whatever connections that code asks for.

## What counts as a vulnerability

- A remote host reaching the Editor listener, the player bridge, or the HTTP endpoint in its default configuration.
- Calling tools without the session token, or without the bearer token when one is configured.
- A bypass of the HTTP Host or Origin check that lets a web page send requests to the endpoint.
- The HTTP endpoint serving on a non-loopback address without a token.
- The player bridge being compiled into, or starting in, a build that is not a development build.
- A session token or bearer token ending up somewhere it is not described above, for example in full in a log, in a tool answer, or in text handed to the model.
- A tool listed in `UNITY_MCP_DISABLED_TOOLS` that can still be called through the server or the CLI.
- A tool listed in `disabledTools` that still reaches its handler in the Editor, through any client.
- Another account reading the port file, apart from the Windows case described under "What does not count".
- Another account reading a development player's discovery file on macOS or Linux when the player did not warn that it could not create the file owner-only.
- A tool that acts outside what it documents, for example a tool annotated as read-only that changes the project, or an authoring tool that writes outside the authoring root.
- Input sent before authentication (before the `hello` handshake, or without a valid bearer token) that crashes or hangs the Editor, a development player or the server.

## What does not count

- A tool doing what it is documented to do. `unity_run_command` executing the code it is given, `unity_invoke_member` calling a private method and a script tool overwriting a file after `confirm:true` are the product working as designed.
- Anything done by a process that already runs as the same user and can read the port file. That process is inside the trust boundary.
- An agent that was persuaded by content it read to call tools in a harmful way. Report this to the MCP client or model vendor. If a tool answer makes it hard to tell data from instructions, a regular issue is welcome.
- Results of a configuration this document warns about: an HTTP endpoint exposed to a network with a weak or shared token or without TLS, a development build given to untrusted users, or a Windows temp folder that grants another account access by name (that account can read the port file) or that other accounts may read (they can read a development player's discovery file).
- On Windows, an account that may rename the temp folder's parent or any folder above it, or that replaces a folder on the temp path between the package's checks and the creation of the port file.
- Port files and player discovery files written by earlier package versions, which had default permissions, and player discovery files written with default permissions after the player warned that it could not create them owner-only.
- Vulnerabilities in Unity, Node.js or the MCP client. Report those to their vendors. A vulnerable npm dependency of this repository is in scope when it can be reached through unity-mcp.
