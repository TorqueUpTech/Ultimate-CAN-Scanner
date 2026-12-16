using System.IO;
using IxxatCanTool.Can;
using IxxatCanTool.Diag;
using Xunit;

namespace IxxatCanTool.Tests;

/// <summary>
/// EFILive user-PID parsing, value decoding, DPID packing, and the GMLAN DMA logging session
/// ($2D define-by-address, $2C DPIDs, $AA stream / $22 poll fallback) against a scripted fake ECU.
/// </summary>
public class EcuPidTests
{
    private const string Ini = """
        [DmaSup]
        T_WBFAC_M =
        [Dma]
        ; PID PRN Flags Type Size Factor Offset Min Max Prec Units Group Description
        T_WBSRC_M       = .            0 SED     16 WB_SRC           0.0              .                .                .    .                .                                  "Wideband source"
        T_WBFAC_M       = .            0 UNM     16 0.0001           0                0                3                4    Lambda           .                                  "Wideband lambda"
        T_WBVAL_M       = .            0 PKT     16 .                .                .                .                .    .                .                                  "Status word"
          T_WBVLD_M     = +            0 SED  15:15 WBValid          0.0              .                .                .    .                .                                  "Valid bit"
          T_WBFLT_M     = +            0 SED  06:06 WBFault          0.0              .                .                .    .                .                                  "Fault bit"
        T_TRIM_M        = .            0 SNM     16 0.1              0                -100             100              1    %                .                                  "Trim"
        T_FLAG_M        = .            0 UNM      8 1                0                0                1                0    .                .                                  "Flag"
        [Dma_OS]
        OS =                12639270 12656930 12653249
        [Dma_Addr]
        T_WBSRC_M       = 243E48   4044A4   .        ; comment
        T_WBFAC_M       = 243E2C   404488   404430
        T_WBVAL_M       = 243E2E   40448A   404432
        T_TRIM_M        = 243E52   .        404456
        T_FLAG_M        = 243EE9
        """;

    private const string Sed = """
        [SED]
        WB_SRC =       0=Off 1=Analog 2=CAN 3=Fallbk
        WBValid =      0=Invalid   1=Valid
        WBFault =      0=OK        1=Fault
        """;

    private static PidCatalog Catalog() =>
        EfiLivePidFile.Parse("E38", Ini.Split('\n'), EfiLivePidFile.ParseSed(Sed.Split('\n')));

    private static DmaPid Pid(PidCatalog c, string name) => c.Pids.Single(p => p.Name == name);

    [Fact]
    public void Parses_pids_addresses_and_sub_pids()
    {
        var c = Catalog();
        Assert.Equal(["12639270", "12656930", "12653249"], c.OperatingSystems);
        Assert.Equal(7, c.Pids.Count);
        Assert.Equal(0x243E2Cu, Pid(c, "T_WBFAC_M").AddressFor("12639270"));
        Assert.Equal(0x404430u, Pid(c, "T_WBFAC_M").AddressFor("12653249"));
        Assert.Null(Pid(c, "T_WBSRC_M").AddressFor("12653249"));     // "." = not on this OS
        Assert.Null(Pid(c, "T_FLAG_M").AddressFor("12656930"));      // short row = not on this OS

        var vld = Pid(c, "T_WBVLD_M");
        Assert.True(vld.IsSubPid);
        Assert.Same(Pid(c, "T_WBVAL_M"), vld.Parent);
        Assert.Equal((15, 15), (vld.BitLo, vld.BitHi));
        Assert.Equal(0x40448Au, vld.AddressFor("12656930"));          // sub-PID reads its parent's address
        Assert.Equal("WBValid", vld.SedName);
        Assert.Equal("Wideband lambda", Pid(c, "T_WBFAC_M").Description);
        Assert.Equal("Lambda", Pid(c, "T_WBFAC_M").Units);
        Assert.Equal(3, c.AvailableOn("12656930").Count(p => !p.IsSubPid));   // SRC, FAC, VAL on 930
    }

