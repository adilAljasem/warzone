using Warzone;
using Warzone.AI.Spatial;

namespace Warzone.AI.Domains;

internal enum FormationPurpose
{
    FastRaid,
    Intercept,
    FieldAssault,
    Siege,
    Conquest,
    Raze,
    CastleAssault,
    OasisCapture,
    Defense,
    Scout
}

internal sealed record PlannedFormation(
    Dictionary<string, int> Units,
    ForceProfile Profile,
    long RequiredWheat,
    double EstimatedTripSeconds);

/// <summary>
/// Builds speed-homogeneous, supply-aware army formations directly from VillageEconomy.RawGarrison.
/// Keeps cavalry wings fast (never mixed with slow infantry or catapults), attaches required siege
/// specialists for Conquest/Raze, and computes exact round-trip provisions + wagons.
/// </summary>
internal static class FormationPlanner
{
    private static readonly UnitRole[] FastCavalryOrder =
    [
        UnitRole.HeavyCavalry,
        UnitRole.Cavalry,
        UnitRole.LightCavalry
    ];

    private static readonly UnitRole[] AssaultCombatOrder =
    [
        UnitRole.HeavyCavalry,
        UnitRole.Cavalry,
        UnitRole.Swordsman,
        UnitRole.LightCavalry,
        UnitRole.Infantry,
        UnitRole.Spearman
    ];

    private static readonly UnitRole[] DefenseCombatOrder =
    [
        UnitRole.Spearman,
        UnitRole.HeavyCavalry,
        UnitRole.Swordsman,
        UnitRole.Cavalry,
        UnitRole.Infantry,
        UnitRole.LightCavalry
    ];

    [ThreadStatic]
    private static Dictionary<string, int>? candidateScratch;

    public static PlannedFormation? PlanFormation(
        VillageEconomy home,
        Position destination,
        FormationPurpose purpose,
        int desiredMaxFighters,
        int minFighters,
        int reserveAtHome,
        BotDifficulty difficulty = BotDifficulty.Normal,
        BotTactics? tactics = null,
        bool allowDefensiveFallback = false)
    {
        if (home.Ruined) return null;

        if (purpose == FormationPurpose.Scout)
            return PlanScoutFormation(home, destination, Math.Clamp(desiredMaxFighters, 1, 4));

        var roleOrder = purpose switch
        {
            FormationPurpose.FastRaid or FormationPurpose.Intercept => FastCavalryOrder,
            FormationPurpose.Defense => DefenseCombatOrder,
            _ => AssaultCombatOrder
        };

        var isOffensiveAssault = purpose is FormationPurpose.FieldAssault or FormationPurpose.Siege
            or FormationPurpose.Conquest or FormationPurpose.Raze or FormationPurpose.CastleAssault;
        var excludeDefensive = isOffensiveAssault;
        var effectiveReserve = reserveAtHome;

        var available = CountAvailableForRoles(home, roleOrder, excludeDefensive);
        if (excludeDefensive)
        {
            // Defensive specialists left behind at home already fulfill village defense reserve.
            var defensiveAtHome = CountAvailableForRoles(home, AssaultCombatOrder, excludeDefensive: false) - available;
            effectiveReserve = Math.Max(0, reserveAtHome - defensiveAtHome);
            if (available - effectiveReserve < minFighters && allowDefensiveFallback)
            {
                excludeDefensive = false;
                available = CountAvailableForRoles(home, roleOrder, excludeDefensive: false);
                effectiveReserve = reserveAtHome;
            }
        }
        else if (tactics != null && roleOrder == FastCavalryOrder && effectiveReserve > 0)
        {
            // Infantry left behind already counts toward the village reserve on mounted raids.
            int infantry = CountAvailableForRoles(home, AssaultCombatOrder, excludeDefensive: false) - available;
            effectiveReserve = Math.Max(0, effectiveReserve - infantry);
        }
        var budget = Math.Min(Math.Min(desiredMaxFighters, 9500), Math.Max(0, available - effectiveReserve));
        if (budget < minFighters) return null;

        var needCatapult = purpose == FormationPurpose.Raze;
        var needGovernor = purpose == FormationPurpose.Conquest;
        var includeSiege = purpose is FormationPurpose.Siege or FormationPurpose.Raze;

        if (needCatapult && GetRoleAvailable(home, UnitRole.Catapult) <= 0) return null;
        if (needGovernor && GetRoleAvailable(home, UnitRole.Governor) <= 0) return null;

        var smithyLevel = home.BuildingLevel(BuildingType.Smithy);
        var scratch = candidateScratch ??= new Dictionary<string, int>(8);
        var currentBudget = budget;
        while (currentBudget >= minFighters)
        {
            scratch.Clear();
            var built = BuildCandidate(home, roleOrder, currentBudget, includeSiege, needGovernor, difficulty, tactics, excludeDefensive, scratch);
            if (built && FinalizeWithSupply(home, destination, scratch, purpose, smithyLevel, copyOnSuccess: true) is { } finalized)
                return finalized;

            if (currentBudget <= minFighters) break;
            currentBudget = Math.Min(currentBudget - 1, Math.Max(minFighters, (int)(currentBudget * 0.72)));
        }

        return null;
    }

