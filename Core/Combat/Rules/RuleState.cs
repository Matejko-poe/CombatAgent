using ExileCore2.PoEMemory.Components;
using ExileCore2.PoEMemory.MemoryObjects;
using ExileCore2.Shared.Enums;
using CombatAgent.Core.Combat.Context;
using CombatAgent.Features.Targeting.EntityInformation;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System;

namespace CombatAgent.Core.Combat.Rules
{
    // Expression API surface for SkillRule conditions.
    // Members are accessed as unqualified identifiers in Dynamic LINQ expressions.
    //
    // Example conditions:
    //   "PowerCharges >= 3"
    //   "HasBuff(\"wyvern_devour_empowered\")"
    //   "ConeMonsters(40, 100) >= 5"
    //   "AnyNearbyShocked(10) && TargetIsElite"
    //   "Always"
    public class RuleState
    {
        private readonly CombatContext _ctx;
        private Entity _targetOverride; // used during bonus weight calculation

        public RuleState(CombatContext context, Entity targetOverride = null)
        {
            _ctx = context;
            _targetOverride = targetOverride;
        }

        // Lets one instance be reused across every candidate in the targeting weight pass
        // instead of allocating a RuleState per entity per tick. Internal so that it is
        // not visible to Dynamic LINQ, which only binds public members.
        internal void SetTargetOverride(Entity entity) => _targetOverride = entity;

        private Entity Target => _targetOverride ?? _ctx.LogicalTarget;

        // Monsters inside the current rule's Shape at its best aim point, and the elite-weighted
        // score. Set by RuleEvaluator per rule; 0 when the rule has Shape None.
        // Usable in conditions, e.g. "ShapeHits >= 4 || (TargetIsElite && ShapeHits >= 1)".
        public int ShapeHits { get; internal set; }
        public float ShapeScore { get; internal set; }
        // BestDecayHits only: monsters in the chosen blast that are ready to die (DecayModel). Set
        // after the aim is chosen, so it is 0 while the candidates are being filtered and only
        // decides at the final check: "TargetDecayReady && ShapeKills >= 2".
        public int ShapeKills { get; internal set; }

        // ---- Player state ----

        public int PowerCharges => _ctx.PowerCharges;
        public float HPPercent => _ctx.HPPercent;
        public float ESPercent => _ctx.ESPercent;

        public bool HasBuff(string name) => _ctx.PlayerBuffs != null && _ctx.PlayerBuffs.Contains(name);

        // Reads a player GameStat by enum name (names as ExileApi's player stats list them).
        // Returns 0 when the name is unknown or the stat is absent (the game omits zero stats).
        public double PlayerStat(string stat)
        {
            try
            {
                if (!Enum.TryParse<GameStat>(stat, out var gs)) return 0;
                var player = _ctx.Player;
                if (player == null) return 0;
                return player.Stats != null && player.Stats.TryGetValue(gs, out var v) ? v : 0;
            }
            catch { return 0; }
        }

        // Rage. Current rage comes from the CurrentRage stat, falling back to the "rage" buff's
        // charges. MaxRage is VirtualMaximumRage. RageIsMaxed uses IsAtMaximumRage, or the two
        // values when that stat is missing.
        public int Rage
        {
            get
            {
                int stat = (int)PlayerStat("CurrentRage");
                return stat > 0 ? stat : BuffCharges("rage");
            }
        }
        public int MaxRage => (int)PlayerStat("VirtualMaximumRage");
        public bool RageIsMaxed => PlayerStat("IsAtMaximumRage") > 0 || (MaxRage > 0 && Rage >= MaxRage);

        // The player's current animation stage (AnimationController.CurrentAnimationStage), the
        // same value ReAgent exposes as State.AnimationStage. 0 when not using an ability or
        // unreadable. Perfect Strike's perfect-timing window opens at stage 20.
        public int AnimationStage
        {
            get
            {
                try
                {
                    var player = _ctx.Player;
                    if (player == null || !player.TryGetComponent<Actor>(out var actor)) return 0;
                    return actor.AnimationController?.CurrentAnimationStage ?? 0;
                }
                catch { return 0; }
            }
        }

        // Returns the charge count of a player buff (e.g. BuffCharges("bone_storm_projectile_count")).
        // Returns 0 if the buff is absent.
        public int BuffCharges(string buffName)
        {
            var player = _ctx.Player;
            if (player == null) return 0;
            try
            {
                if (!player.TryGetComponent<Buffs>(out var buffs) || buffs.BuffsList == null) return 0;
                var buff = buffs.BuffsList.FirstOrDefault(b => b?.Name == buffName);
                return buff?.BuffCharges ?? 0;
            }
            catch { return 0; }
        }

        // Charges of a player buff that a specific skill owns: the buff's SourceSkillId2 equals
        // that skill's ActorSkill.Id2 (any weapon set). For generic buff names shared by several
        // skills, e.g. Salvo on Oil Barrage: SkillBuffCharges("OilBarragePlayer", "skill_seals") >= 6.
        // Returns 0 if the skill is not known or no such buff is present.
        public int SkillBuffCharges(string skillName, string buffName)
        {
            var player = _ctx.Player;
            if (player == null) return 0;
            try
            {
                if (!player.TryGetComponent<Actor>(out var actor) || actor.ActorSkills == null) return 0;
                var ids = actor.ActorSkills.Where(s => s?.Name == skillName).Select(s => (int)s.Id2).ToHashSet();
                if (ids.Count == 0) return 0;
                if (!player.TryGetComponent<Buffs>(out var buffs) || buffs.BuffsList == null) return 0;
                int best = 0;
                foreach (var b in buffs.BuffsList)
                    if (b != null && b.Name == buffName && ids.Contains(b.SourceSkillId2) && b.BuffCharges > best)
                        best = b.BuffCharges;
                return best;
            }
            catch { return 0; }
        }

        // Seconds left on a player buff, e.g. BuffTimeLeft("freezing_mark_damage_buff") < 3.
        // 0 when the buff is absent, so "< n" is also true for a missing buff. Buffs with no expiry
        // (heralds, auras) report 9999.
        public double BuffTimeLeft(string buffName)
        {
            var player = _ctx.Player;
            if (player == null) return 0;
            try
            {
                if (!player.TryGetComponent<Buffs>(out var buffs) || buffs.BuffsList == null) return 0;
                var buff = buffs.BuffsList.FirstOrDefault(b => b?.Name == buffName);
                if (buff == null) return 0;
                float t = buff.Timer;
                return float.IsInfinity(t) || float.IsNaN(t) ? 9999 : t;
            }
            catch { return 0; }
        }

