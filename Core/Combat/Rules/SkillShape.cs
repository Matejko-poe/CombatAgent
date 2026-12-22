using ExileCore2.PoEMemory.MemoryObjects;
using ExileCore2.Shared.Enums;
using System;
using System.Collections.Generic;
using System.Numerics;

namespace CombatAgent.Core.Combat.Rules
{
    // Footprint of a skill, in grid units. Used to pick the aim point that hits the most monsters.
    public enum SkillShape
    {
        None,          // No footprint: target modes behave exactly as before
        Line,          // Rectangle from the player toward the aim: Length x Width
        Cone,          // Sector from the player toward the aim: Length reach, Angle full spread
        CircleSelf,    // Circle around the player: Radius (aim direction is irrelevant)
        CircleTarget,  // Circle around the aim point: Radius, aim must be within Length of the player (0 = unlimited)
        CircleAhead,   // Circle of Radius whose centre is exactly Length from the player in the aim direction (e.g. Frozen Locus)
    }

    // Plain snapshot of a rule's shape fields so the geometry has no dependency on menu nodes.
    public readonly struct ShapeSpec
    {
        public SkillShape Shape { get; init; }
        public float Length { get; init; }
        public float Width { get; init; }
        public float Angle { get; init; }       // full cone angle in degrees
        public float Radius { get; init; }
        public float EliteWeight { get; init; } // score of a Rare/Unique relative to a White/Magic (1)
    }

    public static class ShapeGeometry
    {
        // Is `point` inside the skill's footprint when cast from `origin` toward `aim`?
        public static bool Contains(in ShapeSpec s, Vector2 origin, Vector2 aim, Vector2 point)
        {
            switch (s.Shape)
            {
                case SkillShape.Line:
                {
                    var dir = aim - origin;
                    float len = dir.Length();
                    if (len < 0.001f) return false;
                    dir /= len;
                    var rel = point - origin;
                    float along = Vector2.Dot(rel, dir);
                    float perp = MathF.Abs(rel.X * dir.Y - rel.Y * dir.X);
                    return along >= 0f && along <= s.Length && perp <= s.Width * 0.5f;
                }
                case SkillShape.Cone:
                {
                    // Radius is accepted as the reach when Length is not set (a sector is defined by its radius).
                    float reach = s.Length > 0f ? s.Length : s.Radius;
                    var dir = aim - origin;
                    float len = dir.Length();
                    if (len < 0.001f) return false;
                    dir /= len;
                    var rel = point - origin;
                    float dist = rel.Length();
                    if (dist < 0.001f) return true;
                    if (dist > reach) return false;
                    float cosHalf = MathF.Cos(s.Angle * 0.5f * MathF.PI / 180f);
                    return Vector2.Dot(rel, dir) / dist >= cosHalf;
                }
                case SkillShape.CircleSelf:
                    return Vector2.DistanceSquared(point, origin) <= s.Radius * s.Radius;
                case SkillShape.CircleTarget:
                    return Vector2.DistanceSquared(point, aim) <= s.Radius * s.Radius;
                case SkillShape.CircleAhead:
                {
                    var dir = aim - origin;
                    float len = dir.Length();
                    if (len < 0.001f) return false;
                    var centre = origin + dir / len * s.Length;
                    return Vector2.DistanceSquared(point, centre) <= s.Radius * s.Radius;
                }
                default:
                    return false;
            }
        }

        // Closed polygon of the footprint in grid space, for drawing. Same geometry as Contains,
        // so what is drawn is exactly what is counted.
        public static List<Vector2> Outline(in ShapeSpec s, Vector2 origin, Vector2 aim, int arcSegments = 40)
        {
            var pts = new List<Vector2>();
            switch (s.Shape)
            {
                case SkillShape.Line:
                {
                    var dir = aim - origin;
                    if (dir.Length() < 0.001f) return pts;
                    dir = Vector2.Normalize(dir);
                    var n = new Vector2(-dir.Y, dir.X) * (s.Width * 0.5f);
                    var end = origin + dir * s.Length;
                    pts.Add(origin + n); pts.Add(end + n); pts.Add(end - n); pts.Add(origin - n);
                    break;
                }
                case SkillShape.Cone:
                {
                    float reach = s.Length > 0f ? s.Length : s.Radius;
                    var dir = aim - origin;
                    if (dir.Length() < 0.001f) return pts;
                    float baseAng = MathF.Atan2(dir.Y, dir.X);
                    float half = s.Angle * 0.5f * MathF.PI / 180f;
                    pts.Add(origin);
                    for (int i = 0; i <= arcSegments; i++)
                    {
                        float a = baseAng - half + (2f * half) * i / arcSegments;
                        pts.Add(origin + new Vector2(MathF.Cos(a), MathF.Sin(a)) * reach);
                    }
                    break;
                }
                case SkillShape.CircleSelf:
                    AddCircle(pts, origin, s.Radius, arcSegments);
                    break;
                case SkillShape.CircleTarget:
                    AddCircle(pts, aim, s.Radius, arcSegments);
                    break;
                case SkillShape.CircleAhead:
                {
                    var dir = aim - origin;
                    if (dir.Length() < 0.001f) return pts;
                    AddCircle(pts, origin + Vector2.Normalize(dir) * s.Length, s.Radius, arcSegments);
                    break;
                }
            }
            return pts;
        }

