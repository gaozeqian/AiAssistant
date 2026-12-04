# 环境变量

> **状态**：living ｜ **最后更新**：2026-12-04 ｜ **适用版本**：0.1.x ｜ **维护触发条件**：新增/删除环境变量、改默认值或调整 UI 入口时

本文件是全部环境变量的唯一权威。代码只能通过 `AiAssistant.Core.Configuration.EnvironmentNames` 常量引用，禁止字面量散落（审计 R9）。

## UI 偏好与优先级

桌面端可编辑的偏好保存在 `<数据目录>/preferences.json`：主题、文件采集白名单与节奏、语音引擎/提示音/命令音频、本地 MCP 端口。

优先级统一为：**UI 保存值 > 环境变量（首次启动初值）> 内置默认值**。例外：

- 证据通道（会议转录、浏览器标签页上报）的环境变量是显式管控，存在时界面开关只读并标出变量名。
- 保留与容量、自动日报、模型网关各有自己的 JSON 文件，同样是 UI 保存优先，环境变量只作初值。

```json
{
  "theme": "dark",
  "captureDirectories": ["D:\\work"],
  "captureIdleSeconds": 120,
  "captureMaxFrameSeconds": 90,
  "wakeChimeEnabled": false,
  "recordCommandAudio": true,
  "asrEngine": "sherpa",
  "mcpPort": 47831
}
```

未在 UI 选择过的字段省略，因此环境变量仍能生效；删除该文件会回到"全部按环境变量/默认值"。

## 数据与路径

| 变量 | 作用 | 默认 | UI 入口 |
|---|---|---|---|
| `AIASSISTANT_DATA_DIRECTORY` | 应用数据目录 | 各平台 `LocalApplicationData/AiAssistant` | 无；由启动环境或安装参数决定 |
| `AIASSISTANT_ARTIFACTS_ROOT` | 产物根 | `<仓库根>/artifacts`（向上探测 `AiAssistant.sln`） | 无；仅开发、测试、打包 |
| `AIASSISTANT_CAPTURE_DIRECTORIES` | 采集目录白名单（路径分隔符） | 空 | 隐私与控制 → 文件采集与节奏 |
| `AIASSISTANT_MODELS_CONFIG` | `models.json` 路径 | `<数据目录>/models.json` | 无；企业/便携部署使用 |
| `AIASSISTANT_SHERPA_MODEL_DIR` | sherpa 模型根目录 | 数据目录 → 应用目录 `models/sherpa` | 无；安装脚本与诊断提示覆盖 |
| `AIASSISTANT_WHISPER_MODEL_PATH` | Whisper ggml 模型 | 按模型解析顺序 | 语音 → 识别引擎（Whisper） |
| `AIASSISTANT_RAPIDOCR_MODEL_DIR` | RapidOCR 模型目录（Windows/Linux OCR 兜底） | 随包 → 数据目录 → 应用目录 `models/rapidocr` | 无；诊断页显示 OCR 能力 |
| `AIASSISTANT_MAC_HELPER_PATH` | Swift Helper 可执行文件 | `.app/Contents/MacOS/aiassistant-mac-helper` | 无；macOS 部署使用 |
| `AIASSISTANT_PDF_FONT_PATH` | PDF 中文字体 | 内置回退 | 无；导出兜底 |
| `AIASSISTANT_IPC_TOKEN` | Helper IPC 一次性令牌 | 运行时随机 | 无，且禁止暴露到 UI |

## 采集节奏

| 变量 | 作用 | 默认 | UI 入口 |
|---|---|---|---|
| `AIASSISTANT_CAPTURE_ACCESSIBILITY_FIRST` | `false` 关闭事件驱动节奏，恢复“每次心跳都截屏” | 开 | 无；仅排障使用 |
| `AIASSISTANT_CAPTURE_IDLE_SECONDS` | 键鼠空闲超过该秒数后不再截屏（10–3600） | `90` | 隐私与控制 → 文件采集与节奏（即时生效） |
| `AIASSISTANT_CAPTURE_MAX_FRAME_SECONDS` | 无障碍文本稳定时仍保证截一帧的最大间隔（10–3600） | `90` | 隐私与控制 → 文件采集与节奏（即时生效） |

