using Meitou.Data.Gameplay;
using Meitou.Data.Gameplay.Ai;
using Meitou.Data.Gameplay.Bodies;
using Meitou.Simulation.Aggro;
using Meitou.Simulation.Ai;
using Meitou.Simulation.Bodies;
using Meitou.Simulation.Factions;
using Meitou.Simulation.Items;
using Meitou.Simulation.Movement;
using Meitou.Simulation.Player;
using Meitou.Simulation.Population;

namespace Meitou.Simulation.Trading;

public sealed partial class TradeSystem
{
    /// <summary>
    /// A trade interaction uses a player's faction purse or an autonomous customer's squad purse.
    /// </summary>
    sealed class Interaction(TradeSystem owner, PlayerId playerId, Squad? customerSquad = null)
    {
        PopulationData Data => owner._data;
        CharacterAssembly Assembly => owner._assembly;
        TradeSettings Settings => owner.Settings;
        Crime.CrimeSystem? Crimes => owner.Crimes;
        Market Market(World world) => owner.Market(world);
        CharacterId _customer = CharacterId.None, _trader = CharacterId.None;
        int _customerFaction = -1;
        bool _open, _attributed, _holdsCustomer;
        TradeSession _session = new();
        /// <summary>
        /// Exact whole-backpack reversals within this window.
        /// </summary>
        readonly LoadedBagTrade _loadedBags = new();
        /// <summary>
        /// This interaction's paid held-item deal, reported after its goods land.
        /// </summary>
        HeldDeal? _heldDeal;
        CharacterControl? _authorization;
        ulong _membershipRevision;
        public ulong SessionId { get; private set; }
        public PlayerId Actor => playerId;

        /// <summary>
        /// Merchant behind the customer's window, resolved without searching other shops.
        /// </summary>
        internal Squad? Merchant(World world) => _open && world.Characters.TryResolveNext(_trader, out int slot)
            ? world.Squads.Find(world.Characters.Cold(slot)!.SquadId) : null;
        public TradeView? View { get; private set; }

        public void Input(World world, SimCommand command)
        {
            if (command is TradeCommand scoped && (command.Issuer.HasValue != _attributed ||
                command.Issuer is not null && scoped.SessionId == 0 || scoped.SessionId != 0 && scoped.SessionId != SessionId)) return;
            if (_open && command is TradeCommand and not CloseTrade && Resolve(world, out _, out _, out var prepared))
                owner.PrepareView(world, prepared!);
            switch (command)
            {
                case OpenTrade order:
                    GiveTrade(world, order);
                    break;
                case OpenTradeNow now:
                    OpenNow(world, now.Customer, now.Trader, now);
                    break;
                case CloseTrade:
                    Close(world);
                    break;
                case SelectCommand select when _open:
                    if (SelectsPlayerCharacter(world, select, _customerFaction, _attributed ? playerId : null)) _holdsCustomer = false;
                    break;
                case BuyItem buy when _open:
                    if (command.Issuer is not null && buy.Quantity <= 0) return;
                    if (CustomerTrades(world, buy.Into, buy) && CanSpend(world)) Buy(world, buy);
                    else buy.Report(ItemOutcome.Denied);
                    break;
                case SellItem sell when _open:
                    if (command.Issuer is not null && sell.Quantity <= 0) return;
                    if (CustomerTrades(world, sell.From, sell)) Sell(world, sell);
                    else sell.Report(ItemOutcome.Denied);
                    break;
                case ArrangeStock when _open:
                    if (Resolve(world, out _, out _, out var arranged) && InventoryMatches(world, (TradeCommand)command, arranged!.Window)) InventoryCommands.Arrange(world, arranged.Window, ItemOwner.Stock, InventoryArrangeReason.Button);
                    break;
            }
        }

        public void Advance(World world)
        {
            if (_open)
            {
                FollowSelection(world);
                if (!Resolve(world, out _, out _, out _)) Close(world);
            }

            RefreshView(world);
        }

        /// <summary>Authenticates a player's parties before an order or immediate trade is allowed.</summary>
        bool Accepts(World world, CharacterId customer, CharacterId trader, SimCommand command, out int slot)
        {
            slot = -1;
            if (customer == trader || !world.MayOrder(command, customer) || !world.Characters.TryResolveNext(customer, out int initial)) return false;
            int faction = world.Characters.Cold(initial)!.Faction;
            if (faction < 0 || command.Issuer is not null && (command.FactionGrantRevision == 0 ||
                world.Players.Find(playerId)!.MembershipRevision(faction) != command.FactionGrantRevision)) return false;
            _customer = customer;
            _trader = trader;
            _customerFaction = faction;
            _attributed = command.Issuer.HasValue;
            _authorization = command.Issuer is null ? null : world.Players.ControlFor(playerId, customer);
            _membershipRevision = command.FactionGrantRevision;
            SessionId = owner._nextSession = checked(owner._nextSession + 1);
            if (world.Characters.TryResolveNext(trader, out int stocked)) owner.StockFor(world, stocked);
            return Resolve(world, out slot, out _, out _);
        }

        /// <summary>The attributed trade order uses the ordinary talk queue and opens only on its arrival.</summary>
        void GiveTrade(World world, OpenTrade order)
        {
            Close(world);
            bool trades = Accepts(world, order.Customer, order.Trader, order, out int slot);
            if (trades && world.OrderOwnerOf(TaskType.PlayerTalkTo) is { } talks)
            {
                Close(world);
                var entry = world.BindOrder(order, new OrderEntry(TaskType.PlayerTalkTo, talks)
                    { Target = order.Trader, Detail = Dialogue.DialogueOrders.Trade });
                PlayerOrders.Give(world, slot, entry, order.Queued);
                return;
            }
            if (!_customer.IsNone && world.Characters.TryResolveNext(order.Trader, out int who) && world.Characters.Cold(who) is { } tc
                && AggroSystem.IsEnemy(Data.Relations, _customerFaction, tc.Faction))
                Defer(world, new Combat.AttackOrder([order.Customer], order.Trader) { Tick = world.Tick + 1, Cause = "an order to trade with a hostile trader" });
            Close(world);
        }

        internal void OpenNow(World world, CharacterId customer, CharacterId trader, SimCommand source, bool stand = true)
        {
            Close(world);
            if (!Accepts(world, customer, trader, source, out int slot) || !Resolve(world, out _, out _, out var shop))
            {
                Close(world);
                return;
            }
            if (stand) TaskStart.Stand(world.Characters, slot);
            owner.PrepareView(world, shop!);
            _open = true;
            _holdsCustomer = true;
            RefreshView(world);
        }

        internal bool Shows(World world, Shop shop) => _open && Resolve(world, out _, out _, out var open) && ReferenceEquals(open, shop);

        internal void SettleStock(World world)
        {
            if (Resolve(world, out _, out _, out var shop)) owner.SettleView(world, shop!);
        }

        public void RefreshView(World world) => View = _open && Resolve(world, out int c, out int t, out var shop) ? Publish(world, c, t, shop!) : null;

        public TradeView? PublishAuthorized(World world) => _attributed && _authorization is not null && _open
            && Resolve(world, out int c, out int t, out var shop) ? Publish(world, c, t, shop!) : null;

        /// <summary>
        /// Closes a visible trade on an inventory-close event while preserving a pending walk to another trader.
        /// </summary>
        internal void EndTrade(World world)
        {
            if (!_open) return;

            SettleStock(world);
            Close(world);
        }

