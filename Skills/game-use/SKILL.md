---
name: game-use
description: Play a Unity game toward a goal with the game-use decision loop - research the game, write a harness (facts, options, status), run it against scripted, generic decisionApi, hybrid scripted+decisionApi, or replay deciders, and report. Use when the user wants the agent to play a game, QA a system by playing it, or drive a character.
---

# Game Use

One loop, goal as the use: a QA goal ("verify the shop buy-back price") and a
role-play goal ("you are a cautious guard") are the same harness with different
words. You are the researcher; the loop is the player.

## The three deliverables (a harness)

For a goal you research the game and produce exactly three things:

1. **Facts pipeline** — what `observe()` reads each tick. Read game state
   directly (runtime calls, static fields, scene state). Facts the decider
   sees must be numbers/booleans/short strings; prefix private keys with `_`.
   Fact quality is the ceiling: with complete facts a deterministic policy
   wins; with partial facts the semantic decider improvises.
2. **Option space** — the action menu. Each option: a name, a one-sentence
   human description, its facts (where it leads), and a `run` that acts on
   the game (call a method, send input, drive a controller). Illegal options
   are simply not offered this tick. For text/parameterized actions (command
   bars, dialogue, chat), an option may optionally declare `inputHint` (and
   `inputRequired: true`) — `decisionApi` (`openai-compat` / `openai-responses`)
   and scripted policies (`{ choice, input }`) then pass the string via
   `context?.input` inside `run(surface, context)`.
3. **Status rule** — when the goal is `done`/`failed`, judged on game state
   (a counter, a position, a flag), never on the option history.

Optional: a `setup()` for reset/probes, a `plan` of steps for multi-step goals,
`progress(obs)` returning a stable game-defined progress token (score,
checkpoint, high-water mark), `visual(obs)` returning a low-res `VisualFrame`
only on blind spots (modal UI / unknown entity / stalled), and `tempo`
(decisions/second: 0.5 deliberate .. 8 reflex). With `progress`, changing
clocks or merely running an option does not reset the stall budget.

## Perception & Working Memory (v2)

For non-trivial 3D/open scenes, do not dump every scene object into `observe()`:
- **Unity C# side**: read authoritative game managers first (inventory, quests,
  UI/action-map, spawn/enemy registries), and use `Pie.GameUse.PieLayerProfile`
  (5-mask fail-closed physics masks with auto-derived `WalkBlockerMask`) +
  `Pie.GameUse.PieSpatialProbe<T>` (`epoch`-scoped `colliderInstanceId` O(1)
  cache, self-collider filtering, bounded `OverlapBounded`, `HasLineOfSight`,
  `EvaluateZone`) for spatial verification.
- **JS harness side**: use `ctx.gameUse.createWorldMemory()` (four channels:
  `env`, `actors`, `items`, `zones` + `ArchetypeCard` registry + freshness
  decay + action failure cooldowns) and `ctx.gameUse.projectWorkingMemory()`
  (channel quotas + salience ranking + role-based LOD pruning) so each tick's
  `situation` stays compact (`<= 10-12` key entities).
- **On-demand visual escalation**: keep ordinary ticks text-only; call
  `ctx.gameUse.shouldEscalateVisual(memory, { nowS })` and, only when it
  returns `{ escalate: true, reason }`, call
  `await ctx.gameUse.captureSmallFrame({ reason })` from `harness.visual(obs)`
  (or attach as `obs._visual`). `PlayLoop` forwards the frame to
  `request.visual`, strips raw `base64` before saving `DecisionRecord`, and
  persists at most the latest 2 keyframes as local files reported under
  `visual frames (pull via read_file if needed):` so the main agent never pays
  context bloat unless it explicitly pulls a frame with `read_file`.

## Workflow

1. Research: read the game's scripts (player controller, state managers,
   input handling); probe the live runtime with reads; note units and frames.
