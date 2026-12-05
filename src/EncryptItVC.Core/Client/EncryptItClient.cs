using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using EncryptItVC.Core.Protocol;
using EncryptItVC.Core.Voice;

namespace EncryptItVC.Core.Client;

public enum ConnectionState { Disconnected, Connecting, Connected, Reconnecting }

public sealed record ChatEntry(string From, string Text, DateTimeOffset Time, string Channel,
    bool IsSystem = false, bool IsWhisper = false, bool IsAction = false, bool IsOwn = false);

public sealed class LoginResult
{
    public bool Success { get; init; }
    public string? Error { get; init; }
    public static LoginResult Ok() => new() { Success = true };
    public static LoginResult Fail(string error) => new() { Error = error };
}

/// <summary>
/// Platform-independent EncryptItVC client: TLS control channel, session/state tracking,
/// auto-reconnect and the encrypted voice engine. Events fire on background threads.
/// </summary>
public sealed class EncryptItClient : IDisposable
{
    private static readonly TimeSpan PingInterval = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan DeadAfter = TimeSpan.FromSeconds(35);

    private readonly ITrustStore _trust;
    private readonly IAudioBackend? _audio;
    private readonly IVoiceSessionHooks? _hooks;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly object _stateLock = new();

    private TcpClient? _tcp;
    private SslStream? _ssl;
    private CancellationTokenSource? _connCts;
    private CancellationTokenSource? _lifetimeCts;
    private TaskCompletionSource<Message>? _authTcs;
    private VoiceEngine? _voice;
    private long _lastRx;
    private bool _userDisconnected = true;

    // remembered for reconnects (memory only)
    private string _host = ""; private int _port;
    private string _username = ""; private string _password = "";
    private string? _rejoinChannel; private string _rejoinPassword = "";

    public EncryptItClient(ITrustStore trust, VoiceSettings voiceSettings, IAudioBackend? audio = null, IVoiceSessionHooks? hooks = null)
    {
        _trust = trust;
        VoiceSettings = voiceSettings;
        _audio = audio;
        _hooks = hooks;
    }

    public VoiceSettings VoiceSettings { get; }
    public CertificatePrompt? CertificatePrompt { get; set; }

    // ---- observable state ----
    public ConnectionState State { get; private set; } = ConnectionState.Disconnected;
    public string Host => _host;
    public int Port => _port;
    public string Username { get; private set; } = "";
    public bool IsAdmin { get; private set; }
    public bool CanCreateChannels { get; private set; }
    public string CurrentChannel { get; private set; } = "";
    public bool IsMuted { get; private set; }
    public bool IsDeafened { get; private set; }
    public IReadOnlyList<ChannelInfo> Channels { get; private set; } = Array.Empty<ChannelInfo>();
    public IReadOnlyList<UserInfo> Users { get; private set; } = Array.Empty<UserInfo>();
    public VoiceEngine? Voice => _voice;

    public event Action<ConnectionState>? StateChanged;
    public event Action? ChannelsChanged;
    public event Action? UsersChanged;
    public event Action? SelfChanged;
    public event Action<ChatEntry>? ChatReceived;
    public event Action<string>? ServerError;
    /// <summary>The session was terminated by the server and will not be retried (reason is user-presentable).</summary>
    public event Action<string>? SessionEnded;
    public event Action<uint, bool>? SpeakingChanged;
    public event Action<Exception>? VoiceError;
    public event Action<bool>? TransmittingChanged;
    public event Action<float>? InputLevel;

    /// <summary>Lets the UI surface a platform-level voice notice (e.g. microphone permission denied).</summary>
    public void RaiseVoiceNotice(string text) => VoiceError?.Invoke(new InvalidOperationException(text));

    public string? UsernameForVoiceId(uint id) => Users.FirstOrDefault(u => u.VoiceId == id)?.Username;

    // =============== connect / login ===============

    public async Task<LoginResult> ConnectAsync(string host, int port, string username, string password, bool register, CancellationToken ct = default)
    {
        await DisconnectAsync().ConfigureAwait(false);
        _host = host; _port = port; _username = username; _password = password;
        _userDisconnected = false;
        _lifetimeCts = new CancellationTokenSource();
        SetState(ConnectionState.Connecting);
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetimeCts.Token);
            await OpenAsync(interactive: true, linked.Token).ConfigureAwait(false);

