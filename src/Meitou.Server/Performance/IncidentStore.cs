using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;
using Meitou.Diagnostics;

namespace Meitou.Server;

/// <summary>Local operator evidence only. One atomic HTML file per incident, including compressed data and an offline reader.</summary>
internal sealed class IncidentStore : IDisposable
{
    readonly PerformanceSettings _settings;
    readonly Guid _run;
    bool _cleaned;
    readonly Channel<Incident> _pending = Channel.CreateBounded<Incident>(new BoundedChannelOptions(4) { SingleReader = true });
    readonly Task _writer;
    readonly string _directory;
    readonly DateTimeOffset _origin = DateTimeOffset.UtcNow - TimeSpan.FromMilliseconds(OwnerHistory.Ms(Stopwatch.GetTimestamp()));
    static readonly JsonSerializerOptions Json = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };
    internal volatile string? Error;
    internal volatile string? Latest;

    /// <summary>Use a dedicated reader so thread-pool exhaustion cannot delay the first save.</summary>
    internal IncidentStore(string root, Guid run, PerformanceSettings settings)
    {
        _settings = settings;
        _run = run;
        _directory = Path.Combine(root, "incidents");
        _writer = Task.Factory.StartNew(WriteLoop, TaskCreationOptions.LongRunning);
    }

    /// <summary>No disk operations or waits on producers.</summary>
    internal void Save(Incident report)
    {
        if (!_pending.Writer.TryWrite(report)) Failed($"Report queue full, lost {report.Id:N} {report.State}");
    }

    internal IEnumerable<FileInfo> Files() => Directory.Exists(_directory)
        ? new DirectoryInfo(_directory).EnumerateFiles("incident-*.html").OrderByDescending(f => f.LastWriteTimeUtc)
        : [];

    void Failed(string message)
    {
        Error = message;
        Console.Error.WriteLine("Performance diagnostics: " + message);
    }

    /// <summary>Serialization or disk errors must remain observable without stopping the world.</summary>
    void WriteLoop()
    {
        while (_pending.Reader.WaitToReadAsync().AsTask().GetAwaiter().GetResult())
            while (_pending.Reader.TryRead(out var report)) WriteOne(report);
    }

    void WriteOne(Incident report)
    {
        try
        {
            Directory.CreateDirectory(_directory);
            if (!_cleaned) RemoveInterruptedWrites();
            string file = Path.Combine(_directory, $"incident-{_origin.AddMilliseconds(report.Start):yyyyMMdd-HHmmss}-{report.Id:N}.html");
            Publish(file, report);
            Latest = file;
            Prune();
            if (report.State != "recording") Console.WriteLine($"Performance {report.Reason} ({report.State}): {file}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
            Failed(ex.Message);
        }
    }

    /// <summary>Base64 protects the document boundary even for arbitrary method names. The viewer renders labels as text nodes.</summary>
    void Publish(string file, Incident report)
    {
        string temp = file + ".part";
        try
        {
            using (var stream = File.Create(temp, 65536))
            {
                using var template = typeof(IncidentStore).Assembly.GetManifestResourceStream("Meitou.Server.Performance.Viewer.html");
                using var reader = new StreamReader(template ?? throw new InvalidOperationException("Missing incident viewer."));
                var html = reader.ReadToEnd().Split("<!--PAYLOAD-->");
                stream.Write(Encoding.UTF8.GetBytes(html[0]));
                WriteData(stream, report);
                stream.Write(Encoding.UTF8.GetBytes(html[1]));
                if (stream.Length > (long)_settings.BudgetMiB << 20) throw new IOException("Incident exceeds report disk budget.");
            }
            File.Move(temp, file, true);
        }
        finally
        {
            File.Delete(temp);
        }
    }

    /// <summary>Serialize directly to disk, with no in-memory JSON or compressed copy.</summary>
    void WriteData(Stream stream, Incident report)
    {
        using var transform = new ToBase64Transform();
        using var encoded = new CryptoStream(stream, transform, CryptoStreamMode.Write, leaveOpen: true);
        using var gzip = new GZipStream(encoded, CompressionLevel.Fastest);
        JsonSerializer.Serialize(gzip, new
        {
            Version = 1, Run = _run, Origin = _origin, Frequency = Stopwatch.Frequency, Cores = Environment.ProcessorCount,
            Settings = _settings, Phases = Simulation.TickProfile.PhaseNames, Stages = Enum.GetNames<LatencyStage>(), Report = report
        }, Json);
    }

    /// <summary>Server startup holds the data-directory lease; no other writer may own these temporary files.</summary>
    void RemoveInterruptedWrites()
    {
        foreach (var path in Directory.EnumerateFiles(_directory, "incident-*.html.part"))
            if (Owned(Path.GetFileNameWithoutExtension(path))) File.Delete(path);
        _cleaned = true;
    }

    static bool Owned(string name) => Guid.TryParseExact(Path.GetFileNameWithoutExtension(name).Split('-')[^1], "N", out _);

    /// <summary>Prune only owned reports after successful publication, newest first.</summary>
    void Prune()
    {
        long bytes = 0;
        int count = 0;
        foreach (var file in Files())
        {
            if (!Owned(file.Name)) continue;
            bytes += file.Length;
            if (++count > _settings.Retain || bytes > (long)_settings.BudgetMiB << 20) file.Delete();
        }
    }

    /// <summary>Drain final snapshots on graceful shutdown.</summary>
    public void Dispose()
    {
        _pending.Writer.Complete();
        _writer.GetAwaiter().GetResult();
    }
}
