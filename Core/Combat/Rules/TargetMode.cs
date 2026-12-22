namespace CombatAgent.Core.Combat.Rules
{
    public enum TargetMode
    {
        LogicalTarget,    // Entity chosen by PriorityCalculator
        BestCluster,      // Entity nearest to the densest cluster center
        NearestCorpse,    // Nearest dead monster (e.g., for devour/consume)
        NearestShocked,   // Nearest shocked alive monster
        NearestCullable,  // Nearest monster at its cull HP threshold
        BestHits,         // Aim point that hits the most monsters inside the rule's Shape (falls back to LogicalTarget)

        // Debuff-aware modes for the Contagion / Essence Drain combo. Unlike the modes above they
        // never fall back to the logical target: no match means the rule is skipped, and the
        // rule's Condition is evaluated against the monster that was picked, not the logical target.
        ContagionNeedsDrain,    // Has Essence Drain (siphon_damage), no Contagion. Contagion is clicked, so no line needed.
        DrainNeedsContagion,    // Has Contagion, no Essence Drain, with a clear projectile line.
        FreshClearShot,         // Has neither, with a clear projectile line. Most neighbours wins (best Contagion spread).

        // Strict like the combo modes: no primed monster in range skips the rule instead of falling
        // back to the logical target, and the Condition is evaluated against the monster picked.
        NearestPrimed,          // Nearest monster showing the primed-for-stun icon (stays on the logical target if it is primed).
        NearestCullMarked,      // Same, for the Killing Palm cull icon. Also strict.
        NearestMarkDebuff,      // Nearest monster carrying a Voltaic/Freezing Mark debuff (stays on the logical target if it has one). Also strict.

        // A frozen White/Magic monster with a Rare/Unique close to it. Both are strict.
        FrozenNearElite,        // Aims at the frozen monster (Snap).
        BetweenFrozenAndElite,  // Same pick, but the cursor goes halfway to the Rare/Unique (Frost Wall).

        // Nearest live monster at least DashMinRange (25) from the player. Strict. For dash skills
        // whose payoff needs distance (Viper Strike only triggers Virulent Burst when it dashes).
        DashTarget,

        // Live hostile monster carrying the most Decay (GameStat.CurrentDecay). Strict: no monster
        // with any decay skips the rule, and the Condition reads the picked monster, so
        // "TargetDecay > 10000" gates on that monster's decay.
        HighestDecay,

        // Pack detonation (Herald of Chayula active): aims only at monsters carrying decay and
        // picks the one whose rule Shape (CircleTarget: Radius = blast radius, Length = cast
        // range) covers the most hostile monsters. Min Hits gates it. Strict, Condition reads
        // the picked monster. Without a Shape it behaves like HighestDecay.
        BestDecayHits,

        // Rare/Unique carrying the most decay. Strict. Pair with TargetDecayLethal to pop the
        // decay only when it kills.
        EliteDecay,

        // Same as EliteDecay for one rarity only, so rares and uniques can have their own
        // thresholds (a unique failing its threshold never hides a rare, and the other way round).
        RareDecay,
        UniqueDecay,

        // The player's own position: the cursor goes on the character, so a ground-targeted skill
        // is cast in place without moving (e.g. Shroud). Not strict: the Condition still reads
        // the logical target.
        Self,
    }
}