        public void Close(World world)
        {
            Shop? closing = _open && world.Characters.TryResolveNext(_trader, out int trader)
                ? world.Squads.Find(world.Characters.Cold(trader)!.SquadId)?.Shop : null;
            _session.Active = false;
            _session = new();
            _loadedBags.Close();
            _customer = _trader = CharacterId.None;
            _customerFaction = -1;
            _open = false;
            _holdsCustomer = false;
            _attributed = false;
            View = null;
            _authorization = null;
            _membershipRevision = 0;
            SessionId = 0;
            if (closing is not null) owner.SettleView(world, closing);
        }

        void Defer(World world, SimCommand command) => world.Defer(_authorization is { } grant
            ? command with { Issuer = playerId, ControlGrants = [grant], FactionGrantRevision = _membershipRevision } : command);

        bool CanSpend(World world) => _authorization is null || world.Players.Find(playerId)?.HasPermission(_customerFaction, FactionPermission.SpendFunds) == true;
        bool CanReadFunds(World world) => _authorization is null || world.Players.Find(playerId)?.HasPermission(_customerFaction, FactionPermission.ReadFunds) == true;
        PlayerState Player(World world) => world.Players.Find(playerId)!.State;
        FactionState Funds(World world) => world.Factions.GetOrCreate(_customerFaction);
        /// <summary>
        /// The customer's available cats, independent of the presentation of the trade.
        /// </summary>
        long Balance(World world) => customerSquad?.Money ?? Funds(world).Money;

        /// <summary>
        /// Posts the same transfer between the two purses for either type of customer.
        /// </summary>
        void Pay(World world, Squad merchant, long toCustomer)
        {
            if (customerSquad is not null) customerSquad.Money += toCustomer;
            else Funds(world).Money += toCustomer;
            merchant.Money -= toCustomer;
        }

        static long Budget(long payer, long receiver) => Math.Min(Math.Max(0, payer), receiver < 0 ? long.MaxValue : long.MaxValue - receiver);

        static bool InventoryMatches(World world, TradeCommand command, Inventory source) =>
            world.InventoryMatches(command, source);

        // ------------------------------------------------------------------ trading

        bool Resolve(World world, out int c, out int t, out Shop? shop)
        {
            var table = world.Characters;
            shop = null;
            t = -1;
            if (!table.TryResolveNext(_customer, out c) || !table.TryResolveNext(_trader, out t)) return false;
            var cc = table.Cold(c)!;
            if (cc.Faction != _customerFaction) return false;
            if (_authorization is { } grant && (!world.Players.Validate(grant) ||
                world.Players.Find(playerId)?.MembershipRevision(_customerFaction) != _membershipRevision)) return false;
            if (!cc.IsPlayer || cc.Inventory is null) return false;
            var trader = table.Cold(t)!;
            if (trader.IsPlayer && trader.SquadId == cc.SquadId) return false;
            if (!_open)
            {
                if (cc.Medical is { Dead: true } or { Incapacitated: true }) return false;
                if (trader.Medical is { Incapacitated: true } || trader.InCombat || trader.IsImprisoned || Carrying.CarrySystem.Asleep(table, t)) return false;
                if (AggroSystem.IsEnemy(Data.Relations, cc.Faction, trader.Faction)) return false;
            }

            shop = ShopOf(world, t);
            return shop is not null;
        }

        /// <summary>
        /// Item transfers use the original's horizontal pass range, even when the parties' windows remain open farther apart.
        /// </summary>
        bool InReach(World world, int c, int t)
        {
            var a = world.Characters.Next[c].Position;
            var b = world.Characters.Next[t].Position;
            float dx = a.X - b.X, dz = a.Z - b.Z;
            return dx * dx + dz * dz <= Settings.PassRange * Settings.PassRange;
        }

        internal bool TradesWith(World world, Squad squad) => !_customer.IsNone && world.Characters.TryResolveNext(_trader, out int t) && world.Characters.Cold(t)!.SquadId == squad.Id;

        static bool SelectsPlayerCharacter(World world, SelectCommand select, int faction, PlayerId? controller) => select.Characters.Any(id =>
            world.Characters.TryResolveNext(id, out int c)
            && world.Characters.Cold(c) is { IsPlayer: true, Medical: not { Dead: true } } cold
            && cold.Faction == faction
            && !world.Squads.IsIndependent(cold.SquadId)
            && (controller is not { } actor || world.Players.CanControl(actor, id)));

        bool FollowSelection(World world)
        {
            if (_holdsCustomer) return true;
            var selection = Player(world).Selection;
            if (selection.Count == 0 || selection.Contains(_customer)) return true;
            if (!world.Characters.TryResolveNext(_trader, out int t)) return false;

            foreach (var id in selection)
                if (world.Characters.TryResolveNext(id, out int c) && InReach(world, c, t) && TradeWith(world, id)) return true;

            return false;
        }

        bool CustomerTrades(World world, CharacterId window, SimCommand command)
        {
            if (!window.IsNone) return TradeWith(world, window, command);
            if (FollowSelection(world)) return TradeWith(world, _customer, command);

            world.Post(playerId, "Out of trading range.");
            return false;
        }

        internal bool TradeWith(World world, CharacterId who, SimCommand? command = null)
        {
            if (!_open || !Resolve(world, out _, out int t, out _) || !world.Characters.TryResolveNext(who, out int c)
                || world.Characters.Cold(c) is not { IsPlayer: true, Inventory: not null } cold || cold.Faction != _customerFaction
                || cold.SquadId == world.Characters.Cold(t)!.SquadId || who != _customer && cold.Medical is { Dead: true }) return false;
            // The current customer's grant is checked by Resolve; choosing a different window needs its own control authorization.
            if (who != _customer && _attributed
                && (command is not null ? !world.MayOrder(command, who) : !world.Players.CanControl(playerId, who))) return false;
            if (!InReach(world, c, t)) { world.Post(playerId, "Out of trading range."); return false; }

            _customer = who;
            if (_attributed) _authorization = world.Players.ControlFor(playerId, who);
            return true;
        }

        static ItemInstance? Find(Inventory inventory, InventoryItemToken token)
        {
            var item = inventory.All().ElementAtOrDefault(token.Index);
            return item is not null && item.Record == token.Record && item.Section == token.Section && item.X == token.X && item.Y == token.Y && item.Quantity == token.Quantity
                && item.Quality == token.Quality && token.MarksOf(item) && (item.Contents is null || item.Quantity == 1) ? item : null;
        }

        // ------------------------------------------------------------------ the held item (PlayerSystem, Items/HeldItems.cs)

        /// <summary>The open trade's stock and its customer while the trade's windows show; null when no trade is open.</summary>
        internal Inventory? OpenStock(World world, out CharacterId buyer)
        {
            buyer = CharacterId.None;
            if (!_open || !Resolve(world, out _, out _, out var shop)) return null;
            owner.PrepareView(world, shop!);
            if (shop!.View.AwaitingPackedStock(shop)) return null;
            buyer = _customer;
            return shop!.Window;
        }