> 关闭 `AIASSISTANT_CAPTURE_ACCESSIBILITY_FIRST` 会让每个窗口心跳都落一张截图，磁盘与 CPU 占用回到 0.1.10 的水平，仅建议排障时使用。
> 键鼠空闲判定当前由 Windows `GetLastInputInfo` 提供；macOS / Linux 没有等价的免依赖探针，改用“无障碍文本在最大间隔内未变化”来近似停顿，因此这两个平台的抑制更保守。

## 浏览器标签页采集

| 变量 | 作用 | 默认 | UI 入口 |
|---|---|---|---|
| `AIASSISTANT_BROWSER_TAB_INGEST` | `false` 关闭 `/ingest/browser-tab` 写入通道（设置后即固定，界面开关只读） | 开（但本地端点本身默认关闭） | 隐私与控制 → 证据通道 |

> 通道只在本地 MCP 端点运行时可达；仍需浏览器扩展携带 Bearer 令牌。扩展见 `tools/browser-extension/`。
> 日常开关请用桌面端「隐私与控制」页的「证据通道」卡片；该选择写入 `<数据目录>/privacy-channels.json`，重启后保留。

## 会议转录

| 变量 | 作用 | 默认 | UI 入口 |
|---|---|---|---|
| `AIASSISTANT_MEETING_TRANSCRIPTION` | `true` 启用会议音频转录（麦克风常开，本机 ASR；设置后即固定，界面开关只读） | 关（可在「隐私与控制」页开启） | 隐私与控制 → 证据通道 |

> 桌面端「隐私与控制」页的「证据通道」卡片是日常入口，选择写入 `<数据目录>/privacy-channels.json`。
> 环境变量只在显式设置时生效，并固定该通道的开关状态（用于无界面运行与企业统一管控）。

## 备份

| 变量 | 作用 | 默认 | UI 入口 |
|---|---|---|---|
| `AIASSISTANT_BACKUP_KEY` | CLI 恢复时替代 `--backup-key` 传入备份密钥，避免密钥出现在进程列表或命令历史 | 空 | 数据与导出 → 数据备份与恢复 → 输入备份密钥（等价交互，推荐） |

> 备份密钥是高熵随机值，只在导出时显示一次；不要写入脚本、提交到仓库或与备份文件放在一起。

## 模型网关

| 变量 | 作用 | 默认 | UI 入口 |
|---|---|---|---|
| `AIASSISTANT_MODEL_BASE_URL` | 本机/内网端点 | `http://127.0.0.1:11434` | 本地诊断 → 模型配置 → 接口地址 |
| `AIASSISTANT_CHAT_MODEL` | 对话模型 | `gemma4:12b` | 本地诊断 → 模型配置 → 模型名 |
| `AIASSISTANT_EMBEDDING_MODEL` | 向量模型 | `embeddinggemma-2:740m` | 本地诊断 → 模型配置 → 向量模型名 |
| `AIASSISTANT_EMBEDDING_QUERY_PREFIX` | 查询指令前缀 | 按模型内置 | 无；属于模型档案适配 |
| `AIASSISTANT_EMBEDDING_DOCUMENT_STYLE` | 文档向量格式 | 按模型内置 | 无；属于模型档案适配 |
| `AIASSISTANT_MODEL_THINK` | 思考开关 | 关 | 本地诊断 → 模型配置 → 允许思考 |
| `AIASSISTANT_MODEL_THINKING_LEVEL` | 思考强度 | 按配置 | 本地诊断 → 模型配置 → 思考强度 |
| `AIASSISTANT_MODEL_API_KEY` | 端点密钥（也可走加密库） | 空 | 本地诊断 → 模型配置 → 接口密钥 |
| `AIASSISTANT_MODEL_ALLOW_REMOTE` | 允许公网端点 | 关 | 本地诊断 → 模型配置 → 选择“企业内网/公网 API”时自动写入 |

> 保存模型配置后需重启应用；`models.json` 存在时上述环境变量不再参与解析。

## 语音

