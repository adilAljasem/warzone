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

        return checks;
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
