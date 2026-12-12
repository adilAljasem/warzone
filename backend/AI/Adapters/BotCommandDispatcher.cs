using Warzone;

namespace Warzone.AI.Adapters;

/// <summary>
/// Strictly typed non-army command adapter for EconomyBrain and DiplomacyBrain.
/// Architectural invariants (compile-time enforced):
/// 1. Exposes NO raw Execute(GameCommand) escape hatch.
/// 2. Exposes NO army movement, combat, dispatch, merge, or recall commands —
///    ALL army commands MUST go exclusively through Warzone.AI.Core.ArmyCommandGate.
/// </summary>
internal readonly struct BotCommandDispatcher(IGameCommands commands)
{
    // ---- Economy & Village Commands ----

    public CommandResult Upgrade(Guid actorId, Guid queueId) =>
        commands.Execute(actorId, new GameCommand(
            RequestId: Guid.NewGuid(),
            Kind: CommandKind.Upgrade,
            TargetId: queueId));

    public CommandResult Train(Guid actorId, Guid queueId, int quantity) =>
        commands.Execute(actorId, new GameCommand(
            RequestId: Guid.NewGuid(),
            Kind: CommandKind.Train,
            TargetId: queueId,
            Quantity: quantity));

    public CommandResult SetAutoQueue(Guid actorId, Guid queueId, bool enabled) =>
        commands.Execute(actorId, new GameCommand(
            RequestId: Guid.NewGuid(),
            Kind: CommandKind.SetAutoQueue,
            TargetId: queueId,
            Enabled: enabled));

    public CommandResult SwapMarket(Guid actorId, Guid villageId, ResourceType offerResource, ResourceType askResource, long askAmount) =>
        commands.Execute(actorId, new GameCommand(
            RequestId: Guid.NewGuid(),
            Kind: CommandKind.SwapMarket,
            TargetId: villageId,
            OfferResource: offerResource,
            AskResource: askResource,
            AskAmount: askAmount));

    public CommandResult DisbandTroops(Guid actorId, Guid villageId, IReadOnlyDictionary<string, int> formation) =>
        commands.Execute(actorId, new GameCommand(
            RequestId: Guid.NewGuid(),
            Kind: CommandKind.DisbandTroops,
            TargetId: villageId,
            Formation: formation));

    public CommandResult SetOasisTransport(Guid actorId, Guid oasisId, bool enabled) =>
        commands.Execute(actorId, new GameCommand(
            RequestId: Guid.NewGuid(),
            Kind: CommandKind.SetOasisTransport,
            TargetId: oasisId,
            Enabled: enabled));

    public CommandResult CollectOasis(Guid actorId, Guid oasisId) =>
        commands.Execute(actorId, new GameCommand(
            RequestId: Guid.NewGuid(),
            Kind: CommandKind.CollectOasis,
            TargetId: oasisId));

    public CommandResult UpgradeOasis(Guid actorId, Guid oasisId, bool wall) =>
        commands.Execute(actorId, new GameCommand(
            RequestId: Guid.NewGuid(),
            Kind: wall ? CommandKind.UpgradeOasisWall : CommandKind.UpgradeOasisLevel,
            TargetId: oasisId));

    public CommandResult PostMarketOffer(
        Guid actorId,
        Guid villageId,
        ResourceType offerResource,
        long offerAmount,
        ResourceType askResource,
        long askAmount) =>
        commands.Execute(actorId, new GameCommand(
            RequestId: Guid.NewGuid(),
            Kind: CommandKind.PostMarketOffer,
            TargetId: villageId,
            OfferResource: offerResource,
            OfferAmount: offerAmount,
            AskResource: askResource,
            AskAmount: askAmount));

    public CommandResult CancelMarketOffer(Guid actorId, Guid offerId) =>
        commands.Execute(actorId, new GameCommand(
            RequestId: Guid.NewGuid(),
            Kind: CommandKind.CancelMarketOffer,
            TargetId: offerId));

    public CommandResult AcceptMarketOffer(Guid actorId, Guid buyerVillageId, Guid offerId) =>
        commands.Execute(actorId, new GameCommand(
            RequestId: Guid.NewGuid(),
            Kind: CommandKind.AcceptMarketOffer,
            TargetId: buyerVillageId,
            DestinationId: offerId));

    public CommandResult SendResources(
        Guid actorId,
        Guid sourceVillageId,
        Guid destinationVillageId,
        Resources shipment) =>
        commands.Execute(actorId, new GameCommand(
            RequestId: Guid.NewGuid(),
            Kind: CommandKind.SendResources,
            TargetId: sourceVillageId,
            DestinationId: destinationVillageId,
            Shipment: shipment));

    // ---- Diplomacy Commands ----

    public CommandResult RespondAlliance(Guid actorId, Guid requestId, bool accept) =>
        commands.Execute(actorId, new GameCommand(
            RequestId: Guid.NewGuid(),
            Kind: CommandKind.RespondAlliance,
            TargetId: requestId,
            Enabled: accept));

    public CommandResult ProposeAlliance(Guid actorId, Guid targetPlayerId) =>
        commands.Execute(actorId, new GameCommand(
            RequestId: Guid.NewGuid(),
            Kind: CommandKind.ProposeAlliance,
            TargetId: targetPlayerId));

    public CommandResult BreakAlliance(Guid actorId, Guid targetPlayerId) =>
        commands.Execute(actorId, new GameCommand(
            RequestId: Guid.NewGuid(),
            Kind: CommandKind.BreakAlliance,
            TargetId: targetPlayerId));
}
