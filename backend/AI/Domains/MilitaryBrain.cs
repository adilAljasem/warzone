using Warzone;
using Warzone.AI.Adapters;
using Warzone.AI.Core;
using Warzone.AI.Perception;
using Warzone.AI.Profiles;
using Warzone.AI.Spatial;

namespace Warzone.AI.Domains;

internal sealed record MilitaryTask(
    MilitaryTaskKind Kind,
    Guid? TargetId,
    Position Position,
    double BasePriority,
    ForceProfile ExpectedDefense,
    double WallMultiplier,
    bool IsSiege,
    FormationPurpose PreferredPurpose,
    AttackObjective AttackObjective,
    OasisMode OasisMode,
    int MaxAssignedArmies,
    string MissionTag,
    bool IsEmergency = false,
    Guid? SecondaryTargetId = null,
    bool IgnoreDangerSuppression = false,
    double TargetSpeed = 0.0,
    Position? TargetDestination = null,
    ForceProfile AlliedBattleSupport = default,
    bool AllyIsAttackerInBattle = false,
    int BattleRound = 0,
    double BattleSecondsUntilNextRound = 0.0,
    bool IsActiveBattleAssist = false);

/// <summary>
/// Multi-front Utility military coordinator for UtilityV2 bots.
/// Generates candidate missions (home/oasis defense, ally relief, Crown Keep prep & contest,
/// oasis capture/burn, corridor convoy interception & camps, village raids/sieges, and real scouting),
/// scores them with UtilityCurves + CombatEstimator + StrategicPlan, assigns multiple armies per turn,
/// and prevents ping-pong oscillation via MinCommitUntil + ApplyHysteresis(+20%).
/// </summary>
internal sealed class MilitaryBrain
{
    private readonly List<Army> availableArmies = [];
    private readonly List<Army> ownArmies = [];
    private readonly List<VillageEconomy> ownVillages = [];
    private readonly List<MilitaryTask> tasks = [];
    private readonly Dictionary<Guid, int> reservedTargetCounts = [];
    private readonly List<Guid> staleAssignmentKeys = [];
    private readonly HashSet<Guid> assignedThisTurn = [];
    private readonly HashSet<Guid> dispatchedVillagesThisTurn = [];
    private readonly List<Army> waveArmyBuffer = [];
    private readonly List<(VillageEconomy Village, PlannedFormation Plan)> waveVillageBuffer = [];

    public void Act(
        in BotTurnContext context,
        WorldIntelCache cache,
        BotBlackboard blackboard,
        in StrategicPlan plan,
        BotCommandDispatcher dispatcher,
        IReadOnlySet<Guid> microHandledArmies)
    {
        var diff = DifficultyProfile.For(context.Difficulty);
        var pers = BotPersonalityProfile.Resolve(context.Player.Id, context.Player.Personality ?? BotPersonality.Economic);
        var tribe = TribeStrategyProfile.For(context.Player.Tribe);
        Act(in context, cache, blackboard, in plan, in diff, in pers, in tribe, dispatcher, microHandledArmies);
    }

