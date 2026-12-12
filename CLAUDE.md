# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

## 项目定位

AiAssistant（产品名「时光」）是本地优先的桌面活动追踪与日报助手：采集前台窗口、白名单目录文件活动、截图与语音，用本机 / 内网 / 公网 OpenAI 兼容模型汇总成日报。专有闭源软件；数据、模型推理与导出默认不离开本机，公网端点必须显式同意。

技术栈：.NET 10（`global.json` 锁定 10.0.100，允许向 11+ 前滚）、Avalonia 12、xunit.v3 + Microsoft.Testing.Platform、SQLite3MC、Swift 6（仅 macOS Helper）。交付 Windows x64 / macOS arm64 / Linux x64。

## 常用命令

前置：.NET SDK 10.0.x；Python 3.10+（SBOM 与审计）；Swift 6（仅 macOS）；`dotnet tool restore` 安装 WiX（仅 Windows MSI 需要）。

```bash
dotnet tool restore
dotnet restore AiAssistant.sln
dotnet build AiAssistant.sln -c Release --warnaserror
dotnet format AiAssistant.sln --verify-no-changes
dotnet test --solution AiAssistant.sln -c Release
bash tools/audit-conventions.sh
python3 -B build/sbom/generate-sbom.py --verify --check-manifest
git status --ignored --porcelain   # 确认源码树无逃逸产物
```

所有构建产物在 `artifacts/bin/` 与 `artifacts/obj/`，源码树不得出现 `bin/`、`obj/`、`.build/`、`__pycache__/`、`test-temp/` 或嵌套 `artifacts/`。

### 运行与自检

```bash
# 桌面端（真实 Avalonia / AppKit / GTK）
dotnet run --project src/AiAssistant.Host/AiAssistant.Host.csproj

# 无头自检
dotnet run --project src/AiAssistant.Host/AiAssistant.Host.csproj -- --smoke-check
dotnet run --project src/AiAssistant.Host/AiAssistant.Host.csproj -- --doctor
dotnet run --project src/AiAssistant.Host/AiAssistant.Host.csproj -- --startup-check

# 区间报告 / 证据问答 / 本地 MCP
dotnet run --project src/AiAssistant.Host/AiAssistant.Host.csproj -- --report-range --from 2026-11-16 --to 2026-11-22
dotnet run --project src/AiAssistant.Host/AiAssistant.Host.csproj -- --ask "本周进展如何" --days 7
AIASSISTANT_MCP_ENABLED=true dotnet run --project src/AiAssistant.Host/AiAssistant.Host.csproj -- --mcp-serve
```

CLI 参数与退出码（`0` 成功 / `1` 运行失败 / `2` 启动失败 / `3` 用法错误）的权威清单见 [docs/reference/cli.md](docs/reference/cli.md)。命令实现位于 [src/AiAssistant.Host/Commands/](src/AiAssistant.Host/Commands/)，路由顺序由 `CliCommandRouter` 决定，**先匹配者生效**；`Program.Main` 只做编码、help/version、运行时创建、单实例激活、CLI 路由与主线程交接，保持 ≤150 行。

### 单个测试

测试运行器是 Microsoft.Testing.Platform + xunit.v3，过滤参数不是 VSTest 的 `--filter FullyQualifiedName~...`：

```bash
# 单个测试工程
dotnet test tests/AiAssistant.Core.Tests/AiAssistant.Core.Tests.csproj -c Release

# 按方法 / 类过滤（MTP 原生参数，支持首尾通配符）
dotnet test tests/AiAssistant.Core.Tests/AiAssistant.Core.Tests.csproj -c Release --filter-method "*StableId*"
dotnet test tests/AiAssistant.Architecture.Tests/AiAssistant.Architecture.Tests.csproj -c Release --filter-class "*DependencyRuleTests"

# 按 Trait 分层
dotnet test --solution AiAssistant.sln -c Release --filter-trait "Category=Unit"
```

`Category` 取 `Unit` / `Integration` / `UI` / `Soak` / `LiveHardware`；平台用例另有 `OS=Windows|macOS|Linux`。测试结果写入 `artifacts/test-results/`；覆盖率报告在 MTP v2 下按测试工程写入 `artifacts/test/<工程>/<配置>/`。

### 打包与原生

```bash
# 产物统一在 artifacts/dist/<version>/
pwsh build/package/package-windows.ps1 -SkipModelBundle
bash build/package/package-macos.sh --skip-sign --skip-models
bash build/package/package-linux.sh --skip-models

# macOS Swift Helper（仅 macOS 可构建）
bash build/native/mac-helper.sh build
bash build/native/mac-helper.sh smoke
bash build/native/mac-helper.sh test

# 开发专用基准与真实窗口 E2E（不随产品发布）
dotnet run --project tools/AiAssistant.Diagnostics.Host -c Release -- --benchmark-retrieval
dotnet run --project tools/AiAssistant.Diagnostics.Host -c Release -- --ui-e2e
```

