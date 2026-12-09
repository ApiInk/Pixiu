using System.Buffers;
using System.Buffers.Binary;
using System.Text;
using Pixiu.Protocol;
using Pixiu.Protocol.Generated;
using Xunit;

// 验证程序集级 [assembly: PixiuMessage] 绑定外部 Protobuf / 消息类型
[assembly: PixiuMessage(typeof(Pixiu.Gateway.Tests.ExternalStyleChatReq), 16101, RoutePlane.OuterBusiness, requiresAuth: true)]

namespace Pixiu.Gateway.Tests;

/// <summary>
/// 模拟 <c>Google.Protobuf</c> 的静态 <c>MessageParser&lt;T&gt;.ParseFrom(ReadOnlySpan&lt;byte&gt;)</c> 契约。
/// </summary>
public sealed class FakeProtoParser<T>(Func<ReadOnlySpan<byte>, T> parse)
{
    public T ParseFrom(ReadOnlySpan<byte> data) => parse(data);
}

/// <summary>
/// 模拟 <c>protoc</c> 生成的 Protobuf <c>partial</c> 类（通过特性绑定至战斗平面 13101）。
/// </summary>
[PixiuMessage(13101, RoutePlane.BattleRealtime, requiresAuth: true)]
public sealed partial class ProtoStyleMoveReq
{
    public int GridX { get; init; }
    public int GridY { get; init; }

    public static FakeProtoParser<ProtoStyleMoveReq> Parser { get; } = new(span =>
        new ProtoStyleMoveReq
        {
            GridX = BinaryPrimitives.ReadInt32BigEndian(span[0..4]),
            GridY = BinaryPrimitives.ReadInt32BigEndian(span[4..8]),
        });
}

/// <summary>
/// 采用静态 <c>Decode(ReadOnlySpan&lt;byte&gt;)</c> 零分配解码的轻量二进制结构体消息。
/// </summary>
[PixiuMessage(13102, RoutePlane.BattleRealtime, requiresAuth: true)]
public readonly record struct StaticDecodeSkillReq(int SkillId, long TargetId)
{
    public static StaticDecodeSkillReq Decode(ReadOnlySpan<byte> span) =>
        new(BinaryPrimitives.ReadInt32BigEndian(span[0..4]), BinaryPrimitives.ReadInt64BigEndian(span[4..12]));
}

/// <summary>
/// 模拟外部程序集消息（自身不贴特性，通过程序集级 <c>[assembly: PixiuMessage]</c> 绑定 16101，且使用静态 <c>Codec</c> 解码）。
/// </summary>
public sealed class ExternalStyleChatReq
{
    public required string Text { get; init; }

    private sealed class ChatCodec : IBinaryMessageCodec<ExternalStyleChatReq>
    {
        public ExternalStyleChatReq Decode(ReadOnlySpan<byte> payload) =>
            new() { Text = Encoding.UTF8.GetString(payload) };

        public int Encode(Span<byte> destination, in ExternalStyleChatReq message) =>
            Encoding.UTF8.GetBytes(message.Text, destination);
    }

    public static IBinaryMessageCodec<ExternalStyleChatReq> Codec { get; } = new ChatCodec();
}

public sealed class GeneratedTestContext
{
    public int LastGridX;
    public int LastGridY;
    public int LastSkillId;
    public long LastTargetId;
    public uint LastMessageId;
    public string LastChat = string.Empty;
    public int RawPingBytes;
}

/// <summary>
/// 演示零手写注册的协议处理器类：涵盖 Protobuf Parser、静态 Decode、静态 Codec、原始包与 Task/ValueTask 返回类型。
/// </summary>
public sealed class SampleGeneratedHandlers
{
    // 省略协议号：由源生成器自动从 ProtoStyleMoveReq 上的 [PixiuMessage(13101)] 推导！
    [PixiuHandler]
    public ValueTask OnMove(GeneratedTestContext ctx, ProtoStyleMoveReq req)
    {
        ctx.LastGridX = req.GridX;
        ctx.LastGridY = req.GridY;
        return ValueTask.CompletedTask;
    }

    // 省略协议号 + 透传 uint msgId + 返回 Task（自动包装为 ValueTask）
    [PixiuHandler]
    public Task OnCastSkill(GeneratedTestContext ctx, uint msgId, StaticDecodeSkillReq req)
    {
        ctx.LastMessageId = msgId;
        ctx.LastSkillId = req.SkillId;
        ctx.LastTargetId = req.TargetId;
        return Task.CompletedTask;
    }

    // 省略协议号：由程序集级 [assembly: PixiuMessage(typeof(ExternalStyleChatReq), 16101)] 自动推导！
    [PixiuHandler]
    public ValueTask OnChat(GeneratedTestContext ctx, ExternalStyleChatReq req)
    {
        ctx.LastChat = req.Text;
        return ValueTask.CompletedTask;
    }