        /// <summary>
        /// How many of <paramref name="units"/> of a held item the payer can afford (the drop caps the quantity so, <c>FUN_140715560</c>); none: "You can't afford that." or "The shopkeeper can't
        /// afford that.".
        /// </summary>
        internal int AffordHeld(World world, ItemInstance item, int units, bool sell)
        {
            if (!Resolve(world, out int c, out int t, out var shop)) return 0;
            var squad = world.Squads.Find(world.Characters.Cold(t)!.SquadId)!;
            int n = Affordable(world, Market(world), item, Math.Clamp(units, 0, item.Quantity), sell, shop!.Terms, sell ? world.Characters.Cold(c)!.Faction : squad.Faction,
                sell ? Budget(squad.Money, Funds(world).Money) : CanSpend(world) ? Budget(Funds(world).Money, squad.Money) : 0);
            if (n == 0) world.Post(playerId, sell ? "The shopkeeper can't afford that." : "You can't afford that.");
            return n;
        }

        /// <summary>A held stolen item put on the stock of a shop that is no fence: the fence roll (8.4); caught, "Got caught selling stolen item." and the pending Fencing crime (true).</summary>
        internal bool CaughtSelling(World world, ItemInstance item)
        {
            if (!Resolve(world, out int c, out int t, out var shop)) return false;
            var squad = world.Squads.Find(world.Characters.Cold(t)!.SquadId)!;
            return SaleRefusal(world, c, t, item, squad, shop!.Terms) is not null;
        }

        /// <summary>
        /// The requested placement of one packed backpack. A held bag is already out of the customer's inventory.
        /// </summary>
        readonly record struct BagOrder(bool Sell, string? Section, int X, int Y, bool Equip = false, HeldItem? Held = null);

        /// <summary>
        /// Settles a dragged packed backpack through the same rules as a quick move.
        /// </summary>
        internal ShopTradeResult TradeHeldBag(World world, HeldItem held, string section, int x, int y, bool sell)
        {
            if (!Resolve(world, out int c, out int t, out var shop) || !sell && (held.SourceShop != shop || !CanSpend(world)))
                return new(0, 0, "shop_unavailable");

            return TradeBag(world, c, t, shop!, held.Item, new(sell, section, x, y, Held: held));
        }

        /// <summary>
        /// Prices, checks and moves one sealed backpack on the serial trade boundary.
        /// </summary>
        ShopTradeResult TradeBag(World world, int c, int t, Shop shop, ItemInstance shown, BagOrder order)
        {
            bool sell = order.Sell;
            var customer = world.Characters.Cold(c)!;
            var squad = world.Squads.Find(world.Characters.Cold(t)!.SquadId)!;
            var boxes = owner.BoxesOf(world, shop, out _);
            var source = sell ? null : shop.View.LoadedBags.Find(shown);
            if (shop.View.Pending || !sell && (source is null || !source.Current(world) || !boxes.Any(box => box.Grid == source.Grid)))
                return Refuse(world, "item_unavailable", "That's not for sale.");

            var bag = source?.Item ?? shown;
            var from = source?.Grid ?? (order.Held is null ? HeldItems.HolderOf(customer.Inventory!, bag) : null);
            if (!LoadedBagTrade.CanTrade(bag) || !InventoryCommands.IsMovableSection(order.Held?.Section ?? bag.Section) || order.Held is null && from is null)
                return Refuse(world, "item_unavailable", "That's not for sale.");

            var intoShop = sell && CanShowSoldBag(shop.Window, shown, order) ? ShopLoadedBags.FindCell(boxes, bag) : null;
            var intoCustomer = sell ? null : LoadedBagTrade.IntoCustomer(customer, shown, order.Section, order.X, order.Y, order.Equip, order.Held is not null);
            if (intoShop is null && intoCustomer is null) return Refuse(world, "no_inventory_space", "No room for that item.");

            var market = Market(world);
            int holder = sell ? customer.Faction : squad.Faction;
            long? back = _loadedBags.Reversal(bag, sell);
            long? quote = back ?? BagPrice(world, market, bag, sell, shop.Terms, holder);
            long budget = sell ? Budget(squad.Money, Balance(world)) : Budget(Balance(world), squad.Money);
            if (quote is not { } price || price > budget)
                return Refuse(world, "insufficient_funds", sell ? "The shopkeeper can't afford that." : "You can't afford that.");
            if (sell && BagSaleRefusal(world, c, t, bag, squad, shop.Terms) is { } refused) return new(0, 0, refused);

            bool equipped = sell ? InventoryCommands.IsEquipmentSection(order.Held?.Section ?? bag.Section) : intoCustomer?.Section == "backpack_attach";
            from?.Items.Remove(bag);
            bag.Rotated = shown.Rotated;
            _loadedBags.Complete(bag, sell, price, _session.Active && back is null);
            if (intoShop is { } stockCell)
            {
                stockCell.Put(bag);
                shop.View.LoadedBags.Show(world, shop.Window, stockCell.Grid, bag, order.Section is null ? null : order.X, order.Y);
            }
            else
            {
                shop.Window.Items.Remove(shown);
                intoCustomer!.Value.Put(bag);
            }

            shop.View.PhysicalTrade(boxes);
            if (order.Held is not null) Player(world).Held = null;
            if (equipped) Assembly.RefreshEquipment(customer);
            Pay(world, squad, sell ? price : -price);
            ReportDeal(world, c, t, sell, bag.Record, 1, price, back is not null ? (1, price) : default, _open ? "" : shop.Building ?? "");
            return new(1, price);
        }

        /// <summary>
        /// Packed drops require an empty chosen cell. Quick sales can use a free cell elsewhere in the stock projection.
        /// </summary>
        static bool CanShowSoldBag(Inventory window, ItemInstance bag, BagOrder order) => ShopLoadedBags.FitsWindow(window, bag)
            && (order.Held is null || order.Section == "main" && ShopLoadedBags.FitsAt(window, bag, order.X, order.Y));

        /// <summary>
        /// Prices every component as ordinary merchandise. The shell cannot use a receipt for a previously empty backpack.
        /// </summary>
        long? BagPrice(World world, Market market, ItemInstance bag, bool sell, Trader terms, int holder) => LoadedBagTrade.Total(bag, item =>
            ReferenceEquals(bag, item) ? MarketPrice(world, market, item, 1, sell, terms, holder, 0)
            : Price(world, market, item, item.Quantity, sell, terms, holder));

        /// <summary>
        /// Runs the ordinary fencing and smuggling checks for each sealed stack before any goods move.
        /// </summary>
        string? BagSaleRefusal(World world, int seller, int trader, ItemInstance bag, Squad squad, Trader terms)
        {
            foreach (var item in LoadedBagTrade.Goods(bag))
                if (SaleRefusal(world, seller, trader, item, squad, terms) is { } refusal) return refusal;

            return null;
        }

        /// <summary>
        /// Runs the shared sale checks and returns the rule that stopped the sale.
        /// </summary>
        string? SaleRefusal(World world, int seller, int trader, ItemInstance item, Squad squad, Trader terms)
        {
            if (!item.IsStolenFor(world.Characters.Cold(seller)!.Faction, Data) || !Fences(item, squad, terms)
                || !owner.Caught(world, seller, trader, item, squad, terms))
                return Smuggling(world, seller, item, terms) ? "caught_smuggling" : null;

            var witness = _trader;
            NotifyCaught(world, seller, "Got caught selling stolen item.");
            if (Crimes is { } crimes && crimes.SetPending(world, seller, Crime.CrimeCode.Fencing, squad.Faction, witness, Crime.CrimeSystem.MinTimer, viaWrapper: true))
                crimes.Book(world, seller, squad.Faction, witness);
            return "caught_fencing";
        }

