using ExileCore2.PoEMemory.Components;
using ExileCore2.PoEMemory.MemoryObjects;
using ExileCore2.Shared.Enums;
using CombatAgent.Core.Combat.Skills;
using CombatAgent.Features.Targeting.EntityInformation;
using System;
using System.Collections.Generic;
using System.Numerics;

namespace CombatAgent.Core.Combat.Context
{
    // How close a monster is to dying from a decay detonation (Herald of Chayula's active skill),
    // after DecayForDummies (github.com/Daxtoni/DecayForDummies):
    //
    //   total decay = own decay + decay of every monster within one blast radius of it (the blast
    //                 detonates theirs too, and those blasts have the same radius, so they hit it)
    //   HP left     = life + ES - burn over the look-ahead (ignite and other damage over time,
    //                 capped at the ignite's remaining time)
    //   ratio       = total decay x (100 - chaos resistance)% / HP left
    //
    // A monster is "ready" when the ratio reaches its rarity's Decay Per HP, and "dies to burn"
    // when the burn alone takes all of its HP within the look-ahead (no point detonating it).
    // Each part can be turned off in Combat > Decay.
    public readonly struct DecayEval
    {
        public readonly int Decay;
        public readonly int Overlap;     // neighbours' decay counted (0 when turned off)
        public readonly int Health;      // life + ES now
        public readonly int Resistance;  // chaos resistance % counted (0 when turned off)
        public readonly int Burn;        // HP lost to damage over time before the blast lands
        public readonly float BurnPerSec;

        public DecayEval(int decay, int overlap, int health, int resistance, int burn, float burnPerSec)
        { Decay = decay; Overlap = overlap; Health = health; Resistance = resistance; Burn = burn; BurnPerSec = burnPerSec; }

        public int TotalDecay => Decay + Overlap;
        public int HealthLeft => Math.Max(0, Health - Burn);
        public bool DiesToBurn => Health > 0 && HealthLeft == 0;
        public double Ratio => HealthLeft > 0
            ? TotalDecay * Math.Max(0.0, 100.0 - Resistance) / 100.0 / HealthLeft : 0;
    }

    public static class DecayModel
    {
        // Herald of Chayula's blast without area increases: 2 m (grid units are 10 per metre).
        private const float BaseRadius = 20f;
        private const float DefaultRange = 120f;
        private const long SkillCacheMs = 250;

        private static long _skillAt = long.MinValue;
        private static string _skillFor;
        private static float _radius = BaseRadius, _range = DefaultRange;

        private static global::CombatAgent.Settings.DecaySettings S => CombatAgent.Instance?.Settings?.Combat?.Decay;

        public static string SkillName => S?.DecaySkill?.Value is { Length: > 0 } n ? n : "HeraldOfChayulaActivePlayer";

        // Blast radius of the decay skill: 20 x (1 + TotalSkillAreaOfEffectRadiusPctIncludingFinal / 100).
        public static float BlastRadius { get { RefreshSkill(); return _radius; } }

        // Cast range of the decay skill (AttackMaximumActionDistance), 120 when the skill has none.
        public static float CastRange { get { RefreshSkill(); return _range; } }

        private static void RefreshSkill()
        {
            long now = Environment.TickCount64;
            var name = SkillName;
            if (now - _skillAt < SkillCacheMs && name == _skillFor) return;
            _skillAt = now;
            _skillFor = name;
            var player = CombatAgent.Instance?.GameController?.Player;
            _radius = BaseRadius;
            _range = DefaultRange;
            if (player == null) return;
            if (ActorSkillReader.TryGetStat(player, name, GameStat.TotalSkillAreaOfEffectRadiusPctIncludingFinal, out var pct))
                _radius = BaseRadius * (1 + pct / 100f);
            if (ActorSkillReader.TryGetStat(player, name, GameStat.AttackMaximumActionDistance, out var range) && range > 0)
                _range = range;
        }

        private static int Stat(Entity e, GameStat stat)
        {
            try { return e?.Stats != null && e.Stats.TryGetValue(stat, out var v) ? v : 0; }
            catch { return 0; }
        }

