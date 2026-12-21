namespace Warzone;

public sealed record ArmySnapshot(Guid Id, Guid OwnerId, Guid HomeVillageId, Position Position, Position Destination,
    string Order, int Soldiers, int Wagons, double Speed, double? Wheat, double Capacity,
    bool AutoSupply, int SupplyWagons, int Escorts, string? SupplyStatus, Guid? TargetId, double ActionSeconds,
    Guid SupplyVillageId, Resources? Loot, IReadOnlyDictionary<string, int>? Formation, AfterAttack AfterAttack, TribeType Tribe, Guid? DefendingSiteId, Guid? SupportedOwnerId,
    IReadOnlyDictionary<string, int>? MapFigures = null, double? CampRadius = null, int Wounded = 0, int Dead = 0, int Fled = 0, double? ScoutedUntil = null, AttackObjective? Objective = null, string? AiMission = null);
public sealed record ConvoySnapshot(Guid Id, Guid OwnerId, Guid? TargetArmyId, Position Position, Position Destination,
    bool Returning, int Wagons, int Escorts, double? Wheat, double Speed, ConvoyKind Kind, bool InBattle, Resources? Cargo, Guid? RecipientId);
public sealed record WorldNotice(long Id, double At, string Text, string Kind = "info", double? EndsAt = null, Guid? TargetId = null);
public sealed record IncomingThreat(Guid ArmyId, Guid OwnerId, Guid TargetId, double ArrivesAt);
public sealed record WorldSnapshot(ArmySnapshot[] Armies, ConvoySnapshot[] Convoys, OasisSnapshot[] Oases, WorldNotice[] Notices, WarfareSnapshot Warfare, IncomingThreat[] Threats, MusterSnapshot Muster, CombatReport[] Reports, BiomeRegion[] Regions, MarketOfferSnapshot[] MarketOffers, WorldNotice[] Alerts, OasisSiegeSnapshot[] OasisSieges, IReadOnlyDictionary<Guid, IReadOnlyDictionary<string, int>>? VillageGarrisons = null);

// All commands and ticks run under the room lock. Movement and logistics never trust client clocks.
public sealed partial class LogisticsWorld
{
    private readonly Dictionary<Guid, VillageEconomy> economies;
    private readonly Dictionary<Guid, VillageEconomy> villages;
    public const double CampRadius = 90;
    private readonly List<Army> armies = [];
    private readonly List<Convoy> convoys = [];
    private readonly List<ResourceOasis> oases = [];
    private readonly List<(Guid Owner, WorldNotice Notice)> notices = [];
    private readonly List<(Guid Owner, WorldNotice Notice)> importantAlerts = [];
    private long noticeId;
    private long nextOwnershipOrder;
    private readonly BiomeRegion[] regions;
    private readonly bool quickMatch;
    public LogisticsWorld(IEnumerable<VillageEconomy> villages, int? terrainSeed = null, double castleUnlockSeconds = 1800, bool quickMatch = false)
    {
        this.quickMatch = quickMatch;
        this.castleUnlockSeconds = Math.Max(0, castleUnlockSeconds);
        economies = villages.ToDictionary(x => x.Village.OwnerId);
        this.villages = economies.Values.ToDictionary(x => x.Village.Id);
        regions = terrainSeed is { } seed ? Biomes.Generate(seed) : [];
        foreach (var city in this.villages.Values) city.Biome = Biomes.At(regions, city.Village.Position);
        InitializeWarfare();
        foreach (var economy in economies.Values)
            economy.OnEvent = (kind, text, at, ends) => Note(economy.Village.OwnerId, at, text, kind, ends);
        if (quickMatch)
        {
            // Equal travel distances to each opening oasis, with two shared sites near the keep.
            foreach (var city in this.villages.Values)
            {
                var home = city.Village.Position;
                oases.Add(new(new(home.X, MapCenter + (home.Y - MapCenter) / 2), ResourceType.Wheat));
            }
            oases.Add(new(new(MapCenter - 420, MapCenter), ResourceType.Iron));
            oases.Add(new(new(MapCenter + 420, MapCenter), ResourceType.Iron));
        }
        else oases.AddRange(ResourceOasis.Generate(this.villages.Values.Select(v => v.Village.Position).ToArray(), terrainSeed ?? 731));
    }
    public VillageEconomy? Primary(Guid actor) => villages.Values
        .Where(x => x.Village.OwnerId == actor && !x.Ruined)
        .OrderBy(x => x.OwnershipOrder)
        .ThenBy(x => x.Village.Id)
        .FirstOrDefault();
    public VillageEconomy? Selected(Guid actor, Guid? id) => villages.Values.FirstOrDefault(x => x.Village.OwnerId == actor && !x.Ruined && x.Village.Id == id) ?? Primary(actor);
    public VillageEconomy EconomyTarget(Guid actor, Guid target) => villages.Values.FirstOrDefault(x => !x.Ruined && x.Village.OwnerId == actor && (x.Village.Id == target || x.ContainsTarget(target)))
        ?? throw new GameRuleException("not_owned", "This settlement or target does not belong to you.");
    public void AdvanceEconomies(double seconds, double now, double speed)
    {
        foreach (var village in villages.Values)
        {
            village.Advance(seconds, now, speed);
            if (village.AutoMarketSwap) TryAutoMarketSwap(village, now);
        }
        AdvanceOasisProduction(seconds, speed);
    }
    private void Note(Guid owner, double now, string text, string kind = "info", double? endsAt = null, Guid? targetId = null)
    {
        if (kind == "info" && (text.Contains("attack", StringComparison.OrdinalIgnoreCase) || text.Contains("siege", StringComparison.OrdinalIgnoreCase) || text.Contains("Battle", StringComparison.OrdinalIgnoreCase))) kind = "war";
        var notice = new WorldNotice(++noticeId, now, text, kind, endsAt, targetId);
        notices.Add((owner, notice));
        if (kind is "oasis-attack" or "oasis-loss" or "reinforcement" or "convoy-attack" or "convoy-loss")
        {
            importantAlerts.Add((owner, notice));
            while (importantAlerts.Count(x => x.Owner == owner) > 40) importantAlerts.RemoveAt(importantAlerts.FindIndex(x => x.Owner == owner));
        }
        while (notices.Count(x => x.Owner == owner) > 40) notices.RemoveAt(notices.FindIndex(x => x.Owner == owner));
    }
    public static double Distance(Position a, Position b) => Math.Sqrt(Math.Pow(a.X - b.X, 2) + Math.Pow(a.Y - b.Y, 2));
    private static Position Point(double x, double y)
    {
        if (!double.IsFinite(x) || !double.IsFinite(y) || x is < MapMinimum or > MapMaximum || y is < MapMinimum or > MapMaximum)
            throw new GameRuleException("bounds", $"Choose a destination inside the map ({MapMinimum}-{MapMaximum}).");
        return new(x, y);
    }
    private Army Owned(Guid actor, Guid id) => armies.FirstOrDefault(x => x.Id == id && x.OwnerId == actor)
        ?? throw new GameRuleException("not_owned", "This army does not belong to you.");
    private static IReadOnlyDictionary<string, int> OrderFormation(Army army, IReadOnlyDictionary<string, int>? formation) =>
        formation ?? army.Troops.ToDictionary(t => t.Unit.UnitId, t => t.Count);
    private static int OrderFighters(Army army, IReadOnlyDictionary<string, int>? formation) => OrderFormation(army, formation)
        .Sum(x => GameCatalog.Units.TryGetValue(x.Key, out var unit) && unit.Role is not (UnitRole.Wagon or UnitRole.Governor) ? x.Value : 0);
    private Army Detach(Army army, IReadOnlyDictionary<string, int>? formation, double now)
    {
        if (formation is null) return army;
        var available = army.Troops.ToDictionary(t => t.Unit.UnitId, t => t.Count);
        if (formation.Count == 0 || formation.Any(x => x.Value <= 0 || x.Value > available.GetValueOrDefault(x.Key)))
            throw new GameRuleException("troops", "Choose units from this army; the remainder keeps its current orders.");
        var selected = army.Troops.Select(t => (t.Unit, Count: formation.GetValueOrDefault(t.Unit.UnitId))).Where(t => t.Count > 0).Select(t => new TroopStack(t.Unit, t.Count)).ToArray();
        var remainder = army.Troops.Select(t => (t.Unit, Count: t.Count - formation.GetValueOrDefault(t.Unit.UnitId))).Where(t => t.Count > 0).Select(t => new TroopStack(t.Unit, t.Count)).ToArray();
        if (remainder.Length == 0) return army;
        if (Engaged(army) || army.Order is "Battle" or "Sieging") throw new GameRuleException("engaged", "Finish the engagement or retreat before splitting this army.");
        if (armies.Count(x => x.OwnerId == army.OwnerId) >= 16) throw new GameRuleException("army_limit", "Recall an army before splitting this force. Limit: sixteen.");
        var selCap = selected.Sum(t => (double)t.Count * t.Unit.CarryCapacity);
        var remCap = remainder.Sum(t => (double)t.Count * t.Unit.CarryCapacity);
        if (army.Capacity > 0 && (selCap <= 0 || remCap <= 0))
            throw new GameRuleException("food_capacity", "Include carrying units in each split force so neither runs out of provisions.");
        var capRatio = army.Capacity > 0 ? selCap / army.Capacity : selected.Sum(t => t.Count) / (double)Count(army);
        var selUpkeep = selected.Sum(t => t.Count * t.Unit.WheatUpkeep) / 60;
        var upkeepWheat = army.Upkeep > 0 ? army.Wheat * (selUpkeep / army.Upkeep) : army.Wheat * capRatio;
        var minWheat = Math.Max(0, army.Wheat - remCap);
        var maxWheat = Math.Min(army.Wheat, selCap);
        var wheat = minWheat <= maxWheat ? Math.Clamp(upkeepWheat, minWheat, maxWheat) : army.Wheat * capRatio;
        var loot = new Resources((long)(army.Loot.Wood * capRatio), (long)(army.Loot.Iron * capRatio), (long)(army.Loot.Stone * capRatio), (long)(army.Loot.Wheat * capRatio));
        var leftBehind = new Army(army.OwnerId, army.Position, army.HomeVillageId, remainder)
        {
            Wheat = army.Wheat - wheat, Loot = army.Loot - loot, Destination = army.Destination, Order = army.Order,
            TargetId = army.TargetId, MergeGroupId = army.MergeGroupId, MergeVillageId = army.MergeVillageId,
            DefendingSiteId = army.DefendingSiteId, SupportedOwnerId = army.SupportedOwnerId,
            CampRadius = army.CampRadius, CampLoadedOnly = army.CampLoadedOnly, ActionSeconds = army.ActionSeconds, AttackOrderedAt = army.AttackOrderedAt,
            AfterAttack = army.AfterAttack, OasisMode = army.OasisMode, Objective = army.Objective,
            SupplyVillageId = army.SupplyVillageId, NextSupplyAt = now, SupplyWagons = army.SupplyWagons,
            Escorts = army.Escorts, SupplyStatus = army.SupplyStatus, StarvationTimer = army.StarvationTimer
        };
        leftBehind.SetSupply(army.AutoSupplyEnabled);
        armies.Add(leftBehind);
        foreach (var os in oasisSieges.Where(s => s.Status == "Active"))
        {
            var idx = os.Attackers.IndexOf(army);
            if (idx >= 0)
            {
                os.Attackers[idx] = leftBehind;
                var report = reports.Find(r => r.Id == os.Id);
                if (report is not null)
                {
                    report.Forces.RemoveAll(f => f.Army == army);
                    AddReportArmy(report, leftBehind, true);
                }
            }
        }
        army.Troops = Array.AsReadOnly(selected); army.Wheat = wheat; army.Loot = loot; army.CampRadius = null;
        army.DefendingSiteId = null; army.SupportedOwnerId = null; army.TargetId = null; army.MergeGroupId = null; army.MergeVillageId = null; army.ActionSeconds = 0; army.AttackOrderedAt = 0;
        army.NextSupplyAt = now;
        return army;
    }
    private static int WagonCount(IEnumerable<TroopStack> troops) => troops.Where(x => x.Unit is SupplyWagon).Sum(x => x.Count);
    private void ValidateSupply(VillageEconomy home, GameCommand command)
    {
        if (command.SourceVillageId is { } source && EconomyTarget(home.Village.OwnerId, source).Village.Id != source)
            throw new GameRuleException("not_owned", "Choose an owned village as the supply source.");
        if (command.Wagons is < 0 or > 20 || command.Escorts is < 0 or > 100)
            throw new GameRuleException("supply", "Use 0-20 supply wagons (0 calculates automatically) and 0-100 escorts.");
    }
    public void Apply(Guid actor, GameCommand command, double now, double shieldUntil) =>
        ApplyWithResult(actor, command, now, shieldUntil);

