using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Pixiu.Generators;

/// <summary>
/// Pixiu 极简零 GC 纯 <c>Span&lt;byte&gt;</c> 二进制编解码增量源生成器（扫描 <c>[PixiuBinary]</c>）。
/// </summary>
/// <remarks>
/// 专为游戏实时战斗高频结构体（移动、技能释放、位置同步等）与免 <c>protoc</c> 场景打造：
/// 编译期直接生成大端序（Big-Endian）<c>GetEncodedSize</c>、<c>Encode(Span&lt;byte&gt;)</c>、<c>ToBytes()</c> 与
/// <c>static Decode(ReadOnlySpan&lt;byte&gt;)</c>，100% NativeAOT 零反射且与 <c>[PixiuMessage]</c> / <c>[PixiuHandler]</c> 天然无缝衔接。
/// <para>
/// 1.3.0 安全加固：
/// <list type="bullet">
///   <item><description>解码前按元素最小线格式字节数执行剩余缓冲区预校验，彻底阻断伪造 <c>count=65535</c> 引发的 LOH 大对象堆内存放大 DoS；</description></item>
///   <item><description>编码与尺寸计算对 <c>&gt; 65535</c> 的字符串、字节数组与集合显式抛出 <see cref="System.IO.InvalidDataException"/>，杜绝 <c>ushort</c> 静默截断；</description></item>
///   <item><description>嵌套类型编解码强制施加 <c>MaxDecodeDepth = 32</c> 递归深度上限，并为可空引用嵌套类型写入 1B 存在标记，杜绝栈溢出。</description></item>
/// </list>
/// </para>
/// </remarks>
[Generator(LanguageNames.CSharp)]
public sealed class PixiuBinaryGenerator : IIncrementalGenerator
{
    private const string PixiuBinaryAttrName = "Pixiu.Protocol.PixiuBinaryAttribute";
    private const string PixiuIgnoreAttrName = "Pixiu.Protocol.PixiuIgnoreAttribute";
    private const int MaxZeroWireElementCollectionCount = 256;

