using System.Globalization;
using System.IO;
using System.Text;

namespace IxxatCanTool.Diag;

/// <summary>How a factory PID is read from the module.</summary>
public enum FactoryService
{
    /// <summary>SAE J1979 mode $01 PID (1 byte id), e.g. RPM $0C.</summary>
    Sae,
    /// <summary>GM enhanced PID read with $22 (2 byte DID), e.g. KNKRET $12D9.</summary>
    Enhanced,
}

/// <summary>Data type of a factory PID (EFILive .pmm record, byte +0x28).</summary>
public enum FactoryType { Sed = 1, Signed = 3, Unsigned = 4, State = 5, Packet = 6 }

/// <summary>One EFILive factory PID: a module DID plus its scaling, or a bit/byte field of a packet DID.</summary>
public sealed class FactoryPid
{
    public required string Name { get; init; }
    public string Description { get; set; } = "";
    public required uint Did { get; init; }
    public required FactoryService Service { get; init; }
    public required FactoryType Type { get; init; }
    public double Scale { get; init; } = 1;
    public double Offset { get; init; }
    public string Units { get; init; } = "";
    public int Decimals { get; init; }
    /// <summary>LSB position of this field inside the DID's value (sub-fields only).</summary>
    public int Shift { get; init; }
    /// <summary>Field width in bits.</summary>
    public int Width { get; init; }
    /// <summary>Bytes the DID returns.</summary>
    public int Bytes { get; init; }
    public FactoryPid? Parent { get; set; }
    public bool IsSubField => Parent is not null;
    public FactoryPid Source => Parent ?? this;
    public bool IsDiscrete => Type is FactoryType.Sed or FactoryType.State or FactoryType.Packet || Width == 1;
    public string ServiceText => Service == FactoryService.Sae ? $"$01 {Did:X2}" : $"$22 {Did:X4}";

    /// <summary>Engineering value from the raw big-endian value of the SOURCE DID.</summary>
    public double Decode(ulong sourceRaw)
    {
        int width = Width is > 0 and <= 64 ? Width : Bytes * 8;
        ulong mask = width >= 64 ? ulong.MaxValue : (1UL << width) - 1;
        ulong raw = (sourceRaw >> Shift) & mask;
        if (Type is FactoryType.Sed or FactoryType.State or FactoryType.Packet)
            return raw;
        double x = Type == FactoryType.Signed && (raw & (1UL << (width - 1))) != 0 ? (long)raw - (1L << width) : raw;
        return x * Scale + Offset;
    }

    public string Format(double v) => Type switch
    {
        FactoryType.Packet => "0x" + ((ulong)v).ToString(Bytes <= 1 ? "X2" : "X4", CultureInfo.InvariantCulture),
        FactoryType.Sed or FactoryType.State => ((long)v).ToString(CultureInfo.InvariantCulture),
        _ => v.ToString("F" + Math.Clamp(Decimals, 0, 4), CultureInfo.InvariantCulture),
    };
}

/// <summary>
/// Reads EFILive's factory PID maps (<c>EFILive\V8\Config\&lt;ctrl&gt;.pmm</c>) and PID descriptions
/// (<c>EFILive\V8\Documents\Pid Descriptions\&lt;ctrl&gt;_Desc.txt</c>) from the local EFILive install.
/// The .pmm is EFILive's chained byte cipher (8-byte key, ciphertext chaining - decrypting the whole file in
/// one pass self-synchronises). PID records are 0x36 bytes:
/// <c>name[12] | did u32 LE | scale f32 | offset f32 | units[12] | group u16 | type u16 | svc u8 0 |
/// decimals u8 | shift u8 | width u8 | bytes u8 | ...</c>; svc high nibble 1 = SAE $01, 2 = GM $22,
/// 4 = EFILive-internal (not readable by DID); low nibble 2 = packet parent, odd = sub-field.
/// </summary>
public static class EfiLiveFactoryPids
{
    private static readonly byte[] Key = [0xBA, 0xD2, 0x83, 0x59, 0xCC, 0x93, 0xA2, 0xF6];
    private const int RecordSize = 0x36;

    public static IEnumerable<string> InstallFolders()
    {
        foreach (var pf in new[] { Environment.SpecialFolder.ProgramFilesX86, Environment.SpecialFolder.ProgramFiles })
        {
            var root = Environment.GetFolderPath(pf);
            if (!string.IsNullOrEmpty(root))
                yield return Path.Combine(root, "EFILive", "V8");
        }
    }

    /// <summary>Path of &lt;controller&gt;.pmm in the EFILive install, or null.</summary>
    public static string? FindMap(string controller) =>
        InstallFolders().Select(f => Path.Combine(f, "Config", controller + ".pmm")).FirstOrDefault(File.Exists);

    public static List<FactoryPid> Load(string controller)
    {
        var path = FindMap(controller) ?? throw new FileNotFoundException($"EFILive {controller}.pmm not found.");
        var pids = Parse(Decrypt(File.ReadAllBytes(path)));
        var desc = InstallFolders()
            .Select(f => Path.Combine(f, "Documents", "Pid Descriptions", controller + "_Desc.txt"))
            .FirstOrDefault(File.Exists);
        if (desc is not null)
            ApplyDescriptions(pids, File.ReadAllLines(desc, Encoding.Latin1));
        return pids;
    }

