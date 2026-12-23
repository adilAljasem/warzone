using System.Text.Json;
using Warzone.AI.Adapters;
using Warzone.AI.Core;

namespace Warzone;

public enum RoomStatus { Lobby, Running, Finished, Faulted }
public enum BotPersonality { Aggressive, Economic, Defensive }
public enum BotDifficulty { Easy, Normal, Hard, Mixed }
public sealed record RoomSettings(int Capacity = 8, int DurationMinutes = 60, int ShieldMinutes = 5,
    double ResourceSpeed = 1, int BotCount = 7, BotDifficulty BotDifficulty = BotDifficulty.Normal, int CastleUnlockMinutes = 45)
{
    public void Validate(bool allowBotOnly = false)
    {
        var maxBots = allowBotOnly ? Capacity : Capacity - 1;
        if (Capacity is < 8 or > 16 || DurationMinutes is < 30 or > 999 || CastleUnlockMinutes is < 1 or > 999
            || ShieldMinutes is not (0 or 5 or 10) || !double.IsFinite(ResourceSpeed) || ResourceSpeed is < .5 or > 5
            || BotCount < 0 || BotCount > maxBots || !Enum.IsDefined(BotDifficulty))
            throw new GameRuleException("settings", "Invalid room settings: capacity 8-16, duration 30-999, castle unlock 1-999, shield 0/5/10, speed 0.5-5.");
    }
}

public sealed record PlayerSnapshot(Guid Id, string Name, TribeType Tribe, bool IsBot, BotPersonality? Personality,
    bool Ready, bool Online, Guid? VillageId, Position? Position, int? Level, string FlagColor, int Team = 0, bool RandomTribe = false, int? SpawnSlot = null, int? EffectiveSpawnSlot = null, string? AiStance = null);
public sealed record SpectatorSnapshot(Guid Id, string Name);
public sealed record RoomSummary(string Id, string Name, RoomStatus Status, int Humans, int Bots, int Capacity, int Spectators = 0, double SpeedMultiplier = 1, bool IsBotOnly = false, bool MaskBots = false, bool IsAmbient = false);
public sealed record RoomSnapshot(string Id, string Name, Guid HostId, Guid You, long Revision, RoomStatus Status,
    RoomSettings Settings, double ElapsedSeconds, double RemainingSeconds, double ShieldRemainingSeconds,
    string Phase, string? EndReason, PlayerSnapshot[] Players, EconomySnapshot? Economy, WorldSnapshot? World, MatchResult? Result,
    ChatMessageSnapshot[] Chat, AllianceSnapshot[] Alliances, AllianceRequestSnapshot[] AllianceRequests,
    bool IsSpectator = false, SpectatorSnapshot[]? Spectators = null, double SpeedMultiplier = 1, bool MaskBots = false, bool IsQuickMatch = false);

public interface IGameCommands
{
    CommandResult Execute(Guid actorId, GameCommand command);
}

internal sealed class RoomPlayer(Guid id, string name, TribeType tribe, string flagColor, BotPersonality? personality = null, BotDifficulty? difficulty = null, int? spawnTieBreaker = null)
{
    public Guid Id { get; } = id;
    public string Name { get; } = name;
    public TribeType Tribe { get; set; } = tribe;
    public bool RandomTribe { get; set; }
    public int Team { get; set; } = 0;
    public int? SpawnSlot { get; set; }
    public int SpawnTieBreaker { get; } = spawnTieBreaker ?? Random.Shared.Next();
    public string FlagColor { get; set; } = flagColor;
    public BotPersonality? Personality { get; set; } = personality;
    public BotDifficulty? Difficulty { get; set; } = difficulty;
    public BotDifficulty EffectiveDifficulty(BotDifficulty roomDifficulty) =>
        Difficulty ?? (roomDifficulty == BotDifficulty.Mixed ? BotDifficulty.Normal : roomDifficulty);
    public bool IsBot => Personality.HasValue;
    public bool Ready { get; set; }
    public VillageEconomy? Economy { get; set; }
    public double NextBotAction { get; set; }
    public double NextSocialAction { get; set; }
    public Dictionary<Guid, double> PendingResponseAt { get; } = [];
    public Guid? SelectedVillageId { get; set; }
    public Dictionary<Guid, (string Fingerprint, CommandResult Result)> Receipts { get; } = [];
    public Queue<Guid> ReceiptOrder { get; } = [];
}

