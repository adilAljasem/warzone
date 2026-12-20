using Warzone;
using Warzone.AI.Core;

namespace Warzone.AI.Spatial;

/// <summary>
/// Real combat capability profile for an army, village garrison, or combined force,
/// capturing attack, anti-infantry/anti-cavalry defense, mounted ratio, siege power,
/// smithy bonus, speed, and wheat upkeep without relying on raw troop counts.
/// </summary>
internal readonly record struct ForceProfile(
    double TotalAttack,
    double AntiInfantryDef,
    double AntiCavalryDef,
    double MountedRatio,
    double SiegePower,
    double MinSpeed,
    int TotalFighters,
    double TotalWheatUpkeepPerMin,
    double TotalHitPoints,
    double AttackerEffectiveDefVsInfantry,
    double AttackerEffectiveDefVsCavalry,
    double SmithyModifier,
    int RamCount,
    int CatapultCount,
    int GovernorCount,
    int ScoutCount,
    int WagonCount,
    double OffensiveCombatPower = 0.0)
{
    public static ForceProfile Empty => new(0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1.0, 0, 0, 0, 0, 0, 0.0);

    /// <summary>
    /// Scalar summary of general combat strength for spatial threat maps.
    /// </summary>
    public double EffectiveCombatPower => TotalFighters <= 0
        ? 0.0
        : (TotalAttack * 0.55 + (AntiInfantryDef + AntiCavalryDef) * 0.225);

    public static ForceProfile Combine(in ForceProfile a, in ForceProfile b)
    {
        if (a.TotalFighters <= 0) return b;
        if (b.TotalFighters <= 0) return a;
        var totalFighters = a.TotalFighters + b.TotalFighters;
        var mounted = (a.MountedRatio * a.TotalFighters + b.MountedRatio * b.TotalFighters) / totalFighters;
        var speed = a.MinSpeed <= 0 ? b.MinSpeed : b.MinSpeed <= 0 ? a.MinSpeed : Math.Min(a.MinSpeed, b.MinSpeed);
        var smithy = (a.SmithyModifier * a.TotalFighters + b.SmithyModifier * b.TotalFighters) / totalFighters;
        return new ForceProfile(
            a.TotalAttack + b.TotalAttack,
            a.AntiInfantryDef + b.AntiInfantryDef,
            a.AntiCavalryDef + b.AntiCavalryDef,
            mounted,
            a.SiegePower + b.SiegePower,
            speed,
            totalFighters,
            a.TotalWheatUpkeepPerMin + b.TotalWheatUpkeepPerMin,
            a.TotalHitPoints + b.TotalHitPoints,
            a.AttackerEffectiveDefVsInfantry + b.AttackerEffectiveDefVsInfantry,
            a.AttackerEffectiveDefVsCavalry + b.AttackerEffectiveDefVsCavalry,
            smithy,
            a.RamCount + b.RamCount,
            a.CatapultCount + b.CatapultCount,
            a.GovernorCount + b.GovernorCount,
            a.ScoutCount + b.ScoutCount,
            a.WagonCount + b.WagonCount,
            a.OffensiveCombatPower + b.OffensiveCombatPower);
    }

    public static ForceProfile Scale(in ForceProfile p, double ratio)
    {
        var r = Math.Clamp(ratio, 0.0, 1.0);
        if (r <= 0.0 || p.TotalFighters <= 0) return Empty;
        if (r >= 0.999) return p;
        return new ForceProfile(
            p.TotalAttack * r,
            p.AntiInfantryDef * r,
            p.AntiCavalryDef * r,
            p.MountedRatio,
            p.SiegePower * r,
            p.MinSpeed,
            Math.Max(1, (int)Math.Round(p.TotalFighters * r)),
            p.TotalWheatUpkeepPerMin * r,
            p.TotalHitPoints * r,
            p.AttackerEffectiveDefVsInfantry * r,
            p.AttackerEffectiveDefVsCavalry * r,
            p.SmithyModifier,
            (int)Math.Round(p.RamCount * r),
            (int)Math.Round(p.CatapultCount * r),
            (int)Math.Round(p.GovernorCount * r),
            (int)Math.Round(p.ScoutCount * r),
            (int)Math.Round(p.WagonCount * r),
            p.OffensiveCombatPower * r);
    }
}

