# 路线图与当前状态

> **状态**：living ｜ **最后更新**：2026-12-12 ｜ **适用版本**：0.2.x ｜ **维护触发条件**：阶段完成、优先级调整或发布计划变化时

本文件合并原 `status/status.md`、`status/backlog.md` 与 `release/known-limitations.md`。

## 1. 当前状态（2026-12-12）

- 版本 `0.2.1`；0.2.0 为断代升级：存储 schema 重新设计（单一基线 `schema_info` v20、统一 `reports` 表、表名/列名整理），0.1.x 数据库与可移植备份不再迁移；同时移除两个弃用语音变量、`models.json` schema 1/2、旧 `ui-state` 序号与 RapidOCR 旧构建参数。
- 核心链路闭环：采集 → 加密存储 → 检索 → 日报/问答 → 导出；本地语音与只读 MCP 可用。
- 0.1.x 已完成的全栈标准化、桌面 UI 重构与采集覆盖见 [CHANGELOG](../../CHANGELOG.md) 的 0.1.x 条目，本文件只保留当前状态与待办。

## 2. 门禁基线

```bash
dotnet build AiAssistant.sln -c Release --warnaserror
dotnet format AiAssistant.sln --verify-no-changes
dotnet test --solution AiAssistant.sln -c Release
bash tools/audit-conventions.sh
python3 -B build/sbom/generate-sbom.py --verify --check-manifest
```

- 当前测试：749 例（739 通过 / 10 跳过），0 失败；受限环境用例显式 Skip（macOS 真机 Helper、Windows 专属互操作、真实浸泡、Linux portal）。桌面端 226 例。
- 架构测试 13 项，审计 57 项；SBOM CycloneDX 1.6 校验通过（143 个组件、137 条依赖，许可证白名单 100%）。
- 真实窗口 UI E2E：macOS 27.2.1 实测 68 步、0 失败、0 跳过，覆盖首启、时间线、检索问答、日报/周报/区间、会议、项目、日历、MCP、设置九分类、诊断五标签、加密备份、备份恢复与删除确认；报告与截图在 `artifacts/test-results/e2e/ui-20261212-205214/`。Windows/Linux 截图评审仍待对应交互桌面补跑。
- macOS Swift 构建/测试/`--smoke-check` 由 macOS CI 与本地 `build/native/mac-helper.sh` 验证。

## 3. 待办路线

### P0（发布前必须）

- [ ] 在 macOS CI 跑通 `MacHelperTests` 与真机 TCC 用例；保留失败诊断产物。
- [ ] 用正式 CA/Developer ID 凭据完成一次全链路签名、公证与安装验收。
- [ ] 在干净 Windows/macOS/Linux 环境验证安装、升级、回滚、卸载与数据保留；0.2.x 必须覆盖「0.1.13 备份 → 移走数据目录 → 0.2.x 新库启动」。
- [ ] 为覆盖率设置基线阈值（先记录，再逐步提高），避免只上传不建门禁。

### P1（质量与可用性）

- [ ] Linux 真实 portal E2E 纳入受控 CI（需要可交互会话或模拟 portal）。
- [ ] macOS Intel/universal 包与签名评估。
- [ ] 扩大 ASR/KWS/OCR 黄金集与真实语料，建立跨版本回归基线。
- [ ] 大事件量（>100 万）下的检索/日报性能与内存曲线，补齐浸泡报告。
- [ ] Avalonia macOS 辅助功能桥增强，减少 OCR/坐标点击依赖。

### P2（能力扩展）

- [x] 会议转录与浏览器采集的桌面端开关，纳入「隐私与证据」页「证据通道」卡片统一管理；选择写入 `<数据目录>/privacy-channels.json`，环境变量显式设置时改为固定该通道（界面只读）。
- [x] 会议薄切片：规则识别 + 时间线手动兜底，按需生成带 `[E#]` 证据回链的摘要；不新增会议表、不持久化摘要、不落库说话人身份。
- [ ] 浏览器扩展适配 Firefox MV3 命名空间，并把端口从扩展设置改为自动发现。
- [x] macOS / Linux X11 原生键鼠空闲探针（CGEventSource / XScreenSaver）；Wayland 不提供全局输入时间，继续回退“内容稳定度”近似。
- [x] Windows 用 UI Automation 替代 `EnumChildWindows` 读取浏览器与 Electron 应用文本：Chromium/Electron（`Chrome_WidgetWin_*`）、Firefox、WinUI 框架窗口直接走 UIA，并按需发送 MSAA 根请求激活 Chromium 的渲染器无障碍；其余窗口保留 Win32 快路径，读不到再降级 UIA，最后才是 OCR。
- [x] 检索索引：FTS5 `trigram` 全文索引 + `vec0` cosine KNN + `local_date/app_name` 元数据过滤；删除清理与 `event_embeddings` 惰性回填；检索失败回退加密表 SIMD。详见 [ADR-0004](../adr/0004-sqlite-vec-isolation-and-fallback.md)。
- [ ] 可选 Whisper/说话人分离资产的按需打包矩阵。
- [ ] MCP 工具级审计与更细粒度限流（保持只读与默认关闭）。
- [x] 跨设备加密备份/迁移：每个备份独立生成 256 位密钥（Crockford Base32），AES-256-GCM 分块加密数据库、媒体与主密钥；恢复时重新绑定目标机器的系统密钥库。备份密钥轮换仍待补充。

## 4. 非目标

- 不做云端账号、跨设备同步或远程管理面。
- 不做全盘监视、按键记录、剪贴板记录。
- 不引入微服务/多进程常驻架构；不为单一平台引入破坏性专属依赖。
