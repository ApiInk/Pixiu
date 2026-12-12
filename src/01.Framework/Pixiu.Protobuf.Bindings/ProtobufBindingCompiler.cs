using System.Text;
using System.Text.Json;

namespace Pixiu.Protobuf.Bindings;

/// <summary>
/// <c>Pixiu.Protobuf.Bindings</c> 编排编译器：
/// 汇聚 <c>.proto</c> 源码、二进制 <c>FileDescriptorSet</c>（<c>.desc</c>）以及外部 <c>pixiu.proto.json</c> 清单，
/// 执行零漂移一致性校验与冲突诊断（<c>PIXIUPROTO001..004</c>），并确定性输出 <c>[assembly: PixiuMessage(...)]</c> C# 绑定代码。
/// </summary>
public static class ProtobufBindingCompiler
{
    public static ProtoBindingCompileResult Compile(
        IReadOnlyList<(string FilePath, string Content)> protoFiles,
        IReadOnlyList<(string FilePath, byte[] Bytes)> descriptorFiles,
        IReadOnlyList<(string FilePath, string JsonContent)> manifestFiles,
        string? explicitModuleName = null)
    {
        var diagnostics = new List<ProtoBindingDiagnostic>();
        var discovered = new List<DiscoveredProtoMessage>();

        // 1. 解析二进制 FileDescriptorSet (.desc) 与 .proto 源文件
        foreach (var (descPath, bytes) in descriptorFiles)
        {
            ProtoDescriptorSetParser.ParseDescriptorSet(descPath, bytes, discovered, diagnostics);
        }

        // 若同一消息既出现在 .desc 又出现在 .proto 中，按 CSharpFullTypeName 去重合并
        var protoDiscovered = new List<DiscoveredProtoMessage>();
        foreach (var (protoPath, content) in protoFiles)
        {
            ProtoSourceParser.ParseFile(protoPath, content, protoDiscovered, diagnostics);
        }

        var byCSharpType = new Dictionary<string, DiscoveredProtoMessage>(StringComparer.Ordinal);
        foreach (var m in discovered)
        {
            byCSharpType[m.CSharpFullTypeName] = m;
        }
        foreach (var m in protoDiscovered)
        {
            if (byCSharpType.TryGetValue(m.CSharpFullTypeName, out var existing))
            {
                if (existing.Annotation is null && m.Annotation is not null)
                {
                    byCSharpType[m.CSharpFullTypeName] = existing with { Annotation = m.Annotation };
                }
                else if (existing.Annotation is not null && m.Annotation is not null &&
                         existing.Annotation.RawProtoId != m.Annotation.RawProtoId)
                {
                    diagnostics.Add(new ProtoBindingDiagnostic(
                        "PIXIUPROTO001", true, m.SourceFile, m.SourceLine,
                        $"消息 '{m.CSharpFullTypeName}' 在 DescriptorSet ({existing.Annotation.RawProtoId}) 与 .proto ({m.Annotation.RawProtoId}) 中的协议号不一致"));
                }
            }
            else
            {
                byCSharpType[m.CSharpFullTypeName] = m;
            }
        }

        var allDiscovered = byCSharpType.Values.ToList();
        var hasSchemaInputs = allDiscovered.Count > 0 || protoFiles.Count > 0 || descriptorFiles.Count > 0;

        // 建立多维度查找索引（C# 全名 / Proto 全名 / 相对嵌套路径 / 短消息名）供 pixiu.proto.json 零漂移校验
        var byProtoFull = new Dictionary<string, DiscoveredProtoMessage>(StringComparer.Ordinal);
        var byRelPath = new Dictionary<string, List<DiscoveredProtoMessage>>(StringComparer.Ordinal);
        var byShortName = new Dictionary<string, List<DiscoveredProtoMessage>>(StringComparer.Ordinal);

        foreach (var m in allDiscovered)
        {
            byProtoFull[m.ProtoFullName] = m;
            AddMultiIndex(byRelPath, m.RelativeMessagePath, m);
            AddMultiIndex(byShortName, m.ShortName, m);
        }

        // 收集最终 CSharpFullTypeName -> ProtoBindingEntry
        var finalByType = new Dictionary<string, ProtoBindingEntry>(StringComparer.Ordinal);
        foreach (var m in allDiscovered)
        {
            if (m.Annotation is null) continue;
            if (!ValidateProtoIdRange(m.Annotation.RawProtoId, m.CSharpFullTypeName, m.Annotation.SourceFile, m.Annotation.SourceLine, diagnostics, out var pid))
            {
                continue;
            }

            finalByType[m.CSharpFullTypeName] = new ProtoBindingEntry(
                m.CSharpFullTypeName,
                pid,
                m.Annotation.Plane,
                m.Annotation.RequiresAuth,
                m.Annotation.SourceFile,
                m.Annotation.SourceLine);
        }

        // 2. 解析并叠加外部 pixiu.proto.json 清单（支持零侵入模式与防漂移严格校验）
        var resolvedModuleName = explicitModuleName;
        foreach (var (jsonPath, jsonContent) in manifestFiles)
        {
            ApplyJsonManifest(
                jsonPath, jsonContent, hasSchemaInputs,
                byCSharpType, byProtoFull, byRelPath, byShortName,
                finalByType, diagnostics, ref resolvedModuleName);
        }

        // 3. 全局协议号冲突检测（PIXIUPROTO001）
        var byProtoId = new Dictionary<ushort, ProtoBindingEntry>();
        var validEntries = new List<ProtoBindingEntry>(finalByType.Count);

        foreach (var entry in finalByType.Values
                     .OrderBy(static e => e.ProtoId)
                     .ThenBy(static e => e.CSharpFullTypeName, StringComparer.Ordinal))
        {
            if (byProtoId.TryGetValue(entry.ProtoId, out var prev))
            {
                diagnostics.Add(new ProtoBindingDiagnostic(
                    "PIXIUPROTO001", true, entry.SourceFile, entry.SourceLine,
                    $"协议号 {entry.ProtoId} 被重复绑定到了 '{prev.CSharpFullTypeName}' 与 '{entry.CSharpFullTypeName}'"));
                continue;
            }

            byProtoId[entry.ProtoId] = entry;
            validEntries.Add(entry);
        }

        var csharpSource = EmitCSharpBindings(validEntries, resolvedModuleName);
        return new ProtoBindingCompileResult(validEntries, diagnostics, csharpSource);
    }

