using Warzone;
using Warzone.AI.Adapters;
using Warzone.AI.Spatial;

namespace Warzone.AI.Core;

internal enum CrownKeepRole
{
    None,
    Anchor,
    Disruptor
}

internal readonly record struct TargetAlliedSupport(
    ForceProfile CombinedProfile,
    int AlliedArmyCount,
    int OwnArmyCount,
    bool IncludesHumanAlly);

internal readonly record struct AlliedAidCandidate(
    VillageEconomy TargetVillage,
    bool IsWheatCrisis,
    double Urgency);

/// <summary>
/// Fair, zero-allocation coalition coordinator shared per room via WorldIntelCache (refreshed every 0.5s).
/// Coordinates allied bots (and supports allied human players) through:
/// 1. Real-time AlliedBattleSupport aggregation for every active target (villages, armies, oases, Crown Keep).
/// 2. Shared coalition focus target selection (Crown Keep holder > besieger of ally > runaway leader).
/// 3. Crown Keep Anchor vs. Disruptor role assignment when holding the castle securely.
/// 4. Allied economic aid detection for SendResources shipments.
/// Strictly adheres to Fair Fog-of-War: never peeks at enemy RawGarrison or hidden enemy guards.
/// </summary>
internal sealed class CoalitionBlackboard
{
    private readonly Dictionary<Guid, List<Army>> targetArmies = [];
    private readonly List<List<Army>> listPool = [];
    private readonly Dictionary<Guid, Guid> focusTargetByPlayer = [];
    private readonly Dictionary<Guid, Guid> previousFocusByPlayer = [];
    private readonly Dictionary<Guid, CrownKeepRole> crownRoleByPlayer = [];
    private readonly List<Guid> playerIdsBuffer = [];
    private readonly List<Guid> directAlliesBuffer = [];
    private readonly Dictionary<Guid, long> scoreByPlayer = [];
    private readonly HashSet<Guid> countedArmyIds = [];

    public Guid? EndgameThreat { get; private set; }

    public Guid? LeaderToStop(Guid actor, IWorldReadContext world) =>
        EndgameThreat is { } leader && leader != actor && !world.AreAllied(actor, leader) ? leader : null;

    internal static Guid? FindEndgameThreat(RankSnapshot[] rankings, double remaining)
    {
        if (remaining > 300) return null;
        Guid? leader = null;
        long first = 0, second = 0;
        var alive = 0;
        foreach (var rank in rankings)
        {
            if (rank.Eliminated) continue;
            alive++;
            if (rank.Score > first)
            {
                second = first;
                first = rank.Score;
                leader = rank.PlayerId;
            }
            else second = Math.Max(second, rank.Score);
        }
        return alive >= 3 && first > Math.Max(400, second * 1.25) ? leader : null;
    }

