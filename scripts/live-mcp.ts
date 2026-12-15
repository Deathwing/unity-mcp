// Exercise the actual MCP server over stdio, including schema discovery and
// result/error envelopes. UNITY_PROJECT_PATH scopes the server to a test project.
import { Client } from "@modelcontextprotocol/sdk/client/index.js";
import { StdioClientTransport } from "@modelcontextprotocol/sdk/client/stdio.js";
import { fileURLToPath } from "node:url";
import { decodeToolText } from "../src/host-tool-response.js";

const [name, raw = "{}"] = process.argv.slice(2);
if (!name) throw new Error("Usage: live-mcp.ts <tool | --list> [JSON arguments]");
const client = new Client({ name: "unity-mcp-live-validation", version: "1.0.0" });
const transport = new StdioClientTransport({
  command: process.execPath,
  args: [fileURLToPath(new URL("../bin/launch.cjs", import.meta.url))],
  env: Object.fromEntries(Object.entries(process.env).filter((e): e is [string, string] => e[1] !== undefined)),
  stderr: "inherit",
});
try {
  await client.connect(transport);
  // Initial discovery can race the Unity handshake and contain local tools only.
  if(name==="--list")await client.callTool({name:"unity_get_status",arguments:{}},undefined,{timeout:120000});
  const result = name === "--list"
    ? await client.listTools()
    : await client.callTool({ name, arguments: JSON.parse(raw) }, undefined, { timeout: 600_000 });
  const printable = "content" in result ? {
    ...result,
    content: (result.content as Array<any>).map(item => {
      if (item.type !== "text") return item;
      if (result.isError === true) return { type: "text", result: decodeToolText(item.text, true) };
      try { return { type: "text", result: JSON.parse(item.text) }; }
      catch { return item; }
    }),
  } : result;
  console.log(JSON.stringify(printable, (_key, value) =>
    value && typeof value === "object" && value.type === "image"
      ? { type: "image", mimeType: value.mimeType, bytes: value.data?.length } : value, 2));
  if ("isError" in result && result.isError) process.exitCode = 1;
} finally {
  await client.close();
}
