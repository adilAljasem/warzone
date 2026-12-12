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
        List<Army> availableArmies,
        ArmyCommandGate gate)
    {
        // Never recycle healthy armies back home during an active Crown Keep crisis when they should be contesting!
        var castle = world.Castle;
        var castleCrisis = castle.Active && castle.Controller is { } holder && !world.AreAllied(actorId, holder) && castle.Progress >= 120.0;

        for (var i = 0; i < availableArmies.Count; i++)
        {
            var army = availableArmies[i];
            if (gate.IsHandled(army.Id)) continue;
            if (army.Routing || world.IsArmyEngaged(army) || MilitaryHelpers.IsLockedCastleHolder(army, actorId, world)) continue;

            var staleCamp = army.Order == "Camped"
                && blackboard.CampQuietSince.TryGetValue(army.Id, out var quietSince)
                && elapsed - quietSince >= 75.0;
            if (army.Order != "Idle" && !staleCamp) continue;

            var profile = cache.GetOrComputeArmyProfile(army, world);
            if (profile.TotalFighters <= 0 || profile.ScoutCount >= profile.TotalFighters) continue;
            if (castleCrisis && profile.TotalFighters >= 14) continue;

            var distToNearest = MilitaryHelpers.DistanceToNearestOwnedVillage(ownVillages, army.Position, out _);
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

            if (nearestSafe is not null && gate.TryMergeIntoVillage(army, nearestSafe, "Recycle", 8.0, score: 0.50))
                continue;

            // Safe fallback recall — ArmyCommandGate strictly blocks RecallArmy if home is besieged/ruined/lost!
            gate.TrySafeRecallHome(army);
        }
    }
}
