# 模型接口协议适配

模型配置的「API 协议」下拉框只提供通用协议：「自动识别」「Anthropic Messages」「OpenAI Chat Completions」「OpenAI Responses」「Gemini generateContent」。厂商专属原生适配（如 Kimi）不作为单独选项出现在下拉框里，而是在主界面选中模型后自动路由。

可直接填入完整地址：

| 地址 | 自动识别结果 |
| --- | --- |
| https://api.moonshot.cn/v1/chat/completions | OpenAI Chat Completions（选中 Kimi 模型时自动升级为 Kimi 原生路由） |
| https://api.moonshot.cn/anthropic | Anthropic Messages |
| https://aitokendance.com/gateway/v1beta/models/gemini-4-hydrogen:generateContent | Gemini |
| https://aitokendance.com/gateway/v1/chat/completions | Chat Completions |
| https://api.moonshot.cn/v1/responses | Responses（选中 Kimi 模型时自动升级为 Kimi 原生路由） |

## 中转站分层与后端模型路由表

整体架构类似大模型中转站（或 WorkBuddy）：

1. **对客户端只暴露标准协议**：本地桥接对 Claude CLI 只提供标准 Anthropic Messages（`/v1/messages`）；CLI 不感知上游厂商协议，也拿不到上游真实 Key（只用本地临时 token）。
2. **配置界面只提供通用协议**：「API 协议」下拉框固定为 5 个通用标准协议，永远不会出现 Kimi、GLM 等厂商选项。下拉框的选择代表档案的基础接口格式与兜底通道。
3. **上游真正走什么协议由后端路由表决定**：`ProtocolAdapters.ResolveRoute(configuredProtocol, url, model)` 在每次桥接请求时查**后端模型路由表**（`ProtocolAdapters.Routes`），**只按模型 ID 匹配**（兼容 `vendor/kimi-...` 前缀写法），不限制接口 URL 必须是官方域名——官方直连和第三方中转站 URL 一视同仁。

当前内置路由规则（按顺序匹配）：

| 规则 | 匹配条件（仅看模型 ID） | 后端原生上游协议 |
| --- | --- | --- |
| `kimi-native` | 模型 ID 为 `kimi-*`（兼容 `moonshotai/kimi-...` 等带前缀写法） | Kimi 原生 Responses（内部 ID `kimi-responses`，上游 POST 到 `/v1/responses`） |

因此，只要模型 ID 是 `kimi-k3.2-flash`（或任意 `kimi-*`），**无论填的是 Moonshot 官方地址还是第三方中转站 URL，也无论下拉框选的是 Responses、Chat Completions 还是自动识别**，后端都会自动匹配到 Kimi 原生 Responses 协议，并自动把端点路径归一为 `/responses`：
- 基础地址（如 `https://relay.example.com/v1` 或 `https://relay.example.com/gateway`）→ 补全为 `.../v1/responses` 或 `.../gateway/v1/responses`。
- 已是 `.../responses` 结尾 → 原样使用。
- 填了 `.../chat/completions` → 同路径改写为 `.../responses`。

前提：第三方中转站本身支持 Responses 接口（`/v1/responses`）。若某个中转站只支持 Chat 或 Anthropic 格式，可在下拉框选 Gemini 等对应协议（Gemini 不会被模型路由覆盖），或对纯 Anthropic 中转地址使用下述例外。

例外与兜底（不会被模型路由覆盖）：

