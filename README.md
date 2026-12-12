# AiAssistant（时光）

> **专有软件 / Proprietary.** 本仓库为闭源商业软件，未经书面授权不得复制、分发、修改或反向工程。
> 使用条款见 [LICENSE](LICENSE) 与 [EULA.md](EULA.md)；第三方组件归属见 [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md)。

本机运行的个人活动追踪与日报助手：采集前台窗口、白名单目录的文件活动与屏幕截图，用**本机模型**汇总成日报。采集数据、模型推理与导出文件都不离开本机；公网端点必须显式同意。

## 能力

| 平台 | 交付格式 | 可执行文件 |
|---|---|---|
| Windows x64 | `AiAssistant-<ver>-windows-x64-portable.zip` + `.msi` | `AiAssistant.exe` |
| macOS arm64 | `AiAssistant-<ver>-macos-arm64.app.zip` + `.pkg` | `AiAssistant` |
| Linux x64 | `aiassistant-<ver>-linux-x64.tar.gz` + `aiassistant_<ver>_amd64.deb` | `aiassistant` |

- **桌面**：4 个工作区（时间线 / 检索与问答 / 日报与周报 / 会议）＋底部状态栏；设置与诊断是独立窗口。工作区可拖分隔条、记住窗口/分类/标签/侧栏状态；破坏性操作走确认对话框。
- **采集**：前台窗口与焦点、白名单目录文件活动、按需与连续两档截图；截帧按切窗/内容变化/空闲事件驱动，无障碍文本优先于 OCR；暂停后不补采。
- **浏览器**：可选扩展上报标签页标题与去参数 URL（无痕与黑名单拒绝），补足浏览器内证据。
- **存储**：SQLite3MC 加密库、系统密钥库、媒体 AES-GCM、`sqlite-vec` 向量索引与降级兜底。
- **汇总**：默认每天 18:30 生成当天日报、每周五 18:30 生成本周周报；启动时补生成错过的日报并检查前一天，有活动才生成，生成后又有新活动会自动追加版本；时间与星期可在界面调整。
- **审阅与项目**：日报新版本为草稿，可写人工备注并确认定稿；个人复盘/团队同步/客户进展三种输出对象只改变呈现。项目规则可按应用名、窗口标题、浏览器 Host/路径、文件名映射到项目，规则未命中时可让已配置模型给出归属建议，时间线可人工纠正；日报与周报增加「项目进展」表。
- **首启向导**：全新安装先走「权限 → 模型（可跳过）→ 隐私默认值 → 完成」四步；可检测本机 Ollama / LM Studio / vLLM 与已装模型并一键填入，不自动下载；隐私确认或跳过前不启动采集，跳过保留未完成提示，可随时从设置重新打开。
- **透明度**：「设置 → 采集与隐私」展示今日按来源/应用的事件与截图计数，可会话级暂停某应用或永久排除；不展示窗口标题正文。
- **敏感截图防护**：落盘前按本机 OCR 布局遮罩密码、密钥、证件与银行卡区域；无法定位时整张截图不保存（fail closed），原图不写盘。开关默认开启。
- **只读日历**：可导入本地 `.ics` 或连接 HTTPS CalDAV，把会议与计划作为日报/周报背景；只读查询、不上传活动数据，CalDAV 密码独立加密保存。
- **时间线纠错**：单条活动可删除并撤销（软删除，按日/全量清理才硬删除）；支持按应用/来源筛选与「排除此应用」写入持久化黑名单；修正后可重新生成日报，旧版本保留。
- **模型**：本机 / 内网 / 公网三档策略，统一走 OpenAI 兼容协议；安装后不带任何默认模型，在「设置 → 模型与端点」填写来源、接口地址与模型名（本机 Ollama、LM Studio、vLLM 或云端均可）。对话端点必填，向量端点可选；保存前可测试连接，向量关闭时检索自动降级为关键词。
- **语音**：唤醒词「你好时光」→ Paraformer ASR → 指令执行；MeloTTS 播报。可选会议转录（`AIASSISTANT_MEETING_TRANSCRIPTION=true`）把语音片段脱敏后写入证据库。
- **会议**：从窗口标题、浏览器会议域名与会议转录推导会议片段；摘要只保留带引用校验的结论，每条可回链时间线证据。也可在时间线手动标记兜底。
- **导出**：日报、周报/区间报告、问答、诊断与模型基准统一支持 Markdown / SVG / PNG / PDF / JSON；数据备份为独立 ZIP。
- **本地 MCP**：默认关闭的只读 Loopback 端点，Bearer 令牌 + Origin/Host 白名单 + 限流；同一监听器另有一个默认关闭的浏览器标签写入路由。

