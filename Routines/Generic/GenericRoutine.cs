using ExileCore2;
using ExileCore2.PoEMemory.Components;
using ExileCore2.PoEMemory.MemoryObjects;
using ExileCore2.Shared.Enums;
using CombatAgent.Core.Combat;
using CombatAgent.Core.Combat.Context;
using CombatAgent.Core.Combat.Rules;
using CombatAgent.Core.Combat.Skills;
using CombatAgent.Core.Events;
using CombatAgent.Core.Events.Events;
using CombatAgent.Features.Targeting;
using CombatAgent.Features.Targeting.EntityInformation;
using CombatAgent.Features.Targeting.Priority;
using CombatAgent.Utils;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Reflection;

namespace CombatAgent.Routines.Generic
{
    // Generic no-code routine driven by JSON profiles loaded into ContentNode<RuleGroup>.
    // Select a profile from the dropdown; rules become editable in the settings panel;
    // changes are auto-saved back to the original JSON file every few seconds.
    public class RuleBasedRoutine : OrbWalkingRoutineBase
    {
        private readonly TargetSelector _targetSelector;
        private readonly CombatContextBuilder _contextBuilder;
        private readonly RuleEvaluator _ruleEvaluator;
        private readonly ProfileManager _profileManager;
        private readonly LineOfSight _lineOfSight;

        private CombatContext _combatContext;
        private string _currentAreaName;

        // Profile tracking
        private string _loadedProfileName;
        private string _lastSavedJson;
        private long _lastAutoSaveMs;
        private const long AUTO_SAVE_INTERVAL_MS = 5_000;

        // Cast state machine.
        //
        // The only thing this is for is not stomping a cast that has not started yet: the
        // press has to survive long enough for the game to register it, because switching
        // skills calls ReleaseAllSkills() and would pull the key back up first.
        //
        // "Has the cast started" is read off the player's own action flags, NOT off the
        // cast skill's CanUse. CanUse is false for every reason a skill cannot fire -
        // cooldown, no charges, no mana, a pending reload - so gating on it meant that
        // firing a charge-based skill (a grenade) parked the whole rotation for up to a
        // second and a half waiting for that charge to come back, while other skills that
        // were ready the entire time never got evaluated.
        private string _activeCastSkill;
        private bool _animationStarted;
        private long _pressTimestamp;

        // Every press is recorded in the cast tracker straight away (the recast guards need that
        // at once: without it Volcano was pressed four times in 0.6 s), but provisionally. Each
        // press is also kept as a "pending" entry until the actor shows the cast began - which,
        // when the character is still animating something else, can be well after the press, and
        // the game still runs it (a queued press survives the key coming up). If a cast never
        // shows within PENDING_CONFIRM_MS the record is retracted, so a press that did nothing
        // stops blocking its own retry.
        private class PendingCast
        {
            public string Skill;
            public Entity Aim;
            public long PressMs;
            public int BaseStage;
            public bool ActingAtPress;
            public CastTracker.CastToken Token;
            // Counted as a trap thrown in stealth (StealthTrapCounter); undone if it never casts.
            public bool StealthTrapCounted;
            // Set when another press of the same skill took the cast now running: this one
            // can only be confirmed by a cast that begins after that one.
            public bool AwaitingNextCast;
        }
        private readonly List<PendingCast> _pending = new();
        private const long PENDING_CONFIRM_MS = 1200;

        // How long each skill took to start after its press (late starts included), newest last.
        // The rotation holds a pressed key for ~125% of the 75th percentile of these before it
        // moves on: Volcano and Frost Bomb start in ~100 ms, Contagion and Essence Drain in
        // ~200-450 ms.
        private readonly Dictionary<string, List<long>> _startLatencies = new();
        private const long DEFAULT_START_WAIT_MS = 250;
        private const long MIN_START_WAIT_MS = 150;
        private const long MAX_START_WAIT_MS = 700;

        // Phase 1 ceiling: how long to let a press prove itself before assuming it did not
        // take and going back to the rules. This is input-registration latency (a few frames
        // plus the action appearing in Actor.Action), not animation length. It used to be
        // 100 ms and was spent unconditionally after every single cast, which capped the
        // rotation at ~9 actions/second on skills whose CanUse never dropped.
        private const long ANIMATION_START_WAIT_MS = 40;

        // Phase 2 ceiling: waiting for an observed animation to finish. Sized to cover one
        // slow cast, not a run of auto-repeats; past this the rotation is handed back so a
        // higher-priority rule can preempt. Raise it if a genuinely slow skill is being cut
        // off mid-animation, lower it for snappier priority switching.
        private const long CAST_ANIMATION_MAX_MS = 400;

        // Both phases are bounded above, so the longest a cast can hold the rotation is
        // CAST_ANIMATION_MAX_MS. There is deliberately no separate wedge timeout any more -
        // the old one existed because gating on CanUse could park the routine indefinitely,
        // and nothing here can do that.

        // Active rules for the current tick, built once in GetTarget() and reused by
        // ExecuteCombatTick(). Sorted by descending priority at build time.
        private readonly List<SkillRule> _activeRules = new();
        // The Can Interrupt subset of _activeRules, same order. Evaluated while a cast is running.
        private readonly List<SkillRule> _interruptRules = new();

        // Reused across candidates during the targeting weight pass so the bonus lambda
        // does not allocate a RuleState per entity per tick.
        private RuleState _bonusState;

        // The skill name whose key is currently held down.
        // When the same skill wins two consecutive ticks, we skip ReleaseAllSkills()
        // so channeling skills are never interrupted by the tick cycle.
        private string _heldSkill;

        // Channel animations that keep running for a moment after their key is released. Oil Barrage
        // is "ElectricSpit": the pulse in progress still fires, and it fires at wherever the cursor is
        // by then. Moving the cursor to the next skill's target straight away sent that last pulse to
        // a different zone, so after releasing such a channel the routine does nothing until the
        // animation is over (or WIND_DOWN_MAX_MS passes).
        private static readonly string[] ChannelActions = { "ElectricSpit", "WyvernFlameBreath" };
        private const long WIND_DOWN_MAX_MS = 2000;
        private long _windDownUntilMs;

        // After a ReleaseAtAnimationStage release, the strike is still playing out. The routine
        // waits for the animation to end (or this long) before pressing anything else.
        private const long RELEASE_FOLLOW_THROUGH_MAX_MS = 1000;
        private long _releaseWaitUntilMs;

        // True while a ReleaseAtAnimationStage skill is charging toward its release stage.
        private bool _heldCharging;

        // Priority of the rule that pressed the skill now casting or held. An interrupt must
        // come from a strictly higher-priority rule.
        private int _pressPriority = int.MinValue;
        private SkillRule _pressRule;

