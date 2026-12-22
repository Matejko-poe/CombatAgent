using ExileCore2.PoEMemory.MemoryObjects;
using ExileCore2.Shared.Nodes;
using System.Collections.Generic;
using System.Numerics;

namespace CombatAgent.Core.Combat.Skills
{
    // Where on a monster the cursor goes. "Feet" is the entity's ground position (Entity.Pos), what
    // the agent always aimed at; "Body Centre" is the middle of its bounds (BoundsCenterPos), so
    // projectiles do not pass under it. Combat > Aim Point sets it for every skill; each skill's own
    // Aim Point (Default / Feet / Body Centre) overrides it.
    public static class AimPoint
    {
        public const string Default = "Default";
        public const string Feet = "Feet";
        public const string BodyCentre = "Body Centre";

        public static readonly List<string> GlobalChoices = new() { Feet, BodyCentre };
        public static readonly List<string> SkillChoices = new() { Default, Feet, BodyCentre };

        // A ListNode loaded from settings JSON may come back without its choices: put them back.
        public static void EnsureChoices(ListNode node, List<string> choices, string fallback)
        {
            if (node == null) return;
            if (node.Values == null || node.Values.Count != choices.Count) node.Values = new List<string>(choices);
            if (string.IsNullOrEmpty(node.Value) || !choices.Contains(node.Value)) node.Value = fallback;
        }

        // The mode for a skill: its own override, else the global setting. Null skill = global.
        public static string ModeFor(string skillName)
        {
            var settings = CombatAgent.Instance?.Settings?.Combat;
            if (settings == null) return Feet;
            EnsureChoices(settings.AimPoint, GlobalChoices, Feet);

            if (!string.IsNullOrEmpty(skillName))
            {
                foreach (var s in settings.Skills.Content)
                {
                    if (s?.Name != skillName) continue;
                    EnsureChoices(s.AimPoint, SkillChoices, Default);
                    if (s.AimPoint.Value != Default) return s.AimPoint.Value;
                    break;
                }
            }
            return settings.AimPoint.Value;
        }

        public static Vector3 WorldPos(Entity e, string skillName = null)
        {
            if (e == null) return Vector3.Zero;
            try
            {
                if (ModeFor(skillName) == BodyCentre)
                {
                    var c = e.BoundsCenterPos;
                    if (c != Vector3.Zero) return c;
                }
                return e.Pos;
            }
            catch { return Vector3.Zero; }
        }
    }
}
