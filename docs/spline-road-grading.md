# Grade terrain beneath a spline road

Use `level_builder` with `recipe:"road"` and add a `grading` object to the existing spline options. The road knots and bank define the deck elevation. The selected Terrain must cover the whole corridor, including its end caps, and use unique TerrainData among loaded terrains.

```json
{
  "action": "preview",
  "recipe": "road",
  "name": "Hill road",
  "width": 6,
  "spline": {
    "knots": [{"position":[12,4,12]}, {"position":[18,6,40],"bank":5}],
    "grading": {"terrainId":"<terrain ID>","clearance":0.1,"shoulder":2,"maxCut":4,"maxFill":3}
  }
}
```

The preview reports the heightmap window as `[x,z,width,height]`, grid spacing, affected samples, peak cut and fill in world units, and estimated volumes in cubic world units. Bank affects the bed elevation across the width of the deck. Clearance lowers the bed beneath the deck. Ground on either side may rise or descend one world unit per horizontal unit within the shoulder. This preserves ground already within the shoulder slope and makes a repeat application stable.

Check `grading.withinLimits` before repeating the request with `action:"apply"` and `expectedPlanHash`. Changes inside the window invalidate the preview. Limits reject the entire operation, including road geometry. Terrain changes and road geometry share a single Editor Undo step. The tool marks TerrainData dirty so you can review it before saving. Undo a previous grade before moving a road if the former corridor needs its original heights.

The maximum heightmap window is 262,144 samples. Volume estimates treat each sample as one grid cell. To paint the corridor, pass the zero-based index of an existing terrain layer as `grading.paintLayer`. The chosen layer covers the deck and fades across the shoulder, preserving the proportions of the other layers. Set `clearTrees:true` or `clearDetails:true` inside `grading` to remove terrain vegetation under the deck. The `grading.surface` receipt lists affected paint texels, tree instances and detail cells. These optional writes share the same stale check and Undo group. Terrain holes retain their existing content.
