# 配置

> **状态**：living ｜ **最后更新**：2026-12-12 ｜ **适用版本**：0.2.x ｜ **维护触发条件**：数据目录、配置键、默认模型、保留策略或端点策略变化时

本文件是数据目录、`models.json` 与默认值的唯一权威；环境变量见 [environment-variables.md](environment-variables.md)，命令行见 [cli.md](cli.md)。

## 1. 数据目录

| 平台 | 默认路径 |
|---|---|
| Windows | `%LOCALAPPDATA%\AiAssistant` |
| macOS | `~/Library/Application Support/AiAssistant` |
| Linux | `~/.local/share/AiAssistant` |

覆盖：`AIASSISTANT_DATA_DIRECTORY`。目录内存放加密数据库、系统密钥库引用、媒体库、向量索引、语音日志、`models.json`、`report-schedule.json`（日报/周报定时设置）、`retention.json`（保留与容量策略）、`preferences.json`（桌面偏好）与 `ui-state.json`（窗口与页面状态）。

### 桌面偏好

`preferences.json` 保存桌面端可编辑、且过去只能通过环境变量设置的项目：主题、文件采集白名单与节奏、应用/窗口黑名单、语音引擎/语音命令开关/提示音/命令音频、本地 MCP 端口、首启向导进度（`onboardingState`：`NotStarted` / `Permissions` / `Model` / `Privacy` / `Done` / `Skipped`）、公网授权审计历史（`publicCloudConsentHistory`：时间、授予/撤销、说明，仅元数据）、报告展示（`reportTemplate`：`Daily` / `Weekly` / `Standup`，以及 `reportIncludeSummary` / `reportIncludeTimeline` / `reportIncludeStats` / `reportIncludeStandup` 章节开关）与应用分类覆盖（`appCategoryOverrides`：应用名 → 类别 ID，设置 → 项目、归因与分类）。授权本身仍按会话生效，历史不会让下次启动自动获得授权。语音命令开关为 `true` 时应用启动即进入待唤醒状态，不需要每次重启后手动开启。主题值为 `system` 时显式跟随系统，且优先于 `AIASSISTANT_THEME` 的一次性初值。优先级为 **UI 保存值 > 环境变量初值 > 内置默认值**；未在 UI 选择过的字段省略，删除文件即回到环境变量/默认值。各变量的 UI 入口见 [环境变量](environment-variables.md)。

### 窗口状态

`ui-state.json` 只保存界面几何与恢复信息，不含活动正文、密钥或文件路径：

- `mainWindow`：窗口位置、上次普通状态下的宽高、是否最大化；
- `lastSectionIndex`：上次停留的页面；
- `splitterWidths`：各工作区列表栏宽度（按 `timeline` / `search` / `reports` / `meetings` 记录）；
- `settingsWindow`、`diagnosticsWindow`：设置/诊断窗口的位置、普通状态宽高与是否最大化；
- `lastSettingsCategory`、`lastDiagnosticsTab`：设置窗口最后分类与诊断最后标签；
- `sidebarCollapsed`、`showMainWindowOnStart`：侧栏状态与下次启动是否直接显示窗口（首启、无托盘与 `--show-window` 仍会显示）。窄窗口的自动收起不会写成用户选择。

窗口位置恢复前会校验显示器工作区；显示器被拔掉或记录越界时回到主屏居中。文件损坏或不可读时按默认窗口尺寸启动，不阻塞应用。

## 2. 加密与保留

| 项 | 默认 |
|---|---|
| 数据库 | SQLite3MC 加密；master key 由系统密钥库保护 |
| 媒体 | AES-GCM；默认保留 30 天，每小时扫描一次过期媒体；可设置存储上限，超限时从最旧媒体开始擦除 |
| 命令音频 | 默认不落盘；开启后默认保留 7 天（1–365） |
| 自动报告 | 每日 18:30 生成当天日报、每周五 18:30 生成本周周报（可在「日报与周报」工作区修改，自动周报默认开启）；应用启动时补生成错过的当天日报并检查前一天：无活动不生成；已有日报但生成后又有活动记录时自动追加新版本 |

保留天数与存储上限在「设置 → 数据与存储」的「保留与清理」卡片中设置，保存到 `<数据目录>/retention.json` 并立即生效；只有该卡片显示具体数值，诊断窗口与语音分类只提示按此设置擦除，避免设置变更后各页显示不一致。

数据删除、备份与恢复见 [运维指南](../guides/operations.md)。

### 自动报告定时设置

桌面端「日报与周报」工作区的「自动日报」与「自动周报」卡片共用 `<数据目录>/report-schedule.json`：

```json
{
  "time": "18:30",
  "enabled": true,
  "weeklyEnabled": true,
  "weeklyDay": "Friday",
  "weeklyTime": "18:30"
}
```

`time` 为日报的本地时间 `HH:mm`，检查目标为当天；`weeklyDay` / `weeklyTime` 为自动周报的星期与时间，到点生成该星期所在的那一周（周一至周日）。删除该文件后，日报时间回退到 `AIASSISTANT_REPORT_TIME`，`AIASSISTANT_REPORT_DISABLE_SCHEDULE=true` 同时关闭日报与周报的自动生成；周报默认周五 18:30、开启。

