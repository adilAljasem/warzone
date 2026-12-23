using Warzone;
using Warzone.AI.Adapters;
using Warzone.AI.Profiles;
using Warzone.AI.Spatial;

namespace Warzone.AI.Perception;

internal sealed class EnemyProfileMemory
{
    public bool IsRival { get; set; }
    public double LastArmySeenAt { get; set; }
    public double LastCasualtyAt { get; private set; }
    public double RecentDeaths { get; private set; }
    private int? previousDeaths;

    public void ObserveDeaths(int deaths, double elapsed, double dt)
    {
        RecentDeaths *= Math.Exp(-dt / 35);
        if (previousDeaths is int previous && deaths > previous)
        {
            RecentDeaths += deaths - previous;
            LastCasualtyAt = elapsed;
        }
        previousDeaths = deaths;
    }

    public double QuietSeconds(double elapsed) => elapsed - Math.Max(LastArmySeenAt, LastCasualtyAt);

    public double GrudgeScore { get; set; }
    public double ObservedMountedRatio { get; set; } = 0.25;
    public int ObservedWallLevel { get; set; }
    public int CombatSamples { get; set; }
    public double LastUpdatedAt { get; set; }
    public double LastRatioSampleAt { get; set; } = double.NegativeInfinity;
}

internal readonly record struct DangerZone(
    Position Position,
    double Radius,
    double ThreatPower,
    double ExpiresAt);

internal readonly record struct CounterCompositionHint(
    double ExpectedEnemyMountedRatio,
    double ExpectedEnemyWallLevel,
    bool NeedAntiCavalry,
    bool NeedHeavySiege,
    bool NeedAntiInfantry,
    int TotalSamples);

/// <summary>
/// Per-bot episodic memory built strictly from observable combat/scout reports and visible field armies:
/// tracks grudges against aggressors, observed enemy unit ratios for Counter-Composition,
/// and recent DangerZones where armies were defeated or forced to retreat.
/// </summary>
internal sealed class EnemyModelMemory
{
    private readonly Dictionary<Guid, EnemyProfileMemory> enemies = [];
    private readonly HashSet<Guid> processedResolvedReports = [];
    private readonly HashSet<Guid> processedActiveReportGrudges = [];
    private readonly List<DangerZone> dangerZones = [];
    private double lastUpdateAt = -1;
    private double lastObservedLossAt = -1;
    private double largestObservedEnemyArmy;
    private double lastLargestObservedAt = -1;
    public int LargestObservedEnemyArmy => (int)Math.Round(largestObservedEnemyArmy);
    public double LastObservedLossAt => lastObservedLossAt;

    public IReadOnlyList<DangerZone> DangerZones => dangerZones;

    public double GetGrudge(Guid enemyId) =>
        enemies.TryGetValue(enemyId, out var m) ? m.GrudgeScore : 0.0;

    public EnemyProfileMemory? GetEnemy(Guid enemyId) =>
        enemies.TryGetValue(enemyId, out var m) ? m : null;

    public void AddGrudge(Guid enemyId, double amount, double elapsed)
    {
        if (enemyId == Guid.Empty || amount <= 0) return;
        var mem = GetOrCreate(enemyId, elapsed);
        mem.GrudgeScore = Math.Min(100.0, mem.GrudgeScore + amount);
        mem.LastUpdatedAt = elapsed;
    }

    public void RecordDangerZone(Position position, double threatPower, double elapsed, double durationSeconds = 120.0)
    {
        // Merge into an existing nearby danger zone if one exists
        for (var i = 0; i < dangerZones.Count; i++)
        {
            if (LogisticsWorld.Distance(dangerZones[i].Position, position) <= 220.0)
            {
                dangerZones[i] = new DangerZone(
                    position,
                    Math.Max(dangerZones[i].Radius, 280.0),
                    Math.Max(dangerZones[i].ThreatPower, threatPower),
                    Math.Max(dangerZones[i].ExpiresAt, elapsed + durationSeconds));
                return;
            }
        }
        if (dangerZones.Count >= 8)
            dangerZones.RemoveAt(0);
        dangerZones.Add(new DangerZone(position, 280.0, threatPower, elapsed + durationSeconds));
    }

