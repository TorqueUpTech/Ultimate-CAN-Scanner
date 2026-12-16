using IxxatCanTool.Can;

namespace IxxatCanTool.Logging;

/// <summary>
/// Generates a synthetic Haltech broadcast trace (Haltech_dash.dbc, 0x360-0x6F8,
/// 1 Mbit/s, 11-bit, BIG-ENDIAN byte-aligned) for replaying to a dash with no ECU
/// attached. The values trace a ~60 s drive cycle: idle -> two neutral blips ->
/// accelerate through the gears with boost building to ~18 psi -> cruise -> decel
/// to idle, with temperatures warming through the run and the indicators blinking
/// once each. Frames are written with <see cref="TraceLogger"/> so the file is the
/// native CAN-Tool CSV (<c>Time(s),Dir,ID,Type,DLC,Data</c>) that
/// <see cref="LogFile"/> replays. Bitrate is not in the file - the adapter sets it.
///
/// Ported from tools/gen_haltech_sample.py in the Haltech-7 dash project.
/// </summary>
public static class HaltechSampleGenerator
{
    private const double Dt = 0.01;     // 10 ms base tick (100 Hz)
    private const double Baro = 101.3;  // kPa atmospheric

    /// <summary>Generate the drive cycle and write it to <paramref name="path"/>.</summary>
    public static void Write(string path, double durationSec = 60.0)
    {
        var logger = new TraceLogger();
        logger.Start(path);
        try
        {
            foreach (var f in Generate(durationSec))
                logger.Log(f);
        }
        finally
        {
            logger.Stop();
        }
    }

    /// <summary>Build the ordered frame list for the drive cycle.</summary>
    public static IReadOnlyList<CanFrame> Generate(double durationSec = 60.0)
    {
        var frames = new List<CanFrame>();
        int steps = (int)Math.Round(durationSec / Dt);

        // id, encoder, period in 10 ms ticks (50 Hz=2, 20 Hz=5, 10 Hz=10)
        (uint id, Func<double, byte[]> enc, int period)[] defs =
        {
            (0x360, Frame360, 2), (0x370, Frame370, 2), (0x470, Frame470, 2),
            (0x361, Frame361, 5), (0x372, Frame372, 5), (0x3E0, Frame3E0, 5),
            (0x3E1, Frame3E1, 5), (0x6F4, Frame6F4, 5),
            (0x36E, Frame36E, 10), (0x373, Frame373, 10), (0x3E2, Frame3E2, 10),
            (0x3E4, Frame3E4, 10), (0x3E7, Frame3E7, 10), (0x6F3, Frame6F3, 10),
            (0x6F8, Frame6F8, 10),
        };

        for (int step = 0; step <= steps; step++)
        {
            double t = step * Dt;
            foreach (var (id, enc, period) in defs)
            {
                if (step % period != 0)
                    continue;
                frames.Add(new CanFrame
                {
                    TimeStamp = t,
                    Direction = CanDirection.Rx,
                    Identifier = id,
                    IsExtended = false,
                    IsRemote = false,
                    Data = enc(t),
                });
            }
        }
        return frames;
    }

    // ---- piecewise-linear keyframe helper ---------------------------------
    private static double Lerp(double t, (double t, double v)[] pts)
    {
        if (t <= pts[0].t) return pts[0].v;
        if (t >= pts[^1].t) return pts[^1].v;
        for (int i = 0; i < pts.Length - 1; i++)
        {
            var (t0, v0) = pts[i];
            var (t1, v1) = pts[i + 1];
            if (t0 <= t && t <= t1)
            {
                double f = t1 > t0 ? (t - t0) / (t1 - t0) : 0.0;
                return v0 + (v1 - v0) * f;
            }
        }
        return pts[^1].v;
    }

    // ---- drive-cycle signals (functions of time) --------------------------
    private static double Rpm(double t)
    {
        if (t < 8) return 850;
        if (t < 14) return Lerp(t, new[] { (8.0, 850.0), (9.5, 5200.0), (11.0, 1100.0), (12.0, 5000.0), (13.0, 1100.0), (14.0, 850.0) });
        if (t < 45)
        {
            double cyc = (t - 15) % 6.0;
            return Lerp(cyc, new[] { (0.0, 3500.0), (4.5, 6500.0), (4.6, 3600.0), (6.0, 4200.0) });
        }
        if (t < 55) return 3000;
        return Lerp(t, new[] { (55.0, 3000.0), (58.0, 1400.0), (60.0, 850.0) });
    }

    private static double Tps(double t)
    {
        if (t < 8) return 0;
        if (t < 14) return Lerp(t, new[] { (8.0, 0.0), (9.5, 90.0), (11.0, 0.0), (12.0, 85.0), (13.0, 0.0), (14.0, 0.0) });
        if (t < 45) return 100;
        if (t < 55) return 22;
        return Lerp(t, new[] { (55.0, 22.0), (56.5, 0.0), (60.0, 0.0) });
    }

    private static double Speed(double t)
    {
        if (t < 15) return 0;
        if (t < 45) return Lerp(t, new[] { (15.0, 0.0), (45.0, 180.0) });
        if (t < 55) return 112;
        return Lerp(t, new[] { (55.0, 112.0), (60.0, 0.0) });
    }

