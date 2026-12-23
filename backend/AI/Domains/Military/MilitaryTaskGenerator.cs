using Warzone;
using Warzone.AI.Adapters;
using Warzone.AI.Core;
using Warzone.AI.Perception;
using Warzone.AI.Profiles;
using Warzone.AI.Spatial;

namespace Warzone.AI.Domains;

/// <summary>
/// Fair Fog-of-War candidate task generator for MilitaryBrain.
/// Architectural invariant (Soft Priority Scaling): ALWAYS populates the full candidate pool
/// across all mission categories and applies soft crisis priority multipliers instead of hard
/// binary category deletion, ensuring armies never starve of valid fallback tasks and freeze.
/// </summary>
internal sealed class MilitaryTaskGenerator
{
    public void GenerateAll(
        Guid actorId,
        double elapsed,
        in DifficultyProfile diffProfile,
        in BotPersonalityProfile persProfile,
        in TribeStrategyProfile tribeProfile,
        IWorldReadContext world,
        WorldIntelCache cache,
        BotBlackboard blackboard,
        in StrategicPlan plan,
        List<VillageEconomy> ownVillages,
        List<Army> ownArmies,
        List<MilitaryTask> tasks)
    {
        tasks.Clear();
        var coalitionFocusOwner = cache.Coalition.GetFocusTarget(actorId);
        var crownRole = cache.Coalition.GetCrownRole(actorId);

        GenerateCastleTasks(actorId, world, cache, in plan, ownVillages, crownRole, tasks);
        GenerateEmergencyDefenseTasks(actorId, world, cache, ownVillages, tasks);
        GenerateAllySupportTasks(actorId, world, cache, tasks);
        GenerateOasisTasks(actorId, elapsed, in persProfile, in diffProfile, world, cache, blackboard.Memory, in plan, ownVillages, ownArmies, coalitionFocusOwner, crownRole, tasks);

        if (elapsed >= world.ProtectionUntilSeconds)
        {
            GenerateCorridorInterceptionTasks(actorId, world, cache, in plan, crownRole, tasks);
            GenerateFieldCombatTasks(actorId, world, cache, blackboard.Memory, in plan, ownVillages, coalitionFocusOwner, tasks);
            if (persProfile.Tactics is not { } tactics || tactics.CanAttack(elapsed, world.ProtectionUntilSeconds, blackboard.LastVillageAttackAt)
                || (world.Castle.Active && world.Castle.Progress >= 120))
                GenerateVillageAttackTasks(actorId, in persProfile, in diffProfile, in tribeProfile, world, cache, blackboard.Memory, in plan, ownVillages, ownArmies, coalitionFocusOwner, crownRole, tasks);
            GenerateCorridorCampTasks(actorId, diffProfile.Difficulty, world, cache, in plan, ownArmies, crownRole, tasks);
        }

        if (elapsed >= blackboard.NextScoutDispatchAt)
            GenerateScoutingTasks(actorId, elapsed, in diffProfile, world, blackboard.Memory, ownVillages, ownArmies, tasks);

        // Soft Priority Scaling Pass: re-weight candidate tasks during Crown Keep crises instead of deleting categories!
        ApplyStrategicPriorityScaling(actorId, world, tasks);
        if (world.Castle.Active && world.Castle.Controller is { } holder && !world.AreAllied(actorId, holder)
            && world.Castle.Progress >= 60) return;

        var leader = cache.Coalition.LeaderToStop(actorId, world);
        ApplyForcePreservation(actorId, elapsed, world.RemainingSeconds, cache.Rankings, leader,
            blackboard.Memory, in persProfile, tasks);
    }

