# 路线图与当前状态

> **状态**：living ｜ **最后更新**：2026-12-12 ｜ **适用版本**：0.1.x ｜ **维护触发条件**：阶段完成、优先级调整或发布计划变化时

本文件合并原 `status/status.md`、`status/backlog.md` 与 `release/known-limitations.md`。

## 1. 当前状态（2026-12-12）

- 版本 `0.1.13`；三平台交付矩阵可构建、可打包、可签名（正式凭据由发布环境提供）。
- 核心链路闭环：采集 → 加密存储 → 检索 → 日报/问答 → 导出；本地语音与只读 MCP 可用。
- 本阶段完成的全栈标准化重构：
  - 诊断/基准/UI E2E 物理迁入 `tools/AiAssistant.Diagnostics.Host`，产品程序集不再链接或排除它们。
  - `artifacts/` 统一为 `bin/obj/publish/staging/dist/cache/test-results/tmp`；SwiftPM 与测试临时目录全部收口。
  - CLI 命令化、`RuntimeServices` 类型化服务图、不可变 `DesktopLaunchContext`；`Program.cs` ≤150 行。
  - 桌面 UI 重构：4 个工作区（时间线 / 检索与问答 / 日报与周报 / 会议）＋左侧栏与底部状态栏，设置与诊断改为独立窗口；设置 9 分类、分类搜索、脏状态保存/放弃、重启提示，诊断 5 标签。
  - 桌面状态与平台集成：主/设置/诊断窗口几何、最后工作区/分类/标签、分隔条与侧栏状态写入 `ui-state.json`；新增关于窗口、macOS 原生菜单、托盘/`☰` 菜单同步、首启四步指示。
  - 破坏性操作统一走对话框：时间线删除/合并/排除，数据删除日期/清空全部（输入「删除全部」）、备份密钥与恢复重启提示。
  - MCP 拆为传输/鉴权/生命周期；采集、语音、PipeWire、macOS 适配器与 Swift 能力按职责拆分。
  - 测试工程按模块拆为 15 个；新增 `Testing.Common`、Desktop/Host/Application/Models/LocalApi/Soak 工程；显式 Skip 替代静默 return。
  - 发布态二进制统一为 `AiAssistant` / `aiassistant`；安装包遵循各 OS 原生命名与目录规范。
  - 文档从 44 篇收敛为 27 篇，新增桌面 UI 指南；单一事实源与自动可达性检查继续生效。
  - P1 采集与证据补齐：事件驱动截帧 + 无障碍文本优先（`ScreenCaptureCadencePolicy`）、浏览器标签页写入通道（`/ingest/browser-tab` + `tools/browser-extension/`）、可选会议转录（`MeetingTranscriptionService`）。
  - P2 采集覆盖：两个可选证据通道并入「采集与隐私」页并可持久化；Windows 无障碍读取改用 UI Automation，浏览器与 Electron 窗口不再只能靠 OCR 周期取字。

## 2. 门禁基线

```bash
dotnet build AiAssistant.sln -c Release --warnaserror
dotnet format AiAssistant.sln --verify-no-changes
dotnet test --solution AiAssistant.sln -c Release
bash tools/audit-conventions.sh
python3 -B build/sbom/generate-sbom.py --verify --check-manifest
```

- 当前测试：734 例（729 通过 / 5 跳过），0 失败；受限环境用例显式 Skip（macOS 真机 Helper、真实浸泡、Linux portal）。桌面端 216 例。
- 架构测试 13 项，审计 54 项；SBOM CycloneDX 1.6 校验通过（147 个组件、141 条依赖，许可证白名单 100%）。
- 真实窗口 UI E2E：headless/E2E_ 用例全部通过；Windows 11 以 Debug 运行 `tools/AiAssistant.Diagnostics.Host --ui-e2e` 得到 27 步、0 失败、1 跳过（语音资产缺失），截图/报告在 `artifacts/test-results/e2e/ui-20261212-091305/`。macOS/Linux 截图评审仍待对应交互桌面补跑。
- macOS Swift 构建/测试/`--smoke-check` 由 macOS CI 与本地 `build/native/mac-helper.sh` 验证。

## 3. 待办路线

### P0（发布前必须）

- [ ] 在 macOS CI 跑通 `MacHelperTests` 与真机 TCC 用例；保留失败诊断产物。
- [ ] 用正式 CA/Developer ID 凭据完成一次全链路签名、公证与安装验收。
- [ ] 在干净 Windows/macOS/Linux 环境验证安装、升级、回滚、卸载与数据保留。
- [ ] 为覆盖率设置基线阈值（先记录，再逐步提高），避免只上传不建门禁。

### P1（质量与可用性）

- [ ] Linux 真实 portal E2E 纳入受控 CI（需要可交互会话或模拟 portal）。
- [ ] macOS Intel/universal 包与签名评估。
- [ ] 扩大 ASR/KWS/OCR 黄金集与真实语料，建立跨版本回归基线。
- [ ] 大事件量（>100 万）下的检索/日报性能与内存曲线，补齐浸泡报告。
- [ ] Avalonia macOS 辅助功能桥增强，减少 OCR/坐标点击依赖。

### P2（能力扩展）

- [x] 会议转录与浏览器采集的桌面端开关，纳入「采集与隐私」页「证据通道」卡片统一管理；选择写入 `<数据目录>/privacy-channels.json`，环境变量显式设置时改为固定该通道（界面只读）。
- [x] 会议薄切片：规则识别 + 时间线手动兜底，按需生成带 `[E#]` 证据回链的摘要；不新增会议表、不持久化摘要、不落库说话人身份。
- [ ] 浏览器扩展适配 Firefox MV3 命名空间，并把端口从扩展设置改为自动发现。
- [x] macOS / Linux X11 原生键鼠空闲探针（CGEventSource / XScreenSaver）；Wayland 不提供全局输入时间，继续回退“内容稳定度”近似。
- [x] Windows 用 UI Automation 替代 `EnumChildWindows` 读取浏览器与 Electron 应用文本：Chromium/Electron（`Chrome_WidgetWin_*`）、Firefox、WinUI 框架窗口直接走 UIA，并按需发送 MSAA 根请求激活 Chromium 的渲染器无障碍；其余窗口保留 Win32 快路径，读不到再降级 UIA，最后才是 OCR。
- [x] 检索索引：FTS5 `trigram` 全文索引 + `vec0` cosine KNN + `local_date/app_name` 元数据过滤；删除清理与 `event_vectors` 惰性回填；检索失败回退加密表 SIMD。详见 [ADR-0004](../adr/0004-sqlite-vec-isolation-and-fallback.md)。
- [ ] 可选 Whisper/说话人分离资产的按需打包矩阵。
- [ ] MCP 工具级审计与更细粒度限流（保持只读与默认关闭）。
- [x] 跨设备加密备份/迁移：每个备份独立生成 256 位密钥（Crockford Base32），AES-256-GCM 分块加密数据库、媒体与主密钥；恢复时重新绑定目标机器的系统密钥库。备份密钥轮换仍待补充。

## 4. 非目标

- 不做云端账号、跨设备同步或远程管理面。
- 不做全盘监视、按键记录、剪贴板记录。
- 不引入微服务/多进程常驻架构；不为单一平台引入破坏性专属依赖。
