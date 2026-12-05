namespace EncryptItVC.Core.Voice;

public static class AudioFormat
{
    public const int SampleRate = 48000;
    public const int Channels = 1;
    public const int FrameMs = 20;
    public const int FrameSamples = SampleRate / 1000 * FrameMs; // 960
}

public sealed record AudioDevice(string Id, string Name, bool IsDefault);

/// <summary>Pull-style playback source. Implementations must always fill the whole buffer (silence if idle).</summary>
public interface IPlaybackSource
{
    void Read(Span<short> destination);
}

public interface IAudioCapture : IDisposable
{
    void Start();
    void Stop();
}

public interface IAudioPlayback : IDisposable
{
    void Start();
    void Stop();
}

/// <summary>Platform audio layer. Capture delivers exactly <see cref="AudioFormat.FrameSamples"/> mono 16-bit 48 kHz samples per callback.</summary>
public interface IAudioBackend
{
    string Name { get; }
    bool SupportsDeviceSelection { get; }
    IReadOnlyList<AudioDevice> GetInputDevices();
    IReadOnlyList<AudioDevice> GetOutputDevices();
    IAudioCapture CreateCapture(string? deviceId, Action<short[]> onFrame);
    IAudioPlayback CreatePlayback(string? deviceId, IPlaybackSource source);
}

/// <summary>Called by the engine so the platform can adapt (e.g. Android foreground service, speakerphone routing).</summary>
public interface IVoiceSessionHooks
{
    void OnVoiceSessionStarted(VoiceSettings settings);
    void OnVoiceSessionStopped();
    /// <summary>Settings such as speakerphone routing changed.</summary>
    void OnSettingsChanged(VoiceSettings settings);
}

public sealed class VoiceSettings
{
    public string? InputDeviceId { get; set; }
    public string? OutputDeviceId { get; set; }
    /// <summary>Linear gain applied to the microphone, 0..4.</summary>
    public float InputGain { get; set; } = 1.0f;
    /// <summary>Master playback volume, 0..2.</summary>
    public float MasterVolume { get; set; } = 1.0f;
    /// <summary>Voice-activation threshold in dBFS (RMS). Frames quieter than this are not transmitted.</summary>
    public float GateThresholdDb { get; set; } = -48f;
    public bool PushToTalk { get; set; }
    /// <summary>Mobile only: play through the loudspeaker instead of the earpiece.</summary>
    public bool Speakerphone { get; set; } = true;
    public int BitrateBps { get; set; } = 32000;
    public Dictionary<string, float> UserVolumes { get; set; } = new();
}
