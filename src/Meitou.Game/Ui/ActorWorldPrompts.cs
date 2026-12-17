using System.Diagnostics;
using System.Numerics;
using Meitou.Data.Gameplay.Construction;
using Meitou.Game.Building;
using Meitou.Localisation;
using Meitou.Modding;
using Meitou.Simulation;
using Meitou.Simulation.Locks;
using Meitou.Simulation.Player;
using Meitou.Simulation.Production;

namespace Meitou.Game.Ui;

/// <summary>
/// Resolves actor-scoped world interaction prompts along a camera ray for third-person control.
/// </summary>
sealed class ActorWorldPrompts(PlayerInterface player)
{
    /// <summary>
    /// Whether the local viewer's faction owns a site or fixture.
    /// </summary>
    bool OwnsProperty(int owner) => owner >= 0 && owner == player.Viewer.Faction;

    /// <summary>
    /// Updates the session's pointed character.
    /// </summary>
    void SetPointed(CharacterId target) => player.Session.Pointed = target;

    /// <summary>
    /// Reuse window for crosshair ray-picks while the camera moves, matching <see cref="PointerView"/>.
    /// </summary>
    const double CacheSeconds = 0.05;

    /// <summary>
    /// Lifetime for keeping crosshair hover synced when the pointer is locked.
    /// </summary>
    const double OverrideSeconds = 0.15;

    /// <summary>
    /// Cached query parameters and result.
    /// </summary>
    (CharacterId Actor, Vector2 Pixel, float MaxDistance, bool Ctrl, bool Shift, long Tick, WorldSnapshot? Snapshot, long Revision, long Stamp, ModInteractionPrompt? Prompt) _cache;

    /// <summary>
    /// Last character published to <see cref="Host.ClientSession.Pointed"/> by crosshair prompts.
    /// </summary>
    CharacterId _lastPointed = CharacterId.None;

    /// <summary>
    /// Last level town building inspected for purchase or door group toggles.
    /// </summary>
    string? _inspectedBuilding;

    /// <summary>
    /// Timestamp of the last active query.
    /// </summary>
    long _lastQueryStamp;

    /// <summary>
    /// Pointer style implied by the current crosshair target.
    /// </summary>
    string _lastPointerName = "arrow";

    /// <summary>
    /// Last building pick for hover outline syncing.
    /// </summary>
    (BuildingSelection.SelectedBuilding Building, float T)? _lastBuildingHit;

    /// <summary>
    /// Supplies the crosshair hover target to <see cref="PointerView"/> while third-person prompts are active.
    /// </summary>
    internal bool TryOverridePoint(out (long Tick, Vector2 Mouse, bool Ctrl, bool Alt, string Name, CharacterId? Target,
        (BuildingSelection.SelectedBuilding Building, float T)? Building) point)
    {
        if (_lastQueryStamp == 0 || Stopwatch.GetElapsedTime(_lastQueryStamp).TotalSeconds >= OverrideSeconds)
        {
            point = default;
            return false;
        }

        if (SuppressedByUi())
        {
            point = default;
            return false;
        }

        point = (-1, player.Mouse, player.CtrlHeld, player.AltHeld, _lastPointerName,
            _lastPointed.IsNone ? null : _lastPointed, _lastBuildingHit);
        return true;
    }

    /// <summary>
    /// Drops crosshair hover ownership when pointer lock releases.
    /// </summary>
    internal void ClearOverride()
    {
        _lastQueryStamp = 0;
        _lastPointerName = "arrow";
        _lastBuildingHit = null;
        SyncPointed(CharacterId.None);
        SyncInspectedBuilding(null);
    }

    /// <summary>
    /// Finds the nearest unobstructed world interaction target for <paramref name="actor"/> along <paramref name="pixel"/>.
    /// </summary>
    internal ModInteractionPrompt? Query(CharacterId actor, Vector2 pixel, float maxDistance, bool immediate)
    {
        var snapshot = player.Session.CurrentSnapshot;
        var actorSnap = FindCharacter(snapshot, actor);
        if (actorSnap is null || !player.IsViewers(actorSnap) || maxDistance <= 0)
        {
            ClearOverride();
            return null;
        }

        _lastQueryStamp = Stopwatch.GetTimestamp();
        if (!immediate && CacheValid(actor, pixel, maxDistance, snapshot)) return _cache.Prompt;

        var prompt = ComputePrompt(snapshot, actorSnap, pixel, maxDistance);
        _cache = (actor, pixel, maxDistance, player.CtrlHeld, player.SlowModifier, snapshot.Tick, snapshot, snapshot.BuildingsRevision, _lastQueryStamp, prompt);
        return prompt;
    }

    /// <summary>
    /// Whether the pointer currently belongs to a screen or drag operation.
    /// </summary>
    bool SuppressedByUi()
    {
        if (player.UiVisible && player.PointerPanel.PointerOverUi) return true;
        if (player.UiCapturesPointer || player.ContextMenuWindow.ContextMenuOpen || player.ModalOpen) return true;
        return player.Dragging || player.SettingsOpen || player.TitleOpen;
    }

    /// <summary>
    /// Whether the cached prompt can be reused this frame.
    /// </summary>
    bool CacheValid(CharacterId actor, Vector2 pixel, float maxDistance, WorldSnapshot snapshot)
    {
        if (_cache.Stamp == 0 || _cache.Actor != actor || _cache.Pixel != pixel) return false;
        if (_cache.MaxDistance != maxDistance || _cache.Ctrl != player.CtrlHeld || _cache.Shift != player.SlowModifier) return false;
        if (_cache.Tick != snapshot.Tick || !ReferenceEquals(_cache.Snapshot, snapshot) || _cache.Revision != snapshot.BuildingsRevision) return false;
        return Stopwatch.GetElapsedTime(_cache.Stamp).TotalSeconds < CacheSeconds;
    }

