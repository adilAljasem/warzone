using Warzone;
using Warzone.AI.Adapters;
using Warzone.AI.Core;
using Warzone.AI.Perception;
using Warzone.AI.Profiles;
using Warzone.AI.Spatial;

namespace Warzone.AI.Domains;

/// <summary>
/// Geopolitical Utility-based diplomacy engine for UtilityV2 bots.
/// Replaces the legacy random/anti-human-coalition ActSocial with fair, symmetric reasoning:
/// grudge rejection, anti-snowball coalitions against runaway leaders, geographic synergy,
/// realistic human-like thinking pauses, and power-aware endgame betrayal when an ally nears solo victory.
/// </summary>
internal sealed class DiplomacyBrain
{
    private readonly HashSet<Guid> activeRequestIds = [];
    private readonly List<Guid> staleRequestIds = [];

    public void Act(
        in BotTurnContext context,
        WorldIntelCache cache,
        BotBlackboard blackboard,
        in BotPersonalityProfile personality,
        in DifficultyProfile difficulty,
        BotCommandDispatcher dispatcher)
    {
        var world = context.ReadContext;
        var player = context.Player;
        var actorId = player.Id;
        var elapsed = world.ElapsedSeconds;
        var memory = blackboard.Memory;

        // 1. Evaluate pending incoming alliance invitations (with realistic thinking pause)
        HandleIncomingRequests(player, actorId, elapsed, world, cache, blackboard, in personality, memory, dispatcher);

        // 2. Check calculated power-aware endgame betrayal (non-team alliances only, Hard + opportunistic archetypes)
        if (difficulty.EnableEndgameBetrayal && player.Team == 0 && personality.BetrayalWillingness >= 0.45)
            EvaluateEndgameBetrayal(player, actorId, elapsed, world, cache, blackboard, in personality, dispatcher);

        // 3. Outgoing geopolitical alliance proposals (rate-limited by player.NextSocialAction)
        var rally = cache.Coalition.LeaderToStop(actorId, world) != null;
        if (rally) player.NextSocialAction = Math.Min(player.NextSocialAction, elapsed + 21);
        if (elapsed < 20.0 || player.NextSocialAction > elapsed) return;
        player.NextSocialAction = elapsed + (rally ? 12 + blackboard.Rng.Next(10) : 45 + blackboard.Rng.Next(50));

        if (player.Team > 0) return;
        if (world.AllianceCount(actorId) >= personality.MaxAlliances) return;

        TryProposeGeopoliticalAlliance(player, actorId, elapsed, world, cache, blackboard, in personality, memory, dispatcher);
    }

    // Check live public alliances at decision time. Several invitations can be pending at once.
    private static bool IsViablePartner(Guid partnerId, int allies, IWorldReadContext world, Guid runawayLeader) =>
        allies < 2 && partnerId != runawayLeader && !(world.Castle.Active && world.Castle.Controller == partnerId);

