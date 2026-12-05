using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using EncryptItVC.Core.Voice;

namespace EncryptItVC.Server;

public sealed partial class VoiceServer
{
    private Socket? _udp;
    private Task? _udpTask;

    private void StartVoice(IPAddress bind, int port)
    {
        _udp = new Socket(bind.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
        if (bind.AddressFamily == AddressFamily.InterNetworkV6) _udp.DualMode = true;
        _udp.ReceiveBufferSize = 1 << 20;
        _udp.SendBufferSize = 1 << 20;
        if (OperatingSystem.IsWindows())
        {
            // don't let ICMP "port unreachable" from a vanished client kill the receive loop
            try { _udp.IOControl((IOControlCode)(-1744830452), new byte[] { 0 }, null); } catch { }
        }
        _udp.Bind(new IPEndPoint(bind, port));
        _udpTask = Task.Factory.StartNew(() => VoiceLoop(_cts!.Token), TaskCreationOptions.LongRunning);
    }

    private void StopVoice()
    {
        try { _udp?.Dispose(); } catch { }
    }

    private void VoiceLoop(CancellationToken ct)
    {
        var buffer = new byte[2048];
        EndPoint any = new IPEndPoint(_udp!.AddressFamily == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any, 0);
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var n = _udp.ReceiveFrom(buffer, ref any);
                HandleVoicePacket(buffer.AsSpan(0, n), (IPEndPoint)any);
            }
            catch (ObjectDisposedException) { return; }
            catch (SocketException ex) when (ex.SocketErrorCode == SocketError.ConnectionReset) { /* client vanished */ }
            catch (SocketException) when (ct.IsCancellationRequested) { return; }
            catch (Exception ex) { Log.Debug($"Voice loop: {ex.Message}"); }
        }
    }

    private void HandleVoicePacket(ReadOnlySpan<byte> packet, IPEndPoint remote)
    {
        if (!VoiceCrypto.TryPeekSession(packet, out var sid)) return;
        ClientSession? sender;
        lock (_state) _byVoiceId.TryGetValue(sid, out sender);
        var crypto = sender?.Crypto;
        if (sender == null || crypto == null) return;

        // authentication happens here: only a packet sealed with the session key opens
        if (!crypto.TryOpen(packet, out var type, out var counter, out var plain)) return;

        // (re)learn the client's UDP endpoint; safe because the packet is authenticated
        var known = sender.VoiceEndpoint;
        if (known == null || !known.Equals(remote)) sender.VoiceEndpoint = new IPEndPoint(remote.Address, remote.Port);

        if (type != VoicePacketType.Voice || plain.Length == 0 || sender.IsMuted) return;
        var channel = sender.Channel;
        if (channel == null) return;

        var relay = new byte[8 + plain.Length];
        BinaryPrimitives.WriteUInt32BigEndian(relay, sender.VoiceId);
        BinaryPrimitives.WriteUInt32BigEndian(relay.AsSpan(4), (uint)counter);
        plain.CopyTo(relay.AsSpan(8));

        foreach (var member in channel.Snapshot)
        {
            if (member == sender || member.IsDeafened) continue;
            var ep = member.VoiceEndpoint;
            var mc = member.Crypto;
            if (ep == null || mc == null) continue;
            try
            {
                var sealedPacket = mc.Seal(VoicePacketType.Voice, member.VoiceId, relay);
                _udp!.SendTo(sealedPacket, ep);
            }
            catch (ObjectDisposedException) { }
            catch (SocketException) { }
        }
    }
}
