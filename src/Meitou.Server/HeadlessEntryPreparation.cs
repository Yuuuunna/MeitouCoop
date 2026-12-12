using System.Numerics;
using Meitou.Data.World;
using Meitou.Runtime;
using Meitou.Simulation;
using Meitou.Simulation.Population;

namespace Meitou.Server;

/// <summary>Retain the arrival neighbourhood and the exact regions needed to restore the saved party.</summary>
public sealed class HeadlessEntryPreparation(HeadlessWorld host, ServerWorldLoop loop)
{
    sealed record Preparation(World World, CharacterControl Grant, ZoneCoordinate Centre, ZoneCoordinate[] Zones,
        (EntityId Role, ZoneCoordinate Zone)[] Roles, Vector3[] Observers, IDisposable Lease);

    enum Stage { Navigation, Population, Restore, Ready, Revoked }

    static ZoneCoordinate Zone(Vector3 at) => WorldLayout.ZoneOf(at.X, at.Z);

    internal static ZoneCoordinate[] RequiredZones(ZoneCoordinate centre, IEnumerable<ZoneCoordinate> members)
    {
        var zones = members.ToHashSet();
        if (zones.Any(z => !z.IsInsideGrid)) throw new InvalidDataException("Saved party lies outside the world grid.");
        for (int z = -1; z <= 1; z++)
        for (int x = -1; x <= 1; x++)
        {
            var zone = new ZoneCoordinate(centre.X + x, centre.Y + z);
            if (zone.IsInsideGrid) zones.Add(zone);
        }
        return zones.OrderBy(z => z.X).ThenBy(z => z.Y).ToArray();
    }

    Preparation? Begin(AuthorityConnection connection, EntityId entity)
    {
        if (!ReferenceEquals(host.Runtime, loop.Runtime) || host.Content.Navigation is null) return null;
        var world = host.World;
        if (Locate(world, connection, entity) is not { Position: { } at } location) return null;
        var centre = Zone(at);
        if (!centre.IsInsideGrid) return null;
        var locations = world.StoredPlayerRoles?.RestoreLocations(entity).ToArray() ?? [];
        var roles = locations.Select(r => (r.Role, Zone: Zone(r.Position))).ToArray();
        var demand = new HashSet<ZoneCoordinate>();
        foreach (var member in locations)
            if (member.Anchor is { } atNpc)
                ZoneActivation.AddZonesAround(new(atNpc.X, 0, atNpc.Y), 0, demand);
        demand.RemoveWhere(zone => !zone.IsInsideGrid);
        var zones = RequiredZones(centre, roles.Select(r => r.Zone).Concat(demand));
        var observers = world.Players.KnownRoles(connection.Player)
            .Select(role => Locate(world, connection, role.Entity)?.Position)
            .OfType<Vector3>()
            .ToArray();
        return new(world, location.Grant, centre, zones, roles, observers, world.Regions.Retain(zones, simulation: true));
    }

    static PlayerRoleLocation? Locate(World world, AuthorityConnection connection, EntityId entity)
    {
        if (world.HasPendingDurableMutation || world.Authority.GetPhase(connection) != AdmissionPhase.Preparing) return null;
        var role = world.Authority.LocateRole(connection, entity);
        return role?.Availability is PlayerRoleAvailability.Available or PlayerRoleAvailability.Stored ? role : null;
    }

    public async Task<bool> PrepareAsync(AuthorityConnection connection, EntityId entity, CancellationToken cancellation)
    {
        var plan = await loop.InvokeAsync(() => Begin(connection, entity), cancellation).ConfigureAwait(false);
        if (plan is null) return false;
        using var lease = plan.Lease;
        var navigation = host.Content.Navigation!;
        var stage = Stage.Navigation;
        try
        {
            await loop.InvokeAsync(() => host.Runtime.Synchronize(), cancellation).ConfigureAwait(false);
            while (stage is not (Stage.Ready or Stage.Revoked))
            {
                if (stage == Stage.Navigation)
                    await host.PrepareArrivalAsync(plan.Zones, plan.Observers, cancellation).ConfigureAwait(false);
                stage = await loop.InvokeAsync(() => Advance(connection, plan), cancellation).ConfigureAwait(false);
                if (stage is not (Stage.Ready or Stage.Revoked))
                    await Task.Delay(10, cancellation).ConfigureAwait(false);
            }
            return stage == Stage.Ready;
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            var missing = plan.Zones.Where(z => !navigation.IsReady(z)).Select(z => $"{z.X}.{z.Y}");
            var roles = plan.Roles.Select(r => $"{r.Role.Value}@{r.Zone.X}.{r.Zone.Y}");
            Console.Error.WriteLine($"admission {DateTime.UtcNow:O} interrupted player={connection.Player.Value} role={entity.Value} " +
                $"stage={stage} missingZones=[{string.Join(',', missing)}] restoreRoles=[{string.Join(',', roles)}]");
            throw;
        }
    }

    Stage Advance(AuthorityConnection connection, Preparation plan)
    {
        var world = plan.World;
        var entity = plan.Grant.Entity;
        if (!ReferenceEquals(world, host.World)) return Stage.Revoked;
        if (Locate(world, connection, entity) is not { Position: { } at } location || location.Grant != plan.Grant) return Stage.Revoked;
        var current = Zone(at);
        if (Math.Abs(current.X - plan.Centre.X) > 1 || Math.Abs(current.Y - plan.Centre.Y) > 1) return Stage.Revoked;

        host.Runtime.Synchronize();
        bool population = world.PreparePopulation(at);
        var navigation = host.Content.Navigation!;
        if (!plan.Zones.All(navigation.IsReady)) return Stage.Navigation;
        if (!world.Entities.TryResolve(entity, out _) && world.StoredPlayerRoles is { } stored)
        {
            stored.Restore(entity, p => navigation.IsReady(Zone(p)));
            if (stored.Failed(entity)) throw new InvalidDataException($"Stored role {entity.Value} could not be restored.");
        }
        if (!population) return Stage.Population;
        if (!world.Entities.TryResolve(entity, out var role)) return Stage.Restore;
        return world.Players.ControlOf(role) == plan.Grant ? Stage.Ready : Stage.Revoked;
    }
}
