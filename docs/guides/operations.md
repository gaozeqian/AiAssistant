# 运维、维护与排障

> **状态**：living ｜ **最后更新**：2026-12-11 ｜ **适用版本**：0.1.x ｜ **维护触发条件**：维护命令、备份恢复、MCP、升级卸载或平台前置变化时

本文件面向运行与维护；构建见 [环境搭建与构建](../development/setup-and-build.md)，发布见 [发布与部署](../release/release-and-deployment.md)。

## 1. 首次自检

```bash
dotnet --info
dotnet build AiAssistant.sln -c Release --warnaserror
dotnet test --solution AiAssistant.sln -c Release
dotnet run --project src/AiAssistant.Host/AiAssistant.Host.csproj -- --doctor
```

`--doctor` 输出加密库健康、Schema 版本、事件/媒体计数、模型端点能力、MCP 状态、PDF 字体；macOS 额外输出 Helper 状态、重启次数与 TCC 三项。库不健康时退出码 1。

## 2. 启停与单实例

```bash
dotnet run --project src/AiAssistant.Host/AiAssistant.Host.csproj
```

- 全新安装首次启动显示三步向导（权限 → 模型 → 隐私默认值）；隐私步骤确认或跳过前不启动采集。跳过会按默认值开始采集并保留提示，可在「设置」重新打开向导。
- 关闭窗口默认只隐藏（有托盘时），采集继续；显式「退出」才结束进程。
- 再次启动会唤回已隐藏窗口，不会启动第二个采集器：macOS/Linux 通过数据目录下 `instance.sock`，Windows 通过命名信号量（快速判重）+ 命名管道（显示窗口）。
- GNOME 等无托盘环境关闭窗口即退出。
- 保存模型配置后自动重启的新进程会显示主窗口，避免看起来像应用消失。

## 3. 报告任务与通知

- 报告页显示任务真实阶段（读取活动 → 汇总片段 → 生成摘要 → 写入日报）与百分比，不再使用模拟脉冲。
- 后台定时报告或启动补偿任务完成/失败时发送系统通知：Windows 托盘气泡、macOS 通知中心、Linux `notify-send`；工具缺失或权限被拒时只保留页内状态，不影响任务结果。
- 任务结束会自动刷新当前日期/周的版本列表与顶栏失败徽标；手动生成已经在页面内反馈，不重复发系统通知。

### 时间线纠错

- 单条活动可删除：第一次点击进入确认态，第二次才执行；删除后可点「撤销删除」恢复。删除是软删除，事件、加密媒体与检索索引仍保留在本地加密库中，按日或全量清理才会硬删除。删除时间记录在加密事件行的 `deleted_at_utc` 中，脱敏日志同时记录事件 ID，可在诊断日志中核对。
- 「排除此应用」会把应用名追加到持久化黑名单并立即生效，后续采集跳过该应用；已有记录不会被自动删除。
- 时间线支持按应用与来源筛选；修正后请到「日报/周报」页重新生成，报告按版本追加，旧版本保留。
- 相邻同应用、同来源且间隔不超过 5 分钟的记录可合并为一段，保留最早开始与最晚结束时间；原记录软隐藏、媒体不删除，可点「撤销合并」完整恢复。

### 会议片段与摘要

- 「会议」页（Ctrl+9）按日期列出会议片段。自动识别只使用本地窗口标题、浏览器会议域名（Meet/Zoom/Teams/Webex/腾讯会议/钉钉/飞书）与会议转录，并要求至少两段强证据（或一段强证据加转录）且持续不少于 5 分钟；命中原因会显示在详情里。
- 时间线选中窗口、浏览器或会议转录后点「标记为会议」，即可手动兜底；手动标记优先于自动识别，取消标记不会删除任何证据。只标记会议类来源，截图/文件事件不会成为锚点。
- 摘要需要可用模型：模型只收到该片段的脱敏证据，输出必须带 `[E#]`；无法解析出引用、未配置模型或模型失败时不展示结论，只保留转录与空态说明。每条保留的结论都列出可点击的证据条，点击跳到时间线对应记录。
- 会议片段与摘要不写新表、不持久化摘要：删除事件或按日/全量清理后片段立即消失，不会留下孤立摘要。说话人身份/声纹不落库。
- 暂停采集期间不会产生新事件，因此不会新增会议片段；会议转录服务本身也会在暂停时丢弃音频段（见 [安全与隐私](../release/security-and-privacy.md)）。

## 4. 维护命令

```bash
# 可移植加密备份 / 恢复（导出会打印一次性备份密钥；恢复需密钥 + 显式确认）
AiAssistant --backup /safe/aiassistant-backup.zip
AiAssistant --restore /safe/aiassistant-backup.zip --backup-key <密钥> --confirm-restore

# 删除全部本地数据（两步确认）
AiAssistant --purge-data --confirm-purge

# 重建向量索引
AiAssistant --rebuild-vectors

# 区间报告 / 证据问答
AiAssistant --report-range --from 2026-11-16 --to 2026-11-22
AiAssistant --ask "本周数据库迁移进展如何" --days 7
```