    public void Rebuild(IWorldReadContext world, WorldIntelCache cache)
    {
        // Preserve previous focus targets for hysteresis so coalition focus never flickers every 0.5s
        previousFocusByPlayer.Clear();
        foreach (var kv in focusTargetByPlayer)
            previousFocusByPlayer[kv.Key] = kv.Value;

        // Return pooled lists without allocating
        foreach (var list in targetArmies.Values)
            list.Clear();
        targetArmies.Clear();
        focusTargetByPlayer.Clear();
        crownRoleByPlayer.Clear();

        var poolIdx = 0;
        List<Army> GetOrCreateTargetList(Guid targetId)
        {
            if (targetArmies.TryGetValue(targetId, out var existing))
                return existing;
            List<Army> list;
            if (poolIdx < listPool.Count)
            {
                list = listPool[poolIdx++];
                list.Clear();
            }
            else
            {
                list = new List<Army>(4);
                listPool.Add(list);
                poolIdx++;
            }
            targetArmies[targetId] = list;
            return list;
        }

        // 1. Index all actively committed field armies by their target entity
        var armies = world.Armies;
        for (var i = 0; i < armies.Count; i++)
        {
            var a = armies[i];
            if (a.Routing || a.Order is "Returning" or "Scouting" or "Idle" or "Merging") continue;
            var prof = cache.GetArmyProfile(a.Id);
            if (prof.TotalFighters <= 0 || prof.ScoutCount >= prof.TotalFighters) continue;

            if (a.TargetId is { } tid && a.Order is "Approaching" or "Attacking" or "Sieging" or "Occupying" or "Burning" or "Blockading" or "Capturing" or "Reinforcing")
            {
                GetOrCreateTargetList(tid).Add(a);
            }
            else if (a.DefendingSiteId is { } siteId && a.Order is "Reinforcing" or "Guarding" && world.IsSiteUnderThreat(siteId))
            {
                GetOrCreateTargetList(siteId).Add(a);
            }
        }

        // Also index active sieges so allies already besieging a city are guaranteed to be indexed under city.Id
        var sieges = world.Sieges;
        for (var s = 0; s < sieges.Count; s++)
        {
            var siege = sieges[s];
            if (siege.Status != "Active") continue;
            var list = GetOrCreateTargetList(siege.City.Village.Id);
            for (var k = 0; k < siege.Attackers.Count; k++)
            {
                var att = siege.Attackers[k];
                if (!att.Routing && !list.Contains(att))
                    list.Add(att);
            }
        }

        // 2. Compute per-player coalition focus strictly over DIRECT allies (diplomatic alliances are non-transitive!)
        playerIdsBuffer.Clear();
        foreach (var p in world.Players.Values)
            playerIdsBuffer.Add(p.Id);

        EndgameThreat = FindEndgameThreat(cache.Rankings, world.RemainingSeconds);
        if (playerIdsBuffer.Count < 2) return;

        scoreByPlayer.Clear();
        var rankings = cache.Rankings.Length > 0 ? cache.Rankings : world.GetRankings();
        for (var i = 0; i < rankings.Length; i++)
            scoreByPlayer[rankings[i].PlayerId] = rankings[i].Score;

        for (var i = 0; i < playerIdsBuffer.Count; i++)
        {
            var actor = playerIdsBuffer[i];
            directAlliesBuffer.Clear();
            directAlliesBuffer.Add(actor);
            for (var j = 0; j < playerIdsBuffer.Count; j++)
            {
                var other = playerIdsBuffer[j];
                if (other != actor && world.AreAllied(actor, other))
                    directAlliesBuffer.Add(other);
            }

            if (directAlliesBuffer.Count < 2) continue;

            AssignCoalitionFocusTargetForActor(actor, directAlliesBuffer, world);
        }

        // 3. Assign Crown Keep Anchor / Disruptor roles ONLY to players directly allied with the castle controller
        AssignCrownKeepRoles(playerIdsBuffer, world, cache);
    }

    public TargetAlliedSupport GetAlliedSupport(
        Guid actorId,
        Guid targetId,
        Position targetPos,
        IWorldReadContext world,
        WorldIntelCache cache,
        Guid? excludeArmyId = null)
    {
        var combined = ForceProfile.Empty;
        var alliedCount = 0;
        var ownCount = 0;
        var includesHuman = false;

        if (!targetArmies.TryGetValue(targetId, out var committed) || committed.Count == 0)
            return default;

        countedArmyIds.Clear();
        for (var i = 0; i < committed.Count; i++)
        {
            var a = committed[i];
            if (excludeArmyId is { } ex && a.Id == ex) continue;
            if (a.Routing || !countedArmyIds.Add(a.Id)) continue;
            var isOwn = a.OwnerId == actorId;
            if (!isOwn && !world.AreAllied(actorId, a.OwnerId)) continue;

            var engagedOnTarget = a.Order is "Sieging" or "Battle" or "Capturing" or "Occupying" or "Burning";
            if (!engagedOnTarget && LogisticsWorld.Distance(a.Position, targetPos) > 1800.0)
                continue;

            var prof = cache.GetArmyProfile(a.Id);
            if (prof.TotalFighters <= 0) continue;

            combined = CombatEstimator.Combine(in combined, in prof);
            if (isOwn)
            {
                ownCount++;
            }
            else
            {
                alliedCount++;
                if (world.IsHuman(a.OwnerId))
                    includesHuman = true;
            }
        }

        return new TargetAlliedSupport(combined, alliedCount, ownCount, includesHuman);
    }

    public Guid? GetFocusTarget(Guid actorId) =>
        focusTargetByPlayer.TryGetValue(actorId, out var targetOwnerId) ? targetOwnerId : null;