    /// <summary>
    /// Evaluates the ray pick across characters, furniture, items, machines, sites, mod objects, and town buildings.
    /// </summary>
    ModInteractionPrompt? ComputePrompt(WorldSnapshot snapshot, CharacterSnapshot actorSnap, Vector2 pixel, float maxDistance)
    {
        if (player.Ray(pixel) is not { } ray)
        {
            ClearPointedVisuals();
            return null;
        }

        var actorRoot = player.Where(actorSnap);
        float minT = MathF.Max(0f, Vector3.Dot(actorRoot - ray.Origin, ray.Direction) - 4f);
        player.Picking.BeginShared();
        try
        {
            return ResolveNearest(snapshot, actorSnap, actorRoot, pixel, ray, minT, maxDistance);
        }
        finally
        {
            player.Picking.EndShared();
        }
    }

    /// <summary>
    /// Picks the closest valid target along the camera ray and builds its localized verb list.
    /// </summary>
    ModInteractionPrompt? ResolveNearest(WorldSnapshot snapshot, CharacterSnapshot actorSnap, Vector3 actorRoot,
        Vector2 pixel, (Vector3 Origin, Vector3 Direction) ray, float minT, float maxDistance)
    {
        var pick = PickBestTarget(snapshot, actorSnap.Id, actorRoot, pixel, ray, minT, maxDistance);
        if (pick.Kind == ModInteractionKind.None)
            return FallbackBuildingPrompt(snapshot, actorSnap.Id, actorRoot, pixel, ray, minT, maxDistance);

        SyncInspectedBuilding(null);
        _lastBuildingHit = null;
        return BuildTargetPrompt(snapshot, actorSnap, actorRoot, pixel, pick);
    }

    /// <summary>
    /// Candidate target produced by a screen ray pick.
    /// </summary>
    readonly record struct PickedTarget(ModInteractionKind Kind, float T, float Distance, Vector3 HitPoint)
    {
        /// <summary>
        /// Target character identifier for characters and cages.
        /// </summary>
        public CharacterId CharacterId { get; init; }

        /// <summary>
        /// Ground item identifier.
        /// </summary>
        public int ItemId { get; init; }

        /// <summary>
        /// Container spot.
        /// </summary>
        public ContainerSpot? Container { get; init; }

        /// <summary>
        /// Picked door and lock state.
        /// </summary>
        public (DoorPick Door, bool Locked)? Door { get; init; }

        /// <summary>
        /// Bed spot.
        /// </summary>
        public BedSpot? Bed { get; init; }

        /// <summary>
        /// Cage spot.
        /// </summary>
        public CageSpot? Cage { get; init; }

        /// <summary>
        /// Seat spot.
        /// </summary>
        public SeatSpot? Seat { get; init; }

        /// <summary>
        /// Training dummy spot.
        /// </summary>
        public TrainingSpot? Dummy { get; init; }

        /// <summary>
        /// Resource rock node.
        /// </summary>
        public ResourceNode? Rock { get; init; }

        /// <summary>
        /// Town turret placement key and record.
        /// </summary>
        public (string Key, string Record)? TownTurret { get; init; }

        /// <summary>
        /// Level machine or interior workbench hit.
        /// </summary>
        public (Simulation.Navigation.PlacedBuilding Building, WorldBuildingInfo Info, Vector2[] Hull, float Y, float T)? TownMachine { get; init; }

        /// <summary>
        /// Player-built site snapshot.
        /// </summary>
        public Simulation.Construction.BuildingSnapshot? Site { get; init; }

        /// <summary>
        /// Registered mod world object.
        /// </summary>
        public (string Owner, UiWorldObject Obj)? ModObject { get; init; }
    }

