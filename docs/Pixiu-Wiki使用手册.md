# Pixiu `/ˈpiːʃjuː/`（貔貅）框架基座 Wiki 使用手册

[English Wiki](Pixiu-Wiki.en.md) | **简体中文 Wiki** | [返回首页](../README.zh-CN.md)

> **核心定位**：**高吞吐 NativeAOT 实时网络与战斗热路径**（四协议网关、自研零 GC `PixiuKcpEngine`、全观察者双环迟滞 AOI、GAS-Lite 技能管线）· **分级持久性与数据库本地事务精确一次资产安全**（无缓冲 `IWalOutbox` + `WalDurabilityMode` 分级刷盘 + `WalOutboxRelay` 限速泵 + L1 `IdempotencyLedger` 热缓存与 **L2 `AdoNetTransactionalInbox` 数据库唯一约束本地事务闭环**）
> **适用版本**：`1.3.2`（**`.NET 10.0` (LTS) + `.NET 11.0` 双目标框架** + 真 NativeAOT + Orleans `10.0`）
> **本地构建包源**：`./artifacts/nupkgs`（在仓库根目录执行 `dotnet pack Pixiu.slnx -c Release -o ./artifacts/nupkgs`）
> **维护约定**：后续基座每次新增功能、修改公共 API、新增协议号或发布新版本时，**必须同步更新本 Wiki 与根目录 [CHANGELOG.md](../CHANGELOG.md)**，以确保下游业务项目与跨对话协作始终以本文档为准。

---

