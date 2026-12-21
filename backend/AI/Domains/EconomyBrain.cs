using Warzone;
using Warzone.AI.Adapters;
using Warzone.AI.Core;
using Warzone.AI.Perception;
using Warzone.AI.Profiles;
using Warzone.AI.Spatial;

namespace Warzone.AI.Domains;

internal enum MatchStage
{
    Foundation,
    Expansion,
    CastlePrep,
    Finale
}

internal enum WheatBudgetState
{
    Healthy,
    Tight,
    Crisis
}

/// <summary>
/// Utility-based economy, tech progression, auto-queue, market swap, and oasis upgrade brain.
/// Operates exclusively via zero-allocation VillageEconomy and WorldIntelCache reads (no Snapshot() calls).
/// </summary>
internal sealed class EconomyBrain
{
    private (Building Item, double Score)[] buildingCandidateBuffer = new (Building, double)[16];

    public void Act(
        in BotTurnContext context,
        WorldIntelCache cache,
        BotBlackboard blackboard,
        in StrategicPlan plan,
        in DifficultyProfile diffProfile,
        in BotPersonalityProfile persProfile,
        in CounterCompositionHint counterHint,
        BotCommandDispatcher dispatcher)
    {
        var world = context.ReadContext;
        var actorId = context.Player.Id;
        var stage = ResolveMatchStage(world);

        foreach (var village in world.Villages.Values)
        {
            if (village.Ruined || village.Village.OwnerId != actorId) continue;
            var tribeProfile = TribeStrategyProfile.For(village.Village.Tribe);
            ManageVillage(village, actorId, in persProfile, in diffProfile, in tribeProfile, in counterHint, stage, in plan, world, dispatcher, cache, blackboard);
        }

        blackboard.EconomyDecisionCount++;
    }

    public static MatchStage ResolveMatchStage(IWorldReadContext world)
    {
        if (world.Castle.Active || world.RemainingSeconds <= 900.0)
            return MatchStage.Finale;
        if (world.CastleUnlockSeconds - world.ElapsedSeconds <= 180.0)
            return MatchStage.CastlePrep;
        if (world.ElapsedSeconds < 600.0)
            return MatchStage.Foundation;
        return MatchStage.Expansion;
    }

    private void ManageVillage(
        VillageEconomy village,
        Guid actorId,
        in BotPersonalityProfile persProfile,
        in DifficultyProfile diffProfile,
        in TribeStrategyProfile tribeProfile,
        in CounterCompositionHint counterHint,
        MatchStage stage,
        in StrategicPlan plan,
        IWorldReadContext world,
        BotCommandDispatcher dispatcher,
        WorldIntelCache cache,
        BotBlackboard blackboard)
    {
        var elapsed = world.ElapsedSeconds;
        var resourceSpeed = world.ResourceSpeed;
        var personality = persProfile.BasePersonality;
        var difficulty = diffProfile.Difficulty;
        var garrisonFighters = CountGarrisonFighters(village);

        // 1. Wheat Budget Guard: true net wheat across home + owned oasis wheat income - deployed armies/convoys
        var homeWheatNet = village.NetWheatPerMinute(resourceSpeed);
        var oasisWheatIncome = EstimateOwnedOasisWheatPerMin(village, actorId, world);
        var fieldUpkeep = cache.GetVillageFieldUpkeep(village.Village.Id);
        var effectiveWheatNet = homeWheatNet + oasisWheatIncome - fieldUpkeep;
        var wheatState = EvaluateWheatState(village, homeWheatNet, effectiveWheatNet, tribeProfile.WheatCautionMultiplier, out var runwayMinutes);

        var vid = village.Village.Id;
        var persistentDeficit = wheatState == WheatBudgetState.Crisis || (village.FoodShortage && homeWheatNet < -10.0) || (homeWheatNet < -15.0 && village.Resources.Wheat < 300);
        if (persistentDeficit)
        {
            if (blackboard.GetWheatDeficitSince(vid) < 0)
                blackboard.VillageWheatDeficitSince[vid] = elapsed;
            if (wheatState == WheatBudgetState.Crisis)
                CancelOwnMarketOffers(village, actorId, world, dispatcher, cancelAll: true);
        }
        else
        {
            blackboard.VillageWheatDeficitSince[vid] = -1;
            CancelOwnMarketOffers(village, actorId, world, dispatcher, cancelAll: false);
        }

        // Relieve shortages before upgrades, training or shipments consume the surplus.
        var canTrade = !village.Besieged && !village.Relocating && village.BuildingLevel(BuildingType.Market) >= 1;
        if (canTrade && elapsed >= blackboard.GetNextMarketSwapAt(vid))
        {
            if (wheatState == WheatBudgetState.Crisis)
            {
                if (village.Resources.Wheat < 400 || runwayMinutes < 1.2)
                    TryEmergencyWheatSwap(village, actorId, dispatcher, elapsed, blackboard);
            }
            else
                TryOverflowMarketSwap(village, actorId, world, dispatcher, elapsed, blackboard, wheatState, urgentOnly: true);

            if (blackboard.GetNextMarketSwapAt(vid) > elapsed)
            {
                homeWheatNet = village.NetWheatPerMinute(resourceSpeed);
                effectiveWheatNet = homeWheatNet + oasisWheatIncome - fieldUpkeep;
                wheatState = EvaluateWheatState(village, homeWheatNet, effectiveWheatNet, tribeProfile.WheatCautionMultiplier, out runwayMinutes);
            }
        }

        // 3. AutoQueue balancing (combat lanes + Counter-Composition + Tribe identity)
        ManageAutoQueue(village, actorId, in persProfile, in diffProfile, in tribeProfile, in counterHint, wheatState, effectiveWheatNet, dispatcher);

        // 3.5. Conquest Governor Priority: once MainHall >= 5, train up to 2-3 Governors BEFORE building passes drain all resources,
        // ONLY when the village already has a real defensive garrison (>= 25 fighters) and native logistics (>= 2 wagons) regardless of stage!
        var totalWagonsNow = GetNativeRoleAvailable(village, UnitRole.Wagon) + village.ReservedTradeWagons;
        if (wheatState != WheatBudgetState.Crisis && village.BuildingLevel(BuildingType.MainHall) >= 5
            && !village.HasJobInLane("MainHall")
            && garrisonFighters >= 25 && totalWagonsNow >= 2)
        {
            var maxGovs = difficulty == BotDifficulty.Hard || persProfile.Archetype == BotArchetype.Conqueror ? 3 : 2;
            if (GetRoleAvailable(village, UnitRole.Governor) < maxGovs
                && FindTrainingByRole(village, UnitRole.Governor) is { } govTraining
                && village.IsUnlocked(govTraining))
            {
                var govCost = village.GetTrainingCost(govTraining, 1);
                if (village.Resources.Covers(govCost) && village.Resources.Wheat >= govCost.Wheat + 150)
                    dispatcher.Train(actorId, govTraining.QueueId, 1);
            }
        }

        // 4. Utility-scored Building & Unit-Tier upgrades (strictly skipped for buildings while Besieged)
        var maxUpgradePasses = diffProfile.MaxUpgradePassesPerTurn;
        var threat = EvaluateHomeThreat(village, actorId, world, cache);
        for (var pass = 0; pass < maxUpgradePasses; pass++)
        {
            var upgraded = TryBestBuildingUpgrade(village, actorId, in persProfile, in diffProfile, in tribeProfile, in counterHint, stage, in plan, wheatState, garrisonFighters, threat, dispatcher, blackboard, elapsed);
            if (!upgraded)
                upgraded = TryBestUnitTierUpgrade(village, actorId, in persProfile, in diffProfile, in tribeProfile, in counterHint, wheatState, garrisonFighters, dispatcher);
            if (!upgraded) break;
        }

        // 5. Specialist & support unit training (Wagons, Scouts, Siege, Governor) + surplus combat batch
        ManageSpecialistAndBatchTraining(village, actorId, in persProfile, in diffProfile, in tribeProfile, in counterHint, stage, in plan, wheatState, effectiveWheatNet, garrisonFighters, world, dispatcher, cache);

        // 5.5. Inter-village bootstrap & allied resource shipments (BEFORE market swaps so surplus fuels sister/allied villages)
        if (wheatState != WheatBudgetState.Crisis && !village.Besieged && !village.Relocating
            && elapsed >= blackboard.GetNextShipmentAt(vid))
        {
            TryInterVillageAndAlliedShipments(village, actorId, wheatState, world, dispatcher, cache, blackboard);
        }

        // 6. Disciplined Cooperative Market: accept favorable safe offers, post fair 1:1-1.25:1 offers, then overflow 2:1 swap
        if (wheatState != WheatBudgetState.Crisis && !village.Besieged && !village.Relocating
            && elapsed >= blackboard.GetNextMarketSwapAt(vid) && village.BuildingLevel(BuildingType.Market) >= 1)
        {
            TryOverflowMarketSwap(village, actorId, world, dispatcher, elapsed, blackboard, wheatState, urgentOnly: false);
        }

        // 7. Smart Oasis logistics (pause convoys on camped corridors, trigger collection when safe & full) + upgrades
        if (!village.Besieged && !village.Relocating)
        {
            ManageOwnedOasisLogistics(village, actorId, world, dispatcher);
            if (wheatState == WheatBudgetState.Healthy && elapsed >= blackboard.GetNextOasisUpgradeAt(vid))
                TryUpgradeOwnedOasis(village, actorId, personality, difficulty, world, dispatcher, cache, blackboard);
        }

        // 8. Last-resort sustained-starvation disband (only after >= 20s continuous real FoodShortage or chronic wheat collapse)
        var deficitSince = blackboard.GetWheatDeficitSince(vid);
        if ((wheatState == WheatBudgetState.Crisis || (village.FoodShortage && homeWheatNet < -10.0))
            && !village.Besieged
            && Math.Min(effectiveWheatNet, homeWheatNet) < -10.0 && garrisonFighters >= 50
            && deficitSince >= 0 && elapsed - deficitSince >= 20.0)
        {
            TrySustainedStarvationTrim(village, actorId, Math.Min(effectiveWheatNet, homeWheatNet), garrisonFighters, dispatcher, blackboard);
        }
    }