        // Returns the FlaskSlot field of a player buff. Some stacking buffs store their
        // stack count here rather than in BuffCharges (e.g. Whirling Slash's
        // "spear_sandstorm_allies", which peaks at 6). Returns 0 if the buff is absent.
        public int BuffFlaskSlot(string buffName)
        {
            var player = _ctx.Player;
            if (player == null) return 0;
            try
            {
                if (!player.TryGetComponent<Buffs>(out var buffs) || buffs.BuffsList == null) return 0;
                var buff = buffs.BuffsList.FirstOrDefault(b => b?.Name == buffName);
                return buff?.FlaskSlot ?? 0;
            }
            catch { return 0; }
        }

        // ---- Target state ----

        public bool TargetIsRare   => Target?.Rarity == MonsterRarity.Rare;
        public bool TargetIsUnique => Target?.Rarity == MonsterRarity.Unique;
        public bool TargetIsElite  => TargetIsRare || TargetIsUnique;
        public bool TargetIsNormal => !TargetIsElite;

        // TargetIsNormal covers White and Magic together; these split it so a rule can apply a
        // per-rarity HP threshold (e.g. cast Contagion on a dying Magic but not a dying Rare).
        public bool TargetIsWhite => Target?.Rarity == MonsterRarity.White;
        public bool TargetIsMagic => Target?.Rarity == MonsterRarity.Magic;

        // True when a terrain ray from the player to the target is not blocked by a wall.
        // Use it to stop a rule from firing at a monster behind an obstacle.
        public bool TargetVisible
        {
            get
            {
                var t = Target;
                if (t == null) return false;
                try { return _ctx.SightCheck?.Invoke(t) ?? true; }
                catch { return true; }
            }
        }

        // True when the current target's metadata path contains the text (case-insensitive).
        // For monsters that need special handling: TargetPathContains("PlagueBringer").
        public bool TargetPathContains(string text)
        {
            var t = Target;
            if (t == null || string.IsNullOrEmpty(text)) return false;
            try { return (t.Path ?? "").Contains(text, StringComparison.OrdinalIgnoreCase); }
            catch { return false; }
        }

        // Player mana as a percentage 0-100 (100 when it cannot be read). A skill's CanUse does not
        // reflect mana, so a press without mana is swallowed: gate expensive skills on
        // "ManaPercent >= 30".
        public double ManaPercent
        {
            get
            {
                try
                {
                    return _ctx.Player != null && _ctx.Player.TryGetComponent<Life>(out var l)
                        ? l.MPPercentage * 100.0 : 100.0;
                }
                catch { return 100.0; }
            }
        }

        // Grid distance from the player to the current target. Returns a large value rather
        // than 0 when there is no target, so "TargetDistance <= 25" cannot fire on nothing.
        public double TargetDistance
        {
            get
            {
                var player = _ctx.Player;
                var t = Target;
                if (player == null || t == null) return float.MaxValue;
                try { return Vector2.Distance(player.GridPos, t.GridPos); }
                catch { return float.MaxValue; }
            }
        }

        public float TargetHPPercent
        {
            get
            {
                var t = Target;
                if (t == null) return 1f;
                try
                {
                    if (!t.TryGetComponent<Life>(out var life)) return 1f;
                    if (life.MaxHP <= 0) return 1f;
                    return (float)life.CurHP / life.MaxHP;
                }
                catch { return 1f; }
            }
        }

        // Strength of the Shock on the target, as the % extra damage it takes: 20 for a 20% shock,
        // 0 when it is not shocked. The shocked buff itself carries no magnitude; it lives in the
        // monster's stats (BaseDamageTakenPctFromShock).
        // Use in conditions like: TargetShockPct < 40
        public int TargetShockPct
        {
            get
            {
                var t = Target;
                if (t == null) return 0;
                try { return t.Stats.TryGetValue(GameStat.BaseDamageTakenPctFromShock, out var v) ? v : 0; }
                catch { return 0; }
            }
        }

        // Decay on the target (GameStat.CurrentDecay), 0 when it has none. Pair it with
        // Target Mode HighestDecay so the Condition reads the monster carrying the most decay.
        // Use in conditions like: TargetDecay > 10000
        public int TargetDecay => CombatContext.GetDecay(Target);

        // Decay as a percent of the target's remaining life + energy shield. 100 or more means
        // detonating it would kill (before resistances / mitigation). 0 with no target.
        // Use in conditions like: TargetDecayPct >= 100
        public double TargetDecayPct
        {
            get
            {
                var t = Target;
                if (t == null) return 0;
                try
                {
                    if (!t.TryGetComponent<Life>(out var life)) return 0;
                    double pool = life.CurHP + life.CurES;
                    if (pool <= 0) return 0;
                    return CombatContext.GetDecay(t) * 100.0 / pool;
                }
                catch { return 0; }
            }
        }

        public bool TargetDecayLethal => TargetDecayPct >= 100;

        // ---- Decay model (Combat > Decay; see DecayModel) ----
        // TargetDecayRatio = (own + neighbours' decay) x (100 - chaos res)% / (HP left after the
        // burn look-ahead). TargetDecayReady = the ratio reaches the target rarity's Decay Per HP,
        // the target can be hurt and it does not burn to death anyway.
        //   TargetDecayReady && !RecentlyCast("HeraldOfChayulaActivePlayer", 1000)
        private DecayEval TargetDecayEval => DecayModel.Evaluate(Target, _ctx.NearbyAlive);

        public int TargetDecayTotal => TargetDecayEval.TotalDecay;
        public int TargetDecayNeighbours => TargetDecayEval.Overlap;
        public double TargetDecayRatio => TargetDecayEval.Ratio;
        public bool TargetDecayReady => DecayModel.IsReady(Target, _ctx.NearbyAlive);
        public bool TargetDiesToBurn => TargetDecayEval.DiesToBurn;
        public double TargetBurnPerSec
        {
            get { var t = Target; return t == null ? 0 : DecayModel.BurnOf(t).perSec; }
        }
        public int TargetChaosRes => Target == null ? 0 : DecayModel.ChaosResistance(Target);

