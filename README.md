# CombatAgent

A rule-based combat plugin for Path of Exile 2, written for ExileCore2. You describe a build as a list of
rules in a JSON profile (skill, condition, target) and the plugin decides what to cast and where to aim.
Rules are edited in the HUD and reloaded without rebuilding.

> Early software. It presses keys and moves the cursor for you. Read the rules you run, and use it at your
> own risk.

## Credits

CombatAgent is a fork of **[ExilePrecision](https://github.com/doubleespressobro/ExilePrecision) by
doubleespressobro**. The plugin skeleton, event bus, routine base and state coordinator, key handler, target
selector (scanning, priority weights, density clustering, line of sight), renderer and settings layout come
from ExilePrecision. ExilePrecision in turn credits
**[AutoMyAim](https://github.com/DetectiveSquirrel/AutoMyAim) by DetectiveSquirrel** for much of its
foundation. **[ReAgent](https://github.com/exCore2/ReAgent) by InstantSC** for the rule like LINQ profiles.

Thank you all. This project would not exist without their work.


## What is different from ExilePrecision

ExilePrecision is a target selector plus hard-coded C# routines (a Generic routine and a Lightning Arrow
routine). Every new build meant writing and compiling a new routine. CombatAgent keeps that targeting core
and adds a data-driven rule engine on top, so a build is a profile file you edit in the HUD.

## Features

- **Rule engine** (`Core/Combat/Rules`). A profile is groups of rules. Each rule has a priority, a skill, a
  condition, a target mode, an elite/normal filter and an optional shape. All enabled groups are evaluated
  together by priority and the first rule that passes is cast. Conditions are Dynamic LINQ expressions,
  compiled once, over a `RuleState` object with dozens of members.
- **Profiles.** JSON files in `Profiles/`, selected in the HUD and auto-saved when the menu changes.
  "Reload Profile From Disk" pulls in external edits. A rule group can be limited to an area by name
  (Location Filter).
- **Skill bar discovery.** The skill bar is read from the game and each skill is bound to its real hotkey. It
  refreshes on area change, while the skills panel is open, and about 10 times a second while the agent is
  active (crossbow ammo changes which skill a slot holds), and logs a "skills refreshed" line.
- **Skill state tracking.** Cast history (`RecentlyCast`, `RecentlyCastOn`, `LastCast`), staged and
  channelled skills (`SkillStage`, `SkillReleasing`), ground effects that have no entity (`GroundSlotsFree`
  reads the limit and duration from the skill's own stats) and any skill stat via `SkillStat`.
- **Monster knowledge.** Buffs and debuffs on monsters, shock percent, corpses, cullable monsters, the
  "primed for stun" and "marked for cull" icons, nearby ground effects and objects. Only monsters that are
  alive, hostile, targetable, not hidden and damageable are counted, so invisible boss helper entities do not
  make a boss look like a pack.
- **Target modes.** `LogicalTarget`, `BestCluster`, `BestHits` (the aim that covers the most monsters),
  `NearestCorpse`, `NearestShocked`, `NearestCullable`, `NearestPrimed`, `NearestCullMarked`,
  `NearestMarkDebuff`, the Contagion / Essence Drain combo modes (`ContagionNeedsDrain`,
  `DrainNeedsContagion`, `FreshClearShot`), `DashTarget` (nearest monster at least 25 away, skipped if
  none; for Viper Strike's dash), `Self` (your own position, to cast a ground skill such as Shroud in
  place without moving; the condition still reads the logical target) and custom modes defined in the settings with an entity filter and
  a selection method (Nearest, LowestHP, HighestHP, Cluster).
- **Skill shapes.** Line, Cone, CircleSelf, CircleTarget and CircleAhead, with `MinHits` to skip a cast that
  would not hit enough monsters. The Preview tickbox draws exactly the area that is counted.
- **Aim control.** `AimLerp` and `AimPullback` move the aim point toward the player for thrown skills.
  `AimMode: Lead` aims ahead of a walking monster, using its pathing destination and measured speed.
  `AimObjectPath` aims at an object (for example an ice crystal) instead of a monster.
  Combat > `Aim Point` picks where on a monster every skill aims: `Feet` (its ground position, the default)
  or `Body Centre` (so projectiles do not pass under it). Each skill in the Skills list has its own
  `Aim Point` (`Default` follows the global one). Combat > `Aim Lock (ms)` sets how long a skill stays on
  the monster it was aimed at (3000 by default). Mouse > `Keep Cursor In Window` keeps the cursor inside the
  game window with a `Window Margin`. Mouse > `Confirm Cursor Before Press` (off by default, instant mouse
  only) waits up to 4 ticks for the cursor to read within `Confirm Distance` of the aim point before pressing.
- **Charge skills that got stuck.** A held skill with a release rule (Snipe) that the game swallowed is let
  go after 400 ms of idling and pressed again (`held_stale_release` in the recorder).
- **Range circles.** Moving the Scan Radius, Max Target Range, Combo Range, Elite Pack Radius or Combat Range
  slider draws that range for 2 seconds; `Show Range Circles` keeps them on.
- **Session recorder.** Start and stop hotkeys write `rec_<time>.jsonl` (every press, cast and decision, with
  the reason each higher rule was skipped) and a copy of the profile used, so you can see why a rule did or
  did not fire.
- **Settings.** A shared `ComboRange`, a cursor tolerance (`CombatRange`) and the targeting weights. Hotkeys
  are unbound by default.

## Included profiles

Every profile in `Profiles/` is shared, for example `ShapeshiftDruid`, `SmithOfKitava`, `ChronomancerCampaign`,
`GlacialMonk`, `StormMonk` and `IncendiaryGemling` (grenade build by Matejko-poe). `Default` is a disabled example. Some profiles are older experiments and may
need updating for the current skill names.

## Setup

1. Put this folder in your ExileCore2 `Plugins/Source` directory. The HUD compiles it at start-up.
2. Start the HUD and enable **Combat Agent** in the plugin list.
3. In the Combat section choose the `RuleBased` strategy. Under Rules, choose a profile.
4. Bind **Precision Key** (hold to fight) or **Precision Toggle Key** in the settings. Recording keys are
   optional.
5. Open the skills panel once so the skill bar is read. A "skills refreshed" line appears in the log.

The HUD loads and auto-saves profiles from the compiled copy of the plugin (`Plugins/Temp/CombatAgent/Profiles`),
not from this source folder. If you edit a profile file by hand, edit the copy the HUD uses, then press
**Reload Profile From Disk**. Do not re-select the profile in the dropdown, because that saves the menu over
the file first. Rule changes need only a reload. Code changes need a rebuild and a HUD recompile.

## How to write a rule

A rule is one JSON object, or one entry under Rules > Rule Groups in the HUD.

```json
{
  "Priority": 150,
  "SkillName": "VolcanoPlayer",
  "Condition": "(TargetIsElite || MonstersNearTarget(30) >= 3) && GroundSlotsFree(\"VolcanoPlayer\") > 0 && !RecentlyCast(\"VolcanoPlayer\", 1500)",
  "TargetMode": "BestCluster",
  "AppliesTo": "All"
}
```

1. **Priority.** Higher is checked first, ties go by file order. A lower rule fires whenever every higher one
   is skipped, so an unconditional filler at 130 stops everything below 130 from ever firing.
2. **SkillName.** The internal game name, for example `FrostBombPlayer`. Find it in the Skills list in the
   settings or in a recording.
3. **Own skill.** The rule is skipped if its own skill is not on the bar or not ready, so you do not need
   `SkillEquipped` for it. Use `SkillEquipped("Other")` to change behaviour depending on the rest of the bar.
4. **Condition.** A boolean expression. `Always` is true. Numbers are doubles, use `\"` for quotes inside
   JSON, and `&&`, `||`, `!` and `iif(cond, a, b)` work. A condition that does not compile makes the rule
   silently never fire.
5. **TargetMode.** Where to aim. `LogicalTarget` is the target the selector chose, `BestCluster` is the
   densest pack. "Strict" modes pick a monster first and evaluate the condition against it, and the rule is
   skipped if none matches.
6. **AppliesTo.** `All`, `Normal` (white and magic) or `Elite` (rare and unique), judged by the target's
   rarity. An elite with at least **Elite In Pack: Monsters** other monsters within **Elite In Pack: Radius** (of the elite, or of the player)
   (Combat settings, default 3 within 30, 0 = off) counts as Normal, so the pack rules run. `TargetIsElite`
   stays rarity-only; `TargetInPack` tells the two apart.
7. **Optional.** `Shape` with `Length`, `Width`, `Angle`, `Radius` and `MinHits`; `AimLerp` and
   `AimPullback`; `AimObjectPath`; `TargetWeightBonus` to pull the selector toward monsters where the
   condition is true.

### Rule fields

| Field | Meaning |
|---|---|
| `Priority` | Higher is evaluated first |
| `SkillName` | Internal skill name. With `AimObjectPath`, a comma list or blank is allowed |
| `Condition` | Expression over `RuleState` |
| `TargetMode` | Built-in mode or a custom mode name |
| `AppliesTo` | `All`, `Normal` or `Elite` |
| `TargetWeightBonus` | Added to the targeting score of monsters where the condition is true |
| `AimLerp`, `AimPullback` | Aim point between player and target (1 = target, 0 = player), then pulled back in screen pixels |
| `AimMode` | `Entity` (default): cursor on the monster. `Lead`: cursor where the monster's pathing takes it by the time the skill arrives. Lead suits skills that land on a spot (traps, grenades, ground AoE, slow projectiles); melee loses the monster lock |
| `AimDelayMs`, `TravelSpeed`, `MaxLead` | Lead only. Arrival time = `AimDelayMs` (cursor move + cast + latency) + distance / `TravelSpeed` (grid units per second, 0 = instant). The aim point is never more than `MaxLead` grid units ahead of the monster |
| `Shape` | `None`, `Line`, `Cone`, `CircleSelf`, `CircleTarget`, `CircleAhead` |
| `Length`, `Width`, `Angle`, `Radius` | Shape size in grid units |
| `AimObjectPath` | Path fragment of a non-monster entity to aim at |
| `MinHits` | Skip the rule unless the best aim hits at least this many monsters, and, when the Target Mode aims elsewhere, unless the real aim does too (0 = off). Needs a Shape: ignored on Shape `None` |
| `EliteWeight` | Score a rare or unique counts for when choosing a `BestHits` aim |
| `CanInterrupt` | Evaluated even while another cast is running and fires at once when it matches (Boneshatter on a primed monster) |
| `ReleaseAtAnimationStage` | Hold skills with a timing window: the key is released when the player's animation stage reaches this value (Perfect Strike = 20). 0 = off |
| `ReleaseBuff` + `ReleaseAtBuffCharges` | Channelled skills: the key is released when the named player buff reaches this many charges (Volcano: `volcano_stage`, 3). 0 = off |

### Shapes

| Shape | Fields used | Meaning |
|---|---|---|
| `Line` | Length, Width | Rectangle from the player toward the aim |
| `Cone` | Length (reach), Angle (full spread, degrees) | Sector from the player |
| `CircleSelf` | Radius | Circle on the player |
| `CircleTarget` | Radius, Length | Circle on the aim point, which must be within Length of the player |
| `CircleAhead` | Radius, Length | Circle whose centre is exactly Length from the player in the aim direction |

### Condition vocabulary

| Group | Members |
|---|---|
| Player | `HasBuff(n)`, `BuffCharges(n)`, `SkillBuffCharges(skill, buff)` (charges of a buff whose `SourceSkillId2` is that skill's `Id2`; Salvo on Oil Barrage: `SkillBuffCharges("OilBarragePlayer", "skill_seals") >= 6`), `BuffTimeLeft(n)`, `HPPercent`, `ESPercent`, `ManaPercent` (0-100; a skill's CanUse ignores mana), `PowerCharges`, `PlayerStat(name)` (GameStat name), `Rage`, `MaxRage`, `RageIsMaxed`, `AnimationStage` |
| Target | `TargetIsElite`, `TargetIsRare`, `TargetIsUnique`, `TargetIsNormal`, `TargetDistance`, `TargetHPPercent` (0 to 1), `TargetShockPct`, `TargetHasBuff(n)`, `TargetInPack`, `TargetIsCullable`, `TargetIsPrimedForStun`, `TargetMarkedForCull`, `TargetVisible` (no wall between you and the target), `TargetPathContains(text)` (metadata path, case-insensitive) |
| Around you | `NearbyElites(r)`, `NearbyMonsters(r)` (includes the target), `ConeMonsters(angle, r)`, `NearbyCorpse(r)`, `AnyNearbyShocked(r)`, `AnyNearbyHasBuff(b, r)` |
| Around the target | `MonstersNearTarget(r)` (does not count the target), `AnyNearTargetHasBuff(b, r)` |
| Cast history | `RecentlyCast(skill, ms)`, `RecentlyCastOn(skill, ms)` (same target only), `LastCast(skill)`, `CastsSince(skill, "A,B")` (casts of skill since the latest A or B) |
| Objects | `NearbyObjectCount(path, r)`, `ObjectCountNearTarget(path, r)`, `ObjectNearObject(pathA, pathB, r)` (non-monster entities and friendly totems, matched by path fragment) |
| Skill state | `SkillEquipped(n)`, `SkillCanUse(n)`, `SkillCharges(n)` (ExileApi's `RemainingUses` as the game reports it, for any skill the character has, on the bar or not, e.g. traps socketed in Weaver's Trap; 0 if the character lacks it, 99 for a skill without charges; skills at 0 are never pressed), `SkillStage(n)`, `SkillUses(n)` (raw `RemainingUses`), `SkillReleasing(n, stage)`, `IsChannelling(action)`, `SkillInUse(n)` (the actor skill reports IsUsing/IsUsingOrCharging; NOT a channel signal: true while idle for Oil Barrage. Hold Oil Barrage, whose action shows as `WyvernSwipe` in Wyvern form, with `SkillStage("OilBarragePlayer") > 3`), `GroundSlotsFree(n)`, `SkillStat(n, stat)` |
| Glory | `ActiveWeaponSet` (1 or 2), `Glory(n)` / `Glory(n, set)`, `GloryRequired(n)` / `GloryRequired(n, set)` (after modifiers), `GloryPct(n)` / `GloryPct(n, set)` (% of max), `GloryReady(n)` / `GloryReady(n, set)`, `GloryReadyAnySet(n)`, `GloryDecaysIn(n)` / `GloryDecaysIn(n, set)` (ExileApi's `GlorySkillInfo.DecaysIn` as reported; -1 if that set has no copy). With no set given, the equipped set is used. Glory comes from ExileApi's `GloryComponent`, with the requirement and cap taken from the skill's stats; ExileApi's CanBeUsed ignores glory. A glory skill is never pressed unless some set's copy has enough glory. With Combat > Glory Weapon Swap on, if only the other set's copy is ready, the routine taps Weapon Swap Key (default X), waits for the swap, casts, and stays on the new set. Recorder events: `swap_start`, `swap_done`, `swap_timeout` |
| Decay | `TargetDecay`, `TargetDecayPct` (own decay as % of life + ES), `TargetDecayTotal` (own + neighbours within the blast), `TargetDecayNeighbours`, `TargetDecayRatio` (total decay x (100 - chaos res)% / HP left after the burn look-ahead), `TargetDecayReady` (ratio reaches the rarity's Combat > Decay > Decay Per HP, not immune, does not burn to death anyway), `TargetDiesToBurn`, `TargetBurnPerSec`, `TargetChaosRes`, `DecayBlastRadius` / `DecayCastRange` (from the decay skill's stats), `ShapeKills` (BestDecayHits: ready monsters in the chosen blast), `EclipseNeedsGlory`, `TargetCanBeEngulfed`, `TargetCannotBeDamaged`. Target modes `HighestDecay`, `BestDecayHits` (aims where the blast catches the most ready monsters, then the most monsters), `EliteDecay`, `RareDecay`, `UniqueDecay`; with Radius / Length 0 they use the skill's blast radius and cast range. Recorder event `decay` at each press |
| Traps on the ground | `ArmedTraps()` (your thrown traps, read from `Actor.DetachedActions`), `MonstersOnTraps(r)` (live monsters within `r` of any trap), `EliteOnTrap(r)` (a rare/unique within `r` of one), `TrapsNearTarget(r)` (your traps within `r` of the current target; one throw can place several), `StealthTraps()` (trap throws since you last entered stealth; 0 out of stealth). `NearbyMagic(r)` counts magic monsters within `r` of you, like `NearbyElites(r)`. Traps thrown in stealth only trigger once stealth breaks. |
| Settings | `ComboRange` |

`HANDOFF_ProfileAuthoring.md` has the full list, the evaluator order and measured skill timings.

### Recipes

- Do not recast a debuff that is still on the target:
  `!TargetHasBuff("contagion") && !RecentlyCastOn("ContagionPlayer", 1500)`
- Keep a mark up on elites only: set `AppliesTo` to `Elite` and use `!TargetHasBuff("freezing_mark")`.
- Pack versus single target: put the pack rules in their own group with `NearbyMonsters(40) >= 3` and a
  higher priority than the single-target rules.
- Stop a filler stealing the gap before a combo skill: `!RecentlyCast("ContagionPlayer", 900)`.
- Gate on cast history as well as the buff. A debuff shows up on the monster one to two seconds after the
  cast, so the buff alone would recast.

### Workflow

1. Edit the rule in the HUD, or edit the profile file and press **Reload Profile From Disk**.
2. Tick **Preview** on a rule to see its shape in the world.
3. Record a fight with the recording keys and open the `.jsonl`. Each `decision` line has a `skipped` list
   with the reason every higher-priority rule did not fire.

## Recording

Bind a start and a stop key under Recording. Each recording writes two files to the `Recordings` folder next
to the plugin DLL: `rec_<time>.jsonl` (the skills the character used and the decisions the rules made, with
the targets and monster counts they saw) and `rec_<time>.profile.json` (a copy of the active profile at that
moment). Recording also runs while the agent is idle, so manual play is captured. Recordings are git-ignored.