    [Fact]
    public void Decodes_scaling_signed_bits_and_sed_text()
    {
        var c = Catalog();
        Assert.Equal(1.0, PidValue.Decode(Pid(c, "T_WBFAC_M"), 10000), 6);
        Assert.Equal(-0.1, PidValue.Decode(Pid(c, "T_TRIM_M"), 0xFFFF), 6);
        Assert.Equal(1, PidValue.Decode(Pid(c, "T_WBVLD_M"), 0x8040));
        Assert.Equal(1, PidValue.Decode(Pid(c, "T_WBFLT_M"), 0x8040));
        Assert.Equal(0, PidValue.Decode(Pid(c, "T_WBFLT_M"), 0x8000));
        Assert.Equal("Valid", PidValue.Format(Pid(c, "T_WBVLD_M"), 1, c));
        Assert.Equal("CAN", PidValue.Format(Pid(c, "T_WBSRC_M"), 2, c));
        Assert.Equal("1.0000", PidValue.Format(Pid(c, "T_WBFAC_M"), 1.0, c));
    }

    [Fact]
    public void Packs_into_seven_byte_dpids_and_rejects_overflow()
    {
        var c = Catalog();
        var slots = new[] { "T_WBFAC_M", "T_WBVAL_M", "T_TRIM_M", "T_WBSRC_M", "T_FLAG_M" }
            .Select(n => new DmaSlot { Pid = Pid(c, n), Address = Pid(c, n).AddressFor("12639270")!.Value }).ToList();
        var packed = GmlanDmaLogger.Pack(slots);
        Assert.Equal(9, packed.Sum(s => s.Size));
        foreach (var g in packed.GroupBy(s => s.Dpid))
            Assert.True(g.Sum(s => s.Size) <= GmlanDmaLogger.MaxDpidBytes);
        Assert.Equal(2, packed.Select(s => s.Dpid).Distinct().Count());
        Assert.Equal(packed.Count, packed.Select(s => s.PidId).Distinct().Count());

        var tooMany = Enumerable.Range(0, 18).Select(i => new DmaSlot { Pid = Pid(c, "T_WBFAC_M"), Address = (uint)i });
        Assert.Throws<InvalidOperationException>(() => GmlanDmaLogger.Pack(tooMany));
    }

    [Fact]
    public void Define_by_address_request_layout()
    {
        var c = Catalog();
        var s = new DmaSlot { Pid = Pid(c, "T_WBFAC_M"), Address = 0x243E2C, PidId = 0xFE00 };
        Assert.Equal(new byte[] { 0x2D, 0xFE, 0x00, 0x24, 0x3E, 0x2C, 0x02 }, GmlanDmaLogger.Build2D(s, 3));
        Assert.Equal(new byte[] { 0x2D, 0xFE, 0x00, 0x00, 0x24, 0x3E, 0x2C, 0x02 }, GmlanDmaLogger.Build2D(s, 4));
    }