    /// <summary>
    /// Compares all interactive ray targets and selects the nearest one ahead of the controlled actor.
    /// </summary>
    PickedTarget PickBestTarget(WorldSnapshot snapshot, CharacterId actorId, Vector3 actorRoot,
        Vector2 pixel, (Vector3 Origin, Vector3 Direction) ray, float minT, float maxDistance)
    {
        var best = new PickedTarget(ModInteractionKind.None, float.MaxValue, 0, default);
        void Offer(PickedTarget candidate)
        {
            if (candidate.T < best.T) best = candidate;
        }

        if (AcceptCharacterPick(actorId, actorRoot, pixel, ray, minT, maxDistance) is { } charPick)
            Offer(charPick);

        var itemHit = player.GroundItemPicks.PickGroundItemAt(pixel);
        if (itemHit is { } item && AcceptGroundItem(snapshot, actorRoot, ray, minT, maxDistance, item) is { } itemPick)
            Offer(itemPick);

        var containerHit = player.Furniture.PickContainerAt(pixel);
        var townMachine = player.TownMachines.PickAt(pixel);
        if (containerHit is { } cb && townMachine is { } tmBox && TownMachineUse.SiteOf(tmBox.Building) == cb.Container.Id)
        {
            if (AcceptPoint(ray, actorRoot, Math.Min(cb.T, tmBox.T), minT, maxDistance) is { } tmBoxHit)
                Offer(new PickedTarget(ModInteractionKind.Machine, tmBoxHit.T, tmBoxHit.Distance, tmBoxHit.Point) { TownMachine = tmBox });
        }
        else
        {
            if (containerHit is { } container && AcceptPoint(ray, actorRoot, container.T, minT, maxDistance) is { } contHit)
                Offer(new PickedTarget(ModInteractionKind.Container, contHit.T, contHit.Distance, contHit.Point) { Container = container.Container });
            if (townMachine is { } tm && AcceptPoint(ray, actorRoot, tm.T, minT, maxDistance) is { } tmHit)
                Offer(new PickedTarget(ModInteractionKind.Machine, tmHit.T, tmHit.Distance, tmHit.Point) { TownMachine = tm });
        }

        if (player.Furniture.PickDoorAt(pixel) is { } door && AcceptPoint(ray, actorRoot, door.T, minT, maxDistance) is { } doorHit)
            Offer(new PickedTarget(ModInteractionKind.Door, doorHit.T, doorHit.Distance, doorHit.Point) { Door = door.Pick });

        if (player.Furniture.PickSeatAt(pixel) is { } seat && AcceptPoint(ray, actorRoot, seat.T, minT, maxDistance) is { } seatHit)
            Offer(new PickedTarget(ModInteractionKind.Seat, seatHit.T, seatHit.Distance, seatHit.Point) { Seat = seat.Seat });

        var bedHit = player.Furniture.PickBedAt(pixel);
        if (bedHit is { } bed && AcceptPoint(ray, actorRoot, bed.T, minT, maxDistance) is { } bedPt)
            Offer(new PickedTarget(ModInteractionKind.Bed, bedPt.T, bedPt.Distance, bedPt.Point) { Bed = bed.Bed });

        var cageHit = player.Furniture.PickCageAt(pixel);
        if (cageHit is { } cage && AcceptPoint(ray, actorRoot, cage.T, minT, maxDistance) is { } cagePt)
            Offer(new PickedTarget(ModInteractionKind.Cage, cagePt.T, cagePt.Distance, cagePt.Point) { Cage = cage.Cage });

        if (player.Furniture.PickDummyAt(pixel) is { } dummy && AcceptPoint(ray, actorRoot, dummy.T, minT, maxDistance) is { } dummyPt)
            Offer(new PickedTarget(ModInteractionKind.Dummy, dummyPt.T, dummyPt.Distance, dummyPt.Point) { Dummy = dummy.Dummy });

        if (player.Furniture.PickRockAt(pixel) is { } rock && AcceptPoint(ray, actorRoot, rock.T, minT, maxDistance) is { } rockPt)
            Offer(new PickedTarget(ModInteractionKind.Rock, rockPt.T, rockPt.Distance, rockPt.Point) { Rock = rock.Rock });

        if (player.Furniture.PickTownTurretAt(pixel) is { } turret && AcceptPoint(ray, actorRoot, turret.T, minT, maxDistance) is { } turretPt)
            Offer(new PickedTarget(ModInteractionKind.Turret, turretPt.T, turretPt.Distance, turretPt.Point) { TownTurret = (turret.Key, turret.Record) });

        if (player.ModPicks.PickAt(pixel) is { } modObj && AcceptPoint(ray, actorRoot, modObj.Object.T, minT, maxDistance) is { } modPt)
            Offer(new PickedTarget(ModInteractionKind.ModObject, modPt.T, modPt.Distance, modPt.Point) { ModObject = modObj });

        if (player.Build.PickSiteAt(pixel) is { } site && SiteInteractable(site.Site)
            && AcceptPoint(ray, actorRoot, site.T, minT, maxDistance) is { } sitePt)
            Offer(new PickedTarget(SiteKind(site.Site), sitePt.T, sitePt.Distance, sitePt.Point) { Site = site.Site });

        return ResolveEnclosedItem(best, itemHit, containerHit, bedHit, cageHit, actorRoot, ray, minT, maxDistance);
    }

    /// <summary>
    /// Picks the nearest character excluding <paramref name="actorId"/> and behind-camera targets.
    /// </summary>
    PickedTarget? AcceptCharacterPick(CharacterId actorId, Vector3 actorRoot, Vector2 pixel,
        (Vector3 Origin, Vector3 Direction) ray, float minT, float maxDistance)
    {
        var hit = player.Picking.PickWhereAt(pixel, c => c.Id != actorId && Vector3.Dot(player.Where(c) - ray.Origin, ray.Direction) >= minT - 4f);
        if (hit is not { } cHit) return null;

        var pos = player.Where(FindCharacter(player.Session.CurrentSnapshot, cHit.Id)!);
        float distance = Vector3.Distance(actorRoot, pos);
        if (distance > maxDistance) return null;

        return new PickedTarget(ModInteractionKind.Character, cHit.T, distance, pos) { CharacterId = cHit.Id };
    }

    /// <summary>
    /// Validates a ground item pick against ray minimum depth and actor distance.
    /// </summary>
    PickedTarget? AcceptGroundItem(WorldSnapshot snapshot, Vector3 actorRoot, (Vector3 Origin, Vector3 Direction) ray,
        float minT, float maxDistance, (int Id, float T) item)
    {
        if (item.T != 0 && item.T < minT) return null;

        var pos = player.Picking.ItemAt(item.Id);
        if (pos is null) return null;

        float dist = Vector3.Distance(actorRoot, pos.Value);
        if (dist > maxDistance) return null;

        return new PickedTarget(ModInteractionKind.GroundItem, item.T, dist, pos.Value) { ItemId = item.Id };
    }

    /// <summary>
    /// Checks ray depth and distance from the actor to the surface hit point.
    /// </summary>
    static (float T, float Distance, Vector3 Point)? AcceptPoint((Vector3 Origin, Vector3 Direction) ray, Vector3 actorRoot,
        float t, float minT, float maxDistance)
    {
        if (t < minT) return null;

        var pt = ray.Origin + ray.Direction * t;
        float dist = Vector3.Distance(actorRoot, pt);
        return dist <= maxDistance ? (t, dist, pt) : null;
    }

