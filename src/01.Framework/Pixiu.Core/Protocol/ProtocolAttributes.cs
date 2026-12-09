namespace Pixiu.Protocol;

/// <summary>
/// 声明协议消息类型与其唯一协议号、双平面路由目标及鉴权要求，供 <c>Pixiu.Generators</c> 增量源生成器
/// 在编译期自动生成零反射的 <see cref="ProtoRouteTable"/>、<c>Type &lt;-&gt; ProtoId</c> 映射以及协议号冲突校验（<c>PIXIU001</c>）。
/// </summary>
/// <remarks>
/// 支持两种贴法（完美适配 <c>protoc</c> 生成的 Protobuf 类）：
/// <list type="bullet">
///   <item>直接贴在业务 <c>partial</c> 类或结构体上（可放在独立的 <c>ProtoBindings.cs</c> 中，重新运行 <c>protoc</c> 不会覆盖）。</item>
///   <item>以程序集特性 <c>[assembly: PixiuMessage(typeof(MyProto), 13015, RoutePlane.BattleRealtime)]</c> 形式集中绑定外部程序集生成的 Protobuf 类型。</item>
/// </list>
/// </remarks>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct | AttributeTargets.Assembly, AllowMultiple = true, Inherited = false)]
public sealed class PixiuMessageAttribute : Attribute
{
    /// <summary>绑定的强类型消息类型（当直接贴在类/结构体上时为 <see langword="null"/>，由源生成器自动取目标类型）。</summary>
    public Type? MessageType { get; }

    /// <summary>全局唯一协议号（1..65535）。</summary>
    public ushort ProtoId { get; }

    /// <summary>该协议归属的网关双平面路由目标（默认 <see cref="RoutePlane.OuterBusiness"/>）。</summary>
    public RoutePlane Plane { get; }

    /// <summary>处理该协议前是否要求客户端已完成网关鉴权（默认 <see langword="true"/>）。</summary>
    public bool RequiresAuth { get; }

    /// <summary>
    /// 直接贴在消息类或结构体上声明协议号与路由平面。
    /// </summary>
    public PixiuMessageAttribute(
        ushort protoId,
        RoutePlane plane = RoutePlane.OuterBusiness,
        bool requiresAuth = true)
    {
        ProtoId = protoId;
        Plane = plane;
        RequiresAuth = requiresAuth;
    }

    /// <summary>
    /// 以程序集特性形式为外部程序集中的 Protobuf/消息类型绑定协议号与路由平面。
    /// </summary>
    public PixiuMessageAttribute(
        Type messageType,
        ushort protoId,
        RoutePlane plane = RoutePlane.OuterBusiness,
        bool requiresAuth = true)
    {
        MessageType = messageType;
        ProtoId = protoId;
        Plane = plane;
        RequiresAuth = requiresAuth;
    }
}

/// <summary>
/// 声明协议消息处理方法，供 <c>Pixiu.Generators</c> 增量源生成器在编译期自动生成零反射的
/// <see cref="StaticMessageDispatcher{TContext}"/> 绑定、高速 <c>switch</c> 分发代码以及 Orleans 外围平面 <c>IOuterPacketHandlerRegistry</c> 强类型自动回包绑定。
/// </summary>
/// <remarks>
/// 支持的方法签名（实例方法或静态方法均可）：
/// <list type="bullet">
///   <item><c>ValueTask / Task Method(TContext ctx, TMessage msg)</c> — 自动解码强类型请求消息；在 Outer 平面可通过 <c>OuterPacketContext.SetReply</c> 动态回包。</item>
///   <item><c>ValueTask / Task Method(TContext ctx, uint msgId, TMessage msg)</c> — 同上，同时透传客户端消息序号 <c>MessageId</c>。</item>
///   <item><c>ValueTask&lt;TResponse&gt; / Task&lt;TResponse&gt; Method(TContext ctx, [uint msgId,] TMessage msg)</c> — （Outer 平面专属）自动从 <c>TResponse</c> 上的 <see cref="PixiuMessageAttribute"/> 提取回包协议号并零反射编码生成 <c>OuterPacketResponse</c>（亦支持返回可空 <c>TResponse?</c> 或直接返回 <c>OuterPacketResponse</c>）。</item>
///   <item><c>(TContext ctx, PooledPacket packet)</c> 或 <c>(TContext ctx, OuterPacketEnvelope envelope)</c> — 原始包处理器（需显式指定 <c>[PixiuHandler(protoId)]</c>）。</item>
/// </list>
/// 当使用强类型 <c>TMessage</c> 且该类型已标注 <see cref="PixiuMessageAttribute"/> 时，可省略 <c>protoId</c> 参数由源生成器自动推导。
/// </remarks>
[AttributeUsage(AttributeTargets.Method, AllowMultiple = false, Inherited = false)]
public sealed class PixiuHandlerAttribute : Attribute
{
    /// <summary>显式绑定的协议号；为 0 时由源生成器自动从消息参数类型上的 <see cref="PixiuMessageAttribute"/> 推导。</summary>
    public ushort ProtoId { get; }

