#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using UnityEngine;
using UnityEngine.SceneManagement;
using Map = System.Collections.Generic.Dictionary<string, object>;

namespace UnityMCP
{
    internal static class PhysicsLabTools
    {
        [MCPTool("physics_lab", Tags = new[] { "physics", "simulation", "vehicle" },
            Description = "Plan and run bounded drop, spring-joint, joint-breakage and four-point vehicle suspension trials in a temporary local physics scene.",
            Details = "plan validates the trial in Edit mode. simulate requires Play mode and steps only a temporary isolated PhysX scene. No gameplay scripts or selected scene objects are cloned. Returns sampled motion, contact, joint-extension and travel measurements.")]
        [MCPParam("action", Required = true, EnumValues = new[] { "plan", "simulate" })]
        [MCPParam("trial", Required = true, EnumValues = new[] { "drop", "joint", "breakage", "vehicle" })]
        [MCPParam("shape", EnumValues = new[] { "box", "sphere", "capsule" }, Description = "drop or joint body shape, default box.")]
        [MCPParam("mass", Type = "number", Description = "Body mass in kg, default 1 (vehicle 1200).")]
        [MCPParam("height", Type = "number", Description = "Initial body center height in m, default 3 (vehicle 0.9).")]
        [MCPParam("steps", Type = "integer", Description = "1–600 fixed simulation steps, default 120.")]
        [MCPParam("dt", Type = "number", Description = "Time per step, 0.001–0.04 s, default 0.02.")]
        [MCPParam("sampleEvery", Type = "integer", Description = "Sample every N steps, default 10, always including endpoints.")]
        [MCPParam("spring", Type = "number", Description = "Spring rate in N/m, default 80 (vehicle 18000 per wheel).")]
        [MCPParam("damper", Type = "number", Description = "Damping in N·s/m, default 8 (vehicle 1800 per wheel).")]
        [MCPParam("breakForce", Type = "number", Description = "breakage: fixed joint force limit in N, default 50.")]
        [MCPParam("load", Type = "number", Description = "breakage: constant horizontal load in N, default 100.")]
        [MCPParam("drive", Type = "number", Description = "vehicle: forward force distributed across grounded wheels, -10000 to 10000 N.")]
        internal static object Run(Map args)
        {
            try
            {
                string trial = ToolRegistry.GetString(args,"trial"), shape = ToolRegistry.GetString(args,"shape","box");
                if (trial != "drop" && trial != "joint" && trial != "vehicle" && trial != "breakage") return ToolError.InvalidArgs("Select a physics trial.");
                if (shape != "box" && shape != "sphere" && shape != "capsule") return ToolError.InvalidArgs("Unsupported body shape.");
                if (trial == "vehicle" && shape != "box") return ToolError.InvalidArgs("The vehicle uses a box chassis.");
                var spec = new Trial { Kind = trial, Shape = shape,
                    Mass = Number(args,"mass",trial == "vehicle" ? 1200 : 1,.01f,10000),
                    Height = Number(args,"height",trial == "vehicle" ? .9f : 3,.55f,100),
                    Steps = SceneAuthoringPlan.Integer(args,"steps",120,1,600), Dt = Number(args,"dt",.02f,.001f,.04f),
                    Stride = SceneAuthoringPlan.Integer(args,"sampleEvery",10,1,600),
                    Spring = Number(args,"spring",trial == "vehicle" ? 18000 : 80,0,100000),
                    Damper = Number(args,"damper",trial == "vehicle" ? 1800 : 8,0,10000),
                    Drive = Number(args,"drive",0,-10000,10000) };
                var plan = new Map { ["trial"] = trial, ["shape"] = shape, ["mass"] = spec.Mass, ["height"] = spec.Height, ["steps"] = spec.Steps,
                    ["dt"] = spec.Dt, ["seconds"] = spec.Steps*spec.Dt, ["gravity"] = LabInputs.V(Physics.gravity),
                    ["spring"] = spec.Spring, ["damper"] = spec.Damper, ["drive"] = spec.Drive, ["sampleEvery"] = spec.Stride };
                if (trial == "breakage")
                {
                    spec.BreakForce = Number(args,"breakForce",50,.001f,1000000);
                    spec.Load = Number(args,"load",100,0,1000000);
                    plan["breakForce"] = spec.BreakForce;
                    plan["load"] = spec.Load;
                    plan["gravity"] = LabInputs.V(Vector3.zero);
                }
                switch (ToolRegistry.GetString(args,"action"))
                {
                    case "plan": return plan;
                    case "simulate":
                        if (!Application.isPlaying) return ToolError.NotSupported("Enter Play mode to create an isolated local physics scene.");
                        return Simulate(spec,plan);
                    default: return ToolError.InvalidArgs("Use plan or simulate.");
                }
            }
            catch (ArgumentException e) { return ToolError.InvalidArgs(e.Message); }
        }
        static float Number(Map a,string key,float fallback,float min,float max) => (float)SceneAuthoringPlan.Number(a,key,fallback,min,max);
        sealed class Trial { internal string Kind,Shape; internal float Mass,Height,Dt,Spring,Damper,Drive,BreakForce,Load; internal int Steps,Stride; }

