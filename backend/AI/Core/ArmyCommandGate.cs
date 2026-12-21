using Warzone;
using Warzone.AI.Adapters;
using Warzone.AI.Domains;

namespace Warzone.AI.Core;

internal enum ReassignVerdict
{
    Allowed,
    AlreadyOnTarget,
    BlockedByHandled,
    BlockedByLockedCastle,
    BlockedByCommitLock
}

/// <summary>
/// Single Command Authority for ALL AI army orders (compile-time and runtime architectural gate).
/// Every army mutation from ArmyMicroController, MilitaryWaveCoordinator, MilitaryTaskAssigner,
/// and ArmyLifecycleController MUST pass through this gate.
///
/// Enforces:
/// 1. Unified per-turn army ownership (no two modules can issue conflicting orders to the same army).
/// 2. Locked Crown Keep holder protection (never yank the sole holder off Crown Keep).
/// 3. Centralized MinCommitUntil & same-target anti-thrashing stability + emergency precedence.
/// 4. Engine freeze prevention: blocks RecallArmy / village-MergeArmies into besieged, ruined, or lost villages.
/// 5. Automatic BotBlackboard assignment, idle/camp timer cleanup, and telemetry counter bookkeeping.
/// </summary>
internal sealed class ArmyCommandGate
{
    private readonly HashSet<Guid> handledArmies = [];
    private readonly HashSet<Guid> dispatchedVillages = [];

    private Guid actorId;
    private IWorldReadContext world = null!;
    private BotBlackboard blackboard = null!;
    private IGameCommands commands = null!;
    private double elapsed;

    public void BeginTurn(Guid actorId, IWorldReadContext world, BotBlackboard blackboard, IGameCommands commands)
    {
        this.actorId = actorId;
        this.world = world;
        this.blackboard = blackboard;
        this.commands = commands;
        elapsed = world.ElapsedSeconds;
        handledArmies.Clear();
        dispatchedVillages.Clear();
    }

    public bool IsHandled(Guid armyId) => handledArmies.Contains(armyId);

    public bool IsVillageDispatched(Guid villageId) => dispatchedVillages.Contains(villageId);

    public void MarkLockedCastleHolder(Army army)
    {
        blackboard.ArmyAssignments[army.Id] = new ArmyAssignment(
            MilitaryTaskKind.CastleContest,
            world.Castle.Id,
            world.Castle.Position,
            elapsed,
            elapsed + 12.0,
            1.0,
            "HoldCastle", IsEmergency: true);
        handledArmies.Add(army.Id);
    }

    public ReassignVerdict EvaluateReassignment(
        Army army,
        MilitaryTaskKind newKind,
        Guid? newTargetId,
        double newScore,
        bool isEmergency)
    {
        if (handledArmies.Contains(army.Id))
            return ReassignVerdict.BlockedByHandled;
        if (MilitaryHelpers.IsLockedCastleHolder(army, actorId, world))
            return ReassignVerdict.BlockedByLockedCastle;

        blackboard.ArmyAssignments.TryGetValue(army.Id, out var prev);
        var isStillExecutingOrder = army.Order is not ("Idle" or "Guarding" or "Camped");

        // Anti-Ping-Pong guard: if already actively marching toward the exact same TargetId
        // (and not upgrading CastlePrep -> CastleContest or Raid -> Siege), keep marching cleanly!
        var upgrade = prev != null && prev.TargetId == newTargetId && (
            (prev.Kind == MilitaryTaskKind.CastlePrepMove && newKind == MilitaryTaskKind.CastleContest)
            || (prev.Kind == MilitaryTaskKind.RaidVillage && newKind == MilitaryTaskKind.SiegeVillage));
        if (upgrade) return ReassignVerdict.Allowed;
        if (isStillExecutingOrder && newTargetId is { } curTid
            && (army.TargetId == curTid || prev?.TargetId == curTid))
            return ReassignVerdict.AlreadyOnTarget;

        // Protect the approach, including guard reinforcements. Extend only a contested or
        // hostile approach through the last 15 seconds of the match or capture countdown.
        var castle = world.Castle;
        var committed = prev != null && isStillExecutingOrder && elapsed < prev.MinCommitUntil;
        var finalContest = (world.RemainingSeconds <= 15 || castle.Progress >= 285)
            && (castle.Controller is not { } holder || !world.AreAllied(actorId, holder) || castle.Contested);
        if (army.Order == "Capturing" && army.TargetId == castle.Id && castle.Active
            && (committed || finalContest)
            && MilitaryHelpers.CanReachCastle(army.Position, castle.Position, army.Speed, world.RemainingSeconds))
            return ReassignVerdict.BlockedByCommitLock;

        // A score change alone cannot break a commitment. Only escalate to a real emergency
        // or an imminent castle loss. Crisis raids carry the urgency of the actual order.
        if (!committed || prev == null) return ReassignVerdict.Allowed;
        if (isEmergency && !prev.IsEmergency) return ReassignVerdict.Allowed;
        if (finalContest && newKind == MilitaryTaskKind.CastleContest && newScore > prev.Score)
            return ReassignVerdict.Allowed;
        return ReassignVerdict.BlockedByCommitLock;
    }

