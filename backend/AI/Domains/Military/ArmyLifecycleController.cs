using Warzone;
using Warzone.AI.Adapters;
using Warzone.AI.Core;
using Warzone.AI.Spatial;

namespace Warzone.AI.Domains;

/// <summary>
/// Manages per-turn military army inventory, stale assignment cleanup, target reservation counting,
/// stale solo blockade release, and anti-freeze idle/depleted/loot-full army recycling.
/// All army orders go exclusively through ArmyCommandGate.
/// </summary>
internal sealed class ArmyLifecycleController
{
    private readonly List<Guid> staleKeys = [];

    public static bool HasHomeEmergency(List<VillageEconomy> villages, Guid actorId, IWorldReadContext world)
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

    public static void CollectArmies(
        Guid actorId,
        double elapsed,
        IWorldReadContext world,
        BotBlackboard blackboard,
        ArmyCommandGate gate,
        bool enemyCastleCrisis,
        bool allowBreakCamp,
        List<Army> ownArmies,
        List<Army> availableArmies)
    {
        ownArmies.Clear();
        availableArmies.Clear();
        var allArmies = world.Armies;
        for (var i = 0; i < allArmies.Count; i++)
        {
            var a = allArmies[i];
            if (a.OwnerId != actorId) continue;
            ownArmies.Add(a);
            if (MilitaryHelpers.IsLockedCastleHolder(a, actorId, world))
            {
                gate.MarkLockedCastleHolder(a);
                continue;
            }
            if (!gate.IsHandled(a.Id) && IsAssignableArmy(a, actorId, world, elapsed, blackboard, enemyCastleCrisis, allowBreakCamp))
                availableArmies.Add(a);
        }
    }

    public static bool IsAssignableArmy(
        Army army,
        Guid actorId,
        IWorldReadContext world,
        double elapsed,
        BotBlackboard blackboard,
        bool enemyCastleCrisis = false,
        bool allowBreakCamp = false)
    {
        if (army.Routing || world.IsArmyEngaged(army)) return false;
        if (army.Order is "Battle" or "Sieging" or "Scouting") return false;
        if (army.Order == "Returning")
        {
            // During an existential Crown Keep crisis, turn healthy non-routing returning armies with food around immediately!
            if (!enemyCastleCrisis || MilitaryHelpers.CountFighters(army) < 16 || army.Wheat < 40) return false;
        }
        if (army.Order == "Merging")
        {
            // During Crown Keep crisis, redirect healthy armies slowly marching back to merge into a village!
            if (!enemyCastleCrisis || army.MergeVillageId is null || MilitaryHelpers.CountFighters(army) < 16) return false;
        }
        if (army.Order == "Camped")
        {
            var staleCamp = blackboard.CampQuietSince.TryGetValue(army.Id, out var quietSince) && elapsed - quietSince >= 75.0;
            if (!allowBreakCamp && !staleCamp) return false;
        }
        if (army.Order == "Guarding" && army.DefendingSiteId is { } siteId)
        {
            if (world.IsSiteUnderThreat(siteId) && !enemyCastleCrisis) return false;
            // Keep lean oasis guards stationed (< 18); during Crown Keep crisis, pull any guard >= 14 fighters into the push!
            if (army.SupportedOwnerId == actorId && MilitaryHelpers.CountFighters(army) < (enemyCastleCrisis ? 14 : 18)) return false;
        }
        return MilitaryHelpers.CountFighters(army) > 0;
    }

