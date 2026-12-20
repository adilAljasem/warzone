using Warzone;
using Warzone.AI.Adapters;
using Warzone.AI.Core;
using Warzone.AI.Profiles;
using Warzone.AI.Spatial;

namespace Warzone.AI.Domains;

/// <summary>
/// Phase A (existing field army task scoring & assignment) and Phase B (village garrison dispatch).
/// All army mutations go exclusively through ArmyCommandGate.
/// </summary>
internal sealed class MilitaryTaskAssigner
{
    public static bool AssignExistingArmy(
        Army army,
        Guid actorId,
        double elapsed,
        in DifficultyProfile diffProfile,
        IWorldReadContext world,
        WorldIntelCache cache,
        BotBlackboard blackboard,
        List<VillageEconomy> ownVillages,
        List<MilitaryTask> tasks,
        Dictionary<Guid, int> reservedTargetCounts,
        ArmyCommandGate gate)
    {
        if (gate.IsHandled(army.Id)) return false;

        var profile = cache.GetOrComputeArmyProfile(army, world);
        var isScoutArmy = profile.ScoutCount > 0 && profile.ScoutCount >= profile.TotalFighters;
        var lastVillageBesieged = ownVillages.Count <= 1 && ownVillages[0].Besieged;

        var hasPrev = blackboard.ArmyAssignments.TryGetValue(army.Id, out var prev);
        var isStillExecutingOrder = army.Order is not ("Idle" or "Guarding" or "Camped");

        MilitaryTask? selected = null;
        var bestScore = 0.0;

        for (var i = 0; i < tasks.Count; i++)
        {
            var task = tasks[i];
            if (isScoutArmy && task.Kind != MilitaryTaskKind.ScoutSite) continue;
            if (!isScoutArmy && task.Kind == MilitaryTaskKind.ScoutSite) continue;

            // Specialist prerequisites for city conquest/raze (allow joining if an ally already brings the specialist!)
            if (task.Kind == MilitaryTaskKind.SiegeVillage)
            {
                if (task.AttackObjective == AttackObjective.Raze && profile.CatapultCount <= 0 && task.AlliedBattleSupport.CatapultCount <= 0) continue;
                if (task.AttackObjective == AttackObjective.Conquest && profile.GovernorCount <= 0 && task.AlliedBattleSupport.GovernorCount <= 0) continue;
            }

            // Respect reservation cap unless this army is ALREADY committed to this same TargetId
            var sameTarget = hasPrev && prev!.Kind == task.Kind && prev.TargetId == task.TargetId;
            var sameTargetId = isStillExecutingOrder && task.TargetId is { } checkTid
                && (army.TargetId == checkTid || (hasPrev && prev!.TargetId == checkTid));
            if (!sameTarget && !sameTargetId && task.TargetId is { } tid
                && reservedTargetCounts.GetValueOrDefault(tid) >= task.MaxAssignedArmies)
                continue;

            // Exclude this army itself from AlliedBattleSupport so an already-marching army never double-counts itself
            var evalTask = task;
            if (!task.IsActiveBattleAssist && task.TargetId is { } supTid && task.AlliedBattleSupport.TotalFighters > 0
                && army.TargetId == supTid)
            {
                var withoutSelf = cache.Coalition.GetAlliedSupport(actorId, supTid, task.Position, world, cache, excludeArmyId: army.Id).CombinedProfile;
                evalTask = task with { AlliedBattleSupport = withoutSelf };
            }

            var score = ScoreArmyForTask(army, profile, evalTask, sameTarget || sameTargetId, in diffProfile, elapsed, blackboard, lastVillageBesieged);
            if (score > bestScore)
            {
                bestScore = score;
                selected = evalTask;
            }
        }

        if (selected is not { } bestTask || bestScore < 0.25) return false;

        var isTargetUpgrade = hasPrev && prev!.TargetId == bestTask.TargetId && (
            (prev.Kind == MilitaryTaskKind.CastlePrepMove && bestTask.Kind == MilitaryTaskKind.CastleContest)
            || (prev.Kind == MilitaryTaskKind.RaidVillage && bestTask.Kind == MilitaryTaskKind.SiegeVillage));

        // Centralized anti-ping-pong + commit-lock evaluation inside ArmyCommandGate!
        var verdict = gate.EvaluateReassignment(army, bestTask.Kind, bestTask.TargetId, bestScore, bestTask.IsEmergency, allowSameTargetUpgrade: isTargetUpgrade);
        if (verdict is ReassignVerdict.AlreadyOnTarget or ReassignVerdict.BlockedByCommitLock)
            return true;
        if (verdict != ReassignVerdict.Allowed)
            return false;

        var oldTargetId = isStillExecutingOrder ? army.TargetId : null;
        var commitDuration = bestTask.Kind is MilitaryTaskKind.InterceptConvoy or MilitaryTaskKind.AttackArmy ? 10.0 : 15.0;
        if (!gate.TryExecuteTask(army, bestTask, diffProfile.Difficulty, bestScore, commitDuration, enforceCommitLock: false))
            return false;

        if (oldTargetId is { } oldTid && oldTid != bestTask.TargetId
            && reservedTargetCounts.TryGetValue(oldTid, out var oldCount) && oldCount > 0)
            reservedTargetCounts[oldTid] = oldCount - 1;

        if (bestTask.TargetId is { } assignedTid && (!isStillExecutingOrder || oldTargetId != assignedTid))
            reservedTargetCounts[assignedTid] = reservedTargetCounts.GetValueOrDefault(assignedTid) + 1;
        if (bestTask.Kind is MilitaryTaskKind.RaidVillage or MilitaryTaskKind.SiegeVillage)
            blackboard.LastVillageAttackAt = elapsed;
        if (bestTask.Kind == MilitaryTaskKind.ScoutSite)
            blackboard.NextScoutDispatchAt = elapsed + diffProfile.ScoutIntervalSeconds;

        return true;
    }

