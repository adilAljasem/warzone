namespace Warzone;

public sealed record SettlementSnapshot(Guid Id, Guid OwnerId, TribeType Tribe, Position Position, int Level, bool Ruined,
    bool Besieged, double RelocateIn, BiomeType Biome, double SmokeSeconds = 0, Position? RelocateTarget = null);
public sealed record RankSnapshot(Guid PlayerId, long Score, double CastleSeconds, int Settlements, int Kills, int Dead, int Wounded, int Fled, bool Eliminated);
public sealed record CastleSnapshot(Guid Id, Position Position, bool Active, Guid? ControllerId, Guid? ClaimantId, double CaptureProgress, bool Contested);
public sealed record WarfareSnapshot(SettlementSnapshot[] Settlements, BattleSnapshot[] Battles, SiegeSnapshot[] Sieges, CastleSnapshot Castle, RankSnapshot[] Rankings);
public sealed record MatchResult(string Reason, Guid[] WinnerIds, RankSnapshot[] Rankings);
internal sealed class WarStatistics
{
    public int Dead; public int Wounded; public int Fled; public int Kills; public int LossSequence;
    public double CastleSeconds;
}
internal sealed class CentralCastle() : MapEntity(Guid.NewGuid(), new(LogisticsWorld.MapCenter, LogisticsWorld.MapCenter))
{
    public bool Active; public Guid? Controller; public Guid? Claimant; public double Progress; public bool Contested;
}

