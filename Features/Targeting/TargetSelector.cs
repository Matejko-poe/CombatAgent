using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using ExileCore2;
using ExileCore2.PoEMemory.MemoryObjects;
using CombatAgent.Core.Events;
using CombatAgent.Core.Events.Events;
using CombatAgent.Features.Targeting.EntityInformation;
using CombatAgent.Features.Targeting.Priority;
using CombatAgent.Features.Targeting.Density;
using CombatAgent.Utils;
using CombatAgent.Settings;

namespace CombatAgent.Features.Targeting
{
    public class TargetSelector
    {
        private readonly GameController _gameController;
        private readonly EntityScanner _entityScanner;
        private readonly PriorityCalculator _priorityCalculator;
        private readonly DensityAnalyzer _densityAnalyzer;
        private readonly LineOfSight _lineOfSight;

        private Entity _currentTarget;
        private DateTime _lastSelectionTime;
        private float _targetSwitchCooldown;
        private float _minWeightDifferenceForSwitch;
        private float _maxTargetDistance = 100f;
        private bool _prioritizeCurrentTarget = true;
        private bool _enableClustering = true;

        private float _baseClusterBonus = 0.1f;
        private float _maxClusterBonus = 2.0f;

        // Reused across ticks so the candidate list is not reallocated every Update().
        private readonly List<Entity> _candidates = new();

        // Optional per-entity weight bonus injected by the rule-based routine.
        // Set before Update() and cleared immediately after.
        private Func<Entity, float> _ruleWeightBonusFunc;

        public TargetSelector(
            GameController gameController,
            EntityScanner entityScanner,
            PriorityCalculator priorityCalculator,
            LineOfSight lineOfSight)
        {
            _gameController = gameController;
            _entityScanner = entityScanner;
            _priorityCalculator = priorityCalculator;
            _densityAnalyzer = new DensityAnalyzer(gameController, lineOfSight, entityScanner);
            _lineOfSight = lineOfSight;
        }

        // Called at the top of every Update(). It is only field assignments, and running it
        // once per tick is what makes the settings panel actually take effect - it used to
        // run only in the routine constructor, so every targeting slider was frozen at
        // whatever it was when the strategy was selected.
        public void Configure()
        {
            var targeting = CombatAgent.Instance.Settings.Targeting;

            // Two distinct knobs. These were both fed from TargetSwitchThreshold, so
            // raising stickiness also silently throttled re-selection.
            _minWeightDifferenceForSwitch = targeting.TargetSwitchThreshold;
            _targetSwitchCooldown = targeting.TargetSwitchCooldown;
            _prioritizeCurrentTarget = targeting.PrioritizeCurrentTarget;
            _maxTargetDistance = targeting.MaxTargetRange;

            var densitySettings = CombatAgent.Instance.Settings.Targeting.Density;
            _baseClusterBonus = densitySettings.BaseClusterBonus;
            _maxClusterBonus = densitySettings.MaxClusterBonus;

            _entityScanner.SetScanRange(CombatAgent.Instance.Settings.Targeting.ScanRadius);
            _densityAnalyzer.Configure(
                densitySettings.ClusterRadius,
                densitySettings.MinClusterSize,
                CombatAgent.Instance.Settings.Targeting.LineOfSight.RequireLineOfSight
            );

            _enableClustering = densitySettings.EnableClustering;

            var priorities = targeting.Priorities;
            _priorityCalculator.Configure(
                distanceWeight: priorities.DistanceWeight,
                healthWeight: priorities.Health.HealthWeight,
                rarityWeight: priorities.Rarity.ConsiderRarity ? 1.0f : 0f,
                maxTargetDistance: targeting.MaxTargetRange,
                preferHigherHealth: priorities.Health.PreferHigherHealth,
                enablePriorities: priorities.EnablePriorities,
                considerHealth: priorities.Health.ConsiderHealth,
                normalRarityWeight: priorities.Rarity.NormalWeight,
                magicRarityWeight: priorities.Rarity.MagicWeight,
                rareRarityWeight: priorities.Rarity.RareWeight,
                uniqueRarityWeight: priorities.Rarity.UniqueWeight
            );
        }