    /// <summary>
    /// Applies the original enclose rule: an item lying inside a picked container, bed, or cage wins the pick.
    /// </summary>
    PickedTarget ResolveEnclosedItem(PickedTarget best, (int Id, float T)? itemHit, (ContainerSpot Container, float T)? containerHit,
        (BedSpot Bed, float T)? bedHit, (CageSpot Cage, float T)? cageHit, Vector3 actorRoot, (Vector3 Origin, Vector3 Direction) ray,
        float minT, float maxDistance)
    {
        if (itemHit is not { } item || player.Picking.ItemAt(item.Id) is not { } at) return best;

        bool enclosed = best.Kind switch
        {
            ModInteractionKind.Container when containerHit is { } c =>
                player.Picking.Holds(c.Container.Record, c.Container.Position, c.Container.Yaw, at),
            ModInteractionKind.Bed when bedHit is { } b =>
                player.Picking.Holds(b.Bed.Record, b.Bed.Position, b.Bed.Yaw, at),
            ModInteractionKind.Cage when cageHit is { } g =>
                player.Picking.Holds(g.Cage.Record, g.Cage.Position, g.Cage.Yaw, at),
            _ => false,
        };
        if (!enclosed) return best;

        var accepted = AcceptGroundItem(player.Session.CurrentSnapshot, actorRoot, ray, minT, maxDistance, item);
        return accepted ?? best;
    }

    /// <summary>
    /// Whether a player site should participate in quick crosshair interaction or hold menu.
    /// </summary>
    bool SiteInteractable(Simulation.Construction.BuildingSnapshot site) =>
        player.Build.SiteIsObject(site) || site.NeedsWork || site.Destroyed;

    /// <summary>
    /// Maps a player site to its semantic <see cref="ModInteractionKind"/>.
    /// </summary>
    ModInteractionKind SiteKind(Simulation.Construction.BuildingSnapshot site)
    {
        if (site.NeedsWork || site.Destroyed) return ModInteractionKind.Building;

        var machine = player.Production.Machine(site.Id);
        if (machine?.Function == Data.World.ObjectRanges.TurretFunction) return ModInteractionKind.Turret;
        if (machine?.Function == Data.Gameplay.Construction.MachineData.TrainingFunction) return ModInteractionKind.Dummy;
        if (machine?.Function is Data.World.TownBuildings.ChairFunction or Data.World.TownBuildings.ThroneFunction)
            return ModInteractionKind.Seat;

        return ModInteractionKind.Machine;
    }

    /// <summary>
    /// Handles whole-building fallback for hold-only doors, dismantle, purchase, and mod jobs.
    /// </summary>
    ModInteractionPrompt? FallbackBuildingPrompt(WorldSnapshot snapshot, CharacterId actor, Vector3 actorRoot, Vector2 pixel,
        (Vector3 Origin, Vector3 Direction) ray, float minT, float maxDistance)
    {
        SyncPointed(CharacterId.None);
        float cap = MathF.Min(maxDistance, 45f);
        var hit = player.BuildingSelection.PickBuildingAt(pixel);
        if (hit is not { } b || AcceptPoint(ray, actorRoot, b.T, minT, cap) is not { } pt)
        {
            SyncInspectedBuilding(null);
            _lastPointerName = "arrow";
            _lastBuildingHit = null;
            return null;
        }

        _lastBuildingHit = b;
        _lastPointerName = "arrow";
        var site = FindBuilding(snapshot, b.Building.Instance);
        if (site is not null)
        {
            SyncInspectedBuilding(null);
            var raw = player.Build.SiteVerbs(site);
            raw.AddRange(player.Build.OfferedJobs(site));
            var verbs = WrapVerbs(raw, isOwn: OwnsProperty(site.Owner), isCharacterLootCrime: false);
            return verbs.Count == 0 ? null : new(ModInteractionKind.Building, player.Build.ShownSiteName(site), pt.Point, pt.Distance, -1, verbs);
        }

        return TownHousePrompt(snapshot, actor, b.Building, pt.Point, pt.Distance);
    }

    /// <summary>
    /// Offers house purchase or owned town-house door group toggles when aiming inside or at a town building.
    /// </summary>
    ModInteractionPrompt? TownHousePrompt(WorldSnapshot snapshot, CharacterId actor, BuildingSelection.SelectedBuilding building,
        Vector3 point, float distance)
    {
        if (building.SiteId is not null)
        {
            SyncInspectedBuilding(null);
            return null;
        }

        SyncInspectedBuilding(building.Instance);
        if (snapshot.InspectedBuilding is not { } detail || detail.Instance != building.Instance) return null;

        var verbs = new List<ModInteractionVerb>();
        if (detail.SalePrice is { } price)
        {
            string caption = Loc.Tr("For sale:") + " " + Loc.Tr("c.{1,num}", price);
            verbs.Add(new("For sale:", caption, null, true, false,
                () =>
                {
                    string instance = detail.Instance;
                    player.InterfaceSounds.Sound("General_Click");
                    player.Confirm(building.Name, Loc.Tr("Do you want to buy this building for c.{1,num}?", price),
                        () => player.Say(new BuyBuilding(instance, price) { Tick = player.Session.CommandTick }), yes: "Yes", cancel: "No");
                }));
        }

        if (detail.Owned && detail.Doors.Count > 0) AddTownHouseDoorVerbs(verbs, detail);
        return verbs.Count == 0 ? null : new(ModInteractionKind.Building, building.Name, point, distance, -1, verbs);
    }

    /// <summary>
    /// Adds whole-house open/close and lock/unlock verbs for an owned town building.
    /// </summary>
    void AddTownHouseDoorVerbs(List<ModInteractionVerb> verbs, BuildingDetail detail)
    {
        bool open = false;
        bool allLocked = true;
        foreach (var d in detail.Doors)
        {
            open |= d.Open;
            allLocked &= d.WantsLock;
        }

        string openRaw = open ? "Close Doors" : "Open Doors";
        string lockRaw = allLocked ? "Unlock Doors" : "Lock Doors";
        string instance = detail.Instance;
        verbs.Add(new(openRaw, Loc.Tr(openRaw), null, true, false,
            () => player.Say(new ToggleDoorsOrder(instance) { Tick = player.Session.CommandTick })));
        verbs.Add(new(lockRaw, Loc.Tr(lockRaw), null, true, false,
            () => player.Say(new ToggleDoorLocksOrder(instance) { Tick = player.Session.CommandTick })));
    }

