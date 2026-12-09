using System.Buffers.Binary;
using System.IO;
using System.Reflection;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Pixiu.Generators;
using Pixiu.Protobuf.Bindings;
using Pixiu.Protocol;
using Xunit;

namespace Pixiu.Tests.Generators;

public enum FuzzRankEnum : short
{
    Unranked = -1,
    Bronze = 0,
    Diamond = 100,
    Grandmaster = short.MaxValue,
}

[PixiuBinary]
public partial struct BigZeroWireStruct
{
    [PixiuIgnore]
    public long IgnoredA;

    [PixiuIgnore]
    public long IgnoredB;

    [PixiuIgnore]
    public long IgnoredC;

    [PixiuIgnore]
    public long IgnoredD;
}

[PixiuBinary]
public partial struct ZeroWireCarrierPacket
{
    public BigZeroWireStruct[] Items { get; set; }
}

[PixiuBinary]
public partial class RecursiveBinaryTreeNode
{
    public int Value { get; set; }
    public RecursiveBinaryTreeNode? Left { get; set; }
    public RecursiveBinaryTreeNode? Right { get; set; }
    public List<RecursiveBinaryTreeNode?> ExtraChildren { get; set; } = [];
}

/// <summary>
/// 故意使用与生成器内部局部变量/参数同名的字段名（size / offset / source / destination / depth），
/// 验证生成的编解码代码不存在任何标识符遮蔽或编译冲突。
/// </summary>
[PixiuBinary]
public partial record struct IdentifierCollisionSubStruct
{
    public int size { get; set; }
    public int offset { get; set; }
    public float depth { get; set; }
}

[PixiuBinary]
public partial class AllTypesFuzzPacket
{
    public bool Flag { get; set; }
    public byte U8 { get; set; }
    public sbyte I8 { get; set; }
    public short I16 { get; set; }
    public ushort U16 { get; set; }
    public int I32 { get; set; }
    public uint U32 { get; set; }
    public long I64 { get; set; }
    public ulong U64 { get; set; }
    public float F32 { get; set; }
    public double F64 { get; set; }
    public FuzzRankEnum Rank { get; set; }
    public string source { get; set; } = string.Empty;
    public byte[] destination { get; set; } = [];
    public IdentifierCollisionSubStruct NestedVal { get; set; }
    public RecursiveBinaryTreeNode? OptionalTree { get; set; }
    public long[] LongArray { get; set; } = [];
    public FuzzRankEnum[] EnumArray { get; set; } = [];
    public List<string> Tags { get; set; } = [];
    public List<IdentifierCollisionSubStruct> SubList { get; set; } = [];
}

public sealed class GeneratorHardeningAndFuzzTests
{
    [Fact]
    public void PixiuBinary_Forged65535Count_RejectsBeforeAllocation_ZeroLohAmplification()
    {
        // 构造仅 2~4 字节但谎称元素个数 = 65535 (0xFFFF) 的恶意载荷
        // ComplexGuildMailPush 顺序: MailId(8B) + Title(2B=0) + RawAttach(2B=0) + RewardIds(2B=0xFFFF)
        var forgedIntArrayPayload = new byte[8 + 2 + 2 + 2];
        BinaryPrimitives.WriteUInt16BigEndian(forgedIntArrayPayload.AsSpan(12, 2), ushort.MaxValue);

        // 预热一次异常路径以避免首次 JIT/异常元数据干扰线程分配计数
        Assert.Throws<InvalidDataException>(() => ComplexGuildMailPush.Decode(forgedIntArrayPayload));

        var before = GC.GetAllocatedBytesForCurrentThread();
        Assert.Throws<InvalidDataException>(() => ComplexGuildMailPush.Decode(forgedIntArrayPayload));
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // 若未做前置剩余字节校验，new int[65535] 仅单个数组即分配 > 262,144 B (直入 LOH 大对象堆)；
        // 加固后仅分配异常对象本身 (< 4 KB)
        Assert.True(allocated < 4096, $"Expected < 4KB allocation on forged 65535 array header, actual: {allocated} B");

        // 验证 0 线格式字节结构体数组（全字段 [PixiuIgnore]）同样无法通过 2 字节 [0xFF, 0xFF] 放大出 2MB LOH 数组
        var forgedZeroWire = new byte[] { 0xFF, 0xFF };
        Assert.Throws<InvalidDataException>(() => ZeroWireCarrierPacket.Decode(forgedZeroWire));
        var beforeZeroWire = GC.GetAllocatedBytesForCurrentThread();
        Assert.Throws<InvalidDataException>(() => ZeroWireCarrierPacket.Decode(forgedZeroWire));
        var allocZeroWire = GC.GetAllocatedBytesForCurrentThread() - beforeZeroWire;
        Assert.True(allocZeroWire < 4096, $"Expected < 4KB allocation on forged zero-wire struct array, actual: {allocZeroWire} B");
    }