    private static int Gear(double t)
    {
        if (Speed(t) < 3 || t >= 58) return 0;
        double s = Speed(t);
        return s < 35 ? 1 : s < 70 ? 2 : s < 110 ? 3 : s < 150 ? 4 : 5;
    }

    private static double BoostKpa(double t)
    {
        double load = Tps(t) / 100.0;
        double spool = Math.Clamp((Rpm(t) - 2500) / 3500.0, 0.0, 1.0);
        if (load < 0.2) return -60.0 * (1.0 - load);
        return 124.0 * load * spool;
    }

    private static double MapKpa(double t) => Baro + BoostKpa(t);
    private static double Lambda(double t) => Tps(t) > 60 ? 0.86 : Tps(t) < 5 ? 1.02 : 0.99;
    private static double Coolant(double t) => Lerp(t, new[] { (0.0, 42.0), (20.0, 82.0), (40.0, 90.0), (60.0, 91.0) });
    private static double OilTemp(double t) => Lerp(t, new[] { (0.0, 40.0), (25.0, 95.0), (45.0, 108.0), (60.0, 106.0) });
    private static double Gearbox(double t) => Lerp(t, new[] { (0.0, 38.0), (30.0, 80.0), (50.0, 96.0), (60.0, 94.0) });
    private static double Iat(double t) => Lerp(t, new[] { (0.0, 26.0), (30.0, 34.0), (45.0, 44.0), (60.0, 40.0) }) + (Tps(t) > 60 ? 6 : 0);
    private static double Battery(double t) => t < 6 ? 13.9 : 14.2;
    private static double OilPress(double t) => 150 + (Rpm(t) / 6500.0) * 400.0;
    private static double FuelL(double t) => Lerp(t, new[] { (0.0, 45.0), (60.0, 43.4) });
    private static double FuelPct(double t) => Lerp(t, new[] { (0.0, 65.0), (60.0, 63.0) });
    private static double Fuel2Pct(double t) => 40;
    private static double Egt(double t) => 400 + (Tps(t) / 100.0) * 350 + (Rpm(t) / 6500.0) * 100;
    private static bool LeftInd(double t) => t >= 20 && t < 24 && (int)(t * 3) % 2 == 0;
    private static bool RightInd(double t) => t >= 40 && t < 44 && (int)(t * 3) % 2 == 0;
    private const int BoostMap = 2;    // Rotary_Trim_Pot_1 (selected boost map)
    private const int ScreenSel = 0;   // Rotary_Trim_Pot_2 (0 = Screen1)

    // ---- encoders (big-endian, byte-aligned) ------------------------------
    private static void Be16(byte[] d, int off, double value)
    {
        int v = (int)Math.Round(value);
        v = Math.Clamp(v, 0, 0xFFFF);
        d[off] = (byte)((v >> 8) & 0xFF);
        d[off + 1] = (byte)(v & 0xFF);
    }

    private static void K10(byte[] d, int off, double c) => Be16(d, off, (c + 273.15) * 10.0);

    private static byte[] Frame360(double t) { var d = new byte[8]; Be16(d, 0, Rpm(t)); Be16(d, 2, MapKpa(t) * 10); Be16(d, 4, Tps(t) * 10); return d; }
    private static byte[] Frame361(double t) { var d = new byte[8]; Be16(d, 0, (0.0 + 101.3) * 10); Be16(d, 2, (OilPress(t) + 101.3) * 10); return d; }
    private static byte[] Frame36E(double t) => new byte[8];
    private static byte[] Frame370(double t) { var d = new byte[8]; Be16(d, 0, Speed(t) * 10); return d; }
    private static byte[] Frame372(double t) { var d = new byte[8]; Be16(d, 0, Battery(t) * 10); Be16(d, 4, 150 * 10); Be16(d, 6, Baro * 10); return d; }
    private static byte[] Frame373(double t) { var d = new byte[8]; K10(d, 0, Egt(t)); return d; }
    private static byte[] Frame3E0(double t) { var d = new byte[8]; K10(d, 0, Coolant(t)); K10(d, 2, Iat(t)); K10(d, 4, Iat(t)); K10(d, 6, OilTemp(t)); return d; }
    private static byte[] Frame3E1(double t) { var d = new byte[8]; K10(d, 0, Gearbox(t)); return d; }
    private static byte[] Frame3E2(double t) { var d = new byte[8]; Be16(d, 0, FuelL(t) * 10); return d; }
    private static byte[] Frame3E4(double t) { var d = new byte[8]; d[4] = BoostMap & 0xFF; d[5] = ScreenSel & 0xFF; return d; }
    private static byte[] Frame3E7(double t) { var d = new byte[8]; Be16(d, 2, Fuel2Pct(t)); return d; }
    private static byte[] Frame470(double t) { var d = new byte[8]; Be16(d, 0, Lambda(t) * 1000); d[7] = (byte)(Gear(t) & 0xFF); return d; }
    private static byte[] Frame6F3(double t) => new byte[8];
    private static byte[] Frame6F4(double t) { var d = new byte[8]; if (LeftInd(t)) d[0] |= 1 << 4; if (RightInd(t)) d[0] |= 1 << 3; return d; }
    private static byte[] Frame6F8(double t) { var d = new byte[8]; Be16(d, 6, FuelPct(t) * 10); return d; }
}
