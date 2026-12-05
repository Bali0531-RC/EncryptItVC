using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.RegularExpressions;
using EncryptItVC.Core.Protocol;
using EncryptItVC.Core.Voice;

namespace EncryptItVC.Server;

public sealed partial class VoiceServer : IDisposable
{
    private static readonly Regex UsernameRx = new(@"^[A-Za-z0-9_.\-]{3,24}$", RegexOptions.Compiled);
    private static readonly TimeSpan AuthTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan IdleTimeout = TimeSpan.FromSeconds(45);

    private readonly ServerConfig _config;
    private readonly Database _db;
    private readonly X509Certificate2 _cert;
    private readonly object _state = new();
    private readonly Dictionary<string, UserRecord> _users = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ChannelState> _channels = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<ClientSession> _sessions = new();
    private readonly Dictionary<uint, ClientSession> _byVoiceId = new();
    private readonly Dictionary<IPAddress, (int Failures, DateTime Since)> _loginFailures = new();

    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private readonly string _defaultChannel;

    public VoiceServer(ServerConfig config)
    {
        _config = config;
        _defaultChannel = config.Channels.Default_Channel;
        _db = new Database(config.Resolve(config.Database.Path));
        _cert = TlsCertificate.LoadOrCreate(config);

        foreach (var u in _db.LoadUsers()) _users[u.Username] = u;
        EnsureAdmin();
        foreach (var c in _db.LoadChannels())
            _channels[c.Name] = new ChannelState { Name = c.Name, Owner = c.Owner, IsPrivate = c.IsPrivate, PasswordHash = c.PasswordHash };
        if (!_channels.ContainsKey(_defaultChannel))
        {
            var rec = new ChannelRecord { Name = _defaultChannel, Owner = config.Admin.Username };
            _db.SaveChannel(rec);
            _channels[_defaultChannel] = new ChannelState { Name = _defaultChannel, Owner = rec.Owner };
        }
        Log.Info($"Loaded {_users.Count} account(s) and {_channels.Count} channel(s)");
    }

    public int TcpPort => ((IPEndPoint)_listener!.LocalEndpoint).Port;
    public string CertificateFingerprint => TlsCertificate.Fingerprint(_cert);

    private void EnsureAdmin()
    {
        var name = _config.Admin.Username;
        if (!_users.TryGetValue(name, out var admin))
        {
            admin = new UserRecord { Username = name };
            _users[name] = admin;
        }
        admin.IsAdmin = true;
        admin.CanCreateChannels = true;
        // the config is the source of truth for the admin password
        if (string.IsNullOrEmpty(admin.PasswordHash) || !Passwords.Verify(_config.Admin.Password, admin.PasswordHash))
            admin.PasswordHash = Passwords.Hash(_config.Admin.Password);
        _db.SaveUser(admin);
        if (_config.Admin.Password is "change-me-please" or "admin123" || _config.Admin.Password.Length < 8)
            Log.Warn("The admin password in config.yml is a default or very short one - change it!");
    }

    // =============== lifecycle ===============

