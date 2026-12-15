#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
#if UNITY_MCP_HAS_TILEMAP
using UnityEngine.Tilemaps;
#endif
using Map = System.Collections.Generic.Dictionary<string, object>;

namespace UnityMCP
{
    internal static class TilemapAuthoringTools
    {
        [MCPTool("tilemap_authoring", Description = "Create and paint 2D Tilemaps, inspect collider coverage and test platformer routes in cell coordinates.",
            Details = "Preview an existing Tilemap or create a rectangular XY layer. Paint or erase cells, rectangles and lines with tile assets. Apply a matching planHash as one Undo step. Analyze a bounded region for missing collision setup, gaps and platformer routes through solid tiles for a specified body and jump profile.",
            Tags = new[] { "2d", "level-design", "physics" })]
        [MCPParam("action", EnumValues = new[] { "preview", "apply", "analyze" }, Description = "Default preview.")]
        [MCPParam("target", JsonSchema = ReflectionTools.TargetSchema, Description = "Existing Tilemap scene handle. Use target or create.")]
        [MCPParam("create", Type = "object", Description = "New layer {name,grid?,gridName?,cellSize?:[w,h],collider?}. Supply an existing grid handle or create a Grid with gridName (default '<name> Grid').")]
        [MCPParam("brushes", Type = "array", ItemType = "object", Description = "Ordered {tile,cells|rect|line}. tile is a TileBase asset path or null to erase. cells:[[x,y]], rect:{min:[x,y],size:[w,h]}, line:[[x0,y0],[x1,y1]].")]
        [MCPParam("z", Type = "integer", Description = "Cell Z for edits and analysis (default 0).")]
        [MCPParam("maxChanges", Type = "integer", Description = "Preview up to this many changed cells (default 64, maximum 4096). planHash covers the full edit.")]
        [MCPParam("dryRun", Type = "boolean", Description = "Force preview on an apply request.")]
        [MCPParam("expectedPlanHash", Description = "Required on apply. Repeat the preview's edit parameters.")]
        [MCPParam("region", Type = "object", Description = "Analyze {min:[x,y],size:[w,h]} (1–4096 cells).")]
        [MCPParam("start", Type = "array", ItemType = "integer", Description = "Analyze optional start foot cell [x,y], directly above a solid tile.")]
        [MCPParam("goals", Type = "array", ItemType = "array", Description = "Analyze 1–16 destination foot cells. Requires start.")]
        [MCPParam("profile", Type = "object", Description = "Analyze in cell units: width, height, speed, jumpSpeed, gravity, maxDrop. Defaults .8, 1.8, 4, 6, 12, 4.")]
        internal static object Run(Map args)
        {
#if UNITY_MCP_HAS_TILEMAP
            if (!SceneAuthoringPlan.Stable) return ToolError.NotSupported("Tilemap authoring requires stable Edit mode.");
            try
            {
                string action = ToolRegistry.GetString(args, "action", "preview");
                if (action != "preview" && action != "apply" && action != "analyze") return ToolError.InvalidArgs("Use preview, apply or analyze.");
                if (action == "apply" && ToolRegistry.GetBool(args, "dryRun")) action = "preview";
                if (args.ContainsKey("target") == args.ContainsKey("create")) return ToolError.InvalidArgs("Supply one target or create selector.");
                var existing = args.TryGetValue("target", out var handle);
                var map = existing ? SceneAuthoringPlan.SceneObject(handle).GetComponent<Tilemap>() : null;
                if (existing && map == null) return ToolError.InvalidArgs("target must contain a Tilemap component.");
                var z = SceneAuthoringPlan.Integer(args, "z", 0, -10000, 10000);
                if (action == "analyze")
                {
                    if (map == null || !args.TryGetValue("region", out var rawRegion) || args.ContainsKey("brushes"))
                        return ToolError.InvalidArgs("Analyze requires target and region.");
                    return new Analysis(map, z, Rect(rawRegion), args).Run();
                }
                if (new[] { "region", "start", "goals", "profile" }.Any(args.ContainsKey))
                    return ToolError.InvalidArgs("region, start, goals and profile require analyze.");
                return new Edit(map, z, args).Run(action, args);
            }
            catch (ArgumentException e) { return ToolError.InvalidArgs(e.Message); }
            catch (Exception e) { return ToolError.Make(ToolErrorCodes.ToolException, e.Message); }
#else
            return ToolError.NotSupported("Install the built-in 2D Tilemap module in the selected project.");
#endif
        }

#if UNITY_MCP_HAS_TILEMAP
        const string UndoName = "Author 2D Tilemap";
        static Vector2Int Cell(object raw)
        {
            if (!(raw is List<object> array) || array.Count != 2 || array.Any(n => n is string || !SerializedEdit.TryDouble(n, out var v) ||
                !(Math.Abs(v) <= 100000 && v == Math.Truncate(v)))) throw new ArgumentException("Expected two integer cell coordinates within ±100000.");
            return new Vector2Int(Convert.ToInt32(array[0]), Convert.ToInt32(array[1]));
        }
        static int[] XY(Vector2Int p) => new[] { p.x, p.y };
        static RectInt Rect(object raw)
        {
            var m = SceneAuthoringPlan.Fields(raw, "rectangle", "min", "size");
            if (!m.ContainsKey("min") || !m.ContainsKey("size")) throw new ArgumentException("Rectangle requires min and size.");
            var min = Cell(m["min"]);
            var size = Cell(m["size"]);
            if (size.x <= 0 || size.y <= 0 || (long)size.x * size.y > 4096 || min.x + size.x - 1 > 100000 || min.y + size.y - 1 > 100000)
                throw new ArgumentException("Rectangle requires positive dimensions, at most 4096 cells and coordinates within ±100000.");
            return new RectInt(min, size);
        }
        static Vector3Int At(Vector2Int cell, int z) => new Vector3Int(cell.x, cell.y, z);
        static object TileId(TileBase t)
        {
            if (t == null) return null;
            if (AssetDatabase.TryGetGUIDAndLocalFileIdentifier(t, out var guid, out long fileId))
                return guid + ":" + fileId.ToString(System.Globalization.CultureInfo.InvariantCulture);
            return "scene:" + ToolRegistry.GetObjectId(t);
        }

