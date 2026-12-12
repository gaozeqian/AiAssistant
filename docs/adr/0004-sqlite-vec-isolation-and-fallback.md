# ADR-0004：sqlite-vec 接口隔离、版本元数据与加密兼容回退策略

- **状态**：已采纳 (Accepted)
- **最后更新**：2026-12-12
- **适用版本**：0.1 起
- **维护触发条件**：决策被取代或修订时新增 ADR，本文件结论不改
- **阶段**：S0 / S1

> **0.2.0 表名注记**：`event_vectors` → `event_embeddings`，`vector_index_meta` → `embedding_index_meta`，`vector_rebuild_state` → `embedding_rebuild_state`；隔离、回退与暂存重建策略不变。

## 背景

`sqlite-vec` 处于 pre-v1 阶段，且不同 RID（`win-x64`、`osx-arm64`、`linux-x64`）下动态加载原生扩展与 `SQLite3MC` 加密引擎符号表的兼容性存在不确定风险。

## 决策

1. 业务层只依赖 `IVectorIndex` 端口，不感知底层 SQL 表或扩展语法。
2. 数据库维护 `vector_index_meta(index_name, model_id, model_version, dimensions, backend, updated_at_utc)`；当模型或维度变化时显式触发重建索引。
3. 提供双后端自动探测与同接口回退：
   - **查询首选 `vec0`**：`vec_events(event_id, local_date, app_name, embedding float[N] distance_metric=cosine)`，KNN 在索引内完成，日期/应用过滤下推，避免“先取全局 TopK 再按日期过滤”的历史范围召回缺陷；
   - **`event_vectors` 是加密源/回退/重建源**：当 `vec0` 原生库缺失、索引不完整或查询失败时，回退到同一加密 SQLite 库内的 `event_vectors` BLOB + `TensorPrimitives.CosineSimilarity` SIMD，**绝不为了使用向量扩展而放弃数据库加密**；
   - **派生索引一致性**：`vec_events` 缺失/不完整时从 `event_vectors` 惰性回填；删除事件、按日删除、全量清理时显式清理 `vec_events`（虚拟表没有外键级联，不能依赖 `event_vectors` 的 `ON DELETE CASCADE`）。

## 2026-12 修订：查询路径与全文索引

- `vec0` 从“只写镜像”提升为“首选查询路径”；`event_vectors` 从“唯一检索源”变为“加密回退/重建源”。该修订不改变“加密优先、双后端回退”的结论。
- 实测（spike，SQLite3MC 加密库、Debug）：10,000 × 256 维下 `vec0` KNN 中位 19ms（Windows）/24ms（macOS），加密表 SIMD 回退 49ms/92ms；100,000 × 256 维全历史 p95 295.6ms，100,000 × 768 维 p95 757.2ms，FTS5 100k 0.1ms。延迟随维度变化，不再承诺固定 `<15ms`；生产目标按“维度 × 时间窗”设定（100k×256 ≤350ms，100k×768 ≤1s，300ms@768d 需 ANN/量化）。
- 全文检索新增 FTS5 `trigram` 外部内容表 `event_fts`（触发器维护）：查询 ≥3 字符走 FTS5；<3 字符或 FTS 无命中回退 `LIKE`（中文 2 字查询的已知限制）。
- 渲染层只依赖 `IVectorIndex.SearchAsync(..., VectorSearchFilter, ...)`；日期/应用过滤在索引入口下推，不再由 `HybridSearchService` 在全局 TopK 之后补过滤。
- 增量索引：`IEmbeddingBacklog.QueryUnindexedAsync` 按 newest-first 提供未索引事件，`EventIndexWorker` 单消费者回填；本机/内网 embedding 自动运行，公网 embedding 仍要求显式 `--rebuild-vectors`（等 N4 同意接线）。
- 重建分页：`IndexDateAsync`/`RebuildAllAsync` 用 keyset 分页（1000/页）去掉 10,000 条上限。
- 可恢复重建（2026-12 追加）：同一模型/维度下，`EventEmbeddingIndexer.RebuildAllAsync` 以 24 条/批 upsert，并把 `(last_occurred_at_utc, last_event_id)` 写入 `vector_rebuild_state`；中断后重跑从游标继续，不再长时间持有单个写事务。模型/维度变化仍走单事务原子重建（staging/model-version 设计留待后续）。

## 后果

- S1 门禁在不牺牲加密强度的前提下确保三平台 100% 可用与可备份恢复。
- 升级后首次检索可能触发 `vec_events` 回填；回填完成前走 SIMD 回退，结果正确但延迟较高。
