using System.Diagnostics;
using Meitou.Simulation.Replication;
using Meitou.Simulation.Replication.Protocol;

namespace Meitou.Game.Multiplayer;

/// <summary>
/// One outstanding world-map request and a short-lived reply, scoped to the rendered world, seat, faction and diplomacy revision.
/// </summary>
sealed class AlliedMapClient
{
    /// <summary>
    /// Serializes sending and applying the answer on the receive thread.
    /// </summary>
    readonly object _gate = new();

    /// <summary>
    /// The owning world and recipient, and the only reply id it currently accepts.
    /// </summary>
    (long Epoch, int Seat, int Faction, long Revision) _scope;

    /// <summary>
    /// A request awaiting a reply; 0 when none.
    /// </summary>
    uint _pending;

    /// <summary>
    /// Last send attempt and last successful reply, in Stopwatch ticks.
    /// </summary>
    long _askedAt, _answeredAt;

    /// <summary>
    /// The latest answered positions, replaced as one list.
    /// </summary>
    IReadOnlyList<AlliedMapMarker> _markers = [];

    /// <summary>
    /// Returns the scoped, non-stale positions and polls only when the caller is drawing the map.
    /// </summary>
    public IReadOnlyList<AlliedMapMarker> Poll(long epoch, int seat, int faction, long revision, bool allied, Func<uint> send)
    {
        lock (_gate)
        {
            if (_scope != (epoch, seat, faction, revision) || !allied)
            {
                _scope = (epoch, seat, faction, revision);
                _pending = 0;
                _answeredAt = 0;
                _markers = [];
            }

            if (!allied) return [];

            long now = Stopwatch.GetTimestamp();
            double since = _askedAt == 0 ? double.PositiveInfinity : Stopwatch.GetElapsedTime(_askedAt, now).TotalSeconds;
            if (since >= (_pending == 0 ? 1 : 3))
            {
                _askedAt = now;
                _pending = send();
            }

            return _answeredAt != 0 && Stopwatch.GetElapsedTime(_answeredAt, now).TotalSeconds < 3 ? _markers : [];
        }
    }

    /// <summary>
    /// Discards stale, superseded or changed-scope responses, including a reply from before a world or seat change.
    /// </summary>
    public void Receive(uint id, WireReader reader)
    {
        lock (_gate)
        {
            if (id == 0 || id != _pending || Stopwatch.GetElapsedTime(_askedAt).TotalSeconds >= 3) return;

            _pending = 0;
            var view = AlliedMapAnswers.Read(reader);
            if (view.Epoch != _scope.Epoch || view.Seat != _scope.Seat || view.Faction != _scope.Faction) return;

            _markers = view.Markers;
            _answeredAt = Stopwatch.GetTimestamp();
        }
    }
}
