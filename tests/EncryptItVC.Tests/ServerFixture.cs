using System.Net;
using System.Net.Sockets;
using EncryptItVC.Core.Client;
using EncryptItVC.Core.Voice;
using EncryptItVC.Server;

namespace EncryptItVC.Tests;

public sealed class ServerFixture : IAsyncDisposable
{
    public const string AdminPassword = "correct-horse-battery";
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "encryptitvc-test-" + Guid.NewGuid().ToString("N"));
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _run;
    public VoiceServer Server { get; }
    public int Port { get; }
    public int VoicePort { get; }

    public ServerFixture()
    {
        Directory.CreateDirectory(_dir);
        Port = FreeTcpPort();
        VoicePort = FreeUdpPort();
        var config = new ServerConfig { BaseDirectory = _dir };
        config.Server.Host = "127.0.0.1";
        config.Server.Port = Port;
        config.Server.Voice_Port = VoicePort;
        config.Admin.Password = AdminPassword;
        config.Database.Path = "db.sqlite";
        config.Logging.File = "";
        Log.Configure("WARN", null);
        Server = new VoiceServer(config);
        _run = Task.Run(() => Server.RunAsync(_cts.Token));
        // wait until it accepts connections
        for (var i = 0; i < 100; i++)
        {
            try { using var t = new TcpClient(); t.Connect(IPAddress.Loopback, Port); break; }
            catch { Thread.Sleep(50); }
        }
    }

    public EncryptItClient NewClient(FakeAudioBackend? audio = null, VoiceSettings? settings = null)
    {
        var c = new EncryptItClient(new MemoryTrustStore(), settings ?? new VoiceSettings(), audio);
        c.CertificatePrompt = (_, _, _, _) => Task.FromResult(true);
        return c;
    }

    public Task<LoginResult> Admin(EncryptItClient c) => c.ConnectAsync("127.0.0.1", Port, "admin", AdminPassword, false);

    private static int FreeTcpPort() { var l = new TcpListener(IPAddress.Loopback, 0); l.Start(); var p = ((IPEndPoint)l.LocalEndpoint).Port; l.Stop(); return p; }
    private static int FreeUdpPort() { using var u = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)); return ((IPEndPoint)u.Client.LocalEndPoint!).Port; }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        try { await _run.WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
        Server.Dispose();
        try { Directory.Delete(_dir, true); } catch { }
    }
}

public static class Wait
{
    public static async Task<bool> Until(Func<bool> condition, int timeoutMs = 5000)
    {
        var end = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < end)
        {
            if (condition()) return true;
            await Task.Delay(25);
        }
        return condition();
    }
}
