using ExileCore2.PoEMemory.Components;
using ExileCore2.PoEMemory.MemoryObjects;
using ExileCore2.Shared.Enums;
using CombatAgent.Core.Combat.Rules;
using CombatAgent.Core.Combat.Skills;
using CombatAgent.Features.Targeting.EntityInformation;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

namespace CombatAgent.Core.Combat.Context
{
    public class CombatContext
    {
        // Player
        public Entity Player { get; init; }
        public int PowerCharges { get; init; }
        public float HPPercent { get; init; }
        public float ESPercent { get; init; }
        public IReadOnlyList<string> PlayerBuffs { get; init; }

        // Skills available this tick
        public IReadOnlyCollection<ActiveSkill> Skills { get; init; }

        // Resolved aim targets
        public Entity LogicalTarget { get; set; }
        public Entity BestClusterTarget { get; init; }
        public Entity NearestCorpse { get; init; }
        public Entity NearestShocked { get; init; }
        public Entity NearestCullable { get; init; }

        // Raw entity snapshots for spatial queries in RuleState
        public IReadOnlyList<Entity> NearbyAlive { get; init; }
        public IReadOnlyList<Entity> NearbyDead { get; init; }

        // Server ground effects (degen puddles) near the player, for RuleState.NearbyGroundEffect
        public IReadOnlyList<Entity> GroundEffects { get; init; }

        // Every non-monster entity near the player (tornadoes, orbs, walls, doodads), for the
        // path-matching queries RuleState.NearbyObjectCount / ObjectCountNearTarget.
        // GroundEffects is the pre-filtered subset of this list.
        public IReadOnlyList<Entity> NearbyObjects { get; init; }

        // Path of each entity in NearbyObjects, same index. Cached by the builder because
        // Entity.Path never changes and a substring scan per entity per tick is not free.
        public IReadOnlyList<string> NearbyObjectPaths { get; init; }
        // Terrain line-of-sight query from the player, for RuleState.TargetVisible.
        public System.Func<Entity, bool> SightCheck { get; init; }
        // Per-target cast history — shared across ticks via CombatContextBuilder
        public CastTracker CastTracker { get; init; }

        // Built-in target modes resolved by enum
        public Entity ResolveTarget(TargetMode mode) => mode switch
        {
            TargetMode.BestCluster    => BestClusterTarget ?? LogicalTarget,
            TargetMode.NearestCorpse  => NearestCorpse     ?? LogicalTarget,
            TargetMode.NearestShocked => NearestShocked    ?? LogicalTarget,
            TargetMode.NearestCullable => NearestCullable  ?? LogicalTarget,
            TargetMode.ContagionNeedsDrain => PickComboTarget(drain: true,  contagion: false, needClearShot: false),
            TargetMode.DrainNeedsContagion => PickComboTarget(drain: false, contagion: true,  needClearShot: true),
            TargetMode.FreshClearShot      => PickComboTarget(drain: false, contagion: false, needClearShot: true),
            TargetMode.NearestPrimed       => PickMarkedTarget(StunIndicator.IsPrimed, PrimedTargetMaxRange),
            TargetMode.NearestCullMarked   => PickMarkedTarget(StunIndicator.IsMarkedForCull),
            TargetMode.NearestMarkDebuff   => PickMarkedTarget(e => EntityHasBuff(e, "freezing_mark") || EntityHasBuff(e, "voltaic_mark"), MarkDebuffMaxRange),
            TargetMode.FrozenNearElite       => PickFrozenNearElite(),
            TargetMode.BetweenFrozenAndElite => PickFrozenNearElite(),
            TargetMode.DashTarget            => PickDashTarget(),
            TargetMode.HighestDecay          => PickHighestDecay(),
            TargetMode.BestDecayHits         => PickHighestDecay(),
            TargetMode.EliteDecay            => PickHighestDecay(eliteOnly: true),
            TargetMode.RareDecay             => PickHighestDecay(rarity: MonsterRarity.Rare),
            TargetMode.UniqueDecay           => PickHighestDecay(rarity: MonsterRarity.Unique),
            TargetMode.Self                  => Player,
            _                         => LogicalTarget,
        };