    private void HandleIncomingRequests(
        RoomPlayer player,
        Guid actorId,
        double elapsed,
        IWorldReadContext world,
        WorldIntelCache cache,
        BotBlackboard blackboard,
        in BotPersonalityProfile personality,
        EnemyModelMemory memory,
        BotCommandDispatcher dispatcher)
    {
        var pending = world.PendingAllianceRequestsFor(actorId);
        if (player.PendingResponseAt.Count > 0)
        {
            activeRequestIds.Clear();
            staleRequestIds.Clear();
            for (var i = 0; i < pending.Length; i++) activeRequestIds.Add(pending[i].Id);
            foreach (var key in player.PendingResponseAt.Keys)
                if (!activeRequestIds.Contains(key)) staleRequestIds.Add(key);
            for (var i = 0; i < staleRequestIds.Count; i++)
                player.PendingResponseAt.Remove(staleRequestIds[i]);
        }

        if (pending.Length == 0) return;

        var rankings = cache.Rankings.Length > 0 ? cache.Rankings : world.GetRankings();
        FindLeaderStats(rankings, out var leaderId, out var leaderScore, out var avgScore);
        var rally = cache.Coalition.LeaderToStop(actorId, world) != null;
        var hasRunawayLeader = rally || elapsed >= 120.0 && leaderId != Guid.Empty && leaderScore > Math.Max(400, avgScore * 1.35);
        var ownPos = world.PrimaryVillage(actorId)?.Village.Position;

        for (var i = 0; i < pending.Length; i++)
        {
            var req = pending[i];
            if (!world.Players.TryGetValue(req.SenderId, out var sender)) continue;

            // Realistic human-like thinking delay (4s - 10s) even for Hard bots
            if (!player.PendingResponseAt.TryGetValue(req.Id, out var respondAt))
            {
                player.PendingResponseAt[req.Id] = elapsed + 4.0 + blackboard.Rng.NextDouble() * 6.0;
                continue;
            }
            if (elapsed < respondAt) continue;
            player.PendingResponseAt.Remove(req.Id);

            bool accept;
            var sameTeam = player.Team > 0 && player.Team == sender.Team;
            var teamMismatch = (player.Team > 0 || sender.Team > 0) && player.Team != sender.Team;
            var senderAllies = world.AllianceCount(sender.Id);

            if (sameTeam)
            {
                accept = true;
            }
            else if (teamMismatch || (rally && world.AreAllied(sender.Id, leaderId)) || world.AllianceCount(actorId) >= personality.MaxAlliances
                || !IsViablePartner(sender.Id, senderAllies, world, hasRunawayLeader ? leaderId : Guid.Empty))
            {
                accept = false;
            }
            else
            {
                var grudge = memory.GetGrudge(req.SenderId);
                var score = personality.DiplomacyTrust - 0.20 * senderAllies;

                // Grudge strongly blocks alliance with recent aggressors
                score -= UtilityCurves.Linear(grudge, 8.0, 50.0) * 0.70;

                if (hasRunawayLeader && leaderId != actorId && !world.AreAllied(req.SenderId, leaderId))
                    score += rally ? 0.52 : 0.24;

                // Geographic synergy
                var senderPos = world.PrimaryVillage(req.SenderId)?.Village.Position;
                if (ownPos is { } p1 && senderPos is { } p2)
                {
                    var dist = LogisticsWorld.Distance(p1, p2);
                    if (personality.BasePersonality is BotPersonality.Defensive or BotPersonality.Economic)
                        score += UtilityCurves.InverseLinear(dist, 500, 2600) * 0.16;
                    else
                        score += UtilityCurves.Linear(dist, 800, 3000) * 0.12;
                }

                // Openness to forming a first alliance when neutral
                if (world.AllianceCount(actorId) == 0 && grudge < 10.0)
                    score += 0.14;

                accept = score >= 0.50;
            }

            if (dispatcher.RespondAlliance(actorId, req.Id, accept).Accepted)
                blackboard.DiplomacyActionsCount++;
        }
    }

    private static void TryProposeGeopoliticalAlliance(
        RoomPlayer player,
        Guid actorId,
        double elapsed,
        IWorldReadContext world,
        WorldIntelCache cache,
        BotBlackboard blackboard,
        in BotPersonalityProfile personality,
        EnemyModelMemory memory,
        BotCommandDispatcher dispatcher)
    {
        var ownPos = world.PrimaryVillage(actorId)?.Village.Position;
        if (ownPos is null) return;

        var rankings = cache.Rankings.Length > 0 ? cache.Rankings : world.GetRankings();
        FindLeaderStats(rankings, out var leaderId, out var leaderScore, out var avgScore);
        var rally = cache.Coalition.LeaderToStop(actorId, world) != null;
        var hasRunawayLeader = rally || elapsed >= 120.0 && leaderId != Guid.Empty && leaderScore > Math.Max(400, avgScore * 1.35);

        Guid? bestCandidate = null;
        var bestScore = 0.0;

        foreach (var cand in world.Players.Values)
        {
            if (cand.Id == actorId || cand.Team != 0) continue;
            var candCity = world.PrimaryVillage(cand.Id);
            if (candCity is null) continue;
            if (world.AreAllied(actorId, cand.Id) || world.HasPendingAllianceRequest(actorId, cand.Id)
                || world.RecentlyDeclinedAlliance(actorId, cand.Id))
                continue;
            var allies = world.AllianceCount(cand.Id);
            if (rally && world.AreAllied(cand.Id, leaderId)) continue;
            if (!IsViablePartner(cand.Id, allies, world, hasRunawayLeader ? leaderId : Guid.Empty)) continue;
            if (world.PendingIncomingAllianceCount(cand.Id) > 0) continue;

            var grudge = memory.GetGrudge(cand.Id);
            if (grudge >= (rally ? 35.0 : 20.0)) continue;

            var score = personality.DiplomacyTrust * 0.65 - 0.20 * allies;
            score -= UtilityCurves.Linear(grudge, 5.0, 25.0) * 0.35;

            if (hasRunawayLeader && leaderId != actorId && !world.AreAllied(cand.Id, leaderId))
                score += rally ? 0.55 : 0.28;

            var dist = LogisticsWorld.Distance(ownPos.Value, candCity.Village.Position);
            if (personality.BasePersonality is BotPersonality.Defensive or BotPersonality.Economic)
                score += UtilityCurves.InverseLinear(dist, 400, 2800) * 0.24;
            else
                score += UtilityCurves.Linear(dist, 900, 3200) * 0.20;

            // Slight per-bot deterministic noise to prevent all bots inviting the exact same target
            score += blackboard.Rng.NextDouble() * 0.08;

            if (score > bestScore)
            {
                bestScore = score;
                bestCandidate = cand.Id;
            }
        }

        if (bestCandidate is { } targetId && bestScore >= 0.45)
        {
            if (dispatcher.ProposeAlliance(actorId, targetId).Accepted)
                blackboard.DiplomacyActionsCount++;
        }
    }

