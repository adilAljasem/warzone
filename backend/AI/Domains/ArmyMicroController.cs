using Warzone;
using Warzone.AI.Adapters;
using Warzone.AI.Core;
using Warzone.AI.Profiles;
using Warzone.AI.Spatial;

namespace Warzone.AI.Domains;

/// <summary>
/// Fast per-army tactical micro-controller (0.5s-1s cadence):
/// 1. Mid-battle tactical retreat (RecallArmy) when defeat is imminent to save 80% survivors + 60% wounded.
/// 2. Fast cavalry wing kiting away from superior anti-cavalry Spearman clusters.
/// 3. Smart Detach: leaving a small guard on a safe oasis while freeing the main force.
/// 4. Merging fragmented friendly small armies before engaging stronger targets.
/// </summary>
internal sealed class ArmyMicroController
{
    private readonly HashSet<Guid> handledArmies = [];
    private readonly List<Army> ownArmiesBuffer = [];

    public IReadOnlySet<Guid> Act(
        in BotTurnContext context,
        WorldIntelCache cache,
        BotBlackboard blackboard,
        in StrategicPlan plan,
        BotCommandDispatcher dispatcher)
    {
        var diff = DifficultyProfile.For(context.Difficulty);
        var tribe = TribeStrategyProfile.For(context.Player.Tribe);
        return Act(in context, cache, blackboard, in plan, in diff, in tribe, dispatcher);
    }

    public IReadOnlySet<Guid> Act(
        in BotTurnContext context,
        WorldIntelCache cache,
        BotBlackboard blackboard,
        in StrategicPlan plan,
        in DifficultyProfile diffProfile,
        in TribeStrategyProfile tribeProfile,
        BotCommandDispatcher dispatcher)
    {
        handledArmies.Clear();
        ownArmiesBuffer.Clear();

        var world = context.ReadContext;
        var actorId = context.Player.Id;
        var elapsed = world.ElapsedSeconds;
        var difficulty = context.Difficulty;

        // 0. Mongol Nomad Relocation (even if no field armies are deployed yet)
        if (tribeProfile.CanRelocate && diffProfile.EnableNomadRelocation && elapsed >= blackboard.NextMicroAt)
            HandleNomadRelocation(actorId, elapsed, world, cache, blackboard, in plan, dispatcher);

        var allArmies = world.Armies;
        for (var i = 0; i < allArmies.Count; i++)
        {
            if (allArmies[i].OwnerId == actorId)
                ownArmiesBuffer.Add(allArmies[i]);
        }
        if (ownArmiesBuffer.Count == 0) return handledArmies;

        // 1. Mid-battle tactical retreat is ALWAYS evaluated immediately on every turn
        HandleMidBattleRetreats(actorId, in diffProfile, elapsed, world, blackboard, dispatcher);

        // 1.2 Unblock armies stuck Returning/Merging outside a besieged, ruined, or lost village so they never freeze!
        HandleUnblockStuckReturners(actorId, world, blackboard, dispatcher);

        // 1.5 Track active enemy traffic near Camped armies so stale camps can break camp cleanly
        TrackCampActivity(actorId, elapsed, world, cache, blackboard);

        // Rate-limit non-combat micro slightly on Easy/Normal (0.5s on Hard, 1.0s on Normal/Easy)
        if (elapsed < blackboard.NextMicroAt)
            return handledArmies;
        blackboard.NextMicroAt = elapsed + (difficulty == BotDifficulty.Hard ? 0.5 : 1.0);

        // 1.8 Secure freshly conquered undefended villages (merge/reinforce guard) & absorb excess home guards once recovered
        HandleConqueredProvinceBootstrap(actorId, elapsed, world, cache, blackboard, dispatcher);

        // 2. Fast-wing kiting away from superior counter forces (Spearmen / stronger clusters)
        if (diffProfile.EnableKiting && elapsed >= world.ProtectionUntilSeconds)
            HandleFastWingKiting(actorId, elapsed, world, cache, blackboard, dispatcher);

        // 3. Smart Detach: free excess fighters from unthreatened oasis guards when army is needed
        if (diffProfile.EnableSmartDetach && plan.MilitaryWeight >= 0.55 && ownArmiesBuffer.Count < 10)
            HandleSmartOasisDetach(actorId, elapsed, world, cache, blackboard, dispatcher);

        // 4. Merge fragmented small friendly armies / duplicate site guards
        HandleFriendlyMerges(actorId, difficulty, elapsed, world, cache, blackboard, plan, dispatcher);

        // 5. Keep field supply & automatic loot-collection convoys running smoothly (zero escort deadlocks)
        HandleFieldSupplyAndLoot(actorId, world, cache, dispatcher);

        // 6. Abort hopeless convoy chases if target convoy outruns us and cannot be caught before arrival
        HandleHopelessConvoyChases(actorId, world, cache, blackboard, dispatcher);

        // 7. Abort in-flight battle reinforcements if the battle will end before we arrive (avoid empty marches / late feeds)
        HandleLateBattleReinforcements(actorId, elapsed, in diffProfile, world, cache, blackboard, dispatcher);

        return handledArmies;
    }