    internal static double EstimateOwnedOasisWheatPerMin(VillageEconomy village, Guid actorId, IWorldReadContext world)
    {
        // Only count oasis wheat if this village actually owns native wagons capable of collecting oases!
        if (GetNativeRoleAvailable(village, UnitRole.Wagon) + village.ReservedTradeWagons <= 0)
            return 0.0;

        var income = 0.0;
        var oases = world.Oases;
        var elapsed = world.ElapsedSeconds;
        for (var i = 0; i < oases.Count; i++)
        {
            var o = oases[i];
            if (o.OwnerId != actorId || o.VillageId != village.Village.Id || o.BurnedUntil > elapsed || !o.AutoTransport)
                continue;
            // ProductionPerMinute.Wheat already includes resourceSpeed and oasis level multiplier in Oases.cs!
            // Apply conservative 70% delivery factor accounting for convoy travel time.
            income += o.ProductionPerMinute.Wheat * 0.70;
        }
        return income;
    }

    private static WheatBudgetState EvaluateWheatState(VillageEconomy village, double homeWheatNet, double effectiveWheatNet, double cautionMultiplier, out double runwayMinutes)
    {
        var wheat = village.Resources.Wheat;
        runwayMinutes = effectiveWheatNet >= 0.0 ? 999.0 : wheat / Math.Max(1.0, -effectiveWheatNet);

        if ((village.FoodShortage && (effectiveWheatNet < 0.0 || homeWheatNet < 0.0))
            || (effectiveWheatNet < -15.0 && runwayMinutes < 1.5 * cautionMultiplier))
            return WheatBudgetState.Crisis;

        var tightFloor = (long)(Math.Max(500L, village.Capacity / 4) * cautionMultiplier);
        if ((effectiveWheatNet < 20.0 * cautionMultiplier && wheat < tightFloor) || (effectiveWheatNet < 0.0 && runwayMinutes < 4.0 * cautionMultiplier))
            return WheatBudgetState.Tight;

        return WheatBudgetState.Healthy;
    }

    private static NodeThreatSummary EvaluateHomeThreat(VillageEconomy village, Guid actorId, IWorldReadContext world, WorldIntelCache cache)
    {
        var node = cache.ThreatMap.FindNode(village.Village.Id);
        return node is not null
            ? NodeThreatMap.EvaluateNodeThreat(node, actorId, world)
            : new NodeThreatSummary(0, 0, 0);
    }

    private static int CountGarrisonFighters(VillageEconomy village)
    {
        var total = 0;
        foreach (var kv in village.RawGarrison)
        {
            if (kv.Value <= 0) continue;
            if (GameCatalog.Units.TryGetValue(kv.Key, out var def)
                && def.Role is not (UnitRole.Wagon or UnitRole.Governor or UnitRole.Scout))
                total += kv.Value;
        }
        return total;
    }

    private static int GetRoleAvailable(VillageEconomy village, UnitRole role)
    {
        var total = 0;
        foreach (var kv in village.RawGarrison)
        {
            if (kv.Value <= 0) continue;
            if (GameCatalog.Units.TryGetValue(kv.Key, out var def) && def.Role == role)
                total += kv.Value;
        }
        return total;
    }

    private static int GetNativeRoleAvailable(VillageEconomy village, UnitRole role)
    {
        var tribe = village.Village.Tribe;
        var total = 0;
        foreach (var kv in village.RawGarrison)
        {
            if (kv.Value <= 0) continue;
            if (GameCatalog.Units.TryGetValue(kv.Key, out var def) && def.Role == role && def.TribeType == tribe)
                total += kv.Value;
        }
        return total;
    }

    private static int GetNativeWagonAvailable(VillageEconomy village)
    {
        var wagonTraining = FindTrainingByRole(village, UnitRole.Wagon);
        return wagonTraining is not null ? village.RawGarrison.GetValueOrDefault(wagonTraining.Unit.UnitId) : 0;
    }

    private static UnitTraining? FindTrainingByRole(VillageEconomy village, UnitRole role)
    {
        var training = village.Training;
        for (var i = 0; i < training.Count; i++)
            if (training[i].Unit.Role == role) return training[i];
        return null;
    }

    private bool TryBestBuildingUpgrade(
        VillageEconomy village,
        Guid actorId,
        in BotPersonalityProfile persProfile,
        in DifficultyProfile diffProfile,
        in TribeStrategyProfile tribeProfile,
        in CounterCompositionHint counterHint,
        MatchStage stage,
        in StrategicPlan plan,
        WheatBudgetState wheatState,
        int garrisonFighters,
        NodeThreatSummary threat,
        BotCommandDispatcher dispatcher,
        BotBlackboard blackboard,
        double elapsed)
    {
        // Hard guard: never attempt building upgrades while under siege.
        if (village.Besieged || village.Ruined) return false;

        var buildings = village.Village.Buildings;
        var mainHallLevel = village.BuildingLevel(BuildingType.MainHall);
        var res = village.Resources;
        var cap = Math.Max(1.0, village.Capacity);
        var maxFillRatio = Math.Max(Math.Max(res.Wood, res.Iron), Math.Max(res.Stone, res.Wheat)) / cap;
        var wheatReserve = ComputeWheatUpgradeReserve(village, wheatState, garrisonFighters);

        var anyMilitaryCapped =
            village.BuildingLevel(BuildingType.Barracks) >= mainHallLevel
            || village.BuildingLevel(BuildingType.Stable) >= mainHallLevel
            || village.BuildingLevel(BuildingType.Smithy) >= mainHallLevel
            || (mainHallLevel >= 2 && village.BuildingLevel(BuildingType.SiegeWorkshop) >= mainHallLevel);

        if (buildingCandidateBuffer.Length < buildings.Count)
            buildingCandidateBuffer = new (Building, double)[buildings.Count];
        Span<(Building Item, double Score)> candidates = buildingCandidateBuffer.AsSpan(0, buildings.Count);
        var candidateCount = 0;
        Building? damagedCoreRepair = null;

        for (var i = 0; i < buildings.Count; i++)
        {
            var b = buildings[i];
            if (!village.CanUpgrade(b)) continue;
            if (village.GetEffectiveUpgradeCost(b) is not { } cost) continue;

            // Deterministic top priority: immediately repair any damaged core building at Level 0
            if (b.Level == 0 && b.Type is BuildingType.MainHall or BuildingType.Warehouse or BuildingType.Barracks or BuildingType.Stable)
            {
                if (damagedCoreRepair is null || b.Type == BuildingType.MainHall)
                    damagedCoreRepair = b;
            }

            // Preserve wheat floor unless urgently expanding an overflowing Warehouse or repairing a destroyed core building
            var isUrgentWarehouse = b.Type == BuildingType.Warehouse && maxFillRatio >= 0.80;
            if (!isUrgentWarehouse && b.Level > 0 && res.Wheat < cost.Wheat + wheatReserve) continue;

            var score = ScoreBuilding(b, village, mainHallLevel, maxFillRatio, anyMilitaryCapped, in persProfile, in diffProfile, in tribeProfile, in counterHint, stage, in plan, threat, blackboard);
            if (score > 0.01)
                candidates[candidateCount++] = (b, score);
        }

        if (candidateCount == 0 && damagedCoreRepair is null) return false;

        Building chosen;
        if (damagedCoreRepair is not null)
        {
            chosen = damagedCoreRepair;
        }
        else if (!UtilityCurves.TrySelectWeightedTopK(candidates[..candidateCount], diffProfile.BuildingTopK, blackboard.Rng, out chosen!, out _, closenessRatio: diffProfile.TopKClosenessRatio))
        {
            return false;
        }

        if (!dispatcher.Upgrade(actorId, chosen.QueueId).Accepted)
            return false;

        blackboard.LastUpgradedBuilding = chosen.Type;
        blackboard.LastUpgradeAt = elapsed;
        blackboard.ShortTermTechGoal = chosen.Type;
        return true;
    }