    internal Guid? ApplyWithResult(Guid actor, GameCommand command, double now, double shieldUntil)
    {
        if (!Enum.IsDefined(command.AfterAttack)) throw new GameRuleException("directive", "Unknown post-attack order.");
        if (!Enum.IsDefined(command.OasisMode)) throw new GameRuleException("directive", "Unknown oasis order.");
        if (!Enum.IsDefined(command.Objective)) throw new GameRuleException("objective", "Choose a valid attack objective.");
        if (command.Kind == CommandKind.SetAfterAttack) { Owned(actor, command.TargetId).AfterAttack = command.AfterAttack; return null; }
        if (ApplyShipment(actor, command, now)) return null;
        if (ApplyMarket(actor, command, now, out var marketEntityId)) return marketEntityId;
        if (ApplyOasis(actor, command, now)) return null;
        if (ApplyWarfare(actor, command, now, shieldUntil)) return null;
        if (command.Kind == CommandKind.DisbandTroops) { ApplyDisbandTroops(actor, command, now); return null; }
        var home = Primary(actor) ?? throw new GameRuleException("eliminated", "You have no surviving settlements.");
        if (command.Kind == CommandKind.DispatchArmy)
        {
            home = EconomyTarget(actor, command.TargetId);
            if (command.TargetId != home.Village.Id) throw new GameRuleException("not_owned", "Dispatch from your own village.");
            if (armies.Count(x => x.OwnerId == actor) >= 16) throw new GameRuleException("army_limit", "Recall an army before dispatching another. Limit: sixteen.");
            ValidateSupply(home, command);
            if (command.Quantity is < 1 or > 10000)
                throw new GameRuleException("quantity", "Dispatch 1-10000 units.");
            var requested = command.Formation is null
                ? new Dictionary<string, int> { [command.UnitId ?? ""] = command.Quantity }
                : new Dictionary<string, int>(command.Formation);
            if (requested.Count is < 1 or > 70 || requested.Any(x => x.Value is < 1 or > 10000
                || !GameCatalog.Units.TryGetValue(x.Key, out var unit)
                || (unit.TribeType != home.Village.Tribe && home.Available(x.Key) == 0)) || requested.Values.Sum() > 10000)
                throw new GameRuleException("unit", "Choose up to 10000 available units, including wagons.");
            var cityTarget = !command.Reinforcement ? villages.GetValueOrDefault(command.DestinationId ?? Guid.Empty) : null;
            if (cityTarget is not null) ValidateCityAttack(actor, cityTarget, command.Objective, requested, now, shieldUntil);
            var castleTarget = !command.Reinforcement && cityTarget is null && command.DestinationId == castle.Id ? castle : null;
            if (castleTarget is not null && !castleTarget.Active)
                throw new GameRuleException("castle", $"The central castle opens at {Math.Round(castleUnlockSeconds / 60)} minutes.");
            var target = !command.Reinforcement && cityTarget is null && castleTarget is null && command.DestinationId is { } oasisId ? oases.FirstOrDefault(x => x.Id == oasisId)
                ?? throw new GameRuleException("target", "Oasis not found.") : null;
            var destination = command.Reinforcement ? DefenseSite(command.DestinationId ?? Guid.Empty).Position
                : cityTarget?.Village.Position ?? castleTarget?.Position ?? target?.Position ?? Point(command.X, command.Y);
            if (command.Camp && (cityTarget is not null || castleTarget is not null || target is not null || command.Reinforcement))
                throw new GameRuleException("target", "Choose an open map position for the camp.");
            if (command.Camp && !requested.Keys.Any(id => GameCatalog.Units[id].Role is not (UnitRole.Wagon or UnitRole.Governor)))
                throw new GameRuleException("troops", "Fighting troops are required to establish a camp.");
            if (target is not null && target.BurnedUntil > now)
                throw new GameRuleException("burned", "This oasis is burned and in ruins.");
            if (command.OasisMode == OasisMode.Burn && target is not null && target.OwnerId == actor)
                throw new GameRuleException("target", "You cannot burn your own oasis.");
            if (target is not null && target.OwnerId is { } oasisOwner && oasisOwner != actor && CampAllied(actor, oasisOwner))
                throw new GameRuleException("ally", "You cannot attack an allied oasis.");
            if (target is not null && target.OwnerId != actor && target.OwnerId is not null && now < shieldUntil)
                throw new GameRuleException("protected", "Wait until the protection shield expires.");
            if (command.OasisMode==OasisMode.Blockade&&(target?.OwnerId is null||target.OwnerId==actor))
                throw new GameRuleException("target","Choose another player's oasis to blockade.");
            if (command.OasisMode==OasisMode.Burn&&target is null)
                throw new GameRuleException("target","Choose a valid oasis to burn.");
            if ((target is not null || castleTarget is not null || command.Reinforcement) && !requested.Keys.Any(id => GameCatalog.Units[id].Role is not (UnitRole.Wagon or UnitRole.Governor)))
                throw new GameRuleException("troops", castleTarget is not null ? "Fighting troops are required to claim the castle." : "Fighting troops are required.");
            if (command.Reinforcement)
            {
                var site = DefenseSite(command.DestinationId ?? Guid.Empty);
                if (site.Owner is null) throw new GameRuleException("target", "Capture an unclaimed oasis before reinforcing it.");
                destination = site.Position;
            }
            var wagonId = home.Wagon.UnitId;
            if (!requested.Keys.Any(id => GameCatalog.Units[id].Role == UnitRole.Wagon) && command.Wagons > 0) requested[wagonId] = command.Wagons;
            if (requested.Values.Sum() > 10000) throw new GameRuleException("quantity", "The formation limit includes its wagons.");
            var upkeep = requested.Sum(x => x.Value * GameCatalog.Units[x.Key].Stats.WheatUpkeep) / 60;
            var slowest = requested.Min(x => GameCatalog.Units[x.Key].Stats.Speed);
            var carry = requested.Sum(x => (double)x.Value * GameCatalog.Units[x.Key].Stats.CarryCapacity);
            var trip = Distance(home.Village.Position, target?.Position ?? destination) / Math.Max(.1, slowest * .8);
            // Always cover the round trip and combat; target ten minutes when stores and carrying space allow.
            var required = (long)Math.Ceiling(upkeep * (trip * 2 + 180));
            var food = (long)Math.Min(Math.Ceiling(upkeep * Math.Max(600, trip * 2 + 180)), Math.Min(carry, home.Resources.Wheat));
            if (required > carry) throw new GameRuleException("food_capacity", "Add carrying units or shorten the journey: this formation cannot carry enough provisions.");
            if (food < required) throw new GameRuleException("resources", "Not enough wheat for the round trip and battle. Shorten the march or send fewer units.");
            var troops = home.Depart(requested, food);
            var army = new Army(actor, home.Village.Position, home.Village.Id, troops)
            {
                Wheat = food, Destination = target?.Position ?? destination, TargetId = cityTarget?.Village.Id ?? castleTarget?.Id ?? target?.Id, AfterAttack = command.AfterAttack,
                Order = command.Camp ? "Camping" : cityTarget is not null ? "Approaching" : castleTarget is not null ? "Capturing" : target is not null ? "Occupying" : Distance(home.Village.Position, destination) < .01 ? "Idle" : "Marching",
                CampLoadedOnly = command.LoadedOnly, Objective=command.Objective, OasisMode=command.OasisMode, SupplyWagons = 0, Escorts = command.Escorts,
                SupplyVillageId = command.SourceVillageId ?? home.Village.Id, NextSupplyAt = now + 60,
                AttackOrderedAt = !command.Reinforcement && (cityTarget is not null || castleTarget is not null || target is not null) ? now : 0
            };
            army.SetSupply(command.Enabled);
            armies.Add(army);
            if (cityTarget is not null) { UpdateWarDestination(army); Note(cityTarget.Village.OwnerId, now, "An enemy army is marching on your village.", "war", targetId:cityTarget.Village.Id); }
            if (target is not null) WarnOasisAttack(army, target, now);
            if (command.Reinforcement) OrderReinforcement(army, command.DestinationId!.Value, now);
            Note(actor, now, Distance(home.Village.Position, destination) < .01 && cityTarget is null && castleTarget is null && target is null && !command.Camp && !command.Reinforcement
                ? "A new field army has been formed outside the village."
                : "Your expedition has set off. Keep its supply road open.");
            return army.Id;
        }
        if (command.Kind == CommandKind.MergeArmies)
        {
            ApplyMergeArmies(actor, command, now);
            return null;
        }
        var selected = Owned(actor, command.TargetId);
        home = villages[selected.HomeVillageId];
        if ((selected.Order == "Battle" || InActiveBattle(selected)) && command.Kind is not (CommandKind.ConfigureSupply or CommandKind.RecallArmy))
            throw new GameRuleException("engaged", "This army is in combat. Recall it or send another formation.");
        if (selected.Order == "Sieging" && command.Kind is not (CommandKind.ConfigureSupply or CommandKind.RecallArmy or CommandKind.MoveArmy or CommandKind.CampArmy or CommandKind.Reinforce or CommandKind.CaptureOasis or CommandKind.BesiegeOasis or CommandKind.BurnOasis))
            throw new GameRuleException("engaged", "This army is in combat. Recall it or send another formation.");
        var prevTargetId = selected.TargetId;
        var prevOrder = selected.Order;
        switch (command.Kind)
        {
            case CommandKind.Reinforce:
                OrderReinforcement(selected, command.DestinationId ?? Guid.Empty, now, command.Formation);
                WithdrawFromSieges(selected, now, prevTargetId, prevOrder);
                break;
            case CommandKind.MoveArmy:
                var destination = Point(command.X, command.Y);
                selected = Detach(selected, command.Formation, now);
                selected.Destination = destination; selected.DefendingSiteId = null; selected.SupportedOwnerId = null; selected.CampRadius = null;
                selected.Order = Distance(selected.Position, destination) < .01 ? "Idle" : "Marching"; selected.TargetId = null; selected.ActionSeconds = 0; selected.AttackOrderedAt = 0;
                WithdrawFromSieges(selected, now, prevTargetId, prevOrder);
                break;
            case CommandKind.CampArmy:
                var campSite = Point(command.X, command.Y);
                if (OrderFighters(selected, command.Formation) == 0) throw new GameRuleException("troops", "Fighting troops are required to establish a camp.");
                selected = Detach(selected, command.Formation, now);
                selected.Destination = campSite; selected.DefendingSiteId = null; selected.SupportedOwnerId = null; selected.CampRadius = null;
                selected.Order = "Camping"; selected.TargetId = null; selected.ActionSeconds = 0; selected.AttackOrderedAt = 0;
                selected.CampLoadedOnly = command.LoadedOnly;
                selected.AfterAttack = command.AfterAttack;
                WithdrawFromSieges(selected, now, prevTargetId, prevOrder);
                break;
            case CommandKind.RecallArmy:
                ValidateRetreatAllowed(selected);
                ApplyRetreatLoss(selected, now);
                WithdrawFromCombat(selected, now);
                selected.Destination = home.Village.Position; selected.DefendingSiteId = null; selected.SupportedOwnerId = null; selected.CampRadius = null;
                selected.Order = "Returning"; selected.TargetId = null; selected.ActionSeconds = 0; selected.AttackOrderedAt = 0;
                break;
            case CommandKind.ConfigureSupply:
                ValidateSupply(home, command);
                selected.SetSupply(command.Enabled); selected.SupplyWagons = command.Wagons; selected.Escorts = command.Escorts;
                selected.SupplyVillageId = command.SourceVillageId ?? selected.HomeVillageId;
                selected.NextSupplyAt = now;
                break;
            case CommandKind.CaptureOasis:
            case CommandKind.BesiegeOasis:
            case CommandKind.BurnOasis:
                var oasis = oases.FirstOrDefault(x => x.Id == command.DestinationId) ?? throw new GameRuleException("target", "Oasis not found.");
                if (oasis.BurnedUntil > now) throw new GameRuleException("burned", "This oasis is burned and in ruins.");
                if (command.Kind == CommandKind.BurnOasis && oasis.OwnerId == actor)
                    throw new GameRuleException("target", "You cannot burn your own oasis.");
                if (oasis.OwnerId is { } oasisOwner && oasisOwner != actor && CampAllied(actor, oasisOwner))
                    throw new GameRuleException("ally", "You cannot attack an allied oasis.");
                if (OrderFighters(selected, command.Formation) == 0) throw new GameRuleException("troops", "Fighting troops are required.");
                if (oasis.OwnerId is not null && oasis.OwnerId != actor && now < shieldUntil) throw new GameRuleException("protected", "Wait until the protection shield expires.");
                if(command.Kind==CommandKind.BesiegeOasis&&(oasis.OwnerId is null||oasis.OwnerId==actor))throw new GameRuleException("target","Choose another player's oasis to blockade.");
                selected = Detach(selected, command.Formation, now);
                selected.OasisMode=command.Kind==CommandKind.BesiegeOasis?OasisMode.Blockade:command.Kind==CommandKind.BurnOasis?OasisMode.Burn:OasisMode.Capture;
                selected.TargetId = oasis.Id; selected.DefendingSiteId = null; selected.SupportedOwnerId = null; selected.Destination = oasis.Position; selected.Order = "Occupying"; selected.ActionSeconds = 0; selected.CampRadius = null;
                selected.AttackOrderedAt = now;
                selected.AfterAttack = command.AfterAttack;
                if (prevTargetId != oasis.Id)
                    WithdrawFromSieges(selected, now, prevTargetId, prevOrder);
                else if (prevOrder == "Burning" && selected.OasisMode != OasisMode.Burn
                    && !armies.Any(a => a != selected && !a.Routing && a.Order == "Burning" && a.TargetId == oasis.Id))
                    oasis.BurningSeconds = 0;
                WarnOasisAttack(selected, oasis, now);
                break;
            case CommandKind.InterceptConvoy:
                if (now < shieldUntil) throw new GameRuleException("protected", "Player convoys are protected until the room shield expires.");
                var convoy = convoys.FirstOrDefault(x => x.Id == command.DestinationId && x.OwnerId != actor && !x.InBattle)
                    ?? throw new GameRuleException("target", "Select an enemy convoy that is not already in battle.");
                if (CampAllied(actor, convoy.OwnerId))
                    throw new GameRuleException("ally", "You cannot intercept an allied caravan.");
                if (OrderFighters(selected, command.Formation) == 0) throw new GameRuleException("troops", "Fighting troops are required.");
                selected = Detach(selected, command.Formation, now);
                selected.TargetId = convoy.Id; selected.DefendingSiteId = null; selected.SupportedOwnerId = null; selected.Order = "Intercepting"; selected.ActionSeconds = 0; selected.CampRadius = null;
                selected.AttackOrderedAt = now;
                selected.AfterAttack = command.AfterAttack;
                WithdrawFromSieges(selected, now, prevTargetId, prevOrder);
                Note(convoy.OwnerId, now, "An enemy army is approaching your caravan.", "convoy-attack", targetId: convoy.Id);
                break;
            default: throw new GameRuleException("command", "Unknown map command.");
        }
        return null;
    }