## 架构大图

模块化单体 + 端口适配器（[ADR-0001](docs/adr/0001-modular-monolith-and-hexagonal.md)、[ADR-0002](docs/adr/0002-application-host-boundaries.md)）。`src/` 扁平放 16 个工程，依赖方向严格单向：

```text
Host（唯一组合根）
  → Desktop / Platform.* / Storage / Models / Processing / Capture / Voice
    / Summarization / Scheduler / Export / LocalApi（能力与适配器）
      → Application（用例 + 端口）
        → Core（领域模型与值对象，零项目/包依赖）
```

精确依赖矩阵由 `tests/AiAssistant.Architecture.Tests` 的 `Rule7` 校验：除 Host 外的 15 个工程都只能引用 `Core + Application`；Host 引用全部 15 个。平台工程不得互引或引用 Storage/Desktop；Desktop 不得引用 `Platform.*` 或 Storage。

运行时组合：

- `AppRuntime.CreateAsync`（[src/AiAssistant.Host/AppRuntime.cs](src/AiAssistant.Host/AppRuntime.cs)）是组合根：解析数据目录、系统密钥库、加密 SQLite、`models.json`、平台注册与 DI；UI 保存值优先，环境变量只作首次启动初值。
- `RuntimeServices` 一次性解析 CLI 所需类型化服务，命令不再各自查询 `IServiceProvider`。
- 单实例：数据目录下 `instance.sock`；关闭窗口默认隐藏到托盘且采集继续，再次启动唤回窗口而不是启动第二个采集器（GNOME 等无托盘环境关闭即退出）。

关键边界：

- **存储**：SQLite3MC 加密；master key 由系统密钥库（DPAPI / Keychain / libsecret）保护；媒体 AES-GCM；`sqlite-vec` 向量索引带降级回退。
- **macOS 原生**：Swift Helper 承载 ScreenCaptureKit / AVFoundation / Accessibility / FSEvents；托管侧只经版本化 AF_UNIX JSON IPC 调用，协议变更必须升版本并保持向后兼容（[ADR-0005](docs/adr/0005-macos-swift-helper-ipc.md)）。
- **Linux**：默认 Wayland（xdg-desktop-portal + PipeWire），失败回退 X11；能力缺失只降级相关功能（[ADR-0006](docs/adr/0006-linux-wayland-default-and-degradation.md)）。
- **时间**：生产代码只能通过 `IClock` 取时，禁止 `DateTime.Now/UtcNow` 等；统一 UTC 时刻 + 本地日期 + 时区（[ADR-0009](docs/adr/0009-utc-local-date-timezone-model.md)）。
- **报告**：任务持久化且幂等，启动时恢复中断任务；默认每天 18:30（可配置）生成当天日报、每周五 18:30（可配置）生成本周周报；启动时补生成错过的日报并检查前一天；日报按版本追加而非覆盖（[ADR-0010](docs/adr/0010-idempotent-jobs-and-report-versioning.md)、[ADR-0012](docs/adr/0012-same-day-daily-and-friday-weekly-schedule.md)）。
- **采集**：截帧事件驱动——前台窗口切换必截、无障碍文本变化补帧、文本稳定时按最大间隔补帧、键鼠空闲只留文本心跳。无障碍文本优先，取不到才回退 OCR。暂停会清空待处理队列，恢复后不补采。
- **模型**：所有端点统一 OpenAI 兼容协议（`/v1/chat/completions`、`/v1/embeddings`、`/v1/models`）；三档 `LocalOffline` / `CorporateIntranet` / `PublicCloud`；安装后不带任何默认模型；公网端点必须显式同意；loopback 绕过系统代理；密钥只写不读。
- **本地 MCP**：默认关闭，仅监听 `127.0.0.1`（默认端口 47831），Bearer 令牌 + Origin/Host 白名单 + 限流，六个只读工具；浏览器标签页写入是同一监听器的独立路由 `/ingest/browser-tab`。

## 硬性约定（由架构测试与审计脚本强制）