    public CrownKeepRole GetCrownRole(Guid actorId) =>
        crownRoleByPlayer.TryGetValue(actorId, out var role) ? role : CrownKeepRole.None;

    public AlliedAidCandidate? FindAlliedAidTarget(
        Guid actorId,
        VillageEconomy sourceVillage,
        IWorldReadContext world)
    {
        VillageEconomy? best = null;
        var bestUrgency = 0.0;
        var bestWheatCrisis = false;
        var srcPos = sourceVillage.Village.Position;

        foreach (var v in world.Villages.Values)
        {
            if (v.Ruined || v.Besieged || v.Relocating) continue;
            var ownerId = v.Village.OwnerId;
            if (ownerId == actorId || !world.AreAllied(actorId, ownerId)) continue;

            var dist = LogisticsWorld.Distance(srcPos, v.Village.Position);
            if (dist > 2800.0) continue;

            var cap = Math.Max(1.0, v.Capacity);
            var wheatCrisis = v.FoodShortage || v.Resources.Wheat < Math.Max(400L, (long)(cap * 0.18));
            var lowStock = v.Resources.Total < cap * 0.90 && (v.Resources.Wood < cap * 0.25 || v.Resources.Iron < cap * 0.25 || v.Resources.Stone < cap * 0.25 || wheatCrisis);
            if (!wheatCrisis && !lowStock) continue;

            var urgency = (wheatCrisis ? 0.70 : 0.35)
                + (v.FoodShortage ? 0.25 : 0.0)
                + (world.IsHuman(ownerId) ? 0.12 : 0.0)
                + UtilityCurves.InverseLinear(dist, 300.0, 2800.0) * 0.15;

            if (urgency > bestUrgency)
            {
                bestUrgency = urgency;
                best = v;
                bestWheatCrisis = wheatCrisis;
            }
        }

        return best is not null ? new AlliedAidCandidate(best, bestWheatCrisis, bestUrgency) : null;
    }

    private void AssignCoalitionFocusTargetForActor(Guid actor, List<Guid> directCoalition, IWorldReadContext world)
    {
        // Priority 1: Enemy holding active Crown Keep (strictly non-allied with this actor)
        if (world.Castle.Active && world.Castle.Controller is { } castleHolder
            && castleHolder != actor && !world.AreAllied(actor, castleHolder))
        {
            focusTargetByPlayer[actor] = castleHolder;
            return;
        }

        // Priority 2: Enemy actively besieging this actor or a direct ally's settlement
        var sieges = world.Sieges;
        for (var s = 0; s < sieges.Count; s++)
        {
            var siege = sieges[s];
            if (siege.Status != "Active") continue;
            var defenderOwner = siege.City.Village.OwnerId;
            var attackerOwner = siege.Attacker.OwnerId;
            if ((defenderOwner == actor || world.AreAllied(actor, defenderOwner))
                && attackerOwner != actor && !world.AreAllied(actor, attackerOwner))
            {
                focusTargetByPlayer[actor] = attackerOwner;
                return;
            }
        }

        if (EndgameThreat is { } leader && leader != actor && !world.AreAllied(actor, leader))
        {
            focusTargetByPlayer[actor] = leader;
            return;
        }

        // Priority 3: Highest threat / closest common enemy across this actor's direct allies
        var sumX = 0.0;
        var sumY = 0.0;
        var coalitionCities = 0;
        foreach (var v in world.Villages.Values)
        {
            if (v.Ruined) continue;
            var owner = v.Village.OwnerId;
            if (owner != actor && !world.AreAllied(actor, owner)) continue;
            sumX += v.Village.Position.X;
            sumY += v.Village.Position.Y;
            coalitionCities++;
        }
        if (coalitionCities == 0) return;
        var centroid = new Position(sumX / coalitionCities, sumY / coalitionCities);

        Guid? prevFocus = previousFocusByPlayer.TryGetValue(actor, out var pf) ? pf : null;
        Guid? bestEnemy = null;
        var bestScore = double.NegativeInfinity;
        foreach (var v in world.Villages.Values)
        {
            if (v.Ruined) continue;
            var enemyId = v.Village.OwnerId;
            if (enemyId == actor || world.AreAllied(actor, enemyId)) continue;

            // Bonus when the enemy is also hostile to our direct allies (true shared enemy)
            var hostileToAllies = 0;
            for (var m = 0; m < directCoalition.Count; m++)
            {
                var ally = directCoalition[m];
                if (ally != actor && !world.AreAllied(ally, enemyId))
                    hostileToAllies++;
            }

            var dist = LogisticsWorld.Distance(centroid, v.Village.Position);
            var rankScore = scoreByPlayer.GetValueOrDefault(enemyId, 0L);
            var stickiness = prevFocus == enemyId ? 0.35 : 0.0;
            var sharedBonus = hostileToAllies > 0 ? 0.25 : 0.0;
            var score = rankScore * 0.0015 + v.Village.Level * 0.15 + UtilityCurves.InverseLinear(dist, 400.0, 3400.0) * 1.4 + stickiness + sharedBonus;
            if (score > bestScore)
            {
                bestScore = score;
                bestEnemy = enemyId;
            }
        }

        if (bestEnemy is { } focusId)
            focusTargetByPlayer[actor] = focusId;
    }