    public double GetObservedDangerPower(Position targetPos)
    {
        var maxPower = 0.0;
        for (var i = 0; i < dangerZones.Count; i++)
        {
            var dz = dangerZones[i];
            if (LogisticsWorld.Distance(dz.Position, targetPos) <= dz.Radius && dz.ThreatPower > maxPower)
                maxPower = dz.ThreatPower;
        }
        return maxPower;
    }

    public double GetDangerPenalty(Position targetPos, double ownPower)
    {
        var maxPenalty = 0.0;
        for (var i = 0; i < dangerZones.Count; i++)
        {
            var dz = dangerZones[i];
            if (LogisticsWorld.Distance(dz.Position, targetPos) <= dz.Radius && ownPower < dz.ThreatPower * 1.35)
            {
                var ratio = Math.Clamp(dz.ThreatPower / Math.Max(1.0, ownPower), 0.5, 2.0);
                var penalty = Math.Clamp(0.15 * ratio, 0.12, 0.35);
                if (penalty > maxPenalty) maxPenalty = penalty;
            }
        }
        return maxPenalty;
    }

    public CounterCompositionHint GetCounterHint(Guid actorId, IWorldReadContext world)
    {
        var weightedMounted = 0.0;
        var weightedWall = 0.0;
        var totalWeight = 0.0;
        var samples = 0;

        foreach (var kv in enemies)
        {
            if (world.AreAllied(actorId, kv.Key)) continue;
            var mem = kv.Value;
            if (mem.CombatSamples <= 0 && mem.ObservedWallLevel <= 0) continue;

            var weight = 1.0 + mem.GrudgeScore * 0.04 + Math.Min(3, mem.CombatSamples) * 0.5;
            weightedMounted += mem.ObservedMountedRatio * weight;
            weightedWall += mem.ObservedWallLevel * weight;
            totalWeight += weight;
            samples += mem.CombatSamples;
        }

        if (totalWeight <= 0.0)
            return new CounterCompositionHint(0.25, 2.0, false, false, false, 0);

        var avgMounted = weightedMounted / totalWeight;
        var avgWall = weightedWall / totalWeight;
        return new CounterCompositionHint(
            ExpectedEnemyMountedRatio: avgMounted,
            ExpectedEnemyWallLevel: avgWall,
            NeedAntiCavalry: avgMounted >= 0.40 && samples >= 1,
            NeedHeavySiege: avgWall >= 4.5,
            NeedAntiInfantry: avgMounted <= 0.22 && samples >= 2,
            TotalSamples: samples);
    }

