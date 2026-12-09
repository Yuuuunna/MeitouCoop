using System.Numerics;
using Meitou.Simulation;

namespace Meitou.Modding;

/// <summary>
/// What kind of world target an actor-scoped crosshair prompt currently points at.
/// </summary>
public enum ModInteractionKind
{
    /// <summary>
    /// No target.
    /// </summary>
    None,

    /// <summary>
    /// Another character, prisoner, body, or squadmate.
    /// </summary>
    Character,

    /// <summary>
    /// A loose item or bag lying on the ground or in a fixture.
    /// </summary>
    GroundItem,

    /// <summary>
    /// A chest, barrel, storage box, or shop container.
    /// </summary>
    Container,

    /// <summary>
    /// A hinged or sliding door or gate.
    /// </summary>
    Door,

    /// <summary>
    /// A bed or camp bed.
    /// </summary>
    Bed,

    /// <summary>
    /// A prison cage or prisoner pole.
    /// </summary>
    Cage,

    /// <summary>
    /// A chair, bench, or throne.
    /// </summary>
    Seat,

    /// <summary>
    /// A training dummy.
    /// </summary>
    Dummy,

    /// <summary>
    /// A resource rock node.
    /// </summary>
    Rock,

    /// <summary>
    /// A town or player-built mounted turret.
    /// </summary>
    Turret,

    /// <summary>
    /// A workbench, furnace, generator, farm, well, or storage building.
    /// </summary>
    Machine,

    /// <summary>
    /// A construction site or buyable/owned house.
    /// </summary>
    Building,

    /// <summary>
    /// A world object registered by a code mod.
    /// </summary>
    ModObject,
}

/// <summary>
/// One executable action offered for a world interaction prompt.
/// </summary>
/// <param name="RawCaption">Untranslated canonical English verb caption.</param>
/// <param name="Caption">Localized display caption.</param>
/// <param name="Chance">Optional success percentage in <c>0..100</c>.</param>
/// <param name="Available">Whether the action can start immediately without Shift-job fallback.</param>
/// <param name="IsCrime">Whether the action constitutes theft, kidnapping, trespassing lockpick, or unprovoked assault.</param>
/// <param name="Execute">Dispatches the action for the queried actor and current selection.</param>
public readonly record struct ModInteractionVerb(
    string RawCaption,
    string Caption,
    float? Chance,
    bool Available,
    bool IsCrime,
    Action Execute);

/// <summary>
/// The interaction prompt resolved at a screen ray for a single controlled character.
/// </summary>
/// <param name="Kind">Target category.</param>
/// <param name="TargetName">Localized name of the target.</param>
/// <param name="Position">Representative world position of the target.</param>
/// <param name="Distance">Distance in world units from the actor's root to the target.</param>
/// <param name="PrimaryIndex">Zero-based index in <paramref name="Verbs"/> for quick activation, or <c>-1</c> for hold-menu only.</param>
/// <param name="Verbs">Ordered list of available actions.</param>
public sealed record ModInteractionPrompt(
    ModInteractionKind Kind,
    string TargetName,
    Vector3 Position,
    float Distance,
    int PrimaryIndex,
    IReadOnlyList<ModInteractionVerb> Verbs)
{
    /// <summary>
    /// Target character identifier when <see cref="Kind"/> is <see cref="ModInteractionKind.Character"/> or an occupied cage occupant.
    /// </summary>
    public CharacterId? Character { get; init; }
}