        // While a timing-window skill charges, the rule loop is skipped, so the cursor would stay
        // where it was at the press and the strike would land where the monster used to be.
        // Follow the locked aim (or the current target if that one is gone) every tick instead.
        private void KeepCursorOnHeldAim()
        {
            try
            {
                if (_pressRule?.NoAim.Value == true) return;
                var aim = _lockAim != null && IsAimUsable(_lockAim) ? _lockAim : _combatContext?.LogicalTarget;
                if (aim == null) return;
                var screen = GameController.IngameState.Camera.WorldToScreen(AimWorldPos(aim, _pressRule, _heldSkill, out _));
                if (screen == Vector2.Zero) return;
                var pos = _pressRule != null ? ApplyAimOffset(screen, _pressRule) : screen;
                MoveCursor(pos + AimSpread(aim, CombatAgent.Instance.Settings.Combat.CombatRange.Value));
            }
            catch { }
        }

        // A charge-and-release skill (Snipe) pressed while another animation is still running can be
        // swallowed by the game: the key stays down in the plugin, but the character never starts
        // charging. The rotation then keeps "continuing" that skill forever and a fresh key-down never
        // comes - the skill looks stuck and a manual press does nothing either. If such a held skill
        // has not become the player's action and the player has been doing nothing for a moment, let
        // go of the key so the next tick presses it again from scratch.
        private long _heldNewSinceMs;
        private long _heldIdleSinceMs;
        private const long STALE_HELD_MIN_AGE_MS = 700;
        private const long STALE_HELD_IDLE_MS = 400;

        private bool HasReleaseRule(string skillName)
        {
            foreach (var r in _activeRules)
            {
                if (!r.Enabled.Value) continue;
                bool byBuff = r.ReleaseAtBuffCharges.Value > 0 && !string.IsNullOrWhiteSpace(r.ReleaseBuff.Value);
                if (!byBuff && r.ReleaseAtAnimationStage.Value <= 0) continue;
                if (r.GetSkillNames().Contains(skillName)) return true;
            }
            return false;
        }

        private bool ReleaseStaleHeldCharge(global::CombatAgent.Features.Recording.CombatRecorder recorder)
        {
            if (_heldSkill == null || !HasReleaseRule(_heldSkill)) { _heldIdleSinceMs = 0; return false; }

            long now = Environment.TickCount64;
            if (IsPlayerUsingAbility()) { _heldIdleSinceMs = 0; return false; }
            if (_heldIdleSinceMs == 0) _heldIdleSinceMs = now;
            if (now - _heldIdleSinceMs < STALE_HELD_IDLE_MS || now - _heldNewSinceMs < STALE_HELD_MIN_AGE_MS)
                return false;

            recorder?.Event("held_stale_release", new { skill = _heldSkill, heldMs = now - _heldNewSinceMs, idleMs = now - _heldIdleSinceMs });
            SkillHandler.ReleaseAllSkills();
            _heldSkill = null;
            _activeCastSkill = null;
            _animationStarted = false;
            _heldCharging = false;
            _heldIdleSinceMs = 0;
            return true;
        }

        // Releases the held key when the held skill's rule has ReleaseAtAnimationStage set and the
        // player's animation stage has reached it. Returns true when it released.
        private bool TryReleaseAtAnimationStage(global::CombatAgent.Features.Recording.CombatRecorder recorder)
        {
            _heldCharging = false;
            if (_heldSkill == null || _activeRules == null) return false;
            int releaseStage = 0;
            string releaseBuff = null;
            foreach (var r in _activeRules)
            {
                if (!r.Enabled.Value) continue;
                bool byBuff = r.ReleaseAtBuffCharges.Value > 0 && !string.IsNullOrWhiteSpace(r.ReleaseBuff.Value);
                if (!byBuff && r.ReleaseAtAnimationStage.Value <= 0) continue;
                if (!r.GetSkillNames().Contains(_heldSkill)) continue;
                if (byBuff) { releaseStage = r.ReleaseAtBuffCharges.Value; releaseBuff = r.ReleaseBuff.Value.Trim(); }
                else releaseStage = r.ReleaseAtAnimationStage.Value;
                break;
            }
            if (releaseStage <= 0) return false;

            if (releaseBuff != null)
            {
                // Channels (Volcano): the buff only exists while channelling, so mid-ability is
                // enough to know it belongs to the held skill.
                int charges = PlayerBuffCharges(releaseBuff);
                if (recorder?.Active == true && charges != _lastLoggedAnimStage)
                {
                    _lastLoggedAnimStage = charges;
                    recorder.Event("buff_charges", new { skill = _heldSkill, buff = releaseBuff, charges, releaseStage });
                }
                if (charges < releaseStage)
                {
                    _heldCharging = IsPlayerUsingAbility();
                    return false;
                }
                if (!IsPlayerUsingAbility()) return false;
                _lastLoggedAnimStage = -1;
                SkillHandler.ReleaseAllSkills();
                recorder?.Event("release_at_buff", new { skill = _heldSkill, buff = releaseBuff, charges, releaseStage });
                _heldSkill = null;
                _activeCastSkill = null;
                _animationStarted = false;
                _releaseWaitUntilMs = Environment.TickCount64 + RELEASE_FOLLOW_THROUGH_MAX_MS;
                return true;
            }

            int stage = PlayerAnimationStage();
            if (recorder?.Active == true && stage != _lastLoggedAnimStage)
            {
                _lastLoggedAnimStage = stage;
                recorder.Event("anim_stage", new { skill = _heldSkill, stage, releaseStage, detail = AnimationDebug() });
            }
            // The stage can still be high from the previous attack: only release once the
            // actor's current action really is the held skill ("PerfectStrike 38272").
            bool ownAction = CurrentActionIs(_heldSkill);
            if (stage < releaseStage)
            {
                // Charging toward the window: nothing but a higher-priority Can Interrupt rule
                // may cut it (see castBusy in ExecuteCombatTick).
                _heldCharging = ownAction;
                return false;
            }
            if (!ownAction) return false;
            _lastLoggedAnimStage = -1;

            SkillHandler.ReleaseAllSkills();
            recorder?.Event("release_at_stage", new { skill = _heldSkill, stage, releaseStage });
            _heldSkill = null;
            _activeCastSkill = null;
            _animationStarted = false;
            _releaseWaitUntilMs = Environment.TickCount64 + RELEASE_FOLLOW_THROUGH_MAX_MS;
            return true;
        }

        // The player's AnimationController.CurrentAnimationStage, read the same way ReAgent's
        // State.AnimationStage is (no UsingAbility gate). 0 when unreadable.
        private int PlayerBuffCharges(string buffName)
        {
            try
            {
                var player = GameController?.Player;
                if (player == null || !player.TryGetComponent<Buffs>(out var buffs) || buffs.BuffsList == null) return 0;
                return buffs.BuffsList.FirstOrDefault(b => b?.Name == buffName)?.BuffCharges ?? 0;
            }
            catch { return 0; }
        }

        private int _lastLoggedAnimStage = -1;
        private int PlayerAnimationStage()
        {
            try
            {
                var player = GameController?.Player;
                if (player == null || !player.TryGetComponent<Actor>(out var actor)) return 0;
                return actor.AnimationController?.CurrentAnimationStage ?? 0;
            }
            catch { return 0; }
        }

