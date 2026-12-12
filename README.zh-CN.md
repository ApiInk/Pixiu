<div align="center">

# Pixiu `/ˈpiːʃjuː/`（貔貅）

**NativeAOT 多协议实时边缘/战斗热路径 · Orleans 10 事务级资产安全基座**

*100% 业务无关的 `.NET 10 (LTS)` 与 `.NET 11` 双目标框架混合分布式游戏后端基座：融合 **NativeAOT** 零反射网络/战斗引擎与 **Microsoft Orleans 10** 有状态虚拟 Actor 集群。*

[**English**](README.md) | [**简体中文**](README.zh-CN.md) | [**中文 Wiki 手册**](docs/Pixiu-Wiki使用手册.md) | [**English Wiki**](docs/Pixiu-Wiki.en.md) | [**可复现基准**](benchmarks/README.md) | [**变更日志**](CHANGELOG.md)

[![NuGet](https://img.shields.io/nuget/v/Pixiu?logo=nuget&label=NuGet&color=004880)](https://www.nuget.org/packages/Pixiu)
[![NuGet Downloads](https://img.shields.io/nuget/dt/Pixiu?logo=nuget&label=Downloads&color=004880)](https://www.nuget.org/profiles/ApiInk)
[![TFM](https://img.shields.io/badge/.NET-10.0%20LTS%20%7C%2011.0-512BD4?logo=dotnet)](https://dotnet.microsoft.com/)
[![NativeAOT](https://img.shields.io/badge/NativeAOT-0%20Warnings-success)](#实测性能基准完整条件披露)
[![Orleans](https://img.shields.io/badge/Orleans-10.0-68217A)](https://learn.microsoft.com/dotnet/orleans/)
[![Tests](https://img.shields.io/badge/Tests-145%2F145%20Dual--TFM-brightgreen)](#本项目已验证范围与已知工程边界证据地图)
[![License](https://img.shields.io/badge/License-Apache%202.0-blue.svg)](LICENSE)

</div>

---

## 为什么选择 Pixiu（貔貅）？

`Pixiu` 将传统宣传口号收敛为每一项均可查证代码、配置条件与自动化单测的工程机制：

- **NativeAOT 实时网络与战斗热路径**：`TCP` / `UDP` / **100% 自研洁净室零 GC `PixiuKcpEngine`** / `WebSocket(WSS)` 四协议同进程网关、Sparse-Set ECS、支持全实体类别观察者（玩家/NPC/宠物/观战）的双环迟滞 AOI 与三级因果同步，全部支持真 **NativeAOT** 单文件编译（CI 强制校验 **0 条 `IL2xxx`/`IL3xxx` 裁剪警告**、**0 托管 `Host.dll` 残留**及 ELF64/PE64 原生文件头）。
- **分级持久性 WAL 与单库本地事务精确一次结算**：`FileWalOutbox` 与 `SegmentedWalOutbox` 底层采用无用户态缓冲的 `SafeFileHandle`（`RandomAccess.Write`）直写 OS 页缓存，消除 `SIGKILL` / `kill -9` 强杀丢尾；通过 `WalDurabilityMode`（进程崩溃安全 / 批量组提交 `fsync` / 逐条落盘 `fsync` + POSIX 父目录 `fsync`）将**至少一次（At-Least-Once）**事件投递与 L1 `IdempotencyLedger` 热缓存、**L2 单库本地事务唯一约束**（`AdoNetTransactionalInbox` / `AdoNetTransactionalSettlementProcessorBase`，`ON CONFLICT DO NOTHING` / `INSERT OR IGNORE`）结合，在重复投递、Grain 重启与窗口溢出下实现**单库资产精确一次生效（Exactly-Once Effect）**（跨库/跨聚合交易需在业务层收口至单库事务或引入 TCC/Saga 补偿协议）。
- **`net10.0` (LTS) + `net11.0` 双目标长期支持与单包开箱体验**：全系框架库同时编译并测试通过 **`.NET 10.0`（LTS 长期支持至 2028-11）** 与 **`.NET 11.0`（STS）**。安装 **`Pixiu`** 1 个懒人包即可获得完整 Pure-AOT 能力与源生成器（**0 个 `Orleans` 或 `Google.Protobuf` 运行时依赖**），仅在 Orleans Silo 宿主工程按需加引 `Pixiu.Outer.Orleans`。

---

## 30 秒实时可视化竞技场 Showcase（零 Nginx）

<p align="center">
  <img src="docs/assets/showcase.gif" alt="Pixiu 30 秒实时可视化竞技场 — 500 实体双环迟滞 AOI、Sector2D/Obb2D 零 GC 几何判定、实时遥测与无感重连" width="100%" />
</p>

网关内置 `MonitoringHttpServer` 直接在 **`http://localhost:15000/demo`** 托管单文件 HTML5 Canvas 界面，直观验证双环迟滞 AOI 波纹、UDP 移动 vs TCP 必中光束（`Sector2D` & `Obb2D`）、500 实体高密度同屏、0%~30% 弱网丢包模拟与 15s 免排队无缝重连：

```bash
# 方式 A — Docker Compose 一行启动（本机无需安装 .NET SDK）
docker compose up --build

# 方式 B — 源码直接运行（支持 .NET 10 或 .NET 11 SDK）
dotnet run --project samples/Pixiu.Showcase.Arena -c Release
```

---

## 架构总览

```mermaid
flowchart LR
    Client["游戏客户端\nTCP / UDP / KCP / WS(S)"] --> GW["Pixiu.Gateway.Host (NativeAOT)\n• 默认拒绝鉴权 + HMAC 票据 + ECDH-HKDF\n• 14B 帧头 + AES-256-GCM + 防重放\n• 登录削峰排队 + 双通道 MTU 合包\n• OpenTelemetry + 300s 环形监控"]
    GW -->|"BattlePlaneBridge\nInternalRpc (13000..15999)"| Battle["Pixiu.Battle.Host (NativeAOT)\n• Sparse-Set Lite-ECS (单场景单线程)\n• 全类别观察者双环 AOI + 三级因果同步\n• GAS-Lite 战斗管线 + A* 寻路反作弊\n• 无缓冲 IWalOutbox + WalOutboxRelay"]
    GW -->|"OuterPlaneBridge\nInternalRpc (10000..12999, 16000+)"| Outer["Pixiu.Outer.Host (Orleans 10 Silo)\n• OuterIngressServer\n• ClusterDirectoryGrain + WorkerId 租约\n• SessionAnchorGrain + IOnlineRoleTracker\n• SettlementConsumerGrain"]
    Battle -->|"WAL 至少一次可靠投递"| Outer
    Outer -->|"本地 DB 事务 + Unique(event_id)"| DB[("PostgreSQL / SQLite / MySQL")]
```

### 为什么采用「NativeAOT + Orleans 10」混合架构？

| 核心维度 | 纯 Actor 全栈（全部塞进 Orleans） | 纯原生裸写全栈（全链路手撸无 Actor） | **Pixiu 混合架构（`NativeAOT` + `Orleans 10`）** |
| :--- | :--- | :--- | :--- |
| **20~60Hz 实时战斗与高密度同屏抖动** | 大托管堆 GC 与跨 Grain 序列化在百人同屏突发时易引发尾延迟尖刺 | 帧耗时稳定、延迟低 | **热路径 NativeAOT 独立进程**（AOI/ECS/KCP 核心稳态 `0 B` 堆分配，4~7 MB 单文件） |
| **玩家资产并发与幂等安全** | 单角色 Grain 天然串行免除手工锁竞态 | 需手写大量分布式锁与缓存一致性，极易出并发刷道具或死锁 Bug | **Orleans 10 虚拟 Actor 串行 + `AdoNetTransactionalInbox` 数据库唯一约束事务兜底** |
| **故障隔离与依赖纯净度** | 战斗算力洪峰与账务系统共享同一托管堆 | 耦合度高、扩缩容笨重 | **零 `Orleans.Client` 耦合**，经 28B `InternalRpc` 与 `IWalOutbox` 异步桥接 |

---

## 核心特性

- **NativeAOT 多协议边缘网关（`Pixiu.Gateway`）**：`TCP` / `UDP` / **100% 自研洁净室零 GC `PixiuKcpEngine`**（$O(1)$ 序列号环形槽位表 + `ArrayPool` 载荷租借 + 栈上多帧合包，已通过与官方原版 C `skywind3000/kcp` v1.7 `ikcp.c` 的真跨实现 P/Invoke 互操作实证）/ `WebSocket(WSS)` 同进程共存；**默认安全关闭（`AllowInsecureDevAuth = false`）**，内置 `HmacTicketGatewayAuthenticator` 常量时间验签 + `ECDH (NIST P-256) + HKDF-SHA256` 前向安全会话密钥协商（零明文密钥/种子/重连令牌上网）；上下行方向域隔离 `AES-256-GCM` AEAD（Bit 31 彻底隔离服务端主动推送与客户端回包序号、AEAD 强制防重放、`RekeyNotify 1012`/`RekeyAck 1013` 无感自动 `HKDF-SHA256` 密钥轮换与硬上限熔断围栏）+ 15s 免排队无缝重连；128 位令牌绑定 UDP 副通道卸载、MTU 硬切分微合包、3 级 QoS、`LoginAdmissionController` 开服排队、OpenTelemetry `ActivitySource`/`Meter` 与 Prometheus `/metrics`。
- **NativeAOT 通用仿真、全观察者 AOI 与 GAS-Lite 战斗引擎（`Pixiu.Battle`）**：代际句柄 Sparse-Set Lite-ECS；支持任意 `EntityKind`（玩家/NPC/怪物/宠物/观战镜头）作为观察者的稠密槽位双环迟滞 AOI（稳态 `0.0 B/tick`）；三级因果同步；**零 GC GAS-Lite 技能管线**（`AbilityTimelineRunner` + 多充能 `ChargeCooldownTable`、`SpatialTargetQuery`、防穿模 `ProjectileArena`、FIFO `DamageShieldBar`、带递归硬熔断的 `CombatHookPipeline`）；哈希时间轮与日历 Cron/懒重置/活动窗口调度；零 GC A* 寻路反作弊。
- **分布式控制面与分级防丢持久化（`Pixiu.Core`）**：28B 多路复用 `InternalRpc`、防脑裂 `LeasedSnowflakeIdGenerator`（集群租约分配 + 启动撞号检测 + 到期 `10s` 强制隔离冷却 + 分区失联无锁熔断）、`OwnerEpoch` CAS 场景路由、带不可逆提交点语义的 `SceneHandoffCoordinator`、`WriteBehindStore`、无缓冲 `FileWalOutbox`/`SegmentedWalOutbox`、`WalOutboxRelay` 与 `AdoNetTransactionalInbox`。
- **零耦合 Orleans 10 外围业务集群（`Pixiu.Outer.Orleans`）**：`OuterPlaneBridge` <-> `OuterIngressServer`、支持 `IClusterDirectoryStateStore` 跨 Silo 故障切换状态恢复的 `ClusterDirectoryGrain`、`SessionAnchorGrain`、`InMemoryOnlineRoleTracker`（含 `VerifyViaSessionAnchorOnLocalMiss` 跨 Silo 二次核验）、`SettlementConsumerGrain` + `AdoNetTransactionalSettlementProcessorBase` 与 `ScheduledJobCoordinatorGrain`。
- **防 DoS 加固 Roslyn 源生成器与 `.proto` 零漂移绑定（`Pixiu.Generators` + `Pixiu.Protobuf.Bindings`）**：`[PixiuBinary]` 内置伪造大数组长度 LOH 放大 DoS 预校验（`MinElementWireBytes`）、`> 65535` 溢出拦截与 `MaxDecodeDepth = 32` 递归熔断；编译期 `.proto` / `.desc` / `pixiu.proto.json` 自动生成 `[assembly: PixiuMessage]`；零耦合条件生成 Orleans Outer 强类型绑定（`ValueTask<TRes>`、`OuterPacketContext`、`IOuterPacketFilter`、`Add*OuterHandlers()`）；`ProtoRouteTable.Merge` 与 `PixiuGameClient.RequestAsync<TReq, TRes>`。

---

<a id="本项目已验证范围与已知工程边界证据地图"></a>
## 本项目已验证范围与已知工程边界（证据地图）

拒绝模糊的绝对化营销词，下表逐项列出**本仓库自动化测试已实证的边界**以及**生产落地必须配合的限定条件**：

### 1. 工程承诺、生效条件与代码/测试证据对照表

| 能力域 | 精确工程契约与生效前提条件 | 仓库内可查证测试与代码证据 |
| :--- | :--- | :--- |
| **单库精确一次结算 vs 跨库交易边界** | • **默认接线说明**：开箱即用宿主与脚手架默认注入内存 `RingBufferBattleEventSink`（含 `OverwrittenCount` 溢出计数）与占位 `DefaultSettlementEventProcessor` 以便零数据库体验；生产资产落库**必须显式接入** `IWalOutbox` + `WalOutboxRelay` + `AdoNetTransactionalSettlementProcessorBase`。<br>• **事件传输层**（`IWalOutbox` + `WalOutboxRelay`）为**至少一次（At-Least-Once）**投递；**单库资产结算层**通过 L1 `IdempotencyLedger` + **L2 [`AdoNetTransactionalInbox`](src/01.Framework/Pixiu.Core/Persistence/AdoNetTransactionalInbox.cs)** 同事务 `UNIQUE(event_id)` 实现**单库精确一次生效（Exactly-Once Effect）**。<br>• **明确边界**：`WAL + Inbox` **不等同于分布式 ACID 事务**；跨分库/跨聚合交易（如玩家 A ↔ B 跨库交易）仍需单库收口或 TCC/Saga 预留补偿。 | [`WalDurabilityAndTransactionalInboxTests.cs`](tests/Pixiu.Tests/Persistence/WalDurabilityAndTransactionalInboxTests.cs)（真实 SQLite 覆盖重复投递、Grain 重启、L1 窗口溢出与事务中途异常回滚 4 条路径零双入账） |
| **WAL 进程崩溃安全 vs 物理断电安全** | 取决于 [`WalDurabilityMode`](src/01.Framework/Pixiu.Core/Persistence/WalOutboxAndIdempotency.cs) 配置：<br>• `ProcessCrashSafe` *(默认)*：无缓冲 `RandomAccess.Write` 直写 OS 页缓存——**进程崩溃或 `kill -9` 强杀零丢尾部**，但整机物理断电可能丢失 OS 尚未刷盘的脏页；<br>• `GroupCommit`：`WalOutboxRelay` 每批次集中调用 `Flush(flushToDisk: true)`——兼顾高吞吐与批量级断电边界；<br>• `FsyncEveryWrite`：每次 `Append` 强制物理盘 `fsync` + 压缩替换后执行 POSIX 父目录 `fsync`——单条已返回记录具备完整断电持久性（吞吐受限于磁盘物理 IOPS）。任何撕裂尾均在启动恢复时经 CRC32 自动校验并安全截断。 | [`WalDurabilityAndTransactionalInboxTests.cs`](tests/Pixiu.Tests/Persistence/WalDurabilityAndTransactionalInboxTests.cs)（真实子进程追加 555 条记录后 `Process.Kill()` 强杀 100% 恢复 + 撕裂尾注入截断自愈） |
| **接入鉴权、AEAD 域隔离与自动 Rekey** | • `GatewayOptions.AllowInsecureDevAuth` 默认 **`false`**（拒绝无鉴权裸奔）；`LcgXorPacketCipher` **仅为混淆，绝非密码学加密**。<br>• 启用 `AesGcmPacketCipher`（`ECDH P-256 + HKDF-SHA256`）后，Bit 31（`0x8000_0000`）隔离服务端主动推送与客户端回包序号、无条件强制开启 `ReplayWindow64`、`RekeyNotify(1012)`/`RekeyAck(1013)` 在 `AeadRekeyThreshold` 处无感轮换会话密钥，并在 `AeadHardSequenceLimit` 熔断断连绝不回绕 Nonce。 | [`CleanRoomKcpAndSecurityTests.cs`](tests/Pixiu.Tests/TransportAndSecurity/CleanRoomKcpAndSecurityTests.cs)（原始 TCP 抓包零明文密钥、Bit-31 与强制防重放拦截、多代际无丢包自动 Rekey 与硬上限熔断验证） |
| **KCP 跨实现真实互操作验证** | 纯 C# 自研零 GC `PixiuKcpEngine` 在测试期现场编译官方 MIT 原版 C **`skywind3000/kcp` v1.7 (`ikcp.c`)**（仅存于 `tests/`，绝不进入任何 `Pixiu.*` NuGet 包）进行真实双向 P/Invoke 互操作验证。 | [`NativeKcpInteropTests.cs`](tests/Pixiu.Tests/TransportAndSecurity/NativeKcpInteropTests.cs)（C# ↔ 官方 C `ikcp.c`：25% 丢包/重复/乱序 + 24 KB 18 分片消息模式、32 KB 丢包流模式、双向零窗口 `WASK(83)`/`WINS(84)` 恢复） |
| **分布式脑裂围栏、故障切换与雪花 ID** | • 多节点雪花 ID 全局不撞号的前提是使用 `LeasedSnowflakeIdGenerator`（接入 `OrleansWorkerIdLeaseProvider` 或外部存储），具备启动撞号拒绝（`strictPreferred`）、租约到期 `10s` 强制隔离冷却（大于回拨容忍 + 逻辑借位上限）与分区失联无锁熔断。<br>• 多 Silo 部署下，必须为 `ClusterDirectoryGrain` 注入共享持久化存储 [`IClusterDirectoryStateStore`](src/05.OuterCluster/Pixiu.Outer.Abstractions/OuterContracts.cs)（对接 Redis/DB），确保承载目录的 Silo 宕机切换后 `SceneRoute.OwnerEpoch` 与 `WorkerId` 租约零丢失。 | [`ClusterChaosAndAoiTests.cs`](tests/Pixiu.Tests/Cluster/ClusterChaosAndAoiTests.cs)（双 Silo 集群 + `DeterministicTcpChaosProxy` TCP 黑洞分区 + 杀 Silo 故障切换 + `OwnerEpoch` CAS + `SceneHandoffCoordinator` Phase 4/5 故障注入） |
| **源生成器安全与防 DoS 边界** | `[PixiuBinary]` 在分配数组/`List<T>` 前按 `count * MinElementWireBytes` 校验剩余报文长度（阻断单包伪造 `65535` 触发 LOH 内存放大 DoS），集合超 `65535` 显式抛 `InvalidDataException` 拒绝静默截断，嵌套类型限制 `MaxDecodeDepth = 32`。 | [`GeneratorHardeningAndFuzzTests.cs`](tests/Pixiu.Tests/Generators/GeneratorHardeningAndFuzzTests.cs)（1,000 次随机消息往返属性测试 + 30 组随机协议编译 + 2,000 次畸形字节流/语法 Fuzz） |
| **真 NativeAOT 与双框架 CI 门禁** | 开启 `TreatWarningsAsErrors=true`，CI 在 **`net10.0` 与 `net11.0` 双运行时**执行全部 **145 项测试**并上传 `.trx` 报告；显式带 `-r linux-x64` / `-r win-x64` 发布双宿主，强制断言 `0` AOT 警告、产物目录**不存在托管 `Host.dll`**、校验 ELF64/PE64 原生魔数与二进制体积并写入构建摘要。 | [`.github/workflows/ci.yml`](.github/workflows/ci.yml) & [`.github/workflows/publish-nuget.yml`](.github/workflows/publish-nuget.yml) |

### 2. 已知架构边界与使用注意
1. **单场景实例单线程 Tick**：单个 `EcsSceneInstance` 在单条逻辑线程内无锁确定性推进，不能将同一场景的 ECS 计算自动分散到几十个 CPU 核心；横向扩展依靠多场景/多线分片、多 `BattleNodeServer` 节点与场景迁移。超大规模单场景集中混战（数百至上千人同图混战）仍受单线程算力与广播带宽约束，需由业务层按玩法策略设计同屏策略并开展专项压测。
2. **不内置跨库分布式 ACID 事务**：`IWalOutbox` + `AdoNetTransactionalInbox` 保证事件“至少一次投递”与“单库本地事务精确一次生效”；跨分库/跨玩家双聚合原子交易仍需业务层采用单库收口或 TCC/Saga 预留补偿协议。
3. **内网控制面网络信任假设**：`InternalRpc`（`Gateway <-> Battle <-> Outer`）与 `MonitoringHttpServer` 设计运行于受控内网 VPC / 环回网络，未内置双向 mTLS，**严禁直接暴露于公网**（详见 [SECURITY.md](SECURITY.md)）。
4. **仓库默认基准为单机环回**：随仓归档的 [`benchmarks/results/win11-local-1.3.0.txt`](benchmarks/results/win11-local-1.3.0.txt) 为单机 `127.0.0.1` 环回实测（压测客户端协程与服务端共享主机 CPU 核心与进程 GC 统计）；跨云主机双 VM 物理隔离压测与 24h+ `--mode soak` 长稳测试方法详见 [`benchmarks/README.md`](benchmarks/README.md)。

---

## 快速上手

> **环境要求**：安装 **`.NET 10.0 SDK`（LTS）** 或 **`.NET 11.0 SDK`**。

```bash
# 1. 安装 Pure-AOT 懒人全能总包（适用于网关、战斗服、客户端、合服单进程）
dotnet add package Pixiu

# （可选）仅在 Orleans 10 外围业务 Silo 宿主工程追加引用：
dotnet add package Pixiu.Outer.Orleans

# 2. 或使用 dotnet new 脚手架 10 秒生成工程骨架
dotnet new install Pixiu.Templates
dotnet new pixiu-demo -n MyPixiuDemo
```

---

## 全系 9 包矩阵（锁步版本 `1.3.2` · 双目标框架 `net10.0` + `net11.0`）

| 序号 | NuGet PackageId | 最新版本 | 包含内容与适用进程 | AOT |
| ---: | :--- | :---: | :--- | :---: |
| 0 | [**`Pixiu`**](https://www.nuget.org/packages/Pixiu) *(一站式懒人包)* | [![NuGet](https://img.shields.io/nuget/v/Pixiu.svg)](https://www.nuget.org/packages/Pixiu) | **Pure-AOT 全栈聚合**：传递 `Core` + `Gateway` + `Battle` + `Client` + `Protobuf.Bindings` + `Generators`（0 Orleans/Protobuf 运行时依赖） | ✅ |
| 1 | [**`Pixiu.Core`**](https://www.nuget.org/packages/Pixiu.Core) | [![NuGet](https://img.shields.io/nuget/v/Pixiu.Core.svg)](https://www.nuget.org/packages/Pixiu.Core) | 四协议传输（含自研零 GC `PixiuKcpEngine`）、帧编解码/AEAD/ECDH-HKDF、`InternalRpc`、OpenTelemetry/AdminHttp/审计、雪花租约、分级 WAL + `AdoNetTransactionalInbox`、算法与时间调度 + `Pixiu.Generators` | ✅ |
| 2 | [**`Pixiu.Gateway`**](https://www.nuget.org/packages/Pixiu.Gateway) | [![NuGet](https://img.shields.io/nuget/v/Pixiu.Gateway.svg)](https://www.nuget.org/packages/Pixiu.Gateway) | 多协议双平面边缘网关、`HmacTicketGatewayAuthenticator`、开服削峰排队、维护白名单优雅摘流与自动服务发现 | ✅ |
| 3 | [**`Pixiu.Battle`**](https://www.nuget.org/packages/Pixiu.Battle) | [![NuGet](https://img.shields.io/nuget/v/Pixiu.Battle.svg)](https://www.nuget.org/packages/Pixiu.Battle) | Sparse-Set ECS、全类别观察者双环 AOI、三级因果同步、GAS-Lite 技能管线、通用战斗原语与 A* 反作弊 | ✅ |
| 4 | [**`Pixiu.Outer.Abstractions`**](https://www.nuget.org/packages/Pixiu.Outer.Abstractions) | [![NuGet](https://img.shields.io/nuget/v/Pixiu.Outer.Abstractions.svg)](https://www.nuget.org/packages/Pixiu.Outer.Abstractions) | Orleans 10 Grain 契约、`IClusterDirectoryStateStore` 与 `AdoNetTransactionalSettlementProcessorBase` | JIT |
| 5 | [**`Pixiu.Outer.Orleans`**](https://www.nuget.org/packages/Pixiu.Outer.Orleans) | [![NuGet](https://img.shields.io/nuget/v/Pixiu.Outer.Orleans.svg)](https://www.nuget.org/packages/Pixiu.Outer.Orleans) | `OuterIngressServer`、内置通用 Grain、`OrleansWorkerIdLeaseProvider` 与 `InMemoryOnlineRoleTracker` | JIT |
| 6 | [**`Pixiu.Client`**](https://www.nuget.org/packages/Pixiu.Client) | [![NuGet](https://img.shields.io/nuget/v/Pixiu.Client.svg)](https://www.nuget.org/packages/Pixiu.Client) | 零反射 C# 客户端 SDK（`AuthenticateWithTicketAsync` ECDH+AEAD、并发 `RequestAsync`、排队回调与 15s 自动重连） | ✅ |
| 7 | [**`Pixiu.Protobuf.Bindings`**](https://www.nuget.org/packages/Pixiu.Protobuf.Bindings) | [![NuGet](https://img.shields.io/nuget/v/Pixiu.Protobuf.Bindings.svg)](https://www.nuget.org/packages/Pixiu.Protobuf.Bindings) | 编译期 `.proto` / `.desc` / `pixiu.proto.json` 零漂移 `[assembly: PixiuMessage]` 绑定生成器（已内置于 `Pixiu`） | ✅ |
| 8 | [**`Pixiu.Templates`**](https://www.nuget.org/packages/Pixiu.Templates) | [![NuGet](https://img.shields.io/nuget/v/Pixiu.Templates.svg)](https://www.nuget.org/packages/Pixiu.Templates) | `dotnet new` 脚手架：`pixiu-demo`、`pixiu-gateway`、`pixiu-battle`、`pixiu-outer` | — |

---

<a id="实测性能基准完整条件披露"></a>
## 实测性能基准（完整限定条件披露）

> **测试硬件与环境**：Windows 11 专业版（`10.0.26300`）、`.NET 11.0.100`（Server GC）、**Intel Core i9-14900HX（24 物理核 / 32 逻辑线程）**、`31.6 GB` 内存。  
> **原始输出与一键复现命令**：[`benchmarks/results/win11-local-1.3.0.txt`](benchmarks/results/win11-local-1.3.0.txt) · [`benchmarks/README.md`](benchmarks/README.md)。  
> *口径说明：`InProc Loopback` 网络压测中客户端协程与服务端运行于同一进程，`精确均摊 B/rt`（`GC.GetTotalAllocatedBytes(precise: true)`）包含**压测客户端异步 Socket 状态机 + 服务端**的总分配字节（`64B` 载荷 + `14B` 帧头，统计窗口 `4s`）。*

| 压测套件 / 场景 | 拓扑、加密模式与限定条件 | 实测吞吐 / 延迟（含建连握手） | 窗口 GC 次数与精确 `B/op` |
| :--- | :--- | :--- | :--- |
| **TCP 500 并发 — Plain 明文** | `127.0.0.1` 同进程环回，`CRC32 + NoOp`（开发占位鉴权），`4s` | **51,775 rt/s**（双向 `103,550 pkt/s`，P50 `8.47 ms`，建连 `63.8 ms`） | `4s GC=(2/1/0)` · **`417 B/rt`** *(含客户端)* |
| **TCP 500 并发 — LCG-XOR 混淆** | `127.0.0.1` 同进程环回，`CRC32 + LcgXor` *(仅混淆，非密码学加密)*，`4s` | **52,440 rt/s**（双向 `104,881 pkt/s`，P50 `8.03 ms`，建连 `51.7 ms`） | `4s GC=(1/0/0)` · **`410 B/rt`** *(含客户端)* |
| **TCP 500 并发 — AES-256-GCM** | `127.0.0.1` 同进程环回，**`HMAC 票据 + ECDH(P-256)+HKDF + AES-256-GCM(+16B Tag)`**，`4s` | **51,596 rt/s**（双向 `103,191 pkt/s`，P50 `8.54 ms`，500 次 ECDH 握手 `993.2 ms`） | `4s GC=(1/0/0)` · **`531 B/rt`** *(含客户端)* |
| **TCP 200 并发 — AES-256-GCM Soak** | `127.0.0.1` 同进程环回，`ECDH + AES-256-GCM`，`6s`（`0` 错误） | **109,177 rt/s**（双向 `218,354 pkt/s`，RSS `113.7 MB`，句柄 `1,060`） | `6s GC=(18/6/3)` · **`556 B/rt`** *(含客户端)* |
| **`ws://` 200 并发往返** | `127.0.0.1` 同进程环回，`CRC32 + LcgXor` *(混淆)*，`4s` | **105,276 rt/s**（双向 `210,551 pkt/s`，P50 `1.59 ms`，P99 `6.87 ms`） | `4s GC=(10/1/0)` · **`538 B/rt`** *(含客户端)* |
| **`wss://` TLS 1.3 100 并发往返** | `127.0.0.1` 同进程环回，**TLS 1.3 加密** + `CRC32 + LcgXor`，`4s` | **136,028 rt/s**（双向 `272,055 pkt/s`，P50 `0.52 ms`，P99 `3.83 ms`） | `4s GC=(4/0/0)` · **`534 B/rt`** *(含客户端)* |
| **`ws://` 分片合包广播突发** | `127.0.0.1` 同进程环回，`200 连接 × 100 帧`（`20,000` 帧） | **1,068,810 frames/s**（`18.71 ms` 排空，`20.30×` 合包比） | `985` 次底层 Socket 批写 |
| **自研 KCP (`PixiuKcpEngine`)** | `127.0.0.1` 环回，`60 连接`，`0ms/0%` vs **`40ms RTT + 12% 双向丢包`** | **`52,053 rt/s`**（P50 `1.02 ms`）/ **`679 rt/s`**（12% 双向丢包下 P50 `62.60 ms`） | 状态机内核 **`0.0 B/op`** *(含代理套接字 `1.1~4.6 KB/rt`)* |
| **`DualRingGridAoi` 极限同格 `mapSpread=0`** | 单线程内核，**100 / 200 / 500 实体 100% 叠于同一网格**（80% 玩家 + 20% 怪物观察者） | **`0.073 ms` / `0.271 ms` / `1.825 ms` / tick**（500 实体 P99 `3.489 ms` vs 20Hz `50 ms` 预算） | **`0.0 B/tick`** |
| **GAS-Lite 四大原语混战 Tick** | 单线程 NativeAOT，`500 玩家 + 1,000 怪物 + 161 弹道 @ 20Hz` | **Avg `0.49 ms/tick` / P99 `0.88 ms/tick`** | **`0.0 B/tick`**（`GC=0/0/0`） |
| **NativeAOT 独立原生宿主** | `win-x64`（`<PublishAot>true</PublishAot>`，无托管 `Host.dll`，`0` AOT 警告） | `Gateway.Host`：**~6.9 MB** · `Battle.Host`：**~4.1 MB** | 零 JIT 预热 / 零运行时依赖 |

---

## 文档与工程治理

- **中文完整 Wiki 使用手册**：[docs/Pixiu-Wiki使用手册.md](docs/Pixiu-Wiki使用手册.md)
- **Full English Wiki Manual**：[docs/Pixiu-Wiki.en.md](docs/Pixiu-Wiki.en.md)
- **可复现压测与跨云双 VM 压测指南**：[benchmarks/README.md](benchmarks/README.md)
- **版本变更记录**：[CHANGELOG.md](CHANGELOG.md)
- **API 冻结、双框架支持窗口与参与贡献指南**：[CONTRIBUTING.md](CONTRIBUTING.md)
- **威胁模型与安全漏洞上报策略**：[SECURITY.md](SECURITY.md)

---

## 致谢（Acknowledgments）

`Pixiu` 的架构演进受到以下优秀开源项目的启发与帮助，特此致谢：
- **[SuperSocket](https://github.com/kerryjiang/SuperSocket)**（Apache-2.0，作者 Kerry Jiang）—— 高性能 `.NET` 网络管道过滤器抽象设计启发；
- **[KCP](https://github.com/skywind3000/kcp)**（MIT，作者林伟 / skywind3000）—— 24 字节快速可靠 ARQ 协议规范设计（`PixiuKcpEngine` 基于公开协议规范 100% 洁净室零 GC 自研实现）；
- **[Microsoft Orleans](https://github.com/dotnet/orleans)**（MIT）—— 支撑外围有状态业务集群的分布式虚拟 Actor 运行时。

完整第三方归属声明与 MIT 许可证原文详见 [NOTICE](NOTICE)。

---

## 开源许可（License）

本项目采用官方完整版 [Apache License, Version 2.0](LICENSE) 开源许可证发布，第三方协议与组件归属声明详见 [NOTICE](NOTICE)。
