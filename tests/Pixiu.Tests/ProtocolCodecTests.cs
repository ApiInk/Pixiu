using System.Buffers;
using System.Text;
using Pixiu.Protocol;
using Pixiu.Transport;
using Xunit;

namespace Pixiu.Gateway.Tests;

public sealed class ProtocolCodecTests
{
    private sealed class TestCryptoContext(uint seed) : ISessionCryptoContext
    {
        public uint CryptoSeed { get; } = seed;
    }

    [Fact]
    public void EncodeDecode_RoundTrip_WithXorAndCrc32()
    {
        var options = new ProtocolOptions { ValidateCrc32 = true, Cipher = LcgXorPacketCipher.Instance };
        const uint seed = 0x5A3C91F7u;
        var original = Encoding.UTF8.GetBytes("Pixiu high-performance MMO packet payload!");

        var wireLen = GamePacketEncoder.EncodeSinglePooled(13001, 42, original, seed, options, out var rented);
        try
        {
            // Verify wire payload is actually encrypted (not equal to plaintext)
            Assert.False(rented.AsSpan(ProtocolOptions.HeaderSize, original.Length).SequenceEqual(original));

            var filter = new GamePacketPipelineFilter(options) { Context = new TestCryptoContext(seed) };
            var seq = new ReadOnlySequence<byte>(rented, 0, wireLen);
            var reader = new SequenceReader<byte>(seq);

            using var decoded = filter.Filter(ref reader);
            Assert.NotNull(decoded);
            Assert.Equal((ushort)13001, decoded.ProtoId);
            Assert.Equal(42u, decoded.MessageId);
            Assert.True(decoded.PayloadSpan.SequenceEqual(original));
            Assert.True(reader.End);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    [Fact]
    public void StickyAndFragmentedStream_DecodesAllPacketsCleanly()
    {
        var options = new ProtocolOptions();
        const uint seed = 0x12345678u;

        var frames = new OutboundFrame[]
        {
            new(13001, 1, Encoding.UTF8.GetBytes("first-move")),
            new(13002, 2, ReadOnlyMemory<byte>.Empty), // empty body packet
            new(16001, 3, Encoding.UTF8.GetBytes("third-bag-op-with-longer-payload-data")),
        };

        var totalBytes = GamePacketEncoder.EncodeBatchPooled(frames, seed, options, out var batchBuf);
        try
        {
            // Feed sticky buffer in tiny 5-byte chunks to simulate extreme TCP fragmentation
            var filter = new GamePacketPipelineFilter(options) { Context = new TestCryptoContext(seed) };
            var acc = new MemoryStream();
            var decodedList = new List<(ushort Proto, uint MsgId, byte[] Payload)>();

            for (var i = 0; i < totalBytes; i += 5)
            {
                var chunkLen = Math.Min(5, totalBytes - i);
                acc.Write(batchBuf, i, chunkLen);

                var snapshot = acc.ToArray();
                var seq = new ReadOnlySequence<byte>(snapshot);
                var reader = new SequenceReader<byte>(seq);

                while (!reader.End)
                {
                    var before = reader.Position;
                    using var pkt = filter.Filter(ref reader);
                    if (pkt is null)
                    {
                        if (reader.Position.Equals(before)) break;
                        continue;
                    }

                    decodedList.Add((pkt.ProtoId, pkt.MessageId, pkt.CopyPayloadToArray()));
                }

                var consumed = (int)reader.Consumed;
                if (consumed > 0)
                {
                    var rem = snapshot.Length - consumed;
                    acc.SetLength(0);
                    if (rem > 0) acc.Write(snapshot, consumed, rem);
                }
            }

            Assert.Equal(3, decodedList.Count);
            Assert.Equal((ushort)13001, decodedList[0].Proto);
            Assert.Equal("first-move", Encoding.UTF8.GetString(decodedList[0].Payload));
            Assert.Equal((ushort)13002, decodedList[1].Proto);
            Assert.Empty(decodedList[1].Payload);
            Assert.Equal((ushort)16001, decodedList[2].Proto);
            Assert.Equal("third-bag-op-with-longer-payload-data", Encoding.UTF8.GetString(decodedList[2].Payload));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(batchBuf);
        }
    }

    [Fact]
    public void TamperedPayload_TriggersCrcMismatchAndDropsSafely()
    {
        var options = new ProtocolOptions { ValidateCrc32 = true };
        var crcErrors = 0;
        var filter = new GamePacketPipelineFilter(options, (_, _, _, _) => crcErrors++);

        var p1 = TestWireHelper.EncodePacket(13001, 1, "tamper-me"u8, 0, options);
        p1[^1] ^= 0xFF; // flip last byte -> CRC mismatch
        var p2 = TestWireHelper.EncodePacket(13002, 2, "valid-next"u8, 0, options);

        var combined = new byte[p1.Length + p2.Length];
        p1.CopyTo(combined, 0);
        p2.CopyTo(combined, p1.Length);

        var seq = new ReadOnlySequence<byte>(combined);
        var reader = new SequenceReader<byte>(seq);

        var first = filter.Filter(ref reader);
        Assert.Null(first);
        Assert.Equal(1, crcErrors);

        using var second = filter.Filter(ref reader);
        Assert.NotNull(second);
        Assert.Equal((ushort)13002, second.ProtoId);
        Assert.Equal("valid-next", Encoding.UTF8.GetString(second.PayloadSpan));
    }

    [Fact]
    public void InvalidProtoIdOrOversizedFrame_ThrowsProtocolViolation()
    {
        var options = new ProtocolOptions { MinProtoId = 100, MaxPackageLength = 64 };
        var filter = new GamePacketPipelineFilter(options);

        // ProtoId = 50 (< 100)
        var badProto = TestWireHelper.EncodePacket(50, 1, "hi"u8, 0, options);
        Assert.Throws<ProtocolViolationException>(() =>
        {
            var r = new SequenceReader<byte>(new ReadOnlySequence<byte>(badProto));
            filter.Filter(ref r);
        });

        // Oversized (> 64 bytes)
        filter.Reset();
        var tooBig = TestWireHelper.EncodePacket(13001, 1, new byte[100], 0, options);
        Assert.Throws<ProtocolViolationException>(() =>
        {
            var r = new SequenceReader<byte>(new ReadOnlySequence<byte>(tooBig));
            filter.Filter(ref r);
        });
    }

    [Fact]
    public void DualPlaneRouteTable_ResolvesAllPlanesAccurately()
    {
        var table = new ProtoRouteTable([new ProtoRouteRule(19999, RoutePlane.BattleRealtime, RequiresAuth: true)]);

        var hb = table.Resolve(GatewayProtoIds.HeartbeatReq);
        Assert.Equal(RoutePlane.GatewayLocal, hb.Plane);
        Assert.False(hb.RequiresAuth);

        var auth = table.Resolve(GatewayProtoIds.AuthReq);
        Assert.Equal(RoutePlane.GatewayLocal, auth.Plane);
        Assert.False(auth.RequiresAuth);

        var battle = table.Resolve(13105);
        Assert.Equal(RoutePlane.BattleRealtime, battle.Plane);
        Assert.True(battle.RequiresAuth);

        var outer = table.Resolve(16001);
        Assert.Equal(RoutePlane.OuterBusiness, outer.Plane);
        Assert.True(outer.RequiresAuth);

        var customOverride = table.Resolve(19999);
        Assert.Equal(RoutePlane.BattleRealtime, customOverride.Plane);
    }
}
