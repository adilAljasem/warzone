using Warzone;
using Warzone.AI.Adapters;
using Warzone.AI.Spatial;

namespace Warzone.AI.Core;

/// <summary>
/// Per-turn immutable context passed to an IBotAgent implementation.
/// </summary>
internal readonly record struct BotTurnContext(
    GameRoom? Room,
    LogisticsWorld World,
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