    private void AssignCrownKeepRoles(List<Guid> allPlayers, IWorldReadContext world, WorldIntelCache cache)
    {
        var castle = world.Castle;
        if (!castle.Active || castle.Contested || castle.Controller is not { } controller) return;

        // Build direct-ally coalition around the castle controller only (never include non-allied 2-hop players!)
        directAlliesBuffer.Clear();
        directAlliesBuffer.Add(controller);
        for (var i = 0; i < allPlayers.Count; i++)
        {
            var p = allPlayers[i];
            if (p != controller && world.AreAllied(controller, p))
                directAlliesBuffer.Add(p);
        }
        if (directAlliesBuffer.Count < 2) return;

        var armies = world.Armies;
        var alliedCastleFighters = 0;
        var imminentEnemyChallenger = false;

        for (var i = 0; i < armies.Count; i++)
        {
            var a = armies[i];
            if (a.Routing || a.Order == "Returning") continue;
            var dist = LogisticsWorld.Distance(a.Position, castle.Position);
            var prof = cache.GetArmyProfile(a.Id);
            if (prof.TotalFighters < 8) continue;

            if (a.OwnerId == controller || world.AreAllied(controller, a.OwnerId))
            {
                if (dist <= 65.0 || (a.Order == "Capturing" && dist <= 260.0))
                    alliedCastleFighters += prof.TotalFighters;
            }
            else if (dist <= 450.0)
            {
                imminentEnemyChallenger = true;
                break;
            }
        }

        if (imminentEnemyChallenger || alliedCastleFighters < 50) return;

        // Pick Anchor: direct coalition member with heaviest defensive strength on the castle
        var bestAnchor = controller;
        var bestAnchorScore = -1.0;

        for (var m = 0; m < directAlliesBuffer.Count; m++)
        {
            var memberId = directAlliesBuffer[m];
            var castleDef = 0.0;
            var totalDef = 0.0;

            for (var i = 0; i < armies.Count; i++)
            {
                var a = armies[i];
                if (a.OwnerId != memberId || a.Routing || a.Order == "Returning") continue;
                var prof = cache.GetArmyProfile(a.Id);
                var def = prof.AntiInfantryDef + prof.AntiCavalryDef;
                totalDef += def;
                if (LogisticsWorld.Distance(a.Position, castle.Position) <= 85.0)
                    castleDef += def;
            }

            foreach (var v in world.Villages.Values)
            {
                if (v.Ruined || v.Village.OwnerId != memberId) continue;
                var gp = cache.GetVillageGarrisonProfile(v.Village.Id);
                totalDef += (gp.AntiInfantryDef + gp.AntiCavalryDef) * 0.35;
            }

            // Favor the current castle controller when they already hold meaningful forces on the keep
            var score = castleDef * 2.5 + totalDef * 0.4 + (memberId == controller && castleDef > 0 ? 500.0 : 0.0);
            if (score > bestAnchorScore)
            {
                bestAnchorScore = score;
                bestAnchor = memberId;
            }
        }

        for (var m = 0; m < directAlliesBuffer.Count; m++)
        {
            var memberId = directAlliesBuffer[m];
            crownRoleByPlayer[memberId] = memberId == bestAnchor ? CrownKeepRole.Anchor : CrownKeepRole.Disruptor;
        }
    }
}