    /// <summary>
    /// Constructs the prompt for the chosen object or character target.
    /// </summary>
    ModInteractionPrompt? BuildTargetPrompt(WorldSnapshot snapshot, CharacterSnapshot actorSnap, Vector3 actorRoot,
        Vector2 pixel, PickedTarget pick)
    {
        return pick.Kind switch
        {
            ModInteractionKind.Character => BuildCharacterPrompt(snapshot, actorSnap, pixel, pick),
            ModInteractionKind.GroundItem => BuildGroundItemPrompt(snapshot, pick),
            ModInteractionKind.Container => BuildContainerPrompt(pick.Container!, pick),
            ModInteractionKind.Door => BuildDoorPrompt(snapshot, pick.Door!.Value, pick),
            ModInteractionKind.Bed => BuildBedPrompt(pick.Bed!, pick),
            ModInteractionKind.Cage => BuildCagePrompt(snapshot, pick.Cage!, pick),
            ModInteractionKind.Seat => BuildSeatPrompt(pick.Seat!, pick),
            ModInteractionKind.Dummy => BuildDummyPrompt(pick.Dummy!, pick),
            ModInteractionKind.Rock => BuildRockPrompt(pick.Rock!.Value, pick),
            ModInteractionKind.Turret => BuildTurretPrompt(pick),
            ModInteractionKind.Machine => BuildMachinePrompt(pick),
            ModInteractionKind.Building => BuildSitePrompt(pick.Site!, pick),
            ModInteractionKind.ModObject => BuildModObjectPrompt(pick.ModObject!.Value, pick),
            _ => null,
        };
    }

    /// <summary>
    /// Resolves character verbs, suppressed combat clutter on hostiles, and primary quick-tap verb selection.
    /// </summary>
    ModInteractionPrompt? BuildCharacterPrompt(WorldSnapshot snapshot, CharacterSnapshot actorSnap, Vector2 pixel, PickedTarget pick)
    {
        var target = FindCharacter(snapshot, pick.CharacterId);
        if (target is null)
        {
            ClearPointedVisuals();
            return null;
        }

        SyncPointed(target.Id);
        var menu = player.ContextMenuWindow.CharacterMenu(target, pixel);
        if (menu is null)
        {
            _lastPointerName = "arrow";
            return null;
        }

        var combined = new List<(string Caption, Action Give)>(menu.Verbs.Count + (menu.Beside?.Verbs.Count ?? 0));
        combined.AddRange(menu.Verbs);
        if (menu.Beside is { } beside) combined.AddRange(beside.Verbs);

        bool lootCrime = !target.IsPlayer && !target.NoLootGuilt;
        var verbs = WrapVerbs(combined, isOwn: target.IsPlayer, isCharacterLootCrime: lootCrime);
        if (verbs.Count == 0 || SuppressedHostileMenu(target, verbs))
        {
            _lastPointerName = target.HostileToPlayer ? "attk" : "arrow";
            return null;
        }

        int primary = ChooseCharacterPrimary(actorSnap, target, verbs);
        _lastPointerName = PointerForCharacterVerb(primary >= 0 ? verbs[primary].RawCaption : "");
        return new(ModInteractionKind.Character, menu.Title, pick.HitPoint, pick.Distance, primary, verbs)
        {
            Character = target.Id,
        };
    }

    /// <summary>
    /// Hides the prompt when facing a conscious hostile and only combat attack commands exist.
    /// </summary>
    static bool SuppressedHostileMenu(CharacterSnapshot target, List<ModInteractionVerb> verbs)
    {
        if (!target.HostileToPlayer || target.Down || target.Prison is not null) return false;

        foreach (var v in verbs)
        {
            if (v.RawCaption is not ("Attack All" or "Attack Target" or "Shoot At")) return false;
        }

        return true;
    }

    /// <summary>
    /// Chooses the single quick-tap verb for a character, or <c>-1</c> when only hold-menu actions make sense.
    /// </summary>
    int ChooseCharacterPrimary(CharacterSnapshot actorSnap, CharacterSnapshot target, List<ModInteractionVerb> verbs)
    {
        if (player.CtrlHeld)
        {
            int ctrlPick = FindVerb(verbs, actorSnap.Carrying == target.Id ? "Put Down" : "Pick Up", "Kidnap");
            if (ctrlPick >= 0) return ctrlPick;
        }

        if ((actorSnap.Orders & CharacterOrders.Sneak) != 0)
        {
            int ko = FindAvailableVerb(verbs, "Stealth KO");
            if (ko >= 0) return ko;
        }

        int carried = actorSnap.Carrying == target.Id ? FindAvailableVerb(verbs, "Put Down") : -1;
        if (carried >= 0) return carried;

        int social = FindAvailableVerb(verbs, "Talk To", "Trade");
        if (social >= 0) return social;

        int aid = FindAvailableVerb(verbs, "First Aid", "Repairs");
        if (aid >= 0) return aid;

        if (CanQuickLoot(target))
        {
            int loot = FindAvailableVerb(verbs, "Loot");
            if (loot >= 0) return loot;
        }

        if (target.Down || target.Asleep)
        {
            int lift = FindAvailableVerb(verbs, "Pick Up", "Kidnap");
            if (lift >= 0) return lift;
        }

        return FindAvailableVerb(verbs, "Set Free", "Escape", "Pick Lock");
    }

    /// <summary>
    /// Whether a character prompt may offer Loot on quick tap without forcing hold-menu.
    /// </summary>
    static bool CanQuickLoot(CharacterSnapshot target)
    {
        if (target.Down || target.Asleep || target.IsPlayer) return true;
        return target.Prison is not null;
    }