    /// <summary>
    /// Computes a detach subset from an existing guarding army that leaves behind a small garrison
    /// (carrying capacity > 0 for both sides) while freeing the bulk of the force.
    /// </summary>
    public static Dictionary<string, int>? PlanDetachLeavingGuard(Army army, int desiredGuardFighters)
    {
        var totalFighters = 0;
        for (var i = 0; i < army.Troops.Count; i++)
        {
            var role = army.Troops[i].Unit.Definition.Role;
            if (role is not (UnitRole.Wagon or UnitRole.Governor))
                totalFighters += army.Troops[i].Count;
        }
        if (totalFighters < desiredGuardFighters + 8) return null;

        var keepRemaining = desiredGuardFighters;
        var leaveMap = new Dictionary<string, int>();
        var advanceMap = new Dictionary<string, int>();

        // Prefer leaving defensive infantry/spearmen to guard, freeing faster/stronger assault units
        for (var pass = 0; pass < 2; pass++)
        {
            for (var i = 0; i < army.Troops.Count; i++)
            {
                var stack = army.Troops[i];
                var role = stack.Unit.Definition.Role;
                if (role is UnitRole.Wagon or UnitRole.Governor) continue;

                var isDefensiveRole = CombatEstimator.IsDefensiveSpecialist(stack.Unit.Definition)
                    || role is UnitRole.Spearman or UnitRole.Infantry;
                if ((pass == 0 && !isDefensiveRole) || (pass == 1 && isDefensiveRole)) continue;

                var alreadyKept = leaveMap.GetValueOrDefault(stack.Unit.UnitId);
                var remainingInStack = stack.Count - alreadyKept;
                if (remainingInStack <= 0) continue;

                var toKeep = Math.Min(remainingInStack, keepRemaining);
                if (toKeep > 0)
                {
                    leaveMap[stack.Unit.UnitId] = alreadyKept + toKeep;
                    keepRemaining -= toKeep;
                }
            }
        }

        // Populate advance subset with everything not kept for the guard; also keep 1 wagon if >=2 wagons exist
        var advanceCarry = 0.0;
        var guardCarry = 0.0;
        for (var i = 0; i < army.Troops.Count; i++)
        {
            var stack = army.Troops[i];
            var unitId = stack.Unit.UnitId;
            var kept = leaveMap.GetValueOrDefault(unitId);
            if (stack.Unit is SupplyWagon && stack.Count >= 2)
                kept = 1;

            var adv = stack.Count - kept;
            if (adv > 0)
            {
                advanceMap[unitId] = adv;
                advanceCarry += adv * (double)stack.Unit.CarryCapacity;
            }
            if (kept > 0)
                guardCarry += kept * (double)stack.Unit.CarryCapacity;
        }

        if (advanceMap.Count == 0 || advanceCarry <= 0 || guardCarry <= 0) return null;
        return advanceMap;
    }