    internal static void ApplyForcePreservation(Guid actorId, double elapsed, double remaining,
        RankSnapshot[] rankings, Guid? leader, EnemyModelMemory memory,
        in BotPersonalityProfile personality, List<MilitaryTask> tasks)
    {
        var tactics = personality.Tactics;
        var patience = tactics?.Patience ?? .5;
        var preservation = tactics?.Preservation ?? .5;
        var opportunism = tactics?.Opportunism ?? .5;
        var pressure = tactics?.LeaderPressure ?? .5;
        var style = personality.Archetype switch
        {
            BotArchetype.Raider or BotArchetype.Conqueror => -.12,
            BotArchetype.Fortress or BotArchetype.Boomer => .12,
            _ => 0
        };

        // A quiet rival is a risk, not proof of a hidden army. Only use scoreboard and sightings.
        long ownScore = 0;
        foreach (var rank in rankings)
            if (rank.PlayerId == actorId) ownScore = rank.Score;

        var quietRivals = 0;
        var fighting = 0;
        foreach (var rank in rankings)
        {
            if (rank.Eliminated || rank.PlayerId == actorId || memory.GetEnemy(rank.PlayerId) is not { IsRival: true } enemy) continue;
            if (enemy.RecentDeaths >= 12 && elapsed - enemy.LastCasualtyAt < 12) fighting++;
            if (rank.Score >= Math.Max(400, ownScore * .8) && enemy.QuietSeconds(elapsed) >= 120)
                quietRivals++;
        }

        var recovering = memory.LastObservedLossAt > 0 && elapsed - memory.LastObservedLossAt < 30 + patience * 60;
        var waiting = fighting >= 2 && remaining > 120;
        for (var i = 0; i < tasks.Count; i++)
        {
            var task = tasks[i];
            if (task.IsEmergency || task.IsActiveBattleAssist || task.MissionTag is "ClearCamp" or "CastleDef" or "ReclaimOasis"
                || task.Kind is not (MilitaryTaskKind.AttackArmy or MilitaryTaskKind.RaidVillage
                    or MilitaryTaskKind.SiegeVillage or MilitaryTaskKind.BurnOasis or MilitaryTaskKind.CaptureOasis)
                || task.TargetOwnerId is not { } target) continue;

            var stopLeader = target == leader;
            var enemy = memory.GetEnemy(target);
            var opening = !waiting && enemy is { RecentDeaths: >= 12 } && elapsed - enemy.LastCasualtyAt >= 12;
            var risk = quietRivals > 1 || quietRivals == 1 && enemy?.QuietSeconds(elapsed) < 120;
            var caution = .18 + preservation * .34 + style + (recovering ? .25 : 0)
                + (risk ? .18 : 0) + (waiting ? patience * .3 : 0);
            if (opening) caution -= opportunism * .35;
            if (stopLeader) caution -= .30;
            // Release the strategic reserve as the last opportunity to act approaches.
            caution = Math.Clamp(caution, 0, .9) * Math.Clamp((remaining - 45) / 100, 0, 1);
            var priority = task.BasePriority * (1 - caution * .45);
            if (leader != null) priority *= stopLeader ? 1.25 + pressure * .65 : .75 - pressure * .35;
            if (opening) priority *= 1 + opportunism * .5;
            tasks[i] = task with
            {
                BasePriority = priority,
                ReserveShare = caution * .75,
                ReserveFloor = (int)(caution * Math.Clamp(memory.LargestObservedEnemyArmy, 45, 180)),
                LossLimit = Math.Clamp(1 - caution + (task.Kind == MilitaryTaskKind.SiegeVillage ? .1 : 0), .12, 1)
            };
        }
    }

