using EncryptItVC.Core.Client;
using EncryptItVC.Core.Protocol;
using EncryptItVC.Core.Voice;

namespace EncryptItVC.Tests;

public class IntegrationTests
{
    [Fact]
    public async Task Register_login_and_auth_failures()
    {
        await using var fx = new ServerFixture();
        using var c = fx.NewClient();

        var bad = await c.ConnectAsync("127.0.0.1", fx.Port, "admin", "wrong-password", false);
        Assert.False(bad.Success); Assert.Contains("Invalid", bad.Error);

        var weak = await c.ConnectAsync("127.0.0.1", fx.Port, "alice", "123", true);
        Assert.False(weak.Success); Assert.Contains("at least", weak.Error);

        var reg = await c.ConnectAsync("127.0.0.1", fx.Port, "alice", "secret-pass", true);
        Assert.True(reg.Success, reg.Error);
        Assert.Equal("Lobby", c.CurrentChannel);
        Assert.False(c.IsAdmin);
        Assert.True(await Wait.Until(() => c.Users.Any(u => u.Username == "alice")));
        await c.DisconnectAsync();

        var dup = await c.ConnectAsync("127.0.0.1", fx.Port, "ALICE", "secret-pass", true);
        Assert.False(dup.Success); Assert.Contains("exists", dup.Error);

        var again = await c.ConnectAsync("127.0.0.1", fx.Port, "alice", "secret-pass", false);
        Assert.True(again.Success, again.Error);
    }

    [Fact]
    public async Task Certificate_is_pinned_and_a_changed_certificate_is_refused()
    {
        await using var fx = new ServerFixture();
        var trust = new MemoryTrustStore();
        var prompts = 0;
        using var c = new EncryptItClient(trust, new VoiceSettings()) { CertificatePrompt = (_, _, _, _) => { prompts++; return Task.FromResult(true); } };
        Assert.True((await fx.Admin(c)).Success);
        Assert.Equal(1, prompts);
        await c.DisconnectAsync();
        Assert.True((await fx.Admin(c)).Success);
        Assert.Equal(1, prompts); // pinned: no second prompt

        trust.Pin($"127.0.0.1:{fx.Port}", "00FF");
        using var d = new EncryptItClient(trust, new VoiceSettings()) { CertificatePrompt = (_, _, _, changed) => Task.FromResult(!changed) };
        var res = await fx.Admin(d);
        Assert.False(res.Success); Assert.Contains("changed", res.Error);

        using var e = new EncryptItClient(new MemoryTrustStore(), new VoiceSettings()) { CertificatePrompt = (_, _, _, _) => Task.FromResult(false) };
        Assert.False((await fx.Admin(e)).Success);
    }

    [Fact]
    public async Task Channels_permissions_passwords_and_chat()
    {
        await using var fx = new ServerFixture();
        using var admin = fx.NewClient(); using var bob = fx.NewClient();
        var errors = new List<string>(); bob.ServerError += errors.Add;
        var chats = new List<ChatEntry>(); bob.ChatReceived += e => { lock (chats) chats.Add(e); };

        Assert.True((await fx.Admin(admin)).Success);
        Assert.True(admin.IsAdmin && admin.CanCreateChannels);
        Assert.True((await bob.ConnectAsync("127.0.0.1", fx.Port, "bob", "bobs-password", true)).Success);

        // no permission -> error
        await bob.CreateChannelAsync("Nope", false, "");
        Assert.True(await Wait.Until(() => errors.Any(e => e.Contains("permission"))));

        // admin creates a private channel, bob needs the password
        await admin.CreateChannelAsync("Secret", true, "pw123456");
        Assert.True(await Wait.Until(() => bob.Channels.Any(c => c.Name == "Secret" && c.HasPassword)));
        await bob.JoinChannelAsync("Secret", "wrong");
        Assert.True(await Wait.Until(() => errors.Any(e => e.Contains("password"))));
        Assert.Equal("Lobby", bob.CurrentChannel);
        await bob.JoinChannelAsync("Secret", "pw123456");
        Assert.True(await Wait.Until(() => bob.CurrentChannel == "Secret"));
        Assert.True(await Wait.Until(() => bob.Users.Count == 1));

        // chat is channel-scoped: admin (Lobby) doesn't see bob's message, then follows him
        var adminChats = new List<ChatEntry>(); admin.ChatReceived += e => { lock (adminChats) adminChats.Add(e); };
        await bob.SendChatAsync("hello secret room");
        Assert.True(await Wait.Until(() => { lock (chats) return chats.Any(c => c.Text == "hello secret room" && c.IsOwn); }));
        await Task.Delay(200);
        lock (adminChats) Assert.DoesNotContain(adminChats, c => c.Text == "hello secret room");

        await admin.JoinChannelAsync("Secret");   // owner/admin bypasses the password
        Assert.True(await Wait.Until(() => admin.CurrentChannel == "Secret"));
        Assert.True(await Wait.Until(() => admin.Users.Count == 2 && bob.Users.Count == 2));
        await admin.SendChatAsync("/me waves");
        Assert.True(await Wait.Until(() => { lock (chats) return chats.Any(c => c.IsAction && c.Text == "waves" && c.From == "admin"); }));
        await admin.SendChatAsync("/w bob psst");
        Assert.True(await Wait.Until(() => { lock (chats) return chats.Any(c => c.IsWhisper && c.Text == "psst"); }));

        // grant -> bob can now create channels
        await admin.GrantPermissionAsync("bob", Permissions.CreateChannels);
        Assert.True(await Wait.Until(() => bob.CanCreateChannels));
        await bob.CreateChannelAsync("Bobs", false, "");
        Assert.True(await Wait.Until(() => admin.Channels.Any(c => c.Name == "Bobs")));

        // deleting a channel moves its members to the default channel
        await bob.JoinChannelAsync("Bobs");
        Assert.True(await Wait.Until(() => bob.CurrentChannel == "Bobs"));
        await bob.DeleteChannelAsync("Bobs");
        Assert.True(await Wait.Until(() => bob.CurrentChannel == "Lobby" && !bob.Channels.Any(c => c.Name == "Bobs")));
    }

