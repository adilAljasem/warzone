using Warzone;
using Warzone.AI.Adapters;
using Warzone.AI.Spatial;

namespace Warzone.AI.Core;

internal readonly record struct BotTurnContext(
    GameRoom Room,
    LogisticsWorld World,
    IWorldReadContext ReadContext,
    IGameCommands Commands,
    RoomPlayer Player,
    BotDifficulty Difficulty,
    double ElapsedSeconds,
    WorldIntelCache IntelCache,
    BotBlackboard Blackboard);

internal interface IBotAgent
{
    BotEngineKind Kind { get; }
    void Act(in BotTurnContext context);
}
