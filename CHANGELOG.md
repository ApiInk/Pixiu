# Changelog / 变更日志

All notable changes to **Pixiu (貔貅)** are documented in this file.  
本文件记录 **Pixiu（貔貅）** 框架基座每个公开发布版本的核心能力、协议与公共 API 变更。

> **Links / 导航**：[English README](README.md) | [简体中文 README](README.zh-CN.md) | [English Wiki](docs/Pixiu-Wiki.en.md) | [中文 Wiki 手册](docs/Pixiu-Wiki使用手册.md) | [Benchmarks](benchmarks/README.md)
> **Release Discipline / 发布纪律**：Every public release strictly enforces **`git tag (vX.Y.Z)` == NuGet 9-package version (`X.Y.Z`) == `CHANGELOG.md` entry** (verified automatically by `.github/workflows/publish-nuget.yml`), following SemVer 2.0.

---

## [1.3.5] - 2026-12-23（Cluster Directory Scene Route Unregister / 集群目录场景路由注销）

> **Patch Summary / 补丁概览**：
> - **`IClusterDirectoryGrain.UnregisterSceneAsync` (`Pixiu.Outer.Abstractions` / `Pixiu.Outer.Grains`)**:
>   - Exposed the existing core `ISceneDirectory.UnregisterScene` primitive through the Orleans control-plane grain as `ValueTask<bool> UnregisterSceneAsync(long sceneId, long expectedEpoch = -1)`, enabling business layers to recycle drained scene instances (e.g. dynamic map lines / dungeon instances) and reuse scene IDs.
>   - Supports optional `OwnerEpoch` CAS (`expectedEpoch >= 0`) so callers never remove a route that was concurrently transferred via `TryTransferSceneAsync` or re-registered; negative epoch performs an unconditional unregister.
>   - Successful unregisters refresh the configured `IClusterDirectoryStateStore` snapshot so the removal survives directory-silo failover.
>   - 将核心层已有的 `UnregisterScene` 能力通过控制面 Grain 暴露，业务侧可在场景排空并卸载后回收路由、复用场景 ID（动态分线 / 副本实例）；支持 `OwnerEpoch` CAS 防误删，成功后同步刷新持久化快照。新增 `ClusterDirectorySceneUnregisterTests` 回归测试。

---

## [1.3.4] - 2026-12-23（Sharded Concurrent WAL Outbox Relay & Batch Commit / WAL 发件箱原生多分片并发投递与批量提交）

> **Patch Summary / 补丁概览**：
> - **Sharded Concurrent `WalOutboxRelay` & Explicit GroupCommit Fsync Ownership (`Pixiu.Core`)**:
>   - Added `WalOutboxRelayOptions.DeliveryShardCount` (default `1` for full backward compatibility) and `ShardKeySelector` (default `SceneId`), enabling concurrent per-shard delivery pumps with strict per-key FIFO ordering, front-of-queue retry on failure, and shard-isolated backoff without head-of-line blocking across keys.
>   - Guaranteed single `IWalOutbox.RecoverUncommitted` execution on `Start()` across all shards, unified `DrainAsync` / `StopAsync` / `DisposeAsync` lifecycle (plus optional `DisposeWalOnDispose`), `EnqueueBatch`, aggregate `GetMetrics()`, and per-shard `GetShardMetrics()`.
>   - Added `WalGroupCommitFsyncOwner` (`Auto` / `Relay` / `External` / `None`) so callers using external coalescing ingest pipelines can explicitly own GroupCommit `fsync` without per-shard redundant `Flush(true)` contention on the WAL write lock.
>   - Added `IWalOutbox.MarkCommittedBatch(ReadOnlySpan<long>, out int)` with a single-lock contiguous batch write override in `SegmentedWalOutbox`, reducing `_writeLock` contention under multi-shard concurrency while preserving exact partial-progress reporting on I/O faults.

---

## [1.3.3] - 2026-12-18（Gateway Anti-Replay Observability / 边缘网关防重放拦截可观测性增强）

