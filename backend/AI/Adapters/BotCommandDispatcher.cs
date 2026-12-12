using Warzone;

namespace Warzone.AI.Adapters;

/// <summary>
/// Clean, pre-validated command adapter for UtilityV2 AI modules.
/// Captures CommandResult.EntityId directly on DispatchArmy / PostMarketOffer so follow-up
/// orders never rely on fragile armies.LastOrDefault() lookups.
/// </summary>
internal readonly struct BotCommandDispatcher(IGameCommands commands)
{
    public CommandResult Execute(Guid actorId, GameCommand command) =>
        commands.Execute(actorId, command);

    public CommandResult DispatchArmy(
        Guid actorId,
        Guid sourceVillageId,
        IReadOnlyDictionary<string, int> formation,
        Position destination,
        Guid? destinationId = null,
        AttackObjective objective = AttackObjective.Raid,
        OasisMode oasisMode = OasisMode.Capture,
        AfterAttack afterAttack = AfterAttack.Hold,
        bool autoSupply = true,
        int escorts = 0,
        bool reinforcement = false,
        bool camp = false,
        bool loadedOnly = true)
    {
        var total = 0;
        string? firstUnitId = null;
        foreach (var kv in formation)
        {
            if (kv.Value <= 0) continue;
            total += kv.Value;
            firstUnitId ??= kv.Key;
        }
        if (total <= 0 || firstUnitId is null)
            return new(Guid.Empty, false, "empty_formation", "Formation has no units.");

        return commands.Execute(actorId, new GameCommand(
            RequestId: Guid.NewGuid(),
            Kind: CommandKind.DispatchArmy,
            TargetId: sourceVillageId,
            Quantity: total,
            Enabled: autoSupply,
            X: Math.Clamp(destination.X, LogisticsWorld.MapMinimum, LogisticsWorld.MapMaximum),
            Y: Math.Clamp(destination.Y, LogisticsWorld.MapMinimum, LogisticsWorld.MapMaximum),
            UnitId: firstUnitId,
            Wagons: 0,
            Escorts: escorts,
            DestinationId: destinationId,
            Objective: objective,
            Formation: formation,
            AfterAttack: afterAttack,
            Reinforcement: reinforcement,
            OasisMode: oasisMode,
            Camp: camp,
            LoadedOnly: loadedOnly));
    }

    public CommandResult AttackArmy(Guid actorId, Guid armyId, Guid targetArmyId, IReadOnlyDictionary<string, int>? formation = null) =>
        commands.Execute(actorId, new GameCommand(
            RequestId: Guid.NewGuid(),
            Kind: CommandKind.AttackArmy,
            TargetId: armyId,
            DestinationId: targetArmyId,
            Formation: formation));

    public CommandResult BeginSiege(
        Guid actorId,
        Guid armyId,
        Guid targetVillageId,
        AttackObjective objective,
        AfterAttack afterAttack = AfterAttack.Hold,
        IReadOnlyDictionary<string, int>? formation = null) =>
        commands.Execute(actorId, new GameCommand(
            RequestId: Guid.NewGuid(),
            Kind: CommandKind.BeginSiege,
            TargetId: armyId,
            DestinationId: targetVillageId,
            Objective: objective,
            Formation: formation,
            AfterAttack: afterAttack));

    public CommandResult CaptureCastle(Guid actorId, Guid armyId, IReadOnlyDictionary<string, int>? formation = null) =>
        commands.Execute(actorId, new GameCommand(
            RequestId: Guid.NewGuid(),
            Kind: CommandKind.CaptureCastle,
            TargetId: armyId,
            Formation: formation));

    public CommandResult OrderOasis(
        Guid actorId,
        Guid armyId,
        Guid oasisId,
        OasisMode mode,
        AfterAttack afterAttack = AfterAttack.Hold,
        IReadOnlyDictionary<string, int>? formation = null)
    {
        var kind = mode switch
        {
            OasisMode.Burn => CommandKind.BurnOasis,
            OasisMode.Blockade => CommandKind.BesiegeOasis,
            _ => CommandKind.CaptureOasis
        };
        return commands.Execute(actorId, new GameCommand(
            RequestId: Guid.NewGuid(),
            Kind: kind,
            TargetId: armyId,
            DestinationId: oasisId,
            Formation: formation,
            AfterAttack: afterAttack,
            OasisMode: mode));
    }

    public CommandResult InterceptConvoy(Guid actorId, Guid armyId, Guid convoyId, IReadOnlyDictionary<string, int>? formation = null) =>
        commands.Execute(actorId, new GameCommand(
            RequestId: Guid.NewGuid(),
            Kind: CommandKind.InterceptConvoy,
            TargetId: armyId,
            DestinationId: convoyId,
            Formation: formation));

    public CommandResult Reinforce(Guid actorId, Guid armyId, Guid siteId, IReadOnlyDictionary<string, int>? formation = null) =>
        commands.Execute(actorId, new GameCommand(
            RequestId: Guid.NewGuid(),
            Kind: CommandKind.Reinforce,
            TargetId: armyId,
            DestinationId: siteId,
            Formation: formation));

    public CommandResult CampArmy(Guid actorId, Guid armyId, Position site, bool loadedOnly = true, IReadOnlyDictionary<string, int>? formation = null) =>
        commands.Execute(actorId, new GameCommand(
            RequestId: Guid.NewGuid(),
            Kind: CommandKind.CampArmy,
            TargetId: armyId,
            X: Math.Clamp(site.X, LogisticsWorld.MapMinimum, LogisticsWorld.MapMaximum),
            Y: Math.Clamp(site.Y, LogisticsWorld.MapMinimum, LogisticsWorld.MapMaximum),
            Formation: formation,
            LoadedOnly: loadedOnly));

    public CommandResult MoveArmy(Guid actorId, Guid armyId, Position destination, IReadOnlyDictionary<string, int>? formation = null) =>
        commands.Execute(actorId, new GameCommand(
            RequestId: Guid.NewGuid(),
            Kind: CommandKind.MoveArmy,
            TargetId: armyId,
            X: Math.Clamp(destination.X, LogisticsWorld.MapMinimum, LogisticsWorld.MapMaximum),
            Y: Math.Clamp(destination.Y, LogisticsWorld.MapMinimum, LogisticsWorld.MapMaximum),
            Formation: formation));

    public CommandResult RecallArmy(Guid actorId, Guid armyId) =>
        commands.Execute(actorId, new GameCommand(
            RequestId: Guid.NewGuid(),
            Kind: CommandKind.RecallArmy,
            TargetId: armyId));

    public CommandResult Scout(Guid actorId, Guid armyId, Guid targetId) =>
        commands.Execute(actorId, new GameCommand(
            RequestId: Guid.NewGuid(),
            Kind: CommandKind.Scout,
            TargetId: armyId,
            DestinationId: targetId));

    public CommandResult MergeArmies(Guid actorId, Guid primaryArmyId, Guid[] targetIds) =>
        commands.Execute(actorId, new GameCommand(
            RequestId: Guid.NewGuid(),
            Kind: CommandKind.MergeArmies,
            TargetId: primaryArmyId,
            TargetIds: targetIds));

    public CommandResult RelocateVillage(Guid actorId, Guid villageId, Position destination) =>
        commands.Execute(actorId, new GameCommand(
            RequestId: Guid.NewGuid(),
            Kind: CommandKind.RelocateVillage,
            TargetId: villageId,
            X: Math.Clamp(destination.X, LogisticsWorld.MapMinimum + 60, LogisticsWorld.MapMaximum - 60),
            Y: Math.Clamp(destination.Y, LogisticsWorld.MapMinimum + 60, LogisticsWorld.MapMaximum - 60)));

    public CommandResult ConfigureSupply(
        Guid actorId,
        Guid armyId,
        bool enabled,
        int wagons = 0,
        int escorts = 0,
        Guid? sourceVillageId = null) =>
        commands.Execute(actorId, new GameCommand(
            RequestId: Guid.NewGuid(),
            Kind: CommandKind.ConfigureSupply,
            TargetId: armyId,
            Enabled: enabled,
            Wagons: Math.Clamp(wagons, 0, 20),
            Escorts: Math.Clamp(escorts, 0, 100),
            SourceVillageId: sourceVillageId));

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

    public CommandResult DispatchAndAttack(
        Guid actorId,
        Guid sourceVillageId,
        IReadOnlyDictionary<string, int> formation,
        Position targetPos,
        Guid targetArmyId)
    {
        var dispatched = DispatchArmy(actorId, sourceVillageId, formation, targetPos);
        if (!dispatched.Accepted || dispatched.EntityId is not { } armyId) return dispatched;
        var attack = AttackArmy(actorId, armyId, targetArmyId);
        return attack with { EntityId = armyId };
    }

    public CommandResult DispatchAndIntercept(
        Guid actorId,
        Guid sourceVillageId,
        IReadOnlyDictionary<string, int> formation,
        Position convoyPos,
        Guid convoyId)
    {
        var dispatched = DispatchArmy(actorId, sourceVillageId, formation, convoyPos);
        if (!dispatched.Accepted || dispatched.EntityId is not { } armyId) return dispatched;
        var intercept = InterceptConvoy(actorId, armyId, convoyId);
        return intercept with { EntityId = armyId };
    }

    public CommandResult DispatchAndScout(
        Guid actorId,
        Guid sourceVillageId,
        Position homePos,
        IReadOnlyDictionary<string, int> scoutFormation,
        Guid targetId)
    {
        var dispatched = DispatchArmy(actorId, sourceVillageId, scoutFormation, homePos, autoSupply: false, escorts: 0);
        if (!dispatched.Accepted || dispatched.EntityId is not { } armyId) return dispatched;
        var scout = Scout(actorId, armyId, targetId);
        return scout with { EntityId = armyId };
    }
}