    private static readonly DiagnosticDescriptor MustBePartialDiagnostic = new(
        id: "PIXIU005",
        title: "[PixiuBinary] 类型必须声明为 partial",
        messageFormat: "标注了 [PixiuBinary] 的类型 '{0}'（及其外层嵌套类型）必须声明为 partial 才能生成二进制编解码方法",
        category: "Pixiu.Protocol",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    private static readonly DiagnosticDescriptor UnsupportedMemberTypeDiagnostic = new(
        id: "PIXIU006",
        title: "不受支持的 [PixiuBinary] 成员类型",
        messageFormat: "[PixiuBinary] 类型 '{0}' 的成员 '{1}' 类型 '{2}' 暂不受支持；请使用基础数值/枚举/string/byte[]/数组/List<T>/嵌套 [PixiuBinary]，或贴上 [PixiuIgnore]",
        category: "Pixiu.Protocol",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    private static readonly DiagnosticDescriptor UnsupportedTypeKindDiagnostic = new(
        id: "PIXIU009",
        title: "不受支持的 [PixiuBinary] 类型声明",
        messageFormat: "[PixiuBinary] 类型 '{0}' 不能是抽象类、泛型类型、静态类或缺少无参构造函数的引用类型",
        category: "Pixiu.Protocol",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    private static readonly DiagnosticDescriptor SkippedNonWritableMemberDiagnostic = new(
        id: "PIXIU010",
        title: "[PixiuBinary] 跳过不可写成员（readonly / init / 非 public setter）",
        messageFormat: "[PixiuBinary] 类型 '{0}' 的成员 '{1}' 为 {2}，不会被编解码；若需参与序列化请改为 public 可写字段/属性，若有意忽略请标注 [PixiuIgnore]",
        category: "Pixiu.Protocol",
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true);

    private readonly struct EquatableArray<T> : IEquatable<EquatableArray<T>>, IEnumerable<T>
    {
        private readonly ImmutableArray<T> _array;

        public EquatableArray(ImmutableArray<T> array) => _array = array.IsDefault ? ImmutableArray<T>.Empty : array;

        public int Length => _array.IsDefault ? 0 : _array.Length;

        public T this[int index] => _array[index];

        public ImmutableArray<T>.Enumerator GetEnumerator() => (_array.IsDefault ? ImmutableArray<T>.Empty : _array).GetEnumerator();

        IEnumerator<T> IEnumerable<T>.GetEnumerator() => ((IEnumerable<T>)(_array.IsDefault ? ImmutableArray<T>.Empty : _array)).GetEnumerator();

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => ((System.Collections.IEnumerable)(_array.IsDefault ? ImmutableArray<T>.Empty : _array)).GetEnumerator();

        public bool Equals(EquatableArray<T> other)
        {
            var a = _array.IsDefault ? ImmutableArray<T>.Empty : _array;
            var b = other._array.IsDefault ? ImmutableArray<T>.Empty : other._array;
            if (a.Length != b.Length) return false;
            var cmp = EqualityComparer<T>.Default;
            for (var i = 0; i < a.Length; i++)
            {
                if (!cmp.Equals(a[i], b[i])) return false;
            }
            return true;
        }

        public override bool Equals(object? obj) => obj is EquatableArray<T> other && Equals(other);

        public override int GetHashCode()
        {
            var a = _array.IsDefault ? ImmutableArray<T>.Empty : _array;
            var cmp = EqualityComparer<T>.Default;
            unchecked
            {
                var h = 17;
                for (var i = 0; i < a.Length; i++)
                {
                    h = (h * 31) + (a[i] is null ? 0 : cmp.GetHashCode(a[i]!));
                }
                return h;
            }
        }
    }

    private enum FieldKind : byte
    {
        Unsupported = 0,
        Bool = 1,
        Byte = 2,
        SByte = 3,
        Int16 = 4,
        UInt16 = 5,
        Int32 = 6,
        UInt32 = 7,
        Int64 = 8,
        UInt64 = 9,
        Single = 10,
        Double = 11,
        Enum = 12,
        String = 13,
        ByteArray = 14,
        NestedBinary = 15,
        Array = 16,
        List = 17,
    }

    private sealed class MemberSpec : IEquatable<MemberSpec>
    {
        public readonly string Name;
        public readonly FieldKind Kind;
        public readonly string TypeFullName;
        public readonly FieldKind ElementKind; // 用于 Enum 底层类型或 Array/List 元素类型
        public readonly string ElementTypeFullName;
        public readonly string ElementDeclTypeFullName;
        public readonly FieldKind EnumUnderlyingForElement;
        public readonly bool IsNullableRef;
        public readonly bool IsElementNullableRef;
        public readonly int MinElementWireBytes;

        /// <summary>
        /// 访问视图下标：<c>-1</c> 表示直接以 <c>this.Name</c> / <c>__res.Name</c> 访问；
        /// <c>&gt;= 0</c> 表示该成员已被派生类同名成员（<c>new</c>）隐藏，需经由强转到声明基类的局部视图变量访问。
        /// </summary>
        public readonly int AccessorIndex;

        public MemberSpec(
            string name,
            FieldKind kind,
            string typeFullName,
            FieldKind elementKind = FieldKind.Unsupported,
            string elementTypeFullName = "",
            FieldKind enumUnderlyingForElement = FieldKind.Unsupported,
            bool isNullableRef = false,
            bool isElementNullableRef = false,
            int minElementWireBytes = 0,
            string elementDeclTypeFullName = "",
            int accessorIndex = -1)
        {
            Name = name;
            Kind = kind;
            TypeFullName = typeFullName;
            ElementKind = elementKind;
            ElementTypeFullName = elementTypeFullName;
            ElementDeclTypeFullName = string.IsNullOrEmpty(elementDeclTypeFullName) ? elementTypeFullName : elementDeclTypeFullName;
            EnumUnderlyingForElement = enumUnderlyingForElement;
            IsNullableRef = isNullableRef;
            IsElementNullableRef = isElementNullableRef;
            MinElementWireBytes = minElementWireBytes;
            AccessorIndex = accessorIndex;
        }

        public MemberSpec WithAccessorIndex(int accessorIndex) =>
            accessorIndex == AccessorIndex
                ? this
                : new MemberSpec(
                    Name,
                    Kind,
                    TypeFullName,
                    ElementKind,
                    ElementTypeFullName,
                    EnumUnderlyingForElement,
                    IsNullableRef,
                    IsElementNullableRef,
                    MinElementWireBytes,
                    ElementDeclTypeFullName,
                    accessorIndex);

        /// <summary>编码/尺寸计算阶段的成员访问表达式。</summary>
        public string SelfExpr => AccessorIndex < 0 ? "this." + Name : "__view" + AccessorIndexText + "." + Name;

        /// <summary>解码阶段对结果实例的成员赋值表达式。</summary>
        public string ResExpr => AccessorIndex < 0 ? "__res." + Name : "__rview" + AccessorIndexText + "." + Name;

        private string AccessorIndexText => AccessorIndex.ToString(System.Globalization.CultureInfo.InvariantCulture);

        public bool Equals(MemberSpec? other) =>
            other is not null &&
            string.Equals(Name, other.Name, StringComparison.Ordinal) &&
            Kind == other.Kind &&
            string.Equals(TypeFullName, other.TypeFullName, StringComparison.Ordinal) &&
            ElementKind == other.ElementKind &&
            string.Equals(ElementTypeFullName, other.ElementTypeFullName, StringComparison.Ordinal) &&
            string.Equals(ElementDeclTypeFullName, other.ElementDeclTypeFullName, StringComparison.Ordinal) &&
            EnumUnderlyingForElement == other.EnumUnderlyingForElement &&
            IsNullableRef == other.IsNullableRef &&
            IsElementNullableRef == other.IsElementNullableRef &&
            MinElementWireBytes == other.MinElementWireBytes &&
            AccessorIndex == other.AccessorIndex;

        public override bool Equals(object? obj) => Equals(obj as MemberSpec);

        public override int GetHashCode()
        {
            unchecked
            {
                var h = StringComparer.Ordinal.GetHashCode(Name);
                h = (h * 31) + (int)Kind;
                h = (h * 31) + StringComparer.Ordinal.GetHashCode(TypeFullName);
                h = (h * 31) + (int)ElementKind;
                h = (h * 31) + StringComparer.Ordinal.GetHashCode(ElementDeclTypeFullName);
                h = (h * 31) + MinElementWireBytes;
                h = (h * 31) + AccessorIndex;
                return h;
            }
        }
    }

    /// <summary>
    /// 纯数据形式的诊断信息（不持有 <see cref="Location"/>/<see cref="ISymbol"/> 等编译期对象），
    /// 使增量管线模型具备值相等语义，从而真正命中 Roslyn 增量缓存。
    /// </summary>
    private sealed class DiagnosticInfo : IEquatable<DiagnosticInfo>
    {
        public readonly DiagnosticDescriptor Descriptor;
        public readonly EquatableArray<string> MessageArgs;
        public readonly string? FilePath;
        public readonly Microsoft.CodeAnalysis.Text.TextSpan Span;
        public readonly Microsoft.CodeAnalysis.Text.LinePositionSpan LineSpan;

        private DiagnosticInfo(
            DiagnosticDescriptor descriptor,
            EquatableArray<string> messageArgs,
            string? filePath,
            Microsoft.CodeAnalysis.Text.TextSpan span,
            Microsoft.CodeAnalysis.Text.LinePositionSpan lineSpan)
        {
            Descriptor = descriptor;
            MessageArgs = messageArgs;
            FilePath = filePath;
            Span = span;
            LineSpan = lineSpan;
        }

        public static DiagnosticInfo Create(DiagnosticDescriptor descriptor, Location? location, params string[] messageArgs)
        {
            string? path = null;
            var span = default(Microsoft.CodeAnalysis.Text.TextSpan);
            var lineSpan = default(Microsoft.CodeAnalysis.Text.LinePositionSpan);
            if (location is not null && location.IsInSource)
            {
                var mapped = location.GetLineSpan();
                path = location.SourceTree?.FilePath ?? mapped.Path;
                span = location.SourceSpan;
                lineSpan = mapped.Span;
            }

            return new DiagnosticInfo(descriptor, new EquatableArray<string>(messageArgs.ToImmutableArray()), path, span, lineSpan);
        }

        public bool IsError => Descriptor.DefaultSeverity == DiagnosticSeverity.Error;

        public Diagnostic ToDiagnostic()
        {
            var location = FilePath is null ? Location.None : Location.Create(FilePath, Span, LineSpan);
            var args = new object[MessageArgs.Length];
            for (var i = 0; i < args.Length; i++)
            {
                args[i] = MessageArgs[i];
            }

            return Diagnostic.Create(Descriptor, location, args);
        }

        public bool Equals(DiagnosticInfo? other) =>
            other is not null &&
            string.Equals(Descriptor.Id, other.Descriptor.Id, StringComparison.Ordinal) &&
            MessageArgs.Equals(other.MessageArgs) &&
            string.Equals(FilePath, other.FilePath, StringComparison.Ordinal) &&
            Span.Equals(other.Span) &&
            LineSpan.Equals(other.LineSpan);

        public override bool Equals(object? obj) => Equals(obj as DiagnosticInfo);

        public override int GetHashCode()
        {
            unchecked
            {
                var h = StringComparer.Ordinal.GetHashCode(Descriptor.Id);
                h = (h * 31) + MessageArgs.GetHashCode();
                h = (h * 31) + Span.GetHashCode();
                return h;
            }
        }
    }

    private sealed class TypeModel : IEquatable<TypeModel>
    {
        public readonly string NamespaceName;
        public readonly string SafeFileName;
        public readonly string TypeName;
        public readonly string TypeFullName;
        public readonly string DeclarationKeyword; // "struct", "record struct", "class", "record class"
        public readonly bool IsValueType;
        public readonly bool HasBinaryBaseType;
        public readonly EquatableArray<(string Keyword, string Name)> EnclosingTypes;
        public readonly EquatableArray<MemberSpec> Members;
        public readonly EquatableArray<string> ViewTypes; // 被隐藏基类成员所需的强转视图类型（全限定名）
        public readonly EquatableArray<DiagnosticInfo> Diagnostics;

        public TypeModel(
            string namespaceName,
            string safeFileName,
            string typeName,
            string typeFullName,
            string declarationKeyword,
            bool isValueType,
            bool hasBinaryBaseType,
            ImmutableArray<(string Keyword, string Name)> enclosingTypes,
            ImmutableArray<MemberSpec> members,
            ImmutableArray<string> viewTypes,
            ImmutableArray<DiagnosticInfo> diagnostics)
        {
            NamespaceName = namespaceName;
            SafeFileName = safeFileName;
            TypeName = typeName;
            TypeFullName = typeFullName;
            DeclarationKeyword = declarationKeyword;
            IsValueType = isValueType;
            HasBinaryBaseType = hasBinaryBaseType;
            EnclosingTypes = new EquatableArray<(string Keyword, string Name)>(enclosingTypes);
            Members = new EquatableArray<MemberSpec>(members);
            ViewTypes = new EquatableArray<string>(viewTypes);
            Diagnostics = new EquatableArray<DiagnosticInfo>(diagnostics);
        }

        public bool Equals(TypeModel? other) =>
            other is not null &&
            string.Equals(NamespaceName, other.NamespaceName, StringComparison.Ordinal) &&
            string.Equals(SafeFileName, other.SafeFileName, StringComparison.Ordinal) &&
            string.Equals(TypeName, other.TypeName, StringComparison.Ordinal) &&
            string.Equals(TypeFullName, other.TypeFullName, StringComparison.Ordinal) &&
            string.Equals(DeclarationKeyword, other.DeclarationKeyword, StringComparison.Ordinal) &&
            IsValueType == other.IsValueType &&
            HasBinaryBaseType == other.HasBinaryBaseType &&
            EnclosingTypes.Equals(other.EnclosingTypes) &&
            Members.Equals(other.Members) &&
            ViewTypes.Equals(other.ViewTypes) &&
            Diagnostics.Equals(other.Diagnostics);

        public override bool Equals(object? obj) => Equals(obj as TypeModel);

        public override int GetHashCode()
        {
            unchecked
            {
                var h = StringComparer.Ordinal.GetHashCode(TypeFullName);
                h = (h * 31) + Members.GetHashCode();
                h = (h * 31) + Diagnostics.GetHashCode();
                return h;
            }
        }
    }

    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var models = context.SyntaxProvider.ForAttributeWithMetadataName(
                fullyQualifiedMetadataName: PixiuBinaryAttrName,
                predicate: static (node, _) => node is TypeDeclarationSyntax and not InterfaceDeclarationSyntax,
                transform: static (ctx, _) => ExtractTypeModel(ctx))
            .Where(static m => m is not null);

        context.RegisterSourceOutput(models, static (spc, model) =>
        {
            if (model is null) return;
            foreach (var diag in model.Diagnostics)
            {
                spc.ReportDiagnostic(diag.ToDiagnostic());
            }

            if (model.Diagnostics.Any(static d => d.IsError))
            {
                return;
            }

            EmitBinaryCodec(spc, model);
        });
    }

    private static TypeModel? ExtractTypeModel(GeneratorAttributeSyntaxContext ctx)
    {
        if (ctx.TargetSymbol is not INamedTypeSymbol typeSymbol ||
            ctx.TargetNode is not TypeDeclarationSyntax typeDecl ||
            typeDecl is InterfaceDeclarationSyntax)
        {
            return null;
        }

        var diagnostics = ImmutableArray.CreateBuilder<DiagnosticInfo>();

        var hasGeneric = typeSymbol.IsGenericType;
        var hasValidCtor = typeSymbol.IsValueType ||
                           typeSymbol.InstanceConstructors.Any(static c =>
                               c.Parameters.Length == 0 &&
                               c.DeclaredAccessibility is Accessibility.Public or Accessibility.Internal);

        // 校验自身及全部外层嵌套类型是否均为非泛型 partial
        var enclosing = ImmutableArray.CreateBuilder<(string Keyword, string Name)>();
        var isAllPartial = typeDecl.Modifiers.Any(SyntaxKind.PartialKeyword);
        var parentSyntax = typeDecl.Parent;
        var parentSym = typeSymbol.ContainingType;
        while (parentSyntax is TypeDeclarationSyntax parentTypeDecl)
        {
            if (parentTypeDecl is InterfaceDeclarationSyntax)
            {
                isAllPartial = false;
            }
            if (!parentTypeDecl.Modifiers.Any(SyntaxKind.PartialKeyword))
            {
                isAllPartial = false;
            }

            enclosing.Add((GetDeclKeyword(parentTypeDecl), parentTypeDecl.Identifier.Text));
            parentSyntax = parentTypeDecl.Parent;
        }

        while (parentSym is not null)
        {
            if (parentSym.IsGenericType) hasGeneric = true;
            parentSym = parentSym.ContainingType;
        }

        if (typeSymbol.IsAbstract || typeSymbol.IsStatic || hasGeneric || !hasValidCtor)
        {
            diagnostics.Add(DiagnosticInfo.Create(UnsupportedTypeKindDiagnostic, typeDecl.Identifier.GetLocation(), typeSymbol.Name));
        }

        if (!isAllPartial)
        {
            diagnostics.Add(DiagnosticInfo.Create(MustBePartialDiagnostic, typeDecl.Identifier.GetLocation(), typeSymbol.Name));
        }

        enclosing.Reverse();

        var collected = new List<(INamedTypeSymbol DeclType, MemberSpec Spec)>();
        var ignoredBaseSlots = new HashSet<IPropertySymbol>(SymbolEqualityComparer.Default);
        var overrideBaseSlots = new HashSet<IPropertySymbol>(SymbolEqualityComparer.Default);

        // 先扫描派生链中的 override，记录哪些基类虚属性已被重写或标注 [PixiuIgnore]
        var hierarchy = EnumerateTypeHierarchyBaseFirst(typeSymbol);
        for (var h = hierarchy.Count - 1; h >= 0; h--)
        {
            foreach (var m in hierarchy[h].GetMembers())
            {
                if (m is IPropertySymbol p && p.IsOverride && p.OverriddenProperty is not null)
                {
                    var root = p.OverriddenProperty;
                    while (root.OverriddenProperty is not null)
                    {
                        root = root.OverriddenProperty;
                    }
                    overrideBaseSlots.Add(root);
                    if (HasAttribute(p, PixiuIgnoreAttrName))
                    {
                        ignoredBaseSlots.Add(root);
                    }
                }
            }
        }

        foreach (var declType in hierarchy)
        {
            var isCurrentType = SymbolEqualityComparer.Default.Equals(declType, typeSymbol);
            foreach (var m in declType.GetMembers())
            {
                if (m.IsStatic || m.IsImplicitlyDeclared || m.DeclaredAccessibility != Accessibility.Public)
                {
                    continue;
                }

                if (m is IPropertySymbol ovProp && ovProp.IsOverride)
                {
                    // 虚属性重写共享基类槽位，避免重复序列化
                    continue;
                }

                if (HasAttribute(m, PixiuIgnoreAttrName))
                {
                    continue;
                }

                if (m is IPropertySymbol baseProp && ignoredBaseSlots.Contains(baseProp))
                {
                    continue;
                }

                ITypeSymbol? memberType;
                Location? memberLoc;
                if (m is IFieldSymbol field)
                {
                    if (field.IsConst) continue;
                    if (field.IsReadOnly)
                    {
                        diagnostics.Add(DiagnosticInfo.Create(
                            SkippedNonWritableMemberDiagnostic,
                            (isCurrentType ? field.Locations.FirstOrDefault() : null) ?? typeDecl.Identifier.GetLocation(),
                            typeSymbol.Name,
                            isCurrentType ? field.Name : $"{declType.Name}.{field.Name}",
                            "readonly 字段"));
                        continue;
                    }
                    memberType = field.Type;
                    memberLoc = field.Locations.FirstOrDefault();
                }
                else if (m is IPropertySymbol prop)
                {
                    if (prop.IsIndexer || prop.GetMethod is null) continue;
                    if (prop.GetMethod.DeclaredAccessibility != Accessibility.Public) continue;
                    if (prop.SetMethod is null)
                    {
                        // 仅对自动只读属性（存在编译器生成的 backing field）发出 PIXIU010；纯计算只读属性允许静默跳过
                        if (HasAutoPropertyBackingField(declType, prop.Name))
                        {
                            diagnostics.Add(DiagnosticInfo.Create(
                                SkippedNonWritableMemberDiagnostic,
                                (isCurrentType ? prop.Locations.FirstOrDefault() : null) ?? typeDecl.Identifier.GetLocation(),
                                typeSymbol.Name,
                                isCurrentType ? prop.Name : $"{declType.Name}.{prop.Name}",
                                "get-only 自动属性"));
                        }
                        continue;
                    }
                    if (prop.SetMethod.IsInitOnly || prop.SetMethod.DeclaredAccessibility != Accessibility.Public)
                    {
                        diagnostics.Add(DiagnosticInfo.Create(
                            SkippedNonWritableMemberDiagnostic,
                            (isCurrentType ? prop.Locations.FirstOrDefault() : null) ?? typeDecl.Identifier.GetLocation(),
                            typeSymbol.Name,
                            isCurrentType ? prop.Name : $"{declType.Name}.{prop.Name}",
                            prop.SetMethod.IsInitOnly ? "init-only 属性" : "非 public setter 属性"));
                        continue;
                    }
                    memberType = prop.Type;
                    memberLoc = prop.Locations.FirstOrDefault();
                }
                else
                {
                    continue;
                }

                if (memberType.TypeKind == TypeKind.Error)
                {
                    diagnostics.Add(DiagnosticInfo.Create(
                        UnsupportedMemberTypeDiagnostic,
                        (isCurrentType ? memberLoc : null) ?? typeDecl.Identifier.GetLocation(),
                        typeSymbol.Name,
                        m.Name,
                        memberType.ToDisplayString()));
                    continue;
                }

                var spec = ClassifyMember(m.Name, memberType);
                if (spec.Kind == FieldKind.Unsupported)
                {
                    diagnostics.Add(DiagnosticInfo.Create(
                        UnsupportedMemberTypeDiagnostic,
                        (isCurrentType ? memberLoc : null) ?? typeDecl.Identifier.GetLocation(),
                        typeSymbol.Name,
                        m.Name,
                        memberType.ToDisplayString()));
                    continue;
                }

                collected.Add((declType, spec));
            }
        }

        // 处理派生类通过 `new` 隐藏基类同名成员的情况：按名字从后向前追踪最新可见成员，
        // 被隐藏的基类成员通过显式强转到声明基类的局部视图变量（__viewN / __rviewN）访问，确保两者均被无损序列化
        var viewTypes = ImmutableArray.CreateBuilder<string>();
        var viewTypeToIndex = new Dictionary<string, int>(StringComparer.Ordinal);
        var shadowedNames = new HashSet<string>(StringComparer.Ordinal);
        var finalMembers = new MemberSpec[collected.Count];
        for (var i = collected.Count - 1; i >= 0; i--)
        {
            var (declType, spec) = collected[i];
            if (!shadowedNames.Add(spec.Name))
            {
                var declFullName = declType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
                if (!viewTypeToIndex.TryGetValue(declFullName, out var viewIdx))
                {
                    viewIdx = viewTypes.Count;
                    viewTypes.Add(declFullName);
                    viewTypeToIndex[declFullName] = viewIdx;
                }
                finalMembers[i] = spec.WithAccessorIndex(viewIdx);
            }
            else
            {
                finalMembers[i] = spec;
            }
        }

        var ns = typeSymbol.ContainingNamespace.IsGlobalNamespace
            ? string.Empty
            : typeSymbol.ContainingNamespace.ToDisplayString();

        var hasBinaryBase = HasBinaryBaseType(typeSymbol);
        var safeFile = BuildSafeFileName(typeSymbol);
        return new TypeModel(
            ns,
            safeFile,
            typeSymbol.Name,
            typeSymbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
            GetDeclKeyword(typeDecl),
            typeSymbol.IsValueType,
            hasBinaryBase,
            enclosing.ToImmutable(),
            finalMembers.ToImmutableArray(),
            viewTypes.ToImmutable(),
            diagnostics.ToImmutable());
    }

    private static bool HasAutoPropertyBackingField(INamedTypeSymbol declType, string propertyName)
    {
        var backingName = "<" + propertyName + ">k__BackingField";
        foreach (var member in declType.GetMembers(backingName))
        {
            if (member is IFieldSymbol { IsImplicitlyDeclared: true })
            {
                return true;
            }
        }
        return false;
    }

    private static List<INamedTypeSymbol> EnumerateTypeHierarchyBaseFirst(INamedTypeSymbol typeSymbol)
    {
        var chain = new List<INamedTypeSymbol>();
        var curr = typeSymbol;
        while (curr is not null &&
               curr.SpecialType != SpecialType.System_Object &&
               curr.SpecialType != SpecialType.System_ValueType)
        {
            chain.Add(curr);
            curr = curr.BaseType;
        }
        chain.Reverse();
        return chain;
    }

    private static bool HasBinaryBaseType(INamedTypeSymbol typeSymbol)
    {
        var curr = typeSymbol.BaseType;
        while (curr is not null && curr.SpecialType != SpecialType.System_Object && curr.SpecialType != SpecialType.System_ValueType)
        {
            if (HasAttribute(curr, PixiuBinaryAttrName)) return true;
            curr = curr.BaseType;
        }
        return false;
    }

    private static MemberSpec ClassifyMember(string name, ITypeSymbol type)
    {
        var nonNullType = type.WithNullableAnnotation(NullableAnnotation.NotAnnotated);
        var fullName = nonNullType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);

        var prim = ClassifyPrimitive(nonNullType);
        if (prim != FieldKind.Unsupported)
        {
            return new MemberSpec(name, prim, fullName);
        }

        if (nonNullType.TypeKind == TypeKind.Enum && nonNullType is INamedTypeSymbol enumSym && enumSym.EnumUnderlyingType is not null)
        {
            var under = ClassifyPrimitive(enumSym.EnumUnderlyingType);
            if (under != FieldKind.Unsupported)
            {
                return new MemberSpec(name, FieldKind.Enum, fullName, elementKind: under);
            }
            return new MemberSpec(name, FieldKind.Unsupported, fullName);
        }

        if (nonNullType.SpecialType == SpecialType.System_String)
        {
            return new MemberSpec(name, FieldKind.String, fullName, isNullableRef: true);
        }

        if (nonNullType is IArrayTypeSymbol arrType)
        {
            if (arrType.Rank != 1)
            {
                return new MemberSpec(name, FieldKind.Unsupported, fullName);
            }

            if (arrType.ElementType.SpecialType == SpecialType.System_Byte)
            {
                return new MemberSpec(name, FieldKind.ByteArray, "byte[]", isNullableRef: true);
            }

            var elemSpec = ClassifyElement(arrType.ElementType);
            if (elemSpec.Kind != FieldKind.Unsupported)
            {
                var minElemBytes = ComputeMinElementWireBytes(arrType.ElementType);
                return new MemberSpec(
                    name,
                    FieldKind.Array,
                    fullName,
                    elemSpec.Kind,
                    elemSpec.TypeFullName,
                    elemSpec.ElementKind,
                    isNullableRef: true,
                    isElementNullableRef: elemSpec.IsNullableRef,
                    minElementWireBytes: minElemBytes,
                    elementDeclTypeFullName: elemSpec.ElementDeclTypeFullName);
            }
            return new MemberSpec(name, FieldKind.Unsupported, fullName);
        }

        if (nonNullType is INamedTypeSymbol named)
        {
            if (named.OriginalDefinition.ToDisplayString() == "System.Collections.Generic.List<T>" && named.TypeArguments.Length == 1)
            {
                var elemType = named.TypeArguments[0];
                var isElemNullable = named.TypeArgumentNullableAnnotations[0] == NullableAnnotation.Annotated ||
                                     elemType.NullableAnnotation == NullableAnnotation.Annotated;
                var elemSpec = ClassifyElement(elemType, isElemNullable);
                if (elemSpec.Kind != FieldKind.Unsupported)
                {
                    var minElemBytes = ComputeMinElementWireBytes(elemType);
                    return new MemberSpec(
                        name,
                        FieldKind.List,
                        fullName,
                        elemSpec.Kind,
                        elemSpec.TypeFullName,
                        elemSpec.ElementKind,
                        isNullableRef: true,
                        isElementNullableRef: elemSpec.IsNullableRef,
                        minElementWireBytes: minElemBytes,
                        elementDeclTypeFullName: elemSpec.ElementDeclTypeFullName);
                }
                return new MemberSpec(name, FieldKind.Unsupported, fullName);
            }

            if (!named.IsGenericType && !named.IsAbstract && !named.IsStatic && HasAttribute(named, PixiuBinaryAttrName))
            {
                return new MemberSpec(name, FieldKind.NestedBinary, fullName, isNullableRef: !named.IsValueType);
            }
        }

        return new MemberSpec(name, FieldKind.Unsupported, fullName);
    }

    private static MemberSpec ClassifyElement(ITypeSymbol elemType, bool forceAnnotatedNullable = false)
    {
        var isAnnotatedNullable = forceAnnotatedNullable || elemType.NullableAnnotation == NullableAnnotation.Annotated;
        var nonNull = elemType.WithNullableAnnotation(NullableAnnotation.NotAnnotated);
        if (nonNull.TypeKind == TypeKind.Error)
        {
            return new MemberSpec("", FieldKind.Unsupported, "");
        }

        var baseFullName = nonNull.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        var declFullName = isAnnotatedNullable && !nonNull.IsValueType ? $"{baseFullName}?" : baseFullName;
        var prim = ClassifyPrimitive(nonNull);
        if (prim != FieldKind.Unsupported) return new MemberSpec("", prim, baseFullName, elementDeclTypeFullName: declFullName);
        if (nonNull.TypeKind == TypeKind.Enum && nonNull is INamedTypeSymbol e && e.EnumUnderlyingType is not null)
        {
            var under = ClassifyPrimitive(e.EnumUnderlyingType);
            return under != FieldKind.Unsupported
                ? new MemberSpec("", FieldKind.Enum, baseFullName, under, elementDeclTypeFullName: declFullName)
                : new MemberSpec("", FieldKind.Unsupported, baseFullName);
        }
        if (nonNull.SpecialType == SpecialType.System_String)
        {
            return new MemberSpec("", FieldKind.String, baseFullName, isNullableRef: true, elementDeclTypeFullName: declFullName);
        }
        if (nonNull is INamedTypeSymbol named && !named.IsGenericType && !named.IsAbstract && !named.IsStatic && HasAttribute(named, PixiuBinaryAttrName))
        {
            return new MemberSpec("", FieldKind.NestedBinary, baseFullName, isNullableRef: !named.IsValueType, elementDeclTypeFullName: declFullName);
        }
        return new MemberSpec("", FieldKind.Unsupported, baseFullName);
    }

    private static int ComputeMinElementWireBytes(ITypeSymbol elemType)
    {
        var visited = new HashSet<ITypeSymbol>(SymbolEqualityComparer.Default);
        return ComputeMinWireBytesRecursive(elemType.WithNullableAnnotation(NullableAnnotation.NotAnnotated), visited);
    }

    private static int ComputeMinWireBytesRecursive(ITypeSymbol type, HashSet<ITypeSymbol> visited)
    {
        var prim = ClassifyPrimitive(type);
        if (prim != FieldKind.Unsupported)
        {
            return GetPrimitiveByteSize(prim);
        }

        if (type.TypeKind == TypeKind.Enum && type is INamedTypeSymbol enumSym && enumSym.EnumUnderlyingType is not null)
        {
            return GetPrimitiveByteSize(ClassifyPrimitive(enumSym.EnumUnderlyingType));
        }

        if (type.SpecialType == SpecialType.System_String || type is IArrayTypeSymbol)
        {
            return 2; // ushort 长度前缀
        }

        if (type is INamedTypeSymbol named)
        {
            if (named.OriginalDefinition.ToDisplayString() == "System.Collections.Generic.List<T>")
            {
                return 2;
            }

            if (HasAttribute(named, PixiuBinaryAttrName))
            {
                if (!named.IsValueType)
                {
                    return 1; // 可空引用嵌套类型至少包含 1 字节存在标记（0=null, 1=present）
                }

                if (!visited.Add(named))
                {
                    return 0;
                }

                var sum = 0;
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var decl in EnumerateTypeHierarchyBaseFirst(named))
                {
                    foreach (var m in decl.GetMembers())
                    {
                        if (m.IsStatic || m.IsImplicitlyDeclared || m.DeclaredAccessibility != Accessibility.Public) continue;
                        if (HasAttribute(m, PixiuIgnoreAttrName))
                        {
                            seen.Add(m.Name);
                            continue;
                        }

                        ITypeSymbol? mt = null;
                        if (m is IFieldSymbol f && !f.IsConst && !f.IsReadOnly)
                        {
                            mt = f.Type;
                        }
                        else if (m is IPropertySymbol p &&
                                 !p.IsIndexer &&
                                 p.GetMethod is { DeclaredAccessibility: Accessibility.Public } &&
                                 p.SetMethod is { DeclaredAccessibility: Accessibility.Public, IsInitOnly: false })
                        {
                            mt = p.Type;
                        }

                        if (mt is null || !seen.Add(m.Name)) continue;
                        sum += ComputeMinWireBytesRecursive(mt.WithNullableAnnotation(NullableAnnotation.NotAnnotated), visited);
                        if (sum >= 65536)
                        {
                            sum = 65536;
                            break;
                        }
                    }

                    if (sum >= 65536) break;
                }

                visited.Remove(named);
                return sum;
            }
        }

        return 0;
    }

