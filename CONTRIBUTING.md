# Contributing to Pixiu / 参与贡献指南

Thank you for your interest in contributing to **Pixiu (貔貅)**!  
感谢你关注并参与 **Pixiu（貔貅）** 游戏后端框架基座的开源共建！

---

## English Guidelines

### 1. Prerequisites & Multi-Target TFM Support Policy
- **Dual-TFM Strategy (`net10.0` LTS + `net11.0` STS)**: Live game backends run for years and cannot depend solely on an 18-month STS runtime. All packable `Pixiu.*` libraries multi-target **`.NET 10.0` (LTS, supported through November 2028)** and **`.NET 11.0` (STS)**. When a future `.NET` LTS ships, the older STS target is retired only in a major/minor milestone after at least one overlapping release window.
- Install **`.NET 10.0 SDK`** and **`.NET 11.0 SDK`**, plus the C++ native toolchain (Visual Studio Desktop C++ workload on Windows, or `clang` + `zlib1g-dev` on Linux) when testing `<PublishAot>true</PublishAot>` locally.

### 2. Core Architectural Invariants (Non-Negotiable)
1. **100% Game-Agnostic Foundation**: Never couple genre-specific gameplay rules (item IDs, quest logic, monster AI tables, or genre-flavored slang) into `src/`. Example gameplay belongs strictly under `samples/`.
2. **Pure NativeAOT & Zero-Warning Boundary**: `Directory.Build.props` enforces `<TreatWarningsAsErrors>true</TreatWarningsAsErrors>`. `Pixiu.Core`, `Pixiu.Gateway`, `Pixiu.Battle`, `Pixiu.Client`, `Pixiu.Protobuf.Bindings`, and the `Pixiu` metapackage **must** produce **0 compiler/analyzer warnings and 0 `IL2xxx`/`IL3xxx` warnings** under NativeAOT publish (`-r linux-x64` / `-r win-x64`), with **zero** `Microsoft.Orleans.*` or reflection-serializer dependencies.
3. **Honest Durability & Asset Safety**: Any change touching `Pixiu.Persistence` (`FileWalOutbox`, `SegmentedWalOutbox`, `WalOutboxRelay`, `AdoNetTransactionalInbox`, `WriteBehindStore`) must respect `WalDurabilityMode` contracts (`RandomAccess` unbuffered OS writes, `FlushToDisk` + POSIX parent-directory `fsync` on compaction) and include crash/torn-tail/transactional idempotency tests.
4. **Domain-Organized Test Hygiene**:
   - **No tautological assertions** (never write `Assert.True(unsignedOrNonNegative >= 0)`).
   - Organize all new tests by functional domain under `tests/Pixiu.Tests/{Generators,Cluster,Persistence,TransportAndSecurity,Observability}/`.

### 3. API Compatibility, Deprecation & Release Cadence Policy
- **Strict SemVer 2.0 & Lock-Step Versioning**: **`git tag` (`vX.Y.Z`) == NuGet package version (`X.Y.Z`) == `CHANGELOG.md` entry** across all 9 packages (enforced automatically by `.github/workflows/publish-nuget.yml`).
- **`1.x` Public API Stability & `[Obsolete]` Deprecation**: Public types and binary wire headers in `1.x` are frozen against breaking changes. Replaced APIs must be marked `[Obsolete("Use ... instead. Scheduled for removal in v2.0.0.")]` and retained for at least **two minor releases** before removal in a major version.
- **Release Cadence**: Normal feature and hardening releases follow a **weekly to biweekly** batch cadence; only critical security or data-loss hotfixes ship out-of-band as `1.3.x` patch releases.

### 4. Verification Before Opening a Pull Request
```powershell
# 1. Zero-warning dual-TFM build & full net10.0 + net11.0 test suite
dotnet build Pixiu.slnx -c Release
dotnet test tests/Pixiu.Tests/Pixiu.Tests.csproj -c Release --no-build

# 2. Verify True NativeAOT publish with explicit RID (0 IL2xxx/IL3xxx warnings, 0 managed Host.dll)
dotnet publish src/04.EdgeAndGateway/Pixiu.Gateway.Host/Pixiu.Gateway.Host.csproj -c Release -r win-x64 -o artifacts/aot_check/gw
dotnet publish src/03.BattleServer/Pixiu.Battle.Host/Pixiu.Battle.Host.csproj -c Release -r win-x64 -o artifacts/aot_check/bt
```
If you add or modify public APIs or wire protocol IDs, update **both** [docs/Pixiu-Wiki.en.md](docs/Pixiu-Wiki.en.md) and [docs/Pixiu-Wiki使用手册.md](docs/Pixiu-Wiki使用手册.md).

