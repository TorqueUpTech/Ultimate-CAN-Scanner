using System.Diagnostics;
using System.IO;
using System.IO.Ports;

namespace IxxatCanTool.Can.Obdx;

/// <summary>
/// How the OBDX RX path decides whether a received frame is 11- or 29-bit. The OBDX DVI protocol
/// delivers a received CAN ID as a bare 4-byte value with no IDE/frame-type indicator (manual
/// §3.4), and offers no receive-format setting to add one (§3.9) — so a 29-bit frame whose ID is
/// numerically small (&lt;= 0x7FF) is indistinguishable from an 11-bit frame. <see cref="Auto"/>
/// guesses from magnitude (correct for J1939-style large IDs); the forced modes let the user tell
/// the tool the bus width when they already know it (e.g. an all-29-bit device broadcasting low IDs).
/// </summary>
public enum ObdxRxIdWidth
{
    /// <summary>Infer from the ID value: extended when &gt; 0x7FF, else standard. Blind for small 29-bit IDs.</summary>
    Auto,
    /// <summary>Treat every received frame as 29-bit (extended), whatever the ID value.</summary>
    Force29Bit,
    /// <summary>Treat every received frame as 11-bit (standard), whatever the ID value.</summary>
    Force11Bit
}

/// <summary>
/// <see cref="ICanAdapter"/> backed by an OBDX Pro scantool over the DVI byte protocol
/// (<see cref="ObdxDvi"/>). On connect it performs the ELM→DVI handshake, puts the tool into
/// raw HS-CAN monitor + faithful-TX mode (<see cref="ObdxDvi.RawCanInit"/>), then pumps the
/// inbound stream into <see cref="ObdxFrameParser"/> and republishes CAN frames.
///
/// Transport (USB serial / WiFi TCP) is chosen from the device key; all DVI framing lives in
/// <see cref="ObdxDvi"/>. Timestamps are taken on arrival (RX-timestamp option left off), and
/// extended is inferred from the ID, matching the Ixxat/legacy path.
/// </summary>
public sealed class ObdxCanAdapter : ICanAdapter
{
    private readonly object _writeLock = new();   // serialises transport writes
    private readonly object _cyclicLock = new();  // guards the software-timer table
    private readonly Stopwatch _clock = new();
    private readonly Dictionary<int, SoftCyclic> _cyclic = [];
    private int _nextCyclicHandle;

    private IObdxTransport? _transport;
    private Thread? _rxThread;
    private volatile bool _running;

    // Device-level ID filter commands, or null for "pass everything". Set via SetDeviceFilter, which
    // may be called before Connect (folded into the init sequence) or while connected (pushed live).
    private IReadOnlyList<byte[]>? _filterCommands;

    public event Action<CanFrame>? FrameReceived;
    public event Action<string>? BusError;

    public bool IsConnected { get; private set; }

    // The OBDX has 8 hardware periodic-frame slots; wiring those up is a future optimisation.
    // For now cyclic TX uses a software timer over the (proven) Send path.
    public bool SupportsScheduler => false;

    // The tool filters in its own CAN controller on every transport. It matters most on BLE/WiFi,
    // where the whole bus does not fit down the link, but it is offered everywhere.
    public bool SupportsDeviceFilter => true;

    /// <summary>
    /// How received frames are classified as 11- vs 29-bit. Defaults to <see cref="ObdxRxIdWidth.Auto"/>
    /// (magnitude guess). Set to <see cref="ObdxRxIdWidth.Force29Bit"/> when logging an all-29-bit bus
    /// that uses low ID values, which the OBDX firmware otherwise reports indistinguishably from 11-bit.
    /// Read on each received frame, so it may be changed live.
    /// </summary>
    public ObdxRxIdWidth RxIdWidth { get; set; } = ObdxRxIdWidth.Auto;

    /// <summary>
    /// Translate <paramref name="filter"/> into hardware acceptance filters and apply them: folded into
    /// the init sequence if not yet connected, pushed immediately if we are. A filter the device cannot
    /// express (blocklist, or more mask blocks than slots) leaves it passing everything and says so,
    /// rather than pretending to filter.
    /// </summary>
    public DeviceFilterResult SetDeviceFilter(CanIdFilter? filter)
    {
        IReadOnlyList<byte[]>? cmds = null;
        string message = "Device filter off — the tool is passing every frame.";

        if (filter is not null && ObdxDeviceFilter.TryPlan(filter, out IReadOnlyList<byte[]> planned, out message))
            cmds = planned;

        _filterCommands = cmds;
        if (IsConnected)
            PushFilters(cmds);
        return new DeviceFilterResult(cmds is not null, message);
    }

