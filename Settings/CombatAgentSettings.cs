using System;
using System.Collections.Generic;
using System.Drawing;
using System.Windows.Forms;
using ExileCore2.PoEMemory.Elements;
using ExileCore2.PoEMemory.MemoryObjects;
using ExileCore2.Shared.Attributes;
using ExileCore2.Shared.Interfaces;
using ExileCore2.Shared.Nodes;
using CombatAgent.Core.Combat.Rules;
using CombatAgent.Core.Combat.Skills;
using Newtonsoft.Json;

namespace CombatAgent.Settings;

public class CombatAgentSettings : ISettings
{
    public ToggleNode Enable { get; set; } = new(true);
    public HotkeyNode PrecisionKey { get; set; } = new(Keys.None);
    public HotkeyNode PrecisionToggleKey { get; set; } = new(Keys.None);
    [Menu("Show Range Circles", "Draws the scan / target / combo / elite-pack ranges on the ground and the combat-range circle around the cursor, all the time. Off = each circle appears only for about 2 seconds after you move its slider")]
    public ToggleNode ShowRangeCircles { get; set; } = new(false);
    public RenderSettings Render { get; set; } = new();
    public TargetingSettings Targeting { get; set; } = new();
    public CombatSettings Combat { get; set; } = new();
    public MouseSettings Mouse { get; set; } = new();
    public RuleSettings Rules { get; set; } = new();
    [Menu("Recording", "Session recorder for debugging rules. Bind a start and a stop key below, press start, fight, then press stop. Each recording writes two files to the Recordings folder next to the plugin DLL: rec_<time>.jsonl (every skill the character used plus every decision the rules made, with the targets and monster counts they saw) and rec_<time>.profile.json (a copy of the active profile at that moment). Use them to see why a rule did or did not fire. Recording runs even while the agent is idle, so manual play is captured too.")]
    public RecordingSettings Recording { get; set; } = new();
}

[Submenu(CollapsedByDefault = true)]
public class MouseSettings
{
    [Menu("Human-Like Mouse", "Off = the cursor jumps straight to its target. On = hand-like flick: fast start, hard brake, curved path, slight overshoot, then a slow correction. Skills are pressed once the flick has settled")]
    public ToggleNode HumanLikeMouse { get; set; } = new(false);

    [Menu("Mouse Speed", "Human-like mode only. 100 = normal hand speed; higher is faster")]
    public RangeNode<int> MouseSpeed { get; set; } = new(100, 25, 300);

    [Menu("Mouse Curve", "Human-like mode only. Max sideways bend of the path, % of the distance. 0 = straight line")]
    public RangeNode<int> MouseCurve { get; set; } = new(12, 0, 30);

    [Menu("Mouse Overshoot", "Human-like mode only. How far the flick may miss the target, % of the distance. About a third of long moves land clean; the rest mostly fall short, sometimes go past, then correct. 0 = never miss, no correction")]
    public RangeNode<int> MouseOvershoot { get; set; } = new(6, 0, 15);

    [Menu("Keep Cursor In Window", "The agent never moves the cursor outside the game window: a target near or past the screen edge is aimed at the nearest point inside it. Stops the cursor escaping to another monitor")]
    public ToggleNode KeepCursorInWindow { get; set; } = new(true);

    [Menu("Window Margin", "Pixels kept between the cursor and the window edge when Keep Cursor In Window is on")]
    public RangeNode<int> WindowMargin { get; set; } = new(40, 0, 300);

    [Menu("Confirm Cursor Before Press", "Instant mouse only. Combat Range is a wide tolerance, so a press can go while the cursor still reads far from the monster (often where it was left on the last target). On = before a press, wait up to 4 ticks for the cursor to read within Confirm Distance of the aim point. Off = press as soon as it is within Combat Range (old behaviour)")]
    public ToggleNode ConfirmCursorBeforePress { get; set; } = new(false);

    [Menu("Confirm Distance (px)", "How close the cursor must read to the aim point when Confirm Cursor Before Press is on")]
    public RangeNode<int> ConfirmCursorPx { get; set; } = new(25, 5, 100);

    [Menu("No-Click Zone", "Never aim or click inside the rectangle below: the Delirium cancel (>>) button above the skill icons. Mouse-button skills are not pressed while the cursor is in it, and aim points inside it are moved just outside")]
    public ToggleNode NoClickZoneEnabled { get; set; } = new(true);

    [Menu("No-Click Zone X", "Left edge, px at 3840x2160 (scaled to the game window)")]
    public RangeNode<int> NoClickZoneX { get; set; } = new(3130, 0, 3840);

    [Menu("No-Click Zone Y", "Top edge, px at 3840x2160 (scaled to the game window)")]
    public RangeNode<int> NoClickZoneY { get; set; } = new(1750, 0, 2160);