    [Fact]
    public void PixiuBinary_LengthExceeding65535_ThrowsInvalidDataException_NeverSilentlyTruncates()
    {
        var hugeBuf = new byte[128 * 1024];

        // 1. > 65535 UTF-8 字符串
        var overString = new ComplexGuildMailPush { Title = new string('A', 70_000) };
        Assert.Throws<InvalidDataException>(() => overString.GetEncodedSize());
        Assert.Throws<InvalidDataException>(() => overString.Encode(hugeBuf));

        // 2. > 65535 byte[]
        var overBytes = new ComplexGuildMailPush { RawAttach = new byte[70_000] };
        Assert.Throws<InvalidDataException>(() => overBytes.GetEncodedSize());
        Assert.Throws<InvalidDataException>(() => overBytes.Encode(hugeBuf));

        // 3. > 65535 T[]
        var overArray = new ComplexGuildMailPush { RewardIds = new int[70_000] };
        Assert.Throws<InvalidDataException>(() => overArray.GetEncodedSize());
        Assert.Throws<InvalidDataException>(() => overArray.Encode(hugeBuf));

        // 4. > 65535 List<T>
        var list = new List<DemoVec2>(66_000);
        for (var i = 0; i < 66_000; i++) list.Add(default);
        var overList = new ComplexGuildMailPush { Waypoints = list };
        Assert.Throws<InvalidDataException>(() => overList.GetEncodedSize());
        Assert.Throws<InvalidDataException>(() => overList.Encode(hugeBuf));
    }

    [Fact]
    public void PixiuBinary_RecursiveClassTree_RoundTripsNullAndBoundedDepth_RejectsOver32AndCycles()
    {
        // 1. 正常含 null 节点的树往返（验证不会触发旧版 ?? new T() 无限递归）
        var tree = new RecursiveBinaryTreeNode
        {
            Value = 10,
            Left = new RecursiveBinaryTreeNode { Value = 20, Left = null, Right = null },
            Right = null,
            ExtraChildren = [null, new RecursiveBinaryTreeNode { Value = 30 }],
        };

        var encoded = tree.ToBytes();
        var decoded = RecursiveBinaryTreeNode.Decode(encoded);
        Assert.Equal(10, decoded.Value);
        Assert.NotNull(decoded.Left);
        Assert.Equal(20, decoded.Left!.Value);
        Assert.Null(decoded.Left.Left);
        Assert.Null(decoded.Right);
        Assert.Equal(2, decoded.ExtraChildren.Count);
        Assert.Null(decoded.ExtraChildren[0]);
        Assert.Equal(30, decoded.ExtraChildren[1]!.Value);

        // 2. 环形引用对象图在 GetEncodedSize / Encode 时必须受 MaxDecodeDepth=32 拦截，绝不触发 StackOverflowException
        var cyclic = new RecursiveBinaryTreeNode { Value = 1 };
        cyclic.Left = cyclic;
        Assert.Throws<InvalidDataException>(() => cyclic.GetEncodedSize());
        var scratch = new byte[4096];
        Assert.Throws<InvalidDataException>(() => cyclic.Encode(scratch));

        // 3. 构造 40 层深度的恶意二进制载荷（每层: Value(4B) + LeftPresent=1(1B) ...），验证 Decode 在 > 32 层时抛出 InvalidDataException
        using var ms = new MemoryStream();
        for (var d = 0; d < 40; d++)
        {
            ms.Write([0, 0, 0, (byte)d]); // Value: int32
            ms.WriteByte(1);              // Left: present!
        }
        var deepMaliciousBytes = ms.ToArray();
        Assert.Throws<InvalidDataException>(() => RecursiveBinaryTreeNode.Decode(deepMaliciousBytes));
    }

