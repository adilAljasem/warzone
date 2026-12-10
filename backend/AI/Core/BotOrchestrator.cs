using Warzone;
using Warzone.AI.Adapters;
using Warzone.AI.Spatial;

namespace Warzone.AI.Core;

/// <summary>
/// Coordinates per-room bot execution with staggered time-slicing across ticks,
/// owns the shared per-room WorldIntelCache and per-bot BotBlackboards, and
/// dispatches each bot to its configured IBotAgent engine (Legacy vs. UtilityV2).
/// </summary>
internal sealed class BotOrchestrator
{
    private readonly Dictionary<BotEngineKind, IBotAgent> agents = [];
    private readonly Dictionary<Guid, BotBlackboard> blackboards = [];
    private readonly IBotAgent fallbackAgent;
    private readonly List<RoomPlayer> dueBuffer = [];

    public WorldIntelCache IntelCache { get; } = new();

    public BotOrchestrator()
    {
        fallbackAgent = new LegacyBotAgent();
        agents[BotEngineKind.Legacy] = fallbackAgent;
        agents[BotEngineKind.UtilityV2] = new UtilityV2BotAgent();
    }

    public void RegisterAgent(IBotAgent agent)
    {
        ArgumentNullException.ThrowIfNull(agent);
        agents[agent.Kind] = agent;
    }

    public IBotAgent ResolveAgent(BotEngineKind kind) =>
        agents.TryGetValue(kind, out var agent) ? agent : fallbackAgent;

    public BotBlackboard GetOrCreateBlackboard(Guid playerId)
    {
        if (!blackboards.TryGetValue(playerId, out var board))
        {
            board = new BotBlackboard(playerId);
            blackboards[playerId] = board;
        }
        return board;
    }

    public string? GetBotStanceLabel(Guid playerId) =>
        blackboards.TryGetValue(playerId, out var board) && board.CurrentPlan.EvaluatedAt >= 0
            ? board.StanceLabel
            : null;

    public string? GetArmyMissionLabel(Guid ownerId, Guid armyId) =>
        blackboards.TryGetValue(ownerId, out var board)
            ? board.GetArmyMissionTag(armyId)
            : null;

    public static double ActionInterval(BotDifficulty difficulty) => difficulty switch
    {
        BotDifficulty.Easy => 8.0,
        BotDifficulty.Hard => 0.5,
        _ => 4.0
    };

    public static double ComputeInitialActionTime(int difficultyOrdinal, BotDifficulty difficulty)
    {
        const double tick = GameLoop.StepSeconds;
        var interval = ActionInterval(difficulty);
        var slots = Math.Max(1, (int)Math.Round(interval / tick));
        if (difficulty == BotDifficulty.Hard)
            return ((difficultyOrdinal % slots) + 1) * tick;
        return 1.0 + (difficultyOrdinal % slots) * tick;
    }

    public void InitializeSchedule(IEnumerable<RoomPlayer> orderedPlayers, BotDifficulty roomDifficulty)
    {
        IntelCache.Invalidate();
        blackboards.Clear();

        var hardSeq = 0;
        var normalSeq = 0;
        var easySeq = 0;
        foreach (var player in orderedPlayers)
        {
            var diff = player.EffectiveDifficulty(roomDifficulty);
            var ordinal = diff switch
            {
                BotDifficulty.Hard => hardSeq++,
                BotDifficulty.Easy => easySeq++,
                _ => normalSeq++
            };
            player.NextBotAction = ComputeInitialActionTime(ordinal, diff);
        }
    }

    public static void ScheduleAbandonedPlayer(RoomPlayer player, double elapsedSeconds)
    {
        if (player.NextBotAction <= elapsedSeconds)
            player.NextBotAction = elapsedSeconds + GameLoop.StepSeconds;
    }

    public void Tick(GameRoom room, LogisticsWorld world, IWorldReadContext readContext, double elapsedSeconds)
    {
        dueBuffer.Clear();
        var totalBots = 0;
        var needsSharedIntel = false;

        foreach (var player in room.Players.Values)
        {
            if (!player.IsBot) continue;
            totalBots++;
            if (player.NextBotAction <= elapsedSeconds)
            {
                dueBuffer.Add(player);
                if (player.BotEngine != BotEngineKind.Legacy)
                    needsSharedIntel = true;
            }
        }

        if (dueBuffer.Count == 0) return;

        // Soft per-tick time-slicing guard: cap bursts to half the room's bots (min 4)
        // so staggered bots cannot pile up into a single lock-holding spike.
        var maxBotsThisTick = Math.Max(4, (totalBots + 1) / 2);
        if (dueBuffer.Count > maxBotsThisTick)
        {
            dueBuffer.Sort(static (a, b) => a.NextBotAction.CompareTo(b.NextBotAction));
            for (var i = maxBotsThisTick; i < dueBuffer.Count; i++)
                dueBuffer[i].NextBotAction = elapsedSeconds + GameLoop.StepSeconds;
        }

        // Refresh shared room intel at most once per 0.5s window across all non-Legacy bots
        if (needsSharedIntel)
            IntelCache.EnsureFresh(readContext);

        var runCount = Math.Min(dueBuffer.Count, maxBotsThisTick);
        for (var i = 0; i < runCount; i++)
        {
            var player = dueBuffer[i];
            player.Economy = world.Primary(player.Id);
            if (player.Economy is null) continue;

            var diff = player.EffectiveDifficulty(room.Settings.BotDifficulty);
            var agent = ResolveAgent(player.BotEngine);
            var blackboard = GetOrCreateBlackboard(player.Id);
            var turn = new BotTurnContext(room, world, readContext, room, player, diff, elapsedSeconds, IntelCache, blackboard);
            agent.Act(in turn);
            player.NextBotAction = elapsedSeconds + ActionInterval(diff);
        }
    }
}
