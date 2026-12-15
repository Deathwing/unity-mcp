import assert from "node:assert/strict";
import { createHash } from "node:crypto";
import { chmod, lstat, mkdir, readFile, realpath, writeFile } from "node:fs/promises";
import { dirname, join, relative, resolve } from "node:path";
import { fileURLToPath } from "node:url";

const here = dirname(fileURLToPath(import.meta.url));
const [mode, source, destination] = process.argv.slice(2);
assert(["stage", "export"].includes(mode) && source && destination);
const root = await realpath(source);
const out = resolve(destination);
await mkdir(out, { mode: 0o700 });
const repo = mode === "stage" ? out : join(out, "unity-mcp");
const files = (await readFile(join(here, "source-files.txt"), "utf8")).trim().split(/\r?\n/);
const digest = createHash("sha256");
assert.equal(new Set(files).size, files.length);
for (const name of files.sort()) {
    assert(!name.split("/").some(part => !part || part === "." || part === "..") && !/[\\:\x00-\x1f]/.test(name));
    const file = join(root, name);
    assert.equal(relative(root, await realpath(file)), relative(root, file));
    assert((await lstat(file)).isFile());
    const bytes = await readFile(file);
    digest.update(JSON.stringify([name, createHash("sha256").update(bytes).digest("hex")]) + "\n");
    const target = join(repo, name);
    await mkdir(dirname(target), { recursive: true });
    await writeFile(target, bytes, { flag: "wx" });
}
const hash = digest.digest("hex");
if (mode === "export") {
    const helpers = join(repo, "showcase/QA/macOS");
    await mkdir(helpers, { recursive: true });
    for (const name of ["Last Ferry QA.command", "README.md", "source-files.txt", "stage.mjs", "receipt.mjs"]) {
        const content = await readFile(join(here, name));
        await writeFile(join(helpers, name), content, { flag: "wx" });
        if (name.endsWith(".command") || name === "README.md") await writeFile(join(out, name), content, { flag: "wx" });
    }
    await chmod(join(out, "Last Ferry QA.command"), 0o755);
    await writeFile(join(out, "source.sha256"), hash + "\n", { flag: "wx" });
}
console.log(hash);
