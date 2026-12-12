using Warzone;
using Warzone.AI.Adapters;
using Warzone.AI.Core;
using Warzone.AI.Profiles;
using Warzone.AI.Spatial;

namespace Warzone.AI.Domains;

/// <summary>
/// Thin, zero-allocation orchestrator facade for UtilityV2 military planning.
/// Delegates cleanly to focused sub-modules:
/// 1. ArmyLifecycleController (inventory, castle-holder lock, pruning, target reservation, stale blockade/idle recycling)
/// 2. MilitaryTaskGenerator (fair Fog-of-War candidate tasks + soft priority scaling)
/// 3. MilitaryWaveCoordinator (Phase 0 multi-army + multi-village coordinated waves)
/// 4. MilitaryTaskAssigner (Phase A field-army assignment + Phase B village dispatch)
/// Every army mutation is strictly routed through ArmyCommandGate.
/// </summary>
internal sealed class MilitaryBrain
{
    private readonly List<Army> availableArmies = [];
    private readonly List<Army> ownArmies = [];
    private readonly List<VillageEconomy> ownVillages = [];
    private readonly List<MilitaryTask> tasks = [];
    private readonly Dictionary<Guid, int> reservedTargetCounts = [];

    private readonly ArmyLifecycleController lifecycle = new();
    private readonly MilitaryTaskGenerator taskGenerator = new();
    private readonly MilitaryWaveCoordinator waveCoordinator = new();

