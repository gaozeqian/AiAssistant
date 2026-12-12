# 环境变量

> **状态**：living ｜ **最后更新**：2026-12-12 ｜ **适用版本**：0.1.x ｜ **维护触发条件**：新增/删除环境变量、改默认值或调整 UI 入口时

本文件是全部环境变量的唯一权威。代码只能通过 `AiAssistant.Core.Configuration.EnvironmentNames` 常量引用，禁止字面量散落（审计 R9）。

## UI 暴露原则

每个变量只有三种合法形态，新增或改动时必须先归类：

| 形态 | 含义 | 当前成员 |
|---|---|---|
| 可编辑入口 | 界面保存值优先，环境变量只作首次启动初值 | 主题、采集白名单/节奏、应用/窗口黑名单、语音开关与引擎、模型网关、保留与报告、MCP 端口、公网授权（仅进程内） |
| 只读锁定 | 环境变量存在即固定，界面开关禁用并显示变量名 | 会议转录、浏览器标签页上报、本地 MCP 开关 |
| 禁止暴露 | 安全边界或部署期决策，永远不出现界面控件 | `AIASSISTANT_DATA_DIRECTORY`、`AIASSISTANT_IPC_TOKEN`、`AIASSISTANT_TEST_SECRET_*` |

只读状态（无开关）用于排障：采集节奏、Linux 显示后端与 PipeWire、唤醒词调参、语音模型目录来源显示在「诊断 → 概览 → 运行环境」；MCP 限流上限显示在「设置 → 本地 MCP」的状态行。

## UI 偏好与优先级

桌面端可编辑的偏好保存在 `<数据目录>/preferences.json`：主题、文件采集白名单与节奏、应用/窗口黑名单、语音引擎/语音命令开关/提示音/命令音频、本地 MCP 端口与首启向导进度。开关类设置在界面保存即生效；需要重启的项（模型配置、识别引擎、MCP 端口）保存后提示「立即重启 / 稍后」，不再自动重启。

优先级统一为：**UI 保存值 > 环境变量（首次启动初值）> 内置默认值**。例外：

- 证据通道（会议转录、浏览器标签页上报）与本地 MCP 开关是显式管控：变量存在时界面开关只读并标出变量名。
- 保留与容量、自动日报、模型网关各有自己的 JSON 文件，同样是 UI 保存优先，环境变量只作初值。
- 保留与报告的文件是整体生效：在界面保存任意一项，同一文件内的其他项也会一起落盘，此后这些变量的初值不再参与。
- 公网授权是进程级状态：`AIASSISTANT_PUBLIC_CLOUD_CONSENT` 只决定启动时是否已授权，界面可随时授予/撤销，但不写入 `preferences.json`；重启后回到环境变量或未授权。

