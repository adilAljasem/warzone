using Warzone;

namespace Warzone.AI.Adapters;

/// <summary>
/// Read-only, zero-allocation view of match and world state exposed to decoupled AI modules.
/// </summary>
internal interface IWorldReadContext
{
    RoomSettings Settings { get; }
    double ElapsedSeconds { get; }
    double ProtectionUntilSeconds { get; }
    double CastleUnlockSeconds { get; }
    double MatchDurationSeconds { get; }
    double RemainingSeconds { get; }
    double ResourceSpeed { get; }

    IReadOnlyDictionary<Guid, VillageEconomy> Villages { get; }
    IReadOnlyList<Army> Armies { get; }
    IReadOnlyList<Convoy> Convoys { get; }
    IReadOnlyList<ResourceOasis> Oases { get; }
    IReadOnlyList<BattleState> Battles { get; }
    IReadOnlyList<SiegeState> Sieges { get; }
    IReadOnlyList<OasisSiegeState> OasisSieges { get; }
    IReadOnlyList<MarketOffer> MarketOffers { get; }
    IReadOnlyList<ReportState> Reports { get; }
    IReadOnlyList<BiomeRegion> Biomes { get; }
    CentralCastle Castle { get; }
    IReadOnlyDictionary<Guid, RoomPlayer> Players { get; }

    VillageEconomy? PrimaryVillage(Guid playerId);
    bool AreAllied(Guid firstPlayerId, Guid secondPlayerId);
    int AllianceCount(Guid playerId);
    bool HasPendingAllianceRequest(Guid firstPlayerId, Guid secondPlayerId);
    bool RecentlyDeclinedAlliance(Guid firstPlayerId, Guid secondPlayerId);
    AllianceRequest[] PendingAllianceRequestsFor(Guid recipientId);
    int PendingIncomingAllianceCount(Guid recipientId);
    bool CanAttackIntoActiveBattle(Guid actorId, Army target);
    bool IsArmyEngaged(Army army);
    bool IsSiteUnderThreat(Guid? siteId);
    bool IsScoutedBy(Guid viewerId, Guid entityId);
    bool TryGetScoutedSite(Guid viewerId, Guid siteId, out ScoutedSiteIntel? intel);
    bool IsHardBot(Guid playerId);
    bool IsHuman(Guid playerId);
    RankSnapshot[] GetRankings();
}

internal sealed class RoomWorldReadContext(GameRoom room, LogisticsWorld world) : IWorldReadContext
{
    public RoomSettings Settings => room.Settings;
    public double ElapsedSeconds => room.ElapsedSeconds;
    public double ProtectionUntilSeconds => room.Settings.ShieldMinutes * 60.0;
    public double CastleUnlockSeconds => world.ReadCastleUnlockSeconds;
    public double MatchDurationSeconds => room.Settings.DurationMinutes * 60.0;
    public double RemainingSeconds => Math.Max(0, MatchDurationSeconds - room.ElapsedSeconds);
    public double ResourceSpeed => room.Settings.ResourceSpeed;

    public IReadOnlyDictionary<Guid, VillageEconomy> Villages => world.ReadVillages;
    public IReadOnlyList<Army> Armies => world.ReadArmies;
    public IReadOnlyList<Convoy> Convoys => world.ReadConvoys;
    public IReadOnlyList<ResourceOasis> Oases => world.ReadOases;
    public IReadOnlyList<BattleState> Battles => world.ReadBattles;
    public IReadOnlyList<SiegeState> Sieges => world.ReadSieges;
    public IReadOnlyList<OasisSiegeState> OasisSieges => world.ReadOasisSieges;
    public IReadOnlyList<MarketOffer> MarketOffers => world.ReadMarketOffers;
    public IReadOnlyList<ReportState> Reports => world.ReadReports;
    public IReadOnlyList<BiomeRegion> Biomes => world.ReadBiomes;
    public CentralCastle Castle => world.ReadCastle;
    public IReadOnlyDictionary<Guid, RoomPlayer> Players => room.Players;

    public VillageEconomy? PrimaryVillage(Guid playerId) => world.Primary(playerId);
    public bool AreAllied(Guid firstPlayerId, Guid secondPlayerId) => room.IsAllied(firstPlayerId, secondPlayerId);
    public int AllianceCount(Guid playerId) => room.AllianceCount(playerId);
    public bool HasPendingAllianceRequest(Guid firstPlayerId, Guid secondPlayerId) => room.HasPendingRequest(firstPlayerId, secondPlayerId);
    public bool RecentlyDeclinedAlliance(Guid firstPlayerId, Guid secondPlayerId) => room.RecentlyDeclinedAlliance(firstPlayerId, secondPlayerId);
    public AllianceRequest[] PendingAllianceRequestsFor(Guid recipientId) => room.PendingRequestsFor(recipientId);
    public int PendingIncomingAllianceCount(Guid recipientId) => room.PendingIncomingCount(recipientId);
    public bool CanAttackIntoActiveBattle(Guid actorId, Army target) => world.CanActorAttackIntoActiveBattle(actorId, target);
    public bool IsArmyEngaged(Army army) => world.IsArmyEngaged(army);
    public bool IsSiteUnderThreat(Guid? siteId) => world.IsSiteUnderThreat(siteId);
    public bool IsScoutedBy(Guid viewerId, Guid entityId) => world.IsScoutedBy(viewerId, entityId);
    public bool TryGetScoutedSite(Guid viewerId, Guid siteId, out ScoutedSiteIntel? intel) => world.TryGetScoutedSite(viewerId, siteId, out intel);
    public bool IsHardBot(Guid playerId) => world.IsHardBotOwner(playerId);
    public bool IsHuman(Guid playerId) => world.IsHumanOwner(playerId);
    public RankSnapshot[] GetRankings() => world.Rankings();
}