        /// <summary>
        /// Closes the seller's open inventory and posts the refusal when this is a player interaction.
        /// </summary>
        void NotifyCaught(World world, int seller, string message)
        {
            if (!_open) return;
            world.Post(playerId, message);
            world.CloseInventories(world.Characters.IdOf(seller));
        }

        /// <summary>
        /// The smuggling check of a sale (<c>FUN_140794e80</c>, <b>Observed</b>, run after the fence check): an item the culture of the trader's town's faction lists as illegal is refused by a trader that
        /// does not buy illegal goods, "Attempted smuggling!" (code 0xf), and the trader says THIEF_CAUGHT_STEALING_FROM_ME (8) at the seller unless it buys stolen goods. True when refused.
        /// </summary>
        bool Smuggling(World world, int seller, ItemInstance item, Trader terms)
        {
            if (terms.BuysIllegal || !Illegal(world, Market(world), item, terms)) return false;
            var witness = _trader;
            var customer = world.Characters.IdOf(seller);
            NotifyCaught(world, seller, "Attempted smuggling!");
            if (!terms.BuysStolen) world.Defer(new Dialogue.DialogueEvent(witness, customer, 8) { Tick = world.Tick + 1 });
            return true;
        }

        /// <summary>
        /// Whether the town's culture treats the item as contraband for this trader.
        /// </summary>
        bool Illegal(World world, Market market, ItemInstance item, Trader terms) => !owner.PlayersFaction(world, terms.Faction)
            && (uint)terms.Site < (uint)Data.SiteFactions.Count && market.FactionCulture(Data.SiteFactions[terms.Site]) is { } culture
            && culture.Illegal.Contains(item.Record);

        /// <summary>
        /// Pays for the first <paramref name="units"/> of a held item that changed hands (priced before it moves, a buyback at its receipt's coins): the price goes from the buyer's purse to
        /// the seller's. Returns a receipt for the market-priced units if it can join the destination stack's receipt.
        /// </summary>
        internal bool TryPayHeld(World world, ItemInstance item, int units, bool sell, TradeReceipt? kept, out TradeReceipt? receipt)
        {
            receipt = null;
            _heldDeal = null;
            if (units <= 0 || units > item.Quantity || !Resolve(world, out int c, out int t, out var shop) || !sell && !CanSpend(world)) return false;
            var cold = world.Characters.Cold(c)!;
            var squad = world.Squads.Find(world.Characters.Cold(t)!.SquadId)!;
            var m = Market(world);
            int holder = sell ? cold.Faction : squad.Faction;
            var back = BuybackPart(item, units, sell);
            var paid = Receipt(world, m, item, units, sell, shop!.Terms, holder, back.Units);
            if (!TradeReceipt.Compatible(kept, paid)) return false;

            long price = Price(world, m, item, units, sell, shop.Terms, holder);
            if (price < 0 || price > (sell ? Budget(squad.Money, Funds(world).Money) : Budget(Funds(world).Money, squad.Money))) return false;
            if (sell) { squad.Money -= price; Funds(world).Money += price; }
            else { Funds(world).Money -= price; squad.Money += price; }
            receipt = paid;

            _heldDeal = world.TradeObservers.Active ? new HeldDeal(c, t, sell, item.Record, units, price, back) : null;
            return true;
        }

        /// <summary>
        /// Reports this player's pending deal once the held goods have reached their destination.
        /// </summary>
        internal void ReportHeld(World world)
        {
            if (_heldDeal is not { } deal) return;

            _heldDeal = null;
            ReportDeal(world, deal.Customer, deal.Trader, deal.Sell, deal.Record, deal.Units, deal.Price, deal.Back);
        }

        /// <summary>
        /// A held item's paid deal waiting for the item to land.
        /// </summary>
        readonly record struct HeldDeal(int Customer, int Trader, bool Sell, string Record, int Units, long Price, (int Units, long Price) Back);

        /// <summary>
        /// Reports the buy-back and market-priced parts of a completed transaction after money and goods have moved.
        /// </summary>
        static void ReportDeal(World world, int customerSlot, int traderSlot, bool sell, string record, int units, long price,
            (int Units, long Price) back, string site = "")
        {
            if (!world.TradeObservers.Active) return;

            var customer = TradeObservers.Party(world, customerSlot);
            var trader = TradeObservers.Party(world, traderSlot);
            var kind = sell ? TradeSaleKind.WindowSell : TradeSaleKind.WindowBuy;
            var (buyer, seller) = sell ? (trader, customer) : (customer, trader);
            if (back.Units > 0) TradeObservers.Report(world, kind, record, back.Units, back.Price, buyer, seller, site, buyback: true);
            if (units > back.Units) TradeObservers.Report(world, kind, record, units - back.Units, price - back.Price, buyer, seller, site);
        }

        /// <summary>
        /// Executes the window's settlement rules without a registered window or a window-scoped buyback receipt.
        /// </summary>
        internal static ShopTradeResult TradeAt(TradeSystem owner, World world, int c, int t, Shop shop, string record, int count, bool sell, Squad? purse)
        {
            var trade = NewDirect(owner, world, c, t, purse);
            owner.PrepareView(world, shop);
            try
            {
                var inventory = sell ? world.Characters.Cold(c)!.Inventory! : shop.Window;
                var (index, item) = FindForDeal(inventory, record, count, sell);
                if (item is null) return new(0, 0, "item_unavailable");

                var token = InventoryItemToken.Of(InventoryItemView.Of(index, item));
                return sell ? trade.Sell(world, c, t, shop, item, new(token, count) { Tick = world.Tick })
                    : trade.Buy(world, c, t, shop, item, new(token, count) { Tick = world.Tick, Equip = false });
            }
            finally
            {
                owner.SettleView(world, shop);
            }
        }

        /// <summary>
        /// Executes a direct shop deal on an exact <see cref="ItemInstance"/>, never substituting another item of the same record.
        /// </summary>
        internal static ShopTradeResult TradeItem(TradeSystem owner, World world, int c, int t, Shop shop, ItemInstance item, int count, bool sell, Squad? purse)
        {
            if (item.Death || item.LockedOn || !InventoryCommands.IsMovableSection(item.Section))
                return new(0, 0, "item_unavailable");

            var trade = NewDirect(owner, world, c, t, purse);
            if (sell) return trade.SellExact(world, c, t, shop, item, count);
            return trade.BuyExact(world, c, t, shop, item, count);
        }

        /// <summary>
        /// Creates a headless trade interaction with no open window or window-scoped buyback session.
        /// </summary>
        static Interaction NewDirect(TradeSystem owner, World world, int c, int t, Squad? purse)
        {
            var characters = world.Characters;
            var trade = new Interaction(owner, PlayerId.Local, purse)
            {
                _customer = characters.IdOf(c), _trader = characters.IdOf(t), _customerFaction = characters.Cold(c)!.Faction,
            };
            trade._session.Active = false;
            return trade;
        }

        /// <summary>
        /// Sells a specific customer item through the native sell rules without substituting another stack.
        /// </summary>
        ShopTradeResult SellExact(World world, int c, int t, Shop shop, ItemInstance item, int count)
        {
            var inventory = world.Characters.Cold(c)!.Inventory!;
            int index = IndexOfItem(inventory, item);
            if (index < 0 || HeldItems.HolderOf(inventory, item) is null) return new(0, 0, "item_unavailable");

            owner.PrepareView(world, shop);
            try
            {
                var token = InventoryItemToken.Of(InventoryItemView.Of(index, item));
                return Sell(world, c, t, shop, item, new(token, count) { Tick = world.Tick });
            }
            finally
            {
                owner.SettleView(world, shop);
            }
        }

