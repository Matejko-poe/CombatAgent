using ExileCore2.PoEMemory.MemoryObjects;
using ExileCore2.Shared.Enums;
using System;
using System.Collections.Generic;

namespace CombatAgent.Core.Combat.Skills
{
    // Glory per skill and weapon set (PoE2: Eclipse, War Banner, ...). ExileApi's CanBeUsed ignores
    // glory, so a glory skill reads as usable at 0 glory; this is what the rule engine checks instead.
    //
    // Current glory comes from ExileApi's GloryComponent (a hash component on the player): one
    // GlorySkillInfo per glory skill per weapon set, keyed by ActorSkill address. ExileApi does not
    // give the requirement or the cap, so those are read from the skill's own stats
    // (VirtualAmountOfGloryRequired includes modifiers; ActiveSkillRequiresXGlory is the base).
    //
    // Weapon sets: rules use the game's numbering, 1 and 2 (player stat WeaponSetIndex). An
    // ActorSkill's WeaponSetBinding is 0 for set 1 and 1 for set 2; the skill bar always points at
    // the copy of the equipped set.
    public static class GloryReader
    {
        private const long CacheMs = 50;

        public readonly struct GloryInfo
        {
            public readonly int Set;        // 1 or 2
            public readonly float Glory;
            public readonly int GloryRaw;   // ExileApi's raw value (glory x 100)
            public readonly int Required;
            public readonly int Max;
            public readonly float DecaysIn; // ExileApi's DecaysIn, as reported
            public GloryInfo(int set, float glory, int raw, int required, int max, float decaysIn)
            { Set = set; Glory = glory; GloryRaw = raw; Required = required; Max = max; DecaysIn = decaysIn; }
            public bool Ready => Required > 0 && Glory >= Required;
        }

        // Set after a swap that never took: no swap is offered again until then.
        public static long SwapBlockedUntilMs;

        // Per-tick snapshot: skill name -> its copies (at most one per set).
        private static long _cachedAt = long.MinValue;
        private static long _cachedPlayer;
        private static readonly Dictionary<string, List<GloryInfo>> _byName = new();
        private static readonly List<GloryInfo> Empty = new();

        // Equipped weapon set, 1 or 2. 0 when unreadable.
        public static int ActiveSet(Entity player)
        {
            try
            {
                var stats = player?.Stats;
                if (stats != null && stats.TryGetValue(GameStat.WeaponSetIndex, out var v) && (v == 1 || v == 2))
                    return v;
            }
            catch { }
            return 0;
        }

        // Both weapon sets' copies of a glory skill. Empty when the skill has no glory entry.
        public static List<GloryInfo> Read(Entity player, string name)
        {
            if (player == null || string.IsNullOrEmpty(name)) return Empty;
            Refresh(player);
            return _byName.TryGetValue(name, out var list) ? list : Empty;
        }

        public static bool IsGlorySkill(Entity player, string name) => Read(player, name).Count > 0;

        // The copy for one set (1 or 2). False when that set has no copy of the skill.
        public static bool TryGet(Entity player, string name, int set, out GloryInfo info)
        {
            foreach (var i in Read(player, name))
                if (i.Set == set) { info = i; return true; }
            info = default;
            return false;
        }

        // The set to swap to before casting: the other set, when the equipped set's copy lacks
        // glory and the other one has enough. 0 = no swap (ready here, not a glory skill, or
        // neither set ready). Both ready keeps the equipped set.
        public static int SwapTargetSet(Entity player, string name)
        {
            int active = ActiveSet(player);
            if (active == 0) return 0;
            var infos = Read(player, name);
            if (infos.Count == 0) return 0;
            bool hereReady = false, otherReady = false;
            foreach (var i in infos)
            {
                if (i.Set == active) hereReady = i.Ready;
                else otherReady = i.Ready;
            }
            return !hereReady && otherReady ? (active == 1 ? 2 : 1) : 0;
        }

        // "glory 34/100 (set 1, raw 3400, decays 2.5), ..." for the recorder and rule notes.
        public static string Describe(Entity player, string name)
        {
            var parts = new List<string>();
            foreach (var i in Read(player, name))
                parts.Add($"{i.Glory:0.#}/{i.Required} (set {i.Set}, raw {i.GloryRaw}, decays {i.DecaysIn:0.##})");
            return parts.Count == 0 ? "no glory data" : "glory " + string.Join(", ", parts);
        }

        private static void Refresh(Entity player)
        {
            long now = Environment.TickCount64;
            if (player.Address == _cachedPlayer && now - _cachedAt < CacheMs) return;
            _cachedAt = now;
            _cachedPlayer = player.Address;
            _byName.Clear();

            try
            {
                if (!player.TryGetHashComponent<GloryComponent>(out var glory) || glory == null) return;
                var entries = glory.GloryBySkillAddress;
                if (entries == null) return;

                foreach (var info in entries.Values)
                {
                    var skill = info?.Skill;
                    var name = skill?.Name;
                    if (string.IsNullOrEmpty(name)) continue;
                    int set = (skill.WeaponSetBinding ?? -1) + 1;
                    if (set != 1 && set != 2) continue;

                    int req = 0, max = 0;
                    var st = skill.Stats;
                    if (st != null)
                    {
                        st.TryGetValue(GameStat.VirtualAmountOfGloryRequired, out req);
                        st.TryGetValue(GameStat.VirtualMaximumAmountOfGlory, out max);
                    }

                    // GloryRaw / 100 is the value verified in game (10000 = 100 glory).
                    int raw = info.GloryRaw;
                    var entry = new GloryInfo(set, raw / 100f, raw, req, max, info.DecaysIn);

                    if (!_byName.TryGetValue(name, out var list))
                        _byName[name] = list = new List<GloryInfo>(2);
                    int existing = list.FindIndex(x => x.Set == set);
                    if (existing < 0) list.Add(entry);
                    else if (entry.Glory > list[existing].Glory) list[existing] = entry;
                }
            }
            catch { _byName.Clear(); }
        }
    }
}
