# CombatAgent handoff: writing a rule profile for another build

Audience: a Claude session (or person) building a new rules profile for a different character
build in the PoE2 CombatAgent plugin (ExileCore2). Written 2026-11-30 at the end of the
Chronomancer campaign build session.

How much to trust each fact is marked:

- **[measured]** read from session recordings (`Plugins/Temp/CombatAgent/Recordings/rec_*.jsonl`).
- **[profile]** a value currently in a shipped profile. The author tuned it by hand and the origin was not recorded.
- **[user]** stated by the user in conversation.
- **[unverified]** a guess or an inherited value. Test it before relying on it.

---

## 1. Workflow rules (read first)

1. **Two copies of every profile.** The HUD loads and auto-saves from
   `Plugins/Temp/CombatAgent/Profiles/<Name>.json`, not from
   `Plugins/Source/CombatAgent/Profiles/`. Its menu state overwrites the file every 5 s. Edit
   **both** copies. The Temp copy is HUD-formatted (it has `"Enabled"`, `AimLerp`, `Shape`... on every
   rule). The Source copy is hand-formatted and omits defaults.
2. **Read the Temp copy before overwriting it.** The user toggles rules in the HUD (for example, they
   disabled duplicate Mana Tempest rules there). Back it up first, and patch rather than replace.
3. **Tell the user to press "Reload Profile From Disk"** (Rules section). Never tell them to re-select
   the profile in the dropdown, because selecting saves the menu over the file first.
4. **Rule changes need only a reload. Code and constants need a rebuild and a HUD reload.**
   Settings like `CombatRange` need neither.
5. **Read-only toward the game.** No breakpoints or memory writes. Anything touching the live game or
   HUD needs the user's OK.
6. **Evidence first.** The user records a session with the hotkeys (Settings > Recording: Start/Stop). Analyse
   the JSONL before editing rules (see section 7). Most "bad rule" complaints turned out to be engine or
   state-reading problems.

## 2. Profile file format

```jsonc
{ "Name": "...", "RuleGroups": [ { "Name": "...", "Enabled": true, "LocationFilter": "",
  "Rules": [ {
    "Priority": 150,                     // higher = evaluated first, ties by file order
    "SkillName": "VolcanoPlayer",        // internal game name; "A, B" lists only with AimObjectPath
    "Condition": "SkillEquipped(\"VolcanoPlayer\") && NearbyMonsters(40) >= 3",
    "TargetMode": "LogicalTarget",       // see section 4
    "AppliesTo": "All|Normal|Elite",
    "TargetWeightBonus": 0,              // >0 raises the targeting score of monsters where the condition is true
    "AimLerp": 1.0, "AimPullback": 0.0,  // aim point shift toward the player (thrown skills)
    "AimMode": "Entity|Lead",            // Lead = aim where the monster walks to; written only when not Entity
    "AimDelayMs": 250, "TravelSpeed": 0, "MaxLead": 30,  // Lead only: ms until release, grid units/s (0 = instant), cap in grid units
    "Shape": "None|Line|Cone|CircleSelf|CircleTarget|CircleAhead",
    "Length": 40, "Width": 10, "Angle": 90, "Radius": 20,
    "AimObjectPath": "", "MinHits": 0, "EliteWeight": 3 } ] } ] }
```

- Conditions are **Dynamic LINQ** over the public members of `RuleState`. Numbers are doubles. Strings
  need `\"` inside JSON. `iif(cond, a, b)` exists. `Always` is true.
- A bad expression fails to compile, the rule silently never fires, and the compile is not retried.
  Check `skipped` in recordings for `condition false` on a rule you expected to fire.

## 3. How the evaluator decides (RuleEvaluator.cs)

1. Rules are walked in descending priority across **all enabled groups together** (groups are only
   organisation).
2. A rule is skipped if `AppliesTo` does not match the **logical target's rarity** (Rare and Unique =
   Elite, White and Magic = Normal). **A unique standing near a pack therefore runs the Elite rules.** The
   way to get pack behaviour there is Elite-group rules gated on `NearbyMonsters(40) >= 6`, aimed at `BestCluster`,
   at a higher priority than the single-target ones.
3. A rule's own skill must be on the bar and usable (`CanUse`, or the held channel skill). If not, the
   rule is skipped and the condition is not evaluated. **So `SkillEquipped("<its own skill>")` in a rule's
   condition is redundant.** `SkillEquipped("<another skill>")` is not redundant. It is how a rule
   changes behaviour depending on the rest of the build.
