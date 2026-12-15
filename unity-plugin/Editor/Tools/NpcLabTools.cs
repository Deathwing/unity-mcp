#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using UnityEngine.SceneManagement;
#if UNITY_MCP_HAS_AI
using UnityEngine.AI;
#endif
using Map = System.Collections.Generic.Dictionary<string, object>;

namespace UnityMCP
{
    internal static class NpcLabTools
    {
        const int MaxEncounterSteps = 32;

        [MCPTool("npc_lab", ReadOnly = true, Tags = new[] { "navigation", "physics", "ai" },
            Description = "Evaluate an NPC's vision and NavMesh routes, explain its decisions or rehearse an encounter with remembered sightings.")]
        [MCPParam("action", Required = true, EnumValues = new[] { "sense", "route", "decide", "rehearse" })]
        [MCPParam("target", JsonSchema = ReflectionTools.TargetSchema, Description = "Observer scene object; local +Z is forward.")]
        [MCPParam("instanceId", Description = "Alternative observer ID.")]
        [MCPParam("subjectId", Description = "Observed GameObject ID. Its colliders are ignored for sight obstruction.")]
        [MCPParam("destination", JsonSchema = PhysicsTools.Vec3Schema, Description = "World-space point, alternative to subjectId.")]
        [MCPParam("eyeOffset", JsonSchema = PhysicsTools.Vec3Schema, Description = "Observer-local eye position, defaults to object origin.")]
        [MCPParam("aimOffset", JsonSchema = PhysicsTools.Vec3Schema, Description = "Subject-local aim point, defaults to object origin.")]
        [MCPParam("range", Type = "number", Description = "Vision range, default 20.")]
        [MCPParam("fov", Type = "number", Description = "Full 3D vision cone angle, 1–360 degrees, default 120.")]
        [MCPParam("obstacleMask", Type = "integer", Description = "Collider layer mask, default -1. Trigger colliders ignored.")]
        [MCPParam("areaMask", Type = "integer", Description = "Allowed NavMesh area mask, defaults to observer agent or all areas.")]
        [MCPParam("snapDistance", Type = "number", Description = "Maximum distance to sample each endpoint on NavMesh, default 2.")]
        [MCPParam("lastSeen", JsonSchema = PhysicsTools.Vec3Schema, Description = "decide/rehearse: optional initial world point for investigating when sight is lost.")]
        [MCPParam("steps", JsonSchema = "{\"type\":\"array\",\"minItems\":1,\"maxItems\":32,\"items\":{\"oneOf\":[{\"type\":\"object\",\"properties\":{\"destination\":" + PhysicsTools.Vec3Schema + "},\"required\":[\"destination\"],\"additionalProperties\":false},{\"type\":\"object\",\"properties\":{\"subjectId\":{\"type\":\"string\"}},\"required\":[\"subjectId\"],\"additionalProperties\":false}]}}",
            Description = "rehearse: ordered world points or subject IDs to evaluate from the same observer pose.")]
        internal static object Run(Map args)
        {
            try
            {
                var observer = LabInputs.Target(args);
                var action = ToolRegistry.GetString(args,"action");
                if (action == "rehearse") return Rehearse(observer, args);
                var destination = ResolveDestination(observer, args, args, out var subject);
                if (action == "route") return Route(observer, destination, args);
                if (action != "sense" && action != "decide") return ToolError.InvalidArgs("Unknown NPC lab action.");
                Physics.SyncTransforms();
                return Evaluate(observer, subject, destination, args, action == "decide", null);
            }
            catch (ArgumentException e) { return ToolError.InvalidArgs(e.Message); }
        }

        static Vector3 ResolveDestination(GameObject observer, Map input, Map settings, out GameObject subject)
        {
            subject = null;
            if (!input.TryGetValue("subjectId", out var raw)) return LabInputs.Point(input, "destination");
            subject = LabInputs.Id(raw);
            if (!subject || subject.scene != observer.scene || subject == observer || input.ContainsKey("destination"))
                throw new ArgumentException("Select a distinct subject in the observer scene or supply destination.");
            var aimOffset = settings.ContainsKey("aimOffset") ? LabInputs.Point(settings, "aimOffset") : Vector3.zero;
            return subject.transform.TransformPoint(aimOffset);
        }

