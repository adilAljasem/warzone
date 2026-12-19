using Warzone;
using Warzone.AI.Adapters;
using Warzone.AI.Core;

namespace Warzone.AI.Spatial;

/// <summary>
/// Shared per-room intelligence cache refreshed at most once every 0.5 seconds regardless
/// of how many bots act in the same room. Precomputes ForceProfiles, per-village field wheat
/// upkeep, army/oasis counts, the spatial NodeThreatMap, and CoalitionBlackboard using reusable buffers.
/// </summary>
internal sealed class WorldIntelCache
{
    public const double RefreshIntervalSeconds = 0.5;

    private readonly Dictionary<Guid, ForceProfile> armyProfiles = [];
    private readonly Dictionary<Guid, ForceProfile> villageGarrisonProfiles = [];
    private readonly Dictionary<Guid, double> villageFieldUpkeepPerMin = [];
    private readonly Dictionary<Guid, int> ownerActiveArmyCounts = [];
    private readonly Dictionary<Guid, int> ownerOwnedOasisCounts = [];

    private double lastUpdatedAt = double.NegativeInfinity;
    private bool initialized;

    public NodeThreatMap ThreatMap { get; } = new();
    public CoalitionBlackboard Coalition { get; } = new();
    public RankSnapshot[] Rankings { get; private set; } = [];
    public double LastUpdatedAt => lastUpdatedAt;
    public int RefreshCount { get; private set; }

    public bool EnsureFresh(IWorldReadContext world)
    {
        if (initialized && world.ElapsedSeconds - lastUpdatedAt < RefreshIntervalSeconds - 1e-9)
            return false;

        Rebuild(world);
        return true;
    }

    public void Invalidate()
    {
        initialized = false;
        lastUpdatedAt = double.NegativeInfinity;
    }

    public ForceProfile GetArmyProfile(Guid armyId) =>
        armyProfiles.TryGetValue(armyId, out var profile) ? profile : ForceProfile.Empty;

    public ForceProfile GetOrComputeArmyProfile(Army army, IWorldReadContext world)
    {
        if (armyProfiles.TryGetValue(army.Id, out var profile))
            return profile;
        var smithyLevel = world.Villages.TryGetValue(army.HomeVillageId, out var home)
            ? home.BuildingLevel(BuildingType.Smithy)
            : 1;
        profile = CombatEstimator.FromArmy(army, smithyLevel);
        armyProfiles[army.Id] = profile;
        return profile;
    }

    public ForceProfile GetVillageGarrisonProfile(Guid villageId) =>
        villageGarrisonProfiles.TryGetValue(villageId, out var profile) ? profile : ForceProfile.Empty;

    public double GetVillageFieldUpkeep(Guid villageId) =>
        villageFieldUpkeepPerMin.TryGetValue(villageId, out var upkeep) ? upkeep : 0.0;

    public int GetOwnerActiveArmyCount(Guid ownerId) =>
        ownerActiveArmyCounts.TryGetValue(ownerId, out var count) ? count : 0;

    public int GetOwnerOwnedOasisCount(Guid ownerId) =>
        ownerOwnedOasisCounts.TryGetValue(ownerId, out var count) ? count : 0;

    private void Rebuild(IWorldReadContext world)
    {
        armyProfiles.Clear();
        villageGarrisonProfiles.Clear();
        villageFieldUpkeepPerMin.Clear();
        ownerActiveArmyCounts.Clear();
        ownerOwnedOasisCounts.Clear();

        // 1. Village garrisons
        foreach (var village in world.Villages.Values)
        {
            if (village.Ruined) continue;
            villageGarrisonProfiles[village.Village.Id] = CombatEstimator.FromVillageGarrison(village);
        }

        // 2. Armies: ForceProfiles + home village field wheat upkeep + active counts
        var armies = world.Armies;
        for (var i = 0; i < armies.Count; i++)
        {
            var army = armies[i];
            var smithyLevel = world.Villages.TryGetValue(army.HomeVillageId, out var home)
                ? home.BuildingLevel(BuildingType.Smithy)
                : 1;
            var profile = CombatEstimator.FromArmy(army, smithyLevel);
            armyProfiles[army.Id] = profile;

            var upkeepVillageId = world.Villages.TryGetValue(army.SupplyVillageId, out var supplyHome)
                && !supplyHome.Ruined && supplyHome.Village.OwnerId == army.OwnerId
                ? army.SupplyVillageId
                : army.HomeVillageId;

            if (army.Order != "Guarding" || army.DefendingSiteId is null)
            {
                // Charge active field army wheat upkeep to its actual supply village (not stale HomeVillageId)
                villageFieldUpkeepPerMin[upkeepVillageId] =
                    villageFieldUpkeepPerMin.GetValueOrDefault(upkeepVillageId) + profile.TotalWheatUpkeepPerMin;
            }
            else
            {
                // Guarding forces draw partially from oasis wheat; count 35% as village reserve exposure
                villageFieldUpkeepPerMin[upkeepVillageId] =
                    villageFieldUpkeepPerMin.GetValueOrDefault(upkeepVillageId) + profile.TotalWheatUpkeepPerMin * 0.35;
            }

            ownerActiveArmyCounts[army.OwnerId] = ownerActiveArmyCounts.GetValueOrDefault(army.OwnerId) + 1;
        }

        // 3. Convoys: include escort & wagon upkeep in source village's field upkeep
        var convoys = world.Convoys;
        for (var i = 0; i < convoys.Count; i++)
        {
            var convoy = convoys[i];
            var upkeep = 0.0;
            for (var t = 0; t < convoy.Troops.Count; t++)
                upkeep += convoy.Troops[t].Count * convoy.Troops[t].Unit.WheatUpkeep;
            villageFieldUpkeepPerMin[convoy.SourceVillageId] =
                villageFieldUpkeepPerMin.GetValueOrDefault(convoy.SourceVillageId) + upkeep;
        }

        // 4. Owned oases per player
        var oases = world.Oases;
        for (var i = 0; i < oases.Count; i++)
        {
            var oasis = oases[i];
            if (oasis.OwnerId is { } ownerId && oasis.BurnedUntil <= world.ElapsedSeconds)
                ownerOwnedOasisCounts[ownerId] = ownerOwnedOasisCounts.GetValueOrDefault(ownerId) + 1;
        }

        // 5. Spatial nodes and active corridors
        ThreatMap.Rebuild(world, this);

        // 5.5 Cache match rankings once per refresh for DiplomacyBrain and CoalitionBlackboard
        Rankings = world.GetRankings();

        // 6. Coalition blackboard (allied battle support, shared focus target, Crown Keep roles)
        Coalition.Rebuild(world, this);

        lastUpdatedAt = world.ElapsedSeconds;
        initialized = true;
        RefreshCount++;
    }
}
