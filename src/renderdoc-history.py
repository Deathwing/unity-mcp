"""One local, read-only replay. Invoked only by pixel-history.ts."""
import json
import math
import os
import sys


def require(condition, message):
    if not condition:
        raise ValueError(message)


def rgba(value):
    return [round(float(n), 7) if math.isfinite(float(n)) else None for n in value.floatValue]


def inspect(rd, controller, query):
    api = controller.GetAPIProperties()
    require(api.pipelineType == rd.GraphicsAPI.D3D11 and api.pixelHistory,
            "This adapter needs a Direct3D 11 capture with pixel history.")
    resources = {r.resourceId: r.name[:180] for r in controller.GetResources()}
    textures = [t for t in controller.GetTextures() if t.creationFlags & rd.TextureCategory.ColorTarget]
    def target(t):
        return dict(id=str(t.resourceId), name=resources.get(t.resourceId), width=t.width, height=t.height,
                    format=t.format.Name(), samples=t.msSamp)
    result = dict(api="D3D11", version=rd.GetVersionString())
    if not query.get("target"):
        result.update(targets=[target(t) for t in textures[:64]], total=len(textures))
        return result
    matches = [t for t in textures if query["target"] in (str(t.resourceId), resources.get(t.resourceId))]
    require(len(matches) == 1, "Choose one unambiguous colour target by its listed ID or exact name.")
    tex = matches[0]
    require(tex.msSamp == 1 and tex.arraysize == 1 and tex.depth == 1 and tex.dimension == 2 and
            tex.format.compType in (rd.CompType.UNorm, rd.CompType.SNorm, rd.CompType.Float),
            "Use a single-sample, non-array normalized or float 2D colour target.")
    x, y, w, h = query["pixel"]
    require(w * tex.height == h * tex.width, "Frame aspect differs from this target. Select the matching uncropped frame.")
    x = ((2*x+1)*tex.width)//(2*w)
    y = ((2*y+1)*tex.height)//(2*h)
    actions = {}
    stack = list(controller.GetRootActions())
    while stack:
        action = stack.pop()
        actions[action.eventId] = action
        stack.extend(action.children)
    require(actions, "Capture has no events.")
    sub = rd.Subresource()
    controller.SetFrameEvent(max(actions), True)
    final = controller.PickPixel(tex.resourceId, x, y, sub, rd.CompType.Typeless)
    history = controller.PixelHistory(tex.resourceId, x, y, sub, rd.CompType.Typeless)
    result.update(target=target(tex), pixel=[x, y], final=rgba(final), total=len(history), events=[])
    flags = ("sampleMasked", "backfaceCulled", "depthClipped", "depthBoundsFailed", "viewClipped",
             "scissorClipped", "shaderDiscarded", "depthTestFailed", "stencilTestFailed", "predicationSkipped")
    start = query.get("offset", 0)
    for row in history[start:start + query.get("limit", 12)]:
        action = actions.get(row.eventId)
        marker = action.parent if action else None
        markers = []
        while marker and len(markers) < 6:
            if marker.customName:
                markers.append(marker.customName[:160])
            marker = marker.parent
        failed = [flag for flag in flags if getattr(row, flag, False)]
        passed = row.Passed()
        event = dict(event=row.eventId, fragment=row.fragIndex, passed=passed, rejectedBy=failed,
                     markers=markers, before=rgba(row.preMod.col), after=rgba(row.postMod.col))
        if action and action.flags & rd.ActionFlags.Drawcall:
            controller.SetFrameEvent(row.eventId, True)
            state = controller.GetD3D11PipelineState()
            om = state.outputMerger
            ds = om.depthStencilState
            shader = controller.GetPipelineState().GetShader(rd.ShaderStage.Pixel)
            event.update(shader=resources.get(shader, str(shader)), shaderId=str(shader),
                         depth=dict(enabled=ds.depthEnable, write=ds.depthWrites, test=str(ds.depthFunction),
                                    prior=row.preMod.depth if math.isfinite(row.preMod.depth) else None),
                         cull=str(state.rasterizer.state.cullMode))
            for slot, binding in enumerate(om.renderTargets):
                if getattr(binding, "resource", getattr(binding, "resourceId", None)) == tex.resourceId:
                    blend = om.blendState.blends[slot if om.blendState.independentBlend else 0]
                    event.update(slot=slot, blend=blend.enabled, writeMask=blend.writeMask)
                    break
        result["events"].append(event)
    return result


def replay(rd, query):
    capture = rd.OpenCaptureFile()
    try:
        status = capture.OpenFile(query["file"], "", None)
        require(status == rd.ResultCode.Succeeded, "RenderDoc could not read this capture.")
        require(capture.DriverName() == "D3D11", "Only D3D11 captures are supported.")
        require(capture.LocalReplaySupport() == rd.ReplaySupport.Supported, "Local replay is unsupported on this host.")
        status, controller = capture.OpenCapture(rd.ReplayOptions(), None)
        require(status == rd.ResultCode.Succeeded, "Could not open a local replay device.")
        try:
            return inspect(rd, controller, query)
        finally:
            controller.Shutdown()
    finally:
        capture.Shutdown()


def run():
    with open(os.environ["UNITY_MCP_PIXEL_REQUEST"], encoding="utf-8") as f:
        request = json.load(f)
    try:
        import renderdoc as rd
        standalone = request["standalone"]
        if standalone:
            rd.InitialiseReplay(rd.GlobalEnvironment(), [])
        try:
            answer = [replay(rd, q) for q in request["captures"]]
            data = json.dumps(answer, allow_nan=False)
        finally:
            if standalone:
                rd.ShutdownReplay()
    except Exception as exc:
        data = json.dumps(dict(error=(type(exc).__name__ + " " + str(exc))[:480]))
    with open(request["output"], "x", encoding="utf-8") as f:
        f.write(data)


try:
    run()
finally:
    # SystemExit also prevents qrenderdoc --python from opening its main window.
    sys.exit(0)