    [Fact]
    public async Task Streams_dpids_and_decodes_samples()
    {
        var c = Catalog();
        var ecu = new FakeEcu();
        using var log = new GmlanDmaLogger(ecu, EcuTarget.Ecm);
        var got = new List<(string, ulong)>();
        log.Samples += (_, s) => { lock (got) got.AddRange(s.Select(x => (x.Slot.Pid.Name, x.Raw))); };

        var slots = new[] { "T_WBFAC_M", "T_WBVAL_M" }
            .Select(n => new DmaSlot { Pid = Pid(c, n), Address = Pid(c, n).AddressFor("12639270")!.Value });
        await log.StartAsync(slots, DpidRate.Fast);
        Assert.True(log.IsStreaming);

        // what the tool asked for
        Assert.Contains(ecu.Requests, r => r.SequenceEqual(new byte[] { 0x2D, 0xFE, 0x00, 0x24, 0x3E, 0x2C, 0x02 }));
        Assert.Contains(ecu.Requests, r => r.SequenceEqual(new byte[] { 0x2D, 0xFE, 0x01, 0x24, 0x3E, 0x2E, 0x02 }));
        Assert.Contains(ecu.Requests, r => r.SequenceEqual(new byte[] { 0x2C, 0xFE, 0xFE, 0x00, 0xFE, 0x01 }));
        Assert.Contains(ecu.Requests, r => r.SequenceEqual(new byte[] { 0xAA, 0x04, 0xFE }));

        ecu.Uudt(0x5E8, 0xFE, 0x27, 0x10, 0x80, 0x40);   // lambda 1.0000, status valid+fault
        await Task.Delay(50);
        lock (got)
        {
            Assert.Contains(("T_WBFAC_M", 0x2710UL), got);
            Assert.Contains(("T_WBVAL_M", 0x8040UL), got);
        }

        await log.StopAsync();
        Assert.Contains(ecu.Requests, r => r.SequenceEqual(new byte[] { 0x20 }));
        Assert.False(log.IsRunning);
    }

    [Fact]
    public async Task Falls_back_to_polling_when_streaming_is_refused()
    {
        var c = Catalog();
        var ecu = new FakeEcu { RefuseAa = true };
        using var log = new GmlanDmaLogger(ecu, EcuTarget.Ecm);
        var got = new List<ulong>();
        log.Samples += (_, s) => { lock (got) got.AddRange(s.Select(x => x.Raw)); };
        var slot = new DmaSlot { Pid = Pid(c, "T_WBFAC_M"), Address = 0x243E2C };
        await log.StartAsync([slot], DpidRate.Fast);
        Assert.False(log.IsStreaming);
        await Task.Delay(150);
        await log.StopAsync();
        lock (got) Assert.Contains(0x1234UL, got);
        Assert.Contains(ecu.Requests, r => r.SequenceEqual(new byte[] { 0x22, 0xFE, 0x00 }));
    }

    [Fact]
    public async Task Retries_define_with_4_byte_address_using_multi_frame()
    {
        var c = Catalog();
        var ecu = new FakeEcu { Want4ByteAddress = true };
        using var log = new GmlanDmaLogger(ecu, EcuTarget.Ecm);
        await log.StartAsync([new DmaSlot { Pid = Pid(c, "T_WBFAC_M"), Address = 0x243E2C }], DpidRate.Fast);
        Assert.Equal(4, log.AddressBytes);
        Assert.Contains(ecu.Requests, r => r.SequenceEqual(new byte[] { 0x2D, 0xFE, 0x00, 0x00, 0x24, 0x3E, 0x2C, 0x02 }));
        await log.StopAsync();
    }

    [Fact]
    public void Loads_the_real_efilive_e38_file_when_present()
    {
        var path = Path.Combine(EfiLivePidFile.DefaultFolder, "E38.ini");
        if (!File.Exists(path)) return;   // not every machine has EFILive
        var c = EfiLivePidFile.Load(path);
        Assert.NotEmpty(c.OperatingSystems);
        Assert.NotEmpty(c.Pids);
        Assert.All(c.Pids.Where(p => !p.IsSubPid && p.Type != PidType.Pkt), p => Assert.Contains(p.SizeBits, new[] { 8, 16, 32 }));
    }

    /// <summary>
    /// A scripted E38: answers $2D/$2C/$22/$1A/$20/$3E on 0x7E8 (ISO-TP single frames, flow control
    /// for multi-frame requests) and can push UUDT frames. Replies are raised on a worker thread like a
    /// real adapter's RX thread.
    /// </summary>
    internal sealed class FakeEcu : ICanAdapter
    {
        public List<byte[]> Requests { get; } = [];
        public bool RefuseAa { get; init; }
        public bool Want4ByteAddress { get; init; }
        public ushort RefuseDid { get; init; }
        private byte[]? _mf;
        private int _mfLen, _mfPos;

