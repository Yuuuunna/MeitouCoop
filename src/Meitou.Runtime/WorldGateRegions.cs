using Meitou.Simulation.Navigation;
using Meitou.Simulation;
using Meitou.Simulation.Locks;

namespace Meitou.Runtime;

/// <summary>
/// Builds gate connectivity from captured navigation inputs, publishing only at a matching world's boundary.
/// </summary>
public sealed class WorldGateRegions(Func<GateRegionBuild> capture) : IRuntimeWorldService, IDisposable
{
    World? _active;
    object? _applied;
    Job? _job;
    bool _disposed;

    /// <summary>
    /// Fast identity check for the production navigation source.
    /// </summary>
    readonly NavSystem? _navigation;

    /// <summary>
    /// Lock systems owned by this world, refreshed if setup adds another system.
    /// </summary>
    LockSystem[] _locks = [];

    /// <summary>
    /// System count used to bind the lock systems.
    /// </summary>
    int _systemsCount = -1;

    public WorldGateRegions(NavSystem navigation) : this(navigation.CaptureGateRegions)
    {
        _navigation = navigation;
    }

    sealed record Job(World Owner, GateRegionBuild Input, CancellationTokenSource Cancellation, Task<IGateRegions> Result);
    public bool Pending => _job is not null;

    public void Synchronize(World world)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (world.HasPendingDurableMutation)
            return;
        if (_active is not null && !ReferenceEquals(_active, world))
            throw new InvalidOperationException("Gate regions still belong to another world.");
        _active = world;
        CacheLocks(world);
        if (_locks.Length == 0) return;
        if (_job is null && _navigation?.IsCurrentGateInput(_applied) == true) return;

        var input = capture();
        if (ReferenceEquals(_applied, input.Identity)) return;

        _applied = null;
        if (_job is { } previous && !FinishJob(world, input, previous)) return;

        SetRegions(world, null, pending: true);
        var cancellation = new CancellationTokenSource();
        _job = new(world, input, cancellation, Task.Run(() => input.Build(cancellation.Token), cancellation.Token));
    }

    /// <summary>
    /// Caches the bound world's lock systems before they receive gate state.
    /// </summary>
    void CacheLocks(World world)
    {
        if (_systemsCount == world.Systems.Count) return;

        _locks = world.Systems.OfType<LockSystem>().ToArray();
        _systemsCount = world.Systems.Count;
        _applied = null;
        if (_job is not null) SetRegions(world, null, pending: true);
    }

    /// <summary>
    /// Publishes a successful matching job or allows an obsolete job to be replaced after it exits.
    /// </summary>
    bool FinishJob(World world, GateRegionBuild input, Job previous)
    {
        bool current = ReferenceEquals(previous.Owner, world) && ReferenceEquals(previous.Input.Identity, input.Identity);
        if (!current) previous.Cancellation.Cancel();
        if (!previous.Result.IsCompleted) return false;

        _job = null;
        try
        {
            if (!current)
            {
                _ = previous.Result.Exception; // observe a failed obsolete job without publishing it
                return true;
            }

            var regions = previous.Result.GetAwaiter().GetResult() ?? throw new InvalidDataException("Missing gate regions.");
            SetRegions(world, regions, pending: false);
            _applied = input.Identity;
            return false;
        }
        finally
        {
            previous.Cancellation.Dispose();
        }
    }

    /// <summary>
    /// Publishes one gate state to all bound lock systems.
    /// </summary>
    void SetRegions(World world, IGateRegions? regions, bool pending)
    {
        foreach (var system in _locks)
            system.SetGateRegions(world, regions, pending);
    }

    public void Suspend(World world)
    {
        if (!ReferenceEquals(_active, world))
            return;
        _job?.Cancellation.Cancel();
        _applied = null;
        _active = null;
        SetRegions(world, null, pending: true);
        _locks = [];
        _systemsCount = -1;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        if (_job is not { } pending)
            return;
        pending.Cancellation.Cancel();
        try
        {
            pending.Result.GetAwaiter().GetResult();
        }
        catch (Exception error)
        {
            if (error is not OperationCanceledException || !pending.Cancellation.IsCancellationRequested)
                Console.Error.WriteLine($"nav       discarded gate-region build failed: {error}");
        }
        finally
        {
            pending.Cancellation.Dispose();
            _job = null;
        }
    }
}
