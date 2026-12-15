# CombatAgent - fork with my changes

Fork of [myrahz/CombatAgent](https://github.com/myrahz/CombatAgent) (ExileCore2 combat plugin for Path of Exile 2). This file lists only what differs from the original (base: commit `aeedd3a`, 2026-12-14). See the original repository for the full plugin documentation.

## Code changes

**New rule condition functions** (`Core/Combat/Rules/RuleState.cs`)
- `TargetVisible` - true when a terrain ray from the player to the target is not blocked by a wall (`TargetSelector.HasLineOfSightTo`, passed in through `CombatContext.SightCheck`).
- `TargetPathContains(text)` - true when the target's metadata path contains the text.
- `ManaPercent` - player mana as a percentage (0-100).

**Aiming and input**
- The cursor is clamped to the game window (`RoutineBase.ClampToWindow`). Settings: `Keep Cursor In Window` (on by default) and `Window Margin` (40 px).
- Aim at the middle of the monster's body (`BoundsCenterPos`) instead of its feet (`EntityInfo`, `GenericRoutine`).
- The skill bar is re-read about 10 times per second (`OrbWalkingRoutineBase`), because slots change their skill when the crossbow ammo changes.
- A stuck charge-and-release skill (for example Snipe) is let go when the game swallowed the key press: after a short idle period the key is released and pressed again (`GenericRoutine.ReleaseStaleHeldCharge`).

**Range preview** (`Features/Rendering/ShapePreview.cs`)
- While you drag the Scan Radius, Max Target Range, Combo Range, Elite Pack Radius and Combat Range sliders, the range circles are drawn in the game for 2 seconds after the last change.
- The `Show Range Circles` toggle (off by default) draws them all the time.

## Profiles
- `IncendiaryGemling` - grenade build (Oil Grenade + Incendiary Shot, Infernal Cry, Tornado, Shockwave Totem).
