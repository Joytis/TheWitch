---
name: mp-soak
description: Multiplayer smoke test + error resolution — launch a local 2-4 seat fastmp party (headless, one BirdDebug bot per seat) through a full run, skim every seat's logs for state divergences / exceptions / stalls, fix confirmed bugs, re-run the same seed to verify, repeat until the budget is spent. Argument picks the party - "all-witches" or "mixed" (random characters, at least one Witch). Use when the user says "/mp-soak", "multiplayer smoke test", "MP soak", "test the Witch in multiplayer", or wants desync hunting.
---

# MP soak

Unattended multiplayer soak. `tools/mp-soak.ps1` launches a local party (1 fastmp host + clients, all `--headless`, each with its own Godot log and bot log) and every seat is driven by the BirdDebug multiplayer bot (`-bird-mpsoak`, [BirdDebug/BirdDebugCode/MpSoak.cs](../../../BirdDebug/BirdDebugCode/MpSoak.cs) + `MpSoakCombat.cs` + `MpSoakRooms.cs`). The bot only uses the synchronized entry points the UI uses (card play / potion / end turn through the action queue synchronizer, screens by clicking), so the game's checksum tracker is a real desync detector: a `State divergence` line is a lockstep bug, never bot noise.

## Arguments

`/mp-soak <party> [budget] [branch] [players]`, any order:
- **party** (required; ask if missing): `all-witches` → `-Party AllWitches` (every seat the Witch) · `mixed` → `-Party Mixed` (each seat random from Ironclad / Silent / Defect / Necrobinder / Regent / Witch, at least one Witch; the roll is seeded by the run seed, so a re-run of a seed replays the same party).
- **budget**: `2h`, `90m`; default `1h`. Caps *starting* runs; a run in flight finishes (≈ 30 min for a full 4-seat run).
- **branch**: `public` / `beta`; default `public`. Alternate branches across runs only if the user asks for both.
- **players**: `2`–`4`; default `4`.

## Tools

- `tools/mp-soak.ps1 -Party <AllWitches|Mixed> -Players <n> -Branch <b> -OutDir <dir> [-Seed <s>] [-Build publish] [-Minutes 60] [-NoGod] [-Windowed]`
  - Builds (and with `-Build publish` exports the Witch `.pck`), always rebuilds BirdDebug, launches the party (host first, clients staggered), waits, then writes `<OutDir>/<seed>/summary.json` and prints one line per seat. Exit 0 = every seat reached the game over screen, 0 divergences, 0 unfiltered `[ERROR]`s.
  - Once any seat exits, the others get 90 s to log their own verdict, then are stopped (one seat's failure ends the party's usefulness).