    /// <summary>Re-arm the tool's filters on the fly: clear, then set the new set (or pass-all).</summary>
    private void PushFilters(IReadOnlyList<byte[]>? filters)
    {
        WriteRaw(ObdxDvi.ClearAllFilters());
        foreach (byte[] cmd in filters ?? ObdxDeviceFilter.PassAll())
            WriteRaw(cmd);
    }

    /// <summary>
    /// List the OBDX candidates: each USB serial port, the WiFi SoftAP (192.168.4.1:23), and a
    /// BLE "scan on connect" entry. BLE discovery is deferred to <see cref="Connect"/> so a
    /// device refresh stays instant (a scan would take several seconds).
    /// </summary>
    public static IReadOnlyList<CanDeviceInfo> EnumerateDevices()
    {
        var list = new List<CanDeviceInfo>();
        foreach (string port in SerialPort.GetPortNames().Distinct().OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
            list.Add(new CanDeviceInfo(CanAdapterKind.Obdx, $"serial:{port}", "OBDX Pro (USB)", port));

        // OBDX WiFi SoftAP (no password) and BLE — fixed endpoints from the Wireless guide.
        list.Add(new CanDeviceInfo(CanAdapterKind.Obdx, "tcp:192.168.4.1:23", "OBDX Pro (WiFi)", "192.168.4.1:23"));
        list.Add(new CanDeviceInfo(CanAdapterKind.Obdx, "ble:scan", "OBDX Pro (BLE)", "scan on connect"));
        return list;
    }

    public void Connect(CanDeviceInfo device, CanBitRate bitRate, bool listenOnly = false)
    {
        if (IsConnected)
            throw new InvalidOperationException("Already connected.");
        if (device.Adapter != CanAdapterKind.Obdx)
            throw new ArgumentException($"Not an OBDX device: {device.Adapter}.", nameof(device));

        byte baudCode = ObdxDvi.BaudCode(bitRate); // throws early on an unsupported rate
        _transport = CreateTransport(device.Key);
        try
        {
            _transport.Open();
            Handshake();

            // Send the config commands first (protocol, baud, filters, raw-mode flags), then
            // confirm the tool didn't reject any before comms are enabled. The final command is
            // the comms-enable, held back until the RX pump is running so no frame is missed.
            var seq = ObdxDvi.RawCanInit(baudCode, listenOnly, _filterCommands);
            for (int i = 0; i < seq.Count - 1; i++)
                WriteRaw(seq[i]);
            VerifyInit(expectedAcks: seq.Count - 1, timeoutMs: 500);

            _clock.Restart();
            _running = true;
            _rxThread = new Thread(ReceiveLoop) { IsBackground = true, Name = "Obdx-Rx" };
            _rxThread.Start();

            WriteRaw(seq[^1]); // enable comms — frames now flow to the RX pump
            IsConnected = true;
        }
        catch
        {
            _running = false;
            SafeCloseTransport();
            throw;
        }
    }

    /// <summary>
    /// Parse a device key into a transport: <c>serial:COM5</c>, <c>tcp:host:port</c>,
    /// <c>ble:scan</c> (find the first OBDX in range), or <c>ble:&lt;address-hex&gt;</c>.
    /// </summary>
    private static IObdxTransport CreateTransport(string key)
    {
        IObdxTransport inner = CreateInnerTransport(key);
        // Wrap in the byte-level tracer only when OBDX_TRACE is set, for diagnosing a silent link.
        string? tracePath = LoggingObdxTransport.TracePath();
        return tracePath is null ? inner : new LoggingObdxTransport(inner, tracePath);
    }

    private static IObdxTransport CreateInnerTransport(string key)
    {
        if (key.StartsWith("serial:", StringComparison.OrdinalIgnoreCase))
            return new SerialObdxTransport(key["serial:".Length..]);

        if (key.StartsWith("tcp:", StringComparison.OrdinalIgnoreCase))
        {
            string rest = key["tcp:".Length..];
            int colon = rest.LastIndexOf(':');
            if (colon <= 0 || !int.TryParse(rest[(colon + 1)..], out int port))
                throw new ArgumentException($"Bad OBDX key '{key}'. Expected tcp:host:port.");
            return new TcpObdxTransport(rest[..colon], port);
        }

        if (key.StartsWith("ble:", StringComparison.OrdinalIgnoreCase))
        {
            string rest = key["ble:".Length..];
            if (rest.Equals("scan", StringComparison.OrdinalIgnoreCase))
                return new BleObdxTransport(0);
            if (!ulong.TryParse(rest, System.Globalization.NumberStyles.HexNumber, null, out ulong address))
                throw new ArgumentException($"Bad OBDX key '{key}'. Expected ble:scan or ble:<hex address>.");
            return new BleObdxTransport(address);
        }

        throw new ArgumentException($"Unsupported OBDX device key '{key}'.");
    }

    /// <summary>
    /// Drain the tool's config-command acks after init. Returns once <paramref name="expectedAcks"/>
    /// responses have arrived or the timeout elapses; throws if the tool reports an error frame, so a
    /// rejected protocol/baud/filter fails Connect loudly instead of silently reading nothing. (If the
    /// tool has config responses disabled, no acks arrive and it simply waits out the timeout.)
    /// </summary>
    private void VerifyInit(int expectedAcks, int timeoutMs)
    {
        var parser = new ObdxFrameParser();
        var buf = new byte[512];
        int acks = 0;
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs && acks < expectedAcks)
        {
            int n = _transport!.Read(buf);
            if (n <= 0)
                continue;
            parser.Append(buf.AsSpan(0, n));
            while (parser.TryRead(out DviMessage msg))
            {
                if (msg.Command == ObdxDvi.CmdError)
                    throw new IOException(
                        $"OBDX rejected init (error 0x{(msg.Data.Length >= 2 ? msg.Data[1] : 0):X2}).");
                // 0x41 responds to 0x31 (set protocol/comms); 0x44 responds to 0x34 (CAN settings).
                if (msg.Command is 0x41 or 0x44)
                    acks++;
            }
        }
    }