    private void HandleMidBattleRetreats(
        Guid actorId,
        in DifficultyProfile diffProfile,
        double elapsed,
        IWorldReadContext world,
        BotBlackboard blackboard,
        BotCommandDispatcher dispatcher)
    {
        var battles = world.Battles;
        if (battles.Count == 0) return;

        var ownedVillagesCount = 0;
        foreach (var v in world.Villages.Values)
            if (!v.Ruined && v.Village.OwnerId == actorId) ownedVillagesCount++;

        var retreatThreshold = diffProfile.RetreatWinConfidenceThreshold;

        for (var b = 0; b < battles.Count; b++)
        {
            var battle = battles[b];
            // Let the battle develop for at least 2 rounds before considering a retreat (prevents twitchy early fleeing)
            if (battle.Status != "Active" || battle.Round < 2) continue;

            var ownOnAttackers = false;
            var ownOnDefenders = false;
            for (var i = 0; i < battle.Attackers.Count; i++)
                if (!battle.Attackers[i].Withdrawn && battle.Attackers[i].Army.OwnerId == actorId) { ownOnAttackers = true; break; }
            if (!ownOnAttackers)
            {
                for (var i = 0; i < battle.Defenders.Count; i++)
                    if (!battle.Defenders[i].Withdrawn && battle.Defenders[i].Army.OwnerId == actorId) { ownOnDefenders = true; break; }
            }
            if (!ownOnAttackers && !ownOnDefenders) continue;

            // Compute live combined ForceProfiles directly from current battle members
            var attProfile = CombineBattleSide(battle.Attackers, world);
            var defProfile = CombineBattleSide(battle.Defenders, world);

            // 2:1 Encirclement rule awareness: if opposing side has >= 2x total active fighters, retreat is locked by game rules!
            var ourSideProfile = ownOnAttackers ? attProfile : defProfile;
            var enemySideProfile = ownOnAttackers ? defProfile : attProfile;
            if (ourSideProfile.TotalFighters <= 0 || enemySideProfile.TotalFighters >= ourSideProfile.TotalFighters * 2)
                continue;

            var est = CombatEstimator.EstimateBattle(attProfile, defProfile);
            var ourWinConfidence = ownOnAttackers ? est.WinConfidence : (1.0 - est.WinConfidence);
            var expectedStayLossRatio = ownOnAttackers ? est.ExpectedAttackerLossRatio : est.ExpectedDefenderLossRatio;

            // Explicitly account for ApplyRetreatLoss (20% instant casualties on RecallArmy) and fight decisively:
            // ONLY retreat in clearly doomed battles (>72% expected loss & very low win confidence), never on close fights.
            const double RetreatPenaltyRatio = 0.20;
            if (ourWinConfidence >= retreatThreshold || expectedStayLossRatio <= RetreatPenaltyRatio + 0.52)
                continue;

            var ourTimeline = CombatEstimator.EstimateBattleTimeline(
                ourSideProfile,
                enemySideProfile,
                ownOnAttackers,
                battle.Round,
                Math.Max(0.0, battle.NextRound - elapsed),
                0.0);

            var ourSide = ownOnAttackers ? battle.Attackers : battle.Defenders;
            for (var i = 0; i < ourSide.Count; i++)
            {
                var member = ourSide[i];
                if (member.Withdrawn || member.Convoy is not null) continue;
                var army = member.Army;
                if (army.OwnerId != actorId || army.Routing) continue;

                var remainingFighters = CountFighters(army);
                if (remainingFighters < 18) continue;

                // Don't retreat ONLY if friendly reinforcements are actually incoming AND fast enough to arrive BEFORE we lose!
                var nearbyAllyHelp = 0.0;
                var allArmies = world.Armies;
                for (var k = 0; k < allArmies.Count; k++)
                {
                    var ally = allArmies[k];
                    if (ally.Id == army.Id || ally.Routing || ally.Order is "Returning" or "Battle" || !world.AreAllied(actorId, ally.OwnerId)) continue;
                    var distToBattle = LogisticsWorld.Distance(ally.Position, army.Position);
                    if (distToBattle > 420.0) continue;
                    var movingTowardUs = distToBattle <= 65.0
                        || (ally.Order is "Attacking" or "Marching" or "Reinforcing"
                            && LogisticsWorld.Distance(ally.Destination, army.Position) <= 120.0);
                    if (!movingTowardUs) continue;
                    var allyEta = Math.Max(0.0, distToBattle - 35.0) / Math.Max(1.0, ally.Speed);
                    if (allyEta <= ourTimeline.RemainingSeconds - 1.5)
                        nearbyAllyHelp += CountFighters(ally);
                }
                if (nearbyAllyHelp >= remainingFighters * 1.2) continue;

                // Exception 1: Hold Crown Keep aggressively during active contest (only bail if utterly hopeless, never near win)
                var nearActiveCastle = world.Castle.Active && LogisticsWorld.Distance(army.Position, world.Castle.Position) <= 180.0;
                if (nearActiveCastle && (world.Castle.Progress >= 180.0 || ourWinConfidence >= 0.14))
                    continue;

                // Exception 2: Desperate defense of last surviving settlement
                if (ownedVillagesCount <= 1 && army.DefendingSiteId is { } siteId
                    && world.Villages.TryGetValue(siteId, out var defendedCity)
                    && defendedCity.Village.OwnerId == actorId)
                    continue;

                if (dispatcher.RecallArmy(actorId, army.Id).Accepted)
                {
                    blackboard.TacticalRetreatsCount++;
                    var enemyPower = ownOnAttackers ? defProfile.EffectiveCombatPower : attProfile.EffectiveCombatPower;
                    blackboard.Memory.RecordDangerZone(army.Position, Math.Max(400.0, enemyPower), elapsed);
                    var homePos = world.Villages.TryGetValue(army.HomeVillageId, out var home)
                        ? home.Village.Position
                        : army.Position;
                    blackboard.ArmyAssignments[army.Id] = new ArmyAssignment(
                        MilitaryTaskKind.TacticalRetreat,
                        null,
                        homePos,
                        elapsed,
                        elapsed + 10.0,
                        1.0,
                        "Retreat");
                    handledArmies.Add(army.Id);
                }
            }
        }
    }

    private static ForceProfile CombineBattleSide(List<BattleMember> members, IWorldReadContext world)
    {
        var combined = ForceProfile.Empty;
        for (var i = 0; i < members.Count; i++)
        {
            var m = members[i];
            if (m.Withdrawn || m.Army.Routing || m.Army.Troops.Count == 0) continue;
            var smithy = world.Villages.TryGetValue(m.Army.HomeVillageId, out var home)
                ? home.BuildingLevel(BuildingType.Smithy)
                : 1;
            var profile = CombatEstimator.FromArmy(m.Army, smithy);
            combined = CombatEstimator.Combine(in combined, in profile);
        }
        return combined;
    }

