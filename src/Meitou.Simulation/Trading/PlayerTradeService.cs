using System.Numerics;
using Meitou.Simulation.Bodies;
using Meitou.Simulation.Carrying;
using Meitou.Simulation.Items;
using Meitou.Simulation.Player;

namespace Meitou.Simulation.Trading;

/// <summary>Serialized authoritative barter. Offers never remove or reserve live items; all refusal occurs before commit.</summary>
public sealed class PlayerTradeService(Func<PlayerId, bool> isActive)
{
    sealed class Side(CharacterId actor, CharacterControl grant)
    {
        public PlayerId Player => Grant.Player;
        public readonly CharacterId Actor = actor;
        public readonly CharacterControl Grant = grant;
        public int Faction = -1;
        public ulong Membership, InventoryRevision;
        public long Money;
        public bool Accepted, Confirmed;
        public Inventory? Inventory;
        public List<Offered> Items = [];
    }
    sealed record Offered(ItemInstance Item, Inventory Holder, InventoryItemToken Token, int Count);
    sealed class Session(ulong id, Side first, Side second)
    {
        public readonly ulong Id = id;
        public readonly Side First = first;
        public Side Second = second;
        public ulong Revision = 1;
    }
    /// <summary>
    /// One session per player, indexed under each participant.
    /// </summary>
    readonly Dictionary<PlayerId, Session> _sessions = [];
    ulong _serial;
    public const float Range = 30;
    public const int MaximumOfferItems = 128;

    public void Inputs(World world, IReadOnlyList<SimCommand> commands)
    {
        Prune(world);
        foreach (var command in commands)
        {
            if (command.Issuer is not { } player || !isActive(player)) continue;
            if (command is OpenPlayerTrade open) { Open(world, player, open); continue; }
            if (command is not PlayerTradeCommand request || !_sessions.TryGetValue(player, out var session)
                || request.SessionId != session.Id || request.Revision != session.Revision) continue;
            var own = session.First.Player == player ? session.First : session.Second;
            if (command is CancelPlayerTrade) { Remove(session); continue; }
            if (!Valid(world, session)) { Remove(session); continue; }
            if (command is AcceptPlayerTrade accept)
                Accept(world, session, own, accept);
            else if (command is RevisePlayerTrade revise)
                Revise(world, session, own, revise);
            else if (command is ConfirmPlayerTrade && session.First.Accepted && session.Second.Accepted)
            {
                if (!InventoryValid(world, session.First) || !InventoryValid(world, session.Second))
                { InvalidateOffers(world, session); continue; }
                own.Confirmed = true;
                if (session.First.Confirmed && session.Second.Confirmed)
                {
                    if (Commit(world, session)) Remove(session);
                    else { Change(session); world.Post(player, "Trade could not complete: check funds and inventory space."); }
                }
            }
        }
    }

    /// <summary>
    /// Accepts an invitation with the invited character or another eligible character of the same player.
    /// </summary>
    void Accept(World world, Session session, Side own, AcceptPlayerTrade command)
    {
        if (own.Accepted || !world.MayOrder(command, command.Actor)
            || !MembershipMatches(world, own.Player, command.PaymentFaction, command.FactionGrantRevision)
            || world.Players.ControlFor(own.Player, command.Actor) is not { } grant) return;

        var recipient = new Side(command.Actor, grant);
        if (!Bind(world, recipient, command.PaymentFaction)
            || !ValidRole(world, recipient, out int slot)
            || !InRange(world.Characters.Next[session.First.Actor.Slot].Position, world.Characters.Next[slot].Position)) return;

        session.Second = recipient;
        Change(session);
    }

