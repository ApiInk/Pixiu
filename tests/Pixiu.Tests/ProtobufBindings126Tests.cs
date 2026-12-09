using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Pixiu.Generators;
using Pixiu.Outer.Abstractions;
using Pixiu.Protobuf.Bindings;
using Pixiu.Protocol;
using Xunit;

namespace Pixiu.Tests;

public sealed class ProtobufBindings126Tests
{
    // ════════════════════════════════════════════════════════════════════════
    //  1. protoc 命名规则与 .proto 源码解析（Custom Option + // @pixiu + 嵌套消息）
    // ════════════════════════════════════════════════════════════════════════

    [Fact]
    public void ProtocCSharpNaming_And_ProtoSourceParser_CustomOptions_Comments_AndNestedTypes()
    {
        Assert.Equal("ShopBuyReq", ProtocCSharpNaming.ToProtocPascalCase("shop_buy_req"));
        Assert.Equal("Vec2DMove", ProtocCSharpNaming.ToProtocPascalCase("vec2d_move"));
        Assert.Equal("CSLoginReq", ProtocCSharpNaming.ToProtocPascalCase("CS_LoginReq"));
        Assert.Equal("MyGame.BattleV2", ProtocCSharpNaming.ResolveCSharpNamespace(null, "my_game.battle_v2"));
        Assert.Equal("Custom.Contracts", ProtocCSharpNaming.ResolveCSharpNamespace("Custom.Contracts", "ignored.pkg"));

        const string protoSrc = """
            syntax = "proto3";
            package game.economy;
            option csharp_namespace = "MyGame.Contracts";
            import "pixiu/options.proto";

            enum CurrencyKind {
              GOLD = 0;
              DIAMOND = 1;
            }

            // 普通未绑定子结构（不生成 [PixiuMessage]）
            message ItemSlot {
              int32 item_id = 1;
              int32 count = 2;
            }

            message shop_buy_req {
              option (pixiu.msg) = { id: 16201, plane: OUTER_BUSINESS, auth: true };
              int32 shop_id = 1;
              ItemSlot slot = 2;
            }

            // @pixiu(16202, OuterBusiness)
            message ShopBuyRes {
              bool ok = 1;
              int64 balance = 2;
            }

            message fast_dash_req {
              option (pixiu.msg_id) = 13201;
              option (pixiu.route_plane) = BATTLE_REALTIME;
              option (pixiu.requires_auth) = true;
              float dir_x = 1;
            }

            message OuterContainer { // @pixiu(id=1088, plane=GatewayLocal, auth=false)
              string header = 1;

              // @pixiu(16203, OuterBusiness, auth=true)
              message nested_reward_push {
                int32 reward_id = 1;
              }
            }
            """;

        var res = ProtobufBindingCompiler.Compile(
            protoFiles: [("economy.proto", protoSrc)],
            descriptorFiles: [],
            manifestFiles: [],
            explicitModuleName: "Contracts");

        Assert.False(res.HasErrors);
        Assert.Equal(5, res.Entries.Count);

        var byId = res.Entries.ToDictionary(static e => e.ProtoId);
        Assert.Equal("MyGame.Contracts.OuterContainer", byId[1088].CSharpFullTypeName);
        Assert.Equal(BindingRoutePlane.GatewayLocal, byId[1088].Plane);
        Assert.False(byId[1088].RequiresAuth);

        Assert.Equal("MyGame.Contracts.FastDashReq", byId[13201].CSharpFullTypeName);
        Assert.Equal(BindingRoutePlane.BattleRealtime, byId[13201].Plane);

        Assert.Equal("MyGame.Contracts.ShopBuyReq", byId[16201].CSharpFullTypeName);
        Assert.Equal("MyGame.Contracts.ShopBuyRes", byId[16202].CSharpFullTypeName);
        Assert.Equal("MyGame.Contracts.OuterContainer.Types.NestedRewardPush", byId[16203].CSharpFullTypeName);

        Assert.Contains("[assembly: global::Pixiu.Protocol.PixiuProtocolModuleAttribute(\"Contracts\")]", res.GeneratedCSharpSource);
        Assert.Contains("[assembly: global::Pixiu.Protocol.PixiuMessageAttribute(typeof(global::MyGame.Contracts.OuterContainer.Types.NestedRewardPush), 16203, global::Pixiu.Protocol.RoutePlane.OuterBusiness, true)]", res.GeneratedCSharpSource);
    }

