using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;

namespace IxxatCanTool.ViewModels;

/// <summary>
/// A single scope signal: a fixed-capacity rolling ring buffer of (time, value) samples that feeds
/// the live strip chart, plus the current value and bar fraction for the numeric readout (like a
/// <see cref="LiveSignal"/> card, but keeping history). The axis range is the DBC [min,max]; when the
/// DBC gives none it auto-expands to the observed range so the plot and bar still mean something.
/// </summary>
public sealed class ScopeTrace : INotifyPropertyChanged
{
    /// <summary>Ring capacity. At the 50 ms (20 Hz) flush cadence this holds ~200 s of history —
    /// far more than any realistic on-screen window, so the buffer never limits the view.</summary>
    public const int Capacity = 4096;

    private readonly double[] _times = new double[Capacity];
    private readonly double[] _values = new double[Capacity];
    private int _count;
    private int _head; // index of the oldest sample

    private readonly bool _fixedRange;
    private double _min;
    private double _max;
    private double? _value;

    public ScopeTrace(ScopeSignalOption option, string colorHex)
    {
        Option = option;
        ColorHex = colorHex;
        _fixedRange = option.Max > option.Min;
        _min = _fixedRange ? option.Min : 0;
        _max = _fixedRange ? option.Max : 0;
    }

    public ScopeSignalOption Option { get; }
    public string ColorHex { get; }
    public string Label => Option.Label;
    public string Unit => Option.Unit;

    public double AxisMin => _min;
    /// <summary>Upper axis bound; kept strictly above <see cref="AxisMin"/> so the plot never gets a zero span.</summary>
    public double AxisMax => _max > _min ? _max : _min + 1;

    public string ValueText => _value is double v ? v.ToString("0.###", CultureInfo.InvariantCulture) : "—";
    public string MinText => _fixedRange || _value is not null ? _min.ToString("0.#", CultureInfo.InvariantCulture) : "";
    public string MaxText => _fixedRange || _value is not null ? _max.ToString("0.#", CultureInfo.InvariantCulture) : "";

    /// <summary>Latest value position within [min,max], clamped to 0..1, for the side bar.</summary>
    public double Fraction
    {
        get
        {
            if (_value is not double v || _max <= _min)
                return 0;
            double f = (v - _min) / (_max - _min);
            return f < 0 ? 0 : f > 1 ? 1 : f;
        }
    }

    public int Count => _count;
    public double? LatestTime => _count == 0 ? null : _times[(_head + _count - 1) % Capacity];

    /// <summary>
    /// Append a sample, overwriting the oldest when the ring is full. Auto-expands the range when the
    /// DBC gave none. Raises the readout notifications; the chart itself is redrawn on the sweep timer.
    /// </summary>
    public void Append(double time, double value)
    {
        int idx = (_head + _count) % Capacity;
        if (_count < Capacity)
            _count++;
        else
            _head = (_head + 1) % Capacity; // full: drop the oldest
        _times[idx] = time;
        _values[idx] = value;

        bool rangeChanged = false;
        if (!_fixedRange)
        {
            if (_value is null) { _min = value; _max = value; rangeChanged = true; }
            else
            {
                if (value < _min) { _min = value; rangeChanged = true; }
                if (value > _max) { _max = value; rangeChanged = true; }
            }
        }

        _value = value;
        OnPropertyChanged(nameof(ValueText));
        OnPropertyChanged(nameof(Fraction));
        if (rangeChanged)
        {
            OnPropertyChanged(nameof(MinText));
            OnPropertyChanged(nameof(MaxText));
            OnPropertyChanged(nameof(AxisMin));
            OnPropertyChanged(nameof(AxisMax));
        }
    }

    /// <summary>
    /// Copy the buffered samples in chronological order into the caller's <paramref name="times"/> /
    /// <paramref name="values"/> arrays (each must be at least <see cref="Capacity"/> long) and return
    /// the sample count. Lets the renderer reuse two scratch arrays instead of allocating per redraw.
    /// </summary>
    public int Snapshot(double[] times, double[] values)
    {
        for (int i = 0; i < _count; i++)
        {
            int idx = (_head + i) % Capacity;
            times[i] = _times[idx];
            values[i] = _values[idx];
        }
        return _count;
    }

    /// <summary>Drop all samples and clear the value (e.g. when the trace is re-pointed at a new signal).</summary>
    public void Clear()
    {
        _count = 0;
        _head = 0;
        _value = null;
        if (!_fixedRange) { _min = 0; _max = 0; }
        OnPropertyChanged(nameof(ValueText));
        OnPropertyChanged(nameof(Fraction));
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
