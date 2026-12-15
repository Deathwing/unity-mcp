# Verify a save repair through Unity MCP Studio

The ferry's regression fixture deliberately drops the battery owner at the crane. This test keeps `ASTERION_BROKEN_SAVE` enabled in **every** player build. The only reviewed change removes the code that strips the owner from the existing snapshot. The shipping game and the regression fixture in your checkout stay unchanged.

## Run on Windows

Use Node 22, `npm ci` in the package root and an activated Unity 6000.6.4f1 Editor with Windows support. Choose a new, short output path with room for an imported project and three development builds. From the package root, run

```powershell
node --import tsx showcase/QA/SourceReview/run.mjs "C:\Program Files\Unity\Hub\Editor\6000.6.4f1\Editor\Unity.exe" "C:\Temp\FerryReview"
```

Append `--linux` to build a Linux x86-64 dedicated server from the accepted source. This needs the Linux Dedicated Server module. The option only builds the server locally. It does not contact a test host.

1. The runner stages the same input inventory as the [Mac QA kit](../macOS/README.md) in a new directory. Its Editor script exists only in the staged project. The launcher opens one batch Editor at a time with the MCP listener disabled.
2. Studio prepares and inspects a source-only alternative, applies it, then verifies that the accepted review and source survived recompilation. It reverts that review in the same Editor session and compares the original and reverted bytes.
3. The runner builds the exact captured versions from `Library/MappingReview` in separate Editor launches. Each version must match its recorded SHA-256 before and after the build. The staged source ends in its original state on success.
4. It creates a project-local Playtest Lab manifest in the copy, pins the executables and complete archives, then runs the [seed-14 comparison](../../../docs/ferry-solo.md) twice. Each comparison uses five fresh player processes and isolated profiles. It requires the original save to fail validation without changing the new session, and both the corrected encoder and a separately repaired copy to recover the cell and bring the ferry home.
5. The second comparison uses the reverted source. Both comparisons must produce byte-identical defective saves. They must also agree on the accepted save and repaired copy.

Inspect `builds.json` for the Studio change, source digests, build IDs and define. `windows.json` records the archive hashes, both comparison outcomes, save digests and relative run names. Use `showcase/Library/UnityMCP/Journeys/<run>/` for raw evidence. The two corrected saves may order the facts differently, so the verifier compares their normalized state. A failed stage exits nonzero. Keep the output directory for diagnosis and choose a new directory for the next run.

## Replay the accepted mapping on Linux

On a compatible Linux x86-64 host, use an unprivileged account and Python 3.9 or later. Transfer the complete `showcase/Builds/Review/linux/` directory, preserving permissions, and verify its integrity against a trusted copy. Copy `verify-linux.py` and the three JSON files below from the same successful Windows comparison. Set `EXE_SHA256` to the `builds.linux.sha256` value from `builds.json`. This identifies the executable only. Keep an independent digest for the entire archive.

```sh
python3 verify-linux.py ./linux/LastFerry "$EXE_SHA256" \
  suspect-original-save.json reference-original-save.json repaired-copy.json
```

One fresh server repeats the recorded pickup and crane actions and compares its encoded checkpoint byte for byte with Windows. A second process checks rejection of the original, restores the accepted checkpoint and wins. A third process checks rejection again, restores the separately repaired copy and wins. The verifier prints a JSON receipt and stops each process. This tests deterministic replay of the seed-14 actions. Route planning is exercised by the Windows comparisons.
