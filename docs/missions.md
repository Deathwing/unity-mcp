# Author a playable mission

Use `unity_mission_authoring` in Edit mode. The rules, search and save code are in a small standalone `UnityMCP.Missions` assembly. A normal game does not require the MCP server to be running. The generated prefab has a `MissionRunner` bound to an editable `MissionDefinition` ScriptableObject.

## Make a two-step mission

Save these rules as `Assets/Garden.json` in a disposable project.

```json
{
  "id": "garden",
  "revision": 1,
  "deadline": 6,
  "facts": [
    {"id":"key","choices":["shed","pack","gate"],"initial":"shed"}
  ],
  "actions": [
    {"id":"take","label":"Pick up key","ticks":1,"requires":[{"key":"key","value":"shed"}],"changes":[{"key":"key","value":"pack"}]},
    {"id":"open","label":"Unlock gate","ticks":3,"requires":[{"key":"key","value":"pack"}],"changes":[{"key":"key","value":"gate"}]}
  ],
  "goal": [{"key":"key","value":"gate"}]
}
```

Preview the generated files.

```json
{"action":"preview","source":"Assets/Garden.json","output":"Assets/Generated/Garden.asset"}
```

Check the proposed asset paths, initial values and route. The route arrives at tick 4. Set `action` to `generate` and pass the returned `planHash` in `expectedPlanHash`. An identical preview and generation returns `unchanged`. The tool refuses to replace an edited definition or an unrelated prefab. Use another destination to compare alternatives.

Drag the generated prefab into a scene. Connect a button to `MissionRunner.Apply` with the constant string `take`. Connect a second button to `Apply` with `open`. Use the runner's `onAction`, `onComplete` and `onRestored` UnityEvents to bind the rest of the game. Use `TryApply` for concurrent input, passing the action ID, actor ID and the sequence number the player saw. For queued input, also capture `runner.Generation` when presenting the action and reject it if the generation has changed before dispatch. Restore can reuse a previous sequence number. The [development adapter](mission-agent.md) demonstrates both checks.

Inspect the edited asset directly after making changes in Unity.

```json
{"action":"inspect","source":"Assets/Generated/Garden.asset"}
```

Changing the first action cost to four ticks leaves no route to the gate within the deadline. The running game and the search both use the same transition checks. Running sessions take their own copy of the definition. Restart a session to adopt an edited asset.

## Design rules

- Every fact has one named value. Model an exclusive inventory item with a single fact whose choices are all its allowed owners. Each assignment replaces its previous owner.
- Identifiers start with a lowercase ASCII letter, then use lowercase letters, digits or underscores, up to 32 characters. Use 1–48 facts with 2–32 choices each and 1–96 actions.
- All entries in `requires` must match. A change set commits together. An optional `actor` restricts the action to the named participant. The game authenticates players before mapping them to an actor. A role string alone does not establish identity.
- Use `forbidden` for up to 48 exclusions, each with a unique `id` and a list of simultaneous conditions in `when`. An action cannot enter a forbidden state. No action may leave all facts unchanged.
- `ticks` costs 1–10,000 logical ticks per action. An optional `deadline` of zero means unlimited. Use optional `risk` of 0–10,000 to influence cautious play. The Editor searches for the earliest completion, including all declared actors. The [live agent](mission-agent.md) also checks the actions actually available and approved for the run.
- A search that exhausts its state budget reports `budget`. Only a fully exhausted search reports `unreachable`. A successful route proves that at least one path wins.

## Save and resume

Store `runner.Session.Save()` in the game's own save system. Call `runner.Restore(json)` to check the format, revision fingerprint, clock, fact completeness and exclusions before replacing the current values. Invalid input raises an argument error. Existing progress stays intact. A fingerprint identifies compatible rules. It does not authenticate save files or prove that a state was reached through gameplay.

Projects with their own components can open a `MissionSession` from the asset or use a game-specific [development adapter](mission-agent.md). The [Last Ferry source](../showcase/Assets/Ferry/LastFerry.json) uses the same ownership rule for a single battery, two possible crossings and an interactive lighthouse.
