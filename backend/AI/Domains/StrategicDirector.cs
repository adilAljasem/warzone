using Warzone;
using Warzone.AI.Adapters;
using Warzone.AI.Core;
using Warzone.AI.Profiles;
using Warzone.AI.Spatial;

namespace Warzone.AI.Domains;

public enum StrategicStance
{
    Boom,
    Expand,
    Harass,
    AllInSiege,
    Defend,
    CastlePrep,
    CastleContest
}

internal readonly record struct StrategicPlan(
    StrategicStance Stance,
    double EconomyWeight,
    double MilitaryWeight,
    double OasisWeight,
    double CastleWeight,
    double SiegeWeight,
    BuildingType? TechGoal,
    double EvaluatedAt)
{
    public static StrategicPlan Default => new(
        StrategicStance.Boom,
        EconomyWeight: 0.85,
        MilitaryWeight: 0.55,
        OasisWeight: 0.75,
        CastleWeight: 0.15,
        SiegeWeight: 0.25,
        TechGoal: BuildingType.MainHall,
        EvaluatedAt: -1);
}

/// <summary>
/// Macro strategic director evaluated every 3.5s per bot (or immediately when any owned
/// settlement is besieged or threatened by an approaching hostile force).
/// Outputs a StrategicPlan that steers both EconomyBrain and MilitaryBrain.
/// </summary>
internal sealed class StrategicDirector
{
    public const double ReevalIntervalSeconds = 3.5;
    public const double CastlePrepLeadSeconds = 150.0;

    public StrategicPlan Evaluate(in BotTurnContext context, WorldIntelCache cache, BotBlackboard blackboard, in BotPersonalityProfile persProfile)
    {
        var world = context.ReadContext;
        var actorId = context.Player.Id;
        var elapsed = world.ElapsedSeconds;
        var difficulty = context.Difficulty;

        var homeEmergency = HasHomeEmergency(actorId, world, cache);
        var enemyCastleCrisis = world.Castle.Active
            && world.Castle.Controller is { } cHolder
            && !world.AreAllied(actorId, cHolder)
            && world.Castle.Progress >= 60.0;
        var castleStateChanged = (world.Castle.Active && blackboard.CurrentPlan.Stance != StrategicStance.CastleContest && (!homeEmergency || enemyCastleCrisis))
            || (!world.Castle.Active && world.CastleUnlockSeconds - elapsed <= CastlePrepLeadSeconds
                && world.CastleUnlockSeconds - elapsed > 0
                && blackboard.CurrentPlan.Stance is not (StrategicStance.CastlePrep or StrategicStance.Defend));

        if (blackboard.CurrentPlan.EvaluatedAt >= 0
            && !homeEmergency
            && !enemyCastleCrisis
            && !castleStateChanged
            && elapsed < blackboard.NextStrategicEvalAt)
        {
            return blackboard.CurrentPlan;
        }

        var plan = ComputePlan(actorId, in persProfile, difficulty, homeEmergency, world, cache);
        blackboard.CurrentPlan = plan;
        blackboard.ShortTermTechGoal = plan.TechGoal;
        blackboard.NextStrategicEvalAt = elapsed + ReevalIntervalSeconds;
        return plan;
    }

    private static bool HasHomeEmergency(Guid actorId, IWorldReadContext world, WorldIntelCache cache)
    {
        foreach (var village in world.Villages.Values)
        {
            if (village.Ruined || village.Village.OwnerId != actorId) continue;
            if (village.Besieged) return true;
            var node = cache.ThreatMap.FindNode(village.Village.Id);
            if (node is not null)
            {
                if (node.UnderSiege) return true;
                var threat = NodeThreatMap.EvaluateNodeThreat(node, actorId, world);
                if (threat.NearbyHostilePower > 150.0 && threat.ThreatRatio >= 0.45)
                    return true;
            }
        }

        // Also detect enemy armies actively approaching any owned settlement even before entering nearby radius
        var armies = world.Armies;
        for (var i = 0; i < armies.Count; i++)
        {
            var a = armies[i];
            if (a.Routing || a.Order != "Approaching" || a.TargetId is not { } tid) continue;
            if (world.AreAllied(actorId, a.OwnerId)) continue;
            if (world.Villages.TryGetValue(tid, out var city) && !city.Ruined && city.Village.OwnerId == actorId)
                return true;
        }
        return false;
    }

