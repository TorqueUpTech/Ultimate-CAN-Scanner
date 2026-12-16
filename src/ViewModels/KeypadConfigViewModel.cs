using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using IxxatCanTool.Can;

namespace IxxatCanTool.ViewModels;

/// <summary>
/// Drives the "Keypad Config" tab: configures a Blink Marine PKP-SI keypad over CANopen
/// via <see cref="CanOpenSdo"/>. All writes are expedited SDO downloads (1-4 bytes); the
/// identity read-back uses expedited uploads. The panel is handed a live-adapter provider
/// by the main window (the adapter can be swapped/reconnected), so it never caches a bus.
/// </summary>
public sealed class KeypadConfigViewModel : INotifyPropertyChanged
{
    private readonly CanOpenSdo _sdo;

    public KeypadConfigViewModel(Func<ICanAdapter?> busProvider) => _sdo = new CanOpenSdo(busProvider);

    // ---- bound state -------------------------------------------------------------
    private int _nodeId = 0x15;
    public int NodeId { get => _nodeId; set { if (Set(ref _nodeId, value)) OnChanged(nameof(NodeIdHex)); } }

    private int _newNodeId = 0x15;
    public int NewNodeId { get => _newNodeId; set { if (Set(ref _newNodeId, value)) OnChanged(nameof(NewNodeIdHex)); } }

    /// <summary>Node IDs are entered/shown in hex (the datasheet's convention: node 0x15).</summary>
    public string NodeIdHex { get => NodeId.ToString("X2"); set { if (TryHex(value, out int v)) NodeId = v; } }
    public string NewNodeIdHex { get => NewNodeId.ToString("X2"); set { if (TryHex(value, out int v)) NewNodeId = v; } }

    private static bool TryHex(string? s, out int v) => int.TryParse(
        (s ?? "").Replace("0x", "", StringComparison.OrdinalIgnoreCase).Trim(),
        NumberStyles.HexNumber, CultureInfo.InvariantCulture, out v);

    private int _baudCode = 4;   // 04h = 125k (default)
    public int BaudCode { get => _baudCode; set => Set(ref _baudCode, value); }

    private int _indicatorBrightness = 63;
    public int IndicatorBrightness { get => _indicatorBrightness; set => Set(ref _indicatorBrightness, value); }

    private int _backlightBrightness;
    public int BacklightBrightness { get => _backlightBrightness; set => Set(ref _backlightBrightness, value); }

    private int _backlightColor = 8;   // amber default
    public int BacklightColor { get => _backlightColor; set => Set(ref _backlightColor, value); }

    private bool _bootupActive = true;
    public bool BootupActive { get => _bootupActive; set => Set(ref _bootupActive, value); }

    private bool _activeOnStartup;
    public bool ActiveOnStartup { get => _activeOnStartup; set => Set(ref _activeOnStartup, value); }

    private int _startupShow = 1;
    public int StartupShow { get => _startupShow; set => Set(ref _startupShow, value); }

    private bool _demoActive;
    public bool DemoActive { get => _demoActive; set => Set(ref _demoActive, value); }

    private int _heartbeatMs;
    public int HeartbeatMs { get => _heartbeatMs; set => Set(ref _heartbeatMs, value); }

    private string _ledHex = "01 00 00 00 00 00 00 00";
    public string LedHex { get => _ledHex; set => Set(ref _ledHex, value); }

    private string _identity = "";
    public string Identity { get => _identity; set => Set(ref _identity, value); }

    private string _status = "Idle. Connect the adapter, then configure the keypad.";
    public string Status { get => _status; set => Set(ref _status, value); }

    // Static option lists for the combo boxes.
    public IReadOnlyList<KeyValuePair<string, int>> BaudOptions { get; } = new[]
    {
        new KeyValuePair<string, int>("1 Mbit/s", 0), new KeyValuePair<string, int>("500 kbit/s", 2),
        new KeyValuePair<string, int>("250 kbit/s", 3), new KeyValuePair<string, int>("125 kbit/s (default)", 4),
        new KeyValuePair<string, int>("50 kbit/s", 6), new KeyValuePair<string, int>("20 kbit/s", 7),
    };
    public IReadOnlyList<KeyValuePair<string, int>> ColorOptions { get; } = new KeyValuePair<string, int>[]
    {
        new("Red", 1), new("Green", 2), new("Blue", 3), new("Yellow", 4), new("Cyan", 5),
        new("Violet", 6), new("White", 7), new("Amber", 8), new("Yellow/Green", 9),
    };
    public IReadOnlyList<KeyValuePair<string, int>> ShowOptions { get; } = new KeyValuePair<string, int>[]
    {
        new("Disabled", 0), new("Complete LED show", 1), new("Fast flash", 2),
    };

    private byte Node => (byte)(NodeId & 0x7F);

    // ---- config writes -----------------------------------------------------------
    public Task SetNodeIdAsync() =>
        Run(() => _sdo.DownloadAsync(Node, 0x2013, 0x00, new[] { (byte)(NewNodeId & 0x7F) }),
            $"Node ID set to 0x{NewNodeId & 0x7F:X2}. Update the 'Node ID' field above to keep talking to it.");

    public Task SetBaudAsync() =>
        Run(() => _sdo.DownloadAsync(Node, 0x2010, 0x00, new[] { (byte)BaudCode }),
            "Baud set. Disconnect and reconnect the adapter at the new rate to keep talking to the keypad.");

    public Task SetIndicatorBrightnessAsync() =>
        Run(() => _sdo.DownloadAsync(Node, 0x2003, 0x01, new[] { Clamp63(IndicatorBrightness) }),
            "Indicator brightness applied (temporary; sub-05 sets the default).");

