using System.Numerics;
using Meitou.Simulation;
using Meitou.Simulation.Construction;
using Meitou.Simulation.Production;

namespace Meitou.Game.Ui;

/// <summary>
/// Derived once per displayed view, shared across scope changes and redraws.
/// </summary>
sealed class PartySites
{
    /// <summary>
    /// Published building list and derived lookup tables.
    /// </summary>
    WorldSnapshot? _source;

    /// <summary>
    /// Device properties by building id.
    /// </summary>
    readonly Dictionary<string, MachineSnapshot> _machines = [];

    /// <summary>
    /// Root sites by selection id.
    /// </summary>
    readonly Dictionary<string, BuildingSnapshot> _sites = [];
    /// <summary>
    /// Published manageable outposts by global town number.
    /// </summary>
    readonly Dictionary<int, BuildingSnapshot[]> _groups = [];
    /// <summary>
    /// Ordered pager keys.
    /// </summary>
    internal int[] Towns { get; private set; } = [];
    /// <summary>
    /// Buildings with a bed in the current view.
    /// </summary>
    readonly HashSet<string> _beds = [];
    /// <summary>
    /// Cached permission totals for the displayed page.
    /// </summary>
    readonly Dictionary<SiteRight, int> _counts = [];
    /// <summary>
    /// The recipient and scope used to compute the totals.
    /// </summary>
    (PartyView? Party, PlayerId Recipient, string? Site, int Size) _key;

    /// <summary>
    /// Release the previous view when leaving the panel.
    /// </summary>
    internal void Clear()
    {
        _source = null;
        _key = default;
        _sites.Clear();
        _machines.Clear();
        _groups.Clear();
        _beds.Clear();
    }

    /// <summary>
    /// Only published manager-owned roots can be named in an outpost edit.
    /// </summary>
    internal void Refresh(WorldSnapshot view, PartyView party)
    {
        if (ReferenceEquals(_source, view) && ReferenceEquals(_key.Party, party)) return;
        Clear();
        _source = view;
        foreach (var machine in view.Machines) _machines.Add(machine.Site, machine);
        _key.Party = party;
        foreach (var site in view.Buildings.Where(s => s.WallParent is null)) _sites.Add(site.Id, site);
        foreach (var group in _sites.Values.Where(s => s.OutpostNumber > 0 && party.ManagedFactions.Contains(s.Owner)).GroupBy(s => s.OutpostNumber))
            _groups.Add(group.Key, [.. group]);
        Towns = [.. _groups.Keys.Order()];
        foreach (var bed in view.Beds) _beds.Add(bed.Id);
    }

    /// <summary>
    /// Resolve the inspected root, including nearby grants from another player.
    /// </summary>
    internal BuildingSnapshot? Find(string? id) => id is null ? null : _sites.GetValueOrDefault(id);

    /// <summary>
    /// All displayed roots in the selected outpost.
    /// </summary>
    internal BuildingSnapshot[] Group(int number) => _groups[number];

    /// <summary>
    /// Count granted sites, including mixed scopes. None represents the lifetime switch.
    /// </summary>
    internal Dictionary<SiteRight, int> Counts(PartyView party, PlayerId recipient, BuildingSnapshot[] targets)
    {
        var key = (party, recipient, targets[0].Id, targets.Length);
        if (_key == key) return _counts;
        _key = key;
        _counts.Clear();
        foreach (var site in targets)
        {
            if (party.Received(recipient, site.Id) is not { } grant) continue;
            if (grant.Persistent) Add(SiteRight.None);
            if ((grant.Rights & SiteChange.Blueprints) == SiteChange.Blueprints) Add(SiteChange.Blueprints);
            for (uint bits = (uint)grant.Rights; bits != 0; bits &= bits - 1)
                Add((SiteRight)(1u << BitOperations.TrailingZeroCount(bits)));
        }
        return _counts;

        void Add(SiteRight right) => _counts[right] = _counts.GetValueOrDefault(right) + 1;
    }

    /// <summary>
    /// Single-site controls mirror the displayed fixtures and machine type. The authority validates each requested bit.
    /// </summary>
    internal bool Supports(BuildingSnapshot site, SiteRight right)
    {
        var machine = _machines.GetValueOrDefault(site.Id);
        return right switch
        {
            SiteRight.None => site.LevelPlacement is null && !_counts.ContainsKey(SiteRight.Demolish),
            SiteRight.Upgrade or SiteRight.Demolish => site.LevelPlacement is null,
            SiteRight.Doors => _source!.DoorGroupRevisions.ContainsKey(site.Id),
            SiteRight.Bed => _beds.Contains(site.Id + "@bed0"),
            SiteRight.Place or SiteChange.Blueprints => site.OutpostNumber > 0,
            SiteRight.Arrange or SiteRight.Settings => machine?.IsStorage == true,
            SiteRight.Research => machine is { TechLevel: > 0 },
            SiteRight.Operate => machine is { Operable: true, IsStorage: false, TechLevel: <= 0 },
            SiteRight.Queue => machine?.Craft is not null,
            SiteRight.View or SiteRight.Deposit or SiteRight.Withdraw or SiteRight.Haul => machine is not null,
            _ => true
        };
    }
}
