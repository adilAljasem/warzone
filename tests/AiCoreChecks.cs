using Warzone;
using Warzone.AI.Adapters;
using Warzone.AI.Core;
using Warzone.AI.Domains;
using Warzone.AI.Perception;
using Warzone.AI.Profiles;
using Warzone.AI.Spatial;

internal static class AiCoreChecks
{
    public static int Run()
    {
        var checks = 0;
        void Check(bool condition, string message)
        {
            if (!condition) throw new Exception($"[AiCore] {message}");
            checks++;
        }

        static void GiftTroops(VillageEconomy village, string unitId, int count) =>
            village.ReceiveGift([new(BaseUnit.Create(GameCatalog.Units[unitId]), count)]);

        // 1. Foundation, Fair Fog-of-War, WorldIntelCache 0.5s throttle, and BotOrchestrator staggering
        {
            var settings = new RoomSettings(Capacity: 8, DurationMinutes: 30, ShieldMinutes: 0, ResourceSpeed: 2, BotCount: 7, BotDifficulty: BotDifficulty.Hard);
            var room = new GameRoom(Guid.NewGuid(), "Observer", TribeType.Romans, "AiCoreFog", settings, DateTimeOffset.UtcNow);
            room.SetReady(room.HostId, true);
            room.Start(room.HostId, _ => true);

            var bots = room.Players.Values.Where(p => p.IsBot).ToArray();
            var readCtx = room.WorldReadContext!;
            var cache = new WorldIntelCache();
            cache.EnsureFresh(readCtx);
            var memory = new EnemyModelMemory();
            var hardDiff = DifficultyProfile.For(BotDifficulty.Hard);

            // Fair Fog-of-War: stuffing secret defenders into unscouted enemy village MUST NOT change estimate
            var scoutBot = bots[0];
            var targetCity = bots[1].Economy!;
            var before = BotPerceptionView.EstimateSettlementDefense(scoutBot.Id, targetCity, null, readCtx, cache, memory, in hardDiff);
            Check(!before.IsScouted && before.Profile.TotalFighters > 0, "Unscouted enemy settlement uses conservative public heuristic");

            GiftTroops(targetCity, "romans-heavycavalry", 300);
            cache.Invalidate();
            cache.EnsureFresh(readCtx);
            var afterSecret = BotPerceptionView.EstimateSettlementDefense(scoutBot.Id, targetCity, null, readCtx, cache, memory, in hardDiff);
            Check(!afterSecret.IsScouted && afterSecret.Profile.TotalFighters == before.Profile.TotalFighters,
                "Fair Fog-of-War: unscouted estimate NEVER peeks at hidden RawGarrison");

            // Real Scout mission reveals exact garrison
            var scoutHome = scoutBot.Economy!;
            var scoutUnit = $"{scoutBot.Tribe.ToString().ToLowerInvariant()}-scout";
            GiftTroops(scoutHome, scoutUnit, 10);
            var disp = room.Execute(scoutBot.Id, new(Guid.NewGuid(), CommandKind.DispatchArmy, scoutHome.Village.Id,
                Quantity: 8, Enabled: false, X: scoutHome.Village.Position.X, Y: scoutHome.Village.Position.Y,
                Formation: new Dictionary<string, int> { [scoutUnit] = 8 }, Wagons: 0));
            Check(disp.Accepted && disp.EntityId is { } scoutArmyId && scoutArmyId != Guid.Empty, "DispatchArmy captures EntityId directly");
            Check(room.Execute(scoutBot.Id, new(Guid.NewGuid(), CommandKind.Scout, disp.EntityId!.Value, DestinationId: targetCity.Village.Id)).Accepted, "Scout command accepted");

            for (var i = 0; i < 800 && !readCtx.IsScoutedBy(scoutBot.Id, targetCity.Village.Id); i++)
            {
                foreach (var b in bots) b.NextBotAction = room.ElapsedSeconds + 10.0;
                room.Advance(0.25);
            }
            Check(readCtx.IsScoutedBy(scoutBot.Id, targetCity.Village.Id), "Real Scout mission populates ScoutedSites");
            cache.Invalidate();
            cache.EnsureFresh(readCtx);
            var afterScout = BotPerceptionView.EstimateSettlementDefense(scoutBot.Id, targetCity, null, readCtx, cache, memory, in hardDiff);
            Check(afterScout.IsScouted && afterScout.Profile.TotalFighters >= 300, "Scouted site exposes accurate garrison strength");

            // WorldIntelCache refreshes at most once per 0.5s across 16 Hard bots
            var room16 = GameRoom.CreateBotMatch("Cache16", new(Capacity: 16, DurationMinutes: 30, ShieldMinutes: 5, ResourceSpeed: 2, BotCount: 16, BotDifficulty: BotDifficulty.Hard), DateTimeOffset.UtcNow, 1);
            room16.Advance(0.25);
            Check(room16.BotOrchestrator.IntelCache.RefreshCount == 1, "Tick 1 builds shared WorldIntelCache once");
            room16.Advance(0.25);
            Check(room16.BotOrchestrator.IntelCache.RefreshCount == 1, "Tick 2 within 0.5s window reuses shared WorldIntelCache");
            room16.Advance(0.25);
            Check(room16.BotOrchestrator.IntelCache.RefreshCount == 2, "Tick 3 at 0.5s boundary refreshes WorldIntelCache");
        }

        // 2. CombatEstimator, Mixed-Tribe FormationPlanner, Oasis Wheat Bug Fix, Governor Gate, and Level-0 Repair
        {
            // CombatEstimator accuracy
            var lightCav50 = CombatEstimator.FromUnitCounts(new Dictionary<string, int> { ["romans-lightcavalry"] = 50 }, 1);
            var greekSpear50 = CombatEstimator.FromUnitCounts(new Dictionary<string, int> { ["greeks-spearman"] = 50 }, 1);
            var club50 = CombatEstimator.FromUnitCounts(new Dictionary<string, int> { ["germans-infantry"] = 50 }, 1);
            Check(CombatEstimator.EstimateBattle(lightCav50, greekSpear50).WinConfidence < 0.45, "Spearmen counter cavalry");
            Check(CombatEstimator.EstimateBattle(lightCav50, club50).WinConfidence > 0.70, "Cavalry beats low-defense infantry");

            // Mixed-tribe garrison inside a conquered Greek village holding Roman troops!
            var owner = Guid.NewGuid();
            var conqueredGreek = new VillageEconomy(owner, TribeType.Greeks, new(1000, 1000));
            conqueredGreek.ReplaceGarrison([]);
            conqueredGreek.AddResources(new(8000, 8000, 8000, 12000));
            GiftTroops(conqueredGreek, "romans-swordsman", 35);
            GiftTroops(conqueredGreek, "romans-heavycavalry", 15);
            GiftTroops(conqueredGreek, "romans-wagon", 4);
            GiftTroops(conqueredGreek, "romans-governor", 1);

            Check(FormationPlanner.GetRoleAvailable(conqueredGreek, UnitRole.Swordsman) == 35, "FormationPlanner sees foreign-tribe Swordsmen in conquered garrison");
            Check(FormationPlanner.GetRoleAvailable(conqueredGreek, UnitRole.Wagon) == 4, "FormationPlanner sees foreign-tribe Wagons in conquered garrison");
            var mixedPlan = FormationPlanner.PlanFormation(conqueredGreek, new(1600, 1000), FormationPurpose.Conquest, 40, 15, 5, BotDifficulty.Hard);
            Check(mixedPlan is not null && mixedPlan.Units.GetValueOrDefault("romans-swordsman") > 0 && mixedPlan.Profile.GovernorCount == 1,
                "FormationPlanner builds Conquest formation from mixed-tribe conquered garrison");

            // EstimateOwnedOasisWheatPerMin must NOT double-multiply resourceSpeed or level!
            var oasisCity = new VillageEconomy(owner, TribeType.Romans, new(1000, 1000));
            var oasisWorld = new LogisticsWorld([oasisCity], terrainSeed: 19);
            oasisWorld.AdvanceEconomies(0.25, 1.0, 5.0);
            var ownedOasis = oasisWorld.ReadOases[0];
            ownedOasis.OwnerId = owner;
            ownedOasis.VillageId = oasisCity.Village.Id;
            ownedOasis.Level = 4;
            ownedOasis.AutoTransport = true;
            oasisWorld.AdvanceEconomies(0.25, 2.0, 5.0); // Sets ProductionPerMinute already multiplied by speed=5 & level=4
            var pDict = new Dictionary<Guid, RoomPlayer> { [owner] = new(owner, "Bot", TribeType.Romans, "#2563eb", BotPersonality.Economic, BotDifficulty.Hard) { Economy = oasisCity, Ready = true } };
            var oasisReadCtx = new StandaloneWorldReadContext(oasisWorld, 5.0, BotDifficulty.Hard, pDict);
            var estWheat = EconomyBrain.EstimateOwnedOasisWheatPerMin(oasisCity, owner, oasisReadCtx);
            var expectedWheat = ownedOasis.ProductionPerMinute.Wheat * 0.70;
            Check(Math.Abs(estWheat - expectedWheat) < 0.01,
                $"EstimateOwnedOasisWheatPerMin avoids double-multiplying speed & level (est={estWheat:0.0}, expected={expectedWheat:0.0})");

            // Governor gate: village with MainHall >= 5 but < 25 garrison fighters MUST NOT train Governor even late-game!
            var govCity = new VillageEconomy(owner, TribeType.Romans, new(1000, 1000));
            govCity.AddResources(new(50000, 50000, 50000, 50000));
            var mh = govCity.Village.Buildings.Single(b => b.Type == BuildingType.MainHall);
            for (var lv = 2; lv <= 5; lv++) govCity.Apply(new(Guid.NewGuid(), CommandKind.Upgrade, mh.QueueId), 0);
            govCity.ReplaceGarrison([
                new(BaseUnit.Create(GameCatalog.Units["romans-infantry"]), 10),
                new(BaseUnit.Create(GameCatalog.Units["romans-wagon"]), 3)
            ]);
            // Damage Barracks to Level 0 to verify Level-0 repair priority!
            govCity.DamageBuilding(BuildingType.Barracks, ruin: true);
            Check(govCity.BuildingLevel(BuildingType.Barracks) == 0 && govCity.CanUpgrade(govCity.Village.Buildings.Single(b => b.Type == BuildingType.Barracks)),
                "Damaged Level-0 Barracks on non-ruined village is repairable");

            var govWorld = new LogisticsWorld([govCity], terrainSeed: 21);
            govWorld.Advance(0.25, 900, 300, 3600); // Late expansion stage
            var govCmds = new RecordingCommands(govWorld, () => 900);
            govWorld.BotAct(owner, govCmds, BotPersonality.Aggressive, BotDifficulty.Hard, resourceSpeed: 2);
            var govQueueId = govCity.Training.Single(t => t.Unit.Role == UnitRole.Governor).QueueId;
            Check(!govCmds.Commands.Any(c => c.Kind == CommandKind.Train && c.TargetId == govQueueId),
                "EconomyBrain refuses to train Governor when village garrison < 25 fighters");
            Check(govCity.BuildingLevel(BuildingType.Barracks) >= 1,
                "EconomyBrain prioritizes repairing damaged Level-0 Barracks immediately");
        }

        // 3. Anti-Freeze: PreCountCommittedTargets, Stale Camp Unfreeze, No Distant Merge Pullback, Loot Recycling, and Memory Decay
        {
            var botOwner = Guid.NewGuid();
            var foeOwner = Guid.NewGuid();
            var botCity = new VillageEconomy(botOwner, TribeType.Romans, new(700, 700));
            var foeCity = new VillageEconomy(foeOwner, TribeType.Germans, new(2200, 700));
            var w = new LogisticsWorld([botCity, foeCity], terrainSeed: 33);
            double now = 400;
            void StepW(int steps = 1) { for (var s = 0; s < steps; s++) { now += 0.25; w.AdvanceEconomies(0.25, now, 2); w.Advance(0.25, now, 300, 3600); } }
            StepW();

            botCity.AddResources(new(15000, 15000, 15000, 25000));
            foeCity.AddResources(new(10000, 10000, 10000, 10000));
            GiftTroops(botCity, "romans-swordsman", 60);
            GiftTroops(botCity, "romans-wagon", 6);

            // Spawn a Camped army on an empty corridor -> after >= 75s with zero enemy convoys, it must break camp!
            var campId = w.ApplyWithResult(botOwner, new(Guid.NewGuid(), CommandKind.DispatchArmy, botCity.Village.Id,
                Formation: new Dictionary<string, int> { ["romans-swordsman"] = 30, ["romans-wagon"] = 1 },
                X: 900, Y: 700, Camp: true), now, 300)!.Value;
            for (var i = 0; i < 300 && w.ReadArmies.Single(a => a.Id == campId).Order != "Camped"; i++) StepW();
            Check(w.ReadArmies.Single(a => a.Id == campId).Order == "Camped", "Army established corridor camp");

            var cmds = new RecordingCommands(w, () => now);
            w.BotAct(botOwner, cmds, BotPersonality.Aggressive, BotDifficulty.Hard);
            Check(w.ReadArmies.Single(a => a.Id == campId).Order == "Camped", "Fresh camp stays camped before 75s quiet threshold");

            // Advance 80 seconds with no enemy convoy traffic
            StepW(320);
            cmds.Commands.Clear();
            w.BotAct(botOwner, cmds, BotPersonality.Aggressive, BotDifficulty.Hard);
            var afterQuiet = w.ReadArmies.FirstOrDefault(a => a.Id == campId);
            Check(afterQuiet is null || afterQuiet.Order != "Camped",
                $"Stale Camped army breaks camp after >= 75s without corridor traffic (order={afterQuiet?.Order})");

            // Loot-full Idle army away from villages recycles into nearest safe village via MergeArmies/RecallArmy
            GiftTroops(botCity, "romans-swordsman", 15);
            var lootArmyId = w.ApplyWithResult(botOwner, new(Guid.NewGuid(), CommandKind.DispatchArmy, botCity.Village.Id,
                Formation: new Dictionary<string, int> { ["romans-swordsman"] = 12 },
                X: 1100, Y: 700, Enabled: false, Wagons: 0), now, 300)!.Value;
            for (var i = 0; i < 200 && w.ReadArmies.FirstOrDefault(a => a.Id == lootArmyId)?.Order != "Idle"; i++) StepW();
            var lootArmy = w.ReadArmies.Single(a => a.Id == lootArmyId);
            lootArmy.Loot = new Resources(600, 600, 600, 0); // >= 1500 loot while Idle and < 22 fighters
            cmds.Commands.Clear();
            w.BotAct(botOwner, cmds, BotPersonality.Aggressive, BotDifficulty.Hard);
            Check(cmds.Commands.Any(c => c.Kind is CommandKind.MergeArmies or CommandKind.RecallArmy),
                "Depleted/loot-full Idle army recycles back to nearest safe village instead of freezing");

            // EnemyModelMemory decays LargestObservedEnemyArmy over time
            var mem = new EnemyModelMemory();
            var pers = BotPersonalityProfile.Resolve(botOwner, BotPersonality.Aggressive);
            var players = new Dictionary<Guid, RoomPlayer>
            {
                [botOwner] = new(botOwner, "Bot", TribeType.Romans, "#2563eb", BotPersonality.Aggressive, BotDifficulty.Hard) { Economy = botCity, Ready = true },
                [foeOwner] = new(foeOwner, "Foe", TribeType.Germans, "#dc2626", BotPersonality.Aggressive, BotDifficulty.Hard) { Economy = foeCity, Ready = true }
            };
            var rCtx = new StandaloneWorldReadContext(w, 2.0, BotDifficulty.Hard, players);
            var wCache = new WorldIntelCache();
            GiftTroops(foeCity, "germans-infantry", 80);
            var giantFoe = w.ApplyWithResult(foeOwner, new(Guid.NewGuid(), CommandKind.DispatchArmy, foeCity.Village.Id,
                Formation: new Dictionary<string, int> { ["germans-infantry"] = 80 }, X: 1900, Y: 700, Wagons: 0, Enabled: false), now, 300)!.Value;
            wCache.Invalidate();
            wCache.EnsureFresh(rCtx);
            mem.Update(botOwner, rCtx, wCache, in pers);
            var peakObserved = mem.LargestObservedEnemyArmy;
            Check(peakObserved >= 80, $"EnemyModelMemory records visible large enemy army ({peakObserved})");

            // Recall giant enemy so it vanishes, advance 180s, and verify LargestObservedEnemyArmy decays
            w.Apply(foeOwner, new(Guid.NewGuid(), CommandKind.RecallArmy, giantFoe), now, 300);
            StepW(720); // +180s
            wCache.Invalidate();
            wCache.EnsureFresh(rCtx);
            mem.Update(botOwner, rCtx, wCache, in pers);
            Check(mem.LargestObservedEnemyArmy < peakObserved - 20,
                $"LargestObservedEnemyArmy decays smoothly over time ({peakObserved} -> {mem.LargestObservedEnemyArmy})");
        }

        // 4. REGRESSION: Post-Conquest 2nd Village (No Freeze + Secure Province + SendResources Bootstrap + Dual-Village Active Attacks)
        {
            var botId = Guid.NewGuid();
            var victimId = Guid.NewGuid();
            var enemy2Id = Guid.NewGuid();

            var mainHome = new VillageEconomy(botId, TribeType.Romans, new(700, 900));
            var conqueredCity = new VillageEconomy(victimId, TribeType.Greeks, new(1150, 900));
            var remainingEnemy = new VillageEconomy(enemy2Id, TribeType.Germans, new(1750, 900));
            var w = new LogisticsWorld([mainHome, conqueredCity, remainingEnemy], terrainSeed: 44);
            double now = 500;
            void Step(int steps = 1) { for (var s = 0; s < steps; s++) { now += 0.25; w.AdvanceEconomies(0.25, now, 2); w.Advance(0.25, now, 300, 3600); } }
            Step();

            // Simulate freshly conquered 2nd village (0 garrison, low resources, foreign tribe Greeks) + main village with abundant surplus
            conqueredCity.ChangeOwner(botId, null);
            conqueredCity.ReplaceGarrison([]);
            conqueredCity.Pay(conqueredCity.Resources); // Empty stock right after conquest
            conqueredCity.AddResources(new(150, 150, 150, 150));

            mainHome.AddResources(new(3500, 3500, 3500, 3500)); // > 80% capacity surplus
            GiftTroops(mainHome, "romans-swordsman", 60);
            GiftTroops(mainHome, "romans-wagon", 8);

            remainingEnemy.ReplaceGarrison([new(BaseUnit.Create(GameCatalog.Units["germans-infantry"]), 12)]);

            // Place the victorious 80-man conquering army right outside the conquered 2nd village (Idle after conquest!)
            var conquerorId = w.ApplyWithResult(botId, new(Guid.NewGuid(), CommandKind.DispatchArmy, mainHome.Village.Id,
                Formation: new Dictionary<string, int> { ["romans-swordsman"] = 55, ["romans-wagon"] = 2 },
                X: conqueredCity.Village.Position.X + 20, Y: conqueredCity.Village.Position.Y, Enabled: true), now, 300)!.Value;
            for (var i = 0; i < 400 && w.ReadArmies.Single(a => a.Id == conquerorId).Order != "Idle"; i++) Step();

            // Give mainHome a fresh garrison too so both villages can project force
            GiftTroops(mainHome, "romans-swordsman", 50);

            var cmds = new RecordingCommands(w, () => now);
            w.BotAct(botId, cmds, BotPersonality.Aggressive, BotDifficulty.Hard, resourceSpeed: 2);
            Step(4);
            w.BotAct(botId, cmds, BotPersonality.Aggressive, BotDifficulty.Hard, resourceSpeed: 2);

            // Verify 1: Main village shipped bootstrap resources to the conquered 2nd village via SendResources!
            Check(cmds.Commands.Any(c => c.Kind == CommandKind.SendResources && c.TargetId == mainHome.Village.Id && c.DestinationId == conqueredCity.Village.Id),
                "Main village ships bootstrap SendResources convoy to newly conquered 2nd village");

            // Verify 2: Conquering army secured the newly conquered village (Reinforce/MergeArmies) AND remaining surplus did NOT freeze!
            var securedProvince = cmds.Commands.Any(c =>
                (c.Kind == CommandKind.Reinforce && c.DestinationId == conqueredCity.Village.Id)
                || (c.Kind == CommandKind.MergeArmies && c.TargetId == conqueredCity.Village.Id));
            Check(securedProvince, "Conquering army immediately secures newly conquered 2nd village");

            var activeOffense = w.ReadArmies.Any(a => a.OwnerId == botId && a.Order is "Approaching" or "Sieging" or "Occupying" or "Attacking");
            Check(activeOffense, "Post-conquest surplus army and villages stay active on offense instead of freezing");
        }

        // 5. REGRESSION: DefendHome Garrison Discipline (No Suicide Sally-Out vs Strong Attacker; Relief by External Force; Crush Tiny Attacker)
        {
            var defId = Guid.NewGuid();
            var attId = Guid.NewGuid();
            var defCity = new VillageEconomy(defId, TribeType.Greeks, new(900, 900));
            var attCity = new VillageEconomy(attId, TribeType.Germans, new(1500, 900));
            var w = new LogisticsWorld([defCity, attCity], terrainSeed: 55);
            double now = 500;
            void Step(int steps = 1) { for (var s = 0; s < steps; s++) { now += 0.25; w.AdvanceEconomies(0.25, now, 1); w.Advance(0.25, now, 300, 3600); } }
            Step();

            // Upgrade Greeks wall so garrison has huge wall advantage behind walls, but loses/trades badly in the open
            defCity.AddResources(new(15000, 15000, 15000, 15000));
            var mh = defCity.Village.Buildings.Single(b => b.Type == BuildingType.MainHall);
            var wall = defCity.Village.Buildings.Single(b => b.Type == BuildingType.Wall);
            for (var lv = 2; lv <= 5; lv++) { defCity.Apply(new(Guid.NewGuid(), CommandKind.Upgrade, mh.QueueId), now); defCity.Apply(new(Guid.NewGuid(), CommandKind.Upgrade, wall.QueueId), now); }

            defCity.ReplaceGarrison([
                new(BaseUnit.Create(GameCatalog.Units["greeks-spearman"]), 40),
                new(BaseUnit.Create(GameCatalog.Units["greeks-wagon"]), 3)
            ]);
            attCity.AddResources(new(10000, 10000, 10000, 20000));
            GiftTroops(attCity, "germans-swordsman", 55);

            // Strong attacker marches on defCity -> defCity MUST keep its 40 Spearmen behind walls (NO DispatchArmy sally-out!)
            w.Apply(attId, new(Guid.NewGuid(), CommandKind.DispatchArmy, attCity.Village.Id,
                Formation: new Dictionary<string, int> { ["germans-swordsman"] = 55 },
                DestinationId: defCity.Village.Id, X: defCity.Village.Position.X, Y: defCity.Village.Position.Y,
                Objective: AttackObjective.Raid, Wagons: 0, Enabled: false), now, 300);
            Step(4);

            var defCmds = new RecordingCommands(w, () => now);
            w.BotAct(defId, defCmds, BotPersonality.Defensive, BotDifficulty.Hard);
            var salliedOut = defCmds.Commands.Any(c => c.Kind == CommandKind.DispatchArmy && c.TargetId == defCity.Village.Id);
            Check(!salliedOut, "DefendHome discipline: threatened village keeps garrison behind walls against strong attacker instead of suicide sally-out");

            // Now add a strong external field relief army of defId -> external field army MUST attack the invader!
            GiftTroops(defCity, "greeks-heavycavalry", 60);
            var reliefId = w.ApplyWithResult(defId, new(Guid.NewGuid(), CommandKind.DispatchArmy, defCity.Village.Id,
                Formation: new Dictionary<string, int> { ["greeks-heavycavalry"] = 60 },
                X: defCity.Village.Position.X - 180, Y: defCity.Village.Position.Y, Wagons: 0, Enabled: false), now, 300)!.Value;
            for (var i = 0; i < 120 && w.ReadArmies.Single(a => a.Id == reliefId).Order != "Idle"; i++) Step();

            defCmds.Commands.Clear();
            w.BotAct(defId, defCmds, BotPersonality.Defensive, BotDifficulty.Hard);
            Check(defCmds.Commands.Any(c => c.Kind == CommandKind.AttackArmy && c.TargetId == reliefId),
                "External field army relieves threatened home village while home garrison holds behind walls");
        }

        // 6. REGRESSION: Coordinated Multi-Village Wave + Coalition 2v1 + Automatic Support for Human Ally
        {
            // 6a. Single bot with 2 villages launches a Coordinated Wave when each village alone is too weak!
            var botId = Guid.NewGuid();
            var strongEnemyId = Guid.NewGuid();
            var v1 = new VillageEconomy(botId, TribeType.Romans, new(700, 700));
            var v2 = new VillageEconomy(Guid.NewGuid(), TribeType.Romans, new(700, 1050));
            var strongFoe = new VillageEconomy(strongEnemyId, TribeType.Germans, new(1250, 875));
            var waveWorld = new LogisticsWorld([v1, v2, strongFoe], terrainSeed: 66);
            v2.Village.TransferTo(botId);
            double wt = 500;
            waveWorld.Advance(0.25, wt, 300, 3600);

            v1.AddResources(new(12000, 12000, 12000, 20000));
            v2.AddResources(new(12000, 12000, 12000, 20000));
            strongFoe.AddResources(new(12000, 12000, 12000, 20000));
            v1.ReplaceGarrison([new(BaseUnit.Create(GameCatalog.Units["romans-swordsman"]), 36), new(BaseUnit.Create(GameCatalog.Units["romans-wagon"]), 3)]);
            v2.ReplaceGarrison([new(BaseUnit.Create(GameCatalog.Units["romans-swordsman"]), 36), new(BaseUnit.Create(GameCatalog.Units["romans-wagon"]), 3)]);

            // Spawn a 50-swordsman enemy field army right between them: 30 swordsmen solo loses (<0.20 conf), 30+30=60 wins decisively!
            GiftTroops(strongFoe, "germans-swordsman", 46);
            var foeArmyId = waveWorld.ApplyWithResult(strongEnemyId, new(Guid.NewGuid(), CommandKind.DispatchArmy, strongFoe.Village.Id,
                Formation: new Dictionary<string, int> { ["germans-swordsman"] = 46 },
                X: 1050, Y: 875, Wagons: 0, Enabled: false), wt, 300)!.Value;
            for (var i = 0; i < 160 && waveWorld.ReadArmies.Single(a => a.Id == foeArmyId).Order != "Idle"; i++)
            { wt += 0.25; waveWorld.Advance(0.25, wt, 300, 3600); }

            var waveCmds = new RecordingCommands(waveWorld, () => wt);
            waveWorld.BotAct(botId, waveCmds, BotPersonality.Aggressive, BotDifficulty.Hard);
            var attackingFoe = waveCmds.Commands.Count(c => c.Kind == CommandKind.AttackArmy && c.DestinationId == foeArmyId);
            Check(attackingFoe >= 2,
                $"Coordinated Wave Coordinator launches both villages together against strong enemy army (attackers={attackingFoe})");

            // 6b. CoalitionBlackboard: Allied bot automatically backs up a HUMAN ALLY's attack (2v1) against a strong enemy!
            var humanId = Guid.NewGuid();
            var allyBotId = Guid.NewGuid();
            var bossEnemyId = Guid.NewGuid();
            var humanCity = new VillageEconomy(humanId, TribeType.Romans, new(700, 700));
            var allyBotCity = new VillageEconomy(allyBotId, TribeType.Greeks, new(700, 1000));
            var bossCity = new VillageEconomy(bossEnemyId, TribeType.Germans, new(1250, 850));
            var coopWorld = new LogisticsWorld([humanCity, allyBotCity, bossCity], terrainSeed: 77);
            coopWorld.ConfigureBotContext(BotDifficulty.Hard, [allyBotId], [humanId]);
            coopWorld.SetAlliances([new(humanId, allyBotId, 0)]);
            double ct = 500;
            coopWorld.Advance(0.25, ct, 300, 3600);

            humanCity.AddResources(new(12000, 12000, 12000, 20000));
            allyBotCity.AddResources(new(12000, 12000, 12000, 20000));
            bossCity.AddResources(new(12000, 12000, 12000, 20000));
            GiftTroops(humanCity, "romans-swordsman", 45);
            allyBotCity.ReplaceGarrison([new(BaseUnit.Create(GameCatalog.Units["greeks-swordsman"]), 42), new(BaseUnit.Create(GameCatalog.Units["greeks-wagon"]), 4)]);
            GiftTroops(bossCity, "germans-swordsman", 50);

            var bossArmyId = coopWorld.ApplyWithResult(bossEnemyId, new(Guid.NewGuid(), CommandKind.DispatchArmy, bossCity.Village.Id,
                Formation: new Dictionary<string, int> { ["germans-swordsman"] = 50 },
                X: 1050, Y: 850, Wagons: 0, Enabled: false), ct, 300)!.Value;
            for (var i = 0; i < 160 && coopWorld.ReadArmies.Single(a => a.Id == bossArmyId).Order != "Idle"; i++)
            { ct += 0.25; coopWorld.Advance(0.25, ct, 300, 3600); }

            // Human ally launches an attack on bossArmy -> alone allyBotCity (36 usable vs 50) wouldn't win, WITH human ally (45+36 vs 50) it joins 2v1!
            var humanArmyId = coopWorld.ApplyWithResult(humanId, new(Guid.NewGuid(), CommandKind.DispatchArmy, humanCity.Village.Id,
                Formation: new Dictionary<string, int> { ["romans-swordsman"] = 45 },
                X: 1050, Y: 850, Wagons: 0, Enabled: false), ct, 300)!.Value;
            coopWorld.Apply(humanId, new(Guid.NewGuid(), CommandKind.AttackArmy, humanArmyId, DestinationId: bossArmyId), ct, 300);

            var allyCmds = new RecordingCommands(coopWorld, () => ct);
            coopWorld.BotAct(allyBotId, allyCmds, BotPersonality.Aggressive, BotDifficulty.Hard);
            Check(allyCmds.Commands.Any(c => c.Kind == CommandKind.AttackArmy && c.DestinationId == bossArmyId),
                "CoalitionBlackboard: Allied bot automatically joins Human Ally's attack for a decisive 2v1");

            // 6c. Allied economic aid: Bot with surplus sends SendResources aid to starving Human Ally!
            ct += 1.0;
            coopWorld.Advance(0.25, ct, 300, 3600);
            humanCity.Pay(humanCity.Resources); // Human ally is out of wheat/resources
            GiftTroops(allyBotCity, "greeks-wagon", 4);
            allyBotCity.ReceiveCargo(new(8000, 8000, 8000, 8000)); // Genuine big surplus even after upgrades
            allyCmds.Commands.Clear();
            coopWorld.BotAct(allyBotId, allyCmds, BotPersonality.Economic, BotDifficulty.Hard);
            Check(allyCmds.Commands.Any(c => c.Kind == CommandKind.SendResources && c.DestinationId == humanCity.Village.Id),
                "CoalitionBlackboard: Surplus allied bot sends SendResources economic aid to starving Human Ally");
        }

        // 7. Fast Live 8-Bot Match Sanity & Diplomacy Pause/Grudge Check
        {
            var settings = new RoomSettings(Capacity: 8, DurationMinutes: 30, ShieldMinutes: 5, ResourceSpeed: 3, BotCount: 8, BotDifficulty: BotDifficulty.Hard, CastleUnlockMinutes: 10);
            var room = GameRoom.CreateBotMatch("AiCoreLive", settings, DateTimeOffset.UtcNow, speedMultiplier: 20);
            for (var tick = 0; tick < 120 && room.Status == RoomStatus.Running; tick++)
                room.Advance(0.25);

            Check(room.Status != RoomStatus.Faulted, "8-bot Hard live match runs cleanly without faulting");
            var econTurns = room.Players.Values.Sum(p => room.BotOrchestrator.GetOrCreateBlackboard(p.Id).EconomyDecisionCount);
            var milTurns = room.Players.Values.Sum(p => room.BotOrchestrator.GetOrCreateBlackboard(p.Id).MilitaryDecisionCount);
            Check(econTurns > 100 && milTurns > 100, $"All bots actively run Economy ({econTurns}) and Military ({milTurns}) brains");
        }

        // 8. REGRESSION: Last Surviving Team Bot Besieged (Unblocks Returning Armies + Last-Stand Relief + Zero Freeze!)
        {
            var lastId = Guid.NewGuid();
            var invaderId = Guid.NewGuid();
            var lastCity = new VillageEconomy(lastId, TribeType.Romans, new(900, 900));
            var invaderCity = new VillageEconomy(invaderId, TribeType.Germans, new(1500, 900));
            var w = new LogisticsWorld([lastCity, invaderCity], terrainSeed: 88);
            double now = 500;
            void Step(int steps = 1) { for (var s = 0; s < steps; s++) { now += 0.25; w.AdvanceEconomies(0.25, now, 1); w.Advance(0.25, now, 300, 3600); } }
            Step();

            lastCity.AddResources(new(12000, 12000, 12000, 20000));
            invaderCity.AddResources(new(12000, 12000, 12000, 20000));
            lastCity.ReplaceGarrison([
                new(BaseUnit.Create(GameCatalog.Units["romans-spearman"]), 120),
                new(BaseUnit.Create(GameCatalog.Units["romans-swordsman"]), 60),
                new(BaseUnit.Create(GameCatalog.Units["romans-wagon"]), 4)
            ]);
            GiftTroops(invaderCity, "germans-swordsman", 160);

            // Spawn two external field armies for lastId: one Returning (as if from a fallen teammate) and one Idle
            var returningId = w.ApplyWithResult(lastId, new(Guid.NewGuid(), CommandKind.DispatchArmy, lastCity.Village.Id,
                Formation: new Dictionary<string, int> { ["romans-swordsman"] = 30 }, X: 760, Y: 900, Wagons: 0, Enabled: false), now, 300)!.Value;
            var idleFieldId = w.ApplyWithResult(lastId, new(Guid.NewGuid(), CommandKind.DispatchArmy, lastCity.Village.Id,
                Formation: new Dictionary<string, int> { ["romans-swordsman"] = 30 }, X: 740, Y: 960, Wagons: 0, Enabled: false), now, 300)!.Value;
            for (var i = 0; i < 160 && w.ReadArmies.Any(a => a.OwnerId == lastId && a.Order != "Idle"); i++) Step();

            // Invader besieges lastCity with 160 swordsmen, then returningId is routed/recalled toward the besieged home (simulating fallen ally site)!
            w.Apply(invaderId, new(Guid.NewGuid(), CommandKind.DispatchArmy, invaderCity.Village.Id,
                Formation: new Dictionary<string, int> { ["germans-swordsman"] = 160 },
                DestinationId: lastCity.Village.Id, X: lastCity.Village.Position.X, Y: lastCity.Village.Position.Y,
                Objective: AttackObjective.Blockade, Wagons: 0, Enabled: false), now, 300);
            for (var i = 0; i < 600 && !lastCity.Besieged; i++) Step();
            Check(lastCity.Besieged, "Invader established siege on last surviving bot's village");

            w.Apply(lastId, new(Guid.NewGuid(), CommandKind.RecallArmy, returningId), now, 300);
            Step(40); // Advance 10s so returningId walks up to the 65u besieged perimeter and hits blockedReturn!
            Check(w.ReadArmies.Single(a => a.Id == returningId).Order == "Returning", "Returning army is blocked outside besieged home before BotAct");

            var cmds = new RecordingCommands(w, () => now);
            w.BotAct(lastId, cmds, BotPersonality.Defensive, BotDifficulty.Hard);

            var retArmy = w.ReadArmies.Single(a => a.Id == returningId);
            var idleArmy = w.ReadArmies.Single(a => a.Id == idleFieldId);
            Check(retArmy.Order is "Attacking" or "Merging" && idleArmy.Order is "Attacking" or "Merging",
                $"Last survivor unblocks Returning army and mobilizes field armies (ret={retArmy.Order}, idle={idleArmy.Order})");
            Check(!cmds.Commands.Any(c => c.Kind == CommandKind.RecallArmy),
                "RecycleIdleArmies NEVER calls RecallArmy into a besieged village");

            // Advance until field merge finishes, then verify the rallied relief force actively attacks/battles the besieger!
            for (var s = 0; s < 80 && w.ReadArmies.Any(a => a.OwnerId == lastId && a.Order == "Merging"); s++) Step();
            w.BotAct(lastId, cmds, BotPersonality.Defensive, BotDifficulty.Hard);
            var ownStates = string.Join(",", w.ReadArmies.Where(a => a.OwnerId == lastId).Select(a => $"{a.Order}:{a.TargetId}"));
            var rallying = w.ReadArmies.Any(a => a.OwnerId == lastId && a.Order is "Attacking" or "Battle");
            Check(rallying, $"Rallied field relief force actively charges/battles the besieger instead of freezing (besieged={lastCity.Besieged}, own={ownStates})");
        }

        // 9. REGRESSION: Anti-Thrashing (Zero 0.5s Target Flip-Flopping across 10 consecutive Hard bot turns!)
        {
            var botId = Guid.NewGuid();
            var e1Id = Guid.NewGuid();
            var e2Id = Guid.NewGuid();
            var botV = new VillageEconomy(botId, TribeType.Romans, new(700, 900));
            var e1V = new VillageEconomy(e1Id, TribeType.Germans, new(1500, 650));
            var e2V = new VillageEconomy(e2Id, TribeType.Greeks, new(1500, 1150));
            var w = new LogisticsWorld([botV, e1V, e2V], terrainSeed: 99);
            double now = 500;
            void Step(int steps = 1) { for (var s = 0; s < steps; s++) { now += 0.25; w.AdvanceEconomies(0.25, now, 1); w.Advance(0.25, now, 300, 3600); } }
            Step();

            botV.AddResources(new(12000, 12000, 12000, 20000));
            e1V.AddResources(new(12000, 12000, 12000, 20000));
            e2V.AddResources(new(12000, 12000, 12000, 20000));
            botV.ReplaceGarrison([
                new(BaseUnit.Create(GameCatalog.Units["romans-swordsman"]), 140),
                new(BaseUnit.Create(GameCatalog.Units["romans-wagon"]), 6)
            ]);
            GiftTroops(e1V, "germans-swordsman", 45);
            GiftTroops(e2V, "greeks-swordsman", 45);

            // Spawn 2 strong enemy armies at equal distances so naive wave logic would ping-pong between them!
            w.Apply(e1Id, new(Guid.NewGuid(), CommandKind.DispatchArmy, e1V.Village.Id,
                Formation: new Dictionary<string, int> { ["germans-swordsman"] = 45 }, X: 1250, Y: 700, Wagons: 0, Enabled: false), now, 300);
            w.Apply(e2Id, new(Guid.NewGuid(), CommandKind.DispatchArmy, e2V.Village.Id,
                Formation: new Dictionary<string, int> { ["greeks-swordsman"] = 45 }, X: 1250, Y: 1100, Wagons: 0, Enabled: false), now, 300);

            var a1Id = w.ApplyWithResult(botId, new(Guid.NewGuid(), CommandKind.DispatchArmy, botV.Village.Id,
                Formation: new Dictionary<string, int> { ["romans-swordsman"] = 55 }, X: 820, Y: 620, Wagons: 0, Enabled: false), now, 300)!.Value;
            var a2Id = w.ApplyWithResult(botId, new(Guid.NewGuid(), CommandKind.DispatchArmy, botV.Village.Id,
                Formation: new Dictionary<string, int> { ["romans-swordsman"] = 55 }, X: 820, Y: 1180, Wagons: 0, Enabled: false), now, 300)!.Value;
            for (var i = 0; i < 200 && w.ReadArmies.Any(a => a.Order != "Idle"); i++) Step();

            var cmds = new RecordingCommands(w, () => now);
            w.BotAct(botId, cmds, BotPersonality.Aggressive, BotDifficulty.Hard);
            var initialTarget1 = w.ReadArmies.Single(a => a.Id == a1Id).TargetId;
            var initialTarget2 = w.ReadArmies.Single(a => a.Id == a2Id).TargetId;
            Check(initialTarget1 is not null && initialTarget2 is not null, "Both field armies commit to valid initial targets");

            var targetSwitches = 0;
            for (var tick = 0; tick < 10; tick++)
            {
                Step(2); // +0.5s (Hard bot action interval!)
                w.BotAct(botId, cmds, BotPersonality.Aggressive, BotDifficulty.Hard);
                var cur1 = w.ReadArmies.FirstOrDefault(a => a.Id == a1Id);
                var cur2 = w.ReadArmies.FirstOrDefault(a => a.Id == a2Id);
                if (cur1 is not null && cur1.TargetId != initialTarget1 && cur1.Order is not ("Battle" or "Idle"))
                    targetSwitches++;
                if (cur2 is not null && cur2.TargetId != initialTarget2 && cur2.Order is not ("Battle" or "Idle"))
                    targetSwitches++;
            }
            Check(targetSwitches == 0,
                $"Zero 0.5s target thrashing across 10 consecutive Hard bot turns (observed switches={targetSwitches})");
        }

        // 10. REGRESSION: Crown Keep Mega-Stack Counterplay (Outer bots mobilize at Progress>=120s, turn Merging armies around, and/or strike empty holder village!)
        {
            var humanId = Guid.NewGuid();
            var botAId = Guid.NewGuid();
            var botBId = Guid.NewGuid();
            var humanV = new VillageEconomy(humanId, TribeType.Persians, new(3600, 2250));
            var botAV = new VillageEconomy(botAId, TribeType.Greeks, new(900, 3500));   // Outer bottom-left (like Purple!)
            var botBV = new VillageEconomy(botBId, TribeType.Romans, new(900, 1000));   // Outer top-left
            var w = new LogisticsWorld([humanV, botAV, botBV], terrainSeed: 108);
            w.ConfigureBotContext(BotDifficulty.Hard, [botAId, botBId], [humanId]);

            double t = 1805; // Crown Keep unlocks at 1800s (duration 3600s)
            void Step(int steps = 1) { for (var s = 0; s < steps; s++) { t += 0.25; w.AdvanceEconomies(0.25, t, 2); w.Advance(0.25, t, 300, 3600); } }
            Step();

            humanV.ReceiveCargo(new(20000, 20000, 20000, 50000));
            botAV.ReceiveCargo(new(20000, 20000, 20000, 40000));
            botBV.ReceiveCargo(new(20000, 20000, 20000, 40000));

            // Human puts a huge 450-swordsman stack on Crown Keep, leaving humanV empty!
            humanV.ReplaceGarrison([
                new(BaseUnit.Create(GameCatalog.Units["persians-swordsman"]), 450),
                new(BaseUnit.Create(GameCatalog.Units["persians-wagon"]), 20)
            ]);
            var keepId = w.ReadCastle.Id;
            w.Apply(humanId, new(Guid.NewGuid(), CommandKind.DispatchArmy, humanV.Village.Id,
                Formation: new Dictionary<string, int> { ["persians-swordsman"] = 450, ["persians-wagon"] = 18 },
                DestinationId: keepId, X: w.ReadCastle.Position.X, Y: w.ReadCastle.Position.Y), t, 300);

            // Give Bot A a field army crawling back to merge into botAV + garrison, and give Bot B a full garrison
            botAV.ReplaceGarrison([
                new(BaseUnit.Create(GameCatalog.Units["greeks-swordsman"]), 140),
                new(BaseUnit.Create(GameCatalog.Units["greeks-wagon"]), 10)
            ]);
            botBV.ReplaceGarrison([
                new(BaseUnit.Create(GameCatalog.Units["romans-swordsman"]), 140),
                new(BaseUnit.Create(GameCatalog.Units["romans-wagon"]), 10)
            ]);
            var purpleFieldId = w.ApplyWithResult(botAId, new(Guid.NewGuid(), CommandKind.DispatchArmy, botAV.Village.Id,
                Formation: new Dictionary<string, int> { ["greeks-swordsman"] = 60, ["greeks-wagon"] = 3 },
                X: 2250, Y: 3600, Enabled: true), t, 300)!.Value;

            // Advance until Human holds Crown Keep for >= 130s (still 170s left on the clock!)
            for (var i = 0; i < 1600 && w.ReadCastle.Progress < 130.0; i++) Step();
            Check(w.ReadCastle.Controller == humanId && w.ReadCastle.Progress >= 130.0,
                $"Human holds Crown Keep at >= 130s (progress={w.ReadCastle.Progress:0})");

            // Put Bot A's field army into slow village-merge (simulating previously recycled army!)
            if (w.ReadArmies.Any(a => a.Id == purpleFieldId))
                w.Apply(botAId, new(Guid.NewGuid(), CommandKind.MergeArmies, botAV.Village.Id, TargetIds: [purpleFieldId]), t, 300);

            var cmdsA = new RecordingCommands(w, () => t);
            var cmdsB = new RecordingCommands(w, () => t);
            w.BotAct(botAId, cmdsA, BotPersonality.Defensive, BotDifficulty.Hard, resourceSpeed: 2);
            w.BotAct(botBId, cmdsB, BotPersonality.Economic, BotDifficulty.Hard, resourceSpeed: 2);

            var botAMobilized = w.ReadArmies.Any(a => a.OwnerId == botAId && (a.Order == "Capturing" || (a.Order == "Approaching" && a.TargetId == humanV.Village.Id)));
            var botBMobilized = w.ReadArmies.Any(a => a.OwnerId == botBId && (a.Order == "Capturing" || (a.Order == "Approaching" && a.TargetId == humanV.Village.Id)));
            var purpleTurnedAround = w.ReadArmies.FirstOrDefault(a => a.Id == purpleFieldId)?.Order is "Capturing" or "Approaching";
            Check(purpleTurnedAround,
                $"Outer bot's Merging field army immediately turns around during Crown Keep crisis (order={w.ReadArmies.FirstOrDefault(a => a.Id == purpleFieldId)?.Order})");
            Check(botAMobilized && botBMobilized,
                $"BOTH outer bots actively contest Crown Keep or counter-attack holder's empty village at Progress>=130s (botA={botAMobilized}, botB={botBMobilized})");
        }

        // 11. PERMANENT GATE: Static Architecture Invariants Scanner (enforces Single Command Authority, Fair FoW, Zero-Snapshot/LINQ, Modularity)
        CheckAiArchitectureInvariants(Check);

        // 12. PERMANENT GATE: ArmyCommandGate Direct Runtime Safety Contract
        CheckArmyCommandGateContract(Check, GiftTroops);

        // 13. PERMANENT GATE: Live Match Invariant Watchdog (8-Player FFA w/ Crown Keep + 4v4 Team War)
        CheckLiveMatchInvariants(Check);

        return checks;
    }

