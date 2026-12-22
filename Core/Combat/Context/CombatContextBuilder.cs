using ExileCore2;
using ExileCore2.PoEMemory.Components;
using ExileCore2.PoEMemory.MemoryObjects;
using ExileCore2.Shared.Enums;
using CombatAgent.Core.Combat.Skills;
using CombatAgent.Features.Targeting;
using CombatAgent.Features.Targeting.EntityInformation;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

namespace CombatAgent.Core.Combat.Context
{
    public class CombatContextBuilder
    {
        private readonly GameController _gc;
        private readonly TargetSelector _targetSelector;
        private readonly CastTracker _castTracker = new();

        // Target-relative rule queries (RuleState.MonstersNearTarget and friends) measure from
        // the target, not the player, so a monster can sit up to MaxTargetRange + query radius
        // away from us and still count. 120 silently under-counted those; 200 covers the widest
        // radius any shipped profile uses. The loop below walks every entity regardless, so this
        // only grows the result lists.
        private const float SCAN_RANGE = 200f;
        private const string GROUND_EFFECT_PATH =
            "Metadata/Effects/Spells/ground_effects/VisibleServerGroundEffect";

        public CombatContextBuilder(GameController gc, TargetSelector targetSelector)
        {
            _gc = gc;
            _targetSelector = targetSelector;
        }

        // Entity.Path never changes for a given entity, so the read only has to run once per
        // entity instead of once per entity per tick. The path string itself is cached (not
        // just the ground-effect verdict) because the rule tags match arbitrary substrings.
        private readonly Dictionary<Entity, string> _pathCache = new();

        public void ClearCastHistory()
        {
            _castTracker.Clear();
            _pathCache.Clear();
            StunIndicator.Clear();
            MonsterFilter.Clear();
        }

        private string GetPath(Entity e)
        {
            if (_pathCache.TryGetValue(e, out var cached)) return cached;

            string path;
            try { path = e.Path ?? ""; }
            catch { path = ""; }

            _pathCache[e] = path;
            return path;
        }

        public CombatContext Build(IReadOnlyCollection<ActiveSkill> skills)
        {
            var player = _gc?.Player;
            if (player == null) return null;

            var playerPos = player.GridPos;
            var (powerCharges, buffs, hp, es) = GetPlayerState(player);

            var nearbyAlive = new List<Entity>();
            var nearbyDead = new List<Entity>();
            var groundEffects = new List<Entity>();
            var nearbyObjects = new List<Entity>();
            var nearbyObjectPaths = new List<string>();
            float rangeSq = SCAN_RANGE * SCAN_RANGE;

            foreach (var e in _gc.Entities)
            {
                try
                {
                    if (e == null || !e.IsValid) continue;
                    if (Vector2.DistanceSquared(playerPos, e.GridPos) > rangeSq) continue;

                    if (e.Type != EntityType.Monster)
                    {
                        var path = GetPath(e);
                        nearbyObjects.Add(e);
                        nearbyObjectPaths.Add(path);
                        if (path.Contains(GROUND_EFFECT_PATH)) groundEffects.Add(e);
                        continue;
                    }

                    // Friendly monsters (totems such as Metadata/Monsters/Totems/ShockwaveTotem) are
                    // also listed as objects, so NearbyObjectCount / ObjectCountNearTarget see them.
                    if (e.IsAlive && !e.IsHostile)
                    {
                        nearbyObjects.Add(e);
                        nearbyObjectPaths.Add(GetPath(e));
                    }

                    if (e.IsAlive) { if (MonsterFilter.IsCountable(e)) nearbyAlive.Add(e); }
                    else if (e.IsDead) nearbyDead.Add(e);
                }
                catch { }
            }

            _castTracker.Cleanup(nearbyAlive);

            return new CombatContext
            {
                Player = player,
                PowerCharges = powerCharges,
                HPPercent = hp,
                ESPercent = es,
                PlayerBuffs = buffs,
                Skills = skills,
                // LogicalTarget is set after TargetSelector.Update() runs
                BestClusterTarget = _targetSelector.GetBestClusterTarget(),
                NearestCorpse = FindNearest(nearbyDead, playerPos, _ => true),
                NearestShocked = FindNearest(nearbyAlive, playerPos, IsShocked),
                NearestCullable = FindNearest(nearbyAlive, playerPos, IsCullable),
                NearbyAlive = nearbyAlive,
                NearbyDead = nearbyDead,
                GroundEffects = groundEffects,
                NearbyObjects = nearbyObjects,
                NearbyObjectPaths = nearbyObjectPaths,
                SightCheck = _targetSelector.HasLineOfSightTo,
                CastTracker = _castTracker,
            };
        }

        // ---- private helpers ----

        private static (int powerCharges, List<string> buffs, float hp, float es) GetPlayerState(Entity player)
        {
            var buffNames = new List<string>();
            int powerCharges = 0;
            float hp = 1f, es = 0f;

            try
            {
                if (player.TryGetComponent<Buffs>(out var buffs) && buffs.BuffsList != null)
                {
                    foreach (var b in buffs.BuffsList)
                    {
                        if (b?.Name == null) continue;
                        buffNames.Add(b.Name);
                        if (b.Name == "power_charge")
                            powerCharges = b.BuffCharges;
                    }
                }

                if (player.TryGetComponent<Life>(out var life))
                {
                    if (life.MaxHP > 0) hp = (float)life.CurHP / life.MaxHP;
                    if (life.MaxES > 0) es = (float)life.CurES / life.MaxES;
                }
            }
            catch { }

            return (powerCharges, buffNames, hp, es);
        }

        private static Entity FindNearest(List<Entity> entities, Vector2 playerPos, Func<Entity, bool> filter)
        {
            Entity nearest = null;
            float nearestDistSq = float.MaxValue;

            foreach (var e in entities)
            {
                try
                {
                    if (!filter(e)) continue;
                    float dSq = Vector2.DistanceSquared(playerPos, e.GridPos);
                    if (dSq < nearestDistSq)
                    {
                        nearestDistSq = dSq;
                        nearest = e;
                    }
                }
                catch { }
            }

            return nearest;
        }

        private static bool IsShocked(Entity e)
        {
            try
            {
                if (!e.TryGetComponent<Buffs>(out var buffs) || buffs.BuffsList == null) return false;
                return buffs.BuffsList.Any(b => b?.Name == "shocked");
            }
            catch { return false; }
        }

        private static bool IsCullable(Entity e)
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
