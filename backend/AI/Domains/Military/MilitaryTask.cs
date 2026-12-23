using Warzone;
using Warzone.AI.Adapters;
using Warzone.AI.Core;
using Warzone.AI.Profiles;
using Warzone.AI.Spatial;

namespace Warzone.AI.Domains;

internal readonly record struct MilitaryTask(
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
    bool IsActiveBattleAssist = false,
    Guid? TargetOwnerId = null,
    AfterAttack AfterAttack = AfterAttack.Hold)
{
    public double LossLimit { get; init; } = 1;
    public int ReserveFloor { get; init; }
    public double ReserveShare { get; init; }

    public int Reserve(in BotPersonalityProfile personality, int fighters) =>
        Math.Max(personality.HomeReserve(fighters, IsEmergency), Math.Max(ReserveFloor, (int)Math.Ceiling(fighters * ReserveShare)));

    public bool CanWin(ForceProfile force, double confidence)
    {
        var estimate = CombatEstimator.EstimateBattle(force, ExpectedDefense, WallMultiplier, IsSiege);
        return estimate.WinConfidence >= confidence && estimate.ExpectedAttackerLossRatio <= LossLimit;
    }

    public bool CanArriveInTime(Position from, double speed, double remainingSeconds) =>
        Kind != MilitaryTaskKind.CastleContest
        || MilitaryHelpers.CanReachCastle(from, Position, speed, remainingSeconds);
}

/// <summary>
/// Shared zero-allocation tactical geometry, combat viability, and army-state helpers
/// used across MilitaryBrain sub-modules, ArmyCommandGate, and ArmyMicroController.
/// </summary>
internal static class MilitaryHelpers
{
    public static bool CanReachCastle(Position from, Position castle, double speed, double remainingSeconds) =>
        LogisticsWorld.Distance(from, castle) < 45.0 + speed * remainingSeconds;

    public static bool IsLockedCastleHolder(Army army, Guid actorId, IWorldReadContext world)
    {
        var castle = world.Castle;
        if (!castle.Active || army.Routing || army.Order == "Returning" || CountFighters(army) <= 0)
            return false;

        var distToCastle = LogisticsWorld.Distance(army.Position, castle.Position);
        // Never yank an army that is standing inside Crown Keep holding it for us or as the sole allied holder.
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

        // Only lock an army actually standing inside Crown Keep (< 45) holding or actively contesting it.
        return false;
    }

    public static int CountFighters(Army army)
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

    public static int CountActiveFieldArmies(List<Army> own)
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

    public static double DistanceToNearestOwnedVillage(List<VillageEconomy> ownVillages, Position pos, out VillageEconomy nearest)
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

    public static double PointToSegmentDistance(Position p, Position a, Position b)
    {
        var vx = b.X - a.X;
        var vy = b.Y - a.Y;
        var lenSq = vx * vx + vy * vy;
        if (lenSq < 1e-6) return LogisticsWorld.Distance(p, a);
        var t = Math.Clamp(((p.X - a.X) * vx + (p.Y - a.Y) * vy) / lenSq, 0.0, 1.0);
        return LogisticsWorld.Distance(p, new Position(a.X + t * vx, a.Y + t * vy));
    }

    public static Army? FindArmy(IWorldReadContext world, Guid id)
    {
        var all = world.Armies;
        for (var i = 0; i < all.Count; i++)
            if (all[i].Id == id) return all[i];
        return null;
    }

    public static ForceProfile EstimateVisibleCorridorInterceptor(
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

    public static bool EvaluateBattleAssistViability(
        in ForceProfile reinforcingForce,
        double travelDistance,
        double travelSpeed,
        in MilitaryTask task,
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

        if (timeline.AllyWinsWithoutHelp)
            return false;

        if (eta > timeline.RemainingSeconds + 15.0)
            return false;

        var survivingEnemy = ForceProfile.Scale(task.ExpectedDefense, Math.Max(0.22, timeline.EnemySurvivalFractionAtEta));
        var soloEst = CombatEstimator.EstimateBattle(reinforcingForce, survivingEnemy);
        winConfidence = soloEst.WinConfidence;
        return winConfidence >= diffProfile.MinOffensiveWinConfidence;
    }

    public static bool CanCatchMovingTarget(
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
}
