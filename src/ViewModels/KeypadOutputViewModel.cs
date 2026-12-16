using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Media;
using System.Windows.Threading;
using IxxatCanTool.Can;

namespace IxxatCanTool.ViewModels;

/// <summary>
/// One key on the output-test grid. Holds both protocols' state so the cell can be
/// re-coloured without re-deriving it: <see cref="HtMask"/> for Haltech (bit0 green,
/// bit1 yellow, bit2 red) and the on/off RGB channels for Blink Marine (steady + blink).
/// </summary>
public sealed class KeyCell : INotifyPropertyChanged
{
    public int Number { get; init; }

    public byte HtMask;                       // Haltech indicators
    public bool R, G, B;                      // Blink steady channels
    public bool Br, Bg, Bb;                   // Blink blink channels

    private Brush _fill = Brushes.Transparent;
    public Brush Fill { get => _fill; set { _fill = value; Raise(); } }

    private Brush _border = Brushes.DimGray;
    public Brush Border { get => _border; set { _border = value; Raise(); } }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void Raise([CallerMemberName] string? n = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(n));
}

/// <summary>
/// The "Keypad Output" tab: emulates the ECU end of keypad LED control, driving a REAL
/// keypad over the live adapter (the same bus-bridging path the rest of the tool uses).
/// Mirrors the g4sim tester, but on hardware instead of the TouchGFX simulator.
///
/// Supports both personalities the Keypad5 firmware emulates: Haltech (three mono
/// indicators per key via SDO object 0x6200) and Blink Marine PKP-SI (per-key RGB via the
/// LED-on / blink RPDOs). It also decodes the keypad's Keys TPDO so pressed keys show live.
/// </summary>
public sealed class KeypadOutputViewModel : INotifyPropertyChanged
{
    private readonly Func<ICanAdapter?> _busProvider;
    private readonly CanOpenSdo _sdo;
    private readonly Dispatcher _dispatcher;
    private readonly DispatcherTimer _subTimer;
    private ICanAdapter? _subscribed;