## 目录
1. [架构总览与全系 9 包矩阵](#一架构总览与全系-9-包矩阵)
2. [5 分钟快速上手（脚手架与本地 NuGet 源）](#二5-分钟快速上手脚手架与本地-nuget-源)
3. [多协议网关、边缘安全与开服排队（Pixiu.Gateway）](#三多协议网关边缘安全与开服排队pixiugateway)
4. [轻量 Roslyn 增量源生成器（内嵌 Pixiu.Generators）](#四轻量-roslyn-增量源生成器内嵌-pixiugenerators)
5. [通用仿真与实时战斗引擎（Pixiu.Battle）](#五通用仿真与实时战斗引擎pixiubattle)
6. [时间调度体系：时间轮、Cron、懒重置与活动窗口](#六时间调度体系时间轮cron懒重置与活动窗口)
7. [通用游戏算法库（Pixiu.Algorithms）](#七通用游戏算法库pixiualgorithms)
8. [控制面、防丢持久化、配置热更与 Orleans 10 外围集群](#八控制面防丢持久化配置热更与-orleans-10-外围集群)
9. [Linux 生产部署与带宽容量参考](#九linux-生产部署与带宽容量参考)
10. [基座实测性能基准速查表](#十基座实测性能基准速查表)

---

## 一、架构总览与全系 9 包矩阵

`Pixiu` 采用 **“NativeAOT 边缘多协议网关 + NativeAOT 独立实时战斗服 + Orleans 10 外围业务集群”** 混合架构：高实时热路径 100% NativeAOT 零反射零 GC；外围复杂有状态业务（角色档案、背包、社交、公会、交易、结算）由 Orleans 10 承载，网关与战斗服均**零 Orleans 客户端耦合**。

```mermaid
flowchart LR
    Client["游戏客户端\nTCP / UDP / KCP / WS(S)"] --> GW["Pixiu.Gateway.Host (NativeAOT)\n• 14B 帧头 + AEAD + 防重放\n• 开服削峰排队 LoginAdmission\n• 双通道 + MTU 合包 + 3 级 QoS\n• 300s 监控 & Prometheus"]
    GW -->|"BattlePlaneBridge\nInternalRpc (13000..15999)"| Battle["Pixiu.Battle.Host (NativeAOT)\n• Sparse-Set Lite-ECS\n• 双环迟滞 AOI + 三级因果同步\n• 通用战斗原语 + A* 寻路反作弊\n• 时间轮 + IWalOutbox"]
    GW -->|"OuterPlaneBridge\nInternalRpc (10000..12999, 16000+)"| Outer["Pixiu.Outer.Host (Orleans 10 Silo)\n• OuterIngressServer\n• ClusterDirectoryGrain\n• SessionAnchorGrain\n• SettlementConsumerGrain"]
    Battle -->|"WAL 至少一次可靠投递"| Outer
    Outer --> DB[("PostgreSQL / Redis")]
```

### 为什么采用「NativeAOT + Orleans 10」混合架构？
- **拒绝“纯 Actor 跑高频实时战斗”的尾延迟痛点**：百人同屏 AOI 视野计算、20~60Hz 位移碰撞与海量 UDP/KCP 小包合帧占全服 95% 流量，若全部塞进大托管堆的 JIT Actor 集群，跨 Grain 序列化与 Gen2 GC 停顿极易造成战斗卡帧拉回；`Pixiu` 将**边缘网关**与**实时战斗服**彻底剥离为 **100% NativeAOT 零反射零 GC** 进程（单文件仅 4~7 MB，P99 帧率极稳）。
- **拒绝“纯裸写状态机做复杂外围经济系统”的锁地狱**：充值入账、背包交易、拍卖行、公会与离线结算要求极高的数据一致性与研发迭代速度；交由 **Orleans 10 虚拟 Actor** 按 `RoleId` 单线程串行承载，天然杜绝并发刷资产与分布式死锁。
- **物理零耦合桥接**：网关与战斗服**零 `Orleans.Client` NuGet 耦合**，通过 28B 多路复用 `InternalRpc` + 本地双引擎崩溃安全 `IWalOutbox` / `WalOutboxRelay` 限速投递泵（At-Least-Once）配合外围单库本地事务幂等收件箱（Exactly-Once Effect）衔接，战斗洪峰绝不拖垮账务集群，外围重启升级也绝不丢失战斗掉落。

### 全系 9 包矩阵（锁步正式版 `1.3.2` · 双目标框架 `net10.0` LTS + `net11.0`：Pure-AOT 懒人总包 `Pixiu` + 8 个角色子包）

新团队想最省事直接安装 **`Pixiu` 1 个包**即可开箱获得除 Orleans Silo 外全部 NativeAOT 核心能力与 `.proto` 编译期零漂移绑定工具（不想要的模块会在 `<PublishAot>true</PublishAot>` 时被自动裁剪）；微服务精细拆包或部署 Orleans 10 外围集群则按进程角色选用下方子包：

| 序号 | NuGet PackageId | 最新版本 | 包含内容与适用进程 |
| ---: | :--- | :---: | :--- |
| 0 | [**`Pixiu`**](https://www.nuget.org/packages/Pixiu)（Pure-AOT 懒人全能包） | [![NuGet](https://img.shields.io/nuget/v/Pixiu.svg)](https://www.nuget.org/packages/Pixiu) | **一键开箱（不含 Orleans 污染）**：自动传递 `Pixiu.Core` + `Pixiu.Gateway` + `Pixiu.Battle` + `Pixiu.Client` + `Pixiu.Protobuf.Bindings` + 内嵌 Roslyn 源生成器 `Pixiu.Generators`，适合单包快速上手、合服原型、多协议网关、战斗服与压测（100% NativeAOT 0 警告）；如需搭 Orleans Silo 仅再加引 `Pixiu.Outer.Orleans` |
| 1 | [**`Pixiu.Core`**](https://www.nuget.org/packages/Pixiu.Core) | [![NuGet](https://img.shields.io/nuget/v/Pixiu.Core.svg)](https://www.nuget.org/packages/Pixiu.Core) | 100% NativeAOT 基础设施与算法底座：传输（TCP/UDP/KCP/WSS）、可插拔帧编解码/AEAD/压缩、内网 RPC、监控/AdminHttp/审计/熔断/TraceId、集群目录、WAL/WriteBehind、统一节点配置、8 大算法与状态机、时间轮与日历 Cron 调度 |
| 2 | [**`Pixiu.Gateway`**](https://www.nuget.org/packages/Pixiu.Gateway) | [![NuGet](https://img.shields.io/nuget/v/Pixiu.Gateway.svg)](https://www.nuget.org/packages/Pixiu.Gateway) | **网关工程只引这 1 个包**：多协议双平面网关 + 开服排队 + 维护白名单与优雅摘流 + 战斗服自动发现 + 自动传递 `Core` + 内嵌 Roslyn 源生成器 |
| 3 | [**`Pixiu.Battle`**](https://www.nuget.org/packages/Pixiu.Battle) | [![NuGet](https://img.shields.io/nuget/v/Pixiu.Battle.svg)](https://www.nuget.org/packages/Pixiu.Battle) | **战斗服工程只引这 1 个包**：Sparse-Set ECS + 双环 AOI + 三级因果同步 + **GAS-Lite 零 GC 技能/弹道/钩子管线** + 通用战斗原语 + A* 寻路反作弊 + `BattleNodeServer` + 自动传递 `Core` + 内嵌 Roslyn 源生成器 |
| 4 | [**`Pixiu.Outer.Abstractions`**](https://www.nuget.org/packages/Pixiu.Outer.Abstractions) | [![NuGet](https://img.shields.io/nuget/v/Pixiu.Outer.Abstractions.svg)](https://www.nuget.org/packages/Pixiu.Outer.Abstractions) | **独立 `HttpApi` / GM 后台引用**：Orleans 10 通用 Grain 接口契约（集群目录/会话锚点/WAL 结算/全局单点定时调度），无需拖入 `Orleans.Server` |
| 5 | [**`Pixiu.Outer.Orleans`**](https://www.nuget.org/packages/Pixiu.Outer.Orleans) | [![NuGet](https://img.shields.io/nuget/v/Pixiu.Outer.Orleans.svg)](https://www.nuget.org/packages/Pixiu.Outer.Orleans) | **外围 Silo 工程只引这 1 个包**：`OuterIngressServer` + 全部通用 Grain 实现 + 自动传递 `Outer.Abstractions` & `Core` + 内嵌 Roslyn 源生成器 |
| 6 | [**`Pixiu.Client`**](https://www.nuget.org/packages/Pixiu.Client) | [![NuGet](https://img.shields.io/nuget/v/Pixiu.Client.svg)](https://www.nuget.org/packages/Pixiu.Client) | **Unity 客户端 / 压测机器人**：零反射 C# 客户端 SDK（TCP/WS(S)、自定义帧头、AEAD/压缩、并发 `RequestAsync`、排队回调、维护通知与 15s 自动无缝重连） |
| 7 | [**`Pixiu.Protobuf.Bindings`**](https://www.nuget.org/packages/Pixiu.Protobuf.Bindings) | [![NuGet](https://img.shields.io/nuget/v/Pixiu.Protobuf.Bindings.svg)](https://www.nuget.org/packages/Pixiu.Protobuf.Bindings) | **独立 `MyGame.Proto` 共享契约工程可选单引（已内置于 `Pixiu` 懒人包）**：MSBuild `BeforeTargets=CoreCompile` 零漂移从 `.proto` / `FileDescriptorSet`（`.desc`）/ `pixiu.proto.json` 生成 `[assembly: PixiuMessage]`，零运行时 DLL 与零 `Google.Protobuf` 强制依赖 |
| 8 | [**`Pixiu.Templates`**](https://www.nuget.org/packages/Pixiu.Templates) | [![NuGet](https://img.shields.io/nuget/v/Pixiu.Templates.svg)](https://www.nuget.org/packages/Pixiu.Templates) | 脚手架模板包：提供 `dotnet new pixiu-gateway`、`pixiu-battle`、`pixiu-outer`、`pixiu-demo` |

---

## 二、5 分钟快速上手（脚手架与本地 NuGet 源）

### 0. 30 秒实时可视化体验（Showcase Arena · 零 Nginx）

<p align="center">
  <img src="assets/showcase.gif" alt="Pixiu 30 秒实时可视化竞技场" width="100%" />
</p>

无需安装任何前端依赖或数据库，`Pixiu.Gateway` 内置 `MonitoringHttpServer` 直接在 **`http://localhost:15000/demo`** 托管单文件 HTML5 Canvas 界面（支持三种一键启动方式）：
```powershell
# 方式 1：通过脚手架模板 30 秒起跑（推荐外部开发者）
dotnet new pixiu-demo -n MyPixiuDemo
cd MyPixiuDemo
dotnet run

# 方式 2：仓库内直接启动
dotnet run --project samples/Pixiu.Showcase.Arena -c Release

# 方式 3：Docker Compose 一行启动
docker compose up --build
```
打开 **`http://localhost:15000/demo`** 即可体验：
- **点击任意角色**：切换其**绿（`enterRadius=230`）/红（`leaveRadius=285`）双环迟滞 AOI** 与实时进/出视野波纹；
- **双通道分离**：`WASD` 移动显示半透明蓝色 UDP 轨迹（弱网丢包滑块可制造断层自愈），左键/`Space`（`Sector2D` 90° 扇形）与右键/`E`（`Obb2D` 250×66 贯穿剑气）显示金/红粗实线 TCP 必中光束；
- **一键压测与恢复**：右上角支持 **【🔥 一键 500 实体压测】**、**【📶 弱网丢包 0%~30%】** 及 **【⚡ GM 踢线 / 15s 无感重连】**，右侧实时呈现平稳 RSS/托管堆曲线、**网络上下行吞吐曲线（`↑Rx / ↓Tx`）**、**零 GC 心电图（`✓ Zero GC Pause`）** 与 **P50/P95/P99 延迟柱状图**。

### 1. 安装/更新脚手架模板
```powershell
# 方式 A：从 NuGet 源直接安装
dotnet new install Pixiu.Templates

# 方式 B：从本地源码打包产物安装
dotnet pack Pixiu.slnx -c Release -o ./artifacts/nupkgs
dotnet new install ./artifacts/nupkgs/Pixiu.Templates.1.3.2.nupkg
```

### 2. 在新业务仓库根目录配置 `NuGet.config`（本地源离线联调时可选）
```xml
<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <packageSources>
    <clear />
    <add key="PixiuLocal" value="../Pixiu/artifacts/nupkgs" />
    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
  </packageSources>
</configuration>
```

> **零配置极简接包方式**：在任意 `.NET 11` 项目直接执行 **`dotnet add package Pixiu`** 即可一次引入多协议网关、ECS/AOI 战斗引擎、客户端/压测、双模式 WAL 与全套算法/调度底座（若还要起独立 Orleans 10 Silo 进程再加引 `Pixiu.Outer.Orleans`）。

### 3. 一键生成三端骨架
```powershell
dotnet new pixiu-gateway -n MyGame.Gateway -o src/MyGame.Gateway
dotnet new pixiu-battle  -n MyGame.Battle  -o src/MyGame.Battle
dotnet new pixiu-outer   -n MyGame.Outer   -o src/MyGame.Outer
```

> **推荐启动顺序**：先启动 `MyGame.Outer`（Orleans Silo + `OuterIngressServer`）→ 再启动 `MyGame.Battle`（`BattleNodeServer`）→ 最后启动 `MyGame.Gateway`（连接 Battle 与 Outer 节点）。

---

## 三、多协议网关、边缘安全与开服排队（`Pixiu.Gateway`）

### 1. 配置四协议监听（TCP / UDP / KCP / WebSocket）与开服排队
```csharp
using Pixiu.Gateway.Core;
using Pixiu.Protocol;
using Pixiu.Transport;

var options = new GatewayOptions
{
    GatewayId = "gw-1",
    MonitoringHttpIp = "0.0.0.0",
    MonitoringHttpPort = 15000,         // 提供 /api/metrics/snapshot、/api/metrics/history、/metrics、/health
    OutboundShardCount = 16,
    OutboundEnableAdaptiveCoalescing = true,
    OutboundTargetTickHz = 20,          // 20Hz 自动钳制微合包窗 <= 4ms；120Hz 自动降为 0ms

    // 边缘安全与防重放
    EnableAntiReplay = true,            // 64 位滑动窗口防重放
    MaxPacketsPerSecPerSession = 60,    // 单会话上行限流
    MaxAuthPerSecPerIp = 20,            // 单 IP 鉴权限流
    ReconnectGraceSeconds = 15.0,       // 断线 15s 内无缝重连宽限期

    // 开服登录削峰与优先级排队（按 30M 带宽单服示例配置）
    MaxOnlineRoles = 1200,              // 最大在线人数上限，满员后新登录自动入队
    MaxAdmissionsPerSecond = 60,        // 即使 0 人在线也按 60 人/秒平滑放行，防止开服首秒打爆 DB/带宽
    AdmissionBurst = 10,                // 初始突发放行容量
    MaxLoginQueueSize = 5000,           // 最大排队人数，超出返回 FullRejected
    QueueStatusPushIntervalMs = 2000,   // 每 2 秒推送最新排位与预估等待秒数
    QueuePriorityResolver = (session, payload) =>
    {
        // 可插拔业务优先级：返回值越大排位越前，同优先级严格 FIFO
        return 0;
    },

    Transport = new TransportServerOptions { MaxConnections = 20_000, IdleTimeoutSeconds = 120 },
    Protocol = new ProtocolOptions
    {
        ValidateCrc32 = true,
        // 注意：LcgXorPacketCipher 仅为轻量流混淆（非密码学加密）！公网生产务必启用 AeadCipher = AesGcmPacketCipher.Instance 或 wss:// TLS 1.3
        AeadCipher = AesGcmPacketCipher.Instance,
        Compressor = BrotliPacketCompressor.Fastest, // 可选：>=256B 大包透明压缩（小包自动跳过）
        CompressionThresholdBytes = 256,
    },
    // 默认 AllowInsecureDevAuth = false（安全关闭 Fail-Closed）：必须向 GatewayServer 注入 IGatewayAuthenticator（如 HmacTicketGatewayAuthenticator）
    AllowInsecureDevAuth = false,
    InitialServiceState = GatewayServiceState.Open, // 维护开服前可设为 Maintenance + 配置 MaintenanceWhitelistResolver
};

// 生产推荐：登录服签发 HMAC-SHA256 二进制票据 + 客户端 AuthenticateWithTicketAsync 自动完成 ECDH(P-256)+HKDF 前向安全密钥协商（零明文密钥上网）
var ticketAuthenticator = new HmacTicketGatewayAuthenticator(hmacSecretKey32Bytes);

// 四协议同进程共存（按需启用）
options.Transport.Listeners.Add(new ListenEndpointOptions { Ip = "0.0.0.0", Port = 20481, Protocol = TransportProtocol.Tcp });
options.Transport.Listeners.Add(new ListenEndpointOptions { Ip = "0.0.0.0", Port = 20482, Protocol = TransportProtocol.Udp });
options.Transport.Listeners.Add(new ListenEndpointOptions { Ip = "0.0.0.0", Port = 20483, Protocol = TransportProtocol.Kcp });
options.Transport.Listeners.Add(new ListenEndpointOptions
{
    Ip = "0.0.0.0",
    Port = 20484,
    Protocol = TransportProtocol.WebSocket,
    WebSocket = new WebSocketTransportOptions
    {
        Path = "/ws",
        SubProtocol = null,             // 可选协议协商（如 "axis.v1"）
        Certificate = null,             // 传入 X509Certificate2 自动启用 wss:// TLS 1.2/1.3
    },
});
```

### 2. 线协议帧头与内置控制协议号（`GatewayProtoIds`）
- **14 字节固定大端帧头**：`[TotalLength:4B][ProtoId:2B][MessageId:4B][Crc32:4B][Payload...]`
- **默认号段路由**：`1000..1999` → `GatewayLocal`；`13000..15999` → `BattleRealtime`；`>= 10000` 其余号段 → `OuterBusiness`。

| 协议号 | 常量名 | 方向 | 鉴权 | 二进制载荷（大端） |
| ---: | :--- | :--- | :--- | :--- |
| `1001` | `HeartbeatReq` | C→S | 免 | `[clientTs:8B]` |
| `1002` | `HeartbeatRes` | S→C | — | `[clientTs:8B][serverUtcMs:8B]` |
| `1003` | `AuthReq` | C→S | 免 | 由 `IGatewayAuthenticator` 校验（生产推荐 `PixiuAuthTicket` + `HMAC-SHA256` + 可选 `ECDH P-256` 64B 临时公钥；开发测试需显式设 `AllowInsecureDevAuth = true`） |
| `1004` | `AuthRes` | S→C | — | `[ok:1B][roleId:8B][cryptoSeed:4B][reconnectToken:16B][可选 serverEcdhPub:64B]`（启用 ECDH 时 `cryptoSeed` 置 0、`reconnectToken` 经 HKDF 掩码加密传输，零明文密钥上网） |
| `1005` | `BindSideChannelReq` | C→S (UDP) | 免 | `[roleId:8B][reconnectToken:16B]`（共 24B，128 位令牌常量时间鉴权，且副通道路由动态委托主通道） |
| `1006` | `BindSideChannelRes` | S→C (UDP) | — | `[ok:1B]` |
| `1007` | `ReconnectReq` | C→S | 免 | `[roleId:8B][reconnectToken:16B]`（**绿色通道自动免排队**） |
| `1008` | `ReconnectRes` | S→C | — | `[ok:1B][newRouteVersion:4B][restoredCryptoSeed:4B][rotatedReconnectToken:16B]`（共 25B，轮换令牌并继承防重放窗口） |
| `1009` | `QueueStatusPush` | S→C | — | `[state:1B(0排队/1爆满/2取消)][pos:4B][total:4B][estWaitSec:4B]` |
| `1010` | `QueueCancelReq` | C→S | 免 | 空载荷，主动取消排队 |
| `1011` | `MaintenanceNoticePush` | S→C | — | `[state:1B(0正常/1维护/2排空)][countdownSec:4B][reasonUtf8...]` |
| `1012` | `RekeyNotify` | S→C | — | `[nextKeyEpoch:4B][rekeySalt:16B]`（AEAD 模式下由 `HKDF-SHA256` 触发的无感会话密钥轮换通知） |
| `1013` | `RekeyAck` | C→S | 需 | `[ackedKeyEpoch:4B]`（客户端切换新密钥并重置 `MessageId = 1` 后加密回执） |

### 3. 优雅停服排空、维护白名单与透明大包压缩
- **维护白名单与优雅排空**（`GatewayServer`）：
  ```csharp
  // 切换维护模式：/health 自动变 503 摘流量，普通玩家拒入并收到 1011 通知，白名单 GM 照常进服验收
  gateway.EnterMaintenance("周四例行维护");
  gateway.ResumeOpen(); // 恢复对外开放，/health 变 200

  // 优雅停服：广播倒计时 -> 等待在线玩家自然退出 -> 执行业务刷盘钩子 -> 关闭连接并停服
  await gateway.DrainAndStopAsync(
      graceTimeout: TimeSpan.FromSeconds(15),
      reason: "服务器即将停服维护，请尽快安全下线",
      beforeTransportStop: async ct =>
      {
          await writeBehindStore.FlushAllAsync(ct);
          await auditSink.FlushAsync(ct);
      });
  ```
- **透明大包载荷压缩**（`Pixiu.Protocol`）：在 `ProtocolOptions.Compressor` 配置 `BrotliPacketCompressor.Fastest`（零流分配 Span 压缩）或 `DeflatePacketCompressor.Fastest`（跨语言兼容），复用 14B 帧头总长度字 Bit 31（`0x8000_0000`）标记压缩状态，小包（`< CompressionThresholdBytes`）零开销跳过，内置 Zip-Bomb 解压上限防 OOM。
- **AES-256-GCM 双向方向隔离与服务端推送 Nonce 唯一性**：`AesGcmPacketCipher` / `AesGcmSessionCipher` 在 12B Nonce `[6..8]` 显式区分 `ClientToServer (0x4158)` 与 `ServerToClient (0x4159)`；`GatewaySession` 对主/副通道统一分配递增非零 `OutboundSequence` 并自动填充所有 `messageId == 0` 下行推送，客户端重连同步继承防重放窗口与下行序号游标（`PixiuGameClient` 已内置匹配）。
- **UDP/KCP 防单点阻塞与 KCP NAT 迁移鉴权**：UDP/KCP 接收循环采用全非阻塞入队，单慢连接触发管道背压立即丢包计入 `TotalDroppedDatagrams` 绝不影响同端口玩家；启用 `AllowNatMigration` 时需经已鉴权/有效解密包确认后才更新对端 `SocketAddress`。
- **可插拔外层线协议帧编解码（`IPacketFrameCodec`）**：
  - 网关默认使用内置的 14 字节大端帧头 `DefaultGamePacketFrameCodec.Instance`；
  - 若业务需兼容不同帧头布局的存量老客户端（如 8B 小端帧头、带 Magic/Flag 魔数帧头或 H5 JSON 封包），只需实现 `IPacketFrameCodec` 的 4 个成员（`HeaderOverheadBytes`、`CreateDecoder`、`GetMaxEncodedLength`、`EncodeToSpan`）并赋值给 `ProtocolOptions.FrameCodec`（或传入 `nodeConfig.ToGatewayOptions(frameCodec: myCodec)`），即可零侵入替换网关收发拆包、单发及分片合包全链路，MTU 硬切分与字节预算自动适配。

### 4. 下行三级 QoS 优先级推送（防队头阻塞 & 背压保核心）
```csharp
// Critical：技能/血量/死亡/聊天/交易 -> 0ms 直发、走可靠主通道、永不因背压丢弃
gateway.Outbound.TryEnqueue(roleId, protoId, msgId, payload, OutboundPriority.Critical);

// Normal：常规移动/属性同步 -> 自动微合包，若绑定 UDP 副通道则自动卸载；85% 水位丢弃
gateway.Outbound.TryEnqueue(roleId, protoId, msgId, payload, OutboundPriority.Normal);

// Low：伤害飘字/非关键表现特效 -> 70% 水位优先丢弃，保护高优通道
gateway.Outbound.TryEnqueue(roleId, protoId, msgId, payload, OutboundPriority.Low);
```

### 5. 内嵌监控、Prometheus 与异步滚动审计日志（`Pixiu.Observability`）
启动网关且 `MonitoringHttpPort >= 0` 后，自动暴露（100% NativeAOT JSON 源生成）：
- `GET /health`：存活与健康检查（处于 `Maintenance` / `Draining` 时自动返回 HTTP 503 供负载均衡摘流）
- `GET /api/metrics/snapshot`：全协议连接数、QPS、带宽、延迟 P50/P95/P99、GC、合包比、登录排队人数等实时快照
- `GET /api/metrics/history?seconds=300`：最近 300 秒 1 秒粒度环形缓冲时序数据（直连 ECharts/Grafana）
- `GET /metrics`：标准 Prometheus 文本指标（含 `protocol="tcp/udp/kcp/ws"` 与 `pixiu_gateway_login_queue_*`）
- **安全运维控制面（`AdminHttp`，默认关闭，生产需配置 `EnableAdminHttp = true` 与强随机 `AdminBearerToken`）**：
  - 鉴权头：`Authorization: Bearer <token>`（恒定时间比对防时序攻击）；
  - `POST /admin/maintenance?enabled=true|false&reason=...`：切维护模式（`/health` 自动变 503）或恢复开放；
  - `POST /admin/queue-limits?maxOnline=1200&admitRate=80&burst=10&maxQueue=5000`：热调开服排队容量；
  - `GET /admin/session?roleId=1001` & `POST /admin/kick?roleId=1001`：查在线路由 / 优雅踢下线；
  - `POST /admin/drain?graceSec=15&reason=...`：异步触发优雅停服排空（返回 202）；支持 `CustomAdminHandler` 扩展自定义 GM 路由。
- **慢包诊断、熔断保护与跨节点 `TraceId`**：
  - 网关内置 `SlowCallMonitor`（默认 50ms 阈值点名告警 `ProtoId / RoleId / TraceId / ElapsedMs`），`BattlePlaneBridge` 为每个战斗节点配备独立 `CircuitBreaker` 防止单节点假死雪崩；
  - `PixiuTraceContext` 生成 64 位无锁 `TraceId`，经 `InternalRpc` Flags Bit-7 透明透传至战斗服、Orleans `OuterPacketEnvelope.TraceId` 及 `AuditRecord.TraceId`。
- **异步结构化滚动审计日志（`FileAuditLogSink`）**：有界非阻塞通道 + 零反射 `Utf8JsonWriter` 批量写 JSONL + 按文件大小自动滚动 + 停服优雅排空零丢账：
  ```csharp
  using Pixiu.Observability;

  await using var audit = new FileAuditLogSink("./logs/audit", filePrefix: "asset", maxFileBytes: 64 * 1024 * 1024);
  audit.TryWrite(new AuditRecord(clock.UtcNowMs, "outer-1", "Asset", "ShopBuy", roleId,
      TxId: txId.ToString(), BeforeValue: 1000, DeltaValue: -100, AfterValue: 900, ClientIp: ip, Detail: "item=epic_weapon_101"));
  ```

---

## 四、轻量 Roslyn 增量源生成器（`Pixiu.Generators`）

> 业务项目引用 `Pixiu.Gateway`、`Pixiu.Battle` 或 `Pixiu.Outer.Orleans` 后自动激活，无需配置任何 MSBuild 脚本。

### 1. 零 `protoc` 极简纯 `Span<byte>` 编解码（`[PixiuBinary]` / `[PixiuIgnore]`）
不想维护 `.proto` 与 `protoc` 工具链时，只需在任意 `partial struct` 或 `partial class` 上贴 `[PixiuBinary]`，编译期即自动生成 Big-Endian 零 GC 编解码方法（`GetEncodedSize()`、`Encode(Span<byte>)`、`ToBytes()`、`static Decode(ReadOnlySpan<byte>)`），支持全部基础值类型、枚举、`string`、`byte[]`、嵌套 `[PixiuBinary]`、`T[]` 与 `List<T>`：
```csharp
using Pixiu.Protocol;

[PixiuBinary]
[PixiuMessage(13101, RoutePlane.BattleRealtime)]
public partial struct FastMoveReq
{
    public float MoveX { get; set; }
    public float MoveY { get; set; }
    public float Heading { get; set; }

    [PixiuIgnore] // 仅服务端本地缓存，不参与线上序列化
    public int LocalSequenceCache { get; set; }
}

// 零堆分配编码到 stackalloc Span<byte>
Span<byte> buf = stackalloc byte[req.GetEncodedSize()];
int written = req.Encode(buf);
var decoded = FastMoveReq.Decode(buf[..written]);
```

### 2. 绑定 Protobuf / MemoryPack / MessagePack / 自定义消息类型（`[PixiuMessage]`）
- **方式 A（Protobuf / `[PixiuBinary]` / `[MemoryPackable]` / `[MessagePackObject]` 原位标注）**：
```csharp
using Pixiu.Protocol;

namespace MyGame.Proto;

[PixiuMessage(13015, RoutePlane.BattleRealtime, requiresAuth: true)]
public sealed partial class CastSkillReq { } // protoc / MemoryPack / MessagePack 类均可
```
- **方式 B（集中绑定外部程序集消息类型）**：
```csharp
[assembly: PixiuMessage(typeof(MyGame.Proto.BagOpenReq), 16010, RoutePlane.OuterBusiness)]
```
- **方式 C（编译期 `.proto` / `FileDescriptorSet` / `pixiu.proto.json` 零漂移自动绑定，`Pixiu.Protobuf.Bindings`）**：
  - 安装 `Pixiu` 懒人包（或独立协议工程安装 `Pixiu.Protobuf.Bindings` + `Pixiu.Core`）后，MSBuild 会在 `Protobuf_Compile` 之后、`CoreCompile`（`csc.exe`）之前自动把 `.proto`（`@​(Protobuf)` / `@​(PixiuProto)` / `@​(AdditionalFiles)`）、二进制 `.desc`（`@​(PixiuProtoDescriptor)`）或工程根目录 `pixiu.proto.json` 生成至 `obj/.../PixiuProtobufBindings.g.cs`（不污染 Git、支持增量写盘、跨程序集 `[PixiuHandler]` 自动推导且自动防 `CS0436` 同名冲突）：
  ```protobuf
  syntax = "proto3";
  package mygame.shop;
  option csharp_namespace = "MyGame.Proto";
  import "pixiu/options.proto"; // 包内自带并自动注入 Grpc.Tools AdditionalImportDirs

  // 1) 标准 Proto Custom Option（protoc 原生校验语法）
  message shop_buy_req {
    option (pixiu.msg) = { id: 16001, plane: OUTER_BUSINESS, auth: true };
    int32 item_id = 1;
  }

  // 2) 零 import 侵入的结构化前导注释
  // @pixiu(16002, OuterBusiness)
  message ShopBuyRes { bool ok = 1; }
  ```
  - 若 `.proto` 由客户端主导不允许加注释/Option，只需在工程根目录放 `pixiu.proto.json`（若 `.proto` 删改消息名而清单未更新，编译期立即报 `PIXIUPROTO003` 阻断构建，彻底杜绝漂移）：
  ```json
  {
    "defaultPlane": "OuterBusiness",
    "defaultAuth": true,
    "messages": {
      "ShopBuyReq": 16001,
      "ShopBuyRes": { "id": 16002, "plane": "OuterBusiness" }
    }
  }
  ```

### 3. 声明强类型处理器（`[PixiuHandler]`）
编译期自动按以下优先级探测零反射解码方式（**零第三方强依赖**，按业务项目已引用的序列化库自动生效）：
1. **`[PixiuBinary]`**：同编译期自动衔接 `T.Decode(packet.PayloadSpan)`；
2. **Google.Protobuf**：`T.Parser.ParseFrom(packet.PayloadSpan / packet.CopyPayload())`；
3. **MemoryPack**：识别 `[MemoryPack.MemoryPackableAttribute]`，自动生成 `MemoryPackSerializer.Deserialize<T>(packet.PayloadSpan)`；
4. **MessagePack-CSharp**：识别 `[MessagePack.MessagePackObjectAttribute]`，自动生成 `MessagePackSerializer.Deserialize<T>(packet.Payload)`；
5. **手写静态 `Decode(ReadOnlySpan<byte>)`** 或 **静态 `Codec`（`IBinaryMessageCodec<T>`）**，以及零拷贝原始 `PooledPacket`。
```csharp
using Pixiu.Protocol;

public sealed class BattleSkillHandlers
{
    // 省略协议号：自动从参数类型上的 [PixiuMessage] 推导！
    [PixiuHandler]
    public ValueTask OnMove(BattleContext ctx, FastMoveReq req) => ValueTask.CompletedTask;

    // 支持透传 uint msgId 与返回 Task（自动包装为 ValueTask）
    [PixiuHandler]
    public Task OnCastSkillWithSeq(BattleContext ctx, uint msgId, CastSkillReq req) => Task.CompletedTask;

    // 原始包零拷贝处理器（需显式指定协议号）
    [PixiuHandler(13099)]
    public ValueTask OnRawFrame(BattleContext ctx, PooledPacket packet) => ValueTask.CompletedTask;
}
```

### 4. Orleans Outer 平面强类型自动绑定、双模式回包与 Silo DI 注入
当目标工程引用了 `Pixiu.Outer.Abstractions` / `Pixiu.Outer.Orleans` 时，生成器在编译期自动感知并额外产出 `PixiuOuterHandlerBindings.g.cs`（纯 NativeAOT 网关/战斗/客户端工程**零生成、零 Orleans 依赖污染**），无需再手写 `IOuterPacketHandler` 拆包与 `registry.Register(...)` 样板代码：
```csharp
using Microsoft.Extensions.DependencyInjection;
using Pixiu.Outer.Abstractions;
using Pixiu.Protocol;
using Pixiu.Protocol.Generated;

public sealed class ShopOuterHandlers(IShopDomainService shopService)
{
    // 模式 1（推荐）：直接返回 ValueTask<TResponse> / Task<TResponse>（支持可空 TResponse? 返回 null 表示无回包）
    // 编译期自动从 ShopBuyRes 上的 [PixiuMessage] 提取回包协议号并零反射编码！
    [PixiuHandler]
    public async ValueTask<ShopBuyRes> OnShopBuy(OuterPacketContext ctx, ShopBuyReq req)
    {
        var result = await shopService.BuyAsync(ctx.RoleId, req.ItemId, req.Count, ctx.CancellationToken);
        // 支持对称零反射主动推送（自动解析协议号并编码）：
        await ctx.PushToSelfAsync(new WalletChangedPush { Gold = result.RemainingGold });
        return new ShopBuyRes { Ok = true, RemainingGold = result.RemainingGold };
    }

    // 模式 2：无返回值 + ctx.SetReply<TRes>(...) / ctx.SuppressReply() 动态控制多路不同回包
    [PixiuHandler]
    public ValueTask OnRedeemCode(OuterPacketContext ctx, RedeemReq req)
    {
        ctx.SetReply(new ShopBuyRes { Ok = true, RemainingGold = 888 });
        return ValueTask.CompletedTask;
    }
}

// A. 在 Orleans Silo 启动时一键挂载到 IServiceCollection（自动解析构造函数依赖并注册进 OuterPacketHandlerRegistry）：
builder.Services.AddSingleton<IShopDomainService, ShopDomainService>();
builder.Services.AddShopOuterHandlersOuterHandlers();
// 亦可挂载协议级洋葱模型 AOP 拦截器（跨 Silo TraceId 已由框架在进入拦截链前自动还原）：
builder.Services.AddSingleton<IOuterPacketFilter, AuditAndExceptionOuterFilter>();

// B. 若下游已有自定义业务上下文 TCustomCtx（实现 IOuterReplyContext），支持同步/异步上下文工厂桥接：
registry.RegisterGeneratedOuterHandlers(customHandlers, outerCtx => new MyCustomContext(outerCtx));
```

### 5. 一键使用生成的路由表（支持自定义号段与多模块 `Merge`）与对称序列化器
```csharp
using Pixiu.Gateway.Core;
using Pixiu.Protocol;
using Pixiu.Protocol.Generated;

// 1. 生成路由表并叠加业务自定义号段覆盖（优先级：显式单号 > 后追加自定义号段 > 先追加自定义号段 > 框架内置默认）
ProtoRouteTable coreRoutes = PixiuGeneratedProtocol.CreateRouteTable(
    overrides: [new ProtoRouteRule(11500, RoutePlane.GatewayLocal, RequiresAuth: false)],
    rangeOverrides: [new ProtoRouteRangeRule(10000, 12999, RoutePlane.OuterBusiness, RequiresAuth: true)]);

// 2. 多业务模块路由表合并（throwOnConflict: true 可在启动期拦截跨模块协议路由冲突）
ProtoRouteTable mergedRoutes = ProtoRouteTable.Merge(throwOnConflict: true, coreRoutes, guildModuleRoutes);
var gwOptions = new GatewayOptions { RouteTable = mergedRoutes }; // 直接注入 GatewayOptions

// 3. 对称零反射编解码（[ModuleInitializer] 自动注册 PixiuPacketSerializer<T>）
ushort protoId = PixiuGeneratedProtocol.GetProtoId<CastSkillReq>(); // 13015
byte[] wirePayload = PixiuGeneratedProtocol.EncodeToBytes(req);
var roundTrip = PixiuGeneratedProtocol.Decode<CastSkillReq>(wirePayload);

// 4. 一键注册全部 [PixiuHandler] 到实时平面 StaticMessageDispatcher（零反射）
var dispatcher = new StaticMessageDispatcher<BattleContext>()
    .RegisterGeneratedHandlers(new BattleSkillHandlers())
    .Freeze();
```

### 6. 编译期诊断码
- `PIXIU001`（Error）：不同消息类型绑定了重复的 `ProtoId`
- `PIXIU002`（Error）：同一处理器类中存在重复绑定到相同 `ProtoId` 的 `[PixiuHandler]`
- `PIXIU003`（Error）：无法推导协议号或未找到 `[PixiuBinary]` / `Parser.ParseFrom` / `[MemoryPackable]` / `[MessagePackObject]` / `static Decode` / `static Codec`
- `PIXIU004`（Error）：`[PixiuHandler]` 方法签名非法
- `PIXIU005`（Error）：标注 `[PixiuBinary]` 的类型（含外层嵌套类型）必须声明为 `partial`
- `PIXIU006`（Error）：`[PixiuBinary]` 成员类型不受支持（请改用受支持类型或标记 `[PixiuIgnore]`）
- `PIXIU007`（Error）：`[PixiuHandler]` 强类型返回值 `TResponse` 未标注 `[PixiuMessage]` 或缺少零反射出站编码器
- `PIXIU008`（Warning）：声明为 `BattleRealtime` 或 `GatewayLocal` 平面的协议被绑定到了 `OuterPacketContext` 外围处理器
- `PIXIUPROTO001~004`（Error，`Pixiu.Protobuf.Bindings`）：分别拦截 `.proto`/清单重复协议号（`001`）、非法 Option/注释语法或协议号越界（`002`）、`pixiu.proto.json` 引用了 `.proto` 中已删除/重命名的消息导致协议漂移（`003`）、以及跨包同名短消息名未写全限定名的歧义（`004`）

---

## 五、通用仿真与实时战斗引擎（`Pixiu.Battle`）

### 1. Sparse-Set Lite-ECS（`Pixiu.Ecs`）
- `EcsWorld`：带 32 位代际版本号的 `Entity`（防悬空句柄）、Swap-Remove 密集数组 `ComponentPool<T>`、延迟销毁 `DeferDestroy` + `FlushDeferredDestroys()`。
- `ISceneSystem` + `SceneSystemPipeline`：按固定管线顺序驱动每帧 Tick（`Input → Move/Nav → AI/HFSM → Combat/Buff → AOI → SyncBroadcast`）。

### 2. 双环迟滞 AOI（`Pixiu.AOI`）
- `DualRingGridAoi`：配置进入半径 `enterRadius` 与离开半径 `leaveRadius`（如 `leave = enter + 1 格`），彻底消除玩家在格子边界反复横跳触发 Enter/Leave 风暴；支持隐身标记与半径范围检索。

### 3. 三级因果同步引擎（`Pixiu.Sync`）与 `BattleNodeServer` ECS 场景接入
- `SceneSyncEngine` + `SyncBroadcastSystem`：
  - **Tier-1（因果有序事件）**：进出视野、技能施放、死亡复活、全量重同步 `SceneResyncBegin/End`（绝不乱序、绝不丢弃）；`SyncBroadcastSystem` 对 `Begin..End` 窗口内的中间恢复帧自动绕过共享批次合并防止乱序。
  - **Tier-2（状态快照合并）**：同帧同一实体的多次位置/血量更新自动合并覆盖为最新值，静止实体 0 推送；`SharedBatchKey` 改为按 `byte[]` 引用判等彻底消除哈希碰撞，并全面消除分发阻塞。
  - **Tier-3（瞬态视觉效果）**：飘字、受击表现，带宽紧张时可裁剪。
- **`ISceneActor` / `EcsSceneActorFactory`**：`BattleNodeServer` 支持注入 `ISceneActorFactory`，通过 `new BattleNodeServer(nodeId, listenEp, tickIntervalMs, logger, new EcsSceneActorFactory())` 无缝挂载 `EcsSceneInstance`，并暴露 `GetOrCreateSceneActor` / `TryGetScene<EcsSceneInstance>`。
- **`ISceneOutboundSink` 切片契约**：`SyncBroadcastSystem.OnTick` 末行立即重置 `TickPayloadArena`，业务自定义 `ISceneOutboundSink.PushMultiPlayerAsync` 必须在同步返回前拷贝或消费完 `roleIds` 与 `payload` 切片（内置 `BattleNodeServer` + `InternalRpcConnection` 已满足）。

### 4. 通用战斗原语（`Pixiu.Combat.Core`）
- `StateTagFlags`（64 位战斗状态位掩码：眩晕、沉默、定身、无敌等）
- `AttrTable` + `DefaultLayeredAttrAggregator`（基础值 / 装备加成 / 万分比 Buff 分层汇总，脏标按需重算）
- `CooldownTable`（技能冷却与公 CD）
- `BuffContainer`（叠加策略 `BuffStackPolicy`、互斥类别 `BuffCategory`、DoT/HoT 周期跳动与致命回调重入安全）
- `ThreatTable`（带 10% 迟滞防 OT 抖动的怪物仇恨表与归属权转移）
- `IDamageRule` / `DefaultLinearDamageRule` 与 `RingBufferBattleEventSink`（零 GC 结算事件输出，接入 WAL 落盘）

### 5. GAS-Lite 零 GC 技能与战斗机制管线骨架（`Pixiu.Combat.Core`）
遵循 **“管时序与机制、不管数值与配表”** 原则（100% 品类通用、零配表侵入，`CombatProfileComponent` 已默认惰性挂载 `ChargeCooldowns`、`AbilityTimeline` 与 `Shields`，对未使用实体零额外数组开销）：
- **施法时间轴、多充能/GCD 与零幽灵帧打断（`AbilityTimelineRunner` + `ChargeCooldownTable`）**：
  - 支持多充能惰性恢复（连续施放不重置首层恢复计时、`ModifyCooldown` 缩减溢出自动滚入下一层、`ApplyLockout` 短惩罚锁不损耗已存充能层数）与全局公共冷却（GCD）；
  - 标准化 `Windup（前摇）-> Channeling（多段 HitOffsetsMs）-> Recovery（AllowCancelRecovery 取消后摇）`，支持高优主动断招 `CanCancelActiveCast`（如闪避翻滚打断蓄力前摇）、`CooldownCommitTiming.OnWindupComplete`（前摇打断不进大招 CD），并与 `StateTagFlags` / `InterruptOnMove` 原生联动，彻底根治“角色已死或被晕后延迟定时器仍劈出剑气”的幽灵帧 Bug。
- **AOI + `Geometry2D` 零分配空间选怪管线（`SpatialTargetQuery`）**：
  - 依托 `DualRingGridAoi.ForEachInBox<TVisitor>`（C# 13 `allows ref struct` 泛型特化零装箱）串联 AOI 粗筛、`Circle / Ring（甜甜圈内圈盲区）/ Sector / Obb（FromBeam 激光束）/ Capsule` 五种几何精确圆形受击体相交、阵营/类别/状态掩码过滤与原地有界 Top-$K$ 排序（`NearestFirst`、`FarthestFirst`、`LowestHpFirst`、`LowestHpRatioFirst` 智能残血比例优先），结果直接写入 `Span<TargetHit>`（**稳态 `0 B` 堆分配**）：
  ```csharp
  using Pixiu.Algorithms.Geometry;
  using Pixiu.Combat.Core;

  var area = TargetArea.FromSector(casterPos, aimDir, radius: 300f, halfAngleRadians: MathF.PI * 0.25f);
  var filter = new TargetFilter { Caster = casterKey, CasterFaction = 1, Relation = TargetRelation.Hostile, SortMode = TargetSortMode.NearestFirst };
  Span<TargetHit> hits = stackalloc TargetHit[6]; // 最多选最近 6 个敌方有效目标，全程 0 B GC
  int count = SpatialTargetQuery.QueryScene(scene, in area, in filter, hits, defaultBodyRadius: 18f);
  ```
- **连续扫掠防穿模弹道/法阵仿真器与去重器（`ProjectileArena` & `HitDeduplicator` / `ValueHitDeduplicator`）**：
  - 代际句柄 `ProjectileHandle` 结构体槽位池（支持 `prewarmDeduplicatorCapacity` 预热），内置 **防穿模直线弹道 `Linear`**（每帧以 `Capsule2D` 连续线段扫掠并按精确碰撞时间 `hitT` 升序穿透，确保高速单体弹道必中排在最前的前排肉盾）、**锁定追踪弹 `Homing`**（含目标失效转直线/消散策略）、**往返双段回旋镖 `Boomerang`** 及 **预警延迟/周期脉动地面法阵 `GroundZone`**；具备同帧出生栅栏保护，允许在命中/消散回调内安全分裂子投射物。
- **带递归深度硬熔断的战斗事件钩子管线与定时护盾池（`CombatHookPipeline` & `DamageShieldBar`）**：
  - `DamageShieldBar` 按最早过期优先（FIFO）自动抵扣伤害（优先消耗短时护盾、保留常驻护盾，支持 `DamageFlags.BypassShield` 穿盾）；
  - `CombatHookPipeline` 按 `Priority` 降序执行 `BeforeCast`、`BeforeDamage`（倍率修正与 `MinimumRemainingHp` 免死锁血）、`AfterDamage`（吸血/反伤）、`OnKill`（击杀刷新充能）与 `BeforeHeal / AfterHeal`，配合 `EcsCombatEntityAccessor` 实时回写组件；伤害与治疗共享 `MaxRecursionDepth`（默认 4 层）**递归硬熔断器**（`CircuitBreakerTrips` 可观测），100% 杜绝双向反伤或“受伤回血+治疗转伤”死循环导致的 `StackOverflowException` 宕服。

### 6. 寻路与移动反作弊（`Pixiu.Navigation`）
- `GridNavMap` + `GridAStarPathfinder`：零 GC 复用节点池 A* 寻路 + Supercover 直线视距（LOS）检测。
- `MovementAntiCheatValidator`：服务端校验位移速度倍率、瞬移容忍度与穿墙阻挡，拦截外挂加速/穿墙。

---

## 六、时间调度体系：时间轮、Cron、懒重置与活动窗口

> 所在命名空间：`Pixiu.Scheduling`（内置于 `Pixiu.Core` 并随 `Pixiu` 总包自动引入，100% NativeAOT、零外部依赖）。

### 1. 高频毫秒级延时任务：`HashedTimingWheel`
适用于战斗/网关内短周期相对定时（如 300ms 技能生效、5s Buff 到期、30s 刷怪）：
```csharp
using Pixiu.Scheduling;

var wheel = new HashedTimingWheel(tickDurationMs: 50, wheelSize: 512);
TimerHandle handle = wheel.ScheduleOnce(delayMs: 3000, () => SpawnMonster());
wheel.Cancel(handle); // 64 位带代际版本安全取消，绝不误删复用槽位
wheel.Advance(elapsedMs: 50);
```

### 2. 可调游戏时钟：`AdjustableGameClock`（含东八区与 GM 一键穿越）
```csharp
var clock = new AdjustableGameClock(TimeSpan.FromHours(8)); // 固定 UTC+8，不依赖 Linux tzdata
clock.TravelToLocal(new DateTime(2026, 12, 12, 19, 59, 50)); // GM 一键穿越到周六 19:59:50 验收限时大型活动
clock.AdvanceBy(TimeSpan.FromMinutes(10));                    // 快进 10 分钟
clock.ResetToRealTime();                                      // 恢复真实时间
```

### 3. 游戏懒重置周期：`GameResetRule`（零 GC、绝不扫全库！）
```csharp
var daily5  = GameResetRule.DailyAt(hour: 5, minute: 0);                   // 每日 05:00
var weekly5 = GameResetRule.WeeklyAt(DayOfWeek.Monday, hour: 5, minute: 0); // 每周一 05:00
var month5  = GameResetRule.MonthlyAt(dayOfMonth: 1, hour: 5, minute: 0);   // 每月 1 号 05:00

// 玩家上线/领奖时 1 行代码精准判定（离线半年再上也能正确重置）
if (daily5.NeedsReset(player.LastDailyResetUtcMs, clock.UtcNowMs))
{
    player.ResetDailyTasks();
    player.LastDailyResetUtcMs = clock.UtcNowMs;
}

long cycleKey = daily5.GetCycleKey(clock.UtcNowMs); // 例如 20261207（次日 04:59 仍为 20261207）
int openDay   = GameResetRule.GetServerOpenDay(serverOpenUtcMs, clock.UtcNowMs, dailyResetHour: 5);
```

### 4. Cron 日历定时调度器：`CalendarScheduler`
支持 5 位（`分 时 日 月 周`）与 6 位秒级（`秒 分 时 日 月 周`）Cron，内置 `MisfirePolicy`（`Skip` / `FireOnce` / `FireAll`）：
```csharp
var scheduler = new CalendarScheduler(clock);
scheduler.RegisterJob(
    jobId: "daily-rank-reward",
    cronExpression: "0 22 * * *", // 每晚 22:00 结算排行发奖
    callback: ctx => SettleDailyRank(ctx.ScheduledUtcMs),
    misfirePolicy: MisfirePolicy.FireOnce,
    lastTriggeredUtcMs: dbLoadedLastTriggerMs); // 重启防重！

// 在 Orleans 单例 Grain Timer 或后台循环中每秒驱动
scheduler.Tick();
```

### 5. 活动时间窗口与重启自恢复：`ActivitySchedule` + `ActivityPhaseMonitor`
```csharp
// ① 周期 Cron 活动（每周六 20:00~21:00 全服巅峰限时活动，提前 10 分钟预告）
var weeklyEvent = ActivitySchedule.RecurringCron("weekly-world-event", "0 20 * * 6", TimeSpan.FromHours(1), TimeSpan.FromMinutes(10));

// ② 开服第 3 天 20:00 首场大型跨区活动
var launchEvent = ActivitySchedule.ServerOpenDays("launch-day3-event", serverOpenUtcMs, startDay1Based: 3,
    duration: TimeSpan.FromHours(1), startTimeOfDay: TimeSpan.FromHours(20), previewDuration: TimeSpan.FromMinutes(15));

// ③ 固定日期限时活动
var holiday = ActivitySchedule.FixedWindow("spring-fest", new DateTime(2027, 2, 1, 0, 0, 0), new DateTime(2027, 2, 8, 0, 0, 0));

// 无状态求值：即便 20:15 崩溃重启，重启后立刻恢复 Active 状态、精准剩余秒数与当期 CycleId
var eval = weeklyEvent.Evaluate(clock.UtcNowMs);

// 多活动监视器：自动触发 Upcoming -> Preview -> Active -> Ended 阶段广播
var monitor = new ActivityPhaseMonitor(clock);
monitor.Register(weeklyEvent, (oldPhase, cur) => BroadcastActivityPhase(cur));
monitor.Tick();
```

---

## 七、通用游戏算法库（`Pixiu.Algorithms`）

> 所在命名空间：`Pixiu.Algorithms.*`（内置于 `Pixiu.Core` 并随 `Pixiu` 总包自动引入，热路径严格零 GC、100% NativeAOT）。

### 1. 无锁 CAS 雪花 ID：`SnowflakeIdGenerator`
```csharp
using Pixiu.Algorithms.Id;

// 标准 64 位（41+10+12 位，1024 节点，单节点 409.6万/s）
var idGen64 = new SnowflakeIdGenerator(SnowflakeOptions.CreateStandard64(workerId: 1));
long itemId = idGen64.NextId();

// JS 53 位安全模式（<= Number.MAX_SAFE_INTEGER，专供 H5/小游戏 WebSocket 前端直通免 BigInt）
var idGenJs = new SnowflakeIdGenerator(SnowflakeOptions.CreateJsSafe53(workerId: 1));
Span<long> batch = stackalloc long[10];
idGenJs.NextIds(batch); // 零分配批量生成

SnowflakeIdParts parts = idGen64.Parse(itemId); // 反解析时间戳/节点号/序列号
```

### 2. 确定性随机、$O(1)$ 抽卡、PRD 与软硬保底：`Pixiu.Algorithms.Random`
```csharp
using Pixiu.Algorithms.Random;

var rng = new Xoshiro256Rng(seed: 123456UL); // 值类型零 GC，支持 GetState/FromState 回放还原

// Walker Alias O(1) 加权抽卡/怪物掉落表（万级道具池也是单次采样）
var dropTable = AliasSampler<int>.Build([1001, 1002, 1003], [70.0, 25.0, 5.0]);
int droppedItemId = dropTable.Sample(ref rng);

// PRD 伪随机分布（防连非/连欧暴击）
var critPrd = PrdTracker.FromTargetProbability(0.25);
bool isCrit = critPrd.TryTrigger(ref rng);

// 软保底 + 硬保底概率曲线（如第 74 抽开始抬升，第 90 抽必出）
double rate = PityCalculator.ComputeRate(attemptsSinceLastHit: 80, baseRate: 0.006, softPityStart: 74, hardPityCount: 90);
```

### 3. 实时排行榜：`RankedSkipList<TKey, TScore>`
```csharp
using Pixiu.Algorithms.Ranking;

var powerRank = new RankedSkipList<long, long>(scoreDescending: true); // 同分先达者居前
powerRank.Upsert(roleId: 10001, score: 98500, tieBreaker: clock.UtcNowMs);
int myRank = powerRank.GetRank(10001); // O(log N) 零分配精确排名

Span<LeaderboardEntry<long, long>> top20 = stackalloc LeaderboardEntry<long, long>[20];
int n = powerRank.GetRange(startRank1Based: 1, top20);       // 分页切片
int m = powerRank.GetAround(10001, radius: 5, top20);        // 查自己前后 5 名邻居
```

### 4. AC 自动机敏感词过滤：`AhoCorasickFilter`
```csharp
using Pixiu.Algorithms.Text;

// 编译为不可变快照（可直接存入 ConfigSnapshotStore<AhoCorasickFilter> 热更新）
var filter = AhoCorasickFilter.Build(["外挂", "加速器", "hack", "代充"]);
bool blocked = filter.ContainsAny("低价出售 ＨＡ*Ｃ_Ｋ");     // true（自动全半角归一 + 跳干扰符）
string safe  = filter.Replace("今天一起组队挑战世界首领！");     // 干净文本直接返回原引用（0 分配）
string mask  = filter.Replace("出售 外·挂 软件", '*');        // "出售 *** 软件"
```

### 5. 零 GC 2D 技能几何判定：`Pixiu.Algorithms.Geometry`
```csharp
using Pixiu.Algorithms.Geometry;

var target = new Circle2D(new Vec2(5f, 4f), Radius: 0.8f);
bool hitCone    = new Sector2D(Vec2.Zero, Vec2.UnitX, radius: 10f, halfAngleRadians: MathF.PI / 4f).IntersectsCircle(target);
bool hitBeam    = Obb2D.FromOriginForward(Vec2.Zero, new Vec2(1f, 1f), length: 12f, width: 2.5f).IntersectsCircle(target);
bool hitCharge  = new Capsule2D(Vec2.Zero, new Vec2(10f, 0f), Radius: 1.2f).IntersectsCircle(target);
bool inSafeZone = Polygon2D.ContainsPoint(safeZoneVertices, new Vec2(5f, 4f));
```

### 6. 一致性哈希环、Elo / Glicko-2 与扩圈匹配：`Pixiu.Algorithms.RoutingAndMatchmaking`
```csharp
using Pixiu.Algorithms.RoutingAndMatchmaking;

// 带权虚拟节点一致性哈希环（跨进程 100% 确定性 64 位散列）
var ring = new ConsistentHashRing<string>(virtualNodesPerUnitWeight: 150);
ring.AddNode("battle-1", "battle-1", weight: 1);
ring.TryGetNode("guild:10086", out var targetNode);

// Elo & Glicko-2 天梯评分
var (newA, newB) = EloRating.UpdatePair(1500, 1500, actualScoreA: 1.0);
var g2 = Glicko2Rating.DefaultNewPlayer.Update([new Glicko2MatchResult(1480, 120, 1.0)]);

// 3v3/5v5 等待时长动态扩圈 + 蛇形分队平衡匹配池
var mm = new ExpandingMatchmaker<long>(new MatchmakerOptions { TeamSize = 3, BaseTolerance = 50, ExpandPerSecond = 20, MaxTolerance = 400 });
mm.Enqueue(roleId: 1001, rating: 1520, nowMs: clock.UtcNowMs);
var formed = new List<MatchFoundResult<long>>();
mm.TickMatch(clock.UtcNowMs, formed);
```

### 7. 零 GC 享元有限/层次状态机：`Pixiu.Algorithms.StateMachine`
```csharp
using Pixiu.Algorithms.StateMachine;

// 1. 构建全服共享不可变定义表（10,000 只怪共享同一份定义）
var builder = new FsmBuilder<AiState, AiEvent, MonsterCtx>();
builder.State(AiState.InCombat)
    .Permit(AiEvent.LeashTimeout, AiState.Return);             // 父状态统一处理脱战回位
builder.State(AiState.Chase)
    .WithParent(AiState.InCombat)                              // 子状态事件自动向上冒泡
    .Permit(AiEvent.InAttackRange, AiState.Attack);
builder.State(AiState.Attack)
    .WithParent(AiState.InCombat)
    .OnUpdate((ref MonsterCtx ctx, float dt) => ctx.Swing(dt));
builder.PermitAny(AiEvent.Died, AiState.Dead);                 // 任意状态死亡直达 Dead

var def = builder.Build(AiState.Idle);

// 2. 每只怪物仅持有一个极轻量实例（热路径 Update/Fire 严格 0.00 B/op）
var fsm = def.CreateInstance();
fsm.Start(ref monsterCtx);
fsm.Update(ref monsterCtx, dt: 0.05f);
fsm.Fire(ref monsterCtx, AiEvent.InAttackRange);
bool fighting = fsm.IsInState(AiState.InCombat);               // 层次归属判定
```

### 8. 高性能分片热缓存与布隆过滤器：`Pixiu.Algorithms.Caching`
```csharp
using Pixiu.Algorithms.Caching;

// 16 分片并发 LRU + TTL（结构体侵入式双向链表，零 LinkedListNode 分配）
var profileCache = new FastLruCache<long, PlayerCard>(totalCapacity: 50_000, defaultTtl: TimeSpan.FromMinutes(10), stripeCount: 16);
profileCache.Set(roleId, card);
profileCache.TryGet(roleId, out var cached);

// 零 GC 布隆过滤器（百万角色名仅占 ~1.8 MB，99.9% 拦截在内存零查 PGSQL，支持快照与合服 MergeFrom）
var nameBloom = BloomFilter.CreateForCapacity(expectedItems: 1_000_000, falsePositiveRate: 0.001);
nameBloom.Add("StarfireHero", ignoreCase: true);
bool maybeExists = nameBloom.MightContain("StarfireHero", ignoreCase: true);
```

---

## 八、控制面、防丢持久化、配置热更与 Orleans 10 外围集群

### 1. 内网复用通道与集群路由（`Pixiu.InternalRpc` + `Pixiu.Cluster`）
- `InternalRpcServer` / `InternalRpcClient`：28 字节多路复用 TCP 帧头，内置心跳 RTT 检测与指数退避断线自动重连；每条 `InternalRpcConnection` 配备**独立有界非阻塞发送 Channel**（默认容量 4096）与单帧发送超时（`sendTimeoutMs = 5_000`），突发慢连接快速抛帧（`FramesDropped`）与超时自愈断链而不阻塞业务 Tick 线程。
- **传输/网关防 UAF 与弱网慢泄漏治理**：
  - `PipeConnectionBase` 与 `GatewaySession`（含 `SendPooledAndReturnAsync` / `SendBatchAsync`）在 `SendRawAsync` 超时/取消尚未完成排空时严禁提前归还 `ArrayPool<byte>.Shared` 缓冲区，彻底根除慢连接场景下并发覆写在途字节的 Use-After-Free 风险。
  - `ShardedOutboundDispatcher` 在离线玩家派发清零后立即从 worker `grouped` 字典剔除（并配合 `idleBufferPruneIntervalMs` 低频惰性清扫与 `TrimExcess()`），消除长稳运行期间离线玩家残余句柄导致的慢内存泄漏。
- `InMemoryNodeRegistry`（最少负载选服）、`InMemorySceneDirectory`（带 `OwnerEpoch` CAS 防脑裂场景路由表）、`SceneHandoffCoordinator`（跨战斗服无缝切图两阶段事务与失败回滚）。

### 2. 防丢持久化与资产安全幂等分工（`Pixiu.Persistence`）
- **`WriteBehindStore<TKey, TState>`**：高频属性/状态变更在内存脏写合并、定时批量刷库，带 Fencing Version CAS 杜绝旧节点覆盖新档；停服 `DrainAsync()` 会跑满 `_maxRetries` 重试窗口并在彻底失败时触发 `_onDeadLetter` 死信告警，绝不静默遗失脏数据。
- **`IWalOutbox` 双引擎预写日志（原生防膨胀与空间全回收）**：战斗击杀/掉落结算先顺序写本地 CRC32 防撕裂 WAL 再异步发往外围服，宕机重启自动截断半截损坏尾部并强制物理刷盘落盘（`Flush(flushToDisk: true)`），关闭销毁同样物理刷盘。提供两种实现：
  - **`FileWalOutbox`（单文件原地原子压缩）**：文件体积达到 `autoCompactThresholdBytes`（默认 32 MB）且死记录占比 >= `minReclaimableRatio`（默认 `0.70`）时，自动将未提交记录写入 `.tmp` 并 `fsync` 后 `File.Move(..., overwrite: true)` 原子替换（亦支持手动 `Compact(force: true)`），兼顾极简单文件运维与防无限膨胀。
  - **`SegmentedWalOutbox`（生产大流量首选：分段滚动 + 毒丸自动疏散）**：按 `segmentMaxBytes`（默认 32 MB）滚动切段（`wal-000001.wal`...），跨段提交清零后直接 `File.Delete` 秒删旧段、热路径零阻塞；当滞留毒丸事件锁死老旧封口段超过 `maxRetainedStaleSealedSegments`（默认 4 段）时，自动将残留未提交事件迁入新段并先 `fsync` 落盘再删旧段，`RecoverUncommitted` 支持跨段去重恢复。
- **`WalOutboxRelay` 通用后台限速投递泵**：内置串联存储端与传输端（`OuterPlaneBridge.ConsumeWalSettlementBatchAsync`）——启动 `Start()` 自动 `RecoverUncommitted` 恢复未提交事件，按 `SceneId` 公平分组并通过带批量聚合窗口的令牌桶（`MaxBatchSize` + `MaxEventsPerSecond`）平滑限速，按消费返回的 `CommittedEventIds` 回写本地 `MarkCommitted` 驱动删段/压缩；遇整批故障或部分提交按场景内 FIFO 顺序退回队首并指数退避重试，停机 `StopAsync(drainTimeout)` 优雅排空。
- **`IOnlineRoleTracker` 零激活在线探测与 `ISettlementEventProcessor` 在线提示透传**：`OuterIngressServer` / `SessionAnchorGrain` 与 `OuterHostBootstrap` 自动维护 `InMemoryOnlineRoleTracker`（支持网关防误伤校验与网关断连批量清理），`SettlementConsumerGrain` 零 Grain 激活获取 `isActorOnline` 启发式提示并透传至 `ISettlementEventProcessor.ProcessAsync(evt, isActorOnline, ct)`。
- **`SettlementConsumerGrain` 异常部分提交保护**：批内后续事件抛异常时保留前置已落库事件的 `CommittedEventIds` 并安全阻断同批后续执行，确保战斗服 WAL 位点准确推进。
- **`GatewayServer` 断线宽限期自动过期清理**：启用 `ReconnectGraceSeconds > 0` 后后台周期性调用 `SessionHoldManager.DrainExpired()` 并安全触发 `ISessionLifecycleObserver.OnHeldSessionExpiredAsync`，确保玩家下线存档与场景退场回调稳定触达（`StopAsync` / `DisposeAsync` 均支持幂等调用）。
- **`IdempotencyLedger`（L1 热缓存定位）**：**纯内存有界（环形淘汰）非持久化热缓存**，仅用于在高频重试窗口内以 $O(1)$ 开销挡掉绝大多数重复请求（默认上限 65,536 条）；**不能替代持久化存储，跨进程重启或超出环形容量后会重新放行**。
- **资产安全落库、WAL 持久性分级矩阵与端到端本地事务精确一次示例**：
  - **WAL 持久性分级矩阵（`WalDurabilityMode`）**：`FileWalOutbox` 与 `SegmentedWalOutbox` 均采用无缓冲 `SafeFileHandle` + `RandomAccess.Write` 直写 OS 页缓存并补齐 POSIX 父目录 `fsync`：
    - `ProcessCrashSafe`（默认）：进程崩溃或 `kill -9` 强杀**零丢尾部**；整机断电可能丢失 OS 尚未落盘脏页。
    - `GroupCommit`：`WalOutboxRelay` 按批次调用 `Flush(flushToDisk: true)`，平衡高吞吐与批量级断电恢复边界。
    - `FsyncEveryWrite`：每次 `Append` 强制物理盘 `fsync`，提供单条级断电持久性（吞吐受磁盘物理 IOPS 约束）。
  - **单库精确一次生效（Exactly-Once Effect）与跨库交易边界**：`IWalOutbox` + `WalOutboxRelay` 保证事件**至少一次（At-Least-Once）**投递；`AdoNetTransactionalInbox` + `AdoNetTransactionalSettlementProcessorBase` 保证**单库本地事务内**资产变更精确一次生效。注意 **`WAL + Inbox` 不等同于分布式 ACID 事务**——若玩家 A 与玩家 B 的资产分属不同数据库/分片，跨聚合原子交易仍需收口至单库事务或在业务层引入 TCC/Saga 预留与补偿机制。
  - **端到端单库本地事务幂等入账（`AdoNetTransactionalInbox` + `AdoNetTransactionalSettlementProcessorBase`）**：
    ```csharp
    using Pixiu.Outer.Abstractions;
    using Pixiu.Persistence;

    // 支持 PostgreSQL (ON CONFLICT DO NOTHING) / SQLite (INSERT OR IGNORE) / MySQL (INSERT IGNORE) / SqlServer
    var processor = new DelegateAdoNetSettlementProcessor(
        connectionFactory: () => new NpgsqlConnection(connStr),
        dialect: SqlInboxDialect.PostgreSql,
        applyMutationAsync: async (conn, tx, evt, isOnline, ct) =>
        {
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "UPDATE player_wallets SET gold = gold + @delta WHERE role_id = @roleId;";
            // 绑定参数并执行：与 pixiu_idempotency_inbox 的 event_id 唯一约束处于同一本地事务，重复投递/Grain 重启/L1 溢出均 100% 零双入账！
            await cmd.ExecuteNonQueryAsync(ct);
        });
    ```
  - **多节点雪花 `WorkerId` 租约与多 Silo 控制面故障切换容灾**：
    - 使用 `await LeasedSnowflakeIdGenerator.AcquireAsync(new OrleansWorkerIdLeaseProvider(grainFactory), nodeId)` 自动租用全局唯一 `WorkerId`（支持启动撞号拒绝 `strictPreferred`、到期 `10s` 强制冷却与网络分区无锁熔断）。
    - 多 Silo 生产集群请向 DI 注册持久化 `IClusterDirectoryStateStore`（对接 Redis/PostgreSQL），确保承载 `ClusterDirectoryGrain(0)` 的 Silo 故障切换后 `SceneRoute.OwnerEpoch` 与 `WorkerId` 租约零丢失。

### 3. 配置体系：策划表零锁热更 + 统一节点部署配置接口（`Pixiu.Config`）

基座严格区分**游戏策划数值表**（Luban + `ConfigSnapshotStore<T>`）与**服务端部署/运行配置**（端口、节点 ID、上游拓扑、队列与维护阈值）：

```csharp
using Pixiu.Config;
using Pixiu.Gateway.Core;

// A. 策划表零锁热更（与 Luban 完美配合）
var configStore = new ConfigSnapshotStore<MyLubanTables>(initialTables, initialTag: "v1.0.0");
MyLubanTables current = configStore.Current; // 热路径零锁 Volatile 读
configStore.Swap(newTables, tag: "v1.0.1");  // 后台加载完毕后单指令原子切换

// B. 服务端部署与运行配置（100% NativeAOT 零反射；优先级：默认值 < JSON < 自定义配置源(Nacos/Consul) < PIXIU_* 环境变量 < CLI）
// 1) 战斗服 / 外围服一键加载 + 启动前置自检（Fail-Fast 检测端口范围与同进程端口冲突）
PixiuBattleNodeConfig battleCfg = PixiuNodeConfigLoader.LoadBattleConfig(args);
PixiuOuterNodeConfig outerCfg   = PixiuNodeConfigLoader.LoadOuterConfig(args);

// 2) 网关：支持文件/配置中心热更动态项（维护开关、白名单 IP、MaxOnlineRoles、平滑放行速率），不中断在线玩家
var sources = PixiuNodeConfigLoader.BuildDefaultSourceChain(args, "pixiu.gateway.json", "PIXIU_", extraSources: null);
GatewayServer? liveGw = null;
using var watcher = PixiuNodeConfigLoader.CreateGatewayWatcher(
    sources,
    onReloaded: (_, next) => liveGw?.ApplyDynamicConfig(next));

GatewayOptions gwOptions = watcher.Current.ToGatewayOptions();
```

> **对接外部配置中心**：若后续接入 Nacos / Consul / Etcd / 运维后台数据库，业务只需实现 `IPixiuConfigSource`（返回扁平键值对并可选实现 `Watch` 回调），通过 `extraSources` 传入即可无缝集成。常用环境变量示例：`PIXIU_TCPPORT=20481`、`PIXIU_MAXONLINEROLES=1200`、`PIXIU_CONNECTIONSTRINGS__POSTGRES=Host=...`。

### 4. Orleans 10 外围业务集群基座、跨 Silo 中继、全连接 Mesh 与可插拔集群配置（`Pixiu.Outer.Orleans`）
- **网关侧（NativeAOT 全连接快照 Mesh）**：`OuterPlaneBridge` 基于不可变 `SiloClientEntry[]` 快照数组管理外围 Silo 全连接 Mesh（读取无锁、`ConnectOuterSiloAsync`/`DisconnectOuterSiloAsync` 幂等增删）；一行代码开启战斗服与外围 Silo 双平面自动发现与动态拓扑对账：
  ```csharp
  outerBridge.StartAutoDiscovery(TimeSpan.FromSeconds(5));
  battleBridge.StartAutoDiscovery(ct => outerBridge.ListHealthyBattleNodesAsync(ct: ct), TimeSpan.FromSeconds(5));
  ```
- **跨 Silo 主动推送中继与告警**：`OuterIngressServer` 自动向 `IClusterDirectoryGrain` 心跳注册 `OuterSilo` 节点与所持有网关的连接路由；当本 Silo 上未找到目标 `gatewayNodeId` 直连时记录 `Warning` 告警（`LocalPeerMissWarnings`）并经 `RelayPushSinglePlayer` (`109`) / `RelayPushMultiPlayer` (`110`) 自动跨 Silo 转发至持连 Silo。
- **`Pixiu.Outer.Host` 可插拔集群扩展**：通过 `PixiuOuterNodeConfig.ClusteringProvider`（内置 `Localhost` / `Development` / `StaticPrimary`）、`PrimarySiloHost`/`PrimarySiloPort`/`ClusteringConnectionString` 配合 `OuterSiloBuilderExtensions.ConfigurePixiuClustering` / `IOuterSiloClusteringConfigurator` 或 `OuterHostBootstrap.BuildHost(...)` 委托即可接入自定义 Orleans 集群存储，未知提供程序名将在启动期立即 Fail-Fast。
- **内置通用 Grain**：
  - `IClusterDirectoryGrain`：集群节点与场景/网关接入路由目录中心；内置 `RegisterGrainTimer` 定时巡检并自动驱逐失联僵尸节点、关联场景路由与网关路由（通过 `ClusterDirectoryOptions` 配置 `EvictionSweepInterval` 与 `StaleNodeTimeout`）。
  - `ISessionAnchorGrain`：玩家在线会话锚点（记录当前所在网关与场景，支持跨服定向推送与全服广播）
  - `ISettlementConsumerGrain`：消费战斗服 WAL 批次并执行精确一次结算（业务只需实现 `ISettlementEventProcessor`）
  - `IScheduledJobCoordinatorGrain`：全服/分区单点定时任务与运营活动协调器（托管 `CalendarScheduler` + `ActivityPhaseMonitor`，多 Silo 绝不重复触发，业务只需在 DI 注册 `IGlobalScheduledJobExecutor`）
- **通用 C# 客户端 SDK（`Pixiu.Client`，原生支持强类型单向发送与高并发 RPC `RequestAsync`）**：
  ```csharp
  using Pixiu.Client;

  await using var client = new PixiuGameClient(new PixiuClientOptions
  {
      Protocol = protoOpts,
      DefaultRequestTimeout = TimeSpan.FromSeconds(10),
  });
  await client.ConnectTcpAsync("127.0.0.1", 20481); // 或 ConnectWebSocketAsync(new Uri("wss://..."))
  client.QueueStatusChanged += q => Console.WriteLine($"排队中：第 {q.Position}/{q.TotalQueued} 位");
  var auth = await client.AuthenticateByRoleIdAsync(roleId);

  // 强类型零反射单向发送与基于 MessageId 自动配对的异步并发 RPC 请求：
  await client.SendAsync(new FastMoveReq { MoveX = 12f, MoveY = 8f });
  ShopBuyRes buyRes = await client.RequestAsync<ShopBuyReq, ShopBuyRes>(new ShopBuyReq { ItemId = 101, Count = 1 });

  // 断线 15s 内绿色通道免排队无缝重连：
  var resumed = await client.ReconnectTcpAsync("127.0.0.1", 20481);
  ```
- **业务协议挂载与 AOP 拦截**：直接在处理器方法贴 `[PixiuHandler]` 并通过生成的 `services.Add{Handler}OuterHandlers()`（或 `registry.RegisterGeneratedOuterHandlers(...)`）零样板注册；如需全局慢调用打点、异常转统一错误码回包或单协议紧急熔断，实现 `IOuterPacketFilter` 注入 Silo DI 即可（跨 Silo `PixiuTraceContext.CurrentTraceId` 已自动恢复）。

---

## 九、Linux 生产部署与带宽容量参考

### 1. 宿主机 vs Docker 分层建议
| 组件 | 推荐落点 | 关键要求 |
| :--- | :--- | :--- |
| **`Pixiu.Gateway.Host`**（NativeAOT ~5MB） | **宿主机 `systemd`（首选）** 或 Docker `--network=host` | 严禁走 Docker 默认 `bridge` NAT（防 `nf_conntrack` 丢包与丢失客户端真实 IP 导致 `IpRateLimiter` 失效） |
| **`Pixiu.Battle.Host`**（NativeAOT ~3.7MB） | **大世界：宿主机 `systemd`**；弹性副本：Docker `--network=host` + `--cpuset-cpus` | 禁止紧配 `--cpus` 引发 CFS 限流卡帧；`FileWalOutbox` 必须挂载宿主机本地 NVMe 盘 |
| **`Pixiu.Outer.Host`**（Orleans 10） | **Docker / K8s**（`network_mode: host` 或 Pod 直通 CNI） | 40 核机器上务必配 `cpuset` + `mem_limit`（或 `DOTNET_GCHeapCount` / `DOTNET_GCHeapHardLimit`）防止 ServerGC 默认开 40 个堆吃爆内存 |
| **PostgreSQL / Redis** | 独立宿主机裸盘或云托管 | Redis 务必设 `maxmemory`；PG 配 `checkpoint_completion_target=0.9` 并做异地冷备 |
| **Prometheus / Grafana / HttpApi** | Docker Compose | 拉取网关 `/metrics` 端点 |

### 2. 单机部署参考（以 40 核 64G + 宿主机 PG/Redis 为例）
- **推荐进程数**：**1 个网关（绑 8 核）+ 2~3 个战斗服（主城 4C + 大世界/大型团战活动 4C + 副本 4C）+ 1 个 Orleans Silo（绑 8 核，限 12G 内存）**。
- **典型 MMO 同屏广播带宽参考**（高频位移同步 + 网关合包）：
  - **30M 带宽**：常规写法稳扛 **~950~1,100 人**；业务层做 `BatchMove`/`BatchDamage` 合帧 + 严格屏内 AOI 后，平时可稳扛 **~1,500 人**（高密度大型活动限 100 人同屏时全服稳扛 **~1,200 人**）。
  - **2,000 ~ 3,000 人在线（高密度大型活动限 200 人同屏）**：建议配置 **100M ~ 200M**（或按流量计费拉 200M~300M 峰值上限）。

---

## 十、基座实测性能基准速查表（完整条件披露）

> 测试环境：Windows 11 专业版（`10.0.26300`）、`.NET 11.0.100`（Server GC）、Intel Core i9-14900HX（24C/32T），`1.3.2` 全仓库 **`net10.0` 与 `net11.0` 双运行时各 176/176 测试通过**（含纯 C# `PixiuKcpEngine` ↔ 官方原版 C `skywind3000/kcp` v1.7 `ikcp.c` 跨实现 P/Invoke 互操作及多代际 AEAD 自动 Rekey 验证），双端真 NativeAOT 发布 **0 条 `IL2xxx`/`IL3xxx` 警告、0 托管 `Host.dll` 残留**。完整原始日志与一键复现命令见 [`../benchmarks/results/win11-local-1.3.0.txt`](../benchmarks/results/win11-local-1.3.0.txt) 与 [`../benchmarks/README.md`](../benchmarks/README.md)。

| 模块 / 场景 | 拓扑与加密限定条件 | 实测吞吐 / 耗时 | 窗口 GC 与精确 `B/op` |
| :--- | :--- | :--- | :--- |
| `Pixiu.Gateway.Host` / `Battle.Host` 真 NativeAOT | `win-x64`（`0` 托管 `Host.dll`，PE64 原生头校验） | **~6.9 MB** / **~4.1 MB** | 单文件零运行时依赖 |
| TCP 500 并发 — Plain 明文对照 | `127.0.0.1` 同进程环回，`CRC32 + NoOp`，`4s` | **51,775 rt/s**（P50 `8.47 ms`，建连 `63.8 ms`） | `4s GC=(2/1/0)` · **`417 B/rt`** *(含客户端)* |
| TCP 500 并发 — LCG-XOR 混淆对照 | `127.0.0.1` 同进程环回，`CRC32 + LcgXor` *(非密码学加密)*，`4s` | **52,440 rt/s**（P50 `8.03 ms`，建连 `51.7 ms`） | `4s GC=(1/0/0)` · **`410 B/rt`** *(含客户端)* |
| **TCP 500 并发 — 生产级 AES-256-GCM** | `127.0.0.1` 同进程环回，**`HMAC 票据 + ECDH(P-256)+HKDF + AES-256-GCM(+16B Tag)`**，`4s` | **51,596 rt/s**（P50 `8.54 ms`，500 次 ECDH 握手 `993.2 ms`） | `4s GC=(1/0/0)` · **`531 B/rt`** *(含客户端)* |
| **TCP 200 并发 — AES-256-GCM Soak** | `127.0.0.1` 同进程环回，`ECDH + AES-256-GCM`，`6s` | **109,177 rt/s**（RSS `113.7 MB`，`0` 错误） | `6s GC=(18/6/3)` · **`556 B/rt`** *(含客户端)* |
| `ws://` 200 并发 / `wss://` TLS 1.3 100 并发 | `127.0.0.1` 同进程环回，`4s` | **105,276 rt/s** / **136,028 rt/s** | **`538 B/rt`** / **`534 B/rt`** *(含客户端)* |
| `ws://` 下行分片合包突发（200 人 × 100 帧） | `127.0.0.1` 同进程环回，`20,000` 帧 | **1,068,810 frames/s**（`18.71 ms` 排空） | **20.30×** 合包比（`985` 批） |
| **自研 `PixiuKcpEngine` 60 并发** | `0ms/0%` vs **`40ms RTT + 12% 双向丢包`** | **52,053 rt/s** / **679 rt/s**（12% 双向丢包 P50 `62.60 ms`） | KCP 状态机内核 **`0.0 B/op`** |
| **`DualRingGridAoi` 极限同格 `mapSpread=0`** | 单线程内核，**100 / 200 / 500 实体 100% 同格重叠**（含 20% 怪物观察者） | **`0.073` / `0.271` / `1.825 ms/tick`**（500 实体 P99 `3.489 ms`） | **`0.0 B/tick`** |
| **GAS-Lite 四大原语全链路混战** | 单线程 NativeAOT，500 玩家 + 1,000 怪物 + 161 活跃弹道 @ 20Hz | **Avg `0.493 ms` / P99 `0.876 ms`** | **`0.0 B/tick`**（`GC=0/0/0`） |
| 算法微基准：`Snowflake` / `AliasSampler` / `Geometry2D` / `HFSM` | 单线程稳态核心 | **35.32M** / **176.12M** / **526.59M** / **28.86M op/s** | 全部 **`0.00 B/op`** |