    private static double ScoreBuilding(
        Building b,
        VillageEconomy village,
        int mainHallLevel,
        double maxFillRatio,
        bool anyMilitaryCapped,
        in BotPersonalityProfile persProfile,
        in DifficultyProfile diffProfile,
        in TribeStrategyProfile tribeProfile,
        in CounterCompositionHint counterHint,
        MatchStage stage,
        in StrategicPlan plan,
        NodeThreatSummary threat,
        BotBlackboard blackboard)
    {
        var level = b.Level;
        var isHard = diffProfile.Difficulty == BotDifficulty.Hard;

        // Top priority: repair any damaged core building at Level 0 (e.g., conquered province after partial demolition)
        if (level == 0)
        {
            if (b.Type is BuildingType.MainHall or BuildingType.Warehouse or BuildingType.Barracks or BuildingType.Stable)
                return 0.99;
            return 0.78;
        }

        double score;

        switch (b.Type)
        {
            case BuildingType.MainHall:
                var nearProdBreakpoint = level % 5 == 4 ? 0.28 : level % 5 == 3 ? 0.12 : 0.0;
                var capRelief = anyMilitaryCapped ? 0.30 : 0.0;
                score = 0.28 + UtilityCurves.InverseLinear(level, 1, 22) * 0.42 + nearProdBreakpoint + capRelief
                    + tribeProfile.MainHallBonus + persProfile.EconomyBias;
                if (level < 5) score += 0.14;
                if (stage == MatchStage.Foundation) score += 0.08;
                break;

            case BuildingType.Warehouse:
                score = UtilityCurves.Linear(maxFillRatio, 0.55, 0.90) * 0.82
                    + UtilityCurves.InverseLinear(level, 1, 8) * 0.16
                    + persProfile.EconomyBias * 0.5;
                if (maxFillRatio >= 0.85) score = Math.Max(score, 0.95);
                break;

            case BuildingType.Barracks:
                var barracksUnlockBoost = level < 6 ? 0.24 : level < 9 ? 0.14 : 0.03;
                score = UtilityCurves.InverseLinear(level, 1, 15) * 0.52 + barracksUnlockBoost
                    + tribeProfile.BarracksBonus + persProfile.MilitaryBias * 0.6;
                if (diffProfile.EnableCounterComposition && counterHint.NeedAntiCavalry && level < 8) score += 0.12;
                if (!HasUnlockedOffensiveUnit(village) && level < 9) score += 0.08;
                if (stage is MatchStage.CastlePrep or MatchStage.Expansion) score += 0.06;
                if (isHard && level < 10) score += 0.06;
                break;

            case BuildingType.Stable:
                var stableUnlockBoost = level < 6 ? 0.22 : level < 10 ? 0.16 : 0.03;
                score = UtilityCurves.InverseLinear(level, 1, 15) * 0.50 + stableUnlockBoost
                    + tribeProfile.StableBonus + persProfile.RaidBias * 0.5;
                if (!HasUnlockedOffensiveUnit(village) && level < 6) score += 0.14;
                if (stage is MatchStage.CastlePrep or MatchStage.Expansion) score += 0.06;
                if (isHard && level < 10) score += 0.06;
                break;

            case BuildingType.SiegeWorkshop:
                if (mainHallLevel < 2)
                {
                    score = 0.08;
                }
                else
                {
                    var catUnlock = level < 3 ? 0.42 : 0.0;
                    score = UtilityCurves.InverseLinear(level, 1, 12) * 0.34 + catUnlock
                        + tribeProfile.SiegeWorkshopBonus + persProfile.SiegeBias * 0.7;
                    if (diffProfile.EnableCounterComposition && counterHint.NeedHeavySiege) score += 0.16;
                    if (stage is MatchStage.Expansion or MatchStage.Finale) score += 0.12;
                    if (isHard && level < 3) score += 0.10;
                }
                break;

            case BuildingType.Smithy:
                score = UtilityCurves.InverseLinear(level, 1, 14) * 0.48 + 0.12
                    + tribeProfile.SmithyBonus + persProfile.MilitaryBias * 0.5;
                if (stage is MatchStage.Expansion or MatchStage.CastlePrep or MatchStage.Finale) score += 0.16;
                if (isHard && level < 10) score += 0.08;
                break;

            case BuildingType.Hospital:
                var woundedUrgency = UtilityCurves.Diminishing(village.WoundedCount, 25.0) * 0.68;
                score = woundedUrgency + UtilityCurves.InverseLinear(level, 1, 6) * 0.20
                    + tribeProfile.HospitalBonus + persProfile.DefenseBias * 0.5;
                break;

            case BuildingType.Wall:
                var threatUrgency = UtilityCurves.Linear(threat.ThreatRatio, 0.18, 0.72) * 0.50;
                score = threatUrgency + UtilityCurves.InverseLinear(level, 1, 7) * 0.20
                    + tribeProfile.WallBonus + persProfile.DefenseBias * 0.7;
                break;

            case BuildingType.Market:
                score = UtilityCurves.InverseLinear(level, 1, 4) * 0.32 + persProfile.EconomyBias * 0.7;
                break;

            default:
                score = 0.05;
                break;
        }

        score += persProfile.Tactics?.BuildingPriority(b.Type) ?? 0;

        // StrategicDirector alignment: boost the active short-term TechGoal and stance-aligned facilities
        if (plan.TechGoal == b.Type)
            score += 0.14;
        if (b.Type is BuildingType.MainHall or BuildingType.Warehouse or BuildingType.Market)
            score += (plan.EconomyWeight - 0.65) * 0.16;
        else if (b.Type is BuildingType.Barracks or BuildingType.Stable or BuildingType.Smithy)
            score += (plan.MilitaryWeight - 0.65) * 0.16;
        else if (b.Type == BuildingType.SiegeWorkshop)
            score += (plan.SiegeWeight - 0.50) * 0.18;

        // Mild diversity nudge to avoid leveling one non-critical building repeatedly in a row
        if (blackboard.LastUpgradedBuilding == b.Type && b.Type is not (BuildingType.MainHall or BuildingType.Warehouse))
            score *= 0.90;

        return UtilityCurves.Clamp01(score);
    }

    private static bool TryBestUnitTierUpgrade(
        VillageEconomy village,
        Guid actorId,
        in BotPersonalityProfile persProfile,
        in DifficultyProfile diffProfile,
        in TribeStrategyProfile tribeProfile,
        in CounterCompositionHint counterHint,
        WheatBudgetState wheatState,
        int garrisonFighters,
        BotCommandDispatcher dispatcher)
    {
        if (wheatState == WheatBudgetState.Crisis) return false;

        var mainHallLevel = village.BuildingLevel(BuildingType.MainHall);
        if (mainHallLevel < 3) return false;

        var difficulty = diffProfile.Difficulty;
        var maxTier = difficulty == BotDifficulty.Hard ? 10 : difficulty == BotDifficulty.Normal ? 5 : 2;
        var res = village.Resources;
        var cap = village.Capacity;
        if (difficulty != BotDifficulty.Hard && res.Total < cap * 0.85) return false;

        var wheatReserve = ComputeWheatUpgradeReserve(village, wheatState, garrisonFighters);
        UnitTraining? best = null;
        var bestScore = 0.0;

        var trainings = village.Training;
        for (var i = 0; i < trainings.Count; i++)
        {
            var t = trainings[i];
            if (t.Level >= maxTier || !village.CanUpgrade(t)) continue;
            var roleWeight = UnitTierUpgradeUtility(t.Unit.Role, in persProfile, in diffProfile, in tribeProfile, in counterHint);
            if (!t.AutoQueueEnabled && roleWeight < 0.75) continue;
            if (village.GetEffectiveUpgradeCost(t) is not { } cost) continue;
            if (res.Wheat < cost.Wheat + wheatReserve) continue;

            var score = roleWeight * 0.65 + UtilityCurves.InverseLinear(t.Level, 1, maxTier) * 0.35;
            if (score > bestScore)
            {
                bestScore = score;
                best = t;
            }
        }

        if (best is null) return false;
        return dispatcher.Upgrade(actorId, best.QueueId).Accepted;
    }

