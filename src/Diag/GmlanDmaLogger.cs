using System.Diagnostics;
using System.Threading.Channels;
using IxxatCanTool.Can;

namespace IxxatCanTool.Diag;

/// <summary>Diagnostic CAN ids of one GM module (11-bit, 500 kbit/s GMLAN).</summary>
public sealed record EcuTarget(string Name, uint TesterId, uint ResponseId, uint UudtId)
{
    public static readonly EcuTarget Ecm = new("ECM (E38/E40)", 0x7E0, 0x7E8, 0x5E8);
    public static readonly EcuTarget Tcm = new("TCM (T43)", 0x7E2, 0x7EA, 0x5EA);
    public static IReadOnlyList<EcuTarget> All { get; } = [Ecm, Tcm];
    public override string ToString() => Name;
}

/// <summary>$AA scheduling band (GMW3110 §8.20).</summary>
public enum DpidRate : byte { Slow = 0x02, Medium = 0x03, Fast = 0x04 }

/// <summary>How a slot's data is identified to the module.</summary>
public enum SlotKind
{
    /// <summary>RAM address: defined as a dynamic PID $FExx with $2D first.</summary>
    Address,
    /// <summary>GM enhanced DID, used directly in $2C / read with $22.</summary>
    Enhanced,
    /// <summary>SAE mode $01 PID ($00pp in a DPID), polled with $01.</summary>
    Sae,
}

/// <summary>One read the logger owns (a user DMA PID at an address, or a factory DID), placed in a DPID.</summary>
public sealed class DmaSlot
{
    /// <summary>EFILive user DMA PID (RAM address) - or null for a factory PID.</summary>
    public DmaPid? Pid { get; init; }
    /// <summary>EFILive factory PID (module DID) - or null for a DMA PID.</summary>
    public FactoryPid? Factory { get; init; }
    public uint Address { get; init; }
    public SlotKind Kind => Factory is null ? SlotKind.Address
        : Factory.Service == FactoryService.Sae ? SlotKind.Sae : SlotKind.Enhanced;
    public ushort PidId { get; set; }
    public byte Dpid { get; set; }
    /// <summary>Byte offset of this PID's data inside its DPID frame (after the DPID byte).</summary>
    public int Offset { get; set; }
    public int Size => Factory?.Bytes ?? Pid!.SizeBytes;
    public string Name => Pid?.Name ?? Factory!.Name;
}

/// <summary>A negative response (7F sid nrc).</summary>
public sealed class NrcException(byte sid, byte nrc)
    : Exception($"ECU refused ${sid:X2} (NRC ${nrc:X2} {NrcText(nrc)})")
{
    public byte Sid { get; } = sid;
    public byte Nrc { get; } = nrc;

    public static string NrcText(byte nrc) => nrc switch
    {
        0x11 => "service not supported",
        0x12 => "sub-function not supported / invalid format",
        0x22 => "conditions not correct",
        0x31 => "request out of range",
        0x33 => "security access denied",
        0x78 => "response pending",
        _ => "",
    };
}

/// <summary>
/// Logs RAM addresses from a GM ECU the way EFILive logs DMA PIDs:
/// <c>$2D</c> DefinePidByAddress maps each address to a dynamic PID ($FExx), <c>$2C</c> packs the PIDs
/// into DPIDs (7 data bytes each), and <c>$AA</c> schedules them, after which the module streams UUDT
/// frames on its UUDT id (byte0 = DPID, then the PID bytes in order) with no further requests.
/// If <c>$2C</c>/<c>$AA</c> is refused it falls back to polling each PID with <c>$22</c>.
/// A tester-present (functional 0x101 <c>FE 01 3E</c>) keeps the session alive while logging.
/// Single-frame ISO-TP receive plus multi-frame send (with flow control) is all these services need.
/// </summary>
public sealed class GmlanDmaLogger : IDisposable
{
    public const int MaxDpidBytes = 7;
    /// <summary>EFILive streams the E38 with five DPIDs ($FA-$FE); stay within that.</summary>
    public const int MaxDpids = 5;
    public const int MaxBytes = MaxDpids * MaxDpidBytes;
    public const ushort FirstDynamicPid = 0xFE00;
    public const uint FunctionalId = 0x101;

