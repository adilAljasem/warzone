using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Warzone;

using var logs = LoggerFactory.Create(b => b.AddSimpleConsole(o => o.SingleLine = true));
Console.WriteLine($"Warzone Trainer | {TrainingWorker.DesktopVersion} | GC: {(System.Runtime.GCSettings.IsServerGC ? "Server" : "Workstation")} | Ctrl+C to quit");
if (args.Contains("--probe"))
{
    using var devices = new WorkerDevices(logs.CreateLogger("OpenCL"));
    foreach (var gpu in devices.Devices)
        Console.WriteLine($"{gpu.Backend} | {gpu.Name} | batch benchmark vs CPU: {gpu.Speedup:F2}x");
    if (devices.Devices.Length == 0) Console.WriteLine($"CPU only: {devices.Issue}");
    return;
}

var url = args.FirstOrDefault() ?? "https://warzonee.com";
if (!Uri.TryCreate(url, UriKind.Absolute, out var server) ||
    !(server.Scheme == "https" || server.IsLoopback && server.Scheme == "http") ||
    server.PathAndQuery != "/" || server.UserInfo != "")
{
    Console.WriteLine("Use an HTTPS server address, e.g. https://warzonee.com");
    return;
}

GameCatalog.Validate();
using var shutdown = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; shutdown.Cancel(); };
string name = "win-" + Environment.MachineName;
Console.WriteLine($"Server: {server} | Worker: {name}");
while (!shutdown.IsCancellationRequested)
{
    Console.Write("Paste the Windows pairing code from Training Center: ");
    var code = ReadCode();
    if (string.IsNullOrEmpty(code)) break;
    var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
    {
        ["TRAINING_NAME"] = name, ["TRAINING_URL"] = url, ["TRAINING_TOKEN"] = code
    }).Build();
    using var worker = new TrainingWorker(logs.CreateLogger<TrainingWorker>(), config, desktop: true);
    try
    {
        await worker.StartAsync(shutdown.Token);
        await worker.ExecuteTask!;
    }
    catch (OperationCanceledException) when (shutdown.IsCancellationRequested) { break; }
}

string? ReadCode()
{
    if (Console.IsInputRedirected) return Console.ReadLine()?.Trim();
    var code = new System.Text.StringBuilder();
    while (!shutdown.IsCancellationRequested)
    {
        if (!Console.KeyAvailable) { Thread.Sleep(50); continue; }
        var key = Console.ReadKey(intercept: true);
        if (key.Key == ConsoleKey.Enter) { Console.WriteLine(); return code.ToString(); }
        if (key.Key == ConsoleKey.Backspace && code.Length > 0) { code.Length--; Console.Write("\b \b"); }
        if (char.IsAsciiHexDigit(key.KeyChar) && code.Length < 32) { code.Append(key.KeyChar); Console.Write('*'); }
    }
    return null;
}