    public bool CanDraftIntoWave(Army army, MilitaryTask task)
    {
        if (!task.CanArriveInTime(army.Position, army.Speed, world.RemainingSeconds)
            || EvaluateReassignment(army, task.Kind, task.TargetId, task.BasePriority, task.IsEmergency) != ReassignVerdict.Allowed)
            return false;

        return task.IsEmergency || army.Order is "Idle" or "Camped" or "Marching" or "Guarding" or "Capturing";
    }

    public bool TryExecuteTask(
        Army army,
        MilitaryTask task,
        BotDifficulty difficulty,
        double score,
        double commitSeconds,
        string? missionTagOverride = null)
    {
        if (!task.CanArriveInTime(army.Position, army.Speed, world.RemainingSeconds)
            || EvaluateReassignment(army, task.Kind, task.TargetId, score, task.IsEmergency) != ReassignVerdict.Allowed)
            return false;

        if (!ExecuteRawTask(army, task, difficulty))
            return false;

        handledArmies.Add(army.Id);
        blackboard.CampQuietSince.Remove(army.Id);
        blackboard.ArmyIdleSince.Remove(army.Id);
        blackboard.ArmyAssignments[army.Id] = new ArmyAssignment(
            task.Kind,
            task.TargetId,
            task.Position,
            elapsed,
            elapsed + commitSeconds,
            score,
            missionTagOverride ?? task.MissionTag,
            task.IsEmergency);
        return true;
    }

    public CommandResult TryDispatchVillageTask(
        VillageEconomy village,
        MilitaryTask task,
        PlannedFormation planned,
        BotDifficulty difficulty,
        double score,
        double commitSeconds,
        string? missionTagOverride = null)
    {
        if (dispatchedVillages.Contains(village.Village.Id)
            || village.Ruined
            || village.Relocating
            || village.Village.OwnerId != actorId)
            return new(Guid.Empty, false, "village_unavailable", "Village cannot dispatch this turn.");

        var res = DispatchRawTaskFromVillage(village, task, planned, difficulty);
        if (!res.Accepted)
        {
            // If step 1 (DispatchArmy) already spawned a field army before step 2 failed,
            // mark the village & army as handled and recall the orphaned army so it never leaks or triggers double dispatch.
            if (res.EntityId is { } orphanedArmyId && orphanedArmyId != Guid.Empty)
            {
                dispatchedVillages.Add(village.Village.Id);
                handledArmies.Add(orphanedArmyId);
                if (!village.Besieged && !village.Ruined)
                    RawRecallArmy(orphanedArmyId);
            }
            return res;
        }

        dispatchedVillages.Add(village.Village.Id);
        if (res.EntityId is { } newArmyId)
        {
            handledArmies.Add(newArmyId);
            blackboard.ArmyAssignments[newArmyId] = new ArmyAssignment(
                task.Kind,
                task.TargetId,
                task.Position,
                elapsed,
                elapsed + commitSeconds,
                score,
                missionTagOverride ?? task.MissionTag,
                task.IsEmergency);
        }
        return res;
    }