    private void HandleFastWingKiting(
        Guid actorId,
        double elapsed,
        IWorldReadContext world,
        WorldIntelCache cache,
        BotBlackboard blackboard,
        BotCommandDispatcher dispatcher)
    {
        var allArmies = world.Armies;
        for (var i = 0; i < ownArmiesBuffer.Count; i++)
        {
            var army = ownArmiesBuffer[i];
            if (handledArmies.Contains(army.Id) || army.Routing || world.IsArmyEngaged(army)) continue;
            if (army.Order is "Returning" or "Merging" or "Scouting" or "Camping" or "Capturing") continue;
            if (MilitaryBrain.IsLockedCastleHolder(army, actorId, world)) continue;

            var ownProfile = cache.GetArmyProfile(army.Id);
            // Fast mounted wing check (cavalry wing, not scout-only)
            if (ownProfile.TotalFighters < 6 || ownProfile.ScoutCount >= ownProfile.TotalFighters) continue;
            if (ownProfile.MountedRatio < 0.70 || ownProfile.MinSpeed < 30.0) continue;

            // Find closest dangerous hostile force (especially Spearman/anti-cavalry counter clusters)
            Army? worstThreat = null;
            var worstThreatDist = double.MaxValue;
            var threatProfile = ForceProfile.Empty;

            for (var j = 0; j < allArmies.Count; j++)
            {
                var enemy = allArmies[j];
                if (enemy.Routing || enemy.Order == "Returning" || world.AreAllied(actorId, enemy.OwnerId)) continue;
                var dist = LogisticsWorld.Distance(army.Position, enemy.Position);
                var chasingMe = enemy.TargetId == army.Id && enemy.Order == "Attacking";
                // Prevent endless advance-and-flee loops: only kite threats actively chasing us or dangerously close (<= 165)
                if (!chasingMe && (dist > 165.0 || world.IsArmyEngaged(enemy))) continue;
                if (chasingMe && dist > 340.0) continue;

                var eProf = cache.GetArmyProfile(enemy.Id);
                if (eProf.TotalFighters < 6) continue;

                var est = CombatEstimator.EstimateBattle(ownProfile, eProf);
                var counteredByAntiCav = eProf.AntiCavalryDef > ownProfile.TotalAttack * 0.85 && est.WinConfidence < 0.48;
                if ((est.WinConfidence < 0.42 || counteredByAntiCav) && dist < worstThreatDist)
                {
                    worstThreat = enemy;
                    worstThreatDist = dist;
                    threatProfile = eProf;
                }
            }

            if (worstThreat is null) continue;

            // Check if nearby allied forces already turn the battle strongly in our favor
            var combinedFriendly = ownProfile;
            for (var j = 0; j < allArmies.Count; j++)
            {
                var ally = allArmies[j];
                if (ally.Id == army.Id || ally.Routing || !world.AreAllied(actorId, ally.OwnerId)) continue;
                if (LogisticsWorld.Distance(army.Position, ally.Position) <= 220.0)
                {
                    var aProf = cache.GetArmyProfile(ally.Id);
                    combinedFriendly = CombatEstimator.Combine(in combinedFriendly, in aProf);
                }
            }
            if (CombatEstimator.EstimateBattle(combinedFriendly, threatProfile).WinConfidence >= 0.58)
                continue;

            // Compute evasion waypoint away from the threat, biased toward home village
            var homePos = world.Villages.TryGetValue(army.HomeVillageId, out var home)
                ? home.Village.Position
                : new Position(LogisticsWorld.MapCenter, LogisticsWorld.MapCenter);

            var dx = army.Position.X - worstThreat.Position.X;
            var dy = army.Position.Y - worstThreat.Position.Y;
            var len = Math.Sqrt(dx * dx + dy * dy);
            if (len < 1e-3) { dx = homePos.X - army.Position.X; dy = homePos.Y - army.Position.Y; len = Math.Max(1.0, Math.Sqrt(dx * dx + dy * dy)); }
            var ux = dx / len;
            var uy = dy / len;

            var hdx = homePos.X - army.Position.X;
            var hdy = homePos.Y - army.Position.Y;
            var hlen = Math.Max(1.0, Math.Sqrt(hdx * hdx + hdy * hdy));

            var kiteX = Math.Clamp(army.Position.X + (ux * 0.72 + (hdx / hlen) * 0.28) * 320.0, LogisticsWorld.MapMinimum + 80, LogisticsWorld.MapMaximum - 80);
            var kiteY = Math.Clamp(army.Position.Y + (uy * 0.72 + (hdy / hlen) * 0.28) * 320.0, LogisticsWorld.MapMinimum + 80, LogisticsWorld.MapMaximum - 80);
            var kitePos = new Position(kiteX, kiteY);

            if (dispatcher.MoveArmy(actorId, army.Id, kitePos).Accepted)
            {
                blackboard.RecentKiteAvoidance[army.Id] = (worstThreat.Position, elapsed + 14.0);
                blackboard.ArmyAssignments[army.Id] = new ArmyAssignment(
                    MilitaryTaskKind.KiteReposition,
                    null,
                    kitePos,
                    elapsed,
                    elapsed + 8.0,
                    0.85,
                    "Kite");
                handledArmies.Add(army.Id);
            }
        }
    }

    private void HandleSmartOasisDetach(
        Guid actorId,
        double elapsed,
        IWorldReadContext world,
        WorldIntelCache cache,
        BotBlackboard blackboard,
        BotCommandDispatcher dispatcher)
    {
        for (var i = 0; i < ownArmiesBuffer.Count; i++)
        {
            var army = ownArmiesBuffer[i];
            if (handledArmies.Contains(army.Id) || army.Routing || world.IsArmyEngaged(army)) continue;
            if (army.Order != "Guarding" || army.DefendingSiteId is not { } siteId) continue;
            if (army.SupportedOwnerId != actorId) continue;

            // Only split oversized guards sitting on unthreatened owned oases
            var node = cache.ThreatMap.FindNode(siteId);
            if (node is null || node.Kind != StrategicNodeKind.Oasis || node.UnderSiege) continue;
            var threat = NodeThreatMap.EvaluateNodeThreat(node, actorId, world);
            if (threat.NearbyHostilePower > 50.0) continue;

            var profile = cache.GetArmyProfile(army.Id);
            if (profile.TotalFighters < 20) continue;

            var leaveGuard = Math.Clamp(profile.TotalFighters / 4, 5, 7);
            var advanceSubset = FormationPlanner.PlanDetachLeavingGuard(army, leaveGuard);
            if (advanceSubset is null) continue;

            // Step slightly toward map center so the detached main force immediately enters Idle/Marching for MilitaryBrain
            var cx = LogisticsWorld.MapCenter - army.Position.X;
            var cy = LogisticsWorld.MapCenter - army.Position.Y;
            var clen = Math.Max(1.0, Math.Sqrt(cx * cx + cy * cy));
            var rallyPos = new Position(
                Math.Clamp(army.Position.X + (cx / clen) * 75.0, LogisticsWorld.MapMinimum + 60, LogisticsWorld.MapMaximum - 60),
                Math.Clamp(army.Position.Y + (cy / clen) * 75.0, LogisticsWorld.MapMinimum + 60, LogisticsWorld.MapMaximum - 60));

            if (dispatcher.MoveArmy(actorId, army.Id, rallyPos, advanceSubset).Accepted)
            {
                blackboard.DetachSplitsCount++;
                blackboard.ArmyAssignments[army.Id] = new ArmyAssignment(
                    MilitaryTaskKind.None,
                    null,
                    rallyPos,
                    elapsed,
                    elapsed + 1.5,
                    0.40,
                    "Regroup");
                handledArmies.Add(army.Id);
                return; // At most one split per turn to keep army count tidy
            }
        }
    }