    // 显式协议号的零拷贝原始 PooledPacket 处理器
    [PixiuHandler(1050)]
    public ValueTask OnRawPing(GeneratedTestContext ctx, PooledPacket pkt)
    {
        ctx.RawPingBytes = pkt.PayloadLength;
        return ValueTask.CompletedTask;
    }
}

/// <summary>
/// <c>Pixiu.Generators</c> Roslyn 增量源生成器端到端验证测试。
/// </summary>
public sealed class SourceGeneratorTests
{
    private static PooledPacket MakePacket(ushort protoId, uint msgId, ReadOnlySpan<byte> payload)
    {
        var buf = ArrayPool<byte>.Shared.Rent(payload.Length);
        payload.CopyTo(buf);
        return new PooledPacket(protoId, msgId, buf, payload.Length);
    }

    [Fact]
    public async Task SourceGenerator_EmitsProtocolRegistry_RouteTable_AndZeroReflectionHandlers()
    {
        // 1. 验证编译期自动生成的 Type <-> ProtoId O(1) 映射与路由表
        Assert.True(PixiuGeneratedProtocol.RegisteredMessageCount >= 7);
        Assert.Equal((ushort)13101, PixiuGeneratedProtocol.GetProtoId<ProtoStyleMoveReq>());
        Assert.Equal((ushort)13102, PixiuGeneratedProtocol.GetProtoId<StaticDecodeSkillReq>());
        Assert.Equal((ushort)16101, PixiuGeneratedProtocol.GetProtoId<ExternalStyleChatReq>());
        Assert.False(PixiuGeneratedProtocol.TryGetProtoId<string>(out _));

        Assert.True(PixiuGeneratedProtocol.TryGetMessageType(13101, out var moveType));
        Assert.Equal(typeof(ProtoStyleMoveReq), moveType);

        var routeTable = PixiuGeneratedProtocol.CreateRouteTable();
        var rMove = routeTable.Resolve(13101);
        Assert.Equal(RoutePlane.BattleRealtime, rMove.Plane);
        Assert.True(rMove.RequiresAuth);

        var rChat = routeTable.Resolve(16101);
        Assert.Equal(RoutePlane.OuterBusiness, rChat.Plane);

        // 2. 验证自动生成的一键 RegisterGeneratedHandlers 扩展方法（零反射分发）
        var handlers = new SampleGeneratedHandlers();
        var dispatcher = new StaticMessageDispatcher<GeneratedTestContext>()
            .RegisterGeneratedHandlers(handlers)
            .Freeze();

        Assert.Equal(4, dispatcher.RegisteredCount);
        var ctx = new GeneratedTestContext();

        // 2a. Protobuf Parser.ParseFrom(ReadOnlySpan<byte>) 自动解码
        var movePayload = new byte[8];
        BinaryPrimitives.WriteInt32BigEndian(movePayload.AsSpan(0, 4), 128);
        BinaryPrimitives.WriteInt32BigEndian(movePayload.AsSpan(4, 4), 256);
        using (var pkt = MakePacket(13101, 10, movePayload))
        {
            Assert.True(dispatcher.TryDispatch(ctx, pkt, out var task));
            await task;
        }
        Assert.Equal(128, ctx.LastGridX);
        Assert.Equal(256, ctx.LastGridY);

        // 2b. 静态 Decode(ReadOnlySpan<byte>) + msgId 透传 + Task 自动包装
        var skillPayload = new byte[12];
        BinaryPrimitives.WriteInt32BigEndian(skillPayload.AsSpan(0, 4), 9001);
        BinaryPrimitives.WriteInt64BigEndian(skillPayload.AsSpan(4, 8), 88888L);
        using (var pkt = MakePacket(13102, 77, skillPayload))
        {
            Assert.True(dispatcher.TryDispatch(ctx, pkt, out var task));
            await task;
        }
        Assert.Equal(77u, ctx.LastMessageId);
        Assert.Equal(9001, ctx.LastSkillId);
        Assert.Equal(88888L, ctx.LastTargetId);

        // 2c. 程序集级 [assembly: PixiuMessage] + 静态 Codec.Decode
        var chatBytes = Encoding.UTF8.GetBytes("全服限时活动集结！");
        using (var pkt = MakePacket(16101, 78, chatBytes))
        {
            Assert.True(dispatcher.TryDispatch(ctx, pkt, out var task));
            await task;
        }
        Assert.Equal("全服限时活动集结！", ctx.LastChat);

        // 2d. 零拷贝原始 PooledPacket 处理器 + 零字典纯 switch 直接分发
        using (var pkt = MakePacket(1050, 79, new byte[5]))
        {
            Assert.True(handlers.TryDispatchGenerated(ctx, pkt, out var task));
            await task;
        }
        Assert.Equal(5, ctx.RawPingBytes);
    }
}
