# Navigation surfaces and links

`navigation` bakes collider geometry under a selected scene object, connects two navigable points with an editable link and checks routes for a project agent type. Run `{"action":"agents"}` to see the configured IDs, radii, heights, climb and slope limits. The result also reports whether the Editor has the AI Navigation components. Surface and link authoring need the optional `com.unity.ai.navigation` package. Route queries use Unity's AI module. [Unity AI Navigation](https://docs.unity3d.com/Packages/com.unity.ai.navigation@2.0/manual/index.html)

## Bake a surface

Select an active GameObject at unit world scale. Its children can be scaled. Supply the GameObject ID and a fresh bake path in an existing folder under the configured authoring root.

```json
{
  "action": "preview_surface",
  "instanceId": "12345",
  "agentTypeId": 0,
  "assetPath": "Navigation/Walkway.asset",
  "layerMask": 1,
  "area": "Walkable"
}
```

The preview reports the collider count, world bounds, agent, area and destination. Use the same arguments with `apply_surface` and set `expectedPlanHash` to the preview's `planHash`. Changes to the selected geometry, agent settings or anchor invalidate the review. Apply adds a `NavMeshSurface` and writes the referenced `NavMeshData` asset. Undo removes the scene component and keeps the reusable bake asset. Save the scene to retain the surface. [NavMeshSurface API](https://docs.unity3d.com/Packages/com.unity.ai.navigation@2.0/api/Unity.AI.Navigation.NavMeshSurface.html)

The surface collects physics colliders in its own hierarchy on the selected layers. An omitted mask includes all layers. Supported sources are active box, sphere, capsule and saved mesh colliders. Triggers and objects with navigation agents or obstacles are excluded. The synchronous bake supports up to 256 colliders and 500,000 mesh triangles in a hierarchy of up to 512 objects. The preview includes the anchor and collider geometry in its surface-local bounds. The diagonal can span up to 512 metres or 2,048 agent radii, whichever is smaller. The selected agent's voxel and tile settings must also fit within 4,194,304 horizontal cells and 1,024 tiles. Choose a smaller root near the geometry for larger scenes. Hierarchies containing active navigation modifiers require the Editor's surface bake workflow.

## Connect two platforms

Use an active, unit-scale scene GameObject as the link anchor. Set the endpoints in world coordinates near the inside edges of the two baked platforms.

```json
{
  "action": "preview_link",
  "instanceId": "12346",
  "agentTypeId": 0,
  "start": [2, 0, 0],
  "end": [10, 0, 0],
  "width": 0.5,
  "bidirectional": false,
  "area": "Jump",
  "snapDistance": 0.5
}
```

Review the sampled endpoints and the forward and reverse path status. Send `apply_link` with the same arguments and `expectedPlanHash`. Apply adds a `NavMeshLink` and checks that Unity can traverse each requested direction. A one-way link can still have an alternate return route through other geometry. Use a separate anchor for each additional link. [NavMeshLink API](https://docs.unity3d.com/Packages/com.unity.ai.navigation@2.0/api/Unity.AI.Navigation.NavMeshLink.html)

## Verify a route

```json
{"action":"route","agentTypeId":0,"start":[0,0,0],"end":[12,0,0],"snapDistance":0.5}
```

`route` samples both points and reports `PathComplete`, `PathPartial`, `PathInvalid`, `start_off_mesh` or `goal_off_mesh`. Successful sampling includes the snapped positions, path corners and length. Set `areaMask` to check a restricted agent traversal mask. The query sees all currently loaded NavMeshes for the selected agent, including overlapping additive scenes. For sensing, movement decisions and rehearsal from an NPC observer, use `npc_lab`.
