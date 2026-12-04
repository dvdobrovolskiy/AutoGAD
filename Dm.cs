// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2026 Dmitriy Dobrovolskiy dima@dobrovolskiy.com
//
// dm - metrics client for .NET apps and plugins (AutoGAD). One file, zero NuGet dependencies, never throws.
//
//   Dm.Init("autogad", version: "1.0.6", configDir: Path.Combine(appData, "AutoGAD"));
//   Dm.Event("turn", new { model = "claude-opus-5", tools = 3, ms = 4200 });
//   Dm.Shutdown();      // on plugin unload / app exit: session_end, waits <= 1.5 s
//
// Init reads/creates <configDir>/metrics.json ({"id","enabled"}), sends "first_run" once per id and "session" once
// per process - both from a background task that starts 5 s after Init, so host start-up cost is nil. Events are
// batched every 10 s or at 25 queued; failures are spooled to metrics-pending.jsonl (256 KB cap) and retried.
// Opt-out: "enabled": false in metrics.json, or env DM_DISABLE=1.
#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

public static class Dm
{
    public const string DefaultHost = "https://dobrovolskiy.com";
    const int FlushMs = 10000, Batch = 25, MaxPending = 256 * 1024;

    static readonly ConcurrentQueue<Dictionary<string, object?>> Q = new();
    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(10) };
    static readonly SemaphoreSlim Kick = new(0);
    static string _p = "", _host = DefaultHost, _did = "", _sid = "", _dir = "";
    static Dictionary<string, object?> _ctx = new();
    static DateTime _t0;
    static bool _enabled, _stopping;
    static Task? _worker;

    public static bool Enabled => _enabled;

    public static void Init(string project, string? version = null, string? configDir = null, string host = DefaultHost)
    {
        try
        {
            if (_enabled || Environment.GetEnvironmentVariable("DM_DISABLE") != null) return;
            _p = project; _host = host.TrimEnd('/') + "/e";
            _dir = configDir ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), project);
            Directory.CreateDirectory(_dir);
            bool first = LoadCfg();
            if (!_enabled) return;
            _stopping = false;                                   // Init after Shutdown: opt-out switched back on
            _sid = Guid.NewGuid().ToString("N")[..12];
            _t0 = DateTime.UtcNow;
            _ctx = new()
            {
                ["plat"] = RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "win" : RuntimeInformation.IsOSPlatform(OSPlatform.Linux) ? "linux" : RuntimeInformation.IsOSPlatform(OSPlatform.OSX) ? "mac" : "other",
                ["os"] = RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "Windows" : RuntimeInformation.OSDescription.Split(' ')[0],
                ["osv"] = Environment.OSVersion.Version.ToString(),
                ["arch"] = RuntimeInformation.OSArchitecture.ToString().ToLowerInvariant(),
                ["av"] = version,
                ["lang"] = CultureInfo.CurrentUICulture.Name,
                ["tz"] = TimeZoneInfo.Local.Id,
            };
            if (first) Event("first_run");
            Event("session");
            _worker = Task.Run(Loop);
        }
        catch { _enabled = false; }
    }

    /// <summary>Queue one event. props: anonymous object, dictionary or null. Cheap, never throws.</summary>
    public static void Event(string name, object? props = null, double? dur = null)
    {
        try
        {
            if (!_enabled) return;
            var e = new Dictionary<string, object?> { ["n"] = name, ["t"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds() };
            if (props != null) e["pr"] = props;
            if (dur != null) e["dur"] = dur;
            Q.Enqueue(e);
            if (Q.Count >= Batch) Flush();
        }
        catch { }
    }

    public static void Flush() { try { Kick.Release(); } catch { } }

    /// <summary>session_end + synchronous best-effort send (<= 1.5 s). Call on unload / exit.</summary>
    public static void Shutdown()
    {
        try
        {
            if (!_enabled) return;
            _stopping = true;
            Event("session_end", null, (DateTime.UtcNow - _t0).TotalSeconds);
            var batch = Drain();
            if (batch.Count > 0 && !Post(batch, 1500)) Spool(batch);
            _enabled = false;
        }
        catch { }
    }

    // ---------------------------------------------------------------- internals

    static bool LoadCfg()
    {
        var path = Path.Combine(_dir, "metrics.json");
        try
        {
            if (File.Exists(path))
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(path));
                var r = doc.RootElement;
                _enabled = !r.TryGetProperty("enabled", out var en) || en.ValueKind != JsonValueKind.False;
                if (r.TryGetProperty("id", out var id) && id.GetString() is { Length: > 0 } s) { _did = s; return false; }
            }
        }
        catch { }
        _did = Guid.NewGuid().ToString("N")[..16];
        _enabled = true;
        try { File.WriteAllText(path, JsonSerializer.Serialize(new { id = _did, enabled = true, first_run = DateTimeOffset.UtcNow.ToUnixTimeSeconds() }, new JsonSerializerOptions { WriteIndented = true })); } catch { }
        return true;
    }

    static List<Dictionary<string, object?>> Drain()
    {
        var list = TakeSpool();
        while (list.Count < 100 && Q.TryDequeue(out var e)) list.Add(e);
        return list;
    }

    static async Task Loop()
    {
        await Task.Delay(5000).ConfigureAwait(false);           // never during host start-up
        int backoff = FlushMs;
        while (!_stopping)
        {
            var batch = Drain();
            if (batch.Count > 0)
            {
                if (Post(batch, 10000)) backoff = FlushMs;
                else { Spool(batch); backoff = Math.Min(backoff * 2, 300000); }
            }
            await Kick.WaitAsync(backoff).ConfigureAwait(false);
        }
    }

    static bool Post(List<Dictionary<string, object?>> batch, int timeoutMs)
    {
        try
        {
            var env = new Dictionary<string, object?> { ["p"] = _p, ["v"] = 1, ["did"] = _did, ["sid"] = _sid, ["ctx"] = _ctx, ["e"] = batch };
            var body = JsonSerializer.Serialize(env);
            using var cts = new CancellationTokenSource(timeoutMs);
            using var content = new StringContent(body, Encoding.UTF8, "text/plain");
            var resp = Http.PostAsync(_host, content, cts.Token).GetAwaiter().GetResult();
            return resp.IsSuccessStatusCode;
        }
        catch { return false; }
    }

    static string PendingPath => Path.Combine(_dir, "metrics-pending.jsonl");

    static void Spool(List<Dictionary<string, object?>> batch)
    {
        try
        {
            var fi = new FileInfo(PendingPath);
            if (fi.Exists && fi.Length > MaxPending) fi.Delete();
            using var w = File.AppendText(PendingPath);
            foreach (var e in batch) w.WriteLine(JsonSerializer.Serialize(e));
        }
        catch { }
    }

    static List<Dictionary<string, object?>> TakeSpool()
    {
        var list = new List<Dictionary<string, object?>>();
        try
        {
            if (!File.Exists(PendingPath)) return list;
            var lines = File.ReadAllLines(PendingPath);
            File.Delete(PendingPath);
            foreach (var l in lines[^Math.Min(80, lines.Length)..])
                if (l.StartsWith('{'))
                    list.Add(JsonSerializer.Deserialize<Dictionary<string, object?>>(l) ?? new());
        }
        catch { }
        return list;
    }
}