        /// <summary>
        /// Buys a specific physical item from canonical stock (or a live shop window projection), keeping its exact attributes and syncing views.
        /// </summary>
        ShopTradeResult BuyExact(World world, int c, int t, Shop shop, ItemInstance item, int count)
        {
            if (item.ItemFunction == PlayerSystem.MoneyFunction) return new(0, 0, "item_unavailable");

            owner.SettleView(world, shop);
            var boxes = owner.BoxesOf(world, shop, out _);
            var canonical = boxes.FirstOrDefault(b => b.Grid.Items.Contains(item));
            if (canonical is null) return BuyWindowItem(world, c, t, shop, item, count);
            if (LoadedBagTrade.ContainsGoods(item)) return BuyLoadedBag(world, c, t, shop, item);
            return BuyCanonical(world, c, t, shop, boxes, canonical, item, count);
        }

        /// <summary>
        /// Buys a specific item from an already-live shop window projection when the caller passed a window item.
        /// </summary>
        ShopTradeResult BuyWindowItem(World world, int c, int t, Shop shop, ItemInstance item, int count)
        {
            if (!shop.View.Live) return new(0, 0, "item_unavailable");
            int index = IndexOfItem(shop.Window, item);
            if (index < 0) return new(0, 0, "item_unavailable");
            try
            {
                var token = InventoryItemToken.Of(InventoryItemView.Of(index, item));
                return Buy(world, c, t, shop, item, new(token, count) { Tick = world.Tick, Equip = false });
            }
            finally
            {
                owner.SettleView(world, shop);
            }
        }

        /// <summary>
        /// Buys a specific loaded backpack through the native packed-bag transaction path.
        /// </summary>
        ShopTradeResult BuyLoadedBag(World world, int c, int t, Shop shop, ItemInstance bag)
        {
            owner.PrepareView(world, shop);
            try
            {
                var shown = shop.Window.Items.FirstOrDefault(w => ReferenceEquals(shop.View.LoadedBags.Find(w)?.Item, bag));
                if (shown is null) return new(0, 0, "item_unavailable");
                return TradeBag(world, c, t, shop, shown, new(false, null, 0, 0, Equip: false));
            }
            finally
            {
                owner.SettleView(world, shop);
            }
        }

        /// <summary>
        /// Buys directly from a canonical shop stock container, preserving exact instance fields (wear, quality, tags) and updating any live view.
        /// </summary>
        ShopTradeResult BuyCanonical(World world, int c, int t, Shop shop, List<StockBox> boxes, StockBox box, ItemInstance item, int count)
        {
            var cold = world.Characters.Cold(c)!;
            var squad = world.Squads.Find(world.Characters.Cold(t)!.SquadId)!;
            var market = Market(world);
            int units = Affordable(world, market, item, Math.Clamp(count, 1, item.Quantity), false, shop.Terms, squad.Faction,
                Budget(Balance(world), squad.Money));
            if (units == 0) return Refuse(world, "insufficient_funds", "You can't afford that.");

            var back = BuybackPart(item, units, false);
            var receipt = Receipt(world, market, item, units, false, shop.Terms, squad.Faction, back.Units);
            long price = Price(world, market, item, units, false, shop.Terms, squad.Faction);
            int index = IndexOfItem(box.Grid, item);
            var token = InventoryItemToken.Of(InventoryItemView.Of(index, item));
            var buy = new BuyItem(token, count) { Tick = world.Tick, Equip = false };
            int placed = PutInOrder(item, units, back.Units, receipt, (copy, n) => PutBought(buy, box.Grid, item, copy, n, receipt, cold));
            if (placed == 0) return Refuse(world, "no_inventory_space", "No room for that item.");
            if (placed < units)
            {
                price = Price(world, market, item, placed, false, shop.Terms, squad.Faction);
                back = BuybackPart(item, placed, false);
            }
            if (item.Contents is null) Take(box.Grid, item, placed);
            Pay(world, squad, -price);
            if (box.Fixture is not null)
            {
                world.Fixtures.Touch(box.Fixture);
                world.Machines.Touch();
            }
            if (shop.View.Live) shop.View.Build(world, shop, boxes, preserveReceipts: true);
            ReportDeal(world, c, t, false, item.Record, placed, price, back, _open ? "" : shop.Building ?? "");
            return new(placed, price);
        }

        /// <summary>
        /// Depth-first index of <paramref name="target"/> in <paramref name="inventory"/>; -1 when absent.
        /// </summary>
        static int IndexOfItem(Inventory inventory, ItemInstance target)
        {
            int index = 0;
            foreach (var candidate in inventory.All())
            {
                if (ReferenceEquals(candidate, target)) return index;
                index++;
            }
            return -1;
        }

        /// <summary>
        /// Selects a usable stack with the requested units, or a smaller stack for a partial deal.
        /// </summary>
        static (int Index, ItemInstance? Item) FindForDeal(Inventory inventory, string record, int count, bool sell)
        {
            (int, ItemInstance?) partial = default;
            foreach (var (index, item) in TradeItems(inventory, sell))
            {
                if (item.Record != record || item.Death || item.LockedOn || !InventoryCommands.IsMovableSection(item.Section)) continue;
                if (item.Quantity >= count) return (index, item);
                if (partial.Item2 is null) partial = (index, item);
            }

            return partial;
        }

        /// <summary>
        /// Rebind only automatic moves within the still-open window. A refreshed stock projection has a different inventory identity.
        /// </summary>
        static bool ResolveGoods(World world, TradeCommand command, Inventory inventory, InventoryItemToken token, bool automatic,
            out InventoryItemToken current, out ItemInstance item)
        {
            current = token;
            item = null!;
            if (!automatic && !world.InventoryMatches(command, inventory))
            {
                command.Report(ItemOutcome.Changed);
                return false;
            }
            return world.ResolveClick(command, inventory, command.InventoryRevision, token, null, 0, out current, out item)
                && (item.Contents is null || item.Quantity == 1);
        }

        /// <summary>
        /// Item and currency settlement has completed before the buyer or seller receives this result.
        /// </summary>
        static void ReportTrade(TradeCommand command, ShopTradeResult result)
        {
            var outcome = result.Error switch
            {
                "no_inventory_space" => ItemOutcome.Full,
                "item_unavailable" => ItemOutcome.Changed,
                _ => result.Units > 0 ? ItemOutcome.Moved : ItemOutcome.Refused,
            };
            command.Report(outcome, result.Units);
        }

        void Buy(World world, BuyItem buy)
        {
            if (!Resolve(world, out int c, out int t, out var shop)) return;
            if (!ResolveGoods(world, buy, shop!.Window, buy.Item, buy.Section is null, out var current, out var item)) return;
            if (item.Section != "main" || !shop.Window.Items.Contains(item)) return;
            ReportTrade(buy, Buy(world, c, t, shop, item, buy with { Item = current }));
        }

