# CombatAgent - fork with my changes

Fork of [myrahz/CombatAgent](https://github.com/myrahz/CombatAgent) (ExileCore2 combat plugin for Path of Exile 2). This file lists only what differs from the original (base: commit `d04581f`, 2026-12-22). See the original repository for the full plugin documentation.

My earlier changes (`TargetVisible`, `TargetPathContains`, `ManaPercent`, cursor clamping to the game window, range circles, periodic skill bar refresh and the first version of the `IncendiaryGemling` profile) have since been merged upstream, so they are no longer listed here.

## Code changes

**No-click zone** (`Features/Input/NoClickZone.cs`, `Settings/CombatAgentSettings.cs`)
- A screen rectangle (default: the Delirium cancel `>>` button above the skill icons) where the agent never aims or clicks. Aim points inside it are pushed to the nearest edge (`RoutineBase.MoveCursor`) and mouse-button presses are refused while the cursor is inside it (`KeyHandler.Hold`).
- Settings under Mouse: `No-Click Zone` (toggle), X, Y, Width, Height (pixels at 3840x2160, scaled to the game window) and Padding.
- If the separate WhatsAnDelirium plugin is loaded, its live button rectangle (`WhatsAnDelirium.CancelButtonRect` over the plugin bridge) replaces the fixed one.
- `KeyHandler.LastMousePressUtcTicks` is exposed over the plugin bridge as `CombatAgent.LastMousePressUtcTicks`, so other plugins can tell the agent's clicks from other software's.

## Profiles
- `IncendiaryGemling` - grenade build (Oil Grenade + Incendiary Shot, Infernal Cry, Tornado, Shockwave Totem). Newer than the upstream copy:
  - Incendiary Shot follows the grenade within about 0.4 s; a burning mob near the target stops further shots.
  - Infernal Cry and Tornado wait for the ignite on magic, rare and unique targets and keep gaps so they do not interrupt the grenade-shot pair.
  - An extra Incendiary Shot (priority 191) on ignited elite and magic targets, and a weight bonus rule (priority 89) that makes the target selector prefer them.
