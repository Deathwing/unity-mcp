#!/bin/bash
set -euo pipefail
umask 077
here=$(cd "$(dirname "$0")" && pwd -P)
if [ -d "$here/unity-mcp/showcase/QA/macOS" ]; then
    src="$here/unity-mcp"
else
    src=$(cd "$here/../../.." && pwd -P)
fi
helpers="$src/showcase/QA/macOS"
if [ "${1:-}" = --export ] && [ "$#" = 2 ]; then
    exec node "$helpers/stage.mjs" export "$src" "$2"
fi
[ "$#" = 0 ] || exit 2
[ "$(uname -s)" = Darwin ] && [ "$(node -p 'process.versions.node.split(".")[0]')" = 22 ] || { echo 'Requires macOS and Node 22.' >&2; exit 2; }
work=$(mktemp -d "${TMPDIR:-/tmp}/Last-Ferry-QA-XXXXXXXX")
work=$(cd "$work" && pwd -P)
logs="$work/logs"
repo="$work/unity-mcp"
project="$repo/showcase"
mkdir "$logs"
stage=source
finish() {
    local rc=$?
    trap - EXIT
    node "$helpers/receipt.mjs" "$work" "$stage" "$rc" || rc=1
    printf 'Run receipt: %s\n' "$work/run.json"
    exit "$rc"
}
trap finish EXIT
date -u '+%Y-%m-%dT%H:%M:%SZ' >"$logs/started"
node "$helpers/stage.mjs" stage "$src" "$repo" >"$logs/source"
if [ "$src" = "$here/unity-mcp" ]; then cmp "$logs/source" "$here/source.sha256"; fi
cd "$repo"
version=$(awk '/^m_EditorVersion:/{print $2}' showcase/ProjectSettings/ProjectVersion.txt | tr -d '\r')
case "$version" in 6000.*) ;; *) exit 2;; esac
unity=${FERRY_UNITY:-"/Applications/Unity/Hub/Editor/$version/Unity.app/Contents/MacOS/Unity"}
[ -x "$unity" ]
export UNITY_MCP_DISABLE=1
stage=dependencies
npm ci --no-audit --no-fund >"$logs/npm.log" 2>&1
editor() { "$unity" -batchmode -nographics -buildTarget StandaloneOSX -projectPath "$project" -logFile "$logs/$stage.log" "$@"; }
stage=import
editor -quit
grep -F "Initialize engine version: $version (" "$logs/import.log" >/dev/null
stage=editmode
editor -runTests -testPlatform EditMode -testResults "$logs/editmode.xml"
xml="$logs/editmode.xml"
[ "$(xmllint --xpath 'string(/test-run/@failed)' "$xml")" = 0 ]
[ "$(xmllint --xpath 'string(/test-run/@inconclusive)' "$xml")" = 0 ]
for fixture in ExpeditionTests Asterion.Tests.FerryTests Asterion.Tests.FerryGenerationTests Asterion.Tests.FerryFlowTests; do
    count=$(xmllint --xpath "count(//test-case[@classname='$fixture' and @result='Passed'])" "$xml")
    [ "$count" -gt 0 ]
    printf '%s %s\n' "$fixture" "$count" >>"$logs/fixtures"
done
passes=$(xmllint --xpath 'string(/test-run/@passed)' "$xml")
[ "$passes" -gt 0 ]
printf '%s\n' "$passes" >"$logs/tests"
stage=development
editor -executeMethod FerryBuild.BuildMac -quit
stage=reproduction
editor -executeMethod FerryBuild.BuildMacRegression -quit
stage=manifest
node --import tsx --input-type=module - "$project" <<'NODE'
import assert from 'node:assert/strict';
import {execFileSync} from 'node:child_process';
import {createHash} from 'node:crypto';
import {readFile,writeFile} from 'node:fs/promises';
import {join} from 'node:path';
import {resolveLabBuild} from './src/playtest-lab-player.ts';
const root=process.argv[2], builds={};
for (const name of ['Mac','MacReproduction']) {
    const app='Builds/LastFerry/'+name+'/LastFerry.app';
    const binary=execFileSync('/usr/libexec/PlistBuddy',['-c','Print CFBundleExecutable',join(root,app,'Contents/Info.plist')],{encoding:'utf8'}).trim();
    assert(/^[a-zA-Z0-9][a-zA-Z0-9 _.()-]{0,127}$/.test(binary));
    const executable=app+'/Contents/MacOS/'+binary;
    builds[name]={executable,sha256:createHash('sha256').update(await readFile(join(root,executable))).digest('hex')};
}
const file=join(root,'ProjectSettings/UnityMCPPlaytestLab.json');
const config={allowLaunch:true,profileAware:true,builds}, signal=new AbortController().signal;
await writeFile(file,JSON.stringify(config),{flag:'wx'});
for (const name of Object.keys(builds)) builds[name].archiveSha256=(await resolveLabBuild(root,name,signal)).archiveSha256;
assert.notEqual(builds.Mac.archiveSha256,builds.MacReproduction.archiveSha256);
await writeFile(file,JSON.stringify(config,null,2));
for (const name of Object.keys(builds)) await resolveLabBuild(root,name,signal);
NODE
stage=trials
node --import tsx scripts/ferry-solo.mts trials "$project" Mac 3 1 >"$logs/trials.jsonl" 2>"$logs/trials.err"
stage=invariant
node --import tsx scripts/ferry-solo.mts invariant "$project" Mac >"$logs/invariant.jsonl" 2>"$logs/invariant.err"
stage=compare
node --import tsx scripts/ferry-solo.mts compare "$project" MacReproduction Mac >"$logs/compare.jsonl" 2>"$logs/compare.err"
stage=crew
node --import tsx scripts/ferry-crew.mts "$project" Mac 2 >"$logs/crew.jsonl" 2>"$logs/crew.err"
stage=complete