2. Write the harness against the game surface (reads/writes you verified).
3. Run it: `game_use_run` with the harness module source (default export
   or a named `harness` export), a `readPath`, and a decider —
   `policySource` (deterministic scripted policy), `decisionApi` (generic
   `systemone` / `openai-compat` / `openai-responses` endpoint, or
   `decisionApi: "default"` from `~/.pie/models.json`), both together for
   hybrid escalation, or legacy `jev: {key}`. The same
   call as a script is `ctx.gameUse.playWithHarness` in `unity_script_run`.
   Pass `resetPath` to start from a clean state and `runInBackground: true`
   for unattended runs. Both options also work on `playWithHarness`: input
   ownership is acquired first, then optional background/reset calls run before
   the original harness setup. Setup is called once; cancellation, exceptions,
   expired leases or revoked ownership stop it before observation. Reset must
   retain the lease (use an in-scene reset; author scene changes before running).
   The native session restores the pre-acquisition background setting. A false
   or omitted background option does not disable the owned session's temporary
   background routing. In the `game_use_run` form, observe/run bodies may
   reference `ctx` directly: the driver constructs the module inside a scoped
   async factory after acquisition, preserving module top-level await. Direct
   factories may also be async; cancellation/ownership is checked again after
   initialization. In direct scripts use `harness: ctx => ({ ... })`
   and close over that factory parameter, not the outer script ctx. This keeps
   late catch/finally branches bound to the original owner. Ambient method
   dispatch/waits cannot borrow an active GameUse lease; existing ordinary
   waits/results retain their original no-scope identity. Read-only query,
   inspect and runtime.get remain available to concurrent observers. Object
   harnesses remain valid when they use only surface.read/act, without ambient
   ctx calls. Start with the scripted policy if your facts already decide the
   game (free, exact); add `decisionApi` (and `visualDecisionApi` for blind-spot
   frames) when semantic judgment is needed (`jev` remains supported as a
   compatibility alias).
4. Read the report: outcome, decisions, where it stalled, what failed —
   plus detector findings (log errors, frame spikes) observed while
   playing. A QA verdict is the goal result AND the findings: "won, but
   logged 2 errors" is a bug report. A stall usually means missing facts
   or an option whose `run` lies - fix the harness, rerun. Convergence
   in 2-4 iterations is normal.
5. Report to the user: the verdict, the evidence, and the decision trail.

## Deciders

- `scripted` (`policySource` / `policy`) — deterministic policy as code, `0ms` /
  `$0`. Primary path for regression and clear tactical branches.
- `decision-api` (`decisionApi`) — generic low-cost remote decision endpoint
  supporting `protocol: "systemone"` (TypeSafe Jev & compatible),
  `protocol: "openai-compat"` (`/v1/chat/completions`), or
  `protocol: "openai-responses"` (`/v1/responses`),
  with built-in LRU cache and bounded retry. Prefer `decisionApi: "default"`
  (resolves `~/.pie/models.json` `gameUse.decision`) or
  `{ provider, modelId }` (auto-infers protocol & image capability from
  `~/.pie/models.json`) instead of passing plaintext `apiKey`; for
  `visualDecisionApi`, prefer a fast non-reasoning multimodal model (e.g.
  `gpt-6-luna`) for low in-loop latency.
- **Hybrid (`policySource` + `decisionApi`)** — both are first-class together:
  `policy` runs first; returning an option name executes at `0ms`/`$0`, while
  returning `null`/`undefined` escalates that single tick to `decisionApi`
  (optionally bounded by `maxRemoteDecisions` and routed to `visualDecisionApi`
  when `request.visual` is attached).
- `jev` — legacy shorthand for `decisionApi` (`protocol: "systemone"`).
- `replay` — recorded choices replayed in order; the test double.
- **Explore → Sediment (`evaluatePolicyOnTrace`)** — evaluate a candidate
  `scripted` policy offline against recorded exploration `decisions` (`0ms` /
  `$0`) to quantify coverage, agreement on covered ticks, disagreements, and
  avoided remote calls/tokens before promoting rules into regression.

