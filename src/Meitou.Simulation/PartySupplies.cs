using System.Numerics;
using Meitou.Simulation.FirstAid;
using Meitou.Simulation.Items;
using Meitou.Simulation.Locks;
using Meitou.Simulation.Production;

namespace Meitou.Simulation;

/// <summary>
/// Party members can consume supplies in nearby shared warehouses. Character inventories remain private.
/// </summary>
internal sealed class PartySupplies(World world)
{
    /// <summary>
    /// The machine spatial index limits candidates to nearby sources.
    /// </summary>
    internal (ItemInstance Item, Inventory Owner)? Find(int slot, int function)
    {
        if (world.Characters.Cold(slot) is not { IsPlayer: true, IsImprisoned: false } user) return null;
        if (world.Players.ControlOf(user.Id) is not { } grant || world.Players.Find(grant.Player)?.OpenFactions is not { Count: > 0 } owners) return null;
        if (world.SystemOf<ProductionSystem>() is not { } production) return null;
        var search = new Search(world, user, function, world.Characters.Current[slot].Position);
        foreach (var machine in world.Machines.Sources(search.At))
        {
            if (!machine.Data.IsStorageBuilding || machine.Storage is not { } grid) continue;
            if (world.Buildings.Find(machine.Site) is not { Complete: true } site || !owners.ContainsKey(site.Owner)) continue;
            if (ProductionSystem.WorkSiteOpen(world, site)) search.Consider(grid, site.Position, production.Settings.TransferReach, site.Id);
        }
        return search.Result;
    }

    /// <summary>
    /// Only warehouse consumption changes the published machine view.
    /// </summary>
    internal void Consumed(CharacterCold user, Inventory owner)
    {
        if (world.Machines.Sources(world.Characters.Current[user.Id.Slot].Position).Any(m => m.Storage == owner)) world.Machines.Touch();
    }

    /// <summary>
    /// Per-query state for parallel job searches.
    /// </summary>
    struct Search(World world, CharacterCold user, int function, Vector3 origin)
    {
        /// <summary>
        /// Current position of the consumer.
        /// </summary>
        internal readonly Vector3 At = origin;

        /// <summary>
        /// Nearest usable item and the grid that owns it.
        /// </summary>
        internal (ItemInstance Item, Inventory Owner)? Result;

        /// <summary>
        /// Distance to the best eligible source so far.
        /// </summary>
        float _best = float.PositiveInfinity;

        /// <summary>
        /// Shared supplies must be reachable on the same floor. Storage priorities and item-specific filters still apply.
        /// </summary>
        internal void Consider(Inventory grid, Vector3 position, float reach, string site)
        {
            float distance = Vector3.DistanceSquared(At, position);
            if (!(distance < _best && distance <= reach * reach) || MathF.Abs(At.Y - position.Y) > ContainerAccess.ContainerFloorSlack) return;
            if (world.Sight.PlaceAt(position) != world.Sight.PlaceAt(At) || world.SystemOf<LockSystem>()?.NotBlocked(world, At, position) == false) return;
            var item = function == FeedSystem.FoodFunction
                ? FeedSystem.Best(grid.Items, user.Race!, user.Medical is { HasStatsObject: false })
                : FirstAidSystem.Fewest(grid.Items, function);
            if (item is null || item.Death || item.LockedOn || item.Charges <= 0) return;
            if (!world.StorageAllows(user, site, StorageUse.Take, item.Record)) return;
            Result = (item, grid);
            _best = distance;
        }
    }
}
