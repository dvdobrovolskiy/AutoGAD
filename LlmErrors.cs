// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2026 Dmitriy Dobrovolskiy dima@dobrovolskiy.com

using System;
using System.Net.Http;
using System.Net.Sockets;
using System.Text.RegularExpressions;

namespace AutoGAD
{
    /// <summary>
    /// The API answered, but not with a usable reply: an HTTP error, or a 2xx whose body is not an API answer
    /// (<see cref="NotApi"/>: a web page, an empty stream). <see cref="Exception.Message"/> keeps the classic
    /// "&lt;api&gt; API &lt;status&gt;: &lt;server text&gt;" form that telemetry groups by.
    /// </summary>
    public class LlmApiException : Exception
    {
        public int Status { get; }
        public string Detail { get; }
        public bool NotApi { get; }

        public LlmApiException(string api, int status, string detail, bool notApi = false)
            : base(api + " API " + status + ": " + detail)
        {
            Status = status;
            Detail = detail ?? "";
            NotApi = notApi;
        }
    }

    /// <summary>
    /// Turns a failed request into something the user can act on: what is wrong and which button fixes it,
    /// followed by the server's own words. Covers the failures seen most in the field - a model name the
    /// service does not have, a base URL that is not an API, a key that belongs to another service, no credits,
    /// rate limits, a conversation larger than the model's context, timeouts, a local server that is not ready.
    /// </summary>
    public static class LlmErrors
    {
        /// <summary>Markdown for the chat: the explanation plus the raw reply, or just the raw message when nothing is known about it.</summary>
        public static string Describe(Config cfg, Exception ex)
        {
            string raw = Redact(cfg, ex?.ToString() ?? "Unknown error");
            string hint = null;
            try { hint = Hint(cfg, ex); } catch { }
            string endpoint = cfg == null ? "unknown" : Host(cfg.IsOpenAi ? cfg.OpenAiBaseUrl : "https://api.anthropic.com");
            string report = "AG-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N").Substring(0, 8);
            return Redact(cfg, (hint ?? "AutoGAD could not complete this request. Review the details below; if it repeats, copy this report when reporting the problem.") +
                "\n\n**Drawing state:** earlier completed changes remain. Inspect the drawing before retrying; use AutoCAD Undo if needed. Reset clears conversation context, not drawing changes." +
                "\n\n**Diagnostic report:** `" + report + "` · UTC " + DateTime.UtcNow.ToString("u") +
                "\nAutoGAD " + Config.Version + " · provider " + (cfg?.Provider ?? "unknown") + " · host " + endpoint +
                " · model " + (cfg?.Model ?? "unknown") + " · effort " + (cfg?.Effort ?? "unknown") +
                "\n\n```text\n" + (raw.Length > 12000 ? raw.Substring(0, 12000) + "\n[truncated]" : raw).Replace("```", "---") +
                "\n```\nUse the chat's **Copy all** command to copy this report. Review it before sharing; it may include local paths or server details.");
        }

        internal static string Redact(Config cfg, string text)
        {
            text ??= "";
            foreach (string key in new[] { cfg?.ApiKey, cfg?.OpenAiKey, cfg?.AnthropicKey })
                if (!string.IsNullOrEmpty(key)) text = text.Replace(key, "[REDACTED]", StringComparison.Ordinal);
            text = Regex.Replace(text, @"(?i)(?:sk-[a-z0-9_*\-]{4,}|gsk_[a-z0-9_*\-]+|AIza[a-z0-9_*\-]+)", "[REDACTED]");
            text = Regex.Replace(text, @"(?i)(Bearer\s+)[^\s,;]+", "$1[REDACTED]");
            text = Regex.Replace(text, @"(?i)([?&](?:key|api_key|token|access_token)=)[^\s&#]+", "$1[REDACTED]");
            text = Regex.Replace(text, @"(https?://)[^/\s@]+@", "$1[REDACTED]@");
            return text;
        }

