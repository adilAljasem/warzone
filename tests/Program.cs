using Microsoft.Extensions.Logging.Abstractions;
using Warzone;
using Warzone.AI.Domains;
using Warzone.AI.Profiles;

var checks = 0;
void Check(bool condition, string message)
{
    if (!condition) throw new Exception(message);
    checks++;
}
void Reject(Action action, string code)
{
    try { action(); }
    catch (GameRuleException error) when (error.Code == code) { checks++; return; }
    throw new Exception($"Expected rule rejection: {code}");
}
GameRoom NewRoom(TribeType tribe = TribeType.Romans, int minutes = 30, int bots = 7)
{
    var id = Guid.NewGuid();
    return new(id, "Host", tribe, "Test", new(DurationMinutes: minutes, BotCount: bots), DateTimeOffset.UtcNow);
}
GameRoom Running(TribeType tribe = TribeType.Romans, bool passive = false)
{
    var result = NewRoom(tribe, bots: passive ? 0 : 7);
    result.Configure(result.HostId, new(DurationMinutes: 30, ShieldMinutes: 10, BotCount: passive ? 0 : 7));
    if (passive) for (var i = 0; i < 7; i++) { var id = Guid.NewGuid(); result.Join(id, "Guest", TribeType.Romans); result.SetReady(id, true); }
    result.SetReady(result.HostId, true);
    result.Start(result.HostId, _ => true);
    return result;
}
EconomySnapshot Economy(GameRoom room) => room.Snapshot(room.HostId, _ => true).Economy!;
CommandResult Command(GameRoom room, CommandKind kind, Guid target, int quantity = 1, bool enabled = true)
    => room.Execute(room.HostId, new(Guid.NewGuid(), kind, target, quantity, enabled));
void Advance(GameRoom room, int seconds) { for (var i = 0; i < seconds * 4; i++) room.Advance(.25); }

