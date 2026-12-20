using Warzone;

namespace Warzone.AI.Profiles;

/// <summary>
/// Encodes authentic asymmetric strategic identity for each of the 5 Warzone tribes:
/// Romans (50% cheaper buildings), Germans (fast cheap raiders + 1.2x loot),
/// Greeks (2x walls + 2x hospital + ironclad phalanx), Mongols (relocation + 0.5x upkeep + fastest cavalry),
/// Persians (2x training speed + heavy elephant cavalry requiring wheat discipline).
/// </summary>
internal readonly record struct TribeStrategyProfile(
    TribeType Tribe,
    double MainHallBonus,
    double BarracksBonus,
    double StableBonus,
    double SiegeWorkshopBonus,
    double SmithyBonus,
    double WallBonus,
    double HospitalBonus,
    double CavalryRoleBonus,
    double SpearmanRoleBonus,
    double SwordsmanRoleBonus,
    double CatapultRoleBonus,
    double EarlyRaidBias,
    double DefensiveBias,
    double WheatCautionMultiplier,
    bool CanRelocate)
{
    public static readonly TribeStrategyProfile Romans = new(
        Tribe: TribeType.Romans,
        MainHallBonus: 0.12,
        BarracksBonus: 0.06,
        StableBonus: 0.06,
        SiegeWorkshopBonus: 0.04,
        SmithyBonus: 0.08,
        WallBonus: 0.02,
        HospitalBonus: 0.02,
        CavalryRoleBonus: 0.06,
        SpearmanRoleBonus: 0.04,
        SwordsmanRoleBonus: 0.06,
        CatapultRoleBonus: 0.02,
        EarlyRaidBias: 0.04,
        DefensiveBias: 0.04,
        WheatCautionMultiplier: 1.0,
        CanRelocate: false);

    public static readonly TribeStrategyProfile Germans = new(
        Tribe: TribeType.Germans,
        MainHallBonus: 0.02,
        BarracksBonus: 0.12,
        StableBonus: 0.06,
        SiegeWorkshopBonus: 0.06,
        SmithyBonus: 0.06,
        WallBonus: -0.04,
        HospitalBonus: 0.0,
        CavalryRoleBonus: 0.04,
        SpearmanRoleBonus: 0.0,
        SwordsmanRoleBonus: 0.10,
        CatapultRoleBonus: 0.04,
        EarlyRaidBias: 0.18,
        DefensiveBias: -0.06,
        WheatCautionMultiplier: 1.0,
        CanRelocate: false);

    public static readonly TribeStrategyProfile Greeks = new(
        Tribe: TribeType.Greeks,
        MainHallBonus: 0.05,
        BarracksBonus: 0.08,
        StableBonus: 0.08,
        SiegeWorkshopBonus: 0.02,
        SmithyBonus: 0.06,
        WallBonus: 0.12,
        HospitalBonus: 0.10,
        CavalryRoleBonus: 0.04,
        SpearmanRoleBonus: 0.12,
        SwordsmanRoleBonus: 0.08,
        CatapultRoleBonus: 0.0,
        EarlyRaidBias: 0.02,
        DefensiveBias: 0.12,
        WheatCautionMultiplier: 1.0,
        CanRelocate: false);

    public static readonly TribeStrategyProfile Mongols = new(
        Tribe: TribeType.Mongols,
        MainHallBonus: 0.02,
        BarracksBonus: 0.0,
        StableBonus: 0.16,
        SiegeWorkshopBonus: 0.02,
        SmithyBonus: 0.06,
        WallBonus: -0.06,
        HospitalBonus: 0.0,
        CavalryRoleBonus: 0.16,
        SpearmanRoleBonus: 0.0,
        SwordsmanRoleBonus: 0.02,
        CatapultRoleBonus: 0.02,
        EarlyRaidBias: 0.16,
        DefensiveBias: -0.08,
        WheatCautionMultiplier: 0.75, // 0.5x wheat upkeep lets Mongols sustain larger mobile hordes
        CanRelocate: true);

    public static readonly TribeStrategyProfile Persians = new(
        Tribe: TribeType.Persians,
        MainHallBonus: 0.06,
        BarracksBonus: 0.04,
        StableBonus: 0.14,
        SiegeWorkshopBonus: 0.10,
        SmithyBonus: 0.06,
        WallBonus: 0.02,
        HospitalBonus: 0.02,
        CavalryRoleBonus: 0.10,
        SpearmanRoleBonus: 0.04,
        SwordsmanRoleBonus: 0.04,
        CatapultRoleBonus: 0.12,
        EarlyRaidBias: 0.06,
        DefensiveBias: 0.04,
        WheatCautionMultiplier: 1.30, // Elephants/Cavalry cost 5 wheat/min; guard wheat tightly
        CanRelocate: false);

    public static TribeStrategyProfile For(TribeType tribe) => tribe switch
    {
        TribeType.Romans => Romans,
        TribeType.Germans => Germans,
        TribeType.Greeks => Greeks,
        TribeType.Mongols => Mongols,
        TribeType.Persians => Persians,
        _ => Romans
    };
}