---

## 中文贡献指南

### 1. 双目标框架支持策略（`net10.0` LTS + `net11.0` STS）与开发环境
- **长生命周期运行时承诺**：商业在线游戏服务端运营周期往往长达数年，不能仅押注 18 个月支持窗口的 STS 运行时。自 `1.3.0` 起，所有可打包框架库统一采用 **`net10.0`（LTS 长期支持至 2028 年 11 月）+ `net11.0`（STS）** 双目标框架编译与双运行时测试门禁。
- 本地开发请安装 **`.NET 10.0 SDK`** 与 **`.NET 11.0 SDK`**；若在本地验证 `<PublishAot>true</PublishAot>` 单文件原生编译，Windows 需安装 Visual Studio C++ 桌面开发工作负载，Linux 需安装 `clang` 与 `zlib1g-dev`。

### 2. 核心架构与工程红线（提交 PR 必须遵守）
1. **100% 业务无关性**：严禁在 `src/` 基座代码中掺入特定游戏品类逻辑或题材黑话，业务示例一律放入 `samples/`。
2. **零构建警告与真 NativeAOT 物理隔离**：全仓生产工程已开启 `<TreatWarningsAsErrors>true</TreatWarningsAsErrors>`；`Pixiu` Pure-AOT 体系必须保持 **0 编译/分析器警告、0 条 `IL2xxx`/`IL3xxx` 裁剪警告**，且显式带 `-r linux-x64` / `-r win-x64` 发布后产物目录不得残留托管 `Host.dll`。
3. **诚实的持久性与资产安全契约**：涉及 `Pixiu.Persistence` 或外围结算的改动必须严格遵守 `WalDurabilityMode` 分级承诺（无缓冲 `RandomAccess` 绕过用户态丢尾、压缩先落盘并执行父目录 `fsync` 再原子替换、L2 数据库本地事务唯一约束兜底），并附带真实故障注入单测。
4. **测试卫生规范**：严禁编写恒真断言（如无符号或非负计数 `>= 0`）；新增测试统一按功能域归入 `tests/Pixiu.Tests/{Generators,Cluster,Persistence,TransportAndSecurity,Observability}/`。

### 3. API 稳定性、弃用政策与发布节奏纪律
- **三者严格锁步**：**`git tag`（`vX.Y.Z`）== NuGet 9 包版本号 == `CHANGELOG.md` 条目** 严格一一对应（由发布工作流自动校验阻断不一致标签）。
- **`1.x` API 冻结与 `[Obsolete]` 弃用缓冲**：`1.x` 次版本演进严禁破坏既有公共 API 与线协议帧头兼容；确需演进替换的接口必须先标注 `[Obsolete]` 指明替代方案，至少保留 **2 个 Minor 版本** 后方可在 `2.0.0` 大版本移除。
- **稳健发布节奏**：常规功能与优化合并采用 **按周 / 双周里程碑批次发布**；仅高危安全漏洞或数据损坏修复单独发布 `1.3.x` 紧急补丁。

### 4. 提交前本地自检命令
```powershell
dotnet build Pixiu.slnx -c Release
dotnet test tests/Pixiu.Tests/Pixiu.Tests.csproj -c Release --no-build
dotnet publish src/04.EdgeAndGateway/Pixiu.Gateway.Host/Pixiu.Gateway.Host.csproj -c Release -r win-x64 -o artifacts/aot_check/gw
dotnet publish src/03.BattleServer/Pixiu.Battle.Host/Pixiu.Battle.Host.csproj -c Release -r win-x64 -o artifacts/aot_check/bt
```
如新增或调整公共 API / 内置协议号，请同步更新中英文 Wiki（[docs/Pixiu-Wiki使用手册.md](docs/Pixiu-Wiki使用手册.md) 与 [docs/Pixiu-Wiki.en.md](docs/Pixiu-Wiki.en.md)）。
