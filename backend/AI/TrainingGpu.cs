using System.Diagnostics;
using ILGPU;
using ILGPU.Runtime;
using ILGPU.Runtime.OpenCL;
using ILGPU.Runtime.Cuda;
using Warzone.AI.Spatial;

namespace Warzone;

// Only the independent army × site distances run on the GPU. AI decisions stay on the host.
internal sealed class TrainingGpu : IDisposable
{
    private const int Limit = 256;
    private readonly Accelerator accelerator;
    private readonly MemoryBuffer1D<double, Stride1D.Dense> input, output;
    private readonly Action<Index1D, ArrayView<double>, ArrayView<double>, int> kernel;
    // Keep native transfers on fixed buffers even while the simulations trigger compacting GC.
    private readonly double[] positions = GC.AllocateArray<double>(4 * Limit, pinned: true);
    private readonly double[] readback = GC.AllocateArray<double>(Limit * Limit, pinned: true);
    private readonly ILogger logger;
    internal long Batches { get; private set; }
    internal bool Failed { get; private set; }

    private static void Distances(Index1D index, ArrayView<double> points, ArrayView<double> result, int sites)
    {
        int army = index / sites * 2;
        int site = (Limit + index % sites) * 2;
        double x = points[army] - points[site], y = points[army + 1] - points[site + 1];
        result[index] = x * x + y * y;
    }

    internal TrainingGpu(Accelerator device, ILogger log)
    {
        logger = log;
        accelerator = device;
        kernel = device.LoadAutoGroupedStreamKernel<Index1D, ArrayView<double>, ArrayView<double>, int>(Distances);
        input = device.Allocate1D<double>(positions.Length);
        output = device.Allocate1D<double>(Limit * Limit);
    }

    private void Run(int count, int sites, double[] result)
    {
        input.CopyFromCPU(positions);
        kernel(count, input.View, output.View, sites);
        output.View.SubView(0, count).CopyToCPU(ref readback[0], count);
        Array.Copy(readback, result, count);
    }

    internal double Benchmark()
    {
        const int sites = 64, count = 64 * sites;
        double[] expected = new double[count], actual = new double[count];
        for (int i = 0; i < positions.Length; i++) positions[i] = i * 31.125 % 4500;
        void Cpu()
        {
            for (int army = 0; army < count / sites; army++)
                for (int site = 0; site < sites; site++)
                {
                    int a = army * 2, b = (Limit + site) * 2;
                    double dx = positions[a] - positions[b], dy = positions[a + 1] - positions[b + 1];
                    expected[army * sites + site] = dx * dx + dy * dy;
                }
        }
        void Gpu() => Run(count, sites, actual);
        static long Measure(Action action)
        {
            for (int i = 0; i < 8; i++) action();
            long start = Stopwatch.GetTimestamp();
            for (int i = 0; i < 64; i++) action();
            return Stopwatch.GetTimestamp() - start;
        }
        long cpu = Measure(Cpu), gpu = Measure(Gpu);
        if (!actual.SequenceEqual(expected)) throw new InvalidOperationException("GPU self-test failed.");
        return (double)cpu / Math.Max(1, gpu);
    }

    internal bool Compute(IReadOnlyList<Army> armies, List<StrategicNode> sites, ref double[] result)
    {
        int count = armies.Count * sites.Count;
        if (count == 0 || armies.Count > Limit || sites.Count > Limit) return false;
        lock (positions)
        {
            if (Failed) return false;
            if (result.Length < count) result = new double[count * 2];
            for (int i = 0; i < armies.Count; i++)
            {
                positions[i * 2] = armies[i].Position.X;
                positions[i * 2 + 1] = armies[i].Position.Y;
            }
            for (int i = 0; i < sites.Count; i++)
            {
                positions[(Limit + i) * 2] = sites[i].Position.X;
                positions[(Limit + i) * 2 + 1] = sites[i].Position.Y;
            }
            try
            {
                Run(count, sites.Count, result);
                Batches++;
                return true;
            }
            catch (Exception ex)
            {
                Failed = true;
                logger.LogWarning(ex, "GPU failed. Falling back to CPU.");
                return false;
            }
        }
    }

    public void Dispose()
    {
        output.Dispose();
        input.Dispose();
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
                if (device is CLDevice cl && ((long)cl.DeviceType & 4) == 0) continue; // CL_DEVICE_TYPE_GPU
                Accelerator? accelerator = null;
                try
                {
                    accelerator = device.CreateAccelerator(context);
                    var gpu = new TrainingGpu(accelerator, logger);
                    var speedup = gpu.Benchmark();
                    devices.Add(new(device.Name, speedup, device is CudaDevice ? "CUDA" : "OpenCL"));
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
