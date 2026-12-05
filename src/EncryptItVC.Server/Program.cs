using System.Runtime.InteropServices;
using EncryptItVC.Server;

static string? FindConfig(string[] args)
{
    if (args.Length > 0) return args[0];
    var env = Environment.GetEnvironmentVariable("ENCRYPTITVC_CONFIG");
    if (!string.IsNullOrEmpty(env)) return env;
    foreach (var candidate in new[] { Path.Combine(Directory.GetCurrentDirectory(), "config.yml"), Path.Combine(AppContext.BaseDirectory, "config.yml") })
        if (File.Exists(candidate)) return candidate;
    return null;
}

var configPath = FindConfig(args);
if (configPath == null || !File.Exists(configPath))
{
    Console.Error.WriteLine("config.yml not found. Pass a path as the first argument or set ENCRYPTITVC_CONFIG.");
    return 1;
}

ServerConfig config;
try { config = ServerConfig.Load(configPath); }
catch (Exception ex) { Console.Error.WriteLine($"Cannot read {configPath}: {ex.Message}"); return 1; }

Log.Configure(config.Logging.Level, config.Logging.File.Length > 0 ? config.Resolve(config.Logging.File) : null);
Log.Info($"EncryptItVC server starting (config: {configPath})");

using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
using var sigterm = PosixSignalRegistration.Create(PosixSignal.SIGTERM, _ => cts.Cancel());

try
{
    using var server = new VoiceServer(config);
    await server.RunAsync(cts.Token);
    return 0;
}
catch (Exception ex)
{
    Log.Error($"Fatal: {ex.Message}");
    return 1;
}
