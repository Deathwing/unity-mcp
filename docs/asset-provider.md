# Generate one PNG with an image provider

`unity_asset_provider` sends a text prompt to an operator-configured image generation service and stages one new PNG. Use [local procedural generation](asset-generate.md) for patterns and sound effects without a provider.

## Configure the server

Set these variables in the MCP server's environment and restart it. Use a trusted endpoint. A local service can forward requests elsewhere. Keep secrets out of project files, prompts, model names and URLs.

| Variable | Value |
| --- | --- |
| `UNITY_MCP_IMAGE_ENDPOINT` | Full POST URL such as `http://127.0.0.1:8080/v1/images/generations`. HTTPS required except for literal loopback addresses `127.0.0.1` and `[::1]`. No URL credentials, query, fragment or redirect. |
| `UNITY_MCP_IMAGE_MODEL` | Provider model identifier, displayed in quotes. |
| `UNITY_MCP_IMAGE_KEY` | Bearer token. Optional for loopback. |

The endpoint must accept JSON with `model`, `prompt`, `size` and `n:1` and return a single base64 PNG in `data[0].b64_json` by default. Services requiring a separate format parameter, polling or image URL downloads need an adapter. No project files are read into the request. The prompt itself is transmitted in full.

Choose the project served by this MCP session. Create `Assets/UnityMcpStage` in advance and confirm the folder is appropriate for project authoring. The tool writes directly under that folder without consulting Editor authoring settings. Use a local filesystem supporting hard links, without symlink or junction ancestors. Keep the staging folder stable while generating.

## Review and approve

Request a quote in a persistent MCP session.

```json
{"action":"quote","prompt":"Seamless sea foam on deep teal water","size":"1024x1024","name":"Lagoon"}
```

This checks local configuration and destination availability offline. Show the user the original text, model, endpoint origin, size, destination, input SHA-256 and plan hash. The provider may charge for a request. The quote has no price information. Ask the user to approve this exact generation before proceeding.

After approval, repeat the inputs on the same running server with the returned hash.

```json
{
  "action":"generate",
  "prompt":"Seamless sea foam on deep teal water",
  "size":"1024x1024",
  "name":"Lagoon",
  "confirm":true,
  "expectedPlanHash":"<planHash from quote>"
}
```

Each quote expires after ten minutes, when evicted from the last 128 quotes, or when the process exits. Separate one-shot CLI invocations cannot share approvals. Changes to the project path, provider configuration or inputs require a new quote. Dispatch consumes the approval even on failure. There are no automatic retries. If `providerAttempted` is true on failure or the client disconnects, check provider activity and the target before considering another request. A timeout or cancellation can leave a billable generation running remotely.

## Verify the result

Check the returned byte count and SHA-256 for `Assets/UnityMcpStage/Lagoon.png`. The server decodes and re-encodes pixels, so the digest describes the staged file. Existing assets and metadata block publication. Unity can import the file automatically. To verify the GUID, call `unity_manage_asset` with `{"action":"import","path":"Assets/UnityMcpStage/Lagoon.png"}`. Review the image before assigning it. For sprites use `unity_manage_texture` with `set_import_settings` and `textureType:"Sprite"`.

- Use 1–4,000 characters of plain prompt text and a filename stem starting with a letter, followed by up to 63 ASCII letters, digits, underscores or hyphens.
- Sizes are `1024x1024`, `1536x1024` and `1024x1536`. The returned dimensions must match. Only 8-bit, non-interlaced RGB or RGBA PNGs are supported.
- The provider request has a 120-second deadline. Limits are 12 MiB of JSON and 8 MiB each for the received PNG and re-encoded file.