    private static FieldKind ClassifyPrimitive(ITypeSymbol type) => type.SpecialType switch
    {
        SpecialType.System_Boolean => FieldKind.Bool,
        SpecialType.System_Byte => FieldKind.Byte,
        SpecialType.System_SByte => FieldKind.SByte,
        SpecialType.System_Int16 => FieldKind.Int16,
        SpecialType.System_UInt16 => FieldKind.UInt16,
        SpecialType.System_Int32 => FieldKind.Int32,
        SpecialType.System_UInt32 => FieldKind.UInt32,
        SpecialType.System_Int64 => FieldKind.Int64,
        SpecialType.System_UInt64 => FieldKind.UInt64,
        SpecialType.System_Single => FieldKind.Single,
        SpecialType.System_Double => FieldKind.Double,
        _ => FieldKind.Unsupported,
    };

    private static int GetPrimitiveByteSize(FieldKind kind) => kind switch
    {
        FieldKind.Bool or FieldKind.Byte or FieldKind.SByte => 1,
        FieldKind.Int16 or FieldKind.UInt16 => 2,
        FieldKind.Int32 or FieldKind.UInt32 or FieldKind.Single => 4,
        FieldKind.Int64 or FieldKind.UInt64 or FieldKind.Double => 8,
        _ => 0,
    };