| 变量 | 作用 | 默认 | UI 入口 |
|---|---|---|---|
| `AIASSISTANT_ASR_ENGINE` | `sherpa` / `whisper` | `sherpa` | 语音 → 识别引擎（重启生效） |
| `AIASSISTANT_KWS_SCORE` | 唤醒得分阈值（0.1–10） | `3.0` | 无；唤醒词调参 |
| `AIASSISTANT_KWS_THRESHOLD` | 唤醒判定阈值（0.01–0.99） | `0.25` | 无；唤醒词调参 |
| `AIASSISTANT_VOICE_DISABLE_CHIME` | `true` 关闭提示音 | 有提示音 | 语音 → 唤醒提示音（即时生效） |
| `AIASSISTANT_VOICE_RECORD_COMMAND_AUDIO` | `true` 记录命令音频 | 关 | 语音 → 记录命令音频（即时生效并保留） |
| `AIASSISTANT_VOICE_AUDIO_RETENTION_DAYS` | 命令音频保留天数（仅在没有 UI 保存的 `retention.json` 时作为初始值） | `7` | 数据与导出 → 保留与清理 |

## 保留与容量

| 变量 | 作用 | 默认 | UI 入口 |
|---|---|---|---|
| `AIASSISTANT_MEDIA_RETENTION_DAYS` | 加密媒体保留天数（同上，仅作初始值） | `30` | 数据与导出 → 保留与清理（即时生效） |
| `AIASSISTANT_MAX_STORAGE_GB` | 数据目录容量上限（GB，`0` 表示不限；超限时从最旧媒体开始擦除） | `0` | 数据与导出 → 保留与清理（即时生效） |

> 推荐在桌面端「数据与导出」页的「保留与清理」卡片中设置；保存后会写入 `<数据目录>/retention.json`，并优先于上述环境变量。

## 报告

| 变量 | 作用 | 默认 | UI 入口 |
|---|---|---|---|
| `AIASSISTANT_REPORT_TIME` | 每日自动检查时间 `HH:mm`（仅在没有 UI 保存的 `report-schedule.json` 时作为初始值） | `00:30` | 日报/周报 → 自动日报（保存后下一轮生效） |
| `AIASSISTANT_REPORT_DISABLE_SCHEDULE` | `true` 关闭自动检查（同上，仅作初始值） | 自动检查开启 | 日报/周报 → 自动日报 → 启用自动日报 |

> 推荐在桌面端「日报/周报」页的「自动日报」卡片中设置；保存后会写入 `<数据目录>/report-schedule.json`，并优先于上述环境变量。

## 本地 MCP

| 变量 | 作用 | 默认 | UI 入口 |
|---|---|---|---|
| `AIASSISTANT_MCP_ENABLED` | `true` 启用只读 MCP | 关 | 本地诊断 → 只读本地 MCP |
| `AIASSISTANT_MCP_PORT` | 端口 | `47831` | 本地诊断 → 只读本地 MCP → 端口（重启生效） |
| `AIASSISTANT_MCP_RPM` | 每分钟请求上限 | `60` | 无；运行状态只显示限流计数 |

## UI

| 变量 | 作用 | 默认 | UI 入口 |
|---|---|---|---|
| `AIASSISTANT_THEME` | `light` / `dark` | 跟随系统 | 标题栏 → 深色/浅色（保存后重启保留） |
| `AIASSISTANT_UI_E2E` | 启用进程内 UI 自驱动 | 关 | 无；测试专用 |
| `AIASSISTANT_UI_E2E_SHOW` | 启动即显示窗口 | 关 | 无；测试专用 |
| `AIASSISTANT_UI_E2E_OUTPUT` | E2E 截图/报告目录 | `artifacts/test-results/e2e` | 无；测试专用 |

## 测试与诊断

| 变量 | 作用 | 默认 | UI 入口 |
|---|---|---|---|
| `AIASSISTANT_SOAK_DAYS` | 多日加速浸泡天数 | `3` | 无；测试专用 |
| `AIASSISTANT_REAL_SOAK_MINUTES` | 真实时钟浸泡分钟数（1–120） | 未设置时 Skip | 无；测试专用 |
| `AIASSISTANT_MAC_HELPER_E2E` | macOS 真机 Helper 用例 | 关 | 无；测试专用 |
| `AIASSISTANT_PORTAL_E2E` | Linux 真实 portal 用例 | 关 | 无；测试专用 |
| `AIASSISTANT_LINUX_BACKEND` | 强制 `wayland` / `x11` | 自动 | 无；排障使用 |
| `AIASSISTANT_WAYLAND_PIPEWIRE` | `false` 关闭 PipeWire | 开 | 无；排障使用 |
| `AIASSISTANT_TEST_SECRET_*` | 测试密钥前缀（仅测试） | 无 | 无，且禁止暴露到 UI |