    private void HandleFriendlyMerges(
        Guid actorId,
        BotDifficulty difficulty,
        double elapsed,
        IWorldReadContext world,
        WorldIntelCache cache,
        BotBlackboard blackboard,
        in StrategicPlan plan,
        BotCommandDispatcher dispatcher)
    {
        if (ownArmiesBuffer.Count < 2) return;

        // 1. Consolidate duplicate Guarding detachments at the same unthreatened site
        for (var i = 0; i < ownArmiesBuffer.Count; i++)
        {
            var a = ownArmiesBuffer[i];
            if (handledArmies.Contains(a.Id) || a.Order != "Guarding" || a.DefendingSiteId is not { } siteId
                || a.Routing || world.IsArmyEngaged(a) || world.IsSiteUnderThreat(siteId))
                continue;

            for (var j = i + 1; j < ownArmiesBuffer.Count; j++)
            {
                var b = ownArmiesBuffer[j];
                if (handledArmies.Contains(b.Id) || b.Order != "Guarding" || b.DefendingSiteId != siteId
                    || b.Routing || world.IsArmyEngaged(b))
                    continue;

                if (dispatcher.MergeArmies(actorId, a.Id, [a.Id, b.Id]).Accepted)
                {
                    blackboard.MergeOrdersCount++;
                    var pos = a.Position;
                    blackboard.ArmyAssignments[a.Id] = new ArmyAssignment(MilitaryTaskKind.MergeRegroup, null, pos, elapsed, elapsed + 6.0, 0.70, "Merge");
                    blackboard.ArmyAssignments[b.Id] = new ArmyAssignment(MilitaryTaskKind.MergeRegroup, null, pos, elapsed, elapsed + 6.0, 0.70, "Merge");
                    handledArmies.Add(a.Id);
                    handledArmies.Add(b.Id);
                    return;
                }
            }
        }

        // 2. Merge ONLY genuinely close or idle fragmented field armies — NEVER pull back large armies on active missions!
        // During Defend stance, still allow Idle field armies to consolidate into a stronger relief force!
        var defendOnlyIdle = plan.Stance == StrategicStance.Defend;

        // Count ONLY free field combat armies (exclude Guarding oasis guards, Scouts, Returning, Camped, Engaged)
        var freeFieldCount = 0;
        for (var i = 0; i < ownArmiesBuffer.Count; i++)
        {
            var a = ownArmiesBuffer[i];
            if (a.Routing || world.IsArmyEngaged(a)) continue;
            if (defendOnlyIdle ? a.Order != "Idle" : a.Order is not ("Idle" or "Marching")) continue;
            var p = cache.GetArmyProfile(a.Id);
            if (p.TotalFighters > 0 && p.ScoutCount < p.TotalFighters)
                freeFieldCount++;
        }
        if (freeFieldCount < 2) return;

        var isMajorPush = plan.Stance is StrategicStance.CastlePrep or StrategicStance.CastleContest or StrategicStance.AllInSiege;
        var consolidateBelow = defendOnlyIdle ? 90 : isMajorPush ? 70 : 48;

        Army? bestA = null;
        Army? bestB = null;
        var bestDist = double.MaxValue;

        for (var i = 0; i < ownArmiesBuffer.Count; i++)
        {
            var a = ownArmiesBuffer[i];
            if (handledArmies.Contains(a.Id) || a.Routing || world.IsArmyEngaged(a)) continue;
            if (defendOnlyIdle ? a.Order != "Idle" : a.Order is not ("Idle" or "Marching")) continue;
            if (MilitaryBrain.IsLockedCastleHolder(a, actorId, world)) continue;
            var pa = cache.GetArmyProfile(a.Id);
            if (pa.TotalFighters <= 0 || pa.ScoutCount >= pa.TotalFighters) continue;
            var aCommittedMarch = a.Order == "Marching" && pa.TotalFighters >= 45
                && blackboard.ArmyAssignments.TryGetValue(a.Id, out var aAssign) && elapsed < aAssign.MinCommitUntil;

            for (var j = i + 1; j < ownArmiesBuffer.Count; j++)
            {
                var b = ownArmiesBuffer[j];
                if (handledArmies.Contains(b.Id) || b.Routing || world.IsArmyEngaged(b)) continue;
                if (defendOnlyIdle ? b.Order != "Idle" : b.Order is not ("Idle" or "Marching")) continue;
                if (MilitaryBrain.IsLockedCastleHolder(b, actorId, world)) continue;
                var pb = cache.GetArmyProfile(b.Id);
                if (pb.TotalFighters <= 0 || pb.ScoutCount >= pb.TotalFighters) continue;
                var bCommittedMarch = b.Order == "Marching" && pb.TotalFighters >= 45
                    && blackboard.ArmyAssignments.TryGetValue(b.Id, out var bAssign) && elapsed < bAssign.MinCommitUntil;

                var dist = LogisticsWorld.Distance(a.Position, b.Position);
                var bothSmallIdle = a.Order == "Idle" && b.Order == "Idle" && pa.TotalFighters < 35 && pb.TotalFighters < 35;
                var pairMaxRange = (aCommittedMarch || bCommittedMarch) ? 220.0
                    : defendOnlyIdle ? 450.0
                    : bothSmallIdle ? 480.0 : 400.0;
                if (dist > pairMaxRange) continue;

                // Preserve agile pure-Cavalry wings: do NOT merge a fast cavalry strike wing into slow foot/siege infantry!
                var aFastCav = pa.MountedRatio >= 0.85 && pa.MinSpeed >= 34.0 && pa.TotalFighters >= 14;
                var bFastCav = pb.MountedRatio >= 0.85 && pb.MinSpeed >= 34.0 && pb.TotalFighters >= 14;
                if ((aFastCav && pb.MinSpeed < 24.0) || (bFastCav && pa.MinSpeed < 24.0))
                    continue;

                var hasWeakPartner = pa.TotalFighters < consolidateBelow || pb.TotalFighters < consolidateBelow;
                var shouldMerge = hasWeakPartner || (freeFieldCount >= 4 && dist <= 300.0);
                if (shouldMerge && dist < bestDist)
                {
                    bestDist = dist;
                    bestA = a;
                    bestB = b;
                }
            }
        }

        if (bestA is not null && bestB is not null && dispatcher.MergeArmies(actorId, bestA.Id, [bestA.Id, bestB.Id]).Accepted)
        {
            blackboard.MergeOrdersCount++;
            var mid = new Position((bestA.Position.X + bestB.Position.X) * 0.5, (bestA.Position.Y + bestB.Position.Y) * 0.5);
            blackboard.ArmyAssignments[bestA.Id] = new ArmyAssignment(MilitaryTaskKind.MergeRegroup, null, mid, elapsed, elapsed + 8.0, 0.72, "Merge");
            blackboard.ArmyAssignments[bestB.Id] = new ArmyAssignment(MilitaryTaskKind.MergeRegroup, null, mid, elapsed, elapsed + 8.0, 0.72, "Merge");
            handledArmies.Add(bestA.Id);
            handledArmies.Add(bestB.Id);
        }
    }

