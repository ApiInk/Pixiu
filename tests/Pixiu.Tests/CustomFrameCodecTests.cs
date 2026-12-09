using System.Buffers;
using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using Pixiu.Gateway.Core;
using Pixiu.Protocol;
using Pixiu.Transport;
using Xunit;

namespace Pixiu.Gateway.Tests;

/// <summary>
/// 可插拔外层线协议帧编解码器（<see cref="IPacketFrameCodec"/>）端到端测试：
/// 验证外部业务实现完全不同的 8 字节小端自定义帧头（Magic 0xA55A + BodyLen + ProtoId + MsgId）后，
/// 网关拆包、鉴权、心跳与下行分片合包推送全链路零侵入无缝切换。
/// </summary>
public sealed class CustomFrameCodecTests
{
    /// <summary>
    /// 示例业务自定义 8 字节小端帧头编解码器：
    /// <c>[0..2] Magic(0xA55A LE) | [2..4] BodyLen(ushort LE) | [4..6] ProtoId(ushort LE) | [6..8] MsgId(ushort LE) | [8..] Payload</c>
    /// </summary>
    private sealed class Legacy8ByteLittleEndianFrameCodec : IPacketFrameCodec
    {
        public const ushort Magic = 0xA55A;
        public const int HeaderSize = 8;

        public int HeaderOverheadBytes => HeaderSize;

        public IPipelineFilter<PooledPacket> CreateDecoder(
            ProtocolOptions options,
            Action<ushort, uint, uint, uint>? onValidationFailure = null) =>
            new DecoderFilter(options.MaxPackageLength);

        public int GetMaxEncodedLength(int payloadLength, ProtocolOptions options, ReadOnlySpan<byte> sessionKey = default) =>
            HeaderSize + payloadLength;

        public int EncodeToSpan(
            Span<byte> destination,
            ushort protoId,
            uint messageId,
            ReadOnlySpan<byte> payload,
            uint sessionSeed,
            ProtocolOptions options,
            ReadOnlySpan<byte> sessionKey = default)
        {
            var total = HeaderSize + payload.Length;
            BinaryPrimitives.WriteUInt16LittleEndian(destination[0..2], Magic);
            BinaryPrimitives.WriteUInt16LittleEndian(destination[2..4], (ushort)payload.Length);
            BinaryPrimitives.WriteUInt16LittleEndian(destination[4..6], protoId);
            BinaryPrimitives.WriteUInt16LittleEndian(destination[6..8], (ushort)(messageId & 0xFFFF));
            payload.CopyTo(destination.Slice(HeaderSize, payload.Length));
            return total;
        }

        private sealed class DecoderFilter(int maxPackageLength) : FixedHeaderPipelineFilter<PooledPacket>(HeaderSize, maxPackageLength)
        {
            protected override int GetBodyLengthFromHeader(ref ReadOnlySequence<byte> buffer)
            {
                Span<byte> hdr = stackalloc byte[HeaderSize];
                buffer.Slice(0, HeaderSize).CopyTo(hdr);
                var magic = BinaryPrimitives.ReadUInt16LittleEndian(hdr[0..2]);
                if (magic != Magic)
                {
                    throw new Pixiu.Transport.ProtocolViolationException($"Invalid custom magic: 0x{magic:X4}");
                }
                return BinaryPrimitives.ReadUInt16LittleEndian(hdr[2..4]);
            }

            protected override PooledPacket? DecodePackage(ref ReadOnlySequence<byte> buffer)
            {
                Span<byte> hdr = stackalloc byte[HeaderSize];
                buffer.Slice(0, HeaderSize).CopyTo(hdr);
                var bodyLen = BinaryPrimitives.ReadUInt16LittleEndian(hdr[2..4]);
                var protoId = BinaryPrimitives.ReadUInt16LittleEndian(hdr[4..6]);
                var msgId = (uint)BinaryPrimitives.ReadUInt16LittleEndian(hdr[6..8]);

                if (bodyLen == 0) return new PooledPacket(protoId, msgId, null, 0);
                var rented = ArrayPool<byte>.Shared.Rent(bodyLen);
                buffer.Slice(HeaderSize, bodyLen).CopyTo(rented.AsSpan(0, bodyLen));
                return new PooledPacket(protoId, msgId, rented, bodyLen);
            }
        }
    }

