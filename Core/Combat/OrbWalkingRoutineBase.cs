using System;
using System.Numerics;
using ExileCore2;
using CombatAgent.Core.Combat.State;
using CombatAgent.Core.Events;
using CombatAgent.Core.Events.Events;
using CombatAgent.Features.Targeting.EntityInformation;

namespace CombatAgent.Core.Combat
{
    public abstract class OrbWalkingRoutineBase : RoutineBase
    {
        private const string MOVE_SKILL_NAME = "Move";
        private Vector2 _preTargetMousePosition;
        private bool _inCombat;
        private long _lastBarRefreshMs;

        protected OrbWalkingRoutineBase(string name, GameController gameController)
            : base(name, gameController)
        {
        }

        protected override void HandleTick(TickEvent evt)
        {
            if (!CanExecute || IsDisposed) return;

            // Release any click-mode key whose press window has elapsed.
            SkillHandler.ProcessPendingInput();
            RefreshSkillBarPeriodically(evt.IsActive);

            // Slots can swap their skill at runtime (crossbow ammo: the same slots become
            // PermafrostBoltsPlayer or FragmentationRoundsPlayer). Re-read the bar ~10x/s so
            // SkillEquipped(...) and the key table follow it.
            if (evt.IsActive && Environment.TickCount64 - _lastBarRefreshMs >= 100)
            {
                _lastBarRefreshMs = Environment.TickCount64;
                try { RefreshSkills(); } catch { }
            }

            try
            {
                if (evt.IsActive)
                {
                    OnTickActive();
                }
                else
                {
                    Stop();
                }
            }
            catch (Exception ex)
            {
                LogError($"Error handling tick: {ex.Message}");
                Stop();
                StateCoordinator.SetError(ex);
            }
        }

        protected override void OnTickActive()
        {
            if (!CanExecute)
            {
                Stop();
                return;
            }

            try
            {
                var target = GetTarget();

                if (target?.Entity?.Address != CurrentTarget?.Entity?.Address)
                {
                    EventBus.Instance.Publish(new TargetChangedEvent
                    {
                        OldTarget = CurrentTarget,
                        NewTarget = target
                    });

                    CurrentTarget = target;

                    if (CurrentTarget != null && !_inCombat)
                    {
                        BeginCombat();
                    }
                    else if (CurrentTarget == null && _inCombat)
                    {
                        EndCombat();
                    }
                }

                if (_inCombat && CurrentTarget != null)
                {
                    StateCoordinator.SetState(RoutineState.Active);
                    ExecuteCombatTick();
                }
                else
                {
                    StateCoordinator.SetState(RoutineState.Orbwalking);
                    Orbwalk();
                }
            }
            catch (Exception ex)
            {
                LogError($"Error in OnTickActive: {ex.Message}");
                Stop();
                StateCoordinator.SetError(ex);
            }
        }

        protected abstract EntityInfo GetTarget();
        protected abstract void ExecuteCombatTick();

        private void BeginCombat()
        {
            if (!_inCombat)
            {
                _preTargetMousePosition = ExileCore2.Input.MousePosition;
                _inCombat = true;
                SkillHandler.ReleaseAllSkills();
            }
        }

        private void EndCombat()
        {
            if (_inCombat)
            {
                RestoreCursor();
                _inCombat = false;
                SkillHandler.ReleaseAllSkills();
            }
        }

        // Off: back to the exact pixel the cursor left from, as before. Human-like: roughly there.
        // Never skipped: out of combat the Move skill walks toward the cursor, so leaving it on the
        // last monster would change where the character walks.
        private const float RESTORE_SPREAD_PX = 15f;

        private void RestoreCursor()
        {
            if (!HumanLikeMouse)
            {
                MoveCursor(_preTargetMousePosition);
                return;
            }

            var rng = Random.Shared;
            var angle = (float)(rng.NextDouble() * Math.PI * 2);
            var radius = (float)rng.NextDouble() * RESTORE_SPREAD_PX;
            MoveCursor(_preTargetMousePosition + new Vector2(MathF.Cos(angle), MathF.Sin(angle)) * radius);
        }

        private void Orbwalk()
        {
            if (!_inCombat)
            {
                SkillHandler.UseSkill(MOVE_SKILL_NAME, true);
            }
        }

        public override void Stop()
        {
            if (_inCombat)
            {
                EndCombat();
            }
            SkillHandler.ReleaseAllSkills();
            base.Stop();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                Stop();
            }
            base.Dispose(disposing);
        }
    }
}