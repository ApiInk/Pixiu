# Security Policy / 安全策略

## Supported Versions / 受支持版本

| Version | Runtime TFMs | Supported |
| :--- | :--- | :---: |
| `1.3.x` | `net10.0` (LTS) + `net11.0` (STS) | ✅ |

---

## Threat Model & Security Boundaries / 威胁模型与安全边界

1. **Authentication (`IGatewayAuthenticator`)**:
   - `GatewayOptions.AllowInsecureDevAuth` defaults to **`false`** (Fail-Closed). Starting `GatewayServer` without an `IGatewayAuthenticator` throws `InvalidOperationException` unless `AllowInsecureDevAuth = true` is explicitly opted in for local tests/benchmarks.
   - For public networks, use [`HmacTicketGatewayAuthenticator`](src/04.EdgeAndGateway/Pixiu.Gateway.Core/HmacTicketGatewayAuthenticator.cs) (constant-time `HMAC-SHA256` verification + 128-bit `Nonce` anti-replay cache) together with [`PixiuGameClient.AuthenticateWithTicketAsync`](src/01.Framework/Pixiu.Client/PixiuGameClient.cs) (`ECDH NIST P-256 + HKDF-SHA256`, zero plaintext symmetric keys or reconnect tokens transmitted on the wire).
2. **Transport Confidentiality & Integrity**:
   - `LcgXorPacketCipher` is **lightweight stream obfuscation only — NOT cryptographic encryption**. Never rely on `LcgXorPacketCipher` for confidentiality or tamper resistance on untrusted public networks.
   - Production deployments **must** enable either `ProtocolOptions.AeadCipher = AesGcmPacketCipher.Instance` (directional 256-bit `AES-GCM` with 16-byte authentication tag, Bit-31 S→C push vs. client-RPC Nonce domain separation, unconditional `ReplayWindow64` anti-replay, automatic `HKDF-SHA256` transparent session Rekey via `RekeyNotify(1012)`/`RekeyAck(1013)`, and hard sequence wrap-around fence) or `wss://` TLS 1.2/1.3.
3. **Internal Cluster Plane (`InternalRpc` & `MonitoringHttpServer`)**:
   - `InternalRpc` ports (`Gateway <-> Battle <-> Outer`) and `MonitoringHttpServer` (`AdminHttp` endpoints) are designed strictly for private VPC / loopback networks and **must never** be exposed directly to the public Internet. Always configure `AdminHttpBearerToken` when enabling administrative HTTP endpoints.

---

## Reporting a Vulnerability (English)

Please **DO NOT** open a public GitHub Issue for security vulnerabilities (such as AEAD/ECDH cryptographic flaws, replay/spoofing bypasses, `[PixiuBinary]` / UDP / KCP DoS vectors, `AdminHttp` auth bypasses, or WAL asset corruption bugs).

Instead, please report privately via **GitHub Private Vulnerability Reporting**:
1. Navigate to the **Security** tab of [https://github.com/ApiInk/Pixiu](https://github.com/ApiInk/Pixiu/security).
2. Click **"Report a vulnerability"** and include reproduction steps or a minimal proof-of-concept test.

We aim to acknowledge reports within **48 hours** and release a patched version as quickly as possible.

---

## 安全漏洞私密上报（简体中文）

如发现涉及密码学（`AES-256-GCM` / `ECDH-HKDF` / 防重放）、`[PixiuBinary]` 或 UDP/KCP 放大 DoS、副通道劫持、`AdminHttp` 鉴权绕过或 WAL 玩家资产持久化损坏等安全隐患，**请勿直接提交公开 GitHub Issue**。

请通过本仓库的 **GitHub 私密漏洞上报通道（Private Vulnerability Reporting）** 提交：
1. 打开仓库顶部的 **[Security](https://github.com/ApiInk/Pixiu/security)** 标签页；
2. 点击 **“Report a vulnerability”**，附上触发路径或最小复现用例。

我们将在 **48 小时内** 响应并尽快发布修复补丁版本。
