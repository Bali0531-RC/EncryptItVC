using System.Buffers.Binary;

namespace EncryptItVC.Core.Protocol;

/// <summary>
/// Length-prefixed framing for the TCP control channel: [uint32 big-endian length][UTF-8 JSON].
/// A single reader and (externally serialized) writers are assumed.
/// </summary>
public static class FrameCodec
{
    public static async Task WriteAsync(Stream stream, Message message, CancellationToken ct = default)
    {
        var payload = message.ToUtf8();
        if (payload.Length > ProtocolLimits.MaxFrameBytes)
            throw new InvalidDataException("Frame too large");
        var frame = new byte[4 + payload.Length];
        BinaryPrimitives.WriteUInt32BigEndian(frame, (uint)payload.Length);
        payload.CopyTo(frame, 4);
        await stream.WriteAsync(frame, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Reads one frame; returns null on clean EOF.</summary>
    public static async Task<Message?> ReadAsync(Stream stream, CancellationToken ct = default)
    {
        var header = new byte[4];
        if (!await ReadExactAsync(stream, header, ct).ConfigureAwait(false)) return null;
        var length = BinaryPrimitives.ReadUInt32BigEndian(header);
        if (length == 0 || length > ProtocolLimits.MaxFrameBytes)
            throw new InvalidDataException($"Invalid frame length {length}");
        var payload = new byte[length];
        if (!await ReadExactAsync(stream, payload, ct).ConfigureAwait(false))
            throw new EndOfStreamException("Connection closed mid-frame");
        return Message.FromUtf8(payload) ?? throw new InvalidDataException("Null message");
    }

    private static async Task<bool> ReadExactAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        var read = 0;
        while (read < buffer.Length)
        {
            var n = await stream.ReadAsync(buffer.AsMemory(read), ct).ConfigureAwait(false);
            if (n == 0) return read == 0 ? false : throw new EndOfStreamException();
            read += n;
        }
        return true;
    }
}