    /// <summary>
    /// Checks all offered stacks before replacing one side's terms.
    /// </summary>
    static void Revise(World world, Session session, Side own, RevisePlayerTrade command)
    {
        if (!own.Accepted || command.Money < 0 || command.Items is null || command.Items.Count > MaximumOfferItems
            || own.Inventory is not { } inventory || command.InventoryRevision != own.InventoryRevision
            || world.InventoryRevision(inventory) != command.InventoryRevision) return;

        var offered = new List<Offered>(command.Items.Count);
        var seen = new HashSet<ItemInstance>();
        ItemInstance[] goods = command.Items.Count == 0 ? [] : inventory.All().ToArray();
        foreach (var row in command.Items)
        {
            if (row?.Item is not { ModTagDigest: not null } token || (uint)token.Index >= (uint)goods.Length) return;

            var item = goods[token.Index];
            if (!HeldItems.Matches(item, token) || MovableHolder(inventory, item) is not { } holder || !seen.Add(item)
                || row.Count <= 0 || row.Count > item.Quantity || (item.Contents is not null || item.Lock is not null) && row.Count != item.Quantity) return;

            offered.Add(new(item, holder, token, row.Count));
        }

        own.Items = offered;
        own.Money = command.Money;
        Change(session);
    }

    void Open(World world, PlayerId player, OpenPlayerTrade command)
    {
        if (player == command.Counterparty || command.Counterparty.IsNone || !isActive(command.Counterparty)
            || _sessions.ContainsKey(player) || _sessions.ContainsKey(command.Counterparty)
            || !world.MayOrder(command, command.Actor)
            || !MembershipMatches(world, player, command.PaymentFaction, command.FactionGrantRevision)
            || world.Players.ControlFor(player, command.Actor) is not { } actor
            || world.Players.ControlOf(command.CounterpartyActor) is not { } target || target.Player != command.Counterparty) return;
        var first = new Side(command.Actor, actor);
        if (!Bind(world, first, command.PaymentFaction)) return;
        var second = new Side(command.CounterpartyActor, target);
        var session = new Session(checked(++_serial), first, second);
        if (!Valid(world, session)) return;

        _sessions.Add(player, session);
        _sessions.Add(command.Counterparty, session);
    }

    static bool MembershipMatches(World world, PlayerId player, int faction, ulong revision) =>
        revision != 0 && world.Players.Find(player)?.MembershipRevision(faction) == revision;

    static bool Bind(World world, Side side, int faction)
    {
        if (world.Players.Find(side.Player) is not { } player || !player.HasPermission(faction, FactionPermission.SpendFunds)
            || world.Factions.Find(faction) is null
            || !world.Characters.TryResolveNext(side.Actor, out int slot) || world.Characters.Cold(slot)?.Inventory is not { } inventory) return false;
        side.Faction = faction; side.Membership = player.MembershipRevision(faction);
        side.Inventory = inventory; side.InventoryRevision = world.InventoryRevision(inventory); side.Accepted = true;
        return true;
    }

    bool Valid(World world, Session session)
    {
        if (!ValidRole(world, session.First, out int a) || !ValidRole(world, session.Second, out int b)) return false;

        return InRange(world.Characters.Next[a].Position, world.Characters.Next[b].Position);
    }

    /// <summary>
    /// Checks the current actor and, after acceptance, the inventory and payment authorization frozen for the quote.
    /// </summary>
    bool ValidRole(World world, Side side, out int slot)
    {
        if (!world.Characters.TryResolveNext(side.Actor, out slot) || !isActive(side.Player)
            || world.Players.ControlFor(side.Player, side.Actor) != side.Grant
            || world.Characters.Cold(slot) is not { Inventory: not null, IsImprisoned: false } cold
            || world.Squads.IsIndependent(cold.SquadId) || CharacterFacts.Down(cold)
            || CarrySystem.Asleep(world.Characters, slot)) return false;

        return !side.Accepted || ReferenceEquals(cold.Inventory, side.Inventory)
            && world.Players.Find(side.Player) is { } player && player.HasPermission(side.Faction, FactionPermission.SpendFunds)
            && player.MembershipRevision(side.Faction) == side.Membership;
    }

