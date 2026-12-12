# AX 驱动 UI 端到端测试（最接近真人）

`ax-e2e.swift` 通过 macOS 辅助功能（Accessibility / AXUIElement）驱动**打包后的真实 `.app`**：
枚举真实窗口控件、用真实鼠标事件（CGEvent）或 `AXPress` 点击、并断言可见状态变化。

## 前置条件（一次性授权，给运行本脚本的宿主进程）

1. 系统设置 → 隐私与安全性 → **辅助功能**：勾选运行本脚本的终端 / IDE。
2. 系统设置 → 隐私与安全性 → **屏幕与系统音频录制**：勾选同一进程（若做截图断言）。

检查是否已授权：

```bash
swift -e 'import ApplicationServices; print(AXIsProcessTrusted())'
```

## 用法

```bash
# 先打包（产生签名后的 .app，含 --show-window 钩子）
bash build/package/package-macos.sh --identity "<你的签名身份>" --version 0.1.0

# 打印窗口 AX 树（诊断控件角色/标题）
swift tools/ui-e2e/ax-e2e.swift probe

# 执行完整用户场景
swift tools/ui-e2e/ax-e2e.swift run
```

## 应用侧钩子

- `--show-window`：tray-only 应用默认不显示主窗口，该参数设置 `AIASSISTANT_UI_E2E_SHOW=1`，
  让 `ShellApp` 在启动时立即 `Show()` 主窗口，供 AX 驱动。
- `--data-directory <dir>`：隔离数据目录，避免污染真实数据。

两者都在 `src/AiAssistant.Host/Program.cs` 的 GUI 交接处映射为环境变量。

> UI 自驱动钩子只在 **Debug/CI 构建**读取：发布版忽略 `AIASSISTANT_UI_E2E` 与 `AIASSISTANT_UI_E2E_SHOW`，避免用户环境变量驱动已安装应用的界面。因此联调请用 `dotnet run` 或 Debug 产物，不要用打包产物。

## 当前状态（2026-12-12）

界面已改为 4 个工作区＋独立设置/诊断窗口，Swift 脚本只做**主窗口 OCR 冒烟**：

- 通过 AX 读取窗口标题与底部状态栏「正在本机采集」「语音休眠」；
- 通过 **Vision OCR 定位窗口截图中的文字 → 真实 CGEvent 坐标点击**，完成
  「点击暂停采集 → 状态栏变已暂停 → 点击恢复采集」的完整点击流程；
- 设置十分类、诊断五标签、关于窗口与破坏性对话框由产品内 `--ui-e2e` 与 headless 用例覆盖，
  OCR 脚本不再切换旧标签页。

## 已知限制

Avalonia 的 macOS 辅助功能桥只暴露窗口、`TextBlock`（`kAXValue`）和 `TabGroup`，
**不暴露带名字的按钮/标签**（`AutomationProperties.Name` 未桥接到 NSAccessibility）。
因此点击走的是「截图 + OCR 定位 + 坐标点击」，而非按名点击。坐标点击依赖：

- 运行本脚本的宿主进程已授予 **屏幕与系统音频录制**（截图）与 **辅助功能**（CGEvent 点击）。

## 应用侧钩子

- `--show-window`：tray-only 应用默认不显示主窗口，该参数让 `ShellApp` 启动时立即显示主窗口。
- `--data-directory <dir>`：隔离数据目录，避免污染真实数据。
- `AIASSISTANT_THEME=light|dark`：固定主题（默认跟随系统）。

## 曾修复的阻塞 bug

窗口不显示的真因是**时区 bug**：`ReportsViewModel` / `DataManagementViewModel` 用
`new DateTimeOffset(DateTime.Today, TimeSpan.Zero)` 初始化日期，在非 UTC 机器（如 GMT+8）上
`DateTime.Today` 的 `Kind=Local` 与 `offset=Zero` 不匹配而抛异常，导致整个桌面外壳创建失败——
无窗口、无托盘，只有后台采集存活。已改为 `DateTimeOffset.Now.Date` 并补回归测试。

## 进程内替代（已可用）

`tests/AiAssistant.Desktop.Tests/DesktopViewModelTests.cs` 中的 `FullWindow_*` 场景在
Avalonia.Headless 内驱动真实 `MainWindow`（真实指针点击/键盘/文本输入），平台端口用 fake，
是当前稳定可跑的「带 UI」端到端自动化。

## 真实平台自驱动（Linux / 任意带显示环境，`--ui-e2e`）

Linux 的 GNOME Wayland 会拦截 XTest 外部输入注入，且 Avalonia 不向 AT-SPI 暴露控件树，
因此提供**进程内自驱动**的真实 UI 端到端模式：应用自己启动真实 Avalonia 窗口（原生
Wayland 或 X11 后端、真实 Skia 渲染、真实主题与托盘），在 UI 线程上驱动 4 个工作区、
设置十分类、诊断五标签、关于窗口与破坏性对话框，执行暂停/恢复、删除/合并、确认框、
主题切换与数据删除，每步用 `RenderTargetBitmap` 输出 PNG，最后写出通过/失败报告并退出。

