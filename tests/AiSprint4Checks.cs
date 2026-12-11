using System.Diagnostics;
using Warzone;
using Warzone.AI.Adapters;
using Warzone.AI.Core;
using Warzone.AI.Domains;
using Warzone.AI.Perception;
using Warzone.AI.Profiles;
using Warzone.AI.Spatial;

public static class AiSprint4Checks
{
    public static int Run()
    {
        var checks = 0;
        void Check(bool condition, string message)
        {
            if (!condition) throw new Exception($"[AiSprint4] {message}");
            checks++;
        }

        static void GiftTroops(VillageEconomy village, string unitId, int count) =>
            village.ReceiveGift([new(BaseUnit.Create(GameCatalog.Units[unitId]), count)]);

        // 1. Fair Fog-of-War (BotPerceptionView): Zero RawGarrison peeking when unscouted, exact intel after real Scout
        {
            var settings = new RoomSettings(Capacity: 8, DurationMinutes: 30, ShieldMinutes: 0, ResourceSpeed: 2, BotCount: 7, BotDifficulty: BotDifficulty.Hard);
            var room = new GameRoom(Guid.NewGuid(), "Observer", TribeType.Romans, "FogTest", settings, DateTimeOffset.UtcNow);
            room.SetReady(room.HostId, true);
            room.Start(room.HostId, _ => true);

            var bots = room.Players.Values.Where(p => p.IsBot).ToArray();
            var scoutBot = bots[0];
            var targetBot = bots[1];
            var readCtx = room.WorldReadContext!;
            var cache = new WorldIntelCache();
            cache.EnsureFresh(readCtx);
            var memory = new EnemyModelMemory();
            var hardDiff = DifficultyProfile.For(BotDifficulty.Hard);

            var targetCity = targetBot.Economy!;
            var beforeCheat = BotPerceptionView.EstimateSettlementDefense(
                scoutBot.Id, targetCity, activeSiege: null, readCtx, cache, memory, in hardDiff);

            Check(!beforeCheat.IsScouted, "Unscouted enemy settlement is marked IsScouted=false");
            Check(beforeCheat.Profile.TotalFighters > 0, "Unscouted heuristic produces a non-zero conservative estimate");

            // Secretly stuff 500 heavy cavalry into the unscouted village's RawGarrison
            GiftTroops(targetCity, "romans-heavycavalry", 500);
            cache.Invalidate();
            cache.EnsureFresh(readCtx);

            var afterSecretStuffing = BotPerceptionView.EstimateSettlementDefense(
                scoutBot.Id, targetCity, activeSiege: null, readCtx, cache, memory, in hardDiff);

            Check(!afterSecretStuffing.IsScouted, "Still unscouted after secret garrison change");
            Check(afterSecretStuffing.Profile.TotalFighters == beforeCheat.Profile.TotalFighters
                && Math.Abs(afterSecretStuffing.Profile.TotalAttack - beforeCheat.Profile.TotalAttack) < 0.001,
                $"Fair Fog-of-War: unscouted estimate MUST NOT peek at hidden RawGarrison (before={beforeCheat.Profile.TotalFighters}, after={afterSecretStuffing.Profile.TotalFighters})");

            // Now dispatch a real Scout army from scoutBot to targetCity and let it complete
            var scoutCity = scoutBot.Economy!;
            var scoutUnit = $"{scoutBot.Tribe.ToString().ToLowerInvariant()}-scout";
            GiftTroops(scoutCity, scoutUnit, 12);
            var dispatch = room.Execute(scoutBot.Id, new(Guid.NewGuid(), CommandKind.DispatchArmy, scoutCity.Village.Id,
                Quantity: 10, Enabled: false, X: scoutCity.Village.Position.X, Y: scoutCity.Village.Position.Y,
                Formation: new Dictionary<string, int> { [scoutUnit] = 10 }, Wagons: 0));
            Check(dispatch.Accepted && dispatch.EntityId is not null, "Scout army dispatched via EntityId");

            var scoutCmd = room.Execute(scoutBot.Id, new(Guid.NewGuid(), CommandKind.Scout, dispatch.EntityId!.Value, DestinationId: targetCity.Village.Id));
            Check(scoutCmd.Accepted, "Scout command accepted");

            // Keep bots paused while the scout travels so nothing cancels the scout mission
            for (var i = 0; i < 800 && !readCtx.IsScoutedBy(scoutBot.Id, targetCity.Village.Id); i++)
            {
                foreach (var b in bots) b.NextBotAction = room.ElapsedSeconds + 10.0;
                room.Advance(0.25);
            }

            Check(readCtx.IsScoutedBy(scoutBot.Id, targetCity.Village.Id), "Scout mission succeeded and populated scoutedSites");
            cache.Invalidate();
            cache.EnsureFresh(readCtx);

            var afterScout = BotPerceptionView.EstimateSettlementDefense(
                scoutBot.Id, targetCity, activeSiege: null, readCtx, cache, memory, in hardDiff);
            Check(afterScout.IsScouted && afterScout.Profile.TotalFighters >= 500,
                $"After real scout report, BotPerceptionView sees exact garrison (IsScouted={afterScout.IsScouted}, fighters={afterScout.Profile.TotalFighters})");
        }

        // 2. EnemyModelMemory (Grudge, Counter-Composition, DangerZone) + TribeStrategyProfile + BotPersonalityProfile
        {
            var settings = new RoomSettings(Capacity: 8, DurationMinutes: 30, ShieldMinutes: 0, ResourceSpeed: 2, BotCount: 7, BotDifficulty: BotDifficulty.Hard);
            var room = new GameRoom(Guid.NewGuid(), "Host", TribeType.Greeks, "MemoryTest", settings, DateTimeOffset.UtcNow);
            room.SetReady(room.HostId, true);
            room.Start(room.HostId, _ => true);

            var bots = room.Players.Values.Where(p => p.IsBot).ToArray();
            var observer = bots[0];
            var cavEnemy = bots[1];
            var readCtx = room.WorldReadContext!;
            var cache = new WorldIntelCache();
            var memory = new EnemyModelMemory();
            var pers = BotPersonalityProfile.Resolve(observer.Id, BotPersonality.Defensive);

            // Spawn a visible enemy cavalry field army
            var enemyTribePrefix = cavEnemy.Tribe.ToString().ToLowerInvariant();
            var cavKey = cavEnemy.Tribe == TribeType.Persians ? "persians-cavalry" : $"{enemyTribePrefix}-lightcavalry";
            var cavHome = cavEnemy.Economy!;
            GiftTroops(cavHome, cavKey, 45);
            var disp = room.Execute(cavEnemy.Id, new(Guid.NewGuid(), CommandKind.DispatchArmy, cavHome.Village.Id,
                Quantity: 40, Enabled: false, X: cavHome.Village.Position.X, Y: cavHome.Village.Position.Y,
                Formation: new Dictionary<string, int> { [cavKey] = 40 }, Wagons: 0));
            Check(disp.Accepted && disp.EntityId is not null, "Enemy cavalry army dispatched");

            // March it toward map center so it's a visible non-Guarding field army
            room.Execute(cavEnemy.Id, new(Guid.NewGuid(), CommandKind.MoveArmy, disp.EntityId!.Value, X: LogisticsWorld.MapCenter, Y: LogisticsWorld.MapCenter));
            cache.Invalidate();
            cache.EnsureFresh(readCtx);

            memory.Update(observer.Id, readCtx, cache, in pers);
            var hint = memory.GetCounterHint(observer.Id, readCtx);
            Check(hint.NeedAntiCavalry && hint.ExpectedEnemyMountedRatio >= 0.80,
                $"EnemyModelMemory detected enemy cavalry spam (NeedAntiCavalry={hint.NeedAntiCavalry}, MountedRatio={hint.ExpectedEnemyMountedRatio:0.00})");

            // Grudge & DangerZone behavior
            memory.AddGrudge(cavEnemy.Id, 45.0, room.ElapsedSeconds);
            Check(memory.GetGrudge(cavEnemy.Id) >= 45.0, "Grudge registered against enemy");

            var dangerPos = new Position(LogisticsWorld.MapCenter, LogisticsWorld.MapCenter);
            memory.RecordDangerZone(dangerPos, 1500.0, room.ElapsedSeconds, durationSeconds: 60.0);
            var penNear = memory.GetDangerPenalty(new Position(LogisticsWorld.MapCenter + 40, LogisticsWorld.MapCenter), ownPower: 500.0);
            var penFar = memory.GetDangerPenalty(new Position(LogisticsWorld.MapCenter + 900, LogisticsWorld.MapCenter), ownPower: 500.0);
            Check(penNear > 0.15 && penFar == 0.0, $"DangerZone penalizes nearby targets and ignores distant ones (near={penNear:0.00}, far={penFar:0.00})");

            // TribeStrategyProfile distinct identities
            var greeks = TribeStrategyProfile.For(TribeType.Greeks);
            var mongols = TribeStrategyProfile.For(TribeType.Mongols);
            var persians = TribeStrategyProfile.For(TribeType.Persians);
            Check(greeks.WallBonus > mongols.WallBonus && greeks.SpearmanRoleBonus > mongols.SpearmanRoleBonus,
                "Greeks favor Walls & Spearmen over Mongols");
            Check(mongols.CanRelocate && !greeks.CanRelocate && mongols.CavalryRoleBonus > greeks.CavalryRoleBonus,
                "Mongols have CanRelocate=true and stronger Cavalry bias");
            Check(persians.WheatCautionMultiplier > mongols.WheatCautionMultiplier,
                "Persians have stricter Wheat caution than Mongols");

            // BotPersonalityProfile deterministic sub-archetypes
            var p1 = BotPersonalityProfile.Resolve(observer.Id, BotPersonality.Aggressive);
            var p2 = BotPersonalityProfile.Resolve(observer.Id, BotPersonality.Aggressive);
            Check(p1.Archetype == p2.Archetype && p1.Archetype is BotArchetype.Raider or BotArchetype.Conqueror,
                "BotPersonalityProfile maps deterministically to valid sub-archetypes");
        }

        // 3. Mongol Nomad Relocation (ArmyMicroController + TribeStrategyProfile)
        {
            // 8-bot match deterministically spawns all tribes including Romans and Mongols
            var arena = GameRoom.CreateBotMatch("MongolMatch", new RoomSettings(Capacity: 8, DurationMinutes: 30, ShieldMinutes: 5, ResourceSpeed: 2, BotCount: 8, BotDifficulty: BotDifficulty.Hard, CastleUnlockMinutes: 10), DateTimeOffset.UtcNow, speedMultiplier: 1);
            var actualMongol = arena.Players.Values.First(p => p.IsBot && p.Economy!.Village.Tribe == TribeType.Mongols);
            var actualRoman = arena.Players.Values.First(p => p.IsBot && p.Economy!.Village.Tribe == TribeType.Romans);
            var mongolEco = actualMongol.Economy!;
            var romanEco = actualRoman.Economy!;

            // Upgrade MainHall -> Lv2 then Warehouse -> Lv2 (Capacity=6000) deterministically without bot interference
            static void UpgradeBuilding(GameRoom r, RoomPlayer p, BuildingType bType)
            {
                p.Economy!.AddResources(new(4000, 4000, 4000, 4000));
                var qid = p.Economy.Village.Buildings.First(b => b.Type == bType).QueueId;
                var startLv = p.Economy.BuildingLevel(bType);
                var res = r.Execute(p.Id, new(Guid.NewGuid(), CommandKind.Upgrade, qid));
                if (!res.Accepted) throw new Exception($"Failed to start {bType} upgrade: {res.Code} {res.Message}");
                for (var i = 0; i < 400 && p.Economy.BuildingLevel(bType) == startLv; i++)
                {
                    foreach (var bot in r.Players.Values.Where(x => x.IsBot)) bot.NextBotAction = r.ElapsedSeconds + 10.0;
                    r.Advance(0.25);
                }
            }
            UpgradeBuilding(arena, actualMongol, BuildingType.MainHall);
            UpgradeBuilding(arena, actualMongol, BuildingType.Warehouse);
            UpgradeBuilding(arena, actualRoman, BuildingType.MainHall);
            UpgradeBuilding(arena, actualRoman, BuildingType.Warehouse);
            Check(mongolEco.Capacity >= 6000 && romanEco.Capacity >= 6000, "Upgraded test warehouses to Capacity >= 6000");

            mongolEco.AddResources(new(6000, 6000, 6000, 6000));
            romanEco.AddResources(new(6000, 6000, 6000, 6000));

            var arenaCtx = arena.WorldReadContext!;
            var arenaWorld = arena.World!;
            var arenaCache = new WorldIntelCache();
            arenaCache.EnsureFresh(arenaCtx);
            var arenaDispatcher = new BotCommandDispatcher(arena);
            var micro = new ArmyMicroController();
            var plan = new StrategicPlan(StrategicStance.CastlePrep, 0.45, 0.85, 0.55, 0.90, 0.70, BuildingType.SiegeWorkshop, arena.ElapsedSeconds);
            var hardDiff = DifficultyProfile.For(BotDifficulty.Hard);

            var bbMongol = new BotBlackboard(actualMongol.Id);
            var mCtx = new BotTurnContext(arena, arenaWorld, arenaCtx, arena, actualMongol, BotDifficulty.Hard, arena.ElapsedSeconds, arenaCache, bbMongol);
            var mongolTribe = TribeStrategyProfile.For(TribeType.Mongols);

            // Peaceful Boom stance with no threats MUST NOT wastefully relocate
            var boomPlan = new StrategicPlan(StrategicStance.Boom, 0.85, 0.45, 0.70, 0.15, 0.20, BuildingType.MainHall, arena.ElapsedSeconds);
            micro.Act(in mCtx, arenaCache, bbMongol, in boomPlan, in hardDiff, in mongolTribe, arenaDispatcher);
            Check(bbMongol.RelocationsCount == 0 && !mongolEco.Relocating,
                "Mongol bot does NOT pointlessly relocate during peaceful Boom stance");

            // Strategic CastlePrep far from Crown Keep DOES relocate
            bbMongol.NextMicroAt = 0;
            micro.Act(in mCtx, arenaCache, bbMongol, in plan, in hardDiff, in mongolTribe, arenaDispatcher);

            Check(bbMongol.RelocationsCount >= 1 && mongolEco.Relocating,
                $"Mongol UtilityV2 bot strategically relocates toward Crown Keep during CastlePrep (Relocating={mongolEco.Relocating}, Count={bbMongol.RelocationsCount})");

            var bbRoman = new BotBlackboard(actualRoman.Id);
            var rCtx = new BotTurnContext(arena, arenaWorld, arenaCtx, arena, actualRoman, BotDifficulty.Hard, arena.ElapsedSeconds, arenaCache, bbRoman);
            var romanTribe = TribeStrategyProfile.For(TribeType.Romans);
            micro.Act(in rCtx, arenaCache, bbRoman, in plan, in hardDiff, in romanTribe, arenaDispatcher);

            Check(bbRoman.RelocationsCount == 0 && !romanEco.Relocating,
                "Non-Mongol tribe never triggers Nomad Relocation");
        }

        // 4. Geopolitical DiplomacyBrain: Realistic pause, grudge rejection, and calculated endgame betrayal
        {
            var settings = new RoomSettings(Capacity: 8, DurationMinutes: 30, ShieldMinutes: 5, ResourceSpeed: 2, BotCount: 7, BotDifficulty: BotDifficulty.Hard, CastleUnlockMinutes: 1);
            var humanId = Guid.NewGuid();
            var room = new GameRoom(humanId, "Diplomat", TribeType.Romans, "DiploTest", settings, DateTimeOffset.UtcNow);
            room.SetReady(humanId, true);
            room.Start(humanId, _ => true);

            var bots = room.Players.Values.Where(p => p.IsBot).ToArray();
            var targetBot = bots[0];
            var grudgeBot = bots[1];

            // Invite targetBot and verify it does NOT respond instantly (realistic thinking pause >= 1.5s)
            var prop1 = room.Execute(humanId, new(Guid.NewGuid(), CommandKind.ProposeAlliance, targetBot.Id));
            Check(prop1.Accepted, "Human alliance proposal accepted by server");

            for (var i = 0; i < 4; i++) room.Advance(0.25); // 1.0s elapsed
            var snapAt1s = room.Snapshot(humanId, _ => true);
            Check(snapAt1s.AllianceRequests.Any(r => r.SenderId == humanId && r.RecipientId == targetBot.Id),
                "UtilityV2 Hard bot pauses realistically before answering alliance invite (still pending at 1.0s)");

            for (var i = 0; i < 48; i++) room.Advance(0.25); // +12s (total 13s)
            var snapAt13s = room.Snapshot(humanId, _ => true);
            Check(!snapAt13s.AllianceRequests.Any(r => r.SenderId == humanId && r.RecipientId == targetBot.Id),
                "UtilityV2 Hard bot resolves alliance invitation within 13s");

            // Test Grudge Rejection directly on DiplomacyBrain
            var readCtx = room.WorldReadContext!;
            var world = room.World!;
            var bbGrudge = new BotBlackboard(grudgeBot.Id);
            bbGrudge.Memory.AddGrudge(humanId, 60.0, room.ElapsedSeconds);
            var propGrudge = room.Execute(humanId, new(Guid.NewGuid(), CommandKind.ProposeAlliance, grudgeBot.Id));
            Check(propGrudge.Accepted, "Proposal to grudgeBot queued");
            var pendingGrudgeReq = readCtx.PendingAllianceRequestsFor(grudgeBot.Id).First(r => r.SenderId == humanId);
            grudgeBot.PendingResponseAt[pendingGrudgeReq.Id] = room.ElapsedSeconds - 0.1; // Due immediately for unit test

            var diplo = new DiplomacyBrain();
            var disp = new BotCommandDispatcher(room);
            var hardDiff = DifficultyProfile.For(BotDifficulty.Hard);
            var friendlyPers = new BotPersonalityProfile(BotPersonality.Economic, BotArchetype.Merchant, 0.1, 0.0, 0.1, 0.0, 0.0, 0.05, 2, 0.85, 0.2, 1.0);
            var cache = new WorldIntelCache();
            cache.EnsureFresh(readCtx);
            var gCtx = new BotTurnContext(room, world, readCtx, room, grudgeBot, BotDifficulty.Hard, room.ElapsedSeconds, cache, bbGrudge);
            diplo.Act(in gCtx, bbGrudge, in friendlyPers, in hardDiff, disp);

            Check(!readCtx.AreAllied(humanId, grudgeBot.Id) && !readCtx.HasPendingAllianceRequest(humanId, grudgeBot.Id),
                "High-grudge bot rejects alliance invite even with high base DiplomacyTrust");

            // Test Calculated Endgame Betrayal when a non-team ally nears Crown Keep victory (Progress >= 180)
            var allyBot = bots[2];
            var betrayerBot = bots[3];
            room.Execute(allyBot.Id, new(Guid.NewGuid(), CommandKind.ProposeAlliance, betrayerBot.Id));
            var allyReq = readCtx.PendingAllianceRequestsFor(betrayerBot.Id).First(r => r.SenderId == allyBot.Id);
            var acc = room.Execute(betrayerBot.Id, new(Guid.NewGuid(), CommandKind.RespondAlliance, allyReq.Id, Enabled: true));
            Check(acc.Accepted && readCtx.AreAllied(allyBot.Id, betrayerBot.Id), "Non-team alliance established for betrayal test");

            // Simulate Crown Keep active and allyBot holding it at Progress = 200
            readCtx.Castle.Active = true;
            readCtx.Castle.Controller = allyBot.Id;
            readCtx.Castle.Progress = 200.0;

            var bbBetrayer = new BotBlackboard(betrayerBot.Id);
            var opportunistPers = new BotPersonalityProfile(BotPersonality.Defensive, BotArchetype.Opportunist, 0.04, 0.06, 0.08, 0.10, 0.12, 0.08, 2, 0.52, 0.72, 1.10);
            var bCtx = new BotTurnContext(room, world, readCtx, room, betrayerBot, BotDifficulty.Hard, room.ElapsedSeconds, cache, bbBetrayer);
            diplo.Act(in bCtx, bbBetrayer, in opportunistPers, in hardDiff, disp);

            Check(!readCtx.AreAllied(allyBot.Id, betrayerBot.Id) && bbBetrayer.BetrayalsCount == 1,
                $"Opportunist Hard bot breaks alliance when non-team ally nears solo Crown Keep victory (Allied={readCtx.AreAllied(allyBot.Id, betrayerBot.Id)}, Betrayals={bbBetrayer.BetrayalsCount})");
        }

        // 4.5. Crown Keep Hold Lock, Allied Handoff (No Reset), and Automatic Loot-Pickup Convoy (Zero Escort Deadlock)
        {
            var arena = GameRoom.CreateBotMatch("CastleAndLootTest", new RoomSettings(Capacity: 8, DurationMinutes: 30, ShieldMinutes: 0, ResourceSpeed: 2, BotCount: 8, BotDifficulty: BotDifficulty.Hard, CastleUnlockMinutes: 1), DateTimeOffset.UtcNow, speedMultiplier: 1);
            var allBots = arena.Players.Values.Where(p => p.IsBot).ToArray();
            var team1 = allBots[..4];
            var team2 = allBots[4..];
            var holderBot = team1[0];
            var allyBot = team1[1];
            var enemyBot = team2[0];
            // Form real alliance between holderBot and allyBot using the alliance request ID
            arena.Execute(holderBot.Id, new(Guid.NewGuid(), CommandKind.ProposeAlliance, allyBot.Id));
            var hReq = arena.WorldReadContext!.PendingAllianceRequestsFor(allyBot.Id).First(r => r.SenderId == holderBot.Id);
            arena.Execute(allyBot.Id, new(Guid.NewGuid(), CommandKind.RespondAlliance, hReq.Id, Enabled: true));

            var readCtx = arena.WorldReadContext!;
            var world = arena.World!;
            var castlePos = readCtx.Castle.Position;

            // Advance past 1-min castle unlock while keeping bots quiet
            for (var i = 0; i < 245; i++)
            {
                foreach (var p in arena.Players.Values.Where(x => x.IsBot)) p.NextBotAction = arena.ElapsedSeconds + 10.0;
                arena.Advance(0.25);
            }
            Check(readCtx.Castle.Active, "Crown Keep unlocked for hold/handoff test");

            // Place holderBot's army right on Crown Keep and allyBot's army right on Crown Keep
            var holderUnit = $"{holderBot.Tribe.ToString().ToLowerInvariant()}-infantry";
            var allyUnit = $"{allyBot.Tribe.ToString().ToLowerInvariant()}-infantry";
            var enemyUnit = $"{enemyBot.Tribe.ToString().ToLowerInvariant()}-infantry";
            GiftTroops(holderBot.Economy!, holderUnit, 60);
            GiftTroops(allyBot.Economy!, allyUnit, 60);
            GiftTroops(enemyBot.Economy!, enemyUnit, 40);

            var disp = new BotCommandDispatcher(arena);
            var hDisp = disp.DispatchArmy(holderBot.Id, holderBot.Economy!.Village.Id, new Dictionary<string, int> { [holderUnit] = 50 }, castlePos, destinationId: readCtx.Castle.Id);
            var aDisp = disp.DispatchArmy(allyBot.Id, allyBot.Economy!.Village.Id, new Dictionary<string, int> { [allyUnit] = 50 }, castlePos, destinationId: readCtx.Castle.Id);
            Check(hDisp.Accepted && hDisp.EntityId is not null && aDisp.Accepted && aDisp.EntityId is not null, "Castle holder and ally armies dispatched");

            var holderArmy = readCtx.Armies.First(a => a.Id == hDisp.EntityId!.Value);
            var allyArmy = readCtx.Armies.First(a => a.Id == aDisp.EntityId!.Value);
            holderArmy.Relocate(castlePos);
            holderArmy.Destination = castlePos;
            allyArmy.Relocate(new Position(castlePos.X + 10, castlePos.Y));
            allyArmy.Destination = castlePos;

            // Tick 4 seconds so holderBot captures Crown Keep and advances progress
            for (var i = 0; i < 16; i++)
            {
                foreach (var p in arena.Players.Values.Where(x => x.IsBot)) p.NextBotAction = arena.ElapsedSeconds + 10.0;
                arena.Advance(0.25);
            }
            Check(readCtx.Castle.Controller == holderBot.Id && readCtx.Castle.Progress >= 3.5,
                $"Holder captured Crown Keep (Controller={readCtx.Castle.Controller}, Progress={readCtx.Castle.Progress:0.0})");

            // Test A: Move ally away temporarily, put allyBot's village under enemy approach, and verify MilitaryBrain NEVER pulls holderArmy off Crown Keep!
            allyArmy.Relocate(allyBot.Economy!.Village.Position);
            var eDisp = disp.DispatchArmy(enemyBot.Id, enemyBot.Economy!.Village.Id, new Dictionary<string, int> { [enemyUnit] = 35 }, allyBot.Economy.Village.Position, destinationId: allyBot.Economy.Village.Id);
            Check(eDisp.Accepted, "Enemy army sent toward ally village to trigger ReinforceAlly");

            var cache = new WorldIntelCache();
            cache.EnsureFresh(readCtx);
            var bbHolder = new BotBlackboard(holderBot.Id);
            var mil = new MilitaryBrain();
            var ctx = new BotTurnContext(arena, world, readCtx, arena, holderBot, BotDifficulty.Hard, arena.ElapsedSeconds, cache, bbHolder);
            var contestPlan = new StrategicPlan(StrategicStance.CastleContest, 0.35, 0.90, 0.40, 0.98, 0.50, null, arena.ElapsedSeconds);
            mil.Act(in ctx, cache, bbHolder, in contestPlan, disp, new HashSet<Guid>());

            Check(LogisticsWorld.Distance(holderArmy.Destination, castlePos) < 45.0
                && bbHolder.ArmyAssignments.TryGetValue(holderArmy.Id, out var hAssign) && hAssign.MissionTag == "HoldCastle",
                $"Crown Keep holder stayed locked on Crown Keep despite ally threat (Order={holderArmy.Order}, Tag={bbHolder.ArmyAssignments.GetValueOrDefault(holderArmy.Id)?.MissionTag})");

            // Test B: Even when an ally army is ALSO standing on Crown Keep, holderBot stays locked so ruler-change timer reset never occurs!
            allyArmy.Relocate(castlePos);
            allyArmy.Destination = castlePos;
            readCtx.Castle.Progress = 120.0;
            cache.Invalidate();
            cache.EnsureFresh(readCtx);
            mil.Act(in ctx, cache, bbHolder, in contestPlan, disp, new HashSet<Guid>());
            foreach (var p in arena.Players.Values.Where(x => x.IsBot)) p.NextBotAction = arena.ElapsedSeconds + 10.0;
            arena.Advance(0.25);
            Check(readCtx.Castle.Controller == holderBot.Id && readCtx.Castle.Progress >= 120.2,
                $"Crown Keep ruler stays locked even with ally co-occupying so progress never resets (Controller==Holder={readCtx.Castle.Controller == holderBot.Id}, Progress={readCtx.Castle.Progress:0.0})");

            // Test C: Automatic Loot-Pickup Convoy (zero escort deadlock): give holderArmy 4000 loot with 0 infantry left at home
            var wagonUnit = $"{holderBot.Tribe.ToString().ToLowerInvariant()}-wagon";
            GiftTroops(holderBot.Economy, wagonUnit, 6);
            holderBot.Economy.AddResources(new(0, 0, 0, 2000));
            holderArmy.Relocate(new Position(holderBot.Economy.Village.Position.X + 120, holderBot.Economy.Village.Position.Y));
            holderArmy.Destination = holderArmy.Position;
            holderArmy.Order = "Idle";
            holderArmy.Loot = new Resources(2000, 1500, 500, 1000);
            holderArmy.NextSupplyAt = 0;

            var woodBefore = holderBot.Economy.Resources.Wood;
            var convoyDeparted = false;
            for (var i = 0; i < 160; i++)
            {
                foreach (var p in arena.Players.Values.Where(x => x.IsBot)) p.NextBotAction = arena.ElapsedSeconds + 10.0;
                arena.Advance(0.25);
                if (readCtx.Convoys.Any(c => c.TargetArmyId == holderArmy.Id)) convoyDeparted = true;
                if (holderBot.Economy.Resources.Wood > woodBefore + 1000) break;
            }
            Check(convoyDeparted && holderBot.Economy.Resources.Wood > woodBefore + 1000 && holderArmy.Wheat > 0,
                $"Automatic loot-pickup convoy departed with 0 escort deadlock, delivered loot home (Wood {woodBefore} -> {holderBot.Economy.Resources.Wood}), and kept army fed (Wheat={holderArmy.Wheat:0})");

            // Test D: Hard bot with BOTH Catapult + Governor chooses Conquest (not Raze!) for a valuable Lv5+ enemy village
            var bestPair = (from a in team1
                            from b in team2
                            orderby LogisticsWorld.Distance(a.Economy!.Village.Position, b.Economy!.Village.Position)
                            select (Conqueror: a, Victim: b)).First();
            var conqueror = bestPair.Conqueror;
            var victim = bestPair.Victim;
            // Clear leftover Test A threat so conqueror evaluates offensive village targets cleanly
            if (eDisp.EntityId is { } eAid) disp.RecallArmy(enemyBot.Id, eAid);

            // Upgrade victim's MainHall to Lv5 so Village.Level >= 5
            victim.Economy!.AddResources(new(4000, 4000, 4000, 4000));
            for (var lv = 1; lv < 5; lv++)
            {
                var mhQid = victim.Economy.Village.Buildings.First(b => b.Type == BuildingType.MainHall).QueueId;
                arena.Execute(victim.Id, new(Guid.NewGuid(), CommandKind.Upgrade, mhQid));
                for (var t = 0; t < 400 && victim.Economy.BuildingLevel(BuildingType.MainHall) <= lv; t++)
                {
                    foreach (var p in arena.Players.Values.Where(x => x.IsBot)) p.NextBotAction = arena.ElapsedSeconds + 10.0;
                    arena.Advance(0.25);
                }
                victim.Economy.AddResources(new(4000, 4000, 4000, 4000));
            }
            Check(victim.Economy.Village.Level >= 5, $"Victim upgraded to Lv5+ for Conquest test (Level={victim.Economy.Village.Level})");

            var cPrefix = conqueror.Tribe.ToString().ToLowerInvariant();
            conqueror.Economy!.AddResources(new(4000, 4000, 4000, 4000));
            GiftTroops(conqueror.Economy, $"{cPrefix}-infantry", 90);
            GiftTroops(conqueror.Economy, $"{cPrefix}-catapult", 3);
            GiftTroops(conqueror.Economy, $"{cPrefix}-governor", 1);
            GiftTroops(conqueror.Economy, $"{cPrefix}-wagon", 6);

            // Clear Castle active temporarily so conqueror focuses on village conquest
            readCtx.Castle.Active = false;
            cache.Invalidate();
            cache.EnsureFresh(readCtx);
            var bbConq = new BotBlackboard(conqueror.Id);
            var conqCtx = new BotTurnContext(arena, world, readCtx, arena, conqueror, BotDifficulty.Hard, arena.ElapsedSeconds, cache, bbConq);
            var siegePlan = new StrategicPlan(StrategicStance.AllInSiege, 0.30, 0.95, 0.15, 0.0, 0.98, null, arena.ElapsedSeconds);
            mil.Act(in conqCtx, cache, bbConq, in siegePlan, disp, new HashSet<Guid>());

            var conquestArmy = readCtx.Armies.FirstOrDefault(a => a.OwnerId == conqueror.Id && a.Objective == AttackObjective.Conquest);
            Check(conquestArmy is not null && conquestArmy.Troops.Any(t => t.Unit.Definition.Role == UnitRole.Governor),
                $"Hard bot with both Catapult & Governor chooses Conquest over Raze for nearby Lv5+ enemy village (Found={conquestArmy is not null})");

            // Test E: Allied empty/raided village opportunism (shared intel / visible smoke) + Oasis DangerZone counter-attack memory
            {
                var allyObserver = team1[3];
                var raidedEnemy = team2[1];
                var hardProfile = DifficultyProfile.For(BotDifficulty.Hard);
                raidedEnemy.Economy!.RaidedUntil = arena.ElapsedSeconds + 60.0; // Publicly visible smoke after ally raid!
                var estBefore = BotPerceptionView.EstimateSettlementDefense(allyObserver.Id, raidedEnemy.Economy, null, readCtx, cache, new EnemyModelMemory(), in hardProfile);
                Check(estBefore.IsBrokenTarget && estBefore.Profile.TotalFighters <= 18,
                    $"Allied bot recognizes visibly raided/broken enemy village as weak target (Broken={estBefore.IsBrokenTarget}, EstFighters={estBefore.Profile.TotalFighters})");

                // Oasis DangerZone memory: bot lost to a strong cavalry force at a nearby enemy oasis -> respects its strength instead of trickling 15 troops!
                var targetOasis = readCtx.Oases.OrderBy(o => LogisticsWorld.Distance(allyObserver.Economy!.Village.Position, o.Position)).First();
                targetOasis.OwnerId = raidedEnemy.Id;
                targetOasis.VillageId = raidedEnemy.Economy.Village.Id;
                var oasisMem = new EnemyModelMemory();
                var baseOasisEst = BotPerceptionView.EstimateOasisDefense(allyObserver.Id, targetOasis, readCtx, cache, oasisMem);
                oasisMem.RecordDangerZone(targetOasis.Position, 2600.0, arena.ElapsedSeconds, 120.0);
                var rememberedOasisEst = BotPerceptionView.EstimateOasisDefense(allyObserver.Id, targetOasis, readCtx, cache, oasisMem);
                Check(rememberedOasisEst.Profile.EffectiveCombatPower > baseOasisEst.Profile.EffectiveCombatPower * 2.0,
                    $"Bot remembers observed enemy oasis strength via DangerZone instead of trickling small squads (base={baseOasisEst.Profile.EffectiveCombatPower:0}, remembered={rememberedOasisEst.Profile.EffectiveCombatPower:0})");

                // Test F: Convoy speed intercept math (slow infantry NEVER chases faster convoy; fast cavalry DOES catch it)
                var convoyStart = new Position(1000, 1000);
                var convoyEnd = new Position(2000, 1000);
                var slowInfBehind = new Position(800, 1000);
                Check(!MilitaryBrain.CanCatchMovingTarget(slowInfBehind, pursuerSpeed: 16.5, convoyStart, convoyEnd, targetSpeed: 30.0),
                    "Slow Infantry (16.5) rejects chasing faster Wagon convoy (30.0) moving away");
                Check(MilitaryBrain.CanCatchMovingTarget(slowInfBehind, pursuerSpeed: 60.0, convoyStart, convoyEnd, targetSpeed: 30.0),
                    "Fast LightCavalry (60.0) accepts intercepting Wagon convoy (30.0) it can catch before arrival");

                // Test G: Conquest formation attaches up to 3 Governors & zero slow Catapults so it moves at >= 13.5 speed and conquers 3x faster
                var conqTestHome = new VillageEconomy(Guid.NewGuid(), TribeType.Romans, new Position(500, 500));
                conqTestHome.AddResources(new(4000, 4000, 4000, 4000));
                GiftTroops(conqTestHome, "romans-infantry", 50);
                GiftTroops(conqTestHome, "romans-catapult", 3);
                GiftTroops(conqTestHome, "romans-governor", 3);
                GiftTroops(conqTestHome, "romans-wagon", 4);
                var conqForm = FormationPlanner.PlanFormation(conqTestHome, new Position(1400, 500), FormationPurpose.Conquest, 50, 20, 4, BotDifficulty.Hard);
                Check(conqForm is not null && conqForm.Profile.GovernorCount == 3 && conqForm.Profile.CatapultCount == 0 && conqForm.Profile.MinSpeed >= 13.0,
                    $"Conquest formation brings 3 Governors without slow Catapults (Govs={conqForm?.Profile.GovernorCount}, Cats={conqForm?.Profile.CatapultCount}, Speed={conqForm?.Profile.MinSpeed:0.0})");

                // Test H: Corridor Interceptor Anti-Feed: visible 60-Cavalry patrol halfway to stolen oasis blocks 25-man trickle!
                var patrolEnemy = team2[2];
                var patrolPrefix = patrolEnemy.Tribe.ToString().ToLowerInvariant();
                var patrolCav = patrolEnemy.Tribe == TribeType.Persians ? "persians-heavycavalry" : $"{patrolPrefix}-heavycavalry";
                GiftTroops(patrolEnemy.Economy!, patrolCav, 65);
                var midPoint = new Position(
                    (allyObserver.Economy!.Village.Position.X + targetOasis.Position.X) * 0.5,
                    (allyObserver.Economy.Village.Position.Y + targetOasis.Position.Y) * 0.5);
                var pDisp = disp.DispatchArmy(patrolEnemy.Id, patrolEnemy.Economy!.Village.Id, new Dictionary<string, int> { [patrolCav] = 60 }, midPoint);
                Check(pDisp.Accepted && pDisp.EntityId is not null, "Patrolling 60-Cavalry hunter army spawned");
                var patrolArmy = readCtx.Armies.First(a => a.Id == pDisp.EntityId!.Value);
                patrolArmy.Relocate(midPoint);
                patrolArmy.Destination = midPoint;
                patrolArmy.Order = "Idle";
                cache.Invalidate();
                cache.EnsureFresh(readCtx);

                var detectedPatrol = MilitaryBrain.EstimateVisibleCorridorInterceptor(
                    allyObserver.Id, allyObserver.Economy.Village.Position, targetOasis.Position, targetOasis.Id, readCtx, cache);
                Check(detectedPatrol.TotalFighters >= 60,
                    $"Corridor interceptor scan detects patrolling 60-Cavalry hunter halfway to oasis (detected={detectedPatrol.TotalFighters})");

                // With only 25 troops at home, allyObserver MUST NOT trickle-send them to targetOasis into the 60-Cavalry patrol
                var obsPrefix = allyObserver.Tribe.ToString().ToLowerInvariant();
                GiftTroops(allyObserver.Economy, $"{obsPrefix}-infantry", 25);
                cache.Invalidate();
                cache.EnsureFresh(readCtx);
                var bbObs = new BotBlackboard(allyObserver.Id);
                var obsCtx = new BotTurnContext(arena, world, readCtx, arena, allyObserver, BotDifficulty.Hard, arena.ElapsedSeconds, cache, bbObs);
                var expandPlan = new StrategicPlan(StrategicStance.Expand, 0.50, 0.75, 0.85, 0.0, 0.40, null, arena.ElapsedSeconds);
                mil.Act(in obsCtx, cache, bbObs, in expandPlan, disp, new HashSet<Guid>());
                var suicidedCombatToOasis = readCtx.Armies.FirstOrDefault(a => a.OwnerId == allyObserver.Id && a.TargetId == targetOasis.Id && a.Order != "Scouting");
                Check(suicidedCombatToOasis is null,
                    $"Bot with only 25 troops refuses to trickle-feed combat troops into a visible 60-Cavalry corridor patrol (found Order={suicidedCombatToOasis?.Order})");

                // Test I: EconomyBrain actually trains Governor at MainHall >= 5 BEFORE building upgrades drain all resources
                victim.Economy.AddResources(new(4000, 4000, 4000, 4000));
                GiftTroops(victim.Economy, $"{victim.Tribe.ToString().ToLowerInvariant()}-infantry", 20);
                var ecoBrain = new EconomyBrain();
                var bbVictim = new BotBlackboard(victim.Id);
                var vCtx = new BotTurnContext(arena, world, readCtx, arena, victim, BotDifficulty.Hard, arena.ElapsedSeconds, cache, bbVictim);
                ecoBrain.Act(in vCtx, cache, bbVictim, in expandPlan);
                Check(victim.Economy.HasJobInLane("MainHall"),
                    "EconomyBrain prioritizes training Conquest Governor in MainHall lane once MainHall >= 5");

                // Test J: Battle Reinforcement Arrival-Time ETA (only reinforce if arriving before battle ends!)
                {
                    var allyFighting = CombatEstimator.FromUnitCounts(new Dictionary<string, int> { ["romans-infantry"] = 25 }, smithyLevel: 1);
                    var enemyStrong = CombatEstimator.FromUnitCounts(new Dictionary<string, int> { ["greeks-heavycavalry"] = 25 }, smithyLevel: 1);
                    var closeSpearHelp = CombatEstimator.FromUnitCounts(new Dictionary<string, int> { ["romans-spearman"] = 85 }, smithyLevel: 1);
                    var smallLateHelp = CombatEstimator.FromUnitCounts(new Dictionary<string, int> { ["romans-infantry"] = 25 }, smithyLevel: 1);

                    // Enemy 25 HeavyCavalry attacks our ally's 25 Infantry (allyIsAttacker: false) -> short lopsided battle!
                    var fastTimeline = CombatEstimator.EstimateBattleTimeline(allyFighting, enemyStrong, allyIsAttacker: false, currentRound: 1, secondsUntilNextRound: 2.0, reinforcementEtaSeconds: 3.0);
                    var lateTimeline = CombatEstimator.EstimateBattleTimeline(allyFighting, enemyStrong, allyIsAttacker: false, currentRound: 1, secondsUntilNextRound: 2.0, reinforcementEtaSeconds: 60.0);
                    Check(fastTimeline.RemainingSeconds > 5.0 && fastTimeline.ArrivesInTime && fastTimeline.AllySurvivalFractionAtEta > 0.3,
                        $"Fast close reinforcement arrives in time before battle ends (rem={fastTimeline.RemainingSeconds:0.0}s, allySurv={fastTimeline.AllySurvivalFractionAtEta:0.00})");
                    Check(!lateTimeline.ArrivesInTime && lateTimeline.AllySurvivalFractionAtEta <= 0.01 && !lateTimeline.AllyWinsWithoutHelp,
                        $"Distant slow reinforcement accurately predicts battle will finish before arrival (rem={lateTimeline.RemainingSeconds:0.0}s)");

                    var assistTask = new MilitaryTask(
                        MilitaryTaskKind.AttackArmy,
                        Guid.NewGuid(),
                        new Position(1000, 1000),
                        0.84,
                        enemyStrong,
                        1.0,
                        false,
                        FormationPurpose.FastRaid,
                        AttackObjective.Raid,
                        OasisMode.Capture,
                        2,
                        "Assist",
                        AlliedBattleSupport: allyFighting,
                        AllyIsAttackerInBattle: false,
                        BattleRound: 1,
                        BattleSecondsUntilNextRound: 2.0,
                        IsActiveBattleAssist: true);

                    var canLateHelp = MilitaryBrain.EvaluateBattleAssistViability(smallLateHelp, travelDistance: 1200.0, travelSpeed: 22.0, assistTask, in hardProfile, out _);
                    var canFastHelp = MilitaryBrain.EvaluateBattleAssistViability(closeSpearHelp, travelDistance: 120.0, travelSpeed: 40.0, assistTask, in hardProfile, out var fastConf);
                    Check(!canLateHelp, "MilitaryBrain refuses to send distant slow reinforcement that arrives AFTER battle ends");
                    Check(canFastHelp && fastConf >= 0.45, $"MilitaryBrain approves close/fast reinforcement that arrives in time to swing the battle (conf={fastConf:0.00})");

                    // Already-won ally fight: late arrival must be skipped even when reinforcement is strong
                    var winningAlly = CombatEstimator.FromUnitCounts(new Dictionary<string, int> { ["romans-heavycavalry"] = 60 }, smithyLevel: 1);
                    var weakEnemy = CombatEstimator.FromUnitCounts(new Dictionary<string, int> { ["greeks-infantry"] = 18 }, smithyLevel: 1);
                    var wonTask = assistTask with { AlliedBattleSupport = winningAlly, ExpectedDefense = weakEnemy, AllyIsAttackerInBattle = true };
                    var skipAlreadyWon = MilitaryBrain.EvaluateBattleAssistViability(closeSpearHelp, travelDistance: 950.0, travelSpeed: 24.0, wonTask, in hardProfile, out _);
                    Check(!skipAlreadyWon, "MilitaryBrain skips late reinforcement when ally will already win before arrival");
                }

                // Test K: Existential Crown Keep Crisis (enemy at 180/300s) overrides allied side-battle / oasis distractions!
                {
                    var responder = team1[0];
                    var allyUnderAttack = team1[1];
                    var enemyHolder = team2[0];

                    // Place enemy holder on Crown Keep at 180s progress (2 minutes from match victory!)
                    readCtx.Castle.Active = true;
                    readCtx.Castle.Controller = enemyHolder.Id;
                    readCtx.Castle.Claimant = enemyHolder.Id;
                    readCtx.Castle.Progress = 180.0;
                    readCtx.Castle.Contested = false;

                    var rPrefix = responder.Tribe.ToString().ToLowerInvariant();
                    responder.Economy!.AddResources(new(4000, 4000, 4000, 4000));
                    GiftTroops(responder.Economy, $"{rPrefix}-infantry", 55);
                    GiftTroops(responder.Economy, $"{rPrefix}-wagon", 3);

                    // Simultaneously put allyUnderAttack's village under siege by enemy2 so ReinforceAlly would compete!
                    var e2 = team2[2];
                    var e2Prefix = e2.Tribe.ToString().ToLowerInvariant();
                    GiftTroops(e2.Economy!, $"{e2Prefix}-infantry", 40);
                    var siegeAllyDisp = disp.DispatchArmy(e2.Id, e2.Economy!.Village.Id, new Dictionary<string, int> { [$"{e2Prefix}-infantry"] = 35 }, allyUnderAttack.Economy!.Village.Position, destinationId: allyUnderAttack.Economy.Village.Id);
                    Check(siegeAllyDisp.Accepted, "Enemy dispatched against ally village during Crown Keep crisis test");

                    // Dispatch a responder field army right next to allyUnderAttack so ReinforceAlly is much closer than Crown Keep
                    var respDisp = disp.DispatchArmy(responder.Id, responder.Economy.Village.Id, new Dictionary<string, int> { [$"{rPrefix}-infantry"] = 45, [$"{rPrefix}-wagon"] = 1 }, allyUnderAttack.Economy.Village.Position);
                    Check(respDisp.Accepted && respDisp.EntityId is not null, "Responder field army spawned near ally");
                    var respArmy = readCtx.Armies.First(a => a.Id == respDisp.EntityId!.Value);
                    respArmy.Relocate(new Position(allyUnderAttack.Economy.Village.Position.X + 40, allyUnderAttack.Economy.Village.Position.Y));
                    respArmy.Order = "Idle";

                    cache.Invalidate();
                    cache.EnsureFresh(readCtx);
                    var bbResp = new BotBlackboard(responder.Id);
                    var respCtx = new BotTurnContext(arena, world, readCtx, arena, responder, BotDifficulty.Hard, arena.ElapsedSeconds, cache, bbResp);
                    var crisisPlan = new StrategicDirector().Evaluate(in respCtx, cache, bbResp);
                    Check(crisisPlan.Stance == StrategicStance.CastleContest && crisisPlan.CastleWeight >= 0.99,
                        $"StrategicDirector enters top-priority CastleContest during enemy Crown Keep crisis (Stance={crisisPlan.Stance}, CastleW={crisisPlan.CastleWeight:0.00})");

                    mil.Act(in respCtx, cache, bbResp, in crisisPlan, disp, new HashSet<Guid>());
                    Check(bbResp.ArmyAssignments.TryGetValue(respArmy.Id, out var assignedCrisis) && assignedCrisis.Kind == MilitaryTaskKind.CastleContest,
                        $"Responder army overrides nearby ally siege and sprints straight to contest Crown Keep (Assigned={assignedCrisis?.Kind})");

                    // Test L: Multi-village post-conquest aggression (0-Governor field army & 0-Governor conquered 2nd village NEVER locked out by Village 1's Governor!)
                    {
                        var multiBot = team2[1];
                        var conqueredProv = team2[3].Economy!;
                        var lastEnemy = team1[2].Economy!;

                        // Transfer a 2nd village to multiBot (simulating conquest!), clear Castle crisis so focus is village attack
                        readCtx.Castle.Active = false;
                        conqueredProv.ChangeOwner(multiBot.Id, null);
                        conqueredProv.AddResources(new(5000, 5000, 5000, 8000));
                        var v1Prefix = multiBot.Economy!.Village.Tribe.ToString().ToLowerInvariant();
                        var v2Prefix = conqueredProv.Village.Tribe.ToString().ToLowerInvariant();

                        // Village 1 has 1 Governor (triggering Conquest task), while conquered Village 2 has 0 Governors + 75 combat troops!
                        GiftTroops(multiBot.Economy, $"{v1Prefix}-governor", 1);
                        GiftTroops(conqueredProv, $"{v2Prefix}-infantry", 75);
                        GiftTroops(conqueredProv, $"{v2Prefix}-wagon", 4);
                        lastEnemy.ReplaceGarrison([]);
                        lastEnemy.RaidedUntil = arena.ElapsedSeconds + 60.0; // Publicly visible smoke so Fair Fog-of-War sees vulnerable target

                        cache.Invalidate();
                        cache.EnsureFresh(readCtx);
                        var bbMulti = new BotBlackboard(multiBot.Id);
                        var multiCtx = new BotTurnContext(arena, world, readCtx, arena, multiBot, BotDifficulty.Hard, arena.ElapsedSeconds, cache, bbMulti);
                        var pushPlan = new StrategicPlan(StrategicStance.AllInSiege, 0.35, 0.95, 0.05, 0.0, 0.95, null, arena.ElapsedSeconds);
                        mil.Act(in multiCtx, cache, bbMulti, in pushPlan, disp, new HashSet<Guid>());

                        var v2Armies = readCtx.Armies.Where(a => a.OwnerId == multiBot.Id && a.HomeVillageId == conqueredProv.Village.Id).ToArray();
                        var dispatchedFromV2 = v2Armies.Any(a => a.Order == "Approaching");
                        Check(dispatchedFromV2,
                            $"Conquered 2nd village (0 Governors) actively dispatches attacks even when Village 1 holds a Governor (v2Armies={string.Join(",", v2Armies.Select(a => a.Order))})");
                    }
                }
            }
        }

        // 5. Fair Hard UtilityV2 (1.0x) + Full 8-Bot Fair Fog-of-War Benchmark
        {
            // Verify standard room runs UtilityV2 Hard bots with fair 1.0x economy (no 2x cheat)
            var stdSettings = new RoomSettings(Capacity: 8, DurationMinutes: 30, ShieldMinutes: 5, ResourceSpeed: 2, BotCount: 7, BotDifficulty: BotDifficulty.Hard);
            var stdRoom = new GameRoom(Guid.NewGuid(), "Player1", TribeType.Romans, "FairCheck", stdSettings, DateTimeOffset.UtcNow);
            stdRoom.SetReady(stdRoom.HostId, true);
            stdRoom.Start(stdRoom.HostId, _ => true);

            var stdBots = stdRoom.Players.Values.Where(p => p.IsBot).ToArray();
            Check(stdBots.Length == 7, "Standard room spawned 7 Hard bots");
            Check(stdBots.All(b => Math.Abs(b.Economy!.BotResourceMultiplier - 1.0) < 0.001),
                "Hard UtilityV2 bots run 100% fair (BotResourceMultiplier == 1.0, zero 2x resource cheat)");

            // 2-match 8-bot Fair Fog-of-War Hard UtilityV2 @20x stress & performance series
            long totalScore = 0;
            int totalKills = 0, totalRetreats = 0, totalRelocs = 0, crownWins = 0;
            double totalCastle = 0;
            var maxAvgTickMs = 0.0;

            for (var match = 1; match <= 2; match++)
            {
                var spectatorId = Guid.NewGuid();
                var settings = new RoomSettings(Capacity: 8, DurationMinutes: 30, ShieldMinutes: 5, ResourceSpeed: 2, BotCount: 8, BotDifficulty: BotDifficulty.Hard, CastleUnlockMinutes: 12);
                var room = GameRoom.CreateBotMatch($"Sprint4 Fair Fog Match #{match}", settings, DateTimeOffset.UtcNow, speedMultiplier: 20);
                room.JoinSpectator(spectatorId, "Benchmark");

                var sw = Stopwatch.StartNew();
                const int ticks = 300; // 300 * 0.25s * 20x = 1500s (25 minutes of match time)
                var ranTicks = 0;
                for (var i = 0; i < ticks && room.Status == RoomStatus.Running; i++)
                {
                    room.Advance(0.25);
                    ranTicks++;
                }
                sw.Stop();

                var avgSingleStepMs = (sw.Elapsed.TotalMilliseconds / Math.Max(1, ranTicks)) / 20.0;
                if (avgSingleStepMs > maxAvgTickMs) maxAvgTickMs = avgSingleStepMs;

                var bots = room.Players.Values.Where(p => p.IsBot).ToArray();
                var snap = room.Snapshot(spectatorId, _ => true);
                var rankings = snap.World!.Warfare.Rankings;
                var score = rankings.Sum(r => r.Score);
                var kills = rankings.Sum(r => r.Kills);
                var castle = rankings.Sum(r => r.CastleSeconds);
                var retreats = bots.Sum(b => room.BotOrchestrator.GetOrCreateBlackboard(b.Id).TacticalRetreatsCount);
                var relocs = bots.Sum(b => room.BotOrchestrator.GetOrCreateBlackboard(b.Id).RelocationsCount);

                if (room.EndReason == "CrownKeep" && room.Result is { WinnerIds.Length: > 0 })
                    crownWins++;

                totalScore += score;
                totalKills += kills;
                totalCastle += castle;
                totalRetreats += retreats;
                totalRelocs += relocs;

                Check(room.Status is RoomStatus.Running or RoomStatus.Finished, $"Sprint 4 8-Bot Match #{match} ran cleanly without faulting");
                Console.WriteLine(
                    $"  [Sprint4 Match #{match} 8-Bot Fair Fog-of-War Hard @20x, {room.ElapsedSeconds:0}s | Status={room.Status} ({room.EndReason ?? "Running"})] " +
                    $"Score={score}, Kills={kills}, CastleSec={castle:0}, Retreats={retreats}, Relocs={relocs} | AvgSingleTick={avgSingleStepMs:0.00}ms");
            }

            Console.WriteLine(
                $"  [Sprint4 2-Match Series Totals] Score={totalScore}, Kills={totalKills}, CastleSec={totalCastle:0}, Retreats={totalRetreats}, Relocs={totalRelocs}, CrownWins={crownWins}");

            Check(totalScore > 10000 && totalKills > 100, $"Fair Fog-of-War UtilityV2 drives active full matches (Score={totalScore}, Kills={totalKills})");
            Check(maxAvgTickMs < 3.0, $"Single-tick latency stays well below 3.0ms ({maxAvgTickMs:0.00}ms)");
        }

        return checks;
    }
}
