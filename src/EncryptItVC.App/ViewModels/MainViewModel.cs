using System.Collections.ObjectModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using EncryptItVC.Core.Client;

namespace EncryptItVC.App.ViewModels;

public sealed partial class MainViewModel : ObservableObject, IDisposable
{
    private const int MaxMessages = 500;
    private readonly ShellViewModel _shell;
    private readonly HashSet<uint> _speaking = new();
    private CancellationTokenSource? _bannerCts;
    private bool _transmitting;

    public MainViewModel(ShellViewModel shell)
    {
        _shell = shell;
        var c = shell.Client;
        c.StateChanged += OnState; c.ChannelsChanged += OnChannels; c.UsersChanged += OnUsers; c.SelfChanged += OnSelf;
        c.ChatReceived += OnChat; c.ServerError += OnServerError; c.SpeakingChanged += OnSpeaking;
        c.VoiceError += OnVoiceError; c.TransmittingChanged += OnTransmitting; c.SessionEnded += OnSessionEnded;
        PushToTalk = c.VoiceSettings.PushToTalk;
        OnSelf(); OnChannels(); OnUsers(); OnState(c.State);
        AddMessage(new ChatEntry("", $"Welcome, {c.Username}! Type /help for chat commands.", DateTimeOffset.Now, c.CurrentChannel, IsSystem: true));
    }

    private EncryptItClient C => _shell.Client;

    public ObservableCollection<ChannelItem> Channels { get; } = new();
    public ObservableCollection<UserItem> Users { get; } = new();
    public ObservableCollection<MessageItem> Messages { get; } = new();

