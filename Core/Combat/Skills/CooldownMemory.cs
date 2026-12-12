using ExileCore2.PoEMemory.Components;
using ExileCore2.PoEMemory.MemoryObjects;
using System;
using System.Collections.Generic;

namespace CombatAgent.Core.Combat.Skills
{
    // Reads a skill's cooldown charges straight from game memory.
    //
    // Temporary workaround: ExileApi's Actor.ActorSkillsCooldowns walks the cooldown table with a
    // 0x48 stride, but the entries are 0x50 now, so only entry 0 lines up and every other skill
    // reads garbage MaxUses and an empty cooldown list (RemainingUses / IsOnCooldown always say
    // "ready"). Drop this once ExileApi fixes its offsets.
    //
    // Layout (PoE2, found with CE on Fire Trap, Dec 2026):
    //   ActorSkill + 0x50  6 bytes: ushort flag (0x40/0x41), ushort sub id, ushort skill id
    //   ActorSkill + 0xC8  -> skills container (holds the actor's skill and cooldown vectors)
    //   container  + 0x160 / 0x168  cooldown entry vector begin / end, 0x50 bytes per entry
    //   entry      + 0x10 / 0x18  vector of charges recharging, 16 bytes each
    //                              {float timeLeft, float total, float rate, int -1}
    //   entry      + 0x28  -> owning container (sanity check)
    //   entry      + 0x30  int MaxUses
    //   entry      + 0x34  int cooldown ms
    //   entry      + 0x3C  6 bytes, same as ActorSkill + 0x50
    // Remaining uses = MaxUses - recharging count, the same formula ExileApi uses.
    public static class CooldownMemory
    {
        private const int SkillKeyOffset = 0x50;
        private const int SkillContainerOffset = 0xC8;
        private const int ContainerCooldownBegin = 0x160;
        private const int EntrySize = 0x50;
        private const int EntryUsesBegin = 0x10;
        private const int EntryOwner = 0x28;
        private const int EntryMaxUses = 0x30;
        private const int EntryCooldownMs = 0x34;
        private const int EntryKey = 0x3C;
        private const int UseSize = 16;
        private const int MaxEntries = 256;

        public readonly struct Charges
        {
            public readonly int Max;
            public readonly int Recharging;
            public readonly int CooldownMs;
            public Charges(int max, int recharging, int cooldownMs) { Max = max; Recharging = recharging; CooldownMs = cooldownMs; }
            public int Remaining => Math.Max(0, Max - Recharging);
        }

        // Rules evaluate many times per tick; one read per skill per short window is plenty.
        private static readonly Dictionary<string, (long at, bool ok, Charges c)> _cache = new();
        private const long CacheMs = 30;

        // False when the skill is not on the actor or has no cooldown entry (no charges).
        // When the skill appears more than once on the actor (live + idle copy), the copy with
        // the fewest remaining charges wins, so a stale copy never claims a charge.
        public static bool TryRead(Entity player, string name, out Charges charges)
        {
            charges = default;
            if (player == null || string.IsNullOrEmpty(name)) return false;
            long now = Environment.TickCount64;
            if (_cache.TryGetValue(name, out var c) && now - c.at < CacheMs)
            {
                charges = c.c;
                return c.ok;
            }

            bool ok = false;
            try
            {
                if (player.TryGetComponent<Actor>(out var actor) && actor.ActorSkills != null)
                {
                    foreach (var a in actor.ActorSkills)
                    {
                        if (a == null || a.Address == 0 || a.Name != name) continue;
                        if (!TryReadSkill(a, out var cc)) continue;
                        if (!ok || cc.Remaining < charges.Remaining) charges = cc;
                        ok = true;
                    }
                }
            }
            catch { ok = false; }

            _cache[name] = (now, ok, charges);
            return ok;
        }

        private static bool TryReadSkill(ActorSkill skill, out Charges charges)
        {
            charges = default;
            var m = skill.M;
            if (m == null) return false;

            var key = m.ReadBytes(skill.Address + SkillKeyOffset, 6);
            if (key == null || key.Length < 6) return false;

            long container = m.Read<long>(skill.Address + SkillContainerOffset);
            if (container == 0) return false;
            long begin = m.Read<long>(container + ContainerCooldownBegin);
            long end = m.Read<long>(container + ContainerCooldownBegin + 8);
            if (begin == 0 || end <= begin) return false;
            long count = (end - begin) / EntrySize;
            if ((end - begin) % EntrySize != 0 || count > MaxEntries) return false;

            var table = m.ReadBytes(begin, (int)(end - begin));
            if (table == null || table.Length < count * EntrySize) return false;

            for (int i = 0; i < count; i++)
            {
                int e = i * EntrySize;
                if (!KeyMatches(table, e + EntryKey, key)) continue;
                if (BitConverter.ToInt64(table, e + EntryOwner) != container) continue;

                int max = BitConverter.ToInt32(table, e + EntryMaxUses);
                int cdMs = BitConverter.ToInt32(table, e + EntryCooldownMs);
                long ub = BitConverter.ToInt64(table, e + EntryUsesBegin);
                long ue = BitConverter.ToInt64(table, e + EntryUsesBegin + 8);
                if (max <= 0 || max > 100) return false;
                long n = ub == 0 ? 0 : (ue - ub) / UseSize;
                if (n < 0 || n > 100) return false;
                charges = new Charges(max, (int)n, cdMs);
                return true;
            }
            return false;
        }

        private static bool KeyMatches(byte[] table, int at, byte[] key)
        {
            for (int k = 0; k < 6; k++)
                if (table[at + k] != key[k]) return false;
            return true;
        }

        public static void Clear() => _cache.Clear();
    }
}
