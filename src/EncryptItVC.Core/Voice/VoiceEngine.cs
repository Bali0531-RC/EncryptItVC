using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using Concentus;
using Concentus.Enums;
using EncryptItVC.Core.Protocol;

namespace EncryptItVC.Core.Voice;

/// <summary>
/// Full-duplex encrypted voice for one server session: capture -> gate/PTT -> Opus -> AES-GCM -> UDP,
/// and UDP -> AES-GCM -> Opus -> jitter buffer/mixer -> playback.
/// </summary>
public sealed class VoiceEngine : IDisposable
{
    private const int HangoverFrames = 12; // 240 ms of continued transmission after speech drops below the gate

    private readonly IAudioBackend _backend;
    private readonly VoiceSettings _settings;
    private readonly IVoiceSessionHooks? _hooks;
    private readonly VoiceMixer _mixer = new();
    private readonly object _stateLock = new();

    private UdpClient? _udp;
    private VoiceCrypto? _crypto;
    private uint _sessionId;
    private IOpusEncoder? _encoder;
    private IAudioCapture? _capture;
    private IAudioPlayback? _playback;
    private CancellationTokenSource? _cts;
    private Task? _receiveTask;
    private Task? _housekeeping;
    private volatile bool _muted;
    private volatile bool _deafened;
    private volatile bool _pttHeld;
    private int _hangover;
    private readonly byte[] _encodeBuffer = new byte[1275];
    private bool _started;

    public VoiceEngine(IAudioBackend backend, VoiceSettings settings, IVoiceSessionHooks? hooks = null)
    {
        _backend = backend;
        _settings = settings;
        _hooks = hooks;
        _mixer.UserVolume = id => ResolveUserVolume?.Invoke(id) ?? 1f;
    }

    /// <summary>Maps a voice id to the per-user volume (set by the client, which knows id -> username).</summary>
    public Func<uint, float>? ResolveUserVolume { get; set; }
    public event Action<uint, bool>? SpeakingChanged { add => _mixer.SpeakingChanged += value; remove => _mixer.SpeakingChanged -= value; }
    /// <summary>Microphone level 0..1 (RMS, perceptual), raised for every captured frame.</summary>
    public event Action<float>? InputLevel;
    /// <summary>True while audio is actually being transmitted.</summary>
    public event Action<bool>? TransmittingChanged;
    public event Action<Exception>? Error;

    private bool _transmitting;

    public bool IsMuted { get => _muted; set => _muted = value; }
    public bool IsDeafened
    {
        get => _deafened;
        set { _deafened = value; _mixer.Deafened = value; if (value) _mixer.Reset(); }
    }
    public bool PushToTalkHeld { get => _pttHeld; set => _pttHeld = value; }
    public bool IsRunning => _started;

    public void Start(string host, VoiceSessionInfo session)
    {
        lock (_stateLock)
        {
            if (_started) return;
            _sessionId = session.SessionId;
            _crypto = VoiceCrypto.ForClient(Convert.FromBase64String(session.Key));
            _udp = new UdpClient();
            _udp.Connect(host, session.Port);
            _cts = new CancellationTokenSource();

            _encoder = OpusCodecFactory.CreateEncoder(AudioFormat.SampleRate, AudioFormat.Channels, OpusApplication.OPUS_APPLICATION_VOIP);
            _encoder.Bitrate = _settings.BitrateBps;
            _encoder.SignalType = OpusSignal.OPUS_SIGNAL_VOICE;
            _encoder.UseInbandFEC = false;
            _encoder.UseDTX = false;
            _encoder.Complexity = 5;

            _started = true;
            _hooks?.OnVoiceSessionStarted(_settings);
            SendHello();
            _receiveTask = Task.Run(() => ReceiveLoopAsync(_cts.Token));
            _housekeeping = Task.Run(() => HousekeepingAsync(_cts.Token));
            StartAudio();
        }
    }

    /// <summary>(Re)opens capture and playback devices using the current settings.</summary>
    public void StartAudio()
    {
        lock (_stateLock)
        {
            StopAudio();
            if (!_started) return;
            _mixer.MasterVolume = _settings.MasterVolume;
            try
            {
                _playback = _backend.CreatePlayback(_settings.OutputDeviceId, _mixer);
                _playback.Start();
            }
            catch (Exception ex) { Error?.Invoke(new InvalidOperationException("Cannot open audio output: " + ex.Message, ex)); }
            try
            {
                _capture = _backend.CreateCapture(_settings.InputDeviceId, OnCaptured);
                _capture.Start();
            }
            catch (Exception ex) { Error?.Invoke(new InvalidOperationException("Cannot open microphone: " + ex.Message, ex)); }
        }
    }