        /// <summary>
        /// A key that visibly belongs to another service than the one it is sent to (most keys carry a prefix).
        /// Null when nothing can be told. Markdown; see <see cref="Plain"/> for dialogs.
        /// </summary>
        public static string KeyMismatch(string provider, string key, string baseUrl)
        {
            key = (key ?? "").Trim();
            if (key.Length == 0) return null;
            string problem = Config.KeyProblem(key);
            if (problem != null) return problem;
            bool openai = Config.NormalizeProvider(provider) == Config.ProviderOpenAi;
            if (!openai)
                return Config.LooksLikeAnthropicKey(key) ? null
                    : "The saved key is not an Anthropic key (those start with `sk-ant-`). Open **Settings** and either paste an " +
                      "Anthropic key, or choose *OpenAI-compatible* and enter the base URL of the service this key belongs to.";

            string host = Host(baseUrl);
            if (Config.LooksLikeAnthropicKey(key))
                return "This is an Anthropic key, but requests go to `" + host + "`. Open **Settings** and switch the provider to Anthropic.";
            bool orKey = key.StartsWith("sk-or-", StringComparison.Ordinal), orHost = host.EndsWith("openrouter.ai", StringComparison.Ordinal);
            if (orKey && !orHost)
                return "The saved key is an OpenRouter key (`sk-or-…`), but requests go to `" + host + "`. Open **Settings** and set the " +
                       "base URL to `https://openrouter.ai/api/v1` (model ids there look like `openai/gpt-5`).";
            if (orHost && !orKey)
                return "Requests go to OpenRouter, but the saved key is not an OpenRouter key (those start with `sk-or-`). Open **Settings** " +
                       "and paste an OpenRouter key, or enter the base URL of the service your key belongs to.";
            if (key.StartsWith("gsk_", StringComparison.Ordinal) && host.IndexOf("groq", StringComparison.Ordinal) < 0)
                return "The saved key is a Groq key (`gsk_…`), but requests go to `" + host + "`. Open **Settings** and set the " +
                       "base URL to `https://api.groq.com/openai/v1`.";
            if (key.StartsWith("AIza", StringComparison.Ordinal) && host.IndexOf("googleapis", StringComparison.Ordinal) < 0)
                return "The saved key is a Google AI key (`AIza…`), but requests go to `" + host + "`. Open **Settings** and set the " +
                       "base URL to `https://generativelanguage.googleapis.com/v1beta/openai`.";
            return null;
        }

        /// <summary>Markdown hint → plain text for WinForms labels and message boxes.</summary>
        public static string Plain(string markdown) => markdown?.Replace("**", "").Replace("`", "").Replace("*", "");

        // ------------------------------------------------------------------ classification