    public bool TryMidBattleRetreat(Army army, Position homePos, double dangerPower)
    {
        if (handledArmies.Contains(army.Id)) return false;
        if (!RawRecallArmy(army.Id).Accepted) return false;

        blackboard.TacticalRetreatsCount++;
        blackboard.Memory.RecordDangerZone(army.Position, Math.Max(400.0, dangerPower), elapsed);
        blackboard.CampQuietSince.Remove(army.Id);
        blackboard.ArmyIdleSince.Remove(army.Id);
        blackboard.ArmyAssignments[army.Id] = new ArmyAssignment(
            MilitaryTaskKind.TacticalRetreat,
            null,
            homePos,
            elapsed,
            elapsed + 10.0,
            1.0,
            "Retreat");
        handledArmies.Add(army.Id);
        return true;
    }

    public bool TrySafeRecallHome(Army army)
    {
        if (handledArmies.Contains(army.Id)) return false;
        if (MilitaryHelpers.IsLockedCastleHolder(army, actorId, world)) return false;

        // HARD ENGINE SAFETY INVARIANT: NEVER call RecallArmy into a besieged, ruined, or lost village
        // (doing so triggers blockedReturn in Logistics.cs and freezes the army outside the gates forever).
        if (!world.Villages.TryGetValue(army.HomeVillageId, out var home)
            || home.Ruined
            || home.Besieged
            || home.Village.OwnerId != actorId)
            return false;

        if (!RawRecallArmy(army.Id).Accepted) return false;

        handledArmies.Add(army.Id);
        blackboard.CampQuietSince.Remove(army.Id);
        blackboard.ArmyIdleSince.Remove(army.Id);
        blackboard.ArmyAssignments.Remove(army.Id);
        return true;
    }

    public bool TryReleaseToIdle(Army army, bool markHandled = false)
    {
        if (handledArmies.Contains(army.Id)) return false;
        if (MilitaryHelpers.IsLockedCastleHolder(army, actorId, world)) return false;
        if (!RawMoveArmy(army.Id, army.Position).Accepted) return false;

        blackboard.CampQuietSince.Remove(army.Id);
        blackboard.ArmyIdleSince.Remove(army.Id);
        blackboard.ArmyAssignments.Remove(army.Id);
        if (markHandled)
            handledArmies.Add(army.Id);
        return true;
    }

    public bool TryMergeIntoVillage(
        Army army,
        VillageEconomy targetVillage,
        string missionTag,
        double commitSeconds,
        double score = 0.70)
    {
        if (handledArmies.Contains(army.Id)) return false;
        if (MilitaryHelpers.IsLockedCastleHolder(army, actorId, world)) return false;

        // HARD ENGINE SAFETY INVARIANT: NEVER merge into a besieged, ruined, relocating, or enemy village!
        if (targetVillage.Ruined
            || targetVillage.Besieged
            || targetVillage.Relocating
            || targetVillage.Village.OwnerId != actorId)
            return false;

        if (!RawMergeArmies(targetVillage.Village.Id, [army.Id]).Accepted) return false;

        blackboard.MergeOrdersCount++;
        blackboard.CampQuietSince.Remove(army.Id);
        blackboard.ArmyIdleSince.Remove(army.Id);
        blackboard.ArmyAssignments[army.Id] = new ArmyAssignment(
            MilitaryTaskKind.MergeRegroup,
            targetVillage.Village.Id,
            targetVillage.Village.Position,
            elapsed,
            elapsed + commitSeconds,
            score,
            missionTag);
        handledArmies.Add(army.Id);
        return true;
    }

    public bool TryMergeFieldArmies(
        Army primary,
        Army secondary,
        Position rallyPos,
        double commitSeconds,
        double score = 0.72)
    {
        if (primary.Id == secondary.Id) return false;
        if (handledArmies.Contains(primary.Id) || handledArmies.Contains(secondary.Id)) return false;
        if (MilitaryHelpers.IsLockedCastleHolder(primary, actorId, world)
            || MilitaryHelpers.IsLockedCastleHolder(secondary, actorId, world))
            return false;

        if (!RawMergeArmies(primary.Id, [primary.Id, secondary.Id]).Accepted) return false;

        blackboard.MergeOrdersCount++;
        blackboard.CampQuietSince.Remove(primary.Id);
        blackboard.CampQuietSince.Remove(secondary.Id);
        blackboard.ArmyIdleSince.Remove(primary.Id);
        blackboard.ArmyIdleSince.Remove(secondary.Id);
        var assign = new ArmyAssignment(MilitaryTaskKind.MergeRegroup, null, rallyPos, elapsed, elapsed + commitSeconds, score, "Merge");
        blackboard.ArmyAssignments[primary.Id] = assign;
        blackboard.ArmyAssignments[secondary.Id] = assign;
        handledArmies.Add(primary.Id);
        handledArmies.Add(secondary.Id);
        return true;
    }

