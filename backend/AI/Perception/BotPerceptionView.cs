using Warzone;
using Warzone.AI.Adapters;
using Warzone.AI.Profiles;
using Warzone.AI.Spatial;

namespace Warzone.AI.Perception;

internal readonly record struct SiteDefenseEstimate(
    ForceProfile Profile,
    double WallMultiplier,
    bool IsScouted,
    double Confidence,
    bool IsBrokenTarget = false);

/// <summary>
/// Fair Fog-of-War perception layer for UtilityV2 bots.
/// Never reads an unscouted enemy village's hidden RawGarrison or hidden oasis guards directly;
/// uses real own/allied ScoutedSiteIntel, recent own/allied victorious siege reports, publicly visible
/// smoke (RaidedUntil), observed oasis DangerZone power, or conservative public cues.
/// </summary>
internal static class BotPerceptionView
{
    /// <summary>
    /// Fair live-vision check: returns true only when an owned or allied village/non-retreating army
    /// directly observes the area and zero visible non-hidden hostile forces are present nearby.
    /// Never reads enemy RawGarrison or hidden Guarding armies.
    /// </summary>
    public static bool IsLocationObservedClear(
        Guid actorId,
        Position position,
        double checkRadius,
        IWorldReadContext world)
    {
        var hasFriendlyVision = false;
        foreach (var v in world.Villages.Values)
        {
            if (v.Ruined) continue;
            if ((v.Village.OwnerId == actorId || world.AreAllied(actorId, v.Village.OwnerId))
                && LogisticsWorld.Distance(v.Village.Position, position) <= 320.0)
            {
                hasFriendlyVision = true;
                break;
            }
        }

        var armies = world.Armies;
        if (!hasFriendlyVision)
        {
            for (var i = 0; i < armies.Count; i++)
            {
                var a = armies[i];
                if (a.Routing || a.Order == "Returning") continue;
                if ((a.OwnerId == actorId || world.AreAllied(actorId, a.OwnerId))
                    && LogisticsWorld.Distance(a.Position, position) <= 240.0)
                {
                    hasFriendlyVision = true;
                    break;
                }
            }
        }

        if (!hasFriendlyVision) return false;

        for (var i = 0; i < armies.Count; i++)
        {
            var enemy = armies[i];
            if (enemy.Routing || enemy.OwnerId == actorId || world.AreAllied(actorId, enemy.OwnerId)) continue;
            if (enemy.Order == "Guarding" && enemy.DefendingSiteId is not null) continue; // Fair Fog-of-War: never peek hidden guards
            if (LogisticsWorld.Distance(enemy.Position, position) <= checkRadius)
                return false;
        }

        return true;
    }

    public static bool TryGetSharedScoutedSite(Guid actorId, Guid siteId, IWorldReadContext world, out ScoutedSiteIntel? bestIntel)
    {
        bestIntel = null;
        if (world.TryGetScoutedSite(actorId, siteId, out var own) && own is not null)
            bestIntel = own;

        foreach (var p in world.Players.Values)
        {
            if (p.Id == actorId || !world.AreAllied(actorId, p.Id)) continue;
            if (world.TryGetScoutedSite(p.Id, siteId, out var allyIntel) && allyIntel is not null)
            {
                if (bestIntel is null || allyIntel.ScoutedAt > bestIntel.ScoutedAt)
                    bestIntel = allyIntel;
            }
        }
        return bestIntel is not null;
    }

