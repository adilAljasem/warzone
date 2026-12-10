namespace Warzone;

// Zero-allocation internal read surface for the decoupled AI layer (IWorldReadContext).
public sealed partial class LogisticsWorld
{
    internal IReadOnlyDictionary<Guid, VillageEconomy> ReadVillages => villages;
    internal IReadOnlyList<Army> ReadArmies => armies;
    internal IReadOnlyList<Convoy> ReadConvoys => convoys;
    internal IReadOnlyList<ResourceOasis> ReadOases => oases;
    internal IReadOnlyList<BattleState> ReadBattles => battles;
    internal IReadOnlyList<SiegeState> ReadSieges => sieges;
    internal IReadOnlyList<OasisSiegeState> ReadOasisSieges => oasisSieges;
    internal IReadOnlyList<MarketOffer> ReadMarketOffers => marketOffers;
    internal IReadOnlyList<ReportState> ReadReports => reports;
    internal IReadOnlyList<BiomeRegion> ReadBiomes => regions;
    internal CentralCastle ReadCastle => castle;
    internal double ReadWarTime => warTime;
    internal double ReadProtectionUntil => protectionUntil;
    internal double ReadCastleUnlockSeconds => castleUnlockSeconds;
    internal double ReadMatchDuration => matchDuration;

    internal bool IsHardBotOwner(Guid playerId) => hardBotOwners.Contains(playerId);
    internal bool IsHumanOwner(Guid playerId) => humanOwners.Contains(playerId);
    internal bool AreCampAllied(Guid first, Guid second) => CampAllied(first, second);
    internal bool CanActorAttackIntoActiveBattle(Guid actor, Army target) => CanAttackIntoActiveBattle(actor, target);
    internal bool IsArmyEngaged(Army army) => Engaged(army);
    internal bool IsSiteUnderThreat(Guid? siteId) => SiteUnderThreat(siteId);
}
