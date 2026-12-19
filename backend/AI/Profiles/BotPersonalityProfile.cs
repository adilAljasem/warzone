using Warzone;

namespace Warzone.AI.Profiles;

/// <summary>
/// Six distinct behavioral archetypes mapped deterministically from the 3 lobby personalities
/// (Aggressive -> Raider/Conqueror, Economic -> Boomer/Merchant, Defensive -> Fortress/Opportunist)
/// so every bot in a match plays with recognizable individual character without changing Lobby UI.
/// </summary>
internal enum BotArchetype
{
    Raider,
    Conqueror,
    Boomer,
    Merchant,
    Fortress,
    Opportunist
}

internal readonly record struct BotPersonalityProfile(
    BotPersonality BasePersonality,
    BotArchetype Archetype,
    double EconomyBias,
    double MilitaryBias,
    double OasisBias,
    double SiegeBias,
    double RaidBias,
    double DefenseBias,
    int MaxAlliances,
    double DiplomacyTrust,
    double BetrayalWillingness,
    double GrudgeSensitivity)
{
    internal BotTactics? Tactics { get; init; }

    internal int HomeReserve(int fighters, bool emergency)
    {
        if (emergency) return 0;
        var minimum = Archetype switch
        {
            BotArchetype.Fortress => 14,
            BotArchetype.Merchant or BotArchetype.Boomer or BotArchetype.Opportunist => 8,
            _ => 4
        };
        return Math.Max(minimum, (int)Math.Ceiling(fighters * (Tactics?.ReserveShare ?? 0)));
    }

    public static BotPersonalityProfile Resolve(Guid playerId, BotPersonality personality)
    {
        var bit = Math.Abs(HashCode.Combine(playerId, 0x41524348)) & 1;
        var archetype = personality switch
        {
            BotPersonality.Aggressive => bit == 0 ? BotArchetype.Raider : BotArchetype.Conqueror,
            BotPersonality.Economic => bit == 0 ? BotArchetype.Boomer : BotArchetype.Merchant,
            _ => bit == 0 ? BotArchetype.Fortress : BotArchetype.Opportunist
        };

        return archetype switch
        {
            BotArchetype.Raider => new(personality, archetype,
                EconomyBias: -0.06, MilitaryBias: 0.12, OasisBias: 0.04, SiegeBias: 0.06, RaidBias: 0.20, DefenseBias: -0.08,
                MaxAlliances: 1, DiplomacyTrust: 0.42, BetrayalWillingness: 0.60, GrudgeSensitivity: 1.35),

            BotArchetype.Conqueror => new(personality, archetype,
                EconomyBias: 0.0, MilitaryBias: 0.14, OasisBias: 0.02, SiegeBias: 0.20, RaidBias: 0.08, DefenseBias: -0.04,
                MaxAlliances: 1, DiplomacyTrust: 0.45, BetrayalWillingness: 0.55, GrudgeSensitivity: 1.25),

            BotArchetype.Boomer => new(personality, archetype,
                EconomyBias: 0.16, MilitaryBias: -0.04, OasisBias: 0.14, SiegeBias: 0.02, RaidBias: -0.04, DefenseBias: 0.04,
                MaxAlliances: 2, DiplomacyTrust: 0.68, BetrayalWillingness: 0.25, GrudgeSensitivity: 0.90),

            BotArchetype.Merchant => new(personality, archetype,
                EconomyBias: 0.14, MilitaryBias: -0.02, OasisBias: 0.18, SiegeBias: -0.02, RaidBias: 0.0, DefenseBias: 0.06,
                MaxAlliances: 2, DiplomacyTrust: 0.75, BetrayalWillingness: 0.20, GrudgeSensitivity: 0.85),

            BotArchetype.Fortress => new(personality, archetype,
                EconomyBias: 0.06, MilitaryBias: 0.02, OasisBias: 0.04, SiegeBias: -0.06, RaidBias: -0.08, DefenseBias: 0.22,
                MaxAlliances: 2, DiplomacyTrust: 0.65, BetrayalWillingness: 0.15, GrudgeSensitivity: 1.15),

            _ => new(personality, BotArchetype.Opportunist,
                EconomyBias: 0.04, MilitaryBias: 0.06, OasisBias: 0.08, SiegeBias: 0.10, RaidBias: 0.12, DefenseBias: 0.08,
                MaxAlliances: 2, DiplomacyTrust: 0.52, BetrayalWillingness: 0.72, GrudgeSensitivity: 1.10)
        };
    }
}