4. Then the shape and aim, then the condition, then the first rule that passes wins.
5. **A lower-priority rule fires whenever every higher one is skipped.** An unconditional filler (Arc) at
   priority 130 means any rule below 130 never fires. Check the ordering against the filler.
6. Strict debuff-aware target modes pick their monster first, and the condition is evaluated against *that
   monster*. No match means the rule is skipped (it never falls back to the logical target).

## 4. Condition vocabulary (RuleState.cs)

Player: `HasBuff(n)`, `BuffCharges(n)`, `SkillBuffCharges(skill, buff)` (buff owned by that skill via `SourceSkillId2` = `ActorSkill.Id2`; Salvo = `skill_seals`), `BuffFlaskSlot(n)` (some stacking buffs keep their count here),
`HPPercent`, `ESPercent`, `PowerCharges`.

Target: `TargetIsElite/Rare/Unique/Normal/White/Magic`, `TargetDistance`, `TargetHPPercent` (0..1),
`TargetShockPct`, `TargetHasBuff(n)`, `TargetBuffCharges(n)`, `TargetBuffCount(n)`, `TargetIsCullable`,
`TargetIsPrimedForStun`, `TargetMarkedForCull` ([measured], see below).

**Primed for stun.** The game has no stat or buff for it. The icon is an attached animated object,
`Metadata/Effects/Spells/supports/aftershock/stun_indicator.ao`, in the monster's
`Animated.BaseAnimatedObjectEntity` > `AttachedAnimatedObject.Attachments`. `StunIndicator.IsPrimed(entity)`
(`Features/Targeting/EntityInformation/StunIndicator.cs`) checks for it and caches the verdict for 100 ms per
monster. **The client only spawns the icon while the gem that uses it is equipped, so every monster reads
not primed when it is not slotted.** `NearbyPrimedForStun(r)`, `AnyNearbyPrimedForStun(r)` and
`PrimedNearTarget(r)` (excludes the target) count primed monsters. Custom target-mode filters have
`IsPrimedForStun`. The recorder logs `primed` on the aim and logical target and `monsters.primedForStun`.
To pull the logical target toward primed monsters, give any rule a condition of `TargetIsPrimedForStun` and a
`TargetWeightBonus` (the bonus is evaluated per candidate monster).

**Cull marker (Killing Palm).** Same mechanism, path `Metadata/Effects/Spells/monk_killingpalm/culling_Indicator.ao`
(`StunIndicator.IsMarkedForCull`, same cache, only present while a gem that uses it is equipped: Killing Palm,
and Wyvern **Devour** too [user]). Conditions:
`TargetMarkedForCull`, `NearbyMarkedForCull(r)`, `AnyNearbyMarkedForCull(r)`; filter member `IsMarkedForCull`;
recorder fields `cullMarked` and `monsters.markedForCull`.

Around the **player**: `NearbyMonsters(r)` (includes the target), `ConeMonsters(halfAngle, r)`,
`NearbyCorpse(r)`, `AnyNearbyShocked(r)`, `AnyNearbyUsingAbility(r)`, `NearbyGroundEffect(r)`,
`AnyNearbyHasBuff(b, r)`, `AnyNearbyHasBuffWithout(has, missing, r)`, `HasCullableElite(r)`.

Around the **target** (these **exclude the target itself**): `MonstersNearTarget(r)`,
`AnyNearTargetHasBuff(b, r)`, `AnyNearTargetHasBuffWithout(has, missing, r)`,
`AnyNearTargetHasBothBuffs(a, b, r)`. Note the off-by-one against `NearbyMonsters`.

Objects (path substring, not full path): `NearbyObjectCount(p, r)`, `ObjectCountNearTarget(p, r)`.

Cast history: `RecentlyCast(skill, ms)`, `RecentlyCastOn(skill, ms)` (this target only), `LastCast(skill)`
(A/B alternation: each of two rules requires the other to be the last cast).