    private static long ComputeWheatUpgradeReserve(VillageEconomy village, WheatBudgetState wheatState, int garrisonFighters)
    {
        if (wheatState == WheatBudgetState.Crisis) return Math.Max(400L, village.Capacity / 3);
        if (wheatState == WheatBudgetState.Tight) return Math.Max(300L, Math.Min(2000L, garrisonFighters * 3L));
        return garrisonFighters >= 80 ? Math.Clamp(garrisonFighters * 2L, 250L, 2000L) : 100L;
    }

    private static void ManageAutoQueue(
        VillageEconomy village,
        Guid actorId,
        in BotPersonalityProfile persProfile,
        in DifficultyProfile diffProfile,
        in TribeStrategyProfile tribeProfile,
        in CounterCompositionHint counterHint,
        WheatBudgetState wheatState,
        double effectiveWheatNet,
        BotCommandDispatcher dispatcher)
    {
        var difficulty = diffProfile.Difficulty;
        var trainings = village.Training;
        var activeSlots = 0;
        for (var i = 0; i < trainings.Count; i++)
            if (trainings[i].AutoQueueEnabled) activeSlots++;

        // Under WheatCrisis, disable the lowest-value active auto-queue unit to halt wheat hemorrhage
        if (wheatState == WheatBudgetState.Crisis)
        {
            UnitTraining? weakest = null;
            var weakestScore = double.MaxValue;
            for (var i = 0; i < trainings.Count; i++)
            {
                var t = trainings[i];
                if (!t.AutoQueueEnabled) continue;
                var s = CombatRoleUtility(t.Unit.Role, in persProfile, in diffProfile, in tribeProfile, in counterHint);
                if (s < weakestScore) { weakestScore = s; weakest = t; }
            }
            if (weakest is not null)
                dispatcher.SetAutoQueue(actorId, weakest.QueueId, false);
            return;
        }

        // Remove any non-combat units accidentally occupying auto slots
        for (var i = 0; i < trainings.Count; i++)
        {
            var t = trainings[i];
            if (t.AutoQueueEnabled && CombatRoleUtility(t.Unit.Role, in persProfile, in diffProfile, in tribeProfile, in counterHint) <= 0.0)
            {
                if (dispatcher.SetAutoQueue(actorId, t.QueueId, false).Accepted)
                    activeSlots--;
            }
        }

        // Under Tight wheat, keep at most 1 auto slot active so wheat recovers cleanly
        var targetSlots = wheatState == WheatBudgetState.Tight
            ? Math.Min(1, village.AutoSlots)
            : Math.Min(village.AutoSlots, effectiveWheatNet < 40 && difficulty != BotDifficulty.Hard ? 2 : village.AutoSlots);

        if (activeSlots > targetSlots)
        {
            UnitTraining? toDrop = null;
            var minScore = double.MaxValue;
            for (var i = 0; i < trainings.Count; i++)
            {
                var t = trainings[i];
                if (!t.AutoQueueEnabled) continue;
                var s = CombatRoleUtility(t.Unit.Role, in persProfile, in diffProfile, in tribeProfile, in counterHint);
                if (s < minScore) { minScore = s; toDrop = t; }
            }
            if (toDrop is not null)
                dispatcher.SetAutoQueue(actorId, toDrop.QueueId, false);
            return;
        }

        // Pick balanced desired combat slots: best Barracks unit + best Stable unit + complementary Spearman/remaining top roles
        var desiredCount = 0;
        Span<int> desiredIndices = stackalloc int[8];
        var maxDesired = Math.Min(targetSlots, 8);

        int PickBestForFacility(BuildingType facility, Span<int> alreadyPicked, int pickedCount,
            in BotPersonalityProfile pp, in DifficultyProfile dp, in TribeStrategyProfile tp, in CounterCompositionHint ch)
        {
            var bestIdx = -1;
            var bestVal = 0.0;
            for (var i = 0; i < trainings.Count; i++)
            {
                var t = trainings[i];
                if (!village.IsUnlocked(t) || t.Unit.TrainingBuilding != facility) continue;
                if (ContainsIndex(alreadyPicked, pickedCount, i)) continue;
                var s = CombatRoleUtility(t.Unit.Role, in pp, in dp, in tp, in ch);
                if (s > bestVal) { bestVal = s; bestIdx = i; }
            }
            return bestIdx;
        }

        if (desiredCount < maxDesired)
        {
            var idx = PickBestForFacility(BuildingType.Barracks, desiredIndices, desiredCount, in persProfile, in diffProfile, in tribeProfile, in counterHint);
            if (idx >= 0) desiredIndices[desiredCount++] = idx;
        }
        if (desiredCount < maxDesired)
        {
            var idx = PickBestForFacility(BuildingType.Stable, desiredIndices, desiredCount, in persProfile, in diffProfile, in tribeProfile, in counterHint);
            if (idx >= 0) desiredIndices[desiredCount++] = idx;
        }
        // Include Spearman as anti-cavalry anchor once unlocked (prioritized even more when NeedAntiCavalry!)
        if (desiredCount < maxDesired)
        {
            for (var i = 0; i < trainings.Count; i++)
            {
                if (trainings[i].Unit.Role == UnitRole.Spearman && village.IsUnlocked(trainings[i])
                    && !ContainsIndex(desiredIndices, desiredCount, i))
                {
                    desiredIndices[desiredCount++] = i;
                    break;
                }
            }
        }
        // Fill remaining slots with highest remaining combat utility
        while (desiredCount < maxDesired)
        {
            var bestIdx = -1;
            var bestVal = 0.0;
            for (var i = 0; i < trainings.Count; i++)
            {
                var t = trainings[i];
                if (!village.IsUnlocked(t) || ContainsIndex(desiredIndices, desiredCount, i)) continue;
                var s = CombatRoleUtility(t.Unit.Role, in persProfile, in diffProfile, in tribeProfile, in counterHint);
                if (s > bestVal && (difficulty == BotDifficulty.Easy || s >= 0.72))
                {
                    bestVal = s;
                    bestIdx = i;
                }
            }
            if (bestIdx < 0) break;
            desiredIndices[desiredCount++] = bestIdx;
        }

        // Enable missing desired slots, swapping out obsolete ones if full
        var maxSwaps = difficulty == BotDifficulty.Hard ? 4 : 1;
        for (var step = 0; step < maxSwaps; step++)
        {
            var missingIdx = -1;
            for (var d = 0; d < desiredCount; d++)
            {
                if (!trainings[desiredIndices[d]].AutoQueueEnabled) { missingIdx = desiredIndices[d]; break; }
            }
            if (missingIdx < 0) break;

            if (activeSlots < village.AutoSlots)
            {
                if (dispatcher.SetAutoQueue(actorId, trainings[missingIdx].QueueId, true).Accepted)
                    activeSlots++;
                else break;
            }
            else
            {
                var obsoleteIdx = -1;
                var lowestVal = double.MaxValue;
                for (var i = 0; i < trainings.Count; i++)
                {
                    if (!trainings[i].AutoQueueEnabled || ContainsIndex(desiredIndices, desiredCount, i)) continue;
                    var s = CombatRoleUtility(trainings[i].Unit.Role, in persProfile, in diffProfile, in tribeProfile, in counterHint);
                    if (s < lowestVal) { lowestVal = s; obsoleteIdx = i; }
                }
                if (obsoleteIdx < 0) break;
                if (dispatcher.SetAutoQueue(actorId, trainings[obsoleteIdx].QueueId, false).Accepted)
                    activeSlots--;
                else break;
            }
        }
    }

    private static bool HasUnlockedOffensiveUnit(VillageEconomy village)
    {
        var trainings = village.Training;
        for (var i = 0; i < trainings.Count; i++)
        {
            var t = trainings[i];
            if (!village.IsUnlocked(t)) continue;
            var def = t.Unit;
            if (def.Role is UnitRole.Wagon or UnitRole.Governor or UnitRole.Scout or UnitRole.Ram or UnitRole.Catapult) continue;
            if (!CombatEstimator.IsDefensiveSpecialist(def)) return true;
        }
        return false;
    }