// Each room owns its own SyncRoot lock; GameServer runs separate rooms concurrently. No network calls occur inside it.
public sealed partial class GameRoom : IGameCommands
{
    internal readonly object SyncRoot = new();
    private static readonly string[] FlagPalette = ["#e11d48", "#2563eb", "#facc15", "#9333ea", "#06b6d4", "#f97316", "#f8fafc", "#18181b", "#ec4899", "#10b981", "#78350f", "#84cc16", "#1e3a8a", "#0f766e", "#f43f5e", "#d97706"];
    private readonly Dictionary<Guid, RoomPlayer> players = [];
    private readonly Dictionary<Guid, string> spectators = [];
    private int slotRotation = Random.Shared.Next(1024);
    private readonly BotOrchestrator botOrchestrator = new();
    private LogisticsWorld? world;
    private IWorldReadContext? worldReadContext;
    private string NextFlagColor(Random? rng = null)
    {
        var random = rng ?? Random.Shared;
        var unused = FlagPalette.Where(color => players.Values.All(player => player.FlagColor != color)).ToArray();
        return unused.Length > 0
            ? unused[random.Next(unused.Length)]
            : FlagPalette[random.Next(FlagPalette.Length)];
    }
    public string Id { get; } = Guid.NewGuid().ToString("N")[..10].ToUpperInvariant();
    public string Name { get; }
    public Guid HostId { get; private set; }
    public RoomSettings Settings { get; private set; }
    public RoomStatus Status { get; private set; }
    public double ElapsedSeconds { get; private set; }
    public long Revision { get; private set; }
    public string? EndReason { get; private set; }
    public MatchResult? Result { get; private set; }
    public DateTimeOffset LastOccupiedAt { get; internal set; }
    internal DateTimeOffset? FinishedAt { get; set; }
    internal bool FinalBroadcastSent { get; set; }
    public bool KeepAliveWhenEmpty { get; private set; }
    public bool MaskBots { get; private set; }
    public bool IsAmbient { get; private set; }
    public bool IsQuickMatch { get; }
    public double SpeedMultiplier { get; private set; } = 1;
    public IEnumerable<Guid> HumanIds => players.Values.Where(x => !x.IsBot).Select(x => x.Id);
    public IEnumerable<Guid> ViewerIds => HumanIds.Concat(spectators.Keys);
    public bool IsSpectator(Guid actor) => spectators.ContainsKey(actor);
    internal string? SpectatorName(Guid actor) => spectators.GetValueOrDefault(actor);
    public bool Contains(Guid playerId) => players.ContainsKey(playerId) || spectators.ContainsKey(playerId);
    public BotDifficulty? BotDifficultyFor(Guid playerId) => players.TryGetValue(playerId, out var p) && p.IsBot
        ? p.EffectiveDifficulty(Settings.BotDifficulty) : null;
    internal BotOrchestrator BotOrchestrator => botOrchestrator;
    internal LogisticsWorld? World => world;
    internal IWorldReadContext? WorldReadContext => worldReadContext;
    internal IReadOnlyDictionary<Guid, RoomPlayer> Players => players;

    public GameRoom(Guid hostId, string playerName, TribeType? tribe, string name, RoomSettings settings, DateTimeOffset now, HashSet<string>? reservedNames = null)
    {
        settings.Validate();
        Name = ValidateName(name);
        HostId = hostId;
        Settings = settings;
        LastOccupiedAt = now;
        Join(hostId, playerName, tribe);
        SyncBots(reservedNames);
    }

    // This preset never goes through the configurable lobby or the matchmaking queue.
    internal GameRoom(Guid hostId, string playerName, TribeType? tribe, DateTimeOffset now)
    {
        Name = "Sunmeadow Sprint";
        IsQuickMatch = true;
        Settings = new(Capacity: 4, DurationMinutes: 7, ShieldMinutes: 2, ResourceSpeed: 3,
            BotCount: 3, BotDifficulty: BotDifficulty.Easy, CastleUnlockMinutes: 2);
        LastOccupiedAt = now;
        Join(hostId, playerName, tribe);
        players[hostId].Ready = true;
        Start(hostId, _ => true);
    }

    private GameRoom(string name, RoomSettings settings, DateTimeOffset now, double speedMultiplier, bool isAmbient = false, bool maskBots = false, HashSet<string>? reservedNames = null, HashSet<Guid>? challengers = null, int trainingSeed = 0, bool trainingSwap = false, TribeType? focusTribe = null)
    {
        settings.Validate(allowBotOnly: true);
        if (settings.BotCount < 2) throw new GameRuleException("settings", "Bot-only rooms require at least 2 bots.");
        Name = ValidateName(name);
        HostId = Guid.Empty;
        Settings = settings;
        LastOccupiedAt = now;
        KeepAliveWhenEmpty = true;
        IsAmbient = isAmbient;
        MaskBots = maskBots;
        SpeedMultiplier = ClampSpeed(speedMultiplier);
        var rng = trainingSeed != 0 ? new Random(trainingSeed) : null;
        if (rng != null) slotRotation = rng.Next(1024);
        SyncBots(reservedNames, rng);
        if (challengers != null) AssignTrainingPairs(challengers, rng, trainingSwap, focusTribe);
        StartInternal(rng);
    }

    private GameRoom(string name, IReadOnlyList<(Guid Id, string Name, TribeType? Tribe)> humans, RoomSettings settings, DateTimeOffset now, HashSet<string>? reservedNames = null)
    {
        settings.Validate(allowBotOnly: humans.Count == 0);
        if (humans.Count == 0) throw new GameRuleException("minimum_players", "Matchmaking requires at least one player.");
        Name = ValidateName(name);
        HostId = humans[0].Id;
        Settings = settings;
        LastOccupiedAt = now;
        MaskBots = true;
        foreach (var (id, playerName, tribe) in humans)
        {
            Join(id, playerName, tribe);
            players[id].Ready = true;
        }
        SyncBots(reservedNames);
        StartInternal();
    }

    internal static GameRoom CreateTrainingMatch(HashSet<Guid> challengers, int seed, bool swap, TribeType? focusTribe, BotDifficulty difficulty, bool longGame = false) =>
        new("Training", longGame
            ? new RoomSettings(BotCount: 8, BotDifficulty: difficulty)
            : new RoomSettings(DurationMinutes: 30, BotCount: 8, ShieldMinutes: 0, CastleUnlockMinutes: 20, BotDifficulty: difficulty),
            DateTimeOffset.UtcNow, 1, challengers: challengers, trainingSeed: seed, trainingSwap: swap, focusTribe: focusTribe);

