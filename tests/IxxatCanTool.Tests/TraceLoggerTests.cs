using System.Globalization;
using System.IO;
using IxxatCanTool.Can;
using IxxatCanTool.Logging;
using Xunit;

namespace IxxatCanTool.Tests;

/// <summary>
/// The trace logger must keep the Time column monotonic even when frames arrive without a hardware
/// timestamp (TCP-bridged frames log as 0) interleaved with live frames — otherwise paced replay
/// computes a giant inter-frame delay and stalls.
/// </summary>
public class TraceLoggerTests
{
    private static CanFrame At(double ts, uint id = 0x0C1) => new()
    {
        TimeStamp = ts,
        Direction = CanDirection.Rx,
        Identifier = id,
        Data = [0x01, 0x02]
    };

    [Fact]
    public void Time_column_is_clamped_monotonic_across_mixed_and_out_of_order_frames()
    {
        string path = Path.Combine(Path.GetTempPath(), $"ucs-trace-{Guid.NewGuid():N}.csv");
        try
        {
            using (var logger = new TraceLogger())
            {
                logger.Start(path);
                logger.Log(At(2597.400));  // live
                logger.Log(At(0.000));     // TCP-bridged, no timestamp → clamp up to 2597.400
                logger.Log(At(2597.500));  // live, advances
                logger.Log(At(2597.450));  // out-of-order → clamp to 2597.500
                logger.Log(At(2598.000));  // live, advances
            } // Dispose → Stop flushes

            var times = File.ReadAllLines(path)
                .Skip(1) // header
                .Where(l => l.Length > 0)
                .Select(l => double.Parse(l.Split(',')[0], CultureInfo.InvariantCulture))
                .ToArray();

            Assert.Equal(new[] { 2597.400, 2597.400, 2597.500, 2597.500, 2598.000 }, times);
            for (int i = 1; i < times.Length; i++)
                Assert.True(times[i] >= times[i - 1], "Time column must never go backwards.");
            Assert.DoesNotContain(0.0, times); // the stray zero-timestamp frame was clamped, not written as 0
        }
        finally
        {
            if (File.Exists(path))
                File.Delete(path);
        }
    }
}
