using System.Diagnostics;

namespace Warzone;

// A job belongs to exactly one queue or one executor. Only the owner touches its room.
internal sealed class TrainingPipeline(ILogger logger) : IDisposable
{
    private sealed class Slot(TrainingJob job, TrainingProgress progress)
    {
        internal readonly Guid Id = job.Id;
        internal readonly int Trial = job.Trial;
        internal readonly int Seed = job.Seed;
        internal readonly bool Swap = job.Swap;
        internal readonly int FocusTribe = job.FocusTribe;
        internal TrainingProgress? Start = progress;
        internal TrainingMatch? Match;
        internal FinishedGame? Result;
        internal double Elapsed;
        internal long Due, Started, Queued;
        internal bool Revoked;
    }

    private readonly object gate = new();
    private readonly Dictionary<Guid, Slot> slots = [];
    private readonly PriorityQueue<Slot, long> ready = new();
    private readonly Queue<Slot> gpuQueue = [];
    private readonly AutoResetEvent gpuSignal = new(false);
    private readonly List<Thread> workers = [];
    private Thread? gpuThread;
    private TrainingGpu? gpu;
    private bool stopping, failed, protect;
    private int limit, speed, running, peak;
    private long cpuTicks, queueTicks, gpuTicks, steps, dispatches, gpuCalls;
    private long economy, world, bots, spatial;
    private long previousBatches, previousTicks, previousPairs, previousRooms;
    private long sampled = Stopwatch.GetTimestamp();
    private long lastActivity = Stopwatch.GetTimestamp();

    // Integrate concurrency across sample boundaries, including turns still in flight.
    private void TrackActivity(long now)
    {
        cpuTicks += (now - lastActivity) * running;
        lastActivity = now;
    }
    private long allocated = GC.GetTotalAllocatedBytes();
    private TimeSpan paused = GC.GetTotalPauseDuration();
    private int collections = GC.CollectionCount(0);
    private readonly SemaphoreSlim completed = new(0, 1);

    internal static int ThreadLimit(TrainingSettings settings, bool busy, int cores) =>
        Math.Min(settings.Threads, busy && !settings.Dedicated ? Math.Max(1, cores / 2) : cores);

    internal void Apply(WorkPlan plan, TrainingGpu? device, int cores, bool acknowledgedFailure)
    {
        lock (gate)
        {
            if (acknowledgedFailure) failed = false;
            if (failed) return;
            var settings = plan.Settings;
            protect = plan.Busy && !settings.Dedicated;
            limit = Math.Min(plan.Games.Length, ThreadLimit(settings, plan.Busy, cores));
            speed = settings.Speed;
            if (device != gpu)
            {
                gpu = device;
                previousBatches = gpu?.Batches ?? 0;
                previousTicks = gpu?.Ticks ?? 0;
                previousPairs = gpu?.Pairs ?? 0;
                previousRooms = gpu?.Rooms ?? 0;
            }

            var ids = plan.Games.Select(g => g.Id).ToHashSet();
            foreach (var id in slots.Keys.Where(id => !ids.Contains(id)).ToArray())
            {
                slots[id].Revoked = true;
                slots.Remove(id);
            }
            if (slots.Count == 0) ready.Clear();
            foreach (var job in plan.Games)
            {
                if (slots.ContainsKey(job.Id)) continue;
                var slot = new Slot(job, plan.Progress!);
                slots.Add(job.Id, slot);
                Enqueue(slot, Stopwatch.GetTimestamp());
            }

            while (workers.Count < limit)
            {
                int index = workers.Count;
                var thread = new Thread(() => CpuLoop(index)) { IsBackground = true, Name = $"Training {index}" };
                workers.Add(thread);
                thread.Start();
            }
            if (gpu != null && gpuThread == null)
            {
                gpuThread = new Thread(GpuLoop) { IsBackground = true, Name = "Training GPU" };
                gpuThread.Start();
            }
            Monitor.PulseAll(gate);
        }
    }

    private void Enqueue(Slot slot, long due)
    {
        slot.Due = due;
        ready.Enqueue(slot, due);
    }