    // ════════════════════════════════════════════════════════════════════════
    //  2. 二进制 FileDescriptorSet (.desc) 零依赖 TLV 线格式解析与 MapEntry 过滤
    // ════════════════════════════════════════════════════════════════════════

    [Fact]
    public void BinaryFileDescriptorSetParser_CustomExtensions_SourceCodeInfo_AndMapEntrySkip()
    {
        var descBytes = BuildSyntheticFileDescriptorSet();
        var res = ProtobufBindingCompiler.Compile(
            protoFiles: [],
            descriptorFiles: [("protos.desc", descBytes)],
            manifestFiles: []);

        Assert.False(res.HasErrors);
        Assert.Equal(2, res.Entries.Count);

        var e1 = Assert.Single(res.Entries, static x => x.ProtoId == 16301);
        Assert.Equal("Demo.Shop.Proto.ShopOpenReq", e1.CSharpFullTypeName);
        Assert.Equal(BindingRoutePlane.OuterBusiness, e1.Plane);
        Assert.True(e1.RequiresAuth);

        var e2 = Assert.Single(res.Entries, static x => x.ProtoId == 13302);
        Assert.Equal("Demo.Shop.Proto.ArenaEnvelope.Types.SyncTickPush", e2.CSharpFullTypeName);
        Assert.Equal(BindingRoutePlane.BattleRealtime, e2.Plane);
        Assert.False(e2.RequiresAuth);
    }

    // ════════════════════════════════════════════════════════════════════════
    //  3. pixiu.proto.json 零侵入绑定、防漂移校验 (PIXIUPROTO001..004) 与增量写盘
    // ════════════════════════════════════════════════════════════════════════

    [Fact]
    public void ExternalJsonManifest_ZeroInvasion_DriftDetection_AndIncrementalWrite()
    {
        const string cleanClientProto = """
            syntax = "proto3";
            package client.guild;

            message GuildInfoReq { int64 guild_id = 1; }
            message GuildInfoRes { string name = 1; }
            message GuildPacket {
              message MemberEntry { int64 role_id = 1; }
            }
            """;

        const string validManifest = """
            {
              "defaultPlane": "OuterBusiness",
              "defaultAuth": true,
              "moduleName": "GuildProto",
              "messages": {
                "GuildInfoReq": 16401,
                "GuildInfoRes": { "id": 16402, "plane": "OuterBusiness" },
                "GuildPacket.MemberEntry": { "id": 16403, "auth": false }
              }
            }
            """;

        var okRes = ProtobufBindingCompiler.Compile(
            protoFiles: [("guild.proto", cleanClientProto)],
            descriptorFiles: [],
            manifestFiles: [("pixiu.proto.json", validManifest)]);

        Assert.False(okRes.HasErrors);
        Assert.Equal(3, okRes.Entries.Count);
        Assert.Contains("typeof(global::Client.Guild.GuildPacket.Types.MemberEntry), 16403", okRes.GeneratedCSharpSource);

        // (a) 协议漂移检测 PIXIUPROTO003：清单引用了已在 .proto 中删除的 LegacyDeletedReq
        const string driftedManifest = """
            {
              "messages": {
                "GuildInfoReq": 16401,
                "LegacyDeletedReq": 16499
              }
            }
            """;
        var driftRes = ProtobufBindingCompiler.Compile(
            [("guild.proto", cleanClientProto)], [], [("pixiu.proto.json", driftedManifest)]);
        Assert.True(driftRes.HasErrors);
        Assert.Contains(driftRes.Diagnostics, static d => d.Id == "PIXIUPROTO003" && d.IsError);

        // (b) 重复协议号冲突 PIXIUPROTO001
        const string dupManifest = """
            {
              "messages": {
                "GuildInfoReq": 16401,
                "GuildInfoRes": 16401
              }
            }
            """;
        var dupRes = ProtobufBindingCompiler.Compile(
            [("guild.proto", cleanClientProto)], [], [("pixiu.proto.json", dupManifest)]);
        Assert.Contains(dupRes.Diagnostics, static d => d.Id == "PIXIUPROTO001" && d.IsError);

        // (c) 跨包同名短消息歧义检测 PIXIUPROTO004
        const string secondProto = """
            syntax = "proto3";
            package client.arena;
            message GuildInfoReq { int32 arena_id = 1; }
            """;
        var ambigRes = ProtobufBindingCompiler.Compile(
            [("guild.proto", cleanClientProto), ("arena.proto", secondProto)],
            [],
            [("pixiu.proto.json", """{ "messages": { "GuildInfoReq": 16401 } }""")]);
        Assert.Contains(ambigRes.Diagnostics, static d => d.Id == "PIXIUPROTO004" && d.IsError);

        // (d) WriteFileIfChanged 增量落盘防无意义时间戳刷新
        var tempFile = Path.Combine(Path.GetTempPath(), $"pixiu_bind_126_{Guid.NewGuid():N}.g.cs");
        try
        {
            Assert.True(ProtobufBindingCompiler.WriteFileIfChanged(tempFile, okRes.GeneratedCSharpSource));
            Assert.False(ProtobufBindingCompiler.WriteFileIfChanged(tempFile, okRes.GeneratedCSharpSource));
            Assert.True(ProtobufBindingCompiler.WriteFileIfChanged(tempFile, okRes.GeneratedCSharpSource + "// mod"));
        }
        finally
        {
            if (File.Exists(tempFile)) File.Delete(tempFile);
        }
    }