    public void Update(Guid actorId, IWorldReadContext world, WorldIntelCache cache, in BotPersonalityProfile personality)
    {
        var elapsed = world.ElapsedSeconds;
        var dt = lastUpdateAt >= 0 ? Math.Max(0.0, elapsed - lastUpdateAt) : 0.0;
        lastUpdateAt = elapsed;

        // 1. Decay grudges & LargestObservedEnemyArmy, and prune expired or live-observed-clear danger zones
        if (dt > 0)
        {
            var decay = dt * 0.18;
            foreach (var mem in enemies.Values)
            {
                if (mem.GrudgeScore > 0)
                    mem.GrudgeScore = Math.Max(0.0, mem.GrudgeScore - decay);
            }

            if (largestObservedEnemyArmy > 0.0 && lastLargestObservedAt >= 0 && elapsed - lastLargestObservedAt >= 30.0)
            {
                largestObservedEnemyArmy *= Math.Exp(-dt / 180.0);
                if (largestObservedEnemyArmy < 1.0) largestObservedEnemyArmy = 0.0;
            }
        }
        for (var i = dangerZones.Count - 1; i >= 0; i--)
        {
            var dz = dangerZones[i];
            if (dz.ExpiresAt <= elapsed
                || BotPerceptionView.IsLocationObservedClear(actorId, dz.Position, 240.0, world))
            {
                dangerZones.RemoveAt(i);
            }
        }

        foreach (var rank in cache.Rankings)
        {
            if (rank.Eliminated || rank.PlayerId == actorId) continue;
            var rival = GetOrCreate(rank.PlayerId, elapsed);
            rival.IsRival = !world.AreAllied(actorId, rank.PlayerId);
            rival.ObserveDeaths(rank.Dead, elapsed, dt);
        }

        // 2. Process combat & scout reports involving this bot OR allied commanders (shared alliance intel!)
        var reports = world.Reports;
        for (var i = 0; i < reports.Count; i++)
        {
            var r = reports[i];
            var weAttacked = r.Attacker == actorId;
            var weDefended = r.Defender == actorId;
            var allyAttacked = !weAttacked && world.AreAllied(actorId, r.Attacker);
            var allyDefended = !weDefended && r.Defender is { } defId && world.AreAllied(actorId, defId);
            if (!weAttacked && !weDefended && !allyAttacked && !allyDefended) continue;

            // Active attack against us immediately registers grudge
            if (weDefended && r.Attacker != actorId && !world.AreAllied(actorId, r.Attacker)
                && processedActiveReportGrudges.Add(r.Id))
            {
                var baseGrudge = r.Kind switch
                {
                    "Siege" => 35.0,
                    "OasisBurned" => 32.0,
                    "OasisSiege" => 24.0,
                    "Occupation" => 22.0,
                    "Interception" => 18.0,
                    "Battle" => 16.0,
                    "Scout" => 6.0,
                    _ => 10.0
                };
                AddGrudge(r.Attacker, baseGrudge * personality.GrudgeSensitivity, elapsed);
            }

            if (r.Status == "Active" || !processedResolvedReports.Add(r.Id))
                continue;

            var friendlyAttacked = weAttacked || allyAttacked;
            var enemyId = friendlyAttacked ? (r.Defender ?? Guid.Empty) : r.Attacker;
            if (enemyId != Guid.Empty && enemyId != actorId && !world.AreAllied(actorId, enemyId))
            {
                // Learn enemy unit mix from visible report units (skip hidden failed scout reports)
                var canSeeEnemyUnits = !(r.HideDefenderFromAttacker && friendlyAttacked);
                if (canSeeEnemyUnits)
                {
                    var enemyUnits = friendlyAttacked ? r.DefenderSent : r.AttackerSent;
                    ObserveUnitDictionary(enemyId, enemyUnits, elapsed);
                }

                // Learn wall level if siege/scout report included village info
                if (r.VillageId is { } vid && friendlyAttacked && canSeeEnemyUnits && world.TryGetScoutedSite(r.Attacker, vid, out var scouted) && scouted is not null)
                {
                    var mem = GetOrCreate(enemyId, elapsed);
                    mem.ObservedWallLevel = scouted.WallLevel;
                }
            }

            // Record a DangerZone if WE (or our forces) lost the engagement.
            // Never trigger global RegroupUntil/lastObservedLossAt from convoy Interceptions or tiny (<15 fighter) skirmishes.
            if ((weAttacked || weDefended) && r.Kind is "Battle" or "Siege" or "Interception" or "OasisSiege" or "Occupation"
                && r.Winner is { } winner && winner != actorId && !world.AreAllied(actorId, winner))
            {
                var enemyUnits = weAttacked ? r.DefenderSent : r.AttackerSent;
                var ourUnits = weAttacked ? r.AttackerSent : r.DefenderSent;
                var enemyProf = CombatEstimator.FromUnitCounts(enemyUnits, 2);
                var ourProf = CombatEstimator.FromUnitCounts(ourUnits, 1);

                if (enemyProf.TotalFighters >= largestObservedEnemyArmy)
                {
                    largestObservedEnemyArmy = enemyProf.TotalFighters;
                    lastLargestObservedAt = elapsed;
                }

                if (r.Kind != "Interception" && ourProf.TotalFighters >= 15)
                {
                    lastObservedLossAt = elapsed;
                    RecordDangerZone(r.Position, Math.Max(400.0, enemyProf.EffectiveCombatPower), elapsed);
                }
                else if (r.Kind != "Interception" && enemyProf.TotalFighters >= 15)
                {
                    RecordDangerZone(r.Position, Math.Max(400.0, enemyProf.EffectiveCombatPower), elapsed, durationSeconds: 60.0);
                }
            }
        }

        // 3. Observe publicly visible enemy field armies (no hidden oasis/village guards, no scout-only armies)
        var armies = world.Armies;
        for (var i = 0; i < armies.Count; i++)
        {
            var a = armies[i];
            if (a.OwnerId == actorId || a.Routing || world.AreAllied(actorId, a.OwnerId)) continue;
            if (a.Order == "Guarding" && a.DefendingSiteId is not null) continue; // Hidden from non-owners
            if (a.Order == "Scouting") continue;

            var prof = cache.GetArmyProfile(a.Id);
            if (prof.TotalFighters < 6 || prof.ScoutCount >= prof.TotalFighters) continue;
            if (prof.TotalFighters >= largestObservedEnemyArmy)
            {
                largestObservedEnemyArmy = prof.TotalFighters;
                lastLargestObservedAt = elapsed;
            }

            var mem = GetOrCreate(a.OwnerId, elapsed);
            mem.LastArmySeenAt = elapsed;
            if (elapsed - mem.LastRatioSampleAt >= 6.0 || mem.CombatSamples == 0)
            {
                mem.ObservedMountedRatio = mem.CombatSamples == 0
                    ? prof.MountedRatio
                    : mem.ObservedMountedRatio * 0.70 + prof.MountedRatio * 0.30;
                mem.CombatSamples++;
                mem.LastRatioSampleAt = elapsed;
                mem.LastUpdatedAt = elapsed;
            }

            // Immediate grudge when an enemy marches directly onto our settlement (dt-scaled so Easy/Normal/Hard accumulate fairly)
            if (a.Order == "Approaching" && a.TargetId is { } tid
                && world.Villages.TryGetValue(tid, out var city) && !city.Ruined && city.Village.OwnerId == actorId)
            {
                var approachStep = dt > 0.0 ? Math.Min(dt, 4.0) : 0.5;
                AddGrudge(a.OwnerId, 1.5 * approachStep * personality.GrudgeSensitivity, elapsed);
            }
        }
    }

    private void ObserveUnitDictionary(Guid enemyId, Dictionary<string, int> units, double elapsed)
    {
        if (units.Count == 0) return;
        var prof = CombatEstimator.FromUnitCounts(units, 1);
        if (prof.TotalFighters <= 0) return;

        var mem = GetOrCreate(enemyId, elapsed);
        mem.ObservedMountedRatio = mem.CombatSamples == 0
            ? prof.MountedRatio
            : mem.ObservedMountedRatio * 0.55 + prof.MountedRatio * 0.45;
        mem.CombatSamples++;
        mem.LastRatioSampleAt = elapsed;
        mem.LastUpdatedAt = elapsed;
    }

    private EnemyProfileMemory GetOrCreate(Guid enemyId, double elapsed)
    {
        if (!enemies.TryGetValue(enemyId, out var mem))
        {
            mem = new EnemyProfileMemory { LastUpdatedAt = elapsed };
            enemies[enemyId] = mem;
        }
        return mem;
    }
}