    public void Act(
        in BotTurnContext context,
        WorldIntelCache cache,
        BotBlackboard blackboard,
        in StrategicPlan plan,
        in DifficultyProfile diffProfile,
        in BotPersonalityProfile persProfile,
        in TribeStrategyProfile tribeProfile,
        ArmyCommandGate gate)
    {
        var world = context.ReadContext;
        var actorId = context.Player.Id;
        var elapsed = world.ElapsedSeconds;
        var personality = persProfile.BasePersonality;

        // Collect owned villages without LINQ allocations
        ownVillages.Clear();
        foreach (var v in world.Villages.Values)
            if (!v.Ruined && v.Village.OwnerId == actorId) ownVillages.Add(v);
        if (ownVillages.Count == 0) return;

        var castle = world.Castle;
        var enemyHoldingCastle = castle.Active && castle.Controller is { } castleHolderId && !world.AreAllied(actorId, castleHolderId);
        var enemyCastleUrgent = enemyHoldingCastle && castle.Progress >= 60.0;
        var enemyCastleCrisis = enemyHoldingCastle && castle.Progress >= 120.0;
        var hasHomeEmergency = plan.Stance == StrategicStance.Defend || ArmyLifecycleController.HasHomeEmergency(ownVillages, actorId, world);
        var allowBreakCamp = enemyCastleUrgent || hasHomeEmergency;

        // 1. Collect armies, lock active castle holders, prune stale assignments, release stale solo blockades
        ArmyLifecycleController.CollectArmies(actorId, elapsed, world, blackboard, gate, enemyCastleCrisis, allowBreakCamp, ownArmies, availableArmies);
        lifecycle.PruneStaleAssignments(blackboard, ownArmies, elapsed, actorId, world);
        ArmyLifecycleController.ReleaseStaleSoloBlockades(elapsed, world, ownArmies, gate);
        ArmyLifecycleController.PreCountCommittedTargets(ownArmies, blackboard, reservedTargetCounts);

        // 2. Generate full candidate task pool with Soft Priority Scaling (never hard-deleting fallback tasks)
        taskGenerator.GenerateAll(
            actorId, elapsed, in diffProfile, in persProfile, in tribeProfile,
            world, cache, blackboard, in plan, ownVillages, ownArmies, tasks);

        var assignedCountThisTurn = 0;

        // Compute multi-province field & dispatch capacities
        var extraProvinceSlots = Math.Min(6, (ownVillages.Count - 1) * 2);
        var baseFieldCap = elapsed < world.ProtectionUntilSeconds
            ? 3
            : enemyCastleCrisis
                ? diffProfile.MaxFieldArmies + 2
                : plan.Stance == StrategicStance.CastleContest
                    ? Math.Min(diffProfile.MaxFieldArmies, 4)
                    : diffProfile.MaxFieldArmies;
        var maxFieldArmies = Math.Min(12, baseFieldCap + extraProvinceSlots);
        var activeFieldCount = MilitaryHelpers.CountActiveFieldArmies(ownArmies);
        var maxDispatches = Math.Min(4, diffProfile.MaxDispatchesPerTurn + Math.Max(0, ownVillages.Count - 1));
        var maxTotalArmies = Math.Min(15, 12 + Math.Max(0, ownVillages.Count - 1));
        var dispatchesDone = 0;

        if (ownVillages.Count > 1)
        {
            ownVillages.Sort((a, b) =>
                cache.GetVillageGarrisonProfile(b.Village.Id).EffectiveCombatPower
                    .CompareTo(cache.GetVillageGarrisonProfile(a.Village.Id).EffectiveCombatPower));
        }

        // Phase 0: Multi-Army & Multi-Village Coordinated Wave Coordinator
        if (elapsed >= world.ProtectionUntilSeconds)
        {
            assignedCountThisTurn += waveCoordinator.TryExecuteCoordinatedWave(
                elapsed, in diffProfile, personality, world, cache, blackboard,
                ownVillages, ownArmies, availableArmies, tasks, reservedTargetCounts, gate,
                maxFieldArmies, maxTotalArmies, ref activeFieldCount, ref dispatchesDone);
        }

        // Phase A: Assign remaining available field armies across tasks in one coordinated pass
        for (var i = 0; i < availableArmies.Count; i++)
        {
            var army = availableArmies[i];
            if (gate.IsHandled(army.Id)) continue;
            if (MilitaryTaskAssigner.AssignExistingArmy(
                army, actorId, elapsed, in diffProfile, world, cache, blackboard,
                ownVillages, tasks, reservedTargetCounts, gate))
            {
                assignedCountThisTurn++;
            }
        }

        // Phase A.5: Anti-freeze lifecycle recycling for unassigned Idle / depleted / loot-full / stale-camp armies
        ArmyLifecycleController.RecycleIdleArmies(actorId, elapsed, world, cache, blackboard, ownVillages, availableArmies, gate);

        // Phase B: Dispatch new armies from owned villages for high-value unserved tasks
        for (var vIdx = 0; vIdx < ownVillages.Count && dispatchesDone < maxDispatches && activeFieldCount < maxFieldArmies; vIdx++)
        {
            var village = ownVillages[vIdx];
            if (gate.IsVillageDispatched(village.Village.Id)) continue;
            if (ownArmies.Count + dispatchesDone >= maxTotalArmies) break;
            if (MilitaryTaskAssigner.TryDispatchForBestTask(
                village, actorId, elapsed, in diffProfile, personality, world, cache, blackboard,
                ownVillages, tasks, reservedTargetCounts, gate))
            {
                dispatchesDone++;
                activeFieldCount++;
                assignedCountThisTurn++;
            }
        }

        if (assignedCountThisTurn >= 2)
            blackboard.MultiArmyTurnsCount++;

        blackboard.MilitaryDecisionCount++;
    }

    // Backwards-compatible internal forwarding helpers for tests & callers
    internal static bool IsLockedCastleHolder(Army army, Guid actorId, IWorldReadContext world) =>
        MilitaryHelpers.IsLockedCastleHolder(army, actorId, world);

    internal static ForceProfile EstimateVisibleCorridorInterceptor(
        Guid actorId, Position origin, Position target, Guid? targetEntityId, IWorldReadContext world, WorldIntelCache cache) =>
        MilitaryHelpers.EstimateVisibleCorridorInterceptor(actorId, origin, target, targetEntityId, world, cache);

    internal static bool EvaluateBattleAssistViability(
        in ForceProfile reinforcingForce, double travelDistance, double travelSpeed, MilitaryTask task, in DifficultyProfile diffProfile, out double winConfidence) =>
        MilitaryHelpers.EvaluateBattleAssistViability(in reinforcingForce, travelDistance, travelSpeed, task, in diffProfile, out winConfidence);

    internal static bool CanCatchMovingTarget(
        Position pursuerPos, double pursuerSpeed, Position targetPos, Position targetDest, double targetSpeed) =>
        MilitaryHelpers.CanCatchMovingTarget(pursuerPos, pursuerSpeed, targetPos, targetDest, targetSpeed);
}