```bash
# 必须用 Debug：自驱动钩子只在 Debug/CI 构建启用
AIASSISTANT_DATA_DIRECTORY=<隔离目录> \
AIASSISTANT_MODELS_CONFIG=/path/to/models.json \
AIASSISTANT_SHERPA_MODEL_DIR=/path/to/sherpa \
  dotnet run --project tools/AiAssistant.Diagnostics.Host -c Debug -- --ui-e2e
# 退出码 0 全部通过；1 有失败步骤；报告与截图写入 artifacts/test-results/e2e/ui-<时间>/
```

- 输出目录可用 `AIASSISTANT_UI_E2E_OUTPUT` 覆盖；语音资产缺失时该步验证降级说明而不是跳过。
- 无推理运行时的主机可用 `AIASSISTANT_MODELS_CONFIG` 指向任意 OpenAI 兼容端点的
  `models.json`（schema 3）；UI 仍为真实驱动，但模型叙述质量不在断言范围内。
  Wayland 首次抓屏若停在 xdg-desktop-portal 授权对话框，快照步骤会显式跳过而不是失败。
- 仓库自带确定性桩端点 `model-stub.py`（仅开发用），无外部依赖：

  ```bash
  python3 tools/ui-e2e/model-stub.py --port 18571 &
  cat > /tmp/e2e-models.json <<'JSON'
  {
    "schemaVersion": 3,
    "chat": { "tier": "LocalOffline", "baseUrl": "http://127.0.0.1:18571", "model": "e2e-chat" },
    "embedding": { "tier": "LocalOffline", "baseUrl": "http://127.0.0.1:18571", "model": "e2e-embed" }
  }
  JSON
  AIASSISTANT_MODELS_CONFIG=/tmp/e2e-models.json \
    dotnet run --project tools/AiAssistant.Diagnostics.Host -c Debug -- --ui-e2e
  ```

- 内网 Ollama 的 `models.json` 用 `"tier": "CorporateIntranet"` 并设置
  `"allowRemoteEndpoint": true`（`LocalOffline` 只接受 loopback）。
- 语音资产安装后（`bash tools/install-voice-models.sh <数据目录>`），把
  `AIASSISTANT_SHERPA_MODEL_DIR` 指向 `<数据目录>/models/sherpa`；模型齐全时语音步骤
  走真实启停，缺失时验证降级说明。
- 已知：真实桌面退出时异步服务释放可能阻塞，运行器写报告后会在 5 秒内确定性 `Environment.Exit`。
- 2026-12-12 在 macOS 27.2.1 实测 68 步、0 失败、0 跳过。Swift Helper 已构建，
  KWS/Paraformer/VAD/MeloTTS 经 `AIASSISTANT_SHERPA_MODEL_DIR` 接入；麦克风、屏幕录制、
  辅助功能 TCC 均已授权。语音步骤进入 `mode=functional`（真实启用/关闭）；手动快照
  断言产生 2 个加密媒体；Helper 直连另验证到 1280×831 PNG、AX 文本
  （`source=accessibility`）与截图 OCR（`source=ocr`）。末步清空前暂停采集，避免把
  清空后新写入的帧误判为未清空。模型端点为本机 Ollama `gemma4:12b` +
  `embeddinggemma-2:740m`，报告与截图见
  `artifacts/test-results/e2e/ui-20261212-205214/`。
  同日在 Ubuntu 26.04 / GNOME 50 Wayland 交互桌面用**内网 Ollama**（`gemma4:12b` +
  `embeddinggemma-2:740m`）与已安装的 KWS/Paraformer/VAD/MeloTTS 资产实测 68 步、0 失败、
  0 跳过（首次未授权 Wayland portal 时快照步骤会显式跳过而不是失败）：
  真实窗口、首启期间采集状态真实性、真实模型测试连接/问答/日报/周报/区间/会议摘要、暂停、
  黑名单、快照、时间线正文搜索/筛选/删除/合并/撤销/会议标记/分页 200→220/排除应用、
  检索问答/复制/导出/空查询/键盘输入与证据回链、日报审阅/版本对比/客户视图脱敏/五种导出、
  周报与区间生成/导出、周度洞察回链、会议摘要/摘要与转录证据回链/空态、项目创建/归属/删除、
  自动报告计划与分类覆盖、日历导入、隐私证据通道开关、采集节奏保存、MCP 令牌轮换、
  本地只读工具实际调用、MCP 未授权 401/跨源 403、浏览器标签页上报与 URL 脱敏、
  语音功能路径启停（非降级）、设置十分类/主题分段/敏感截图开关、诊断五标签/打开时刷新/
  脱敏导出、真实按键（Ctrl+1/2/3、Ctrl+B、Ctrl+F、Shift+F1）、退出确认取消、暗色四工作区、
  最小尺寸四工作区、加密备份/恢复暂存与取消/错误密钥提示、清空取消与全部数据真实清空、
  关于窗口与首启向导重开；截图与报告见
  `artifacts/test-results/e2e/ui-20261212-195141/`。Windows 11 的 39 步基线可在
  `ui-20261212-125850` 复核。
