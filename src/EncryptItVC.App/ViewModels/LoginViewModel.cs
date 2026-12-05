using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace EncryptItVC.App.ViewModels;

public sealed partial class LoginViewModel : ObservableObject
{
    private readonly ShellViewModel _shell;

    public LoginViewModel(ShellViewModel shell)
    {
        _shell = shell;
        var s = shell.Store.Settings;
        _host = s.LastHost; _port = s.LastPort.ToString(); _username = s.LastUsername;
    }

    [ObservableProperty] private string _host;
    [ObservableProperty] private string _port;
    [ObservableProperty] private string _username;
    [ObservableProperty] private string _password = "";
    [ObservableProperty] private string? _error;
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ActionText), nameof(ToggleText), nameof(ConfirmVisible))] private bool _isRegister;
    [ObservableProperty] private string _confirmPassword = "";

    public string ActionText => IsRegister ? "Create account" : "Log in";
    public string ToggleText => IsRegister ? "I already have an account" : "Create a new account";
    public bool ConfirmVisible => IsRegister;
    public bool IsMobile => _shell.IsMobile;

    [RelayCommand] private void ToggleMode() { IsRegister = !IsRegister; Error = null; }
    [RelayCommand] private Task OpenSettings() => _shell.OpenSettingsAsync();

    [RelayCommand]
    private async Task Connect()
    {
        if (IsBusy) return;
        Error = null;

        var host = Host.Trim(); var portText = Port.Trim();
        // allow "host:port" in the host box (but leave bare IPv6 alone)
        var idx = host.LastIndexOf(':');
        if (idx > 0 && host.IndexOf(':') == idx && int.TryParse(host[(idx + 1)..], out var p)) { portText = p.ToString(); host = host[..idx]; }

        if (host.Length == 0) { Error = "Enter the server address"; return; }
        if (!int.TryParse(portText, out var port) || port is < 1 or > 65535) { Error = "Port must be between 1 and 65535"; return; }
        if (Username.Trim().Length == 0) { Error = "Enter your username"; return; }
        if (Password.Length == 0) { Error = "Enter your password"; return; }
        if (IsRegister && Password != ConfirmPassword) { Error = "The passwords do not match"; return; }

        IsBusy = true;
        try
        {
            var mic = await _shell.Platform.RequestMicrophoneAsync();
            var result = await _shell.Client.ConnectAsync(host, port, Username.Trim(), Password, IsRegister);
            if (!result.Success) { Error = result.Error; return; }

            var s = _shell.Store.Settings;
            s.LastHost = host; s.LastPort = port; s.LastUsername = Username.Trim();
            _shell.Store.Save();
            Password = ""; ConfirmPassword = "";
            _shell.ShowMain();
            if (!mic) _shell.Client.RaiseVoiceNotice("Microphone permission was denied - you can listen but not talk. Enable it in the system settings.");
        }
        finally { IsBusy = false; }
    }
}
