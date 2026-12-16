using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Windows.Data;
using System.Windows.Threading;
using IxxatCanTool.Can;
using IxxatCanTool.Decoding;
using IxxatCanTool.Diag;

namespace IxxatCanTool.ViewModels;

/// <summary>Where a log channel's data comes from.</summary>
public enum ChannelSource { Can, Factory, Dma }

/// <summary>
/// One selectable log channel: a decoded broadcast CAN signal (from the DBC, received passively), an
/// EFILive factory PID (a module DID read with $22 / $01), or an EFILive user DMA PID (ECU RAM).
/// </summary>
public sealed class PidRow : INotifyPropertyChanged
{
    private bool _isSelected;
    private string _valueText = "";

    public PidRow(DmaPid pid, uint address) { Pid = pid; Address = address; Source = ChannelSource.Dma; }
    public PidRow(DbcSignalInfo signal) { Signal = signal; Source = ChannelSource.Can; }
    public PidRow(FactoryPid factory) { Factory = factory; Source = ChannelSource.Factory; }

    public ChannelSource Source { get; }
    public DmaPid? Pid { get; }
    public uint Address { get; }
    public DbcSignalInfo? Signal { get; }
    public FactoryPid? Factory { get; }

    /// <summary>Stable identity, remembered between sessions.</summary>
    public string Key => Source switch
    {
        ChannelSource.Dma => "DMA:" + Pid!.Name,
        ChannelSource.Factory => "ENH:" + Factory!.Name,
        _ => $"CAN:{Signal!.Message.Id:X}:{Signal.Name}",
    };
    public string BareName => Pid?.Name ?? Factory?.Name ?? Signal!.Name;
    public string Name => Pid is { IsSubPid: true } || Factory is { IsSubField: true } ? "  " + BareName : BareName;
    public string Units => Pid?.Units ?? Factory?.Units ?? Signal!.Unit;
    public string Description => Pid?.Description ?? Factory?.Description ?? Signal!.Message.Name;
    public string SourceText => Source switch { ChannelSource.Can => "CAN", ChannelSource.Factory => "ECU", _ => "USER" };
    public string AddressText => Source switch
    {
        ChannelSource.Dma when Pid!.IsSubPid => $"bit {Pid.BitLo}{(Pid.BitHi != Pid.BitLo ? "-" + Pid.BitHi : "")}",
        ChannelSource.Dma => $"0x{Address:X6}",
        ChannelSource.Factory when Factory!.IsSubField => $"{Factory.ServiceText} b{Factory.Shift}",
        ChannelSource.Factory => Factory!.ServiceText,
        _ => $"ID {Signal!.Message.Id:X3}",
    };
    /// <summary>The module read this channel needs (DMA source PID or factory source DID); null for CAN.</summary>
    public object? ReadSource => (object?)Pid?.Source ?? Factory?.Source;
    public int ReadBytes => Pid?.Source.SizeBytes ?? Factory?.Source.Bytes ?? 0;

    /// <summary>On/off or enum-like channel: plotted as steps.</summary>
    public bool IsDiscrete => Pid is not null
        ? Pid.Type is PidType.Sed || Pid.IsSubPid
        : Factory is not null ? Factory.IsDiscrete
        : Signal!.Length == 1 || Signal.Signal.ValueTableMap is { Count: > 0 };

    /// <summary>Raw source value -> engineering value (DMA and factory rows).</summary>
    public double Decode(ulong raw) => Pid is not null ? PidValue.Decode(Pid, raw) : Factory!.Decode(raw);

    public string Format(double v, PidCatalog? catalog)
    {
        if (Pid is not null)
            return catalog is null ? v.ToString("0.##", CultureInfo.InvariantCulture) : PidValue.Format(Pid, v, catalog);
        if (Factory is not null)
            return Factory.Format(v);
        if (Signal!.Signal.ValueTableMap is { Count: > 0 } map && map.TryGetValue((int)v, out var name))
            return name;
        double f = Math.Abs(Signal.Factor);
        string fmt = f >= 1 || f == 0 ? "0" : f >= 0.1 ? "0.0" : f >= 0.01 ? "0.00" : "0.000";
        return v.ToString(fmt, CultureInfo.InvariantCulture);
    }

