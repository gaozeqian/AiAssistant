# 安全与隐私

> **状态**：living ｜ **最后更新**：2026-12-09 ｜ **适用版本**：0.1.x ｜ **维护触发条件**：威胁模型、加密、权限、日志或数据保留策略变化时

本文件合并原 `release/privacy.md`、`release/known-limitations.md` 与部分 `release/performance.md`；漏洞报告流程见 [SECURITY.md](../../SECURITY.md)。

## 1. 信任边界

| 边界 | 信任假设 |
|---|---|
| 本机用户会话 | 可信；同一用户下的其他进程不在防护范围内 |
| 屏幕/窗口/文件/音频 | 只读采集；经用户权限授予 |
| SQLite3MC 数据库与媒体 | 静态加密；密钥由系统密钥库保护 |
| macOS Helper | 同用户本地进程；版本化 AF_UNIX IPC + 一次性 token |
| 本地 MCP | 仅 loopback；Bearer 令牌；Origin/Host 白名单；限流 |
| 模型端点 | 本机默认；内网/公网需策略允许，公网需显式同意 |

## 2. 静态加密

- **数据库**：SQLite3MC 加密；master key 由 DPAPI（Windows）、Keychain（macOS）或 libsecret（Linux）保护。
- **媒体**：AES-GCM；密钥只在选中预览、导出或语音反馈时解密；明文不写临时文件，使用后清零。
- **模型密钥**：AES-GCM 加密库；`models.json` 只保存 `apiKeySecret` 名称；密钥值只写不读。
- **备份**：可移植加密备份（数据库 + 媒体 + 主密钥），整体由每个备份独立生成的 256 位密钥经 AES-256-GCM 分块加密；密钥只在导出时显示、不写入应用，丢失后无法恢复。恢复需 `--backup-key` 与 `--confirm-restore`；主密钥会重新绑定目标机器的系统密钥库，因此可跨机器、跨系统用户恢复。

Schema 迁移与密钥库设计见 [ADR-0003](../adr/0003-sqlite3mc-keystore-and-aesgcm-media.md)。

## 3. 本地 IPC 与 MCP

**macOS Helper**

- 版本化握手；协议不兼容进入终态而不是重启循环。
- 一次性 32 字节 token，固定时间比较。
- socket 位于用户私有目录（macOS `$TMPDIR`，Linux `$XDG_RUNTIME_DIR/aiassistant`），`0700`，`sun_path ≤96` 字节；不回退共享 `/tmp`。

**Loopback MCP**

- 仅绑定 `127.0.0.1`；拒绝非 loopback peer。
- Host/Origin 白名单防 DNS rebinding；未授权请求不消耗限流配额。
- Bearer 固定时间比较；`MCP-Protocol-Version` 协商；默认关闭。
- MCP 工具面只暴露四个只读工具，无写工具。

**浏览器标签页写入通道**

- 唯一写入路径：`POST /ingest/browser-tab`，与只读 MCP 共用监听器与令牌，仅在本地端点开启时可达。
- Origin 只接受浏览器扩展（`chrome-extension://` / `moz-extension://` / `safari-web-extension://`）、loopback 页面或缺失（本机 CLI）；网页 Origin 一律 403。
- 只接受 `http`/`https`；丢弃查询串、锚点与 `user:pass@`；标题先脱敏再落库；无痕标签页（`incognito=true`）与黑名单标题直接拒绝；30 秒内相同 URL+标题只写一次。
- 不采集页面正文、截图、Cookie 或表单内容。

## 4. 模型调用与数据外发

- 默认 `LocalOffline`；内网/公网端点由 `models.json` 中的端点档位约束。选择公网档位只解锁端点，实际外发还需在设置页显式授权；授权仅对本次运行有效，撤销或重启后公网调用（含后台向量索引）立即被拒绝。非交互运行可用 `AIASSISTANT_PUBLIC_CLOUD_CONSENT=true` 为单个进程授权，该值不写入偏好。
- loopback 端点显式绕过系统代理，避免请求被代理转发。
- 发送前脱敏（`ITextRedactor`），模型审计只记录元数据：用途、档位、模型、长度、耗时、错误类型。
- 不存在“无证据也生成答案”的路径；证据缺失时明确降级。

## 5. 日志、导出与诊断

