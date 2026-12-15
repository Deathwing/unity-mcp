import "./test-temp.js";
import test from "node:test";
import assert from "node:assert/strict";
import * as fs from "node:fs/promises";
import * as path from "node:path";
import { tmpdir } from "node:os";
import { PNG } from "pngjs";
import { assertRenderedText, parseTsv } from "./rendered-text.js";
import { validCheckpoint } from "./player-journey-visual.js";

test("OCR requires a bounded normalized crop and gives partial reads no authority", async t => {
	const dir = await fs.mkdtemp(path.join(tmpdir(),"mcp-ocr-"));
	t.after(() => fs.rm(dir,{recursive:true,force:true}));
	const check = {expected:"SCORE 784",region:[0,0,1,.5]};
	assert.equal(validCheckpoint({ name:"read",ocr:check }),true);
	for (const args of [{ region:[0,.9,.3,.2] },{ minConfidence:2 },{ command:"player_input" },{ expected:"  " }])
		assert.equal(validCheckpoint({name:"read",ocr:{...check,...args}}),false);
	const frame = new PNG({width:64,height:32});
	frame.data.fill(255);
	frame.data[20] = 45;
	const read = async (score:number) => parseTsv("5\t1\t1\t1\t1\t1\t1\t1\t1\t1\t99\tSCORE\n5\t1\t1\t1\t1\t2\t1\t1\t1\t1\t"+score+"\t784");
	const sample = (n:number) => assertRenderedText(frame, check, path.join(dir,n+".png"), undefined,undefined, () => read(n));
	assert.equal((await sample(93)).status,"matched");
	assert.equal((await sample(40)).status,"inconclusive");
	const hidden = await assertRenderedText(frame,{ ...check,region:[0,.5,1,.5] },path.join(dir,"hidden.png"));
	assert.equal(hidden.status,"mismatch");
	assert.ok("method" in hidden && hidden.method === "uniform-pixels");
});