    /// <summary>ELM→DVI: turn echo off, switch to the byte protocol, and drain the ASCII replies.</summary>
    private void Handshake()
    {
        WriteRaw(ObdxDvi.EchoOffAscii());
        DrainAscii(300);
        WriteRaw(ObdxDvi.EnterDviAscii());
        DrainAscii(300);
    }

    /// <summary>Consume the ELM ASCII reply, stopping at the idle '>' prompt or after a timeout.</summary>
    private void DrainAscii(int timeoutMs)
    {
        var buf = new byte[256];
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            int n = _transport!.Read(buf);
            for (int i = 0; i < n; i++)
                if (buf[i] == (byte)'>')
                    return;
        }
    }

    private void WriteRaw(byte[] data)
    {
        lock (_writeLock)
            _transport!.Write(data);
    }

    private void ReceiveLoop()
    {
        var parser = new ObdxFrameParser();
        var buf = new byte[2048];
        try
        {
            while (_running)
            {
                int n = _transport!.Read(buf);
                if (n <= 0)
                    continue; // idle read timeout — loop to re-check _running
                parser.Append(buf.AsSpan(0, n));
                while (parser.TryRead(out DviMessage msg))
                    Dispatch(msg);
            }
        }
        catch (Exception ex) when (_running)
        {
            BusError?.Invoke("OBDX RX stopped: " + ex.Message);
        }
    }

    private void Dispatch(in DviMessage msg)
    {
        if (msg.Command == ObdxDvi.CmdError)
        {
            byte code = msg.Data.Length >= 2 ? msg.Data[1] : (byte)0;
            BusError?.Invoke($"OBDX error frame (code 0x{code:X2}) @ {_clock.Elapsed.TotalSeconds:F3}s");
            return;
        }

        if (ObdxDvi.TryParseCanRx(msg, out uint id, out bool extended, out byte[] data))
        {
            // The firmware can't tell us the frame width, so honour the user's override when set;
            // Auto keeps the magnitude guess TryParseCanRx returned.
            extended = RxIdWidth switch
            {
                ObdxRxIdWidth.Force29Bit => true,
                ObdxRxIdWidth.Force11Bit => false,
                _ => extended
            };
            FrameReceived?.Invoke(new CanFrame
            {
                TimeStamp = _clock.Elapsed.TotalSeconds,
                Direction = CanDirection.Rx,
                Identifier = id,
                IsExtended = extended,
                Data = data
            });
        }
        // Other command responses (acks, config echoes) are not surfaced.
    }

    public void Send(uint identifier, bool extended, byte[] data, bool remote = false)
    {
        if (!IsConnected || _transport is null)
            throw new InvalidOperationException("Not connected.");
        if (data.Length > 8)
            throw new ArgumentException("Classic CAN allows at most 8 data bytes.", nameof(data));

        WriteRaw(ObdxDvi.SendCanFrame(identifier, data));

        // OBDX gives no self-reception, so mirror the TX into the trace like the VCI path does.
        FrameReceived?.Invoke(new CanFrame
        {
            TimeStamp = _clock.Elapsed.TotalSeconds,
            Direction = CanDirection.Tx,
            Identifier = identifier,
            IsExtended = extended,
            Data = (byte[])data.Clone()
        });
    }

    // ---- Cyclic transmit (software timer; hardware periodic frames are a future optimisation) ----

    public int StartCyclic(uint identifier, bool extended, byte[] data, bool remote, double intervalMs)
    {
        if (!IsConnected)
            throw new InvalidOperationException("Not connected.");
        if (data.Length > 8)
            throw new ArgumentException("Classic CAN allows at most 8 data bytes.", nameof(data));

        int period = (int)Math.Max(1, Math.Round(intervalMs));
        lock (_cyclicLock)
        {
            int handle = _nextCyclicHandle++;
            // Hold the payload in a swappable slot so UpdateCyclic can change what each tick
            // sends without stopping the timer.
            var stream = new SoftCyclic((byte[])data.Clone());
            stream.Timer = new Timer(
                _ => CyclicTick(handle, identifier, extended, stream, remote), null, 0, period);
            _cyclic[handle] = stream;
            return handle;
        }
    }

    /// <summary>Replace a running stream's payload in place (see <see cref="ICanAdapter.UpdateCyclic"/>).</summary>
    public void UpdateCyclic(int handle, byte[] data)
    {
        if (data.Length > 8)
            throw new ArgumentException("Classic CAN allows at most 8 data bytes.", nameof(data));

        lock (_cyclicLock)
            if (_cyclic.TryGetValue(handle, out SoftCyclic? stream))
                stream.Payload = (byte[])data.Clone();
    }

    private void CyclicTick(int handle, uint id, bool extended, SoftCyclic stream, bool remote)
    {
        try
        {
            Send(id, extended, stream.Payload, remote);
        }
        catch (Exception ex)
        {
            StopCyclic(handle);
            BusError?.Invoke("Cyclic transmit stopped: " + ex.Message);
        }
    }

    public void StopCyclic(int handle)
    {
        lock (_cyclicLock)
            if (_cyclic.Remove(handle, out SoftCyclic? stream))
                stream.Timer?.Dispose();
    }

    public void StopAllCyclic()
    {
        lock (_cyclicLock)
        {
            foreach (SoftCyclic stream in _cyclic.Values)
                stream.Timer?.Dispose();
            _cyclic.Clear();
        }
    }

    /// <summary>A software-timer cyclic stream whose payload can be swapped live (see UpdateCyclic).</summary>
    private sealed class SoftCyclic(byte[] payload)
    {
        public Timer? Timer;
        public volatile byte[] Payload = payload;
    }

    public void Disconnect()
    {
        _running = false;
        StopAllCyclic();

        if (_rxThread is { } t && t.IsAlive && t != Thread.CurrentThread)
            t.Join(TimeSpan.FromSeconds(2));
        _rxThread = null;

        if (_transport is not null && IsConnected)
        {
            try { WriteRaw(ObdxDvi.SetComms(ObdxDvi.CommsOff)); } catch { /* best effort */ }
        }

        SafeCloseTransport();
        IsConnected = false;
    }

    private void SafeCloseTransport()
    {
        try { _transport?.Dispose(); } catch { /* best effort */ }
        _transport = null;
    }

    public void Dispose() => Disconnect();
}
