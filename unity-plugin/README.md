# Unity MCP (`com.mcp.unity-mcp`)

The Unity side of [unity-mcp](https://github.com/Deathwing/unity-mcp), a Model Context Protocol (MCP) server that lets coding agents work in a running Unity Editor.

This package opens a TCP listener on `127.0.0.1` inside the Editor and runs the tool calls it receives there. It does nothing on its own: it needs the unity-mcp Node.js server, which your MCP client starts and which connects to this listener. Setup of both sides, the tool catalog and all settings are in the [repository README](https://github.com/Deathwing/unity-mcp#readme).

## Requirements

- Unity 2022.3 or newer. Unity 6 (6000.x) is the main development and test target.
- The unity-mcp Node.js server from the same repository (Node.js 20 or newer).

## Install

First set up the server in your MCP client. The [official MCP Registry](https://registry.modelcontextprotocol.io/?q=io.github.Deathwing%2Funity-mcp) lists the desktop bundle. The [install guide](https://deathwing.github.io/unity-mcp/docs/install) also covers Claude Code and other stdio clients.

### OpenUPM

From the Unity project root, add [Unity MCP](https://openupm.com/packages/com.mcp.unity-mcp/) with the OpenUPM CLI, or [configure the scoped registry in Unity](https://deathwing.github.io/unity-mcp/docs/install#openupm).

```bash
npx openupm-cli add com.mcp.unity-mcp@1.6.3
```

### Git URL

In the Package Manager choose **+ > Install package from git URL** (**Add package from git URL** in Unity 2022.3) and paste the URL below.

```
https://github.com/Deathwing/unity-mcp.git?path=unity-plugin
```

Without a tag, Unity installs the latest commit of the default branch. To pin a release, add its tag:

```
https://github.com/Deathwing/unity-mcp.git?path=unity-plugin#v1.6.3
```

A git URL install needs Git installed and on `PATH`. Use the same version as the unity-mcp server: the server, this package and the `unity-mcp-ui` mod share one version number.

Alternatively, the server's `unity_install_package` tool adds the package to a project's `Packages/manifest.json`.

## Optional packages

The package declares no dependencies. The Editor assembly (`Editor/UnityMCP.asmdef`) detects the packages below through version defines; code that uses one of them compiles only when it is installed in a matching version.

| Package | Version | Define |
|---|---|---|
| `com.unity.inputsystem` | 1.7.0 or newer | `UNITY_MCP_HAS_INPUTSYSTEM` |
| `com.unity.ugui` | 1.0.0 or newer | `UNITY_MCP_HAS_UGUI` |
| `com.unity.addressables` | 2.0.0 or newer | `UNITY_MCP_HAS_ADDRESSABLES` |
| `com.unity.render-pipelines.core` | 17.0.0 or newer | `UNITY_MCP_HAS_SRP_CORE` |
| `com.unity.render-pipelines.universal` | 17.0.0 or newer | `UNITY_MCP_HAS_URP` |
| `com.unity.cinemachine` | 3.0.0 or newer | `UNITY_MCP_HAS_CINEMACHINE` |
| `com.unity.cinemachine` | 2.x | `UNITY_MCP_HAS_CINEMACHINE2` |
| `com.unity.shadergraph` | any | `UNITY_MCP_HAS_SHADERGRAPH` |
| `com.unity.visualeffectgraph` | any | `UNITY_MCP_HAS_VFXGRAPH` |
| `com.unity.splines` | any | `UNITY_MCP_HAS_SPLINES` |
| `com.unity.2d.sprite` | any | `UNITY_MCP_HAS_SPRITE_EDITOR` |
| `com.unity.test-framework` | any | `UNITY_MCP_HAS_TESTFRAMEWORK` |

The built-in modules `com.unity.modules.terrain`, `com.unity.modules.particlesystem` and `com.unity.modules.uielements` are detected the same way. Some tools reach further packages through reflection and report a missing package in their answer, for example `manage_probuilder` (`com.unity.probuilder`) and the snapshot actions of `analyze_memory` (`com.unity.memoryprofiler`).

## What ends up in a build

- `Editor/` (assembly `UnityMCP`) and `Tests/Editor/` (assembly `UnityMCP.Editor.Tests`) are Editor-only and are never part of a player.
- `Runtime/` (assembly `UnityMCP.Runtime`) holds the development-player bridge. Its assembly definition carries the define constraint `UNITY_EDITOR || DEBUG || UNITY_INCLUDE_INSTRUMENTATION || UNITY_ENABLE_CHECKS`, so it compiles in the Editor and in development builds and is left out of release builds. In a player the bridge starts only when `Debug.isDebugBuild` is true, and it listens on `127.0.0.1` only.

Set `UNITY_MCP_DISABLE=1` in the Editor's environment to keep the Editor listener from starting.

## More

- [Repository README](https://github.com/Deathwing/unity-mcp#readme): setup, tools, environment variables.
- [Security policy](https://github.com/Deathwing/unity-mcp/blob/main/SECURITY.md): how the listeners are protected and how to report a vulnerability.
- License: MIT, see `LICENSE.md`.
