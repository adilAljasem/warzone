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

        {
            var actor = Guid.NewGuid();
            var rival = Guid.NewGuid();
            var target = Guid.NewGuid();
            RankSnapshot Rank(Guid id, long score) => new(id, score, 0, 1, 0, 0, 0, 0, false);
            RankSnapshot[] ranks = [Rank(actor, 900), Rank(rival, 1600), Rank(target, 1000)];
            Check(CoalitionBlackboard.FindEndgameThreat(ranks, 240) == rival
                && CoalitionBlackboard.FindEndgameThreat(ranks, 301) == null
                && CoalitionBlackboard.FindEndgameThreat([.. ranks, Rank(Guid.NewGuid(), 1550)], 90) == null,
                "Only a clear late lead calls for a coalition");
            var memory = new EnemyModelMemory();
            foreach (var id in new[] { target, rival })
            {
                memory.AddGrudge(id, 1, 1);
                var enemy = memory.GetEnemy(id)!;
                enemy.IsRival = true;
                enemy.LastArmySeenAt = 295;
                enemy.ObserveDeaths(90, 295, 1);
                Check(enemy.RecentDeaths == 0, "First sighting does not count historical losses");
            }
            var profile = BotPersonalityProfile.Resolve(actor, BotPersonality.Defensive);
            var attack = new MilitaryTask(MilitaryTaskKind.AttackArmy, Guid.NewGuid(), default, .8,
                ForceProfile.Empty, 1, false, FormationPurpose.FastRaid, AttackObjective.Raid,
                OasisMode.Capture, 2, "Engage", TargetOwnerId: target);
            var defense = attack with { Kind = MilitaryTaskKind.DefendHome, IsEmergency = true };
            List<MilitaryTask> Plan(double elapsed, double remaining, Guid? leader = null)
            {
                List<MilitaryTask> tasks = [attack, attack with { TargetOwnerId = rival }, defense];
                MilitaryTaskGenerator.ApplyForcePreservation(actor, elapsed, remaining, ranks, leader, memory, profile, tasks);
                return tasks;
            }
            var normal = Plan(300, 500)[0];
            var hidden = memory.GetEnemy(rival)!;
            hidden.LastArmySeenAt = 100;
            var cautious = Plan(300, 500);
            Check(cautious[0].Reserve(profile, 200) > normal.Reserve(profile, 200)
                && cautious[0].LossLimit < normal.LossLimit && cautious[2] == defense,
                "Quiet strong third player raises reserve without blocking defense");
            var rally = Plan(300, 200, rival);
            Check(rally[1].BasePriority > rally[0].BasePriority && rally[1].ReserveShare < rally[0].ReserveShare,
                "Rally favors stopping the leader over a side fight");
            hidden.ObserveDeaths(120, 300, 5);
            memory.GetEnemy(target)!.ObserveDeaths(120, 300, 5);
            var waiting = Plan(301, 500)[0];
            var opening = Plan(315, 486)[0];
            Check(waiting.LossLimit < normal.LossLimit && opening.BasePriority > normal.BasePriority,
                "Hold while rivals fight and exploit the opening once casualties subside");
            Check(Plan(315, 35)[0] is { ReserveShare: 0, ReserveFloor: 0, LossLimit: 1 },
                "Release extra reserves before time runs out");
        }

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
        CheckMarketShortages(Check, GiftTroops);
        CheckAllianceInvitations(Check);
        CheckCastleCommitment(Check, GiftTroops);

        // 13. Regression Checks for Verified AI Bugs & 3-Village Conquest Freeze Fix
        CheckAiBugFixRegressions(Check, GiftTroops);

        // 14. PERMANENT GATE: Live Match Invariant Watchdog (8-Player FFA w/ Crown Keep + 4v4 Team War)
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
        Check(gate.EvaluateReassignment(army, MilitaryTaskKind.RaidVillage, foeV.Village.Id, 1.50, isEmergency: false) == ReassignVerdict.BlockedByCommitLock,
            "A score spike alone cannot break a march");
        Check(gate.EvaluateReassignment(army, MilitaryTaskKind.DefendHome, foeV.Village.Id, 1, isEmergency: true) == ReassignVerdict.Allowed,
            "A new emergency can still interrupt a normal march");
        bb.ArmyAssignments[army.Id] = bb.ArmyAssignments[army.Id] with { Kind = MilitaryTaskKind.RaidVillage, IsEmergency = true };
        Check(gate.EvaluateReassignment(army, MilitaryTaskKind.DefendHome, foeV.Village.Id, 1.5, isEmergency: true) == ReassignVerdict.BlockedByCommitLock,
            "A raid promoted to an emergency retains that priority on the next turn");
        Check(!gate.TryKiteMove(army, botV.Village.Position, foeArmy.Position),
            "Tactical movement cannot undo a committed emergency order");
    }

    private static void CheckMarketShortages(Action<bool, string> Check, Action<VillageEconomy, string, int> GiftTroops)
    {
        foreach (var missing in Enum.GetValues<ResourceType>())
        {
            var id = Guid.NewGuid();
            var city = new VillageEconomy(id, TribeType.Romans, new(900, 900));
            var world = new LogisticsWorld([city], terrainSeed: 314);
            var cap = city.Capacity;
            city.AddResources(new(cap, cap, cap, cap));
            city.Pay(missing switch
            {
                ResourceType.Wood => new(cap, 0, 0, 0),
                ResourceType.Iron => new(0, cap, 0, 0),
                ResourceType.Stone => new(0, 0, cap, 0),
                _ => new(0, 0, 0, cap)
            });
            GiftTroops(city, "romans-wagon", 12);
            var commands = new RecordingCommands(world, () => 0);
            world.BotAct(id, commands, BotPersonality.Economic, BotDifficulty.Hard, resourceSpeed: 2);
            var trade = commands.Commands.FirstOrDefault(c => c.Kind is CommandKind.SwapMarket or CommandKind.PostMarketOffer);
            Check(commands.AcceptedSwaps == 1 && trade is { Kind: CommandKind.SwapMarket } && trade.AskResource == missing
                && trade.AskAmount > 0 && trade.AskAmount * 2 <= cap / 2 && trade.OfferResource != missing,
                $"Shortage of {missing} triggers an immediate, reserve-safe swap even with free wagons");
        }
    }

    private static void CheckAllianceInvitations(Action<bool, string> Check)
    {
        var room = new GameRoom(Guid.NewGuid(), "Host", TribeType.Romans, "Diplomacy",
            new RoomSettings(BotDifficulty: BotDifficulty.Hard), DateTimeOffset.UtcNow);
        room.SetReady(room.HostId, true);
        room.Start(room.HostId, _ => true);
        var bots = room.Players.Values.Where(p => p.IsBot).ToArray();
        foreach (var bot in bots)
            Check(room.Execute(room.HostId, new(Guid.NewGuid(), CommandKind.ProposeAlliance, bot.Id)).Accepted,
                "Host can invite all bots before any reply");

        var ctx = room.WorldReadContext!;
        var cache = room.BotOrchestrator.IntelCache;
        cache.EnsureFresh(ctx);
        var brain = new DiplomacyBrain();
        foreach (var bot in bots)
        {
            bot.PendingResponseAt[room.PendingRequestsFor(bot.Id).Single().Id] = 0;
            var bb = room.BotOrchestrator.GetOrCreateBlackboard(bot.Id);
            var turn = new BotTurnContext(ctx, room, bot, BotDifficulty.Hard, 0, cache, bb);
            var profile = BotPersonalityProfile.Resolve(bot.Id, BotPersonality.Economic) with { DiplomacyTrust = 0.95 };
            brain.Act(in turn, cache, bb, profile, DifficultyProfile.Hard, new BotCommandDispatcher(room));
        }
        Check(room.AllianceCount(room.HostId) == 2 && bots.All(b => room.PendingRequestsFor(b.Id).Length == 0),
            "Even high-trust bots recheck the sender's active alliances when replying to simultaneous invitations");
    }

    private static void CheckCastleCommitment(Action<bool, string> Check, Action<VillageEconomy, string, int> GiftTroops)
    {
        var id = Guid.NewGuid();
        var home = new VillageEconomy(id, TribeType.Romans, new(LogisticsWorld.MapCenter - 170, LogisticsWorld.MapCenter));
        var enemy = new VillageEconomy(Guid.NewGuid(), TribeType.Germans, new(900, 900));
        var world = new LogisticsWorld([home, enemy], terrainSeed: 317);
        var now = 3586.0;
        world.Advance(0.25, now, 300, 3600);
        GiftTroops(home, "romans-swordsman", 40);
        var armyId = world.ApplyWithResult(id, new(Guid.NewGuid(), CommandKind.DispatchArmy, home.Village.Id,
            Formation: new Dictionary<string, int> { ["romans-swordsman"] = 40 }, Wagons: 0,
            X: home.Village.Position.X, Y: home.Village.Position.Y), now, 300);
        var army = world.ReadArmies.Single(a => a.Id == armyId);
        var ctx = new StandaloneWorldReadContext(world, 1, BotDifficulty.Hard, new Dictionary<Guid, RoomPlayer>());
        var bb = new BotBlackboard(id);
        var gate = new ArmyCommandGate();
        var commands = new RecordingCommands(world, () => now);
        var capture = new MilitaryTask(MilitaryTaskKind.CastleContest, ctx.Castle.Id, ctx.Castle.Position, 1,
            ForceProfile.Empty, 1, false, FormationPurpose.CastleAssault, AttackObjective.Raid, OasisMode.Capture, 4, "Castle");
        var diversion = capture with { Kind = MilitaryTaskKind.RaidVillage, TargetId = enemy.Village.Id,
            Position = enemy.Village.Position, IsEmergency = true };
        Check(!capture.CanArriveInTime(army.Position, army.Speed, 1)
            && capture.CanArriveInTime(army.Position, army.Speed, ctx.RemainingSeconds),
            "The army must reach the capture radius before time expires");
        Check(UtilityCurves.ApplyHysteresis(1.5, true, 0.2) > UtilityCurves.ApplyHysteresis(1.6, false),
            "Emergency priorities above one retain the current mission bonus");
        gate.BeginTurn(id, ctx, bb, commands);
        Check(gate.TryExecuteTask(army, capture, BotDifficulty.Hard, 0.60, 1), "Start a reachable castle capture");
        for (var i = 0; i < 10; i++)
        {
            now += 0.5;
            world.Advance(0.5, now, 300, 3600);
            gate.BeginTurn(id, ctx, bb, commands);
            Check(!gate.CanDraftIntoWave(army, diversion) && !gate.TryExecuteTask(army, diversion, BotDifficulty.Hard, 1.3, 10),
                $"A competing wave or single order cannot interrupt the final castle approach at {now}");
        }
        Check(commands.Commands.Count == 1 && army.Order == "Capturing" && army.TargetId == ctx.Castle.Id,
            "One actual capture command across ten hard turns");
        world.ReadCastle.Controller = id;
        Check(gate.CanDraftIntoWave(army, diversion), "A surplus marcher can respond once its side secures the castle");
    }

    private static void CheckAiBugFixRegressions(Action<bool, string> Check, Action<VillageEconomy, string, int> GiftTroops)
    {
        // Regression 1: Non-transitive alliances (A-B, B-C, A hostile to C) must NEVER make C target itself or assign enemy CrownKeep roles
        {
            var aId = Guid.NewGuid();
            var bId = Guid.NewGuid();
            var cId = Guid.NewGuid();
            var aV = new VillageEconomy(aId, TribeType.Romans, new(900, 900));
            var bV = new VillageEconomy(bId, TribeType.Greeks, new(1500, 900));
            var cV = new VillageEconomy(cId, TribeType.Germans, new(2100, 900));
            var w = new LogisticsWorld([aV, bV, cV], terrainSeed: 311, castleUnlockSeconds: 10);
            w.SetAlliances([new(aId, bId, 0), new(bId, cId, 0)]);
            cV.AddResources(new(10000, 10000, 10000, 20000));
            GiftTroops(cV, "germans-swordsman", 80);

            // Advance once past castleUnlockSeconds so Crown Keep activates before dispatching
            double t = 20;
            w.AdvanceEconomies(0.25, t, 1);
            w.Advance(0.25, t, 0, 3600);

            // C captures Crown Keep directly
            w.Apply(cId, new(Guid.NewGuid(), CommandKind.DispatchArmy, cV.Village.Id,
                Formation: new Dictionary<string, int> { ["germans-swordsman"] = 70 },
                DestinationId: w.ReadCastle.Id, X: w.ReadCastle.Position.X, Y: w.ReadCastle.Position.Y,
                Wagons: 0, Enabled: false), t, 0);
            for (var i = 0; i < 400 && w.ReadCastle.Controller != cId; i++)
            {
                t += 0.25;
                w.AdvanceEconomies(0.25, t, 1);
                w.Advance(0.25, t, 0, 3600);
            }
            Check(w.ReadCastle.Controller == cId, "Setup: C holds active Crown Keep");

            var players = new Dictionary<Guid, RoomPlayer>
            {
                [aId] = new(aId, "A", TribeType.Romans, "#2563eb", BotPersonality.Aggressive, BotDifficulty.Hard) { Economy = aV, Ready = true },
                [bId] = new(bId, "B", TribeType.Greeks, "#16a34a", BotPersonality.Defensive, BotDifficulty.Hard) { Economy = bV, Ready = true },
                [cId] = new(cId, "C", TribeType.Germans, "#dc2626", BotPersonality.Aggressive, BotDifficulty.Hard) { Economy = cV, Ready = true }
            };
            var ctx = new StandaloneWorldReadContext(w, 1.0, BotDifficulty.Hard, players);
            var cache = new WorldIntelCache();
            cache.EnsureFresh(ctx);

            Check(cache.Coalition.GetFocusTarget(cId) != cId, "CoalitionBlackboard: C never targets itself under non-transitive alliances");
            Check(cache.Coalition.GetFocusTarget(bId) != cId, "CoalitionBlackboard: B never targets its direct ally C");
            Check(cache.Coalition.GetFocusTarget(aId) == cId, "CoalitionBlackboard: A focuses hostile Crown Keep holder C");
            Check(cache.Coalition.GetCrownRole(aId) == CrownKeepRole.None, "CoalitionBlackboard: non-allied A never gets CrownKeep role from C");
            Check(cache.Coalition.GetCrownRole(bId) == CrownKeepRole.Disruptor && cache.Coalition.GetCrownRole(cId) == CrownKeepRole.Anchor,
                "CoalitionBlackboard: direct allies B & C receive proper Disruptor/Anchor roles");
        }

        // Regression 2: ArmyCommandGate recalls orphaned army & marks village dispatched when step 2 (AttackArmy) fails
        {
            var botId = Guid.NewGuid();
            var foeId = Guid.NewGuid();
            var botV = new VillageEconomy(botId, TribeType.Romans, new(900, 900));
            var foeV = new VillageEconomy(foeId, TribeType.Germans, new(1600, 900));
            var w = new LogisticsWorld([botV, foeV], terrainSeed: 312);
            botV.AddResources(new(10000, 10000, 10000, 20000));
            GiftTroops(botV, "romans-swordsman", 60);
            double t = 400;
            w.AdvanceEconomies(0.25, t, 1);
            w.Advance(0.25, t, 300, 3600);

            var players = new Dictionary<Guid, RoomPlayer>
            {
                [botId] = new(botId, "Bot", TribeType.Romans, "#2563eb", BotPersonality.Aggressive, BotDifficulty.Hard) { Economy = botV, Ready = true },
                [foeId] = new(foeId, "Foe", TribeType.Germans, "#dc2626", BotPersonality.Aggressive, BotDifficulty.Hard) { Economy = foeV, Ready = true }
            };
            var ctx = new StandaloneWorldReadContext(w, 1.0, BotDifficulty.Hard, players);
            var bb = new BotBlackboard(botId);
            var cmds = new RecordingCommands(w, () => t);
            var gate = new ArmyCommandGate();
            gate.BeginTurn(botId, ctx, bb, cmds);

            var bogusTask = new MilitaryTask(MilitaryTaskKind.AttackArmy, Guid.NewGuid(), new(1200, 900), 0.90, ForceProfile.Empty, 1.0, false,
                FormationPurpose.FastRaid, AttackObjective.Raid, OasisMode.Capture, 1, "Engage");
            var plan = FormationPlanner.PlanFormation(botV, new(1200, 900), FormationPurpose.OasisCapture, 30, 15, 5, BotDifficulty.Hard)!;
            var res = gate.TryDispatchVillageTask(botV, bogusTask, plan, BotDifficulty.Hard, 0.90, 10.0);
            Check(!res.Accepted, "Dispatch fails cleanly when step 2 target army does not exist");
            Check(gate.IsVillageDispatched(botV.Village.Id), "Village is still marked dispatched to prevent double dispatch");
            Check(w.ReadArmies.Count == 0 || w.ReadArmies.All(a => a.Order == "Returning"),
                "Orphaned spawned army is immediately recalled back home");
        }

        // Regression 3: 3-Village Conquest Freeze Fix (4 villages + 15 stationary oasis/village guards must reclaim slots & dispatch!)
        {
            var botId = Guid.NewGuid();
            var foeId = Guid.NewGuid();
            var v1 = new VillageEconomy(botId, TribeType.Romans, new(900, 900));
            var v2 = new VillageEconomy(Guid.NewGuid(), TribeType.Greeks, new(1250, 900));
            var v3 = new VillageEconomy(Guid.NewGuid(), TribeType.Germans, new(900, 1250));
            var v4 = new VillageEconomy(Guid.NewGuid(), TribeType.Persians, new(1250, 1250));
            var foeV = new VillageEconomy(foeId, TribeType.Germans, new(1850, 1100));
            var w = new LogisticsWorld([v1, v2, v3, v4, foeV], terrainSeed: 313);
            // Bot conquers 3 enemy villages (now owns 4 villages!)
            v2.ChangeOwner(botId, null);
            v3.ChangeOwner(botId, null);
            v4.ChangeOwner(botId, null);
            double t = 400;
            w.AdvanceEconomies(0.25, t, 1);
            w.Advance(0.25, t, 300, 3600);

            foreach (var v in new[] { v1, v2, v3, v4 })
            {
                v.AddResources(new(15000, 15000, 15000, 30000));
                GiftTroops(v, "romans-swordsman", 200);
                GiftTroops(v, "romans-lightcavalry", 40);
                GiftTroops(v, "romans-wagon", 6);
            }
            // Give bot 14 stationary 6-fighter oasis guards + 1 village guard (= 15 total armies = maxTotalArmies freeze condition!)
            var oasesToGuard = w.ReadOases.Take(14).ToArray();
            for (var i = 0; i < oasesToGuard.Length; i++)
            {
                var oasis = oasesToGuard[i];
                oasis.OwnerId = botId;
                oasis.VillageId = v1.Village.Id;
                var gid = w.ApplyWithResult(botId, new(Guid.NewGuid(), CommandKind.DispatchArmy, v1.Village.Id,
                    Formation: new Dictionary<string, int> { ["romans-swordsman"] = 6 },
                    X: oasis.Position.X, Y: oasis.Position.Y, DestinationId: oasis.Id, Wagons: 0, Enabled: false), t, 300)!.Value;
                var guardArmy = w.ReadArmies.Single(a => a.Id == gid);
                guardArmy.Relocate(oasis.Position);
                guardArmy.Order = "Guarding";
                guardArmy.DefendingSiteId = oasis.Id;
                guardArmy.SupportedOwnerId = botId;
                guardArmy.TargetId = oasis.Id;
            }
            var vGuardId = w.ApplyWithResult(botId, new(Guid.NewGuid(), CommandKind.DispatchArmy, v1.Village.Id,
                Formation: new Dictionary<string, int> { ["romans-swordsman"] = 16 },
                X: v2.Village.Position.X, Y: v2.Village.Position.Y, DestinationId: v2.Village.Id, Reinforcement: true, Wagons: 0, Enabled: false), t, 300)!.Value;
            var vGuard = w.ReadArmies.Single(a => a.Id == vGuardId);
            vGuard.Relocate(v2.Village.Position);
            vGuard.Order = "Guarding";
            vGuard.DefendingSiteId = v2.Village.Id;
            vGuard.SupportedOwnerId = botId;
            Check(w.ReadArmies.Count(a => a.OwnerId == botId) == 15, "Setup: 4-village bot saturated at 15 stationary guards");

            var players = new Dictionary<Guid, RoomPlayer>
            {
                [botId] = new(botId, "EmpireBot", TribeType.Romans, "#2563eb", BotPersonality.Aggressive, BotDifficulty.Hard) { Economy = v1, Ready = true },
                [foeId] = new(foeId, "TargetFoe", TribeType.Germans, "#dc2626", BotPersonality.Economic, BotDifficulty.Normal) { Economy = foeV, Ready = true }
            };
            var ctx = new StandaloneWorldReadContext(w, 1.0, BotDifficulty.Hard, players);
            var cache = new WorldIntelCache();
            var bb = new BotBlackboard(botId);
            var cmds = new RecordingCommands(w, () => t);
            var agent = new UtilityV2BotAgent();

            for (var step = 0; step < 60; step++)
            {
                t += 0.5;
                w.AdvanceEconomies(0.5, t, 1);
                w.Advance(0.5, t, 300, 3600);
                cache.Invalidate();
                cache.EnsureFresh(ctx);
                var turn = new BotTurnContext(ctx, cmds, players[botId], BotDifficulty.Hard, t, cache, bb);
                agent.Act(in turn);
            }

            var remainingStationaryGuards = w.ReadArmies.Count(a => a.OwnerId == botId && a.Order == "Guarding");
            var activeFieldOrAttacking = w.ReadArmies.Any(a => a.OwnerId == botId && a.Order is "Approaching" or "Sieging" or "Attacking" or "Occupying" or "Marching");
            Check(remainingStationaryGuards <= 4,
                $"3-Village Anti-Freeze: excess stationary guards reclaimed cleanly (remaining={remainingStationaryGuards})");
            Check(activeFieldOrAttacking || cmds.Commands.Any(c => c.Kind == CommandKind.DispatchArmy),
                "3-Village Anti-Freeze: multi-village empire regains army slots and dispatches active offensive forces");
        }

        // Regression 4: EconomyBrain Catapult unit tier upgrade utility is reachable (no dead code) while AutoQueue stays 0
        {
            var persian = TribeStrategyProfile.For(TribeType.Persians);
            var hard = DifficultyProfile.For(BotDifficulty.Hard);
            var conq = BotPersonalityProfile.Resolve(Guid.NewGuid(), BotPersonality.Aggressive);
            var heavySiegeHint = new CounterCompositionHint(0.25, 6.0, false, NeedHeavySiege: true, false, 3);
            Check(EconomyBrain.CombatRoleUtility(UnitRole.Catapult, in conq, in hard, in persian, in heavySiegeHint) == 0.0,
                "Auto-queue CombatRoleUtility keeps Catapult at 0.0 so catapults are never endlessly auto-queued");
            var catTierScore = EconomyBrain.UnitTierUpgradeUtility(UnitRole.Catapult, in conq, in hard, in persian, in heavySiegeHint);
            Check(catTierScore >= 0.90, $"UnitTierUpgradeUtility scores Catapult with tribe + NeedHeavySiege bonuses ({catTierScore:0.00})");
        }

        // Regression 5: CombatEstimator.EstimateBattleTimeline divides defender armor by SmithyModifier (no double counting)
        {
            var swordsLv10 = CombatEstimator.FromUnitCounts(new Dictionary<string, int> { ["romans-swordsman"] = 60 }, smithyLevel: 10);
            var swordsLv1 = CombatEstimator.FromUnitCounts(new Dictionary<string, int> { ["romans-swordsman"] = 60 }, smithyLevel: 1);
            var tl10 = CombatEstimator.EstimateBattleTimeline(in swordsLv10, in swordsLv10, allyIsAttacker: true, 1, 5.0, 10.0);
            var tl1 = CombatEstimator.EstimateBattleTimeline(in swordsLv1, in swordsLv1, allyIsAttacker: true, 1, 5.0, 10.0);
            // Higher Smithy deals MORE damage (faster battle, shorter remaining seconds), NOT longer due to double-counted armor!
            Check(tl10.RemainingSeconds < tl1.RemainingSeconds,
                $"EstimateBattleTimeline: Smithy 10 vs 10 finishes faster than Smithy 1 vs 1 ({tl10.RemainingSeconds:0.0}s < {tl1.RemainingSeconds:0.0}s)");
        }

        // Regression 6: ArmyMicroController does not kite Camped armies & updates NextMicroAt for Mongol bot with 0 armies
        {
            var mongolId = Guid.NewGuid();
            var foeId = Guid.NewGuid();
            var mV = new VillageEconomy(mongolId, TribeType.Mongols, new(900, 900));
            var fV = new VillageEconomy(foeId, TribeType.Greeks, new(1500, 900));
            var w = new LogisticsWorld([mV, fV], terrainSeed: 314);
            double t = 400;
            w.AdvanceEconomies(0.25, t, 1);
            w.Advance(0.25, t, 300, 3600);

            var players = new Dictionary<Guid, RoomPlayer>
            {
                [mongolId] = new(mongolId, "Mongol", TribeType.Mongols, "#2563eb", BotPersonality.Aggressive, BotDifficulty.Hard) { Economy = mV, Ready = true },
                [foeId] = new(foeId, "Greek", TribeType.Greeks, "#dc2626", BotPersonality.Defensive, BotDifficulty.Hard) { Economy = fV, Ready = true }
            };
            var ctx = new StandaloneWorldReadContext(w, 1.0, BotDifficulty.Hard, players);
            var cache = new WorldIntelCache();
            cache.EnsureFresh(ctx);
            var bb = new BotBlackboard(mongolId);
            var cmds = new RecordingCommands(w, () => t);
            var gate = new ArmyCommandGate();
            var micro = new ArmyMicroController();
            var diffP = DifficultyProfile.For(BotDifficulty.Hard);
            var tribeP = TribeStrategyProfile.For(TribeType.Mongols);
            var turn = new BotTurnContext(ctx, cmds, players[mongolId], BotDifficulty.Hard, t, cache, bb);
            gate.BeginTurn(mongolId, ctx, bb, cmds);
            micro.Act(in turn, cache, bb, StrategicPlan.Default, in diffP, in tribeP, gate);
            Check(bb.NextMicroAt > t, "ArmyMicroController advances NextMicroAt even when Mongol bot has 0 field armies");

            // Camped cavalry army must NOT be kited away by HandleFastWingKiting
            mV.AddResources(new(10000, 10000, 10000, 20000));
            fV.AddResources(new(10000, 10000, 10000, 20000));
            GiftTroops(mV, "mongols-lightcavalry", 20);
            GiftTroops(fV, "greeks-spearman", 60);
            var campId = w.ApplyWithResult(mongolId, new(Guid.NewGuid(), CommandKind.DispatchArmy, mV.Village.Id,
                Formation: new Dictionary<string, int> { ["mongols-lightcavalry"] = 20 }, X: 1100, Y: 900, Camp: true, Wagons: 0, Enabled: false), t, 300)!.Value;
            var campArmy = w.ReadArmies.Single(a => a.Id == campId);
            campArmy.Relocate(new(1100, 900));
            campArmy.Order = "Camped";
            campArmy.CampRadius = LogisticsWorld.CampRadius;
            var foeSpearsId = w.ApplyWithResult(foeId, new(Guid.NewGuid(), CommandKind.DispatchArmy, fV.Village.Id,
                Formation: new Dictionary<string, int> { ["greeks-spearman"] = 60 }, X: 1220, Y: 900, Wagons: 0, Enabled: false), t, 300)!.Value;
            w.ReadArmies.Single(a => a.Id == foeSpearsId).Relocate(new(1220, 900));

            t += 2.0;
            w.AdvanceEconomies(0.25, t, 1);
            w.Advance(0.25, t, 300, 3600);
            cache.Invalidate();
            cache.EnsureFresh(ctx);
            gate.BeginTurn(mongolId, ctx, bb, cmds);
            turn = new BotTurnContext(ctx, cmds, players[mongolId], BotDifficulty.Hard, t, cache, bb);
            micro.Act(in turn, cache, bb, StrategicPlan.Default, in diffP, in tribeP, gate);
            Check(campArmy.Order == "Camped", "HandleFastWingKiting never breaks a Camped army out of its ambush camp");
        }

        // Regression 7: EnemyModelMemory approaching grudge is dt-scaled and does not block ObservedMountedRatio updates
        {
            var botId = Guid.NewGuid();
            var foeId = Guid.NewGuid();
            var botV = new VillageEconomy(botId, TribeType.Romans, new(900, 900));
            var foeV = new VillageEconomy(foeId, TribeType.Mongols, new(2400, 900));
            var w = new LogisticsWorld([botV, foeV], terrainSeed: 315);
            foeV.AddResources(new(10000, 10000, 10000, 20000));
            GiftTroops(foeV, "mongols-lightcavalry", 30);
            double t = 400;
            w.AdvanceEconomies(0.25, t, 1);
            w.Advance(0.25, t, 300, 3600);
            w.Apply(foeId, new(Guid.NewGuid(), CommandKind.DispatchArmy, foeV.Village.Id,
                Formation: new Dictionary<string, int> { ["mongols-lightcavalry"] = 30 },
                DestinationId: botV.Village.Id, X: botV.Village.Position.X, Y: botV.Village.Position.Y, Wagons: 0, Enabled: false), t, 300);

            var players = new Dictionary<Guid, RoomPlayer>
            {
                [botId] = new(botId, "Bot", TribeType.Romans, "#2563eb", BotPersonality.Defensive, BotDifficulty.Hard) { Economy = botV, Ready = true },
                [foeId] = new(foeId, "Foe", TribeType.Mongols, "#dc2626", BotPersonality.Aggressive, BotDifficulty.Hard) { Economy = foeV, Ready = true }
            };
            var ctx = new StandaloneWorldReadContext(w, 1.0, BotDifficulty.Hard, players);
            var cache = new WorldIntelCache();
            var pers = BotPersonalityProfile.Resolve(botId, BotPersonality.Defensive);

            var fastMem = new EnemyModelMemory();
            var slowMem = new EnemyModelMemory();
            cache.EnsureFresh(ctx);
            fastMem.Update(botId, ctx, cache, in pers);
            slowMem.Update(botId, ctx, cache, in pers);

            // Advance 8 seconds: fastMem ticks every 0.5s (16x), slowMem ticks every 4.0s (2x)
            for (var i = 1; i <= 16; i++)
            {
                t += 0.5;
                w.AdvanceEconomies(0.5, t, 1);
                w.Advance(0.5, t, 300, 3600);
                cache.Invalidate();
                cache.EnsureFresh(ctx);
                fastMem.Update(botId, ctx, cache, in pers);
                if (i % 8 == 0) slowMem.Update(botId, ctx, cache, in pers);
            }
            var fastGrudge = fastMem.GetGrudge(foeId);
            var slowGrudge = slowMem.GetGrudge(foeId);
            Check(Math.Abs(fastGrudge - slowGrudge) < 2.5,
                $"EnemyModelMemory approaching grudge is dt-scaled across tick rates (fast={fastGrudge:0.0}, slow={slowGrudge:0.0})");
            Check(fastMem.GetEnemy(foeId)!.CombatSamples >= 2,
                $"Approaching grudge no longer blocks ObservedMountedRatio sampling (samples={fastMem.GetEnemy(foeId)!.CombatSamples})");
        }

        // Regression 8: TryEmergencyWheatSwap respects VillageNextMarketSwapAt cooldown
        {
            var botId = Guid.NewGuid();
            var foeId = Guid.NewGuid();
            var v = new VillageEconomy(botId, TribeType.Romans, new(900, 900));
            var foeV = new VillageEconomy(foeId, TribeType.Germans, new(2000, 900));
            var w = new LogisticsWorld([v, foeV], terrainSeed: 316);
            v.AddResources(new(5000, 5000, 5000, 0));
            v.DrainWheat(v.Resources.Wheat); // empty wheat to force Crisis
            GiftTroops(v, "romans-heavycavalry", 120); // heavy wheat deficit
            double t = 400;
            w.AdvanceEconomies(0.25, t, 1);
            w.Advance(0.25, t, 300, 3600);

            var players = new Dictionary<Guid, RoomPlayer>
            {
                [botId] = new(botId, "Bot", TribeType.Romans, "#2563eb", BotPersonality.Economic, BotDifficulty.Hard) { Economy = v, Ready = true },
                [foeId] = new(foeId, "Foe", TribeType.Germans, "#dc2626", BotPersonality.Aggressive, BotDifficulty.Hard) { Economy = foeV, Ready = true }
            };
            var ctx = new StandaloneWorldReadContext(w, 1.0, BotDifficulty.Hard, players);
            var cache = new WorldIntelCache();
            cache.EnsureFresh(ctx);
            var bb = new BotBlackboard(botId);
            var cmds = new RecordingCommands(w, () => t);
            var econ = new EconomyBrain();
            var diffP = DifficultyProfile.For(BotDifficulty.Hard);
            var persP = BotPersonalityProfile.Resolve(botId, BotPersonality.Economic);
            var hint = new CounterCompositionHint(0.25, 2.0, false, false, false, 0);

            var turn1 = new BotTurnContext(ctx, cmds, players[botId], BotDifficulty.Hard, t, cache, bb);
            econ.Act(in turn1, cache, bb, StrategicPlan.Default, in diffP, in persP, in hint, new BotCommandDispatcher(cmds));
            var swapsAfter1 = cmds.Commands.Count(c => c.Kind == CommandKind.SwapMarket);

            // Drain wheat again 0.5s later — cooldown MUST block immediate repeat 2:1 swap!
            v.DrainWheat(v.Resources.Wheat);
            t += 0.5;
            w.AdvanceEconomies(0.5, t, 1);
            w.Advance(0.5, t, 300, 3600);
            var turn2 = new BotTurnContext(ctx, cmds, players[botId], BotDifficulty.Hard, t, cache, bb);
            econ.Act(in turn2, cache, bb, StrategicPlan.Default, in diffP, in persP, in hint, new BotCommandDispatcher(cmds));
            var swapsAfter2 = cmds.Commands.Count(c => c.Kind == CommandKind.SwapMarket);

            Check(swapsAfter1 == 1 && swapsAfter2 == 1,
                $"TryEmergencyWheatSwap respects 8s cooldown (after1={swapsAfter1}, after2={swapsAfter2})");
        }

        // Improvement 1: StrategicDirector differentiates the 6 BotArchetypes (Raider/Conqueror/Boomer/Merchant/Fortress/Opportunist)
        {
            var botId = Guid.NewGuid();
            var foeId = Guid.NewGuid();
            var botV = new VillageEconomy(botId, TribeType.Romans, new(900, 900));
            var foeV = new VillageEconomy(foeId, TribeType.Germans, new(2000, 900));
            var w = new LogisticsWorld([botV, foeV], terrainSeed: 317, castleUnlockSeconds: 2400);
            double t = 180; // post-shield (shield = 0), early game
            w.AdvanceEconomies(0.25, t, 1);
            w.Advance(0.25, t, 0, 3600);

            var players = new Dictionary<Guid, RoomPlayer>
            {
                [botId] = new(botId, "Bot", TribeType.Romans, "#2563eb", BotPersonality.Aggressive, BotDifficulty.Hard) { Economy = botV, Ready = true },
                [foeId] = new(foeId, "Foe", TribeType.Germans, "#dc2626", BotPersonality.Defensive, BotDifficulty.Hard) { Economy = foeV, Ready = true }
            };
            var ctx = new StandaloneWorldReadContext(w, 1.0, BotDifficulty.Hard, players);
            var cache = new WorldIntelCache();
            cache.EnsureFresh(ctx);
            var director = new StrategicDirector();
            var cmds = new RecordingCommands(w, () => t);

            var raiderProfile = new BotPersonalityProfile(BotPersonality.Aggressive, BotArchetype.Raider, -0.06, 0.12, 0.04, 0.06, 0.20, -0.08, 1, 0.42, 0.60, 1.35);
            var fortressProfile = new BotPersonalityProfile(BotPersonality.Defensive, BotArchetype.Fortress, 0.06, 0.02, 0.04, -0.06, -0.08, 0.22, 2, 0.65, 0.15, 1.15);
            var boomerProfile = new BotPersonalityProfile(BotPersonality.Economic, BotArchetype.Boomer, 0.16, -0.04, 0.14, 0.02, -0.04, 0.04, 2, 0.68, 0.25, 0.90);

            var bbR = new BotBlackboard(botId);
            var bbF = new BotBlackboard(botId);
            var bbB = new BotBlackboard(botId);
            var turnR = new BotTurnContext(ctx, cmds, players[botId], BotDifficulty.Hard, t, cache, bbR);
            var turnF = new BotTurnContext(ctx, cmds, players[botId], BotDifficulty.Hard, t, cache, bbF);
            var turnB = new BotTurnContext(ctx, cmds, players[botId], BotDifficulty.Hard, t, cache, bbB);

            var planRaider = director.Evaluate(in turnR, cache, bbR, in raiderProfile);
            var planFortress = director.Evaluate(in turnF, cache, bbF, in fortressProfile);
            var planBoomer = director.Evaluate(in turnB, cache, bbB, in boomerProfile);

            Check(planRaider.Stance == StrategicStance.Harass && planBoomer.Stance == StrategicStance.Boom,
                $"Archetype StrategicDirector: Raider enters Harass early ({planRaider.Stance}) while Boomer booms ({planBoomer.Stance})");
            Check(planBoomer.EconomyWeight > planRaider.EconomyWeight && planRaider.MilitaryWeight > planFortress.MilitaryWeight,
                $"Archetype StrategicDirector: weights reflect Raider vs Boomer vs Fortress profiles");
        }

        // Improvement 2: DiplomacyBrain prevents suicidal endgame betrayal against vastly stronger ally
        {
            var weakId = Guid.NewGuid();
            var titanId = Guid.NewGuid();
            var weakV = new VillageEconomy(weakId, TribeType.Romans, new(900, 900));
            var titanV = new VillageEconomy(titanId, TribeType.Persians, new(1500, 900));
            var w = new LogisticsWorld([weakV, titanV], terrainSeed: 318, castleUnlockSeconds: 3600);
            w.SetAlliances([new(weakId, titanId, 0)]);
            weakV.AddResources(new(5000, 5000, 5000, 10000));
            titanV.AddResources(new(20000, 20000, 20000, 30000));
            GiftTroops(weakV, "romans-swordsman", 20);
            GiftTroops(titanV, "persians-heavycavalry", 300); // Titan is >15x stronger and far ahead in score
            double t = 1700; // within 180s of 1800s default match end
            w.AdvanceEconomies(0.25, t, 1);
            w.Advance(0.25, t, 0, 1800);

            var players = new Dictionary<Guid, RoomPlayer>
            {
                [weakId] = new(weakId, "WeakOpp", TribeType.Romans, "#2563eb", BotPersonality.Defensive, BotDifficulty.Hard) { Economy = weakV, Ready = true },
                [titanId] = new(titanId, "TitanAlly", TribeType.Persians, "#dc2626", BotPersonality.Aggressive, BotDifficulty.Hard) { Economy = titanV, Ready = true }
            };
            var ctx = new StandaloneWorldReadContext(w, 1.0, BotDifficulty.Hard, players);
            var cache = new WorldIntelCache();
            cache.EnsureFresh(ctx);
            var bb = new BotBlackboard(weakId);
            var cmds = new RecordingCommands(w, () => t);
            var dip = new DiplomacyBrain();
            var oppProfile = new BotPersonalityProfile(BotPersonality.Defensive, BotArchetype.Opportunist, 0.04, 0.06, 0.08, 0.10, 0.12, 0.08, 2, 0.52, 0.72, 1.10);
            var hardDiff = DifficultyProfile.For(BotDifficulty.Hard);
            var turn = new BotTurnContext(ctx, cmds, players[weakId], BotDifficulty.Hard, t, cache, bb);
            dip.Act(in turn, cache, bb, in oppProfile, in hardDiff, new BotCommandDispatcher(cmds));
            Check(bb.BetrayalsCount == 0 && !cmds.Commands.Any(c => c.Kind == CommandKind.BreakAlliance),
                "DiplomacyBrain refuses suicidal score betrayal against vastly stronger ally");
        }

        // Improvement 3: Zero-alloc CombatEstimator.SynthesizeTribeProfile matches dictionary-based FromUnitCounts exactly
        {
            foreach (var tribe in Enum.GetValues<TribeType>())
            {
                var fast = CombatEstimator.SynthesizeTribeProfile(tribe, 40, 0.35, smithyLevel: 4);
                var prefix = tribe.ToString().ToLowerInvariant();
                var cavKey = tribe == TribeType.Persians ? "persians-cavalry" : $"{prefix}-lightcavalry";
                var mounted = (int)Math.Round(40 * 0.35);
                var foot = 40 - mounted;
                var spear = foot / 2;
                var inf = foot - spear;
                var slow = CombatEstimator.FromUnitCounts(new Dictionary<string, int>
                {
                    [$"{prefix}-infantry"] = inf,
                    [$"{prefix}-spearman"] = spear,
                    [cavKey] = mounted
                }, smithyLevel: 4);
                Check(fast.TotalFighters == slow.TotalFighters && Math.Abs(fast.EffectiveCombatPower - slow.EffectiveCombatPower) < 1e-6,
                    $"Zero-alloc SynthesizeTribeProfile matches FromUnitCounts for {tribe}");
            }
        }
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

        // Regression: Dead bots MUST NEVER starve alive bots in BotOrchestrator time-slicing (previously 4+ eliminated bots froze 100% of surviving bots!)
        {
            var room = GameRoom.CreateBotMatch(
                "DeadBotStarvationFix",
                new RoomSettings(Capacity: 8, DurationMinutes: 30, ShieldMinutes: 0, ResourceSpeed: 2, BotCount: 8, BotDifficulty: BotDifficulty.Hard, CastleUnlockMinutes: 25),
                DateTimeOffset.UtcNow,
                speedMultiplier: 1);
            for (var i = 0; i < 20; i++) room.Advance(0.25);

            var allBots = room.Players.Values.Where(p => p.IsBot).ToArray();
            var survivor0 = allBots[5];
            var survivor1 = allBots[6];
            var survivor2 = allBots[7];

            // Eliminate 5 bots (more than maxBotsThisTick = 4) by transferring their villages to survivors
            for (var k = 0; k < 5; k++)
            {
                var targetWinner = k < 2 ? survivor0 : k < 4 ? survivor1 : survivor2;
                allBots[k].Economy!.ChangeOwner(targetWinner.Id, null);
            }

            var before0 = room.BotOrchestrator.GetOrCreateBlackboard(survivor0.Id).MilitaryDecisionCount;
            var before1 = room.BotOrchestrator.GetOrCreateBlackboard(survivor1.Id).MilitaryDecisionCount;
            var before2 = room.BotOrchestrator.GetOrCreateBlackboard(survivor2.Id).MilitaryDecisionCount;

            for (var i = 0; i < 40; i++) room.Advance(0.25); // 10 seconds

            var after0 = room.BotOrchestrator.GetOrCreateBlackboard(survivor0.Id).MilitaryDecisionCount;
            var after1 = room.BotOrchestrator.GetOrCreateBlackboard(survivor1.Id).MilitaryDecisionCount;
            var after2 = room.BotOrchestrator.GetOrCreateBlackboard(survivor2.Id).MilitaryDecisionCount;

            Check(after0 > before0 + 10 && after1 > before1 + 10 && after2 > before2 + 10,
                $"Dead bots never starve alive bots in BotOrchestrator (deltas: {after0 - before0}, {after1 - before1}, {after2 - before2})");
        }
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
        var recentTargetSwitches = new Dictionary<Guid, Queue<(double At, string Order)>>();

        var freezeViolations = new List<string>();
        var thrashViolations = new List<string>();
        var besiegedReturnViolations = new List<string>();
        var passiveCastleViolations = new List<string>();

        var midEventFired = false;
        var nextSampleAt = 0.5;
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
            nextSampleAt = now + 0.5;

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
                            q = new();
                            recentTargetSwitches[army.Id] = q;
                        }
                        var mission = room.BotOrchestrator.GetArmyMissionLabel(army.OwnerId, army.Id);
                        q.Enqueue((now, $"{army.Order}/{mission}/{curTarget.ToString()[..6]}"));
                        while (q.Count > 0 && now - q.Peek().At > 10.0) q.Dequeue();
                        if (q.Count >= 3)
                        {
                            thrashViolations.Add($"army={army.Id.ToString()[..6]} switched live targets {q.Count}x in 10s: {string.Join(" -> ", q)}");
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
        public int AcceptedSwaps { get; private set; }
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
                if (command.Kind == CommandKind.SwapMarket) AcceptedSwaps++;
                return new(command.RequestId, true, "ok", "ok", entityId);
            }
            catch (GameRuleException ex)
            {
                return new(command.RequestId, false, ex.Code, ex.Message);
            }
        }
    }
}
