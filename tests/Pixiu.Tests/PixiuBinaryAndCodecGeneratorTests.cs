using System.Buffers;
using System.Buffers.Binary;
using Pixiu.Protocol;
using Pixiu.Protocol.Generated;
using Xunit;

// 轻量桩类型：在不向测试工程引入第三方 NuGet 的前提下，验证 Pixiu.Generators 对 MemoryPack 与 MessagePack 的编译期自动识别与代码生成
namespace MemoryPack
{
    [AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct)]
    internal sealed class MemoryPackableAttribute : Attribute { }

    internal static class MemoryPackSerializer
    {
        public static byte[] Serialize<T>(in T value)
        {
            if (value is Pixiu.Tests.SampleMemoryPackPacket p)
            {
                var buf = new byte[8];
                BinaryPrimitives.WriteInt32BigEndian(buf.AsSpan(0, 4), p.ItemId);
                BinaryPrimitives.WriteInt32BigEndian(buf.AsSpan(4, 4), p.Count);
                return buf;
            }
            return [];
        }

        public static T Deserialize<T>(ReadOnlySpan<byte> buffer) where T : new()
        {
            if (typeof(T) == typeof(Pixiu.Tests.SampleMemoryPackPacket))
            {
                var p = new Pixiu.Tests.SampleMemoryPackPacket
                {
                    ItemId = BinaryPrimitives.ReadInt32BigEndian(buffer.Slice(0, 4)),
                    Count = BinaryPrimitives.ReadInt32BigEndian(buffer.Slice(4, 4)),
                };
                return (T)(object)p;
            }
            return new T();
        }
    }
}

namespace MessagePack
{
    [AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct)]
    internal sealed class MessagePackObjectAttribute : Attribute { }

    internal static class MessagePackSerializer
    {
        public static byte[] Serialize<T>(T value)
        {
            if (value is Pixiu.Tests.SampleMessagePackPacket p)
            {
                var buf = new byte[8];
                BinaryPrimitives.WriteInt64BigEndian(buf.AsSpan(0, 8), p.GuildId);
                return buf;
            }
            return [];
        }

        public static T Deserialize<T>(ReadOnlyMemory<byte> buffer) where T : new()
        {
            if (typeof(T) == typeof(Pixiu.Tests.SampleMessagePackPacket))
            {
                var p = new Pixiu.Tests.SampleMessagePackPacket
                {
                    GuildId = BinaryPrimitives.ReadInt64BigEndian(buffer.Span.Slice(0, 8)),
                };
                return (T)(object)p;
            }
            return new T();
        }
    }
}

namespace Pixiu.Tests
{
    public enum DemoSkillElement : byte
    {
        Physical = 0,
        Fire = 1,
        Ice = 2,
    }

    [PixiuBinary]
    public partial struct DemoVec2
    {
        public float X;
        public float Y;
    }

    [PixiuBinary]
    [PixiuMessage(13901, RoutePlane.BattleRealtime)]
    public partial struct FastBattleMoveReq
    {
        public long RoleId;
        public DemoVec2 Pos;
        public float Heading;
        public DemoSkillElement Element;
        public bool IsSprinting;

        [PixiuIgnore]
        public int TransientCache;
    }

    [PixiuBinary]
    [PixiuMessage(16901, RoutePlane.OuterBusiness)]
    public partial class ComplexGuildMailPush
    {
        public long MailId { get; set; }
        public string Title { get; set; } = string.Empty;
        public byte[] RawAttach { get; set; } = [];
        public int[] RewardIds { get; set; } = [];
        public List<DemoVec2> Waypoints { get; set; } = [];
    }

    [MemoryPack.MemoryPackable]
    [PixiuMessage(16902, RoutePlane.OuterBusiness)]
    public sealed class SampleMemoryPackPacket
    {
        public int ItemId { get; set; }
        public int Count { get; set; }
    }

    [MessagePack.MessagePackObject]
    [PixiuMessage(16903, RoutePlane.OuterBusiness)]
    public sealed class SampleMessagePackPacket
    {
        public long GuildId { get; set; }
    }

    public sealed class MultiCodecHandlerContext
    {
        public FastBattleMoveReq LastMove;
        public int LastMemPackItemId;
        public int LastMemPackCount;
        public long LastMsgPackGuildId;
    }

    public sealed class MultiCodecGeneratedHandlers
    {
        [PixiuHandler]
        public ValueTask OnFastMove(MultiCodecHandlerContext ctx, FastBattleMoveReq req)
        {
            ctx.LastMove = req;
            return ValueTask.CompletedTask;
        }

        [PixiuHandler]
        public ValueTask OnMemoryPackBuy(MultiCodecHandlerContext ctx, SampleMemoryPackPacket req)
        {
            ctx.LastMemPackItemId = req.ItemId;
            ctx.LastMemPackCount = req.Count;
            return ValueTask.CompletedTask;
        }

        [PixiuHandler]
        public ValueTask OnMessagePackGuild(MultiCodecHandlerContext ctx, SampleMessagePackPacket req)
        {
            ctx.LastMsgPackGuildId = req.GuildId;
            return ValueTask.CompletedTask;
        }
    }