Ground effects with no entity: `GroundSlotsFree(skill)` (limit and duration from the skill's stats), `SkillLimit(skill)`, `SkillDurationMs(skill)`, `SkillStat(skill, stat)`, and the manual `GroundCovered(skill, range, durationMs, limit)`, `ActiveGround(skill,
durationMs, limit)`. Semantics: the newest `limit` placements, each expiring after `durationMs`.

Skill state: `SkillInUse(n)` (ActorSkill IsUsing/IsUsingOrCharging; true while idle for Oil Barrage, so do NOT use it to hold a channel. Oil Barrage in Wyvern form shows the action `WyvernSwipe`; hold it with `SkillStage("OilBarragePlayer") > 3`: 3 idle, ~96 peak), `IsChannelling(actionName)` (player is mid-ability and the current action name contains the text; Oil Barrage is `ElectricSpit`, Wyvern Flame Breath is `WyvernFlameBreath`, use it so a channel survives spending its own resource: `PowerCharges >= 3 || IsChannelling("ElectricSpit")`), `SkillEquipped(n)`, `SkillCanUse(n)`, `SkillStage(n)`, `SkillUses(n)`,
`SkillReleasing(n, releaseStage)`, `MinionSkillReady(path, skill)`, `ShapeHits`, `ShapeScore`.

Target modes: `LogicalTarget`, `BestCluster` (centre of the densest pack), `BestHits` (needs a Shape, picks the
aim covering the most monsters, elites weighted by `EliteWeight`), `NearestCorpse`, `NearestShocked`,
`NearestCullable`, strict combo modes `ContagionNeedsDrain` / `DrainNeedsContagion` / `FreshClearShot`,
`NearestPrimed` (strict as well: the primed monster nearest the player within 80 units, the logical target if it
is primed; no primed monster skips the rule), `NearestCullMarked` (same, for the cull icon), or a custom mode defined in the profile settings.

## 5. Skill shapes

Shape fields are in **grid units**. Geometry is in `Core/Combat/Rules/SkillShape.cs`, and the preview in
`Features/Rendering/ShapePreview.cs` draws exactly what is counted. Tick **Preview** on a rule to see it
in the world.

| Shape | Fields used | Meaning |
|---|---|---|
| `Line` | Length, Width | rectangle from the player toward the aim, Width is the full width |
| `Cone` | Length (reach), Angle (full spread, degrees) | sector from the player; `Radius` is the reach if `Length` is 0 |
| `CircleSelf` | Radius | circle on the player. Aim does not matter, and `Length` is ignored |
| `CircleTarget` | Radius, Length | circle on the aim point. The aim must be within `Length` of the player (0 = unlimited) |
| `CircleAhead` | Radius, Length | circle whose centre is exactly `Length` from the player in the aim direction |

Shapes with a value actually in use in the shipped profiles. Width, Angle and Radius equal to the
defaults (10 / 90 / 20) are probably untuned. **All are [profile]; none have been checked against in-game hit areas.**

| Skill | Shape | Values | Notes |
|---|---|---|---|
| `StormWavePlayer` | Line | Length 48, Width 10 | StormMonk |
| `TempestFlurryPlayer` | Cone | Length 18, Angle 90 | StormMonk; melee-range cone |
| `TempestBellPlayer` | CircleSelf | Radius 16.859 | Length 36.859 stored but unused by CircleSelf |
| `FrozenLocusPlayer` | CircleAhead | Length 30, Radius 20 | places an `OrbOfIce` crystal; EliteWeight 20 |
| Crystal detonation (`GlacialCascadePlayer`, `TempestBellPlayer`, `FrostBombPlayer`, `StormWavePlayer`) | CircleTarget | Length 45, Radius 20, AimObjectPath `OrbOfIce` | aims at the crystal and counts monsters in the radius around it |
| `IceStrikePlayer` on a crystal | CircleTarget | Length 12, Radius 20, AimObjectPath `OrbOfIce` | Length 12 = it must be close to the crystal |

Chronomancer rules also carry shapes, but they are **unmeasured placeholders** (Length 40, Radius 20 on
Volcano, Frost Bomb, Elemental Weakness, Lightning Warp, Orb of Storms and Ball Lightning). They are not used for targeting
in the Chronomancer profile, and no rule there has `MinHits` or `BestHits`. **Do not treat them as real footprints.** The one user-tuned aim value in the live Chronomancer profile is `AimLerp 0.082` on Ember
Fusillade (aim close to the player).

Object rules: `AimObjectPath` (metadata path fragment) makes the rule aim at a non-monster entity and count
monsters in the shape around it. If no such object is nearby, the rule is skipped. A blank `SkillName` means any
ready skill that has another rule in the profile (placing rules, `CircleAhead`, are excluded).

## 6. Skill knowledge (the part to reuse)

### 6a. Chronomancer skills: [measured] unless noted

| Skill (internal name) | What is known |
|---|---|
| **Ember Fusillade** `EmberFusilladePlayer` | Charge-and-release channel. Stage climbs about 3 → 11 over about 3 s once pressed (about 0.3 s per stage after 5). **Stage 11 = release (7 stacks)**; peaks at 12–15. After release the stage **falls to 3 in about 0.8 s** as the volley fires. **It rests at 3–4 when idle** (leftover from the last volley), so a "continue" rule must use `stage > 4`, otherwise it starts a charge by itself. A plain `stage < 11` rule re-matches at stage 10 during the falling phase and **re-presses, recharging it** (the user saw it never unleash). Use `SkillReleasing("EmberFusilladePlayer", 11)` (latches at ≥11, clears at ≤3 or after 4 s). The player buff `ember_fusilade_projectile_count` was used for this in older profiles [unverified]. In the recordings, pressing other skills while it unleashed did not visibly stop the volley (seen a few times, not a controlled test). The user does not want it on packs; it is a last-resort filler (priority 99) on normals and a main skill on elites. |
| **Orb of Storms** `OrbOfStormsPlayer` | `SkillStage − 2` = orbs currently deployed. Limit is **1** on this build. A 1000–1500 ms recast guard is used. |
| **Volcano** `VolcanoPlayer` | Ground effect with **no entity**. Use `GroundSlotsFree("VolcanoPlayer") > 0`: it reads the limit (`1 + BaseLimit` stat, Overabundance gives BaseLimit 1) and the duration (`SkillEffectDuration` + `SpellCastDurationMs`, about 4.7 s on the Druid, measured about 4.8 s) from the skill's own stats [stats read live via ExileApi, rule not yet recorded]. `GroundCovered` is true when any one placement is near the target, so it never casts a second one: do not use it for limits above 1. Placements are recorded at press time. Starts about 100 ms after the press. `SkillStat(skill, "StatName")` reads any other skill stat. |
| **Contagion** `ContagionPlayer` | Buff on monsters: `contagion`. It **appears on the target 1–2 s after the cast**, so never gate a second cast purely on the buff. Starts 200–450 ms after the press (reported ~94 ms in the newest recordings). It targets the clicked monster. It spreads from the middle of a pack. |
| **Essence Drain** `EssenceDrainPlayer` | Buff on monsters: `siphon_damage`. It is a **projectile that the first monster in the line blocks**, so it needs a clear shot (nobody within about 3 grid units of the player→target line). Start latency like Contagion. |
| **Contagion/Drain combo** | Cast Contagion on a monster that has Drain but not Contagion. Cast Drain on a monster that has Contagion but not Drain. On a clean pack, open with either on a clear-shot monster, preferring the monster with most neighbours (≥3 for the Normal opener). Cross guard of 800 ms between the two skills, recast guard 600 ms per skill (Drain 1000 ms on a monster with Contagion). Reach: all 10 Contagion/Drain presses at 30–40 units started (small sample), and the code's `ComboMaxRange` is now 55 (was 35, which let Arc and Orb open fights at range). Nothing beyond 40 units has been recorded yet, so 55 is untested. |
| **Frost Bomb** `FrostBombPlayer` | Applies **`exposure_elemental`** to the target (not `frost_bomb`; the Monk profiles use `frost_bomb` and should be checked). Starts about 100 ms after the press. Guards 3000–4000 ms. |
| **Elemental Weakness** `ElementalWeaknessPlayer` | Curse buff on the target: `curse_elemental_weakness`. Guard 2000–3000 ms. |
| **Spark** `SparkPlayer` | Only worth casting with the player buff **`cold_infusion`**. |
| **Lightning Warp** `LightningWarpPlayer` | Used as the pack opener (3000 ms guard, `MonstersNearTarget(30) >= 4`, aimed at `BestCluster`). Effect and cooldown not measured. [user] When it is unlocked, Contagion and Essence Drain drop off the skill bar. |
| **Arc / Ball Lightning / Mana Tempest / Pounce** | Only guards are known: Mana Tempest 4000–5000 ms, Pounce 3000–4000 ms with `MonstersNearTarget(30) >= 3`, Ball Lightning needs a neighbour. No mechanics measured. |
| `lightning_infusion` (player buff) | Present in most samples but **no equipped skill was found that consumes it** [unverified]. |

Timings: skill press → cast start is typically 60–100 ms for Volcano and Frost Bomb, 90–450 ms for Contagion
and Essence Drain, 359–500 ms when the press lands during another animation.

### 6b. From other profiles: [profile], inherited, not re-verified this session

- Whirling Slash stack count is **`BuffFlaskSlot("spear_sandstorm_allies")`**, peaking at 6.
- Snipe stage runs 0..20 (`SkillStage("SnipePlayer") < 20`).
- Crossbow ammo skills sit at **stage 3 when a reload is due** (`SkillStage(...) == 3`).
- Grenades: compare `SkillUses` between the three types to rotate. They are thrown short (`AimLerp 0.6`, `AimPullback 80`).
- Tempest Bell needs a shocked target and `BuffCharges("tempest_bell_combo_tracker") >= 4`. Tempest Flurry is used to apply shock (`TargetShockPct < 40`).
- Hollow Focus bell (Martial Artist, eaten by Wyvern Devour for power charges): object path
  `Metadata/Effects/Spells/monk_spectral_bells/spectral_bell` [user]. Object-mode rules only fire when a hostile
  monster is inside the shape around the object, so the WyvernMartialArtist bell rule uses Radius 60.
- Debuff names used there: `freezing_mark`, `wet`, `mark_for_death`, `parried`, `frozen`, `curse_elemental_weakness`, `shocked`.

## 7. Engine behaviour that changes how rules must be written [measured]

- **Duplicate skills.** The actor lists most skills twice (a live entry and an idle copy at stage 1), and the bar
  can bind either one. `SkillStage` reads the max over both, so it is safe in rules. Raw
  `Skill.SkillUseStage` is not.
- **Queued presses.** A press made while the character is still animating is queued by the game and
  **still casts later**, even if the key is released. Presses made mid-animation start 74% of the time,
  against 100% when the character is idle. So `RecentlyCast` is recorded **at press time**, and a cast is only retracted
  after 1.2 s with no cast. Do not treat "no cast in N ms" as "it did not cast".
- **Guards are measured from the press**, not from the cast start.
- **Cursor tolerance** (`CombatRange`, a setting) is 80 px for this user. The older 271 px started Contagion less often.
- **Aim lock.** The aim is decided before the cursor moves and the key is pressed, and it is held while the same
  skill-on-monster decision stands. Combo picks are sticky for 3 s.
- **Idle gaps are usually cooldown-bound**, not engine-bound. Check `skipped` before blaming the engine.
- A **hold pattern** keeps fillers from stealing the gap while a combo is waiting on a guard:
  `(!SkillEquipped("ContagionPlayer") || (!RecentlyCast("ContagionPlayer", 900) && !RecentlyCast("EssenceDrainPlayer", 900) && (TargetDistance <= 55 || MonstersNearTarget(30) < 3)))`.
  The `!SkillEquipped(other)` wrapper is required because the evaluator only checks a rule's own skill.
- The Chronomancer's lesson on fillers: with Arc as an unconditional filler at priority 130, a
  last-resort skill below it never fires, and anything unguarded below the combo's guard windows fills the
  gap and delays the combo.

### Reading a recording

`rec_<time>.jsonl` plus `rec_<time>.profile.json` (a copy of the active profile). Every line is
`{"t": ms, "e": type, "d": {...}}`. Types: `decision`, `press`, `cast_start`, `cast_never_started`,
`actor_skill`, `actor`, `agent_active`, `cursor_hold`, `aim_locked`. A `decision` carries `skill`, `priority`,
`condition`, `continuing`, `aim`/`logical` (path, rarity, dist, buffs, clearShot), `context.monsters` (`r20`, `r40`,
`total`, `aroundAim30`, `withContagion`, `withEssenceDrain`), `context.skills`, and **`skipped`**, the reason each
higher-priority rule did not fire. Useful derived views: debuff uptime on the target, gaps >1 s between presses and
why, start rate by `actingAtPress` and by aim distance, and the stage timeline of any staged skill.

## 8. Open questions

- Lightning Warp's real effect, range and cooldown.
- What consumes `lightning_infusion`.
- Whether `Buff.Timer`/`MaxTime` can be read so rules could refresh a debuff just before it expires. Both fields
  exist on the ExileCore2 `Buff` type, but no rule function uses them yet.
- Real in-game footprints for all shapes in section 5. Check them with the Preview tickbox.
- Frost Bomb's debuff is `exposure_elemental` [user, confirmed on the Wyvern Martial Artist build]. GlacialMonk and
  StormMonk still check `frost_bomb`, so their Frost Bomb rules ignore the debuff.
