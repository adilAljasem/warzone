---
trigger: glob
globs: backend/AI/**/*.cs
---

# Mandatory AI Architecture Gate (`backend/AI`)

When creating or modifying ANY file under `backend/AI/`, you MUST obey all 4 permanent architectural rules documented in `backend/AI/ARCHITECTURE.md`:

1. **Single Command Authority (`ArmyCommandGate` + Typed `BotCommandDispatcher`):**
   - Route ALL army movement, combat, dispatch, siege, capture, oasis, intercept, camp, scout, detach, merge, and recall orders exclusively through `Warzone.AI.Core.ArmyCommandGate`.
   - Route ALL economy and diplomacy commands exclusively through typed methods on `BotCommandDispatcher` (never expose raw `Execute(GameCommand)`).
   - NEVER reference `IGameCommands`, `context.Commands`, or `CommandKind.*` inside `backend/AI/Domains/`, and NEVER emit army `CommandKind.*` values outside `ArmyCommandGate.cs`.
2. **Soft Priority Scaling (No Binary Category Deletion):**
   - Never delete entire candidate task categories with binary cutoffs (`if (!crisis) ...`). Generate the full candidate pool and apply soft priority scaling multipliers so armies always have valid fallback tasks.
   - Keep hard vetoes strictly for true safety/physics/rule invariants (Fair Fog-of-War, Locked Castle Holder, Anti-Sally-Out behind walls, uncatchable convoys, besieged-home recall/merge veto, specialist prerequisites).
3. **Fair Fog-of-War, Zero-Allocation Hot Paths & Modularity:**
   - Zero `Snapshot()` calls and zero `using System.Linq;` anywhere in `backend/AI/`.
   - Never read `.RawGarrison` or hidden `Guarding` armies of unscouted enemy villages/oases.
   - Keep `MilitaryBrain.cs <= 300` lines (thin orchestrator) and every file in `backend/AI/ <= 1500` lines.
4. **Always Run the Permanent AI Gate Before Finishing:**
   - Run `dotnet run --project tests\Warzone.Tests.csproj -- --ai` and verify 0 failures across the Static Architecture Scanner, `ArmyCommandGate` contract tests, regression suite, and Live Match Invariant Watchdog.