    private static void EmitBinaryCodec(SourceProductionContext spc, TypeModel model)
    {
        var sb = new StringBuilder(3072);
        sb.AppendLine("// <auto-generated/>");
        sb.AppendLine("#nullable enable");
        sb.AppendLine("using System;");
        sb.AppendLine("using System.Buffers.Binary;");
        sb.AppendLine("using System.Collections.Generic;");
        sb.AppendLine("using System.Diagnostics.CodeAnalysis;");
        sb.AppendLine("using System.IO;");
        sb.AppendLine("using System.Runtime.CompilerServices;");
        sb.AppendLine("using System.Text;");
        sb.AppendLine();

        if (!string.IsNullOrEmpty(model.NamespaceName))
        {
            sb.AppendLine($"namespace {model.NamespaceName};");
            sb.AppendLine();
        }

        var indent = string.Empty;
        foreach (var (kw, name) in model.EnclosingTypes)
        {
            sb.AppendLine($"{indent}partial {kw} {name}");
            sb.AppendLine($"{indent}{{");
            indent += "    ";
        }

        sb.AppendLine($"{indent}partial {model.DeclarationKeyword} {model.TypeName}");
        sb.AppendLine($"{indent}{{");
        var bodyIndent = indent + "    ";
        var newMod = model.HasBinaryBaseType ? "new " : string.Empty;

        sb.AppendLine($"{bodyIndent}/// <summary>嵌套 [PixiuBinary] 对象编解码的最大允许递归深度上限。</summary>");
        sb.AppendLine($"{bodyIndent}public {newMod}const int MaxDecodeDepth = 32;");
        sb.AppendLine();

        sb.AppendLine($"{bodyIndent}[DoesNotReturn]");
        sb.AppendLine($"{bodyIndent}private static void __PixiuThrowEof() =>");
        sb.AppendLine($"{bodyIndent}    throw new InvalidDataException(\"Unexpected end of [PixiuBinary] payload while decoding '{model.TypeName}'.\");");
        sb.AppendLine();

        sb.AppendLine($"{bodyIndent}[DoesNotReturn]");
        sb.AppendLine($"{bodyIndent}private static void __PixiuThrowDepth() =>");
        sb.AppendLine($"{bodyIndent}    throw new InvalidDataException(\"[PixiuBinary] recursion depth exceeded MaxDecodeDepth (32) on '{model.TypeName}'.\");");
        sb.AppendLine();

        sb.AppendLine($"{bodyIndent}[DoesNotReturn]");
        sb.AppendLine($"{bodyIndent}private static void __PixiuThrowLengthOverflow(string memberName) =>");
        sb.AppendLine($"{bodyIndent}    throw new InvalidDataException($\"[PixiuBinary] member '{model.TypeName}.{{memberName}}' length exceeds maximum 65535 limit.\");");
        sb.AppendLine();

        // 1. GetEncodedSize() & GetEncodedSize(int depth)
        sb.AppendLine($"{bodyIndent}/// <summary>精确计算当前对象大端序二进制编码后的总字节长度（零反射）。</summary>");
        sb.AppendLine($"{bodyIndent}[MethodImpl(MethodImplOptions.AggressiveInlining)]");
        sb.AppendLine($"{bodyIndent}public {newMod}int GetEncodedSize() => GetEncodedSize(0);");
        sb.AppendLine();

        sb.AppendLine($"{bodyIndent}/// <summary>精确计算当前对象大端序二进制编码后的总字节长度（带嵌套递归深度保护；按静态类型编译期绑定，非多态分派）。</summary>");
        sb.AppendLine($"{bodyIndent}public {newMod}int GetEncodedSize(int depth)");
        sb.AppendLine($"{bodyIndent}{{");
        sb.AppendLine($"{bodyIndent}    if (depth > MaxDecodeDepth) __PixiuThrowDepth();");
        for (var v = 0; v < model.ViewTypes.Length; v++)
        {
            sb.AppendLine($"{bodyIndent}    var __view{v} = ({model.ViewTypes[v]})this;");
        }
        sb.AppendLine($"{bodyIndent}    var __size = 0;");
        for (var idx = 0; idx < model.Members.Length; idx++)
        {
            EmitSizeCalc(sb, bodyIndent + "    ", model.Members[idx], idx);
        }
        sb.AppendLine($"{bodyIndent}    return __size;");
        sb.AppendLine($"{bodyIndent}}}");
        sb.AppendLine();

        // 2. Encode(Span<byte>), Encode(Span<byte>, ref int), Encode(Span<byte>, ref int, int), ToBytes()
        sb.AppendLine($"{bodyIndent}/// <summary>将当前对象零反射大端序编码写入目标字节切片，返回写入总字节数（按静态类型编译期绑定，非多态分派）。</summary>");
        sb.AppendLine($"{bodyIndent}[MethodImpl(MethodImplOptions.AggressiveInlining)]");
        sb.AppendLine($"{bodyIndent}public {newMod}int Encode(Span<byte> destination)");
        sb.AppendLine($"{bodyIndent}{{");
        sb.AppendLine($"{bodyIndent}    var __offset = 0;");
        sb.AppendLine($"{bodyIndent}    Encode(destination, ref __offset, 0);");
        sb.AppendLine($"{bodyIndent}    return __offset;");
        sb.AppendLine($"{bodyIndent}}}");
        sb.AppendLine();

        sb.AppendLine($"{bodyIndent}/// <summary>将当前对象从指定游标位置写入目标字节切片并推进游标。</summary>");
        sb.AppendLine($"{bodyIndent}[MethodImpl(MethodImplOptions.AggressiveInlining)]");
        sb.AppendLine($"{bodyIndent}public {newMod}void Encode(Span<byte> destination, ref int offset) => Encode(destination, ref offset, 0);");
        sb.AppendLine();

        sb.AppendLine($"{bodyIndent}/// <summary>将当前对象从指定游标位置写入目标字节切片并推进游标（带嵌套递归深度保护；按静态类型编译期绑定，非多态分派）。</summary>");
        sb.AppendLine($"{bodyIndent}public {newMod}void Encode(Span<byte> destination, ref int offset, int depth)");
        sb.AppendLine($"{bodyIndent}{{");
        sb.AppendLine($"{bodyIndent}    if (depth > MaxDecodeDepth) __PixiuThrowDepth();");
        for (var v = 0; v < model.ViewTypes.Length; v++)
        {
            sb.AppendLine($"{bodyIndent}    var __view{v} = ({model.ViewTypes[v]})this;");
        }
        for (var idx = 0; idx < model.Members.Length; idx++)
        {
            EmitWriteMember(sb, bodyIndent + "    ", model.Members[idx], idx);
        }
        sb.AppendLine($"{bodyIndent}}}");
        sb.AppendLine();

        sb.AppendLine($"{bodyIndent}/// <summary>便捷方法：分配精确长度字节数组并完成二进制编码。</summary>");
        sb.AppendLine($"{bodyIndent}public {newMod}byte[] ToBytes()");
        sb.AppendLine($"{bodyIndent}{{");
        sb.AppendLine($"{bodyIndent}    var __buf = new byte[GetEncodedSize(0)];");
        sb.AppendLine($"{bodyIndent}    Encode(__buf);");
        sb.AppendLine($"{bodyIndent}    return __buf;");
        sb.AppendLine($"{bodyIndent}}}");
        sb.AppendLine();

        // 3. static Decode(ReadOnlySpan<byte>), Decode(ReadOnlySpan<byte>, ref int), Decode(ReadOnlySpan<byte>, ref int, int)
        sb.AppendLine($"{bodyIndent}/// <summary>从大端序二进制只读切片零反射解码为 {model.TypeName} 实例（值类型结构体全程 0 GC）。</summary>");
        sb.AppendLine($"{bodyIndent}[MethodImpl(MethodImplOptions.AggressiveInlining)]");
        sb.AppendLine($"{bodyIndent}public static {newMod}{model.TypeName} Decode(ReadOnlySpan<byte> source)");
        sb.AppendLine($"{bodyIndent}{{");
        sb.AppendLine($"{bodyIndent}    var __offset = 0;");
        sb.AppendLine($"{bodyIndent}    return Decode(source, ref __offset, 0);");
        sb.AppendLine($"{bodyIndent}}}");
        sb.AppendLine();

        sb.AppendLine($"{bodyIndent}/// <summary>从指定游标位置解码 {model.TypeName} 并推进游标。</summary>");
        sb.AppendLine($"{bodyIndent}[MethodImpl(MethodImplOptions.AggressiveInlining)]");
        sb.AppendLine($"{bodyIndent}public static {newMod}{model.TypeName} Decode(ReadOnlySpan<byte> source, ref int offset) => Decode(source, ref offset, 0);");
        sb.AppendLine();

        sb.AppendLine($"{bodyIndent}/// <summary>从指定游标位置解码 {model.TypeName} 并推进游标（带嵌套递归深度与 LOH 边界保护）。</summary>");
        sb.AppendLine($"{bodyIndent}public static {newMod}{model.TypeName} Decode(ReadOnlySpan<byte> source, ref int offset, int depth)");
        sb.AppendLine($"{bodyIndent}{{");
        sb.AppendLine($"{bodyIndent}    if (depth > MaxDecodeDepth) __PixiuThrowDepth();");
        sb.AppendLine($"{bodyIndent}    if ((uint)offset > (uint)source.Length) __PixiuThrowEof();");
        sb.AppendLine($"{bodyIndent}    var __res = new {model.TypeName}();");
        for (var v = 0; v < model.ViewTypes.Length; v++)
        {
            sb.AppendLine($"{bodyIndent}    var __rview{v} = ({model.ViewTypes[v]})__res;");
        }
        for (var idx = 0; idx < model.Members.Length; idx++)
        {
            EmitReadMember(sb, bodyIndent + "    ", model.Members[idx], idx);
        }
        sb.AppendLine($"{bodyIndent}    return __res;");
        sb.AppendLine($"{bodyIndent}}}");

        sb.AppendLine($"{indent}}}");

        for (var i = model.EnclosingTypes.Length - 1; i >= 0; i--)
        {
            indent = indent.Substring(0, indent.Length - 4);
            sb.AppendLine($"{indent}}}");
        }

        spc.AddSource($"PixiuBinary_{model.SafeFileName}.g.cs", sb.ToString());
    }

