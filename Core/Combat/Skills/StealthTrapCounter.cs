using ExileCore2.PoEMemory.MemoryObjects;
using System;

namespace CombatAgent.Core.Combat.Skills
{
    // Counts the traps thrown since the player last entered stealth (Shroud).
    //
    // Traps thrown in stealth do not trigger until stealth breaks, so a profile decides when to
    // leave stealth (Detonate / dagger jab) by how many traps are already down. Counting presses
    // is used instead of Actor.DetachedActions because trap entries linger there for seconds
    // after they go off, so a quick second stealth would see the old traps.
    //
    // Reset on the rising edge of the "stealth" buff; a press is counted only while stealthed and
    // given back if it never produced a cast (same retract path as ChargeTracker).
    public static class StealthTrapCounter
    {
        private static bool _wasStealthed;
        private static int _count;

        public static int Count => _wasStealthed ? _count : 0;

        public static bool IsTrap(string skillName) =>
            skillName != null && skillName.EndsWith("TrapThrowPlayer", StringComparison.Ordinal);

        // Call once per tick, before presses are made.
        public static void Tick(Entity player)
        {
            bool stealthed = false;
            try
            {
                stealthed = player != null && player.TryGetComponent<ExileCore2.PoEMemory.Components.Buffs>(out var b)
                            && b.BuffsList != null && b.BuffsList.Exists(x => x?.Name == "stealth");
            }
            catch { }
            if (stealthed && !_wasStealthed) _count = 0;
            _wasStealthed = stealthed;
        }

        // Records a press. Returns true if it was counted (so a retract can undo it).
        public static bool Press(string skillName)
        {
            if (!_wasStealthed || !IsTrap(skillName)) return false;
            _count++;
            return true;
        }

        public static void Undo()
        {
            if (_count > 0) _count--;
        }

        public static void Clear()
        {
            _count = 0;
            _wasStealthed = false;
        }
    }
}
