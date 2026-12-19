using System.Diagnostics;
using ILGPU;
using ILGPU.Runtime;
using ILGPU.Runtime.OpenCL;
using ILGPU.Runtime.Cuda;
using Warzone.AI.Spatial;

namespace Warzone;

// Army rows store squared distance and threat weight. Village rows store travel distance and target score.
public readonly record struct TrainingPair(double Distance, double Weight);
public readonly record struct TrainingSite(double X, double Y, int Oasis);
public readonly record struct TrainingTile(double X, double Y, int Start, int Output, int Count, int Village);

internal sealed class TrainingGpu : IDisposable
{
    private const int Width = 32, MaxPairs = 262144, MaxTiles = 16384, MaxSites = 32768;
    private readonly Accelerator accelerator;
    private readonly MemoryBuffer1D<TrainingTile, Stride1D.Dense> tiles;
    private readonly MemoryBuffer1D<TrainingSite, Stride1D.Dense> sites;
    private readonly MemoryBuffer1D<TrainingPair, Stride1D.Dense> output;
    private readonly Action<Index1D, ArrayView<TrainingTile>, ArrayView<TrainingSite>, ArrayView<TrainingPair>> kernel;
    private readonly TrainingTile[] rows = GC.AllocateArray<TrainingTile>(MaxTiles, pinned: true);
    private readonly TrainingSite[] points = GC.AllocateArray<TrainingSite>(MaxSites, pinned: true);
    private readonly TrainingPair[] readback = GC.AllocateArray<TrainingPair>(MaxPairs, pinned: true);
    private readonly List<(NodeThreatMap Map, int Offset, int Count)> maps = [];
    private int tileCount, siteCount, pairCount;
    private int capacity = 65536;
    private readonly ILogger logger;
    internal long Batches, Rooms, Pairs, Ticks;
    internal bool Failed { get; private set; }

    private static void Score(Index1D index, ArrayView<TrainingTile> tiles,
        ArrayView<TrainingSite> sites, ArrayView<TrainingPair> result)
    {
        var tile = tiles[index / Width];
        int column = index % Width;
        if (column >= tile.Count) return;
        var site = sites[tile.Start + column];
        double x = tile.X - site.X, y = tile.Y - site.Y;
        double square = x * x + y * y;
        double distance = Math.Sqrt(square);
        double value = site.Oasis == 1 ? (distance - 250) / 1950 : (distance - 400) / 2800;
        double priority = value <= 0 ? 1 : value >= 1 ? 0 : 1 - value;
        result[tile.Output + column] = tile.Village == 1
            ? new TrainingPair(distance, priority)
            : new TrainingPair(square, NodeThreatMap.ThreatWeight(distance));
    }

    internal TrainingGpu(Accelerator device, ILogger log)
    {
        logger = log;
        accelerator = device;
        kernel = device.LoadAutoGroupedStreamKernel<Index1D, ArrayView<TrainingTile>, ArrayView<TrainingSite>, ArrayView<TrainingPair>>(Score);
        sites = device.Allocate1D<TrainingSite>(MaxSites);
        tiles = device.Allocate1D<TrainingTile>(MaxTiles);
        output = device.Allocate1D<TrainingPair>(MaxPairs);
    }

    private void Run()
    {
        tiles.View.SubView(0, tileCount).CopyFromCPU(ref rows[0], tileCount);
        sites.View.SubView(0, siteCount).CopyFromCPU(ref points[0], siteCount);
        kernel(tileCount * Width, tiles.View, sites.View, output.View);
        output.View.SubView(0, pairCount).CopyToCPU(ref readback[0], pairCount);
    }

    internal double Benchmark()
    {
        // Deliberately use a partial last tile and both types of row.
        siteCount = 61;
        pairCount = 512 * siteCount;
        for (int i = 0; i < siteCount; i++) points[i] = new(i * 37.125, i * 3.25, i % 2);
        for (int i = 0; i < 512; i++) AddRow(i * 8.25, i * 2.5, i % 2, 0, siteCount, i * siteCount);
        var expected = new TrainingPair[pairCount];
        void Cpu()
        {
            for (int i = 0; i < tileCount; i++)
            {
                var row = rows[i];
                for (int j = 0; j < row.Count; j++)
                {
                    var site = points[row.Start+j];
                    double x = row.X - site.X, y = row.Y - site.Y;
                    double square = x*x + y*y, d = Math.Sqrt(square);
                    expected[row.Output+j] = row.Village == 0 ? new(square, NodeThreatMap.ThreatWeight(d)) :
                        new(d, 1 - Math.Clamp(site.Oasis == 1 ? (d-250)/1950 : (d-400)/2800, 0, 1));
                }
            }
        }
        static long Measure(Action action)
        {
            for (int i = 0; i < 4; i++) action();
            long start = Stopwatch.GetTimestamp();
            for (int i = 0; i < 32; i++) action();
            return Stopwatch.GetTimestamp() - start;
        }
        long cpu = Measure(Cpu), gpu = Measure(Run);
        for (int i = 0; i < pairCount; i++)
            if (!(Math.Abs(readback[i].Distance - expected[i].Distance) < 1e-7 &&
                Math.Abs(readback[i].Weight - expected[i].Weight) < 1e-10))
                throw new InvalidOperationException("GPU scoring self-test failed.");
        tileCount = siteCount = pairCount = 0;
        return (double)cpu / Math.Max(1, gpu);
    }

