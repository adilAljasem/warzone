using Warzone;

namespace Warzone.AI.Profiles;

/// <summary>
/// Skill-based difficulty profile governing AI intelligence, micro precision,
/// counter-composition, scouting discipline, and Fog-of-War estimation accuracy
/// without relying on unfair 2x resource cheating.
/// </summary>
internal readonly record struct DifficultyProfile(
    BotDifficulty Difficulty,
    int BuildingTopK,
    double TopKClosenessRatio,
    int MaxUpgradePassesPerTurn,
    int MaxDispatchesPerTurn,
    int MaxFieldArmies,
    double RetreatWinConfidenceThreshold,
    bool EnableKiting,
    bool EnableSmartDetach,
    bool EnableCounterComposition,
    bool EnableNomadRelocation,
    bool EnableEndgameBetrayal,
    double FogEstimationUncertainty,
    double ScoutIntervalSeconds,
    double MinOffensiveWinConfidence)
{
    public static readonly DifficultyProfile Easy = new(
        Difficulty: BotDifficulty.Easy,
        BuildingTopK: 3,
        TopKClosenessRatio: 0.74,
        MaxUpgradePassesPerTurn: 1,
        MaxDispatchesPerTurn: 1,
        MaxFieldArmies: 3,
        RetreatWinConfidenceThreshold: 0.16,
        EnableKiting: false,
        EnableSmartDetach: false,
        EnableCounterComposition: false,
        EnableNomadRelocation: false,
        EnableEndgameBetrayal: false,
        FogEstimationUncertainty: 0.35,
        ScoutIntervalSeconds: 90.0,
        MinOffensiveWinConfidence: 0.62);

    public static readonly DifficultyProfile Normal = new(
        Difficulty: BotDifficulty.Normal,
        BuildingTopK: 2,
        TopKClosenessRatio: 0.85,
        MaxUpgradePassesPerTurn: 2,
        MaxDispatchesPerTurn: 1,
        MaxFieldArmies: 4,
        RetreatWinConfidenceThreshold: 0.24,
        EnableKiting: true,
        EnableSmartDetach: true,
        EnableCounterComposition: true,
        EnableNomadRelocation: true,
        EnableEndgameBetrayal: false,
        FogEstimationUncertainty: 0.20,
        ScoutIntervalSeconds: 50.0,
        MinOffensiveWinConfidence: 0.58);

    public static readonly DifficultyProfile Hard = new(
        Difficulty: BotDifficulty.Hard,
        BuildingTopK: 2,
        TopKClosenessRatio: 0.92,
        MaxUpgradePassesPerTurn: 4,
        MaxDispatchesPerTurn: 2,
        MaxFieldArmies: 5,
        RetreatWinConfidenceThreshold: 0.24,
        EnableKiting: true,
        EnableSmartDetach: true,
        EnableCounterComposition: true,
        EnableNomadRelocation: true,
        EnableEndgameBetrayal: true,
        FogEstimationUncertainty: 0.10,
        ScoutIntervalSeconds: 32.0,
        MinOffensiveWinConfidence: 0.54);

    public static DifficultyProfile For(BotDifficulty difficulty) => difficulty switch
    {
        BotDifficulty.Easy => Easy,
        BotDifficulty.Hard => Hard,
        _ => Normal
    };
}