    private static void EmitSizeCalc(StringBuilder sb, string ind, MemberSpec m, int idx)
    {
        var fixedSize = GetPrimitiveByteSize(m.Kind == FieldKind.Enum ? m.ElementKind : m.Kind);
        if (fixedSize > 0)
        {
            sb.AppendLine($"{ind}__size += {fixedSize};");
            return;
        }

        var self = m.SelfExpr;
        switch (m.Kind)
        {
            case FieldKind.String:
                sb.AppendLine($"{ind}{{ var __slen_{idx} = string.IsNullOrEmpty({self}) ? 0 : Encoding.UTF8.GetByteCount({self}); if (__slen_{idx} > ushort.MaxValue) __PixiuThrowLengthOverflow(\"{m.Name}\"); __size += 2 + __slen_{idx}; }}");
                break;

            case FieldKind.ByteArray:
                sb.AppendLine($"{ind}{{ var __blen_{idx} = {self}?.Length ?? 0; if (__blen_{idx} > ushort.MaxValue) __PixiuThrowLengthOverflow(\"{m.Name}\"); __size += 2 + __blen_{idx}; }}");
                break;

            case FieldKind.NestedBinary:
                if (m.IsNullableRef)
                    sb.AppendLine($"{ind}__size += {self} is null ? 1 : 1 + {self}.GetEncodedSize(depth + 1);");
                else
                    sb.AppendLine($"{ind}__size += {self}.GetEncodedSize(depth + 1);");
                break;

            case FieldKind.Array:
            case FieldKind.List:
            {
                var countProp = m.Kind == FieldKind.Array ? "Length" : "Count";
                var maxCount = m.MinElementWireBytes == 0 ? MaxZeroWireElementCollectionCount : ushort.MaxValue;
                sb.AppendLine($"{ind}__size += 2;");
                sb.AppendLine($"{ind}if ({self} is not null)");
                sb.AppendLine($"{ind}{{");
                sb.AppendLine($"{ind}    var __cnt_{idx} = {self}.{countProp};");
                sb.AppendLine($"{ind}    if (__cnt_{idx} > {maxCount}) __PixiuThrowLengthOverflow(\"{m.Name}\");");
                var elemFixed = GetPrimitiveByteSize(m.ElementKind == FieldKind.Enum ? m.EnumUnderlyingForElement : m.ElementKind);
                if (elemFixed > 0)
                {
                    sb.AppendLine($"{ind}    __size += __cnt_{idx} * {elemFixed};");
                }
                else
                {
                    sb.AppendLine($"{ind}    for (var __i = 0; __i < __cnt_{idx}; __i++)");
                    sb.AppendLine($"{ind}    {{");
                    if (m.ElementKind == FieldKind.String)
                    {
                        sb.AppendLine($"{ind}        var __es = {self}[__i]; var __esLen = string.IsNullOrEmpty(__es) ? 0 : Encoding.UTF8.GetByteCount(__es); if (__esLen > ushort.MaxValue) __PixiuThrowLengthOverflow(\"{m.Name}\"); __size += 2 + __esLen;");
                    }
                    else if (m.IsElementNullableRef)
                    {
                        sb.AppendLine($"{ind}        var __en = {self}[__i]; __size += __en is null ? 1 : 1 + __en.GetEncodedSize(depth + 1);");
                    }
                    else
                    {
                        sb.AppendLine($"{ind}        __size += {self}[__i].GetEncodedSize(depth + 1);");
                    }
                    sb.AppendLine($"{ind}    }}");
                }
                sb.AppendLine($"{ind}}}");
                break;
            }
        }
    }