        public void Update()
        {
            if (_gameController?.Player == null) return;

            try
            {
                // Pick up settings changes every tick.
                Configure();

                var playerPos = _gameController.Player.GridPos;
                _entityScanner.Scan();

                // One list, filled once, shared by all three consumers. Previously this
                // was materialised three times per tick.
                _entityScanner.GetEntitiesInRange(_maxTargetDistance, _candidates);

                _priorityCalculator.UpdatePriorities(_candidates);
                _densityAnalyzer.Update(_candidates);

                UpdateTargetSelection(playerPos);
            }
            catch (Exception ex)
            {
                DebugWindow.LogError($"[TargetSelector] Error during update: {ex.Message}");
            }
        }

        private void UpdateTargetSelection(Vector2 playerPos)
        {
            var currentTime = DateTime.UtcNow;
            var timeSinceLastSelection = (currentTime - _lastSelectionTime).TotalSeconds;

            if (_currentTarget != null)
            {
                if (!IsTargetValid(_currentTarget))
                {
                    HandleTargetLost();
                    _currentTarget = null;
                }
                else
                {
                    var distance = Vector2.Distance(playerPos, _currentTarget.GridPos);
                    if (distance > _maxTargetDistance)
                    {
                        EventBus.Instance.Publish(new TargetOutOfRangeEvent(
                            _currentTarget,
                            distance,
                            _maxTargetDistance));
                        _currentTarget = null;
                    }
                }
            }

            if (_currentTarget == null || timeSinceLastSelection >= _targetSwitchCooldown)
            {
                SelectNewTarget(playerPos);
            }
        }

        private void SelectNewTarget(Vector2 playerPos)
        {
            // Stamp every attempt, not just the ones that switch. Updating this only on a
            // successful switch meant the cooldown never actually throttled anything once
            // a target was held.
            _lastSelectionTime = DateTime.UtcNow;

            if (_candidates.Count == 0)
            {
                if (_currentTarget != null)
                {
                    HandleTargetLost();
                }
                return;
            }

            var bestTarget = FindBestTarget(_candidates, out var bestWeight);
            if (bestTarget == null) return;

            if (!ShouldSwitchTarget(bestTarget, bestWeight)) return;

            var oldTarget = _currentTarget;
            _currentTarget = bestTarget;

            EventBus.Instance.Publish(new TargetAcquiredEvent(
                bestTarget,
                Vector2.Distance(playerPos, bestTarget.GridPos),
                bestTarget.GridPos,
                bestWeight));

            if (oldTarget != null)
            {
                EventBus.Instance.Publish(new TargetLostEvent(
                    oldTarget,
                    "Switched to higher priority target",
                    oldTarget.GridPos));
            }
        }

        private Entity FindBestTarget(List<Entity> entities, out float bestWeight)
        {
            Entity bestTarget = null;
            bestWeight = float.NegativeInfinity;

            foreach (var entity in entities)
            {
                if (!IsTargetValid(entity)) continue;

                var weight = CalculateFinalWeight(entity);

                // NegativeInfinity means "no weight known for this entity" - skip it
                // rather than letting it compete. Previously the sentinel was MinValue and
                // bestWeight also started at MinValue, so a field of unweighted entities
                // never satisfied `weight > bestWeight` and no target was returned at all.
                if (float.IsNegativeInfinity(weight)) continue;

                if (bestTarget == null || weight > bestWeight)
                {
                    bestWeight = weight;
                    bestTarget = entity;
                }
            }

            return bestTarget;
        }

        private float CalculateFinalWeight(Entity entity)
        {
            var baseWeight = _priorityCalculator.GetEntityWeight(entity);
            if (!baseWeight.HasValue) return float.NegativeInfinity;   // "no weight known"

            var finalWeight = baseWeight.Value;

            if (_ruleWeightBonusFunc != null)
            {
                try { finalWeight += _ruleWeightBonusFunc(entity); }
                catch { }
            }

            if (_enableClustering)
            {
                var density = _densityAnalyzer.GetDensityAtPosition(entity.GridPos);
                var densitySettings = CombatAgent.Instance.Settings.Targeting.Density;

                if (density != null)
                {
                    var densityBonus = CalculateDensityBonus(density);
                    finalWeight *= (1 + densityBonus);

                    if (densitySettings.EnableCoreBonus)
                    {
                        var distanceFromCenter = Vector2.Distance(density.Center, entity.GridPos);
                        if (distanceFromCenter <= density.Radius * densitySettings.CoreRadiusPercent)
                        {
                            finalWeight *= densitySettings.CoreBonusMultiplier;
                        }
                    }
                }
                else if (densitySettings.EnableIsolationPenalty &&
                         !_densityAnalyzer.IsEntityInAnyCluster(entity))
                {
                    finalWeight *= densitySettings.IsolationPenaltyMultiplier;
                }
            }

            return finalWeight;
        }

