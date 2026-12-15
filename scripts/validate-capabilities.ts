// Full capability expansion smoke suite, using the actual stdio MCP transport.
// Only run against a disposable project; creates its own isolated authoring scene.
import assert from "node:assert/strict";
import { mkdir, readFile, writeFile, stat, readdir, copyFile } from "node:fs/promises";
import { createHash, randomUUID } from "node:crypto";
import { fileURLToPath } from "node:url";
import path from "node:path";
import { Client } from "@modelcontextprotocol/sdk/client/index.js";
import { StdioClientTransport } from "@modelcontextprotocol/sdk/client/stdio.js";
assert(process.env.UNITY_PROJECT_PATH,"Set UNITY_PROJECT_PATH to an open disposable Unity project.");
const project=process.env.UNITY_PROJECT_PATH!;
const client=new Client({name:"capability-expansion-validation",version:"1.0.0"});
const transport=new StdioClientTransport({command:process.execPath,args:[fileURLToPath(new URL("../bin/launch.cjs",import.meta.url))],env:Object.fromEntries(Object.entries(process.env).filter((e):e is [string,string]=>e[1]!==undefined)),stderr:"inherit"});
const evidence:any[]=[];const checks:Array<{feature:string;passed:boolean;detail:string}>=[];
const root=`Assets/CapabilitySuite/${Date.now()}`;
const artifacts=path.resolve(process.env.UNITY_VALIDATION_OUTPUT??"artifacts/capabilities",path.basename(project));
const delay=(ms:number)=>new Promise(resolve=>setTimeout(resolve,ms));
async function call(tool:string,params:Record<string,unknown>={},reject=false):Promise<any>{
  console.log(`Calling ${tool} ${params.action??""}...`);
  const response=await client.callTool({name:"unity_call",arguments:{tool,params}},undefined,{timeout:120000});
  const text=(response.content as any[]).find(c=>c.type==="text")?.text;let result:any;
  try{result=JSON.parse(text);}catch{result={error:text};}
  evidence.push({tool,params,result});await writeFile(path.join(artifacts,"evidence.json"),JSON.stringify({project,root,capabilities,checks,evidence},null,2));assert(reject?response.isError||result.error:!response.isError&&!result.error,`${tool}: ${JSON.stringify(result)}`);
  console.log(`${evidence.length}. ${tool} ${params.action??""} ${reject?"rejected as expected":"passed"}`);return result;
}
async function settle(playing:boolean){for(let i=0;i<90;i++){const s=await call("manage_editor",{action:"is_playing"});if(s.isPlaying===playing&&!s.inTransition)return;await delay(500);}throw new Error("Play mode did not settle.");}
const hash=async(asset:string)=>createHash("sha256").update(await readFile(path.join(project,asset))).digest("hex");
let capabilities:any;
try{
  await mkdir(artifacts,{recursive:true});await client.connect(transport);
  const state=await call("manage_editor",{action:"get_state"});assert(!state.isPlaying&&!state.compilationFailed);
  capabilities=await call("manage_capabilities",{action:"get"});
  await call("manage_scene",{action:"create",scenePath:root+"/Test.unity",confirm:true});
  await call("manage_gameobject",{action:"create",name:"CapabilityActor",primitiveType:"Cube"});
  await call("manage_gameobject",{action:"set_properties",target:"CapabilityActor",componentType:"Transform",properties:{m_LocalPosition:[0,2,0]}});
  await call("manage_animation",{action:"create_clip",assetPath:root+"/Move.anim"});
  await call("manage_animation",{action:"set_curve",assetPath:root+"/Move.anim",propertyName:"m_LocalPosition.x",keys:[{time:0,value:0},{time:1,value:2}]});
  await call("manage_animation",{action:"create_controller",assetPath:root+"/Actor.controller"});
  await call("manage_animation",{action:"add_parameter",assetPath:root+"/Actor.controller",parameterName:"Speed",parameterType:"Float"});
  await call("manage_animation",{action:"add_state",assetPath:root+"/Actor.controller",stateName:"Walk",motion:root+"/Move.anim"});
  await call("manage_animation",{action:"assign_controller",assetPath:root+"/Actor.controller",target:"CapabilityActor"});
  await call("manage_animation",{action:"sample_clip",assetPath:root+"/Move.anim",target:"CapabilityActor",normalizedTime:.5});
  await call("manage_animation_import",{action:"bake_clip",assetPath:root+"/Move.anim",target:"CapabilityActor",path:root+"/Baked.anim",frameRate:30});
  const baked=await call("manage_animation",{action:"get_clip_info",assetPath:root+"/Baked.anim",includeKeys:true});assert(baked.bindings.length>=10);assert(baked.bindings.some((b:any)=>b.property==="m_LocalPosition.x"&&b.keys.some((k:any)=>k.value>1)));
  await call("manage_animation",{action:"create_override_controller",assetPath:root+"/Actor.controller",path:root+"/Override.overrideController"});
  await call("manage_animation",{action:"set_overrides",assetPath:root+"/Override.overrideController",overrides:{Move:root+"/Baked.anim"}});
  await call("manage_animation",{action:"assign_controller",assetPath:root+"/Override.overrideController",target:"CapabilityActor"});
  const models=await call("find_project_assets",{query:"t:Model",maxResults:200});
  const model=models.results.find((m:any)=>m.path.startsWith("Packages/")&&m.path.endsWith("UnityMaterialBall.fbx"))??models.results.find((m:any)=>m.path.startsWith("Packages/")&&m.path.endsWith(".fbx"));
  if(model){const cache=path.join(project,"Library/PackageCache");const packageName=model.path.split("/")[1];const cached=(await readdir(cache)).find(p=>p.startsWith(packageName+"@"));assert(cached,"Model package cache missing");await copyFile(path.join(cache,cached,...model.path.split("/").slice(2)),path.join(project,root,"Import.fbx"));await call("manage_asset",{action:"import",path:root+"/Import.fbx"});await call("manage_animation_import",{action:"configure",assetPath:root+"/Import.fbx",settings:{animationType:"Generic",importAnimation:true,resampleCurves:false}});const imported=await call("manage_animation_import",{action:"get",assetPath:root+"/Import.fbx"});assert.equal(imported.settings.animationType,"Generic");checks.push({feature:"animation_import",passed:true,detail:"ModelImporter round-trip and Transform bake with pose restoration."});}
  else checks.push({feature:"animation_import",passed:false,detail:"Bake verified; no FBX fixture found for importer round-trip."});
  // Cinemachine ships a real humanoid model and source clip in Samples~.
  const packageCache=path.join(project,"Library/PackageCache");
  const cinemachineCache=(await readdir(packageCache)).find(p=>p.startsWith("com.unity.cinemachine@"));
  if(cinemachineCache){
    const sample=path.join(packageCache,cinemachineCache,"Samples~/Shared Assets/Cameron");
    const rigPath=root+"/Cameron_Model.fbx",walkPath=root+"/Cameron@Walk.fbx";
    await copyFile(path.join(sample,"Model/Cameron_Model.fbx"),path.join(project,rigPath));
    await copyFile(path.join(sample,"Animations/Cameron@Walk.fbx"),path.join(project,walkPath));
    const walkMeta=(await readFile(path.join(sample,"Animations/Cameron@Walk.fbx.meta"),"utf8")).replace(/^guid: [a-f0-9]+/m,"guid: "+randomUUID().replaceAll("-",""));await writeFile(path.join(project,walkPath+".meta"),walkMeta);
    await call("manage_asset",{action:"import",path:rigPath});await call("manage_asset",{action:"import",path:walkPath});
    const rig=await call("manage_animation_import",{action:"configure",assetPath:rigPath,settings:{animationType:"Human",avatarSetup:"CreateFromThisModel",optimizeGameObjects:false}});
    assert(rig.avatars.some((a:any)=>a.valid&&a.human));
    const imported=await call("manage_animation_import",{action:"configure",assetPath:walkPath,settings:{animationType:"Human",avatarSetup:"CreateFromThisModel",sourceAvatar:null}});
    const instance=await call("manage_prefab",{action:"instantiate",assetPath:rigPath});const target={instanceId:instance.instanceId};
    const pose=await call("reflect",{action:"get_value",target,paths:["transform.localPosition","transform.localRotation","transform.localScale"]});
    const bakedHuman=await call("manage_animation_import",{action:"bake_clip",assetPath:walkPath,clipName:imported.clips[0]?.settings.name,target,path:root+"/HumanBaked.anim",frameRate:10,footIK:true});
    assert(bakedHuman.retargeted&&bakedHuman.transformCount>15);
    const restoredPose=await call("reflect",{action:"get_value",target,paths:["transform.localPosition","transform.localRotation","transform.localScale"]});assert.deepEqual(restoredPose,pose);
    const humanCurves=await call("manage_animation",{action:"get_clip_info",assetPath:root+"/HumanBaked.anim",includeKeys:true});assert(humanCurves.bindings.some((b:any)=>b.keys.some((k:any)=>Math.abs(k.value-b.keys[0].value)>.01)));
    // A real humanoid clip can also contain unrelated component curves. Reject
    // those before evaluation, for dry runs and writes alike.
    await call("reflect",{action:"get_member",typeName:"UnityEngine.Object",memberName:"Instantiate"});
    await call("reflect",{action:"get_member",typeName:"UnityEditor.AnimationUtility",memberName:"SetEditorCurve"});
    await call("reflect",{action:"get_member",typeName:"UnityEditor.AssetDatabase",memberName:"CreateAsset"});
    const mixed=root+"/MixedHuman.anim",mixedOutput=root+"/RejectedMixed.anim";
    const clone=await call("run_command",{code:`var source=AssetDatabase.LoadAllAssetsAtPath(${JSON.stringify(walkPath)}).OfType<AnimationClip>().Single(c=>c.name==${JSON.stringify(imported.clips[0].settings.name)});var clip=UnityEngine.Object.Instantiate(source);AnimationUtility.SetEditorCurve(clip,EditorCurveBinding.FloatCurve("",typeof(Camera),"field of view"),new AnimationCurve(new Keyframe(0,25),new Keyframe(clip.length,75)));AssetDatabase.CreateAsset(clip,${JSON.stringify(mixed)});AssetDatabase.SaveAssetIfDirty(clip);return clip.humanMotion;`});assert.equal(clone.result,true);
    for(const dryRun of [true,false])await call("manage_animation_import",{action:"bake_clip",assetPath:mixed,target,path:mixedOutput,frameRate:10,dryRun},true);
    await assert.rejects(stat(path.join(project,mixedOutput)));assert.deepEqual(await call("reflect",{action:"get_value",target,paths:["transform.localPosition","transform.localRotation","transform.localScale"]}),pose);
    checks.find(c=>c.feature==="animation_import")!.detail+=" Humanoid source Avatar retargeted to a separate model rig, moving baked curves and restored root pose verified.";
  }
  if(capabilities.features.find((f:any)=>f.feature==="shader_graph")?.available){
    const asset=root+"/Surface.shadergraph";
    await call("manage_shader_graph",{action:"create",path:asset,template:"unlit",pipeline:"urp"});
    const edit=await call("manage_shader_graph",{action:"edit_graph",asset,operations:[{op:"add_keyword",id:"mode",name:"Mode",reference:"_MODE",type:"Enum",entries:[{name:"One",reference:"ONE"},{name:"Two",reference:"TWO"}],value:1},{op:"add_keyword",id:"toggle",name:"Toggle",reference:"_TOGGLE",type:"Boolean"},{op:"add_node",id:"keyword",type:"KeywordNode",configuration:{keyword:"toggle"}},{op:"add_property",id:"gain",property:{name:"Gain",reference:"_GAIN",type:"float",default:.4}},{op:"update_property",property:"gain",value:.7},{op:"apply_preset",preset:"pulse",id:"pulse"},{op:"move_node",node:"pulse",x:123,y:234},{op:"configure_target",settings:{surfaceType:"Transparent",alphaMode:"Alpha",renderFace:"Both"}}]});
    const graph=await call("manage_shader_graph",{action:"get_graph",asset});assert.equal(graph.keywords.length,2);assert.equal(graph.nodes.find((n:any)=>n.id===edit.created.pulse).layout.x,123);assert.equal(graph.targets[0].settings.surfaceType,"Transparent");
    const before=await hash(asset);await call("manage_shader_graph",{action:"edit_graph",asset,operations:[{op:"remove_keyword",keyword:"_TOGGLE",confirm:true}]},true);assert.equal(await hash(asset),before);
    await call("manage_shader_graph",{action:"edit_graph",asset,dryRun:true,operations:[{op:"update_property",property:"_GAIN",value:"NaN"}]},true);assert.equal(await hash(asset),before);
    await call("manage_shader_graph",{action:"edit_graph",asset,operations:[{op:"remove_node",node:edit.created.keyword},{op:"remove_keyword",keyword:"_TOGGLE",confirm:true},{op:"apply_preset",preset:"opaque"}]});
    const preview=await call("unity_preview_asset",{asset,outputPath:path.join(artifacts,"shader.png"),performance:false});assert(preview.validation.passed&&preview.restored&&preview.capture.footprint.pixels>0);
    checks.push({feature:"shader_graph",passed:true,detail:"Keywords, property edits, layout, target settings, preset, rejection/hash and render."});
    checks.push({feature:"asset_preview",passed:true,detail:"One-call shader preview contributes pixels and restores editor state."});
  }
  if(capabilities.features.find((f:any)=>f.feature==="vfx_graph")?.available){
    const legacyVfx=Number(capabilities.packages["com.unity.visualeffectgraph"].split(".")[0])<17;
    const op=root+"/Double.vfxoperator",block=root+"/Size.vfxblock",asset=root+"/Effect.vfx";
    await call("manage_vfx_graph",{action:"create_subgraph",path:op,kind:"operator"});
    await call("manage_vfx_graph",{action:"edit_graph",asset:op,operations:[{op:"add_parameter",id:"output",name:"Result",type:"float",isOutput:true}]});
    await call("manage_vfx_graph",{action:"create_subgraph",path:block,kind:"block"});
    await call("manage_vfx_graph",{action:"create_asset",path:asset,template:legacyVfx?"SimpleParticleSystem":"Simple_Loop"});
    let graph=await call("manage_vfx_graph",{action:"get_graph",asset});const initialize=graph.nodes.find((n:any)=>n.type.endsWith(".VFXBasicInitialize"));const output=graph.nodes.find((n:any)=>n.name.startsWith("Output"));assert(initialize&&output);
    await call("manage_vfx_graph",{action:"edit_graph",asset,operations:[{op:"add_subgraph",id:"operator",asset:op},{op:"add_subgraph",id:"block",asset:block,parent:initialize.id},{op:"configure_system",node:initialize.id,settings:{capacity:256},bounds:{center:[0,1,0],size:[12,12,12]}},{op:"replace_output",node:output.id,id:"mesh",type:"VFXMeshOutput"}]});
    graph=await call("manage_vfx_graph",{action:"get_graph",asset});assert.deepEqual(graph.nodes.find((n:any)=>n.type.endsWith(".VFXBasicInitialize")).inputs.find((s:any)=>s.name==="bounds").value.size,[12,12,12]);assert(graph.nodes.some((n:any)=>n.type.endsWith(".VFXMeshOutput")));
    const before=await hash(asset);await call("manage_vfx_graph",{action:"edit_graph",asset,operations:[{op:"remove_node",node:initialize.id},{op:"set_slot",node:initialize.id+"/0",slot:"0",value:1}]},true);assert.equal(await hash(asset),before);
    await call("manage_vfx_graph",{action:"edit_graph",asset:op,operations:[{op:"add_subgraph",id:"cycle",asset:op}]},true);
    const restoredGraph=await call("manage_vfx_graph",{action:"get_graph",asset});assert(restoredGraph.nodes.some((n:any)=>n.type.endsWith(".VFXBasicInitialize")),"Rejected edits must retain live Initialize context as well as disk bytes.");
    for(const template of legacyVfx?["SimpleHeadsAndSparks","SimpleHeadsAndTrails"]:["Firework","Head_Trail"]){const file=root+"/"+template+".vfx";await call("manage_vfx_graph",{action:"create_asset",path:file,template});const g=await call("manage_vfx_graph",{action:"get_graph",asset:file});assert(g.nodes.some((n:any)=>(template==="Firework"||template==="SimpleHeadsAndSparks")?n.type.endsWith(".VFXBasicGPUEvent"):n.system?.settings.some((s:any)=>s.name==="dataType"&&s.value==="ParticleStrip")));}
    const preview=await call("unity_preview_asset",{asset,playMode:true,time:2,performance:true,frames:5,outputPath:path.join(artifacts,"vfx.png")});assert(preview.validation.passed&&preview.visible&&preview.restored&&preview.runtime.aliveParticleCount>0);
    checks.push({feature:"vfx_graph",passed:true,detail:"Subgraphs, bounds persistence, mesh/GPU-event/strip systems, reject detached/cyclic edits, GPU render/particles."});
  }
  if(capabilities.features.find((f:any)=>f.feature==="timeline_signals")?.available){
    const asset=root+"/Cutscene.playable",signal=root+"/Cue.signal";await call("manage_timeline",{action:"create",assetPath:asset});await call("manage_timeline",{action:"add_track",assetPath:asset,trackName:"Actor",trackType:"Animation"});await call("manage_timeline",{action:"add_clip",assetPath:asset,track:"Actor",clipAsset:root+"/Move.anim",duration:1,easeInDuration:.2,easeOutDuration:.2,clipSettings:{applyFootIK:true,loop:"Off"}});
    const timeline=await call("manage_timeline",{action:"get",assetPath:asset});assert.equal(timeline.tracks[0].clips[0].easeInDuration,.2);assert.equal(timeline.tracks[0].clips[0].settings.applyFootIK,true);await call("manage_timeline",{action:"add_clip",assetPath:asset,track:"Actor",clipAsset:root+"/Move.anim",start:.8,duration:1});const overlap=await call("manage_timeline",{action:"get",assetPath:asset});assert(Math.abs(overlap.tracks[0].clips[1].blendInDuration-.2)<1e-6);
    await call("manage_timeline",{action:"create_signal",signal});await call("manage_timeline",{action:"add_track",assetPath:asset,trackName:"Events",trackType:"Signal"});await call("manage_timeline",{action:"add_signal",assetPath:asset,track:"Events",signal,time:.25,emitOnce:true});
    await call("manage_timeline",{action:"wire_signal",target:"CapabilityActor",signal,targetObject:"CapabilityActor",method:"Transform.SetSiblingIndex",argument:2147483648,dryRun:true},true);
    assert.equal((await call("manage_timeline",{action:"get_reactions",target:"CapabilityActor"})).reactions.length,0);
    await call("manage_timeline",{action:"wire_signal",target:"CapabilityActor",signal,targetObject:"CapabilityActor",method:"GameObject.SetActive",argument:true});assert.equal((await call("manage_timeline",{action:"get_reactions",target:"CapabilityActor"})).reactions[0].listeners,1);
    await call("manage_timeline",{action:"assign",assetPath:asset,target:"CapabilityActor"});await call("manage_timeline",{action:"bind",assetPath:asset,target:"CapabilityActor",track:"Actor",binding:"CapabilityActor"});await call("manage_timeline",{action:"bind",assetPath:asset,target:"CapabilityActor",track:"Events",binding:"CapabilityActor"});
    await call("invoke_member",{action:"set_value",target:"CapabilityActor",component:"PlayableDirector",path:"playOnAwake",value:false});
    checks.push({feature:"timeline_signals",passed:true,detail:"Persistent SignalAsset/emitter/receiver and clip blending/IK settings."});
    if(capabilities.features.find((f:any)=>f.feature==="cinemachine_shots")?.available){await call("manage_cinemachine",{action:"create_camera",name:"CapabilityCamera",preset:"fixed",position:[0,3,-8]});await call("manage_timeline",{action:"add_track",assetPath:asset,trackName:"Camera",trackType:"Cinemachine"});await call("manage_timeline",{action:"add_clip",assetPath:asset,track:"Camera",target:"CapabilityActor",camera:"CapabilityCamera",start:0,duration:1});const shot=await call("manage_timeline",{action:"get",assetPath:asset});assert.equal(shot.tracks.find((t:any)=>t.type==="CinemachineTrack").clips[0].settings.camera.name,"CapabilityCamera");checks.push({feature:"cinemachine_shots",passed:true,detail:"Cinemachine track/shot with director ExposedReference binding."});}
  }
  const tracked=root+"/Move.anim",before=await hash(tracked),meta=await hash(tracked+".meta");
  const transaction=await call("unity_asset_transaction",{operations:[{tool:"manage_animation",params:{action:"set_curve",assetPath:tracked,propertyName:"m_LocalPosition.x",keys:[{time:0,value:10},{time:1,value:20}]}},{tool:"manage_animation",params:{action:"create_clip",assetPath:root+"/New.anim"}},{tool:"manage_animation",params:{action:"set_curve",assetPath:tracked,propertyName:"m_LocalPosition.x",keys:[{time:1,value:0},{time:0,value:1}]}}]},true);assert.equal(transaction.success,false);assert.equal(transaction.rolledBack,true);assert.equal(await hash(tracked),before);assert.equal(await hash(tracked+".meta"),meta);await assert.rejects(stat(path.join(project,root+"/New.anim")));
  checks.push({feature:"asset_recovery",passed:true,detail:"Forced multiasset failure restores original file/meta hashes and removes new file."});
  await call("manage_gameobject",{action:"set_properties",target:"CapabilityActor",componentType:"Transform",properties:{m_LocalPosition:[0,2,0]}});
  await call("manage_gameobject",{action:"add_component",target:"CapabilityActor",componentType:"Rigidbody"});
  const joint=await call("manage_physics",{action:"add_joint",target:"CapabilityActor",jointType:"HingeJoint",properties:{axis:[0,0,1],useLimits:true,limits:{min:-35,max:35}}});assert.equal(joint.properties.limits.max,35);
  await call("manage_physics",{action:"create_material",path:root+"/Bouncy.physicMaterial",properties:{bounciness:.7}});await call("manage_physics",{action:"assign_material",target:"CapabilityActor",assetPath:root+"/Bouncy.physicMaterial"});
  for(const action of ["sphere_cast","box_cast","capsule_cast"]){const hits=await call("manage_physics",{action,origin:[0,5,0],point2:[0,6,0],direction:[0,-1,0],halfExtents:[.2,.2,.2],radius:.2,maxDistance:10});assert(hits.count>0);}
  for(const [index,name] of ["PhysicsVelocityProbe","PhysicsColliderOnly","PhysicsInactiveProbe"].entries()){await call("manage_gameobject",{action:"create",name,primitiveType:"Cube"});await call("manage_gameobject",{action:"set_properties",target:name,componentType:"Transform",properties:{m_LocalPosition:[20+index*10,2,0]}});}
  for(const name of ["PhysicsVelocityProbe","PhysicsInactiveProbe"]){await call("manage_gameobject",{action:"add_component",target:name,componentType:"Rigidbody"});await call("invoke_member",{action:"set_value",target:name,component:"Rigidbody",path:"useGravity",value:false});}
  await call("manage_gameobject",{action:"set_active",target:"PhysicsInactiveProbe",active:false});
  // Save fixture so play-mode reload preserves all bindings/components.
  await call("manage_scene",{action:"save",scenePath:root+"/Test.unity"});
  const tick=await call("manage_editor",{action:"get_auto_tick"});
  try{await call("manage_editor",{action:"set_auto_tick",mode:"always",intervalMs:16});await call("manage_editor",{action:"play"});await settle(true);
    await call("manage_animation",{action:"play_state",target:"CapabilityActor",stateName:"Base Layer.Walk",normalizedTime:.25});await call("manage_animation",{action:"crossfade",target:"CapabilityActor",stateName:"Base Layer.Walk",normalizedTime:.5,duration:.1});await call("manage_animation",{action:"set_parameter",target:"CapabilityActor",parameterName:"Speed",parameterValue:".8",dryRun:true});await call("manage_animation",{action:"set_parameter",target:"CapabilityActor",parameterName:"Speed",parameterValue:".8"});const runtime=await call("manage_animation",{action:"get_runtime",target:"CapabilityActor"});assert(runtime.stateHash!==0);
    const simulation=await call("manage_physics",{action:"simulate_validation",targets:["CapabilityActor"],steps:30,minY:-10});assert(simulation.passed&&simulation.isolated&&simulation.bodies.length===1);
    await call("manage_physics",{action:"simulate_validation",targets:["PhysicsColliderOnly"],steps:1},true);
    await call("manage_physics",{action:"simulate_validation",targets:["PhysicsInactiveProbe"],steps:1},true);
    const velocityField=capabilities.unityVersion.startsWith("2022.")?"velocity":"linearVelocity";
    await call("reflect",{action:"get_member",typeName:"UnityEngine.Rigidbody",memberName:velocityField});
    await call("invoke_member",{action:"set_value",target:"PhysicsVelocityProbe",component:"Rigidbody",path:velocityField,value:[3,0,0]});
    const moving=await call("manage_physics",{action:"simulate_validation",targets:["PhysicsVelocityProbe"],steps:1,deltaTime:.02});assert(moving.passed&&moving.originalsUnchanged&&moving.bodies.length===1&&moving.bodies[0].displacement>.04,"Isolated physics must preserve nonzero runtime velocity.");
    await call("manage_physics",{action:"apply_force",target:"CapabilityActor",force:[0,1,0],forceMode:"Impulse"});
    checks.push({feature:"animation_playback",passed:true,detail:"Runtime play/crossfade/normalized time/parameter with assigned override controller."});checks.push({feature:"physics",passed:true,detail:"Material/joint readback, three shape casts, isolated simulation preserves runtime velocity, rejects collider-only/inactive bodies, and runtime force."});
  }finally{await call("manage_editor",{action:"stop"});await settle(false);await call("manage_editor",{action:"set_auto_tick",mode:tick.mode,intervalMs:tick.intervalMs});}
  const failures=checks.filter(c=>!c.passed);assert.equal(failures.length,0,JSON.stringify(failures));
  await call("manage_capabilities",{action:"record_validation",source:path.join(artifacts,"evidence.json"),checks});
  console.log(`Validated ${evidence.length} MCP calls on Unity ${capabilities.unityVersion}.`);
}catch(error){console.error(error);throw error;}finally{await writeFile(path.join(artifacts,"evidence.json"),JSON.stringify({project,root,capabilities,checks,evidence},null,2));await client.close();}
