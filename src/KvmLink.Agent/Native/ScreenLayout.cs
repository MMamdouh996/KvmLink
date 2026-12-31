using KvmLink.Core.Config;
using static KvmLink.Agent.Native.Win32;

namespace KvmLink.Agent.Native;

internal sealed record MonitorRect(RECT Bounds, bool Primary);

/// <summary>The monitors of a PC and the geometry questions about them. Pure calculation, so it can be tested.</summary>
internal sealed class ScreenLayout
{
    public IReadOnlyList<MonitorRect> Monitors { get; }
    /// <summary>Rectangle around all monitors.</summary>
    public RECT Virtual { get; }

    public ScreenLayout(IReadOnlyList<MonitorRect> monitors)
    {
        Monitors = monitors.Count > 0 ? monitors : new[] { new MonitorRect(new RECT { Right = 1920, Bottom = 1080 }, true) };
        Virtual = new RECT
        {
            Left = Monitors.Min(m => m.Bounds.Left), Top = Monitors.Min(m => m.Bounds.Top),
            Right = Monitors.Max(m => m.Bounds.Right), Bottom = Monitors.Max(m => m.Bounds.Bottom),
        };
    }

    public static ScreenLayout Query()
    {
        var list = new List<MonitorRect>();
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr h, IntPtr _, ref RECT r, IntPtr _) =>
        {
            var mi = new MONITORINFO { cbSize = System.Runtime.InteropServices.Marshal.SizeOf<MONITORINFO>() };
            bool primary = GetMonitorInfo(h, ref mi) && (mi.dwFlags & MONITORINFOF_PRIMARY) != 0;
            list.Add(new MonitorRect(r, primary));
            return true;
        }, IntPtr.Zero);
        return new ScreenLayout(list);
    }

    /// <summary>
    /// "Middle"  = middle monitor counted left-to-right (primary when the count is even),
    /// "Primary" = primary monitor,
    /// "N"       = N-th monitor counted left-to-right (1-based).
    /// </summary>
    public RECT ResolveMonitor(string spec)
    {
        var ordered = Monitors.OrderBy(m => m.Bounds.Center.X).ThenBy(m => m.Bounds.Center.Y).ToList();
        var primary = Monitors.FirstOrDefault(m => m.Primary) ?? ordered[0];

        if (int.TryParse(spec, out int n) && n >= 1 && n <= ordered.Count) return ordered[n - 1].Bounds;
        if (spec.Equals("Primary", StringComparison.OrdinalIgnoreCase)) return primary.Bounds;
        return ordered.Count % 2 == 1 ? ordered[ordered.Count / 2].Bounds : primary.Bounds; // Middle
    }

    /// <summary>Clamp a point onto the nearest real monitor (handles gaps in irregular multi-monitor layouts).</summary>
    public POINT Clamp(POINT p)
    {
        POINT best = p;
        long bestDist = long.MaxValue;
        foreach (var m in Monitors)
        {
            var r = m.Bounds;
            if (r.Contains(p)) return p;
            var c = new POINT(Math.Clamp(p.X, r.Left, r.Right - 1), Math.Clamp(p.Y, r.Top, r.Bottom - 1));
            long dx = (long)c.X - p.X, dy = (long)c.Y - p.Y, d = dx * dx + dy * dy;
            if (d < bestDist) { bestDist = d; best = c; }
        }
        return best;
    }

    /// <summary>
    /// The outermost pixel in the direction of <paramref name="edge"/>, looking only at monitors in the same row
    /// (left/right) or column (top/bottom) as <paramref name="at"/>. With monitors of different heights this is where
    /// the cursor really stops, which can be inside the rectangle around all monitors.
    /// </summary>
    public int OuterBound(ScreenEdge edge, POINT at)
    {
        at = Clamp(at); // now at least one monitor matches
        bool horizontal = edge is ScreenEdge.Left or ScreenEdge.Right;
        var line = Monitors.Select(m => m.Bounds)
            .Where(r => horizontal ? at.Y >= r.Top && at.Y < r.Bottom : at.X >= r.Left && at.X < r.Right);
        return edge switch
        {
            ScreenEdge.Left => line.Min(r => r.Left),
            ScreenEdge.Right => line.Max(r => r.Right - 1),
            ScreenEdge.Top => line.Min(r => r.Top),
            ScreenEdge.Bottom => line.Max(r => r.Bottom - 1),
            _ => throw new ArgumentOutOfRangeException(nameof(edge)),
        };
    }

    /// <summary>Is <paramref name="to"/> on the outer edge or past it (<paramref name="beyond"/> = only past it), coming from <paramref name="from"/>?</summary>
    public bool Reaches(ScreenEdge edge, POINT from, POINT to, bool beyond)
    {
        int bound = OuterBound(edge, from), extra = beyond ? 1 : 0;
        return edge switch
        {
            ScreenEdge.Left => to.X <= bound - extra,
            ScreenEdge.Right => to.X >= bound + extra,
            ScreenEdge.Top => to.Y <= bound - extra,
            _ => to.Y >= bound + extra,
        };
    }

    /// <summary>Position along an edge, 0 to 1.</summary>
    public float RatioAlong(ScreenEdge edge, POINT p) => Math.Clamp(edge is ScreenEdge.Left or ScreenEdge.Right
        ? (p.Y - Virtual.Top) / (float)Math.Max(1, Virtual.Height - 1)
        : (p.X - Virtual.Left) / (float)Math.Max(1, Virtual.Width - 1), 0f, 1f);

    /// <summary>A place on the whole desktop as fractions, and back. Lets PCs with different screens point at the same relative spot.</summary>
    public (float X, float Y) ToFraction(POINT p) => (RatioAlong(ScreenEdge.Top, p), RatioAlong(ScreenEdge.Left, p));

    public POINT FromFraction(float x, float y)
    {
        static float Fix(float v) => float.IsFinite(v) ? Math.Clamp(v, 0f, 1f) : 0.5f;
        return Clamp(new POINT(Virtual.Left + (int)MathF.Round(Fix(x) * (Virtual.Width - 1)), Virtual.Top + (int)MathF.Round(Fix(y) * (Virtual.Height - 1))));
    }

    /// <summary>A point just inside the given outer edge, at <paramref name="ratio"/> along it.</summary>
    public POINT PointOnEdge(ScreenEdge edge, float ratio, int inset)
    {
        if (edge is < ScreenEdge.Left or > ScreenEdge.Bottom) return ResolveMonitor("Primary").Center;
        ratio = float.IsFinite(ratio) ? Math.Clamp(ratio, 0f, 1f) : 0.5f;
        int x = Virtual.Left + (int)(ratio * (Virtual.Width - 1));
        int y = Virtual.Top + (int)(ratio * (Virtual.Height - 1));
        var at = Clamp(edge switch
        {
            ScreenEdge.Left => new POINT(Virtual.Left, y),
            ScreenEdge.Right => new POINT(Virtual.Right - 1, y),
            ScreenEdge.Top => new POINT(x, Virtual.Top),
            _ => new POINT(x, Virtual.Bottom - 1),
        });
        int bound = OuterBound(edge, at);
        return edge switch
        {
            ScreenEdge.Left => new POINT(bound + inset, at.Y),
            ScreenEdge.Right => new POINT(bound - inset, at.Y),
            ScreenEdge.Top => new POINT(at.X, bound + inset),
            _ => new POINT(at.X, bound - inset),
        };
    }
}

/// <summary>Re-reads the monitors at most once per second; asking Windows on every mouse move would be slow.</summary>
internal sealed class ScreenLayoutCache
{
    private volatile ScreenLayout? _layout;
    private long _readAt;

    public ScreenLayout Current
    {
        get
        {
            long now = Environment.TickCount64;
            if (_layout is null || now - Interlocked.Read(ref _readAt) > 1000)
            {
                _layout = ScreenLayout.Query();
                Interlocked.Exchange(ref _readAt, now);
            }
            return _layout;
        }
    }
}