    /// <summary>
    /// Builds verbs for a loose ground item or dropped backpack, forcing <c>Alt = true</c> so <c>[E]</c> works without holding Alt.
    /// </summary>
    ModInteractionPrompt? BuildGroundItemPrompt(WorldSnapshot snapshot, PickedTarget pick)
    {
        SyncPointed(CharacterId.None);
        var g = FindGroundItem(snapshot, pick.ItemId);
        if (g.Id != pick.ItemId) return null;

        int id = g.Id;
        bool stealing = player.GroundItemPicks.Stealing(g);
        var target = new UiMenuTarget(UiMenuTargetKind.GroundItem, g.Name, g.Position) { GroundItem = g, Record = g.Record };
        void TakeItem() => player.Say(new Simulation.Items.PickUpItemOrder([], id) { Tick = player.Session.CommandTick, Alt = true });

        var raw = new List<(string Caption, Action Give)>();
        if (g.HasInventory) raw.AddRange(player.GroundItemPicks.MenuRows(g, target, TakeItem));
        else
        {
            raw.Add((stealing ? "Steal" : "Pick Up", TakeItem));
            raw.AddRange(player.ModTargetVerbs(target));
        }

        var verbs = WrapVerbs(raw, isOwn: !stealing, isCharacterLootCrime: false);
        _lastPointerName = stealing ? "steal" : "pick_item";
        return new(ModInteractionKind.GroundItem, player.GroundItemPicks.LabelName(g), pick.HitPoint, pick.Distance, verbs.Count > 0 ? 0 : -1, verbs);
    }

    /// <summary>
    /// Builds verbs for a storage chest, shop counter, or locked container with automatic Alt lockpick bypass.
    /// </summary>
    ModInteractionPrompt BuildContainerPrompt(ContainerSpot container, PickedTarget pick)
    {
        SyncPointed(CharacterId.None);
        bool own = OwnsProperty(container.Owner);
        var verbs = WrapVerbs(player.ContextMenuWindow.ContainerVerbs(container), isOwn: own, isCharacterLootCrime: false);
        _lastPointerName = player.Furniture.ContainerPointer(container);
        string title = player.Build.Services?.ShownName(container.Record) ?? container.Record;
        int primary = FindAvailableVerb(verbs, "Inventory", "Loot", "Pick Lock");
        return new(ModInteractionKind.Container, title, pick.HitPoint, pick.Distance, primary, verbs);
    }

    /// <summary>
    /// Builds verbs for a door or gate with automatic Alt lockpick bypass on foreign locks.
    /// </summary>
    ModInteractionPrompt BuildDoorPrompt(WorldSnapshot snapshot, (DoorPick Door, bool Locked) pickDoor, PickedTarget pick)
    {
        SyncPointed(CharacterId.None);
        bool own = OwnsProperty(pickDoor.Door.Owner);
        var verbs = WrapVerbs(player.ContextMenuWindow.DoorVerbs(pickDoor), isOwn: own, isCharacterLootCrime: false);
        _lastPointerName = player.Furniture.DoorPointer(pickDoor);
        int primary = FindAvailableVerb(verbs, "Open", "Close", "Unlock", "Pick Lock", "Repair");
        return new(ModInteractionKind.Door, Loc.Tr("Door"), pick.HitPoint, pick.Distance, primary, verbs);
    }

    /// <summary>
    /// Builds verbs for a bed or camp bed.
    /// </summary>
    ModInteractionPrompt BuildBedPrompt(BedSpot bed, PickedTarget pick)
    {
        SyncPointed(CharacterId.None);
        var raw = player.Furniture.BedVerbs(bed);
        var verbs = WrapVerbs(raw, isOwn: true, isCharacterLootCrime: false);
        _lastPointerName = "use";
        string name = player.Build.Services?.ShownName(bed.Record) ?? bed.Record;
        int primary = FindAvailableVerb(verbs, "Put in Bed", "Sleep");
        return new(ModInteractionKind.Bed, name, pick.HitPoint, pick.Distance, primary, verbs);
    }

    /// <summary>
    /// Builds verbs for an empty or occupied cage or prisoner pole, including caged occupant rows when applicable.
    /// </summary>
    ModInteractionPrompt BuildCagePrompt(WorldSnapshot snapshot, CageSpot cage, PickedTarget pick)
    {
        bool own = OwnsProperty(cage.Owner);
        if (TryOccupiedCagePrompt(snapshot, cage, pick, own) is { } occupiedPrompt)
            return occupiedPrompt;

        SyncPointed(CharacterId.None);
        var raw = player.Furniture.CageVerbs(cage);
        var verbs = WrapVerbs(raw, isOwn: own, isCharacterLootCrime: false);
        _lastPointerName = player.Furniture.CagePointer(cage, occupantFirst: false);
        int primary = FindAvailableVerb(verbs, "Put in", "Set Free", "Get in", "Pick Lock", "Unlock");
        return new(ModInteractionKind.Cage, Loc.Tr("Cage"), pick.HitPoint, pick.Distance, primary, verbs);
    }

    /// <summary>
    /// Resolves occupant-prioritized prompts when aiming at an occupied cage allowing occupant selection.
    /// </summary>
    ModInteractionPrompt? TryOccupiedCagePrompt(WorldSnapshot snapshot, CageSpot cage, PickedTarget pick, bool own)
    {
        if (cage.Occupant.IsNone || !cage.OccupantSelection) return null;
        if (FindCharacter(snapshot, cage.Occupant) is not { } occupant) return null;

        SyncPointed(occupant.Id);
        var combined = player.ContextMenuWindow.CharacterMenu(occupant, new Vector2(player.Width, player.Height) * 0.5f);
        if (combined is null) return null;

        var rawList = new List<(string Caption, Action Give)>(combined.Verbs);
        if (combined.Beside is { } beside) rawList.AddRange(beside.Verbs);
        bool lootCrime = !occupant.IsPlayer && !occupant.NoLootGuilt;
        var occVerbs = WrapVerbs(rawList, isOwn: own || occupant.IsPlayer, isCharacterLootCrime: lootCrime);
        int occPrimary = FindAvailableVerb(occVerbs, "Set Free", "Escape", "Pick Lock", "Unlock", "Loot", "Pick Up", "Kidnap");
        _lastPointerName = player.Furniture.CagePointer(cage, occupantFirst: true);
        return new(ModInteractionKind.Cage, combined.Title, pick.HitPoint, pick.Distance, occPrimary, occVerbs) { Character = occupant.Id };
    }