    public static double ScoreArmyForTask(
        Army army,
        ForceProfile profile,
        in MilitaryTask task,
        bool isCurrentAssignment,
        in DifficultyProfile diffProfile,
        double elapsed,
        BotBlackboard blackboard,
        bool lastVillageBesieged = false)
    {
        if (task.Kind == MilitaryTaskKind.ScoutSite)
            return UtilityCurves.ApplyHysteresis(task.BasePriority, isCurrentAssignment, 0.20);

        if (!task.IsEmergency && blackboard.RecentKiteAvoidance.TryGetValue(army.Id, out var avoid) && elapsed < avoid.Until)
        {
            if (LogisticsWorld.Distance(task.Position, avoid.ThreatPos) <= 280.0
                || MilitaryHelpers.PointToSegmentDistance(avoid.ThreatPos, army.Position, task.Position) <= 180.0)
                return 0.0;
        }

        if (army.Order == "Idle" && !task.IsEmergency && (army.LootSpace <= 50.0 || army.Loot.Total >= 1500)
            && task.BasePriority < 0.80)
            return 0.0;

        var dist = LogisticsWorld.Distance(army.Position, task.Position);
        var distFactor = UtilityCurves.InverseLinear(dist, 120.0, 2800.0);

        // Hard physics invariant: NEVER order a slow army to endlessly chase a faster moving convoy it cannot catch!
        if (task.Kind == MilitaryTaskKind.InterceptConvoy && task.TargetSpeed > 0.0 && task.TargetDestination is { } cDest)
        {
            if (!MilitaryHelpers.CanCatchMovingTarget(army.Position, army.Speed, task.Position, cDest, task.TargetSpeed))
                return 0.0;
        }

        if (!task.IsEmergency && profile.TotalFighters < 22
            && task.Kind is MilitaryTaskKind.CastleContest or MilitaryTaskKind.CastlePrepMove or MilitaryTaskKind.RaidVillage or MilitaryTaskKind.SiegeVillage or MilitaryTaskKind.ReinforceAlly)
            return 0.0;

        var combatFactor = 1.0;
        if (task.IsActiveBattleAssist && task.ExpectedDefense.TotalFighters > 0)
        {
            if (!MilitaryHelpers.EvaluateBattleAssistViability(profile, dist, army.Speed, task, in diffProfile, out var assistWinConf))
                return 0.0;
            combatFactor = 0.45 + assistWinConf * 0.55;
        }
        else if (task.ExpectedDefense.TotalFighters > 0)
        {
            var effectiveAttacker = task.AlliedBattleSupport.TotalFighters > 0
                ? ForceProfile.Combine(profile, task.AlliedBattleSupport)
                : profile;
            var est = CombatEstimator.EstimateBattle(effectiveAttacker, task.ExpectedDefense, task.WallMultiplier, task.IsSiege);
            var desperateCastleStop = task.Kind == MilitaryTaskKind.CastleContest && task.IsEmergency && task.BasePriority >= 1.45;
            var desperateLastStand = lastVillageBesieged && task.Kind == MilitaryTaskKind.DefendHome;
            var minConfidence = (desperateLastStand || desperateCastleStop) ? 0.0
                : task.Kind == MilitaryTaskKind.CastleContest && task.IsEmergency ? 0.04
                : task.IsEmergency ? 0.28
                : task.AlliedBattleSupport.TotalFighters > 0 ? 0.36
                : task.Kind == MilitaryTaskKind.CastleContest ? 0.28
                : diffProfile.MinOffensiveWinConfidence;
            if (est.WinConfidence < minConfidence) return 0.0;
            combatFactor = (desperateCastleStop || desperateLastStand) ? (0.75 + est.WinConfidence * 0.25) : (0.45 + est.WinConfidence * 0.55);
        }
        else if (task.Kind is MilitaryTaskKind.RaidVillage or MilitaryTaskKind.SiegeVillage && profile.TotalFighters < 16)
        {
            return 0.0;
        }

        var speedMatchBonus = 0.0;
        if (task.PreferredPurpose is FormationPurpose.Intercept or FormationPurpose.FastRaid && profile.MinSpeed >= 30.0)
            speedMatchBonus = 0.12;
        if (task.PreferredPurpose is FormationPurpose.Siege or FormationPurpose.Raze && profile.SiegePower > 0)
            speedMatchBonus = 0.14;

        var dangerPenalty = task.IsEmergency || task.IgnoreDangerSuppression ? 0.0 : blackboard.Memory.GetDangerPenalty(task.Position, profile.EffectiveCombatPower);
        var raw = Math.Max(0.0, task.BasePriority * (0.65 + distFactor * 0.35) * combatFactor + speedMatchBonus - dangerPenalty);
        return UtilityCurves.ApplyHysteresis(raw, isCurrentAssignment, 0.20);
    }