    private static double Move(MapEntity entity, Position destination, double distance)
    {
        var gap = Distance(entity.Position, destination);
        var step = Math.Min(gap, distance);
        if (gap > 0 && step > 0)
        {
            entity.Relocate(new(entity.Position.X + (destination.X - entity.Position.X) * step / gap,
                entity.Position.Y + (destination.Y - entity.Position.Y) * step / gap));
        }
        return step;
    }

    private Army? FindArmy(Guid? id)
    {
        foreach (var army in armies)
            if (army.Id == id) return army;
        return null;
    }

    private Convoy? FindConvoy(Guid? id)
    {
        foreach (var convoy in convoys)
            if (convoy.Id == id) return convoy;
        return null;
    }

    public void Advance(double seconds, double now, double shieldUntil, double duration = 1800)
    {
        AdvanceOasisSieges(now);
        RefreshOasisBonuses();
        AdvanceOasisTransport(now);
        foreach (var army in armies.ToArray())
        {
            if (!armies.Contains(army)) continue;
            var home = villages[army.HomeVillageId];
            if (army.Order == "Returning") army.Destination = home.Village.Position;
            if (army.Order == "Intercepting")
            {
                var target = FindConvoy(army.TargetId);
                if (target is null || now < shieldUntil || target.OwnerId == army.OwnerId || CampAllied(army.OwnerId, target.OwnerId)) { army.Order = "Idle"; army.TargetId = null; army.Destination = army.Position; }
                else army.Destination = target.Position;
            }
            UpdateWarDestination(army);
            var engaged = army.Order is "Battle" or "Sieging" or "Blockading" or "Burning"
                || (army.Order == "Approaching" && villages.GetValueOrDefault(army.TargetId ?? Guid.Empty) is { Ruined: false } targetCity && CityReached(army, targetCity))
                || (army.Order == "Occupying" && FindOasis(army.TargetId) is { } targetOasis && OasisReached(army, targetOasis));
            var blockedReturn = army.Order=="Returning" && home.Besieged && Distance(army.Position,home.Village.Position)<=65;
            var distance = engaged || blockedReturn ? 0 : Move(army, army.Destination, army.Speed * seconds * (army.Routing ? 1.25 : 1));
            var demand = army.Upkeep * seconds;
            var unmet = FeedArmy(army, demand);
            var hungrySeconds = army.Upkeep > 0 ? unmet / army.Upkeep : 0;
            if (hungrySeconds > 0)
            {
                army.StarvationTimer += hungrySeconds;
                if (!army.StarvingNotified)
                {
                    army.StarvingNotified = true;
                    Note(army.OwnerId, now, "An army ran out of food; 2 soldiers every 10 seconds are heading to the hospital.");
                }
                while (army.StarvationTimer >= 10 && army.Troops.Any(t => t.Unit is not SupplyWagon))
                {
                    army.StarvationTimer -= 10;
                    StarveArmyTroops(army, 2, now);
                }
                if (!army.Troops.Any(t => t.Unit is not SupplyWagon))
                {
                    if (Count(army) == 0) { WithdrawFromSieges(army, now, army.TargetId, army.Order); TransferArmyWoundedToGarrison(army.Id, home); armies.Remove(army); continue; }
                    if (army.Order != "Returning" && army.Order != "Battle") { WithdrawFromSieges(army, now, army.TargetId, army.Order); Route(army); }
                }
            }
            else
            {
                army.StarvationTimer = 0;
                army.StarvingNotified = false;
            }
            var arrived = Distance(army.Position, army.Destination) < .01;
            if (arrived && army.Order == "Returning" && !home.Besieged)
            {
                home.Arrive(army.Troops, army.Wheat);
                home.AddResources(army.Loot);
                TransferArmyWoundedToGarrison(army.Id, home);
                armies.Remove(army);
                Note(army.OwnerId, now, "Your expedition returned. Troops, wagons and remaining wheat are home.");
                continue;
            }
            if (arrived && army.Order == "Marching") army.Order = "Idle";
            if (arrived && army.Order == "Camping")
            {
                army.Order = "Camped"; army.CampRadius = CampRadius; army.Destination = army.Position;
                Note(army.OwnerId, now, $"Your camp is established. Hostile armies and caravans within {CampRadius:0} map units will be engaged automatically.");
            }
            if (army.Order is "Reinforcing" or "Guarding" or "Occupying" or "Blockading" or "Burning")
                AdvanceOasisAndReinforcements(army, seconds, now, shieldUntil);
            if (army.Order == "Intercepting"
                && FindConvoy(army.TargetId) is { InBattle: false } targetConvoy
                && (ArmyConvoyCollide(army, targetConvoy) || Distance(army.Position, targetConvoy.Position) < 12))
            {
                StartConvoyBattle(army, targetConvoy, now);
            }
            else if (army.Order == "Intercepting") army.ActionSeconds = 0;
            Supply(army, now);
        }
        AdvanceMerges(now);
        AdvanceWarfare(seconds, now, shieldUntil, duration);
        AdvanceOasisSieges(now);
        foreach (var convoy in convoys.ToArray())
        {
            convoy.WheatCargo = Math.Max(0, convoy.WheatCargo - convoy.Troops.Sum(x => x.Count * x.Unit.WheatUpkeep) / 60 * seconds);
            if (convoy.InBattle) continue;
            if (convoy.Kind == ConvoyKind.Oasis) { AdvanceOasisConvoy(convoy, seconds, now); continue; }
            if (convoy.Kind is ConvoyKind.Trade or ConvoyKind.Shipment) { AdvanceVillageDelivery(convoy, seconds, now); continue; }
            var home = villages[convoy.SourceVillageId];
            var target = FindArmy(convoy.TargetArmyId);
            if (target is null || target.Order == "Returning" || OasisFoodSource(target) is not null) convoy.Returning = true;
            var destination = convoy.Returning ? ConvoyCityDestination(convoy,home) : target!.Position;
            Move(convoy, destination, convoy.Speed * seconds);
            if (Distance(convoy.Position, destination) > 3) continue;
            if (!convoy.Returning && target is not null)
            {
                var returnTravel = Distance(convoy.Position, ConvoyCityDestination(convoy, home)) / convoy.Speed;
                var returnUpkeep = convoy.Troops.Sum(x => x.Count * x.Unit.WheatUpkeep) / 60;
                var returnProvisions = Math.Ceiling(returnUpkeep * (returnTravel + 45));
                var availableToGive = Math.Max(0, convoy.WheatCargo - returnProvisions);

                var spaceForFood = Math.Max(0, target.Capacity - target.Wheat - target.Loot.Total);
                var delivered = Math.Min(availableToGive, spaceForFood);
                if (delivered > 0)
                {
                    target.Wheat += delivered;
                    convoy.WheatCargo -= delivered;
                }

                // Reserve enough wheat on the army as provisions before loading excess resources for the village.
                var keepFoodTarget = DesiredArmyProvisions(target, returnTravel);
                if (target.Wheat < keepFoodTarget && target.Loot.Wheat > 0)
                {
                    var reserveWheat = Math.Min(target.Loot.Wheat, (long)Math.Ceiling(keepFoodTarget - target.Wheat));
                    target.Loot -= new Resources(0, 0, 0, reserveWheat);
                    target.Wheat += reserveWheat;
                }

                var convoyCapacity = convoy.Troops.Sum(x => (double)x.Count * x.Unit.CarryCapacity);
                var convoySpace = Math.Max(0, convoyCapacity - convoy.WheatCargo - convoy.Cargo.Total);
                if (target.Loot.Total > 0 && convoySpace > 0)
                {
                    var lootFraction = Math.Min(1.0, convoySpace / (double)target.Loot.Total);
                    var lootTaken = convoySpace >= target.Loot.Total ? target.Loot : target.Loot.Fraction(lootFraction);
                    target.Loot -= lootTaken;
                    convoy.Cargo += lootTaken;
                    var fromCamp = target.CampRadius is not null || target.Order is "Camped" or "Camping";
                    Note(convoy.OwnerId, now, fromCamp
                        ? $"Collection wagon gathered {ResourceText(lootTaken)} from your camp and is returning to the village."
                        : $"Collection wagon gathered {ResourceText(lootTaken)} from your army and is returning to the village.", "camp-loot", targetId: target.Id);
                }
                else if (delivered > 0)
                {
                    Note(convoy.OwnerId, now, $"Supply delivered: {Math.Floor(delivered)} wheat. The convoy is returning.");
                }

                convoy.Returning = true;
            }
            else
            {
                if (home.Besieged) continue;
                if (convoy.Cargo.Total > 0)
                {
                    home.ReceiveCargo(convoy.Cargo);
                    Note(convoy.OwnerId, now, $"Convoy safely returned with camp cargo: {ResourceText(convoy.Cargo)}.", "camp-loot-delivered", targetId: home.Village.Id);
                    convoy.Cargo = new();
                }
                home.Arrive(convoy.Troops, convoy.WheatCargo);
                convoys.Remove(convoy);
            }
        }
    }
    private static double DesiredArmyProvisions(Army army, double travelSeconds) =>
        Math.Min(army.Capacity, Math.Ceiling(army.Upkeep * Math.Max(300, 2 * travelSeconds + 180)));