    private static void EmitWriteMember(StringBuilder sb, string ind, MemberSpec m, int idx)
    {
        var self = m.SelfExpr;
        if (m.Kind == FieldKind.Enum)
        {
            EmitWritePrimitive(sb, ind, m.ElementKind, $"({GetCSharpPrimitiveKeyword(m.ElementKind)}){self}");
            return;
        }

        if (GetPrimitiveByteSize(m.Kind) > 0)
        {
            EmitWritePrimitive(sb, ind, m.Kind, self);
            return;
        }

        switch (m.Kind)
        {
            case FieldKind.String:
                sb.AppendLine($"{ind}if (string.IsNullOrEmpty({self})) {{ BinaryPrimitives.WriteUInt16BigEndian(destination.Slice(offset, 2), 0); offset += 2; }}");
                sb.AppendLine($"{ind}else {{ var __len_{idx} = Encoding.UTF8.GetByteCount({self}); if (__len_{idx} > ushort.MaxValue) __PixiuThrowLengthOverflow(\"{m.Name}\"); BinaryPrimitives.WriteUInt16BigEndian(destination.Slice(offset, 2), (ushort)__len_{idx}); Encoding.UTF8.GetBytes({self}, destination.Slice(offset + 2, __len_{idx})); offset += 2 + __len_{idx}; }}");
                break;

            case FieldKind.ByteArray:
                sb.AppendLine($"{ind}if ({self} is null || {self}.Length == 0) {{ BinaryPrimitives.WriteUInt16BigEndian(destination.Slice(offset, 2), 0); offset += 2; }}");
                sb.AppendLine($"{ind}else {{ var __blen_{idx} = {self}.Length; if (__blen_{idx} > ushort.MaxValue) __PixiuThrowLengthOverflow(\"{m.Name}\"); BinaryPrimitives.WriteUInt16BigEndian(destination.Slice(offset, 2), (ushort)__blen_{idx}); {self}.AsSpan().CopyTo(destination.Slice(offset + 2, __blen_{idx})); offset += 2 + __blen_{idx}; }}");
                break;

            case FieldKind.NestedBinary:
                if (m.IsNullableRef)
                {
                    sb.AppendLine($"{ind}if ({self} is null) {{ destination[offset++] = 0; }}");
                    sb.AppendLine($"{ind}else {{ destination[offset++] = 1; {self}.Encode(destination, ref offset, depth + 1); }}");
                }
                else
                {
                    sb.AppendLine($"{ind}{self}.Encode(destination, ref offset, depth + 1);");
                }
                break;

            case FieldKind.Array:
            case FieldKind.List:
            {
                var countProp = m.Kind == FieldKind.Array ? "Length" : "Count";
                var maxCount = m.MinElementWireBytes == 0 ? MaxZeroWireElementCollectionCount : ushort.MaxValue;
                sb.AppendLine($"{ind}var __cnt_{idx} = {self}?.{countProp} ?? 0;");
                sb.AppendLine($"{ind}if (__cnt_{idx} > {maxCount}) __PixiuThrowLengthOverflow(\"{m.Name}\");");
                sb.AppendLine($"{ind}BinaryPrimitives.WriteUInt16BigEndian(destination.Slice(offset, 2), (ushort)__cnt_{idx}); offset += 2;");
                sb.AppendLine($"{ind}for (var __i = 0; __i < __cnt_{idx}; __i++)");
                sb.AppendLine($"{ind}{{");
                var itemExpr = $"{self}![__i]";
                if (m.ElementKind == FieldKind.Enum)
                    EmitWritePrimitive(sb, ind + "    ", m.EnumUnderlyingForElement, $"({GetCSharpPrimitiveKeyword(m.EnumUnderlyingForElement)}){itemExpr}");
                else if (GetPrimitiveByteSize(m.ElementKind) > 0)
                    EmitWritePrimitive(sb, ind + "    ", m.ElementKind, itemExpr);
                else if (m.ElementKind == FieldKind.String)
                {
                    sb.AppendLine($"{ind}    var __es = {itemExpr};");
                    sb.AppendLine($"{ind}    if (string.IsNullOrEmpty(__es)) {{ BinaryPrimitives.WriteUInt16BigEndian(destination.Slice(offset, 2), 0); offset += 2; }}");
                    sb.AppendLine($"{ind}    else {{ var __el = Encoding.UTF8.GetByteCount(__es); if (__el > ushort.MaxValue) __PixiuThrowLengthOverflow(\"{m.Name}\"); BinaryPrimitives.WriteUInt16BigEndian(destination.Slice(offset, 2), (ushort)__el); Encoding.UTF8.GetBytes(__es, destination.Slice(offset + 2, __el)); offset += 2 + __el; }}");
                }
                else if (m.IsElementNullableRef)
                {
                    sb.AppendLine($"{ind}    var __en = {itemExpr};");
                    sb.AppendLine($"{ind}    if (__en is null) {{ destination[offset++] = 0; }}");
                    sb.AppendLine($"{ind}    else {{ destination[offset++] = 1; __en.Encode(destination, ref offset, depth + 1); }}");
                }
                else
                {
                    sb.AppendLine($"{ind}    {itemExpr}.Encode(destination, ref offset, depth + 1);");
                }
                sb.AppendLine($"{ind}}}");
                break;
            }
        }
    }

