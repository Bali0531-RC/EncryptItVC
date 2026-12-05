using System.Buffers.Binary;
using System.Security.Cryptography;

namespace EncryptItVC.Core.Voice;

public static class VoicePacketType
{
    public const byte Hello = 1;   // keep-alive / NAT hole punch / endpoint registration
    public const byte Voice = 2;
}

/// <summary>
/// Authenticated encryption of UDP voice packets.
/// Wire format: [type:1][sessionId:4 BE][counter:8 BE][AES-256-GCM ciphertext][tag:16].
/// The 13-byte header is bound as AAD and the counter forms the GCM nonce, so a packet can be
/// neither tampered with nor replayed. Each direction has its own HKDF-derived key.
/// </summary>
public sealed class VoiceCrypto : IDisposable
{
    public const int HeaderSize = 13;
    public const int TagSize = 16;
    public const int KeySize = 32;

    private static readonly byte[] PaddingByte = [0];
    private readonly AesGcm _sendKey;
    private readonly AesGcm _recvKey;
    private readonly object _sendLock = new();
    private readonly object _recvLock = new();
    private long _sendCounter;
    private ulong _lastRecvCounter;
    private bool _recvAny;

    private VoiceCrypto(byte[] master, bool isServer)
    {
        var c2s = HKDF.DeriveKey(HashAlgorithmName.SHA256, master, KeySize, info: "EncryptItVC c2s v2"u8.ToArray());
        var s2c = HKDF.DeriveKey(HashAlgorithmName.SHA256, master, KeySize, info: "EncryptItVC s2c v2"u8.ToArray());
        _sendKey = new AesGcm(isServer ? s2c : c2s, TagSize);
        _recvKey = new AesGcm(isServer ? c2s : s2c, TagSize);
    }

    public static byte[] GenerateMasterKey() => RandomNumberGenerator.GetBytes(KeySize);
    public static VoiceCrypto ForClient(byte[] masterKey) => new(masterKey, isServer: false);
    public static VoiceCrypto ForServer(byte[] masterKey) => new(masterKey, isServer: true);

    public static bool TryPeekSession(ReadOnlySpan<byte> packet, out uint sessionId)
    {
        sessionId = 0;
        if (packet.Length < HeaderSize + TagSize) return false;
        sessionId = BinaryPrimitives.ReadUInt32BigEndian(packet.Slice(1, 4));
        return true;
    }

    public byte[] Seal(byte type, uint sessionId, ReadOnlySpan<byte> plaintext)
    {
        // Android's native AES-GCM aborts the whole process on a zero-length input, so every
        // packet carries at least one byte (type Hello has no meaningful payload; its byte is ignored).
        if (plaintext.IsEmpty) plaintext = PaddingByte;
        var packet = new byte[HeaderSize + plaintext.Length + TagSize];
        lock (_sendLock)
        {
            var counter = (ulong)Interlocked.Increment(ref _sendCounter);
            packet[0] = type;
            BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(1, 4), sessionId);
            BinaryPrimitives.WriteUInt64BigEndian(packet.AsSpan(5, 8), counter);
            Span<byte> nonce = stackalloc byte[12];
            BinaryPrimitives.WriteUInt64BigEndian(nonce[4..], counter);
            _sendKey.Encrypt(nonce, plaintext,
                packet.AsSpan(HeaderSize, plaintext.Length),
                packet.AsSpan(HeaderSize + plaintext.Length, TagSize),
                packet.AsSpan(0, HeaderSize));
        }
        return packet;
    }

    /// <summary>Consumes a counter value without sending, so counters stay aligned with frame time.</summary>
    public void AdvanceCounter() => Interlocked.Increment(ref _sendCounter);

    /// <summary>Verifies, decrypts and replay-checks a packet. Returns false for anything invalid.</summary>
    public bool TryOpen(ReadOnlySpan<byte> packet, out byte type, out ulong counter, out byte[] plaintext)
    {
        type = 0; counter = 0; plaintext = Array.Empty<byte>();
        if (packet.Length < HeaderSize + TagSize + 1) return false;
        type = packet[0];
        counter = BinaryPrimitives.ReadUInt64BigEndian(packet.Slice(5, 8));
        var cipherLen = packet.Length - HeaderSize - TagSize;
        if (cipherLen < 1) return false; // never hand an empty buffer to the native AES-GCM (see Seal)
        var buffer = new byte[cipherLen];
        Span<byte> nonce = stackalloc byte[12];
        BinaryPrimitives.WriteUInt64BigEndian(nonce[4..], counter);
        lock (_recvLock)
        {
            if (_recvAny && counter <= _lastRecvCounter) return false; // replay / reorder
            try
            {
                _recvKey.Decrypt(nonce,
                    packet.Slice(HeaderSize, cipherLen),
                    packet.Slice(HeaderSize + cipherLen, TagSize),
                    buffer,
                    packet[..HeaderSize]);
            }
            catch (CryptographicException) { return false; }
            _recvAny = true;
            _lastRecvCounter = counter;
        }
        plaintext = buffer;
        return true;
    }

    public void Dispose()
    {
        _sendKey.Dispose();
        _recvKey.Dispose();
    }
}
