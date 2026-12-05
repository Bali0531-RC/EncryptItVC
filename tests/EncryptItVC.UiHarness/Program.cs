using System.Net;
using System.Net.Sockets;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using EncryptItVC.App;
using EncryptItVC.App.Services;
using EncryptItVC.App.ViewModels;
using EncryptItVC.App.Views;
using EncryptItVC.Core.Voice;
using EncryptItVC.Server;

// Headless UI harness: drives the real view models against a real in-process server and renders screenshots.
var outDir = args.Length > 0 ? args[0] : "screens";
Directory.CreateDirectory(outDir);

PlatformServices.Current = new HarnessPlatform(Path.Combine(Path.GetTempPath(), "encryptitvc-ui-boot-" + Guid.NewGuid().ToString("N")));
AppBuilder.Configure<EncryptItVC.App.App>()
    .UseSkia().WithInterFont()
    .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
    .SetupWithoutStarting();

var loopCts = new CancellationTokenSource();
var exitCode = 1;
Dispatcher.UIThread.Post(async () =>
{
    try { exitCode = await Scenario(); }
    catch (Exception ex) { Console.WriteLine("HARNESS CRASH: " + ex); }
    finally { loopCts.Cancel(); }
});
Dispatcher.UIThread.MainLoop(loopCts.Token);
return exitCode;

