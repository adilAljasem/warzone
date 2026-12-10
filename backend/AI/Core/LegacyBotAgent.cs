using Warzone;

namespace Warzone.AI.Core;

/// <summary>
/// Adapter wrapping the existing imperative BotController + LogisticsWorld.BotAct logic
/// so it executes through the unified BotOrchestrator without altering legacy behavior.
/// </summary>
internal sealed class LegacyBotAgent : IBotAgent
{
    public BotEngineKind Kind => BotEngineKind.Legacy;

    public void Act(in BotTurnContext context)
    {
        var player = context.Player;
        var room = context.Room;
        var world = context.World;
        var diff = context.Difficulty;
        var resourceSpeed = room.Settings.ResourceSpeed;

        BotController.Act(room, player, diff, resourceSpeed);
        BotController.ActSocial(room, player);
        if (diff == BotDifficulty.Hard || context.ElapsedSeconds > 8)
            world.BotAct(player.Id, room, player.Personality!.Value, diff, resourceSpeed);
    }
}