    private void StopAudio()
    {
        try { _capture?.Stop(); } catch { }
        try { _capture?.Dispose(); } catch { }
        try { _playback?.Stop(); } catch { }
        try { _playback?.Dispose(); } catch { }
        _capture = null;
        _playback = null;
    }

    public void ApplySettings()
    {
        _mixer.MasterVolume = _settings.MasterVolume;
        if (_encoder != null) _encoder.Bitrate = _settings.BitrateBps;
    }

    private void OnCaptured(short[] frame)
    {
        try
        {
            var level = AudioLevel.Compute(frame, _settings.InputGain, out var rmsDb);
            InputLevel?.Invoke(level);

            var crypto = _crypto; var udp = _udp; var encoder = _encoder;
            if (crypto == null || udp == null || encoder == null) return;

            bool send;
            if (_muted || _deafened) { send = false; _hangover = 0; }
            else if (_settings.PushToTalk) send = _pttHeld;
            else
            {
                if (rmsDb >= _settings.GateThresholdDb) _hangover = HangoverFrames;
                else if (_hangover > 0) _hangover--;
                send = _hangover > 0;
            }

            if (_transmitting != send) { _transmitting = send; TransmittingChanged?.Invoke(send); }

            // The sealed counter doubles as the frame sequence, so it must advance even when
            // we stay silent: receivers use gaps to tell packet loss from a pause in speech.
            if (!send) { crypto.AdvanceCounter(); return; }

            var gain = _settings.InputGain;
            if (Math.Abs(gain - 1f) > 0.01f)
            {
                for (var i = 0; i < frame.Length; i++)
                    frame[i] = (short)Math.Clamp((int)(frame[i] * gain), short.MinValue, short.MaxValue);
            }

            var len = encoder.Encode(frame, AudioFormat.FrameSamples, _encodeBuffer, _encodeBuffer.Length);
            if (len <= 0) return;
            var packet = crypto.Seal(VoicePacketType.Voice, _sessionId, _encodeBuffer.AsSpan(0, len));
            udp.Send(packet, packet.Length);
        }
        catch (ObjectDisposedException) { }
        catch (SocketException) { }
        catch (Exception ex) { Error?.Invoke(ex); }
    }

    private void SendHello()
    {
        try
        {
            var crypto = _crypto; var udp = _udp;
            if (crypto == null || udp == null) return;
            var p = crypto.Seal(VoicePacketType.Hello, _sessionId, ReadOnlySpan<byte>.Empty);
            udp.Send(p, p.Length);
        }
        catch { }
    }

    private async Task ReceiveLoopAsync(CancellationToken ct)
    {
        var udp = _udp!;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var result = await udp.ReceiveAsync(ct).ConfigureAwait(false);
                var crypto = _crypto;
                if (crypto == null) continue;
                if (!crypto.TryOpen(result.Buffer, out var type, out _, out var plain)) continue;
                if (type != VoicePacketType.Voice || plain.Length <= 8) continue;
                var sender = BinaryPrimitives.ReadUInt32BigEndian(plain);
                var seq = BinaryPrimitives.ReadUInt32BigEndian(plain.AsSpan(4));
                _mixer.OnPacket(sender, seq, plain.AsSpan(8));
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (SocketException)
            {
                // e.g. ICMP port unreachable while the server is restarting; keep trying
                try { await Task.Delay(250, ct).ConfigureAwait(false); } catch { break; }
            }
            catch (Exception ex) { Error?.Invoke(ex); }
        }
    }

    private async Task HousekeepingAsync(CancellationToken ct)
    {
        var ticks = 0;
        while (!ct.IsCancellationRequested)
        {
            try { await Task.Delay(100, ct).ConfigureAwait(false); } catch { break; }
            _mixer.Tick();
            // keep the NAT mapping and the server's idea of our endpoint fresh
            if (++ticks % 50 == 0) SendHello();
        }
    }

    public void Stop()
    {
        lock (_stateLock)
        {
            if (!_started) return;
            _started = false;
            try { _cts?.Cancel(); } catch { }
            StopAudio();
            try { _udp?.Dispose(); } catch { }
            _crypto?.Dispose();
            _udp = null; _crypto = null; _encoder = null;
            _mixer.Reset();
            if (_transmitting) { _transmitting = false; TransmittingChanged?.Invoke(false); }
            _hooks?.OnVoiceSessionStopped();
        }
    }

    public void Dispose() => Stop();
}