        // True when the actor is mid-ability and its action type names this skill. The action
        // type drops the "Player" suffix (PerfectStrikePlayer -> "PerfectStrike 38272").
        private bool CurrentActionIs(string skillName)
        {
            try
            {
                var player = GameController?.Player;
                if (player == null || !player.TryGetComponent<Actor>(out var actor)) return false;
                if (!actor.Action.HasFlag(ActionFlags.UsingAbility)) return false;
                var type = actor.CurrentAction?.ActionType.ToString();
                if (string.IsNullOrEmpty(type)) return false;
                var bare = skillName.EndsWith("Player", StringComparison.Ordinal) ? skillName[..^6] : skillName;
                return type.IndexOf(bare, StringComparison.OrdinalIgnoreCase) >= 0;
            }
            catch { return false; }
        }

        // Recorder-only snapshot of the animation state, to see what a timing-window skill does.
        private object AnimationDebug()
        {
            try
            {
                var player = GameController?.Player;
                if (player == null || !player.TryGetComponent<Actor>(out var actor)) return null;
                var ac = actor.AnimationController;
                return new
                {
                    action = actor.Action.ToString(),
                    actionType = actor.CurrentAction?.ActionType.ToString(),
                    progress = ac == null ? -1f : MathF.Round(ac.AnimationProgress, 3),
                    raw = ac == null ? -1f : MathF.Round(ac.RawAnimationProgress, 3),
                    maxRaw = ac == null ? -1f : MathF.Round(ac.MaxRawAnimationProgress, 3),
                };
            }
            catch { return null; }
        }

        // Sticky target: hold the last valid entity for up to TARGET_GRACE_MS so that
        // brief entity-state flickers (IsAlive/IsTargetable between attacks) don't drop
        // combat and trigger EndCombat() between consecutive casts.
        private Entity _lastKnownTarget;
        private long _lastKnownTargetMs;
        private const long TARGET_GRACE_MS = 300;

        public RuleBasedRoutine(GameController gameController)
            : base("RuleBasedRoutine", gameController)
        {
            _lineOfSight = new LineOfSight(gameController);
            var entityScanner = new EntityScanner(gameController, _lineOfSight);
            var priorityCalculator = new PriorityCalculator(gameController);

            _targetSelector = new TargetSelector(
                gameController, entityScanner, priorityCalculator, _lineOfSight);
            _targetSelector.Configure();

            var profilesDir = Path.Combine(CombatAgent.PluginDirectory, "Profiles");

            _profileManager = new ProfileManager(profilesDir);
            _contextBuilder = new CombatContextBuilder(gameController, _targetSelector);
            _ruleEvaluator = new RuleEvaluator();

            // Subscribed once here, not in InitializeSkills(). InitializeSkills runs on
            // every area change, so subscribing there stacked a new handler per zone and
            // every later profile selection replayed ForceSave + LoadProfile once per
            // accumulated handler - synchronous disk I/O on the render thread.
            var rules = CombatAgent.Instance?.Settings?.Rules;
            if (rules != null)
                rules.ActiveProfile.OnValueSelected += OnProfileSelected;
            if (rules != null)
                rules.ReloadProfile.OnPressed += OnReloadProfile;

            EventBus.Instance.Subscribe<RenderEvent>(HandleRender);
        }

        protected override void InitializeSkills()
        {
            try
            {
                SkillHandler.Initialize("routine start / area change");
                RefreshProfileList();

                var rules = CombatAgent.Instance?.Settings?.Rules;
                if (rules != null)
                {
                    // OnValueSelected is wired up in the constructor - see the note there.

                    // Load whatever profile is already selected
                    if (!string.IsNullOrEmpty(rules.ActiveProfile.Value))
                        LoadProfile(rules.ActiveProfile.Value);
                }

                StateCoordinator.SetState(Core.Combat.State.RoutineState.Idle);
            }
            catch (Exception ex)
            {
                LogError($"InitializeSkills: {ex.Message}");
                StateCoordinator.SetError(ex);
            }
        }

        private void OnProfileSelected(string profileName)
        {
            if (!string.IsNullOrEmpty(_loadedProfileName))
                ForceSave();
            LoadProfile(profileName);
        }

        // Reload without saving first, so a profile edited on disk can be pulled in. The dropdown
        // path (OnProfileSelected) saves the menu over the file before loading, which would
        // overwrite exactly the edits being loaded. Also rescans the folder so profile files
        // added since the last area change show up in the dropdown.
        private void OnReloadProfile()
        {
            RefreshProfileList();
            var name = CombatAgent.Instance?.Settings?.Rules?.ActiveProfile?.Value;
            if (!string.IsNullOrEmpty(name))
                LoadProfile(name);
        }

        private void LoadProfile(string name)
        {
            var ruleGroups = CombatAgent.Instance?.Settings?.Rules?.RuleGroups;
            if (ruleGroups == null || string.IsNullOrEmpty(name)) return;
            _lastSavedJson = _profileManager.Load(name, ruleGroups);
            _loadedProfileName = name;
            _diskChangeLogged = false;
            _lastAutoSaveMs = Environment.TickCount64;
        }

        protected override EntityInfo GetTarget()
        {
            AutoSaveIfChanged();

            var skills = SkillHandler.GetAllSkills();

            // Built once per tick. This used to run twice - again inside
            // ExecuteCombatTick - allocating two LINQ lists per tick.
            RebuildActiveRules();

            _combatContext = _contextBuilder.Build(skills);
            if (_combatContext == null) return null;

            // Speed history for Aim Mode "Lead". Sampled every tick so it is warm by the time a
            // Lead rule fires; a lookup per nearby monster.
            MotionPredictor.Sample(_combatContext.NearbyAlive);

            var hasBonusRule = false;
            foreach (var rule in _activeRules)
            {
                if (rule.TargetWeightBonus.Value > 0f) { hasBonusRule = true; break; }
            }

            if (hasBonusRule)
            {
                var rules = _activeRules;
                _bonusState = new RuleState(_combatContext);
                var state = _bonusState;

                _targetSelector.SetRuleWeightBonus(candidate =>
                {
                    float bonus = 0f;
                    state.SetTargetOverride(candidate);
                    foreach (var rule in rules)
                    {
                        if (rule.TargetWeightBonus.Value <= 0f) continue;
                        if (rule.TryEvaluate(state, out bool met) && met)
                            bonus += rule.TargetWeightBonus.Value;
                    }
                    return bonus;
                });
            }

            _targetSelector.Update();
            _targetSelector.SetRuleWeightBonus(null);

            _combatContext.LogicalTarget = _targetSelector.GetCurrentTarget();

            // Sticky-target grace period: if the selector just dropped the target due to a
            // brief entity-state flicker (common between attack animations), keep the last
            // known entity for TARGET_GRACE_MS so EndCombat() isn't triggered mid-rotation.
            if (_combatContext.LogicalTarget == null && _lastKnownTarget != null)
            {
                if (Environment.TickCount64 - _lastKnownTargetMs < TARGET_GRACE_MS)
                {
                    try
                    {
                        if (_lastKnownTarget.IsValid && _lastKnownTarget.IsAlive
                            && !Features.Targeting.EntityInformation.MonsterFilter.CannotBeDamaged(_lastKnownTarget))
                            _combatContext.LogicalTarget = _lastKnownTarget;
                    }
                    catch { }
                }
            }

            if (_combatContext.LogicalTarget != null)
            {
                _lastKnownTarget = _combatContext.LogicalTarget;
                _lastKnownTargetMs = Environment.TickCount64;
            }

            return _combatContext.LogicalTarget != null
                ? new EntityInfo(_combatContext.LogicalTarget, GameController)
                : null;
        }

