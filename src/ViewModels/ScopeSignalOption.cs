namespace IxxatCanTool.ViewModels;

/// <summary>
/// One selectable field for the scope view: a DBC signal identified by its message id + name, with
/// the unit and DBC [min,max] used to scale the panel axis. Immutable; these are the items shown in
/// the per-panel signal dropdowns, rebuilt whenever a DBC is (un)loaded.
/// </summary>
public sealed class ScopeSignalOption
{
    public ScopeSignalOption(uint messageId, string messageName, string signalName,
                             string unit, double min, double max)
    {
        MessageId = messageId;
        MessageName = messageName;
        SignalName = signalName;
        Unit = unit;
        Min = min;
        Max = max;
    }

    public uint MessageId { get; }
    public string MessageName { get; }
    public string SignalName { get; }
    public string Unit { get; }
    public double Min { get; }
    public double Max { get; }

    /// <summary>Stable identity across a catalog rebuild (message id + signal name).</summary>
    public string Key => $"{MessageId:X}:{SignalName}";

    /// <summary>Dropdown / legend label, e.g. "EEC1 · EngineSpeed [rpm]".</summary>
    public string Label =>
        (string.IsNullOrEmpty(MessageName) ? SignalName : $"{MessageName} · {SignalName}")
        + (string.IsNullOrEmpty(Unit) ? "" : $" [{Unit}]");

    public override string ToString() => Label; // ComboBox display fallback
}