    /// <summary>
    /// Whether both roles are close enough to exchange goods.
    /// </summary>
    internal static bool InRange(Vector3 first, Vector3 second)
    {
        float distance = Vector3.DistanceSquared(first, second);
        return float.IsFinite(distance) && distance <= Range * Range;
    }

    /// <summary>
    /// The grid of a tradable stack. Worn equipment and death items are outside the barter inventory.
    /// </summary>
    static Inventory? MovableHolder(Inventory root, ItemInstance item)
    {
        if (item.Death || item.LockedOn || item.Quantity <= 0 || item.Width <= 0 || item.Height <= 0) return null;

        var holder = item.Section == "main" ? root : item.Section == "backpack_content" ? root.Backpack?.Contents : null;
        return holder?.Items.Contains(item) == true ? holder : null;
    }
    static bool InventoryValid(World world, Side side) => side.Inventory is { } inventory && world.InventoryRevision(inventory) == side.InventoryRevision
        && side.Items.All(row => HeldItems.Matches(row.Item, row.Token) && ReferenceEquals(MovableHolder(inventory, row.Item), row.Holder)
            && row.Count > 0 && row.Count <= row.Item.Quantity);
    static void Change(Session session)
    {
        session.Revision = checked(session.Revision + 1);
        session.First.Confirmed = session.Second.Confirmed = false;
    }
    static void InvalidateOffers(World world, Session session)
    {
        foreach (var side in new[] { session.First, session.Second })
            if (side.Accepted && !InventoryValid(world, side))
            { side.Items.Clear(); side.Money = 0; side.InventoryRevision = world.InventoryRevision(side.Inventory!); }
        Change(session);
    }
    public void Prune(World world)
    {
        foreach (var (player, session) in _sessions)
        {
            if (player != session.First.Player) continue;
            if (!Valid(world, session)) Remove(session);
            else if (!InventoryValid(world, session.First) || session.Second.Accepted && !InventoryValid(world, session.Second))
                InvalidateOffers(world, session);
        }
    }
    public void Disconnect(PlayerId player)
    {
        if (_sessions.TryGetValue(player, out var session)) Remove(session);
    }
    public void Clear() => _sessions.Clear();

    /// <summary>
    /// Removes both participants' entries for the same quote.
    /// </summary>
    void Remove(Session session)
    {
        _sessions.Remove(session.First.Player);
        _sessions.Remove(session.Second.Player);
    }

    public PlayerTradeView? Publish(World world, PlayerId player)
    {
        if (!_sessions.TryGetValue(player, out var session) || !Valid(world, session)) return null;
        var own = session.First.Player == player ? session.First : session.Second;
        var other = ReferenceEquals(own, session.First) ? session.Second : session.First;
        PlayerTradeSideView View(Side side) => new(side.Player, side.Actor, side.Faction, side.Accepted, side.Confirmed, side.Money, side.InventoryRevision,
            Array.AsReadOnly(side.Items.Select(row => new PlayerTradeGoods(row.Token with { ModTag = row.Item.ModTag, Tags = row.Item.Tags, ModTagDigest = "" }, row.Item.Name, row.Count)).ToArray()));
        var inventory = own.Inventory;
        if (inventory is null && world.Characters.TryResolveNext(own.Actor, out int slot)) inventory = world.Characters.Cold(slot)?.Inventory;
        PlayerTradeGoods[] available = inventory is null ? [] : inventory.All().Select((item, index) => (item, index)).Where(p => MovableHolder(inventory, p.item) is not null)
            .Select(p => new PlayerTradeGoods(
                new(p.index, p.item.Record, p.item.Section, p.item.X, p.item.Y, p.item.Quantity, p.item.Quality) { ModTag = p.item.ModTag, Tags = p.item.Tags },
                p.item.Name, p.item.Quantity)).ToArray();
        var factions = world.Players.Find(player)?.PlayableFactions.Where(p => (p.Value & FactionPermission.SpendFunds) != 0).Select(p => p.Key).ToArray() ?? [];
        return new(session.Id, session.Revision, View(own), View(other), Array.AsReadOnly(available), Array.AsReadOnly(factions));
    }

