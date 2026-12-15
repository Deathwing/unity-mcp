"""Use Blender --background --factory-startup --python smoke.py -- <new absolute path>."""

import hashlib
import json
import os
from pathlib import Path
import sys
import time

import bpy

sys.dont_write_bytecode = True
sys.path.insert(0, str(Path(__file__).parent))
import unity_stage


def refuse(*args):
    try:
        unity_stage.stage(bpy.context, *args)
    except (ValueError, FileExistsError, FileNotFoundError):
        return
    raise AssertionError(f"Unexpected export: {args}")


project = Path(sys.argv[sys.argv.index("--") + 1])
assert project.is_absolute() and bpy.app.background and not bpy.data.filepath
unity_stage.check_path(project.parent)
project.mkdir()
assets = project / "Assets"
assets.mkdir()
settings = project / "ProjectSettings"
settings.mkdir()
(settings / "ProjectVersion.txt").write_text("m_EditorVersion: 6000.0.0f1\n")

unity_stage.register()
deck = bpy.data.objects["Cube"]
deck.name = "Deck"
deck.scale = (1, 3, 0.1)
bpy.ops.object.empty_add()
root = bpy.context.object
root.name = "Bridge"
deck.parent = root
entry = bpy.data.objects.new("Entry", None)
bpy.context.collection.objects.link(entry)
entry.parent = root
entry.location = (0, -3, 0.1)
bpy.context.view_layer.update()

target = "/Harbour/Bridge"
revision = "Bridge_03"
args = project, revision, target
for bad in ("../escape", "C:foo", "a/b", "a\\b", "CON", "a.fbx", ""):
    refuse(project, bad, target)
refuse(project / ".." / project.name, revision, target)
refuse(project / "Assets", revision, target)
refuse(project, revision, "/")
modifier = deck.modifiers.new("Rig", "ARMATURE")
refuse(*args)
deck.modifiers.remove(modifier)
deck.shape_key_add(name="Basis")
refuse(*args)
deck.shape_key_clear()
bpy.context.scene.unit_settings.scale_length = 0.01
refuse(*args)
bpy.context.scene.unit_settings.scale_length = 1.0
deck.select_set(True)
refuse(*args)
deck.select_set(False)
assert not list(assets.iterdir())
unity_stage.arm(project)
mailbox = project / "UnityMcpStage" / "Live"
session = json.loads((mailbox / "session.json").read_text())["session"]
packet = mailbox / (session + ".request.json")
nonce = "a" * 32
reply = mailbox / (nonce + ".reply.json")
message = dict(id=nonce, session=session, action="export", revision="Blocked", target=target,
               deadline=int(time.time() * 1000) - 1)
packet.write_text(json.dumps(message))
assert unity_stage.poll() and not reply.exists()
message["deadline"] += 30000
packet.write_text(json.dumps(message))
assert unity_stage.poll() and "error" in json.loads(reply.read_text())
reply.unlink()
assert unity_stage.poll() and not reply.exists()
packet.unlink()
unity_stage.disarm()
assert not list(mailbox.iterdir()) and not list(assets.iterdir())
mailbox.rmdir()
if os.name == "nt":
    import _winapi
    _winapi.CreateJunction(str(settings), str(mailbox))
else:
    mailbox.symlink_to(settings, target_is_directory=True)
try:
    unity_stage.arm(project, exports=True)
except ValueError:
    pass
else:
    raise AssertionError("Linked mailbox was accepted.")
assert not (settings / "session.json").exists()
if os.name == "nt":
    mailbox.rmdir()
else:
    mailbox.unlink()
stage_dir = assets / "UnityMcpStage"
if os.name == "nt":
    # Junctions exercise the reparse-point check without symlink privileges.
    _winapi.CreateJunction(str(settings), str(stage_dir))
    refuse(*args)
    assert not list(settings.glob("*.fbx"))
    stage_dir.rmdir()
else:
    stage_dir.symlink_to(settings, target_is_directory=True)
    refuse(*args)
    assert not list(settings.glob("*.fbx"))
    stage_dir.unlink()
stage_dir.mkdir()
meta = stage_dir / "Blocked.fbx.meta"
meta.write_text("existing")
refuse(project, "Blocked", target)
assert meta.read_text() == "existing" and not meta.with_suffix("").exists()

assert bpy.ops.export_scene.unity_stage(project=str(project), revision=revision,
                                        target=target) == {"FINISHED"}
evidence = project / "UnityMcpStage"
preview = json.loads((evidence / "Bridge_03.preview.json").read_text())
manifest = json.loads((evidence / "Bridge_03.manifest.json").read_text())
assert preview["action"] == "preview" and preview["target"]["hierarchyPath"] == target
model = project / preview["sourceAsset"]
digest = hashlib.sha256(model.read_bytes()).hexdigest()
assert manifest["sha256"] == digest
assert {o["name"] for o in manifest["objects"]} == {"Bridge", "Deck", "Entry"}
assert bpy.context.selected_objects == [root]
refuse(*args)
assert hashlib.sha256(model.read_bytes()).hexdigest() == digest
unity_stage.unregister()
before = set(bpy.data.objects)
assert bpy.ops.import_scene.fbx(filepath=str(model)) == {"FINISHED"}
added = set(bpy.data.objects) - before
assert len(added) == 3 and {o.type for o in added} == {"MESH", "EMPTY"}
mesh = next(o for o in added if o.type == "MESH")
assert mesh.parent and mesh.parent.name.startswith("Bridge") and len(mesh.data.polygons) == 6
print("PASS: staged and reimported", model, digest)
