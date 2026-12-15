"""Blender background test. Pass a new project directory and optionally 'live'."""
import json
from pathlib import Path
import sys
import time

import bpy

sys.dont_write_bytecode = True
sys.path.insert(0, str(Path(__file__).parent))
import unity_stage

args = sys.argv[sys.argv.index("--") + 1:]
project = Path(args[0])
assert project.is_absolute() and bpy.app.background and not bpy.data.filepath
unity_stage.check_path(project.parent)
project.mkdir()
(project / "Assets").mkdir()
(project / "ProjectSettings").mkdir()
(project / "ProjectSettings/ProjectVersion.txt").write_text("m_EditorVersion: 6000.0.0f1\n")

bpy.ops.wm.read_factory_settings(use_empty=True)
unity_stage.register()
bpy.ops.mesh.primitive_cube_add(size=1)
mesh = bpy.context.object
bpy.ops.object.armature_add()
rig = bpy.context.object
rig.name = "WaveRig"
mesh.parent = rig
mod = mesh.modifiers.new("Skin", "ARMATURE")
mod.object = rig
bone = rig.pose.bones[0]
scene = bpy.context.scene
scene.frame_start, scene.frame_end = 1, 25
scene.render.fps = 24


def refused(expected=""):
    try:
        unity_stage.stage(bpy.context, project, "Invalid", animated=True)
    except ValueError as exc:
        assert expected in str(exc), exc
        print("Expected refusal:", exc)
        return
    raise AssertionError("Invalid rig accepted")


refused()
bone.rotation_mode = "XYZ"
for frame, angle in ((1, 0), (13, 1), (25, 0)):
    bone.rotation_euler.x = angle
    bone.keyframe_insert("rotation_euler", frame=frame)
rig.animation_data.action.name = "Wave"
scene.frame_set(1)
refused()
group = mesh.vertex_groups.new(name=bone.name)
group.add(range(len(mesh.data.vertices)), 1.0, "REPLACE")
scene.frame_end = 12
refused()
scene.frame_end = 25
curves = rig.animation_data.action.layers[0].strips[0].channelbags[0].fcurves
bone["slider"] = 0.0
for bad_path in ('pose.bones["Deleted"].location', bone.path_from_id() + '["slider"]',
                 bone.path_from_id("rotation_quaternion")):
    for curve in curves:
        curve.data_path = bad_path
    refused("Key a pose bone")
for curve in curves:
    curve.data_path = bone.path_from_id("rotation_euler")
del bone["slider"]
assert not list((project / "Assets").iterdir())

model = project / "Assets/UnityMcpStage/Wave_01.fbx"
if "live" in args:
    unity_stage.arm(project, exports=True)
    try:
        until = time.monotonic() + 45
        while time.monotonic() < until and not model.exists():
            assert unity_stage.poll()
            time.sleep(0.1)
    finally:
        unity_stage.disarm()
else:
    unity_stage.stage(bpy.context, project, "Wave_01", animated=True)
assert bpy.context.selected_objects == [rig] and scene.frame_current == 1
manifest = json.loads((project / "UnityMcpStage/Wave_01.manifest.json").read_text())
assert manifest["animation"] == dict(action="Wave", start=1, end=25, fps=24, bones=1)
assert not (project / "UnityMcpStage/Wave_01.preview.json").exists()
unity_stage.unregister()
before = set(bpy.data.objects)
assert bpy.ops.import_scene.fbx(filepath=str(model)) == {"FINISHED"}
added = set(bpy.data.objects) - before
armature = next(o for o in added if o.type == "ARMATURE")
skin = next(o for o in added if o.type == "MESH")
assert skin.find_armature() == armature and armature.animation_data.action
scene.frame_set(1)
initial = armature.pose.bones[0].matrix.copy()
scene.frame_set(13)
assert initial != armature.pose.bones[0].matrix
print("PASS: staged rig and reimported animated skin", model, manifest["sha256"])
