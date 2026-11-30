# build/models — 语音与 OCR 模型资产

> **状态**：living ｜ **最后更新**：2026-11-30 ｜ **适用版本**：0.1.x ｜ **维护触发条件**：模型清单、下载源或校验和变化时

把随包分发的模型资产下载并整理成安装包可直接拷贝的目录结构。

| 脚本 | 用途 |
|---|---|
| `fetch-bundle.sh` | 按清单下载模型到 `artifacts/cache/models`，带 SHA256 校验与重试 |
| `stage-bundle.sh` | 把下载结果整理成 `artifacts/cache/models/bundle`（`sherpa/`、`rapidocr/`），并清理旧目录 |

约定：

- 产物只写 `artifacts/`，不落源码树。
- 两个脚本的 `DRY_RUN=0` 是有意的例外：它们只操作可重建的下载缓存，删除后重跑即可恢复，不属于「破坏性操作」。
- 校验和清单见 `docs/release/compliance.md` 与 `THIRD-PARTY-NOTICES.md`。
