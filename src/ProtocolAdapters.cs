using System;
using System.Collections.Generic;

namespace ClaudeUI
{
    // Extension point for model/vendor specific protocol adapters.
    // Add a new adapter class and register it via ModelProtocol.RegisterAdapter(...)
    // to support another provider's native API without changing the bridge.
    internal interface IProtocolAdapter
    {
        string Id { get; }
        bool SupportsStreaming { get; }
        string Endpoint(string url, string model);
        object BuildRequest(object source, string model, bool stream);
        object BuildResponse(object source, string model);
        IProtocolStreamTranslator CreateStreamTranslator(string model);
    }

    // Incrementally translates upstream SSE lines ("data: ..." or raw JSON lines)
    // into Anthropic Messages SSE text chunks ready to forward to the CLI.
    internal interface IProtocolStreamTranslator
    {
        string FeedLine(string line);
        string Finish();
    }

    // Backend model route rule: decides which native upstream protocol a model actually uses
    // by model ID alone, regardless of whether the URL is official or a third-party relay.
    internal sealed class ModelRouteRule
    {
        public string Name;
        public Func<string, bool> MatchesModel;
        public string NativeProtocol;
    }

    internal static class ProtocolAdapters
    {
        private static readonly object Sync = new object();
        private static readonly Dictionary<string, IProtocolAdapter> Map =
            new Dictionary<string, IProtocolAdapter>(StringComparer.OrdinalIgnoreCase);
        private static readonly List<ModelRouteRule> Routes = new List<ModelRouteRule>();

        static ProtocolAdapters()
        {
            Register(new LegacyProtocolAdapter(ModelProtocol.Chat));
            Register(new LegacyProtocolAdapter(ModelProtocol.Responses));
            Register(new LegacyProtocolAdapter(ModelProtocol.Gemini));
            Register(new KimiProtocolAdapter());
            Register(new KimiResponsesProtocolAdapter());
            // Kimi models use Kimi native Responses (/v1/responses) on official or third-party URLs alike.
            RegisterRoute("kimi-native", IsKimiModel, ModelProtocol.KimiResponses);
        }

        public static void RegisterRoute(string name, Func<string, bool> modelMatcher, string nativeProtocol)
        {
            if (String.IsNullOrEmpty(name) || modelMatcher == null || String.IsNullOrEmpty(nativeProtocol))
                throw new ArgumentException("路由规则名称、模型匹配器与目标协议不能为空。");
            lock (Sync)
            {
                Routes.RemoveAll(r => String.Equals(r.Name, name, StringComparison.Ordinal));
                Routes.Add(new ModelRouteRule { Name = name, MatchesModel = modelMatcher, NativeProtocol = nativeProtocol });
            }
        }

        public static void UnregisterRoute(string name)
        {
            lock (Sync) Routes.RemoveAll(r => String.Equals(r.Name, name, StringComparison.Ordinal));
        }

        public static void Register(IProtocolAdapter adapter)
        {
            if (adapter == null || String.IsNullOrEmpty(adapter.Id)) throw new ArgumentNullException("adapter");
            lock (Sync) Map[adapter.Id] = adapter;
        }

        public static IProtocolAdapter Find(string protocol)
        {
            if (String.IsNullOrEmpty(protocol)) return null;
            lock (Sync)
            {
                IProtocolAdapter found;
                return Map.TryGetValue(protocol, out found) ? found : null;
            }
        }

        // Gateway-style routing: the client-facing dropdown stays generic (and CLI-facing bridge
        // only speaks standard Anthropic Messages), while the backend route table decides which
        // native upstream protocol the selected model actually uses.
        public static string ResolveRoute(string protocol, string url, string model)
        {
            if (protocol != ModelProtocol.Auto && protocol != ModelProtocol.Anthropic &&
                protocol != ModelProtocol.Chat && protocol != ModelProtocol.Responses)
                return protocol; // Gemini, explicit internal ids and custom adapters are not overridden.
            if (String.IsNullOrWhiteSpace(model)) return protocol;
            if (!String.IsNullOrEmpty(url) && (protocol == ModelProtocol.Anthropic || protocol == ModelProtocol.Auto))
            {
                Uri uri;
                if (Uri.TryCreate(url, UriKind.Absolute, out uri))
                {
                    string path = uri.AbsolutePath.TrimEnd('/');
                    bool anthropicPath = path.IndexOf("/anthropic", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        path.EndsWith("/messages", StringComparison.OrdinalIgnoreCase);
                    if (anthropicPath) return ModelProtocol.Anthropic; // Explicit Anthropic-compatible relay endpoint.
                }
            }

            List<ModelRouteRule> snapshot;
            lock (Sync) snapshot = new List<ModelRouteRule>(Routes);
            foreach (ModelRouteRule rule in snapshot)
            {
                if (rule.MatchesModel(model)) return rule.NativeProtocol;
            }
            return protocol; // Unmatched models keep the configured generic protocol.
        }

        public static bool IsKimiModel(string model)
        {
            if (String.IsNullOrWhiteSpace(model)) return false;
            string m = model.Trim();
            int slash = m.LastIndexOf('/');
            if (slash >= 0 && slash < m.Length - 1) m = m.Substring(slash + 1); // e.g. moonshotai/kimi-...
            return m.StartsWith("kimi-", StringComparison.OrdinalIgnoreCase);
        }
    }

    // Wraps the existing OpenAI/Gemini non-streaming conversion so saved profiles keep their exact behavior.
    internal sealed class LegacyProtocolAdapter : IProtocolAdapter
    {
        public string Id { get; private set; }
        public bool SupportsStreaming { get { return false; } }

        public LegacyProtocolAdapter(string id)
        {
            Id = id;
        }

        public string Endpoint(string url, string model) { return ModelProtocol.LegacyEndpoint(url, Id, model); }
        public object BuildRequest(object source, string model, bool stream) { return ModelProtocol.LegacyRequest(source, Id, model); }
        public object BuildResponse(object source, string model) { return ModelProtocol.LegacyResponse(source, Id, model); }
        public IProtocolStreamTranslator CreateStreamTranslator(string model) { throw new InvalidOperationException("此协议使用兼容封装流式输出。"); }
    }
}
