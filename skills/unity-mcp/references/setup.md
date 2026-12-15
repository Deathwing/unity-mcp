# Setup — install, connect, share one editor

Read this on first use in a project (the plugin is not installed, or no
editor is connected) and when several clients share one editor.

## Setup (once per project)

1. `unity_install_package {projectPath}` — adds the editor plugin package and
   writes the connected host's MCP config (`hosts:"all"` = every project-level
   host: vscode, cursor, claude, kiro, codex, gemini, antigravity, zed;
   machine-wide windsurf, cline, claude-desktop, copilot-cli only when named);
   config lands at the repository root when the project is nested in one.
   `dryRun:true` previews; `warnings` list other Unity MCP servers (never
   removed). Claude Code alternative: `/plugin install
   unity-mcp@unity-mcp` after `/plugin marketplace add
   <owner>/<repo>` with the GitHub repository this server comes from
   (`githubPackageReference` in `unity_get_status {projectPath}` names it).
2. `unity_open_project {projectPath}` — first import takes a while (`settling`).
3. `unity_get_status` — `bridgeConnected:true`, `editorState:"ready"`. Auth is
   automatic (session token via a private temp file).

## Several clients, one editor

**Several clients, one editor:** `node bin/launch.cjs --http [port]` (or
`UNITY_MCP_HTTP=1`) serves `http://127.0.0.1:8765/mcp`; clients share one
server and Unity connection, each session keeps its own tool profile.
Loopback only unless `UNITY_MCP_HTTP_TOKEN` (≥ 16 chars, `Authorization:
Bearer`) is set; browser `Origin`s are rejected unless listed in
`UNITY_MCP_HTTP_ALLOWED_ORIGINS` or the token is sent. `GET /health` shows
sessions (the project path only with the token). stdio stays the default.

## Editor connection limit

The Editor defaults to eight MCP connections. Set `{"maxClients":12}` in the project's `ProjectSettings/UnityMCP.json` to change the limit on the next domain reload or Editor start. For one launch, pass `maxClients` to `unity_open_project`. The Editor resolves `-unityMcpMaxClients` first, then `UNITY_MCP_MAX_CLIENTS` in its environment, then the project file. It accepts integers from 1 to 64.
