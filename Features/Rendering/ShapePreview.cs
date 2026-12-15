using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Numerics;
using ExileCore2;
using ExileCore2.PoEMemory.MemoryObjects;
using ExileCore2.Shared.Enums;
using ExileCore2.Shared.Helpers;
using CombatAgent.Core.Combat.Rules;
using CombatAgent.Core.Events;
using CombatAgent.Core.Events.Events;
using Graphics = ExileCore2.Graphics;

namespace CombatAgent.Features.Rendering
{
    // Draws, on the ground around the player, the footprint of whichever rule's menu is currently
    // open (SkillRule.Preview marks itself while its menu item is being drawn), so the numbers can
    // be matched to the in-game skill while editing. Independent of the active routine: it
    // subscribes to RenderEvent on its own, like LineOfSight, so it works with the agent idle.
    public class ShapePreview
    {
        // A rule counts as "being edited" if its menu was drawn within this window.
        private const long OPEN_WINDOW_MS = 300;

        private static readonly Color[] Palette =
        {
            Color.FromArgb(220, 80, 200, 255), Color.FromArgb(220, 255, 170, 60),
            Color.FromArgb(220, 120, 255, 120), Color.FromArgb(220, 255, 100, 200),
        };

        private readonly GameController _gc;

        public ShapePreview(GameController gameController)
        {
            _gc = gameController;
        }

        public void Dispose() { }

        // Called straight from CombatAgent.Render(), NOT through the RenderEvent bus: the bus is
        // only published when IsInGame() passes, and that is false while the HUD settings window
        // is open - which is exactly when a rule is being edited.
        public void Render(Graphics graphics)
        {
            try { Draw(graphics); }
            catch (Exception ex) { DebugWindow.LogError($"[ShapePreview] {ex}"); }
        }

        private void Draw(Graphics graphics)
        {
            var root = CombatAgent.Instance?.Settings;
            if (root == null || !root.Render.EnableRendering) return;

            var player = _gc?.Player;
            var cam = _gc?.IngameState?.Camera;
            if (player == null || cam == null) return;

            DrawRanges(graphics, root, player, cam.WorldToScreen);

            var groups = root.Rules?.RuleGroups?.Content;
            if (groups == null) return;

            List<Entity> monsters = null;   // fetched lazily: nothing to do when no menu is open
            Entity nearest = null;
            Func<Vector3, Vector2> project = cam.WorldToScreen;
            var origin = player.GridPos;
            float z = player.Pos.Z;
            int row = 0, colour = 0;

            foreach (var grp in groups)
            {
                foreach (var rule in grp.Rules.Content)
                {
                    if (!rule.Preview.Value) continue;
                    var spec = rule.GetShapeSpec();
                    if (spec.Shape == SkillShape.None)
                    {
                        graphics.DrawText($"ShapePreview: '{rule.SkillName.Value}' has Shape None - pick a shape",
                                              new Vector2(10, 340 + 20 * row++), Color.Orange);
                        continue;
                    }

                    if (monsters == null)
                    {
                        monsters = GetMonsters(player);
                        nearest = monsters.Count == 0 ? null
                            : monsters.MinBy(m => Vector2.DistanceSquared(origin, m.GridPos));
                    }

                    graphics.DrawText($"ShapePreview active: {rule.SkillName.Value} ({spec.Shape})", new Vector2(10, 340 + 20 * row++), Color.White);

                    // Aim Object Path: same selection as combat - best object by hostile monsters in its shape.
                    Vector2? aimOverride = null;
                    var drawMonsters = monsters;
                    if (!string.IsNullOrWhiteSpace(rule.AimObjectPath.Value))
                    {
                        var objs = new List<Entity>();
                        var objPaths = new List<string>();
                        foreach (var e in _gc.Entities)
                        {
                            try
                            {
                                if (e == null || !e.IsValid || e.Type == EntityType.Monster) continue;
                                objs.Add(e); objPaths.Add(e.Path ?? "");
                            }
                            catch { }
                        }
                        var cands = ShapeGeometry.MatchObjects(objs, objPaths, rule.AimObjectPath.Value);
                        if (cands.Count == 0)
                        {
                            graphics.DrawText($"  no entity matching '{rule.AimObjectPath.Value}' nearby - rule would be skipped",
                                              new Vector2(10, 340 + 20 * row++), Color.Orange);
                            continue;
                        }
                        drawMonsters = ShapeGeometry.HostileMonsters(monsters);
                        var best = ShapeGeometry.FindBestAim(spec, origin, drawMonsters, null, cands);
                        var chosen = best.aim ?? cands.MinBy(c => Vector2.DistanceSquared(origin, c.GridPos));
                        aimOverride = chosen.GridPos;
                        var cp = project(new Vector3(chosen.GridPos.GridToWorld(), z));
                        if (cp != Vector2.Zero) graphics.DrawCircle(cp, 18f, Color.Cyan, 2f);
                    }

                    DrawOne(graphics, project, spec, origin, z, drawMonsters, nearest, rule.PreviewAim.Value, aimOverride,
                            Palette[colour++ % Palette.Length], string.IsNullOrWhiteSpace(rule.SkillName.Value) ? "(any skill)" : rule.SkillName.Value,
                            new Vector2(10, 360 + 20 * row++));
                }
            }
        }