async Task<int> Scenario()
{
var data = Path.Combine(Path.GetTempPath(), "encryptitvc-ui-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(data);
int Free() { var l = new TcpListener(IPAddress.Loopback, 0); l.Start(); var p = ((IPEndPoint)l.LocalEndpoint).Port; l.Stop(); return p; }
var port = Free();
var cfg = new ServerConfig { BaseDirectory = data };
cfg.Server.Host = "127.0.0.1"; cfg.Server.Port = port; cfg.Server.Voice_Port = Free(); cfg.Admin.Password = "admin-password-1"; cfg.Logging.File = "";
Log.Configure("WARN", null);
using var cts = new CancellationTokenSource();
using var server = new VoiceServer(cfg);
_ = Task.Run(() => server.RunAsync(cts.Token));
await Task.Delay(500);

PlatformServices.Current = new HarnessPlatform(Path.Combine(data, "client"));

async Task Pump(int ms = 300)
{
    var end = Environment.TickCount64 + ms;
    while (Environment.TickCount64 < end) {  await Task.Delay(15); }
    
}

async Task<bool> UntilAsync(Func<bool> c, int ms = 6000)
{
    var end = Environment.TickCount64 + ms;
    while (Environment.TickCount64 < end) {  if (c()) return true; await Task.Delay(20); }
    return c();
}

void Shot(Window w, string name)
{
    
    var frame = w.CaptureRenderedFrame();
    frame?.Save(Path.Combine(outDir, name + ".png"), (int?)null);
    Console.WriteLine($"  saved {name}.png");
}

int failures = 0;
void Check(bool ok, string what) { Console.WriteLine($"  [{(ok ? " ok " : "FAIL")}] {what}"); if (!ok) failures++; }

// ---------- a second user, so the channel is not empty ----------
var other = new EncryptItVC.Core.Client.EncryptItClient(new EncryptItVC.Core.Client.MemoryTrustStore(), new VoiceSettings()) { CertificatePrompt = (_, _, _, _) => Task.FromResult(true) };
var r0 = await other.ConnectAsync("127.0.0.1", port, "admin", "admin-password-1", false);
Check(r0.Success, "helper client connected");
await other.CreateChannelAsync("Gaming", false, "");
await other.CreateChannelAsync("Staff only", true, "secret1");

// ---------- desktop-size window ----------
var shell = new ShellViewModel(PlatformServices.Current);
var win = new Window { Width = 1000, Height = 680, Content = new ShellView { DataContext = shell } };
win.DataContext = shell;
win.Show();
await Pump();
Console.WriteLine("Login screen");
Shot(win, "01-login");

var login = (LoginViewModel)shell.Page;
login.Host = "127.0.0.1"; login.Port = port.ToString(); login.Username = "alice"; login.Password = "alice-secret"; login.IsRegister = true; login.ConfirmPassword = "nope";
await login.ConnectCommand.ExecuteAsync(null);
Check(login.Error?.Contains("do not match") == true, "mismatching passwords are rejected client-side");
login.ConfirmPassword = "alice-secret";
Shot(win, "02-register-error");

var connecting = login.ConnectCommand.ExecuteAsync(null);
await UntilAsync(() => shell.Dialog is TrustCertificateViewModel);
Check(shell.Dialog is TrustCertificateViewModel, "first connection asks to trust the self-signed certificate");
Shot(win, "03-trust-certificate");
((TrustCertificateViewModel)shell.Dialog!).AcceptCommand.Execute(null);
await connecting;
await UntilAsync(() => shell.Page is MainViewModel);
Check(shell.Page is MainViewModel, "registration + login lands on the main screen");
var main = (MainViewModel)shell.Page;
await UntilAsync(() => main.Channels.Count == 3 && main.Users.Count == 1);
Check(main.Channels.Count == 3, $"channel list shows 3 channels (has {main.Channels.Count})");

await main.SendCommand.ExecuteAsync(null);
main.ChatInput = "hello from the UI harness";
await main.SendCommand.ExecuteAsync(null);
await UntilAsync(() => main.Messages.Any(m => m.Text == "hello from the UI harness"));
Check(main.Messages.Any(m => m.Text == "hello from the UI harness" && m.IsOwn), "own chat message is echoed back by the server");

// join the Gaming channel together with admin, to see two users + speaking dot
await main.JoinChannelCommand.ExecuteAsync(main.Channels.First(c => c.Name == "Gaming"));
await other.JoinChannelAsync("Gaming");
await UntilAsync(() => main.ChannelTitle == "# Gaming" && main.Users.Count == 2);
Check(main.Users.Count == 2 && main.ChannelTitle == "# Gaming", "joined Gaming and sees the other user");
await other.SetMutedAsync(true);
await UntilAsync(() => main.Users.Any(u => u.Name == "admin" && u.Info.IsMuted));
main.Users.First(u => u.Name == "admin").IsSpeaking = true; // visual check of the speaking dot
main.ChatInput = "/me waves";
await main.SendCommand.ExecuteAsync(null);
await other.SendChatAsync("/w alice psst, this is a whisper");
await Pump(500);
Shot(win, "04-main-desktop");

// password-protected channel prompts for a password
var joinSecret = main.JoinChannelCommand.ExecuteAsync(main.Channels.First(c => c.Name == "Staff only"));
await UntilAsync(() => shell.Dialog is PasswordPromptViewModel);
Check(shell.Dialog is PasswordPromptViewModel, "protected channel asks for its password");
Shot(win, "05-password-prompt");
((PasswordPromptViewModel)shell.Dialog!).Cancel();
await joinSecret;

// user dialog (volume + admin actions not shown for non-admin)
var userDlg = main.OpenUserCommand.ExecuteAsync(main.Users.First(u => u.Name == "admin"));
await UntilAsync(() => shell.Dialog is UserDialogViewModel);
Shot(win, "06-user-dialog");
((UserDialogViewModel)shell.Dialog!).CloseCommand.Execute(null);
await userDlg;

// settings
var settings = main.OpenSettingsCommand.ExecuteAsync(null);
await UntilAsync(() => shell.Dialog is SettingsViewModel);
await Pump(400);
Shot(win, "07-settings");
((SettingsViewModel)shell.Dialog!).DoneCommand.Execute(null);
await settings;

// ---------- phone-size window ----------
var phoneShell = shell;
win.Width = 390; win.Height = 800;
await Pump(500);
Check(main.IsNarrow, "layout switches to the narrow (tabbed) mode at phone width");
Shot(win, "08-main-phone-chat");
main.SelectTabCommand.Execute("1"); await Pump(300); Shot(win, "09-main-phone-channels");
main.SelectTabCommand.Execute("2"); await Pump(300); Shot(win, "10-main-phone-people");
main.SelectTabCommand.Execute("0");

// push-to-talk is switched on through the real settings dialog and must show the Talk button
Check(!main.ShowPttButton, "no Talk button while voice activation is selected");
var pttSettings = main.OpenSettingsCommand.ExecuteAsync(null);
await UntilAsync(() => shell.Dialog is SettingsViewModel);
((SettingsViewModel)shell.Dialog!).PushToTalk = true;
((SettingsViewModel)shell.Dialog!).DoneCommand.Execute(null);
await pttSettings;
Check(main.ShowPttButton && main.PushToTalk, "enabling push-to-talk in settings shows the Talk button");
await main.ToggleDeafenCommand.ExecuteAsync(null);
await Pump(300);
Check(main.IsDeafened && main.IsMuted, "deafen also mutes");
await main.ToggleDeafenCommand.ExecuteAsync(null);
await Pump(200);
Check(!main.IsDeafened, "undeafen restores");
Shot(win, "11-main-phone-ptt");

// disconnect returns to login
await main.DisconnectCommand.ExecuteAsync(null);
await UntilAsync(() => shell.Page is LoginViewModel);
Check(shell.Page is LoginViewModel, "Leave returns to the login screen");

// wrong password shows a readable error
var l2 = (LoginViewModel)shell.Page;
l2.Password = "wrong-wrong"; l2.IsRegister = false;
await l2.ConnectCommand.ExecuteAsync(null);
Check(l2.Error == "Invalid username or password", $"bad password message: '{l2.Error}'");

// unreachable server shows a readable error
l2.Port = Free().ToString();
await l2.ConnectCommand.ExecuteAsync(null);
Check(l2.Error?.Contains("refused") == true, $"refused connection message: '{l2.Error}'");
Shot(win, "12-login-error");

cts.Cancel();
Console.WriteLine(failures == 0 ? "UI HARNESS: all checks passed" : $"UI HARNESS: {failures} check(s) FAILED");
try { Directory.Delete(data, true); } catch { }
return failures == 0 ? 0 : 1;
}


sealed class HarnessPlatform(string dir) : IPlatformServices
{
    public IAudioBackend Audio { get; } = new SilentBackend();
    public IVoiceSessionHooks? VoiceHooks => null;
    public bool IsMobile => false;
    public string DataDirectory { get; } = dir;
    public Task<bool> RequestMicrophoneAsync() => Task.FromResult(true);
}

sealed class SilentBackend : IAudioBackend
{
    public string Name => "silent";
    public bool SupportsDeviceSelection => true;
    public IReadOnlyList<AudioDevice> GetInputDevices() => [new("mic0", "Built-in Microphone", true), new("mic1", "USB Headset Microphone", false)];
    public IReadOnlyList<AudioDevice> GetOutputDevices() => [new("out0", "Built-in Speakers", true), new("out1", "USB Headset", false)];
    public IAudioCapture CreateCapture(string? deviceId, Action<short[]> onFrame) => new Cap(onFrame);
    public IAudioPlayback CreatePlayback(string? deviceId, IPlaybackSource source) => new Play();
    sealed class Cap(Action<short[]> on) : IAudioCapture
    {
        CancellationTokenSource? c;
        public void Start() { c = new(); var t = c.Token; Task.Run(async () => { var n = 0; var p = new PeriodicTimer(TimeSpan.FromMilliseconds(20)); while (await p.WaitForNextTickAsync(t)) { var f = new short[960]; for (var i = 0; i < 960; i++) f[i] = (short)(3000 * Math.Sin(2 * Math.PI * 3 * (n++) / 4800.0) * Math.Sin(n / 20000.0)); on(f); } }, t).ContinueWith(_ => { }); }
        public void Stop() => c?.Cancel(); public void Dispose() => Stop();
    }
    sealed class Play : IAudioPlayback { public void Start() { } public void Stop() { } public void Dispose() { } }
}
