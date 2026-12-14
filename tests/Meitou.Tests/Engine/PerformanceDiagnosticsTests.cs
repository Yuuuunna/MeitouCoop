using System.IO.Compression;
using System.Text.Json;
using Meitou.Server;

namespace Meitou.Tests.Engine;

/// <summary>Deterministic timestamps exercise the watchdog independently of host load.</summary>
public sealed class PerformanceDiagnosticsTests
{
    static Pulse Sample(double at, double rate = 0) => new(at, 250, default, new(1, 0, 0, 0, 0, 0, 0, null, [], 0),
        [new("1/1", "TCP", rate, 0, 0, 0, 0, 0, 0, [], null, null)], 1, rate, 0);

    [Fact]
    public void QuarterSecondSpikeSurvivesBelowTenSecondAverageAndMergesWithLaterStall()
    {
        var history = new IncidentHistory(new() { PlayerKiBps = 100 });
        for (int i = 0; i < 300; i++) Assert.Null(history.Add(Sample(i * 250), Alarm.None));
        var spike = Sample(75000, 108);
        var first = history.Add(spike, history.Detect(spike))!;
        Assert.Equal("Player", first.Reason);
        Assert.Equal(241, first.Timeline.Length);
        Assert.Equal(15000, first.Timeline[0].At);
        Assert.Null(history.Add(Sample(95000), Alarm.Tick));
        Assert.Equal("recording", history.Add(Sample(105000), Alarm.None)!.State);
        Assert.Null(history.Add(Sample(124999), Alarm.None));
        var final = history.Add(Sample(125000), Alarm.None)!;
        Assert.Equal("complete", final.State);
        Assert.Equal(first.Id, final.Id);
        Assert.Contains("Tick", final.Reason);
        Assert.Single(final.Timeline, p => p.Sent == 108);
        Assert.Null(history.Active);
    }

    [Fact]
    public void GlobalPressureAndMissingHeartbeatDoNotRequireOneLargePlayer()
    {
        var monitor = new IncidentHistory(new() { PlayerKiBps = 120, TotalKiBps = 150 });
        var sample = Sample(500, 90);
        sample = sample with { Sent = 180, Online = 2, Players = [sample.Players[0], sample.Players[0] with { Player = "2/1" }],
            Host = sample.Host with { Cpu = 99, Pause = 51 }, Owner = sample.Owner with { GapMs = 800 } };
        var expected = Alarm.Owner | Alarm.GC | Alarm.Total;
        Assert.Equal(expected, monitor.Detect(sample));
        Assert.Equal(expected | Alarm.Cpu, monitor.Detect(sample));
        var off = new IncidentHistory(new() { PlayerKiBps = 0, TotalKiBps = 0 });
        Assert.Equal(Alarm.None, off.Detect(Sample(1000, 10000)));
    }

    [Fact]
    public void SustainedIncidentSplitsAndSwitchDropsStaleOwnerValues()
    {
        var history = new IncidentHistory(new());
        var first = history.Add(Sample(0), Alarm.Owner)!;
        for (int i = 1; i < 480; i++) history.Add(Sample(i * 250), Alarm.Owner);
        Assert.Equal("segment", history.Add(Sample(120000), Alarm.Owner)!.State);
        Assert.NotEqual(first.Id, history.Add(Sample(120250), Alarm.Owner)!.Id);

        var owner = new OwnerHistory();
        owner.Pass(1, 1, 23, true, 100, 2, 71, 8, 5, "slow");
        var slice = owner.Read(2, 1000);
        Assert.Empty(slice.Ticks);
        Assert.Equal(0, slice.Debt);
        Assert.Equal(500, owner.Read(2, 1500).GapMs);
    }

    [Fact]
    public void QuicLossCorrectionsStaySeparateFromNewSuspicions()
    {
        var delta = TrafficProbe.Delta(new(13, 2, 4, 10), new(14, 5, 4, 11));
        Assert.Equal(new Networking.VNext.Transport.QuicReliability(1, 3, 0, 1), delta);
        Assert.Null(TrafficProbe.Delta(null, null));
        Assert.Null(TrafficProbe.Delta(new(10, 1, 2, 3), new(1, 0, 0, 0)));
    }

    [Fact]
    public void ProfileWindowsRespectOwnerMigrationAndBoundCommands()
    {
        var tick = new TickSpan(150, 50, 7, 4, null);
        Assert.True(ManagedProfiler.Contains(tick, 4, 115));
        Assert.False(ManagedProfiler.Contains(tick, 7, 115));
        Assert.False(ManagedProfiler.Contains(tick, 4, 99));
        Assert.False(ManagedProfiler.Contains(tick, 4, 151));
        Assert.False(PerformanceReadout.Options(["diagnostics", "profiler", "start", "--timeout", "121"], out _, out _, out _));
        Assert.True(PerformanceReadout.Options(["diagnostics", "profiler", "start", "--only-ticks-over", "40", "--alloc"],
            out int seconds, out int threshold, out bool allocation));
        Assert.Equal((30, 40, true), (seconds, threshold, allocation));
    }

    internal static JsonDocument ReadReport(string file)
    {
        string html = File.ReadAllText(file);
        string data = html.Split("<script id=\"payload\" type=\"application/octet-stream\">")[1].Split('<')[0];
        using var stream = new GZipStream(new MemoryStream(Convert.FromBase64String(data)), CompressionMode.Decompress);
        return JsonDocument.Parse(stream);
    }

    [Fact]
    public void LocalHtmlReplacesCheckpointAndRotatesOnlyOwnedFiles()
    {
        string root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string directory = Directory.CreateDirectory(Path.Combine(root, "incidents")).FullName;
            string other = Path.Combine(directory, "incident-not-ours.html");
            File.WriteAllText(other, "retained");
            var store = new IncidentStore(root, Guid.NewGuid(), new() { Retain = 2 });
            var id = Guid.NewGuid();
            using (store)
            {
                for (int i = 1; i <= 2; i++)
                    store.Save(new(Guid.NewGuid(), i, i, "GC", "complete", [Sample(i)], []));
                store.Save(new(id, 4, 4, "Tick", "recording", [Sample(4)], []));
                store.Save(new(id, 4, 10, "Tick", "complete", [Sample(4), Sample(10)], []));
            }
            Assert.Null(store.Error);
            Assert.Equal(3, Directory.GetFiles(directory).Length);
            Assert.True(File.Exists(other));
            using var doc = ReadReport(store.Latest!);
            var report = doc.RootElement.GetProperty("Report");
            Assert.Equal("complete", report.GetProperty("State").GetString());
            Assert.Equal(2, report.GetProperty("Timeline").GetArrayLength());
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }
}