        // ---- Range overlay -------------------------------------------------------------------
        // Each range slider is watched: when its value changes (you are dragging it) the matching
        // ring is drawn on the ground around the player for RANGE_SHOW_MS after the last change.
        // "Show Range Circles" keeps all of them on. Ranges are grid distances and the
        // game measures them as a circle, so a ring (an ellipse in the isometric view) is the
        // true area - a square would not match what is scanned.
        private const long RANGE_SHOW_MS = 2000;

        private sealed class Watched
        {
            public float Last = float.NaN;
            public long ChangedAt;
            public bool Changed;   // false until the first real change (no overflow trick)
        }
        private readonly Watched _wScan = new(), _wMax = new(), _wCombo = new(), _wPack = new(), _wCombat = new();

        private static bool Touched(Watched w, float value)
        {
            long now = Environment.TickCount64;
            if (!float.IsNaN(w.Last) && Math.Abs(w.Last - value) > 1e-4f) { w.ChangedAt = now; w.Changed = true; }
            w.Last = value;
            return w.Changed && now - w.ChangedAt < RANGE_SHOW_MS;
        }

        private void DrawRanges(Graphics g, Settings.CombatAgentSettings root, Entity player, Func<Vector3, Vector2> project)
        {
            bool always = root.ShowRangeCircles.Value;
            var t = root.Targeting; var c = root.Combat;
            bool scan = Touched(_wScan, t.ScanRadius.Value) || always;
            bool max = Touched(_wMax, t.MaxTargetRange.Value) || always;
            bool combo = Touched(_wCombo, c.ComboRange.Value) || always;
            bool pack = Touched(_wPack, c.ElitePackRadius.Value) || always;
            bool combat = Touched(_wCombat, c.CombatRange.Value) || always;
            if (!(scan || max || combo || pack || combat)) return;

            var origin = player.GridPos;
            float z = player.Pos.Z;
            int row = 0;

            void Ring(string name, float radius, Color col)
            {
                var pts = new List<Vector2>();
                ShapeGeometry.AddCircle(pts, origin, radius);
                DrawPoly(g, project, pts, z, col, 2f);
                // label on the ring, straight "down" the screen from the player
                var lp = project(new Vector3((origin + new Vector2(radius, -radius) * 0.7071f).GridToWorld(), z));
                if (lp != Vector2.Zero) g.DrawText($"{name} {radius:0.#}", lp, col);
                g.DrawText($"{name}: {radius:0.#} grid", new Vector2(10, 520 + 20 * row++), col);
            }

            if (scan) Ring("Scan Radius", t.ScanRadius.Value, Color.FromArgb(230, 90, 200, 255));
            if (max) Ring("Max Target Range", t.MaxTargetRange.Value, Color.FromArgb(230, 255, 170, 60));
            if (combo) Ring("Combo Range", c.ComboRange.Value, Color.FromArgb(230, 120, 255, 120));
            if (pack) Ring("Elite Pack Radius", c.ElitePackRadius.Value, Color.FromArgb(230, 255, 100, 200));

            if (combat)
            {
                // Combat Range is not a distance in the world: it is how many screen pixels the
                // cursor may be from a monster for the agent to count it as "on target".
                var mp = ExileCore2.Input.MousePosition;
                var win = _gc.Window?.GetWindowRectangleTimeCache;
                var rel = win == null ? mp : mp - new Vector2(win.Value.X, win.Value.Y);
                g.DrawCircle(rel, c.CombatRange.Value, Color.FromArgb(230, 255, 255, 80), 2f);
                g.DrawText($"Combat Range: {c.CombatRange.Value:0.#} px (around cursor)", new Vector2(10, 520 + 20 * row++), Color.FromArgb(230, 255, 255, 80));
            }
        }

