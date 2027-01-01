using DupScout.Core.Hardware;
using DupScout.Core.Models;

namespace DupScout.Tests.Safety;

/// <summary>5.1.3: hard-disk friendly reading resolves to one file and one ffmpeg at a time in every speed mode; CPU threads stay; old settings files are unaffected.</summary>
public class HddFriendlyTests
{
    [Theory]
    [InlineData(PerformanceMode.PowerSaver)]
    [InlineData(PerformanceMode.Balanced)]
    [InlineData(PerformanceMode.HighPerformance)]
    [InlineData(PerformanceMode.Custom)]
    public void Every_mode_reads_one_file_and_runs_one_ffmpeg_at_a_time_and_keeps_its_threads(PerformanceMode mode)
    {
        var off = new PerformanceSettings { Mode = mode, Threads = 6, MaxConcurrentFiles = 12, MaxExternalProcesses = 5 };
        var on = new PerformanceSettings { Mode = mode, Threads = 6, MaxConcurrentFiles = 12, MaxExternalProcesses = 5, HddFriendly = true };
        var a = off.Resolve(); var b = on.Resolve();
        Assert.Equal(1, b.MaxConcurrentFiles); Assert.Equal(1, b.MaxExternalProcesses);
        Assert.Equal(a.Threads, b.Threads); Assert.Equal(a.MemoryLimitMb, b.MemoryLimitMb);
    }

    [Fact]
    public void A_settings_file_without_the_new_switch_reads_as_off_and_a_saved_switch_round_trips()
    {
        var old = System.Text.Json.JsonSerializer.Deserialize<ScanOptions>("{\"Roots\":[\"D:\\\\\"],\"Performance\":{\"Mode\":1}}")!;
        Assert.False(old.Performance.HddFriendly);
        var json = System.Text.Json.JsonSerializer.Serialize(new ScanOptions { Performance = { HddFriendly = true } });
        Assert.True(System.Text.Json.JsonSerializer.Deserialize<ScanOptions>(json)!.Performance.HddFriendly);
    }

    [Fact]
    public void Drive_detection_never_throws_and_answers_unknown_for_network_and_invalid_paths()
    {
        Assert.Null(DriveKind.IsHardDisk(@"\\server-that-does-not-exist\share\folder"));
        Assert.Null(DriveKind.IsHardDisk("::not a path::"));
        var sys = DriveKind.IsHardDisk(Environment.SystemDirectory);      // this machine: an NVMe SSD (answer false); a VM or an odd adapter may say "unknown"
        Assert.True(sys is null or false or true);
    }
}
