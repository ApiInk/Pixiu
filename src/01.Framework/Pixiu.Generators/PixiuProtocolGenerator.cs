using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Pixiu.Generators;

/// <summary>
/// Pixiu 增量源生成器：在编译期自动扫描 <c>[PixiuMessage]</c> 与 <c>[PixiuHandler]</c>，
/// 生成零反射的路由表、对称强类型编解码槽（<c>PixiuPacketSerializer&lt;T&gt;</c>）、<c>StaticMessageDispatcher</c> 分发代码，
/// 以及按需条件生成的 Orleans 外围平面 <c>IOuterPacketHandlerRegistry</c> / <c>IServiceCollection</c> 强类型回包绑定。
/// </summary>
[Generator(LanguageNames.CSharp)]
public sealed class PixiuProtocolGenerator : IIncrementalGenerator
{
    private const string PixiuMessageAttrName = "Pixiu.Protocol.PixiuMessageAttribute";
    private const string PixiuHandlerAttrName = "Pixiu.Protocol.PixiuHandlerAttribute";
    private const string PixiuBinaryAttrName = "Pixiu.Protocol.PixiuBinaryAttribute";
    private const string PixiuProtocolModuleAttrName = "Pixiu.Protocol.PixiuProtocolModuleAttribute";
    private const string MemoryPackableAttrName = "MemoryPack.MemoryPackableAttribute";
    private const string MessagePackObjectAttrName = "MessagePack.MessagePackObjectAttribute";
    private const string ProtobufIMessageTypeName = "Google.Protobuf.IMessage";
    private const string PooledPacketTypeName = "Pixiu.Protocol.PooledPacket";

    private const string OuterRegistryTypeName = "Pixiu.Outer.Abstractions.IOuterPacketHandlerRegistry";
    private const string OuterContextTypeName = "Pixiu.Outer.Abstractions.OuterPacketContext";
    private const string OuterEnvelopeTypeName = "Pixiu.Outer.Abstractions.OuterPacketEnvelope";
    private const string OuterResponseTypeName = "Pixiu.Outer.Abstractions.OuterPacketResponse";
    private const string OuterReplyContextInterfaceName = "Pixiu.Outer.Abstractions.IOuterReplyContext";
    private const string ServiceCollectionTypeName = "Microsoft.Extensions.DependencyInjection.IServiceCollection";
    private const string ModuleInitializerAttrName = "System.Runtime.CompilerServices.ModuleInitializerAttribute";