    /// <summary>
    /// Builds verbs for a chair, bench, or throne.
    /// </summary>
    ModInteractionPrompt BuildSeatPrompt(SeatSpot seat, PickedTarget pick)
    {
        SyncPointed(CharacterId.None);
        var verbs = WrapVerbs([("Use", () => player.Furniture.SitOn(seat, clicked: true))], isOwn: true, isCharacterLootCrime: false);
        _lastPointerName = "use";
        string name = player.Build.Services?.ShownName(seat.Record) ?? seat.Record;
        return new(ModInteractionKind.Seat, name, pick.HitPoint, pick.Distance, 0, verbs);
    }

    /// <summary>
    /// Builds verbs for a training dummy.
    /// </summary>
    ModInteractionPrompt BuildDummyPrompt(TrainingSpot dummy, PickedTarget pick)
    {
        SyncPointed(CharacterId.None);
        var verbs = WrapVerbs([("Training", () => player.Furniture.Train(dummy, clicked: true))], isOwn: true, isCharacterLootCrime: false);
        _lastPointerName = "use";
        string name = player.Build.Services?.ShownName(dummy.Record) ?? dummy.Record;
        return new(ModInteractionKind.Dummy, name, pick.HitPoint, pick.Distance, 0, verbs);
    }

    /// <summary>
    /// Builds Mine, Add to jobs, and Loot verbs for a resource rock node.
    /// </summary>
    ModInteractionPrompt BuildRockPrompt(ResourceNode rock, PickedTarget pick)
    {
        SyncPointed(CharacterId.None);
        var raw = player.Furniture.RockVerbs(player.SelectedIds(), rock);
        var verbs = WrapVerbs(raw, isOwn: true, isCharacterLootCrime: false);
        _lastPointerName = "mine";
        string name = player.Build.Services?.ShownName(rock.Record) ?? rock.Record;
        int primary = player.SlowModifier ? FindAvailableVerb(verbs, "Add to jobs", "Mine") : FindAvailableVerb(verbs, "Mine");
        return new(ModInteractionKind.Rock, name, pick.HitPoint, pick.Distance, primary, verbs);
    }

    /// <summary>
    /// Builds verbs for a town turret or player-built turret site.
    /// </summary>
    ModInteractionPrompt BuildTurretPrompt(PickedTarget pick)
    {
        SyncPointed(CharacterId.None);
        _lastPointerName = "use";
        if (pick.Site is { } site) return BuildSitePrompt(site, pick);

        var (key, record) = pick.TownTurret!.Value;
        var verbs = WrapVerbs([("Man Turret", () => player.Furniture.ManTurret(key, clicked: true))], isOwn: true, isCharacterLootCrime: false);
        string title = player.Build.Services?.ShownName(record) ?? record;
        return new(ModInteractionKind.Turret, title, pick.HitPoint, pick.Distance, 0, verbs);
    }

    /// <summary>
    /// Builds verbs for a town machine, workbench, furnace, generator, or player production site.
    /// </summary>
    ModInteractionPrompt BuildMachinePrompt(PickedTarget pick)
    {
        SyncPointed(CharacterId.None);
        if (pick.Site is { } site) return BuildSitePrompt(site, pick);

        var hit = pick.TownMachine!.Value;
        string machineSite = TownMachineUse.SiteOf(hit.Building);
        var rawVerbs = hit.Info.CorpseDisposal
            ? new List<(string Caption, Action Give)> { ("Corpse Disposal", () => player.Production.DisposeCorpse(player.SelectedIds(), hit.Building.Placement.Key)) }
            : player.TownMachines.Verbs(machineSite, hit);
        var verbs = WrapVerbs(rawVerbs, isOwn: true, isCharacterLootCrime: false);
        _lastPointerName = hit.Info.CorpseDisposal ? "use"
            : player.Production.Machine(machineSite)?.Function is Data.Gameplay.Construction.MachineData.MineFunction
                or Data.Gameplay.Construction.MachineData.NaturalMineFunction ? "mine" : "use";
        int primary = hit.Info.CorpseDisposal ? FindAvailableVerb(verbs, "Corpse Disposal")
            : player.TownMachines.Automatic(machineSite) ? FindAvailableVerb(verbs, "Loot") : FindAvailableVerb(verbs, "Use", "Loot");
        return new(ModInteractionKind.Machine, hit.Info.Name, pick.HitPoint, pick.Distance, primary, verbs);
    }

    /// <summary>
    /// Builds verbs and mod job offers for a player building or construction site.
    /// </summary>
    ModInteractionPrompt BuildSitePrompt(Simulation.Construction.BuildingSnapshot site, PickedTarget pick)
    {
        SyncPointed(CharacterId.None);
        var raw = player.Build.SiteVerbs(site);
        raw.AddRange(player.Build.OfferedJobs(site));
        bool own = OwnsProperty(site.Owner);
        var verbs = WrapVerbs(raw, isOwn: own, isCharacterLootCrime: false);
        _lastPointerName = site.NeedsWork ? "build" : "use";
        int primary = FindAvailableVerb(verbs, "Build", "Repair", "Use", "Auto-Haul", "Training", "Man Turret", "Corpse Disposal", "Inventory");
        return new(pick.Kind, player.Build.ShownSiteName(site), pick.HitPoint, pick.Distance, primary, verbs);
    }

