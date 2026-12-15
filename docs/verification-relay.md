# Verify through a connected Editor client

For an explicit queued check that consumes no extra Editor slot, see [Coordinate Editor work](collaboration.md). That channel needs a separate opt-in on the host. The automatic fallback below is unchanged.

A project-scoped CLI can use an opted-in local MCP server when the Editor rejects its initial connection with `EDITOR_CLIENT_LIMIT`. The two supported requests are:

| CLI call | Evidence |
| --- | --- |
| `call unity_get_status '{}'` | Adds `sharedVerification` with the connected server's confirmed Editor identity and the Editor heartbeat's state, compilation failure flag and script-source freshness when available. `heartbeatWrittenAt` dates the sample. The CLI's own `bridgeConnected` still describes its direct connection. |
| `call unity_manage_editor '{"action":"get_state"}'` | Runs the Editor's read-only state probe once on the existing connection. The result includes its usual `routedTo` project, port and PID. |

Use the same credential file for the MCP server and the CLI. Keep it outside the project. Restart the MCP server after setting its environment. A package that reports its PID and process start time in the Editor welcome is required. There is no player component.

### Windows

Run this once as the Windows user who runs both clients. Choose a new filename when rotating the credential.

```powershell
Add-Type -AssemblyName System.Security
$keyFile = Join-Path $env:LOCALAPPDATA 'unity-mcp-verification.key'
$keyBytes = New-Object byte[] 32
$rng = [Security.Cryptography.RandomNumberGenerator]::Create()
try { $rng.GetBytes($keyBytes) } finally { $rng.Dispose() }
$protected = [Security.Cryptography.ProtectedData]::Protect($keyBytes, $null, 'CurrentUser')
$stream = [IO.File]::Open($keyFile, 'CreateNew', 'Write', 'None')
try { $stream.Write($protected, 0, $protected.Length) } finally { $stream.Dispose() }
$env:UNITY_MCP_VERIFICATION_KEY_FILE = $keyFile
```

### macOS and Linux

Create a new owner-only file in your home directory and fill it with 32 random bytes.

```sh
UNITY_MCP_VERIFICATION_KEY_FILE=$(mktemp "$HOME/.unity-mcp-verification.XXXXXXXX")
export UNITY_MCP_VERIFICATION_KEY_FILE
openssl rand 32 > "$UNITY_MCP_VERIFICATION_KEY_FILE"
```

Set `UNITY_MCP_VERIFICATION_KEY_FILE` to that absolute file path in the MCP host's environment and in the shell that launches the CLI. Both clients use local Editor discovery. Supply the intended project via `--project` or `UNITY_PROJECT_PATH`. For example:

```sh
node bin/cli.cjs --project "/path/to/project" call unity_manage_editor '{"action":"get_state"}'
```

The endpoint binds to IPv4 loopback and uses a PSK-only TLS connection with a key derived from the user credential, Editor session token, project, PID and port. The connected server and CLI each recheck the project-specific heartbeat before accepting a result. Heartbeats older than 30 seconds, replaced session tokens, explicit port overrides and disabled tools are ineligible. A port collision or an unavailable endpoint preserves the normal capacity diagnostic. Only the exact probes in the table are available. Commands that compile, refresh assets, run code or start tests still require a directly authorized connection.