    public bool TryKiteMove(Army army, Position kitePos, Position threatPos)
    {
        if (handledArmies.Contains(army.Id)) return false;
        if (MilitaryHelpers.IsLockedCastleHolder(army, actorId, world)) return false;
        // Do not alternate between a tactical retreat and the same emergency wave every turn.
        if (blackboard.ArmyAssignments.TryGetValue(army.Id, out var current)
            && current.IsEmergency && elapsed < current.MinCommitUntil && army.Order != "Idle")
            return false;
        if (!RawMoveArmy(army.Id, kitePos).Accepted) return false;

        blackboard.RecentKiteAvoidance[army.Id] = (threatPos, elapsed + 14.0);
        blackboard.CampQuietSince.Remove(army.Id);
        blackboard.ArmyIdleSince.Remove(army.Id);
        blackboard.ArmyAssignments[army.Id] = new ArmyAssignment(
            MilitaryTaskKind.KiteReposition,
            null,
            kitePos,
            elapsed,
            elapsed + 8.0,
            0.85,
            "Kite", IsEmergency: true);
        handledArmies.Add(army.Id);
        return true;
    }

    public bool TryDetachMove(
        Army army,
        Position rallyPos,
        IReadOnlyDictionary<string, int> formation,
        string missionTag,
        double commitSeconds)
    {
        if (handledArmies.Contains(army.Id)) return false;
        if (MilitaryHelpers.IsLockedCastleHolder(army, actorId, world)) return false;
        if (!RawMoveArmy(army.Id, rallyPos, formation).Accepted) return false;

        blackboard.DetachSplitsCount++;
        blackboard.CampQuietSince.Remove(army.Id);
        blackboard.ArmyIdleSince.Remove(army.Id);
        blackboard.ArmyAssignments[army.Id] = new ArmyAssignment(
            MilitaryTaskKind.None,
            null,
            rallyPos,
            elapsed,
            elapsed + commitSeconds,
            0.40,
            missionTag);
        handledArmies.Add(army.Id);
        return true;
    }

    public bool TryDetachReinforce(
        Army army,
        Guid siteId,
        Position sitePos,
        IReadOnlyDictionary<string, int> formation,
        string missionTag,
        double commitSeconds)
    {
        if (handledArmies.Contains(army.Id)) return false;
        if (MilitaryHelpers.IsLockedCastleHolder(army, actorId, world)) return false;
        if (!RawReinforce(army.Id, siteId, formation).Accepted) return false;

        blackboard.DetachSplitsCount++;
        blackboard.CampQuietSince.Remove(army.Id);
        blackboard.ArmyIdleSince.Remove(army.Id);
        blackboard.ArmyAssignments[army.Id] = new ArmyAssignment(
            MilitaryTaskKind.DefendHome,
            siteId,
            sitePos,
            elapsed,
            elapsed + commitSeconds,
            0.90,
            missionTag, IsEmergency: true);
        handledArmies.Add(army.Id);
        return true;
    }

    public bool TryRelocateVillage(Guid villageId, Position destination)
    {
        var res = commands.Execute(actorId, new GameCommand(
            RequestId: Guid.NewGuid(),
            Kind: CommandKind.RelocateVillage,
            TargetId: villageId,
            X: Math.Clamp(destination.X, LogisticsWorld.MapMinimum + 60, LogisticsWorld.MapMaximum - 60),
            Y: Math.Clamp(destination.Y, LogisticsWorld.MapMinimum + 60, LogisticsWorld.MapMaximum - 60)));
        if (res.Accepted)
            blackboard.RelocationsCount++;
        return res.Accepted;
    }

