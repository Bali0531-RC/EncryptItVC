using CommunityToolkit.Mvvm.ComponentModel;
using EncryptItVC.Core.Client;
using EncryptItVC.Core.Protocol;

namespace EncryptItVC.App.ViewModels;

public sealed partial class UserItem : ObservableObject
{
    public UserItem(UserInfo info, bool isSelf) { Info = info; IsSelf = isSelf; }
    public UserInfo Info { get; }
    public bool IsSelf { get; }
    public string Name => Info.Username;
    public uint VoiceId => Info.VoiceId;
    public string Badges
    {
        get
        {
            var s = "";
            if (Info.IsAdmin) s += "👑 ";
            else if (Info.CanCreateChannels) s += "🏗 ";
            if (Info.IsDeafened) s += "🔇 deafened";
            else if (Info.IsMuted) s += "🎙 muted";
            return s.Trim();
        }
    }
    [ObservableProperty] private bool _isSpeaking;
}

public sealed class ChannelItem
{
    public ChannelItem(ChannelInfo info, bool isCurrent, bool canDelete) { Info = info; IsCurrent = isCurrent; CanDelete = canDelete; }
    public ChannelInfo Info { get; }
    public bool IsCurrent { get; }
    public bool CanDelete { get; }
    public string Name => Info.Name;
    public string Icon => Info.HasPassword ? "🔒" : "#";
    public string Subtitle => Info.MemberCount == 1 ? "1 user" : $"{Info.MemberCount} users";
}

public sealed class MessageItem
{
    public MessageItem(ChatEntry e) { Entry = e; }
    public ChatEntry Entry { get; }
    public string Time => Entry.Time.ToLocalTime().ToString("HH:mm");
    public string From => Entry.From;
    public string Text => Entry.Text;
    public bool IsSystem => Entry.IsSystem;
    public bool IsUser => !Entry.IsSystem;
    public bool IsWhisper => Entry.IsWhisper;
    public bool IsOwn => Entry.IsOwn;
    public string Prefix => Entry.IsSystem ? "" : Entry.IsAction ? $"* {Entry.From} " : Entry.IsWhisper ? $"{Entry.From} (whisper): " : $"{Entry.From}: ";
    public string Body => Entry.Text;
    public bool IsError => Entry.IsSystem && Entry.From == "!";
}