    /// <summary>
    /// Computes a security detachment to Reinforce/Guard a newly conquered village while keeping
    /// the main conquering army free to continue offensive operations (both sides keep carry > 0).
    /// </summary>
    public static Dictionary<string, int>? PlanDetachForVillageGuard(Army army, int desiredGuardFighters)
    {
        var totalFighters = 0;
        for (var i = 0; i < army.Troops.Count; i++)
        {
            var role = army.Troops[i].Unit.Definition.Role;
            if (role is not (UnitRole.Wagon or UnitRole.Governor))
                totalFighters += army.Troops[i].Count;
        }
        if (totalFighters < desiredGuardFighters + 18) return null;

        var guardRemaining = desiredGuardFighters;
        var guardMap = new Dictionary<string, int>();

        // Prefer assigning defensive foot/infantry to hold the new village while keeping faster/heavy assault units moving
        for (var pass = 0; pass < 2 && guardRemaining > 0; pass++)
        {
            for (var i = 0; i < army.Troops.Count && guardRemaining > 0; i++)
            {
                var stack = army.Troops[i];
                var role = stack.Unit.Definition.Role;
                if (role is UnitRole.Wagon or UnitRole.Governor or UnitRole.Catapult or UnitRole.Ram or UnitRole.Scout) continue;

                var isDefensiveRole = CombatEstimator.IsDefensiveSpecialist(stack.Unit.Definition)
                    || role is UnitRole.Spearman or UnitRole.Infantry;
                if ((pass == 0 && !isDefensiveRole) || (pass == 1 && isDefensiveRole)) continue;

                var already = guardMap.GetValueOrDefault(stack.Unit.UnitId);
                var avail = stack.Count - already;
                if (avail <= 0) continue;

                var take = Math.Min(avail, guardRemaining);
                guardMap[stack.Unit.UnitId] = already + take;
                guardRemaining -= take;
            }
        }

        if (guardMap.Count == 0) return null;

        var guardCarry = 0.0;
        var remCarry = 0.0;
        for (var i = 0; i < army.Troops.Count; i++)
        {
            var stack = army.Troops[i];
            var taken = guardMap.GetValueOrDefault(stack.Unit.UnitId);
            var rem = stack.Count - taken;
            guardCarry += taken * (double)stack.Unit.CarryCapacity;
            remCarry += rem * (double)stack.Unit.CarryCapacity;
        }

        if (guardCarry <= 0 || remCarry <= 0) return null;
        return guardMap;
    }

    private static PlannedFormation? PlanScoutFormation(VillageEconomy home, Position destination, int desiredCount)
    {
        var form = new Dictionary<string, int>();
        var remaining = desiredCount;
        foreach (var kv in home.RawGarrison)
        {
            if (remaining <= 0) break;
            if (kv.Value <= 0 || !GameCatalog.Units.TryGetValue(kv.Key, out var def) || def.Role != UnitRole.Scout) continue;
            var take = Math.Min(remaining, kv.Value);
            form[kv.Key] = take;
            remaining -= take;
        }
        if (form.Count == 0) return null;

        return FinalizeWithSupply(home, destination, form, FormationPurpose.Scout, home.BuildingLevel(BuildingType.Smithy));
    }