    public static byte[] Decrypt(byte[] data)
    {
        var k = Key.Select(b => (byte)(b ^ 0x96)).ToArray();
        int acc = (0x5A + k.Sum(b => b)) & 0xFF;
        var output = new byte[data.Length];
        for (int n = 0; n < data.Length; n++)
        {
            int c = data[n];
            for (int i = 7; i >= 0; i--)
                c = (i & 1) != 0 ? c ^ k[i] : (c - k[i]) & 0xFF;
            output[n] = (byte)(c ^ acc);
            acc = data[n];
        }
        return output;
    }

    /// <summary>Inverse of <see cref="Decrypt"/> (used by tests to build a map).</summary>
    public static byte[] Encrypt(byte[] plain)
    {
        var k = Key.Select(b => (byte)(b ^ 0x96)).ToArray();
        int acc = (0x5A + k.Sum(b => b)) & 0xFF;
        var output = new byte[plain.Length];
        for (int n = 0; n < plain.Length; n++)
        {
            int c = plain[n] ^ acc;
            for (int i = 0; i < 8; i++)
                c = (i & 1) != 0 ? c ^ k[i] : (c + k[i]) & 0xFF;
            output[n] = (byte)c;
            acc = c;
        }
        return output;
    }

    private static bool NameAt(byte[] p, int i)
    {
        if (i < 0 || i + 12 > p.Length || p[i] < 'A' || p[i] > 'Z') return false;
        int z = Array.IndexOf(p, (byte)0, i, 12);
        if (z < 0) return false;
        for (int j = i; j < z; j++)
        {
            byte c = p[j];
            if (!(c is >= (byte)'0' and <= (byte)'9' || c is >= (byte)'A' and <= (byte)'Z' || c == '_')) return false;
        }
        for (int j = z; j < i + 12; j++) if (p[j] != 0) return false;
        return true;
    }

    /// <summary>Find every run of 0x36-byte PID records in a decrypted map and keep the module-readable ones.</summary>
    public static List<FactoryPid> Parse(byte[] p)
    {
        var result = new List<FactoryPid>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        int i = 0;
        while (i + 2 * RecordSize <= p.Length)
        {
            if (!(NameAt(p, i) && NameAt(p, i + RecordSize))) { i++; continue; }
            int j = i;
            while (NameAt(p, j - RecordSize)) j -= RecordSize;
            FactoryPid? packet = null;
            for (; j + RecordSize <= p.Length && NameAt(p, j); j += RecordSize)
            {
                var pid = ReadRecord(p, j, packet);
                if (pid is null) continue;
                if (pid.Type == FactoryType.Packet) packet = pid;
                else if (!pid.IsSubField) packet = null;
                if (seen.Add(pid.Name)) result.Add(pid);
            }
            i = j;
        }
        return result;
    }

    private static FactoryPid? ReadRecord(byte[] p, int at, FactoryPid? packet)
    {
        string name = Encoding.ASCII.GetString(p, at, Array.IndexOf(p, (byte)0, at, 12) - at);
        uint did = BitConverter.ToUInt32(p, at + 0x0C);
        float scale = BitConverter.ToSingle(p, at + 0x10);
        float offset = BitConverter.ToSingle(p, at + 0x14);
        int uz = Array.IndexOf(p, (byte)0, at + 0x18, 12);
        string units = Encoding.Latin1.GetString(p, at + 0x18, (uz < 0 ? at + 0x24 : uz) - (at + 0x18));
        int type = p[at + 0x28];
        int svc = p[at + 0x2A];
        FactoryService service;
        switch (svc >> 4)
        {
            case 1: service = FactoryService.Sae; break;
            case 2: service = FactoryService.Enhanced; break;
            default: return null;                     // EFILive-internal / calculated: no DID to read
        }
        if (!Enum.IsDefined(typeof(FactoryType), type) || did == 0 || did > 0xFFFF) return null;
        if (service == FactoryService.Sae && did > 0xFF) return null;
        bool sub = (svc & 1) != 0;
        int bytes = p[at + 0x2F];
        if (bytes is < 1 or > 4) return null;
        FactoryPid? parent = sub && packet is not null && packet.Did == did && packet.Service == service ? packet : null;
        if (sub && parent is null) return null;
        return new FactoryPid
        {
            Name = name,
            Did = did,
            Service = service,
            Type = (FactoryType)type,
            Scale = float.IsFinite(scale) && scale != 0 ? scale : 1,
            Offset = float.IsFinite(offset) ? offset : 0,
            Units = units == "." ? "" : units,
            Decimals = p[at + 0x2C],
            Shift = sub ? p[at + 0x2D] : 0,
            Width = sub ? p[at + 0x2E] : bytes * 8,
            Bytes = bytes,
            Parent = parent,
        };
    }

    /// <summary><c>NAME="Description",0,0</c> and <c>PARENT.CHILD="..."</c> lines.</summary>
    public static void ApplyDescriptions(IEnumerable<FactoryPid> pids, IEnumerable<string> lines)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in lines)
        {
            int eq = line.IndexOf('=');
            if (eq <= 0) continue;
            int q1 = line.IndexOf('"', eq);
            int q2 = q1 >= 0 ? line.IndexOf('"', q1 + 1) : -1;
            if (q2 <= q1) continue;
            string key = line[..eq].Trim();
            int dot = key.LastIndexOf('.');
            if (dot >= 0) key = key[(dot + 1)..];
            map.TryAdd(key, line[(q1 + 1)..q2]);
        }
        foreach (var p in pids)
            if (map.TryGetValue(p.Name, out var d)) p.Description = d;
    }
}