## 5 分钟跑起来

```bash
dotnet tool restore
dotnet restore AiAssistant.sln
dotnet build AiAssistant.sln -c Release --warnaserror
dotnet test  --solution AiAssistant.sln -c Release

# 桌面端
dotnet run --project src/AiAssistant.Host/AiAssistant.Host.csproj

# 自检与维护（发布态二进制名为 AiAssistant）
dotnet run --project src/AiAssistant.Host/AiAssistant.Host.csproj -- --doctor
dotnet run --project src/AiAssistant.Host/AiAssistant.Host.csproj -- --smoke-check
dotnet run --project src/AiAssistant.Host/AiAssistant.Host.csproj -- --report-range --from 2026-11-16 --to 2026-11-22
```

前置：.NET SDK 10.0.x（`global.json` 锁定，允许向 11+ 前滚）。安装后不带默认模型：首次运行先走四步向导（权限 → 模型 → 隐私默认值 → 完成），模型也可稍后在「设置 → 模型与端点」选定（或写 `models.json`、设置 `AIASSISTANT_CHAT_MODEL` 等环境变量）。完整环境与构建见 [开发文档](docs/development/setup-and-build.md)。

## 目录导览

| 目录 | 职责 |
|---|---|
| `src/` | 产品代码（16 个工程，扁平布局） |
| `tests/` | 15 个测试工程与共享测试基建 |
| `docs/` | 全部文档，索引见 [docs/README.md](docs/README.md) |
| `build/` | 构建、打包、签名、SBOM、Swift 构建入口 |
| `tools/` | 诊断宿主、审计、清理、模型安装、MCP 联调、macOS UI E2E |
| `native/` | macOS Swift Helper（源码与测试） |
| `samples/` | 示例配置（`models.example.json`） |
| `artifacts/` | 唯一产物根（不入库） |

所有构建、测试、打包与 SBOM 只写 `artifacts/`；源码树零 `bin/obj/.build/__pycache__/test-temp`。目录与命名规范见 [开发规范与产物](docs/development/conventions-and-artifacts.md)。

## 文档入口

| 主题 | 位置 |
|---|---|
| 全部文档索引 | [docs/README.md](docs/README.md) |
| 环境搭建与构建 | [docs/development/setup-and-build.md](docs/development/setup-and-build.md) |
| 架构总览 | [docs/architecture/overview.md](docs/architecture/overview.md) |
| 测试与评测 | [docs/development/testing-and-benchmarks.md](docs/development/testing-and-benchmarks.md) |
| 模型与语音 | [docs/guides/models.md](docs/guides/models.md) |
| CLI / 配置 / 环境变量 | [docs/reference/cli.md](docs/reference/cli.md) · [configuration.md](docs/reference/configuration.md) · [environment-variables.md](docs/reference/environment-variables.md) |
| 安全与隐私 | [docs/release/security-and-privacy.md](docs/release/security-and-privacy.md) |
| 合规与 SBOM | [docs/release/compliance.md](docs/release/compliance.md) |
| 发布、升级与回滚 | [docs/release/release-and-deployment.md](docs/release/release-and-deployment.md) |
| 路线图与当前状态 | [docs/release/roadmap.md](docs/release/roadmap.md) |

## 当前状态

版本 `0.2.1`。**0.2.0 为断代升级**：存储 schema 重新设计，0.1.x 数据目录需先用 0.1.13 备份并移走；升级说明见 [发布与部署](docs/release/release-and-deployment.md)。构建、测试与文档体系继续收口，当前测试与验收基线见 [路线图](docs/release/roadmap.md)。

## 隐私与许可

- 安全与隐私：[docs/release/security-and-privacy.md](docs/release/security-and-privacy.md)
- 许可：[LICENSE](LICENSE) · [EULA.md](EULA.md)
- 第三方组件：[THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md)
- 漏洞报告：[SECURITY.md](SECURITY.md)
