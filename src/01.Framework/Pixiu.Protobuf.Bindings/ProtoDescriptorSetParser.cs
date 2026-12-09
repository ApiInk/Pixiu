using System.Text;

namespace Pixiu.Protobuf.Bindings;

/// <summary>
/// 零第三方依赖（无需引用 <c>Google.Protobuf</c>）的二进制 <c>google.protobuf.FileDescriptorSet</c>（<c>.desc</c> / <c>.pb</c>）TLV 线格式解析器：
/// 直接解析 <c>protoc --descriptor_set_out</c> 或 <c>buf build -o</c> 产物中的消息结构、<c>csharp_namespace</c>、
/// <c>pixiu/options.proto</c> 自定义扩展 Option（Tag <c>51800..51803</c>）及 <c>SourceCodeInfo</c> 中的 <c>@pixiu(...)</c> 注释。
/// </summary>
public static class ProtoDescriptorSetParser
{
    private const uint ExtPixiuMsg = 51800;
    private const uint ExtPixiuMsgId = 51801;
    private const uint ExtPixiuRoutePlane = 51802;
    private const uint ExtPixiuRequiresAuth = 51803;

    private sealed class RawDescriptorNode
    {
        public string Name = string.Empty;
        public readonly List<RawDescriptorNode> Nested = [];
        public bool IsMapEntry;
        public int? OptProtoId;
        public BindingRoutePlane? OptPlane;
        public bool? OptAuth;
    }

    private sealed class SourceLocInfo
    {
        public int Line = 1;
        public string CombinedComments = string.Empty;
    }

    public static void ParseDescriptorSet(
        string descriptorFilePath,
        ReadOnlySpan<byte> data,
        List<DiscoveredProtoMessage> messages,
        List<ProtoBindingDiagnostic> diagnostics)
    {
        var pos = 0;
        while (pos < data.Length)
        {
            if (!TryReadTag(data, ref pos, out var fieldNum, out var wireType))
            {
                diagnostics.Add(new ProtoBindingDiagnostic(
                    "PIXIUPROTO002", true, descriptorFilePath, 1,
                    "二进制 FileDescriptorSet 头部 TLV 标签损坏"));
                return;
            }

            if (fieldNum == 1 && wireType == 2)
            {
                if (!TryReadLengthDelimited(data, ref pos, out var fileSlice))
                {
                    diagnostics.Add(new ProtoBindingDiagnostic(
                        "PIXIUPROTO002", true, descriptorFilePath, 1,
                        "二进制 FileDescriptorProto 长度越界"));
                    return;
                }

                ParseSingleFileDescriptor(descriptorFilePath, fileSlice, messages, diagnostics);
            }
            else if (!TrySkipField(data, ref pos, wireType))
            {
                break;
            }
        }
    }