    private readonly ICanAdapter _bus;
    private readonly EcuTarget _target;
    private readonly Channel<byte[]> _rx = Channel.CreateUnbounded<byte[]>();
    private readonly Stopwatch _clock = new();
    private TaskCompletionSource<byte[]>? _flowControl;
    private byte[]? _ffBuf;
    private int _ffLen, _ffPos;
    private List<DmaSlot> _slots = [];
    private Dictionary<byte, List<DmaSlot>> _byDpid = [];
    private CancellationTokenSource? _run;
    private Task? _background;
    private volatile bool _streaming;

    public GmlanDmaLogger(ICanAdapter bus, EcuTarget target)
    {
        _bus = bus;
        _target = target;
        _bus.FrameReceived += OnFrame;
    }

    /// <summary>Raised (on the adapter's RX thread or the poll task) with fresh raw values: time in s since start.</summary>
    public event Action<double, IReadOnlyList<(DmaSlot Slot, ulong Raw)>>? Samples;
    public event Action<string>? Status;

    /// <summary>Address width for $2D. 3 bytes (24-bit) keeps the request a single frame and covers E38 RAM
    /// (0x24xxxx / 0x3Fxxxx / 0x40xxxx) and the CPU32 E40's 24-bit bus; 4 is tried automatically if refused.</summary>
    public int AddressBytes { get; set; } = 3;
    public TimeSpan ResponseTimeout { get; set; } = TimeSpan.FromMilliseconds(1000);
    public bool IsRunning => _run is not null;
    public bool IsStreaming => _streaming;
    public IReadOnlyList<DmaSlot> Slots => _slots;

    // ---------------------------------------------------------------- packing

    /// <summary>Assign PID ids, DPIDs and offsets. Throws if the set needs more than <see cref="MaxBytes"/>.</summary>
    public static List<DmaSlot> Pack(IEnumerable<DmaSlot> slots)
    {
        var list = slots.ToList();
        int total = list.Sum(s => s.Size);
        if (total > MaxBytes)
            throw new InvalidOperationException($"Selected PIDs need {total} bytes; the ECU streams at most {MaxBytes} ({MaxDpids} packets x {MaxDpidBytes}).");
        // first-fit decreasing keeps the packet count minimal
        var bins = new List<(byte Dpid, int Used, List<DmaSlot> Items)>();
        ushort pidId = FirstDynamicPid;
        foreach (var s in list)
            s.PidId = s.Kind == SlotKind.Address ? pidId++ : (ushort)s.Factory!.Did;
        foreach (var s in list.OrderByDescending(s => s.Size))
        {
            int bi = bins.FindIndex(b => b.Used + s.Size <= MaxDpidBytes);
            if (bi < 0)
            {
                if (bins.Count == MaxDpids)
                    throw new InvalidOperationException("Selected PIDs do not fit the ECU's packets.");
                bins.Add(((byte)(0xFE - bins.Count), 0, []));
                bi = bins.Count - 1;
            }
            var b = bins[bi];
            s.Dpid = b.Dpid;
            s.Offset = b.Used;
            b.Items.Add(s);
            bins[bi] = (b.Dpid, b.Used + s.Size, b.Items);
        }
        return list;
    }

    // ---------------------------------------------------------------- public API

    /// <summary>Read the operating-system part number ($1A $C1), or null if the module does not answer.</summary>
    public async Task<uint?> ReadOsAsync(CancellationToken ct = default)
    {
        try
        {
            var r = await RequestAsync([0x1A, 0xC1], ct);
            if (r.Length >= 6)
                return (uint)(r[2] << 24 | r[3] << 16 | r[4] << 8 | r[5]);
        }
        catch (TimeoutException) { }
        catch (NrcException) { }
        return null;
    }