        // The decay skill's blast radius and cast range, read from its stats.
        public double DecayBlastRadius => DecayModel.BlastRadius;
        public double DecayCastRange => DecayModel.CastRange;

        // True when the target can't be damaged right now (immune phase). Such monsters are already
        // left out of targeting and counting everywhere; this is for rules on the player itself
        // or the Self target mode.
        public bool TargetCannotBeDamaged =>
            Target != null && global::CombatAgent.Features.Targeting.EntityInformation.MonsterFilter.CannotBeDamaged(Target);

        // ---- Eclipse glory farm ----
        // Detonations engulf monsters in darkness, which gives darkness, which gives Eclipse glory.
        // EclipseNeedsGlory: Eclipse is equipped, not active, and no weapon set's copy has enough
        // glory. TargetCanBeEngulfed: the target is not engulfed yet and can be.
        //   EclipseNeedsGlory && TargetCanBeEngulfed && TargetDecay > 0
        public bool EclipseNeedsGlory
        {
            get
            {
                var d = CombatAgent.Instance?.Settings?.Combat?.Decay;
                var skill = d?.EclipseSkill?.Value is { Length: > 0 } s ? s : "EclipsePlayer";
                var buff = d?.EclipseBuff?.Value is { Length: > 0 } b ? b : "eclipse";
                return SkillEquipped(skill) && global::CombatAgent.Core.Combat.Skills.GloryReader.IsGlorySkill(_ctx.Player, skill)
                       && !GloryReadyAnySet(skill) && !HasBuff(buff);
            }
        }

        public bool TargetCanBeEngulfed
        {
            get
            {
                var t = Target;
                if (t?.Stats == null) return false;
                try
                {
                    return !(t.Stats.TryGetValue(GameStat.EngulfedInDarkness, out var a) && a != 0)
                           && !(t.Stats.TryGetValue(GameStat.CannotBeEngulfedInDarkness, out var c) && c != 0);
                }
                catch { return false; }
            }
        }

        public bool TargetHasBuff(string name)
        {
            var t = Target;
            if (t == null) return false;
            try
            {
                if (!t.TryGetComponent<Buffs>(out var buffs) || buffs.BuffsList == null) return false;
                return buffs.BuffsList.Any(b => b?.Name == name);
            }
            catch { return false; }
        }

        // Returns the charge count of a buff on the current target.
        // Use in conditions like: TargetBuffCharges("bone_storm_projectile_count") > 5
        public int TargetBuffCharges(string name)
        {
            var t = Target;
            if (t == null) return 0;
            try
            {
                if (!t.TryGetComponent<Buffs>(out var buffs) || buffs.BuffsList == null) return 0;
                var buff = buffs.BuffsList.FirstOrDefault(b => b?.Name == name);
                return buff?.BuffCharges ?? 0;
            }
            catch { return 0; }
        }

        // Returns how many times a buff appears in the target's buff list.
        // Use for buffs that stack as separate entries rather than charges.
        // Use in conditions like: TargetBuffCount("ignite") > 5
        public int TargetBuffCount(string name)
        {
            var t = Target;
            if (t == null) return 0;
            try
            {
                if (!t.TryGetComponent<Buffs>(out var buffs) || buffs.BuffsList == null) return 0;
                return buffs.BuffsList.Count(b => b?.Name == name);
            }
            catch { return 0; }
        }

        public bool TargetIsCullable => Target != null && IsCullableEntity(Target);

        // True while the target shows the "primed for stun" icon (stun_indicator.ao attached to it).
        // The game spawns that effect only while the skill/support that uses it is equipped, so this is
        // also false for every monster when that gem is not slotted. See StunIndicator.
        // Use in conditions like: TargetIsPrimedForStun
        public bool TargetIsPrimedForStun => Target != null && StunIndicator.IsPrimed(Target);

        // True while the target shows the Killing Palm cull icon (culling_Indicator.ao attached to it).
        // Only exists while the relevant gem is equipped. Use in conditions like: TargetMarkedForCull
        public bool TargetMarkedForCull => Target != null && StunIndicator.IsMarkedForCull(Target);

        // ---- Spatial queries (use double params so integer literals work without suffix) ----

        public int ConeMonsters(double halfAngleDeg, double range)
        {
            var player = _ctx.Player;
            var target = Target;
            if (player == null || target == null) return 0;

            try
            {
                var dir = target.GridPos - player.GridPos;
                if (dir == Vector2.Zero) return 0;
                dir = Vector2.Normalize(dir);

                float cosHalf = MathF.Cos((float)halfAngleDeg * MathF.PI / 180f);
                float cosHalfSq = cosHalf * cosHalf;
                float rangeSqf = (float)(range * range);

                int count = 0;
                foreach (var e in _ctx.NearbyAlive)
                {
                    var toMon = e.GridPos - player.GridPos;
                    float distSq = toMon.LengthSquared();
                    if (distSq == 0f || distSq > rangeSqf) continue;
                    float dot = Vector2.Dot(dir, toMon);
                    if (dot > 0f && dot * dot >= cosHalfSq * distSq) count++;
                }
                return count;
            }
            catch { return 0; }
        }

        public int NearbyMonsters(double range)
        {
            var player = _ctx.Player;
            if (player == null) return 0;
            float rangeSqf = (float)(range * range);
            return _ctx.NearbyAlive.Count(e =>
                Vector2.DistanceSquared(player.GridPos, e.GridPos) <= rangeSqf);
        }

        public bool NearbyCorpse(double range)
        {
            var player = _ctx.Player;
            if (player == null) return false;
            float rangeSqf = (float)(range * range);
            return _ctx.NearbyDead.Any(e =>
                Vector2.DistanceSquared(player.GridPos, e.GridPos) <= rangeSqf);
        }

        public bool AnyNearbyShocked(double range)
        {
            var player = _ctx.Player;
            if (player == null) return false;
            float rangeSqf = (float)(range * range);
            return _ctx.NearbyAlive.Any(e =>
                Vector2.DistanceSquared(player.GridPos, e.GridPos) <= rangeSqf &&
                HasShockedBuff(e));
        }