        private static void DrawOne(Graphics g, Func<Vector3, Vector2> project, ShapeSpec spec, Vector2 origin,
                                    float z, List<Entity> monsters, Entity nearest, float fallbackDeg, Vector2? aimOverride, Color color,
                                    string label, Vector2 labelPos)
        {
            var aim = aimOverride ?? ResolveAim(spec, origin, nearest, fallbackDeg);

            // Cast range ring for ground-targeted circles, dimmer than the footprint.
            if (spec.Shape == SkillShape.CircleTarget && spec.Length > 0f)
            {
                var ring = new List<Vector2>();
                ShapeGeometry.AddCircle(ring, origin, spec.Length);
                DrawPoly(g, project, ring, z, Color.FromArgb(70, color), 1f);
            }

            DrawPoly(g, project, ShapeGeometry.Outline(spec, origin, aim), z, color, 2f);

            var a = project(new Vector3(origin.GridToWorld(), z));
            var b = project(new Vector3(aim.GridToWorld(), z));
            if (a != Vector2.Zero && b != Vector2.Zero)
                g.DrawLine(a, b, 1f, Color.FromArgb(120, color));

            int hits = 0;
            foreach (var m in monsters)
            {
                if (!ShapeGeometry.Contains(spec, origin, aim, m.GridPos)) continue;
                hits++;
                var p = project(new Vector3(m.GridPos.GridToWorld(), z));
                if (p != Vector2.Zero) g.DrawCircle(p, 14f, Color.FromArgb(230, Color.Red), 2f);
            }

            g.DrawText($"{label}  [{spec.Shape}  L{spec.Length:0.#} W{spec.Width:0.#} A{spec.Angle:0} R{spec.Radius:0.#}]  hits {hits}",
                       labelPos, color);
        }

        // Aims at the nearest hostile (what BestHits does in combat); falls back to the rule's
        // Preview aim angle (grid space) when nothing is around, so the shape is still visible in an empty area.
        private static Vector2 ResolveAim(ShapeSpec spec, Vector2 origin, Entity nearest, float fallbackDeg)
        {
            if (nearest != null)
            {
                var aim = nearest.GridPos;
                if (spec.Shape == SkillShape.CircleTarget && spec.Length > 0f)
                {
                    var d = aim - origin;
                    if (d.Length() > spec.Length) aim = origin + Vector2.Normalize(d) * spec.Length;
                }
                return aim;
            }

            float dist = spec.Shape == SkillShape.CircleTarget && spec.Length > 0f ? spec.Length : 10f;
            float rad = fallbackDeg * MathF.PI / 180f;
            return origin + new Vector2(MathF.Cos(rad), MathF.Sin(rad)) * dist;
        }

        private List<Entity> GetMonsters(Entity player)
        {
            var list = new List<Entity>();
            try
            {
                var all = _gc.EntityListWrapper?.ValidEntitiesByType[EntityType.Monster];
                if (all == null) return list;
                foreach (var e in all)
                    if (e != null && e.Address != player.Address && global::CombatAgent.Features.Targeting.EntityInformation.MonsterFilter.IsCountable(e))
                        list.Add(e);
            }
            catch { }
            return list;
        }

        private static void DrawPoly(Graphics g, Func<Vector3, Vector2> project, List<Vector2> pts,
                                     float z, Color color, float thickness)
        {
            if (pts.Count < 2) return;
            var prev = project(new Vector3(pts[^1].GridToWorld(), z));
            foreach (var p in pts)
            {
                var cur = project(new Vector3(p.GridToWorld(), z));
                if (prev != Vector2.Zero && cur != Vector2.Zero) g.DrawLine(prev, cur, thickness, color);
                prev = cur;
            }
        }
    }
}