    private static void EmitReadMember(StringBuilder sb, string ind, MemberSpec m, int idx)
    {
        var res = m.ResExpr;
        if (m.Kind == FieldKind.Enum)
        {
            var rawExpr = GetReadPrimitiveExpr(m.ElementKind);
            var size = GetPrimitiveByteSize(m.ElementKind);
            sb.AppendLine($"{ind}if (source.Length - offset < {size}) __PixiuThrowEof();");
            sb.AppendLine($"{ind}{res} = ({m.TypeFullName})({rawExpr}); offset += {size};");
            return;
        }

        var fixedSize = GetPrimitiveByteSize(m.Kind);
        if (fixedSize > 0)
        {
            sb.AppendLine($"{ind}if (source.Length - offset < {fixedSize}) __PixiuThrowEof();");
            sb.AppendLine($"{ind}{res} = {GetReadPrimitiveExpr(m.Kind)}; offset += {fixedSize};");
            return;
        }

        switch (m.Kind)
        {
            case FieldKind.String:
                sb.AppendLine($"{ind}{{ if (source.Length - offset < 2) __PixiuThrowEof(); var __slen_{idx} = (int)BinaryPrimitives.ReadUInt16BigEndian(source.Slice(offset, 2)); offset += 2; if (source.Length - offset < __slen_{idx}) __PixiuThrowEof(); {res} = __slen_{idx} == 0 ? string.Empty : Encoding.UTF8.GetString(source.Slice(offset, __slen_{idx})); offset += __slen_{idx}; }}");
                break;

            case FieldKind.ByteArray:
                sb.AppendLine($"{ind}{{ if (source.Length - offset < 2) __PixiuThrowEof(); var __blen_{idx} = (int)BinaryPrimitives.ReadUInt16BigEndian(source.Slice(offset, 2)); offset += 2; if (source.Length - offset < __blen_{idx}) __PixiuThrowEof(); {res} = __blen_{idx} == 0 ? Array.Empty<byte>() : source.Slice(offset, __blen_{idx}).ToArray(); offset += __blen_{idx}; }}");
                break;

            case FieldKind.NestedBinary:
                if (m.IsNullableRef)
                {
                    sb.AppendLine($"{ind}{{ if (source.Length - offset < 1) __PixiuThrowEof(); var __has_{idx} = source[offset++]; {res} = __has_{idx} == 0 ? null! : {m.TypeFullName}.Decode(source, ref offset, depth + 1); }}");
                }
                else
                {
                    sb.AppendLine($"{ind}{res} = {m.TypeFullName}.Decode(source, ref offset, depth + 1);");
                }
                break;

            case FieldKind.Array:
            case FieldKind.List:
            {
                sb.AppendLine($"{ind}{{");
                sb.AppendLine($"{ind}    if (source.Length - offset < 2) __PixiuThrowEof();");
                sb.AppendLine($"{ind}    var __cnt = (int)BinaryPrimitives.ReadUInt16BigEndian(source.Slice(offset, 2)); offset += 2;");

                // LOH 放大攻击预防御：在分配任何数组或 List 容量前校验剩余线格式字节是否足以承载 __cnt 个元素
                if (m.MinElementWireBytes > 0)
                {
                    sb.AppendLine($"{ind}    if ((long)source.Length - offset < (long)__cnt * {m.MinElementWireBytes}L) __PixiuThrowEof();");
                }
                else
                {
                    sb.AppendLine($"{ind}    if (__cnt > {MaxZeroWireElementCollectionCount}) __PixiuThrowLengthOverflow(\"{m.Name}\");");
                }

                if (m.Kind == FieldKind.Array)
                    sb.AppendLine($"{ind}    var __col = __cnt == 0 ? Array.Empty<{m.ElementDeclTypeFullName}>() : new {m.ElementDeclTypeFullName}[__cnt];");
                else
                    sb.AppendLine($"{ind}    var __col = new List<{m.ElementDeclTypeFullName}>(__cnt);");

                sb.AppendLine($"{ind}    for (var __i = 0; __i < __cnt; __i++)");
                sb.AppendLine($"{ind}    {{");
                if (m.ElementKind == FieldKind.Enum)
                {
                    var esz = GetPrimitiveByteSize(m.EnumUnderlyingForElement);
                    var itemRead = $"({m.ElementTypeFullName})({GetReadPrimitiveExpr(m.EnumUnderlyingForElement)})";
                    sb.AppendLine($"{ind}        if (source.Length - offset < {esz}) __PixiuThrowEof();");
                    sb.AppendLine($"{ind}        var __item = {itemRead}; offset += {esz};");
                }
                else if (GetPrimitiveByteSize(m.ElementKind) > 0)
                {
                    var esz = GetPrimitiveByteSize(m.ElementKind);
                    sb.AppendLine($"{ind}        if (source.Length - offset < {esz}) __PixiuThrowEof();");
                    sb.AppendLine($"{ind}        var __item = {GetReadPrimitiveExpr(m.ElementKind)}; offset += {esz};");
                }
                else if (m.ElementKind == FieldKind.String)
                {
                    sb.AppendLine($"{ind}        if (source.Length - offset < 2) __PixiuThrowEof();");
                    sb.AppendLine($"{ind}        var __elen = (int)BinaryPrimitives.ReadUInt16BigEndian(source.Slice(offset, 2)); offset += 2;");
                    sb.AppendLine($"{ind}        if (source.Length - offset < __elen) __PixiuThrowEof();");
                    sb.AppendLine($"{ind}        var __item = __elen == 0 ? string.Empty : Encoding.UTF8.GetString(source.Slice(offset, __elen)); offset += __elen;");
                }
                else if (m.IsElementNullableRef)
                {
                    sb.AppendLine($"{ind}        if (source.Length - offset < 1) __PixiuThrowEof();");
                    sb.AppendLine($"{ind}        var __ehas = source[offset++];");
                    sb.AppendLine($"{ind}        var __item = __ehas == 0 ? null! : {m.ElementTypeFullName}.Decode(source, ref offset, depth + 1);");
                }
                else
                {
                    sb.AppendLine($"{ind}        var __item = {m.ElementTypeFullName}.Decode(source, ref offset, depth + 1);");
                }

                if (m.Kind == FieldKind.Array)
                    sb.AppendLine($"{ind}        __col[__i] = __item;");
                else
                    sb.AppendLine($"{ind}        __col.Add(__item);");

                sb.AppendLine($"{ind}    }}");
                sb.AppendLine($"{ind}    {res} = __col;");
                sb.AppendLine($"{ind}}}");
                break;
            }
        }
    }

