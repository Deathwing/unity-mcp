# Custom tools

This page covers Editor tools with `[MCPTool]` and `[MCPParam]`, [Editor resources](#editor-resources) with `[MCPResource]` and [development-player commands](#player-commands) with `[MCPPlayerCommand]`.

## A complete example

Put this file into an `Editor` folder of the project, for example `Assets/Editor/EnemyTools.cs`:

```csharp
#if UNITY_EDITOR
using System.Collections.Generic;
using UnityEngine;
using UnityMCP;

public static class EnemyTools
{
    [MCPTool("count_tagged",
        Description = "Counts the active GameObjects that carry a tag and returns their names.",
        ReadOnly = true,
        Tags = new[] { "scenes" })]
    [MCPParam("tag", Required = true, Description = "Tag to look for, e.g. Enemy.")]
    [MCPParam("limit", Type = "number", Description = "Maximum number of names to return (default 20).")]
    private static object CountTagged(Dictionary<string, object> args)
    {
        var tag = ToolRegistry.GetString(args, "tag");
        var limit = Mathf.Clamp(ToolRegistry.GetInt(args, "limit", 20), 1, 200);

        GameObject[] found;
        try
        {
            found = GameObject.FindGameObjectsWithTag(tag);
        }
        catch (UnityException)
        {
            return new Dictionary<string, object>
            {
                { "error", $"Tag '{tag}' is not defined in this project." },
                { "code", "TAG_NOT_DEFINED" },
            };
        }

        var names = new List<object>();
        for (var i = 0; i < found.Length && i < limit; i++)
            names.Add(ToolRegistry.GetGameObjectPath(found[i]));

        return new Dictionary<string, object>
        {
            { "tag", tag },
            { "total", found.Length },
            { "objects", names },
        };
    }
}
#endif
```

After Unity has compiled the script, the tool is available as `unity_count_tagged`:

```json
{ "tool": "count_tagged", "params": { "tag": "Enemy", "limit": 5 } }
```

Send that through `unity_call`, or call `unity_count_tagged` directly when the client lists it.

## Which assemblies are scanned

The registry scans every loaded, non-dynamic assembly that is the `UnityMCP` assembly or references it. In those assemblies it looks at the static methods, public and non-public, of every class.

| Where the code lives | What is needed |
|---|---|
| An `Editor` folder without an assembly definition | Nothing. `UnityMCP` is auto-referenced |
| Your own assembly definition | Add `UnityMCP` to its references. `UnityMCP` is an Editor-only assembly, so the referencing assembly must be Editor-only too |

Tools are discovered again after every assembly reload. The Console logs `[UnityMCP] Discovered <n> tools via attributes`, and connected servers are told that the tool list changed.

## Method signature

```csharp
static object MethodName(Dictionary<string, object> args)
```

The method must be static and may have any access level. A method that does not fit this signature is skipped with the Console warning `[UnityMCP] Failed to bind tool '<name>' …`.

Tool names:

| Rule | Reason |
|---|---|
| Use a bare name such as `count_tagged`, without the `unity_` prefix | The server adds the prefix when it lists the tool and strips it when it forwards a call. A name that already starts with `unity_` is listed but cannot be called; the Console warns about it |
| The name must be unique across all scanned assemblies | When two methods declare the same name, both are disabled and the Console logs `Ambiguous tool name` |
| Do not reuse the name of a server-side tool such as `get_status` or `doctor` | The server's own tool wins and the editor tool is not listed |

## `[MCPTool]` properties

| Property | Type | Meaning |
|---|---|---|
| name (constructor) | `string` | Tool name |
| `Description` | `string` | Shown to the model. Describe what the tool does and returns |
| `Title` | `string` | Optional human-readable title |
| `Tags` | `string[]` | Catalog tags: lowercase paths separated by `/`, for example `"scenes"` or `"scripts/eval"`. Used by the `tag` filter of `unity_list_tools` and by [tool profiles](configuration.md#tool-profiles). Not part of the input schema |
| `ReadOnly` | `bool` | MCP read-only hint. A tool marked read-only gets no undo group |
| `Destructive` | `bool` | MCP destructive hint |
| `Idempotent` | `bool` | MCP idempotent hint |
| `MainThreadFree` | `bool` | The tool touches no Unity API and runs on the request thread. See [Threads](#threads) |
| `MainThreadFreeActions` | `string[]` | Values of the tool's `action` parameter that run on the request thread |
| `ResumesAfterReload` | `bool` | The tool may be run again when a domain reload interrupted it. See [Domain reloads](#domain-reloads) |
| `ResumableActions` | `string[]` | The same, per value of the `action` parameter |
| `StrictParameters` | `bool` | Set to `true` to reject undeclared arguments with `INVALID_ARGS` before invoking the handler. Declare all accepted names, including aliases. |

The three hints are sent only when you set them. Set one only when it is true for every action of the tool.

## `[MCPParam]` properties

Add one `[MCPParam]` per parameter. Together they produce the tool's JSON input schema.

| Property | Type | Meaning |
|---|---|---|
| name (constructor) | `string` | Parameter name |
| `Description` | `string` | Shown to the model |
| `Required` | `bool` | A call without the parameter is refused before the method runs |
| `Type` | `string` | JSON Schema type: `"string"` (default), `"number"`, `"boolean"`, `"array"` or `"object"` |
| `EnumValues` | `string[]` | Makes the parameter a string with these allowed values |
| `ItemType` | `string` | For `Type = "array"`: the type of each item |
| `JsonSchema` | `string` | A raw JSON Schema for the parameter that replaces the generated one, for example for an array of objects. Such a parameter is not type-checked by the registry |

## How arguments arrive

The call's JSON object is passed as `Dictionary<string, object>`:

| JSON value | C# value |
|---|---|
| string | `string` |
| integer | `long` |
| other number | `double` |
| `true`, `false` | `bool` |
| array | `List<object>` |
| object | `Dictionary<string, object>` |
| `null` | `null` |

Use the helpers instead of casting, because a number may arrive as `long` or `double`:

| Helper | Returns |
|---|---|
| `ToolRegistry.GetString(args, key, defaultValue = "")` | The value as text |
| `ToolRegistry.GetInt(args, key, defaultValue = 0)` | `int` |
| `ToolRegistry.GetLong(args, key, defaultValue = 0)` | `long` |
| `ToolRegistry.GetFloat(args, key, defaultValue = 0f)` | `float` |
| `ToolRegistry.GetBool(args, key, defaultValue = false)` | `bool` |
| `ToolRegistry.FindGameObject(args)` | The GameObject that the `target`, `instanceId` or `name` argument refers to |
| `ToolRegistry.GetGameObjectPath(go)` | Hierarchy path of a GameObject |
| `ToolRegistry.GetObjectId(obj)` / `ToolRegistry.ObjectFromId(id)` | `GetObjectId` returns the object's id as a `string`; `ObjectFromId` takes the id as a `long` and returns the object. Both work on every supported Unity version |
| `ToolRegistry.FindType(typeName)` | A type by name |

Before the method runs, the registry validates the arguments against the declared parameters:

- A missing required parameter, a value outside `EnumValues` or a value of the wrong JSON type refuses the call with `INVALID_ARGS` and a list `argProblems`.
- Enum values are matched without regard to case and passed to the method in the declared casing.
- A parameter name that is not declared does not fail the call. It is reported as `argWarnings` on the result, with a suggestion when a declared name is close.

## Results and errors

Return a `Dictionary<string, object>`. Values can be strings, numbers, booleans, `null`, lists and nested dictionaries. The dictionary is sent to the client as JSON.

| Outcome | How to signal it | What the caller gets |
|---|---|---|
| Success | A dictionary without a top-level `error` string | The dictionary |
| Failure | A dictionary with a top-level string `error`. Optional: `code`, `suggestion`, `retryable` | An error result. Without a `code` it gets `code: "TOOL_ERROR"` |
| Unexpected failure | An exception | An error with `code: "TOOL_EXCEPTION"` and `exceptionType` |

Undo:

- A tool that is not marked `ReadOnly` runs in its own undo group. If it recorded changes through Unity's `Undo` API, the group is named `MCP <tool> <action>` and is one Ctrl+Z step.
- When the tool fails, by error result or by exception, the changes it recorded through `Undo` are reverted. Changes that bypass `Undo`, such as files written to disk, are not.

## Threads

A tool runs on the editor's main thread unless it is marked otherwise, so it may call any `UnityEditor` and `UnityEngine` API. The editor does nothing else while the method runs:

- Keep the method short. For work that spans several editor frames, return a `Task<object>` as the method's result; the response is sent when the task completes.
- In long loops call `McpCancellation.ThrowIfCancellationRequested()`, so `unity_cancel` and a client-side cancel can stop the tool. `McpCancellation.Token` and `McpCancellation.IsCancellationRequested` give the same signal.
- `McpProgress.Report(title, info, current, total)` publishes progress that the caller sees while the call runs and in `unity_job` status.
- `McpCancellation.IsDetached` tells whether the call runs as a detached job.

`MainThreadFree = true` runs the tool on the request thread instead. Such a tool answers while a modal dialog or a long import blocks the main thread, and it must not touch any Unity API: calling into `UnityEditor` or `UnityEngine` from another thread throws or corrupts editor state. Use it only for tools that read plain static data or files.

## Domain reloads

When a domain reload interrupts a running tool, the server sends the call again. A tool without `ResumesAfterReload` is then not run a second time; the caller gets `INTERRUPTED` and checks the state itself. A tool with `ResumesAfterReload = true` is run again from the start, so it must check what already happened instead of applying its change twice. Leave the property off unless the tool triggers a reload on purpose and is written for that. See [architecture.md](architecture.md#domain-reloads).

## How the tool shows up

| Place | Form |
|---|---|
| MCP tool list of the client | `unity_count_tagged`, only when the session's [tool profile](configuration.md#tool-profiles) advertises it. The default `core` profile does not: add it with `UNITY_MCP_PROFILE=core,count_tagged` or `unity_manage_tools {action:"activate", tools:["count_tagged"]}` |
| `unity_list_tools` | `unity_count_tagged` with `source: "unity"` and its tags. `{tools:["count_tagged"], includeSchemas:true}` returns the input schema |
| `unity_call` | `{tool:"count_tagged", params:{…}}`. Works whether or not the client lists the tool |
| CLI | `node bin/cli.cjs call count_tagged '{"tag":"Enemy"}'` |
| `unity_batch` | As an operation's `tool`, like any other editor tool |

A client that does not react to tool-list changes shows a new tool only after it reloads its list. `unity_call` does not depend on that.

## Editor resources

Use a resource when a client needs to inspect a small piece of project state by URI. Put these methods in `Assets/Editor/ProjectResourcesExample.cs` or an Editor assembly that references `UnityMCP`.

```csharp
using System.Collections.Generic;
using UnityEngine.SceneManagement;
using UnityMCP;

public static class ProjectResourcesExample
{
    [MCPResource("unity://custom/active-scene", Name = "Active scene")]
    static string ActiveScene(Dictionary<string, string> args)
        => SceneManager.GetActiveScene().name;

    [MCPResource("unity://custom/scenes/{index}", Name = "Loaded scene",
        Description = "Name of a loaded scene by zero-based index.")]
    static string SceneName(Dictionary<string, string> args)
    {
        if (!int.TryParse(args["index"], out var index) ||
            index < 0 || index >= SceneManager.sceneCount)
            return "No scene at that index.";
        return SceneManager.GetSceneAt(index).name;
    }
}
```

After compilation, MCP `resources/list` includes the active scene URI and `resources/templates/list` includes the scene template. Send `resources/read` with `{"uri":"unity://custom/scenes/0"}` to read the first loaded scene. The client receives the concrete URI, MIME type and text. Clients that ignore resource list changes may need to refresh after assembly reload. Update the Editor package and restart the MCP server to pick up support for templates.

Attributed static methods accept the dictionary shown above and return `string` or `byte[]`. The Editor discovers public and non-public methods without calling them. Reads run synchronously on the Editor main thread. A static URI receives an empty dictionary. A template receives one case-sensitive key per variable. See [binary data and change notifications](resources.md#publish-binary-content) for a provider that signals updates.

| Setting | Rules |
|---|---|
| URI | Starts with `unity://custom/`. Maximum 512 characters and eight path segments after the prefix. Match is case-sensitive. No query, fragment, escaping or percent decoding. |
| Literal segments and argument values | 1–64 ASCII letters, digits, underscores, hyphens, tildes or dots. The first character cannot be a dot. |
| Template variables | A whole segment such as `{index}`. Use unique names of 1–32 ASCII letters, digits or underscores starting with a letter or underscore. |
| Metadata | Optional `Name` up to 128 characters defaults to the route after the prefix. `Description` allows 512 characters. `MimeType` defaults to `text/plain`. For `application/json` return serialized JSON. |
| Result | A non-null string or byte array of at most 256 KiB measured in UTF-8 or raw bytes. Binary responses default to `application/octet-stream` and travel in the MCP `blob` field. Exceptions, null and oversized results fail the read. |
| Conflicts | If two routes can match the same URI, both are disabled, including a literal and a template. The Console identifies affected routes. More than 128 valid enabled declarations disables all project resources. Built-ins keep their own addresses. |

Resource handlers are trusted project code. Keep them fast and read-only. Validate values against the data you intend to expose. The registry does no file lookup. Never turn a URI argument into an arbitrary file path or a tool call. Clients can read resources independently of tool profiles and without a tool confirmation.

Set `Enabled = false` on an attribute to skip that declaration. To turn off all project resource listings and reads for one server, include `project_resources` in `UNITY_MCP_DISABLED_TOOLS`. To enforce this in the Editor for every client, include `"project_resources"` in the [project denylist](configuration.md#tool-denylist). Built-in resources remain available.

## Player commands

A development build can expose its own commands to `unity_player_command`. The attribute lives in the `UnityMCP.Runtime` namespace:

```csharp
#if UNITY_EDITOR || DEBUG || UNITY_INCLUDE_INSTRUMENTATION || UNITY_ENABLE_CHECKS
using System.Collections.Generic;
using UnityMCP.Runtime;

public static class GameCommands
{
    [MCPPlayerCommand("game_state", Description = "Current level and score.", ReadOnly = true)]
    private static object GameState(Dictionary<string, object> args)
    {
        return new Dictionary<string, object>
        {
            { "level", Game.CurrentLevel },
            { "score", Game.Score },
        };
    }
}
#endif
```

`Game` stands for the project's own code.

| Topic | Detail |
|---|---|
| Signature | `static object MethodName(Dictionary<string, object> args)`, public or non-public. It may return a `Task` |
| Properties | `Description`; `ReadOnly` marks a command that only reads state, so captures may sample it on every captured frame |
| Discovery | All loaded, non-dynamic assemblies are scanned. When two methods declare the same name, the first one found is kept |
| Thread | Commands run on the player's main thread |
| Result | Sent as JSON: dictionaries, lists, anonymous objects and plain data classes by their fields |
| Availability | `UnityMCP.Runtime` is compiled only in the editor and in development builds; its define constraint is `UNITY_EDITOR \|\| DEBUG \|\| UNITY_INCLUDE_INSTRUMENTATION \|\| UNITY_ENABLE_CHECKS`. Wrap code that uses the attribute in `#if` with the same expression, so that release builds still compile |
| Calling | `unity_player_command {command:"game_state", params:{…}}` |

Rebuild the player after adding or changing a command. More on players is in [playtesting.md](playtesting.md#development-players) and [architecture.md](architecture.md#development-player-bridge).