    private void AssignTrainingPairs(HashSet<Guid> challengers, Random? rng = null, bool swap = false, TribeType? focusTribe = null)
    {
        // Draw four tribe pairs per match. When focusTribe is set, dedicate two mirrored pairs to that tribe
        // alongside two random other tribes so single-tribe training gets 2x signal in a realistic multi-tribe game.
        var random = rng ?? Random.Shared;
        var allTribes = Enum.GetValues<TribeType>();
        TribeType[] pairTribes;
        if (focusTribe is { } focus)
        {
            var others = allTribes.Where(t => t != focus).ToArray();
            random.Shuffle(others);
            pairTribes = [focus, focus, others[0], others[1]];
            random.Shuffle(pairTribes);
        }
        else
        {
            random.Shuffle(allTribes);
            pairTribes = allTribes;
        }
        var bots = players.Values.ToArray();
        random.Shuffle(bots);
        for (int i = 0; i < bots.Length; i += 2)
        {
            var a = bots[i];
            var b = bots[i + 1];
            a.RandomTribe = b.RandomTribe = false;
            a.Tribe = b.Tribe = pairTribes[i / 2];
            b.Personality = a.Personality;
            challengers.Add(swap ? b.Id : a.Id);
        }
    }

    public static GameRoom CreateBotMatch(string name, RoomSettings settings, DateTimeOffset now, double speedMultiplier = 1, HashSet<string>? reservedNames = null)
        => new(name, settings, now, speedMultiplier, reservedNames: reservedNames);

    public static GameRoom CreateAmbientMatch(string name, RoomSettings settings, DateTimeOffset now, double speedMultiplier = 1, HashSet<string>? reservedNames = null)
        => new(name, settings, now, speedMultiplier, isAmbient: true, maskBots: true, reservedNames: reservedNames);

    public static GameRoom CreateMatchmakingMatch(string name, IReadOnlyList<(Guid Id, string Name, TribeType? Tribe)> humans, RoomSettings settings, DateTimeOffset now, HashSet<string>? reservedNames = null)
        => new(name, humans, settings, now, reservedNames);

    private static double ClampSpeed(double speed)
        => !double.IsFinite(speed) ? 1 : Math.Clamp(Math.Round(speed), 1, 20);

    private TribeType GetAvailableTribe()
    {
        var allTribes = Enum.GetValues<TribeType>();
        var taken = players.Values
            .Where(p => !p.IsBot || !p.RandomTribe)
            .Select(p => p.Tribe)
            .ToHashSet();

        var available = allTribes.Where(t => !taken.Contains(t)).ToArray();
        return available.Length > 0
            ? available[Random.Shared.Next(available.Length)]
            : allTribes[Random.Shared.Next(allTribes.Length)];
    }

