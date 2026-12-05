using EncryptItVC.Core.Protocol;
using EncryptItVC.Core.Voice;

namespace EncryptItVC.Tests;

public class ProtocolTests
{
    [Fact]
    public async Task Frames_survive_coalescing_and_splitting()
    {
        // The old protocol read raw buffers and broke when messages were merged or split by TCP.
        var ms = new MemoryStream();
        await FrameCodec.WriteAsync(ms, Message.Create("A", ("n", 1)));
        await FrameCodec.WriteAsync(ms, Message.Create("B", ("s", "héllo 🎙️")));
        ms.Position = 0;
        var a = await FrameCodec.ReadAsync(ms);
        var b = await FrameCodec.ReadAsync(ms);
        Assert.Equal("A", a!.Type); Assert.Equal(1, a.GetInt("n"));
        Assert.Equal("héllo 🎙️", b!.GetString("s"));
        Assert.Null(await FrameCodec.ReadAsync(ms));
    }

    [Fact]
    public async Task Oversized_frame_is_rejected()
    {
        var ms = new MemoryStream([0x7f, 0xff, 0xff, 0xff, 1, 2, 3]);
        await Assert.ThrowsAsync<InvalidDataException>(() => FrameCodec.ReadAsync(ms));
    }

    [Fact]
    public void Voice_packets_roundtrip_and_resist_tampering_and_replay()
    {
        var key = VoiceCrypto.GenerateMasterKey();
        using var client = VoiceCrypto.ForClient(key);
        using var server = VoiceCrypto.ForServer(key);
        var payload = new byte[] { 1, 2, 3, 4, 5 };

        var p1 = client.Seal(VoicePacketType.Voice, 42, payload);
        Assert.True(VoiceCrypto.TryPeekSession(p1, out var sid)); Assert.Equal(42u, sid);
        Assert.True(server.TryOpen(p1, out var type, out var counter, out var plain));
        Assert.Equal(VoicePacketType.Voice, type); Assert.Equal(payload, plain); Assert.Equal(1ul, counter);

        Assert.False(server.TryOpen(p1, out _, out _, out _), "replay must be rejected");

        var p2 = client.Seal(VoicePacketType.Voice, 42, payload);
        var tampered = (byte[])p2.Clone(); tampered[^1] ^= 1;
        Assert.False(server.TryOpen(tampered, out _, out _, out _), "tag tampering");
        var hdr = (byte[])p2.Clone(); hdr[1] ^= 1;
        Assert.False(server.TryOpen(hdr, out _, out _, out _), "header (AAD) tampering");
        Assert.True(server.TryOpen(p2, out _, out _, out _));
    }

    [Fact]
    public void Empty_payload_packets_are_padded_and_empty_ciphertexts_rejected()
    {
        // Regression: Android's native AES-GCM SIGABRTs on zero-length input.
        var key = VoiceCrypto.GenerateMasterKey();
        using var client = VoiceCrypto.ForClient(key);
        using var server = VoiceCrypto.ForServer(key);
        var hello = client.Seal(VoicePacketType.Hello, 9, ReadOnlySpan<byte>.Empty);
        Assert.Equal(VoiceCrypto.HeaderSize + 1 + VoiceCrypto.TagSize, hello.Length);
        Assert.True(server.TryOpen(hello, out var type, out _, out var plain));
        Assert.Equal(VoicePacketType.Hello, type); Assert.Single(plain);

        var bare = new byte[VoiceCrypto.HeaderSize + VoiceCrypto.TagSize]; // header + tag, zero ciphertext
        bare[0] = VoicePacketType.Voice; bare[12] = 99;
        Assert.False(server.TryOpen(bare, out _, out _, out _));
    }

    [Fact]
    public void Directions_use_different_keys()
    {
        var key = VoiceCrypto.GenerateMasterKey();
        using var a = VoiceCrypto.ForClient(key);
        using var b = VoiceCrypto.ForClient(key);
        var p = a.Seal(VoicePacketType.Voice, 1, new byte[] { 9 });
        Assert.False(b.TryOpen(p, out _, out _, out _), "a client must not accept client-to-server traffic");
    }

    [Fact]
    public void Mixer_decodes_opus_and_mixes()
    {
        var enc = Concentus.OpusCodecFactory.CreateEncoder(48000, 1, Concentus.Enums.OpusApplication.OPUS_APPLICATION_VOIP);
        var mixer = new VoiceMixer();
        var frame = new short[960]; var opus = new byte[400]; uint seq = 0;
        for (var f = 0; f < 10; f++)
        {
            for (var i = 0; i < 960; i++) frame[i] = (short)(10000 * Math.Sin(2 * Math.PI * 440 * (f * 960 + i) / 48000.0));
            var n = enc.Encode(frame, 960, opus, opus.Length);
            mixer.OnPacket(7, ++seq, opus.AsSpan(0, n));
        }
        var outBuf = new short[960 * 5];
        mixer.Read(outBuf);
        Assert.Contains(outBuf, s => Math.Abs(s) > 3000);
        mixer.Deafened = true;
        mixer.Read(outBuf);
        Assert.All(outBuf, s => Assert.Equal(0, s));
    }
}