        protected override void ExecuteCombatTick()
        {
            var recorder = CombatAgent.Instance?.Recorder;
            StealthTrapCounter.Tick(GameController?.Player);
            UpdatePendingCast(recorder);
            if (CurrentTarget == null || _combatContext == null)
            {
                if (recorder?.Active == true) recorder.LogIdle(_combatContext, "no_target", null);
                SkillHandler.ReleaseAllSkills();
                _activeCastSkill = null;
                _animationStarted = false;
                _heldSkill = null;
                return;
            }

            // A weapon swap is on its way: nothing is pressed until the set has changed.
            if (WaitingForSwap(recorder))
                return;

            // Timing-window hold skills (Perfect Strike): release the key the moment the animation
            // reaches the rule's ReleaseAtAnimationStage. Checked before the cast gate below, which
            // would otherwise sit on the held key for up to CAST_ANIMATION_MAX_MS.
            if (TryReleaseAtAnimationStage(recorder))
                return;
            if (ReleaseStaleHeldCharge(recorder))
                return;
            if (_releaseWaitUntilMs != 0)
            {
                // Let the released strike finish instead of cutting it with the next press.
                if (Environment.TickCount64 < _releaseWaitUntilMs && IsPlayerUsingAbility())
                    return;
                _releaseWaitUntilMs = 0;
            }

            // A cast is only allowed to hold the rotation up while it is genuinely still
            // going. Once it is done - or once it turns out the press never took - control
            // falls straight through to the rules below.
            // While busy, only Can Interrupt rules are looked at (Boneshatter on a primed monster
            // should not wait for the current attack to finish).
            // A timing-window skill that is still charging counts as busy too, so a
            // higher-priority ordinary rule (e.g. a totem) does not cut the charge short.
            bool castBusy = (_activeCastSkill != null && !IsFreeToCast()) || _heldCharging;
            if (_heldCharging) KeepCursorOnHeldAim();
            if (castBusy && _interruptRules.Count == 0)
                return;

            // A released channel is still finishing its last pulse: leave the cursor where it is.
            if (_windDownUntilMs != 0)
            {
                if (Environment.TickCount64 < _windDownUntilMs && PlayerChannelAction() != null)
                    return;
                _windDownUntilMs = 0;
            }

            var customModes = CombatAgent.Instance?.Settings?.Rules?.CustomTargetModes?.Content;
            _ruleEvaluator.HeldSkill = _heldSkill;
            _ruleEvaluator.HeldSkillActive = _heldSkill != null && IsPlayerUsingAbility();
            _ruleEvaluator.Trace = recorder?.Active == true ? new List<string>() : null;
            var result = _ruleEvaluator.Evaluate(_combatContext, castBusy ? _interruptRules : _activeRules,
                SkillHandler.GetAllSkills(), customModes);
            var trace = _ruleEvaluator.Trace;
            _ruleEvaluator.Trace = null;

            if (castBusy)
            {
                // Nothing to interrupt with, the interrupter is the skill already running, or it
                // ranks below the rule that pressed that skill (Boneshatter must not cut the
                // Infernal Cry that is meant to come before it).
                var busySkill = _activeCastSkill ?? _heldSkill;
                if (result == null || result.Value.skillName == busySkill
                    || result.Value.rule.Priority.Value <= _pressPriority)
                    return;
                recorder?.Event("interrupt", new { interrupted = busySkill, by = result.Value.skillName,
                    byPriority = result.Value.rule.Priority.Value, interruptedPriority = _pressPriority });
                _heldCharging = false;
            }

            var nextSkill = result?.skillName;

            // The decision is "this skill on this monster", and the monster is fixed HERE, before the
            // cursor moves or any key goes down. See ResolveLockedAim.
            Entity aim = null;
            if (result != null)
            {
                aim = ResolveLockedAim(result.Value, recorder);

                // A press that has not started yet will fire at wherever the cursor is when it
                // does start. Do not send the cursor to a different monster until it has.
                if (HasQueuedCastElsewhere(aim, recorder))
                    return;
            }

            // Only release held keys when switching to a different skill (or no skill).
            // Keeping the same key held across ticks lets channeling skills run uninterrupted.
            if (nextSkill != _heldSkill)
            {
                bool wasChannelling = _heldSkill != null && PlayerChannelAction() != null;
                SkillHandler.ReleaseAllSkills();
                _heldSkill = null;
                if (wasChannelling)
                {
                    _windDownUntilMs = Environment.TickCount64 + WIND_DOWN_MAX_MS;
                    recorder?.Event("channel_wind_down", new { releasedFor = nextSkill });
                    return;
                }
            }

            if (result == null)
            {
                _lockSkill = null; _lockAim = null;
                if (recorder?.Active == true) recorder.LogIdle(_combatContext, "no_rule_matched", trace);
                return;
            }

            // Glory skill whose equipped-set copy lacks glory while the other set's is ready: swap
            // weapon sets first. The cast follows once the swap has gone through.
            if (TryStartGlorySwap(result.Value.skillName, recorder))
                return;

            // No Aim skills (self buffs, novas) are pressed wherever the cursor happens to be.
            bool noAim = result.Value.rule.NoAim.Value;
            var screenPos = noAim ? ExileCore2.Input.MousePosition : Vector2.Zero;
            float leadDist = 0f;
            if (!noAim)
            {
                var aimScreenPos = GameController.IngameState.Camera.WorldToScreen(AimWorldPos(aim, result.Value.rule, result.Value.skillName, out leadDist));
                if (aimScreenPos == Vector2.Zero) return;

                if (result.Value.rule.TargetMode.Value == nameof(TargetMode.BetweenFrozenAndElite))
                {
                    var elite = _combatContext.NearestElite(aim);
                    var eliteScreenPos = elite == null ? Vector2.Zero : GameController.IngameState.Camera.WorldToScreen(AimPoint.WorldPos(elite, result.Value.skillName));
                    if (eliteScreenPos == Vector2.Zero) return;
                    aimScreenPos = (aimScreenPos + eliteScreenPos) / 2f;
                }

                float tolerance = CombatAgent.Instance.Settings.Combat.CombatRange.Value;
                // Clamped here as well as in MoveCursor, so the press checks below compare the
                // cursor with where it was actually allowed to go.
                screenPos = ClampToWindow(ApplyAimOffset(aimScreenPos, result.Value.rule) + AimSpread(aim, tolerance));

                MoveCursor(screenPos);

                if (!IsCursorAt(screenPos, tolerance)) return;

                // Combat Range is a wide tolerance, so a press can go while the cursor still reads
                // far from the monster - recordings showed presses 50-84 px off the body, often where
                // the cursor was left on the previous target. With Confirm Cursor Before Press on,
                // wait for it to read close to the aim point; the move is re-issued each tick, so a
                // stale read catches up. Capped, so a reading that never converges cannot block.
                var mouseSettings = CombatAgent.Instance.Settings.Mouse;
                if (!HumanLikeMouse && mouseSettings.ConfirmCursorBeforePress.Value)
                {
                    if (Vector2.Distance(ExileCore2.Input.MousePosition, screenPos) > mouseSettings.ConfirmCursorPx.Value
                        && _aimConfirmTries < AIM_CONFIRM_MAX_TRIES)
                    {
                        _aimConfirmTries++;
                        return;
                    }
                    _aimConfirmUsed = _aimConfirmTries;
                    _aimConfirmTries = 0;
                }
            }

            var skillName = result.Value.skillName;
            var skill = SkillHandler.GetAllSkills().FirstOrDefault(s => s.Name == skillName);
            if (skill == null) return;
            if (skill.UseClick && HumanLikeMouse && SkillHandler.IsTapPending(skillName)) return;

            // The key is already down when the same skill wins again, i.e. a channel (or any held
            // skill) that is simply still going. That is not a new cast: recording it would keep
            // RecentlyCast() true for as long as the channel runs, and any rule guarded by
            // !RecentlyCast would drop out and let a lower-priority skill cut the channel.
            // Click-mode skills are re-pressed every tick, so each of those is a real cast.
            bool continuing = _heldSkill == skillName && !skill.UseClick;

            CombatRenderer.LastSkillUsed = skillName;
            SkillMonitor.TrackUse(skill);
            SkillHandler.UseSkill(skillName);
            if (!continuing)
            {
                var pc = new PendingCast
                {
                    Skill = skillName,
                    Aim = aim,
                    PressMs = Environment.TickCount64,
                    BaseStage = ActorSkillReader.MaxStage(GameController?.Player, skillName),
                    ActingAtPress = IsPlayerUsingAbility(),
                    Token = _combatContext?.CastTracker?.Record(aim, skillName),
                    StealthTrapCounted = StealthTrapCounter.Press(skillName),
                };
                _pending.Add(pc);
                if (_pending.Count > 8) _pending.RemoveAt(0);
                if (recorder?.Active == true && !noAim)
                    LogAim(recorder, skillName, aim);
                if (recorder?.Active == true && result.Value.rule.IsDecayMode)
                {
                    var ev = DecayModel.Evaluate(aim, _combatContext.NearbyAlive);
                    recorder.Event("decay", new
                    {
                        skill = skillName,
                        rarity = aim.Rarity.ToString(),
                        decay = ev.Decay,
                        neighbours = ev.Overlap,
                        health = ev.Health,
                        burn = ev.Burn,
                        burnPerSec = MathF.Round(ev.BurnPerSec, 1),
                        chaosRes = ev.Resistance,
                        ratio = Math.Round(ev.Ratio, 4),
                        threshold = DecayModel.ThresholdFor(aim.Rarity),
                        diesToBurn = ev.DiesToBurn,
                        blastRadius = MathF.Round(DecayModel.BlastRadius, 1),
                        castRange = DecayModel.CastRange,
                    });
                }
                if (recorder?.Active == true)
                    recorder.Event("press", new
                    {
                        skill = skillName,
                        cursorPx = MathF.Round(Vector2.Distance(ExileCore2.Input.MousePosition, screenPos), 1),
                        aimDist = MathF.Round(Vector2.Distance(GameController.Player.GridPos, aim.GridPos), 1),
                        acting = pc.ActingAtPress,
                        baseStage = pc.BaseStage,
                        waitMs = StartWaitMs(skillName),
                        lead = leadDist > 0f ? MathF.Round(leadDist, 1) : (float?)null,
                        aimSpeed = leadDist > 0f ? MathF.Round(MotionPredictor.Speed(aim), 1) : (float?)null,
                    });
            }
            if (recorder?.Active == true)
            {
                var rr = result.Value.rule;
                recorder.LogDecision(_combatContext, skillName, rr.Priority.Value, rr.Condition.Value,
                    rr.TargetMode.Value, aim, continuing, trace);
            }
            if (!continuing) _heldNewSinceMs = Environment.TickCount64;
            _heldSkill = skillName;
            _activeCastSkill = skillName;
            _pressPriority = result.Value.rule.Priority.Value;
            _pressRule = result.Value.rule;
            _animationStarted = false;
            _pressTimestamp = Environment.TickCount64;
        }