    private static void HandleNomadRelocation(
        Guid actorId,
        double elapsed,
        IWorldReadContext world,
        WorldIntelCache cache,
        BotBlackboard blackboard,
        in StrategicPlan plan,
        BotCommandDispatcher dispatcher)
    {
        var cost = LogisticsWorld.NomadRelocationCost;
        foreach (var village in world.Villages.Values)
        {
            if (village.Ruined || village.Village.OwnerId != actorId) continue;
            if (village.Village.Tribe != TribeType.Mongols) continue;
            if (village.Besieged || village.Relocating || elapsed < village.RelocateAfter) continue;
            if (!village.Resources.Covers(cost)) continue;

            // Cannot relocate during active defense battle at this village
            var inDefenseBattle = false;
            var allArmies = world.Armies;
            Army? approachingOverwhelming = null;
            var ownGar = cache.GetVillageGarrisonProfile(village.Village.Id);
            var wallMult = CombatEstimator.WallProtectionMultiplier(village.BuildingLevel(BuildingType.Wall), TribeType.Mongols, 100);

            for (var i = 0; i < allArmies.Count; i++)
            {
                var a = allArmies[i];
                if (a.DefendingSiteId == village.Village.Id && a.Order == "Battle") { inDefenseBattle = true; break; }
                if (a.Order == "Approaching" && a.TargetId == village.Village.Id && !a.Routing && !world.AreAllied(actorId, a.OwnerId))
                {
                    var dist = LogisticsWorld.Distance(a.Position, village.Village.Position);
                    if (dist >= 140.0)
                    {
                        var attProf = cache.GetArmyProfile(a.Id);
                        var est = CombatEstimator.EstimateBattle(attProf, ownGar, wallMult, isSiege: true);
                        if (est.WinConfidence >= 0.72) approachingOverwhelming = a;
                    }
                }
            }
            if (inDefenseBattle) continue;

            Position? desiredTarget = null;
            var castlePos = world.Castle.Position;
            var distToCastle = LogisticsWorld.Distance(village.Village.Position, castlePos);

            if (approachingOverwhelming is not null)
            {
                // Tactical evasion: relocate away from overwhelming approaching enemy
                var dx = village.Village.Position.X - approachingOverwhelming.Position.X;
                var dy = village.Village.Position.Y - approachingOverwhelming.Position.Y;
                var len = Math.Max(1.0, Math.Sqrt(dx * dx + dy * dy));
                var baseAngle = Math.Atan2(dy / len, dx / len);
                desiredTarget = FindValidRelocationPoint(village, world, village.Village.Position, baseAngle, 550.0, 950.0);
            }
            else
            {
                // Purposeful strategic relocation ONLY when there is a real strategic justification:
                // 1) Far from Crown Keep (> 1450) during CastlePrep/CastleContest (and not already holding Keep), OR
                // 2) Home sector is heavily outnumbered with <= 1 nearby owned oases.
                var holdingCastle = world.Castle.Active && world.Castle.Controller == actorId;
                var homeNode = cache.ThreatMap.FindNode(village.Village.Id);
                var homeThreat = homeNode is not null ? NodeThreatMap.EvaluateNodeThreat(homeNode, actorId, world) : default;
                var sectorOverrun = elapsed >= 360.0
                    && homeThreat.NearbyHostilePower > Math.Max(600.0, homeThreat.NearbyAlliedPower * 1.5)
                    && village.OwnedOases <= 1;
                var castleStagingJustified = plan.Stance is StrategicStance.CastlePrep or StrategicStance.CastleContest
                    && distToCastle > 1450.0
                    && !holdingCastle;

                if ((castleStagingJustified || sectorOverrun)
                    && village.Resources.Wood >= cost.Wood + 400 && village.Resources.Iron >= cost.Iron + 400
                    && village.Resources.Stone >= cost.Stone + 400 && village.Resources.Wheat >= cost.Wheat + 400)
                {
                    var baseAngle = Math.Atan2(village.Village.Position.Y - castlePos.Y, village.Village.Position.X - castlePos.X);
                    desiredTarget = FindValidRelocationPoint(village, world, castlePos, baseAngle, 720.0, 1020.0);
                }
            }

            if (desiredTarget is { } dest && dispatcher.RelocateVillage(actorId, village.Village.Id, dest).Accepted)
            {
                blackboard.RelocationsCount++;
                return;
            }
        }
    }

