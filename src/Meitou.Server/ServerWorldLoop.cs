using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Meitou.Runtime;
using Meitou.Diagnostics;
using Meitou.Simulation;

namespace Meitou.Server;

/// <summary>
/// The single owner of a shared runtime while serving. Network workers enqueue synchronous world-boundary work, never run simulation themselves.
/// </summary>
public sealed class ServerWorldLoop : IAsyncDisposable
{
    readonly WorldRuntime _runtime;
    /// <summary>Installed by the dedicated server only. Lifetime surrounds the loop.</summary>
    internal ServerPerformance? Performance { get; init; }
    /// <summary>Allow timer jitter, but repay long stalls at the presentation clock's five percent slew limit.</summary>
    double _stepCredit = 1;
    readonly CancellationTokenSource _stop = new();
    readonly Lock _lifecycle = new();
    Task? _shutdown;
    readonly Channel<IWork> _work = Channel.CreateBounded<IWork>(new BoundedChannelOptions(256) { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });
    public ServerWorldLoop(WorldRuntime runtime)
    {
        this._runtime = runtime;
        Completion = Task.Run(Run);
    }

    public Task Completion { get; }
    public CancellationToken Stopping => _stop.Token;
    public WorldRuntime Runtime => _runtime;

    interface IWork
    {
        void Execute(ServerPerformance? performance);
        void Fail(Exception error);
    }

    sealed class Work<T>(Func<T> action, CancellationToken cancellation, string origin) : IWork
    {
        readonly long _queued = Stopwatch.GetTimestamp();
        public TaskCompletionSource<T> Result { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Execute(ServerPerformance? performance)
        {
            if (cancellation.IsCancellationRequested)
            {
                Result.TrySetCanceled(cancellation);
                return;
            }

            long started = Stopwatch.GetTimestamp();
            var owner = performance?.Owner;
            if (owner is not null) owner.Running = origin;
            try
            {
                Result.TrySetResult(action());
            }
            catch (Exception e)
            {
                Result.TrySetException(e);
            }
            finally
            {
                double queueMs = Stopwatch.GetElapsedTime(_queued, started).TotalMilliseconds;
                double executeMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                if (owner is not null) owner.Running = null;
                if (executeMs >= 1 || queueMs >= 5) performance?.Job(origin, queueMs, executeMs);
                if (executeMs >= 100 || queueMs >= 500)
                    Console.WriteLine($"server    {DateTime.UtcNow:O} slow owner job: origin={origin} queueMs={queueMs:F0} executeMs={executeMs:F0}");
            }
        }

        public void Fail(Exception error) => Result.TrySetException(error);
    }

    /// <summary>
    /// Cancellation prevents queued work from starting. Once a synchronous mutation starts, its result is observed so callers can clean it up.
    /// </summary>
    public async Task<T> InvokeAsync<T>(Func<T> action, CancellationToken cancellation = default, [CallerFilePath] string source = "", [CallerMemberName] string member = "", [CallerLineNumber] int line = 0)
    {
        ArgumentNullException.ThrowIfNull(action);
        var item = new Work<T>(action, cancellation, $"{Path.GetFileName(source)}:{line}/{member}");
        await _work.Writer.WriteAsync(item, cancellation).ConfigureAwait(false);
        return await item.Result.Task.ConfigureAwait(false);
    }

    public Task InvokeAsync(Action action, CancellationToken cancellation = default, [CallerFilePath] string source = "", [CallerMemberName] string member = "", [CallerLineNumber] int line = 0) => InvokeAsync(() =>
    {
        action();
        return true;
    }, cancellation, source, member, line);
    /// <summary>
    /// Keep every owed tick in the runtime. Bound the burst to two steps at normal speed, allowing one 20 ms timer interval at 5x.
    /// </summary>
    void Advance(double seconds)
    {
        if (_stop.IsCancellationRequested || _runtime.World.HasPendingDurableMutation) return;
        double rate = _runtime.Speed / WorldRuntime.TickSeconds;
        _stepCredit = Math.Min(Math.Max(2, rate * .020), _stepCredit + seconds * rate * 1.05);
        int ran = _runtime.AdvanceBudget(seconds, _stepCredit >= 1 ? 1 : 0);
        _stepCredit -= ran;
        if (ran == 0) _runtime.Synchronize();
    }

    /// <summary>Report the actual slow pass even after per-packet records have rolled over.</summary>
    static string Breakdown(World world, TimeSpan pause)
    {
        var profile = world.Profile;
        int phase = Array.IndexOf(profile.PhaseMs, profile.PhaseMs.Max());
        int system = profile.SystemMs.Length == 0 ? -1 : Array.IndexOf(profile.SystemMs, profile.SystemMs.Max());
        // Exclude aggregate wall spans and sums across worker threads when selecting a specific part.
        var part = profile.Parts.Where(p => p.Name != "runtime boundary" && !p.Name.EndsWith(" cpu", StringComparison.Ordinal))
            .DefaultIfEmpty().MaxBy(p => p.Ms);
        string leader = system < 0 || profile.Ticks == 0 ? "none" : $"{world.Systems[system].GetType().Name}/{profile.SystemMs[system]:F1}";
        string stage = profile.Ticks == 0 ? "synchronize" : $"{TickProfile.PhaseNames[phase]}/{profile.PhaseMs[phase]:F1}";
        return $"tick={world.Tick} phaseMs={stage} systemMs={leader} partMs={part.Name ?? "none"}/{part.Ms:F1} gcPauseMs={pause.TotalMilliseconds:F1}";
    }