        // Monsters primed for stun within range of the player (includes the target).
        // Use in conditions like: NearbyPrimedForStun(30) >= 2
        public int NearbyPrimedForStun(double range)
        {
            var player = _ctx.Player;
            if (player == null) return 0;
            float rangeSqf = (float)(range * range);
            int count = 0;
            foreach (var e in _ctx.NearbyAlive)
            {
                if (Vector2.DistanceSquared(player.GridPos, e.GridPos) <= rangeSqf && StunIndicator.IsPrimed(e)) count++;
            }
            return count;
        }

        public bool AnyNearbyPrimedForStun(double range) => NearbyPrimedForStun(range) > 0;

        // Primed monsters within range of the target, not counting the target itself.
        public int PrimedNearTarget(double range)
        {
            var t = Target;
            if (t == null) return 0;
            float rangeSqf = (float)(range * range);
            long targetAddr = t.Address;
            int count = 0;
            foreach (var e in _ctx.NearbyAlive)
            {
                if (e.Address == targetAddr) continue;
                if (Vector2.DistanceSquared(t.GridPos, e.GridPos) <= rangeSqf && StunIndicator.IsPrimed(e)) count++;
            }
            return count;
        }

        // Monsters showing the Killing Palm cull icon within range of the player (includes the target).
        public int NearbyMarkedForCull(double range)
        {
            var player = _ctx.Player;
            if (player == null) return 0;
            float rangeSqf = (float)(range * range);
            int count = 0;
            foreach (var e in _ctx.NearbyAlive)
            {
                if (Vector2.DistanceSquared(player.GridPos, e.GridPos) <= rangeSqf && StunIndicator.IsMarkedForCull(e)) count++;
            }
            return count;
        }

        public bool AnyNearbyMarkedForCull(double range) => NearbyMarkedForCull(range) > 0;

        // Rare/Unique monsters within range of the player, targeted or not.
        public int NearbyElites(double range)
        {
            var player = _ctx.Player;
            if (player == null) return 0;
            float rangeSqf = (float)(range * range);
            return _ctx.NearbyAlive.Count(e =>
                (e.Rarity == MonsterRarity.Rare || e.Rarity == MonsterRarity.Unique) &&
                Vector2.DistanceSquared(player.GridPos, e.GridPos) <= rangeSqf);
        }

        // Magic monsters within range of the player, targeted or not.
        public int NearbyMagic(double range)
        {
            var player = _ctx.Player;
            if (player == null) return 0;
            float rangeSqf = (float)(range * range);
            return _ctx.NearbyAlive.Count(e =>
                e.Rarity == MonsterRarity.Magic &&
                Vector2.DistanceSquared(player.GridPos, e.GridPos) <= rangeSqf);
        }

        public bool HasCullableElite(double range)
        {
            var player = _ctx.Player;
            if (player == null) return false;
            float rangeSqf = (float)(range * range);
            return _ctx.NearbyAlive.Any(e =>
                (e.Rarity == MonsterRarity.Rare || e.Rarity == MonsterRarity.Unique) &&
                Vector2.DistanceSquared(player.GridPos, e.GridPos) <= rangeSqf &&
                IsCullableEntity(e));
        }

        // True if any alive monster within range is mid-cast (ActionFlags.UsingAbility).
        // Use to time a Parry / block window against an incoming telegraphed attack.
        public bool AnyNearbyUsingAbility(double range)
        {
            var player = _ctx.Player;
            if (player == null) return false;
            float rangeSqf = (float)(range * range);
            return _ctx.NearbyAlive.Any(e =>
                Vector2.DistanceSquared(player.GridPos, e.GridPos) <= rangeSqf &&
                IsUsingAbility(e));
        }

        // True if a server ground effect (degen puddle) is within range of the player.
        public bool NearbyGroundEffect(double range)
        {
            var player = _ctx.Player;
            if (player == null || _ctx.GroundEffects == null) return false;
            float rangeSqf = (float)(range * range);
            return _ctx.GroundEffects.Any(e =>
                Vector2.DistanceSquared(player.GridPos, e.GridPos) <= rangeSqf);
        }

        public bool AnyNearbyHasBuff(string buffName, double range)
        {
            var player = _ctx.Player;
            if (player == null) return false;
            float rangeSqf = (float)(range * range);
            return _ctx.NearbyAlive.Any(e =>
                Vector2.DistanceSquared(player.GridPos, e.GridPos) <= rangeSqf &&
                HasEntityBuff(e, buffName));
        }

        // Returns true if any nearby monster has hasBuff AND does NOT have missingBuff.
        // Use case: spread Contagion to a monster that already carries Essence Drain.
        public bool AnyNearbyHasBuffWithout(string hasBuff, string missingBuff, double range)
        {
            var player = _ctx.Player;
            if (player == null) return false;
            float rangeSqf = (float)(range * range);
            return _ctx.NearbyAlive.Any(e =>
                Vector2.DistanceSquared(player.GridPos, e.GridPos) <= rangeSqf &&
                HasEntityBuff(e, hasBuff) &&
                !HasEntityBuff(e, missingBuff));
        }

        // ---- Target-relative spatial queries ----
        //
        // Everything above measures from the player. These measure from the current target,
        // which is what "is this target standing in a pack?" actually asks. All of them
        // exclude the target itself from the count/scan, so `MonstersNearTarget(40) >= 5`
        // means five monsters *besides* the one being aimed at.
        //
        // Backed by the CombatContext scan, so a monster further from the player than
        // CombatContextBuilder.SCAN_RANGE is not visible here however close it is to the target.

        public int MonstersNearTarget(double range)
        {
            var t = Target;
            if (t == null) return 0;
            float rangeSqf = (float)(range * range);
            long targetAddr = t.Address;

            int count = 0;
            foreach (var e in _ctx.NearbyAlive)
            {
                if (e.Address == targetAddr) continue;
                if (Vector2.DistanceSquared(t.GridPos, e.GridPos) <= rangeSqf) count++;
            }
            return count;
        }

        public bool AnyNearTargetHasBuff(string buffName, double range)
        {
            var t = Target;
            if (t == null) return false;
            float rangeSqf = (float)(range * range);
            long targetAddr = t.Address;
            return _ctx.NearbyAlive.Any(e =>
                e.Address != targetAddr &&
                Vector2.DistanceSquared(t.GridPos, e.GridPos) <= rangeSqf &&
                HasEntityBuff(e, buffName));
        }