/// <summary>
/// Lightweight read context over a standalone LogisticsWorld (without a GameRoom),
/// used when unit tests or simulations invoke LogisticsWorld.BotAct directly.
/// </summary>
internal sealed class StandaloneWorldReadContext(
    LogisticsWorld world,
    double resourceSpeed,
    BotDifficulty difficulty,
    IReadOnlyDictionary<Guid, RoomPlayer> players) : IWorldReadContext
{
    private static readonly AllianceRequest[] EmptyRequests = [];

    public RoomSettings Settings { get; } = new(
        Capacity: Math.Max(8, players.Count),
        DurationMinutes: Math.Max(30, (int)Math.Ceiling(world.ReadMatchDuration / 60.0)),
        ShieldMinutes: (int)Math.Ceiling(world.ReadProtectionUntil / 60.0),
        ResourceSpeed: Math.Max(0.5, resourceSpeed),
        BotCount: Math.Max(0, players.Values.Count(p => p.IsBot)),
        BotDifficulty: difficulty,
        CastleUnlockMinutes: Math.Max(1, (int)Math.Ceiling(world.ReadCastleUnlockSeconds / 60.0)));

    public double ElapsedSeconds => world.ReadWarTime;
    public double ProtectionUntilSeconds => world.ReadProtectionUntil;
    public double CastleUnlockSeconds => world.ReadCastleUnlockSeconds;
    public double MatchDurationSeconds => world.ReadMatchDuration;
    public double RemainingSeconds => Math.Max(0, world.ReadMatchDuration - world.ReadWarTime);
    public double ResourceSpeed => Settings.ResourceSpeed;

    public IReadOnlyDictionary<Guid, VillageEconomy> Villages => world.ReadVillages;
    public IReadOnlyList<Army> Armies => world.ReadArmies;
    public IReadOnlyList<Convoy> Convoys => world.ReadConvoys;
    public IReadOnlyList<ResourceOasis> Oases => world.ReadOases;
    public IReadOnlyList<BattleState> Battles => world.ReadBattles;
    public IReadOnlyList<SiegeState> Sieges => world.ReadSieges;
    public IReadOnlyList<OasisSiegeState> OasisSieges => world.ReadOasisSieges;
    public IReadOnlyList<MarketOffer> MarketOffers => world.ReadMarketOffers;
    public IReadOnlyList<ReportState> Reports => world.ReadReports;
    public IReadOnlyList<BiomeRegion> Biomes => world.ReadBiomes;
    public CentralCastle Castle => world.ReadCastle;
    public IReadOnlyDictionary<Guid, RoomPlayer> Players => players;

    public VillageEconomy? PrimaryVillage(Guid playerId) => world.Primary(playerId);
    public bool AreAllied(Guid firstPlayerId, Guid secondPlayerId) => world.AreCampAllied(firstPlayerId, secondPlayerId);
    public int AllianceCount(Guid playerId) => 0;
    public bool HasPendingAllianceRequest(Guid firstPlayerId, Guid secondPlayerId) => false;
    public bool RecentlyDeclinedAlliance(Guid firstPlayerId, Guid secondPlayerId) => false;
    public AllianceRequest[] PendingAllianceRequestsFor(Guid recipientId) => EmptyRequests;
    public int PendingIncomingAllianceCount(Guid recipientId) => 0;
    public bool CanAttackIntoActiveBattle(Guid actorId, Army target) => world.CanActorAttackIntoActiveBattle(actorId, target);
    public bool IsArmyEngaged(Army army) => world.IsArmyEngaged(army);
    public bool IsSiteUnderThreat(Guid? siteId) => world.IsSiteUnderThreat(siteId);
    public bool IsScoutedBy(Guid viewerId, Guid entityId) => world.IsScoutedBy(viewerId, entityId);
    public bool TryGetScoutedSite(Guid viewerId, Guid siteId, out ScoutedSiteIntel? intel) => world.TryGetScoutedSite(viewerId, siteId, out intel);
    public bool IsHardBot(Guid playerId) => world.IsHardBotOwner(playerId);
    public bool IsHuman(Guid playerId) => world.IsHumanOwner(playerId);
    public RankSnapshot[] GetRankings() => world.Rankings();
}