## 3. `models.json`

默认路径 `<数据目录>/models.json`，覆盖 `AIASSISTANT_MODELS_CONFIG`。示例见 `samples/models.example.json`。

Schema 3 保存当前在用的模型：对话端点必填，向量端点可选；向量可复用对话地址与密钥，也可使用独立地址与密钥。所有端点统一走 OpenAI 兼容协议，不再有 provider 字段：

```json
{
  "schemaVersion": 3,
  "chat":      { "tier": "PublicCloud", "baseUrl": "https://api.deepseek.com", "model": "deepseek-chat", "apiKeySecret": "chat-endpoint-key", "allowRemoteEndpoint": true },
  "embedding": { "tier": "PublicCloud", "baseUrl": "https://api.siliconflow.cn", "model": "BAAI/bge-m3", "apiKeySecret": "embedding-endpoint-key", "allowRemoteEndpoint": true }
}
```

| 配置键 | 含义 |
|---|---|
| `schemaVersion` | 配置 schema 版本；0.2.0 起必须为 `3`，`1`/`2` 已不再读取 |
| `chat` | 当前对话模型端点（必填） |
| `embedding` | 当前向量模型端点（可选；缺省时继承 `chat` 的地址与密钥，向量模型为空，检索改用关键词） |
| `*.tier` | 端点档位：`LocalOffline` / `CorporateIntranet` / `PublicCloud` |
| `*.baseUrl` | 端点地址（http/https，不含 `/v1` 路径）；loopback 端点绕过系统代理 |
| `*.model` | 模型名（对话或向量） |
| `*.apiKeySecret` | 加密密钥库中的名称；禁止明文 |
| `*.think` / `thinkingLevel` | 思考开关与强度（仅对话端点，`low`/`medium`/`high`），映射为 `reasoning_effort` |
| `*.timeoutSeconds` / `proxyUrl` / `enterpriseCaPath` / 客户端证书 | 企业端点可选项 |

规则：

- 端点统一调用 `/v1/chat/completions`、`/v1/embeddings`、`/v1/models`；Ollama、LM Studio、vLLM 与云厂商只差地址、模型名和密钥。
- 本地模型不是必须项；不再要求 `LocalOffline` 端点或 `defaultTier`。
- 档位即策略：选择 `PublicCloud` 只解锁公网端点，实际外发还需在「设置 → 模型与端点 → 公网模型授权」显式授予本次运行的同意；撤销或重启后立即失效。选择 `CorporateIntranet` 即允许内网；`defaultTier` 始终跟随 `chat.tier`。非交互运行（CLI/无人值守）可用 [环境变量](environment-variables.md) `AIASSISTANT_PUBLIC_CLOUD_CONSENT=true` 为当前进程授权。
- `LocalOffline` 端点必须是 loopback；内网/公网端点必须 `allowRemoteEndpoint=true`（UI 保存时自动写入）。
- 未使用的档位与端点不会写入文件。

## 4. 首次启动与模型默认值

安装后不预置任何模型配置：`models.json` 不存在时应用以「未配置模型」状态启动，设置窗口的「模型与端点」提示选择来源、填写接口地址与模型名，评测、问答与日报降级而不是伪造结果。界面不预填地址或模型名，也没有内置的默认模型名；只有保存过一次模型配置，`<数据目录>/models.json` 才会出现。

| 用途 | 参考模型名（仅供参考，不是默认值） |
|---|---|
| 对话 | `gemma4:12b` |
| Embedding | `embeddinggemma-2:740m`（768 维） |

不写 `models.json` 时，设置 `AIASSISTANT_MODEL_BASE_URL`、`AIASSISTANT_CHAT_MODEL`、`AIASSISTANT_EMBEDDING_MODEL` 中的任意一个即视为显式选择环境变量配置；未设置的项保持为空，不会被替换成参考值。三者都不设置则不启用任何模型。

## 5. 语音模型解析

顺序：`AIASSISTANT_SHERPA_MODEL_DIR` → `<数据目录>/models/sherpa` → `<应用目录>/models/sherpa`。数据目录优先，允许用户覆盖随包资产。安装与目录结构见 [模型指南](../guides/models.md)。

## 6. 本地 MCP

默认关闭；启用后只监听 `127.0.0.1:47831`，Bearer 令牌，六个只读工具。端口、限流与开关见 [environment-variables.md](environment-variables.md)。

界面开关写入 `<数据目录>/local-mcp.json`，端口写入 `preferences.json`。显式设置 `AIASSISTANT_MCP_ENABLED` 时该变量固定开关状态、「设置 → 本地 MCP」开关只读（页面不显示变量名，只说明由部署配置固定）；`AIASSISTANT_MCP_PORT` 只作首次启动初值，界面保存过端口后不再生效。

## 7. 产物目录

`AIASSISTANT_ARTIFACTS_ROOT` 覆盖默认 `<仓库根>/artifacts`；仅影响测试、基准、打包与 SBOM，不影响用户数据目录。
