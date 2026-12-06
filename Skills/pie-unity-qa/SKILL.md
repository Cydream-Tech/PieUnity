---
name: pie-unity-qa
description: Concurrent multi-instance Unity QA Farm runner (`pie-unity-qa-farm.mjs`). Schedules scenario × seed matrices across parallel Unity Editor/Player instances with strict per-instance input lease isolation, crash quarantine, flake detection, and deduplicated defect reports.
---

# PieUnity Concurrent QA Farm (`pie-unity-qa-farm.mjs`)

Run Game-Use / Unity QA matrices across multiple local Unity Player or Editor instances simultaneously while keeping each instance's exclusive `PieInputSession` lease strictly isolated.

## Usage

```bash
# Discover available Unity worker instances
node <path-to-com.pie.agent>/Skills/pie-unity-qa/pie-unity-qa-farm.mjs --list-workers

# Run a scenario x seed QA matrix in parallel across discovered instances
node <path-to-com.pie.agent>/Skills/pie-unity-qa/pie-unity-qa-farm.mjs \
  --plan qa-matrix.json \
  --concurrency 4 \
  --json
```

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