        static Map Rehearse(GameObject observer, Map args)
        {
            if (args.ContainsKey("subjectId") || args.ContainsKey("destination"))
                throw new ArgumentException("Supply subjectId or destination inside each encounter step.");
            if (!args.TryGetValue("steps", out var raw) || !(raw is List<object> steps) || steps.Count < 1 || steps.Count > MaxEncounterSteps)
                throw new ArgumentException($"steps requires 1–{MaxEncounterSteps} encounter steps.");

            var goals = new List<(GameObject subject, Vector3 destination)>(steps.Count);
            for (int i = 0; i < steps.Count; i++)
            {
                if (!(steps[i] is Map step) || step.Count != 1 || !(step.ContainsKey("subjectId") || step.ContainsKey("destination")))
                    throw new ArgumentException($"steps[{i}] requires exactly one subjectId or destination.");
                try
                {
                    var destination = ResolveDestination(observer, step, args, out var subject);
                    goals.Add((subject, destination));
                }
                catch (ArgumentException e) { throw new ArgumentException($"steps[{i}]: {e.Message}"); }
            }

            Vector3? lastSeen = args.ContainsKey("lastSeen") ? LabInputs.Point(args, "lastSeen") : (Vector3?)null;
            var trace = new List<Map>(steps.Count);
            string previousDecision = null;
            int visibleCount = 0;
            Physics.SyncTransforms();
            for (int i = 0; i < goals.Count; i++)
            {
                var (subject, destination) = goals[i];
                var result = Evaluate(observer, subject, destination, args, true, lastSeen);
                if ((bool)result["visible"])
                {
                    lastSeen = destination;
                    visibleCount++;
                }
                result["step"] = i;
                result["previousDecision"] = previousDecision;
                previousDecision = (string)result["decision"];
                result["lastSeen"] = lastSeen.HasValue ? LabInputs.V(lastSeen.Value) : null;
                trace.Add(result);
            }
            return new Map { ["trace"] = trace, ["stepCount"] = trace.Count, ["visibleCount"] = visibleCount,
                ["finalDecision"] = previousDecision, ["lastSeen"] = lastSeen.HasValue ? LabInputs.V(lastSeen.Value) : null };
        }

