# 测试体系与评测

> **状态**：living ｜ **最后更新**：2026-12-12 ｜ **适用版本**：0.2.x ｜ **维护触发条件**：测试工程、Trait、黄金集、评测入口或 CI 分层变化时

## 1. 测试金字塔与工程拓扑

| 层 | 工程 | 内容 |
|---|---|---|
| 单元 | `Core.Tests`、`Application.Tests`、`Capture.Tests`、`Processing.Tests`、`Voice.Tests`、`Storage.Tests`、`Models.Tests`、`Report.Tests` | 领域、用例、编解码、存储、模型、报告链 |
| 契约/集成 | `LocalApi.Tests`、`Platform.Tests`、`Host.Tests` | MCP 协议与鉴权、三平台契约、DI/CLI/退出码 |
| UI | `Desktop.Tests` | Avalonia Headless、ViewModel、无障碍名与快捷键；`E2E_` 前缀用例驱动真实 `MainWindow`（按键、点击、UIA Peer），覆盖 4 工作区、设置 9 分类、诊断 5 标签、空态、对话框、窗口状态、布局、焦点、字号令牌与异常路径；不引用任何 `Platform.*` |
| 浸泡 | `Soak.Tests` | 加速多日与真实时钟浸泡 |
| 架构 | `Architecture.Tests` | 依赖矩阵、内部暴露面、测试工程登记、静默 `return` 拦截 |
| 共享基建 | `Testing.Common` | `FakeClock`、`TempArtifactDirectory`、`ProcessEnvironmentScope`、`AsyncAssert`（非测试程序集） |

## 2. 分类与过滤

每个测试类声明 `[Trait("Category", ...)]`；平台用例额外声明 `[Trait("OS", ...)]`。

```bash
# 毫秒级日常回归
dotnet test --solution AiAssistant.sln -c Release --filter-trait "Category=Unit"

# 集成 / 平台契约
dotnet test --solution AiAssistant.sln -c Release --filter-trait "Category=Integration"

# UI 与浸泡
dotnet test --solution AiAssistant.sln -c Release --filter-trait "Category=UI" --filter-trait "Category=Soak"

# 真机硬件
AIASSISTANT_MAC_HELPER_E2E=1 dotnet test --solution AiAssistant.sln -c Release \
  --filter-trait "Category=LiveHardware"

# 平台叠加
dotnet test --solution AiAssistant.sln -c Release --filter-trait "OS=Linux"
```

受限环境用例必须使用 xunit.v3 `Assert.Skip` / `Assert.SkipUnless` 并给出原因；禁止 `if (...) return;`。架构测试与 `tools/audit-conventions.sh` 双重拦截。

## 3. 临时目录与环境变量

- 测试临时文件只写 `artifacts/tmp/<suite>/<guid>`（`TempArtifactDirectory` / `CreatePath`），结束自清理。
- 禁止 `AppContext.BaseDirectory/test-temp`、硬编码 `/tmp` 或 `Path.GetTempPath()`（Testing.Common 自身除外）。
- 修改进程环境变量的测试必须加入 `[Collection("ProcessEnvironment")]`，并使用 `ProcessEnvironmentScope` 恢复。
- `CA1001/CA2000` 不再全局压制；测试持有的连接、Socket 与流必须释放。

## 4. 覆盖率

CI 按 RID 运行完整测试并输出 Cobertura：

```bash
dotnet test --solution AiAssistant.sln -c Release --no-build \
  --coverage --coverage-output-format cobertura \
  --coverage-output coverage.cobertura.xml
```

`--coverage-output` **只传文件名**。MTP v2 下每个测试工程是独立宿主进程，报告会按工程分别写入
`artifacts/test/<工程>/<配置>/coverage.cobertura.xml`；如果传绝对路径，多个宿主会争抢同一个文件，
抛出 `IOException: The process cannot access the file ... being used by another process`。

报告随 CI 产物上传（按 RID 各一份，保留 3 天）；`tests/testconfig.json` 的结果目录固定为 `artifacts/test-results`。

## 5. 真机与浸泡开关

| 变量 | 作用 |
|---|---|
| `AIASSISTANT_SOAK_DAYS` | 多日加速浸泡天数（默认 3） |
| `AIASSISTANT_REAL_SOAK_MINUTES` | 真实时钟浸泡分钟数（1–120；未设置时显式 Skip） |
| `AIASSISTANT_MAC_HELPER_E2E` | macOS 真机 Swift Helper 用例 |
| `AIASSISTANT_PORTAL_E2E` | Linux 真实 portal/PipeWire 抓屏用例 |
| `AIASSISTANT_LINUX_BACKEND` | `wayland` / `x11` 强制后端 |
| `AIASSISTANT_WAYLAND_PIPEWIRE` | `false` 关闭 PipeWire 流 |

## 6. 黄金集与基准

开发专用宿主 `tools/AiAssistant.Diagnostics.Host` 不随产品发布：

```bash
# 检索（合成语料，真实 embedding 时需 Ollama）
dotnet run --project tools/AiAssistant.Diagnostics.Host -c Release -- \
  --benchmark-retrieval --output artifacts/test-results/benchmarks/retrieval.md

# 10 万事件关键词延迟（加密 SQLite；2 字中文走 LIKE 回退）
dotnet run --project tools/AiAssistant.Diagnostics.Host -c Release -- \
  --benchmark-search-100k [--events <n>]

# ASR / KWS / OCR 黄金集
dotnet run --project tools/AiAssistant.Diagnostics.Host -c Release -- \
  --benchmark-asr --samples artifacts/cache/models/golden-sets/asr
dotnet run --project tools/AiAssistant.Diagnostics.Host -c Release -- \
  --benchmark-kws --samples artifacts/cache/models/golden-sets/kws
dotnet run --project tools/AiAssistant.Diagnostics.Host -c Release -- \
  --benchmark-ocr --samples artifacts/cache/models/golden-sets/ocr

# 真实窗口自驱动 E2E（Debug 构建；隔离数据目录并自动种入时间线/周报/会议数据）
dotnet run --project tools/AiAssistant.Diagnostics.Host -c Debug -- --ui-e2e

# 会议识别 + 摘要受控样本（真实模型；样本 JSON 不入库）
dotnet run --project tools/AiAssistant.Diagnostics.Host -c Release -- \
  --meeting-acceptance --samples <samples.json>
```

