using System.Diagnostics;
using Meitou.Simulation.Replication;
using Meitou.Simulation.Replication.Protocol;

namespace Meitou.Game.Settings;

/// <summary>
/// Correlates the settings queries and their acknowledgments on one replica connection.
/// </summary>
sealed class ServerRulesChannel
{
    /// <summary>
    /// Guards receive-thread replies against the UI's query, scope and acknowledgment state.
    /// </summary>
    readonly object _gate = new();

    /// <summary>
    /// The world this page belongs to and the last two requests' send times.
    /// </summary>
    long _epoch, _polledAt, _editedAt;

    /// <summary>
    /// One page-list query and one edit may be in progress.
    /// </summary>
    uint _poll, _edit;

    /// <summary>
    /// The last complete response's pages, or null before a reply.
    /// </summary>
    IReadOnlyList<ServerRulePageView>? _pages;

    /// <summary>
    /// A result waiting for the UI to consume.
    /// </summary>
    HostResult? _outcome;

    /// <summary>
    /// The independent channel's view for an open settings page.
    /// </summary>
    internal readonly record struct View(IReadOnlyList<ServerRulePageView>? Pages, HostResult? Outcome, bool Pending);

    /// <summary>
    /// Polls only on an open settings page and consumes the current request's result once.
    /// </summary>
    internal View Poll(long epoch, Func<uint> send)
    {
        lock (_gate)
        {
            if (_epoch != epoch)
            {
                _epoch = epoch;
                _poll = _edit = 0;
                _polledAt = 0;
                _pages = null;
                _outcome = null;
            }

            long now = Stopwatch.GetTimestamp();
            if (_edit != 0 && Stopwatch.GetElapsedTime(_editedAt, now).TotalSeconds >= 5)
            {
                _edit = 0;
                _outcome = HostResult.Failed;
            }

            double age = _polledAt == 0 ? double.PositiveInfinity : Stopwatch.GetElapsedTime(_polledAt, now).TotalSeconds;
            if (epoch > 0 && age >= (_poll == 0 ? 1 : 3))
            {
                _polledAt = now;
                _poll = send();
            }

            var view = new View(_pages, _outcome, _edit != 0);
            _outcome = null;
            return view;
        }
    }

    /// <summary>
    /// Allows only one page submission at once; a result from an expired request cannot apply to a later edit.
    /// </summary>
    internal bool Submit(ServerRulePageEdit edit, Func<ServerRulePageEdit, uint> send)
    {
        lock (_gate)
        {
            if (_epoch != edit.WorldEpoch || _edit != 0) return false;

            _editedAt = Stopwatch.GetTimestamp();
            _edit = send(edit);
            return _edit != 0;
        }
    }

    /// <summary>
    /// Admits the current query's complete page list for the same server world.
    /// </summary>
    internal void ReceivePages(uint id, WireReader reader)
    {
        lock (_gate)
        {
            if (id == 0 || id != _poll) return;

            _poll = 0;
            var data = ServerRulePages.ReadPages(reader);
            if (data.Epoch == _epoch) _pages = data.Pages;
        }
    }

    /// <summary>
    /// Admits the current edit's result, and asks the open page to refresh its revision.
    /// </summary>
    internal void ReceiveResult(uint id, WireReader reader)
    {
        lock (_gate)
        {
            if (id == 0 || id != _edit) return;

            _edit = 0;
            _outcome = (HostResult)reader.ReadByte();
            _poll = 0;
            _polledAt = 0;
            if (_outcome is HostResult.Ok or HostResult.SettingsChanged) _pages = null;
        }
    }
}