        // Recorder "aim" event: where the cursor really was against the monster's body centre and
        // feet on screen, and how fast the monster moved since the previous press.
        private void LogAim(global::CombatAgent.Features.Recording.CombatRecorder recorder, string skillName, Entity aim)
        {
            try
            {
                var cur = ExileCore2.Input.MousePosition;
                var cam = GameController.IngameState.Camera;
                var center = cam.WorldToScreen(aim.BoundsCenterPos);
                var feet = cam.WorldToScreen(aim.Pos);
                float speed = 0f;
                long nowMs = Environment.TickCount64;
                if (_dbgAimAddr == aim.Address && nowMs > _dbgAimMs)
                    speed = Vector2.Distance(_dbgAimGrid, aim.GridPos) * 1000f / (nowMs - _dbgAimMs);
                _dbgAimAddr = aim.Address; _dbgAimGrid = aim.GridPos; _dbgAimMs = nowMs;
                recorder.Event("aim", new
                {
                    skill = skillName,
                    aimPoint = AimPoint.ModeFor(skillName),
                    cursor = new[] { MathF.Round(cur.X), MathF.Round(cur.Y) },
                    center = new[] { MathF.Round(center.X), MathF.Round(center.Y) },
                    feet = new[] { MathF.Round(feet.X), MathF.Round(feet.Y) },
                    cursorToCenterPx = MathF.Round(Vector2.Distance(cur, center), 1),
                    cursorToFeetPx = MathF.Round(Vector2.Distance(cur, feet), 1),
                    bodyHeightPx = MathF.Round(Vector2.Distance(center, feet), 1),
                    targetSpeedGridPerSec = MathF.Round(speed, 1),
                    aimId = aim.Id,
                    rarity = aim.Rarity.ToString(),
                    lockedAim = _lockAim != null && _lockAim.Address == aim.Address,
                    humanMouse = HumanLikeMouse,
                    confirmTries = _aimConfirmUsed,
                    tolerance = CombatAgent.Instance.Settings.Combat.CombatRange.Value,
                });
            }
            catch { }
        }

