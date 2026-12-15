"""Replay a reviewed mapping and three Windows save files on an isolated Linux server."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import secrets
import socket
import stat
import subprocess
import sys
import tempfile
import time
from contextlib import contextmanager


def require(condition, why):
    if not condition:
        raise RuntimeError(why)


def digest(data):
    return hashlib.sha256(data).hexdigest()


def discover(folder, process, label):
    end = time.monotonic() + 45
    while time.monotonic() < end:
        require(process.poll() is None, "Server exited before discovery")
        for ad in folder.glob("unity-mcp-player.*." + str(process.pid) + ".port"):
            metadata = ad.lstat()
            require(stat.S_ISREG(metadata.st_mode) and stat.S_IMODE(metadata.st_mode) == 0o600 and
                    metadata.st_uid == os.getuid() and metadata.st_size < 65536, "Invalid discovery file")
            data = json.loads(ad.read_text(encoding="utf-8-sig"))
            require(data.get("pid") == process.pid and data.get("playerId") == label and
                    data.get("product") == "Asterion" and data.get("protocol") == 3 and data.get("token"),
                    "Discovery identity mismatch")
            return data
        time.sleep(0.1)
    raise RuntimeError("Timed out waiting for server discovery")


@contextmanager
def player(executable, archive_exe_hash):
    require(digest(executable.read_bytes()) == archive_exe_hash, "Unexpected server executable")
    with tempfile.TemporaryDirectory(prefix="ferry-mapping-") as home:
        tmp = Path(home) / "temp"
        tmp.mkdir(mode=0o700)
        label = "review-" + secrets.token_hex(10)
        env = dict(HOME=home, TMPDIR=str(tmp), TMP=str(tmp), TEMP=str(tmp),
                   XDG_CONFIG_HOME=home + "/config", XDG_CACHE_HOME=home + "/cache",
                   XDG_DATA_HOME=home + "/data", XDG_RUNTIME_DIR=str(tmp),
                   PATH="/usr/bin:/bin", LANG="C", UNITY_MCP_PLAYER_ID=label, UNITY_MCP_LAB_SEED="14")
        command = [str(executable)]
        command.extend(["-batchmode", "-nographics", "-job-worker-count", "1",
                        "-mcpPlayerId", label, "-logFile", home + "/player.log"])
        child = subprocess.Popen(command, cwd=str(executable.parent), env=env, stdin=subprocess.DEVNULL,
                                 stdout=subprocess.DEVNULL, stderr=subprocess.STDOUT, start_new_session=True)
        try:
            ad = discover(tmp, child, label)
            with socket.create_connection(("127.0.0.1", int(ad["port"])), timeout=10) as sock:
                with sock.makefile("rb") as incoming:
                    def rpc(request):
                        sock.sendall((json.dumps(request) + "\n").encode())
                        line = incoming.readline(4194305)
                        require(0 < len(line) <= 4194304, "Invalid server response length")
                        return json.loads(line)

                    welcome = rpc(dict(type="hello", token=ad["token"]))
                    require(welcome.get("type") == "welcome" and welcome.get("playerId") == label and
                            welcome.get("protocol") == 3 and welcome.get("platform") == "LinuxServer" and
                            welcome.get("unityVersion") == ad["unityVersion"], "Wrong server")
                    def call(tool, expect_rejection=False, **params):
                        request_id = secrets.token_hex(8)
                        response = rpc(dict(type="tool_call", id=request_id, tool=tool, params=params, timeoutMs=7000))
                        require(response.get("id") == request_id, "Mismatched command response")
                        if expect_rejection:
                            require("missing fact battery" in response.get("error", "").lower(),
                                    "Expected the missing battery check to reject the save")
                            return
                        result = response.get("result")
                        require(isinstance(result, dict) and "error" not in result, tool + " failed")
                        return result
                    yield call, welcome["unityVersion"], child.pid
        finally:
            if child.poll() is None:
                child.terminate()
                try:
                    child.wait(timeout=6)
                except subprocess.TimeoutExpired:
                    child.kill()
                    child.wait(timeout=6)


def move(call, action):
    current = call("ferry_inspect")
    require(not current["busy"] and action in current["available"], "Ineligible action " + action)
    save = current["save"]
    result = call("ferry_step", action=action, generation=current["generation"],
                  expectedSequence=save["sequence"], fingerprint=save["fingerprint"])
    require(result["success"] and result["sequence"] == save["sequence"] + 1, "Step failed " + action)
    end = time.monotonic() + 20
    while time.monotonic() < end:
        state = call("ferry_inspect")
        if not state["busy"]:
            return state
        time.sleep(0.1)
    raise RuntimeError("Travel timeout")


def normalized(save):
    return dict(save, values=sorted(save["values"], key=lambda pair: pair["key"]))


def verify(executable, sha256, broken, reference, repaired):
    require(sys.platform == "linux" and os.getuid() != 0, "Use an unprivileged Linux account")
    require(all(0 < len(s) <= 65536 for s in (broken, reference, repaired)), "Expected three small save files")
    original, expected, corrected = map(json.loads, (broken, reference, repaired))
    require(normalized(corrected) == normalized(expected), "Repaired state differs from the reference")
    require([p["value"] for p in expected["values"] if p["key"] == "battery"] == ["crane"], "Wrong checkpoint")
    omitted = dict(expected, values=[p for p in expected["values"] if p["key"] != "battery"])
    require(normalized(omitted) == normalized(original), "Original differs beyond the missing battery")
    start = time.monotonic()
    pids = set()
    with player(executable, sha256) as (call, unity, pid):
        pids.add(pid)
        move(call, "pick_up")
        state = move(call, "install_crane")
        require(state["save"] == expected, "The same two steps did not reproduce the Windows mission state")
        checkpoint = call("ferry_checkpoint")["checkpoint"].encode()
        require(checkpoint == reference, "Linux and Windows encoders did not produce identical bytes")
    actions = ["remove_crane", "walk_dock", "install_beacon", "signal_ferry"]
    for save in (checkpoint, repaired):
        with player(executable, sha256) as (call, version, pid):
            require(version == unity and pid not in pids, "Expected a new process running the same engine")
            pids.add(pid)
            initial = call("ferry_inspect")["save"]
            call("ferry_restore", expect_rejection=True, checkpoint=broken.decode())
            require(call("ferry_inspect")["save"] == initial, "Rejected checkpoint changed the fresh state")
            restored = call("ferry_restore", checkpoint=save.decode())
            require(normalized(restored["save"]) == normalized(expected), "Restore changed the checkpoint")
            for action in actions:
                final = move(call, action)
            require(final["won"] and [p["value"] for p in final["save"]["values"] if p["key"] == "battery"]
                    == ["beacon"], "Ferry did not arrive with one battery at the beacon")
    return dict(format="ferry-reviewed-linux-v1", unity=unity, platform="LinuxServer", seed=14,
                executableSha256=sha256, originalSha256=digest(broken), acceptedSha256=digest(checkpoint),
                repairedSha256=digest(repaired), actions=actions, rejectedOriginal=2, safeRestores=2,
                freshProcessesStopped=len(pids), elapsedMs=round((time.monotonic() - start) * 1000))


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("executable", type=Path)
    parser.add_argument("sha256")
    for option in ("broken", "reference", "repaired"):
        parser.add_argument(option, type=Path)
    args = parser.parse_args()
    print(json.dumps(verify(args.executable.resolve(), args.sha256, args.broken.read_bytes(),
                            args.reference.read_bytes(), args.repaired.read_bytes())))
