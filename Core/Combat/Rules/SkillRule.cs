using ExileCore2.Shared.Attributes;
using ExileCore2.Shared.Nodes;
using ImGuiNET;
using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.Numerics;

namespace CombatAgent.Core.Combat.Rules
{
    public class SkillRule
    {
        public override string ToString() => SkillName?.Value ?? "Rule";

        [Menu("Enabled")]
        public ToggleNode Enabled { get; set; } = new(true);

        [Menu("Priority", "Higher priority rules are evaluated first")]
        public RangeNode<int> Priority { get; set; } = new(0, -100, 500);

        [Menu("Skill Name", "Internal game skill name (e.g. FrostBombPlayer). With Aim Object Path set you may list several separated by commas (first ready one is used) or leave it blank for any ready skill that has another rule in this profile")]
        public TextNode SkillName { get; set; } = new("");

        [Menu("Condition", "Boolean expression: Always | PowerCharges >= 3 | TargetIsElite | HasBuff(\"x\") | NearbyMonsters(40) >= 5")]
        public TextNode Condition { get; set; } = new("Always");

        [Menu("Target Mode", "Built-in: LogicalTarget | BestCluster | NearestCorpse | NearestShocked | NearestCullable | NearestPrimed | NearestCullMarked | NearestMarkDebuff | FrozenNearElite | BetweenFrozenAndElite | DashTarget | Self | HighestDecay | BestDecayHits | EliteDecay | RareDecay | UniqueDecay | ContagionNeedsDrain | DrainNeedsContagion | FreshClearShot | or any custom mode name")]
        public TextNode TargetMode { get; set; } = new("LogicalTarget");

        [Menu("Applies To")]
        public ListNode AppliesTo { get; set; } = new ListNode
        {
            Values = new List<string> { "All", "Normal", "Elite" },
            Value = "All"
        };

        [Menu("Weight Bonus", "Added to targeting score for entities where this rule's condition fires")]
        public RangeNode<float> TargetWeightBonus { get; set; } = new(0f, 0f, 50f);

        // Aim placement. Target Mode picks *which* entity to aim at; these two shift the aim
        // point along the player->entity screen line, for skills that should land short of the
        // target (thrown grenades). The defaults 1.0 / 0.0 aim exactly at the entity.
        [Menu("Aim Lerp", "Where to aim along the player->target line: 1 = on the target, 0 = on the player")]
        public RangeNode<float> AimLerp { get; set; } = new(1f, 0f, 1f);

        [Menu("Aim Pullback", "Screen pixels to pull the aim point back toward the player after the lerp")]
        public RangeNode<float> AimPullback { get; set; } = new(0f, 0f, 500f);

        // ---- Leading moving targets ----
        // Entity: the cursor sits on the monster (the game's own target lock), as always.
        // Lead: the cursor goes to where the monster will be when the skill arrives, read from the
        // monster's pathing. Only for skills that land on a spot (traps, grenades, ground AoE, slow
        // projectiles): melee and strikes lose the lock and walk to the ground point instead.
        [Menu("Aim Mode", "Entity = aim on the monster (default). Lead = aim where it is walking to, Aim Delay + travel time ahead. Lead only suits skills that land on a spot, not melee")]
        public ListNode AimMode { get; set; } = new ListNode
        {
            Values = new List<string> { "Entity", "Lead" },
            Value = "Entity"
        };

        [Menu("Aim Delay (ms)", "Lead: time from the decision until the skill leaves you (cursor move + cast time + latency)")]
        public RangeNode<int> AimDelayMs { get; set; } = new(250, 0, 3000);

        [Menu("Travel Speed", "Lead: how fast the skill travels, grid units per second (0 = lands at once; only Aim Delay counts)")]
        public RangeNode<float> TravelSpeed { get; set; } = new(0f, 0f, 1000f);

        [Menu("Max Lead", "Lead: the aim point is never more than this many grid units ahead of the monster")]
        public RangeNode<float> MaxLead { get; set; } = new(30f, 0f, 200f);

        public bool LeadsTarget => string.Equals(AimMode?.Value, "Lead", StringComparison.OrdinalIgnoreCase);

        // ---- Skill footprint (grid units) ----
        // Describes the area the skill hits so Target Mode "BestHits" can pick the aim point that
        // covers the most monsters, and so Min Hits / the ShapeHits condition value can gate the cast.
        // Shape None leaves targeting exactly as before.

        [Menu("Shape", "None | Line | Cone | CircleSelf | CircleTarget | CircleAhead (fixed distance in the aim direction)")]
        public ListNode Shape { get; set; } = new ListNode
        {
            Values = new List<string> { "None", "Line", "Cone", "CircleSelf", "CircleTarget", "CircleAhead" },
            Value = "None"
        };

        [Menu("Length", "Line: length. Cone: reach. CircleTarget: max cast range (0 = unlimited). CircleAhead: the fixed distance from you to the circle centre")]
        public RangeNode<float> Length { get; set; } = new(40f, 0f, 200f);

        [Menu("Width", "Line: full width of the rectangle")]
        public RangeNode<float> Width { get; set; } = new(10f, 0f, 100f);

        [Menu("Angle", "Cone: full spread in degrees")]
        public RangeNode<float> Angle { get; set; } = new(90f, 0f, 360f);

        [Menu("Radius", "CircleSelf / CircleTarget: radius. Cone: used as reach when Length is 0")]
        public RangeNode<float> Radius { get; set; } = new(20f, 0f, 200f);