        public event Action<CanFrame>? FrameReceived;
        public event Action<string>? BusError { add { } remove { } }
        public bool IsConnected => true;
        public bool SupportsScheduler => false;
        public void Connect(CanDeviceInfo device, CanBitRate bitRate, bool listenOnly = false) { }
        public void Disconnect() { }
        public int StartCyclic(uint identifier, bool extended, byte[] data, bool remote, double intervalMs) => 0;
        public void UpdateCyclic(int handle, byte[] data) { }
        public void StopCyclic(int handle) { }
        public void StopAllCyclic() { }
        public void Dispose() { }

        public void Uudt(uint id, params byte[] data) => Raise(id, data);

        private void Raise(uint id, byte[] data)
        {
            var f = new CanFrame { Identifier = id, Data = data, Direction = CanDirection.Rx };
            Task.Run(() => FrameReceived?.Invoke(f));
        }

        private void Reply(params byte[] payload)
        {
            var f = new byte[8];
            f[0] = (byte)payload.Length;
            payload.CopyTo(f, 1);
            Raise(0x7E8, f);
        }

        public void Send(uint identifier, bool extended, byte[] data, bool remote = false)
        {
            if (identifier != 0x7E0) return;
            switch (data[0] >> 4)
            {
                case 0:
                    Handle(data.AsSpan(1, data[0] & 0x0F).ToArray());
                    break;
                case 1:
                    _mfLen = ((data[0] & 0x0F) << 8) | data[1];
                    _mf = new byte[_mfLen];
                    _mfPos = 6;
                    Array.Copy(data, 2, _mf, 0, 6);
                    Raise(0x7E8, [0x30, 0x00, 0x00, 0, 0, 0, 0, 0]);
                    break;
                case 2:
                    int n = Math.Min(7, _mfLen - _mfPos);
                    Array.Copy(data, 1, _mf!, _mfPos, n);
                    _mfPos += n;
                    if (_mfPos >= _mfLen) Handle(_mf!);
                    break;
            }
        }

        private void Handle(byte[] req)
        {
            lock (Requests) Requests.Add(req);
            switch (req[0])
            {
                case 0x2D:
                    if (Want4ByteAddress && req.Length != 8) { Reply(0x7F, 0x2D, 0x31); return; }
                    Reply(0x6D, req[1], req[2]);
                    break;
                case 0x2C: Reply(0x6C, req[1]); break;
                case 0xAA:
                    if (RefuseAa && req[1] != 0) Reply(0x7F, 0xAA, 0x11);
                    break;
                case 0x22:
                    if (RefuseDid != 0 && ((req[1] << 8) | req[2]) == RefuseDid) { Reply(0x7F, 0x22, 0x31); return; }
                    Reply(0x62, req[1], req[2], 0x12, 0x34);
                    break;
                case 0x01: Reply(0x41, req[1], 0x0F, 0xA0); break;
                case 0x1A: Reply(0x5A, 0xC1, 0x00, 0xC0, 0xDE, 0x26); break;
                case 0x20: Reply(0x60); break;
            }
        }
    }
}