    public Task SetDefaultIndicatorBrightnessAsync() =>
        Run(() => _sdo.DownloadAsync(Node, 0x2003, 0x05, new[] { Clamp63(IndicatorBrightness) }),
            "Default indicator brightness saved.");

    public Task SetBacklightBrightnessAsync() =>
        Run(() => _sdo.DownloadAsync(Node, 0x2003, 0x02, new[] { Clamp63(BacklightBrightness) }),
            "Backlight brightness applied.");

    public Task SetBacklightColorAsync() =>
        Run(() => _sdo.DownloadAsync(Node, 0x2003, 0x03, new[] { (byte)BacklightColor }),
            "Backlight colour applied (temporary; sub-04 sets the default).");

    public Task SetBootupAsync() =>
        Run(() => _sdo.DownloadAsync(Node, 0x2011, 0x00, new[] { (byte)(BootupActive ? 1 : 0) }),
            $"Boot-up service {(BootupActive ? "enabled" : "disabled")}.");

    public Task SetActiveOnStartupAsync() =>
        Run(() => _sdo.DownloadAsync(Node, 0x2012, 0x00, new[] { (byte)(ActiveOnStartup ? 1 : 0) }),
            $"Active-on-startup {(ActiveOnStartup ? "enabled" : "disabled")}.");

    public Task SetStartupShowAsync() =>
        Run(() => _sdo.DownloadAsync(Node, 0x2014, 0x00, new[] { (byte)StartupShow }),
            "Startup LED show set.");

    public Task SetDemoAsync() =>
        Run(() => _sdo.DownloadAsync(Node, 0x2100, 0x00, new[] { (byte)(DemoActive ? 1 : 0) }),
            $"DEMO mode {(DemoActive ? "enabled" : "disabled")} (reconnect the keypad to enter it).");

    public Task SetHeartbeatAsync() =>
        Run(() => _sdo.DownloadAsync(Node, 0x1017, 0x00,
                new[] { (byte)(HeartbeatMs & 0xFF), (byte)((HeartbeatMs >> 8) & 0xFF) }),
            HeartbeatMs == 0 ? "Heartbeat producer disabled." : $"Heartbeat producer = {HeartbeatMs} ms.");

    public Task RestoreDefaultsAsync() =>
        Run(() => _sdo.DownloadAsync(Node, 0x1011, 0x01, "load"u8.ToArray()),
            "Restore-defaults accepted. Reset the keypad (NMT Reset) to apply.");

    // ---- NMT + LED test ----------------------------------------------------------
    public void NmtStart() => Nmt(0x01, "Start (operational)");
    public void NmtPreOp() => Nmt(0x80, "Pre-operational");
    public void NmtReset() => Nmt(0x81, "Reset node");
    public void NmtStop() => Nmt(0x02, "Stop");

    private void Nmt(byte cmd, string what)
    {
        try { _sdo.Nmt(cmd, Node); Status = $"NMT {what} -> node 0x{Node:X2}."; }
        catch (Exception ex) { Status = "NMT failed: " + ex.Message; }
    }

    public void SendLedOn() => SendLed(0x200, "LED on");
    public void SendLedBlink() => SendLed(0x300, "LED blink");
    public void SendIndBright() => SendLed(0x400, "indicator brightness");
    public void SendBacklight() => SendLed(0x500, "backlight");

    private void SendLed(uint fnCode, string what)
    {
        try
        {
            _sdo.SendRaw(fnCode + Node, ParseHex(LedHex));
            Status = $"Sent {what} frame 0x{fnCode + Node:X3}.";
        }
        catch (Exception ex) { Status = $"Send {what} failed: " + ex.Message; }
    }

    // ---- identity read-back (expedited objects only) -----------------------------
    public Task ReadIdentityAsync() => Run(async () =>
    {
        var dtype = await _sdo.UploadAsync(Node, 0x1000, 0x00);
        var hw = await _sdo.UploadAsync(Node, 0x1009, 0x00);
        var fw = await _sdo.UploadAsync(Node, 0x100A, 0x00);
        var vendor = await _sdo.UploadAsync(Node, 0x1018, 0x01);
        Identity =
            $"Device type: 0x{ToU32(dtype):X8}\n" +
            $"HW rev: {Ascii(hw)}\n" +
            $"FW rev: {Ascii(fw)}\n" +
            $"Vendor ID: 0x{ToU32(vendor):X8}";
    }, "Identity read.");

    // ---- helpers -----------------------------------------------------------------
    private async Task Run(Func<Task> op, string okMessage)
    {
        try { await op(); Status = okMessage; }
        catch (Exception ex) { Status = "Failed: " + ex.Message; }
    }

    private static byte Clamp63(int v) => (byte)Math.Clamp(v, 0, 0x3F);

    private static uint ToU32(byte[] d)
    {
        uint v = 0;
        for (int i = 0; i < d.Length && i < 4; i++) v |= (uint)d[i] << (8 * i);
        return v;
    }

    private static string Ascii(byte[] d) =>
        new string(Array.ConvertAll(d, b => b is >= 0x20 and < 0x7F ? (char)b : '.')).TrimEnd('.', ' ');

    private static byte[] ParseHex(string s)
    {
        var tokens = s.Replace("0x", " ", StringComparison.OrdinalIgnoreCase)
                      .Split(new[] { ' ', ',', '-', '\t' }, StringSplitOptions.RemoveEmptyEntries);
        var list = new List<byte>(tokens.Length);
        foreach (var t in tokens)
            list.Add(byte.Parse(t, NumberStyles.HexNumber, CultureInfo.InvariantCulture));
        return list.ToArray();
    }

    // ---- INotifyPropertyChanged --------------------------------------------------
    public event PropertyChangedEventHandler? PropertyChanged;

    private bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        return true;
    }

    private void OnChanged(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