        public static void AddCircle(List<Vector2> pts, Vector2 center, float radius, int segments = 40)
        {
            for (int i = 0; i < segments; i++)
            {
                float a = 2f * MathF.PI * i / segments;
                pts.Add(center + new Vector2(MathF.Cos(a), MathF.Sin(a)) * radius);
            }
        }

        // Non-monster entities (deployed objects, crystals) whose metadata path contains `substring`.
        // `paths` is index-parallel to `objects` and already cached by CombatContextBuilder.
        public static List<Entity> MatchObjects(IReadOnlyList<Entity> objects, IReadOnlyList<string> paths, string substring)
        {
            var list = new List<Entity>();
            if (objects == null || paths == null || string.IsNullOrEmpty(substring)) return list;
            int n = Math.Min(objects.Count, paths.Count);
            for (int i = 0; i < n; i++)
            {
                if (!paths[i].Contains(substring, StringComparison.OrdinalIgnoreCase)) continue;
                try { if (objects[i] != null && objects[i].IsValid) list.Add(objects[i]); } catch { }
            }
            return list;
        }

        // Countable monsters only (MonsterFilter: alive, hostile, targetable, not hidden, can be
        // damaged) - friendly minions and immune monsters must not count as hits on an explosion.
        public static List<Entity> HostileMonsters(IReadOnlyList<Entity> monsters)
        {
            var list = new List<Entity>();
            if (monsters == null) return list;
            foreach (var m in monsters)
            {
                try { if (global::CombatAgent.Features.Targeting.EntityInformation.MonsterFilter.IsCountable(m)) list.Add(m); } catch { }
            }
            return list;
        }

        static float Weight(Entity e, float eliteWeight) =>
            e.Rarity == MonsterRarity.Rare || e.Rarity == MonsterRarity.Unique ? eliteWeight : 1f;

        // Tries every monster as the aim point and returns the one whose footprint scores highest
        // (hits, elites weighted). Ties go to the aim point nearest the player. `fallback` is the
        // aim used when no monster qualifies and for CircleSelf, where aim does not matter.
        public static (Entity aim, int hits, float score) FindBestAim(
            in ShapeSpec s, Vector2 origin, IReadOnlyList<Entity> monsters, Entity fallback,
            IReadOnlyList<Entity> aimCandidates = null)
        {
            // aimCandidates lets the aim be something other than a monster (e.g. an ice crystal
            // to detonate) while `monsters` stays the list of things that get counted as hits.
            if (s.Shape == SkillShape.None || monsters == null || monsters.Count == 0)
                return (fallback, 0, 0f);

            if (s.Shape == SkillShape.CircleSelf)
            {
                var (h, sc) = Count(s, origin, origin, monsters);
                return (fallback, h, sc);
            }

            Entity best = null;
            int bestHits = 0;
            float bestScore = 0f, bestDist = float.MaxValue;

            foreach (var cand in aimCandidates ?? monsters)
            {
                if (cand == null) continue;
                var aim = cand.GridPos;
                float dist = Vector2.Distance(origin, aim);
                if (s.Shape == SkillShape.CircleTarget && s.Length > 0f && dist > s.Length) continue;

                var (hits, score) = Count(s, origin, aim, monsters);
                if (score > bestScore || (score == bestScore && score > 0f && dist < bestDist))
                {
                    best = cand; bestHits = hits; bestScore = score; bestDist = dist;
                }
            }

            return best == null ? (fallback, 0, 0f) : (best, bestHits, bestScore);
        }

        // Hit count and weighted score for one aim point.
        public static (int hits, float score) Count(
            in ShapeSpec s, Vector2 origin, Vector2 aim, IReadOnlyList<Entity> monsters)
        {
            int hits = 0;
            float score = 0f;
            foreach (var m in monsters)
            {
                if (m == null || !Contains(s, origin, aim, m.GridPos)) continue;
                hits++;
                score += Weight(m, s.EliteWeight);
            }
            return (hits, score);
        }
    }
}