    private static void ApplyJsonManifest(
        string jsonPath,
        string jsonContent,
        bool hasSchemaInputs,
        Dictionary<string, DiscoveredProtoMessage> byCSharpType,
        Dictionary<string, DiscoveredProtoMessage> byProtoFull,
        Dictionary<string, List<DiscoveredProtoMessage>> byRelPath,
        Dictionary<string, List<DiscoveredProtoMessage>> byShortName,
        Dictionary<string, ProtoBindingEntry> finalByType,
        List<ProtoBindingDiagnostic> diagnostics,
        ref string? resolvedModuleName)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(jsonContent, new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip,
            });
        }
        catch (JsonException ex)
        {
            diagnostics.Add(new ProtoBindingDiagnostic(
                "PIXIUPROTO002", true, jsonPath, (int)(ex.LineNumber ?? 0) + 1,
                $"解析协议绑定清单 JSON 失败：{ex.Message}"));
            return;
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                diagnostics.Add(new ProtoBindingDiagnostic("PIXIUPROTO002", true, jsonPath, 1, "清单根节点必须是 JSON 对象"));
                return;
            }

            var fallbackNs = TryGetString(root, "csharpNamespace") ?? string.Empty;
            var defaultPlane = BindingRoutePlane.OuterBusiness;
            if (TryGetString(root, "defaultPlane") is { } dpStr &&
                !ProtocCSharpNaming.TryParseRoutePlane(dpStr, out defaultPlane))
            {
                diagnostics.Add(new ProtoBindingDiagnostic("PIXIUPROTO002", true, jsonPath, 1, $"defaultPlane '{dpStr}' 无效"));
            }

            var defaultAuth = TryGetBool(root, "defaultAuth") ?? true;
            var strictVerify = TryGetBool(root, "strictVerify") ?? hasSchemaInputs;

            if (string.IsNullOrWhiteSpace(resolvedModuleName) && TryGetString(root, "moduleName") is { } mod && !string.IsNullOrWhiteSpace(mod))
            {
                resolvedModuleName = mod.Trim();
            }

            if (!root.TryGetProperty("messages", out var messagesObj) || messagesObj.ValueKind != JsonValueKind.Object)
            {
                // strictVerify/零漂移校验必须把“整个 messages 段缺失”视为错误，否则会静默生成 0 条绑定。
                diagnostics.Add(new ProtoBindingDiagnostic(
                    "PIXIUPROTO002", true, jsonPath, 1, "协议绑定清单缺少合法的 'messages' JSON 对象"));
                return;
            }

            foreach (var prop in messagesObj.EnumerateObject())
            {
                var key = prop.Name.Trim();
                int rawId;
                var plane = defaultPlane;
                var auth = defaultAuth;
                string? explicitCSharpType = null;

                if (prop.Value.ValueKind == JsonValueKind.Number && prop.Value.TryGetInt32(out var numId))
                {
                    rawId = numId;
                }
                else if (prop.Value.ValueKind == JsonValueKind.Object)
                {
                    if (!prop.Value.TryGetProperty("id", out var idEl) || !idEl.TryGetInt32(out rawId))
                    {
                        diagnostics.Add(new ProtoBindingDiagnostic("PIXIUPROTO002", true, jsonPath, 1, $"清单条目 '{key}' 缺少有效的整数 'id' 字段"));
                        continue;
                    }

                    if (TryGetString(prop.Value, "plane") is { } pStr)
                    {
                        if (!ProtocCSharpNaming.TryParseRoutePlane(pStr, out plane))
                        {
                            diagnostics.Add(new ProtoBindingDiagnostic("PIXIUPROTO002", true, jsonPath, 1, $"清单条目 '{key}' 的 plane '{pStr}' 无效"));
                            continue;
                        }
                    }

                    if (TryGetBool(prop.Value, "auth") is { } aVal)
                    {
                        auth = aVal;
                    }
                    else if (TryGetBool(prop.Value, "requiresAuth") is { } raVal)
                    {
                        auth = raVal;
                    }

                    explicitCSharpType = TryGetString(prop.Value, "csharpType");
                }
                else
                {
                    diagnostics.Add(new ProtoBindingDiagnostic("PIXIUPROTO002", true, jsonPath, 1, $"清单条目 '{key}' 必须是协议号整数或包含 id 的对象"));
                    continue;
                }

                // 解析目标 C# 完整类型名并在存在 .proto/.desc 输入时执行零漂移存在性校验
                string? targetCSharpType = null;
                if (!string.IsNullOrWhiteSpace(explicitCSharpType))
                {
                    targetCSharpType = explicitCSharpType.Trim();
                    if (strictVerify && hasSchemaInputs && !byCSharpType.ContainsKey(targetCSharpType))
                    {
                        diagnostics.Add(new ProtoBindingDiagnostic(
                            "PIXIUPROTO003", true, jsonPath, 1,
                            $"协议清单条目 '{key}' 指定的 C# 类型 '{targetCSharpType}' 在当前 .proto / DescriptorSet 中不存在（已发生协议漂移）"));
                        continue;
                    }
                }
                else if (byCSharpType.TryGetValue(key, out var exactCs))
                {
                    targetCSharpType = exactCs.CSharpFullTypeName;
                }
                else if (byProtoFull.TryGetValue(key, out var exactProto))
                {
                    targetCSharpType = exactProto.CSharpFullTypeName;
                }
                else if (byRelPath.TryGetValue(key, out var relMatches))
                {
                    if (relMatches.Count > 1)
                    {
                        diagnostics.Add(new ProtoBindingDiagnostic(
                            "PIXIUPROTO004", true, jsonPath, 1,
                            $"协议清单键 '{key}' 在多个 .proto 包中出现（{string.Join(", ", relMatches.Select(static x => x.CSharpFullTypeName))}），请改用完整限定名消除歧义"));
                        continue;
                    }
                    targetCSharpType = relMatches[0].CSharpFullTypeName;
                }
                else if (byShortName.TryGetValue(key, out var shortMatches))
                {
                    if (shortMatches.Count > 1)
                    {
                        diagnostics.Add(new ProtoBindingDiagnostic(
                            "PIXIUPROTO004", true, jsonPath, 1,
                            $"协议清单短消息名 '{key}' 存在多处同名定义（{string.Join(", ", shortMatches.Select(static x => x.CSharpFullTypeName))}），请改用完整限定名消除歧义"));
                        continue;
                    }
                    targetCSharpType = shortMatches[0].CSharpFullTypeName;
                }
                else if (strictVerify && hasSchemaInputs)
                {
                    diagnostics.Add(new ProtoBindingDiagnostic(
                        "PIXIUPROTO003", true, jsonPath, 1,
                        $"协议清单中的消息 '{key}' 在当前项目的 .proto / DescriptorSet 中未找到（可能已在 .proto 中重命名或删除）"));
                    continue;
                }
                else
                {
                    // 纯清单绑定外部预编译 Protobuf 程序集的模式（无本地 .proto 输入）
                    targetCSharpType = !string.IsNullOrWhiteSpace(fallbackNs) && !key.Contains('.', StringComparison.Ordinal)
                        ? $"{fallbackNs}.{key}"
                        : key;
                }

                if (!ValidateProtoIdRange(rawId, targetCSharpType, jsonPath, 1, diagnostics, out var validPid))
                {
                    continue;
                }

                if (finalByType.TryGetValue(targetCSharpType, out var existingEntry) && existingEntry.ProtoId != validPid)
                {
                    diagnostics.Add(new ProtoBindingDiagnostic(
                        "PIXIUPROTO001", true, jsonPath, 1,
                        $"消息 '{targetCSharpType}' 在 .proto 内联标注的协议号 ({existingEntry.ProtoId}) 与清单 '{jsonPath}' 中的协议号 ({validPid}) 冲突"));
                    continue;
                }

                finalByType[targetCSharpType] = new ProtoBindingEntry(
                    targetCSharpType, validPid, plane, auth, jsonPath, 1);
            }
        }
    }

    private static bool ValidateProtoIdRange(
        int rawId,
        string typeName,
        string file,
        int line,
        List<ProtoBindingDiagnostic> diagnostics,
        out ushort protoId)
    {
        if (rawId is < 1 or > ushort.MaxValue)
        {
            diagnostics.Add(new ProtoBindingDiagnostic(
                "PIXIUPROTO002", true, file, line,
                $"消息 '{typeName}' 的协议号 {rawId} 超出合法范围（必须在 1..65535 之间）"));
            protoId = 0;
            return false;
        }
        protoId = (ushort)rawId;
        return true;
    }

    private static string EmitCSharpBindings(List<ProtoBindingEntry> entries, string? moduleName)
    {
        var sb = new StringBuilder(Math.Max(256, entries.Count * 160));
        sb.AppendLine("// <auto-generated/>");
        sb.AppendLine("// Generated at build time by Pixiu.Protobuf.Bindings — DO NOT EDIT.");
        sb.AppendLine("#nullable enable");

        if (!string.IsNullOrWhiteSpace(moduleName))
        {
            sb.AppendLine();
            sb.AppendLine($"[assembly: global::Pixiu.Protocol.PixiuProtocolModuleAttribute(\"{EscapeCSharpString(moduleName.Trim())}\")]");
        }

        if (entries.Count > 0)
        {
            sb.AppendLine();
            foreach (var e in entries)
            {
                var planeLiteral = e.Plane switch
                {
                    BindingRoutePlane.GatewayLocal => "global::Pixiu.Protocol.RoutePlane.GatewayLocal",
                    BindingRoutePlane.BattleRealtime => "global::Pixiu.Protocol.RoutePlane.BattleRealtime",
                    _ => "global::Pixiu.Protocol.RoutePlane.OuterBusiness",
                };
                var authLiteral = e.RequiresAuth ? "true" : "false";
                var cleanType = e.CSharpFullTypeName.StartsWith("global::", StringComparison.Ordinal)
                    ? e.CSharpFullTypeName
                    : $"global::{e.CSharpFullTypeName}";

                sb.AppendLine($"[assembly: global::Pixiu.Protocol.PixiuMessageAttribute(typeof({cleanType}), {e.ProtoId}, {planeLiteral}, {authLiteral})]");
            }
        }

        return sb.ToString();
    }

    private static string EscapeCSharpString(string value) =>
        value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal);

    private static string? TryGetString(JsonElement obj, string propName) =>
        obj.TryGetProperty(propName, out var el) && el.ValueKind == JsonValueKind.String ? el.GetString() : null;

    private static bool? TryGetBool(JsonElement obj, string propName) =>
        obj.TryGetProperty(propName, out var el) && el.ValueKind is JsonValueKind.True or JsonValueKind.False ? el.GetBoolean() : null;

    private static void AddMultiIndex(Dictionary<string, List<DiscoveredProtoMessage>> dict, string key, DiscoveredProtoMessage item)
    {
        if (!dict.TryGetValue(key, out var list))
        {
            list = [];
            dict[key] = list;
        }
        list.Add(item);
    }

    /// <summary>
    /// 仅在生成内容实际发生变化时覆写目标文件，避免无变更构建刷新时间戳触发下游全量重编。
    /// </summary>
    public static bool WriteFileIfChanged(string outputPath, string content)
    {
        var dir = Path.GetDirectoryName(outputPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        if (File.Exists(outputPath))
        {
            var existing = File.ReadAllText(outputPath, Encoding.UTF8);
            if (string.Equals(existing, content, StringComparison.Ordinal))
            {
                return false;
            }
        }

        File.WriteAllText(outputPath, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        return true;
    }
}