internal readonly record struct BattleEstimate(
    double WinConfidence,
    double ExpectedAttackerLossRatio,
    double ExpectedDefenderLossRatio,
    bool RecommendedToEngage);

internal readonly record struct BattleDurationEstimate(
    double RemainingSeconds,
    double AllySurvivalFractionAtEta,
    double EnemySurvivalFractionAtEta,
    bool ArrivesInTime,
    bool AllyWinsWithoutHelp);

/// <summary>
/// Fast, allocation-free combat simulator calibrated to MultiArmyCombat.cs and Combat.cs rules:
/// mounted vs. foot defense split, attacker offensive defense cap Math.Min(Attack, rawDef),
/// Smithy ForceModifier, and Wall/Gate siege modifiers.
/// </summary>
internal static class CombatEstimator
{
    /// <summary>
    /// Returns true for units whose Attack is less than half of their peak defense (e.g., Phalanx, Spearmen, Greek Infantry).
    /// Because combat caps an attacker's effective defense at Attack, sending defensive specialists on offense wastes their defense.
    /// </summary>
    internal static bool IsDefensiveSpecialist(UnitDefinition def)
    {
        if (def.Role is UnitRole.Wagon or UnitRole.Governor or UnitRole.Scout or UnitRole.Ram or UnitRole.Catapult)
            return false;
        var maxDef = Math.Max(def.Stats.DefenseInfantry, def.Stats.DefenseCavalry);
        return maxDef > 0 && def.Stats.Attack < maxDef * 0.50;
    }

    private readonly record struct TribeSyntheticUnits(UnitDefinition? Infantry, UnitDefinition? Spearman, UnitDefinition? Cavalry);

    private static readonly TribeSyntheticUnits[] TribeSynthLookup = BuildTribeSynthLookup();

    private static TribeSyntheticUnits[] BuildTribeSynthLookup()
    {
        var values = Enum.GetValues<TribeType>();
        var maxIdx = 0;
        for (var i = 0; i < values.Length; i++)
            if ((int)values[i] > maxIdx) maxIdx = (int)values[i];

        var table = new TribeSyntheticUnits[maxIdx + 1];
        for (var i = 0; i < values.Length; i++)
        {
            var tribe = values[i];
            var prefix = tribe.ToString().ToLowerInvariant();
            GameCatalog.Units.TryGetValue($"{prefix}-infantry", out var inf);
            GameCatalog.Units.TryGetValue($"{prefix}-spearman", out var spear);
            var cavKey = tribe == TribeType.Persians ? "persians-cavalry" : $"{prefix}-lightcavalry";
            GameCatalog.Units.TryGetValue(cavKey, out var cav);
            table[(int)tribe] = new TribeSyntheticUnits(inf, spear, cav);
        }
        return table;
    }

    /// <summary>
    /// Zero-allocation synthetic force profile for unscouted Fair Fog-of-War estimates
    /// (avoids per-call Dictionary and string allocations in the hot AI path).
    /// </summary>
    public static ForceProfile SynthesizeTribeProfile(TribeType tribe, int totalFighters, double mountedShare, int smithyLevel = 1)
    {
        if (totalFighters <= 0) return ForceProfile.Empty;
        var idx = (int)tribe;
        if ((uint)idx >= (uint)TribeSynthLookup.Length) return ForceProfile.Empty;

        var units = TribeSynthLookup[idx];
        var mountedCount = (int)Math.Round(totalFighters * Math.Clamp(mountedShare, 0.0, 0.8));
        var footCount = Math.Max(0, totalFighters - mountedCount);
        var spearCount = footCount / 2;
        var infCount = footCount - spearCount;

        var smithy = SmithyModifier(smithyLevel);
        var totalAttack = 0.0;
        var antiInfDef = 0.0;
        var antiCavDef = 0.0;
        var attEffDefInf = 0.0;
        var attEffDefCav = 0.0;
        var totalHp = 0.0;
        var mountedFighters = 0;
        var fighters = 0;
        var totalUpkeep = 0.0;
        var minSpeed = double.PositiveInfinity;
        var rams = 0;
        var catapults = 0;
        var governors = 0;
        var scouts = 0;
        var wagons = 0;
        var offensivePower = 0.0;

        if (infCount > 0 && units.Infantry is not null)
            AccumulateUnit(units.Infantry, infCount, smithy,
                ref totalAttack, ref antiInfDef, ref antiCavDef,
                ref attEffDefInf, ref attEffDefCav, ref totalHp,
                ref mountedFighters, ref fighters, ref totalUpkeep,
                ref minSpeed, ref rams, ref catapults, ref governors, ref scouts, ref wagons, ref offensivePower);
        if (spearCount > 0 && units.Spearman is not null)
            AccumulateUnit(units.Spearman, spearCount, smithy,
                ref totalAttack, ref antiInfDef, ref antiCavDef,
                ref attEffDefInf, ref attEffDefCav, ref totalHp,
                ref mountedFighters, ref fighters, ref totalUpkeep,
                ref minSpeed, ref rams, ref catapults, ref governors, ref scouts, ref wagons, ref offensivePower);
        if (mountedCount > 0 && units.Cavalry is not null)
            AccumulateUnit(units.Cavalry, mountedCount, smithy,
                ref totalAttack, ref antiInfDef, ref antiCavDef,
                ref attEffDefInf, ref attEffDefCav, ref totalHp,
                ref mountedFighters, ref fighters, ref totalUpkeep,
                ref minSpeed, ref rams, ref catapults, ref governors, ref scouts, ref wagons, ref offensivePower);

        return FinalizeProfile(
            totalAttack, antiInfDef, antiCavDef, attEffDefInf, attEffDefCav, totalHp,
            mountedFighters, fighters, totalUpkeep, minSpeed, smithy,
            rams, catapults, governors, scouts, wagons, offensivePower);
    }

