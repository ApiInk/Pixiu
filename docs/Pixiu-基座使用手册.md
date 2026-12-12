# Pixiu（貔貅）基座使用手册

> 面向接入程序员的**工程使用文档**。目标是：拿到本仓库或 NuGet 包后，知道每个模块解决什么问题、应该调用哪些 API、调用顺序是什么、有哪些不可踩的边界。
>
> 适用版本：当前工作树 `1.3.2` 审计加固基线（含后续审计修复）。目标框架：`net10.0` (LTS) / `net11.0`。  
> 相关文档：架构与营销性总览见 `README.zh-CN.md`；本文聚焦**怎么用**。

---

## 目录

1. [心智模型与包地图](#1-心智模型与包地图)
2. [5 分钟快速上手](#2-5-分钟快速上手)
3. [协议、帧与序列化](#3-协议帧与序列化)
4. [网关与会话](#4-网关与会话)
5. [客户端 SDK](#5-客户端-sdk)
6. [源生成器与 Protobuf 绑定](#6-源生成器与-protobuf-绑定)
7. [战斗基座：ECS 与场景](#7-战斗基座ecs-与场景)
8. [AOI：双环迟滞视野](#8-aoi双环迟滞视野)
9. [GAS-Lite 战斗机制](#9-gas-lite-战斗机制)
10. [导航与移动反作弊](#10-导航与移动反作弊)
11. [BattleNodeServer 与自定义 RPC](#11-battlenodeserver-与自定义-rpc)
12. [持久化、WAL 与资产安全](#12-持久化wal-与资产安全)
13. [InternalRpc 与集群控制面](#13-internalrpc-与集群控制面)
14. [Outer / Orleans 外围集群](#14-outer--orleans-外围集群)
15. [调度体系](#15-调度体系)
16. [算法库](#16-算法库)
17. [配置加载与热更](#17-配置加载与热更)
18. [监控、审计与运维](#18-监控审计与运维)
19. [生产接入清单与边界](#19-生产接入清单与边界)
20. [API 速查与排错](#20-api-速查与排错)

---

## 1. 心智模型与包地图

Pixiu 是 **NativeAOT 热路径 + Orleans 有状态 Actor 外围** 的混合基座：

```text
Client(TCP/UDP/KCP/WS)
   │  14B 帧头 + CRC32 + 可选 AES-256-GCM/HMAC 票据
   ▼
GatewayServer (Pixiu.Gateway.Core, NativeAOT)
   ├─ SessionRegistry / GatewaySession / LoginAdmission / SessionHold
   ├─ ShardedOutboundDispatcher（三级 QoS + 合包 + 背压）
   ├─ BattlePlaneBridge ──InternalRpc──▶ BattleNodeServer
   └─ OuterPlaneBridge  ──InternalRpc──▶ OuterIngressServer / Orleans Silo
                                              │
BattleNodeServer (Pixiu.Battle.Core)          │
   └─ EcsSceneInstance：ECS + AOI + Sync + Combat + Navigation
                                              │
                             WAL ──至少一次投递──▶ SettlementConsumerGrain
                                              │
                                AdoNetTransactionalInbox（单库本地事务）
```

### 1.1 包与职责

| 包 | 命名空间前缀 | 用途 | 是否 NativeAOT |
| --- | --- | --- | --- |
| `Pixiu` | 全部聚合 | 懒人总包：Core + Gateway + Battle + Client + Bindings + Generators | 是 |
| `Pixiu.Core` | `Pixiu.Protocol` / `Pixiu.Transport` / `Pixiu.Persistence` / `Pixiu.Cluster` / `Pixiu.Algorithms` / `Pixiu.Scheduling` / `Pixiu.Config` / `Pixiu.Observability` / `Pixiu.InternalRpc` | 帧协议、传输、InternalRpc、WAL、集群、算法、调度、配置、监控 | 是 |
| `Pixiu.Gateway` (`Pixiu.Gateway.Core`) | `Pixiu.Gateway.Core` | 四协议网关、鉴权、排队、重连、双平面桥、下行调度 | 是 |
| `Pixiu.Battle` (`Pixiu.Battle.Core`) | `Pixiu.Battle.Core.Ecs` / `Pixiu.AOI` / `Pixiu.Combat.Core` / `Pixiu.Navigation` / `Pixiu.Sync` | ECS、AOI、战斗管线、寻路、反作弊、三级同步 | 是 |
| `Pixiu.Client` | `Pixiu.Client` | 零反射 C# 客户端 SDK | 是 |
| `Pixiu.Outer.Abstractions` | `Pixiu.Outer.Abstractions` | Grain 契约、结算处理器基类、Outer 协议对象 | JIT |
| `Pixiu.Outer.Orleans` | `Pixiu.Outer.Grains` | OuterIngressServer、ClusterDirectoryGrain、SessionAnchorGrain、SettlementConsumerGrain | JIT |
| `Pixiu.Protobuf.Bindings` | `Pixiu.Protobuf.Bindings` | `.proto`/`.desc`/`pixiu.proto.json` 编译期绑定生成器 | 是 |
| `Pixiu.Templates` | — | `dotnet new pixiu-gateway/battle/outer/demo` 脚手架 | — |

### 1.2 关键边界（必须先读）

1. **单场景单线程 Tick**：一个 `EcsSceneInstance` 在一条逻辑线程内无锁推进；横向扩展靠多场景/多节点。
2. **资产语义分层**：WAL + Inbox 提供“至少一次投递 + 单库本地事务精确一次生效”，**不是**跨库分布式 ACID；跨分库交易需单库收口或 TCC/Saga。
3. **内网控制面假设**：`InternalRpc` 与监控 HTTP 默认只应在 VPC/环回内使用，生产严禁裸奔公网。
4. **玩家资产最高优先级**：消耗/产出同事务、幂等键 + 幂等窗口、失败 Fail 而非静默吞、变更统一走资产出口。详见 [第 12 章](#12-持久化wal-与资产安全)。
5. **池化对象生命周期**：`PooledPacket` / `PooledInternalFrame` / `ArrayPool` 租借缓冲区用后必须 `Dispose()` 或归还；`PayloadSpan` 不得跨异步持有。

---

## 2. 5 分钟快速上手

### 2.1 安装与脚手架

```bash
# 使用发布包
dotnet add package Pixiu
# 仅在 Orleans Silo 宿主追加
dotnet add package Pixiu.Outer.Orleans

# 安装模板
dotnet new install Pixiu.Templates
dotnet new pixiu-demo -n MyPixiuDemo
cd MyPixiuDemo && dotnet run
```

从源码构建/验证：

```bash
dotnet build Pixiu.slnx -c Release
dotnet test tests/Pixiu.Tests/Pixiu.Tests.csproj -c Release
dotnet pack Pixiu.slnx -c Release -o ./artifacts/nupkgs
dotnet new install ./artifacts/nupkgs/Pixiu.Templates.1.3.2.nupkg
```

仓库内可视化 Demo：

```bash
dotnet run --project samples/Pixiu.Showcase.Arena -c Release
# 浏览器打开 http://localhost:15000/demo
```

### 2.2 最小三端组成

```csharp
using System.Net;
using Pixiu.Battle.Core;
using Pixiu.Battle.Core.Ecs;
using Pixiu.Gateway.Core;
using Pixiu.Protocol;
using Pixiu.Transport;

// 1) 战斗节点：启动 ECS 场景并自动驱动 Tick
var battle = new BattleNodeServer(
    "battle-1",
    new IPEndPoint(IPAddress.Loopback, 0),
    tickIntervalMs: 50,
    logger: null,
    sceneFactory: new EcsSceneActorFactory(sc =>
    {
        sc.Pipeline.Add(new MyGameSystem());   // 自己的 ISceneSystem
        sc.Pipeline.Add(sc.BroadcastSystem);   // 自定义工厂时需自行注册广播末端
    }));
battle.Start();

// 2) 网关：监听 WebSocket，桥接战斗节点
var gwOptions = new GatewayOptions
{
    GatewayId = "gw-1",
    Protocol = new ProtocolOptions { ValidateCrc32 = true, Cipher = NoOpPacketCipher.Instance },
};
gwOptions.Transport.Listeners.Add(new ListenEndpointOptions
{
    Ip = "127.0.0.1", Port = 0,
    Protocol = TransportProtocol.WebSocket,
    WebSocket = { Path = "/ws" },
});

await using var bridge = new BattlePlaneBridge("gw-1");
await bridge.ConnectBattleNodeAsync("battle-1", battle.BoundEndPoint!);

await using var gw = new GatewayServer(
    gwOptions,
    routeTable: PixiuGeneratedProtocol.CreateRouteTable(),
    authenticator: new MyAuthenticator(),
    battleForwarder: bridge);
bridge.AttachOutbound(gw.Outbound);
gw.Start();

var wsPort = gw.GetBoundEndPoint(TransportProtocol.WebSocket)!.Port;
```

### 2.3 客户端连入

```csharp
using Pixiu.Client;

await using var client = new PixiuGameClient();
await client.ConnectWebSocketAsync(new Uri($"ws://127.0.0.1:{wsPort}/ws"));
var auth = await client.AuthenticateByRoleIdAsync(10001); // 仅本地开发；生产用票据鉴权
Console.WriteLine(auth.Success);

var reply = await client.RequestRawAsync(13001, payload, expectedReplyProtoId: 13002);
await client.DisconnectAsync();
```

> 生产鉴权请使用 `AuthenticateWithTicketAsync(...)` 与 `HmacTicketGatewayAuthenticator`，不要开启 `AllowInsecureDevAuth`。

---

## 3. 协议、帧与序列化

### 3.1 帧格式与 `ProtocolOptions`

默认帧为 **14 字节大端头 + 载荷**：

```text
[4B 长度(Bit31=压缩标志)] [2B ProtoId] [4B MessageId] [4B CRC32] [Payload]
```

```csharp
using Pixiu.Protocol;

var options = new ProtocolOptions
{
    MaxPackageLength = 1024 * 1024,
    ValidateCrc32 = true,
    Cipher = NoOpPacketCipher.Instance,   // 或 LcgXorPacketCipher.Instance（仅混淆）
    CompressionThresholdBytes = 256,
};
```

关键常量/属性：

- `ProtocolOptions.HeaderSize = 14`、`CompressedLengthFlag = 0x8000_0000u`、`MinProtoId = 100`。
- `MaxPackageLength` **包含帧头**；超过会被解码器拒绝。
- `Cipher` 是轻量混淆；真正加密用 `AeadCipher` + AES-256-GCM。
- `FrameCodec` 默认 `DefaultGamePacketFrameCodec.Instance`；可替换为自定义 `IPacketFrameCodec`。

### 3.2 手工编解码

```csharp
var codec = DefaultGamePacketFrameCodec.Instance;
var buffer = new byte[codec.GetMaxEncodedLength(payload.Length, options)];
int written = codec.EncodeToSpan(
    buffer, protoId: 1001, messageId: 1, payload,
    sessionSeed: seed, options, key: ReadOnlySpan<byte>.Empty,
    direction: PacketDirection.ClientToServer);
```

解码侧使用 `GamePacketPipelineFilter(options, onCrcMismatch)`，产出 `PooledPacket`：

```csharp
// PooledPacket 字段
packet.ProtoId;
packet.MessageId;
packet.PayloadSpan;
try { /* 处理 */ } finally { packet.Dispose(); }
```

> `GamePacketEncoder.EncodeSinglePooled` / `EncodeBatchPooled` 返回的是 `ArrayPool<byte>` 租借缓冲，发送完成后必须归还；不要在异步等待期间持有 `ReadOnlySpan<byte>`。

### 3.3 安全原语

命名空间 `Pixiu.Protocol`，核心类 `PixiuSecurityPrimitives`：

```csharp
// 登录服签发票据
var ticket = new PixiuAuthTicket(
    PlayerId: 1, RoleId: 10001,
    IssuedAtUnixMs: now, ExpiresAtUnixMs: now + 60_000);
byte[] signed = PixiuSecurityPrimitives.IssueSignedTicket(hmacSecret32, ticket, clientEcdhPub64);

// 网关验签
bool ok = PixiuSecurityPrimitives.TryVerifySignedTicket(
    hmacSecret32, authPayload,
    out var verified, out var clientPub, out var hmacBound, out var nonceKey);
```

关键常量：

- `MinHmacKeyBytes = 32`、`NonceBytes = 16`、`HmacTagBytes = 32`、`P256PublicKeyBytes = 64`、`RekeySaltBytes = 16`。
- `AesGcmPacketCipher.KeyBytes = 32`、`TagSize = 16`；`AesGcmSessionCipher` 提供 `Encrypt/TryDecrypt`。
- `ReplayWindow64.TryAccept(sequence)`：`0` 永远拒绝，窗口外旧序号拒绝。

AEAD 生效条件：`AeadCipher != null && SessionKey 非空 && payload 非空`；此时优先于普通 `Cipher`，并附加 16B Tag。方向 `PacketDirection.ClientToServer` / `ServerToClient` 必须收发一致。

### 3.4 路由与静态分发

```csharp
var route = new ProtoRouteTable();
route = route.MergeWith(new[]
{
    new ProtoRouteRule(13001, RoutePlane.BattleRealtime),
    new ProtoRouteRule(16001, RoutePlane.OuterBusiness, requiresAuth: true),
}, throwOnConflict: true);
```

- `RoutePlane`：`Unknown / GatewayLocal / BattleRealtime / OuterBusiness`。
- `GatewayProtoIds`：`AuthReq=1003`、`AuthRes=1004`、`ReconnectReq=1007`、`ReconnectRes=1008`、`RekeyNotify=1012`、`RekeyAck=1013`，战斗业务号段 `13000..15999`。
- `StaticMessageDispatcher<TContext>`：启动期 `Register<T>(...)` / `RegisterRaw(...)`，然后 `Freeze()`；`Freeze()` 后再注册会抛异常。
- `PixiuPacketSerializer<T>`：强类型 `Encode/Decode` 的低层注册入口；业务通常直接用源生成器产物。

---

## 4. 网关与会话

### 4.1 `GatewayOptions` 与生命周期

```csharp
var opt = new GatewayOptions
{
    GatewayId = "gw-1",
    AllowInsecureDevAuth = false,
    ReconnectGraceSeconds = 15,
    AeadRekeyThreshold = 0x7000_0000u,
    AeadHardSequenceLimit = 0x7FFF_FFF0u,
    MonitoringHttpIp = "127.0.0.1",
    MonitoringHttpPort = -1,
};
opt.Transport.Listeners.Add(new ListenEndpointOptions
{
    Ip = "0.0.0.0", Port = 9000, Protocol = TransportProtocol.Tcp,
});
opt.MapStaticHtml("/health-ui", html);
```

关键配置组：

| 组 | 代表字段 | 说明 |
| --- | --- | --- |
| 传输 | `Transport.Listeners` / `MaxConnections` | 四协议监听；`Port=0` 启动时分配随机端口 |
| 协议 | `Protocol` | 见第 3 章 |
| 下行 | `OutboundShardCount`、`OutboundTargetTickHz`、`OutboundMaxCoalesceBatch`、`OutboundShed*ThresholdPct` | 三级 QoS、合包、背压 shedding |
| 安全 | `AllowInsecureDevAuth`、`EnableAntiReplay`、`AeadRekeyThreshold`、`AeadHardSequenceLimit` | 默认安全关闭裸奔鉴权 |
| 登录 | `MaxOnlineRoles`、`MaxAdmissionsPerSecond`、`QueuePriorityResolver` | 开服削峰排队 |
| 运维 | `MonitoringHttpIp/Port`、`AdminBearerToken`、`EnableAdminHttp` | 非环回监控端口必须配 Bearer Token |

生命周期：

```csharp
gw.Start();
gw.GetBoundEndPoint(TransportProtocol.Tcp);
gw.EnterMaintenance("版本更新");
gw.ResumeOpen();
await gw.DrainAndStopAsync(TimeSpan.FromSeconds(5));
```

> `Draining` 不可逆回 `Open`；`ApplyDynamicConfig` 只能热更维护/排队等动态项，端口、绑定 IP、分片数需重启生效。

### 4.2 鉴权器实现

```csharp
using Pixiu.Gateway.Core;

public sealed class MyAuthenticator : IGatewayAuthenticator
{
    public ValueTask<AuthResult> AuthenticateAsync(
        GatewaySession session, ReadOnlyMemory<byte> payload, CancellationToken ct)
    {
        // 校验票据/账号，成功后返回角色与初始路由
        return ValueTask.FromResult(new AuthResult(
            Success: true,
            PlayerId: 123,
            RoleId: 10001,
            CryptoSeed: 0x12345678u,
            InitialSceneKey: "scene:1",
            InitialBattleNodeId: "battle-1",
            InitialSceneId: 100001));
    }
}
```

生产推荐：

```csharp
var authenticator = new HmacTicketGatewayAuthenticator(
    hmacSecret32,
    new HmacTicketAuthenticatorOptions
    {
        RequireEcdhKeyExchange = true,
        RequireHmacBoundEcdhKey = true,
    },
    clockMsProvider: () => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
```

> 公钥绑定要根据链路决定：裸 TCP/KCP 公网链路建议开启 `RequireHmacBoundEcdhKey`；若已有 TLS/WSS 可按安全策略评估。

### 4.3 会话、下行推送与双通道

`GatewaySession` 常用成员：

- 身份：`PlayerId`、`RoleId`、`IsAuthenticated`、`RouteVersion`、`CurrentSceneId/Key`、`BattleNodeId`。
- 加密：`CryptoSeed`、`SessionKeyBytes`、`IsAeadActive`。
- 发送：
  ```csharp
  await session.SendPacketAsync(protoId: 13001, messageId: 0, payload);
  await session.SendPacketAsync(myMessage); // 需源生成器注册
  await session.SendBatchAsync(frames);
  ```
- `messageId = 0` 时服务端分配 `ServerPushSequenceFlag | 序号`；AEAD 下显式 messageId 只允许 `1..0x7FFF_FFFF`，重复或使用 Bit31 会被改派，防止 Nonce 重用。
- UDP 副通道：`AttachUnreliableChannel(sideSession)` / `DetachUnreliableChannel(...)`；`ResolveOutboundChannel(priority, out offloaded)` 按优先级分流。

### 4.4 排队、重连与踢线

```csharp
var admission = gw.LoginAdmission;   // 由 GatewayServer 内部持有
var hold = gw.SessionHold;           // 宽限期重连管理器
```

- `LoginAdmissionController.TryEnqueue(...)`：队列满时返回 `false`；重复 `AuthReq` 会刷新票据与优先级。
- `SessionHoldManager.Hold(session)` / `TryClaim(roleId, token, out held)`：令牌 16 字节，恒定时间比较。
- `ISessionLifecycleObserver.OnHeldSessionExpiredAsync(...)`：宽限期到期时通知业务清理场景实体。
- 重连流程：客户端 `ReconnectReq(roleId, token)` → 网关校验并恢复密钥/窗口/路由 → 明文 `ReconnectRes`（AEAD 会话必须带 37B 确认标签）。

### 4.5 双平面桥接

```csharp
var battleBridge = new BattlePlaneBridge("gw-1");
await battleBridge.ConnectBattleNodeAsync("battle-1", battleEndPoint);
battleBridge.AttachOutbound(gw.Outbound);

await battleBridge.EnterSceneAsync("battle-1", 100001, roleId, x, y, heading);
await battleBridge.LeaveSceneAsync("battle-1", 100001, roleId);
```

- `BattlePlaneBridge.CustomRpcMinId = 101`，`1..100` 为框架保留。
- `OuterPlaneBridge`：
  ```csharp
  var outer = new OuterPlaneBridge("gw-1");
  outer.AttachOutbound(gw.Outbound);
  await outer.ConnectOuterSiloAsync(siloEp, "silo-1");
  var (accepted, routeVersion, prevGw) =
      await outer.BindSessionAsync(roleId, "battle-1", 100001, "scene:1");
  ```
  `CustomRpcMinId = 1000`，`1..999` 为框架保留。
- `ShardedOutboundDispatcher.TryEnqueue(...)` 非阻塞；背压时返回 `false`。默认分类：`13030→Low`、`13002/13003/13020→Normal`、其余 `Critical`。

---

## 5. 客户端 SDK

命名空间 `Pixiu.Client`：

```csharp
var clientOptions = new PixiuClientOptions
{
    HeartbeatInterval = TimeSpan.FromSeconds(5),
    ConnectTimeout = TimeSpan.FromSeconds(5),
    DefaultRequestTimeout = TimeSpan.FromSeconds(10),
};
await using var client = new PixiuGameClient(clientOptions);

await client.ConnectTcpAsync("127.0.0.1", 9000);
// 或：await client.ConnectWebSocketAsync(new Uri("ws://127.0.0.1:9000/ws"));

var auth = await client.AuthenticateWithTicketAsync(signedTicket, enableEcdhKeyExchange: true);
if (!auth.Success) throw new InvalidOperationException("login failed");

uint seq = await client.SendAsync(13001, payload);
var reply = await client.RequestRawAsync(13001, payload, expectedReplyProtoId: 13002);
var typed = await client.RequestAsync<MyReq, MyRes>(new MyReq());
```

关键 API/事件：

- 状态：`IsConnected`、`RoleId`、`RouteVersion`、`LastRttMs`、`ReconnectToken`。
- 事件：`PacketReceived`、`QueueStatusChanged`、`MaintenanceNoticeReceived`、`Disconnected`、`SessionRekeyed`。
- 重连：`ReconnectTcpAsync(...)` / `ReconnectWebSocketAsync(...)`；需先成功登录并持有 `ReconnectToken`，服务端开启 `ReconnectGraceSeconds`。
- `InboundPackets` 满时丢弃最旧包；生产不要用 `IgnoreTlsCertificateErrors`。

---

## 6. 源生成器与 Protobuf 绑定

### 6.1 `[PixiuBinary]` 零反射编解码

```csharp
using Pixiu.Protocol;

[PixiuBinary]
[PixiuMessage(13101, RoutePlane.BattleRealtime)]
public partial struct Move
{
    public long RoleId;
    public float X;
    public float Y;
    public float Heading;
}

var m = new Move { RoleId = 1, X = 10, Y = 20, Heading = 0 };
byte[] bytes = m.ToBytes();
var decoded = Move.Decode(bytes);
```

生成成员：`GetEncodedSize()`、`Encode(Span<byte>)`、`ToBytes()`、`static Decode(ReadOnlySpan<byte>)` 及游标重载。

约束：

- 类型及所有外层嵌套类型必须 `partial`。
- 不支持抽象/泛型/静态类，引用类需可访问无参构造。
- 只序列化可写成员；`[PixiuIgnore]` 可跳过。
- 字符串/数组/集合长度上限 65535；递归深度上限 32；解码前按元素最小线宽做 long 乘法防 LOH DoS。

### 6.2 `[PixiuMessage]` / `[PixiuHandler]`

```csharp
[PixiuMessage(13101, RoutePlane.BattleRealtime)]
public partial struct MoveReq { public float X; public float Y; }

[PixiuHandler]
public static class BattleHandlers
{
    public static ValueTask Handle(MyContext ctx, uint msgId, in MoveReq req)
    {
        ctx.Move(req.X, req.Y);
        return ValueTask.CompletedTask;
    }
}
```

生成物：

- `Pixiu.Protocol.Generated.PixiuGeneratedProtocol`（模块名时为 `PixiuGeneratedProtocol_{Module}`）：`CreateRouteTable()`、`GetProtoId<T>()`、`EncodeToBytes<T>()`、`Decode<T>()`、`TryGetRoute(...)`。
- `PixiuGeneratedHandlers_{Handler}`：提供 `RegisterGeneratedHandlers(this StaticMessageDispatcher<T>, handler)` / `TryDispatchGenerated(...)`。
- Outer 平面可生成 `RegisterGeneratedOuterHandlers` / `Add{Handler}OuterHandlers`，支持 `ValueTask<TResponse>` 回包。

### 6.3 Protobuf 绑定生成器

CLI：

```bash
dotnet <Pixiu.Protobuf.Bindings.dll> --out ./PixiuProtobufBindings.g.cs --proto a.proto;b.proto --map pixiu.proto.json --module Shop
```

`pixiu.proto.json` 示例：

```json
{
  "csharpNamespace": "MyGame.Protocol",
  "defaultPlane": "OuterBusiness",
  "defaultAuth": true,
  "strictVerify": true,
  "messages": {
    "ShopBuyReq": 16001,
    "ShopBuyRes": { "id": 16002, "plane": "OuterBusiness", "auth": true }
  }
}
```

MSBuild 开关：`PixiuProtobufBindingsEnabled`、`PixiuEnableDefaultProtoMap`、`PixiuAutoCompileOptionsProto`、`PixiuProtobufIncludeDir`、`PixiuProtocolModule`。诊断码 `PIXIUPROTO000..004`；缺少 `messages` 对象会产生 `PIXIUPROTO002` 错误，不会静默生成 0 条绑定。

---

## 7. 战斗基座：ECS 与场景

命名空间：`Pixiu.Ecs`、`Pixiu.Battle.Core.Ecs`。

### 7.1 `EcsWorld` 与 Sparse-Set

```csharp
using Pixiu.Ecs;
using Pixiu.Battle.Core.Ecs;

var world = new EcsWorld(initialEntityCapacity: 2048);
Entity e = world.CreateEntity(externalId: 123);
ref var tr = ref world.Set(e, new Transform2DComponent { X = 10, Y = 20, MoveSpeed = 380f });
tr.X += 1f;

if (world.TryGet<Transform2DComponent>(e, out var t)) Console.WriteLine(t.X);
world.DeferDestroy(e);
world.FlushDeferredDestroys();
```

关键语义：

- `Entity` 是代际句柄；`Null` 表示无效，销毁后旧句柄失效。
- `Get<T>` 未挂载组件会抛 `KeyNotFoundException`，先用 `Has<T>` / `TryGet<T>`。
- 遍历组件池时只能 `DeferDestroy`，帧末统一 `FlushDeferredDestroys`。
- `externalId` 常用来绑定玩家 `RoleId`，通过 `TryGetByExternalId` 反查。

### 7.2 通用组件

`GenericComponents` 提供：

- `EntityIdentityComponent { Key, TemplateId, Faction }`
- `Transform2DComponent { X, Y, Heading, MoveSpeed }`
- `VitalComponent`、`StateTagComponent`、`PlayerBindingComponent`、`MoveIntentComponent`、`AttackIntentComponent`、`AoiMemberComponent`
- `CombatProfileComponent { Attrs, Buffs, Cooldowns, ChargeCooldowns, AbilityTimeline, Shields, Threat }`
- `TickPayloadArena(chunkSize=65536).Rent(int) / Reset()`：帧内共享载荷，切片只在当前帧有效。
- `SimPayloadCodec.EncodeEntityEnter/Leave/MoveOrStop/HpSnapshot/EntityDie/DamageFloat`。

### 7.3 `EcsSceneInstance`

```csharp
using Pixiu.Battle.Core.Ecs;
using Pixiu.AOI;

var scene = new EcsSceneInstance(
    sceneId: 100001,
    outbound: battleNodeServer,       // ISceneOutboundSink
    tickIntervalMs: 50,
    aoiCellSize: 1500f,
    aoiEnterRadius: 6000f,
    aoiLeaveBuffer: 1000f);

scene.Pipeline.Add(new MyAiSystem());
scene.Pipeline.Add(scene.BroadcastSystem); // 若自行构造，必须把广播系统放末端

var key = new AoiEntityKey(EntityKind.Player, roleId);
Entity player = scene.SpawnEntity(
    key, x: 0f, y: 0f, heading: 0f,
    maxHp: 1000, maxMp: 200, moveSpeed: 380f,
    faction: 1, isObserver: true, gatewayNodeId: "gw-1");

scene.TryEnqueueInput(in input);
scene.StepTick(nowMs: 1000, deltaMs: 50);
var metrics = scene.GetMetrics();
await scene.DisposeAsync();
```

常用 API：

| API | 用途 |
| --- | --- |
| `SpawnEntity(...)` / `DespawnEntity(key)` | 生成/销毁实体；重复 key/externalId/AOI 记录会抛异常，先 Despawn |
| `ResolveEntity(key)` / `UpdateObserverGateway(...)` | 键到实体、网关归属更新 |
| `TryEnqueueInput(in SceneInput)` / `RecordInputsProcessed(n)` | 输入队列与帧内计数 |
| `SetEntityMoveSpeed(key, speed)` | 运行时改移速（Buff/坐骑） |
| `ValidateClientMove(entity, ref x, ref y, nowMs)` | 反作弊校验并回写权威坐标 |
| `SendAuthoritativePositionCorrection(key, messageId)` | 给移动者拉回权威位置 |
| `EnqueueAoiDiffToSync(AoiDiff)` | 把 AOI 进出事件交给同步引擎 |
| `StepTick(nowMs, deltaMs)` | 推进一帧；内部执行管线 + 帧末延迟销毁/Arena 回收 |

### 7.4 自定义系统

```csharp
using Pixiu.Battle.Core.Ecs;

public sealed class MyAiSystem : ISceneSystem
{
    public string Name => "MyAi";

    public void OnTick(SceneTickContext ctx)
    {
        var pool = ctx.World.GetPool<Transform2DComponent>();
        var spans = (pool.Entities, pool.Values);
        for (int i = 0; i < spans.Entities.Length; i++)
        {
            ref var tr = ref spans.Values[i];
            // 确定性逻辑，不访问外部非确定状态
        }
    }
}
```

`SceneSystemPipeline`：

- `Add(ISceneSystem)` 链式注册；`ExecuteTick(ctx)` 逐系统隔离异常。
- `MaxConsecutiveFailures`（默认 0 关闭熔断）、`AutoRecoveryAfterMs = 5000`（熔断自动恢复）。
- `SystemFaulted` 事件、`GetSystemHealth()`、`ResetSystemHealth(system)`。

> 异常隔离不会自动恢复业务数据的部分写入。涉及资产的系统必须自己保证幂等与可重试。

---

## 8. AOI：双环迟滞视野

命名空间 `Pixiu.AOI`。

```csharp
using Pixiu.AOI;

var aoi = new DualRingGridAoi(cellSize: 1500f, enterRadius: 6000f, leaveBuffer: 1000f);
var diff = new AoiDiff();

aoi.AddEntity(key, x, y, isObserver: true, diff);
aoi.UpdatePosition(key, newX, newY, diff);
aoi.SetHidden(key, hidden: true, diff);
aoi.RemoveEntity(key, diff);

scene.EnqueueAoiDiffToSync(diff);
diff.Clear(); // 下一帧复用
```

关键语义：

- 进入阈值 `enterRadius`；离开阈值 `enterRadius + leaveBuffer`，迟滞避免边界抖动。
- `AddEntity` 对已存在 key 退化为位置更新。
- 支持任意 `EntityKind` 作为观察者：`Player / Monster / Npc / Stall / Drop / Projectile / Structure`。
- `SetHidden` 使实体不进入他人视野网格，但自身仍可作为观察者看别人。
- `QueryInRadius(...)` 只返回非隐藏实体；`ForEachInBox<TVisitor>` 是零 GC 空间查询入口。
- `CopyObserversOf(...)` 仅玩家观察者；`CopyObserverKeysOf(...)` 返回全部类别。
- 输出的 `List<AoiEntityKey>` 由调用方复用，调用前自行 `Clear()`。

---

## 9. GAS-Lite 战斗机制

命名空间 `Pixiu.Combat.Core`。

### 9.1 属性、冷却、Buff

```csharp
var profile = world.Get<CombatProfileComponent>(entity);

profile.Attrs.SetBase(GenericAttrIds.Attack, 1200);
profile.Attrs.AddBuffModifier(in someModifier, stacks: 1);
profile.Attrs.Recalculate();

profile.Cooldowns.TriggerGcd(nowMs: 1000, gcdMs: 800);
profile.ChargeCooldowns.Configure(skillKey, maxCharges: 3, rechargeMs: 5000, nowMs: 1000);
bool ok = profile.ChargeCooldowns.TryConsumeCharge(skillKey, nowMs: 1500, rechargeMs: 5000, maxCharges: 3);
```

- `CooldownTable`：`IsReady / RemainingMs / Trigger / Reset / Clear`。
- `ChargeCooldownTable`：多充能、GCD、Lockout、ModifyCooldown、GrantCharges。
- `BuffContainer.Apply(source, in def, nowMs)`：互斥组按 `Priority` 顶替；顶替带属性修饰的 Buff 会置 `AttrsDirty`。
- `BuffContainer.Tick(owner, nowMs, callback)`：DoT/HoT 单帧补帧上限 64 次，避免时钟跳变卡死。
- `ApplyModifiersTo(attrs)`：在 `AttrsDirty` 时重算属性。

### 9.2 技能管线

```csharp
var def = new AbilityDefinition
{
    AbilityId = 2001,
    CooldownGroupKey = "fireball",
    CooldownMs = 3000,
    MaxCharges = 2,
    GcdMs = 800,
    WindupMs = 200,
    HitOffsetsMs = [200],
    RecoveryMs = 300,
    CooldownTiming = CooldownCommitTiming.OnCastStart,
};

var target = AbilityTargetSpec.FromDirection(dx, dz);
var reason = profile.AbilityTimeline.TryStartCast(
    caster: key, def, in target, nowMs,
    tags: profile.StateTags, profile.ChargeCooldowns, callbacks: myCallbacks);

if (reason == CastRejectReason.None)
{
    // 每帧调用 Tick，OnAbilityHit 内做空间查询/投射物生成
    profile.AbilityTimeline.Tick(nowMs, tags, isMoving, profile.ChargeCooldowns, myCallbacks);
}
```

约束：

- 只有 `CastRejectReason.None` 表示成功。
- `IAbilityLifecycleCallbacks.TryConsumeCost` 默认 `true`；`OnAbilityHit` 必须实现。
- `OnCastStart` 充能扣除失败会撤销本次施法并返回 `OnCooldown`，绝不免费释放。
- `InterruptOnMove` / `CanCancelActiveCast` / `BlockedByTags` 由定义驱动。

### 9.3 伤害、钩子、护盾

```csharp
var hooks = new CombatHookPipeline(maxRecursionDepth: 4, new EcsCombatEntityAccessor(scene));
hooks.RegisterHook(new MyDamageHook());

var outcome = scene.DamageRule.Calculate(request, scene.Random);
var result = hooks.ExecuteDamage(new DamageTransaction { /* attacker,target,damage... */ });

Console.WriteLine(result.HpLost);
Console.WriteLine(result.ShieldAbsorbed);
```

- `DamageShieldBar.AddShield / Absorb / RemoveById / Clear`：FIFO 最早过期优先抵扣。
- `CombatHookPipeline`：前置钩子可修改伤害、设置 `ShieldAbsorbed`；递归超过深度会熔断。
- 内置 `DefaultLinearDamageRule.Instance` 可替换为业务 `IDamageRule`。
- 结算事件通过 `RingBufferBattleEventSink` 外发；溢出计数与回调必须监控。

### 9.4 空间查询与投射物

```csharp
var area = TargetArea.FromSector(origin, dir, radius: 600f, halfAngleRad: 0.6f);
var filter = new TargetFilter
{
    Caster = casterKey,
    CasterFaction = 1,
    Relation = TargetRelation.Hostile,
    AllowedKinds = EntityKindMask.PlayersAndMonsters,
    SortMode = TargetSortMode.Nearest,
};

Span<TargetHit> hits = stackalloc TargetHit[8];
int count = SpatialTargetQuery.QueryScene(scene, in area, in filter, hits);
```

`TargetArea` 支持 `Circle / Ring / Sector / Obb / Beam / Capsule`；`QueryScene` 返回写入 `hits` 的数量，切片长度即 Top-K 上限。

投射物：

```csharp
var spec = new ProjectileSpawnSpec
{
    SkillId = 2001,
    Caster = casterKey,
    Origin = origin,
    Direction = dir,
    Speed = 1200f,
    MaxDistance = 3000f,
    MaxPierceCount = 3,
};

ProjectileHandle handle = projectiles.Spawn(in spec, nowMs);
projectiles.StepScene(scene, nowMs, deltaSeconds, callbacks);
```

- `IProjectileCallbacks.OnProjectileHit` 必须实现。
- 回调内 `Spawn` 的子弹下一帧才开始推进。
- `ValueHitDeduplicator` 防止同一目标重复命中；`MaxPierceCount` 控制穿透。

### 9.5 仇恨

```csharp
var threat = world.Get<CombatProfileComponent>(boss).Threat;
threat.AddThreat(attackerKey, amount: 500);
AoiEntityKey target = threat.EvaluateTarget();
AoiEntityKey lootOwner = threat.ResolveLootOwner(nowMs, timeoutMs: 10_000, isAlive);
```

`EvaluateTarget` 使用整型倍率阈值，超过 `2^24` 的大仇恨值不会因 float 精度丢失而误转火。

---

## 10. 导航与移动反作弊

命名空间 `Pixiu.Navigation`。

```csharp
var map = new GridNavMap(width: 200, height: 200, cellSize: 10f);
map.SetBlockedRect(20, 20, 40, 25);
var pathfinder = new GridAStarPathfinder(map);
var path = new List<GridPoint>();

bool found = pathfinder.FindPath(1, 1, 100, 100, path, maxExpansions: 4096);
foreach (var cell in path)
{
    var worldPos = map.GridToWorldCenter(cell.X, cell.Y);
}
```

- 地图越界格视为阻挡；LOS 使用 Supercover 防止对角线擦墙。
- `FindPath` 会先清空输出列表；起终点被阻挡或超预算返回 `false`。
- A* open set 会动态扩容，不会静默丢弃节点。

移动反作弊：

```csharp
var validator = new MovementAntiCheatValidator(map, speedToleranceFactor: 1.25f, jitterGraceUnits: 25f);
scene.AntiCheatValidator = validator;

var status = scene.ValidateClientMove(entity, ref x, ref y, nowMs);
if (status != MovementValidationStatus.Valid)
{
    scene.SendAuthoritativePositionCorrection(key);
}
```

`MovementValidationStatus`：`Valid / OutOfBounds / WallClip / SpeedHack / InvalidCoordinate`。预算按真实上报间隔计算，低频上报的合法玩家不会被永久误判。

---

## 11. BattleNodeServer 与自定义 RPC

命名空间 `Pixiu.Battle.Core`。

```csharp
await using var battle = new BattleNodeServer(
    nodeId: "battle-1",
    listenEp: new IPEndPoint(IPAddress.Loopback, 0),
    tickIntervalMs: 50,
    logger: null,
    sceneFactory: new EcsSceneActorFactory(sc => sc.Pipeline.Add(new MySystem())));

battle.RegisterCustomRpcHandler(201, async (req, ct) =>
{
    // req.RpcId / PeerNodeId / RoleId / SceneId / Payload
    return CustomInternalRpcResult.Ok(new byte[] { 1 });
});

battle.Start();
var scene = battle.GetOrCreateSceneActor(100001) as EcsSceneInstance;
```

- 内置 RPC：`RpcEnterScene=1`、`RpcLeaveScene=2`、`RpcGetSceneStats=3`；自定义必须 `>=101`。
- `CustomRpcTimeout` 默认 30s；自定义 RPC 并发上限 64，超限直接回失败，不无限堆积。
- 自定义处理器运行在线程池，不要直接访问 ECS 场景非线程安全状态；需要改场景时投递 `SceneInput`。
- `PushMultiPlayerAsync(gatewayNodeId, protoId, messageId, sceneId, roleIds, payload)` 是战斗服到网关的下行出口。

---

## 12. 持久化、WAL 与资产安全

命名空间 `Pixiu.Persistence`、`Pixiu.Outer.Abstractions`。

### 12.1 资产铁律（最高优先级）

1. **消耗与产出必须同事务全成或全不提交**；禁止半扣、半发。
2. **宁可 Fail 让玩家重试**，也不能静默吞物品或重复发放。
3. 所有写资产操作必须有 `request_id`（本项目 WAL 中为 `EventId`）与幂等窗口；窗口外重发拒绝而不是重新执行。
4. 背包/货币变更消息只能走统一出口（业务层 `BagDeltaBuilder`），带绝对值覆盖语义，禁止增量、禁止手搓。
5. 配表自检只负责早发现，不能当运行时保护；运行时每个失败分支都要独立 Fail。
6. HP/MP 这类内存态、不落库、会自然恢复的数值不算资产，无需补偿回滚；物品/货币必须严格。

### 12.2 WAL

```csharp
using Pixiu.Persistence;

using var wal = new SegmentedWalOutbox(
    directory: "./wal",
    durabilityMode: WalDurabilityMode.GroupCommit,
    filePrefix: "wal",
    segmentMaxBytes: 32L * 1024 * 1024,
    maxRetainedStaleSealedSegments: 4);

var rec = new WalOutboxRecord(
    EventId: requestId, Kind: 1, SceneId: 100001, TimestampMs: now,
    ActorKind: 1, ActorId: roleId, TargetKind: 0, TargetId: 0,
    Param1: itemId, Param2: count);

wal.Append(in rec);
```

`WalDurabilityMode`：

| 模式 | 语义 | 使用建议 |
| --- | --- | --- |
| `ProcessCrashSafe` | 无缓冲写 OS 页缓存，进程崩溃安全 | 默认，性能最好 |
| `GroupCommit` | Relay 每批统一 `Flush(true)`，批量级断电边界 | 高吞吐，必须走 Relay |
| `FsyncEveryWrite` | 每条 append 物理落盘 | 最强，吞吐最低 |

关键约束：

- 记录定长 68B + CRC32。启动时必须先 `RecoverUncommitted(out corrupted)` 再写。
- 检测到撕裂尾时 `Append` / `MarkCommitted` / `Compact` 抛 `InvalidOperationException`；`CompactDiscardingCorruptedTail()` 是显式承认数据损失的运维操作。
- 中部坏记录只跳过并计入 `MidFileCorruptedRecordsSkipped`，不截断后续合法记录；该计数非零必须告警。

### 12.3 Relay 与幂等收件箱

```csharp
await using var relay = new WalOutboxRelay(
    wal,
    (sceneId, batch, ct) => outerBridge.ConsumeWalSettlementBatchAsync(sceneId, batch, ct),
    new WalOutboxRelayOptions
    {
        MaxBatchSize = 128,
        MaxEventsPerSecond = 0, // 不限速
        InitialBackoffMs = 100,
        MaxBackoffMs = 10_000,
    });

relay.Start();
relay.Publish(in rec);
bool drained = await relay.DrainAsync(TimeSpan.FromSeconds(10));
```

- 回调返回的 `long[] committedEventIds` 是唯一推进 WAL 位点的依据。
- 按 `SceneId` 公平轮询，场景内严格 FIFO；失败按原序退回队首并退避。
- `Enqueue` 只通知、不写 WAL；调用方必须先 `Append`。

数据库事务兜底：

```csharp
var result = await inbox.ExecuteExactOnceAsync(
    record,
    ct => OpenConnectionAsync(ct),
    (conn, tx, token) => ApplyAssetMutationAsync(evt, conn, tx, token));
```

- `AdoNetTransactionalInboxOptions.Dialect`：`PostgreSql / Sqlite / MySql / SqlServer`。
- 业务 lambda 必须使用传入的 `conn` / `tx`；抛异常则整事务回滚。
- `TransactionalInboxOutcome`：`AppliedFirstTime`、`DuplicateSkippedByL1Cache`、`DuplicateSkippedByDatabaseConstraint`。
- `IdempotencyLedger` 只是 L1 热缓存，容量满会 FIFO 淘汰，**不能作为唯一幂等防线**。

### 12.4 结算处理器

```csharp
public sealed class MySettlementProcessor : AdoNetTransactionalSettlementProcessorBase
{
    protected override ValueTask<DbConnection> OpenConnectionAsync(CancellationToken ct) => ...;

    protected override ValueTask ApplyAssetMutationAsync(
        SettlementEventDto evt, bool isActorOnline,
        DbConnection conn, DbTransaction tx, CancellationToken ct)
    {
        // 将 EventId 唯一约束写入与物品/货币变更绑定在同一本地事务
        return ...;
    }
}
```

- `ISettlementEventProcessor.ProcessAsync` 返回 `true` 表示可安全推进 WAL；瞬态失败返回 `false` 等待重试。
- `SettlementConsumerGrain` 失败时会把同批后续事件全部标记 `Failed`，保持 FIFO。
- 生产必须替换默认 `DefaultSettlementEventProcessor`。

### 12.5 WriteBehindStore

```csharp
using Pixiu.Persistence;

await using var store = new WriteBehindStore<long, PlayerSnapshot>(
    backend,
    flushIntervalMs: 500,
    maxBatchSize: 256,
    maxRetries: 3,
    onDeadLetter: (mutation, status) => Alert(mutation, status));

store.Start();
store.MarkDirty(roleId, snapshot, version, fencingEpoch);
await store.DrainAsync(ct); // 停服必须调用
```

- `StorageWriteStatus.VersionConflict` 会直接进死信，不重试。
- 承载资产快照时**必须提供 `onDeadLetter`**，否则失败无法观测。
- `DisposeAsync` 内置 Drain。

---

## 13. InternalRpc 与集群控制面

### 13.1 InternalRpc

命名空间 `Pixiu.InternalRpc`，28B 帧头，最大帧 4MB。

```csharp
var server = new InternalRpcServer(listenEp, async (conn, frame) =>
{
    try
    {
        switch (frame.Kind)
        {
            case InternalFrameKind.RpcRequest:
                var reply = await HandleAsync(frame);
                await conn.SendFrameAsync(InternalFrameKind.RpcResponse, frame.ProtoId,
                    frame.MessageId, frame.RoleId, frame.SceneId, reply);
                break;
        }
    }
    finally { frame.Dispose(); }
});
server.Start();

var client = new InternalRpcClient("gw-1", remoteEp, OnFrame, autoReconnect: true);
await client.ConnectAsync();
using var response = await client.Connection.CallRpcAsync(
    protoId: 201, roleId, sceneId, payload, timeoutMs: 5000);
```

关键 API：

- `InternalRpcServer(IPEndPoint, Func<InternalRpcConnection,PooledInternalFrame,ValueTask>)`、`Start()`、`TryGetPeer(nodeId, out conn)`、`StopAsync()`。
- `InternalRpcClient(localNodeId, remoteEp, onFrame, autoReconnect, heartbeatIntervalMs, heartbeatTimeoutMs, ...)`。
- `TrySendFrame(...)` / `SendFrameAsync(...)` / `TrySendMultiPlayerPush(...)` / `CallRpcAsync(...)`。
- `InternalFrameKind`：`ForwardPlayerPacket=1`、`PushSinglePlayer=2`、`PushMultiPlayerBatch=3`、`RpcRequest=4`、`RpcResponse=5`、`NodeHandshake=6`、`Heartbeat=7`。

> `CallRpcAsync` 返回的 `PooledInternalFrame` 必须 `Dispose()`；超时后的迟到响应框架直接丢弃并归还，不会误入业务回调。

### 13.2 节点注册与场景目录

命名空间 `Pixiu.Cluster`：

```csharp
var nodes = new InMemoryNodeRegistry();
var scenes = new InMemorySceneDirectory();

nodes.UpsertHeartbeat(new ClusterNodeInfo { /* ... */ });
bool registered = scenes.TryRegisterScene(sceneId, "scene:1", "battle-1", out var entry);
bool moved = scenes.TryTransferScene(sceneId, "battle-2", expectedEpoch: entry!.OwnerEpoch, out var updated);
```

- `OwnerEpoch` 单调递增，CAS 防脑裂；节点驱逐会保留纪元档案，新注册从更高纪元开始。
- `SetNodeStatus` 使用 CAS 更新，不会回退并发心跳。
- 生产应实现 `IClusterDirectoryStateStore` 跨 Silo 保存快照。

### 13.3 场景切换

```csharp
var coordinator = new SceneHandoffCoordinator(participant, routeSwitcher);
var result = await coordinator.ExecuteHandoffAsync(
    roleId, sourceNodeId, sourceSceneId, targetNodeId, targetSceneId, targetSceneKey,
    expectedRouteVersion, ct);

if (result.Outcome == HandoffOutcome.CommitIndeterminate)
{
    // 必须查权威路由后补偿，禁止盲目回滚
}
```

`HandoffOutcome`：`Succeeded / SourceFreezeFailed / SnapshotFailed / TargetAdmitFailed / RouteSwitchConflict / CommitIndeterminate`。

- 第 4 阶段网关 CAS 成功即**不可逆提交点**；之后源节点清理失败仍返回 `Succeeded`，禁止解冻源。
- `ISceneRouteVersionProbe.TryGetCurrentRouteVersionAsync` 可在超时后确认 CAS 是否已生效；`SessionAnchorGrain` 已实现。

### 13.4 雪花 ID 与租约

```csharp
using Pixiu.Algorithms.Id;

var gen = new SnowflakeIdGenerator(
    SnowflakeOptions.CreateStandard64(workerId: 7),
    clockMsProvider: null);
long id = gen.NextId();

var leases = new InMemoryWorkerIdLeaseManager(quarantineCooldownMs: 10_000);
var lease = await LeasedSnowflakeIdGenerator.AcquireAsync(
    leases, nodeId: "battle-1", ttlMs: 30_000);
```

- 单进程固定 workerId 可用 `SnowflakeIdGenerator`；多节点必须 `LeasedSnowflakeIdGenerator` + `OrleansWorkerIdLeaseProvider`。
- 隔离冷却默认 10s，必须大于 `MaxClockBackwardMs + MaxLogicalBorrowMs`。
- 同 nodeId 重入在租约过期后的冷却期内同样拒绝，避免旧进程逻辑借位时间重叠。

---

## 14. Outer / Orleans 外围集群

### 14.1 Grain 契约

| Grain | Key | 主要职责 |
| --- | --- | --- |
| `IClusterDirectoryGrain` | `0` | 节点心跳、场景路由、WorkerId 租约、网关入口 |
| `ISessionAnchorGrain` | `RoleId` | 会话锚点、权威网关、RouteVersion CAS、上行包分发 |
| `ISettlementConsumerGrain` | `SceneId` | 消费 WAL 批次，调用注入的资产处理器 |
| `IScheduledJobCoordinatorGrain` | `"global"` | 全局 Cron/活动调度 |

```csharp
var anchor = grainFactory.GetGrain<ISessionAnchorGrain>(roleId);
var bind = await anchor.BindOnlineAsync("gw-1", "battle-1", 100001, "scene:1");
await anchor.TrySwitchRouteAsync("battle-2", 100002, "scene:2", bind.RouteVersion);
```

### 14.2 OuterIngressServer

```csharp
var ingress = new OuterIngressServer(
    listenEndPoint: new IPEndPoint(IPAddress.Loopback, 0),
    grains: grainFactory,
    siloNodeId: "silo-1");

ingress.RegisterCustomRpcHandler(1001, handler);
ingress.Start();
```

- `CustomRpcMinId = 1000`，`1..999` 保留给框架 `OuterRpcIds`。
- 提供 `PushSinglePlayerAsync` / `PushMultiPlayerAsync`，由 `OuterPlaneBridge` 通过 InternalRpc 连接。

### 14.3 宿主组装

```csharp
var builder = Host.CreateApplicationBuilder(args);
builder.UseOrleans(silo =>
{
    silo.ConfigurePixiuClustering(clusterConfig);
});
builder.Services.AddSingleton<IOuterPacketHandlerRegistry, OuterPacketHandlerRegistry>();
builder.Services.AddSingleton<IOnlineRoleTracker, InMemoryOnlineRoleTracker>();
builder.Services.AddSingleton<ISettlementEventProcessor, MySettlementProcessor>();
builder.Services.AddSingleton<IOuterGatewayPushSink>(sp => sp.GetRequiredService<OuterIngressServer>());
```

生产环境必须提供 `IClusterDirectoryStateStore` 持久化 `OwnerEpoch` 与 WorkerId 租约，避免跨 Silo 故障切换后围栏丢失。

---

## 15. 调度体系

### 15.1 时间轮与游戏时钟

```csharp
using Pixiu.Scheduling;

var wheel = new HashedTimingWheel(tickDurationMs: 20, wheelSizePowerOfTwo: 512);
var handle = wheel.SchedulePeriodic(
    initialDelayMs: 1000, intervalMs: 5000,
    contextId: roleId, callback: id => TickRole(id));

wheel.AdvanceTo(nowMs);
wheel.Cancel(handle);

var clock = new AdjustableGameClock(TimeSpan.FromHours(8));
clock.SetOffset(TimeSpan.FromMinutes(-10));  // GM 回拨
clock.TravelToLocal(new DateTime(2026, 1, 1, 0, 0, 0));
```

- `wheelSizePowerOfTwo` 必须是 2 的幂。
- `AdvanceTo` 首次调用只锚定基准，返回 0。
- `TimerHandle` 带 `Index/Version`，取消旧句柄不会影响复用槽位的新定时器。

### 15.2 Cron 与懒重置

```csharp
var scheduler = new CalendarScheduler(clock);
scheduler.RegisterJob("daily-reset", "0 5 * * *", ctx => DoReset(ctx));

var rule = GameResetRule.DailyAt(hour: 5, minute: 0);
bool need = rule.NeedsReset(lastResetUtcMs, nowUtcMs);
string cycleKey = rule.GetCycleKey(nowUtcMs);
```

- `CronExpression.Parse(string)` 支持 5/6 字段、`*`、步长、列表、英文缩写。
- `TryGetNextOccurrence` / `TryGetPreviousOccurrence` 支持最多 8 年搜索；9999 年边界返回 `false` 不抛异常。
- `GameResetRule` 零 GC，不扫全库，适合“上线时按上次重置时间补齐”。

### 15.3 活动窗口

```csharp
var act = ActivitySchedule.FixedWindow(
    "double-exp", new DateTime(2026, 12, 20), new DateTime(2026, 12, 22),
    previewDuration: TimeSpan.FromHours(2));

var ev = act.Evaluate(nowUtcMs);
if (ev.IsOpen) { /* 活动开启 */ }

var monitor = new ActivityPhaseMonitor(clock);
monitor.Register(act, (phase, evaluation) => OnPhaseChanged(phase, evaluation));
monitor.Tick();
```

`ActivityPhase`：`Upcoming / Preview / Active / Ended`。`Evaluate` 无状态，可重启自恢复。

---

## 16. 算法库

命名空间前缀 `Pixiu.Algorithms.*`。

| 模块 | 典型类 | 用法要点 |
| --- | --- | --- |
| ID | `SnowflakeIdGenerator`、`LeasedSnowflakeIdGenerator` | 多节点必须租约；WorkerId 范围受位宽限制 |
| 随机 | `Xoshiro256Rng`、`AliasSampler<T>`、`PrdTracker`、`PityCalculator` | `Xoshiro256Rng` 是 struct，复制即复制状态，需 `ref` 传递 |
| 排行榜 | `RankedSkipList<TKey,TScore>` | 非线程安全；默认分数降序，同分 `TieBreaker` 升序 |
| 几何 | `Vec2`、`Circle2D`、`Sector2D`、`Obb2D`、`Capsule2D` | 全部零 GC；`hitT` 输出命中参数 |
| 哈希/匹配 | `ConsistentHashRing<TNode>`、`ExpandingMatchmaker` | 哈希跨进程确定；权重溢出会快速失败 |
| 文本 | `AhoCorasickFilter` | 构建后不可变、线程安全；支持全角归一与噪声字符 |
| 缓存 | `FastLruCache<TK,TV>`、`BloomFilter` | 16 分片；TTL 不会因超大值变成“永不过期” |
| 状态机 | `FsmBuilder<TState,TEvent,TContext>` | `TState/TEvent` 必须 `unmanaged, Enum`；层次父链无环 |

示例：

```csharp
using Pixiu.Algorithms.Ranking;
using Pixiu.Algorithms.Caching;
using Pixiu.Algorithms.Text;

var board = new RankedSkipList<long, int>(scoreDescending: true);
board.Upsert(roleId, score, tieBreaker: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
board.TryGetByRank(0, out var top);

var cache = new FastLruCache<long, PlayerSnapshot>(totalCapacity: 8192, defaultTtl: TimeSpan.FromMinutes(5));
cache.Set(roleId, snapshot);

var filter = AhoCorasickFilter.Build(["badword", "other"]);
string clean = filter.Replace(userText, '*');
```

---

## 17. 配置加载与热更

命名空间 `Pixiu.Config`。

```csharp
var sources = PixiuNodeConfigLoader.BuildDefaultSourceChain(args, "pixiu.gateway.json", "PIXIU_", null);
using var watcher = PixiuNodeConfigLoader.CreateGatewayWatcher(sources);
var config = watcher.Current;
var options = config.ToGatewayOptions();
watcher.TryReload();
```

配置源优先级（低 → 高）：

```text
默认值 < JSON 文件 < extraSources < 环境变量(PREFIX_) < 命令行
```

主要配置模型：

- `PixiuGatewayNodeConfig`：`BindIp/TcpPort/UdpPort/KcpPort/WebSocketPort`、`MonitoringHttpIp/Port`、`AuthHmacSecretHex`、`UseAesGcmAead`、`AllowInsecureDevAuth`、`MaxOnlineRoles` 等。
- `PixiuBattleNodeConfig`：`RpcPort`、`TickIntervalMs`、`DefaultSceneId`、`DefaultAoiCellSize/ViewRadius`、`WalDirectory`、`OuterEndpoints`、`Settings`。
- `PixiuOuterNodeConfig`：`ClusterId/ServiceId`、`BindIp/AdvertisedIp`、`RpcPort/SiloPort/OrleansGatewayPort`、`ClusteringProvider`、`ConnectionStrings`。

导出脱敏：

```csharp
string safe = PixiuNodeConfigLoader.ToJson(config);                  // 默认 "***"
string full = PixiuNodeConfigLoader.ToJson(config, includeSecrets: true);
```

> `ToJson` 默认会脱敏 Gateway/Battle/Outer 的敏感槽位；需要往返完整导出时显式 `includeSecrets: true`。

热更回调抛异常不会回滚已生效快照，也不会把成功重载误报为失败；错误回调会收到异常。监听错误时要以 `watcher.Current` 为权威状态。

---

## 18. 监控、审计与运维

### 18.1 指标与 Monitor HTTP

```csharp
var sampler = new NetworkMetricsSampler("gw-1", transport, "Gateway");
sampler.Start();
var server = new MonitoringHttpServer(listenEp, sampler, adminOptions);
server.Start();
```

端点：

- `/health`
- `/metrics`（Prometheus 文本）
- `/api/metrics/snapshot`
- `/api/metrics/history?seconds=60`
- `/admin/*`（需 `AdminHttpOptions.BearerToken`）

非环回 `MonitoringHttpIp` + 开放端口时必须配置 Bearer Token，否则配置校验失败。

### 18.2 OpenTelemetry / Trace

- ActivitySource 名称：`Pixiu`（`PixiuTelemetry.ActivitySource`）。
- Meter 名称：`Pixiu.Network`。
- `PixiuTraceContext.NextTraceId()` / `BeginScope(traceId, ...)` 贯穿网关与 InternalRpc。

### 18.3 审计日志

```csharp
IAuditLogSink sink = new FileAuditLogSink("./audit", capacity: 65536, maxFileBytes: 64 * 1024 * 1024);
var pipeline = new AuditLogPipeline(sink);
pipeline.TryWrite(in record);
await pipeline.FlushAsync(ct);
```

有界通道满时 `DropWrite`；停服前必须 `FlushAsync`。

### 18.4 网关指标速查

`GatewayServer.Metrics` 暴露：`LocalHandled`、`BattleForwarded`、`OuterForwarded`、`UnauthDropped`、`UnknownProtoDropped`、`CrcMismatchDropped`、`RateLimitedDropped`、`ReplayDropped`、`SessionResumes`、`SessionRekeys` 等。

---

## 19. 生产接入清单与边界

### 19.1 上线前清单

- [ ] 使用 `HmacTicketGatewayAuthenticator`，`AllowInsecureDevAuth=false`。
- [ ] 公网裸 TCP/KCP 链路启用 `RequireEcdhKeyExchange` + `RequireHmacBoundEcdhKey`，或外层 TLS。
- [ ] AES-GCM 会话配置 `AeadRekeyThreshold` / `AeadHardSequenceLimit`，监控 `SessionRekeys` / `SequenceFenceCloses`。
- [ ] 登录排队上限、每角色在线状态、`SessionHoldManager` 宽限期与业务observer一致。
- [ ] 战斗节点自定义 RPC 只处理控制面，不改 ECS 非线程安全状态；并发上限与超时符合容量规划。
- [ ] 场景系统熔断开启时配置 `AutoRecoveryAfterMs`，并监控 `SystemFaulted` / `DisabledSystems`。
- [ ] 资产事件走 WAL + Relay + `AdoNetTransactionalInbox`，`ISettlementEventProcessor` 由业务实现并严格幂等。
- [ ] `WriteBehindStore` 配置 `onDeadLetter` 并告警。
- [ ] `IClusterDirectoryStateStore` 持久化 OwnerEpoch 与 WorkerId 租约。
- [ ] 监控 HTTP 不直接暴露公网；InternalRpc 仅在受控内网。
- [ ] `ToJson` 默认脱敏；`includeSecrets: true` 只在可信运维链路使用。
- [ ] 停服顺序：网关 `DrainAndStopAsync` → 战斗 `StopAsync` → Relay/Store `DrainAsync` → Silo 停止。

### 19.2 已知边界

1. 单场景单线程 Tick，超大规模单图混战需业务分片与专项压测。
2. WAL + Inbox 不是分布式 ACID；跨库/跨玩家原子交易需单库收口或 TCC/Saga。
3. 控制面无 mTLS，不得公网暴露。
4. `AesGcmSessionCipher` 代际切换后不主动 Dispose，依赖终结器回收；高频 Rekey 场景需监控原生句柄/内存压力。
5. 生成器 base-first 继承字段顺序会改变旧端线序，跨版本升级需协议版本协商或全量同步发布。

---

## 20. API 速查与排错

### 20.1 常见错误速查

| 现象 | 可能原因 | 检查点 |
| --- | --- | --- |
| `GatewayServer.Start()` 抛异常 | 无鉴权器且 `AllowInsecureDevAuth=false` | 注入 `IGatewayAuthenticator` |
| 客户端解包失败 | 方向域不一致 / CRC 不匹配 / AEAD 密钥错位 | `PacketDirection`、`ValidateCrc32`、`SessionKey` |
| `PooledPacket` 数据错乱 | `PayloadSpan` 跨异步持有或未 Dispose | 使用 `CopyPayloadToArray()` 或及时复用 |
| AOI 实体永久不可见 | 坐标为 `NaN/Infinity` 或进入非法网格 | 进场 `float.IsFinite`、移动验证 |
| 移动总被判 `SpeedHack` | 上报间隔大于 `MaxMoveValidationElapsedMs` 且旧版本按上限截断 | 使用当前按真实间隔计算的实现 |
| Buff 驱散后属性仍高 | 互斥替换未置 `AttrsDirty` | 检查 Buff 容器实现版本 |
| 技能免费释放 | `TryConsumeCharge` 返回值被忽略 | 确认 `OnCastStart` 失败即撤销 |
| 资产事件重复入账 | 只用 L1 `IdempotencyLedger`，无 DB 唯一约束 | 接入 `AdoNetTransactionalInbox` |
| WAL 启动后 Append 抛异常 | 存在未恢复撕裂尾 | 先 `RecoverUncommitted()` |
| 场景切换后玩家丢失 | 提交点超时误判未提交 | 使用 `ISceneRouteVersionProbe`，返回 `CommitIndeterminate` 时不盲回滚 |
| 协议运行时全部 Unknown | 清单缺 `messages` 或生成器未运行 | 检查 `PIXIUPROTO002` 诊断与生成文件 |
| 导出配置泄露密码 | 使用了 `includeSecrets:true` 或旧版 ToJson | 默认 `ToJson(config)` |

### 20.2 最小命名空间索引

```csharp
// 协议/安全/传输
using Pixiu.Protocol;
using Pixiu.Transport;
using Pixiu.InternalRpc;

// 网关/客户端
using Pixiu.Gateway.Core;
using Pixiu.Client;

// 战斗
using Pixiu.Ecs;
using Pixiu.Battle.Core;
using Pixiu.Battle.Core.Ecs;
using Pixiu.AOI;
using Pixiu.Combat.Core;
using Pixiu.Navigation;
using Pixiu.Sync;

// 持久化/集群/Outer
using Pixiu.Persistence;
using Pixiu.Cluster;
using Pixiu.Outer.Abstractions;
using Pixiu.Outer.Grains;

// 算法/调度/配置/监控
using Pixiu.Algorithms;
using Pixiu.Algorithms.Id;
using Pixiu.Algorithms.Random;
using Pixiu.Scheduling;
using Pixiu.Config;
using Pixiu.Observability;
```

### 20.3 参考文件

- 快速上手与命令：`README.zh-CN.md`、`docs/Pixiu-Wiki使用手册.md`
- 可运行组合示例：`samples/Pixiu.Showcase.Arena/Program.cs`
- 四类宿主模板：`src/06.Packaging/Pixiu.Templates/templates/*`
- 契约与边界测试：`tests/Pixiu.Tests/`（尤其 `Hardening13x*` 与 `Cluster/`、`Persistence/`）
- API 事实来源：`src/` 下同名源码文件；本文所有签名均来自当前工作树。