GameCatalog.Validate();
if (args.Length == 0 || args.Contains("--market"))
{
    var owner = Guid.NewGuid();
    var city = new VillageEconomy(owner, TribeType.Romans, new(500, 500));
    var other = new VillageEconomy(Guid.NewGuid(), TribeType.Greeks, new(1800, 1800));
    var market = new LogisticsWorld([city, other], 1010);
    var cap = city.Capacity;
    var high = cap * 80 / 100;
    var low = cap * 30 / 100;
    void Toggle(bool enabled) => market.Apply(owner, new(Guid.NewGuid(), CommandKind.SetAutoMarketSwap,
        city.Village.Id, Enabled: enabled), 0, 0);
    void Stock(Resources stock) { city.Pay(city.Resources); city.AddResources(stock); }
    void Tick() => market.AdvanceEconomies(0, 1, 1);

    Stock(new(high, low, cap / 2, cap / 2));
    Tick();
    Check(!city.Snapshot().AutoMarketSwap && city.Resources.Wood == high, "Automatic swaps default to off");
    Reject(() => market.Apply(other.Village.OwnerId, new(Guid.NewGuid(), CommandKind.SetAutoMarketSwap, city.Village.Id), 0, 0), "not_owned");
    Toggle(true);
    Check(city.Snapshot().AutoMarketSwap && !other.Snapshot().AutoMarketSwap, "Automatic swaps are local to a village");
    Check(city.Resources == new Resources(cap * 6 / 10, cap * 4 / 10, cap / 2, cap / 2), "Inclusive 80/30 thresholds, 2:1 price and 60% reserve");
    Stock(new(high - 1, low, cap / 2, cap / 2));
    Tick();
    Check(city.Resources.Wood == high - 1, "No swap below 80% supply");
    Stock(new(high, low + 1, cap / 2, cap / 2));
    Tick();
    Check(city.Resources.Iron == low + 1, "No swap above 30% demand");
    Stock(new(high, low, cap, 0));
    city.Besieged = true;
    Tick();
    Check(city.Resources.Stone == cap, "Paused under siege");
    Toggle(false);
    Reject(() => Toggle(true), "market");
    city.Besieged = false;
    Tick();
    Check(city.Resources.Stone == cap && !city.AutoMarketSwap, "Can switch off even during siege");
    Toggle(true);
    Check(city.Resources == new Resources(high, low, cap * 6 / 10, cap / 5), "Select the highest and lowest stocks");
    city.RelocateTarget = new(900, 900);
    Tick();
    Check(city.Resources.Wheat == cap / 5, "Pause while relocating");
    city.RelocateTarget = null;
    Tick();
    Check(city.Resources.Wheat == low && city.Resources.Wood == cap * 6 / 10, "Resume automatically after relocation");
    Stock(new(high - 1, 0, cap / 2, cap / 2));
    market.AdvanceEconomies(1, 2, 1);
    Check(city.Resources.Wood < high && city.Resources.Iron >= cap / 10, "Production triggers a swap when stock crosses 80%");
    city.ChangeOwner(other.Village.OwnerId, null);
    Check(!city.AutoMarketSwap, "New owners do not inherit automatic spending");
    Stock(new(200, 0, 0, 0));
    market.Apply(other.Village.OwnerId, new(Guid.NewGuid(), CommandKind.SwapMarket, city.Village.Id,
        OfferResource: ResourceType.Wood, AskResource: ResourceType.Stone, AskAmount: 100), 3, 0);
    Check(city.Resources == new Resources(0, 0, 100, 0), "Manual swaps still work below the automatic reserve");
    if (args.Contains("--market")) { Console.WriteLine($"Passed {checks} market checks."); return; }
}
if (args.Length == 0 || args.Contains("--training-effects"))
{
    foreach (var facility in new[] { "Barracks", "Stable", "SiegeWorkshop" })
    {
        var city = new VillageEconomy(Guid.NewGuid(), TribeType.Romans, new(500, 500));
        var unit = city.Snapshot().Targets.First(t => t.TrainingBuilding == facility && t.Unlocked);
        int Completed() => city.Snapshot().Targets.Single(t => t.Id == unit.Id).TrainedCount;
        city.Apply(new(Guid.NewGuid(), CommandKind.Train, unit.Id, Quantity: 2), 0);
        city.Apply(new(Guid.NewGuid(), CommandKind.SetAutoQueue, unit.Id), 0);
        var end = city.Snapshot().Jobs.Single().CompletesAt;
        Check(Completed() == 0, $"{facility} does not count queued units");
        city.Advance(end, end, 1);
        Check(Completed() == 2, $"{facility} counts manual training once");
        var autoEnd = city.Snapshot().Jobs.Single().CompletesAt;
        city.Advance(autoEnd - end, autoEnd, 1);
        Check(Completed() == 2 + unit.AutoBatchSize, $"{facility} counts automatic training");
    }
    if (args.Contains("--training-effects")) { Console.WriteLine($"Passed {checks} training feedback checks."); return; }
}
if (args.Length == 0 || args.Contains("--quick"))
{
    var quickServer = new GameServer(new ManualTime(), NullLogger<GameServer>.Instance);
    var commander = Guid.NewGuid();
    quickServer.Connect("quick", commander);
    var sprint = quickServer.StartQuickMatch(commander, "Starter", TribeType.Romans);
    Check(sprint.IsQuickMatch && sprint.Status == RoomStatus.Running && sprint.RemainingSeconds == 420
        && sprint.Players.Count(p => p.IsBot) == 3 && sprint.ShieldRemainingSeconds == 120, "Instant four-player practice");
    Check(quickServer.ListRooms().Length == 0 && quickServer.Resume(commander)?.Id == sprint.Id, "Private practice resumes");
    Reject(() => quickServer.Spectate(Guid.NewGuid(), sprint.Id, "Viewer"), "private");
    Reject(() => sprint.Settings.Validate(), "settings");
    foreach (var tribe in Enum.GetValues<TribeType>())
    {
        var next = quickServer.StartQuickMatch(commander, "Starter", tribe);
        var troops = next.Economy!.Targets.Single(t => t.UnitId?.EndsWith("-infantry") == true);
        Check(next.Id != sprint.Id && next.Economy.Garrison[troops.UnitId!] >= 10 && troops.Unlocked
            && quickServer.Resume(commander)?.Id == next.Id, $"Replay and opening infantry for {tribe}");
    }
    var practice = new GameRoom(commander, "Starter", TribeType.Romans, DateTimeOffset.UtcNow);
    WorldSnapshot World(GameRoom room) => room.Snapshot(commander, _ => true).World!;
    var start = Economy(practice);
    var infantry = start.Targets.Single(x => x.UnitId == "romans-infantry");
    Check(start.Resources.Wheat == 2500 && infantry.TrainingSeconds <= 2, "Practice accelerates training and starts stocked");
    var origin = World(practice).Warfare.Settlements.Single(x => x.OwnerId == commander).Position;
    var nearby = World(practice).Oases.MinBy(o => LogisticsWorld.Distance(origin, o.Position))!;
    Check(World(practice).Oases.Length == 6 && LogisticsWorld.Distance(origin, nearby.Position) == 300, "Short opening march");
    Check(Command(practice, CommandKind.Upgrade, start.Targets.Single(t => t.Name == "MainHall").Id).Accepted, "Upgrade starter hall");
    Check(practice.Execute(commander, new(Guid.NewGuid(), CommandKind.DispatchArmy, start.VillageId,
        Quantity: 10, UnitId: "romans-infantry", Wagons: 0, DestinationId: nearby.Id)).Accepted, "Practice opening order");
    Check(Command(practice, CommandKind.Train, infantry.Id, 10).Accepted, "Train first reinforcements");
    Advance(practice, 60);
    Check(Economy(practice).OwnedOases == 1 && !World(practice).Warfare.Castle.Active, "First-minute oasis");
    Advance(practice, 60);
    Check(World(practice).Warfare.Castle.Active && practice.Snapshot(commander, _ => true).ShieldRemainingSeconds == 0, "Practice keep opens at two minutes");
    Check(practice.Execute(commander, new(Guid.NewGuid(), CommandKind.DispatchArmy, start.VillageId,
        Formation: new Dictionary<string,int> { ["romans-infantry"] = 20 }, Wagons: 0,
        DestinationId: World(practice).Warfare.Castle.Id)).Accepted, "March to the open keep");
    Advance(practice, 300);
    Check(practice.Status == RoomStatus.Finished && practice.ElapsedSeconds <= 420 && practice.Result != null
        && (practice.EndReason == "Domination" || practice.ElapsedSeconds == 420), "Practice ends within seven minutes");
}
if (args.Contains("--quick")) { Console.WriteLine($"Passed {checks} quick match checks."); return; }
if (args.Length == 0 || args.Contains("--evolution"))
{
    var server = new GameServer(TimeProvider.System, NullLogger<GameServer>.Instance);
    var actor = Guid.NewGuid();
    Reject(() => server.AdminTraining(actor), "admin");
    Reject(() => server.AdminPairDesktop(actor), "admin");
    Reject(() => server.AdminRestoreChampion(actor, 0, 1), "admin");
    Reject(() => server.AdminSetTraining(actor, [new("local", 100, 20)]), "admin");
    server.EnableCheat(actor, "aa123456");
    var local = new WorkerReport("local", Guid.NewGuid(), TrainingWorker.Version, new(4, []), []);
    server.Training.Poll(local, false);
    Reject(() => server.AdminSetTraining(actor, [new("local", 501, 20)]), "training");
    Reject(() => server.AdminSetTraining(actor, [new("local", 1, 21)]), "training");
    server.AdminSetTraining(actor, [new("local", 1, 0)]);
    Check(server.Training.Poll(local, false).Settings.Speed == 0, "Unlimited pacing is available to training only");
    server.AdminSetTraining(actor, [new("local", 100, 20)]);
    Check(server.AdminTraining(actor).Nodes.Single().Assigned == 100, "Admin can request 100 training rooms");
    server.AdminSetTraining(actor, [new("local", 0)]);
    var clock = new ManualTime();
    Check(WorkerDevices.GpuBackend(ILGPU.Runtime.CPU.CPUDevice.Default) == null
        && WorkerDevices.GpuBackend(ILGPU.Runtime.CPU.CPUDevice.Nvidia) == null,
        "Exclude CPU accelerators, including simulated NVIDIA devices, from GPU choices");
    var shared = new TrainingSettings("local", 100, 0, 14);
    Check(TrainingPipeline.ThreadLimit(shared, true, 16) == 8 &&
        TrainingPipeline.ThreadLimit(shared with { Dedicated = true }, true, 16) == 14 &&
        TrainingPipeline.ThreadLimit(shared, false, 16) == 14, "Dedicated override applies only to player protection");
    var tuningClock = new ManualTime();
    var tuning = new BotTraining(tuningClock);
    tuning.Poll(local,false);
    tuning.Configure([new("local", 20, 0, 2, AutoTune:true)]);
    var autoPlan = tuning.Poll(local,false);
    Check(autoPlan.Games.Length == 8 && autoPlan.Settings.Count == 20, "Auto starts below configured ceiling");
    void MeasureRate(int active, double rate)
    {
        var speedSample = new TrainingProfile(2,2,2,false,rate,0,0,0,0,0,0,0);
        for (int i = 0; i < 9; i++)
        {
            tuningClock.Advance(TimeSpan.FromSeconds(2));
            autoPlan = tuning.Poll(local with { Metrics = local.Metrics with { Active=active, Profile=speedSample } }, false);
        }
    }
    MeasureRate(8,1000);
    Check(autoPlan.Games.Length == 12, "Probe a larger active set");
    MeasureRate(12,900);
    Check(autoPlan.Games.Length == 12 && tuning.GetStatus().Nodes.Single().Target == 8,
        "Lower target without cancelling in-flight leases");
    var drain = autoPlan.Games.Take(4).Select(g => new FinishedGame(g.Id,new(Wins:1))).ToArray();
    Check(tuning.Poll(local with { Results=drain },false).Games.Length == 8, "Drain excess on completion");
    tuning.Configure([new("local",20,0,2)]);
    Check(tuning.Poll(local,false).Games.Length == 20, "Manual mode fills the configured limit");

    var desktop = new BotTraining(clock);
    var code = desktop.PairDesktop();
    var pc = local with { Name = "win-test", Version = TrainingWorker.DesktopVersion };
    Check(desktop.CanPair(code) && !desktop.CanPair("invalid"), "Only an issued code can pair");
    Reject(() => desktop.Poll(pc with { Name = "linux1" }, false, code), "worker");
    Reject(() => desktop.Poll(pc with { Version = "old" }, false, code), "worker");
    desktop.Poll(pc, false, code);
    Reject(() => desktop.Poll(pc with { Instance = Guid.NewGuid() }, false, code), "worker");
    Reject(() => desktop.Poll(pc with { Name = "win-other" }, false, code), "worker");
    desktop.Configure([new(pc.Name, 500)]);
    var windowsJobs = desktop.Poll(pc, false, code).Games;
    Check(windowsJobs.Length == 500 && windowsJobs.GroupBy(g => g.Trial).Take(8).All(g => g.Count() == TrainingProgress.BaselineSample),
        "One desktop can reserve multiple independent samples");
    var pairGroups = windowsJobs.Where(g => g.Trial == 1).GroupBy(g => g.Seed).ToArray();
    Check(pairGroups.Length == TrainingProgress.BaselineSample / 2 && pairGroups.All(g => g.Count() == 2 && g.Any(j => !j.Swap) && g.Any(j => j.Swap)),
        "Allocator issues paired mirrored seeds for each trial");
    var fullReport = pc with { Results = windowsJobs.Select(g => new FinishedGame(g.Id, new(Losses: 1), [5, -10, 0, null, 30])).ToArray() };
    Check(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(fullReport).Length < 192 * 1024, "Full report fits HTTP limit");
    desktop.Poll(fullReport, false, code);
    Check(desktop.Progress.Completed > 0 && desktop.Progress.Completed < 500, "SPRT early stopping rejects losing trials and discards obsolete leases");
    int accepted = desktop.Progress.Completed;
    Check(desktop.GetStatus().Nodes.Single().LastMinute == accepted, "Minute window counts accepted results");
    Check(desktop.Progress.TribeTotals![0].Wins == accepted && desktop.Progress.TribeTotals[3].Games == 0
        && desktop.Progress.TribeTotals[2].Draws == accepted && desktop.Progress.TribeTotals[1].Gap == -10L * accepted,
        "Pair statistics skip absent tribes and separate draws");
    desktop.Configure([new(pc.Name, 120)]);
    Check(desktop.Poll(pc, false, code).Games.Length == 120, "Reduce desktop load");
    clock.Advance(TimeSpan.FromMinutes(6));
    Check(desktop.GetStatus().Nodes.Single() is { LastMinute: 0 } st && st.LastHour == accepted, "Minute and hour windows expire separately");
    Check(!desktop.CanPair(code), "Idle desktop pairing expires");
    Reject(() => desktop.Poll(pc, false, code), "worker");
    var cluster = new BotTraining(clock);
    var remote = local with { Name = "remote", Instance = Guid.NewGuid(), Metrics = new(2, [new("OpenCL", 1.25)]) };
    cluster.Poll(local, false);
    cluster.Poll(remote, false);
    Reject(() => cluster.Configure([new("local", 10, Device: 0)]), "training");
    Reject(() => cluster.Configure([new("remote", 10, Threads: 3)]), "training");
    Reject(() => cluster.Poll(remote with { Instance = Guid.NewGuid() }, false), "worker");
    Reject(() => cluster.Poll(remote with { Version = "other" }, false), "worker");
    cluster.Configure([new("local", 30), new("remote", 30, Device: 0)]);
    var jobs = cluster.Poll(local, false).Games;
    var peers = cluster.Poll(remote, false).Games;
    Check(jobs.Length == 30 && peers.Length == 30 && !jobs.Intersect(peers).Any(), "Share one sample across workers");
    var done = local with { Results = [new(jobs[0].Id, new(Wins: 1)), new(peers[0].Id, new(Wins: 1))] };
    cluster.Poll(done, false);
    cluster.Poll(done, false);
    Check(cluster.Progress.Completed == 1, "Reject duplicate and cross-worker results");
    clock.Advance(TimeSpan.FromSeconds(20));
    cluster.Poll(local, true);
    clock.Advance(TimeSpan.FromSeconds(11));
    cluster.Configure([new("local", 60)]);
    var recovered = cluster.Poll(local, false);
    Check(recovered.Games.Length == 60 && recovered.Games.Count(g => g.Trial == 1) == 59 && !recovered.Games.Intersect(peers).Any(), "Replace expired jobs");
    cluster.Configure([new("remote", 0)]);
    cluster.Poll(remote with { Results = [new(peers[0].Id, new(Wins: 1))] }, false);
    Check(cluster.Progress.Completed == 1, "Ignore late result after worker returns");
    var batch = local with { Results = recovered.Games.Select(job => new FinishedGame(job.Id, new(Wins: 1))).ToArray() };
    var validation = cluster.Poll(batch, false);
    Check(validation.Games.All(g => g.Validation) && validation.Games.Length == 60 && !validation.Games.Intersect(recovered.Games).Any(),
        "Fresh jobs on stage transition");
    int afterStage = cluster.Progress.Completed;
    cluster.Poll(batch, false);
    Check(cluster.Progress.Completed == afterStage, "A replay cannot score in a different stage");
    cluster.Configure([new("local", 0)]);
    Check(cluster.Poll(local, false).Games.Length == 0, "Stop revokes all leases");

    // Reproduce the rollout where linux1 already owns all 60 baseline jobs before the laptop joins.
    var pool = new BotTraining(clock);
    pool.Poll(local, false);
    pool.Configure([new("local", 60)]);
    var first = pool.Poll(local, false);
    pool.Poll(remote, false);
    pool.Configure([new("remote", 30)]);
    var second = pool.Poll(remote, false);
    Check(first.Games.Length == 60 && second.Games.Length == 30 && second.Games.All(g => g.Trial == 2)
        && pool.Poll(local, false).Games.SequenceEqual(first.Games), "Adding 30 slots preserves 60 running games");
    var trials = pool.Progress.Trials;
    Check(trials.Length == 2 && trials[0].Weights != trials[1].Weights, "New capacity evaluates a distinct mutation");
    FinishedGame[] Scores(WorkPlan plan, int wins) => plan.Games.Select((job,i) =>
        new FinishedGame(job.Id, i < wins ? new(Wins: 1) : new(Losses: 1))).ToArray();
    var more = pool.Poll(local with { Results = Scores(first, 60) }, false);
    Check(more.Games.Length == 60 && more.Games.All(g => g.Trial == 1 && g.Validation),
        "Validate immediately while another baseline is running");
    var rest = pool.Poll(remote with { Results = Scores(second, 30) }, false);
    Check(rest.Games.Length == 30 && rest.Games.All(g => g.Validation) && rest.Games.Any(g => g.Trial == 2),
        "Second qualifier validates concurrently after SPRT early pass");
    var partial = pool.Poll(remote with { Results = Scores(rest, 15) }, false);
    var fresh = pool.Poll(local with { Results = Scores(more, 60) }, false);
    Check(pool.Progress.ChampionGeneration == 0 && fresh.Games.All(g => g.Trial == 1)
        && pool.Progress.Trials.Single(t => t.Id == 1).Confirmation?.Games == 0, "Require new confirmation games");
    for (int sample = 0; sample < 2 && pool.Progress.ChampionGeneration == 0; sample++)
        fresh = pool.Poll(local with { Results = Scores(fresh, fresh.Games.Length) }, false);
    int promotedCompleted = pool.Progress.Completed;
    Check(pool.Progress.Champion == trials[0].Weights
        && pool.Progress.History.Single().Promoted && fresh.Games.Count(g => g.Validation) == 50,
        "Promote independently and refill all slots");
    var replacement = pool.Poll(remote with { Results = Scores(partial, 30) }, false);
    Check(pool.Progress.Completed == promotedCompleted && pool.Progress.Trials.Single(t => t.Id == 2) is
        { Validation.Games: 0 } && !replacement.Games.Intersect(partial.Games).Any(),
        "Revoke obsolete validation, keep baseline and restart against new champion");
    Check(pool.GetStatus().Nodes.Sum(n => n.LastHour) == promotedCompleted && pool.GetStatus().PromotionsToday == 1,
        "Count only accepted outcomes in rolling statistics");
    Reject(() => pool.RestoreChampion(0, 9), "training");
    var stale = pool.Poll(remote, false);
    pool.RestoreChampion(0, 1);
    var afterRestore = pool.Poll(remote with { Results = Scores(stale, 30) }, false);
    Check(pool.Progress.Champion == default && pool.Progress.Previous.Single().Id == 1
        && pool.Progress.Promotions == 1 && !afterRestore.Games.Intersect(stale.Games).Any()
        && pool.Progress.Completed == promotedCompleted, "Restore invalidates old opponent leases without awarding a promotion");
    pool.RestoreChampion(1, 0);
    clock.Advance(TimeSpan.FromDays(1));
    Check(pool.GetStatus().Nodes.Sum(n => n.LastHour) == 0 && pool.GetStatus().PromotionsToday == 0,
        "Expire old statistics");
    var four = new BotTraining(clock);
    var workers = Enumerable.Range(0,4).Select(i => local with { Name = $"node{i}", Instance = Guid.NewGuid() }).ToArray();
    foreach (var worker in workers) four.Poll(worker, false);
    four.Configure(workers.Select(w => new TrainingSettings(w.Name,60)).ToArray());
    var allJobs = workers.SelectMany(w => four.Poll(w, false).Games).ToArray();
    Check(allJobs.Select(g => g.Id).Distinct().Count() == 240 && allJobs.GroupBy(g => g.Trial).Count(g => g.Count() == 60) == 4,
        "Four nodes can reserve 240 unique games across four trials");
    var fourPlans = workers.Select(w => four.Poll(w, false)).ToArray();
    for (int i = 0; i < workers.Length; i++)
        four.Poll(workers[i] with { Results = Scores(fourPlans[i], 0) }, false);
    Check(four.Progress.History.Length == 4 && four.Progress.Trials.Length == 4 && four.Progress.Completed == 80 && four.Progress.Promotions == 0,
        "SPRT rejects all four losing candidates at game 20 instead of wasting 240 games");

    var candidate = Guid.NewGuid();
    var opponent = Guid.NewGuid();
    HashSet<Guid> group = [candidate];
    MatchResult Result(params Guid[] winners) => new("TimeLimit", winners, []);
    var progress = new TrainingProgress();
    void Play(MatchResult result)
    {
        progress = progress.Record(new TrainingScore().Add(result, group), progress.Generation, clock.GetUtcNow());
        if (progress.Trials.Length == 0) progress = progress.AddCandidate();
    }
    Play(Result(candidate, opponent));
    Check(progress.Trials.Single().Baseline.Draws == 1, "Shared win across versions is a draw");
    // Feed alternating wins/losses below 55% threshold (32 wins + 0.5 draw = 32.5 < 33) to test exact boundary rejection.
    for (int i = 0; i < 59 && progress.Generation == 1; i++)
        Play(Result(i % 2 == 0 && i < 58 ? candidate : opponent));
    Check(progress.Generation == 2 && progress.Champion == default, "Reject below 55% baseline threshold");
    // Pass baseline (all wins -> early pass at 28), then fail validation (all losses -> early reject at 24).
    for (int i = 0; i < 28; i++) Play(Result(candidate));
    Check(progress.Trials.Single().Validation != null && progress.Champion == default, "Baseline wins alone cannot promote (early pass at 28)");
    for (int i = 0; i < 24; i++) Play(Result(opponent));
    Check(progress.Generation == 3 && progress.Champion == default, "Failed validation keeps incumbent (early reject at 24)");
    var expected = progress.Trials.Single().Weights;
    // Pass baseline (28 wins) and validation (36 wins) into confirmation.
    for (int i = 0; i < 64; i++) Play(Result(candidate));
    Check(progress.Trials.Single().Confirmation?.Games == 0 && progress.Promotions == 0, "No promotion before confirmation");
    var reordered = progress;
    for (int i = 0; i < 80; i++)
        reordered = reordered.Record(new(Wins: 1), 3, clock.GetUtcNow(), slot: 2 * i);
    Check(reordered.Promotions == 0, "Even counts of unpaired wins cannot promote");
    for (int i = 0; i < 80; i++)
        reordered = reordered.Record(new(Wins: 1), 3, clock.GetUtcNow(), slot: 2 * i + 1);
    Check(reordered.Promotions == 1, "Completing the mirrored sides allows confirmation");

    // Boundary test on Confirmation: 117/200 rejects (needs 118/200 = 59%), 118/200 promotes.
    var failedConfirmation = progress;
    var passedConfirmation = progress;
    for (int i = 0; i < 200; i++)
    {
        // Interleave wins & losses so SPRT runs the full 200 games to exact boundary.
        bool passWin = (i * 118) / 200 != ((i + 1) * 118) / 200;
        bool failWin = (i * 117) / 200 != ((i + 1) * 117) / 200;
        passedConfirmation = passedConfirmation.Record(passWin ? new(Wins: 1) : new(Losses: 1), 3, clock.GetUtcNow());
        failedConfirmation = failedConfirmation.Record(failWin ? new(Wins: 1) : new(Losses: 1), 3, clock.GetUtcNow());
    }
    Check(failedConfirmation.Promotions == 0 && failedConfirmation.History.Last().ConfirmationWins is <= 117
        && failedConfirmation.History.Last().ConfirmationGames is >= 198 and <= 200
        && failedConfirmation.SincePromotion == 3, "Futility rejects impossible 117/200 and tracks stagnation");
    Check(passedConfirmation.Promotions == 1 && passedConfirmation.SincePromotion == 0
        && passedConfirmation.Champion == expected && passedConfirmation.ChampionGeneration == 3, "Promote at 118 of 200 (59%)");
    // Also verify SPRT early promotion on strong Confirmation performance (80 consecutive wins).
    for (int i = 0; i < 80; i++) Play(Result(candidate));
    Check(progress.SincePromotion == 0 && progress.Methods.Values.Sum(m => m.Promoted) == 1
        && progress.Methods.Values.Sum(m => m.Finished) == 3, "Accumulate method results once per trial and allow SPRT early promotion");
    Check(progress.Champion == expected && progress.ChampionGeneration == 3 && progress.ChampionBaselineWins == 100, "Promotion after independent confirmation");
    var ratios = Enumerable.Range(0,100).GroupBy(r => TrainingEvolution.Method(r,0))
        .ToDictionary(g => g.Key, g => g.Count());
    Check(ratios["es"] == 45 && ratios["refine"] == 20 && ratios["cross"] == 15
        && ratios["tribe"] == 10 && ratios["skill"] == 5 && ratios["explore"] == 5, "Updated ES-first method proportions (cold start)");
    var postPromoRatios = Enumerable.Range(0, 100).GroupBy(r => TrainingEvolution.Method(r, 0, promotions: 5))
        .ToDictionary(g => g.Key, g => g.Count());
    Check(postPromoRatios["es"] == 55 && postPromoRatios["refine"] == 20 && postPromoRatios["tribe"] == 12
        && postPromoRatios["cross"] == 7 && postPromoRatios["skill"] == 5 && postPromoRatios["explore"] == 1,
        "Post-promotion ratios focus on ES/refine/tribe and cut wasted explore to 1%");
    Check(Enumerable.Range(0, 100).Count(r => TrainingEvolution.Method(r, 151, promotions: 5) == "explore") == 3,
        "Post-promotion explore rises gently to 3% on prolonged stagnation");
    Check(Enumerable.Range(0,100).Count(r => TrainingEvolution.Method(r,101) == "explore") == 10,
        "Explore rises gently (10%) on prolonged stagnation without wasting compute");
    var single = expected.Romans.MutateSkill(2, .7);
    Check(single with { Defense = expected.Romans.Defense } == expected.Romans,
        "A defense-only mutation preserves all other parameters");
    for (int skill = 24; skill < 28; skill++)
    {
        var before = TrainingEvolution.Encode(expected.Romans);
        var after = TrainingEvolution.Encode(expected.Romans.MutateSkill(skill, .7));
        Check(after[skill] != before[skill] && after.Where((v, i) => i != skill && v != before[i]).Count() == 0
            && Math.Abs(TrainingEvolution.Encode(TrainingEvolution.Decode(after))[skill] - after[skill]) < 1e-8,
            "Strategic skill mutates independently and survives ES encoding");
    }
    var tacticalSkill = expected.Romans.MutateSkill(20, .7);
    Check(tacticalSkill.Tactics?.SiegePowerMultiplier != expected.Romans.Tactics?.SiegePowerMultiplier
        && tacticalSkill.Economy == expected.Romans.Economy,
        "MutateSkill can tune expanded tactical parameters individually");
    // Verify per-tribe separable CMA-ES batch update (champion-anchored + damped) and BoundsVersion migration.
    var esInit = TrainingEvolution.CreateEsState(default);
    var anchorVec = TrainingEvolution.Encode(default);
    var esSamples = Enumerable.Range(0, TrainingEvolution.EsBatchSize).Select(i =>
    {
        var vec = new double[TrainingEvolution.ParamCount];
        Array.Fill(vec, i < 4 ? 0.85 : 0.15);
        return new EsSample(vec, Fitness: i < 4 ? 1.8 : 0.2);
    }).ToArray();
    var esAfter = TrainingEvolution.UpdateEsDistribution(esInit, esSamples, anchorVec);
    Check(esAfter.Updates == 1 && esAfter.PendingMeanCheck && esAfter.Mean.All(v => v > 0.58)
        && esAfter.Sigma is >= 0.03 and <= 0.28, "Champion-anchored damped CMA-ES shifts mean toward winners with bounded sigma");
    var weakSamples = Enumerable.Range(0, TrainingEvolution.EsBatchSize).Select(_ =>
    {
        var vec = new double[TrainingEvolution.ParamCount];
        Array.Fill(vec, 0.90);
        return new EsSample(vec, Fitness: 1.35); // all worse than Champion anchor (1.50)
    }).ToArray();
    var esWeak = TrainingEvolution.UpdateEsDistribution(esInit, weakSamples, anchorVec);
    Check(!esWeak.PendingMeanCheck, "Losing ES batch skips wasted es-mean verification and anchors toward Champion");
    var staleEs = esInit with { BoundsVersion = 0, Updates = 5, Mean = new double[TrainingEvolution.ParamCount] };
    var migratedEs = TrainingEvolution.EnsureEs([staleEs], expected);
    Check(migratedEs[0].BoundsVersion == TrainingEvolution.CurrentBoundsVersion && migratedEs[0].Updates == 5
        && migratedEs[0].Mean.SequenceEqual(TrainingEvolution.Encode(expected.Romans)),
        "BoundsVersion migration re-encodes ES mean from Champion while preserving update count");
    // Verify automatic Champion benchmark right after promotion and direct-to-Validation for subsequent perturbations.
    Check(passedConfirmation.PendingBenchmark, "Promotion sets PendingBenchmark for an automatic Champion benchmark vs baseline");
    var benchState = progress;
    var benchTrial = benchState.Trials.Single(t => t.Method == "benchmark");
    Check(!benchState.PendingBenchmark && benchTrial.Validation == null && benchTrial.Weights == progress.Champion,
        "First post-promotion trial benchmarks the new Champion directly against baseline");
    for (int i = 0; i < TrainingProgress.BaselineSample; i++)
        benchState = benchState.Record(new(Wins: i < 48 ? 1 : 0, Losses: i < 48 ? 0 : 1), benchTrial.Id, clock.GetUtcNow(), [100, 50, -20, 80, 120]);
    Check(benchState.ChampionBaselineWins == 80 && benchState.ChampionTribes![0].Wins == 60
        && benchState.Benchmarks.Length == 1 && benchState.Benchmarks[0].BaselineWins == 48 && benchState.Benchmarks[0].BaselineGames == 60
        && benchState.Trials.All(t => t.Id != benchTrial.Id) && benchState.SincePromotion == 0,
        "Completed benchmark updates ChampionBaselineWins, ChampionTribes, and dedicated Benchmarks history without counting as stagnation");
    // Verify stale elites (> 400 generations old) are evicted automatically so ancient candidates do not freeze Elites/Cross.
    var ancientElite = new TrainingTrial(new TribalWeights().Mutate(0.1), new(55, 5), Id: 100, Validation: new(55, 25), Confirmation: new(140, 60));
    var modernTrial = new TrainingTrial(new TribalWeights().Mutate(0.2), new(35, 25), Id: 600, Validation: new(35, 44), Method: "es");
    var evictionState = new TrainingProgress { Generation = 600, Promotions = 5, Elites = [ancientElite], Trials = [modernTrial] };
    evictionState = evictionState.Record(new(Losses: 1), 600, clock.GetUtcNow());
    Check(evictionState.Elites.All(e => e.Id != 100) && evictionState.Elites.Any(e => e.Id == 600),
        "Stale elites older than 400 generations are automatically evicted");
    var esState = benchState with { Es = Enumerable.Range(0, 5).Select(i => i == 1 ? esAfter : esInit).ToArray() };
    var (meanTrial, afterMeanEs, startedBench) = TrainingEvolution.CreateWithEs(esState);
    Check(!startedBench && meanTrial.Method == "es-mean" && meanTrial.FocusTribe == 1 && meanTrial.Validation != null && !afterMeanEs[1].PendingMeanCheck,
        "Completed ES batch schedules an es-mean verification directly in Validation against the Champion");
    // Verify pure focused-tribe scoring (AddFocused) ignores coin-flip wins by symmetric non-focus tribes.
    var pGermCh = Guid.NewGuid(); var pGermOp = Guid.NewGuid(); var pMongOp = Guid.NewGuid();
    var focusPlayers = new Dictionary<Guid, RoomPlayer>
    {
        [pGermCh] = new(pGermCh, "G1", TribeType.Germans, "#fff", BotPersonality.Aggressive),
        [pGermOp] = new(pGermOp, "G2", TribeType.Germans, "#000", BotPersonality.Aggressive),
        [pMongOp] = new(pMongOp, "M1", TribeType.Mongols, "#f00", BotPersonality.Aggressive)
    };
    var focusResult = new MatchResult("CrownKeep", [pMongOp], [
        new RankSnapshot(pMongOp, 5000, 300, 2, 10, 0, 0, 0, false),
        new RankSnapshot(pGermCh, 2400, 0, 1, 5, 0, 0, 0, false),
        new RankSnapshot(pGermOp, 1800, 0, 1, 2, 0, 0, 0, false)
    ]);
    var focusedScore = new TrainingScore().AddFocused(focusResult, [pGermCh], focusPlayers, TribeType.Germans);
    Check(focusedScore.Wins == 1 && focusedScore.ScoreDifference == 1200,
        "Focused-tribe scoring awards a win when Challenger focused tribe outscores Opponent despite a symmetric other tribe winning FFA");
    // Verify per-tribe no-regression guard on all-tribe promotions AND rebasing concurrent single-tribe trials.
    var prevChamp = new TribalWeights().Mutate(0.2);
    var candAll = prevChamp.Mutate(0.5);
    var germOnly = TribalWeights.Build(t => t == TribeType.Germans ? prevChamp.Germans.Mutate(0.4) : prevChamp.For(t));
    var regGaps = new TribeScore[]
    {
        new(30, 22, 0, 3000), // Romans strong
        new(30, 10, 0, -2000), // Germans regressed (33.3% < 47%)
        new(30, 20, 0, 2000), // Greeks strong
        new(30, 21, 0, 2500), // Mongols strong
        new(30, 22, 0, 3000)  // Persians strong
    };
    var guardState = new TrainingProgress
    {
        Generation = 10, Promotions = 1, Champion = prevChamp,
        Trials =
        [
            new TrainingTrial(candAll, new(), 10, Validation: new(45, 35), Confirmation: new(117, 82), Method: "refine", VsChampionTribes: regGaps),
            new TrainingTrial(germOnly, new(), 11, Validation: new(10, 5), Method: "es", FocusTribe: (int)TribeType.Germans)
        ]
    };
    guardState = guardState.Record(new(Wins: 1), 10, clock.GetUtcNow(), [100, -100, 100, 100, 100]);
    Check(guardState.Champion.Romans == candAll.Romans && guardState.Champion.Germans == prevChamp.Germans,
        "No-regression guard promotes improved tribes while keeping Champion weights for any regressed tribe");
    var rebasedGermTrial = guardState.Trials.Single(t => t.Id == 11);
    Check(rebasedGermTrial.Weights.Germans == germOnly.Germans && rebasedGermTrial.Weights.Romans == candAll.Romans,
        "Promotion rebases in-flight single-tribe trials so concurrent tribe updates never clobber each other");
    var archive = new TrainingProgress();
    for (int wins = 0; wins < 12; wins++)
    {
        var trial = archive.Trials.Single() with { Baseline = new(wins, 59-wins) };
        archive = (archive with { Trials = [trial] }).Record(new(Losses: 1), trial.Id, clock.GetUtcNow()).AddCandidate();
    }
    Check(archive.Elites.Length == 10 && archive.Elites[0].Baseline.Wins == 11
        && archive.Elites[^1].Baseline.Wins == 2 && archive.SincePromotion == 12, "Retain only the ten best elites");
    var file = Path.GetTempFileName();
    try
    {
        File.WriteAllText(file, """{"Generation":207,"ChampionGeneration":147,"Completed":30928,"Promotions":3,"Champion":{"Romans":{"Economy":0.1}},"Trials":[{"Id":207,"Weights":{},"Baseline":{"Wins":62,"Losses":38},"Validation":{"Wins":59,"Losses":40}}]}""");
        var upgraded = TrainingProgress.Load(file).Record(new(Wins: 1),207,clock.GetUtcNow());
        Check(upgraded is { ChampionGeneration:147, Completed:30929, Promotions:3 } && upgraded.Champion.Romans.Economy == .1
            && upgraded.Trials.Single() is { Method:"legacy", Confirmation.Games:0 }, "Upgrade live asynchronous trials without auto-promoting");
        File.WriteAllText(file, """{"ConfirmationDifficulty":2,"Generation":207,"Completed":30928,"Promotions":3,"Champion":{"Romans":{"Economy":0.1,"Tactics":{"AttackDelay":30}}},"Trials":[{"Id":207,"Weights":{},"Baseline":{},"Validation":{"Wins":60},"Confirmation":{"Wins":80}}]}""");
        var upgradedStrategy = TrainingProgress.Load(file);
        Check(upgradedStrategy is { Completed: 30928, PendingBenchmark: true, Champion.Romans.Economy: .1 }
            && upgradedStrategy.Champion.Romans.Tactics is { Preservation: .5, Patience: .5, Opportunism: .5, LeaderPressure: .5 }
            && upgradedStrategy.Trials.Single() is { Id: 207, Validation.Games: 0, Confirmation: null },
            "Upgrade live training without losing champion or mixing incompatible results");
        var partialPair = new TrainingProgress().Record(new(Wins: 1), 1, clock.GetUtcNow(), slot: 1);
        partialPair.Save(file);
        var resuming = new BotTraining(clock) { Progress = TrainingProgress.Load(file) };
        resuming.Poll(local, false);
        resuming.Configure([new("local", 2)]);
        var reissued = resuming.Poll(local, false).Games;
        Check(reissued.Select(g => g.Slot).SequenceEqual([0, 2]), "Restart only reissues missing sides");

        upgraded.Save(file);
        Check(TrainingProgress.Load(file).Trials.Single().Confirmation?.Games == 0, "Resume a confirmation");
        File.WriteAllText(file, """{"Generation":208,"Completed":3456,"Trials":[{"Id":208,"Weights":{},"Baseline":{},"Validation":{"Wins":50},"Confirmation":{"Wins":111,"Losses":88}}]}""");
        var migrated = TrainingProgress.Load(file);
        Check(migrated.Completed == 3456 && migrated.Trials.Single() is { Confirmation.Games: 0, Validation.Wins: 50 },
            "Do not promote using an unfinished confirmation from the old Normal difficulty");
        migrated = migrated.Record(new(Wins: 1), 208, clock.GetUtcNow());
        migrated.Save(file);
        Check(TrainingProgress.Load(file).Trials.Single().Confirmation?.Games == 1, "Resume Hard confirmation results on restart");
        File.WriteAllText(file, """{"Generation":8,"Champion":{"Economy":0.13},"Candidate":{"Raid":0.08},"Baseline":{"Wins":4}}""");
        var legacy = TrainingProgress.Load(file);
        Check(legacy.Generation == 8 && legacy.Trials.Single().Baseline.Wins == 4 &&
            Enum.GetValues<TribeType>().All(t => legacy.Champion.For(t).Economy == .13
                && legacy.Trials.Single().Weights.For(t).Raid == .08 && legacy.Champion.For(t).Tactics == null),
            "Shared weights and unfinished evaluations survive migration");
        File.WriteAllText(file, """{"Generation":9,"Champion":{"Romans":{"Economy":0.14}},"Candidate":{"Germans":{"Raid":0.2}},"Baseline":{"Wins":62,"Losses":38},"Challenge":{"Wins":3}}""");
        var previous = TrainingProgress.Load(file);
        Check(previous.Trials.Single().Validation?.Wins == 3 && previous.Trials.Single().Weights.Germans.Raid == .2
            && previous.Champion.Romans.Economy == .14, "Single-candidate tribal validation survives upgrade");
        File.WriteAllText(file, """{"Generation":20,"Completed":2590,"Trials":[{"Weights":{},"Baseline":{"Wins":65,"Losses":35}}],"Finalist":0,"Challenge":{"Wins":45,"Losses":25}}""");
        var tail = new BotTraining(clock) { Progress = TrainingProgress.Load(file) };
        foreach (var worker in workers) tail.Poll(worker, false);
        int[] counts = [100,50,20,10];
        tail.Configure(workers.Select((w,i) => new TrainingSettings(w.Name,counts[i])).ToArray());
        var plans = workers.Select(w => tail.Poll(w,false)).ToArray();
        var assigned = plans.SelectMany(w => w.Games).ToArray();
        Check(plans.Select(w => w.Games.Length).SequenceEqual(counts) && assigned.Count(g => g.Validation) == 10
            && assigned.Length == 180 && tail.Progress.Completed == 2590, "Fill 170 slots alongside final ten games");
        File.WriteAllText(file, """{"Generation":7,"Trials":[{"Weights":{},"Baseline":{"Wins":60,"Losses":40}},{"Weights":{},"Baseline":{"Wins":70,"Losses":30}}],"Finalist":1,"Challenge":{"Wins":42,"Losses":37}}""");
        var overlap = new BotTraining(clock) { Progress = TrainingProgress.Load(file) };
        overlap.Progress = overlap.Progress with { Trials = overlap.Progress.Trials.Select(t => t.Id == 7
            ? t with { Validation = new(43,37), Confirmation = new(117,82) } : t).ToArray() };
        overlap.Poll(local, false);
        overlap.Configure([new("local",80)]);
        var oldPlan = overlap.Poll(local, false);
        Check(oldPlan.Games.Count(g => g.Trial == 7) == 1 && oldPlan.Games.Count(g => g.Trial == 8) == 79,
            "Preserve the unfinished finalist and other qualified baselines");
        var retry = overlap.Poll(local with { Results = Scores(oldPlan,80) },false);
        Check(overlap.Progress.Completed == 1 && overlap.Progress.ChampionBaselineWins == 70
            && retry.Games.All(g => g.Validation && g.Trial == 8) && !retry.Games.Intersect(oldPlan.Games).Any(),
            "Discard obsolete results later in the same report");
        tail.Progress.Save(file);
        var resumed = TrainingProgress.Load(file);
        Check(resumed.Trials.SequenceEqual(tail.Progress.Trials), "Concurrent samples survive restart");
        progress.Save(file);
        var restored = TrainingProgress.Load(file);
        Check(restored.Previous.Single().Id == 0 && restored.Elites.Length == 3
            && restored.Methods.Values.Sum(m => m.Finished) == 3, "Persist genetic archive and counters");
        Check(restored.Champion == expected && restored.Trials.Single().Weights == progress.Trials.Single().Weights && restored.History.Last().Promoted, "Restore evolution state");
    }
    finally { File.Delete(file); }
    if (args.Contains("--evolution"))
    {
        var mutated = new TribalWeights().Mutate();
        var profiles = Enum.GetValues<TribeType>().Select(mutated.For).ToArray();
        Check(profiles.Distinct().Count() == 5 && profiles.All(p => p.Tactics != null), "Independent mutations for five tribes");
        var tactics = mutated.Romans.Tactics! with
        {
            AttackDelay = 30, AttackInterval = 15, ReserveShare = .30,
            CavalryShare = .50, SpearShare = .40, Wall = .2, Stable = -.1
        };
        Check(!tactics.CanAttack(329, 300, 0) && tactics.CanAttack(330, 300, 0)
            && !tactics.CanAttack(344, 300, 330) && tactics.CanAttack(345, 300, 330), "Respect protection and attack spacing");
        Check(tactics.BuildingPriority(BuildingType.Wall) == .2 && tactics.BuildingPriority(BuildingType.Stable) == -.1,
            "Distinct building priorities");
        var personality = BotPersonalityProfile.Resolve(candidate, BotPersonality.Aggressive);
        var trained = (mutated.Romans with { Tactics = tactics }).Apply(personality);
        Check(trained.HomeReserve(100, false) == 30 && trained.HomeReserve(100, true) == 0
            && trained.HomeReserve(10, false) == 4 && personality.HomeReserve(100, false) == 4, "Learned reserve, emergency, floor and baseline");
        var village = new VillageEconomy(candidate, TribeType.Romans, new(500, 500));
        village.ReplaceGarrison([
            new(BaseUnit.Create(GameCatalog.Units["romans-heavycavalry"]), 20),
            new(BaseUnit.Create(GameCatalog.Units["romans-spearman"]), 30),
            new(BaseUnit.Create(GameCatalog.Units["romans-swordsman"]), 50)
        ]);
        var roster = village.Garrison();
        var expedition = new Army(candidate, village.Village.Position, village.Village.Id, roster);
        void CheckArmyTotals()
        {
            var stacks = expedition.Troops;
            Check(expedition.TroopCount == stacks.Sum(t => t.Count)
                && expedition.Capacity == stacks.Sum(t => (double)t.Count * t.Unit.CarryCapacity)
                && expedition.Upkeep == stacks.Sum(t => t.Count * t.Unit.WheatUpkeep) / 60
                && expedition.Speed == (stacks.Count == 0 ? 0 : stacks.Min(t => t.Unit.Speed)),
                "Army totals follow the current roster");
        }
        CheckArmyTotals();
        expedition.Troops = [roster[0]];
        CheckArmyTotals();
        expedition.Troops = [];
        CheckArmyTotals();

        var mixed = FormationPlanner.PlanFormation(village, new(510, 500), FormationPurpose.OasisCapture, 40, 10, 30, tactics: tactics)!;
        Check(mixed.Units["romans-heavycavalry"] == 20 && mixed.Units["romans-spearman"] == 8 &&
            mixed.Units["romans-swordsman"] == 12, "Learned cavalry share and infantry mix");
        var limited = FormationPlanner.PlanFormation(village, new(510, 500), FormationPurpose.OasisCapture, 100, 10, 30,
            tactics: tactics with { CavalryShare = 1 })!;
        Check(limited.Profile.TotalFighters == 70 && limited.Units["romans-heavycavalry"] == 20, "Fill shortages and keep reserves");
        var raid = FormationPlanner.PlanFormation(village, new(510, 500), FormationPurpose.FastRaid, 15, 10, 30,
            tactics: tactics with { CavalryShare = 0 })!;
        Check(raid.Units["romans-heavycavalry"] == 15, "Fast raids stay mounted and count infantry left at home");

        // Stat-aware defensive specialist exclusion across all tribes (e.g. Greek Infantry/Phalanx and all Spearmen).
        Check(Warzone.AI.Spatial.CombatEstimator.IsDefensiveSpecialist(GameCatalog.Units["greeks-infantry"])
            && Warzone.AI.Spatial.CombatEstimator.IsDefensiveSpecialist(GameCatalog.Units["greeks-spearman"])
            && Warzone.AI.Spatial.CombatEstimator.IsDefensiveSpecialist(GameCatalog.Units["romans-spearman"])
            && Warzone.AI.Spatial.CombatEstimator.IsDefensiveSpecialist(GameCatalog.Units["persians-spearman"])
            && !Warzone.AI.Spatial.CombatEstimator.IsDefensiveSpecialist(GameCatalog.Units["greeks-swordsman"])
            && !Warzone.AI.Spatial.CombatEstimator.IsDefensiveSpecialist(GameCatalog.Units["greeks-lightcavalry"])
            && !Warzone.AI.Spatial.CombatEstimator.IsDefensiveSpecialist(GameCatalog.Units["romans-infantry"]),
            "Unit stat classifier identifies defensive specialists vs real attackers across all tribes");
        var greekCity = new VillageEconomy(candidate, TribeType.Greeks, new(500, 500));
        greekCity.ReplaceGarrison([
            new(BaseUnit.Create(GameCatalog.Units["greeks-infantry"]), 40),
            new(BaseUnit.Create(GameCatalog.Units["greeks-spearman"]), 30),
            new(BaseUnit.Create(GameCatalog.Units["greeks-swordsman"]), 15),
            new(BaseUnit.Create(GameCatalog.Units["greeks-lightcavalry"]), 10)
        ]);
        var greekAttack = FormationPlanner.PlanFormation(greekCity, new(510, 500), FormationPurpose.FieldAssault, 50, 10, 30, tactics: tactics)!;
        Check(!greekAttack.Units.ContainsKey("greeks-infantry") && !greekAttack.Units.ContainsKey("greeks-spearman")
            && greekAttack.Units["greeks-swordsman"] == 15 && greekAttack.Units["greeks-lightcavalry"] == 10,
            "Offensive assaults exclude defensive specialists and count them toward home reserve");
        var greekDefense = FormationPlanner.PlanFormation(greekCity, new(510, 500), FormationPurpose.Defense, 40, 10, 10)!;
        Check(greekDefense.Units.ContainsKey("greeks-spearman"),
            "Defense formations still prioritize defensive specialists");
        var pureDefGarrison = Warzone.AI.Spatial.CombatEstimator.FromUnitCounts(new Dictionary<string, int>
        {
            ["greeks-infantry"] = 50, ["greeks-spearman"] = 50
        });
        Check(pureDefGarrison.EffectiveCombatPower > 0 && pureDefGarrison.OffensiveCombatPower == 0,
            "Pure defensive garrison reports zero OffensiveCombatPower so it does not trigger premature AllInSiege");

        var match = TrainingMatch.Create(progress, progress.Generation);
        var longBenchmark = TrainingMatch.Create(progress, progress.Generation, seed: 4244);
        Check(longBenchmark.Room.Settings is { DurationMinutes: 60, ShieldMinutes: 5, CastleUnlockMinutes: 45, BotDifficulty: BotDifficulty.Hard },
            "Hard benchmark includes standard one-hour games with protection");
        var screening = new TrainingProgress();
        Check(TrainingMatch.Create(screening, 1).Room.Settings.BotDifficulty == BotDifficulty.Normal,
            "Initial screening stays on Normal");
        var finalist = progress.Trials.Single(t => t.Id == progress.Generation) with { Validation = new(50, 30), Confirmation = new() };
        var hardMatch = TrainingMatch.Create(progress with { Trials = [finalist] }, finalist.Id, seed: 4242);
        Check(match.Room.Settings.BotDifficulty == BotDifficulty.Hard && hardMatch.Room.Players.Values.All(
            p => hardMatch.Room.BotDifficultyFor(p.Id) == BotDifficulty.Hard), "Confirm candidates against the champion on Hard");
        hardMatch.StepsLeft = 8;
        hardMatch.AdvanceUntilBatch(batch: false);
        Check(hardMatch.Room.Players.Values.All(p =>
            hardMatch.Room.BotOrchestrator.GetOrCreateBlackboard(p.Id).MilitaryDecisionCount == 4),
            "Both sides make decisions every half-second during confirmation");
        hardMatch.StepsLeft = (int)(hardMatch.Room.Settings.DurationMinutes * 60 / GameLoop.StepSeconds);
        hardMatch.AdvanceUntilBatch(batch: false);
        Check(hardMatch.Room.Result is { } hardResult && hardMatch.Finish(Guid.NewGuid(), hardResult).Score.Games == 1,
            "A full Hard confirmation match finishes and scores once");
        var mirrorA = TrainingMatch.Create(progress, progress.Generation, seed: 4242, swap: false, focusTribe: -1);
        var mirrorB = TrainingMatch.Create(progress, progress.Generation, seed: 4242, swap: true, focusTribe: -1);
        Check(mirrorA.Room.Players.Keys.OrderBy(x => x).SequenceEqual(mirrorB.Room.Players.Keys.OrderBy(x => x))
            && mirrorA.Challengers.Intersect(mirrorB.Challengers).Count() == 0
            && mirrorA.Challengers.Union(mirrorB.Challengers).Count() == 8,
            "Mirrored seed pairs keep identical players/map while swapping challenger sides");
        var focused = TrainingMatch.Create(progress, progress.Generation, seed: 5151, swap: false, focusTribe: (int)TribeType.Germans);
        Check(focused.Room.Players.Values.Count(p => p.Tribe == TribeType.Germans) == 4
            && focused.Room.Players.Values.Count(p => p.Tribe == TribeType.Germans && focused.Challengers.Contains(p.Id)) == 2,
            "Focused single-tribe match allocates two mirrored pairs to the target tribe alongside two other tribes");
        var batched = Enumerable.Range(0, 12).Select(i => TrainingMatch.Create(progress, progress.Generation)).ToArray();
        using var devices = new WorkerDevices(NullLogger.Instance);
        if (devices.Get(0) is { } gpu)
        {
            foreach (var m in batched) m.StepsLeft = 20;
            while (batched.Any(m => m.StepsLeft > 0 || m.Map.Pending))
            {
                foreach (var m in batched)
                {
                    m.AdvanceUntilBatch();
                    if (m.Map.Pending) gpu.Queue(m.Map);
                }
                gpu.Flush();
            }
            Check(!gpu.Failed && gpu.Batches > 0 && gpu.Rooms > gpu.Batches, "GPU batches contain multiple rooms");
            Check(batched.All(m => m.Room.ElapsedSeconds == 5 && !m.Map.Pending && m.Map.Accelerated),
                "Batch boundaries preserve all 20 simulation steps");
            foreach (var m in batched)
            {
                var map = m.Map;
                var target = map.Nodes[map.VillageCount];
                var homes = m.Room.World!.ReadVillages.Values.Where(v => !v.Ruined).ToList();
                var distance = Warzone.AI.Domains.MilitaryHelpers.DistanceToNearestOwnedVillage(homes, target.Position, out var home);
                Check(map.TryTarget(homes, target.Id, out var chosen, out var score) && chosen == home &&
                    Math.Abs(distance - score.Distance) < 1e-7 &&
                    Math.Abs(score.Weight - Warzone.AI.Core.UtilityCurves.InverseLinear(distance,250,2200)) < 1e-10,
                    "GPU village rows and oasis scores match the CPU in each room");
            }
            foreach (var m in batched) { m.Room.AdminSetSpeed(10); m.Room.Advance(GameLoop.StepSeconds); }
            Check(batched.All(m => m.Room.ElapsedSeconds == 7.5 && !m.Map.Accelerated), "CPU switch refreshes all map caches");
        }
        using (var pipeline = new TrainingPipeline(NullLogger.Instance))
        {
            var job = new TrainingJob(Guid.NewGuid(),progress.Generation,false);
            var settings = new TrainingSettings("local",1,0,2,Dedicated:true);
            WorkPlan plan = new(settings,[job],progress,true);
            pipeline.Apply(plan,null,4,false);
            var clean = new WorkerMetrics(4,[]);
            Check(SpinWait.SpinUntil(() => pipeline.Report(clean,-1,0).Results.Length > 0, TimeSpan.FromSeconds(20)),
                "Simulation finishes independently while the coordinator is idle");
            var delivery = pipeline.Report(clean,-1,12);
            Check(delivery.Results.Single().Id == job.Id && delivery.Metrics.Profile is
                { Protected: false, ThreadLimit: 1, PendingResults: 1, PollMs: 12 }, "Retain results and profile until acknowledged");
            pipeline.Apply(plan,null,4,false);
            Check(pipeline.Report(clean,-1,0).Results.Single().Id == job.Id, "Stale plan cannot restart a completed lease");
            pipeline.Apply(new(settings with {Count=0},[],null,false),null,4,false);
            Check(pipeline.Report(clean,-1,0).Results.Length == 0, "Discard acknowledged or revoked leases");
        }
        Check(match.Room.Players.Values.GroupBy(p => p.Tribe).All(pair => pair.Count() == 2
            && pair.Count(p => match.Challengers.Contains(p.Id)) == 1 && pair.Select(p => p.Personality).Distinct().Count() == 1),
            "Mirror tribes and personalities across competing versions");
        Check(match.Challengers.Count == 4 && match.Room.Players.Count == 8, "Balanced assignment");
        match.Room.AdminSetSpeed(20);
        for (int i = 0; i < 360 && match.Room.Result == null; i++) match.Room.Advance(GameLoop.StepSeconds);
        Check(match.Room.Result != null, "Complete real training match");
        var profile = match.Room.Timings!;
        Console.WriteLine($"Training ticks: economy {profile.Economy}, world {profile.World}, bots {profile.Bots} (spatial {profile.Spatial})");
        var final = match.Room.Result!;
        var finished = match.Finish(Guid.NewGuid(), final);
        Check(finished.TribeGaps!.Count(g => g != null) == 4 && finished.TribeGaps!.Sum() == finished.Score.ScoreDifference,
            "Per-tribe scores reconcile to total in a real match");
        var other = match.Room.Players.Keys.Except(match.Challengers).ToHashSet();
        Check(new TrainingScore().Add(final, match.Challengers).AverageScoreGap ==
            -new TrainingScore().Add(final, other).AverageScoreGap, "Score gap is relative to candidate group");
        Console.WriteLine($"Passed {checks} evolution checks.");
        return;
    }
}
if (args.Contains("--ai"))
{
    checks += AiCoreChecks.Run();
    Console.WriteLine($"Passed {checks} consolidated AI core & regression checks.");
    return;
}
if (args.Contains("--living"))
{
    checks += LivingWorldChecks.Run();
    checks += AdminSpectatorChecks.Run();
    checks += SocialChecks.Run();
    Console.WriteLine($"Passed {checks} living-world/social/admin checks.");
    return;
}
if (args.Contains("--bugfix"))
{
    checks += WarfareChecks.Run();
    checks += OasisSiegeChecks.Run();
    checks += CityObjectiveChecks.Run();
    checks += SocialChecks.Run();
    checks += CampChecks.Run();
    checks += BugFixChecks.Run();
    Console.WriteLine($"Passed {checks} bugfix/core checks.");
    return;
}
if (args.Contains("--targeted"))
{
    checks += WarfareChecks.Run();
    checks += OasisSiegeChecks.Run();
    checks += MultiArmyChecks.Run();
    checks += CityObjectiveChecks.Run();
    checks += SocialChecks.Run();
    checks += CampChecks.Run();
    checks += BugFixChecks.Run();
    Console.WriteLine($"Passed {checks} targeted game checks.");
    return;
}
if (!args.Contains("--suites"))
{
Reject(() => new RoomSettings(Capacity: 7).Validate(), "settings");
Reject(() => new RoomSettings(DurationMinutes: 1000).Validate(), "settings");
Reject(() => new RoomSettings(CastleUnlockMinutes: 0).Validate(), "settings");
Reject(() => new RoomSettings(CastleUnlockMinutes: 1000).Validate(), "settings");
Reject(() => new RoomSettings(ShieldMinutes: 3).Validate(), "settings");

var defaultSettings = new RoomSettings();
Check(defaultSettings.DurationMinutes == 60 && defaultSettings.CastleUnlockMinutes == 45, "Default settings are 60m duration and 45m castle unlock.");
new RoomSettings(DurationMinutes: 999, CastleUnlockMinutes: 999).Validate();

var customCastleRoom = new GameRoom(Guid.NewGuid(), "Host", TribeType.Romans, "Custom Castle",
    new RoomSettings(Capacity: 8, DurationMinutes: 999, ShieldMinutes: 0, ResourceSpeed: 1, BotCount: 7, BotDifficulty.Normal, CastleUnlockMinutes: 2), DateTimeOffset.UtcNow);
customCastleRoom.SetReady(customCastleRoom.HostId, true);
customCastleRoom.Start(customCastleRoom.HostId, _ => true);
Advance(customCastleRoom, 119);
Check(!customCastleRoom.Snapshot(customCastleRoom.HostId, _ => true).World!.Warfare!.Castle.Active, "Crown Keep stays closed before custom unlock time.");
Advance(customCastleRoom, 1);
Check(customCastleRoom.Snapshot(customCastleRoom.HostId, _ => true).World!.Warfare!.Castle.Active, "Crown Keep opens at custom unlock time.");
Reject(() => new RoomSettings(ResourceSpeed: double.NaN).Validate(), "settings");
Reject(() => new RoomSettings(BotCount: 8).Validate(), "settings");
var lobby = NewRoom();
Reject(() => lobby.Start(Guid.NewGuid(), _ => true), "host_only");
Reject(() => lobby.Start(lobby.HostId, _ => true), "not_ready");
Reject(() => lobby.Join(Guid.NewGuid(), "Extra", TribeType.Greeks), "full");
lobby.SetReady(lobby.HostId, true);
lobby.Configure(lobby.HostId, new(BotCount: 0));
Check(!lobby.Snapshot(lobby.HostId, _ => true).Players[0].Ready, "Settings must reset readiness");
lobby.SetReady(lobby.HostId, true);
Reject(() => lobby.Start(lobby.HostId, _ => true), "minimum_players");
var twoPlayerLobby = NewRoom(bots: 1);
twoPlayerLobby.SetReady(twoPlayerLobby.HostId, true);
twoPlayerLobby.Start(twoPlayerLobby.HostId, _ => true);
Check(twoPlayerLobby.Snapshot(twoPlayerLobby.HostId, _ => true).Players.Length == 2, "Two participants can start");
lobby.Configure(lobby.HostId, new(BotCount: 6));
lobby.SetReady(lobby.HostId, true);
var guest = Guid.NewGuid();
lobby.Join(guest, "Guest", TribeType.Greeks);
lobby.SetReady(guest, true);
Reject(() => lobby.Start(lobby.HostId, id => id != guest), "not_ready");
lobby.Start(lobby.HostId, _ => true);
Check(lobby.Snapshot(guest, _ => true).Players.Length == 8, "Eight participants");
Reject(() => lobby.Configure(lobby.HostId, new()), "lobby_only");
Reject(() => lobby.Join(Guid.NewGuid(), "Late", TribeType.Greeks), "lobby_only");
Reject(() => lobby.Leave(guest), "running");
var target = Economy(lobby).Targets.First(x => x.Kind == "Building");
var foreign = lobby.Execute(guest, new(Guid.NewGuid(), CommandKind.Upgrade, target.Id));
Check(!foreign.Accepted && foreign.Code == "not_owned", "Reject another player's target");
Check(Economy(lobby).Jobs.Length == 0 && Economy(lobby).Resources.Wood == 1500, "Rejected command has no effects");
var request = new GameCommand(Guid.NewGuid(), CommandKind.Upgrade, target.Id);
Check(lobby.Execute(lobby.HostId, request).Accepted, "Accept owned upgrade");
var paid = Economy(lobby).Resources;
Check(paid.Wood == 1500 - target.UpgradeCost!.Value.Wood, "Charge exact upgrade cost");
Check(lobby.Execute(lobby.HostId, request).Accepted && Economy(lobby).Resources == paid && Economy(lobby).Jobs.Length == 0 && Economy(lobby).Targets.Single(t=>t.Id==target.Id).Level==2, "Duplicate is idempotent");
Check(lobby.Execute(lobby.HostId, request with { Kind = CommandKind.Train }).Code == "request_conflict", "Request ID cannot change payload");
Check(Command(lobby, CommandKind.Upgrade, Economy(lobby).Targets.Last(x=>x.Kind=="Building").Id).Accepted, "Different buildings upgrade immediately without a construction lane");
Check(Economy(lobby).Targets.Single(x=>x.Id==target.Id).Level==2&&Economy(lobby).Jobs.Length==0,"Upgrade is visible before the next tick");

var trainingRoom = Running(TribeType.Germans);
var training = Economy(trainingRoom).Targets.First(x => x.Kind == "Training");
Check(training.TrainingCost!.Value.Wood == 12 && Math.Abs(training.TrainingSeconds!.Value - 4 * GameCatalog.Tribes[TribeType.Germans].Bonuses.TrainingTimeMultiplier) < .001, "German training bonuses applied once");
Check(Command(trainingRoom, CommandKind.Train, training.Id, 0).Code == "quantity", "Reject zero batch");
Check(Command(trainingRoom, CommandKind.Train, training.Id, 101).Code == "quantity", "Reject oversized batch");
Check(Command(trainingRoom, CommandKind.Train, training.Id, 100).Code == "resources", "Insufficient funds rejected");
Advance(trainingRoom, 650);
Check(Command(trainingRoom, CommandKind.Train, training.Id, 2).Accepted, "Start batch");
Check(Economy(trainingRoom).Garrison.Values.Sum() == 22, "No instant troops");
var spearman = Economy(trainingRoom).Targets.Single(x => x.UnitId == "germans-spearman");
Check(Command(trainingRoom, CommandKind.Upgrade, Economy(trainingRoom).Targets.Single(t=>t.Name=="Barracks").Id).Code == "main_hall", "Buildings cannot exceed Main Hall level");
for(var level=2;level<=6;level++) Check(Command(trainingRoom, CommandKind.Upgrade, Economy(trainingRoom).Targets.Single(t=>t.Name=="MainHall").Id).Accepted, "Upgrade Main Hall for spearmen unlock");
for(var level=2;level<=5;level++) Check(Command(trainingRoom, CommandKind.Upgrade, Economy(trainingRoom).Targets.Single(t=>t.Name=="Barracks").Id).Accepted, "Upgrade barracks toward spearmen unlock");
Check(Command(trainingRoom, CommandKind.Upgrade, Economy(trainingRoom).Targets.Single(t=>t.Name=="Barracks").Id).Accepted, "Unlock spearmen at barracks level six");
Check(Command(trainingRoom, CommandKind.Train, spearman.Id).Accepted, "Shared barracks lane queues additional batch in waiting queue");
Check(Economy(trainingRoom).Jobs.Length == 2 && Economy(trainingRoom).Jobs[1].StartedAt >= Economy(trainingRoom).Jobs[0].CompletesAt, "Queued batch starts after active batch finishes");
Check(Economy(trainingRoom).Targets.Single(x => x.UnitId == "germans-scout").TrainingBuilding == "Barracks", "Foot scouts train in the Barracks");
var wagon = Economy(trainingRoom).Targets.Single(x => x.UnitId == "germans-wagon");
Check(Command(trainingRoom, CommandKind.Train, wagon.Id).Accepted, "Independent stable lane");
Advance(trainingRoom, 20);
Check(Economy(trainingRoom).Garrison.Values.Sum() == 26, "Training completion adds all queued batches sequentially");

var autoRoom = Running(passive: true);
Advance(autoRoom, 650);
for(var level=2;level<=6;level++) Check(Command(autoRoom, CommandKind.Upgrade, Economy(autoRoom).Targets.Single(t=>t.Name=="MainHall").Id).Accepted, "Raise Main Hall cap for auto lane checks");
for(var level=2;level<=6;level++) Check(Command(autoRoom, CommandKind.Upgrade, Economy(autoRoom).Targets.Single(t=>t.Name=="Barracks").Id).Accepted, "Unlock spearmen for auto lane checks");
Advance(autoRoom, 800);
for(var level=2;level<=6;level++) Check(Command(autoRoom, CommandKind.Upgrade, Economy(autoRoom).Targets.Single(t=>t.Name=="Stable").Id).Accepted, "Unlock light cavalry for auto lane checks");
Advance(autoRoom, 120);
var autoLimit = Economy(autoRoom).AutoSlots;
var autoTargets = Economy(autoRoom).Targets.Where(t=>t.Kind=="Training" && t.Unlocked).Take(autoLimit + 1).ToArray();
foreach (var item in autoTargets.Take(autoLimit)) Check(Command(autoRoom, CommandKind.SetAutoQueue, item.Id).Accepted, "Roman auto slot");
Check(Command(autoRoom, CommandKind.SetAutoQueue, autoTargets[autoLimit].Id).Code == "auto_slots", "Enforce auto limit");
Check(Economy(autoRoom).Jobs.Length == 0, "Auto does not bypass simulation clock");
autoRoom.Advance(.25);
Check(Economy(autoRoom).Jobs.Length >= 2, "Automatic training respects the facility lanes");
var active = Economy(autoRoom).Jobs[0].TargetId;
foreach (var item in autoTargets.Take(autoLimit)) Command(autoRoom, CommandKind.SetAutoQueue, item.Id, enabled: false);
Advance(autoRoom, 120);
Check(Economy(autoRoom).Garrison.Values.Sum() > 22 && Economy(autoRoom).Jobs.Length == 0, "Disabling auto preserves paid work but stops repeats");
var autoTraining = Economy(autoRoom).Targets.First(x => x.Kind == "Training");
Command(autoRoom, CommandKind.SetAutoQueue, autoTraining.Id);
Advance(autoRoom, 90);
Check(Economy(autoRoom).Garrison.Values.Sum() >= 30, "Auto training repeats batches");

var normal = Running(TribeType.Greeks);
var persian = Running(TribeType.Persians);
Advance(normal, 1); Advance(persian, 1);
Check(Economy(normal).Resources.Wood == (long)(1500 + 4 * Biomes.Multiplier(Economy(normal).Biome, ResourceType.Wood)) && Economy(persian).Resources.Wood == (long)(1500 + 4.8 * Biomes.Multiplier(Economy(persian).Biome, ResourceType.Wood)), "Fractional production rounds only at snapshot");
Advance(normal, 4); Advance(persian, 4);
Check(Economy(normal).Resources.Wood == (long)(1500 + 20 * Biomes.Multiplier(Economy(normal).Biome, ResourceType.Wood)) && Economy(persian).Resources.Wood == (long)(1500 + 24 * Biomes.Multiplier(Economy(persian).Biome, ResourceType.Wood)), "Persian production bonus preserves fractional accrual");
Check(Economy(normal).AutoSlots == 3, "Non-Roman base slots");
Advance(normal, 596);
Check(normal.Snapshot(normal.HostId, _ => true).ShieldRemainingSeconds == 0, "Shield expires");
Check(normal.Snapshot(normal.HostId, _ => true).Phase == "Expansion", "Expansion starts at ten minutes");
Advance(normal, 299);
Check(normal.Snapshot(normal.HostId, _ => true).Phase == "Finale", "Final phase starts with fifteen minutes left");
Advance(normal, 900);
Check(normal.Status == RoomStatus.Finished && normal.ElapsedSeconds == 1800, "Match ends at configured duration");
var ended = Economy(normal).Resources;
Check(Command(normal, CommandKind.Upgrade, Economy(normal).Targets[0].Id).Code == "not_running", "No spending after finish");
Advance(normal, 10);
Check(Economy(normal).Resources == ended && normal.ElapsedSeconds == 1800, "Finished simulation freezes");
Check(ended.Wood <= Economy(normal).Capacity, "Storage cap enforced");
var bot = normal.Snapshot(normal.HostId, _ => true).Players.First(x => x.IsBot);
var botEconomy = normal.Snapshot(bot.Id, _ => true).Economy!;
Check(botEconomy.Targets.Count(x => x.Kind == "Building" && x.Level > 1) >= 4, "Bots develop through command interface across multiple buildings");
Check(botEconomy.Targets.Any(x => x.Kind == "Training" && x.RequiredBuildingLevel > 1 && x.Unlocked), "Bots upgrade military facilities to unlock higher-tier units");
Check(!botEconomy.Targets.Any(x => x.Auto && (x.UnitId!.EndsWith("-wagon") || x.UnitId.EndsWith("-scout"))), "Bots reserve auto-queue slots for combat units");

var manualTime = new ManualTime();
var server = new GameServer(manualTime, NullLogger<GameServer>.Instance);
var user = Guid.NewGuid();
server.Connect("first", user);
var roomView = server.Create(user, "Host", TribeType.Romans, "Server", new());
server.Ready(user, true);
server.Start(user);
var serverTarget = server.Resume(user)!.Economy!.Targets[0];
var concurrentRequest = new GameCommand(Guid.NewGuid(), CommandKind.Upgrade, serverTarget.Id);
Parallel.For(0, 20, _ => server.Execute(user, concurrentRequest));
Check(server.Resume(user)!.Economy!.Targets.Single(t=>t.Id==serverTarget.Id).Level == 2, "Concurrent duplicate commands apply one upgrade");
Check(server.Resume(user)!.Economy!.Resources.Wood == 1500 - serverTarget.UpgradeCost!.Value.Wood, "Concurrent debit is atomic");
server.Disconnect("first");
server.Tick(.25);
Check(!server.Resume(user)!.Players.First(x => x.Id == user).Online, "Disconnect updates presence");
server.Connect("second", user);
Check(server.Resume(user)!.Id == roomView.Id && server.Resume(user)!.Economy!.Targets.Single(t => t.Id == serverTarget.Id).Level == 2, "Reconnect restores existing state");
Check(server.Resume(Guid.NewGuid()) is null, "Unknown identity cannot resume another player");
var otherUser = Guid.NewGuid();
server.Connect("other", otherUser);
var otherRoom = server.Create(otherUser, "Other", TribeType.Greeks, "Other", new());
Check(otherRoom.Id != roomView.Id && server.Deliveries().Length == 2, "Rooms are isolated");
Check(server.Deliveries().All(x => x.Connections.Length == 1 && x.Snapshot.You == (x.Connections[0] == "second" ? user : otherUser)), "Private snapshots route to their owner");
server.Disconnect("second");
manualTime.Advance(TimeSpan.FromMinutes(11));
server.Tick(.25);
Check(server.Resume(user) is null && server.Resume(otherUser) is not null, "Cleanup expires fully disconnected rooms only");
server.Ready(otherUser, true);
server.Start(otherUser);
Check(server.Resume(otherUser)!.Status == RoomStatus.Running, "Other room is running");
server.Leave(otherUser);
Check(server.Resume(otherUser) is null, "Leaving a running match via GameServer clears active membership so player returns to main menu");
var freshRoom = server.Create(otherUser, "Other", TribeType.Greeks, "Fresh", new());
Check(freshRoom.Id != otherRoom.Id && server.Resume(otherUser)!.Id == freshRoom.Id, "Player can immediately start a new match after leaving");
for (var i = 0; i < 20; i++) server.CheckRate("other");
Reject(() => server.CheckRate("other"), "rate_limit");
manualTime.Advance(TimeSpan.FromSeconds(1));
server.CheckRate("other");
checks++;
var transfer = NewRoom(bots: 6);
var successor = Guid.NewGuid();
transfer.Join(successor, "Successor", TribeType.Mongols);
transfer.Leave(transfer.HostId);
Check(transfer.HostId == successor, "Host transfers on explicit lobby departure");
var expeditionRoom = Running(passive: true);
var homeId = Economy(expeditionRoom).VillageId;
var expeditionHost = expeditionRoom.HostId;
WorldSnapshot World(GameRoom room) => room.Snapshot(room.HostId, _ => true).World!;
ArmySnapshot OwnArmy(GameRoom room) => World(room).Armies.First(x => x.OwnerId == room.HostId);
var dispatch = new GameCommand(Guid.NewGuid(), CommandKind.DispatchArmy, homeId, 10, true, LogisticsWorld.MapCenter + LogisticsWorld.SettlementRadius - 200, LogisticsWorld.MapCenter, "romans-infantry", 1, 2);
var initialFood = Economy(expeditionRoom).Resources.Wheat;
Check(expeditionRoom.Execute(expeditionHost, dispatch with { RequestId = Guid.NewGuid(), X = LogisticsWorld.MapMaximum + 1 }).Code == "bounds", "Reject outside-map destination");
Check(expeditionRoom.Execute(expeditionHost, dispatch with { RequestId = Guid.NewGuid(), UnitId = "greeks-infantry" }).Code == "unit", "Reject foreign tribe unit");
Check(Economy(expeditionRoom).Resources.Wheat == initialFood, "Rejected expedition does not charge food");
Check(expeditionRoom.Execute(expeditionHost, dispatch).Accepted, "Dispatch with troops and loaded wagon");
Check(Economy(expeditionRoom).Garrison.Values.Sum() == 11, "Dispatched troops leave the garrison");
var armyId = OwnArmy(expeditionRoom).Id;
Check(expeditionRoom.Execute(expeditionHost, dispatch).Accepted && World(expeditionRoom).Armies.Length == 1, "Dispatch replay cannot clone armies");
var starting = OwnArmy(expeditionRoom).Position;
var loadedFood = OwnArmy(expeditionRoom).Wheat;
var armySpeed = OwnArmy(expeditionRoom).Speed;
expeditionRoom.Advance(.25);
var next = OwnArmy(expeditionRoom).Position;
Check(LogisticsWorld.Distance(starting, next) > 0 && LogisticsWorld.Distance(starting, next) <= armySpeed * .25 + 0.001, "Server movement obeys unit speed");
Check(OwnArmy(expeditionRoom).Wheat < loadedFood, "Marching consumes loaded wheat");
Check(expeditionRoom.Execute(expeditionHost, new(Guid.NewGuid(), CommandKind.ConfigureSupply, armyId, SourceVillageId: Guid.NewGuid())).Code == "not_owned", "Reject foreign supply village");
var enemyId = expeditionRoom.Snapshot(expeditionHost, _ => true).Players.First(x => x.Id != expeditionHost).Id;
Check(expeditionRoom.Execute(enemyId, new(Guid.NewGuid(), CommandKind.MoveArmy, armyId, X: 500, Y: 500)).Code == "not_owned", "Reject enemy army orders");
Advance(expeditionRoom, 20);
Check(!World(expeditionRoom).Convoys.Any(x => x.OwnerId == expeditionHost), "A provisioned army does not trigger an immediate convoy");
Check(Economy(expeditionRoom).Garrison.Values.Sum() + World(expeditionRoom).Armies.Where(x => x.OwnerId == expeditionHost).Sum(x => x.Soldiers + x.Wagons)
    + World(expeditionRoom).Convoys.Where(x => x.OwnerId == expeditionHost).Sum(x => x.Escorts + x.Wagons) == 22, "Army and escort reservations conserve troops");
Check(expeditionRoom.Snapshot(enemyId, _ => true).World!.Armies.First(x => x.Id == armyId).Wheat is null, "Enemy supply quantities stay private");
Advance(expeditionRoom, 490);
Check(World(expeditionRoom).Notices.Any(x => x.Text.StartsWith("Supply delivered")), "Convoy reaches moving army and delivers food");
Check(expeditionRoom.Execute(expeditionHost, new(Guid.NewGuid(), CommandKind.RecallArmy, armyId)).Accepted, "Recall army");
Advance(expeditionRoom, 70);
Check(!World(expeditionRoom).Armies.Any(x => x.OwnerId == expeditionHost) && !World(expeditionRoom).Convoys.Any(x => x.OwnerId == expeditionHost), "Army and convoy complete their return");
Check(Economy(expeditionRoom).Garrison.Values.Sum() == 22, "All troops and wagons restored exactly once");

var raidRoom = Running(passive: true);
var raidHome = raidRoom.Snapshot(raidRoom.HostId, _ => true).Players.Single(p => p.Id == raidRoom.HostId).Position!;
var oasis = World(raidRoom).Oases.OrderBy(c => LogisticsWorld.Distance(raidHome.Value, c.Position)).First();
var raidCommand = dispatch with { RequestId = Guid.NewGuid(), TargetId = Economy(raidRoom).VillageId, Enabled = false, DestinationId = oasis.Id, X = oasis.Position.X, Y = oasis.Position.Y };
Check(raidRoom.Execute(raidRoom.HostId, raidCommand).Accepted, "Launch neutral raid while player protection is active");
for (var step = 0; step < 4000 && OwnArmy(raidRoom).Order != "Guarding"; step++) raidRoom.Advance(.25);
Check(OwnArmy(raidRoom).Loot!.Value.Total == 0 && World(raidRoom).Oases.First(x => x.Id == oasis.Id).OwnerId == raidRoom.HostId, "Occupation transfers oasis ownership without gathering cargo");
Check(OwnArmy(raidRoom).Order == "Guarding", "Occupying army guards its captured oasis");
Check(raidRoom.Execute(raidRoom.HostId, new(Guid.NewGuid(), CommandKind.InterceptConvoy, OwnArmy(raidRoom).Id, DestinationId: Guid.NewGuid())).Code == "protected", "Shield rejects hostile convoy orders");

var hungryRoom = Running(passive: true);
Check(hungryRoom.Execute(hungryRoom.HostId, dispatch with { RequestId = Guid.NewGuid(), TargetId = Economy(hungryRoom).VillageId, Enabled = false, X = 50, Y = 50 }).Accepted, "Launch without automatic supply");
var hungerWait = OwnArmy(hungryRoom).Wheat!.Value / (11d / 60) + 22;
Advance(hungryRoom, (int)Math.Ceiling(hungerWait));
var starvedSnap = OwnArmy(hungryRoom);
var starvRanks = World(hungryRoom).Warfare.Rankings.Single(x => x.PlayerId == hungryRoom.HostId);
Check(starvedSnap.Soldiers < 20 && starvedSnap.Wounded >= 2 && starvRanks.Dead == 0 && starvRanks.Fled == 0, "Starvation wounds soldiers every 10 seconds without killing or fleeing");
Advance(hungryRoom, 450);
Check(!World(hungryRoom).Armies.Any(x => x.OwnerId == hungryRoom.HostId) && Economy(hungryRoom).Garrison.Values.Sum() + Economy(hungryRoom).Wounded == 22, "Starved and healed troops return safely without duplication or death");
void CheckInterception(int escorts, bool wins)
{
    var room = NewRoom(bots: 0);
    room.Configure(room.HostId, new(DurationMinutes: 30, ShieldMinutes: 0, BotCount: 0));
    var raider = Guid.NewGuid();
    room.Join(raider, "Raider", TribeType.Romans);
    for (var i = 0; i < 6; i++) { var id = Guid.NewGuid(); room.Join(id, "Guest", TribeType.Romans); room.SetReady(id, true); }
    room.SetReady(room.HostId, true); room.SetReady(raider, true); room.Start(room.HostId, _ => true);
    var raiderHome = room.Snapshot(raider, _ => true).Economy!.VillageId;
    Check(room.Execute(raider, dispatch with { RequestId = Guid.NewGuid(), TargetId = raiderHome, Enabled = true, Escorts = 0, X = LogisticsWorld.MapCenter + LogisticsWorld.SettlementRadius - 70, Y = LogisticsWorld.MapCenter }).Accepted, "Position an interception force");
    Advance(room, 210);
    var raiderArmy = room.Snapshot(raider, _ => true).World!.Armies.Single(x => x.OwnerId == raider);
    Check(room.Execute(room.HostId, dispatch with { RequestId = Guid.NewGuid(), TargetId = Economy(room).VillageId, Quantity = 8, Escorts = escorts, X = LogisticsWorld.MapCenter + LogisticsWorld.SettlementRadius - 200, Y = LogisticsWorld.MapCenter }).Accepted, "Dispatch supply-dependent target");
    for (var i = 0; i < 2200 && !World(room).Convoys.Any(x => x.OwnerId == room.HostId); i++) room.Advance(.25);
    var convoy = World(room).Convoys.First(x => x.OwnerId == room.HostId);
    Check(room.Execute(raider, new(Guid.NewGuid(), CommandKind.InterceptConvoy, raiderArmy.Id, DestinationId: convoy.Id)).Accepted, "Accept interception after shield expiry");
    Advance(room, 80);
    var publicWorld = World(room);
    Check((wins ? publicWorld.Alerts.Any(x => x.Kind == "convoy-loss") : publicWorld.Notices.Any(x => x.Text.Contains("protected a supply convoy"))), wins ? "Interception destroys unprotected wagons" : "Strong escorts repel interception");
    var total = Economy(room).Garrison.Values.Sum() + publicWorld.Armies.Where(x => x.OwnerId == room.HostId).Sum(x => x.Soldiers + x.Wagons)
        + publicWorld.Convoys.Where(x => x.OwnerId == room.HostId).Sum(x => x.Escorts + x.Wagons);
    var losses = publicWorld.Warfare.Rankings.Single(x => x.PlayerId == room.HostId);
    total += Economy(room).Wounded + losses.Dead + losses.Fled;
    Check(total == (wins ? 21 : 22), "Interception conserves living, wounded and permanently lost troops");
}
CheckInterception(2, true);
CheckInterception(0, true);
{
    var pvpRoom = NewRoom(bots: 0);
    var humanTwo = Guid.NewGuid();
    pvpRoom.Join(humanTwo, "HumanTwo", TribeType.Greeks);
    pvpRoom.SetReady(pvpRoom.HostId, true);
    pvpRoom.SetReady(humanTwo, true);
    pvpRoom.Start(pvpRoom.HostId, _ => true);
    var pvpSnap = pvpRoom.Snapshot(pvpRoom.HostId, _ => true);
    Check(pvpSnap.Status == RoomStatus.Running && pvpSnap.Players.Length == 2 && pvpSnap.Players.All(p => !p.IsBot), "Two human players can start and run a match with 0 bots");
    Advance(pvpRoom, 5);

    var wagonHome = Economy(pvpRoom).VillageId;
    var preWagons = Economy(pvpRoom).Garrison.GetValueOrDefault("romans-wagon");
    Check(preWagons >= 2, "Starter garrison has supply wagons");
    Check(pvpRoom.Execute(pvpRoom.HostId, new(Guid.NewGuid(), CommandKind.DispatchArmy, wagonHome, X: 1400, Y: 1000, Formation: new Dictionary<string, int> { ["romans-wagon"] = 2 })).Accepted, "Dispatch wagon-only expedition");
    var wagonArmy = pvpRoom.Snapshot(pvpRoom.HostId, _ => true).World!.Armies.Single(x => x.OwnerId == pvpRoom.HostId);
    Check(wagonArmy.Soldiers == 0 && wagonArmy.Wagons == 2, "Wagon-only army stays composed purely of wagons");
    Advance(pvpRoom, 10);
    Check(pvpRoom.Execute(pvpRoom.HostId, new(Guid.NewGuid(), CommandKind.RecallArmy, wagonArmy.Id)).Accepted, "Wagon-only army can be recalled back to village");
    for (var s = 0; s < 200 && pvpRoom.Snapshot(pvpRoom.HostId, _ => true).World!.Armies.Any(x => x.Id == wagonArmy.Id); s++) Advance(pvpRoom, 1);
    Check(!pvpRoom.Snapshot(pvpRoom.HostId, _ => true).World!.Armies.Any(x => x.Id == wagonArmy.Id) && Economy(pvpRoom).Garrison.GetValueOrDefault("romans-wagon") == preWagons, "Recalled wagon-only army returns its wagons safely to the village");
}
}
checks += WarfareChecks.Run();
checks += BiomeLogisticsChecks.Run();
checks += GameplayChecks.Run();
checks += BotCooperationChecks.Run();
checks += OasisChecks.Run();
checks += OasisEconomyChecks.Run();
checks += OasisSiegeChecks.Run();
checks += MultiArmyChecks.Run();
checks += CityObjectiveChecks.Run();
checks += TrainingProgressionChecks.Run();
checks += SocialChecks.Run();
checks += CampChecks.Run();
checks += OasisUpgradeAndBurnChecks.Run();
checks += TribalCostChecks.Run();
checks += AdminSpectatorChecks.Run();
checks += LivingWorldChecks.Run();
checks += BugFixChecks.Run();
checks += AiCoreChecks.Run();
Console.WriteLine($"Passed {checks} deterministic game checks.");

sealed class ManualTime : TimeProvider
{
    private DateTimeOffset now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private long timestamp;
    public override DateTimeOffset GetUtcNow() => now;
    public override long GetTimestamp() => timestamp;
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    public void Advance(TimeSpan duration) { now += duration; timestamp += duration.Ticks; }
}