    public static bool TryDispatchForBestTask(
        VillageEconomy village,
        Guid actorId,
        double elapsed,
        in DifficultyProfile diffProfile,
        in BotPersonalityProfile persProfile,
        IWorldReadContext world,
        WorldIntelCache cache,
        BotBlackboard blackboard,
        List<VillageEconomy> ownVillages,
        List<MilitaryTask> tasks,
        Dictionary<Guid, int> reservedTargetCounts,
        ArmyCommandGate gate)
    {
        if (gate.IsVillageDispatched(village.Village.Id)) return false;

        var difficulty = diffProfile.Difficulty;
        var garrisonProfile = cache.GetVillageGarrisonProfile(village.Village.Id);
        var garrisonFighters = garrisonProfile.TotalFighters - garrisonProfile.ScoutCount;
        var hasScouts = garrisonProfile.ScoutCount > 0;
        if (garrisonFighters < 8 && !hasScouts) return false;

        // Check if THIS specific village is currently besieged or has a hostile army actively marching on its gates
        var villageUnderDirectThreat = village.Besieged;
        if (!villageUnderDirectThreat)
        {
            for (var t = 0; t < tasks.Count; t++)
            {
                if (tasks[t].Kind == MilitaryTaskKind.DefendHome && tasks[t].SecondaryTargetId == village.Village.Id)
                { villageUnderDirectThreat = true; break; }
            }
        }

        var largestEnemy = blackboard.Memory.LargestObservedEnemyArmy;
        if (blackboard.Memory.LastObservedLossAt > 0 && elapsed - blackboard.Memory.LastObservedLossAt <= 6.0)
            blackboard.RegroupUntil = Math.Max(blackboard.RegroupUntil, elapsed + 28.0);
        var regroupTargetSize = Math.Clamp((int)(largestEnemy * 0.72), 42, 85);
        var inRegroupHold = elapsed < blackboard.RegroupUntil && garrisonFighters < regroupTargetSize;

        MilitaryTask? selected = null;
        PlannedFormation? bestPlan = null;
        var bestScore = 0.0;

        for (var i = 0; i < tasks.Count; i++)
        {
            var task = tasks[i];
            if (task.TargetId is { } tid && reservedTargetCounts.GetValueOrDefault(tid) >= task.MaxAssignedArmies)
                continue;

            // HARD SAFETY INVARIANT (Anti-Sally-Out Garrison Discipline): a village under direct siege/approaching attack
            // keeps its garrison behind walls (only allows Scout, >= 0.85 DefendHome crush, or existential Castle stop).
            if (villageUnderDirectThreat
                && task.Kind != MilitaryTaskKind.ScoutSite
                && !(task.Kind == MilitaryTaskKind.DefendHome && task.SecondaryTargetId == village.Village.Id)
                && !(task.Kind == MilitaryTaskKind.CastleContest && task.BasePriority >= 1.65))
                continue;

            // Soft Regroup Scaling (replaces hard binary cutoff): heavily dampens non-emergency dispatches during regroup
            // so weak squads don't feed into patrols, while critical opportunities remain reachable.
            var regroupScale = inRegroupHold
                && task.Kind is not (MilitaryTaskKind.DefendHome or MilitaryTaskKind.ScoutSite)
                && !(task.Kind == MilitaryTaskKind.CastleContest && task.IsEmergency)
                ? 0.32
                : 1.0;

            var purpose = task.PreferredPurpose;
            var reserve = persProfile.HomeReserve(garrisonFighters, task.IsEmergency);
            int minFighters;
            int maxFighters;

            if (task.Kind == MilitaryTaskKind.ScoutSite)
            {
                if (!hasScouts) continue;
                minFighters = 1;
                maxFighters = difficulty == BotDifficulty.Hard ? 3 : 2;
            }
            else
            {
                var postShield = elapsed >= world.ProtectionUntilSeconds;
                var isNeutralOasis = task.Kind == MilitaryTaskKind.CaptureOasis && task.ExpectedDefense.TotalFighters == 0;
                var isEnemyOasis = task.Kind is MilitaryTaskKind.CaptureOasis or MilitaryTaskKind.BurnOasis && task.ExpectedDefense.TotalFighters > 0;
                var isWeakBrokenVillage = task.Kind is MilitaryTaskKind.RaidVillage or MilitaryTaskKind.SiegeVillage && task.ExpectedDefense.TotalFighters <= 14;
                var isFastWingTask = purpose is FormationPurpose.FastRaid or FormationPurpose.Intercept;
                var dynamicFloor = postShield ? Math.Clamp((int)(largestEnemy * 0.50), 28, 58) : 14;

                var desperateCastle = task.Kind == MilitaryTaskKind.CastleContest && task.IsEmergency && task.BasePriority >= 1.45;
                minFighters = isNeutralOasis
                    ? (postShield ? 16 : 8)
                    : desperateCastle ? 14
                    : task.Kind == MilitaryTaskKind.InterceptConvoy ? 14
                    : task.Kind is MilitaryTaskKind.CastleContest or MilitaryTaskKind.CastlePrepMove ? (postShield ? Math.Max(34, dynamicFloor) : 28)
                    : isWeakBrokenVillage ? 22
                    : isFastWingTask && task.Kind == MilitaryTaskKind.RaidVillage ? Math.Max(24, dynamicFloor - 6)
                    : task.Kind is MilitaryTaskKind.RaidVillage or MilitaryTaskKind.SiegeVillage ? Math.Max(38, dynamicFloor)
                    : isEnemyOasis ? Math.Max(30, dynamicFloor)
                    : task.Kind == MilitaryTaskKind.DefendOasis ? Math.Max(28, dynamicFloor)
                    : task.IsEmergency ? 20
                    : Math.Max(26, dynamicFloor);
                maxFighters = task.Kind is MilitaryTaskKind.CastleContest or MilitaryTaskKind.CastlePrepMove or MilitaryTaskKind.SiegeVillage or MilitaryTaskKind.DefendHome
                    ? Math.Max(minFighters, (int)(garrisonFighters * 0.92))
                    : isNeutralOasis
                        ? Math.Clamp((int)(garrisonFighters * 0.30), minFighters, 32)
                        : isEnemyOasis || task.Kind == MilitaryTaskKind.DefendOasis
                            ? Math.Max(minFighters, (int)(garrisonFighters * 0.85))
                            : Math.Max(minFighters, (int)(garrisonFighters * 0.78));
            }

            var desperateCastleDispatch = task.Kind == MilitaryTaskKind.CastleContest && task.IsEmergency && task.BasePriority >= 1.45;
            var effectivePurpose = task.Kind is MilitaryTaskKind.CaptureOasis or MilitaryTaskKind.BurnOasis && task.ExpectedDefense.TotalFighters > 0
                ? FormationPurpose.FieldAssault
                : purpose;
            PlannedFormation? planned = null;
            if (task.Kind == MilitaryTaskKind.CaptureOasis && task.ExpectedDefense.TotalFighters == 0)
                planned = FormationPlanner.PlanFormation(village, task.Position, FormationPurpose.FastRaid, maxFighters, minFighters, reserve, difficulty, persProfile.Tactics);
            planned ??= FormationPlanner.PlanFormation(village, task.Position, effectivePurpose, maxFighters, minFighters, reserve, difficulty, persProfile.Tactics, allowDefensiveFallback: desperateCastleDispatch);
            if (planned is null && task.Kind == MilitaryTaskKind.CastleContest)
                planned = FormationPlanner.PlanFormation(village, task.Position, FormationPurpose.FastRaid, maxFighters, minFighters, reserve, difficulty, persProfile.Tactics);
            if (planned is null && purpose == FormationPurpose.FastRaid
                && task.Kind is MilitaryTaskKind.RaidVillage or MilitaryTaskKind.DefendOasis or MilitaryTaskKind.AttackArmy)
            {
                var fallbackPurpose = task.Kind == MilitaryTaskKind.DefendOasis
                    ? FormationPurpose.Defense
                    : FormationPurpose.FieldAssault;
                planned = FormationPlanner.PlanFormation(village, task.Position, fallbackPurpose, maxFighters, minFighters, reserve, difficulty, persProfile.Tactics);
            }
            if (planned is null) continue;

            if (task.Kind == MilitaryTaskKind.InterceptConvoy && task.TargetSpeed > 0.0 && task.TargetDestination is { } convoyDest
                && !MilitaryHelpers.CanCatchMovingTarget(village.Village.Position, planned.Profile.MinSpeed, task.Position, convoyDest, task.TargetSpeed))
                continue;
            if (!desperateCastleDispatch && task.Kind is not (MilitaryTaskKind.ScoutSite or MilitaryTaskKind.DefendHome))
            {
                var patrolThreat = MilitaryHelpers.EstimateVisibleCorridorInterceptor(actorId, village.Village.Position, task.Position, task.TargetId, world, cache);
                if (patrolThreat.TotalFighters > 0)
                {
                    var patrolEst = CombatEstimator.EstimateBattle(planned.Profile, patrolThreat);
                    var patrolCutoff = task.Kind == MilitaryTaskKind.CastleContest && task.IsEmergency ? 0.35 : 0.48;
                    if (patrolEst.WinConfidence < patrolCutoff) continue;
                }
            }

            var dist = LogisticsWorld.Distance(village.Village.Position, task.Position);

            var oasisAffinityBonus = 0.0;
            if (task.Kind == MilitaryTaskKind.CaptureOasis && ownVillages.Count > 1)
            {
                var nearestDist = MilitaryHelpers.DistanceToNearestOwnedVillage(ownVillages, task.Position, out var nearestOwnerCity);
                if (nearestOwnerCity == village)
                {
                    oasisAffinityBonus = village.OwnedOases == 0 ? 0.16 : 0.10;
                }
                else if (!nearestOwnerCity.Besieged && !nearestOwnerCity.Relocating && !nearestOwnerCity.FoodShortage && nearestOwnerCity.Resources.Wheat >= 300 && dist > nearestDist * 1.25)
                {
                    var nearGar = cache.GetVillageGarrisonProfile(nearestOwnerCity.Village.Id);
                    var nearbyFighters = nearGar.TotalFighters - nearGar.ScoutCount;
                    if (nearbyFighters >= minFighters + persProfile.HomeReserve(nearbyFighters, task.IsEmergency))
                        continue;
                }
            }

            var combatFactor = 1.0;
            if (task.IsActiveBattleAssist && task.ExpectedDefense.TotalFighters > 0)
            {
                if (!MilitaryHelpers.EvaluateBattleAssistViability(planned.Profile, dist, planned.Profile.MinSpeed, task, in diffProfile, out var assistWinConf))
                    continue;
                combatFactor = 0.45 + assistWinConf * 0.55;
            }
            else if (task.Kind != MilitaryTaskKind.ScoutSite && task.ExpectedDefense.TotalFighters > 0)
            {
                var effectiveAttacker = task.AlliedBattleSupport.TotalFighters > 0
                    ? ForceProfile.Combine(planned.Profile, task.AlliedBattleSupport)
                    : planned.Profile;
                var est = CombatEstimator.EstimateBattle(effectiveAttacker, task.ExpectedDefense, task.WallMultiplier, task.IsSiege);

                // Anti-Sally-Out Discipline: keep garrison behind walls unless open-field victory is overwhelming (>= 0.85)
                if (task.Kind == MilitaryTaskKind.DefendHome && task.SecondaryTargetId == village.Village.Id)
                {
                    if (est.WinConfidence < 0.85) continue;
                }
                else
                {
                    var cutoff = desperateCastleDispatch ? 0.0
                        : task.Kind == MilitaryTaskKind.CastleContest && task.IsEmergency ? 0.04
                        : task.IsEmergency ? 0.30
                        : task.AlliedBattleSupport.TotalFighters > 0 ? 0.36
                        : task.Kind == MilitaryTaskKind.CastleContest ? 0.28
                        : diffProfile.MinOffensiveWinConfidence;
                    if (est.WinConfidence < cutoff) continue;
                }
                combatFactor = desperateCastleDispatch ? (0.75 + est.WinConfidence * 0.25) : (0.45 + est.WinConfidence * 0.55);
            }

            var distFactor = UtilityCurves.InverseLinear(dist, 150.0, 2800.0);
            var dangerPenalty = task.IsEmergency || task.IgnoreDangerSuppression || task.Kind == MilitaryTaskKind.ScoutSite
                ? 0.0
                : blackboard.Memory.GetDangerPenalty(task.Position, planned.Profile.EffectiveCombatPower);
            var score = Math.Max(0.0, (task.BasePriority * (0.65 + distFactor * 0.35) * combatFactor + oasisAffinityBonus - dangerPenalty) * regroupScale);

            if (score > bestScore)
            {
                bestScore = score;
                selected = task;
                bestPlan = planned;
            }
        }

        if (selected is not { } bestTask || bestPlan is null || bestScore < 0.28) return false;

        var commitDuration = bestTask.Kind is MilitaryTaskKind.InterceptConvoy or MilitaryTaskKind.AttackArmy ? 8.0 : 12.0;
        var result = gate.TryDispatchVillageTask(village, bestTask, bestPlan, difficulty, bestScore, commitDuration);
        if (!result.Accepted) return false;

        if (bestTask.TargetId is { } reservedTid)
            reservedTargetCounts[reservedTid] = reservedTargetCounts.GetValueOrDefault(reservedTid) + 1;
        if (bestTask.Kind is MilitaryTaskKind.RaidVillage or MilitaryTaskKind.SiegeVillage)
            blackboard.LastVillageAttackAt = elapsed;
        if (bestTask.Kind == MilitaryTaskKind.ScoutSite)
            blackboard.NextScoutDispatchAt = elapsed + diffProfile.ScoutIntervalSeconds;

        return true;
    }
}