- **显式 Anthropic 端点**：所选为 Anthropic 或自动识别，且路径指向 `/anthropic` 或 `/messages` 时，保持 Anthropic 原生通道（直连中转站的 Anthropic 兼容接口，不转去 Responses）。
- **Gemini 与自定义适配器**：`gemini` 及外部注册的自定义协议 ID 直接按原协议执行（若要让 Gemini 下拉框也强制按模型 ID 路由，可在 `ResolveRoute` 首行白名单中放开 `ModelProtocol.Gemini`）。
- **未命中模型路由规则的模型**：完全按档案配置的通用协议走（走官方或第三方中转 URL 均如此）。
- **内部协议 ID 与变量**：`kimi`、`kimi-responses` 只是内部适配器 ID，不进下拉框。`CliEnvironment()` 命中模型路由时设置 `CLAUDEUI_API_PROTOCOL`（用于启动桥）和 `CLAUDEUI_CONFIGURED_PROTOCOL`（原始通用协议，供桥内每次请求重新按模型匹配路由）；桥启动后把这两个变量从传给 CLI 的环境中移除。

## Kimi Responses 原生适配规则（内部路由 kimi-responses，src/KimiResponsesProtocolAdapter.cs）

上游固定走 Responses 端点（`POST /v1/responses`）。地址填 `.../v1/responses` 原样保留，填 `.../v1` 基础地址补全为 `.../v1/responses`，填了 `.../v1/chat/completions` 也会由后端归一到同根的 `.../v1/responses`。以下规则均经真实 `kimi-k3.2-flash` 接口验证：

- **思考强度**：`output_config.effort` 映射为 Responses 的 `reasoning: { "effort": ... }`（Moonshot Responses 忽略顶层 `reasoning_effort`）；档位规则与 Chat 一致（`k3.2-flash` 五档，`k3` / `k3.1-pro` 三档就近映射），默认不发送 `reasoning`。
- **思考与多轮回放**：Responses 返回的 `reasoning` 项（`summary` 中的 `summary_text`）转为 Anthropic `thinking` 块（流式事件为 `response.reasoning_summary_text.delta`）；下一轮把历史 `thinking` 块还原为 `{"type":"reasoning","summary":[{"type":"summary_text","text":...}]}` 放回 `input`，配合标准 `function_call` / `function_call_output` 项完成多轮工具循环（实测 HTTP 200 且模型准确读取工具结果）。
- **固定参数与 tool_choice 限制**：不发送 `temperature`、`top_p`、`top_k`、`cache_control`，`max_tokens` 映射为 `max_output_tokens`（下限 16000），`store: false`。Moonshot Responses 不支持 `tool_choice` 为 `"required"`、`"none"` 或指定工具对象（会报 400），因此统一使用 `"auto"`。
- **工具定义**：使用 Responses 扁平格式 `{"type":"function","name":...,"description":...,"parameters":...,"strict":false}`；无 `input_schema` 的服务端工具自动跳过。
- **缓存与计费**：发送 `prompt_cache_options`（5m / 1h）；用量读取 `usage.input_tokens_details.cached_tokens` 与 `cache_write_tokens`，拆分为 `cache_read_input_tokens`、`cache_creation_input_tokens` 和未缓存 `input_tokens`，`output_tokens` 取 `output_tokens`（已含 `reasoning_tokens`）。
- **原生流式**：请求 `stream: true`，将上游 `response.created`、`response.output_item.added`、`response.reasoning_summary_text.delta`、`response.output_text.delta`、`response.function_call_arguments.delta`、`response.output_item.done`、`response.completed` 实时翻译为 Anthropic SSE 并 chunked 推给 CLI。

## Kimi Chat 原生适配规则（内部路由 kimi）

走 Moonshot 原生 Chat Completions 接口（`POST <base>/chat/completions`）。已实现的原生规则均经真实 `kimi-k3.2-flash` 接口验证：