    [Menu("No-Click Zone Width", "Width, px at 3840x2160")]
    public RangeNode<int> NoClickZoneWidth { get; set; } = new(258, 0, 1000);

    [Menu("No-Click Zone Height", "Height, px at 3840x2160")]
    public RangeNode<int> NoClickZoneHeight { get; set; } = new(79, 0, 600);

    [Menu("No-Click Zone Padding", "Extra safety border around the zone, px")]
    public RangeNode<int> NoClickZonePadding { get; set; } = new(40, 0, 200);

    [Menu("Mouse Flick", "Human-like mode only. How front-loaded the movement is. 0 = the same speed the whole way; 50 = fast start, hard brake (default); 100 = very fast start, very slow finish")]
    public RangeNode<int> MouseFlick { get; set; } = new(50, 0, 100);
}

[Submenu(CollapsedByDefault = false)]
public class RecordingSettings
{
    [Menu("Start Recording Key", "Starts a new recording. Unbound by default: pick a key here")]
    public HotkeyNode StartKey { get; set; } = new(Keys.None);

    [Menu("Stop Recording Key", "Stops the recording and saves the files. Unbound by default: pick a key here")]
    public HotkeyNode StopKey { get; set; } = new(Keys.None);
}

[Submenu(CollapsedByDefault = false)]
public class RuleSettings
{
    [Menu("Active Profile", "Select a profile to load; changes are auto-saved back to its JSON file")]
    public ListNode ActiveProfile { get; set; } = new ListNode { Value = "ShapeshiftDruid" };

    [Menu("Reload Profile From Disk", "Rescans the profile folder (new files appear in the list), re-reads the active profile file and DISCARDS the rules currently in this menu. Selecting a profile in the list does the opposite: it saves the menu over the file first")]
    public ButtonNode ReloadProfile { get; set; } = new ButtonNode();

    [Menu("Custom Target Modes", "Define named entity filters; reference by name in any rule's Target Mode field")]
    public ContentNode<TargetModeDef> CustomTargetModes { get; set; } = new ContentNode<TargetModeDef>
    {
        EnableItemCollapsing = true,
        ItemFactory = () => new TargetModeDef(),
    };

    [Menu("Rule Groups")]
    public ContentNode<RuleGroup> RuleGroups { get; set; } = new ContentNode<RuleGroup>
    {
        EnableItemCollapsing = true,
        ItemFactory = () => new RuleGroup(),
    };
}

// Decay detonation model (Core/Combat/Context/DecayModel.cs), after DecayForDummies.
[Submenu(CollapsedByDefault = true)]
public class DecaySettings
{
    [Menu("Decay Skill", "The skill that detonates decay. Its blast radius and cast range are read from its stats, for rules with Radius / Length 0")]
    public TextNode DecaySkill { get; set; } = new("HeraldOfChayulaActivePlayer");

    [Menu("Decay Per HP: Normal/Magic", "TargetDecayReady is true when decay (with the parts below) per remaining HP reaches this. 0.5 = a monster with 200 HP left goes at 100 decay. 0 = never. DecayForDummies' default: 0.2")]
    public RangeNode<float> DecayPerHpNormal { get; set; } = new(0.01f, 0f, 2f);

    [Menu("Decay Per HP: Rare", "As above, for rares. DecayForDummies' default: 0.12")]
    public RangeNode<float> DecayPerHpRare { get; set; } = new(0.01f, 0f, 2f);

    [Menu("Decay Per HP: Unique", "As above, for uniques. DecayForDummies' default: 0.1")]
    public RangeNode<float> DecayPerHpUnique { get; set; } = new(0.01f, 0f, 2f);

    [Menu("Count Neighbours", "Add the decay of every monster within one blast radius: the blast detonates theirs too, and those blasts hit the target again")]
    public ToggleNode CountNeighbours { get; set; } = new(true);

    [Menu("Count Chaos Resistance", "Only the decay that gets through the target's chaos resistance counts: 25% resistance needs 134 decay instead of 100")]
    public ToggleNode CountChaosResistance { get; set; } = new(true);

    [Menu("Count Burn", "Subtract the HP the monster loses to ignite and other damage over time during the look-ahead (never longer than the ignite lasts). A monster that burns to death anyway is left alone (TargetDiesToBurn)")]
    public ToggleNode CountBurn { get; set; } = new(true);

    [Menu("Burn Look-Ahead: Normal/Magic (s)", "Seconds of burn counted. Higher = burning monsters are detonated earlier and the ignite finishes them")]
    public RangeNode<float> BurnLookAheadNormal { get; set; } = new(0.4f, 0f, 10f);

    [Menu("Burn Look-Ahead: Rare (s)")]
    public RangeNode<float> BurnLookAheadRare { get; set; } = new(3f, 0f, 10f);

