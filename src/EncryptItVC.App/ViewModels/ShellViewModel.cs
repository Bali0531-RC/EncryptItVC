using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using EncryptItVC.App.Services;
using EncryptItVC.Core.Client;

namespace EncryptItVC.App.ViewModels;

/// <summary>Root view model: owns the client, the current page and the modal dialog overlay.</summary>
public sealed partial class ShellViewModel : ObservableObject
{
    private readonly SemaphoreSlim _dialogGate = new(1, 1);

    public ShellViewModel(IPlatformServices platform)
    {
        Platform = platform;
        Store = new SettingsStore(platform.DataDirectory);
        Client = new EncryptItClient(
            new FileTrustStore(Path.Combine(platform.DataDirectory, "known_servers.json")),
            Store.Settings.Voice, platform.Audio, platform.VoiceHooks)
        {
            CertificatePrompt = (host, port, fp, changed) => ShowDialogAsync(new TrustCertificateViewModel(host, port, fp, changed)),
        };
        _page = new LoginViewModel(this);
    }

    public IPlatformServices Platform { get; }
    public SettingsStore Store { get; }
    public EncryptItClient Client { get; }
    public bool IsMobile => Platform.IsMobile;

    [ObservableProperty] private object _page;
    [ObservableProperty] private DialogViewModel? _dialog;

    public void ShowMain() => Dispatcher.UIThread.Post(() => Page = new MainViewModel(this));

    public void ShowLogin(string? message = null) => Dispatcher.UIThread.Post(() =>
    {
        (Page as IDisposable)?.Dispose();
        Page = new LoginViewModel(this) { Error = message };
    });

    public async Task<bool> ShowDialogAsync(DialogViewModel dialog)
    {
        await _dialogGate.WaitAsync();
        try
        {
            await Dispatcher.UIThread.InvokeAsync(() => Dialog = dialog);
            var result = await dialog.Completion;
            await Dispatcher.UIThread.InvokeAsync(() => Dialog = null);
            return result;
        }
        finally { _dialogGate.Release(); }
    }

    public Task OpenSettingsAsync() => ShowDialogAsync(new SettingsViewModel(this));
}