        // ---- Glory weapon swap ----
        //
        // Glory skills keep separate glory per weapon set, and the bar casts the equipped set's
        // copy. When only the other set's copy is ready, the swap key is tapped and the rotation
        // waits until WeaponSetIndex shows the new set. A swap that never lands (pressed mid
        // animation, key unbound) times out and blocks further swaps for a moment, so the key is
        // not hammered.
        private int _swapToSet;
        private long _swapPressMs;
        private const long SWAP_TIMEOUT_MS = 800;
        private const long SWAP_RETRY_BLOCK_MS = 2000;

        private bool TryStartGlorySwap(string skillName, global::CombatAgent.Features.Recording.CombatRecorder recorder)
        {
            var combat = CombatAgent.Instance?.Settings?.Combat;
            if (combat?.GloryWeaponSwap?.Value != true) return false;
            long now = Environment.TickCount64;
            if (now < GloryReader.SwapBlockedUntilMs) return false;
            var player = GameController?.Player;
            int target = GloryReader.SwapTargetSet(player, skillName);
            if (target == 0) return false;

            var key = combat.WeaponSwapKey.Value;
            if (key == System.Windows.Forms.Keys.None) return false;

            SkillHandler.ReleaseAllSkills();
            _heldSkill = null;
            SkillHandler.TapKey(key);
            _swapToSet = target;
            _swapPressMs = now;
            recorder?.Event("swap_start", new
            {
                skill = skillName,
                from = GloryReader.ActiveSet(player),
                to = target,
                glory = GloryReader.Describe(player, skillName),
            });
            return true;
        }

        private bool WaitingForSwap(global::CombatAgent.Features.Recording.CombatRecorder recorder)
        {
            if (_swapToSet == 0) return false;
            long now = Environment.TickCount64;
            int set = GloryReader.ActiveSet(GameController?.Player);
            if (set == _swapToSet)
            {
                recorder?.Event("swap_done", new { set, ms = now - _swapPressMs });
                _swapToSet = 0;
                return false;
            }
            if (now - _swapPressMs < SWAP_TIMEOUT_MS) return true;

            recorder?.Event("swap_timeout", new { wanted = _swapToSet, set, ms = now - _swapPressMs });
            GloryReader.SwapBlockedUntilMs = now + SWAP_RETRY_BLOCK_MS;
            _swapToSet = 0;
            return false;
        }

        // ---- Aim lock ----
        //
        // A decision is "skill X on monster Y". Y is locked the moment X is chosen - before the
        // cursor moves and before the key goes down - and stays Y for as long as X keeps being
        // chosen, even if the rule's target mode would pick another monster on a later tick
        // (nearest / most-neighbours / best-cluster orderings flip as monsters move). The lock
        // ends when a different skill wins, Y is no longer usable, or Aim Lock (ms) passes.
        //
        // The debuff-aware combo modes re-validate their pick every tick (the monster has to
        // keep matching "has Essence Drain, no Contagion"), so they are exempt here and get a
        // sticky preference inside CombatContext instead.
        private string _lockSkill;
        private Entity _lockAim;
        private long _lockSinceMs;
        private string _lastHoldKey;
        // Combat > Aim Lock (ms); 3000 was the fixed value before it became a setting.
        private static long AimLockMs => CombatAgent.Instance?.Settings?.Combat?.AimLockMs?.Value ?? 3000;

        // Pre-press cursor confirmation (Mouse > Confirm Cursor Before Press).
        private const int AIM_CONFIRM_MAX_TRIES = 4;
        private int _aimConfirmTries;
        private int _aimConfirmUsed;

        // Recorder "aim" event: the previous press target, for its speed.
        private long _dbgAimAddr;
        private Vector2 _dbgAimGrid;
        private long _dbgAimMs;
        private const long QUEUED_AIM_HOLD_MS = 450;
        private const float QUEUED_AIM_MIN_SPLIT = 8f;   // grid units between the two aim points

        private Entity ResolveLockedAim(
            (SkillRule rule, Entity aimTarget, string skillName) decision,
            global::CombatAgent.Features.Recording.CombatRecorder recorder)
        {
            var picked = decision.aimTarget;
            string skillName = decision.skillName;

            bool strict = Enum.TryParse<TargetMode>(decision.rule.TargetMode.Value, out var tm) && RuleEvaluator.IsStrictMode(tm);
            if (strict)
            {
                _lockSkill = null; _lockAim = null;
                return picked;
            }

            long now = Environment.TickCount64;
            bool lockHolds = _lockSkill == skillName && _lockAim != null
                             && now - _lockSinceMs < AimLockMs && IsAimUsable(_lockAim);
            if (lockHolds)
            {
                if (_lockAim.Address != picked.Address && recorder?.Active == true)
                    recorder.Event("aim_locked", new { skill = skillName, keptPos = _lockAim.GridPos, wouldHavePos = picked.GridPos });
                return _lockAim;
            }

            _lockSkill = skillName;
            _lockAim = picked;
            _lockSinceMs = now;
            return picked;
        }

        private bool IsAimUsable(Entity e)
        {
            try
            {
                var player = GameController?.Player;
                return e != null && e.IsValid && e.IsAlive && e.IsTargetable && player != null
                       && !Features.Targeting.EntityInformation.MonsterFilter.CannotBeDamaged(e)
                       && Vector2.Distance(player.GridPos, e.GridPos) <= 80f;
            }
            catch { return false; }
        }

        // True when an earlier press is still waiting to start and was aimed at a clearly
        // different spot. The game runs a queued press at the cursor position of the moment it
        // starts, so moving the cursor now would send that cast to the new monster.
        private bool HasQueuedCastElsewhere(Entity aim, global::CombatAgent.Features.Recording.CombatRecorder recorder)
        {
            if (aim == null || _pending.Count == 0) return false;
            long now = Environment.TickCount64;
            foreach (var p in _pending)
            {
                if (now - p.PressMs >= QUEUED_AIM_HOLD_MS || p.Aim == null) continue;
                try
                {
                    if (p.Aim.Address == aim.Address) continue;
                    if (Vector2.Distance(p.Aim.GridPos, aim.GridPos) <= QUEUED_AIM_MIN_SPLIT) continue;
                }
                catch { continue; }

                string key = p.Skill + "@" + p.PressMs;
                if (recorder?.Active == true && key != _lastHoldKey)
                    recorder.Event("cursor_hold", new { waitingSkill = p.Skill, ageMs = now - p.PressMs });
                _lastHoldKey = key;
                return true;
            }
            return false;
        }

        // Per-skill grace period for a press to turn into a cast: 125% of the 75th-percentile
        // start latency seen so far, within sane bounds. The default applies until three starts
        // have been seen.
        private long StartWaitMs(string skillName)
        {
            if (skillName == null || !_startLatencies.TryGetValue(skillName, out var l) || l.Count < 3)
                return DEFAULT_START_WAIT_MS;
            var sorted = l.OrderBy(x => x).ToList();
            long p75 = sorted[(int)(sorted.Count * 0.75)];
            return Math.Clamp((long)(p75 * 1.25), MIN_START_WAIT_MS, MAX_START_WAIT_MS);
        }