        sealed class Edit
        {
            Tilemap map;
            readonly Scene scene;
            readonly int z;
            readonly string layerName, gridName;
            readonly Grid grid;
            readonly bool collider;
            readonly Vector3 cellSize = Vector3.one;
            readonly Dictionary<Vector2Int, TileBase> desired = new Dictionary<Vector2Int, TileBase>();
            readonly Map hashes = new Map();
            readonly Dictionary<string, TileBase> palette = new Dictionary<string, TileBase>(StringComparer.Ordinal);
            int visits;
            internal Edit(Tilemap existing, int slice, Map args)
            {
                map = existing;
                z = slice;
                if (map == null)
                {
                    var create = SceneAuthoringPlan.Fields(args["create"], "create", "name", "grid", "gridName", "cellSize", "collider");
                    layerName = SceneAuthoringPlan.Name(ToolRegistry.GetString(create, "name"), "layer name");
                    collider = ToolRegistry.GetBool(create, "collider");
                    if (create.TryGetValue("grid", out var g))
                    {
                        grid = SceneAuthoringPlan.SceneObject(g).GetComponent<Grid>();
                        if (grid == null || create.ContainsKey("cellSize") || create.ContainsKey("gridName"))
                            throw new ArgumentException("grid must select an existing Grid. Only new grids accept cellSize and gridName.");
                        scene = grid.gameObject.scene;
                    }
                    else
                    {
                        scene = SceneManager.GetActiveScene();
                        gridName = SceneAuthoringPlan.Name(ToolRegistry.GetString(create, "gridName", layerName + " Grid"), "grid name");
                        if (create.TryGetValue("cellSize", out var raw))
                        {
                            if (!(raw is List<object> v) || v.Count != 2 || v.Any(n => n is string || !SerializedEdit.TryDouble(n, out var d) || !(d >= .001 && d <= 10000)))
                                throw new ArgumentException("cellSize requires two positive numbers in [.001,10000].");
                            cellSize = new Vector3(Convert.ToSingle(v[0]), Convert.ToSingle(v[1]), 0);
                        }
                        else cellSize = new Vector3(1, 1, 0);
                    }
                    if (!scene.IsValid() || !scene.isLoaded || EditorSceneManager.IsPreviewScene(scene)) throw new ArgumentException("Select a regular loaded scene.");
                    if (SceneAuthoringPlan.ChildNamed(scene, grid == null ? null : grid.transform, grid == null ? gridName : layerName))
                        throw new ArgumentException("A sibling already uses the requested grid or layer name.");
                }
                else scene = map.gameObject.scene;
                var brushes = args.ContainsKey("brushes") ? SceneAuthoringPlan.List(args, "brushes", 1, 128) : new List<object>();
                if (map != null && brushes.Count == 0) throw new ArgumentException("Painting an existing layer requires brushes.");
                foreach (var raw in brushes) Brush(raw);
            }
            void Set(Vector2Int cell, TileBase tile)
            {
                if (++visits > 8192) throw new ArgumentException("Brushes may visit at most 8192 cells per call.");
                desired[cell] = tile;
                if (desired.Count > 4096) throw new ArgumentException("Brushes may touch at most 4096 distinct cells.");
            }
            void Brush(object raw)
            {
                var m = SceneAuthoringPlan.Fields(raw, "brush", "tile", "cells", "rect", "line");
                if (!m.TryGetValue("tile", out var rawTile) || m.Count != 2) throw new ArgumentException("Each brush requires tile and one cells, rect or line shape.");
                TileBase tile = null;
                if (rawTile != null)
                {
                    if (!(rawTile is string path) || !(path.StartsWith("Assets/") || path.StartsWith("Packages/")))
                        throw new ArgumentException("tile must be a TileBase asset path or null to erase.");
                    if (!palette.TryGetValue(path, out tile))
                    {
                        tile = AssetDatabase.LoadAssetAtPath<TileBase>(path);
                        if (tile == null) throw new ArgumentException("No TileBase found at " + path);
                        palette[path] = tile;
                        hashes[path] = AssetDatabase.GetAssetDependencyHash(path).ToString();
                    }
                }
                if (m.ContainsKey("cells")) { foreach (var c in SceneAuthoringPlan.List(m, "cells", 1, 4096)) Set(Cell(c), tile); }
                else if (m.TryGetValue("rect", out var rectangle)) { foreach (var c in Rect(rectangle).allPositionsWithin) Set(c, tile); }
                else
                {
                    var line = SceneAuthoringPlan.List(m, "line", 2, 2);
                    var p = Cell(line[0]); var end = Cell(line[1]);
                    int dx = Math.Abs(end.x - p.x), dy = -Math.Abs(end.y - p.y), err = dx + dy;
                    int sx = Math.Sign(end.x - p.x), sy = Math.Sign(end.y - p.y);
                    while (true)
                    {
                        Set(p, tile);
                        if (p == end) break;
                        int twice = 2 * err;
                        if (twice >= dy) { err += dy; p.x += sx; }
                        if (twice <= dx) { err += dx; p.y += sy; }
                    }
                }
            }
            internal Map Run(string action, Map args)
            {
                var preview = new List<Map>();
                var digest = new List<object>();
                var cells = new List<Vector3Int>();
                var tiles = new List<TileBase>();
                int max = SceneAuthoringPlan.Integer(args, "maxChanges", 64, 0, 4096);
                foreach (var kv in desired.OrderBy(k => k.Key.y).ThenBy(k => k.Key.x))
                {
                    var pos = At(kv.Key, z);
                    var old = map == null ? null : map.GetTile(pos);
                    var row = new Map { ["cell"] = XY(kv.Key), ["before"] = TileId(old), ["after"] = TileId(kv.Value) };
                    digest.Add(row);
                    if (old == kv.Value) continue;
                    if (old != null)
                    {
                        var c = map.GetColor(pos);
                        var matrix = map.GetTransformMatrix(pos);
                        digest.Add(new object[] { (int)map.GetTileFlags(pos), c.r, c.g, c.b, c.a, Enumerable.Range(0, 16).Select(i => matrix[i]).ToArray() });
                    }
                    if (preview.Count < max) preview.Add(row);
                    cells.Add(pos); tiles.Add(kv.Value);
                }
                var result = new Map { ["scene"] = scene.name, ["sceneHandle"] = scene.handle, ["z"] = z,
                    ["tilemapId"] = map == null ? null : ToolRegistry.GetObjectId(map), ["layerName"] = map == null ? layerName : map.name,
                    ["gridId"] = grid == null ? null : ToolRegistry.GetObjectId(grid), ["createGrid"] = gridName,
                    ["createCollider"] = collider, ["newGridCellSize"] = gridName == null ? null : new[] { cellSize.x, cellSize.y },
                    ["assets"] = hashes, ["touched"] = desired.Count, ["changed"] = cells.Count,
                    ["cellDigest"] = SceneAuthoringPlan.Hash(new Map { ["cells"] = digest }) };
                var hash = SceneAuthoringPlan.Hash(result);
                result["changes"] = preview;
                result["changesOmitted"] = cells.Count - preview.Count;
                result["planHash"] = hash;
                result["applied"] = false;
                if (action == "preview") return result;
                if (!Equals(hash, ToolRegistry.GetString(args, "expectedPlanHash")))
                    return ToolError.Make("STALE_PLAN", "Preview this tile edit and pass its current planHash.", extra: result);
                if (map == null || cells.Count > 0) SceneAuthoringPlan.WithUndo(UndoName, () =>
                {
                    if (map == null)
                    {
                        var g = grid;
                        if (g == null)
                        {
                            var root = SceneAuthoringPlan.Create(gridName, scene, null, UndoName);
                            g = Undo.AddComponent<Grid>(root);
                            g.cellSize = cellSize;
                        }
                        var layer = SceneAuthoringPlan.Create(layerName, scene, g.transform, UndoName);
                        map = Undo.AddComponent<Tilemap>(layer);
                        Undo.AddComponent<TilemapRenderer>(layer);
                        if (collider) Undo.AddComponent<TilemapCollider2D>(layer);
                    }
                    if (cells.Count > 0)
                    {
                        Undo.RegisterCompleteObjectUndo(map, UndoName);
                        map.SetTiles(cells.ToArray(), tiles.ToArray());
                        if (PrefabUtility.IsPartOfPrefabInstance(map)) PrefabUtility.RecordPrefabInstancePropertyModifications(map);
                    }
                    EditorSceneManager.MarkSceneDirty(scene);
                });
                result["tilemapId"] = ToolRegistry.GetObjectId(map);
                result["applied"] = true;
                return result;
            }
        }