- **思考强度**：读取 CLI `--effort` 传来的 `output_config.effort`，映射为顶层 `reasoning_effort`。`kimi-k3.2-flash` 支持 `low` / `medium` / `high` / `xhigh` / `max` 五档原样透传；`kimi-k3` 与 `kimi-k3.1-pro` 只支持 `low`/`high`/`max` 三档，`medium` 就近映射 `high`、`xhigh` 映射 `max`。选「默认」不传该字段（服务端默认 `max`）。绝不传 K3 不支持的 `thinking` 字段。
- **保留式思考（Preserved Thinking）**：Kimi 返回的 `reasoning_content` 转为 Anthropic `thinking` 块（含 `thinking_delta` 与 `signature_delta`）推给 CLI；下一轮从请求历史中的 `thinking` 块还原为 assistant 消息上的 `reasoning_content` 回传给 Kimi。
- **固定参数清洗**：K3 的 `temperature` 固定 1.0、`top_p` 固定 0.95（传其他值会 HTTP 400），适配器一律不发送这两个字段及 `top_k`、`cache_control` 断点。
- **工具调用**：`tool_choice` 中 `auto`/`none` 原样映射，`any` 和指定具体工具的 `tool` 映射为 `required`（Kimi 思考模式开启时不允许指定单工具，否则 HTTP 400）。多工具结果按 OpenAI 规范紧接在 assistant `tool_calls` 之后发送（`role: "tool"`），用户其余文本/图片在其后发送。服务端专用工具（无 `input_schema`）自动跳过。
- **上下文缓存与计费**：传 `prompt_cache_options: { "mode": "implicit", "ttl": "5m" }`（若请求包含 `cache_control.ttl="1h"` 则使用 `1h`）。用量按原生公式拆分：`cache_read_input_tokens = cached_tokens`、`cache_creation_input_tokens = cache_write_tokens`、`input_tokens = prompt_tokens - cached_tokens - cache_write_tokens`（三者不重复计费），`output_tokens = completion_tokens`（已含推理 token）。
- **Partial 预填充**：消息末尾为无 `tool_calls` 的 assistant 文本时自动加 `"partial": true`（未加 partial 时 Kimi 会返回空正文）。
- **原生流式**：桥接直接向上游请求 `stream: true` + `stream_options.include_usage: true`，逐行解析上游 SSE 并实时以 HTTP chunked 编码推送给 CLI（思考增量、正文增量、工具参数 `input_json_delta` 分片边到边发，不等完整回复生成完）。
- **错误透传**：上游 4xx/5xx 时透传 HTTP 状态码与结构化 `error.message`（例如 400 参数错误详情或 429 限流提示），不泄露原始报文非结构化字段或凭据。

## 扩展其他模型/厂商的原生协议

协议转换由适配器插件架构驱动（`src/ProtocolAdapters.cs` 定义接口与注册表）：

1. 新建一个类实现 `IProtocolAdapter`：`Id`（协议标识，如 `"glm"`）、`SupportsStreaming`、`Endpoint(url, model)`、`BuildRequest(source, model, stream)`（Anthropic → 上游请求）、`BuildResponse(source, model)`（非流式上游响应 → Anthropic message）、`CreateStreamTranslator(model)`。
2. 若支持上游原生流式（`SupportsStreaming = true`），实现 `IProtocolStreamTranslator`（`FeedLine` 把上游 SSE 行实时翻译成 Anthropic SSE 文本，`Finish` 收尾补齐 `message_delta`/`message_stop`）；不支持原生流式时置 `false`，桥接会自动走非流式请求并用 `ModelProtocol.Events` 包装。
3. 通过 `ModelProtocol.RegisterAdapter(new YourAdapter())` 注册适配器，再通过 `ProtocolAdapters.RegisterRoute("规则名", modelMatcher, adapter.Id)` 把它挂到后端模型路由表。不要把厂商专属协议加入下拉框（`ModelProtocol.Values` / `Labels` 只保留通用协议）。`modelMatcher` 只需按模型 ID 匹配（例如 `m => m.Contains("glm-4")`），不判断域名，这样官方地址和第三方中转地址都能生效；同名规则重复注册会覆盖旧规则，`UnregisterRoute` 可移除。若新模型的原生协议不是 Responses 路径结构，在适配器的 `Endpoint(url, model)` 里处理该 URL 的路径拼接即可（基础地址补全路径、完整端点原样保留）。