    private static bool ContainsIndex(ReadOnlySpan<int> span, int count, int value)
    {
        for (var i = 0; i < count; i++)
            if (span[i] == value) return true;
        return false;
    }

    internal static double CombatRoleUtility(
        UnitRole role,
        in BotPersonalityProfile persProfile,
        in DifficultyProfile diffProfile,
        in TribeStrategyProfile tribeProfile,
        in CounterCompositionHint counterHint)
    {
        var baseScore = (role, persProfile.BasePersonality) switch
        {
            (UnitRole.HeavyCavalry, _) => 0.95,
            (UnitRole.Swordsman, BotPersonality.Aggressive) => 0.92,
            (UnitRole.Cavalry, BotPersonality.Aggressive) => 0.90,
            (UnitRole.Spearman, BotPersonality.Defensive) => 0.90,
            (UnitRole.Swordsman, _) => 0.86,
            (UnitRole.Cavalry, _) => 0.84,
            (UnitRole.Spearman, _) => 0.80,
            (UnitRole.LightCavalry, _) => 0.76,
            (UnitRole.Infantry, _) => 0.58,
            _ => 0.0
        };
        if (baseScore <= 0.0) return 0.0;

        // Tribe strategic bonuses
        baseScore += role switch
        {
            UnitRole.Cavalry or UnitRole.LightCavalry or UnitRole.HeavyCavalry => tribeProfile.CavalryRoleBonus,
            UnitRole.Spearman => tribeProfile.SpearmanRoleBonus,
            UnitRole.Swordsman => tribeProfile.SwordsmanRoleBonus,
            _ => 0.0
        };

        // Counter-Composition adaptation from EnemyModelMemory
        if (diffProfile.EnableCounterComposition)
        {
            if (counterHint.NeedAntiCavalry && role == UnitRole.Spearman)
                baseScore += 0.22;
            if (counterHint.NeedAntiInfantry && role is UnitRole.Swordsman or UnitRole.HeavyCavalry)
                baseScore += 0.08;
        }

        return Math.Min(1.25, baseScore);
    }

    internal static double UnitTierUpgradeUtility(
        UnitRole role,
        in BotPersonalityProfile persProfile,
        in DifficultyProfile diffProfile,
        in TribeStrategyProfile tribeProfile,
        in CounterCompositionHint counterHint)
    {
        if (role == UnitRole.Catapult)
        {
            var score = 0.66 + tribeProfile.CatapultRoleBonus + persProfile.SiegeBias * 0.40;
            if (diffProfile.EnableCounterComposition && counterHint.NeedHeavySiege)
                score += 0.18;
            return Math.Min(1.25, score);
        }

        if (role == UnitRole.Ram)
        {
            var score = 0.62 + persProfile.SiegeBias * 0.35;
            if (diffProfile.EnableCounterComposition && counterHint.NeedHeavySiege)
                score += 0.12;
            return Math.Min(1.25, score);
        }

        return CombatRoleUtility(role, in persProfile, in diffProfile, in tribeProfile, in counterHint);
    }

    private static void ManageSpecialistAndBatchTraining(
        VillageEconomy village,
        Guid actorId,
        in BotPersonalityProfile persProfile,
        in DifficultyProfile diffProfile,
        in TribeStrategyProfile tribeProfile,
        in CounterCompositionHint counterHint,
        MatchStage stage,
        in StrategicPlan plan,
        WheatBudgetState wheatState,
        double effectiveWheatNet,
        int garrisonFighters,
        IWorldReadContext world,
        BotCommandDispatcher dispatcher,
        WorldIntelCache cache)
    {
        var difficulty = diffProfile.Difficulty;
        var personality = persProfile.BasePersonality;
        var isHard = difficulty == BotDifficulty.Hard;
        var laneCap = isHard ? 3 : 1;
        var activeArmies = cache.GetOwnerActiveArmyCount(actorId);
        // Scale wagon target to cover owned oases, active field supply, and automatic loot-pickup convoys
        var lootOrWaitingArmies = 0;
        var allArmies = world.Armies;
        for (var i = 0; i < allArmies.Count; i++)
        {
            var a = allArmies[i];
            if (a.OwnerId == actorId && a.SupplyVillageId == village.Village.Id
                && (a.Loot.Total >= 1500 || a.SupplyStatus == "Waiting for wagons"))
                lootOrWaitingArmies++;
        }
        var desiredWagons = Math.Clamp(3 + village.OwnedOases * 2 + activeArmies + lootOrWaitingArmies, 3, isHard ? 14 : 9);
        var wheatCaution = tribeProfile.WheatCautionMultiplier;

        bool TryTrainRole(UnitRole role, int qty, bool bypassWheatGuard = false)
        {
            var training = FindTrainingByRole(village, role);
            if (training is null || !village.IsUnlocked(training)) return false;
            var lane = training.Unit.TrainingBuilding.ToString();
            if (village.JobCountInLane(lane) >= laneCap) return false;

            var cost = village.GetTrainingCost(training, qty);
            if (!village.Resources.Covers(cost)) return false;

            if (!bypassWheatGuard)
            {
                var addedUpkeep = qty * training.Unit.Stats.WheatUpkeep;
                var minNet = village.Resources.Wheat > village.Capacity / 2 ? -10.0 : 5.0 * wheatCaution;
                if (effectiveWheatNet - addedUpkeep < minNet) return false;
                var reserve = (long)((wheatState == WheatBudgetState.Tight ? 350L : 120L) * wheatCaution);
                if (village.Resources.Wheat < cost.Wheat + reserve) return false;
            }

            return dispatcher.Train(actorId, training.QueueId, qty).Accepted;
        }

        // 1. Supply Wagons (must count NATIVE tribe wagons because oasis/trade/supply logistics require native wagons!)
        var totalWagons = GetNativeRoleAvailable(village, UnitRole.Wagon) + village.ReservedTradeWagons;
        if (totalWagons < desiredWagons)
            TryTrainRole(UnitRole.Wagon, Math.Min(2, desiredWagons - totalWagons), bypassWheatGuard: true);

        if (wheatState == WheatBudgetState.Crisis) return;

        // 2. Scouts (maintain 2-5 scouts for real Fog-of-War reconnaissance!)
        var targetScouts = isHard ? 5 : difficulty == BotDifficulty.Normal ? 3 : 1;
        if (targetScouts > 0 && (isHard || world.ElapsedSeconds >= 25.0) && GetRoleAvailable(village, UnitRole.Scout) < targetScouts)
            TryTrainRole(UnitRole.Scout, Math.Min(2, targetScouts - GetRoleAvailable(village, UnitRole.Scout)));

        if (wheatState == WheatBudgetState.Tight) return;

        // 3. Governor for conquest: strictly require a defensive garrison (>= 25) and logistics (>= 2 wagons) regardless of match stage
        var maxGovernors = isHard || persProfile.Archetype == BotArchetype.Conqueror ? 3 : 2;
        if (maxGovernors > 0 && village.BuildingLevel(BuildingType.MainHall) >= 5
            && garrisonFighters >= 25 && totalWagons >= 2
            && GetRoleAvailable(village, UnitRole.Governor) < maxGovernors)
        {
            TryTrainRole(UnitRole.Governor, 1);
        }

        // 4. Siege engines (Catapult & Ram) — capped cleanly (never auto-queued endlessly)
        var heavySiegeBoost = diffProfile.EnableCounterComposition && counterHint.NeedHeavySiege ? 2 : 0;
        var maxCatapults = (isHard ? 4 : personality == BotPersonality.Aggressive ? 3 : 2) + heavySiegeBoost;
        var maxRams = (isHard ? 3 : 2) + heavySiegeBoost;
        if (garrisonFighters >= 20 || stage != MatchStage.Foundation)
        {
            if (village.BuildingLevel(BuildingType.SiegeWorkshop) >= 3 && GetRoleAvailable(village, UnitRole.Catapult) < maxCatapults)
                TryTrainRole(UnitRole.Catapult, 1);
            else if (GetRoleAvailable(village, UnitRole.Ram) < maxRams)
                TryTrainRole(UnitRole.Ram, 1);
        }

        // 5. Direct surplus combat batches on Hard or high-intensity stances while respecting Wheat Budget Guard
        var highIntensityStance = plan.Stance is StrategicStance.CastlePrep or StrategicStance.CastleContest or StrategicStance.AllInSiege or StrategicStance.Defend or StrategicStance.Harass;
        var hasAbundantWheatStock = !village.FoodShortage && village.Resources.Wheat >= village.Capacity * 0.42;
        if ((isHard || highIntensityStance || stage is MatchStage.CastlePrep or MatchStage.Finale)
            && (effectiveWheatNet > 10.0 || (hasAbundantWheatStock && effectiveWheatNet > -25.0)))
        {
            var mainLvl = village.BuildingLevel(BuildingType.MainHall);
            var saveReserve = mainLvl < 5 ? 160L : 40L;
            var batchPasses = isHard || plan.MilitaryWeight >= 0.85 ? 2 : 1;
            for (var p = 0; p < batchPasses; p++)
            {
                TryTrainBestInFacility(village, actorId, BuildingType.Barracks, in persProfile, in diffProfile, in tribeProfile, in counterHint, effectiveWheatNet, hasAbundantWheatStock, saveReserve, dispatcher);
                TryTrainBestInFacility(village, actorId, BuildingType.Stable, in persProfile, in diffProfile, in tribeProfile, in counterHint, effectiveWheatNet, hasAbundantWheatStock, saveReserve, dispatcher);
            }
        }
    }

