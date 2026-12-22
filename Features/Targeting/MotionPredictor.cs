using ExileCore2.PoEMemory.Components;
using ExileCore2.PoEMemory.MemoryObjects;
using System;
using System.Collections.Generic;
using System.Numerics;

namespace CombatAgent.Features.Targeting
{
    // Predicts where a monster will be a short time from now, for rules with Aim Mode "Lead".
    //
    // The *path* comes from the monster's Pathfinding component: whether it is moving at all,
    // the next point it walks to and where it wants to end up. That knows about turns and stops
    // before they happen, which a plain velocity extrapolation cannot.
    //
    // Pathfinding does not say how *fast* the monster walks, so the speed is measured: each
    // tick the position of every nearby monster is sampled and a smoothed velocity kept. That
    // velocity is also the fallback direction for monsters without a usable Pathfinding read.
    //
    // All positions are grid units. Cost: one dictionary update per nearby monster per tick,
    // plus a few component reads for the one monster actually being aimed at.
    public static class MotionPredictor
    {
        private sealed class Track
        {
            public Vector2 Pos;
            public long Ms;
            public Vector2 Vel;      // smoothed, grid units / second
            public long SeenMs;
        }

        private static readonly Dictionary<long, Track> Tracks = new();
        private static readonly List<long> Stale = new();

        private const long MIN_SAMPLE_MS = 30;       // shorter steps are mostly read noise
        private const long MAX_SAMPLE_MS = 400;      // longer gaps: restart, do not average across
        private const float SMOOTHING = 0.35f;       // weight of the newest step in the average
        private const float MAX_PLAUSIBLE_SPEED = 250f; // grid/s; above this it was a teleport/blink
        private const float MAX_WAYPOINT_DIST = 200f;   // grid; farther "waypoints" are junk reads
        private const long FORGET_MS = 3000;

        // Call once per tick with the monsters near the player.
        public static void Sample(IReadOnlyList<Entity> entities)
        {
            if (entities == null) return;
            long now = Environment.TickCount64;

            foreach (var e in entities)
            {
                if (e == null) continue;
                Vector2 pos;
                try { pos = e.GridPos; } catch { continue; }
                if (pos == Vector2.Zero) continue;

                if (!Tracks.TryGetValue(e.Address, out var t))
                {
                    Tracks[e.Address] = new Track { Pos = pos, Ms = now, SeenMs = now };
                    continue;
                }
                t.SeenMs = now;

                long dt = now - t.Ms;
                if (dt < MIN_SAMPLE_MS) continue;
                if (dt > MAX_SAMPLE_MS)
                {
                    t.Pos = pos; t.Ms = now; t.Vel = Vector2.Zero;
                    continue;
                }

                var step = (pos - t.Pos) / (dt / 1000f);
                t.Pos = pos; t.Ms = now;
                if (step.Length() > MAX_PLAUSIBLE_SPEED) { t.Vel = Vector2.Zero; continue; }
                t.Vel = Vector2.Lerp(t.Vel, step, SMOOTHING);
            }

            if (Tracks.Count > 64)
            {
                Stale.Clear();
                foreach (var kv in Tracks)
                    if (now - kv.Value.SeenMs > FORGET_MS) Stale.Add(kv.Key);
                foreach (var k in Stale) Tracks.Remove(k);
            }
        }

        public static void Clear() => Tracks.Clear();

        // Measured speed in grid units per second (0 when unknown).
        public static float Speed(Entity e) =>
            e != null && Tracks.TryGetValue(e.Address, out var t) ? t.Vel.Length() : 0f;

        // Where `e` will be after `seconds`, never more than `maxLead` grid units from where it is.
        public static Vector2 Predict(Entity e, float seconds, float maxLead)
        {
            var pos = e.GridPos;
            if (seconds <= 0f || maxLead <= 0f) return pos;
            if (!Tracks.TryGetValue(e.Address, out var track)) return pos;

            float speed = track.Vel.Length();
            float travel = MathF.Min(speed * seconds, maxLead);
            if (travel < 0.5f) return pos;

            if (TryReadPath(e, pos, out var next, out var final, out bool moving))
            {
                // The game says it is standing (attacking, idle): no lead, whatever the
                // velocity history says about the last few ticks.
                if (!moving) return pos;
                return WalkPath(pos, next, final, travel);
            }

            // No path read: straight-line extrapolation of the measured velocity.
            return pos + Vector2.Normalize(track.Vel) * travel;
        }

        // Next waypoint and final destination from the Pathfinding component. Either may be
        // missing (returned as `pos`); returns false when the component cannot be read at all.
        private static bool TryReadPath(Entity e, Vector2 pos, out Vector2 next, out Vector2 final, out bool moving)
        {
            next = final = pos;
            moving = false;
            try
            {
                if (!e.TryGetComponent<Pathfinding>(out var pf) || pf == null) return false;
                moving = pf.IsMoving;
                var n = pf.TargetMovePos;
                var w = pf.WantMoveToPosition;
                next  = Plausible(pos, new Vector2(n.X, n.Y)) ? new Vector2(n.X, n.Y) : pos;
                final = Plausible(pos, new Vector2(w.X, w.Y)) ? new Vector2(w.X, w.Y) : pos;
                if (next == pos && final == pos) moving = false;
                return true;
            }
            catch { return false; }
        }

        private static bool Plausible(Vector2 pos, Vector2 p) =>
            p != Vector2.Zero && Vector2.Distance(pos, p) <= MAX_WAYPOINT_DIST;

        // Moves `travel` grid units along pos -> next -> final, stopping at final.
        private static Vector2 WalkPath(Vector2 pos, Vector2 next, Vector2 final, float travel)
        {
            Span<Vector2> pts = stackalloc Vector2[2] { next, final };
            var cur = pos;
            foreach (var p in pts)
            {
                float d = Vector2.Distance(cur, p);
                if (d < 0.01f) continue;
                if (travel <= d) return cur + (p - cur) / d * travel;
                travel -= d;
                cur = p;
            }
            return cur;
        }
    }
}