        private float CalculateDensityBonus(DensityInfo density)
        {
            if (density == null || density.Entities.Count < 3) return 0f;

            var normalizedScore = Math.Min(density.DensityScore, 1.0f);
            var bonus = _baseClusterBonus + (normalizedScore * (_maxClusterBonus - _baseClusterBonus));

            return Math.Min(bonus, _maxClusterBonus);
        }

        private bool ShouldSwitchTarget(Entity newTarget, float newWeight)
        {
            if (_currentTarget == null) return true;
            if (_currentTarget == newTarget) return false;

            // PrioritizeCurrentTarget off = always take the highest weight.
            if (!_prioritizeCurrentTarget) return true;

            // newWeight is reused from FindBestTarget rather than recomputed.
            var currentWeight = CalculateFinalWeight(_currentTarget);
            if (float.IsNegativeInfinity(currentWeight)) return true;

            return newWeight > currentWeight + _minWeightDifferenceForSwitch;
        }

        private void HandleTargetLost()
        {
            if (_currentTarget == null) return;

            EventBus.Instance.Publish(new TargetLostEvent(
                _currentTarget,
                "Target no longer valid",
                _currentTarget.GridPos));

            _currentTarget = null;
        }

        private bool IsTargetValid(Entity entity)
        {
            if (entity == null) return false;
            if (!entity.IsValid) return false;
            if (!entity.IsAlive) return false;
            if (entity.IsDead) return false;
            if (!entity.IsTargetable) return false;
            if (entity.IsHidden) return false;
            // A held target that turns immune (boss phase) is dropped like a dead one.
            if (MonsterFilter.CannotBeDamaged(entity)) return false;

            try
            {
                // EntityScanner already raycast this entity during Scan(). Reuse that
                // result instead of walking the grid a second time; only fall back to a
                // direct check for an entity it is not tracking (e.g. a held target that
                // dropped out of scan range this tick).
                var cached = _entityScanner.GetEntityLineOfSight(entity);
                if (cached.HasValue) return cached.Value;

                return _lineOfSight.HasLineOfSight(_gameController.Player.GridPos, entity.GridPos);
            }
            catch
            {
                return false;
            }
        }

        // Fresh terrain ray from the player to the entity, for rule conditions (TargetVisible).
        // False when the terrain grid is not readable yet, like every other caller.
        public bool HasLineOfSightTo(Entity entity)
        {
            try
            {
                if (entity == null || _gameController?.Player == null) return false;
                return _lineOfSight.HasLineOfSight(_gameController.Player.GridPos, entity.GridPos);
            }
            catch { return false; }
        }

        public Entity GetCurrentTarget()
        {
            return _currentTarget;
        }

        // Set by RuleBasedRoutine before Update() to add skill-rule weight bonuses.
        // Pass null to remove the bonus.
        public void SetRuleWeightBonus(Func<Entity, float> bonusFunc)
        {
            _ruleWeightBonusFunc = bonusFunc;
        }

        // Returns the entity nearest to the centre of the densest cluster.
        // Used by CombatContextBuilder to populate CombatContext.BestClusterTarget.
        public Entity GetBestClusterTarget()
        {
            var best = _densityAnalyzer.GetHighestDensity();
            if (best?.Entities == null) return null;

            Entity nearest = null;
            float nearestDistSq = float.MaxValue;

            foreach (var e in best.Entities)
            {
                if (e?.IsValid != true || !e.IsAlive || !e.IsTargetable) continue;
                float dSq = Vector2.DistanceSquared(e.GridPos, best.Center);
                if (dSq < nearestDistSq) { nearestDistSq = dSq; nearest = e; }
            }

            return nearest;
        }

        public void Clear()
        {
            var oldTarget = _currentTarget;
            _currentTarget = null;
            _lastSelectionTime = DateTime.MinValue;

            if (oldTarget != null)
            {
                EventBus.Instance.Publish(new TargetLostEvent(
                    oldTarget,
                    "Target selector cleared",
                    oldTarget.GridPos));
            }

            _candidates.Clear();
            _entityScanner.Clear();
            _priorityCalculator.Clear();
            _densityAnalyzer.Clear();

            // Debug state only - this no longer discards the terrain grid.
            _lineOfSight.Clear();
        }
    }
}