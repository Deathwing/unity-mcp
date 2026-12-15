import "./test-temp.js";
import assert from "node:assert/strict";
import test from "node:test";
import { compactRows } from "./compact-rows.js";

const rows = Array.from({length: 40}, (_, i) => ({
	instanceId: String(i), displayName: "🍵 / " + i, enabled: i % 2 === 0, parent: null,
	coordinates: [0, -1, 0.125], nested: {value:i}
}));

test("packed result paths survive unusual keys, repeated fields and nested arrays", () => {
	const source = { untouched: {columns:["user"],rows:[["data"]]}, items: [{"a/b": rows}, {["__proto__"]: rows}] };
	const full = JSON.stringify(source);
	const small = compactRows(full);
	assert.ok(Buffer.byteLength(small) < Buffer.byteLength(full) / 2);
	const { format, tables, data } = JSON.parse(small);
	assert.equal(format, "unity-mcp/rows-v1");
	assert.deepEqual(tables.map((t: {path:unknown}) => t.path), [["items",0,"a/b"],["items",1,"__proto__"]]);
	for (const {path, columns} of tables) {
		const list = path.reduce((obj: Record<string,unknown>, key:string) => obj[key], data);
		for (let i=0; i<list.length; i++) list[i] = Object.fromEntries(columns.map((k:string,j:number)=>[k,list[i][j]]));
	}
	assert.deepEqual(data,source);
});

test("root rows align reordered keys and keep null distinct from missing", () => {
	const list = [...rows];
	list[0] = {enabled:true, instanceId:"0", coordinates:[], displayName:"", nested:{value:0},parent:null};
	const packed = JSON.parse(compactRows(JSON.stringify(list)));
	assert.deepEqual(packed.tables[0].path, []);
	assert.equal(packed.data[3][1], "3");
	const hetero = JSON.stringify([...rows, {instanceId:"9", missing:true}]);
	assert.equal(compactRows(hetero), hetero);
});

test("small, noncanonical, oversize and unprofitable results stay byte-for-byte identical", () => {
	for (const original of [JSON.stringify(rows.slice(0,2)), JSON.stringify(rows,null,2), "hello".repeat(900),
		JSON.stringify(rows).replace("0.125","9007199254740993"), JSON.stringify(["x".repeat(4*1024*1024)]),
		JSON.stringify({ unrelated:" ".repeat(100000), rows })])
		assert.equal(compactRows(original),original);
});
