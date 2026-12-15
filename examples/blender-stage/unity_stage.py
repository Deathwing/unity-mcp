"""Optional Blender add-on. Stage static revisions or a skinned model and clip."""

from contextlib import contextmanager
import hashlib
import json
import os
from pathlib import Path
import re
import stat
import time
from uuid import uuid4

import bpy

bl_info = {
    "name": "Stage Unity Model Revision",
    "blender": (5, 2, 0),
    "version": (1, 1, 0),
    "category": "Import-Export",
    "location": "File > Export",
}

FOLDER = "UnityMcpStage"
EXPORT = dict(
    use_selection=True, axis_forward="-Z", axis_up="Y",
    apply_unit_scale=True, apply_scale_options="FBX_SCALE_UNITS", global_scale=1.0,
    bake_space_transform=False, bake_anim=False, use_mesh_modifiers=False,
    path_mode="STRIP", embed_textures=False, batch_mode="OFF", use_custom_props=False,
)


def check_path(path, *, file=False, create=False):
    """Reject links (including dangling links and Windows junctions) at every level."""
    for part in [*reversed(path.parents), path]:
        if create and part == path:
            part.mkdir(exist_ok=True)
        info = part.lstat()
        if (stat.S_ISLNK(info.st_mode) or
                getattr(info, "st_file_attributes", 0) & stat.FILE_ATTRIBUTE_REPARSE_POINT):
            raise ValueError(f"Linked paths are unsupported: {part}")
        expected = stat.S_ISREG if file and part == path else stat.S_ISDIR
        if not expected(info.st_mode):
            raise ValueError(f"Unexpected file type: {part}")


def project_root(directory):
    path = Path(directory)
    if (not path.is_absolute() or str(directory).startswith(("//", "\\")) or
            any(p.endswith((" ", ".")) or ":" in p or (os.name == "nt" and os.path.isreserved(p))
                for p in path.parts[1:])):
        raise ValueError("Choose an absolute local Unity project path without traversal.")
    check_path(path / "Assets")
    check_path(path / "ProjectSettings/ProjectVersion.txt", file=True)
    return path


def check_rig(rig, meshes):
    anim = rig.animation_data
    if (rig.data.library or rig.data.animation_data or rig.data.pose_position != "POSE" or
            not anim or not anim.action or anim.action.library or anim.action.is_empty or
            anim.drivers or anim.nla_tracks or any(b.constraints for b in rig.pose.bones)):
        raise ValueError("Use one local armature with a single active action, no NLA, constraints or drivers.")
    # Generate canonical RNA paths from live bones so renamed/deleted bones and
    # bone custom properties cannot stand in for keyed transform channels.
    channels = {}
    for bone in rig.pose.bones:
        rotation = {"QUATERNION": "rotation_quaternion", "AXIS_ANGLE": "rotation_axis_angle"}.get(
            bone.rotation_mode, "rotation_euler")
        for prop in ("location", "scale", rotation):
            channels[bone.path_from_id(prop)] = len(getattr(bone, prop))
    slot = anim.action_slot
    if not slot or not any(
            0 <= curve.array_index < channels.get(curve.data_path, 0) and
            not curve.mute and not (curve.group and curve.group.mute) and len(curve.keyframe_points) >= 2
            for layer in anim.action.layers for strip in layer.strips
            for bag in strip.channelbags if bag.slot == slot for curve in bag.fcurves):
        raise ValueError("Key a pose bone's location, active rotation or scale at least twice in the active action.")
    deform = {b.name for b in rig.data.bones if b.use_deform}
    for mesh in meshes:
        mod = mesh.modifiers[0] if len(mesh.modifiers) == 1 else None
        if (not mod or mod.type != "ARMATURE" or mod.object != rig or not mod.show_viewport or
                not mod.use_vertex_groups or mod.vertex_group or mod.use_bone_envelopes):
            raise ValueError(f"Use one Armature modifier with vertex groups on {mesh.name}.")
        groups = {g.index for g in mesh.vertex_groups if g.name in deform}
        if any(not any(g.group in groups and g.weight > 0 for g in v.groups)
               for v in mesh.data.vertices):
            raise ValueError(f"Weight every vertex to a deform bone on {mesh.name}.")