    public CommandResult ConfigureSupply(
        Guid armyId,
        bool enabled,
        int wagons = 0,
        int escorts = 0,
        Guid? sourceVillageId = null) =>
        commands.Execute(actorId, new GameCommand(
            RequestId: Guid.NewGuid(),
            Kind: CommandKind.ConfigureSupply,
            TargetId: armyId,
            Enabled: enabled,
            Wagons: Math.Clamp(wagons, 0, 20),
            Escorts: Math.Clamp(escorts, 0, 100),
            SourceVillageId: sourceVillageId));

    // ---- Private raw command emitters (inaccessible outside ArmyCommandGate!) ----

    private bool ExecuteRawTask(Army army, MilitaryTask task, BotDifficulty difficulty)
    {
        return task.Kind switch
        {
            MilitaryTaskKind.DefendHome or MilitaryTaskKind.DefendOasis or MilitaryTaskKind.AttackArmy when task.TargetId is { } enemyId =>
                RawAttackArmy(army.Id, enemyId).Accepted,

            MilitaryTaskKind.ReinforceAlly when task.TargetId is { } allySiteId =>
                task.SecondaryTargetId is { } besiegerId
                && MilitaryHelpers.FindArmy(world, besiegerId) is { } besiegerArmy
                && world.CanAttackIntoActiveBattle(actorId, besiegerArmy)
                    ? RawAttackArmy(army.Id, besiegerId).Accepted
                    : RawReinforce(army.Id, allySiteId).Accepted,

            MilitaryTaskKind.CastleContest =>
                RawCaptureCastle(army.Id).Accepted,

            MilitaryTaskKind.CastlePrepMove =>
                LogisticsWorld.Distance(army.Position, task.Position) <= 45.0
                    || RawMoveArmy(army.Id, task.Position).Accepted,

            MilitaryTaskKind.CaptureOasis or MilitaryTaskKind.BurnOasis when task.TargetId is { } oasisId =>
                RawOrderOasis(army.Id, oasisId, task.OasisMode, task.AfterAttack).Accepted,

            MilitaryTaskKind.InterceptConvoy when task.TargetId is { } convoyId =>
                RawInterceptConvoy(army.Id, convoyId).Accepted,

            MilitaryTaskKind.RaidVillage or MilitaryTaskKind.SiegeVillage when task.TargetId is { } cityId =>
                RawBeginSiege(army.Id, cityId, task.AttackObjective).Accepted,

            MilitaryTaskKind.CampCorridor =>
                RawCampArmy(army.Id, task.Position, loadedOnly: difficulty != BotDifficulty.Hard).Accepted,

            MilitaryTaskKind.ScoutSite when task.TargetId is { } scoutTarget =>
                RawScout(army.Id, scoutTarget).Accepted,

            _ => false
        };
    }

    private CommandResult DispatchRawTaskFromVillage(
        VillageEconomy village,
        MilitaryTask task,
        PlannedFormation planned,
        BotDifficulty difficulty)
    {
        return task.Kind switch
        {
            MilitaryTaskKind.DefendHome or MilitaryTaskKind.DefendOasis or MilitaryTaskKind.AttackArmy when task.TargetId is { } enemyId =>
                RawDispatchAndAttack(village.Village.Id, planned.Units, task.Position, enemyId),

            MilitaryTaskKind.InterceptConvoy when task.TargetId is { } convoyId =>
                RawDispatchAndIntercept(village.Village.Id, planned.Units, task.Position, convoyId),

            MilitaryTaskKind.ScoutSite when task.TargetId is { } targetId =>
                RawDispatchAndScout(village.Village.Id, village.Village.Position, planned.Units, targetId),

            MilitaryTaskKind.ReinforceAlly when task.TargetId is { } siteId =>
                RawDispatchArmy(village.Village.Id, planned.Units, task.Position, destinationId: siteId, reinforcement: true),

            MilitaryTaskKind.CastleContest when task.TargetId is { } castleId =>
                RawDispatchArmy(village.Village.Id, planned.Units, task.Position, destinationId: castleId),

            MilitaryTaskKind.CastlePrepMove =>
                RawDispatchArmy(village.Village.Id, planned.Units, task.Position),

            MilitaryTaskKind.CaptureOasis or MilitaryTaskKind.BurnOasis when task.TargetId is { } oasisId =>
                RawDispatchArmy(village.Village.Id, planned.Units, task.Position, destinationId: oasisId, oasisMode: task.OasisMode, afterAttack: task.AfterAttack),

            MilitaryTaskKind.RaidVillage or MilitaryTaskKind.SiegeVillage when task.TargetId is { } cityId =>
                RawDispatchArmy(village.Village.Id, planned.Units, task.Position, destinationId: cityId, objective: task.AttackObjective),

            MilitaryTaskKind.CampCorridor =>
                RawDispatchArmy(village.Village.Id, planned.Units, task.Position, camp: true, loadedOnly: difficulty != BotDifficulty.Hard),

            _ => new(Guid.Empty, false, "unsupported", "Unsupported task kind.")
        };
    }

