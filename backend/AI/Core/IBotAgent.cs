using Warzone;
using Warzone.AI.Adapters;
using Warzone.AI.Spatial;

namespace Warzone.AI.Core;

/// <summary>
/// Per-turn immutable context passed to an IBotAgent implementation.
/// Intentionally excludes raw LogisticsWorld and GameRoom references so AI modules
/// can only read through IWorldReadContext and act through ArmyCommandGate / BotCommandDispatcher.
/// </summary>
internal readonly record struct BotTurnContext(
    IWorldReadContext ReadContext,
    IGameCommands Commands,
    RoomPlayer Player,
    BotDifficulty Difficulty,
    double ElapsedSeconds,
    WorldIntelCache IntelCache,
    BotBlackboard Blackboard);

/// <summary>
/// Pluggable bot decision agent interface (default: UtilityV2BotAgent).
/// </summary>
internal interface IBotAgent
{
    void Act(in BotTurnContext context);
}