    public bool IsSelected { get => _isSelected; set { if (_isSelected != value) { _isSelected = value; On(); } } }
    public string ValueText { get => _valueText; set { if (_valueText != value) { _valueText = value; On(); } } }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void On([CallerMemberName] string? n = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(n));
}

/// <summary>The logged history of one channel, plotted as its own strip chart.</summary>
public sealed class PidSeries : INotifyPropertyChanged
{
    private readonly object _lock = new();
    private readonly List<double> _t = [];
    private readonly List<double> _v = [];
    private string _latest = "—";

    public PidSeries(PidRow row, string colorHex) { Row = row; ColorHex = colorHex; }

    public PidRow Row { get; }
    public string ColorHex { get; }
    public string Title => string.IsNullOrEmpty(Row.Units) ? Row.BareName : $"{Row.BareName} [{Row.Units}]";
    public string Tooltip => Row.Description;
    public bool IsDiscrete => Row.IsDiscrete;
    public int Version { get; private set; }
    public string Latest { get => _latest; set { if (_latest != value) { _latest = value; PropertyChanged?.Invoke(this, new(nameof(Latest))); } } }

    /// <summary>False until the first sample arrives: a channel the car doesn't send (e.g. the Global-A
    /// twin of a VZ-era signal) keeps its graph hidden instead of showing an empty strip.</summary>
    public bool HasData { get; private set; }
    internal void MarkHasData() { if (!HasData && LastValue is not null) { HasData = true; PropertyChanged?.Invoke(this, new(nameof(HasData))); } }
    public double? LastValue { get; private set; }
    public double? LastTime { get; private set; }

    public void Add(double t, double v)
    {
        lock (_lock) { _t.Add(t); _v.Add(v); Version++; LastValue = v; LastTime = t; }
    }

    public (double[] T, double[] V) Snapshot()
    {
        lock (_lock) return (_t.ToArray(), _v.ToArray());
    }

    public int Count { get { lock (_lock) return _t.Count; } }

    public event PropertyChangedEventHandler? PropertyChanged;
}

/// <summary>
/// "ECU PIDs" tab. Two channel sources in one list:
/// <list type="bullet">
/// <item>Broadcast CAN signals decoded with a DBC (RPM, coolant, MAP ... the ECM sends these anyway, so
/// they are logged passively with no requests).</item>
/// <item>EFILive user DMA PIDs (Documents\EFILive\V8\User Defined PIDs\&lt;ctrl&gt;.ini) for the chosen OS,
/// read from ECU RAM by <see cref="GmlanDmaLogger"/>.</item>
/// </list>
/// Every sample is kept for the strip charts and CSV export. Ticks are remembered between sessions.
/// </summary>
public sealed class EcuPidViewModel : INotifyPropertyChanged
{
    private static readonly string[] Palette =
        ["#FF8C1A", "#1E90FF", "#2EB82E", "#E0457B", "#9B59B6", "#16A3A3", "#D4AC0D", "#E74C3C"];

    /// <summary>
    /// "My usual": the broadcast equivalents of what the user's EFILive E38 logs carry (RPM, ECT, IAT,
    /// MAP, throttle, pedal, VSS, oil pressure, module volts, torque, trans temp + gear, fuel level,
    /// wideband). Names cover both GMW3119-PPEI25.dbc and GlobalA - HS.dbc; whichever exist get ticked.
    /// </summary>
    public static readonly string[] UsualCanSignals =
    [
        "Engine_Speed", "EngSpd",
        "Engine_Coolant_Temperature", "EngCltTmp",
        "Engine_Intake_Air_Temperature", "EngIntAirTmp",
        "Manifold_Absolute_Pressure",
        "Throttle_Position", "ThrPos",
        "Accelerator_Actual_Position", "AccActPos",
        "Vehicle_Speed", "VehSpdAvgDrvn",
        "Engine_Oil_Pressure", "EngOilPrs",
        "ECU_Voltage", "BatVlt",
        "Engine_Torque_Actual", "EngActStdyStTorq",
        "Transmission_Oil_Temperature", "TrnOilTmp",
        "X_Transmission_Actual_Gear", "TransEstGear",
        "Fuel_Level_Percent",
        "AEM_Lambda", "DualWB_Bank1_Lambda", "DualWB_Bank2_Lambda",
    ];

