# 浏览器标签页采集扩展（P1-5）

把当前标签页的**标题**与**去掉查询串/锚点的 URL** 报告给本机 AiAssistant，补上“浏览器里看了什么”
这一块只靠截屏与窗口标题无法可靠覆盖的证据。

## 采集范围（有意做窄）

| 项 | 处理 |
|---|---|
| URL | 只保留 `scheme://host[:port]/path`；查询串、锚点、`user:pass@` 一律丢弃 |
| 标题 | 上报前做一次本地脱敏（邮箱、手机号、证件号等），并截断到 300 字符 |
| 无痕窗口 | 扩展不上报；服务端再次拒绝 `incognito=true` |
| 页面正文 / 截图 / Cookie | **不采集** |
| 空闲 | 键鼠空闲超过 60 秒不上报 |
| 频率 | 同一标签页 3 秒内只上报一次；服务端另有 30 秒去重窗口 |

## 安装

1. 在 AiAssistant「设置 → 本地 MCP」中开启本地端点（默认关闭），在「本地 MCP 访问令牌」处点击「显示令牌」复制 Bearer 令牌。
2. Chrome / Edge 打开 `chrome://extensions`，开启「开发者模式」，选择「加载已解压的扩展程序」，
   指向本目录 `tools/browser-extension`。
3. 打开扩展选项页，填入令牌与端口（默认 `47831`），勾选「启用标签页采集」，点击「发送测试」。
   看到「连接成功」即说明链路打通。

> 扩展只申请 `tabs`、`storage`、`idle` 与 `http://127.0.0.1/*`，没有任何外网权限。

## 关闭采集

- 扩展选项页取消「启用标签页采集」；或
- 在 AiAssistant 中关闭本地端点；或
- 设置环境变量 `AIASSISTANT_BROWSER_TAB_INGEST=false` 后重启应用。

## 数据落点

写入加密事件库，`SourceKind=BrowserTab`，元数据包含 `browser.url`、`browser.host`、`browser.path`、
`browser.audible` 与 `capture.trigger=browser-tab`。日报、检索与证据问答会自动把它当作普通活动事件使用。

## 已知限制

- 目前只在 Chromium 内核浏览器（Chrome / Edge / Brave / Arc 等）验证；Firefox 的 MV3 命名空间差异未适配。
- 服务端按 `Host` 头必须是 `127.0.0.1:<port>` 校验，因此扩展必须使用 `127.0.0.1` 而不是 `localhost` 访问。
- 端口被占用时 AiAssistant 会回退到随机端口，此时需在扩展里同步修改端口。