    public static SiteDefenseEstimate EstimateSettlementDefense(
        Guid actorId,
        VillageEconomy targetCity,
        SiegeState? activeSiege,
        IWorldReadContext world,
        WorldIntelCache cache,
        EnemyModelMemory memory,
        in DifficultyProfile difficulty)
    {
        var cityId = targetCity.Village.Id;
        var ownerId = targetCity.Village.OwnerId;
        var tribe = targetCity.Village.Tribe;
        var wallHpPercent = activeSiege?.Wall ?? 100.0;
        var elapsed = world.ElapsedSeconds;
        var visibleSmoke = targetCity.RaidedUntil > elapsed;

        // 1. Exact intelligence from own OR allied Scout report (decays slightly over its 120s TTL)
        if (TryGetSharedScoutedSite(actorId, cityId, world, out var intel) && intel is not null)
        {
            var ttl = Math.Max(1.0, intel.ExpiresAt - intel.ScoutedAt);
            var ageFrac = Math.Clamp((elapsed - intel.ScoutedAt) / ttl, 0.0, 1.0);
            var smithyEst = Math.Max(1, intel.SettlementLevel / 2);
            var profile = CombatEstimator.FromUnitCounts(intel.Forces, smithyEst);
            var wallMult = CombatEstimator.WallProtectionMultiplier(intel.WallLevel, tribe, wallHpPercent);
            var confidence = 1.0 - ageFrac * 0.25;
            var isBroken = visibleSmoke || profile.TotalFighters <= 12;
            return new SiteDefenseEstimate(profile, wallMult, IsScouted: true, Confidence: confidence, IsBrokenTarget: isBroken);
        }

        // 2. Shared alliance combat intel: if we or an ally JUST won a Siege/Battle at this city within 90s,
        // we know its garrison was wiped or shattered — don't hallucinate 60 phantom defenders!
        var reports = world.Reports;
        ReportState? latestAlliedWin = null;
        for (var i = reports.Count - 1; i >= 0; i--)
        {
            var r = reports[i];
            if (r.Status == "Active" || r.VillageId != cityId) continue;
            if (elapsed - r.UpdatedAt > 90.0) continue;
            if (r.Kind is not ("Siege" or "Battle")) continue;
            if (r.Winner is { } winner && world.AreAllied(actorId, winner) && world.AreAllied(actorId, r.Attacker))
            {
                if (latestAlliedWin is null || r.UpdatedAt > latestAlliedWin.UpdatedAt)
                    latestAlliedWin = r;
            }
        }

        if (latestAlliedWin is not null)
        {
            var secondsSinceBreak = Math.Max(0.0, elapsed - latestAlliedWin.UpdatedAt);
            // Allow modest trickle of newly trained defenders since the wipe (~1 unit per 12s)
            var recoveringFighters = (int)Math.Clamp(Math.Floor(secondsSinceBreak / 12.0), 0, 10);
            var memBreak = memory.GetEnemy(ownerId);
            var breakMounted = memBreak is { CombatSamples: > 0 } ? memBreak.ObservedMountedRatio : 0.25;
            var breakProfile = SynthesizeTribeForce(tribe, recoveringFighters, breakMounted, Math.Max(1, targetCity.Village.Level / 2));
            var breakWall = memBreak is { ObservedWallLevel: > 0 } ? Math.Max(0, memBreak.ObservedWallLevel - 2) : Math.Clamp(targetCity.Village.Level / 3, 0, 4);
            breakProfile = AddVisibleCityDefenders(actorId, cityId, targetCity.Village.Position, world, cache, breakProfile);
            var breakWallMult = CombatEstimator.WallProtectionMultiplier(breakWall, tribe, wallHpPercent);
            return new SiteDefenseEstimate(breakProfile, breakWallMult, IsScouted: true, Confidence: 0.85, IsBrokenTarget: true);
        }

        // 3. Fair Fog-of-War heuristic estimate (publicly visible info ONLY — zero RawGarrison peeking!)
        var visibleLevel = targetCity.Village.Level;
        var mem = memory.GetEnemy(ownerId);
        var mountedShare = mem is { CombatSamples: > 0 } ? mem.ObservedMountedRatio : 0.25;
        var estimatedWall = mem is { ObservedWallLevel: > 0 }
            ? mem.ObservedWallLevel
            : Math.Clamp(visibleLevel / 2, 1, 8);

        // Realistic garrison estimate from publicly visible settlement level + time progression + fog uncertainty
        var timeScale = Math.Clamp(elapsed / 600.0, 0.35, 1.45);
        var baseFighters = (int)Math.Round(Math.Clamp((8 + visibleLevel * 3.0) * timeScale, 12, 58)
            * (1.0 + difficulty.FogEstimationUncertainty * 0.35));

        // Publicly visible smoke (RaidedUntil > elapsed) tells ANY observer this city was just raided & weakened
        if (visibleSmoke)
            baseFighters = Math.Max(4, (int)Math.Round(baseFighters * 0.28));

        var synthetic = SynthesizeTribeForce(tribe, baseFighters, mountedShare, Math.Max(1, visibleLevel / 2));
        synthetic = AddVisibleCityDefenders(actorId, cityId, targetCity.Village.Position, world, cache, synthetic);

        var wallMultiplier = CombatEstimator.WallProtectionMultiplier(estimatedWall, tribe, wallHpPercent);
        return new SiteDefenseEstimate(synthetic, wallMultiplier, IsScouted: false, Confidence: visibleSmoke ? 0.65 : 0.45, IsBrokenTarget: visibleSmoke);
    }

