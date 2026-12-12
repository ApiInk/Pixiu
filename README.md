<div align="center">

# Pixiu `/ˈpiːʃjuː/` (貔貅)

**High-Throughput NativeAOT Edge/Combat · Transactional Asset Safety with Orleans 10**

*A 100% game-agnostic `.NET 10 (LTS)` & `.NET 11` hybrid distributed game server foundation combining **NativeAOT** real-time networking/combat engines with **Microsoft Orleans 10** stateful actor clusters.*

[**English**](README.md) | [**简体中文**](README.zh-CN.md) | [**English Wiki**](docs/Pixiu-Wiki.en.md) | [**中文 Wiki 手册**](docs/Pixiu-Wiki使用手册.md) | [**Benchmarks**](benchmarks/README.md) | [**Changelog**](CHANGELOG.md)

[![NuGet](https://img.shields.io/nuget/v/Pixiu?logo=nuget&label=NuGet&color=004880)](https://www.nuget.org/packages/Pixiu)
[![NuGet Downloads](https://img.shields.io/nuget/dt/Pixiu?logo=nuget&label=Downloads&color=004880)](https://www.nuget.org/profiles/ApiInk)
[![TFM](https://img.shields.io/badge/.NET-10.0%20LTS%20%7C%2011.0-512BD4?logo=dotnet)](https://dotnet.microsoft.com/)
[![NativeAOT](https://img.shields.io/badge/NativeAOT-0%20Warnings-success)](#verified-benchmarks)
[![Orleans](https://img.shields.io/badge/Orleans-10.0-68217A)](https://learn.microsoft.com/dotnet/orleans/)
[![Tests](https://img.shields.io/badge/Tests-145%2F145%20Dual--TFM-brightgreen)](#what-is-verified--known-boundaries)
[![License](https://img.shields.io/badge/License-Apache%202.0-blue.svg)](LICENSE)

</div>

---

## Why Pixiu?

In Chinese mythology, **Pixiu (貔貅)** is a winged guardian known for **taking in heavy traffic from all directions while guarding treasure from leaking**. `Pixiu` translates that into concrete, inspectable backend engineering mechanisms:

- **NativeAOT Real-Time Edge & Combat Hot Path**: Multi-protocol edge gateway (`TCP` / `UDP` / clean-room zero-GC `KCP` / `WS` / `WSS`), Sparse-Set ECS, Dual-Ring Hysteresis AOI (supporting both player and non-player NPC/pet/spectator observers), and 3-tier causal state synchronization compile into self-contained **NativeAOT** binaries (**0 `IL2xxx`/`IL3xxx` trim/AOT warnings**, verified in CI with PE/ELF header & zero-managed-DLL checks).
- **Layered Asset Durability & Single-DB Transactional Settlement**: Unbuffered `SafeFileHandle` (`RandomAccess.Write`) CRC32 Write-Ahead Logs (`FileWalOutbox` & `SegmentedWalOutbox`) eliminate user-space `SIGKILL` tail loss; configurable `WalDurabilityMode` (`ProcessCrashSafe` / `GroupCommit` / `FsyncEveryWrite` + POSIX parent-directory `fsync`) pairs **At-Least-Once** WAL relay with L1 `IdempotencyLedger` hot cache and **L2 single-database local-transaction unique constraints** (`AdoNetTransactionalInbox` / `AdoNetTransactionalSettlementProcessorBase`, `ON CONFLICT DO NOTHING` / `INSERT OR IGNORE`) to achieve **single-DB Exactly-Once Effect** across duplicate delivery, Grain restarts, and L1 cache overflow (cross-database / cross-aggregate trades still require single-DB consolidation or business-layer TCC/Saga compensation).
- **Dual-TFM Long-Term Support & One-Package DX**: All packable libraries target both **`.NET 10.0` (LTS, supported until Nov 2028)** and **`.NET 11.0` (STS)**. Install **`Pixiu`** (`dotnet add package Pixiu`) for the complete Pure-AOT stack (`Core` + `Gateway` + `Battle` + `Client` + `Protobuf.Bindings` + embedded Roslyn generators) with **zero `Orleans` or `Google.Protobuf` runtime dependencies**; add `Pixiu.Outer.Orleans` only in your Orleans Silo host.

---

## 30-Second Visual Arena Showcase (Zero Nginx)

<p align="center">
  <img src="docs/assets/showcase.gif" alt="Pixiu 30-Second Real-Time Visual Arena Showcase — 500 Entities, Dual-Ring Hysteresis AOI, Sector2D & Obb2D Hit Detection, Live Telemetry & Seamless Reconnect" width="100%" />
</p>

Inspect Dual-Ring Hysteresis AOI ripples, UDP movement vs. TCP guaranteed skill beams (`Sector2D` & `Obb2D`), 500-entity co-location stress test, 0%–30% simulated packet loss, 15s queue-exempt seamless reconnect, and live telemetry directly in your browser at **`http://localhost:15000/demo`**:

```bash
# Option A — Docker Compose (no local .NET SDK required)
docker compose up --build

# Option B — Run directly from source (.NET 10 or .NET 11 SDK)
dotnet run --project samples/Pixiu.Showcase.Arena -c Release
```

---

## Architecture Overview

```mermaid
flowchart LR
    Client["Game Clients\nTCP / UDP / KCP / WS(S)"] --> GW["Pixiu.Gateway.Host (NativeAOT)\n• Fail-Closed HMAC Ticket + ECDH-HKDF\n• 14B Frame + AES-256-GCM + Anti-Replay\n• Login Queue & Dual-Channel MTU Coalescing\n• OpenTelemetry + 300s Ring & Prometheus"]
    GW -->|"BattlePlaneBridge\nInternalRpc (13000..15999)"| Battle["Pixiu.Battle.Host (NativeAOT)\n• Sparse-Set Lite-ECS (Single-Thread/Scene)\n• Dual-Ring AOI (All EntityKinds) + Causal Sync\n• GAS-Lite Combat + Zero-GC A* Anti-Cheat\n• Unbuffered IWalOutbox + WalOutboxRelay"]
    GW -->|"OuterPlaneBridge\nInternalRpc (10000..12999, 16000+)"| Outer["Pixiu.Outer.Host (Orleans 10 Silo)\n• OuterIngressServer\n• ClusterDirectoryGrain + WorkerId Leases\n• SessionAnchorGrain + IOnlineRoleTracker\n• SettlementConsumerGrain"]
    Battle -->|"At-Least-Once WAL Relay"| Outer
    Outer -->|"Local DB Tx + Unique(event_id)"| DB[("PostgreSQL / SQLite / MySQL")]
```

### Why a Hybrid Architecture (`NativeAOT` + `Orleans 10`)?

| Dimension | Pure Virtual Actor (All-in-Orleans) | Pure Bare-Metal / Hand-Rolled NativeAOT | **Pixiu Hybrid (`NativeAOT` + `Orleans 10`)** |
| :--- | :--- | :--- | :--- |
| **20–60 Hz Combat & Dense AOI Jitter** | Large managed heaps & cross-grain serialization risk GC spikes under 500-entity AOI bursts | Deterministic, low jitter | **NativeAOT hot path** (0-GC steady-state AOI/ECS/KCP kernels, 4–7 MB single-file hosts) |
| **Asset Safety (Inventory, Trades, Billing)** | Turn-based single-threaded Grains avoid manual lock races | Developers must hand-roll distributed locks & routing (high dupe/deadlock risk) | **Orleans 10 Virtual Actors + `AdoNetTransactionalInbox`** serialize state & enforce DB-level idempotency |
| **Fault Blast Radius & Coupling** | Combat CPU spikes share heap with account/economy services | Monolithic or tightly coupled custom RPC | **Zero `Orleans.Client` coupling** — bridged asynchronously via 28B `InternalRpc` & `IWalOutbox` |

---

## Core Capabilities

- **NativeAOT Multi-Protocol Edge Gateway (`Pixiu.Gateway`)**: Co-hosted `TCP` / `UDP` / **100% clean-room zero-GC `PixiuKcpEngine`** ($O(1)$ ring slots, `ArrayPool` slabs, cross-implementation verified against official C `skywind3000/kcp` v1.7 `ikcp.c`) / `WebSocket` (`ws://` & `wss://` TLS 1.2/1.3, pure RFC 6455 with zero ASP.NET dependency); **fail-closed authentication default (`AllowInsecureDevAuth = false`)** with built-in `HmacTicketGatewayAuthenticator` + ephemeral `ECDH (NIST P-256) + HKDF-SHA256` forward-secret key exchange; directional `AES-256-GCM` AEAD with Bit-31 S→C push vs. client-RPC Nonce separation, unconditional AEAD `ReplayWindow64`, automatic `HKDF-SHA256` transparent session Rekey (`RekeyNotify 1012` / `RekeyAck 1013`), and hard sequence wrap-around fence; 15s queue-exempt seamless session resume; reliable primary + 128-bit token-bound UDP side-channel offloading; MTU-bounded batch coalescing & 3-tier QoS; `LoginAdmissionController`; OpenTelemetry `ActivitySource`/`Meter`, 300s ring metrics, and Prometheus `/metrics`.
- **NativeAOT Simulation, Dense AOI & GAS-Lite Engine (`Pixiu.Battle`)**: Generational Sparse-Set Lite-ECS; Dual-Ring Hysteresis Grid AOI supporting **arbitrary `EntityKind` observers** (players, NPCs, monsters, pets, spectators) with dense slot indexing (`0.0 B/tick` steady-state allocation); 3-tier causal sync (`SceneResyncBegin/End`); **Zero-GC GAS-Lite combat pipeline** (`AbilityTimelineRunner` + `ChargeCooldownTable`, `SpatialTargetQuery`, swept anti-tunneling `ProjectileArena`, FIFO `DamageShieldBar`, recursion-bounded `CombatHookPipeline`); hashed timing wheel + Cron/lazy-reset/activity schedulers; zero-GC A* pathfinding & movement anti-cheat.
- **Distributed Control Plane & Layered Persistence (`Pixiu.Core`)**: Multiplexed 28B `InternalRpc`, `LeasedSnowflakeIdGenerator` (cluster `WorkerId` lease + startup conflict detection + post-expiry quarantine cooldown + partition fail-fast fencing), `OwnerEpoch` CAS scene routing, commit-point-hardened `SceneHandoffCoordinator`, `WriteBehindStore`, unbuffered `FileWalOutbox` / `SegmentedWalOutbox` (`WalDurabilityMode`), `WalOutboxRelay`, and `AdoNetTransactionalInbox`.
- **Decoupled Orleans 10 Outer Cluster (`Pixiu.Outer.Orleans`)**: `OuterPlaneBridge` <-> `OuterIngressServer`, `ClusterDirectoryGrain` (with pluggable `IClusterDirectoryStateStore` so `OwnerEpoch` & `WorkerId` leases survive Silo failover), `SessionAnchorGrain`, `InMemoryOnlineRoleTracker` (with `VerifyViaSessionAnchorOnLocalMiss` cross-Silo fallback), `SettlementConsumerGrain` + `AdoNetTransactionalSettlementProcessorBase`, and `ScheduledJobCoordinatorGrain`.
- **Hardened Roslyn Source Generators & `.proto` Bindings (`Pixiu.Generators` + `Pixiu.Protobuf.Bindings`)**: `[PixiuBinary]` `Span<byte>` serializer hardened against LOH count-amplification DoS (`MinElementWireBytes` pre-check), `> 65535` truncation, and unbounded recursion (`MaxDecodeDepth = 32`); build-time zero-drift `.proto` / `.desc` / `pixiu.proto.json` -> `[assembly: PixiuMessage]` binding generator; zero-coupling conditional Orleans Outer handler bindings (`ValueTask<TRes>`, `OuterPacketContext`, `IOuterPacketFilter`, `Add*OuterHandlers()`); `ProtoRouteTable.Merge`; and `PixiuGameClient.RequestAsync<TReq, TRes>`.

---

<a id="what-is-verified--known-boundaries"></a>
## What Is Verified & Known Engineering Boundaries (Evidence Map)

Rather than unqualified marketing superlatives, the tables below document **exactly what is verified by automated tests in this repository** and **what conditions or external components are required in production**:

### 1. Claim-to-Condition & Test Evidence Matrix

| Engineering Area | Verified Guarantee & Required Configuration | Automated Verification in Repo |
| :--- | :--- | :--- |
| **Single-DB Exact-Once Settlement vs. Cross-DB Trades** | • **Default wiring note**: Out-of-the-box hosts/templates register `RingBufferBattleEventSink` (with `OverwrittenCount` alert) and no-op `DefaultSettlementEventProcessor` so demos run with zero DB setup; production asset persistence must explicitly wire `IWalOutbox` + `WalOutboxRelay` + `AdoNetTransactionalSettlementProcessorBase`.<br>• **Event transport** (`IWalOutbox` + `WalOutboxRelay`) is **At-Least-Once**; **single-DB settlement** achieves **Exactly-Once Effect** via L1 `IdempotencyLedger` + **L2 `AdoNetTransactionalInbox`** `UNIQUE(event_id)` in the same local DB transaction.<br>• **Boundary**: `WAL + Inbox` is **NOT** a distributed ACID transaction manager. Multi-aggregate trades spanning separate DBs/shards (e.g. Player A ↔ Player B) require single-DB consolidation or explicit TCC/Saga reservation & compensation. | [`WalDurabilityAndTransactionalInboxTests.cs`](tests/Pixiu.Tests/Persistence/WalDurabilityAndTransactionalInboxTests.cs) (real SQLite covering duplicate delivery, Grain restart, L1 ring overflow & mid-tx rollback) |
| **WAL Crash vs. Power-Cut Durability** | Depends on [`WalDurabilityMode`](src/01.Framework/Pixiu.Core/Persistence/WalOutboxAndIdempotency.cs):<br>• `ProcessCrashSafe` *(default)*: unbuffered `RandomAccess.Write` to OS page cache — **0 lost records on `SIGKILL` / `kill -9`**, but sudden hardware power loss can lose un-flushed OS dirty pages;<br>• `GroupCommit`: `WalOutboxRelay` calls `Flush(flushToDisk: true)` per batch — bounds power-loss window to 1 relay batch;<br>• `FsyncEveryWrite`: `FlushToDisk` on every `Append` + POSIX parent-directory `fsync` on compaction — full power-loss durability for committed appends (SSD IOPS bound). Torn tail records are always CRC32-detected & truncated on recovery. | [`WalDurabilityAndTransactionalInboxTests.cs`](tests/Pixiu.Tests/Persistence/WalDurabilityAndTransactionalInboxTests.cs) (spawns real child process writing 555 records + `Process.Kill()`, plus mid-record torn-tail injection) |
| **Wire Auth, AEAD Nonce Separation & Auto-Rekey** | • `GatewayOptions.AllowInsecureDevAuth` defaults to **`false`** (fail-closed); `LcgXorPacketCipher` is **non-cryptographic obfuscation only**.<br>• Under `AesGcmPacketCipher` (`ECDH P-256 + HKDF-SHA256`), Bit 31 (`0x8000_0000`) isolates server pushes from client RPC replies, `ReplayWindow64` is unconditionally enforced, `RekeyNotify(1012)`/`RekeyAck(1013)` transparently rotates keys via `HKDF-SHA256` at `AeadRekeyThreshold`, and `AeadHardSequenceLimit` hard-closes sessions rather than wrapping Nonces. | [`CleanRoomKcpAndSecurityTests.cs`](tests/Pixiu.Tests/TransportAndSecurity/CleanRoomKcpAndSecurityTests.cs) (TCP wire-tap proving 0 plaintext secrets, Bit-31 & forced anti-replay defense, live multi-epoch Rekey with 0 drops, and hard wrap-around fence) |
| **Cross-Implementation KCP Wire Interop** | Clean-room C# `PixiuKcpEngine` is verified byte-for-byte against unmodified official MIT C **`skywind3000/kcp` v1.7 (`ikcp.c`)** compiled natively during tests (never shipped in any `Pixiu.*` NuGet library). | [`NativeKcpInteropTests.cs`](tests/Pixiu.Tests/TransportAndSecurity/NativeKcpInteropTests.cs) (C# ↔ C P/Invoke: 25% loss/dup/reorder + 24 KB 18-fragment Message Mode, 32 KB Stream Mode, and bidirectional `WASK(83)`/`WINS(84)` zero-window recovery) |
| **Distributed Fencing, Failover & Snowflake IDs** | • Multi-node `Snowflake` uniqueness requires `LeasedSnowflakeIdGenerator` (`OrleansWorkerIdLeaseProvider` or custom store) with `strictPreferred` conflict detection and `10s` post-expiry quarantine (`> MaxClockBackwardMs + MaxLogicalBorrowMs`).<br>• Multi-Silo `ClusterDirectoryGrain` failover requires registering a shared `IClusterDirectoryStateStore` (Redis/DB) so `SceneRoute.OwnerEpoch` and `WorkerId` leases survive Silo death. | [`ClusterChaosAndAoiTests.cs`](tests/Pixiu.Tests/Cluster/ClusterChaosAndAoiTests.cs) (2-Silo Orleans cluster + `DeterministicTcpChaosProxy` TCP blackhole + Silo kill failover + `OwnerEpoch` CAS + `SceneHandoffCoordinator` Phase 4/5 fault injection) |
| **Source Generator & Binary Deserializer Safety** | `[PixiuBinary]` validates remaining wire bytes against `count * MinElementWireBytes` before allocating arrays/`List<T>`, rejects `> 65535` collection overflow with `InvalidDataException`, and caps recursion at `MaxDecodeDepth = 32`. | [`GeneratorHardeningAndFuzzTests.cs`](tests/Pixiu.Tests/Generators/GeneratorHardeningAndFuzzTests.cs) (1,000 random roundtrips, 30 random schemas, 2,000 fuzz byte streams, 65,535 LOH DoS check) |
| **True NativeAOT & Dual-TFM CI** | Every push builds with `TreatWarningsAsErrors=true`, runs all **145 tests on both `net10.0` and `net11.0`** (uploading `.trx` reports), and publishes `Gateway.Host` & `Battle.Host` with explicit `-r linux-x64` / `-r win-x64` asserting `0` `IL2xxx`/`IL3xxx` warnings, `0` managed `Host.dll` files, and valid ELF64/PE64 native headers. | [`.github/workflows/ci.yml`](.github/workflows/ci.yml) & [`.github/workflows/publish-nuget.yml`](.github/workflows/publish-nuget.yml) |

### 2. Known Architectural Boundaries
1. **Single-Threaded Per-Scene ECS Tick**: Each `EcsSceneInstance` ticks lock-free on a single logical thread. Horizontal combat scaling is achieved by sharding across multiple scenes/channels, `BattleNodeServer` processes, and scene handoffs — not by spreading one scene's ECS arrays across dozens of cores. Ultra-dense single-scene mass battles (hundreds to thousands of players in one shared fight) remain concentrated on that scene's tick thread and require business-layer gameplay/visibility throttling and dedicated load testing.
2. **No Built-In Cross-Database Distributed ACID**: `IWalOutbox` + `AdoNetTransactionalInbox` guarantees At-Least-Once delivery and single-DB local-transaction Exactly-Once Effect; multi-database cross-player trades still require single-DB consolidation or business-level TCC/Saga compensation.
3. **Internal Plane Network Trust**: `InternalRpc` (`Gateway <-> Battle <-> Outer`) and `MonitoringHttpServer` assume a private VPC / loopback network without mutual TLS; never expose internal RPC ports directly to the public Internet (see [SECURITY.md](SECURITY.md)).
4. **Loopback Default Benchmarks**: Repository-committed benchmark logs ([`benchmarks/results/win11-local-1.3.0.txt`](benchmarks/results/win11-local-1.3.0.txt)) run over single-machine `127.0.0.1` loopback where client load tasks and server share CPU cores and GC statistics; follow [`benchmarks/README.md`](benchmarks/README.md) for 2-VM cross-host `--mode server` / `--mode client --host <IP>` and 24h+ `--mode soak` testing.

---

## Quick Start

> **Prerequisites**: **`.NET 10.0 SDK` (LTS)** or **`.NET 11.0 SDK`**.

```bash
# 1. Install the Pure-AOT all-in-one bundle (Gateways, Battle Nodes, Clients, All-in-One)
dotnet add package Pixiu

# (Optional) Add Orleans 10 Outer Cluster support ONLY in your Outer Silo host project
dotnet add package Pixiu.Outer.Orleans

# 2. Or scaffold via dotnet new templates
dotnet new install Pixiu.Templates
dotnet new pixiu-demo -n MyPixiuDemo
```

---

## Package Matrix (Lock-Step `1.3.2` · 9 Packages · `net10.0` + `net11.0`)

| # | NuGet PackageId | NuGet | Role & Contents | AOT |
| ---: | :--- | :---: | :--- | :---: |
| 0 | [**`Pixiu`**](https://www.nuget.org/packages/Pixiu) *(One-Stop Bundle)* | [![NuGet](https://img.shields.io/nuget/v/Pixiu.svg)](https://www.nuget.org/packages/Pixiu) | **Pure-AOT All-in-One**: Transitively includes `Core` + `Gateway` + `Battle` + `Client` + `Protobuf.Bindings` + `Generators` (0 Orleans/Protobuf runtime deps) | ✅ |
| 1 | [**`Pixiu.Core`**](https://www.nuget.org/packages/Pixiu.Core) | [![NuGet](https://img.shields.io/nuget/v/Pixiu.Core.svg)](https://www.nuget.org/packages/Pixiu.Core) | Transport (`TCP`/`UDP`/clean-room `KCP`/`WS(S)`), frame codec/AEAD/ECDH-HKDF, `InternalRpc`, OpenTelemetry/AdminHttp/audit, cluster routing, `Snowflake` leases, WAL + `AdoNetTransactionalInbox`, algorithms & scheduling + `Pixiu.Generators` | ✅ |
| 2 | [**`Pixiu.Gateway`**](https://www.nuget.org/packages/Pixiu.Gateway) | [![NuGet](https://img.shields.io/nuget/v/Pixiu.Gateway.svg)](https://www.nuget.org/packages/Pixiu.Gateway) | Multi-protocol dual-plane edge gateway, `HmacTicketGatewayAuthenticator`, login queue, maintenance drain & auto-discovery | ✅ |
| 3 | [**`Pixiu.Battle`**](https://www.nuget.org/packages/Pixiu.Battle) | [![NuGet](https://img.shields.io/nuget/v/Pixiu.Battle.svg)](https://www.nuget.org/packages/Pixiu.Battle) | Sparse-Set ECS, Dual-Ring AOI (all observer kinds), 3-tier causal sync, GAS-Lite pipeline, combat primitives & A* anti-cheat | ✅ |
| 4 | [**`Pixiu.Outer.Abstractions`**](https://www.nuget.org/packages/Pixiu.Outer.Abstractions) | [![NuGet](https://img.shields.io/nuget/v/Pixiu.Outer.Abstractions.svg)](https://www.nuget.org/packages/Pixiu.Outer.Abstractions) | Orleans 10 Grain contracts, `IClusterDirectoryStateStore` & `AdoNetTransactionalSettlementProcessorBase` | JIT |
| 5 | [**`Pixiu.Outer.Orleans`**](https://www.nuget.org/packages/Pixiu.Outer.Orleans) | [![NuGet](https://img.shields.io/nuget/v/Pixiu.Outer.Orleans.svg)](https://www.nuget.org/packages/Pixiu.Outer.Orleans) | `OuterIngressServer`, foundation Grains, `OrleansWorkerIdLeaseProvider` & `InMemoryOnlineRoleTracker` | JIT |
| 6 | [**`Pixiu.Client`**](https://www.nuget.org/packages/Pixiu.Client) | [![NuGet](https://img.shields.io/nuget/v/Pixiu.Client.svg)](https://www.nuget.org/packages/Pixiu.Client) | Zero-reflection C# client SDK (`AuthenticateWithTicketAsync` ECDH+AEAD, `RequestAsync`, queue callbacks & 15s auto-reconnect) | ✅ |
| 7 | [**`Pixiu.Protobuf.Bindings`**](https://www.nuget.org/packages/Pixiu.Protobuf.Bindings) | [![NuGet](https://img.shields.io/nuget/v/Pixiu.Protobuf.Bindings.svg)](https://www.nuget.org/packages/Pixiu.Protobuf.Bindings) | MSBuild pre-compile zero-drift `.proto` / `.desc` / `pixiu.proto.json` -> `[assembly: PixiuMessage]` generator (bundled in `Pixiu`) | ✅ |
| 8 | [**`Pixiu.Templates`**](https://www.nuget.org/packages/Pixiu.Templates) | [![NuGet](https://img.shields.io/nuget/v/Pixiu.Templates.svg)](https://www.nuget.org/packages/Pixiu.Templates) | `dotnet new` templates: `pixiu-demo`, `pixiu-gateway`, `pixiu-battle`, `pixiu-outer` | — |

---

<a id="verified-benchmarks"></a>
## Verified Benchmarks (Full Conditions Disclosed)

> **Environment**: Windows 11 Pro (`10.0.26300`), `.NET 11.0.100` (Server GC), **Intel Core i9-14900HX (24C / 32T)**, `31.6 GB` RAM.  
> **Raw Output & Reproduction Commands**: [`benchmarks/results/win11-local-1.3.0.txt`](benchmarks/results/win11-local-1.3.0.txt) · [`benchmarks/README.md`](benchmarks/README.md).  
> *Note: In `InProc Loopback` network suites, `Amortized B/rt` (`GC.GetTotalAllocatedBytes(precise: true)`) measures the **combined client load-generator + server** process heap allocation across a `4s` window (`64B` payload + `14B` frame header).*

| Suite / Scenario | Topology & Cipher / Condition | Measured Throughput / Latency | Window GC & Exact `B/op` |
| :--- | :--- | :--- | :--- |
| **TCP 500 Conns — Plain** | `127.0.0.1` InProc, `CRC32 + NoOp` (dev auth), `4s` | **51,775 rt/s** (`103,550 pkt/s`, P50 `8.47 ms`, handshake `63.8 ms`) | `4s GC=(2/1/0)` · **`417 B/rt`** *(client+srv)* |
| **TCP 500 Conns — LCG-XOR** | `127.0.0.1` InProc, `CRC32 + LcgXor` *(obfuscation, non-crypto)*, `4s` | **52,440 rt/s** (`104,881 pkt/s`, P50 `8.03 ms`, handshake `51.7 ms`) | `4s GC=(1/0/0)` · **`410 B/rt`** *(client+srv)* |
| **TCP 500 Conns — AES-256-GCM** | `127.0.0.1` InProc, **`HMAC Ticket + ECDH(P-256)+HKDF + AES-256-GCM(+16B Tag)`**, `4s` | **51,596 rt/s** (`103,191 pkt/s`, P50 `8.54 ms`, 500× ECDH handshakes `993.2 ms`) | `4s GC=(1/0/0)` · **`531 B/rt`** *(client+srv)* |
| **TCP 200 Conns — AES-256-GCM Soak** | `127.0.0.1` InProc, `ECDH + AES-256-GCM`, `6s` (`0` errors) | **109,177 rt/s** (`218,354 pkt/s`, RSS `113.7 MB`, Handles `1,060`) | `6s GC=(18/6/3)` · **`556 B/rt`** *(client+srv)* |
| **`ws://` 200 Conns Round-Trip** | `127.0.0.1` InProc, `CRC32 + LcgXor` *(obfuscation)*, `4s` | **105,276 rt/s** (`210,551 pkt/s`, P50 `1.59 ms`, P99 `6.87 ms`) | `4s GC=(10/1/0)` · **`538 B/rt`** *(client+srv)* |
| **`wss://` TLS 1.3 100 Conns** | `127.0.0.1` InProc, **TLS 1.3** + `CRC32 + LcgXor`, `4s` | **136,028 rt/s** (`272,055 pkt/s`, P50 `0.52 ms`, P99 `3.83 ms`) | `4s GC=(4/0/0)` · **`534 B/rt`** *(client+srv)* |
| **`ws://` Coalesced Broadcast Burst** | `127.0.0.1` InProc, `200 conns × 100 frames` (`20,000` frames) | **1,068,810 frames/s** (`18.71 ms` drain, `20.30×` coalescing) | `985` socket batches |
| **Clean-Room KCP (`PixiuKcpEngine`)** | `127.0.0.1` InProc, `60 conns`, `0ms RTT / 0% loss` vs **`40ms RTT / 12% bidir loss`** | **`52,053 rt/s`** (P50 `1.02 ms`) / **`679 rt/s`** (P50 `62.60 ms` under 12% bidir loss) | Engine kernel **`0.0 B/op`** *(UDP proxy harness `1.1–4.6 KB/rt`)* |
| **`DualRingGridAoi` Extreme `mapSpread=0`** | Single-thread kernel, **100 / 200 / 500 entities 100% stacked in 1 cell** (80% Player + 20% Monster observers) | **`0.073 ms` / `0.271 ms` / `1.825 ms` per tick** (P99 `3.489 ms` @ 500 entities vs `50 ms` 20Hz budget) | **`0.0 B/tick`** |
| **GAS-Lite 4-Pillar Combat Tick** | Single-thread NativeAOT, `500 players + 1,000 monsters + 161 projectiles @ 20Hz` | **Avg `0.49 ms/tick` / P99 `0.88 ms/tick`** | **`0.0 B/tick`** (`GC=0/0/0`) |
| **NativeAOT Standalone Hosts** | `win-x64` (`<PublishAot>true</PublishAot>`, `0` managed `Host.dll`, `0` `IL2xxx`/`IL3xxx`) | `Gateway.Host`: **~6.9 MB** · `Battle.Host`: **~4.1 MB** | Zero JIT / zero runtime deps |

---

## Documentation & Governance

- **Full English Wiki Manual**: [docs/Pixiu-Wiki.en.md](docs/Pixiu-Wiki.en.md)
- **简体中文完整使用手册**: [docs/Pixiu-Wiki使用手册.md](docs/Pixiu-Wiki使用手册.md)
- **Reproducible Benchmarks & 2-VM Guide**: [benchmarks/README.md](benchmarks/README.md)
- **Changelog**: [CHANGELOG.md](CHANGELOG.md)
- **API Stability, TFM Policy & Contributing**: [CONTRIBUTING.md](CONTRIBUTING.md)
- **Threat Model & Security Policy**: [SECURITY.md](SECURITY.md)

---

## Acknowledgments

Special thanks to the open-source projects that inspired `Pixiu`:
- **[SuperSocket](https://github.com/kerryjiang/SuperSocket)** (Apache-2.0, by Kerry Jiang) — pipeline filter architecture inspiration.
- **[KCP](https://github.com/skywind3000/kcp)** (MIT, by LinWei / skywind3000) — 24-byte ARQ wire specification implemented cleanly from scratch in `PixiuKcpEngine`.
- **[Microsoft Orleans](https://github.com/dotnet/orleans)** (MIT) — distributed virtual actor runtime powering the stateful outer cluster.

See [NOTICE](NOTICE) for complete third-party attributions and MIT license notice text.

---

## License

Licensed under the official [Apache License, Version 2.0](LICENSE). See [NOTICE](NOTICE) for third-party attributions.
