# 本机模型配置与语音模型安装

> **状态**：living ｜ **最后更新**：2026-12-12 ｜ **适用版本**：0.2.x ｜ **维护触发条件**：默认模型、端点策略、语音模型安装或 UI 联调方式变化时

应用安装后不带任何模型配置：第一次需要在「设置 → 模型与端点」里选定来源、填写接口地址与模型名（见第 5 节），或显式用环境变量配置。未配置时对话、检索与日报只降级，不会自动套用某个「默认模型」，也不会预填本机 Ollama 之类的地址。填写本机运行时（例如 `http://127.0.0.1:11434`）则只与本机通信，不向云端发送数据。所有端点统一走 **OpenAI 兼容协议**（`/v1/chat/completions`、`/v1/embeddings`、`/v1/models`）：Ollama、LM Studio、vLLM 与云厂商只差地址、模型名和密钥，没有 provider 开关。配置键权威清单见 [配置参考](../reference/configuration.md)。

## 1. 对话 / 向量模型

Ollama 自带 OpenAI 兼容端点，运行时不用额外适配：

```bash
ollama list
curl http://127.0.0.1:11434/v1/models
```

| 用途 | 参考模型名 |
|---|---|
| 对话（问答、日报摘要） | `gemma4:12b` |
| 向量（检索 embed） | `embeddinggemma-2:740m`（768 维） |

上表只是参考，不是内置默认值：未显式配置时应用不会套用任何模型名。使用其它模型时在设置页填写，或用环境变量指定：

```bash
export AIASSISTANT_CHAT_MODEL=gemma4:12b-mlx
export AIASSISTANT_EMBEDDING_MODEL=embeddinggemma-2:740m
```

验证：

```bash
dotnet run --project src/AiAssistant.Host/AiAssistant.Host.csproj -- --probe-model
dotnet run --project src/AiAssistant.Host/AiAssistant.Host.csproj -- --benchmark-model
```

- 更换 embedding 模型或文档格式后执行 `--rebuild-vectors`；采集后直接问答会自动补建索引。
- 推理型模型在关闭思考时向本机与内网端点发送 `reasoning_effort: "none"`，避免耗尽输出预算；可在「设置 → 模型与端点」开启思考并选择强度（`low`/`medium`/`high`），或设置 `AIASSISTANT_MODEL_THINK` / `AIASSISTANT_MODEL_THINKING_LEVEL`。公网端点仅在显式开启思考时发送该字段，避免不支持它的厂商返回 HTTP 400。
- loopback 端点显式绕过系统代理，避免公司代理导致本机模型调用失败。

## 2. 语音模型安装

语音模型（sherpa-onnx）不进入 Git。把下载好的资产安装到应用数据目录：

```bash
bash tools/install-voice-models.sh
# 或指定目录
bash tools/install-voice-models.sh /path/to/data-directory
```

默认数据目录按 OS 解析：

- macOS：`~/Library/Application Support/AiAssistant`
- Linux：`${XDG_DATA_HOME:-$HOME/.local/share}/AiAssistant`

安装后布局 `<数据目录>/models/sherpa/`：

```text
kws/  encoder.onnx decoder.onnx joiner.onnx tokens.txt keywords.txt
model.int8.onnx  tokens.txt  silero_vad.onnx
tts/  model.onnx tokens.txt lexicon.txt *.fst dict/
```

`keywords.txt` 每行一个唤醒词，例如 `n ǐ h ǎo sh í g uāng @你好时光`。安装后无需设置 `AIASSISTANT_SHERPA_MODEL_DIR`；也可显式指向外部模型根目录。

> 会议转录（`AIASSISTANT_MEETING_TRANSCRIPTION=true`）复用同一套 Silero VAD 与 Paraformer ASR 资产：VAD 负责切段，ASR 逐段转录，文本脱敏后写入加密事件库，音频本身不落盘。资产缺失时服务启动但不产生事件，`MeetingTranscriptionService.Capability` 会报出缺哪一项。

## 3. 随包模型

安装包携带 `artifacts/cache/models/bundle`（KWS、Paraformer ASR、MeloTTS TTS、Silero VAD、RapidOCR），应用解析顺序：

1. `AIASSISTANT_SHERPA_MODEL_DIR`（语音）/ `AIASSISTANT_RAPIDOCR_MODEL_DIR`（OCR）
2. `<数据目录>/models/sherpa`、`<数据目录>/models/rapidocr`
3. `<应用目录>/models/sherpa`、`<应用目录>/models/rapidocr`