    private void HandleFieldSupplyAndLoot(
        Guid actorId,
        IWorldReadContext world,
        WorldIntelCache cache,
        BotCommandDispatcher dispatcher)
    {
        for (var i = 0; i < ownArmiesBuffer.Count; i++)
        {
            var army = ownArmiesBuffer[i];
            if (army.Routing || army.Order is "Returning" or "Scouting") continue;

            var profile = cache.GetArmyProfile(army.Id);
            if (profile.TotalFighters <= 0 || profile.ScoutCount >= profile.TotalFighters) continue;

            // Find best unbesieged, non-relocating owned village that ACTUALLY has >= 1 native wagon and enough wheat!
            VillageEconomy? currentSource = world.Villages.TryGetValue(army.SupplyVillageId, out var cur) && !cur.Ruined && cur.Village.OwnerId == actorId
                ? cur
                : null;
            var currentUnavailable = currentSource is null || currentSource.Besieged || currentSource.Relocating;
            var currentCanSupply = !currentUnavailable && CanVillageSupply(currentSource!);
            var currentDist = currentSource is not null ? LogisticsWorld.Distance(currentSource.Village.Position, army.Position) : double.MaxValue;

            VillageEconomy? bestSource = currentUnavailable ? null : currentSource;
            var bestDist = currentUnavailable ? double.MaxValue : currentDist;
            var bestCanSupply = currentCanSupply;

            foreach (var v in world.Villages.Values)
            {
                if (v.Ruined || v.Village.OwnerId != actorId || v.Besieged || v.Relocating) continue;
                var vCanSupply = CanVillageSupply(v);
                // Never switch away from a supplying village to a village lacking wagons or wheat!
                if (bestCanSupply && !vCanSupply) continue;

                var d = LogisticsWorld.Distance(v.Village.Position, army.Position);
                if (bestSource is null
                    || (!bestCanSupply && vCanSupply)
                    || (vCanSupply == bestCanSupply && d < bestDist * 0.65))
                {
                    bestSource = v;
                    bestDist = d;
                    bestCanSupply = vCanSupply;
                }
            }

            var needSwitchSource = bestSource is not null && bestSource.Village.Id != army.SupplyVillageId;
            var stalledOnEscorts = army.Escorts > 0 && (army.SupplyStatus == "Waiting for escorts" || army.Loot.Total >= 1500);
            var needsAutoSupply = !army.AutoSupplyEnabled && (army.Order is "Capturing" or "Sieging" or "Camped" || army.Loot.Total >= 1500);

            if (needSwitchSource || stalledOnEscorts || needsAutoSupply)
            {
                dispatcher.ConfigureSupply(
                    actorId,
                    army.Id,
                    enabled: true,
                    wagons: 0, // 0 = auto-size exact food & loot-collection wagons in LogisticsWorld.Supply
                    escorts: 0,
                    sourceVillageId: bestSource?.Village.Id);
            }
        }
    }

    private void HandleHopelessConvoyChases(
        Guid actorId,
        IWorldReadContext world,
        WorldIntelCache cache,
        BotBlackboard blackboard,
        BotCommandDispatcher dispatcher)
    {
        var corridors = cache.ThreatMap.ActiveCorridors;
        var convoys = world.Convoys;

        for (var i = 0; i < ownArmiesBuffer.Count; i++)
        {
            var army = ownArmiesBuffer[i];
            if (handledArmies.Contains(army.Id) || army.Order != "Intercepting" || army.Routing || world.IsArmyEngaged(army))
                continue;

            Convoy? targetConvoy = null;
            for (var c = 0; c < convoys.Count; c++)
                if (convoys[c].Id == army.TargetId) { targetConvoy = convoys[c]; break; }

            if (targetConvoy is null || targetConvoy.InBattle) continue;

            // Resolve convoy destination from active corridors (or source village if returning)
            Position? convoyDest = null;
            for (var k = 0; k < corridors.Count; k++)
            {
                if (corridors[k].ConvoyId == targetConvoy.Id)
                {
                    convoyDest = corridors[k].Returning ? corridors[k].Start : corridors[k].End;
                    break;
                }
            }
            if (convoyDest is null && targetConvoy.Returning && world.Villages.TryGetValue(targetConvoy.SourceVillageId, out var src))
                convoyDest = src.Village.Position;

            if (convoyDest is { } dest && !MilitaryBrain.CanCatchMovingTarget(army.Position, army.Speed, targetConvoy.Position, dest, targetConvoy.Speed))
            {
                // Stop hopeless chase and release commit lock so MilitaryBrain immediately picks a productive target
                if (dispatcher.MoveArmy(actorId, army.Id, army.Position).Accepted)
                    blackboard.ArmyAssignments.Remove(army.Id);
            }
        }
    }

    private void HandleLateBattleReinforcements(
        Guid actorId,
        double elapsed,
        in DifficultyProfile diffProfile,
        IWorldReadContext world,
        WorldIntelCache cache,
        BotBlackboard blackboard,
        BotCommandDispatcher dispatcher)
    {
        var battles = world.Battles;

        for (var i = 0; i < ownArmiesBuffer.Count; i++)
        {
            var army = ownArmiesBuffer[i];
            if (handledArmies.Contains(army.Id) || army.Order != "Attacking" || army.Routing || world.IsArmyEngaged(army))
                continue;
            if (!blackboard.ArmyAssignments.TryGetValue(army.Id, out var assign) || assign.MissionTag != "Assist")
                continue;
            if (army.TargetId is not { } targetEnemyId)
                continue;

            // Find the active battle containing our target enemy
            BattleState? targetBattle = null;
            for (var b = 0; b < battles.Count; b++)
            {
                var candidate = battles[b];
                if (candidate.Status != "Active") continue;
                var found = false;
                for (var m = 0; m < candidate.Attackers.Count; m++)
                    if (!candidate.Attackers[m].Withdrawn && candidate.Attackers[m].Army.Id == targetEnemyId) { found = true; break; }
                if (!found)
                {
                    for (var m = 0; m < candidate.Defenders.Count; m++)
                        if (!candidate.Defenders[m].Withdrawn && candidate.Defenders[m].Army.Id == targetEnemyId) { found = true; break; }
                }
                if (found) { targetBattle = candidate; break; }
            }

            var myProfile = cache.GetArmyProfile(army.Id);
            if (targetBattle is null)
            {
                // The battle already ended while we were en route! Only continue if we can cleanly win solo against the target army.
                var targetProfile = cache.GetArmyProfile(targetEnemyId);
                if (targetProfile.TotalFighters <= 0 || CombatEstimator.EstimateBattle(myProfile, targetProfile).WinConfidence < diffProfile.MinOffensiveWinConfidence)
                {
                    if (dispatcher.MoveArmy(actorId, army.Id, army.Position).Accepted)
                        blackboard.ArmyAssignments.Remove(army.Id);
                }
                continue;
            }

            var alliedAtt = false;
            var alliedDef = false;
            for (var k = 0; k < targetBattle.Attackers.Count; k++)
                if (!targetBattle.Attackers[k].Withdrawn && world.AreAllied(actorId, targetBattle.Attackers[k].Army.OwnerId)) { alliedAtt = true; break; }
            for (var k = 0; k < targetBattle.Defenders.Count; k++)
                if (!targetBattle.Defenders[k].Withdrawn && world.AreAllied(actorId, targetBattle.Defenders[k].Army.OwnerId)) { alliedDef = true; break; }

            if (alliedAtt == alliedDef)
            {
                if (dispatcher.MoveArmy(actorId, army.Id, army.Position).Accepted)
                    blackboard.ArmyAssignments.Remove(army.Id);
                continue;
            }

            var allyProfile = CombineBattleSide(alliedAtt ? targetBattle.Attackers : targetBattle.Defenders, world);
            var enemyProfile = CombineBattleSide(alliedAtt ? targetBattle.Defenders : targetBattle.Attackers, world);
            var battlePos = targetBattle.Attacker.Position;
            var dist = LogisticsWorld.Distance(army.Position, battlePos);

            var assistTask = new MilitaryTask(
                MilitaryTaskKind.AttackArmy,
                targetEnemyId,
                battlePos,
                0.84,
                enemyProfile,
                1.0,
                false,
                FormationPurpose.FastRaid,
                AttackObjective.Raid,
                OasisMode.Capture,
                2,
                "Assist",
                AlliedBattleSupport: allyProfile,
                AllyIsAttackerInBattle: alliedAtt,
                BattleRound: targetBattle.Round,
                BattleSecondsUntilNextRound: Math.Max(0.0, targetBattle.NextRound - elapsed),
                IsActiveBattleAssist: true);

            if (!MilitaryBrain.EvaluateBattleAssistViability(myProfile, dist, army.Speed, assistTask, in diffProfile, out _))
            {
                if (dispatcher.MoveArmy(actorId, army.Id, army.Position).Accepted)
                    blackboard.ArmyAssignments.Remove(army.Id);
            }
        }
    }