        [Menu("Aim Object Path", "Aim at a non-monster entity instead of a monster, e.g. an ice crystal to detonate. Path fragment, e.g. OrbOfIce. The shape is then counted around that object (use CircleTarget: Radius = explosion radius, Length = max range to the object). Rule is skipped when no such object is nearby")]
        public TextNode AimObjectPath { get; set; } = new("");

        [Menu("Min Hits", "Rule is skipped unless the best aim hits at least this many monsters (0 = no gate)")]
        public RangeNode<int> MinHits { get; set; } = new(0, 0, 50);

        [Menu("Elite Weight", "Score a Rare/Unique counts for when choosing the aim point (White/Magic = 1)")]
        public RangeNode<float> EliteWeight { get; set; } = new(3f, 1f, 20f);

        [Menu("Release At Animation Stage", "Hold skills with a timing window (Perfect Strike = 20): the key is released as soon as the player's animation stage reaches this value, checked every tick even while a cast is running. 0 = off")]
        public RangeNode<int> ReleaseAtAnimationStage { get; set; } = new(0, 0, 100);

        [Menu("Release Buff", "Player buff whose charges drive the release (channelled skills such as Volcano: volcano_stage). Used with Release At Buff Charges")]
        public TextNode ReleaseBuff { get; set; } = new("");

        [Menu("Release At Buff Charges", "Release the held key once the Release Buff reaches this many charges. 0 = off")]
        public RangeNode<int> ReleaseAtBuffCharges { get; set; } = new(0, 0, 100);

        [Menu("Can Interrupt", "Evaluated even while another skill's cast animation is running, and fires at once when it matches (e.g. Boneshatter on a primed monster). Other rules wait for the current cast to finish")]
        public ToggleNode CanInterrupt { get; set; } = new(false);

        [Menu("No Aim", "The skill does not care where the cursor is (self buffs, warcries, novas around you: Ice Nova, Hollow Form). It is pressed without moving the cursor, the way a player would. Leave off for anything placed or fired at the cursor (Orb of Storms, totems, projectiles)")]
        public ToggleNode NoAim { get; set; } = new(false);

        // Draws this rule's shape in the world around the character while ticked. Not saved to
        // the profile file: it is a tuning aid, not part of the rotation.
        [Menu("Preview", "Draw this rule's shape around your character in the world")]
        public ToggleNode Preview { get; set; } = new(false);

        [Menu("Preview Aim", "Aim direction (grid-space degrees) used by the preview when no monster is nearby; otherwise it aims at the nearest hostile")]
        public RangeNode<float> PreviewAim { get; set; } = new(0f, 0f, 360f);

        // SkillName may hold several skills ("A, B, C") for rules that use Aim Object Path:
        // the first one that is ready is used. Empty list = any ready skill (see RuleEvaluator).
        public List<string> GetSkillNames()
        {
            var list = new List<string>();
            var raw = SkillName?.Value;
            if (string.IsNullOrWhiteSpace(raw)) return list;
            foreach (var part in raw.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var n = part.Trim();
                if (n.Length > 0) list.Add(n);
            }
            return list;
        }

        public SkillShape GetShape() =>
            Enum.TryParse<SkillShape>(Shape?.Value, out var s) ? s : SkillShape.None;

        // Decay target modes with Radius or Length 0 take the decay skill's own blast radius and
        // cast range from its stats (Combat > Decay > Decay Skill), so area gear needs no edit.
        public ShapeSpec GetShapeSpec()
        {
            float radius = Radius.Value, length = Length.Value;
            if (IsDecayMode && (radius <= 0f || length <= 0f))
            {
                if (radius <= 0f) radius = Context.DecayModel.BlastRadius;
                if (length <= 0f) length = Context.DecayModel.CastRange;
            }
            return new()
            {
                Shape       = GetShape(),
                Length      = length,
                Width       = Width.Value,
                Angle       = Angle.Value,
                Radius      = radius,
                EliteWeight = EliteWeight.Value,
            };
        }

        [JsonIgnore]
        public bool IsDecayMode => System.Enum.TryParse<TargetMode>(TargetMode.Value, true, out var m)
            && m is Rules.TargetMode.HighestDecay or Rules.TargetMode.BestDecayHits or Rules.TargetMode.EliteDecay
                 or Rules.TargetMode.RareDecay or Rules.TargetMode.UniqueDecay;

        // ---- compiled expression cache (not serialized) ----

        [JsonIgnore] private Func<RuleState, bool> _compiled;
        [JsonIgnore] private string _lastCompiledCondition;
        [JsonIgnore] private string _compilationError;
        [JsonIgnore] private bool _compileAttempted;

        public Rules.AppliesTo GetAppliesTo() =>
            Enum.TryParse<Rules.AppliesTo>(AppliesTo?.Value, out var a) ? a : Rules.AppliesTo.All;

        public bool TryEvaluate(RuleState state, out bool result)
        {
            result = false;
            var conditionStr = Condition?.Value?.Trim();
            if (string.IsNullOrEmpty(conditionStr)) return false;

            // Recompile only when the expression text actually changes. Keying off
            // `_compiled == null` retried a *failed* compile on every tick, which meant a
            // full Dynamic LINQ parse, a thrown exception and a log line per tick, forever,
            // for one typo in a profile.
            if (!_compileAttempted || _lastCompiledCondition != conditionStr)
            {
                _compiled = RuleCompiler.Compile<RuleState>(conditionStr, out _compilationError);
                _lastCompiledCondition = conditionStr;
                _compileAttempted = true;
            }

            if (_compiled == null) return false;

            try { result = _compiled(state); return true; }
            catch { return false; }
        }

        public string GetCompilationError() => _compilationError;
    }
}