> **Patch Summary / 补丁概览**：
> - **Gateway Anti-Replay Sampled Diagnostics (`Pixiu.Gateway`)**:
>   - Added per-session rate-limited diagnostic logging (`[Gateway][ReplayDrop]`) across all anti-replay drop paths (`SlidingWindow`, `AeadWindow`, `AeadInvalidSeq`, `RekeyAck`, `RekeyAckInvalidEpoch`, `DuplicateAuthReq`, `DuplicateReconnectReq`).
>   - Logs the first 5 drops per session immediately and rate-limits subsequent logs to at most 1 per 5 seconds with a `Suppressed` counter, preventing log-flooding DoS under replay attacks while surfacing `RoleId`, `SessionId`, `Protocol`, `Side`, `ProtoId`, `MsgId`, and `WindowMaxSeq` out of the box.

---

## [1.3.2] - 2026-12-10（Post-Audit Deep Hardening: WAL/KCP/AEAD/ECS/Generator / 全仓深度审计修复与可靠性加固）

> **Patch Summary / 补丁概览**：
> - **WAL Outbox & Relay Durability (`Pixiu.Core`)**:
>   - Fixed `WalOutboxRelay.RunPumpLoopAsync` fault recovery: tracks the in-flight batch and already-committed WAL event IDs so IO/flush/`MarkCommitted` faults finalize committed IDs, requeue the uncommitted remainder at the front in order, log the error, and never hot-spin or strand `DrainAsync`.
>   - Upgraded `FileWalOutbox` and `SegmentedWalOutbox` recovery (`TryFindNextValidRecord` stride probe) to distinguish mid-file corruption from genuine trailing torn tails: mid-file corrupted slots are skipped and counted (`IWalOutbox.MidFileCorruptedRecordsSkipped`, `WalOutboxRelay.RecoveredMidFileCorruptedRecords`) without truncating subsequent valid records; genuine torn tails are still truncated.
>   - `FileWalOutbox.Compact()` now refuses to run while `HasUnrecoveredCorruptedTail` is set; added explicit `FileWalOutbox.CompactDiscardingCorruptedTail()` for operator-acknowledged recovery.
> - **KCP Transport & Internal RPC Resilience (`Pixiu.Core`)**:
>   - Stopped dropping incoming KCP datagrams before `_kcp.Input` during input-pipe backpressure so peer ACKs/UNA/WINS are always processed; backpressure applies solely to `DrainKcpToPipeLocked` with a volatile `_drainPending` fast-path (fixing the inverted idle tick lock overhead in `KcpPipeConnection.TickKcp`).
>   - Replaced hard-coded `4096` send-queue cap with configurable `KcpTransportOptions.MaxPendingSendSegments` (default `0` = `max(4096, SendWindow * 16)`) and `MaxPendingSendBytes` (default `0` = `segments * MSS`), accounting for incoming write size via `PixiuKcpEngine.PendingSendBytes` and preventing overflowing writes from being counted as sent (including `GatewaySession.SendBatchAsync`).
>   - Hardened `KcpTickScheduler` shard loops and `CloseAsync` fault paths so callback exceptions cannot terminate a tick shard.
>   - Unified `InternalRpcConnection.DroppedMultiPlayerPushCount` in `TryEnqueueSendBuffer` so only genuine queue-full drops are counted across both sync and async paths.
> - **Gateway / Client AEAD Crypto & Config Hardening (`Pixiu.Core` + `Pixiu.Gateway` + `Pixiu.Client`)**:
>   - Extended AEAD `ReconnectRes` (`status=2`) to 37 bytes (`+4B keyEpoch + 8B HKDF key-confirmation tag`, backward-compatible with 25-byte peers) so clients disconnected mid-Rekey automatically select the matching active/previous key, verify the tag, and roll back their outbound sequence counter without AES-GCM Nonce reuse.
>   - Added `IsAuthenticated` guard on `ReconnectReq` (closing duplicate reconnects with `CloseReason.ProtocolError`).
>   - Bound the outbound server-push sequence counter directly into each immutable `SessionCryptoState` instance, eliminating the theoretical `SendPacketAsync`/`SendBatchAsync` vs `TryCommitPendingRekey` Nonce reuse race; added explicit-`messageId` AEAD duplicate/Bit-31 guard; routed UDP side-channel anti-replay through the primary session's thread-safe `ReplayWindow64`; extended `PixiuGameClient` pending-ID skip loop to fire-and-forget sends.
>   - Unified `MonitoringHttpPort >= 0` non-loopback Bearer token validation, mapped `"*"`/`"Any"` to `IPAddress.Any` consistently, redacted secrets in `PixiuNodeConfigLoader.ToJson(includeSecrets: false)`, and logged an informational notice when monitoring HTTP is disabled (`127.0.0.1:-1`, **behavior note**: deployments relying on the pre-1.3.1 default `0.0.0.0:15000` must explicitly configure `MonitoringHttpPort`).
> - **Battle ECS, Anti-Cheat, Combat, Navigation, Outer & Generator (`Pixiu.Battle` + `Pixiu.Outer.Orleans` + `Pixiu.Generators`)**:
>   - Fixed `SyncBroadcastSystem.OnTick` to always recycle tier batches and clear `_coalesceMap` in `finally` (with `FlushPending` no-op fast path and `DispatchFaults`/`AsyncPushFaults` counters), preventing double dispatch or stale `PayloadArena` replay after sink exceptions.
>   - Added per-system exception isolation, `SceneSystemFault` events, optional `MaxConsecutiveFailures` circuit breaker, `OutOfMemoryException` pass-through, `EcsSceneMetricsSnapshot` fault counters, rate-limited `BattleNodeServer` fault logging, and exception-safe rollback in `SpawnEntity`/`DespawnEntity`.
>   - Dispatched `BattleNodeServer` custom RPC handlers off the read loop with configurable `CustomRpcTimeout` (30s) and single-response guard; implemented built-in `BattleProtoIds.RpcGetSceneStats = 3` (`BattleSceneStatsCodec`); added exception logging & guarded sends in `OuterIngressServer.DispatchRpcAsync`.
>   - Upgraded movement anti-cheat to track real per-entity elapsed time (`MaxMoveValidationElapsedMs`, `MoveValidationToleranceMs`), added `SetEntityMoveSpeed`, authoritative `EntityPositionCorrectNotify (13004)` correction to the mover, `MovementValidationStatus.InvalidCoordinate` (`IsFinite`) inside `ValidateStep`, and finite coordinate validation in `RpcEnterScene`/`HandleEnter`.
>   - Made `GridAStarPathfinder` open-set binary heap grow dynamically; preserved `OnBeforeDamage` hook execution for pre-flagged `IsImmune`/`IsDodged` hits while keeping zero-damage / zero-hook immunity; added power-of-two/interval throttling and exception isolation to `RingBufferBattleEventSink.onOverflow`.
>   - Upgraded `PixiuBinaryGenerator` to serialize both base and derived members when hidden with `new` (via typed view casts), emit `PIXIU010` on base-class `readonly`/`init` and get-only auto-properties (excluding computed properties), and use value-equatable pipeline models (`EquatableArray<T>` + `DiagnosticInfo`) for Roslyn incremental caching. (**Compatibility note**: base-first inheritance field ordering introduced in 1.3.1+ changes wire layout for derived `[PixiuBinary]` classes; generated `Encode`/`Decode` are static-typed and non-polymorphic.)
> - **Verified Quality Gates**: **`176 / 176`** tests passing on both `net10.0` (LTS) and `net11.0` (STS), `0` warnings / `0` errors, 9 lock-step `1.3.2` NuGet packages (0 `ikcp` leaks), and True NativeAOT standalone publish verified.

