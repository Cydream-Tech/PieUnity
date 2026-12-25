---
name: pie-unity-mcp
description: Standard Model Context Protocol (MCP) stdio bridge for PieUnity (`com.pie.agent`). Exposes live Unity Editor & Player capabilities (scene query/edit, Undo guardrails, Unity Test Runner, PlayMode, Behavior Trees, Game-Use) to Claude Code, Cursor, Pie CLI, or any MCP client.
---

# PieUnity MCP Bridge (`pie-unity-mcp`)

`pie-unity-mcp.mjs` projects any live Unity Editor or Player running `com.pie.agent` (`PieDevRpcServer`) as a standard **MCP JSON-RPC 2.0 stdio server** — zero external dependencies, automatic instance discovery from `~/.pie-unity/instances`, and automatic RPC token refresh across Unity Domain Reloads.

## Client Configuration

### Claude Code / Cursor / Pie CLI (`mcp.json`)

```json
{
  "mcpServers": {
    "pie-unity": {
      "command": "node",
      "args": [
        "<path-to-com.pie.agent>/Skills/pie-unity-mcp/pie-unity-mcp.mjs",
        "--project",
        "<path-to-unity-project>"
      ]
    }
  }
}
```

### CLI Flags

- `--project <path>`: prefer the Unity instance matching this project path (auto-selects runtime over editor when PlayMode is active)
- `--instance <id>`: target a specific `instanceId`
- `--port <port>` / `--token <token>`: connect directly to an explicit local RPC port
- `--url <http://host:port>`: connect directly to a remote/LAN Unity Editor or Development Player (pair with `--token <tok>` or `PIE_UNITY_RPC_TOKEN`; embedded credentials in `--url` are rejected; start the target Unity Player with `-pieRpcBindHost <host|+>` or `PIE_UNITY_RPC_ALLOW_REMOTE=1`)
- `--namespace <ns>`: optional capability namespace filter (e.g. `unity.scene`, `unity.test`, `behavior_tree`)

### Remote / LAN Player (`mcp.json`)

```json
{
  "mcpServers": {
    "pie-unity-remote": {
      "command": "node",
      "args": [
        "<path-to-com.pie.agent>/Skills/pie-unity-mcp/pie-unity-mcp.mjs",
        "--url",
        "http://192.168.1.50:8091"
      ],
      "env": {
        "PIE_UNITY_RPC_TOKEN": "<rpc-token>"
      }
    }
  }
}
```

## Exposed MCP Surface

- **Built-in Meta Tools**: `pie_unity_instances`, `pie_unity_health`
- **Dynamic Unity Tools**: every non-deprecated tool from `/manifest` (including `unity_scene_query`, `unity_scene_object_edit`, `unity_scene_undo_checkpoint`, `unity_scene_undo_revert`, `unity_test_run`, `unity_test_status`, `unity_script_run`, `behavior_tree_*`, `game_use_run`) with JSON Schema `inputSchema` and `readOnlyHint` / `destructiveHint` annotations
- **Live MCP Resources**: `unity://instances`, `unity://health`, `unity://manifest`, `unity://scenes`

## Domain Reload Safety

Read-only tools automatically re-read rotated tokens from `~/.pie-unity/instances` and retry across transient `compiling` / `503` reload windows. Mutating tools fail closed on transient errors so edits are never blindly duplicated.
