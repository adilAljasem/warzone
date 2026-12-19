using Warzone;
using Warzone.AI.Adapters;

namespace Warzone.AI.Spatial;

internal enum StrategicNodeKind
{
    Settlement,
    Oasis,
    Castle
}

internal readonly record struct NodeForceEntry(
    Guid OwnerId,
    double WeightedPower,
    bool IsHiddenGuard);

internal readonly record struct NodeThreatSummary(
    double NearbyAlliedPower,
    double NearbyHostilePower,
    double ThreatRatio);

internal readonly record struct ActiveCorridor(
    Guid ConvoyId,
    Guid OwnerId,
    ConvoyKind Kind,
    Position Start,
    Position End,
    Position CurrentPosition,
    bool Loaded,
    bool Returning,
    double EscortPower);

/// <summary>
/// Reusable strategic map node (village, oasis, or central castle) holding pre-bucketed
/// nearby army forces so per-bot threat queries run in O(k) without scanning all armies.
/// </summary>
internal sealed class StrategicNode
{
    internal int Index { get; set; }
    public Guid Id { get; private set; }
    public StrategicNodeKind Kind { get; private set; }
    public Position Position { get; private set; }
    public Guid? OwnerId { get; private set; }
    public double EconomicValue { get; private set; }
    public bool UnderSiege { get; private set; }
    public bool Burned { get; private set; }
    public int WallLevel { get; private set; }
    public int SiteLevel { get; private set; }
    public ForceProfile GarrisonProfile { get; private set; }
    public List<NodeForceEntry> NearbyForces { get; } = [];

    public void Reset(
        Guid id,
        StrategicNodeKind kind,
        Position position,
        Guid? ownerId,
        double economicValue,
        bool underSiege,
        bool burned,
        int wallLevel,
        int siteLevel,
        ForceProfile garrisonProfile)
    {
        Id = id;
        Kind = kind;
        Position = position;
        OwnerId = ownerId;
        EconomicValue = economicValue;
        UnderSiege = underSiege;
        Burned = burned;
        WallLevel = wallLevel;
        SiteLevel = siteLevel;
        GarrisonProfile = garrisonProfile;
        NearbyForces.Clear();
    }
}

/// <summary>
/// Shared spatial model of strategic nodes (settlements, oases, Crown Keep) and active convoy corridors.
/// Reuses node objects and lists across refreshes to minimize GC allocations.
/// </summary>
internal sealed class NodeThreatMap
{
    internal bool DeferForTraining;
    internal IReadOnlyList<Army>? PendingArmies;
    internal bool Pending => PendingArmies != null;
    internal int VillageCount;
    internal bool Accelerated;
    internal TrainingPair[] Pairs = [];
    private int villageOffset;
    internal TrainingTimings? Timings { get; set; }
    public const double NearbyThreatRadius = 600.0;

    private readonly List<StrategicNode> pool = [];
    private readonly List<StrategicNode> activeNodes = [];
    private readonly Dictionary<Guid, StrategicNode> byId = [];
    private readonly List<ActiveCorridor> activeCorridors = [];

    public IReadOnlyList<StrategicNode> Nodes => activeNodes;
    public IReadOnlyList<ActiveCorridor> ActiveCorridors => activeCorridors;
    public StrategicNode? CastleNode { get; private set; }

    public StrategicNode? FindNode(Guid id) =>
        byId.TryGetValue(id, out var node) ? node : null;

