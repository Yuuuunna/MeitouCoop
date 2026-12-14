using System.Globalization;
using Meitou.Networking;
using Meitou.Simulation;

namespace Meitou.Server;

/// <summary>
/// Resolves Active players' session-local choices, subject to operator and empty-server overrides.
/// </summary>
sealed class ServerGameSpeed
{
    /// <summary>
    /// Console syntax for the original game's pause and three speed buttons (docs/game/game-loop.md, Speed and pause).
    /// </summary>
    public const string Usage = "speed [auto|0|1|2|5] (auto uses votes; 0 pauses; no value shows speed; aliases: 倍速, 游戏倍速)";

    /// <summary>
    /// Serializes speed changes and player activity checks with simulation work.
    /// </summary>
    readonly ServerWorldLoop _loop;

    /// <summary>
    /// Whether the absence of Active players temporarily overrides the selected speed.
    /// </summary>
    readonly bool _pauseWhenEmpty;

    /// <summary>
    /// Non-default votes keyed by the authenticated connection, never by a player ID supplied on the wire.
    /// </summary>
    readonly Dictionary<AuthorityConnection, SpeedPreset> _votes = [];

    /// <summary>
    /// Null means automatic. Like votes, this is owner-thread state and does not go into a save.
    /// </summary>
    SpeedPreset? _override;

    /// <summary>
    /// Creates speed controls for one dedicated world owner.
    /// </summary>
    public ServerGameSpeed(ServerWorldLoop loop, bool pauseWhenEmpty)
    {
        _loop = loop;
        _pauseWhenEmpty = pauseWhenEmpty;
    }

    /// <summary>
    /// Reconciles the selected speed with the current player activity without forgetting an operator pause or fast speed.
    /// </summary>
    public Task UpdateAsync(CancellationToken stopping) => _loop.InvokeAsync(() => Apply(), stopping);

    /// <summary>
    /// A vote is an owner job, not a gameplay command waiting for an unpaused tick.
    /// </summary>
    internal void Vote(AuthorityConnection connection, SpeedPreset choice)
    {
        if (!Enum.IsDefined(choice) || _loop.Runtime.World.Authority.GetPhase(connection) != AdmissionPhase.Active) return;

        if (choice == SpeedPreset.Normal) _votes.Remove(connection);
        else _votes[connection] = choice;
        Apply();
    }

    /// <summary>
    /// Queries or selects one original speed; invalid input leaves the selection unchanged.
    /// </summary>
    public Task<string> ExecuteAsync(string? argument, CancellationToken stopping)
    {
        SpeedPreset? requested = null;
        if (argument is not null && !argument.Equals("auto", StringComparison.OrdinalIgnoreCase))
        {
            if (!double.TryParse(argument, NumberStyles.Float, CultureInfo.InvariantCulture, out double value)
                || value is not (0 or 1 or 2 or 5)) return Task.FromResult(Usage);

            requested = (SpeedPreset)(byte)value;
        }

        return _loop.InvokeAsync(() =>
        {
            if (argument is not null) _override = requested;
            var selected = Apply();
            string source = _override.HasValue ? "operator" : "auto";
            string reason = selected != SpeedPreset.Pause && _loop.Runtime.Speed == 0 ? " (paused: no active players)" : "";
            return FormattableString.Invariant($"Game speed: {source} {(byte)selected}x; effective: {_loop.Runtime.Speed}x{reason}.");
        }, stopping);
    }

    /// <summary>
    /// Run on the owner at admission, disconnect and selection changes, plus the existing periodic check for role and settings changes.
    /// </summary>
    internal SpeedPreset Apply()
    {
        var world = _loop.Runtime.World;
        int active = world.Players.All.Count(player => world.Authority.IsActive(player.Id));
        var choice = PlayersChoice(world.Authority, active);
        var selected = _override ?? choice;

        _loop.Runtime.Speed = _pauseWhenEmpty && active == 0 ? 0 : selected switch
        {
            SpeedPreset.Fast => world.AuthorityFastSpeed,
            SpeedPreset.Fastest => world.AuthorityFastestSpeed,
            SpeedPreset.Normal => 1,
            _ => 0,
        };
        return selected;
    }

    /// <summary>
    /// Each missing vote means normal. Fast outranks either extreme, which require unanimity even when mixed only with each other.
    /// </summary>
    SpeedPreset PlayersChoice(AuthorityGateway authority, int active)
    {
        int voted = 0, paused = 0, fastest = 0;
        foreach (var (connection, choice) in _votes)
        {
            var phase = authority.GetPhase(connection);
            if (phase is null) _votes.Remove(connection);
            if (phase != AdmissionPhase.Active) continue;

            voted++;
            if (choice == SpeedPreset.Pause) paused++;
            if (choice == SpeedPreset.Fastest) fastest++;
        }

        if (active == 0 || voted != active) return SpeedPreset.Normal;
        if (paused == active) return SpeedPreset.Pause;
        if (fastest == active) return SpeedPreset.Fastest;
        return paused + fastest < active ? SpeedPreset.Fast : SpeedPreset.Normal;
    }
}
