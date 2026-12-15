# Local mission QA reports

Collect JSON receipts from each test host in one directory and generate a single HTML report. The report opens offline, with its styles and PNG thumbnails embedded. Keep the evidence directory alongside it for links to full screenshots, replays and source receipts. The generator runs locally and makes no network requests.

Run the generator from the Unity MCP checkout.

```sh
node --import tsx scripts/mission-report.ts <bundle>/manifest.json --out <bundle>/report.html
```

The command prints the number of submitted runs and steps, the number of explicitly unavailable stages, and the SHA-256 of the manifest. An existing report produced by this generator can be regenerated. A different document at the output path is preserved. Validation failures produce a nonzero exit code. A recorded test failure appears in the HTML and does not itself prevent report generation.

## Manifest

A bundle can collect different builds, operating systems, hardware and test sessions. Give each run a distinct ID. Repeated trials belong to the run that observed them. When a physical device or signed build is unavailable, record the missing platform and stage explicitly and explain why.

```json
{
  "schemaVersion": 1,
  "title": "Mission verification",
  "runs": [{"file":"windows/run.json"}],
  "unavailable": [
    {"platform":"macOS","stage":"Player validation","reason":"No macOS runner contributed evidence to this bundle."}
  ],
  "redact": ["private host alias"]
}
```

Each `runs` entry accepts an optional `sha256` for the *exact bytes* of the run JSON. A mismatch stops generation. An empty `runs` list is valid if the manifest declares unavailable stages. The generator computes a digest for every run and displays it alongside the manifest digest. These identify input bytes. They do not authenticate the originating machine.

## Add a native Mac run

The [Last Ferry Mac kit](../showcase/QA/macOS/README.md) creates a portable receipt. In the exported folder on a Mac with Node 22 and Unity 6000.6.4f1, run `bash "Last Ferry QA.command"`. The last line names the receipt. The raw logs, builds and saves stay on the test host.

1. Compare the source digest in `run.json` under `build.fingerprint` with the kit's `source.sha256`. Keep results from different inputs separate.
2. Copy the receipt to `macOS/run.json` inside the report directory. Append `{"file":"macOS/run.json"}` to the manifest's `runs` array.
3. Check how far the run got. A failure during import leaves player traversal untested. Keep the corresponding entry in `unavailable` until the player actually runs. A failed traversal belongs in the results.
4. Regenerate the report and inspect the Mac steps. A complete run includes three solo policies, a save and reload, a comparison with the faulty build, a repaired checkpoint and a two-player handoff.

## Run receipt

The following example describes the input format. Replace its values with observations from the target run.

```json
{
  "schemaVersion": 1,
  "id": "Windows receiver, first build",
  "platform": "Windows",
  "device": {"os":"Windows","model":"Local test host"},
  "build": {"name":"Development player","unity":"6000.6.4f1"},
  "steps": [
    {
      "name":"Reload saved mission",
      "status":"blocked",
      "reason":"The sample contains no captured reload.",
      "evidence":[{"kind":"receipt","path":"reload.json","label":"Reload receipt"}]
    }
  ]
}
```

| Field | What to supply |
| --- | --- |
| `id`, `platform` | A unique public run label and platform. Avoid identifying host or account names. |
| `startedAt` | Optional ISO 8601 timestamp with timezone from the source run. |
| `device` | Optional `model`, `os`, `cpu`, `gpu` and positive integer `memoryMB`. Use the hardware actually exercised. |
| `build` | Optional `name`, `unity`, `server`, `plugin`, hexadecimal `commit`, 64-character hexadecimal `sha256` and free-form `fingerprint`. Label component-specific fingerprints. Only put a build digest in `sha256` if it belongs to the tested build. |
| `steps` | Ordered observations with `name` and one of `passed`, `failed`, `blocked`, `skipped`. Add `reason` for a failed assertion, missing prerequisite or skip. |
| `durationMs` | Optional measured wall time for the step. |
| `metric`, `samplesMs` | Optional measurement name and raw timing samples in milliseconds for that metric on that step. Step wall time and timing samples are shown separately. |
| `evidence` | Optional list of `{kind,path,label?,sha256?}`. Screenshot paths accept PNG. Replays accept JSON, JSONL, NDJSON, ZIP, MP4 and WebM. Receipts and traces accept JSON, JSONL, NDJSON, XML, CSV, TXT and LOG. |

Run references use paths relative to the manifest. Evidence uses paths relative to its run file. Use forward slashes. All inputs must resolve inside the manifest directory, including after resolving links. A missing attachment, unsupported format or mismatched attachment digest produces an evidence notice at the affected step. The submitted step outcome stays visible. Missing input run JSON or a malformed schema prevents generation. The report limits JSON files to 8 MiB each, run files to 128, steps to 1,000 per run and timing samples to 100,000 per step. Files over 512 MiB are listed as unavailable. For PNG previews the limit is 48 images, 8 MiB each, up to 9 megapixels. Other eligible screenshots remain available as links.

## Reading the result

- The opening counts use submitted step verdicts. The failed and blocked index links directly to the corresponding observation.
- A run's badge takes the first applicable status in the order failed, blocked, skipped, passed. Stages declared unavailable in the manifest have their own table and do not inflate pass totals.
- Each timing distribution shows its sample count, minimum, median, nearest-rank p95 and maximum. The bars divide the measured range into ten equal-width bins. The generator never pools measurements from different steps or machines.
- PNG thumbnails are decoded, scaled and re-encoded to remove image metadata. The file identity disclosure contains the digest and size of the original evidence file.
- Visible text is escaped. Private device fields such as hostname and username are omitted, and their supplied values are masked in visible text. Common account paths, email addresses, IPv4 addresses and credential patterns are masked. Add exact identifying strings to the manifest's `redact` list, including any aliases specific to your hosts.
- Evidence links point to the original files. Review their contents and screenshot pixels before sharing a bundle. Paths containing recognized sensitive text are withheld. Writing the HTML outside the bundle also withholds evidence links while retaining inline thumbnails and hashes.

The reporter does not launch a player, infer unseen build versions or rerun a failed test. Use the actual build, device and outcome from each contributing collector.
