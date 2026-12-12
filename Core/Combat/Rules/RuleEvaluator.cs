using ExileCore2.PoEMemory.MemoryObjects;
using ExileCore2.Shared.Enums;
using CombatAgent.Core.Combat.Context;
using CombatAgent.Core.Combat.Skills;
using System.Collections.Generic;
using System.Linq;

namespace CombatAgent.Core.Combat.Rules
{
    public class RuleEvaluator
    {
        // Set by the routine before each Evaluate(). A channeled skill is held down across ticks,
        // and while it channels the game can report it as not usable (it is busy). Without this
        // its own rule would drop mid-channel and a lower-priority skill would release the key.
        // HeldSkillActive is true only while the player is really mid-ability, so a held skill
        // that cannot actually fire (no mana, cooldown) is not latched on.
        public string HeldSkill { get; set; }
        public bool HeldSkillActive { get; set; }

        // When non-null, every rule that is passed over before the winner is noted here with the
        // reason. Set by the combat recorder only; null in normal play so nothing is allocated.
        public System.Collections.Generic.List<string> Trace { get; set; }
        private void Note(SkillRule r, string why)
        {
            if (Trace != null && Trace.Count < 40) Trace.Add($"{r.Priority.Value} {r.SkillName.Value}: {why}");
        }

        public (SkillRule rule, Entity aimTarget, string skillName)? Evaluate(
            CombatContext context,
            IReadOnlyList<SkillRule> rules,
            IReadOnlyCollection<ActiveSkill> skills,
            IReadOnlyList<TargetModeDef> customModes = null)
        {
            if (context?.LogicalTarget == null || rules == null || rules.Count == 0)
                return null;

            var targetRarity = context.LogicalTarget.Rarity;
            bool targetIsElite = targetRarity == MonsterRarity.Rare || targetRarity == MonsterRarity.Unique;

            var ruleState = new RuleState(context);
            _player = context.Player;

            // An elite surrounded by a pack is handled by the pack (Normal) rules.
            if (targetIsElite && ruleState.TargetInPack)
            {
                targetIsElite = false;
                if (Trace != null) Trace.Add("elite target in pack: AppliesTo judged Normal");
            }

            // `rules` is expected pre-sorted by descending priority - see
            // RuleBasedRoutine.RebuildActiveRules(). Sorting here allocated an ordered
            // enumerable on every tick.
            foreach (var rule in rules)
            {
                if (!rule.Enabled.Value) continue;

                var appliesTo = rule.GetAppliesTo();
                if (appliesTo == AppliesTo.Elite  && !targetIsElite) continue;
                if (appliesTo == AppliesTo.Normal &&  targetIsElite) continue;

                var shape = rule.GetShape();
                bool objectMode = shape != SkillShape.None && !string.IsNullOrWhiteSpace(rule.AimObjectPath.Value);

                // Which skill this rule would press. Normal rules name exactly one. Object rules
                // (detonating a crystal) may list several or leave it blank, because the crystal
                // can be hit by whatever is ready - the first usable one is chosen.
                string chosenSkill;
                if (objectMode)
                {
                    chosenSkill = PickObjectSkill(rule, rules, skills);
                    if (chosenSkill == null) continue;
                }
                else
                {
                    chosenSkill = rule.SkillName.Value;
                    if (!IsUsable(skills, chosenSkill))
                    {
                        if (skills.Any(k => k.Name == chosenSkill)) Note(rule, "skill not usable (cooldown/mana/charges)");
                        continue;
                    }
                }

                // Shape: find the aim point that covers the most monsters before the condition runs,
                // so the condition can read ShapeHits and MinHits can gate the rule.
                Entity shapedAim = null;
                ruleState.ShapeHits = 0;
                ruleState.ShapeScore = 0f;
                if (shape != SkillShape.None)
                {
                    var spec = rule.GetShapeSpec();
                    var origin = context.Player?.GridPos ?? System.Numerics.Vector2.Zero;
                    Entity aim; int hits; float score;
                    if (objectMode)
                    {
                        // Aim at a matching object (e.g. a crystal) and count hostile monsters
                        // inside the shape around it. No such object nearby: nothing to do.
                        var candidates = ShapeGeometry.MatchObjects(
                            context.NearbyObjects, context.NearbyObjectPaths, rule.AimObjectPath.Value);
                        if (candidates.Count == 0) continue;
                        (aim, hits, score) = ShapeGeometry.FindBestAim(
                            spec, origin, ShapeGeometry.HostileMonsters(context.NearbyAlive), null, candidates);
                        if (aim == null) continue;
                    }
                    else
                    {
                        (aim, hits, score) = ShapeGeometry.FindBestAim(
                            spec, origin, context.NearbyAlive, context.LogicalTarget);
                    }
                    shapedAim = aim;
                    ruleState.ShapeHits = hits;
                    ruleState.ShapeScore = score;

                    if (hits < rule.MinHits.Value) { Note(rule, $"shape hits {hits} < {rule.MinHits.Value}"); continue; }
                }

                // Debuff-aware modes pick their monster first and the Condition is then evaluated
                // against that monster. No match skips the rule instead of using the logical target.
                Entity presetAim = null;
                ruleState.SetTargetOverride(null);
                if (System.Enum.TryParse<TargetMode>(rule.TargetMode.Value, out var tm) && IsStrictMode(tm))
                {
                    presetAim = context.ResolveTarget(tm);
                    if (presetAim == null) { Note(rule, "no monster matches target mode"); continue; }
                    ruleState.SetTargetOverride(presetAim);
                }

                if (!rule.TryEvaluate(ruleState, out bool condMet) || !condMet) { ruleState.SetTargetOverride(null); Note(rule, "condition false"); continue; }
                ruleState.SetTargetOverride(null);

                // An Aim Object Path rule always aims at its object, whatever Target Mode says.
                var aimTarget = presetAim != null ? presetAim : (objectMode || string.Equals(rule.TargetMode.Value, nameof(TargetMode.BestHits),
                                              System.StringComparison.OrdinalIgnoreCase))
                    ? (shapedAim ?? context.LogicalTarget)
                    : ResolveAimTarget(context, rule.TargetMode.Value, customModes);
                if (aimTarget == null) continue;

                // MinHits above was judged at the best aim point. When the rule fires somewhere
                // else (its Target Mode picked another monster), count again at the real aim so
                // a swing at a monster out of the shape's reach is not pressed.
                if (shape != SkillShape.None && rule.MinHits.Value > 0 && !objectMode
                    && shape != SkillShape.CircleSelf && !ReferenceEquals(aimTarget, shapedAim))
                {
                    var spec = rule.GetShapeSpec();
                    var origin = context.Player?.GridPos ?? System.Numerics.Vector2.Zero;
                    var aimPos = aimTarget.GridPos;
                    int realHits = 0;
                    bool reachable = !(shape == SkillShape.CircleTarget && spec.Length > 0f
                                       && System.Numerics.Vector2.Distance(origin, aimPos) > spec.Length);
                    if (reachable)
                        (realHits, _) = ShapeGeometry.Count(spec, origin, aimPos, context.NearbyAlive);
                    if (realHits < rule.MinHits.Value) { Note(rule, $"hits at aim {realHits} < {rule.MinHits.Value}"); continue; }
                }

                return (rule, aimTarget, chosenSkill);
            }

            return null;
        }