参考实现：`src/KimiProtocolAdapter.cs`（Chat Completions 家族原生适配）、`src/KimiResponsesProtocolAdapter.cs`（Responses 家族原生适配）、`src/ProtocolAdapters.cs` 中的 `LegacyProtocolAdapter`（包装原非流式 OpenAI Chat / Responses / Gemini 逻辑）。

## 旧协议说明

填写显示名称、模型 ID、接口地址、认证和凭据后，可使用「测试连接」。Gemini URL 中的模型段会按表单中的模型 ID 更新。只填 https://aitokendance.com/gateway 等基础地址时，应手动选择协议；自动识别对没有接口路径的地址使用 Anthropic。

OpenAI 通常选择 Bearer Token。Gemini 官方 API Key 选择 API Key（发送 x-goog-api-key）；第三方网关按其认证要求选择。凭据仍由 Windows 当前账户加密保存。不支持通过 URL 查询参数传密钥。

已有未声明协议的配置沿用原来的 Anthropic 路由（包含旧 TokenDance 地址修正规则），避免升级后静默切换协议。需要切换协议的旧配置可在界面中显式选择并保存。

## 实现（旧非流式转换协议）

ModelProfile.ApiProtocol 持久化界面选择的通用协议。ModelProfile.CliEnvironment() 与 ModelProtocolBridge 均通过 ProtocolAdapters.ResolveRoute 按请求模型解析实际路由；ModelProtocol 负责地址解析、请求与响应转换；ModelProtocolBridge 在每次 CliRunner 执行期间创建独立的 IPv4 回环监听，结束或取消时关闭。未命中原生模型路由的 Anthropic 配置直接使用 Claude CLI。

转换包括系统提示、对话历史、本地图片、工具定义、工具调用和结果、停止原因、输入/输出及缓存 token 用量；Gemini 函数调用的 thoughtSignature 随工具 ID 编码保存并在后续调用时恢复。CLI 只获得本地随机令牌，上游密钥保留在主进程；不跟随上游重定向。请求统计仍使用用户配置的上游地址。

转换协议当前向上游发送非流式请求，收到完整结果后转为 Anthropic JSON/SSE 返回 CLI，因此回复会在完整生成后显示。该 SSE 是兼容封装，并非上游逐字流式传输。未知的消息内容类型、服务端专用工具会明确报错；本地 token 计数接口未实现，不会将估算当作实际用量。其他厂商专用参数、跨协议的原生推理上下文和服务端会话状态不作无损迁移保证。

新增协议时在 ModelProtocol.Values / Labels 注册，并补充 Resolve、Endpoint、Request、Response 的转换及协议测试。

## 验证

运行 tools/Test-ModelProtocols.ps1：使用本地模拟上游与真实子进程，验证地址检测与拼接、配置序列化、文本/图片/工具转换、Gemini 签名回放、缓存用量、应用 SSE 解析、Bearer/API Key、CLI 凭据隔离、429 错误与取消监听，以及 Kimi 原生参数映射、Preserved Thinking 回放、缓存读写用量拆分、chunked 真流式桥接和自定义适配器注册。

可选实网验证（使用 `Data/state.json` 中已保存的 Kimi 配置调用真实 Moonshot 接口，产生少量 token 消耗）：`tools/Test-ModelProtocols.ps1 -LiveKimi`。审计真实 CLI `--effort` 请求转换：`tools/Test-ModelProtocols.ps1 -AuditEffort`。

运行 Build.ps1 -Smoke：验证现有应用回归测试。以上测试不连接用户的第三方网关；实际模型可用性、权限与额度请使用界面的「测试连接」验证。

协议参考：
- [OpenAI Chat](https://developers.openai.com/api/reference/resources/chat)
- [OpenAI Responses](https://developers.openai.com/api/reference/resources/responses/methods/create)
- [Gemini generateContent](https://aistudio.google.com/api-reference/generate-content)