    private static void TryTrainBestInFacility(
        VillageEconomy village,
        Guid actorId,
        BuildingType facility,
        in BotPersonalityProfile persProfile,
        in DifficultyProfile diffProfile,
        in TribeStrategyProfile tribeProfile,
        in CounterCompositionHint counterHint,
        double effectiveWheatNet,
        bool hasAbundantWheatStock,
        long materialReserve,
        BotCommandDispatcher dispatcher)
    {
        var lane = facility.ToString();
        if (village.JobCountInLane(lane) >= 3) return;

        UnitTraining? best = null;
        var bestScore = 0.0;
        var trainings = village.Training;
        for (var i = 0; i < trainings.Count; i++)
        {
            var t = trainings[i];
            if (!village.IsUnlocked(t) || t.Unit.TrainingBuilding != facility) continue;
            var s = CombatRoleUtility(t.Unit.Role, in persProfile, in diffProfile, in tribeProfile, in counterHint);
            if (s > bestScore) { bestScore = s; best = t; }
        }
        if (best is null) return;

        var qty = Math.Max(1, best.BatchSize);
        var minWheatNet = hasAbundantWheatStock ? -25.0 : 5.0 * tribeProfile.WheatCautionMultiplier;
        if (effectiveWheatNet - qty * best.Unit.Stats.WheatUpkeep < minWheatNet) return;

        var cost = village.GetTrainingCost(best, qty);
        var res = village.Resources;
        if (res.Wood < cost.Wood + materialReserve || res.Iron < cost.Iron + materialReserve
            || res.Stone < cost.Stone + materialReserve || res.Wheat < cost.Wheat + (long)(120L * tribeProfile.WheatCautionMultiplier))
            return;

        dispatcher.Train(actorId, best.QueueId, qty);
    }

    private static void TryEmergencyWheatSwap(
        VillageEconomy village,
        Guid actorId,
        BotCommandDispatcher dispatcher,
        double elapsed,
        BotBlackboard blackboard)
    {
        var res = village.Resources;
        var room = Math.Max(0L, village.Capacity - res.Wheat);
        if (room < 40) return;

        var targetGain = Math.Min(room, Math.Max(300L, village.Capacity / 4) - res.Wheat);
        if (targetGain < 40) return;

        // Pick largest non-wheat surplus resource
        var bestType = ResourceType.Wood;
        var bestVal = res.Wood;
        if (res.Iron > bestVal) { bestType = ResourceType.Iron; bestVal = res.Iron; }
        if (res.Stone > bestVal) { bestType = ResourceType.Stone; bestVal = res.Stone; }

        var keep = res.Wheat < 150 ? 60L : 250L;
        var gain = Math.Min(targetGain, (bestVal - keep) / 2);
        if (gain < 30) return;

        if (dispatcher.SwapMarket(actorId, village.Village.Id, bestType, ResourceType.Wheat, gain).Accepted)
        {
            blackboard.VillageNextMarketSwapAt[village.Village.Id] = elapsed + 8.0;
        }
    }

    private static void CancelOwnMarketOffers(
        VillageEconomy village,
        Guid actorId,
        IWorldReadContext world,
        BotCommandDispatcher dispatcher,
        bool cancelAll)
    {
        var offers = world.MarketOffers;
        var elapsed = world.ElapsedSeconds;
        var vid = village.Village.Id;
        for (var i = 0; i < offers.Count; i++)
        {
            var offer = offers[i];
            if (offer.OwnerId != actorId || offer.VillageId != vid) continue;
            if (cancelAll || elapsed - offer.CreatedAt >= 90.0)
            {
                dispatcher.CancelMarketOffer(actorId, offer.Id);
                return;
            }
        }
    }

    private static bool IsCorridorCamped(Guid actorId, Position a, Position b, IWorldReadContext world)
    {
        var armies = world.Armies;
        for (var i = 0; i < armies.Count; i++)
        {
            var enemy = armies[i];
            if (enemy.Routing || enemy.CampRadius is null || world.AreAllied(actorId, enemy.OwnerId)) continue;
            if (PointToSegmentDistance(enemy.Position, a, b) <= enemy.CampRadius.Value + 55.0)
                return true;
        }
        return false;
    }

    private static bool HasActiveShipmentBetween(Guid sourceVillageId, Guid destVillageId, IWorldReadContext world)
    {
        var convoys = world.Convoys;
        for (var i = 0; i < convoys.Count; i++)
        {
            var c = convoys[i];
            if (c.Kind == ConvoyKind.Shipment && !c.Returning
                && c.SourceVillageId == sourceVillageId && c.TargetVillageId == destVillageId)
                return true;
        }
        return false;
    }

    private static int CountOwnActiveTradeConvoys(Guid actorId, IWorldReadContext world)
    {
        var count = 0;
        var convoys = world.Convoys;
        for (var i = 0; i < convoys.Count; i++)
            if (convoys[i].Kind == ConvoyKind.Trade && convoys[i].OwnerId == actorId) count++;
        return count;
    }

    private static bool IsOpposingTeam(Guid actorId, Guid otherId, IWorldReadContext world)
    {
        if (world.AreAllied(actorId, otherId)) return false;
        if (world.Players.TryGetValue(actorId, out var me) && world.Players.TryGetValue(otherId, out var other))
        {
            if (me.Team > 0 || other.Team > 0)
                return me.Team != other.Team;
        }
        return false;
    }