    private void Supply(Army army, double now)
    {
        if(OasisFoodSource(army) is not null){army.SupplyStatus="Supplied by oasis wheat";return;}
        if (army.Order == "Returning") { army.SupplyStatus = "Returning home"; return; }
        foreach (var convoy in convoys)
            if (convoy.TargetArmyId == army.Id && !convoy.Returning) { army.SupplyStatus = "Convoy in transit"; return; }
        if (now < army.NextSupplyAt) return;
        var home = villages[army.SupplyVillageId];
        if (home.Besieged) { army.SupplyStatus = "Source village blockaded"; return; }
        if (home.Relocating) { army.SupplyStatus = "Village relocating"; return; }
        var wagonId = home.Wagon.UnitId;
        var escortId = home.Infantry.UnitId;
        var speed = home.Wagon.Stats.Speed;
        if (army.Escorts > 0) speed = Math.Min(speed, home.Infantry.Stats.Speed);
        var travel = Distance(home.Village.Position, army.Position) / speed;

        var desiredFood = DesiredArmyProvisions(army, travel);
        var reserveFromLootWheat = army.Wheat < desiredFood ? Math.Min(army.Loot.Wheat, (long)Math.Ceiling(desiredFood - army.Wheat)) : 0L;
        var collectibleLoot = army.Loot - new Resources(0, 0, 0, reserveFromLootWheat);
        var isCamp = army.CampRadius is not null || army.Order is "Camped" or "Camping";
        var campFull = isCamp && army.Loot.Total > 0 && (army.LootSpace <= 50 || (army.Capacity > 0 && (army.TotalWheat + army.Loot.Wood + army.Loot.Iron + army.Loot.Stone) >= army.Capacity * 0.9));
        var overThreshold = army.Order != "Battle" && army.Loot.Total >= 2000 && collectibleLoot.Total > 0;
        var lootFull = overThreshold || campFull;
        var needsFood = army.TotalWheat <= army.Upkeep * (travel + 100);

        if (!army.AutoSupplyEnabled && !lootFull) { army.SupplyStatus = "Manual supply"; return; }
        if (!needsFood && !lootFull) { army.SupplyStatus = "Well supplied"; return; }

        var wagonCapacity = home.Wagon.Stats.CarryCapacity;
        var foodWagons = Math.Clamp((int)Math.Ceiling(desiredFood / wagonCapacity), 1, 20);
        var lootWagons = lootFull ? (int)Math.Max(1, Math.Ceiling(Math.Max(1, collectibleLoot.Total) / (double)wagonCapacity)) : 0;
        var wagonsNeeded = army.SupplyWagons == 0 ? Math.Max(foodWagons, lootWagons) : Math.Max(army.SupplyWagons, lootWagons);

        var availWagons = home.Available(wagonId);
        if (availWagons < 1) { army.SupplyStatus = "Waiting for wagons"; army.NextSupplyAt = now + 5; return; }
        if (army.Escorts > 0 && home.Available(escortId) < army.Escorts)
        { army.SupplyStatus = "Waiting for escorts"; army.NextSupplyAt = now + 5; return; }

        var count = Math.Min(wagonsNeeded, availWagons);
        var escortUpkeep = army.Escorts * home.Infantry.Stats.WheatUpkeep / 60;
        var wagonUpkeep = home.Wagon.Stats.WheatUpkeep / 60;
        var convoyTripProvisions = (long)Math.Ceiling((escortUpkeep + count * wagonUpkeep) * (2 * travel + 60));

        var wheatToDeliver = needsFood ? (long)Math.Floor(Math.Min(desiredFood, Math.Max(0.0, Math.Min(count * wagonCapacity - convoyTripProvisions, (double)(home.Resources.Wheat - convoyTripProvisions))))) : 0L;
        var cargo = Math.Min(convoyTripProvisions + wheatToDeliver, home.Resources.Wheat);

        if (cargo < 1 || (!lootFull && wheatToDeliver < 1)) { army.SupplyStatus = "Waiting for wheat"; army.NextSupplyAt = now + 5; return; }

        var requested = new Dictionary<string, int> { [wagonId] = count };
        if (army.Escorts > 0) requested[escortId] = army.Escorts;
        var troops = home.Depart(requested, cargo);
        convoys.Add(new(army.OwnerId, home.Village.Position, home.Village.Id, army.Id, troops, cargo));
        army.NextSupplyAt = now + 10; army.SupplyStatus = "Convoy in transit";
        if (lootFull && !needsFood)
            Note(army.OwnerId, now, $"A collection wagon departed to retrieve loot from your camp ({count} wagon(s)).", "camp-loot", targetId: army.Id);
        else
            Note(army.OwnerId, now, $"A supply convoy departed with {count} wagon(s) and {army.Escorts} escorts.");
    }