    [Fact]
    public async Task Custom8ByteLittleEndianFrameCodec_WorksEndToEndWithGatewayAuthHeartbeatAndCoalescedOutboundPush()
    {
        var customCodec = new Legacy8ByteLittleEndianFrameCodec();
        var options = new GatewayOptions
        {
            AllowInsecureDevAuth = true, GatewayId = "gw-custom-frame",
            Protocol = new ProtocolOptions
            {
                FrameCodec = customCodec,
                ValidateCrc32 = false,
                Cipher = NoOpPacketCipher.Instance,
            },
        };
        options.Transport.Listeners.Add(new ListenEndpointOptions
        {
            Ip = "127.0.0.1",
            Port = 0,
            Protocol = TransportProtocol.Tcp,
        });

        await using var gw = new GatewayServer(options);
        gw.Start();

        var ep = gw.GetBoundEndPoint(TransportProtocol.Tcp)!;
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(ep.Address, ep.Port);
        await using var stream = tcp.GetStream();

        // 1. 客户端按自定义 8 字节小端帧头发送 AuthReq（RoleId = 9001）
        var authPayload = new byte[8];
        BinaryPrimitives.WriteInt64BigEndian(authPayload, 9001);
        var authWire = new byte[8 + authPayload.Length];
        customCodec.EncodeToSpan(authWire, GatewayProtoIds.AuthReq, 1, authPayload, 0, options.Protocol);
        await stream.WriteAsync(authWire);

        // 2. 服务端应自动以自定义 8 字节小端帧头回复 AuthRes
        var (authProto, authMsgId, authResBody) = await ReadCustomFrameAsync(stream);
        Assert.Equal(GatewayProtoIds.AuthRes, authProto);
        Assert.Equal(1u, authMsgId);
        Assert.Equal(1, authResBody[0]);
        Assert.Equal(9001, BinaryPrimitives.ReadInt64BigEndian(authResBody.AsSpan(1, 8)));

        // 3. 发送自定义帧头心跳并校验应答
        var hbWire = new byte[8 + 8];
        customCodec.EncodeToSpan(hbWire, GatewayProtoIds.HeartbeatReq, 2, new byte[8], 0, options.Protocol);
        await stream.WriteAsync(hbWire);
        var (hbProto, hbMsgId, hbBody) = await ReadCustomFrameAsync(stream);
        Assert.Equal(GatewayProtoIds.HeartbeatRes, hbProto);
        Assert.Equal(2u, hbMsgId);
        Assert.Equal(16, hbBody.Length);

        // 4. 通过网关分片下行调度器批量推 5 帧，验证 SendBatchAsync 与 EncodeBatchPooled 自动走自定义 8 字节帧头
        for (var i = 0; i < 5; i++)
        {
            var payload = new byte[] { (byte)(10 + i), (byte)(20 + i) };
            Assert.True(gw.Outbound.TryEnqueue(9001, (ushort)(13100 + i), (uint)(100 + i), payload, OutboundPriority.Critical));
        }

        for (var i = 0; i < 5; i++)
        {
            var (pushProto, pushMsgId, pushBody) = await ReadCustomFrameAsync(stream);
            Assert.Equal((ushort)(13100 + i), pushProto);
            Assert.Equal((uint)(100 + i), pushMsgId);
            Assert.Equal([(byte)(10 + i), (byte)(20 + i)], pushBody);
        }
    }

    private static async Task<(ushort ProtoId, uint MsgId, byte[] Body)> ReadCustomFrameAsync(NetworkStream stream)
    {
        var hdr = new byte[Legacy8ByteLittleEndianFrameCodec.HeaderSize];
        await stream.ReadExactlyAsync(hdr);
        var magic = BinaryPrimitives.ReadUInt16LittleEndian(hdr.AsSpan(0, 2));
        Assert.Equal(Legacy8ByteLittleEndianFrameCodec.Magic, magic);
        var bodyLen = BinaryPrimitives.ReadUInt16LittleEndian(hdr.AsSpan(2, 2));
        var protoId = BinaryPrimitives.ReadUInt16LittleEndian(hdr.AsSpan(4, 2));
        var msgId = (uint)BinaryPrimitives.ReadUInt16LittleEndian(hdr.AsSpan(6, 2));
        var body = new byte[bodyLen];
        if (bodyLen > 0) await stream.ReadExactlyAsync(body);
        return (protoId, msgId, body);
    }
}