    private static void ApplyStrategicPriorityScaling(Guid actorId, IWorldReadContext world, List<MilitaryTask> tasks)
    {
        var castle = world.Castle;
        if (!castle.Active || castle.Controller is not { } holderId || world.AreAllied(actorId, holderId))
            return;

        if (castle.Progress < 60.0) return;

        var isCritical = castle.Progress >= 165.0;
        var isCrisis = castle.Progress >= 120.0;

        for (var i = 0; i < tasks.Count; i++)
        {
            var t = tasks[i];
            if (t.Kind == MilitaryTaskKind.CastleContest) continue;

            var targetsHolder = t.TargetOwnerId is { } tid && (tid == holderId || world.AreAllied(holderId, tid));

            if (isCritical)
            {
                if (targetsHolder && t.Kind is MilitaryTaskKind.SiegeVillage or MilitaryTaskKind.RaidVillage or MilitaryTaskKind.AttackArmy)
                {
                    tasks[i] = t with
                    {
                        BasePriority = Math.Max(1.15, t.BasePriority * 1.25),
                        IsEmergency = true,
                        IgnoreDangerSuppression = true
                    };
                }
                else if (t.Kind == MilitaryTaskKind.DefendHome)
                {
                    // Softly scale DefendHome below CastleContest (1.75) so armies prioritize stopping imminent defeat,
                    // while still defending home if Crown Keep contest is saturated or unreachable.
                    tasks[i] = t with { BasePriority = t.BasePriority * 0.65, IsEmergency = false };
                }
                else
                {
                    // Keep non-crisis tasks alive at low fallback priority (never empty task pool!)
                    tasks[i] = t with { BasePriority = Math.Min(0.42, t.BasePriority * 0.30), IsEmergency = false };
                }
            }
            else if (isCrisis)
            {
                if (targetsHolder && t.Kind is MilitaryTaskKind.SiegeVillage or MilitaryTaskKind.RaidVillage or MilitaryTaskKind.AttackArmy)
                {
                    tasks[i] = t with
                    {
                        BasePriority = Math.Max(1.05, t.BasePriority * 1.15),
                        IgnoreDangerSuppression = true
                    };
                }
                else if (t.Kind == MilitaryTaskKind.DefendHome)
                {
                    tasks[i] = t with { BasePriority = t.BasePriority * 0.95 };
                }
                else if (t.Kind == MilitaryTaskKind.DefendOasis)
                {
                    tasks[i] = t with { BasePriority = t.BasePriority * 0.45, IsEmergency = false };
                }
                else
                {
                    tasks[i] = t with { BasePriority = Math.Min(0.48, t.BasePriority * 0.38), IsEmergency = false };
                }
            }
            else
            {
                // Urgent (60s-120s): softly dampen unrelated non-emergency tasks so CastleContest (1.25) leads cleanly.
                if (!t.IsEmergency && !targetsHolder)
                    tasks[i] = t with { BasePriority = t.BasePriority * 0.72 };
            }
        }
    }