    private static long ResourceOf(Resources r, ResourceType t) => t switch
    {
        ResourceType.Wood => r.Wood, ResourceType.Iron => r.Iron,
        ResourceType.Stone => r.Stone, ResourceType.Wheat => r.Wheat, _ => 0
    };

    private Warzone.AI.Core.UtilityV2BotAgent? standaloneAgent;
    private Warzone.AI.Spatial.WorldIntelCache? standaloneIntelCache;
    private Dictionary<Guid, Warzone.AI.Core.BotBlackboard>? standaloneBlackboards;

    internal void BotAct(Guid actor, IGameCommands commands, BotPersonality personality = BotPersonality.Economic, BotDifficulty difficulty = BotDifficulty.Normal, double resourceSpeed = 1)
    {
        var primary = Primary(actor);
        if (primary is null) return;
        standaloneAgent ??= new Warzone.AI.Core.UtilityV2BotAgent();
        standaloneIntelCache ??= new Warzone.AI.Spatial.WorldIntelCache();
        standaloneBlackboards ??= [];
        if (!standaloneBlackboards.TryGetValue(actor, out var board))
        {
            board = new Warzone.AI.Core.BotBlackboard(actor);
            standaloneBlackboards[actor] = board;
        }
        var players = new Dictionary<Guid, RoomPlayer>();
        foreach (var v in villages.Values)
        {
            if (players.ContainsKey(v.Village.OwnerId)) continue;
            var ownerId = v.Village.OwnerId;
            var isActor = ownerId == actor;
            var isHuman = humanOwners.Contains(ownerId);
            players[ownerId] = new RoomPlayer(
                ownerId,
                isHuman ? "Player" : "Bot",
                v.Village.Tribe,
                "#2563eb",
                isHuman ? null : (isActor ? personality : BotPersonality.Economic),
                isActor ? difficulty : null)
            {
                Economy = Primary(ownerId),
                Ready = true
            };
        }
        var readContext = new Warzone.AI.Adapters.StandaloneWorldReadContext(this, resourceSpeed, difficulty, players);
        standaloneIntelCache.EnsureFresh(readContext);
        var turn = new Warzone.AI.Core.BotTurnContext(readContext, commands, players[actor], difficulty, warTime, standaloneIntelCache, board);
        standaloneAgent.Act(in turn);
    }

