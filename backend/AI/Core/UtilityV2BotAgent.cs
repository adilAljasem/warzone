using Warzone;
using Warzone.AI.Adapters;
using Warzone.AI.Domains;
using Warzone.AI.Profiles;

namespace Warzone.AI.Core;

/// <summary>
/// Full UtilityV2 AI agent:
/// Episodic Memory -> StrategicDirector -> EconomyBrain (Counter-Comp & Profiles) ->
/// Geopolitical DiplomacyBrain -> ArmyMicroController -> Modular Fair Fog-of-War MilitaryBrain.
/// All army commands are strictly gated through the single ArmyCommandGate instance.
/// Zero legacy delegation, zero Snapshot() calls, 100% fair on all difficulties.
/// </summary>
internal sealed class UtilityV2BotAgent(TribalWeights weights = default, HashSet<Guid>? challengers = null, TribalWeights candidate = default) : IBotAgent
{
    private readonly StrategicDirector strategicDirector = new();
    private readonly EconomyBrain economyBrain = new();
    private readonly DiplomacyBrain diplomacyBrain = new();
    private readonly ArmyCommandGate armyGate = new();
    private readonly ArmyMicroController microController = new();
    private readonly MilitaryBrain militaryBrain = new();

    public void Act(in BotTurnContext context)
    {
        var player = context.Player;
        var diff = context.Difficulty;
        var cache = context.IntelCache;
        var blackboard = context.Blackboard;
        var dispatcher = new BotCommandDispatcher(context.Commands);

        // 0. Resolve deterministic skill, personality sub-archetype, and tribe doctrine profiles
        var diffProfile = DifficultyProfile.For(diff);
        var persProfile = BotPersonalityProfile.Resolve(player.Id, player.Personality ?? BotPersonality.Economic);
        if (diff != BotDifficulty.Easy)
            persProfile = (challengers?.Contains(player.Id) == true ? candidate : weights).For(player.Tribe).Apply(persProfile);
        var tribeProfile = TribeStrategyProfile.For(player.Tribe);

        // 1. Update fair per-bot episodic memory (grudges, observed enemy unit mix, danger zones)
        blackboard.Memory.Update(player.Id, context.ReadContext, cache, in persProfile);

        // 2. Macro Strategic Stance & Weights (re-evaluated every 3.5s or immediately on home siege/threat)
        var plan = strategicDirector.Evaluate(in context, cache, blackboard, in persProfile);

        // 3. Utility EconomyBrain steered by StrategicPlan, Counter-Composition, and Profiles (Zero-Allocation)
        var counterHint = blackboard.Memory.GetCounterHint(player.Id, context.ReadContext);
        economyBrain.Act(in context, cache, blackboard, in plan, in diffProfile, in persProfile, in counterHint, dispatcher);

        // 4. Geopolitical Utility DiplomacyBrain (fair coalitions, grudge rejection, realistic pauses, power-aware endgame betrayal)
        diplomacyBrain.Act(in context, cache, blackboard, in persProfile, in diffProfile, dispatcher);

        // 5. Initialize the single per-turn ArmyCommandGate shared by Micro and MilitaryBrain
        armyGate.BeginTurn(player.Id, context.ReadContext, blackboard, context.Commands);

        // 6. Fast per-army tactical micro (retreat to save wounded, unblock stuck returners, kiting, detach, merge, Mongol relocation)
        microController.Act(in context, cache, blackboard, in plan, in diffProfile, in tribeProfile, armyGate, persProfile.Tactics?.RetreatBias ?? 0.0);

        // 7. Modular Multi-front Fair Fog-of-War Utility MilitaryBrain
        if (diff == BotDifficulty.Hard || context.ElapsedSeconds > 8 || plan.Stance == StrategicStance.Defend || context.ReadContext.Battles.Count > 0)
            militaryBrain.Act(in context, cache, blackboard, in plan, in diffProfile, in persProfile, in tribeProfile, armyGate);
    }
}
