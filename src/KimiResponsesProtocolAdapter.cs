using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace ClaudeUI
{
    // Kimi native OpenAI Responses API adapter (POST /v1/responses).
    // Used when the user selects the OpenAI Responses protocol for a Kimi model on Moonshot:
    // the upstream endpoint stays /v1/responses (never rewritten to Chat Completions).
    // Verified live against https://api.moonshot.cn/v1/responses with kimi-k3.2-flash:
    // - Effort: "reasoning": { "effort": ... } (top-level reasoning_effort is ignored by Moonshot Responses).
    // - Reasoning items: returned as {"type":"reasoning","id":"rs_...","summary":[{"type":"summary_text","text":...}]}.
    //   Replaying {"type":"reasoning","summary":[{"type":"summary_text","text":...}]} (without id) is accepted (200).
    // - Tool items: flat tools {type:"function",name,description,parameters,strict:false}; output items carry
    //   function_call (call_id, name, arguments JSON string) and input accepts function_call_output (call_id, output string).
    // - tool_choice: Moonshot Responses rejects "required", "none" and specified tool objects under thinking (400) -> "auto".
    // - Fixed sampling: never send temperature / top_p (K3 fixed at 1 / 0.95). prompt_cache_options is supported.
    // - Streaming SSE: response.created, response.output_item.added, response.reasoning_summary_text.delta,
    //   response.output_text.delta, response.function_call_arguments.delta, response.output_item.done, response.completed.
    // - Usage: input_tokens_details has cached_tokens and cache_write_tokens; output_tokens includes reasoning_tokens.
    internal sealed class KimiResponsesProtocolAdapter : IProtocolAdapter
    {
        public string Id { get { return ModelProtocol.KimiResponses; } }
        public bool SupportsStreaming { get { return true; } }

        public string Endpoint(string url, string model)
        {
            string normalized = ModelProtocol.Normalize(url);
            if (normalized == null) throw new InvalidOperationException("请输入有效的 HTTPS 接口地址（本机回环地址可使用 HTTP）。");
            string path = new Uri(normalized).AbsolutePath.TrimEnd('/');
            if (path.EndsWith("/responses", StringComparison.OrdinalIgnoreCase)) return normalized;
            if (path.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
                return normalized.Substring(0, normalized.Length - "/chat/completions".Length) + "/responses";
            if (path.EndsWith("/messages", StringComparison.OrdinalIgnoreCase) || path.IndexOf("/models/", StringComparison.OrdinalIgnoreCase) >= 0)
                throw new InvalidOperationException("接口地址无法匹配 Kimi 原生 Responses 接口，请填写 https://api.moonshot.cn/v1 或 /v1/responses。");
            return normalized + (path.EndsWith("/v1", StringComparison.OrdinalIgnoreCase) ? "" : "/v1") + "/responses";
        }

        public object BuildRequest(object source, string model, bool stream)
        {
            var input = new List<object>();
            var systemParts = new List<string>();
            string system = ModelProtocol.Text(ModelProtocol.Get(source, "system"));
            if (system.Length > 0) systemParts.Add(system);

            foreach (object message in ModelProtocol.Items(ModelProtocol.Get(source, "messages")))
            {
                string role = ModelProtocol.Str(ModelProtocol.Get(message, "role"));
                if (role == "system")
                {
                    string sysText = ModelProtocol.Text(ModelProtocol.Get(message, "content"));
                    if (sysText.Length > 0) systemParts.Add(sysText);
                    continue;
                }
                string outRole = role == "assistant" ? "assistant" : "user";
                object raw = ModelProtocol.Get(message, "content");
                IEnumerable<object> blocks = raw is string ? new[] { ModelProtocol.Obj("type", "text", "text", raw) } : ModelProtocol.Items(raw);
                var content = new List<object>();
                foreach (object block in blocks)
                {
                    string type = ModelProtocol.Str(ModelProtocol.Get(block, "type"));
                    if (type == "text")
                    {
                        content.Add(ModelProtocol.Obj("type", outRole == "assistant" ? "output_text" : "input_text", "text", ModelProtocol.Get(block, "text")));
                    }
                    else if (type == "image")
                    {
                        object image = ModelProtocol.Get(block, "source");
                        string uri = ModelProtocol.Str(ModelProtocol.Get(image, "type")) == "url" ? ModelProtocol.Str(ModelProtocol.Get(image, "url")) :
                            "data:" + ModelProtocol.Str(ModelProtocol.Get(image, "media_type")) + ";base64," + ModelProtocol.Str(ModelProtocol.Get(image, "data"));
                        Flush(input, content, outRole);
                        input.Add(ModelProtocol.Obj("role", outRole, "content", new object[] {
                            ModelProtocol.Obj("type", "input_image", "image_url", uri) }));
                    }
                    else if (type == "thinking")
                    {
                        Flush(input, content, outRole);
                        string t = ModelProtocol.Str(ModelProtocol.Get(block, "thinking"));
                        if (t.Length > 0)
                            input.Add(ModelProtocol.Obj("type", "reasoning", "summary", new object[] {
                                ModelProtocol.Obj("type", "summary_text", "text", t) }));
                    }
                    else if (type == "tool_use")
                    {
                        Flush(input, content, outRole);
                        object args = ModelProtocol.Get(block, "input") ?? ModelProtocol.Obj();
                        input.Add(ModelProtocol.Obj("type", "function_call", "call_id", ModelProtocol.Str(ModelProtocol.Get(block, "id")),
                            "name", ModelProtocol.Str(ModelProtocol.Get(block, "name")), "arguments", ModelProtocol.Json().Serialize(args)));
                    }
                    else if (type == "tool_result")
                    {
                        Flush(input, content, outRole);
                        string output = ModelProtocol.Text(ModelProtocol.Get(block, "content"));
                        input.Add(ModelProtocol.Obj("type", "function_call_output",
                            "call_id", ModelProtocol.Str(ModelProtocol.Get(block, "tool_use_id")), "output", output));
                    }
                    else if (type != "redacted_thinking")
                        throw new InvalidOperationException("Kimi Responses 协议不支持的消息内容类型：" + type);
                }
                Flush(input, content, outRole);
            }

            var request = ModelProtocol.Obj("model", model, "input", input.ToArray(), "stream", stream, "store", false);
            if (systemParts.Count > 0) request["instructions"] = String.Join("\n\n", systemParts.ToArray());

            object maxRaw = ModelProtocol.Get(source, "max_tokens");
            long maxTokens = maxRaw == null ? KimiProtocolAdapter.MinimumMaxTokens : Convert.ToInt64(maxRaw, System.Globalization.CultureInfo.InvariantCulture);
            request["max_output_tokens"] = Math.Max((long)KimiProtocolAdapter.MinimumMaxTokens, maxTokens);

            object effort = ModelProtocol.Get(ModelProtocol.Get(source, "output_config"), "effort");
            if (effort == null) effort = ModelProtocol.Get(source, "reasoning_effort");
            string mappedEffort = KimiProtocolAdapter.MapEffort(effort, model);
            if (mappedEffort != null) request["reasoning"] = ModelProtocol.Obj("effort", mappedEffort);

            request["prompt_cache_options"] = ModelProtocol.Obj("mode", "implicit", "ttl", KimiProtocolAdapter.HasOneHourCache(source) ? "1h" : "5m");

            var tools = new List<object>();
            foreach (object tool in ModelProtocol.Items(ModelProtocol.Get(source, "tools")))
            {
                if (ModelProtocol.Get(tool, "name") == null || ModelProtocol.Get(tool, "input_schema") == null) continue; // skip server-only tools
                tools.Add(ModelProtocol.Obj("type", "function", "name", ModelProtocol.Get(tool, "name"),
                    "description", ModelProtocol.Str(ModelProtocol.Get(tool, "description")),
                    "parameters", ModelProtocol.Get(tool, "input_schema"), "strict", false));
            }
            if (tools.Count > 0)
            {
                request["tools"] = tools.ToArray();
                // Moonshot Responses rejects "required", "none" and specified tool under thinking (HTTP 400).
                request["tool_choice"] = "auto";
            }
            return request;
        }

        private static void Flush(List<object> input, List<object> content, string role)
        {
            if (content.Count == 0) return;
            input.Add(ModelProtocol.Obj("role", role, "content", content.ToArray()));
            content.Clear();
        }

        internal static object ResponsesUsage(object usage)
        {
            long prompt = Number(ModelProtocol.Get(usage, "input_tokens"));
            object details = ModelProtocol.Get(usage, "input_tokens_details");
            long cached = Number(ModelProtocol.Get(details, "cached_tokens"));
            long write = Number(ModelProtocol.Get(details, "cache_write_tokens"));
            long uncached = Math.Max(0, prompt - cached - write);
            long output = Number(ModelProtocol.Get(usage, "output_tokens"));
            return ModelProtocol.Obj("input_tokens", uncached, "output_tokens", output,
                "cache_read_input_tokens", cached, "cache_creation_input_tokens", write);
        }

        private static long Number(object value) { return value == null ? 0L : Convert.ToInt64(value, System.Globalization.CultureInfo.InvariantCulture); }

        public object BuildResponse(object source, string model)
        {
            if (ModelProtocol.Get(source, "error") != null) throw new InvalidOperationException("Kimi 上游接口返回错误。");
            string status = ModelProtocol.Str(ModelProtocol.Get(source, "status"));
            if (status == "failed" || status == "cancelled") throw new InvalidOperationException("上游 Responses 请求未成功完成。");

            var content = new List<object>();
            bool sawTool = false;
            foreach (object item in ModelProtocol.Items(ModelProtocol.Get(source, "output")))
            {
                string type = ModelProtocol.Str(ModelProtocol.Get(item, "type"));
                if (type == "reasoning")
                {
                    var texts = new List<string>();
                    foreach (object part in ModelProtocol.Items(ModelProtocol.Get(item, "summary")))
                    {
                        string t = ModelProtocol.Str(ModelProtocol.Get(part, "text"));
                        if (t.Length > 0) texts.Add(t);
                    }
                    foreach (object part in ModelProtocol.Items(ModelProtocol.Get(item, "content")))
                    {
                        string t = ModelProtocol.Str(ModelProtocol.Get(part, "text"));
                        if (t.Length > 0) texts.Add(t);
                    }
                    string joined = String.Join("\n", texts.ToArray());
                    if (joined.Length > 0)
                        content.Add(ModelProtocol.Obj("type", "thinking", "thinking", joined, "signature", KimiProtocolAdapter.Signature(joined)));
                }
                else if (type == "function_call")
                {
                    sawTool = true;
                    content.Add(ParseFunctionCall(item));
                }
                else if (type == "message")
                {
                    foreach (object part in ModelProtocol.Items(ModelProtocol.Get(item, "content")))
                    {
                        string pt = ModelProtocol.Str(ModelProtocol.Get(part, "type"));
                        if (pt == "output_text" || pt == "text") content.Add(ModelProtocol.Obj("type", "text", "text", ModelProtocol.Get(part, "text")));
                        else if (pt == "refusal") content.Add(ModelProtocol.Obj("type", "text", "text", ModelProtocol.Get(part, "refusal")));
                    }
                }
            }
            bool truncated = ModelProtocol.Str(ModelProtocol.Get(ModelProtocol.Get(source, "incomplete_details"), "reason")) == "max_output_tokens";
            string reason = truncated ? "max_tokens" : sawTool ? "tool_use" : "end_turn";
            if (content.Count == 0) throw new InvalidOperationException("上游未返回文本或工具调用，请检查模型能力与协议。");

            string reportedModel = ModelProtocol.Str(ModelProtocol.Get(source, "model"));
            return ModelProtocol.Obj("id", "msg_" + Guid.NewGuid().ToString("N"), "type", "message", "role", "assistant",
                "model", reportedModel.Length == 0 ? model : reportedModel, "content", content.ToArray(),
                "stop_reason", reason, "stop_sequence", null, "usage", ResponsesUsage(ModelProtocol.Get(source, "usage")));
        }

        private static object ParseFunctionCall(object item)
        {
            string callId = ModelProtocol.Str(ModelProtocol.Get(item, "call_id"));
            if (callId.Length == 0) callId = ModelProtocol.Str(ModelProtocol.Get(item, "id"));
            string rawArgs = ModelProtocol.Str(ModelProtocol.Get(item, "arguments")).Trim();
            object parsed = rawArgs.Length == 0 ? ModelProtocol.Obj() : ModelProtocol.Json().DeserializeObject(rawArgs);
            if (!(parsed is IDictionary<string, object>)) throw new InvalidOperationException("模型返回了无效的工具调用参数。");
            return ModelProtocol.Obj("type", "tool_use", "id", callId, "name", ModelProtocol.Get(item, "name"), "input", parsed);
        }

        public IProtocolStreamTranslator CreateStreamTranslator(string model)
        {
            return new KimiResponsesStreamTranslator(model);
        }

        private sealed class ToolBuffer
        {
            public int BlockIndex;
            public string ItemId, Id, Name;
            public readonly StringBuilder Args = new StringBuilder();
            public int SentChars;
            public bool Started;
        }

        private sealed class KimiResponsesStreamTranslator : IProtocolStreamTranslator
        {
            private readonly string fallbackModel;
            private readonly string messageId = "msg_" + Guid.NewGuid().ToString("N");
            private readonly Dictionary<int, ToolBuffer> toolsByOutput = new Dictionary<int, ToolBuffer>();
            private readonly Dictionary<string, ToolBuffer> toolsByItem = new Dictionary<string, ToolBuffer>(StringComparer.Ordinal);
            private string reportedModel;
            private bool messageStarted, finished, sawTool;
            private int nextBlockIndex, openIndex = -1, openOutputIndex = -1;
            private string openType;
            private ToolBuffer openTool;
            private object lastUsage;

            public KimiResponsesStreamTranslator(string model)
            {
                fallbackModel = model; reportedModel = model;
            }

            public string FeedLine(string line)
            {
                if (finished || String.IsNullOrWhiteSpace(line)) return "";
                string trimmed = line.TrimStart();
                if (trimmed.StartsWith(":", StringComparison.Ordinal) || trimmed.StartsWith("event:", StringComparison.OrdinalIgnoreCase)) return "";
                string payload = trimmed.StartsWith("data:", StringComparison.OrdinalIgnoreCase) ? trimmed.Substring(5).Trim() : trimmed;
                if (payload.Length == 0) return "";
                if (payload == "[DONE]") return Finish();

                object chunk = ModelProtocol.Json().DeserializeObject(payload);
                string type = ModelProtocol.Str(ModelProtocol.Get(chunk, "type"));
                var sb = new StringBuilder();

                if (type == "response.created" || type == "response.in_progress")
                {
                    object resp = ModelProtocol.Get(chunk, "response");
                    string m = ModelProtocol.Str(ModelProtocol.Get(resp, "model"));
                    if (m.Length > 0) reportedModel = m;
                    EnsureStart(sb);
                }
                else if (type == "response.output_item.added")
                {
                    int outputIndex = Int(ModelProtocol.Get(chunk, "output_index"));
                    object item = ModelProtocol.Get(chunk, "item");
                    string itemType = ModelProtocol.Str(ModelProtocol.Get(item, "type"));
                    if (itemType == "reasoning") OpenBlock(sb, "thinking", null, outputIndex);
                    else if (itemType == "function_call")
                    {
                        ToolBuffer tool = EnsureTool(outputIndex, item);
                        OpenBlock(sb, "tool", tool, outputIndex);
                    }
                }
                else if (type == "response.reasoning_summary_text.delta" || type == "response.reasoning_text.delta")
                {
                    string delta = ModelProtocol.Str(ModelProtocol.Get(chunk, "delta"));
                    if (delta.Length > 0)
                    {
                        OpenBlock(sb, "thinking", null, NullableInt(ModelProtocol.Get(chunk, "output_index")));
                        Event(sb, "content_block_delta", ModelProtocol.Obj("index", openIndex,
                            "delta", ModelProtocol.Obj("type", "thinking_delta", "thinking", delta)));
                    }
                }
                else if (type == "response.output_text.delta")
                {
                    string delta = ModelProtocol.Str(ModelProtocol.Get(chunk, "delta"));
                    if (delta.Length > 0)
                    {
                        OpenBlock(sb, "text", null, NullableInt(ModelProtocol.Get(chunk, "output_index")));
                        Event(sb, "content_block_delta", ModelProtocol.Obj("index", openIndex,
                            "delta", ModelProtocol.Obj("type", "text_delta", "text", delta)));
                    }
                }
                else if (type == "response.function_call_arguments.delta" || type == "response.function_call_arguments.done")
                {
                    ToolBuffer tool = FindTool(chunk);
                    if (tool != null)
                    {
                        string part = ModelProtocol.Str(ModelProtocol.Get(chunk, type == "response.function_call_arguments.done" ? "arguments" : "delta"));
                        if (part.Length > tool.Args.Length || type == "response.function_call_arguments.delta")
                        {
                            if (type == "response.function_call_arguments.delta") tool.Args.Append(part);
                            else if (part.Length > tool.Args.Length) tool.Args.Append(part.Substring(tool.Args.Length));
                            if (!tool.Started) OpenBlock(sb, "tool", tool, NullableInt(ModelProtocol.Get(chunk, "output_index")));
                            FlushToolArgs(sb, tool);
                        }
                    }
                }
                else if (type == "response.output_item.done")
                {
                    int outputIndex = Int(ModelProtocol.Get(chunk, "output_index"));
                    object item = ModelProtocol.Get(chunk, "item");
                    string itemType = ModelProtocol.Str(ModelProtocol.Get(item, "type"));
                    if (itemType == "function_call")
                    {
                        ToolBuffer tool = EnsureTool(outputIndex, item);
                        if (!tool.Started)
                        {
                            OpenBlock(sb, "tool", tool, outputIndex);
                            string args = ModelProtocol.Str(ModelProtocol.Get(item, "arguments"));
                            if (args.Length > tool.Args.Length) tool.Args.Append(args.Substring(tool.Args.Length));
                            FlushToolArgs(sb, tool);
                        }
                    }
                    if (openIndex >= 0 && (openOutputIndex < 0 || openOutputIndex == outputIndex)) CloseOpen(sb);
                }
                else if (type == "response.completed" || type == "response.incomplete")
                {
                    object resp = ModelProtocol.Get(chunk, "response");
                    string m = ModelProtocol.Str(ModelProtocol.Get(resp, "model"));
                    if (m.Length > 0) reportedModel = m;
                    lastUsage = ModelProtocol.Get(resp, "usage");
                    Complete(sb, resp, type == "response.incomplete");
                }
                else if (type == "response.failed" || type == "error")
                {
                    object err = ModelProtocol.Get(ModelProtocol.Get(chunk, "response"), "error") ?? ModelProtocol.Get(chunk, "error");
                    string msg = ModelProtocol.Str(ModelProtocol.Get(err, "message"));
                    throw new InvalidOperationException(msg.Length > 0 ? msg : "Kimi Responses 流式请求失败。");
                }
                return sb.ToString();
            }

            private ToolBuffer EnsureTool(int outputIndex, object item)
            {
                ToolBuffer tool;
                if (!toolsByOutput.TryGetValue(outputIndex, out tool))
                {
                    string callId = ModelProtocol.Str(ModelProtocol.Get(item, "call_id"));
                    if (callId.Length == 0) callId = ModelProtocol.Str(ModelProtocol.Get(item, "id"));
                    tool = new ToolBuffer {
                        BlockIndex = nextBlockIndex++, Id = callId, Name = ModelProtocol.Str(ModelProtocol.Get(item, "name")),
                        ItemId = ModelProtocol.Str(ModelProtocol.Get(item, "id"))
                    };
                    if (tool.Id.Length == 0) tool.Id = "call_" + Guid.NewGuid().ToString("N");
                    toolsByOutput[outputIndex] = tool;
                    if (tool.ItemId.Length > 0) toolsByItem[tool.ItemId] = tool;
                }
                return tool;
            }

            private ToolBuffer FindTool(object chunk)
            {
                int? outputIndex = NullableInt(ModelProtocol.Get(chunk, "output_index"));
                if (outputIndex.HasValue)
                {
                    ToolBuffer tool;
                    if (toolsByOutput.TryGetValue(outputIndex.Value, out tool)) return tool;
                }
                string itemId = ModelProtocol.Str(ModelProtocol.Get(chunk, "item_id"));
                if (itemId.Length > 0)
                {
                    ToolBuffer tool;
                    if (toolsByItem.TryGetValue(itemId, out tool)) return tool;
                }
                return null;
            }

            private void Complete(StringBuilder sb, object response, bool incomplete)
            {
                if (finished) return;
                EnsureStart(sb);
                CloseOpen(sb);
                foreach (var tool in toolsByOutput.Values.OrderBy(t => t.BlockIndex)) FlushToolArgs(sb, tool);
                bool sawToolInOutput = false;
                foreach (object item in ModelProtocol.Items(ModelProtocol.Get(response, "output")))
                    if (ModelProtocol.Str(ModelProtocol.Get(item, "type")) == "function_call") sawToolInOutput = true;
                string reason = incomplete ? "max_tokens" : (sawTool || sawToolInOutput) ? "tool_use" : "end_turn";
                finished = true;
                Event(sb, "message_delta", ModelProtocol.Obj("delta", ModelProtocol.Obj("stop_reason", reason, "stop_sequence", null),
                    "usage", ResponsesUsage(lastUsage)));
                Event(sb, "message_stop", ModelProtocol.Obj());
            }

            private void EnsureStart(StringBuilder sb)
            {
                if (messageStarted) return;
                messageStarted = true;
                Event(sb, "message_start", ModelProtocol.Obj("message", ModelProtocol.Obj(
                    "id", messageId, "type", "message", "role", "assistant", "model", reportedModel,
                    "content", new object[0], "stop_reason", null, "stop_sequence", null,
                    "usage", ModelProtocol.Obj("input_tokens", 0, "output_tokens", 0))));
            }

            private void OpenBlock(StringBuilder sb, string kind, ToolBuffer tool, int? outputIndex)
            {
                if (openType == kind && (kind != "tool" || ReferenceEquals(openTool, tool))) return;
                EnsureStart(sb);
                CloseOpen(sb);
                openIndex = kind == "tool" ? tool.BlockIndex : nextBlockIndex++;
                openType = kind; openTool = tool;
                openOutputIndex = outputIndex.HasValue ? outputIndex.Value : -1;
                if (kind == "tool") sawTool = true;
                object block = kind == "thinking" ? ModelProtocol.Obj("type", "thinking", "thinking", "", "signature", "") :
                    kind == "text" ? ModelProtocol.Obj("type", "text", "text", "") :
                    ModelProtocol.Obj("type", "tool_use", "id", tool.Id, "name", tool.Name, "input", ModelProtocol.Obj());
                Event(sb, "content_block_start", ModelProtocol.Obj("index", openIndex, "content_block", block));
                if (tool != null) tool.Started = true;
            }

            private void CloseOpen(StringBuilder sb)
            {
                if (openIndex < 0) return;
                if (openTool != null) FlushToolArgs(sb, openTool);
                if (openType == "thinking")
                    Event(sb, "content_block_delta", ModelProtocol.Obj("index", openIndex,
                        "delta", ModelProtocol.Obj("type", "signature_delta", "signature", "kimi-responses-thinking")));
                Event(sb, "content_block_stop", ModelProtocol.Obj("index", openIndex));
                openIndex = -1; openType = null; openTool = null; openOutputIndex = -1;
            }

            private static void FlushToolArgs(StringBuilder sb, ToolBuffer tool)
            {
                if (tool.Args.Length <= tool.SentChars) return;
                string partial = tool.Args.ToString(tool.SentChars, tool.Args.Length - tool.SentChars);
                tool.SentChars = tool.Args.Length;
                Event(sb, "content_block_delta", ModelProtocol.Obj("index", tool.BlockIndex,
                    "delta", ModelProtocol.Obj("type", "input_json_delta", "partial_json", partial)));
            }

            public string Finish()
            {
                if (finished) return "";
                if (nextBlockIndex == 0 && openIndex < 0)
                {
                    finished = true;
                    var err = new StringBuilder();
                    Event(err, "error", ModelProtocol.Obj("error", ModelProtocol.Obj("type", "api_error", "message", "上游流式响应未包含任何输出内容。")));
                    return err.ToString();
                }
                var sb = new StringBuilder();
                Complete(sb, null, false);
                return sb.ToString();
            }

            private static int Int(object value) { return value == null ? -1 : Convert.ToInt32(value, System.Globalization.CultureInfo.InvariantCulture); }
            private static int? NullableInt(object value) { return value == null ? (int?)null : Int(value); }

            private static void Event(StringBuilder buffer, string type, Dictionary<string, object> data)
            {
                data["type"] = type;
                buffer.Append("event: ").Append(type).Append("\ndata: ").Append(ModelProtocol.Json().Serialize(data)).Append("\n\n");
            }
        }
    }
}