    private static void GenerateEmergencyDefenseTasks(
        Guid actorId,
        IWorldReadContext world,
        WorldIntelCache cache,
        List<VillageEconomy> ownVillages,
        List<MilitaryTask> tasks)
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
                    AlliedBattleSupport: combinedRelief,
                    TargetOwnerId: primaryInvader.OwnerId));
            }
        }

        // 2. Owned oases under attack or burning
        if (!shieldExpired) return;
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
                var dist = MilitaryHelpers.DistanceToNearestOwnedVillage(ownVillages, oasis.Position, out _);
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
                    SecondaryTargetId: oasis.Id,
                    TargetOwnerId: raider.OwnerId));
            }
        }
    }

    private static void GenerateAllySupportTasks(Guid actorId, IWorldReadContext world, WorldIntelCache cache, List<MilitaryTask> tasks)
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
                AlliedBattleSupport: allyRelief,
                TargetOwnerId: besieger?.OwnerId));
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
                IsActiveBattleAssist: true,
                TargetOwnerId: enemyTarget.OwnerId));
        }
    }

    private static void GenerateCastleTasks(
        Guid actorId,
        IWorldReadContext world,
        WorldIntelCache cache,
        in StrategicPlan plan,
        List<VillageEconomy> ownVillages,
        CrownKeepRole crownRole,
        List<MilitaryTask> tasks)
    {
        var castle = world.Castle;

        if (castle.Active)
        {
            var allyHolding = castle.Controller is { } holder && world.AreAllied(actorId, holder);
            var castleNode = cache.ThreatMap.CastleNode;
            var castleThreat = castleNode is not null ? NodeThreatMap.EvaluateNodeThreat(castleNode, actorId, world) : default;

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
                // Count ALL third-party anti-holder forces assaulting OR actively marching to Crown Keep as converging pressure!
                if (castle.Controller is { } cCtrl && !allyHolding && !world.AreAllied(cCtrl, a.OwnerId)
                    && (d <= 400.0 || (a.Order == "Capturing" && d <= 2000.0)))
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
                var urgency = 0.90 + plan.CastleWeight * 0.14;
                if (enemyHolds && castle.Progress >= 165.0)
                    urgency = 1.75;
                else if (enemyHolds && castle.Progress >= 120.0)
                    urgency = 1.50;
                else if (enemyHolds && castle.Progress >= 60.0)
                    urgency = 1.25;

                var isCastleEmergency = enemyHolds && castle.Progress >= 60.0;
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
                    AlliedBattleSupport: coalitionSupport,
                    TargetOwnerId: castle.Controller));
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
                    AlliedBattleSupport: challengerSupport,
                    TargetOwnerId: challenger.OwnerId));
            }
            else if (castle.Progress < 275.0 && crownRole != CrownKeepRole.Disruptor)
            {
                var alliedCastleFighters = 0;
                for (var i = 0; i < allArmies.Count; i++)
                {
                    var a = allArmies[i];
                    if (!a.Routing && a.Order != "Returning" && world.AreAllied(actorId, a.OwnerId)
                        && LogisticsWorld.Distance(a.Position, castle.Position) < 45.0)
                        alliedCastleFighters += MilitaryHelpers.CountFighters(a);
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
            MilitaryHelpers.DistanceToNearestOwnedVillage(ownVillages, castle.Position, out var closestToCastle);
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

    private static void GenerateOasisTasks(
        Guid actorId,
        double elapsed,
        in BotPersonalityProfile persProfile,
        in DifficultyProfile diffProfile,
        IWorldReadContext world,
        WorldIntelCache cache,
        EnemyModelMemory memory,
        in StrategicPlan plan,
        List<VillageEconomy> ownVillages,
        List<Army> ownArmies,
        Guid? coalitionFocusOwner,
        CrownKeepRole crownRole,
        List<MilitaryTask> tasks)
    {
        var shieldExpired = elapsed >= world.ProtectionUntilSeconds;
        var ownedOasisCount = cache.GetOwnerOwnedOasisCount(actorId);
        var castleUrgent = world.Castle.Active && !(world.Castle.Controller is { } holder && world.AreAllied(actorId, holder));

        var currentOasisGuards = 0;
        for (var i = 0; i < ownArmies.Count; i++)
        {
            var a = ownArmies[i];
            if (a.Order == "Guarding" && a.DefendingSiteId is { } sid && !world.Villages.ContainsKey(sid))
                currentOasisGuards++;
        }
        var returnAfterCapture = currentOasisGuards >= 4 || ownArmies.Count >= 10;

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

            var scored = cache.ThreatMap.TryTarget(ownVillages, oasis.Id, out var nearestVillage, out var pair);
            var distFromHome = scored ? pair.Distance :
                MilitaryHelpers.DistanceToNearestOwnedVillage(ownVillages, oasis.Position, out nearestVillage);
            if (distFromHome > 2400.0 && oasis.OwnerId is null) continue;

            var wheatLow = nearestVillage.FoodShortage || nearestVillage.Resources.Wheat < 500;
            // Soft penalty instead of hard binary deletion for distant oases during Castle/Defend urgency
            var distantUrgencyScale = (castleUrgent || plan.Stance == StrategicStance.Defend)
                && distFromHome > 1150.0 && !(wheatLow && oasis.Resource == ResourceType.Wheat)
                ? 0.55
                : 1.0;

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

            var oasisEst = BotPerceptionView.EstimateOasisDefense(actorId, oasis, world, cache, memory);
            var counterHint = memory.GetCounterHint(actorId, world);
            var isHomeReclaim = oasis.OwnerId is not null && ownedOasisCount <= 1 && distFromHome <= 1250.0;

            var mode = OasisMode.Capture;
            if (oasis.OwnerId is not null && distFromHome >= 1650.0
                && (persProfile.BasePersonality == BotPersonality.Aggressive || diffProfile.Difficulty == BotDifficulty.Hard || ownedOasisCount >= 2))
            {
                mode = OasisMode.Burn;
            }

            var allySupport = oasis.OwnerId is not null
                ? cache.Coalition.GetAlliedSupport(actorId, oasis.Id, oasis.Position, world, cache)
                : default;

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

            var distScore = scored ? pair.Weight : UtilityCurves.InverseLinear(distFromHome, 250.0, 2200.0);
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
            var basePrio = UtilityCurves.Clamp01(rawPrio * (0.60 + plan.OasisWeight * 0.45) * distantUrgencyScale);
            if (basePrio < 0.24) continue;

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
                AlliedBattleSupport: allySupport.CombinedProfile,
                TargetOwnerId: oasis.OwnerId,
                AfterAttack: mode == OasisMode.Capture && returnAfterCapture ? AfterAttack.Return : AfterAttack.Hold));
        }
    }

    private static void GenerateCorridorInterceptionTasks(
        Guid actorId,
        IWorldReadContext world,
        WorldIntelCache cache,
        in StrategicPlan plan,
        CrownKeepRole crownRole,
        List<MilitaryTask> tasks)
    {
        var corridors = cache.ThreatMap.ActiveCorridors;
        var convoys = world.Convoys;
        for (var i = 0; i < corridors.Count; i++)
        {
            var c = corridors[i];
            if (!c.Loaded || world.AreAllied(actorId, c.OwnerId)) continue;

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
                TargetDestination: convoyDest,
                TargetOwnerId: c.OwnerId));
        }
    }

    private static void GenerateFieldCombatTasks(
        Guid actorId,
        IWorldReadContext world,
        WorldIntelCache cache,
        EnemyModelMemory memory,
        in StrategicPlan plan,
        List<VillageEconomy> ownVillages,
        Guid? coalitionFocusOwner,
        List<MilitaryTask> tasks)
    {
        var allArmies = world.Armies;
        for (var i = 0; i < allArmies.Count; i++)
        {
            var enemy = allArmies[i];
            if (enemy.Routing || world.AreAllied(actorId, enemy.OwnerId)) continue;
            if (enemy.Order == "Guarding" && enemy.DefendingSiteId is not null) continue; // Fair Fog-of-War: hidden guard
            if (!world.CanAttackIntoActiveBattle(actorId, enemy)) continue;

            var eProfile = cache.GetArmyProfile(enemy.Id);
            if (eProfile.TotalFighters < 6 || eProfile.ScoutCount >= eProfile.TotalFighters) continue;

            var allySupport = cache.Coalition.GetAlliedSupport(actorId, enemy.Id, enemy.Position, world, cache);
            var distFromHome = MilitaryHelpers.DistanceToNearestOwnedVillage(ownVillages, enemy.Position, out _);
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
                AlliedBattleSupport: allySupport.CombinedProfile,
                TargetOwnerId: enemy.OwnerId));
        }
    }

    private static void GenerateVillageAttackTasks(
        Guid actorId,
        in BotPersonalityProfile persProfile,
        in DifficultyProfile diffProfile,
        in TribeStrategyProfile tribeProfile,
        IWorldReadContext world,
        WorldIntelCache cache,
        EnemyModelMemory memory,
        in StrategicPlan plan,
        List<VillageEconomy> ownVillages,
        List<Army> ownArmies,
        Guid? coalitionFocusOwner,
        CrownKeepRole crownRole,
        List<MilitaryTask> tasks)
    {
        var hasCatapults = HasAvailableUnitRole(actorId, UnitRole.Catapult, world, ownArmies);
        var hasGovernors = HasAvailableUnitRole(actorId, UnitRole.Governor, world, ownArmies);

        var enemyVillageCount = 0;
        foreach (var v in world.Villages.Values)
            if (!v.Ruined && v.Village.OwnerId != actorId && !world.AreAllied(actorId, v.Village.OwnerId)) enemyVillageCount++;

        foreach (var city in world.Villages.Values)
        {
            if (city.Ruined || city.Village.OwnerId == actorId || world.AreAllied(actorId, city.Village.OwnerId)) continue;

            SiegeState? activeSiege = null;
            for (var s = 0; s < world.Sieges.Count; s++)
            {
                if (world.Sieges[s].Status == "Active" && world.Sieges[s].City == city)
                { activeSiege = world.Sieges[s]; break; }
            }
            if (activeSiege is not null && !world.AreAllied(actorId, activeSiege.Attacker.OwnerId)) continue;

            var siteEst = BotPerceptionView.EstimateSettlementDefense(actorId, city, activeSiege, world, cache, memory, in diffProfile);
            var allySupport = cache.Coalition.GetAlliedSupport(actorId, city.Village.Id, city.Village.Position, world, cache);

            var allyAlreadyOverwhelming = allySupport.AlliedArmyCount >= 2
                && (allySupport.CombinedProfile.TotalFighters >= 45
                    || CombatEstimator.EstimateBattle(allySupport.CombinedProfile, siteEst.Profile, siteEst.WallMultiplier, isSiege: true).WinConfidence >= 0.80);
            var oversaturated = allyAlreadyOverwhelming && enemyVillageCount >= 2 && !allySupport.IncludesHumanAlly;

            var scored = cache.ThreatMap.TryTarget(ownVillages, city.Village.Id, out _, out var pair);
            var dist = scored ? pair.Distance : MilitaryHelpers.DistanceToNearestOwnedVillage(ownVillages, city.Village.Position, out _);
            var distScore = scored ? pair.Weight : UtilityCurves.InverseLinear(dist, 400.0, 3200.0);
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
                objective = AttackObjective.Conquest;
                purpose = FormationPurpose.Conquest;
                tag = "Conquest";
                conquestBonus = 0.20
                    + (ownVillages.Count == 1 ? 0.08 : 0.0)
                    + Math.Min(0.12, city.OwnedOases * 0.04)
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
                AlliedBattleSupport: allySupport.CombinedProfile,
                TargetOwnerId: city.Village.OwnerId));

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
                    AlliedBattleSupport: allySupport.CombinedProfile,
                    TargetOwnerId: city.Village.OwnerId));
            }
        }
    }

    private static void GenerateCorridorCampTasks(
        Guid actorId,
        BotDifficulty difficulty,
        IWorldReadContext world,
        WorldIntelCache cache,
        in StrategicPlan plan,
        List<Army> ownArmies,
        CrownKeepRole crownRole,
        List<MilitaryTask> tasks)
    {
        var maxCamps = difficulty == BotDifficulty.Hard ? 2 : 1;
        var currentCamps = 0;
        for (var i = 0; i < ownArmies.Count; i++)
            if (ownArmies[i].CampRadius is not null || ownArmies[i].Order == "Camping") currentCamps++;
        if (currentCamps >= maxCamps) return;

        var corridors = cache.ThreatMap.ActiveCorridors;
        for (var i = 0; i < corridors.Count; i++)
        {
            var c = corridors[i];
            if (world.AreAllied(actorId, c.OwnerId)) continue;
            var dist = LogisticsWorld.Distance(c.Start, c.End);
            if (dist < 260.0) continue;

            var campPos = new Position(
                Math.Clamp((c.Start.X + c.End.X) * 0.5, LogisticsWorld.MapMinimum + 100, LogisticsWorld.MapMaximum - 100),
                Math.Clamp((c.Start.Y + c.End.Y) * 0.5, LogisticsWorld.MapMinimum + 100, LogisticsWorld.MapMaximum - 100));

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
                MissionTag: "Camp",
                TargetOwnerId: c.OwnerId));
            break;
        }
    }

    private static void GenerateScoutingTasks(
        Guid actorId,
        double elapsed,
        in DifficultyProfile diffProfile,
        IWorldReadContext world,
        EnemyModelMemory memory,
        List<VillageEconomy> ownVillages,
        List<Army> ownArmies,
        List<MilitaryTask> tasks)
    {
        for (var i = 0; i < ownArmies.Count; i++)
            if (ownArmies[i].Order == "Scouting") return;

        Guid? bestTargetId = null;
        Guid? bestOwnerId = null;
        Position bestPos = default;
        var bestScore = double.NegativeInfinity;

        foreach (var city in world.Villages.Values)
        {
            if (city.Ruined || city.Village.OwnerId == actorId || world.AreAllied(actorId, city.Village.OwnerId)) continue;
            if (BotPerceptionView.TryGetSharedScoutedSite(actorId, city.Village.Id, world, out _)) continue;
            var d = MilitaryHelpers.DistanceToNearestOwnedVillage(ownVillages, city.Village.Position, out _);
            var s = memory.GetGrudge(city.Village.OwnerId) * 12.0 - d;
            if (s > bestScore) { bestScore = s; bestTargetId = city.Village.Id; bestOwnerId = city.Village.OwnerId; bestPos = city.Village.Position; }
        }

        if (elapsed >= world.ProtectionUntilSeconds)
        {
            var oases = world.Oases;
            for (var i = 0; i < oases.Count; i++)
            {
                var o = oases[i];
                if (o.OwnerId is null || o.OwnerId == actorId || world.AreAllied(actorId, o.OwnerId.Value)) continue;
                if (o.BurnedUntil > elapsed || BotPerceptionView.TryGetSharedScoutedSite(actorId, o.Id, world, out _)) continue;
                var d = MilitaryHelpers.DistanceToNearestOwnedVillage(ownVillages, o.Position, out _);
                if (d > 1400.0) continue;
                var s = memory.GetGrudge(o.OwnerId.Value) * 14.0 + 300.0 - d;
                if (s > bestScore) { bestScore = s; bestTargetId = o.Id; bestOwnerId = o.OwnerId; bestPos = o.Position; }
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
                MissionTag: "Scout",
                TargetOwnerId: bestOwnerId));
        }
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
}