    [ObservableProperty] private string _chatInput = "";
    [ObservableProperty] private string _channelTitle = "";
    [ObservableProperty] private string _userLabel = "";
    [ObservableProperty] private string _serverLabel = "";
    [ObservableProperty] private bool _isMuted;
    [ObservableProperty] private bool _isDeafened;
    [ObservableProperty] private bool _canCreateChannels;
    [ObservableProperty] private bool _isReconnecting;
    [ObservableProperty] private bool _pushToTalk;
    [ObservableProperty] private bool _isTransmitting;
    [ObservableProperty] private string? _banner;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowChat), nameof(ShowSidebar), nameof(ShowChannels), nameof(ShowUsers), nameof(IsChatTab), nameof(IsChannelsTab), nameof(IsUsersTab))] private bool _isNarrow;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowChat), nameof(ShowSidebar), nameof(ShowChannels), nameof(ShowUsers), nameof(IsChatTab), nameof(IsChannelsTab), nameof(IsUsersTab))] private int _selectedTab; // 0 chat, 1 channels, 2 people

    public bool IsMobile => _shell.IsMobile;
    public bool ShowChat => !IsNarrow || SelectedTab == 0;
    public bool ShowSidebar => !IsNarrow || SelectedTab != 0;
    public bool ShowChannels => !IsNarrow || SelectedTab == 1;
    public bool ShowUsers => !IsNarrow || SelectedTab == 2;
    public bool IsChatTab => SelectedTab == 0;
    public bool IsChannelsTab => SelectedTab == 1;
    public bool IsUsersTab => SelectedTab == 2;
    public bool ShowPttButton => PushToTalk && !IsDeafened;
    public string MuteText => IsMuted ? "Unmute" : "Mute";
    public string DeafenText => IsDeafened ? "Undeafen" : "Deafen";

    private static void UI(Action a) => Dispatcher.UIThread.Post(a);

    // ---------- client events ----------

    private void OnState(ConnectionState s) => UI(() => IsReconnecting = s == ConnectionState.Reconnecting);

    private void OnSelf() => UI(() =>
    {
        IsMuted = C.IsMuted; IsDeafened = C.IsDeafened; CanCreateChannels = C.CanCreateChannels;
        ChannelTitle = C.CurrentChannel.Length > 0 ? "# " + C.CurrentChannel : "";
        UserLabel = C.Username + (C.IsAdmin ? "  👑" : C.CanCreateChannels ? "  🏗" : "");
        ServerLabel = $"{C.Host}:{C.Port}";
        OnPropertyChanged(nameof(ShowPttButton));
        OnPropertyChanged(nameof(MuteText)); OnPropertyChanged(nameof(DeafenText));
        OnChannels();
    });

    private void OnChannels() => UI(() =>
    {
        var items = C.Channels.Select(ch => new ChannelItem(ch,
            string.Equals(ch.Name, C.CurrentChannel, StringComparison.OrdinalIgnoreCase),
            canDelete: !ch.Name.Equals("Lobby", StringComparison.OrdinalIgnoreCase) && (C.IsAdmin || ch.Owner == C.Username))).ToList();
        Channels.Clear();
        foreach (var i in items) Channels.Add(i);
    });

    private void OnUsers() => UI(() =>
    {
        var items = C.Users.Select(u => new UserItem(u, u.Username == C.Username) { IsSpeaking = _speaking.Contains(u.VoiceId) || (u.Username == C.Username && _transmitting) }).ToList();
        Users.Clear();
        foreach (var i in items) Users.Add(i);
    });

    private void OnChat(ChatEntry e) => UI(() => AddMessage(e));

    private void AddMessage(ChatEntry e)
    {
        Messages.Add(new MessageItem(e));
        while (Messages.Count > MaxMessages) Messages.RemoveAt(0);
    }

    private void OnServerError(string text) => UI(() =>
    {
        AddMessage(new ChatEntry("!", text, DateTimeOffset.Now, C.CurrentChannel, IsSystem: true));
        ShowBanner(text);
    });

    private void OnVoiceError(Exception ex) => UI(() => ShowBanner(ex.Message));

    private void OnSessionEnded(string reason) => _shell.ShowLogin(reason);

    private void OnSpeaking(uint id, bool speaking) => UI(() =>
    {
        if (speaking) _speaking.Add(id); else _speaking.Remove(id);
        foreach (var u in Users) if (u.VoiceId == id) u.IsSpeaking = speaking;
    });

    private void OnTransmitting(bool t) => UI(() =>
    {
        _transmitting = t; IsTransmitting = t;
        foreach (var u in Users) if (u.IsSelf) u.IsSpeaking = t;
    });

    private async void ShowBanner(string text)
    {
        _bannerCts?.Cancel();
        var cts = _bannerCts = new CancellationTokenSource();
        Banner = text;
        try { await Task.Delay(7000, cts.Token); Banner = null; } catch (OperationCanceledException) { }
    }

    // ---------- commands ----------

    [RelayCommand]
    private async Task Send()
    {
        var text = ChatInput.Trim();
        ChatInput = "";
        if (text.Length == 0) return;
        if (text.Equals("/clear", StringComparison.OrdinalIgnoreCase)) { Messages.Clear(); return; }
        if (text.Equals("/help", StringComparison.OrdinalIgnoreCase))
        {
            foreach (var line in new[] { "/me <action>   - action message", "/w <user> <msg>   - private message (alias /whisper)", "/clear   - clear your chat window", "/help   - this help" })
                AddMessage(new ChatEntry("", line, DateTimeOffset.Now, C.CurrentChannel, IsSystem: true));
            return;
        }
        await C.SendChatAsync(text);
    }

    [RelayCommand] private Task ToggleMute() => C.SetMutedAsync(!C.IsMuted);
    [RelayCommand] private Task ToggleDeafen() => C.SetDeafenedAsync(!C.IsDeafened);
    [RelayCommand] private void SelectTab(string tab) => SelectedTab = int.Parse(tab);
    [RelayCommand] private void DismissBanner() { _bannerCts?.Cancel(); Banner = null; }
    [RelayCommand]
    private async Task OpenSettings()
    {
        await _shell.OpenSettingsAsync();
        PushToTalk = C.VoiceSettings.PushToTalk; // the dialog edits the shared settings object
        OnPropertyChanged(nameof(ShowPttButton));
    }

    partial void OnPushToTalkChanged(bool value)
    {
        C.VoiceSettings.PushToTalk = value;
        _shell.Store.Save();
        OnPropertyChanged(nameof(ShowPttButton));
    }

    public void SetPushToTalkHeld(bool held)
    {
        if (C.Voice != null) C.Voice.PushToTalkHeld = held;
    }

    [RelayCommand]
    private async Task CreateChannel()
    {
        var dlg = new CreateChannelViewModel();
        if (await _shell.ShowDialogAsync(dlg))
            await C.CreateChannelAsync(dlg.Name.Trim(), dlg.IsPrivate, dlg.IsPrivate ? dlg.Password : "");
    }

    [RelayCommand]
    private async Task JoinChannel(ChannelItem? item)
    {
        if (item == null) return;
        if (!item.IsCurrent)
        {
            var password = "";
            if (item.Info.HasPassword && !C.IsAdmin && !string.Equals(item.Info.Owner, C.Username, StringComparison.Ordinal))
            {
                var dlg = new PasswordPromptViewModel($"Join {item.Name}", "This channel is protected. Enter its password:");
                if (!await _shell.ShowDialogAsync(dlg)) return;
                password = dlg.Password;
            }
            await C.JoinChannelAsync(item.Name, password);
        }
        if (IsNarrow) SelectedTab = 0;
    }

    [RelayCommand]
    private async Task DeleteChannel(ChannelItem? item)
    {
        if (item == null) return;
        var dlg = new MessageDialogViewModel("Delete channel", $"Delete '{item.Name}'? Everyone inside is moved to the lobby.", "Delete", "Cancel");
        if (await _shell.ShowDialogAsync(dlg)) await C.DeleteChannelAsync(item.Name);
    }

    [RelayCommand]
    private async Task OpenUser(UserItem? user)
    {
        if (user == null) return;
        var dlg = new UserDialogViewModel(C, user, _shell.Store, text => ChatInput = text);
        await _shell.ShowDialogAsync(dlg);
    }

    [RelayCommand]
    private async Task Disconnect()
    {
        await C.DisconnectAsync();
        _shell.ShowLogin();
    }

    public void Dispose()
    {
        var c = _shell.Client;
        c.StateChanged -= OnState; c.ChannelsChanged -= OnChannels; c.UsersChanged -= OnUsers; c.SelfChanged -= OnSelf;
        c.ChatReceived -= OnChat; c.ServerError -= OnServerError; c.SpeakingChanged -= OnSpeaking;
        c.VoiceError -= OnVoiceError; c.TransmittingChanged -= OnTransmitting; c.SessionEnded -= OnSessionEnded;
        _bannerCts?.Cancel();
    }
}
