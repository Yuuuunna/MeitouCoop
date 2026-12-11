using System.Text.Json;
using System.Threading.Channels;

namespace Meitou.Diagnostics;

/// <summary>Writes automatic server bandwidth intervals independently of the peer and the trace ring.</summary>
sealed class DiagnosticBandwidthLog(string root)
{
    /// <summary>Number of completed intervals awaiting the disk writer.</summary>
    readonly Channel<DiagnosticBandwidthWindow> _pending = Channel.CreateBounded<DiagnosticBandwidthWindow>(
        new BoundedChannelOptions(256) { SingleReader = true });

    /// <summary>Queues a completed interval without waiting on the server thread.</summary>
    internal bool Enqueue(DiagnosticBandwidthWindow window) => _pending.Writer.TryWrite(window);

    /// <summary>Persists each pending interval and keeps the newest 2048 files.</summary>
    internal void Flush()
    {
        int waiting = _pending.Reader.Count;
        if (waiting == 0) return;

        string directory = Directory.CreateDirectory(Path.Combine(root, "bandwidth")).FullName;
        while (waiting-- > 0 && _pending.Reader.TryPeek(out var window))
        {
            string path = Path.Combine(directory, $"window-{window.Incident:N}-{window.End}.json");
            string temporary = path + ".part";
            try
            {
                using (var file = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
                    JsonSerializer.Serialize(file, window, DiagnosticJson.Default.DiagnosticBandwidthWindow);
                File.Move(temporary, path, overwrite: true);
            }
            finally
            {
                if (File.Exists(temporary)) File.Delete(temporary);
            }

            _pending.Reader.TryRead(out _);
        }

        foreach (var stale in new DirectoryInfo(directory).EnumerateFiles("window-*.json")
            .OrderByDescending(f => f.LastWriteTimeUtc).Skip(2048))
            stale.Delete();
    }
}
