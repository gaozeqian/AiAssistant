# 桌面 UI 指南

> **状态**：living ｜ **最后更新**：2026-12-12 ｜ **适用版本**：0.2.x ｜ **维护触发条件**：信息架构、导航、设计令牌、快捷键或设置语义变化时

本文件是桌面端界面结构、交互惯例与评审清单的唯一事实源。视觉令牌的实际值以 [DesignTokens.cs](../../src/AiAssistant.Desktop/DesignTokens.cs) 为准，窗口与页面入口见 [MainWindow.axaml](../../src/AiAssistant.Desktop/Views/MainWindow.axaml)、[SettingsWindow.axaml](../../src/AiAssistant.Desktop/Views/SettingsWindow.axaml) 与 [DiagnosticsWindow.axaml](../../src/AiAssistant.Desktop/Views/DiagnosticsWindow.axaml)。

## 1. 信息架构

- 主窗口只承载日常工作面：时间线、检索与问答、日报与周报、会议。
- 所有配置进入独立、非模态、单实例的设置窗口，按十类组织：常规与外观、采集、隐私与证据、语音、日报与模板、模型与端点、「项目、归因与分类」、日历、本地 MCP、数据与存储。
- 诊断是排障窗口，不放设置；入口在主菜单、托盘、状态栏失败任务与关于窗口。
- 状态栏常驻采集状态/暂停、数据边界、语音状态、失败任务、未配置模型与版本；页面内不再重复这些全局状态。
- 一次性提示（托盘说明、首启未完成）作为内容区顶部横幅，不占导航或顶栏。

## 2. 桌面惯例

- 保留系统原生标题栏；不自绘窗口边框。
- 主窗口 1240×800，最小 860×660；侧栏 232px，窗口宽度低于 1040px 自动收成 64px，`Ctrl+B` / `⌘B` 可手动切换。
- 关闭主窗口默认隐藏到托盘并继续采集；无托盘环境关闭即退出；退出走确认对话框。
- 设置/诊断窗口记住位置、尺寸、最大化、最后分类/标签；多显示器拔插后越界位置回到主屏。
- 主从页面使用可拖动分隔条；列表宽度按工作区写入 `ui-state.json`，窄窗口夹取到 300。
- 空态必须说明“缺什么”并给出下一步（刷新、检索、生成或配置模型），使用共享 `EmptyState`。

## 3. 快捷键

快捷键的唯一数据源是 [ShellShortcutRegistry.cs](../../src/AiAssistant.Desktop/Services/ShellShortcutRegistry.cs)。macOS 使用 `Meta`（显示为 `⌘`），其他平台使用 `Control`（显示为 `Ctrl+`）。

| 操作 | Windows/Linux | macOS |
|---|---|---|
| 四个工作区 | `Ctrl+1..4` | `⌘1..4` |
| 检索并聚焦输入框 | `Ctrl+F` | `⌘F` |
| 设置 | `Ctrl+,` | `⌘,` |
| 刷新当前工作区 | `F5` | `F5` |
| 收起/展开侧栏 | `Ctrl+B` | `⌘B` |
| 隐藏窗口 | `Ctrl+W` | `⌘W` |
| 退出 | `Ctrl+Q` | `⌘Q` |
| 快捷键帮助 | `F1` | `F1` |
| 诊断 | `Shift+F1` | `Shift+F1` |

菜单、托盘、F1 帮助与侧栏提示都从这份注册表生成；新增快捷键必须同时更新 F1 帮助与测试。

## 4. 设计令牌与组件

- 字号：正文 13px、说明 12px、标签 14px、标题 16px、页面标题 22px、文档 26px；禁止在页面写裸 `FontSize`。
- 间距与圆角只引用 `DesignTokens` 的资源键；页面内距 24，卡片内距 20，密集卡片 16。
- 图标使用 `Styles/Icons.axaml` 的 StreamGeometry，不引入第三方图标包；所有图标按钮必须有 `AutomationProperties.Name`。
- 共享组件：`PageHeader`（标题/副标题/动作）、`EmptyState`（标题/说明/动作）、`Banner`（信息/成功/警告/危险）、`DialogWindow`（确认）、`PromptDialogWindow`（文本/密钥/精确确认词）。
- 设置分类卡片统一 `Classes="pageCard"`；状态栏使用 `statusBar` 与 `statusItem`；不要新增一次性颜色或字号类。

