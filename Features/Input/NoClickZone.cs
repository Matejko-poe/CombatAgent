using System;
using System.Numerics;

namespace CombatAgent.Features.Input;

/// <summary>
/// A screen rectangle the agent must never click in: the Delirium cancel (">>") button above the
/// skill icons. Cursor aims that land in it are pushed out to the nearest edge, and mouse-button
/// presses are refused while the cursor is inside it.
/// Coordinates are measured at 3840x2160 and scaled to the current game window.
/// </summary>
public static class NoClickZone
{
    private const float RefWidth = 3840f, RefHeight = 2160f;

    // The >> button slides in and out, so when the WhatsAnDelirium plugin is loaded its live rectangle
    // (window-relative x, y, w, h; null while the button is hidden) replaces the fixed one below.
    private static Func<float[]> _provider;
    private static long _nextLookupMs;

    private static Func<float[]> Provider()
    {
        if (_provider != null) return _provider;
        long now = Environment.TickCount64;
        if (now < _nextLookupMs) return null;
        _nextLookupMs = now + 2000;
        try { _provider = CombatAgent.Instance?.GameController?.PluginBridge?.GetMethod<Func<float[]>>("WhatsAnDelirium.CancelButtonRect"); }
        catch { _provider = null; }
        return _provider;
    }

    private static bool TryGetRect(out Vector2 min, out Vector2 max)
    {
        min = max = default;
        var s = CombatAgent.Instance?.Settings?.Mouse;
        if (s == null || !s.NoClickZoneEnabled.Value) return false;

        var provider = Provider();
        if (provider != null)
        {
            float[] r = null;
            try { r = provider(); } catch { }
            if (r == null || r.Length < 4) return false;   // button hidden: nothing to avoid
            float p = s.NoClickZonePadding.Value;
            min = new Vector2(r[0] - p, r[1] - p);
            max = new Vector2(r[0] + r[2] + p, r[1] + r[3] + p);
            return true;
        }

        float sx = 1f, sy = 1f;
        try
        {
            var rect = CombatAgent.Instance.GameController?.Window?.GetWindowRectangleTimeCache;
            if (rect != null && rect.Value.Width > 0 && rect.Value.Height > 0)
            {
                sx = rect.Value.Width / RefWidth;
                sy = rect.Value.Height / RefHeight;
            }
        }
        catch { }

        float pad = s.NoClickZonePadding.Value;
        min = new Vector2((s.NoClickZoneX.Value - pad) * sx, (s.NoClickZoneY.Value - pad) * sy);
        max = new Vector2((s.NoClickZoneX.Value + s.NoClickZoneWidth.Value + pad) * sx,
                          (s.NoClickZoneY.Value + s.NoClickZoneHeight.Value + pad) * sy);
        return true;
    }

    public static bool Contains(Vector2 pos) =>
        TryGetRect(out var min, out var max) &&
        pos.X >= min.X && pos.X <= max.X && pos.Y >= min.Y && pos.Y <= max.Y;

    /// <summary>The point itself, or the nearest point just outside the zone if it was inside.</summary>
    public static Vector2 PushOut(Vector2 pos)
    {
        if (!TryGetRect(out var min, out var max)) return pos;
        if (pos.X < min.X || pos.X > max.X || pos.Y < min.Y || pos.Y > max.Y) return pos;

        float toLeft = pos.X - min.X, toRight = max.X - pos.X;
        float toTop = pos.Y - min.Y, toBottom = max.Y - pos.Y;
        float m = MathF.Min(MathF.Min(toLeft, toRight), MathF.Min(toTop, toBottom));
        const float out_ = 2f;
        if (m == toTop) return new Vector2(pos.X, min.Y - out_);
        if (m == toLeft) return new Vector2(min.X - out_, pos.Y);
        if (m == toRight) return new Vector2(max.X + out_, pos.Y);
        return new Vector2(pos.X, max.Y + out_);
    }
}
