using System.Buffers;
using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using Pixiu.Gateway.Core;
using Pixiu.Protocol;
using Pixiu.Transport;
using Xunit;

namespace Pixiu.Gateway.Tests;

public sealed class MilestoneASecurityResumeTests
{
    private sealed class AeadTestContext(uint seed, byte[] key) : ISessionCryptoContext
    {
        public uint CryptoSeed => seed;
        public ReadOnlySpan<byte> SessionKey => key;
    }

    [Fact]
    public void AesGcmAeadCipher_RoundTrip_TamperAndAadMismatchRejected()
    {
        var sharedSecret = AesGcmPacketCipher.GenerateRandomKey();
        var key = AesGcmPacketCipher.DeriveSessionKey(sharedSecret, "salt-1"u8);
        var opts = new ProtocolOptions
        {
            AeadCipher = AesGcmPacketCipher.Instance,
            ValidateCrc32 = true,
        };

        var plain = "TopSecret-SkillCast-Payload-123456"u8.ToArray();
        var len = GamePacketEncoder.EncodeSinglePooled(13010, 42, plain, 0x11223344u, opts, out var wire, key);
        try
        {
            // 1. Valid decrypt succeeds
            var filter = new GamePacketPipelineFilter(opts)
            {
                Context = new AeadTestContext(0x11223344u, key),
            };
            var seq = new ReadOnlySequence<byte>(wire, 0, len);
            var reader = new SequenceReader<byte>(seq);
            using var pkt = filter.Filter(ref reader);
            Assert.NotNull(pkt);
            Assert.Equal((ushort)13010, pkt!.ProtoId);
            Assert.Equal(42u, pkt.MessageId);
            Assert.Equal(plain, pkt.PayloadSpan.ToArray());

            // 2. Forged ciphertext (even with recomputed CRC32!) MUST fail AEAD tag check!
            var tampered = wire.AsSpan(0, len).ToArray();
            tampered[ProtocolOptions.HeaderSize] ^= 0xFF;
            var newCrc = System.IO.Hashing.Crc32.HashToUInt32(tampered.AsSpan(ProtocolOptions.HeaderSize));
            BinaryPrimitives.WriteUInt32BigEndian(tampered.AsSpan(10, 4), newCrc);

            var authFailed = false;
            var filter2 = new GamePacketPipelineFilter(opts, (_, _, _, _) => authFailed = true)
            {
                Context = new AeadTestContext(0x11223344u, key),
            };
            var seq2 = new ReadOnlySequence<byte>(tampered);
            var reader2 = new SequenceReader<byte>(seq2);
            Assert.Null(filter2.Filter(ref reader2));
            Assert.True(authFailed);

            // 3. Header ProtoId AAD tampering MUST fail AEAD authentication!
            var aadTampered = wire.AsSpan(0, len).ToArray();
            BinaryPrimitives.WriteUInt16BigEndian(aadTampered.AsSpan(4, 2), 13011); // changed ProtoId
            var seq3 = new ReadOnlySequence<byte>(aadTampered);
            var reader3 = new SequenceReader<byte>(seq3);
            Assert.Null(filter2.Filter(ref reader3));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(wire);
        }
    }

    [Fact]
    public void ReplayWindow64_AcceptsOutOfOrderWithinWindow_RejectsDuplicatesAndStale()
    {
        var win = new ReplayWindow64();
        Assert.False(win.TryAccept(0));
        Assert.True(win.TryAccept(10));
        Assert.False(win.TryAccept(10)); // duplicate
        Assert.True(win.TryAccept(5));   // out-of-order within 64 window
        Assert.False(win.TryAccept(5));  // duplicate out-of-order
        Assert.True(win.TryAccept(100)); // advances window -> max=100
        Assert.True(win.TryAccept(37));  // 100 - 37 = 63 (oldest valid slot)
        Assert.False(win.TryAccept(36)); // 100 - 36 = 64 (too old -> rejected!)
        Assert.False(win.TryAccept(37)); // duplicate
    }

