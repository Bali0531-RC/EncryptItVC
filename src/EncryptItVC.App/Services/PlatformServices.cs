using EncryptItVC.Core.Voice;

namespace EncryptItVC.App.Services;

/// <summary>Implemented once per platform head (Desktop, Android) and registered before the UI starts.</summary>
public interface IPlatformServices
{
    IAudioBackend Audio { get; }
    IVoiceSessionHooks? VoiceHooks { get; }
    bool IsMobile { get; }
    string DataDirectory { get; }
    /// <summary>Asks for microphone access if the OS requires it. Returns true if capture will work.</summary>
    Task<bool> RequestMicrophoneAsync();
}

public static class PlatformServices
{
    public static IPlatformServices Current { get; set; } = null!;
}