        // ---- Dash target: nearest monster that is not close ----

        private const float DashMinRange = 25f;

        // Nearest live hostile monster at least DashMinRange from the player, or null. The rule's
        // own TargetDistance limit caps how far it may be.
        public Entity PickDashTarget()
        {
            if (NearbyAlive == null || Player == null) return null;
            var origin = Player.GridPos;
            const float minSq = DashMinRange * DashMinRange;
            Entity best = null;
            float bestSq = float.MaxValue;
            foreach (var e in NearbyAlive)
            {
                if (e == null || !IsHostileMonster(e)) continue;
                float dSq = Vector2.DistanceSquared(origin, e.GridPos);
                if (dSq < minSq || dSq >= bestSq) continue;
                best = e;
                bestSq = dSq;
            }
            return best;
        }

        // ---- Decay: monster carrying the most decay ----

        // Decay on a monster lives in its stats (CurrentDecay). The decay_tracker buff only marks
        // that decay is present and carries no amount.
        public static int GetDecay(Entity e)
        {
            if (e == null) return 0;
            try { return e.Stats != null && e.Stats.TryGetValue(GameStat.CurrentDecay, out var v) ? v : 0; }
            catch { return 0; }
        }

        // Live hostile monsters carrying any decay (aim candidates for BestDecayHits).
        public List<Entity> DecayedMonsters()
        {
            var list = new List<Entity>();
            if (NearbyAlive == null) return list;
            foreach (var e in NearbyAlive)
                if (e != null && IsHostileMonster(e) && GetDecay(e) > 0) list.Add(e);
            return list;
        }

        // Live hostile monster with the highest CurrentDecay, or null when none has any.
        // eliteOnly keeps Rare + Unique; rarity keeps exactly that rarity.
        // Only monsters within the decay skill's cast range (DecayModel.CastRange) are picked.
        public Entity PickHighestDecay(bool eliteOnly = false, MonsterRarity? rarity = null)
        {
            if (NearbyAlive == null) return null;
            Entity best = null;
            int bestDecay = 0;
            float rangeSq = DecayModel.CastRange * DecayModel.CastRange;
            var origin = Player?.GridPos;
            foreach (var e in NearbyAlive)
            {
                if (e == null || !IsHostileMonster(e)) continue;
                if (eliteOnly && e.Rarity != MonsterRarity.Rare && e.Rarity != MonsterRarity.Unique) continue;
                if (rarity.HasValue && e.Rarity != rarity.Value) continue;
                if (origin.HasValue && Vector2.DistanceSquared(origin.Value, e.GridPos) > rangeSq) continue;
                int d = GetDecay(e);
                if (d <= bestDecay) continue;
                best = e;
                bestDecay = d;
            }
            return best;
        }

        // ---- Frozen monster next to a Rare/Unique ----

        // Furthest the elite may be from the frozen monster: a wall halfway between them has to
        // stay within reach of the Snap on the frozen one.
        private const float FrozenEliteLink = 30f;
        // Snap's reach from the player.
        private const float FrozenTargetMaxRange = 40f;

        // The frozen White/Magic monster closest to a Rare/Unique, or null.
        public Entity PickFrozenNearElite()
        {
            if (NearbyAlive == null || Player == null) return null;
            var origin = Player.GridPos;
            Entity best = null;
            float bestSq = FrozenEliteLink * FrozenEliteLink;
            foreach (var e in NearbyAlive)
            {
                if (e == null || !IsHostileMonster(e) || IsElite(e)) continue;
                if (Vector2.DistanceSquared(origin, e.GridPos) > FrozenTargetMaxRange * FrozenTargetMaxRange) continue;
                var elite = NearestElite(e);
                if (elite == null) continue;
                float dSq = Vector2.DistanceSquared(e.GridPos, elite.GridPos);
                if (dSq > bestSq || !EntityHasBuff(e, "frozen")) continue;
                best = e;
                bestSq = dSq;
            }
            return best;
        }

        public Entity NearestElite(Entity from) => NearbyAlive?
            .Where(e => e != null && e.Address != from.Address && IsHostileMonster(e) && IsElite(e))
            .OrderBy(e => Vector2.DistanceSquared(from.GridPos, e.GridPos))
            .FirstOrDefault();