    private static void ParseSingleFileDescriptor(
        string descriptorFilePath,
        ReadOnlySpan<byte> data,
        List<DiscoveredProtoMessage> messages,
        List<ProtoBindingDiagnostic> diagnostics)
    {
        var protoFileName = string.Empty;
        var protoPackage = string.Empty;
        string? csharpNamespaceOpt = null;
        var topMessages = new List<RawDescriptorNode>();
        var sourceLocations = new Dictionary<string, SourceLocInfo>(StringComparer.Ordinal);

        var pos = 0;
        while (pos < data.Length)
        {
            if (!TryReadTag(data, ref pos, out var fieldNum, out var wireType)) break;

            if (fieldNum == 1 && wireType == 2 && TryReadLengthDelimited(data, ref pos, out var nameBytes))
            {
                protoFileName = Encoding.UTF8.GetString(nameBytes);
            }
            else if (fieldNum == 2 && wireType == 2 && TryReadLengthDelimited(data, ref pos, out var pkgBytes))
            {
                protoPackage = Encoding.UTF8.GetString(pkgBytes);
            }
            else if (fieldNum == 4 && wireType == 2 && TryReadLengthDelimited(data, ref pos, out var msgBytes))
            {
                topMessages.Add(ParseDescriptorProto(msgBytes, 0));
            }
            else if (fieldNum == 8 && wireType == 2 && TryReadLengthDelimited(data, ref pos, out var fileOptBytes))
            {
                csharpNamespaceOpt = ParseFileOptionsCSharpNamespace(fileOptBytes);
            }
            else if (fieldNum == 9 && wireType == 2 && TryReadLengthDelimited(data, ref pos, out var sciBytes))
            {
                ParseSourceCodeInfo(sciBytes, sourceLocations);
            }
            else if (!TrySkipField(data, ref pos, wireType))
            {
                break;
            }
        }

        var normalizedName = protoFileName.Replace('\\', '/');
        if (normalizedName.StartsWith("google/protobuf/", StringComparison.OrdinalIgnoreCase) ||
            normalizedName.EndsWith("pixiu/options.proto", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var displaySource = string.IsNullOrEmpty(protoFileName) ? descriptorFilePath : protoFileName;
        var csharpNs = ProtocCSharpNaming.ResolveCSharpNamespace(csharpNamespaceOpt, protoPackage);
        var chain = new List<string>();
        var pathNums = new List<int> { 4, 0 };

        for (var i = 0; i < topMessages.Count; i++)
        {
            pathNums[1] = i;
            EmitDiscoveredRecursive(
                displaySource, protoPackage, csharpNs, topMessages[i],
                chain, pathNums, sourceLocations, messages, diagnostics);
        }
    }

    private static void EmitDiscoveredRecursive(
        string sourceFile,
        string protoPackage,
        string csharpNs,
        RawDescriptorNode node,
        List<string> messageChain,
        List<int> pathNums,
        Dictionary<string, SourceLocInfo> sourceLocations,
        List<DiscoveredProtoMessage> messages,
        List<ProtoBindingDiagnostic> diagnostics)
    {
        if (node.IsMapEntry || string.IsNullOrEmpty(node.Name)) return;

        var pathKey = string.Join(".", pathNums);
        var line = 1;
        ProtoBindingAnnotation? commentAnn = null;
        if (sourceLocations.TryGetValue(pathKey, out var loc))
        {
            line = loc.Line;
            if (ProtocCSharpNaming.TryParsePixiuCommentDirective(
                loc.CombinedComments, sourceFile, line, out var parsedComment, out var err))
            {
                if (err is not null) diagnostics.Add(err);
                commentAnn = parsedComment;
            }
        }

        ProtoBindingAnnotation? optionAnn = null;
        if (node.OptProtoId.HasValue)
        {
            optionAnn = new ProtoBindingAnnotation(
                node.OptProtoId.Value,
                node.OptPlane ?? BindingRoutePlane.OuterBusiness,
                node.OptAuth ?? true,
                sourceFile,
                line);
        }

        if (optionAnn is not null && commentAnn is not null && optionAnn.RawProtoId != commentAnn.RawProtoId)
        {
            diagnostics.Add(new ProtoBindingDiagnostic(
                "PIXIUPROTO002", true, sourceFile, line,
                $"消息 '{node.Name}' 的自定义 Option 协议号 ({optionAnn.RawProtoId}) 与 @pixiu 注释协议号 ({commentAnn.RawProtoId}) 冲突"));
        }

        messageChain.Add(node.Name);
        var relPath = string.Join(".", messageChain);
        var protoFullName = string.IsNullOrEmpty(protoPackage) ? relPath : $"{protoPackage}.{relPath}";
        var csharpFull = ProtocCSharpNaming.ResolveCSharpFullTypeName(csharpNs, messageChain);

        messages.Add(new DiscoveredProtoMessage(
            sourceFile,
            line,
            protoPackage,
            protoFullName,
            relPath,
            node.Name,
            csharpNs,
            csharpFull,
            optionAnn ?? commentAnn));

        if (node.Nested.Count > 0)
        {
            pathNums.Add(3);
            pathNums.Add(0);
            for (var j = 0; j < node.Nested.Count; j++)
            {
                pathNums[^1] = j;
                EmitDiscoveredRecursive(
                    sourceFile, protoPackage, csharpNs, node.Nested[j],
                    messageChain, pathNums, sourceLocations, messages, diagnostics);
            }
            pathNums.RemoveAt(pathNums.Count - 1);
            pathNums.RemoveAt(pathNums.Count - 1);
        }

        messageChain.RemoveAt(messageChain.Count - 1);
    }

    private static RawDescriptorNode ParseDescriptorProto(ReadOnlySpan<byte> data, int depth)
    {
        var node = new RawDescriptorNode();
        if (depth > 64) return node;
        var pos = 0;
        while (pos < data.Length)
        {
            if (!TryReadTag(data, ref pos, out var fieldNum, out var wireType)) break;

            if (fieldNum == 1 && wireType == 2 && TryReadLengthDelimited(data, ref pos, out var nameBytes))
            {
                node.Name = Encoding.UTF8.GetString(nameBytes);
            }
            else if (fieldNum == 3 && wireType == 2 && TryReadLengthDelimited(data, ref pos, out var nestedBytes))
            {
                node.Nested.Add(ParseDescriptorProto(nestedBytes, depth + 1));
            }
            else if (fieldNum == 7 && wireType == 2 && TryReadLengthDelimited(data, ref pos, out var optBytes))
            {
                ParseMessageOptions(optBytes, node);
            }
            else if (!TrySkipField(data, ref pos, wireType))
            {
                break;
            }
        }
        return node;
    }

    private static void ParseMessageOptions(ReadOnlySpan<byte> data, RawDescriptorNode node)
    {
        var pos = 0;
        while (pos < data.Length)
        {
            if (!TryReadTag(data, ref pos, out var fieldNum, out var wireType)) break;

            if (fieldNum == 7 && wireType == 0 && TryReadVarint(data, ref pos, out var mapEntryV))
            {
                // google.protobuf.MessageOptions.map_entry = 7
                if (mapEntryV != 0) node.IsMapEntry = true;
            }
            else if (fieldNum == ExtPixiuMsg && wireType == 2 && TryReadLengthDelimited(data, ref pos, out var msgOptSlice))
            {
                ParsePixiuMessageOptionsSubmessage(msgOptSlice, node);
            }
            else if (fieldNum == ExtPixiuMsgId && wireType == 0 && TryReadVarint(data, ref pos, out var idVal))
            {
                node.OptProtoId = (int)idVal;
            }
            else if (fieldNum == ExtPixiuRoutePlane && wireType == 0 && TryReadVarint(data, ref pos, out var planeVal))
            {
                node.OptPlane = MapProtoPlaneEnum((int)planeVal);
            }
            else if (fieldNum == ExtPixiuRequiresAuth && wireType == 0 && TryReadVarint(data, ref pos, out var authVal))
            {
                node.OptAuth = authVal != 0;
            }
            else if (!TrySkipField(data, ref pos, wireType))
            {
                break;
            }
        }
    }

    private static void ParsePixiuMessageOptionsSubmessage(ReadOnlySpan<byte> data, RawDescriptorNode node)
    {
        var pos = 0;
        while (pos < data.Length)
        {
            if (!TryReadTag(data, ref pos, out var fieldNum, out var wireType)) break;

            if (fieldNum == 1 && wireType == 0 && TryReadVarint(data, ref pos, out var idVal))
            {
                node.OptProtoId = (int)idVal;
            }
            else if (fieldNum == 2 && wireType == 0 && TryReadVarint(data, ref pos, out var planeVal))
            {
                node.OptPlane = MapProtoPlaneEnum((int)planeVal);
            }
            else if (fieldNum == 3 && wireType == 0 && TryReadVarint(data, ref pos, out var authVal))
            {
                node.OptAuth = authVal != 0;
            }
            else if (!TrySkipField(data, ref pos, wireType))
            {
                break;
            }
        }
    }

    private static BindingRoutePlane MapProtoPlaneEnum(int val) => val switch
    {
        1 => BindingRoutePlane.GatewayLocal,
        2 => BindingRoutePlane.BattleRealtime,
        _ => BindingRoutePlane.OuterBusiness,
    };

    private static string? ParseFileOptionsCSharpNamespace(ReadOnlySpan<byte> data)
    {
        string? ns = null;
        var pos = 0;
        while (pos < data.Length)
        {
            if (!TryReadTag(data, ref pos, out var fieldNum, out var wireType)) break;
            // google.protobuf.FileOptions.csharp_namespace = 37
            if (fieldNum == 37 && wireType == 2 && TryReadLengthDelimited(data, ref pos, out var nsBytes))
            {
                ns = Encoding.UTF8.GetString(nsBytes);
            }
            else if (!TrySkipField(data, ref pos, wireType))
            {
                break;
            }
        }
        return ns;
    }

    private static void ParseSourceCodeInfo(ReadOnlySpan<byte> data, Dictionary<string, SourceLocInfo> target)
    {
        var pos = 0;
        while (pos < data.Length)
        {
            if (!TryReadTag(data, ref pos, out var fieldNum, out var wireType)) break;
            if (fieldNum == 1 && wireType == 2 && TryReadLengthDelimited(data, ref pos, out var locBytes))
            {
                ParseSingleLocation(locBytes, target);
            }
            else if (!TrySkipField(data, ref pos, wireType))
            {
                break;
            }
        }
    }

    private static void ParseSingleLocation(ReadOnlySpan<byte> data, Dictionary<string, SourceLocInfo> target)
    {
        var path = new List<int>(4);
        var startLineZeroBased = 0;
        var hasSpan = false;
        var leading = string.Empty;
        var trailing = string.Empty;

        var pos = 0;
        while (pos < data.Length)
        {
            if (!TryReadTag(data, ref pos, out var fieldNum, out var wireType)) break;

            if (fieldNum == 1)
            {
                if (wireType == 2 && TryReadLengthDelimited(data, ref pos, out var packedPath))
                {
                    var pPos = 0;
                    while (pPos < packedPath.Length && TryReadVarint(packedPath, ref pPos, out var pv))
                    {
                        path.Add((int)pv);
                    }
                }
                else if (wireType == 0 && TryReadVarint(data, ref pos, out var pv))
                {
                    path.Add((int)pv);
                }
                else if (!TrySkipField(data, ref pos, wireType)) break;
            }
            else if (fieldNum == 2)
            {
                if (wireType == 2 && TryReadLengthDelimited(data, ref pos, out var packedSpan))
                {
                    var sPos = 0;
                    if (sPos < packedSpan.Length && TryReadVarint(packedSpan, ref sPos, out var line0))
                    {
                        startLineZeroBased = (int)line0;
                        hasSpan = true;
                    }
                }
                else if (wireType == 0 && TryReadVarint(data, ref pos, out var line0))
                {
                    if (!hasSpan)
                    {
                        startLineZeroBased = (int)line0;
                        hasSpan = true;
                    }
                }
                else if (!TrySkipField(data, ref pos, wireType)) break;
            }
            else if (fieldNum == 3 && wireType == 2 && TryReadLengthDelimited(data, ref pos, out var leadBytes))
            {
                leading = Encoding.UTF8.GetString(leadBytes);
            }
            else if (fieldNum == 4 && wireType == 2 && TryReadLengthDelimited(data, ref pos, out var trailBytes))
            {
                trailing = Encoding.UTF8.GetString(trailBytes);
            }
            else if (!TrySkipField(data, ref pos, wireType))
            {
                break;
            }
        }

        if (path.Count == 0) return;
        var key = string.Join(".", path);
        var combined = string.IsNullOrEmpty(trailing)
            ? leading
            : string.IsNullOrEmpty(leading)
                ? trailing
                : $"{leading}\n{trailing}";
        target[key] = new SourceLocInfo
        {
            Line = startLineZeroBased + 1,
            CombinedComments = combined,
        };
    }

    private static bool TryReadTag(ReadOnlySpan<byte> data, ref int pos, out uint fieldNumber, out int wireType)
    {
        if (!TryReadVarint(data, ref pos, out var raw) || raw == 0)
        {
            fieldNumber = 0;
            wireType = 0;
            return false;
        }
        fieldNumber = (uint)(raw >> 3);
        wireType = (int)(raw & 0x7);
        return fieldNumber > 0;
    }

    private static bool TryReadVarint(ReadOnlySpan<byte> data, ref int pos, out ulong value)
    {
        value = 0;
        var shift = 0;
        while (pos < data.Length && shift < 64)
        {
            var b = data[pos++];
            value |= (ulong)(b & 0x7F) << shift;
            if ((b & 0x80) == 0) return true;
            shift += 7;
        }
        return false;
    }

    private static bool TryReadLengthDelimited(ReadOnlySpan<byte> data, ref int pos, out ReadOnlySpan<byte> slice)
    {
        slice = default;
        if (!TryReadVarint(data, ref pos, out var lenRaw)) return false;
        if (lenRaw > (ulong)(data.Length - pos)) return false;
        var len = (int)lenRaw;
        slice = data.Slice(pos, len);
        pos += len;
        return true;
    }

    private static bool TrySkipField(ReadOnlySpan<byte> data, ref int pos, int wireType)
    {
        switch (wireType)
        {
            case 0:
                return TryReadVarint(data, ref pos, out _);
            case 1:
                if (pos + 8 > data.Length) return false;
                pos += 8;
                return true;
            case 2:
                return TryReadLengthDelimited(data, ref pos, out _);
            case 5:
                if (pos + 4 > data.Length) return false;
                pos += 4;
                return true;
            default:
                return false;
        }
    }
}