        /// <summary>
        /// Buys and immediately settles the units the customer can afford and hold.
        /// </summary>
        ShopTradeResult Buy(World world, int c, int t, Shop shop, ItemInstance item, BuyItem buy)
        {
            if (shop.View.AwaitingPackedStock(shop) || !shop.Window.Items.Contains(item)) return new(0, 0, "item_unavailable");
            if (LoadedBagTrade.ContainsGoods(item)) return TradeBag(world, c, t, shop, item, new(false, buy.Section, buy.X, buy.Y, buy.Equip));

            var cold = world.Characters.Cold(c)!;
            var squad = world.Squads.Find(world.Characters.Cold(t)!.SquadId)!;
            var m = Market(world);
            int units = Affordable(world, m, item, Math.Clamp(buy.Quantity, 1, item.Quantity), false, shop.Terms, squad.Faction, Budget(Balance(world), squad.Money));
            if (units == 0) return Refuse(world, "insufficient_funds", "You can't afford that.");
            var back = BuybackPart(item, units, false);
            var receipt = Receipt(world, m, item, units, false, shop.Terms, squad.Faction, back.Units);
            long price = Price(world, m, item, units, false, shop.Terms, squad.Faction);
            var stock = shop.Window;
            int placed = PutInOrder(item, units, back.Units, receipt, (copy, count) => PutBought(buy, stock, item, copy, count, receipt, cold));
            if (placed == 0) return Refuse(world, "no_inventory_space", "No room for that item.");
            if (placed < units)
            {
                price = Price(world, m, item, placed, false, shop.Terms, squad.Faction);
                back = BuybackPart(item, placed, false);
            }
            if (item.Contents is null) Take(shop.Window, item, placed);
            Pay(world, squad, -price);
            ReportDeal(world, c, t, false, item.Record, placed, price, back, _open ? "" : shop.Building ?? "");
            return new(placed, price);
        }

        /// <summary>
        /// Places purchased units in the receiving character's permitted grids. A live animal's closed main grid accepts nothing; its worn bag
        /// and bag slot remain available.
        /// </summary>
        int PutBought(BuyItem buy, Inventory stock, ItemInstance item, ItemInstance bought, int units, TradeReceipt? receipt, CharacterCold cold)
        {
            var into = cold.Inventory!;
            bool shut = InventoryCommands.MainClosed(cold);

            if (item.Contents is not null)
            {
                // An empty bag moves itself with its contents inventory; its receipt is replaced (none: this undid a sale).
                int moved = TransferContainer(stock, buy.Item, into, buy.Section, buy.X, buy.Y, buy.Equip, cold);
                if (moved > 0) item.Buyback = receipt;
                if (moved > 0 && InventoryCommands.IsEquipmentSection(item.Section)) Assembly.RefreshEquipment(cold);
                return moved;
            }

            if (buy.Section == "backpack_attach") return 0;
            if (buy.Section is { } section) return PlaceAt(into, bought, units, section, buy.X, buy.Y, shut);

            int inBag = buy.Equip && buy.IntoBag ? IntoWornBag(into, bought) : 0;
            if (inBag == units) return units;

            return inBag + PutRest(buy, into, bought, units - inBag, shut, cold);
        }

        /// <summary>
        /// Puts as many of the bought units as fit into the worn bag's grid (stacks of it first, then free cells, <see cref="Inventory.AddTo"/>); the
        /// units placed, the others staying in <paramref name="bought"/>.
        /// </summary>
        static int IntoWornBag(Inventory into, ItemInstance bought)
        {
            if (into.Backpack?.Contents is not { } bag) return 0;

            int units = bought.Quantity;
            return bag.AddTo("backpack_content", bought) ? units : units - bought.Quantity;
        }

        /// <summary>
        /// Puts the bought units not in the bag: with <see cref="BuyItem.Equip"/> one unit into the equipment slot that takes it when that is free,
        /// then wherever they fit; the units placed.
        /// </summary>
        int PutRest(BuyItem buy, Inventory into, ItemInstance bought, int units, bool shut, CharacterCold cold)
        {
            if (!buy.Equip || !InventoryCommands.TryEquip(into, bought.WithQuantity(1), cold)) return Place(into, bought, units, shut);

            // One unit is worn; the rest of a stack goes where it fits.
            Assembly.RefreshEquipment(cold);
            if (units == 1) return 1;

            var rest = CopyUnits(bought, units - 1, 1, bought.Buyback?.Skip(1));
            return 1 + Place(into, rest, units - 1, shut);
        }

        /// <summary>
        /// Sells the units of the customer's (or the giving character's) item to the shop, as many as the shop can afford, after the fence and
        /// smuggling tests.
        /// </summary>
        void Sell(World world, SellItem sell)
        {
            if (!Resolve(world, out int c, out int t, out var shop)) return;
            var cold = world.Characters.Cold(c)!;
            if (!ResolveGoods(world, sell, cold.Inventory!, sell.Item, sell.X is null, out var current, out var item)) return;
            ReportTrade(sell, Sell(world, c, t, shop!, item, sell with { Item = current }));
        }

        /// <summary>
        /// Sells through the same inventory, price and crime rules for a player or autonomous customer.
        /// </summary>
        ShopTradeResult Sell(World world, int c, int t, Shop shop, ItemInstance item, SellItem sell)
        {
            if (shop.View.AwaitingPackedStock(shop)) return new(0, 0, "item_unavailable");

            var cold = world.Characters.Cold(c)!;
            var squad = world.Squads.Find(world.Characters.Cold(t)!.SquadId)!;
            if (!InventoryCommands.IsMovableSection(item.Section) || HeldItems.HolderOf(cold.Inventory!, item) is null) return new(0, 0, "item_unavailable");
            if (item.LockedOn) return Refuse(world, "item_unavailable", "This item is locked in place and cannot be removed.");
            if (LoadedBagTrade.ContainsGoods(item)) return TradeBag(world, c, t, shop, item, new(true, sell.X is null ? null : "main", sell.X ?? 0, sell.Y));
            var m = Market(world);
            int units = Affordable(world, m, item, Math.Clamp(sell.Quantity, 1, item.Quantity), true, shop.Terms, cold.Faction, Budget(squad.Money, Balance(world)));
            if (units == 0) return Refuse(world, "insufficient_funds", "The shopkeeper can't afford that.");
            if (SaleRefusal(world, c, t, item, squad, shop.Terms) is { } refusal) return new(0, 0, refusal);
            var back = BuybackPart(item, units, true);
            var receipt = Receipt(world, m, item, units, true, shop.Terms, cold.Faction, back.Units);
            long price = Price(world, m, item, units, true, shop.Terms, cold.Faction);
            bool equipped = InventoryCommands.IsEquipmentSection(item.Section);
            var window = shop.Window;
            int placed = item.Contents is not null
                ? TransferContainer(cold.Inventory!, sell.Item, window, sell.X is not null ? "main" : null, sell.X ?? 0, sell.Y, false, null, grow: true)
                : PutInOrder(item, units, back.Units, receipt, (copy, count) => PutSold(sell, window, copy, count));
            if (placed == 0) return Refuse(world, "no_inventory_space", "No room for that item.");
            if (item.Contents is not null) item.Buyback = receipt;
            if (placed < units)
            {
                price = Price(world, m, item, placed, true, shop.Terms, cold.Faction);
                back = BuybackPart(item, placed, true);
            }
            if (item.Contents is null) Take(cold.Inventory!, item, placed);
            if (equipped) Assembly.RefreshEquipment(cold);
            Pay(world, squad, price);
            ReportDeal(world, c, t, true, item.Record, placed, price, back, _open ? "" : shop.Building ?? "");
            return new(placed, price);
        }

        /// <summary>
        /// Places the sold units into the stock at the requested cell or wherever they fit.
        /// </summary>
        static int PutSold(SellItem sell, Inventory window, ItemInstance copy, int units) =>
            sell.X is { } x ? PlaceAt(window, copy, units, "main", x, sell.Y, grow: true) : PlaceStock(window, copy, units);