    public void PruneStaleAssignments(
        BotBlackboard blackboard,
        List<Army> currentOwned,
        double elapsed,
        Guid actorId,
        IWorldReadContext world)
    {
        if (blackboard.ArmyAssignments.Count > 0)
        {
            staleKeys.Clear();
            foreach (var kv in blackboard.ArmyAssignments)
            {
                var id = kv.Key;
                Army? found = null;
                for (var i = 0; i < currentOwned.Count; i++)
                    if (currentOwned[i].Id == id) { found = currentOwned[i]; break; }

                // Clean up dead armies AND completed/idle/guarding/returning assignments so Idle armies NEVER self-deadlock target caps!
                if (found is null
                    || ((found.Order is "Idle" or "Guarding" or "Returning") && !MilitaryHelpers.IsLockedCastleHolder(found, actorId, world)))
                {
                    staleKeys.Add(id);
                }
            }
            for (var i = 0; i < staleKeys.Count; i++)
                blackboard.ArmyAssignments.Remove(staleKeys[i]);
        }

        if (blackboard.CampQuietSince.Count > 0)
        {
            staleKeys.Clear();
            foreach (var id in blackboard.CampQuietSince.Keys)
            {
                var activeCamp = false;
                for (var i = 0; i < currentOwned.Count; i++)
                    if (currentOwned[i].Id == id && currentOwned[i].Order == "Camped") { activeCamp = true; break; }
                if (!activeCamp) staleKeys.Add(id);
            }
            for (var i = 0; i < staleKeys.Count; i++)
                blackboard.CampQuietSince.Remove(staleKeys[i]);
        }

        if (blackboard.RecentKiteAvoidance.Count > 0)
        {
            staleKeys.Clear();
            foreach (var kv in blackboard.RecentKiteAvoidance)
            {
                if (elapsed >= kv.Value.Until) { staleKeys.Add(kv.Key); continue; }
                var found = false;
                for (var i = 0; i < currentOwned.Count; i++)
                    if (currentOwned[i].Id == kv.Key) { found = true; break; }
                if (!found) staleKeys.Add(kv.Key);
            }
            for (var i = 0; i < staleKeys.Count; i++)
                blackboard.RecentKiteAvoidance.Remove(staleKeys[i]);
        }

        if (blackboard.ArmyIdleSince.Count > 0)
        {
            staleKeys.Clear();
            foreach (var id in blackboard.ArmyIdleSince.Keys)
            {
                var stillIdle = false;
                for (var i = 0; i < currentOwned.Count; i++)
                    if (currentOwned[i].Id == id && currentOwned[i].Order == "Idle") { stillIdle = true; break; }
                if (!stillIdle) staleKeys.Add(id);
            }
            for (var i = 0; i < staleKeys.Count; i++)
                blackboard.ArmyIdleSince.Remove(staleKeys[i]);
        }
    }

    public static void PreCountCommittedTargets(
        List<Army> own,
        BotBlackboard blackboard,
        Dictionary<Guid, int> reservedTargetCounts)
    {
        reservedTargetCounts.Clear();
        for (var i = 0; i < own.Count; i++)
        {
            var a = own[i];
            // Never reserve targets for Idle, Guarding, or Returning armies (fixes self-deadlock!)
            if (a.Order is "Idle" or "Guarding" or "Returning") continue;

            if (a.TargetId is { } tid && a.Order is "Approaching" or "Sieging" or "Occupying" or "Burning" or "Blockading" or "Attacking" or "Intercepting" or "Capturing" or "Scouting" or "Reinforcing")
                reservedTargetCounts[tid] = reservedTargetCounts.GetValueOrDefault(tid) + 1;
            else if (a.Order is "Marching" or "Camping" or "Camped"
                && blackboard.ArmyAssignments.TryGetValue(a.Id, out var assign) && assign.TargetId is { } aid)
                reservedTargetCounts[aid] = reservedTargetCounts.GetValueOrDefault(aid) + 1;
        }
    }

