using EncryptItVC.Core.Voice;

namespace EncryptItVC.Audio;

public static class DesktopAudio
{
    /// <summary>Picks the native audio backend for the OS the app is running on.</summary>
    public static IAudioBackend Create()
    {
        if (OperatingSystem.IsWindows()) return new WindowsBackend();
        if (OperatingSystem.IsLinux() && AlsaBackend.IsAvailable()) return new AlsaBackend();
        return new NullBackend(OperatingSystem.IsLinux()
            ? "ALSA (libasound.so.2) was not found. Install it (e.g. 'sudo apt install libasound2') to use voice."
            : "Audio is not supported on this operating system.");
    }

    private sealed class NullBackend(string reason) : IAudioBackend
    {
        public string Name => "none";
        public bool SupportsDeviceSelection => false;
        public IReadOnlyList<AudioDevice> GetInputDevices() => [];
        public IReadOnlyList<AudioDevice> GetOutputDevices() => [];
        public IAudioCapture CreateCapture(string? deviceId, Action<short[]> onFrame) => throw new NotSupportedException(reason);
        public IAudioPlayback CreatePlayback(string? deviceId, IPlaybackSource source) => throw new NotSupportedException(reason);
    }
}
