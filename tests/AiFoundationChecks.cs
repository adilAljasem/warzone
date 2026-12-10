using Warzone;
using Warzone.AI.Adapters;
using Warzone.AI.Core;

internal static class AiFoundationChecks
{
    public static int Run()
    {
        var checks = 0;
        void Check(bool condition, string message) { if (!condition) throw new Exception(message); checks++; }

        // 1. Zero-allocation VillageEconomy hooks, ResourceSpeed accuracy, TryStartTraining AutoQueue, and Besieged upgrade guard
        {
            var owner = Guid.NewGuid();
            var eco = new VillageEconomy(owner, TribeType.Romans, new(1000, 1000));
            Check(eco.RawGarrison.GetValueOrDefault("romans-infantry") == 20, "RawGarrison exposes starter infantry without Snapshot");
            Check(eco.ActiveJobs.Count == 0 && !eco.HasJobInLane("Barracks") && eco.JobCountInLane("Barracks") == 0, "ActiveJobs and lane helpers start empty");
            Check(eco.WoundedCount == 0, "WoundedCount starts at zero");

            var net1x = eco.NetWheatPerMinute(1.0);
            var net3x = eco.NetWheatPerMinute(3.0);
            Check(net3x > net1x + 500, $"NetWheatPerMinute respects ResourceSpeed (1x={net1x:0}, 3x={net3x:0})");
            Check(Math.Abs(eco.NetWheatPerMinute(3.0) - eco.Production(3.0).Single(p => p.Resource == "Wheat").NetPerMinute) < 0.001,
                "NetWheatPerMinute matches Production(resourceSpeed) exactly");

            var mainHall = eco.Village.Buildings.Single(b => b.Type == BuildingType.MainHall);
            var barracks = eco.Village.Buildings.Single(b => b.Type == BuildingType.Barracks);
            var infantry = eco.Training.Single(t => t.Unit.Role == UnitRole.Infantry);
            var swordsman = eco.Training.Single(t => t.Unit.Role == UnitRole.Swordsman);
            Check(eco.IsUnlocked(infantry) && !eco.IsUnlocked(swordsman), "IsUnlocked reflects facility level requirements");
            Check(eco.GetEffectiveUpgradeCost(mainHall) is not null && eco.GetTrainingCost(infantry, 5).Total > 0, "Cost helpers return valid costs");
            Check(eco.CanUpgrade(mainHall), "CanUpgrade allows MainHall when affordable and unbesieged");
            Check(!eco.CanUpgrade(barracks), "CanUpgrade enforces MainHall level cap");

            eco.Besieged = true;
            Check(!eco.CanUpgrade(mainHall), "CanUpgrade blocks building upgrades while Besieged");

            // BotController.ActEconomy must not attempt building upgrades when Besieged
            var attemptedBuildingUpgrade = false;
            var spyCmds = new SpyCommands(cmd =>
            {
                if (cmd.Kind == CommandKind.Upgrade && eco.Village.Buildings.Any(b => b.QueueId == cmd.TargetId))
                    attemptedBuildingUpgrade = true;
                return new CommandResult(cmd.RequestId, false, "siege", "Blocked");
            });
            BotController.ActEconomy(spyCmds, owner, eco.Snapshot(3.0), BotPersonality.Defensive, BotDifficulty.Hard);
            Check(!attemptedBuildingUpgrade, "BotController.ActEconomy does not attempt building upgrades while Besieged");
            eco.Besieged = false;

            // AutoQueue via TryStartTraining handles empty resources without throwing and resumes once resources recover
            eco.Apply(new(Guid.NewGuid(), CommandKind.SetAutoQueue, infantry.QueueId, Enabled: true), 0);
            eco.Pay(eco.Resources); // Drain all resources to 0
            eco.Advance(0.25, 0.25, 1.0);
            Check(eco.ActiveJobs.Count == 0, "AutoQueue skips cleanly via TryStartTraining when resources are empty");
            eco.AddResources(new(500, 500, 500, 500));
            eco.Advance(0.25, 0.50, 1.0);
            Check(eco.ActiveJobs.Count == 1 && eco.HasJobInLane("Barracks"), "AutoQueue starts batch as soon as resources cover cost");
        }

        // 2. CommandResult.EntityId on DispatchArmy & PostMarketOffer
        {
            var host = Guid.NewGuid();
            var room = new GameRoom(host, "Host", TribeType.Romans, "EntityIdTest",
                new(Capacity: 8, DurationMinutes: 30, ShieldMinutes: 0, ResourceSpeed: 2, BotCount: 7, BotDifficulty.Normal),
                DateTimeOffset.UtcNow);
            room.SetReady(host, true);
            room.Start(host, _ => true);

            var ecoSnap = room.Snapshot(host, _ => true).Economy!;
            var dispatchRes = room.Execute(host, new(Guid.NewGuid(), CommandKind.DispatchArmy, ecoSnap.VillageId,
                Quantity: 5, Enabled: false, X: 2250, Y: 2250, UnitId: "romans-infantry", Wagons: 1));
            Check(dispatchRes.Accepted && dispatchRes.EntityId is { } dispatchedId && dispatchedId != Guid.Empty,
                "DispatchArmy returns created Army.Id in CommandResult.EntityId");
            var armyId = dispatchRes.EntityId!.Value;
            Check(room.Snapshot(host, _ => true).World!.Armies.Any(a => a.Id == armyId),
                "Returned DispatchArmy EntityId matches the spawned army");

            var offerRes = room.Execute(host, new(Guid.NewGuid(), CommandKind.PostMarketOffer, ecoSnap.VillageId,
                OfferResource: ResourceType.Wood, OfferAmount: 200, AskResource: ResourceType.Iron, AskAmount: 200));
            Check(offerRes.Accepted && offerRes.EntityId is { } postedId && postedId != Guid.Empty,
                "PostMarketOffer returns created MarketOffer.Id in CommandResult.EntityId");
            var offerId = offerRes.EntityId!.Value;
            Check(room.Snapshot(host, _ => true).World!.MarketOffers.Any(o => o.Id == offerId),
                "Returned PostMarketOffer EntityId matches the posted offer");

            var upgradeRes = room.Execute(host, new(Guid.NewGuid(), CommandKind.Upgrade,
                ecoSnap.Targets.First(t => t.Name == "MainHall").Id));
            Check(upgradeRes.Accepted && upgradeRes.EntityId is null, "Non-creating commands leave EntityId null");
        }

        // 3. ScoutedSites tracking for Villages and Oases (with expiry & forces snapshot)
        {
            var p1 = new VillageEconomy(Guid.NewGuid(), TribeType.Romans, new(1000, 1000));
            var p2 = new VillageEconomy(Guid.NewGuid(), TribeType.Greeks, new(1200, 1000));
            p1.ReceiveGift([new(BaseUnit.Create(GameCatalog.Units["romans-scout"]), 5)]);
            var world = new LogisticsWorld([p1, p2], terrainSeed: 42);
            var now = 0d;

            var scoutDispatchId = world.ApplyWithResult(p1.Village.OwnerId, new(Guid.NewGuid(), CommandKind.DispatchArmy, p1.Village.Id,
                Quantity: 3, Enabled: false, X: p1.Village.Position.X, Y: p1.Village.Position.Y,
                Formation: new Dictionary<string, int> { ["romans-scout"] = 3 }, Wagons: 0), now, 0);
            Check(scoutDispatchId.HasValue, "ApplyWithResult returns scout army ID");
            var scoutArmyId = scoutDispatchId!.Value;

            world.Apply(p1.Village.OwnerId, new(Guid.NewGuid(), CommandKind.Scout, scoutArmyId, DestinationId: p2.Village.Id), now, 0);
            for (var i = 0; i < 120 && !world.IsScoutedBy(p1.Village.OwnerId, p2.Village.Id); i++)
            {
                now += 0.25;
                world.Advance(0.25, now, 0, 3600);
            }
            Check(world.IsScoutedBy(p1.Village.OwnerId, p2.Village.Id), "Scouted village is tracked by IsScoutedBy");
            Check(world.TryGetScoutedSite(p1.Village.OwnerId, p2.Village.Id, out var villageIntel) && villageIntel is not null
                && villageIntel.Kind == "Village" && villageIntel.OwnerId == p2.Village.OwnerId
                && villageIntel.Forces.GetValueOrDefault("greeks-infantry") == 20,
                "TryGetScoutedSite exposes village force snapshot and metadata");

            // Also verify oasis scouting
            var nearestOasis = world.ReadOases.OrderBy(o => LogisticsWorld.Distance(p1.Village.Position, o.Position)).First();
            var scout2Id = world.ApplyWithResult(p1.Village.OwnerId, new(Guid.NewGuid(), CommandKind.DispatchArmy, p1.Village.Id,
                Quantity: 2, Enabled: false, X: p1.Village.Position.X, Y: p1.Village.Position.Y,
                Formation: new Dictionary<string, int> { ["romans-scout"] = 2 }, Wagons: 0), now, 0)!.Value;
            world.Apply(p1.Village.OwnerId, new(Guid.NewGuid(), CommandKind.Scout, scout2Id, DestinationId: nearestOasis.Id), now, 0);
            for (var i = 0; i < 400 && !world.IsScoutedBy(p1.Village.OwnerId, nearestOasis.Id); i++)
            {
                now += 0.25;
                world.Advance(0.25, now, 0, 3600);
            }
            Check(world.TryGetScoutedSite(p1.Village.OwnerId, nearestOasis.Id, out var oasisIntel) && oasisIntel is not null
                && oasisIntel.Kind == "Oasis",
                "TryGetScoutedSite tracks scouted oases");

            // Advance past 120s TTL so village intel expires cleanly
            var expiryTarget = villageIntel!.ExpiresAt + 1.0;
            while (now < expiryTarget)
            {
                now += 0.25;
                world.Advance(0.25, now, 0, 3600);
            }
            Check(!world.IsScoutedBy(p1.Village.OwnerId, p2.Village.Id), "Expired village scout intel is automatically pruned");
        }

        // 4. BotOrchestrator staggering on Hard bots, IWorldReadContext, and BotEngineKind feature-flag dispatch
        {
            var settings = new RoomSettings(Capacity: 12, DurationMinutes: 30, ShieldMinutes: 5, ResourceSpeed: 3, BotCount: 12, BotDifficulty: BotDifficulty.Hard);
            var room = GameRoom.CreateBotMatch("StaggerTest", settings, DateTimeOffset.UtcNow, speedMultiplier: 1);

            var bots = room.Players.Values.Where(p => p.IsBot).ToArray();
            Check(bots.Length == 12, "Bot match spawned 12 Hard bots");
            Check(bots.All(b => room.BotEngineFor(b.Id) == BotEngineKind.UtilityV2), "All bots default to BotEngineKind.UtilityV2");

            var slot1Count = bots.Count(b => Math.Abs(b.NextBotAction - 0.25) < 0.001);
            var slot2Count = bots.Count(b => Math.Abs(b.NextBotAction - 0.50) < 0.001);
            Check(slot1Count == 6 && slot2Count == 6,
                $"Hard bots are evenly staggered across 0.25s and 0.50s ticks (observed {slot1Count} / {slot2Count})");

            // Switch half the bots (3 from each stagger slot) to Legacy, register a custom UtilityV2 probe for the rest,
            // and verify isolated dispatch + IWorldReadContext
            var v2Probe = new ProbeUtilityV2Agent();
            room.BotOrchestrator.RegisterAgent(v2Probe);
            var selectedLegacy = bots.Where(b => Math.Abs(b.NextBotAction - 0.25) < 0.001).Take(3)
                .Concat(bots.Where(b => Math.Abs(b.NextBotAction - 0.50) < 0.001).Take(3));
            foreach (var b in selectedLegacy)
                room.SetBotEngine(b.Id, BotEngineKind.Legacy);

            Check(bots.Count(b => room.BotEngineFor(b.Id) == BotEngineKind.UtilityV2) == 6, "Half the bots remain on UtilityV2");
            room.Advance(0.25); // t = 0.25
            var afterTick1 = v2Probe.Calls;
            Check(afterTick1 == 3, $"Exactly 3 of 6 UtilityV2 Hard bots acted on tick 1 (observed {afterTick1})");
            room.Advance(0.25); // t = 0.50
            var afterTick2 = v2Probe.Calls;
            Check(afterTick2 == 6, $"Remaining 3 UtilityV2 Hard bots acted on tick 2 (observed {afterTick2})");
            Check(v2Probe.LastSeenResourceSpeed == 3.0 && v2Probe.LastSeenVillageCount == 12,
                "IWorldReadContext exposes accurate ResourceSpeed and Villages to IBotAgent");
        }

        return checks;
    }

    private sealed class SpyCommands(Func<GameCommand, CommandResult> handler) : IGameCommands
    {
        public CommandResult Execute(Guid actorId, GameCommand command) => handler(command);
    }

    private sealed class ProbeUtilityV2Agent : IBotAgent
    {
        public BotEngineKind Kind => BotEngineKind.UtilityV2;
        public int Calls { get; private set; }
        public double LastSeenResourceSpeed { get; private set; }
        public int LastSeenVillageCount { get; private set; }

        public void Act(in BotTurnContext context)
        {
            Calls++;
            LastSeenResourceSpeed = context.ReadContext.ResourceSpeed;
            LastSeenVillageCount = context.ReadContext.Villages.Count;
        }
    }
}