- 结构化日志只含元数据；禁止正文、密钥、完整文件路径。
- 空 `catch` 必须经 `SuppressedExceptionLog.Trace` 脱敏记录。
- 诊断导出先生成脱敏预览，用户确认后才写盘。
- 报告与问答导出在本机生成；媒体清理后只保留结构化证据。

## 6. 采集范围与隐私默认

- 全新安装先显示三步首启向导（权限 → 模型 → 隐私默认值）；在隐私步骤确认或明确跳过之前不启动采集，跳过按默认值启动并保留「首启未完成」提示。首启进度写入 `preferences.json`，可随时从设置重新打开。
- 只采集明确白名单目录的文件活动；默认不监视全盘、不记录按键或剪贴板。
- 应用/窗口黑名单内置密码管理器与隐私浏览规则；用户可追加关键字，自定义规则写入 `preferences.json`，重启后继续生效。多显示器下每块屏按各自显示的顶层窗口判定，命中即丢弃该屏画面；Wayland portal 只能获得合成画面，改为按 AT-SPI 枚举画面内的所有窗口，命中任一即丢弃整帧（未暴露 AT-SPI 的应用无法覆盖）。
- 截图按事件驱动：切窗必截，无障碍文本变化才截，文本稳定时最多每 `AIASSISTANT_CAPTURE_MAX_FRAME_SECONDS` 补一帧；键鼠空闲超过 `AIASSISTANT_CAPTURE_IDLE_SECONDS` 时只保留文本心跳，不再截屏。
- 会议转录默认关闭；只能在「隐私与控制」页的「证据通道」卡片开启（或由 `AIASSISTANT_MEETING_TRANSCRIPTION=true` 固定），开启后订阅麦克风，转录文本经脱敏后写入加密库，音频本身不落盘。浏览器标签页上报同页可关闭，关闭后 `/ingest/browser-tab` 直接拒绝；两个开关都写入 `<数据目录>/privacy-channels.json`，环境变量存在时以环境变量为准。
- 会议片段与摘要是从现有事件按需推导，不新增会议表，也不持久化摘要；删除事件或按日/全量清理后片段立即消失。摘要只在用户点击时调用模型，未配置模型或模型输出没有可解析的 `[E#]` 引用时不展示结论；说话人身份与声纹不落库，事件表没有 speaker/voiceprint 字段。
- Windows 无障碍读取按窗口分流：Chromium/Electron、Firefox、WinUI 框架窗口走 UI Automation，并对每个窗口只发送一次 MSAA 根请求以激活 Chromium 渲染器无障碍；其余窗口先用 Win32 控件树。两条路径都跳过密码控件（`ES_PASSWORD` / `IsPassword`），取不到文本才落回 OCR。
- 暂停会立即阻断入口并清空待处理队列；暂停期间的语音命令仍可执行（便于用「恢复采集」解除暂停），但不写命令记录与命令音频；恢复后**不补采**暂停期间内容。
- 删除单条时间线记录为软删除：记录、加密媒体与检索索引保留在本地加密库中以便立即撤销；删除时间记录在加密事件行的 `deleted_at_utc` 中，「数据与导出」的按日/全量清理会硬删除并释放媒体。
- 媒体默认保留 30 天；命令音频默认不落盘，开启后保留 7 天。保留天数与存储上限可在「数据与导出」页调整，超限时从最旧媒体开始擦除。
- 退出应用前可选择清理数据；`--purge-data --confirm-purge` 删除结构化事件、媒体、日报、任务与语音日志。

## 7. 平台权限

| 平台 | 权限 |
|---|---|
| Windows | 麦克风（桌面应用）；无需全盘/管理员权限 |
| macOS | 屏幕录制、辅助功能、麦克风（TCC）；Helper 随 `.app` 分发 |
| Linux | portal 屏幕共享批准；麦克风；libsecret 钥匙环 |

缺失权限只降级相关能力（`CapabilityState`），不使整条管线崩溃。

## 8. 已知限制

- 同一用户下的恶意本地进程不在防护范围；MCP 仍以 loopback + token 降低风险。
- macOS Avalonia 辅助功能桥不暴露带名字的按钮，AX 驱动部分场景需 OCR/坐标点击。
- Linux GNOME 默认无托盘；关闭窗口即退出。Wayland 外部输入注入可能被合成器拦截。
- 完整磁盘加密、终端防截屏、内核级 EDR 不在应用职责内。
- 公网模型的数据处理受端点提供方条款约束；应用只在用户显式同意后发送脱敏文本。
