using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace ClaudeUI
{
    internal static class ModelProtocolSmoke
    {
        private const string RequestJson = "{\"model\":\"ignored\",\"max_tokens\":100,\"stream\":true,\"system\":[{\"type\":\"text\",\"text\":\"Be helpful\"}],\"messages\":[{\"role\":\"user\",\"content\":[{\"type\":\"text\",\"text\":\"Hello\"},{\"type\":\"image\",\"source\":{\"type\":\"base64\",\"media_type\":\"image/png\",\"data\":\"AAAA\"}}]}],\"tools\":[{\"name\":\"read_file\",\"description\":\"Read\",\"input_schema\":{\"type\":\"object\",\"properties\":{\"path\":{\"type\":\"string\"}}}}],\"tool_choice\":{\"type\":\"auto\"}}";
        private static object Parse(string json) { return ModelProtocol.Json().DeserializeObject(json); }
        private static object Get(object value, string key) { return ModelProtocol.Get(value, key); }
        private static string Str(object value) { return ModelProtocol.Str(value); }
        private static object First(object value) { return ModelProtocol.Items(value).First(); }
        private static void Check(bool test, string message) { if (!test) throw new Exception(message); }
        [STAThread]
        public static int Main(string[] args)
        {
            try
            {
                if (args.Contains("--fixture"))
                {
                    Check(Environment.GetEnvironmentVariable("CLAUDEUI_API_PROTOCOL") == null, "Internal protocol variable leaked to CLI.");
                    string secret = Environment.GetEnvironmentVariable("ANTHROPIC_AUTH_TOKEN");
                    Check(secret != "synthetic-secret", "Upstream secret leaked to CLI.");
                    Console.WriteLine(Post(Environment.GetEnvironmentVariable("ANTHROPIC_BASE_URL") + "/v1/messages", secret, RequestJson));
                    return 0;
                }
                if (args.Contains("--audit-effort")) { AuditEffort(); return 0; }
                if (args.Contains("--live-kimi")) { LiveKimi(); return 0; }
                Addresses();
                foreach (string protocol in new[] { ModelProtocol.Chat, ModelProtocol.Responses, ModelProtocol.Gemini })
                {
                    Conversion(protocol);
                    Transport(protocol, false);
                    Transport(protocol, true);
                    Failure(protocol);
                }
                KimiConversion();
                KimiStreamingBridge();
                KimiResponsesConversion();
                KimiResponsesBridge();
                CustomAdapterRegistration();
                Cancellation();
                Console.WriteLine("PASS protocol detection, endpoint validation, persistence, text/images/tools, Gemini signatures, usage, SSE, CLI bridge, auth, HTTP failures, cancellation, Kimi native adapter, Kimi streaming, custom adapter registry.");
                return 0;
            }
            catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
        }
        private static ModelProfile Profile(string url, string protocol, bool apiKey)
        {
            return new ModelProfile { Name = "Protocol fixture", ModelId = "fixture-model", BaseUrl = url, ApiProtocol = protocol,
                Authentication = apiKey ? ModelProfile.ApiKey : ModelProfile.Bearer, ProtectedCredential = ModelProfile.Protect("synthetic-secret") };
        }
        private static void Addresses()
        {
            string root = "https://aitokendance.com/gateway";
            Check(ModelProtocol.Resolve(ModelProtocol.Auto, root + "/v1/chat/completions") == ModelProtocol.Chat, "Chat detection");
            Check(ModelProtocol.Resolve(ModelProtocol.Auto, root + "/v1/responses") == ModelProtocol.Responses, "Responses detection");
            Check(ModelProtocol.Resolve(ModelProtocol.Auto, root + "/v1beta/models/gemini-4-hydrogen:generateContent") == ModelProtocol.Gemini, "Gemini detection");
            Check(ModelProtocol.Endpoint(root + "/v1", ModelProtocol.Chat, "x") == root + "/v1/chat/completions", "Duplicate v1");
            Check(ModelProtocol.Endpoint(root + "/v1beta/models/old:generateContent", ModelProtocol.Gemini, "new") == root + "/v1beta/models/new:generateContent", "Gemini model ID must come from profile");
            Check(Profile(root + "/v1/messages", ModelProtocol.Anthropic, false).CliEnvironment()["ANTHROPIC_BASE_URL"] == root, "Anthropic endpoint normalization");
            Check(ModelProtocol.Normalize("https://user:password@example.com") == null && ModelProtocol.Normalize("http://example.com") == null &&
                ModelProtocol.Normalize("https://example.com?key=secret") == null, "Unsafe URL validation");
            foreach (string protocol in new[] { ModelProtocol.Chat, ModelProtocol.Responses, ModelProtocol.Gemini })
            {
                string wrong = protocol == ModelProtocol.Chat ? root + "/v1/responses" : root + "/v1/chat/completions";
                bool rejected = false; try { ModelProtocol.Endpoint(wrong, protocol, "x"); } catch (InvalidOperationException) { rejected = true; }
                Check(rejected, "Mismatched endpoint accepted");
            }
            var persisted = ModelProtocol.Json().Deserialize<ModelProfile>(ModelProtocol.Json().Serialize(Profile(root, ModelProtocol.Responses, false)));
            Check(persisted.ApiProtocol == ModelProtocol.Responses && !ModelProtocol.Json().Serialize(persisted).Contains("synthetic-secret"), "Profile persistence");
        }
        private static string Upstream(string protocol, bool tool)
        {
            if (protocol == ModelProtocol.Chat) return tool ?
                "{\"choices\":[{\"finish_reason\":\"tool_calls\",\"message\":{\"tool_calls\":[{\"id\":\"call_fixture\",\"function\":{\"name\":\"read_file\",\"arguments\":\"{\\\"path\\\":\\\"a.txt\\\"}\"}}]}}],\"usage\":{\"prompt_tokens\":20,\"completion_tokens\":5,\"prompt_tokens_details\":{\"cached_tokens\":3}}}" :
                "{\"model\":\"actual-model\",\"choices\":[{\"finish_reason\":\"stop\",\"message\":{\"content\":\"OK\"}}],\"usage\":{\"prompt_tokens\":20,\"completion_tokens\":5,\"prompt_tokens_details\":{\"cached_tokens\":3}}}";
            if (protocol == ModelProtocol.Responses) return tool ?
                "{\"status\":\"completed\",\"output\":[{\"type\":\"function_call\",\"call_id\":\"call_fixture\",\"name\":\"read_file\",\"arguments\":\"{\\\"path\\\":\\\"a.txt\\\"}\"}],\"usage\":{\"input_tokens\":20,\"output_tokens\":5,\"input_tokens_details\":{\"cached_tokens\":3}}}" :
                "{\"status\":\"completed\",\"output\":[{\"type\":\"message\",\"content\":[{\"type\":\"output_text\",\"text\":\"OK\"}]}],\"usage\":{\"input_tokens\":20,\"output_tokens\":5,\"input_tokens_details\":{\"cached_tokens\":3}}}";
            return "{\"candidates\":[{\"finishReason\":\"STOP\",\"content\":{\"parts\":[" +
                (tool ? "{\"thoughtSignature\":\"opaque/signature+fixture==\",\"functionCall\":{\"name\":\"read_file\",\"args\":{\"path\":\"a.txt\"}}}" : "{\"text\":\"OK\"}") +
                "]}}],\"usageMetadata\":{\"promptTokenCount\":20,\"candidatesTokenCount\":4,\"thoughtsTokenCount\":1,\"cachedContentTokenCount\":3}}";
        }
        private static void Conversion(string protocol)
        {
            object converted = ModelProtocol.Request(Parse(RequestJson), protocol, "fixture-model");
            string json = ModelProtocol.Json().Serialize(converted);
            Check(json.Contains("AAAA") && json.Contains("read_file") && json.Contains("Be helpful"), "Lost image, tool or system");
            Check(!json.Contains("max_tokens"), "Anthropic parameters leaked");
            object message = ModelProtocol.Response(Parse(Upstream(protocol, true)), protocol, "fixture-model");
            Check(Str(Get(message, "stop_reason")) == "tool_use", "Tool stop reason");
            object tool = First(Get(message, "content")); string id = Str(Get(tool, "id"));
            Check(Str(Get(Get(tool, "input"), "path")) == "a.txt", "Tool arguments");
            var history = (IDictionary<string, object>)Parse(RequestJson);
            history["messages"] = new object[] {
                ModelProtocol.Obj("role", "assistant", "content", new[] { tool }),
                ModelProtocol.Obj("role", "user", "content", new[] { ModelProtocol.Obj("type", "tool_result", "tool_use_id", id, "content", "file contents") })
            };
            string followup = ModelProtocol.Json().Serialize(ModelProtocol.Request(history, protocol, "fixture-model"));
            Check(followup.Contains("file contents"), "Tool output lost");
            if (protocol == ModelProtocol.Gemini) Check(followup.Contains("opaque/signature+fixture=="), "Gemini signature lost on replay");
            object usage = Get(message, "usage");
            Check(Convert.ToInt64(Get(usage, "input_tokens")) == 17 && Convert.ToInt64(Get(usage, "cache_read_input_tokens")) == 3 &&
                Convert.ToInt64(Get(usage, "output_tokens")) == 5, "Usage mapping double counted cached tokens");
            string events = ModelProtocol.Events(message);
            Check(events.Contains("input_json_delta") && events.Contains("message_stop"), "Tool SSE events");
            var stream = new ClaudeStream();
            foreach (string line in events.Split('\n').Where(x => x.StartsWith("data: ")))
                stream.Read("{\"type\":\"stream_event\",\"event\":" + line.Substring(6) + "}");
            Check(stream.HasCompleteModelResponse, "App parser rejected bridge SSE");
            bool rejected = false;
            try { ModelProtocol.Response(Parse("{}"), protocol, "x"); } catch (InvalidOperationException) { rejected = true; }
            Check(rejected, "Empty success accepted");
        }
        private sealed class Server : IDisposable
        {
            private readonly TcpListener listener = new TcpListener(IPAddress.Loopback, 0);
            public readonly string Url;
            public readonly Task Work;
            public string Header, Body;
            public Server(string response, int status, string contentType = "application/json")
            {
                listener.Start(); Url = "http://127.0.0.1:" + ((IPEndPoint)listener.LocalEndpoint).Port + "/gateway";
                Work = Task.Run(async () => {
                    using (TcpClient client = await listener.AcceptTcpClientAsync())
                    using (NetworkStream stream = client.GetStream())
                    {
                        stream.ReadTimeout = 10000;
                        var header = new StringBuilder(); int next;
                        while (!header.ToString().EndsWith("\r\n\r\n") && (next = stream.ReadByte()) >= 0) header.Append((char)next);
                        Header = header.ToString();
                        string length = Header.Split('\n').First(x => x.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase)).Split(':')[1].Trim();
                        byte[] body = new byte[Int32.Parse(length)]; int offset = 0;
                        while (offset < body.Length) { int read = stream.Read(body, offset, body.Length - offset); if (read == 0) throw new IOException(); offset += read; }
                        Body = Encoding.UTF8.GetString(body);
                        byte[] bytes = Encoding.UTF8.GetBytes(response);
                        byte[] headers = Encoding.ASCII.GetBytes("HTTP/1.1 " + status + " Fixture\r\nContent-Type: " + contentType + "\r\nConnection: close\r\nContent-Length: " + bytes.Length + "\r\n\r\n");
                        stream.Write(headers, 0, headers.Length); stream.Write(bytes, 0, bytes.Length);
                    }
                });
            }
            public void Dispose() { listener.Stop(); }
        }
        private static string Post(string url, string secret, string json)
        {
            var request = (HttpWebRequest)WebRequest.Create(url); request.Method = "POST"; request.Proxy = null;
            request.Timeout = 10000; request.ContentType = "application/json"; request.Headers["Authorization"] = "Bearer " + secret;
            byte[] bytes = Encoding.UTF8.GetBytes(json); request.ContentLength = bytes.Length;
            using (var stream = request.GetRequestStream()) stream.Write(bytes, 0, bytes.Length);
            using (var response = request.GetResponse())
            using (var reader = new StreamReader(response.GetResponseStream())) return reader.ReadToEnd();
        }
        private static void Transport(string protocol, bool apiKey)
        {
            using (var server = new Server(Upstream(protocol, false), 200))
            {
                var profile = Profile(server.Url, protocol, apiKey);
                var environment = profile.CliEnvironment(); string original = environment["ANTHROPIC_BASE_URL"];
                var output = new StringBuilder();
                using (var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(15)))
                {
                    int exit = new CliRunner().RunAsync(new CliInstallation(Process.GetCurrentProcess().MainModule.FileName),
                        System.Environment.CurrentDirectory, new[] { "--fixture" }, null, (line, error) => output.AppendLine(line), cancellation.Token, environment).GetAwaiter().GetResult();
                    Check(exit == 0 && output.ToString().Contains("message_stop") && output.ToString().Contains("OK"), "CLI bridge integration " + protocol + ": " + output);
                }
                server.Work.GetAwaiter().GetResult();
                string expectedPath = protocol == ModelProtocol.Chat ? "/gateway/v1/chat/completions" :
                    protocol == ModelProtocol.Responses ? "/gateway/v1/responses" : "/gateway/v1beta/models/fixture-model:generateContent";
                Check(server.Header.StartsWith("POST " + expectedPath + " "), "Upstream path " + server.Header);
                Check(server.Header.Contains(apiKey ? (protocol == ModelProtocol.Gemini ? "x-goog-api-key: synthetic-secret" : "x-api-key: synthetic-secret") : "Authorization: Bearer synthetic-secret"), "Upstream auth");
                Check(environment["ANTHROPIC_BASE_URL"] == original && GatewayRoute.Resolve(".", environment).Endpoint == original, "Gateway statistics mutated");
            }
        }
        private static void Failure(string protocol)
        {
            using (var server = new Server("{\"error\":\"secret must not leak\"}", 429))
            using (var bridge = ModelProtocolBridge.Start(Profile(server.Url, protocol, false).CliEnvironment(), CancellationToken.None))
            {
                bool denied = false;
                try { Post(bridge.Environment["ANTHROPIC_BASE_URL"] + "/v1/messages", "wrong", RequestJson); }
                catch (WebException ex) { denied = ((HttpWebResponse)ex.Response).StatusCode == HttpStatusCode.Unauthorized; ex.Response.Close(); }
                Check(denied, "Bridge accepted unauthenticated request");
                try { Post(bridge.Environment["ANTHROPIC_BASE_URL"] + "/v1/messages", bridge.Environment["ANTHROPIC_AUTH_TOKEN"], RequestJson); throw new Exception("Missing upstream failure"); }
                catch (WebException ex)
                {
                    Check((int)((HttpWebResponse)ex.Response).StatusCode == 429, "Upstream status lost");
                    using (var reader = new StreamReader(ex.Response.GetResponseStream())) Check(!reader.ReadToEnd().Contains("secret must not leak"), "Raw upstream body leaked");
                    ex.Response.Close();
                }
                server.Work.GetAwaiter().GetResult();
            }
        }
        private static void AuditEffort()
        {
            var cli = CliInstallation.Find(null, System.Environment.CurrentDirectory);
            Check(cli != null, "Local Claude CLI not found.");
            string work = Path.Combine(Path.GetTempPath(), "ClaudeUI-effort-audit-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(work);
            foreach (string model in new[] { "deepseek-v4.1-flash-1017", "claude-opus-4-6" })
            foreach (string effort in new[] { "low", "medium", "high" })
            {
                object response = ModelProtocol.Response(Parse(Upstream(ModelProtocol.Chat, false)), ModelProtocol.Chat, model);
                using (var server = new Server(ModelProtocol.Events(response), 200, "text/event-stream"))
                using (var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(30)))
                {
                    var profile = Profile(server.Url, null, false); profile.ModelId = model;
                    var environment = profile.CliEnvironment();
                    environment["CLAUDE_CONFIG_DIR"] = Path.Combine(work, "config");
                    environment["CLAUDE_CODE_MAX_RETRIES"] = "0";
                    environment["CLAUDE_CODE_MAX_OUTPUT_TOKENS"] = "256";
                    var options = new RequestOptions { Model = model, Effort = effort, Permission = "default" };
                    var arguments = options.Arguments().Concat(new[] { "--safe-mode", "--strict-mcp-config", "--tools", "",
                        "--max-turns", "1", "--no-session-persistence", "--system-prompt", "Reply with OK." });
                    var output = new StringBuilder();
                    int exit = new CliRunner().RunAsync(cli, work, arguments, "hello",
                        (line, error) => { if (error) output.AppendLine(line); }, cancellation.Token, environment).GetAwaiter().GetResult();
                    Check(server.Work.Wait(5000), "No request received: " + output);
                    server.Work.GetAwaiter().GetResult();
                    object body = Parse(server.Body);
                    Check(Str(Get(Get(body, "output_config"), "effort")) == effort, "Selected effort did not reach actual CLI HTTP request.");
                    var conversions = new List<object>();
                    foreach (string protocol in new[] { ModelProtocol.Kimi, ModelProtocol.KimiResponses, ModelProtocol.Chat, ModelProtocol.Responses, ModelProtocol.Gemini })
                    {
                        object converted = ModelProtocol.Request(body, protocol, model);
                        conversions.Add(ModelProtocol.Obj("protocol", protocol,
                            "reasoning_effort", Get(converted, "reasoning_effort"),
                            "reasoning", Get(converted, "reasoning"),
                            "thinkingConfig", Get(Get(converted, "generationConfig"), "thinkingConfig")));
                    }
                    Console.WriteLine("CONVERSION " + ModelProtocol.Json().Serialize(conversions));
                    Console.WriteLine(ModelProtocol.Json().Serialize(ModelProtocol.Obj("model", model, "selected_effort", effort,
                        "cli_exit", exit, "output_config", Get(body, "output_config"), "thinking", Get(body, "thinking"),
                        "request_path", server.Header.Split('\r')[0])));
                }
            }
        }
        private static void KimiConversion()
        {
            Check(ModelProtocol.Endpoint("https://api.moonshot.cn", ModelProtocol.Kimi, "kimi-k3.2-flash") == "https://api.moonshot.cn/v1/chat/completions", "Kimi root endpoint");
            Check(ModelProtocol.Endpoint("https://api.moonshot.cn/v1", ModelProtocol.Kimi, "kimi-k3.2-flash") == "https://api.moonshot.cn/v1/chat/completions", "Kimi v1 endpoint");
            Check(ModelProtocol.Endpoint("https://api.moonshot.cn/v1/chat/completions", ModelProtocol.Kimi, "kimi-k3.2-flash") == "https://api.moonshot.cn/v1/chat/completions", "Kimi full endpoint");
            bool mismatch = false;
            try { ModelProtocol.Endpoint("https://api.moonshot.cn/v1/responses", ModelProtocol.Kimi, "kimi-k3.2-flash"); } catch (InvalidOperationException) { mismatch = true; }
            Check(mismatch, "Kimi Chat adapter must not rewrite or accept /responses path");
            Check(ModelProtocol.Resolve(ModelProtocol.Auto, "https://api.moonshot.cn/v1") == ModelProtocol.Anthropic &&
                ModelProtocol.Resolve(ModelProtocol.Auto, "https://api.moonshot.cn/v1/chat/completions") == ModelProtocol.Chat &&
                ModelProtocol.Resolve(ModelProtocol.Auto, "https://api.moonshot.cn/anthropic") == ModelProtocol.Anthropic &&
                ModelProtocol.Resolve(ModelProtocol.Auto, "https://aitokendance.com/gateway/v1/chat/completions") == ModelProtocol.Chat, "Moonshot URL auto detection stays generic");
            ModelRouteResolution();

            Check(ModelProtocol.Str(KimiProtocolAdapter.MapEffort("medium", "kimi-k3.2-flash")) == "medium" &&
                ModelProtocol.Str(KimiProtocolAdapter.MapEffort("xhigh", "kimi-k3.2-flash")) == "xhigh" &&
                ModelProtocol.Str(KimiProtocolAdapter.MapEffort("medium", "kimi-k3.1-pro")) == "high" &&
                ModelProtocol.Str(KimiProtocolAdapter.MapEffort("xhigh", "kimi-k3")) == "max" &&
                ModelProtocol.Str(KimiProtocolAdapter.MapEffort("low", "kimi-k3.1-pro")) == "low" &&
                ModelProtocol.Str(KimiProtocolAdapter.MapEffort("bogus", "kimi-k3.2-flash")) == "", "Kimi effort level mapping");

            string requestJson = "{\"model\":\"ignored\",\"max_tokens\":128,\"stream\":true,\"temperature\":0.3,\"top_p\":0.2,\"system\":[{\"type\":\"text\",\"text\":\"Be Kimi\",\"cache_control\":{\"type\":\"ephemeral\",\"ttl\":\"1h\"}}]," +
                "\"messages\":[" +
                "{\"role\":\"user\",\"content\":[{\"type\":\"text\",\"text\":\"Hi\"},{\"type\":\"image\",\"source\":{\"type\":\"base64\",\"media_type\":\"image/png\",\"data\":\"AAAA\"}}]}," +
                "{\"role\":\"assistant\",\"content\":[{\"type\":\"thinking\",\"thinking\":\"先分析\",\"signature\":\"sig\"},{\"type\":\"text\",\"text\":\"查文件\"},{\"type\":\"tool_use\",\"id\":\"call_1\",\"name\":\"read_file\",\"input\":{\"path\":\"a.txt\"}}]}," +
                "{\"role\":\"user\",\"content\":[{\"type\":\"tool_result\",\"tool_use_id\":\"call_1\",\"content\":[{\"type\":\"text\",\"text\":\"file-body\"}]},{\"type\":\"text\",\"text\":\"继续\"}]}," +
                "{\"role\":\"system\",\"content\":[{\"type\":\"text\",\"text\":\"Env block\"}]}],\"tool_choice\":{\"type\":\"tool\",\"name\":\"read_file\"}," +
                "\"tools\":[{\"name\":\"read_file\",\"description\":\"Read\",\"input_schema\":{\"type\":\"object\"},\"cache_control\":{\"type\":\"ephemeral\"}}]}";
            object converted = ModelProtocol.Request(Parse(requestJson), ModelProtocol.Kimi, "kimi-k3.2-flash");
            string json = ModelProtocol.Json().Serialize(converted);
            Check(json.Contains("\"reasoning_effort\":\"medium\"") || ModelProtocol.Get(converted, "reasoning_effort") == null, "Effort optional");
            Check(ModelProtocol.Get(converted, "reasoning_effort") == null, "Omitted effort should not be sent by default");
            var withEffort = (IDictionary<string, object>)Parse(requestJson); withEffort["output_config"] = ModelProtocol.Obj("effort", "medium");
            var ce = (IDictionary<string, object>)ModelProtocol.Request(withEffort, ModelProtocol.Kimi, "kimi-k3.2-flash");
            Check(ModelProtocol.Str(ModelProtocol.Get(ce, "reasoning_effort")) == "medium", "output_config.effort not mapped");
            Check(Convert.ToInt64(ModelProtocol.Get(ce, "max_tokens")) == KimiProtocolAdapter.MinimumMaxTokens, "Kimi thinking max_tokens floor");
            Check(ModelProtocol.Get(ce, "temperature") == null && ModelProtocol.Get(ce, "top_p") == null && ModelProtocol.Get(ce, "thinking") == null && ModelProtocol.Get(ce, "max_completion_tokens") == null, "Fixed/unsupported Kimi params leaked");
            Check(!json.Contains("cache_control") && !json.Contains("prompt_cache_breakpoint"), "cache_control must be stripped");
            Check(ModelProtocol.Str(ModelProtocol.Get(ModelProtocol.Get(ce, "prompt_cache_options"), "ttl")) == "1h", "1h cache ttl mapping");
            Check(ModelProtocol.Str(ModelProtocol.Get(ce, "tool_choice")) == "required", "Specified tool_choice must map to required on Kimi");
            var msgs = ModelProtocol.Items(ModelProtocol.Get(ce, "messages")).ToList();
            Check(msgs.Count(m => ModelProtocol.Str(ModelProtocol.Get(m, "role")) == "tool") == 1, "Tool result must become role=tool message");
            int toolMsgIdx = msgs.FindIndex(m => ModelProtocol.Str(ModelProtocol.Get(m, "role")) == "tool");
            int contUserIdx = msgs.FindIndex(m => ModelProtocol.Str(ModelProtocol.Get(m, "role")) == "user" && ModelProtocol.Str(ModelProtocol.Get(m, "content")) == "继续");
            int sysMidIdx = msgs.FindLastIndex(m => ModelProtocol.Str(ModelProtocol.Get(m, "role")) == "system");
            Check(toolMsgIdx >= 0 && contUserIdx > toolMsgIdx && sysMidIdx > contUserIdx, "Tool results must precede trailing user text");
            object assistantMsg = msgs.First(m => ModelProtocol.Str(ModelProtocol.Get(m, "role")) == "assistant");
            Check(ModelProtocol.Str(ModelProtocol.Get(assistantMsg, "reasoning_content")) == "先分析" &&
                ModelProtocol.Items(ModelProtocol.Get(assistantMsg, "tool_calls")).Count() == 1, "Preserved thinking replay or tool_calls missing");
            Check(!json.Contains("\"partial\":true"), "Assistant with tool_calls must not be marked partial");

            var prefillSource = (IDictionary<string, object>)Parse("{\"messages\":[{\"role\":\"user\",\"content\":\"数到5\"},{\"role\":\"assistant\",\"content\":\"1,2,\"}]}");
            var prefillReq = (IDictionary<string, object>)ModelProtocol.Request(prefillSource, ModelProtocol.Kimi, "kimi-k3.2-flash");
            object lastMsg = ModelProtocol.Items(ModelProtocol.Get(prefillReq, "messages")).Last();
            Check(Object.Equals(ModelProtocol.Get(lastMsg, "partial"), true), "Trailing assistant must set partial=true for Kimi");

            string upstreamJson = "{\"model\":\"kimi-k3.2-flash\",\"choices\":[{\"finish_reason\":\"tool_calls\",\"message\":{" +
                "\"content\":\"\",\"reasoning_content\":\"想了一下\",\"tool_calls\":[{\"id\":\"call_9\",\"type\":\"function\",\"function\":{\"name\":\"read_file\",\"arguments\":\"{\\\"path\\\":\\\"b.txt\\\"}\"}}]}}]," +
                "\"usage\":{\"prompt_tokens\":100,\"completion_tokens\":30,\"prompt_tokens_details\":{\"cached_tokens\":20,\"cache_write_tokens\":15}}}";
            object message = ModelProtocol.Response(Parse(upstreamJson), ModelProtocol.Kimi, "kimi-k3.2-flash");
            var contentBlocks = ModelProtocol.Items(ModelProtocol.Get(message, "content")).ToList();
            Check(contentBlocks.Count == 2 && ModelProtocol.Str(ModelProtocol.Get(contentBlocks[0], "type")) == "thinking" &&
                ModelProtocol.Str(ModelProtocol.Get(contentBlocks[1], "type")) == "tool_use" &&
                ModelProtocol.Str(ModelProtocol.Get(ModelProtocol.Get(contentBlocks[1], "input"), "path")) == "b.txt", "Kimi response blocks");
            Check(ModelProtocol.Str(ModelProtocol.Get(message, "stop_reason")) == "tool_use", "Kimi tool stop reason");
            object usage = ModelProtocol.Get(message, "usage");
            Check(Convert.ToInt64(ModelProtocol.Get(usage, "input_tokens")) == 65 && Convert.ToInt64(ModelProtocol.Get(usage, "cache_read_input_tokens")) == 20 &&
                Convert.ToInt64(ModelProtocol.Get(usage, "cache_creation_input_tokens")) == 15 && Convert.ToInt64(ModelProtocol.Get(usage, "output_tokens")) == 30, "Kimi cache write/read split usage");

            // Incremental stream translator: reasoning -> text -> multi-chunk tool args -> usage -> DONE
            var translator = ProtocolAdapters.Find(ModelProtocol.Kimi).CreateStreamTranslator("kimi-k3.2-flash");
            string[] lines = {
                "data: {\"id\":\"c1\",\"model\":\"kimi-k3.2-flash\",\"choices\":[{\"index\":0,\"delta\":{\"role\":\"assistant\",\"content\":\"\"},\"finish_reason\":null}]}",
                "data: {\"id\":\"c1\",\"model\":\"kimi-k3.2-flash\",\"choices\":[{\"index\":0,\"delta\":{\"reasoning_content\":\"思考A\"},\"finish_reason\":null}]}",
                "data: {\"id\":\"c1\",\"model\":\"kimi-k3.2-flash\",\"choices\":[{\"index\":0,\"delta\":{\"reasoning_content\":\"思考B\"},\"finish_reason\":null}]}",
                "data: {\"id\":\"c1\",\"model\":\"kimi-k3.2-flash\",\"choices\":[{\"index\":0,\"delta\":{\"content\":\"你好\"},\"finish_reason\":null}]}",
                "data: {\"id\":\"c1\",\"model\":\"kimi-k3.2-flash\",\"choices\":[{\"index\":0,\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"call_t0\",\"type\":\"function\",\"function\":{\"name\":\"read_file\",\"arguments\":\"\"}}]},\"finish_reason\":null}]}",
                "data: {\"id\":\"c1\",\"model\":\"kimi-k3.2-flash\",\"choices\":[{\"index\":0,\"delta\":{\"tool_calls\":[{\"index\":0,\"function\":{\"arguments\":\"{\\\"path\\\":\\\"a\"}}]},\"finish_reason\":null}]}",
                "data: {\"id\":\"c1\",\"model\":\"kimi-k3.2-flash\",\"choices\":[{\"index\":0,\"delta\":{\"tool_calls\":[{\"index\":0,\"function\":{\"arguments\":\".txt\\\"}\"}}]},\"finish_reason\":null}]}",
                "data: {\"id\":\"c1\",\"model\":\"kimi-k3.2-flash\",\"choices\":[{\"index\":0,\"delta\":{},\"finish_reason\":\"tool_calls\"}]}",
                "data: {\"id\":\"c1\",\"model\":\"kimi-k3.2-flash\",\"choices\":[],\"usage\":{\"prompt_tokens\":100,\"completion_tokens\":30,\"prompt_tokens_details\":{\"cached_tokens\":20,\"cache_write_tokens\":15}}}",
                "data: [DONE]"
            };
            var sse = new StringBuilder();
            foreach (string line in lines) sse.Append(translator.FeedLine(line));
            sse.Append(translator.Finish()); // idempotent second finish must add nothing
            string sseText = sse.ToString();
            Check(sseText.IndexOf("event: message_start") < sseText.IndexOf("event: content_block_start") &&
                sseText.Count(x => x == '\n') > 0 && sseText.Split(new[] { "event: message_stop" }, StringSplitOptions.None).Length == 2, "Stream lifecycle / single message_stop");
            Check(sseText.Contains("thinking_delta") && sseText.Contains("signature_delta") && sseText.Contains("text_delta") && sseText.Contains("input_json_delta"), "Stream delta event types");
            var parsedEvents = sseText.Split(new[] { "\n\n" }, StringSplitOptions.RemoveEmptyEntries)
                .Select(block => block.Split(new[] { '\n' }, StringSplitOptions.RemoveEmptyEntries).First(l => l.StartsWith("data: ")))
                .Select(l => Parse(l.Substring(6))).ToList();
            string joinedPartial = String.Join("", parsedEvents
                .Where(ev => ModelProtocol.Str(ModelProtocol.Get(ModelProtocol.Get(ev, "delta"), "type")) == "input_json_delta")
                .Select(ev => ModelProtocol.Str(ModelProtocol.Get(ModelProtocol.Get(ev, "delta"), "partial_json"))));
            Check(joinedPartial == "{\"path\":\"a.txt\"}", "Streamed partial_json concatenation: " + joinedPartial);
            Check(sseText.Contains("\"input_tokens\":65") && sseText.Contains("\"cache_creation_input_tokens\":15"), "Stream final usage includes cache split");
        }
        private static void ModelRouteResolution()
        {
            Check(!ModelProtocol.Values.Contains(ModelProtocol.Kimi) && !ModelProtocol.Values.Contains(ModelProtocol.KimiResponses) &&
                !ModelProtocol.Labels.Any(l => l.Contains("Kimi")) &&
                ModelProtocol.Values.Length == 5 && ModelProtocol.Labels.Length == 5, "Dropdown must only expose generic protocols");
            Check(ProtocolAdapters.ResolveRoute(ModelProtocol.Responses, "https://api.moonshot.cn/v1/responses", "kimi-k3.2-flash") == ModelProtocol.KimiResponses &&
                ProtocolAdapters.ResolveRoute(ModelProtocol.Chat, "https://api.moonshot.cn/v1/chat/completions", "kimi-k3") == ModelProtocol.KimiResponses &&
                ProtocolAdapters.ResolveRoute(ModelProtocol.Auto, "https://api.moonshot.cn/v1", "kimi-k3.2-flash") == ModelProtocol.KimiResponses &&
                ProtocolAdapters.ResolveRoute(ModelProtocol.Anthropic, "https://api.moonshot.cn/v1", "kimi-k3.2-flash") == ModelProtocol.KimiResponses &&
                // Model-ID-only matching: third-party relay URLs with non-official domains must also route by model ID.
                ProtocolAdapters.ResolveRoute(ModelProtocol.Responses, "https://aitokendance.com/gateway/v1/responses", "kimi-k3.2-flash") == ModelProtocol.KimiResponses &&
                ProtocolAdapters.ResolveRoute(ModelProtocol.Chat, "https://aitokendance.com/gateway/v1/chat/completions", "kimi-k3.2-flash") == ModelProtocol.KimiResponses &&
                ProtocolAdapters.ResolveRoute(ModelProtocol.Chat, "https://any-relay.example.com/custom-prefix/v1", "moonshotai/kimi-k3.2-flash") == ModelProtocol.KimiResponses &&
                // Explicit Anthropic endpoints and Gemini / non-matched models are not hijacked.
                ProtocolAdapters.ResolveRoute(ModelProtocol.Anthropic, "https://api.moonshot.cn/anthropic", "kimi-k3.2-flash") == ModelProtocol.Anthropic &&
                ProtocolAdapters.ResolveRoute(ModelProtocol.Auto, "https://any-relay.example.com/anthropic", "kimi-k3.2-flash") == ModelProtocol.Anthropic &&
                ProtocolAdapters.ResolveRoute(ModelProtocol.Chat, "https://api.moonshot.cn/v1/chat/completions", "deepseek-chat") == ModelProtocol.Chat &&
                ProtocolAdapters.ResolveRoute(ModelProtocol.Gemini, "https://api.moonshot.cn/v1", "kimi-k3.2-flash") == ModelProtocol.Gemini,
                "Backend model route table must match by model ID regardless of URL host or dropdown");
            // Responses profile routes to Kimi native Responses.
            var profile = Profile("https://api.moonshot.cn/v1/responses", ModelProtocol.Responses, false);
            profile.ModelId = "kimi-k3.2-flash";
            var env = profile.CliEnvironment();
            Check(env["CLAUDEUI_API_PROTOCOL"] == ModelProtocol.KimiResponses &&
                ModelProtocol.Endpoint(env["ANTHROPIC_BASE_URL"], env["CLAUDEUI_API_PROTOCOL"], profile.ModelId) == "https://api.moonshot.cn/v1/responses",
                "Responses profile must stay on /v1/responses for Kimi model");
            using (var bridge = ModelProtocolBridge.Start(env, CancellationToken.None))
            {
                Check(bridge != null && bridge.Environment["ANTHROPIC_BASE_URL"] != env["ANTHROPIC_BASE_URL"] &&
                    !bridge.Environment.ContainsKey("CLAUDEUI_CONFIGURED_PROTOCOL"), "Bridge must start and hide internal route vars from CLI");
            }
            // Even when the profile stores generic Chat Completions + /chat/completions, the model's backend
            // native protocol wins and the upstream request goes to /v1/responses.
            var chatProfile = Profile("https://api.moonshot.cn/v1/chat/completions", ModelProtocol.Chat, false);
            chatProfile.ModelId = "kimi-k3.2-flash";
            var chatEnv = chatProfile.CliEnvironment();
            Check(chatEnv["CLAUDEUI_API_PROTOCOL"] == ModelProtocol.KimiResponses &&
                chatEnv["CLAUDEUI_CONFIGURED_PROTOCOL"] == ModelProtocol.Chat &&
                ModelProtocol.Endpoint(chatEnv["ANTHROPIC_BASE_URL"], chatEnv["CLAUDEUI_API_PROTOCOL"], chatProfile.ModelId) == "https://api.moonshot.cn/v1/responses",
                "Chat-configured Kimi profile must route to native Responses backend");
            Check(ModelProtocol.Endpoint("https://any-relay.example.com/custom-prefix/v1/chat/completions", ModelProtocol.KimiResponses, "kimi-k3.2-flash") ==
                "https://any-relay.example.com/custom-prefix/v1/responses", "Third-party relay /chat/completions path must normalize to sibling /responses");
            Check(ModelProtocol.Endpoint("https://any-relay.example.com/custom-prefix", ModelProtocol.KimiResponses, "kimi-k3.2-flash") ==
                "https://any-relay.example.com/custom-prefix/v1/responses", "Third-party relay base URL must append /v1/responses");
            // Extensibility: registering a new model->native protocol rule needs no dropdown changes.
            ProtocolAdapters.RegisterRoute("unit-test-custom-rule", m => m.StartsWith("custom-x-", StringComparison.Ordinal), ModelProtocol.Responses);
            try
            {
                Check(ProtocolAdapters.ResolveRoute(ModelProtocol.Chat, "https://api.custom-vendor.example/v1", "custom-x-1") == ModelProtocol.Responses &&
                    !ModelProtocol.Values.Contains("unit-test-custom-rule"), "Custom route rule must take effect without touching dropdown");
            }
            finally { ProtocolAdapters.UnregisterRoute("unit-test-custom-rule"); }
            Check(ModelProtocol.IsSupportedProtocol(ModelProtocol.Kimi) && ModelProtocol.IsSupportedProtocol(ModelProtocol.KimiResponses), "Internal Kimi route ids must remain supported");
        }

        private static void KimiResponsesConversion()
        {
            Check(ModelProtocol.Endpoint("https://api.moonshot.cn/v1", ModelProtocol.KimiResponses, "kimi-k3.2-flash") == "https://api.moonshot.cn/v1/responses", "KimiResponses base endpoint");
            Check(ModelProtocol.Endpoint("https://api.moonshot.cn/v1/responses", ModelProtocol.KimiResponses, "kimi-k3.2-flash") == "https://api.moonshot.cn/v1/responses", "KimiResponses full endpoint");
            Check(ModelProtocol.Endpoint("https://api.moonshot.cn/v1/chat/completions", ModelProtocol.KimiResponses, "x") == "https://api.moonshot.cn/v1/responses",
                "KimiResponses must normalize chat/completions path to native /responses");
            bool rejected = false;
            try { ModelProtocol.Endpoint("https://api.moonshot.cn/anthropic/v1/messages", ModelProtocol.KimiResponses, "x"); } catch (InvalidOperationException) { rejected = true; }
            Check(rejected, "KimiResponses must reject Anthropic messages URL");

            string sourceJson = "{\"model\":\"kimi-k3.2-flash\",\"max_tokens\":128,\"stream\":true,\"temperature\":0.3,\"top_p\":0.2," +
                "\"output_config\":{\"effort\":\"medium\"},\"system\":[{\"type\":\"text\",\"text\":\"Be concise\",\"cache_control\":{\"type\":\"ephemeral\",\"ttl\":\"1h\"}}]," +
                "\"messages\":[" +
                "{\"role\":\"user\",\"content\":[{\"type\":\"text\",\"text\":\"查文件\"}]}," +
                "{\"role\":\"assistant\",\"content\":[{\"type\":\"thinking\",\"thinking\":\"先想一下\",\"signature\":\"sig\"},{\"type\":\"tool_use\",\"id\":\"call_1\",\"name\":\"read_file\",\"input\":{\"path\":\"a.txt\"}}]}," +
                "{\"role\":\"user\",\"content\":[{\"type\":\"tool_result\",\"tool_use_id\":\"call_1\",\"content\":\"文件内容\"}]}]," +
                "\"tools\":[{\"name\":\"read_file\",\"description\":\"Read\",\"input_schema\":{\"type\":\"object\"}}]," +
                "\"tool_choice\":{\"type\":\"tool\",\"name\":\"read_file\"}}";
            object converted = ModelProtocol.Request(Parse(sourceJson), ModelProtocol.KimiResponses, "kimi-k3.2-flash");
            Check(Str(Get(Get(converted, "reasoning"), "effort")) == "medium" && Get(converted, "reasoning_effort") == null, "KimiResponses must send reasoning.effort only");
            Check(Get(converted, "temperature") == null && Get(converted, "top_p") == null && Get(converted, "thinking") == null && Get(converted, "max_tokens") == null, "KimiResponses leaked fixed/unsupported params");
            Check(Convert.ToInt64(Get(converted, "max_output_tokens")) == 16000 && Object.Equals(Get(converted, "store"), false), "KimiResponses max_output_tokens / store");
            Check(Str(Get(Get(converted, "prompt_cache_options"), "ttl")) == "1h", "KimiResponses cache ttl");
            Check(Str(Get(converted, "tool_choice")) == "auto", "KimiResponses tool_choice must fall back to auto");
            Check(Str(Get(converted, "instructions")) == "Be concise", "KimiResponses system instructions");
            var tools = ModelProtocol.Items(Get(converted, "tools")).ToList();
            Check(tools.Count == 1 && Str(Get(tools[0], "type")) == "function" && Get(tools[0], "name") != null && Get(tools[0], "parameters") != null && Get(tools[0], "function") == null, "KimiResponses flat tool definition");
            var input = ModelProtocol.Items(Get(converted, "input")).ToList();
            Check(input.Any(x => Str(Get(x, "type")) == "reasoning") &&
                input.Any(x => Str(Get(x, "type")) == "function_call" && Str(Get(x, "call_id")) == "call_1") &&
                input.Any(x => Str(Get(x, "type")) == "function_call_output" && Str(Get(x, "call_id")) == "call_1" && Str(Get(x, "output")) == "文件内容"), "KimiResponses input replay items");
            // Function call order: reasoning -> function_call -> function_call_output
            int rIdx = input.FindIndex(x => Str(Get(x, "type")) == "reasoning");
            int cIdx = input.FindIndex(x => Str(Get(x, "type")) == "function_call");
            int oIdx = input.FindIndex(x => Str(Get(x, "type")) == "function_call_output");
            Check(rIdx >= 0 && cIdx > rIdx && oIdx > cIdx, "KimiResponses input item order");

            string upstreamJson = "{\"model\":\"kimi-k3.2-flash\",\"status\":\"completed\",\"output\":[" +
                "{\"type\":\"reasoning\",\"id\":\"rs_1\",\"summary\":[{\"type\":\"summary_text\",\"text\":\"思考摘要\"}]}," +
                "{\"type\":\"function_call\",\"id\":\"fc_1\",\"call_id\":\"read_file_0_abc\",\"name\":\"read_file\",\"arguments\":\"{\\\"path\\\":\\\"b.txt\\\"}\"}]," +
                "\"usage\":{\"input_tokens\":100,\"input_tokens_details\":{\"cached_tokens\":20,\"cache_write_tokens\":15},\"output_tokens\":30}}";
            object message = ModelProtocol.Response(Parse(upstreamJson), ModelProtocol.KimiResponses, "kimi-k3.2-flash");
            var blocks = ModelProtocol.Items(Get(message, "content")).ToList();
            Check(blocks.Count == 2 && Str(Get(blocks[0], "type")) == "thinking" && Str(Get(blocks[0], "thinking")) == "思考摘要" &&
                Str(Get(blocks[1], "type")) == "tool_use" && Str(Get(blocks[1], "id")) == "read_file_0_abc" &&
                Str(Get(Get(blocks[1], "input"), "path")) == "b.txt", "KimiResponses response blocks");
            object usage = Get(message, "usage");
            Check(Convert.ToInt64(Get(usage, "input_tokens")) == 65 && Convert.ToInt64(Get(usage, "cache_read_input_tokens")) == 20 &&
                Convert.ToInt64(Get(usage, "cache_creation_input_tokens")) == 15 && Convert.ToInt64(Get(usage, "output_tokens")) == 30, "KimiResponses usage cache split");

            var translator = ProtocolAdapters.Find(ModelProtocol.KimiResponses).CreateStreamTranslator("kimi-k3.2-flash");
            string[] lines = {
                "event: response.created",
                "data: {\"type\":\"response.created\",\"response\":{\"id\":\"r1\",\"model\":\"kimi-k3.2-flash\",\"status\":\"in_progress\"}}",
                "data: {\"type\":\"response.output_item.added\",\"output_index\":0,\"item\":{\"type\":\"reasoning\",\"id\":\"rs_1\"}}",
                "data: {\"type\":\"response.reasoning_summary_text.delta\",\"output_index\":0,\"delta\":\"思考A\"}",
                "data: {\"type\":\"response.reasoning_summary_text.delta\",\"output_index\":0,\"delta\":\"思考B\"}",
                "data: {\"type\":\"response.output_item.done\",\"output_index\":0,\"item\":{\"type\":\"reasoning\",\"id\":\"rs_1\"}}",
                "data: {\"type\":\"response.output_item.added\",\"output_index\":1,\"item\":{\"type\":\"message\",\"id\":\"m1\"}}",
                "data: {\"type\":\"response.output_text.delta\",\"output_index\":1,\"delta\":\"你好\"}",
                "data: {\"type\":\"response.output_item.done\",\"output_index\":1,\"item\":{\"type\":\"message\",\"id\":\"m1\"}}",
                "data: {\"type\":\"response.output_item.added\",\"output_index\":2,\"item\":{\"type\":\"function_call\",\"id\":\"fc_1\",\"call_id\":\"call_x\",\"name\":\"read_file\",\"arguments\":\"\"}}",
                "data: {\"type\":\"response.function_call_arguments.delta\",\"output_index\":2,\"item_id\":\"fc_1\",\"delta\":\"{\\\"path\\\":\\\"a\"}",
                "data: {\"type\":\"response.function_call_arguments.delta\",\"output_index\":2,\"item_id\":\"fc_1\",\"delta\":\".txt\\\"}\"}",
                "data: {\"type\":\"response.function_call_arguments.done\",\"output_index\":2,\"item_id\":\"fc_1\",\"arguments\":\"{\\\"path\\\":\\\"a.txt\\\"}\"}",
                "data: {\"type\":\"response.output_item.done\",\"output_index\":2,\"item\":{\"type\":\"function_call\",\"id\":\"fc_1\",\"call_id\":\"call_x\",\"name\":\"read_file\",\"arguments\":\"{\\\"path\\\":\\\"a.txt\\\"}\"}}",
                "data: {\"type\":\"response.completed\",\"response\":{\"model\":\"kimi-k3.2-flash\",\"status\":\"completed\",\"output\":[{\"type\":\"function_call\",\"call_id\":\"call_x\"}],\"usage\":{\"input_tokens\":100,\"input_tokens_details\":{\"cached_tokens\":20,\"cache_write_tokens\":15},\"output_tokens\":30}}}",
                "data: [DONE]"
            };
            var sse = new StringBuilder();
            foreach (string line in lines) sse.Append(translator.FeedLine(line));
            sse.Append(translator.Finish());
            string text = sse.ToString();
            Check(text.Contains("thinking_delta") && text.Contains("思考A") && text.Contains("text_delta") && text.Contains("input_json_delta") &&
                text.Split(new[] { "event: message_stop" }, StringSplitOptions.None).Length == 2, "KimiResponses stream lifecycle: " + text);
            var parsedEvents = text.Split(new[] { "\n\n" }, StringSplitOptions.RemoveEmptyEntries)
                .Select(b => b.Split(new[] { '\n' }, StringSplitOptions.RemoveEmptyEntries).First(l => l.StartsWith("data: ")))
                .Select(l => Parse(l.Substring(6))).ToList();
            string joinedArgs = String.Join("", parsedEvents
                .Where(ev => Str(Get(Get(ev, "delta"), "type")) == "input_json_delta")
                .Select(ev => Str(Get(Get(ev, "delta"), "partial_json"))));
            Check(joinedArgs == "{\"path\":\"a.txt\"}", "KimiResponses streamed partial_json must not duplicate on done: " + joinedArgs);
            Check(text.Contains("\"stop_reason\":\"tool_use\"") && text.Contains("\"input_tokens\":65") && text.Contains("\"cache_creation_input_tokens\":15"), "KimiResponses stream final usage/reason");
            var parser = new ClaudeStream();
            foreach (string line in text.Split('\n').Where(x => x.StartsWith("data: ")))
                parser.Read("{\"type\":\"stream_event\",\"event\":" + line.Substring(6) + "}");
            Check(parser.HasCompleteModelResponse, "App ClaudeStream must parse KimiResponses SSE");
        }

        private static void KimiResponsesBridge()
        {
            const string sseBody =
                "data: {\"type\":\"response.created\",\"response\":{\"id\":\"r1\",\"model\":\"kimi-k3.2-flash\"}}\n\n" +
                "data: {\"type\":\"response.output_item.added\",\"output_index\":0,\"item\":{\"type\":\"message\",\"id\":\"m1\"}}\n\n" +
                "data: {\"type\":\"response.output_text.delta\",\"output_index\":0,\"delta\":\"OK\"}\n\n" +
                "data: {\"type\":\"response.output_item.done\",\"output_index\":0,\"item\":{\"type\":\"message\",\"id\":\"m1\"}}\n\n" +
                "data: {\"type\":\"response.completed\",\"response\":{\"model\":\"kimi-k3.2-flash\",\"status\":\"completed\",\"output\":[{\"type\":\"message\"}],\"usage\":{\"input_tokens\":12,\"input_tokens_details\":{\"cached_tokens\":2,\"cache_write_tokens\":4},\"output_tokens\":3}}}\n\n";
            using (var server = new Server(sseBody, 200, "text/event-stream"))
            using (var bridge = ModelProtocolBridge.Start(Profile(server.Url + "/v1/responses", ModelProtocol.KimiResponses, false).CliEnvironment(), CancellationToken.None))
            {
                string reply = Post(bridge.Environment["ANTHROPIC_BASE_URL"] + "/v1/messages", bridge.Environment["ANTHROPIC_AUTH_TOKEN"], RequestJson);
                Check(reply.Contains("\"text\":\"OK\"") && reply.Contains("event: message_stop"), "KimiResponses streaming bridge SSE");
                server.Work.GetAwaiter().GetResult();
                Check(server.Header.StartsWith("POST /gateway/v1/responses "), "KimiResponses bridge must POST to /responses, got: " + server.Header);
                var sent = Parse(server.Body);
                Check(Object.Equals(Get(sent, "stream"), true) && Get(sent, "input") != null && Get(sent, "messages") == null, "KimiResponses bridge sent non-Responses body");
            }
            using (var server = new Server(Upstream(ModelProtocol.Responses, false), 200))
            using (var bridge = ModelProtocolBridge.Start(Profile(server.Url, ModelProtocol.KimiResponses, false).CliEnvironment(), CancellationToken.None))
            {
                string nonStreamJson = "{\"model\":\"ignored\",\"max_tokens\":64,\"stream\":false,\"messages\":[{\"role\":\"user\",\"content\":\"hi\"}]}";
                string reply = Post(bridge.Environment["ANTHROPIC_BASE_URL"] + "/v1/messages", bridge.Environment["ANTHROPIC_AUTH_TOKEN"], nonStreamJson);
                Check(reply.Contains("\"text\":\"OK\"") && !reply.Contains("event:"), "KimiResponses non-stream bridge JSON");
                server.Work.GetAwaiter().GetResult();
                Check(server.Header.StartsWith("POST /gateway/v1/responses ") && !Get(Parse(server.Body), "stream").Equals(true), "KimiResponses non-stream endpoint/body");
            }
            // Gateway-style check on a NON-official URL (127.0.0.1 mock relay): generic Chat Completions profile,
            // model ID alone routes the request to Kimi native /responses with Responses payload.
            using (var server = new Server(sseBody, 200, "text/event-stream"))
            {
                var env = new Dictionary<string, string> {
                    { "ANTHROPIC_BASE_URL", server.Url + "/v1/chat/completions" },
                    { "ANTHROPIC_MODEL", "kimi-k3.2-flash" },
                    { "ANTHROPIC_AUTH_TOKEN", "test-key" },
                    { "CLAUDEUI_API_PROTOCOL", ModelProtocol.Chat },
                    { "CLAUDEUI_CONFIGURED_PROTOCOL", ModelProtocol.Chat },
                    { "CLAUDEUI_API_AUTH", ModelProfile.Bearer }
                };
                using (var bridge = ModelProtocolBridge.Start(env, CancellationToken.None))
                {
                    Check(bridge != null, "Bridge must start for generic Chat profile");
                    string reply = Post(bridge.Environment["ANTHROPIC_BASE_URL"] + "/v1/messages", bridge.Environment["ANTHROPIC_AUTH_TOKEN"],
                        "{\"model\":\"kimi-k3.2-flash\",\"max_tokens\":64,\"stream\":true,\"output_config\":{\"effort\":\"high\"},\"messages\":[{\"role\":\"user\",\"content\":\"hi\"}]}");
                    Check(reply.Contains("\"text\":\"OK\"") && reply.Contains("event: message_stop"), "Gateway bridge SSE reply");
                    server.Work.GetAwaiter().GetResult();
                    Check(server.Header.StartsWith("POST /gateway/v1/responses "), "Model-ID-only route on third-party URL must POST to /responses, got: " + server.Header);
                    var sent = Parse(server.Body);
                    Check(Get(sent, "input") != null && Get(sent, "messages") == null && Str(Get(Get(sent, "reasoning"), "effort")) == "high",
                        "Backend model route must send native Responses payload with reasoning.effort");
                }
            }
        }
        private static void KimiStreamingBridge()
        {
            const string sseBody =
                "data: {\"id\":\"c1\",\"model\":\"kimi-k3.2-flash\",\"choices\":[{\"index\":0,\"delta\":{\"reasoning_content\":\"思考\"},\"finish_reason\":null}]}\n\n" +
                "data: {\"id\":\"c1\",\"model\":\"kimi-k3.2-flash\",\"choices\":[{\"index\":0,\"delta\":{\"content\":\"OK\"},\"finish_reason\":null}]}\n\n" +
                "data: {\"id\":\"c1\",\"model\":\"kimi-k3.2-flash\",\"choices\":[{\"index\":0,\"delta\":{},\"finish_reason\":\"stop\"}],\"usage\":{\"prompt_tokens\":10,\"completion_tokens\":5}}\n\n" +
                "data: [DONE]\n\n";
            using (var server = new Server(sseBody, 200, "text/event-stream"))
            using (var bridge = ModelProtocolBridge.Start(Profile(server.Url, ModelProtocol.Kimi, false).CliEnvironment(), CancellationToken.None))
            {
                var request = (HttpWebRequest)WebRequest.Create(bridge.Environment["ANTHROPIC_BASE_URL"] + "/v1/messages");
                request.Method = "POST"; request.Proxy = null; request.ContentType = "application/json";
                request.Headers["Authorization"] = "Bearer " + bridge.Environment["ANTHROPIC_AUTH_TOKEN"];
                byte[] body = Encoding.UTF8.GetBytes(RequestJson); request.ContentLength = body.Length;
                using (Stream s = request.GetRequestStream()) s.Write(body, 0, body.Length);
                using (var response = (HttpWebResponse)request.GetResponse())
                using (var reader = new StreamReader(response.GetResponseStream()))
                {
                    string text = reader.ReadToEnd();
                    Check(response.ContentType.StartsWith("text/event-stream", StringComparison.OrdinalIgnoreCase), "Streaming bridge content type");
                    Check(text.Contains("thinking_delta") && text.Contains("\"text\":\"OK\"") && text.Contains("event: message_stop"), "Streaming bridge live events: " + text);
                }
                server.Work.GetAwaiter().GetResult();
                Check(server.Header.StartsWith("POST /gateway/v1/chat/completions "), "Kimi bridge upstream path");
                object sent = Parse(server.Body);
                Check(Object.Equals(ModelProtocol.Get(sent, "stream"), true) && ModelProtocol.Get(sent, "stream_options") != null, "Bridge must request upstream stream + usage");
            }
            // Upstream structured error message passthrough (without leaking raw non-structured body)
            using (var server = new Server("{\"error\":{\"message\":\"invalid temperature: only 1 is allowed\"}}", 400))
            using (var bridge = ModelProtocolBridge.Start(Profile(server.Url, ModelProtocol.Kimi, false).CliEnvironment(), CancellationToken.None))
            {
                bool got = false;
                try { Post(bridge.Environment["ANTHROPIC_BASE_URL"] + "/v1/messages", bridge.Environment["ANTHROPIC_AUTH_TOKEN"], RequestJson); }
                catch (WebException ex)
                {
                    got = (int)((HttpWebResponse)ex.Response).StatusCode == 400;
                    using (var reader = new StreamReader(ex.Response.GetResponseStream()))
                        Check(got && reader.ReadToEnd().Contains("invalid temperature: only 1 is allowed"), "Structured upstream error message missing");
                    ex.Response.Close();
                }
                Check(got, "Expected 400 from upstream");
                server.Work.GetAwaiter().GetResult();
            }
        }
        private sealed class StubAdapter : IProtocolAdapter
        {
            public string Id { get { return "stub-custom-vendor"; } }
            public bool SupportsStreaming { get { return false; } }
            public string Endpoint(string url, string model) { return url + "/custom"; }
            public object BuildRequest(object source, string model, bool stream) { return ModelProtocol.Obj("customModel", model, "customStream", stream); }
            public object BuildResponse(object source, string model) { return ModelProtocol.Obj("customReply", ModelProtocol.Get(source, "answer")); }
            public IProtocolStreamTranslator CreateStreamTranslator(string model) { throw new NotSupportedException(); }
        }
        private static void CustomAdapterRegistration()
        {
            ModelProtocol.RegisterAdapter(new StubAdapter());
            Check(ModelProtocol.IsSupportedProtocol("stub-custom-vendor") &&
                ModelProtocol.Endpoint("https://stub.example", "stub-custom-vendor", "m") == "https://stub.example/custom" &&
                ModelProtocol.Str(ModelProtocol.Get(ModelProtocol.Request(Parse("{}"), "stub-custom-vendor", "m"), "customModel")) == "m" &&
                ModelProtocol.Str(ModelProtocol.Get(ModelProtocol.Response(Parse("{\"answer\":42}"), "stub-custom-vendor", "m"), "customReply")) == "42", "Custom vendor adapter registration failed");
        }
        // Opt-in live test against the saved kimi-k3.2-flash profile (never run by default suites).
        private static void LiveKimi()
        {
            string root = Path.GetFullPath(Path.Combine(System.Environment.CurrentDirectory));
            string statePath = Path.Combine(root, "Data", "state.json");
            if (!File.Exists(statePath)) statePath = Path.Combine(root, "..", "Data", "state.json");
            root = Path.GetDirectoryName(Path.GetDirectoryName(statePath));
            var serializer = ModelProtocol.Json();
            var rootMap = (IDictionary<string, object>)serializer.DeserializeObject(File.ReadAllText(statePath));
            var profiles = serializer.Deserialize<List<ModelProfile>>(serializer.Serialize(ModelProtocol.Get(rootMap, "ModelProfiles")));
            var rates = serializer.Deserialize<List<RequestRate>>(serializer.Serialize(ModelProtocol.Get(rootMap, "RequestRates")));
            ModelProfile profile = profiles.First(p => p.ModelId == "kimi-k3.2-flash");
            string checkProtocol = ProtocolAdapters.ResolveRoute(ModelProtocol.Resolve(profile.ApiProtocol, ModelProtocol.Normalize(profile.BaseUrl)),
                ModelProtocol.Normalize(profile.BaseUrl), profile.ModelId);
            Console.WriteLine("LIVE ROUTE protocol=" + checkProtocol + " endpoint=" +
                ModelProtocol.Endpoint(ModelProtocol.Normalize(profile.BaseUrl), checkProtocol, profile.ModelId));
            Check(checkProtocol == ModelProtocol.KimiResponses, "Live Kimi Responses profile must route to KimiResponses adapter, got " + checkProtocol);
            var cli = CliInstallation.Find(null, root);
            Check(cli != null, "Local Claude CLI not found");
            string baseDir = Path.Combine(Path.GetTempPath(), "ClaudeUI-live-kimi-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(baseDir);
            try
            {
                var probeRows = new List<RequestStat>();
                string probeFail = ModelProfileProbe.RunAsync(new CliRunner(), cli, baseDir, Path.Combine(baseDir, "probe-cfg"), profile,
                    new CancellationTokenSource(TimeSpan.FromSeconds(90)).Token, rows => probeRows.AddRange(rows)).GetAwaiter().GetResult();
                Check(probeFail == null, "Live probe failed: " + probeFail);
                RequestRate rate = rates.First(x => x.Model == "kimi-k3.2-flash");
                foreach (var r in probeRows.Where(x => x.Model == "kimi-k3.2-flash"))
                {
                    decimal cost = (r.Input ?? 0) * rate.Input / rate.Unit + (r.CacheRead ?? 0) * rate.CacheRead / rate.Unit +
                        (r.CacheWrite ?? 0) * rate.CacheWrite / rate.Unit + (r.Output ?? 0) * rate.Output / rate.Unit;
                    Console.WriteLine("LIVE PROBE USAGE model=" + r.Model + " input=" + r.Input + " cacheRead=" + r.CacheRead + " cacheWrite=" + r.CacheWrite + " output=" + r.Output +
                        " computedCost=" + cost.ToString("F8") + " " + rate.Currency + " status=" + r.PricingStatus);
                    Check(r.Input.HasValue && r.Output.HasValue && r.Input.Value >= 0 && r.Output.Value > 0 && cost >= 0, "Live usage fields incomplete");
                }

                string work = Path.Combine(baseDir, "ws"); Directory.CreateDirectory(work);
                File.WriteAllText(Path.Combine(work, "hint.txt"), "口令是 KIMI_NATIVE_OK_7788");
                using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(120)))
                using (var bridge = ModelProtocolBridge.Start(profile.CliEnvironment(), cts.Token))
                {
                    bridge.Environment["CLAUDE_CONFIG_DIR"] = Path.Combine(baseDir, "tool-cfg");
                    bridge.Environment["CLAUDE_CODE_MAX_RETRIES"] = "2";
                    var times = new List<DateTime>(); var types = new List<string>(); string finalResult = null; int messageStarts = 0;
                    var args = new[] { "--print", "--output-format", "stream-json", "--verbose", "--include-partial-messages", "--effort", "low",
                        "--model", "kimi-k3.2-flash", "--tools", "Read", "--allowedTools", "Read", "--max-turns", "4", "--no-session-persistence",
                        "请先读取当前目录下 hint.txt 的内容，然后用一句话告诉我里面写的口令。" };
                    int exit = new CliRunner().RunAsync(cli, work, args, null, delegate(string line, bool err)
                    {
                        if (err || String.IsNullOrWhiteSpace(line)) return;
                        var obj = ModelProtocol.Json().DeserializeObject(line) as IDictionary<string, object>;
                        if (obj == null) return;
                        string t = ModelProtocol.Str(ModelProtocol.Get(obj, "type"));
                        if (t == "stream_event")
                        {
                            times.Add(DateTime.UtcNow);
                            var ev = ModelProtocol.Get(obj, "event");
                            string et = ModelProtocol.Str(ModelProtocol.Get(ev, "type"));
                            string inner = et == "content_block_delta" ? ModelProtocol.Str(ModelProtocol.Get(ModelProtocol.Get(ev, "delta"), "type")) : et;
                            types.Add(inner);
                            if (et == "message_start") messageStarts++;
                        }
                        else if (t == "result") finalResult = ModelProtocol.Str(ModelProtocol.Get(obj, "result"));
                    }, cts.Token, bridge.Environment).GetAwaiter().GetResult();
                    Console.WriteLine("LIVE TOOL TURNS exit=" + exit + " messageStarts=" + messageStarts + " textDeltas=" + types.Count(e => e == "text_delta") +
                        " thinkingDeltas=" + types.Count(e => e == "thinking_delta") +
                        " arrivalWindowMs=" + (times.Count > 1 ? (times.Last() - times[0]).TotalMilliseconds.ToString("F0") : "0"));
                    Console.WriteLine("LIVE FINAL: " + finalResult);
                    Check(exit == 0 && (finalResult ?? "").Contains("KIMI_NATIVE_OK_7788"), "Live tool answer mismatch");
                    Check(messageStarts >= 2 && types.Count(e => e == "text_delta") >= 1 && types.Count(e => e == "thinking_delta") >= 1, "Expected multi-turn and live text/thinking deltas");
                }
                // Gateway check on live API: same model saved with generic Chat Completions must still hit native /v1/responses.
                var chatClone = serializer.Deserialize<ModelProfile>(serializer.Serialize(profile));
                chatClone.ApiProtocol = ModelProtocol.Chat;
                chatClone.BaseUrl = "https://api.moonshot.cn/v1/chat/completions";
                var chatProbeRows = new List<RequestStat>();
                string chatProbeFail = ModelProfileProbe.RunAsync(new CliRunner(), cli, baseDir, Path.Combine(baseDir, "probe-cfg-chat"), chatClone,
                    new CancellationTokenSource(TimeSpan.FromSeconds(90)).Token, rows => chatProbeRows.AddRange(rows)).GetAwaiter().GetResult();
                Check(chatProbeFail == null && chatProbeRows.Any(r => r.Output > 0), "Live Chat-configured Kimi probe must succeed via native Responses: " + chatProbeFail);
                Console.WriteLine("LIVE CHAT-CONFIG PROBE routed OK via native Responses, rows=" + chatProbeRows.Count);
                Console.WriteLine("PASS live Kimi native probe, CNY billing, Preserved Thinking tool round-trip and live streaming.");
            }
            finally { try { Directory.Delete(baseDir, true); } catch { } }
        }
        private static void Cancellation()
        {
            using (var cancellation = new CancellationTokenSource())
            using (var bridge = ModelProtocolBridge.Start(Profile("http://127.0.0.1:1", ModelProtocol.Chat, false).CliEnvironment(), cancellation.Token))
            {
                string url = bridge.Environment["ANTHROPIC_BASE_URL"];
                cancellation.Cancel(); bool stopped = false;
                try { Post(url + "/v1/messages", bridge.Environment["ANTHROPIC_AUTH_TOKEN"], RequestJson); }
                catch (WebException) { stopped = true; }
                Check(stopped, "Bridge listener survived cancellation");
            }
        }
    }
}