    private static void TryInterVillageAndAlliedShipments(
        VillageEconomy source,
        Guid actorId,
        WheatBudgetState wheatState,
        IWorldReadContext world,
        BotCommandDispatcher dispatcher,
        WorldIntelCache cache,
        BotBlackboard blackboard)
    {
        var nativeWagons = GetNativeWagonAvailable(source);
        if (nativeWagons < 2) return;

        var wagonTraining = FindTrainingByRole(source, UnitRole.Wagon);
        if (wagonTraining is null) return;
        var wagonStats = wagonTraining.Unit.Stats;
        var provisionsPerWagon = Math.Ceiling(wagonStats.WheatUpkeep / 60.0 * (2.0 * Math.Sqrt(2.0) * (LogisticsWorld.MapMaximum - LogisticsWorld.MapMinimum) / Math.Max(1.0, wagonStats.Speed) + 60.0));
        var netCarryPerWagon = Math.Max(100.0, wagonStats.CarryCapacity - provisionsPerWagon);

        var res = source.Resources;
        var cap = Math.Max(1.0, source.Capacity);
        var maxFill = Math.Max(Math.Max(res.Wood, res.Iron), Math.Max(res.Stone, res.Wheat)) / cap;
        if (maxFill <= 0.65) return;

        // 1. Priority: Bootstrap own newly conquered or resource-starved sister village
        VillageEconomy? target = null;
        var isOwnTarget = false;
        var bestNeedScore = 0.0;

        foreach (var v in world.Villages.Values)
        {
            if (v == source || v.Ruined || v.Besieged || v.Relocating || v.Village.OwnerId != actorId) continue;
            if (HasActiveShipmentBetween(source.Village.Id, v.Village.Id, world)) continue;
            if (IsCorridorCamped(actorId, source.Village.Position, v.Village.Position, world)) continue;

            var dCap = Math.Max(1.0, v.Capacity);
            var minFill = Math.Min(Math.Min(v.Resources.Wood, v.Resources.Iron), Math.Min(v.Resources.Stone, v.Resources.Wheat)) / dCap;
            var avgFill = v.Resources.Total / (4.0 * dCap);
            var lowGarrison = CountGarrisonFighters(v) < 25;
            var wheatDeficit = v.FoodShortage || v.Resources.Wheat < Math.Max(400L, (long)(dCap * 0.22));
            if (minFill >= 0.25 && avgFill >= 0.30 && !wheatDeficit && !(lowGarrison && avgFill < 0.45)) continue;

            var needScore = (wheatDeficit ? 1.0 : 0.0) + (1.0 - avgFill) + (lowGarrison ? 0.5 : 0.0);
            if (needScore > bestNeedScore)
            {
                bestNeedScore = needScore;
                target = v;
                isOwnTarget = true;
            }
        }

        // 2. Secondary: Send economic aid to a struggling ally (bot or human ally) when we have strong surplus
        if (target is null && maxFill > 0.70 && wheatState == WheatBudgetState.Healthy)
        {
            var allyCand = cache.Coalition.FindAlliedAidTarget(actorId, source, world);
            var minWagonsForAlly = allyCand is { IsWheatCrisis: true } ? 2 : 3;
            if (allyCand is { } cand
                && nativeWagons >= minWagonsForAlly
                && !HasActiveShipmentBetween(source.Village.Id, cand.TargetVillage.Village.Id, world)
                && !IsCorridorCamped(actorId, source.Village.Position, cand.TargetVillage.Village.Position, world))
            {
                target = cand.TargetVillage;
                isOwnTarget = false;
            }
        }

        if (target is null) return;

        // Reserve at least 1 wagon at home (2 when aiding an ally) and keep sender's own floors safe
        var usableWagons = Math.Max(1, Math.Min(isOwnTarget ? 2 : 1, nativeWagons - (isOwnTarget ? 1 : 2)));
        var maxCargo = (long)Math.Floor(usableWagons * netCarryPerWagon * 0.92);
        var keepFloor = (long)(cap * (isOwnTarget ? 0.40 : 0.50));
        var keepWheat = Math.Max((long)(cap * 0.45), 600L) + 250L;
        var destCap = target.Capacity;

        long PickAmount(long srcHave, long srcKeep, long dstHave, long dstCap)
        {
            var surplus = Math.Max(0L, srcHave - srcKeep);
            var room = Math.Max(0L, (long)(dstCap * 0.75) - dstHave);
            return Math.Min((long)(surplus * 0.55), room);
        }

        var sendWood = PickAmount(res.Wood, keepFloor, target.Resources.Wood, destCap);
        var sendIron = PickAmount(res.Iron, keepFloor, target.Resources.Iron, destCap);
        var sendStone = PickAmount(res.Stone, keepFloor, target.Resources.Stone, destCap);
        var sendWheat = PickAmount(res.Wheat, keepWheat, target.Resources.Wheat, destCap);

        var total = sendWood + sendIron + sendStone + sendWheat;
        if (total > maxCargo && total > 0)
        {
            var scale = maxCargo / (double)total;
            sendWood = (long)(sendWood * scale);
            sendIron = (long)(sendIron * scale);
            sendStone = (long)(sendStone * scale);
            sendWheat = (long)(sendWheat * scale);
            total = sendWood + sendIron + sendStone + sendWheat;
        }

        if (total < 350) return;

        var shipment = new Resources(sendWood, sendIron, sendStone, sendWheat);
        if (dispatcher.SendResources(actorId, source.Village.Id, target.Village.Id, shipment).Accepted)
        {
            blackboard.VillageNextShipmentAt[source.Village.Id] = world.ElapsedSeconds + (isOwnTarget ? 18.0 : 30.0);
        }
    }

    private static void TryOverflowMarketSwap(
        VillageEconomy village,
        Guid actorId,
        IWorldReadContext world,
        BotCommandDispatcher dispatcher,
        double elapsed,
        BotBlackboard blackboard,
        WheatBudgetState wheatState,
        bool urgentOnly)
    {
        var res = village.Resources;
        var cap = village.Capacity;
        var postThreshold = (long)(cap * 0.75);
        var overflowThreshold = (long)(cap * 0.90);
        var bottleneckThreshold = (long)(cap * 0.42);

        ResourceType? overType = null;
        var overVal = 0L;
        ResourceType? lowType = null;
        var lowVal = long.MaxValue;

        void Check(ResourceType t, long v)
        {
            if (v >= postThreshold && v > overVal && (t != ResourceType.Wheat || wheatState == WheatBudgetState.Healthy))
            { overType = t; overVal = v; }
            if (v <= bottleneckThreshold && v < lowVal) { lowType = t; lowVal = v; }
        }

        Check(ResourceType.Wood, res.Wood);
        Check(ResourceType.Iron, res.Iron);
        Check(ResourceType.Stone, res.Stone);
        Check(ResourceType.Wheat, res.Wheat);

        if (overType is not { } src || lowType is not { } dst || src == dst) return;

        // A posted offer can sit unfilled for 90s. Restore a working stock immediately at 2:1.
        if (lowVal <= cap / 10)
        {
            var amount = Math.Min((overVal - cap / 2) / 2, cap / 5 - lowVal);
            if (dispatcher.SwapMarket(actorId, village.Village.Id, src, dst, amount).Accepted)
                blackboard.VillageNextMarketSwapAt[village.Village.Id] = elapsed + 8.0;
            return;
        }
        if (urgentOnly) return;

        var nativeWagons = GetNativeWagonAvailable(village);
        var activeTrades = CountOwnActiveTradeConvoys(actorId, world);

        // 1. First check open MarketOffers for a favorable safe trade (prefer allies, NEVER trade with opposing team!)
        if (nativeWagons >= 1 && activeTrades < 3)
        {
            var offers = world.MarketOffers;
            MarketOffer? bestOffer = null;
            var bestOfferScore = double.NegativeInfinity;

            for (var i = 0; i < offers.Count; i++)
            {
                var offer = offers[i];
                if (offer.OwnerId == actorId) continue;
                if (IsOpposingTeam(actorId, offer.OwnerId, world)) continue;
                if (offer.OfferResource != dst || offer.AskResource != src) continue;
                if (offer.AskAmount <= 0 || offer.OfferAmount <= 0) continue;
                var ratio = offer.AskAmount / (double)offer.OfferAmount;
                if (ratio > 1.65) continue;
                if (src == ResourceType.Wheat && res.Wheat - offer.AskAmount < Math.Max(600L, cap / 3)) continue;

                var haveSrc = src switch
                {
                    ResourceType.Wood => res.Wood,
                    ResourceType.Iron => res.Iron,
                    ResourceType.Stone => res.Stone,
                    _ => res.Wheat
                };
                if (haveSrc < offer.AskAmount + 200) continue;

                var isAllied = world.AreAllied(actorId, offer.OwnerId);
                var offerScore = (2.0 - ratio) + (isAllied ? 0.50 : 0.0);
                if (offerScore > bestOfferScore)
                {
                    bestOfferScore = offerScore;
                    bestOffer = offer;
                }
            }

            if (bestOffer is not null
                && dispatcher.AcceptMarketOffer(actorId, village.Village.Id, bestOffer.Id).Accepted)
            {
                blackboard.VillageNextMarketSwapAt[village.Village.Id] = elapsed + 12.0;
                return;
            }
        }

        // 2. Post a fair open market offer (1:1 to 1.25:1) when storage is filling up (>= 75%) instead of burning 2:1 immediately
        if (elapsed >= blackboard.GetNextMarketPostAt(village.Village.Id)
            && nativeWagons >= 3 && activeTrades < 3)
        {
            var ownOffersHere = 0;
            for (var i = 0; i < world.MarketOffers.Count; i++)
                if (world.MarketOffers[i].VillageId == village.Village.Id) ownOffersHere++;

            var maxLocalOffers = Math.Min(2, village.BuildingLevel(BuildingType.Market));
            if (ownOffersHere < maxLocalOffers)
            {
                var spareForPost = overVal - (long)(cap * 0.50);
                if (src == ResourceType.Wheat)
                    spareForPost = Math.Min(spareForPost, res.Wheat - Math.Max(700L, cap / 2));

                var offerAmt = Math.Clamp(spareForPost, 0L, 2200L);
                if (offerAmt >= 1200L)
                {
                    var askAmt = Math.Max(1000L, (long)Math.Round(offerAmt * 0.90)); // ~1.11:1 fair ratio (inside 1:1..1.25:1)
                    if (dispatcher.PostMarketOffer(actorId, village.Village.Id, src, offerAmt, dst, askAmt).Accepted)
                    {
                        blackboard.VillageNextMarketPostAt[village.Village.Id] = elapsed + 28.0;
                        blackboard.VillageNextMarketSwapAt[village.Village.Id] = elapsed + 10.0;
                        return;
                    }
                }
            }
        }

        // 3. Fallback 2:1 instant swap ONLY when truly overflowing (>= 90% capacity)
        if (overVal < overflowThreshold || lowVal > (long)(cap * 0.35)) return;

        var spare = overVal - (long)(cap * 0.65);
        var room = (long)(cap * 0.65) - lowVal;
        var gain = Math.Min(spare / 2, room);
        if (gain < 100) return;

        // Never drain wheat below a comfortable floor via overflow swap
        if (src == ResourceType.Wheat && res.Wheat - gain * 2 < Math.Max(600L, cap / 3)) return;

        if (dispatcher.SwapMarket(actorId, village.Village.Id, src, dst, gain).Accepted)
        {
            blackboard.VillageNextMarketSwapAt[village.Village.Id] = elapsed + 15.0;
        }
    }