## Rules

- The harness never talks to a model; it only declares options with facts.
- Status is read from the game, not inferred from what was attempted.
- One decision is cheap; a run is 30-200 decisions. Keep facts small.
- Do not widen the option space to "try everything": offer what is legal now.
- Reset the game before you verify: an already-won game proves nothing.

## The call, concretely

```js
export async function run(ctx) {
  const trail = [];
  const episode = await ctx.gameUse.playWithHarness({
    readPath: "CS.MyGame.Snapshot",   // static C# method returning state JSON
    maxSeconds: 60,                   // hard episode cap
    harness: ctx => ({
      goal: "Collect all three sparks",
      tempo: 1,                       // decisions/second; 0.5 deliberate .. 8 reflex
      stallSeconds: 12,               // no-progress budget before "stalled"
      async observe(surface) {
        const s = await surface.read("snapshot"); // parsed readPath JSON
        return { x: s.x, z: s.z, moves: s.moves, score: s.score, won: s.won };
      },
      options(obs) {
        // legal moves only (bounds + walls are game-specific); each option
        // carries facts the decider scores
        return [{ name: "move_north", description: "Step north to (0,1)",
          facts: { steps_to_goal: 6 },
          run: async () => {
            const ok = await ctx.runtime.call("CS.MyGame.Step", [0, 1]);
            await ctx.waitFrames(2);           // let the frame land
            return ok === true;                // confirm from the game, not hope
          } } ];
      },
      status(obs) {
        if (obs.won) return { state: "done", note: "all sparks", evidence: { score: obs.score } };
        if (obs.moves > 60) return { state: "failed", note: "wandered" };
        return { state: "running" };
      },
    }),
    policy: (request) => {              // your scripted policy; omit for first-listed
      let best, bestScore = Infinity;
      for (const [name, o] of Object.entries(request.options))
        if (o.facts.steps_to_goal < bestScore) { bestScore = o.facts.steps_to_goal; best = name; }
      return best;   // must be an offered option name, else the run rejects
    },
    onDecision: (r) => trail.push({ call: r.call, chosen: r.chosen, situation: r.request.situation }),
  });
  return { episode, trail }; // episode: { outcome, note, decisions, evidence }
}
```

Notes on the shape:
- `status` returns `{ state: "running" | "done" | "failed", note?, evidence? }` —
  a plain string does not parse; nonterminal ticks return `running`.
- `policy` (scripted) and `decisionApi` may be passed **together** for hybrid
  on-demand escalation (`policy` returns `null`/`undefined` to escalate a tick;
  pair with `maxRemoteDecisions` and optional `visualDecisionApi`). Legacy `jev`
  remains mutually exclusive with `policy` and `decisionApi`. Passing none runs
  the game-neutral first-listed policy. `fallbackPolicy` / `fallbackPolicySource`
  optionally overrides the same first-listed default for remote degradation.
  Game-specific scoring belongs in your policy or sample, never in PieUnity's core.
- An option's `run` acts on the game the way you verified while researching:
  close over the factory's scoped `ctx.runtime.call("CS.MyGame.Step", [dx, dz])` (or
  `CS.Pie.GameUse.PieInputHands.Press` for key synthesis). The `surface`
  argument is for reads; its `act` is only wired when a host-provided
  harness sets an act path, so don't rely on it in an inline harness.
- Record decisions with `onDecision` — the result also contains full
  `decisions` and option lifecycle `actions`; failed/cancelled tasks retain
  partial evidence. A long-running option receives an optional second
  `OptionRunContext`: check `cancelled` / `throwIfCancelled()` and register
  `onCleanup` so switching or ending the episode stops its controller.
- Timing: `tempo` bounds decisions/second; `stallSeconds` bounds no-progress
  ticks; `maxSeconds` bounds the whole episode. An option's `run` should
  confirm its own effect (e.g. wait a few frames and re-read) before
  returning true — editors drop frames under load.
