// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2026 Dmitriy Dobrovolskiy dima@dobrovolskiy.com

using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AutoGAD
{
    /// <summary>
    /// %APPDATA%\AutoGAD\config.json:
    ///   provider          "anthropic" (default) or "openai" (any OpenAI-compatible API: OpenAI, OpenRouter, ...)
    ///   apiKeyEnc         Anthropic key      | model         Anthropic model
    ///   openaiApiKeyEnc   OpenAI-compat key  | openaiModel   OpenAI-compat model | openaiBaseUrl
    ///   openaiPrices      { "<model id>": { "in": USD per 1M input tokens, "out": per 1M output, "cached": per 1M cached input } }
    ///                     user-entered list prices for OpenAI-compatible models the plugin does not know, so the
    ///                     footer of each answer can show the money spent (OpenRouter reports the real cost instead)
    ///   maxTokens, effort, fallbacks (Anthropic only), autoApprove
    ///   stream            OpenAI-compatible replies are read as a stream (default true; false = one blocking reply)
    ///   telemetry         anonymous usage statistics on/off (default on) | installId  random id | telemetryUrl  override
    ///   mcp               local MCP server on/off (default off) | mcpPort (7711) | mcpToken  bearer token, generated
    ///   visualEditing     step through MCP object queries and edits (default on)
    /// Keys are stored DPAPI-encrypted for the current Windows user, never in plain text. A plain-text
    /// "apiKey" (or the installer's apikey.pending file) is migrated to the encrypted field on first read.
    /// If nothing is configured, ANTHROPIC_API_KEY / OPENAI_API_KEY from the environment are used.
    /// </summary>
    public class Config
    {
        public const string ProviderAnthropic = "anthropic";
        public const string ProviderOpenAi = "openai";

        public const string DefaultModel = "claude-opus-5";
        public const string DefaultOpenAiModel = "gpt-5";
        public const string DefaultOpenAiBaseUrl = "https://api.openai.com/v1";
        public const int DefaultMaxTokens = 16000;
        public const string DefaultEffort = "high";

        public static readonly string[] Efforts = { "low", "medium", "high", "xhigh", "max" };
        public static readonly string[] KnownModels = { "claude-opus-5", "claude-fable-5", "claude-sonnet-5", "claude-opus-4-8" };
        public static readonly string[] KnownOpenAiModels =
        {
            "gpt-5", "gpt-5-mini", "gpt-4.1", "o3",
            "openai/gpt-5"   // OpenRouter-style ids
        };
        public static readonly string[] KnownBaseUrls = { DefaultOpenAiBaseUrl, "https://openrouter.ai/api/v1" };

        // ---- stored fields
        public string Provider = ProviderAnthropic;
        public string AnthropicKey, AnthropicKeySource;    // source: "config", "env" or null
        public string OpenAiKey, OpenAiKeySource;
        public string AnthropicModel = DefaultModel;
        public string OpenAiModel = DefaultOpenAiModel;
        public string OpenAiBaseUrl = DefaultOpenAiBaseUrl;
        public int MaxTokens = DefaultMaxTokens;
        public string Effort = DefaultEffort;
        public bool Fallbacks = true;       // server-side refusal fallback (Anthropic only)
        public bool AutoApprove = false;    // skip confirmation dialogs for write tools
        public bool Stream = true;          // OpenAI-compatible: streamed replies survive proxies that cut silent connections
        public bool Telemetry = true;       // anonymous usage statistics (see Telemetry.cs for what is and is not sent)
        public string InstallId = "";       // random id created on first load; the only thing that ties events together
        public string TelemetryUrl = "";    // empty = Telemetry.DefaultUrl
        public bool Mcp = false;
        private const bool DefaultVisualEditing = true;
        public bool VisualEditing = DefaultVisualEditing;
        public int McpPort = McpServer.DefaultPort;
        public Dictionary<string, ModelPrice> OpenAiPrices = new Dictionary<string, ModelPrice>(StringComparer.OrdinalIgnoreCase);
        public string McpToken = "";        // bearer token the client must send; generated on first load

        // ---- views of the ACTIVE provider (what the rest of the plugin uses)
        /// <summary>USD per 1M tokens, entered by the user for one OpenAI-compatible model id.</summary>
        public class ModelPrice
        {
            public double In, Out, Cached;   // Cached = cached (prompt-cache hit) input tokens; 0 = same as In

            public double Cost(long input, long output, long cacheRead, long cacheWrite)
            {
                double cached = Cached > 0 ? Cached : In;
                // OpenAI-compatible APIs charge no premium for writing the cache: written tokens cost the input price
                return (input * In + output * Out + cacheRead * cached + cacheWrite * In) / 1e6;
            }

            public JsonObject ToJson() => new JsonObject { ["in"] = In, ["out"] = Out, ["cached"] = Cached };

            public static ModelPrice FromJson(JsonObject o)
            {
                if (o == null) return null;
                var p = new ModelPrice { In = Dbl(o, "in"), Out = Dbl(o, "out"), Cached = Dbl(o, "cached") };
                return p.In > 0 || p.Out > 0 ? p : null;
            }

            private static double Dbl(JsonObject o, string k)
            {
                try { return o?[k] == null ? 0 : o[k].GetValue<double>(); } catch { return 0; }
            }
        }

        /// <summary>The user-entered price for a model id (exact, case-insensitive; an OpenRouter "vendor/" prefix may be omitted in the table), or null.</summary>
        public ModelPrice PriceFor(string model)
        {
            if (string.IsNullOrWhiteSpace(model) || OpenAiPrices.Count == 0) return null;
            model = model.Trim();
            if (OpenAiPrices.TryGetValue(model, out var p)) return p;
            int slash = model.IndexOf('/');
            if (slash >= 0 && OpenAiPrices.TryGetValue(model.Substring(slash + 1), out p)) return p;
            return null;
        }

        public bool IsOpenAi => Provider == ProviderOpenAi;
        public string ProviderLabel => IsOpenAi ? "OpenAI-compatible" : "Anthropic";
        public string EnvVarName => IsOpenAi ? "OPENAI_API_KEY" : "ANTHROPIC_API_KEY";
        public string ApiKey => IsOpenAi ? OpenAiKey : AnthropicKey;
        public string ApiKeySource => IsOpenAi ? OpenAiKeySource : AnthropicKeySource;
        public string Model => IsOpenAi ? OpenAiModel : AnthropicModel;
        public bool HasApiKey => !string.IsNullOrWhiteSpace(ApiKey);

        public static string NormalizeProvider(string p) =>
            string.Equals(p, ProviderOpenAi, StringComparison.OrdinalIgnoreCase) ? ProviderOpenAi : ProviderAnthropic;

        /// <summary>
        /// True when the base URL was deliberately pointed at some server: not empty, not the stock OpenAI one
        /// and not Anthropic's. The Anthropic endpoint is fixed, so such a URL can only mean OpenAI-compatible.
        /// </summary>
        public static bool IsCustomBaseUrl(string url)
        {
            url = (url ?? "").Trim().TrimEnd('/');
            return url.Length > 0
                && !string.Equals(url, DefaultOpenAiBaseUrl, StringComparison.OrdinalIgnoreCase)
                && url.IndexOf("anthropic.com", StringComparison.OrdinalIgnoreCase) < 0;
        }

        /// <summary>
        /// The API root as the clients need it: no trailing slash, and without the endpoint path that people paste
        /// along with it (".../v1/chat/completions" would otherwise be requested as ".../chat/completions/chat/completions").
        /// </summary>
        public static string NormalizeBaseUrl(string url)
        {
            url = (url ?? "").Trim().TrimEnd('/');
            const string endpoint = "/chat/completions";
            if (url.EndsWith(endpoint, StringComparison.OrdinalIgnoreCase))
                url = url.Substring(0, url.Length - endpoint.Length).TrimEnd('/');
            return url;
        }

        /// <summary>
        /// A key as pasted, minus what comes along from web pages and messengers: surrounding quotes, a "Bearer "
        /// prefix, line breaks, and invisible characters (zero-width space, BOM, no-break space) that make the
        /// HTTP header invalid ("Request headers must contain only ASCII characters").
        /// </summary>
        public static string CleanKey(string key)
        {
            var sb = new System.Text.StringBuilder();
            foreach (char ch in key ?? "")
                if (!char.IsWhiteSpace(ch) && !char.IsControl(ch) && ch != '​' && ch != '‌' && ch != '‍' && ch != '⁠' && ch != '﻿')
                    sb.Append(ch);
            string k = sb.ToString().Trim('"', '\'', '«', '»', '“', '”');
            if (k.StartsWith("Bearer", StringComparison.OrdinalIgnoreCase) && k.Length > 20) k = k.Substring(6);
            return k;
        }

        /// <summary>
        /// What is visibly wrong with a key no matter the service: an address pasted instead of the key, or letters
        /// an HTTP header cannot carry (Cyrillic look-alikes, a placeholder in another language). Null when it looks fine.
        /// </summary>
        public static string KeyProblem(string key)
        {
            key = (key ?? "").Trim();
            if (key.Length == 0) return null;
            if (key.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || key.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
                key.StartsWith("www.", StringComparison.OrdinalIgnoreCase))
                return "The API key field holds a web address, not a key. Open **Settings**: put the address into **Base URL** " +
                       "and paste the key itself (a long string such as `sk-…`, copied from your account's API keys page) into **API key**.";
            foreach (char ch in key)
                if (ch > 126)
                    return "The API key contains the character `" + ch + "`, which no API key has (keys are Latin letters, digits and " +
                           "`-_.`). Copy the key again from the service's website and paste it into **Settings**; if you typed it, " +
                           "check for Cyrillic letters that look like Latin ones.";
            return null;
        }

        /// <summary>Anthropic keys always start with "sk-ant-"; anything else belongs to another API.</summary>
        public static bool LooksLikeAnthropicKey(string key) =>
            (key ?? "").Trim().StartsWith("sk-ant-", StringComparison.Ordinal);

        /// <summary>Plugin version (from the assembly; stamped by make_installer.bat from version.txt).</summary>
        public static string Version
        {
            get
            {
                try { return typeof(Config).Assembly.GetName().Version?.ToString(3) ?? "?"; }
                catch { return "?"; }
            }
        }

        public static string Dir =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "AutoGAD");
        public static string FilePath => Path.Combine(Dir, "config.json");
        public static string PendingKeyPath => Path.Combine(Dir, "apikey.pending");

        /// <summary>Create %APPDATA%\AutoGAD and the memory/history folders so every store is ready on first run.</summary>
        public static void EnsureDirs()
        {
            foreach (var d in new[] { Dir, Path.Combine(Dir, "memory"), Path.Combine(Dir, "memory", "drawings"), Path.Combine(Dir, "history") })
            {
                try { Directory.CreateDirectory(d); } catch { }
            }
        }

        /// <summary>Read the config, creating it from a template if missing. Never returns null; keys may be unset.</summary>
        public static Config Load()
        {
            var c = new Config();
            EnsureDirs();

            JsonObject o = ReadJson();
            if (o == null)
            {
                o = Template();
                TryWrite(o);
            }

            c.Provider = NormalizeProvider(Str(o, "provider", ProviderAnthropic));
            c.AnthropicModel = Str(o, "model", DefaultModel);
            c.OpenAiModel = Str(o, "openaiModel", DefaultOpenAiModel);
            c.OpenAiBaseUrl = NormalizeBaseUrl(Str(o, "openaiBaseUrl", DefaultOpenAiBaseUrl));
            if (c.OpenAiBaseUrl.Length == 0) c.OpenAiBaseUrl = DefaultOpenAiBaseUrl;
            c.MaxTokens = Int(o, "maxTokens", DefaultMaxTokens);
            c.Effort = Str(o, "effort", DefaultEffort);
            if (Array.IndexOf(Efforts, c.Effort) < 0) c.Effort = DefaultEffort;
            c.Fallbacks = Bool(o, "fallbacks", true);
            c.AutoApprove = Bool(o, "autoApprove", false);
            c.Stream = Bool(o, "stream", true);
            c.Telemetry = Bool(o, "telemetry", true);
            c.TelemetryUrl = Str(o, "telemetryUrl", "").Trim();
            c.InstallId = Str(o, "installId", "").Trim();
            c.Mcp = Bool(o, "mcp", false);
            c.VisualEditing = Bool(o, "visualEditing", DefaultVisualEditing);
            c.McpPort = Int(o, "mcpPort", McpServer.DefaultPort);
            if (c.McpPort < 1024 || c.McpPort > 65535) c.McpPort = McpServer.DefaultPort;
            c.McpToken = Str(o, "mcpToken", "").Trim();
            c.OpenAiPrices = ReadPrices(o["openaiPrices"] as JsonObject);
            bool dirty = false;
            if (c.InstallId.Length == 0)
            {
                c.InstallId = Guid.NewGuid().ToString("N");
                o["installId"] = c.InstallId;
                dirty = true;
            }
            if (c.McpToken.Length == 0)
            {
                c.McpToken = McpServer.NewToken();
                o["mcpToken"] = c.McpToken;
                dirty = true;
            }
            if (dirty) TryWrite(o);

            // Installer hand-off (plain file) — may also switch the provider and base URL.
            TakePendingKey(c);

            // Legacy plain-text "apiKey": take it, then re-save encrypted.
            string legacy = Str(o, "apiKey", "");
            if (!string.IsNullOrWhiteSpace(legacy))
            {
                c.AnthropicKey = legacy.Trim();
                c.AnthropicKeySource = "config";
                try { SaveApiKey(c.AnthropicKey, ProviderAnthropic, keepProvider: true); } catch { }
            }

            if (c.AnthropicKey == null) c.AnthropicKey = Decrypt(Str(o, "apiKeyEnc", ""), out c.AnthropicKeySource);
            if (c.OpenAiKey == null) c.OpenAiKey = Decrypt(Str(o, "openaiApiKeyEnc", ""), out c.OpenAiKeySource);

            if (string.IsNullOrWhiteSpace(c.AnthropicKey))
            {
                string env = Environment.GetEnvironmentVariable("ANTHROPIC_API_KEY");
                if (!string.IsNullOrWhiteSpace(env)) { c.AnthropicKey = env.Trim(); c.AnthropicKeySource = "env"; }
            }
            if (string.IsNullOrWhiteSpace(c.OpenAiKey))
            {
                string env = Environment.GetEnvironmentVariable("OPENAI_API_KEY");
                if (!string.IsNullOrWhiteSpace(env)) { c.OpenAiKey = env.Trim(); c.OpenAiKeySource = "env"; }
            }

            // keys saved before CleanKey existed may still carry an invisible character from the clipboard
            c.AnthropicKey = c.AnthropicKey == null ? null : CleanKey(c.AnthropicKey);
            c.OpenAiKey = c.OpenAiKey == null ? null : CleanKey(c.OpenAiKey);
            return c;
        }

        private static Dictionary<string, ModelPrice> ReadPrices(JsonObject o)
        {
            var d = new Dictionary<string, ModelPrice>(StringComparer.OrdinalIgnoreCase);
            if (o == null) return d;
            foreach (var kv in o)
            {
                var p = ModelPrice.FromJson(kv.Value as JsonObject);
                if (p != null && !string.IsNullOrWhiteSpace(kv.Key)) d[kv.Key.Trim()] = p;
            }
            return d;
        }

        /// <summary>Decrypt a stored blob; fails (→ null) if it was written by a different Windows user.</summary>
        private static string Decrypt(string enc, out string source)
        {
            source = null;
            if (string.IsNullOrWhiteSpace(enc)) return null;
            try
            {
                string key = DataProtection.Unprotect(enc);
                if (string.IsNullOrWhiteSpace(key)) return null;
                source = "config";
                return key;
            }
            catch { return null; }
        }

        /// <summary>
        /// The installer drops the key in a plain file: either a bare Anthropic key (old format) or
        /// JSON {"provider":..,"apiKey":..,"baseUrl":..}. Encrypt it into config.json once and delete the file.
        /// </summary>
        private static void TakePendingKey(Config c)
        {
            string text;
            try
            {
                if (!File.Exists(PendingKeyPath)) return;
                text = File.ReadAllText(PendingKeyPath).Trim();
                try { File.Delete(PendingKeyPath); } catch { }
            }
            catch { return; }
            if (text.Length == 0) return;

            string provider = ProviderAnthropic, key = text, baseUrl = null;
            if (text.StartsWith("{", StringComparison.Ordinal))
            {
                try
                {
                    var j = JsonNode.Parse(text) as JsonObject;
                    provider = NormalizeProvider(Str(j, "provider", ProviderAnthropic));
                    key = Str(j, "apiKey", "").Trim();
                    baseUrl = Str(j, "baseUrl", "").Trim();
                }
                catch { return; }
            }
            if (key.Length == 0) return;
            // A custom URL with a non-Anthropic key can only work as OpenAI-compatible, whatever was ticked.
            if (provider == ProviderAnthropic && IsCustomBaseUrl(baseUrl) && !LooksLikeAnthropicKey(key))
                provider = ProviderOpenAi;

            try
            {
                SaveApiKey(key, provider, baseUrl: string.IsNullOrEmpty(baseUrl) ? null : baseUrl);
                c.Provider = provider;
                if (provider == ProviderOpenAi)
                {
                    c.OpenAiKey = key; c.OpenAiKeySource = "config";
                    if (!string.IsNullOrEmpty(baseUrl)) c.OpenAiBaseUrl = NormalizeBaseUrl(baseUrl);
                }
                else { c.AnthropicKey = key; c.AnthropicKeySource = "config"; }
            }
            catch { }
        }

        /// <summary>Encrypt and store a key for one provider and make that provider active (unless keepProvider).</summary>
        public static void SaveApiKey(string apiKey, string provider, string baseUrl = null, bool keepProvider = false)
        {
            if (string.IsNullOrWhiteSpace(apiKey)) throw new ArgumentException("API key is empty.", nameof(apiKey));
            provider = NormalizeProvider(provider);
            Directory.CreateDirectory(Dir);

            var o = ReadJson() ?? Template();
            o.Remove("apiKey");                       // never leave the plain-text field behind
            o[provider == ProviderOpenAi ? "openaiApiKeyEnc" : "apiKeyEnc"] = DataProtection.Protect(apiKey.Trim());
            if (!keepProvider) o["provider"] = provider;
            if (baseUrl != null && provider == ProviderOpenAi) o["openaiBaseUrl"] = NormalizeBaseUrl(baseUrl);
            Write(o);
        }

        /// <summary>Remove one provider's stored key (its environment-variable fallback, if any, still applies).</summary>
        public static void ClearApiKey(string provider)
        {
            var o = ReadJson();
            if (o == null) return;
            o.Remove("apiKey");
            o.Remove(NormalizeProvider(provider) == ProviderOpenAi ? "openaiApiKeyEnc" : "apiKeyEnc");
            Write(o);
        }

        /// <summary>Update any subset of the non-secret settings; null means "leave as is".</summary>
        public static void SaveSettings(string provider = null, string model = null, string openAiModel = null,
                                        string openAiBaseUrl = null, int? maxTokens = null, string effort = null,
                                        bool? fallbacks = null, bool? autoApprove = null, bool? telemetry = null,
                                        bool? mcp = null, int? mcpPort = null,
                                        IDictionary<string, ModelPrice> openAiPrices = null, bool? visualEditing = null)
        {
            var o = ReadJson() ?? Template();
            if (openAiPrices != null)
            {
                var prices = new JsonObject();
                foreach (var kv in openAiPrices)
                    if (kv.Value != null && (kv.Value.In > 0 || kv.Value.Out > 0)) prices[kv.Key] = kv.Value.ToJson();
                o["openaiPrices"] = prices;
            }
            if (mcp != null) o["mcp"] = mcp.Value;
            if (visualEditing != null) o["visualEditing"] = visualEditing.Value;
            if (mcpPort != null) o["mcpPort"] = mcpPort.Value;
            if (provider != null) o["provider"] = NormalizeProvider(provider);
            if (model != null) o["model"] = model;
            if (openAiModel != null) o["openaiModel"] = openAiModel;
            if (openAiBaseUrl != null) o["openaiBaseUrl"] = NormalizeBaseUrl(openAiBaseUrl);
            if (maxTokens != null) o["maxTokens"] = maxTokens.Value;
            if (effort != null) o["effort"] = effort;
            if (fallbacks != null) o["fallbacks"] = fallbacks.Value;
            if (autoApprove != null) o["autoApprove"] = autoApprove.Value;
            if (telemetry != null) o["telemetry"] = telemetry.Value;
            Write(o);
        }

        private static JsonObject ReadJson()
        {
            try
            {
                if (!File.Exists(FilePath)) return null;
                return JsonNode.Parse(File.ReadAllText(FilePath)) as JsonObject;
            }
            catch { return null; }
        }

        private static JsonObject Template() => new JsonObject
        {
            ["provider"] = ProviderAnthropic,
            ["apiKeyEnc"] = "",
            ["model"] = DefaultModel,
            ["openaiApiKeyEnc"] = "",
            ["openaiModel"] = DefaultOpenAiModel,
            ["openaiBaseUrl"] = DefaultOpenAiBaseUrl,
            ["maxTokens"] = DefaultMaxTokens,
            ["effort"] = DefaultEffort,
            ["fallbacks"] = true,
            ["autoApprove"] = false,
            ["stream"] = true,
            ["telemetry"] = true,
            ["telemetryUrl"] = "",
            ["mcp"] = false,
            ["visualEditing"] = DefaultVisualEditing,
            ["mcpPort"] = McpServer.DefaultPort
        };

        private static void Write(JsonObject o)
        {
            Directory.CreateDirectory(Dir);
            string tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, o.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            File.Move(tmp, FilePath, true);
        }

        private static void TryWrite(JsonObject o) { try { Write(o); } catch { } }

        private static string Str(JsonObject o, string k, string d)
        {
            try { return o?[k] == null ? d : o[k].GetValue<string>(); } catch { return d; }
        }

        private static int Int(JsonObject o, string k, int d)
        {
            try { return o?[k] == null ? d : o[k].GetValue<int>(); } catch { return d; }
        }

        private static bool Bool(JsonObject o, string k, bool d)
        {
            try { return o?[k] == null ? d : o[k].GetValue<bool>(); } catch { return d; }
        }
    }
}
