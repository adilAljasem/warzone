using Warzone;
using Warzone.AI.Domains;
using Warzone.AI.Perception;

namespace Warzone.AI.Core;

internal enum MilitaryTaskKind
{
    None,
    DefendHome,
    DefendOasis,
    ReinforceAlly,
    CaptureOasis,
    BurnOasis,
    InterceptConvoy,
    AttackArmy,
    RaidVillage,
    SiegeVillage,
    CampCorridor,
    ScoutSite,
    CastlePrepMove,
    CastleContest,
    TacticalRetreat,
    MergeRegroup,
    KiteReposition
}

internal sealed record ArmyAssignment(
    MilitaryTaskKind Kind,
    Guid? TargetId,
    Position TargetPosition,
    double CommittedAt,
    double MinCommitUntil,
    double Score,
    string MissionTag,
    bool IsEmergency = false);

/// <summary>
/// Persistent per-bot memory, strategic plan, episodic EnemyModelMemory, army assignments, and telemetry.
/// </summary>
internal sealed class BotBlackboard
{
    public Guid PlayerId { get; }
    public Random Rng { get; }
    public EnemyModelMemory Memory { get; } = new();

    // Strategic & military state
    public StrategicPlan CurrentPlan { get; set; } = StrategicPlan.Default;
    public double NextStrategicEvalAt { get; set; }
    public double NextMicroAt { get; set; }
    public double NextScoutDispatchAt { get; set; }
    public double LastVillageAttackAt { get; set; } = double.NegativeInfinity;
    public double NextWaveLaunchAt { get; set; }
    public double RegroupUntil { get; set; }
    public Dictionary<Guid, ArmyAssignment> ArmyAssignments { get; } = [];
    public Dictionary<Guid, double> CampQuietSince { get; } = [];
    public Dictionary<Guid, double> ArmyIdleSince { get; } = [];
    public Dictionary<Guid, (Position ThreatPos, double Until)> RecentKiteAvoidance { get; } = [];

    // Economy & progression state (per-village cooldowns/timers so conquered provinces never clobber each other)
    public BuildingType? LastUpgradedBuilding { get; set; }
    public double LastUpgradeAt { get; set; } = -1;
    public Dictionary<Guid, double> VillageNextMarketSwapAt { get; } = [];
    public Dictionary<Guid, double> VillageNextMarketPostAt { get; } = [];
    public Dictionary<Guid, double> VillageNextShipmentAt { get; } = [];
    public Dictionary<Guid, double> VillageNextOasisUpgradeAt { get; } = [];
    public Dictionary<Guid, double> VillageWheatDeficitSince { get; } = [];
    public BuildingType? ShortTermTechGoal { get; set; }
    public UnitRole? DesiredNextUnlockRole { get; set; }

    public double GetNextMarketSwapAt(Guid villageId) => VillageNextMarketSwapAt.GetValueOrDefault(villageId, 0.0);
    public double GetNextMarketPostAt(Guid villageId) => VillageNextMarketPostAt.GetValueOrDefault(villageId, 0.0);
    public double GetNextShipmentAt(Guid villageId) => VillageNextShipmentAt.GetValueOrDefault(villageId, 0.0);
    public double GetNextOasisUpgradeAt(Guid villageId) => VillageNextOasisUpgradeAt.GetValueOrDefault(villageId, 0.0);
    public double GetWheatDeficitSince(Guid villageId) => VillageWheatDeficitSince.TryGetValue(villageId, out var t) ? t : -1.0;

    // Telemetry counters for testing and Arena comparison
    public int EconomyDecisionCount { get; set; }
    public int MilitaryDecisionCount { get; set; }
    public int DiplomacyActionsCount { get; set; }
    public int BetrayalsCount { get; set; }
    public int RelocationsCount { get; set; }
    public int DisbandCount { get; set; }
    public int TacticalRetreatsCount { get; set; }
    public int MultiArmyTurnsCount { get; set; }
    public int DetachSplitsCount { get; set; }
    public int MergeOrdersCount { get; set; }

    public BotBlackboard(Guid playerId, int? seed = null)
    {
        PlayerId = playerId;
        var resolvedSeed = seed ?? HashCode.Combine(playerId, 0x575A4149);
        Rng = new Random(resolvedSeed);
    }

    public string StanceLabel => CurrentPlan.Stance.ToString();

    public string? GetArmyMissionTag(Guid armyId) =>
        ArmyAssignments.TryGetValue(armyId, out var assignment) ? assignment.MissionTag : null;
}
