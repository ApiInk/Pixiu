using System.Globalization;
using System.Text;

namespace Pixiu.Protobuf.Bindings;

/// <summary>
/// 与 <c>Pixiu.Protocol.RoutePlane</c> 枚举值严格一一对应的路由平面定义（保持本构建工具零 Pixiu.Core 运行时程序集强耦合）。
/// </summary>
public enum BindingRoutePlane : byte
{
    Unknown = 0,
    GatewayLocal = 1,
    BattleRealtime = 2,
    OuterBusiness = 3,
}

/// <summary>
/// 从 <c>.proto</c> 自定义 Option 或 <c>// @pixiu(...)</c> 结构化注释中提取的协议绑定元数据。
/// </summary>
public sealed record ProtoBindingAnnotation(
    int RawProtoId,
    BindingRoutePlane Plane,
    bool RequiresAuth,
    string SourceFile,
    int SourceLine);

/// <summary>
/// 从 <c>.proto</c> 源码或二进制 <c>FileDescriptorSet</c>（<c>.desc</c>）中发现的单个 Protobuf 消息描述符。
/// </summary>
public sealed record DiscoveredProtoMessage(
    string SourceFile,
    int SourceLine,
    string ProtoPackage,
    string ProtoFullName,
    string RelativeMessagePath,
    string ShortName,
    string CSharpNamespace,
    string CSharpFullTypeName,
    ProtoBindingAnnotation? Annotation);

/// <summary>
/// 校验通过、准备发射为 <c>[assembly: PixiuMessage(...)]</c> 的最终绑定条目。
/// </summary>
public sealed record ProtoBindingEntry(
    string CSharpFullTypeName,
    ushort ProtoId,
    BindingRoutePlane Plane,
    bool RequiresAuth,
    string SourceFile,
    int SourceLine);

/// <summary>
/// 兼容 MSBuild / Visual Studio 错误列表格式（<c>file(line,1): error CODE: msg</c>）的编译期诊断消息。
/// </summary>
public sealed record ProtoBindingDiagnostic(
    string Id,
    bool IsError,
    string File,
    int Line,
    string Message)
{
    public string ToMsBuildString()
    {
        var severity = IsError ? "error" : "warning";
        var locFile = string.IsNullOrWhiteSpace(File) ? "Pixiu.Protobuf.Bindings" : File;
        var locLine = Line > 0 ? Line : 1;
        return $"{locFile}({locLine},1): {severity} {Id}: {Message}";
    }
}

/// <summary>
/// <c>Pixiu.Protobuf.Bindings</c> 单次编译结果快照。
/// </summary>
public sealed record ProtoBindingCompileResult(
    IReadOnlyList<ProtoBindingEntry> Entries,
    IReadOnlyList<ProtoBindingDiagnostic> Diagnostics,
    string GeneratedCSharpSource)
{
    public bool HasErrors => Diagnostics.Any(static d => d.IsError);
}

/// <summary>
/// 严格遵循官方 <c>protoc --csharp_out</c>（<c>csharp_helpers.cc</c>）的命名空间、嵌套 <c>.Types.</c> 与大驼峰转换规则，
/// 并提供 <c>// @pixiu(...)</c> 注释指令解析。
/// </summary>
public static class ProtocCSharpNaming
{
    /// <summary>
    /// 按官方 <c>protoc</c> C# 生成器规则将 <c>.proto</c> 标识符转换为 PascalCase（下划线移除并大写下一字母，数字后的字母大写）。
    /// </summary>
    public static string ToProtocPascalCase(string input)
    {
        if (string.IsNullOrEmpty(input)) return string.Empty;

        var sb = new StringBuilder(input.Length);
        var capNext = true;

        for (var i = 0; i < input.Length; i++)
        {
            var c = input[i];
            if (c is >= 'a' and <= 'z')
            {
                sb.Append(capNext ? char.ToUpperInvariant(c) : c);
                capNext = false;
            }
            else if (c is >= 'A' and <= 'Z')
            {
                sb.Append(c);
                capNext = false;
            }
            else if (c is >= '0' and <= '9')
            {
                sb.Append(c);
                capNext = true;
            }
            else
            {
                capNext = true;
            }
        }

        return sb.ToString();
    }