        /// <summary>
        /// Places the repriced units after any buy-back units so partial placement takes the same prefix as settlement.
        /// </summary>
        static int PutInOrder(ItemInstance item, int units, int back, TradeReceipt? receipt, Func<ItemInstance, int, int> put)
        {
            if (back == 0 || back == units) return put(CopyUnits(item, units, 0, receipt), units);

            int placed = put(CopyUnits(item, back, 0, null), back);
            if (placed < back) return placed;

            return placed + put(CopyUnits(item, units - back, back, receipt), units - back);
        }

        /// <summary>
        /// Copies the given range of units. Only a range that reaches the source's last unit carries its partial charges.
        /// </summary>
        static ItemInstance CopyUnits(ItemInstance item, int units, int skip, TradeReceipt? receipt)
        {
            var copy = item.WithQuantity(units);
            if (units + skip == item.Quantity) copy.Charges = item.Charges;
            copy.Buyback = receipt;
            return copy;
        }

        /// <summary>
        /// Reports a failure to the player only when this trade has a visible window.
        /// </summary>
        ShopTradeResult Refuse(World world, string error, string message)
        {
            if (_open) world.Post(playerId, message);
            return new(0, 0, error);
        }

        /// <summary>How many of <paramref name="wanted"/> units the payer's <paramref name="money"/> covers (the trade window splits the stack to what is affordable).</summary>
        int Affordable(World world, Market m, ItemInstance item, int wanted, bool sell, Trader terms, int holderFaction, long money)
        {
            for (int n = wanted; n > 0; n--)
                if (Price(world, m, item, n, sell, terms, holderFaction) <= money) return n;
            return 0;
        }

        // Containers move whole: stack copies intentionally omit Contents. Transfer validates the destination before changing either inventory.
        static int TransferContainer(Inventory from, InventoryItemToken token, Inventory into, string? section, int x, int y, bool equip, CharacterCold? wearer, bool grow = false)
        {
            if (section is not (null or "main" or "backpack_attach")) return 0;
            if (section == "backpack_attach") return InventoryCommands.Transfer(from, token, into, section, 0, 0, wearer: wearer) ? 1 : 0;
            if (equip && InventoryCommands.Transfer(from, token, into, "backpack_attach", 0, 0, wearer: wearer)) return 1;
            if (InventoryCommands.MainClosed(wearer)) return 0;
            if (section == "main" && InventoryCommands.Transfer(from, token, into, section, x, y)) return 1;
            var item = Find(from, token);
            if (item is null) return 0;
            bool found = grow
                ? ShopView.FindCell(into, item.Width, item.Height, out int cx, out int cy)
                : into.FindCell("main", item.Width, item.Height, out cx, out cy);
            return found && InventoryCommands.Transfer(from, token, into, "main", cx, cy) ? 1 : 0;
        }

        /// <summary>
        /// The units and coins of this window's receipt in the prefix being traded.
        /// </summary>
        (int Units, long Price) BuybackPart(ItemInstance item, int units, bool sell)
        {
            if (item.Buyback is not { } receipt || !ReferenceEquals(receipt.Session, _session) || receipt.Sell != sell) return default;

            int count = Math.Min(units, receipt.Units);
            return (count, receipt.Price(count));
        }

        /// <summary>
        /// The receipt's exact coins plus the market price for any additional units.
        /// </summary>
        long Price(World world, Market market, ItemInstance item, int units, bool sell, Trader terms, int holder)
        {
            var back = BuybackPart(item, units, sell);
            if (back.Units == units) return back.Price;

            return back.Price + MarketPrice(world, market, item, units - back.Units, sell, terms, holder, back.Units);
        }

        /// <summary>
        /// The filtered market price of a range, after any buy-back units have been priced separately.
        /// </summary>
        long MarketPrice(World world, Market market, ItemInstance item, int units, bool sell, Trader terms, int holder, int skip) =>
            Filtered(world, item, units, sell, market.StackPrice(CopyUnits(item, units, skip, null), sell, terms, holder));

        /// <summary>The server's mod price filters for this interaction's customer and shop.</summary>
        long Filtered(World world, ItemInstance item, int units, bool sell, long price)
        {
            if (!world.TradePriceFilters.Active) return price;
            int shopSquad = world.Characters.TryResolveNext(_trader, out int t) ? world.Characters.Cold(t)?.SquadId ?? -1 : -1;
            return world.TradePriceFilters.Pass(world, new TradeDeal(world.Tick, item.Record, units, sell, _customer, shopSquad) { Item = item }, price);
        }

        /// <summary>
        /// Issues exact paid coins for the market-priced units of a window trade.
        /// </summary>
        TradeReceipt? Receipt(World world, Market market, ItemInstance item, int units, bool sell, Trader terms, int holder, int back)
        {
            int fresh = units - back;
            if (!_session.Active || fresh == 0) return null;

            var coins = new long[fresh];
            long previous = 0;
            for (int n = 1; n <= fresh; n++)
            {
                long total = MarketPrice(world, market, item, n, sell, terms, holder, back);
                coins[n - 1] = total - previous;
                previous = total;
            }
            return new(_session, !sell, coins);
        }

        /// <summary>
        /// Puts the units at the cell they were dropped on (the trade window's <c>placeItemFromMouse</c>): the cell of <paramref name="section"/> in <paramref name="root"/> (the backpack's
        /// contents for <c>backpack_content</c>) when the footprint is inside the grid, free and the stack within the limit; otherwise wherever they fit, as <see cref="Place"/>.
        /// </summary>
        static int PlaceAt(Inventory root, ItemInstance copy, int units, string section, int x, int y, bool mainShut = false, bool grow = false)
        {
            var grid = section == "main" && !mainShut ? root : section == "backpack_content" ? root.Backpack?.Contents : null;
            if (grid is not null && x >= 0 && y >= 0 && x + copy.Width <= grid.Width && y + copy.Height <= grid.Height && units <= grid.LimitOf(copy)
                && grid.IsFree(section, x, y, copy.Width, copy.Height))
            {
                copy.Section = section;
                copy.X = x;
                copy.Y = y;
                grid.Items.Add(copy);
                return units;
            }
            return grow ? PlaceStock(root, copy, units) : Place(root, copy, units, mainShut);
        }

        static int PlaceStock(Inventory window, ItemInstance copy, int units) => ShopView.Put(window, copy) ? units : units - copy.Quantity;

        static string Units(int n, string name) => n == 1 ? name : $"{n} x {name}";

        /// <summary>
        /// Trade tokens retain the inventory's depth-first indices. Only the outer grid and an open worn bag offer loose goods.
        /// </summary>
        static IEnumerable<(int Index, ItemInstance Item)> TradeItems(Inventory root, bool includeWornBag)
        {
            var worn = includeWornBag ? root.Backpack?.Contents : null;
            int index = 0;
            foreach (var item in root.Items)
            {
                yield return (index++, item);
                if (item.Contents is not { } bag) continue;
                if (bag != worn) { index += bag.All().Count(); continue; }

                foreach (var loose in bag.Items)
                {
                    yield return (index++, loose);
                    index += loose.Contents?.All().Count() ?? 0;
                }
            }
        }