def hierarchy(context, animated=False):
    selected = list(context.selected_objects)
    if context.mode != "OBJECT" or len(selected) != 1 or selected[0].parent:
        raise ValueError("In Object Mode select just one top-level object.")
    units = context.scene.unit_settings
    if units.system == "IMPERIAL" or units.scale_length != 1.0:
        raise ValueError("Use Metric or None and unit scale 1.")
    root = selected[0]
    objects = [root, *root.children_recursive]
    meshes = [obj for obj in objects if obj.type == "MESH"]
    if not meshes:
        raise ValueError("Include at least one mesh.")
    if animated:
        if root.type != "ARMATURE":
            raise ValueError("Select the armature as the hierarchy root.")
        check_rig(root, meshes)
        scene = context.scene
        start, end = root.animation_data.action.frame_range
        if (not 1 <= scene.frame_end - scene.frame_start <= 3600 or
                start < scene.frame_start or end > scene.frame_end):
            raise ValueError("Set the scene range to cover the action (1–3600 frame intervals).")
    for obj in objects:
        rig = animated and obj == root
        if ((not rig and obj.type not in {"MESH", "EMPTY"}) or not obj.visible_get() or
                obj.library or obj.is_instancer or obj.instance_type != "NONE" or
                (not rig and obj.animation_data) or obj.constraints or
                (obj.modifiers and not (animated and obj.type == "MESH")) or
                obj.parent_type != "OBJECT" or "/" in obj.name or
                (obj.type == "MESH" and (obj.data.library or obj.data.animation_data or
                                         obj.data.shape_keys or not obj.data.polygons))):
            raise ValueError(f"Unsupported, hidden or linked hierarchy member: {obj.name}")
    return objects


def describe(obj):
    node = {
        "name": obj.name, "type": obj.type, "parent": obj.parent.name if obj.parent else None,
        "worldMatrix": [list(row) for row in obj.matrix_world],
    }
    if obj.type == "MESH":
        node.update(vertices=len(obj.data.vertices), polygons=len(obj.data.polygons),
                    materials=[s.name for s in obj.material_slots])
    return node


@contextmanager
def workspace(evidence, outputs):
    # Inherit the project's ACL. A private temp folder on Windows would
    # leave hard-linked assets unreadable by other users of the project.
    scratch = evidence / (".export-" + uuid4().hex)
    scratch.mkdir()
    try:
        yield scratch
    finally:
        check_path(scratch)
        for path in outputs:
            (scratch / path.name).unlink(missing_ok=True)
        scratch.rmdir()


def stage(context, directory, revision, target="", animated=False):
    if (not re.fullmatch(r"[A-Za-z][A-Za-z0-9_-]{0,63}", revision) or
            re.fullmatch(r"CON|PRN|AUX|NUL|COM[0-9]|LPT[0-9]", revision, re.I)):
        raise ValueError("Choose a portable revision name without a path or extension.")
    if animated and target:
        raise ValueError("Leave the static scene path blank for an animated import.")
    if not animated and (not target.startswith("/") or any(not p.strip() or p in {".", ".."}
                                                          for p in target.split("/")[1:])):
        raise ValueError("Use a scene hierarchy path such as /Harbour/Bridge.")
    objects = hierarchy(context, animated)
    project = project_root(directory)
    assets = project / "Assets" / FOLDER
    evidence = project / FOLDER
    for folder in (assets, evidence):
        folder_meta = folder.with_suffix(".meta")
        if os.path.lexists(folder_meta):
            check_path(folder_meta, file=True)
            if not os.path.lexists(folder):
                raise FileExistsError(f"Orphan folder metadata: {folder}")
        check_path(folder, create=True)
    fbx = assets / (revision + ".fbx")
    preview = evidence / (revision + ".preview.json")
    manifest = evidence / (revision + ".manifest.json")
    meta = fbx.with_suffix(".fbx.meta")
    for path in (fbx, meta, preview, manifest):
        if os.path.lexists(path):
            raise FileExistsError(f"Choose another revision. Already exists: {path}")

    source = fbx.relative_to(project).as_posix()
    request = {"sourceAsset": source} if animated else {
        "action": "preview", "sourceAsset": source,
        "target": {"hierarchyPath": target}, "materials": "keep", "capture": False,
    }
    # Export outside Assets. Publish complete files with no-replace semantics,
    # FBX last, so an Editor watching Assets cannot import a partial stream.
    outputs = (manifest, fbx) if animated else (preview, manifest, fbx)
    settings = EXPORT.copy()
    types = {"EMPTY", "MESH"}
    if animated:
        types.add("ARMATURE")
        settings.update(bake_anim=True, bake_anim_use_all_actions=False,
                        bake_anim_use_nla_strips=False, bake_anim_simplify_factor=0.0,
                        bake_anim_step=1.0, add_leaf_bones=False)
        scene = context.scene
        request["animation"] = dict(action=objects[0].animation_data.action.name,
                                    bones=len(objects[0].data.bones),
                                    start=scene.frame_start, end=scene.frame_end,
                                    fps=scene.render.fps / scene.render.fps_base)
    with workspace(evidence, outputs) as scratch:
        model = scratch / fbx.name
        with context.temp_override(selected_objects=objects):
            result = bpy.ops.export_scene.fbx(filepath=str(model), object_types=types, **settings)
        if result != {"FINISHED"}:
            raise RuntimeError("Blender cancelled FBX export.")
        with model.open("rb") as stream:
            digest = hashlib.file_digest(stream, "sha256").hexdigest()
        report = {
            "blender": bpy.app.version_string, "sourceAsset": request["sourceAsset"],
            "sha256": digest, "bytes": model.stat().st_size, "settings": settings,
            "objects": [describe(obj) for obj in objects],
        }
        if animated:
            report["animation"] = request["animation"]
        for path, data in ((preview, request), (manifest, report)):
            if path not in outputs:
                continue
            (scratch / path.name).write_text(json.dumps(data, indent=2, allow_nan=False) + "\n",
                                             encoding="utf-8")
        for path in outputs:
            check_path(path.parent)
            check_path(scratch / path.name, file=True)
            if os.path.lexists(meta):
                raise FileExistsError(f"Refusing to reuse {meta}")
            os.link(scratch / path.name, path)
    return request


