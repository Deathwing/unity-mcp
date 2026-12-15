# Revise and render a Shader Graph

Use `manage_shader_graph` with `get_graph` to retrieve the graph hash, persistent node IDs, typed slot IDs and edges. For a graph with a color output already connected to a Base Color block, the following transaction inserts a One Minus node in the existing connection. Replace the two node IDs and slot numbers with the values from the graph.

```json
{
  "action":"edit_graph",
  "asset":"Assets/Materials/Finish.shadergraph",
  "expectedSha256":"<current graph hash>",
  "operations":[
    {"op":"add_node","type":"OneMinusNode","id":"invert"},
    {"op":"splice_edge","from":{"node":"<color source>","slot":0},
     "to":{"node":"<base color block>","slot":0},"node":"invert","inputSlot":0,"outputSlot":1}
  ]
}
```

Use `dryRun:true` to see the revised graph before writing. The source edge must exist and the inserted input must be available. The edit validates slot compatibility and imports the resulting graph before returning the new hash.

```json
{
  "action":"render_preview",
  "asset":"Assets/Materials/Finish.shadergraph",
  "expectedSha256":"<saved graph hash>",
  "surface":"quad",
  "size":256,
  "properties":{"_Tint":"#3366FF"}
}
```

The preview draws the imported shader with a temporary material under a fixed camera and light. Choose a quad for a flat color pattern or a sphere or cube for a lit surface. The response includes a PNG, the source hash and a rendered pixel hash. Property overrides apply to this render only. A preview needs a graphics-capable Editor and a shader compatible with the active pipeline. Import a parent graph to preview a subgraph's contribution.