    public static void ReleaseStaleSoloBlockades(
        double elapsed,
        IWorldReadContext world,
        List<Army> own,
        ArmyCommandGate gate)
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
                    if (!gate.TrySafeRecallHome(own[j]))
                        gate.TryReleaseToIdle(own[j], markHandled: false);
                    return;
                }
            }
        }
    }

    public static void RecycleIdleArmies(
        Guid actorId,
        double elapsed,
        IWorldReadContext world,
        WorldIntelCache cache,
        BotBlackboard blackboard,
        List<VillageEconomy> ownVillages,
        List<Army> ownArmies,
        ArmyCommandGate gate)
    {
        // Never recycle healthy armies back home during an active Crown Keep crisis when they should be contesting!
        var castle = world.Castle;
        var castleCrisis = castle.Active && castle.Controller is { } holder && !world.AreAllied(actorId, holder) && castle.Progress >= 120.0;

        for (var i = 0; i < ownArmies.Count; i++)
        {
            var army = ownArmies[i];
            if (gate.IsHandled(army.Id)) continue;
            if (army.Routing || world.IsArmyEngaged(army) || MilitaryHelpers.IsLockedCastleHolder(army, actorId, world)) continue;

            var staleCamp = army.Order == "Camped"
                && blackboard.CampQuietSince.TryGetValue(army.Id, out var quietSince)
                && elapsed - quietSince >= 75.0;
            if (army.Order != "Idle" && !staleCamp) continue;

            var profile = cache.GetOrComputeArmyProfile(army, world);
            var isZeroFighterZombie = profile.TotalFighters <= 0;
            var isIdleScout = profile.TotalFighters > 0 && profile.ScoutCount >= profile.TotalFighters;
            if (castleCrisis && profile.TotalFighters >= 14 && !isIdleScout) continue;

            var distToNearest = MilitaryHelpers.DistanceToNearestOwnedVillage(ownVillages, army.Position, out _);
            var lootFullAway = distToNearest > 35.0 && (army.LootSpace <= 50.0 || army.Loot.Total >= 1500);
            var depleted = isZeroFighterZombie || profile.TotalFighters < 22;

            // Give healthy, non-loot-full Idle armies (and idle scouts) a brief 4s grace window before returning home
            if (!depleted && !lootFullAway && !staleCamp || isIdleScout)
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

            if (nearestSafe is not null && gate.TryMergeIntoVillage(army, nearestSafe, "Recycle", 8.0, score: 0.50))
                continue;

            // Safe fallback recall — ArmyCommandGate strictly blocks RecallArmy if home is besieged/ruined/lost!
            gate.TrySafeRecallHome(army);
        }
    }

    /// <summary>
    /// Prevents multi-village army-cap freezes (e.g. after conquering 3+ villages and capturing their oases):
    /// caps stationary unthreatened oasis guards and guarantees free army-slot headroom for active field forces
    /// by merging excess unthreatened guards back into the nearest safe owned village.
    /// </summary>
    public static void ReclaimExcessGuards(
        Guid actorId,
        IWorldReadContext world,
        WorldIntelCache cache,
        List<VillageEconomy> ownVillages,
        List<Army> ownArmies,
        int maxTotalArmies,
        ArmyCommandGate gate)
    {
        if (ownVillages.Count == 0 || ownArmies.Count == 0) return;

        const int MaxStationaryOasisGuards = 4;
        const int DesiredDispatchHeadroom = 4;

        var totalOwned = ownArmies.Count;
        var activeField = MilitaryHelpers.CountActiveFieldArmies(ownArmies);
        var oasisGuardCount = 0;

        for (var i = 0; i < ownArmies.Count; i++)
        {
            var a = ownArmies[i];
            if (a.Order == "Guarding" && a.DefendingSiteId is { } sid && !world.Villages.ContainsKey(sid))
                oasisGuardCount++;
        }

        // How many stationary oasis guards must be reclaimed to respect both the guard cap and dispatch headroom
        var overGuardCap = Math.Max(0, oasisGuardCount - MaxStationaryOasisGuards);
        var overHeadroom = Math.Max(0, totalOwned - Math.Max(1, maxTotalArmies - DesiredDispatchHeadroom));
        var emergencyZeroField = activeField == 0 && totalOwned >= maxTotalArmies - 1 ? Math.Max(1, overHeadroom) : 0;
        var needToReclaim = Math.Max(overGuardCap, Math.Max(overHeadroom, emergencyZeroField));
        if (needToReclaim <= 0) return;

        var reclaimed = 0;
        while (reclaimed < needToReclaim)
        {
            Army? bestCandidate = null;
            var bestScore = double.MaxValue;

            for (var i = 0; i < ownArmies.Count; i++)
            {
                var army = ownArmies[i];
                if (gate.IsHandled(army.Id) || army.Routing || world.IsArmyEngaged(army)) continue;
                if (army.Order != "Guarding" || army.DefendingSiteId is not { } siteId) continue;
                var isOwnGuard = army.SupportedOwnerId == actorId;
                if (isOwnGuard && world.Villages.ContainsKey(siteId)) continue; // Own village guards handled by HandleConqueredProvinceBootstrap
                if (!isOwnGuard && totalOwned < maxTotalArmies - 2) continue; // Only reclaim unthreatened allied guards when near army cap
                if (world.IsSiteUnderThreat(siteId)) continue;

                var node = cache.ThreatMap.FindNode(siteId);
                var threatPower = node is not null
                    ? NodeThreatMap.EvaluateNodeThreat(node, actorId, world).NearbyHostilePower
                    : 0.0;
                if (threatPower > 80.0 && emergencyZeroField == 0 && totalOwned < maxTotalArmies - 1) continue;

                var fighters = MilitaryHelpers.CountFighters(army);
                // Reclaim smallest, safest (lowest threat), lowest-level oasis guards first (allied guards slightly later)
                var siteLevel = node?.SiteLevel ?? 0;
                var candidateScore = (isOwnGuard ? 0.0 : 250.0) + threatPower * 10.0 + siteLevel * 50.0 + fighters;
                if (candidateScore < bestScore)
                {
                    bestScore = candidateScore;
                    bestCandidate = army;
                }
            }

            if (bestCandidate is null) break;

            VillageEconomy? nearestSafe = null;
            var bestDist = double.MaxValue;
            for (var v = 0; v < ownVillages.Count; v++)
            {
                var cand = ownVillages[v];
                if (cand.Besieged || cand.Relocating) continue;
                var d = LogisticsWorld.Distance(bestCandidate.Position, cand.Village.Position);
                if (d < bestDist)
                {
                    bestDist = d;
                    nearestSafe = cand;
                }
            }

            var moved = (nearestSafe is not null && gate.TryMergeIntoVillage(bestCandidate, nearestSafe, "ReclaimGuard", 8.0, score: 0.55))
                || gate.TrySafeRecallHome(bestCandidate);
            if (!moved) break;

            reclaimed++;
        }
    }
}