/// <summary>The broadcast (DBC) side of the ECU PIDs tab.</summary>
public class EcuPidBroadcastTests
{
    [Fact]
    public void Usual_signals_exist_in_the_users_dbc_when_present()
    {
        var path = IxxatCanTool.ViewModels.EcuPidViewModel.DefaultDbc;
        if (!File.Exists(path)) return;
        var dbc = IxxatCanTool.Decoding.DbcDecoder.Load(path);
        var names = dbc.Messages.SelectMany(m => m.Signals).Select(s => s.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var found = IxxatCanTool.ViewModels.EcuPidViewModel.UsualCanSignals.Where(names.Contains).ToList();
        Assert.True(found.Count >= 12, "usual signals found: " + string.Join(",", found));
        foreach (var core in new[] { "Engine_Speed", "Engine_Coolant_Temperature", "Manifold_Absolute_Pressure", "Vehicle_Speed" })
            Assert.Contains(core, found);
    }

    [Fact]
    public void Decodes_rpm_from_a_broadcast_frame()
    {
        var path = IxxatCanTool.ViewModels.EcuPidViewModel.DefaultDbc;
        if (!File.Exists(path)) return;
        var dbc = IxxatCanTool.Decoding.DbcDecoder.Load(path);
        var msg = dbc.Messages.First(m => m.Signals.Any(s => s.Name == "Engine_Speed"));
        var sig = msg.Signals.First(s => s.Name == "Engine_Speed");
        var data = msg.EncodeSignals([(sig, 2500)]);
        var row = new IxxatCanTool.ViewModels.PidRow(sig);
        var d = dbc.DecodeSignals(new CanFrame { Identifier = msg.Id, Data = data }).Single(x => x.Signal == "Engine_Speed");
        Assert.Equal(2500, d.Value, 0);
        Assert.Equal("CAN", row.SourceText);
        Assert.StartsWith("CAN:", row.Key);
    }
}

/// <summary>End to end: the tab's view model logs ticked broadcast signals from adapter frames (no requests sent).</summary>
public class EcuPidViewModelTests
{
    private sealed class TapBus : ICanAdapter
    {
        public event Action<CanFrame>? FrameReceived;
        public event Action<string>? BusError { add { } remove { } }
        public int Sent;
        public bool IsConnected => true;
        public bool SupportsScheduler => false;
        public void Connect(CanDeviceInfo device, CanBitRate bitRate, bool listenOnly = false) { }
        public void Disconnect() { }
        public void Send(uint identifier, bool extended, byte[] data, bool remote = false) => Sent++;
        public int StartCyclic(uint identifier, bool extended, byte[] data, bool remote, double intervalMs) => 0;
        public void UpdateCyclic(int handle, byte[] data) { }
        public void StopCyclic(int handle) { }
        public void StopAllCyclic() { }
        public void Dispose() { }
        public void Rx(uint id, byte[] data, bool ext = false) =>
            FrameReceived?.Invoke(new CanFrame { Identifier = id, IsExtended = ext, Data = data, Direction = CanDirection.Rx });
    }

