using System.Runtime.InteropServices;
using System.Text;
using EncryptItVC.Core.Voice;

namespace EncryptItVC.Audio;

/// <summary>
/// Linux audio through libasound (ALSA) with soft-resampling. Works unchanged on PipeWire and PulseAudio systems
/// because both expose themselves as ALSA PCMs ("default", "pipewire", "pulse"). No other native dependency.
/// </summary>
public sealed class AlsaBackend : IAudioBackend
{
    private const string Lib = "libasound.so.2";
    private const int Playback = 0, Capture = 1;
    private const int FormatS16Le = 2, AccessRwInterleaved = 3;

    [DllImport(Lib)] private static extern int snd_pcm_open(out IntPtr pcm, string name, int stream, int mode);
    [DllImport(Lib)] private static extern int snd_pcm_close(IntPtr pcm);
    [DllImport(Lib)] private static extern int snd_pcm_set_params(IntPtr pcm, int format, int access, uint channels, uint rate, int softResample, uint latencyUs);
    [DllImport(Lib)] private static extern nint snd_pcm_readi(IntPtr pcm, IntPtr buffer, nuint frames);
    [DllImport(Lib)] private static extern nint snd_pcm_writei(IntPtr pcm, IntPtr buffer, nuint frames);
    [DllImport(Lib)] private static extern int snd_pcm_recover(IntPtr pcm, int err, int silent);
    [DllImport(Lib)] private static extern int snd_pcm_drop(IntPtr pcm);
    [DllImport(Lib)] private static extern int snd_pcm_prepare(IntPtr pcm);
    [DllImport(Lib)] private static extern int snd_device_name_hint(int card, string iface, out IntPtr hints);
    [DllImport(Lib)] private static extern IntPtr snd_device_name_get_hint(IntPtr hint, string id);
    [DllImport(Lib)] private static extern int snd_device_name_free_hint(IntPtr hints);
    [DllImport(Lib)] private static extern IntPtr snd_strerror(int err);
    [DllImport("libc")] private static extern void free(IntPtr p);

    public string Name => "ALSA";
    public bool SupportsDeviceSelection => true;

    public static bool IsAvailable()
    {
        try { return NativeLibrary.TryLoad(Lib, out var h) && Free(h); } catch { return false; }
        static bool Free(IntPtr h) { NativeLibrary.Free(h); return true; }
    }

    public IReadOnlyList<AudioDevice> GetInputDevices() => List(wantInput: true);
    public IReadOnlyList<AudioDevice> GetOutputDevices() => List(wantInput: false);

    private static List<AudioDevice> List(bool wantInput)
    {
        var result = new List<AudioDevice>();
        if (snd_device_name_hint(-1, "pcm", out var hints) < 0 || hints == IntPtr.Zero) return result;
        try
        {
            for (var p = hints; Marshal.ReadIntPtr(p) is var hint && hint != IntPtr.Zero; p += IntPtr.Size)
            {
                var name = Hint(hint, "NAME"); var desc = Hint(hint, "DESC"); var ioid = Hint(hint, "IOID");
                if (name == null || name == "null") continue;
                if (ioid != null && ioid != (wantInput ? "Input" : "Output")) continue;
                // keep the list short and meaningful: the sound servers and each card's default PCM
                var useful = name is "default" or "pipewire" or "pulse" || name.StartsWith("sysdefault:");
                if (!useful) continue;
                var label = (desc ?? name).Replace('\n', ' ').Trim();
                result.Add(new AudioDevice(name, name is "default" ? "System default" : label, name == "default"));
            }
        }
        finally { snd_device_name_free_hint(hints); }
        return result;

        static string? Hint(IntPtr hint, string id)
        {
            var s = snd_device_name_get_hint(hint, id);
            if (s == IntPtr.Zero) return null;
            try { return Marshal.PtrToStringUTF8(s); } finally { free(s); }
        }
    }

    private static IntPtr Open(string? deviceId, int stream, uint latencyUs)
    {
        var name = string.IsNullOrEmpty(deviceId) ? "default" : deviceId;
        var rc = snd_pcm_open(out var pcm, name, stream, 0);
        if (rc < 0) throw new InvalidOperationException($"ALSA cannot open '{name}': {Err(rc)}");
        rc = snd_pcm_set_params(pcm, FormatS16Le, AccessRwInterleaved, 1, AudioFormat.SampleRate, 1, latencyUs);
        if (rc < 0) { snd_pcm_close(pcm); throw new InvalidOperationException($"ALSA cannot configure '{name}': {Err(rc)}"); }
        return pcm;
    }

    private static string Err(int rc) => Marshal.PtrToStringUTF8(snd_strerror(rc)) ?? rc.ToString();

    public IAudioCapture CreateCapture(string? deviceId, Action<short[]> onFrame) => new AlsaCapture(Open(deviceId, Capture, 60_000), onFrame);
    public IAudioPlayback CreatePlayback(string? deviceId, IPlaybackSource source) => new AlsaPlayback(Open(deviceId, Playback, 80_000), source);

    private sealed class AlsaCapture(IntPtr pcm, Action<short[]> onFrame) : IAudioCapture
    {
        private Thread? _thread;
        private volatile bool _run;
        public void Start()
        {
            snd_pcm_prepare(pcm);
            _run = true;
            _thread = new Thread(Loop) { IsBackground = true, Name = "alsa-capture", Priority = ThreadPriority.Highest };
            _thread.Start();
        }
        private unsafe void Loop()
        {
            var frame = new short[AudioFormat.FrameSamples];
            while (_run)
            {
                fixed (short* p = frame)
                {
                    var got = 0;
                    while (got < frame.Length && _run)
                    {
                        var n = snd_pcm_readi(pcm, (IntPtr)(p + got), (nuint)(frame.Length - got));
                        if (n < 0) { if (snd_pcm_recover(pcm, (int)n, 1) < 0) { Thread.Sleep(20); } continue; }
                        got += (int)n;
                    }
                    if (got == frame.Length) onFrame((short[])frame.Clone());
                }
            }
        }
        public void Stop() { _run = false; _thread?.Join(500); }
        public void Dispose() { Stop(); snd_pcm_drop(pcm); snd_pcm_close(pcm); }
    }

    private sealed class AlsaPlayback(IntPtr pcm, IPlaybackSource source) : IAudioPlayback
    {
        private Thread? _thread;
        private volatile bool _run;
        public void Start()
        {
            snd_pcm_prepare(pcm);
            _run = true;
            _thread = new Thread(Loop) { IsBackground = true, Name = "alsa-playback", Priority = ThreadPriority.Highest };
            _thread.Start();
        }
        private unsafe void Loop()
        {
            var frame = new short[AudioFormat.FrameSamples];
            while (_run)
            {
                source.Read(frame);
                fixed (short* p = frame)
                {
                    var done = 0;
                    while (done < frame.Length && _run)
                    {
                        var n = snd_pcm_writei(pcm, (IntPtr)(p + done), (nuint)(frame.Length - done));
                        if (n < 0) { if (snd_pcm_recover(pcm, (int)n, 1) < 0) Thread.Sleep(20); continue; }
                        done += (int)n;
                    }
                }
            }
        }
        public void Stop() { _run = false; _thread?.Join(500); }
        public void Dispose() { Stop(); snd_pcm_drop(pcm); snd_pcm_close(pcm); }
    }
}