    [Fact]
    public void PixiuBinary_PropertyBasedRoundTrip_1000RandomMessages_And2000FuzzedByteStreams()
    {
        var rng = new Random(20261300);

        // Part A: 1,000 次全类型随机属性往返测试（覆盖极端边界数值、Unicode/Emoji、空集合、嵌套结构与可空树）
        for (var iter = 0; iter < 1000; iter++)
        {
            var original = GenerateRandomPacket(rng, maxTreeDepth: 4);
            var expectedLen = original.GetEncodedSize();
            var wire = original.ToBytes();
            Assert.Equal(expectedLen, wire.Length);

            var roundTripped = AllTypesFuzzPacket.Decode(wire);
            AssertPacketsEqual(original, roundTripped);

            // Part B: 对合法包抽样执行全前缀截断，验证任意截断位置均一致抛出 InvalidDataException（绝无 IndexOutOfRange / ArgumentOutOfRange）
            if (iter < 40)
            {
                var step = Math.Max(1, wire.Length / 25);
                for (var cut = 0; cut < wire.Length; cut += step)
                {
                    var truncated = wire.AsSpan(0, cut).ToArray();
                    Assert.Throws<InvalidDataException>(() => AllTypesFuzzPacket.Decode(truncated));
                }
            }
        }

        // Part C: 2,000 次纯随机噪声与位翻转畸形字节流 Fuzz（严禁抛出除 InvalidDataException 以外的任何未预期异常）
        for (var fuzz = 0; fuzz < 2000; fuzz++)
        {
            var len = rng.Next(0, 257);
            var garbage = new byte[len];
            rng.NextBytes(garbage);

            try
            {
                _ = AllTypesFuzzPacket.Decode(garbage);
            }
            catch (InvalidDataException)
            {
                // 预期的安全拒绝异常
            }
        }
    }

