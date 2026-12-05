using System.Text.Json;
using System.Text.Json.Serialization;

namespace EncryptItVC.Core.Protocol;

/// <summary>Envelope for every control-channel message.</summary>
public sealed class Message
{
    [JsonPropertyName("type")] public string Type { get; set; } = "";
    [JsonPropertyName("from")] public string? From { get; set; }
    [JsonPropertyName("to")] public string? To { get; set; }
    [JsonPropertyName("channel")] public string? Channel { get; set; }
    [JsonPropertyName("content")] public string? Content { get; set; }
    [JsonPropertyName("timestamp")] public DateTimeOffset? Timestamp { get; set; }
    [JsonPropertyName("data")] public Dictionary<string, JsonElement> Data { get; set; } = new();

    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNameCaseInsensitive = true,
    };

    public static Message Create(string type, params (string Key, object? Value)[] data)
    {
        var m = new Message { Type = type };
        foreach (var (k, v) in data) m.Set(k, v);
        return m;
    }

    public Message Set(string key, object? value)
    {
        Data[key] = JsonSerializer.SerializeToElement(value, JsonOptions);
        return this;
    }

    public bool Has(string key) => Data.TryGetValue(key, out var e) && e.ValueKind != JsonValueKind.Null;

    public string? GetString(string key) =>
        Data.TryGetValue(key, out var e) && e.ValueKind == JsonValueKind.String ? e.GetString() : null;

    public bool GetBool(string key, bool fallback = false) =>
        Data.TryGetValue(key, out var e) && e.ValueKind is JsonValueKind.True or JsonValueKind.False ? e.GetBoolean() : fallback;

    public int GetInt(string key, int fallback = 0) =>
        Data.TryGetValue(key, out var e) && e.ValueKind == JsonValueKind.Number && e.TryGetInt32(out var i) ? i : fallback;

    public long GetLong(string key, long fallback = 0) =>
        Data.TryGetValue(key, out var e) && e.ValueKind == JsonValueKind.Number && e.TryGetInt64(out var i) ? i : fallback;

    public T? GetObject<T>(string key) =>
        Data.TryGetValue(key, out var e) && e.ValueKind != JsonValueKind.Null ? e.Deserialize<T>(JsonOptions) : default;

    public byte[] ToUtf8() => JsonSerializer.SerializeToUtf8Bytes(this, JsonOptions);

    public static Message? FromUtf8(ReadOnlySpan<byte> json) => JsonSerializer.Deserialize<Message>(json, JsonOptions);
}

// ---- DTOs carried inside Message.Data ----

public sealed record ChannelInfo(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("owner")] string Owner,
    [property: JsonPropertyName("memberCount")] int MemberCount,
    [property: JsonPropertyName("isPrivate")] bool IsPrivate,
    [property: JsonPropertyName("hasPassword")] bool HasPassword);

public sealed record UserInfo(
    [property: JsonPropertyName("username")] string Username,
    [property: JsonPropertyName("voiceId")] uint VoiceId,
    [property: JsonPropertyName("isMuted")] bool IsMuted,
    [property: JsonPropertyName("isDeafened")] bool IsDeafened,
    [property: JsonPropertyName("isAdmin")] bool IsAdmin,
    [property: JsonPropertyName("canCreateChannels")] bool CanCreateChannels);

public sealed record VoiceSessionInfo(
    [property: JsonPropertyName("port")] int Port,
    [property: JsonPropertyName("sessionId")] uint SessionId,
    [property: JsonPropertyName("key")] string Key);