    private static void ManageOwnedOasisLogistics(
        VillageEconomy village,
        Guid actorId,
        IWorldReadContext world,
        BotCommandDispatcher dispatcher)
    {
        var oases = world.Oases;
        var allArmies = world.Armies;
        var homePos = village.Village.Position;
        var spareWagons = GetNativeRoleAvailable(village, UnitRole.Wagon);

        for (var i = 0; i < oases.Count; i++)
        {
            var oasis = oases[i];
            if (oasis.OwnerId != actorId || oasis.VillageId != village.Village.Id) continue;
            if (oasis.BurnedUntil > world.ElapsedSeconds) continue;

            // Check if a hostile camped army sits right on the village<->oasis supply corridor
            var corridorAmbushed = false;
            for (var a = 0; a < allArmies.Count; a++)
            {
                var enemy = allArmies[a];
                if (enemy.Routing || enemy.CampRadius is null || world.AreAllied(actorId, enemy.OwnerId)) continue;
                if (PointToSegmentDistance(enemy.Position, homePos, oasis.Position) <= enemy.CampRadius.Value + 45.0)
                {
                    corridorAmbushed = true;
                    break;
                }
            }

            if (corridorAmbushed && oasis.AutoTransport)
            {
                dispatcher.SetOasisTransport(actorId, oasis.Id, false);
                continue;
            }
            if (!corridorAmbushed && !oasis.AutoTransport)
            {
                dispatcher.SetOasisTransport(actorId, oasis.Id, true);
            }

            // Trigger immediate collection if oasis stockpile is high, corridor is safe, and home has spare wagons
            if (!corridorAmbushed && !world.IsSiteUnderThreat(oasis.Id)
                && oasis.Stock.Total >= 3500 && spareWagons >= 2)
            {
                if (dispatcher.CollectOasis(actorId, oasis.Id).Accepted)
                    spareWagons--;
            }
        }
    }

    private static double PointToSegmentDistance(Position p, Position a, Position b)
    {
        var vx = b.X - a.X;
        var vy = b.Y - a.Y;
        var lenSq = vx * vx + vy * vy;
        if (lenSq < 1e-6) return LogisticsWorld.Distance(p, a);
        var t = Math.Clamp(((p.X - a.X) * vx + (p.Y - a.Y) * vy) / lenSq, 0.0, 1.0);
        var proj = new Position(a.X + t * vx, a.Y + t * vy);
        return LogisticsWorld.Distance(p, proj);
    }

    private static void TryUpgradeOwnedOasis(
        VillageEconomy village,
        Guid actorId,
        BotPersonality personality,
        BotDifficulty difficulty,
        IWorldReadContext world,
        BotCommandDispatcher dispatcher,
        WorldIntelCache cache,
        BotBlackboard blackboard)
    {
        var res = village.Resources;
        if (res.Wood < 700 || res.Iron < 500 || res.Stone < 700 || res.Wheat < 500) return;

        var maxLvl = difficulty == BotDifficulty.Hard ? 5 : personality == BotPersonality.Economic ? 4 : 3;
        var maxWall = difficulty == BotDifficulty.Hard ? 5 : personality == BotPersonality.Defensive ? 5 : 3;

        ResourceOasis? bestOasis = null;
        var bestIsWall = false;
        var bestScore = 0.0;

        var oases = world.Oases;
        for (var i = 0; i < oases.Count; i++)
        {
            var o = oases[i];
            if (o.OwnerId != actorId || o.VillageId != village.Village.Id) continue;
            if (o.BurnedUntil > world.ElapsedSeconds || world.IsSiteUnderThreat(o.Id)) continue;

            var node = cache.ThreatMap.FindNode(o.Id);
            var threat = node is not null ? NodeThreatMap.EvaluateNodeThreat(node, actorId, world) : default;

            if (o.Level < maxLvl && o.LevelUpgradeCost is { } lvlCost
                && res.Covers(lvlCost) && res.Wheat >= lvlCost.Wheat + 300)
            {
                var lvlScore = UtilityCurves.InverseLinear(o.Level, 0, maxLvl) * 0.65
                    + (o.Resource == ResourceType.Wheat ? 0.15 : 0.05)
                    + (personality == BotPersonality.Economic ? 0.10 : 0.0)
                    - threat.ThreatRatio * 0.25;
                if (lvlScore > bestScore) { bestScore = lvlScore; bestOasis = o; bestIsWall = false; }
            }

            if (o.WallLevel < maxWall && o.WallUpgradeCost is { } wallCost
                && res.Covers(wallCost) && res.Wheat >= wallCost.Wheat + 300)
            {
                var wallScore = UtilityCurves.InverseLinear(o.WallLevel, 0, maxWall) * 0.40
                    + threat.ThreatRatio * 0.45
                    + (personality == BotPersonality.Defensive ? 0.15 : 0.0);
                if (wallScore > bestScore) { bestScore = wallScore; bestOasis = o; bestIsWall = true; }
            }
        }

        if (bestOasis is null || bestScore < 0.20) return;

        if (dispatcher.UpgradeOasis(actorId, bestOasis.Id, bestIsWall).Accepted)
            blackboard.VillageNextOasisUpgradeAt[village.Village.Id] = world.ElapsedSeconds + 6.0;
    }

    private static void TrySustainedStarvationTrim(
        VillageEconomy village,
        Guid actorId,
        double effectiveWheatNet,
        int garrisonFighters,
        BotCommandDispatcher dispatcher,
        BotBlackboard blackboard)
    {
        var upkeepToCut = Math.Max(30.0, -effectiveWheatNet + 40.0);
        var cutFormation = new Dictionary<string, int>();
        var remainingUpkeep = upkeepToCut;
        var maxAllowedCut = Math.Max(10, garrisonFighters - 60);

        // Trim highest-upkeep/lowest-utility surplus stacks first across ALL tribes in RawGarrison (never wagons)
        ReadOnlySpan<UnitRole> trimOrder = [UnitRole.Ram, UnitRole.Catapult, UnitRole.Infantry, UnitRole.LightCavalry, UnitRole.Cavalry, UnitRole.Spearman, UnitRole.Swordsman, UnitRole.HeavyCavalry];
        for (var i = 0; i < trimOrder.Length && remainingUpkeep > 0 && maxAllowedCut > 0; i++)
        {
            var role = trimOrder[i];
            foreach (var kv in village.RawGarrison)
            {
                if (remainingUpkeep <= 0 || maxAllowedCut <= 0) break;
                if (kv.Value <= 0 || !GameCatalog.Units.TryGetValue(kv.Key, out var def) || def.Role != role) continue;
                var avail = role is UnitRole.Ram or UnitRole.Catapult ? Math.Max(0, kv.Value - 2) : kv.Value;
                if (avail <= 0) continue;

                var unitUpkeep = Math.Max(0.5, def.Stats.WheatUpkeep);
                var wanted = (int)Math.Ceiling(remainingUpkeep / unitUpkeep);
                var count = Math.Min(avail, Math.Min(wanted, maxAllowedCut));
                if (count > 0)
                {
                    cutFormation[kv.Key] = count;
                    remainingUpkeep -= count * unitUpkeep;
                    maxAllowedCut -= count;
                }
            }
        }

        if (cutFormation.Count == 0) return;
        if (dispatcher.DisbandTroops(actorId, village.Village.Id, cutFormation).Accepted)
        {
            blackboard.DisbandCount++;
            blackboard.VillageWheatDeficitSince[village.Village.Id] = -1;
        }
    }
}