    public sealed class PixiuBinaryAndCodecGeneratorTests
    {
        [Fact]
        public void PixiuBinary_PureStruct_ZeroGcSpanRoundTrip_AndComplexCollections()
        {
            var move = new FastBattleMoveReq
            {
                RoleId = 9988776655L,
                Pos = new DemoVec2 { X = 123.5f, Y = -456.25f },
                Heading = 1.57f,
                Element = DemoSkillElement.Fire,
                IsSprinting = true,
                TransientCache = 42,
            };

            Span<byte> stackBuf = stackalloc byte[64];
            var expectedSize = move.GetEncodedSize();
            Assert.Equal(8 + 8 + 4 + 1 + 1, expectedSize);

            // 热身一次后验证纯结构体编解码严格 0 B 堆分配
            var written = move.Encode(stackBuf);
            Assert.Equal(expectedSize, written);
            var decoded = FastBattleMoveReq.Decode(stackBuf[..written]);
            Assert.Equal(move.RoleId, decoded.RoleId);
            Assert.Equal(move.Pos.X, decoded.Pos.X);
            Assert.Equal(move.Pos.Y, decoded.Pos.Y);
            Assert.Equal(move.Heading, decoded.Heading);
            Assert.Equal(DemoSkillElement.Fire, decoded.Element);
            Assert.True(decoded.IsSprinting);
            Assert.Equal(0, decoded.TransientCache); // [PixiuIgnore] 未被序列化

            var allocBefore = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < 1000; i++)
            {
                var n = move.Encode(stackBuf);
                var d = FastBattleMoveReq.Decode(stackBuf[..n]);
                if (d.RoleId == 0) throw new InvalidOperationException();
            }
            var allocAfter = GC.GetAllocatedBytesForCurrentThread();
            Assert.Equal(0, allocAfter - allocBefore);

            // 复杂类（string + byte[] + int[] + List<NestedStruct>）往返验证
            var mail = new ComplexGuildMailPush
            {
                MailId = 777001,
                Title = "赛季巅峰活动奖励",
                RawAttach = [1, 2, 3, 4],
                RewardIds = [1001, 2002, 3003],
                Waypoints = [new DemoVec2 { X = 10f, Y = 20f }, new DemoVec2 { X = 30f, Y = 40f }],
            };

            var bytes = mail.ToBytes();
            var decodedMail = ComplexGuildMailPush.Decode(bytes);
            Assert.Equal(mail.MailId, decodedMail.MailId);
            Assert.Equal(mail.Title, decodedMail.Title);
            Assert.Equal(mail.RawAttach, decodedMail.RawAttach);
            Assert.Equal(mail.RewardIds, decodedMail.RewardIds);
            Assert.Equal(2, decodedMail.Waypoints.Count);
            Assert.Equal(30f, decodedMail.Waypoints[1].X);
            Assert.Equal(40f, decodedMail.Waypoints[1].Y);
        }

        [Fact]
        public async Task PixiuProtocolGenerator_AutoDispatches_PixiuBinary_MemoryPack_AndMessagePack()
        {
            var handlers = new MultiCodecGeneratedHandlers();
            var dispatcher = new StaticMessageDispatcher<MultiCodecHandlerContext>()
                .RegisterGeneratedHandlers(handlers)
                .Freeze();

            var ctx = new MultiCodecHandlerContext();

            // 1. [PixiuBinary] 自动绑定分发
            var moveBytes = new FastBattleMoveReq
            {
                RoleId = 555,
                Pos = new DemoVec2 { X = 7.5f, Y = 8.5f },
                Heading = 0.5f,
                Element = DemoSkillElement.Ice,
                IsSprinting = true,
            }.ToBytes();
            using (var pkt1 = MakePooled(13901, 1, moveBytes))
            {
                Assert.True(dispatcher.TryDispatch(ctx, pkt1, out var task1));
                await task1;
            }
            Assert.Equal(555, ctx.LastMove.RoleId);
            Assert.Equal(DemoSkillElement.Ice, ctx.LastMove.Element);

            // 2. [MemoryPackable] 自动识别分发
            var mpBuf = new byte[8];
            BinaryPrimitives.WriteInt32BigEndian(mpBuf.AsSpan(0, 4), 30001);
            BinaryPrimitives.WriteInt32BigEndian(mpBuf.AsSpan(4, 4), 99);
            using (var pkt2 = MakePooled(16902, 2, mpBuf))
            {
                Assert.True(dispatcher.TryDispatch(ctx, pkt2, out var task2));
                await task2;
            }
            Assert.Equal(30001, ctx.LastMemPackItemId);
            Assert.Equal(99, ctx.LastMemPackCount);

            // 3. [MessagePackObject] 自动识别分发
            var msgpBuf = new byte[8];
            BinaryPrimitives.WriteInt64BigEndian(msgpBuf.AsSpan(0, 8), 888999);
            using (var pkt3 = MakePooled(16903, 3, msgpBuf))
            {
                Assert.True(dispatcher.TryDispatch(ctx, pkt3, out var task3));
                await task3;
            }
            Assert.Equal(888999, ctx.LastMsgPackGuildId);
        }

        private static PooledPacket MakePooled(ushort protoId, uint msgId, byte[] payload)
        {
            var rented = ArrayPool<byte>.Shared.Rent(payload.Length);
            payload.CopyTo(rented, 0);
            return new PooledPacket(protoId, msgId, rented, payload.Length);
        }
    }
}
