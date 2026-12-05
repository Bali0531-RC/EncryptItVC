namespace EncryptItVC.Core.Voice;

public static class AudioLevel
{
    /// <summary>Returns a 0..1 meter value (-60..0 dBFS) and the raw RMS level in dBFS.</summary>
    public static float Compute(ReadOnlySpan<short> frame, float gain, out float rmsDb)
    {
        double sum = 0;
        foreach (var v in frame) { double s = v / 32768.0; sum += s * s; }
        var rms = frame.Length == 0 ? 0 : Math.Sqrt(sum / frame.Length);
        rmsDb = rms <= 1e-9 ? -120f : (float)(20 * Math.Log10(rms));
        var shown = Math.Min(1.0, rms * gain);
        var db = shown <= 1e-9 ? -120 : 20 * Math.Log10(shown);
        return (float)Math.Clamp((db + 60) / 60, 0, 1);
    }
}

/// <summary>Plays a short sine tone; used for "test speakers".</summary>
public sealed class ToneSource : IPlaybackSource
{
    private long _n;
    public void Read(Span<short> destination)
    {
        for (var i = 0; i < destination.Length; i++)
            destination[i] = (short)(5000 * Math.Sin(2 * Math.PI * 440 * (_n++) / AudioFormat.SampleRate));
    }
}