    public static SiteDefenseEstimate EstimateOasisDefense(
        Guid actorId,
        ResourceOasis oasis,
        IWorldReadContext world,
        WorldIntelCache cache,
        EnemyModelMemory memory)
    {
        var wallMult = 1.0 + oasis.WallLevel * 0.05;

        if (oasis.OwnerId is null)
            return new SiteDefenseEstimate(ForceProfile.Empty, 1.0, IsScouted: true, Confidence: 1.0);

        // 1. Exact own OR allied scouted oasis intel
        if (TryGetSharedScoutedSite(actorId, oasis.Id, world, out var intel) && intel is not null)
        {
            var profile = CombatEstimator.FromUnitCounts(intel.Forces, 2);
            return new SiteDefenseEstimate(profile, 1.0 + intel.WallLevel * 0.05, IsScouted: true, Confidence: 0.90);
        }

        // 2. Unscouted enemy oasis: do NOT peek at hidden Guarding armies; estimate from public wall/level + our observed DangerZone memory!
        var ownerTribe = world.Players.TryGetValue(oasis.OwnerId.Value, out var ownerPlayer)
            ? ownerPlayer.Tribe
            : TribeType.Romans;
        var estGuards = oasis.WallLevel > 0
            ? Math.Clamp(10 + oasis.WallLevel * 4 + oasis.Level * 3, 12, 42)
            : Math.Clamp(8 + oasis.Level * 4, 8, 24);
        var mountedShare = memory.GetEnemy(oasis.OwnerId.Value)?.ObservedMountedRatio ?? 0.25;
        var estProfile = SynthesizeTribeForce(ownerTribe, estGuards, mountedShare, 2);

        // If we previously fought & lost at this oasis, respect the observed enemy force power
        // UNLESS our/allied forces currently have direct live vision of the oasis with no visible hostiles.
        var observedClear = IsLocationObservedClear(actorId, oasis.Position, 220.0, world);
        var observedDangerPower = observedClear ? 0.0 : memory.GetObservedDangerPower(oasis.Position);
        if (observedDangerPower > estProfile.EffectiveCombatPower && estProfile.EffectiveCombatPower > 1.0)
        {
            var scale = Math.Clamp(observedDangerPower / estProfile.EffectiveCombatPower, 1.0, 5.0);
            var scaledGuards = Math.Clamp((int)Math.Ceiling(estGuards * scale), estGuards, 120);
            estProfile = SynthesizeTribeForce(ownerTribe, scaledGuards, Math.Max(mountedShare, 0.45), 3);
        }

        // Add any non-hidden visible enemy armies currently battling or occupying the oasis
        var armies = world.Armies;
        for (var i = 0; i < armies.Count; i++)
        {
            var a = armies[i];
            if (a.Routing || world.AreAllied(actorId, a.OwnerId)) continue;
            if (a.Order == "Guarding" && a.DefendingSiteId == oasis.Id) continue; // Hidden guard
            if (LogisticsWorld.Distance(a.Position, oasis.Position) <= 50.0)
            {
                var ap = cache.GetArmyProfile(a.Id);
                estProfile = CombatEstimator.Combine(in estProfile, in ap);
            }
        }

        return new SiteDefenseEstimate(estProfile, wallMult, IsScouted: false, Confidence: observedDangerPower > 0 ? 0.72 : 0.50);
    }

    private static ForceProfile AddVisibleCityDefenders(
        Guid actorId,
        Guid cityId,
        Position cityPos,
        IWorldReadContext world,
        WorldIntelCache cache,
        ForceProfile baseProfile)
    {
        var armies = world.Armies;
        for (var i = 0; i < armies.Count; i++)
        {
            var a = armies[i];
            if (a.Routing || world.AreAllied(actorId, a.OwnerId)) continue;
            if (a.Order == "Guarding" && a.DefendingSiteId == cityId) continue; // Hidden guard in Fog-of-War
            if (LogisticsWorld.Distance(a.Position, cityPos) <= 90.0)
            {
                var ap = cache.GetArmyProfile(a.Id);
                baseProfile = CombatEstimator.Combine(in baseProfile, in ap);
            }
        }
        return baseProfile;
    }

    private static ForceProfile SynthesizeTribeForce(TribeType tribe, int totalFighters, double mountedShare, int smithyLevel)
    {
        if (totalFighters <= 0) return ForceProfile.Empty;
        var prefix = tribe.ToString().ToLowerInvariant();
        var mountedCount = (int)Math.Round(totalFighters * Math.Clamp(mountedShare, 0.0, 0.8));
        var footCount = Math.Max(0, totalFighters - mountedCount);
        var spearCount = footCount / 2;
        var infCount = footCount - spearCount;

        var counts = new Dictionary<string, int>(3);
        if (infCount > 0) counts[$"{prefix}-infantry"] = infCount;
        if (spearCount > 0) counts[$"{prefix}-spearman"] = spearCount;
        if (mountedCount > 0)
        {
            var cavKey = tribe == TribeType.Persians ? "persians-cavalry" : $"{prefix}-lightcavalry";
            counts[cavKey] = mountedCount;
        }
        return CombatEstimator.FromUnitCounts(counts, smithyLevel);
    }
}
