using System;
using System.IO;
using IxxatCanTool.Can;
using IxxatCanTool.Logging;
using Xunit;

namespace IxxatCanTool.Tests;

/// <summary>
/// Covers the three trace formats LogFile auto-detects (with or without a banner before the header) — CAN-Tool CSV, the quoted IXXAT
/// canAnalyser3 export (double-quoted fields + comma-in-quotes "No" counter), and headerless
/// legacy GM — since these are exactly the parsing edge cases fixed this session.
/// </summary>
public class LogFileTests
{
    private static string Temp(string content)
    {
        string path = Path.Combine(Path.GetTempPath(), "can-tool-test-" + Guid.NewGuid().ToString("N") + ".csv");
        File.WriteAllText(path, content);
        return path;
    }

    [Fact]
    public void Reads_can_tool_format()
    {
        string path = Temp(
            "Time(s),Dir,ID,Type,DLC,Data\n" +
            "39.513052,Rx,0C7,DATA,4,03FE0000\n" +
            "1.0,Tx,18FEF100x,DATA,3,AABBCC\n");
        try
        {
            var f = LogFile.Read(path);
            Assert.Equal(2, f.Count);
            Assert.Equal(0x0C7u, f[0].Identifier);
            Assert.False(f[0].IsExtended);
            Assert.Equal(CanDirection.Rx, f[0].Direction);
            Assert.Equal("03FE0000", Convert.ToHexString(f[0].Data));
            Assert.Equal(0x18FEF100u, f[1].Identifier);
            Assert.True(f[1].IsExtended);
            Assert.Equal(CanDirection.Tx, f[1].Direction);
            Assert.Equal("AABBCC", Convert.ToHexString(f[1].Data));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Reads_cananalyser3_quoted_export()
    {
        // The "No" field carries a thousands-separator comma inside quotes — the trap that used
        // to break the naive comma split and leave Play greyed out.
        string path = Temp(
            "\"Bus\",\"No\",\"Time (abs)\",\"State\",\"ID (hex)\",\"DLC\",\"Data (hex)\",\"ASCII\"\r\n" +
            "\"USB-to-CAN V2 compact  CAN-1\",\"174,213\",\"00:01:21.736\",\"      \",\"1ED\",\"8\",\"C1 90 05 0D 05 38 75 6D\",\".....8um\"\r\n");
        try
        {
            var f = LogFile.Read(path);
            Assert.Single(f);
            Assert.Equal(0x1EDu, f[0].Identifier);
            Assert.False(f[0].IsExtended);
            Assert.Equal(CanDirection.Rx, f[0].Direction);
            Assert.Equal("C190050D0538756D", Convert.ToHexString(f[0].Data));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Reads_cananalyser_minilog_with_start_time_banner()
    {
        // IXXAT MiniLog / canAnalyser3 exports can carry a "Start Time" banner and a blank
        // line ahead of the header row (what the retired CAN-Replay tool accepted).
        string path = Temp(
            "\"Start Time\",\"18.12.2026 09:41:07\"\r\n" +
            "\r\n" +
            "\"Bus\",\"No\",\"Time (abs)\",\"State\",\"ID (hex)\",\"DLC\",\"Data (hex)\",\"ASCII\"\r\n" +
            "\"CAN-1\",\"1\",\"00:00:01.250\",\"      \",\"0C9\",\"8\",\"10 20 30 40 50 60 70 80\",\"\"\r\n" +
            "\"CAN-1\",\"2\",\"00:00:01.260\",\"Tx\",\"1F5\",\"2\",\"0D 03\",\"..\"\r\n" +
            "\"CAN-1\",\"1,000\",\"00:01:00.000\",\"      \",\"18FEF100\",\"3\",\"AA BB CC\",\"...\"\r\n");
        try
        {
            var f = LogFile.Read(path);
            Assert.Equal(3, f.Count);

            Assert.Equal(0x0C9u, f[0].Identifier);
            Assert.Equal("1020304050607080", Convert.ToHexString(f[0].Data));
            Assert.Equal(1.25, f[0].TimeStamp, 6);
            Assert.Equal(CanDirection.Rx, f[0].Direction);

            Assert.Equal(0x1F5u, f[1].Identifier);
            Assert.Equal("0D03", Convert.ToHexString(f[1].Data));
            Assert.Equal(1.26, f[1].TimeStamp, 6);
            Assert.Equal(CanDirection.Tx, f[1].Direction);

            Assert.Equal(0x18FEF100u, f[2].Identifier);
            Assert.True(f[2].IsExtended);
            Assert.Equal(60.0, f[2].TimeStamp, 6);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Reads_can_tool_format_with_bom_and_banner()
    {
        string path = Path.Combine(Path.GetTempPath(), "can-tool-test-" + Guid.NewGuid().ToString("N") + ".csv");
        File.WriteAllText(path,
            "# captured on bench\n" +
            "\n" +
            "Time(s),Dir,ID,Type,DLC,Data\n" +
            "0.5,Rx,0C7,DATA,2,ABCD\n",
            new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        try
        {
            var f = LogFile.Read(path);
            Assert.Single(f);
            Assert.Equal(0x0C7u, f[0].Identifier);
            Assert.Equal(0.5, f[0].TimeStamp, 6);
            Assert.Equal("ABCD", Convert.ToHexString(f[0].Data));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Reads_can_tool_format_with_bom()
    {
        string path = Path.Combine(Path.GetTempPath(), "can-tool-test-" + Guid.NewGuid().ToString("N") + ".csv");
        File.WriteAllText(path,
            "Time(s),Dir,ID,Type,DLC,Data\n0.5,Rx,0C7,DATA,2,ABCD\n",
            new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        try
        {
            var f = LogFile.Read(path);
            Assert.Single(f);
            Assert.Equal(0x0C7u, f[0].Identifier);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Reads_legacy_gm_multiline_keeps_every_row()
    {
        // Header-less: line 1 is data, and an unparseable line in the middle is dropped
        // without switching formats.
        string path = Temp(
            "1,1,00:00:01,st,0C7,4,03 FE 00 00\n" +
            "garbage line\n" +
            "2,2,00:00:02,st,1F5,2,0D 03\n");
        try
        {
            var f = LogFile.Read(path);
            Assert.Equal(2, f.Count);
            Assert.Equal(0x0C7u, f[0].Identifier);
            Assert.Equal(1.0, f[0].TimeStamp, 6);
            Assert.Equal(0x1F5u, f[1].Identifier);
            Assert.Equal(2.0, f[1].TimeStamp, 6);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Reads_legacy_gm_headerless()
    {
        string path = Temp("idx,cnt,00:00:01,st,0C7,4,03 FE 00 00\n");
        try
        {
            var f = LogFile.Read(path);
            Assert.Single(f);
            Assert.Equal(0x0C7u, f[0].Identifier);
            Assert.Equal("03FE0000", Convert.ToHexString(f[0].Data));
        }
        finally { File.Delete(path); }
    }
}
