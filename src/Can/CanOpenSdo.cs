using System.Threading;
using System.Threading.Tasks;

namespace IxxatCanTool.Can;

/// <summary>
/// Minimal CANopen client for the tool's keypad-config panel. The app is otherwise
/// frame-oriented (send bytes / see bytes); this adds just enough of CiA 301 to
/// configure a Blink Marine PKP-SI keypad: expedited SDO download/upload (values up to
/// 4 bytes — every keypad config object is 1-4 bytes), NMT, and raw PDO sends.
///
/// It never touches the VCI SDK directly: it builds frames with the pure static
/// helpers below (so they are unit-testable), sends via <see cref="ICanAdapter.Send"/>,
/// and correlates the reply by subscribing to <see cref="ICanAdapter.FrameReceived"/>
/// for the duration of one transaction (the adapter can be swapped between calls, so we
/// re-read it through a provider and re-subscribe each time).
///
/// Segmented transfers (the multi-frame identity strings 1008h/100Bh/2200h) are NOT
/// implemented — every configuration write and the numeric read-backs are expedited.
/// </summary>
public sealed class CanOpenSdo
{
    private readonly Func<ICanAdapter?> _busProvider;

    public CanOpenSdo(Func<ICanAdapter?> busProvider) => _busProvider = busProvider;

    // ---- COB-IDs -----------------------------------------------------------------
    public static uint SdoRequestId(byte node) => 0x600u + node;   // client -> server
    public static uint SdoResponseId(byte node) => 0x580u + node;  // server -> client
    public const uint NmtId = 0x000;

    // ---- pure frame builders (unit-tested) --------------------------------------

    /// <summary>Expedited SDO download (write). <paramref name="value"/> must be 1..4 bytes.</summary>
    public static (uint Id, byte[] Data) BuildDownload(byte node, ushort index, byte sub, byte[] value)
    {
        if (value.Length is < 1 or > 4)
            throw new ArgumentException("Expedited SDO value must be 1..4 bytes", nameof(value));
        // ccs=1, n = 4-len (unused bytes), e=1 (expedited), s=1 (size set) -> 0x23 | ((4-len)<<2)
        byte cmd = (byte)(0x23 | ((4 - value.Length) << 2));
        var data = new byte[8];
        data[0] = cmd;
        data[1] = (byte)(index & 0xFF);
        data[2] = (byte)(index >> 8);
        data[3] = sub;
        Array.Copy(value, 0, data, 4, value.Length);
        return (SdoRequestId(node), data);
    }

    /// <summary>SDO upload request (read).</summary>
    public static (uint Id, byte[] Data) BuildUpload(byte node, ushort index, byte sub)
    {
        var data = new byte[8];
        data[0] = 0x40;                 // ccs=2 (upload request)
        data[1] = (byte)(index & 0xFF);
        data[2] = (byte)(index >> 8);
        data[3] = sub;
        return (SdoRequestId(node), data);
    }

    /// <summary>NMT command (0x000): 01 start, 80 pre-op, 81 reset, 02 stop; node 0 = all.</summary>
    public static (uint Id, byte[] Data) BuildNmt(byte command, byte node)
        => (NmtId, new byte[] { command, node });

    /// <summary>True when a server reply echoes this index/sub (download ack, upload data, or abort).</summary>
    public static bool ReplyMatches(CanFrame f, byte node, ushort index, byte sub)
        => !f.IsExtended && f.Identifier == SdoResponseId(node) && f.Data.Length >= 4
           && f.Data[1] == (byte)(index & 0xFF) && f.Data[2] == (byte)(index >> 8) && f.Data[3] == sub;

    public static bool IsAbort(byte cmd) => (cmd & 0xE0) == 0x80;