    /// <summary>
    /// 计算 <c>protoc</c> 为目标 <c>.proto</c> 文件生成的 C# 命名空间（优先取 <c>option csharp_namespace</c>，否则将 <c>package</c> 分段转大驼峰）。
    /// </summary>
    public static string ResolveCSharpNamespace(string? csharpNamespaceOption, string? protoPackage)
    {
        if (!string.IsNullOrWhiteSpace(csharpNamespaceOption))
        {
            return csharpNamespaceOption.Trim();
        }

        if (string.IsNullOrWhiteSpace(protoPackage))
        {
            return string.Empty;
        }

        var parts = protoPackage.Split('.', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var sb = new StringBuilder(protoPackage.Length);
        for (var i = 0; i < parts.Length; i++)
        {
            if (i > 0) sb.Append('.');
            sb.Append(ToProtocPascalCase(parts[i]));
        }
        return sb.ToString();
    }

    /// <summary>
    /// 计算消息的完整 C# 类型限定名（不含 <c>global::</c> 前缀；嵌套消息遵循 <c>protoc</c> 的 <c>Outer.Types.Inner</c> 结构）。
    /// </summary>
    public static string ResolveCSharpFullTypeName(string csharpNamespace, IReadOnlyList<string> messageChain)
    {
        var sb = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(csharpNamespace))
        {
            sb.Append(csharpNamespace.Trim());
        }

        for (var i = 0; i < messageChain.Count; i++)
        {
            if (i == 0)
            {
                if (sb.Length > 0) sb.Append('.');
            }
            else
            {
                sb.Append(".Types.");
            }
            sb.Append(ToProtocPascalCase(messageChain[i]));
        }

        return sb.ToString();
    }