        static async Task<object> Simulate(Trial spec, Map report)
        {
            var scene = SceneManager.CreateScene("MCP physics lab "+Guid.NewGuid().ToString("N"), new CreateSceneParameters(LocalPhysicsMode.Physics3D));
            try
            {
                GameObject New(string name, Vector3 position)
                {
                    var go = new GameObject(name);
                    SceneManager.MoveGameObjectToScene(go,scene);
                    go.transform.position = position;
                    return go;
                }
                var physics = scene.GetPhysicsScene();
                var ground = New("Trial floor", Vector3.down*.5f);
                ground.AddComponent<BoxCollider>().size = new Vector3(1000,1,1000);
                var goBody = New("Trial body",Vector3.up*spec.Height);
                Collider collider;
                if (spec.Shape == "sphere") collider = goBody.AddComponent<SphereCollider>();
                else if (spec.Shape == "capsule")
                {
                    var capsule = goBody.AddComponent<CapsuleCollider>();
                    capsule.height = 1; capsule.radius = .3f; collider = capsule;
                }
                else
                {
                    var box = goBody.AddComponent<BoxCollider>();
                    box.size = spec.Kind == "vehicle" ? new Vector3(1.6f,.4f,3.2f) : Vector3.one;
                    collider = box;
                }
                var body = goBody.AddComponent<Rigidbody>();
                body.mass = spec.Mass;
                if (spec.Kind == "breakage")
                    return MeasureBreakage(physics,body,spec.BreakForce,spec.Load,spec.Steps,spec.Dt,spec.Stride,report);
                var anchor = new Vector3(.75f,spec.Height+1.5f,0);
                if (spec.Kind == "joint")
                {
                    var joint = goBody.AddComponent<SpringJoint>();
                    joint.autoConfigureConnectedAnchor = false;
                    joint.connectedAnchor = anchor;
                    joint.anchor = Vector3.zero;
                    joint.maxDistance = 1; joint.spring = spec.Spring; joint.damper = spec.Damper;
                }
                var samples = new List<Map>();
                Vector3 start = body.position;
                float minHeight = start.y, peakSpeed = 0, maxExtension = 0;
                int firstContact = -1;
                Physics.SyncTransforms();
                for (int step=0; step<=spec.Steps; step++)
                {
                    float speed = Velocity(body).magnitude;
                    minHeight = Mathf.Min(minHeight,body.position.y);
                    peakSpeed = Mathf.Max(peakSpeed,speed);
                    float extension = spec.Kind == "joint" ? Mathf.Max(0,Vector3.Distance(body.position,anchor)-1) : 0;
                    maxExtension = Mathf.Max(maxExtension,extension);
                    int wheels = 0;
                    if (spec.Kind == "vehicle") wheels = Suspension(physics,body,ground,spec,step<spec.Steps);
                    float floorGap = collider.bounds.min.y;
                    if (firstContact < 0 && (floorGap <= Physics.defaultContactOffset || wheels > 0)) firstContact = step;
                    if (step % spec.Stride == 0 || step == spec.Steps)
                    {
                        var row = new Map { ["step"] = step, ["seconds"] = step*spec.Dt, ["position"] = LabInputs.V(body.position),
                            ["velocity"] = LabInputs.V(Velocity(body)), ["floorGap"] = floorGap };
                        if (spec.Kind == "vehicle") row["groundedWheels"] = wheels;
                        if (spec.Kind == "joint") row["extension"] = extension;
                        samples.Add(row);
                    }
                    if (step<spec.Steps) physics.Simulate(spec.Dt);
                }
                report["isolated"] = true; report["samples"] = samples; report["minHeight"] = minHeight; report["peakSpeed"] = peakSpeed;
                report["firstSupportStep"] = firstContact; report["displacement"] = LabInputs.V(body.position-start);
                if (spec.Kind == "joint") report["maxExtension"] = maxExtension;
                return report;
            }
            finally
            {
                var operation = SceneManager.UnloadSceneAsync(scene);
                while (operation != null && !operation.isDone) await Task.Delay(1);
            }
        }

