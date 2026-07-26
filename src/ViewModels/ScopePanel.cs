using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace IxxatCanTool.ViewModels;

/// <summary>
/// One scope panel: a strip chart carrying up to two signals on independent Y-axes (left = A, right =
/// B), matching the EFILive-style layout. Picking a field from the panel's dropdown builds the matching
/// <see cref="ScopeTrace"/>; clearing it (null) removes the trace. The feed appends samples to the
/// traces and the renderer draws them.
/// </summary>
public sealed class ScopePanel : INotifyPropertyChanged
{
    // Fixed A/B trace colours (left orange, right blue) — echoes the reference layout.
    public const string ColorA = "#FF8C1A";
    public const string ColorB = "#1E90FF";

    private ScopeSignalOption? _selectedA;
    private ScopeSignalOption? _selectedB;
    private ScopeTrace? _traceA;
    private ScopeTrace? _traceB;

    /// <summary>Left-axis field. Setting it (re)builds <see cref="TraceA"/>; null clears it.</summary>
    public ScopeSignalOption? SelectedA
    {
        get => _selectedA;
        set { if (SetField(ref _selectedA, value)) TraceA = value is null ? null : new ScopeTrace(value, ColorA); }
    }

    /// <summary>Right-axis field. Setting it (re)builds <see cref="TraceB"/>; null clears it.</summary>
    public ScopeSignalOption? SelectedB
    {
        get => _selectedB;
        set { if (SetField(ref _selectedB, value)) TraceB = value is null ? null : new ScopeTrace(value, ColorB); }
    }

    public ScopeTrace? TraceA { get => _traceA; private set { _traceA = value; OnPropertyChanged(); } }
    public ScopeTrace? TraceB { get => _traceB; private set { _traceB = value; OnPropertyChanged(); } }

    /// <summary>The non-null traces, for the feed and renderer to iterate.</summary>
    public IEnumerable<ScopeTrace> Traces
    {
        get
        {
            if (_traceA is not null) yield return _traceA;
            if (_traceB is not null) yield return _traceB;
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    private bool SetField<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
            return false;
        field = value;
        OnPropertyChanged(name);
        return true;
    }
}
