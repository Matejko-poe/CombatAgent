using ExileCore2.PoEMemory.MemoryObjects;
using ExileCore2.Shared.Enums;
using System;
using System.Collections.Generic;

namespace CombatAgent.Core.Combat.Skills
{
    // Plugin-side model of cooldown charges ("uses").
    //
    // ExileApi's Actor.ActorSkillsCooldowns is misread on the current patch (garbage MaxUses,
    // empty SkillCooldowns), so ActorSkill.IsOnCooldown / RemainingUses always report "ready".
    // Traps showed it first: Freezing Trap has 2 charges on a 6 s cooldown, and presses after
    // both were spent ended as cast_never_started.
    //
    // The skill's own stats are read correctly, so the charge count and recovery time come from
    // there (VirtualTotalCooldownCount, cooldown in ms). A charge is spent at press time, the same
    // moment RecentlyCast is recorded, and refunded if the press is retracted (the cast never
    // started). Charges come back one at a time, one per cooldown, as in the game.
    // Known blind spot: charges the game restores early (stealth reset, remnants, cooldown
    // recovery procs) are only seen when the model's own timer runs out, so it errs on "not ready".
    //
    // Preferred source: CooldownMemory reads the real charge count from the cooldown table with
    // corrected offsets. When that read works the model above is only a fallback; the game's
    // count is used, less presses made but not yet seen in memory (the charge is only taken once
    // the cast starts, so without that a second press in the same window would overspend).
    public static class ChargeTracker
    {
        private class State
        {
            public int Spent;          // charges currently missing (model)
            public long RecoverAt;     // when the next missing charge returns (model)
            public readonly List<long> Pending = new(); // press times not yet seen in memory
            public int LastRecharging = -1;             // recharging count at the last memory read
        }

        // A press that has not shown up in memory by then never took a charge.
        private const long PendingMs = 1500;

        private static readonly Dictionary<string, State> _states = new();

        // Max charges and cooldown (ms) from the skill's stats. 0 charges = no cooldown, untracked.
        public static (int max, long cooldownMs) Limits(Entity player, string name)
        {
            long cd = 0;
            if (ActorSkillReader.TryGetStat(player, name, GameStat.DisplaySkillCooldownTimeMsIncludingSpeedModifiers, out var v) && v > 0) cd = v;
            else if (ActorSkillReader.TryGetStat(player, name, GameStat.SkillCooldownTimeMs, out v) && v > 0) cd = v;
            if (cd <= 0) return (0, 0);

            int max = 1;
            if (ActorSkillReader.TryGetStat(player, name, GameStat.VirtualTotalCooldownCount, out v) && v > 0) max = v;
            else if (ActorSkillReader.TryGetStat(player, name, GameStat.BaseCooldownCount, out v) && v > 0) max = v;
            return (max, cd);
        }

        private static void Advance(State s, long cooldownMs, long now)
        {
            while (s.Spent > 0 && now >= s.RecoverAt)
            {
                s.Spent--;
                s.RecoverAt += cooldownMs;
            }
        }

        // Matches pending presses against the memory read: each rise in the recharging count
        // accounts for one press; presses older than PendingMs are dropped.
        private static int Reconcile(State s, CooldownMemory.Charges c, long now)
        {
            s.Pending.RemoveAll(t => now - t > PendingMs);
            if (s.LastRecharging >= 0 && c.Recharging > s.LastRecharging)
            {
                int seen = Math.Min(c.Recharging - s.LastRecharging, s.Pending.Count);
                s.Pending.RemoveRange(0, seen);
            }
            s.LastRecharging = c.Recharging;
            return Math.Max(0, c.Remaining - s.Pending.Count);
        }

        private static State GetState(string name)
        {
            if (!_states.TryGetValue(name, out var s)) _states[name] = s = new State();
            return s;
        }

        // Charges available now. Returns int.MaxValue for a skill without a cooldown.
        public static int Available(Entity player, string name)
        {
            if (CooldownMemory.TryRead(player, name, out var mc))
                return Reconcile(GetState(name), mc, Environment.TickCount64);

            var (max, cd) = Limits(player, name);
            if (max <= 0) return int.MaxValue;
            if (!_states.TryGetValue(name, out var s)) return max;
            Advance(s, cd, Environment.TickCount64);
            if (s.Spent > max) s.Spent = max;
            return max - s.Spent;
        }

        // Records one charge spent. Returns true if a charge was tracked (so it can be refunded).
        public static bool Spend(Entity player, string name)
        {
            long now = Environment.TickCount64;
            if (CooldownMemory.TryRead(player, name, out var mc))
            {
                var ms = GetState(name);
                Reconcile(ms, mc, now);   // baseline before this press
                ms.Pending.Add(now);
                return true;
            }

            var (max, cd) = Limits(player, name);
            if (max <= 0) return false;
            var s = GetState(name);
            Advance(s, cd, now);
            if (s.Spent == 0) s.RecoverAt = now + cd;   // recovery starts with the first missing charge
            if (s.Spent < max) s.Spent++;
            return true;
        }

        // Gives back a charge whose press never produced a cast.
        public static void Refund(string name)
        {
            if (!_states.TryGetValue(name, out var s)) return;
            if (s.Pending.Count > 0) { s.Pending.RemoveAt(s.Pending.Count - 1); return; }
            if (s.Spent > 0) s.Spent--;
        }

        // Entering stealth (Shroud) restores one cooldown charge of every skill with
        // VirtualSkillResetsACooldownChargeOnStealth (traps). Call once per tick.
        private static bool _wasStealthed;

        public static void Tick(Entity player)
        {
            bool stealthed = false;
            try
            {
                stealthed = player != null && player.TryGetComponent<ExileCore2.PoEMemory.Components.Buffs>(out var b)
                            && b.BuffsList != null && b.BuffsList.Exists(x => x?.Name == "stealth");
            }
            catch { }
            if (stealthed && !_wasStealthed)
            {
                foreach (var kv in _states)
                {
                    if (kv.Value.Spent <= 0) continue;
                    if (ActorSkillReader.TryGetStat(player, kv.Key, GameStat.VirtualSkillResetsACooldownChargeOnStealth, out var v) && v > 0)
                        kv.Value.Spent--;
                }
            }
            _wasStealthed = stealthed;
        }

        public static void Clear()
        {
            _states.Clear();
            CooldownMemory.Clear();
        }
    }
}