## 5. 设置应用语义

| 语义 | 行为 |
|---|---|
| 立即生效 | 主题、暂停/恢复、证据通道开关等；切换后立即可见 |
| 显式保存 | 黑名单、采集节奏、识别引擎、日报自动生成、模型、日历、MCP 端口、保留策略、应用分类覆盖；分类维护 `HasUnsavedChanges` |
| 重启后生效 | 模型、语音引擎、MCP 端口、采集白名单；分类标题显示“部分设置重启后生效”，只有实际变更需要重启时才弹确认 |

- 切换分类或关闭设置窗口时，若有未保存修改，依次询问“保存？”与“放弃修改？”；取消则留在原分类。
- 保存失败或保存后仍脏时不得离开分类，也不得提示重启。
- 保存重启项后只弹“立即重启 / 稍后”，不自动重启。
- 关闭窗口时遍历所有脏分类；标题显示 `设置 •`。退出应用时若设置仍脏，退出确认文案明确提示会丢弃。
- 同一设置只出现一处；模型、MCP、项目、日历、日报默认值与「项目、归因与分类」中的应用分类覆盖分别只在对应分类出现。

## 6. 破坏性操作

- 时间线删除/合并/排除使用一次确认对话框；删除与合并保留本地撤销。
- 数据页删除日期使用确认对话框；清空全部必须输入「删除全部」。
- 备份先选择文件，再在模态中保存密钥并勾选“已保存”，最后导出；恢复输入密钥、确认覆盖、完成后询问立即重启或稍后。
- 不在主窗口使用行内二次点击确认；没有 `IDialogService` 的无窗口宿主只保留降级路径供测试。

## 7. 无障碍与键盘

- 方向键在列表中移动选择；时间线 `Enter` 进入右侧详情；`Ctrl+F` 聚焦检索输入框。
- 所有可交互控件必须有可读的无障碍名称；动态错误/状态使用 `LiveSetting`（常规 Polite，失败 Assertive）。
- 保留系统高对比度色板与“减少动效”令牌；`:focus-visible` 使用共享焦点环（`FocusRingBrush` / `FocusRingThickness`），不覆盖平台键盘习惯。
- 200% 文字缩放需人工复核；长路径/长标题使用 `TextWrapping`，单行场景才用 `TextTrimming`。

## 8. 测试与评审清单

提交前至少运行：

```bash
dotnet build AiAssistant.sln -c Release --warnaserror
dotnet format AiAssistant.sln --verify-no-changes
dotnet test --solution AiAssistant.sln -c Release
bash tools/audit-conventions.sh
python3 -B build/sbom/generate-sbom.py --verify --check-manifest
```

评审时逐项确认：

- 860×660 与 1240×800 下四个工作区无横向溢出；设置窗口 700×540 可用。
- 浅色、深色、高对比度与减少动效下可读；焦点环可见。
- 所有破坏性操作走对话框；空态都有下一步动作。
- 设置分类可搜索，脏状态与重启提示可复现。
- 窗口位置/尺寸/最后工作区/分类/标签/分隔条/侧栏状态可恢复。
- 菜单、托盘、快捷键与 F1 帮助一致。
- 没有硬编码 `artifacts`、`DateTime.Now`、环境变量字面量或静默空 `catch`。

## 9. 相关文档

- [架构总览](../architecture/overview.md)
- [测试与基准](testing-and-benchmarks.md)
- [配置参考](../reference/configuration.md)
- [环境变量](../reference/environment-variables.md)
- [安全与隐私](../release/security-and-privacy.md)
