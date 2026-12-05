using Concentus;
using Concentus.Enums;

namespace EncryptItVC.Core.Voice;

/// <summary>
/// Receives encrypted-then-decoded Opus frames from many speakers, jitter-buffers each one
/// independently, and mixes them into a single pull-based PCM stream.
/// </summary>
public sealed class VoiceMixer : IPlaybackSource
{
    private const int PrebufferFrames = 3;   // 60 ms before a talkspurt starts playing
    private const int MaxQueuedFrames = 12;  // 240 ms; older audio is dropped to bound latency
    private const int MaxPlcFrames = 3;
    private const int TalkspurtGapFrames = 6;
    private static readonly long SpeakingTimeoutTicks = TimeSpan.FromMilliseconds(350).Ticks;
    private static readonly long StaleTicks = TimeSpan.FromSeconds(5).Ticks;

    private sealed class Speaker
    {
        public IOpusDecoder Decoder = OpusCodecFactory.CreateDecoder(AudioFormat.SampleRate, AudioFormat.Channels);
        public readonly Queue<short[]> Queue = new();
        public short[]? Current;
        public int CurrentOffset;
        public bool Buffering = true;
        public uint LastSeq;
        public bool HasSeq;
        public long LastPacketTicks;
        public bool Speaking;
    }

    private readonly Dictionary<uint, Speaker> _speakers = new();
    private readonly object _lock = new();
    private int[] _acc = new int[AudioFormat.FrameSamples];

    public float MasterVolume { get; set; } = 1f;
    public bool Deafened { get; set; }
    public Func<uint, float> UserVolume { get; set; } = _ => 1f;
    public event Action<uint, bool>? SpeakingChanged;

    public void OnPacket(uint senderId, uint seq, ReadOnlySpan<byte> opus)
    {
        if (Deafened || opus.Length == 0) return;
        var raised = false;
        lock (_lock)
        {
            if (!_speakers.TryGetValue(senderId, out var sp))
                _speakers[senderId] = sp = new Speaker();

            if (sp.HasSeq)
            {
                var delta = unchecked((int)(seq - sp.LastSeq));
                if (delta <= 0) return; // duplicate or reordered; drop
                if (delta > 1 && delta <= MaxPlcFrames + 1)
                {
                    for (var i = 0; i < delta - 1; i++) Enqueue(sp, DecodeLost(sp));
                }
                else if (delta > TalkspurtGapFrames)
                {
                    // new talkspurt after a pause: restart buffering cleanly
                    sp.Buffering = true;
                }
            }
            sp.LastSeq = seq;
            sp.HasSeq = true;

            var pcm = new short[AudioFormat.FrameSamples];
            try { sp.Decoder.Decode(opus, pcm, AudioFormat.FrameSamples, false); }
            catch { return; }
            Enqueue(sp, pcm);

            sp.LastPacketTicks = DateTime.UtcNow.Ticks;
            if (!sp.Speaking) { sp.Speaking = true; raised = true; }
        }
        if (raised) SpeakingChanged?.Invoke(senderId, true);
    }

    private static short[] DecodeLost(Speaker sp)
    {
        var pcm = new short[AudioFormat.FrameSamples];
        try { sp.Decoder.Decode(ReadOnlySpan<byte>.Empty, pcm, AudioFormat.FrameSamples, false); } catch { }
        return pcm;
    }

    private static void Enqueue(Speaker sp, short[] pcm)
    {
        sp.Queue.Enqueue(pcm);
        while (sp.Queue.Count > MaxQueuedFrames) sp.Queue.Dequeue();
        if (sp.Buffering && sp.Queue.Count >= PrebufferFrames) sp.Buffering = false;
    }

    /// <summary>Periodic housekeeping (call ~10x/s): clears "speaking" flags and drops idle speakers.</summary>
    public void Tick()
    {
        List<uint>? stopped = null;
        lock (_lock)
        {
            var now = DateTime.UtcNow.Ticks;
            List<uint>? remove = null;
            foreach (var (id, sp) in _speakers)
            {
                if (sp.Speaking && now - sp.LastPacketTicks > SpeakingTimeoutTicks)
                {
                    sp.Speaking = false;
                    (stopped ??= new()).Add(id);
                }
                if (now - sp.LastPacketTicks > StaleTicks) (remove ??= new()).Add(id);
            }
            if (remove != null) foreach (var id in remove) _speakers.Remove(id);
        }
        if (stopped != null) foreach (var id in stopped) SpeakingChanged?.Invoke(id, false);
    }

    public void Read(Span<short> destination)
    {
        if (_acc.Length < destination.Length) _acc = new int[destination.Length];
        var acc = _acc.AsSpan(0, destination.Length);
        acc.Clear();

        if (!Deafened)
        {
            lock (_lock)
            {
                foreach (var (id, sp) in _speakers)
                {
                    if (sp.Buffering) continue;
                    var vol = Math.Clamp(UserVolume(id), 0f, 2f);
                    var written = 0;
                    while (written < acc.Length)
                    {
                        if (sp.Current == null || sp.CurrentOffset >= sp.Current.Length)
                        {
                            if (!sp.Queue.TryDequeue(out sp.Current)) { sp.Buffering = true; break; }
                            sp.CurrentOffset = 0;
                        }
                        var n = Math.Min(acc.Length - written, sp.Current.Length - sp.CurrentOffset);
                        for (var i = 0; i < n; i++)
                            acc[written + i] += (int)(sp.Current[sp.CurrentOffset + i] * vol);
                        sp.CurrentOffset += n;
                        written += n;
                    }
                }
            }
        }

        var master = Math.Clamp(MasterVolume, 0f, 2f);
        for (var i = 0; i < destination.Length; i++)
            destination[i] = ClampToPcm(acc[i] * master);
    }

    private static short ClampToPcm(float v)
    {
        if (v > 32767f) return 32767;
        if (v < -32768f) return -32768;
        return (short)v;
    }

    public void Reset()
    {
        lock (_lock) _speakers.Clear();
    }
}
