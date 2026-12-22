using ExileCore2.PoEMemory.MemoryObjects;
using ExileCore2.Shared.Attributes;
using ExileCore2.Shared.Nodes;
using Newtonsoft.Json;
using System;
using System.Windows.Forms;

namespace CombatAgent.Core.Combat.Skills
{
    public class ActiveSkill
    {
        [JsonIgnore]
        public ActorSkill Skill;

        [IgnoreMenu]
        public string Name { get; set; } = "";
        [IgnoreMenu]
        public int Id { get; set; } = -1;
        [JsonIgnore]
        public int InternalId { get; set; } = -1;
        public HotkeyNode Key { get; set; } = new(Keys.None);
        public ToggleNode Enabled { get; set; } = new(false);
        [JsonIgnore]
        public bool CanUse => Skill != null &&
                             Skill.CanBeUsed &&
                             Enabled;
        [JsonIgnore]
        public int Cooldown => 0;
        [JsonIgnore]
        public TimeSpan CastTime => Skill?.CastTime ?? TimeSpan.Zero;
        [JsonIgnore]
        public int TotalDelay => (int)(Cooldown + CastTime.TotalMilliseconds + ExtraDelay.Value);

        [Menu("Use Click Instead of Hold", "If enabled, skill will be activated with a click instead of being held down")]
        public ToggleNode UseClick { get; set; } = new ToggleNode(false);

        [Menu("Aim Point", "Where on the monster this skill aims. Default = Combat > Aim Point. Feet = the monster's ground position (ground-targeted circles, grenades). Body Centre = middle of its body (projectiles)")]
        public ListNode AimPoint { get; set; } = new ListNode
        {
            Values = new System.Collections.Generic.List<string>(Combat.Skills.AimPoint.SkillChoices),
            Value = Combat.Skills.AimPoint.Default,
        };

        [Menu("Additional Delay (ms)", "Extra delay to add between skill uses")]
        public RangeNode<int> ExtraDelay { get; set; } = new(0, 0, 5000);

        public override string ToString() => $"{Name}";
    }
}