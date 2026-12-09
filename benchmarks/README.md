# Pixiu Reproducible Benchmarks Guide (`v1.3.0`)

Raw unmodified console output for `v1.3.0` is archived in [`results/win11-local-1.3.0.txt`](results/win11-local-1.3.0.txt).

---

## 1. Measurement Methodology & Caveats

To avoid ambiguous or misleading benchmark claims, every `Pixiu.LoadTestBot` suite prints its exact measurement conditions:

1. **Topology (`InProc` vs `Cross-Process` vs `Cross-Host`)**:
   - `--mode inproc`, `cipher-bench`, `ws-bench`, `kcp-wan-bench`, and `soak` run both the load-generating client tasks and `GatewayServer` inside one process over `127.0.0.1` loopback so CI and developers can reproduce numbers with zero external setup. Because hundreds of client `Socket`/`ClientWebSocket` tasks share CPU cores and the managed heap with the server, **`B/op` (`GC.GetTotalAllocatedBytes(precise: true)`) in `inproc` mode includes both client-side async socket state machines and server-side pipeline allocations**.
   - Pure single-thread / multi-thread server kernels (`DualRingGridAoi`, `[PixiuBinary]`, `PixiuKcpEngine` steady-state ARQ ring, `AesGcmSessionCipher`, `SnowflakeIdGenerator`, `Geometry2D`, `AliasSampler`, `FsmInstance`) are measured directly via `GC.GetAllocatedBytesForCurrentThread()` and verified at **`0.0 B/op`** in both unit tests and `--mode aoi-dense-bench` / `--mode algo-bench`.
2. **GC Window Counts vs. Exact `B/op`**:
   - Under `.NET` Server GC (`<ServerGarbageCollection>true</ServerGarbageCollection>` on 32 logical cores), a 4–5 second window can report `GC=(0/0/0)` even when ~400–600 B/op of ephemeral Gen0 async task state is allocated, simply because the Gen0 budget on 32 heaps has not filled yet. **Always inspect both `{N}s窗口GC` and `精确均摊 B/往返 (B/rt)`** printed on the same line.
3. **Obfuscation (`LCG-XOR`) vs. Cryptographic AEAD (`AES-256-GCM`)**:
   - `--cipher xor` (`LcgXorPacketCipher`) is a fast non-cryptographic stream obfuscator + 8-byte dev `RoleId` placeholder auth (`AllowInsecureDevAuth = true`).
   - `--cipher aes-gcm` performs full **`HMAC-SHA256` binary ticket verification + ephemeral `ECDH (NIST P-256)` + `HKDF-SHA256` key derivation** during handshake (`~1.98 ms` per handshake at 500-way concurrency), followed by per-packet **256-bit `AES-GCM` AEAD** (`+16B` authentication tag, directional nonces).
4. **Exact Frame Counting**:
   - `--mode battle-siege` decodes the 14-byte big-endian frame header (`Length + ProtoId`) on every inbound TCP stream to report exact received frame counts rather than dividing byte volume by an assumed packet size.

---

## 2. One-Command Local Reproduction

Run from the repository root with `.NET 10` or `.NET 11` SDK installed:

```powershell
# Build Release binary (TreatWarningsAsErrors enabled)
dotnet build src/04.EdgeAndGateway/Pixiu.LoadTestBot/Pixiu.LoadTestBot.csproj -c Release

$exe = "src/04.EdgeAndGateway/Pixiu.LoadTestBot/bin/Release/net11.0/Pixiu.LoadTestBot"

# 1. CRC32 & LCG-XOR (obfuscation) vs AES-256-GCM (AEAD) raw throughput microbenchmark
& $exe --mode crc

# 2. Side-by-side TCP Plain vs LCG-XOR vs ECDH+AES-256-GCM round-trip benchmark
& $exe --mode cipher-bench --conns 500,1000 --duration 4 --payload 64

# 3. RFC 6455 WebSocket (ws:// & wss:// TLS 1.3) round-trip + coalesced burst benchmark
& $exe --mode ws-bench --ws-conns 200 --wss-conns 100 --duration 4 --payload 64

# 4. DualRingGridAoi mapSpread=0 extreme 100% same-cell co-location & mixed-observer benchmark
& $exe --mode aoi-dense-bench

# 5. Clean-room PixiuKcpEngine weak-network benchmark (0% loss vs 40ms RTT + 12% bidirectional loss)
& $exe --mode kcp-wan-bench --kcp-conns 60 --duration 4 --payload 64 --sim-rtt-ms 0  --sim-loss-pct 0
& $exe --mode kcp-wan-bench --kcp-conns 60 --duration 4 --payload 64 --sim-rtt-ms 40 --sim-loss-pct 12

# 6. Long-running memory / OS handle / GC soak runner (set --duration 86400 for 24-hour soak)
& $exe --mode soak --soak-conns 200 --duration 60 --report-every 5 --payload 64
```

On comparable modern 8+ P-core x86_64 hardware, steady-state throughput and `ms/tick` typically reproduce within **±20%** of [`results/win11-local-1.3.0.txt`](results/win11-local-1.3.0.txt).

---

## 3. Cross-Host (Two Cloud VMs / Real NIC & RTT) Benchmark Guide

To eliminate loopback scheduler contention and measure genuine NIC + kernel TCP/IP + cryptographic AEAD performance across two physical machines or cloud VMs (e.g., two `8 vCPU` Linux VMs in the same VPC or across AZs):

### On Server VM (`10.0.1.10`)
```bash
# Optional: publish standalone NativeAOT or run Release Server GC host
dotnet run --project src/04.EdgeAndGateway/Pixiu.LoadTestBot -c Release -- \
  --mode server --bind-ip 0.0.0.0 --port 20501 --cipher aes-gcm
```
*(The server prints `[GW-STAT]` every 2 seconds showing **gateway-only** active connections, `RxRate`, `CpuCoresUsed`, `GC=(Gen0/1/2)`, `Pause%`, `Heap MB`, and `RSS MB` isolated from client load generators.)*

### On Client VM (`10.0.1.11`)
```bash
dotnet run --project src/04.EdgeAndGateway/Pixiu.LoadTestBot -c Release -- \
  --mode client --host 10.0.1.10 --port 20501 --cipher aes-gcm --conns 500,1000,2000 --duration 30 --payload 64
```

### Optional Linux Kernel `tc netem` WAN Emulation (Realistic RTT, Jitter & Loss)
```bash
# Inject 35ms ± 5ms RTT and 2% packet loss on eth0
sudo tc qdisc add dev eth0 root netem delay 35ms 5ms loss 2%

# Remove emulation after testing
sudo tc qdisc del dev eth0 root
```
