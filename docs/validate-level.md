# Validate level traversal

`unity_validate_level` checks whether a character profile can travel from a start node to named objectives in the active scene's 3D physics world. Give each node a foot position or a scene handle positioned at the feet. Add directed links for the transitions a character might attempt. Colliders in additive scenes can share this physics world. Triggers are ignored.

```json
{
  "nodes": [
    {"id":"start","position":[0,0,0]},
    {"id":"key","position":[3,0,0]},
    {"id":"farDock","position":[7,0,0]},
    {"id":"exit","position":[12,0,0]}
  ],
  "start":"start",
  "checkpoints":["key"],
  "objectives":["exit"],
  "links":[
    {"from":"start","to":"key"},
    {"from":"key","to":"farDock","kind":"jump"},
    {"from":"start","to":"farDock","kind":"walk","via":[[0,0,3],[7,0,3]]},
    {"from":"farDock","to":"exit","kind":"platform","platform":{"hierarchyPath":"/Ferry"},
     "window":{"period":8,"opens":1,"duration":2},"rideSeconds":4}
  ],
  "profile":{"height":1.8,"radius":0.3,"speed":5,"jumpSpeed":6,"gravity":9.81,"footingWidth":0.35},
  "startTime":0,
  "visualize":true
}
```

A walk samples the surface along each segment, checks its slope and step/drop height, and sweeps an upright capsule for clearance. Set `sampleSpacing` smaller than the narrowest gap of interest. Set `footingWidth` to check side support on both sides of the route. A jump checks a ballistic arc at the specified vertical takeoff speed and allows horizontal speed up to the profile's walking speed. Set `layerMask` to the solid environment layers so a character at a start marker does not obstruct its own test.

A `navmesh` link queries the project's installed AI module and loaded baked NavMesh for `agentTypeId` and `areaMask`. It validates the complete path's corners with the same capsule and footing checks. The baked surfaces, their assigned agent dimensions and their locations determine the candidate route. Use an explicit jump or platform link for special traversal. The tool uses the default physics world for baked navigation.

A timed walk, jump or NavMesh link accepts a repeating `window` in seconds. Its travel time must fit inside the open window. Set `obstacle` to the moving gate's handle to evaluate clearance while it is open. A platform link requires a live object with a solid collider, a boarding window and a ride duration. The tool records the current collider bounds and checks the straight-line passenger clearance between the stationary dock anchors. Boarding windows constrain departure. The graph allows waiting at a node until the next open window.

Scheduled object motion, gate phases and platform docking are assumptions supplied by the caller. The result distinguishes `conditional` routes from paths with verified static geometry. Use ordinary Play mode or a development-player scenario to test those assumptions, acceleration, animation and controller behavior.

Each objective lists its earliest itinerary through the ordered checkpoints. Legs name the evaluated link, wait, departure and arrival time. A bypass is another path that omits a required checkpoint. Specify plausible alternative links, or use `autoLinkDistance` to add nearby straight walk links in both directions. Reported bottlenecks and unreachable objectives describe the tested graph. `potentialStuckNodes` lists reachable non-objectives without a passable outgoing link. `visualize` returns the polylines and draws Scene view gizmos for ten seconds. Green indicates passable geometry, yellow a conditional link and red a failed link.

With `visualize: true`, `routeMap.svg` contains a self-contained SVG image that can be saved as UTF-8 and opened in a browser. The diagram shows a top view and adds an elevation view when the geometry spans more than 5 cm in Y. Numbered nodes refer to the name and checkpoint key. Chevrons show direction, bold lines identify the first objective's earliest itinerary, and dashed or dotted lines distinguish conditional and failed links. Crosses refer to failure entries by link index. Generating the diagram writes no project files.

Calls accept up to 64 nodes, 256 links, 16 objectives and 12 checkpoints. The walk and jump budgets are 512 samples per link and 16,000 per call. An objective is `unverified` when its only potential route depends on a link that could not be evaluated, such as a query that exceeded its sample budget. Check `allLinksEvaluated` before using the bypass list to assess checkpoint coverage.

## Analyze recorded playtests

Start `unity_flight_recorder` with the moving character as `options.target`, complete a playtest, then stop and export the recording. Open the corresponding scene in the Editor. Pass the exported `run-*` directory name or supply its `events` array directly.

```json
{
  "action":"playtest_analysis",
  "runs":[{"id":"first-pass","scene":"Assets/Scenes/Harbor.unity","journey":"run-example"}],
  "landmarks":[{"id":"harbor gate","targetId":"<gate scene object ID>"}],
  "analysis":{"cellSize":2,"eyeHeight":1.6,"slowSpeed":0.35,"stallSeconds":1.5,
              "viewConeDegrees":100,"region":{"min":[0,0,0],"max":[40,4,50]}}
}
```

The report groups observed positions into three-dimensional grid cells and ranks them by recorded dwell time. A slow interval or two observed returns to the same cell mark a possible bottleneck. Each candidate includes contributing run counts, longest slow interval, reentries and sample frame references. Stops can reflect intentional interaction. With an explicit region, coverage divides visited cells by all intersecting grid cells, including inaccessible space. Cell times and distances charge each valid sample interval to its starting cell. Missing targets, recorder gaps, long intervals and large position jumps split the path.

Sightlines use the selected scene's current physics geometry and ignore triggers. Each ray starts at the recorded position plus `eyeHeight`. Supply `layerMask` to omit the character's own collider. Rotation, when recorded, supplies the forward vector for a circular view cone. The result distinguishes clear sightlines from clear sightlines inside the view cone and identifies the first clear and blocked sample per landmark. Dynamic obstacles and camera motion can differ between a player recording and the Editor scene. Supplying `scene` checks the caller's scene attribution against the active scene path.

Up to eight runs, 8,192 position samples total and 16 landmarks fit in one request. `maxRows` bounds the returned cell and candidate tables. The omitted counts identify truncated results.