    public static double SmithyModifier(int smithyLevel) =>
        1.0 + 0.05 * Math.Max(0, smithyLevel - 1);

    public static double WallProtectionMultiplier(int wallLevel, TribeType tribe, double wallHealthPercent = 100.0)
    {
        if (wallLevel <= 0 || wallHealthPercent <= 0) return 1.0;
        var wallBonus = GameCatalog.Tribes[tribe].Bonuses.WallMultiplier;
        return 1.0 + wallLevel * 0.04 * wallBonus * Math.Clamp(wallHealthPercent, 0.0, 100.0) / 100.0;
    }

    public static ForceProfile FromArmy(Army army, int smithyLevel = 1) =>
        FromTroopStacks(army.Troops, smithyLevel);

    public static ForceProfile FromVillageGarrison(VillageEconomy village) =>
        FromUnitCounts(village.RawGarrison, village.BuildingLevel(BuildingType.Smithy));

    public static ForceProfile FromTroopStacks(IReadOnlyList<TroopStack> stacks, int smithyLevel = 1)
    {
        if (stacks.Count == 0) return ForceProfile.Empty;

        var smithy = SmithyModifier(smithyLevel);
        var totalAttack = 0.0;
        var antiInfDef = 0.0;
        var antiCavDef = 0.0;
        var attEffDefInf = 0.0;
        var attEffDefCav = 0.0;
        var totalHp = 0.0;
        var mountedFighters = 0;
        var totalFighters = 0;
        var totalUpkeep = 0.0;
        var minSpeed = double.PositiveInfinity;
        var rams = 0;
        var catapults = 0;
        var governors = 0;
        var scouts = 0;
        var wagons = 0;
        var offensivePower = 0.0;

        for (var i = 0; i < stacks.Count; i++)
        {
            var stack = stacks[i];
            var count = stack.Count;
            if (count <= 0) continue;
            AccumulateUnit(stack.Unit.Definition, count, smithy,
                ref totalAttack, ref antiInfDef, ref antiCavDef,
                ref attEffDefInf, ref attEffDefCav, ref totalHp,
                ref mountedFighters, ref totalFighters, ref totalUpkeep,
                ref minSpeed, ref rams, ref catapults, ref governors, ref scouts, ref wagons, ref offensivePower);
        }

        return FinalizeProfile(
            totalAttack, antiInfDef, antiCavDef, attEffDefInf, attEffDefCav, totalHp,
            mountedFighters, totalFighters, totalUpkeep, minSpeed, smithy,
            rams, catapults, governors, scouts, wagons, offensivePower);
    }