        private static bool IsElite(Entity e) =>
            e.Rarity == MonsterRarity.Rare || e.Rarity == MonsterRarity.Unique;

        // ---- Primed-for-stun targeting ----

        // Candidates beyond this distance from the player are ignored, so a rule never aims at a
        // primed monster on the far side of the screen that the skill cannot reach.
        private const float PrimedMaxRange = 80f;
        // Wing Blast's reach: its CircleAhead shape (25 ahead, radius 20) ends about 45 units out.
        private const float PrimedTargetMaxRange = 45f;
        // Cross Slash is a melee skill, so a marked monster further away than this is not worth walking to.
        private const float MarkDebuffMaxRange = 40f;

        // The monster the agent is already fighting if it is primed, otherwise the nearest primed
        // hostile monster. Null when none is primed (the evaluator then skips the rule).
        private Entity PickMarkedTarget(System.Func<Entity, bool> hasMark, float maxRange = PrimedMaxRange)
        {
            if (NearbyAlive == null || Player == null) return null;

            var origin = Player.GridPos;
            float maxSq = maxRange * maxRange;

            // The range cap applies to the current target too. It used to be returned as-is, so a
            // marked boss 60-85 units away was still picked and the rule's reach was ignored.
            if (LogicalTarget != null && IsHostileMonster(LogicalTarget) && hasMark(LogicalTarget))
            {
                try
                {
                    if (Vector2.DistanceSquared(origin, LogicalTarget.GridPos) <= maxSq)
                        return LogicalTarget;
                }
                catch { /* fall through to the scan */ }
            }

            Entity best = null;
            float bestSq = float.MaxValue;
            foreach (var e in NearbyAlive)
            {
                if (e == null || !IsHostileMonster(e)) continue;
                float dSq;
                try { dSq = Vector2.DistanceSquared(origin, e.GridPos); }
                catch { continue; }
                if (dSq > maxSq || dSq >= bestSq) continue;
                if (!hasMark(e)) continue;
                best = e;
                bestSq = dSq;
            }
            return best;
        }

        // ---- Contagion / Essence Drain combo targeting ----

        private const string DrainBuff = "siphon_damage";
        private const string ContagionBuff = "contagion";
        private const float ProjectileCorridor = 3.0f;   // grid units either side of the shot line
        private const float SpreadRadius = 30f;
        // Candidates beyond this distance from the player are ignored. Without it the "clean
        // monster" modes picked the pack-densest monster anywhere on screen, 100+ units away,
        // and the skills were cast at something they could never reach.
        // Menu setting (Combat > Combo Range), shared by all profiles. Was a constant 35, then 55;
        // a recording showed 100% of Contagion/ED presses at 30-40 units starting. 55 is the fallback.
        private static float ComboMaxRange => CombatAgent.Instance?.Settings?.Combat?.ComboRange?.Value ?? 55f;

        public static bool EntityHasBuff(Entity e, string name)
        {
            try { return e.TryGetComponent<Buffs>(out var b) && b.BuffsList != null && b.BuffsList.Any(x => x.Name == name); }
            catch { return false; }
        }

        // True when no other hostile monster stands in the straight corridor from the player to
        // the target, i.e. a projectile aimed at it will not be eaten by something in front.
        public bool HasClearShot(Entity target)
        {
            if (Player == null || target == null || NearbyAlive == null) return false;
            var origin = Player.GridPos;
            var to = target.GridPos - origin;
            float len = to.Length();
            if (len < 1f) return true;
            var dir = to / len;
            foreach (var e in NearbyAlive)
            {
                if (e == null || e.Address == target.Address || !IsHostileMonster(e)) continue;
                var v = e.GridPos - origin;
                float along = Vector2.Dot(v, dir);
                if (along <= 0f || along >= len) continue;
                float across = System.MathF.Abs(v.X * dir.Y - v.Y * dir.X);
                if (across < ProjectileCorridor) return false;
            }
            return true;
        }

        private static bool IsHostileMonster(Entity e)
        {
            try { return MonsterFilter.IsCountable(e); }
            catch { return false; }
        }