    [Fact]
    public async Task State_persists_across_server_restarts_and_admin_password_follows_config()
    {
        var dir = Path.Combine(Path.GetTempPath(), "encryptitvc-persist-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            EncryptItVC.Server.ServerConfig Cfg(string adminPw)
            {
                var c = new EncryptItVC.Server.ServerConfig { BaseDirectory = dir };
                c.Server.Host = "127.0.0.1"; c.Server.Port = 0; c.Server.Voice_Port = 0; c.Admin.Password = adminPw; c.Logging.File = "";
                return c;
            }
            // run server #1 with real ports
            int Free() { var l = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0); l.Start(); var p = ((System.Net.IPEndPoint)l.LocalEndpoint).Port; l.Stop(); return p; }
            async Task<(EncryptItVC.Server.VoiceServer, CancellationTokenSource, Task, int)> Start(string adminPw)
            {
                var cfg = Cfg(adminPw); cfg.Server.Port = Free(); cfg.Server.Voice_Port = Free();
                var s = new EncryptItVC.Server.VoiceServer(cfg); var cts = new CancellationTokenSource();
                var t = Task.Run(() => s.RunAsync(cts.Token));
                await Task.Delay(300);
                return (s, cts, t, cfg.Server.Port);
            }

            var (s1, cts1, t1, port1) = await Start("first-admin-pass");
            using (var a = new EncryptItClient(new MemoryTrustStore(), new VoiceSettings()) { CertificatePrompt = (_, _, _, _) => Task.FromResult(true) })
            {
                Assert.True((await a.ConnectAsync("127.0.0.1", port1, "carol", "carols-pass", true)).Success);
                using var adm = new EncryptItClient(new MemoryTrustStore(), new VoiceSettings()) { CertificatePrompt = (_, _, _, _) => Task.FromResult(true) };
                Assert.True((await adm.ConnectAsync("127.0.0.1", port1, "admin", "first-admin-pass", false)).Success);
                await adm.CreateChannelAsync("Persistent", false, "");
                Assert.True(await Wait.Until(() => adm.Channels.Any(c => c.Name == "Persistent")));
                await adm.GrantPermissionAsync("carol", Permissions.CreateChannels);
                await Task.Delay(300);
            }
            cts1.Cancel(); await t1; s1.Dispose();

            var (s2, cts2, t2, port2) = await Start("second-admin-pass");
            using (var c = new EncryptItClient(new MemoryTrustStore(), new VoiceSettings()) { CertificatePrompt = (_, _, _, _) => Task.FromResult(true) })
            {
                var r = await c.ConnectAsync("127.0.0.1", port2, "carol", "carols-pass", false);
                Assert.True(r.Success, r.Error);
                Assert.True(c.CanCreateChannels, "permission persisted");
                Assert.True(await Wait.Until(() => c.Channels.Any(x => x.Name == "Persistent")), "channel persisted");
                Assert.False((await c.ConnectAsync("127.0.0.1", port2, "admin", "first-admin-pass", false)).Success);
                Assert.True((await c.ConnectAsync("127.0.0.1", port2, "admin", "second-admin-pass", false)).Success);
            }
            cts2.Cancel(); await t2; s2.Dispose();
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public async Task Encrypted_voice_flows_between_clients_and_respects_mute_and_deafen()
    {
        await using var fx = new ServerFixture();
        var micA = new FakeAudioBackend(); var earsB = new FakeAudioBackend { Amplitude = 0 };
        var settingsA = new VoiceSettings { GateThresholdDb = -60 };
        using var a = fx.NewClient(micA, settingsA); using var b = fx.NewClient(earsB);
        var speaking = new List<(uint, bool)>(); b.SpeakingChanged += (id, s) => { lock (speaking) speaking.Add((id, s)); };

        Assert.True((await a.ConnectAsync("127.0.0.1", fx.Port, "alice", "alice-secret", true)).Success);
        Assert.True((await b.ConnectAsync("127.0.0.1", fx.Port, "bobby", "bobby-secret", true)).Success);
        Assert.True(await Wait.Until(() => a.Users.Count == 2 && b.Users.Count == 2));

        // alice speaks -> bob hears it (opus + AES-GCM + UDP relay)
        Assert.True(await Wait.Until(() => earsB.HeardAudio, 6000), "bob should hear alice");
        Assert.True(await Wait.Until(() => { lock (speaking) return speaking.Any(s => s.Item2); }));
        var aliceId = b.Users.First(u => u.Username == "alice").VoiceId;
        Assert.Equal("alice", b.UsernameForVoiceId(aliceId));

        // alice mutes: bob stops hearing new audio
        await a.SetMutedAsync(true);
        Assert.True(await Wait.Until(() => b.Users.Any(u => u.Username == "alice" && u.IsMuted)));
        await Task.Delay(400);
        var heard = earsB.NonSilentSamples;
        await Task.Delay(800);
        Assert.Equal(heard, earsB.NonSilentSamples);

        // unmute, then bob deafens himself: server stops relaying to him and flags him
        await a.SetMutedAsync(false);
        Assert.True(await Wait.Until(() => earsB.NonSilentSamples > heard, 4000), "audio resumes after unmute");
        await b.SetDeafenedAsync(true);
        Assert.True(await Wait.Until(() => a.Users.Any(u => u.Username == "bobby" && u.IsDeafened && u.IsMuted)));
        await Task.Delay(400);
        heard = earsB.NonSilentSamples;
        await Task.Delay(800);
        Assert.Equal(heard, earsB.NonSilentSamples);
        await b.SetDeafenedAsync(false);
        Assert.False(b.IsMuted);
    }

    [Fact]
    public async Task Voice_is_isolated_per_channel()
    {
        await using var fx = new ServerFixture();
        var micA = new FakeAudioBackend(); var earsB = new FakeAudioBackend { Amplitude = 0 };
        using var admin = fx.NewClient(micA, new VoiceSettings { GateThresholdDb = -60 });
        using var b = fx.NewClient(earsB);
        Assert.True((await fx.Admin(admin)).Success);
        Assert.True((await b.ConnectAsync("127.0.0.1", fx.Port, "bobby", "bobby-secret", true)).Success);
        Assert.True(await Wait.Until(() => earsB.HeardAudio, 6000));

        await admin.CreateChannelAsync("Other", false, "");
        Assert.True(await Wait.Until(() => admin.Channels.Any(c => c.Name == "Other")));
        await admin.JoinChannelAsync("Other");
        Assert.True(await Wait.Until(() => admin.CurrentChannel == "Other"));
        await Task.Delay(500);
        var heard = earsB.NonSilentSamples;
        await Task.Delay(800);
        Assert.Equal(heard, earsB.NonSilentSamples);
    }

    [Fact]
    public async Task Client_reconnects_and_rejoins_its_channel_after_the_server_drops_it()
    {
        await using var fx = new ServerFixture();
        using var admin = fx.NewClient(); using var bob = fx.NewClient();
        Assert.True((await fx.Admin(admin)).Success);
        await admin.CreateChannelAsync("Room", false, "");
        Assert.True((await bob.ConnectAsync("127.0.0.1", fx.Port, "bobby", "bobby-secret", true)).Success);
        Assert.True(await Wait.Until(() => bob.Channels.Any(c => c.Name == "Room")));
        await bob.JoinChannelAsync("Room");
        Assert.True(await Wait.Until(() => bob.CurrentChannel == "Room"));

        var states = new List<ConnectionState>(); bob.StateChanged += s => { lock (states) states.Add(s); };
        // a second login of the same account kicks the first session; the first then reconnects and kicks the second...
        // so simulate a network drop by killing the TCP link from the server side instead:
        fx.Server.DropAllConnectionsForTest("bobby");
        Assert.True(await Wait.Until(() => { lock (states) return states.Contains(ConnectionState.Reconnecting); }, 4000));
        Assert.True(await Wait.Until(() => bob.State == ConnectionState.Connected && bob.CurrentChannel == "Room", 15000), "should be back in Room");
    }
}