    /// <summary>自动从强类型消息参数上的 <see cref="PixiuMessageAttribute"/> 推导协议号。</summary>
    public PixiuHandlerAttribute()
    {
        ProtoId = 0;
    }

    /// <summary>显式绑定指定协议号。</summary>
    public PixiuHandlerAttribute(ushort protoId)
    {
        ProtoId = protoId;
    }
}

/// <summary>
/// 声明极简纯 <see cref="Span{T}"/> 零 GC 二进制编解码源生成目标（无需 <c>protoc</c> 与任何外部序列化库依赖）。
/// </summary>
/// <remarks>
/// 贴在任意 <c>partial struct</c> / <c>partial record struct</c> / <c>partial class</c> 上后，<c>Pixiu.Generators</c> 会在编译期自动生成：
/// <list type="bullet">
///   <item><c>int GetEncodedSize()</c>：精确计算大端序编码后的线上字节数。</item>
///   <item><c>int Encode(Span&lt;byte&gt; destination)</c> 与 <c>byte[] ToBytes()</c>：零反射编码（纯值类型结构体全程 0 GC）。</item>
///   <item><c>static T Decode(ReadOnlySpan&lt;byte&gt; source)</c>：零反射解码，并与 <c>[PixiuMessage]</c> / <c>[PixiuHandler]</c> 自动无缝衔接。</item>
/// </list>
/// 支持全部基础数值类型、枚举、<c>string</c>、<c>byte[]</c>、数组/<c>List&lt;T&gt;</c> 以及嵌套 <c>[PixiuBinary]</c> 子结构体。
/// </remarks>
[AttributeUsage(AttributeTargets.Struct | AttributeTargets.Class, AllowMultiple = false, Inherited = false)]
public sealed class PixiuBinaryAttribute : Attribute
{
}

/// <summary>
/// 标记在 <see cref="PixiuBinaryAttribute"/> 类型的字段或属性上，指示二进制源生成器忽略该成员（如缓存/临时计算字段）。
/// </summary>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Field, AllowMultiple = false, Inherited = false)]
public sealed class PixiuIgnoreAttribute : Attribute
{
}

/// <summary>
/// 可选的程序集级协议模块命名特性：当多个相互引用的程序集均声明了 <see cref="PixiuMessageAttribute"/> 时，
/// 可显式指定生成的静态协议注册表类名为 <c>PixiuGeneratedProtocol_{ModuleName}</c>（未指定且上游已存在公开 <c>PixiuGeneratedProtocol</c> 时亦会自动按程序集名隔离以避免 <c>CS0436</c> 冲突）。
/// </summary>
[AttributeUsage(AttributeTargets.Assembly, AllowMultiple = false, Inherited = false)]
public sealed class PixiuProtocolModuleAttribute : Attribute
{
    /// <summary>协议模块短名称（将净化为合法 C# 标识符后缀）。</summary>
    public string ModuleName { get; }

    /// <summary>初始化协议模块命名特性。</summary>
    /// <param name="moduleName">协议模块短名称（例如 <c>"SharedProto"</c>、<c>"Guild"</c>）。</param>
    public PixiuProtocolModuleAttribute(string moduleName)
    {
        ModuleName = moduleName ?? string.Empty;
    }
}
