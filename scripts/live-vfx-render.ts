import assert from "node:assert/strict";

type Call = (tool: string, params: Record<string, unknown>) => Promise<any>;

// GPU count readback can lag offscreen rendering. Prove contribution by hiding
// the actual VFX renderer and comparing the two camera renders instead.
export async function validateVfxRender(call: Call, target: unknown, outputPath: string): Promise<any> {
  const tick = await call("manage_editor", { action: "get_auto_tick" });
  const initial = await call("manage_editor", { action: "is_playing" });
  assert.equal(initial.isPlaying, false, "Live authoring checks require edit mode.");
  let previousBackground: boolean | undefined;
  async function settle(playing: boolean) {
    for (let attempt = 0; attempt < 60; attempt++) {
      const state = await call("manage_editor", { action: "is_playing" });
      if (state.isPlaying === playing && !state.inTransition) return;
      await new Promise(resolve => setTimeout(resolve, 500));
    }
    throw new Error(`Play mode failed to settle to ${playing}.`);
  }
  try {
    await call("manage_editor", { action: "set_auto_tick", mode: "always", intervalMs: 16 });
    await call("manage_editor", { action: "play" });
    await settle(true);
    await call("reflect", { action: "get_member", typeName: "UnityEngine.Application", memberName: "runInBackground" });
    const background = await call("run_command", { code: "var previous = Application.runInBackground; Application.runInBackground = true; return previous;" });
    assert.equal(typeof background.result, "boolean");
    previousBackground = background.result;
    await call("manage_vfx_graph", { action: "play", target });
    // Entering play mode loads GPU resources asynchronously. Warm up through
    // actual renders, allowing the editor to process frames between attempts.
    let contribution: any;
    for (let attempt = 0; attempt < 10; attempt++) {
      await new Promise(resolve => setTimeout(resolve, 500));
      await call("camera_capture", { view: "game", width: 1280, height: 720, outputPath, includeInlineImage: false });
      contribution = await call("capture_ab", { target, view: "game", mode: "hide", width: 1280, height: 720,
        outputPath: outputPath.replace(/\.png$/, "-vfx-diff.png"), includeInlineImage: false });
      if (contribution.visible && contribution.footprint.pixels > 0) break;
    }
    assert(contribution.visible && contribution.footprint.pixels > 0,
      "The edited GPU effect must contribute visible pixels to the rendered frame.");
    assert.equal(contribution.restored, true);
    return await call("manage_vfx_graph", { action: "get_info", target });
  } finally {
    try {
      try {
        if (previousBackground !== undefined)
          await call("run_command", { code: `Application.runInBackground = ${previousBackground}; return Application.runInBackground;` });
      } finally {
        await call("manage_editor", { action: "stop" });
        await settle(false);
      }
    } finally {
      await call("manage_editor", { action: "set_auto_tick", mode: tick.mode, intervalMs: tick.intervalMs });
    }
  }
}
