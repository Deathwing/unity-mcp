# Share an approved contrast rule

Use `unity_project_memory` to promote an explicit project decision into a repeatable prefab check. All calls below use `action:"standard"` with the illustrated `standard` object. The first supported rule checks the luminance ratio of opaque sRGB label colours over a known panel. It samples serialized colours in the Editor. Validate the composed screen separately with a [visual journey](visual-journeys.md).

## Adopt a decision

Record a `decision` with `action:"record"`, a title, text, and `sources` pointing to the project design guidelines. Use the record's ID. Keep policy sources separate from the assets under review so editing an asset only invalidates its evidence.

```json
{
  "action":"standard",
  "standard":{
    "op":"propose","decision":"<decision ID>","folder":"Assets/UI",
    "minimum":4.5,"exceptions":[]
  }
}
```

Review the returned decision, source hashes, threshold, scope and predecessor with a human. Only after explicit approval repeat the proposal with `op:"adopt"`, the exact returned `expected` digest, `confirm:true` and `approvedBy` set to the reviewer's name. A changed proposal requires another review. The reviewer field records an attestation. It does not authenticate a person. Use repository permissions and review for independent enforcement.

## Compare proposed fixes

```json
{
  "action":"standard",
  "standard":{
    "op":"check","save":true,
    "alternatives":[
      {"name":"Ink","foreground":"#141C30"},
      {"name":"Pale panel","background":"#F9FAFC"}
    ]
  }
}
```

`check` alone reports coverage, failed labels and their prefab paths. Alternatives predict changes without editing assets. Foreground changes apply to failing, non-exempt labels. Background changes apply to all supported panels in scope so the comparison catches newly unreadable siblings. Saving publishes the complete evidence for review. Each exception names a prefab `guid`, `objectPath`, current `dependencyHash` and `reason`. An edited dependency requires a new exception. Use `unity_studio_review` with `{"action":"contrast","target":"Assets/UI"}` to inspect the raw colours and page with `offset`.

Use `{"op":"approve","review":"<review digest>","select":"Ink","approvedBy":"<reviewer>","confirm":true}` inside `standard` only after a human selects the fix. Approval requires complete coverage and a selected alternative resolving every affected label. Review files are separate from implementation. After editing prefabs, run a fresh check.

## Reopen from another checkout

Share the project sources, assets and `ProjectSettings/UnityMCP/Contrast` through normal version control. Reopen with `{"op":"reopen","review":"<review digest>"}`. The current Editor rescans the prefabs. A revised rule, changed source or altered evidence invalidates the approval. Keep the numbered rule history together. Source hashes are byte-sensitive, including line endings.

The scanner visits up to 16 pages of 16 prefabs and 512 supported labels. It reports skipped cases, including unsupported materials and ambiguous backgrounds. Empty or incomplete coverage cannot give a passing result. Project evidence includes the decision text, asset and object paths and colour values. Review these files before sharing them.