    // ════════════════════════════════════════════════════════════════════════
    //  4. 全链路跨程序集 Roslyn 编译：MyGame.Proto (.proto 绑定) -> MyGame.Outer ([PixiuHandler])
    // ════════════════════════════════════════════════════════════════════════

    [Fact]
    public void EndToEnd_RoslynPipeline_CrossAssemblyProtoBindings_PIXIU001_PIXIU008_AndNoCS0436()
    {
        const string sharedProto = """
            syntax = "proto3";
            package mygame.proto;
            option csharp_namespace = "MyGame.Proto";

            // @pixiu(16501, OuterBusiness)
            message TradeOfferReq { int64 target_role = 1; }

            // @pixiu(16502, OuterBusiness)
            message TradeOfferRes { bool accepted = 1; }

            // @pixiu(13501, BattleRealtime)
            message ArenaStepReq { int32 step = 1; }
            """;

        var bindResult = ProtobufBindingCompiler.Compile(
            protoFiles: [("trade.proto", sharedProto)],
            descriptorFiles: [],
            manifestFiles: []);
        Assert.False(bindResult.HasErrors);

        // 模拟 protoc 为 trade.proto 生成的 C# 消息类（具备 Google.Protobuf 风格 Parser.ParseFrom 与 ToByteArray）
        const string protocGeneratedCSharp = """
            using System;

            namespace Google.Protobuf
            {
                public interface IMessage { }
                public static class MessageExtensions
                {
                    public static byte[] ToByteArray(this IMessage msg) => [1, 2, 3];
                }
            }

            namespace MyGame.Proto
            {
                public sealed class FakeParser<T>(Func<ReadOnlySpan<byte>, T> fn)
                {
                    public T ParseFrom(ReadOnlySpan<byte> span) => fn(span);
                }

                public sealed partial class TradeOfferReq : Google.Protobuf.IMessage
                {
                    public static FakeParser<TradeOfferReq> Parser { get; } = new(_ => new TradeOfferReq());
                }

                public sealed partial class TradeOfferRes : Google.Protobuf.IMessage
                {
                    public static FakeParser<TradeOfferRes> Parser { get; } = new(_ => new TradeOfferRes());
                }

                public sealed partial class ArenaStepReq : Google.Protobuf.IMessage
                {
                    public static FakeParser<ArenaStepReq> Parser { get; } = new(_ => new ArenaStepReq());
                }
            }
            """;

        // (a) 同工程内 .proto 绑定与手写 C# [PixiuMessage] 发生撞号时，复用 PIXIU001 精确拦截！
        const string collidingHandwritten = """
            using Pixiu.Protocol;
            namespace MyGame.Proto;

            [PixiuMessage(16501, RoutePlane.OuterBusiness)]
            public sealed class AccidentalDuplicateHandwrittenMsg
            {
                public byte[] ToBytes() => [];
                public static AccidentalDuplicateHandwrittenMsg Decode(System.ReadOnlySpan<byte> s) => new();
            }
            """;

        var collidingComp = CreateCompilation(
            "MyGame.Proto.Collision",
            [bindResult.GeneratedCSharpSource, protocGeneratedCSharp, collidingHandwritten],
            extraRefs: []);
        CSharpGeneratorDriver.Create(new PixiuProtocolGenerator())
            .RunGeneratorsAndUpdateCompilation(collidingComp, out _, out var collisionDiags);
        Assert.Contains(collisionDiags, static d => d.Id == "PIXIU001" && d.Severity == DiagnosticSeverity.Error);

        // (b) 正常编译独立的 MyGame.Proto.dll 程序集（产出 public PixiuGeneratedProtocol）
        var protoComp = CreateCompilation(
            "MyGame.Proto",
            [bindResult.GeneratedCSharpSource, protocGeneratedCSharp],
            extraRefs: []);
        CSharpGeneratorDriver.Create(new PixiuProtocolGenerator())
            .RunGeneratorsAndUpdateCompilation(protoComp, out var updatedProtoComp, out var protoGenDiags);
        Assert.Empty(protoGenDiags);

        using var peStream = new MemoryStream();
        var emitRes = updatedProtoComp.Emit(peStream);
        Assert.True(emitRes.Success, string.Join("\n", emitRes.Diagnostics));
        var protoAsmRef = MetadataReference.CreateFromImage(peStream.ToArray());

        // (c) 下游 MyGame.Outer 工程引用 MyGame.Proto.dll：
        //     - [PixiuHandler] 不写协议号，跨程序集从 MyGame.Proto 的 [assembly: PixiuMessage] 自动推导 16501 -> 16502！
        //     - 同时定义本工程自己的 [PixiuMessage(19501)]，验证自动重命名为 PixiuGeneratedProtocol_MyGame_Outer 彻底杜绝 CS0436！
        //     - 同时验证跨程序集 PIXIU008（把 MyGame.Proto 中 BattleRealtime 的 ArenaStepReq 绑到 OuterPacketContext 触发告警）！
        const string outerServiceSource = """
            using System.Threading.Tasks;
            using MyGame.Proto;
            using Pixiu.Outer.Abstractions;
            using Pixiu.Protocol;
            using Pixiu.Protocol.Generated;

            namespace MyGame.Outer;

            [PixiuMessage(19501, RoutePlane.OuterBusiness)]
            public sealed class LocalOuterAdminPing
            {
                public byte[] ToBytes() => [9];
                public static LocalOuterAdminPing Decode(System.ReadOnlySpan<byte> s) => new();
            }

            public sealed class TradeOuterHandlers
            {
                [PixiuHandler]
                public ValueTask<TradeOfferRes> OnTradeOffer(OuterPacketContext ctx, TradeOfferReq req) =>
                    ValueTask.FromResult(new TradeOfferRes());

                [PixiuHandler]
                public ValueTask OnMisroutedBattleMsg(OuterPacketContext ctx, ArenaStepReq req) =>
                    ValueTask.CompletedTask;
            }

            public static class RouteComposer
            {
                public static ProtoRouteTable BuildMerged() =>
                    ProtoRouteTable.Merge(
                        throwOnConflict: true,
                        PixiuGeneratedProtocol.CreateRouteTable(),
                        PixiuGeneratedProtocol_MyGame_Outer.CreateRouteTable());
            }
            """;

        var outerComp = CreateCompilation(
            "MyGame.Outer",
            [outerServiceSource],
            extraRefs:
            [
                protoAsmRef,
                MetadataReference.CreateFromFile(typeof(IOuterPacketHandlerRegistry).Assembly.Location),
            ]);

        CSharpGeneratorDriver.Create(new PixiuProtocolGenerator())
            .RunGeneratorsAndUpdateCompilation(outerComp, out var updatedOuterComp, out var outerGenDiags);

        Assert.DoesNotContain(outerGenDiags, static d => d.Severity == DiagnosticSeverity.Error);
        Assert.Contains(outerGenDiags, static d => d.Id == "PIXIU008" && d.Severity == DiagnosticSeverity.Warning);

        var allOuterDiags = updatedOuterComp.GetDiagnostics();
        Assert.DoesNotContain(allOuterDiags, static d => d.Severity == DiagnosticSeverity.Error);
        Assert.DoesNotContain(allOuterDiags, static d => d.Id == "CS0436");
    }

