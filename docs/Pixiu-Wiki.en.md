# Pixiu `/ˈpiːʃjuː/` Framework Foundation Wiki Manual

**English Wiki** | [简体中文 Wiki](Pixiu-Wiki使用手册.md) | [Back to Home](../README.md)

> **Engineering Focus**: **NativeAOT Real-Time Edge & Combat Hot Path** (4-protocol gateway, clean-room zero-GC `PixiuKcpEngine`, all-entity-observer Dual-Ring AOI, GAS-Lite combat pipeline) · **Layered WAL Durability & Local-DB-Transaction Exact-Once Settlement** (unbuffered `IWalOutbox` + `WalDurabilityMode` + `WalOutboxRelay` + L1 `IdempotencyLedger` paired with **L2 `AdoNetTransactionalInbox` unique-constraint local transactions**)
> **Applicable Version**: `1.3.2` (**`.NET 10.0` (LTS) + `.NET 11.0` Dual-TFM** + Verified NativeAOT + Microsoft Orleans `10.0`)
> **Local Build Feed**: `./artifacts/nupkgs` (build locally via `dotnet pack Pixiu.slnx -c Release -o ./artifacts/nupkgs`)

---

## Table of Contents
1. [Architecture Overview & 9-Package Matrix](#1-architecture-overview--9-package-matrix)
2. [5-Minute Quick Start (Templates & One-Stop Package)](#2-5-minute-quick-start-templates--one-stop-package)
3. [Multi-Protocol Gateway, Edge Security & Login Queue (`Pixiu.Gateway`)](#3-multi-protocol-gateway-edge-security--login-queue-pixiugateway)
4. [Roslyn Incremental Source Generators (`Pixiu.Generators`)](#4-roslyn-incremental-source-generators-pixiugenerators)
5. [Real-Time Simulation & Combat Engine (`Pixiu.Battle`)](#5-real-time-simulation--combat-engine-pixiubattle)
6. [Time & Scheduling System: Timing Wheel, Cron, Lazy Reset & Activities](#6-time--scheduling-system-timing-wheel-cron-lazy-reset--activities)
7. [Zero-GC Game Algorithms Library (`Pixiu.Algorithms`)](#7-zero-gc-game-algorithms-library-pixiualgorithms)
8. [Control Plane, Crash-Safe Persistence, Hot Config & Orleans 10 Cluster](#8-control-plane-crash-safe-persistence-hot-config--orleans-10-cluster)
9. [Linux Production Deployment & Bandwidth Sizing](#9-linux-production-deployment--bandwidth-sizing)
10. [Verified Benchmark Reference Table](#10-verified-benchmark-reference-table)

---

## 1. Architecture Overview & 9-Package Matrix

`Pixiu` adopts a **"NativeAOT Multi-Protocol Edge Gateway + NativeAOT Real-Time Battle Node + Orleans 10 Outer Business Cluster"** hybrid architecture: latency-critical real-time paths are 100% NativeAOT with zero reflection and zero GC pauses, while complex stateful outer gameplay (profiles, inventory, guilds, mail, auction house, settlement) runs on Orleans 10 — with **zero `Orleans.Client` coupling** on Gateway or Battle processes.

```mermaid
flowchart LR
    Client["Game Clients\nTCP / UDP / KCP / WS(S)"] --> GW["Pixiu.Gateway.Host (NativeAOT)\n• 14B Frame + AEAD + Anti-Replay\n• Login Queue LoginAdmission\n• Dual-Channel + MTU Coalescing + 3-Tier QoS\n• 300s Ring Metrics & Prometheus"]
    GW -->|"BattlePlaneBridge\nInternalRpc (13000..15999)"| Battle["Pixiu.Battle.Host (NativeAOT)\n• Sparse-Set Lite-ECS\n• Dual-Ring AOI + 3-Tier Causal Sync\n• Combat Primitives + A* Anti-Cheat\n• Timing Wheel + IWalOutbox"]
    GW -->|"OuterPlaneBridge\nInternalRpc (10000..12999, 16000+)"| Outer["Pixiu.Outer.Host (Orleans 10 Silo)\n• OuterIngressServer\n• ClusterDirectoryGrain\n• SessionAnchorGrain\n• SettlementConsumerGrain"]
    Battle -->|"At-Least-Once WAL Relay"| Outer
    Outer --> DB[("PostgreSQL / Redis")]
```

### Why a Hybrid Architecture (`NativeAOT` + `Orleans 10`)?
- **Eliminates Tail-Latency Jitter of "All-in-Actor" Real-Time Combat**: 20–60 Hz movement/collision ticks, 500-entity AOI broadcasts, and UDP/KCP datagram coalescing account for ~95% of packet volume. Running them inside large-heap JIT actor silos risks cross-grain serialization tax and Gen2 GC spikes (rubber-banding). `Pixiu` isolates both **Edge Gateways** and **Battle Servers** as **100% NativeAOT zero-reflection, zero-GC** single-file binaries (4–7 MB).
- **Eliminates Distributed-Lock Hell of "All-Bare-Metal" Outer Systems**: Inventory, trading, billing, guilds, and mail demand strict transactional consistency and rapid iteration. Delegating them to **Orleans 10 Virtual Actors** serializes per-player mutations automatically without fragile manual Redis locks.
- **Zero-Coupling Binary Bridge**: Edge and Battle nodes have **zero `Orleans.Client` dependency**. They bridge into the Orleans cluster via multiplexed 28B `InternalRpc` and crash-safe `IWalOutbox` + `WalOutboxRelay`, isolating fault blast radiuses while guaranteeing zero lost combat settlements even across Outer cluster restarts.

### Full 9-Package Matrix (Lock-Step Version `1.3.2` · Dual-TFM `net10.0` LTS + `net11.0`)

For maximum simplicity, install **`Pixiu` (1 package)** to get the entire Pure-AOT stack (`Core + Gateway + Battle + Client + Protobuf.Bindings + Generators`) with zero Orleans or forced `Google.Protobuf` runtime overhead (unused subsystems are trimmed automatically under `<PublishAot>true</PublishAot>`). For strict microservice separation or Orleans 10 Silos, reference the role-specific packages below:

| # | NuGet PackageId | Version | Role & Contents |
| ---: | :--- | :---: | :--- |
| 0 | [**`Pixiu`**](https://www.nuget.org/packages/Pixiu) *(Pure-AOT One-Stop Bundle)* | [![NuGet](https://img.shields.io/nuget/v/Pixiu.svg)](https://www.nuget.org/packages/Pixiu) | **Zero-Config All-in-One**: Transitively brings in `Pixiu.Core` + `Pixiu.Gateway` + `Pixiu.Battle` + `Pixiu.Client` + `Pixiu.Protobuf.Bindings` + embedded `Pixiu.Generators` (`0` AOT warnings). Add `Pixiu.Outer.Orleans` only in Orleans Silo projects |
| 1 | [**`Pixiu.Core`**](https://www.nuget.org/packages/Pixiu.Core) | [![NuGet](https://img.shields.io/nuget/v/Pixiu.Core.svg)](https://www.nuget.org/packages/Pixiu.Core) | 100% NativeAOT foundation: multi-protocol transport (`TCP`/`UDP`/`KCP`/`WSS`), pluggable frame codec/AEAD/compression, multiplexed `InternalRpc`, telemetry/AdminHttp/audit/circuit-breaker/TraceId, cluster directory, dual-engine WAL + `WalOutboxRelay` + `WriteBehindStore`, hot-reload config, 8 game algorithm suites & scheduling, plus embedded `Pixiu.Generators` |
| 2 | [**`Pixiu.Gateway`**](https://www.nuget.org/packages/Pixiu.Gateway) | [![NuGet](https://img.shields.io/nuget/v/Pixiu.Gateway.svg)](https://www.nuget.org/packages/Pixiu.Gateway) | Multi-protocol dual-plane gateway, launch-day login queue, maintenance whitelist & graceful drain, battle/outer auto-discovery (`+ Pixiu.Core`) |
| 3 | [**`Pixiu.Battle`**](https://www.nuget.org/packages/Pixiu.Battle) | [![NuGet](https://img.shields.io/nuget/v/Pixiu.Battle.svg)](https://www.nuget.org/packages/Pixiu.Battle) | Sparse-Set ECS, Dual-Ring Hysteresis AOI, 3-tier causal sync, **GAS-Lite ability/projectile/hook pipeline**, combat primitives, zero-GC A* anti-cheat & `BattleNodeServer` (`+ Pixiu.Core`) |
| 4 | [**`Pixiu.Outer.Abstractions`**](https://www.nuget.org/packages/Pixiu.Outer.Abstractions) | [![NuGet](https://img.shields.io/nuget/v/Pixiu.Outer.Abstractions.svg)](https://www.nuget.org/packages/Pixiu.Outer.Abstractions) | Orleans 10 Grain interfaces & pluggable extension contracts (ideal for standalone `HttpApi` / GM services without pulling in `Orleans.Server`) |
| 5 | [**`Pixiu.Outer.Orleans`**](https://www.nuget.org/packages/Pixiu.Outer.Orleans) | [![NuGet](https://img.shields.io/nuget/v/Pixiu.Outer.Orleans.svg)](https://www.nuget.org/packages/Pixiu.Outer.Orleans) | `OuterIngressServer`, built-in foundation Grains & zero-activation `InMemoryOnlineRoleTracker` (`+ Outer.Abstractions` & `Core`) |
| 6 | [**`Pixiu.Client`**](https://www.nuget.org/packages/Pixiu.Client) | [![NuGet](https://img.shields.io/nuget/v/Pixiu.Client.svg)](https://www.nuget.org/packages/Pixiu.Client) | Zero-reflection C# client & load-test bot SDK (`TCP`/`WS(S)`, custom frame codecs, AEAD/compression, concurrent `RequestAsync`, login queue events & 15s auto-reconnect) |
| 7 | [**`Pixiu.Protobuf.Bindings`**](https://www.nuget.org/packages/Pixiu.Protobuf.Bindings) | [![NuGet](https://img.shields.io/nuget/v/Pixiu.Protobuf.Bindings.svg)](https://www.nuget.org/packages/Pixiu.Protobuf.Bindings) | MSBuild pre-compile zero-drift `.proto` / binary `FileDescriptorSet` (`.desc`) / `pixiu.proto.json` -> `[assembly: PixiuMessage]` binding generator (bundled in `Pixiu`, zero runtime DLL) |
| 8 | [**`Pixiu.Templates`**](https://www.nuget.org/packages/Pixiu.Templates) | [![NuGet](https://img.shields.io/nuget/v/Pixiu.Templates.svg)](https://www.nuget.org/packages/Pixiu.Templates) | `dotnet new` scaffolding templates: `pixiu-gateway`, `pixiu-battle`, `pixiu-outer`, `pixiu-demo` |

---

## 2. 5-Minute Quick Start (Templates & One-Stop Package)

### 0. 30-Second Visual Arena Showcase (Zero Nginx)

<p align="center">
  <img src="assets/showcase.gif" alt="Pixiu 30-Second Real-Time Visual Arena Showcase" width="100%" />
</p>

`Pixiu.Gateway`'s embedded `MonitoringHttpServer` directly hosts a single-file HTML5 Canvas arena at **`http://localhost:15000/demo`**:

```bash
# Option 1: Scaffold via template
dotnet new pixiu-demo -n MyPixiuDemo
cd MyPixiuDemo && dotnet run

# Option 2: Run directly from repository
dotnet run --project samples/Pixiu.Showcase.Arena -c Release

# Option 3: Docker Compose (no local .NET 11 SDK needed)
docker compose up --build
```

Open **`http://localhost:15000/demo`** to inspect:
- **Click any unit**: inspect its green (`enterRadius=230`) / red (`leaveRadius=285`) Dual-Ring Hysteresis AOI and live enter/leave ripples;
- **Dual-channel split**: `WASD` movement streams over blue UDP trails, while Left-Click/`Space` (`Sector2D` 90° cone) and Right-Click/`E` (`Obb2D` 250×66 beam) fire guaranteed TCP skill beams;
- **Chaos & stress controls**: 500-entity one-click benchmark, 0%~30% packet-loss slider, GM kick + 15s seamless reconnect (`ReconnectReq 1007`), live RSS/heap & `↑Rx / ↓Tx` throughput charts, Zero-GC ECG (`✓ Zero GC Pause`), and P50/P95/P99 latency histograms.

### 1. Install Scaffolding Templates
```bash
# From NuGet
dotnet new install Pixiu.Templates

# Or from local build output
dotnet pack Pixiu.slnx -c Release -o ./artifacts/nupkgs
dotnet new install ./artifacts/nupkgs/Pixiu.Templates.1.3.2.nupkg
```

### 2. Optional Local `NuGet.config` (Offline / Local Feed Development)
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

> **Minimal single-package setup**: Run **`dotnet add package Pixiu`** in any `.NET 11` project to get Gateway, Battle ECS/AOI, Client SDK, Dual-Engine WAL, Algorithms, Scheduling, and Roslyn Source Generators in one line.

### 3. Scaffold a 3-Tier Distributed Cluster
```bash
dotnet new pixiu-gateway -n MyGame.Gateway -o src/MyGame.Gateway
dotnet new pixiu-battle  -n MyGame.Battle  -o src/MyGame.Battle
dotnet new pixiu-outer   -n MyGame.Outer   -o src/MyGame.Outer
```

> **Recommended startup order**: Start `MyGame.Outer` (Orleans Silo + `OuterIngressServer`) → `MyGame.Battle` (`BattleNodeServer`) → `MyGame.Gateway`.

---

## 3. Multi-Protocol Gateway, Edge Security & Login Queue (`Pixiu.Gateway`)

### 1. Co-Hosting TCP / UDP / KCP / WebSocket & Login Surge Queue
```csharp
using Pixiu.Gateway.Core;
using Pixiu.Protocol;
using Pixiu.Transport;

var options = new GatewayOptions
{
    GatewayId = "gw-1",
    MonitoringHttpIp = "0.0.0.0",
    MonitoringHttpPort = 15000,         // Exposes /api/metrics/snapshot, /api/metrics/history, /metrics, /health
    OutboundShardCount = 16,
    OutboundEnableAdaptiveCoalescing = true,
    OutboundTargetTickHz = 20,          // Clamps micro-coalescing window <= 4ms at 20Hz; 0ms at 120Hz

    // Edge security & anti-replay
    EnableAntiReplay = true,            // 64-bit sliding anti-replay window
    MaxPacketsPerSecPerSession = 60,    // Per-session inbound rate limit
    MaxAuthPerSecPerIp = 20,            // Per-IP authentication rate limit
    ReconnectGraceSeconds = 15.0,       // 15s queue-exempt seamless reconnect window

    // Launch-day login surge protection & priority queue
    MaxOnlineRoles = 1200,
    MaxAdmissionsPerSecond = 60,        // Smooth drip rate even when 0 players online
    AdmissionBurst = 10,
    MaxLoginQueueSize = 5000,
    QueueStatusPushIntervalMs = 2000,
    QueuePriorityResolver = (session, payload) => 0, // Higher value = higher priority; strict FIFO within same tier

    Transport = new TransportServerOptions { MaxConnections = 20_000, IdleTimeoutSeconds = 120 },
    Protocol = new ProtocolOptions
    {
        ValidateCrc32 = true,
        // IMPORTANT: LcgXorPacketCipher is stream obfuscation only (NOT cryptographic encryption).
        // Public Internet deployments MUST enable AeadCipher = AesGcmPacketCipher.Instance or wss:// TLS 1.3!
        AeadCipher = AesGcmPacketCipher.Instance,
        Compressor = BrotliPacketCompressor.Fastest, // Transparent compression for payloads >= 256B
        CompressionThresholdBytes = 256,
    },
    // Fail-Closed default: GatewayServer requires an IGatewayAuthenticator (e.g. HmacTicketGatewayAuthenticator) unless AllowInsecureDevAuth = true
    AllowInsecureDevAuth = false,
    InitialServiceState = GatewayServiceState.Open,
};

var ticketAuthenticator = new HmacTicketGatewayAuthenticator(hmacSecretKey32Bytes);

options.Transport.Listeners.Add(new ListenEndpointOptions { Ip = "0.0.0.0", Port = 20481, Protocol = TransportProtocol.Tcp });
options.Transport.Listeners.Add(new ListenEndpointOptions { Ip = "0.0.0.0", Port = 20482, Protocol = TransportProtocol.Udp });
options.Transport.Listeners.Add(new ListenEndpointOptions { Ip = "0.0.0.0", Port = 20483, Protocol = TransportProtocol.Kcp });
options.Transport.Listeners.Add(new ListenEndpointOptions
{
    Ip = "0.0.0.0",
    Port = 20484,
    Protocol = TransportProtocol.WebSocket,
    WebSocket = new WebSocketTransportOptions { Path = "/ws", Certificate = null /* Pass X509Certificate2 for wss:// */ },
});
```

### 2. Wire Frame Header & Built-In Control Protocol IDs (`GatewayProtoIds`)
- **14-Byte Big-Endian Frame Header**: `[TotalLength:4B][ProtoId:2B][MessageId:4B][Crc32:4B][Payload...]`
- **Default Plane Routing**: `1000..1999` → `GatewayLocal`; `13000..15999` → `BattleRealtime`; other `>= 10000` → `OuterBusiness`.

| ProtoId | Constant | Dir | Auth | Big-Endian Binary Payload |
| ---: | :--- | :---: | :---: | :--- |
| `1001` | `HeartbeatReq` | C→S | No | `[clientTs:8B]` |
| `1002` | `HeartbeatRes` | S→C | — | `[clientTs:8B][serverUtcMs:8B]` |
| `1003` | `AuthReq` | C→S | No | Verified by `IGatewayAuthenticator` (recommended: `PixiuAuthTicket` + `HMAC-SHA256` + 64B `ECDH P-256` ephemeral public key; dev placeholder requires `AllowInsecureDevAuth = true`) |
| `1004` | `AuthRes` | S→C | — | `[ok:1B][roleId:8B][cryptoSeed:4B][reconnectToken:16B][optional serverEcdhPub:64B]` (under ECDH, `cryptoSeed` is 0 on wire and `reconnectToken` is XOR-masked with HKDF material — zero plaintext keys on wire) |
| `1005` | `BindSideChannelReq` | C→S (UDP) | No | `[roleId:8B][reconnectToken:16B]` (24B, 128-bit constant-time token verification; dynamic primary-route delegation) |
| `1006` | `BindSideChannelRes` | S→C (UDP) | — | `[ok:1B]` |
| `1007` | `ReconnectReq` | C→S | No | `[roleId:8B][reconnectToken:16B]` (queue-exempt fast lane) |
| `1008` | `ReconnectRes` | S→C | — | `[ok:1B][newRouteVersion:4B][restoredCryptoSeed:4B][rotatedReconnectToken:16B]` (25B; rotates token & restores `ReplayWindow`) |
| `1009` | `QueueStatusPush` | S→C | — | `[state:1B(0=Queued/1=Full/2=Cancelled)][pos:4B][total:4B][estWaitSec:4B]` |
| `1010` | `QueueCancelReq` | C→S | No | Empty payload |
| `1011` | `MaintenanceNoticePush` | S→C | — | `[state:1B(0=Open/1=Maint/2=Draining)][countdownSec:4B][reasonUtf8...]` |
| `1012` | `RekeyNotify` | S→C | — | `[nextKeyEpoch:4B][rekeySalt:16B]` (AEAD transparent `HKDF-SHA256` session key rotation) |
| `1013` | `RekeyAck` | C→S | Yes | `[ackedKeyEpoch:4B]` (encrypted under newly derived `nextKeyEpoch` key with reset `MessageId = 1`) |

### 3. Security Hardening, Graceful Drain & Pluggable Frame Codecs
- **Maintenance Whitelist & Concurrent Bounded Drain**:
  ```csharp
  gateway.EnterMaintenance("Scheduled maintenance"); // /health returns 503 for LB de-registration; whitelisted GMs still admitted
  gateway.ResumeOpen();                              // /health returns 200

  await gateway.DrainAndStopAsync(
      graceTimeout: TimeSpan.FromSeconds(15),
      reason: "Server shutting down for maintenance",
      beforeTransportStop: async ct =>
      {
          await writeBehindStore.FlushAllAsync(ct);
          await auditSink.FlushAsync(ct);
      });
  ```
- **Directional AES-256-GCM & Monotonic Outbound Nonces**: 12B Nonce `[6..8]` explicitly separates `ClientToServer (0x4158)` and `ServerToClient (0x4159)`; `GatewaySession` assigns strictly increasing non-zero `OutboundSequence` values for all server pushes (`messageId == 0`) and preserves both `ReplayWindow64` and `OutboundSequence` across reconnects.
- **Non-Blocking UDP/KCP Backpressure & Authenticated KCP NAT Migration**: Receive loops never block on per-session pipe backpressure (slow peers drop datagrams into `TotalDroppedDatagrams` without affecting the port); `AllowNatMigration` commits peer endpoint updates only after receiving an authenticated/decrypted valid packet.
- **Pluggable Wire Frame Codec (`IPacketFrameCodec`)**: Implement 4 methods on `IPacketFrameCodec` to support legacy 8-byte little-endian headers or custom magic frames with zero changes to gateway internals.

### 4. 3-Tier Downlink QoS Priorities
- `OutboundPriority.Critical`: Skills, HP/death, chat, trades — `0 ms` direct dispatch over reliable primary channel, never dropped by backpressure.
- `OutboundPriority.Normal`: Movement & attribute sync — micro-coalesced, offloaded to UDP side-channel when bound, shed above 85% buffer watermark.
- `OutboundPriority.Low`: Damage floaters & cosmetic VFX — shed first above 70% buffer watermark.

### 5. Embedded Telemetry, Prometheus, `AdminHttp` & Rolling Audit Logs (`Pixiu.Observability`)
- Built-in endpoints: `GET /health`, `GET /api/metrics/snapshot`, `GET /api/metrics/history?seconds=300`, `GET /metrics`.
- Optional bearer-authenticated `AdminHttp` (`EnableAdminHttp = true`, constant-time token check): `/admin/maintenance`, `/admin/queue-limits`, `/admin/session`, `/admin/kick`, `/admin/drain`.
- `SlowCallMonitor`, per-node `CircuitBreaker`, end-to-end 64-bit `PixiuTraceContext`, and non-blocking `FileAuditLogSink` (zero-reflection `Utf8JsonWriter` rolling JSONL).

---

## 4. Roslyn Incremental Source Generators (`Pixiu.Generators`)

> Automatically enabled whenever a project references `Pixiu`, `Pixiu.Core`, `Pixiu.Gateway`, `Pixiu.Battle`, or `Pixiu.Outer.Orleans`.

### 1. Zero-`protoc` Pure `Span<byte>` Serializer (`[PixiuBinary]` / `[PixiuIgnore]`)
```csharp
using Pixiu.Protocol;

[PixiuBinary]
[PixiuMessage(13101, RoutePlane.BattleRealtime)]
public partial struct FastMoveReq
{
    public float MoveX { get; set; }
    public float MoveY { get; set; }
    public float Heading { get; set; }

    [PixiuIgnore]
    public int LocalSequenceCache { get; set; }
}

Span<byte> buf = stackalloc byte[req.GetEncodedSize()];
int written = req.Encode(buf);
var decoded = FastMoveReq.Decode(buf[..written]);
```

### 2. Multi-Codec `[PixiuMessage]`, Orleans Outer Native Binding & `ProtoRouteTable.Merge`
Automatically detects both inbound decoders and symmetric outbound encoders (`PixiuPacketSerializer<T>`) with zero mandatory third-party dependencies:
1. `[PixiuBinary]` (`T.Decode(ReadOnlySpan<byte>)` / `T.ToBytes()`)
2. `Google.Protobuf` (`T.Parser.ParseFrom(...)` / `MessageExtensions.ToByteArray`)
3. `MemoryPack` (`[MemoryPackable]`)
4. `MessagePack-CSharp` (`[MessagePackObject]`)
5. Custom `static Decode(ReadOnlySpan<byte>)` + `ToBytes()` / `GetEncodedSize()+Encode(Span<byte>)`, `static Codec`, or zero-copy `PooledPacket` / `OuterPacketEnvelope`.

When `Pixiu.Outer.Abstractions` is referenced, `Pixiu.Generators` conditionally emits `PixiuOuterHandlerBindings.g.cs` (zero Orleans pollution in Pure-AOT projects!), supporting typed RPC return values (`ValueTask<TResponse>` / `Task<TResponse?>`), `OuterPacketContext.SetReply<T>` / `PushToSelfAsync<T>`, custom `TContext` sync/async factories, and 1-line Orleans Silo DI registration:

```csharp
using Microsoft.Extensions.DependencyInjection;
using Pixiu.Gateway.Core;
using Pixiu.Outer.Abstractions;
using Pixiu.Protocol;
using Pixiu.Protocol.Generated;

public sealed class ShopOuterHandlers(IShopDomainService shop)
{
    [PixiuHandler] // Auto-extracts ShopBuyRes [PixiuMessage] ProtoId & encodes zero-reflection!
    public async ValueTask<ShopBuyRes> OnBuy(OuterPacketContext ctx, ShopBuyReq req)
    {
        var gold = await shop.BuyAsync(ctx.RoleId, req.ItemId, req.Count, ctx.CancellationToken);
        await ctx.PushToSelfAsync(new WalletChangedPush { Gold = gold });
        return new ShopBuyRes { Ok = true, RemainingGold = gold };
    }
}

// 1. Orleans Silo DI auto-wiring + onion-ordered IOuterPacketFilter middleware
builder.Services.AddShopOuterHandlersOuterHandlers();
builder.Services.AddSingleton<IOuterPacketFilter, AuditAndErrorOuterFilter>();

// 2. Custom range overrides & multi-module route merging directly into GatewayOptions
ProtoRouteTable routeTable = ProtoRouteTable.Merge(
    throwOnConflict: true,
    PixiuGeneratedProtocol.CreateRouteTable(
        rangeOverrides: [new ProtoRouteRangeRule(10000, 12999, RoutePlane.OuterBusiness, RequiresAuth: true)]),
    guildModuleRouteTable);
var gwOptions = new GatewayOptions { RouteTable = routeTable };

// 3. Real-time plane static dispatcher & client concurrent RequestAsync<TReq, TRes>
var dispatcher = new StaticMessageDispatcher<BattleContext>()
    .RegisterGeneratedHandlers(new BattleSkillHandlers())
    .Freeze();
ShopBuyRes res = await client.RequestAsync<ShopBuyReq, ShopBuyRes>(new ShopBuyReq { ItemId = 101, Count = 1 });
```

Compile-time analyzer rules `PIXIU001..PIXIU008` catch duplicate `ProtoId` bindings, invalid handler signatures, missing `partial` modifiers, unsupported `[PixiuBinary]` fields, unannotated/unencodable `TResponse` return types (`PIXIU007` Error), and cross-plane `OuterPacketContext` route mismatches (`PIXIU008` Warning) at build time.

### 3. Build-Time Zero-Drift `.proto` / `FileDescriptorSet` / `pixiu.proto.json` Bindings (`Pixiu.Protobuf.Bindings`)
Bundled automatically inside `Pixiu` (or installable standalone in a shared `MyGame.Proto` contract library alongside `Pixiu.Core`), running `AfterTargets="Protobuf_Compile" BeforeTargets="CoreCompile"` to emit `obj/.../PixiuProtobufBindings.g.cs` (`[assembly: PixiuMessage(...)]`) with zero Git drift and zero runtime dependencies while keeping `Pixiu.Generators` 100% codec-agnostic:
- **Mode A (Standard Proto Custom Options — `import "pixiu/options.proto";` auto-injected into `Grpc.Tools` `AdditionalImportDirs`)**: `option (pixiu.msg) = { id: 16001, plane: OUTER_BUSINESS, auth: true };`
- **Mode B (Zero-Import Comment Directives)**: `// @pixiu(16002, OuterBusiness, auth=true)`
- **Mode C (Non-Invasive `pixiu.proto.json` Manifest)**: Map client-owned `.proto` messages externally; build fails immediately with `PIXIUPROTO003` if `.proto` renames or deletes a mapped message. Downstream `[PixiuHandler]` projects referencing `MyGame.Proto` resolve request/reply `ProtoId`s automatically across assembly boundaries with automatic `CS0436`-free multi-module `PixiuGeneratedProtocol_{Module}` isolation.

---

## 5. Real-Time Simulation & Combat Engine (`Pixiu.Battle`)

1. **Sparse-Set Lite-ECS (`Pixiu.Ecs`)**: 32-bit generational `Entity` handles, Swap-Remove dense `ComponentPool<T>`, deferred destruction, and deterministic `SceneSystemPipeline` (`Input → Move/Nav → AI/HFSM → Combat/Buff → AOI → SyncBroadcast`).
2. **Dual-Ring Hysteresis AOI (`Pixiu.AOI`)**: Separate `enterRadius` and `leaveRadius` eliminate cell-boundary Enter/Leave storms; supports stealth flags and radius queries.
3. **3-Tier Causal Sync Engine (`Pixiu.Sync`)**:
   - **Tier-1 (Causal Ordered Events)**: AOI enter/leave, skill casts, death/respawn, and `SceneResyncBegin/End` full-resync barriers (never reordered or dropped).
   - **Tier-2 (Coalesced State Snapshots)**: Multiple intra-tick position/HP updates coalesce into the latest value; stationary entities emit zero bytes.
   - **Tier-3 (Transient VFX)**: Damage numbers & hit sparks, droppable under bandwidth pressure.
4. **Combat Primitives (`Pixiu.Combat.Core`)**: `StateTagFlags` (64-bit bitmask), `AttrTable` + `DefaultLayeredAttrAggregator`, `CooldownTable`, reentrancy-safe `BuffContainer` (stack policies, mutex categories, DoT/HoT), 10%-hysteresis `ThreatTable`, `IDamageRule`, and zero-GC `RingBufferBattleEventSink`.
5. **NativeAOT Zero-GC GAS-Lite Ability & Combat Pipeline (`Pixiu.Combat.Core`)**: Follows *"Mechanism, Not Policy"* (100% genre-agnostic, zero table/formula lock-in, mounted lazily on `CombatProfileComponent` with zero array overhead on idle entities):
   - **`AbilityTimelineRunner` & `ChargeCooldownTable`**: Lazy multi-charge cooldowns (continuous timer across consecutive casts, carry-over `ModifyCooldown`, non-destructive interrupt lockouts `ApplyLockout` + `ReadyToCastRemainingMs`), Global Cooldown (GCD), `Windup -> Channeling (HitOffsetsMs) -> Recovery` state machine, `AllowCancelRecovery` animation-cancel, `CanCancelActiveCast` dodge-preemption, `CooldownCommitTiming.OnWindupComplete`, and **zero-ghost-frame auto-interruption** on `StateTagFlags` (`Dead | Stunned | Silenced`) or movement (`InterruptOnMove`).
   - **`SpatialTargetQuery` (`DualRingGridAoi.ForEachInBox` + `Geometry2D`)**: C# 13 `allows ref struct` zero-boxing visitor combining AOI grid coarse culling, 5 shapes (`Circle`, `Ring` donut safe-inner zone, `Sector`, `Obb`/`FromBeam`, `Capsule`), `EntityKindMask` + `TargetRelation` + `StateTagFlags` filtering, and in-place Top-$K$ bounded sorting (`NearestFirst`, `FarthestFirst`, `LowestHpFirst`, `LowestHpRatioFirst`) directly into `Span<TargetHit>` (**`0 B` heap allocation**).
   - **`ProjectileArena` & `HitDeduplicator` / `ValueHitDeduplicator`**: Generational `ProjectileHandle` struct pool supporting **Swept Anti-Tunneling `Linear`** (`Capsule2D` sweep ordered by exact `Segment2D.IntersectsCircle(out hitT)` so hyper-fast single-target bolts always strike the frontmost blocker), **`Homing`** (with `Despawn` or `ContinueLinear` fallback), **`Boomerang`** (outbound + turnaround deduplicator reset + live return homing), and **`GroundZone`** (delayed warning meteors & periodic hazard zones), with same-tick spawn fences for safe child-shrapnel spawning inside hit/despawn callbacks.
   - **`CombatHookPipeline` & `DamageShieldBar`**: Earliest-expiration-first (FIFO) timed shield absorption (`DamageShieldBar`, bypassable via `DamageFlags.BypassShield`), priority-ordered `ICombatHook` stages (`BeforeCast`, `BeforeDamage` with multipliers & `MinimumRemainingHp` cheat-death floor, `AfterDamage` lifesteal/thorns, `OnKill`, `BeforeHeal`/`AfterHeal`), live `EcsCombatEntityAccessor`, and a shared **`MaxRecursionDepth` hard circuit breaker** (`CircuitBreakerTrips`) that mathematically prevents `StackOverflowException` from mutual-reflect or damage-heal infinite loops.
6. **Zero-GC A* Navigation & Movement Anti-Cheat (`Pixiu.Navigation`)**: Pooled `GridAStarPathfinder`, Supercover line-of-sight raycast, and `MovementAntiCheatValidator` (speed multiplier, teleport tolerance & obstacle collision checks).

---

## 6. Time & Scheduling System: Timing Wheel, Cron, Lazy Reset & Activities

> Namespace: `Pixiu.Scheduling` (built into `Pixiu.Core`, 100% NativeAOT).

- **`HashedTimingWheel`**: $O(1)$ zero-GC millisecond timers with 64-bit generational `TimerHandle` cancellation.
- **`AdjustableGameClock`**: Fixed UTC offset (independent of OS `tzdata`) with GM time-travel (`TravelToLocal`, `AdvanceBy`, `ResetToRealTime`) for testing timed world events and seasonal activities.
- **`GameResetRule`**: Zero-GC lazy daily/weekly/monthly cycle evaluation (`NeedsReset`, `GetCycleKey`, `GetServerOpenDay`) — never scan the full player database at 05:00!
- **`CalendarScheduler`**: 5-field and 6-field (second-precision) Cron scheduler with `MisfirePolicy` (`Skip` / `FireOnce` / `FireAll`) and persisted `lastTriggeredUtcMs` deduplication.
- **`ActivitySchedule` & `ActivityPhaseMonitor`**: Stateless evaluation of recurring Cron windows, server-open-day relative windows, and fixed holiday windows (`Upcoming -> Preview -> Active -> Ended`), recovering exact phase and remaining seconds immediately after a mid-event crash.

---

## 7. Zero-GC Game Algorithms Library (`Pixiu.Algorithms`)

> Namespace: `Pixiu.Algorithms.*` (built into `Pixiu.Core`, 0.00 B/op on hot paths, 100% NativeAOT).

1. **`SnowflakeIdGenerator`**: Lock-free CAS 64-bit IDs (`4.096M/s` per node) and JS-safe 53-bit IDs (`<= Number.MAX_SAFE_INTEGER` for WebSocket/H5 clients without `BigInt`), with clock-rollback protection.
2. **Deterministic RNG & Loot (`Pixiu.Algorithms.Random`)**: Value-type `Xoshiro256Rng`, $O(1)$ Walker `AliasSampler<T>`, `PrdTracker` pseudo-random crit distribution, and `PityCalculator` soft/hard gacha pity curves.
3. **`RankedSkipList<TKey, TScore>`**: $O(\log N)$ zero-allocation `GetRank`, `GetRange` 1-based pagination, and `GetAround` neighborhood queries.
4. **`AhoCorasickFilter`**: Immutable double-array/trie automaton with fullwidth-to-halfwidth normalization and punctuation-bypass resistance (`0 B` allocated on clean chat strings).
5. **`Geometry2D`**: Zero-GC `Circle2D`, `Sector2D`, `Obb2D`, `Capsule2D`, and `Polygon2D` intersection primitives (`526M+ checks/sec`).
6. **Routing & Matchmaking**: Deterministic 64-bit weighted `ConsistentHashRing<T>`, `EloRating`, `Glicko2Rating`, and time-expanding snake-draft `ExpandingMatchmaker<T>`.
7. **Flyweight Hierarchical FSM (`Pixiu.Algorithms.StateMachine`)**: Shared immutable `FsmDefinition` across 10,000+ AI entities with LCA hierarchical transitions (`0.00 B/op`).
8. **Caching (`Pixiu.Algorithms.Caching`)**: 16-stripe struct-intrusive `FastLruCache<TKey, TValue>` with TTL (zero `LinkedListNode` heap allocations) and mergeable `BloomFilter`.

---

## 8. Control Plane, Crash-Safe Persistence, Hot Config & Orleans 10 Cluster

### 1. Internal Multiplexed RPC & Cluster Routing (`Pixiu.InternalRpc` + `Pixiu.Cluster`)
- `InternalRpcServer` / `InternalRpcClient`: 28-byte multiplexed TCP framing, RTT heartbeats, bounded per-connection send channels (`4096`), and strict buffer-drain guards preventing `ArrayPool<byte>` Use-After-Free on slow/timed-out sockets.
- `InMemoryNodeRegistry` (least-loaded selection), `InMemorySceneDirectory` (`OwnerEpoch` CAS split-brain prevention), and two-phase `SceneHandoffCoordinator` with automatic rollback.

### 2. Asset-Safe Persistence & Exact-Once Settlement (`Pixiu.Persistence`)
- **`WriteBehindStore<TKey, TState>`**: Coalesces high-frequency dirty mutations in memory with Fencing Epoch CAS, bounded transient retries on `DrainAsync()`, and isolated `_onDeadLetter` callbacks.
- **`IWalOutbox` Dual-Engine Write-Ahead Log**: Fixed 68-byte Big-Endian records protected by CRC32 with automatic torn-tail truncation & `Flush(flushToDisk: true)` on startup recovery:
  - **`FileWalOutbox` (Single-File Atomic Compaction)**: Automatically rewrites surviving uncommitted records to `.tmp`, `fsync`s, and atomically swaps via `File.Move(..., overwrite: true)` when file size reaches `autoCompactThresholdBytes` (default `32 MB`) and dead-record ratio >= `minReclaimableRatio` (`0.70`).
  - **`SegmentedWalOutbox` (High-Throughput Segmented Rollover & Poison Evacuation)**: Rolls across `wal-000001.wal`, `wal-000002.wal`... (`32 MB` default), unlinks sealed segments via `File.Delete` the instant their pending events commit, and safely evacuates lingering poison uncommitted events from oldest stale segments (`fsync`ing to the active segment before deleting the old file, without reentrant rollover).
- **`WalOutboxRelay` Background Rate-Limited Pump**: Runs `RecoverUncommitted()` on `Start()`, groups fairly by `SceneId`, paces batches via a batch-coalescing token bucket (`MaxBatchSize` + `MaxEventsPerSecond`), marks returned `CommittedEventIds` committed on local WAL, and retries partial/failed batches at the head of each scene queue with exponential backoff. Connects in 1 line to `OuterPlaneBridge.ConsumeWalSettlementBatchAsync`.
- **`IOnlineRoleTracker` Zero-Activation Online Hint**: `OuterIngressServer` and `SessionAnchorGrain` maintain an $O(1)$ `InMemoryOnlineRoleTracker` (with atomic gateway-match removal to prevent stale logoffs from evicting roamed sessions), allowing `SettlementConsumerGrain` to pass `isActorOnline` to `ISettlementEventProcessor.ProcessAsync(evt, isActorOnline, ct)` without activating cold player Grains.
- **WAL Durability Matrix (`WalDurabilityMode`) & End-to-End Transactional Exact-Once Contract**:
  - Both `FileWalOutbox` and `SegmentedWalOutbox` write via unbuffered `SafeFileHandle` (`RandomAccess.Write`) and execute POSIX parent-directory `fsync` on atomic compaction:
    - `ProcessCrashSafe` *(default)*: **0 lost records on process crash or `SIGKILL` (`kill -9`)**; sudden hardware power cut may lose un-flushed OS dirty pages.
    - `GroupCommit`: `WalOutboxRelay` invokes `Flush(flushToDisk: true)` once per relay batch.
    - `FsyncEveryWrite`: calls `FlushToDisk` on every `Append` for per-record power-cut durability (SSD IOPS bound).
  - **L1 + L2 Single-DB Exact-Once Effect vs. Cross-DB Trades**: `WalOutboxRelay` provides **At-Least-Once** event delivery; `IdempotencyLedger` is an L1 bounded in-memory ring cache; production single-DB settlements use `AdoNetTransactionalInbox` / `AdoNetTransactionalSettlementProcessorBase` (`PostgreSQL ON CONFLICT DO NOTHING`, `SQLite INSERT OR IGNORE`, `MySQL INSERT IGNORE`, `SqlServer`) to execute the `event_id` unique-constraint insert and player asset mutation inside the **same local DB transaction**. Note that `WAL + Inbox` is **NOT** a distributed ACID transaction manager: multi-aggregate trades spanning separate databases (e.g. Player A ↔ Player B on different shards) require single-DB transaction consolidation or explicit business-layer TCC/Saga reservation & compensation.
  - **Cluster `WorkerId` Leases & Multi-Silo Directory Failover**: Use `LeasedSnowflakeIdGenerator.AcquireAsync(new OrleansWorkerIdLeaseProvider(grainFactory), nodeId)` for conflict-checked, partition-fenced Snowflake IDs, and register a shared `IClusterDirectoryStateStore` in multi-Silo clusters so `SceneRoute.OwnerEpoch` and `WorkerId` leases survive Silo failover.

### 3. Lock-Free Config Hot-Reload & Layered Node Configuration (`Pixiu.Config`)
- Gameplay data tables: `ConfigSnapshotStore<T>` provides zero-lock `Volatile` reads and atomic `Swap` (pairs seamlessly with Luban).
- Deployment config: `PixiuNodeConfigLoader` merges `Defaults < JSON < Custom IPixiuConfigSource (Nacos/Consul/Etcd) < PIXIU_* Env Vars < CLI Args` with fail-fast port collision validation and live `CreateGatewayWatcher` hot-reloading.

### 4. Decoupled Orleans 10 Outer Cluster (`Pixiu.Outer.Orleans`)
- Snapshot-based lock-free `OuterPlaneBridge` mesh with `StartAutoDiscovery`, cross-Silo active push relay (`109` / `110`), pluggable `ConfigurePixiuClustering` (`Localhost` / `Development` / `StaticPrimary` / custom `IOuterSiloClusteringConfigurator`), built-in `ClusterDirectoryGrain`, `SessionAnchorGrain`, `SettlementConsumerGrain`, and `ScheduledJobCoordinatorGrain`.
- **Native `[PixiuHandler]` DI, Cross-Silo `TraceId` & `IOuterPacketFilter`**: `OuterPacketHandlerRegistry.DispatchAsync` automatically restores `PixiuTraceContext.CurrentTraceId` from `OuterPacketEnvelope.TraceId` across Silo hops, executes onion-ordered `IOuterPacketFilter` middlewares (for slow-call telemetry, business-exception-to-error-packet translation, or per-ProtoId GM circuit breaking), and auto-discovers `IOuterPacketHandlerRegistrar` bindings registered via `services.Add{Handler}OuterHandlers()`.

---

## 9. Linux Production Deployment & Bandwidth Sizing

| Component | Recommended Placement | Key Operational Notes |
| :--- | :--- | :--- |
| **`Pixiu.Gateway.Host`** (NativeAOT ~6.9 MB) | **Host `systemd` (Preferred)** or Docker `--network=host` | Never use Docker bridge NAT (avoids `nf_conntrack` drops and preserves real client IPs for `IpRateLimiter`); set `LimitNOFILE=200000` |
| **`Pixiu.Battle.Host`** (NativeAOT ~4.0 MB) | **Open-World: Host `systemd`**; Instances: Docker `--network=host` + `--cpuset-cpus` | Avoid tight `--cpus` CFS throttling jitter; mount `SegmentedWalOutbox` / `FileWalOutbox` on local NVMe SSD |
| **`Pixiu.Outer.Host`** (Orleans 10) | **Docker / Kubernetes** (`network_mode: host` or direct CNI) | On 40+ core hosts, set `cpuset` + `mem_limit` (or `DOTNET_GCHeapCount` / `DOTNET_GCHeapHardLimit`) to bound ServerGC heaps |
| **PostgreSQL / Redis** | Dedicated bare-metal NVMe or managed cloud DB | Set Redis `maxmemory`; tune PG `checkpoint_completion_target=0.9` with off-site WAL archiving |

---

## 10. Verified Benchmark Reference Table (Full Conditions Disclosed)

> Environment: Windows 11 Pro (`10.0.26300`), `.NET 11.0.100` (Server GC), Intel Core i9-14900HX (`24C/32T`), **`145/145` tests passing on both `net10.0` and `net11.0`** (including C# `PixiuKcpEngine` ↔ official C `skywind3000/kcp` v1.7 `ikcp.c` P/Invoke interop & live multi-epoch AEAD Rekey), **0 `IL2xxx`/`IL3xxx` NativeAOT warnings & 0 managed `Host.dll` files**. Raw logs & CLI commands: [`../benchmarks/results/win11-local-1.3.0.txt`](../benchmarks/results/win11-local-1.3.0.txt) · [`../benchmarks/README.md`](../benchmarks/README.md).

| Suite / Scenario | Topology & Cipher / Condition | Measured Throughput / Latency | Window GC & Exact `B/op` |
| :--- | :--- | :--- | :--- |
| `Gateway.Host` / `Battle.Host` True NativeAOT | `win-x64` (`0` managed `Host.dll`, PE64 native verified) | **~6.9 MB** / **~4.1 MB** | Single-file, zero runtime deps |
| TCP 500 Conns — Plain | `127.0.0.1` InProc, `CRC32 + NoOp`, `4s` | **51,775 rt/s** (P50 `8.47 ms`, handshake `63.8 ms`) | `4s GC=(2/1/0)` · **`417 B/rt`** *(client+srv)* |
| TCP 500 Conns — LCG-XOR Obfuscation | `127.0.0.1` InProc, `CRC32 + LcgXor` *(non-crypto)*, `4s` | **52,440 rt/s** (P50 `8.03 ms`, handshake `51.7 ms`) | `4s GC=(1/0/0)` · **`410 B/rt`** *(client+srv)* |
| **TCP 500 Conns — Production AES-256-GCM** | `127.0.0.1` InProc, **`HMAC Ticket + ECDH(P-256)+HKDF + AES-256-GCM(+16B Tag)`**, `4s` | **51,596 rt/s** (P50 `8.54 ms`, 500× ECDH handshakes `993.2 ms`) | `4s GC=(1/0/0)` · **`531 B/rt`** *(client+srv)* |
| **TCP 200 Conns — AES-256-GCM Soak** | `127.0.0.1` InProc, `ECDH + AES-256-GCM`, `6s` | **109,177 rt/s** (RSS `113.7 MB`, `0` errors) | `6s GC=(18/6/3)` · **`556 B/rt`** *(client+srv)* |
| `ws://` 200 Conns / `wss://` TLS 1.3 100 Conns | `127.0.0.1` InProc, `4s` | **105,276 rt/s** / **136,028 rt/s** | **`538 B/rt`** / **`534 B/rt`** *(client+srv)* |
| `ws://` Coalesced Broadcast Burst | `127.0.0.1` InProc, `200 × 100 = 20,000` frames | **1,068,810 frames/s** (`18.71 ms`) | **20.30×** coalescing (`985` batches) |
| **Clean-Room `PixiuKcpEngine` (60 Conns)** | `0ms/0%` vs **`40ms RTT + 12% bidir loss`** | **52,053 rt/s** / **679 rt/s** (P50 `62.60 ms` @ 12% loss) | KCP state machine **`0.0 B/op`** |
| **`DualRingGridAoi` Extreme `mapSpread=0`** | Single-thread, **100 / 200 / 500 entities 100% stacked in 1 cell** (incl. 20% Monster observers) | **`0.073` / `0.271` / `1.825 ms/tick`** (P99 `3.489 ms` @ 500) | **`0.0 B/tick`** |
| **GAS-Lite 4-Pillar Combat Tick** | Single-thread NativeAOT, 500 players + 1,000 monsters + 161 projectiles @ 20Hz | **Avg `0.49 ms` / P99 `0.88 ms`** | **`0.0 B/tick`** (`GC=0/0/0`) |
| Algorithms: `Snowflake` / `Alias` / `Geometry2D` / `HFSM` | Single-thread steady-state kernels | **35.32M** / **176.12M** / **526.59M** / **28.86M op/s** | All **`0.00 B/op`** |
