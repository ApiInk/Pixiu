# Changelog / 变更日志

All notable changes to **Pixiu (貔貅)** are documented in this file.  
本文件记录 **Pixiu（貔貅）** 框架基座每个公开发布版本的核心能力、协议与公共 API 变更。

> **Links / 导航**：[English README](README.md) | [简体中文 README](README.zh-CN.md) | [English Wiki](docs/Pixiu-Wiki.en.md) | [中文 Wiki 手册](docs/Pixiu-Wiki使用手册.md) | [Benchmarks](benchmarks/README.md)
> **Release Discipline / 发布纪律**：Every public release strictly enforces **`git tag (vX.Y.Z)` == NuGet 9-package version (`X.Y.Z`) == `CHANGELOG.md` entry** (verified automatically by `.github/workflows/publish-nuget.yml`), following SemVer 2.0.

---

## [1.3.0] - 2026-12-09（Initial Open-Source Milestone / 首个公开发布开源里程碑）

> **Release Summary / 发布概览**：
> - **9-Package Lock-Step Matrix** (`Pixiu`, `Pixiu.Core`, `Pixiu.Gateway`, `Pixiu.Battle`, `Pixiu.Outer.Abstractions`, `Pixiu.Outer.Orleans`, `Pixiu.Client`, `Pixiu.Protobuf.Bindings`, `Pixiu.Templates`), multi-targeting **`.NET 10.0` (LTS)** and **`.NET 11.0` (STS)**.
> - **Verified Quality Gates**: `<TreatWarningsAsErrors>` (`0` warnings, `0` errors), **`129 / 129` tests passing on both `net10.0` and `net11.0`**, True NativeAOT standalone hosts (**`6.97 MB`** `Pixiu.Gateway.Host.exe` and **`4.09 MB`** `Pixiu.Battle.Host.exe` on `win-x64`, `0` managed `Host.dll`, `0` `IL2xxx`/`IL3xxx` warnings).

### 1. Multi-Protocol NativeAOT Edge Gateway & Production Security (`Pixiu.Core` + `Pixiu.Gateway` + `Pixiu.Client`)
- **Co-Hosted 4-Protocol Transport**: `TCP` / `UDP` / **100% clean-room zero-GC `PixiuKcpEngine`** ($O(1)$ sequence-indexed ring slots, `ArrayPool<byte>` slabs, `stackalloc` datagram coalescing, 24-byte Little-Endian wire compatibility with `skywind3000/kcp`) / pure RFC 6455 `WebSocket` (`ws://` & `wss://` TLS 1.2/1.3, zero ASP.NET dependency).
- **Fail-Closed Authentication & Forward-Secret Key Exchange**: `GatewayOptions.AllowInsecureDevAuth` defaults to `false`; built-in `HmacTicketGatewayAuthenticator` (constant-time `HMAC-SHA256` verification + 128-bit `Nonce` anti-replay cache) + `PixiuGameClient.AuthenticateWithTicketAsync` (`ECDH NIST P-256 + HKDF-SHA256` deriving 256-bit `AES-GCM` session keys with zero plaintext keys/seeds/tokens on wire).
- **Wire Security, QoS & Resilience**: Directional `AES-256-GCM` AEAD (`PacketDirection` nonces) + 64-bit sliding anti-replay window + `Brotli`/`Deflate` payload compression (`>= 256B`); 128-bit token-bound UDP side-channel offloading; MTU-bounded `ShardedOutboundDispatcher` with 3-tier QoS (`Critical` / `Normal` / `Low`); launch-day `LoginAdmissionController` priority queue; 15s queue-exempt seamless session resume; maintenance whitelist & `DrainAndStopAsync`.
- **Zero-Reflection Client SDK (`Pixiu.Client`)**: `TCP` / `WS(S)` transport, `AuthenticateWithTicketAsync`, `SendAsync<T>`, concurrent `RequestAsync<TReq, TRes>`, login queue callbacks, and 15s automatic reconnect.

### 2. Real-Time Simulation, All-Observer Dense AOI & Zero-GC GAS-Lite (`Pixiu.Battle`)
- **Generational Sparse-Set Lite-ECS & Dual-Ring Hysteresis Grid AOI**: Dense slot indexing (`_slots`) + $O(1)$ swap-remove grid buckets supporting arbitrary `EntityKind` observers (players, NPCs, monsters, pets, spectators) with `0.0 B/tick` steady-state allocation (`1.825 ms/tick` at `mapSpread=0` with 500 co-located entities).
- **3-Tier Causal Sync & Zero-GC GAS-Lite Combat Pipeline**: `SyncBroadcastSystem` (`SceneResyncBegin/End` barriers), `AbilityTimelineRunner` + multi-charge/GCD `ChargeCooldownTable` (zero-ghost-frame state-tag interrupts), `SpatialTargetQuery` `Span<T>` AOI+`Geometry2D` selector, swept anti-tunneling `ProjectileArena` + `HitDeduplicator`, FIFO timed `DamageShieldBar`, recursion-bounded `CombatHookPipeline`, layered attributes, Buff/DoT/HoT, hysteresis threat table, and zero-GC A* pathfinding + movement anti-cheat.
- **Zero-GC Algorithms & Scheduling (`Pixiu.Algorithms` + `Pixiu.Scheduling`)**: Lock-free CAS 64-bit / JS-safe 53-bit `SnowflakeIdGenerator` + cluster-leased `LeasedSnowflakeIdGenerator`, `Xoshiro256Rng`, Walker `AliasSampler<T>`, `PrdTracker`, `PityCalculator`, `RankedSkipList`, normalized `AhoCorasickFilter`, `Geometry2D`, `ConsistentHashRing`, Elo/Glicko-2/`ExpandingMatchmaker`, flyweight HFSM, 16-stripe `FastLruCache`, `BloomFilter`, `HashedTimingWheel`, `CronExpression`, `GameResetRule`, and `ActivitySchedule`.