    private static CSharpCompilation CreateCompilation(
        string assemblyName,
        IReadOnlyList<string> sources,
        IReadOnlyList<MetadataReference> extraRefs)
    {
        var trustedAssemblies = ((string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") ?? string.Empty)
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);

        var refs = new List<MetadataReference>();
        foreach (var asmPath in trustedAssemblies)
        {
            var fileName = Path.GetFileName(asmPath);
            if (fileName.StartsWith("System.", StringComparison.Ordinal) ||
                fileName is "mscorlib.dll" or "netstandard.dll")
            {
                refs.Add(MetadataReference.CreateFromFile(asmPath));
            }
        }

        refs.Add(MetadataReference.CreateFromFile(typeof(PixiuMessageAttribute).Assembly.Location));
        refs.AddRange(extraRefs);

        return CSharpCompilation.Create(
            assemblyName: assemblyName,
            syntaxTrees: sources.Select(static s => CSharpSyntaxTree.ParseText(s)).ToArray(),
            references: refs,
            options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
    }

    // 构造符合 google.protobuf.FileDescriptorSet 标准 TLV 二进制编码的测试字节流
    private static byte[] BuildSyntheticFileDescriptorSet()
    {
        // 1. Message 0: ShopOpenReq with MessageOptions extension 51800 { id=16301, plane=3, auth=1 }
        var pixiuMsgOpt = Concat(
            TagVarint(1, 16301),
            TagVarint(2, 3),
            TagVarint(3, 1));
        var msg0Opts = TagBytes(51800, pixiuMsgOpt);
        var msg0 = Concat(
            TagString(1, "ShopOpenReq"),
            TagBytes(7, msg0Opts));

        // 2. Message 1: ArenaEnvelope with nested[0] = SyncTickPush (via SourceCodeInfo @pixiu) & nested[1] = SyntheticMapEntry (map_entry=true)
        var nestedSync = TagString(1, "SyncTickPush");
        var nestedMapEntry = Concat(
            TagString(1, "TagsEntry"),
            TagBytes(7, TagVarint(7, 1))); // MessageOptions.map_entry = 7
        var msg1 = Concat(
            TagString(1, "ArenaEnvelope"),
            TagBytes(3, nestedSync),
            TagBytes(3, nestedMapEntry));

        // 3. FileOptions: csharp_namespace (field 37) = "Demo.Shop.Proto"
        var fileOpts = TagString(37, "Demo.Shop.Proto");

        // 4. SourceCodeInfo: Location for path [4, 1, 3, 0] (top message 1 -> nested_type 0) with leading_comments
        var packedPath = Concat(RawVarint(4), RawVarint(1), RawVarint(3), RawVarint(0));
        var packedSpan = Concat(RawVarint(24), RawVarint(2), RawVarint(30));
        var location = Concat(
            TagBytes(1, packedPath),
            TagBytes(2, packedSpan),
            TagString(3, " @pixiu(13302, BattleRealtime, auth=false) "));
        var sourceCodeInfo = TagBytes(1, location);

        var fileDesc = Concat(
            TagString(1, "shop.proto"),
            TagString(2, "demo.shop"),
            TagBytes(4, msg0),
            TagBytes(4, msg1),
            TagBytes(8, fileOpts),
            TagBytes(9, sourceCodeInfo));

        return TagBytes(1, fileDesc);
    }

    private static byte[] TagString(uint fieldNumber, string text) =>
        TagBytes(fieldNumber, Encoding.UTF8.GetBytes(text));

    private static byte[] TagBytes(uint fieldNumber, byte[] payload) =>
        Concat(RawVarint(((ulong)fieldNumber << 3) | 2UL), RawVarint((ulong)payload.Length), payload);

    private static byte[] TagVarint(uint fieldNumber, ulong value) =>
        Concat(RawVarint(((ulong)fieldNumber << 3) | 0UL), RawVarint(value));

    private static byte[] RawVarint(ulong value)
    {
        var list = new List<byte>(10);
        do
        {
            var b = (byte)(value & 0x7F);
            value >>= 7;
            if (value != 0) b |= 0x80;
            list.Add(b);
        } while (value != 0);
        return [.. list];
    }

    private static byte[] Concat(params byte[][] arrays)
    {
        var total = arrays.Sum(static a => a.Length);
        var res = new byte[total];
        var offset = 0;
        foreach (var a in arrays)
        {
            Buffer.BlockCopy(a, 0, res, offset, a.Length);
            offset += a.Length;
        }
        return res;
    }
}