        // Look-ahead for the burn, per rarity (Combat > Decay).
        public static float LookAheadFor(MonsterRarity rarity)
        {
            var s = S;
            if (s == null) return 0.4f;
            return rarity switch
            {
                MonsterRarity.Unique => s.BurnLookAheadUnique.Value,
                MonsterRarity.Rare => s.BurnLookAheadRare.Value,
                _ => s.BurnLookAheadNormal.Value,
            };
        }

        // Decay per HP at which a monster of this rarity is detonated (Combat > Decay). 0 = never.
        public static float ThresholdFor(MonsterRarity rarity)
        {
            var s = S;
            if (s == null) return 0.2f;
            return rarity switch
            {
                MonsterRarity.Unique => s.DecayPerHpUnique.Value,
                MonsterRarity.Rare => s.DecayPerHpRare.Value,
                _ => s.DecayPerHpNormal.Value,
            };
        }

        // Ignite and every other damage over time per second, and how long the ignite still lasts.
        // The game sums ignite, bleed and the rest itself; chaos damage over time is kept apart.
        public static (float perSec, float? igniteSec) BurnOf(Entity e)
        {
            float perMinute = Stat(e, GameStat.TotalDamageTakenPerMinuteToEnergyShieldExcessToLife)
                            + Stat(e, GameStat.TotalDamageTakenPerMinuteToEnergyShieldExtraHardExcessToLife);
            if (perMinute <= 0) return (0f, null);
            float? left = null;
            try
            {
                if (e.TryGetComponent<Buffs>(out var b) && b.BuffsList != null)
                    foreach (var x in b.BuffsList)
                        if (x?.Name == "ignited" && x.Timer > 0) { left = x.Timer; break; }
            }
            catch { }
            return (perMinute / 60f, left);
        }

        public static int ChaosResistance(Entity e) => Stat(e, GameStat.ChaosDamageResistancePct);

        // Decay of the other monsters within one blast radius of e.
        public static int OverlapOf(Entity e, IReadOnlyList<Entity> monsters)
        {
            if (e == null || monsters == null) return 0;
            float r = BlastRadius;
            var pos = e.GridPos;
            int sum = 0;
            foreach (var m in monsters)
            {
                if (m == null || m.Address == e.Address) continue;
                try
                {
                    if (Vector2.Distance(m.GridPos, pos) > r || !MonsterFilter.IsCountable(m)) continue;
                }
                catch { continue; }
                sum += CombatContext.GetDecay(m);
            }
            return sum;
        }

        public static DecayEval Evaluate(Entity e, IReadOnlyList<Entity> monsters)
        {
            if (e == null) return default;
            var s = S;
            int decay = CombatContext.GetDecay(e);
            int health = 0;
            try
            {
                if (e.TryGetComponent<Life>(out var life))
                    health = Math.Max(0, life.CurHP) + Math.Max(0, life.CurES);
            }
            catch { }

            int overlap = decay > 0 && (s?.CountNeighbours?.Value ?? true) ? OverlapOf(e, monsters) : 0;
            int res = (s?.CountChaosResistance?.Value ?? true) ? ChaosResistance(e) : 0;
            int burn = 0;
            float perSec = 0f;
            if (s?.CountBurn?.Value ?? true)
            {
                var (ps, igniteSec) = BurnOf(e);
                perSec = ps;
                float t = LookAheadFor(e.Rarity);
                if (igniteSec.HasValue) t = Math.Min(t, igniteSec.Value);
                burn = (int)(ps * t);
            }
            return new DecayEval(decay, overlap, health, res, burn, perSec);
        }

        // Has decay, can be hurt, will not burn to death on its own, and the ratio reaches its
        // rarity's threshold.
        public static bool IsReady(Entity e, IReadOnlyList<Entity> monsters)
        {
            if (e == null || MonsterFilter.CannotBeDamaged(e)) return false;
            float threshold = ThresholdFor(e.Rarity);
            if (threshold <= 0) return false;
            var ev = Evaluate(e, monsters);
            return ev.Decay > 0 && ev.Health > 0 && !ev.DiesToBurn && ev.Ratio >= threshold;
        }
    }
}
