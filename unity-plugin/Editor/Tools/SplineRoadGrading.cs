#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using UnityEditor;
using UnityEngine;
using UnityEngine.SceneManagement;
using A = UnityMCP.GraphAuthoringApi;
using Plan = UnityMCP.SceneAuthoringPlan;
using Map = System.Collections.Generic.Dictionary<string, object>;

namespace UnityMCP
{
    internal static partial class SplineRoadTools
    {
        sealed class Grading
        {
#if UNITY_MCP_HAS_TERRAIN
            public readonly Map Report;
            public readonly bool FitsLimits;
            public bool Changed => changes > 0 || surface.Changed;
            readonly CorridorSurface surface;
            readonly TerrainData data;
            readonly int left, bottom;
            readonly float[,] heights;
            readonly int changes;

            public Grading(object settings, Scene scene, List<Frame> path, Vector3 origin, float width)
            {
                var args = Plan.Fields(settings, "grading", "terrainId", "shoulder", "clearance", "maxCut", "maxFill",
                    "paintLayer", "clearTrees", "clearDetails");
                var go = args.TryGetValue("terrainId", out var id) ? LabInputs.Id(id) : null;
                var terrain = go ? go.GetComponent<Terrain>() : null;
                A.Require(terrain && terrain.gameObject.scene == scene && terrain.terrainData &&
                    terrain.transform.rotation == Quaternion.identity && terrain.transform.lossyScale == Vector3.one,
                    "grading.terrainId must select a unit-scale, axis-aligned Terrain in the road scene.");
                data = terrain.terrainData;
                A.Require(!Resources.FindObjectsOfTypeAll<Terrain>().Any(other => other != terrain && other.gameObject.scene.IsValid() &&
                    other.terrainData == data), "The selected TerrainData is shared with another loaded terrain. Make a separate copy first.");
                var size = data.size;
                var boundsOrigin = terrain.transform.position;
                var local = origin - boundsOrigin;
                float shoulder = (float)Plan.Number(args, "shoulder", 2, 0, 32);
                float clearance = (float)Plan.Number(args, "clearance", .1, 0, 5);
                float cutLimit = (float)Plan.Number(args, "maxCut", 10, 0, 500);
                float fillLimit = (float)Plan.Number(args, "maxFill", 10, 0, 500);
                float halfWidth = width / 2, radius = halfWidth + shoulder;
                float dx = size.x / (data.heightmapResolution - 1), dz = size.z / (data.heightmapResolution - 1);
                A.Require(dx > 0 && dz > 0 && size.y > 0, "Invalid terrain dimensions.");
                float minX = path.Min(f => f.P.x) + local.x - radius, maxX = path.Max(f => f.P.x) + local.x + radius;
                float minZ = path.Min(f => f.P.z) + local.z - radius, maxZ = path.Max(f => f.P.z) + local.z + radius;
                A.Require(minX >= 0 && minZ >= 0 && maxX <= size.x && maxZ <= size.z,
                    "Select a terrain containing the full road corridor and shoulders, including its end caps.");
                left = Mathf.CeilToInt(minX / dx);
                bottom = Mathf.CeilToInt(minZ / dz);
                int columns = Mathf.FloorToInt(maxX / dx) - left + 1, rows = Mathf.FloorToInt(maxZ / dz) - bottom + 1;
                A.Require(columns > 0 && rows > 0 && (long)columns * rows <= 262144,
                    "Grading requires a heightmap window of 1–262144 samples. Shorten the corridor or use a coarser terrain.");
                heights = data.GetHeights(left, bottom, columns, rows);
                string before = Fingerprint(heights);
                // Rasterize each segment's local window, retaining the closest centerline at seams.
                var nearest = new float[rows, columns];
                var target = new float[rows, columns];
                var spread = new float[rows, columns];
                for (int z = 0; z < rows; z++)
                    for (int x = 0; x < columns; x++) nearest[z,x] = float.PositiveInfinity;
                long visits = 0;
                for (int i = 1; i < path.Count; i++)
                {
                    var a = path[i-1]; var b = path[i];
                    var p = a.P + local; var q = b.P + local;
                    var segment = new Vector2(q.x - p.x, q.z - p.z);
                    int x0 = Mathf.Max(left, Mathf.CeilToInt((Mathf.Min(p.x,q.x)-radius)/dx));
                    int x1 = Mathf.Min(left+columns-1, Mathf.FloorToInt((Mathf.Max(p.x,q.x)+radius)/dx));
                    int z0 = Mathf.Max(bottom, Mathf.CeilToInt((Mathf.Min(p.z,q.z)-radius)/dz));
                    int z1 = Mathf.Min(bottom+rows-1, Mathf.FloorToInt((Mathf.Max(p.z,q.z)+radius)/dz));
                    visits += Math.Max(0,x1-x0+1) * (long)Math.Max(0,z1-z0+1);
                    A.Require(visits <= 4000000, "Road corridor exceeds the grading work limit. Shorten the road or reduce its width.");
                    for (int iz = z0; iz <= z1; iz++)
                    for (int ix = x0; ix <= x1; ix++)
                    {
                        var offset = new Vector2(ix*dx-p.x, iz*dz-p.z);
                        float t = Mathf.Clamp01(Vector2.Dot(offset,segment)/segment.sqrMagnitude);
                        var lateral = offset - segment*t;
                        var right = Vector3.Lerp(a.R,b.R,t);
                        float horizontal = new Vector2(right.x,right.z).magnitude;
                        float deckRadius = halfWidth * horizontal;
                        float distance = lateral.magnitude;
                        int z = iz-bottom, x = ix-left;
                        if (distance > deckRadius+shoulder || distance >= nearest[z,x]) continue;
                        nearest[z,x] = distance;
                        float across = Vector2.Dot(lateral,new Vector2(right.x,right.z)) / (horizontal*horizontal);
                        target[z,x] = Mathf.Lerp(p.y,q.y,t) + Mathf.Clamp(across,-halfWidth,halfWidth)*right.y - clearance;
                        spread[z,x] = Mathf.Max(0, distance-deckRadius);
                    }
                }
                int visited = 0, outsideRange = 0;
                double cutVolume = 0, fillVolume = 0;
                float maxCut = 0, maxFill = 0;
                for (int z = 0; z < rows; z++)
                for (int x = 0; x < columns; x++)
                {
                    if (float.IsInfinity(nearest[z,x])) continue;
                    visited++;
                    float current = heights[z,x]*size.y;
                    // A 1:1 batter permits existing ground inside the shoulder envelope.
                    // Repeated grading converges immediately, even at the edge of a bank.
                    float next = Mathf.Clamp(current, target[z,x]-spread[z,x], target[z,x]+spread[z,x]);
                    if (next < 0 || next > size.y) outsideRange++;
                    float delta = next-current;
                    if (Mathf.Abs(delta) <= size.y/32766f) continue;
                    changes++;
                    heights[z,x] = Mathf.Clamp01(next/size.y);
                    maxCut = Mathf.Max(maxCut,-delta);
                    maxFill = Mathf.Max(maxFill,delta);
                    cutVolume += Mathf.Max(0,-delta)*dx*dz;
                    fillVolume += Mathf.Max(0,delta)*dx*dz;
                }
                A.Require(visited > 0, "The terrain grid has no samples inside this corridor.");
                FitsLimits = outsideRange == 0 && maxCut <= cutLimit && maxFill <= fillLimit;
                surface = new CorridorSurface(args,data,path,local,halfWidth,shoulder,new Rect(minX,minZ,maxX-minX,maxZ-minZ));
                Report = new Map {
                    ["terrainId"]=ToolRegistry.GetObjectId(terrain), ["dataId"]=ToolRegistry.GetObjectId(data),
                    ["terrainOrigin"]=V(boundsOrigin), ["terrainSize"]=V(size), ["resolution"]=data.heightmapResolution,
                    ["window"]=new[]{left,bottom,columns,rows}, ["sampleSpacing"]=new[]{dx,dz}, ["beforeHash"]=before,
                    ["afterHash"]=Fingerprint(heights), ["corridorSamples"]=visited, ["changedSamples"]=changes,
                    ["estimatedCutVolume"]=cutVolume, ["estimatedFillVolume"]=fillVolume, ["maxCut"]=maxCut, ["maxFill"]=maxFill,
                    ["maxCutLimit"]=cutLimit, ["maxFillLimit"]=fillLimit, ["shoulder"]=shoulder, ["clearance"]=clearance,
                    ["outsideHeightRange"]=outsideRange, ["withinLimits"]=FitsLimits, ["surface"]=surface.Report };
            }

            internal static string Fingerprint(Array samples)
            {
                var bytes = new byte[Buffer.ByteLength(samples)];
                Buffer.BlockCopy(samples, 0, bytes, 0, bytes.Length);
                using (var sha = SHA256.Create()) return BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", "").ToLowerInvariant();
            }

            public void Apply()
            {
                if (!Changed) return;
                Undo.RegisterCompleteObjectUndo(surface.UndoTargets, Label);
                if (changes > 0) data.SetHeights(left, bottom, heights);
                surface.Apply();
                EditorUtility.SetDirty(data);
            }
#else
            public Map Report => null;
            public bool FitsLimits => false;
            public bool Changed => false;
            public Grading(object settings, Scene scene, List<Frame> path, Vector3 origin, float width)
                => throw new ArgumentException("Road grading requires com.unity.modules.terrain.");
            public void Apply() { }
#endif
        }
    }
}
#endif