会议验收 manifest 含 `meetings`（id/date/app/title/transcripts）与 `nonMeetings`（id/date/events）；会议转录可用 AMI Meeting Corpus（CC BY 4.0）等公开真实会议语料，窗口包装为受控证据。报告写入 `artifacts/test-results/meeting-acceptance/`，会议摘要需未降级且 3–5 条结论、每条有证据，非会议不得检出片段；≥8/10 摘要且 ≤1/10 误报时退出码 0。

`--ui-e2e` 只在 Debug 构建启用：它把 `AIASSISTANT_DATA_DIRECTORY` 指向 `artifacts/tmp/ui-e2e/<id>`，写入隔离的本机模型配置并种入时间线、N5 合并/删除、N7 周报、N8 区间与 N9 会议数据，然后驱动真实 Avalonia 窗口跑 N1–N10、设置九分类、诊断五标签、关于窗口、确认对话框、暗色与最小尺寸回归路径；同时断言首启期间采集状态真实、项目归属即时同步、诊断/关于打开即刷新、周度洞察正文不被按钮截断。每一步截图与 `report.md` 写入 `artifacts/test-results/e2e/`。本机模型不可用时模型相关步骤会失败，不会伪造结果；无推理运行时可用 `AIASSISTANT_MODELS_CONFIG` 指向任意 OpenAI 兼容端点（`models.json` schema 3；仓库自带开发用桩 `tools/ui-e2e/model-stub.py`）跑完整 UI 流程，但模型叙述质量不在断言范围内。2026-12-12 在 macOS 27.2.1 实测 68 步、0 失败、0 跳过：Swift Helper 已构建，KWS/Paraformer/VAD/MeloTTS 资产经 `AIASSISTANT_SHERPA_MODEL_DIR` 接入，麦克风/屏幕录制/辅助功能 TCC 均已授权；语音步骤进入 `mode=functional`（真实启用/关闭），手动快照断言产生 2 个加密媒体，Helper 直连另验证到 1280×831 PNG、AX 文本（`source=accessibility`）与截图 OCR（`source=ocr`）；末步清空前暂停采集，避免把清空后新写入的帧误判为未清空。模型端点为本机 Ollama `gemma4:12b` + `embeddinggemma-2:740m`，报告与截图见 `artifacts/test-results/e2e/ui-20261212-205214/`。同日在 Ubuntu 26.04 / GNOME 50 Wayland 交互桌面实测 68 步、0 失败、0 跳过（模型端点使用内网 Ollama 的 `gemma4:12b` 与 `embeddinggemma-2:740m`；语音模型 KWS/Paraformer/VAD/MeloTTS 已安装并通过功能路径启停；首次未授权 Wayland portal 时快照步骤会显式跳过而不是失败），新增覆盖真实按键（Ctrl+1/2/3、Ctrl+B、Ctrl+F 聚焦、Shift+F1 诊断）、时间线正文搜索（输入即筛选）、分页 200→220、排除应用并恢复黑名单、空查询校验、键盘输入检索与证据回链、客户视图导出脱敏、日报/周报/会议证据回链、会议空态、隐私证据通道开关、采集节奏保存、设置主题分段/敏感截图开关/本地 MCP 启停与 6 个只读工具调用、MCP 未授权 401/跨源 403 与浏览器标签页上报（URL 查询串/片段被剥离）、退出确认取消、加密备份恢复暂存/取消与错误密钥提示、清空全部数据真实确认；报告与截图见 `artifacts/test-results/e2e/ui-20261212-195141/`。Windows 11 的 39 步基线见 `ui-20261212-125850`。

检索索引单测：`tests/AiAssistant.Storage.Tests/N3SearchIndexTests.cs` 覆盖 FTS5 中文子串/2 字回退、`vec0` 日期/应用过滤、删除清理、未索引 backlog、checkpoint 存取、软删除/合并与暂存重建；`AiAssistant.Models.Tests` 覆盖 >1000 条分页、`EventIndexWorker`、checkpoint 续跑、模型/维度变化的 staging 重建与启动续跑；真实 embedding 仍由 `--benchmark-retrieval` 覆盖，10 万事件 LIKE 成本由 `--benchmark-search-100k` 覆盖。

样本格式：

- ASR：`<name>.wav` + 同名 `.txt`；任意采样率/声道自动转 16 kHz 单声道。
- OCR：`<name>.png` + 同名 `.txt`。
- KWS：`positive/` 与 `negative/` 两个子目录。
- 模型资产与真实语料不入库；下载与随包见 [模型指南](../guides/models.md)。

报告默认写入 `artifacts/test-results/benchmarks/`，包含 CER、唤醒率/误唤醒率/延迟、Recall@K/MRR 与逐样本诊断。模型缺失时报告标记 `engine unavailable` 并以非零退出码结束。

## 7. Swift Helper 测试

```bash
bash build/native/mac-helper.sh test
```

`native/AiAssistant.MacHelper/Tests/MacHelperTests` 覆盖 IPC 编解码、权限快照映射、音频参数与固定时间令牌比较；macOS CI 与本地共用同一入口。