    sealed record Placement(Inventory Grid, ItemInstance Item, int X, int Y, string Section);
    sealed class Plan
    {
        public readonly List<Placement> Places = [];
        public readonly Dictionary<ItemInstance, int> Quantities = [];
    }
    static bool PlanIncoming(Side receiver, Side sender, Plan plan, bool mainClosed)
    {
        var root = receiver.Inventory!;
        var grids = new List<(Inventory Grid, string Section)>(2);
        if (!mainClosed) grids.Add((root, "main"));
        if (root.Backpack?.Contents is { } bag) grids.Add((bag, "backpack_content"));
        foreach (var outgoing in receiver.Items) plan.Quantities[outgoing.Item] = outgoing.Item.Quantity - outgoing.Count;
        foreach (var offered in sender.Items)
        {
            int remaining = offered.Count;
            foreach (var (grid, section) in grids)
            {
                if (ReferenceEquals(offered.Item.Contents, grid)
                    || InventoryCommands.SlotRefusal(section, offered.Item) is not null) continue;
                int limit = grid.LimitOf(offered.Item);
                if (offered.Item.Contents is null)
                    foreach (var existing in grid.Items.Where(i => i.Section == section && CanStack(i, offered.Item)))
                    {
                        int quantity = plan.Quantities.GetValueOrDefault(existing, existing.Quantity);
                        if (quantity <= 0) continue;
                        int add = Math.Min(remaining, Math.Max(0, limit - quantity));
                        plan.Quantities[existing] = quantity + add; remaining -= add;
                        if (remaining == 0) break;
                    }
                if (offered.Item.Contents is null && remaining > 0)
                    foreach (var placed in plan.Places.Where(p => ReferenceEquals(p.Grid, grid) && CanStack(p.Item, offered.Item)))
                    {
                        int quantity = plan.Quantities.GetValueOrDefault(placed.Item, placed.Item.Quantity);
                        int add = Math.Min(remaining, Math.Max(0, limit - quantity));
                        plan.Quantities[placed.Item] = quantity + add; remaining -= add;
                        if (remaining == 0) break;
                    }
                while (remaining > 0)
                {
                    if (offered.Item.Contents is not null && remaining > limit) break;
                    int x = 0, y = 0;
                    bool found = false;
                    for (int cy = 0; cy <= grid.Height - offered.Item.Height && !found; cy++)
                        for (int cx = 0; cx <= grid.Width - offered.Item.Width && !found; cx++)
                            if (!grid.Items.Any(i => i.Section == section && plan.Quantities.GetValueOrDefault(i, i.Quantity) > 0 && Overlap(cx, cy, offered.Item, i.X, i.Y, i))
                                && !plan.Places.Any(p => ReferenceEquals(p.Grid, grid) && Overlap(cx, cy, offered.Item, p.X, p.Y, p.Item)))
                            { x = cx; y = cy; found = true; }
                    if (!found) break;
                    int count = Math.Min(remaining, limit);
                    if (offered.Item.Lock is not null && count != offered.Item.Quantity) return false;
                    var unit = PlanStack(offered, plan, remaining, count);
                    plan.Places.Add(new(grid, unit, x, y, section)); remaining -= count;
                }
                if (remaining == 0) break;
            }
            if (remaining != 0) return false;
        }
        return true;
    }

