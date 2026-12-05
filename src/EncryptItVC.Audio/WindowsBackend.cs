using System.Runtime.InteropServices;
using EncryptItVC.Core.Voice;
using NAudio.Wave;

namespace EncryptItVC.Audio;

/// <summary>Windows audio via WinMM (NAudio). The OS wave mapper converts 48 kHz mono to whatever the device needs.</summary>
public sealed class WindowsBackend : IAudioBackend
{
    [DllImport("winmm.dll")] private static extern int waveOutGetNumDevs();
    [DllImport("winmm.dll", CharSet = CharSet.Unicode)] private static extern int waveOutGetDevCapsW(nint deviceId, ref WaveOutCaps caps, int size);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WaveOutCaps
    {
        public ushort Mid, Pid;
        public uint DriverVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Name;
        public uint Formats;
        public ushort Channels, Reserved;
        public uint Support;
    }

    private static List<string> OutputNames()
    {
        var names = new List<string>();
        for (var i = 0; i < waveOutGetNumDevs(); i++)
        {
            var caps = new WaveOutCaps();
            names.Add(waveOutGetDevCapsW(i, ref caps, Marshal.SizeOf<WaveOutCaps>()) == 0 ? caps.Name : "");
        }
        return names;
    }

    private static readonly WaveFormat Format = new(AudioFormat.SampleRate, 16, 1);

    public string Name => "WinMM";
    public bool SupportsDeviceSelection => true;

    public IReadOnlyList<AudioDevice> GetInputDevices()
    {
        var list = new List<AudioDevice> { new("", "System default", true) };
        for (var i = 0; i < WaveInEvent.DeviceCount; i++) list.Add(new AudioDevice(WaveInEvent.GetCapabilities(i).ProductName, WaveInEvent.GetCapabilities(i).ProductName, false));
        return list.Where((d, idx) => idx == 0 || !string.IsNullOrWhiteSpace(d.Name)).ToList();
    }

    public IReadOnlyList<AudioDevice> GetOutputDevices()
    {
        var list = new List<AudioDevice> { new("", "System default", true) };
        foreach (var n in OutputNames()) list.Add(new AudioDevice(n, n, false));
        return list.Where((d, idx) => idx == 0 || !string.IsNullOrWhiteSpace(d.Name)).ToList();
    }

    private static int FindInput(string? name)
    {
        if (string.IsNullOrEmpty(name)) return -1; // WAVE_MAPPER
        for (var i = 0; i < WaveInEvent.DeviceCount; i++) if (WaveInEvent.GetCapabilities(i).ProductName == name) return i;
        return -1; // device unplugged: fall back to default
    }

    private static int FindOutput(string? name)
    {
        if (string.IsNullOrEmpty(name)) return -1;
        var names = OutputNames();
        for (var i = 0; i < names.Count; i++) if (names[i] == name) return i;
        return -1;
    }

    public IAudioCapture CreateCapture(string? deviceId, Action<short[]> onFrame) => new Capture(FindInput(deviceId), onFrame);
    public IAudioPlayback CreatePlayback(string? deviceId, IPlaybackSource source) => new Playback(FindOutput(deviceId), source);

    private sealed class Capture : IAudioCapture
    {
        private readonly WaveInEvent _in;
        private readonly Action<short[]> _onFrame;
        private readonly short[] _pending = new short[AudioFormat.FrameSamples];
        private int _fill;

        public Capture(int device, Action<short[]> onFrame)
        {
            _onFrame = onFrame;
            _in = new WaveInEvent { DeviceNumber = device, WaveFormat = Format, BufferMilliseconds = AudioFormat.FrameMs, NumberOfBuffers = 4 };
            _in.DataAvailable += OnData;
        }

        private void OnData(object? sender, WaveInEventArgs e)
        {
            var samples = e.BytesRecorded / 2;
            var src = new ReadOnlySpan<byte>(e.Buffer, 0, e.BytesRecorded);
            for (var i = 0; i < samples; i++)
            {
                _pending[_fill++] = (short)(src[i * 2] | (src[i * 2 + 1] << 8));
                if (_fill == _pending.Length) { _fill = 0; _onFrame((short[])_pending.Clone()); }
            }
        }

        public void Start() => _in.StartRecording();
        public void Stop() { try { _in.StopRecording(); } catch { } }
        public void Dispose() { Stop(); _in.Dispose(); }
    }

    private sealed class Playback : IAudioPlayback
    {
        private readonly WaveOutEvent _out;
        public Playback(int device, IPlaybackSource source)
        {
            _out = new WaveOutEvent { DeviceNumber = device, DesiredLatency = 80, NumberOfBuffers = 3 };
            _out.Init(new SourceProvider(source));
        }
        public void Start() => _out.Play();
        public void Stop() { try { _out.Stop(); } catch { } }
        public void Dispose() { Stop(); _out.Dispose(); }
    }

    private sealed class SourceProvider(IPlaybackSource source) : IWaveProvider
    {
        public WaveFormat WaveFormat => Format;
        public int Read(byte[] buffer, int offset, int count)
        {
            var samples = new short[count / 2];
            source.Read(samples);
            Buffer.BlockCopy(samples, 0, buffer, offset, samples.Length * 2);
            return count;
        }
    }
}