    private static void EmitWritePrimitive(StringBuilder sb, string ind, FieldKind kind, string expr)
    {
        switch (kind)
        {
            case FieldKind.Bool: sb.AppendLine($"{ind}destination[offset++] = ({expr}) ? (byte)1 : (byte)0;"); break;
            case FieldKind.Byte: sb.AppendLine($"{ind}destination[offset++] = {expr};"); break;
            case FieldKind.SByte: sb.AppendLine($"{ind}destination[offset++] = unchecked((byte)({expr}));"); break;
            case FieldKind.Int16: sb.AppendLine($"{ind}BinaryPrimitives.WriteInt16BigEndian(destination.Slice(offset, 2), {expr}); offset += 2;"); break;
            case FieldKind.UInt16: sb.AppendLine($"{ind}BinaryPrimitives.WriteUInt16BigEndian(destination.Slice(offset, 2), {expr}); offset += 2;"); break;
            case FieldKind.Int32: sb.AppendLine($"{ind}BinaryPrimitives.WriteInt32BigEndian(destination.Slice(offset, 4), {expr}); offset += 4;"); break;
            case FieldKind.UInt32: sb.AppendLine($"{ind}BinaryPrimitives.WriteUInt32BigEndian(destination.Slice(offset, 4), {expr}); offset += 4;"); break;
            case FieldKind.Int64: sb.AppendLine($"{ind}BinaryPrimitives.WriteInt64BigEndian(destination.Slice(offset, 8), {expr}); offset += 8;"); break;
            case FieldKind.UInt64: sb.AppendLine($"{ind}BinaryPrimitives.WriteUInt64BigEndian(destination.Slice(offset, 8), {expr}); offset += 8;"); break;
            case FieldKind.Single: sb.AppendLine($"{ind}BinaryPrimitives.WriteSingleBigEndian(destination.Slice(offset, 4), {expr}); offset += 4;"); break;
            case FieldKind.Double: sb.AppendLine($"{ind}BinaryPrimitives.WriteDoubleBigEndian(destination.Slice(offset, 8), {expr}); offset += 8;"); break;
        }
    }

    private static string GetReadPrimitiveExpr(FieldKind kind) => kind switch
    {
        FieldKind.Bool => "source[offset] != 0",
        FieldKind.Byte => "source[offset]",
        FieldKind.SByte => "unchecked((sbyte)source[offset])",
        FieldKind.Int16 => "BinaryPrimitives.ReadInt16BigEndian(source.Slice(offset, 2))",
        FieldKind.UInt16 => "BinaryPrimitives.ReadUInt16BigEndian(source.Slice(offset, 2))",
        FieldKind.Int32 => "BinaryPrimitives.ReadInt32BigEndian(source.Slice(offset, 4))",
        FieldKind.UInt32 => "BinaryPrimitives.ReadUInt32BigEndian(source.Slice(offset, 4))",
        FieldKind.Int64 => "BinaryPrimitives.ReadInt64BigEndian(source.Slice(offset, 8))",
        FieldKind.UInt64 => "BinaryPrimitives.ReadUInt64BigEndian(source.Slice(offset, 8))",
        FieldKind.Single => "BinaryPrimitives.ReadSingleBigEndian(source.Slice(offset, 4))",
        FieldKind.Double => "BinaryPrimitives.ReadDoubleBigEndian(source.Slice(offset, 8))",
        _ => throw new InvalidOperationException(),
    };

    private static string GetCSharpPrimitiveKeyword(FieldKind kind) => kind switch
    {
        FieldKind.Byte => "byte",
        FieldKind.SByte => "sbyte",
        FieldKind.Int16 => "short",
        FieldKind.UInt16 => "ushort",
        FieldKind.Int32 => "int",
        FieldKind.UInt32 => "uint",
        FieldKind.Int64 => "long",
        FieldKind.UInt64 => "ulong",
        _ => "int",
    };

    private static string GetDeclKeyword(TypeDeclarationSyntax syntax) => syntax switch
    {
        RecordDeclarationSyntax r when r.ClassOrStructKeyword.IsKind(SyntaxKind.StructKeyword) => "record struct",
        RecordDeclarationSyntax => "record class",
        StructDeclarationSyntax => "struct",
        _ => "class",
    };

    private static bool HasAttribute(ISymbol symbol, string attrFullName)
    {
        foreach (var attr in symbol.GetAttributes())
        {
            if (attr.AttributeClass?.ToDisplayString() == attrFullName) return true;
        }
        return false;
    }

    private static string BuildSafeFileName(INamedTypeSymbol type)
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