    [Fact]
    public void Logs_ticked_broadcast_signals_passively()
    {
        var dbcPath = IxxatCanTool.ViewModels.EcuPidViewModel.DefaultDbc;
        if (!File.Exists(dbcPath)) return;
        Exception? failure = null;
        var th = new Thread(() =>
        {
            try
            {
                IxxatCanTool.ViewModels.EcuPidViewModel.SettingsPath = Path.Combine(Path.GetTempPath(), $"ecupids-test-{Guid.NewGuid():N}.json");
                var bus = new TapBus();
                var vm = new IxxatCanTool.ViewModels.EcuPidViewModel(() => bus);
                vm.LoadDbc(dbcPath);
                vm.ClearSelection();
                var rpm = vm.Pids.First(r => r.BareName == "Engine_Speed");
                var ect = vm.Pids.First(r => r.BareName == "Engine_Coolant_Temperature");
                rpm.IsSelected = true;
                ect.IsSelected = true;
                vm.StartAsync().GetAwaiter().GetResult();
                Assert.True(vm.IsLogging);

                var m110 = rpm.Signal!.Message;
                var m510 = ect.Signal!.Message;
                bus.Rx(m110.Id, m110.EncodeSignals([(rpm.Signal, 3000)]));
                bus.Rx(m510.Id, m510.EncodeSignals([(ect.Signal, 85)]));
                bus.Rx(0x7E8, [0x02, 0x7F, 0x22, 0, 0, 0, 0, 0]);     // unrelated traffic is ignored

                var rs = vm.Series.Single(s => s.Row == rpm);
                var es = vm.Series.Single(s => s.Row == ect);
                Assert.Equal(3000, rs.LastValue!.Value, 0);
                Assert.Equal(85, es.LastValue!.Value, 0);
                Assert.Equal(0, bus.Sent);                                // broadcast-only = listen, no requests

                vm.StopAsync().GetAwaiter().GetResult();
                var csv = Path.Combine(Path.GetTempPath(), $"ecupids-{Guid.NewGuid():N}.csv");
                vm.SaveCsv(csv);
                var lines = File.ReadAllLines(csv);
                Assert.StartsWith("Time(s),Engine_Speed", lines[0]);
                Assert.Equal(3, lines.Length);
                File.Delete(csv);
            }
            catch (Exception ex) { failure = ex; }
        });
        th.SetApartmentState(ApartmentState.STA);
        th.Start();
        th.Join();
        if (failure is not null) throw new Exception("STA test failed", failure);
    }
}


/// <summary>EFILive factory PID map (.pmm) reading and factory-DID logging.</summary>
public class FactoryPidTests
{
    private static byte[] Record(string name, uint did, float scale, float offset, string units, byte type, byte svc,
                                 byte decimals = 0, byte shift = 0, byte width = 8, byte bytes = 1)
    {
        var r = new byte[0x36];
        System.Text.Encoding.ASCII.GetBytes(name).CopyTo(r, 0);
        BitConverter.GetBytes(did).CopyTo(r, 0x0C);
        BitConverter.GetBytes(scale).CopyTo(r, 0x10);
        BitConverter.GetBytes(offset).CopyTo(r, 0x14);
        System.Text.Encoding.Latin1.GetBytes(units).CopyTo(r, 0x18);
        r[0x28] = type; r[0x2A] = svc; r[0x2C] = decimals; r[0x2D] = shift; r[0x2E] = width; r[0x2F] = bytes;
        return r;
    }

    private static List<FactoryPid> Synthetic()
    {
        var plain = new List<byte>(new byte[37]);                                     // header junk
        plain.AddRange(Record("RPM", 0x0C, 0.25f, 0, "rpm", 4, 0x10, 0, 0, 16, 2));
        plain.AddRange(Record("KNKRET", 0x12D9, 0.17578f, 0, "deg", 4, 0x20, 1, 0, 8, 1));
        plain.AddRange(Record("BRKR", 0x1124, 1, 0, ".", 6, 0x22, 0, 0, 8, 1));
        plain.AddRange(Record("BPA", 0x1124, 1, 0, "IA", 1, 0x23, 0, 3, 1, 1));
        plain.AddRange(Record("BPSW", 0x1124, 1, 0, "IA", 1, 0x23, 0, 2, 1, 1));
        plain.AddRange(Record("TRQENG_C", 0x1A2D, 0.25f, 0, "Nm", 3, 0x20, 1, 0, 16, 2));
        plain.AddRange(Record("APCYL_M", 0x0BF4, 0.0001f, 0, "g/cyl", 4, 0x40, 2, 0, 16, 2));   // EFILive-internal
        plain.AddRange(new byte[11]);
        var file = EfiLiveFactoryPids.Encrypt(plain.ToArray());
        return EfiLiveFactoryPids.Parse(EfiLiveFactoryPids.Decrypt(file));
    }

    [Fact]
    public void Cipher_round_trips()
    {
        var data = Enumerable.Range(0, 300).Select(i => (byte)(i * 7)).ToArray();
        Assert.Equal(data, EfiLiveFactoryPids.Decrypt(EfiLiveFactoryPids.Encrypt(data)));
    }

