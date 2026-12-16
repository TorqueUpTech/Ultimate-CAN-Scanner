using System.Collections.Specialized;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using IxxatCanTool.Logging;
using IxxatCanTool.ViewModels;
using Microsoft.Win32;

namespace IxxatCanTool;

public partial class MainWindow : Window
{
    private readonly MainViewModel _vm;

    // Drives the live "grid replay" chart sweep (~15 fps); only runs while a
    // ReplayToGrid playback is active and the graph panel is visible.
    private readonly DispatcherTimer _graphTimer;
    private PlaybackMode _currentMode = PlaybackMode.ReplayToGrid;

    // Redraws the Scope tab's strip charts (~20 fps) while that tab is selected.
    private readonly DispatcherTimer _scopeTimer;
    // Reused scratch buffers for the rolling ring-buffer snapshot, so a redraw doesn't
    // allocate the full-capacity arrays each frame (Scatter still gets its own exact-size copy).
    private readonly double[] _scopeXs = new double[ScopeTrace.Capacity];
    private readonly double[] _scopeYs = new double[ScopeTrace.Capacity];

    public MainWindow()
    {
        InitializeComponent();
        _vm = new MainViewModel(Dispatcher);
        DataContext = _vm;
        KeypadPanel.Initialize(() => _vm.Bus);         // Keypad Config tab -> live adapter provider
        KeypadOutputPanel.Initialize(() => _vm.Bus);   // Keypad Output tab -> live adapter provider
        EcuPidPanel.Initialize(() => _vm.Bus);         // ECU PIDs tab (EFILive user DMA PIDs) -> live adapter
        _graphTimer = new DispatcherTimer(
            TimeSpan.FromMilliseconds(66), DispatcherPriority.Background, OnGraphTick, Dispatcher);
        _graphTimer.Stop();
        _scopeTimer = new DispatcherTimer(
            TimeSpan.FromMilliseconds(50), DispatcherPriority.Background, OnScopeTick, Dispatcher);
        _scopeTimer.Start(); // cheap no-op unless the Scope tab is selected and has panels
        _vm.Frames.CollectionChanged += OnFramesChanged;
        _vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(MainViewModel.IsRepeating))
                Dispatcher.Invoke(UpdateRepeatUi);
            else if (e.PropertyName == nameof(MainViewModel.PlaybackState))
                Dispatcher.Invoke(UpdatePlaybackUi);
            else if (e.PropertyName == nameof(MainViewModel.IsTcpServerRunning))
                Dispatcher.Invoke(() => TcpServerButton.IsChecked = _vm.IsTcpServerRunning);
        };
        Closed += (_, _) => { EcuPidPanel.Shutdown(); _vm.Dispose(); };
    }

    private void UpdateRepeatUi()
    {
        var text = _vm.IsRepeating ? "Stop" : "Repeat";
        TxRepeatButton.Content = text;
        DbcRepeatButton.Content = text;
        TxListRepeatButton.Content = _vm.IsRepeating ? "Stop" : "Repeat All";
    }

    private void UpdatePlaybackUi()
    {
        PlayButton.Content = _vm.PlaybackState == ViewModels.PlaybackState.Playing ? "Pause" : "Play";
        UpdateLiveGraph();
    }

    /// <summary>Start/stop the live chart sweep to match playback state, and settle the chart.</summary>
    private void UpdateLiveGraph()
    {
        bool live = IsLiveReplay;
        if (live)
        {
            if (!_graphTimer.IsEnabled)
                _graphTimer.Start();
        }
        else
        {
            _graphTimer.Stop();
            // On Stop the run is over: show the whole curve. On Pause leave the
            // last swept frame on screen (frozen at the current position).
            if (_vm.PlaybackState == ViewModels.PlaybackState.Stopped
                && GraphPanel.Visibility == Visibility.Visible)
                RedrawPlot();
        }
    }

    private bool IsLiveReplay =>
        _vm.PlaybackState == ViewModels.PlaybackState.Playing
        && _currentMode == PlaybackMode.ReplayToGrid
        && GraphPanel.Visibility == Visibility.Visible;

    private void OnGraphTick(object? sender, EventArgs e)
    {
        if (IsLiveReplay)
            RedrawPlot(_vm.PlaybackTime);
    }

    private static int ParseInterval(string text) =>
        int.TryParse(text, out int v) && v > 0 ? v : 100;

    private bool _scrollQueued;

    private void OnFramesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action != NotifyCollectionChangedAction.Add || !_vm.AutoScroll)
            return;

        // Do NOT scroll synchronously here: ScrollIntoView re-enters the
        // DataGrid's item generator while it is processing this very
        // CollectionChanged event, which corrupts the generator at high frame
        // rates ("ItemsControl is inconsistent with its items source").
        // Instead defer to Background priority and coalesce bursts into one scroll.
        if (_scrollQueued)
            return;
        _scrollQueued = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            _scrollQueued = false;
            if (_vm.AutoScroll && _vm.Frames.Count > 0)
                TraceGrid.ScrollIntoView(_vm.Frames[^1]);
        }));
    }

    private void OnRefresh(object sender, RoutedEventArgs e) => _vm.RefreshDevices();

    private async void OnConnect(object sender, RoutedEventArgs e) => await _vm.ConnectAsync();

    private void OnDisconnect(object sender, RoutedEventArgs e) => _vm.Disconnect();

    private void OnSend(object sender, RoutedEventArgs e) =>
        _vm.Send(TxId.Text, TxData.Text, TxExtended.IsChecked == true, TxRemote.IsChecked == true);

    private void OnRepeatRaw(object sender, RoutedEventArgs e)
    {
        if (_vm.IsRepeating)
            _vm.StopRepeat();
        else
            _vm.StartRepeatRaw(TxId.Text, TxData.Text,
                TxExtended.IsChecked == true, TxRemote.IsChecked == true,
                ParseInterval(TxInterval.Text));
    }

    // While a raw/DBC-signal repeat is running, push edits live so the stream picks up the new
    // value without a stop/start. Fires during InitializeComponent too, before _vm is set.
    private void OnTxDataChanged(object sender, System.Windows.Controls.TextChangedEventArgs e) =>
        _vm?.UpdateRepeatRaw(TxData.Text);

    private void OnDbcValueChanged(object sender, System.Windows.Controls.TextChangedEventArgs e) =>
        _vm?.UpdateRepeatDbcValue(DbcValue.Text);

    private void OnSendSignal(object sender, RoutedEventArgs e) =>
        _vm.SendDbcSignal(DbcValue.Text);

    private void OnRepeatSignal(object sender, RoutedEventArgs e)
    {
        if (_vm.IsRepeating)
            _vm.StopRepeat();
        else
            _vm.StartRepeatDbcSignal(DbcValue.Text, ParseInterval(DbcInterval.Text));
    }

    // ---- Multi-signal TX list ----

    private void OnAddTxEntry(object sender, RoutedEventArgs e) => _vm.AddTxEntry(DbcValue.Text);

    private void OnRemoveTxEntry(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: TxSignalEntry entry })
            _vm.RemoveTxEntry(entry);
    }

    private void OnClearTxList(object sender, RoutedEventArgs e) => _vm.ClearTxList();

    private void OnSendTxList(object sender, RoutedEventArgs e) => _vm.SendTxList();

    private void OnRepeatTxList(object sender, RoutedEventArgs e)
    {
        if (_vm.IsRepeating)
            _vm.StopRepeat();
        else
            _vm.StartRepeatTxList(ParseInterval(DbcInterval.Text));
    }

    private void OnClear(object sender, RoutedEventArgs e) => _vm.ClearFrames();

    private void OnLoadDbc(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "Load DBC database",
            Filter = "CAN database (*.dbc)|*.dbc|All files (*.*)|*.*"
        };
        if (dlg.ShowDialog() == true)
            _vm.LoadDbc(dlg.FileName);
    }

    private void OnClearDbc(object sender, RoutedEventArgs e) => _vm.ClearDbc();

    private void OnOpenLog(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "Open CAN trace log",
            Filter = "CSV trace (*.csv)|*.csv|All files (*.*)|*.*"
        };
        if (dlg.ShowDialog() == true)
        {
            _vm.LoadLog(dlg.FileName);
            if (GraphToggle.IsChecked == true)
                RefreshGraph(); // new file → fresh (unselected) signal list
        }
    }

    private void OnGenerateHaltechSample(object sender, RoutedEventArgs e)
    {
        var dlg = new SaveFileDialog
        {
            Title = "Generate Haltech sample trace",
            Filter = "CSV trace (*.csv)|*.csv|All files (*.*)|*.*",
            FileName = "haltech_drive_cycle.csv"
        };
        if (dlg.ShowDialog() != true)
            return;

        try
        {
            HaltechSampleGenerator.Write(dlg.FileName);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Could not write sample trace:\n{ex.Message}",
                "Haltech Sample", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        // Load it straight in so it's ready to Play (pick a replay mode + press Play).
        _vm.LoadLog(dlg.FileName);
        if (GraphToggle.IsChecked == true)
            RefreshGraph();
    }

    private void OnPlay(object sender, RoutedEventArgs e)
    {
        var mode = PlayMode.SelectedIndex switch
        {
            0 => PlaybackMode.ViewAll,
            2 => PlaybackMode.ReplayOnBus,
            3 => PlaybackMode.ReplayToTcp,
            _ => PlaybackMode.ReplayToGrid
        };
        double speed = double.TryParse(PlaySpeed.Text, out double s) && s >= 0 ? s : 1.0;
        // Remember the mode for the live-graph decision; resume keeps the same mode.
        if (_vm.PlaybackState == ViewModels.PlaybackState.Stopped)
            _currentMode = mode;
        _vm.TogglePlayback(mode, speed);
    }

    private void OnStopPlay(object sender, RoutedEventArgs e) => _vm.StopPlayback();

    private void OnToggleLoop(object sender, RoutedEventArgs e) =>
        _vm.LoopPlayback = LoopButton.IsChecked == true;

    private void OnToggleTcpServer(object sender, RoutedEventArgs e) => _vm.ToggleTcpServer();

    // ---- Graph view ----

    private void OnToggleGraph(object sender, RoutedEventArgs e)
    {
        bool show = GraphToggle.IsChecked == true;
        GraphPanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        GraphSplitter.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        GraphRow.Height = show ? new GridLength(280) : new GridLength(0);
        if (show)
            RefreshGraph();
        UpdateLiveGraph(); // start/stop the sweep if toggled during a replay
    }

    private void OnPlotSignalToggled(object sender, RoutedEventArgs e) => RefreshGraph();

    private void OnPlotAll(object sender, RoutedEventArgs e) => SetAllPlotSignals(true);

    private void OnPlotNone(object sender, RoutedEventArgs e) => SetAllPlotSignals(false);

    private void SetAllPlotSignals(bool selected)
    {
        foreach (var s in _vm.PlotSignals)
            s.IsSelected = selected;
        RefreshGraph();
    }

    /// <summary>Redraw clipped to the playback cursor while live-replaying, else the full curves.</summary>
    private void RefreshGraph() => RedrawPlot(IsLiveReplay ? _vm.PlaybackTime : null);

    /// <summary>
    /// Draw the selected signals. With <paramref name="cursorTime"/> set, only samples up to
    /// that time are drawn and the axes are pinned to the full log range so the trace sweeps
    /// across a stable chart instead of rescaling every frame.
    /// </summary>
    private void RedrawPlot(double? cursorTime = null)
    {
        var plot = GraphPlot.Plot;
        plot.Clear();

        bool any = false;
        double xMin = double.MaxValue, xMax = double.MinValue;
        double yMin = double.MaxValue, yMax = double.MinValue;

        foreach (var s in _vm.PlotSignals)
        {
            if (!s.IsSelected || s.Times.Length == 0)
                continue;
            any = true;

            // Track the full extent of every selected signal for stable live axes.
            xMin = Math.Min(xMin, s.Times[0]);
            xMax = Math.Max(xMax, s.Times[^1]);
            foreach (double v in s.Values)
            {
                if (v < yMin) yMin = v;
                if (v > yMax) yMax = v;
            }

            double[] xs = s.Times, ys = s.Values;
            if (cursorTime is double ct)
            {
                int n = CountUpTo(s.Times, ct);
                if (n == 0)
                    continue; // selected, but nothing has been replayed yet
                xs = s.Times[..n];
                ys = s.Values[..n];
            }

            var scatter = plot.Add.Scatter(xs, ys);
            scatter.LegendText = s.Label;
        }

        plot.Axes.Bottom.Label.Text = "Time (s)";
        plot.ShowLegend();

        if (any && cursorTime is not null && xMax > xMin && yMax >= yMin)
        {
            double yPad = Math.Max((yMax - yMin) * 0.08, 1e-6);
            plot.Axes.SetLimits(xMin, xMax, yMin - yPad, yMax + yPad);
        }
        else if (any)
        {
            plot.Axes.AutoScale();
        }

        GraphPlot.Refresh();
    }

    /// <summary>Count of leading samples whose time is ≤ <paramref name="t"/> (times are ascending).</summary>
    private static int CountUpTo(double[] times, double t)
    {
        int lo = 0, hi = times.Length;
        while (lo < hi)
        {
            int mid = (lo + hi) / 2;
            if (times[mid] <= t) lo = mid + 1;
            else hi = mid;
        }
        return lo;
    }

    // ---- Scope view (multi-panel live strip charts) ----

    private void OnAddScopePanel(object sender, RoutedEventArgs e) => _vm.AddScopePanel();

    private void OnRemoveScopePanel(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: ScopePanel panel })
            _vm.RemoveScopePanel(panel);
    }

    private void OnScopeTick(object? sender, EventArgs e)
    {
        // Only the selected Scope tab needs redrawing; skip the work otherwise.
        if (MainTabs.SelectedItem != ScopeTab || _vm.ScopePanels.Count == 0)
            return;

        double window = _vm.ScopeWindowSeconds;
        foreach (var (plot, panel) in EnumerateScopePlots())
            RedrawScopePanel(plot, panel, window);
    }

    /// <summary>Pair each WpfPlot in the Scope ItemsControl with its ScopePanel (the plot's DataContext).</summary>
    private IEnumerable<(ScottPlot.WPF.WpfPlot Plot, ScopePanel Panel)> EnumerateScopePlots()
    {
        foreach (var wp in FindDescendants<ScottPlot.WPF.WpfPlot>(ScopeItems))
            if (wp.DataContext is ScopePanel panel)
                yield return (wp, panel);
    }

    /// <summary>Draw a panel's traces: A on the left axis, B on the right, each on its own DBC scale,
    /// with the x-axis pinned to a rolling <paramref name="window"/>-second window ending at "now".</summary>
    private void RedrawScopePanel(ScottPlot.WPF.WpfPlot wp, ScopePanel panel, double window)
    {
        var plot = wp.Plot;
        plot.Clear();

        double? latest = null;
        AddScopeTrace(plot, panel.TraceA, plot.Axes.Left, ref latest);
        AddScopeTrace(plot, panel.TraceB, plot.Axes.Right, ref latest);

        if (latest is double t)
            plot.Axes.SetLimitsX(t - window, t);

        wp.Refresh();
    }

    private void AddScopeTrace(ScottPlot.Plot plot, ScopeTrace? trace, ScottPlot.IYAxis yAxis, ref double? latest)
    {
        if (trace is null || trace.Count == 0)
            return;

        int n = trace.Snapshot(_scopeXs, _scopeYs);
        var line = plot.Add.Scatter(_scopeXs[..n], _scopeYs[..n]); // range copy → Scatter owns its own array
        line.Color = ScottPlot.Color.FromHex(trace.ColorHex);
        line.MarkerSize = 0;
        line.Axes.YAxis = yAxis;
        plot.Axes.SetLimitsY(trace.AxisMin, trace.AxisMax, yAxis);

        double lt = _scopeXs[n - 1];
        if (latest is null || lt > latest)
            latest = lt;
    }

    /// <summary>Depth-first walk yielding every descendant of type <typeparamref name="T"/>.</summary>
    private static IEnumerable<T> FindDescendants<T>(DependencyObject root) where T : DependencyObject
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match)
                yield return match;
            foreach (var deep in FindDescendants<T>(child))
                yield return deep;
        }
    }

    // ---- Live gauges ----

    private void OnGaugeAll(object sender, RoutedEventArgs e) => SetAllGauges(true);

    private void OnGaugeNone(object sender, RoutedEventArgs e) => SetAllGauges(false);

    private void SetAllGauges(bool enabled)
    {
        foreach (var g in _vm.CanIdGroups)
            g.IsEnabled = enabled;
    }

    private void OnToggleLog(object sender, RoutedEventArgs e)
    {
        _vm.ToggleLogging(() =>
        {
            var dlg = new SaveFileDialog
            {
                Title = "Save CAN trace",
                Filter = "CSV trace (*.csv)|*.csv|All files (*.*)|*.*",
                FileName = $"can-trace-{DateTime.Now:yyyyMMdd-HHmmss}.csv"
            };
            return dlg.ShowDialog() == true ? dlg.FileName : null;
        });
        LogButton.Content = _vm.IsLogging ? "Stop Log" : "Start Log";
    }
}
