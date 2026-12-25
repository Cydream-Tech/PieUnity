---
name: pie-unity-rpc
description: Connect to a local or remote LAN pie-unity instance for Unity project discovery, health checks, manifest lookup, and a small set of stable RPC/tool calls. Use when working on a Unity project that imports pie-unity.
---

# Pie Unity RPC

Canonical source: this skill ships with the `com.pie.agent` Unity package under `Skills/pie-unity-rpc`. Use the copy from the current Unity project's resolved package so the helper, host manifest, and protocol version stay aligned. Do not use a copied global skill.

Use the helper script `pie-unity-rpc.js` to talk to local or remote LAN `pie-unity` instances. Prefer the shell-style host workflow:

1. Discover instances
2. Select the target project or instance
3. Check health
4. Read only the manifest slice you need, including protocol/schema metadata
5. Query or inspect Unity state
6. Edit the scene, read logs, refresh Unity after file changes, or run a frame-scheduled Unity script task
7. Verify the result

Do not dump the full manifest unless the user explicitly asks for it. If the helper prints `skillProtocolWarning`, report the warning and prefer read-only inspection until the host/helper mismatch is resolved.

Script resource: `pie-unity-rpc.js`

The helper prints TOON by default for concise agent-readable results. Add `--json` to any command when another program needs the unchanged JSON envelope, or `--full` to disable display truncation. Run the helper with no arguments or `help` to see available commands. Unknown flags fail with `UNKNOWN_FLAG`.

Command templates below use `<script>` as a placeholder for the resolved script path in the current host.

## Resolve the Package Skill

From a Unity project root that imports `com.pie.agent`, locate this skill in the resolved package:

1. `Packages/com.pie.agent/Skills/pie-unity-rpc/SKILL.md`
2. `Library/PackageCache/com.pie.agent@*/Skills/pie-unity-rpc/SKILL.md`
3. `Library/PackageCache/com.pie.agent*/Skills/pie-unity-rpc/SKILL.md`

If no package copy exists, ask the user to open the Unity project once so Unity resolves packages. Run the adjacent `pie-unity-rpc.js`; do not add a project-local launcher or install a user-skill copy.

## Discover

```bash
node <script> instances
node <script> instances --project "/abs/path/to/project"
```

Selection behavior:

- if there is only one active instance, the helper uses it automatically
- `--project` is treated as a matching hint, not only as an exact path
- for `tool` and `rpc` commands without `--project`, `--instance`, `--port`, or `--url`, the helper inspects candidate manifests and selects the only host that exposes the requested capability
- if multiple candidates remain, the helper returns a structured candidate list; show it and ask the user which instance to use
- prefer `--instance` when the user already knows the target instance ID
- when PlayMode/runtime is alive, expect the helper to surface the runtime owner as the primary discoverable host

## Health

```bash
node <script> health --project "/abs/path/to/project"
node <script> health --instance "<instance-id>"
node <script> health --url "http://192.168.1.50:8091" --token "<rpc-token>"
```

## Remote / LAN Unity Hosts

To target a Unity Development Player or Editor running on another machine (Windows/Linux LAN, Android `adb forward`, or iOS USB tunnel) without local `~/.pie-unity/instances` discovery:

1. Start the target Unity Development Player with `-pieRpcBindHost <host|+>` (or `PIE_UNITY_RPC_ALLOW_REMOTE=1` with optional `PIE_UNITY_RPC_BIND_HOST`, defaulting to `+`). Release non-Development builds stay loopback-only.
2. Pass `--url <http://host:port>` together with `--token <tok>` or the `PIE_UNITY_RPC_TOKEN` environment variable. Embedded credentials in `--url` (`http://user:pass@...`) are rejected.

```bash
PIE_UNITY_RPC_TOKEN="<rpc-token>" node <script> health --url "http://192.168.1.50:8091"
PIE_UNITY_RPC_TOKEN="<rpc-token>" node <script> manifest --url "http://192.168.1.50:8091" --namespace unity
```

Explicit `--url` targets never silently fall back to local instance discovery or overwrite your explicit token from `~/.pie-unity/instances`.

## Manifest

Read only what you need:

```bash
node <script> manifest --project "/abs/path/to/project"
node <script> manifest --project "/abs/path/to/project" --namespace chat
node <script> manifest --project "/abs/path/to/project" --name unity_project_inspect
```

The host manifest reports `manifestSchemaVersion` and `skillProtocolVersion`. For unfamiliar work, inspect the relevant namespace before calling mutating tools. Prefer project-specific namespaces, such as `voxmod`, over generic Unity editing tools when they are available. If no runtime host namespace exists, use `unity_script_run` with `ctx.runtime` for zero-registration runtime inspection instead of assuming raw globals such as `VX`, `CS`, or `puer` are a stable public contract.