    private sealed class CapturingLifecycleObserver : ISessionLifecycleObserver
    {
        public TaskCompletionSource<GatewaySession> Resumed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ValueTask OnSessionResumedAsync(GatewaySession resumedSession, CancellationToken ct)
        {
            Resumed.TrySetResult(resumedSession);
            return ValueTask.CompletedTask;
        }

        public ValueTask OnHeldSessionExpiredAsync(HeldSessionRecord expiredRecord, CancellationToken ct) =>
            ValueTask.CompletedTask;
    }

    private sealed class CountingBattleForwarder : IBattlePlaneForwarder
    {
        public int Forwarded;
        public ValueTask ForwardToBattleAsync(GatewaySession session, PooledPacket packet, CancellationToken ct)
        {
            Interlocked.Increment(ref Forwarded);
            return ValueTask.CompletedTask;
        }
    }

    [Fact]
    public async Task Gateway_AntiReplay_RateLimit_AndSeamlessSessionResume()
    {
        var observer = new CapturingLifecycleObserver();
        var battleFwd = new CountingBattleForwarder();
        var gwOpts = new GatewayOptions
        {
            AllowInsecureDevAuth = true, GatewayId = "gw-sec-resume",
            EnableAntiReplay = true,
            MaxPacketsPerSecPerSession = 10,
            SessionBurstPackets = 6,
            ReconnectGraceSeconds = 10.0,
        };
        gwOpts.Transport.Listeners.Add(new ListenEndpointOptions { Protocol = TransportProtocol.Tcp, Ip = "127.0.0.1", Port = 0 });

        await using var gw = new GatewayServer(
            gwOpts,
            battleForwarder: battleFwd,
            lifecycleObserver: observer);
        gw.Start();

        var ep = gw.GetBoundEndPoint(TransportProtocol.Tcp)!;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        // 1. Connect & Authenticate -> receive 16-byte ReconnectToken inside 29B AuthRes
        byte[] reconnectToken;
        uint seed;
        using (var c1 = new TcpClient { NoDelay = true })
        {
            await c1.ConnectAsync(ep.Address, ep.Port, cts.Token);
            var s1 = c1.GetStream();

            var authBody = new byte[8];
            BinaryPrimitives.WriteInt64BigEndian(authBody, 6001);
            await s1.WriteAsync(Encode(GatewayProtoIds.AuthReq, 1, authBody, 0), cts.Token);

            var (_, _, resPayload) = await ReadOneTcpAsync(s1, 0, cts.Token);
            Assert.Equal(29, resPayload.Length);
            Assert.Equal((byte)1, resPayload[0]);
            seed = BinaryPrimitives.ReadUInt32BigEndian(resPayload.AsSpan(9, 4));
            reconnectToken = resPayload.AsSpan(13, 16).ToArray();

            // 2. Test Anti-Replay: send MsgId=50 twice -> first accepted, second dropped as replay!
            var moveBody = new byte[12];
            await s1.WriteAsync(Encode(13001, 50, moveBody, seed), cts.Token);
            await s1.WriteAsync(Encode(13001, 50, moveBody, seed), cts.Token); // replay!

            // 3. Test Per-Session Rate Limit (Burst=6): blast 10 more unique packets -> excess rate-limited!
            for (uint m = 51; m <= 60; m++)
            {
                await s1.WriteAsync(Encode(13001, m, moveBody, seed), cts.Token);
            }

            await Task.Delay(120, cts.Token);
            Assert.True(gw.Metrics.ReplayDropped >= 1, "Expected duplicate MsgId=50 to be dropped by Anti-Replay window");
            Assert.True(gw.Metrics.RateLimitedDropped >= 1, "Expected burst excess to be dropped by TokenBucket rate limiter");
        } // c1 disconnects unintentionally -> Gateway holds session for grace period!

        // Wait briefly for server to detect RemoteClosing and place into SessionHoldManager
        for (var i = 0; i < 30 && (gw.SessionHold?.ActiveHeldCount ?? 0) == 0; i++)
        {
            await Task.Delay(25, cts.Token);
        }
        Assert.Equal(1, gw.SessionHold!.ActiveHeldCount);

        // 4. Reconnect on brand-new TCP connection with ReconnectReq([roleId:8B][reconnectToken:16B])
        using var c2 = new TcpClient { NoDelay = true };
        await c2.ConnectAsync(ep.Address, ep.Port, cts.Token);
        var s2 = c2.GetStream();

        var reconnBody = new byte[24];
        BinaryPrimitives.WriteInt64BigEndian(reconnBody.AsSpan(0, 8), 6001);
        reconnectToken.CopyTo(reconnBody.AsSpan(8, 16));
        await s2.WriteAsync(Encode(GatewayProtoIds.ReconnectReq, 1, reconnBody, 0), cts.Token);

        var (reconnProto, _, reconnPayload) = await ReadOneTcpAsync(s2, 0, cts.Token);
        Assert.Equal(GatewayProtoIds.ReconnectRes, reconnProto);
        Assert.Equal((byte)1, reconnPayload[0]);
        var newRouteVersion = BinaryPrimitives.ReadInt32BigEndian(reconnPayload.AsSpan(1, 4));
        var restoredSeed = BinaryPrimitives.ReadUInt32BigEndian(reconnPayload.AsSpan(5, 4));
        Assert.Equal(1, newRouteVersion);
        Assert.Equal(seed, restoredSeed);

        var resumedSession = await observer.Resumed.Task.WaitAsync(cts.Token);
        Assert.Equal(6001, resumedSession.RoleId);
        Assert.Equal(1, resumedSession.RouteVersion);
        Assert.Equal(1, gw.Metrics.SessionResumes);
        Assert.Equal(0, gw.SessionHold.ActiveHeldCount);

        // Verify resumed session immediately accepts encrypted Battle packets with restored seed!
        var prevFwd = battleFwd.Forwarded;
        await s2.WriteAsync(Encode(13001, 200, new byte[12], restoredSeed), cts.Token);
        for (var i = 0; i < 20 && battleFwd.Forwarded == prevFwd; i++) await Task.Delay(20, cts.Token);
        Assert.True(battleFwd.Forwarded > prevFwd);
    }

