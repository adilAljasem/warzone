using Warzone;
using Warzone.AI.Adapters;
using Warzone.AI.Core;
using Warzone.AI.Domains;
using Warzone.AI.Spatial;

internal static class AiEconomyAndIntelChecks
{
    public static int Run()
    {
        var checks = 0;
        void Check(bool condition, string message) { if (!condition) throw new Exception(message); checks++; }

        // 0. UtilityCurves mathematical & weighted Top-K checks
        {
            Check(UtilityCurves.Clamp01(-5) == 0.0 && UtilityCurves.Clamp01(5) == 1.0 && UtilityCurves.Clamp01(double.NaN) == 0.0,
                "UtilityCurves.Clamp01 bounds finite and NaN values");
            Check(Math.Abs(UtilityCurves.Linear(5, 0, 10) - 0.5) < 1e-6 && Math.Abs(UtilityCurves.InverseLinear(5, 0, 10) - 0.5) < 1e-6,
                "UtilityCurves.Linear and InverseLinear interpolate accurately");
            Check(Math.Abs(UtilityCurves.Sigmoid(0, 0, 1) - 0.5) < 1e-6 && UtilityCurves.Sigmoid(3, 0, 1) > 0.9,
                "UtilityCurves.Sigmoid is centered and monotonic");
            Check(Math.Abs(UtilityCurves.Diminishing(10, 10) - 0.5) < 1e-6 && UtilityCurves.Diminishing(0, 10) == 0.0,
                "UtilityCurves.Diminishing reaches 0.5 at halfPoint");

            ReadOnlySpan<(string Item, double Score)> opts = [("A", 0.90), ("B", 0.86), ("C", 0.20)];
            var rng = new Random(12345);
            var pickedA = 0;
            var pickedB = 0;
            var pickedC = 0;
            for (var i = 0; i < 200; i++)
            {
                Check(UtilityCurves.TrySelectWeightedTopK(opts, 2, rng, out var item, out _, closenessRatio: 0.85),
                    "TrySelectWeightedTopK picks valid candidate");
                if (item == "A") pickedA++;
                else if (item == "B") pickedB++;
                else pickedC++;
            }
            Check(pickedA > 50 && pickedB > 50 && pickedC == 0,
                $"Weighted Top-K diversifies close top options while rejecting weak ones (A={pickedA}, B={pickedB}, C={pickedC})");
        }

        // 1. CombatEstimator accuracy: Spearmen vs Cavalry, Smithy, Greeks 2x Wall, and 30 Infantry vs 30 HeavyCavalry
        {
            var lightCav50 = CombatEstimator.FromUnitCounts(new Dictionary<string, int> { ["romans-lightcavalry"] = 50 }, smithyLevel: 1);
            var greekSpear50 = CombatEstimator.FromUnitCounts(new Dictionary<string, int> { ["greeks-spearman"] = 50 }, smithyLevel: 1);
            var germanClub50 = CombatEstimator.FromUnitCounts(new Dictionary<string, int> { ["germans-infantry"] = 50 }, smithyLevel: 1);

            var cavVsSpear = CombatEstimator.EstimateBattle(lightCav50, greekSpear50);
            var cavVsClub = CombatEstimator.EstimateBattle(lightCav50, germanClub50);
            Check(cavVsSpear.WinConfidence < 0.45 && !cavVsSpear.RecommendedToEngage,
                $"Spearmen counter LightCavalry (WinConfidence={cavVsSpear.WinConfidence:0.00})");
            Check(cavVsClub.WinConfidence > 0.70 && cavVsClub.RecommendedToEngage,
                $"LightCavalry beats weak-defense infantry (WinConfidence={cavVsClub.WinConfidence:0.00})");
            Check(cavVsClub.WinConfidence > cavVsSpear.WinConfidence + 0.35,
                "CombatEstimator clearly differentiates anti-cavalry Spearmen from low-defense Infantry");

            // Smithy bonus increases ForceProfile power and WinConfidence on a close matchup
            var swordLv1 = CombatEstimator.FromUnitCounts(new Dictionary<string, int> { ["romans-swordsman"] = 40 }, smithyLevel: 1);
            var swordLv10 = CombatEstimator.FromUnitCounts(new Dictionary<string, int> { ["romans-swordsman"] = 40 }, smithyLevel: 10);
            var defSpear40 = CombatEstimator.FromUnitCounts(new Dictionary<string, int> { ["romans-spearman"] = 40 }, smithyLevel: 1);
            var estLv1 = CombatEstimator.EstimateBattle(swordLv1, defSpear40);
            var estLv10 = CombatEstimator.EstimateBattle(swordLv10, defSpear40);
            Check(swordLv10.TotalAttack > swordLv1.TotalAttack * 1.40,
                $"Smithy Lv10 applies +45% attack modifier ({swordLv1.TotalAttack:0} -> {swordLv10.TotalAttack:0})");
            Check(estLv10.WinConfidence > estLv1.WinConfidence + 0.15 && estLv10.ExpectedAttackerLossRatio < estLv1.ExpectedAttackerLossRatio,
                $"Smithy Lv10 substantially improves battle WinConfidence ({estLv1.WinConfidence:0.00} -> {estLv10.WinConfidence:0.00})");

            // Greeks 2x WallMultiplier significantly strengthens siege defense
            var romanWall15 = CombatEstimator.WallProtectionMultiplier(15, TribeType.Romans, 100);
            var greekWall15 = CombatEstimator.WallProtectionMultiplier(15, TribeType.Greeks, 100);
            Check(greekWall15 > romanWall15 + 0.5,
                $"Greeks Wall Lv15 multiplier ({greekWall15:0.00}) exceeds Romans ({romanWall15:0.00})");
            var siegeVsRoman = CombatEstimator.EstimateBattle(swordLv10, swordLv1, romanWall15, isSiege: true);
            var siegeVsGreek = CombatEstimator.EstimateBattle(swordLv10, swordLv1, greekWall15, isSiege: true);
            Check(siegeVsGreek.WinConfidence < siegeVsRoman.WinConfidence - 0.10,
                $"Greeks 2x wall reduces attacker siege confidence ({siegeVsRoman.WinConfidence:0.00} vs {siegeVsGreek.WinConfidence:0.00})");

            // 30 Infantry vs 30 HeavyCavalry must never be treated equally
            var inf30 = CombatEstimator.FromUnitCounts(new Dictionary<string, int> { ["romans-infantry"] = 30 }, smithyLevel: 1);
            var hc30 = CombatEstimator.FromUnitCounts(new Dictionary<string, int> { ["romans-heavycavalry"] = 30 }, smithyLevel: 1);
            Check(hc30.TotalAttack > inf30.TotalAttack * 2.5 && hc30.EffectiveCombatPower > inf30.EffectiveCombatPower * 2.5,
                "30 HeavyCavalry profile vastly outweighs 30 Infantry");
            var hcVsInf = CombatEstimator.EstimateBattle(hc30, inf30);
            var infVsHc = CombatEstimator.EstimateBattle(inf30, hc30);
            Check(hcVsInf.WinConfidence > 0.85 && hcVsInf.RecommendedToEngage && infVsHc.WinConfidence < 0.15 && !infVsHc.RecommendedToEngage,
                $"30 HeavyCavalry dominates 30 Infantry ({hcVsInf.WinConfidence:0.00} vs {infVsHc.WinConfidence:0.00})");
        }

        // 2. WorldIntelCache refreshes at most once per 0.5s window even with 16 Hard UtilityV2 bots
        {
            var settings = new RoomSettings(Capacity: 16, DurationMinutes: 30, ShieldMinutes: 5, ResourceSpeed: 2, BotCount: 16, BotDifficulty: BotDifficulty.Hard);
            var room = GameRoom.CreateBotMatch("IntelCache16", settings, DateTimeOffset.UtcNow, speedMultiplier: 1);
            room.SetAllBotEngines(BotEngineKind.UtilityV2);

            // Window 1: t=0.25 (8 bots) and t=0.50 (8 bots) => all 16 bots act, only 1 cache refresh!
            room.Advance(0.25);
            Check(room.BotOrchestrator.IntelCache.RefreshCount == 1,
                $"Tick 1 (t=0.25) triggers initial intel refresh (count={room.BotOrchestrator.IntelCache.RefreshCount})");
            room.Advance(0.25);
            Check(room.BotOrchestrator.IntelCache.RefreshCount == 1,
                $"Tick 2 (t=0.50, elapsed diff 0.25 < 0.5) reuses shared cache for remaining 8 bots (count={room.BotOrchestrator.IntelCache.RefreshCount})");

            // Window 2: t=0.75 (diff=0.50 -> 2nd refresh) and t=1.00 (reuses 2nd refresh)
            room.Advance(0.25);
            Check(room.BotOrchestrator.IntelCache.RefreshCount == 2,
                $"Tick 3 (t=0.75) performs 2nd shared refresh (count={room.BotOrchestrator.IntelCache.RefreshCount})");
            room.Advance(0.25);
            Check(room.BotOrchestrator.IntelCache.RefreshCount == 2,
                $"Tick 4 (t=1.00) reuses 2nd shared refresh (count={room.BotOrchestrator.IntelCache.RefreshCount})");

            // Verify ThreatMap populated settlements, oases, and castle
            var map = room.BotOrchestrator.IntelCache.ThreatMap;
            Check(map.CastleNode is not null && map.Nodes.Count >= 33,
                $"NodeThreatMap tracks 16 settlements + oases + castle (nodes={map.Nodes.Count})");
        }

        // 3. EconomyBrain + Wheat Budget Guard across 1x, 2x, 5x ResourceSpeeds + zero building upgrades while Besieged
        {
            foreach (var speed in new[] { 1.0, 2.0, 5.0 })
            {
                var settings = new RoomSettings(Capacity: 8, DurationMinutes: 30, ShieldMinutes: 10, ResourceSpeed: speed, BotCount: 8, BotDifficulty: BotDifficulty.Normal);
                var room = GameRoom.CreateBotMatch($"EcoSpeed{speed}x", settings, DateTimeOffset.UtcNow, speedMultiplier: 1);
                room.SetAllBotEngines(BotEngineKind.UtilityV2);

                // Simulate 8 minutes (1920 ticks * 0.25s = 480s)
                for (var step = 0; step < 1920; step++)
                    room.Advance(0.25);

                var bots = room.Players.Values.Where(p => p.IsBot).ToArray();
                var upgradedBots = 0;
                var totalDisbands = 0;
                var unlockedMidTier = 0;

                foreach (var b in bots)
                {
                    var eco = b.Economy;
                    if (eco is null) continue;
                    var buildingsUpgraded = eco.Village.Buildings.Count(x => x.Level > 1);
                    if (buildingsUpgraded >= 3 && eco.BuildingLevel(BuildingType.MainHall) >= 3)
                        upgradedBots++;
                    if (eco.Training.Any(t => t.Unit.RequiredBuildingLevel > 1 && eco.IsUnlocked(t)))
                        unlockedMidTier++;
                    totalDisbands += room.BotOrchestrator.GetOrCreateBlackboard(b.Id).DisbandCount;
                }

                Check(upgradedBots == bots.Length,
                    $"All 8 UtilityV2 bots developed balanced economies at {speed}x speed ({upgradedBots}/{bots.Length})");
                Check(totalDisbands == 0,
                    $"Wheat Budget Guard prevented false troop disbanding at {speed}x speed (disbands={totalDisbands})");
                if (speed >= 2.0)
                    Check(unlockedMidTier >= 4, $"Bots unlocked higher-tier units at {speed}x speed ({unlockedMidTier}/8)");
            }

            // Explicit Besieged guard test directly on EconomyBrain
            var host = Guid.NewGuid();
            var besiegedRoom = new GameRoom(host, "Host", TribeType.Greeks, "BesiegedEcoTest",
                new(Capacity: 8, DurationMinutes: 30, ShieldMinutes: 0, ResourceSpeed: 3, BotCount: 7, BotDifficulty.Hard),
                DateTimeOffset.UtcNow);
            besiegedRoom.SetReady(host, true);
            besiegedRoom.Start(host, _ => true);

            var botPlayer = besiegedRoom.Players.Values.First(p => p.IsBot);
            var botVillage = botPlayer.Economy!;
            botVillage.AddResources(new(5000, 5000, 5000, 5000));
            botVillage.Besieged = true;

            var buildingUpgradesAttempted = 0;
            var spy = new SpyCommands(cmd =>
            {
                if (cmd.Kind == CommandKind.Upgrade && botVillage.Village.Buildings.Any(b => b.QueueId == cmd.TargetId))
                    buildingUpgradesAttempted++;
                return new CommandResult(cmd.RequestId, false, "blocked", "Spy blocked");
            });

            var fakeWorld = new LogisticsWorld([botVillage], terrainSeed: 7);
            var readCtx = new RoomWorldReadContext(besiegedRoom, fakeWorld);
            var cache = new WorldIntelCache();
            cache.EnsureFresh(readCtx);
            var bb = new BotBlackboard(botPlayer.Id);
            var brain = new EconomyBrain();
            var ctx = new BotTurnContext(besiegedRoom, fakeWorld, readCtx, spy, botPlayer, BotDifficulty.Hard, 120.0, cache, bb);
            brain.Act(in ctx, cache, bb);
            Check(buildingUpgradesAttempted == 0,
                $"EconomyBrain makes zero building upgrade attempts while Besieged (observed {buildingUpgradesAttempted})");
        }

        // 4. Short live simulation: 6 UtilityV2 bots vs 6 Legacy bots at 20x speed multiplier
        {
            var settings = new RoomSettings(Capacity: 12, DurationMinutes: 30, ShieldMinutes: 0, ResourceSpeed: 2, BotCount: 12, BotDifficulty: BotDifficulty.Mixed, CastleUnlockMinutes: 10);
            var room = GameRoom.CreateBotMatch("V2vsLegacy", settings, DateTimeOffset.UtcNow, speedMultiplier: 20);
            var allBots = room.Players.Values.Where(p => p.IsBot).ToArray();
            var v2Ids = new HashSet<Guid>();
            var legacyIds = new HashSet<Guid>();
            for (var i = 0; i < allBots.Length; i++)
            {
                var engine = i % 2 == 0 ? BotEngineKind.UtilityV2 : BotEngineKind.Legacy;
                room.SetBotEngine(allBots[i].Id, engine);
                if (engine == BotEngineKind.UtilityV2) v2Ids.Add(allBots[i].Id);
                else legacyIds.Add(allBots[i].Id);
            }

            // 150 calls * 20x * 0.25s = 750 simulated seconds (12.5 minutes, past Castle unlock at 10m)
            for (var tick = 0; tick < 150 && room.Status == RoomStatus.Running; tick++)
                room.Advance(0.25);

            Check(room.Status != RoomStatus.Faulted, "Mixed UtilityV2 vs Legacy 20x match runs without faulting");
            var v2Decisions = v2Ids.Sum(id => room.BotOrchestrator.GetOrCreateBlackboard(id).EconomyDecisionCount);
            Check(v2Decisions > 100, $"UtilityV2 bots executed EconomyBrain actively ({v2Decisions} turns)");

            var v2AvgMainHall = allBots.Where(b => v2Ids.Contains(b.Id) && b.Economy is not null).Select(b => (double)b.Economy!.BuildingLevel(BuildingType.MainHall)).DefaultIfEmpty(0).Average();
            var legAvgMainHall = allBots.Where(b => legacyIds.Contains(b.Id) && b.Economy is not null).Select(b => (double)b.Economy!.BuildingLevel(BuildingType.MainHall)).DefaultIfEmpty(0).Average();
            var v2Disbands = v2Ids.Sum(id => room.BotOrchestrator.GetOrCreateBlackboard(id).DisbandCount);
            Check(v2AvgMainHall >= 3.0, $"UtilityV2 bots upgraded MainHall well in live combat (avg={v2AvgMainHall:0.0}, legacy avg={legAvgMainHall:0.0})");
            Console.WriteLine($"[Sprint 2 V2 vs Legacy @20x, {room.ElapsedSeconds:0}s] V2 Avg MainHall={v2AvgMainHall:0.0}, Legacy Avg MainHall={legAvgMainHall:0.0}, V2 Disbands={v2Disbands}, IntelRefreshes={room.BotOrchestrator.IntelCache.RefreshCount}");
        }

        return checks;
    }

    private sealed class SpyCommands(Func<GameCommand, CommandResult> handler) : IGameCommands
    {
        public CommandResult Execute(Guid actorId, GameCommand command) => handler(command);
    }
}