    /// <summary>Extract the payload of an expedited upload reply (0x4F/0x4B/0x47/0x43).</summary>
    public static byte[] UploadPayload(byte[] data)
    {
        byte cmd = data[0];
        // expedited + size-set: len = 4 - n, n = (cmd>>2)&3
        int len = ((cmd & 0x02) != 0 && (cmd & 0x01) != 0) ? 4 - ((cmd >> 2) & 0x3) : 4;
        len = Math.Clamp(len, 0, 4);
        var outv = new byte[len];
        Array.Copy(data, 4, outv, 0, len);
        return outv;
    }

    // ---- live transactions -------------------------------------------------------

    private ICanAdapter Bus() =>
        _busProvider() ?? throw new InvalidOperationException("Not connected to a CAN adapter.");

    public void Nmt(byte command, byte node)
    {
        var (id, data) = BuildNmt(command, node);
        Bus().Send(id, extended: false, data);
    }

    public void SendRaw(uint id, byte[] data) => Bus().Send(id, extended: false, data);

    public Task DownloadAsync(byte node, ushort index, byte sub, byte[] value, int timeoutMs = 700)
        => TransactAsync(node, index, sub, BuildDownload(node, index, sub, value), expectUpload: false, timeoutMs);

    public async Task<byte[]> UploadAsync(byte node, ushort index, byte sub, int timeoutMs = 700)
    {
        var frame = await TransactCoreAsync(node, index, sub, BuildUpload(node, index, sub), timeoutMs);
        return UploadPayload(frame.Data);
    }

    private async Task TransactAsync(byte node, ushort index, byte sub,
        (uint Id, byte[] Data) req, bool expectUpload, int timeoutMs)
        => await TransactCoreAsync(node, index, sub, req, timeoutMs);

    private async Task<CanFrame> TransactCoreAsync(byte node, ushort index, byte sub,
        (uint Id, byte[] Data) req, int timeoutMs)
    {
        var bus = Bus();
        var tcs = new TaskCompletionSource<CanFrame>(TaskCreationOptions.RunContinuationsAsynchronously);

        void Handler(CanFrame f)
        {
            // Ignore the self-received echo of our own request (matches on the RESPONSE COB-ID).
            if (f.Direction == CanDirection.Tx) return;
            if (ReplyMatches(f, node, index, sub))
                tcs.TrySetResult(f);
        }

        bus.FrameReceived += Handler;
        try
        {
            bus.Send(req.Id, extended: false, req.Data);
            var done = await Task.WhenAny(tcs.Task, Task.Delay(timeoutMs));
            if (done != tcs.Task)
                throw new TimeoutException(
                    $"No SDO reply from node 0x{node:X2} for object {index:X4}:{sub:X2} within {timeoutMs} ms.");

            var frame = tcs.Task.Result;
            if (IsAbort(frame.Data[0]))
            {
                uint code = (uint)(frame.Data[4] | (frame.Data[5] << 8) | (frame.Data[6] << 16) | (frame.Data[7] << 24));
                throw new SdoAbortException(index, sub, code);
            }
            return frame;
        }
        finally
        {
            bus.FrameReceived -= Handler;
        }
    }
}

/// <summary>A CANopen SDO abort (server rejected the transfer) with the standard abort code.</summary>
public sealed class SdoAbortException(ushort index, byte sub, uint abortCode)
    : Exception($"SDO abort on {index:X4}:{sub:X2} — code 0x{abortCode:X8} ({Describe(abortCode)})")
{
    public ushort Index { get; } = index;
    public byte Sub { get; } = sub;
    public uint AbortCode { get; } = abortCode;

    private static string Describe(uint code) => code switch
    {
        0x06010000 => "unsupported access",
        0x06010001 => "read on write-only object",
        0x06010002 => "write on read-only object",
        0x06020000 => "object does not exist",
        0x06090011 => "sub-index does not exist",
        0x06090030 => "value range exceeded",
        0x06090031 => "value too high",
        0x06090032 => "value too low",
        0x08000000 => "general error",
        _ => "see CiA 301"
    };
}