## Host Workflow

Prefer the host commands over raw `tool` names:

```bash
node <script> query --project "/abs/path/to/project" --data '{"scope":"scene_object","name":"Main Camera","limit":1}'
node <script> inspect --project "/abs/path/to/project" --data '{"target":{"path":"Main Camera"}}'
node <script> edit --project "/abs/path/to/project" --data '{"action":"create_scene_object","name":"CubeA","primitiveType":"Cube","x":0,"y":1,"z":0}'
node <script> log-read --project "/abs/path/to/project" --data '{"source":"active","tailLines":120,"contains":"error"}'
```

For Unity project files, use normal Pie file tools rooted at the Unity project. The RPC helper deliberately does not provide separate project file read/write commands.

## Script Run

Use `script-run` for async JavaScript tasks that should execute inside Unity. The script must define `export async function run(ctx, args)`. Await frame boundaries with `await ctx.nextFrame()`, `await ctx.waitFrames(n)`, or `await ctx.waitSeconds(s)`, and await engine/host calls such as `ctx.query`, `ctx.inspect`, `ctx.edit`, `ctx.host(...).call(...)`, and `ctx.runtime.call(...)`. The command returns after the task completes, fails, or times out.

```bash
node <script> script-run --project "/abs/path/to/project" --data '{"script":"export async function run(ctx, args) { return await ctx.query({ scope: \"scene_object\", limit: 3 }); }"}'
node <script> script-run --project "/abs/path/to/project" --data '{"script":"export async function run(ctx, args) { for (let i = 0; i < 60; i++) { ctx.log(\"frame\", i); await ctx.nextFrame(); } return { ok: true }; }","totalTimeoutMs":10000,"maxFrames":120}'
```

Sequential awaited host/engine calls automatically yield their already computed result to the next native frame when the task-local wall-time slice reaches 4ms. Native actions still run immediately, once; yielding delays delivery, not application. This internal soft budget is separate from `perStepTimeoutMs`, `totalTimeoutMs`, and `maxFrames` (which still count automatic yields). Explicit waits retain their counts. Cancellation can reject delivery after an edit applied; inspect `appliedOperations` before retrying, and catching cancellation does not permit further edits.

This is not a global frame-time guarantee: `Promise.all` and unawaited calls retain immediate side effects; synchronous ctx helpers, rollback's internal destroy loop, and a single expensive native call cannot be soft-preempted. Prefer sequential `await` calls and explicit waits for pacing. Slice timing uses Unity `Time.realtimeSinceStartupAsDouble`, with monotonic performance/clamped wall-clock fallback; it does not change timestamps or hard deadlines.

Do not pass C#, shader source, or raw file contents to `script-run`. Use normal Pie file tools for Unity project files, then call `unity_refresh` through `tool` if Unity must import changed assets. Do not write long synchronous loops. Express long goals as short async steps that await between frames. Scene edits applied before a failure are reported through `partial`/`appliedOperations`; `await ctx.rollback()` best-effort destroys objects the run created.

For a task that must be cancelled externally, use `rpc --method unity_script_start` with the same script payload. It returns a `taskId` immediately. Use `rpc --method unity_script_status --data '{"taskId":"..."}'` to inspect it and `rpc --method unity_script_cancel --data '{"taskId":"...","reason":"..."}'` to cancel it. Inspect `appliedOperations` after cancellation before retrying.

For zero-registration runtime work, prefer `ctx.runtime` path inspection and calls:

```js
export async function run(ctx, args) {
  const members = ctx.runtime.members("CS.IJsEnvironment.Environment");
  const result = await ctx.runtime.call("CS.IJsEnvironment.Environment.ReloadAllMods", []);
  return { members, result };
}
```

When a runtime host namespace exists in the manifest, `ctx.host(...)` remains the structured higher-level option:

```js
export async function run(ctx, args) {
  const result = await ctx.host("voxmod").call("reload_all_mods", { force: true });
  return result;
}
```

## Play Mode Game View Movie

For a short movie of the actual Game View, first inspect `manifest --namespace unity.capture`, enter unpaused Play Mode, and keep the Game View rendering, then use the single `unity_game_view_movie` operation. `start` is nonblocking. Retain its `recordingId`: both `status` and `stop` require that exact id. Frames are pumped only after `WaitForEndOfFrame`; poll `status` until `completed`, or use `stop` to finalize early. The output is an H.264 MP4 under the project's owned `Library/Pie/Captures` directory, with optional Play Mode `AudioListener` AAC audio (`includeAudio` defaults to `true`; pass `includeAudio: false` for silent capture). It contains the vertically correct Game View including screen-space UI/overlays; it never substitutes an individual camera render or desktop/window recording.

