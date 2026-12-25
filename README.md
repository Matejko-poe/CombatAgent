# CombatAgent - fork with my changes

Fork of [myrahz/CombatAgent](https://github.com/myrahz/CombatAgent) (ExileCore2 combat plugin for Path of Exile 2). This file lists only what differs from the original (base: commit `d04581f`, 2026-12-22). See the original repository for the full plugin documentation.

My earlier changes (`TargetVisible`, `TargetPathContains`, `ManaPercent`, cursor clamping to the game window, range circles, periodic skill bar refresh and the first version of the `IncendiaryGemling` profile) have since been merged upstream, so they are no longer listed here.

## Code changes

**No-click zone** (`Features/Input/NoClickZone.cs`, `Settings/CombatAgentSettings.cs`)
- A screen rectangle (default: the Delirium cancel `>>` button above the skill icons) where the agent never aims or clicks. Aim points inside it are pushed to the nearest edge (`RoutineBase.MoveCursor`) and mouse-button presses are refused while the cursor is inside it (`KeyHandler.Hold`).
- Settings under Mouse: `No-Click Zone` (toggle), X, Y, Width, Height (pixels at 3840x2160, scaled to the game window) and Padding.
- If the separate WhatsAnDelirium plugin is loaded, its live button rectangle (`WhatsAnDelirium.CancelButtonRect` over the plugin bridge) replaces the fixed one.
- `KeyHandler.LastMousePressUtcTicks` is exposed over the plugin bridge as `CombatAgent.LastMousePressUtcTicks`, so other plugins can tell the agent's clicks from other software's.

**Recorder: damage over time** (`Features/Recording/CombatRecorder.cs`)
- While recording, a `dot` event is written about 4 times per second with every burning monster within 80: id, path, rarity, damage taken over time per second, life and energy shield, and distance. The value is all degeneration on the monster, so it equals ignite damage only when no other damage over time skill is used.

## Profiles
- `IncendiaryGemling` - grenade build (Oil Grenade + Incendiary Shot). Newer than the upstream copy:
  - An ignite below 20000 damage per second (`TargetBurnPerSec`) counts as not burning, so the grenade and shot pair is repeated until a strong ignite lands.
  - `Emergency Reload` on rare and unique targets without a strong ignite.
  - `Elemental Weakness` on burning rare and unique targets and `Intimidate` on burning elites or packs; the shot waits briefly after Intimidate so it does not cut the warcry.
  - An extra Incendiary Shot (priority 191) on burning magic, rare and unique targets, and a weight bonus rule (priority 89) that makes the target selector prefer them.
  - Rules for Infernal Cry, Tornado and Shockwave Totem stay and are skipped when the skill is not on the bar.