        static Map Evaluate(GameObject observer, GameObject subject, Vector3 destination, Map args, bool decide, Vector3? remembered)
        {
            var eye = observer.transform.TransformPoint(args.ContainsKey("eyeOffset") ? LabInputs.Point(args,"eyeOffset") : Vector3.zero);
            var delta = destination - eye;
            float range = (float)SceneAuthoringPlan.Number(args,"range",20,.001,100000);
            float fov = (float)SceneAuthoringPlan.Number(args,"fov",120,1,360);
            float angle = delta.sqrMagnitude == 0 ? 0 : Vector3.Angle(observer.transform.forward, delta);
            int mask = SceneAuthoringPlan.Integer(args,"obstacleMask",-1,int.MinValue,int.MaxValue);
            var hits = new RaycastHit[256];
            int count = delta.sqrMagnitude > 1e-10f ? observer.scene.GetPhysicsScene().Raycast(eye,delta.normalized,hits,delta.magnitude,mask,QueryTriggerInteraction.Ignore) : 0;
            var blocker = hits.Take(count).Where(hit => hit.collider && !hit.collider.transform.IsChildOf(observer.transform) &&
                (!subject || !hit.collider.transform.IsChildOf(subject.transform))).OrderBy(hit => hit.distance).FirstOrDefault();
            bool withinRange = delta.magnitude <= range, withinCone = angle <= fov/2;
            bool saturated = count == hits.Length;
            bool visible = withinRange && withinCone && !blocker.collider && !saturated;
            var result = new Map { ["observerId"] = ToolRegistry.GetObjectId(observer), ["eye"] = LabInputs.V(eye), ["aim"] = LabInputs.V(destination),
                ["distance"] = delta.magnitude, ["angleDegrees"] = angle, ["withinRange"] = withinRange, ["withinCone"] = withinCone,
                ["blockerId"] = blocker.collider ? ToolRegistry.GetObjectId(blocker.collider.gameObject) : null,
                ["raycastSaturated"] = saturated, ["visible"] = visible };
            if (!decide) return result;

            var trace = new List<string>();
            if (!withinRange) trace.Add("outside_range");
            if (!withinCone) trace.Add("outside_cone");
            if (blocker.collider) trace.Add("solid_occluder");
            if (saturated) trace.Add("raycast_capacity");
            if (visible) trace.Add("visible_subject");
            string intent = visible ? "follow" : (remembered.HasValue || args.ContainsKey("lastSeen")) ? "investigate" : "patrol";
            string decision = intent;
            if (intent != "patrol")
            {
                var goal = visible ? destination : remembered ?? LabInputs.Point(args,"lastSeen");
                var route = Route(observer, goal, args);
                result["route"] = route;
                trace.Add((string)route["status"]);
                if (!Equals(route["status"],"PathComplete")) decision = "observe";
            }
            else trace.Add("no_last_seen_point");
            result["intent"] = intent;
            result["decision"] = decision;
            result["trace"] = trace;
            return result;
        }

        static Map Route(GameObject observer, Vector3 destination, Map args)
        {
            var result = new Map { ["requestedStart"] = LabInputs.V(observer.transform.position), ["requestedGoal"] = LabInputs.V(destination) };
#if UNITY_MCP_HAS_AI
            var agent = observer.GetComponent<NavMeshAgent>();
            int mask = SceneAuthoringPlan.Integer(args,"areaMask",agent ? agent.areaMask : NavMesh.AllAreas,int.MinValue,int.MaxValue);
            float snap = (float)SceneAuthoringPlan.Number(args,"snapDistance",2,.001,100);
            if (!agent && NavMesh.GetSettingsCount() == 0) { result["status"] = "no_agent_settings"; return result; }
            var filter = new NavMeshQueryFilter { agentTypeID = agent ? agent.agentTypeID : NavMesh.GetSettingsByIndex(0).agentTypeID, areaMask = mask };
            if (agent) for (int i = 0; i < 32; i++) filter.SetAreaCost(i,agent.GetAreaCost(i));
            return QueryPath(observer.transform.position, destination, filter, snap);
#else
            result["status"] = "navigation_module_unavailable";
            return result;
#endif
        }

#if UNITY_MCP_HAS_AI
        internal static Map QueryPath(Vector3 origin, Vector3 destination, NavMeshQueryFilter filter, float snap)
        {
            var result = new Map { ["requestedStart"] = LabInputs.V(origin), ["requestedGoal"] = LabInputs.V(destination),
                ["agentTypeId"] = filter.agentTypeID };
            if (!NavMesh.SamplePosition(origin,out var start,snap,filter)) { result["status"] = "start_off_mesh"; return result; }
            if (!NavMesh.SamplePosition(destination,out var end,snap,filter)) { result["status"] = "goal_off_mesh"; return result; }
            var path = new NavMeshPath();
            bool found = NavMesh.CalculatePath(start.position,end.position,filter,path);
            var corners = path.corners;
            float length = 0;
            for (int i=1;i<corners.Length;i++) length += Vector3.Distance(corners[i-1],corners[i]);
            result["status"] = found ? path.status.ToString() : "PathInvalid";
            result["start"] = LabInputs.V(start.position); result["goal"] = LabInputs.V(end.position);
            result["corners"] = corners.Take(1024).Select(LabInputs.V).ToList(); result["cornerCount"] = corners.Length; result["length"] = length;
            return result;
        }
#endif
    }
}
#endif