    /// <summary>
    /// Builds verbs for a code mod's world object.
    /// </summary>
    ModInteractionPrompt BuildModObjectPrompt((string Owner, UiWorldObject Obj) hit, PickedTarget pick)
    {
        SyncPointed(CharacterId.None);
        var target = new UiMenuTarget(UiMenuTargetKind.ModObject, hit.Obj.Name, hit.Obj.Position) { Id = hit.Obj.Id, Record = hit.Owner };
        var raw = new List<(string Caption, Action Give)>();
        if (hit.Obj.Quick is { } quick) raw.Add((hit.Obj.Name, quick));
        raw.AddRange(player.ModTargetVerbs(target));
        var verbs = WrapVerbs(raw, isOwn: true, isCharacterLootCrime: false);
        _lastPointerName = "use";
        return new(ModInteractionKind.ModObject, hit.Obj.Name, pick.HitPoint, pick.Distance, verbs.Count > 0 ? 0 : -1, verbs);
    }

    /// <summary>
    /// Converts raw menu pairs into structured prompt verbs with localization, availability, and crime flags.
    /// </summary>
    static List<ModInteractionVerb> WrapVerbs(IReadOnlyList<(string Caption, Action Give)> raw, bool isOwn, bool isCharacterLootCrime)
    {
        var verbs = new List<ModInteractionVerb>(raw.Count);
        for (int i = 0; i < raw.Count; i++)
        {
            var (baseCaption, chance) = ContextMenuWindow.SplitChance(raw[i].Caption);
            bool available = !ContextMenuWindow.IsUnavailable(raw[i].Give);
            bool isCrime = VerbIsCrime(baseCaption, isOwn, isCharacterLootCrime);
            verbs.Add(new(baseCaption, Loc.Tr(baseCaption), chance, available, isCrime, raw[i].Give));
        }

        return verbs;
    }

    /// <summary>
    /// Classifies whether an action triggers theft, kidnapping, trespassing lock break, or unprovoked assault warnings.
    /// </summary>
    static bool VerbIsCrime(string rawCaption, bool isOwn, bool isCharacterLootCrime) => rawCaption switch
    {
        "Steal" or "Kidnap" or "Attack Unprovoked" or "Unlock Shackles" => true,
        "Loot" => !isOwn || isCharacterLootCrime,
        "Pick Lock" or "Use Tools" or "Use Strength" or "Smash" => !isOwn,
        _ => false,
    };

    /// <summary>
    /// Finds the first matching verb index ignoring availability.
    /// </summary>
    static int FindVerb(List<ModInteractionVerb> verbs, params ReadOnlySpan<string> captions)
    {
        for (int c = 0; c < captions.Length; c++)
        {
            for (int i = 0; i < verbs.Count; i++)
                if (verbs[i].RawCaption == captions[c]) return i;
        }

        return -1;
    }

    /// <summary>
    /// Finds the first available matching verb index in priority order.
    /// </summary>
    static int FindAvailableVerb(List<ModInteractionVerb> verbs, params ReadOnlySpan<string> captions)
    {
        for (int c = 0; c < captions.Length; c++)
        {
            for (int i = 0; i < verbs.Count; i++)
                if (verbs[i].Available && verbs[i].RawCaption == captions[c]) return i;
        }

        return -1;
    }

    /// <summary>
    /// Maps a character verb to Kenshi's native outline/pointer style name.
    /// </summary>
    static string PointerForCharacterVerb(string caption) => caption switch
    {
        "Stealth KO" => "knockout",
        "First Aid" or "Repairs" => "med",
        "Talk To" or "Trade" => "talk",
        "Pick Up" or "Kidnap" or "Put Down" => "lift",
        "Loot" or "Pick Lock" or "Unlock Shackles" => "search",
        _ => "arrow",
    };

    /// <summary>
    /// Clears crosshair hover visuals when no ray can be cast.
    /// </summary>
    void ClearPointedVisuals()
    {
        SyncPointed(CharacterId.None);
        SyncInspectedBuilding(null);
        _lastPointerName = "arrow";
        _lastBuildingHit = null;
    }

    /// <summary>
    /// Updates <see cref="Host.ClientSession.Pointed"/> only when the pointed character changes.
    /// </summary>
    void SyncPointed(CharacterId target)
    {
        if (_lastPointed == target) return;

        _lastPointed = target;
        SetPointed(target);
    }

    /// <summary>
    /// Publishes an inspected building id for sale/door metadata when no building is manually selected in HUD.
    /// </summary>
    void SyncInspectedBuilding(string? instance)
    {
        if (player.BuildingSelection.Selected is not null || _inspectedBuilding == instance) return;

        _inspectedBuilding = instance;
        player.Say(new InspectBuildingCommand(instance) { Tick = player.Session.CommandTick });
    }

    /// <summary>
    /// Resolves a character snapshot by id without allocating delegates.
    /// </summary>
    static CharacterSnapshot? FindCharacter(WorldSnapshot snapshot, CharacterId id)
    {
        for (int i = 0; i < snapshot.Characters.Count; i++)
            if (snapshot.Characters[i].Id == id) return snapshot.Characters[i];

        return null;
    }

    /// <summary>
    /// Resolves a ground item snapshot by id without allocating delegates.
    /// </summary>
    static Simulation.Items.GroundItemSnapshot FindGroundItem(WorldSnapshot snapshot, int id)
    {
        for (int i = 0; i < snapshot.GroundItems.Count; i++)
            if (snapshot.GroundItems[i].Id == id) return snapshot.GroundItems[i];

        return default;
    }

    /// <summary>
    /// Resolves a player building snapshot by placement/site id.
    /// </summary>
    static Simulation.Construction.BuildingSnapshot? FindBuilding(WorldSnapshot snapshot, string id)
    {
        for (int i = 0; i < snapshot.Buildings.Count; i++)
            if (snapshot.Buildings[i].Id == id) return snapshot.Buildings[i];

        return null;
    }
}