---

## [1.3.1] - 2026-12-09（AEAD Nonce Hardening, Auto-Rekey & Official C `ikcp.c` Interop Proof / AEAD 序号域隔离、自动 Rekey 与原版 C `ikcp.c` 跨实现互操作验证）

> **Patch Summary / 补丁概览**：
> - **AEAD Nonce MSB Domain Separation, Forced Anti-Replay & Automatic `HKDF-SHA256` Rekey (`Pixiu.Core` + `Pixiu.Gateway` + `Pixiu.Client`)**:
>   - Partitioned the 32-bit `MessageId` space via Bit 31 (`GatewaySession.ServerPushSequenceFlag = 0x8000_0000`): client requests & correlated replies strictly use `1..0x7FFF_FFFF`, while server-initiated pushes strictly use `0x8000_0001..0xFFFF_FFFF` — eliminating same-`ProtoId` S→C AEAD Nonce collision between client-echoed replies and unsolicited server pushes.
>   - Under active `AES-256-GCM` AEAD, `GatewayServer` now **unconditionally** enforces `ReplayWindow64` and rejects `MessageId == 0` or forged `Bit 31 == 1` client frames even if `GatewayOptions.EnableAntiReplay` is left `false`.
>   - Added zero-downtime transparent session key rotation (`GatewayProtoIds.RekeyNotify = 1012` S→C / `GatewayProtoIds.RekeyAck = 1013` C→S) backed by `PixiuSecurityPrimitives.DeriveRekeySessionMaterial` (`HKDF-SHA256`), dual-key transition decoding in `GamePacketPipelineFilter`, `GatewayOptions.AeadRekeyThreshold` (`0x7000_0000`), `GatewayOptions.AeadHardSequenceLimit` (`0x7FFF_FFF0`), `GatewayServer.TriggerSessionRekeyAsync`, `PixiuGameClient.SessionRekeyed`, and hard wrap-around fence disconnection (`GatewayMetrics.SessionRekeys` / `GatewayMetrics.SequenceFenceCloses`).
> - **Cross-Implementation KCP Wire Interop Verification (`NativeKcpInteropTests`)**:
>   - Vendored unmodified MIT-licensed official `skywind3000/kcp` v1.7 (`ikcp.h`/`ikcp.c`) **strictly inside `tests/Pixiu.Tests/TransportAndSecurity/NativeKcpRef/`** (never shipped in any `Pixiu.*` NuGet library), compiled natively on Windows (`MSVC cl.exe`) and Linux (`clang`/`cc`) during `dotnet test`, and verified bidirectional P/Invoke interop against clean-room C# `PixiuKcpEngine` across Message Mode (25% loss + 20% duplicate + jitter + 24 KB 18-fragment jumbo messages), Stream Mode (32 KB continuous byte stream under 20% loss), and bidirectional Zero-Window `WASK(83)`/`WINS(84)` flow-control recovery.
> - **Composition-Based Custom Internal Control RPCs (`Pixiu.Core` + `Pixiu.Battle` + `Pixiu.Gateway` + `Pixiu.Outer.Orleans`)**:
>   - Added zero-reflection NativeAOT contracts (`CustomInternalRpcRequest`, `CustomInternalRpcResult`, `CustomInternalRpcHandler`) while preserving `sealed` classes for devirtualization.
>   - Added `BattleNodeServer.RegisterCustomRpcHandler` / `UnregisterCustomRpcHandler` / `SetFallbackCustomRpcHandler` + `BattlePlaneBridge.CallCustomRpcAsync` for custom battle control RPCs (`rpcId >= 101`, protecting framework-reserved `1..100`).
>   - Added `OuterIngressServer.RegisterCustomRpcHandler` / `UnregisterCustomRpcHandler` / `SetFallbackCustomRpcHandler` + `OuterPlaneBridge.CallCustomRpcAsync` for custom outer Silo control RPCs (`rpcId >= 1000`, protecting framework-reserved `OuterRpcIds` `1..999`).
> - **Documentation Precision (Exact-Once Scope & Single-Scene Threading Boundaries)**:
>   - Clarified across `README.md`, `README.zh-CN.md`, `SECURITY.md`, and both Wiki manuals that `IWalOutbox` + `WalOutboxRelay` provides **At-Least-Once** event transport, `AdoNetTransactionalInbox` guarantees **single-database local-transaction Exactly-Once Effect**, and cross-database / cross-aggregate trades (e.g. Player A ↔ Player B across shards) still require single-DB consolidation or explicit TCC/Saga reservation & compensation (`WAL + Inbox ≠ distributed ACID`).
> - **Full-Repo Security, Runtime Resilience & Generator Audit Fixes (`Pixiu.Core` + `Pixiu.Gateway` + `Pixiu.Battle` + `Pixiu.Client` + `Pixiu.Generators`)**:
>   - **Security & Safe Defaults**: Aligned `PixiuGatewayNodeConfig` monitoring defaults to loopback-safe `127.0.0.1` / `-1` (enforcing `MonitoringHttpBearerToken` for any non-loopback monitoring port), added `UseAesGcmAead` to `PixiuGatewayNodeConfig` -> `ToGatewayOptions()`, added 20-byte `HKDF-SHA256` masking (`PixiuSecurityPrimitives.DeriveReconnectResponseMask`) to `ReconnectRes` (`status=2`) so AEAD reconnects never transmit seed or rotated token in plaintext, wired session-cached `AesGcmSessionCipher` handles into `GatewaySession` & `PixiuGameClient` (eliminating per-packet `new AesGcm` native handle churn), and rejected duplicate `AuthReq` on already-authenticated sessions.
>   - **KCP, WAL & Background Loop Resilience**: Consumed 0-byte empty Push segments in `PixiuKcpEngine.Receive` (both stream & message mode) and `KcpPipeConnection` to block empty-frame remote DoS; drained backpressured KCP buffers in `KcpTickScheduler` ticks and bounded `KcpPipeConnection` pending send queues (`4096` segments); isolated per-connection `KcpTickScheduler`, per-tick `EcsSceneInstance.StepTick` (guaranteeing `World.FlushDeferredDestroys()` & frame-end `PayloadArena.Reset()` in `finally`), and transient IO exceptions in `WalOutboxRelay`; guarded `FileWalOutbox.Append`/`MarkCommitted` against writing past unrecovered torn tails (`HasUnrecoveredCorruptedTail`); exposed `InternalRpcConnection.DroppedMultiPlayerPushCount`.
>   - **Combat, Navigation, Sync, Generator & Client SDK**: Fixed `CombatHookPipeline.ExecuteDamage` to honor `Invincible`/`Untargetable`/`IsImmune`/`IsDodged` even when 0 hooks are registered; fixed `GridAStarPathfinder.HeapPush` capacity bounds check order; enforced `float.IsFinite` coordinate validation + optional `MovementAntiCheatValidator` in `EcsSceneInstance`; prevented non-player AOI observers from colliding with player `RoleId`s in `Sync`; added `RingBufferBattleEventSink.OverwrittenCount` + overflow callback; upgraded `PixiuBinaryGenerator` to serialize inherited base-class members and emit `PIXIU010` warnings on skipped `readonly`/`init`/non-public setter members; added `PixiuGameClient.Disconnected` event and handshake timeouts on `AuthenticateAsync`/`Reconnect*Async`.
> - **Verified Quality Gates**: **`145 / 145`** tests passing on both `net10.0` (LTS) and `net11.0` (STS), `0` warnings / `0` errors, True NativeAOT standalone publish verified.

### Additional Gateway Control Protocol IDs (`1.3.1+`)
| ProtoId | Constant | Dir | Auth | Big-Endian Wire Payload |
| ---: | :--- | :---: | :---: | :--- |
| `1012` | `RekeyNotify` | S → C | — | `[nextKeyEpoch:4B][rekeySalt:16B]` (encrypted under current epoch key; triggers `HKDF-SHA256` derivation) |
| `1013` | `RekeyAck` | C → S | Yes | `[ackedKeyEpoch:4B]` (encrypted under newly derived `nextKeyEpoch` key with reset `MessageId = 1`) |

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