    private static bool IsScoutOnly(Army army) =>
        army.Order == "Scouting" || (army.Troops.Any(t => t.Unit.Definition.Role == UnitRole.Scout)
            && army.Troops.Where(t => t.Unit is not SupplyWagon).All(t => t.Unit.Definition.Role == UnitRole.Scout));

    private bool CanInspect(Guid viewer, Guid ownerId) => ownerId == viewer || CampAllied(viewer, ownerId);

    public WorldSnapshot Snapshot(Guid viewer, bool omniscient = false, Func<Guid, Guid, string?>? armyMissionLookup = null) => new(
        armies.Where(x => (omniscient || !(x.Order == "Guarding" && x.DefendingSiteId is { } siteId && (oases.Any(o => o.Id == siteId) || villages.ContainsKey(siteId)) && x.OwnerId != viewer && x.SupportedOwnerId != viewer))
                && (omniscient || CanInspect(viewer, x.OwnerId) || !IsScoutOnly(x)))
            .Select(x => {
                var allied = omniscient || CanInspect(viewer, x.OwnerId);
                return new ArmySnapshot(x.Id, x.OwnerId, x.HomeVillageId, x.Position, x.Destination, x.Order,
                x.Troops.Where(t => t.Unit is not SupplyWagon && (allied || t.Unit.Definition.Role != UnitRole.Scout)).Sum(t => t.Count), WagonCount(x.Troops), x.Speed,
                allied ? x.TotalWheat : null, x.Capacity,
                x.AutoSupplyEnabled, allied ? x.SupplyWagons : 0, allied ? x.Escorts : 0,
                allied ? x.SupplyStatus : null, x.TargetId, x.ActionSeconds, x.SupplyVillageId,
                allied ? x.Loot : null, allied || x.SupportedOwnerId == viewer || IsScoutedBy(viewer, x.Id) ? x.Troops.ToDictionary(t => t.Unit.UnitId, t => t.Count) : null, x.AfterAttack, villages[x.HomeVillageId].Village.Tribe, x.DefendingSiteId, x.SupportedOwnerId,
                x.Troops.Where(t => t.Count > 0 && (allied || t.Unit.Definition.Role != UnitRole.Scout)).ToDictionary(t => t.Unit.UnitId, t => (int)Math.Ceiling(t.Count / 10.0)), x.CampRadius,
                allied ? LiveArmyWounded(x.Id) : 0, allied ? x.DeadCount : 0, allied ? x.FledCount : 0,
                !allied && TryScoutExpiry(viewer, x.Id, out var scoutUntil) ? scoutUntil : null,
                allied ? x.Objective : null,
                omniscient && armyMissionLookup is not null ? armyMissionLookup(x.OwnerId, x.Id) : null);
            }).ToArray(),
        convoys.Select(x => {
            var alliedConvoy = omniscient || CanInspect(viewer, x.OwnerId) || (x.RecipientId is { } rec && CanInspect(viewer, rec));
            return new ConvoySnapshot(x.Id, x.OwnerId, x.TargetArmyId, x.Position,
                ConvoyDestination(x),
                x.Returning, WagonCount(x.Troops), x.Troops.Where(t => t.Unit is not SupplyWagon).Sum(t => t.Count),
                alliedConvoy ? x.WheatCargo : null, x.Speed, x.Kind, x.InBattle, alliedConvoy ? x.Cargo : null, x.RecipientId);
        }).ToArray(),
        oases.Select(x => OasisView(x, viewer, omniscient)).ToArray(),
        notices.Where(x => omniscient || x.Owner == viewer).Select(x => x.Notice).ToArray(), WarfareSnapshot(viewer),
        armies.Where(x => !omniscient && x.OwnerId != viewer && (x.Order == "Approaching" && villages.GetValueOrDefault(x.TargetId ?? Guid.Empty)?.Village.OwnerId == viewer
            || x.Order == "Attacking" && armies.Any(a => a.Id == x.TargetId && a.OwnerId == viewer)))
            .Select(x => {
                double gap;
                if (x.Order == "Approaching")
                {
                    var threatCity = villages.GetValueOrDefault(x.TargetId ?? Guid.Empty);
                    gap = threatCity is null ? 40.0 : CityReached(x, threatCity) ? Distance(x.Position, x.Destination) : CityContactGap(x, threatCity);
                }
                else
                {
                    var targetArmy = armies.FirstOrDefault(a => a.Id == x.TargetId && a.OwnerId == viewer);
                    gap = targetArmy is null ? 16.0 : ArmiesCollide(x, targetArmy) ? Distance(x.Position, x.Destination) : SelectionContactGap(x, targetArmy);
                }
                return new IncomingThreat(x.Id, x.OwnerId, x.TargetId!.Value, warTime + Math.Max(0, Distance(x.Position, x.Destination) - gap)
                    / Math.Max(.1, x.Speed));
            }).ToArray(), Muster(viewer),
        reports.Where(r => omniscient || r.Attacker == viewer || r.Defender == viewer || r.Forces.Any(f => f.Army.OwnerId == viewer)).OrderByDescending(r => r.Status == "Active").ThenByDescending(r => r.UpdatedAt).Take(Math.Max(40, reports.Count(r => r.Status == "Active"))).Select(r => r.Snapshot(omniscient ? null : viewer)).ToArray(), regions, MarketSnapshot(), importantAlerts.Where(a => omniscient || a.Owner == viewer).Select(a => a.Notice).ToArray(), OasisSiegeViews(),
        villages.Values.Where(v => (omniscient || v.Village.OwnerId == viewer) && !v.Ruined).ToDictionary(v => v.Village.Id, v => (IReadOnlyDictionary<string, int>)v.Garrison().ToDictionary(t => t.Unit.UnitId, t => t.Count)));
    private void CompleteAttack(Army army)
    {
        army.DefendingSiteId = null; army.SupportedOwnerId = null; army.AttackOrderedAt = 0; army.CampRadius = null;
        army.TargetId = null;
        army.Order = army.AfterAttack == AfterAttack.Return ? "Returning" : "Idle";
        army.Destination = army.AfterAttack == AfterAttack.Return ? villages[army.HomeVillageId].Village.Position : army.Position;
    }