class EXPORT_SCENE_OT_unity_stage(bpy.types.Operator):
    bl_idname = "export_scene.unity_stage"
    bl_label = "Stage Unity Model Revision"

    project: bpy.props.StringProperty(name="Project root", subtype="DIR_PATH", options={"SKIP_SAVE"})
    revision: bpy.props.StringProperty(name="New revision", options={"SKIP_SAVE"})
    target: bpy.props.StringProperty(name="Unity scene path", options={"SKIP_SAVE"})
    animated: bpy.props.BoolProperty(name="Skinned model and active action", options={"SKIP_SAVE"})

    def invoke(self, context, event):
        return context.window_manager.invoke_props_dialog(self, width=500)

    def execute(self, context):
        try:
            request = stage(context, self.project, self.revision, self.target, self.animated)
        except (ValueError, RuntimeError, OSError) as exc:
            self.report({"ERROR"}, str(exc))
            return {"CANCELLED"}
        self.report({"INFO"}, "Staged " + request["sourceAsset"])
        return {"FINISHED"}


# One local session and one outstanding request. No persistent timers across files.
_live = None


def read_packet(path):
    check_path(path, file=True)
    with path.open("rb") as stream:
        raw = stream.read(4097)
    if len(raw) > 4096:
        raise ValueError("Oversized Blender request.")
    value = json.loads(raw.decode("utf-8"))
    if not isinstance(value, dict):
        raise ValueError("Expected a JSON object.")
    return value


def publish(path, value):
    check_path(path.parent)
    data = json.dumps(value, allow_nan=False).encode("utf-8")
    if len(data) > 65536:
        raise ValueError("Oversized Blender response.")
    temp = path.parent / (uuid4().hex + ".tmp")
    with temp.open("xb") as stream:
        stream.write(data)
    try:
        check_path(temp, file=True)
        os.link(temp, path)
    finally:
        check_path(path.parent)
        temp.unlink()


def selection(context):
    selected = list(context.selected_objects)
    summary = dict(mode=context.mode, count=len(selected),
                   selected=[dict(name=obj.name, type=obj.type) for obj in selected[:32]])
    for key, animated in (("static", False), ("animated", True)):
        try:
            objects = hierarchy(context, animated)
            summary[key] = dict(ready=True, objects=len(objects),
                                meshes=sum(obj.type == "MESH" for obj in objects))
            if animated:
                summary[key]["action"] = objects[0].animation_data.action.name
        except ValueError as exc:
            summary[key] = dict(ready=False, reason=str(exc))
    return summary


def dispatch(context, project, exports, request):
    action = request.get("action")
    if action == "inspect" and len(request) == 1:
        return selection(context)
    if action != "export" or not exports:
        raise ValueError("Only inspection is enabled. Re-arm with export permission to stage files.")
    if (request.keys() - {"action", "revision", "target", "animated"} or
            not isinstance(request.get("revision"), str) or
            not isinstance(request.get("animated", False), bool) or
            not isinstance(request.get("target", ""), str)):
        raise ValueError("Invalid export parameters.")
    return stage(context, project, request["revision"], request.get("target", ""),
                 request.get("animated", False))


