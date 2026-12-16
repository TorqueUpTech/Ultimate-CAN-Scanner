using System.Globalization;

namespace IxxatCanTool.Diag;

/// <summary>Turns a PID's raw memory bytes into its engineering value (EFILive PIDs.ini semantics).</summary>
public static class PidValue
{
    /// <summary>Raw big-endian unsigned value of the source PID's bytes.</summary>
    public static ulong RawFromBytes(ReadOnlySpan<byte> bytes)
    {
        ulong v = 0;
        foreach (var b in bytes) v = (v << 8) | b;
        return v;
    }

    /// <summary>
    /// The numeric value of <paramref name="pid"/> given the raw value of its SOURCE (itself, or the
    /// PKT parent for a sub-PID). Units = X*Factor+Offset; SNM is two's complement over the field width;
    /// flag 0x0002 inverts the raw value first; FLT is an IEEE float over 32 bits.
    /// </summary>
    public static double Decode(DmaPid pid, ulong sourceRaw)
    {
        int width = pid.SizeBits;
        ulong raw = sourceRaw;
        if (pid.BitLo >= 0)
        {
            width = pid.BitHi - pid.BitLo + 1;
            raw = (sourceRaw >> pid.BitLo) & Mask(width);
        }
        else
        {
            raw &= Mask(width);
        }

        if ((pid.Flags & 0x0002) != 0)
            raw = ~raw & Mask(width);

        double x;
        if (pid.Type == PidType.Flt && width == 32)
            x = BitConverter.Int32BitsToSingle((int)(uint)raw);
        else if (pid.Type == PidType.Snm && width < 64 && (raw & (1UL << (width - 1))) != 0)
            x = (long)raw - (1L << width);
        else
            x = raw;

        return pid.Type is PidType.Sed or PidType.Pkt ? x : x * pid.Factor + pid.Offset;
    }

    public static string Format(DmaPid pid, double value, PidCatalog catalog)
    {
        if (pid.Type == PidType.Sed && pid.SedName is not null && catalog.Seds.TryGetValue(pid.SedName, out var sed))
            return sed.Text((long)value);
        if (pid.Type == PidType.Pkt)
            return "0x" + ((ulong)value).ToString(pid.SizeBits <= 8 ? "X2" : pid.SizeBits <= 16 ? "X4" : "X8", CultureInfo.InvariantCulture);
        int prec = Math.Clamp(pid.Precision, 0, 6);
        return value.ToString("F" + prec, CultureInfo.InvariantCulture);
    }

    private static ulong Mask(int bits) => bits >= 64 ? ulong.MaxValue : (1UL << bits) - 1;
}