public sealed partial class LogisticsWorld
{
    private readonly Dictionary<Guid, WarStatistics> statistics = [];
    private readonly CentralCastle castle = new();
    private bool castleAwakenedAnnounced;
    private double warTime, protectionUntil, matchDuration = 1800, castleUnlockSeconds = 1800;
    public const double NomadRelocationSpeed = 10;
    public const double NomadRelocationCooldownSeconds = 900;
    public static readonly Resources NomadRelocationCost = new(4000, 4000, 4000, 4000);
    public const double NomadRelocationVillageSpacing = 350;
    public const double NomadRelocationCastleSpacing = 250;
    public const double NomadRelocationOasisSpacing = 150;
    private void InitializeWarfare() { foreach (var owner in economies.Keys) statistics[owner] = new(); }
    private void RegisterLoss(Army force, BaseUnit unit, int count, double now, Guid enemy, bool deployed)
    {
        if (count <= 0) return;
        var home = villages[force.HomeVillageId];
        if (deployed) home.LoseDeployed(count);
        if (unit is SupplyWagon or SiegeEngine) { force.DeadCount += count; ReportLosses(force, unit, 0, 0, 0, count, deployed); return; }
        var stats = statistics[force.OwnerId];
        var woundedCount = 0; var deadCount = 0; var fledCount = 0;
        for (var i = 0; i < count; i++)
        {
            var category = stats.LossSequence++ % 10;
            if (category < 6) { woundedCount++; stats.Wounded++; }
            else if (category < 9) { stats.Dead++; deadCount++; if (enemy != force.OwnerId) statistics[enemy].Kills++; }
            else { stats.Fled++; fledCount++; }
        }
        force.WoundedCount += woundedCount; force.DeadCount += deadCount; force.FledCount += fledCount;
        ReportLosses(force, unit, deadCount, woundedCount, fledCount, 0, deployed);
        home.AdmitWounded(unit.UnitId, woundedCount, now + 60 + Distance(force.Position, home.Village.Position) / unit.Speed, deployed ? force.Id : null);
    }
    private int LiveArmyWounded(Guid armyId) => villages.Values.Sum(v => v.WoundedForArmy(armyId));
    private void TransferArmyWoundedToGarrison(Guid armyId, VillageEconomy targetVillage)
    {
        foreach (var v in villages.Values)
        {
            var moved = v.ExtractArmyWounded(armyId);
            if (moved.Count > 0)
                targetVillage.AddWoundedBatches(moved.Select(b => b with { ArmyId = null }));
        }
    }
    private void KillWoundedOfDeadArmy(Army force, Guid killerOwner)
    {
        var totalKilledByUnit = new Dictionary<string, int>();
        foreach (var v in villages.Values)
        {
            foreach (var (unitId, count) in v.KillArmyWounded(force.Id))
                totalKilledByUnit[unitId] = totalKilledByUnit.GetValueOrDefault(unitId) + count;
        }
        var totalKilled = totalKilledByUnit.Values.Sum();
        if (totalKilled <= 0) return;
        force.DeadCount += totalKilled;
        if (statistics.TryGetValue(force.OwnerId, out var stats))
        {
            stats.Wounded = Math.Max(0, stats.Wounded - totalKilled);
            stats.Dead += totalKilled;
        }
        if (killerOwner != Guid.Empty && killerOwner != force.OwnerId && statistics.TryGetValue(killerOwner, out var killerStats))
            killerStats.Kills += totalKilled;
        ConvertReportWoundedToDead(force, totalKilledByUnit);
    }
    private static void TakeLoot(Army army, Resources loot)
    {
        if (loot.Total == 0) return;
        var space = army.LootSpace;
        if (space <= 0) return;
        army.Loot += space >= loot.Total ? loot : loot.Fraction(space / (double)loot.Total);
    }
    private bool ApplyPolitics(Guid actor, GameCommand command, double now)
    {
        if (command.Kind == CommandKind.CaptureCastle)
        {
            if (!castle.Active) throw new GameRuleException("castle", $"The central castle opens at {Math.Round(castleUnlockSeconds / 60)} minutes.");
            var army = Owned(actor, command.TargetId);
            if (Engaged(army)) throw new GameRuleException("engaged", "This army cannot take castle orders now.");
            if (OrderFighters(army, command.Formation) == 0) throw new GameRuleException("troops", "Fighting troops are required to claim the castle.");
            army = Detach(army, command.Formation, now);
            army.DefendingSiteId = null; army.SupportedOwnerId = null; army.CampRadius = null;
            army.TargetId = castle.Id; army.Destination = castle.Position; army.Order = "Capturing"; return true;
        }
        if (command.Kind == CommandKind.RelocateVillage)
        {
            var city = EconomyTarget(actor, command.TargetId);
            if (!GameCatalog.Tribes[city.Village.Tribe].Bonuses.CanRelocate) throw new GameRuleException("tribe", "Only nomad settlements can relocate.");
            var underThreatBattle = armies.Any(a => a.DefendingSiteId == city.Village.Id && a.Order == "Battle");
            if (city.Besieged || underThreatBattle) throw new GameRuleException("cooldown", "Cannot relocate while under siege or active defense.");
            if (city.Relocating || now < city.RelocateAfter) throw new GameRuleException("cooldown", "This settlement cannot relocate yet.");
            var point = Point(command.X, command.Y);
            if (Distance(point, city.Village.Position) < 40)
                throw new GameRuleException("spacing", "Choose a destination further from your settlement's current position.");
            if (villages.Values.Any(x => x != city && !x.Ruined && (Distance(point, x.Village.Position) < NomadRelocationVillageSpacing
                    || (x.RelocateTarget is { } reserved && Distance(point, reserved) < NomadRelocationVillageSpacing)))
                || Distance(point, castle.Position) < NomadRelocationCastleSpacing
                || oases.Any(o => Distance(point, o.Position) < NomadRelocationOasisSpacing))
                throw new GameRuleException("spacing", $"Keep {NomadRelocationVillageSpacing:0} units from other settlements, {NomadRelocationCastleSpacing:0} from Crown Keep, and {NomadRelocationOasisSpacing:0} from oases.");
            city.Pay(NomadRelocationCost);
            CancelVillageOffers(city);
            city.RelocateTarget = point;
            city.RelocateAfter = now + NomadRelocationCooldownSeconds;
            Note(actor, now, "Your nomad caravan has packed the settlement and begun moving at speed 10 toward its new site."); return true;
        }
        return false;
    }
    private void ResolveCity(SiegeState siege, double now)
    {
        var city = siege.City; var attacker = siege.Attacker; var former = city.Village.OwnerId;
            city.RelocateTarget = null;
            CancelVillageOffers(city);
            var fallback = villages.Values.FirstOrDefault(x => x != city && !x.Ruined && x.Village.OwnerId == former);
            if (fallback is not null) fallback.ReceiveGift(city.Garrison());
            city.ReplaceGarrison([]);
            if (siege.Objective == AttackObjective.Conquest)
            {
                var governor = attacker.Troops.First(x => x.Unit.Definition.Role == UnitRole.Governor);
                villages[attacker.HomeVillageId].LoseDeployed(1);
                attacker.Troops = Array.AsReadOnly(attacker.Troops.Select(x => x == governor ? x.Count > 1 ? new TroopStack(x.Unit, x.Count - 1) : null : x)
                    .Where(x => x is not null).Cast<TroopStack>().ToArray());
                city.ChangeOwner(attacker.OwnerId, fallback, ++nextOwnershipOrder);
                city.SetHardBotBonuses(hardBotOwners.Contains(attacker.OwnerId), fairHardBotOwners.Contains(attacker.OwnerId));
                Note(attacker.OwnerId, now, "The city's loyalty reached zero. Your governor has established a new province.");
                Note(former, now, "Your city has been conquered.");
            }
            else
            {
                var salvage = city.Raze() + new Resources(
                    siege.DemolishedBuildingValue / 2,
                    siege.DemolishedBuildingValue / 2,
                    siege.DemolishedBuildingValue / 2,
                    siege.DemolishedBuildingValue / 4);
                var recipients = siege.Attackers.Where(a => armies.Contains(a) && Count(a) > 0).ToArray();
                if (recipients.Length == 0) recipients = [attacker];
                var captured = DistributeLoot(recipients, salvage);
                var report = reports.Find(r => r.Id == siege.Id);
                if (report is not null) { report.AttackerLoot += captured; report.DefenderLoss += salvage; }
                Note(attacker.OwnerId, now, "Every building has been destroyed. The village has been removed from the map.");
                Note(former, now, "Your city has been reduced to ruins.");
            }
            var transferredOases = new List<ResourceOasis>();
            if (siege.Objective == AttackObjective.Conquest)
            {
                foreach (var oasis in oases.Where(o => o.VillageId == city.Village.Id))
                {
                    if (oasis.BurnedUntil > now)
                    {
                        oasis.OwnerId = null;
                        oasis.VillageId = null;
                        continue;
                    }
                    oasis.OwnerId = attacker.OwnerId;
                    oasis.AutoTransport = true;
                    transferredOases.Add(oasis);
                    foreach (var os in oasisSieges.Where(s => s.Status == "Active" && s.Oasis == oasis).ToArray())
                    {
                        var alliedSieger = os.Attackers.Any(a => a.OwnerId == attacker.OwnerId || CampAllied(attacker.OwnerId, a.OwnerId));
                        EndOasisSiege(os, alliedSieger ? "Captured" : "Withdrawn", now, attacker.OwnerId);
                    }
                }
            }
            else
            {
                foreach (var oasis in oases.Where(o => o.VillageId == city.Village.Id))
                {
                    oasis.OwnerId = null;
                    oasis.VillageId = null;
                    oasis.WallLevel = 0;
                    oasis.WallHealth = 0;
                }
            }
            RefreshOasisBonuses();
            Rehome(former, city, fallback, now);
            if (transferredOases.Count > 0)
            {
                var transferredIds = transferredOases.Select(o => o.Id).ToHashSet();
                foreach (var g in armies.Where(a => a.DefendingSiteId is { } sid && transferredIds.Contains(sid)
                    && a.Order is "Guarding" or "Reinforcing"
                    && a.OwnerId != attacker.OwnerId && !CampAllied(a.OwnerId, attacker.OwnerId)).ToArray())
                {
                    Route(g);
                }
                Note(attacker.OwnerId, now, $"Your governor also claimed {transferredOases.Count} oasis(es) linked to this village.", "war", targetId: city.Village.Id);
                Note(former, now, $"{transferredOases.Count} oasis(es) linked to your lost village transferred to the conqueror.", "oasis-loss", targetId: city.Village.Id);
            }
            if (attacker.OwnerId != former)
            {
                if (fallback is null)
                    OnWorldEvent?.Invoke("Elimination", $"{CommanderName(attacker.OwnerId)} eliminated {CommanderName(former)}'s kingdom!");
                else
                    OnWorldEvent?.Invoke("Conquest", siege.Objective == AttackObjective.Conquest
                        ? $"{CommanderName(attacker.OwnerId)} conquered a province from {CommanderName(former)}!"
                        : $"{CommanderName(attacker.OwnerId)} razed {CommanderName(former)}'s settlement to ruins!");
            }
        EndSiege(siege, siege.Objective.ToString(), now);
    }
    private void Rehome(Guid formerOwner, VillageEconomy lost, VillageEconomy? fallback, double now)
    {
        if (fallback is null)
        {
            foreach (var army in armies.Where(x => x.OwnerId == formerOwner).ToArray())
            {
                WithdrawFromSieges(army, now, army.TargetId, army.Order);
                villages[army.HomeVillageId].LoseDeployed(Count(army));
                armies.Remove(army);
            }
            foreach (var convoy in convoys.Where(x => x.OwnerId == formerOwner).ToArray())
            {
                villages[convoy.SourceVillageId].LoseDeployed(convoy.Troops.Sum(x => x.Count));
                convoys.Remove(convoy);
            }
            foreach (var battle in battles.Where(x => x.Status == "Active").ToArray())
            {
                var touched = false;
                foreach (var member in battle.Members.Where(m => !m.Withdrawn && m.Army.OwnerId == formerOwner))
                {
                    member.Withdrawn = true;
                    touched = true;
                }
                if (!touched) continue;
                var att = Fighting(battle.Attackers);
                var def = Fighting(battle.Defenders);
                if (att.Length == 0 || def.Length == 0)
                {
                    var winner = att.Length == 0
                        ? (def.FirstOrDefault() ?? (battle.Defender.OwnerId != formerOwner ? battle.Defender : battle.Attacker))
                        : (att.FirstOrDefault() ?? (battle.Attacker.OwnerId != formerOwner ? battle.Attacker : battle.Defender));
                    EndBattle(battle, winner, now);
                }
            }
            economies.Remove(formerOwner);
            Note(formerOwner, now, "Your last settlement has fallen. You can follow the remaining match as a spectator.");
            return;
        }

        foreach (var army in armies.Where(x => x.OwnerId == formerOwner).ToArray())
        {
            if (army.HomeVillageId == lost.Village.Id)
            { lost.Rebase(fallback, Count(army)); army.HomeVillageId = fallback.Village.Id; }
            if (army.SupplyVillageId == lost.Village.Id) army.SupplyVillageId = fallback.Village.Id;
        }
        foreach (var convoy in convoys.Where(x => x.OwnerId == formerOwner).ToArray())
        {
            if (convoy.SourceVillageId == lost.Village.Id)
            { lost.Rebase(fallback, convoy.Troops.Sum(x => x.Count)); convoy.SourceVillageId = fallback.Village.Id; convoy.Returning = true; }
        }
        economies[formerOwner] = fallback;
    }
    private Position ConvoyDestination(Convoy convoy) => convoy.Returning ? ConvoyCityDestination(convoy,villages[convoy.SourceVillageId])
        : convoy.OasisId is { } oasisId && FindOasis(oasisId) is { } oasis ? oasis.Position
        : convoy.TargetVillageId is { } cityId && villages.TryGetValue(cityId, out var city) ? ConvoyCityDestination(convoy,city)
        : FindArmy(convoy.TargetArmyId)?.Position ?? villages[convoy.SourceVillageId].Village.Position;
    public Guid? CrownWinner { get; private set; }
    private readonly HashSet<Guid> hardBotOwners = [];
    private readonly HashSet<Guid> fairHardBotOwners = [];
    private readonly HashSet<Guid> humanOwners = [];
    private Func<Guid, string>? commanderNameLookup;
    internal Action<string, string>? OnWorldEvent { get; private set; }
    private string CommanderName(Guid id) => commanderNameLookup?.Invoke(id) ?? "Commander";
    internal void ConfigureWorldEvents(Func<Guid, string> nameLookup, Action<string, string> onEvent)
    {
        commanderNameLookup = nameLookup;
        OnWorldEvent = onEvent;
    }
    internal void ConfigureBotContext(BotDifficulty difficulty, IEnumerable<Guid> hardBots, IEnumerable<Guid> humans, IEnumerable<Guid>? fairHardBots = null)
    {
        _ = difficulty;
        hardBotOwners.Clear();
        fairHardBotOwners.Clear();
        foreach (var id in hardBots) hardBotOwners.Add(id);
        if (fairHardBots is not null)
            foreach (var id in fairHardBots) fairHardBotOwners.Add(id);
        humanOwners.Clear();
        foreach (var id in humans) humanOwners.Add(id);
        foreach (var v in villages.Values)
            v.SetHardBotBonuses(hardBotOwners.Contains(v.Village.OwnerId), fairHardBotOwners.Contains(v.Village.OwnerId));
    }
    private void AdvanceNomadRelocations(double seconds, double now)
    {
        foreach (var city in villages.Values)
        {
            if (city.Ruined || city.RelocateTarget is not { } target) continue;
            if (city.Besieged || armies.Any(a => a.DefendingSiteId == city.Village.Id && a.Order == "Battle")) continue;
            Move(city.Village, target, NomadRelocationSpeed * seconds);
            city.Biome = Biomes.At(regions, city.Village.Position);
            if (Distance(city.Village.Position, target) < .01)
            {
                city.Village.Relocate(target);
                city.Biome = Biomes.At(regions, target);
                city.RelocateTarget = null;
                Note(city.Village.OwnerId, now, "Your nomad settlement has arrived at its new location. Return and supply routes follow its new position.");
            }
        }
    }
    private void AdvancePolitics(double seconds, double now, double duration)
    {
        AdvanceNomadRelocations(seconds, now);
        castle.Active = now >= castleUnlockSeconds;
        if (!castle.Active) return;
        if (!castleAwakenedAnnounced && castleUnlockSeconds > 0)
        {
            castleAwakenedAnnounced = true;
            var announcement = quickMatch ? "Crown Keep is open! Hold it uncontested for 10 points per second."
                : "Crown Keep has opened! Hold the center for 5 minutes to claim victory!";
            foreach (var player in statistics.Keys)
                Note(player, now, announcement, "war", targetId: castle.Id);
            OnWorldEvent?.Invoke("CastleAwakened", announcement);
        }
        var present = armies.Where(x => Distance(x.Position, castle.Position) < 45 && !x.Routing && x.Order != "Returning" && Fighters(x) > 0).ToArray();
        var owners = present.Select(x => x.OwnerId).Distinct().ToArray();
        var alliedHolders = owners.Length > 0 && owners.All(o => CampAllied(owners[0], o));
        castle.Contested = owners.Length > 1 && !alliedHolders;
        if (castle.Contested)
        {
            Army? defender;
            Army? attacker;
            if (castle.Controller is { } controller)
            {
                defender = present.Where(x => !Engaged(x) && (x.OwnerId == controller || CampAllied(x.OwnerId, controller)))
                    .OrderByDescending(x => x.OwnerId == controller)
                    .ThenBy(x => Distance(x.Position, castle.Position))
                    .FirstOrDefault();
                attacker = present.Where(x => !Engaged(x) && x.OwnerId != controller && !CampAllied(x.OwnerId, controller))
                    .OrderBy(x => Distance(x.Position, castle.Position))
                    .FirstOrDefault();
            }
            else
            {
                defender = present.Where(x => !Engaged(x))
                    .OrderBy(x => Distance(x.Position, castle.Position))
                    .FirstOrDefault();
                attacker = defender is null ? null : present.FirstOrDefault(x => !CampAllied(defender.OwnerId, x.OwnerId) && !Engaged(x));
            }
            if (attacker is not null && defender is not null) StartBattle(attacker, defender, now);
            return;
        }
        if (owners.Length == 0) { castle.Progress = 0; castle.Claimant = null; castle.Controller = null; return; }
        var owner = castle.Controller is { } existing && owners.Contains(existing) ? existing : owners[0];
        if (castle.Controller != owner)
        {
            castle.Controller = owner; castle.Claimant = owner; castle.TransferTo(owner); castle.Progress = 0;
            var claimed = quickMatch ? $"{CommanderName(owner)} controls Crown Keep! +10 points per second."
                : $"{CommanderName(owner)} seized Crown Keep! Stop them before 5:00!";
            foreach (var player in statistics.Keys) Note(player, now, quickMatch ? claimed : "The central castle has a new ruler. Hold it for 5 continuous minutes to win the match.");
            OnWorldEvent?.Invoke("CastleClaimed", claimed);
        }
        castle.Progress = Math.Min(300, castle.Progress + seconds);
        statistics[owner].CastleSeconds += seconds;
        if (castle.Progress >= 300 && CrownWinner is null)
        {
            CrownWinner = owner;
            foreach (var player in statistics.Keys)
                Note(player, now, player == owner ? "You held Crown Keep for 5 continuous minutes and won the match!" : "Crown Keep was held for 5 continuous minutes. The match is over!");
        }
    }
    public RankSnapshot[] Rankings()
    {
        var result = new RankSnapshot[statistics.Count];
        var index = 0;
        foreach (var entry in statistics)
        {
            var playerId = entry.Key;
            var stats = entry.Value;
            var ownedCount = 0;
            var levelAndResScore = 0L;
            var garrisonTotal = 0L;
            foreach (var v in villages.Values)
            {
                if (v.Ruined || v.Village.OwnerId != playerId) continue;
                ownedCount++;
                levelAndResScore += v.Village.Level * 30L + v.Resources.Total / 200;
                foreach (var count in v.RawGarrison.Values)
                    if (count > 0) garrisonTotal += count;
            }
            var score = (long)Math.Floor(stats.CastleSeconds * 10) + levelAndResScore + stats.Kills * 5L + garrisonTotal / 10;
            result[index++] = new RankSnapshot(playerId, score, Math.Floor(stats.CastleSeconds), ownedCount, stats.Kills, stats.Dead, stats.Wounded, stats.Fled, ownedCount == 0);
        }
        Array.Sort(result, static (a, b) =>
        {
            var elim = a.Eliminated.CompareTo(b.Eliminated);
            if (elim != 0) return elim;
            var sc = b.Score.CompareTo(a.Score);
            return sc != 0 ? sc : a.PlayerId.CompareTo(b.PlayerId);
        });
        return result;
    }
    public bool Dominated => statistics.Keys.Count(x => Primary(x) is not null) <= 1;
    public MatchResult Result(string reason)
    {
        var ranks = Rankings();
        if (CrownWinner is { } crownWinner) return new(reason, [crownWinner], ranks);
        var survivors = ranks.Where(x => !x.Eliminated).ToArray();
        var winners = survivors.Length == 0 ? [] : survivors.Where(x => x.Score == survivors[0].Score).Select(x => x.PlayerId).ToArray();
        return new(reason, winners, ranks);
    }
    private WarfareSnapshot WarfareSnapshot(Guid viewer) => new(
        villages.Values
            .OrderBy(x => x.OwnershipOrder)
            .ThenBy(x => x.Village.Id)
            .Select(x => new SettlementSnapshot(x.Village.Id, x.Village.OwnerId, x.Village.Tribe, x.Village.Position, x.Village.Level,
            x.Ruined, x.Besieged, Math.Max(0, x.RelocateAfter - warTime), x.Biome, x.Ruined ? 0 : Math.Max(0, x.RaidedUntil - warTime), x.RelocateTarget)).ToArray(),
        battles.Select(x => new BattleSnapshot(x.Id, x.Attacker.Position, x.Attacker.Id, x.Convoy?.Id ?? x.Defender.Id, x.Attacker.OwnerId, x.Defender.OwnerId,
            x.Convoy is null ? "Army" : "Convoy", Math.Max(0, (x.Status == "Active" ? warTime : x.Ended) - x.Started), x.Round,
            x.Attackers.Where(m=>!m.Withdrawn).Sum(m=>Count(m.Army)), x.Defenders.Where(m=>!m.Withdrawn).Sum(m=>Count(m.Army)), x.Status, x.Winner, x.Attackers.Where(m=>!m.Withdrawn).Select(m=>m.Army.Id).ToArray(), x.Defenders.Where(m=>!m.Withdrawn).Select(m=>m.Army.Id).ToArray())).ToArray(),
        sieges.Select(x => new SiegeSnapshot(x.Id, x.Attacker.Id, x.City.Village.Id, x.Attacker.OwnerId, x.DefenderOwner, x.City.Village.Position,
            Math.Max(0, (x.Status == "Active" ? warTime : x.Ended) - x.Started), x.Wall, x.Gate, x.Loyalty, x.Status, x.Attackers.Where(a=>a.Order is "Sieging" or "Battle").Select(a=>a.Id).ToArray(), x.Objective, x.Phase, x.City.Village.Buildings.Sum(b=>b.Level), x.Progress)).ToArray(),
        new(castle.Id, castle.Position, castle.Active, castle.Controller, castle.Claimant, castle.Progress, castle.Contested), Rankings());
    private bool InActiveBattle(Army army) => battles.Any(x => x.Status == "Active" && x.ActiveContains(army));
    private bool SiteUnderThreat(Guid? siteId)
    {
        if (siteId is not { } id) return false;
        if (villages.TryGetValue(id, out var v))
        {
            foreach (var siege in sieges)
                if (siege.Status == "Active" && siege.City == v) return true;
            foreach (var army in armies)
                if (!army.Routing && army.Order == "Approaching" && army.TargetId == id &&
                    !CampAllied(v.Village.OwnerId, army.OwnerId)) return true;
            return false;
        }
        foreach (var oasis in oases)
        {
            if (oasis.Id != id) continue;
            if (OasisUnderAttack(oasis)) return true;
            foreach (var siege in oasisSieges)
                if (siege.Status == "Active" && siege.Oasis == oasis) return true;
            break;
        }
        return false;
    }
}