    private void AddRow(double x, double y, int village, int start, int count, int offset)
    {
        for (int j = 0; j < count; j += Width)
            rows[tileCount++] = new(x, y, start+j, offset+j, Math.Min(Width, count-j), village);
    }

    // Called only by the worker between parallel simulation passes.
    internal void Queue(NodeThreatMap map)
    {
        var armies = map.PendingArmies!;
        int count = map.Nodes.Count;
        int sources = armies.Count + map.VillageCount;
        if (Failed || count == 0 || count > MaxSites || sources == 0 || sources > MaxPairs / count) return;
        int required = sources * ((count + Width - 1) / Width);
        int pairs = sources * count;
        if (required > MaxTiles) return;
        if (pairCount + pairs > capacity || tileCount + required > MaxTiles || siteCount + count > MaxSites)
            Flush();
        if (Failed) return;
        maps.Add((map, pairCount, pairs));
        for (int i = 0; i < count; i++)
        {
            var node = map.Nodes[i];
            points[siteCount+i] = new(node.Position.X, node.Position.Y, node.Kind == StrategicNodeKind.Oasis ? 1 : 0);
        }
        for (int i = 0; i < sources; i++)
        {
            bool village = i >= armies.Count;
            var p = village ? map.Nodes[i-armies.Count].Position : armies[i].Position;
            AddRow(p.X, p.Y, village ? 1 : 0, siteCount, count, pairCount + i*count);
        }
        pairCount += pairs;
        siteCount += count;
    }

    internal void Flush()
    {
        if (pairCount == 0) return;
        long start = Stopwatch.GetTimestamp();
        try
        {
            Run();
            foreach (var (map, offset, count) in maps)
            {
                if (map.Pairs.Length < count) map.Pairs = new TrainingPair[count * 2];
                Array.Copy(readback, offset, map.Pairs, 0, count);
                map.Accelerated = true;
            }
            long elapsed = Stopwatch.GetTimestamp() - start;
            Ticks += elapsed;
            Pairs += pairCount;
            Rooms += maps.Count;
            Batches++;
            // Aim for short transfers, growing only when there is enough work.
            if (elapsed > Stopwatch.Frequency / 250) capacity = Math.Max(8192, capacity / 2);
            else if (pairCount >= capacity * .8 && elapsed < Stopwatch.Frequency / 1000)
                capacity = Math.Min(MaxPairs, capacity * 2);
        }
        catch (Exception ex)
        {
            Failed = true;
            logger.LogWarning(ex, "GPU failed. Falling back to CPU.");
        }
        finally
        {
            maps.Clear();
            tileCount = siteCount = pairCount = 0;
        }
    }

    public void Dispose()
    {
        output.Dispose();
        sites.Dispose();
        tiles.Dispose();
        accelerator.Dispose();
    }
}

internal sealed class WorkerDevices : IDisposable
{
    private readonly Context? context;
    private readonly List<TrainingGpu> gpus = [];
    internal TrainingDevice[] Devices { get; } = [];
    internal string? Issue { get; }

    private static string NoDeviceReason()
    {
        if (!OperatingSystem.IsLinux()) return "no-device";
        if (!File.Exists("/dev/nvidia0") && (!Directory.Exists("/dev/dri") ||
            !Directory.EnumerateFiles("/dev/dri", "renderD*").Any())) return "no-render";
        if (!Directory.Exists("/etc/OpenCL/vendors") ||
            !Directory.EnumerateFiles("/etc/OpenCL/vendors", "*.icd").Any()) return "no-icd";
        return "no-device";
    }
    internal TrainingGpu? Get(int index) => index >= 0 && index < gpus.Count && !gpus[index].Failed ? gpus[index] : null;

    // ILGPU may supply a CPU simulator when no GPU provider is available.
    internal static string? GpuBackend(Device device) => device switch
    {
        CudaDevice => "CUDA",
        CLDevice cl when ((long)cl.DeviceType & 4) != 0 => "OpenCL", // CL_DEVICE_TYPE_GPU
        _ => null
    };

    internal WorkerDevices(ILogger logger)
    {
        var devices = new List<TrainingDevice>();
        try
        {
            context = Context.Create(b =>
            {
                if (OperatingSystem.IsWindows()) b.Cuda();
                b.OpenCL();
            });
            foreach (var device in context.Devices)
            {
                if (GpuBackend(device) is not { } backend) continue;
                Accelerator? accelerator = null;
                try
                {
                    accelerator = device.CreateAccelerator(context);
                    var gpu = new TrainingGpu(accelerator, logger);
                    var speedup = gpu.Benchmark();
                    devices.Add(new(device.Name, speedup, backend));
                    gpus.Add(gpu);
                }
                catch (Exception ex)
                {
                    Issue = "kernel";
                    accelerator?.Dispose();
                    logger.LogWarning(ex, "Skipping incompatible GPU {Device}", device.Name);
                }
            }
            Devices = devices.ToArray();
        }
        catch (Exception ex) { logger.LogInformation("GPU unavailable: {Message}", ex.Message); }
        if (Devices.Length == 0 && Issue == null)
        {
            try { Issue = NoDeviceReason(); }
            catch (UnauthorizedAccessException) { Issue = "access"; }
            catch (IOException) { Issue = "no-device"; }
        }
    }

    public void Dispose()
    {
        foreach (var gpu in gpus) gpu.Dispose();
        context?.Dispose();
    }
}