    public void Rebuild(IWorldReadContext world, WorldIntelCache cache)
    {
        activeNodes.Clear();
        byId.Clear();
        activeCorridors.Clear();
        CastleNode = null;

        var poolIndex = 0;

        StrategicNode RentNode()
        {
            if (poolIndex < pool.Count) return pool[poolIndex++];
            var created = new StrategicNode();
            pool.Add(created);
            poolIndex++;
            return created;
        }

        // 1. Settlements
        foreach (var village in world.Villages.Values)
        {
            if (village.Ruined) continue;
            var garrison = cache.GetVillageGarrisonProfile(village.Village.Id);
            var econValue = village.Village.Level * 100.0 + village.Resources.Total * 0.05 + village.OwnedOases * 150.0;
            var node = RentNode();
            node.Reset(
                village.Village.Id,
                StrategicNodeKind.Settlement,
                village.Village.Position,
                village.Village.OwnerId,
                econValue,
                village.Besieged || world.IsSiteUnderThreat(village.Village.Id),
                burned: false,
                wallLevel: village.BuildingLevel(BuildingType.Wall),
                siteLevel: village.Village.Level,
                garrisonProfile: garrison);
            node.Index = activeNodes.Count;
            activeNodes.Add(node);
            byId[node.Id] = node;
        }

        VillageCount = activeNodes.Count;
        // 2. Oases
        var oases = world.Oases;
        for (var i = 0; i < oases.Count; i++)
        {
            var oasis = oases[i];
            var burned = oasis.BurnedUntil > world.ElapsedSeconds;
            var econValue = burned ? 0.0 : 300.0 + oasis.Level * 120.0 + oasis.Stock.Total * 0.04;
            var node = RentNode();
            node.Reset(
                oasis.Id,
                StrategicNodeKind.Oasis,
                oasis.Position,
                oasis.OwnerId,
                econValue,
                world.IsSiteUnderThreat(oasis.Id),
                burned,
                oasis.WallLevel,
                oasis.Level,
                ForceProfile.Empty);
            node.Index = activeNodes.Count;
            activeNodes.Add(node);
            byId[node.Id] = node;
        }

        // 3. Central Castle (Crown Keep)
        var castle = world.Castle;
        var castleNode = RentNode();
        castleNode.Reset(
            castle.Id,
            StrategicNodeKind.Castle,
            castle.Position,
            castle.Controller,
            castle.Active ? 2000.0 : 500.0,
            castle.Contested,
            burned: false,
            wallLevel: 0,
            siteLevel: 0,
            ForceProfile.Empty);
        castleNode.Index = activeNodes.Count;
        activeNodes.Add(castleNode);
        byId[castleNode.Id] = castleNode;
        CastleNode = castleNode;

        Accelerated = false;
        var armies = world.Armies;
        villageOffset = armies.Count * activeNodes.Count;
        if (DeferForTraining) PendingArmies = armies;
        else FinishSpatial(world, cache);

        // 5. Record active convoy corridors (for interception and camp placement in Sprint 3+)
        var convoys = world.Convoys;
        for (var i = 0; i < convoys.Count; i++)
        {
            var convoy = convoys[i];
            if (convoy.InBattle) continue;
            if (!world.Villages.TryGetValue(convoy.SourceVillageId, out var srcVillage)) continue;

            var start = srcVillage.Village.Position;
            var end = start;
            if (convoy.OasisId is { } oasisId && byId.TryGetValue(oasisId, out var oasisNode))
                end = oasisNode.Position;
            else if (convoy.TargetVillageId is { } targetCityId && world.Villages.TryGetValue(targetCityId, out var targetCity))
                end = targetCity.Village.Position;
            else if (convoy.TargetArmyId is { } targetArmyId)
            {
                for (var a = 0; a < armies.Count; a++)
                {
                    if (armies[a].Id == targetArmyId) { end = armies[a].Position; break; }
                }
            }

            var escortPower = CombatEstimator.FromTroopStacks(convoy.Troops, srcVillage.BuildingLevel(BuildingType.Smithy)).EffectiveCombatPower;
            activeCorridors.Add(new ActiveCorridor(
                convoy.Id,
                convoy.OwnerId,
                convoy.Kind,
                start,
                end,
                convoy.Position,
                convoy.Loaded,
                convoy.Returning,
                escortPower));
        }
    }

    internal static double ThreatWeight(double distance) => distance <= NearbyThreatRadius
        ? 1.0 - 0.35 * (distance / NearbyThreatRadius) : 0.55;

