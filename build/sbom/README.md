# build/sbom — CycloneDX SBOM 与许可证校验

> **状态**：living ｜ **最后更新**：2026-11-30 ｜ **适用版本**：0.1.x ｜ **维护触发条件**：依赖清单、许可证白名单或许可证政策变化时

从 `Directory.Packages.props` 与 NuGet 资产生成 CycloneDX 1.6 SBOM，并校验许可证白名单与依赖清单一致性。

| 脚本 | 用途 |
|---|---|
| `generate-sbom.py` | `--verify` 校验、`--check-manifest` 比对 CPM 与合规文档、默认生成 SBOM |

约定：

- 输出写 `artifacts/dist/<VersionPrefix>/AiAssistant-<version>-sbom.cdx.json`。
- 白名单为 MIT / Apache-2.0 / BSD-2 / BSD-3 / MS-PL；新增许可证需先改 `docs/release/compliance.md` 与本脚本的 `ALLOWED_LICENSES`。
- `--check-manifest` 只做 CPM → compliance 的单向校验；删除依赖时需手工同步合规文档（审计 O-10 记录了这一缺口）。