    /// <summary>"My usual" ECU PIDs: the channels in the user's E38 logs that are NOT broadcast
    /// (spark, knock, fuel trims, EQ ratio, airflow, injector pulse).</summary>
    public static readonly string[] UsualFactoryPids =
        ["SPARKADV", "KNKRET", "KR", "EQ_RAT", "SHRTFT1", "SHRTFT2", "LONGFT1", "LONGFT2", "AIRPERSEC", "INJPWB1"];

    public static string DefaultDbc => @"G:\My Drive\DBC-Files\GMW3119-PPEI25.dbc";

    /// <summary>Where ticks/DBC/OS are remembered (overridable so tests don't touch the user's file).</summary>
    public static string SettingsPath { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "UltimateCanScanner", "ecu-pids.json");

    private readonly Func<ICanAdapter?> _busProvider;
    private readonly Dispatcher _dispatcher;
    private readonly DispatcherTimer _uiTimer;
    private readonly object _logLock = new();
    private readonly List<(double T, int Index, double V)> _log = [];
    private readonly Stopwatch _clock = new();
    private readonly HashSet<string> _remembered = new(StringComparer.Ordinal);
    private List<PidRow> _canRows = [];
    private List<PidRow> _dmaRows = [];
    private List<PidRow> _factoryRows = [];
    private PidCatalog? _catalog;
    private DbcDecoder? _dbc;
    private GmlanDmaLogger? _logger;
    private ICanAdapter? _canTap;
    private Dictionary<uint, List<(PidSeries Series, int Column)>> _canSeries = [];
    private bool _logging;
    private string _folder = EfiLivePidFile.DefaultFolder;
    private string? _controller;
    private string? _os;
    private string? _dbcPath;
    private EcuTarget _target = EcuTarget.Ecm;
    private DpidRate _rate = DpidRate.Fast;
    private string _filter = "";
    private string _status = "Tick channels, then Start (needs a connected adapter, 500 kbit/s).";
    private bool _busy;
    private double _window = 20;
    private bool _onlySelected;
    private bool _showCan = true;
    private bool _showDma = true;
    private bool _showFactory = true;

    public EcuPidViewModel(Func<ICanAdapter?> busProvider)
    {
        _busProvider = busProvider;
        _dispatcher = System.Windows.Application.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher;
        PidView = CollectionViewSource.GetDefaultView(Pids);
        PidView.Filter = o => o is PidRow r
            && (r.Source switch { ChannelSource.Can => _showCan, ChannelSource.Factory => _showFactory, _ => _showDma })
            && (!_onlySelected || r.IsSelected)
            && (_filter.Length == 0
                || r.BareName.Contains(_filter, StringComparison.OrdinalIgnoreCase)
                || r.Description.Contains(_filter, StringComparison.OrdinalIgnoreCase));
        _uiTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(200), DispatcherPriority.Background, (_, _) => RefreshValues(), _dispatcher);
        _uiTimer.Start();

        var saved = LoadSettings();
        _dbcPath = saved?.DbcPath ?? (File.Exists(DefaultDbc) ? DefaultDbc : null);
        _controller = saved?.Controller;
        _os = saved?.Os;
        if (saved?.Selected is { } sel)
            _remembered.UnionWith(sel);
        else
            _firstRun = true;

