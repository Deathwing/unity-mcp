#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using A=UnityMCP.GraphAuthoringApi;
#if UNITY_6000_0_OR_NEWER
using PM=UnityEngine.PhysicsMaterial;
#else
using PM=UnityEngine.PhysicMaterial;
#endif
namespace UnityMCP
{
    internal static partial class PhysicsTools
    {
        private static readonly string[] AdvancedPhysicsActions={"sphere_cast","box_cast","capsule_cast","create_material","set_material","assign_material","add_joint","configure_joint","get_joints","apply_force","simulate_validation"};
        private static readonly string[] JointFields={"anchor","axis","autoConfigureConnectedAnchor","connectedAnchor","breakForce","breakTorque","enableCollision","enablePreprocessing","massScale","connectedMassScale","spring","damper","minDistance","maxDistance","tolerance","motor","useMotor","limits","useLimits","useSpring","swingAxis","twistLimitSpring","lowTwistLimit","highTwistLimit","swingLimitSpring","swing1Limit","swing2Limit","enableProjection","projectionDistance","projectionAngle","secondaryAxis","xMotion","yMotion","zMotion","angularXMotion","angularYMotion","angularZMotion","linearLimitSpring","linearLimit","angularXLimitSpring","lowAngularXLimit","highAngularXLimit","angularYZLimitSpring","angularYLimit","angularZLimit","targetPosition","targetVelocity","xDrive","yDrive","zDrive","targetAngularVelocity","rotationDriveMode","angularXDrive","angularYZDrive","slerpDrive","configuredInWorldSpace","swapBodies","projectionMode"};
        private static float Number(Dictionary<string,object> a,string k,float fallback)=>a.ContainsKey(k)?(float)A.ConvertValue(a[k],typeof(float)):fallback;
        private static Vector3 Vector(Dictionary<string,object> a,string k,Vector3 fallback){if(!a.ContainsKey(k))return fallback;A.Require(TryVec(a,k,out var value,out var error),error!=null?error["error"].ToString():"Invalid vector.");A.Require(!float.IsNaN(value.x)&&!float.IsInfinity(value.x)&&!float.IsNaN(value.y)&&!float.IsInfinity(value.y)&&!float.IsNaN(value.z)&&!float.IsInfinity(value.z),"Vectors must be finite.");return value;}
        private static object AdvancedPhysics(Dictionary<string,object> a)
        {
            try {
                var action=A.Str(a,"action");if(action.EndsWith("_cast"))return ShapeCast(a,action);if(action=="simulate_validation")return ValidateSimulation(a);
                if(action=="create_material"||action=="set_material")return Material(a,action);
                var go=ToolRegistry.FindGameObject(a);A.Require(go!=null,"Target not found.");
                if(action=="assign_material") {var material=(PM)A.ConvertValue(A.Str(a,"assetPath"),typeof(PM));var colliders=go.GetComponentsInChildren<Collider>(true);A.Require(colliders.Length>0,"No colliders found.");var gate=MutationGate.Check(a,action,"assign physics material",false);if(gate!=null)return gate;Undo.RecordObjects(colliders,"Assign physics material");foreach(var collider in colliders)collider.sharedMaterial=material;return new Dictionary<string,object>{{"assigned",colliders.Length}};}
                if(action=="get_joints")return new Dictionary<string,object>{{"joints",go.GetComponents<Joint>().Select((j,i)=>(object)DescribeJoint(j,i)).ToList()}};
                if(action=="apply_force") {A.Require(Application.isPlaying,"Forces require play mode.");var body=go.GetComponent<Rigidbody>();A.Require(body!=null&&!body.isKinematic,"Target needs dynamic Rigidbody.");var force=Vector(a,"force",Vector3.zero);A.Require(a.ContainsKey("force")&&force.magnitude<=1e8,"force required; maximum magnitude 1e8.");var mode=a.ContainsKey("forceMode")?(ForceMode)A.ConvertValue(a["forceMode"],typeof(ForceMode)):ForceMode.Force;var at=a.ContainsKey("position");var point=Vector(a,"position",Vector3.zero);A.Require(!at||!ToolRegistry.GetBool(a,"torque"),"Torque cannot specify position.");var gate=MutationGate.Check(a,action,"apply runtime force",false);if(gate!=null)return gate;if(ToolRegistry.GetBool(a,"torque"))body.AddTorque(force,mode);else if(at)body.AddForceAtPosition(force,point,mode);else body.AddForce(force,mode);return new Dictionary<string,object>{{"applied",true}};}
                var joint=go.GetComponents<Joint>().ElementAtOrDefault(a.ContainsKey("jointIndex")?(int)A.ConvertValue(a["jointIndex"],typeof(int)):0);Type type;
                if(action=="add_joint") {var name=A.Str(a,"jointType");A.Require(new[]{"FixedJoint","HingeJoint","SpringJoint","CharacterJoint","ConfigurableJoint"}.Contains(name),"Unsupported jointType.");type=typeof(Joint).Assembly.GetType("UnityEngine."+name);A.Require(go.GetComponent<Rigidbody>()!=null,"Add a Rigidbody first.");}else {A.Require(action=="configure_joint"&&joint!=null,"Joint index not found.");type=joint.GetType();}
                var values=new Dictionary<string,object>();if(a.TryGetValue("properties",out var raw))foreach(var kv in A.Obj(raw)){A.Require(JointFields.Contains(kv.Key),"Unsupported joint field: "+kv.Key);var property=type.GetProperty(kv.Key);A.Require(property!=null&&property.CanWrite,"Field unavailable on "+type.Name);values.Add(kv.Key,JointValue(kv.Value,property.PropertyType));}
                if(a.ContainsKey("connectedBody")) {Rigidbody connected=null;if(a["connectedBody"]!=null){var other=ToolRegistry.FindGameObject(new Dictionary<string,object>{{"target",a["connectedBody"]}});connected=other==null?null:other.GetComponent<Rigidbody>();A.Require(connected!=null&&connected.gameObject!=go,"connectedBody needs a different Rigidbody.");}values.Add("connectedBody",connected);}
                foreach(var k in new[]{"massScale","connectedMassScale","spring","damper","minDistance","maxDistance","tolerance","projectionDistance","projectionAngle"})if(values.TryGetValue(k,out var n)&&n is float number)A.Require(number>=0,"Joint setting must be nonnegative: "+k);
                var mutation=MutationGate.Check(a,action,action+" "+type.Name,false);if(mutation!=null)return mutation;if(action=="add_joint")joint=(Joint)Undo.AddComponent(go,type);Undo.RecordObject(joint,"Configure physics joint");foreach(var kv in values)type.GetProperty(kv.Key).SetValue(joint,kv.Value);EditorUtility.SetDirty(joint);return DescribeJoint(joint,Array.IndexOf(go.GetComponents<Joint>(),joint));
            }catch(Exception ex){return ToolError.InvalidArgs("Physics: "+ex.Message);}
        }
        private static object JointValue(object value,Type type) {if(type.IsValueType&&!type.IsPrimitive&&!type.IsEnum&&type.Namespace=="UnityEngine"&&type!=typeof(Vector3)){var result=Activator.CreateInstance(type);foreach(var kv in A.Obj(value))A.Set(result,kv.Key,kv.Value);return result;}return A.ConvertValue(value,type);}
        private static object DescribeJoint(Joint joint,int index)=>new Dictionary<string,object>{{"index",index},{"type",joint.GetType().Name},{"connectedBody",joint.connectedBody==null?null:ObjectRefResolver.Describe(joint.connectedBody)},{"properties",JointFields.Where(k=>joint.GetType().GetProperty(k)!=null).ToDictionary(k=>k,k=>A.JsonValue(A.Get(joint,k)))}};
        private static object Material(Dictionary<string,object> a,string action)
        {
            var create=action=="create_material";PM material=null;string path;
            if(create){A.Require(AuthoringAssets.TryResolveNewAssetPath(A.Str(a,"path"),".physicMaterial","path",out path,out var error),error!=null?error["error"].ToString():"Invalid path.");A.Require(!AuthoringAssets.Exists(path),"Asset already exists.");}
            else {A.Require(ProjectPathResolver.TryResolveExistingFileForWrite(A.Str(a,"assetPath"),out _,out path,out _,out var why),why);material=AssetDatabase.LoadAssetAtPath<PM>(path);A.Require(material!=null,"Physics material not found.");}
            var edits=new Dictionary<string,object>();if(a.TryGetValue("properties",out var raw))foreach(var kv in A.Obj(raw)){A.Require(new[]{"dynamicFriction","staticFriction","bounciness","frictionCombine","bounceCombine"}.Contains(kv.Key),"Unsupported material field.");var value=A.ConvertValue(kv.Value,typeof(PM).GetProperty(kv.Key).PropertyType);if(value is float n)A.Require(n>=0&&(kv.Key!="bounciness"||n<=1),"Friction must be nonnegative, bounciness 0–1.");edits.Add(kv.Key,value);}
            var gate=MutationGate.Check(a,action,action+" "+path,false);if(gate!=null)return gate;
            if(create){A.Require(AuthoringAssets.EnsureParentFolders(path,out var why),why);material=new PM(System.IO.Path.GetFileNameWithoutExtension(path));AssetDatabase.CreateAsset(material,path);}foreach(var kv in edits)typeof(PM).GetProperty(kv.Key).SetValue(material,kv.Value);EditorUtility.SetDirty(material);AssetDatabase.SaveAssetIfDirty(material);return new Dictionary<string,object>{{"assetPath",path},{"properties",new Dictionary<string,object>{{"dynamicFriction",material.dynamicFriction},{"staticFriction",material.staticFriction},{"bounciness",material.bounciness},{"frictionCombine",material.frictionCombine.ToString()},{"bounceCombine",material.bounceCombine.ToString()}}}};
        }
        private static object ShapeCast(Dictionary<string,object> a,string action)
        {
            A.Require(a.ContainsKey("origin")&&a.ContainsKey("direction"),"origin/direction required.");var origin=Vector(a,"origin",Vector3.zero);var direction=Vector(a,"direction",Vector3.zero);A.Require(direction.sqrMagnitude>1e-12,"Direction must not be zero.");var distance=Number(a,"maxDistance",1000);var radius=Number(a,"radius",.5f);A.Require(distance>0&&radius>0,"Distance/radius must be positive.");var mask=a.ContainsKey("layerMask")?(int)A.ConvertValue(a["layerMask"],typeof(int)):-1;var trigger=a.ContainsKey("triggerInteraction")?(QueryTriggerInteraction)A.ConvertValue(a["triggerInteraction"],typeof(QueryTriggerInteraction)):QueryTriggerInteraction.UseGlobal;RaycastHit[] hits;
            Physics.SyncTransforms();if(action=="sphere_cast")hits=Physics.SphereCastAll(origin,radius,direction.normalized,distance,mask,trigger);
            else if(action=="capsule_cast"){A.Require(a.ContainsKey("point2"),"point2 required.");hits=Physics.CapsuleCastAll(origin,Vector(a,"point2",origin),radius,direction.normalized,distance,mask,trigger);}
            else {A.Require(a.ContainsKey("halfExtents"),"halfExtents required.");var half=Vector(a,"halfExtents",Vector3.one);A.Require(half.x>0&&half.y>0&&half.z>0,"halfExtents must be positive.");hits=Physics.BoxCastAll(origin,half,direction.normalized,Quaternion.Euler(Vector(a,"rotation",Vector3.zero)),distance,mask,trigger);}
            return new Dictionary<string,object>{{"count",hits.Length},{"hits",hits.OrderBy(h=>h.distance).Take(100).Select(h=>(object)new Dictionary<string,object>{{"object",ObjectRefResolver.Describe(h.collider)},{"distance",h.distance},{"point",Vec3ToDict(h.point)},{"normal",Vec3ToDict(h.normal)}}).ToList()}};
        }
        private static async Task<object> ValidateSimulation(Dictionary<string,object> a)
        {
            A.Require(Application.isPlaying,"Isolated physics validation requires play mode (Unity only creates local physics scenes at runtime).");A.Require(a.ContainsKey("targets"),"targets required.");var roots=A.Items(a["targets"]).Select(t=>ToolRegistry.FindGameObject(new Dictionary<string,object>{{"target",t}})).ToArray();A.Require(roots.Length>0&&roots.Length<=50&&roots.All(g=>g!=null),"Select 1–50 roots.");
            var originals=roots.SelectMany(g=>g.GetComponentsInChildren<Transform>(true)).Distinct().ToArray();A.Require(originals.Length<=1000,"At most 1000 physics objects.");var steps=a.ContainsKey("steps")?(int)A.ConvertValue(a["steps"],typeof(int)):60;var dt=Number(a,"deltaTime",1f/60);var minY=Number(a,"minY",float.MinValue);A.Require(steps>=1&&steps<=1000&&dt>0&&dt<=.1f,"steps 1–1000, deltaTime (0,.1].");
            A.Require(originals.Any(t=>t.gameObject.activeInHierarchy&&t.GetComponent<Rigidbody>()!=null&&!t.GetComponent<Rigidbody>().isKinematic),"Simulation validation requires at least one active dynamic Rigidbody.");
            foreach(var t in originals)foreach(var joint in t.GetComponents<Joint>())A.Require(joint.connectedBody==null||originals.Contains(joint.connectedBody.transform),"Connected bodies must be included in targets.");
            var gate=MutationGate.Check(a,"simulate_validation","clone and simulate selected physics components in an isolated physics scene",false);if(gate!=null)return gate;
            var scene=SceneManager.CreateScene("MCPPhysics_"+Guid.NewGuid().ToString("N"),new CreateSceneParameters(LocalPhysicsMode.Physics3D));var map=new Dictionary<Transform,GameObject>();
            try {foreach(var t in originals){var go=new GameObject(t.name);SceneManager.MoveGameObjectToScene(go,scene);go.layer=t.gameObject.layer;go.transform.position=t.position;go.transform.rotation=t.rotation;go.transform.localScale=t.lossyScale;map.Add(t,go);var rb=t.GetComponent<Rigidbody>();if(rb!=null)EditorUtility.CopySerialized(rb,go.AddComponent<Rigidbody>());foreach(var c in t.GetComponents<Collider>())EditorUtility.CopySerialized(c,go.AddComponent(c.GetType()));go.SetActive(t.gameObject.activeInHierarchy);}
                // Parenting after copying preserves rigidbody/collider relationships and world transforms.
                foreach(var t in originals)if(t.parent!=null&&map.TryGetValue(t.parent,out var parent))map[t].transform.SetParent(parent.transform,true);
                foreach(var t in originals)foreach(var source in t.GetComponents<Joint>()){var joint=(Joint)map[t].AddComponent(source.GetType());EditorUtility.CopySerialized(source,joint);joint.connectedBody=source.connectedBody==null?null:map[source.connectedBody.transform].GetComponent<Rigidbody>();}
                foreach(var t in originals){var source=t.GetComponent<Rigidbody>();if(source!=null)CopyRuntimeState(source,map[t].GetComponent<Rigidbody>());}
                var physics=scene.GetPhysicsScene();for(var i=0;i<steps;i++)physics.Simulate(dt);var bodies=map.Where(p=>p.Value.activeInHierarchy&&p.Value.GetComponent<Rigidbody>()!=null).Select(p=>new{source=p.Key,body=p.Value.GetComponent<Rigidbody>()}).ToList();var pass=bodies.All(p=>!float.IsNaN(p.body.position.y)&&!float.IsInfinity(p.body.position.y)&&p.body.position.y>=minY);
                return new Dictionary<string,object>{{"passed",pass},{"isolated",true},{"steps",steps},{"seconds",steps*dt},{"bodies",bodies.Select(p=>(object)new Dictionary<string,object>{{"source",ObjectRefResolver.Describe(p.source.gameObject)},{"position",Vec3ToDict(p.body.position)},{"displacement",Vector3.Distance(p.source.position,p.body.position)},{"sleeping",p.body.IsSleeping()}}).ToList()},{"originalsUnchanged",true}};
            }finally{var unloading=SceneManager.UnloadSceneAsync(scene);while(unloading!=null&&!unloading.isDone)await Task.Delay(1);}
        }
        internal static void CopyRuntimeState(Rigidbody source,Rigidbody target)
        {
            if(source.isKinematic)return;
#if UNITY_6000_0_OR_NEWER
            target.linearVelocity=source.linearVelocity;
#else
            target.velocity=source.velocity;
#endif
            target.angularVelocity=source.angularVelocity;
            if(source.IsSleeping())target.Sleep();else target.WakeUp();
        }
    }
}
#endif