    private void CpuLoop(int index)
    {
        while (true)
        {
            bool executing = false;
            try
            {
                Slot slot;
                long start;
                int repeats;
                bool batch;
                lock (gate)
                {
                    while (true)
                    {
                        if (stopping) return;
                        if (index >= limit || !ready.TryPeek(out var next, out var due))
                        {
                            Monitor.Wait(gate);
                            continue;
                        }
                        if (next.Revoked) { ready.Dequeue(); continue; }
                        start = Stopwatch.GetTimestamp();
                        if (due > start)
                        {
                            Monitor.Wait(gate, (int)Math.Min(250, 1 + (due - start) * 1000 / Stopwatch.Frequency));
                            continue;
                        }
                        slot = ready.Dequeue();
                        break;
                    }
                    queueTicks += start - slot.Due;
                    dispatches++;
                    TrackActivity(start);
                    peak = Math.Max(peak, ++running);
                    executing = true;
                    repeats = speed == 0 ? 20 : speed;
                    batch = gpu is { Failed: false };
                }

                var match = slot.Match ??= TrainingMatch.Create(slot.Start!, slot.Trial, slot.Seed, slot.Swap, slot.FocusTribe);
                slot.Start = null;
                var room = match.Room;
                double before = room.ElapsedSeconds;
                if (!match.Map.Pending)
                {
                    slot.Started = start;
                    match.StepsLeft = repeats;
                    if (room.SpeedMultiplier != repeats) room.AdminSetSpeed(repeats);
                }
                if (batch || match.Map.Pending) match.AdvanceUntilBatch(batch);
                else room.Advance(GameLoop.StepSeconds);
                var outcome = room.Result == null ? null : match.Finish(slot.Id, room.Result);
                long now = Stopwatch.GetTimestamp();
                lock (gate)
                {
                    TrackActivity(Stopwatch.GetTimestamp());
                    running--;
                    executing = false;
                    if (slot.Revoked || stopping) continue;
                    slot.Elapsed = room.ElapsedSeconds;
                    steps += (long)Math.Round((slot.Elapsed - before) / GameLoop.StepSeconds);
                    var t = room.Timings!;
                    economy += t.Economy;
                    world += t.World;
                    bots += t.Bots;
                    spatial += t.Spatial;
                    t.Economy = t.World = t.Bots = t.Spatial = 0;
                    if (outcome != null)
                    {
                        slot.Result = outcome;
                        slot.Match = null;
                        if (completed.CurrentCount == 0) completed.Release();
                    }
                    else if (match.Map.Pending)
                    {
                        slot.Queued = now;
                        gpuQueue.Enqueue(slot);
                        if (gpuQueue.Count == 1) gpuSignal.Set();
                        else if (gpuQueue.Count == Math.Min(32, slots.Count / 3)) Monitor.PulseAll(gate);
                    }
                    else
                    {
                        long due = protect ? now + Stopwatch.Frequency / 40 : now;
                        if (speed != 0) due = Math.Max(due, slot.Started + Stopwatch.Frequency / 4);
                        Enqueue(slot, due);
                    }
                }
            }
            catch (Exception ex)
            {
                lock (gate)
                {
                    TrackActivity(Stopwatch.GetTimestamp());
                    if (executing) running--;
                    Fail(ex);
                }
            }
        }
    }

    private void GpuLoop()
    {
        var batch = new List<Slot>();
        while (true)
        {
            gpuSignal.WaitOne();
            try
            {
                TrainingGpu? device;
                lock (gate)
                {
                    if (stopping) return;
                    if (gpuQueue.Count < Math.Min(32, slots.Count / 3)) Monitor.Wait(gate, 1);
                    if (stopping) return;
                    device = gpu;
                    batch.Clear();
                    while (gpuQueue.TryDequeue(out var slot))
                        if (!slot.Revoked) batch.Add(slot);
                }
                if (device != null)
                {
                    foreach (var slot in batch) device.Queue(slot.Match!.Map);
                    device.Flush();
                }
                lock (gate)
                {
                    long now = Stopwatch.GetTimestamp();
                    foreach (var slot in batch)
                    {
                        if (slot.Revoked) continue;
                        gpuTicks += now - slot.Queued;
                        gpuCalls++;
                        Enqueue(slot, now);
                    }
                    batch.Clear();
                    Monitor.PulseAll(gate);
                }
            }
            catch (Exception ex) { lock (gate) Fail(ex); }
        }
    }