        // Settles every pending press each tick: confirmed once the actor shows that skill's cast
        // began (however late), retracted from the cast tracker if it never does within
        // PENDING_CONFIRM_MS. Confirmed latencies feed StartWaitMs.
        private void UpdatePendingCast(global::CombatAgent.Features.Recording.CombatRecorder recorder)
        {
            if (_pending.Count == 0) return;
            long now = Environment.TickCount64;
            var player = GameController?.Player;
            bool acting = IsPlayerUsingAbility();

            // Newest first: one cast confirms one press per skill. An older press of the same
            // skill was usually lost, and counting it would report e.g. two walls for one.
            for (int i = _pending.Count - 1; i >= 0; i--)
            {
                var p = _pending[i];
                long waited = now - p.PressMs;

                // Stage must have risen above where it stood at the press: Orb of Storms sits above
                // stage 2 for as long as an orb is out, so "stage >= 3" alone would always pass.
                int stage = ActorSkillReader.MaxStage(player, p.Skill);
                if (p.AwaitingNextCast && (stage < 3 || !acting))
                {
                    p.AwaitingNextCast = false;
                    p.BaseStage = stage;
                    p.ActingAtPress = acting;
                }
                bool started = !p.AwaitingNextCast
                               && ((stage >= 3 && stage > p.BaseStage) || (!p.ActingAtPress && acting));

                if (started)
                {
                    if (!_startLatencies.TryGetValue(p.Skill, out var l))
                        _startLatencies[p.Skill] = l = new List<long>();
                    l.Add(waited);
                    if (l.Count > 12) l.RemoveAt(0);
                    if (recorder?.Active == true)
                        recorder.Event("cast_start", new { skill = p.Skill, latencyMs = waited, stage, actingAtPress = p.ActingAtPress });
                    _combatContext?.CastTracker?.Confirm(p.Token);
                    for (int j = 0; j < i; j++)
                        if (_pending[j].Skill == p.Skill) _pending[j].AwaitingNextCast = true;
                    _pending.RemoveAt(i);
                    continue;
                }

                if (waited > PENDING_CONFIRM_MS)
                {
                    // Long-stale entries (combat paused for a while) are just discarded; a recent
                    // one that never produced a cast is undone so it stops blocking its retry.
                    if (waited < 5000)
                    {
                        _combatContext?.CastTracker?.Retract(p.Token);
                        if (p.StealthTrapCounted) StealthTrapCounter.Undo();
                    }
                    if (recorder?.Active == true)
                        recorder.Event("cast_never_started", new
                        {
                            skill = p.Skill,
                            waitedMs = waited,
                            stage,
                            acting,
                            moving = IsPlayerMoving(),
                            actingAtPress = p.ActingAtPress,
                        });
                    _pending.RemoveAt(i);
                }
            }
        }

        private bool IsPlayerMoving()
        {
            try { return GameController?.Player != null && GameController.Player.TryGetComponent<Actor>(out var a) && a.isMoving; }
            catch { return false; }
        }

        // Advances the cast state machine and reports whether the routine may pick a skill
        // this tick. Clears _activeCastSkill on every path that returns true, so a caller
        // that gets true is free to evaluate the rules and press a key.
        //
        // Only ever consults the *player's* action state, never the cast skill's CanUse -
        // see the note on _activeCastSkill for why that distinction is the whole point.
        private bool IsFreeToCast()
        {
            var elapsed = Environment.TickCount64 - _pressTimestamp;
            var acting = IsPlayerUsingAbility();

            if (!_animationStarted)
            {
                // The press landed - hand the animation the rest of its time.
                if (acting)
                {
                    _animationStarted = true;
                    return false;
                }

                // Nothing happening yet. Give the keypress a few frames to register.
                if (elapsed < StartWaitMs(_activeCastSkill))
                    return false;

                // It never took (skill went on cooldown, target moved out of range, the
                // key was swallowed). Re-evaluate instead of sitting on it.
                _activeCastSkill = null;
                return true;
            }

            // Animation was observed to start; wait for it to end - but only for about as
            // long as one animation can plausibly take.
            //
            // The key stays held down between ticks (see _heldSkill), so the game
            // auto-repeats the skill and UsingAbility can stay set continuously for as long
            // as the rotation keeps picking it. Waiting on the flag alone would sit here for
            // the whole repeat streak and a higher-priority rule could not preempt. The
            // character is attacking the whole time, so that is not dead air - but it is a
            // stall in reaction time, and it is the same shape of mistake as gating on
            // CanUse was.
            if (acting && elapsed < CAST_ANIMATION_MAX_MS)
                return false;

            _activeCastSkill = null;
            _animationStarted = false;
            return true;
        }

        // True while the player is mid-ability. Failing closed (false) on any read problem
        // is deliberate: it degrades the whole machine to a flat ANIMATION_START_WAIT_MS
        // pause between casts rather than holding the rotation on a flag it cannot read.
        // The ChannelActions entry the player is currently performing, or null.
        private string PlayerChannelAction()
        {
            try
            {
                var player = GameController?.Player;
                if (player == null || !player.TryGetComponent<Actor>(out var actor)) return null;
                if (!actor.Action.HasFlag(ActionFlags.UsingAbility)) return null;
                var type = actor.CurrentAction?.ActionType.ToString();
                if (type == null) return null;
                foreach (var name in ChannelActions)
                    if (type.IndexOf(name, StringComparison.OrdinalIgnoreCase) >= 0) return name;
            }
            catch { }
            return null;
        }

        private bool IsPlayerUsingAbility()
        {
            try
            {
                var player = GameController?.Player;
                if (player == null) return false;
                if (!player.TryGetComponent<Actor>(out var actor)) return false;
                return actor.Action.HasFlag(ActionFlags.UsingAbility);
            }
            catch { return false; }
        }

        // World position to put the cursor on for this rule. Aim Mode "Entity" (default): the
        // monster itself, as before. "Lead": where its pathing takes it by the time the skill
        // arrives. Arrival = Aim Delay + distance / Travel Speed; the distance depends on the
        // predicted point, so it is solved by a few fixed-point steps. `lead` is the grid
        // distance between the monster and the aim point (0 = aimed on the monster).
        // The point on the monster (feet or body centre) follows the skill's Aim Point; a lead
        // shifts that point along the ground and keeps its height.
        private Vector3 AimWorldPos(Entity aim, SkillRule rule, string skillName, out float lead)
        {
            lead = 0f;
            var world = AimPoint.WorldPos(aim, skillName);
            if (rule == null || !rule.LeadsTarget) return world;

            try
            {
                var player = GameController.Player;
                if (player == null) return world;

                var playerGrid = player.GridPos;
                var grid = aim.GridPos;
                float delay = rule.AimDelayMs.Value / 1000f;
                float speed = rule.TravelSpeed.Value;
                float maxLead = rule.MaxLead.Value;

                var predicted = grid;
                for (int i = 0; i < 3; i++)
                {
                    float t = delay + (speed > 0f ? Vector2.Distance(playerGrid, predicted) / speed : 0f);
                    predicted = MotionPredictor.Predict(aim, t, maxLead);
                }

                lead = Vector2.Distance(grid, predicted);
                if (lead < 0.5f) { lead = 0f; return world; }

                // Shift the monster's world position by the grid offset; keeps its height (Z).
                var offset = (predicted - grid) * GRID_TO_WORLD;
                return world + new Vector3(offset.X, offset.Y, 0f);
            }
            catch { lead = 0f; return world; }
        }