- **中央包管理**：包版本只在根 [Directory.Packages.props](Directory.Packages.props) 维护，子工程不得写 `Version=`。依赖只允许 MIT / Apache-2.0 / BSD-2-Clause / BSD-3-Clause / MS-PL；新增依赖需同步 [合规文档](docs/release/compliance.md) 与 SBOM。生产代码默认不新增第三方依赖。
- **环境变量**：只能通过 `AiAssistant.Core.Configuration.EnvironmentNames` 常量引用。增删变量必须同步 `EnvironmentNames`、[docs/reference/environment-variables.md](docs/reference/environment-variables.md) 的 UI 入口列与 `CHANGELOG.md`。优先级统一为 **UI 保存值 > 环境变量（首次启动初值）> 内置默认值**；新增变量用正向语义，不再引入 `*_DISABLE_*`。三个安全边界变量永远不得出现在界面、日志或诊断导出：`AIASSISTANT_DATA_DIRECTORY`、`AIASSISTANT_IPC_TOKEN`、`AIASSISTANT_TEST_SECRET_*`。
- **产物路径**：只能通过 `AiAssistant.Core.Configuration.ArtifactPaths` 解析，禁止硬编码 `"artifacts"`。测试临时文件只写 `artifacts/tmp/<suite>/<guid>`（`TempArtifactDirectory`）并自清理。
- **实现暴露面**：内部实现类默认 `internal sealed`（架构测试 `Rule10`）；公开面只保留端口、用例与必要 UI 类型。
- **异常日志**：空 `catch` 必须调用 `SuppressedExceptionLog.Trace` 脱敏记录，禁止静默吞异常。
- **测试**：每个测试类必须声明 `[Trait("Category", ...)]`。需要外部模型、真机或较长耗时的用例必须用 xunit.v3 `Assert.Skip` / `Assert.SkipUnless` 显式跳过并说明原因，**禁止静默 `return`**（架构测试与审计双重拦截）。修改进程环境变量的测试必须加入 `[Collection("ProcessEnvironment")]` 并用 `ProcessEnvironmentScope` 恢复。新增测试工程需同步 `AiAssistant.sln` 与 [tests/README.md](tests/README.md)。
- **脚本**：`.sh` 必须 `set -euo pipefail`，仓库根用 `git rev-parse --show-toplevel` 解析（禁止 `../..`），提供 `--help`；破坏性操作必须提供 `--dry-run` 且默认 dry-run；权限位 755；`.ps1` 保存为 UTF-8 无 BOM；退出码 `0` 成功 / `1` 一般失败 / `2` 用法错误。
- **文档**：中文正文、英文标识符与命令。[docs/README.md](docs/README.md) 是唯一文档索引，所有文档从索引 ≤2 跳可达；每篇文档带四段头信息（状态 / 最后更新 / 适用版本 / 维护触发条件）；同一事实只在一处定义，其余用相对链接引用。
- **命名与提交**：平台名统一写 `macOS`（例外：`OperatingSystem.IsMacOS()`、`Contents/MacOS`、命名空间 `AiAssistant.Platform.macOS`）。分支 `feat|fix|refactor|docs|chore/<scope>`；提交信息 `<type>(<scope>): <中文摘要>`，`type` 取 `feat` / `fix` / `refactor` / `docs` / `test` / `chore` / `build`；一个提交只做一件事；跟踪文件移动用 `git mv`；不提交 >5MB 二进制。

## 修改前先读

| 主题 | 权威文档 |
|---|---|
| 架构、模块边界、运行时组合 | [docs/architecture/overview.md](docs/architecture/overview.md) 与 [docs/adr/](docs/adr/README.md) |
| 目录职责、产物树、命名 | [docs/development/conventions-and-artifacts.md](docs/development/conventions-and-artifacts.md) |
| 测试金字塔、Trait、黄金集与基准 | [docs/development/testing-and-benchmarks.md](docs/development/testing-and-benchmarks.md) |
| CLI / 配置 / 环境变量 | [docs/reference/cli.md](docs/reference/cli.md)、[configuration.md](docs/reference/configuration.md)、[environment-variables.md](docs/reference/environment-variables.md) |
| 模型配置与语音模型安装 | [docs/guides/models.md](docs/guides/models.md) |
| 运维、备份恢复、MCP、平台排障 | [docs/guides/operations.md](docs/guides/operations.md) |
| 安全与隐私边界 | [docs/release/security-and-privacy.md](docs/release/security-and-privacy.md) |
| 发布、签名与合规 | [docs/release/release-and-deployment.md](docs/release/release-and-deployment.md)、[compliance.md](docs/release/compliance.md) |

## 容易踩的坑

- `dotnet build` 的输出去 `artifacts/bin`，不要在 `src/` 下找 `bin/` / `obj/`；运行工具或测试时也**不要**在源码树生成嵌套 `artifacts/`（`ArtifactPaths` 会向上探测 `AiAssistant.sln`）。
- `dotnet test` 用 `--solution AiAssistant.sln`，不是位置参数；过滤用 MTP 参数（`--filter-trait` / `--filter-method` / `--filter-class`）。
- 发布态可执行文件统一为 `AiAssistant.exe` / `AiAssistant` / `aiassistant`；`AiAssistant.Host` 工程通过 `AssemblyName` 输出为 `AiAssistant`。
- 安装后没有默认模型：首次运行要在诊断/设置页选端点与模型名，或写 `models.json` / 设相关环境变量；缺失时评测、问答与日报会降级而不是伪造结果。
- macOS 采集依赖 TCC 授权（屏幕录制 / 辅助功能 / 麦克风）；Linux Wayland 抓屏需批准 portal 对话框；先用 `--doctor` 看能力矩阵。
- CI 在三个平台分别跑 `dotnet format --verify-no-changes`、`dotnet build --warnaserror`、完整测试与 `tools/audit-conventions.sh`；提交前本地跑同样的自检。