def arm(directory, exports=False):
    global _live
    if _live:
        raise ValueError("Disarm the current Blender session first.")
    project = project_root(directory)
    check_path(project / FOLDER, create=True)
    box = project / FOLDER / "Live"
    check_path(box, create=True)
    marker = dict(session=uuid4().hex, expires=int(time.time() * 1000) + 900000,
                  exports=exports, blender=bpy.app.version_string)
    publish(box / "session.json", marker)
    _live = (project, box, marker, set())
    bpy.app.timers.register(poll, first_interval=0.25)


@bpy.app.handlers.persistent
def disarm(*_):
    global _live
    if bpy.app.timers.is_registered(poll):
        bpy.app.timers.unregister(poll)
    if _live:
        _, box, marker, _ = _live
        _live = None
        try:
            path = box / "session.json"
            if read_packet(path) == marker:
                path.unlink()
        except (OSError, ValueError, RecursionError):
            pass


def poll():
    if not _live:
        return None
    project, box, marker, seen = _live
    now = int(time.time() * 1000)
    try:
        if now >= marker["expires"] or len(seen) >= 512 or read_packet(box / "session.json") != marker:
            disarm()
            return None
        request = read_packet(box / (marker["session"] + ".request.json"))
        nonce = request.pop("id", None)
        deadline = request.pop("deadline", None)
        if (not isinstance(nonce, str) or not re.fullmatch("[a-f0-9]{32}", nonce) or
                nonce in seen or request.pop("session", None) != marker["session"] or
                type(deadline) is not int or not now < deadline <= min(now + 60000, marker["expires"])):
            return 0.25
        seen.add(nonce)
        reply = dict(id=nonce, session=marker["session"], action=request.get("action"))
        try:
            reply["result"] = dispatch(bpy.context, project, marker["exports"], request)
        except Exception as exc:
            reply["error"] = str(exc)[:1024]
        publish(box / (nonce + ".reply.json"), reply)
    except (OSError, ValueError, RecursionError):
        # No request or unreadable packet. Never follow links or consume partial data.
        pass
    return 0.25


class EXPORT_SCENE_OT_unity_live(bpy.types.Operator):
    bl_idname = "export_scene.unity_live"
    bl_label = "Arm Unity MCP for 15 minutes"
    project: bpy.props.StringProperty(name="Trusted project root", subtype="DIR_PATH", options={"SKIP_SAVE"})
    exports: bpy.props.BoolProperty(name="Allow staging selected hierarchy to Assets", options={"SKIP_SAVE"})

    def invoke(self, context, event):
        return context.window_manager.invoke_props_dialog(self, width=500)

    def execute(self, context):
        try:
            arm(self.project, self.exports)
        except (ValueError, RuntimeError, OSError) as exc:
            self.report({"ERROR"}, str(exc))
            return {"CANCELLED"}
        self.report({"INFO"}, "Unity MCP armed. Disarm from File > Export.")
        return {"FINISHED"}


class EXPORT_SCENE_OT_unity_stop(bpy.types.Operator):
    bl_idname = "export_scene.unity_stop"
    bl_label = "Disarm Unity MCP"

    def execute(self, context):
        disarm()
        return {"FINISHED"}


def menu(self, context):
    self.layout.operator(EXPORT_SCENE_OT_unity_stage.bl_idname)
    self.layout.operator((EXPORT_SCENE_OT_unity_stop if _live else EXPORT_SCENE_OT_unity_live).bl_idname)


def register():
    bpy.utils.register_class(EXPORT_SCENE_OT_unity_stage)
    bpy.utils.register_class(EXPORT_SCENE_OT_unity_live)
    bpy.utils.register_class(EXPORT_SCENE_OT_unity_stop)
    bpy.app.handlers.load_pre.append(disarm)
    bpy.types.TOPBAR_MT_file_export.append(menu)


def unregister():
    disarm()
    if disarm in bpy.app.handlers.load_pre:
        bpy.app.handlers.load_pre.remove(disarm)
    bpy.utils.unregister_class(EXPORT_SCENE_OT_unity_stop)
    bpy.utils.unregister_class(EXPORT_SCENE_OT_unity_live)
    bpy.types.TOPBAR_MT_file_export.remove(menu)
    bpy.utils.unregister_class(EXPORT_SCENE_OT_unity_stage)


if __name__ == "__main__":
    register()