    public static ForceProfile FromUnitCounts(IReadOnlyDictionary<string, int> counts, int smithyLevel = 1)
    {
        if (counts.Count == 0) return ForceProfile.Empty;

        var smithy = SmithyModifier(smithyLevel);
        var totalAttack = 0.0;
        var antiInfDef = 0.0;
        var antiCavDef = 0.0;
        var attEffDefInf = 0.0;
        var attEffDefCav = 0.0;
        var totalHp = 0.0;
        var mountedFighters = 0;
        var totalFighters = 0;
        var totalUpkeep = 0.0;
        var minSpeed = double.PositiveInfinity;
        var rams = 0;
        var catapults = 0;
        var governors = 0;
        var scouts = 0;
        var wagons = 0;
        var offensivePower = 0.0;

        foreach (var kv in counts)
        {
            if (kv.Value <= 0 || !GameCatalog.Units.TryGetValue(kv.Key, out var def)) continue;
            AccumulateUnit(def, kv.Value, smithy,
                ref totalAttack, ref antiInfDef, ref antiCavDef,
                ref attEffDefInf, ref attEffDefCav, ref totalHp,
                ref mountedFighters, ref totalFighters, ref totalUpkeep,
                ref minSpeed, ref rams, ref catapults, ref governors, ref scouts, ref wagons, ref offensivePower);
        }

        return FinalizeProfile(
            totalAttack, antiInfDef, antiCavDef, attEffDefInf, attEffDefCav, totalHp,
            mountedFighters, totalFighters, totalUpkeep, minSpeed, smithy,
            rams, catapults, governors, scouts, wagons, offensivePower);
    }

    public static ForceProfile Combine(in ForceProfile a, in ForceProfile b)
    {
        if (a.TotalFighters == 0 && a.WagonCount == 0 && a.GovernorCount == 0) return b;
        if (b.TotalFighters == 0 && b.WagonCount == 0 && b.GovernorCount == 0) return a;

        var fighters = a.TotalFighters + b.TotalFighters;
        var mounted = fighters > 0
            ? (a.MountedRatio * a.TotalFighters + b.MountedRatio * b.TotalFighters) / fighters
            : 0.0;
        var speed = a.MinSpeed > 0 && b.MinSpeed > 0
            ? Math.Min(a.MinSpeed, b.MinSpeed)
            : Math.Max(a.MinSpeed, b.MinSpeed);
        var avgSmithy = fighters > 0
            ? (a.SmithyModifier * a.TotalFighters + b.SmithyModifier * b.TotalFighters) / fighters
            : 1.0;

        return new ForceProfile(
            a.TotalAttack + b.TotalAttack,
            a.AntiInfantryDef + b.AntiInfantryDef,
            a.AntiCavalryDef + b.AntiCavalryDef,
            Math.Clamp(mounted, 0.0, 1.0),
            a.SiegePower + b.SiegePower,
            speed,
            fighters,
            a.TotalWheatUpkeepPerMin + b.TotalWheatUpkeepPerMin,
            a.TotalHitPoints + b.TotalHitPoints,
            a.AttackerEffectiveDefVsInfantry + b.AttackerEffectiveDefVsInfantry,
            a.AttackerEffectiveDefVsCavalry + b.AttackerEffectiveDefVsCavalry,
            avgSmithy,
            a.RamCount + b.RamCount,
            a.CatapultCount + b.CatapultCount,
            a.GovernorCount + b.GovernorCount,
            a.ScoutCount + b.ScoutCount,
            a.WagonCount + b.WagonCount,
            a.OffensiveCombatPower + b.OffensiveCombatPower);
    }

