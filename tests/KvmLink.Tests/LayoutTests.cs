using KvmLink.Agent.Native;
using KvmLink.Core.Config;
using static KvmLink.Agent.Native.Win32;

namespace KvmLink.Tests;

public class LayoutTests
{
    internal static MonitorRect Mon(int x, int y, int w, int h, bool primary = false) =>
        new(new RECT { Left = x, Top = y, Right = x + w, Bottom = y + h }, primary);

    // A tall monitor on the left, a shorter one on the right whose top is 400 px lower.
    private static readonly ScreenLayout Uneven = new(new[] { Mon(0, 0, 1000, 1400, true), Mon(1000, 400, 800, 600) });

    [Fact]
    public void MiddleMonitor()
    {
        var three = new ScreenLayout(new[] { Mon(1920, 0, 1920, 1080), Mon(-1920, 0, 1920, 1080), Mon(0, 0, 1920, 1080, true) });
        Assert.Equal(0, three.ResolveMonitor("Middle").Left);
        Assert.Equal(-1920, three.ResolveMonitor("1").Left);
        Assert.Equal(1920, three.ResolveMonitor("3").Left);
        Assert.Equal(0, Uneven.ResolveMonitor("Middle").Left); // even count: primary
    }

    [Fact]
    public void EdgesFollowTheRealMonitorsNotTheBoundingBox()
    {
        // Top of the shorter monitor is y=400, although the box starts at 0.
        Assert.True(Uneven.Reaches(ScreenEdge.Top, new(1200, 402), new(1200, 400), beyond: false));
        Assert.False(Uneven.Reaches(ScreenEdge.Top, new(1200, 402), new(1200, 400), beyond: true));
        Assert.True(Uneven.Reaches(ScreenEdge.Top, new(1200, 400), new(1200, 399), beyond: true));
        // Between the monitors is not an outer edge...
        Assert.False(Uneven.Reaches(ScreenEdge.Right, new(998, 500), new(999, 500), beyond: false));
        // ...but in rows the right monitor does not cover, the left one ends the desktop.
        Assert.True(Uneven.Reaches(ScreenEdge.Right, new(998, 100), new(999, 100), beyond: false));
    }

    [Theory]
    [InlineData(ScreenEdge.Left)] [InlineData(ScreenEdge.Right)] [InlineData(ScreenEdge.Top)] [InlineData(ScreenEdge.Bottom)]
    public void EntryPointsAreAlwaysOnAMonitorAndInsideTheEdge(ScreenEdge edge)
    {
        for (float r = 0; r <= 1; r += 0.05f)
        {
            var p = Uneven.PointOnEdge(edge, r, 2);
            Assert.Contains(Uneven.Monitors, m => m.Bounds.Contains(p));
            Assert.False(Uneven.Reaches(edge, p, p, beyond: false), $"{edge} {r} {p}");
        }
        Assert.Contains(Uneven.Monitors, m => m.Bounds.Contains(Uneven.PointOnEdge(edge, float.NaN, 2)));
    }
}
