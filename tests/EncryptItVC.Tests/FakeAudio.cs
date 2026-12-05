using EncryptItVC.Core.Voice;

namespace EncryptItVC.Tests;

/// <summary>Headless audio backend: capture emits a sine wave (or silence), playback records what it is fed.</summary>
public sealed class FakeAudioBackend : IAudioBackend
{
    public double Amplitude { get; set; } = 9000;
    public string Name => "fake";
    public bool SupportsDeviceSelection => false;
    public IReadOnlyList<AudioDevice> GetInputDevices() => [new("0", "fake in", true)];
    public IReadOnlyList<AudioDevice> GetOutputDevices() => [new("0", "fake out", true)];

    private long _playedNonSilent;
    private long _playedTotal;
    public long NonSilentSamples => Interlocked.Read(ref _playedNonSilent);
    public bool HeardAudio => NonSilentSamples > AudioFormat.SampleRate / 10; // > 100 ms of sound

    public IAudioCapture CreateCapture(string? deviceId, Action<short[]> onFrame) => new Cap(this, onFrame);
    public IAudioPlayback CreatePlayback(string? deviceId, IPlaybackSource source) => new Play(this, source);

    private sealed class Cap(FakeAudioBackend owner, Action<short[]> onFrame) : IAudioCapture
    {
        private CancellationTokenSource? _cts;
        public void Start()
        {
            _cts = new CancellationTokenSource();
            var ct = _cts.Token;
            Task.Run(async () =>
            {
                long n = 0;
                var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(20));
                while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
                {
                    var f = new short[AudioFormat.FrameSamples];
                    for (var i = 0; i < f.Length; i++)
                        f[i] = (short)(owner.Amplitude * Math.Sin(2 * Math.PI * 440 * (n++) / AudioFormat.SampleRate));
                    onFrame(f);
                }
            }, ct).ContinueWith(_ => { }, TaskContinuationOptions.OnlyOnCanceled);
        }
        public void Stop() => _cts?.Cancel();
        public void Dispose() => Stop();
    }

    private sealed class Play(FakeAudioBackend owner, IPlaybackSource source) : IAudioPlayback
    {
        private CancellationTokenSource? _cts;
        public void Start()
        {
            _cts = new CancellationTokenSource();
            var ct = _cts.Token;
            Task.Run(async () =>
            {
                var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(20));
                var buf = new short[AudioFormat.FrameSamples];
                while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
                {
                    source.Read(buf);
                    var loud = buf.Count(s => Math.Abs(s) > 500);
                    Interlocked.Add(ref owner._playedNonSilent, loud);
                    Interlocked.Add(ref owner._playedTotal, buf.Length);
                }
            }, ct).ContinueWith(_ => { }, TaskContinuationOptions.OnlyOnCanceled);
        }
        public void Stop() => _cts?.Cancel();
        public void Dispose() => Stop();
    }
}