        // Target-relative counterpart to AnyNearbyHasBuffWithout: a monster near the target
        // that carries hasBuff but not missingBuff (e.g. one to spread Contagion onto).
        public bool AnyNearTargetHasBuffWithout(string hasBuff, string missingBuff, double range)
        {
            var t = Target;
            if (t == null) return false;
            float rangeSqf = (float)(range * range);
            long targetAddr = t.Address;
            return _ctx.NearbyAlive.Any(e =>
                e.Address != targetAddr &&
                Vector2.DistanceSquared(t.GridPos, e.GridPos) <= rangeSqf &&
                HasEntityBuff(e, hasBuff) &&
                !HasEntityBuff(e, missingBuff));
        }

        // True if one monster near the target carries both buffs at once. Use to detect that
        // a two-debuff combo (e.g. Essence Drain + Contagion) is already running on the pack.
        public bool AnyNearTargetHasBothBuffs(string buffA, string buffB, double range)
        {
            var t = Target;
            if (t == null) return false;
            float rangeSqf = (float)(range * range);
            long targetAddr = t.Address;
            return _ctx.NearbyAlive.Any(e =>
                e.Address != targetAddr &&
                Vector2.DistanceSquared(t.GridPos, e.GridPos) <= rangeSqf &&
                HasEntityBuff(e, buffA) &&
                HasEntityBuff(e, buffB));
        }

        // ---- Non-monster entity queries ----
        //
        // Counts nearby non-monster entities, plus live friendly monsters such as totems, whose
        // metadata path contains pathSubstring: deployed objects, spell effects, walls, totems.
        // Use a distinctive fragment, not the full path, e.g. NearbyObjectCount("TornadoShotTornado", 20)
        // or ObjectCountNearTarget("Totems/ShockwaveTotem", 30).

        public int NearbyObjectCount(string pathSubstring, double range)
        {
            var player = _ctx.Player;
            if (player == null) return 0;
            return CountObjects(pathSubstring, player.GridPos, range);
        }

        public int ObjectCountNearTarget(string pathSubstring, double range)
        {
            var t = Target;
            if (t == null) return 0;
            return CountObjects(pathSubstring, t.GridPos, range);
        }

        // True if any object matching pathA is within range of any object matching pathB.
        //   ObjectNearObject("Totems/ShockwaveTotem", "FrostWall/ShieldBarricade", 30)
        public bool ObjectNearObject(string pathA, string pathB, double range)
        {
            var objects = _ctx.NearbyObjects;
            var paths = _ctx.NearbyObjectPaths;
            if (objects == null || paths == null || string.IsNullOrEmpty(pathA) || string.IsNullOrEmpty(pathB)) return false;
            int n = Math.Min(objects.Count, paths.Count);
            for (int i = 0; i < n; i++)
            {
                if (!paths[i].Contains(pathA, StringComparison.OrdinalIgnoreCase)) continue;
                try
                {
                    if (CountObjects(pathB, objects[i].GridPos, range) > 0) return true;
                }
                catch { }
            }
            return false;
        }