        sealed class Analysis
        {
            readonly Tilemap map;
            readonly RectInt region;
            readonly int z;
            readonly float width, height, speed, impulse, gravity;
            readonly int maxDrop;
            readonly HashSet<Vector2Int> solid = new HashSet<Vector2Int>(), standing = new HashSet<Vector2Int>();
            readonly Vector2Int? start;
            readonly List<Vector2Int> goals = new List<Vector2Int>();
            int checks;
            bool complete = true;
            internal Analysis(Tilemap map, int z, RectInt region, Map args)
            {
                this.map = map; this.region = region; this.z = z;
                if (map.layoutGrid == null || map.layoutGrid.cellLayout != GridLayout.CellLayout.Rectangle ||
                    map.layoutGrid.cellSwizzle != GridLayout.CellSwizzle.XYZ || map.orientation != Tilemap.Orientation.XY)
                    throw new ArgumentException("Platformer analysis requires a rectangular XY Tilemap with XYZ cell swizzle.");
                var p = args.TryGetValue("profile", out var raw) ? SceneAuthoringPlan.Fields(raw, "profile", "width", "height", "speed", "jumpSpeed", "gravity", "maxDrop") : new Map();
                width = (float)SceneAuthoringPlan.Number(p, "width", .8, .05, 4);
                height = (float)SceneAuthoringPlan.Number(p, "height", 1.8, .05, 8);
                speed = (float)SceneAuthoringPlan.Number(p, "speed", 4, .01, 20);
                impulse = (float)SceneAuthoringPlan.Number(p, "jumpSpeed", 6, 0, 15);
                gravity = (float)SceneAuthoringPlan.Number(p, "gravity", 12, 2, 100);
                maxDrop = SceneAuthoringPlan.Integer(p, "maxDrop", 4, 0, 16);
                if (args.ContainsKey("start") != args.ContainsKey("goals")) throw new ArgumentException("Route analysis requires both start and goals.");
                if (!args.TryGetValue("start", out var from)) return;
                start = Cell(from);
                goals.AddRange(SceneAuthoringPlan.List(args, "goals", 1, 16).Select(Cell));
                if (!region.Contains(start.Value) || goals.Any(g => !region.Contains(g))) throw new ArgumentException("Start and goals must lie inside region.");
            }
            internal Map Run()
            {
                int empty = 0, sprite = 0, painted = 0;
                foreach (var c in region.allPositionsWithin)
                {
                    var pos = At(c, z);
                    if (!map.HasTile(pos)) continue;
                    ++painted;
                    var kind = map.GetColliderType(pos);
                    if (kind == Tile.ColliderType.None) { ++empty; continue; }
                    if (kind == Tile.ColliderType.Sprite)
                    {
                        var visual = map.GetSprite(pos);
                        if (visual == null || visual.GetPhysicsShapeCount() == 0) { ++empty; continue; }
                        ++sprite;
                    }
                    solid.Add(c);
                }
                foreach (var c in region.allPositionsWithin)
                    if (solid.Contains(c + Vector2Int.down) && Clear(c.x + .5f, c.y, c.x + .5f, c.y)) standing.Add(c);
                var collision = new List<string>();
                var collider = map.GetComponent<TilemapCollider2D>();
                if (solid.Count > 0 && collider == null) collision.Add("missing_tilemap_collider");
                if (collider != null)
                {
                    if (!collider.enabled || !collider.gameObject.activeInHierarchy) collision.Add("collider_inactive");
                    if (collider.isTrigger) collision.Add("trigger_only");
                    if (collider.attachedRigidbody != null && !collider.attachedRigidbody.simulated) collision.Add("rigidbody_not_simulated");
                    if (collider.hasTilemapChanges) collision.Add("pending_tilemap_collider_changes");
                }
                if (sprite > 0) collision.Add("sprite_contours_approximated_by_full_cells");
                if (map.layoutGrid.cellGap != Vector3.zero) collision.Add("cell_gaps_ignored_in_route_model");
                var result = new Map { ["paintedCells"] = painted, ["solidCells"] = solid.Count, ["paintedWithoutCollision"] = empty,
                    ["standableCells"] = standing.Count, ["collisionDiagnostics"] = collision, ["tilemapId"] = ToolRegistry.GetObjectId(map),
                    ["cellModel"] = "One Tilemap slice. Solid cells are full rectangles. Movement uses cell units and treats the region boundary as solid." };
                if (start.HasValue) Routes(result);
                return result;
            }
            // Conservatively cover all cells swept by a body between two samples.
            bool Clear(float ax, float ay, float bx, float by, float headMargin = 0)
            {
                const float skin = .0001f;
                int x0 = Mathf.FloorToInt(Mathf.Min(ax, bx) - width / 2 + skin);
                int x1 = Mathf.FloorToInt(Mathf.Max(ax, bx) + width / 2 - skin);
                int y0 = Mathf.FloorToInt(Mathf.Min(ay, by) + skin);
                int y1 = Mathf.FloorToInt(Mathf.Max(ay, by) + height + headMargin - skin);
                if (x0 < region.xMin || x1 >= region.xMax || y0 < region.yMin || y1 >= region.yMax) return false;
                for (int x = x0; x <= x1; ++x)
                    for (int y = y0; y <= y1; ++y)
                        if (solid.Contains(new Vector2Int(x, y))) return false;
                return true;
            }
            string Travel(Vector2Int a, Vector2Int b)
            {
                int dx = Math.Abs(b.x - a.x), dy = b.y - a.y;
                if (dx == 1 && dy <= 0 && -dy <= maxDrop && Clear(a.x + .5f, a.y, b.x + .5f, a.y) &&
                    Clear(b.x + .5f, a.y, b.x + .5f, b.y)) return dy == 0 ? "walk" : "drop";
                if (impulse <= 0 || dy < -maxDrop) return null;
                float d = impulse * impulse - 2 * gravity * dy;
                if (d < 0) return null;
                float t = (impulse + Mathf.Sqrt(d)) / gravity;
                if (dx > speed * t) return null;
                int n = Mathf.CeilToInt((dx + impulse * t + Mathf.Abs(dy)) * 4) + 1;
                float margin = gravity * (t / n) * (t / n) / 8;
                var previous = new Vector2(a.x + .5f, a.y);
                for (int i = 1; i <= n; ++i)
                {
                    if (++checks > 200000) { complete = false; return null; }
                    float fraction = (float)i / n, time = t * fraction;
                    var next = new Vector2(Mathf.Lerp(a.x + .5f, b.x + .5f, fraction),
                        i == n ? b.y : a.y + impulse * time - .5f * gravity * time * time);
                    if (!Clear(previous.x, previous.y, next.x, next.y, margin)) return null;
                    previous = next;
                }
                return "jump";
            }
            void Routes(Map result)
            {
                var found = new Dictionary<Vector2Int, (Vector2Int previous, string motion)>();
                var queue = new Queue<Vector2Int>();
                if (standing.Contains(start.Value)) { found.Add(start.Value, (start.Value, "start")); queue.Enqueue(start.Value); }
                var ordered = standing.OrderBy(n => n.y).ThenBy(n => n.x).ToArray();
                while (queue.Count > 0 && complete && goals.Any(g => !found.ContainsKey(g)))
                {
                    var origin = queue.Dequeue();
                    foreach (var candidate in ordered)
                    {
                        if (++checks > 200000) { complete = false; break; }
                        if (found.ContainsKey(candidate)) continue;
                        string kind = Travel(origin, candidate);
                        if (!complete) break;
                        if (kind == null) continue;
                        found.Add(candidate, (origin, kind)); queue.Enqueue(candidate);
                    }
                }
                var routes = new List<Map>();
                foreach (var goal in goals)
                {
                    var path = new List<Map>();
                    if (found.ContainsKey(goal))
                    {
                        var current = goal;
                        while (current != start.Value)
                        {
                            var move = found[current];
                            path.Add(new Map { ["from"] = XY(move.previous), ["to"] = XY(current), ["motion"] = move.motion });
                            current = move.previous;
                        }
                        path.Reverse();
                    }
                    string status = found.ContainsKey(goal) ? "reachable" : !standing.Contains(start.Value) ? "invalid_start" :
                        !standing.Contains(goal) ? "invalid_goal" : !complete ? "budget_exhausted" : "unreachable";
                    routes.Add(new Map { ["goal"] = XY(goal), ["status"] = status, ["route"] = path });
                }
                result["routes"] = routes;
                result["withinBudget"] = complete;
                result["routeChecks"] = checks;
            }
        }
#endif
    }
}
#endif