    private static void EvaluateEndgameBetrayal(
        RoomPlayer player,
        Guid actorId,
        double elapsed,
        IWorldReadContext world,
        WorldIntelCache cache,
        BotBlackboard blackboard,
        in BotPersonalityProfile personality,
        BotCommandDispatcher dispatcher)
    {
        var castle = world.Castle;
        var nearMatchEnd = world.RemainingSeconds <= 180.0;
        var castleThreat = castle.Active && castle.Controller is { } holder && holder != actorId && castle.Progress >= 180.0;
        if (!castleThreat && !nearMatchEnd) return;

        var rankings = cache.Rankings.Length > 0 ? cache.Rankings : world.GetRankings();
        var ownScore = 0L;
        for (var i = 0; i < rankings.Length; i++)
            if (rankings[i].PlayerId == actorId) { ownScore = rankings[i].Score; break; }

        var ownPower = ComputeVisiblePower(actorId, world, cache);
        if (ownPower < 300.0) return; // Never commit suicidal betrayal with almost no fighting force

        foreach (var other in world.Players.Values)
        {
            if (other.Id == actorId || !world.AreAllied(actorId, other.Id)) continue;
            if (player.Team > 0 && player.Team == other.Team) continue; // Fixed teams cannot be broken

            var isCastleWinnerThreat = castle.Active && castle.Controller == other.Id && castle.Progress >= 180.0;
            var otherScore = 0L;
            for (var i = 0; i < rankings.Length; i++)
                if (rankings[i].PlayerId == other.Id) { otherScore = rankings[i].Score; break; }
            var isScoreWinnerThreat = nearMatchEnd && otherScore > Math.Max(1500, ownScore * 1.35);

            if (!isCastleWinnerThreat && !isScoreWinnerThreat) continue;

            // Don't betray an ally currently defending our besieged village
            var allyDefendingUs = false;
            var armies = world.Armies;
            for (var a = 0; a < armies.Count; a++)
            {
                if (armies[a].OwnerId == other.Id && armies[a].SupportedOwnerId == actorId
                    && armies[a].Order is "Guarding" or "Reinforcing")
                { allyDefendingUs = true; break; }
            }
            if (allyDefendingUs) continue;

            // Fair allied power comparison: allies share full army/garrison vision — avoid suicidal betrayal!
            var allyPower = ComputeVisiblePower(other.Id, world, cache);
            var powerRatio = ownPower / Math.Max(200.0, allyPower);
            if (!isCastleWinnerThreat && powerRatio < 0.65)
                continue;
            if (isCastleWinnerThreat && powerRatio < 0.30 && ownPower < 600.0)
                continue;

            var powerModifier = Math.Clamp((powerRatio - 0.85) * 0.28, -0.22, 0.25);
            var betrayUtility = personality.BetrayalWillingness
                + (isCastleWinnerThreat ? 0.32 : 0.14)
                + powerModifier;
            if (betrayUtility >= 0.74)
            {
                if (dispatcher.BreakAlliance(actorId, other.Id).Accepted)
                {
                    blackboard.BetrayalsCount++;
                    blackboard.DiplomacyActionsCount++;
                    blackboard.Memory.AddGrudge(other.Id, 20.0, elapsed);
                    return;
                }
            }
        }
    }

    private static double ComputeVisiblePower(Guid ownerId, IWorldReadContext world, WorldIntelCache cache)
    {
        var power = 0.0;
        foreach (var v in world.Villages.Values)
        {
            if (v.Ruined || v.Village.OwnerId != ownerId) continue;
            power += cache.GetVillageGarrisonProfile(v.Village.Id).EffectiveCombatPower;
        }
        var armies = world.Armies;
        for (var i = 0; i < armies.Count; i++)
        {
            var a = armies[i];
            if (a.OwnerId != ownerId || a.Routing) continue;
            power += cache.GetArmyProfile(a.Id).EffectiveCombatPower;
        }
        return power;
    }

    private static void FindLeaderStats(RankSnapshot[] rankings, out Guid leaderId, out long leaderScore, out double avgScore)
    {
        leaderId = Guid.Empty;
        leaderScore = 0;
        var sum = 0L;
        var alive = 0;
        for (var i = 0; i < rankings.Length; i++)
        {
            var r = rankings[i];
            if (r.Eliminated) continue;
            alive++;
            sum += r.Score;
            if (r.Score > leaderScore)
            {
                leaderScore = r.Score;
                leaderId = r.PlayerId;
            }
        }
        avgScore = alive > 0 ? sum / (double)alive : 0.0;
    }
}