    /// <summary>
    /// Simulates expected combat outcome between attacker and defender using MultiArmyCombat.cs mechanics.
    /// For sieges, pass wallMultiplier from WallProtectionMultiplier(wallLevel, tribe, wallHpPercent).
    /// </summary>
    public static BattleEstimate EstimateBattle(
        ForceProfile attacker,
        ForceProfile defender,
        double wallMultiplier = 1.0,
        bool isSiege = false)
    {
        if (attacker.TotalFighters <= 0 || attacker.TotalHitPoints <= 0)
            return new BattleEstimate(0.0, 1.0, 0.0, false);

        if (defender.TotalFighters <= 0 || defender.TotalHitPoints <= 0)
            return new BattleEstimate(1.0, 0.0, 0.0, true);

        var wallProtection = isSiege ? Math.Max(1.0, wallMultiplier) : 1.0;
        var gateFactor = isSiege ? (attacker.RamCount > 0 ? 0.98 : 0.85) : 1.0;
        var defenderTakenMult = isSiege ? gateFactor / wallProtection : 1.0;
        var attackerTakenMult = isSiege ? 1.0 + (wallProtection - 1.0) * 0.35 : 1.0;

        var defSmithy = Math.Max(1.0, defender.SmithyModifier);
        var attMounted = Math.Clamp(attacker.MountedRatio, 0.0, 1.0);
        var defMounted = Math.Clamp(defender.MountedRatio, 0.0, 1.0);

        // 1. Damage dealt by Attacker to Defender:
        // Defender mitigates using DefenseCavalry vs mounted share and DefenseInfantry vs foot share.
        var avgDefRawArmor =
            ((1.0 - attMounted) * (defender.AntiInfantryDef / defSmithy)
             + attMounted * (defender.AntiCavalryDef / defSmithy))
            / Math.Max(1, defender.TotalFighters);
        var defMitigation = 50.0 / (50.0 + Math.Max(0.0, avgDefRawArmor));
        var attackerDps = Math.Max(1e-6, attacker.TotalAttack * defMitigation * defenderTakenMult);

        // 2. Counter-damage dealt by Defender to Attacker:
        // MultiArmyCombat.cs:146 -> defender hits back with DefenseCavalry vs mounted attackers, DefenseInfantry vs foot.
        // MultiArmyCombat.cs:150 -> attacker armor is capped at Math.Min(Attack, rawTargetDef).
        var defenderOffense = (1.0 - attMounted) * defender.AntiInfantryDef
            + attMounted * defender.AntiCavalryDef;
        var avgAttCappedArmor =
            ((1.0 - defMounted) * attacker.AttackerEffectiveDefVsInfantry
             + defMounted * attacker.AttackerEffectiveDefVsCavalry)
            / Math.Max(1, attacker.TotalFighters);
        var attMitigation = 50.0 / (50.0 + Math.Max(0.0, avgAttCappedArmor));
        var defenderDps = Math.Max(1e-6, defenderOffense * attMitigation * attackerTakenMult);

        // 3. Time-to-kill ratio (Lanchester square approximation for simultaneous rounds)
        var roundsToKillDefender = defender.TotalHitPoints / attackerDps;
        var roundsToKillAttacker = attacker.TotalHitPoints / defenderDps;
        var powerRatio = roundsToKillAttacker / Math.Max(1e-6, roundsToKillDefender);

        var winConfidence = UtilityCurves.Sigmoid(Math.Log(Math.Max(1e-6, powerRatio)), midpoint: 0.0, steepness: 2.2);

        double expectedAttLoss;
        double expectedDefLoss;
        if (powerRatio >= 1.0)
        {
            var invSq = 1.0 / (powerRatio * powerRatio);
            expectedAttLoss = Math.Clamp(1.0 - Math.Sqrt(Math.Max(0.0, 1.0 - invSq)), 0.02, 0.98);
            expectedDefLoss = 1.0;
        }
        else
        {
            expectedAttLoss = 1.0;
            var ratioSq = powerRatio * powerRatio;
            expectedDefLoss = Math.Clamp(1.0 - Math.Sqrt(Math.Max(0.0, 1.0 - ratioSq)), 0.02, 0.98);
        }

        var recommended = winConfidence >= 0.60 && expectedAttLoss <= 0.65;
        return new BattleEstimate(winConfidence, expectedAttLoss, expectedDefLoss, recommended);
    }