### 3. Distributed Control Plane, Layered WAL & Orleans 10 Outer Cluster (`Pixiu.Core` + `Pixiu.Outer.*`)
- **Layered WAL Durability & End-to-End Transactional Exact-Once Settlement**: Unbuffered `SafeFileHandle` (`RandomAccess.Write`) `FileWalOutbox` (atomic compaction + POSIX parent-directory `fsync`) and `SegmentedWalOutbox` (zero-pause rollover + poison-record evacuation) with configurable `WalDurabilityMode` (`ProcessCrashSafe` / `GroupCommit` / `FsyncEveryWrite`), `WalOutboxRelay` rate-limited pump, `WriteBehindStore` dirty coalescing, and `AdoNetTransactionalInbox` / `AdoNetTransactionalSettlementProcessorBase` (`PostgreSQL`, `SQLite`, `MySQL`, `SQL Server`).
- **Control Plane & Orleans 10 Outer Cluster**: 28B multiplexed `InternalRpc`, `OwnerEpoch` CAS `InMemorySceneDirectory`, commit-point-hardened `SceneHandoffCoordinator`, zero-`Orleans.Client`-coupling `OuterPlaneBridge` <-> `OuterIngressServer`, `ClusterDirectoryGrain` (with pluggable `IClusterDirectoryStateStore` & `WorkerId` leases), `SessionAnchorGrain`, `InMemoryOnlineRoleTracker` (with `VerifyViaSessionAnchorOnLocalMiss`), `SettlementConsumerGrain`, and `ScheduledJobCoordinatorGrain`.
- **Observability & Hot Config**: Standard `.NET` `ActivitySource("Pixiu")` & `Meter("Pixiu.Network")` OpenTelemetry bridge, embedded 300s ring telemetry, Prometheus `/metrics`, `MonitoringHttpServer` (`AdminHttp`), rolling JSONL audit logs, `ConfigSnapshotStore<T>`, and layered `PixiuNodeConfigLoader`.

### 4. Hardened Roslyn Source Generators & Zero-Drift `.proto` Bindings (`Pixiu.Generators` + `Pixiu.Protobuf.Bindings`)
- **`[PixiuBinary]` Pure `Span<byte>` Generator**: Hardened against LOH count-amplification DoS (`MinElementWireBytes` pre-check), `> 65535` overflow (`InvalidDataException`), nullable nested class presence tags, and recursion limits (`MaxDecodeDepth = 32`).
- **Unified `[PixiuMessage]` / `[PixiuHandler]` & Conditional Orleans Outer Binding**: Zero-coupling Roslyn detection auto-generates `PixiuOuterHandlerBindings.g.cs` (`ValueTask<TResponse>`, `OuterPacketContext`, `IOuterPacketFilter`, `services.Add*OuterHandlers()`), symmetric `PixiuPacketSerializer<T>`, `ProtoRouteTable.Merge`, and compile-time diagnostics (`PIXIU001..PIXIU009`).
- **Build-Time `.proto` / `.desc` / `pixiu.proto.json` Bindings (`Pixiu.Protobuf.Bindings`)**: Bundled in the `Pixiu` metapackage with zero runtime DLL or forced `Google.Protobuf` dependency, generating `[assembly: PixiuMessage]` pre-compile bindings with drift detection (`PIXIUPROTO001..004`).

### 5. Built-In Gateway Control Protocol IDs (`GatewayProtoIds`)
| ProtoId | Constant | Dir | Auth | Big-Endian Wire Payload |
| ---: | :--- | :---: | :---: | :--- |
| `1001` | `HeartbeatReq` | C → S | No | `[clientTs:8B]` |
| `1002` | `HeartbeatRes` | S → C | — | `[clientTs:8B][serverUtcMs:8B]` |
| `1003` | `AuthReq` | C → S | No | Verified by `IGatewayAuthenticator` (`PixiuAuthTicket` + `HMAC-SHA256` + optional 64B `ECDH P-256` pubkey) |
| `1004` | `AuthRes` | S → C | — | `[ok:1B][roleId:8B][cryptoSeed:4B][reconnectToken:16B][optional serverEcdhPub:64B]` |
| `1005` | `BindSideChannelReq` | C → S (UDP) | No | `[roleId:8B][reconnectToken:16B]` (128-bit constant-time token verification) |
| `1006` | `BindSideChannelRes` | S → C (UDP) | — | `[ok:1B]` |
| `1007` | `ReconnectReq` | C → S | No | `[roleId:8B][reconnectToken:16B]` (queue-exempt fast lane) |
| `1008` | `ReconnectRes` | S → C | — | `[ok:1B][newRouteVersion:4B][restoredCryptoSeed:4B][rotatedReconnectToken:16B]` |
| `1009` | `QueueStatusPush` | S → C | — | `[state:1B(0=Queued/1=Full/2=Cancelled)][pos:4B][total:4B][estWaitSec:4B]` |
| `1010` | `QueueCancelReq` | C → S | No | Empty payload |
| `1011` | `MaintenanceNoticePush` | S → C | — | `[state:1B(0=Open/1=Maint/2=Draining)][countdownSec:4B][reasonUtf8...]` |