    public async Task RunAsync(CancellationToken ct)
    {
        _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var ip = IPAddress.Parse(_config.Server.Host);
        _listener = new TcpListener(ip, _config.Server.Port);
        _listener.Start();
        StartVoice(ip, _config.Server.Voice_Port);

        Log.Info($"{_config.Server.Name} listening on {ip}:{TcpPort} (TLS) and udp/{_config.Server.Voice_Port} (voice)");
        Log.Info($"TLS certificate SHA-256: {string.Join(' ', Enumerable.Range(0, CertificateFingerprint.Length / 4).Select(i => CertificateFingerprint.Substring(i * 4, 4)))}");
        Log.Info($"Admin account: '{_config.Admin.Username}'. Press Ctrl+C to stop.");

        _ = Task.Run(() => MonitorAsync(_cts.Token));
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                var tcp = await _listener.AcceptTcpClientAsync(_cts.Token).ConfigureAwait(false);
                _ = Task.Run(() => HandleConnectionAsync(tcp, _cts.Token));
            }
        }
        catch (OperationCanceledException) { }
        finally { Shutdown(); }
    }

    private void Shutdown()
    {
        _listener?.Stop();
        StopVoice();
        ClientSession[] all;
        lock (_state) all = _sessions.ToArray();
        foreach (var s in all) CloseSession(s);
        Log.Info("Server stopped");
    }

    public void Dispose()
    {
        try { _cts?.Cancel(); } catch { }
        _db.Dispose();
        _cert.Dispose();
    }

    private async Task MonitorAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try { await Task.Delay(5000, ct).ConfigureAwait(false); } catch { return; }
            ClientSession[] all;
            lock (_state) all = _sessions.ToArray();
            var now = Environment.TickCount64;
            foreach (var s in all)
            {
                if (!s.IsAuthenticated && DateTime.UtcNow - s.ConnectedAt > AuthTimeout) { Log.Debug($"#{s.Id} login timeout"); CloseSession(s); }
                else if (now - Interlocked.Read(ref s.LastRxTicks) > IdleTimeout.TotalMilliseconds) { Log.Info($"'{s.Username}' timed out"); CloseSession(s); }
            }
        }
    }

    // =============== connection handling ===============

    private async Task HandleConnectionAsync(TcpClient tcp, CancellationToken ct)
    {
        ClientSession? session = null;
        try
        {
            var remote = ((IPEndPoint)tcp.Client.RemoteEndPoint!).Address;
            bool full;
            lock (_state) full = _sessions.Count >= _config.Security.Max_Connections;
            if (full) { Log.Warn($"Rejecting {remote}: server full"); tcp.Dispose(); return; }

            tcp.NoDelay = true;
            tcp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
            var ssl = new SslStream(tcp.GetStream(), false);
            using (var hs = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                hs.CancelAfter(TimeSpan.FromSeconds(10));
                await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                {
                    ServerCertificate = _cert,
                    EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                    ClientCertificateRequired = false,
                }, hs.Token).ConfigureAwait(false);
            }

            session = new ClientSession { Tcp = tcp, Stream = ssl, RemoteAddress = remote };
            lock (_state) _sessions.Add(session);
            Log.Debug($"#{session.Id} connected from {remote}");

            while (!ct.IsCancellationRequested)
            {
                var msg = await FrameCodec.ReadAsync(ssl, ct).ConfigureAwait(false);
                if (msg == null) break;
                Interlocked.Exchange(ref session.LastRxTicks, Environment.TickCount64);
                try { await ProcessAsync(session, msg).ConfigureAwait(false); }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    Log.Error($"Error handling {msg.Type} from '{session.Username}': {ex.Message}");
                    await SendAsync(session, Err("Internal server error")).ConfigureAwait(false);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or SocketException or AuthenticationException or InvalidDataException or OperationCanceledException or ObjectDisposedException)
        {
            Log.Debug($"Connection ended: {ex.GetType().Name}: {ex.Message}");
        }
        catch (Exception ex) { Log.Error($"Connection error: {ex}"); }
        finally
        {
            if (session != null) CloseSession(session); else tcp.Dispose();
        }
    }

    private async Task ProcessAsync(ClientSession s, Message m)
    {
        if (!s.IsAuthenticated && m.Type is not (MessageTypes.Login or MessageTypes.Register or MessageTypes.Ping))
        {
            await SendAsync(s, Err("Please log in first")).ConfigureAwait(false);
            return;
        }
        switch (m.Type)
        {
            case MessageTypes.Ping: await SendAsync(s, Message.Create(MessageTypes.Pong)).ConfigureAwait(false); break;
            case MessageTypes.Login: await HandleLoginAsync(s, m).ConfigureAwait(false); break;
            case MessageTypes.Register: await HandleRegisterAsync(s, m).ConfigureAwait(false); break;
            case MessageTypes.CreateChannel: await HandleCreateChannelAsync(s, m).ConfigureAwait(false); break;
            case MessageTypes.DeleteChannel: await HandleDeleteChannelAsync(s, m).ConfigureAwait(false); break;
            case MessageTypes.JoinChannel: await HandleJoinChannelAsync(s, m.GetString("channelName") ?? "", m.GetString("password") ?? "").ConfigureAwait(false); break;
            case MessageTypes.LeaveChannel: await MoveToChannelAsync(s, _defaultChannel, MessageTypes.ChannelLeft).ConfigureAwait(false); break;
            case MessageTypes.ChatMessage: await HandleChatAsync(s, m).ConfigureAwait(false); break;
            case MessageTypes.GetChannels: await SendAsync(s, BuildChannelsList()).ConfigureAwait(false); break;
            case MessageTypes.GetUsers: await HandleGetUsersAsync(s, m).ConfigureAwait(false); break;
            case MessageTypes.GrantPermission: await HandleGrantAsync(s, m).ConfigureAwait(false); break;
            case MessageTypes.UpdateVoiceStatus: await HandleVoiceStatusAsync(s, m).ConfigureAwait(false); break;
            default: Log.Debug($"Unknown message type '{m.Type}' from #{s.Id}"); break;
        }
    }

    // =============== auth ===============

    private bool IsThrottled(IPAddress ip)
    {
        lock (_state)
        {
            if (!_loginFailures.TryGetValue(ip, out var f)) return false;
            if (DateTime.UtcNow - f.Since > TimeSpan.FromMinutes(5)) { _loginFailures.Remove(ip); return false; }
            return f.Failures >= 10;
        }
    }

    private void RecordFailure(IPAddress ip)
    {
        lock (_state)
        {
            _loginFailures.TryGetValue(ip, out var f);
            _loginFailures[ip] = f.Failures == 0 ? (1, DateTime.UtcNow) : (f.Failures + 1, f.Since);
        }
    }

    private async Task HandleLoginAsync(ClientSession s, Message m)
    {
        if (s.IsAuthenticated) return;
        var username = (m.GetString("username") ?? "").Trim();
        var password = m.GetString("password") ?? "";

        if (IsThrottled(s.RemoteAddress))
        {
            await Task.Delay(2000).ConfigureAwait(false);
            await SendAsync(s, FailMsg(MessageTypes.LoginFailed, "Too many failed attempts, try again in a few minutes")).ConfigureAwait(false);
            return;
        }

        UserRecord? user;
        lock (_state) _users.TryGetValue(username, out user);
        var ok = user != null && await Task.Run(() => Passwords.Verify(password, user.PasswordHash)).ConfigureAwait(false);
        if (!ok)
        {
            RecordFailure(s.RemoteAddress);
            await Task.Delay(400).ConfigureAwait(false);
            await SendAsync(s, FailMsg(MessageTypes.LoginFailed, "Invalid username or password")).ConfigureAwait(false);
            Log.Warn($"Failed login for '{username}' from {s.RemoteAddress}");
            return;
        }

        // one session per account: a new login replaces the old one
        ClientSession? previous;
        lock (_state) previous = _sessions.FirstOrDefault(x => x != s && x.IsAuthenticated && string.Equals(x.Username, user!.Username, StringComparison.OrdinalIgnoreCase));
        if (previous != null)
        {
            await SendAsync(previous, Err("You were logged out because this account signed in from another location").Set("fatal", true)).ConfigureAwait(false);
            CloseSession(previous);
        }

        s.User = user;
        s.MasterKey = VoiceCrypto.GenerateMasterKey();
        s.Crypto = VoiceCrypto.ForServer(s.MasterKey);
        lock (_state)
        {
            do { s.VoiceId = (uint)RandomNumberGenerator.GetInt32(1, int.MaxValue); } while (_byVoiceId.ContainsKey(s.VoiceId));
            _byVoiceId[s.VoiceId] = s;
            var lobby = _channels[_defaultChannel];
            s.Channel = lobby;
            lobby.Members.Add(s);
            lobby.Publish();
        }
        _db.TouchLogin(user!.Username);

        var reply = Message.Create(MessageTypes.LoginSuccess,
            ("username", user.Username), ("isAdmin", user.IsAdmin), ("canCreateChannels", user.CanCreateChannels || user.IsAdmin),
            ("currentChannel", _defaultChannel), ("serverName", _config.Server.Name), ("protocol", ProtocolLimits.Version),
            ("voice", new VoiceSessionInfo(_config.Server.Voice_Port, s.VoiceId, Convert.ToBase64String(s.MasterKey))));
        await SendAsync(s, reply).ConfigureAwait(false);
        Log.Info($"'{user.Username}' logged in from {s.RemoteAddress}");

        await BroadcastChannelAsync(s.Channel!, SystemMsg(MessageTypes.UserJoined, s.Channel!.Name, $"{user.Username} joined the channel"), except: s).ConfigureAwait(false);
        await BroadcastUsersAsync(s.Channel!).ConfigureAwait(false);
        await BroadcastChannelsListAsync().ConfigureAwait(false);
    }

    private async Task HandleRegisterAsync(ClientSession s, Message m)
    {
        var username = (m.GetString("username") ?? "").Trim();
        var password = m.GetString("password") ?? "";

        string? problem = null;
        if (!UsernameRx.IsMatch(username)) problem = "Username must be 3-24 characters: letters, digits, '_', '-' or '.'";
        else if (password.Length < ProtocolLimits.MinPasswordLength) problem = $"Password must be at least {ProtocolLimits.MinPasswordLength} characters";
        else if (password.Length > 128) problem = "Password too long";
        else if (IsThrottled(s.RemoteAddress)) problem = "Too many attempts, try again later";
        if (problem != null) { await SendAsync(s, FailMsg(MessageTypes.RegisterFailed, problem)).ConfigureAwait(false); return; }

        var hash = await Task.Run(() => Passwords.Hash(password)).ConfigureAwait(false);
        lock (_state)
        {
            if (_users.ContainsKey(username)) problem = "Username already exists";
            else _users[username] = new UserRecord { Username = username, PasswordHash = hash };
        }
        if (problem != null) { await SendAsync(s, FailMsg(MessageTypes.RegisterFailed, problem)).ConfigureAwait(false); return; }

        UserRecord rec; lock (_state) rec = _users[username];
        _db.SaveUser(rec);
        Log.Info($"Registered '{username}'");
        await SendAsync(s, new Message { Type = MessageTypes.RegisterSuccess, Content = "User registered successfully" }).ConfigureAwait(false);
    }

    // =============== channels ===============

    private static bool ValidChannelName(string n) => n.Length is >= 1 and <= ProtocolLimits.MaxChannelNameLength && n.All(c => !char.IsControl(c));

    private async Task HandleCreateChannelAsync(ClientSession s, Message m)
    {
        if (!(s.User!.CanCreateChannels || s.User.IsAdmin)) { await SendAsync(s, Err("No permission to create channels")).ConfigureAwait(false); return; }
        var name = (m.GetString("channelName") ?? "").Trim();
        var isPrivate = m.GetBool("isPrivate");
        var password = m.GetString("password") ?? "";
        if (!ValidChannelName(name)) { await SendAsync(s, Err($"Channel name must be 1-{ProtocolLimits.MaxChannelNameLength} characters")).ConfigureAwait(false); return; }
        if (isPrivate && password.Length == 0) { await SendAsync(s, Err("Private channels need a password")).ConfigureAwait(false); return; }

        var hash = password.Length > 0 ? await Task.Run(() => Passwords.Hash(password)).ConfigureAwait(false) : "";
        string? problem = null;
        lock (_state)
        {
            if (_channels.ContainsKey(name)) problem = "Channel already exists";
            else if (_channels.Count >= _config.Channels.Max_Channels) problem = "Channel limit reached";
            else _channels[name] = new ChannelState { Name = name, Owner = s.Username, IsPrivate = isPrivate, PasswordHash = hash };
        }
        if (problem != null) { await SendAsync(s, Err(problem)).ConfigureAwait(false); return; }

        _db.SaveChannel(new ChannelRecord { Name = name, Owner = s.Username, IsPrivate = isPrivate, PasswordHash = hash });
        Log.Info($"Channel '{name}' created by '{s.Username}'");
        await SendAsync(s, Message.Create(MessageTypes.ChannelCreated, ("channelName", name), ("owner", s.Username), ("isPrivate", isPrivate))).ConfigureAwait(false);
        await BroadcastChannelsListAsync().ConfigureAwait(false);
    }

    private async Task HandleDeleteChannelAsync(ClientSession s, Message m)
    {
        var name = m.GetString("channelName") ?? "";
        ChannelState? ch; ClientSession[] members = Array.Empty<ClientSession>();
        string? problem = null;
        lock (_state)
        {
            if (!_channels.TryGetValue(name, out ch)) problem = "Channel does not exist";
            else if (string.Equals(ch.Name, _defaultChannel, StringComparison.OrdinalIgnoreCase)) problem = "The default channel cannot be deleted";
            else if (!s.User!.IsAdmin && !string.Equals(ch.Owner, s.Username, StringComparison.OrdinalIgnoreCase)) problem = "Only the owner or an admin can delete this channel";
            else { members = ch.Members.ToArray(); _channels.Remove(ch.Name); }
        }
        if (problem != null) { await SendAsync(s, Err(problem)).ConfigureAwait(false); return; }
        _db.DeleteChannel(ch!.Name);
        Log.Info($"Channel '{ch.Name}' deleted by '{s.Username}'");
        foreach (var member in members) await MoveToChannelAsync(member, _defaultChannel, MessageTypes.ChannelJoined, force: true, notice: $"Channel '{ch.Name}' was deleted").ConfigureAwait(false);
        await BroadcastChannelsListAsync().ConfigureAwait(false);
    }

    private async Task HandleJoinChannelAsync(ClientSession s, string name, string password)
    {
        ChannelState? ch;
        lock (_state) _channels.TryGetValue(name, out ch);
        if (ch == null) { await SendAsync(s, Err("Channel does not exist")).ConfigureAwait(false); return; }

        var privileged = s.User!.IsAdmin || string.Equals(ch.Owner, s.Username, StringComparison.OrdinalIgnoreCase);
        if (ch.PasswordHash.Length > 0 && !privileged)
        {
            var ok = password.Length > 0 && await Task.Run(() => Passwords.Verify(password, ch.PasswordHash)).ConfigureAwait(false);
            if (!ok) { await SendAsync(s, Err("Incorrect channel password")).ConfigureAwait(false); return; }
        }
        await MoveToChannelAsync(s, ch.Name, MessageTypes.ChannelJoined).ConfigureAwait(false);
    }

    private async Task MoveToChannelAsync(ClientSession s, string target, string replyType, bool force = false, string? notice = null)
    {
        ChannelState? old, next;
        lock (_state)
        {
            old = s.Channel;
            if (!_channels.TryGetValue(target, out next)) return;
            old?.Members.Remove(s);
            old?.Publish();
            next.Members.Add(s);
            next.Publish();
            s.Channel = next;
        }

        if (old != null && old != next)
        {
            await BroadcastChannelAsync(old, SystemMsg(MessageTypes.UserLeft, old.Name, $"{s.Username} left the channel")).ConfigureAwait(false);
            await BroadcastUsersAsync(old).ConfigureAwait(false);
        }
        await SendAsync(s, Message.Create(replyType, ("channelName", next.Name))).ConfigureAwait(false);
        if (notice != null) await SendAsync(s, SystemMsg(MessageTypes.ChatMessage, next.Name, notice)).ConfigureAwait(false);
        if (old != next)
            await BroadcastChannelAsync(next, SystemMsg(MessageTypes.UserJoined, next.Name, $"{s.Username} joined the channel"), except: s).ConfigureAwait(false);
        await BroadcastUsersAsync(next).ConfigureAwait(false);
        await BroadcastChannelsListAsync().ConfigureAwait(false);
        Log.Info($"'{s.Username}' -> channel '{next.Name}'");
    }

    // =============== chat / users / permissions ===============

    private async Task HandleChatAsync(ClientSession s, Message m)
    {
        var text = (m.Content ?? "").Trim();
        if (text.Length == 0) return;
        if (text.Length > ProtocolLimits.MaxChatLength) text = text[..ProtocolLimits.MaxChatLength];

        var chat = new Message
        {
            Type = MessageTypes.ChatMessage, From = s.Username, Channel = s.Channel?.Name,
            Content = text, Timestamp = DateTimeOffset.Now,
        };
        if (m.GetBool("action")) chat.Set("action", true);

        var to = m.GetString("to");
        if (!string.IsNullOrEmpty(to))
        {
            ClientSession? target;
            lock (_state) target = _sessions.FirstOrDefault(x => x.IsAuthenticated && string.Equals(x.Username, to, StringComparison.OrdinalIgnoreCase));
            if (target == null) { await SendAsync(s, Err($"User '{to}' is not online")).ConfigureAwait(false); return; }
            chat.To = target.Username;
            chat.Set("whisper", true);
            await SendAsync(target, chat).ConfigureAwait(false);
            if (target != s) await SendAsync(s, chat).ConfigureAwait(false);
            return;
        }
        if (s.Channel == null) return;
        await BroadcastChannelAsync(s.Channel, chat).ConfigureAwait(false);
        Log.Debug($"[{s.Channel.Name}] {s.Username}: {text}");
    }

    private async Task HandleGetUsersAsync(ClientSession s, Message m)
    {
        var name = m.GetString("channelName") ?? s.Channel?.Name ?? _defaultChannel;
        ChannelState? ch;
        lock (_state) _channels.TryGetValue(name, out ch);
        if (ch == null) { await SendAsync(s, Err("Channel does not exist")).ConfigureAwait(false); return; }
        await SendAsync(s, BuildUsersList(ch)).ConfigureAwait(false);
    }

    private async Task HandleGrantAsync(ClientSession s, Message m)
    {
        if (!s.User!.IsAdmin) { await SendAsync(s, Err("Admin permission required")).ConfigureAwait(false); return; }
        var target = (m.GetString("username") ?? "").Trim();
        var permission = m.GetString("permission") ?? "";
        UserRecord? user; ClientSession? online;
        lock (_state)
        {
            _users.TryGetValue(target, out user);
            online = _sessions.FirstOrDefault(x => x.IsAuthenticated && string.Equals(x.Username, target, StringComparison.OrdinalIgnoreCase));
        }
        if (user == null) { await SendAsync(s, Err("User does not exist")).ConfigureAwait(false); return; }

        switch (permission)
        {
            case Permissions.CreateChannels: user.CanCreateChannels = true; break;
            case Permissions.Admin: user.IsAdmin = true; user.CanCreateChannels = true; break;
            default: await SendAsync(s, Err("Unknown permission")).ConfigureAwait(false); return;
        }
        _db.SaveUser(user);
        Log.Info($"'{s.Username}' granted {permission} to '{user.Username}'");

        var note = Message.Create(MessageTypes.PermissionGranted, ("username", user.Username), ("permission", permission));
        await SendAsync(s, note).ConfigureAwait(false);
        if (online != null && online != s)
        {
            await SendAsync(online, note).ConfigureAwait(false);
            if (online.Channel != null) await BroadcastUsersAsync(online.Channel).ConfigureAwait(false);
        }
    }

    private async Task HandleVoiceStatusAsync(ClientSession s, Message m)
    {
        s.IsMuted = m.GetBool("isMuted");
        s.IsDeafened = m.GetBool("isDeafened");
        if (s.IsDeafened) s.IsMuted = true;
        if (s.Channel != null) await BroadcastUsersAsync(s.Channel).ConfigureAwait(false);
    }

    // =============== message builders / broadcast ===============

    private static Message Err(string text) => new() { Type = MessageTypes.Error, Content = text };
    private static Message FailMsg(string type, string text) => new() { Type = type, Content = text };
    private static Message SystemMsg(string type, string channel, string text) =>
        new() { Type = type, From = "SERVER", Channel = channel, Content = text, Timestamp = DateTimeOffset.Now };

    private Message BuildChannelsList()
    {
        ChannelInfo[] list;
        lock (_state)
            list = _channels.Values
                .OrderBy(c => !string.Equals(c.Name, _defaultChannel, StringComparison.OrdinalIgnoreCase)).ThenBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
                .Select(c => new ChannelInfo(c.Name, c.Owner, c.Members.Count, c.IsPrivate, c.PasswordHash.Length > 0)).ToArray();
        return Message.Create(MessageTypes.ChannelsList, ("channels", list));
    }

    private Message BuildUsersList(ChannelState ch)
    {
        UserInfo[] users;
        lock (_state)
            users = ch.Members.Select(x => new UserInfo(x.Username, x.VoiceId, x.IsMuted, x.IsDeafened, x.User!.IsAdmin, x.User.CanCreateChannels || x.User.IsAdmin)).ToArray();
        return Message.Create(MessageTypes.UsersList, ("channelName", ch.Name), ("users", users));
    }

    private Task BroadcastChannelsListAsync() => BroadcastAllAsync(BuildChannelsList());

    private Task BroadcastUsersAsync(ChannelState ch) => BroadcastChannelAsync(ch, BuildUsersList(ch));

    private Task BroadcastChannelAsync(ChannelState ch, Message m, ClientSession? except = null)
    {
        var targets = ch.Snapshot;
        return Task.WhenAll(targets.Where(t => t != except).Select(t => SendAsync(t, m)));
    }

    private Task BroadcastAllAsync(Message m)
    {
        ClientSession[] all;
        lock (_state) all = _sessions.Where(x => x.IsAuthenticated).ToArray();
        return Task.WhenAll(all.Select(t => SendAsync(t, m)));
    }

    private async Task SendAsync(ClientSession s, Message m)
    {
        if (s.Closed) return;
        try
        {
            await s.WriteLock.WaitAsync().ConfigureAwait(false);
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                await FrameCodec.WriteAsync(s.Stream, m, cts.Token).ConfigureAwait(false);
            }
            finally { s.WriteLock.Release(); }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException or SocketException or InvalidOperationException)
        {
            CloseSession(s);
        }
    }

    /// <summary>Test hook: abruptly closes the TCP link of a user, as a network failure would.</summary>
    public void DropAllConnectionsForTest(string username)
    {
        ClientSession[] hits;
        lock (_state) hits = _sessions.Where(x => string.Equals(x.Username, username, StringComparison.OrdinalIgnoreCase)).ToArray();
        foreach (var s in hits) { try { s.Tcp.Client.Close(); } catch { } }
    }

    // =============== teardown ===============

    private void CloseSession(ClientSession s)
    {
        ChannelState? ch = null;
        bool wasAuthenticated;
        lock (_state)
        {
            if (s.Closed) return;
            s.Closed = true;
            wasAuthenticated = s.IsAuthenticated;
            _sessions.Remove(s);
            if (s.VoiceId != 0) _byVoiceId.Remove(s.VoiceId);
            if (s.Channel != null) { ch = s.Channel; ch.Members.Remove(s); ch.Publish(); }
        }
        try { s.Stream.Dispose(); } catch { }
        try { s.Tcp.Dispose(); } catch { }
        s.Crypto?.Dispose();

        if (wasAuthenticated)
        {
            Log.Info($"'{s.Username}' disconnected");
            if (ch != null)
            {
                _ = BroadcastChannelAsync(ch, SystemMsg(MessageTypes.UserLeft, ch.Name, $"{s.Username} disconnected"));
                _ = BroadcastUsersAsync(ch);
            }
            _ = BroadcastChannelsListAsync();
        }
    }
}