    /// <summary>Define, pack and start logging <paramref name="slots"/>. Returns once data is flowing (or polling).</summary>
    public async Task StartAsync(IEnumerable<DmaSlot> slots, DpidRate rate, CancellationToken ct = default)
    {
        if (IsRunning)
            throw new InvalidOperationException("Already logging.");
        var wanted = slots.ToList();
        Pack(wanted);                                            // capacity check before touching the bus
        _run = new CancellationTokenSource();
        _clock.Restart();
        try
        {
            SendUsdt(_target.TesterId, [0xAA, 0x00]);           // stop any leftover schedule (no USDT reply)
            await Task.Delay(50, ct);
            _background = TesterPresentLoop(_run.Token);

            // factory DIDs: read each once, drop the ones this ECU does not serve
            var dropped = new List<string>();
            foreach (var s in wanted.Where(s => s.Kind != SlotKind.Address).ToList())
            {
                try { await ReadOnceAsync(s, ct); }
                catch (Exception ex) when (ex is NrcException or TimeoutException)
                {
                    wanted.Remove(s);
                    dropped.Add(s.Name);
                }
            }
            DroppedPids = dropped;
            if (dropped.Count > 0)
                Status?.Invoke($"Not served by this module, skipped: {string.Join(", ", dropped)}");
            if (wanted.Count == 0)
                throw new InvalidOperationException("The module answered none of the selected PIDs.");

            _slots = Pack(wanted);
            _byDpid = _slots.GroupBy(s => s.Dpid).ToDictionary(g => g.Key, g => g.OrderBy(s => s.Offset).ToList());

            foreach (var s in _slots.Where(s => s.Kind == SlotKind.Address))
                await DefineAsync(s, ct);

            bool streamed = false;
            try
            {
                foreach (var (dpid, items) in _byDpid)
                {
                    var req = new List<byte> { 0x2C, dpid };
                    foreach (var s in items) { req.Add((byte)(s.PidId >> 8)); req.Add((byte)s.PidId); }
                    await RequestAsync(req.ToArray(), ct);
                }
                var aa = new List<byte> { 0xAA, (byte)rate };
                aa.AddRange(_byDpid.Keys);
                _streaming = true;                 // accept UUDT from the first frame on
                await ScheduleAsync(aa.ToArray(), ct);
                streamed = true;
            }
            catch (NrcException ex)
            {
                _streaming = false;
                Status?.Invoke($"Streaming refused ({ex.Message}) - polling one PID at a time instead.");
            }

            if (streamed)
            {
                Status?.Invoke($"Streaming {_byDpid.Count} packet(s) on 0x{_target.UudtId:X3}.");
            }
            else
            {
                var token = _run.Token;
                _background = Task.WhenAll(_background, Task.Run(() => PollLoop(token), token));
            }
        }
        catch
        {
            await StopAsync();
            throw;
        }
    }

    public async Task StopAsync()
    {
        var run = _run;
        if (run is null)
            return;
        _run = null;
        _streaming = false;
        run.Cancel();
        try { if (_background is not null) await _background; } catch (OperationCanceledException) { } catch { }
        try
        {
            SendUsdt(_target.TesterId, [0xAA, 0x00]);   // stop sending
            await Task.Delay(20);
            SendUsdt(_target.TesterId, [0x20]);         // return to normal mode (drops the dynamic PIDs)
        }
        catch { /* bus may already be gone */ }
        run.Dispose();
        _clock.Stop();
        Status?.Invoke("Logging stopped.");
    }

    public void Dispose()
    {
        _bus.FrameReceived -= OnFrame;
        if (_run is not null)
            StopAsync().Wait(TimeSpan.FromSeconds(2));
    }

    // ---------------------------------------------------------------- services

    private async Task DefineAsync(DmaSlot s, CancellationToken ct)
    {
        try
        {
            await RequestAsync(Build2D(s, AddressBytes), ct);
        }
        catch (NrcException ex) when (AddressBytes == 3 && ex.Nrc is 0x12 or 0x31)
        {
            AddressBytes = 4;                     // module wants a 32-bit address
            await RequestAsync(Build2D(s, 4), ct);
        }
    }

