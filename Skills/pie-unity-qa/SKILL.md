---
name: pie-unity-qa
description: Concurrent multi-instance Unity QA Farm runner (`pie-unity-qa-farm.mjs`) and commercial QA report / visual-diff generator (`pie-unity-qa-report.mjs`). Schedules scenario × seed matrices across local or remote LAN Unity Editor/Player instances with strict per-instance input lease isolation, crash quarantine, flake detection, Unity GTF 8.14 baseline diffing, and deduplicated defect reports.
---

# PieUnity Concurrent QA Farm (`pie-unity-qa-farm.mjs`)

Run Game-Use / Unity QA matrices across multiple local or remote LAN Unity Player or Editor instances simultaneously while keeping each instance's exclusive `PieInputSession` lease strictly isolated.

## Usage

```bash
# Discover available local Unity worker instances
node <path-to-com.pie.agent>/Skills/pie-unity-qa/pie-unity-qa-farm.mjs --list-workers

# Run a scenario x seed QA matrix in parallel across discovered local instances
node <path-to-com.pie.agent>/Skills/pie-unity-qa/pie-unity-qa-farm.mjs \
  --plan qa-matrix.json \
  --concurrency 4 \
  --json

# Run against remote / LAN Unity Development Players (started with -pieRpcBindHost <host|+>
# or PIE_UNITY_RPC_ALLOW_REMOTE=1). Pass --token / PIE_UNITY_RPC_TOKEN for a shared token,
# or append #<token> to an individual --worker-url for per-worker tokens.
PIE_UNITY_RPC_TOKEN="<rpc-token>" node <path-to-com.pie.agent>/Skills/pie-unity-qa/pie-unity-qa-farm.mjs \
  --worker-url "http://192.168.1.50:8091" \
  --worker-url "http://192.168.1.51:8091#<worker-2-token>" \
  --plan qa-matrix.json \
  --concurrency 2 \
  --json
```

## CLI Flags

- `--list-workers`: inspect explicit `--worker-url` targets (or discovered local workers when none are passed) without executing a plan
- `--plan <matrix.json>`: scenario × seed execution matrix
- `--registry-dir <dir>`: override local `~/.pie-unity/instances` discovery directory
- `--project <filter>`: filter discovered local instances by project path substring during `--plan` runs
- `--worker-url <http://host:port>[#<token>]`: add a remote/LAN Unity worker (repeatable; skips local discovery when explicit worker URLs are supplied; embedded URL credentials are rejected)
- `--token <tok>`: default RPC token for remote `--worker-url` targets (falls back to `PIE_UNITY_RPC_TOKEN`)
- `--concurrency <n>`: maximum parallel workers
- `--json`: emit machine-readable JSON output

## Commercial QA Report & Visual Diff Helper (`pie-unity-qa-report.mjs`)

The adjacent `pie-unity-qa-report.mjs` ESM module provides zero-dependency visual and reporting helpers used by decoupled Standalone Player QA runs:

- `evaluateVisualArtifactCase(...)`: decodes lossless PNG captures, checks anomaly/Y-flip orientation bands, resolves Unity GTF 8.14 tiered baselines (`<ColorSpace>/<Platform>/<API>/<case>.png` -> `Base/`), computes tolerance pixel diffs, and generates `Reference | Actual | Diff` triptych PNGs.
- `writeQaReportBundle(outDir, report)`: writes `report.json` (`pie.qa.player-report.v1`), `report.md`, and a self-contained `report.html` bundle.

## Plan Format (`qa-matrix.json`)

```json
{
  "scenarios": [
    {
      "id": "shop-ui-labyrinth",
      "name": "Shop Modal & ScrollView QA",
      "tool": "game_use_run",
      "seeds": [1, 2, 3],
      "payload": { "script": "..." }
    }
  ]
}
```