        if (_dbcPath is not null && File.Exists(_dbcPath))
            LoadDbc(_dbcPath);
        RescanControllers();
        if (_firstRun) TickUsual();
    }

    private readonly bool _firstRun;

    // ------------------------------------------------------------ bindable state

    public ObservableCollection<string> Controllers { get; } = [];
    public ObservableCollection<string> OperatingSystems { get; } = [];
    public ObservableCollection<PidRow> Pids { get; } = [];
    public ICollectionView PidView { get; }
    public ObservableCollection<PidSeries> Series { get; } = [];
    public IReadOnlyList<EcuTarget> Targets => EcuTarget.All;
    public IReadOnlyList<DpidRate> Rates { get; } = [DpidRate.Fast, DpidRate.Medium, DpidRate.Slow];

    public string Folder { get => _folder; set { if (Set(ref _folder, value)) RescanControllers(); } }

    public string DbcText => _dbc is null ? "(no DBC - broadcast channels off)" : Path.GetFileName(_dbc.FilePath);

    public string? Controller
    {
        get => _controller;
        set
        {
            if (!Set(ref _controller, value) || value is null) return;
            Target = value.StartsWith("T", StringComparison.OrdinalIgnoreCase) ? EcuTarget.Tcm : EcuTarget.Ecm;
            LoadCatalog();
        }
    }

    public string? Os { get => _os; set { if (Set(ref _os, value)) RebuildDmaRows(); } }
    public EcuTarget Target { get => _target; set => Set(ref _target, value); }
    public DpidRate Rate { get => _rate; set => Set(ref _rate, value); }
    public string Filter { get => _filter; set { if (Set(ref _filter, value ?? "")) PidView.Refresh(); } }
    public bool OnlySelected { get => _onlySelected; set { if (Set(ref _onlySelected, value)) PidView.Refresh(); } }
    public bool ShowCan { get => _showCan; set { if (Set(ref _showCan, value)) PidView.Refresh(); } }
    public bool ShowDma { get => _showDma; set { if (Set(ref _showDma, value)) PidView.Refresh(); } }
    public bool ShowFactory { get => _showFactory; set { if (Set(ref _showFactory, value)) PidView.Refresh(); } }

    /// <summary>Strip-chart window in seconds while logging (0 = whole log).</summary>
    public double WindowSeconds { get => _window; set => Set(ref _window, Math.Max(0, value)); }

    public string Status { get => _status; private set => Set(ref _status, value); }
    public bool IsBusy { get => _busy; private set { if (Set(ref _busy, value)) OnPropertyChanged(nameof(CanEdit)); } }
    public bool IsLogging => _logging;
    public bool CanEdit => !IsBusy && !IsLogging;
    public PidCatalog? Catalog => _catalog;

    public string CapacityText
    {
        get
        {
            int can = Pids.Count(p => p.IsSelected && p.Source == ChannelSource.Can);
            int bytes = SelectedReadBytes();
            return $"{can} CAN  |  ECU+USER {bytes}/{GmlanDmaLogger.MaxBytes} bytes";
        }
    }

    public bool HasLog { get { lock (_logLock) return _log.Count > 0; } }

    // ------------------------------------------------------------ sources

    public void LoadDbc(string path)
    {
        try
        {
            _dbc = DbcDecoder.Load(path);
            _dbcPath = path;
            _canRows = _dbc.Messages
                .Where(m => m.Signals.Count > 0)
                .OrderBy(m => m.Id)
                .SelectMany(m => m.Signals.Select(s => new PidRow(s)))
                .ToList();
            Status = $"DBC {Path.GetFileName(path)}: {_canRows.Count} broadcast signals.";
        }
        catch (Exception ex)
        {
            _dbc = null;
            _canRows = [];
            Status = $"Could not load DBC: {ex.Message}";
        }
        OnPropertyChanged(nameof(DbcText));
        RebuildList();
    }

    public void RescanControllers()
    {
        Controllers.Clear();
        if (Directory.Exists(_folder))
            foreach (var name in new[] { "E38", "E40", "T43" })
                if (File.Exists(Path.Combine(_folder, name + ".ini")))
                    Controllers.Add(name);
        if (Controllers.Count == 0)
        {
            Status = $"No EFILive user PID files (E38/E40/T43.ini) in {_folder}.";
            return;
        }
        var want = Controllers.Contains(_controller ?? "") ? _controller : Controllers[0];
        _controller = null;          // force the setter to load
        Controller = want;
    }

    public void LoadCatalog()
    {
        if (_controller is null) return;
        try
        {
            _factoryRows = EfiLiveFactoryPids.Load(_controller).Select(f => new PidRow(f)).ToList();
        }
        catch (Exception ex)
        {
            _factoryRows = [];
            Status = $"EFILive factory PIDs for {_controller} unavailable: {ex.Message}";
        }
        try
        {
            _catalog = EfiLivePidFile.Load(Path.Combine(_folder, _controller + ".ini"));
            OperatingSystems.Clear();
            foreach (var os in _catalog.OperatingSystems.Where(os => _catalog.AvailableOn(os).Any()))
                OperatingSystems.Add(os);
            var want = OperatingSystems.Contains(_os ?? "") ? _os : OperatingSystems.FirstOrDefault();
            _os = null;
            Os = want;
        }
        catch (Exception ex)
        {
            Status = $"Could not read {_controller}.ini: {ex.Message}";
        }
    }

    private void RebuildDmaRows()
    {
        _dmaRows = _catalog is null || _os is null
            ? []
            : _catalog.AvailableOn(_os).Select(p => new PidRow(p, p.AddressFor(_os)!.Value)).ToList();
        RebuildList();
    }

    private void RebuildList()
    {
        foreach (var p in Pids)
        {
            if (p.IsSelected) _remembered.Add(p.Key); else _remembered.Remove(p.Key);
            p.PropertyChanged -= OnRowChanged;
        }
        Pids.Clear();
        foreach (var row in _canRows.Concat(_factoryRows).Concat(_dmaRows))
        {
            row.IsSelected = _remembered.Contains(row.Key);
            row.PropertyChanged += OnRowChanged;
            Pids.Add(row);
        }
        OnPropertyChanged(nameof(CapacityText));
    }

    private void OnRowChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(PidRow.IsSelected))
            OnPropertyChanged(nameof(CapacityText));
    }

    private int SelectedReadBytes() =>
        Pids.Where(p => p.IsSelected && p.ReadSource is not null)
            .GroupBy(p => p.ReadSource).Sum(g => g.First().ReadBytes);

    public void ClearSelection()
    {
        foreach (var p in Pids) p.IsSelected = false;
        _remembered.Clear();
    }

    /// <summary>Tick the broadcast signals the user normally logs (see <see cref="UsualCanSignals"/>).</summary>
    public int TickUsual()
    {
        var wantCan = new HashSet<string>(UsualCanSignals, StringComparer.OrdinalIgnoreCase);
        var wantEcu = _target == EcuTarget.Ecm
            ? new HashSet<string>(UsualFactoryPids, StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>();
        int can = 0, ecu = 0;
        foreach (var r in Pids)
        {
            bool want = r.Source == ChannelSource.Can ? wantCan.Contains(r.BareName)
                      : r.Source == ChannelSource.Factory && wantEcu.Contains(r.BareName);
            if (!want || r.IsSelected) continue;
            r.IsSelected = true;
            if (r.Source == ChannelSource.Can) can++; else ecu++;
        }
        Status = $"Ticked {can} broadcast signal(s) and {ecu} ECU PID(s) (spark, knock, trims, EQ, airflow, injector pulse)."
                 + (_dbc is null ? " Load a DBC for the broadcast ones." : "");
        return can + ecu;
    }

    // ------------------------------------------------------------ logging

    private ICanAdapter? ConnectedBus()
    {
        var bus = _busProvider();
        if (bus is { IsConnected: true }) return bus;
        Status = "Connect an adapter first (Trace tab, 500 kbit/s).";
        return null;
    }

    public async Task DetectOsAsync()
    {
        if (ConnectedBus() is not { } bus || IsLogging) return;
        IsBusy = true;
        try
        {
            using var probe = new GmlanDmaLogger(bus, _target);
            var os = await probe.ReadOsAsync();
            if (os is null) { Status = $"{_target.Name} did not report its OS ($1A C1)."; return; }
            string s = os.Value.ToString(CultureInfo.InvariantCulture);
            if (OperatingSystems.Contains(s)) { Os = s; Status = $"Detected OS {s}."; }
            else Status = $"Module reports OS {s}, which has no addresses in {_controller}.ini.";
        }
        finally { IsBusy = false; }
    }

    public async Task StartAsync()
    {
        if (IsLogging) return;
        if (ConnectedBus() is not { } bus) return;
        var selected = Pids.Where(p => p.IsSelected).ToList();
        if (selected.Count == 0) { Status = "Tick at least one channel."; return; }

        var dmaRows = selected.Where(r => r.Pid is not null).ToList();
        if (dmaRows.Count > 0 && _os is null) { Status = "Pick the OS for the custom PIDs."; return; }
        var slots = dmaRows.Select(r => r.Pid!.Source).Distinct()
            .Select(src => new DmaSlot { Pid = src, Address = src.AddressFor(_os!)!.Value })
            .Concat(selected.Where(r => r.Factory is not null).Select(r => r.Factory!.Source).Distinct()
                .Select(src => new DmaSlot { Factory = src }))
            .ToList();
        if (slots.Sum(s => s.Size) > GmlanDmaLogger.MaxBytes)
        {
            Status = $"Too many ECU/USER PIDs ({CapacityText}). Untick some.";
            return;
        }
        SaveSettings();

        ClearLog();
        for (int i = 0; i < selected.Count; i++)
            Series.Add(new PidSeries(selected[i], Palette[i % Palette.Length]));
        var column = Series.Select((s, i) => (s, i)).ToDictionary(x => x.s, x => x.i);  // RX threads must not touch Series
        _clock.Restart();

        // broadcast CAN: passive tap on the adapter, decode only the selected messages
        _canSeries = Series.Where(s => s.Row.Signal is not null)
            .GroupBy(s => s.Row.Signal!.Message.Id)
            .ToDictionary(g => g.Key, g => g.Select(s => (s, column[s])).ToList());
        if (_canSeries.Count > 0)
        {
            _canTap = bus;
            bus.FrameReceived += OnCanFrame;
        }

        _logging = true;
        OnPropertyChanged(nameof(IsLogging));
        OnPropertyChanged(nameof(CanEdit));

        if (slots.Count == 0)
        {
            Status = $"Logging {_canSeries.Values.Sum(l => l.Count)} broadcast signal(s) (listen only, no requests).";
            return;
        }

        var bySource = Series.Where(s => s.Row.ReadSource is not null)
            .GroupBy(s => s.Row.ReadSource!).ToDictionary(g => g.Key, g => g.ToList());
        IsBusy = true;
        _logger = new GmlanDmaLogger(bus, _target) { TimeSource = () => _clock.Elapsed.TotalSeconds };
        _logger.Status += m => _dispatcher.BeginInvoke(() => Status = m);
        _logger.Samples += (t, samples) =>
        {
            lock (_logLock)
                foreach (var (slot, raw) in samples)
                    if (bySource.TryGetValue((object?)slot.Pid ?? slot.Factory!, out var list))
                        foreach (var s in list)
                        {
                            double v = s.Row.Decode(raw);
                            s.Add(t, v);
                            _log.Add((t, column[s], v));
                        }
        };
        try
        {
            await _logger.StartAsync(slots, _rate);
        }
        catch (Exception ex)
        {
            Status = $"Custom PIDs failed to start ({ex.Message}). " +
                     (_canSeries.Count > 0 ? "Broadcast channels are still logging." : "");
            _logger.Dispose();
            _logger = null;
            if (_canSeries.Count == 0) await StopAsync();
        }
        finally { IsBusy = false; }
    }

    private void OnCanFrame(CanFrame f)
    {
        uint id = f.Identifier & CanFrame.IdentifierMask;
        if (!_canSeries.TryGetValue(id, out var wanted) || _dbc is null)
            return;
        double t = _clock.Elapsed.TotalSeconds;
        var decoded = _dbc.DecodeSignals(f);
        lock (_logLock)
            foreach (var (series, col) in wanted)
                foreach (var d in decoded)
                    if (d.Signal == series.Row.Signal!.Name)
                    {
                        series.Add(t, d.Value);
                        _log.Add((t, col, d.Value));
                        break;
                    }
    }

    public async Task StopAsync()
    {
        if (!_logging) return;
        IsBusy = true;
        try
        {
            if (_canTap is not null) { _canTap.FrameReceived -= OnCanFrame; _canTap = null; }
            if (_logger is not null)
            {
                await _logger.StopAsync();
                _logger.Dispose();
            }
        }
        finally
        {
            _logger = null;
            _logging = false;
            _clock.Stop();
            IsBusy = false;
            OnPropertyChanged(nameof(IsLogging));
            OnPropertyChanged(nameof(CanEdit));
            OnPropertyChanged(nameof(HasLog));
            int n; lock (_logLock) n = _log.Count;
            Status = $"Stopped. {n:N0} samples logged.";
        }
    }

    public void ClearLog()
    {
        lock (_logLock) _log.Clear();
        Series.Clear();
        OnPropertyChanged(nameof(HasLog));
    }

    /// <summary>CSV: one row per sample time, every column holding its latest value (forward-filled).</summary>
    public void SaveCsv(string path)
    {
        List<(double T, int Index, double V)> log;
        lock (_logLock) log = [.. _log];
        var cols = Series.ToList();
        var keep = Enumerable.Range(0, cols.Count).Where(i => cols[i].LastValue is not null).ToList();  // skip channels the bus never sent
        var sb = new StringBuilder();
        sb.Append("Time(s)");
        foreach (var i in keep) sb.Append(',').Append(cols[i].Title.Replace(',', ' '));
        sb.AppendLine();
        var current = new double?[cols.Count];
        for (int i = 0; i < log.Count; i++)
        {
            var (t, idx, v) = log[i];
            if (idx >= 0 && idx < current.Length) current[idx] = v;
            if (i + 1 < log.Count && log[i + 1].T == t) continue;   // same instant: write once
            sb.Append(t.ToString("0.000", CultureInfo.InvariantCulture));
            foreach (var k in keep)
                sb.Append(',').Append(current[k]?.ToString("0.######", CultureInfo.InvariantCulture) ?? "");
            sb.AppendLine();
        }
        File.WriteAllText(path, sb.ToString());
        Status = $"Saved {log.Count:N0} samples to {Path.GetFileName(path)}.";
    }

    private void RefreshValues()
    {
        foreach (var s in Series)
            if (s.LastValue is double v)
            {
                s.MarkHasData();
                string text = s.Row.Format(v, _catalog);
                s.Latest = text;
                s.Row.ValueText = text;
            }
        if (IsLogging)
        {
            OnPropertyChanged(nameof(HasLog));
            int silent = Series.Count(x => !x.HasData);
            if (silent != _silent && _clock.Elapsed.TotalSeconds > 3)
            {
                _silent = silent;
                if (silent > 0 && _logger is null)
                    Status = $"Logging. {Series.Count - silent} channel(s) have data; {silent} not on this bus (graphs hidden).";
            }
        }
    }

    private int _silent = -1;

    // ------------------------------------------------------------ settings

    private sealed record Settings(string? DbcPath, string? Controller, string? Os, List<string>? Selected);

    private static Settings? LoadSettings()
    {
        try { return File.Exists(SettingsPath) ? JsonSerializer.Deserialize<Settings>(File.ReadAllText(SettingsPath)) : null; }
        catch { return null; }
    }

    public void SaveSettings()
    {
        foreach (var p in Pids)
            if (p.IsSelected) _remembered.Add(p.Key); else _remembered.Remove(p.Key);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
            File.WriteAllText(SettingsPath, JsonSerializer.Serialize(new Settings(_dbcPath, _controller, _os, [.. _remembered])));
        }
        catch { /* settings are a convenience */ }
    }

    // ------------------------------------------------------------ INotifyPropertyChanged

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? n = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(n));
    private bool Set<T>(ref T field, T value, [CallerMemberName] string? n = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        OnPropertyChanged(n);
        return true;
    }
}