    private static bool BuildCandidate(
        VillageEconomy home,
        UnitRole[] roleOrder,
        int fighterBudget,
        bool includeSiege,
        bool includeGovernor,
        BotDifficulty difficulty,
        BotTactics? tactics,
        bool excludeDefensive,
        Dictionary<string, int> form)
    {
        var remaining = fighterBudget;

        // Aim for the learned mix first, then fill shortages in the normal role order.
        if (tactics != null && roleOrder != FastCavalryOrder)
        {
            int cavalry = (int)Math.Round(fighterBudget * tactics.CavalryShare);
            int infantry = fighterBudget - cavalry;
            foreach (var role in FastCavalryOrder)
                cavalry -= TakeRoleAcrossTribes(home, form, role, cavalry, excludeDefensive);
            if (!excludeDefensive)
            {
                int spears = (int)Math.Round(infantry * tactics.SpearShare);
                TakeRoleAcrossTribes(home, form, UnitRole.Spearman, spears, excludeDefensive: false);
                int melee = infantry - spears;
                melee -= TakeRoleAcrossTribes(home, form, UnitRole.Swordsman, melee, excludeDefensive: false);
                TakeRoleAcrossTribes(home, form, UnitRole.Infantry, melee, excludeDefensive: false);
            }
            else
            {
                int melee = infantry;
                melee -= TakeRoleAcrossTribes(home, form, UnitRole.Swordsman, melee, excludeDefensive: true);
                TakeRoleAcrossTribes(home, form, UnitRole.Infantry, melee, excludeDefensive: true);
            }
            var taken = 0;
            foreach (var count in form.Values) taken += count;
            remaining -= taken;
        }

        foreach (var role in roleOrder)
        {
            if (remaining == 0) break;
            remaining -= TakeRoleAcrossTribes(home, form, role, remaining, excludeDefensive);
        }

        if (form.Count == 0) return false;

        if (includeSiege)
        {
            var maxEngines = difficulty == BotDifficulty.Hard ? 8 : 3;
            TakeRoleAcrossTribes(home, form, UnitRole.Ram, maxEngines, excludeDefensive: false);
            TakeRoleAcrossTribes(home, form, UnitRole.Catapult, maxEngines, excludeDefensive: false);
        }

        if (includeGovernor)
        {
            // Bring up to 3 Governors (max persuasion cap in CityObjectives.cs: 5 * Math.Min(3, govs) = -15 loyalty/round = 35s conquest!)
            // and never drag slow 6.75-speed Catapults into a Conquest army that wants to capture the village intact.
            TakeRoleAcrossTribes(home, form, UnitRole.Governor, 3, excludeDefensive: false);
        }

        return true;
    }

    private static int TakeRoleAcrossTribes(VillageEconomy home, Dictionary<string, int> form, UnitRole role, int maxCount, bool excludeDefensive = false)
    {
        var remaining = maxCount;
        foreach (var kv in home.RawGarrison)
        {
            if (remaining <= 0) break;
            if (kv.Value <= 0 || !GameCatalog.Units.TryGetValue(kv.Key, out var def) || def.Role != role) continue;
            if (excludeDefensive && CombatEstimator.IsDefensiveSpecialist(def)) continue;
            var already = form.GetValueOrDefault(kv.Key);
            var take = Math.Min(remaining, kv.Value - already);
            if (take > 0)
            {
                form[kv.Key] = already + take;
                remaining -= take;
            }
        }
        return maxCount - remaining;
    }

