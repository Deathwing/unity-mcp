"""Prepare a fresh Unity test host or verify its NUnit EditMode report."""

import argparse
from collections import Counter
import json
from pathlib import Path
import shutil
import xml.etree.ElementTree as ET


ROOT = Path(__file__).resolve().parents[1]
PACKAGE = "com.mcp.unity-mcp"
ASSEMBLY = "UnityMCP.Editor.Tests.dll"


def prepare(project):
    source = ROOT / "unity-plugin"
    if project.resolve().is_relative_to(source):
        raise ValueError("Choose a fresh project directory outside unity-plugin.")
    project.mkdir(parents=True, exist_ok=False)
    (project / "Assets").mkdir()
    packages = project / "Packages"
    packages.mkdir()
    template = ROOT / "examples" / "observatory"
    settings = project / "ProjectSettings"
    settings.mkdir()
    shutil.copyfile(template / "ProjectSettings/ProjectVersion.txt", settings / "ProjectVersion.txt")
    # A new Unity project defaults to the legacy input manager. Enable both
    # backends before the first compile so Input System tests see their devices.
    (settings / "ProjectSettings.asset").write_text(
        "%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n--- !u!129 &1\n"
        "PlayerSettings:\n  m_ObjectHideFlags: 0\n  serializedVersion: 30\n"
        "  activeInputHandler: 2\n",
        encoding="utf-8",
    )
    manifest = json.loads((template / "Packages/manifest.json").read_text(encoding="utf-8"))
    # Unity resolves embedded packages directly from Packages/<package name>.
    del manifest["dependencies"][PACKAGE]
    manifest["testables"] = [PACKAGE]
    shutil.copytree(source, packages / PACKAGE)
    (packages / "manifest.json").write_text(json.dumps(manifest, indent=2) + "\n", encoding="utf-8")
    print(f"Prepared {project.resolve()}")


def verify(report):
    root = ET.parse(report).getroot()
    if root.tag != "test-run" or root.get("failed") != "0" or root.get("inconclusive") != "0":
        raise ValueError("Expected a complete NUnit run with zero failed or inconclusive tests.")
    if root.get("result") not in {"Passed", "Skipped", "Skipped:Ignored"}:
        raise ValueError(f"Unexpected NUnit run result: {root.get('result')}")
    assembly = root.find(f".//test-suite[@type='Assembly'][@name='{ASSEMBLY}']")
    if assembly is None or assembly.find("properties/property[@name='platform'][@value='EditMode']") is None:
        raise ValueError(f"Could not find the EditMode assembly {ASSEMBLY}.")
    counts = Counter(case.get("result") for case in assembly.iter("test-case"))
    if not counts["Passed"] or set(counts) - {"Passed", "Skipped"}:
        raise ValueError(f"Unexpected package test results: {dict(counts)}")
    for result in ("Passed", "Skipped"):
        if counts[result] != int(assembly.attrib[result.lower()]):
            raise ValueError("Package assembly totals disagree with the individual test results.")
    print(f"{ASSEMBLY}: {counts['Passed']} passed, {counts['Skipped']} skipped, 0 failed.")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    commands = parser.add_subparsers(dest="command", required=True)
    commands.add_parser("prepare", help="Create a new disposable host").add_argument("path", type=Path)
    commands.add_parser("verify", help="Check an NUnit XML result file").add_argument("path", type=Path)
    args = parser.parse_args()
    try:
        (prepare if args.command == "prepare" else verify)(args.path)
    except (OSError, ValueError, KeyError, ET.ParseError) as error:
        parser.exit(1, f"{error}\n")
