using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace ClaudeUI
{
    // Kimi (Moonshot) native Chat Completions adapter for K3 / K3.1 / K3.2-flash families.
    // Verified against https://platform.moonshot.cn/docs/api/chat and live kimi-k3.2-flash calls:
    // - Effort: top-level "reasoning_effort" ("low"/"medium"/"high"/"xhigh"/"max" on k3.2-flash;
    //   "low"/"high"/"max" on kimi-k3 / k3.1-pro). K3 models reject "thinking".
    // - Fixed sampling: temperature=1 and top_p=0.95 are fixed on K3; non-default values return 400.
    // - Preserved Thinking: assistant reasoning_content is returned to the CLI as "thinking" blocks
    //   and replayed from Anthropic "thinking" history blocks back into "reasoning_content".
    // - tool_choice: specific named tool ("specified") is rejected when thinking is enabled -> "required".
    // - Caching: implicit prompt_cache_options (5m default, 1h supported); usage splits prompt_tokens into
    //   uncached input + cached_tokens (read) + cache_write_tokens (write).
    // - Partial prefill: a trailing assistant message without tool calls uses "partial": true.
    internal sealed class KimiProtocolAdapter : IProtocolAdapter
    {
        public const int MinimumMaxTokens = 16000;
        public string Id { get { return ModelProtocol.Kimi; } }
        public bool SupportsStreaming { get { return true; } }

        public string Endpoint(string url, string model)
        {
            string normalized = ModelProtocol.Normalize(url);
            if (normalized == null) throw new InvalidOperationException("请输入有效的 HTTPS 接口地址（本机回环地址可使用 HTTP）。");
            string path = new Uri(normalized).AbsolutePath.TrimEnd('/');
            if (path.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase)) return normalized;
            if (path.EndsWith("/responses", StringComparison.OrdinalIgnoreCase) || path.EndsWith("/messages", StringComparison.OrdinalIgnoreCase) ||
                path.IndexOf("/models/", StringComparison.OrdinalIgnoreCase) >= 0)
                throw new InvalidOperationException("Kimi Chat 接口地址与所选协议不一致，请使用 Chat Completions 地址（例如 https://api.moonshot.cn/v1）。");
            return normalized + (path.EndsWith("/v1", StringComparison.OrdinalIgnoreCase) ? "" : "/v1") + "/chat/completions";
        }

        // k3.2-flash accepts all five levels; kimi-k3 and k3.1-pro accept only low/high/max.
        internal static string MapEffort(object value, string model)
        {
            string effort = ModelProtocol.Str(value).Trim().ToLowerInvariant();
            if (effort != "low" && effort != "medium" && effort != "high" && effort != "xhigh" && effort != "max") return null;
            string m = (model ?? "").Trim().ToLowerInvariant();
            if (m == "kimi-k3" || m.StartsWith("kimi-k3.1", StringComparison.Ordinal) || m.StartsWith("kimi-k3-", StringComparison.Ordinal))
            {
                if (effort == "medium") return "high";
                if (effort == "xhigh") return "max";
            }
            return effort;
        }

        public object BuildRequest(object source, string model, bool stream)
        {
            var input = new List<object>();
            string system = ModelProtocol.Text(ModelProtocol.Get(source, "system"));
            if (system.Length > 0) input.Add(ModelProtocol.Obj("role", "system", "content", system));

            var rawMessages = ModelProtocol.Items(ModelProtocol.Get(source, "messages")).ToList();
            for (int i = 0; i < rawMessages.Count; i++)
            {
                object message = rawMessages[i];
                string role = ModelProtocol.Str(ModelProtocol.Get(message, "role"));
                object rawContent = ModelProtocol.Get(message, "content");
                var blocks = (rawContent is string ? new[] { ModelProtocol.Obj("type", "text", "text", rawContent) } : ModelProtocol.Items(rawContent)).ToList();

                if (role == "system")
                {
                    string sysText = String.Join("\n", blocks.Select(b => ModelProtocol.Str(ModelProtocol.Get(b, "text"))).Where(t => t.Length > 0));
                    if (sysText.Length > 0) input.Add(ModelProtocol.Obj("role", "system", "content", sysText));
                    continue;
                }

                if (role == "assistant")
                {
                    var thinking = new List<string>(); var texts = new List<string>(); var calls = new List<object>();
                    foreach (object block in blocks)
                    {
                        string type = ModelProtocol.Str(ModelProtocol.Get(block, "type"));
                        if (type == "thinking")
                        {
                            string t = ModelProtocol.Str(ModelProtocol.Get(block, "thinking"));
                            if (t.Length > 0) thinking.Add(t);
                        }
                        else if (type == "text")
                        {
                            string t = ModelProtocol.Str(ModelProtocol.Get(block, "text"));
                            if (t.Length > 0) texts.Add(t);
                        }
                        else if (type == "tool_use")
                        {
                            string id = ModelProtocol.Str(ModelProtocol.Get(block, "id"));
                            if (id.Length == 0) id = "call_" + Guid.NewGuid().ToString("N");
                            object args = ModelProtocol.Get(block, "input") ?? ModelProtocol.Obj();
                            calls.Add(ModelProtocol.Obj("id", id, "type", "function", "function",
                                ModelProtocol.Obj("name", ModelProtocol.Get(block, "name"), "arguments", ModelProtocol.Json().Serialize(args))));
                        }
                        else if (type == "redacted_thinking") { }
                        else throw new InvalidOperationException("Kimi 原生协议不支持的消息内容类型：" + type);
                    }
                    string content = String.Join("\n", texts);
                    var assistant = ModelProtocol.Obj("role", "assistant", "content", content);
                    if (thinking.Count > 0) assistant["reasoning_content"] = String.Join("\n", thinking);
                    if (calls.Count > 0) assistant["tool_calls"] = calls.ToArray();
                    else if (i == rawMessages.Count - 1 && content.Length > 0) assistant["partial"] = true; // trailing prefill
                    input.Add(assistant);
                    continue;
                }

                // User turn: emit every tool result contiguously right after assistant tool_calls,
                // then any text / images (including images nested inside tool_result content).
                var toolMessages = new List<object>(); var contentParts = new List<object>();
                foreach (object block in blocks)
                {
                    string type = ModelProtocol.Str(ModelProtocol.Get(block, "type"));
                    if (type == "tool_result")
                    {
                        string id = ModelProtocol.Str(ModelProtocol.Get(block, "tool_use_id"));
                        object resultContent = ModelProtocol.Get(block, "content");
                        string text;
                        if (resultContent is string) text = (string)resultContent;
                        else
                        {
                            var texts = new List<string>();
                            foreach (object part in ModelProtocol.Items(resultContent))
                            {
                                string pt = ModelProtocol.Str(ModelProtocol.Get(part, "type"));
                                if (pt == "text") texts.Add(ModelProtocol.Str(ModelProtocol.Get(part, "text")));
                                else if (pt == "image")
                                {
                                    object imagePart = ImagePart(ModelProtocol.Get(part, "source"));
                                    if (imagePart != null) contentParts.Add(imagePart);
                                }
                            }
                            text = String.Join("\n", texts);
                        }
                        toolMessages.Add(ModelProtocol.Obj("role", "tool", "tool_call_id", id, "content", text ?? ""));
                    }
                    else if (type == "text")
                    {
                        string t = ModelProtocol.Str(ModelProtocol.Get(block, "text"));
                        if (t.Length > 0) contentParts.Add(ModelProtocol.Obj("type", "text", "text", t));
                    }
                    else if (type == "image")
                    {
                        object imagePart = ImagePart(ModelProtocol.Get(block, "source"));
                        if (imagePart != null) contentParts.Add(imagePart);
                    }
                    else if (type != "thinking" && type != "redacted_thinking")
                        throw new InvalidOperationException("Kimi 原生协议不支持的消息内容类型：" + type);
                }
                input.AddRange(toolMessages);
                if (contentParts.Count == 1 && ModelProtocol.Str(ModelProtocol.Get(contentParts[0], "type")) == "text")
                    input.Add(ModelProtocol.Obj("role", "user", "content", ModelProtocol.Get(contentParts[0], "text")));
                else if (contentParts.Count > 0)
                    input.Add(ModelProtocol.Obj("role", "user", "content", contentParts.ToArray()));
            }

            var request = ModelProtocol.Obj("model", model, "messages", input.ToArray(), "stream", stream);
            if (stream) request["stream_options"] = ModelProtocol.Obj("include_usage", true);

            object maxRaw = ModelProtocol.Get(source, "max_tokens");
            long maxTokens = maxRaw == null ? MinimumMaxTokens : Convert.ToInt64(maxRaw, System.Globalization.CultureInfo.InvariantCulture);
            request["max_tokens"] = Math.Max((long)MinimumMaxTokens, maxTokens);

            object effort = ModelProtocol.Get(ModelProtocol.Get(source, "output_config"), "effort");
            if (effort == null) effort = ModelProtocol.Get(source, "reasoning_effort");
            string mappedEffort = MapEffort(effort, model);
            if (mappedEffort != null) request["reasoning_effort"] = mappedEffort;

            request["prompt_cache_options"] = ModelProtocol.Obj("mode", "implicit", "ttl", HasOneHourCache(source) ? "1h" : "5m");

            object stop = ModelProtocol.Get(source, "stop_sequences");
            if (stop != null && (stop is string || ModelProtocol.Items(stop).Any())) request["stop"] = stop;

            var tools = new List<object>();
            foreach (object tool in ModelProtocol.Items(ModelProtocol.Get(source, "tools")))
            {
                if (ModelProtocol.Get(tool, "name") == null || ModelProtocol.Get(tool, "input_schema") == null) continue; // skip server-only tools
                tools.Add(ModelProtocol.Obj("type", "function", "function", ModelProtocol.Obj(
                    "name", ModelProtocol.Get(tool, "name"), "description", ModelProtocol.Str(ModelProtocol.Get(tool, "description")),
                    "parameters", ModelProtocol.Get(tool, "input_schema"))));
            }
            if (tools.Count > 0) request["tools"] = tools.ToArray();

            string mode = ModelProtocol.Str(ModelProtocol.Get(ModelProtocol.Get(source, "tool_choice"), "type"));
            if (mode.Length > 0 && tools.Count > 0)
                request["tool_choice"] = mode == "none" ? "none" : mode == "auto" ? "auto" : "required"; // "tool"/"any" -> required (specified tool_choice unsupported with thinking)

            return request;
        }

        private static object ImagePart(object sourceImage)
        {
            string kind = ModelProtocol.Str(ModelProtocol.Get(sourceImage, "type"));
            string uri = kind == "url" ? ModelProtocol.Str(ModelProtocol.Get(sourceImage, "url")) :
                kind == "base64" ? "data:" + ModelProtocol.Str(ModelProtocol.Get(sourceImage, "media_type")) + ";base64," + ModelProtocol.Str(ModelProtocol.Get(sourceImage, "data")) : "";
            if (uri.Length == 0) return null;
            return ModelProtocol.Obj("type", "image_url", "image_url", ModelProtocol.Obj("url", uri));
        }

        internal static bool HasOneHourCache(object source)
        {
            var map = source as IDictionary<string, object>;
            if (map != null)
            {
                object cc = ModelProtocol.Get(map, "cache_control");
                if (ModelProtocol.Str(ModelProtocol.Get(cc, "ttl")) == "1h") return true;
                foreach (var pair in map) if (pair.Key != "cache_control" && HasOneHourCache(pair.Value)) return true;
            }
            else if (!(source is string) && source is IEnumerable)
            {
                foreach (object item in (IEnumerable)source) if (HasOneHourCache(item)) return true;
            }
            return false;
        }

        internal static object Usage(object usage)
        {
            long prompt = Number(ModelProtocol.Get(usage, "prompt_tokens"));
            object details = ModelProtocol.Get(usage, "prompt_tokens_details");
            object cachedObj = ModelProtocol.Get(details, "cached_tokens") ?? ModelProtocol.Get(usage, "cached_tokens");
            long cached = Number(cachedObj);
            long write = Number(ModelProtocol.Get(details, "cache_write_tokens"));
            long uncached = Math.Max(0, prompt - cached - write);
            long output = Number(ModelProtocol.Get(usage, "completion_tokens"));
            return ModelProtocol.Obj("input_tokens", uncached, "output_tokens", output,
                "cache_read_input_tokens", cached, "cache_creation_input_tokens", write);
        }

        private static long Number(object value) { return value == null ? 0L : Convert.ToInt64(value, System.Globalization.CultureInfo.InvariantCulture); }

        public object BuildResponse(object source, string model)
        {
            if (ModelProtocol.Get(source, "error") != null) throw new InvalidOperationException("Kimi 上游接口返回错误。");
            object choice = ModelProtocol.Items(ModelProtocol.Get(source, "choices")).FirstOrDefault();
            object message = ModelProtocol.Get(choice, "message");
            if (message == null) throw new InvalidOperationException("Kimi 上游未返回有效响应。");

            var content = new List<object>();
            string reasoning = ModelProtocol.Str(ModelProtocol.Get(message, "reasoning_content"));
            if (reasoning.Length > 0) content.Add(ModelProtocol.Obj("type", "thinking", "thinking", reasoning, "signature", Signature(reasoning)));
            string text = ExtractText(ModelProtocol.Get(message, "content"));
            if (text.Length > 0) content.Add(ModelProtocol.Obj("type", "text", "text", text));
            foreach (object call in ModelProtocol.Items(ModelProtocol.Get(message, "tool_calls")))
                content.Add(ParseToolCall(call));

            string finish = ModelProtocol.Str(ModelProtocol.Get(choice, "finish_reason"));
            if (finish == "content_filter") throw new InvalidOperationException("模型响应被上游内容过滤器拦截。");
            string reason = finish == "length" ? "max_tokens" : content.Any(x => ModelProtocol.Str(ModelProtocol.Get(x, "type")) == "tool_use") ? "tool_use" : "end_turn";
            if (content.Count == 0) throw new InvalidOperationException("上游未返回文本或工具调用，请检查模型能力与协议。");

            string reportedModel = ModelProtocol.Str(ModelProtocol.Get(source, "model"));
            return ModelProtocol.Obj("id", "msg_" + Guid.NewGuid().ToString("N"), "type", "message", "role", "assistant",
                "model", reportedModel.Length == 0 ? model : reportedModel, "content", content.ToArray(),
                "stop_reason", reason, "stop_sequence", ModelProtocol.Get(choice, "stop_sequence"), "usage", Usage(ModelProtocol.Get(source, "usage")));
        }

        internal static string ExtractText(object content)
        {
            if (content is string) return (string)content;
            return String.Join("\n", ModelProtocol.Items(content).Where(x => ModelProtocol.Str(ModelProtocol.Get(x, "type")) == "text")
                .Select(x => ModelProtocol.Str(ModelProtocol.Get(x, "text"))).Where(t => t.Length > 0));
        }

        internal static object ParseToolCall(object call)
        {
            object fn = ModelProtocol.Get(call, "function");
            string id = ModelProtocol.Str(ModelProtocol.Get(call, "id"));
            string name = ModelProtocol.Str(ModelProtocol.Get(fn, "name"));
            object rawArgs = ModelProtocol.Get(fn, "arguments");
            object parsed = rawArgs;
            if (rawArgs is string)
            {
                string s = ((string)rawArgs).Trim();
                parsed = s.Length == 0 ? ModelProtocol.Obj() : ModelProtocol.Json().DeserializeObject(s);
            }
            if (!(parsed is IDictionary<string, object>)) throw new InvalidOperationException("模型返回了无效的工具调用参数。");
            return ModelProtocol.Obj("type", "tool_use", "id", id.Length == 0 ? "call_" + Guid.NewGuid().ToString("N") : id, "name", name, "input", parsed);
        }

        internal static string Signature(string text)
        {
            using (var sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(Encoding.UTF8.GetBytes(text ?? ""));
                var sb = new StringBuilder("kimi_");
                for (int i = 0; i < 16; i++) sb.Append(hash[i].ToString("x2", System.Globalization.CultureInfo.InvariantCulture));
                return sb.ToString();
            }
        }

        public IProtocolStreamTranslator CreateStreamTranslator(string model)
        {
            return new KimiStreamTranslator(this, model);
        }

        private sealed class ToolBuffer
        {
            public int BlockIndex;
            public string Id, Name;
            public readonly StringBuilder Args = new StringBuilder();
            public int SentChars;
            public bool Started;
        }

        private sealed class KimiStreamTranslator : IProtocolStreamTranslator
        {
            private readonly KimiProtocolAdapter owner;
            private readonly string fallbackModel;
            private readonly string messageId = "msg_" + Guid.NewGuid().ToString("N");
            private readonly Dictionary<int, ToolBuffer> tools = new Dictionary<int, ToolBuffer>();
            private string reportedModel;
            private bool messageStarted, finished;
            private int nextBlockIndex, openIndex = -1;
            private string openType;
            private ToolBuffer openTool;
            private string stopReason = "end_turn", stopSequence;
            private bool explicitStopReason;
            private object lastUsage;

            public KimiStreamTranslator(KimiProtocolAdapter owner, string model)
            {
                this.owner = owner; fallbackModel = model; reportedModel = model;
            }

            public string FeedLine(string line)
            {
                if (finished || String.IsNullOrWhiteSpace(line)) return "";
                string trimmed = line.TrimStart();
                if (trimmed.StartsWith(":", StringComparison.Ordinal) || trimmed.StartsWith("event:", StringComparison.OrdinalIgnoreCase)) return "";
                string payload;
                if (trimmed.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) payload = trimmed.Substring(5).Trim();
                else payload = trimmed;
                if (payload.Length == 0 || payload == "[DONE]") return payload == "[DONE]" ? Finish() : "";

                object chunk = ModelProtocol.Json().DeserializeObject(payload);
                if (ModelProtocol.Get(chunk, "error") != null) throw new InvalidOperationException("Kimi 流式响应返回错误。");
                string m = ModelProtocol.Str(ModelProtocol.Get(chunk, "model"));
                if (m.Length > 0) reportedModel = m;
                object chunkUsage = ModelProtocol.Get(chunk, "usage");
                if (chunkUsage != null) lastUsage = chunkUsage;

                var output = new StringBuilder();
                foreach (object choice in ModelProtocol.Items(ModelProtocol.Get(chunk, "choices")))
                {
                    object delta = ModelProtocol.Get(choice, "delta");
                    string reasoning = ModelProtocol.Str(ModelProtocol.Get(delta, "reasoning_content"));
                    string text = ExtractText(ModelProtocol.Get(delta, "content"));
                    var toolCalls = ModelProtocol.Items(ModelProtocol.Get(delta, "tool_calls")).ToList();

                    if (reasoning.Length > 0)
                    {
                        OpenBlock(output, "thinking", null);
                        Event(output, "content_block_delta", ModelProtocol.Obj("index", openIndex,
                            "delta", ModelProtocol.Obj("type", "thinking_delta", "thinking", reasoning)));
                    }
                    if (text.Length > 0)
                    {
                        OpenBlock(output, "text", null);
                        Event(output, "content_block_delta", ModelProtocol.Obj("index", openIndex,
                            "delta", ModelProtocol.Obj("type", "text_delta", "text", text)));
                    }
                    foreach (object tc in toolCalls) AppendToolDelta(output, tc);

                    object finish = ModelProtocol.Get(choice, "finish_reason");
                    if (finish != null)
                    {
                        string f = ModelProtocol.Str(finish);
                        if (f.Length > 0)
                        {
                            explicitStopReason = true;
                            if (f == "length") stopReason = "max_tokens";
                            else if (f == "tool_calls" || f == "function_call") stopReason = "tool_use";
                            else stopReason = "end_turn";
                        }
                        string seq = ModelProtocol.Str(ModelProtocol.Get(choice, "stop_sequence"));
                        if (seq.Length > 0) { stopSequence = seq; stopReason = "stop_sequence"; }
                    }
                }
                return output.ToString();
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

            private void OpenBlock(StringBuilder sb, string kind, ToolBuffer tool)
            {
                if (openType == kind && (kind != "tool" || ReferenceEquals(openTool, tool))) return;
                EnsureStart(sb);
                CloseOpen(sb);
                openIndex = kind == "tool" ? tool.BlockIndex : nextBlockIndex++;
                openType = kind; openTool = tool;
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
                        "delta", ModelProtocol.Obj("type", "signature_delta", "signature", "kimi-preserved-thinking"))); 
                Event(sb, "content_block_stop", ModelProtocol.Obj("index", openIndex));
                openIndex = -1; openType = null; openTool = null;
            }

            private static void FlushToolArgs(StringBuilder sb, ToolBuffer tool)
            {
                if (tool.Args.Length <= tool.SentChars) return;
                string partial = tool.Args.ToString(tool.SentChars, tool.Args.Length - tool.SentChars);
                tool.SentChars = tool.Args.Length;
                Event(sb, "content_block_delta", ModelProtocol.Obj("index", tool.BlockIndex,
                    "delta", ModelProtocol.Obj("type", "input_json_delta", "partial_json", partial)));
            }

            private void AppendToolDelta(StringBuilder sb, object tc)
            {
                int upstreamIndex = ModelProtocol.Get(tc, "index") == null ? 0 : Convert.ToInt32(ModelProtocol.Get(tc, "index"), System.Globalization.CultureInfo.InvariantCulture);
                ToolBuffer tool;
                if (!tools.TryGetValue(upstreamIndex, out tool))
                {
                    tool = new ToolBuffer { BlockIndex = nextBlockIndex++, Id = "", Name = "" };
                    tools[upstreamIndex] = tool;
                }
                string id = ModelProtocol.Str(ModelProtocol.Get(tc, "id"));
                if (id.Length > 0) tool.Id = id;
                object fn = ModelProtocol.Get(tc, "function");
                string name = ModelProtocol.Str(ModelProtocol.Get(fn, "name"));
                if (name.Length > 0) tool.Name = (tool.Name ?? "") + name;
                object args = ModelProtocol.Get(fn, "arguments");
                if (args != null) tool.Args.Append(ModelProtocol.Str(args));

                if (tool.Id.Length == 0) tool.Id = "call_" + Guid.NewGuid().ToString("N");
                if (!tool.Started) OpenBlock(sb, "tool", tool);
                FlushToolArgs(sb, tool);
            }

            public string Finish()
            {
                if (finished) return "";
                finished = true;
                var sb = new StringBuilder();
                if (nextBlockIndex == 0 && openIndex < 0)
                {
                    Event(sb, "error", ModelProtocol.Obj("error", ModelProtocol.Obj("type", "api_error", "message", "上游流式响应未包含任何输出内容。")));
                    return sb.ToString();
                }
                EnsureStart(sb);
                CloseOpen(sb);
                foreach (var tool in tools.Values.OrderBy(t => t.BlockIndex)) FlushToolArgs(sb, tool);
                string reason = !explicitStopReason && tools.Count > 0 ? "tool_use" : stopReason;
                Event(sb, "message_delta", ModelProtocol.Obj("delta", ModelProtocol.Obj("stop_reason", reason, "stop_sequence", stopSequence),
                    "usage", Usage(lastUsage)));
                Event(sb, "message_stop", ModelProtocol.Obj());
                return sb.ToString();
            }

            private static void Event(StringBuilder buffer, string type, Dictionary<string, object> data)
            {
                data["type"] = type;
                buffer.Append("event: ").Append(type).Append("\ndata: ").Append(ModelProtocol.Json().Serialize(data)).Append("\n\n");
            }
        }
    }
}