    [Menu("Burn Look-Ahead: Unique (s)")]
    public RangeNode<float> BurnLookAheadUnique { get; set; } = new(3f, 0f, 10f);

    [Menu("Eclipse Skill", "For EclipseNeedsGlory: the skill whose glory the detonations farm (they engulf monsters in darkness)")]
    public TextNode EclipseSkill { get; set; } = new("EclipsePlayer");

    [Menu("Eclipse Buff", "The player buff while Eclipse is active; EclipseNeedsGlory is false while you have it")]
    public TextNode EclipseBuff { get; set; } = new("eclipse");
}

[Submenu(CollapsedByDefault = true)]
public class RenderSettings
{
    public ToggleNode EnableRendering { get; set; } = new(true);
    public ToggleNode ShowDebugInfo { get; set; } = new(true);

    [Menu("Show Terrain Debug", "Draws the terrain grid around the player. Expensive - for diagnosis only")]
    public ToggleNode ShowTerrainDebug { get; set; } = new(false);

    public TargetVisualsSettings TargetVisuals { get; set; } = new();
    public UISettings Interface { get; set; } = new();

    [Submenu(CollapsedByDefault = false)]
    public class TargetVisualsSettings
    {
        public ToggleNode ShowTargetHighlight { get; set; } = new(true);
        public ColorNode TargetHighlightColor { get; set; } = new(Color.FromArgb(180, 255, 165, 0));
        public RangeNode<float> HighlightThickness { get; set; } = new(2f, 1f, 5f);
        public ToggleNode ShowTargetHealth { get; set; } = new(true);
        public ColorNode HealthTextColor { get; set; } = new(Color.FromArgb(255, 255, 255, 255));
    }

    [Submenu(CollapsedByDefault = true)]
    public class UISettings
    {
        public ToggleNode EnableWithFullscreenUI { get; set; } = new(false);
        public ToggleNode EnableWithLeftPanel { get; set; } = new(false);
        public ToggleNode EnableWithRightPanel { get; set; } = new(false);
    }
}

[Submenu(CollapsedByDefault = true)]
public class TargetingSettings
{
    public RangeNode<int> ScanRadius { get; set; } = new(181, 1, 500);
    public RangeNode<float> MaxTargetRange { get; set; } = new(148.467f, 0f, 200f);

    [Menu("Prioritize Current Target", "Require a clear weight advantage before switching away from the current target. Off = always take the highest weight")]
    public ToggleNode PrioritizeCurrentTarget { get; set; } = new(true);

    [Menu("Target Switch Threshold", "How much better a new target's weight must be before switching. Only used when Prioritize Current Target is on")]
    public RangeNode<float> TargetSwitchThreshold { get; set; } = new(1.209f, 0.0f, 3.0f);

    [Menu("Target Switch Cooldown", "Minimum seconds between target re-selections. 0 = re-evaluate every tick")]
    public RangeNode<float> TargetSwitchCooldown { get; set; } = new(0.0f, 0.0f, 3.0f);

    public PrioritySettings Priorities { get; set; } = new();
    public LineOfSightSettings LineOfSight { get; set; } = new();
    public DensitySettings Density { get; set; } = new();

    [Submenu(CollapsedByDefault = false)]
    public class LineOfSightSettings
    {
        public ToggleNode RequireLineOfSight { get; set; } = new(false);
    }

    [Submenu(CollapsedByDefault = false)]
    public class PrioritySettings
    {
        public ToggleNode EnablePriorities { get; set; } = new(true);
        public RangeNode<float> DistanceWeight { get; set; } = new(1.299f, 0f, 5f);

        public HealthSettings Health { get; set; } = new();
        public RaritySettings Rarity { get; set; } = new();

        [Submenu(CollapsedByDefault = false)]
        public class HealthSettings
        {
            public ToggleNode ConsiderHealth { get; set; } = new(false);
            public ToggleNode PreferHigherHealth { get; set; } = new(false);
            public RangeNode<float> HealthWeight { get; set; } = new(1.0f, 0f, 5f);
        }

        [Submenu(CollapsedByDefault = false)]
        public class RaritySettings
        {
            public ToggleNode ConsiderRarity { get; set; } = new(true);
            public RangeNode<float> NormalWeight { get; set; } = new(1.0f, 0f, 10f);
            public RangeNode<float> MagicWeight { get; set; } = new(2.0f, 0f, 10f);
            public RangeNode<float> RareWeight { get; set; } = new(5.497f, 0f, 10f);
            public RangeNode<float> UniqueWeight { get; set; } = new(8.389f, 0f, 10f);
        }
    }