        // Casts of skillName since the latest cast of any skill in sinceSkills (comma list).
        //   CastsSince("ShieldWallPlayer", "InfernalCryPlayer,FerociousRoarPlayer") < 2
        public int CastsSince(string skillName, string sinceSkills)
        {
            var since = (sinceSkills ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            return _ctx.CastTracker?.CastsSince(skillName, since) ?? 0;
        }

        private int CountObjects(string pathSubstring, Vector2 origin, double range)
        {
            var objects = _ctx.NearbyObjects;
            var paths = _ctx.NearbyObjectPaths;
            if (objects == null || paths == null || string.IsNullOrEmpty(pathSubstring)) return 0;

            float rangeSqf = (float)(range * range);
            int count = 0;

            // Index-parallel lists — paths[i] is the cached Entity.Path of objects[i].
            int n = Math.Min(objects.Count, paths.Count);
            for (int i = 0; i < n; i++)
            {
                if (!paths[i].Contains(pathSubstring, StringComparison.OrdinalIgnoreCase)) continue;
                try
                {
                    if (Vector2.DistanceSquared(origin, objects[i].GridPos) <= rangeSqf) count++;
                }
                catch { }
            }
            return count;
        }

        // ---- Minion state ----

        // Returns true if any nearby minion whose path contains minionPath
        // has a skill named skillName that is not on cooldown.
        // Example: MinionSkillReady("SkeletonArcherPlayerSummoned", "GasShotSkeletonSniperMinion")
        public bool MinionSkillReady(string minionPath, string skillName)
        {
            // Pass 1 — NearbyAlive snapshot (reliable managed references, no DeployedObject.Entity null risk).
            foreach (var entity in _ctx.NearbyAlive)
            {
                if (MinionHasSkillReady(entity, minionPath, skillName))
                    return true;
            }

            // Pass 2 — Actor.DeployedObjects fallback (covers minions outside scan radius).
            var player = _ctx.Player;
            if (player == null) return false;
            try
            {
                if (!player.TryGetComponent<Actor>(out var playerActor)) return false;
                var deployed = playerActor.DeployedObjects;
                if (deployed == null) return false;
                foreach (var obj in deployed)
                {
                    Entity entity;
                    try { entity = obj?.Entity; } catch { continue; }
                    if (MinionHasSkillReady(entity, minionPath, skillName))
                        return true;
                }
            }
            catch { }
            return false;
        }

        private static bool MinionHasSkillReady(Entity entity, string minionPath, string skillName)
        {
            try
            {
                if (entity == null || !entity.IsValid || !entity.IsAlive) return false;
                var path = entity.Path ?? "";
                if (!path.Contains(minionPath, StringComparison.OrdinalIgnoreCase)) return false;
                if (!entity.TryGetComponent<Actor>(out var actor)) return false;
                var skills = actor.ActorSkills;
                if (skills == null) return false;
                foreach (var skill in skills)
                {
                    if (skill == null) continue;
                    if (!string.Equals(skill.Name, skillName, StringComparison.OrdinalIgnoreCase)) continue;
                    return !skill.IsOnCooldown;
                }
            }
            catch { }
            return false;
        }

        // ---- Cast history ----

        // Returns true if skillName was cast on the current target within cooldownMs milliseconds.
        // Use this to prevent re-casting a projectile skill before it lands on the target.
        public bool RecentlyCastOn(string skillName, double cooldownMs) =>
            _ctx.CastTracker?.WasRecentlyCast(Target, skillName, cooldownMs) ?? false;

        // Returns true if skillName was cast at any target within cooldownMs.
        // Target-independent counterpart to RecentlyCastOn — use for rotation-wide
        // throttles that must survive a target switch.
        public bool RecentlyCast(string skillName, double cooldownMs) =>
            _ctx.CastTracker?.WasRecentlyCastAnywhere(skillName, cooldownMs) ?? false;

        // For limited ground effects with no entity (Volcano). True if ANY ONE of the newest
        // `limit` placements still active (within durationMs) is near the current target. It does
        // NOT wait for `limit` placements, so with one placement down it is already true and a
        // second is never cast. To fill every slot use GroundSlotsFree(skill) > 0, which reads
        // the limit and duration from the skill's own stats.
        public bool GroundCovered(string skillName, double range, double durationMs, int limit)
        {
            var t = Target;
            if (t == null) return false;
            return _ctx.CastTracker?.IsCoveredByPlacement(skillName, t.GridPos, range, durationMs, limit) ?? false;
        }

        // A frozen White/Magic monster has a Rare/Unique next to it (see TargetMode.FrozenNearElite).
        public bool FrozenNearElite => _ctx.PickFrozenNearElite() != null;

        // Number of the player's detached actions run by skillName. Lingering effects such as
        // Orb of Storms keep one entry per instance that is still up.
        public int DetachedCount(string skillName)
        {
            try
            {
                if (_ctx.Player == null || !_ctx.Player.TryGetComponent<Actor>(out var actor)) return 0;
                return actor.DetachedActions?.Count(a => a?.Skill?.Name == skillName) ?? 0;
            }
            catch { return 0; }
        }

        // ---- Traps on the ground ----
        //
        // Thrown traps hang off the player's Actor.DetachedActions under the throw skill's name
        // (NullTrapThrowPlayer, ...), with the trap's grid position in DestinationX/Y. Traps thrown
        // in stealth do not trigger until stealth breaks; these tags time the detonation:
        //   HasBuff("stealth") && ArmedTraps() >= 1 && (MonstersOnTraps(15) >= 3 || EliteOnTrap(15))
        // Entries further than TrapScanRange from the player are ignored (left behind / stale).
        private const float TrapScanRange = 200f;

        internal List<Vector2> TrapPositions() => TrapPositionsOf(_ctx.Player);

        internal static List<Vector2> TrapPositionsOf(ExileCore2.PoEMemory.MemoryObjects.Entity player)
        {
            var list = new List<Vector2>();
            try
            {
                if (player == null || !player.TryGetComponent<Actor>(out var actor) || actor.DetachedActions == null) return list;
                float maxSq = TrapScanRange * TrapScanRange;
                foreach (var a in actor.DetachedActions)
                {
                    var name = a?.Skill?.Name;
                    if (name == null || !name.EndsWith("TrapThrowPlayer", StringComparison.Ordinal)) continue;
                    var p = new Vector2(a.DestinationX, a.DestinationY);
                    if (p == Vector2.Zero || Vector2.DistanceSquared(player.GridPos, p) > maxSq) continue;
                    list.Add(p);
                }
            }
            catch { }
            return list;
        }

        // Traps of the player's currently on the ground.
        public int ArmedTraps() => TrapPositions().Count;

        // The player's traps within radius of the current target (one thrown trap can place
        // several). Use to set traps off once enough sit under a boss:
        //   HasBuff("stealth") && TargetIsElite && TrapsNearTarget(25) >= 3
        public int TrapsNearTarget(double radius)
        {
            var t = Target;
            if (t == null) return 0;
            float rSq = (float)(radius * radius);
            return TrapPositions().Count(p => Vector2.DistanceSquared(p, t.GridPos) <= rSq);
        }

        // Trap presses (any *TrapThrowPlayer) since the player last entered stealth; 0 out of
        // stealth. Presses that never cast are taken back. Use to leave stealth after N traps:
        //   HasBuff("stealth") && StealthTraps() >= 3
        public int StealthTraps() => global::CombatAgent.Core.Combat.Skills.StealthTrapCounter.Count;

        // Live hostile monsters within radius of any of the player's traps (each counted once).
        public int MonstersOnTraps(double radius)
        {
            var traps = TrapPositions();
            if (traps.Count == 0) return 0;
            float rSq = (float)(radius * radius);
            return _ctx.NearbyAlive.Count(e => traps.Any(p => Vector2.DistanceSquared(p, e.GridPos) <= rSq));
        }

        // A Rare/Unique stands within radius of one of the player's traps.
        public bool EliteOnTrap(double radius)
        {
            var traps = TrapPositions();
            if (traps.Count == 0) return false;
            float rSq = (float)(radius * radius);
            return _ctx.NearbyAlive.Any(e =>
                (e.Rarity == MonsterRarity.Rare || e.Rarity == MonsterRarity.Unique) &&
                traps.Any(p => Vector2.DistanceSquared(p, e.GridPos) <= rSq));
        }

        // True while a press of skillName has not been seen to start casting. A rule uses it
        // to avoid pressing another key over a queued cast.
        public bool CastPending(string skillName) =>
            _ctx.CastTracker?.IsPending(skillName) ?? false;

        // How many placements of skillName are currently active (same limit/duration rules).
        public int ActiveGround(string skillName, double durationMs, int limit) =>
            _ctx.CastTracker?.ActivePlacements(skillName, durationMs, limit) ?? 0;

        // ---- Ground effects: limit and duration read from the skill itself ----

        // Reads a skill stat (GameStat enum name, e.g. "BaseLimit") from the live actor skill.
        // Returns 0 when the skill or stat is absent.
        public double SkillStat(string skillName, string stat)
        {
            if (!Enum.TryParse<GameStat>(stat, out var gs)) return 0;
            return global::CombatAgent.Core.Combat.Skills.ActorSkillReader.TryGetStat(_ctx.Player, skillName, gs, out var v) ? v : 0;
        }

        // Max placements of a limited ground skill. The limit support (Overabundance) shows up
        // as BaseLimit = 1 on the skill, on top of the skill's own single placement: 1 + BaseLimit.
        public int SkillLimit(string skillName) => 1 + (int)Math.Max(0, SkillStat(skillName, "BaseLimit"));

        // How long a placement lasts, counted from the press: SkillEffectDuration (already
        // includes the limit support's duration cut) plus the cast time before the effect starts.
        // Falls back to 4000 ms when the stat cannot be read.
        public double SkillDurationMs(string skillName)
        {
            double d = SkillStat(skillName, "SkillEffectDuration");
            if (d <= 0) d = 4000;
            return d + SkillStat(skillName, "SpellCastDurationMs");
        }

        // How many more placements fit before the skill's limit is reached.
        //   GroundSlotsFree("VolcanoPlayer") > 0
        public int GroundSlotsFree(string skillName)
        {
            int limit = SkillLimit(skillName);
            return limit - ActiveGround(skillName, SkillDurationMs(skillName), limit);
        }

        // The Combo Range menu setting (grid units). Use it in conditions instead of a literal, so
        // every profile follows the one setting: TargetDistance <= ComboRange
        public double ComboRange => CombatAgent.Instance?.Settings?.Combat?.ComboRange?.Value ?? 55f;

        // True when the target has at least "Elite In Pack: Monsters" other monsters within
        // "Elite In Pack: Radius", or the player does (menu settings). False when that setting is 0. An elite target in
        // a pack is judged Normal for AppliesTo; TargetIsElite itself stays rarity-only, so use
        // "TargetIsElite && !TargetInPack" for a lone elite.
        public bool TargetInPack
        {
            get
            {
                var c = CombatAgent.Instance?.Settings?.Combat;
                int need = c?.ElitePackMonsters?.Value ?? 0;
                if (need <= 0) return false;
                float radius = c.ElitePackRadius.Value;
                if (MonstersNearTarget(radius) >= need) return true;
                // The player being surrounded counts too. The target itself is not one of them.
                var t = Target;
                var player = _ctx.Player;
                int around = NearbyMonsters(radius);
                if (t != null && player != null && Vector2.Distance(player.GridPos, t.GridPos) <= radius) around--;
                return around >= need;
            }
        }

        // True if skillName was the single most recent cast, at any target. Two rules that each
        // require the other's skill to have been the last cast alternate strictly, which is how
        // a profile expresses an A/B rotation. If one of the pair is on cooldown, give it a
        // second unconditional rule at a lower priority so the other still fires.
        public bool LastCast(string skillName) =>
            string.Equals(_ctx.CastTracker?.LastSkill, skillName, StringComparison.Ordinal);

        // ---- Skill state ----

        // True if the skill is bound on the skill bar at all, whether or not it can be used
        // right now. Use to gate a setup skill on its payoff skill being slotted.
        public bool SkillEquipped(string name) =>
            _ctx.Skills?.Any(s => s.Name == name) ?? false;

        public bool SkillCanUse(string name)
        {
            var skill = _ctx.Skills?.FirstOrDefault(s => s.Name == name);
            return (skill?.CanUse ?? false)
                && !global::CombatAgent.Core.Combat.Skills.ActorSkillReader.AnyOnCooldown(_ctx.Player, name)
                && global::CombatAgent.Core.Combat.Skills.ActorSkillReader.ChargesLeft(_ctx.Player, name) > 0;
        }

        // Cooldown charges left: ExileApi's RemainingUses as the game reports it (a use can be
        // free, so presses are not subtracted). 0 when the character does not have the skill; a
        // skill without a cooldown reports 99.
        //   SkillCharges("ConcussiveTrapThrowPlayer") >= 2
        // Works for any skill the character has, on the bar or not: skills socketed in a meta gem
        // (Weaver's Trap throws its socketed traps) are not on the bar.
        //   SkillCharges("FireTrapThrowPlayer") + SkillCharges("PoisonTrapThrowPlayer") > 0
        public int SkillCharges(string name)
        {
            if (!SkillEquipped(name) && !CharacterHasSkill(name)) return 0;
            int n = global::CombatAgent.Core.Combat.Skills.ActorSkillReader.ChargesLeft(_ctx.Player, name);
            return n == int.MaxValue ? 99 : n;
        }

        // ---- Glory (Eclipse, War Banner, ...) ----
        // Each weapon set has its own copy of a glory skill with its own glory. Sets are numbered
        // as in game: 1 and 2. The skill bar casts the equipped set's copy. A glory skill is only
        // picked when some copy is ready (the rule engine checks that by itself), and with Glory
        // Weapon Swap on the routine swaps to the ready set before casting.
        //   GloryReady("EclipsePlayer")            equipped set's copy is ready
        //   GloryReadyAnySet("EclipsePlayer")      either set (a swap may come first)
        //   Glory("WarBannerPlayer", 2) >= 40      set 2's glory
        //   GloryPct("EclipsePlayer") >= 50        equipped set's glory as % of its maximum

        // Equipped weapon set, 1 or 2 (0 when unreadable).
        public int ActiveWeaponSet => global::CombatAgent.Core.Combat.Skills.GloryReader.ActiveSet(_ctx.Player);

        public double Glory(string name) => Glory(name, ActiveWeaponSet);
        public double Glory(string name, int set) =>
            global::CombatAgent.Core.Combat.Skills.GloryReader.TryGet(_ctx.Player, name, set, out var i) ? i.Glory : 0;

        // Glory needed to cast, after modifiers (VirtualAmountOfGloryRequired). 0 for a non-glory skill.
        public int GloryRequired(string name) => GloryRequired(name, ActiveWeaponSet);
        public int GloryRequired(string name, int set) =>
            global::CombatAgent.Core.Combat.Skills.GloryReader.TryGet(_ctx.Player, name, set, out var i) ? i.Required : 0;

        public double GloryPct(string name) => GloryPct(name, ActiveWeaponSet);
        public double GloryPct(string name, int set) =>
            global::CombatAgent.Core.Combat.Skills.GloryReader.TryGet(_ctx.Player, name, set, out var i) && i.Max > 0
                ? i.Glory * 100.0 / i.Max : 0;

        public bool GloryReady(string name) => GloryReady(name, ActiveWeaponSet);
        public bool GloryReady(string name, int set) =>
            global::CombatAgent.Core.Combat.Skills.GloryReader.TryGet(_ctx.Player, name, set, out var i) && i.Ready;

        public bool GloryReadyAnySet(string name) => GloryReady(name, 1) || GloryReady(name, 2);

        // ExileApi's GlorySkillInfo.DecaysIn for the skill's copy, as reported (unit unverified;
        // the recorder's glory notes print it next to the glory). -1 when the set has no copy.
        //   GloryReady("EclipsePlayer") && GloryDecaysIn("EclipsePlayer") < 2
        public double GloryDecaysIn(string name) => GloryDecaysIn(name, ActiveWeaponSet);
        public double GloryDecaysIn(string name, int set) =>
            global::CombatAgent.Core.Combat.Skills.GloryReader.TryGet(_ctx.Player, name, set, out var i) ? i.DecaysIn : -1;

        // The character's actor lists a skill by this name (bar, socketed in a meta gem, triggered).
        private bool CharacterHasSkill(string name)
        {
            try
            {
                var player = _ctx.Player;
                return player != null && player.TryGetComponent<Actor>(out var actor) && actor.ActorSkills != null
                       && actor.ActorSkills.Any(a => a != null && a.Name == name);
            }
            catch { return false; }
        }
        // True while the player is mid-ability and the current action's name contains the given text
        // (case-insensitive). Channelled skills show up under their animation action, for example
        // Oil Barrage is "ElectricSpit". Use it to keep a channel going after the resource that
        // started it is spent:  "PowerCharges >= 3 || IsChannelling(\"ElectricSpit\")".
        // Read live from the player's actor each call; returns false when it cannot be read.
        public bool IsChannelling(string actionName)
        {
            try
            {
                if (string.IsNullOrEmpty(actionName)) return false;
                var player = _ctx.Player;
                if (player == null || !player.TryGetComponent<Actor>(out var actor)) return false;
                if (!actor.Action.HasFlag(ActionFlags.UsingAbility)) return false;
                var type = actor.CurrentAction?.ActionType.ToString();
                return type != null && type.IndexOf(actionName, StringComparison.OrdinalIgnoreCase) >= 0;
            }
            catch { return false; }
        }


        // True while the game reports the skill itself as in use (ActorSkill.IsUsing or
        // IsUsingOrCharging, any weapon set). Unlike IsChannelling this does not depend on the
        // actor's action name: Oil Barrage channelled in Wyvern form shows the action "WyvernSwipe",
        // never "ElectricSpit". WARNING: for Oil Barrage this stays TRUE while idle (recording
        // 2026-12-13), so it is NOT a channel signal. Hold Oil Barrage with
        // SkillStage("OilBarragePlayer") > 3 instead (3 idle, climbs to ~96 while channelling).
        public bool SkillInUse(string name)
        {
            try
            {
                var player = _ctx.Player;
                if (player == null || !player.TryGetComponent<Actor>(out var actor) || actor.ActorSkills == null) return false;
                return actor.ActorSkills.Any(s => s != null && s.Name == name && (s.IsUsing || s.IsUsingOrCharging));
            }
            catch { return false; }
        }

        // Current stage of a staged skill: channel progress (Snipe runs 0..20), reload step
        // (crossbow ammo skills sit at 3 when a reload is due), or deployed-object count for
        // skills that encode it there (Orb of Storms is stage - 2).
        // Returns 0 when the skill is not on the bar, so a missing skill never wedges a rule.
        public int SkillStage(string name)
        {
            // See ActorSkillReader: the skill bar can hand back the idle duplicate of a skill.
            int best = 0;
            try { best = _ctx.Skills?.FirstOrDefault(s => s.Name == name)?.Skill?.SkillUseStage ?? 0; } catch { }
            int live = global::CombatAgent.Core.Combat.Skills.ActorSkillReader.MaxStage(_ctx.Player, name);
            return live > best ? live : best;
        }

        // Charge-and-release skills (Ember Fusillade). The stage climbs while charging and is
        // released at releaseStage, after which it FALLS back to idle as the volley fires. A plain
        // "stage < releaseStage" rule cannot tell those apart, so mid-volley it matched again at
        // stage 10 and re-pressed the skill, recharging it instead of letting it finish.
        // This latches once the stage reaches releaseStage and stays true until it is back at the
        // idle stage (<= 3) or MaxReleaseMs has passed. Call it first in the condition so every
        // tick observes the stage.
        private static readonly System.Collections.Generic.Dictionary<string, long> _releaseLatch = new();
        private const long MaxReleaseMs = 4000;

        public bool SkillReleasing(string name, int releaseStage)
        {
            int stage = SkillStage(name);
            long now = System.Environment.TickCount64;
            if (_releaseLatch.TryGetValue(name, out long since))
            {
                if (stage <= 3 || now - since > MaxReleaseMs) { _releaseLatch.Remove(name); return false; }
                return true;
            }
            if (stage >= releaseStage) { _releaseLatch[name] = now; return true; }
            return false;
        }

        // Remaining charges of a cooldown-with-uses skill (grenades). Returns 0 when the skill
        // is absent, which makes cross-skill comparisons treat an unslotted skill as depleted.
        public int SkillUses(string name)
        {
            try { return _ctx.Skills?.FirstOrDefault(s => s.Name == name)?.Skill?.RemainingUses ?? 0; }
            catch { return 0; }
        }

        // ---- Constants ----

        public bool Always => true;

        // ---- Static helpers ----

        private static bool HasEntityBuff(Entity e, string buffName)
        {
            try
            {
                if (!e.TryGetComponent<Buffs>(out var buffs) || buffs.BuffsList == null) return false;
                return buffs.BuffsList.Any(b => b?.Name == buffName);
            }
            catch { return false; }
        }

        private static bool HasShockedBuff(Entity e) => HasEntityBuff(e, "shocked");

        private static bool IsUsingAbility(Entity e)
        {
            try
            {
                if (!e.TryGetComponent<Actor>(out var actor)) return false;
                return actor.Action.HasFlag(ActionFlags.UsingAbility);
            }
            catch { return false; }
        }

        private static bool IsCullableEntity(Entity e)
        {
            try
            {
                if (!e.TryGetComponent<Life>(out var life)) return false;
                if (life.MaxHP <= 0 || life.CurHP <= 0) return false;
                float hp = (float)life.CurHP / life.MaxHP;
                return e.Rarity switch
                {
                    MonsterRarity.Unique => hp <= 0.05f,
                    MonsterRarity.Rare   => hp <= 0.10f,
                    MonsterRarity.Magic  => hp <= 0.20f,
                    MonsterRarity.White  => hp <= 0.30f,
                    _                   => false,
                };
            }
            catch { return false; }
        }
    }
}