    /// <summary>
    /// Simulates remaining 5-second combat rounds (matching MultiArmyCombat.RoundPaceFactor)
    /// to predict how many seconds an active battle will last and whether a reinforcement
    /// with travel time <paramref name="reinforcementEtaSeconds"/> will arrive before it finishes.
    /// Zero heap allocations.
    /// </summary>
    public static BattleDurationEstimate EstimateBattleTimeline(
        in ForceProfile allySide,
        in ForceProfile enemySide,
        bool allyIsAttacker,
        int currentRound,
        double secondsUntilNextRound,
        double reinforcementEtaSeconds)
    {
        if (allySide.TotalFighters <= 0 || allySide.TotalHitPoints <= 0)
            return new BattleDurationEstimate(0.0, 0.0, 1.0, false, false);
        if (enemySide.TotalFighters <= 0 || enemySide.TotalHitPoints <= 0)
            return new BattleDurationEstimate(0.0, 1.0, 0.0, false, true);

        var attacker = allyIsAttacker ? allySide : enemySide;
        var defender = allyIsAttacker ? enemySide : allySide;

        var attMounted = Math.Clamp(attacker.MountedRatio, 0.0, 1.0);
        var defMounted = Math.Clamp(defender.MountedRatio, 0.0, 1.0);

        var defSmithy = Math.Max(1.0, defender.SmithyModifier);
        var avgDefRawArmor =
            ((1.0 - attMounted) * (defender.AntiInfantryDef / defSmithy)
             + attMounted * (defender.AntiCavalryDef / defSmithy))
            / Math.Max(1, defender.TotalFighters);
        var defMitigation = 50.0 / (50.0 + Math.Max(0.0, avgDefRawArmor));
        var baseAttackerDps = Math.Max(1e-6, attacker.TotalAttack * defMitigation);

        var defenderOffense = (1.0 - attMounted) * defender.AntiInfantryDef + attMounted * defender.AntiCavalryDef;
        var avgAttCappedArmor =
            ((1.0 - defMounted) * attacker.AttackerEffectiveDefVsInfantry + defMounted * attacker.AttackerEffectiveDefVsCavalry)
            / Math.Max(1, attacker.TotalFighters);
        var attMitigation = 50.0 / (50.0 + Math.Max(0.0, avgAttCappedArmor));
        var baseDefenderDps = Math.Max(1e-6, defenderOffense * attMitigation);

        var initAttHp = Math.Max(1.0, attacker.TotalHitPoints);
        var initDefHp = Math.Max(1.0, defender.TotalHitPoints);
        var attHp = initAttHp;
        var defHp = initDefHp;

        var round = Math.Max(0, currentRound);
        var t = Math.Max(0.0, secondsUntilNextRound);
        var eta = Math.Max(0.0, reinforcementEtaSeconds);

        var recordedAtEta = false;
        var attFracAtEta = 1.0;
        var defFracAtEta = 1.0;

        if (eta <= t)
        {
            recordedAtEta = true;
            attFracAtEta = 1.0;
            defFracAtEta = 1.0;
        }

        // Simulate up to 60 rounds (300 seconds) matching MultiArmyCombat.AdvanceBattle (5s per round)
        for (var step = 0; step < 60; step++)
        {
            round++;
            var attFrac = Math.Clamp(attHp / initAttHp, 0.0, 1.0);
            var defFrac = Math.Clamp(defHp / initDefHp, 0.0, 1.0);
            var approxFighters = (int)Math.Round(attacker.TotalFighters * attFrac + defender.TotalFighters * defFrac);

            var sizeBoost = 1.0 + Math.Min(0.30, Math.Max(0, approxFighters - 300) / 2400.0);
            var roundBoost = round <= 10 ? 1.0 : 1.0 + Math.Min(2.0, (round - 10) * 0.12);
            var pace = 0.22 * sizeBoost * roundBoost;

            var dmgToDef = baseAttackerDps * attFrac * pace;
            var dmgToAtt = baseDefenderDps * defFrac * pace;

            defHp = Math.Max(0.0, defHp - dmgToDef);
            attHp = Math.Max(0.0, attHp - dmgToAtt);

            var postAttFrac = Math.Clamp(attHp / initAttHp, 0.0, 1.0);
            var postDefFrac = Math.Clamp(defHp / initDefHp, 0.0, 1.0);

            if (attHp <= 0.0 || defHp <= 0.0)
            {
                if (!recordedAtEta)
                {
                    attFracAtEta = postAttFrac;
                    defFracAtEta = postDefFrac;
                    recordedAtEta = true;
                }
                var allySurv = allyIsAttacker ? attFracAtEta : defFracAtEta;
                var enemySurv = allyIsAttacker ? defFracAtEta : attFracAtEta;
                var allyWins = allyIsAttacker ? (attHp > 0.0 && defHp <= 0.0) : (defHp > 0.0 && attHp <= 0.0);
                // Require at least 1.5s margin before the finishing round so the army actually enters combat
                var arrivesInTime = eta <= t - 1.5;
                return new BattleDurationEstimate(t, allySurv, enemySurv, arrivesInTime, allyWins);
            }

            if (!recordedAtEta && t + 5.0 >= eta)
            {
                attFracAtEta = postAttFrac;
                defFracAtEta = postDefFrac;
                recordedAtEta = true;
            }

            t += 5.0;
        }

        // Prolonged battle (> 300s): reinforcement easily arrives in time
        var finalAttFrac = Math.Clamp(attHp / initAttHp, 0.0, 1.0);
        var finalDefFrac = Math.Clamp(defHp / initDefHp, 0.0, 1.0);
        if (!recordedAtEta)
        {
            attFracAtEta = finalAttFrac;
            defFracAtEta = finalDefFrac;
        }
        return new BattleDurationEstimate(
            t,
            allyIsAttacker ? attFracAtEta : defFracAtEta,
            allyIsAttacker ? defFracAtEta : attFracAtEta,
            eta <= t - 1.5,
            allyIsAttacker ? finalAttFrac >= finalDefFrac : finalDefFrac >= finalAttFrac);
    }

