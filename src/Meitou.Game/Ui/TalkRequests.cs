using System.Diagnostics;
using Meitou.Game.Host;
using Meitou.Simulation.Dialogue;
using Meitou.Simulation;

namespace Meitou.Game.Ui;

/// <summary>
/// Deferred talk clicks whose eligibility is still pending, fenced by world identity and current speaker visibility.
/// </summary>
sealed class TalkRequests(PlayerInterface player)
{
    /// <summary>
    /// A pending click, its speaker, selection, hostility and wall-clock expiry.
    /// </summary>
    sealed record PendingTalk(object World, ulong Epoch, CharacterSnapshot Target, CharacterId Speaker, CharacterId[] Selection,
        bool Quick, bool WasHostile, long Started);

    /// <summary>
    /// The latest deferred talk click; another command or pointer press cancels it.
    /// </summary>
    PendingTalk? _pendingTalk;

    /// <summary>
    /// The request to retire after an unrelated pointer press, unless that press confirmed a repeat of the same quick talk.
    /// </summary>
    PendingTalk? _cancelOnPress;

    /// <summary>
    /// Whether talk is available or still awaiting an eligibility answer.
    /// </summary>
    internal bool TalkOffered(CharacterId target, CharacterId speaker) => player.Session.CanTalk(target, speaker) || player.Session.TalkHintPending(target, speaker);

    /// <summary>
    /// Submits a talk intent when eligible, otherwise waits for its pending hint.
    /// </summary>
    internal void RequestTalk(CharacterId speaker, CharacterId target)
    {
        if (player.Session.CanTalk(target, speaker)) player.Say(new TalkOrder(speaker, target) { Tick = player.Session.CommandTick });
        else if (player.Session.TalkHintPending(target, speaker) && player.Session.CurrentSnapshot.Characters.FirstOrDefault(c => c.Id == target) is { } character)
            WaitForTalkHint(character, speaker, [speaker], quick: false);
        else player.Notice("This character cannot talk right now.");
    }

    /// <summary>
    /// Remembers a pending click without issuing an attack fallback.
    /// </summary>
    internal void WaitForTalkHint(CharacterSnapshot target, CharacterId speaker, IReadOnlyList<CharacterId> selected, bool quick)
        => _pendingTalk = new(player.Session.WorldIdentity, ViewEpoch, target, speaker, selected.ToArray(), quick,
            player.PointerPanel.Hostile(target), Stopwatch.GetTimestamp());

    /// <summary>
    /// Remote view replacement can invalidate character identities without changing the session object.
    /// </summary>
    ulong ViewEpoch => (player.Session as RemotePlayerSession)?.PresentationEpoch ?? 0;

    /// <summary>
    /// Whether the original request still belongs to the current world and remote view.
    /// </summary>
    bool CurrentView(PendingTalk pending) => ReferenceEquals(pending.World, player.Session.WorldIdentity) && pending.Epoch == ViewEpoch;

    /// <summary>
    /// Resolves a pending hint within two seconds while its world, target and controlled speaker remain current.
    /// </summary>
    internal void Poll()
    {
        if (_pendingTalk is not { } pending) return;
        if (!CurrentView(pending))
        {
            _pendingTalk = null;
            return;
        }
        var snapshot = player.Session.CurrentSnapshot;
        if (snapshot.Characters.FirstOrDefault(c => c.Id == pending.Target.Id) is not { IsPlayer: false } target ||
            target.Faction != pending.Target.Faction || target.Body is { Dead: true } or { Unconscious: true } || !target.CarriedBy.IsNone ||
            !snapshot.Characters.Any(c => c.Id == pending.Speaker && c.IsPlayer && c.Body is not ({ Dead: true } or { Unconscious: true })))
        {
            _pendingTalk = null;
            return;
        }
        if (Stopwatch.GetElapsedTime(pending.Started) > TimeSpan.FromSeconds(2))

        {
            _pendingTalk = null;
            player.Notice("This character cannot talk right now.");
            return;
        }
        bool available = player.Session.CanTalk(target.Id, pending.Speaker);
        if (player.Session.TalkHintPending(target.Id, pending.Speaker)) return;
        _pendingTalk = null;
        if (!pending.Quick)
        {
            if (available) player.Say(new TalkOrder(pending.Speaker, target.Id) { Tick = player.Session.CommandTick });
            else player.Notice("This character cannot talk right now.");
        }
        else if (pending.WasHostile || !player.PointerPanel.Hostile(target)) player.QuickOrderFor(target, pending.Selection)?.Do?.Invoke();
    }

    /// <summary>
    /// Records the pending click before dispatch so a genuinely new click cannot be cancelled on the way out.
    /// </summary>
    internal void BeginPointerPress() => _cancelOnPress = _pendingTalk;

    /// <summary>
    /// Keeps an existing quick talk on a repeat press of its exact target and original speaker selection.
    /// The caller must not queue a second quick order for this press.
    /// </summary>
    internal bool KeepRepeatedQuickPress(CharacterId target, IReadOnlyList<CharacterId> selected)
    {
        if (_cancelOnPress is not { Quick: true } pending || !ReferenceEquals(pending, _pendingTalk)
            || pending.Target.Id != target || !CurrentView(pending)
            || !pending.Selection.SequenceEqual(selected))
            return false;

        _cancelOnPress = null;
        return true;
    }

    /// <summary>
    /// Retires the old request after an unrelated press, preserving a new request created during dispatch.
    /// </summary>
    internal void EndPointerPress()
    {
        if (ReferenceEquals(_cancelOnPress, _pendingTalk)) _pendingTalk = null;
        _cancelOnPress = null;
    }

    /// <summary>
    /// Drops the pending talk click.
    /// </summary>
    internal void Cancel() => _pendingTalk = null;

}