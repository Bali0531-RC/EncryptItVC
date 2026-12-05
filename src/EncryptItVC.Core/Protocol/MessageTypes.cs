namespace EncryptItVC.Core.Protocol;

/// <summary>All control-channel message types (protocol v2).</summary>
public static class MessageTypes
{
    // client -> server
    public const string Login = "LOGIN";
    public const string Register = "REGISTER";
    public const string CreateChannel = "CREATE_CHANNEL";
    public const string DeleteChannel = "DELETE_CHANNEL";
    public const string JoinChannel = "JOIN_CHANNEL";
    public const string LeaveChannel = "LEAVE_CHANNEL";
    public const string ChatMessage = "CHAT_MESSAGE";
    public const string GetChannels = "GET_CHANNELS";
    public const string GetUsers = "GET_USERS";
    public const string GrantPermission = "GRANT_PERMISSION";
    public const string UpdateVoiceStatus = "UPDATE_VOICE_STATUS";
    public const string Ping = "PING";

    // server -> client
    public const string LoginSuccess = "LOGIN_SUCCESS";
    public const string LoginFailed = "LOGIN_FAILED";
    public const string RegisterSuccess = "REGISTER_SUCCESS";
    public const string RegisterFailed = "REGISTER_FAILED";
    public const string ChannelCreated = "CHANNEL_CREATED";
    public const string ChannelDeleted = "CHANNEL_DELETED";
    public const string ChannelJoined = "CHANNEL_JOINED";
    public const string ChannelLeft = "CHANNEL_LEFT";
    public const string ChannelsList = "CHANNELS_LIST";
    public const string UsersList = "USERS_LIST";
    public const string PermissionGranted = "PERMISSION_GRANTED";
    public const string UserJoined = "USER_JOINED";
    public const string UserLeft = "USER_LEFT";
    public const string Pong = "PONG";
    public const string Error = "ERROR";
}

public static class Permissions
{
    public const string CreateChannels = "CREATE_CHANNELS";
    public const string Admin = "ADMIN";
}

public static class ProtocolLimits
{
    public const int Version = 2;
    public const int MaxFrameBytes = 64 * 1024;
    public const int MaxChatLength = 500;
    public const int MaxUsernameLength = 24;
    public const int MinUsernameLength = 3;
    public const int MinPasswordLength = 6;
    public const int MaxChannelNameLength = 32;
}