        /// <summary>
        /// The chance every required fence check passes. The clock-based roll is shared when there is no crime system.
        /// </summary>
        float? FencePass(World world, IEnumerable<ItemInstance> goods, float skill, int seller, int trader, int holder, Squad squad, Trader terms)
        {
            float? chance = null;
            foreach (var item in goods)
            {
                if (!item.IsStolenFor(holder, Data) || !Fences(item, squad, terms)) continue;

                float odds = owner.FenceOdds(world, skill, item, seller, trader, squad, terms);
                chance = chance is not { } prior ? odds : Crimes is null ? Math.Min(prior, odds) : Math.Clamp(prior, 0, 1) * Math.Clamp(odds, 0, 1);
            }

            return chance;
        }

        /// <summary>
        /// A remote shop quotes only controlled roles. A standalone game has no player grant directory.
        /// </summary>
        IEnumerable<int> SellerSlots(World world)
        {
            if (!_attributed) return Enumerable.Range(0, world.Characters.HighWater);
            return world.Players.KnownRoles(playerId)
                .Where(grant => grant.Faction == _customerFaction)
                .Select(grant => world.Entities.TryResolve(grant.Entity, out var id) ? id.Slot : -1)
                .Where(slot => slot >= 0);
        }

        TradeView Publish(World world, int c, int t, Shop shop)
        {
            var m = Market(world);
            var cold = world.Characters.Cold(c)!;
            var squad = world.Squads.Find(world.Characters.Cold(t)!.SquadId)!;
            float thievery = cold.Stats?[StatsEnumerated.Thieving] ?? 0;
            TradeItemView View(ItemInstance item, int index, bool sell, int holder, float? skill = null, int? seller = null)
            {
                bool packed = LoadedBagTrade.ContainsGoods(item);
                var goods = packed && !sell ? shop.View.LoadedBags.Find(item)?.Item ?? item : item;
                IEnumerable<ItemInstance> offered = packed ? LoadedBagTrade.Goods(goods) : [goods];
                long? back = packed ? _loadedBags.Reversal(goods, sell) : null;
                int buybackUnits = packed ? back is null ? 0 : 1 : BuybackPart(item, item.Quantity, sell).Units;
                long value = packed ? BagPrice(world, m, goods, false, shop.Terms, holder) ?? long.MaxValue
                    : Filtered(world, item, 1, false, m.UnitPrice(item, false, shop.Terms, holder));
                long sellValue = packed ? BagPrice(world, m, goods, true, shop.Terms, holder) ?? long.MaxValue
                    : Filtered(world, item, 1, true, m.UnitPrice(item, true, shop.Terms, holder));
                if (buybackUnits > 0)
                {
                    if (sell) sellValue = back ?? Price(world, m, item, 1, true, shop.Terms, holder);
                    else value = back ?? Price(world, m, item, 1, false, shop.Terms, holder);
                }
                long price = packed ? (sell ? sellValue : value) : Price(world, m, item, item.Quantity, sell, shop.Terms, holder);
                long unit = packed ? price : Price(world, m, item, 1, sell, shop.Terms, holder);
                var stolen = offered.FirstOrDefault(line => line.IsStolenFor(holder, Data));
                float? odds = sell ? FencePass(world, offered, skill ?? thievery, seller ?? c, t, holder, squad, shop.Terms) : null;
                return new(index, item.Record, item.Name, item.Section, item.X, item.Y, item.Width, item.Height, item.Quantity,
                    item.Quality, price, unit, stolen is not null)
                {
                    ReferenceStamp = _attributed ? world.ReferenceOf(item) : 0,
                    Buyback = buybackUnits > 0,
                    BuybackUnits = buybackUnits,
                    Container = item.Contents is not null,
                    Unique = item.Unique,
                    BagItems = item.Contents?.Items.Count ?? -1,
                    Material = item.MaterialId,
                    Rotated = item.Rotated,
                    Colour = item.ColourId,
                    Charge = item.ChargeFraction,
                    Value = value,
                    SellValue = sellValue,
                    Weight = item.Weight,
                    PriceFactor = m.TraderFactor(item, shop.Terms, holder),
                    MarketFactor = m.MarketFactor(shop.Terms.Site, item.Record),
                    Company = item.CompanyId,
                    Level = item.Level,
                    Charges = item.Charges,
                    MaxCharges = item.MaxCharges,
                    StolenFrom = stolen?.StolenFrom ?? -1,
                    StolenOwner = stolen is not null ? world.ShownOwnerNameOf(stolen.Owner, ShownPlace.Tooltip) : null,
                    Uniform = item.Uniform,
                    ModTag = item.ModTag,
                    Tags = item.Tags,
                    FenceChance = odds is { } shown ? Math.Clamp(shown, 0, 1) : null,
                    FenceOdds = odds is < 1 ? Math.Max(odds.Value, 0) : null,
                    Illegal = sell && offered.Any(line => Illegal(world, m, line, shop.Terms)),
                };
            }
            var stock = TradeItems(shop.Window, includeWornBag: false).Select(p => View(p.Item, p.Index, false, squad.Faction)).ToArray();
            var goods = TradeItems(cold.Inventory!, includeWornBag: true).Where(p => InventoryCommands.IsMovableSection(p.Item.Section))
                .Select(p => View(p.Item, p.Index, true, cold.Faction)).ToArray();
            var goodsOf = new Dictionary<CharacterId, IReadOnlyList<TradeItemView>>();
            foreach (int candidate in SellerSlots(world))
            {
                if (!world.Characters.Next[candidate].Alive || world.Characters.Cold(candidate) is not { IsPlayer: true, Inventory: { } own, Medical: not { Dead: true } } seller
                    || seller.SquadId == squad.Id || seller.Faction != _customerFaction || _attributed && !world.Players.CanControl(playerId, world.Characters.IdOf(candidate)) || !InReach(world, candidate, t)) continue;
                goodsOf[world.Characters.IdOf(candidate)] = TradeItems(own, includeWornBag: true).Where(p => InventoryCommands.IsMovableSection(p.Item.Section))
                    .Select(p => View(p.Item, p.Index, true, seller.Faction, seller.Stats?[StatsEnumerated.Thieving] ?? 0, candidate)).ToArray();
            }
            var held = Player(world).Held switch
            {
                { From.Holder: ItemHolder.Stock } h => View(h.Item, -1, false, squad.Faction),
                { From.Holder: ItemHolder.Character } h when goodsOf.ContainsKey(h.From.Character) && world.Characters.TryResolveNext(h.From.Character, out int sellerSlot) => View(h.Item, -1, true, world.Characters.Cold(sellerSlot)!.Faction, world.Characters.Cold(sellerSlot)!.Stats?[StatsEnumerated.Thieving] ?? 0, sellerSlot),
                _ => null,
            };
            string traderName = world.ShownName(world.Characters.Cold(t)!, ShownPlace.Window);
            return new TradeView(_customer, _trader, traderName, squad.Money, CanReadFunds(world) ? Funds(world).Money : 0,
                shop.Window.Width, shop.Window.Height, stock, goods, shop.Terms.BuysStolen, shop.Terms.BuysIllegal)
            {
                Held = held,
                GoodsOf = goodsOf,
                HoldsCustomer = _holdsCustomer,
                SessionId = SessionId,
                FundsVisible = CanReadFunds(world),
                CanSpendFunds = CanSpend(world),
                StockRevision = world.InventoryRevision(shop.Window),
                GoodsRevision = world.InventoryRevision(cold.Inventory!),
                GoodsRevisions = goodsOf.Keys.ToDictionary(id => id, id => world.InventoryRevision(world.Characters.Cold(id.Slot)!.Inventory!)),
            };
        }
    }
}
