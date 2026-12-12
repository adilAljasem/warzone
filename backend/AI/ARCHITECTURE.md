# Warzone Bot AI Architecture & Permanent Invariants (`backend/AI`)

Any future change or new module added to `backend/AI/` **MUST** preserve the 4 permanent architectural invariants below. These invariants are enforced simultaneously at **compile time**, by the **static source scanner**, and by the **live match invariant watchdog** in `tests/AiCoreChecks.cs` (`dotnet run --project tests/Warzone.Tests.csproj -- --ai`).

---

## Rule 1: Single Command Authority (`ArmyCommandGate` + Typed `BotCommandDispatcher`)
- **ALL** army movement, combat, dispatch, siege, capture, oasis, intercept, camp, scout, detach, merge, and recall commands **MUST** go exclusively through `Warzone.AI.Core.ArmyCommandGate`.
- `BotCommandDispatcher` is restricted strictly to typed non-army economy and diplomacy methods (`Upgrade`, `Train`, `SetAutoQueue`, `SwapMarket`, `DisbandTroops`, `SetOasisTransport`, `CollectOasis`, `UpgradeOasis`, `PostMarketOffer`, `CancelMarketOffer`, `AcceptMarketOffer`, `SendResources`, `RespondAlliance`, `ProposeAlliance`, `BreakAlliance`) and exposes **NO** raw `Execute(GameCommand)` escape hatch.
- **NO** file in `backend/AI/Domains/` may reference `IGameCommands`, `context.Commands`, or `CommandKind.*` directly, and `BotTurnContext` intentionally excludes raw `LogisticsWorld` and `GameRoom` references.
- **Never** emit raw `CommandKind.DispatchArmy`, `AttackArmy`, `BeginSiege`, `CaptureCastle`, `CaptureOasis`, `BurnOasis`, `BesiegeOasis`, `InterceptConvoy`, `Reinforce`, `CampArmy`, `MoveArmy`, `RecallArmy`, `Scout`, or `MergeArmies` outside `ArmyCommandGate.cs`.
- `ArmyCommandGate` centrally guarantees:
  1. Unified per-turn army ownership (`IsHandled` / `IsVillageDispatched`) so no two modules issue conflicting orders in the same turn.
  2. Locked Crown Keep holder protection (`IsLockedCastleHolder`).
  3. Centralized `MinCommitUntil` commit locks and same-target anti-thrashing (`EvaluateReassignment`, `CanDraftIntoWave`).
  4. Engine freeze prevention: `TrySafeRecallHome` and `TryMergeIntoVillage` **hard-block** recalling or merging into a `Besieged`, `Ruined`, `Relocating`, or lost village.
  5. Automatic `BotBlackboard` assignment, timer cleanup, and telemetry counter updates.

---

## Rule 2: Soft Priority Scaling (No Hard Binary Category Deletion)
- Never suppress or delete entire candidate mission categories with binary cutoffs (e.g. `if (!crisis) GenerateOtherTasks()`), because if the remaining top task is saturated or unviable, armies will starve of fallback options and freeze.
- Always generate the full candidate task pool in `MilitaryTaskGenerator.GenerateAll` and apply **soft priority multipliers** (`ApplyStrategicPriorityScaling`, `regroupScale`) so emergencies dominate the top of the queue while fallback tasks stay available.
- Reserve hard vetoes **strictly** for true safety, physics, or game-rule invariants:
  - Fair Fog-of-War,
  - Locked Crown Keep holder,
  - Anti-Sally-Out garrison discipline (keep threatened village garrison behind walls unless open-field win confidence `>= 0.85`),
  - Uncatchable moving convoys (`CanCatchMovingTarget`),
  - Besieged/ruined home `RecallArmy` / village-merge veto,
  - Specialist prerequisites (`Governor` for Conquest, `Catapult` for Raze).

---

## Rule 3: Modularity & Zero-Allocation Fair Hot Paths
- Keep domain modules focused and small:
  - `MilitaryBrain.cs` (`<= 300` lines): thin orchestrator facade.
  - `Domains/Military/MilitaryTask.cs`: task record & shared geometry/combat helpers.
  - `Domains/Military/ArmyLifecycleController.cs`: inventory, pruning, reservation counting, blockade release, idle recycling.
  - `Domains/Military/MilitaryTaskGenerator.cs`: fair Fog-of-War candidate generation + soft priority scaling.
  - `Domains/Military/MilitaryWaveCoordinator.cs`: Phase 0 multi-army + multi-village coordinated waves.
  - `Domains/Military/MilitaryTaskAssigner.cs`: Phase A field army assignment + Phase B village dispatch.
- No single file in `backend/AI/` may exceed **1,500 lines**.
- **Zero** `Snapshot()` calls and **zero** `using System.Linq;` anywhere in `backend/AI/`.
- **100% Fair Fog-of-War:** `.RawGarrison` is strictly restricted to the audited own-village whitelist (`EconomyBrain`, `FormationPlanner`, `ArmyMicroController`, `MilitaryTaskGenerator`, `CombatEstimator`, `WorldIntelCache`) and must NEVER be read on unscouted enemy villages.

---

## Rule 4: Mandatory Verification Gate (Static Scanner + Live Match Watchdog)
Before merging or finishing ANY edit to `backend/AI/`, run:

```powershell
dotnet build backend\Warzone.csproj
dotnet run --project tests\Warzone.Tests.csproj -- --ai
```

`--ai` executes:
1. **Static Architecture Scanner** (`CheckAiArchitectureInvariants`) — verifies Rules 1, 2, and 3 across every `.cs` file in `backend/AI/`.
2. **`ArmyCommandGate` Contract Tests** (`CheckArmyCommandGateContract`) — verifies besieged-home recall/merge vetoes, commit locks, and single-order-per-turn enforcement.
3. **Live Match Invariant Watchdog** (`CheckLiveMatchInvariants`) — simulates full 8-bot FFA (with Crown Keep) and 4v4 Team War matches and asserts zero frozen armies, zero target thrashing, zero besieged-return deadlocks, and active Crown Keep counterplay.