    private static readonly DiagnosticDescriptor DuplicateMessageProtoId = new(
        id: "PIXIU001",
        title: "重复的协议消息号",
        messageFormat: "协议号 {0} 在 [PixiuMessage] 中被重复绑定到 '{1}' 与 '{2}'",
        category: "Pixiu.Protocol",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    private static readonly DiagnosticDescriptor DuplicateHandlerProtoId = new(
        id: "PIXIU002",
        title: "重复的协议处理器绑定",
        messageFormat: "处理器类 '{0}' 中存在多个绑定到协议号 {1} 的 [PixiuHandler] 方法（'{2}' 与 '{3}'）",
        category: "Pixiu.Protocol",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    private static readonly DiagnosticDescriptor UnresolvedDecoderOrProtoId = new(
        id: "PIXIU003",
        title: "无法解析协议号或解码器",
        messageFormat: "处理器方法 '{0}.{1}' 的消息类型 '{2}' 无法生成强类型绑定：{3}",
        category: "Pixiu.Protocol",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    private static readonly DiagnosticDescriptor InvalidHandlerSignature = new(
        id: "PIXIU004",
        title: "无效的 [PixiuHandler] 方法签名",
        messageFormat: "处理器方法 '{0}.{1}' 签名不受支持：必须返回 ValueTask、Task、ValueTask<TResponse> 或 Task<TResponse>，且参数为 (TContext, PooledPacket/OuterPacketEnvelope)、(TContext, TMessage) 或 (TContext, uint, TMessage)",
        category: "Pixiu.Protocol",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    private static readonly DiagnosticDescriptor UnresolvedResponseProtoOrEncoder = new(
        id: "PIXIU007",
        title: "无效的 [PixiuHandler] 自动回包类型",
        messageFormat: "处理器方法 '{0}.{1}' 的返回类型 '{2}' 无法生成自动回包：{3}",
        category: "Pixiu.Protocol",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    private static readonly DiagnosticDescriptor CrossPlaneHandlerMismatch = new(
        id: "PIXIU008",
        title: "[PixiuHandler] 协议路由平面与处理器上下文不匹配",
        messageFormat: "协议号 {0}（'{1}'）声明的路由平面为 {2}，但绑定在了 OuterPacketContext 外围业务处理器 '{3}.{4}' 上；默认网关路由不会将该协议转发至 Outer 集群",
        category: "Pixiu.Protocol",
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true);

    private enum DecoderKind : byte
    {
        None = 0,
        RawPacket = 1,
        ProtobufSpanParser = 2,
        ProtobufArrayParser = 3,
        StaticDecodeSpan = 4,
        StaticCodecProperty = 5,
        MemoryPackSpan = 6,
        MessagePackMemory = 7,
        RawOuterEnvelope = 8,
    }

    private enum EncoderKind : byte
    {
        None = 0,
        InstanceToBytes = 1,
        InstanceToByteArray = 2,
        ProtobufMessageExtensions = 3,
        InstanceSizeAndEncodeSpan = 4,
        StaticCodecProperty = 5,
        MemoryPackSerialize = 6,
        MessagePackSerialize = 7,
    }

    private enum ReplyKind : byte
    {
        Void = 0,
        RawOuterResponse = 1,
        TypedMessage = 2,
    }

    private readonly struct CompilationCapabilities
    {
        public readonly bool HasOuterAbstractions;
        public readonly bool HasDependencyInjection;
        public readonly bool HasModuleInitializer;
        public readonly string RegistryClassName;

        public CompilationCapabilities(bool hasOuter, bool hasDi, bool hasModuleInit, string registryClassName)
        {
            HasOuterAbstractions = hasOuter;
            HasDependencyInjection = hasDi;
            HasModuleInitializer = hasModuleInit;
            RegistryClassName = registryClassName;
        }
    }

    private sealed class MessageInfo
    {
        public readonly string TypeFullName;
        public readonly string TypeMetadataName;
        public readonly ushort ProtoId;
        public readonly int PlaneValue;
        public readonly bool RequiresAuth;
        public readonly bool IsPublic;
        public readonly EncoderKind Encoder;
        public readonly DecoderKind Decoder;
        public readonly Location? Location;

        public MessageInfo(
            string typeFullName,
            string typeMetadataName,
            ushort protoId,
            int planeValue,
            bool requiresAuth,
            bool isPublic,
            EncoderKind encoder,
            DecoderKind decoder,
            Location? location)
        {
            TypeFullName = typeFullName;
            TypeMetadataName = typeMetadataName;
            ProtoId = protoId;
            PlaneValue = planeValue;
            RequiresAuth = requiresAuth;
            IsPublic = isPublic;
            Encoder = encoder;
            Decoder = decoder;
            Location = location;
        }
    }

    private sealed class HandlerMethodInfo
    {
        public readonly string HandlerTypeFullName;
        public readonly string HandlerSafeName;
        public readonly string MethodName;
        public readonly string ContextTypeFullName;
        public readonly bool IsOuterPacketContext;
        public readonly bool ContextImplementsOuterReply;
        public readonly string MessageTypeFullName;
        public readonly string MessageShortName;
        public readonly ushort ProtoId;
        public readonly int ExplicitMsgPlaneValue;
        public readonly bool IsStatic;
        public readonly bool ReturnsTask;
        public readonly bool HasMessageIdParam;
        public readonly bool IsPublicBinding;
        public readonly DecoderKind Decoder;
        public readonly ReplyKind ReplyKind;
        public readonly string ReplyTypeFullName;
        public readonly string ReplyShortName;
        public readonly ushort ReplyProtoId;
        public readonly EncoderKind ReplyEncoder;
        public readonly bool ReplyIsValueType;
        public readonly bool ReplyIsNullableValueType;
        public readonly Location? Location;
        public readonly Diagnostic? Error;

        public HandlerMethodInfo(
            string handlerTypeFullName,
            string handlerSafeName,
            string methodName,
            string contextTypeFullName,
            bool isOuterPacketContext,
            bool contextImplementsOuterReply,
            string messageTypeFullName,
            string messageShortName,
            ushort protoId,
            bool isStatic,
            bool returnsTask,
            bool hasMessageIdParam,
            bool isPublicBinding,
            DecoderKind decoder,
            ReplyKind replyKind,
            string replyTypeFullName,
            string replyShortName,
            ushort replyProtoId,
            EncoderKind replyEncoder,
            bool replyIsValueType,
            bool replyIsNullableValueType,
            Location? location,
            Diagnostic? error = null,
            int explicitMsgPlaneValue = -1)
        {
            HandlerTypeFullName = handlerTypeFullName;
            HandlerSafeName = handlerSafeName;
            MethodName = methodName;
            ContextTypeFullName = contextTypeFullName;
            IsOuterPacketContext = isOuterPacketContext;
            ContextImplementsOuterReply = contextImplementsOuterReply;
            MessageTypeFullName = messageTypeFullName;
            MessageShortName = messageShortName;
            ProtoId = protoId;
            ExplicitMsgPlaneValue = explicitMsgPlaneValue;
            IsStatic = isStatic;
            ReturnsTask = returnsTask;
            HasMessageIdParam = hasMessageIdParam;
            IsPublicBinding = isPublicBinding;
            Decoder = decoder;
            ReplyKind = replyKind;
            ReplyTypeFullName = replyTypeFullName;
            ReplyShortName = replyShortName;
            ReplyProtoId = replyProtoId;
            ReplyEncoder = replyEncoder;
            ReplyIsValueType = replyIsValueType;
            ReplyIsNullableValueType = replyIsNullableValueType;
            Location = location;
            Error = error;
        }
    }

    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        // 1. 增量收集贴在类/结构体上的 [PixiuMessage]
        var typeMessages = context.SyntaxProvider.ForAttributeWithMetadataName(
                fullyQualifiedMetadataName: PixiuMessageAttrName,
                predicate: static (node, _) => node is TypeDeclarationSyntax,
                transform: static (ctx, _) => ExtractTypeMessages(ctx))
            .SelectMany(static (items, _) => items)
            .Collect();

        // 2. 收集本程序集与引用程序集的 [assembly: PixiuMessage(typeof(...), ...)] 以及当前编译单元引用的扩展能力（如 Outer / DI）
        var compilationMeta = context.CompilationProvider.Select(static (comp, _) =>
        {
            var asmMsgs = ExtractAssemblyMessages(comp.Assembly, comp);
            var refMsgs = ExtractReferencedAssemblyMessages(comp);
            var caps = new CompilationCapabilities(
                hasOuter: comp.GetTypeByMetadataName(OuterRegistryTypeName) is not null,
                hasDi: comp.GetTypeByMetadataName(ServiceCollectionTypeName) is not null,
                hasModuleInit: comp.GetTypeByMetadataName(ModuleInitializerAttrName) is not null,
                registryClassName: ResolveRegistryClassName(comp));
            return (AssemblyMessages: asmMsgs, ReferencedMessages: refMsgs, Capabilities: caps);
        });

        // 3. 增量收集贴在方法上的 [PixiuHandler]
        var handlers = context.SyntaxProvider.ForAttributeWithMetadataName(
                fullyQualifiedMetadataName: PixiuHandlerAttrName,
                predicate: static (node, _) => node is MethodDeclarationSyntax,
                transform: static (ctx, _) => ExtractHandlerMethod(ctx))
            .Collect();

        var combined = typeMessages.Combine(compilationMeta).Combine(handlers);

        context.RegisterSourceOutput(combined, static (spc, data) =>
        {
            var typeMsgs = data.Left.Left;
            var asmMsgs = data.Left.Right.AssemblyMessages;
            var refMsgs = data.Left.Right.ReferencedMessages;
            var caps = data.Left.Right.Capabilities;
            var handlerItems = data.Right;

            var allMessages = new List<MessageInfo>(typeMsgs.Length + asmMsgs.Length);
            allMessages.AddRange(typeMsgs);
            allMessages.AddRange(asmMsgs);

            if (allMessages.Count > 0)
            {
                EmitProtocolRegistry(spc, allMessages, caps);
            }

            if (handlerItems.Length > 0)
            {
                EmitHandlerBindings(spc, handlerItems, allMessages, refMsgs, caps);
            }
        });
    }

    private static ImmutableArray<MessageInfo> ExtractTypeMessages(GeneratorAttributeSyntaxContext ctx)
    {
        if (ctx.TargetSymbol is not INamedTypeSymbol typeSymbol ||
            ctx.TargetNode is InterfaceDeclarationSyntax ||
            typeSymbol.TypeKind is TypeKind.Error or TypeKind.Interface ||
            typeSymbol.IsGenericType)
        {
            return ImmutableArray<MessageInfo>.Empty;
        }

        var builder = ImmutableArray.CreateBuilder<MessageInfo>(ctx.Attributes.Length);
        var fullName = typeSymbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        var isPublic = IsEffectivelyPublic(typeSymbol);
        var encoder = DetectEncoder(typeSymbol);
        var decoder = DetectDecoder(typeSymbol);

        foreach (var attr in ctx.Attributes)
        {
            if (attr.ConstructorArguments.Length < 1) continue;
            var args = attr.ConstructorArguments;
            var offset = args[0].Value is INamedTypeSymbol ? 1 : 0;
            if (args.Length <= offset || args[offset].Value is not ushort protoId) continue;

            var plane = args.Length > offset + 1
                ? SafeToInt32(args[offset + 1], 3)
                : 3;
            var requiresAuth = args.Length <= offset + 2 || args[offset + 2].Value is not bool ra || ra;
            var loc = attr.ApplicationSyntaxReference?.GetSyntax().GetLocation() ?? ctx.TargetNode.GetLocation();

            builder.Add(new MessageInfo(
                fullName, typeSymbol.Name, protoId, plane, requiresAuth, isPublic, encoder, decoder, loc));
        }

        return builder.ToImmutable();
    }

    private static ImmutableArray<MessageInfo> ExtractAssemblyMessages(IAssemblySymbol targetAssembly, Compilation compilation)
    {
        var attrSym = compilation.GetTypeByMetadataName(PixiuMessageAttrName);
        if (attrSym is null) return ImmutableArray<MessageInfo>.Empty;

        var builder = ImmutableArray.CreateBuilder<MessageInfo>();
        AppendAssemblyMessageAttributes(targetAssembly, attrSym, builder);
        return builder.ToImmutable();
    }

    private static ImmutableArray<MessageInfo> ExtractReferencedAssemblyMessages(Compilation compilation)
    {
        var attrSym = compilation.GetTypeByMetadataName(PixiuMessageAttrName);
        if (attrSym is null) return ImmutableArray<MessageInfo>.Empty;

        var builder = ImmutableArray.CreateBuilder<MessageInfo>();
        foreach (var refAsm in compilation.SourceModule.ReferencedAssemblySymbols)
        {
            AppendAssemblyMessageAttributes(refAsm, attrSym, builder);
        }
        return builder.ToImmutable();
    }

    private static void AppendAssemblyMessageAttributes(
        IAssemblySymbol assemblySymbol,
        INamedTypeSymbol attrSym,
        ImmutableArray<MessageInfo>.Builder builder)
    {
        foreach (var attr in assemblySymbol.GetAttributes())
        {
            if (attr.AttributeClass is null) continue;
            var matches = SymbolEqualityComparer.Default.Equals(attr.AttributeClass, attrSym) ||
                          attr.AttributeClass.ToDisplayString() == PixiuMessageAttrName;
            if (!matches) continue;

            var args = attr.ConstructorArguments;
            if (args.Length < 2) continue;
            if (args[0].Value is not INamedTypeSymbol msgType ||
                msgType.TypeKind is TypeKind.Error or TypeKind.Interface ||
                msgType.IsGenericType) continue;
            if (args[1].Value is not ushort protoId) continue;

            var plane = args.Length > 2
                ? SafeToInt32(args[2], 3)
                : 3;
            var requiresAuth = args.Length <= 3 || args[3].Value is not bool ra || ra;
            var loc = attr.ApplicationSyntaxReference?.GetSyntax().GetLocation();

            builder.Add(new MessageInfo(
                msgType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                msgType.Name,
                protoId,
                plane,
                requiresAuth,
                IsEffectivelyPublic(msgType),
                DetectEncoder(msgType),
                DetectDecoder(msgType),
                loc));
        }
    }

    private static string ResolveRegistryClassName(Compilation compilation)
    {
        foreach (var attr in compilation.Assembly.GetAttributes())
        {
            if (attr.AttributeClass?.ToDisplayString() != PixiuProtocolModuleAttrName) continue;
            if (attr.ConstructorArguments.Length >= 1 &&
                attr.ConstructorArguments[0].Value is string moduleName &&
                !string.IsNullOrWhiteSpace(moduleName))
            {
                return $"PixiuGeneratedProtocol_{SanitizeModuleSuffix(moduleName)}";
            }
        }

        // 若当前引用的上游程序集已导出 public 的 Pixiu.Protocol.Generated.PixiuGeneratedProtocol，
        // 自动附加本程序集后缀以避免多模块同时声明 [PixiuMessage] 时触发 CS0436 同名冲突
        foreach (var refAsm in compilation.SourceModule.ReferencedAssemblySymbols)
        {
            var existing = refAsm.GetTypeByMetadataName("Pixiu.Protocol.Generated.PixiuGeneratedProtocol");
            if (existing is { DeclaredAccessibility: Accessibility.Public })
            {
                return $"PixiuGeneratedProtocol_{SanitizeModuleSuffix(compilation.AssemblyName ?? "Module")}";
            }
        }

        return "PixiuGeneratedProtocol";
    }

    private static string SanitizeModuleSuffix(string raw)
    {
        var sb = new StringBuilder(raw.Length);
        foreach (var ch in raw)
        {
            if (char.IsLetterOrDigit(ch))
            {
                sb.Append(ch);
            }
            else if (sb.Length > 0 && sb[sb.Length - 1] != '_')
            {
                sb.Append('_');
            }
        }
        return sb.Length > 0 ? sb.ToString().TrimEnd('_') : "Module";
    }

    private static HandlerMethodInfo ExtractHandlerMethod(GeneratorAttributeSyntaxContext ctx)
    {
        var method = (IMethodSymbol)ctx.TargetSymbol;
        var containing = method.ContainingType;
        var loc = ctx.TargetNode.GetLocation();
        if (containing is null)
        {
            return new HandlerMethodInfo("", "", method.Name, "", false, false, "", "", 0,
                method.IsStatic, false, false, false, DecoderKind.None, ReplyKind.Void, "", "", 0, EncoderKind.None, false, false, loc,
                Diagnostic.Create(InvalidHandlerSignature, loc, "<global>", method.Name));
        }

        var handlerFullName = containing.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        var handlerSafeName = BuildSafeIdentifier(containing);

        if (method.IsGenericMethod || containing.IsGenericType || containing.TypeKind == TypeKind.Interface)
        {
            return new HandlerMethodInfo(handlerFullName, handlerSafeName, method.Name, "", false, false, "", "", 0,
                method.IsStatic, false, false, false, DecoderKind.None, ReplyKind.Void, "", "", 0, EncoderKind.None, false, false, loc,
                Diagnostic.Create(InvalidHandlerSignature, loc, containing.Name, method.Name));
        }

        ushort explicitProtoId = 0;
        if (ctx.Attributes.Length > 0 &&
            ctx.Attributes[0].ConstructorArguments.Length >= 1 &&
            ctx.Attributes[0].ConstructorArguments[0].Value is ushort pid)
        {
            explicitProtoId = pid;
        }

        // 1. 解析返回类型：ValueTask / Task / ValueTask<TReply> / Task<TReply>
        var retType = method.ReturnType;
        var retDisplay = retType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        var returnsVoidValueTask = retDisplay == "global::System.Threading.Tasks.ValueTask";
        var returnsVoidTask = retDisplay == "global::System.Threading.Tasks.Task";

        var returnsTask = returnsVoidTask;
        var replyKind = ReplyKind.Void;
        var replyTypeFullName = string.Empty;
        var replyShortName = string.Empty;
        ushort replyProtoId = 0;
        var replyEncoder = EncoderKind.None;
        var replyIsValueType = false;
        var replyIsNullableValueType = false;

        if (!returnsVoidValueTask && !returnsVoidTask)
        {
            if (retType is INamedTypeSymbol { IsGenericType: true, TypeArguments.Length: 1 } genericRet)
            {
                var defName = genericRet.ConstructedFrom.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
                var isGenericValueTask = defName == "global::System.Threading.Tasks.ValueTask<TResult>";
                var isGenericTask = defName == "global::System.Threading.Tasks.Task<TResult>";
                if (!isGenericValueTask && !isGenericTask)
                {
                    return MakeError(Diagnostic.Create(InvalidHandlerSignature, loc, containing.Name, method.Name));
                }

                returnsTask = isGenericTask;
                var rawReplyArg = genericRet.TypeArguments[0].WithNullableAnnotation(NullableAnnotation.NotAnnotated);

                // 解包 Nullable<TStruct>（即 ValueTask<MyBinaryRes?> 值类型可空返回）
                if (rawReplyArg is INamedTypeSymbol { IsGenericType: true } nullableCandidate &&
                    nullableCandidate.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T)
                {
                    replyIsNullableValueType = true;
                    rawReplyArg = nullableCandidate.TypeArguments[0];
                }

                replyIsValueType = rawReplyArg.IsValueType;
                replyShortName = rawReplyArg.Name;
                replyTypeFullName = rawReplyArg.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);

                if (rawReplyArg.ToDisplayString() == OuterResponseTypeName)
                {
                    replyKind = ReplyKind.RawOuterResponse;
                }
                else
                {
                    replyKind = ReplyKind.TypedMessage;
                    replyProtoId = TryReadMessageAttributeProtoId(rawReplyArg);
                    replyEncoder = DetectEncoder(rawReplyArg);
                }
            }
            else
            {
                return MakeError(Diagnostic.Create(InvalidHandlerSignature, loc, containing.Name, method.Name));
            }
        }

        // 2. 校验参数签名：(TContext, PooledPacket/OuterPacketEnvelope) / (TContext, TMessage) / (TContext, uint, TMessage)
        var parms = method.Parameters;
        if (parms.Length is not (2 or 3))
        {
            return MakeError(Diagnostic.Create(InvalidHandlerSignature, loc, containing.Name, method.Name));
        }

        var ctxType = parms[0].Type;
        var ctxFullName = ctxType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        var ctxPlainName = ctxType.ToDisplayString();
        var isOuterCtx = ctxPlainName == OuterContextTypeName;
        var implementsOuterReply = isOuterCtx || ctxType.AllInterfaces.Any(static i => i.ToDisplayString() == OuterReplyContextInterfaceName);

        var hasMsgId = parms.Length == 3;
        if (hasMsgId && parms[1].Type.SpecialType != SpecialType.System_UInt32)
        {
            return MakeError(Diagnostic.Create(InvalidHandlerSignature, loc, containing.Name, method.Name));
        }

        var msgParamType = parms[hasMsgId ? 2 : 1].Type;
        var msgFullName = msgParamType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        var msgPlainName = msgParamType.ToDisplayString();
        var isPublicBinding = IsEffectivelyPublic(containing) && IsEffectivelyPublic(ctxType);

        // 原始 PooledPacket 或 OuterPacketEnvelope 处理器
        if (!hasMsgId && (msgPlainName == PooledPacketTypeName || msgPlainName == OuterEnvelopeTypeName))
        {
            var rawKind = msgPlainName == OuterEnvelopeTypeName ? DecoderKind.RawOuterEnvelope : DecoderKind.RawPacket;
            if (explicitProtoId == 0)
            {
                return new HandlerMethodInfo(
                    handlerFullName, handlerSafeName, method.Name, ctxFullName, isOuterCtx, implementsOuterReply,
                    msgFullName, msgParamType.Name, 0, method.IsStatic, returnsTask, false, isPublicBinding, rawKind,
                    replyKind, replyTypeFullName, replyShortName, replyProtoId, replyEncoder, replyIsValueType, replyIsNullableValueType, loc,
                    Diagnostic.Create(UnresolvedDecoderOrProtoId, loc, containing.Name, method.Name, msgParamType.Name,
                        $"原始 {msgParamType.Name} 处理器必须显式指定 [PixiuHandler(protoId)]"));
            }

            return new HandlerMethodInfo(
                handlerFullName, handlerSafeName, method.Name, ctxFullName, isOuterCtx, implementsOuterReply,
                msgFullName, msgParamType.Name, explicitProtoId, method.IsStatic, returnsTask, false, isPublicBinding, rawKind,
                replyKind, replyTypeFullName, replyShortName, replyProtoId, replyEncoder, replyIsValueType, replyIsNullableValueType, loc);
        }

        // 强类型消息处理器：自动推导协议号（若省略）并探测解码路径
        var attrInfo = TryReadMessageAttribute(msgParamType);
        var resolvedProtoId = explicitProtoId != 0
            ? explicitProtoId
            : attrInfo.ProtoId;

        var decoder = DetectDecoder(msgParamType);
        if (decoder == DecoderKind.None)
        {
            return new HandlerMethodInfo(
                handlerFullName, handlerSafeName, method.Name, ctxFullName, isOuterCtx, implementsOuterReply,
                msgFullName, msgParamType.Name, resolvedProtoId, method.IsStatic, returnsTask, hasMsgId, isPublicBinding, DecoderKind.None,
                replyKind, replyTypeFullName, replyShortName, replyProtoId, replyEncoder, replyIsValueType, replyIsNullableValueType, loc,
                Diagnostic.Create(UnresolvedDecoderOrProtoId, loc, containing.Name, method.Name, msgParamType.Name,
                    "未找到可用的静态解码入口，请标注 [PixiuBinary] / [MemoryPackable] / [MessagePackObject]，或提供 Google.Protobuf 的 Parser.ParseFrom、static Decode(ReadOnlySpan<byte>) 或 static Codec"),
                explicitMsgPlaneValue: attrInfo.PlaneValue);
        }

        return new HandlerMethodInfo(
            handlerFullName, handlerSafeName, method.Name, ctxFullName, isOuterCtx, implementsOuterReply,
            msgFullName, msgParamType.Name, resolvedProtoId, method.IsStatic, returnsTask, hasMsgId, isPublicBinding, decoder,
            replyKind, replyTypeFullName, replyShortName, replyProtoId, replyEncoder, replyIsValueType, replyIsNullableValueType, loc,
            explicitMsgPlaneValue: attrInfo.PlaneValue);

        HandlerMethodInfo MakeError(Diagnostic diag) =>
            new(handlerFullName, handlerSafeName, method.Name, "", false, false, "", "", explicitProtoId,
                method.IsStatic, false, false, false, DecoderKind.None, ReplyKind.Void, "", "", 0, EncoderKind.None, false, false, loc, diag);
    }

    private static ushort TryReadMessageAttributeProtoId(ITypeSymbol msgType) =>
        TryReadMessageAttribute(msgType).ProtoId;

    private static (ushort ProtoId, int PlaneValue) TryReadMessageAttribute(ITypeSymbol msgType)
    {
        foreach (var attr in msgType.GetAttributes())
        {
            if (attr.AttributeClass?.ToDisplayString() != PixiuMessageAttrName) continue;
            var args = attr.ConstructorArguments;
            if (args.Length >= 1 && args[0].Value is ushort pid)
            {
                var plane = args.Length >= 2 ? SafeToInt32(args[1], 3) : 3;
                return (pid, plane);
            }
            if (args.Length >= 2 && args[1].Value is ushort pid2)
            {
                var plane = args.Length >= 3 ? SafeToInt32(args[2], 3) : 3;
                return (pid2, plane);
            }
        }
        return (0, -1);
    }

    private static int SafeToInt32(TypedConstant tc, int fallback)
    {
        if (tc.Kind == TypedConstantKind.Error || tc.Value is null) return fallback;
        return tc.Value switch
        {
            byte v => v,
            sbyte v => v,
            short v => v,
            ushort v => v,
            int v => v,
            uint v => unchecked((int)v),
            long v => unchecked((int)v),
            ulong v => unchecked((int)v),
            _ => fallback,
        };
    }

    private static DecoderKind DetectDecoder(ITypeSymbol msgType)
    {
        // 1. 优先识别 Google.Protobuf 静态 Parser.ParseFrom(ReadOnlySpan<byte>) 或 ParseFrom(byte[])
        foreach (var member in msgType.GetMembers("Parser"))
        {
            if (!member.IsStatic || member.DeclaredAccessibility != Accessibility.Public) continue;
            ITypeSymbol? parserType = member switch
            {
                IPropertySymbol p => p.Type,
                IFieldSymbol f => f.Type,
                _ => null,
            };
            if (parserType is null) continue;

            var hasArrayOverload = false;
            foreach (var pm in parserType.GetMembers("ParseFrom").OfType<IMethodSymbol>())
            {
                if (pm.DeclaredAccessibility != Accessibility.Public || pm.Parameters.Length != 1) continue;
                var pType = pm.Parameters[0].Type.ToDisplayString();
                if (pType == "System.ReadOnlySpan<byte>") return DecoderKind.ProtobufSpanParser;
                if (pType == "byte[]") hasArrayOverload = true;
            }
            if (hasArrayOverload) return DecoderKind.ProtobufArrayParser;
        }

        // 2. 识别贴了 [PixiuBinary] 的同编译单元类型（将由 PixiuBinaryGenerator 生成 static Decode(ReadOnlySpan<byte>)）
        foreach (var attr in msgType.GetAttributes())
        {
            if (attr.AttributeClass?.ToDisplayString() == PixiuBinaryAttrName)
            {
                return DecoderKind.StaticDecodeSpan;
            }
        }

        // 3. 识别静态方法 static TMessage Decode(ReadOnlySpan<byte>)
        foreach (var m in msgType.GetMembers("Decode").OfType<IMethodSymbol>())
        {
            if (!m.IsStatic || m.DeclaredAccessibility != Accessibility.Public || m.Parameters.Length != 1) continue;
            if (m.Parameters[0].Type.ToDisplayString() == "System.ReadOnlySpan<byte>")
            {
                return DecoderKind.StaticDecodeSpan;
            }
        }

        // 4. 识别静态属性/字段 Codec（具备 Decode(ReadOnlySpan<byte>) 方法，如 IBinaryMessageCodec<T>）
        foreach (var member in msgType.GetMembers("Codec"))
        {
            if (!member.IsStatic || member.DeclaredAccessibility != Accessibility.Public) continue;
            ITypeSymbol? codecType = member switch
            {
                IPropertySymbol p => p.Type,
                IFieldSymbol f => f.Type,
                _ => null,
            };
            if (codecType is null) continue;

            foreach (var cm in codecType.GetMembers("Decode").OfType<IMethodSymbol>())
            {
                if (cm.DeclaredAccessibility == Accessibility.Public &&
                    cm.Parameters.Length == 1 &&
                    cm.Parameters[0].Type.ToDisplayString() == "System.ReadOnlySpan<byte>")
                {
                    return DecoderKind.StaticCodecProperty;
                }
            }
        }

        // 5. 自动识别 MemoryPack（[MemoryPackable]）与 MessagePack-CSharp（[MessagePackObject]）生态
        foreach (var attr in msgType.GetAttributes())
        {
            var attrName = attr.AttributeClass?.ToDisplayString();
            if (attrName == MemoryPackableAttrName)
            {
                return DecoderKind.MemoryPackSpan;
            }
            if (attrName == MessagePackObjectAttrName)
            {
                return DecoderKind.MessagePackMemory;
            }
        }

        return DecoderKind.None;
    }

    private static EncoderKind DetectEncoder(ITypeSymbol msgType)
    {
        // 1. 贴了 [PixiuBinary] 的同编译单元类型（PixiuBinaryGenerator 会生成 public byte[] ToBytes()）
        foreach (var attr in msgType.GetAttributes())
        {
            if (attr.AttributeClass?.ToDisplayString() == PixiuBinaryAttrName)
            {
                return EncoderKind.InstanceToBytes;
            }
        }

        // 2. 实例无参 byte[] ToBytes() 或 byte[] ToByteArray()
        var hasGetEncodedSize = false;
        var hasEncodeSpan = false;
        foreach (var m in msgType.GetMembers().OfType<IMethodSymbol>())
        {
            if (m.IsStatic || m.DeclaredAccessibility != Accessibility.Public) continue;

            if (m.Parameters.Length == 0 && m.ReturnType.ToDisplayString() == "byte[]")
            {
                if (m.Name == "ToBytes") return EncoderKind.InstanceToBytes;
                if (m.Name == "ToByteArray") return EncoderKind.InstanceToByteArray;
            }

            if (m.Name == "GetEncodedSize" && m.Parameters.Length == 0 && m.ReturnType.SpecialType == SpecialType.System_Int32)
            {
                hasGetEncodedSize = true;
            }

            if (m.Name == "Encode" &&
                m.Parameters.Length == 1 &&
                m.Parameters[0].Type.ToDisplayString() == "System.Span<byte>" &&
                m.ReturnType.SpecialType == SpecialType.System_Int32)
            {
                hasEncodeSpan = true;
            }
        }

        // 3. Google.Protobuf.IMessage（标准 protoc 生成类通过 Google.Protobuf.MessageExtensions.ToByteArray 编码）
        if (msgType.AllInterfaces.Any(static i => i.ToDisplayString() == ProtobufIMessageTypeName))
        {
            return EncoderKind.ProtobufMessageExtensions;
        }

        // 4. 实例 GetEncodedSize() + Encode(Span<byte>)
        if (hasGetEncodedSize && hasEncodeSpan)
        {
            return EncoderKind.InstanceSizeAndEncodeSpan;
        }

        // 5. 静态属性/字段 Codec（实现 IBinaryMessageCodec<T>）
        foreach (var member in msgType.GetMembers("Codec"))
        {
            if (!member.IsStatic || member.DeclaredAccessibility != Accessibility.Public) continue;
            ITypeSymbol? codecType = member switch
            {
                IPropertySymbol p => p.Type,
                IFieldSymbol f => f.Type,
                _ => null,
            };
            if (codecType is null) continue;

            var implementsCodec = codecType.AllInterfaces.Any(static i =>
                i.OriginalDefinition.ToDisplayString() == "Pixiu.Protocol.IBinaryMessageCodec<TMessage>");
            if (implementsCodec)
            {
                return EncoderKind.StaticCodecProperty;
            }

            foreach (var cm in codecType.GetMembers("Encode").OfType<IMethodSymbol>())
            {
                if (cm.DeclaredAccessibility == Accessibility.Public &&
                    cm.Parameters.Length == 2 &&
                    cm.Parameters[0].Type.ToDisplayString() == "System.Span<byte>")
                {
                    return EncoderKind.StaticCodecProperty;
                }
            }
        }

        // 6. MemoryPack（[MemoryPackable]）与 MessagePack-CSharp（[MessagePackObject]）
        foreach (var attr in msgType.GetAttributes())
        {
            var attrName = attr.AttributeClass?.ToDisplayString();
            if (attrName == MemoryPackableAttrName)
            {
                return EncoderKind.MemoryPackSerialize;
            }
            if (attrName == MessagePackObjectAttrName)
            {
                return EncoderKind.MessagePackSerialize;
            }
        }

        return EncoderKind.None;
    }

    private static string BuildEncodeExpression(EncoderKind encoder, string typeFullName, string valueExpr) =>
        encoder switch
        {
            EncoderKind.InstanceToBytes => $"{valueExpr}.ToBytes()",
            EncoderKind.InstanceToByteArray => $"{valueExpr}.ToByteArray()",
            EncoderKind.ProtobufMessageExtensions => $"global::Google.Protobuf.MessageExtensions.ToByteArray({valueExpr})",
            EncoderKind.InstanceSizeAndEncodeSpan => $"EncodeSpanSized_{SanitizeSymbolExpr(typeFullName)}(in {valueExpr})",
            EncoderKind.StaticCodecProperty => $"global::Pixiu.Protocol.PixiuCodecBufferHelper.EncodeWithCodec({typeFullName}.Codec, in {valueExpr})",
            EncoderKind.MemoryPackSerialize => $"global::MemoryPack.MemoryPackSerializer.Serialize(in {valueExpr})",
            EncoderKind.MessagePackSerialize => $"global::MessagePack.MessagePackSerializer.Serialize({valueExpr})",
            _ => throw new InvalidOperationException("Unexpected encoder kind."),
        };

    private static string BuildEncodeInlineLambdaBody(EncoderKind encoder, string typeFullName, string paramVar) =>
        encoder switch
        {
            EncoderKind.InstanceToBytes => $"{paramVar}.ToBytes()",
            EncoderKind.InstanceToByteArray => $"{paramVar}.ToByteArray()",
            EncoderKind.ProtobufMessageExtensions => $"global::Google.Protobuf.MessageExtensions.ToByteArray({paramVar})",
            EncoderKind.InstanceSizeAndEncodeSpan =>
                $"{{ var __b = new byte[{paramVar}.GetEncodedSize()]; var __n = {paramVar}.Encode(__b); return __n == __b.Length ? __b : __b[..__n]; }}",
            EncoderKind.StaticCodecProperty => $"global::Pixiu.Protocol.PixiuCodecBufferHelper.EncodeWithCodec({typeFullName}.Codec, in {paramVar})",
            EncoderKind.MemoryPackSerialize => $"global::MemoryPack.MemoryPackSerializer.Serialize(in {paramVar})",
            EncoderKind.MessagePackSerialize => $"global::MessagePack.MessagePackSerializer.Serialize({paramVar})",
            _ => throw new InvalidOperationException("Unexpected encoder kind."),
        };

    private static string BuildMemoryDecodeExpression(DecoderKind decoder, string typeFullName, string memoryVar) =>
        decoder switch
        {
            DecoderKind.ProtobufSpanParser => $"{typeFullName}.Parser.ParseFrom({memoryVar}.Span)",
            DecoderKind.ProtobufArrayParser => $"{typeFullName}.Parser.ParseFrom({memoryVar}.ToArray())",
            DecoderKind.StaticDecodeSpan => $"{typeFullName}.Decode({memoryVar}.Span)",
            DecoderKind.StaticCodecProperty => $"{typeFullName}.Codec.Decode({memoryVar}.Span)",
            DecoderKind.MemoryPackSpan => $"global::MemoryPack.MemoryPackSerializer.Deserialize<{typeFullName}>({memoryVar}.Span)!",
            DecoderKind.MessagePackMemory => $"global::MessagePack.MessagePackSerializer.Deserialize<{typeFullName}>({memoryVar})!",
            _ => throw new InvalidOperationException("Unexpected decoder kind."),
        };

    private static string BuildByteArrayDecodeExpression(DecoderKind decoder, string typeFullName, string arrayExpr) =>
        decoder switch
        {
            DecoderKind.ProtobufSpanParser => $"{typeFullName}.Parser.ParseFrom((global::System.ReadOnlySpan<byte>){arrayExpr})",
            DecoderKind.ProtobufArrayParser => $"{typeFullName}.Parser.ParseFrom({arrayExpr})",
            DecoderKind.StaticDecodeSpan => $"{typeFullName}.Decode((global::System.ReadOnlySpan<byte>){arrayExpr})",
            DecoderKind.StaticCodecProperty => $"{typeFullName}.Codec.Decode((global::System.ReadOnlySpan<byte>){arrayExpr})",
            DecoderKind.MemoryPackSpan => $"global::MemoryPack.MemoryPackSerializer.Deserialize<{typeFullName}>((global::System.ReadOnlySpan<byte>){arrayExpr})!",
            DecoderKind.MessagePackMemory => $"global::MessagePack.MessagePackSerializer.Deserialize<{typeFullName}>((global::System.ReadOnlyMemory<byte>){arrayExpr})!",
            _ => throw new InvalidOperationException("Unexpected decoder kind."),
        };

    private static string SanitizeSymbolExpr(string fullName)
    {
        var sb = new StringBuilder(fullName.Length);
        foreach (var ch in fullName)
        {
            sb.Append(char.IsLetterOrDigit(ch) ? ch : '_');
        }
        return sb.ToString();
    }

    private static void EmitProtocolRegistry(
        SourceProductionContext spc,
        List<MessageInfo> messages,
        CompilationCapabilities caps)
    {
        var byProtoId = new Dictionary<ushort, MessageInfo>(messages.Count);
        var uniqueMessages = new List<MessageInfo>(messages.Count);
        var allPublic = true;

        foreach (var msg in messages)
        {
            if (byProtoId.TryGetValue(msg.ProtoId, out var existing))
            {
                if (existing.TypeFullName != msg.TypeFullName)
                {
                    spc.ReportDiagnostic(Diagnostic.Create(
                        DuplicateMessageProtoId,
                        msg.Location,
                        msg.ProtoId,
                        existing.TypeMetadataName,
                        msg.TypeMetadataName));
                }
                continue;
            }

            byProtoId[msg.ProtoId] = msg;
            uniqueMessages.Add(msg);
            if (!msg.IsPublic) allPublic = false;
        }

        uniqueMessages.Sort(static (a, b) => a.ProtoId.CompareTo(b.ProtoId));

        var registryClassName = string.IsNullOrEmpty(caps.RegistryClassName)
            ? "PixiuGeneratedProtocol"
            : caps.RegistryClassName;
        var visibility = allPublic ? "public" : "internal";
        var sb = new StringBuilder(4096);
        sb.AppendLine("// <auto-generated/>");
        sb.AppendLine("#nullable enable");
        sb.AppendLine("using System;");
        sb.AppendLine("using System.Collections.Generic;");
        sb.AppendLine("using System.Runtime.CompilerServices;");
        sb.AppendLine("using Pixiu.Protocol;");
        sb.AppendLine();
        sb.AppendLine("namespace Pixiu.Protocol.Generated;");
        sb.AppendLine();
        sb.AppendLine("/// <summary>");
        sb.AppendLine("/// 由 Pixiu.Generators 自动生成的零反射协议注册表、对称编解码入口与双平面路由表。");
        sb.AppendLine("/// </summary>");
        sb.AppendLine($"{visibility} static partial class {registryClassName}");
        sb.AppendLine("{");
        sb.AppendLine($"    /// <summary>本程序集通过 [PixiuMessage] 注册的协议消息总数。</summary>");
        sb.AppendLine($"    public const int RegisteredMessageCount = {uniqueMessages.Count};");
        sb.AppendLine("    private static int _initialized;");
        sb.AppendLine();
        sb.AppendLine("    private static class ProtoIdCache<TMessage>");
        sb.AppendLine("    {");
        sb.AppendLine("        public static ushort Id;");
        sb.AppendLine("        public static bool IsRegistered;");
        sb.AppendLine("    }");
        sb.AppendLine();

        if (caps.HasModuleInitializer)
        {
            sb.AppendLine("    [ModuleInitializer]");
            sb.AppendLine("    internal static void InitializePixiuProtocolModule() => EnsureInitialized();");
            sb.AppendLine();
        }

        sb.AppendLine($"    static {registryClassName}() => EnsureInitialized();");
        sb.AppendLine();
        sb.AppendLine("    /// <summary>幂等确保本程序集所有 [PixiuMessage] 的协议号与零反射编解码器已注册就绪。</summary>");
        sb.AppendLine("    public static void EnsureInitialized()");
        sb.AppendLine("    {");
        sb.AppendLine("        if (global::System.Threading.Interlocked.Exchange(ref _initialized, 1) != 0) return;");
        foreach (var m in uniqueMessages)
        {
            var reqAuth = m.RequiresAuth ? "true" : "false";
            sb.AppendLine($"        ProtoIdCache<{m.TypeFullName}>.Id = {m.ProtoId};");
            sb.AppendLine($"        ProtoIdCache<{m.TypeFullName}>.IsRegistered = true;");

            var encArg = m.Encoder == EncoderKind.None
                ? "null"
                : m.Encoder == EncoderKind.InstanceSizeAndEncodeSpan
                    ? $"static (in {m.TypeFullName} msg) => {BuildEncodeInlineLambdaBody(m.Encoder, m.TypeFullName, "msg")}"
                    : $"static (in {m.TypeFullName} msg) => {BuildEncodeInlineLambdaBody(m.Encoder, m.TypeFullName, "msg")}";

            var decArg = m.Decoder is DecoderKind.None or DecoderKind.RawPacket or DecoderKind.RawOuterEnvelope
                ? "null"
                : $"static (global::System.ReadOnlyMemory<byte> mem) => {BuildMemoryDecodeExpression(m.Decoder, m.TypeFullName, "mem")}";

            sb.AppendLine($"        global::Pixiu.Protocol.PixiuPacketSerializer<{m.TypeFullName}>.Register({m.ProtoId}, (RoutePlane){m.PlaneValue}, {reqAuth}, {encArg}, {decArg});");
        }
        sb.AppendLine("    }");
        sb.AppendLine();
        sb.AppendLine("    /// <summary>在 O(1) 时间内零反射获取强类型消息对应的协议号；未注册时返回 false。</summary>");
        sb.AppendLine("    [MethodImpl(MethodImplOptions.AggressiveInlining)]");
        sb.AppendLine("    public static bool TryGetProtoId<TMessage>(out ushort protoId)");
        sb.AppendLine("    {");
        sb.AppendLine("        protoId = ProtoIdCache<TMessage>.Id;");
        sb.AppendLine("        return ProtoIdCache<TMessage>.IsRegistered;");
        sb.AppendLine("    }");
        sb.AppendLine();
        sb.AppendLine("    /// <summary>在 O(1) 时间内零反射获取强类型消息对应的协议号；未注册时抛出异常。</summary>");
        sb.AppendLine("    [MethodImpl(MethodImplOptions.AggressiveInlining)]");
        sb.AppendLine("    public static ushort GetProtoId<TMessage>()");
        sb.AppendLine("    {");
        sb.AppendLine("        if (ProtoIdCache<TMessage>.IsRegistered) return ProtoIdCache<TMessage>.Id;");
        sb.AppendLine("        throw new InvalidOperationException($\"Message type '{typeof(TMessage).FullName}' is not annotated with [PixiuMessage].\");");
        sb.AppendLine("    }");
        sb.AppendLine();
        sb.AppendLine("    /// <summary>零反射将已注册强类型消息编码为字节数组并同时输出其协议号。</summary>");
        sb.AppendLine("    [MethodImpl(MethodImplOptions.AggressiveInlining)]");
        sb.AppendLine("    public static byte[] EncodeToBytes<TMessage>(in TMessage message, out ushort protoId) =>");
        sb.AppendLine("        global::Pixiu.Protocol.PixiuPacketSerializer<TMessage>.Encode(in message, out protoId);");
        sb.AppendLine();
        sb.AppendLine("    /// <summary>零反射将已注册强类型消息编码为字节数组。</summary>");
        sb.AppendLine("    [MethodImpl(MethodImplOptions.AggressiveInlining)]");
        sb.AppendLine("    public static byte[] EncodeToBytes<TMessage>(in TMessage message) =>");
        sb.AppendLine("        global::Pixiu.Protocol.PixiuPacketSerializer<TMessage>.Encode(in message, out _);");
        sb.AppendLine();
        sb.AppendLine("    /// <summary>零反射从字节内存解码出已注册强类型消息实例。</summary>");
        sb.AppendLine("    [MethodImpl(MethodImplOptions.AggressiveInlining)]");
        sb.AppendLine("    public static TMessage Decode<TMessage>(ReadOnlyMemory<byte> payload) =>");
        sb.AppendLine("        global::Pixiu.Protocol.PixiuPacketSerializer<TMessage>.Decode(payload);");
        sb.AppendLine();
        sb.AppendLine("    /// <summary>按协议号零反射快速查询路由规则。</summary>");
        sb.AppendLine("    public static bool TryGetRoute(ushort protoId, out ProtoRouteRule rule)");
        sb.AppendLine("    {");
        sb.AppendLine("        switch (protoId)");
        sb.AppendLine("        {");
        foreach (var m in uniqueMessages)
        {
            var reqAuth = m.RequiresAuth ? "true" : "false";
            sb.AppendLine($"            case {m.ProtoId}: rule = new ProtoRouteRule({m.ProtoId}, (RoutePlane){m.PlaneValue}, {reqAuth}); return true;");
        }
        sb.AppendLine("            default: rule = default; return false;");
        sb.AppendLine("        }");
        sb.AppendLine("    }");
        sb.AppendLine();
        sb.AppendLine("    /// <summary>按协议号反查对应的消息 CLR 类型（便于调试日志与抓包追踪）。</summary>");
        sb.AppendLine("    public static bool TryGetMessageType(ushort protoId, out Type? messageType)");
        sb.AppendLine("    {");
        sb.AppendLine("        switch (protoId)");
        sb.AppendLine("        {");
        foreach (var m in uniqueMessages)
        {
            sb.AppendLine($"            case {m.ProtoId}: messageType = typeof({m.TypeFullName}); return true;");
        }
        sb.AppendLine("            default: messageType = null; return false;");
        sb.AppendLine("        }");
        sb.AppendLine("    }");
        sb.AppendLine();
        sb.AppendLine("    /// <summary>构建已预填充全部 [PixiuMessage] 规则并可选叠加单号覆盖与号段区间覆盖的不可变 <see cref=\"ProtoRouteTable\"/>。</summary>");
        sb.AppendLine("    public static ProtoRouteTable CreateRouteTable(");
        sb.AppendLine("        IEnumerable<ProtoRouteRule>? overrides = null,");
        sb.AppendLine("        IEnumerable<ProtoRouteRangeRule>? rangeOverrides = null)");
        sb.AppendLine("    {");
        sb.AppendLine($"        var rules = new List<ProtoRouteRule>({uniqueMessages.Count});");
        foreach (var m in uniqueMessages)
        {
            var reqAuth = m.RequiresAuth ? "true" : "false";
            sb.AppendLine($"        rules.Add(new ProtoRouteRule({m.ProtoId}, (RoutePlane){m.PlaneValue}, {reqAuth}));");
        }
        sb.AppendLine("        if (overrides is not null) rules.AddRange(overrides);");
        sb.AppendLine("        return new ProtoRouteTable(rules, rangeOverrides);");
        sb.AppendLine("    }");
        sb.AppendLine("}");

        spc.AddSource("PixiuProtocolRegistry.g.cs", sb.ToString());
    }

    private static void EmitHandlerBindings(
        SourceProductionContext spc,
        ImmutableArray<HandlerMethodInfo> handlers,
        List<MessageInfo> allMessages,
        ImmutableArray<MessageInfo> referencedMessages,
        CompilationCapabilities caps)
    {
        var msgTypeToInfo = new Dictionary<string, MessageInfo>(StringComparer.Ordinal);
        var protoIdToInfo = new Dictionary<ushort, MessageInfo>();
        foreach (var m in allMessages)
        {
            if (!msgTypeToInfo.ContainsKey(m.TypeFullName))
            {
                msgTypeToInfo[m.TypeFullName] = m;
            }
            if (!protoIdToInfo.ContainsKey(m.ProtoId))
            {
                protoIdToInfo[m.ProtoId] = m;
            }
        }

        foreach (var m in referencedMessages)
        {
            if (!msgTypeToInfo.ContainsKey(m.TypeFullName))
            {
                msgTypeToInfo[m.TypeFullName] = m;
            }
            if (!protoIdToInfo.ContainsKey(m.ProtoId))
            {
                protoIdToInfo[m.ProtoId] = m;
            }
        }

        var groups = new Dictionary<(string HandlerType, string ContextType), List<HandlerMethodInfo>>();

        foreach (var h in handlers)
        {
            if (h.Error is not null)
            {
                spc.ReportDiagnostic(h.Error);
                continue;
            }

            // 1. 解析上行请求协议号
            var protoId = h.ProtoId;
            if (protoId == 0 && msgTypeToInfo.TryGetValue(h.MessageTypeFullName, out var reqMsgInfo))
            {
                protoId = reqMsgInfo.ProtoId;
            }

            if (protoId == 0)
            {
                spc.ReportDiagnostic(Diagnostic.Create(
                    UnresolvedDecoderOrProtoId,
                    h.Location,
                    h.HandlerSafeName,
                    h.MethodName,
                    h.MessageShortName,
                    "未显式指定协议号且该消息类型未标注 [PixiuMessage]"));
                continue;
            }

            // 2. 校验强类型返回值（ValueTask<TResponse> / Task<TResponse>）的 Outer 依赖与回包协议号/编码器（PIXIU007）
            var replyProtoId = h.ReplyProtoId;
            if (h.ReplyKind != ReplyKind.Void && !caps.HasOuterAbstractions)
            {
                spc.ReportDiagnostic(Diagnostic.Create(
                    UnresolvedResponseProtoOrEncoder,
                    h.Location,
                    h.HandlerSafeName,
                    h.MethodName,
                    h.ReplyShortName,
                    "带返回值的 [PixiuHandler] 仅在引用了 Pixiu.Outer.Abstractions（或 Pixiu.Outer.Orleans）的外围业务工程中受支持"));
                continue;
            }

            if (h.ReplyKind == ReplyKind.TypedMessage)
            {
                if (replyProtoId == 0 && msgTypeToInfo.TryGetValue(h.ReplyTypeFullName, out var resMsgInfo))
                {
                    replyProtoId = resMsgInfo.ProtoId;
                }

                if (replyProtoId == 0)
                {
                    spc.ReportDiagnostic(Diagnostic.Create(
                        UnresolvedResponseProtoOrEncoder,
                        h.Location,
                        h.HandlerSafeName,
                        h.MethodName,
                        h.ReplyShortName,
                        "返回类型未标注 [PixiuMessage]（无法推导应答协议号 ReplyProtoId）"));
                    continue;
                }

                if (h.ReplyEncoder == EncoderKind.None)
                {
                    spc.ReportDiagnostic(Diagnostic.Create(
                        UnresolvedResponseProtoOrEncoder,
                        h.Location,
                        h.HandlerSafeName,
                        h.MethodName,
                        h.ReplyShortName,
                        "返回类型未找到可用的出站编码入口（请标注 [PixiuBinary] / [MemoryPackable] / [MessagePackObject]，实现 Google.Protobuf.IMessage，或提供 ToBytes() / GetEncodedSize()+Encode(Span<byte>) / static Codec）"));
                    continue;
                }
            }

            // 3. 编译期防呆告警（PIXIU008）：当处理器绑定在 OuterPacketContext 上，但协议声明为非 OuterBusiness 路由平面时发出编译期警告
            var effectivePlaneValue = -1;
            var effectiveTypeName = h.MessageShortName;
            if (protoIdToInfo.TryGetValue(protoId, out var boundInfo))
            {
                effectivePlaneValue = boundInfo.PlaneValue;
                effectiveTypeName = boundInfo.TypeMetadataName;
            }
            else if (h.ExplicitMsgPlaneValue >= 0)
            {
                effectivePlaneValue = h.ExplicitMsgPlaneValue;
            }

            if (h.IsOuterPacketContext && effectivePlaneValue >= 0 && effectivePlaneValue != 3)
            {
                var planeName = effectivePlaneValue switch
                {
                    1 => "GatewayLocal",
                    2 => "BattleRealtime",
                    0 => "Unknown",
                    _ => effectivePlaneValue.ToString(),
                };
                spc.ReportDiagnostic(Diagnostic.Create(
                    CrossPlaneHandlerMismatch,
                    h.Location,
                    protoId,
                    effectiveTypeName,
                    planeName,
                    h.HandlerSafeName,
                    h.MethodName));
            }

            var resolved = (protoId == h.ProtoId && replyProtoId == h.ReplyProtoId)
                ? h
                : new HandlerMethodInfo(
                    h.HandlerTypeFullName, h.HandlerSafeName, h.MethodName, h.ContextTypeFullName,
                    h.IsOuterPacketContext, h.ContextImplementsOuterReply, h.MessageTypeFullName, h.MessageShortName,
                    protoId, h.IsStatic, h.ReturnsTask, h.HasMessageIdParam, h.IsPublicBinding, h.Decoder,
                    h.ReplyKind, h.ReplyTypeFullName, h.ReplyShortName, replyProtoId, h.ReplyEncoder,
                    h.ReplyIsValueType, h.ReplyIsNullableValueType, h.Location);

            var key = (resolved.HandlerTypeFullName, resolved.ContextTypeFullName);
            if (!groups.TryGetValue(key, out var list))
            {
                list = new List<HandlerMethodInfo>();
                groups[key] = list;
            }
            list.Add(resolved);
        }

        if (groups.Count == 0) return;

        var sbCore = new StringBuilder(4096);
        var hasCoreOutput = false;
        sbCore.AppendLine("// <auto-generated/>");
        sbCore.AppendLine("#nullable enable");
        sbCore.AppendLine("using System;");
        sbCore.AppendLine("using System.Runtime.CompilerServices;");
        sbCore.AppendLine("using System.Threading.Tasks;");
        sbCore.AppendLine("using Pixiu.Protocol;");
        sbCore.AppendLine();
        sbCore.AppendLine("namespace Pixiu.Protocol.Generated;");
        sbCore.AppendLine();

        var sbOuter = new StringBuilder(4096);
        var hasOuterOutput = false;
        if (caps.HasOuterAbstractions)
        {
            sbOuter.AppendLine("// <auto-generated/>");
            sbOuter.AppendLine("#nullable enable");
            sbOuter.AppendLine("using System;");
            sbOuter.AppendLine("using System.Buffers;");
            sbOuter.AppendLine("using System.Runtime.CompilerServices;");
            sbOuter.AppendLine("using System.Threading.Tasks;");
            sbOuter.AppendLine("using Pixiu.Outer.Abstractions;");
            sbOuter.AppendLine("using Pixiu.Protocol;");
            sbOuter.AppendLine();
            sbOuter.AppendLine("namespace Pixiu.Protocol.Generated;");
            sbOuter.AppendLine();
        }

        var usedClassNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var kv in groups)
        {
            var list = kv.Value;
            var seen = new Dictionary<ushort, HandlerMethodInfo>();
            var validList = new List<HandlerMethodInfo>(list.Count);
            var isPublic = true;
            var allStatic = true;

            foreach (var h in list)
            {
                if (seen.TryGetValue(h.ProtoId, out var prev))
                {
                    spc.ReportDiagnostic(Diagnostic.Create(
                        DuplicateHandlerProtoId,
                        h.Location,
                        h.HandlerSafeName,
                        h.ProtoId,
                        prev.MethodName,
                        h.MethodName));
                    continue;
                }
                seen[h.ProtoId] = h;
                validList.Add(h);
                if (!h.IsPublicBinding) isPublic = false;
                if (!h.IsStatic) allStatic = false;
            }

            if (validList.Count == 0) continue;
            validList.Sort(static (a, b) => a.ProtoId.CompareTo(b.ProtoId));

            var first = validList[0];
            var visibility = isPublic ? "public" : "internal";
            var baseName = $"PixiuGeneratedHandlers_{first.HandlerSafeName}";
            var className = baseName;
            var suffix = 1;
            while (!usedClassNames.Add(className))
            {
                className = $"{baseName}_{suffix++}";
            }

            // A. 生成通用 StaticMessageDispatcher<TContext> 绑定（针对无返回值且非 RawOuterEnvelope 的方法）
            var voidPacketMethods = validList
                .Where(static m => m.ReplyKind == ReplyKind.Void && m.Decoder != DecoderKind.RawOuterEnvelope)
                .ToList();

            if (voidPacketMethods.Count > 0)
            {
                hasCoreOutput = true;
                var voidAllStatic = voidPacketMethods.All(static m => m.IsStatic);
                sbCore.AppendLine($"{visibility} static partial class {className}");
                sbCore.AppendLine("{");

                var instanceParam = voidAllStatic ? "" : $", {first.HandlerTypeFullName} handler";
                var methodName = voidAllStatic
                    ? $"Register{first.HandlerSafeName}Handlers"
                    : "RegisterGeneratedHandlers";

                sbCore.AppendLine($"    /// <summary>将 {first.HandlerSafeName} 中的无返回值 [PixiuHandler] 自动注册至 <see cref=\"StaticMessageDispatcher{{TContext}}\"/>（零反射）。</summary>");
                sbCore.AppendLine($"    public static StaticMessageDispatcher<{first.ContextTypeFullName}> {methodName}(");
                sbCore.AppendLine($"        this StaticMessageDispatcher<{first.ContextTypeFullName}> dispatcher{instanceParam})");
                sbCore.AppendLine("    {");
                foreach (var h in voidPacketMethods)
                {
                    var invokeExpr = BuildPooledPacketInvokeExpression(h, "ctx", "pkt");
                    sbCore.AppendLine($"        dispatcher.RegisterRaw({h.ProtoId}, (ctx, pkt) => {invokeExpr});");
                }
                sbCore.AppendLine("        return dispatcher;");
                sbCore.AppendLine("    }");
                sbCore.AppendLine();

                var dispatchParams = voidAllStatic
                    ? $"{first.ContextTypeFullName} context, PooledPacket packet, out ValueTask task"
                    : $"this {first.HandlerTypeFullName} handler, {first.ContextTypeFullName} context, PooledPacket packet, out ValueTask task";
                sbCore.AppendLine($"    /// <summary>使用编译期静态 switch 表直接分发 {first.HandlerSafeName} 的协议（零字典查询、零反射）。</summary>");
                sbCore.AppendLine("    [MethodImpl(MethodImplOptions.AggressiveInlining)]");
                sbCore.AppendLine($"    public static bool TryDispatchGenerated({dispatchParams})");
                sbCore.AppendLine("    {");
                sbCore.AppendLine("        switch (packet.ProtoId)");
                sbCore.AppendLine("        {");
                foreach (var h in voidPacketMethods)
                {
                    var invokeExpr = BuildPooledPacketInvokeExpression(h, "context", "packet");
                    sbCore.AppendLine($"            case {h.ProtoId}: task = {invokeExpr}; return true;");
                }
                sbCore.AppendLine("            default: task = ValueTask.CompletedTask; return false;");
                sbCore.AppendLine("        }");
                sbCore.AppendLine("    }");
                sbCore.AppendLine("}");
                sbCore.AppendLine();
            }

            // B. 按需生成 Orleans Outer 平面 IOuterPacketHandlerRegistry & IServiceCollection 零反射绑定
            if (caps.HasOuterAbstractions)
            {
                hasOuterOutput = true;
                EmitOuterGroupBindings(sbOuter, className, visibility, first, validList, allStatic, caps.HasDependencyInjection);
            }
        }

        if (hasCoreOutput)
        {
            spc.AddSource("PixiuHandlerBindings.g.cs", sbCore.ToString());
        }

        if (hasOuterOutput)
        {
            spc.AddSource("PixiuOuterHandlerBindings.g.cs", sbOuter.ToString());
        }
    }

    private static void EmitOuterGroupBindings(
        StringBuilder sb,
        string className,
        string visibility,
        HandlerMethodInfo first,
        List<HandlerMethodInfo> validList,
        bool allStatic,
        bool hasDi)
    {
        sb.AppendLine($"{visibility} static partial class {className}");
        sb.AppendLine("{");

        // 发射每个需要 GetEncodedSize()+Encode(Span<byte>) 的辅助静态方法
        var emittedSpanEncoders = new HashSet<string>(StringComparer.Ordinal);
        foreach (var h in validList)
        {
            if (h.ReplyKind == ReplyKind.TypedMessage &&
                h.ReplyEncoder == EncoderKind.InstanceSizeAndEncodeSpan &&
                emittedSpanEncoders.Add(h.ReplyTypeFullName))
            {
                var helperName = $"EncodeSpanSized_{SanitizeSymbolExpr(h.ReplyTypeFullName)}";
                sb.AppendLine($"    private static byte[] {helperName}(in {h.ReplyTypeFullName} msg)");
                sb.AppendLine("    {");
                sb.AppendLine("        var buf = new byte[msg.GetEncodedSize()];");
                sb.AppendLine("        var n = msg.Encode(buf);");
                sb.AppendLine("        return n == buf.Length ? buf : buf[..n];");
                sb.AppendLine("    }");
                sb.AppendLine();
            }
        }

        if (first.IsOuterPacketContext)
        {
            // 1a. 标准 OuterPacketContext 零配置直连注册
            var instParam = allStatic ? "" : $", {first.HandlerTypeFullName} handler";
            var regMethodName = allStatic
                ? $"Register{first.HandlerSafeName}OuterHandlers"
                : "RegisterGeneratedOuterHandlers";

            sb.AppendLine($"    /// <summary>将 {first.HandlerSafeName} 中的全部 [PixiuHandler] 自动包装为 <see cref=\"IOuterPacketHandler\"/> 并注册至外围协议注册表（零反射、自动解码请求与自动编码回包）。</summary>");
            sb.AppendLine($"    public static TRegistry {regMethodName}<TRegistry>(this TRegistry registry{instParam})");
            sb.AppendLine("        where TRegistry : global::Pixiu.Outer.Abstractions.IOuterPacketHandlerRegistry");
            sb.AppendLine("    {");
            sb.AppendLine("        if (registry is null) throw new ArgumentNullException(nameof(registry));");
            if (!allStatic)
            {
                sb.AppendLine("        if (handler is null) throw new ArgumentNullException(nameof(handler));");
            }

            foreach (var h in validList)
            {
                var invokerName = $"InvokeOuter_{h.ProtoId}_{h.MethodName}";
                var callArgs = h.IsStatic ? "ctx" : "handler, ctx";
                sb.AppendLine($"        registry.Register({h.ProtoId}, new global::Pixiu.Outer.Abstractions.DelegateOuterPacketHandler(ctx => {invokerName}({callArgs})));");
            }
            sb.AppendLine("        return registry;");
            sb.AppendLine("    }");
            sb.AppendLine();

            // 1b. 生成 Orleans Silo IServiceCollection 一键 DI 注入扩展
            if (hasDi)
            {
                var diMethodName = $"Add{first.HandlerSafeName}OuterHandlers";
                if (allStatic)
                {
                    sb.AppendLine($"    /// <summary>将静态处理器 {first.HandlerSafeName} 的全部外围业务协议自动挂载到 Orleans Silo DI 容器。</summary>");
                    sb.AppendLine($"    public static global::Microsoft.Extensions.DependencyInjection.IServiceCollection {diMethodName}(");
                    sb.AppendLine("        this global::Microsoft.Extensions.DependencyInjection.IServiceCollection services)");
                    sb.AppendLine("    {");
                    sb.AppendLine("        if (services is null) throw new ArgumentNullException(nameof(services));");
                    sb.AppendLine($"        services.Add(global::Microsoft.Extensions.DependencyInjection.ServiceDescriptor.Singleton<global::Pixiu.Outer.Abstractions.IOuterPacketHandlerRegistrar>(new StaticOuterRegistrar()));");
                    sb.AppendLine("        return services;");
                    sb.AppendLine("    }");
                    sb.AppendLine();
                    sb.AppendLine("    private sealed class StaticOuterRegistrar : global::Pixiu.Outer.Abstractions.IOuterPacketHandlerRegistrar");
                    sb.AppendLine("    {");
                    sb.AppendLine($"        public void Register(global::Pixiu.Outer.Abstractions.IOuterPacketHandlerRegistry registry) => registry.{regMethodName}();");
                    sb.AppendLine("    }");
                    sb.AppendLine();
                }
                else
                {
                    sb.AppendLine($"    /// <summary>将 {first.HandlerSafeName} 作为单例服务注册到 Orleans Silo DI 容器（自动解析其构造函数依赖）并自动绑定全部 [PixiuHandler] 到 <see cref=\"IOuterPacketHandlerRegistry\"/>。</summary>");
                    sb.AppendLine($"    public static global::Microsoft.Extensions.DependencyInjection.IServiceCollection {diMethodName}(");
                    sb.AppendLine("        this global::Microsoft.Extensions.DependencyInjection.IServiceCollection services)");
                    sb.AppendLine("    {");
                    sb.AppendLine("        if (services is null) throw new ArgumentNullException(nameof(services));");
                    sb.AppendLine("        var hasHandler = false;");
                    sb.AppendLine("        for (var i = 0; i < services.Count; i++)");
                    sb.AppendLine("        {");
                    sb.AppendLine($"            if (services[i].ServiceType == typeof({first.HandlerTypeFullName})) {{ hasHandler = true; break; }}");
                    sb.AppendLine("        }");
                    sb.AppendLine("        if (!hasHandler)");
                    sb.AppendLine("        {");
                    sb.AppendLine($"            services.Add(global::Microsoft.Extensions.DependencyInjection.ServiceDescriptor.Singleton<{first.HandlerTypeFullName}, {first.HandlerTypeFullName}>());");
                    sb.AppendLine("        }");
                    sb.AppendLine("        services.Add(global::Microsoft.Extensions.DependencyInjection.ServiceDescriptor.Singleton<global::Pixiu.Outer.Abstractions.IOuterPacketHandlerRegistrar>(");
                    sb.AppendLine($"            sp => new InstanceOuterRegistrar(({first.HandlerTypeFullName})sp.GetService(typeof({first.HandlerTypeFullName}))!)));");
                    sb.AppendLine("        return services;");
                    sb.AppendLine("    }");
                    sb.AppendLine();
                    sb.AppendLine($"    /// <summary>使用外部预构造的 {first.HandlerSafeName} 实例将其全部 [PixiuHandler] 挂载到 Orleans Silo DI 容器。</summary>");
                    sb.AppendLine("    public static global::Microsoft.Extensions.DependencyInjection.IServiceCollection AddOuterPacketHandlers(");
                    sb.AppendLine("        this global::Microsoft.Extensions.DependencyInjection.IServiceCollection services,");
                    sb.AppendLine($"        {first.HandlerTypeFullName} handler)");
                    sb.AppendLine("    {");
                    sb.AppendLine("        if (services is null) throw new ArgumentNullException(nameof(services));");
                    sb.AppendLine("        if (handler is null) throw new ArgumentNullException(nameof(handler));");
                    sb.AppendLine("        services.Add(global::Microsoft.Extensions.DependencyInjection.ServiceDescriptor.Singleton(handler));");
                    sb.AppendLine("        services.Add(global::Microsoft.Extensions.DependencyInjection.ServiceDescriptor.Singleton<global::Pixiu.Outer.Abstractions.IOuterPacketHandlerRegistrar>(new InstanceOuterRegistrar(handler)));");
                    sb.AppendLine("        return services;");
                    sb.AppendLine("    }");
                    sb.AppendLine();
                    sb.AppendLine($"    private sealed class InstanceOuterRegistrar({first.HandlerTypeFullName} handler) : global::Pixiu.Outer.Abstractions.IOuterPacketHandlerRegistrar");
                    sb.AppendLine("    {");
                    sb.AppendLine("        public void Register(global::Pixiu.Outer.Abstractions.IOuterPacketHandlerRegistry registry) => registry.RegisterGeneratedOuterHandlers(handler);");
                    sb.AppendLine("    }");
                    sb.AppendLine();
                }
            }

            foreach (var h in validList)
            {
                EmitSingleOuterInvoker(sb, h, customCtxFactoryMode: 0);
            }
        }
        else
        {
            // 2. 自定义业务 TContext（非 OuterPacketContext）：生成同步与异步上下文工厂重载
            var instParam = allStatic ? "" : $", {first.HandlerTypeFullName} handler";
            var regMethodName = allStatic
                ? $"Register{first.HandlerSafeName}OuterHandlers"
                : "RegisterGeneratedOuterHandlers";

            sb.AppendLine($"    /// <summary>通过同步上下文转换工厂将采用自定义上下文 <c>{first.ContextTypeFullName}</c> 的 [PixiuHandler] 注册至外围协议注册表。</summary>");
            sb.AppendLine($"    public static TRegistry {regMethodName}<TRegistry>(");
            sb.AppendLine($"        this TRegistry registry{instParam},");
            sb.AppendLine($"        Func<global::Pixiu.Outer.Abstractions.OuterPacketContext, {first.ContextTypeFullName}> contextFactory)");
            sb.AppendLine("        where TRegistry : global::Pixiu.Outer.Abstractions.IOuterPacketHandlerRegistry");
            sb.AppendLine("    {");
            sb.AppendLine("        if (registry is null) throw new ArgumentNullException(nameof(registry));");
            if (!allStatic)
            {
                sb.AppendLine("        if (handler is null) throw new ArgumentNullException(nameof(handler));");
            }
            sb.AppendLine("        if (contextFactory is null) throw new ArgumentNullException(nameof(contextFactory));");
            foreach (var h in validList)
            {
                var invokerName = $"InvokeOuterSyncCtx_{h.ProtoId}_{h.MethodName}";
                var callArgs = h.IsStatic ? "outerCtx, contextFactory" : "handler, outerCtx, contextFactory";
                sb.AppendLine($"        registry.Register({h.ProtoId}, new global::Pixiu.Outer.Abstractions.DelegateOuterPacketHandler(outerCtx => {invokerName}({callArgs})));");
            }
            sb.AppendLine("        return registry;");
            sb.AppendLine("    }");
            sb.AppendLine();

            sb.AppendLine($"    /// <summary>通过异步上下文构建工厂（如前置加载玩家聚合根）将采用自定义上下文 <c>{first.ContextTypeFullName}</c> 的 [PixiuHandler] 注册至外围协议注册表。</summary>");
            sb.AppendLine($"    public static TRegistry {regMethodName}<TRegistry>(");
            sb.AppendLine($"        this TRegistry registry{instParam},");
            sb.AppendLine($"        Func<global::Pixiu.Outer.Abstractions.OuterPacketContext, global::System.Threading.CancellationToken, ValueTask<{first.ContextTypeFullName}>> asyncContextFactory)");
            sb.AppendLine("        where TRegistry : global::Pixiu.Outer.Abstractions.IOuterPacketHandlerRegistry");
            sb.AppendLine("    {");
            sb.AppendLine("        if (registry is null) throw new ArgumentNullException(nameof(registry));");
            if (!allStatic)
            {
                sb.AppendLine("        if (handler is null) throw new ArgumentNullException(nameof(handler));");
            }
            sb.AppendLine("        if (asyncContextFactory is null) throw new ArgumentNullException(nameof(asyncContextFactory));");
            foreach (var h in validList)
            {
                var invokerName = $"InvokeOuterAsyncCtx_{h.ProtoId}_{h.MethodName}";
                var callArgs = h.IsStatic ? "outerCtx, asyncContextFactory" : "handler, outerCtx, asyncContextFactory";
                sb.AppendLine($"        registry.Register({h.ProtoId}, new global::Pixiu.Outer.Abstractions.DelegateOuterPacketHandler(outerCtx => {invokerName}({callArgs})));");
            }
            sb.AppendLine("        return registry;");
            sb.AppendLine("    }");
            sb.AppendLine();

            foreach (var h in validList)
            {
                EmitSingleOuterInvoker(sb, h, customCtxFactoryMode: 1);
                EmitSingleOuterInvoker(sb, h, customCtxFactoryMode: 2);
            }
        }

        sb.AppendLine("}");
        sb.AppendLine();
    }

    /// <param name="customCtxFactoryMode">0 = 标准 OuterPacketContext；1 = 同步 contextFactory；2 = 异步 asyncContextFactory。</param>
    private static void EmitSingleOuterInvoker(StringBuilder sb, HandlerMethodInfo h, int customCtxFactoryMode)
    {
        var methodPrefix = customCtxFactoryMode switch
        {
            0 => "InvokeOuter",
            1 => "InvokeOuterSyncCtx",
            _ => "InvokeOuterAsyncCtx",
        };
        var invokerName = $"{methodPrefix}_{h.ProtoId}_{h.MethodName}";
        var handlerParam = h.IsStatic ? "" : $"{h.HandlerTypeFullName} handler, ";
        var factoryParam = customCtxFactoryMode switch
        {
            1 => $", Func<global::Pixiu.Outer.Abstractions.OuterPacketContext, {h.ContextTypeFullName}> contextFactory",
            2 => $", Func<global::Pixiu.Outer.Abstractions.OuterPacketContext, global::System.Threading.CancellationToken, ValueTask<{h.ContextTypeFullName}>> asyncContextFactory",
            _ => "",
        };

        sb.AppendLine($"    private static async ValueTask<global::Pixiu.Outer.Abstractions.OuterPacketResponse> {invokerName}(");
        sb.AppendLine($"        {handlerParam}global::Pixiu.Outer.Abstractions.OuterPacketContext outerCtx{factoryParam})");
        sb.AppendLine("    {");

        string ctxVar;
        if (customCtxFactoryMode == 0)
        {
            ctxVar = "outerCtx";
        }
        else if (customCtxFactoryMode == 1)
        {
            sb.AppendLine("        var userCtx = contextFactory(outerCtx);");
            ctxVar = "userCtx";
        }
        else
        {
            sb.AppendLine("        var userCtx = await asyncContextFactory(outerCtx, outerCtx.CancellationToken).ConfigureAwait(false);");
            ctxVar = "userCtx";
        }

        var target = h.IsStatic ? h.HandlerTypeFullName : "handler";
        var needsPooledPacketCleanup = h.Decoder == DecoderKind.RawPacket;

        if (needsPooledPacketCleanup)
        {
            sb.AppendLine("        var rawBytes = outerCtx.Envelope.Payload ?? Array.Empty<byte>();");
            sb.AppendLine("        var rented = rawBytes.Length > 0 ? ArrayPool<byte>.Shared.Rent(rawBytes.Length) : null;");
            sb.AppendLine("        if (rented is not null) rawBytes.AsSpan().CopyTo(rented);");
            sb.AppendLine("        using var rawPkt = new PooledPacket(outerCtx.Envelope.ProtoId, outerCtx.Envelope.MessageId, rented, rawBytes.Length);");
        }

        string callExpr;
        if (h.Decoder == DecoderKind.RawPacket)
        {
            callExpr = $"{target}.{h.MethodName}({ctxVar}, rawPkt)";
        }
        else if (h.Decoder == DecoderKind.RawOuterEnvelope)
        {
            callExpr = $"{target}.{h.MethodName}({ctxVar}, outerCtx.Envelope)";
        }
        else
        {
            sb.AppendLine("        var payloadBytes = outerCtx.Envelope.Payload ?? Array.Empty<byte>();");
            var decodeExpr = BuildByteArrayDecodeExpression(h.Decoder, h.MessageTypeFullName, "payloadBytes");
            callExpr = h.HasMessageIdParam
                ? $"{target}.{h.MethodName}({ctxVar}, outerCtx.Envelope.MessageId, {decodeExpr})"
                : $"{target}.{h.MethodName}({ctxVar}, {decodeExpr})";
        }

        switch (h.ReplyKind)
        {
            case ReplyKind.Void:
                sb.AppendLine($"        await {callExpr}.ConfigureAwait(false);");
                if (h.IsOuterPacketContext)
                {
                    sb.AppendLine("        return outerCtx.BuildOuterResponse();");
                }
                else if (h.ContextImplementsOuterReply)
                {
                    sb.AppendLine($"        return {ctxVar}.BuildOuterResponse();");
                }
                else
                {
                    sb.AppendLine("        return outerCtx.HasExplicitReply ? outerCtx.BuildOuterResponse() : global::Pixiu.Outer.Abstractions.OuterPacketResponse.HandledNoReply;");
                }
                break;

            case ReplyKind.RawOuterResponse:
                sb.AppendLine($"        var resp = await {callExpr}.ConfigureAwait(false);");
                sb.AppendLine("        return resp ?? global::Pixiu.Outer.Abstractions.OuterPacketResponse.HandledNoReply;");
                break;

            case ReplyKind.TypedMessage:
                sb.AppendLine($"        var replyMsg = await {callExpr}.ConfigureAwait(false);");
                if (h.ReplyIsNullableValueType)
                {
                    sb.AppendLine("        if (!replyMsg.HasValue) return global::Pixiu.Outer.Abstractions.OuterPacketResponse.HandledNoReply;");
                    sb.AppendLine("        var unwrappedReply = replyMsg.Value;");
                    var encBytesExpr = BuildEncodeExpression(h.ReplyEncoder, h.ReplyTypeFullName, "unwrappedReply");
                    sb.AppendLine($"        return new global::Pixiu.Outer.Abstractions.OuterPacketResponse(true, {h.ReplyProtoId}, {encBytesExpr});");
                }
                else if (!h.ReplyIsValueType)
                {
                    sb.AppendLine("        if (replyMsg is null) return global::Pixiu.Outer.Abstractions.OuterPacketResponse.HandledNoReply;");
                    var encBytesExpr = BuildEncodeExpression(h.ReplyEncoder, h.ReplyTypeFullName, "replyMsg");
                    sb.AppendLine($"        return new global::Pixiu.Outer.Abstractions.OuterPacketResponse(true, {h.ReplyProtoId}, {encBytesExpr});");
                }
                else
                {
                    var encBytesExpr = BuildEncodeExpression(h.ReplyEncoder, h.ReplyTypeFullName, "replyMsg");
                    sb.AppendLine($"        return new global::Pixiu.Outer.Abstractions.OuterPacketResponse(true, {h.ReplyProtoId}, {encBytesExpr});");
                }
                break;
        }

        sb.AppendLine("    }");
        sb.AppendLine();
    }

    private static string BuildPooledPacketInvokeExpression(HandlerMethodInfo h, string ctxVar, string pktVar)
    {
        var target = h.IsStatic ? h.HandlerTypeFullName : "handler";
        string call;

        if (h.Decoder == DecoderKind.RawPacket)
        {
            call = $"{target}.{h.MethodName}({ctxVar}, {pktVar})";
        }
        else
        {
            var decodeExpr = h.Decoder switch
            {
                DecoderKind.ProtobufSpanParser => $"{h.MessageTypeFullName}.Parser.ParseFrom({pktVar}.PayloadSpan)",
                DecoderKind.ProtobufArrayParser => $"{h.MessageTypeFullName}.Parser.ParseFrom({pktVar}.PayloadSpan.ToArray())",
                DecoderKind.StaticDecodeSpan => $"{h.MessageTypeFullName}.Decode({pktVar}.PayloadSpan)",
                DecoderKind.StaticCodecProperty => $"{h.MessageTypeFullName}.Codec.Decode({pktVar}.PayloadSpan)",
                DecoderKind.MemoryPackSpan => $"global::MemoryPack.MemoryPackSerializer.Deserialize<{h.MessageTypeFullName}>({pktVar}.PayloadSpan)!",
                DecoderKind.MessagePackMemory => $"global::MessagePack.MessagePackSerializer.Deserialize<{h.MessageTypeFullName}>({pktVar}.Payload)!",
                _ => throw new InvalidOperationException("Unexpected decoder kind."),
            };

            call = h.HasMessageIdParam
                ? $"{target}.{h.MethodName}({ctxVar}, {pktVar}.MessageId, {decodeExpr})"
                : $"{target}.{h.MethodName}({ctxVar}, {decodeExpr})";
        }

        return h.ReturnsTask ? $"new ValueTask({call})" : call;
    }

    private static bool IsEffectivelyPublic(ITypeSymbol symbol)
    {
        var curr = symbol;
        while (curr is not null)
        {
            if (curr.DeclaredAccessibility != Accessibility.Public) return false;
            curr = curr.ContainingType;
        }
        return true;
    }

    private static string BuildSafeIdentifier(INamedTypeSymbol type)
    {
        var parts = new List<string>();
        var curr = type;
        while (curr is not null)
        {
            parts.Add(curr.Name);
            curr = curr.ContainingType;
        }
        parts.Reverse();
        return string.Join("_", parts);
    }
}