    /// <summary>
    /// Keeps the original stack for the last units of a whole offer, preserving its partly consumed unit and saved state.
    /// </summary>
    static ItemInstance PlanStack(Offered offered, Plan plan, int remaining, int count)
    {
        var item = offered.Item;
        if (remaining == count && offered.Count == item.Quantity)
        {
            plan.Quantities[item] = count;
            return item;
        }

        var split = item.WithQuantity(count);
        (split.LimbDamage, split.LimbWear, split.LimbStun) = (item.LimbDamage, item.LimbWear, item.LimbStun);
        split.Saved = item.Saved;
        return split;
    }
    // Preserve manufacturer/model/charge state; partly consumed stacks stay separate rather than losing their partial unit.
    static bool CanStack(ItemInstance a, ItemInstance b) => InventoryCommands.Stackable(a, b)
        && a.Lock is null && b.Lock is null && a.Quality == b.Quality && a.Level == b.Level && a.ColourId == b.ColourId
        && a.Crafter == b.Crafter && a.Uniform == b.Uniform && a.ItemFunction == b.ItemFunction
        && a.Charges == b.Charges && a.MaxCharges == b.MaxCharges && (a.MaxCharges <= 0 || a.Charges == a.MaxCharges)
        && a.LimbDamage == b.LimbDamage && a.LimbWear == b.LimbWear && a.LimbStun == b.LimbStun;
    static bool Overlap(int x, int y, ItemInstance a, int bx, int by, ItemInstance b) => x < (long)bx + b.Width && bx < (long)x + a.Width && y < (long)by + b.Height && by < (long)y + a.Height;
    bool Commit(World world, Session session)
    {
        var a = session.First; var b = session.Second;
        if (!Valid(world, session) || !InventoryValid(world, a) || !InventoryValid(world, b)
            || ReferenceEquals(a.Inventory, b.Inventory) || world.Factions.Find(a.Faction) is not { } accountA || world.Factions.Find(b.Faction) is not { } accountB
            || accountA.Money < a.Money || accountB.Money < b.Money || accountA.Money < 0 || accountB.Money < 0) return false;
        long nextA = accountA.Money, nextB = accountB.Money;
        if (!ReferenceEquals(accountA, accountB))
        {
            long debitA = accountA.Money - a.Money, debitB = accountB.Money - b.Money;
            if (debitA > long.MaxValue - b.Money || debitB > long.MaxValue - a.Money) return false;
            nextA = debitA + b.Money; nextB = debitB + a.Money;
        }
        var planA = new Plan(); var planB = new Plan();
        if (!PlanIncoming(a, b, planA, InventoryCommands.MainClosed(world.Characters.Cold(a.Actor.Slot)))
            || !PlanIncoming(b, a, planB, InventoryCommands.MainClosed(world.Characters.Cold(b.Actor.Slot)))) return false;
        var outgoing = a.Items.Concat(b.Items).ToArray();
        var receipts = outgoing.Where(row => row.Count < row.Item.Quantity && row.Item.Buyback is not null)
            .Select(row => (row.Item, Remaining: row.Item.Buyback!.Skip(row.Count))).ToArray();

        // All allocations and gameplay refusals precede mutations. No external callbacks run during commit.
        foreach (var placement in planA.Places.Concat(planB.Places).GroupBy(p => p.Grid)) placement.Key.Items.EnsureCapacity(placement.Key.Items.Count + placement.Count());
        foreach (var row in outgoing)
            if (row.Count == row.Item.Quantity) row.Holder.Items.Remove(row.Item);
        foreach (var (item, remaining) in receipts) item.Buyback = remaining;
        foreach (var plan in new[] { planA, planB })
        {
            foreach (var (item, count) in plan.Quantities) if (count > 0) item.Quantity = count;
            foreach (var p in plan.Places)
            {
                p.Item.Section = p.Section; p.Item.X = p.X; p.Item.Y = p.Y; p.Item.Buyback = null;
                p.Grid.Items.Add(p.Item);
            }
        }
        accountA.Money = nextA; accountB.Money = nextB;
        world.InventoryRevision(a.Inventory!); world.InventoryRevision(b.Inventory!);
        return true;
    }
}
