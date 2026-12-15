# Editor state — auto-tick, observed shutdown, artifact checkpoints

Companion to the "Editor state" table in SKILL.md. Read this before sustained
work in an unfocused editor, when the owner is about to close the editor, and
when a checkpoint pins Unity's artifact counters.

## Auto-tick

**Auto-tick.** `manage_editor {action:"get_auto_tick"}` reports the requested
interval, observed Editor-update and Play-frame cadence, and the status of a
one-shot `delayCallProbe`. The default `auto` mode requests ticks while MCP
work is pending, including detached tasks. For sustained work outside MCP,
save the current mode and interval before using `set_auto_tick` and restore
them afterwards. Use a one-shot `EditorApplication.update` callback for
cleanup that must progress in an unfocused Editor. Only use `unity_focus_editor`
when the user asks to bring the Editor to the foreground.

## Observing an approved shutdown

**Observe an approved shutdown.** On one persistent MCP server call
`unity_observe_editor_exit {action:"arm", processId, projectPath}` for the
connected Editor before the owner closes it. Then call
`{action:"wait", watchId, waitMs:5000}` on the same tool. The result reports
the authenticated quitting event and actual process disappearance separately.
Jobs interrupted by an exit still need their own evidence of completion.

## Artifact quiescence checkpoints

For a checkpoint that pins Unity's artifact counters, call `manage_editor
{action:"observe_artifact_quiescence"}` on its own. It samples both counters
and the Editor's import and compilation flags across updates. When
`quiescent:true`, pin the `after` values and compare them at the next
checkpoint. A timeout or domain reload needs a fresh observation.