    private static StrategicPlan ComputePlan(
        Guid actorId,
        in BotPersonalityProfile persProfile,
        BotDifficulty difficulty,
        bool homeEmergency,
        IWorldReadContext world,
        WorldIntelCache cache)
    {
        var personality = persProfile.BasePersonality;
        var archetype = persProfile.Archetype;
        var elapsed = world.ElapsedSeconds;
        var shieldActive = elapsed < world.ProtectionUntilSeconds;
        var castle = world.Castle;
        var timeToCastle = world.CastleUnlockSeconds - elapsed;
        var mainHallLevel = 1;
        var barracksLvl = 1;
        var siegeLvl = 1;
        var wallLvl = 1;
        var ownedOases = cache.GetOwnerOwnedOasisCount(actorId);
        var totalOwnPower = 0.0;
        var totalOffensivePower = 0.0;
        var hasSiegeReady = false;
        foreach (var v in world.Villages.Values)
        {
            if (v.Ruined || v.Village.OwnerId != actorId) continue;
            var mh = v.BuildingLevel(BuildingType.MainHall);
            if (mh > mainHallLevel) mainHallLevel = mh;
            var bk = v.BuildingLevel(BuildingType.Barracks);
            if (bk > barracksLvl) barracksLvl = bk;
            var sw = v.BuildingLevel(BuildingType.SiegeWorkshop);
            if (sw > siegeLvl) siegeLvl = sw;
            var wl = v.BuildingLevel(BuildingType.Wall);
            if (wl > wallLvl) wallLvl = wl;
            var gar = cache.GetVillageGarrisonProfile(v.Village.Id);
            totalOwnPower += gar.EffectiveCombatPower;
            totalOffensivePower += gar.OffensiveCombatPower;
            if (gar.CatapultCount > 0 || gar.GovernorCount > 0) hasSiegeReady = true;
        }
        var armies = world.Armies;
        for (var i = 0; i < armies.Count; i++)
        {
            if (armies[i].OwnerId != actorId) continue;
            var p = cache.GetArmyProfile(armies[i].Id);
            totalOwnPower += p.EffectiveCombatPower;
            totalOffensivePower += p.OffensiveCombatPower;
            if (p.CatapultCount > 0 || p.GovernorCount > 0) hasSiegeReady = true;
        }

        // 0. Existential Crown Keep Crisis: if an ENEMY holds Crown Keep >= 120s (leaving <180s to cross the map!),
        // stopping them overrides non-existential skirmishes so outer villages arrive BEFORE the 300s clock finishes!
        var enemyHoldingCastle = castle.Active && castle.Controller is { } castleHolder && !world.AreAllied(actorId, castleHolder);
        if (enemyHoldingCastle && castle.Progress >= 120.0)
        {
            return new StrategicPlan(
                StrategicStance.CastleContest,
                EconomyWeight: 0.30,
                MilitaryWeight: 1.0,
                OasisWeight: 0.02,
                CastleWeight: 1.0,
                SiegeWeight: 0.65,
                TechGoal: BuildingType.Barracks,
                EvaluatedAt: elapsed);
        }

        // 1. Immediate homeland defense overrides non-critical objectives
        if (homeEmergency)
        {
            return new StrategicPlan(
                StrategicStance.Defend,
                EconomyWeight: 0.45,
                MilitaryWeight: 1.0,
                OasisWeight: 0.15,
                CastleWeight: castle.Active && castle.Controller == actorId && castle.Progress >= 200 ? 0.85 : 0.20,
                SiegeWeight: 0.15,
                TechGoal: BuildingType.Barracks,
                EvaluatedAt: elapsed);
        }

        // 2. Crown Keep is open: contest or defend the central victory objective
        if (castle.Active)
        {
            var allyHolding = castle.Controller is { } holder && world.AreAllied(actorId, holder);
            var urgentCastle = !allyHolding || castle.Contested;
            return new StrategicPlan(
                StrategicStance.CastleContest,
                EconomyWeight: urgentCastle ? 0.50 : 0.62,
                MilitaryWeight: 0.96,
                OasisWeight: urgentCastle ? 0.25 : 0.45,
                CastleWeight: urgentCastle ? 1.0 : 0.78,
                SiegeWeight: urgentCastle ? 0.35 : 0.60,
                TechGoal: BuildingType.Smithy,
                EvaluatedAt: elapsed);
        }

        // 3. CastlePrep: 2.5 minutes before Crown Keep opens, build strike force & stage near center
        if (timeToCastle is > 0 and <= CastlePrepLeadSeconds)
        {
            return new StrategicPlan(
                StrategicStance.CastlePrep,
                EconomyWeight: 0.58,
                MilitaryWeight: 0.90,
                OasisWeight: 0.40,
                CastleWeight: 0.85,
                SiegeWeight: 0.30,
                TechGoal: mainHallLevel < 6 ? BuildingType.MainHall : BuildingType.Smithy,
                EvaluatedAt: elapsed);
        }

        // 4. Foundation / Shield protection: Boom economy & claim neutral oases (archetype-tuned duration & tech)
        var boomWindow = archetype switch
        {
            BotArchetype.Boomer or BotArchetype.Merchant => 380.0,
            BotArchetype.Fortress => 340.0,
            BotArchetype.Opportunist => 270.0,
            _ => 0.0 // Raider & Conqueror exit Boom as soon as protection shield drops
        };
        if (persProfile.Tactics?.BoomWindowMultiplier is double boomMult)
            boomWindow *= Math.Clamp(boomMult, 0.40, 1.60);
        if (shieldActive || (elapsed < boomWindow && mainHallLevel < 5))
        {
            var techGoal = mainHallLevel < 5 ? BuildingType.MainHall
                : archetype == BotArchetype.Fortress && wallLvl < 4 ? BuildingType.Wall
                : archetype == BotArchetype.Raider ? BuildingType.Stable
                : barracksLvl < 5 ? BuildingType.Barracks
                : BuildingType.Stable;
            return new StrategicPlan(
                StrategicStance.Boom,
                EconomyWeight: UtilityCurves.Clamp01(0.90 + persProfile.EconomyBias * 0.60),
                MilitaryWeight: UtilityCurves.Clamp01(0.48 + persProfile.MilitaryBias * 0.65),
                OasisWeight: UtilityCurves.Clamp01(0.88 + persProfile.OasisBias * 0.60),
                CastleWeight: 0.10,
                SiegeWeight: UtilityCurves.Clamp01(0.15 + persProfile.SiegeBias * 0.45),
                TechGoal: techGoal,
                EvaluatedAt: elapsed);
        }

        // 5. Expansion: secure 2-3 oases and unlock mid/high-tier military or defensive facilities
        var desiredOases = archetype is BotArchetype.Boomer or BotArchetype.Merchant ? 3 : 2;
        if (ownedOases < desiredOases && elapsed < 780.0 && archetype is not (BotArchetype.Raider or BotArchetype.Conqueror))
        {
            var expandTech = mainHallLevel < 6 ? BuildingType.MainHall
                : archetype == BotArchetype.Fortress && wallLvl < 5 ? BuildingType.Wall
                : BuildingType.Stable;
            return new StrategicPlan(
                StrategicStance.Expand,
                EconomyWeight: UtilityCurves.Clamp01(0.76 + persProfile.EconomyBias * 0.65),
                MilitaryWeight: UtilityCurves.Clamp01(0.70 + persProfile.MilitaryBias * 0.60),
                OasisWeight: UtilityCurves.Clamp01(0.88 + persProfile.OasisBias * 0.55),
                CastleWeight: 0.20,
                SiegeWeight: UtilityCurves.Clamp01(0.42 + persProfile.SiegeBias * 0.60),
                TechGoal: expandTech,
                EvaluatedAt: elapsed);
        }

        // 6. AllInSiege: archetype-differentiated power threshold (Conqueror pushes earliest; Fortress requires clear superiority)
        var baseForceThreshold = difficulty == BotDifficulty.Hard ? 1400.0 : 1100.0;
        var archetypeSiegeMult = archetype switch
        {
            BotArchetype.Conqueror => 0.88,
            BotArchetype.Opportunist => 0.96,
            BotArchetype.Raider => 1.15,
            BotArchetype.Fortress => 1.32,
            _ => 1.05
        };
        var siegeMult = persProfile.Tactics?.SiegePowerMultiplier is double sm ? Math.Clamp(sm, 0.65, 1.50) : 1.0;
        var siegeThreshold = baseForceThreshold * archetypeSiegeMult * siegeMult;
        if ((hasSiegeReady && totalOffensivePower >= siegeThreshold)
            || (archetype == BotArchetype.Conqueror && totalOffensivePower >= baseForceThreshold * 1.10 && mainHallLevel >= 5)
            || (personality == BotPersonality.Aggressive && totalOffensivePower >= baseForceThreshold * 1.25 && mainHallLevel >= 5))
        {
            return new StrategicPlan(
                StrategicStance.AllInSiege,
                EconomyWeight: UtilityCurves.Clamp01(0.54 + persProfile.EconomyBias * 0.45),
                MilitaryWeight: UtilityCurves.Clamp01(0.94 + persProfile.MilitaryBias * 0.30),
                OasisWeight: UtilityCurves.Clamp01(0.44 + persProfile.OasisBias * 0.50),
                CastleWeight: 0.25,
                SiegeWeight: UtilityCurves.Clamp01(0.92 + persProfile.SiegeBias * 0.40),
                TechGoal: siegeLvl < 3 ? BuildingType.SiegeWorkshop : BuildingType.Smithy,
                EvaluatedAt: elapsed);
        }

        // 7. Harass / Fortified Mid-game: Raider leans fast cavalry & raids, Fortress leans walls/smithy/defense, Merchant/Boomer keep stronger economy
        var midTech = archetype == BotArchetype.Fortress && wallLvl < 6
            ? BuildingType.Wall
            : archetype == BotArchetype.Raider
                ? BuildingType.Stable
                : siegeLvl < 3 && mainHallLevel >= 3
                    ? BuildingType.SiegeWorkshop
                    : BuildingType.Stable;
        return new StrategicPlan(
            StrategicStance.Harass,
            EconomyWeight: UtilityCurves.Clamp01(0.66 + persProfile.EconomyBias * 0.75 + persProfile.DefenseBias * 0.20),
            MilitaryWeight: UtilityCurves.Clamp01(0.80 + persProfile.MilitaryBias * 0.60 + persProfile.RaidBias * 0.25),
            OasisWeight: UtilityCurves.Clamp01(0.70 + persProfile.OasisBias * 0.70),
            CastleWeight: 0.25,
            SiegeWeight: UtilityCurves.Clamp01(0.62 + persProfile.SiegeBias * 0.70),
            TechGoal: midTech,
            EvaluatedAt: elapsed);
    }
}
