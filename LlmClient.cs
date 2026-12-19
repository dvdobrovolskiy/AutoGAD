// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2026 Dmitriy Dobrovolskiy dima@dobrovolskiy.com

using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

#if REVITGAD
namespace RevitGAD
#else
namespace AutoGAD
#endif
{
    /// <summary>
    /// One LLM turn. The agent speaks the Anthropic Messages shape everywhere (system blocks,
    /// tool_use / tool_result blocks, usage.input_tokens...); a client either sends that as-is
    /// (<see cref="ClaudeClient"/>) or translates it (<see cref="OpenAiClient"/>).
    /// </summary>
    public interface ILlmClient
    {
        int RetryCount => 0;
        Task<JsonObject> CreateMessageAsync(JsonArray system, JsonArray messages, JsonArray tools, CancellationToken cancellationToken = default);
    }

    public static class LlmClient
    {
        public static ILlmClient Create(Config cfg) =>
            cfg.IsOpenAi ? (ILlmClient)new OpenAiClient(cfg) : new ClaudeClient(cfg);

        // Keep private proxy hosts, URLs, keys and provider prose out of diagnostics sent to the collector.
        internal static string EndpointKind(Config cfg)
        {
            if (!cfg.IsOpenAi) return "anthropic";
            if (!Uri.TryCreate(cfg.OpenAiBaseUrl, UriKind.Absolute, out var u)) return "invalid";
            return u.Host switch { "api.openai.com" => "openai", "openrouter.ai" => "openrouter",
                _ => u.IsLoopback ? "local" : "custom" };
        }

        internal static string Category(Exception ex)
        {
            if (ex is TimeoutException) return "timeout";
            if (ex is OperationCanceledException) return "cancelled";
            if (ex is HttpRequestException) return "network";
            if (ex is not LlmApiException api) return "exception";
            string text = api.Detail.ToLowerInvariant();
            if (api.NotApi || text.Contains("<html")) return "invalid_response";
            if (text.Contains("quota") || text.Contains("credit") || text.Contains("billing")) return "quota";
            if (api.Status == 404 && text.Contains("model")) return "model_unavailable";
            if (api.Status == 400 && (text.Contains("tool_choice") || text.Contains("function calling") ||
                text.Contains("tools are not supported"))) return "tools_unsupported";
            if (api.Status == 400 && text.Contains("context")) return "context";
            return api.Status switch {
                200 => "invalid_response", 400 => "request", 401 => "authentication", 402 => "quota",
                403 => "permission", 404 or 405 => "route_or_model", 429 => "rate_limit",
                >= 500 => "upstream", _ => "api"
            };
        }

        // A setup check must never follow a redirect with provider credentials.
        private static readonly HttpClient Probe = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
        {
            Timeout = TimeSpan.FromSeconds(15), MaxResponseContentBufferSize = 8 * 1024 * 1024
        };

        public static string EndpointProblem(string root)
        {
            if (!Uri.TryCreate(root, UriKind.Absolute, out var u) || (u.Scheme != "https" && u.Scheme != "http")
                || u.UserInfo.Length != 0 || u.Query.Length != 0 || u.Fragment.Length != 0)
                return "Enter an HTTP or HTTPS API base URL without credentials, query or fragment.";
            if (Regex.IsMatch(u.AbsolutePath, @"/(models|messages|responses|completions)/?$", RegexOptions.IgnoreCase))
                return "Enter the API root, without a model list or generation endpoint. This client appends /chat/completions.";
            if (u.Host.Equals("api.openai.com", StringComparison.OrdinalIgnoreCase) && u.AbsolutePath.TrimEnd('/') != "/v1")
                return "Use https://api.openai.com/v1 as the OpenAI API root.";
            if (u.Host.Equals("openrouter.ai", StringComparison.OrdinalIgnoreCase) && u.AbsolutePath.TrimEnd('/') != "/api/v1")
                return "Use https://openrouter.ai/api/v1 as the OpenRouter API root.";
            return null;
        }

        // Catalog availability does not guarantee generation permission or credit.
        public static async Task<string> ValidateKeyAsync(string provider, string key, string baseUrl, string model = null)
        {
            bool openai = Config.NormalizeProvider(provider) == Config.ProviderOpenAi;
            string root = openai ? Config.NormalizeBaseUrl(baseUrl ?? Config.DefaultOpenAiBaseUrl) : "https://api.anthropic.com/v1";
            if (string.IsNullOrWhiteSpace(key) || key.Contains('\r') || key.Contains('\n')) return "Enter a valid API key.";
            string problem = EndpointProblem(root) ?? LlmErrors.Plain(LlmErrors.KeyMismatch(provider, key, root));
            if (problem != null) return problem;
            model = model?.Trim();
            if (model != null && (model.Length == 0 || model.Length > 256 || Regex.IsMatch(model, @"[\x00-\x1f]")))
                return "Enter a valid model ID.";
            bool single = !openai && model != null;
            string url = root + "/models" + (single ? "/" + Uri.EscapeDataString(model) : "");
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            if (openai) req.Headers.TryAddWithoutValidation("Authorization", "Bearer " + key);
            else
            {
                req.Headers.Add("x-api-key", key);
                req.Headers.Add("anthropic-version", "2023-06-01");
            }
            using var resp = await Probe.SendAsync(req).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                return (int)resp.StatusCode switch
                {
                    401 => "Authentication failed (401). Check the key and selected provider.",
                    403 => "Model lookup denied (403). Check project permissions and provider access.",
                    404 when single => "Model unavailable (404). Verify the Anthropic model ID and access.",
                    404 or 405 => "Model unverified. Check the API root. This service may not support GET /models.",
                    429 => "Model lookup rate limited (429). Try again later.",
                    _ => "Model unverified. The model endpoint returned HTTP " + (int)resp.StatusCode + "."
                };

            JsonObject obj;
            try { obj = JsonNode.Parse(await resp.Content.ReadAsStringAsync().ConfigureAwait(false)) as JsonObject; }
            catch (System.Text.Json.JsonException) { obj = null; }
            if (obj == null) return "Model unverified. The endpoint returned a web page or malformed JSON. Check the API root.";
            if (single) return !string.IsNullOrEmpty(BlockStr(obj, "id")) ? null : "Invalid model response. Check the provider.";
            if (obj["data"] is not JsonArray list || list.Count == 0)
                return "Model unverified. The model list is missing or empty.";
            foreach (var item in list)
            {
                string id = BlockStr(item, "id");
                if (string.IsNullOrEmpty(id) || (model != null && id != model)) continue;
                if (item["supported_parameters"] is JsonArray parameters && parameters.Count > 0)
                {
                    foreach (var parameter in parameters)
                        if (parameter?.ToString() == "tools") return null;
                    return "This model does not advertise tool calling. Select a model with tools support.";
                }
                return null;
            }
            if (model != null && new Uri(root).Host == "openrouter.ai" && !model.Contains('/'))
                return "Use an OpenRouter model ID with its provider prefix, for example openai/" + model + ".";
            return "Selected model not listed. Check its exact ID, provider and access. Some servers omit aliases.";
        }

        // Only retry an explicit transient rejection, before consuming any successful response.
        internal static async Task<bool> RetryBusyAsync(HttpResponseMessage response, string message, CancellationToken token)
        {
            if ((int)response.StatusCode is not (429 or 503 or 529)) return false;
            if (Regex.IsMatch(message ?? "", "insufficient.quota|billing|credit|balance|daily.limit", RegexOptions.IgnoreCase)) return false;
            var retry = response.Headers.RetryAfter;
            var wait = retry?.Delta ?? (retry?.Date - DateTimeOffset.UtcNow) ?? TimeSpan.FromSeconds(1);
            if (wait > TimeSpan.FromSeconds(5)) return false;
            await Task.Delay(wait < TimeSpan.Zero ? TimeSpan.Zero : wait, token).ConfigureAwait(false);
            return true;
        }

        /// <summary>
        /// Both APIs reject a conversation in which a tool call has no result right after it, and they keep
        /// rejecting it on every later question. A turn that broke off between the call and its result (a failed
        /// request, an exception) leaves exactly that behind, so the gap is closed with a result saying so.
        /// Returns the number of assistant turns repaired.
        /// </summary>
        public static int RepairHistory(JsonArray history)
        {
            int repaired = 0;
            for (int i = 0; i < history.Count; i++)
            {
                var msg = history[i] as JsonObject;
                if (Role(msg) != "assistant" || !(msg["content"] is JsonArray blocks)) continue;
                var open = new List<string>();
                foreach (var b in blocks)
                    if (BlockStr(b, "type") == "tool_use" && BlockStr(b, "id") is string id) open.Add(id);
                if (open.Count == 0) continue;

                var next = i + 1 < history.Count ? history[i + 1] as JsonObject : null;
                JsonArray answers = Role(next) == "user" ? next["content"] as JsonArray : null;
                if (answers != null)
                    foreach (var b in answers)
                        if (BlockStr(b, "type") == "tool_result") open.Remove(BlockStr(b, "tool_use_id"));
                if (open.Count == 0) continue;

                if (answers == null && Role(next) == "user")
                {
                    // a plain-text question follows: it becomes a block so the results can stand in front of it
                    answers = new JsonArray { new JsonObject { ["type"] = "text", ["text"] = BlockStr(next, "content") ?? "" } };
                    next["content"] = answers;
                }
                if (answers == null)
                {
                    answers = new JsonArray();
                    history.Insert(i + 1, new JsonObject { ["role"] = "user", ["content"] = answers });
                }
                for (int k = 0; k < open.Count; k++)
                    answers.Insert(k, new JsonObject
                    {
                        ["type"] = "tool_result",
                        ["tool_use_id"] = open[k],
                        ["content"] = "Error: the turn was interrupted before this result was recorded; the tool may or may not have run. " +
                                      "Check the drawing before repeating the action.",
                        ["is_error"] = true
                    });
                repaired++;
            }
            return repaired;
        }

        private static string Role(JsonObject msg) => BlockStr(msg, "role");

        private static string BlockStr(JsonNode node, string key)
        {
            try { return (node as JsonObject)?[key]?.GetValue<string>(); } catch { return null; }
        }
    }

    /// <summary>
    /// OpenAI-compatible Chat Completions client (OpenAI, OpenRouter, any server exposing
    /// POST {baseUrl}/chat/completions). Translates the agent's Anthropic-shaped history and tools
    /// into the OpenAI shape and the response back, so the agent loop is provider-agnostic.
    /// </summary>
    public class OpenAiClient : ILlmClient
    {
        // No overall timeout: a streamed reply may run for as long as it keeps coming. What gets cut is silence.
        private static readonly HttpClient Http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        public int RetryCount { get; private set; }
        private readonly TimeSpan _requestTimeout;
        private static readonly string ProductName = typeof(LlmClient).Assembly.GetName().Name;
        private static readonly TimeSpan IdleTimeout = TimeSpan.FromMinutes(10);

        private readonly Config _cfg;
        private readonly bool _openRouter;
        private readonly string _api;   // name used in error messages
        private bool _noReasoning;      // server rejected reasoning_effort → stop sending it
        private bool _useMaxTokens;     // "max_tokens" (compatible servers) vs "max_completion_tokens" (OpenAI)
        private bool _stream;           // read the reply as server-sent events; off once a server refused that
        private bool _cacheControl;     // Anthropic models behind OpenRouter cache only what is marked for it
        private bool _promptCacheKey;   // api.openai.com: one key per conversation routes all its requests to the same cache

        public OpenAiClient(Config cfg) : this(cfg, TimeSpan.FromMinutes(10)) { }

        internal OpenAiClient(Config cfg, TimeSpan requestTimeout)
        {
            _requestTimeout = requestTimeout;
            _cfg = cfg;
            string host = (cfg.OpenAiBaseUrl ?? "").ToLowerInvariant();
            _openRouter = host.Contains("openrouter.ai");
            _api = _openRouter ? "OpenRouter" : "OpenAI-compatible";
            _useMaxTokens = !host.Contains("api.openai.com");
            _stream = cfg.Stream;
            _cacheControl = _openRouter && (cfg.Model ?? "").StartsWith("anthropic/", StringComparison.OrdinalIgnoreCase);
            _promptCacheKey = host.Contains("api.openai.com");
        }

        public async Task<JsonObject> CreateMessageAsync(JsonArray system, JsonArray messages, JsonArray tools, CancellationToken cancellationToken = default)
        {
            RetryCount = 0;
            string url = Config.NormalizeBaseUrl(_cfg.OpenAiBaseUrl) + "/chat/completions";
            using var deadline = new CancellationTokenSource(_requestTimeout);
            using var request = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
            bool retriedBusy = false, switchedTokens = false;
            for (int attempt = 0; ; attempt++)
            {
                RetryCount = attempt;
                bool stream = _stream;
                var body = BuildBody(system, messages, tools, stream);
                using (var req = new HttpRequestMessage(HttpMethod.Post, url))
                using (var idle = CancellationTokenSource.CreateLinkedTokenSource(request.Token))
                {
                    idle.CancelAfter(IdleTimeout);
                    req.Headers.TryAddWithoutValidation("Authorization", "Bearer " + _cfg.ApiKey);
                    if (_openRouter)
                    {
                        // OpenRouter app attribution: lists AutoGAD on openrouter.ai rankings / model "Apps" tabs
                        req.Headers.TryAddWithoutValidation("HTTP-Referer", "https://dobrovolskiy.com/work/" + ProductName.ToLowerInvariant());
                        req.Headers.TryAddWithoutValidation("X-Title", ProductName);
                    }
                    req.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");

                    try
                    {
                        using (var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, idle.Token).ConfigureAwait(false))
                        {
                            int status = (int)resp.StatusCode;
                            if (resp.IsSuccessStatusCode)
                            {
                                string type = resp.Content.Headers.ContentType?.MediaType ?? "";
                                if (stream && type.IndexOf("event-stream", StringComparison.OrdinalIgnoreCase) >= 0)
                                    return Translate(await ReadStreamAsync(resp, idle).ConfigureAwait(false));
                                // not streaming, or a server that ignores "stream" and answers in one piece
                                return Translate(ParseReply(await resp.Content.ReadAsStringAsync(idle.Token).ConfigureAwait(false), status));
                            }

                            string msg = ErrorMessage(await resp.Content.ReadAsStringAsync(idle.Token).ConfigureAwait(false));
                            // Compatible servers differ in which parameters they accept; adapt and retry once each.
                            if (status == 400 && attempt < 4 && Adapt(msg, stream, ref switchedTokens)) continue;
                            if (!retriedBusy && await LlmClient.RetryBusyAsync(resp, msg, request.Token).ConfigureAwait(false))
                            {
                                retriedBusy = true;
                                continue;
                            }
                            throw new LlmApiException(_api, status, msg);
                        }
                    }
                    catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && idle.IsCancellationRequested)
                    {
                        throw new TimeoutException("The API request exceeded its 10-minute deadline (including streaming and keep-alives). The connection was closed.");
                    }
                }
            }
        }

        /// <summary>A 400 that names a parameter this server does not take: stop sending it. True = worth another try.</summary>
        private bool Adapt(string msg, bool streamed, ref bool switchedTokens)
        {
            bool Has(string word) => msg.IndexOf(word, StringComparison.OrdinalIgnoreCase) >= 0;
            if (streamed && Regex.IsMatch(msg, @"\bstream", RegexOptions.IgnoreCase)) { _stream = false; return true; }
            if (_cacheControl && Has("cache_control")) { _cacheControl = false; return true; }
            if (_promptCacheKey && Has("prompt_cache_key")) { _promptCacheKey = false; return true; }
            // "reasoning_effort is not supported" (OpenAI style), "does not support thinking" (Ollama)
            if (!_noReasoning && (Has("reasoning") || Has("thinking"))) { _noReasoning = true; return true; }
            if (!switchedTokens && (Has("max_tokens") || Has("max_completion_tokens"))) { switchedTokens = true; _useMaxTokens = !_useMaxTokens; return true; }
            return false;
        }

        /// <summary>
        /// Server-sent events → one reply object. The idle clock restarts with every line, keep-alive comments
        /// included, so a slow model is fine and only a silent connection is dropped.
        /// </summary>
        private async Task<JsonObject> ReadStreamAsync(HttpResponseMessage resp, CancellationTokenSource idle)
        {
            var reply = new StreamReply(_api);
            using (var body = await resp.Content.ReadAsStreamAsync(idle.Token).ConfigureAwait(false))
            using (var reader = new StreamReader(body, Encoding.UTF8))
            {
                while (true)
                {
                    idle.CancelAfter(IdleTimeout);
                    string line = await reader.ReadLineAsync(idle.Token).ConfigureAwait(false);
                    if (line == null || !reply.Feed(line)) break;
                }
            }
            return reply.ToReply();
        }

        /// <summary>A 2xx body that is one JSON reply - or is not: a web page behind a wrong base URL, an error wrapped in 200.</summary>
        private JsonObject ParseReply(string txt, int status)
        {
            txt = txt ?? "";
            if (txt.TrimStart().StartsWith("data:", StringComparison.Ordinal))
            {
                // an event stream sent under another content type
                var reply = new StreamReply(_api);
                using (var reader = new StringReader(txt))
                {
                    string line;
                    while ((line = reader.ReadLine()) != null && reply.Feed(line)) { }
                }
                return reply.ToReply();
            }

            JsonObject o = null;
            try { o = JsonNode.Parse(txt) as JsonObject; } catch { }
            if (o == null)
            {
                string head = Regex.Replace(txt, @"\s+", " ").Trim();
                throw new LlmApiException(_api, status, "the reply is not JSON: " + (head.Length > 120 ? head.Substring(0, 120) + "…" : head), notApi: true);
            }
            if (o["choices"] == null && o["error"] != null)
                throw new LlmApiException(_api, ErrorStatus(o["error"], status), ErrorMessage(txt));
            return o;
        }

        /// <summary>HTTP-like code inside an error object ({"error":{"code":429,...}}), else <paramref name="fallback"/>.</summary>
        private static int ErrorStatus(JsonNode error, int fallback)
        {
            try
            {
                var code = (error as JsonObject)?["code"];
                if (code != null && int.TryParse(code.ToString(), out int n) && n >= 400 && n <= 599) return n;
            }
            catch { }
            return fallback;
        }

        /// <summary>Folds Chat Completions stream chunks back into the shape of a reply that came in one piece.</summary>
        private sealed class StreamReply
        {
            private sealed class Call { public string Id, Name; public JsonNode Extra; public readonly StringBuilder Args = new StringBuilder(); }

            private readonly string _api;
            private readonly StringBuilder _text = new StringBuilder(), _refusal = new StringBuilder();
            private readonly List<Call> _calls = new List<Call>();
            private readonly Dictionary<int, Call> _byIndex = new Dictionary<int, Call>();
            private string _model, _finish;
            private JsonObject _usage;
            private bool _any;

            public StreamReply(string api) { _api = api; }

            /// <summary>One line of the stream. False once the server said it is done.</summary>
            public bool Feed(string line)
            {
                // blank separators, ": keep-alive" comments and "event:" lines carry nothing
                if (!line.StartsWith("data:", StringComparison.Ordinal)) return true;
                string data = line.Substring(5).Trim();
                if (data.Length == 0) return true;
                if (data == "[DONE]") return false;

                JsonObject chunk;
                try { chunk = JsonNode.Parse(data) as JsonObject; } catch { return true; }
                if (chunk == null) return true;
                if (chunk["error"] != null)
                    throw new LlmApiException(_api, ErrorStatus(chunk["error"], 500), ErrorMessage(data));

                if (_model == null) _model = Str(chunk, "model");
                if (chunk["usage"] is JsonObject u) _usage = u;
                else if (_usage == null && (chunk["x_groq"] as JsonObject)?["usage"] is JsonObject gu) _usage = gu;

                var choices = chunk["choices"] as JsonArray;
                var choice = choices != null && choices.Count > 0 ? choices[0] as JsonObject : null;
                if (choice == null) return true;
                string finish = Str(choice, "finish_reason");
                if (!string.IsNullOrEmpty(finish)) { _finish = finish; _any = true; }

                var delta = choice["delta"] as JsonObject ?? choice["message"] as JsonObject;
                if (delta == null) return true;
                if (delta["content"] is JsonArray parts)
                {
                    foreach (var p in parts)
                        if (Str(p as JsonObject, "type") == "text") Text(_text, Str(p as JsonObject, "text"));
                }
                else Text(_text, Str(delta, "content"));
                Text(_refusal, Str(delta, "refusal"));

                foreach (var node in delta["tool_calls"] as JsonArray ?? new JsonArray())
                {
                    var tc = node as JsonObject;
                    if (tc == null) continue;
                    var fn = tc["function"] as JsonObject;
                    string id = Str(tc, "id");
                    int index = -1;
                    try { if (tc["index"] != null) index = tc["index"].GetValue<int>(); } catch { }

                    // Pieces of one call share an index and only the first carries the id. Servers that send whole
                    // calls may omit the index or repeat it, so a different id always starts a new call.
                    Call call = null;
                    if (index >= 0) _byIndex.TryGetValue(index, out call);
                    else if (_calls.Count > 0) call = _calls[_calls.Count - 1];
                    if (call == null || (!string.IsNullOrEmpty(id) && call.Id != null && call.Id != id))
                    {
                        call = new Call();
                        _calls.Add(call);
                        if (index >= 0) _byIndex[index] = call;
                    }
                    if (!string.IsNullOrEmpty(id)) call.Id = id;
                    string name = Str(fn, "name");
                    if (!string.IsNullOrEmpty(name)) call.Name = name;
                    if (tc["extra_content"] != null) call.Extra = tc["extra_content"].DeepClone();
                    var args = fn?["arguments"];
                    if (args is JsonValue) call.Args.Append(Str(fn, "arguments"));
                    else if (args != null) call.Args.Append(args.ToJsonString());
                    _any = true;
                }
                return true;
            }

            private void Text(StringBuilder to, string piece)
            {
                if (string.IsNullOrEmpty(piece)) return;
                to.Append(piece);
                _any = true;
            }

            public JsonObject ToReply()
            {
                if (!_any) throw new LlmApiException(_api, 200, "the server closed the stream without an answer");

                var msg = new JsonObject { ["content"] = _text.ToString() };
                if (_refusal.Length > 0) msg["refusal"] = _refusal.ToString();
                if (_calls.Count > 0)
                {
                    var calls = new JsonArray();
                    foreach (var c in _calls)
                    {
                        var call = new JsonObject
                        {
                            ["id"] = c.Id,
                            ["type"] = "function",
                            ["function"] = new JsonObject { ["name"] = c.Name, ["arguments"] = c.Args.ToString() }
                        };
                        if (c.Extra != null) call["extra_content"] = c.Extra.DeepClone();
                        calls.Add(call);
                    }
                    msg["tool_calls"] = calls;
                }
                var reply = new JsonObject
                {
                    ["model"] = _model,
                    ["choices"] = new JsonArray
                    {
                        new JsonObject { ["message"] = msg, ["finish_reason"] = _finish ?? (_calls.Count > 0 ? "tool_calls" : "stop") }
                    }
                };
                if (_usage != null) reply["usage"] = _usage.DeepClone();
                return reply;
            }
        }

        // ---------------------------------------------------------------- request

        private JsonObject BuildBody(JsonArray system, JsonArray messages, JsonArray tools, bool stream)
        {
            var msgs = new JsonArray();

            var sys = new StringBuilder();
            foreach (var b in system)
            {
                string t = Str(b as JsonObject, "text");
                if (!string.IsNullOrEmpty(t)) { if (sys.Length > 0) sys.Append("\n\n"); sys.Append(t); }
            }
            if (sys.Length > 0)
            {
                var sysMsg = new JsonObject { ["role"] = "system" };
                if (_cacheControl) sysMsg["content"] = CachedText(sys.ToString()); else sysMsg["content"] = sys.ToString();
                msgs.Add(sysMsg);
            }

            foreach (var m in messages) TranslateMessage(m as JsonObject, msgs);
            if (_cacheControl) MarkLastUserMessage(msgs);

            var body = new JsonObject
            {
                ["model"] = _cfg.Model,
                ["messages"] = msgs,
                [_useMaxTokens ? "max_tokens" : "max_completion_tokens"] = _cfg.MaxTokens
            };
            if (tools != null && tools.Count > 0)
            {
                var fns = new JsonArray();
                foreach (var t in tools)
                {
                    var tool = t as JsonObject;
                    if (tool == null) continue;
                    fns.Add(new JsonObject
                    {
                        ["type"] = "function",
                        ["function"] = new JsonObject
                        {
                            ["name"] = Str(tool, "name"),
                            ["description"] = Str(tool, "description") ?? "",
                            ["parameters"] = tool["input_schema"]?.DeepClone() ?? new JsonObject { ["type"] = "object" }
                        }
                    });
                }
                body["tools"] = fns;
            }
            if (!_noReasoning) body["reasoning_effort"] = MapEffort(_cfg.Effort);
            if (_promptCacheKey && sys.Length > 0) body["prompt_cache_key"] = CacheKey(system);
            if (_openRouter) body["usage"] = new JsonObject { ["include"] = true };   // returns usage.cost in USD
            if (stream)
            {
                body["stream"] = true;
                body["stream_options"] = new JsonObject { ["include_usage"] = true };   // token counts in the last chunk
            }
            return body;
        }

        // Anthropic models cache nothing unless told where the reusable prefix ends, and through OpenRouter that
        // takes a cache_control mark on a text part. Two marks: the system prompt (instructions + drawing snapshot)
        // and the latest user message, so every tool iteration of a turn re-reads the earlier conversation at the
        // cached price instead of paying for it in full each time.
        private static JsonArray CachedText(string text) => new JsonArray
        {
            new JsonObject { ["type"] = "text", ["text"] = text, ["cache_control"] = new JsonObject { ["type"] = "ephemeral" } }
        };

        /// <summary>
        /// Stable id of a conversation's reusable prefix: the first two system blocks (persona + drawing snapshot).
        /// The later blocks (memory notes, history excerpt) change between turns and are left out. OpenAI uses it
        /// to route every request of the conversation to the same cache, so the tool iterations of a turn hit it.
        /// </summary>
        private static string CacheKey(JsonArray system)
        {
            var sb = new StringBuilder();
            for (int i = 0; i < system.Count && i < 2; i++)
            {
                if (i > 0) sb.Append('\n');
                sb.Append(Str(system[i] as JsonObject, "text"));
            }
            using (var sha = System.Security.Cryptography.SHA1.Create())
            {
                var hash = sha.ComputeHash(Encoding.UTF8.GetBytes(sb.ToString()));
                return ProductName.ToLowerInvariant() + "-" + Convert.ToHexString(hash, 0, 8).ToLowerInvariant();
            }
        }

        private static void MarkLastUserMessage(JsonArray msgs)
        {
            for (int i = msgs.Count - 1; i >= 0; i--)
            {
                var m = msgs[i] as JsonObject;
                if (Str(m, "role") != "user") continue;
                if (m["content"] is JsonValue v) m["content"] = CachedText(v.GetValue<string>());
                else if (m["content"] is JsonArray parts)
                    for (int j = parts.Count - 1; j >= 0; j--)
                        if (parts[j] is JsonObject p && Str(p, "type") == "text")
                        {
                            p["cache_control"] = new JsonObject { ["type"] = "ephemeral" };
                            break;
                        }
                return;
            }
        }

        /// <summary>Anthropic effort levels → OpenAI reasoning_effort (low / medium / high).</summary>
        private static string MapEffort(string effort)
        {
            switch (effort)
            {
                case "low": return "low";
                case "medium": return "medium";
                default: return "high";     // high, xhigh, max
            }
        }

        private static void TranslateMessage(JsonObject m, JsonArray outMsgs)
        {
            if (m == null) return;
            string role = Str(m, "role");
            var content = m["content"];

            if (role == "user")
            {
                if (content is JsonValue v)
                {
                    outMsgs.Add(new JsonObject { ["role"] = "user", ["content"] = v.GetValue<string>() });
                    return;
                }
                var parts = new JsonArray();      // text/image parts that follow the tool results
                int pdfs = 0;
                foreach (var node in content as JsonArray ?? new JsonArray())
                {
                    var block = node as JsonObject;
                    switch (Str(block, "type"))
                    {
                        case "tool_result":
                            {
                                var text = new StringBuilder();
                                var images = new JsonArray();
                                var rc = block["content"];
                                if (rc is JsonValue rv) text.Append(rv.GetValue<string>());
                                else foreach (var rn in rc as JsonArray ?? new JsonArray())
                                    {
                                        var rb = rn as JsonObject;
                                        if (Str(rb, "type") == "text") text.Append(Str(rb, "text"));
                                        else if (Str(rb, "type") == "image") images.Add(ImagePart(rb));
                                    }
                                if (images.Count > 0) text.Append(" [image attached in the next message]");
                                outMsgs.Add(new JsonObject
                                {
                                    ["role"] = "tool",
                                    ["tool_call_id"] = Str(block, "tool_use_id"),
                                    ["content"] = text.ToString()
                                });
                                foreach (var img in images) parts.Add(img.DeepClone());
                                break;
                            }
                        case "text":
                            parts.Add(new JsonObject { ["type"] = "text", ["text"] = Str(block, "text") ?? "" });
                            break;
                        case "image":
                            parts.Add(ImagePart(block));
                            break;
                        case "document":
                            {
                                // PDF → the Chat Completions "file" part (OpenAI, OpenRouter). Servers without file
                                // support answer 400; the error then tells the user what happened.
                                var src = block["source"] as JsonObject;
                                string media = Str(src, "media_type") ?? "application/pdf";
                                parts.Add(new JsonObject
                                {
                                    ["type"] = "file",
                                    ["file"] = new JsonObject
                                    {
                                        ["filename"] = "attachment-" + (++pdfs) + ".pdf",
                                        ["file_data"] = "data:" + media + ";base64," + Str(src, "data")
                                    }
                                });
                                break;
                            }
                    }
                }
                if (parts.Count == 1 && Str(parts[0] as JsonObject, "type") == "text")
                    outMsgs.Add(new JsonObject { ["role"] = "user", ["content"] = Str(parts[0] as JsonObject, "text") });
                else if (parts.Count > 0)
                    outMsgs.Add(new JsonObject { ["role"] = "user", ["content"] = parts });
            }
            else if (role == "assistant")
            {
                var text = new StringBuilder();
                var calls = new JsonArray();
                foreach (var node in content as JsonArray ?? new JsonArray())
                {
                    var block = node as JsonObject;
                    string type = Str(block, "type");
                    if (type == "text") text.Append(Str(block, "text"));
                    else if (type == "tool_use")
                    {
                        var call = new JsonObject
                        {
                            ["id"] = Str(block, "id"),
                            ["type"] = "function",
                            ["function"] = new JsonObject
                            {
                                ["name"] = Str(block, "name"),
                                ["arguments"] = (block["input"] ?? new JsonObject()).ToJsonString()
                            }
                        };
                        // Gemini signs each tool call (extra_content.google.thought_signature) and rejects a history without it
                        if (block[ExtraContent] != null) call["extra_content"] = block[ExtraContent].DeepClone();
                        calls.Add(call);
                    }
                    // thinking / fallback blocks have no OpenAI equivalent and are dropped
                }
                var msg = new JsonObject { ["role"] = "assistant" };
                if (text.Length > 0 || calls.Count == 0) msg["content"] = text.ToString();
                else msg["content"] = null;
                if (calls.Count > 0) msg["tool_calls"] = calls;
                outMsgs.Add(msg);
            }
        }

        /// <summary>
        /// Field on a history tool_use block that carries a Chat Completions tool call's extra_content back to the
        /// server. Not part of Anthropic's format: <see cref="ClaudeClient"/> strips it (<see cref="StripExtraContent"/>).
        /// </summary>
        internal const string ExtraContent = "x_extra_content";

        /// <summary>Removes <see cref="ExtraContent"/> from every tool_use block of a (cloned) history.</summary>
        internal static void StripExtraContent(JsonArray messages)
        {
            foreach (var m in messages)
                if ((m as JsonObject)?["content"] is JsonArray blocks)
                    foreach (var b in blocks)
                        if (b is JsonObject o && o.ContainsKey(ExtraContent)) o.Remove(ExtraContent);
        }

        private static JsonObject ImagePart(JsonObject block)
        {
            var src = block?["source"] as JsonObject;
            string url = Str(src, "type") == "url"
                ? Str(src, "url")
                : "data:" + (Str(src, "media_type") ?? "image/png") + ";base64," + Str(src, "data");
            return new JsonObject { ["type"] = "image_url", ["image_url"] = new JsonObject { ["url"] = url } };
        }

        // ---------------------------------------------------------------- response

        private static JsonObject Translate(JsonObject resp)
        {
            if (resp["choices"] is not JsonArray { Count: > 0 } choices ||
                choices[0] is not JsonObject choice || choice["message"] is not JsonObject msg)
                throw new LlmApiException("OpenAI-compatible", 200, "Missing chat completion message. Check the API root and model.", notApi: true);
            var content = new JsonArray();

            string text = null;
            if (msg?["content"] is JsonValue cv) text = cv.GetValue<string>();
            else if (msg?["content"] is JsonArray ca)
            {
                var sb = new StringBuilder();
                foreach (var p in ca) if (Str(p as JsonObject, "type") == "text") sb.Append(Str(p as JsonObject, "text"));
                text = sb.ToString();
            }
            string refusal = Str(msg, "refusal");
            if (!string.IsNullOrEmpty(refusal)) text = (text ?? "") + refusal;
            if (!string.IsNullOrEmpty(text)) content.Add(new JsonObject { ["type"] = "text", ["text"] = text });

            foreach (var node in msg?["tool_calls"] as JsonArray ?? new JsonArray())
            {
                var tc = node as JsonObject;
                var fn = tc?["function"] as JsonObject;
                string args = Str(fn, "arguments");
                JsonObject input;
                try { input = string.IsNullOrWhiteSpace(args) ? new JsonObject() : JsonNode.Parse(args) as JsonObject ?? new JsonObject(); }
                catch { input = new JsonObject { ["_unparsed_arguments"] = args }; }
                var use = new JsonObject
                {
                    ["type"] = "tool_use",
                    ["id"] = Str(tc, "id") ?? "call_" + Guid.NewGuid().ToString("N").Substring(0, 12),
                    ["name"] = Str(fn, "name"),
                    ["input"] = input
                };
                if (tc?["extra_content"] != null) use[ExtraContent] = tc["extra_content"].DeepClone();
                content.Add(use);
            }

            string finish = Str(choice, "finish_reason");
            string stop = finish == "tool_calls" ? "tool_use"
                        : finish == "length" ? "max_tokens"
                        : finish == "content_filter" ? "refusal"
                        : !string.IsNullOrEmpty(refusal) ? "refusal"
                        : "end_turn";

            var result = new JsonObject
            {
                ["content"] = content,
                ["stop_reason"] = stop,
                ["model"] = Str(resp, "model"),
                ["usage"] = TranslateUsage(resp["usage"] as JsonObject)
            };
            if (stop == "refusal")
                result["stop_details"] = new JsonObject { ["type"] = "refusal", ["explanation"] = refusal ?? "content filter" };
            return result;
        }

        /// <summary>
        /// Chat Completions usage → Anthropic-shaped counts. Servers report the prompt cache differently: OpenAI /
        /// OpenRouter / Groq in prompt_tokens_details.cached_tokens (OpenRouter adds cache_write_tokens), DeepSeek as
        /// prompt_cache_hit_tokens / prompt_cache_miss_tokens at the top level, LiteLLM and other Anthropic proxies as
        /// cache_read_input_tokens / cache_creation_input_tokens. prompt_tokens includes the cached part everywhere,
        /// so the uncached input is what is left after taking it out.
        /// </summary>
        internal static JsonObject TranslateUsage(JsonObject u)
        {
            var details = u?["prompt_tokens_details"] as JsonObject;
            long prompt = First(u, "prompt_tokens", "input_tokens");
            long completion = First(u, "completion_tokens", "output_tokens");
            long cached = First(details, "cached_tokens");
            if (cached == 0) cached = First(u, "prompt_cache_hit_tokens", "cache_read_input_tokens");
            long written = First(details, "cache_write_tokens", "cache_creation_tokens");
            if (written == 0) written = First(u, "cache_creation_input_tokens");
            var usage = new JsonObject
            {
                ["input_tokens"] = Math.Max(0, prompt - cached - written),
                ["output_tokens"] = completion,
                ["cache_read_input_tokens"] = cached,
                ["cache_creation_input_tokens"] = written
            };
            try { if (u?["cost"] != null) usage["cost_usd"] = u["cost"].GetValue<double>(); } catch { }   // OpenRouter
            return usage;
        }

        /// <summary>First numeric value under any of <paramref name="keys"/> (0 when absent or not a number).</summary>
        private static long First(JsonObject o, params string[] keys)
        {
            foreach (var k in keys)
            {
                if (o?[k] == null) continue;
                try { return o[k].GetValue<long>(); } catch { }
                try { return (long)o[k].GetValue<double>(); } catch { }
            }
            return 0;
        }

        // ---------------------------------------------------------------- helpers

        private static string ErrorMessage(string body)
        {
            try
            {
                var j = JsonNode.Parse(body) as JsonObject;
                var err = j?["error"];
                string m = err is JsonObject eo ? Str(eo, "message") : err?.ToString();
                if (!string.IsNullOrEmpty(m)) return m;
            }
            catch { }
            return body;
        }

        private static string Str(JsonObject o, string k)
        {
            try { return o?[k] == null ? null : o[k].GetValue<string>(); } catch { return o?[k]?.ToString(); }
        }

        private static long Long(JsonObject o, string k)
        {
            try { return o?[k] == null ? 0 : o[k].GetValue<long>(); } catch { return 0; }
        }
    }
}
