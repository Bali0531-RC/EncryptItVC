using Avalonia;
using EncryptItVC.App;
using EncryptItVC.App.Services;
using EncryptItVC.Audio;
using EncryptItVC.Core.Voice;

namespace EncryptItVC.Desktop;

sealed class DesktopPlatform : IPlatformServices
{
    public IAudioBackend Audio { get; } = DesktopAudio.Create();
    public IVoiceSessionHooks? VoiceHooks => null;
    public bool IsMobile => false;
    public string DataDirectory { get; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "EncryptItVC");
    public Task<bool> RequestMicrophoneAsync() => Task.FromResult(true); // desktop OSes prompt on first use / fail on open
}

sealed class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        PlatformServices.Current = new DesktopPlatform();
        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App.App>()
        .UsePlatformDetect()
        .WithInterFont()
        .LogToTrace();
}