    private void SyncBots(HashSet<string>? reservedNames = null, Random? rng = null)
    {
        var currentBots = players.Values.Where(x => x.IsBot).ToList();
        if (currentBots.Count < Settings.BotCount)
        {
            var usedNames = reservedNames is not null
                ? new HashSet<string>(reservedNames, StringComparer.OrdinalIgnoreCase)
                : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var existing in players.Values) usedNames.Add(existing.Name);

            var toAdd = Settings.BotCount - currentBots.Count;
            Span<byte> idBytes = stackalloc byte[16];
            for (var i = 0; i < toAdd; i++)
            {
                var botIndex = currentBots.Count + i + 1;
                Guid id;
                if (rng != null)
                {
                    rng.NextBytes(idBytes);
                    id = new Guid(idBytes);
                }
                else id = Guid.NewGuid();
                string botName;
                if (MaskBots)
                {
                    botName = BotNames.PickPlayerName(usedNames);
                    reservedNames?.Add(botName);
                }
                else
                {
                    var n = 1;
                    while (players.Values.Any(p => string.Equals(p.Name, $"Bot {n}", StringComparison.OrdinalIgnoreCase)))
                        n++;
                    botName = $"Bot {n}";
                }
                var personality = (BotPersonality)((botIndex - 1) % 3);
                var bot = new RoomPlayer(id, botName, (TribeType)((botIndex - 1) % 5), NextFlagColor(rng), personality, spawnTieBreaker: rng?.Next())
                {
                    Ready = true,
                    RandomTribe = true,
                    Team = 0
                };
                players.Add(id, bot);
            }
        }
        else if (currentBots.Count > Settings.BotCount)
        {
            var toRemove = currentBots.Count - Settings.BotCount;
            foreach (var bot in currentBots.TakeLast(toRemove))
                players.Remove(bot.Id);
        }
        AssignBotDifficulties(rng);
    }

    private void AssignBotDifficulties(Random? rng = null)
    {
        var bots = players.Values.Where(x => x.IsBot).ToList();
        if (bots.Count == 0) return;

        if (Settings.BotDifficulty != BotDifficulty.Mixed)
        {
            foreach (var bot in bots)
                bot.Difficulty = Settings.BotDifficulty;
            return;
        }

        // Balanced mix of Hard, Normal, and Easy skill levels within the same match, shuffled randomly.
        BotDifficulty[] pattern = [BotDifficulty.Hard, BotDifficulty.Normal, BotDifficulty.Easy, BotDifficulty.Normal, BotDifficulty.Hard, BotDifficulty.Easy, BotDifficulty.Normal];
        var pool = new BotDifficulty[bots.Count];
        for (var i = 0; i < bots.Count; i++)
            pool[i] = pattern[i % pattern.Length];
        (rng ?? Random.Shared).Shuffle(pool);
        for (var i = 0; i < bots.Count; i++)
            bots[i].Difficulty = pool[i];
    }

    private static string ValidateName(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Trim().Length > 32 || name.Any(char.IsControl))
            throw new GameRuleException("name", "Names must contain 1-32 visible characters.");
        return name.Trim();
    }
    private void RequireLobby()
    {
        if (Status != RoomStatus.Lobby) throw new GameRuleException("lobby_only", "This action requires an open lobby.");
    }
    private void RequireHost(Guid actor)
    {
        if (actor != HostId) throw new GameRuleException("host_only", "Only the room host can do that.");
    }

    public void Join(Guid id, string name, TribeType? tribe = null)
    {
        RequireLobby();
        if (id == Guid.Empty) throw new GameRuleException("player", "Invalid player.");
        if (tribe is { } chosen && !Enum.IsDefined(chosen)) throw new GameRuleException("player", "Invalid player or tribe.");
        if (players.ContainsKey(id)) return;
        if (HumanIds.Count() + Settings.BotCount >= Settings.Capacity)
            throw new GameRuleException("full", "This room is full, including reserved bot seats.");

        spectators.Remove(id);
        var assignedTribe = tribe ?? GetAvailableTribe();
        players.Add(id, new(id, ValidateName(name), assignedTribe, NextFlagColor())
        {
            Team = 0,
            RandomTribe = false
        });
        if (HostId == Guid.Empty || !players.ContainsKey(HostId)) HostId = id;
        Revision++;
    }

    public void JoinSpectator(Guid id, string name)
    {
        if (IsQuickMatch) throw new GameRuleException("private", "This practice match is private.");
        if (id == Guid.Empty) throw new GameRuleException("player", "Invalid spectator.");
        if (Status == RoomStatus.Faulted) throw new GameRuleException("faulted", "This room has stopped due to an error.");
        if (players.ContainsKey(id)) return;
        if (!spectators.ContainsKey(id) && spectators.Count >= 32)
            throw new GameRuleException("spectator_full", "Spectator limit reached for this room.");
        spectators[id] = ValidateName(name);
        Revision++;
    }

    public void SwitchSpectator(Guid actor, bool spectate, TribeType? tribe = null)
    {
        RequireLobby();
        if (spectate)
        {
            if (spectators.ContainsKey(actor)) return;
            if (!players.TryGetValue(actor, out var current) || current.IsBot)
                throw new GameRuleException("membership", "Join the room first.");
            if (spectators.Count >= 32)
                throw new GameRuleException("spectator_full", "Spectator limit reached for this room.");
            var name = current.Name;
            players.Remove(actor);
            spectators[actor] = name;
            if (HostId == actor) HostId = HumanIds.FirstOrDefault();
            Revision++;
            return;
        }

        if (players.ContainsKey(actor)) return;
        if (!spectators.TryGetValue(actor, out var specName))
            throw new GameRuleException("membership", "Join the room as spectator first.");
        Join(actor, specName, tribe);
    }

    public void ChangeTribe(Guid actor, Guid targetId, string tribeOrRandom)
    {
        RequireLobby();
        if (!players.TryGetValue(targetId, out var target))
            throw new GameRuleException("player", "Player not found.");
        if (targetId != actor && !(actor == HostId && target.IsBot))
            throw new GameRuleException("permission", "You can only change your own tribe or a bot's tribe as host.");

        if (string.Equals(tribeOrRandom, "Random", StringComparison.OrdinalIgnoreCase))
        {
            if (!target.IsBot) throw new GameRuleException("tribe", "Only bots can be set to random tribe.");
            target.RandomTribe = true;
            Revision++;
            return;
        }

        if (!Enum.TryParse<TribeType>(tribeOrRandom, true, out var parsedTribe) || !Enum.IsDefined(parsedTribe))
            throw new GameRuleException("tribe", "Invalid tribe selected.");

        target.Tribe = parsedTribe;
        target.RandomTribe = false;
        Revision++;
    }

    public void ChangeTeam(Guid actor, Guid targetId, int team)
    {
        RequireLobby();
        if (team is < 0 or > 4)
            throw new GameRuleException("team", "Team must be between 0 and 4.");
        if (!players.TryGetValue(targetId, out var target))
            throw new GameRuleException("player", "Player not found.");
        if (targetId != actor && !(actor == HostId && target.IsBot))
            throw new GameRuleException("permission", "You can only change your own team or a bot's team as host.");

        target.Team = team;
        Revision++;
    }

    public void ChangeColor(Guid actor, Guid targetId, string color)
    {
        RequireLobby();
        if (!players.TryGetValue(targetId, out var target))
            throw new GameRuleException("player", "Player not found.");
        if (targetId != actor && !(actor == HostId && target.IsBot))
            throw new GameRuleException("permission", "You can only change your own color or a bot's color as host.");

        var normalized = (color ?? string.Empty).Trim().ToLowerInvariant();
        if (normalized.Length != 7 || normalized[0] != '#' || !normalized.Skip(1).All(Uri.IsHexDigit))
            throw new GameRuleException("color", "Choose a valid hex color.");

        var existing = players.Values.FirstOrDefault(p => p.Id != targetId && string.Equals(p.FlagColor, normalized, StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
        {
            if (!existing.IsBot)
                throw new GameRuleException("color", "That color is already taken by another player.");
            existing.FlagColor = target.FlagColor;
        }

        target.FlagColor = normalized;
        Revision++;
    }

    public void ChangeSpawnSlot(Guid actor, Guid targetId, int? slot)
    {
        RequireLobby();
        if (!players.TryGetValue(targetId, out var target))
            throw new GameRuleException("player", "Player not found.");
        if (targetId != actor && !(actor == HostId && target.IsBot))
            throw new GameRuleException("permission", "You can only change your own map position or a bot's position as host.");

        if (slot is { } chosen)
        {
            if (chosen < 0 || chosen >= Settings.Capacity)
                throw new GameRuleException("spawn_slot", $"Map position must be between 0 and {Settings.Capacity - 1}.");
            var resolved = ResolveLobbySlots();
            var occupantId = resolved.FirstOrDefault(kv => kv.Value == chosen && kv.Key != targetId).Key;
            var occupant = occupantId != Guid.Empty ? players.GetValueOrDefault(occupantId) : null;
            if (occupant is not null)
            {
                if (!occupant.IsBot && occupant.SpawnSlot == chosen)
                    throw new GameRuleException("spawn_slot", "That map position is already taken by another player.");
                occupant.SpawnSlot = null;
            }
        }

        target.SpawnSlot = slot;
        Revision++;
    }

    public void Configure(Guid actor, RoomSettings settings, HashSet<string>? reservedNames = null)
    {
        RequireHost(actor); RequireLobby(); settings.Validate();
        if (HumanIds.Count() + settings.BotCount > settings.Capacity)
            throw new GameRuleException("full", "Settings would exceed room capacity.");
        Settings = settings;
        SyncBots(reservedNames);
        foreach (var p in players.Values.Where(x => x.SpawnSlot >= settings.Capacity)) p.SpawnSlot = null;
        foreach (var player in players.Values.Where(x => !x.IsBot)) player.Ready = false;
        Revision++;
    }

    public void SetReady(Guid actor, bool ready)
    {
        RequireLobby();
        if (!players.TryGetValue(actor, out var player) || player.IsBot)
            throw new GameRuleException("membership", "Join the room first.");
        player.Ready = ready;
        Revision++;
    }

    public void Leave(Guid actor)
    {
        if (spectators.Remove(actor))
        {
            Revision++;
            return;
        }
        if (Status == RoomStatus.Running) throw new GameRuleException("running", "Your seat is reserved until the match ends. Disconnect to leave temporarily.");
        if (!players.Remove(actor)) return;
        if (HostId == actor) HostId = HumanIds.FirstOrDefault();
        Revision++;
    }

    internal void Abandon(Guid actor)
    {
        if (spectators.Remove(actor))
        {
            Revision++;
            return;
        }
        if (Status == RoomStatus.Lobby) { Leave(actor); return; }
        if (!players.TryGetValue(actor, out var player)) return;
        player.Personality ??= BotPersonality.Economic;
        BotOrchestrator.ScheduleAbandonedPlayer(player, ElapsedSeconds);
        if (HostId == actor) HostId = HumanIds.FirstOrDefault();
        Revision++;
    }

    private static List<RoomPlayer> ArrangeSpawnOrder(IEnumerable<RoomPlayer> roster)
    {
        var ordered = new List<RoomPlayer>();
        foreach (var group in roster.GroupBy(x => x.Team is >= 1 and <= 4 ? x.Team : int.MaxValue).OrderBy(g => g.Key))
        {
            if (group.Key == int.MaxValue)
            {
                ordered.AddRange(group.OrderBy(x => x.SpawnTieBreaker));
                continue;
            }
            var humans = group.Where(x => !x.IsBot).OrderBy(x => x.SpawnTieBreaker).ToList();
            var bots = group.Where(x => x.IsBot).OrderBy(x => x.SpawnTieBreaker).ToList();
            // Place human commanders inside the center of their team arc so bots buffer their flanks fairly.
            var firstHalf = bots.Count / 2;
            ordered.AddRange(bots.Take(firstHalf));
            ordered.AddRange(humans);
            ordered.AddRange(bots.Skip(firstHalf));
        }
        return ordered;
    }

    private Position SlotPosition(int slot, int ringSize)
    {
        if (IsQuickMatch)
            return new(LogisticsWorld.MapCenter + (slot is 0 or 3 ? 600 : -600),
                LogisticsWorld.MapCenter + (slot < 2 ? 600 : -600));
        var angle = slot * Math.Tau / ringSize;
        return new(
            LogisticsWorld.MapCenter + LogisticsWorld.SettlementRadius * Math.Cos(angle),
            LogisticsWorld.MapCenter + LogisticsWorld.SettlementRadius * Math.Sin(angle));
    }

    private Dictionary<Guid, int> ResolveLobbySlots()
    {
        var ringSize = Math.Max(players.Count, Settings.Capacity);
        var slots = new RoomPlayer?[ringSize];
        foreach (var player in players.Values.Where(p => p.SpawnSlot is { } s && s >= 0 && s < ringSize).OrderBy(p => p.IsBot))
        {
            if (slots[player.SpawnSlot!.Value] is null)
                slots[player.SpawnSlot!.Value] = player;
        }

        var placed = slots.Where(p => p is not null).ToHashSet()!;

        int? NextOpenFrom(int start, int dir)
        {
            for (var step = 1; step < ringSize; step++)
            {
                var idx = ((start + dir * step) % ringSize + ringSize) % ringSize;
                if (slots[idx] is null) return idx;
            }
            return null;
        }

        void PlaceAdjacentToAnchor(int anchor, List<RoomPlayer> members)
        {
            var humans = members.Where(m => !m.IsBot).ToList();
            var bots = members.Where(m => m.IsBot).ToList();
            var half = bots.Count / 2;
            var left = bots.Take(half).ToList();
            var right = humans.Concat(bots.Skip(half)).ToList();

            foreach (var m in left)
            {
                var idx = NextOpenFrom(anchor, -1);
                if (idx is { } chosen) { slots[chosen] = m; placed.Add(m); }
            }
            foreach (var m in right)
            {
                var idx = NextOpenFrom(anchor, 1);
                if (idx is { } chosen) { slots[chosen] = m; placed.Add(m); }
            }
        }

        (int Start, int Length) LargestEmptyGap()
        {
            if (slots.All(s => s is null)) return (slotRotation % ringSize, ringSize);
            var bestStart = 0;
            var bestLen = 0;
            for (var i = 0; i < ringSize; i++)
            {
                if (slots[i] is not null) continue;
                var prev = (i - 1 + ringSize) % ringSize;
                if (slots[prev] is null) continue;
                var len = 0;
                while (len < ringSize && slots[(i + len) % ringSize] is null) len++;
                if (len > bestLen) { bestLen = len; bestStart = i; }
            }
            return (bestStart, bestLen);
        }

        // Place teamed players together so same-team bots and humans sit adjacently on the map.
        foreach (var teamGroup in players.Values
            .Where(p => p.Team is >= 1 and <= 4)
            .GroupBy(p => p.Team)
            .OrderBy(g => g.Key))
        {
            var unpinnedTeam = teamGroup.Where(p => !placed.Contains(p)).ToList();
            if (unpinnedTeam.Count == 0) continue;

            var pinnedAnchor = -1;
            for (var i = 0; i < ringSize; i++)
            {
                if (slots[i]?.Team == teamGroup.Key) { pinnedAnchor = i; break; }
            }

            if (pinnedAnchor >= 0)
            {
                PlaceAdjacentToAnchor(pinnedAnchor, unpinnedTeam);
                continue;
            }

            var orderedTeam = ArrangeSpawnOrder(unpinnedTeam);
            var (gapStart, gapLen) = LargestEmptyGap();
            if (gapLen > 0)
            {
                var offset = Math.Max(0, (gapLen - orderedTeam.Count) / 2);
                var cursor = (gapStart + offset) % ringSize;
                var remaining = new List<RoomPlayer>();
                foreach (var member in orderedTeam)
                {
                    if (slots[cursor] is null)
                    {
                        slots[cursor] = member;
                        placed.Add(member);
                        cursor = (cursor + 1) % ringSize;
                    }
                    else
                    {
                        remaining.Add(member);
                    }
                }
                if (remaining.Count > 0) PlaceAdjacentToAnchor(gapStart, remaining);
            }
        }

        var unaligned = ArrangeSpawnOrder(players.Values.Where(p => !placed.Contains(p)));
        var openSlots = Enumerable.Range(0, ringSize).Where(i => slots[i] is null).ToList();
        if (openSlots.Count > 1)
        {
            var shift = slotRotation % openSlots.Count;
            if (shift > 0)
                openSlots = [.. openSlots.Skip(shift), .. openSlots.Take(shift)];
        }
        for (var i = 0; i < unaligned.Count && openSlots.Count > 0; i++)
        {
            var idx = openSlots[i * openSlots.Count / unaligned.Count];
            slots[idx] = unaligned[i];
            placed.Add(unaligned[i]);
        }

        var result = new Dictionary<Guid, int>(players.Count);
        for (var i = 0; i < ringSize; i++)
        {
            if (slots[i] is { } p) result[p.Id] = i;
        }
        return result;
    }

    public void Start(Guid actor, Func<Guid, bool> online)
    {
        RequireHost(actor); RequireLobby();
        SyncBots();
        if (players.Count < 2)
            throw new GameRuleException("minimum_players", "At least two players are required to start the match.");
        if (players.Values.Where(x => !x.IsBot).Any(x => !x.Ready || !online(x.Id)))
            throw new GameRuleException("not_ready", "Every human player must be online and ready.");
        StartInternal();
        
    }

    private void StartInternal(Random? rng = null)
    {
        var random = rng ?? Random.Shared;
        foreach (var bot in players.Values.Where(x => x.IsBot && x.RandomTribe))
        {
            bot.Tribe = GetAvailableTribe();
            bot.RandomTribe = false;
        }

        var lobbySlots = ResolveLobbySlots();
        var ringSize = Math.Max(players.Count, Settings.Capacity);
        var orderedPlayers = players.Values
            .OrderBy(p => lobbySlots[p.Id])
            .ToList();
        foreach (var player in orderedPlayers)
        {
            player.Economy = new(player.Id, player.Tribe, SlotPosition(lobbySlots[player.Id], ringSize));
            if (IsQuickMatch) player.Economy.EnableQuickStart();
            player.NextSocialAction = 20 + random.NextDouble() * 90;
        }
        botOrchestrator.InitializeSchedule(orderedPlayers, Settings.BotDifficulty);

        world = new(orderedPlayers.Select(x => x.Economy!), random.Next(), Settings.CastleUnlockMinutes * 60, IsQuickMatch);
        worldReadContext = new RoomWorldReadContext(this, world);
        world.ConfigureWorldEvents(
            id => players.TryGetValue(id, out var p) ? p.Name : "Commander",
            (kind, text) => AddChat(null, text, kind));
        var activeHardBots = players.Values
            .Where(p => p.IsBot && p.EffectiveDifficulty(Settings.BotDifficulty) == BotDifficulty.Hard)
            .Select(p => p.Id)
            .ToArray();
        world.ConfigureBotContext(Settings.BotDifficulty,
            activeHardBots,
            players.Values.Where(p => !p.IsBot).Select(p => p.Id),
            activeHardBots);
        InitializeTeamAlliances();
        world.SetAlliances(AllianceView());
        Status = RoomStatus.Running;
        Revision++;
    }

    public CommandResult Execute(Guid actorId, GameCommand command)
    {
        var isSpectator = spectators.ContainsKey(actorId);
        if (!isSpectator && !players.TryGetValue(actorId, out _))
            return new(command.RequestId, false, "membership", "You are not in this room.");
        var player = isSpectator ? null : players[actorId];
        if (isSpectator)
        {
            if (command.Kind != CommandKind.SendChat || Status is not (RoomStatus.Lobby or RoomStatus.Running))
                return new(command.RequestId, false, "spectator", "Spectators can only use chat.");
            try
            {
                ApplySocial(actorId, command);
                Revision++;
                return new(command.RequestId, true, "ok", "Command accepted.");
            }
            catch (GameRuleException error) { return new(command.RequestId, false, error.Code, error.Message); }
        }
        var fingerprint = !player!.IsBot
            ? JsonSerializer.Serialize(command with { Formation = command.Formation?.OrderBy(x => x.Key).ToDictionary(x => x.Key, x => x.Value) })
            : string.Empty;
        if (!player.IsBot && player.Receipts.TryGetValue(command.RequestId, out var receipt))
            return receipt.Fingerprint == fingerprint ? receipt.Result : new(command.RequestId, false, "request_conflict", "Request ID was already used for another command.");
        if (command.RequestId == Guid.Empty)
            return new(command.RequestId, false, "request_limit", "A non-empty unique request ID is required.");
        CommandResult result;
        Guid? createdEntityId = null;
        try
        {
            if (command.Kind == CommandKind.SendChat && Status is RoomStatus.Lobby or RoomStatus.Running)
            {
                ApplySocial(actorId, command);
            }
            else
            {
                if (Status != RoomStatus.Running) throw new GameRuleException("not_running", "The match is not running.");
                if (world!.Primary(actorId) is null) throw new GameRuleException("eliminated", "Your settlements have fallen. You may spectate the remaining match.");
                if (ApplySocial(actorId, command))
                {
                    if ((command.Kind == CommandKind.RespondAlliance && command.Enabled) || command.Kind == CommandKind.BreakAlliance)
                    {
                        world.SetAlliances(AllianceView());
                        if (command.Kind == CommandKind.BreakAlliance)
                            world.RecallBrokenAllianceSupport(actorId, command.TargetId, ElapsedSeconds);
                    }
                }
                else if (command.Kind is CommandKind.Upgrade or CommandKind.Train or CommandKind.SetAutoQueue)
                    world.EconomyTarget(actorId, command.TargetId).Apply(command, ElapsedSeconds);
                else if (command.Kind == CommandKind.SelectVillage) player.SelectedVillageId = world.EconomyTarget(actorId, command.TargetId).Village.Id;
                else createdEntityId = world.ApplyWithResult(actorId, command, ElapsedSeconds, Settings.ShieldMinutes * 60);
            }
            Revision++;
            result = new(command.RequestId, true, "ok", "Command accepted.", createdEntityId);
        }
        catch (GameRuleException error) { result = new(command.RequestId, false, error.Code, error.Message); }
        if (!player.IsBot)
        {
            if (player.Receipts.Count >= 4096 && player.ReceiptOrder.TryDequeue(out var oldest))
                player.Receipts.Remove(oldest);
            player.Receipts.Add(command.RequestId, (fingerprint, result));
            player.ReceiptOrder.Enqueue(command.RequestId);
        }
        return result;
    }

    public void Advance(double seconds)
    {
        if (!double.IsFinite(seconds) || seconds <= 0 || seconds > 1) throw new ArgumentOutOfRangeException(nameof(seconds));
        if (Status != RoomStatus.Running) return;
        var repeats = Math.Clamp((int)Math.Round(SpeedMultiplier), 1, 20);
        for (var i = 0; i < repeats && Status == RoomStatus.Running; i++)
            AdvanceStep(seconds);
    }

    internal TrainingTimings? Timings { get; set; }

    private int pendingBots;

    // Training can pause between preparing the shared map and consuming it.
    internal bool AdvanceStep(double seconds, bool batch = false)
    {
        if (Status != RoomStatus.Running) return false;
        var step = Math.Min(seconds, Settings.DurationMinutes * 60 - ElapsedSeconds);
        ElapsedSeconds += step;
        var started = Timings == null ? 0 : System.Diagnostics.Stopwatch.GetTimestamp();
        world!.AdvanceEconomies(step, ElapsedSeconds, Settings.ResourceSpeed);
        if (Timings != null) Timings.Measure(ref started, ref Timings.Economy);
        world.Advance(step, ElapsedSeconds, Settings.ShieldMinutes * 60, Settings.DurationMinutes * 60);
        if (Timings != null) Timings.Measure(ref started, ref Timings.World);
        if (world.CrownWinner is not null || world.Dominated || ElapsedSeconds >= Settings.DurationMinutes * 60)
        {
            Status = RoomStatus.Finished;
            EndReason = world.CrownWinner is not null ? "CrownKeep" : world.Dominated ? "Domination" : "TimeLimit";
            Result = world.Result(EndReason);
        }
        else
        {
            foreach (var p in players.Values)
                if (p.Economy is not null && (p.Economy.Ruined || p.Economy.Village.OwnerId != p.Id))
                    p.Economy = world.Primary(p.Id);
            var map = botOrchestrator.IntelCache.ThreatMap;
            map.DeferForTraining = batch;
            pendingBots = botOrchestrator.PrepareTick(this, world, worldReadContext!, ElapsedSeconds);
            if (map.Pending)
            {
                Timings!.Measure(ref started, ref Timings.Bots);
                return true;
            }
            botOrchestrator.RunTick(this, world, worldReadContext!, ElapsedSeconds, pendingBots);
            if (Timings != null) Timings.Measure(ref started, ref Timings.Bots);
        }
        Revision++;
        return false;
    }

    internal void FinishTrainingStep()
    {
        long started = System.Diagnostics.Stopwatch.GetTimestamp();
        botOrchestrator.IntelCache.ThreatMap.FinishSpatial(worldReadContext!, botOrchestrator.IntelCache);
        botOrchestrator.RunTick(this, world!, worldReadContext!, ElapsedSeconds, pendingBots);
        Timings!.Measure(ref started, ref Timings.Bots);
        Revision++;
    }

    internal void AdminSetSpeed(double multiplier)
    {
        SpeedMultiplier = ClampSpeed(multiplier);
        Revision++;
    }

    internal void AdminGiveResources(Guid targetPlayerId, long wood, long iron, long stone, long wheat)
    {
        if (Status != RoomStatus.Running || world is null)
            throw new GameRuleException("not_running", "Resources can only be granted during a running match.");
        var city = world.Primary(targetPlayerId) ?? throw new GameRuleException("player", "Target player has no active settlement.");
        var clamp = (long v) => Math.Clamp(v, 0L, 10_000_000L);
        city.ReceiveCargo(new Resources(clamp(wood), clamp(iron), clamp(stone), clamp(wheat)));
        Revision++;
    }

    internal void AdminGiveTroops(Guid targetPlayerId, string unitId, int count)
    {
        if (Status != RoomStatus.Running || world is null)
            throw new GameRuleException("not_running", "Troops can only be granted during a running match.");
        if (count is < 1 or > 20000)
            throw new GameRuleException("count", "Troop gift count must be between 1 and 20,000.");
        var city = world.Primary(targetPlayerId) ?? throw new GameRuleException("player", "Target player has no active settlement.");
        if (!GameCatalog.Units.TryGetValue(unitId, out var def))
            throw new GameRuleException("unit", "Unknown unit ID.");
        if (def.TribeType != city.Village.Tribe)
            throw new GameRuleException("tribe", "Selected unit must match the target player's tribe.");
        if (!city.ReceiveGift([new TroopStack(BaseUnit.Create(def), count)]))
            throw new GameRuleException("population", "Target village exceeded maximum unit limit (100,000).");
        Revision++;
    }

    internal void MarkFaulted()
    {
        Status = RoomStatus.Faulted;
        EndReason = "ServerError";
        Revision++;
    }

    public RoomSummary Summary() => new(Id, Name, Status, HumanIds.Count(), Settings.BotCount, Settings.Capacity, spectators.Count, SpeedMultiplier, KeepAliveWhenEmpty, MaskBots, IsAmbient);
    public RoomSnapshot Snapshot(Guid viewer, Func<Guid, bool> online)
    {
        var isSpectator = spectators.ContainsKey(viewer);
        if (!isSpectator && !players.ContainsKey(viewer)) throw new GameRuleException("membership", "You are not in this room.");
        var running = Status != RoomStatus.Lobby;
        var remaining = Math.Max(0, Settings.DurationMinutes * 60 - ElapsedSeconds);
        var castleUnlockSeconds = Settings.CastleUnlockMinutes * 60;
        var phase = Status != RoomStatus.Running ? Status.ToString()
            : IsQuickMatch ? ElapsedSeconds < 60 ? "Foundation" : ElapsedSeconds < castleUnlockSeconds ? "Expansion" : "Finale"
            : ElapsedSeconds >= castleUnlockSeconds || remaining <= 900 ? "Finale" : ElapsedSeconds < 600 ? "Foundation" : "Expansion";
        var lobbySlots = world is null ? ResolveLobbySlots() : null;
        var ringSize = Math.Max(players.Count, Settings.Capacity);
        var orderedPlayers = MaskBots
            ? players.Values.OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase)
            : players.Values.OrderBy(x => x.IsBot).ThenBy(x => x.Team).ThenBy(x => x.Name);
        var omniscient = isSpectator || (!isSpectator && world is not null && world.Primary(viewer) is null);
        return new(Id, Name, HostId, viewer, Revision, Status, Settings, ElapsedSeconds, remaining,
            running ? Math.Max(0, Settings.ShieldMinutes * 60 - ElapsedSeconds) : Settings.ShieldMinutes * 60,
            phase, EndReason, orderedPlayers.Select(x =>
            {
                var city = world is null ? x.Economy : world.Primary(x.Id);
                var effSlot = lobbySlots is not null && lobbySlots.TryGetValue(x.Id, out var slotIndex) ? slotIndex : x.SpawnSlot;
                var pos = city?.Village.Position ?? (effSlot is { } s ? SlotPosition(s, ringSize) : (Position?)null);
                var aiStance = isSpectator && x.IsBot ? botOrchestrator.GetBotStanceLabel(x.Id) : null;
                return new PlayerSnapshot(x.Id, x.Name, x.Tribe, x.IsBot, x.Personality,
                    x.Ready, x.IsBot || online(x.Id), city?.Village.Id, pos, city?.Village.Level ?? (world is null ? 1 : (int?)null), x.FlagColor, x.Team, x.RandomTribe, x.SpawnSlot, effSlot, aiStance);
            }).ToArray(),
            isSpectator ? null : world?.EconomySnapshot(viewer, players[viewer].SelectedVillageId, Settings.ResourceSpeed),
            world?.Snapshot(viewer, omniscient: omniscient, armyMissionLookup: isSpectator ? botOrchestrator.GetArmyMissionLabel : null),
            Result,
            ChatView(), AllianceView(), AllianceRequestView(viewer),
            isSpectator,
            spectators.OrderBy(s => s.Value).Select(s => new SpectatorSnapshot(s.Key, s.Value)).ToArray(),
            SpeedMultiplier,
            MaskBots, IsQuickMatch);
    }
}