    private void ApplyDisbandTroops(Guid actor, GameCommand command, double now)
    {
        var requested = command.Formation is null
            ? new Dictionary<string, int> { [command.UnitId ?? ""] = command.Quantity }
            : new Dictionary<string, int>(command.Formation);
        if (requested.Count is < 1 or > 70 || requested.Any(x => x.Value is < 1 or > 100000 || !GameCatalog.Units.ContainsKey(x.Key)))
            throw new GameRuleException("unit", "Choose valid troop counts to disband.");

        if (villages.TryGetValue(command.TargetId, out var village))
        {
            if (village.Village.OwnerId != actor || village.Ruined)
                throw new GameRuleException("not_owned", "Disband troops from your own active village.");
            if (village.Besieged)
                throw new GameRuleException("siege", "Cannot disband garrison while the village is under siege.");
            var count = village.Disband(requested);
            Note(actor, now, $"Disbanded {count} garrison troops to reduce wheat upkeep.");
            return;
        }

        var army = Owned(actor, command.TargetId);
        if (Engaged(army) || oasisSieges.Any(s => s.Status == "Active" && s.Attackers.Contains(army)) || army.Order is "Battle" or "Sieging" or "Returning")
            throw new GameRuleException("engaged", "Cannot disband troops from an army that is engaged in combat or returning.");

        var stackCounts = army.Troops.ToDictionary(t => t.Unit.UnitId, t => t.Count);
        foreach (var (id, qty) in requested)
        {
            if (stackCounts.GetValueOrDefault(id) < qty)
                throw new GameRuleException("troops", "Not enough available troops of that type in this army.");
        }

        var surviving = new List<TroopStack>();
        foreach (var t in army.Troops)
        {
            var cut = requested.GetValueOrDefault(t.Unit.UnitId);
            if (t.Count > cut) surviving.Add(new(t.Unit, t.Count - cut));
        }

        var disbanded = requested.Values.Sum();
        var wagonsBefore = RoleCount(army, UnitRole.Wagon);
        villages[army.HomeVillageId].LoseDeployed(disbanded);
        FinalizeArmyDamage(army, surviving, disbanded, wagonsBefore);

        if (surviving.Count == 0)
        {
            WithdrawFromSieges(army, now, army.TargetId, army.Order);
            TransferArmyWoundedToGarrison(army.Id, villages[army.HomeVillageId]);
            armies.Remove(army);
        }
        else if (Fighters(army) == 0 && army.Order is "Burning" or "Occupying" or "Blockading" or "Capturing" or "Attacking" or "Approaching" or "Intercepting")
        {
            WithdrawFromSieges(army, now, army.TargetId, army.Order);
            Route(army);
        }

        Note(actor, now, surviving.Count == 0
            ? $"Disbanded all {disbanded} units from the army."
            : $"Disbanded {disbanded} units from the army.");
    }

    private void ApplyMergeArmies(Guid actor, GameCommand command, double now)
    {
        if (villages.TryGetValue(command.TargetId, out var destVillage) && destVillage.Village.OwnerId == actor && !destVillage.Ruined)
        {
            var memberIds = (command.TargetIds ?? []).Where(id => id != Guid.Empty).Distinct().ToArray();
            if (memberIds.Length == 0)
                throw new GameRuleException("target", "Select at least one field army to merge into the village garrison.");
            var candidates = memberIds.Select(id => Owned(actor, id)).ToArray();
            foreach (var candidate in candidates)
            {
                if (Engaged(candidate) || candidate.Order is "Battle" or "Sieging" or "Returning")
                    throw new GameRuleException("engaged", "Cannot merge an army that is engaged in combat or already returning.");
            }
            var vGroupId = Guid.NewGuid();
            foreach (var candidate in candidates)
            {
                var prevTargetId = candidate.TargetId;
                var prevOrder = candidate.Order;
                candidate.MergeGroupId = vGroupId;
                candidate.MergeVillageId = destVillage.Village.Id;
                candidate.Order = "Merging";
                candidate.TargetId = destVillage.Village.Id;
                candidate.DefendingSiteId = null;
                candidate.SupportedOwnerId = null;
                candidate.CampRadius = null;
                candidate.ActionSeconds = 0;
                candidate.AttackOrderedAt = 0;
                candidate.Destination = destVillage.Village.Position;
                WithdrawFromSieges(candidate, now, prevTargetId, prevOrder);
            }
            AdvanceMerges(now);
            var stillMarching = candidates.Any(c => armies.Contains(c));
            Note(actor, now, stillMarching
                ? "Your armies are marching to merge into the village garrison."
                : "Your armies have merged into the village garrison.");
            return;
        }

        var orderedIds = new List<Guid> { command.TargetId };
        if (command.TargetIds is not null)
        {
            foreach (var id in command.TargetIds)
                if (id != Guid.Empty && !orderedIds.Contains(id)) orderedIds.Add(id);
        }
        var selectedArmies = orderedIds.Select(id => Owned(actor, id)).ToArray();
        if (selectedArmies.Length < 2)
            throw new GameRuleException("target", "Select at least two armies to merge.");
        foreach (var candidate in selectedArmies)
        {
            if (Engaged(candidate) || candidate.Order is "Battle" or "Sieging" or "Returning")
                throw new GameRuleException("engaged", "Cannot merge an army that is engaged in combat or returning.");
        }

        var guardedSites = selectedArmies
            .Where(a => a.Order == "Guarding" && a.DefendingSiteId is not null)
            .Select(a => a.DefendingSiteId!.Value)
            .Distinct()
            .ToArray();
        Position meetingPoint;
        Guid? anchorSiteId = null;
        if (guardedSites.Length == 1)
        {
            try
            {
                meetingPoint = DefenseSite(guardedSites[0]).Position;
                anchorSiteId = guardedSites[0];
            }
            catch (GameRuleException)
            {
                meetingPoint = Point(
                    selectedArmies.Average(a => a.Position.X),
                    selectedArmies.Average(a => a.Position.Y));
            }
        }
        else
        {
            meetingPoint = Point(
                selectedArmies.Average(a => a.Position.X),
                selectedArmies.Average(a => a.Position.Y));
        }

        var groupId = Guid.NewGuid();
        foreach (var candidate in selectedArmies)
        {
            candidate.MergeGroupId = groupId;
            candidate.MergeVillageId = null;
            if (anchorSiteId is { } siteId && candidate.Order == "Guarding" && candidate.DefendingSiteId == siteId)
            {
                candidate.Destination = meetingPoint;
                continue;
            }
            var prevTargetId = candidate.TargetId;
            var prevOrder = candidate.Order;
            candidate.Order = "Merging";
            candidate.Destination = meetingPoint;
            candidate.TargetId = null;
            candidate.DefendingSiteId = null;
            candidate.SupportedOwnerId = null;
            candidate.CampRadius = null;
            candidate.ActionSeconds = 0;
            candidate.AttackOrderedAt = 0;
            WithdrawFromSieges(candidate, now, prevTargetId, prevOrder);
        }

        var beforeCount = armies.Count;
        AdvanceMerges(now);
        if (armies.Count < beforeCount && selectedArmies.Count(a => armies.Contains(a)) <= 1)
            return;
        Note(actor, now, "Your armies are marching toward each other to merge.");
    }

