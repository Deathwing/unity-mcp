"""Exercise the Unity CI scripts without starting an Editor."""

import json
from pathlib import Path
import runpy
import tempfile
import unittest
import xml.etree.ElementTree as ET


ci = runpy.run_path(str(Path(__file__).with_name("unity-editmode.py")))
PACKAGE = ci["PACKAGE"]
ASSEMBLY = ci["ASSEMBLY"]
ROOT = ci["ROOT"]


class EditModeCITests(unittest.TestCase):
    def setUp(self):
        directory = tempfile.TemporaryDirectory()
        self.addCleanup(directory.cleanup)
        self.directory = Path(directory.name)

    def test_prepare_embeds_checkout_and_enables_tests(self):
        host = self.directory / "host"
        ci["prepare"](host)
        packages = host / "Packages"
        manifest = json.loads((packages / "manifest.json").read_text())
        self.assertEqual(manifest["testables"], [PACKAGE])
        self.assertNotIn(PACKAGE, manifest["dependencies"])
        self.assertIn("com.unity.test-framework", manifest["dependencies"])
        self.assertIn("com.unity.inputsystem", manifest["dependencies"])
        player_settings = (host / "ProjectSettings/ProjectSettings.asset").read_text()
        self.assertIn("  activeInputHandler: 2", player_settings.splitlines())
        self.assertEqual(list((host / "Assets").iterdir()), [])
        version_file = Path("ProjectSettings/ProjectVersion.txt")
        self.assertEqual((host / version_file).read_bytes(),
                         (ROOT / "examples/observatory" / version_file).read_bytes())
        asmdef = Path("Tests/Editor/UnityMCP.Editor.Tests.asmdef")
        self.assertEqual((packages / PACKAGE / asmdef).read_bytes(), (ROOT / "unity-plugin" / asmdef).read_bytes())
        with self.assertRaises(FileExistsError):
            ci["prepare"](host)

    def test_receipt_requires_executed_package_tests(self):
        # Unity can mark a successful run with ignored cases as Skipped:Ignored.
        report = self.directory / "results.xml"
        for name, result, failed, accepted in [
            (ASSEMBLY, "Passed", "0", True),
            ("Other.Tests.dll", "Passed", "0", False),
            (ASSEMBLY, None, "0", False),
            (ASSEMBLY, "Skipped", "0", False),
            (ASSEMBLY, "Failed", "1", False),
            (ASSEMBLY, "Inconclusive", "0", False),
        ]:
            with self.subTest(name=name, result=result):
                root = ET.Element("test-run", result="Skipped:Ignored", failed=failed, inconclusive="0")
                skipped = int(result is not None) + int(result == "Skipped")
                suite = ET.SubElement(root, "test-suite", type="Assembly", name=name,
                                     passed=str(int(result == "Passed")), skipped=str(skipped))
                ET.SubElement(ET.SubElement(suite, "properties"), "property", name="platform", value="EditMode")
                if result:
                    ET.SubElement(suite, "test-case", result="Skipped")
                    ET.SubElement(suite, "test-case", result=result)
                ET.ElementTree(root).write(report)
                if accepted:
                    ci["verify"](report)
                else:
                    with self.assertRaises(ValueError):
                        ci["verify"](report)


if __name__ == "__main__":
    unittest.main()