    public KeypadOutputViewModel(Func<ICanAdapter?> busProvider)
    {
        _busProvider = busProvider;
        _sdo = new CanOpenSdo(busProvider);
        _dispatcher = System.Windows.Application.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher;

        RebuildKeys();

        // The live adapter can be swapped (Ixxat/OBDX) or reconnected, so re-bind the
        // read-back subscription to whatever busProvider() currently returns.
        _subTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(400),
            DispatcherPriority.Background, (_, _) => EnsureSubscribed(), _dispatcher);
        _subTimer.Start();
        EnsureSubscribed();
    }

    // ---- Layout selection (one combo drives protocol + button count + default node) ----

    public sealed record LayoutOption(string Name, bool Blink, int Count, int Columns, byte Node, int BmModel);

    public IReadOnlyList<LayoutOption> LayoutOptions { get; } = new[]
    {
        new LayoutOption("Haltech 2x4 (8)",  false, 8,  4, 0x0A, 0),
        new LayoutOption("Haltech 3x5 (15)", false, 15, 5, 0x0C, 0),
        new LayoutOption("PKP-2200 (4)",     true,  4,  2, 0x15, 0),
        new LayoutOption("PKP-2400 (8)",     true,  8,  4, 0x15, 4),
        new LayoutOption("PKP-2500 (10)",    true,  10, 5, 0x15, 1),
        new LayoutOption("PKP-2600 (12)",    true,  12, 4, 0x15, 2),
        new LayoutOption("PKP-3500 (15)",    true,  15, 5, 0x15, 3),
    };

    private int _layoutIndex = 6;   // PKP-3500 by default
    public int LayoutIndex
    {
        get => _layoutIndex;
        set
        {
            if (Set(ref _layoutIndex, value))
            {
                NodeId = Layout.Node;
                OnChanged(nameof(IsBlink));
                OnChanged(nameof(GridColumns));
                OnChanged(nameof(ProtocolLabel));
                RebuildKeys();
            }
        }
    }

    private LayoutOption Layout => LayoutOptions[Math.Clamp(_layoutIndex, 0, LayoutOptions.Count - 1)];
    public bool IsBlink => Layout.Blink;
    public int GridColumns => Layout.Columns;
    public string ProtocolLabel => Layout.Blink ? "Blink Marine (RGB RPDO)" : "Haltech (SDO 0x6200)";
    private int Count => Layout.Count;
    private byte Node => (byte)(NodeId & 0x7F);

    private int _nodeId = 0x15;
    public int NodeId { get => _nodeId; set { if (Set(ref _nodeId, value)) OnChanged(nameof(NodeIdHex)); } }
    public string NodeIdHex
    {
        get => NodeId.ToString("X2");
        set { if (int.TryParse(value?.Replace("0x", "", StringComparison.OrdinalIgnoreCase),
                    System.Globalization.NumberStyles.HexNumber, null, out int v)) NodeId = v; }
    }

    // ---- Blink Marine colour + blink mode ----

    public sealed record ColorOption(string Name, bool R, bool G, bool B);
    public IReadOnlyList<ColorOption> ColorOptions { get; } = new[]
    {
        new ColorOption("Red", true, false, false),
        new ColorOption("Green", false, true, false),
        new ColorOption("Blue", false, false, true),
        new ColorOption("Amber", true, true, false),
        new ColorOption("Cyan", false, true, true),
        new ColorOption("Violet", true, false, true),
        new ColorOption("White", true, true, true),
    };
    private int _colorIndex = 6;
    public int ColorIndex { get => _colorIndex; set => Set(ref _colorIndex, value); }

    private bool _blinkMode;
    public bool BlinkMode { get => _blinkMode; set => Set(ref _blinkMode, value); }

    private int _backlight = 100;   // percent - the display/panel backlight, not the indicators
    public int Backlight { get => _backlight; set => Set(ref _backlight, value); }

    // ---- Live read-back ----

    private string _pressed = "Pressed: (none)";
    public string Pressed { get => _pressed; set => Set(ref _pressed, value); }

    private string _status = "Idle. Connect the adapter, pick the keypad, then click keys to drive its LEDs.";
    public string Status { get => _status; set => Set(ref _status, value); }

    public ObservableCollection<KeyCell> Keys { get; } = new();

    private void RebuildKeys()
    {
        Keys.Clear();
        for (int i = 0; i < Count; i++)
        {
            Keys.Add(new KeyCell { Number = i + 1 });
        }
        RefreshFills();
    }

    // ---- Per-key click ----

    public void CycleKey(KeyCell cell)
    {
        if (Layout.Blink)
        {
            // Toggle the selected colour into the active set (steady or blink). Clicking a
            // lit key clears it. A key is only ever in one set at a time.
            bool lit = cell.R || cell.G || cell.B || cell.Br || cell.Bg || cell.Bb;
            cell.R = cell.G = cell.B = cell.Br = cell.Bg = cell.Bb = false;
            if (!lit)
            {
                var c = ColorOptions[Math.Clamp(_colorIndex, 0, ColorOptions.Count - 1)];
                if (BlinkMode) { cell.Br = c.R; cell.Bg = c.G; cell.Bb = c.B; }
                else           { cell.R = c.R; cell.G = c.G; cell.B = c.B; }
            }
        }
        else
        {
            // Haltech ladder: off -> green -> +yellow -> +red -> off. Exercises the ring
            // priority (red>yellow>green) and the 1/2/3-dot strip.
            cell.HtMask = cell.HtMask switch { 0 => 0x01, 0x01 => 0x03, 0x03 => 0x07, _ => 0x00 };
        }
        SendLeds();
        RefreshFills();
    }

    public void AllOn()
    {
        foreach (var cell in Keys)
        {
            if (Layout.Blink)
            {
                var c = ColorOptions[Math.Clamp(_colorIndex, 0, ColorOptions.Count - 1)];
                cell.R = c.R; cell.G = c.G; cell.B = c.B;
                cell.Br = cell.Bg = cell.Bb = false;
            }
            else { cell.HtMask = 0x07; }   // all three -> red ring
        }
        SendLeds();
        RefreshFills();
    }

    public void AllOff()
    {
        foreach (var cell in Keys)
        {
            cell.HtMask = 0;
            cell.R = cell.G = cell.B = cell.Br = cell.Bg = cell.Bb = false;
        }
        SendLeds();
        RefreshFills();
    }

    public void NmtStart() => Guarded(() => _sdo.Nmt(0x01, Node), "NMT Start sent.");

    public void SetBacklight()
    {
        // Drives the DISPLAY / panel backlight (the whole LED display's brightness), not the
        // per-button indicators. Backlight object: Haltech 0x6411:02, Blink Marine 0x500+node.
        Guarded(() =>
        {
            if (Layout.Blink)
            {
                // 0x500 b0 = backlight brightness 0..0x3F. Sending one byte leaves the
                // colour byte (b1) unchanged on the pad.
                _sdo.SendRaw(0x500u + Node, new[] { (byte)(Backlight * 0x3F / 100) });
            }
            else
            {
                // Haltech 0x6411:02 backlight brightness, 16-bit LE (0..255 used).
                byte lvl = (byte)(Backlight * 255 / 100);
                _sdo.SendRaw(0x600u + Node, new byte[] { 0x2B, 0x11, 0x64, 0x02, lvl, 0x00 });
            }
        }, $"Backlight {Backlight}% sent.");
    }

    // ---- Frame building ----

    private void SendLeds()
    {
        if (_busProvider() is not { IsConnected: true })
        {
            Status = "Not connected - LED command not sent.";
            return;
        }
        Guarded(() =>
        {
            if (Layout.Blink) SendBlink();
            else SendHaltech();
        }, Layout.Blink ? "RGB RPDO sent." : "SDO 0x6200 LED write sent.");
    }

    private void SendHaltech()
    {
        // 0x6200 field: 6 bytes, flat bit = button*3 + {green,yellow,red}. Write each
        // sub-index (1..6) as an expedited 1-byte SDO download (0x2F).
        var leds = new byte[6];
        for (int b = 0; b < Count; b++)
        {
            for (int i = 0; i < 3; i++)
            {
                if ((Keys[b].HtMask & (1 << i)) != 0)
                {
                    int flat = b * 3 + i;
                    leds[flat / 8] |= (byte)(1 << (flat % 8));
                }
            }
        }
        for (byte sub = 1; sub <= 6; sub++)
        {
            _sdo.SendRaw(0x600u + Node, new byte[] { 0x2F, 0x00, 0x62, sub, leds[sub - 1] });
        }
    }

    private void SendBlink()
    {
        _sdo.SendRaw(0x200u + Node, BuildBmFrame(blink: false));   // LED-on RPDO
        _sdo.SendRaw(0x300u + Node, BuildBmFrame(blink: true));    // blink RPDO
    }

    private byte[] BuildBmFrame(bool blink)
    {
        var d = new byte[8];
        int model = Layout.BmModel;
        for (int b = 0; b < Count; b++)
        {
            var c = Keys[b];
            bool r = blink ? c.Br : c.R;
            bool g = blink ? c.Bg : c.G;
            bool bl = blink ? c.Bb : c.B;
            if (r) SetBit(d, BmLedStart(model, 'R', b + 1));
            if (g) SetBit(d, BmLedStart(model, 'G', b + 1));
            if (bl) SetBit(d, BmLedStart(model, 'B', b + 1));
        }
        return d;
    }

    private static void SetBit(byte[] d, int flat) { if (flat >= 0 && flat / 8 < d.Length) d[flat / 8] |= (byte)(1 << (flat % 8)); }

    // Mirrors the firmware's bm_led_start() per model, including the 2600 packed nibbles.
    private static int BmLedStart(int model, char c, int i) => model switch
    {
        0 or 4 => ((c == 'R') ? 0 : (c == 'G') ? 8 : 16) + (i - 1),   // 2200 / 2400 (1 byte/colour)
        1 or 3 => ((c == 'R') ? 0 : (c == 'G') ? 16 : 32) + (i - 1),  // 2500 / 3500 (2 bytes/colour)
        _ => c == 'R' ? (i - 1)                                        // 2600 packed nibbles
           : c == 'B' ? 24 + (i - 1)
           : i <= 4 ? 12 + (i - 1)
           : i <= 8 ? 16 + (i - 5)
           : 20 + (i - 9),
    };

    // ---- Cell colours ----

    private void RefreshFills()
    {
        foreach (var cell in Keys)
        {
            cell.Fill = Layout.Blink ? BlinkFill(cell) : HaltechFill(cell.HtMask);
        }
    }

    private static Brush HaltechFill(byte m)
    {
        if ((m & 0x04) != 0) return new SolidColorBrush(Color.FromRgb(230, 40, 40));   // red
        if ((m & 0x02) != 0) return new SolidColorBrush(Color.FromRgb(235, 190, 60));  // yellow
        if ((m & 0x01) != 0) return new SolidColorBrush(Color.FromRgb(40, 210, 90));   // green
        return new SolidColorBrush(Color.FromRgb(60, 66, 70));                          // off
    }

    private static Brush BlinkFill(KeyCell c)
    {
        bool r = c.R || c.Br, g = c.G || c.Bg, b = c.B || c.Bb;
        if (!r && !g && !b) return new SolidColorBrush(Color.FromRgb(60, 66, 70));
        byte lvl = (c.Br || c.Bg || c.Bb) ? (byte)170 : (byte)255;   // blink cells shown dimmer
        return new SolidColorBrush(Color.FromRgb(r ? lvl : (byte)0, g ? lvl : (byte)0, b ? lvl : (byte)0));
    }

    // ---- Read-back (keypad -> ECU) ----

    private void EnsureSubscribed()
    {
        var bus = _busProvider();
        if (ReferenceEquals(bus, _subscribed)) return;
        if (_subscribed != null) _subscribed.FrameReceived -= OnFrame;
        _subscribed = bus;
        if (bus != null) bus.FrameReceived += OnFrame;
    }

    private void OnFrame(CanFrame f)
    {
        if (f.IsExtended) return;
        uint id = f.Identifier & CanFrame.IdentifierMask;

        // Keys TPDO: Haltech 0x18A-0x18D, Blink Marine 0x195. b0 = keys 1-8, b1 = keys 9-15.
        bool isKeys = (id >= 0x18A && id <= 0x18D) || id == 0x195;
        if (!isKeys) return;

        ushort bits = (ushort)((f.Data.Length > 0 ? f.Data[0] : 0) | ((f.Data.Length > 1 ? f.Data[1] : 0) << 8));
        _dispatcher.BeginInvoke(() => ApplyPressed(bits));
    }

    private void ApplyPressed(ushort bits)
    {
        var lit = new List<string>();
        for (int i = 0; i < Keys.Count; i++)
        {
            bool pressed = (bits & (1 << i)) != 0;
            Keys[i].Border = pressed
                ? new SolidColorBrush(Color.FromRgb(40, 230, 90))
                : Brushes.DimGray;
            if (pressed) lit.Add((i + 1).ToString());
        }
        Pressed = "Pressed: " + (lit.Count == 0 ? "(none)" : string.Join(", ", lit));
    }

    private void Guarded(Action op, string ok)
    {
        try { op(); Status = ok; }
        catch (Exception ex) { Status = "Error: " + ex.Message; }
    }

    // ---- INotifyPropertyChanged ----
    public event PropertyChangedEventHandler? PropertyChanged;
    private bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        OnChanged(name);
        return true;
    }
    private void OnChanged(string? name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
