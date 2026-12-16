using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using IxxatCanTool.Can;
using IxxatCanTool.Diag;
using IxxatCanTool.ViewModels;
using Microsoft.Win32;

namespace IxxatCanTool.Controls;

/// <summary>
/// The "ECU PIDs" tab: log EFILive user DMA PIDs from a GM module and graph them. The main window
/// calls <see cref="Initialize"/> once with a provider for the live adapter (like the Keypad tabs).
/// </summary>
public partial class EcuPidView : UserControl
{
    private EcuPidViewModel? _vm;
    private readonly DispatcherTimer _plotTimer;
    private readonly Dictionary<PidSeries, int> _drawn = [];

    public EcuPidView()
    {
        InitializeComponent();
        _plotTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(150), DispatcherPriority.Background, OnPlotTick, Dispatcher);
        _plotTimer.Start();
    }

    public void Initialize(Func<ICanAdapter?> busProvider)
    {
        _vm = new EcuPidViewModel(busProvider);
        DataContext = _vm;
    }

    /// <summary>Called when the app closes, so the ECU is told to stop streaming.</summary>
    public void Shutdown()
    {
        _plotTimer.Stop();
        _vm?.SaveSettings();
        if (_vm?.IsLogging == true)
            _vm.StopAsync().Wait(TimeSpan.FromSeconds(2));
    }

    private async void OnDetect(object s, RoutedEventArgs e) { if (_vm != null) await _vm.DetectOsAsync(); }
    private void OnReload(object s, RoutedEventArgs e) => _vm?.LoadCatalog();
    private void OnUntickAll(object s, RoutedEventArgs e) => _vm?.ClearSelection();
    private void OnUsual(object s, RoutedEventArgs e) => _vm?.TickUsual();

    private void OnLoadDbc(object s, RoutedEventArgs e)
    {
        if (_vm is null) return;
        var dlg = new OpenFileDialog
        {
            Title = "Broadcast DBC",
            Filter = "DBC (*.dbc)|*.dbc|All files (*.*)|*.*",
            InitialDirectory = System.IO.Path.GetDirectoryName(EcuPidViewModel.DefaultDbc),
        };
        if (dlg.ShowDialog() == true) _vm.LoadDbc(dlg.FileName);
    }
    private async void OnStart(object s, RoutedEventArgs e) { if (_vm != null) { _drawn.Clear(); await _vm.StartAsync(); } }
    private async void OnStop(object s, RoutedEventArgs e) { if (_vm != null) await _vm.StopAsync(); }
    private void OnClear(object s, RoutedEventArgs e) { _vm?.ClearLog(); _drawn.Clear(); }

    private void OnSave(object s, RoutedEventArgs e)
    {
        if (_vm is null || !_vm.HasLog) return;
        var dlg = new SaveFileDialog
        {
            Title = "Save PID log",
            Filter = "CSV (*.csv)|*.csv|All files (*.*)|*.*",
            FileName = $"{_vm.Controller}-{_vm.Os}-pids-{DateTime.Now:yyyyMMdd-HHmmss}.csv",
        };
        if (dlg.ShowDialog() == true)
        {
            try { _vm.SaveCsv(dlg.FileName); }
            catch (Exception ex) { MessageBox.Show(ex.Message, "Save PID log", MessageBoxButton.OK, MessageBoxImage.Warning); }
        }
    }

    // ---- strip charts ----

    private void OnPlotTick(object? sender, EventArgs e)
    {
        if (_vm is null || !IsVisible || _vm.Series.Count == 0)
            return;

        var plots = FindDescendants<ScottPlot.WPF.WpfPlot>(SeriesItems)
            .Where(p => p.DataContext is PidSeries).ToList();
        bool live = _vm.IsLogging;

        // one shared time axis: the newest sample across every series
        double latest = 0;
        foreach (var s in _vm.Series)
            if (s.LastTime is double lt) latest = Math.Max(latest, lt);

        foreach (var wp in plots)
        {
            var series = (PidSeries)wp.DataContext;
            if (!live && _drawn.TryGetValue(series, out int v) && v == series.Version)
                continue;   // stopped and unchanged: leave the user's pan/zoom alone
            Redraw(wp, series, live, latest);
            _drawn[series] = series.Version;
        }
    }

    private void Redraw(ScottPlot.WPF.WpfPlot wp, PidSeries series, bool live, double latest)
    {
        var plot = wp.Plot;
        plot.Clear();
        var (t, v) = series.Snapshot();
        if (t.Length > 0)
        {
            var line = plot.Add.Scatter(t, v);
            line.Color = ScottPlot.Color.FromHex(series.ColorHex);
            line.MarkerSize = 0;
            line.LineWidth = 1.5f;
            if (series.IsDiscrete)
                line.ConnectStyle = ScottPlot.ConnectStyle.StepHorizontal;
        }

        plot.Axes.AutoScale();
        double window = _vm?.WindowSeconds ?? 0;
        if (live && window > 0 && latest > 0)
            plot.Axes.SetLimitsX(Math.Max(0, latest - window), Math.Max(window, latest));
        wp.Refresh();
    }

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
}