    private static string FindAiSourceRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "backend", "AI");
            if (Directory.Exists(candidate)) return candidate;
            dir = dir.Parent;
        }
        var cwdCandidate = Path.Combine(Directory.GetCurrentDirectory(), "backend", "AI");
        if (Directory.Exists(cwdCandidate)) return cwdCandidate;
        throw new DirectoryNotFoundException("Could not locate backend/AI directory from test runner.");
    }

    private static void CheckAiArchitectureInvariants(Action<bool, string> Check)
    {
        var aiRoot = FindAiSourceRoot();
        var csFiles = Directory.GetFiles(aiRoot, "*.cs", SearchOption.AllDirectories);
        Check(csFiles.Length >= 15, $"Architecture Guard located backend/AI sources ({csFiles.Length} files)");

        string[] forbiddenArmyKinds =
        [
            "CommandKind.DispatchArmy",
            "CommandKind.AttackArmy",
            "CommandKind.BeginSiege",
            "CommandKind.CaptureCastle",
            "CommandKind.CaptureOasis",
            "CommandKind.BurnOasis",
            "CommandKind.BesiegeOasis",
            "CommandKind.InterceptConvoy",
            "CommandKind.Reinforce",
            "CommandKind.CampArmy",
            "CommandKind.MoveArmy",
            "CommandKind.RecallArmy",
            "CommandKind.Scout",
            "CommandKind.MergeArmies"
        ];

        HashSet<string> rawGarrisonWhitelist = new(StringComparer.OrdinalIgnoreCase)
        {
            "EconomyBrain.cs",
            "FormationPlanner.cs",
            "ArmyMicroController.cs",
            "MilitaryTaskGenerator.cs",
            "CombatEstimator.cs",
            "WorldIntelCache.cs"
        };

        var commandBypassViolations = new List<string>();
        var snapshotOrLinqViolations = new List<string>();
        var rawGarrisonViolations = new List<string>();
        var monolithViolations = new List<string>();

        foreach (var file in csFiles)
        {
            var fileName = Path.GetFileName(file);
            var relPath = Path.GetRelativePath(aiRoot, file).Replace('\\', '/');
            var lines = File.ReadAllLines(file);

            if (lines.Length > 1500)
                monolithViolations.Add($"{relPath} ({lines.Length} lines > 1500)");
            if (fileName.Equals("MilitaryBrain.cs", StringComparison.OrdinalIgnoreCase) && lines.Length > 300)
                monolithViolations.Add($"{relPath} must stay a thin orchestrator ({lines.Length} lines > 300)");

            for (var lineIdx = 0; lineIdx < lines.Length; lineIdx++)
            {
                var line = lines[lineIdx];
                var trimmed = line.TrimStart();
                // Ignore pure single-line/doc comments when scanning code tokens
                if (trimmed.StartsWith("//", StringComparison.Ordinal)) continue;

                // Strip inline trailing comment before token check
                var commentPos = line.IndexOf("//", StringComparison.Ordinal);
                var code = commentPos >= 0 ? line[..commentPos] : line;

                // Gate 1: Single Command Authority — ONLY ArmyCommandGate.cs may emit army commands,
                // and NO file in Domains/ may ever access IGameCommands, context.Commands, or raw CommandKind directly!
                if (!fileName.Equals("ArmyCommandGate.cs", StringComparison.OrdinalIgnoreCase))
                {
                    for (var k = 0; k < forbiddenArmyKinds.Length; k++)
                    {
                        if (code.Contains(forbiddenArmyKinds[k], StringComparison.Ordinal))
                            commandBypassViolations.Add($"{relPath}:{lineIdx + 1} bypasses ArmyCommandGate ({forbiddenArmyKinds[k]})");
                    }
                }
                if (relPath.StartsWith("Domains/", StringComparison.OrdinalIgnoreCase))
                {
                    if (code.Contains("IGameCommands", StringComparison.Ordinal)
                        || code.Contains("context.Commands", StringComparison.Ordinal)
                        || code.Contains("CommandKind.", StringComparison.Ordinal))
                        commandBypassViolations.Add($"{relPath}:{lineIdx + 1} accesses raw commands directly in Domains/");
                }
                if (fileName.Equals("BotCommandDispatcher.cs", StringComparison.OrdinalIgnoreCase)
                    && code.Contains("public CommandResult Execute(", StringComparison.Ordinal))
                {
                    commandBypassViolations.Add($"{relPath}:{lineIdx + 1} exposes raw Execute(GameCommand) escape hatch");
                }

                // Gate 2: Zero Snapshot() and zero System.Linq in hot AI code
                if (code.Contains("Snapshot(", StringComparison.Ordinal))
                    snapshotOrLinqViolations.Add($"{relPath}:{lineIdx + 1} calls Snapshot()");
                if (code.Contains("using System.Linq;", StringComparison.Ordinal))
                    snapshotOrLinqViolations.Add($"{relPath}:{lineIdx + 1} imports System.Linq");

                // Gate 3: Fair Fog-of-War — RawGarrison only allowed in audited own-village files
                if (code.Contains(".RawGarrison", StringComparison.Ordinal) && !rawGarrisonWhitelist.Contains(fileName))
                    rawGarrisonViolations.Add($"{relPath}:{lineIdx + 1} accesses .RawGarrison outside whitelist");
            }
        }

        Check(commandBypassViolations.Count == 0,
            $"Architecture Gate [Single Command Authority]: ZERO army commands outside ArmyCommandGate ({string.Join("; ", commandBypassViolations)})");
        Check(snapshotOrLinqViolations.Count == 0,
            $"Architecture Gate [Zero-Alloc / Zero-Snapshot]: ZERO Snapshot() or System.Linq in backend/AI ({string.Join("; ", snapshotOrLinqViolations)})");
        Check(rawGarrisonViolations.Count == 0,
            $"Architecture Gate [Fair Fog-of-War]: .RawGarrison restricted to audited own-village modules ({string.Join("; ", rawGarrisonViolations)})");
        Check(monolithViolations.Count == 0,
            $"Architecture Gate [Modularity]: All AI modules <= 1500 lines & MilitaryBrain <= 300 ({string.Join("; ", monolithViolations)})");
    }

    private static void CheckArmyCommandGateContract(Action<bool, string> Check, Action<VillageEconomy, string, int> GiftTroops)
    {
        var botId = Guid.NewGuid();
        var foeId = Guid.NewGuid();
        var botV = new VillageEconomy(botId, TribeType.Romans, new(900, 900));
        var foeV = new VillageEconomy(foeId, TribeType.Germans, new(1400, 900));
        var w = new LogisticsWorld([botV, foeV], terrainSeed: 121);
        double t = 500;
        void Step(int steps = 1) { for (var s = 0; s < steps; s++) { t += 0.25; w.AdvanceEconomies(0.25, t, 1); w.Advance(0.25, t, 300, 3600); } }
        Step();

        botV.AddResources(new(12000, 12000, 12000, 20000));
        foeV.AddResources(new(12000, 12000, 12000, 20000));
        GiftTroops(botV, "romans-swordsman", 60);
        GiftTroops(foeV, "germans-swordsman", 80);

        var armyId = w.ApplyWithResult(botId, new(Guid.NewGuid(), CommandKind.DispatchArmy, botV.Village.Id,
            Formation: new Dictionary<string, int> { ["romans-swordsman"] = 30 }, X: 750, Y: 900, Wagons: 0, Enabled: false), t, 300)!.Value;
        for (var i = 0; i < 120 && w.ReadArmies.Single(a => a.Id == armyId).Order != "Idle"; i++) Step();

        // Besiege botV
        w.Apply(foeId, new(Guid.NewGuid(), CommandKind.DispatchArmy, foeV.Village.Id,
            Formation: new Dictionary<string, int> { ["germans-swordsman"] = 80 },
            DestinationId: botV.Village.Id, X: botV.Village.Position.X, Y: botV.Village.Position.Y,
            Objective: AttackObjective.Blockade, Wagons: 0, Enabled: false), t, 300);
        for (var i = 0; i < 600 && !botV.Besieged; i++) Step();

        var players = new Dictionary<Guid, RoomPlayer>
        {
            [botId] = new(botId, "Bot", TribeType.Romans, "#2563eb", BotPersonality.Aggressive, BotDifficulty.Hard) { Economy = botV, Ready = true },
            [foeId] = new(foeId, "Foe", TribeType.Germans, "#dc2626", BotPersonality.Aggressive, BotDifficulty.Hard) { Economy = foeV, Ready = true }
        };
        var rCtx = new StandaloneWorldReadContext(w, 1.0, BotDifficulty.Hard, players);
        var bb = new BotBlackboard(botId);
        var cmds = new RecordingCommands(w, () => t);
        var gate = new ArmyCommandGate();
        gate.BeginTurn(botId, rCtx, bb, cmds);

        var army = w.ReadArmies.Single(a => a.Id == armyId);
        Check(!gate.TrySafeRecallHome(army), "ArmyCommandGate blocks TrySafeRecallHome when home village is Besieged");
        Check(!gate.TryMergeIntoVillage(army, botV, "Recycle", 8.0), "ArmyCommandGate blocks TryMergeIntoVillage when village is Besieged");

        // Test commit lock & same-target stability & single-order-per-turn guard
        var foeArmy = w.ReadArmies.First(a => a.OwnerId == foeId);
        var task = new MilitaryTask(MilitaryTaskKind.AttackArmy, foeArmy.Id, foeArmy.Position, 0.80, ForceProfile.Empty, 1.0, false,
            FormationPurpose.FastRaid, AttackObjective.Raid, OasisMode.Capture, 2, "Engage");
        Check(gate.TryExecuteTask(army, task, BotDifficulty.Hard, 0.80, commitSeconds: 12.0), "ArmyCommandGate accepts valid initial army order");
        Check(gate.EvaluateReassignment(army, MilitaryTaskKind.AttackArmy, foeV.Village.Id, 0.99, isEmergency: true) == ReassignVerdict.BlockedByHandled,
            "ArmyCommandGate prevents issuing a second conflicting order to the same army in the same turn");

        // Next turn (0.5s later): army is actively attacking foeArmy within MinCommitUntil
        Step(2);
        gate.BeginTurn(botId, rCtx, bb, cmds);
        Check(gate.EvaluateReassignment(army, MilitaryTaskKind.AttackArmy, foeArmy.Id, 0.80, isEmergency: false) == ReassignVerdict.AlreadyOnTarget,
            "ArmyCommandGate returns AlreadyOnTarget for same-target no-op");
        Check(gate.EvaluateReassignment(army, MilitaryTaskKind.RaidVillage, foeV.Village.Id, 0.90, isEmergency: false) == ReassignVerdict.BlockedByCommitLock,
            "ArmyCommandGate blocks low-margin target switch inside MinCommitUntil window");
    }

    private static void CheckLiveMatchInvariants(Action<bool, string> Check)
    {
        // Watchdog Match A: 8-player FFA Hard bots with early Crown Keep unlock (420s simulated)
        RunMatchWatchdog(
            label: "8-Bot FFA w/ Crown Keep",
            room: GameRoom.CreateBotMatch(
                "WatchdogFFA",
                new RoomSettings(Capacity: 8, DurationMinutes: 30, ShieldMinutes: 0, ResourceSpeed: 4, BotCount: 8, BotDifficulty: BotDifficulty.Hard, CastleUnlockMinutes: 3),
                DateTimeOffset.UtcNow,
                speedMultiplier: 1),
            durationSeconds: 420.0,
            Check: Check);

        // Watchdog Match B: 4v4 Team War Hard bots (260s simulated; eliminates 3 teammates mid-match to verify survivor never freezes!)
        var teamHost = Guid.NewGuid();
        var teamRoom = new GameRoom(
            teamHost, "Human4v4", TribeType.Romans, "Watchdog4v4",
            new RoomSettings(Capacity: 8, DurationMinutes: 30, ShieldMinutes: 0, ResourceSpeed: 4, BotCount: 7, BotDifficulty: BotDifficulty.Hard, CastleUnlockMinutes: 15),
            DateTimeOffset.UtcNow);
        var teamLobbyPlayers = teamRoom.Players.Values.ToArray();
        for (var pIdx = 0; pIdx < teamLobbyPlayers.Length; pIdx++)
            teamRoom.ChangeTeam(teamHost, teamLobbyPlayers[pIdx].Id, pIdx < 4 ? 1 : 2);
        teamRoom.SetReady(teamHost, true);
        teamRoom.Start(teamHost, _ => true);

        RunMatchWatchdog(
            label: "4v4 Team War",
            room: teamRoom,
            durationSeconds: 260.0,
            Check: Check,
            midMatchEventAtSeconds: 140.0,
            midMatchAction: r =>
            {
                // Knock out 3 players from Team 1 to stress-test the 4th surviving bot!
                var team1 = r.Players.Values.Where(p => p.Team == 1).Take(3).ToList();
                var team2Winner = r.Players.Values.FirstOrDefault(p => p.Team == 2);
                if (team2Winner is null) return;
                foreach (var victim in team1)
                {
                    if (victim.Economy is { Ruined: false } v)
                        v.ChangeOwner(team2Winner.Id, null);
                }
            });
    }

    private static void RunMatchWatchdog(
        string label,
        GameRoom room,
        double durationSeconds,
        Action<bool, string> Check,
        double? midMatchEventAtSeconds = null,
        Action<GameRoom>? midMatchAction = null)
    {
        var idleSince = new Dictionary<Guid, (double Since, Position Pos)>();
        var stuckReturnSince = new Dictionary<Guid, double>();
        var lastTarget = new Dictionary<Guid, Guid>();
        var recentTargetSwitches = new Dictionary<Guid, Queue<double>>();

        var freezeViolations = new List<string>();
        var thrashViolations = new List<string>();
        var besiegedReturnViolations = new List<string>();
        var passiveCastleViolations = new List<string>();

        var midEventFired = false;
        var nextSampleAt = 2.0;
        var steps = (int)(durationSeconds / 0.25);

        for (var step = 0; step < steps && room.Status == RoomStatus.Running; step++)
        {
            room.Advance(0.25);
            var now = room.ElapsedSeconds;

            if (!midEventFired && midMatchEventAtSeconds is { } evAt && now >= evAt)
            {
                midEventFired = true;
                midMatchAction?.Invoke(room);
            }

            if (now < nextSampleAt) continue;
            nextSampleAt = now + 2.0;

            var ctx = room.WorldReadContext!;
            var liveArmies = ctx.Armies;
            var liveIds = new HashSet<Guid>(liveArmies.Count);
            var liveTargets = new HashSet<Guid>(liveArmies.Count + ctx.Villages.Count + ctx.Oases.Count + ctx.Convoys.Count + 1)
            {
                ctx.Castle.Id
            };
            foreach (var v in ctx.Villages.Values) if (!v.Ruined) liveTargets.Add(v.Village.Id);
            for (var o = 0; o < ctx.Oases.Count; o++) liveTargets.Add(ctx.Oases[o].Id);
            for (var c = 0; c < ctx.Convoys.Count; c++) liveTargets.Add(ctx.Convoys[c].Id);
            for (var a = 0; a < liveArmies.Count; a++) liveTargets.Add(liveArmies[a].Id);

            // Track alive bot owners (at least 1 non-ruined village)
            var aliveBots = new HashSet<Guid>();
            foreach (var v in ctx.Villages.Values)
            {
                if (!v.Ruined && room.Players.TryGetValue(v.Village.OwnerId, out var rp) && rp.IsBot)
                    aliveBots.Add(rp.Id);
            }

            for (var i = 0; i < liveArmies.Count; i++)
            {
                var army = liveArmies[i];
                liveIds.Add(army.Id);
                if (!aliveBots.Contains(army.OwnerId)) continue;

                var fighters = 0;
                var scouts = 0;
                for (var t = 0; t < army.Troops.Count; t++)
                {
                    var role = army.Troops[t].Unit.Definition.Role;
                    if (role is not (UnitRole.Wagon or UnitRole.Governor)) fighters += army.Troops[t].Count;
                    if (role == UnitRole.Scout) scouts += army.Troops[t].Count;
                }
                var isHealthyCombatArmy = fighters >= 18 && scouts < fighters;

                // 1. Anti-Freeze Invariant: no healthy unengaged Idle army stays motionless > 35s
                if (isHealthyCombatArmy && army.Order == "Idle" && !army.Routing && !ctx.IsArmyEngaged(army))
                {
                    if (!idleSince.TryGetValue(army.Id, out var rec) || LogisticsWorld.Distance(rec.Pos, army.Position) > 15.0)
                        idleSince[army.Id] = (now, army.Position);
                    else if (now - rec.Since > 35.0)
                    {
                        freezeViolations.Add($"t={now:0}s army={army.Id.ToString()[..6]} idle for {now - rec.Since:0}s (fighters={fighters})");
                        idleSince[army.Id] = (now, army.Position);
                    }
                }
                else
                {
                    idleSince.Remove(army.Id);
                }

                // 2. Anti-Besieged-Return-Freeze Invariant: no army stuck Returning/Merging into besieged/lost village > 5s
                var stuckReturn = army.Order == "Returning"
                    && (!ctx.Villages.TryGetValue(army.HomeVillageId, out var home) || home.Ruined || home.Besieged || home.Village.OwnerId != army.OwnerId);
                var stuckMerge = army.Order == "Merging" && army.MergeVillageId is { } mvId
                    && (!ctx.Villages.TryGetValue(mvId, out var mv) || mv.Ruined || mv.Besieged || mv.Village.OwnerId != army.OwnerId);
                if (fighters > 0 && !army.Routing && (stuckReturn || stuckMerge))
                {
                    if (!stuckReturnSince.TryGetValue(army.Id, out var since))
                        stuckReturnSince[army.Id] = now;
                    else if (now - since > 5.0)
                    {
                        besiegedReturnViolations.Add($"t={now:0}s army={army.Id.ToString()[..6]} stuck in {army.Order} for {now - since:0.0}s");
                        stuckReturnSince[army.Id] = now;
                    }
                }
                else
                {
                    stuckReturnSince.Remove(army.Id);
                }

                // 3. Anti-Thrash Invariant: no army switches away from a STILL-ALIVE target > 2 times inside any 10s window
                if (army.TargetId is { } curTarget && army.Order is not ("Idle" or "Battle" or "Returning" or "Guarding"))
                {
                    if (lastTarget.TryGetValue(army.Id, out var prevTarget) && prevTarget != curTarget && liveTargets.Contains(prevTarget))
                    {
                        if (!recentTargetSwitches.TryGetValue(army.Id, out var q))
                        {
                            q = new Queue<double>();
                            recentTargetSwitches[army.Id] = q;
                        }
                        q.Enqueue(now);
                        while (q.Count > 0 && now - q.Peek() > 10.0) q.Dequeue();
                        if (q.Count >= 3)
                        {
                            thrashViolations.Add($"t={now:0}s army={army.Id.ToString()[..6]} switched live targets {q.Count}x in 10s");
                            q.Clear();
                        }
                    }
                    lastTarget[army.Id] = curTarget;
                }
            }

            // 4. Anti-Passive-Castle-Loss Invariant: when any player holds Crown Keep >= 165s, >= 50% of enemy bots with forces actively engage!
            if (ctx.Castle.Active && ctx.Castle.Controller is { } holderId && ctx.Castle.Progress >= 165.0)
            {
                var capableEnemies = 0;
                var mobilizedEnemies = 0;
                foreach (var botId in aliveBots)
                {
                    if (ctx.AreAllied(botId, holderId)) continue;
                    var hasForce = liveArmies.Any(a => a.OwnerId == botId && !a.Routing && MilitaryHelpers.CountFighters(a) >= 16)
                        || ctx.Villages.Values.Any(v => !v.Ruined && v.Village.OwnerId == botId && v.RawGarrison.Values.Sum() >= 25);
                    if (!hasForce) continue;
                    capableEnemies++;

                    var mobilized = liveArmies.Any(a => a.OwnerId == botId && !a.Routing && (
                        a.Order == "Capturing"
                        || (a.TargetId is { } tid && ctx.Villages.TryGetValue(tid, out var tv) && ctx.AreAllied(holderId, tv.Village.OwnerId))
                        || (a.TargetId is { } aid && liveArmies.Any(e => e.Id == aid && ctx.AreAllied(holderId, e.OwnerId)))));
                    if (mobilized) mobilizedEnemies++;
                }
                if (capableEnemies >= 2 && mobilizedEnemies * 2 < capableEnemies)
                    passiveCastleViolations.Add($"t={now:0}s progress={ctx.Castle.Progress:0}s mobilized={mobilizedEnemies}/{capableEnemies}");
            }

            // Prune dead army trackers
            foreach (var deadId in idleSince.Keys.Where(id => !liveIds.Contains(id)).ToList()) idleSince.Remove(deadId);
            foreach (var deadId in stuckReturnSince.Keys.Where(id => !liveIds.Contains(id)).ToList()) stuckReturnSince.Remove(deadId);
            foreach (var deadId in lastTarget.Keys.Where(id => !liveIds.Contains(id)).ToList()) lastTarget.Remove(deadId);
            foreach (var deadId in recentTargetSwitches.Keys.Where(id => !liveIds.Contains(id)).ToList()) recentTargetSwitches.Remove(deadId);
        }

        Check(room.Status != RoomStatus.Faulted, $"Watchdog [{label}]: match completed cleanly without faulting");
        Check(freezeViolations.Count == 0,
            $"Watchdog [{label}] Anti-Freeze: ZERO healthy Idle armies motionless > 35s ({string.Join("; ", freezeViolations.Take(3))})");
        Check(besiegedReturnViolations.Count == 0,
            $"Watchdog [{label}] Anti-Besieged-Return-Freeze: ZERO armies stuck Returning/Merging > 5s ({string.Join("; ", besiegedReturnViolations.Take(3))})");
        Check(thrashViolations.Count == 0,
            $"Watchdog [{label}] Anti-Thrash: ZERO armies switching live targets >= 3x in 10s ({string.Join("; ", thrashViolations.Take(3))})");
        Check(passiveCastleViolations.Count == 0,
            $"Watchdog [{label}] Anti-Passive-Castle-Loss: >= 50% of capable enemies mobilize past 165s ({string.Join("; ", passiveCastleViolations.Take(3))})");
    }

    private sealed class RecordingCommands(LogisticsWorld world, Func<double> now) : IGameCommands
    {
        public List<GameCommand> Commands { get; } = [];
        public CommandResult Execute(Guid actorId, GameCommand command)
        {
            Commands.Add(command);
            try
            {
                if (command.Kind is CommandKind.Upgrade or CommandKind.Train or CommandKind.SetAutoQueue)
                {
                    world.EconomyTarget(actorId, command.TargetId).Apply(command, now());
                    return new(command.RequestId, true, "ok", "ok");
                }
                var entityId = world.ApplyWithResult(actorId, command, now(), 300);
                return new(command.RequestId, true, "ok", "ok", entityId);
            }
            catch (GameRuleException ex)
            {
                return new(command.RequestId, false, ex.Code, ex.Message);
            }
        }
    }
}