- Per seat in `<OutDir>/<seed>/`: `p<i>-<role>.godot.log` (full engine + mod log), `p<i>-<role>.bot.log` (`[MpSoak]` decisions + base AutoSlay handler lines), roles `host`, `c1000`, `c1001`, `c1002`.
- `summary.json`: `party`, `seed`, `ok`, and per seat `character`, `exitCode`, `ok`, `verdict` (`[MpSoak] RESULT ok|failed ...`), `lastFloor`, `divergences`, `failure` (the RESULT failed block incl. the bot's state dump), `lastActions[]`, `errors[]` (count / message / first stack frame, noise-filtered).
- `-bird-mpsoak-god` is on by default: lockstep survival buffs (999 Plating + Regen turn 1, +200 Strength from turn 3) applied inside `Hook.AfterPlayerTurnStart` on every client, so a random-playing party survives to the end. `-NoGod` only when the user wants deaths/game-over paths exercised.

## Protocol

**0. Setup (once).** Parse the arguments (ask for the party if absent). `OutDir` = `<scratchpad>/mp-soak-<yyyyMMdd-HHmm>`. Run #1 with `-Build publish` (the bots need the current `.pck`). Make sure no `SlayTheSpire2` process is running first (a stray one holds ENet port 33771 and the clients join the wrong host). Keep a ledger: runs, seeds, party, verdicts, errors seen / fixed / deferred.

**1. Run.** Launch `mp-soak.ps1` with `run_in_background: true`. Optionally arm a `Monitor` on `tail -F <OutDir>/<seed>/p*.bot.log` filtered to `Entering Boss|RESULT|\[ERROR\]|attempt [2-5]|no handler|nothing clickable` so stalls surface early. **One party at a time** (fixed port; and never `dotnet build`/`publish` mid-run: build = deploy into the running install).

**2. Skim.** Read `summary.json`, then triage every seat:
- **State divergence** (`divergences > 0`) — top priority, it is a real MP desync. The CLIENT's godot log has `State divergence message received ... LOCAL STATE DUMP ... REMOTE STATE DUMP`: diff the two dumps to find the first differing field (a power amount, a pile, an RNG counter), then find the Witch code that writes it from client-local state (instance fields set on only one machine, `LocalContext` branches that mutate state, `Rng` use outside the synced run RNGs, UI-side state feeding a model). The host log's `State divergence detected!` line gives the checksum context (which action finished right before). Fix the source of nondeterminism, not the symptom.
- **Mod exception** — a stack frame in `TheWitch.*`, or a base-game frame reached from Witch content (FamiliarPower hook, a Witch card's `OnPlay`, a Witch relic/potion hook). → fix. Errors that appear on every seat with the same message are lockstep-deterministic (still a bug, but not a desync).
- **Bot limitation** — `failure` is a stall (`No progress for 4 min`), `Screen X not closing`, `no handler and nothing clickable`, or a lobby timeout, with no exception. Read the bot's state dump (`room=… overlay=… map=… phase=…`). If it's a screen/option the bot can't drive, extend the bot in `BirdDebug/BirdDebugCode/MpSoak*.cs` (that's dev tooling: fix freely, keep every action on a synchronized path — never `CardCmd.AutoPlay`, `PowerCmd`, `OnTryPurchaseUnsynchronized` or anything that changes game state on one machine only). If it's a *Witch* screen the bot can't drive, that may need a mod-side change: stage it.
- **Noise** — base-game or engine lines with no Witch cause. Add to `$noise` / `$noiseRegex` in `mp-soak.ps1` only when it recurs across seeds and is clearly not ours. Already filtered: engine teardown, headless-renderer chatter, the shared-save-folder races (`Error deleting path`, `Failed to save progress`), and a card play whose target died before it ran (`targetid: <n> finished execution, but was in state Canceled`).
- **Known, accepted (user decision 2026-11-30):** `PlayCardAction card: CARD.THEWITCH-INCANT … targetid:  finished execution, but was in state Canceled` — Incant played with no target while a potion use was still queued; it switches to needing a target and the base game cancels the play on every client. No desync. Record its count, don't fix it.

**3. Fix — only what you can prove.** CLAUDE.md rules apply in full: trace the path against `gamedata/`, the log line + seed is the failing case, never call design intent a bug. Anything that needs a design call → one line in `Docs/TODO_STAGING.md` under `## mp-soak notes` (never touch `BENCHED`), don't ask (the user is not watching).
- Touch only what the error needs; loc changes → `/loc-sync`; card mechanics → `node Docs/card-data/regen.js`.
- Any public/beta API difference goes behind `#if STS2_BETA` (see CLAUDE.md); build both branches (`dotnet build <csproj> -p:Sts2Branch=public` and `=beta`) before re-running.
- **Verify with the same seed** (`-Seed <seed>`, same `-Party`/`-Players`; `-Build publish` if the fix touches the Witch). Fixed = that error/divergence is absent from the new summary; the replay won't play out identically (bot timing), so judge the specific error only. Not fixed after a second attempt → stage it and revert a dubious change.
- Commit nothing.

**4. Loop.** New random seed (omit `-Seed`), back to 1 until the budget passes. Clean runs are a result, not a reason to stop early.

**5. Report.** Final message = the ledger:
- runs: seed, party, branch, minutes, verdict per seat (furthest floor for failures)
- divergences found → root cause + fix (file + one line) / deferred
- errors fixed / deferred to staging / noise-filtered; Incant cancel count
- bot fixes made in `MpSoak*.cs`
- anything the user must act on, and `OutDir`

## Gotchas

- All instances share one user folder (same Steam profile): the bot forces `shouldSave: false` on the run, but progress saves still race (filtered noise). Don't run this while the user has the game open; it also sets FastMode and disables FTUE tips on the real prefs, like AutoSlay.
- Audio is muted under `--headless` by BirdDebug (master volume forced to 0 for the session, not persisted).
- Not driven by the bot: the Mend rest option (player-targeting arrow); it is filtered out of rest choices.
- Mixed parties need the base characters unlocked on the profile; a locked pick fails the lobby with `No unlocked character select button for …`.
- Map votes are seeded by the run seed + position, so every seat votes the same node; event votes are per seat (shared events still resolve by the game's vote rules).
- **Open bot issue (2026-12-01): event → event transitions.** When a `?` room follows another event room, a seat can act on the previous event's lingering buttons (or the map) before the new event has begun; the party then moves on with events unfinished (host log `[EventSynchronizer] Beginning new event X, but event Y for player N is not yet finished!`), and late option clicks reach the host as choices for the NEXT event: host `InvalidOperationException: Player N attempted to choose option …`, `Cannot enchant …`, and on seed `IWN7ZIH` (public, Mixed) a real `State divergence`. Bot-induced, not Witch code. Filtering buttons by `EventRoom.LocalMutableEvent` reduced it; marking the left event as finished stalled the party (the new room keeps the old event object until the synchronizer begins the next one) and was reverted. Next step: key event clicks on the EventSynchronizer's current event for the local player plus "began after we entered this room". Treat these lines as this bug, not as a mod regression.
- A seat that ends `Back at the main menu without a game over` was disconnected: check the HOST log for a divergence or a disconnect reason first, the seat itself is usually the victim.
