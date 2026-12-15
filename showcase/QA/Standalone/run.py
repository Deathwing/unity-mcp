"""Run four finite standalone QA phases. Requires an empty, explicitly created workspace."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import re
import subprocess
import sys


def digest(path):
    h = hashlib.sha256()
    with path.open("rb") as stream:
        for chunk in iter(lambda: stream.read(1024 * 1024), b""):
            h.update(chunk)
    return h.hexdigest()


def required(condition, reason):
    if not condition:
        raise ValueError(reason)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("executable", type=Path)
    parser.add_argument("workspace", type=Path)
    args = parser.parse_args()
    exe, workspace = args.executable.absolute(), args.workspace.absolute()
    required(os.name == "nt" and exe.is_file() and exe.name.lower() == "lastferry.exe", "Expected a Windows QA player.")
    required(workspace.is_dir() and re.fullmatch(r"ferry-watch-[a-f0-9]{32}", workspace.name)
             and not any(workspace.iterdir()), "Expected a fresh, empty ferry-watch-<32 lowercase hex> directory.")
    required(not workspace.is_relative_to(exe.parent), "Keep the QA workspace outside the build tree.")
    for d in [workspace, *workspace.parents]:
        required(not (d.lstat().st_file_attributes & 1024), "Use an ordinary local scratch directory.")
    required(not str(workspace).startswith("\\\\"), "Network shares are unsupported.")
    (workspace / "ferry-qa.marker").write_text("ferry-standalone-qa-v1\n", encoding="utf-8")
    # Hash names and bytes of the complete staged build, including the managed game assembly.
    required((exe.parent / "LastFerry_Data/Managed/Assembly-CSharp.dll").is_file(), "Missing Mono player data.")
    build = hashlib.sha256()
    for f in sorted(exe.parent.rglob("*"), key=lambda f: f.relative_to(exe.parent).as_posix()):
        if f.is_file():
            build.update(f.relative_to(exe.parent).as_posix().encode() + b"\0" + bytes.fromhex(digest(f)))
    summary = {"format":"ferry-standalone-suite-v1", "executableSha256":digest(exe),
               "buildTreeSha256":build.hexdigest(), "phases":[]}
    for route in ["dock","cliff"]:
        for phase in ["save","resume"]:
            case = route+"-"+phase
            env = dict(os.environ, FERRY_QA_WORKSPACE=str(workspace), FERRY_QA_CASE=case)
            info = subprocess.STARTUPINFO()
            info.dwFlags |= subprocess.STARTF_USESHOWWINDOW
            info.wShowWindow = subprocess.SW_HIDE
            result = subprocess.run([str(exe), "-batchmode", "-force-d3d11", "-screen-width", "1440",
                "-screen-height","900", "-logFile", str(workspace/(case+".log"))],
                env=env, cwd=workspace, startupinfo=info, stdin=subprocess.DEVNULL, timeout=90)
            receipt = workspace/route/(phase+".json")
            required(receipt.is_file(), f"{case}: no receipt (exit {result.returncode})")
            r = json.loads(receipt.read_text(encoding="utf-8-sig"))
            required(result.returncode == 0 and r["outcome"] == "passed" and r["format"] == "ferry-standalone-ui-v1"
                     and r["route"] == route and r["phase"] == phase and r["batch"] and not r["debugBuild"]
                     and r["graphics"] != "Null", f"{case}: phase failed; inspect local receipt")
            if phase == "save":
                required(r["observedTravelBusy"] and not r["won"], "Expected an intermediate crossing save.")
            else:
                required(r["won"] and r["steps"][-1]["name"] == "Safe harbor", "Expected UI completion.")
            summary["phases"].append({"case":case,"receipt":receipt.relative_to(workspace).as_posix(),
                "sha256":digest(receipt),"checkpointSha256":r["checkpointSha256"]})
    (workspace/"summary.json").write_text(json.dumps(summary,indent=2)+"\n",encoding="utf-8")
    print("Four standalone UI phases passed; see summary.json.")


if __name__ == "__main__":
    try:
        main()
    except (ValueError, KeyError, OSError, subprocess.TimeoutExpired) as e:
        sys.exit(str(e))
