using ExileCore2.PoEMemory.Components;
using ExileCore2.PoEMemory.MemoryObjects;
using ExileCore2.Shared.Enums;
using CombatAgent.Core.Combat.Context;
using CombatAgent.Features.Targeting.EntityInformation;
using System.Linq;

namespace CombatAgent.Core.Combat.Rules
{
    // Expression context for TargetModeDef.EntityFilter — evaluated per candidate entity.
    // Examples: IsElite | HasBuff("shocked") | HPPercent < 0.5 | IsCullable | Always
    public class EntityFilterState
    {
        private readonly Entity _e;
        private readonly float _hpPercent;

        public EntityFilterState(Entity entity)
        {
            _e = entity;
            _hpPercent = entity.TryGetComponent<Life>(out var life) && life.MaxHP > 0
                ? (float)life.CurHP / life.MaxHP
                : 1f;
        }

        public bool IsElite  => _e.Rarity == MonsterRarity.Rare || _e.Rarity == MonsterRarity.Unique;
        public bool IsNormal => !IsElite;

        public double HPPercent => _hpPercent;

        public bool HasBuff(string name) =>
            _e.TryGetComponent<Buffs>(out var buffs) &&
            buffs.BuffsList?.Any(b => b.Name == name) == true;

        public bool IsShocked  => HasBuff("shocked");
        public bool IsChilled  => HasBuff("chilled");
        public bool IsFrozen   => HasBuff("frozen");
        public bool IsBurning  => HasBuff("ignited");
        public bool IsCullable => _hpPercent <= 0.1f;
        public int  Decay      => CombatContext.GetDecay(_e);
        public bool IsPrimedForStun => StunIndicator.IsPrimed(_e);
        public bool IsMarkedForCull => StunIndicator.IsMarkedForCull(_e);
        public bool Always     => true;
    }
}
