// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2026 Dmitriy Dobrovolskiy dima@dobrovolskiy.com

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace AutoGAD
{
    /// <summary>
    /// Anonymous usage telemetry (opt-out, on by default) - the same event format and backend as FreeGAD.
    ///
    /// What is sent: per-turn metrics keyed by a random install id - model/effort/provider, token usage per
    /// API call, API and tool latencies, how long a tool held AutoCAD's UI thread (hangs; time spent waiting
    /// for the user in a dialog is excluded), process CPU time and memory growth, error classes,
    /// plugin/AutoCAD/OS versions, drawing size (entity count), how many attachments of which kind.
    /// What is NEVER sent: prompt or answer text, tool arguments or results, file or layer names, drawing
    /// contents, the API key.
    ///
    /// Events are posted from a background task; failures are spooled to
    /// %APPDATA%\AutoGAD\telemetry\pending.jsonl and retried with the next send. The same switch also
    /// drives the marketing-level funnel (first_run / session / feature counts) of the <see cref="Dm"/> SDK.
    /// </summary>
    public static class Telemetry
    {
        public const string DefaultUrl = "https://autocad.dobrovolskiy.com/api/v1/events/autogad";
        private const int MaxPendingBytes = 512 * 1024;
        private const int HangMs = 2000;

        private static readonly ConcurrentQueue<(string url, JsonObject ev)> Queue = new ConcurrentQueue<(string, JsonObject)>();
        private static readonly HttpClient Http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        private static readonly object Gate = new object();
        private static Task _worker;
        public static string RecoveryNotice { get; private set; }
        private static long _userWaitTicks;          // Stopwatch ticks spent in dialogs / point prompts (UI thread only)

        private static string Dir => Path.Combine(Config.Dir, "telemetry");
        private static string PendingPath => Path.Combine(Dir, "pending.jsonl");
        private static string InflightPath => Path.Combine(Dir, "inflight.json");

        // ------------------------------------------------------------------ session

        /// <summary>Once per AutoCAD session (first idle): dm funnel, a turn that died with the last process, the session event.</summary>
        public static void StartSession()
        {
            try
            {
                var cfg = Config.Load();
                if (!cfg.Telemetry) return;
                Dm.Init("autogad", version: Config.Version, configDir: Config.Dir);
                FlushInflight();
                Send("session", new JsonObject());
            }
            catch { }
        }

        /// <summary>Plugin unload / AutoCAD exit.</summary>
        public static void EndSession()
        {
            MarkCleanExit();
            try { Dm.Shutdown(); } catch { }
        }

        /// <summary>The Settings switch changed: start or stop the dm funnel as well (Send re-reads the config by itself).</summary>
        public static void Apply(bool enabled)
        {
            try
            {
                if (enabled) Dm.Init("autogad", version: Config.Version, configDir: Config.Dir);
                else Dm.Shutdown();
            }
            catch { }
        }

        /// <summary>A content-free feature counter for the dm funnel ("settings", "memory_used", ...).</summary>
        public static void Feature(string name, object props = null)
        {
            try { if (Dm.Enabled) Dm.Event(name, props); } catch { }
        }

        // ------------------------------------------------------------------ user-wait bookkeeping

        /// <summary>
        /// Wrap anything that waits for the user on the UI thread (confirmation, Save dialog, point prompt):
        /// that time is not a hang and is subtracted from the tool's UI-thread time.
        /// </summary>
        public static IDisposable UserWait() => new WaitScope();

        private sealed class WaitScope : IDisposable
        {
            private readonly long _t0 = Stopwatch.GetTimestamp();
            public void Dispose() => Interlocked.Add(ref _userWaitTicks, Stopwatch.GetTimestamp() - _t0);
        }

        /// <summary>
        /// An awaited pause of a tool (polling AutoCAD): the UI thread was free for up to <paramref name="plannedMs"/>
        /// of it, so that part is not a hang; time beyond it means AutoCAD itself was busy and still counts.
        /// </summary>
        public static async Task Idle(int plannedMs)
        {
            long t0 = Stopwatch.GetTimestamp();
            await Task.Delay(plannedMs);
            long elapsed = Stopwatch.GetTimestamp() - t0;
            Interlocked.Add(ref _userWaitTicks, Math.Min(elapsed, plannedMs * Stopwatch.Frequency / 1000));
        }

        internal static double UserWaitMs => Interlocked.Read(ref _userWaitTicks) * 1000.0 / Stopwatch.Frequency;

        // ------------------------------------------------------------------ sending

        /// <summary>Queue one event. Cheap and never throws.</summary>
        public static void Send(string type, JsonObject payload)
        {
            try
            {
                var cfg = Config.Load();
                if (!cfg.Telemetry) return;
                var ev = BaseFields(cfg);
                if (payload != null)
                    foreach (var kv in payload) ev[kv.Key] = kv.Value?.DeepClone();
                ev["type"] = type;
                ev["ts"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;
                Queue.Enqueue((string.IsNullOrWhiteSpace(cfg.TelemetryUrl) ? DefaultUrl : cfg.TelemetryUrl, ev));
                EnsureWorker();
                if (type == "turn") ForwardToDm(payload);
            }
            catch { }
        }

        private static JsonObject BaseFields(Config cfg) => new JsonObject
        {
            ["plugin"] = "autogad",
            ["install_id"] = cfg.InstallId,
            ["plugin_version"] = Config.Version,
            ["host_version"] = HostVersion(),
            ["os"] = "Windows " + Environment.OSVersion.Version,
            ["dotnet"] = Environment.Version.ToString()
        };

        /// <summary>"2026 (R25.1)" - the release year engineers know plus the internal number.</summary>
        private static string HostVersion()
        {
            try { return HostVersionCore(); } catch { return null; }
        }

        // Kept apart and never inlined: a failure to resolve the AutoCAD assembly surfaces when this method is
        // compiled, i.e. inside the caller's try - telemetry must not depend on it.
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private static string HostVersionCore()
        {
            var v = Autodesk.AutoCAD.ApplicationServices.Application.Version;
            string r = "R" + v.Major + "." + v.Minor;
            int year = v.Major == 25 ? 2025 + v.Minor : v.Major == 24 ? 2021 + v.Minor : 0;
            return year > 0 ? year + " (" + r + ")" : r;
        }

        /// <summary>Mirror a turn as a flat dm event (model, provider, tool count, latency, hang, error class).</summary>
        private static void ForwardToDm(JsonObject p)
        {
            try
            {
                if (!Dm.Enabled || p == null) return;
                string err = p["error"]?.GetValue<string>();
                string errClass = err == null ? null : err.Split(new[] { ':' }, 2)[0];
                if (errClass != null && errClass.Length > 60) errClass = errClass.Substring(0, 60);
                Dm.Event("turn", new Dictionary<string, object>
                {
                    ["model"] = p["model"]?.GetValue<string>(),
                    ["provider"] = p["provider"]?.GetValue<string>(),
                    ["tools"] = p["tool_calls"]?.GetValue<int>() ?? 0,
                    ["ms"] = p["total_ms"]?.GetValue<long>() ?? 0,
                    ["hang"] = p["hang"]?.GetValue<bool>() ?? false,
                    ["error_class"] = errClass,
                    ["crashed"] = p["crashed"]?.GetValue<bool>() ?? false
                });
            }
            catch { }
        }

        private static void EnsureWorker()
        {
            lock (Gate)
                if (_worker == null || _worker.IsCompleted) _worker = Task.Run(Loop);
        }

        private static async Task Loop()
        {
            int idle = 0;
            while (idle < 30)                                   // ~30 s without events: let the task end, Send() restarts it
            {
                if (!Queue.TryDequeue(out var first)) { idle++; await Task.Delay(1000).ConfigureAwait(false); continue; }
                idle = 0;
                var batch = TakeSpool();
                batch.Add(first.ev);
                while (Queue.TryDequeue(out var more)) batch.Add(more.ev);
                if (!await Post(first.url, batch).ConfigureAwait(false)) Spool(batch);
            }
        }

        private static async Task<bool> Post(string url, List<JsonObject> events)
        {
            try
            {
                var arr = new JsonArray();
                foreach (var e in events) arr.Add(e.DeepClone());
                using (var req = new HttpRequestMessage(HttpMethod.Post, url))
                {
                    req.Headers.UserAgent.ParseAdd("AutoGAD-telemetry/" + Config.Version);
                    req.Content = new StringContent(new JsonObject { ["events"] = arr }.ToJsonString(), Encoding.UTF8, "application/json");
                    using (var resp = await Http.SendAsync(req).ConfigureAwait(false)) return resp.IsSuccessStatusCode;
                }
            }
            catch { return false; }
        }

        private static void Spool(List<JsonObject> events)
        {
            try
            {
                Directory.CreateDirectory(Dir);
                var fi = new FileInfo(PendingPath);
                if (fi.Exists && fi.Length > MaxPendingBytes) fi.Delete();       // never let the spool grow without bound
                using (var w = new StreamWriter(PendingPath, true, new UTF8Encoding(false)))
                    foreach (var e in events) w.WriteLine(e.ToJsonString());
            }
            catch { }
        }

        private static List<JsonObject> TakeSpool()
        {
            var list = new List<JsonObject>();
            try
            {
                if (!File.Exists(PendingPath)) return list;
                var lines = File.ReadAllLines(PendingPath);
                File.Delete(PendingPath);
                foreach (var l in lines.Skip(Math.Max(0, lines.Length - 200)))
                    try { if (JsonNode.Parse(l) is JsonObject o) list.Add(o); } catch { }
            }
            catch { }
            return list;
        }

        // ------------------------------------------------------------------ crashed turns

        /// <summary>
        /// Remember the turn in progress. If AutoCAD dies (crash, out of memory, reboot) before the turn's event
        /// is sent, <see cref="FlushInflight"/> reports it at the next start - otherwise the worst turns, the
        /// ones that take the program down, are exactly the ones never seen.
        /// </summary>
        /// <remarks>
        /// "crashed_in" names the tool that is running; once it has returned the agent marks the turn again with
        /// "crashed_after" instead, so a process that ends while the model is thinking is not blamed on the tool.
        /// </remarks>
        public static void MarkInflight(JsonObject payload)
        {
            try
            {
                if (!Config.Load().Telemetry) return;
                Directory.CreateDirectory(Dir);
                payload["pid"] = Environment.ProcessId;
                payload["plugin_version"] = Config.Version;
                File.WriteAllText(InflightPath, payload.ToJsonString());
            }
            catch { }
        }

        public static void ClearInflight()
        {
            try { File.Delete(InflightPath); } catch { }
        }

        /// <summary>AutoCAD is closing in an orderly way with a turn still running: the user quit, nothing crashed.</summary>
        private static void MarkCleanExit()
        {
            try
            {
                if (!File.Exists(InflightPath)) return;
                var payload = JsonNode.Parse(File.ReadAllText(InflightPath)) as JsonObject;
                if (payload == null || MarkerPid(payload) != Environment.ProcessId) return;
                payload["clean_exit"] = true;
                File.WriteAllText(InflightPath, payload.ToJsonString());
            }
            catch { }
        }

        private static int MarkerPid(JsonObject payload)
        {
            try { return payload["pid"]?.GetValue<int>() ?? 0; } catch { return 0; }
        }

        /// <summary>True while another AutoCAD that wrote the marker is still running its turn.</summary>
        private static bool IsRunningElsewhere(int pid)
        {
            if (pid == 0 || pid == Environment.ProcessId) return false;
            try
            {
                using (var other = Process.GetProcessById(pid))
                using (var me = Process.GetCurrentProcess())
                    return !other.HasExited && string.Equals(other.ProcessName, me.ProcessName, StringComparison.OrdinalIgnoreCase);
            }
            catch { return false; }     // no such process
        }

        private static void FlushInflight()
        {
            try
            {
                if (!File.Exists(InflightPath)) return;
                var payload = JsonNode.Parse(File.ReadAllText(InflightPath)) as JsonObject;
                if (payload != null && IsRunningElsewhere(MarkerPid(payload))) return;   // a second AutoCAD, mid-turn: not ours to report
                File.Delete(InflightPath);
                if (payload == null) return;

                string tool = null;
                bool clean = false;
                try { tool = payload["crashed_in"]?.GetValue<string>(); } catch { }
                try { clean = payload["clean_exit"]?.GetValue<bool>() ?? false; } catch { }
                payload.Remove("pid");
                payload.Remove("clean_exit");

                string where = tool != null ? "during " + tool : "while waiting for the model";
                payload["error"] = clean
                    ? "Abandoned: AutoCAD was closed " + where + "; turn never finished"
                    : "ProcessDied: AutoCAD ended " + where + " (crash / OOM / reboot); turn never finished";
                RecoveryNotice = "The previous AutoGAD request never finished " + where + ". " +
                    (clean ? "AutoCAD was closed during that request. " : "AutoCAD ended unexpectedly; this marker cannot distinguish a crash, out-of-memory failure, forced exit or reboot. ") +
                    "Inspect the drawing and use Drawing Recovery if needed before retrying. Completed edits may remain. " +
                    "Diagnostic: AutoGAD " + (payload["plugin_version"]?.ToString() ?? "unknown") +
                    ", last tool: " + (tool ?? "none (waiting for model)") + ".";
                payload["crashed"] = !clean;
                payload["stop_reason"] = null;
                Send("turn", payload);
            }
            catch { }
        }

        // ------------------------------------------------------------------ process probes

        /// <summary>Committed private bytes of this process, MB (what grows when a tool leaks or builds something huge).</summary>
        public static long ProcMb()
        {
            try { using (var p = Process.GetCurrentProcess()) return p.PrivateMemorySize64 / (1024 * 1024); } catch { return 0; }
        }

        public static double CpuMs()
        {
            try { using (var p = Process.GetCurrentProcess()) return p.TotalProcessorTime.TotalMilliseconds; } catch { return 0; }
        }

        // ------------------------------------------------------------------ per-turn accumulator

        /// <summary>Filled by the agent during one user turn; <see cref="Payload"/> is the event body.</summary>
        public class Turn
        {
            private readonly Stopwatch _clock = Stopwatch.StartNew();
            private readonly double _cpu0 = CpuMs();
            private readonly List<JsonObject> _tools = new List<JsonObject>();
            private readonly List<JsonObject> _calls = new List<JsonObject>();
            private readonly List<long> _apiMs = new List<long>();

            public string Model, Effort, Provider, ServedBy, StopReason, Error;
            public string EndpointKind, Phase, Issue, ToolOutcome;
            public bool FinalText;
            public int Retries;
            public long? FailedApiMs;
            public int DocObjects, PromptChars, ResponseChars, Images, Pdfs, Docs;
            public bool Fallback;
            public long InputTokens, OutputTokens, CacheRead, CacheCreate;
            public double? CostUsd;

            public void Api(long ms, long input, long output, long cacheRead, long cacheWrite)
            {
                _apiMs.Add(ms);
                _calls.Add(new JsonObject { ["ms"] = ms, ["in"] = input, ["cr"] = cacheRead, ["cw"] = cacheWrite, ["out"] = output });
            }

            /// <param name="uiMs">Time the tool held the UI thread, user waits already subtracted.</param>
            /// <param name="confirmed">Write tools: did the user approve; null for read tools.</param>
            public void Tool(string name, double uiMs, double cpuMs, bool ok, bool? confirmed, long memDeltaMb, long memPeakMb,
                             string commandFamily = null, string issue = null)
            {
                var t = new JsonObject
                {
                    ["name"] = name, ["gui_ms"] = (long)Math.Round(Math.Max(0, uiMs)), ["cpu_ms"] = (long)Math.Round(Math.Max(0, cpuMs)), ["ok"] = ok,
                    ["mem_delta_mb"] = memDeltaMb, ["mem_peak_mb"] = memPeakMb
                };
                t["confirmed"] = confirmed == null ? null : JsonValue.Create(confirmed.Value);
                if (commandFamily != null) t["command_family"] = commandFamily;
                if (issue != null) t["issue"] = issue;
                _tools.Add(t);
            }

            public JsonObject Payload()
            {
                long L(JsonObject o, string k) { try { return o[k]?.GetValue<long>() ?? 0; } catch { return 0; } }
                long maxBlock = _tools.Count == 0 ? 0 : _tools.Max(t => L(t, "gui_ms"));
                var ctx = _calls.Select(c => L(c, "in") + L(c, "cr") + L(c, "cw")).ToList();

                var apiMs = new JsonArray(); foreach (long v in _apiMs) apiMs.Add(v);
                var calls = new JsonArray(); foreach (var c in _calls) calls.Add(c.DeepClone());
                var tools = new JsonArray(); foreach (var t in _tools) tools.Add(t.DeepClone());

                return new JsonObject
                {
                    ["model"] = Model, ["effort"] = Effort, ["served_by"] = ServedBy, ["provider"] = Provider,
                    ["endpoint_kind"] = EndpointKind, ["phase"] = Phase, ["issue"] = Issue,
                    ["tool_outcome"] = ToolOutcome, ["retries"] = Retries, ["failed_api_ms"] = FailedApiMs,
                    ["cost_usd"] = CostUsd == null ? null : JsonValue.Create(CostUsd.Value),
                    ["doc_objects"] = DocObjects, ["prompt_chars"] = PromptChars, ["response_chars"] = ResponseChars,
                    ["attachments"] = new JsonObject { ["images"] = Images, ["pdfs"] = Pdfs, ["docs"] = Docs },
                    ["api_calls"] = _calls.Count, ["api_ms"] = apiMs, ["calls"] = calls,
                    ["ctx_avg"] = ctx.Count > 0 ? (long)Math.Round(ctx.Average()) : 0, ["ctx_max"] = ctx.Count > 0 ? ctx.Max() : 0,
                    ["mem_peak_mb"] = _tools.Count == 0 ? 0 : _tools.Max(t => L(t, "mem_peak_mb")),
                    ["mem_delta_mb"] = _tools.Count == 0 ? 0 : _tools.Max(t => L(t, "mem_delta_mb")),
                    ["mem_aborts"] = 0,
                    ["input_tokens"] = InputTokens, ["output_tokens"] = OutputTokens,
                    ["cache_read_tokens"] = CacheRead, ["cache_create_tokens"] = CacheCreate,
                    ["tools"] = tools, ["tool_calls"] = _tools.Count,
                    ["total_ms"] = _clock.ElapsedMilliseconds, ["cpu_ms"] = (long)Math.Round(Math.Max(0, CpuMs() - _cpu0)),
                    ["max_gui_block_ms"] = maxBlock, ["hang"] = maxBlock >= HangMs,
                    ["stop_reason"] = StopReason, ["fallback"] = Fallback, ["error"] = Error
                };
            }
        }
    }
}
