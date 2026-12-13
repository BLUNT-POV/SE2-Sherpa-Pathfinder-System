# Handoff for Opus - Sherpa Pathfinder System (SPS), end of 2026-12-08

Project: `H:\SE2-Prototype\SE2-SherpaPathfinderSystem\` (Space Engineers 2 C# plugin, Harmony hooks, Avalonia UI). Logs: `%APPDATA%\SpaceEngineers2\Drivetrain\*.log`.
Build: `dotnet build -c Release` (no deploy). `run-game.ps1` builds, deploys and launches.

## Rules the user set (obey, they are angry about breaking them)
- Launch the game ONLY when the user's message says "launch". Check it is not already running. Never ask them to set anything by hand.
- Checklist = claude.ai doc https://claude.ai/artifact/7hs1k16532qoJXMFomzHpP (node `786817ca-4da5`, project `7hs1k16532qoJXMFomzHpP`). The USER ticks boxes themselves, in their own browser. One SHORT line per entry. `TEST-TODAY.md` is a view-only mirror.
- Report only what the log shows. No theories presented as facts. Short replies, one targeted log read per run, no subagents, never read PROJECT-NOTES.md whole (grep a heading).
- Suspension profile is a firm user decision (stiffness x1.00/1.30/1.65/2.00 of the wheel's own value, outside wheels only, Sherpa ON only). Pathfinder is advisory (never drives/brakes), plans from the BASE vehicle, ignores flora.

## State
- Passed (user ticked): gauge+keys auto-open, reverse hard, brake dive, wheelie control, braking from speed, edge arrow.
- BUILT BUT NEVER LAUNCHED (builds clean): live chart (`Game\LiveChart.cs`, Numpad 4: 60 s of sideways g, body lean, outside-stiffness boost; green = Sherpa ON, orange = OFF; footer lean per g stock vs Sherpa), long-route stop-reason log line (`FarPlan.cs`, "long route stops at ..."), far drop limit 6.5 m.
- Spec panel (Numpad 7), Numpad 9 Sherpa on/off (true stock when off), terrain check log line: built, spec panel lean data still too thin to compare.

## THE OPEN PROBLEM: Pathfinder (worse than before, per user)
- Symptom: the blue (far) line leads to a cliff edge/escarpment while a gentle valley route exists. Long route is only ~0.24 km of ~4 km ("partial") in runs 16-18, whatever the cell size.
- Facts (from logs): planet height map (`QueryMaterialAndBiome`, `FarPlan.cs` `PlanetHeight`) matches ray-scanned ground to 0.1 m ("terrain check" lines). Rays only see ground the game has loaded (~50-80 m), so the far plan must use the map. Far plan: `FarPlan.cs`, now 161 cols x 15 m cells (was 61 x 20 m), `PathRules.Plan(... follow: true ...)` in `PathRules.cs`.
- Suspects, NOT proven: (1) my added far limits (descent 0.65x, DropM was 4 m, now 6.5 m) block ordinary descents - earliest build with no drop limit gave 0.80 km; (2) in follow mode the search moves forward/sideways only and may END only on the straight thread (`canEnd`), so a wall across the thread makes the best end the cliff edge.
- DONE 2026-12-09 (Opus review, built clean, NOT launched): suspect (2) fixed - far plan may end off the thread (`PathRules.Plan(... endOnRoute: false)`); suspect (1) reverted - far limits descent 0.85x, tilt 0.6x, DropM 1000 (climb 0.8x kept). Far WhyStops now checks all cells ahead (prefer null).
- Next: user says "launch", drives from the same hill with GPS destination 'R&D Center'. Read the "long route stops at X m ... reason" line. Fix what it names. If it is the drop/descent limit, revert to the original (DropM 1000, descent 0.85x). Consider allowing the planner to end off-thread or step backwards around a wall.
- Do not re-explain ticked items.

## Other open items
Hazards/buildings avoided (fix built earlier, untested), unmarked pit gets a marker (cause unknown), no sideways hook, colour by stretch, AWD climb vs Skid (traction control never fired), route avoids orange hills, suspension profile feel, live chart test. First seating: steering did not trigger until Numpad 9 off/on (cause unknown).

## Parked / not Sherpa
Sand-dune clipping (user: happens on their other vehicles too).

## Checklist (open items, one line each; the doc is the source of truth)
- [ ] Line goes round hazards and buildings (fix built, untested)
- [ ] Unmarked pit gets a marker (cause not found)
- [ ] Pathfinder line stays on route, no sideways hook
- [ ] Line colour by stretch, no stripes
- [ ] AWD climb vs Skid (traction control never fired)
- [ ] Route avoids tough (orange) hills
- [ ] Far line does not lead to a cliff edge; long route not cut short (runs 16-18 failed)
- [ ] Spec panel (Numpad 7) with measured lean stock vs Sherpa, and the Numpad 9 toggle
- [ ] Suspension profile 100 / 130 / 165 / 200 feel
- [ ] Live chart (Numpad 4) shows, scrolls, changes colour with Numpad 9
- [x] Done: gauge+keys auto-open, reverse hard, brake dive, wheelie control, braking from speed, edge arrow
