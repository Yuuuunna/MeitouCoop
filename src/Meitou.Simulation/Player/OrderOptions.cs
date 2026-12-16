using System.Numerics;

namespace Meitou.Simulation.Player;

/// <summary>
/// The parts and options of an order given by <see cref="World.GiveOrder(CharacterId, Data.Gameplay.Ai.TaskType, OrderOptions)"/>
/// (docs/modding.md "Ordering characters"); room for more options. Engine API, not in the original.
/// </summary>
public sealed record OrderOptions
{
    /// <summary>
    /// The character or body the order targets; null: none.
    /// </summary>
    public CharacterId? Target { get; init; }

    /// <summary>
    /// The site the order names (a building or fixture id); null: none.
    /// </summary>
    public string? Site { get; init; }

    /// <summary>
    /// The point the order names (a move's goal).
    /// </summary>
    public Vector3 Point { get; init; }

    /// <summary>
    /// Queue the order after the others instead of replacing the queue.
    /// </summary>
    public bool Queued { get; init; }

    /// <summary>
    /// The distance from its target within which the order's job starts its work, in place of the row's own (null); a finite number, 0 or more.
    /// Read by the rows that walk to a target and then work there (<see cref="OrderEntry.Reach"/>); the others keep their own distance.
    /// </summary>
    public float? Reach { get; init; }

    /// <summary>
    /// The runtime id of a loose ground item (<see cref="Items.GroundItem.Id"/>) for <see cref="Data.Gameplay.Ai.TaskType.Pickup"/>; null: none.
    /// </summary>
    public int? GroundItemId { get; init; }

    /// <summary>
    /// Steal modifier for <see cref="GroundItemId"/>: another faction's loose item is taken when true, else the actor only walks to it.
    /// </summary>
    public bool Alt { get; init; } = true;

    /// <summary>
    /// Save/detail variant passed to <see cref="IOrderOwner.LoadDetail"/> when <see cref="Detail"/> is null (0: default variant).
    /// </summary>
    public int DetailKind { get; init; }

    /// <summary>
    /// Explicit owner payload placed on <see cref="OrderEntry.Detail"/>, overriding <see cref="IOrderOwner.LoadDetail"/> when non-null.
    /// </summary>
    public object? Detail { get; init; }

    /// <summary>
    /// Optional wrapper applied to the row's resolved <see cref="IOrderOwner"/> when constructing an <see cref="OrderEntry"/>.
    /// </summary>
    public Func<IOrderOwner, IOrderOwner>? BindOwner { get; init; }

    /// <summary>
    /// Optional attributed command bound to the order via <see cref="World.BindOrder"/>.
    /// </summary>
    public SimCommand? SourceCommand { get; init; }

    /// <summary>
    /// Optional player control grant used to authorize delegated player facility orders under <see cref="PlayerRegistry.RequiresExplicitControl"/>.
    /// </summary>
    public CharacterControl? ControlGrant { get; init; }
}