    [Fact]
    public void Parses_services_types_and_packet_bits()
    {
        var pids = Synthetic();
        Assert.DoesNotContain(pids, p => p.Name == "APCYL_M");              // no DID to read
        var rpm = pids.Single(p => p.Name == "RPM");
        Assert.Equal(FactoryService.Sae, rpm.Service);
        Assert.Equal(2, rpm.Bytes);
        Assert.Equal(1000, rpm.Decode(4000), 3);
        var knk = pids.Single(p => p.Name == "KNKRET");
        Assert.Equal(FactoryService.Enhanced, knk.Service);
        Assert.Equal("$22 12D9", knk.ServiceText);
        Assert.Equal(10 * 0.17578, knk.Decode(10), 3);
        var bpsw = pids.Single(p => p.Name == "BPSW");
        Assert.Same(pids.Single(p => p.Name == "BRKR"), bpsw.Parent);
        Assert.Equal(1, bpsw.Decode(0x04));
        Assert.Equal(0, bpsw.Decode(0x08));
        Assert.Equal(1, pids.Single(p => p.Name == "BPA").Decode(0x08));
        Assert.Equal(-1.0, pids.Single(p => p.Name == "TRQENG_C").Decode(0xFFFC), 3);   // signed
    }

    [Fact]
    public void Reads_the_installed_efilive_e38_map_when_present()
    {
        if (EfiLiveFactoryPids.FindMap("E38") is null) return;
        var pids = EfiLiveFactoryPids.Load("E38");
        Assert.True(pids.Count > 300);
        var knk = pids.Single(p => p.Name == "KNKRET");
        Assert.Equal(0x12D9u, knk.Did);
        Assert.Equal(FactoryService.Enhanced, knk.Service);
        Assert.Equal(0.1758, knk.Scale, 3);
        Assert.Equal("Knock Retard", knk.Description);
        Assert.Equal(0x0Cu, pids.Single(p => p.Name == "RPM").Did);
        var bpsw = pids.Single(p => p.Name == "BPSW");
        Assert.Equal(("BRKR", 2, 1), (bpsw.Parent!.Name, bpsw.Shift, bpsw.Width));
        foreach (var n in IxxatCanTool.ViewModels.EcuPidViewModel.UsualFactoryPids)
            Assert.Contains(pids, p => p.Name == n);
    }

    [Fact]
    public async Task Streams_factory_dids_without_define_and_drops_unserved_ones()
    {
        var pids = Synthetic();
        var ecu = new EcuPidTests.FakeEcu { RefuseDid = 0x1A2D };
        using var log = new GmlanDmaLogger(ecu, EcuTarget.Ecm);
        var got = new List<(string, ulong)>();
        log.Samples += (_, s) => { lock (got) got.AddRange(s.Select(x => (x.Slot.Name, x.Raw))); };
        var slots = new[] { "RPM", "KNKRET", "TRQENG_C" }.Select(n => new DmaSlot { Factory = pids.Single(p => p.Name == n) });
        await log.StartAsync(slots, DpidRate.Fast);

        Assert.Equal(["TRQENG_C"], log.DroppedPids);
        List<byte[]> reqs; lock (ecu.Requests) reqs = [.. ecu.Requests];
        Assert.Contains(reqs, r => r.SequenceEqual(new byte[] { 0x01, 0x0C }));            // probe SAE
        Assert.Contains(reqs, r => r.SequenceEqual(new byte[] { 0x22, 0x12, 0xD9 }));      // probe enhanced
        Assert.DoesNotContain(reqs, r => r[0] == 0x2D);                                     // DIDs need no define
        Assert.Contains(reqs, r => r.SequenceEqual(new byte[] { 0x2C, 0xFE, 0x00, 0x0C, 0x12, 0xD9 }));
        Assert.True(log.IsStreaming);

        ecu.Uudt(0x5E8, 0xFE, 0x0F, 0xA0, 0x0A);
        await Task.Delay(50);
        lock (got)
        {
            Assert.Contains(("RPM", 0x0FA0UL), got);
            Assert.Contains(("KNKRET", 0x0AUL), got);
        }
        await log.StopAsync();
    }
}