    private static Position? FindValidRelocationPoint(
        VillageEconomy city,
        IWorldReadContext world,
        Position anchor,
        double baseAngle,
        double minRadius,
        double maxRadius)
    {
        ReadOnlySpan<double> angleOffsets = [0.0, 0.25, -0.25, 0.55, -0.55, 0.90, -0.90, 1.30, -1.30];
        ReadOnlySpan<double> radii = [minRadius, (minRadius + maxRadius) * 0.5, maxRadius];
        var castlePos = world.Castle.Position;

        for (var rIdx = 0; rIdx < radii.Length; rIdx++)
        {
            var radius = radii[rIdx];
            for (var aIdx = 0; aIdx < angleOffsets.Length; aIdx++)
            {
                var angle = baseAngle + angleOffsets[aIdx];
                var x = anchor.X + Math.Cos(angle) * radius;
                var y = anchor.Y + Math.Sin(angle) * radius;
                if (x < LogisticsWorld.MapMinimum + 120 || x > LogisticsWorld.MapMaximum - 120
                    || y < LogisticsWorld.MapMinimum + 120 || y > LogisticsWorld.MapMaximum - 120)
                    continue;

                var candidate = new Position(x, y);
                if (LogisticsWorld.Distance(candidate, city.Village.Position) < 60.0) continue;
                if (LogisticsWorld.Distance(candidate, castlePos) < LogisticsWorld.NomadRelocationCastleSpacing + 25.0) continue;

                var valid = true;
                foreach (var other in world.Villages.Values)
                {
                    if (other == city || other.Ruined) continue;
                    if (LogisticsWorld.Distance(candidate, other.Village.Position) < LogisticsWorld.NomadRelocationVillageSpacing + 20.0
                        || (other.RelocateTarget is { } reserved && LogisticsWorld.Distance(candidate, reserved) < LogisticsWorld.NomadRelocationVillageSpacing + 20.0))
                    { valid = false; break; }
                }
                if (!valid) continue;

                var oases = world.Oases;
                for (var o = 0; o < oases.Count; o++)
                {
                    if (LogisticsWorld.Distance(candidate, oases[o].Position) < LogisticsWorld.NomadRelocationOasisSpacing + 20.0)
                    { valid = false; break; }
                }
                if (valid) return candidate;
            }
        }
        return null;
    }

    private void HandleUnblockStuckReturners(
        Guid actorId,
        IWorldReadContext world,
        BotBlackboard blackboard,
        BotCommandDispatcher dispatcher)
    {
        for (var i = 0; i < ownArmiesBuffer.Count; i++)
        {
            var army = ownArmiesBuffer[i];
            if (handledArmies.Contains(army.Id) || army.Routing || world.IsArmyEngaged(army)) continue;
            if (CountFighters(army) <= 0) continue;

            var stuckReturning = army.Order == "Returning"
                && (!world.Villages.TryGetValue(army.HomeVillageId, out var home)
                    || home.Ruined
                    || home.Village.OwnerId != actorId
                    || home.Besieged);

            var stuckMergingToVillage = army.Order == "Merging"
                && army.MergeVillageId is { } mergeVid
                && (!world.Villages.TryGetValue(mergeVid, out var mergeVillage)
                    || mergeVillage.Ruined
                    || mergeVillage.Village.OwnerId != actorId
                    || mergeVillage.Besieged);

            if (!stuckReturning && !stuckMergingToVillage) continue;

            // Convert blocked Returning/Merging army immediately back to Idle (do NOT add to handledArmies so MilitaryBrain commands it this turn!)
            if (dispatcher.MoveArmy(actorId, army.Id, army.Position).Accepted)
                blackboard.ArmyAssignments.Remove(army.Id);
        }
    }

    private void TrackCampActivity(
        Guid actorId,
        double elapsed,
        IWorldReadContext world,
        WorldIntelCache cache,
        BotBlackboard blackboard)
    {
        var corridors = cache.ThreatMap.ActiveCorridors;
        for (var i = 0; i < ownArmiesBuffer.Count; i++)
        {
            var army = ownArmiesBuffer[i];
            if (army.Order != "Camped")
            {
                blackboard.CampQuietSince.Remove(army.Id);
                continue;
            }
            if (world.IsArmyEngaged(army))
            {
                blackboard.CampQuietSince.Remove(army.Id);
                continue;
            }

            var watchRange = (army.CampRadius ?? 120.0) + 180.0;
            var hasActiveTraffic = false;
            for (var c = 0; c < corridors.Count; c++)
            {
                var corr = corridors[c];
                if (world.AreAllied(actorId, corr.OwnerId)) continue;
                if (PointToSegmentDistance(army.Position, corr.Start, corr.End) <= watchRange)
                {
                    hasActiveTraffic = true;
                    break;
                }
            }

            if (hasActiveTraffic)
                blackboard.CampQuietSince.Remove(army.Id);
            else if (!blackboard.CampQuietSince.ContainsKey(army.Id))
                blackboard.CampQuietSince[army.Id] = elapsed;
        }
    }