        private static string Hint(Config cfg, Exception ex)
        {
            if (ex == null || cfg == null) return null;
            bool openai = cfg.IsOpenAi;
            string baseUrl = openai ? cfg.OpenAiBaseUrl : "https://api.anthropic.com";
            string host = Host(baseUrl), model = cfg.Model ?? "";
            bool local = host == "localhost" || host == "127.0.0.1" || host == "[::1]" || host.StartsWith("192.168.", StringComparison.Ordinal);

            var api = ex as LlmApiException;
            if (api == null)
            {
                if (ex is TimeoutException || ex is OperationCanceledException)
                    return "The request to `" + host + "` timed out and its connection was closed. " +
                           (local ? "The local model is too slow for this request: use a smaller model, a shorter conversation (**Reset**) or a lower **Effort**."
                                  : "Try again; a lower **Effort** makes the model answer sooner.");
                if (ex is HttpRequestException)
                {
                    var sock = ex.InnerException as SocketException;
                    string m = ex.Message ?? "";
                    if (m.IndexOf("ASCII", StringComparison.OrdinalIgnoreCase) >= 0)
                        return Config.KeyProblem(cfg.ApiKey) ?? "The API key contains characters that cannot be sent. Copy it again and paste it into **Settings**.";
                    if (sock?.SocketErrorCode == SocketError.ConnectionRefused || (local && sock != null))
                        return "Nothing answers at `" + baseUrl + "`. " +
                               (local ? "Start the local server (LM Studio: *Developer → Start server*; Ollama: `ollama serve`) and load a model."
                                      : "Check the base URL in **Settings**.");
                    if (sock?.SocketErrorCode == SocketError.HostNotFound || sock?.SocketErrorCode == SocketError.NoData ||
                        m.IndexOf("host is known", StringComparison.OrdinalIgnoreCase) >= 0)
                        return "Cannot find the server `" + host + "`. Check the internet connection (VPN, proxy, DNS)" +
                               (openai ? " and the base URL in **Settings**." : ".");
                    return "The connection to `" + host + "` failed or broke off. Check the internet connection and try again.";
                }
                return null;
            }

            int st = api.Status;
            string d = api.Detail.Trim(), low = d.ToLowerInvariant();
            bool html = low.StartsWith("<", StringComparison.Ordinal) || low.Contains("<html") || low.Contains("<!doctype");

            if (LlmClient.Category(api) == "tools_unsupported")
                return "This model or route rejected tool calling. Open **Settings**, choose a model with tools support and press **Test**.";
            if (st == 200 && !api.NotApi && low.Contains("stream"))
                return "The provider closed its stream without an answer. Verify the model in **Settings** and check your proxy's streaming support.";

            // -- the address is not an API at all
            if (api.NotApi || ((st == 404 || st == 405) && (html || d.Length == 0 || low.Contains("page not found") || low.Contains("invalid url"))))
            {
                if (!openai) return "The response did not contain a valid Messages API answer. Check proxy settings and test the Anthropic model in **Settings**.";
                string tip = baseUrl.EndsWith("/v1", StringComparison.OrdinalIgnoreCase) || host.EndsWith("googleapis.com", StringComparison.Ordinal)
                    ? "" : " Most services need the address to end with `/v1`.";
                return "The base URL `" + baseUrl + "` is not an OpenAI-compatible API: it answered with " +
                       (html ? "a web page" : st == 405 ? "\"method not allowed\"" : "\"not found\"") + "." + tip +
                       " Open **Settings** and enter the API address of your service, for example `https://api.openai.com/v1`, " +
                       "`https://openrouter.ai/api/v1`, `http://localhost:1234/v1` (LM Studio) or `http://localhost:11434/v1` (Ollama).";
            }

            // -- the conversation is out of step (should not happen any more; old transcripts can still carry it)
            if (low.Contains("no tool output found") || (low.Contains("tool_use") && low.Contains("tool_result")))
                return "The conversation got out of step with the server. Click **Reset** to start a new one.";

            // -- keys
            if (st == 401 || low.Contains("missing authentication") || low.Contains("invalid x-api-key") || low.Contains("incorrect api key"))
                return KeyMismatch(cfg.Provider, cfg.ApiKey, baseUrl)
                       ?? "The API key was rejected by `" + host + "`. Open **Settings** and paste a valid key for this service" +
                          (openai ? " (or fix the base URL if it is not the one the key belongs to)." : ".");
            if (low.Contains("not scoped to a workspace"))
                return "This Anthropic key is not tied to a workspace, so the API refuses it. Create an ordinary API key inside a " +
                       "workspace at https://console.anthropic.com/settings/keys and enter it in **Settings**.";
            if (low.Contains("country, region, or territory"))
                return "`" + host + "` does not serve your region. Use a VPN, or a service that is available to you " +
                       "(for example OpenRouter: base URL `https://openrouter.ai/api/v1`, its own key).";

            // -- money
            if (st == 402 || low.Contains("credits") || low.Contains("credit balance") || low.Contains("insufficient balance") ||
                low.Contains("insufficient_quota") || low.Contains("exceeded your current quota") || low.Contains("billing"))
            {
                string s = "The account behind this key has no credits left at `" + host + "`. Top it up there, or use another key or service (**Settings**).";
                if (low.Contains("fewer max_tokens"))
                    s += " The balance may still cover a shorter answer: lower **Max tokens** in **Settings** (now " + cfg.MaxTokens + ").";
                return s;
            }

            if (low.Contains("file_id or file_data"))
                return "The service rejected an attachment in the conversation. Click **Reset**, reattach the document as text or images, and retry. Existing drawing changes remain.";
            if (low.Contains("reasoning_effort") && low.Contains("tools"))
                return "This service does not support this combination of model, tools and reasoning on its Chat Completions endpoint. Choose a model with Chat Completions tool support in **Settings**. AutoGAD cannot switch this request to the Responses endpoint automatically.";

            // -- attachments
            if (low.Contains("failed to download file") || (st == 400 && low.Contains("file") && (low.Contains("unsupported") || low.Contains("not supported"))))
                return "`" + host + "` does not accept PDF attachments for this model. Attach the pages as images or the text as a " +
                       ".txt/.docx file instead, or use a service that reads PDFs (OpenAI, OpenRouter, Anthropic). " +
                       "If the PDF is already in the conversation, click **Reset** first.";

            // -- a local server that is not ready
            if (low.Contains("model unloaded") || low.Contains("no models loaded"))
                return "The local server has no model loaded" + (low.Contains("unloaded") ? " (it was unloaded while the request ran)" : "") +
                       ". Load the model again in LM Studio; switch off auto-unload if it keeps happening.";
            if (low.Contains("does not support tools") || low.Contains("tool use is not supported") || low.Contains("function calling is not"))
                return "Model `" + model + "` cannot call tools, and AutoGAD needs tools to read and change the drawing. " +
                       "Pick a model with tool (function calling) support in **Settings**.";

            // -- too much text for the model
            if (low.Contains("context size") || low.Contains("context length") || low.Contains("context_length") || low.Contains("context window") ||
                low.Contains("accepts at most") || low.Contains("maximum context") || low.Contains("prompt is too long") || low.Contains("too many tokens"))
                return "The conversation no longer fits into the context window of `" + model + "`. Click **Reset** to start a new " +
                       "conversation, or choose a model with a larger context in **Settings**." +
                       (local ? " A local server also needs a context length of at least 16k set when the model is loaded - AutoGAD's own instructions take about 7k tokens." : "");
            if (st == 413 || (low.Contains("request too large") && low.Contains("tokens per minute")))
                return "This request is larger than the tokens-per-minute limit of your plan at `" + host + "` (AutoGAD's instructions alone " +
                       "take about 7k tokens). Use a model or plan with a higher limit; **Reset** shortens the conversation.";

            // -- the model's own tool-call format
            if (low.Contains("thought_signature"))
                return "Gemini rejected the conversation because an earlier tool call lost its thought signature. Click **Reset** and ask again; " +
                       "if it keeps happening, use Gemini through OpenRouter (`https://openrouter.ai/api/v1`, model `google/gemini-…`).";
            if (low.Contains("error parsing tool call") || low.Contains("failed to parse tool call") || low.Contains("invalid tool call"))
                return "Model `" + model + "` wrote a tool call the server could not read - small models often get the format wrong. " +
                       "Ask again, or pick a larger model with good tool (function calling) support in **Settings**.";

            // -- the model name
            bool aboutModel = low.Contains("model") || low.Contains("模型") || low.Contains("модел");
            if ((!openai && st == 404) || (low.Contains("decommissioned") || low.Contains("deactivated")) ||
                ((st == 400 || st == 403 || st == 404) && aboutModel &&
                 (low.Contains("not exist") || low.Contains("not found") || low.Contains("not available") || low.Contains("not supported") ||
                  low.Contains("no longer available") || low.Contains("have access") || low.Contains("valid model") ||
                  low.Contains("unknown model") || low.Contains("无权") || low.Contains("不支持") || low.Contains("不在") ||
                  low.Contains("не найден") || low.Contains("недоступн") || low.Contains("не поддерж"))))
            {
                string s = (low.Contains("decommissioned") || low.Contains("deactivated")) || low.Contains("no longer available")
                    ? "Model `" + model + "` has been retired by `" + host + "`."
                    : "Model `" + model + "` is not available at `" + host + "` with this key.";
                s += " Open **Settings** and enter a model id exactly as this service spells it";
                if (!openai) return s + ", for example `" + Config.DefaultModel + "`.";
                if (host.EndsWith("openrouter.ai", StringComparison.Ordinal))
                    return s + " - OpenRouter ids include the vendor, e.g. `openai/gpt-5` or `vendor/model-id` (https://openrouter.ai/models).";
                if (host == "api.openai.com" && model.Contains("/"))
                    return s + " - on api.openai.com ids have no vendor prefix: `gpt-5`, not `openai/gpt-5`.";
                return s + " (the service lists its models at `" + baseUrl + "/models`).";
            }

            // -- limits and outages
            if (st == 429 && (low.Contains("daily") || low.Contains("per day") || low.Contains("дневн") || low.Contains("суточн") || low.Contains("spend")))
                return "The daily limit of this key at `" + host + "` is used up. Raise the limit in the service's dashboard, " +
                       "wait until it resets, or use another key (**Settings**).";
            if (st == 403)
                return "`" + host + "` refuses requests made with this key - it may be read-only, restricted to the service's own app " +
                       "(free tiers often are), or lack access to `" + model + "`. Create an ordinary API key in your account there, " +
                       "or use another service (**Settings**).";
            if (st == 429)
                return "Rate limit reached at `" + host + "`. Wait a minute and try again. Free plans allow very few requests, " +
                       "and one AutoGAD question takes several.";
            if (st == 524 || st == 504 || st == 408)
                return "`" + host + "` (or a proxy in front of it) gave up waiting for the model. Try again; a lower **Effort** makes the model answer sooner.";
            if (st >= 500)
                return "`" + host + "` is overloaded or has an internal problem (HTTP " + st + "). Try again in a minute, or choose another model in **Settings**.";

            return null;
        }

        private static string Host(string url)
        {
            try { return new Uri((url ?? "").Trim()).Host.ToLowerInvariant(); }
            catch { return (url ?? "").Trim(); }
        }

        private static string OneLine(string s, int max)
        {
            s = Regex.Replace(s ?? "", @"\s+", " ").Trim();
            return s.Length > max ? s.Substring(0, max) + "…" : s;
        }
    }
}
