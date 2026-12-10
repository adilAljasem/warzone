using System.Diagnostics;
using Warzone;
using Warzone.AI.Adapters;
using Warzone.AI.Core;
using Warzone.AI.Domains;
using Warzone.AI.Spatial;

internal static class AiMilitaryAndMicroChecks
{
    public static int Run()
    {
        var checks = 0;
        void Check(bool condition, string message) { if (!condition) throw new Exception(message); checks++; }

        // 1. StrategicDirector transitions: Boom -> CastlePrep -> CastleContest + instant Defend interrupt on siege
        {
            var settings = new RoomSettings(Capacity: 8, DurationMinutes: 30, ShieldMinutes: 10, ResourceSpeed: 2, BotCount: 8, BotDifficulty: BotDifficulty.Hard, CastleUnlockMinutes: 10);
            var room = GameRoom.CreateBotMatch("DirectorTest", settings, DateTimeOffset.UtcNow, speedMultiplier: 1);
            var bot = room.Players.Values.First(p => p.IsBot);

            // During early shield (t = 1s): Boom
            for (var i = 0; i < 4; i++) room.Advance(0.25);
            var bb = room.BotOrchestrator.GetOrCreateBlackboard(bot.Id);
            Check(bb.CurrentPlan.Stance == StrategicStance.Boom,
                $"During early shield protection, StrategicDirector selects Boom (observed {bb.CurrentPlan.Stance})");

            // Advance to CastlePrep window (Castle unlocks at 600s -> prep starts at 450s, check at ~500s)
            for (var i = 0; i < 2000; i++) room.Advance(0.25); // t = 501s
            var prepStance = bb.CurrentPlan.Stance;
            Check(prepStance == StrategicStance.CastlePrep,
                $"Within 150s before Castle unlock, unbesieged bot enters CastlePrep (observed {prepStance})");

            // Advance past Castle unlock (600s -> 608s): CastleContest
            for (var i = 0; i < 428; i++) room.Advance(0.25); // t = 608s
            var aliveBot = room.Players.Values.FirstOrDefault(p => p.IsBot && p.Economy is { Besieged: false }
                && room.BotOrchestrator.GetOrCreateBlackboard(p.Id).CurrentPlan.Stance == StrategicStance.CastleContest);
            Check(aliveBot is not null, "Once Crown Keep opens, unbesieged bots transition to CastleContest");

            // Instant Defend interrupt when home becomes Besieged (even inside re-eval cooldown!)
            var eco = aliveBot!.Economy!;
            eco.Besieged = true;
            room.Advance(0.25);
            room.Advance(0.25);
            var defendStance = room.BotOrchestrator.GetOrCreateBlackboard(aliveBot.Id).CurrentPlan.Stance;
            Check(defendStance == StrategicStance.Defend,
                $"Besieged village immediately interrupts StrategicDirector to Defend (observed {defendStance})");
            eco.Besieged = false;
        }

        // 2. FormationPlanner speed homogeneity & long-march supply awareness
        {
            var owner = Guid.NewGuid();
            var home = new VillageEconomy(owner, TribeType.Romans, new(500, 500));
            home.AddResources(new(10000, 10000, 10000, 10000));
            home.ReceiveGift([
                new(BaseUnit.Create(GameCatalog.Units["romans-infantry"]), 40),
                new(BaseUnit.Create(GameCatalog.Units["romans-lightcavalry"]), 30),
                new(BaseUnit.Create(GameCatalog.Units["romans-heavycavalry"]), 20),
                new(BaseUnit.Create(GameCatalog.Units["romans-catapult"]), 4),
                new(BaseUnit.Create(GameCatalog.Units["romans-ram"]), 4),
                new(BaseUnit.Create(GameCatalog.Units["romans-scout"]), 5),
                new(BaseUnit.Create(GameCatalog.Units["romans-wagon"]), 10)
            ]);

            // FastRaid must contain ONLY cavalry (never slowed by infantry/catapults/rams)
            var raidDest = new Position(1100, 500);
            var fastRaid = FormationPlanner.PlanFormation(home, raidDest, FormationPurpose.FastRaid, 35, 10, 4, BotDifficulty.Hard);
            Check(fastRaid is not null, "FormationPlanner builds FastRaid formation");
            Check(fastRaid!.Profile.MinSpeed >= 36.0 && fastRaid.Profile.MountedRatio >= 0.99
                && fastRaid.Profile.CatapultCount == 0 && fastRaid.Profile.RamCount == 0,
                $"FastRaid stays speed-homogeneous cavalry (MinSpeed={fastRaid.Profile.MinSpeed:0.0}, Mounted={fastRaid.Profile.MountedRatio:0.00})");

            // Raze includes catapults and attaches wagons for a long march (distance ~ 3500)
            var farDest = new Position(4000, 4000);
            var razePlan = FormationPlanner.PlanFormation(home, farDest, FormationPurpose.Raze, 50, 15, 4, BotDifficulty.Hard);
            Check(razePlan is not null && razePlan.Profile.CatapultCount > 0 && razePlan.Profile.WagonCount > 0,
                $"Long-march Raze includes catapults ({razePlan?.Profile.CatapultCount}) and supply wagons ({razePlan?.Profile.WagonCount})");

            // Scout formation contains ONLY scouts
            var scoutPlan = FormationPlanner.PlanFormation(home, farDest, FormationPurpose.Scout, 3, 1, 0, BotDifficulty.Hard);
            Check(scoutPlan is not null && scoutPlan.Profile.ScoutCount == scoutPlan.Profile.TotalFighters && scoutPlan.Profile.WagonCount == 0,
                "Scout formation stays scout-only");
        }

        // 3. Multi-Army assignment in 1 turn, Anti-Ping-Pong Hysteresis/Commit timer, and EntityId binding
        {
            var host = Guid.NewGuid();
            var room = new GameRoom(host, "Host", TribeType.Romans, "MultiArmyAssign",
                new(Capacity: 8, DurationMinutes: 30, ShieldMinutes: 5, ResourceSpeed: 2, BotCount: 7, BotDifficulty.Hard),
                DateTimeOffset.UtcNow);
            room.SetReady(host, true);
            room.Start(host, _ => true);

            var bot = room.Players.Values.First(p => p.IsBot);
            var home = bot.Economy!;
            home.AddResources(new(5000, 5000, 5000, 10000));
            home.ReceiveGift([
                new(BaseUnit.Create(GameCatalog.Units[$"{home.Village.Tribe.ToString().ToLowerInvariant()}-infantry"]), 140),
                new(BaseUnit.Create(GameCatalog.Units[$"{home.Village.Tribe.ToString().ToLowerInvariant()}-wagon"]), 8)
            ]);

            // Spawn 3 distinct full-strength field armies outside the bot's home using BotCommandDispatcher + EntityId
            var dispatcher = new BotCommandDispatcher(room);
            var unitId = $"{home.Village.Tribe.ToString().ToLowerInvariant()}-infantry";
            var wagonId = $"{home.Village.Tribe.ToString().ToLowerInvariant()}-wagon";
            var spawnedIds = new List<Guid>();
            for (var k = 0; k < 3; k++)
            {
                var res = dispatcher.DispatchArmy(bot.Id, home.Village.Id,
                    new Dictionary<string, int> { [unitId] = 40, [wagonId] = 1 },
                    home.Village.Position);
                Check(res.Accepted && res.EntityId is { } aid && aid != Guid.Empty,
                    "BotCommandDispatcher.DispatchArmy captures EntityId directly");
                spawnedIds.Add(res.EntityId!.Value);
            }

            // Advance 2 ticks so bot runs MilitaryBrain once
            room.Advance(0.25);
            room.Advance(0.25);

            var bb = room.BotOrchestrator.GetOrCreateBlackboard(bot.Id);
            Check(bb.MultiArmyTurnsCount >= 1 && bb.ArmyAssignments.Count >= 2,
                $"MilitaryBrain assigns multiple armies in a single turn (assignments={bb.ArmyAssignments.Count}, multiTurns={bb.MultiArmyTurnsCount})");

            var trackedId = spawnedIds.First(id => bb.ArmyAssignments.TryGetValue(id, out var a) && a.Kind != MilitaryTaskKind.MergeRegroup);
            var initialAssignment = bb.ArmyAssignments[trackedId];
            Check(initialAssignment.MinCommitUntil > room.ElapsedSeconds,
                "Assigned army receives MinCommitUntil anti-ping-pong commit window");

            // Advance 2 seconds (still inside MinCommitUntil) and verify target stays stable
            for (var t = 0; t < 8; t++) room.Advance(0.25);
            if (bb.ArmyAssignments.TryGetValue(trackedId, out var laterAssignment))
            {
                Check(laterAssignment.TargetId == initialAssignment.TargetId && laterAssignment.Kind == initialAssignment.Kind,
                    $"Anti-ping-pong commit timer keeps marching army locked to its assigned target ({initialAssignment.Kind} -> {laterAssignment.Kind})");
            }
        }

        // 4. 2:1 Encirclement Retreat Lock (50 vs 100 blocked, 51 vs 100 & combined 30+30=60 vs 100 allowed) + ArmyMicroController Tactical Retreat
        {
            // 4a. Exact boundary tests: 50 vs 100 blocked ("encircled"), 51 vs 100 allowed, combined 30+30=60 vs 100 allowed, 25+25=50 vs 100 blocked
            static (bool Accepted, string Code) TryRecallInBattle(int[] friendlyCounts, int enemyCount)
            {
                var enemyOwner = Guid.NewGuid();
                var enemyHome = new VillageEconomy(enemyOwner, TribeType.Greeks, new(1400, 1000));
                enemyHome.AddResources(new(5000, 5000, 5000, 10000));
                enemyHome.ReceiveGift([new(BaseUnit.Create(GameCatalog.Units["greeks-infantry"]), enemyCount), new(BaseUnit.Create(GameCatalog.Units["greeks-wagon"]), 4)]);

                var friendHomes = new List<VillageEconomy>();
                var allVillages = new List<VillageEconomy> { enemyHome };
                for (var idx = 0; idx < friendlyCounts.Length; idx++)
                {
                    var fh = new VillageEconomy(Guid.NewGuid(), TribeType.Romans, new(1000, 1000 + idx * 120));
                    fh.AddResources(new(5000, 5000, 5000, 10000));
                    fh.ReceiveGift([new(BaseUnit.Create(GameCatalog.Units["romans-infantry"]), friendlyCounts[idx]), new(BaseUnit.Create(GameCatalog.Units["romans-wagon"]), 2)]);
                    friendHomes.Add(fh);
                    allVillages.Add(fh);
                }

                var world = new LogisticsWorld(allVillages, terrainSeed: 29);
                if (friendHomes.Count >= 2)
                    world.SetAlliances([new(friendHomes[0].Village.OwnerId, friendHomes[1].Village.OwnerId, 0)]);

                var now = 0d;
                var enemyId = world.ApplyWithResult(enemyOwner, new(Guid.NewGuid(), CommandKind.DispatchArmy, enemyHome.Village.Id,
                    Quantity: enemyCount + 1, Enabled: false, X: 1200, Y: 1000,
                    Formation: new Dictionary<string, int> { ["greeks-infantry"] = enemyCount, ["greeks-wagon"] = 1 }), now, 0)!.Value;

                var friendIds = new List<Guid>();
                for (var idx = 0; idx < friendHomes.Count; idx++)
                {
                    var aid = world.ApplyWithResult(friendHomes[idx].Village.OwnerId, new(Guid.NewGuid(), CommandKind.DispatchArmy, friendHomes[idx].Village.Id,
                        Quantity: friendlyCounts[idx] + 1, Enabled: false, X: 1185, Y: 1000 + idx * 5,
                        Formation: new Dictionary<string, int> { ["romans-infantry"] = friendlyCounts[idx], ["romans-wagon"] = 1 }), now, 0)!.Value;
                    friendIds.Add(aid);
                }

                for (var i = 0; i < 80; i++) { now += 0.25; world.Advance(0.25, now, 0, 3600); }
                for (var idx = 0; idx < friendHomes.Count; idx++)
                    world.Apply(friendHomes[idx].Village.OwnerId, new(Guid.NewGuid(), CommandKind.AttackArmy, friendIds[idx], DestinationId: enemyId), now, 0);
                // Advance just until all friend armies enter the active battle (before Round 1 kills change the exact counts!)
                for (var i = 0; i < 16 && world.ReadBattles.All(b => b.Status != "Active" || b.Attackers.Count < friendIds.Count); i++)
                { now += 0.25; world.Advance(0.25, now, 0, 3600); }

                var cmds = new DirectWorldCommands(world, () => now);
                var res = cmds.Execute(friendHomes[0].Village.OwnerId, new(Guid.NewGuid(), CommandKind.RecallArmy, friendIds[0]));
                return (res.Accepted, res.Code);
            }

            var blocked50v100 = TryRecallInBattle([50], 100);
            var allowed51v100 = TryRecallInBattle([51], 100);
            var allowedAlly60v100 = TryRecallInBattle([30, 30], 100);
            var blockedAlly50v100 = TryRecallInBattle([25, 25], 100);

            Check(!blocked50v100.Accepted && blocked50v100.Code == "encircled",
                $"50 vs 100 (exact 2:1) blocks retreat with code 'encircled' (got Accepted={blocked50v100.Accepted}, Code={blocked50v100.Code})");
            Check(allowed51v100.Accepted,
                $"51 vs 100 (< 2:1) allows retreat (got Accepted={allowed51v100.Accepted}, Code={allowed51v100.Code})");
            Check(allowedAlly60v100.Accepted,
                $"Combined allied side 30+30=60 vs 100 (< 2:1) allows retreat (got Accepted={allowedAlly60v100.Accepted}, Code={allowedAlly60v100.Code})");
            Check(!blockedAlly50v100.Accepted && blockedAlly50v100.Code == "encircled",
                $"Combined allied side 25+25=50 vs 100 (exact 2:1) blocks retreat (got Accepted={blockedAlly50v100.Accepted}, Code={blockedAlly50v100.Code})");

            // 4b. Tactical retreat when NOT encircled (< 2:1 by count: 60 infantry vs 60 elite heavy cavalry) saves survivors & wounded
            (int SurvivorsAndWounded, int Retreats) RunBattleScenario(bool enableMicroRetreat)
            {
                var attOwner = Guid.NewGuid();
                var defOwner = Guid.NewGuid();
                var attHome = new VillageEconomy(attOwner, TribeType.Romans, new(1000, 1000));
                var defHome = new VillageEconomy(defOwner, TribeType.Greeks, new(1400, 1000));
                attHome.AddResources(new(5000, 5000, 5000, 10000));
                defHome.AddResources(new(5000, 5000, 5000, 10000));
                attHome.ReceiveGift([new(BaseUnit.Create(GameCatalog.Units["romans-infantry"]), 60), new(BaseUnit.Create(GameCatalog.Units["romans-wagon"]), 2)]);
                defHome.ReceiveGift([new(BaseUnit.Create(GameCatalog.Units["greeks-heavycavalry"]), 60), new(BaseUnit.Create(GameCatalog.Units["greeks-wagon"]), 4)]);

                var world = new LogisticsWorld([attHome, defHome], terrainSeed: 19);
                var now = 0d;
                var attId = world.ApplyWithResult(attOwner, new(Guid.NewGuid(), CommandKind.DispatchArmy, attHome.Village.Id,
                    Quantity: 61, Enabled: false, X: 1180, Y: 1000, Formation: new Dictionary<string, int> { ["romans-infantry"] = 60, ["romans-wagon"] = 1 }), now, 0)!.Value;
                var defId = world.ApplyWithResult(defOwner, new(Guid.NewGuid(), CommandKind.DispatchArmy, defHome.Village.Id,
                    Quantity: 62, Enabled: false, X: 1200, Y: 1000, Formation: new Dictionary<string, int> { ["greeks-heavycavalry"] = 60, ["greeks-wagon"] = 2 }), now, 0)!.Value;

                for (var i = 0; i < 80; i++) { now += 0.25; world.Advance(0.25, now, 0, 3600); }
                world.Apply(attOwner, new(Guid.NewGuid(), CommandKind.AttackArmy, attId, DestinationId: defId), now, 0);

                // Minimal wrapper room for read context & micro controller
                var dummyRoom = new GameRoom(attOwner, "Att", TribeType.Romans, "MicroTest",
                    new(Capacity: 8, DurationMinutes: 30, ShieldMinutes: 0, ResourceSpeed: 1, BotCount: 7, BotDifficulty.Hard), DateTimeOffset.UtcNow);
                var readCtx = new RoomWorldReadContext(dummyRoom, world);
                var cache = new WorldIntelCache();
                var bb = new BotBlackboard(attOwner);
                var micro = new ArmyMicroController();
                var worldCmds = new DirectWorldCommands(world, () => now);
                var disp = new BotCommandDispatcher(worldCmds);
                var attPlayer = new RoomPlayer(attOwner, "AttBot", TribeType.Romans, "#2563eb", BotPersonality.Aggressive, BotDifficulty.Hard);

                // Advance through battle + return trip
                for (var step = 0; step < 320; step++)
                {
                    now += 0.25;
                    world.Advance(0.25, now, 0, 3600);
                    if (enableMicroRetreat && step % 2 == 0)
                    {
                        cache.EnsureFresh(readCtx);
                        var ctx = new BotTurnContext(dummyRoom, world, readCtx, worldCmds, attPlayer, BotDifficulty.Hard, now, cache, bb);
                        micro.Act(in ctx, cache, bb, StrategicPlan.Default, disp);
                    }
                }

                // Count remaining infantry (returned to garrison beyond original 20 starter + surviving wounded in hospital)
                var extraInfantryHome = Math.Max(0, attHome.RawGarrison.GetValueOrDefault("romans-infantry") - 20);
                var survivingWounded = attHome.WoundedCount;
                return (extraInfantryHome + survivingWounded, bb.TacticalRetreatsCount);
            }

            var noRetreat = RunBattleScenario(enableMicroRetreat: false);
            var withRetreat = RunBattleScenario(enableMicroRetreat: true);
            Check(withRetreat.Retreats >= 1,
                $"ArmyMicroController triggers tactical RecallArmy during hopeless non-encircled battle (retreats={withRetreat.Retreats})");
            Check(withRetreat.SurvivorsAndWounded > noRetreat.SurvivorsAndWounded + 10,
                $"Tactical retreat saves army survivors & wounded vs annihilation (saved={withRetreat.SurvivorsAndWounded} vs noRetreat={noRetreat.SurvivorsAndWounded})");
        }

        // 5. Spectator Debug Visibility + Fair 8-Bot UtilityV2 20x Simulation (25 simulated minutes)
        {
            var spectatorId = Guid.NewGuid();
            var settings = new RoomSettings(Capacity: 8, DurationMinutes: 30, ShieldMinutes: 5, ResourceSpeed: 2, BotCount: 8, BotDifficulty: BotDifficulty.Hard, CastleUnlockMinutes: 15);
            var room = GameRoom.CreateBotMatch("UtilityV2Benchmark", settings, DateTimeOffset.UtcNow, speedMultiplier: 20);
            room.JoinSpectator(spectatorId, "Architect");

            var bots = room.Players.Values.Where(p => p.IsBot).ToArray();
            Check(bots.Length == 8, "Bot match spawns 8 UtilityV2 Hard bots");
            Check(bots.All(b => Math.Abs(b.Economy!.BotResourceMultiplier - 1.0) < 0.001),
                "Hard UtilityV2 bots run 100% fair with 1.0x resource multiplier");

            // Simulate 25 minutes (300 calls * 20x * 0.25s = 1500s) and time tick performance
            var sw = Stopwatch.StartNew();
            var ticks = 0;
            for (var i = 0; i < 300 && room.Status == RoomStatus.Running; i++)
            {
                room.Advance(0.25);
                ticks++;
            }
            sw.Stop();
            var avg20xStepMs = sw.Elapsed.TotalMilliseconds / Math.Max(1, ticks);
            var avgSingleTickMs = avg20xStepMs / 20.0;

            Check(room.Status != RoomStatus.Faulted, "25-minute 8-bot UtilityV2 match completes without faulting");

            // Verify spectator snapshot exposes AiStance (only for spectators!)
            var specSnap = room.Snapshot(spectatorId, _ => true);
            Check(specSnap.IsSpectator, "Spectator snapshot marks IsSpectator");
            Check(specSnap.Players.Any(p => !string.IsNullOrEmpty(p.AiStance)),
                "Spectator snapshot exposes live AiStance for UtilityV2 bots");
            var nonSpecSnap = room.Snapshot(bots[0].Id, _ => true);
            Check(nonSpecSnap.Players.All(p => p.AiStance is null) && nonSpecSnap.World!.Armies.All(a => a.AiMission is null),
                "Non-spectator snapshots never leak AiStance or AiMission debug fields");

            var rankings = specSnap.World!.Warfare.Rankings.ToDictionary(r => r.PlayerId);
            var totalScore = bots.Sum(b => rankings[b.Id].Score);
            var totalCastleSec = bots.Sum(b => rankings[b.Id].CastleSeconds);
            var totalKills = bots.Sum(b => rankings[b.Id].Kills);
            var ownedOases = specSnap.World.Oases.Count(o => o.OwnerId is not null);
            var retreats = bots.Sum(b => room.BotOrchestrator.GetOrCreateBlackboard(b.Id).TacticalRetreatsCount);
            var detaches = bots.Sum(b => room.BotOrchestrator.GetOrCreateBlackboard(b.Id).DetachSplitsCount);
            var merges = bots.Sum(b => room.BotOrchestrator.GetOrCreateBlackboard(b.Id).MergeOrdersCount);
            var milTurns = bots.Sum(b => room.BotOrchestrator.GetOrCreateBlackboard(b.Id).MilitaryDecisionCount);

            Check(milTurns > 2000, $"UtilityV2 MilitaryBrain actively drove the full match ({milTurns} turns)");
            Console.WriteLine($"[Sprint 3 UtilityV2 8-Bot Fair Hard @20x, {room.ElapsedSeconds:0}s | Status={room.Status} ({room.EndReason ?? "Running"})]");
            Console.WriteLine($"  Totals: Score={totalScore}, Kills={totalKills}, Oases={ownedOases}, CastleSec={totalCastleSec:0}, Retreats={retreats}, Detaches={detaches}, Merges={merges}");
            Console.WriteLine($"  Perf  : Total={sw.ElapsedMilliseconds}ms ({ticks} x 20-step calls), AvgSingleTick={avgSingleTickMs:0.00}ms");
        }

        return checks;
    }

    private sealed class DirectWorldCommands(LogisticsWorld world, Func<double> clock) : IGameCommands
    {
        public CommandResult Execute(Guid actorId, GameCommand command)
        {
            try
            {
                var entityId = world.ApplyWithResult(actorId, command, clock(), 0);
                return new(command.RequestId, true, "ok", "ok", entityId);
            }
            catch (GameRuleException ex)
            {
                return new(command.RequestId, false, ex.Code, ex.Message);
            }
        }
    }
}
