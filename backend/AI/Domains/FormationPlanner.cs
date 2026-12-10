using Warzone;
using Warzone.AI.Spatial;

namespace Warzone.AI.Domains;

internal enum FormationPurpose
{
    FastRaid,
    Intercept,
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
        UnitRole.Swordsman,
        UnitRole.Cavalry,
        UnitRole.Spearman,
        UnitRole.LightCavalry,
        UnitRole.Infantry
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

    public static PlannedFormation? PlanFormation(
        VillageEconomy home,
        Position destination,
        FormationPurpose purpose,
        int desiredMaxFighters,
        int minFighters,
        int reserveAtHome,
        BotDifficulty difficulty = BotDifficulty.Normal)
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

        var available = CountAvailableForRoles(home, roleOrder);
        var budget = Math.Min(Math.Min(desiredMaxFighters, 9500), Math.Max(0, available - reserveAtHome));
        if (budget < minFighters) return null;

        var needCatapult = purpose == FormationPurpose.Raze;
        var needGovernor = purpose == FormationPurpose.Conquest;
        var includeSiege = purpose is FormationPurpose.Siege or FormationPurpose.Raze;

        if (needCatapult && GetRoleAvailable(home, UnitRole.Catapult) <= 0) return null;
        if (needGovernor && GetRoleAvailable(home, UnitRole.Governor) <= 0) return null;

        var smithyLevel = home.BuildingLevel(BuildingType.Smithy);
        var currentBudget = budget;
        while (currentBudget >= minFighters)
        {
            var form = BuildCandidate(home, roleOrder, currentBudget, includeSiege, needGovernor, difficulty);
            if (form is not null && FinalizeWithSupply(home, destination, form, purpose, smithyLevel) is { } finalized)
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

                var isDefensiveRole = role is UnitRole.Spearman or UnitRole.Infantry;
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

    private static PlannedFormation? PlanScoutFormation(VillageEconomy home, Position destination, int desiredCount)
    {
        var scoutId = TryUnitId(home, UnitRole.Scout);
        if (scoutId is null) return null;
        var count = Math.Min(desiredCount, home.RawGarrison.GetValueOrDefault(scoutId));
        if (count <= 0) return null;

        var form = new Dictionary<string, int> { [scoutId] = count };
        return FinalizeWithSupply(home, destination, form, FormationPurpose.Scout, home.BuildingLevel(BuildingType.Smithy));
    }

    private static Dictionary<string, int>? BuildCandidate(
        VillageEconomy home,
        UnitRole[] roleOrder,
        int fighterBudget,
        bool includeSiege,
        bool includeGovernor,
        BotDifficulty difficulty)
    {
        var form = new Dictionary<string, int>();
        var remaining = fighterBudget;

        for (var i = 0; i < roleOrder.Length && remaining > 0; i++)
        {
            var id = TryUnitId(home, roleOrder[i]);
            if (id is null) continue;
            var avail = home.RawGarrison.GetValueOrDefault(id);
            var take = Math.Min(remaining, avail);
            if (take > 0)
            {
                form[id] = take;
                remaining -= take;
            }
        }

        if (form.Count == 0) return null;

        if (includeSiege)
        {
            var maxEngines = difficulty == BotDifficulty.Hard ? 8 : 3;
            var ramId = TryUnitId(home, UnitRole.Ram);
            if (ramId is not null)
            {
                var rams = Math.Min(maxEngines, home.RawGarrison.GetValueOrDefault(ramId));
                if (rams > 0) form[ramId] = rams;
            }
            var catId = TryUnitId(home, UnitRole.Catapult);
            if (catId is not null)
            {
                var cats = Math.Min(maxEngines, home.RawGarrison.GetValueOrDefault(catId));
                if (cats > 0) form[catId] = cats;
            }
        }

        if (includeGovernor)
        {
            // Bring up to 3 Governors (max persuasion cap in CityObjectives.cs: 5 * Math.Min(3, govs) = -15 loyalty/round = 35s conquest!)
            // and never drag slow 6.75-speed Catapults into a Conquest army that wants to capture the village intact.
            var govId = TryUnitId(home, UnitRole.Governor);
            if (govId is not null)
            {
                var govs = Math.Min(3, home.RawGarrison.GetValueOrDefault(govId));
                if (govs > 0) form[govId] = govs;
            }
        }

        return form;
    }

    private static PlannedFormation? FinalizeWithSupply(
        VillageEconomy home,
        Position destination,
        Dictionary<string, int> formation,
        FormationPurpose purpose,
        int smithyLevel)
    {
        var wagonId = TryUnitId(home, UnitRole.Wagon);
        var availWagons = wagonId is not null ? home.RawGarrison.GetValueOrDefault(wagonId) : 0;

        ComputeLogistics(home.Village.Position, destination, formation, out var tripSeconds, out var requiredWheat, out var carry);

        // Preserve full speed on Scout / FastRaid / Intercept unless carry capacity actually requires wagons.
        var isSpeedCritical = purpose is FormationPurpose.FastRaid or FormationPurpose.Intercept or FormationPurpose.Scout;
        var shouldProactivelyAddWagon = !isSpeedCritical && availWagons > 0 && (tripSeconds > 35.0 || purpose is FormationPurpose.Siege or FormationPurpose.Conquest or FormationPurpose.Raze or FormationPurpose.CastleAssault);

        if (wagonId is not null && availWagons > 0)
        {
            var totalUnits = 0;
            foreach (var v in formation.Values) totalUnits += v;
            // Reserve 2 wagons at home for automatic loot-pickup, field resupply, and oasis convoys whenever possible
            var spareWagonsForField = availWagons > 2 ? availWagons - 2 : 0;
            var maxWagons = Math.Min(availWagons, Math.Clamp((totalUnits + 49) / 50, 4, 40));

            if (shouldProactivelyAddWagon && spareWagonsForField > 0)
            {
                formation[wagonId] = Math.Clamp((totalUnits + 24) / 25, 1, Math.Min(3, Math.Min(spareWagonsForField, maxWagons)));
                ComputeLogistics(home.Village.Position, destination, formation, out tripSeconds, out requiredWheat, out carry);
            }

            while (requiredWheat > carry && formation.GetValueOrDefault(wagonId) < maxWagons)
            {
                if (purpose == FormationPurpose.Scout) break;
                formation[wagonId] = formation.GetValueOrDefault(wagonId) + 1;
                ComputeLogistics(home.Village.Position, destination, formation, out tripSeconds, out requiredWheat, out carry);
            }
        }

        if (requiredWheat > carry || home.Resources.Wheat < requiredWheat)
            return null;

        var profile = CombatEstimator.FromUnitCounts(formation, smithyLevel);
        return new PlannedFormation(formation, profile, requiredWheat, tripSeconds);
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

    private static int CountAvailableForRoles(VillageEconomy home, UnitRole[] roles)
    {
        var sum = 0;
        for (var i = 0; i < roles.Length; i++)
            sum += GetRoleAvailable(home, roles[i]);
        return sum;
    }

    private static int GetRoleAvailable(VillageEconomy home, UnitRole role)
    {
        var id = TryUnitId(home, role);
        return id is not null ? home.RawGarrison.GetValueOrDefault(id) : 0;
    }

    private static string? TryUnitId(VillageEconomy home, UnitRole role)
    {
        var trainings = home.Training;
        for (var i = 0; i < trainings.Count; i++)
            if (trainings[i].Unit.Role == role) return trainings[i].Unit.UnitId;
        return null;
    }
}