    public static byte[] Build2D(DmaSlot s, int addrBytes)
    {
        var req = new List<byte> { 0x2D, (byte)(s.PidId >> 8), (byte)s.PidId };
        for (int i = addrBytes - 1; i >= 0; i--)
            req.Add((byte)(s.Address >> (8 * i)));
        req.Add((byte)s.Size);
        return req.ToArray();
    }

    /// <summary>$AA has no USDT positive response (the data IS the answer); only watch for a refusal.</summary>
    private async Task ScheduleAsync(byte[] req, CancellationToken ct)
    {
        Drain();
        SendUsdt(_target.TesterId, req);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(400);
        try
        {
            while (true)
            {
                var r = await _rx.Reader.ReadAsync(cts.Token);
                if (r.Length >= 3 && r[0] == 0x7F && r[1] == 0xAA && r[2] != 0x78)
                    throw new NrcException(0xAA, r[2]);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { /* no refusal = accepted */ }
    }

    /// <summary>Names of selected factory PIDs the module refused at start (empty when all are served).</summary>
    public IReadOnlyList<string> DroppedPids { get; private set; } = [];

    /// <summary>One read of a slot: $01 pp (SAE) or $22 hi lo (enhanced / defined dynamic PID).</summary>
    private async Task<ulong> ReadOnceAsync(DmaSlot s, CancellationToken ct)
    {
        byte[] r;
        int head;
        if (s.Kind == SlotKind.Sae)
        {
            r = await RequestAsync([0x01, (byte)s.PidId], ct);
            head = 2;
        }
        else
        {
            r = await RequestAsync([0x22, (byte)(s.PidId >> 8), (byte)s.PidId], ct);
            head = 3;
        }
        if (r.Length < head + s.Size)
            throw new TimeoutException($"Short reply for {s.Name}.");
        return PidValue.RawFromBytes(r.AsSpan(head, s.Size));
    }

    private async Task PollLoop(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            foreach (var s in _slots)
            {
                if (ct.IsCancellationRequested) return;
                try
                {
                    ulong raw = await ReadOnceAsync(s, ct);
                    Samples?.Invoke(Now, [(s, raw)]);
                }
                catch (OperationCanceledException) { return; }
                catch (Exception ex) { Status?.Invoke($"Poll {s.Name}: {ex.Message}"); await Task.Delay(200, ct); }
            }
        }
    }

    private async Task TesterPresentLoop(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(2000, ct);
                _bus.Send(FunctionalId, false, Pad([0xFE, 0x01, 0x3E]));
            }
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>Optional shared time base (s) so DMA samples line up with other sources; default = time since Start.</summary>
    public Func<double>? TimeSource { get; set; }

    private double Now => TimeSource?.Invoke() ?? _clock.Elapsed.TotalSeconds;

    // ---------------------------------------------------------------- USDT request/response

    /// <summary>Send a USDT request and await its positive response (sid+0x40); NRC → <see cref="NrcException"/>.</summary>
    public async Task<byte[]> RequestAsync(byte[] req, CancellationToken ct = default)
    {
        Drain();
        await SendUsdtAsync(_target.TesterId, req, ct);
        byte sid = req[0];
        var deadline = DateTime.UtcNow + ResponseTimeout;
        while (true)
        {
            var left = deadline - DateTime.UtcNow;
            if (left <= TimeSpan.Zero)
                throw new TimeoutException($"No response to ${sid:X2} from 0x{_target.ResponseId:X3}.");
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(left);
            byte[] r;
            try { r = await _rx.Reader.ReadAsync(cts.Token); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { continue; }
            if (r.Length > 0 && r[0] == (byte)(sid + 0x40))
                return r;
            if (r.Length >= 3 && r[0] == 0x7F && r[1] == sid)
            {
                if (r[2] == 0x78) { deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5); continue; }
                throw new NrcException(sid, r[2]);
            }
        }
    }

    private void Drain()
    {
        while (_rx.Reader.TryRead(out _)) { }
    }

    private static byte[] Pad(ReadOnlySpan<byte> data)
    {
        var f = new byte[8];
        data.CopyTo(f);
        return f;
    }

    private void SendUsdt(uint id, byte[] payload)
    {
        if (payload.Length > 7)
            throw new ArgumentException("Single-frame only here.");
        var f = new byte[8];
        f[0] = (byte)payload.Length;
        payload.CopyTo(f, 1);
        _bus.Send(id, false, f);
    }

    /// <summary>ISO 15765-2 send: single frame, or first frame + flow control + consecutive frames.</summary>
    private async Task SendUsdtAsync(uint id, byte[] payload, CancellationToken ct)
    {
        if (payload.Length <= 7)
        {
            SendUsdt(id, payload);
            return;
        }
        _flowControl = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        var ff = new byte[8];
        ff[0] = (byte)(0x10 | (payload.Length >> 8));
        ff[1] = (byte)payload.Length;
        Array.Copy(payload, 0, ff, 2, 6);
        _bus.Send(id, false, ff);

        int pos = 6, seq = 1;
        while (pos < payload.Length)
        {
            var fc = await _flowControl.Task.WaitAsync(ResponseTimeout, ct);
            _flowControl = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
            if ((fc[0] & 0x0F) == 1) { await Task.Delay(50, ct); continue; } // wait
            if ((fc[0] & 0x0F) != 0) throw new System.IO.IOException("ECU flow-control overflow.");
            int bs = fc.Length > 1 ? fc[1] : 0, stmin = fc.Length > 2 && fc[2] <= 0x7F ? fc[2] : 1;
            int sent = 0;
            while (pos < payload.Length && (bs == 0 || sent < bs))
            {
                var cf = new byte[8];
                cf[0] = (byte)(0x20 | (seq++ & 0x0F));
                int n = Math.Min(7, payload.Length - pos);
                Array.Copy(payload, pos, cf, 1, n);
                pos += n;
                sent++;
                _bus.Send(id, false, cf);
                if (stmin > 0 && pos < payload.Length) await Task.Delay(stmin, ct);
            }
            if (pos < payload.Length && bs != 0) continue;   // next block needs another FC
            break;
        }
        _flowControl = null;
    }

    // ---------------------------------------------------------------- RX

    private void OnFrame(CanFrame f)
    {
        if (f.IsExtended || f.Direction == CanDirection.Tx || f.Data.Length == 0)
            return;
        uint id = f.Identifier & CanFrame.IdentifierMask;
        var d = f.Data;
        if (id == _target.ResponseId)
        {
            switch (d[0] >> 4)
            {
                case 0:
                    int len = d[0] & 0x0F;
                    if (len > 0 && len < d.Length) _rx.Writer.TryWrite(d.AsSpan(1, len).ToArray());
                    break;
                case 1:
                    _ffLen = ((d[0] & 0x0F) << 8) | (d.Length > 1 ? d[1] : 0);
                    _ffBuf = new byte[_ffLen];
                    _ffPos = Math.Min(_ffLen, d.Length - 2);
                    Array.Copy(d, 2, _ffBuf, 0, _ffPos);
                    _bus.Send(_target.TesterId, false, Pad([0x30, 0x00, 0x00]));
                    break;
                case 2:
                    if (_ffBuf is null) break;
                    int n = Math.Min(_ffLen - _ffPos, d.Length - 1);
                    Array.Copy(d, 1, _ffBuf, _ffPos, n);
                    _ffPos += n;
                    if (_ffPos >= _ffLen) { _rx.Writer.TryWrite(_ffBuf); _ffBuf = null; }
                    break;
                case 3:
                    _flowControl?.TrySetResult(d.ToArray());
                    break;
            }
        }
        else if (id == _target.UudtId && _streaming && _byDpid.TryGetValue(d[0], out var items))
        {
            var samples = new List<(DmaSlot, ulong)>(items.Count);
            foreach (var s in items)
                if (1 + s.Offset + s.Size <= d.Length)
                    samples.Add((s, PidValue.RawFromBytes(d.AsSpan(1 + s.Offset, s.Size))));
            if (samples.Count > 0)
                Samples?.Invoke(Now, samples);
        }
    }
}
