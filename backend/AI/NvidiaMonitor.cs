using System.Diagnostics;

namespace Warzone;

// The counters cover the whole card. Never substitute the worker CPU load or a benchmark.
internal sealed class NvidiaMonitor
{
    private readonly string path = OperatingSystem.IsWindows()
        ? Path.Combine(Environment.SystemDirectory, "nvidia-smi.exe") : "/usr/bin/nvidia-smi";
    private Task<GpuUsage?>? query;
    private string? selected;
    private long started;
    private GpuUsage? last;

    internal GpuUsage? Read(string name)
    {
        if (!name.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase)) return null;
        if (query is { IsCompletedSuccessfully: true }) last = query.Result;
        if (query == null || query.IsCompleted && (selected != name || Stopwatch.GetElapsedTime(started).TotalSeconds >= 3))
        {
            if (!File.Exists(path)) return null;
            if (selected != name) last = null;
            selected = name;
            started = Stopwatch.GetTimestamp();
            query = Sample(name);
        }
        return selected == name ? last : null;
    }

    private async Task<GpuUsage?> Sample(string name)
    {
        using var process = new Process
        {
            StartInfo = new(path, "--query-gpu=name,utilization.gpu,memory.used,memory.total --format=csv,noheader,nounits")
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
            }
        };
        try
        {
            process.Start();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
            process.BeginErrorReadLine();
            try { await process.WaitForExitAsync(timeout.Token); }
            catch (OperationCanceledException) { process.Kill(); return null; }
            if (process.ExitCode != 0) return null;
            GpuUsage? value = null;
            foreach (var line in (await output).Split('\n'))
            {
                var fields = line.Split(',', StringSplitOptions.TrimEntries);
                if (fields.Length != 4 || fields[0] != name) continue;
                if (value != null) return null; // Identical model names are ambiguous.
                if (int.TryParse(fields[1], out int load) && int.TryParse(fields[2], out int used)
                    && int.TryParse(fields[3], out int total)) value = new(load, used, total);
            }
            return value;
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or
            System.ComponentModel.Win32Exception or OperationCanceledException) { return null; }
    }
}