    private void Fail(Exception ex)
    {
        logger.LogError(ex, "Training simulation failed");
        failed = true;
        limit = 0;
        foreach (var slot in slots.Values) slot.Revoked = true;
        slots.Clear();
        ready.Clear();
        gpuQueue.Clear();
        if (completed.CurrentCount == 0) completed.Release();
    }

    internal async Task WaitForReport(CancellationToken stop)
    {
        // Coalesce bursts of completions without stalling the rooms still running.
        if (await completed.WaitAsync(900, stop)) await Task.Delay(100, stop);
    }

    internal (WorkerMetrics Metrics, FinishedGame[] Results) Report(WorkerMetrics metrics, int device, double pollMs)
    {
        lock (gate)
        {
            long now = Stopwatch.GetTimestamp();
            TrackActivity(now);
            double seconds = Math.Max(.001, (now - sampled) / (double)Stopwatch.Frequency);
            sampled = now;
            var gc = GC.GetTotalPauseDuration();
            long bytes = GC.GetTotalAllocatedBytes();
            int cycles = GC.CollectionCount(0);
            var results = slots.Values.Where(s => s.Result != null).Select(s => s.Result!).ToArray();
            var profile = new TrainingProfile(limit, peak, cpuTicks / (seconds * Stopwatch.Frequency), protect,
                steps / seconds, pollMs, AverageMs(queueTicks, dispatches), AverageMs(gpuTicks, gpuCalls),
                (gc - paused).TotalMilliseconds / seconds, (bytes - allocated) / (1048576d * seconds),
                cycles - collections, results.Length);
            paused = gc;
            allocated = bytes;
            collections = cycles;
            BatchMetrics? batch = null;
            if (gpu != null)
            {
                long batches = gpu.Batches, pairs = gpu.Pairs, rooms = gpu.Rooms, ticks = gpu.Ticks;
                long count = batches - previousBatches;
                batch = new((pairs - previousPairs) / seconds, count / seconds,
                    (rooms - previousRooms) / (double)Math.Max(1, count), AverageMs(ticks - previousTicks, count));
                previousBatches = batches;
                previousPairs = pairs;
                previousRooms = rooms;
                previousTicks = ticks;
            }

            int active = slots.Count - results.Length;
            double minutes = slots.Values.Where(s => s.Result == null).Sum(s => s.Elapsed) / Math.Max(1, active) / 60;
            double total = Math.Max(1, economy + world + bots);
            var value = metrics with
            {
                Active = active, Minutes = minutes, Speed = profile.StepsPerSecond * GameLoop.StepSeconds / Math.Max(1, slots.Count),
                Economy = 100 * economy / total, World = 100 * world / total, Bots = 100 * bots / total,
                Spatial = 100 * spatial / total, Device = gpu is { Failed: false } ? device : -1,
                GpuBatches = previousBatches, Batch = batch, Profile = profile, Failed = failed,
                Warning = failed ? "Simulation error" : device >= 0 && gpu is not { Failed: false } ? "GPU → CPU" : null
            };
            peak = running;
            cpuTicks = queueTicks = gpuTicks = steps = dispatches = gpuCalls = 0;
            economy = world = bots = spatial = 0;
            return (value, results);
        }
    }

    private static double AverageMs(long ticks, long count) =>
        1000d * ticks / Stopwatch.Frequency / Math.Max(1, count);

    public void Dispose()
    {
        lock (gate)
        {
            stopping = true;
            Monitor.PulseAll(gate);
            gpuSignal.Set();
        }
        foreach (var thread in workers) thread.Join();
        gpuThread?.Join();
        gpuSignal.Dispose();
        completed.Dispose();
    }
}