```bash
node <script> tool --project "/abs/path/to/project" --tool unity_game_view_movie --data '{"action":"start","durationSeconds":5,"frameRate":15,"maxWidth":1280,"includeAudio":true}'
node <script> tool --project "/abs/path/to/project" --tool unity_game_view_movie --data '{"action":"status","recordingId":"<id>"}'
node <script> tool --project "/abs/path/to/project" --tool unity_game_view_movie --data '{"action":"stop","recordingId":"<id>"}'
```

Bounds are 0.25–15 seconds, 1–30 fps, and 64–1920 requested maximum width. Output preserves the source aspect ratio without upscaling and fits inside the requested `maxWidth` × 1920 maximum height; codec dimensions are even (for example, a 1080×2400 Game View with the default `maxWidth: 1280` records at 864×1920). Only one recording may run at once. `outputPath` is deliberately empty while recording and on every failure (including zero-frame/empty output), and becomes non-empty only after successful encoder finalization. Treat `framesEncoded`, `encodedDurationSeconds`, `wallDurationSeconds`, `fileBytes`, `hasAudio`, `audioSamplesEncoded`, and terminal `error` as authoritative; a busy Editor may encode fewer frames than requested. `hasAudio` is `true` only when `includeAudio` is enabled and an active `AudioListener` was tapped into the AAC track. Capture fails and deletes partial output if Play Mode pauses/exits, capture/encoding fails, the watchdog expires, the domain reloads, or the Editor quits.

## Raw Tool / RPC

Use raw `tool` or `rpc` when the shell-style commands do not cover what you need. Prefer manifest-discovered project namespaces over generic Unity editing tools when they are available. Do not hand-edit Unity prefab YAML or serialized asset references when an RPC tool exists.

## Retry Behavior

The helper automatically retries when `pie-unity` reports temporary unavailability during compilation or domain reload. Use `--wait-ms` to override the default polling delay.

When using `rpc --method pie_chat.set_config`, the helper waits for the Unity-side `configAppliedVersion` ack when available, then adds a short settle window before returning. Use `--config-settle-ms` to override that delay if needed.

## Guidance

- Start with `instances` if the target Unity project is not yet confirmed.
- Start with `health` if the project is known.
- Read this skill contract first. Do not start by scanning the local repo or helper source code unless the task is explicitly about the repo/tooling itself.
- If a command returns an ambiguous instance error, present the candidate list and ask the user to choose one instance.
- Read `manifest --namespace unity` or `manifest --namespace unity.script` before using unfamiliar host commands.
- Read capability descriptions instead of assuming behavior from host mode. Editor and runtime hosts are both just live tool hosts.
- Once the target `projectPath` is known, keep filesystem exploration scoped to that Unity project. Do not search unrelated repo directories to rediscover the project.
- For scene setup with named objects such as `Player`, `Goal`, or `Main Camera`, start with `query` for exact names before creating anything.
- If `query` finds exactly one match, reuse and update it instead of creating a duplicate.
- If `query` finds multiple matches, do not create another duplicate; inspect/select one explicit result or ask the user.
- Prefer `query -> inspect -> edit -> inspect` over ad-hoc menu execution. Use `edit` actions `add_component`, `remove_component`, `set_component_enabled`, and `set_component_property` for common scene object component changes instead of writing one-off script-run code.
- Use normal file tools with the Unity project root for project text files; do not route file access through Unity RPC.
- Read helper source code only when command behavior is unclear after reading this skill contract or manifest output.
- After editing C# scripts under `Assets`, call `tool --tool unity_refresh --data {}` if needed, then expect a brief compile/domain-reload window. Re-check `health` or retry the next host command instead of assuming Unity is stuck. If compile/runtime errors appear, use `log-read` instead of guessing.
- Prefer `script-run` when the task needs filtering, derived values, or multi-frame composition inside Unity.

## Smoke Test

Recommended minimum verification sequence:

```bash
node <script> health --project "/abs/path/to/project"
node <script> manifest --project "/abs/path/to/project" --namespace unity
node <script> tool --project "/abs/path/to/project" --tool chat_send --data '{"text":"respond with exactly pong"}'
node <script> tool --project "/abs/path/to/project" --tool chat_get_state
node <script> tool --project "/abs/path/to/project" --tool chat_get_messages
```

Expected result:

- `chat_get_state` eventually returns `isBusy: false`
- the final assistant message contains the expected response
