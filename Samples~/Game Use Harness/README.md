# Game Use Harness

A reference harness for `game_use_run`: adapt it to your game, keep the shape.

The harness is the only game-specific artifact in Game Use — three
deliverables (facts pipeline, option space, status rule) written as plain
data and functions. This sample plays the Three Sparks demo game through
synthesized keyboard input; swap the paths, facts and options for yours.

## What runs in a Player

Including the package makes Game Use available; it does not start an episode or open a remote listener. With no input or episode requested there is no Game Use input driver, virtual keyboard/mouse, log subscription, or per-frame sampler. Reading `PieInputHands.Status()` / `HeldKeys()` or `PieGameWatch.Collect(0)` does not activate them. This describes Game Use's own recurring work, not the package size, other Pie features, or the cost of explicitly querying status.

`playWithHarness` acquires input for one episode. By default it also starts the log/frame detectors; pass `detectors: false` for input only. At the native level, `PieGameWatch.Reset()` starts or clears observation **only during an owned input lease**. Outside it, `Reset` does nothing and `Collect` returns an empty snapshot, not logs from before or after the episode. Ending the lease (including cancellation, expiry or scene unload) restores input settings/devices and stops observation. Subscriptions are removed immediately; Unity destroys the disabled driver objects at the end of the frame. Direct legacy `Press` / `Hold` calls also count as explicit input; release held controls when done.

To disallow activation, call `Pie.GameUse.PieRuntimeOptions.SetGameUseAllowed(false)` on the Unity main thread. This process-local policy stops current Game Use input and observation; read the returned `ok` before assuming restoration succeeded. Passing `true` allows a future request but does not start one.

## Included pieces

- `InputOnlyHarness.mjs.txt`
  The input-only reference harness: reads `CS.PieCollectGame.Snapshot`
  each tick, offers the legal cardinal moves as facts, presses W/A/S/D
  through `CS.Pie.GameUse.PieInputHands.Press` (synthesized Input System
  events), confirms each move by re-reading the snapshot, and judges
  status from game state (`won`, move budget). A visited-sparks set keeps
  the distance facts honest after each pickup.
- `ApiHarness.mjs.txt`
  The API-actuation variant (`surface.act`) plus its explicit policy.
  This is sample-owned code, not a harness registry inside PieUnity.
- `ThreeSparksPolicy.mjs.txt`
  The historical spark-scoring policy as a `policySource` expression.
  Generic PieUnity defaults to first-listed and never interprets
  `collects_spark` or other game-specific facts itself. Pass this policy
  explicitly for the sample (and optionally as `fallbackPolicySource`).
- `HybridV2Harness.mjs.txt` + `HybridV2Policy.mjs.txt`
  The GameUse v2 reference template: uses `ctx.gameUse.createWorldMemory`
  (four channels + `ArchetypeCard` + bag sync + failure cooldowns),
  `ctx.gameUse.projectWorkingMemory` (quotas + salience + LOD pruning),
  and on-demand `harness.visual(obs)` (`shouldEscalateVisual` +
  `captureSmallFrame`). Pair `HybridV2Policy.mjs.txt` as `policySource`
  with `decisionApi` (and optional `visualDecisionApi` + `maxRemoteDecisions`)
  for hybrid 0ms-scripted + on-demand remote escalation.

## Suggested flow

1. Import this sample from Package Manager (or copy the file out of
   `Assets/Samples/...`).
2. Read your game the way the game-use skill teaches: scripts first,
   then live probes (`ctx.runtime.call` on your static accessors).
3. Adapt the harness: `readPath`/`resetPath` to your accessors,
   `observe` to your facts, `options` to your legal actions (each
   `run` confirms its own effect), `status` to your goal rule.
4. Run it through the agent with `game_use_run` (harnessSource, readPath,
   policySource or jev), or inline via `ctx.gameUse.playWithHarness`.
5. Iterate on facts when the report stalls; sediment working harnesses
   back into this folder or a project skill so the next session starts
   from a proven base.