- 桌面端「数据与导出」页同样可以导出可移植加密备份（ZIP）并发起恢复：导出时自动生成备份密钥并要求确认已保存；恢复需输入该密钥，解密校验通过并再次确认后才在重启时覆盖当前数据。
- 无证据时问答明确降级并以退出码 1 结束。
- 报告默认写入 `artifacts/test-results/reports/`；可用 `--output` 覆盖。
- 备份包含数据库、媒体与主密钥，整体由每个备份独立生成的 256 位密钥加密；密钥只在导出时显示、不写入应用，丢失后无法恢复，请与备份文件分开保存。
- 备份可跨机器、跨系统用户恢复；恢复时主密钥会重新绑定目标机器的系统密钥库（DPAPI / Keychain / libsecret），无需目标机器原有密钥。恢复会替换现有数据，务必先备份。

## 5. 模型密钥

```bash
echo "sk-..." | AiAssistant --import-model-secret corp-api-key
AiAssistant --list-model-secrets
AiAssistant --delete-model-secret corp-api-key --confirm-delete-secret
AiAssistant --probe-model
```

密钥值只写不读；`models.json` 使用 `apiKeySecret` 引用名称。诊断页提供同样的保存/刷新/删除能力。

## 6. 本地 MCP

```bash
AIASSISTANT_MCP_ENABLED=true AiAssistant --mcp-serve
AiAssistant --mcp-token
```

- 仅监听 `127.0.0.1`，默认端口 `47831`，Bearer 令牌 + Origin/Host 白名单 + 限流。
- 只暴露 `search_events`、`activity_stats`、`list_reports`、`get_report`、`project_summary`、`report_evidence` 六个只读工具。
- 联调客户端见 `tools/mcp/`；协议细节见 [安全与隐私](../release/security-and-privacy.md)。

## 7. 诊断与日志

- GUI「本地诊断」：平台能力矩阵、模型端点、MCP 状态、最近任务、本机资源占用（CPU / 内存 / 数据目录大小与本次增长 / 磁盘剩余，每 5 秒采样，数据目录最多缓存 30 秒）与脱敏结构化日志。诊断导出位于页面末尾卡片：先生成脱敏预览（仅元数据，不含正文、密钥与完整路径），再选择 Markdown / SVG / PNG / PDF / JSON 保存；JSON 写盘内容即用户确认的预览，其他格式由同一预览生成。最近任务默认展示 5 条，完整记录见脱敏导出。设置页顶部提供采集、语音、数据与导出、日报与模板、本地诊断、会议的快捷入口，原有 Ctrl+数字 深链不变。
- 日志只记录元数据，不含正文、密钥或完整路径；空 `catch` 均经 `SuppressedExceptionLog` 记录。
- 日志与导出默认位于数据目录；E2E 截图/报告位于 `artifacts/test-results/e2e/`。

## 8. 升级、回滚与卸载

| 平台 | 升级 | 回滚 | 卸载 |
|---|---|---|---|
| Windows | 新 MSI 覆盖安装（MajorUpgrade） | 卸载后安装旧 MSI | 应用与功能；数据目录默认保留 |
| macOS | 新 `.pkg`/`.app` 替换 | 恢复旧 `.app` 或 pkg | 删除 `/Applications/AiAssistant.app` |
| Linux | 安装新 deb/tar | 重装旧 deb 或解压旧 tar | `apt remove aiassistant`；数据目录保留 |

升级前用 `--backup` 或复制数据目录；回滚后若 schema 已升级，使用对应版本备份恢复。完整签名、校验与卸载说明见 [发布与部署](../release/release-and-deployment.md)。

## 9. 平台排障

**macOS**

- 首次运行需授予屏幕录制、辅助功能、麦克风；`--doctor` 查看 TCC。
- Swift Helper 未随包或不可执行时相关能力降级；`bash build/native/mac-helper.sh build` 后重打包。
- Helper socket 位于用户私有 `$TMPDIR`，不落到共享 `/tmp`。

**Linux**

- 依赖：`libsecret-1-0`、`libx11-6`、`libice6`、`libsm6`、`libfontconfig1`；Wayland 抓屏需 `xdg-desktop-portal` + `pipewire`。
- portal 对话框必须批准；`AIASSISTANT_LINUX_BACKEND=X11` 可临时回退。
- `AIASSISTANT_WAYLAND_PIPEWIRE=false` 关闭 PipeWire，退回按需 portal 截图。
- 键鼠空闲在 X11 下经 XScreenSaver 扩展读取；Wayland 不向应用暴露全局输入时间，继续用“无障碍文本稳定度”近似。自动截帧仍只在 X11 挂载；Wayland 的屏幕画面来自用户批准的 portal 会话（手动快照或已授权的 PipeWire 流）。

**Windows**

- 数据目录 `%LOCALAPPDATA%\AiAssistant`；MSI 为 `perMachine`，需管理员。
- 未签名包会被 SmartScreen/证书信任拦截；开发自签名产物带 `-dev`。

性能、浸泡与基准口径见 [测试与评测](../development/testing-and-benchmarks.md)。