| 平台 | 随包位置 |
|---|---|
| Windows zip/MSI | `<安装目录>\models\{sherpa,rapidocr}` |
| macOS `.app` | `AiAssistant.app/Contents/MacOS/models/{sherpa,rapidocr}` |
| Linux deb/tar | `/usr/lib/aiassistant/models/{sherpa,rapidocr}` |

外部仍需准备对话/Embedding 模型（Ollama 或内网/公网端点）。随包资产来源与许可证见 [合规](../release/compliance.md)。

## 4. OCR 模型（图像文字识别兜底）

无障碍文本为空时，Windows 与 Linux 会尝试本地 RapidOCR（PP-OCRv4）。安装包默认携带该资产，诊断窗口「OCR」应显示为可用；如需替换或源码运行时手动安装，放到下列任一目录：

1. `AIASSISTANT_RAPIDOCR_MODEL_DIR`
2. `<数据目录>/models/rapidocr`
3. `<应用目录>/models/rapidocr`

```text
ch_PP-OCRv4_det_infer.onnx
ch_PP-OCRv4_rec_infer.onnx
ppocr_keys_v1.txt
```

资产缺失时诊断窗口显示为降级并给出安装提示，安装后点「重新检查」即可变为可用。`bash build/models/fetch-bundle.sh` 会下载并校验上述文件，`stage-bundle.sh` 将其汇总进安装包。

## 5. 从 UI 配置模型

「设置 → 模型与端点」只需要配置对话端点；向量端点可选。地址指向任意 OpenAI 兼容运行时即可（Ollama、LM Studio、vLLM 或云厂商）。

- **快速预设**：Ollama、LM Studio、vLLM、OpenAI 兼容 API、企业内网。预设只填来源与常用地址，模型名始终为空，不会假装某个模型已经安装。
- **首启向导**复用同一模型表单：首启里的「保存模型」只写入配置，完成向导后重启应用才生效；也可以在向导中跳过，稍后回到「设置 → 模型与端点」保存并选择立即重启。
- **对话端点必填**：模型来源（本机/内网/公网）、模型名、Base URL、接口密钥、思考开关与强度。
- **向量端点可选**：关闭时检索改用关键词，日报与问答不受影响；开启时默认「使用对话端点的地址与密钥」，也可以切换为独立端点。对话与向量同档位但地址不同时，仍分别保存。
- **测试连接**：保存前可发送一个最小对话请求（配置向量时再发一个最小 embedding 请求），返回中文结果；`/v1/models` 不可用不会误判为失败。公网端点必须先授予本次运行同意，否则测试不会发出请求。
- 本机端点必须 loopback；内网/公网允许远程地址，失败不会自动回落到本机。
- 接口密钥写入加密库（名称固定为 `chat-endpoint-key` / `embedding-endpoint-key`），`models.json` 只保存 `apiKeySecret` 引用；勾选「清除已保存密钥」可删除。向量与对话共用端点且未单独填密钥时，复用对话密钥。
- 保存写入 `<数据目录>/models.json`（schema 3），只保留当前在用的对话端点；向量关闭时不写 `embedding` 文档。保存后提示「立即重启 / 稍后」；选择立即重启时新进程会显示主窗口而不是停在托盘。
- 也可用 `--import-model-secret <名称>` 预先写入密钥，再在 `apiKeySecret` 中引用该名称。
- 企业 CA、客户端证书、代理与超时目前只在 `models.json` 中配置；界面不暴露这些字段，需要时按 [配置参考](../reference/configuration.md) 的 schema 编辑文件。
- 端点能力（对话/流式/向量/结构化/工具）在应用启动后由后台探测，结果缓存 24 小时；「设置 → 模型与端点」的模型状态区先显示缓存，探测进行中显示「正在探测端点能力…」并在完成后自动刷新。冷启动的本机模型每次探测要几秒，因此界面不会等待探测。

## 6. Linux 桌面图标与托盘

```bash
bash tools/install-desktop-entry.sh artifacts/publish/linux-x64/aiassistant
```

- Wayland `app_id=aiassistant`；X11 `StartupWMClass=aiassistant`。
- 无托盘环境关闭窗口即退出；有托盘时关闭仅隐藏，再次启动通过 `<数据目录>/instance.sock` 唤回窗口。

## 7. macOS 真实 UI 联调

`tools/ui-e2e/ollama-flow.swift` 在真实 `.app` 上驱动语音 → 检索 → 问答 → 日报：

```bash
open -n artifacts/staging/osx-arm64-app/AiAssistant.app --args --show-window
swift tools/ui-e2e/ollama-flow.swift
```

宿主进程需授予辅助功能与屏幕录制权限。进程内自驱动可用 `tools/AiAssistant.Diagnostics.Host --ui-e2e`，截图与报告写入 `artifacts/test-results/e2e/`。
