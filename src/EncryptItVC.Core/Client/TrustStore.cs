using System.Text.Json;

namespace EncryptItVC.Core.Client;

/// <summary>Remembers the TLS certificate fingerprint of each server (SSH-style trust on first use).</summary>
public interface ITrustStore
{
    string? GetPinned(string hostPort);
    void Pin(string hostPort, string fingerprint);
}

public sealed class MemoryTrustStore : ITrustStore
{
    private readonly Dictionary<string, string> _pins = new();
    public string? GetPinned(string hostPort) { lock (_pins) return _pins.GetValueOrDefault(hostPort); }
    public void Pin(string hostPort, string fingerprint) { lock (_pins) _pins[hostPort] = fingerprint; }
}

public sealed class FileTrustStore : ITrustStore
{
    private readonly string _path;
    private readonly object _lock = new();
    private Dictionary<string, string> _pins;

    public FileTrustStore(string path)
    {
        _path = path;
        try { _pins = File.Exists(path) ? JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(path)) ?? new() : new(); }
        catch { _pins = new(); }
    }

    public string? GetPinned(string hostPort) { lock (_lock) return _pins.GetValueOrDefault(hostPort); }

    public void Pin(string hostPort, string fingerprint)
    {
        lock (_lock)
        {
            _pins[hostPort] = fingerprint;
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(_path))!);
            File.WriteAllText(_path, JsonSerializer.Serialize(_pins, new JsonSerializerOptions { WriteIndented = true }));
        }
    }
}

/// <summary>Asked when a server presents a certificate we have not pinned yet (or which changed).</summary>
public delegate Task<bool> CertificatePrompt(string host, int port, string fingerprint, bool changed);
