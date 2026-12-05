using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using EncryptItVC.App.Services;
using EncryptItVC.Core.Client;
using EncryptItVC.Core.Protocol;

namespace EncryptItVC.App.ViewModels;

public sealed partial class UserDialogViewModel : DialogViewModel
{
    private readonly EncryptItClient _client;
    private readonly UserItem _user;
    private readonly SettingsStore _store;
    private readonly Action<string> _setChatInput;

    public UserDialogViewModel(EncryptItClient client, UserItem user, SettingsStore store, Action<string> setChatInput)
    {
        _client = client; _user = user; _store = store; _setChatInput = setChatInput;
        _volumePercent = client.VoiceSettings.UserVolumes.TryGetValue(user.Name, out var v) ? (int)Math.Round(v * 100) : 100;
    }

    public override string Title => _user.Name;
    public string Status => string.IsNullOrEmpty(_user.Badges) ? "Online" : _user.Badges;
    public bool IsOther => !_user.IsSelf;
    public bool CanGrant => _client.IsAdmin && !_user.IsSelf;
    public bool CanGrantCreate => CanGrant && !_user.Info.CanCreateChannels;
    public bool CanGrantAdmin => CanGrant && !_user.Info.IsAdmin;

    [ObservableProperty] private int _volumePercent;

    partial void OnVolumePercentChanged(int value)
    {
        _client.VoiceSettings.UserVolumes[_user.Name] = value / 100f;
        _store.Save();
    }

    [RelayCommand] private void ResetVolume() => VolumePercent = 100;
    [RelayCommand] private void Whisper() { _setChatInput($"/w {_user.Name} "); Finish(true); }
    [RelayCommand] private async Task GrantCreate() { await _client.GrantPermissionAsync(_user.Name, Permissions.CreateChannels); Finish(true); }
    [RelayCommand] private async Task GrantAdmin() { await _client.GrantPermissionAsync(_user.Name, Permissions.Admin); Finish(true); }
    [RelayCommand] private void Close() => Finish(true);
}
