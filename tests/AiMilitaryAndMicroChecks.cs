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
            room.SetAllBotEngines(BotEngineKind.UtilityV2);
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

            room.SetBotEngine(bot.Id, BotEngineKind.UtilityV2);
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

        // 4. ArmyMicroController tactical retreat saves survivors + wounded compared to fighting to annihilation
        {
            (int SurvivorsAndWounded, int Retreats) RunBattleScenario(bool enableMicroRetreat)
            {
                var attOwner = Guid.NewGuid();
                var defOwner = Guid.NewGuid();
                var attHome = new VillageEconomy(attOwner, TribeType.Romans, new(1000, 1000));
                var defHome = new VillageEconomy(defOwner, TribeType.Greeks, new(1400, 1000));
                attHome.AddResources(new(5000, 5000, 5000, 10000));
                defHome.AddResources(new(5000, 5000, 5000, 10000));
                attHome.ReceiveGift([new(BaseUnit.Create(GameCatalog.Units["romans-infantry"]), 30), new(BaseUnit.Create(GameCatalog.Units["romans-wagon"]), 2)]);
                defHome.ReceiveGift([new(BaseUnit.Create(GameCatalog.Units["greeks-spearman"]), 120), new(BaseUnit.Create(GameCatalog.Units["greeks-wagon"]), 4)]);

                var world = new LogisticsWorld([attHome, defHome], terrainSeed: 19);
                var now = 0d;
                var attId = world.ApplyWithResult(attOwner, new(Guid.NewGuid(), CommandKind.DispatchArmy, attHome.Village.Id,
                    Quantity: 31, Enabled: false, X: 1180, Y: 1000, Formation: new Dictionary<string, int> { ["romans-infantry"] = 30, ["romans-wagon"] = 1 }), now, 0)!.Value;
                var defId = world.ApplyWithResult(defOwner, new(Guid.NewGuid(), CommandKind.DispatchArmy, defHome.Village.Id,
                    Quantity: 122, Enabled: false, X: 1200, Y: 1000, Formation: new Dictionary<string, int> { ["greeks-spearman"] = 120, ["greeks-wagon"] = 2 }), now, 0)!.Value;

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
                $"ArmyMicroController triggers tactical RecallArmy during hopeless battle (retreats={withRetreat.Retreats})");
            Check(withRetreat.SurvivorsAndWounded > noRetreat.SurvivorsAndWounded + 10,
                $"Tactical retreat saves army survivors & wounded vs annihilation (saved={withRetreat.SurvivorsAndWounded} vs noRetreat={noRetreat.SurvivorsAndWounded})");
        }

        // 5. AI Arena Spectator Mode + Fair 4v4 UtilityV2 vs Legacy 20x Simulation (25 simulated minutes)
        {
            var spectatorId = Guid.NewGuid();
            var arena = GameRoom.CreateAiArena(
                "AI Arena Benchmark",
                spectatorId,
                "Architect",
                botsPerSide: 4,
                difficulty: BotDifficulty.Hard,
                disableHardBotBonuses: true,
                now: DateTimeOffset.UtcNow,
                speedMultiplier: 20,
                shieldMinutes: 5,
                resourceSpeed: 2,
                durationMinutes: 30,
                castleUnlockMinutes: 15);

            Check(arena.IsAiArena && arena.DisableHardBotBonuses, "AI Arena flags configured properly");
            var bots = arena.Players.Values.Where(p => p.IsBot).ToArray();
            var v2Bots = bots.Where(b => b.BotEngine == BotEngineKind.UtilityV2).ToArray();
            var oldBots = bots.Where(b => b.BotEngine == BotEngineKind.Legacy).ToArray();
            Check(v2Bots.Length == 4 && oldBots.Length == 4, "AI Arena spawns balanced 4v4 V2 vs OLD teams");
            Check(v2Bots.All(b => b.Name.StartsWith("[V2] ") && b.Team == 1), "UtilityV2 bots prefixed with [V2] on Team 1");
            Check(oldBots.All(b => b.Name.StartsWith("[OLD] ") && b.Team == 2), "Legacy bots prefixed with [OLD] on Team 2");
            Check(bots.All(b => Math.Abs(b.Economy!.BotResourceMultiplier - 1.0) < 0.001),
                "Fair Mode disables Hard 2x resource cheat bonus for both V2 and OLD teams");

            // Verify Pause freezes simulation clock and Resume restores it
            arena.SetArenaPlayback(5, paused: true);
            var pausedTime = arena.ElapsedSeconds;
            arena.Advance(0.25);
            Check(arena.IsPaused && Math.Abs(arena.ElapsedSeconds - pausedTime) < 1e-9,
                "Pause freezes AI Arena simulation time");
            arena.SetArenaPlayback(20, paused: false);
            Check(!arena.IsPaused && Math.Abs(arena.SpeedMultiplier - 20) < 1e-9,
                "Resume restores configured 20x playback speed");

            // Simulate 25 minutes (300 calls * 20x * 0.25s = 1500s) and time tick performance
            var sw = Stopwatch.StartNew();
            var ticks = 0;
            for (var i = 0; i < 300 && arena.Status == RoomStatus.Running; i++)
            {
                arena.Advance(0.25);
                ticks++;
            }
            sw.Stop();
            var avg20xStepMs = sw.Elapsed.TotalMilliseconds / Math.Max(1, ticks);
            var avgSingleTickMs = avg20xStepMs / 20.0;

            Check(arena.Status != RoomStatus.Faulted, "25-minute 4v4 AI Arena match completes without faulting");

            // Verify spectator snapshot exposes AiStance & AiEngine (only for spectators!)
            var specSnap = arena.Snapshot(spectatorId, _ => true);
            Check(specSnap.IsSpectator && specSnap.IsAiArena, "Spectator snapshot marks IsSpectator and IsAiArena");
            Check(specSnap.Players.Any(p => p.AiEngine == "V2" && !string.IsNullOrEmpty(p.AiStance)),
                "Spectator snapshot exposes live AiStance for UtilityV2 bots");
            var nonSpecSnap = arena.Snapshot(v2Bots[0].Id, _ => true);
            Check(nonSpecSnap.Players.All(p => p.AiStance is null) && nonSpecSnap.World!.Armies.All(a => a.AiMission is null),
                "Non-spectator snapshots never leak AiStance or AiMission debug fields");

            var rankings = specSnap.World!.Warfare.Rankings.ToDictionary(r => r.PlayerId);
            var v2Score = v2Bots.Sum(b => rankings[b.Id].Score);
            var oldScore = oldBots.Sum(b => rankings[b.Id].Score);
            var v2CastleSec = v2Bots.Sum(b => rankings[b.Id].CastleSeconds);
            var oldCastleSec = oldBots.Sum(b => rankings[b.Id].CastleSeconds);
            var v2Kills = v2Bots.Sum(b => rankings[b.Id].Kills);
            var oldKills = oldBots.Sum(b => rankings[b.Id].Kills);
            var v2Oases = specSnap.World.Oases.Count(o => o.OwnerId is { } oid && v2Bots.Any(b => b.Id == oid));
            var oldOases = specSnap.World.Oases.Count(o => o.OwnerId is { } oid && oldBots.Any(b => b.Id == oid));
            var v2Retreats = v2Bots.Sum(b => arena.BotOrchestrator.GetOrCreateBlackboard(b.Id).TacticalRetreatsCount);
            var v2Detaches = v2Bots.Sum(b => arena.BotOrchestrator.GetOrCreateBlackboard(b.Id).DetachSplitsCount);
            var v2Merges = v2Bots.Sum(b => arena.BotOrchestrator.GetOrCreateBlackboard(b.Id).MergeOrdersCount);
            var v2MilTurns = v2Bots.Sum(b => arena.BotOrchestrator.GetOrCreateBlackboard(b.Id).MilitaryDecisionCount);

            Check(v2MilTurns > 1000, $"UtilityV2 MilitaryBrain actively drove the full match ({v2MilTurns} turns)");
            Console.WriteLine($"[Sprint 3 AI Arena 4v4 Fair Hard @20x, {arena.ElapsedSeconds:0}s | Status={arena.Status} ({arena.EndReason ?? "Running"})]");
            Console.WriteLine($"  Team [V2] : Score={v2Score}, Kills={v2Kills}, Oases={v2Oases}, CastleSec={v2CastleSec:0}, Retreats={v2Retreats}, Detaches={v2Detaches}, Merges={v2Merges}");
            Console.WriteLine($"  Team [OLD]: Score={oldScore}, Kills={oldKills}, Oases={oldOases}, CastleSec={oldCastleSec:0}");
            Console.WriteLine($"  Perf      : Total={sw.ElapsedMilliseconds}ms ({ticks} x 20-step calls), AvgSingleTick={avgSingleTickMs:0.00}ms");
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
