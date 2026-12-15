# Golden rules — full text

The ten rules of SKILL.md in full, with their reasons and the fields to check.
Read a rule here when its short form in SKILL.md does not settle your case.

1. **State first.** Before acting, `unity_get_status` → read `editorState`.
   Only `ready` and `playing` mean "go"; every other state has a prescribed
   action (see "Editor state" in SKILL.md). Reason from `unity_get_status` / `unity_doctor`,
   never from `ls`: a sandboxed shell may not see `%TEMP%/unity-mcp.*.port` or
   `Library/`, so never conclude "no editor" from a missing file and never
   suggest disabling the sandbox. A prompt line `[unity-mcp-ui] editor state`
   (optional Claude Code mod) saying `ready`/`playing`, no dialog, < ~15 s old
   is that prompt's check; anything else, or a destructive call: `unity_get_status`.
2. **Instance IDs are strings.** Pass them back exactly as received
   (`"568105584918855890"`). Never parse or round them — they exceed
   JavaScript's safe-integer range.
3. **Never guess property names.** Dump real data first (`get_object_data`),
   then set values. Serialized names differ from inspector labels
   (`m_Intensity`, not "Intensity").
4. **Prefer `edit_script` over rewriting whole files.** Exact string
   replacement with whitespace-tolerant fallback; `apply_text_edits` (line
   ranges) is all-or-nothing. `manage_script read` returns a `sha256`; pass it
   as `expectedSha256` to `edit_script` / `apply_text_edits` so a concurrent
   change fails the call instead of being clobbered.
5. **Trust the compile result in the response — and read `compilationFailed`
   AND `sourceFresh`.** Full text: [compilation.md](compilation.md).
6. **Never hand-edit `.unity` / `.prefab` / `.asset` YAML while an editor is
   reachable.** Use `manage_scene`, `manage_gameobject`, `manage_prefab`
   (`edit_contents` for prefab assets) or `manage_scriptable_object`. If you
   truly must fall back to file edits, say so explicitly and run
   `manage_editor {action:"refresh_assets"}` afterwards.
7. **Delegating to a subagent? Check its tool surface.** VS Code + Copilot
   subagents get ONLY their `.agent.md` `tools:` list — use one listing
   `unity-mcp/*` (the bundled `UnityWorker`). Claude Code subagents inherit
   MCP tools. Cursor has no subagents — work inline.
8. **Verify unfamiliar APIs with `reflect` BEFORE writing `run_command` code.**
   One `reflect {action:"get_member", typeName, memberName}` (aliases
   `type` / `member`) is cheaper than a failed compile round-trip;
   `unity_docs` when you need the explanation, not just the signature.
9. **"Tool is disabled / not available" usually means the default core profile
   or your client hides it.** The server advertises only its core by default;
   hosts snapshot, truncate and virtualise tool lists, and the set changes whenever
   the plugin recompiles. Never conclude a capability is missing from that
   message: `unity_list_tools {compact:true, tag:"scripts"}` (authoritative,
   live, includes local and `pipeline:*` tools), then `unity_call {tool,
   params}`. Only `TOOL_DISABLED` is a real block, from
   `UNITY_MCP_DISABLED_TOOLS` or `disabledTools` in
   `ProjectSettings/UnityMCP.json`. Full ladder: [troubleshooting.md](troubleshooting.md).
10. **Several editors can run at once.** Full text:
    [project-binding.md](project-binding.md).