        internal static Map MeasureBreakage(PhysicsScene scene, Rigidbody body, float breakForce, float load,
            int steps, float dt, int stride, Map report)
        {
            Vector3 start = body.position;
            body.useGravity = false;
            var joint = body.gameObject.AddComponent<FixedJoint>();
            joint.autoConfigureConnectedAnchor = false;
            joint.anchor = Vector3.zero;
            joint.connectedAnchor = start;
            joint.breakForce = breakForce;
            Physics.SyncTransforms();

            const float releaseDistance = .001f;
            int firstReleaseStep = -1;
            float maxTravel = 0;
            var samples = new List<Map>();
            for (int step = 0; step <= steps; step++)
            {
                float travel = body.position.x - start.x;
                maxTravel = Mathf.Max(maxTravel,travel);
                if (travel > releaseDistance && firstReleaseStep < 0) firstReleaseStep = step;
                if (step % stride == 0 || step == steps)
                    samples.Add(new Map { ["step"] = step, ["seconds"] = step * dt, ["travel"] = travel,
                        ["position"] = LabInputs.V(body.position), ["velocity"] = LabInputs.V(Velocity(body)) });
                if (step == steps) break;
                body.AddForce(Vector3.right * load, ForceMode.Force);
                scene.Simulate(dt);
            }
            report["isolated"] = true;
            report["samples"] = samples;
            report["releaseObserved"] = firstReleaseStep >= 0;
            report["firstReleaseStep"] = firstReleaseStep;
            report["releaseDistance"] = releaseDistance;
            report["maxTravel"] = maxTravel;
            return report;
        }

        static int Suspension(PhysicsScene scene,Rigidbody body,GameObject ground,Trial spec,bool apply)
        {
            int contacts = 0;
            var up = body.transform.up;
            for (int side=-1;side<=1;side+=2)
                for (int axle=-1;axle<=1;axle+=2)
                {
                    var wheel = body.transform.TransformPoint(new Vector3(side*.7f,-.21f,axle*1.25f));
                    if (!scene.Raycast(wheel,-up,out var hit,.8f,~0,QueryTriggerInteraction.Ignore) || hit.collider.gameObject != ground) continue;
                    contacts++;
                    if (!apply) continue;
                    var velocity = body.GetPointVelocity(wheel);
                    float load = Mathf.Max(0,(.8f-hit.distance)*spec.Spring-Vector3.Dot(velocity,up)*spec.Damper);
                    body.AddForceAtPosition(up*load,wheel);
                    body.AddForceAtPosition(Vector3.ProjectOnPlane(body.transform.forward,hit.normal).normalized*Mathf.Clamp(spec.Drive/4,-load,load),wheel);
                }
            return contacts;
        }
        static Vector3 Velocity(Rigidbody body)
        {
#if UNITY_6000_0_OR_NEWER
            return body.linearVelocity;
#else
            return body.velocity;
#endif
        }
    }
}
#endif
