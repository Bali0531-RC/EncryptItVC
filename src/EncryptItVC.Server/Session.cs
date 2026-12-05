using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using EncryptItVC.Core.Protocol;
using EncryptItVC.Core.Voice;

namespace EncryptItVC.Server;

public sealed class ChannelState
{
    public string Name { get; set; } = "";
    public string Owner { get; set; } = "";
    public bool IsPrivate { get; set; }
    public string PasswordHash { get; set; } = "";
    public List<ClientSession> Members { get; } = new();
    /// <summary>Copy-on-write snapshot used by the voice relay hot path.</summary>
    public volatile ClientSession[] Snapshot = Array.Empty<ClientSession>();
    public void Publish() => Snapshot = Members.ToArray();
}

public sealed class ClientSession
{
    private static int _nextId;
    public int Id { get; } = Interlocked.Increment(ref _nextId);
    public required TcpClient Tcp { get; init; }
    public required SslStream Stream { get; init; }
    public required IPAddress RemoteAddress { get; init; }
    public SemaphoreSlim WriteLock { get; } = new(1, 1);
    public DateTime ConnectedAt { get; } = DateTime.UtcNow;
    public long LastRxTicks = Environment.TickCount64;

    public UserRecord? User { get; set; }
    public string Username => User?.Username ?? "";
    public bool IsAuthenticated => User != null;
    public ChannelState? Channel { get; set; }
    public bool IsMuted { get; set; }
    public bool IsDeafened { get; set; }

    // voice
    public uint VoiceId { get; set; }
    public byte[]? MasterKey { get; set; }
    public VoiceCrypto? Crypto { get; set; }
    public volatile IPEndPoint? VoiceEndpoint;

    public bool Closed;
}
