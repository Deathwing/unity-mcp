# Choosing a workflow

Try `unity_recommend` with `{"task":"rebind controls in the Input System"}`. When the matching Editor advertises the required operations, the response includes an ordered `plan` with prerequisites, parameter examples and instructions for carrying IDs and plan hashes forward. For this task the steps query the asset, preview the edit, apply the reviewed hash and validate the imported result.

The examples are illustrative. Substitute real project paths, IDs and live process identities. A step marked `review:true` requires a decision before use. The tool executes no steps. If a necessary tool is missing, disabled or incompatible, check `plan.blockedBy`. The availability check covers advertised tool names, required keys, action lists and known nested dependencies. It cannot verify scene contents, current claims or plugin behavior.

Guided tasks include navigation baking, input rebinding, changed-line coverage, selective rollback, workflow recovery, response budgets, matching artwork, recording an incident, shared reservations, build preflight and collider inspection. Other requests still return ranked tools. Set `guide:false` for the short ranking alone.

Call `unity_recommend` with `{"task":"repair an inactive bridge and watch it for changes","limit":5}`. It ranks enabled server tools plus tools from the live registry of the selected project. A disconnected Editor or a project mismatch yields server-only suggestions. Run `unity_list_tools` with the returned tool names and `includeSchemas:true` for current parameters.

Scores use task words found in tool names, tags, common workflow terms and descriptions. A direct package declaration adds weight to otherwise relevant tools. A missing direct dependency can be installed transitively. The recommendation does not check every package feature or guarantee a call will succeed.