    private static byte[] Encode(ushort protoId, uint msgId, ReadOnlySpan<byte> payload, uint seed)
    {
        var len = GamePacketEncoder.EncodeSinglePooled(protoId, msgId, payload, seed, new ProtocolOptions(), out var rented);
        var copy = rented.AsSpan(0, len).ToArray();
        ArrayPool<byte>.Shared.Return(rented);
        return copy;
    }

    private static async Task<(ushort ProtoId, uint MsgId, byte[] Payload)> ReadOneTcpAsync(
        NetworkStream stream, uint seed, CancellationToken ct)
    {
        var header = new byte[ProtocolOptions.HeaderSize];
        await ReadExactAsync(stream, header, ct);
        var totalLen = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(0, 4));
        var full = new byte[totalLen];
        header.CopyTo(full, 0);
        if (totalLen > ProtocolOptions.HeaderSize)
        {
            await ReadExactAsync(stream, full.AsMemory(ProtocolOptions.HeaderSize, totalLen - ProtocolOptions.HeaderSize), ct);
        }

        var filter = new GamePacketPipelineFilter(new ProtocolOptions())
        {
            Context = new AeadTestContext(seed, []),
        };
        var seq = new ReadOnlySequence<byte>(full);
        var reader = new SequenceReader<byte>(seq);
        using var pkt = filter.Filter(ref reader)!;
        return (pkt.ProtoId, pkt.MessageId, pkt.PayloadSpan.ToArray());
    }

    private static async Task ReadExactAsync(NetworkStream stream, Memory<byte> buf, CancellationToken ct)
    {
        var offset = 0;
        while (offset < buf.Length)
        {
            var n = await stream.ReadAsync(buf[offset..], ct);
            if (n == 0) throw new EndOfStreamException();
            offset += n;
        }
    }
}
