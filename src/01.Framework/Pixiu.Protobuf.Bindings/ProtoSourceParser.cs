using System.Globalization;
using System.Text;

namespace Pixiu.Protobuf.Bindings;

/// <summary>
/// 零第三方依赖的 <c>.proto</c> 词法与递归语法树解析器：
/// 精确处理包名、<c>option csharp_namespace</c>、多层嵌套 <c>message</c>（自动跳过 <c>enum</c>/<c>oneof</c>/<c>service</c>/<c>extend</c>）、
/// <c>option (pixiu.msg) = { ... }</c> 自定义扩展 Option 以及前导/同行 <c>// @pixiu(...)</c> 注释指令。
/// </summary>
public static class ProtoSourceParser
{
    private enum TokenKind : byte
    {
        Identifier,
        Number,
        String,
        Symbol,
        Comment,
    }

    private readonly record struct ProtoToken(TokenKind Kind, string Text, int Line);

    public static void ParseFile(
        string filePath,
        string content,
        List<DiscoveredProtoMessage> messages,
        List<ProtoBindingDiagnostic> diagnostics)
    {
        // 自动跳过内置的 pixiu/options.proto 定义文件自身
        var normalizedPath = filePath.Replace('\\', '/');
        if (normalizedPath.EndsWith("pixiu/options.proto", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var tokens = Tokenize(content);
        var protoPackage = string.Empty;
        string? csharpNamespaceOpt = null;

        // 第 1 遍：快速读取顶层 package 与 option csharp_namespace（可能写在 message 之后）
        var braceDepth = 0;
        for (var i = 0; i < tokens.Count; i++)
        {
            var t = tokens[i];
            if (t.Kind == TokenKind.Symbol)
            {
                if (t.Text == "{") braceDepth++;
                else if (t.Text == "}" && braceDepth > 0) braceDepth--;
                continue;
            }

            if (braceDepth != 0 || t.Kind != TokenKind.Identifier) continue;

            if (t.Text == "package")
            {
                protoPackage = ReadQualifiedNameUntilSemicolon(tokens, ref i);
            }
            else if (t.Text == "option")
            {
                var optIdx = i + 1;
                SkipComments(tokens, ref optIdx);
                if (optIdx < tokens.Count && tokens[optIdx].Kind == TokenKind.Identifier && tokens[optIdx].Text == "csharp_namespace")
                {
                    optIdx++;
                    SkipComments(tokens, ref optIdx);
                    if (optIdx < tokens.Count && tokens[optIdx].Text == "=")
                    {
                        optIdx++;
                        SkipComments(tokens, ref optIdx);
                        if (optIdx < tokens.Count && tokens[optIdx].Kind == TokenKind.String)
                        {
                            csharpNamespaceOpt = tokens[optIdx].Text;
                            i = optIdx;
                        }
                    }
                }
            }
        }

        var csharpNs = ProtocCSharpNaming.ResolveCSharpNamespace(csharpNamespaceOpt, protoPackage);

        // 第 2 遍：递归解析顶层与嵌套 message 定义
        var cursor = 0;
        var chain = new List<string>();
        ParseBlockMessages(filePath, tokens, ref cursor, isMessageBody: false, protoPackage, csharpNs, chain, messages, diagnostics, out _);
    }

    private static void ParseBlockMessages(
        string filePath,
        List<ProtoToken> tokens,
        ref int idx,
        bool isMessageBody,
        string protoPackage,
        string csharpNs,
        List<string> messageChain,
        List<DiscoveredProtoMessage> messages,
        List<ProtoBindingDiagnostic> diagnostics,
        out ProtoBindingAnnotation? bodyOptionAnnotation)
    {
        bodyOptionAnnotation = null;
        int? optProtoId = null;
        BindingRoutePlane? optPlane = null;
        bool? optAuth = null;
        var optLine = 0;

        var pendingComments = new StringBuilder();
        var pendingCommentLine = 0;

        while (idx < tokens.Count)
        {
            var tok = tokens[idx];

            if (tok.Kind == TokenKind.Comment)
            {
                if (pendingComments.Length > 0) pendingComments.Append('\n');
                else pendingCommentLine = tok.Line;
                pendingComments.Append(tok.Text);
                idx++;
                continue;
            }

            if (tok.Kind == TokenKind.Symbol && tok.Text == "}")
            {
                idx++; // 消费当前块右花括号
                break;
            }

            if (tok.Kind == TokenKind.Identifier && tok.Text == "message")
            {
                var msgLine = tok.Line;
                var leadingComment = pendingComments.ToString();
                var leadingLine = pendingCommentLine > 0 ? pendingCommentLine : msgLine;
                pendingComments.Clear();
                pendingCommentLine = 0;

                idx++;
                SkipComments(tokens, ref idx);
                if (idx >= tokens.Count || tokens[idx].Kind != TokenKind.Identifier)
                {
                    continue;
                }

                var msgName = tokens[idx].Text;
                idx++;

                // 收集 message Foo 与 '{' 之间或 '{' 同一行紧跟的注释（支持 message Foo { // @pixiu(16001) 写法）
                var headerComment = new StringBuilder();
                if (leadingComment.Length > 0) headerComment.Append(leadingComment);

                while (idx < tokens.Count && !(tokens[idx].Kind == TokenKind.Symbol && tokens[idx].Text == "{"))
                {
                    if (tokens[idx].Kind == TokenKind.Comment)
                    {
                        if (headerComment.Length > 0) headerComment.Append('\n');
                        headerComment.Append(tokens[idx].Text);
                    }
                    idx++;
                }

                if (idx < tokens.Count && tokens[idx].Text == "{")
                {
                    var braceLine = tokens[idx].Line;
                    idx++; // 消费 '{'
                    if (idx < tokens.Count && tokens[idx].Kind == TokenKind.Comment && tokens[idx].Line == braceLine)
                    {
                        if (headerComment.Length > 0) headerComment.Append('\n');
                        headerComment.Append(tokens[idx].Text);
                        idx++;
                    }
                }

                ProtoBindingAnnotation? commentAnnotation = null;
                if (ProtocCSharpNaming.TryParsePixiuCommentDirective(
                    headerComment.ToString(), filePath, leadingLine, out var parsedCommentAnn, out var commentErr))
                {
                    if (commentErr is not null) diagnostics.Add(commentErr);
                    commentAnnotation = parsedCommentAnn;
                }

                if (messageChain.Count >= 64)
                {
                    diagnostics.Add(new ProtoBindingDiagnostic(
                        "PIXIUPROTO002", true, filePath, msgLine,
                        $"消息 '{msgName}' 嵌套层级超过上限 (64)"));
                    SkipBalancedBraces(tokens, ref idx);
                    continue;
                }

                messageChain.Add(msgName);
                var relPath = string.Join(".", messageChain);
                var protoFullName = string.IsNullOrEmpty(protoPackage) ? relPath : $"{protoPackage}.{relPath}";
                var csharpFullType = ProtocCSharpNaming.ResolveCSharpFullTypeName(csharpNs, messageChain);

                var msgIndex = messages.Count;
                // 先占位以保持外层消息先于内层嵌套消息的自然声明顺序
                messages.Add(new DiscoveredProtoMessage(
                    filePath, msgLine, protoPackage, protoFullName, relPath, msgName, csharpNs, csharpFullType, null));

                ParseBlockMessages(
                    filePath, tokens, ref idx, isMessageBody: true, protoPackage, csharpNs,
                    messageChain, messages, diagnostics, out var childOptionAnnotation);

                messageChain.RemoveAt(messageChain.Count - 1);

                // Option 与 @pixiu 同时出现时校验协议号不能冲突，Option 优先
                ProtoBindingAnnotation? finalAnn = childOptionAnnotation ?? commentAnnotation;
                if (childOptionAnnotation is not null && commentAnnotation is not null &&
                    childOptionAnnotation.RawProtoId != commentAnnotation.RawProtoId)
                {
                    diagnostics.Add(new ProtoBindingDiagnostic(
                        "PIXIUPROTO002", true, filePath, msgLine,
                        $"消息 '{protoFullName}' 上的 option (pixiu.*) 协议号 ({childOptionAnnotation.RawProtoId}) 与 @pixiu 注释协议号 ({commentAnnotation.RawProtoId}) 不一致"));
                }

                messages[msgIndex] = messages[msgIndex] with { Annotation = finalAnn };
                continue;
            }

            // 在 message 体内识别 option (pixiu.msg) / (pixiu.msg_id) / (pixiu.route_plane) / (pixiu.requires_auth)
            if (isMessageBody && tok.Kind == TokenKind.Identifier && tok.Text == "option")
            {
                pendingComments.Clear();
                pendingCommentLine = 0;
                var optStartLine = tok.Line;
                idx++;
                TryParseMessageOption(
                    filePath, optStartLine, tokens, ref idx,
                    ref optProtoId, ref optPlane, ref optAuth, ref optLine, diagnostics);
                continue;
            }

            // 遇到 enum / oneof / service / extend 等其他带 '{ ... }' 的非 message 块时，整体跳过该花括号块（防止 oneof 内的字段或嵌套块干扰前导注释）
            if (tok.Kind == TokenKind.Identifier && tok.Text is "enum" or "oneof" or "service" or "extend")
            {
                pendingComments.Clear();
                pendingCommentLine = 0;
                idx++;
                SkipToEndOfBracedOrSemicolonConstruct(tokens, ref idx);
                continue;
            }

            // 普通字段、syntax、import、reserved 等语句：一旦遇到分号 ';' 或其他非注释语句，清空之前未关联到 message 的孤立注释
            if (tok.Kind == TokenKind.Symbol && tok.Text == "{")
            {
                pendingComments.Clear();
                pendingCommentLine = 0;
                idx++;
                SkipBalancedBraces(tokens, ref idx);
                continue;
            }

            if (tok.Kind == TokenKind.Symbol && tok.Text == ";")
            {
                pendingComments.Clear();
                pendingCommentLine = 0;
            }

            idx++;
        }

        if (isMessageBody && optProtoId.HasValue)
        {
            bodyOptionAnnotation = new ProtoBindingAnnotation(
                optProtoId.Value,
                optPlane ?? BindingRoutePlane.OuterBusiness,
                optAuth ?? true,
                filePath,
                optLine > 0 ? optLine : 1);
        }
    }

    private static void TryParseMessageOption(
        string filePath,
        int optStartLine,
        List<ProtoToken> tokens,
        ref int idx,
        ref int? optProtoId,
        ref BindingRoutePlane? optPlane,
        ref bool? optAuth,
        ref int optLine,
        List<ProtoBindingDiagnostic> diagnostics)
    {
        SkipComments(tokens, ref idx);
        if (idx >= tokens.Count || tokens[idx].Text != "(")
        {
            SkipUntilSemicolon(tokens, ref idx);
            return;
        }

        idx++; // '('
        var optNameBuilder = new StringBuilder();
        while (idx < tokens.Count && tokens[idx].Text != ")")
        {
            if (tokens[idx].Kind != TokenKind.Comment)
            {
                optNameBuilder.Append(tokens[idx].Text);
            }
            idx++;
        }
        if (idx < tokens.Count && tokens[idx].Text == ")") idx++;

        var optName = optNameBuilder.ToString().TrimStart('.');
        SkipComments(tokens, ref idx);

        // 支持 option (pixiu.msg).id = 16001; 链式子字段写法
        var subField = string.Empty;
        if (idx < tokens.Count && tokens[idx].Text == ".")
        {
            idx++;
            SkipComments(tokens, ref idx);
            if (idx < tokens.Count && tokens[idx].Kind == TokenKind.Identifier)
            {
                subField = tokens[idx].Text;
                idx++;
            }
        }

        SkipComments(tokens, ref idx);
        if (idx >= tokens.Count || tokens[idx].Text != "=")
        {
            SkipUntilSemicolon(tokens, ref idx);
            return;
        }
        idx++; // '='
        SkipComments(tokens, ref idx);

        var isPixiuAggregate = optName is "pixiu.msg" or "msg";
        var isPixiuId = optName is "pixiu.msg_id" or "msg_id" || (isPixiuAggregate && subField == "id");
        var isPixiuPlane = optName is "pixiu.route_plane" or "route_plane" || (isPixiuAggregate && subField == "plane");
        var isPixiuAuth = optName is "pixiu.requires_auth" or "requires_auth" || (isPixiuAggregate && subField == "auth");

        if (isPixiuAggregate && string.IsNullOrEmpty(subField) && idx < tokens.Count && tokens[idx].Text == "{")
        {
            optLine = optStartLine;
            idx++; // '{'
            while (idx < tokens.Count && tokens[idx].Text != "}")
            {
                if (tokens[idx].Kind == TokenKind.Comment ||
                    (tokens[idx].Kind == TokenKind.Symbol && tokens[idx].Text is "," or ";"))
                {
                    idx++;
                    continue;
                }

                if (tokens[idx].Kind != TokenKind.Identifier)
                {
                    idx++;
                    continue;
                }

                var fieldKey = tokens[idx].Text.ToLowerInvariant();
                idx++;
                SkipComments(tokens, ref idx);
                if (idx < tokens.Count && tokens[idx].Text is ":" or "=") idx++;
                SkipComments(tokens, ref idx);
                if (idx >= tokens.Count) break;

                var valTok = tokens[idx];
                idx++;
                ApplyOptionKeyValue(filePath, valTok.Line, fieldKey, valTok.Text, ref optProtoId, ref optPlane, ref optAuth, diagnostics);
            }
            if (idx < tokens.Count && tokens[idx].Text == "}") idx++;
            SkipUntilSemicolon(tokens, ref idx);
            return;
        }

        if (isPixiuId || isPixiuPlane || isPixiuAuth)
        {
            optLine = optStartLine;
            if (idx < tokens.Count)
            {
                var valTok = tokens[idx];
                idx++;
                var key = isPixiuId ? "id" : isPixiuPlane ? "plane" : "auth";
                ApplyOptionKeyValue(filePath, valTok.Line, key, valTok.Text, ref optProtoId, ref optPlane, ref optAuth, diagnostics);
            }
        }

        SkipUntilSemicolon(tokens, ref idx);
    }

    private static void ApplyOptionKeyValue(
        string filePath,
        int line,
        string key,
        string valText,
        ref int? optProtoId,
        ref BindingRoutePlane? optPlane,
        ref bool? optAuth,
        List<ProtoBindingDiagnostic> diagnostics)
    {
        switch (key)
        {
            case "id" or "msg_id" or "proto_id":
                if (int.TryParse(valText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var pid))
                {
                    optProtoId = pid;
                }
                else
                {
                    diagnostics.Add(new ProtoBindingDiagnostic("PIXIUPROTO002", true, filePath, line, $"option 协议号 '{valText}' 不是合法整数"));
                }
                break;

            case "plane" or "route_plane":
                if (ProtocCSharpNaming.TryParseRoutePlane(valText, out var pl))
                {
                    optPlane = pl;
                }
                else
                {
                    diagnostics.Add(new ProtoBindingDiagnostic("PIXIUPROTO002", true, filePath, line, $"option 路由平面 '{valText}' 无效"));
                }
                break;

            case "auth" or "requires_auth":
                if (bool.TryParse(valText, out var au))
                {
                    optAuth = au;
                }
                else
                {
                    diagnostics.Add(new ProtoBindingDiagnostic("PIXIUPROTO002", true, filePath, line, $"option 布尔值 '{valText}' 无效"));
                }
                break;
        }
    }

    private static void SkipComments(List<ProtoToken> tokens, ref int idx)
    {
        while (idx < tokens.Count && tokens[idx].Kind == TokenKind.Comment) idx++;
    }

    private static void SkipUntilSemicolon(List<ProtoToken> tokens, ref int idx)
    {
        var braceDepth = 0;
        while (idx < tokens.Count)
        {
            var t = tokens[idx++];
            if (t.Kind != TokenKind.Symbol) continue;
            if (t.Text == "{") braceDepth++;
            else if (t.Text == "}" && braceDepth > 0) braceDepth--;
            else if (t.Text == ";" && braceDepth == 0) break;
        }
    }

    private static void SkipToEndOfBracedOrSemicolonConstruct(List<ProtoToken> tokens, ref int idx)
    {
        while (idx < tokens.Count)
        {
            var t = tokens[idx++];
            if (t.Kind != TokenKind.Symbol) continue;
            if (t.Text == ";") return;
            if (t.Text == "{")
            {
                SkipBalancedBraces(tokens, ref idx);
                return;
            }
        }
    }

    private static void SkipBalancedBraces(List<ProtoToken> tokens, ref int idx)
    {
        var depth = 1;
        while (idx < tokens.Count && depth > 0)
        {
            var t = tokens[idx++];
            if (t.Kind != TokenKind.Symbol) continue;
            if (t.Text == "{") depth++;
            else if (t.Text == "}") depth--;
        }
    }

    private static string ReadQualifiedNameUntilSemicolon(List<ProtoToken> tokens, ref int i)
    {
        var sb = new StringBuilder();
        i++;
        while (i < tokens.Count)
        {
            var t = tokens[i];
            if (t.Kind == TokenKind.Symbol && t.Text == ";") break;
            if (t.Kind != TokenKind.Comment) sb.Append(t.Text);
            i++;
        }
        return sb.ToString().Trim();
    }

    private static List<ProtoToken> Tokenize(string src)
    {
        var list = new List<ProtoToken>(Math.Max(32, src.Length / 8));
        var line = 1;
        var i = 0;
        var n = src.Length;

        while (i < n)
        {
            var c = src[i];
            if (c == '\n')
            {
                line++;
                i++;
                continue;
            }
            if (char.IsWhiteSpace(c))
            {
                i++;
                continue;
            }

            // 单行注释 //
            if (c == '/' && i + 1 < n && src[i + 1] == '/')
            {
                var startLine = line;
                i += 2;
                var start = i;
                while (i < n && src[i] != '\n' && src[i] != '\r') i++;
                list.Add(new ProtoToken(TokenKind.Comment, src[start..i].Trim(), startLine));
                continue;
            }

            // 块注释 /* ... */
            if (c == '/' && i + 1 < n && src[i + 1] == '*')
            {
                var startLine = line;
                i += 2;
                var start = i;
                while (i + 1 < n && !(src[i] == '*' && src[i + 1] == '/'))
                {
                    if (src[i] == '\n') line++;
                    i++;
                }
                var len = Math.Max(0, i - start);
                list.Add(new ProtoToken(TokenKind.Comment, src.Substring(start, len).Trim(), startLine));
                i = Math.Min(n, i + 2);
                continue;
            }

            // 字符串字面量
            if (c is '"' or '\'')
            {
                var quote = c;
                var startLine = line;
                i++;
                var sb = new StringBuilder();
                while (i < n && src[i] != quote)
                {
                    if (src[i] == '\\' && i + 1 < n)
                    {
                        i++;
                        sb.Append(src[i]);
                    }
                    else
                    {
                        if (src[i] == '\n') line++;
                        sb.Append(src[i]);
                    }
                    i++;
                }
                if (i < n) i++;
                list.Add(new ProtoToken(TokenKind.String, sb.ToString(), startLine));
                continue;
            }

            // 数字（含负号或十六进制如 0x3E81）
            if (char.IsDigit(c) || (c == '-' && i + 1 < n && char.IsDigit(src[i + 1])))
            {
                var start = i++;
                while (i < n && (char.IsLetterOrDigit(src[i]) || src[i] == '_')) i++;
                list.Add(new ProtoToken(TokenKind.Number, src[start..i], line));
                continue;
            }

            // 标识符
            if (char.IsLetter(c) || c == '_')
            {
                var start = i++;
                while (i < n && (char.IsLetterOrDigit(src[i]) || src[i] == '_')) i++;
                list.Add(new ProtoToken(TokenKind.Identifier, src[start..i], line));
                continue;
            }

            // 单字符符号
            list.Add(new ProtoToken(TokenKind.Symbol, c.ToString(), line));
            i++;
        }

        return list;
    }
}