            if (register)
            {
                var reg = await RequestAsync(Message.Create(MessageTypes.Register, ("username", username), ("password", password)), linked.Token).ConfigureAwait(false);
                if (reg.Type != MessageTypes.RegisterSuccess)
                    return await FailAsync(reg.Content ?? "Registration failed");
            }
            var res = await LoginAsync(linked.Token).ConfigureAwait(false);
            if (!res.Success) await DisconnectInternalAsync(userInitiated: true);
            return res;
        }
        catch (OperationCanceledException) { await DisconnectInternalAsync(true); return LoginResult.Fail("Cancelled"); }
        catch (AuthenticationException ex) { await DisconnectInternalAsync(true); return LoginResult.Fail(ex.Message); }
        catch (Exception ex) { await DisconnectInternalAsync(true); return LoginResult.Fail(Describe(ex)); }
    }

    private async Task<LoginResult> FailAsync(string error)
    {
        await DisconnectInternalAsync(true);
        return LoginResult.Fail(error);
    }

    private static string Describe(Exception ex) => ex switch
    {
        SocketException se when se.SocketErrorCode == SocketError.ConnectionRefused => "Connection refused - is the server running on that address and port?",
        SocketException se when se.SocketErrorCode is SocketError.HostNotFound or SocketError.NoData => "Server address could not be resolved",
        SocketException se when se.SocketErrorCode == SocketError.TimedOut => "Connection timed out",
        IOException => "Connection closed by the server (is this an EncryptItVC server?)",
        _ => ex.Message,
    };

    private async Task OpenAsync(bool interactive, CancellationToken ct)
    {
        var tcp = new TcpClient { NoDelay = true };
        using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            await tcp.ConnectAsync(_host, _port, timeout.Token).ConfigureAwait(false);
        }
        tcp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);

        string? fingerprint = null;
        var policyErrors = SslPolicyErrors.None;
        var ssl = new SslStream(tcp.GetStream(), false, (_, cert, _, errors) =>
        {
            policyErrors = errors;
            if (cert != null) fingerprint = Convert.ToHexString(cert.GetCertHash(System.Security.Cryptography.HashAlgorithmName.SHA256));
            return cert != null; // decision is made below, before any application data is sent
        });
        try
        {
            await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = _host,
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
            }, ct).ConfigureAwait(false);

            if (policyErrors != SslPolicyErrors.None)
            {
                // Not CA-trusted (typical self-signed server cert) -> trust on first use via pinning.
                var key = $"{_host.ToLowerInvariant()}:{_port}";
                var pinned = _trust.GetPinned(key);
                if (pinned == null || !string.Equals(pinned, fingerprint, StringComparison.OrdinalIgnoreCase))
                {
                    var changed = pinned != null;
                    var accepted = interactive && CertificatePrompt != null &&
                                   await CertificatePrompt(_host, _port, fingerprint ?? "", changed).ConfigureAwait(false);
                    if (!accepted)
                        throw new AuthenticationException(changed
                            ? "The server's certificate changed since you last connected. Connection refused."
                            : "The server certificate was not trusted.");
                    _trust.Pin(key, fingerprint!);
                }
            }
        }
        catch { ssl.Dispose(); tcp.Dispose(); throw; }

        lock (_stateLock)
        {
            _tcp = tcp; _ssl = ssl;
            _connCts = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts!.Token);
        }
        Interlocked.Exchange(ref _lastRx, Environment.TickCount64);
        var token = _connCts.Token;
        _ = Task.Run(() => ReadLoopAsync(ssl, token));
        _ = Task.Run(() => PingLoopAsync(token));
    }

    private async Task<LoginResult> LoginAsync(CancellationToken ct)
    {
        var reply = await RequestAsync(Message.Create(MessageTypes.Login, ("username", _username), ("password", _password)), ct).ConfigureAwait(false);
        // state was already applied on the read-loop thread (see Handle) so that messages
        // arriving right behind LOGIN_SUCCESS see a consistent CurrentChannel
        return reply.Type == MessageTypes.LoginSuccess ? LoginResult.Ok() : LoginResult.Fail(reply.Content ?? "Login failed");
    }

    /// <summary>Sends a message and waits for the next login/register-class reply (used only during authentication).</summary>
    private async Task<Message> RequestAsync(Message request, CancellationToken ct)
    {
        var tcs = new TaskCompletionSource<Message>(TaskCreationOptions.RunContinuationsAsynchronously);
        _authTcs = tcs;
        await SendAsync(request, ct).ConfigureAwait(false);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        using var reg = timeout.Token.Register(() => tcs.TrySetCanceled());
        try { return await tcs.Task.ConfigureAwait(false); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new TimeoutException("The server did not answer in time"); }
    }

    private void ApplyLoginSuccess(Message m)
    {
        Username = m.GetString("username") ?? _username;
        IsAdmin = m.GetBool("isAdmin");
        CanCreateChannels = m.GetBool("canCreateChannels") || IsAdmin;
        CurrentChannel = m.GetString("currentChannel") ?? "";
        IsMuted = false; IsDeafened = false;
        _rejoinChannel ??= CurrentChannel;

        var vs = m.GetObject<VoiceSessionInfo>("voice");
        if (vs != null && _audio != null)
        {
            _voice?.Dispose();
            var voice = new VoiceEngine(_audio, VoiceSettings, _hooks)
            {
                ResolveUserVolume = id =>
                {
                    var name = UsernameForVoiceId(id);
                    return name != null && VoiceSettings.UserVolumes.TryGetValue(name, out var v) ? v : 1f;
                },
            };
            voice.SpeakingChanged += (id, s) => SpeakingChanged?.Invoke(id, s);
            voice.Error += ex => VoiceError?.Invoke(ex);
            voice.TransmittingChanged += t => TransmittingChanged?.Invoke(t);
            voice.InputLevel += l => InputLevel?.Invoke(l);
            _voice = voice;
            try { voice.Start(_host, vs); }
            catch (Exception ex) { VoiceError?.Invoke(ex); }
        }
        SetState(ConnectionState.Connected);
        SelfChanged?.Invoke();
    }

    // =============== public commands ===============

    public Task JoinChannelAsync(string name, string password = "")
    {
        _rejoinChannel = name; _rejoinPassword = password;
        return SendAsync(Message.Create(MessageTypes.JoinChannel, ("channelName", name), ("password", password)));
    }

    public Task LeaveChannelAsync() => SendAsync(Message.Create(MessageTypes.LeaveChannel));

    public Task CreateChannelAsync(string name, bool isPrivate, string password) =>
        SendAsync(Message.Create(MessageTypes.CreateChannel, ("channelName", name), ("isPrivate", isPrivate), ("password", password)));

    public Task DeleteChannelAsync(string name) =>
        SendAsync(Message.Create(MessageTypes.DeleteChannel, ("channelName", name)));

    public async Task RefreshAsync()
    {
        await SendAsync(Message.Create(MessageTypes.GetChannels)).ConfigureAwait(false);
        await SendAsync(Message.Create(MessageTypes.GetUsers)).ConfigureAwait(false);
    }

    public Task GrantPermissionAsync(string username, string permission) =>
        SendAsync(Message.Create(MessageTypes.GrantPermission, ("username", username), ("permission", permission)));

    /// <summary>Sends chat text. Understands <c>/me action</c> and <c>/w user message</c> (alias <c>/whisper</c>).</summary>
    public Task SendChatAsync(string text)
    {
        text = text.Trim();
        if (text.Length == 0) return Task.CompletedTask;
        if (text.Length > ProtocolLimits.MaxChatLength) text = text[..ProtocolLimits.MaxChatLength];
        var m = Message.Create(MessageTypes.ChatMessage);
        if (text.StartsWith("/me ", StringComparison.OrdinalIgnoreCase))
        {
            m.Content = text[4..].Trim();
            m.Set("action", true);
        }
        else if (text.StartsWith("/w ", StringComparison.OrdinalIgnoreCase) || text.StartsWith("/whisper ", StringComparison.OrdinalIgnoreCase))
        {
            var parts = text.Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 3) { ChatReceived?.Invoke(new ChatEntry("", "Usage: /w <user> <message>", DateTimeOffset.Now, CurrentChannel, IsSystem: true)); return Task.CompletedTask; }
            m.Content = parts[2];
            m.Set("to", parts[1]);
        }
        else m.Content = text;
        return SendAsync(m);
    }

    private bool _mutedBeforeDeafen;

    public Task SetMutedAsync(bool muted)
    {
        IsMuted = muted;
        if (!muted) IsDeafened = false; // unmuting while deafened also restores hearing
        ApplyVoiceState();
        return PushVoiceStatusAsync();
    }

    public Task SetDeafenedAsync(bool deafened)
    {
        if (deafened && !IsDeafened) _mutedBeforeDeafen = IsMuted;
        IsDeafened = deafened;
        IsMuted = deafened || _mutedBeforeDeafen;
        ApplyVoiceState();
        return PushVoiceStatusAsync();
    }

    private void ApplyVoiceState()
    {
        if (_voice != null) { _voice.IsMuted = IsMuted; _voice.IsDeafened = IsDeafened; }
        SelfChanged?.Invoke();
    }

    private Task PushVoiceStatusAsync() =>
        SendAsync(Message.Create(MessageTypes.UpdateVoiceStatus, ("isMuted", IsMuted), ("isDeafened", IsDeafened)));

    // =============== transport ===============

    private async Task SendAsync(Message m, CancellationToken ct = default)
    {
        var ssl = _ssl;
        if (ssl == null) return;
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try { await FrameCodec.WriteAsync(ssl, m, ct).ConfigureAwait(false); }
        catch (Exception) when (!ct.IsCancellationRequested) { /* the read loop notices a dead link and reconnects */ }
        finally { _writeLock.Release(); }
    }

    private async Task PingLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(PingInterval, ct).ConfigureAwait(false);
                if (Environment.TickCount64 - Interlocked.Read(ref _lastRx) > DeadAfter.TotalMilliseconds)
                {
                    try { _tcp?.Close(); } catch { } // unblocks the read loop
                    return;
                }
                await SendAsync(Message.Create(MessageTypes.Ping), ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
    }

    private async Task ReadLoopAsync(SslStream ssl, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var msg = await FrameCodec.ReadAsync(ssl, ct).ConfigureAwait(false);
                if (msg == null) break;
                Interlocked.Exchange(ref _lastRx, Environment.TickCount64);
                try { Handle(msg); } catch (Exception ex) { ServerError?.Invoke("Bad message: " + ex.Message); }
            }
        }
        catch (Exception) { /* connection dropped */ }

        if (ct.IsCancellationRequested) return;
        _authTcs?.TrySetException(new IOException("Connection closed"));
        _ = OnConnectionLostAsync();
    }

    private void Handle(Message m)
    {
        switch (m.Type)
        {
            case MessageTypes.LoginSuccess:
                ApplyLoginSuccess(m);
                _authTcs?.TrySetResult(m);
                break;
            case MessageTypes.LoginFailed:
            case MessageTypes.RegisterSuccess:
            case MessageTypes.RegisterFailed:
                _authTcs?.TrySetResult(m);
                break;
            case MessageTypes.ChannelsList:
                Channels = m.GetObject<List<ChannelInfo>>("channels") ?? new();
                ChannelsChanged?.Invoke();
                break;
            case MessageTypes.UsersList:
                // only the list for the channel we are in drives the UI
                if (m.GetString("channelName") is { } ch && ch != CurrentChannel) break;
                Users = m.GetObject<List<UserInfo>>("users") ?? new();
                UsersChanged?.Invoke();
                break;
            case MessageTypes.ChannelJoined:
            case MessageTypes.ChannelLeft:
                CurrentChannel = m.GetString("channelName") ?? CurrentChannel;
                _rejoinChannel = CurrentChannel;
                SelfChanged?.Invoke();
                ChatReceived?.Invoke(new ChatEntry("", $"Joined channel {CurrentChannel}", DateTimeOffset.Now, CurrentChannel, IsSystem: true));
                break;
            case MessageTypes.ChatMessage:
                ChatReceived?.Invoke(new ChatEntry(m.From ?? "?", m.Content ?? "", m.Timestamp ?? DateTimeOffset.Now,
                    m.Channel ?? CurrentChannel, IsWhisper: m.GetBool("whisper"), IsAction: m.GetBool("action"),
                    IsOwn: string.Equals(m.From, Username, StringComparison.Ordinal)));
                break;
            case MessageTypes.UserJoined:
            case MessageTypes.UserLeft:
                ChatReceived?.Invoke(new ChatEntry("", m.Content ?? "", DateTimeOffset.Now, m.Channel ?? CurrentChannel, IsSystem: true));
                break;
            case MessageTypes.PermissionGranted:
                if (string.Equals(m.GetString("username"), Username, StringComparison.Ordinal))
                {
                    var p = m.GetString("permission");
                    if (p == Permissions.Admin) { IsAdmin = true; CanCreateChannels = true; }
                    else if (p == Permissions.CreateChannels) CanCreateChannels = true;
                    SelfChanged?.Invoke();
                }
                ChatReceived?.Invoke(new ChatEntry("", $"{m.GetString("username")} was granted {m.GetString("permission")}", DateTimeOffset.Now, CurrentChannel, IsSystem: true));
                break;
            case MessageTypes.Error:
                if (m.GetBool("fatal"))
                {
                    // e.g. replaced by a newer login of the same account: do NOT auto-reconnect (that would kick the other device back)
                    var reason = m.Content ?? "Disconnected by the server";
                    _ = DisconnectInternalAsync(userInitiated: true).ContinueWith(_ => SessionEnded?.Invoke(reason), TaskScheduler.Default);
                }
                else ServerError?.Invoke(m.Content ?? "Unknown error");
                break;
            case MessageTypes.Pong:
                break;
        }
    }

    // =============== teardown / reconnect ===============

    private async Task OnConnectionLostAsync()
    {
        if (_userDisconnected) return;
        TearDownTransport();
        _voice?.Dispose(); _voice = null;
        SetState(ConnectionState.Reconnecting);
        ChatReceived?.Invoke(new ChatEntry("", "Connection lost - reconnecting…", DateTimeOffset.Now, CurrentChannel, IsSystem: true));

        var delay = TimeSpan.FromSeconds(1);
        var ct = _lifetimeCts?.Token ?? CancellationToken.None;
        while (!ct.IsCancellationRequested && !_userDisconnected)
        {
            try { await Task.Delay(delay, ct).ConfigureAwait(false); } catch { return; }
            try
            {
                await OpenAsync(interactive: false, ct).ConfigureAwait(false);
                var res = await LoginAsync(ct).ConfigureAwait(false);
                if (!res.Success)
                {
                    await DisconnectInternalAsync(userInitiated: true);
                    SessionEnded?.Invoke("Could not log back in: " + res.Error);
                    return;
                }
                if (!string.IsNullOrEmpty(_rejoinChannel) && _rejoinChannel != CurrentChannel)
                    await JoinChannelAsync(_rejoinChannel, _rejoinPassword).ConfigureAwait(false);
                ChatReceived?.Invoke(new ChatEntry("", "Reconnected", DateTimeOffset.Now, CurrentChannel, IsSystem: true));
                return;
            }
            catch (AuthenticationException ex) { await DisconnectInternalAsync(userInitiated: true); SessionEnded?.Invoke(ex.Message); return; }
            catch (OperationCanceledException) { return; }
            catch (Exception) { TearDownTransport(); }
            delay = TimeSpan.FromSeconds(Math.Min(delay.TotalSeconds * 2, 30));
        }
    }

    private void TearDownTransport()
    {
        CancellationTokenSource? cts; SslStream? ssl; TcpClient? tcp;
        lock (_stateLock) { cts = _connCts; ssl = _ssl; tcp = _tcp; _connCts = null; _ssl = null; _tcp = null; }
        try { cts?.Cancel(); } catch { }
        try { ssl?.Dispose(); } catch { }
        try { tcp?.Dispose(); } catch { }
    }

    public Task DisconnectAsync() => DisconnectInternalAsync(userInitiated: true);

    private Task DisconnectInternalAsync(bool userInitiated)
    {
        if (userInitiated) _userDisconnected = true;
        try { _lifetimeCts?.Cancel(); } catch { }
        TearDownTransport();
        _voice?.Dispose(); _voice = null;
        Channels = Array.Empty<ChannelInfo>();
        Users = Array.Empty<UserInfo>();
        CurrentChannel = "";
        _rejoinChannel = null;
        if (State != ConnectionState.Disconnected) SetState(ConnectionState.Disconnected);
        return Task.CompletedTask;
    }

    private void SetState(ConnectionState s)
    {
        if (State == s) return;
        State = s;
        StateChanged?.Invoke(s);
    }

    public void Dispose() => DisconnectInternalAsync(true);
}
