using System.Globalization;
using System.IO;
using System.Text;

namespace IxxatCanTool.Diag;

/// <summary>EFILive PID data type (the "Type" column of a [Dma] row).</summary>
public enum PidType { Unm, Snm, Sed, Pkt, Flt }

/// <summary>One state-encoded-data (SED) enum, e.g. <c>WB_SRC = 0=Off 1=Analog 2=CAN 3=Fallbk</c>.</summary>
public sealed class SedEnum
{
    public SedEnum(string name, IReadOnlyDictionary<long, string> states) { Name = name; States = states; }
    public string Name { get; }
    public IReadOnlyDictionary<long, string> States { get; }
    public string Text(long raw) => States.TryGetValue(raw, out var s) ? s : raw.ToString(CultureInfo.InvariantCulture);
}

/// <summary>
/// One EFILive user DMA PID: a RAM address per OS plus scaling. A sub-PID (PRN "+") reads a bit
/// range of its PKT parent's raw value, so it has no address of its own.
/// </summary>
public sealed class DmaPid
{
    public required string Name { get; init; }
    public required PidType Type { get; init; }
    /// <summary>Data width in bits (8/16/32). For a sub-PID: the PARENT's width.</summary>
    public int SizeBits { get; init; }
    /// <summary>Sub-PID bit range (inclusive, LSB-numbered) inside the parent raw value; -1 when not a sub-PID.</summary>
    public int BitLo { get; init; } = -1;
    public int BitHi { get; init; } = -1;
    public int Flags { get; init; }
    public double Factor { get; init; } = 1.0;
    public double Offset { get; init; }
    public double? Min { get; init; }
    public double? Max { get; init; }
    public int Precision { get; init; } = 2;
    public string Units { get; init; } = "";
    public string Description { get; init; } = "";
    /// <summary>SED enum name when <see cref="Type"/> is <see cref="PidType.Sed"/>.</summary>
    public string? SedName { get; init; }
    public DmaPid? Parent { get; set; }
    public List<DmaPid> Children { get; } = [];
    /// <summary>OS number (decimal string) -> RAM address. Missing / "." = not available on that OS.</summary>
    public Dictionary<string, uint> Addresses { get; } = new(StringComparer.Ordinal);

    public bool IsSubPid => Parent is not null;
    public int SizeBytes => SizeBits / 8;

    /// <summary>The PID that owns the memory read (itself, or the parent for a sub-PID).</summary>
    public DmaPid Source => Parent ?? this;

    public uint? AddressFor(string os) => Source.Addresses.TryGetValue(os, out var a) ? a : null;
}

/// <summary>A parsed EFILive controller PID file (E38.ini / E40.ini / T43.ini) plus SED.ini.</summary>
public sealed class PidCatalog
{
    public required string Controller { get; init; }
    public required IReadOnlyList<string> OperatingSystems { get; init; }
    public required IReadOnlyList<DmaPid> Pids { get; init; }
    public required IReadOnlyDictionary<string, SedEnum> Seds { get; init; }

    /// <summary>PIDs readable on <paramref name="os"/> (address known), parents before their sub-PIDs.</summary>
    public IEnumerable<DmaPid> AvailableOn(string os) => Pids.Where(p => p.AddressFor(os) is not null);
}

