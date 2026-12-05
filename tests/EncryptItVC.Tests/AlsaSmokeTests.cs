using EncryptItVC.Audio;
using EncryptItVC.Core.Voice;
using Xunit.Abstractions;

namespace EncryptItVC.Tests;

/// <summary>Runs against the real sound system of the machine; silently passes where there is none (CI containers).</summary>
public class AlsaSmokeTests(ITestOutputHelper output)
{
    [Fact]
    public async Task Alsa_enumerates_plays_and_captures_exact_frames()
    {
        if (!OperatingSystem.IsLinux() || !AlsaBackend.IsAvailable()) return;
        var alsa = new AlsaBackend();
        var ins = alsa.GetInputDevices(); var outs = alsa.GetOutputDevices();
        output.WriteLine("inputs: " + string.Join(" | ", ins.Select(d => $"{d.Id}={d.Name}")));
        output.WriteLine("outputs: " + string.Join(" | ", outs.Select(d => $"{d.Id}={d.Name}")));
        Assert.Contains(outs, d => d.IsDefault);

        // output: open the default PCM and pull ~300 ms from the source
        var tone = new CountingTone();
        using (var pb = alsa.CreatePlayback(null, tone)) { pb.Start(); await Task.Delay(400); pb.Stop(); }
        output.WriteLine($"playback pulled {tone.Samples} samples");
        Assert.True(tone.Samples >= AudioFormat.SampleRate / 5, "playback should consume audio in real time");

        // input: every callback must be exactly one frame
        var frames = 0; var bad = 0;
        try
        {
            using var cap = alsa.CreateCapture(null, f => { Interlocked.Increment(ref frames); if (f.Length != AudioFormat.FrameSamples) Interlocked.Increment(ref bad); });
            cap.Start(); await Task.Delay(600); cap.Stop();
        }
        catch (InvalidOperationException ex) { output.WriteLine("no capture device here: " + ex.Message); return; }
        output.WriteLine($"capture delivered {frames} frames");
        Assert.Equal(0, bad);
        Assert.InRange(frames, 15, 40); // ~30 frames in 600 ms
    }

    private sealed class CountingTone : IPlaybackSource
    {
        private long _n; public long Samples;
        public void Read(Span<short> d) { for (var i = 0; i < d.Length; i++) d[i] = (short)(1500 * Math.Sin(2 * Math.PI * 440 * _n++ / 48000)); Samples += d.Length; }
    }
}