    /// <summary>
    /// 解析各种写法（C# 枚举名、Proto 枚举名、简写或数值）的路由平面标识。
    /// </summary>
    public static bool TryParseRoutePlane(string? raw, out BindingRoutePlane plane)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            plane = BindingRoutePlane.OuterBusiness;
            return true;
        }

        var normalized = raw.Trim().Replace("_", "", StringComparison.Ordinal).ToUpperInvariant();
        if (normalized.StartsWith("ROUTEPLANE.", StringComparison.Ordinal))
        {
            normalized = normalized["ROUTEPLANE.".Length..];
        }
        else if (normalized.StartsWith("PROTOROUTEPLANE.", StringComparison.Ordinal))
        {
            normalized = normalized["PROTOROUTEPLANE.".Length..];
        }

        switch (normalized)
        {
            case "1":
            case "LOCAL":
            case "GATEWAY":
            case "GATEWAYLOCAL":
                plane = BindingRoutePlane.GatewayLocal;
                return true;

            case "2":
            case "BATTLE":
            case "REALTIME":
            case "BATTLEREALTIME":
                plane = BindingRoutePlane.BattleRealtime;
                return true;

            case "0":
            case "3":
            case "OUTER":
            case "BUSINESS":
            case "OUTERBUSINESS":
            case "PROTOROUTEPLANEUNSPECIFIED":
            case "UNSPECIFIED":
                plane = BindingRoutePlane.OuterBusiness;
                return true;

            default:
                plane = BindingRoutePlane.OuterBusiness;
                return false;
        }
    }

    /// <summary>
    /// 从前导或行尾注释文本中识别 <c>@pixiu(...)</c> 指令。
    /// 支持位置参数 <c>@pixiu(16001, OuterBusiness, false)</c> 与命名参数 <c>@pixiu(id=16001, plane=BattleRealtime, auth=false)</c>。
    /// </summary>
    public static bool TryParsePixiuCommentDirective(
        string? commentText,
        string sourceFile,
        int sourceLine,
        out ProtoBindingAnnotation? annotation,
        out ProtoBindingDiagnostic? error)
    {
        annotation = null;
        error = null;
        if (string.IsNullOrWhiteSpace(commentText)) return false;

        var idx = commentText.IndexOf("@pixiu", StringComparison.OrdinalIgnoreCase);
        if (idx < 0) return false;

        var cursor = idx + "@pixiu".Length;
        while (cursor < commentText.Length && char.IsWhiteSpace(commentText[cursor])) cursor++;
        if (cursor >= commentText.Length || commentText[cursor] != '(')
        {
            error = new ProtoBindingDiagnostic(
                "PIXIUPROTO002", true, sourceFile, sourceLine,
                "@pixiu 注释指令缺少括号参数，示例：// @pixiu(16001, OuterBusiness, auth=true)");
            return true;
        }

        var closeIdx = commentText.IndexOf(')', cursor + 1);
        if (closeIdx < 0)
        {
            error = new ProtoBindingDiagnostic(
                "PIXIUPROTO002", true, sourceFile, sourceLine,
                "@pixiu(...) 注释指令缺少右括号 ')'");
            return true;
        }

        var body = commentText.Substring(cursor + 1, closeIdx - cursor - 1).Trim();
        if (body.Length == 0)
        {
            error = new ProtoBindingDiagnostic(
                "PIXIUPROTO002", true, sourceFile, sourceLine,
                "@pixiu() 必须至少指定协议号（1..65535）");
            return true;
        }

        var parts = body.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        int? protoId = null;
        var plane = BindingRoutePlane.OuterBusiness;
        var requiresAuth = true;
        var positionalIndex = 0;

        foreach (var part in parts)
        {
            var eq = part.IndexOf('=');
            var colon = eq < 0 ? part.IndexOf(':') : -1;
            var sep = eq >= 0 ? eq : colon;

            if (sep > 0)
            {
                var key = part[..sep].Trim().ToLowerInvariant();
                var val = part[(sep + 1)..].Trim();
                switch (key)
                {
                    case "id" or "protoid" or "proto_id" or "msgid" or "msg_id":
                        if (!int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedId))
                        {
                            error = new ProtoBindingDiagnostic("PIXIUPROTO002", true, sourceFile, sourceLine, $"@pixiu 协议号 '{val}' 不是有效整数");
                            return true;
                        }
                        protoId = parsedId;
                        break;

                    case "plane" or "route" or "routeplane" or "route_plane":
                        if (!TryParseRoutePlane(val, out plane))
                        {
                            error = new ProtoBindingDiagnostic("PIXIUPROTO002", true, sourceFile, sourceLine, $"@pixiu 未知路由平面 '{val}'（可选：GatewayLocal / BattleRealtime / OuterBusiness）");
                            return true;
                        }
                        break;

                    case "auth" or "requiresauth" or "requires_auth":
                        if (!bool.TryParse(val, out requiresAuth))
                        {
                            error = new ProtoBindingDiagnostic("PIXIUPROTO002", true, sourceFile, sourceLine, $"@pixiu 鉴权布尔值 '{val}' 无效（期望 true 或 false）");
                            return true;
                        }
                        break;

                    default:
                        error = new ProtoBindingDiagnostic("PIXIUPROTO002", true, sourceFile, sourceLine, $"@pixiu 包含未知参数名 '{key}'");
                        return true;
                }
            }
            else
            {
                if (positionalIndex == 0)
                {
                    if (!int.TryParse(part, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedId))
                    {
                        error = new ProtoBindingDiagnostic("PIXIUPROTO002", true, sourceFile, sourceLine, $"@pixiu 第 1 参数协议号 '{part}' 不是有效整数");
                        return true;
                    }
                    protoId = parsedId;
                }
                else if (positionalIndex == 1)
                {
                    if (!TryParseRoutePlane(part, out plane))
                    {
                        error = new ProtoBindingDiagnostic("PIXIUPROTO002", true, sourceFile, sourceLine, $"@pixiu 第 2 参数路由平面 '{part}' 无效");
                        return true;
                    }
                }
                else if (positionalIndex == 2)
                {
                    if (!bool.TryParse(part, out requiresAuth))
                    {
                        error = new ProtoBindingDiagnostic("PIXIUPROTO002", true, sourceFile, sourceLine, $"@pixiu 第 3 参数 auth '{part}' 无效（期望 true 或 false）");
                        return true;
                    }
                }
                positionalIndex++;
            }
        }

        if (protoId is null)
        {
            error = new ProtoBindingDiagnostic("PIXIUPROTO002", true, sourceFile, sourceLine, "@pixiu(...) 未指定 id 协议号");
            return true;
        }

        annotation = new ProtoBindingAnnotation(protoId.Value, plane, requiresAuth, sourceFile, sourceLine);
        return true;
    }
}