    internal void FinishSpatial(IWorldReadContext world, WorldIntelCache cache)
    {
        var started = Timings == null ? 0 : System.Diagnostics.Stopwatch.GetTimestamp();
        // 4. Bucket active armies into nearby strategic nodes in one pass
        var armies = world.Armies;
        PendingArmies = null;
        var radiusSq = NearbyThreatRadius * NearbyThreatRadius;
        for (var i = 0; i < armies.Count; i++)
        {
            var army = armies[i];
            if (army.Routing) continue;
            var profile = cache.GetArmyProfile(army.Id);
            var power = profile.EffectiveCombatPower;
            if (power <= 0.0) continue;

            var ax = army.Position.X;
            var ay = army.Position.Y;
            var isHiddenGuard = army.Order == "Guarding" && army.DefendingSiteId is not null;

            for (var n = 0; n < activeNodes.Count; n++)
            {
                var node = activeNodes[n];
                double distSq;
                if (Accelerated) distSq = Pairs[i * activeNodes.Count + n].Distance;
                else
                {
                    var dx = ax - node.Position.X;
                    var dy = ay - node.Position.Y;
                    distSq = dx * dx + dy * dy;
                }
                var isApproachingThis = army.TargetId == node.Id
                    && army.Order is "Approaching" or "Occupying" or "Burning" or "Blockading" or "Capturing";
                if (distSq <= radiusSq || isApproachingThis)
                {
                    double weight = Accelerated ? Pairs[i * activeNodes.Count + n].Weight :
                        ThreatWeight(Math.Sqrt(distSq));
                    node.NearbyForces.Add(new NodeForceEntry(army.OwnerId, power * weight, isHiddenGuard));
                }
            }
        }

        if (Timings != null) Timings.Measure(ref started, ref Timings.Spatial);
    }

    internal bool TryTarget(List<VillageEconomy> villages, Guid target, out VillageEconomy nearest, out TrainingPair best)
    {
        nearest = villages[0];
        best = default;
        if (!Accelerated || !byId.TryGetValue(target, out var site)) return false;
        for (int i = 0; i < villages.Count; i++)
        {
            var city = villages[i];
            if (!byId.TryGetValue(city.Village.Id, out var source)) return false;
            var pair = Pairs[villageOffset + source.Index * activeNodes.Count + site.Index];
            if (i == 0 || pair.Distance < best.Distance) { nearest = city; best = pair; }
        }
        return true;
    }

    /// <summary>
    /// Computes allied vs. hostile power around a node from the perspective of a specific viewer
    /// in O(k) where k is only the nearby armies already bucketed on that node.
    /// </summary>
    public static NodeThreatSummary EvaluateNodeThreat(StrategicNode node, Guid viewerId, IWorldReadContext world)
    {
        var allied = 0.0;
        var hostile = 0.0;

        var viewerCanSeeSiteGarrison = node.OwnerId is { } ownerId
            && (world.AreAllied(viewerId, ownerId) || world.IsScoutedBy(viewerId, node.Id));
        if (viewerCanSeeSiteGarrison && node.GarrisonProfile.TotalFighters > 0)
        {
            var garrisonPower = node.GarrisonProfile.EffectiveCombatPower;
            if (world.AreAllied(viewerId, node.OwnerId!.Value)) allied += garrisonPower;
            else hostile += garrisonPower;
        }

        var forces = node.NearbyForces;
        for (var i = 0; i < forces.Count; i++)
        {
            var entry = forces[i];
            var isAlliedForce = world.AreAllied(viewerId, entry.OwnerId);
            if (entry.IsHiddenGuard && !isAlliedForce && !world.IsScoutedBy(viewerId, node.Id))
                continue;

            var weighted = entry.WeightedPower;
            if (isAlliedForce) allied += weighted;
            else hostile += weighted;
        }

        var ratio = hostile / Math.Max(1.0, allied + hostile);
        return new NodeThreatSummary(allied, hostile, ratio);
    }
}
