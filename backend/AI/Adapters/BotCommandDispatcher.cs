using Warzone;

namespace Warzone.AI.Adapters;

/// <summary>
/// Non-army command adapter for EconomyBrain and DiplomacyBrain.
/// Architectural invariant: ALL army movement, combat, dispatch, merge, and recall commands
/// MUST go exclusively through Warzone.AI.Core.ArmyCommandGate (compile-time enforced).
/// </summary>
internal readonly struct BotCommandDispatcher(IGameCommands commands)
{
    public CommandResult Execute(Guid actorId, GameCommand command) =>
        commands.Execute(actorId, command);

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
}