    [Fact]
    public void SourceGenerators_RandomSchemasAndMalformedInputsFuzz_ZeroUnhandledExceptions()
    {
        var baseRefs = BuildMinimalCompilationReferences();
        var rng = new Random(130099);

        // 1. 随机生成 30 组多消息 + 嵌套二进制结构体 + 强类型处理器 C# Schema，验证生成器 0 异常且产出代码 0 编译错误
        var fieldTypes = new[] { "bool", "byte", "sbyte", "short", "ushort", "int", "uint", "long", "ulong", "float", "double", "string", "byte[]", "int[]", "List<int>", "List<string>" };
        for (var s = 0; s < 30; s++)
        {
            var sb = new StringBuilder();
            sb.AppendLine("#nullable enable");
            sb.AppendLine("using System;");
            sb.AppendLine("using System.Collections.Generic;");
            sb.AppendLine("using System.Threading.Tasks;");
            sb.AppendLine("using Pixiu.Protocol;");
            sb.AppendLine("namespace FuzzGeneratedSchema;");
            sb.AppendLine("public sealed class FuzzCtx { public int Calls; }");

            var msgCount = rng.Next(2, 6);
            var baseProto = (ushort)(20000 + s * 20);
            for (var m = 0; m < msgCount; m++)
            {
                var isStruct = rng.Next(2) == 0;
                var kw = isStruct ? "partial struct" : "partial class";
                sb.AppendLine($"[PixiuBinary]");
                sb.AppendLine($"[PixiuMessage({baseProto + m}, RoutePlane.BattleRealtime)]");
                sb.AppendLine($"public {kw} RandMsg_{s}_{m}");
                sb.AppendLine("{");
                var fCount = rng.Next(1, 8);
                for (var f = 0; f < fCount; f++)
                {
                    var ft = fieldTypes[rng.Next(fieldTypes.Length)];
                    var init = !isStruct && ft is "string" ? " = string.Empty;"
                        : !isStruct && (ft.EndsWith("[]", StringComparison.Ordinal) || ft.StartsWith("List<", StringComparison.Ordinal)) ? " = [];"
                        : string.Empty;
                    sb.AppendLine($"    public {ft} Field_{f} {{ get; set; }}{init}");
                }
                sb.AppendLine("}");
            }

            sb.AppendLine("public sealed class RandHandlers");
            sb.AppendLine("{");
            for (var m = 0; m < msgCount; m++)
            {
                sb.AppendLine("    [PixiuHandler]");
                sb.AppendLine($"    public ValueTask OnMsg_{m}(FuzzCtx ctx, RandMsg_{s}_{m} msg) {{ ctx.Calls++; return ValueTask.CompletedTask; }}");
            }
            sb.AppendLine("}");

            var tree = CSharpSyntaxTree.ParseText(sb.ToString());
            var compilation = CSharpCompilation.Create(
                $"FuzzValid_{s}",
                [tree],
                baseRefs,
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

            GeneratorDriver driver = CSharpGeneratorDriver.Create(new PixiuBinaryGenerator(), new PixiuProtocolGenerator());
            driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out var updatedComp, out var genDiags);

            var runRes = driver.GetRunResult();
            Assert.All(runRes.Results, r => Assert.Null(r.Exception));
            Assert.Empty(genDiags.Where(d => d.Severity == DiagnosticSeverity.Error));
            var compileErrors = updatedComp.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
            Assert.Empty(compileErrors);
        }

        // 2. 畸形/残缺/非法 C# 语法与 Attribute 模糊输入：生成器只能报告诊断或安全跳过，绝不允许抛出未捕获异常
        string[] malformedCSharpInputs =
        [
            "using Pixiu.Protocol; [PixiuBinary] public partial interface IBadInterface { int X { get; set; } }",
            "using Pixiu.Protocol; [PixiuBinary] public partial class GenericBad<T> { public T Value { get; set; } }",
            "using Pixiu.Protocol; [PixiuBinary] public abstract partial class AbstractBad { public int X { get; set; } }",
            "using Pixiu.Protocol; [PixiuBinary] public partial class NoDefaultCtor { public NoDefaultCtor(int x) {} public int X { get; set; } }",
            "using Pixiu.Protocol; [PixiuBinary] public partial class MultiDimBad { public int[,] Matrix { get; set; } }",
            "using Pixiu.Protocol; [PixiuBinary] public class NonPartialBad { public UnknownType BrokenField; }",
            "using Pixiu.Protocol; [PixiuMessage(invalid_expr, (RoutePlane)999999)] public partial struct BadAttr {",
            "using Pixiu.Protocol; public class GenericHandlers<T> { [PixiuHandler] public void BadSig<U>(T a) {} }",
            "using Pixiu.Protocol; public interface IHandlerInterface { [PixiuHandler(100)] System.Threading.Tasks.ValueTask OnX(object a, object b); }",
            "[assembly: Pixiu.Protocol.PixiuMessage(typeof(NonExistentType<>), 1234)]",
            "using Pixiu.Protocol; [PixiuBinary][PixiuMessage(1001)][PixiuMessage(1001)] public partial struct DupMsg { public int A { get; init; } }",
        ];

        for (var i = 0; i < malformedCSharpInputs.Length; i++)
        {
            var tree = CSharpSyntaxTree.ParseText(malformedCSharpInputs[i]);
            var compilation = CSharpCompilation.Create(
                $"FuzzMalformed_{i}",
                [tree],
                baseRefs,
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

            GeneratorDriver driver = CSharpGeneratorDriver.Create(new PixiuBinaryGenerator(), new PixiuProtocolGenerator());
            driver = driver.RunGenerators(compilation);
            var runRes = driver.GetRunResult();
            Assert.All(runRes.Results, r => Assert.Null(r.Exception));
        }

        // 3. ProtoSourceParser 与 ProtoDescriptorSetParser 畸形输入 + 超深嵌套 Fuzz
        var deepProto = new StringBuilder("syntax = \"proto3\"; package fuzz;\n");
        for (var d = 0; d < 120; d++) deepProto.Append($"message M{d} {{ ");
        for (var d = 0; d < 120; d++) deepProto.Append("} ");
        var protoMsgs = new List<DiscoveredProtoMessage>();
        var protoDiags = new List<ProtoBindingDiagnostic>();
        ProtoSourceParser.ParseFile("deep.proto", deepProto.ToString(), protoMsgs, protoDiags);
        Assert.Contains(protoDiags, d => d.Id == "PIXIUPROTO002");

        for (var p = 0; p < 200; p++)
        {
            var rawChars = new char[rng.Next(0, 300)];
            const string alphabet = "message option pixiu msg id plane auth = ; { } ( ) [ ] / * @ \" \n 16001 OuterBusiness true false";
            for (var c = 0; c < rawChars.Length; c++) rawChars[c] = alphabet[rng.Next(alphabet.Length)];
            protoMsgs.Clear();
            protoDiags.Clear();
            ProtoSourceParser.ParseFile($"fuzz_{p}.proto", new string(rawChars), protoMsgs, protoDiags);
        }

        for (var b = 0; b < 500; b++)
        {
            var rawDesc = new byte[rng.Next(0, 512)];
            rng.NextBytes(rawDesc);
            protoMsgs.Clear();
            protoDiags.Clear();
            ProtoDescriptorSetParser.ParseDescriptorSet($"fuzz_{b}.pb", rawDesc, protoMsgs, protoDiags);
        }
    }

    private static MetadataReference[] BuildMinimalCompilationReferences()
    {
        var trusted = ((string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES"))?.Split(Path.PathSeparator) ?? [];
        var needed = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "System.Runtime.dll",
            "System.Private.CoreLib.dll",
            "System.Collections.dll",
            "System.Memory.dll",
            "netstandard.dll",
        };

        var refs = new List<MetadataReference>();
        foreach (var path in trusted)
        {
            if (needed.Contains(Path.GetFileName(path)))
            {
                refs.Add(MetadataReference.CreateFromFile(path));
            }
        }

        refs.Add(MetadataReference.CreateFromFile(typeof(PixiuBinaryAttribute).GetTypeInfo().Assembly.Location));
        return refs.ToArray();
    }

    private static AllTypesFuzzPacket GenerateRandomPacket(Random rng, int maxTreeDepth)
    {
        var specialFloats = new[] { 0f, -0f, 1f, -1f, float.MaxValue, float.MinValue, float.Epsilon, float.NaN, float.PositiveInfinity, float.NegativeInfinity };
        var specialDoubles = new[] { 0d, -0d, Math.PI, double.MaxValue, double.MinValue, double.NaN, double.PositiveInfinity, double.NegativeInfinity };

        var pkt = new AllTypesFuzzPacket
        {
            Flag = rng.Next(2) == 1,
            U8 = (byte)rng.Next(0, 256),
            I8 = (sbyte)rng.Next(sbyte.MinValue, sbyte.MaxValue + 1),
            I16 = (short)rng.Next(short.MinValue, short.MaxValue + 1),
            U16 = (ushort)rng.Next(0, ushort.MaxValue + 1),
            I32 = rng.Next(int.MinValue, int.MaxValue),
            U32 = (uint)rng.NextInt64(0, (long)uint.MaxValue + 1),
            I64 = rng.NextInt64(long.MinValue, long.MaxValue),
            U64 = unchecked((ulong)rng.NextInt64(long.MinValue, long.MaxValue)),
            F32 = rng.Next(5) == 0 ? specialFloats[rng.Next(specialFloats.Length)] : (float)(rng.NextDouble() * 20000 - 10000),
            F64 = rng.Next(5) == 0 ? specialDoubles[rng.Next(specialDoubles.Length)] : (rng.NextDouble() * 1e9 - 5e8),
            Rank = (FuzzRankEnum)rng.Next(-2, 400),
            source = RandomUnicodeString(rng, rng.Next(0, 48)),
            destination = new byte[rng.Next(0, 64)],
            NestedVal = new IdentifierCollisionSubStruct
            {
                size = rng.Next(),
                offset = rng.Next(),
                depth = (float)rng.NextDouble(),
            },
            OptionalTree = RandomTree(rng, 0, maxTreeDepth),
            LongArray = new long[rng.Next(0, 12)],
            EnumArray = new FuzzRankEnum[rng.Next(0, 10)],
            Tags = new List<string>(),
            SubList = new List<IdentifierCollisionSubStruct>(),
        };

        rng.NextBytes(pkt.destination);
        for (var i = 0; i < pkt.LongArray.Length; i++) pkt.LongArray[i] = rng.NextInt64();
        for (var i = 0; i < pkt.EnumArray.Length; i++) pkt.EnumArray[i] = (FuzzRankEnum)rng.Next(-10, 200);

        var tagCnt = rng.Next(0, 8);
        for (var i = 0; i < tagCnt; i++) pkt.Tags.Add(RandomUnicodeString(rng, rng.Next(0, 20)));

        var subCnt = rng.Next(0, 8);
        for (var i = 0; i < subCnt; i++)
        {
            pkt.SubList.Add(new IdentifierCollisionSubStruct
            {
                size = rng.Next(-1000, 1000),
                offset = rng.Next(-1000, 1000),
                depth = (float)(rng.NextDouble() * 100),
            });
        }

        return pkt;
    }

    private static RecursiveBinaryTreeNode? RandomTree(Random rng, int depth, int maxDepth)
    {
        if (depth >= maxDepth || rng.Next(3) == 0) return null;
        var node = new RecursiveBinaryTreeNode
        {
            Value = rng.Next(-100000, 100000),
            Left = RandomTree(rng, depth + 1, maxDepth),
            Right = RandomTree(rng, depth + 1, maxDepth),
        };
        var extra = rng.Next(0, 3);
        for (var i = 0; i < extra; i++)
        {
            node.ExtraChildren.Add(RandomTree(rng, depth + 1, maxDepth));
        }
        return node;
    }

    private static readonly string[] UnicodeTokens =
    [
        "a", "b", "c", "d", "e", "f", "x", "y", "z", "0", "1", "9", "_", "-",
        "中", "文", "测", "试", "貔", "貅", "引", "擎", "⚔️", "🛡️", "🔥", "🚀",
    ];

    private static string RandomUnicodeString(Random rng, int tokenCount)
    {
        if (tokenCount == 0) return string.Empty;
        var sb = new StringBuilder(tokenCount * 2);
        for (var i = 0; i < tokenCount; i++)
        {
            sb.Append(UnicodeTokens[rng.Next(UnicodeTokens.Length)]);
        }
        return sb.ToString();
    }

    private static void AssertPacketsEqual(AllTypesFuzzPacket a, AllTypesFuzzPacket b)
    {
        Assert.Equal(a.Flag, b.Flag);
        Assert.Equal(a.U8, b.U8);
        Assert.Equal(a.I8, b.I8);
        Assert.Equal(a.I16, b.I16);
        Assert.Equal(a.U16, b.U16);
        Assert.Equal(a.I32, b.I32);
        Assert.Equal(a.U32, b.U32);
        Assert.Equal(a.I64, b.I64);
        Assert.Equal(a.U64, b.U64);
        Assert.Equal(BitConverter.SingleToInt32Bits(a.F32), BitConverter.SingleToInt32Bits(b.F32));
        Assert.Equal(BitConverter.DoubleToInt64Bits(a.F64), BitConverter.DoubleToInt64Bits(b.F64));
        Assert.Equal(a.Rank, b.Rank);
        Assert.Equal(a.source, b.source);
        Assert.Equal(a.destination, b.destination);
        Assert.Equal(a.NestedVal, b.NestedVal);
        Assert.Equal(a.LongArray, b.LongArray);
        Assert.Equal(a.EnumArray, b.EnumArray);
        Assert.Equal(a.Tags, b.Tags);
        Assert.Equal(a.SubList, b.SubList);
        AssertTreesEqual(a.OptionalTree, b.OptionalTree);
    }

    private static void AssertTreesEqual(RecursiveBinaryTreeNode? a, RecursiveBinaryTreeNode? b)
    {
        if (a is null)
        {
            Assert.Null(b);
            return;
        }
        Assert.NotNull(b);
        Assert.Equal(a.Value, b!.Value);
        AssertTreesEqual(a.Left, b.Left);
        AssertTreesEqual(a.Right, b.Right);
        Assert.Equal(a.ExtraChildren.Count, b.ExtraChildren.Count);
        for (var i = 0; i < a.ExtraChildren.Count; i++)
        {
            AssertTreesEqual(a.ExtraChildren[i], b.ExtraChildren[i]);
        }
    }
}