```json
{
  "theme": "dark",
  "captureDirectories": ["D:\\work"],
  "captureBlacklist": ["AcmeCRM"],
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
| `AIASSISTANT_DATA_DIRECTORY` | 应用数据目录 | 各平台 `LocalApplicationData/AiAssistant` | **禁止暴露**：运行期改目录会让加密数据库与系统密钥库错位 |
| `AIASSISTANT_ARTIFACTS_ROOT` | 产物根 | `<仓库根>/artifacts`（向上探测 `AiAssistant.sln`） | 无；仅开发、测试、打包 |
| `AIASSISTANT_CAPTURE_DIRECTORIES` | 采集目录白名单（路径分隔符） | 空 | 采集与隐私 → 文件采集与节奏（覆盖整盘或用户主目录需勾选确认） |
| `AIASSISTANT_MODELS_CONFIG` | `models.json` 路径 | `<数据目录>/models.json` | 无；企业/便携部署使用 |
| `AIASSISTANT_SHERPA_MODEL_DIR` | sherpa 模型根目录 | 数据目录 → 应用目录 `models/sherpa` | 诊断 → 概览 → 运行环境（只读显示来源，路径不展示） |
| `AIASSISTANT_WHISPER_MODEL_PATH` | Whisper ggml 模型 | 按模型解析顺序 | 语音 → 识别引擎（Whisper） |
| `AIASSISTANT_RAPIDOCR_MODEL_DIR` | RapidOCR 模型目录（Windows/Linux OCR 兜底） | 随包 → 数据目录 → 应用目录 `models/rapidocr` | 无；诊断窗口显示 OCR 能力 |
| `AIASSISTANT_MAC_HELPER_PATH` | Swift Helper 可执行文件 | `.app/Contents/MacOS/aiassistant-mac-helper` | 无；macOS 部署使用 |
| `AIASSISTANT_PDF_FONT_PATH` | PDF 中文字体 | 内置回退 | 无；导出兜底 |
| `AIASSISTANT_IPC_TOKEN` | Helper IPC 一次性令牌 | 运行时随机 | **禁止暴露**：进程间认证凭据，可见即可冒充 GUI 调用 helper |

## 采集节奏

| 变量 | 作用 | 默认 | UI 入口 |
|---|---|---|---|
| `AIASSISTANT_CAPTURE_ACCESSIBILITY_FIRST` | `false` 关闭事件驱动节奏，恢复“每次心跳都截屏” | 开 | 诊断 → 概览 → 运行环境（只读展示，不提供开关） |
| `AIASSISTANT_CAPTURE_IDLE_SECONDS` | 键鼠空闲超过该秒数后不再截屏（10–3600） | `90` | 采集与隐私 → 文件采集与节奏（即时生效） |
| `AIASSISTANT_CAPTURE_MAX_FRAME_SECONDS` | 无障碍文本稳定时仍保证截一帧的最大间隔（10–3600） | `90` | 采集与隐私 → 文件采集与节奏（即时生效） |

> 关闭 `AIASSISTANT_CAPTURE_ACCESSIBILITY_FIRST` 会让每个窗口心跳都落一张截图，磁盘与 CPU 占用回到 0.1.10 的水平，仅建议排障时使用。
> 键鼠空闲判定：Windows 用 `GetLastInputInfo`，macOS 用 CoreGraphics `CGEventSourceSecondsSinceLastEventType`，Linux X11 用 XScreenSaver 扩展；macOS 与 X11 只读取“距上次输入的时间”，不接触按键内容。Wayland 不向应用暴露全局输入时间，该平台继续用“无障碍文本在最大间隔内未变化”近似停顿，抑制更保守。

## 浏览器标签页采集

| 变量 | 作用 | 默认 | UI 入口 |
|---|---|---|---|
| `AIASSISTANT_BROWSER_TAB_INGEST` | `false` 关闭 `/ingest/browser-tab` 写入通道（设置后即固定，界面开关只读） | 开（但本地端点本身默认关闭） | 采集与隐私 → 证据通道 |

> 通道只在本地 MCP 端点运行时可达；仍需浏览器扩展携带 Bearer 令牌。扩展见 `tools/browser-extension/`。
> 日常开关请用「设置 → 采集与隐私」的「证据通道」卡片；该选择写入 `<数据目录>/privacy-channels.json`，重启后保留。

## 会议转录

| 变量 | 作用 | 默认 | UI 入口 |
|---|---|---|---|
| `AIASSISTANT_MEETING_TRANSCRIPTION` | `true` 启用会议音频转录（麦克风常开，本机 ASR；设置后即固定，界面开关只读） | 关（可在「采集与隐私」页开启） | 采集与隐私 → 证据通道 |

> 桌面端「设置 → 采集与隐私」的「证据通道」卡片是日常入口，选择写入 `<数据目录>/privacy-channels.json`。
> 环境变量只在显式设置时生效，并固定该通道的开关状态（用于无界面运行与企业统一管控）。

## 备份

| 变量 | 作用 | 默认 | UI 入口 |
|---|---|---|---|
| `AIASSISTANT_BACKUP_KEY` | CLI 恢复时替代 `--backup-key` 传入备份密钥，避免密钥出现在进程列表或命令历史 | 空 | 数据与存储 → 数据备份与恢复 → 输入备份密钥（等价交互，推荐） |

> 备份密钥是高熵随机值，只在导出时显示一次；不要写入脚本、提交到仓库或与备份文件放在一起。

## 模型网关

| 变量 | 作用 | 默认 | UI 入口 |
|---|---|---|---|
| `AIASSISTANT_MODEL_BASE_URL` | 本机/内网端点 | 未配置 | 设置 → 模型与端点 → 接口地址 |
| `AIASSISTANT_CHAT_MODEL` | 对话模型 | 未配置 | 设置 → 模型与端点 → 模型名 |
| `AIASSISTANT_EMBEDDING_MODEL` | 向量模型 | 未配置 | 设置 → 模型与端点 → 向量模型名（可选） |
| `AIASSISTANT_EMBEDDING_QUERY_PREFIX` | 查询指令前缀 | 按模型内置 | 无；属于模型档案适配 |
| `AIASSISTANT_EMBEDDING_DOCUMENT_STYLE` | 文档向量格式 | 按模型内置 | 无；属于模型档案适配 |
| `AIASSISTANT_MODEL_THINK` | 思考开关 | 关 | 设置 → 模型与端点 → 允许思考 |
| `AIASSISTANT_MODEL_THINKING_LEVEL` | 思考强度 | 按配置 | 设置 → 模型与端点 → 思考强度 |
| `AIASSISTANT_MODEL_API_KEY` | 端点密钥（也可走加密库） | 空 | 设置 → 模型与端点 → 接口密钥 |
| `AIASSISTANT_MODEL_ALLOW_REMOTE` | 允许公网端点 | 关 | 设置 → 模型与端点 → 选择“企业内网/公网 API”时自动写入 |
| `AIASSISTANT_PUBLIC_CLOUD_CONSENT` | `true` 为当前进程授予公网外发同意（CLI/无人值守）；仅本进程有效，不写入偏好 | 未授权 | 设置 → 模型与端点 → 公网模型授权（交互授权优先） |

> 安装后不带任何模型配置：「设置 → 模型与端点」不会预填地址或模型名。保存后提示「立即重启 / 稍后」，`models.json` 存在时上述环境变量不再参与解析。
> 公网档位每次启动默认未授权：桌面需在设置页显式授予，撤销或重启后失效；CLI/无人值守不能点击界面，才使用 `AIASSISTANT_PUBLIC_CLOUD_CONSENT=true` 授权当前进程。
> 仅用环境变量配置时，诊断窗口会显示变量解析出的实际值（不标注来源）；按保存会把变量值固化进 `models.json`，之后再改环境变量不会生效。

## 检索

| 变量 | 作用 | 默认 | UI 入口 |
|---|---|---|---|
| `AIASSISTANT_SEARCH_TOP_K` | 搜索与问答返回的证据条数（1–50） | `12` | 无；属于检索调优 |

## 语音

| 变量 | 作用 | 默认 | UI 入口 |
|---|---|---|---|
| `AIASSISTANT_ASR_ENGINE` | `sherpa` / `whisper` | `sherpa` | 语音 → 识别引擎（重启生效） |
| `AIASSISTANT_KWS_SCORE` | 唤醒得分阈值（0.1–10） | `3.0` | 诊断 → 概览 → 运行环境（只读展示，不提供开关） |
| `AIASSISTANT_KWS_THRESHOLD` | 唤醒判定阈值（0.01–0.99） | `0.25` | 诊断 → 概览 → 运行环境（只读展示，不提供开关） |
| `AIASSISTANT_VOICE_WAKE_CHIME` | `true`/`false` 开关唤醒提示音（正向，优先读取） | 有提示音 | 语音 → 唤醒提示音（即时生效） |
| `AIASSISTANT_VOICE_DISABLE_CHIME` | **弃用**：`true` 关闭提示音；仅在正向变量未设置时读取 | 有提示音 | 语音 → 唤醒提示音（即时生效） |
| `AIASSISTANT_VOICE_RECORD_COMMAND_AUDIO` | `true` 记录命令音频 | 关 | 语音 → 记录命令音频（即时生效并保留） |
| `AIASSISTANT_VOICE_AUDIO_RETENTION_DAYS` | **弃用**：命令音频保留天数，仅在没有 `retention.json` 时作为初始值 | `7` | 数据与存储 → 保留与清理 |

> 两个变量同时设置时以 `AIASSISTANT_VOICE_WAKE_CHIME` 为准，`AIASSISTANT_VOICE_DISABLE_CHIME` 只用于兼容旧脚本，将在下一个小版本移除。保留期请统一用「保留与清理」卡片：该卡片一次写入三项，之后环境变量不再参与。

## 保留与容量

| 变量 | 作用 | 默认 | UI 入口 |
|---|---|---|---|
| `AIASSISTANT_MEDIA_RETENTION_DAYS` | 加密媒体保留天数（同上，仅作初始值） | `30` | 数据与存储 → 保留与清理（即时生效） |
| `AIASSISTANT_MAX_STORAGE_GB` | 数据目录容量上限（GB，`0` 表示不限；超限时从最旧媒体开始擦除） | `0` | 数据与存储 → 保留与清理（即时生效） |

> 推荐在「设置 → 数据与存储」的「保留与清理」卡片中设置；保存后会写入 `<数据目录>/retention.json`，并优先于上述环境变量。
> 三项是整体写入的：在界面保存任意一项，另外两项也会一起落盘，此后这三个变量的初值全部不再参与。需要在部署期固化策略时，请直接预置 `retention.json`。

## 报告

| 变量 | 作用 | 默认 | UI 入口 |
|---|---|---|---|
| `AIASSISTANT_REPORT_TIME` | 每日自动检查时间 `HH:mm`（仅在没有 UI 保存的 `report-schedule.json` 时作为初始值） | `00:30` | 日报/周报 → 自动日报（保存后下一轮生效） |
| `AIASSISTANT_REPORT_DISABLE_SCHEDULE` | `true` 关闭自动检查（同上，仅作初始值） | 自动检查开启 | 日报/周报 → 自动日报 → 启用自动日报 |

> 推荐在桌面端「日报/周报」页的「自动日报」卡片中设置；保存后会写入 `<数据目录>/report-schedule.json`，并优先于上述环境变量。

## 本地 MCP

| 变量 | 作用 | 默认 | UI 入口 |
|---|---|---|---|
| `AIASSISTANT_MCP_ENABLED` | `true` 启用 / `false` 关闭只读 MCP；设置后每次启动都以变量为准 | 关 | 设置 → 本地 MCP（变量存在时开关只读，页面不显示变量名） |
| `AIASSISTANT_MCP_PORT` | 端口；**界面保存值优先**，变量仅作首次启动初值 | `47831` | 设置 → 本地 MCP → 端口（重启生效） |
| `AIASSISTANT_MCP_RPM` | 每分钟请求上限 | `60` | 设置 → 本地 MCP（状态行只读展示上限） |

> 端口来源会在卡片内注明（界面保存值 / 环境变量初值 / 默认值）。一旦在界面保存过端口，后续修改 `AIASSISTANT_MCP_PORT` 不再生效。
> `AIASSISTANT_MCP_ENABLED` 与证据通道同理：它用于无界面运行与企业管控，日常开关请用「设置 → 本地 MCP」，写入 `<数据目录>/local-mcp.json`。

## UI

| 变量 | 作用 | 默认 | UI 入口 |
|---|---|---|---|
| `AIASSISTANT_THEME` | `light` / `dark` | 跟随系统 | 标题栏 → 深色/浅色（即时生效并持久化到 `preferences.json`） |
| `AIASSISTANT_UI_E2E` | 启用进程内 UI 自驱动 | 关 | 无；仅 Debug/CI 构建读取，发布版忽略 |
| `AIASSISTANT_UI_E2E_SHOW` | 启动即显示窗口 | 关 | 无；仅 Debug/CI 构建读取 |
| `AIASSISTANT_UI_E2E_OUTPUT` | E2E 截图/报告目录 | `artifacts/test-results/e2e` | 无；测试专用 |

## 测试与诊断

| 变量 | 作用 | 默认 | UI 入口 |
|---|---|---|---|
| `AIASSISTANT_SOAK_DAYS` | 多日加速浸泡天数 | `3` | 无；测试专用 |
| `AIASSISTANT_REAL_SOAK_MINUTES` | 真实时钟浸泡分钟数（1–120） | 未设置时 Skip | 无；测试专用 |
| `AIASSISTANT_MAC_HELPER_E2E` | macOS 真机 Helper 用例 | 关 | 无；测试专用 |
| `AIASSISTANT_PORTAL_E2E` | Linux 真实 portal 用例 | 关 | 无；测试专用 |
| `AIASSISTANT_LINUX_BACKEND` | 强制 `wayland` / `x11` | 自动 | 诊断 → 概览 → 运行环境（只读显示当前后端，不提供切换） |
| `AIASSISTANT_WAYLAND_PIPEWIRE` | `false` 关闭 PipeWire | 开 | 诊断 → 概览 → 运行环境（与后端合并为一行只读状态） |
| `AIASSISTANT_TEST_SECRET_*` | 测试密钥前缀（仅测试） | 无 | **禁止暴露**：可把任意环境变量解析为模型密钥 |