    private void HandleConqueredProvinceBootstrap(
        Guid actorId,
        double elapsed,
        IWorldReadContext world,
        WorldIntelCache cache,
        BotBlackboard blackboard,
        BotCommandDispatcher dispatcher)
    {
        var ownedCount = 0;
        foreach (var v in world.Villages.Values)
            if (!v.Ruined && v.Village.OwnerId == actorId) ownedCount++;

        // 1. Absorb our own village Guarding detachments back into garrison once the village built >= 25 self-fighters
        for (var i = 0; i < ownArmiesBuffer.Count; i++)
        {
            var a = ownArmiesBuffer[i];
            if (handledArmies.Contains(a.Id) || a.Routing || world.IsArmyEngaged(a)) continue;
            if (a.Order != "Guarding" || a.DefendingSiteId is not { } siteId) continue;
            if (!world.Villages.TryGetValue(siteId, out var defendedCity) || defendedCity.Ruined || defendedCity.Besieged
                || defendedCity.Village.OwnerId != actorId || world.IsSiteUnderThreat(siteId))
                continue;

            var gar = cache.GetVillageGarrisonProfile(siteId);
            if (gar.TotalFighters - gar.ScoutCount >= 25
                && dispatcher.MergeArmies(actorId, siteId, [a.Id]).Accepted)
            {
                blackboard.MergeOrdersCount++;
                handledArmies.Add(a.Id);
            }
        }

        // 2. Secure any newly conquered / undefended owned village (< 25 fighters) with a nearby Idle conquering army
        foreach (var city in world.Villages.Values)
        {
            if (city.Ruined || city.Besieged || city.Relocating || city.Village.OwnerId != actorId) continue;
            var gar = cache.GetVillageGarrisonProfile(city.Village.Id);
            var garrisonFighters = gar.TotalFighters - gar.ScoutCount;
            if (garrisonFighters >= 25) continue;
            // Only trigger on a genuinely empty conquered village (garrison == 0) or when owning 2+ provinces
            if (ownedCount < 2 && garrisonFighters > 0) continue;

            // Check if already protected/reinforced/merged-into by >= 20 friendly fighters
            var coveredFighters = garrisonFighters;
            var allArmies = world.Armies;
            for (var k = 0; k < allArmies.Count; k++)
            {
                var other = allArmies[k];
                if (other.Routing || !world.AreAllied(actorId, other.OwnerId)) continue;
                var coveringThis = (other.DefendingSiteId == city.Village.Id && other.Order is "Guarding" or "Reinforcing")
                    || (other.OwnerId == actorId && other.Order == "Merging" && other.MergeVillageId == city.Village.Id);
                if (coveringThis)
                    coveredFighters += CountFighters(other);
            }
            if (coveredFighters >= 25) continue;

            // Find closest Idle field army near this freshly conquered village (typically the conquering stack!)
            Army? nearestIdle = null;
            var bestDist = 220.0;
            for (var i = 0; i < ownArmiesBuffer.Count; i++)
            {
                var a = ownArmiesBuffer[i];
                if (handledArmies.Contains(a.Id) || a.Routing || a.Order != "Idle" || world.IsArmyEngaged(a)) continue;
                if (MilitaryBrain.IsLockedCastleHolder(a, actorId, world)) continue;
                var p = cache.GetArmyProfile(a.Id);
                if (p.TotalFighters < 10 || p.ScoutCount >= p.TotalFighters) continue;
                var d = LogisticsWorld.Distance(a.Position, city.Village.Position);
                if (d <= bestDist)
                {
                    bestDist = d;
                    nearestIdle = a;
                }
            }

            if (nearestIdle is null) continue;
            var armyFighters = CountFighters(nearestIdle);
            var neededGuard = Math.Max(15, 25 - coveredFighters);

            if (armyFighters <= 45)
            {
                // Merge the entire army straight into the newly conquered village (puts them behind walls + deposits loot!)
                if (dispatcher.MergeArmies(actorId, city.Village.Id, [nearestIdle.Id]).Accepted)
                {
                    blackboard.MergeOrdersCount++;
                    blackboard.ArmyAssignments[nearestIdle.Id] = new ArmyAssignment(
                        MilitaryTaskKind.MergeRegroup, city.Village.Id, city.Village.Position, elapsed, elapsed + 8.0, 0.90, "SecureProvince");
                    handledArmies.Add(nearestIdle.Id);
                }
            }
            else if (FormationPlanner.PlanDetachForVillageGuard(nearestIdle, neededGuard) is { } guardSubset
                && dispatcher.Reinforce(actorId, nearestIdle.Id, city.Village.Id, guardSubset).Accepted)
            {
                // Original army takes the guard Reinforce order; newly detached surplus remainder stays Idle for MilitaryBrain this turn!
                blackboard.DetachSplitsCount++;
                blackboard.ArmyAssignments[nearestIdle.Id] = new ArmyAssignment(
                    MilitaryTaskKind.DefendHome, city.Village.Id, city.Village.Position, elapsed, elapsed + 10.0, 0.90, "GuardProvince");
                handledArmies.Add(nearestIdle.Id);
            }
        }
    }

    private static bool CanVillageSupply(VillageEconomy village)
    {
        if (village.FoodShortage || village.Resources.Wheat < 400) return false;
        var trainings = village.Training;
        for (var i = 0; i < trainings.Count; i++)
        {
            if (trainings[i].Unit.Role == UnitRole.Wagon)
                return village.RawGarrison.GetValueOrDefault(trainings[i].Unit.UnitId) >= 1;
        }
        return false;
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

    private static int CountFighters(Army army)
    {
        var count = 0;
        for (var i = 0; i < army.Troops.Count; i++)
        {
            var role = army.Troops[i].Unit.Definition.Role;
            if (role is not (UnitRole.Wagon or UnitRole.Governor))
                count += army.Troops[i].Count;
        }
        return count;
    }
}