    private CommandResult RawDispatchArmy(
        Guid sourceVillageId,
        IReadOnlyDictionary<string, int> formation,
        Position destination,
        Guid? destinationId = null,
        AttackObjective objective = AttackObjective.Raid,
        OasisMode oasisMode = OasisMode.Capture,
        AfterAttack afterAttack = AfterAttack.Hold,
        bool autoSupply = true,
        int escorts = 0,
        bool reinforcement = false,
        bool camp = false,
        bool loadedOnly = true)
    {
        var total = 0;
        string? firstUnitId = null;
        foreach (var kv in formation)
        {
            if (kv.Value <= 0) continue;
            total += kv.Value;
            firstUnitId ??= kv.Key;
        }
        if (total <= 0 || firstUnitId is null)
            return new(Guid.Empty, false, "empty_formation", "Formation has no units.");

        return commands.Execute(actorId, new GameCommand(
            RequestId: Guid.NewGuid(),
            Kind: CommandKind.DispatchArmy,
            TargetId: sourceVillageId,
            Quantity: total,
            Enabled: autoSupply,
            X: Math.Clamp(destination.X, LogisticsWorld.MapMinimum, LogisticsWorld.MapMaximum),
            Y: Math.Clamp(destination.Y, LogisticsWorld.MapMinimum, LogisticsWorld.MapMaximum),
            UnitId: firstUnitId,
            Wagons: 0,
            Escorts: escorts,
            DestinationId: destinationId,
            Objective: objective,
            Formation: formation,
            AfterAttack: afterAttack,
            Reinforcement: reinforcement,
            OasisMode: oasisMode,
            Camp: camp,
            LoadedOnly: loadedOnly));
    }

    private CommandResult RawDispatchAndAttack(Guid sourceVillageId, IReadOnlyDictionary<string, int> formation, Position targetPos, Guid targetArmyId)
    {
        var dispatched = RawDispatchArmy(sourceVillageId, formation, targetPos);
        if (!dispatched.Accepted || dispatched.EntityId is not { } armyId) return dispatched;
        var attack = RawAttackArmy(armyId, targetArmyId);
        return attack with { EntityId = armyId };
    }

    private CommandResult RawDispatchAndIntercept(Guid sourceVillageId, IReadOnlyDictionary<string, int> formation, Position convoyPos, Guid convoyId)
    {
        var dispatched = RawDispatchArmy(sourceVillageId, formation, convoyPos);
        if (!dispatched.Accepted || dispatched.EntityId is not { } armyId) return dispatched;
        var intercept = RawInterceptConvoy(armyId, convoyId);
        return intercept with { EntityId = armyId };
    }

    private CommandResult RawDispatchAndScout(Guid sourceVillageId, Position homePos, IReadOnlyDictionary<string, int> scoutFormation, Guid targetId)
    {
        var dispatched = RawDispatchArmy(sourceVillageId, scoutFormation, homePos, autoSupply: false, escorts: 0);
        if (!dispatched.Accepted || dispatched.EntityId is not { } armyId) return dispatched;
        var scout = RawScout(armyId, targetId);
        return scout with { EntityId = armyId };
    }

    private CommandResult RawAttackArmy(Guid armyId, Guid targetArmyId, IReadOnlyDictionary<string, int>? formation = null) =>
        commands.Execute(actorId, new GameCommand(
            RequestId: Guid.NewGuid(),
            Kind: CommandKind.AttackArmy,
            TargetId: armyId,
            DestinationId: targetArmyId,
            Formation: formation));

