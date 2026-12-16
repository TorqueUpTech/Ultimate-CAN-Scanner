using IxxatCanTool.Can;
using Xunit;

namespace IxxatCanTool.Tests;

/// <summary>
/// Verifies the CANopen SDO/NMT frame encoders against the byte sequences printed in the
/// Blink Marine PKP-SI CANopen manuals, so the Keypad Config panel writes exactly what a
/// real keypad expects.
/// </summary>
public class CanOpenSdoTests
{
    private const byte Node = 0x15;

    private static string Hex(byte[] d) => System.Convert.ToHexString(d);

    [Fact]
    public void Download_node_id_matches_manual()               // "2F 13 20 00 7F ..."
    {
        var (id, data) = CanOpenSdo.BuildDownload(Node, 0x2013, 0x00, new byte[] { 0x7F });
        Assert.Equal(0x615u, id);
        Assert.Equal("2F1320007F000000", Hex(data));
    }

    [Fact]
    public void Download_baud_250k_matches_manual()             // "2F 10 20 00 03 ..."
    {
        var (id, data) = CanOpenSdo.BuildDownload(Node, 0x2010, 0x00, new byte[] { 0x03 });
        Assert.Equal(0x615u, id);
        Assert.Equal("2F10200003000000", Hex(data));
    }

    [Fact]
    public void Download_backlight_colour_matches_manual()      // "2F 03 20 03 01 ..."
    {
        var (_, data) = CanOpenSdo.BuildDownload(Node, 0x2003, 0x03, new byte[] { 0x01 });
        Assert.Equal("2F03200301000000", Hex(data));
    }

    [Fact]
    public void Download_heartbeat_500ms_is_two_byte_expedited() // "2B 17 10 00 F4 01 ..."
    {
        var (_, data) = CanOpenSdo.BuildDownload(Node, 0x1017, 0x00, new byte[] { 0xF4, 0x01 });
        Assert.Equal("2B171000F4010000", Hex(data));
    }

    [Fact]
    public void Download_restore_load_is_four_byte_expedited()  // "23 11 10 01 6C 6F 61 64"
    {
        var (_, data) = CanOpenSdo.BuildDownload(Node, 0x1011, 0x01, "load"u8.ToArray());
        Assert.Equal("231110016C6F6164", Hex(data));
    }

    [Theory]
    [InlineData(1, 0x2F)]
    [InlineData(2, 0x2B)]
    [InlineData(3, 0x27)]
    [InlineData(4, 0x23)]
    public void Download_command_byte_encodes_length(int len, byte expectedCmd)
    {
        var (_, data) = CanOpenSdo.BuildDownload(Node, 0x2000, 0x00, new byte[len]);
        Assert.Equal(expectedCmd, data[0]);
    }

    [Fact]
    public void Upload_request_matches_manual()                 // "40 00 10 00 ..."
    {
        var (id, data) = CanOpenSdo.BuildUpload(Node, 0x1000, 0x00);
        Assert.Equal(0x615u, id);
        Assert.Equal("4000100000000000", Hex(data));
    }

    [Fact]
    public void Nmt_start_matches_manual()                      // id 0x000, "01 15"
    {
        var (id, data) = CanOpenSdo.BuildNmt(0x01, Node);
        Assert.Equal(0x000u, id);
        Assert.Equal(new byte[] { 0x01, 0x15 }, data);
    }

    [Fact]
    public void Reply_matching_and_payload_extraction()
    {
        // "4F 03 20 01 0D ..." = brightness read-back = 0x0D, expedited 1 byte.
        var reply = new CanFrame
        {
            Identifier = 0x595,
            Direction = CanDirection.Rx,
            Data = new byte[] { 0x4F, 0x03, 0x20, 0x01, 0x0D, 0, 0, 0 }
        };
        Assert.True(CanOpenSdo.ReplyMatches(reply, Node, 0x2003, 0x01));
        Assert.False(CanOpenSdo.ReplyMatches(reply, Node, 0x2003, 0x02)); // wrong sub
        Assert.False(CanOpenSdo.IsAbort(reply.Data[0]));
        Assert.Equal(new byte[] { 0x0D }, CanOpenSdo.UploadPayload(reply.Data));
    }

    [Fact]
    public void Abort_is_detected()
    {
        var abort = new byte[] { 0x80, 0x13, 0x20, 0x00, 0x00, 0x00, 0x09, 0x06 }; // 0x06090000-ish
        Assert.True(CanOpenSdo.IsAbort(abort[0]));
    }
}
