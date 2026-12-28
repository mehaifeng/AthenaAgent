# ModelMetadataBuilder

离线生成 Athena 内置模型元数据目录 [`Assets/ModelMetadata/model-catalog.json`](../../Assets/ModelMetadata/model-catalog.json) 的开发期工具（不随应用打包发布）。

## 数据来源与合并策略

1. **主数据源**：`https://models.dev/api.json`
   - 经规范归并去重（一等原厂 > 聚合镜像），裁剪噪音变体，保留核心能力字段、上下文/输出上限、模态、`temperature` 支持度及结构化 `reasoning_options`（`effort` / `toggle` / `budget_tokens`）。
2. **可选白名单补洞源**（默认开启，可加 `--no-openrouter` 跳过）：`https://openrouter.ai/api/v1/models?output_modalities=text`
   - 仅补充 `models.dev` 缺失字段：`default_effort`、`mandatory`、`responses` 协议支持、别名（OpenRouter ID / HuggingFace ID），并在原厂与 OpenRouter 存在真实差异时提取紧凑的 `providerVariants["openrouter"]`（绝不覆盖原厂字段）。
3. **本地人工覆盖**：[`overrides.json`](overrides.json)
   - `exclude`：屏蔽特定规范模型 ID。
   - `patches`：按规范模型 ID 做字段级修正或补全（支持 `addAliases`、`contextLength`、`maxOutputTokens`、`capabilities`、`reasoning`、`providerVariants` 等，建议填写 `note` 与 `verifiedAt` 说明实测依据）。
   - `add`：新增上游尚未收录的模型。

## 常用命令（发版前按需运行）

```bash
# 从上游拉取并重新生成内置目录（打印变更摘要并自动跑校验与匹配冒烟）
dotnet run --project Tools/ModelMetadataBuilder -- \
  --output Assets/ModelMetadata/model-catalog.json

# 仅使用 models.dev + 本地 overrides（不访问 OpenRouter）
dotnet run --project Tools/ModelMetadataBuilder -- --no-openrouter

# 离线调试合并规则（复用 /var/tmp 缓存）
dotnet run --project Tools/ModelMetadataBuilder -- \
  --cache-dir /var/tmp/athena-meta-cache

# 仅校验当前仓库里的内置目录完整性与哈希（不联网）
dotnet run --project Tools/ModelMetadataBuilder -- --check
```
