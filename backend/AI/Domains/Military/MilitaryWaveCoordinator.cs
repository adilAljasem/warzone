using Warzone;
using Warzone.AI.Adapters;
using Warzone.AI.Core;
using Warzone.AI.Profiles;
using Warzone.AI.Spatial;

namespace Warzone.AI.Domains;

/// <summary>
/// Phase 0 Multi-Army & Multi-Village Coordinated Wave Planner.
/// Finds high-value targets that no single army/village can beat solo, checks combined
/// uncommitted multi-army + multi-village combat confidence, and launches a coordinated wave
/// strictly through ArmyCommandGate (respecting CanDraftIntoWave commit locks & anti-sally-out).
/// </summary>
internal sealed class MilitaryWaveCoordinator
{
    private readonly List<Army> waveArmyBuffer = [];
    private readonly List<(VillageEconomy Village, PlannedFormation Plan)> waveVillageBuffer = [];

    public int TryExecuteCoordinatedWave(
        double elapsed,
        in DifficultyProfile diffProfile,
        in BotPersonalityProfile persProfile,
        IWorldReadContext world,
        WorldIntelCache cache,
        BotBlackboard blackboard,
        List<VillageEconomy> ownVillages,
        List<Army> ownArmies,
        List<Army> availableArmies,
        List<MilitaryTask> tasks,
        Dictionary<Guid, int> reservedTargetCounts,
        ArmyCommandGate gate,
        int maxFieldArmies,
        int maxTotalArmies,
        ref int activeFieldCount,
        ref int dispatchesDone)
    {
        var difficulty = diffProfile.Difficulty;
        var archetypeConfDelta = persProfile.Archetype switch
        {
            BotArchetype.Conqueror or BotArchetype.Raider => -0.03,
            BotArchetype.Fortress => 0.04,
            _ => 0.0
        };
        var lastVillageBesieged = ownVillages.Count <= 1 && ownVillages[0].Besieged;
        var allowNormalWave = elapsed >= blackboard.NextWaveLaunchAt;

        MilitaryTask? bestWaveTask = null;
        var bestWaveScore = 0.0;
        var bestHasSpecialistArmy = false;

        for (var t = 0; t < tasks.Count; t++)
        {
            var task = tasks[t];
            if (task.ExpectedDefense.TotalFighters <= 0) continue;
            if (!task.IsEmergency && !allowNormalWave) continue;
            if (task.Kind is not (MilitaryTaskKind.SiegeVillage or MilitaryTaskKind.RaidVillage or MilitaryTaskKind.AttackArmy
                or MilitaryTaskKind.DefendHome or MilitaryTaskKind.ReinforceAlly or MilitaryTaskKind.CastleContest))
                continue;
            if (task.TargetId is { } checkTid && reservedTargetCounts.GetValueOrDefault(checkTid) >= Math.Max(2, task.MaxAssignedArmies))
                continue;

            var desperateLastStand = lastVillageBesieged && task.Kind == MilitaryTaskKind.DefendHome;
            var minConf = desperateLastStand ? 0.0
                : task.IsEmergency ? 0.45
                : task.Kind == MilitaryTaskKind.CastleContest ? 0.50
                : Math.Clamp(diffProfile.MinOffensiveWinConfidence + archetypeConfDelta, 0.46, 0.68);

            if (!desperateLastStand && task.AlliedBattleSupport.TotalFighters > 0
                && CombatEstimator.EstimateBattle(task.AlliedBattleSupport, task.ExpectedDefense, task.WallMultiplier, task.IsSiege).WinConfidence >= minConf)
                continue;

            var soloCanWin = false;
            var combined = task.AlliedBattleSupport;
            var contributors = 0;
            var needGov = task.Kind == MilitaryTaskKind.SiegeVillage && task.AttackObjective == AttackObjective.Conquest;
            var needCat = task.Kind == MilitaryTaskKind.SiegeVillage && task.AttackObjective == AttackObjective.Raze;
            var hasSpecialist = !needGov && !needCat;

            var taskSupport = task.AlliedBattleSupport;
            for (var i = 0; i < availableArmies.Count; i++)
            {
                var army = availableArmies[i];
                if (!gate.CanDraftIntoWave(army, task)) continue;
                var p = cache.GetOrComputeArmyProfile(army, world);
                if (p.TotalFighters < (desperateLastStand ? 10 : 15) || p.ScoutCount >= p.TotalFighters) continue;
                if (LogisticsWorld.Distance(army.Position, task.Position) > 3400.0) continue;

                var soloEff = taskSupport.TotalFighters > 0 ? CombatEstimator.Combine(in p, in taskSupport) : p;
                if (!desperateLastStand && CombatEstimator.EstimateBattle(soloEff, task.ExpectedDefense, task.WallMultiplier, task.IsSiege).WinConfidence >= minConf)
                { soloCanWin = true; break; }

                combined = CombatEstimator.Combine(in combined, in p);
                contributors++;
                if (needGov && p.GovernorCount > 0) hasSpecialist = true;
                if (needCat && p.CatapultCount > 0) hasSpecialist = true;
            }
            if (soloCanWin) continue;

            var spareFieldSlots = Math.Max(0, Math.Min(maxFieldArmies - activeFieldCount, maxTotalArmies - (ownArmies.Count + dispatchesDone)));
            var villageContributors = 0;
            for (var v = 0; v < ownVillages.Count && villageContributors < spareFieldSlots; v++)
            {
                var city = ownVillages[v];
                if (city.Besieged || city.Relocating || gate.IsVillageDispatched(city.Village.Id)) continue;
                // Preserve DefendHome sally-out guard: threatened village itself never sallies out into an open-field wave!
                if (task.Kind == MilitaryTaskKind.DefendHome && task.SecondaryTargetId == city.Village.Id) continue;

                var gp = cache.GetVillageGarrisonProfile(city.Village.Id);
                var fighters = gp.TotalFighters - gp.ScoutCount;
                var reserve = persProfile.HomeReserve(fighters, task.IsEmergency);
                var usable = Math.Min(Math.Max(0, fighters - reserve), (int)(fighters * 0.78));
                if (usable < 18) continue;

                var scaled = ForceProfile.Scale(in gp, Math.Clamp(usable / (double)Math.Max(1, gp.TotalFighters), 0.0, 0.85));
                var soloEff = taskSupport.TotalFighters > 0 ? CombatEstimator.Combine(in scaled, in taskSupport) : scaled;
                if (!desperateLastStand && CombatEstimator.EstimateBattle(soloEff, task.ExpectedDefense, task.WallMultiplier, task.IsSiege).WinConfidence >= minConf)
                { soloCanWin = true; break; }

                combined = CombatEstimator.Combine(in combined, in scaled);
                contributors++;
                villageContributors++;
                if (needGov && gp.GovernorCount > 0) hasSpecialist = true;
                if (needCat && gp.CatapultCount > 0) hasSpecialist = true;
            }

            if (soloCanWin || contributors < 2 || !hasSpecialist) continue;

            var waveEst = CombatEstimator.EstimateBattle(combined, task.ExpectedDefense, task.WallMultiplier, task.IsSiege);
            if (waveEst.WinConfidence < minConf) continue;

            var score = task.BasePriority * (0.55 + waveEst.WinConfidence * 0.45) + (task.IsEmergency ? 0.30 : 0.0);
            if (score > bestWaveScore)
            {
                bestWaveScore = score;
                bestWaveTask = task;
                bestHasSpecialistArmy = hasSpecialist;
            }
        }

        if (bestWaveTask is not { } waveTask || !bestHasSpecialistArmy) return 0;

        waveArmyBuffer.Clear();
        waveVillageBuffer.Clear();
        var waveLastStand = lastVillageBesieged && waveTask.Kind == MilitaryTaskKind.DefendHome;
        var waveNeedGov = waveTask.Kind == MilitaryTaskKind.SiegeVillage && waveTask.AttackObjective == AttackObjective.Conquest;
        var waveNeedCat = waveTask.Kind == MilitaryTaskKind.SiegeVillage && waveTask.AttackObjective == AttackObjective.Raze;

        for (var i = 0; i < availableArmies.Count; i++)
        {
            var army = availableArmies[i];
            if (!gate.CanDraftIntoWave(army, waveTask)) continue;
            var p = cache.GetOrComputeArmyProfile(army, world);
            if (p.TotalFighters < (waveLastStand ? 10 : 15) || p.ScoutCount >= p.TotalFighters) continue;
            if (LogisticsWorld.Distance(army.Position, waveTask.Position) > 3400.0) continue;
            waveArmyBuffer.Add(army);
        }

        var maxWaveDispatches = Math.Max(0, Math.Min(maxFieldArmies - activeFieldCount, maxTotalArmies - (ownArmies.Count + dispatchesDone)));
        for (var v = 0; v < ownVillages.Count && waveVillageBuffer.Count < maxWaveDispatches; v++)
        {
            var city = ownVillages[v];
            if (city.Besieged || city.Relocating || gate.IsVillageDispatched(city.Village.Id)) continue;
            if (waveTask.Kind == MilitaryTaskKind.DefendHome && waveTask.SecondaryTargetId == city.Village.Id) continue;

            var gp = cache.GetVillageGarrisonProfile(city.Village.Id);
            var fighters = gp.TotalFighters - gp.ScoutCount;
            var reserve = persProfile.HomeReserve(fighters, waveTask.IsEmergency);
            var maxF = Math.Max(18, (int)(fighters * 0.88));
            if (fighters - reserve < 18) continue;

            var purpose = waveTask.PreferredPurpose;
            var planned = FormationPlanner.PlanFormation(city, waveTask.Position, purpose, maxF, 18, reserve, difficulty, persProfile.Tactics);
            if (planned is null && purpose is FormationPurpose.Conquest or FormationPurpose.Raze or FormationPurpose.FastRaid)
                planned = FormationPlanner.PlanFormation(city, waveTask.Position, FormationPurpose.OasisCapture, maxF, 18, reserve, difficulty, persProfile.Tactics);
            if (planned is not null && waveTask.CanArriveInTime(city.Village.Position, planned.Profile.MinSpeed, world.RemainingSeconds))
                waveVillageBuffer.Add((city, planned));
        }

        if (waveArmyBuffer.Count + waveVillageBuffer.Count < 2) return 0;

        var actualCombined = waveTask.AlliedBattleSupport;
        for (var i = 0; i < waveArmyBuffer.Count; i++)
        {
            var ap = cache.GetOrComputeArmyProfile(waveArmyBuffer[i], world);
            actualCombined = CombatEstimator.Combine(in actualCombined, in ap);
        }
        for (var i = 0; i < waveVillageBuffer.Count; i++)
            actualCombined = CombatEstimator.Combine(in actualCombined, waveVillageBuffer[i].Plan.Profile);

        var requiredConf = waveLastStand ? 0.0
            : waveTask.IsEmergency ? 0.45
            : waveTask.Kind == MilitaryTaskKind.CastleContest ? 0.50
            : Math.Clamp(diffProfile.MinOffensiveWinConfidence + archetypeConfDelta, 0.46, 0.68);
        if (CombatEstimator.EstimateBattle(actualCombined, waveTask.ExpectedDefense, waveTask.WallMultiplier, waveTask.IsSiege).WinConfidence < requiredConf)
            return 0;

        var launched = 0;

        bool IsSpecialistArmy(Army a)
        {
            var p = cache.GetOrComputeArmyProfile(a, world);
            return (waveNeedGov && p.GovernorCount > 0) || (waveNeedCat && p.CatapultCount > 0);
        }
        bool IsSpecialistPlan(PlannedFormation pf) =>
            (waveNeedGov && pf.Profile.GovernorCount > 0) || (waveNeedCat && pf.Profile.CatapultCount > 0);

        for (var pass = 0; pass < 2; pass++)
        {
            var wantSpec = pass == 0;
            for (var i = 0; i < waveArmyBuffer.Count; i++)
            {
                var army = waveArmyBuffer[i];
                if (gate.IsHandled(army.Id)) continue;
                var isSpec = IsSpecialistArmy(army);
                if (isSpec != wantSpec) continue;

                var execTask = waveTask;
                if (waveTask.Kind == MilitaryTaskKind.SiegeVillage && !isSpec && launched == 0)
                    execTask = waveTask with { Kind = MilitaryTaskKind.RaidVillage, AttackObjective = AttackObjective.Raid };

                if (gate.TryExecuteTask(army, execTask, difficulty, bestWaveScore, commitSeconds: 15.0, missionTagOverride: "Wave"))
                {
                    launched++;
                    if (waveTask.TargetId is { } tid)
                        reservedTargetCounts[tid] = reservedTargetCounts.GetValueOrDefault(tid) + 1;
                }
            }

            for (var i = 0; i < waveVillageBuffer.Count; i++)
            {
                var (city, planned) = waveVillageBuffer[i];
                if (gate.IsVillageDispatched(city.Village.Id)) continue;
                var isSpec = IsSpecialistPlan(planned);
                if (isSpec != wantSpec) continue;

                var execTask = waveTask;
                if (waveTask.Kind == MilitaryTaskKind.SiegeVillage && !isSpec && launched == 0)
                    execTask = waveTask with { Kind = MilitaryTaskKind.RaidVillage, AttackObjective = AttackObjective.Raid };

                var res = gate.TryDispatchVillageTask(city, execTask, planned, difficulty, bestWaveScore, commitSeconds: 15.0, missionTagOverride: "Wave");
                if (res.Accepted)
                {
                    dispatchesDone++;
                    activeFieldCount++;
                    launched++;
                    if (waveTask.TargetId is { } tid)
                        reservedTargetCounts[tid] = reservedTargetCounts.GetValueOrDefault(tid) + 1;
                }
            }
        }

        if (launched > 0 && waveTask.Kind is MilitaryTaskKind.RaidVillage or MilitaryTaskKind.SiegeVillage)
            blackboard.LastVillageAttackAt = elapsed;
        if (launched >= 2)
            blackboard.NextWaveLaunchAt = elapsed + 10.0;

        return launched;
    }
}