    private CommandResult RawBeginSiege(Guid armyId, Guid targetVillageId, AttackObjective objective, AfterAttack afterAttack = AfterAttack.Hold, IReadOnlyDictionary<string, int>? formation = null) =>
        commands.Execute(actorId, new GameCommand(
            RequestId: Guid.NewGuid(),
            Kind: CommandKind.BeginSiege,
            TargetId: armyId,
            DestinationId: targetVillageId,
            Objective: objective,
            Formation: formation,
            AfterAttack: afterAttack));

    private CommandResult RawCaptureCastle(Guid armyId, IReadOnlyDictionary<string, int>? formation = null) =>
        commands.Execute(actorId, new GameCommand(
            RequestId: Guid.NewGuid(),
            Kind: CommandKind.CaptureCastle,
            TargetId: armyId,
            Formation: formation));

    private CommandResult RawOrderOasis(Guid armyId, Guid oasisId, OasisMode mode, AfterAttack afterAttack = AfterAttack.Hold, IReadOnlyDictionary<string, int>? formation = null)
    {
        var kind = mode switch
        {
            OasisMode.Burn => CommandKind.BurnOasis,
            OasisMode.Blockade => CommandKind.BesiegeOasis,
            _ => CommandKind.CaptureOasis
        };
        return commands.Execute(actorId, new GameCommand(
            RequestId: Guid.NewGuid(),
            Kind: kind,
            TargetId: armyId,
            DestinationId: oasisId,
            Formation: formation,
            AfterAttack: afterAttack,
            OasisMode: mode));
    }

    private CommandResult RawInterceptConvoy(Guid armyId, Guid convoyId, IReadOnlyDictionary<string, int>? formation = null) =>
        commands.Execute(actorId, new GameCommand(
            RequestId: Guid.NewGuid(),
            Kind: CommandKind.InterceptConvoy,
            TargetId: armyId,
            DestinationId: convoyId,
            Formation: formation));

    private CommandResult RawReinforce(Guid armyId, Guid siteId, IReadOnlyDictionary<string, int>? formation = null) =>
        commands.Execute(actorId, new GameCommand(
            RequestId: Guid.NewGuid(),
            Kind: CommandKind.Reinforce,
            TargetId: armyId,
            DestinationId: siteId,
            Formation: formation));

    private CommandResult RawCampArmy(Guid armyId, Position site, bool loadedOnly = true, IReadOnlyDictionary<string, int>? formation = null) =>
        commands.Execute(actorId, new GameCommand(
            RequestId: Guid.NewGuid(),
            Kind: CommandKind.CampArmy,
            TargetId: armyId,
            X: Math.Clamp(site.X, LogisticsWorld.MapMinimum, LogisticsWorld.MapMaximum),
            Y: Math.Clamp(site.Y, LogisticsWorld.MapMinimum, LogisticsWorld.MapMaximum),
            Formation: formation,
            LoadedOnly: loadedOnly));

    private CommandResult RawMoveArmy(Guid armyId, Position destination, IReadOnlyDictionary<string, int>? formation = null) =>
        commands.Execute(actorId, new GameCommand(
            RequestId: Guid.NewGuid(),
            Kind: CommandKind.MoveArmy,
            TargetId: armyId,
            X: Math.Clamp(destination.X, LogisticsWorld.MapMinimum, LogisticsWorld.MapMaximum),
            Y: Math.Clamp(destination.Y, LogisticsWorld.MapMinimum, LogisticsWorld.MapMaximum),
            Formation: formation));

    private CommandResult RawRecallArmy(Guid armyId) =>
        commands.Execute(actorId, new GameCommand(
            RequestId: Guid.NewGuid(),
            Kind: CommandKind.RecallArmy,
            TargetId: armyId));

    private CommandResult RawScout(Guid armyId, Guid targetId) =>
        commands.Execute(actorId, new GameCommand(
            RequestId: Guid.NewGuid(),
            Kind: CommandKind.Scout,
            TargetId: armyId,
            DestinationId: targetId));

    private CommandResult RawMergeArmies(Guid primaryTargetId, Guid[] targetIds) =>
        commands.Execute(actorId, new GameCommand(
            RequestId: Guid.NewGuid(),
            Kind: CommandKind.MergeArmies,
            TargetId: primaryTargetId,
            TargetIds: targetIds));
}