        // Candidate with exactly the requested drain/contagion state. Among them, one with a
        // clear shot where required; ties go to the one with the most neighbours (Contagion
        // spreads best from the middle of a pack), then the nearest to the player.
        private Entity PickComboTarget(bool drain, bool contagion, bool needClearShot)
        {
            if (NearbyAlive == null || Player == null) return null;
            var origin = Player.GridPos;
            var cands = NearbyAlive
                .Where(e => e != null && IsHostileMonster(e) &&
                            Vector2.DistanceSquared(origin, e.GridPos) <= ComboMaxRange * ComboMaxRange &&
                            EntityHasBuff(e, DrainBuff) == drain &&
                            EntityHasBuff(e, ContagionBuff) == contagion &&
                            (!needClearShot || HasClearShot(e)))
                .ToList();
            // Fighting a rare/unique: a clean monster is only ever worth starting the combo on if it
            // IS that monster. Otherwise the combo fallback wandered off to clean adds at the edge
            // of range and delayed the damage skills below it while the boss stood untouched.
            bool bossFight = LogicalTarget != null &&
                             (LogicalTarget.Rarity == MonsterRarity.Rare || LogicalTarget.Rarity == MonsterRarity.Unique);
            if (!drain && !contagion && bossFight)
                cands = cands.Where(e => e.Address == LogicalTarget.Address).ToList();
            if (cands.Count == 0) return null;
            long logicalAddr = LogicalTarget?.Address ?? 0;

            // Sticky: whichever monster this mode picked last, keep it while it still qualifies.
            // The neighbour-count and distance orderings flip as monsters move, which made the
            // cursor chase a different monster every few ticks for the same skill.
            int modeKey = (drain ? 1 : 0) | (contagion ? 2 : 0);
            long now = System.Environment.TickCount64;
            long stickyAddr = _comboStick.TryGetValue(modeKey, out var st) && now - st.time < ComboStickMs ? st.addr : 0;

            var chosen = cands
                .OrderByDescending(e => e.Address == logicalAddr)   // stay on the monster the agent is already fighting
                .ThenByDescending(e => e.Address == stickyAddr)     // then on the one this mode picked last
                .ThenByDescending(e => NearbyAlive.Count(o => o != null && o.Address != e.Address &&
                                         IsHostileMonster(o) &&
                                         Vector2.DistanceSquared(o.GridPos, e.GridPos) <= SpreadRadius * SpreadRadius))
                .ThenBy(e => Vector2.DistanceSquared(origin, e.GridPos))
                .First();
            _comboStick[modeKey] = (chosen.Address, now);
            return chosen;
        }

        // Last monster each combo mode picked, shared across ticks (the context itself is rebuilt
        // every tick). Entries are only ever used if they still qualify, so a stale address is inert.
        private static readonly System.Collections.Generic.Dictionary<int, (long addr, long time)> _comboStick = new();
        private const long ComboStickMs = 3000;

        // Custom target mode: filter NearbyAlive with the mode's expression, then select by method
        public Entity ResolveCustomTarget(TargetModeDef modeDef)
        {
            if (NearbyAlive == null || NearbyAlive.Count == 0) return LogicalTarget;

            var candidates = NearbyAlive
                .Where(e => modeDef.TryFilter(new EntityFilterState(e), out bool pass) && pass)
                .ToList();

            if (candidates.Count == 0) return LogicalTarget;

            var playerPos = Player?.GridPos ?? Vector2.Zero;

            return modeDef.SelectionMethod.Value switch
            {
                "LowestHP"  => candidates.MinBy(e => e.TryGetComponent<Life>(out var lLow)  ? lLow.HPPercentage  : 1f),
                "HighestHP" => candidates.MaxBy(e => e.TryGetComponent<Life>(out var lHigh) ? lHigh.HPPercentage : 0f),
                "Cluster"   => BestClusterTarget != null && candidates.Contains(BestClusterTarget)
                               ? BestClusterTarget
                               : candidates.MinBy(e => Vector2.Distance(playerPos, e.GridPos)),
                _           => candidates.MinBy(e => Vector2.Distance(playerPos, e.GridPos)),
            };
        }
    }
}
