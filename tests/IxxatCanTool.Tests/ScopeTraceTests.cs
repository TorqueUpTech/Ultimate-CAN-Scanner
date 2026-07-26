using IxxatCanTool.ViewModels;
using Xunit;

namespace IxxatCanTool.Tests;

/// <summary>
/// Locks the scope trace's rolling ring buffer and range behaviour: chronological snapshots,
/// wrap-around when full, DBC-fixed vs auto-expanding axes, and the readout fraction.
/// </summary>
public class ScopeTraceTests
{
    private static ScopeTrace Fixed(double min, double max) =>
        new(new ScopeSignalOption(0x100, "EEC1", "RPM", "rpm", min, max), ScopePanel.ColorA);

    private static ScopeTrace Auto() =>
        new(new ScopeSignalOption(0x100, "EEC1", "RPM", "rpm", 0, 0), ScopePanel.ColorA); // max !> min → auto

    [Fact]
    public void Snapshot_returns_samples_in_chronological_order()
    {
        var t = Fixed(0, 8000);
        for (int i = 0; i < 5; i++)
            t.Append(i * 0.05, i * 1000);

        var xs = new double[ScopeTrace.Capacity];
        var ys = new double[ScopeTrace.Capacity];
        int n = t.Snapshot(xs, ys);

        Assert.Equal(5, n);
        Assert.Equal(new[] { 0, 1000d, 2000, 3000, 4000 }, ys[..n]);
        Assert.Equal(0.20, xs[4], 6);
    }

    [Fact]
    public void Ring_overwrites_oldest_when_full_and_stays_ordered()
    {
        var t = Fixed(0, 8000);
        int total = ScopeTrace.Capacity + 10; // 10 past capacity
        for (int i = 0; i < total; i++)
            t.Append(i, i);

        Assert.Equal(ScopeTrace.Capacity, t.Count);

        var xs = new double[ScopeTrace.Capacity];
        var ys = new double[ScopeTrace.Capacity];
        int n = t.Snapshot(xs, ys);

        // Oldest 10 dropped: buffer now holds [10 .. total-1], still ascending.
        Assert.Equal(10d, ys[0]);
        Assert.Equal(total - 1, ys[n - 1]);
        for (int i = 1; i < n; i++)
            Assert.True(xs[i] > xs[i - 1]);
        Assert.Equal(total - 1d, t.LatestTime);
    }

    [Fact]
    public void Fixed_range_drives_fraction_and_clamps()
    {
        var t = Fixed(0, 100);
        t.Append(0, 25);
        Assert.Equal(0.25, t.Fraction, 6);

        t.Append(1, 250);            // above max
        Assert.Equal(1.0, t.Fraction, 6); // clamped, range not expanded
        Assert.Equal("100", t.MaxText);
    }

    [Fact]
    public void Auto_range_expands_to_observed_values()
    {
        var t = Auto();
        t.Append(0, 10);
        t.Append(1, 30);
        t.Append(2, -5);

        // min -5, max 30, latest -5 → fraction 0.
        Assert.Equal(0.0, t.Fraction, 6);
        Assert.Equal(-5, t.AxisMin, 6);
        Assert.Equal(30, t.AxisMax, 6);
    }

    [Fact]
    public void Clear_empties_the_buffer_and_value()
    {
        var t = Fixed(0, 100);
        t.Append(0, 50);
        t.Clear();

        Assert.Equal(0, t.Count);
        Assert.Null(t.LatestTime);
        Assert.Equal("—", t.ValueText);
    }

    [Fact]
    public void Selecting_a_panel_field_builds_a_trace_and_null_clears_it()
    {
        var opt = new ScopeSignalOption(0x0C9, "TransData", "GearRatio", "", 0, 6);
        var panel = new ScopePanel { SelectedA = opt };

        Assert.NotNull(panel.TraceA);
        Assert.Equal(ScopePanel.ColorA, panel.TraceA!.ColorHex);
        Assert.Single(panel.Traces);

        panel.SelectedA = null;
        Assert.Null(panel.TraceA);
        Assert.Empty(panel.Traces);
    }
}
