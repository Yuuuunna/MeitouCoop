using System.Numerics;
using Meitou.Data.World;

namespace Meitou.Simulation;

public enum TalkHintStatus { Unavailable, Available, StaleAuthority, Unknown }
public sealed record PlayerTalkHint(TalkHintStatus Status, ulong StateRevision);

public sealed partial class World
{
    internal bool TalkBusy(CharacterId npc, PlayerId actor) => _dialogues?.IsBusy(this, npc, actor) == true;
    Vector3? ObservationAnchor(CharacterControl grant)
    {
        if (!Players.Validate(grant) || !Entities.TryResolve(grant.Entity, out var id) || Characters.Cold(id.Slot) is not { } cold) return null;
        int slot = Characters.TryResolveNext(cold.CarriedBy, out int carrier) ? carrier : id.Slot;
        return Characters.Current[slot].Position;
    }

    static bool InsideObservation(Vector3 position, IReadOnlySet<ZoneCoordinate>? zones, List<Vector3> anchors, float radiusSquared)
    {
        if (zones is not null && !zones.Contains(WorldLayout.ZoneOf(position.X, position.Z))) return false;

        var point = new Vector2(position.X, position.Z);
        foreach (var anchor in anchors)
            if (Vector2.DistanceSquared(new(anchor.X, anchor.Z), point) <= radiusSquared) return true;

        return false;
    }

    internal bool CanObserveCharacter(PlayerId player, CharacterId target, PlayerViewRequest request, PlayerObservationRules rules)
    {
        rules.Validate();
        if (request.Zones is { Count: > 256 } || request.Zones?.Any(z => !z.IsInsideGrid) == true) throw new ArgumentException("Invalid observation filter.", nameof(request));
        if (!Characters.TryResolveNext(target, out int slot)) return false;
        var anchors = Players.KnownRoles(player).Select(ObservationAnchor).OfType<Vector3>().ToList();
        return InsideObservation(Characters.Current[slot].Position, request.Zones?.ToHashSet(), anchors, rules.Radius * rules.Radius);
    }

    /// <summary>
    /// Static level furniture is known from matching content, but inspecting its live power still requires the player's current observation area.
    /// This read-only check never grants work, inventory or building-management authority.
    /// </summary>
    internal bool CanObserveLevelBuilding(PlayerId player, string key, PlayerViewRequest? request, PlayerObservationRules? rules)
    {
        if (request is null || rules is null || _production?.LevelBuildingPosition(this, key) is not { } position) return false;
        return CanObservePoint(player, position, request, rules);
    }

    /// <summary>
    /// Applies the recipient's existing subscription and current authorized role anchors to a point in the world.
    /// </summary>
    internal bool CanObservePoint(PlayerId player, Vector3 position, PlayerViewRequest request, PlayerObservationRules rules)
    {
        var anchors = Players.KnownRoles(player).Select(ObservationAnchor).OfType<Vector3>().ToList();
        return InsideObservation(position, request.Zones?.ToHashSet(), anchors, rules.Radius * rules.Radius);
    }
}
