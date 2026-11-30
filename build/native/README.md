# build/native — macOS Swift Helper

> **状态**：living ｜ **最后更新**：2026-11-30 ｜ **适用版本**：0.1.x ｜ **维护触发条件**：Swift 源码、Package.swift 或签名配置变化时

构建并签名 `native/AiAssistant.MacHelper`，产出宿主进程调用的 helper 可执行文件。

| 脚本 | 用途 |
|---|---|
| `mac-helper.sh` | `swift build` + 可选签名；支持 `build` / `clean` / `--help` |

约定：

- 中间产物写 `artifacts/obj/native/`，最终二进制写 `artifacts/bin/native/`。
- 仅在 macOS 上可运行；Windows/Linux 上脚本以退出码 2 拒绝执行。
- IPC 契约（协议版本、方法名、错误码）与 `src/AiAssistant.Platform.macOS/Ipc/MacHelperProtocol.cs` 必须保持一致，改动时两侧同步。
