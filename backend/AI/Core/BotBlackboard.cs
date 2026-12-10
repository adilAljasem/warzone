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
    string MissionTag);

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
    public double RegroupUntil { get; set; }
    public Dictionary<Guid, ArmyAssignment> ArmyAssignments { get; } = [];

    // Economy & progression state
    public BuildingType? LastUpgradedBuilding { get; set; }
    public double LastUpgradeAt { get; set; } = -1;
    public double NextMarketSwapAt { get; set; }
    public double NextOasisUpgradeAt { get; set; }
    public double WheatDeficitSince { get; set; } = -1;
    public BuildingType? ShortTermTechGoal { get; set; }
    public UnitRole? DesiredNextUnlockRole { get; set; }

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
