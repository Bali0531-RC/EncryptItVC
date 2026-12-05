using Android.Media;
using Android.Media.Audiofx;
using EncryptItVC.Core.Voice;
using AFormat = Android.Media.AudioFormat;
using CoreFormat = EncryptItVC.Core.Voice.AudioFormat;

namespace EncryptItVC.Android;

/// <summary>
/// Android audio via AudioRecord/AudioTrack in VOICE_COMMUNICATION mode, which engages the platform's
/// hardware echo cancellation and noise suppression where the device provides them.
/// </summary>
public sealed class AndroidAudioBackend : IAudioBackend
{
    public string Name => "Android";
    public bool SupportsDeviceSelection => false; // routing is handled by the OS (earpiece / speaker / headset / Bluetooth)
    public IReadOnlyList<AudioDevice> GetInputDevices() => [new("", "System default", true)];
    public IReadOnlyList<AudioDevice> GetOutputDevices() => [new("", "System default", true)];

    public IAudioCapture CreateCapture(string? deviceId, Action<short[]> onFrame) => new Capture(onFrame);
    public IAudioPlayback CreatePlayback(string? deviceId, IPlaybackSource source) => new Playback(source);

    private sealed class Capture : IAudioCapture
    {
        private readonly AudioRecord _record;
        private readonly Action<short[]> _onFrame;
        private AcousticEchoCanceler? _aec;
        private NoiseSuppressor? _ns;
        private Thread? _thread;
        private volatile bool _run;

        public Capture(Action<short[]> onFrame)
        {
            _onFrame = onFrame;
            var min = AudioRecord.GetMinBufferSize(CoreFormat.SampleRate, ChannelIn.Mono, Encoding.Pcm16bit);
            var size = Math.Max(min, CoreFormat.FrameSamples * 2 * 4);
            _record = new AudioRecord(AudioSource.VoiceCommunication, CoreFormat.SampleRate, ChannelIn.Mono, Encoding.Pcm16bit, size);
            if (_record.State != State.Initialized)
            {
                _record.Release();
                throw new InvalidOperationException("The microphone could not be opened (is the permission granted, and is another app using it?)");
            }
            try { if (AcousticEchoCanceler.IsAvailable) { _aec = AcousticEchoCanceler.Create(_record.AudioSessionId); if (_aec != null) _aec.SetEnabled(true); } } catch { }
            try { if (NoiseSuppressor.IsAvailable) { _ns = NoiseSuppressor.Create(_record.AudioSessionId); if (_ns != null) _ns.SetEnabled(true); } } catch { }
        }

        public void Start()
        {
            _record.StartRecording();
            _run = true;
            _thread = new Thread(Loop) { IsBackground = true, Name = "audio-capture" };
            _thread.Start();
        }

        private void Loop()
        {
            global::Android.OS.Process.SetThreadPriority(global::Android.OS.ThreadPriority.UrgentAudio);
            var frame = new short[CoreFormat.FrameSamples];
            while (_run)
            {
                var got = 0;
                while (got < frame.Length && _run)
                {
                    var n = _record.Read(frame, got, frame.Length - got);
                    if (n < 0) { Thread.Sleep(20); continue; }
                    got += n;
                }
                if (got == frame.Length) _onFrame((short[])frame.Clone());
            }
        }

        public void Stop()
        {
            _run = false;
            try { _thread?.Join(500); } catch { }
            try { _record.Stop(); } catch { }
        }

        public void Dispose()
        {
            Stop();
            _aec?.Release(); _ns?.Release();
            _record.Release();
            _record.Dispose();
        }
    }

    private sealed class Playback : IAudioPlayback
    {
        private readonly AudioTrack _track;
        private readonly IPlaybackSource _source;
        private Thread? _thread;
        private volatile bool _run;

        public Playback(IPlaybackSource source)
        {
            _source = source;
            var min = AudioTrack.GetMinBufferSize(CoreFormat.SampleRate, ChannelOut.Mono, Encoding.Pcm16bit);
            var size = Math.Max(min, CoreFormat.FrameSamples * 2 * 4);
            var attrs = new AudioAttributes.Builder()!
                .SetUsage(AudioUsageKind.VoiceCommunication)!
                .SetContentType(AudioContentType.Speech)!
                .Build()!;
            var format = new AFormat.Builder()!
                .SetEncoding(Encoding.Pcm16bit)!
                .SetSampleRate(CoreFormat.SampleRate)!
                .SetChannelMask(ChannelOut.Mono)!
                .Build()!;
            _track = new AudioTrack(attrs, format, size, AudioTrackMode.Stream, AudioManager.AudioSessionIdGenerate);
        }

        public void Start()
        {
            _track.Play();
            _run = true;
            _thread = new Thread(Loop) { IsBackground = true, Name = "audio-playback" };
            _thread.Start();
        }

        private void Loop()
        {
            global::Android.OS.Process.SetThreadPriority(global::Android.OS.ThreadPriority.UrgentAudio);
            var frame = new short[CoreFormat.FrameSamples];
            while (_run)
            {
                _source.Read(frame);
                var done = 0;
                while (done < frame.Length && _run)
                {
                    var n = _track.Write(frame, done, frame.Length - done); // blocking write paces the loop
                    if (n < 0) { Thread.Sleep(20); continue; }
                    done += n;
                }
            }
        }

        public void Stop()
        {
            _run = false;
            try { _thread?.Join(500); } catch { }
            try { _track.Stop(); } catch { }
        }

        public void Dispose()
        {
            Stop();
            _track.Release();
            _track.Dispose();
        }
    }
}