        internal static bool IsStrictMode(TargetMode m) =>
            m == TargetMode.ContagionNeedsDrain || m == TargetMode.DrainNeedsContagion || m == TargetMode.FreshClearShot ||
            m == TargetMode.NearestPrimed || m == TargetMode.NearestCullMarked || m == TargetMode.NearestMarkDebuff ||
            m == TargetMode.FrozenNearElite || m == TargetMode.BetweenFrozenAndElite ||
            m == TargetMode.DashTarget;

        private Entity _player;

        private bool IsUsable(IReadOnlyCollection<ActiveSkill> skills, string name)
        {
            var skill = skills.FirstOrDefault(s => s.Name == name);
            if (skill == null) return false;
            if (HeldSkillActive && name == HeldSkill) return true;
            // The bar's copy can claim usable while the live actor entries are on cooldown.
            // Cooldown charges are tracked by the plugin (ExileApi's cooldown read is broken).
            return skill.CanUse && !ActorSkillReader.AnyOnCooldown(_player, name)
                   && ChargeTracker.Available(_player, name) > 0;
        }

        // Skill for an Aim Object Path rule. A listed name wins in list order. A blank name means
        // "any ready skill the profile already has a rule for", taken in rule priority order, so
        // the profile's own ordering decides preference. Skills that only appear in rules which
        // place something (CircleAhead) or detonate something are left out, since hitting a
        // crystal with the crystal-placing skill would just place another one.
        private string PickObjectSkill(
            SkillRule rule, IReadOnlyList<SkillRule> rules, IReadOnlyCollection<ActiveSkill> skills)
        {
            var named = rule.GetSkillNames();
            if (named.Count > 0)
            {
                foreach (var n in named)
                    if (IsUsable(skills, n)) return n;
                return null;
            }

            foreach (var r in rules)
            {
                if (!r.Enabled.Value || ReferenceEquals(r, rule)) continue;
                if (!string.IsNullOrWhiteSpace(r.AimObjectPath.Value)) continue;
                if (r.GetShape() == SkillShape.CircleAhead) continue;
                foreach (var n in r.GetSkillNames())
                    if (IsUsable(skills, n)) return n;
            }
            return null;
        }

        private static Entity ResolveAimTarget(
            CombatContext context,
            string modeName,
            IReadOnlyList<TargetModeDef> customModes)
        {
            // Try built-in enum first
            if (System.Enum.TryParse<TargetMode>(modeName, out var builtIn))
                return context.ResolveTarget(builtIn);

            // Look up custom mode by name
            if (customModes != null)
            {
                var def = customModes.FirstOrDefault(m =>
                    m.Enabled.Value &&
                    string.Equals(m.Name.Value, modeName, System.StringComparison.OrdinalIgnoreCase));

                if (def != null)
                    return context.ResolveCustomTarget(def) ?? context.LogicalTarget;
            }

            return context.LogicalTarget;
        }
    }
}