/// <summary>
/// Reads EFILive V8 "User Defined PIDs" files. Format (EFILive PIDs.ini header):
/// <c>[Dma]</c> rows <c>NAME = PRN Flags Type Size Factor Offset Min Max Prec Units Group "Description"</c>
/// (sub-PIDs indented with PRN <c>+</c> and Size <c>lsb:msb</c>), <c>[Dma_OS]</c> <c>OS = n n n ...</c>,
/// and <c>[Dma_Addr]</c> <c>NAME = hex hex ... ; comment</c> in the same column order ("." = n/a).
/// </summary>
public static class EfiLivePidFile
{
    /// <summary>EFILive's default user-PID folder (Documents\EFILive\V8\User Defined PIDs).</summary>
    public static string DefaultFolder =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "EFILive", "V8", "User Defined PIDs");

    public static PidCatalog Load(string controllerIniPath, string? sedIniPath = null)
    {
        string controller = Path.GetFileNameWithoutExtension(controllerIniPath);
        sedIniPath ??= Path.Combine(Path.GetDirectoryName(controllerIniPath) ?? "", "SED.ini");
        var seds = File.Exists(sedIniPath) ? ParseSed(File.ReadAllLines(sedIniPath, Encoding.Latin1)) : new Dictionary<string, SedEnum>();
        return Parse(controller, File.ReadAllLines(controllerIniPath, Encoding.Latin1), seds);
    }

    public static PidCatalog Parse(string controller, IEnumerable<string> lines, IReadOnlyDictionary<string, SedEnum>? seds = null)
    {
        var pids = new List<DmaPid>();
        var byName = new Dictionary<string, DmaPid>(StringComparer.OrdinalIgnoreCase);
        var osList = new List<string>();
        var addrRows = new List<(string Name, string[] Cols)>();
        string section = "";
        DmaPid? lastParent = null;

        foreach (var rawLine in lines)
        {
            var line = rawLine.TrimEnd();
            var trimmed = line.TrimStart();
            if (trimmed.Length == 0 || trimmed.StartsWith(';'))
                continue;
            if (trimmed.StartsWith('['))
            {
                int close = trimmed.IndexOf(']');
                section = close > 0 ? trimmed[1..close].Trim() : "";
                continue;
            }
            int eq = trimmed.IndexOf('=');
            if (eq <= 0)
                continue;
            string name = trimmed[..eq].Trim();
            string rest = trimmed[(eq + 1)..];

            if (section.Equals("Dma", StringComparison.OrdinalIgnoreCase))
            {
                var pid = ParseDmaRow(name, rest, lastParent);
                if (pid is null)
                    continue;
                if (pid.IsSubPid)
                    pid.Parent!.Children.Add(pid);
                else
                    lastParent = pid.Type == PidType.Pkt ? pid : null;
                pids.Add(pid);
                byName[pid.Name] = pid;
            }
            else if (section.Equals("Dma_OS", StringComparison.OrdinalIgnoreCase) && name.Equals("OS", StringComparison.OrdinalIgnoreCase))
            {
                osList.AddRange(StripComment(rest).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            }
            else if (section.Equals("Dma_Addr", StringComparison.OrdinalIgnoreCase))
            {
                addrRows.Add((name, StripComment(rest).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)));
            }
        }

        foreach (var (name, cols) in addrRows)
        {
            if (!byName.TryGetValue(name, out var pid) || pid.IsSubPid)
                continue;
            for (int i = 0; i < cols.Length && i < osList.Count; i++)
                if (cols[i] != "." && uint.TryParse(cols[i], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var a))
                    pid.Addresses[osList[i]] = a;
        }

        return new PidCatalog
        {
            Controller = controller,
            OperatingSystems = osList,
            Pids = pids,
            Seds = seds ?? new Dictionary<string, SedEnum>(),
        };
    }

    private static string StripComment(string s)
    {
        int c = s.IndexOf(';');
        return c >= 0 ? s[..c] : s;
    }

    /// <summary>Whitespace tokenizer that keeps a "quoted description" as one token.</summary>
    internal static List<string> Tokenize(string s)
    {
        var toks = new List<string>();
        int i = 0;
        while (i < s.Length)
        {
            if (char.IsWhiteSpace(s[i])) { i++; continue; }
            if (s[i] == '"')
            {
                int end = s.IndexOf('"', i + 1);
                if (end < 0) end = s.Length;
                toks.Add(s[(i + 1)..end]);
                i = end + 1;
                continue;
            }
            int start = i;
            while (i < s.Length && !char.IsWhiteSpace(s[i])) i++;
            toks.Add(s[start..i]);
        }
        return toks;
    }

    private static DmaPid? ParseDmaRow(string name, string rest, DmaPid? lastParent)
    {
        // PRN Flags Type Size Factor Offset Min Max Prec Units Group "Description"
        var t = Tokenize(rest);
        if (t.Count < 4)
            return null;
        bool sub = t[0] == "+";
        if (sub && lastParent is null)
            return null;
        if (!TryType(t[2], out var type))
            return null;

        string F(int i) => i < t.Count ? t[i] : ".";
        double? D(int i) => F(i) != "." && double.TryParse(F(i), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : null;

        int bitLo = -1, bitHi = -1, sizeBits;
        string size = t[3];
        if (size.Contains(':'))
        {
            var parts = size.Split(':');
            bitLo = int.Parse(parts[0], CultureInfo.InvariantCulture);
            bitHi = int.Parse(parts[1], CultureInfo.InvariantCulture);
            if (bitHi < bitLo) (bitLo, bitHi) = (bitHi, bitLo);
            sizeBits = lastParent?.SizeBits ?? 16;
        }
        else
        {
            sizeBits = int.TryParse(size, NumberStyles.Integer, CultureInfo.InvariantCulture, out var sb) ? sb : 16;
            if (sub)
            {   // whole-width sub-PID: the full parent value
                bitLo = 0;
                bitHi = sizeBits - 1;
                sizeBits = lastParent!.SizeBits;
            }
        }

        string factorTok = F(4);
        string units = F(9);
        return new DmaPid
        {
            Name = name,
            Type = type,
            SizeBits = sizeBits,
            BitLo = bitLo,
            BitHi = bitHi,
            Flags = int.TryParse(F(1), NumberStyles.Integer, CultureInfo.InvariantCulture, out var fl) ? fl : 0,
            SedName = type == PidType.Sed ? factorTok : null,
            Factor = type == PidType.Sed ? 1.0 : D(4) ?? 1.0,
            Offset = type == PidType.Sed ? 0.0 : D(5) ?? 0.0,
            Min = D(6),
            Max = D(7),
            Precision = (int)(D(8) ?? 2),
            Units = units == "." ? "" : units,
            Description = t.Count > 11 ? t[^1] : "",
            Parent = sub ? lastParent : null,
        };
    }

    private static bool TryType(string s, out PidType type)
    {
        switch (s.ToUpperInvariant())
        {
            case "UNM": type = PidType.Unm; return true;
            case "SNM": type = PidType.Snm; return true;
            case "SED": type = PidType.Sed; return true;
            case "PKT": type = PidType.Pkt; return true;
            case "FLT": type = PidType.Flt; return true;
            default: type = PidType.Unm; return false;
        }
    }

    /// <summary>
    /// SED.ini: the [SED] section's one-line form <c>NAME = 0=Off 1=On</c>. The multi-line sections
    /// (<c>[FUEL_STATUS]</c> with <c>1 = Open Loop</c> rows) are read too and override the short form.
    /// </summary>
    public static Dictionary<string, SedEnum> ParseSed(IEnumerable<string> lines)
    {
        var result = new Dictionary<string, SedEnum>(StringComparer.OrdinalIgnoreCase);
        string section = "";
        Dictionary<long, string>? block = null;

        void FlushBlock()
        {
            if (block is { Count: > 0 } && section.Length > 0 && !section.Equals("SED", StringComparison.OrdinalIgnoreCase))
                result[section] = new SedEnum(section, block);
            block = null;
        }

        foreach (var raw in lines)
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith(';'))
                continue;
            if (line.StartsWith('['))
            {
                FlushBlock();
                int close = line.IndexOf(']');
                section = close > 0 ? line[1..close].Trim() : "";
                block = new Dictionary<long, string>();
                continue;
            }
            int eq = line.IndexOf('=');
            if (eq <= 0)
                continue;
            string key = line[..eq].Trim();
            string val = StripComment(line[(eq + 1)..]).Trim();
            if (section.Equals("SED", StringComparison.OrdinalIgnoreCase))
            {
                var states = new Dictionary<long, string>();
                foreach (var tok in val.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
                {
                    int e2 = tok.IndexOf('=');
                    if (e2 > 0 && long.TryParse(tok[..e2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var n))
                        states[n] = tok[(e2 + 1)..];
                }
                if (states.Count > 0 && !result.ContainsKey(key))
                    result[key] = new SedEnum(key, states);
            }
            else if (block is not null && long.TryParse(key, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n2))
            {
                block[n2] = val;
            }
        }
        FlushBlock();
        return result;
    }
}