    private static PlannedFormation? FinalizeWithSupply(
        VillageEconomy home,
        Position destination,
        Dictionary<string, int> formation,
        FormationPurpose purpose,
        int smithyLevel,
        bool copyOnSuccess = false)
    {
        var availWagons = GetRoleAvailable(home, UnitRole.Wagon);

        ComputeLogistics(home.Village.Position, destination, formation, out var tripSeconds, out var requiredWheat, out var carry);

        // Preserve full speed on Scout / FastRaid / Intercept unless carry capacity actually requires wagons.
        var isSpeedCritical = purpose is FormationPurpose.FastRaid or FormationPurpose.Intercept or FormationPurpose.Scout;
        var shouldProactivelyAddWagon = !isSpeedCritical && availWagons > 0 && (tripSeconds > 35.0 || purpose is FormationPurpose.Siege or FormationPurpose.Conquest or FormationPurpose.Raze or FormationPurpose.CastleAssault);

        if (availWagons > 0)
        {
            var totalUnits = 0;
            foreach (var v in formation.Values) totalUnits += v;
            // Reserve 2 wagons at home for automatic loot-pickup, field resupply, and oasis convoys whenever possible
            var spareWagonsForField = availWagons > 2 ? availWagons - 2 : 0;
            var maxWagons = Math.Min(availWagons, Math.Clamp((totalUnits + 49) / 50, 4, 40));
            var wagonsAdded = 0;

            bool TryAddWagons(int countToAdd)
            {
                var addedAny = false;
                var rem = countToAdd;
                foreach (var kv in home.RawGarrison)
                {
                    if (rem <= 0) break;
                    if (kv.Value <= 0 || !GameCatalog.Units.TryGetValue(kv.Key, out var def) || def.Role != UnitRole.Wagon) continue;
                    var already = formation.GetValueOrDefault(kv.Key);
                    var take = Math.Min(rem, kv.Value - already);
                    if (take > 0)
                    {
                        formation[kv.Key] = already + take;
                        rem -= take;
                        wagonsAdded += take;
                        addedAny = true;
                    }
                }
                return addedAny;
            }

            if (shouldProactivelyAddWagon && spareWagonsForField > 0)
            {
                var proactiveCount = Math.Clamp((totalUnits + 24) / 25, 1, Math.Min(3, Math.Min(spareWagonsForField, maxWagons)));
                if (TryAddWagons(proactiveCount))
                    ComputeLogistics(home.Village.Position, destination, formation, out tripSeconds, out requiredWheat, out carry);
            }

            while (requiredWheat > carry && wagonsAdded < maxWagons)
            {
                if (purpose == FormationPurpose.Scout) break;
                if (!TryAddWagons(1)) break;
                ComputeLogistics(home.Village.Position, destination, formation, out tripSeconds, out requiredWheat, out carry);
            }
        }

        if (requiredWheat > carry || home.Resources.Wheat < requiredWheat)
            return null;

        var profile = CombatEstimator.FromUnitCounts(formation, smithyLevel);
        var resultUnits = copyOnSuccess ? new Dictionary<string, int>(formation) : formation;
        return new PlannedFormation(resultUnits, profile, requiredWheat, tripSeconds);
    }

    private static void ComputeLogistics(
        Position origin,
        Position destination,
        Dictionary<string, int> formation,
        out double tripSeconds,
        out long requiredWheat,
        out double carry)
    {
        var upkeepPerSec = 0.0;
        var slowest = double.PositiveInfinity;
        carry = 0.0;

        foreach (var kv in formation)
        {
            if (kv.Value <= 0) continue;
            var stats = GameCatalog.Units[kv.Key].Stats;
            upkeepPerSec += kv.Value * stats.WheatUpkeep / 60.0;
            if (stats.Speed < slowest) slowest = stats.Speed;
            carry += kv.Value * (double)stats.CarryCapacity;
        }

        if (!double.IsFinite(slowest) || slowest <= 0.0) slowest = 1.0;
        var dist = LogisticsWorld.Distance(origin, destination);
        tripSeconds = dist / Math.Max(0.1, slowest * 0.8);
        requiredWheat = (long)Math.Ceiling(upkeepPerSec * (tripSeconds * 2.0 + 180.0));
    }

    private static int CountAvailableForRoles(VillageEconomy home, UnitRole[] roles, bool excludeDefensive = false)
    {
        var sum = 0;
        foreach (var kv in home.RawGarrison)
        {
            if (kv.Value <= 0 || !GameCatalog.Units.TryGetValue(kv.Key, out var def)) continue;
            if (excludeDefensive && CombatEstimator.IsDefensiveSpecialist(def)) continue;
            for (var i = 0; i < roles.Length; i++)
            {
                if (def.Role == roles[i])
                {
                    sum += kv.Value;
                    break;
                }
            }
        }
        return sum;
    }

    public static int GetRoleAvailable(VillageEconomy home, UnitRole role)
    {
        var total = 0;
        foreach (var kv in home.RawGarrison)
        {
            if (kv.Value <= 0) continue;
            if (GameCatalog.Units.TryGetValue(kv.Key, out var def) && def.Role == role)
                total += kv.Value;
        }
        return total;
    }
}