        private const float GRID_TO_WORLD = 250f / 23f;

        // Shifts the aim point along the player->target screen line for skills that should land
        // short of the target - thrown grenades, which travel past whatever the cursor sits on.
        // AimLerp picks a point on that line, AimPullback then steps back toward the player,
        // clamping at the player rather than overshooting past them.
        //
        // The convergence check in ExecuteCombatTick measures against the point returned here,
        // not against the target, so a large offset does not suppress its own cast.
        private Vector2 ApplyAimOffset(Vector2 targetScreenPos, SkillRule rule)
        {
            float lerp = rule.AimLerp.Value;
            float pullback = rule.AimPullback.Value;

            if (lerp >= 1f && pullback <= 0f) return targetScreenPos;

            var player = GameController.Player;
            if (player == null) return targetScreenPos;

            var playerScreenPos = GameController.IngameState.Camera.WorldToScreen(player.Pos);
            if (playerScreenPos == Vector2.Zero) return targetScreenPos;

            var pos = Vector2.Lerp(playerScreenPos, targetScreenPos, lerp);
            if (pullback <= 0f) return pos;

            var toPlayer = playerScreenPos - pos;
            float distToPlayer = toPlayer.Length();
            if (distToPlayer <= 0.01f) return pos;

            return pullback >= distToPlayer
                ? playerScreenPos
                : pos + (toPlayer / distToPlayer) * pullback;
        }

        // ---- profile management ----

        private void RefreshProfileList()
        {
            var rules = CombatAgent.Instance?.Settings?.Rules;
            if (rules == null) return;

            var names = _profileManager.GetProfileNames();
            rules.ActiveProfile.Values = names;

            if (!names.Contains(rules.ActiveProfile.Value))
                rules.ActiveProfile.Value = names.FirstOrDefault() ?? string.Empty;
        }

        private void AutoSaveIfChanged()
        {
            if (string.IsNullOrEmpty(_loadedProfileName)) return;
            if (Environment.TickCount64 - _lastAutoSaveMs < AUTO_SAVE_INTERVAL_MS) return;

            _lastAutoSaveMs = Environment.TickCount64;

            var ruleGroups = CombatAgent.Instance?.Settings?.Rules?.RuleGroups;
            if (ruleGroups == null) return;

            var current = _profileManager.Serialize(_loadedProfileName, ruleGroups);
            if (current == _lastSavedJson) return;
            if (DiskChangedSinceLoad()) return;

            _lastSavedJson = _profileManager.Save(_loadedProfileName, ruleGroups);
        }

        // True when the profile file no longer matches what was loaded or last written - i.e. it
        // was edited outside the menu. Saving then would silently overwrite that edit with the
        // (older) menu contents, on every auto-save, profile switch and plugin reload. So the
        // save is skipped; the "Reload Profile From Disk" button pulls the file in.
        private bool _diskChangeLogged;

        private bool DiskChangedSinceLoad()
        {
            if (string.IsNullOrEmpty(_loadedProfileName) || _lastSavedJson == null) return false;

            var disk = _profileManager.ReadRaw(_loadedProfileName);
            if (disk == null || disk == _lastSavedJson)
            {
                _diskChangeLogged = false;
                return false;
            }

            if (!_diskChangeLogged)
            {
                _diskChangeLogged = true;
                DebugWindow.LogMsg($"[RuleBasedRoutine] \"{_loadedProfileName}\" changed on disk; not overwriting it with the menu. Use Reload Profile From Disk to load it.");
            }
            return true;
        }

        private void ForceSave()
        {
            var ruleGroups = CombatAgent.Instance?.Settings?.Rules?.RuleGroups;
            if (ruleGroups == null || string.IsNullOrEmpty(_loadedProfileName)) return;
            if (DiskChangedSinceLoad()) return;
            _lastSavedJson = _profileManager.Save(_loadedProfileName, ruleGroups);
        }

        // ---- helpers ----

        // Rebuilds _activeRules for this tick, sorted by descending priority so that
        // RuleEvaluator does not have to sort on every evaluation.
        private void RebuildActiveRules()
        {
            _activeRules.Clear();

            var groups = CombatAgent.Instance?.Settings?.Rules?.RuleGroups;
            if (groups == null) return;

            foreach (var group in groups.Content)
            {
                if (!group.Enabled.Value) continue;

                var locationFilter = group.LocationFilter.Value;
                if (!string.IsNullOrEmpty(locationFilter) &&
                    _currentAreaName?.Contains(locationFilter, StringComparison.OrdinalIgnoreCase) != true)
                    continue;

                foreach (var rule in group.Rules.Content)
                {
                    if (rule.Enabled.Value) _activeRules.Add(rule);
                }
            }

            _activeRules.Sort((a, b) => b.Priority.Value.CompareTo(a.Priority.Value));

            _interruptRules.Clear();
            foreach (var rule in _activeRules)
                if (rule.CanInterrupt.Value) _interruptRules.Add(rule);
        }

        private void HandleRender(RenderEvent evt)
        {
            if (!CombatAgent.Instance.Settings.Render.EnableRendering) return;
            try { CombatRenderer.Render(evt.Graphics, CurrentTarget, StateCoordinator.CurrentState); }
            catch (Exception ex) { LogError($"Render: {ex.Message}"); }
        }

        protected override void HandleAreaChange(AreaChangeEvent evt)
        {
            ForceSave(); // flush any pending edits before base.HandleAreaChange reloads from disk
            _currentAreaName = evt?.NewArea?.Name;
            _targetSelector?.Clear();
            _contextBuilder.ClearCastHistory();
            MotionPredictor.Clear();
            _lastKnownTarget = null;
            _heldSkill = null;
            _swapToSet = 0;
            _activeCastSkill = null;
            _animationStarted = false;
            _activeRules.Clear();
            _interruptRules.Clear();
            StateCoordinator.Reset();
            _combatContext = null;
            base.HandleAreaChange(evt);
        }

        public override void Stop()
        {
            // Cast state is tick-local; leaving it set across a stop was another way for
            // the routine to come back wedged.
            _activeCastSkill = null;
            _animationStarted = false;
            _heldSkill = null;
            _swapToSet = 0;
            base.Stop();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                ForceSave();
                var rules = CombatAgent.Instance?.Settings?.Rules;
                if (rules != null)
                    rules.ActiveProfile.OnValueSelected -= OnProfileSelected;
                if (rules != null)
                    rules.ReloadProfile.OnPressed -= OnReloadProfile;
                EventBus.Instance.Unsubscribe<RenderEvent>(HandleRender);
                _targetSelector?.Clear();
            }
            base.Dispose(disposing);
        }
    }
}