    [Submenu(CollapsedByDefault = true)]
    public class DensitySettings
    {
        [Menu("Enable Clustering", "Enable density-based target selection")]
        public ToggleNode EnableClustering { get; set; } = new(true);

        [Menu("Cluster Radius", "Maximum radius for monster clusters")]
        public RangeNode<float> ClusterRadius { get; set; } = new(25f, 10f, 100f);

        [Menu("Minimum Cluster Size", "Minimum number of monsters to form a cluster")]
        public RangeNode<int> MinClusterSize { get; set; } = new(3, 2, 10);

        [Menu("Base Cluster Bonus", "Base weight multiplier for monsters in clusters")]
        public RangeNode<float> BaseClusterBonus { get; set; } = new(0.1f, 0f, 1f);

        [Menu("Maximum Cluster Bonus", "Maximum weight multiplier for dense clusters")]
        public RangeNode<float> MaxClusterBonus { get; set; } = new(2.0f, 1f, 5f);

        [Menu("Enable Core Bonus", "Additional bonus for monsters near cluster centers")]
        public ToggleNode EnableCoreBonus { get; set; } = new(true);

        [Menu("Core Bonus Multiplier", "Weight multiplier for monsters in cluster cores")]
        public RangeNode<float> CoreBonusMultiplier { get; set; } = new(1.2f, 1f, 2f);

        [Menu("Core Radius Percent", "Size of the core area relative to cluster radius")]
        public RangeNode<float> CoreRadiusPercent { get; set; } = new(0.5f, 0.1f, 1f);

        [Menu("Enable Isolation Penalty", "Penalty for isolated monsters")]
        public ToggleNode EnableIsolationPenalty { get; set; } = new(true);

        [Menu("Isolation Penalty Multiplier", "Weight multiplier for isolated monsters")]
        public RangeNode<float> IsolationPenaltyMultiplier { get; set; } = new(0.8f, 0.1f, 1f);
    }
}

[Submenu(CollapsedByDefault = true)]
public class CombatSettings
{
    public RangeNode<float> CombatRange { get; set; } = new(86.104f, 1f, 1000f);

    [Menu("Aim Point", "Where on a monster every skill aims, unless the skill's own Aim Point (Skills list) says otherwise. Feet = the monster's ground position (old behaviour). Body Centre = middle of its body, so projectiles do not pass under it")]
    public ListNode AimPoint { get; set; } = new ListNode
    {
        Values = new List<string>(Core.Combat.Skills.AimPoint.GlobalChoices),
        Value = Core.Combat.Skills.AimPoint.Feet,
    };

    [Menu("Aim Lock (ms)", "Once a skill is aimed at a monster it stays on that monster this long while the same skill keeps winning, even if its Target Mode would now pick another one. Shorter = follows the best target sooner, but can switch monsters mid-combo. 3000 = old behaviour")]
    public RangeNode<int> AimLockMs { get; set; } = new(3000, 200, 5000);

    [Menu("Combo Range", "Max distance (grid units) from the player for Contagion / Essence Drain combo targets and the ComboRange rule value. Shared by every profile.")]
    public RangeNode<float> ComboRange { get; set; } = new(80f, 20f, 200f);

    [Menu("Elite In Pack: Monsters", "A Rare/Unique target with at least this many other monsters within Elite In Pack Radius of it, or of the player, counts as Normal for AppliesTo, so the pack (AoE) rules run instead of the single-target ones. 0 = off (rarity alone decides)")]
    public RangeNode<int> ElitePackMonsters { get; set; } = new(3, 0, 20);

    [Menu("Elite In Pack: Radius", "Grid radius around the elite target counted for Elite In Pack: Monsters")]
    public RangeNode<float> ElitePackRadius { get; set; } = new(30f, 5f, 100f);

    [Menu("Decay", "How decay detonation (Herald of Chayula) judges a monster: TargetDecayRatio, TargetDecayReady, TargetDiesToBurn and the BestDecayHits target mode")]
    public DecaySettings Decay { get; set; } = new();

    [Menu("Glory Weapon Swap", "Glory skills (Eclipse, War Banner) keep separate glory per weapon set. When a rule picks one whose equipped-set copy lacks glory but the other set's copy is full, press Weapon Swap Key, wait for the swap, then cast. Stays on the new set afterwards")]
    public ToggleNode GloryWeaponSwap { get; set; } = new(true);

    [Menu("Weapon Swap Key", "The game's weapon set swap key")]
    public HotkeyNode WeaponSwapKey { get; set; } = new(Keys.X);
    public ListNode AvailableStrategies { get; set; } = new ListNode { Value = "RuleBased" };
    public ContentNode<ActiveSkill> Skills { get; set; } = new ContentNode<ActiveSkill>()
    {
        EnableItemCollapsing = true,
        EnableControls = false,
    };
}