    private void AdvanceMerges(double now)
    {
        foreach (var army in armies)
        {
            if (army.Order is not ("Merging" or "Guarding"))
            {
                army.MergeGroupId = null;
                army.MergeVillageId = null;
            }
        }

        foreach (var army in armies.Where(a => a.Order == "Merging" && a.MergeVillageId is not null).ToArray())
        {
            var destId = army.MergeVillageId!.Value;
            if (!villages.TryGetValue(destId, out var destVillage) || destVillage.Ruined || destVillage.Village.OwnerId != army.OwnerId)
            {
                army.MergeGroupId = null;
                army.MergeVillageId = null;
                army.Order = "Idle";
                army.TargetId = null;
                army.Destination = army.Position;
                continue;
            }
            army.Destination = destVillage.Village.Position;
            if (!destVillage.Besieged && Distance(army.Position, destVillage.Village.Position) <= 8)
            {
                if (army.HomeVillageId != destVillage.Village.Id)
                    villages[army.HomeVillageId].Rebase(destVillage, Count(army));
                destVillage.Arrive(army.Troops, army.Wheat);
                destVillage.AddResources(army.Loot);
                TransferArmyWoundedToGarrison(army.Id, destVillage);
                armies.Remove(army);
                Note(army.OwnerId, now, "Your expedition merged into the village garrison.");
            }
        }

        var fieldGroups = armies
            .Where(a => a.MergeGroupId is not null && a.MergeVillageId is null && a.Order is "Merging" or "Guarding")
            .GroupBy(a => a.MergeGroupId!.Value)
            .ToArray();

        foreach (var group in fieldGroups)
        {
            var members = group.ToList();
            if (members.FirstOrDefault(m => m.Order == "Guarding" && m.DefendingSiteId is not null) is { DefendingSiteId: { } guardSiteId })
            {
                try
                {
                    var guardPos = DefenseSite(guardSiteId).Position;
                    foreach (var m in members.Where(m => m.Order == "Merging"))
                        m.Destination = guardPos;
                }
                catch (GameRuleException) { }
            }
            var mergedAny = false;
            var keepMerging = true;
            while (keepMerging && members.Count > 1)
            {
                keepMerging = false;
                for (var i = 0; i < members.Count && !keepMerging; i++)
                {
                    for (var j = i + 1; j < members.Count; j++)
                    {
                        var a = members[i];
                        var b = members[j];
                        var sameSite = a.DefendingSiteId is not null && a.DefendingSiteId == b.DefendingSiteId;
                        if (Distance(a.Position, b.Position) <= 8 || (sameSite && Distance(a.Position, b.Position) <= 16))
                        {
                            var survivor = (b.Order == "Guarding" && a.Order != "Guarding")
                                || (a.Order == b.Order && Count(b) > Count(a)) ? b : a;
                            var absorbed = survivor == a ? b : a;
                            AbsorbIntoArmy(survivor, absorbed);
                            members.Remove(absorbed);
                            armies.Remove(absorbed);
                            mergedAny = true;
                            keepMerging = true;
                            break;
                        }
                    }
                }
            }

            if (members.Count == 1)
            {
                var sole = members[0];
                sole.MergeGroupId = null;
                sole.MergeVillageId = null;
                if (sole.DefendingSiteId is { } siteId)
                {
                    try
                    {
                        var site = DefenseSite(siteId);
                        sole.Order = "Guarding";
                        sole.TargetId = siteId;
                        sole.Destination = site.Position;
                    }
                    catch (GameRuleException)
                    {
                        sole.Order = "Idle";
                        sole.TargetId = null;
                        sole.DefendingSiteId = null;
                        sole.SupportedOwnerId = null;
                        sole.Destination = sole.Position;
                    }
                }
                else
                {
                    sole.Order = "Idle";
                    sole.TargetId = null;
                    sole.Destination = sole.Position;
                }
                if (mergedAny)
                    Note(sole.OwnerId, now, "Armies merged into a single force.");
            }
        }
    }

    private void StarveArmyTroops(Army army, int targetLosses, double now)
    {
        if (targetLosses <= 0) return;
        var home = villages[army.HomeVillageId];
        var stats = statistics[army.OwnerId];
        var ordered = army.Troops.OrderBy(t => t.Unit is SupplyWagon ? 2 : t.Unit is SiegeEngine ? 1 : 0).ToArray();
        var remaining = targetLosses;
        var survivors = new List<TroopStack>();
        foreach (var stack in ordered)
        {
            var lost = stack.Unit is SupplyWagon ? 0 : Math.Min(remaining, stack.Count);
            if (lost > 0)
            {
                remaining -= lost;
                home.LoseDeployed(lost);
                stats.Wounded += lost;
                army.WoundedCount += lost;
                home.AdmitWounded(stack.Unit.UnitId, lost, now + 60 + Distance(army.Position, home.Village.Position) / stack.Unit.Speed, army.Id);
            }
            if (stack.Count > lost) survivors.Add(new(stack.Unit, stack.Count - lost));
        }
        army.Troops = survivors.AsReadOnly();
        army.Wheat = Math.Min(army.Wheat, army.Capacity);
        var remainingCargo = Math.Max(0, army.Capacity - army.Wheat);
        if (army.Loot.Total > remainingCargo) army.Loot = army.Loot.Fraction(remainingCargo / Math.Max(1, army.Loot.Total));
    }

    private void AbsorbIntoArmy(Army survivor, Army absorbed)
    {
        var absCount = Count(absorbed);
        if (absorbed.HomeVillageId != survivor.HomeVillageId)
            villages[absorbed.HomeVillageId].Rebase(villages[survivor.HomeVillageId], absCount);

        var combined = new Dictionary<string, (BaseUnit Unit, int Count)>();
        foreach (var stack in survivor.Troops.Concat(absorbed.Troops))
        {
            combined[stack.Unit.UnitId] = combined.TryGetValue(stack.Unit.UnitId, out var existing)
                ? (existing.Unit, existing.Count + stack.Count)
                : (stack.Unit, stack.Count);
        }

        survivor.Troops = Array.AsReadOnly(combined.Values.Select(x => new TroopStack(x.Unit, x.Count)).ToArray());
        survivor.Wheat = Math.Min(survivor.Capacity, survivor.Wheat + absorbed.Wheat);
        survivor.Loot = survivor.Loot + absorbed.Loot;
        survivor.StarvationTimer = Math.Max(survivor.StarvationTimer, absorbed.StarvationTimer);
        survivor.WoundedCount += absorbed.WoundedCount;
        survivor.DeadCount += absorbed.DeadCount;
        survivor.FledCount += absorbed.FledCount;
        var survivorHome = villages[survivor.HomeVillageId];
        foreach (var v in villages.Values)
        {
            var moved = v.ExtractArmyWounded(absorbed.Id);
            if (moved.Count > 0)
                survivorHome.AddWoundedBatches(moved.Select(b => b with { ArmyId = survivor.Id }));
        }
        if (absorbed.AutoSupplyEnabled) survivor.SetSupply(true);
        survivor.SupplyWagons = Math.Clamp(Math.Max(survivor.SupplyWagons, absorbed.SupplyWagons), 0, 20);
        survivor.Escorts = Math.Clamp(Math.Max(survivor.Escorts, absorbed.Escorts), 0, 100);
        if (survivor.DefendingSiteId is null && absorbed.DefendingSiteId is not null)
        {
            survivor.DefendingSiteId = absorbed.DefendingSiteId;
            survivor.SupportedOwnerId = absorbed.SupportedOwnerId;
        }
    }
}