    /// <summary>Measure one simulation or service pass independently from queued world jobs.</summary>
    void RunPass(double seconds, long started)
    {
        if (_runtime.Faulted) throw new InvalidOperationException("The authoritative runtime has faulted.");
        var diagnostics = DiagnosticSession.Current;
        var world = _runtime.World;
        var profile = world.Profile;
        profile.Enabled = diagnostics?.Recorder.Enabled == true;
        if (profile.Enabled) profile.Clear();
        var pause = profile.Enabled ? GC.GetTotalPauseDuration() : default;
        long previousTick = world.Tick;
        long tickStarted = Stopwatch.GetTimestamp();
        Advance(seconds);

        double workMs = Stopwatch.GetElapsedTime(started, tickStarted).TotalMilliseconds;
        long end = Stopwatch.GetTimestamp();
        double tickMs = Stopwatch.GetElapsedTime(tickStarted, end).TotalMilliseconds;
        string? detail = profile.Enabled && tickMs >= WorldRuntime.TickSeconds * 1000
            ? Breakdown(world, GC.GetTotalPauseDuration() - pause) : null;
        diagnostics?.ServerPass(world.Tick, workMs, tickMs, _work.Reader.Count, _runtime.PendingGameSeconds, detail);
        if (profile.Enabled) Performance?.Owner.Pass(diagnostics!.Epoch, _runtime.Speed, world.Tick, previousTick != world.Tick,
            OwnerHistory.Ms(end), workMs, tickMs, _work.Reader.Count, _runtime.PendingGameSeconds, detail, world);
        if (workMs >= 500 || tickMs >= 500)
            Console.WriteLine($"server    {DateTime.UtcNow:O} slow owner pass: workMs={workMs:F0} tickMs={tickMs:F0} tick={world.Tick} " +
                $"debtSeconds={_runtime.PendingGameSeconds:F2}");
    }

    async Task Run()
    {
        Exception? failure = null;
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(10));
            Task<bool> timerReady = timer.WaitForNextTickAsync(_stop.Token).AsTask();
            Task<bool> workReady = _work.Reader.WaitToReadAsync(_stop.Token).AsTask();
            long previous = Stopwatch.GetTimestamp();
            while (!_stop.IsCancellationRequested)
            {
                // Queued owner work wakes immediately; it need not wait another scheduler interval
                // for each phase of capture/encode/commit or command/ACK dispatch.
                // Drain owed ticks without another timer wait, so 5x can exceed the timer's 100 wakes per second.
                // Every pass still services owner jobs before its single simulation tick.
                bool owedTick = _stepCredit >= 1 && _runtime.Speed > 0 && _runtime.PendingGameSeconds + 1e-10 >= WorldRuntime.TickSeconds
                    && !_runtime.World.HasPendingDurableMutation;
                if (!owedTick) await Task.WhenAny(timerReady, workReady).ConfigureAwait(false);
                if (timerReady.IsCompleted)
                {
                    if (!await timerReady.ConfigureAwait(false))
                        break;
                    timerReady = timer.WaitForNextTickAsync(_stop.Token).AsTask();
                }

                if (workReady.IsCompleted && !await workReady.ConfigureAwait(false))
                    break;
                long now = Stopwatch.GetTimestamp();
                double seconds = Stopwatch.GetElapsedTime(previous, now).TotalSeconds;
                previous = now;
                for (int i = 0; i < 64 && !_stop.IsCancellationRequested && _work.Reader.TryRead(out var item); i++)
                    item.Execute(Performance);
                if (workReady.IsCompleted)
                    workReady = _work.Reader.WaitToReadAsync(_stop.Token).AsTask();
                RunPass(seconds, now);
            }
        }
        catch (OperationCanceledException)when (_stop.IsCancellationRequested)
        {
        }
        catch (Exception e)
        {
            failure = e;
            throw;
        }
        finally
        {
            _work.Writer.TryComplete(failure);
            _stop.Cancel();
            while (_work.Reader.TryRead(out var item))
                item.Fail(failure ?? new ObjectDisposedException(nameof(ServerWorldLoop)));
        }
    }

    public ValueTask DisposeAsync()
    {
        lock (_lifecycle)
            return new(_shutdown ??= StopAsync());
    }

    async Task StopAsync()
    {
        await _stop.CancelAsync().ConfigureAwait(false);
        try
        {
            await Completion.ConfigureAwait(false);
        }
        finally
        {
            _stop.Dispose();
        }
    }
}