    private static void AccumulateUnit(
        UnitDefinition def,
        int count,
        double smithy,
        ref double totalAttack,
        ref double antiInfDef,
        ref double antiCavDef,
        ref double attEffDefInf,
        ref double attEffDefCav,
        ref double totalHp,
        ref int mountedFighters,
        ref int totalFighters,
        ref double totalUpkeep,
        ref double minSpeed,
        ref int rams,
        ref int catapults,
        ref int governors,
        ref int scouts,
        ref int wagons,
        ref double offensivePower)
    {
        var stats = def.Stats;
        totalUpkeep += count * stats.WheatUpkeep;
        if (stats.Speed < minSpeed) minSpeed = stats.Speed;

        switch (def.Role)
        {
            case UnitRole.Wagon:
                wagons += count;
                return;
            case UnitRole.Governor:
                governors += count;
                return;
            case UnitRole.Ram:
                rams += count;
                break;
            case UnitRole.Catapult:
                catapults += count;
                break;
            case UnitRole.Scout:
                scouts += count;
                break;
        }

        // Frontline combat contribution (matches MultiArmyCombat frontline + rear siege contribution).
        var isSiegeEngine = def.Role is UnitRole.Ram or UnitRole.Catapult;
        var combatWeight = isSiegeEngine ? 0.35 : 1.0;

        totalFighters += count;
        if (UnitBalance.Mounted(def.Role) || (def.Role == UnitRole.Scout && def.TrainingBuilding == BuildingType.Stable))
            mountedFighters += count;

        var unitAtk = count * stats.Attack * smithy * combatWeight;
        var unitDefInf = count * stats.DefenseInfantry * smithy * combatWeight;
        var unitDefCav = count * stats.DefenseCavalry * smithy * combatWeight;
        totalAttack += unitAtk;
        antiInfDef += unitDefInf;
        antiCavDef += unitDefCav;
        attEffDefInf += count * Math.Min(stats.Attack, stats.DefenseInfantry);
        attEffDefCav += count * Math.Min(stats.Attack, stats.DefenseCavalry);
        totalHp += count * stats.HitPoints;
        if (!isSiegeEngine && def.Role != UnitRole.Scout && !IsDefensiveSpecialist(def))
            offensivePower += unitAtk * 0.55 + (unitDefInf + unitDefCav) * 0.225;
    }

    private static ForceProfile FinalizeProfile(
        double totalAttack,
        double antiInfDef,
        double antiCavDef,
        double attEffDefInf,
        double attEffDefCav,
        double totalHp,
        int mountedFighters,
        int totalFighters,
        double totalUpkeep,
        double minSpeed,
        double smithy,
        int rams,
        int catapults,
        int governors,
        int scouts,
        int wagons,
        double offensivePower)
    {
        var mountedRatio = totalFighters > 0 ? mountedFighters / (double)totalFighters : 0.0;
        var siegePower = rams * 12.0 + catapults * 15.0;
        var resolvedSpeed = double.IsFinite(minSpeed) ? minSpeed : 0.0;

        return new ForceProfile(
            totalAttack,
            antiInfDef,
            antiCavDef,
            mountedRatio,
            siegePower,
            resolvedSpeed,
            totalFighters,
            totalUpkeep,
            totalHp,
            attEffDefInf,
            attEffDefCav,
            smithy,
            rams,
            catapults,
            governors,
            scouts,
            wagons,
            offensivePower);
    }
}