    public void Act(
        in BotTurnContext context,
        WorldIntelCache cache,
        BotBlackboard blackboard,
        in StrategicPlan plan,
        in DifficultyProfile diffProfile,
        in BotPersonalityProfile persProfile,
        in TribeStrategyProfile tribeProfile,
        BotCommandDispatcher dispatcher,
        IReadOnlySet<Guid> microHandledArmies)
    {
        var world = context.ReadContext;
        var actorId = context.Player.Id;
        var elapsed = world.ElapsedSeconds;
        var difficulty = diffProfile.Difficulty;
        var personality = persProfile.BasePersonality;

        // Collect owned villages and armies without LINQ allocations
        ownVillages.Clear();
        foreach (var v in world.Villages.Values)
            if (!v.Ruined && v.Village.OwnerId == actorId) ownVillages.Add(v);
        if (ownVillages.Count == 0) return;

        ownArmies.Clear();
        availableArmies.Clear();
        var allArmies = world.Armies;
        var castle = world.Castle;
        var enemyHoldingCastle = castle.Active && castle.Controller is { } castleHolderId && !world.AreAllied(actorId, castleHolderId);
        var enemyCastleCrisis = enemyHoldingCastle && castle.Progress >= 90.0;
        var enemyCastleCritical = enemyHoldingCastle && castle.Progress >= 150.0;
        var hasHomeEmergency = plan.Stance == StrategicStance.Defend || HasHomeEmergency(ownVillages, actorId, world);
        var allowBreakCamp = enemyCastleCritical || hasHomeEmergency;

        for (var i = 0; i < allArmies.Count; i++)
        {
            var a = allArmies[i];
            if (a.OwnerId != actorId) continue;
            ownArmies.Add(a);
            if (IsLockedCastleHolder(a, actorId, world))
            {
                blackboard.ArmyAssignments[a.Id] = new ArmyAssignment(
                    MilitaryTaskKind.CastleContest,
                    world.Castle.Id,
                    world.Castle.Position,
                    elapsed,
                    elapsed + 12.0,
                    1.0,
                    "HoldCastle");
                continue;
            }
            if (!microHandledArmies.Contains(a.Id) && IsAssignableArmy(a, actorId, world, elapsed, blackboard, enemyCastleCritical, allowBreakCamp))
                availableArmies.Add(a);
        }

        PruneStaleAssignments(blackboard, ownArmies, elapsed, actorId, world);
        ReleaseStaleSoloBlockades(actorId, elapsed, world, ownArmies, dispatcher);

        // Generate all candidate tasks for this bot across all fronts using Fair BotPerceptionView + EnemyModelMemory + CoalitionBlackboard
        tasks.Clear();
        reservedTargetCounts.Clear();
        assignedThisTurn.Clear();
        dispatchedVillagesThisTurn.Clear();
        PreCountCommittedTargets(ownArmies, blackboard);

        var primaryHome = ownVillages[0];
        var coalitionFocusOwner = cache.Coalition.GetFocusTarget(actorId);
        var crownRole = cache.Coalition.GetCrownRole(actorId);
        GenerateCastleTasks(actorId, elapsed, world, cache, plan, primaryHome, crownRole);

        if (!enemyCastleCritical)
            GenerateEmergencyDefenseTasks(actorId, world, cache, primaryHome, suppressOasisDefense: enemyCastleCrisis);

        if (!enemyCastleCrisis)
        {
            GenerateAllySupportTasks(actorId, world, cache);
            GenerateOasisTasks(actorId, elapsed, in persProfile, in diffProfile, world, cache, blackboard.Memory, plan, primaryHome, coalitionFocusOwner, crownRole);

            if (elapsed >= world.ProtectionUntilSeconds)
            {
                GenerateCorridorInterceptionTasks(actorId, world, cache, plan, crownRole);
                GenerateFieldCombatTasks(actorId, world, cache, blackboard.Memory, plan, primaryHome, coalitionFocusOwner);
                GenerateVillageAttackTasks(actorId, in persProfile, in diffProfile, in tribeProfile, world, cache, blackboard.Memory, plan, primaryHome, coalitionFocusOwner, crownRole);
                GenerateCorridorCampTasks(actorId, difficulty, world, cache, plan, crownRole);
            }

            if (elapsed >= blackboard.NextScoutDispatchAt)
                GenerateScoutingTasks(actorId, elapsed, in diffProfile, world, blackboard.Memory, primaryHome);
        }

        var assignedCountThisTurn = 0;

        // Compute multi-province field & dispatch capacities early so Coordinated Waves can launch across villages + field armies together
        var extraProvinceSlots = Math.Min(6, (ownVillages.Count - 1) * 2);
        var baseFieldCap = elapsed < world.ProtectionUntilSeconds
            ? 3
            : enemyCastleCrisis
                ? diffProfile.MaxFieldArmies + 2
                : plan.Stance == StrategicStance.CastleContest
                    ? Math.Min(diffProfile.MaxFieldArmies, 4)
                    : diffProfile.MaxFieldArmies;
        var maxFieldArmies = Math.Min(12, baseFieldCap + extraProvinceSlots);
        var activeFieldCount = CountActiveFieldArmies(ownArmies);
        var maxDispatches = Math.Min(4, diffProfile.MaxDispatchesPerTurn + Math.Max(0, ownVillages.Count - 1));
        var maxTotalArmies = Math.Min(15, 12 + Math.Max(0, ownVillages.Count - 1));
        var dispatchesDone = 0;

        // Sort strongest garrisoned villages first so newly booming conquered provinces participate equally
        if (ownVillages.Count > 1)
        {
            ownVillages.Sort((a, b) =>
                cache.GetVillageGarrisonProfile(b.Village.Id).EffectiveCombatPower
                    .CompareTo(cache.GetVillageGarrisonProfile(a.Village.Id).EffectiveCombatPower));
        }

        // Phase 0: Multi-Army Wave & Pincer Coordinator (launch coordinated multi-army/multi-village wave against strong targets)
        if (elapsed >= world.ProtectionUntilSeconds)
        {
            var waveLaunched = TryExecuteCoordinatedWave(
                actorId, elapsed, in diffProfile, personality, world, cache, blackboard, dispatcher,
                maxFieldArmies, maxTotalArmies, ref activeFieldCount, ref dispatchesDone);
            assignedCountThisTurn += waveLaunched;
        }

        // Phase A: Assign remaining available field armies across tasks in one coordinated pass
        for (var i = 0; i < availableArmies.Count; i++)
        {
            var army = availableArmies[i];
            if (assignedThisTurn.Contains(army.Id)) continue;
            if (AssignExistingArmy(army, actorId, elapsed, in diffProfile, world, cache, blackboard, plan, dispatcher))
            {
                assignedThisTurn.Add(army.Id);
                assignedCountThisTurn++;
            }
        }

        // Phase A.5: Anti-freeze lifecycle recycling for unassigned Idle / depleted / loot-full / stale-camp armies
        RecycleIdleArmies(actorId, elapsed, world, cache, blackboard, dispatcher);

        // Phase B: Dispatch new armies from owned villages for high-value unserved tasks
        for (var vIdx = 0; vIdx < ownVillages.Count && dispatchesDone < maxDispatches && activeFieldCount < maxFieldArmies; vIdx++)
        {
            var village = ownVillages[vIdx];
            if (dispatchedVillagesThisTurn.Contains(village.Village.Id)) continue;
            if (ownArmies.Count + dispatchesDone >= maxTotalArmies) break;
            if (TryDispatchForBestTask(village, actorId, elapsed, in diffProfile, personality, world, cache, blackboard, plan, dispatcher))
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

    internal static bool IsLockedCastleHolder(Army army, Guid actorId, IWorldReadContext world)
    {
        var castle = world.Castle;
        if (!castle.Active || army.Routing || army.Order == "Returning" || CountFighters(army) <= 0)
            return false;

        var distToCastle = LogisticsWorld.Distance(army.Position, castle.Position);
        // Never yank an army that is standing inside Crown Keep holding it for us or as the sole allied holder
        if (distToCastle < 45.0)
        {
            var allArmies = world.Armies;
            var ownOnCastle = 0;
            var alliedOnCastle = 0;
            for (var i = 0; i < allArmies.Count; i++)
            {
                var other = allArmies[i];
                if (other.Routing || other.Order == "Returning" || CountFighters(other) <= 0) continue;
                if (LogisticsWorld.Distance(other.Position, castle.Position) >= 45.0) continue;
                if (other.OwnerId == actorId) ownOnCastle++;
                if (world.AreAllied(actorId, other.OwnerId)) alliedOnCastle++;
            }

            if (castle.Controller == actorId && ownOnCastle <= 1) return true;
            if (alliedOnCastle <= 1) return true;
            if (castle.Contested) return true;
        }

        // Only lock an army that is ACTUALLY standing inside Crown Keep (< 45) holding or actively contesting it.
        // Never lock marching armies 200+ units away so they can still merge into a decisive hammer or avoid suicide into a 300+ stack!
        return false;
    }

    private static bool HasHomeEmergency(List<VillageEconomy> villages, Guid actorId, IWorldReadContext world)
    {
        for (var i = 0; i < villages.Count; i++)
            if (villages[i].Besieged) return true;
        var armies = world.Armies;
        for (var i = 0; i < armies.Count; i++)
        {
            var a = armies[i];
            if (a.Routing || a.Order != "Approaching" || a.TargetId is not { } tid || world.AreAllied(actorId, a.OwnerId)) continue;
            for (var v = 0; v < villages.Count; v++)
                if (villages[v].Village.Id == tid) return true;
        }
        return false;
    }

    private static bool IsAssignableArmy(
        Army army,
        Guid actorId,
        IWorldReadContext world,
        double elapsed,
        BotBlackboard blackboard,
        bool enemyCastleCritical = false,
        bool allowBreakCamp = false)
    {
        if (army.Routing || world.IsArmyEngaged(army)) return false;
        if (army.Order is "Returning" or "Merging" or "Battle" or "Sieging" or "Scouting") return false;
        if (army.Order == "Camped")
        {
            var staleCamp = blackboard.CampQuietSince.TryGetValue(army.Id, out var quietSince) && elapsed - quietSince >= 75.0;
            if (!allowBreakCamp && !staleCamp) return false;
        }
        if (army.Order == "Guarding" && army.DefendingSiteId is { } siteId)
        {
            if (world.IsSiteUnderThreat(siteId) && !enemyCastleCritical) return false;
            // Keep lean oasis guards stationed (< 18); larger stacks are split by Micro into a 6-troop guard + regrouping force
            if (army.SupportedOwnerId == actorId && CountFighters(army) < (enemyCastleCritical ? 14 : 18)) return false;
        }
        return CountFighters(army) > 0;
    }

    private void PruneStaleAssignments(BotBlackboard blackboard, List<Army> currentOwned, double elapsed, Guid actorId, IWorldReadContext world)
    {
        if (blackboard.ArmyAssignments.Count > 0)
        {
            staleAssignmentKeys.Clear();
            foreach (var kv in blackboard.ArmyAssignments)
            {
                var id = kv.Key;
                Army? found = null;
                for (var i = 0; i < currentOwned.Count; i++)
                    if (currentOwned[i].Id == id) { found = currentOwned[i]; break; }

                // Clean up dead armies AND completed/idle/guarding/returning assignments so Idle armies NEVER self-deadlock target caps!
                if (found is null
                    || ((found.Order is "Idle" or "Guarding" or "Returning") && !IsLockedCastleHolder(found, actorId, world)))
                {
                    staleAssignmentKeys.Add(id);
                }
            }
            for (var i = 0; i < staleAssignmentKeys.Count; i++)
                blackboard.ArmyAssignments.Remove(staleAssignmentKeys[i]);
        }

        if (blackboard.CampQuietSince.Count > 0)
        {
            staleAssignmentKeys.Clear();
            foreach (var id in blackboard.CampQuietSince.Keys)
            {
                var activeCamp = false;
                for (var i = 0; i < currentOwned.Count; i++)
                    if (currentOwned[i].Id == id && currentOwned[i].Order == "Camped") { activeCamp = true; break; }
                if (!activeCamp) staleAssignmentKeys.Add(id);
            }
            for (var i = 0; i < staleAssignmentKeys.Count; i++)
                blackboard.CampQuietSince.Remove(staleAssignmentKeys[i]);
        }

        if (blackboard.RecentKiteAvoidance.Count > 0)
        {
            staleAssignmentKeys.Clear();
            foreach (var kv in blackboard.RecentKiteAvoidance)
            {
                if (elapsed >= kv.Value.Until) { staleAssignmentKeys.Add(kv.Key); continue; }
                var found = false;
                for (var i = 0; i < currentOwned.Count; i++)
                    if (currentOwned[i].Id == kv.Key) { found = true; break; }
                if (!found) staleAssignmentKeys.Add(kv.Key);
            }
            for (var i = 0; i < staleAssignmentKeys.Count; i++)
                blackboard.RecentKiteAvoidance.Remove(staleAssignmentKeys[i]);
        }

        if (blackboard.ArmyIdleSince.Count > 0)
        {
            staleAssignmentKeys.Clear();
            foreach (var id in blackboard.ArmyIdleSince.Keys)
            {
                var stillIdle = false;
                for (var i = 0; i < currentOwned.Count; i++)
                    if (currentOwned[i].Id == id && currentOwned[i].Order == "Idle") { stillIdle = true; break; }
                if (!stillIdle) staleAssignmentKeys.Add(id);
            }
            for (var i = 0; i < staleAssignmentKeys.Count; i++)
                blackboard.ArmyIdleSince.Remove(staleAssignmentKeys[i]);
        }
    }

    private static bool IsEmergencyKind(MilitaryTaskKind kind) =>
        kind is MilitaryTaskKind.DefendHome or MilitaryTaskKind.DefendOasis or MilitaryTaskKind.ReinforceAlly or MilitaryTaskKind.CastleContest;

    private static void ReleaseStaleSoloBlockades(Guid actorId, double elapsed, IWorldReadContext world, List<Army> own, BotCommandDispatcher dispatcher)
    {
        var sieges = world.Sieges;
        for (var i = 0; i < sieges.Count; i++)
        {
            var s = sieges[i];
            if (s.Status != "Active" || s.Objective != AttackObjective.Blockade || elapsed - s.Started < 120.0) continue;
            for (var j = 0; j < own.Count; j++)
            {
                if (own[j].Order == "Sieging" && s.Attackers.Contains(own[j]))
                {
                    dispatcher.RecallArmy(actorId, own[j].Id);
                    return;
                }
            }
        }
    }

    private void PreCountCommittedTargets(List<Army> own, BotBlackboard blackboard)
    {
        for (var i = 0; i < own.Count; i++)
        {
            var a = own[i];
            // Never reserve targets for Idle, Guarding, or Returning armies (fixes PreCountCommittedTargets self-deadlock!)
            if (a.Order is "Idle" or "Guarding" or "Returning") continue;

            if (a.TargetId is { } tid && a.Order is "Approaching" or "Sieging" or "Occupying" or "Burning" or "Blockading" or "Attacking" or "Intercepting" or "Capturing" or "Scouting" or "Reinforcing")
                reservedTargetCounts[tid] = reservedTargetCounts.GetValueOrDefault(tid) + 1;
            else if (a.Order is "Marching" or "Camping" or "Camped"
                && blackboard.ArmyAssignments.TryGetValue(a.Id, out var assign) && assign.TargetId is { } aid)
                reservedTargetCounts[aid] = reservedTargetCounts.GetValueOrDefault(aid) + 1;
        }
    }

    private void GenerateEmergencyDefenseTasks(Guid actorId, IWorldReadContext world, WorldIntelCache cache, VillageEconomy primaryHome, bool suppressOasisDefense = false)
    {
        var shieldExpired = world.ElapsedSeconds >= world.ProtectionUntilSeconds;

        // 1. Owned villages under siege or approaching threat — combine ALL besiegers & approaching hostile armies!
        for (var i = 0; i < ownVillages.Count; i++)
        {
            var city = ownVillages[i];
            var combinedHostile = ForceProfile.Empty;
            Army? primaryInvader = null;
            var strongestInvaderPower = -1.0;

            var sieges = world.Sieges;
            for (var s = 0; s < sieges.Count; s++)
            {
                var siege = sieges[s];
                if (siege.Status != "Active" || siege.City != city) continue;
                for (var k = 0; k < siege.Attackers.Count; k++)
                {
                    var att = siege.Attackers[k];
                    if (att.Routing) continue;
                    var ap = cache.GetArmyProfile(att.Id);
                    if (ap.TotalFighters <= 0) continue;
                    combinedHostile = CombatEstimator.Combine(in combinedHostile, in ap);
                    if (world.CanAttackIntoActiveBattle(actorId, att) && ap.EffectiveCombatPower > strongestInvaderPower)
                    {
                        strongestInvaderPower = ap.EffectiveCombatPower;
                        primaryInvader = att;
                    }
                }
            }

            var allArmies = world.Armies;
            for (var a = 0; a < allArmies.Count; a++)
            {
                var candidate = allArmies[a];
                if (candidate.Routing || candidate.Order == "Returning" || world.AreAllied(actorId, candidate.OwnerId)) continue;
                var threateningThisCity = (candidate.Order == "Approaching" && candidate.TargetId == city.Village.Id)
                    || (candidate.Order is "Attacking" or "Sieging" && LogisticsWorld.Distance(candidate.Position, city.Village.Position) <= 120.0);
                if (!threateningThisCity) continue;

                // Avoid double-counting an army already counted inside an active siege's Attackers list
                var alreadyInSiege = false;
                for (var s = 0; s < sieges.Count; s++)
                {
                    if (sieges[s].Status == "Active" && sieges[s].City == city && sieges[s].Attackers.Contains(candidate))
                    { alreadyInSiege = true; break; }
                }
                if (alreadyInSiege) continue;

                var ap = cache.GetArmyProfile(candidate.Id);
                if (ap.TotalFighters <= 0) continue;
                combinedHostile = CombatEstimator.Combine(in combinedHostile, in ap);
                if (world.CanAttackIntoActiveBattle(actorId, candidate) && ap.EffectiveCombatPower > strongestInvaderPower)
                {
                    strongestInvaderPower = ap.EffectiveCombatPower;
                    primaryInvader = candidate;
                }
            }

            if (primaryInvader is not null && shieldExpired && combinedHostile.TotalFighters > 0)
            {
                var reliefSupport = cache.Coalition.GetAlliedSupport(actorId, primaryInvader.Id, primaryInvader.Position, world, cache).CombinedProfile;
                var cityRelief = cache.Coalition.GetAlliedSupport(actorId, city.Village.Id, city.Village.Position, world, cache).CombinedProfile;
                var combinedRelief = CombatEstimator.Combine(in reliefSupport, in cityRelief);

                tasks.Add(new MilitaryTask(
                    MilitaryTaskKind.DefendHome,
                    primaryInvader.Id,
                    primaryInvader.Position,
                    BasePriority: 1.0,
                    ExpectedDefense: combinedHostile,
                    WallMultiplier: 1.0,
                    IsSiege: false,
                    PreferredPurpose: FormationPurpose.Defense,
                    AttackObjective: AttackObjective.Raid,
                    OasisMode: OasisMode.Capture,
                    MaxAssignedArmies: 4,
                    MissionTag: "Defend",
                    IsEmergency: true,
                    SecondaryTargetId: city.Village.Id,
                    AlliedBattleSupport: combinedRelief));
            }
        }

        // 2. Owned oases under attack or burning (suppressed during an enemy Crown Keep victory crisis)
        if (!shieldExpired || suppressOasisDefense) return;
        var oases = world.Oases;
        for (var i = 0; i < oases.Count; i++)
        {
            var oasis = oases[i];
            if (oasis.OwnerId != actorId || oasis.BurnedUntil > world.ElapsedSeconds) continue;
            if (!world.IsSiteUnderThreat(oasis.Id)) continue;

            Army? raider = null;
            var allArmies = world.Armies;
            for (var a = 0; a < allArmies.Count; a++)
            {
                var candidate = allArmies[a];
                if (candidate.Routing || world.AreAllied(actorId, candidate.OwnerId)) continue;
                if (candidate.TargetId == oasis.Id || LogisticsWorld.Distance(candidate.Position, oasis.Position) <= 50.0)
                {
                    if (world.CanAttackIntoActiveBattle(actorId, candidate)) { raider = candidate; break; }
                }
            }

            if (raider is not null)
            {
                var dist = DistanceToNearestOwnedVillage(oasis.Position, out _);
                tasks.Add(new MilitaryTask(
                    MilitaryTaskKind.DefendOasis,
                    raider.Id,
                    raider.Position,
                    BasePriority: 0.86 + UtilityCurves.InverseLinear(dist, 200, 1800) * 0.08,
                    ExpectedDefense: cache.GetArmyProfile(raider.Id),
                    WallMultiplier: 1.0,
                    IsSiege: false,
                    PreferredPurpose: FormationPurpose.FastRaid,
                    AttackObjective: AttackObjective.Raid,
                    OasisMode: OasisMode.Capture,
                    MaxAssignedArmies: 2,
                    MissionTag: "DefendOasis",
                    IsEmergency: true,
                    SecondaryTargetId: oasis.Id));
            }
        }
    }

    private void GenerateAllySupportTasks(Guid actorId, IWorldReadContext world, WorldIntelCache cache)
    {
        if (world.ElapsedSeconds < world.ProtectionUntilSeconds) return;

        // 1. Allied settlements under siege or approaching threat
        foreach (var city in world.Villages.Values)
        {
            if (city.Ruined || city.Village.OwnerId == actorId || !world.AreAllied(actorId, city.Village.OwnerId)) continue;
            if (!world.IsSiteUnderThreat(city.Village.Id)) continue;

            Army? besieger = null;
            var threatProfile = ForceProfile.Empty;
            for (var s = 0; s < world.Sieges.Count; s++)
            {
                var siege = world.Sieges[s];
                if (siege.Status == "Active" && siege.City == city)
                {
                    besieger = siege.Attacker;
                    for (var k = 0; k < siege.Attackers.Count; k++)
                    {
                        if (!siege.Attackers[k].Routing)
                        {
                            var ap = cache.GetArmyProfile(siege.Attackers[k].Id);
                            threatProfile = CombatEstimator.Combine(in threatProfile, in ap);
                        }
                    }
                    break;
                }
            }
            if (besieger is null)
            {
                var allArmies = world.Armies;
                for (var a = 0; a < allArmies.Count; a++)
                {
                    var cand = allArmies[a];
                    if (cand.Routing || cand.Order != "Approaching" || cand.TargetId != city.Village.Id || world.AreAllied(actorId, cand.OwnerId)) continue;
                    besieger ??= cand;
                    var ap = cache.GetArmyProfile(cand.Id);
                    threatProfile = CombatEstimator.Combine(in threatProfile, in ap);
                }
            }

            var allyRelief = cache.Coalition.GetAlliedSupport(actorId, city.Village.Id, city.Village.Position, world, cache).CombinedProfile;
            if (besieger is not null)
            {
                var vsBesieger = cache.Coalition.GetAlliedSupport(actorId, besieger.Id, besieger.Position, world, cache).CombinedProfile;
                allyRelief = CombatEstimator.Combine(in allyRelief, in vsBesieger);
            }
            var humanBonus = world.IsHuman(city.Village.OwnerId) ? 0.06 : 0.0;

            tasks.Add(new MilitaryTask(
                MilitaryTaskKind.ReinforceAlly,
                city.Village.Id,
                city.Village.Position,
                BasePriority: Math.Min(1.0, (besieger is not null ? 0.90 : 0.74) + humanBonus),
                ExpectedDefense: threatProfile,
                WallMultiplier: 1.0,
                IsSiege: false,
                PreferredPurpose: FormationPurpose.Defense,
                AttackObjective: AttackObjective.Raid,
                OasisMode: OasisMode.Capture,
                MaxAssignedArmies: besieger is not null ? 3 : 2,
                MissionTag: "Reinforce",
                IsEmergency: besieger is not null,
                SecondaryTargetId: besieger?.Id,
                AlliedBattleSupport: allyRelief));
        }

        // 2. Active allied field battles needing reinforcement
        var battles = world.Battles;
        for (var b = 0; b < battles.Count; b++)
        {
            var battle = battles[b];
            if (battle.Status != "Active") continue;

            var alliedAtt = false;
            var alliedDef = false;
            for (var i = 0; i < battle.Attackers.Count; i++)
                if (!battle.Attackers[i].Withdrawn && world.AreAllied(actorId, battle.Attackers[i].Army.OwnerId)) { alliedAtt = true; break; }
            for (var i = 0; i < battle.Defenders.Count; i++)
                if (!battle.Defenders[i].Withdrawn && world.AreAllied(actorId, battle.Defenders[i].Army.OwnerId)) { alliedDef = true; break; }
            if (alliedAtt == alliedDef) continue;

            var enemySide = alliedAtt ? battle.Defenders : battle.Attackers;
            var allySide = alliedAtt ? battle.Attackers : battle.Defenders;
            Army? enemyTarget = null;
            var enemyCombined = ForceProfile.Empty;
            for (var i = 0; i < enemySide.Count; i++)
            {
                var m = enemySide[i];
                if (m.Withdrawn || m.Convoy is not null || m.Army.Routing) continue;
                enemyCombined = ForceProfile.Combine(enemyCombined, cache.GetArmyProfile(m.Army.Id));
                if (enemyTarget is null && world.CanAttackIntoActiveBattle(actorId, m.Army))
                    enemyTarget = m.Army;
            }
            if (enemyTarget is null) continue;

            var alliedSupport = ForceProfile.Empty;
            for (var i = 0; i < allySide.Count; i++)
            {
                var m = allySide[i];
                if (m.Withdrawn || m.Convoy is not null || m.Army.Routing) continue;
                alliedSupport = ForceProfile.Combine(alliedSupport, cache.GetArmyProfile(m.Army.Id));
            }
            // Also count nearby allied armies already charging into this exact battle
            var allArmies = world.Armies;
            for (var i = 0; i < allArmies.Count; i++)
            {
                var a = allArmies[i];
                if (a.OwnerId == actorId || a.Routing || !world.AreAllied(actorId, a.OwnerId)) continue;
                if (a.Order == "Attacking" && a.TargetId == enemyTarget.Id && LogisticsWorld.Distance(a.Position, enemyTarget.Position) <= 180.0)
                    alliedSupport = ForceProfile.Combine(alliedSupport, cache.GetArmyProfile(a.Id));
            }

            var finalEnemyProfile = enemyCombined.TotalFighters > 0 ? enemyCombined : cache.GetArmyProfile(enemyTarget.Id);

            tasks.Add(new MilitaryTask(
                MilitaryTaskKind.AttackArmy,
                enemyTarget.Id,
                enemyTarget.Position,
                BasePriority: 0.84,
                ExpectedDefense: finalEnemyProfile,
                WallMultiplier: 1.0,
                IsSiege: false,
                PreferredPurpose: FormationPurpose.FastRaid,
                AttackObjective: AttackObjective.Raid,
                OasisMode: OasisMode.Capture,
                MaxAssignedArmies: 2,
                MissionTag: "Assist",
                AlliedBattleSupport: alliedSupport,
                AllyIsAttackerInBattle: alliedAtt,
                BattleRound: battle.Round,
                BattleSecondsUntilNextRound: Math.Max(0.0, battle.NextRound - world.ElapsedSeconds),
                IsActiveBattleAssist: true));
        }
    }

    private void GenerateCastleTasks(Guid actorId, double elapsed, IWorldReadContext world, WorldIntelCache cache, in StrategicPlan plan, VillageEconomy primaryHome, CrownKeepRole crownRole)
    {
        var castle = world.Castle;

        if (castle.Active)
        {
            var allyHolding = castle.Controller is { } holder && world.AreAllied(actorId, holder);
            var castleNode = cache.ThreatMap.CastleNode;
            var castleThreat = castleNode is not null ? NodeThreatMap.EvaluateNodeThreat(castleNode, actorId, world) : default;

            // Compute combined hostile force currently contesting Crown Keep AND coalition forces already converging against the holder
            var hostileProfile = ForceProfile.Empty;
            var coalitionSupport = cache.Coalition.GetAlliedSupport(actorId, castle.Id, castle.Position, world, cache).CombinedProfile;
            Army? challenger = null;
            var bestChallengerDist = double.MaxValue;
            var allArmies = world.Armies;
            for (var i = 0; i < allArmies.Count; i++)
            {
                var a = allArmies[i];
                if (a.Routing || a.Order == "Returning") continue;
                var d = LogisticsWorld.Distance(a.Position, castle.Position);
                if (world.AreAllied(actorId, a.OwnerId))
                {
                    if (a.OwnerId != actorId && d <= 220.0 && a.Order != "Capturing")
                    {
                        var ap = cache.GetArmyProfile(a.Id);
                        coalitionSupport = ForceProfile.Combine(in coalitionSupport, in ap);
                    }
                    continue;
                }
                // Count third-party anti-holder forces already assaulting the enemy castle holder as indirect pressure
                if (castle.Controller is { } cCtrl && !allyHolding && !world.AreAllied(cCtrl, a.OwnerId) && d <= 220.0)
                {
                    var thirdParty = cache.GetArmyProfile(a.Id);
                    coalitionSupport = ForceProfile.Combine(in coalitionSupport, ForceProfile.Scale(in thirdParty, 0.75));
                }
                if (d <= 420.0)
                {
                    if (d <= 120.0 && (castle.Controller is null || allyHolding || world.AreAllied(castle.Controller.Value, a.OwnerId)))
                    {
                        var p = cache.GetArmyProfile(a.Id);
                        hostileProfile = CombatEstimator.Combine(in hostileProfile, in p);
                    }
                    if (d < bestChallengerDist && world.CanAttackIntoActiveBattle(actorId, a))
                    {
                        bestChallengerDist = d;
                        challenger = a;
                    }
                }
            }

            if (!allyHolding || castle.Contested)
            {
                var enemyHolds = castle.Controller is not null && !allyHolding;
                var urgency = 0.86 + plan.CastleWeight * 0.14;
                if (enemyHolds && castle.Progress >= 210.0)
                    urgency = 1.70; // Imminent enemy match victory (<90s left) — ALL-IN stop the clock!
                else if (enemyHolds && castle.Progress >= 150.0)
                    urgency = 1.50; // Critical enemy Crown Keep lead — overrides every side battle!
                else if (enemyHolds && castle.Progress >= 90.0)
                    urgency = 1.25; // Enemy building dangerous Crown Keep timer!

                var isCastleEmergency = enemyHolds && castle.Progress >= 90.0;
                tasks.Add(new MilitaryTask(
                    MilitaryTaskKind.CastleContest,
                    castle.Id,
                    castle.Position,
                    BasePriority: urgency,
                    ExpectedDefense: hostileProfile,
                    WallMultiplier: 1.0,
                    IsSiege: false,
                    PreferredPurpose: FormationPurpose.CastleAssault,
                    AttackObjective: AttackObjective.Raid,
                    OasisMode: OasisMode.Capture,
                    MaxAssignedArmies: isCastleEmergency ? 8 : 4,
                    MissionTag: "Castle",
                    IsEmergency: isCastleEmergency,
                    IgnoreDangerSuppression: isCastleEmergency,
                    AlliedBattleSupport: coalitionSupport));
            }
            else if (challenger is not null)
            {
                var challengerSupport = cache.Coalition.GetAlliedSupport(actorId, challenger.Id, challenger.Position, world, cache).CombinedProfile;
                tasks.Add(new MilitaryTask(
                    MilitaryTaskKind.AttackArmy,
                    challenger.Id,
                    challenger.Position,
                    BasePriority: 0.88 + UtilityCurves.Linear(castleThreat.ThreatRatio, 0.2, 0.8) * 0.10,
                    ExpectedDefense: cache.GetArmyProfile(challenger.Id),
                    WallMultiplier: 1.0,
                    IsSiege: false,
                    PreferredPurpose: FormationPurpose.FastRaid,
                    AttackObjective: AttackObjective.Raid,
                    OasisMode: OasisMode.Capture,
                    MaxAssignedArmies: 2,
                    MissionTag: "CastleDef",
                    AlliedBattleSupport: challengerSupport));
            }
            else if (castle.Progress < 275.0 && crownRole != CrownKeepRole.Disruptor)
            {
                // Fortify Crown Keep if currently held by a thin garrison (< 45 allied fighters); Disruptor allies skip stacking on a safe Keep
                var alliedCastleFighters = 0;
                for (var i = 0; i < allArmies.Count; i++)
                {
                    var a = allArmies[i];
                    if (!a.Routing && a.Order != "Returning" && world.AreAllied(actorId, a.OwnerId)
                        && LogisticsWorld.Distance(a.Position, castle.Position) < 45.0)
                        alliedCastleFighters += CountFighters(a);
                }
                if (alliedCastleFighters < 45)
                {
                    tasks.Add(new MilitaryTask(
                        MilitaryTaskKind.CastleContest,
                        castle.Id,
                        castle.Position,
                        BasePriority: crownRole == CrownKeepRole.Anchor ? 0.84 : 0.78,
                        ExpectedDefense: ForceProfile.Empty,
                        WallMultiplier: 1.0,
                        IsSiege: false,
                        PreferredPurpose: FormationPurpose.Defense,
                        AttackObjective: AttackObjective.Raid,
                        OasisMode: OasisMode.Capture,
                        MaxAssignedArmies: 2,
                        MissionTag: "CastleGuard"));
                }
            }
        }
        else if (plan.Stance == StrategicStance.CastlePrep)
        {
            // Stage a strike army 180 units from Crown Keep toward our nearest owned village so it arrives the instant it unlocks!
            DistanceToNearestOwnedVillage(castle.Position, out var closestToCastle);
            var dx = closestToCastle.Village.Position.X - castle.Position.X;
            var dy = closestToCastle.Village.Position.Y - castle.Position.Y;
            var len = Math.Max(1.0, Math.Sqrt(dx * dx + dy * dy));
            var stagePos = new Position(
                castle.Position.X + (dx / len) * 180.0,
                castle.Position.Y + (dy / len) * 180.0);

            tasks.Add(new MilitaryTask(
                MilitaryTaskKind.CastlePrepMove,
                castle.Id,
                stagePos,
                BasePriority: 0.72 + plan.CastleWeight * 0.16,
                ExpectedDefense: ForceProfile.Empty,
                WallMultiplier: 1.0,
                IsSiege: false,
                PreferredPurpose: FormationPurpose.CastleAssault,
                AttackObjective: AttackObjective.Raid,
                OasisMode: OasisMode.Capture,
                MaxAssignedArmies: 2,
                MissionTag: "CastlePrep"));
        }
    }

    private double DistanceToNearestOwnedVillage(Position pos, out VillageEconomy nearest)
    {
        nearest = ownVillages[0];
        var best = LogisticsWorld.Distance(nearest.Village.Position, pos);
        for (var i = 1; i < ownVillages.Count; i++)
        {
            var d = LogisticsWorld.Distance(ownVillages[i].Village.Position, pos);
            if (d < best) { best = d; nearest = ownVillages[i]; }
        }
        return best;
    }

    private void GenerateOasisTasks(
        Guid actorId,
        double elapsed,
        in BotPersonalityProfile persProfile,
        in DifficultyProfile diffProfile,
        IWorldReadContext world,
        WorldIntelCache cache,
        EnemyModelMemory memory,
        in StrategicPlan plan,
        VillageEconomy primaryHome,
        Guid? coalitionFocusOwner,
        CrownKeepRole crownRole)
    {
        var shieldExpired = elapsed >= world.ProtectionUntilSeconds;
        var ownedOasisCount = cache.GetOwnerOwnedOasisCount(actorId);
        var castleUrgent = world.Castle.Active && !(world.Castle.Controller is { } holder && world.AreAllied(actorId, holder));

        // Diminishing returns by owned oasis count so bots expand smartly (2-4 oases) without mindless oasis spam
        var countModifier = ownedOasisCount switch
        {
            0 => 0.18,
            1 => 0.08,
            2 => -0.02,
            3 => -0.14,
            _ => -0.26
        };

        var oases = world.Oases;
        var allArmies = world.Armies;

        for (var i = 0; i < oases.Count; i++)
        {
            var oasis = oases[i];
            if (oasis.BurnedUntil > elapsed) continue;
            if (oasis.OwnerId is { } oid && world.AreAllied(actorId, oid)) continue;
            if (oasis.OwnerId is not null && !shieldExpired) continue;

            var distFromHome = DistanceToNearestOwnedVillage(oasis.Position, out var nearestVillage);
            if (distFromHome > 2400.0 && oasis.OwnerId is null) continue;

            var wheatLow = nearestVillage.FoodShortage || nearestVillage.Resources.Wheat < 500;
            // During urgent Crown Keep contest or Home Defense, skip non-critical distant oases
            if ((castleUrgent || plan.Stance == StrategicStance.Defend) && distFromHome > 1150.0 && !(wheatLow && oasis.Resource == ResourceType.Wheat))
                continue;

            // Team deconfliction: do not race an allied army already marching to capture the exact same neutral oasis
            if (oasis.OwnerId is null)
            {
                var allyClaiming = false;
                for (var a = 0; a < allArmies.Count; a++)
                {
                    var other = allArmies[a];
                    if (other.OwnerId != actorId && !other.Routing && world.AreAllied(actorId, other.OwnerId)
                        && other.Order == "Occupying" && other.OasisMode == OasisMode.Capture && other.TargetId == oasis.Id)
                    {
                        allyClaiming = true;
                        break;
                    }
                }
                if (allyClaiming) continue;
            }

            // Fair Fog-of-War oasis defense estimate (never peeks at hidden Guarding armies)
            var oasisEst = BotPerceptionView.EstimateOasisDefense(actorId, oasis, world, cache, memory);
            var counterHint = memory.GetCounterHint(actorId, world);
            var isHomeReclaim = oasis.OwnerId is not null && ownedOasisCount <= 1 && distFromHome <= 1250.0;

            // Decide Capture vs Burn: capture nearby/unowned oases; burn distant enemy oases when already well-supplied
            var mode = OasisMode.Capture;
            if (oasis.OwnerId is not null && distFromHome >= 1650.0
                && (persProfile.BasePersonality == BotPersonality.Aggressive || diffProfile.Difficulty == BotDifficulty.Hard || ownedOasisCount >= 2))
            {
                mode = OasisMode.Burn;
            }

            var allySupport = oasis.OwnerId is not null
                ? cache.Coalition.GetAlliedSupport(actorId, oasis.Id, oasis.Position, world, cache)
                : default;

            // Evaluate 4-resource deficit in the nearest owned village + accumulated oasis stockpile + local threat
            var res = nearestVillage.Resources;
            var avgRes = Math.Max(1.0, (res.Wood + res.Iron + res.Stone + res.Wheat) * 0.25);
            var targetRes = oasis.Resource switch
            {
                ResourceType.Wood => res.Wood,
                ResourceType.Iron => res.Iron,
                ResourceType.Stone => res.Stone,
                _ => res.Wheat
            };
            var deficitBonus = targetRes < avgRes * 0.72 ? 0.12 : 0.0;
            var wheatBonus = wheatLow && oasis.Resource == ResourceType.Wheat ? 0.16 : 0.0;
            var stockpileBonus = oasis.OwnerId is not null && oasis.Stock.Total >= 2500
                ? UtilityCurves.Linear(oasis.Stock.Total, 2500, 10000) * 0.10
                : 0.0;

            var oasisNode = cache.ThreatMap.FindNode(oasis.Id);
            var threatPenalty = oasisNode is not null
                ? NodeThreatMap.EvaluateNodeThreat(oasisNode, actorId, world).ThreatRatio * (isHomeReclaim ? 0.06 : 0.18)
                : 0.0;

            var distScore = UtilityCurves.InverseLinear(distFromHome, 250.0, 2200.0);
            var neutralBonus = oasis.OwnerId is null ? (shieldExpired ? 0.14 : 0.28) : 0.0;
            var reclaimBonus = isHomeReclaim ? 0.18 : 0.0;
            var levelBonus = UtilityCurves.Linear(oasis.Level, 0, 5) * 0.12;
            var grudgeBonus = oasis.OwnerId is { } enemyOwner ? Math.Min(0.18, memory.GetGrudge(enemyOwner) * 0.0025) : 0.0;
            var focusBonus = oasis.OwnerId is { } eo && coalitionFocusOwner == eo ? 0.08 : 0.0;
            var disruptorBonus = crownRole == CrownKeepRole.Disruptor && mode == OasisMode.Burn ? 0.12 : 0.0;
            var allyJoinBonus = allySupport.AlliedArmyCount > 0 ? (allySupport.IncludesHumanAlly ? 0.14 : 0.10) : 0.0;

            var rawPrio = 0.34 + distScore * 0.28 + neutralBonus + reclaimBonus + levelBonus + deficitBonus + wheatBonus
                + stockpileBonus + grudgeBonus + focusBonus + disruptorBonus + allyJoinBonus + countModifier + persProfile.OasisBias * 0.40 - threatPenalty;
            if (castleUrgent && !isHomeReclaim) rawPrio -= 0.14;
            var basePrio = UtilityCurves.Clamp01(rawPrio * (0.60 + plan.OasisWeight * 0.45));
            if (basePrio < 0.26) continue;

            // If enemy holds this oasis with cavalry (observed in memory), assemble a Spearman-heavy counter-force!
            var oasisPurpose = oasis.WallLevel >= 3
                ? FormationPurpose.Siege
                : oasis.OwnerId is not null && counterHint.NeedAntiCavalry
                    ? FormationPurpose.Defense
                    : FormationPurpose.OasisCapture;

            tasks.Add(new MilitaryTask(
                mode == OasisMode.Burn ? MilitaryTaskKind.BurnOasis : MilitaryTaskKind.CaptureOasis,
                oasis.Id,
                oasis.Position,
                BasePriority: basePrio,
                ExpectedDefense: oasisEst.Profile,
                WallMultiplier: oasisEst.WallMultiplier,
                IsSiege: oasis.WallLevel > 0,
                PreferredPurpose: oasisPurpose,
                AttackObjective: AttackObjective.Raid,
                OasisMode: mode,
                MaxAssignedArmies: isHomeReclaim || allySupport.AlliedArmyCount > 0 ? 2 : 1,
                MissionTag: mode == OasisMode.Burn ? "BurnOasis" : isHomeReclaim ? "ReclaimOasis" : "Oasis",
                IgnoreDangerSuppression: isHomeReclaim,
                AlliedBattleSupport: allySupport.CombinedProfile));
        }
    }

    private void GenerateCorridorInterceptionTasks(Guid actorId, IWorldReadContext world, WorldIntelCache cache, in StrategicPlan plan, CrownKeepRole crownRole)
    {
        var corridors = cache.ThreatMap.ActiveCorridors;
        var convoys = world.Convoys;
        for (var i = 0; i < corridors.Count; i++)
        {
            var c = corridors[i];
            if (!c.Loaded || world.AreAllied(actorId, c.OwnerId)) continue;

            // Verify convoy still exists and is not already in battle
            Convoy? live = null;
            for (var k = 0; k < convoys.Count; k++)
                if (convoys[k].Id == c.ConvoyId && !convoys[k].InBattle) { live = convoys[k]; break; }
            if (live is null) continue;

            var escortProfile = CombatEstimator.FromTroopStacks(live.Troops, 1);
            var disruptorBonus = crownRole == CrownKeepRole.Disruptor ? 0.14 : 0.0;
            var prio = UtilityCurves.Clamp01((0.52 + disruptorBonus + (c.Kind == ConvoyKind.Trade ? 0.14 : 0.08)) * (0.65 + plan.MilitaryWeight * 0.35));
            var convoyDest = c.Returning ? c.Start : c.End;

            tasks.Add(new MilitaryTask(
                MilitaryTaskKind.InterceptConvoy,
                live.Id,
                live.Position,
                BasePriority: prio,
                ExpectedDefense: escortProfile,
                WallMultiplier: 1.0,
                IsSiege: false,
                PreferredPurpose: FormationPurpose.Intercept,
                AttackObjective: AttackObjective.Raid,
                OasisMode: OasisMode.Capture,
                MaxAssignedArmies: 1,
                MissionTag: "Intercept",
                TargetSpeed: live.Speed,
                TargetDestination: convoyDest));
        }
    }

    private void GenerateFieldCombatTasks(Guid actorId, IWorldReadContext world, WorldIntelCache cache, EnemyModelMemory memory, in StrategicPlan plan, VillageEconomy primaryHome, Guid? coalitionFocusOwner)
    {
        var allArmies = world.Armies;
        for (var i = 0; i < allArmies.Count; i++)
        {
            var enemy = allArmies[i];
            if (enemy.Routing || world.AreAllied(actorId, enemy.OwnerId)) continue;
            if (enemy.Order == "Guarding" && enemy.DefendingSiteId is not null) continue; // Hidden guard in Fog-of-War
            if (!world.CanAttackIntoActiveBattle(actorId, enemy)) continue;

            var eProfile = cache.GetArmyProfile(enemy.Id);
            if (eProfile.TotalFighters < 6 || eProfile.ScoutCount >= eProfile.TotalFighters) continue;

            var allySupport = cache.Coalition.GetAlliedSupport(actorId, enemy.Id, enemy.Position, world, cache);
            var distFromHome = DistanceToNearestOwnedVillage(enemy.Position, out _);
            if (distFromHome > 1400.0 && enemy.CampRadius is null && allySupport.AlliedArmyCount == 0) continue;

            var isHostileCampNearHome = enemy.CampRadius is not null && distFromHome <= 750.0;
            var distScore = UtilityCurves.InverseLinear(distFromHome, 150.0, 1400.0);
            var grudgeBonus = Math.Min(0.16, memory.GetGrudge(enemy.OwnerId) * 0.0025);
            var focusBonus = coalitionFocusOwner == enemy.OwnerId ? 0.10 : 0.0;
            var allyAssistBonus = allySupport.AlliedArmyCount > 0 ? (allySupport.IncludesHumanAlly ? 0.18 : 0.12) : 0.0;
            var prio = UtilityCurves.Clamp01((0.44 + distScore * 0.28 + grudgeBonus + focusBonus + allyAssistBonus + (isHostileCampNearHome ? 0.22 : 0.0)) * (0.65 + plan.MilitaryWeight * 0.35));

            tasks.Add(new MilitaryTask(
                MilitaryTaskKind.AttackArmy,
                enemy.Id,
                enemy.Position,
                BasePriority: prio,
                ExpectedDefense: eProfile,
                WallMultiplier: 1.0,
                IsSiege: false,
                PreferredPurpose: FormationPurpose.FastRaid,
                AttackObjective: AttackObjective.Raid,
                OasisMode: OasisMode.Capture,
                MaxAssignedArmies: allySupport.AlliedArmyCount > 0 || eProfile.TotalFighters >= 45 ? 2 : 1,
                MissionTag: isHostileCampNearHome ? "ClearCamp" : allySupport.AlliedArmyCount > 0 ? "CoopEngage" : "Engage",
                AlliedBattleSupport: allySupport.CombinedProfile));
        }
    }

    private void GenerateVillageAttackTasks(
        Guid actorId,
        in BotPersonalityProfile persProfile,
        in DifficultyProfile diffProfile,
        in TribeStrategyProfile tribeProfile,
        IWorldReadContext world,
        WorldIntelCache cache,
        EnemyModelMemory memory,
        in StrategicPlan plan,
        VillageEconomy primaryHome,
        Guid? coalitionFocusOwner,
        CrownKeepRole crownRole)
    {
        var hasCatapults = HasAvailableUnitRole(actorId, UnitRole.Catapult, world, ownArmies);
        var hasGovernors = HasAvailableUnitRole(actorId, UnitRole.Governor, world, ownArmies);

        // Count how many distinct non-allied enemy villages exist so anti-dogpile only spreads when another target exists
        var enemyVillageCount = 0;
        foreach (var v in world.Villages.Values)
            if (!v.Ruined && v.Village.OwnerId != actorId && !world.AreAllied(actorId, v.Village.OwnerId)) enemyVillageCount++;

        foreach (var city in world.Villages.Values)
        {
            if (city.Ruined || city.Village.OwnerId == actorId || world.AreAllied(actorId, city.Village.OwnerId)) continue;

            // Skip cities currently besieged by a rival non-ally
            SiegeState? activeSiege = null;
            for (var s = 0; s < world.Sieges.Count; s++)
            {
                if (world.Sieges[s].Status == "Active" && world.Sieges[s].City == city)
                { activeSiege = world.Sieges[s]; break; }
            }
            if (activeSiege is not null && !world.AreAllied(actorId, activeSiege.Attacker.OwnerId)) continue;

            // Fair Fog-of-War perception: uses real ScoutedSiteIntel or public-cue heuristic (zero RawGarrison peeking!)
            var siteEst = BotPerceptionView.EstimateSettlementDefense(actorId, city, activeSiege, world, cache, memory, in diffProfile);
            var allySupport = cache.Coalition.GetAlliedSupport(actorId, city.Village.Id, city.Village.Position, world, cache);

            // Coalition synergy vs. anti-dogpile saturation:
            // - Join 1 ally (especially a human ally!) or an under-powered siege to achieve decisive 2v1 dominance.
            // - If >= 2 allies are ALREADY saturating this city AND another enemy village exists, spread pressure to open a 2nd front!
            var allyAlreadyOverwhelming = allySupport.AlliedArmyCount >= 2
                && (allySupport.CombinedProfile.TotalFighters >= 45
                    || CombatEstimator.EstimateBattle(allySupport.CombinedProfile, siteEst.Profile, siteEst.WallMultiplier, isSiege: true).WinConfidence >= 0.80);
            var oversaturated = allyAlreadyOverwhelming && enemyVillageCount >= 2 && !allySupport.IncludesHumanAlly;

            var dist = DistanceToNearestOwnedVillage(city.Village.Position, out _);
            var distScore = UtilityCurves.InverseLinear(dist, 400.0, 3200.0);
            var alliedSiegeBonus = oversaturated
                ? -0.26
                : activeSiege is not null ? 0.16
                : allySupport.AlliedArmyCount > 0 ? (allySupport.IncludesHumanAlly ? 0.20 : 0.14)
                : 0.0;
            var focusBonus = !oversaturated && coalitionFocusOwner == city.Village.OwnerId ? 0.12 : 0.0;
            var brokenTargetBonus = siteEst.IsBrokenTarget ? 0.26 : 0.0;
            var valueBonus = UtilityCurves.Linear(city.Village.Level, 1, 15) * 0.10;
            var scoutedBonus = siteEst.IsScouted ? 0.08 : 0.0;
            var grudgeBonus = Math.Min(0.24, memory.GetGrudge(city.Village.OwnerId) * 0.003);

            AttackObjective objective;
            FormationPurpose purpose;
            string tag;
            var conquestBonus = 0.0;
            if (activeSiege is not null)
            {
                objective = activeSiege.Objective == AttackObjective.Blockade ? AttackObjective.Raid : activeSiege.Objective;
                purpose = objective == AttackObjective.Raze ? FormationPurpose.Raze
                    : objective == AttackObjective.Conquest ? FormationPurpose.Conquest : FormationPurpose.Siege;
                tag = objective.ToString();
            }
            else if (hasGovernors && city.Village.Level >= 3 && dist <= 3000.0
                && (ownVillages.Count < 3 || persProfile.Archetype is BotArchetype.Conqueror or BotArchetype.Boomer or BotArchetype.Merchant))
            {
                // Prefer Conquest over Raze when we have Governor(s): conquering a province eliminates a rival AND doubles economy!
                objective = AttackObjective.Conquest;
                purpose = FormationPurpose.Conquest;
                tag = "Conquest";
                conquestBonus = 0.20
                    + (ownVillages.Count == 1 ? 0.08 : 0.0)
                    + (persProfile.Archetype == BotArchetype.Conqueror ? 0.06 : 0.0);
            }
            else if (hasCatapults && (plan.Stance == StrategicStance.AllInSiege || persProfile.BasePersonality == BotPersonality.Aggressive || diffProfile.Difficulty == BotDifficulty.Hard || siteEst.IsBrokenTarget))
            {
                objective = AttackObjective.Raze;
                purpose = FormationPurpose.Raze;
                tag = "Raze";
            }
            else
            {
                objective = AttackObjective.Raid;
                purpose = siteEst.WallMultiplier >= 1.20 ? FormationPurpose.Siege : FormationPurpose.FastRaid;
                tag = "Raid";
            }

            var disruptorBonus = crownRole == CrownKeepRole.Disruptor && objective == AttackObjective.Raid ? 0.10 : 0.0;
            var styleBias = objective == AttackObjective.Raid
                ? (persProfile.RaidBias + tribeProfile.EarlyRaidBias) * 0.45
                : persProfile.SiegeBias * 0.55;
            var prio = UtilityCurves.Clamp01((0.38 + distScore * 0.26 + alliedSiegeBonus + focusBonus + disruptorBonus + brokenTargetBonus + valueBonus + scoutedBonus + grudgeBonus + conquestBonus + styleBias) * (0.55 + plan.SiegeWeight * 0.45));
            tasks.Add(new MilitaryTask(
                objective == AttackObjective.Raid ? MilitaryTaskKind.RaidVillage : MilitaryTaskKind.SiegeVillage,
                city.Village.Id,
                city.Village.Position,
                BasePriority: prio,
                ExpectedDefense: siteEst.Profile,
                WallMultiplier: siteEst.WallMultiplier,
                IsSiege: true,
                PreferredPurpose: purpose,
                AttackObjective: objective,
                OasisMode: OasisMode.Capture,
                MaxAssignedArmies: siteEst.IsBrokenTarget || allySupport.AlliedArmyCount > 0 ? 3 : 2,
                MissionTag: tag,
                IgnoreDangerSuppression: siteEst.IsBrokenTarget || allySupport.IncludesHumanAlly,
                AlliedBattleSupport: allySupport.CombinedProfile));

            // Companion RaidVillage task so field armies without Governors/Catapults AND newly conquered 2nd/3rd villages can still strike
            if (objective is AttackObjective.Conquest or AttackObjective.Raze)
            {
                tasks.Add(new MilitaryTask(
                    MilitaryTaskKind.RaidVillage,
                    city.Village.Id,
                    city.Village.Position,
                    BasePriority: Math.Max(0.25, prio - 0.06),
                    ExpectedDefense: siteEst.Profile,
                    WallMultiplier: siteEst.WallMultiplier,
                    IsSiege: true,
                    PreferredPurpose: siteEst.WallMultiplier >= 1.20 ? FormationPurpose.Siege : FormationPurpose.FastRaid,
                    AttackObjective: AttackObjective.Raid,
                    OasisMode: OasisMode.Capture,
                    MaxAssignedArmies: siteEst.IsBrokenTarget || allySupport.AlliedArmyCount > 0 ? 3 : 2,
                    MissionTag: "Raid",
                    IgnoreDangerSuppression: siteEst.IsBrokenTarget || allySupport.IncludesHumanAlly,
                    AlliedBattleSupport: allySupport.CombinedProfile));
            }
        }
    }

    private void GenerateCorridorCampTasks(Guid actorId, BotDifficulty difficulty, IWorldReadContext world, WorldIntelCache cache, in StrategicPlan plan, CrownKeepRole crownRole)
    {
        var maxCamps = difficulty == BotDifficulty.Hard ? 2 : 1;
        var currentCamps = 0;
        for (var i = 0; i < ownArmies.Count; i++)
            if (ownArmies[i].CampRadius is not null || ownArmies[i].Order == "Camping") currentCamps++;
        if (currentCamps >= maxCamps) return;

        // Place camps directly on real active enemy convoy corridors!
        var corridors = cache.ThreatMap.ActiveCorridors;
        for (var i = 0; i < corridors.Count; i++)
        {
            var c = corridors[i];
            if (world.AreAllied(actorId, c.OwnerId)) continue;
            var dist = LogisticsWorld.Distance(c.Start, c.End);
            if (dist < 260.0) continue;

            // Midpoint along the active convoy route
            var campPos = new Position(
                Math.Clamp((c.Start.X + c.End.X) * 0.5, LogisticsWorld.MapMinimum + 100, LogisticsWorld.MapMaximum - 100),
                Math.Clamp((c.Start.Y + c.End.Y) * 0.5, LogisticsWorld.MapMinimum + 100, LogisticsWorld.MapMaximum - 100));

            // Keep away from friendly villages and existing friendly camps
            var tooClose = false;
            foreach (var v in world.Villages.Values)
            {
                if (!v.Ruined && world.AreAllied(actorId, v.Village.OwnerId)
                    && LogisticsWorld.Distance(v.Village.Position, campPos) < 180.0)
                { tooClose = true; break; }
            }
            if (tooClose) continue;

            var disruptorBonus = crownRole == CrownKeepRole.Disruptor ? 0.12 : 0.0;
            tasks.Add(new MilitaryTask(
                MilitaryTaskKind.CampCorridor,
                c.ConvoyId,
                campPos,
                BasePriority: UtilityCurves.Clamp01((0.46 + disruptorBonus) * (0.60 + plan.MilitaryWeight * 0.40)),
                ExpectedDefense: ForceProfile.Empty,
                WallMultiplier: 1.0,
                IsSiege: false,
                PreferredPurpose: FormationPurpose.OasisCapture,
                AttackObjective: AttackObjective.Raid,
                OasisMode: OasisMode.Capture,
                MaxAssignedArmies: 1,
                MissionTag: "Camp"));
            break; // One best corridor camp candidate per turn
        }
    }

    private void GenerateScoutingTasks(Guid actorId, double elapsed, in DifficultyProfile diffProfile, IWorldReadContext world, EnemyModelMemory memory, VillageEconomy primaryHome)
    {
        for (var i = 0; i < ownArmies.Count; i++)
            if (ownArmies[i].Order == "Scouting") return;

        // Prioritize closest / highest-grudge unscouted enemy village or oasis to lift Fog-of-War before attacking!
        Guid? bestTargetId = null;
        Position bestPos = default;
        var bestScore = double.NegativeInfinity;

        foreach (var city in world.Villages.Values)
        {
            if (city.Ruined || city.Village.OwnerId == actorId || world.AreAllied(actorId, city.Village.OwnerId)) continue;
            if (BotPerceptionView.TryGetSharedScoutedSite(actorId, city.Village.Id, world, out _)) continue;
            var d = DistanceToNearestOwnedVillage(city.Village.Position, out _);
            var s = memory.GetGrudge(city.Village.OwnerId) * 12.0 - d;
            if (s > bestScore) { bestScore = s; bestTargetId = city.Village.Id; bestPos = city.Village.Position; }
        }

        // Also evaluate nearby enemy-occupied oases in the SAME scouting pool (don't wait until 100% of villages are scouted!)
        if (elapsed >= world.ProtectionUntilSeconds)
        {
            var oases = world.Oases;
            for (var i = 0; i < oases.Count; i++)
            {
                var o = oases[i];
                if (o.OwnerId is null || o.OwnerId == actorId || world.AreAllied(actorId, o.OwnerId.Value)) continue;
                if (o.BurnedUntil > elapsed || BotPerceptionView.TryGetSharedScoutedSite(actorId, o.Id, world, out _)) continue;
                var d = DistanceToNearestOwnedVillage(o.Position, out _);
                if (d > 1400.0) continue;
                var s = memory.GetGrudge(o.OwnerId.Value) * 14.0 + 300.0 - d;
                if (s > bestScore) { bestScore = s; bestTargetId = o.Id; bestPos = o.Position; }
            }
        }

        if (bestTargetId is { } tid)
        {
            tasks.Add(new MilitaryTask(
                MilitaryTaskKind.ScoutSite,
                tid,
                bestPos,
                BasePriority: diffProfile.Difficulty == BotDifficulty.Hard ? 0.72 : diffProfile.Difficulty == BotDifficulty.Normal ? 0.62 : 0.42,
                ExpectedDefense: ForceProfile.Empty,
                WallMultiplier: 1.0,
                IsSiege: false,
                PreferredPurpose: FormationPurpose.Scout,
                AttackObjective: AttackObjective.Raid,
                OasisMode: OasisMode.Capture,
                MaxAssignedArmies: 1,
                MissionTag: "Scout"));
        }
    }

    private bool CanDraftIntoWave(Army army, MilitaryTask task, double elapsed, BotBlackboard blackboard)
    {
        if (assignedThisTurn.Contains(army.Id)) return false;
        if (task.TargetId is { } tid && army.TargetId == tid) return false;

        var hasAssign = blackboard.ArmyAssignments.TryGetValue(army.Id, out var assign);
        var commitActive = hasAssign && elapsed < assign!.MinCommitUntil;

        // Non-emergency waves MUST NEVER yank armies already executing an active mission (prevents 0.5s target thrashing!)
        if (!task.IsEmergency)
        {
            if (army.Order is "Idle" or "Camped") return true;
            if (army.Order == "Marching" && !commitActive) return true;
            return false;
        }

        // Emergency waves may draft uncommitted/non-emergency armies, but NEVER yank an army already locked on another emergency!
        if (commitActive && IsEmergencyKind(assign!.Kind)) return false;
        return true;
    }

    private int TryExecuteCoordinatedWave(
        Guid actorId,
        double elapsed,
        in DifficultyProfile diffProfile,
        BotPersonality personality,
        IWorldReadContext world,
        WorldIntelCache cache,
        BotBlackboard blackboard,
        BotCommandDispatcher dispatcher,
        int maxFieldArmies,
        int maxTotalArmies,
        ref int activeFieldCount,
        ref int dispatchesDone)
    {
        var difficulty = diffProfile.Difficulty;
        var reserveBase = personality == BotPersonality.Defensive ? 10 : 6;
        var lastVillageBesieged = ownVillages.Count <= 1 && ownVillages[0].Besieged;
        var allowNormalWave = elapsed >= blackboard.NextWaveLaunchAt;

        MilitaryTask? bestWaveTask = null;
        var bestWaveScore = 0.0;
        var bestHasSpecialistArmy = false;

        // First pick the highest-priority target that NO single free army or single village can beat solo,
        // but our COMBINED uncommitted multi-army + multi-village wave CAN defeat decisively!
        for (var t = 0; t < tasks.Count; t++)
        {
            var task = tasks[t];
            if (task.ExpectedDefense.TotalFighters <= 0) continue;
            if (!task.IsEmergency && !allowNormalWave) continue;
            if (task.Kind is not (MilitaryTaskKind.SiegeVillage or MilitaryTaskKind.RaidVillage or MilitaryTaskKind.AttackArmy
                or MilitaryTaskKind.DefendHome or MilitaryTaskKind.ReinforceAlly or MilitaryTaskKind.CastleContest))
                continue;
            if (task.TargetId is { } checkTid && reservedTargetCounts.GetValueOrDefault(checkTid) >= Math.Max(2, task.MaxAssignedArmies))
                continue;

            var desperateLastStand = lastVillageBesieged && task.Kind == MilitaryTaskKind.DefendHome;
            var minConf = desperateLastStand ? 0.0
                : task.IsEmergency ? 0.45
                : task.Kind == MilitaryTaskKind.CastleContest ? 0.50
                : diffProfile.MinOffensiveWinConfidence;

            // Skip if existing allied support alone already wins
            if (!desperateLastStand && task.AlliedBattleSupport.TotalFighters > 0
                && CombatEstimator.EstimateBattle(task.AlliedBattleSupport, task.ExpectedDefense, task.WallMultiplier, task.IsSiege).WinConfidence >= minConf)
                continue;

            var soloCanWin = false;
            var combined = task.AlliedBattleSupport;
            var contributors = 0;
            var needGov = task.Kind == MilitaryTaskKind.SiegeVillage && task.AttackObjective == AttackObjective.Conquest;
            var needCat = task.Kind == MilitaryTaskKind.SiegeVillage && task.AttackObjective == AttackObjective.Raze;
            var hasSpecialist = !needGov && !needCat;

            var taskSupport = task.AlliedBattleSupport;
            for (var i = 0; i < availableArmies.Count; i++)
            {
                var army = availableArmies[i];
                if (!CanDraftIntoWave(army, task, elapsed, blackboard)) continue;
                var p = cache.GetOrComputeArmyProfile(army, world);
                if (p.TotalFighters < (desperateLastStand ? 10 : 15) || p.ScoutCount >= p.TotalFighters) continue;
                if (LogisticsWorld.Distance(army.Position, task.Position) > 2200.0) continue;

                var soloEff = taskSupport.TotalFighters > 0 ? CombatEstimator.Combine(in p, in taskSupport) : p;
                if (!desperateLastStand && CombatEstimator.EstimateBattle(soloEff, task.ExpectedDefense, task.WallMultiplier, task.IsSiege).WinConfidence >= minConf)
                { soloCanWin = true; break; }

                combined = CombatEstimator.Combine(in combined, in p);
                contributors++;
                if (needGov && p.GovernorCount > 0) hasSpecialist = true;
                if (needCat && p.CatapultCount > 0) hasSpecialist = true;
            }
            if (soloCanWin) continue;

            var spareFieldSlots = Math.Max(0, Math.Min(maxFieldArmies - activeFieldCount, maxTotalArmies - (ownArmies.Count + dispatchesDone)));
            var villageContributors = 0;
            for (var v = 0; v < ownVillages.Count && villageContributors < spareFieldSlots; v++)
            {
                var city = ownVillages[v];
                if (city.Besieged || city.Relocating) continue;
                // Preserve DefendHome sally-out guard: threatened village itself never sallies out into an open-field wave!
                if (task.Kind == MilitaryTaskKind.DefendHome && task.SecondaryTargetId == city.Village.Id) continue;

                var gp = cache.GetVillageGarrisonProfile(city.Village.Id);
                var fighters = gp.TotalFighters - gp.ScoutCount;
                var reserve = task.IsEmergency ? 0 : reserveBase;
                var usable = Math.Min(Math.Max(0, fighters - reserve), (int)(fighters * 0.78));
                if (usable < 18) continue;

                var scaled = ForceProfile.Scale(in gp, Math.Clamp(usable / (double)Math.Max(1, gp.TotalFighters), 0.0, 0.85));
                var soloEff = taskSupport.TotalFighters > 0 ? CombatEstimator.Combine(in scaled, in taskSupport) : scaled;
                if (!desperateLastStand && CombatEstimator.EstimateBattle(soloEff, task.ExpectedDefense, task.WallMultiplier, task.IsSiege).WinConfidence >= minConf)
                { soloCanWin = true; break; }

                combined = CombatEstimator.Combine(in combined, in scaled);
                contributors++;
                villageContributors++;
                if (needGov && gp.GovernorCount > 0) hasSpecialist = true;
                if (needCat && gp.CatapultCount > 0) hasSpecialist = true;
            }

            if (soloCanWin || contributors < 2 || !hasSpecialist) continue;

            var waveEst = CombatEstimator.EstimateBattle(combined, task.ExpectedDefense, task.WallMultiplier, task.IsSiege);
            if (waveEst.WinConfidence < minConf) continue;

            var score = task.BasePriority * (0.55 + waveEst.WinConfidence * 0.45) + (task.IsEmergency ? 0.30 : 0.0);
            if (score > bestWaveScore)
            {
                bestWaveScore = score;
                bestWaveTask = task;
                bestHasSpecialistArmy = hasSpecialist;
            }
        }

        if (bestWaveTask is null || !bestHasSpecialistArmy) return 0;

        // Gather actual participating armies and planned village formations for the winning wave target
        waveArmyBuffer.Clear();
        waveVillageBuffer.Clear();
        var waveTask = bestWaveTask;
        var waveLastStand = lastVillageBesieged && waveTask.Kind == MilitaryTaskKind.DefendHome;
        var waveNeedGov = waveTask.Kind == MilitaryTaskKind.SiegeVillage && waveTask.AttackObjective == AttackObjective.Conquest;
        var waveNeedCat = waveTask.Kind == MilitaryTaskKind.SiegeVillage && waveTask.AttackObjective == AttackObjective.Raze;

        for (var i = 0; i < availableArmies.Count; i++)
        {
            var army = availableArmies[i];
            if (!CanDraftIntoWave(army, waveTask, elapsed, blackboard)) continue;
            var p = cache.GetOrComputeArmyProfile(army, world);
            if (p.TotalFighters < (waveLastStand ? 10 : 15) || p.ScoutCount >= p.TotalFighters) continue;
            if (LogisticsWorld.Distance(army.Position, waveTask.Position) > 2200.0) continue;
            waveArmyBuffer.Add(army);
        }

        var maxWaveDispatches = Math.Max(0, Math.Min(maxFieldArmies - activeFieldCount, maxTotalArmies - (ownArmies.Count + dispatchesDone)));
        for (var v = 0; v < ownVillages.Count && waveVillageBuffer.Count < maxWaveDispatches; v++)
        {
            var city = ownVillages[v];
            if (city.Besieged || city.Relocating) continue;
            if (waveTask.Kind == MilitaryTaskKind.DefendHome && waveTask.SecondaryTargetId == city.Village.Id) continue;

            var gp = cache.GetVillageGarrisonProfile(city.Village.Id);
            var fighters = gp.TotalFighters - gp.ScoutCount;
            var reserve = waveTask.IsEmergency ? 0 : reserveBase;
            var maxF = Math.Max(18, (int)(fighters * 0.88));
            if (fighters - reserve < 18) continue;

            var purpose = waveTask.PreferredPurpose;
            var planned = FormationPlanner.PlanFormation(city, waveTask.Position, purpose, maxF, 18, reserve, difficulty);
            if (planned is null && purpose is FormationPurpose.Conquest or FormationPurpose.Raze or FormationPurpose.FastRaid)
                planned = FormationPlanner.PlanFormation(city, waveTask.Position, FormationPurpose.OasisCapture, maxF, 18, reserve, difficulty);
            if (planned is not null)
                waveVillageBuffer.Add((city, planned));
        }

        if (waveArmyBuffer.Count + waveVillageBuffer.Count < 2) return 0;

        // Re-verify actual planned wave combat confidence before committing!
        var actualCombined = waveTask.AlliedBattleSupport;
        for (var i = 0; i < waveArmyBuffer.Count; i++)
        {
            var ap = cache.GetOrComputeArmyProfile(waveArmyBuffer[i], world);
            actualCombined = CombatEstimator.Combine(in actualCombined, in ap);
        }
        for (var i = 0; i < waveVillageBuffer.Count; i++)
            actualCombined = CombatEstimator.Combine(in actualCombined, waveVillageBuffer[i].Plan.Profile);

        var requiredConf = waveLastStand ? 0.0
            : waveTask.IsEmergency ? 0.45
            : waveTask.Kind == MilitaryTaskKind.CastleContest ? 0.50
            : diffProfile.MinOffensiveWinConfidence;
        if (CombatEstimator.EstimateBattle(actualCombined, waveTask.ExpectedDefense, waveTask.WallMultiplier, waveTask.IsSiege).WinConfidence < requiredConf)
            return 0;

        var launched = 0;

        // Dispatch specialist-carrying armies/villages FIRST so CityObjectives.cs lets non-specialist partner armies join the same Conquest/Raze wave!
        bool IsSpecialistArmy(Army a)
        {
            var p = cache.GetOrComputeArmyProfile(a, world);
            return (waveNeedGov && p.GovernorCount > 0) || (waveNeedCat && p.CatapultCount > 0);
        }
        bool IsSpecialistPlan(PlannedFormation pf) =>
            (waveNeedGov && pf.Profile.GovernorCount > 0) || (waveNeedCat && pf.Profile.CatapultCount > 0);

        for (var pass = 0; pass < 2; pass++)
        {
            var wantSpec = pass == 0;
            for (var i = 0; i < waveArmyBuffer.Count; i++)
            {
                var army = waveArmyBuffer[i];
                if (assignedThisTurn.Contains(army.Id)) continue;
                var isSpec = IsSpecialistArmy(army);
                if (isSpec != wantSpec) continue;

                var execTask = waveTask;
                if (waveTask.Kind == MilitaryTaskKind.SiegeVillage && !isSpec && launched == 0)
                    execTask = waveTask with { Kind = MilitaryTaskKind.RaidVillage, AttackObjective = AttackObjective.Raid };

                if (ExecuteArmyTask(army, execTask, actorId, difficulty, world, dispatcher))
                {
                    assignedThisTurn.Add(army.Id);
                    launched++;
                    if (waveTask.TargetId is { } tid)
                        reservedTargetCounts[tid] = reservedTargetCounts.GetValueOrDefault(tid) + 1;
                    blackboard.ArmyAssignments[army.Id] = new ArmyAssignment(
                        execTask.Kind, execTask.TargetId, execTask.Position, elapsed, elapsed + 15.0, bestWaveScore, "Wave");
                }
            }

            for (var i = 0; i < waveVillageBuffer.Count; i++)
            {
                var (city, planned) = waveVillageBuffer[i];
                if (dispatchedVillagesThisTurn.Contains(city.Village.Id)) continue;
                var isSpec = IsSpecialistPlan(planned);
                if (isSpec != wantSpec) continue;

                var execTask = waveTask;
                if (waveTask.Kind == MilitaryTaskKind.SiegeVillage && !isSpec && launched == 0)
                    execTask = waveTask with { Kind = MilitaryTaskKind.RaidVillage, AttackObjective = AttackObjective.Raid };

                var res = DispatchTaskFromVillage(city, execTask, planned, actorId, difficulty, dispatcher);
                if (res.Accepted)
                {
                    dispatchedVillagesThisTurn.Add(city.Village.Id);
                    dispatchesDone++;
                    activeFieldCount++;
                    launched++;
                    if (waveTask.TargetId is { } tid)
                        reservedTargetCounts[tid] = reservedTargetCounts.GetValueOrDefault(tid) + 1;
                    if (res.EntityId is { } newId)
                    {
                        blackboard.ArmyAssignments[newId] = new ArmyAssignment(
                            execTask.Kind, execTask.TargetId, execTask.Position, elapsed, elapsed + 15.0, bestWaveScore, "Wave");
                    }
                }
            }
        }

        if (launched >= 2)
            blackboard.NextWaveLaunchAt = elapsed + 10.0;

        return launched;
    }

    private void RecycleIdleArmies(
        Guid actorId,
        double elapsed,
        IWorldReadContext world,
        WorldIntelCache cache,
        BotBlackboard blackboard,
        BotCommandDispatcher dispatcher)
    {
        for (var i = 0; i < availableArmies.Count; i++)
        {
            var army = availableArmies[i];
            if (assignedThisTurn.Contains(army.Id)) continue;
            if (army.Routing || world.IsArmyEngaged(army) || IsLockedCastleHolder(army, actorId, world)) continue;

            var staleCamp = army.Order == "Camped"
                && blackboard.CampQuietSince.TryGetValue(army.Id, out var quietSince)
                && elapsed - quietSince >= 75.0;
            if (army.Order != "Idle" && !staleCamp) continue;

            var profile = cache.GetOrComputeArmyProfile(army, world);
            if (profile.TotalFighters <= 0 || profile.ScoutCount >= profile.TotalFighters) continue;

            var distToNearest = DistanceToNearestOwnedVillage(army.Position, out _);
            var lootFullAway = distToNearest > 35.0 && (army.LootSpace <= 50.0 || army.Loot.Total >= 1500);
            var depleted = profile.TotalFighters < 22;

            // Give healthy, non-loot-full Idle armies a brief 4s grace window so nearby idle armies can merge/form waves before returning home
            if (!depleted && !lootFullAway && !staleCamp)
            {
                if (!blackboard.ArmyIdleSince.TryGetValue(army.Id, out var idleSince))
                {
                    blackboard.ArmyIdleSince[army.Id] = elapsed;
                    continue;
                }
                if (elapsed - idleSince < 4.0) continue;
            }

            // Find nearest owned non-ruined, unbesieged, non-relocating village to merge troops & deposit loot
            VillageEconomy? nearestSafe = null;
            var bestDist = double.MaxValue;
            for (var v = 0; v < ownVillages.Count; v++)
            {
                var cand = ownVillages[v];
                if (cand.Besieged || cand.Relocating) continue;
                var d = LogisticsWorld.Distance(army.Position, cand.Village.Position);
                if (d < bestDist)
                {
                    bestDist = d;
                    nearestSafe = cand;
                }
            }

            if (nearestSafe is not null && dispatcher.MergeArmies(actorId, nearestSafe.Village.Id, [army.Id]).Accepted)
            {
                blackboard.MergeOrdersCount++;
                blackboard.CampQuietSince.Remove(army.Id);
                blackboard.ArmyIdleSince.Remove(army.Id);
                blackboard.ArmyAssignments[army.Id] = new ArmyAssignment(
                    MilitaryTaskKind.MergeRegroup, nearestSafe.Village.Id, nearestSafe.Village.Position, elapsed, elapsed + 8.0, 0.50, "Recycle");
            }
            else if (world.Villages.TryGetValue(army.HomeVillageId, out var homeVillage)
                && !homeVillage.Ruined && !homeVillage.Besieged && homeVillage.Village.OwnerId == actorId
                && dispatcher.RecallArmy(actorId, army.Id).Accepted)
            {
                // NEVER call RecallArmy when home is Besieged — doing so triggers blockedReturn and freezes the army forever!
                blackboard.CampQuietSince.Remove(army.Id);
                blackboard.ArmyIdleSince.Remove(army.Id);
                blackboard.ArmyAssignments.Remove(army.Id);
            }
        }
    }

    private bool AssignExistingArmy(
        Army army,
        Guid actorId,
        double elapsed,
        in DifficultyProfile diffProfile,
        IWorldReadContext world,
        WorldIntelCache cache,
        BotBlackboard blackboard,
        in StrategicPlan plan,
        BotCommandDispatcher dispatcher)
    {
        var profile = cache.GetOrComputeArmyProfile(army, world);
        var isScoutArmy = profile.ScoutCount > 0 && profile.ScoutCount >= profile.TotalFighters;
        var lastVillageBesieged = ownVillages.Count <= 1 && ownVillages[0].Besieged;

        var hasPrev = blackboard.ArmyAssignments.TryGetValue(army.Id, out var prev);
        var isStillExecutingOrder = army.Order is not ("Idle" or "Guarding" or "Camped");
        var lockedByCommit = hasPrev && isStillExecutingOrder && elapsed < prev!.MinCommitUntil;

        MilitaryTask? bestTask = null;
        var bestScore = 0.0;

        for (var i = 0; i < tasks.Count; i++)
        {
            var task = tasks[i];
            if (isScoutArmy && task.Kind != MilitaryTaskKind.ScoutSite) continue;
            if (!isScoutArmy && task.Kind == MilitaryTaskKind.ScoutSite) continue;

            // Check specialist prerequisites for city conquest/raze (allow joining if an ally already brings the specialist!)
            if (task.Kind == MilitaryTaskKind.SiegeVillage)
            {
                if (task.AttackObjective == AttackObjective.Raze && profile.CatapultCount <= 0 && task.AlliedBattleSupport.CatapultCount <= 0) continue;
                if (task.AttackObjective == AttackObjective.Conquest && profile.GovernorCount <= 0 && task.AlliedBattleSupport.GovernorCount <= 0) continue;
            }

            // Respect reservation cap unless this army is ALREADY committed to this same TargetId (prevents self-deadlock on Kind transitions!)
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
                bestTask = evalTask;
            }
        }

        if (bestTask is null || bestScore < 0.25) return false;

        // Anti-Ping-Pong guard: if still actively marching toward the exact same TargetId (and not upgrading CastlePrep -> CastleContest or Raid -> Siege), keep marching!
        var isTargetUpgrade = hasPrev && prev!.TargetId == bestTask.TargetId && (
            (prev.Kind == MilitaryTaskKind.CastlePrepMove && bestTask.Kind == MilitaryTaskKind.CastleContest)
            || (prev.Kind == MilitaryTaskKind.RaidVillage && bestTask.Kind == MilitaryTaskKind.SiegeVillage));
        if (isStillExecutingOrder && !isTargetUpgrade && bestTask.TargetId is { } curTid
            && (army.TargetId == curTid || (hasPrev && prev!.TargetId == curTid)))
            return true;

        var prevIsEmergency = hasPrev && IsEmergencyKind(prev!.Kind);
        if (lockedByCommit && (!bestTask.IsEmergency || prevIsEmergency) && bestScore < prev!.Score + 0.25)
            return true;

        if (!ExecuteArmyTask(army, bestTask, actorId, diffProfile.Difficulty, world, dispatcher))
            return false;

        // Release old target reservation if switching away from a different target
        if (isStillExecutingOrder && army.TargetId is { } oldTid && oldTid != bestTask.TargetId
            && reservedTargetCounts.TryGetValue(oldTid, out var oldCount) && oldCount > 0)
            reservedTargetCounts[oldTid] = oldCount - 1;

        // Reserve target and commit for 10-15 seconds so armies follow through cleanly without 0.5s thrashing
        if (bestTask.TargetId is { } assignedTid && (!isStillExecutingOrder || army.TargetId != assignedTid))
            reservedTargetCounts[assignedTid] = reservedTargetCounts.GetValueOrDefault(assignedTid) + 1;
        if (bestTask.Kind == MilitaryTaskKind.ScoutSite)
            blackboard.NextScoutDispatchAt = elapsed + diffProfile.ScoutIntervalSeconds;

        blackboard.CampQuietSince.Remove(army.Id);
        blackboard.ArmyIdleSince.Remove(army.Id);
        var commitDuration = bestTask.Kind is MilitaryTaskKind.InterceptConvoy or MilitaryTaskKind.AttackArmy ? 10.0 : 15.0;
        blackboard.ArmyAssignments[army.Id] = new ArmyAssignment(
            bestTask.Kind,
            bestTask.TargetId,
            bestTask.Position,
            elapsed,
            elapsed + commitDuration,
            bestScore,
            bestTask.MissionTag);
        return true;
    }

    private static double ScoreArmyForTask(Army army, ForceProfile profile, MilitaryTask task, bool isCurrentAssignment, in DifficultyProfile diffProfile, double elapsed, BotBlackboard blackboard, bool lastVillageBesieged = false)
    {
        if (task.Kind == MilitaryTaskKind.ScoutSite)
            return UtilityCurves.ApplyHysteresis(task.BasePriority, isCurrentAssignment, 0.20);

        // If this fast wing just kited away from a threat, do not send it straight back through that same threat point!
        if (!task.IsEmergency && blackboard.RecentKiteAvoidance.TryGetValue(army.Id, out var avoid) && elapsed < avoid.Until)
        {
            if (LogisticsWorld.Distance(task.Position, avoid.ThreatPos) <= 280.0
                || PointToSegmentDistance(avoid.ThreatPos, army.Position, task.Position) <= 180.0)
                return 0.0;
        }

        // Let loot-full Idle armies deposit their plunder into the nearest village unless a genuine emergency demands them
        if (army.Order == "Idle" && !task.IsEmergency && (army.LootSpace <= 50.0 || army.Loot.Total >= 1500)
            && task.BasePriority < 0.80)
            return 0.0;

        var dist = LogisticsWorld.Distance(army.Position, task.Position);
        var distFactor = UtilityCurves.InverseLinear(dist, 120.0, 2800.0);

        // Exact pursuit/intercept physics: NEVER order a slow army to endlessly chase a faster moving convoy it cannot catch!
        if (task.Kind == MilitaryTaskKind.InterceptConvoy && task.TargetSpeed > 0.0 && task.TargetDestination is { } cDest)
        {
            if (!CanCatchMovingTarget(army.Position, army.Speed, task.Position, cDest, task.TargetSpeed))
                return 0.0;
        }

        // Do not trickle tiny detached stacks (< 22 fighters) into major brawls; let them take undefended oases, intercept convoys, or recycle/merge first
        if (!task.IsEmergency && profile.TotalFighters < 22
            && task.Kind is MilitaryTaskKind.CastleContest or MilitaryTaskKind.CastlePrepMove or MilitaryTaskKind.RaidVillage or MilitaryTaskKind.SiegeVillage or MilitaryTaskKind.ReinforceAlly)
            return 0.0;

        // Combat viability gate via CombatEstimator (with battle-duration ETA check for active battle reinforcements!)
        var combatFactor = 1.0;
        if (task.IsActiveBattleAssist && task.ExpectedDefense.TotalFighters > 0)
        {
            if (!EvaluateBattleAssistViability(profile, dist, army.Speed, task, in diffProfile, out var assistWinConf))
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
            var minConfidence = desperateLastStand ? 0.0
                : desperateCastleStop ? (task.BasePriority >= 1.65 ? 0.0 : 0.10)
                : task.IsEmergency ? 0.28
                : task.AlliedBattleSupport.TotalFighters > 0 ? 0.36
                : task.Kind == MilitaryTaskKind.CastleContest ? 0.42
                : diffProfile.MinOffensiveWinConfidence;
            if (est.WinConfidence < minConfidence) return 0.0;
            combatFactor = (desperateCastleStop || desperateLastStand) ? (0.75 + est.WinConfidence * 0.25) : (0.45 + est.WinConfidence * 0.55);
        }
        else if (task.Kind is MilitaryTaskKind.RaidVillage or MilitaryTaskKind.SiegeVillage && profile.TotalFighters < 16)
        {
            return 0.0;
        }

        // Speed bonus for fast wings intercepting convoys or raiding
        var speedMatchBonus = 0.0;
        if (task.PreferredPurpose is FormationPurpose.Intercept or FormationPurpose.FastRaid && profile.MinSpeed >= 30.0)
            speedMatchBonus = 0.12;
        if (task.PreferredPurpose is FormationPurpose.Siege or FormationPurpose.Raze && profile.SiegePower > 0)
            speedMatchBonus = 0.14;

        var dangerPenalty = task.IsEmergency || task.IgnoreDangerSuppression ? 0.0 : blackboard.Memory.GetDangerPenalty(task.Position, profile.EffectiveCombatPower);
        var raw = Math.Max(0.0, task.BasePriority * (0.65 + distFactor * 0.35) * combatFactor + speedMatchBonus - dangerPenalty);
        return UtilityCurves.ApplyHysteresis(raw, isCurrentAssignment, 0.20);
    }

    private static bool ExecuteArmyTask(Army army, MilitaryTask task, Guid actorId, BotDifficulty difficulty, IWorldReadContext world, BotCommandDispatcher dispatcher)
    {
        return task.Kind switch
        {
            MilitaryTaskKind.DefendHome or MilitaryTaskKind.DefendOasis or MilitaryTaskKind.AttackArmy when task.TargetId is { } enemyId =>
                dispatcher.AttackArmy(actorId, army.Id, enemyId).Accepted,

            MilitaryTaskKind.ReinforceAlly when task.TargetId is { } allySiteId =>
                task.SecondaryTargetId is { } besiegerId
                && FindArmy(world, besiegerId) is { } besiegerArmy
                && world.CanAttackIntoActiveBattle(actorId, besiegerArmy)
                    ? dispatcher.AttackArmy(actorId, army.Id, besiegerId).Accepted
                    : dispatcher.Reinforce(actorId, army.Id, allySiteId).Accepted,

            MilitaryTaskKind.CastleContest =>
                dispatcher.CaptureCastle(actorId, army.Id).Accepted,

            MilitaryTaskKind.CastlePrepMove =>
                LogisticsWorld.Distance(army.Position, task.Position) <= 45.0
                    || dispatcher.MoveArmy(actorId, army.Id, task.Position).Accepted,

            MilitaryTaskKind.CaptureOasis or MilitaryTaskKind.BurnOasis when task.TargetId is { } oasisId =>
                dispatcher.OrderOasis(actorId, army.Id, oasisId, task.OasisMode).Accepted,

            MilitaryTaskKind.InterceptConvoy when task.TargetId is { } convoyId =>
                dispatcher.InterceptConvoy(actorId, army.Id, convoyId).Accepted,

            MilitaryTaskKind.RaidVillage or MilitaryTaskKind.SiegeVillage when task.TargetId is { } cityId =>
                dispatcher.BeginSiege(actorId, army.Id, cityId, task.AttackObjective).Accepted,

            MilitaryTaskKind.CampCorridor =>
                dispatcher.CampArmy(actorId, army.Id, task.Position, loadedOnly: difficulty != BotDifficulty.Hard).Accepted,

            MilitaryTaskKind.ScoutSite when task.TargetId is { } scoutTarget =>
                dispatcher.Scout(actorId, army.Id, scoutTarget).Accepted,

            _ => false
        };
    }

    private bool TryDispatchForBestTask(
        VillageEconomy village,
        Guid actorId,
        double elapsed,
        in DifficultyProfile diffProfile,
        BotPersonality personality,
        IWorldReadContext world,
        WorldIntelCache cache,
        BotBlackboard blackboard,
        in StrategicPlan plan,
        BotCommandDispatcher dispatcher)
    {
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

        // Post-loss anti-feed regrouping: after losing a battle, build up a consolidated counter-wave at home
        // instead of dribbling 20-man squads into the exact same enemy patrol every 25 seconds.
        var largestEnemy = blackboard.Memory.LargestObservedEnemyArmy;
        if (blackboard.Memory.LastObservedLossAt > 0 && elapsed - blackboard.Memory.LastObservedLossAt <= 6.0)
            blackboard.RegroupUntil = Math.Max(blackboard.RegroupUntil, elapsed + 28.0);
        var regroupTargetSize = Math.Clamp((int)(largestEnemy * 0.72), 42, 85);
        var inRegroupHold = elapsed < blackboard.RegroupUntil && garrisonFighters < regroupTargetSize;

        MilitaryTask? bestTask = null;
        PlannedFormation? bestPlan = null;
        var bestScore = 0.0;

        for (var i = 0; i < tasks.Count; i++)
        {
            var task = tasks[i];
            if (task.TargetId is { } tid && reservedTargetCounts.GetValueOrDefault(tid) >= task.MaxAssignedArmies)
                continue;

            // Garrison discipline: a village under direct siege/approaching attack MUST keep its garrison behind walls
            // (never abandon its gates to capture oases, raid, or chase duplicate AttackArmy tasks; only allow Scout or >=0.85 DefendHome crush)
            if (villageUnderDirectThreat
                && task.Kind != MilitaryTaskKind.ScoutSite
                && !(task.Kind == MilitaryTaskKind.DefendHome && task.SecondaryTargetId == village.Village.Id)
                && !(task.Kind == MilitaryTaskKind.CastleContest && task.BasePriority >= 1.65))
                continue;

            // During post-loss regroup hold, only allow home defense, scouting, or urgent Crown Keep stops
            if (inRegroupHold && task.Kind is not (MilitaryTaskKind.DefendHome or MilitaryTaskKind.ScoutSite)
                && !(task.Kind == MilitaryTaskKind.CastleContest && task.IsEmergency))
                continue;

            var purpose = task.PreferredPurpose;
            var reserve = task.IsEmergency ? 0 : (personality == BotPersonality.Defensive ? 10 : 6);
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
                    : desperateCastle ? 16
                    : task.Kind == MilitaryTaskKind.InterceptConvoy ? 14
                    : task.Kind is MilitaryTaskKind.CastleContest or MilitaryTaskKind.CastlePrepMove ? (postShield ? Math.Max(42, dynamicFloor) : 28)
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

            // Prefer pure agile Cavalry wings for neutral oasis grabs, convoy intercepts, and fast oasis defense when available!
            PlannedFormation? planned = null;
            if (task.Kind == MilitaryTaskKind.CaptureOasis && task.ExpectedDefense.TotalFighters == 0)
                planned = FormationPlanner.PlanFormation(village, task.Position, FormationPurpose.FastRaid, maxFighters, minFighters, reserve, difficulty);
            planned ??= FormationPlanner.PlanFormation(village, task.Position, purpose, maxFighters, minFighters, reserve, difficulty);
            // Fallback to mixed assault formation ONLY when not an InterceptConvoy (slow infantry must never dispatch to chase faster wagons!)
            if (planned is null && purpose == FormationPurpose.FastRaid
                && task.Kind is MilitaryTaskKind.RaidVillage or MilitaryTaskKind.DefendOasis or MilitaryTaskKind.AttackArmy)
            {
                planned = FormationPlanner.PlanFormation(village, task.Position, FormationPurpose.OasisCapture, maxFighters, minFighters, reserve, difficulty);
            }
            if (planned is null) continue;

            // Exact pursuit/intercept physics before dispatching against a moving convoy
            if (task.Kind == MilitaryTaskKind.InterceptConvoy && task.TargetSpeed > 0.0 && task.TargetDestination is { } convoyDest
                && !CanCatchMovingTarget(village.Village.Position, planned.Profile.MinSpeed, task.Position, convoyDest, task.TargetSpeed))
                continue;

            // Corridor Interceptor Awareness: check visible patrolling hostile armies along the path or near the target!
            // Skip during an existential Crown Keep emergency — stopping an enemy Crown Keep win overrides patrol risk.
            var desperateCastleDispatch = task.Kind == MilitaryTaskKind.CastleContest && task.IsEmergency && task.BasePriority >= 1.45;
            if (!desperateCastleDispatch && task.Kind is not (MilitaryTaskKind.ScoutSite or MilitaryTaskKind.DefendHome))
            {
                var patrolThreat = EstimateVisibleCorridorInterceptor(actorId, village.Village.Position, task.Position, task.TargetId, world, cache);
                if (patrolThreat.TotalFighters > 0)
                {
                    var patrolEst = CombatEstimator.EstimateBattle(planned.Profile, patrolThreat);
                    var patrolCutoff = task.Kind == MilitaryTaskKind.CastleContest && task.IsEmergency ? 0.35 : 0.48;
                    if (patrolEst.WinConfidence < patrolCutoff) continue;
                }
            }

            var dist = LogisticsWorld.Distance(village.Village.Position, task.Position);

            // Multi-village oasis affinity: let the CLOSEST capable owned village capture nearby oases so oasis.VillageId binds cleanly to the 2nd village!
            var oasisAffinityBonus = 0.0;
            if (task.Kind == MilitaryTaskKind.CaptureOasis && ownVillages.Count > 1)
            {
                var nearestDist = DistanceToNearestOwnedVillage(task.Position, out var nearestOwnerCity);
                if (nearestOwnerCity == village)
                {
                    oasisAffinityBonus = village.OwnedOases == 0 ? 0.16 : 0.10;
                }
                else if (!nearestOwnerCity.Besieged && !nearestOwnerCity.Relocating && dist > nearestDist * 1.25)
                {
                    var nearGar = cache.GetVillageGarrisonProfile(nearestOwnerCity.Village.Id);
                    if (nearGar.TotalFighters - nearGar.ScoutCount >= minFighters + reserve)
                        continue; // Defer to the closer sister village!
                }
            }

            // Combat viability check via CombatEstimator before committing garrison troops (with arrival ETA check for active battle assists)
            var combatFactor = 1.0;
            if (task.IsActiveBattleAssist && task.ExpectedDefense.TotalFighters > 0)
            {
                if (!EvaluateBattleAssistViability(planned.Profile, dist, planned.Profile.MinSpeed, task, in diffProfile, out var assistWinConf))
                    continue;
                combatFactor = 0.45 + assistWinConf * 0.55;
            }
            else if (task.Kind != MilitaryTaskKind.ScoutSite && task.ExpectedDefense.TotalFighters > 0)
            {
                var effectiveAttacker = task.AlliedBattleSupport.TotalFighters > 0
                    ? ForceProfile.Combine(planned.Profile, task.AlliedBattleSupport)
                    : planned.Profile;
                var est = CombatEstimator.EstimateBattle(effectiveAttacker, task.ExpectedDefense, task.WallMultiplier, task.IsSiege);

                // Anti-Sally-Out Discipline: NEVER pull the threatened village's own garrison outside its walls into an equal/losing open-field fight!
                // Keep garrison behind walls unless open-field victory is overwhelming (>= 0.85); external armies & sister villages handle field relief.
                if (task.Kind == MilitaryTaskKind.DefendHome && task.SecondaryTargetId == village.Village.Id)
                {
                    if (est.WinConfidence < 0.85) continue;
                }
                else
                {
                    var cutoff = desperateCastleDispatch ? (task.BasePriority >= 1.65 ? 0.0 : 0.10)
                        : task.IsEmergency ? 0.30
                        : task.AlliedBattleSupport.TotalFighters > 0 ? 0.36
                        : task.Kind == MilitaryTaskKind.CastleContest ? 0.42
                        : diffProfile.MinOffensiveWinConfidence;
                    if (est.WinConfidence < cutoff) continue;
                }
                combatFactor = desperateCastleDispatch ? (0.75 + est.WinConfidence * 0.25) : (0.45 + est.WinConfidence * 0.55);
            }

            var distFactor = UtilityCurves.InverseLinear(dist, 150.0, 2800.0);
            var dangerPenalty = task.IsEmergency || task.IgnoreDangerSuppression || task.Kind == MilitaryTaskKind.ScoutSite
                ? 0.0
                : blackboard.Memory.GetDangerPenalty(task.Position, planned.Profile.EffectiveCombatPower);
            var score = Math.Max(0.0, task.BasePriority * (0.65 + distFactor * 0.35) * combatFactor + oasisAffinityBonus - dangerPenalty);

            if (score > bestScore)
            {
                bestScore = score;
                bestTask = task;
                bestPlan = planned;
            }
        }

        if (bestTask is null || bestPlan is null || bestScore < 0.28) return false;

        var result = DispatchTaskFromVillage(village, bestTask, bestPlan, actorId, difficulty, dispatcher);
        if (!result.Accepted) return false;

        if (bestTask.TargetId is { } reservedTid)
            reservedTargetCounts[reservedTid] = reservedTargetCounts.GetValueOrDefault(reservedTid) + 1;
        if (bestTask.Kind == MilitaryTaskKind.ScoutSite)
            blackboard.NextScoutDispatchAt = elapsed + diffProfile.ScoutIntervalSeconds;

        if (result.EntityId is { } newArmyId)
        {
            var commitDuration = bestTask.Kind is MilitaryTaskKind.InterceptConvoy or MilitaryTaskKind.AttackArmy ? 8.0 : 12.0;
            blackboard.ArmyAssignments[newArmyId] = new ArmyAssignment(
                bestTask.Kind,
                bestTask.TargetId,
                bestTask.Position,
                elapsed,
                elapsed + commitDuration,
                bestScore,
                bestTask.MissionTag);
        }

        return true;
    }

    private static CommandResult DispatchTaskFromVillage(
        VillageEconomy village,
        MilitaryTask task,
        PlannedFormation planned,
        Guid actorId,
        BotDifficulty difficulty,
        BotCommandDispatcher dispatcher)
    {
        return task.Kind switch
        {
            MilitaryTaskKind.DefendHome or MilitaryTaskKind.DefendOasis or MilitaryTaskKind.AttackArmy when task.TargetId is { } enemyId =>
                dispatcher.DispatchAndAttack(actorId, village.Village.Id, planned.Units, task.Position, enemyId),

            MilitaryTaskKind.InterceptConvoy when task.TargetId is { } convoyId =>
                dispatcher.DispatchAndIntercept(actorId, village.Village.Id, planned.Units, task.Position, convoyId),

            MilitaryTaskKind.ScoutSite when task.TargetId is { } targetId =>
                dispatcher.DispatchAndScout(actorId, village.Village.Id, village.Village.Position, planned.Units, targetId),

            MilitaryTaskKind.ReinforceAlly when task.TargetId is { } siteId =>
                dispatcher.DispatchArmy(actorId, village.Village.Id, planned.Units, task.Position, destinationId: siteId, reinforcement: true),

            MilitaryTaskKind.CastleContest when task.TargetId is { } castleId =>
                dispatcher.DispatchArmy(actorId, village.Village.Id, planned.Units, task.Position, destinationId: castleId),

            MilitaryTaskKind.CastlePrepMove =>
                dispatcher.DispatchArmy(actorId, village.Village.Id, planned.Units, task.Position),

            MilitaryTaskKind.CaptureOasis or MilitaryTaskKind.BurnOasis when task.TargetId is { } oasisId =>
                dispatcher.DispatchArmy(actorId, village.Village.Id, planned.Units, task.Position, destinationId: oasisId, oasisMode: task.OasisMode),

            MilitaryTaskKind.RaidVillage or MilitaryTaskKind.SiegeVillage when task.TargetId is { } cityId =>
                dispatcher.DispatchArmy(actorId, village.Village.Id, planned.Units, task.Position, destinationId: cityId, objective: task.AttackObjective),

            MilitaryTaskKind.CampCorridor =>
                dispatcher.DispatchArmy(actorId, village.Village.Id, planned.Units, task.Position, camp: true, loadedOnly: difficulty != BotDifficulty.Hard),

            _ => new(Guid.Empty, false, "unsupported", "Unsupported task kind.")
        };
    }

    private static bool HasAvailableUnitRole(Guid actorId, UnitRole role, IWorldReadContext world, List<Army> own)
    {
        foreach (var v in world.Villages.Values)
        {
            if (v.Ruined || v.Village.OwnerId != actorId) continue;
            foreach (var kv in v.RawGarrison)
            {
                if (kv.Value > 0 && GameCatalog.Units.TryGetValue(kv.Key, out var def) && def.Role == role)
                    return true;
            }
        }
        for (var i = 0; i < own.Count; i++)
        {
            var troops = own[i].Troops;
            for (var t = 0; t < troops.Count; t++)
                if (troops[t].Unit.Definition.Role == role) return true;
        }
        return false;
    }

    private static int CountFighters(Army army)
    {
        var sum = 0;
        for (var i = 0; i < army.Troops.Count; i++)
        {
            var role = army.Troops[i].Unit.Definition.Role;
            if (role is not (UnitRole.Wagon or UnitRole.Governor))
                sum += army.Troops[i].Count;
        }
        return sum;
    }

    private static int CountActiveFieldArmies(List<Army> own)
    {
        var count = 0;
        for (var i = 0; i < own.Count; i++)
        {
            var a = own[i];
            if (a.Order is "Guarding" or "Scouting" or "Returning") continue;
            if (a.Order == "Merging" && a.MergeVillageId is not null) continue;
            count++;
        }
        return count;
    }

    internal static ForceProfile EstimateVisibleCorridorInterceptor(
        Guid actorId,
        Position origin,
        Position target,
        Guid? targetEntityId,
        IWorldReadContext world,
        WorldIntelCache cache)
    {
        var allArmies = world.Armies;
        var strongestPower = 0.0;
        var strongestProfile = ForceProfile.Empty;

        var vx = target.X - origin.X;
        var vy = target.Y - origin.Y;
        var lenSq = vx * vx + vy * vy;

        for (var i = 0; i < allArmies.Count; i++)
        {
            var enemy = allArmies[i];
            if (enemy.Routing || enemy.Order is "Returning" or "Battle" or "Sieging" || world.IsArmyEngaged(enemy)
                || world.AreAllied(actorId, enemy.OwnerId)) continue;
            if (enemy.Order == "Guarding" && enemy.DefendingSiteId is not null) continue; // Fair Fog-of-War: ignore hidden guards
            if (targetEntityId is { } tid && enemy.Id == tid) continue; // Already evaluated as primary target

            var eProf = cache.GetArmyProfile(enemy.Id);
            if (eProf.TotalFighters < 8 || eProf.ScoutCount >= eProf.TotalFighters) continue;

            // Distance from enemy to the march segment origin -> target (realistic ~180-unit corridor width)
            var segDist = lenSq < 1e-6
                ? LogisticsWorld.Distance(enemy.Position, origin)
                : LogisticsWorld.Distance(enemy.Position, new Position(
                    origin.X + Math.Clamp(((enemy.Position.X - origin.X) * vx + (enemy.Position.Y - origin.Y) * vy) / lenSq, 0.0, 1.0) * vx,
                    origin.Y + Math.Clamp(((enemy.Position.X - origin.X) * vx + (enemy.Position.Y - origin.Y) * vy) / lenSq, 0.0, 1.0) * vy));

            if (segDist <= 180.0 && eProf.EffectiveCombatPower > strongestPower)
            {
                strongestPower = eProf.EffectiveCombatPower;
                strongestProfile = eProf;
            }
        }
        return strongestProfile;
    }

    private static double PointToSegmentDistance(Position p, Position a, Position b)
    {
        var vx = b.X - a.X;
        var vy = b.Y - a.Y;
        var lenSq = vx * vx + vy * vy;
        if (lenSq < 1e-6) return LogisticsWorld.Distance(p, a);
        var t = Math.Clamp(((p.X - a.X) * vx + (p.Y - a.Y) * vy) / lenSq, 0.0, 1.0);
        return LogisticsWorld.Distance(p, new Position(a.X + t * vx, a.Y + t * vy));
    }

    internal static bool EvaluateBattleAssistViability(
        in ForceProfile reinforcingForce,
        double travelDistance,
        double travelSpeed,
        MilitaryTask task,
        in DifficultyProfile diffProfile,
        out double winConfidence)
    {
        winConfidence = 0.0;
        if (reinforcingForce.TotalFighters <= 0 || travelSpeed <= 0.1) return false;

        var eta = Math.Max(0.0, travelDistance - 35.0) / Math.Max(1.0, travelSpeed);
        var timeline = CombatEstimator.EstimateBattleTimeline(
            task.AlliedBattleSupport,
            task.ExpectedDefense,
            task.AllyIsAttackerInBattle,
            task.BattleRound,
            task.BattleSecondsUntilNextRound,
            eta);

        if (timeline.ArrivesInTime)
        {
            // If ally is already winning without us, don't pull distant armies off other objectives
            // (nearby armies within ~8s travel time still jump in immediately to finish the fight and cut allied losses)
            if (timeline.AllyWinsWithoutHelp && eta > 8.0 && (timeline.EnemySurvivalFractionAtEta < 0.55 || eta > timeline.RemainingSeconds * 0.55))
                return false;

            var allyAtArrival = ForceProfile.Scale(task.AlliedBattleSupport, timeline.AllySurvivalFractionAtEta);
            var enemyAtArrival = ForceProfile.Scale(task.ExpectedDefense, timeline.EnemySurvivalFractionAtEta);
            var combined = ForceProfile.Combine(reinforcingForce, allyAtArrival);
            var est = task.AllyIsAttackerInBattle
                ? CombatEstimator.EstimateBattle(combined, enemyAtArrival)
                : CombatEstimator.EstimateBattle(enemyAtArrival, combined);
            winConfidence = task.AllyIsAttackerInBattle ? est.WinConfidence : (1.0 - est.WinConfidence);
            return winConfidence >= 0.36;
        }

        // Battle will finish BEFORE our reinforcement can arrive!
        // If our ally will already win before we get there, don't waste the march.
        if (timeline.AllyWinsWithoutHelp)
            return false;

        // If enemy will wipe our ally before we arrive, we get ZERO allied support:
        // only engage if we are close enough to catch the weakened survivor AND strong enough to beat them ALONE.
        if (eta > timeline.RemainingSeconds + 15.0)
            return false;

        var survivingEnemy = ForceProfile.Scale(task.ExpectedDefense, Math.Max(0.22, timeline.EnemySurvivalFractionAtEta));
        var soloEst = CombatEstimator.EstimateBattle(reinforcingForce, survivingEnemy);
        winConfidence = soloEst.WinConfidence;
        return winConfidence >= diffProfile.MinOffensiveWinConfidence;
    }

    internal static bool CanCatchMovingTarget(
        Position pursuerPos,
        double pursuerSpeed,
        Position targetPos,
        Position targetDest,
        double targetSpeed)
    {
        if (pursuerSpeed <= 0.1) return false;
        var distNow = LogisticsWorld.Distance(pursuerPos, targetPos);
        if (distNow <= 35.0) return true;

        var targetRemDist = LogisticsWorld.Distance(targetPos, targetDest);
        var timeToSafety = targetRemDist / Math.Max(1.0, targetSpeed);
        if (timeToSafety < 2.0) return false;

        // Check whether pursuer can cut off the target at its destination or along its remaining path before arrival
        var dx = targetDest.X - targetPos.X;
        var dy = targetDest.Y - targetPos.Y;
        var len = Math.Max(1.0, Math.Sqrt(dx * dx + dy * dy));
        var ux = dx / len;
        var uy = dy / len;

        ReadOnlySpan<double> fracs = [0.35, 0.65, 0.92];
        for (var i = 0; i < fracs.Length; i++)
        {
            var t = timeToSafety * fracs[i];
            var futurePos = new Position(targetPos.X + ux * targetSpeed * t, targetPos.Y + uy * targetSpeed * t);
            var distToFuture = LogisticsWorld.Distance(pursuerPos, futurePos);
            if (distToFuture <= pursuerSpeed * t + 12.0)
                return true;
        }

        return false;
    }

    private static Army? FindArmy(IWorldReadContext world, Guid id)
    {
        var all = world.Armies;
        for (var i = 0; i < all.Count; i++)
            if (all[i].Id == id) return all[i];
        return null;
    }
}
