// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2026 Dmitriy Dobrovolskiy dima@dobrovolskiy.com

using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;

using AcApp = Autodesk.AutoCAD.ApplicationServices.Application;

namespace AutoGAD
{
    /// <summary>
    /// Local MCP server: lets MCP clients drive the running AutoCAD through the same
    /// tools the chat uses, plus open / save / list drawings. Speaks the Streamable HTTP transport
    /// (JSON-RPC 2.0 over POST, plain JSON replies, optional sessions) on 127.0.0.1 only, behind a bearer token
    /// that lives in config.json. One tool call runs at a time, always on AutoCAD's main thread, and the
    /// write tools still show the confirmation dialog unless auto-approve is on. Hand-written on a
    /// TcpListener on purpose: HttpListener needs a URL reservation, and the official MCP SDK would drag
    /// the ASP.NET hosting stack into the AutoCAD process.
    ///
    /// Register once (AUTOGADMCP prints and copies this line):
    ///   claude mcp add --transport http autogad http://127.0.0.1:7711/mcp --header "Authorization: Bearer ..."
    /// </summary>
    public static class McpServer
    {
        public const string ProtocolVersion = "2025-06-18";
        public const string Endpoint = "/mcp";
        public const int DefaultPort = 7711;
        private const int MaxBody = 16 * 1024 * 1024;
        private const int MaxResultChars = 60000;     // one tool result handed to the client
        private static readonly TimeSpan IoTimeout = TimeSpan.FromSeconds(30);

        private static readonly HashSet<string> ReadOnlyTools = new HashSet<string>(StringComparer.Ordinal)
        {
            "query_entities", "get_block_inventory", "get_layers", "get_context", "get_selection", "list_images",
            "get_tables", "get_data_links", "get_lengths", "read_file", "list_drawings"
        };

        private static System.Windows.Forms.Control _ui;    // created on the main thread; BeginInvoke marshals to it
        private static TcpListener _listener;
        private static CancellationTokenSource _cts;
        private static JsonArray _tools;
        private static string _token;
        private static readonly McpActivity Activity = new(Wake);
        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Document, object> Drawings = new();
        private static readonly ActivityOverlay Overlay = new(Activity);

        /// <summary>Port the server listens on, or 0 when stopped.</summary>
        public static int Port { get; private set; }
        public static bool Running => _listener != null;
        /// <summary>Why the last Start failed (port busy, ...), or null.</summary>
        public static string LastError { get; private set; }

        public static bool CallInFlight => Activity.Busy;
        internal static bool TryStartChat() => Activity.TryStartChat();
        internal static void EndChat() => Activity.EndChat();
        internal static string ActiveAgent => Activity.ActiveBadge?.Agent;
        private static volatile bool _visualEditing;
        internal static bool VisualEditing => _visualEditing && Running && Activity.ActiveBadge != null;
        internal static Task RunSteps(Document doc, int count, int delay, Func<int, Task> step)
        {
            var stop = _cts?.Token ?? new CancellationToken(canceled: true);
            return VisualSteps.Run(count, delay, action => _ui.BeginInvoke(action),
                () => VisualEditing && ReferenceEquals(doc, AcApp.DocumentManager.MdiActiveDocument),
                step, stop, Activity.TryOverlapFrame);
        }
        internal static DrawingProgress Progress(Document doc) =>
            Running && Activity.ActiveBadge is { } badge && Activity.Drawing == Identity(doc)
                ? new DrawingProgress(doc, badge, Overlay) : null;

        /// <summary>Must run once on AutoCAD's main thread before Start: creates the marshalling window.</summary>
        public static void Init()
        {
            if (_ui != null) return;
            _ui = new System.Windows.Forms.Control();
            var _ = _ui.Handle;   // forces the handle on this (the main) thread
            AcApp.Idle += OnIdle;
            AcApp.DocumentManager.DocumentActivated += (s, e) => Activity.Drawing = Identity(e.Document);
            AcApp.DocumentManager.DocumentToBeDestroyed += (s, e) =>
            {
                if (Activity.Drawing == Identity(e.Document)) Activity.Drawing = null;
            };
            RefreshDrawing();
        }

        private static object Identity(Document doc) => doc == null ? null : Drawings.GetOrCreateValue(doc);
        private static void RefreshDrawing()
        {
            try { Activity.Drawing = Identity(AcApp.DocumentManager.MdiActiveDocument); }
            catch { Activity.Drawing = null; }
        }

        private static void OnIdle(object sender, EventArgs e)
        {
            if (Activity.Busy) Pump();
        }

        private static void Wake()
        {
            try { _ui.BeginInvoke(new Action(Pump)); }
            catch { /* Idle can still dispatch, otherwise the start deadline applies. */ }
        }

        private static void Pump()
        {
            RefreshDrawing();
            Activity.Pump();
        }

        /// <summary>Start, stop or restart to match the saved settings.</summary>
        public static void Apply(Config cfg)
        {
            if (cfg == null) return;
            _visualEditing = cfg.VisualEditing;
            Approval.Configured = cfg.AutoApprove;   // the chat does the same when it opens; a server call may come first
            if (!cfg.Mcp) { Stop(); return; }
            if (Running && Port == cfg.McpPort && _token == cfg.McpToken) return;
            Stop();
            Start(cfg.McpPort, cfg.McpToken);
        }

        public static void Start(int port, string token)
        {
            if (Running) return;
            LastError = null;
            if (string.IsNullOrEmpty(token)) { LastError = "no token in config.json"; return; }
            try
            {
                Init();
                _tools = BuildTools();
                _token = token;
                var l = new TcpListener(IPAddress.Loopback, port);
                l.Start();
                _listener = l;
                Port = port;
                _cts = new CancellationTokenSource();
                var ct = _cts.Token;
                Task.Run(() => AcceptLoop(l, new McpSessions(Activity), ct));
                Log("MCP server listening on http://127.0.0.1:" + port + Endpoint + " (AUTOGADMCP for the Claude Code command).");
            }
            catch (Exception ex)
            {
                LastError = ex is SocketException ? "port " + port + " is busy (" + ex.Message + ")" : ex.Message;
                _listener = null; Port = 0;
                Log("MCP server could not start: " + LastError);
            }
        }

        public static void Stop()
        {
            var l = _listener;
            if (l == null) return;
            _listener = null; Port = 0;
            try { _cts?.Cancel(); } catch { }
            try { l.Stop(); } catch { }
            Activity.ClearConnections();
            Overlay.Stop();
            _cts = null;
        }

        /// <summary>The line to paste into a terminal once; the token is the only secret.</summary>
        public static string RegisterCommand(Config cfg) =>
            "claude mcp add --transport http autogad http://127.0.0.1:" + cfg.McpPort + Endpoint +
            " --header \"Authorization: Bearer " + cfg.McpToken + "\"";

        public static string NewToken() => Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();

        // ---------------------------------------------------------------- HTTP

        private static async Task AcceptLoop(TcpListener l, McpSessions sessions, CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                TcpClient c;
                try { c = await l.AcceptTcpClientAsync(ct); }
                catch (OperationCanceledException) { break; }
                catch (ObjectDisposedException) { break; }
                catch (SocketException) { if (ct.IsCancellationRequested) break; continue; }
                _ = Task.Run(() => Handle(c, sessions, ct));
            }
        }

        private class Request
        {
            public string Method, Path;
            public readonly Dictionary<string, string> Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            public byte[] Body = Array.Empty<byte>();
            public string Header(string n) => Headers.TryGetValue(n, out var v) ? v : null;
        }

        private static async Task Handle(TcpClient client, McpSessions sessions, CancellationToken stop)
        {
            using (client)
            using (var cts = new CancellationTokenSource(IoTimeout))
            {
                NetworkStream s;
                try { client.NoDelay = true; s = client.GetStream(); } catch { return; }
                try
                {
                    var req = await ReadRequest(s, cts.Token);
                    if (req == null) { await Write(s, 400, "text/plain", "bad request", null, cts.Token); return; }

                    // The tool call itself may wait for the user (confirmation dialog), so no I/O timeout applies to it.
                    var (code, type, body, extra) = await Route(req, sessions, stop);
                    using (var wcts = new CancellationTokenSource(IoTimeout))
                        await Write(s, code, type, body, extra, wcts.Token);
                }
                catch (Exception ex)
                {
                    try
                    {
                        using (var wcts = new CancellationTokenSource(IoTimeout))
                            await Write(s, 500, "text/plain", ex.Message, null, wcts.Token);
                    }
                    catch { }
                }
            }
        }

        private static async Task<Request> ReadRequest(NetworkStream s, CancellationToken ct)
        {
            var buf = new byte[8192];
            var head = new MemoryStream();
            int headEnd = -1;
            while (headEnd < 0)
            {
                int n = await s.ReadAsync(buf, 0, buf.Length, ct);
                if (n == 0) return null;
                head.Write(buf, 0, n);
                if (head.Length > 64 * 1024) return null;
                headEnd = IndexOf(head.GetBuffer(), (int)head.Length, "\r\n\r\n");
            }

            var text = Encoding.ASCII.GetString(head.GetBuffer(), 0, headEnd);
            var lines = text.Split(new[] { "\r\n" }, StringSplitOptions.None);
            var first = lines[0].Split(' ');
            if (first.Length < 2) return null;
            var req = new Request { Method = first[0].ToUpperInvariant(), Path = first[1] };
            for (int i = 1; i < lines.Length; i++)
            {
                int c = lines[i].IndexOf(':');
                if (c > 0) req.Headers[lines[i].Substring(0, c).Trim()] = lines[i].Substring(c + 1).Trim();
            }

            // body: whatever came with the headers, then the rest by Content-Length or chunked
            int already = (int)head.Length - (headEnd + 4);
            var body = new MemoryStream();
            body.Write(head.GetBuffer(), headEnd + 4, already);

            bool chunked = (req.Header("Transfer-Encoding") ?? "").IndexOf("chunked", StringComparison.OrdinalIgnoreCase) >= 0;
            if (chunked)
            {
                req.Body = await ReadChunked(s, body, buf, ct);
                return req.Body == null ? null : req;
            }

            int len = 0;
            int.TryParse(req.Header("Content-Length") ?? "0", out len);
            if (len < 0 || len > MaxBody) return null;
            while (body.Length < len)
            {
                int n = await s.ReadAsync(buf, 0, (int)Math.Min(buf.Length, len - body.Length), ct);
                if (n == 0) return null;
                body.Write(buf, 0, n);
            }
            req.Body = body.ToArray();
            if (req.Body.Length > len) Array.Resize(ref req.Body, len);
            return req;
        }

        /// <summary>Minimal chunked decoder (Node's fetch sends Content-Length, but a proxy might not).</summary>
        private static async Task<byte[]> ReadChunked(NetworkStream s, MemoryStream pending, byte[] buf, CancellationToken ct)
        {
            var raw = pending;   // everything received so far, not yet decoded
            int pos = 0;
            var outp = new MemoryStream();
            while (true)
            {
                int lineEnd;
                while ((lineEnd = IndexOf(raw.GetBuffer(), (int)raw.Length, "\r\n", pos)) < 0)
                    if (!await More(s, raw, buf, ct)) return null;
                string sizeLine = Encoding.ASCII.GetString(raw.GetBuffer(), pos, lineEnd - pos);
                int semi = sizeLine.IndexOf(';');
                if (semi >= 0) sizeLine = sizeLine.Substring(0, semi);
                if (!int.TryParse(sizeLine.Trim(), System.Globalization.NumberStyles.HexNumber, null, out int size) || size < 0) return null;
                pos = lineEnd + 2;
                if (size == 0) return outp.ToArray();   // trailers ignored
                while (raw.Length < pos + size + 2)
                    if (!await More(s, raw, buf, ct)) return null;
                outp.Write(raw.GetBuffer(), pos, size);
                if (outp.Length > MaxBody) return null;
                pos += size + 2;
            }
        }

        private static async Task<bool> More(NetworkStream s, MemoryStream into, byte[] buf, CancellationToken ct)
        {
            int n = await s.ReadAsync(buf, 0, buf.Length, ct);
            if (n == 0) return false;
            into.Write(buf, 0, n);
            return true;
        }

        private static int IndexOf(byte[] hay, int len, string needle, int from = 0)
        {
            for (int i = from; i <= len - needle.Length; i++)
            {
                int j = 0;
                while (j < needle.Length && hay[i + j] == needle[j]) j++;
                if (j == needle.Length) return i;
            }
            return -1;
        }

        private static async Task Write(NetworkStream s, int code, string type, string body, string extraHeaders, CancellationToken ct)
        {
            var bytes = Encoding.UTF8.GetBytes(body ?? "");
            var sb = new StringBuilder();
            sb.Append("HTTP/1.1 ").Append(code).Append(' ').Append(Reason(code)).Append("\r\n");
            if (bytes.Length > 0) sb.Append("Content-Type: ").Append(type).Append("; charset=utf-8\r\n");
            sb.Append("Content-Length: ").Append(bytes.Length).Append("\r\n");
            sb.Append("Connection: close\r\n");
            if (!string.IsNullOrEmpty(extraHeaders)) sb.Append(extraHeaders);
            sb.Append("\r\n");
            var head = Encoding.ASCII.GetBytes(sb.ToString());
            await s.WriteAsync(head, 0, head.Length, ct);
            if (bytes.Length > 0) await s.WriteAsync(bytes, 0, bytes.Length, ct);
            await s.FlushAsync(ct);
        }

        private static string Reason(int code)
        {
            switch (code)
            {
                case 200: return "OK";
                case 202: return "Accepted";
                case 400: return "Bad Request";
                case 401: return "Unauthorized";
                case 403: return "Forbidden";
                case 404: return "Not Found";
                case 405: return "Method Not Allowed";
                default: return "Internal Server Error";
            }
        }

        // ---------------------------------------------------------------- routing + JSON-RPC

        private static async Task<(int code, string type, string body, string extra)> Route(Request req, McpSessions sessions, CancellationToken stop)
        {
            string path = req.Path.Split('?')[0].TrimEnd('/');
            if (!string.Equals(path, Endpoint, StringComparison.Ordinal))
                return (404, "text/plain", "AutoGAD MCP server: the endpoint is " + Endpoint, null);

            // A browser page cannot reach this server: loopback plus a token, and no cross-origin requests at all.
            if (req.Header("Origin") != null)
                return (403, "text/plain", "cross-origin requests are not accepted", null);
            if (!Authorized(req.Header("Authorization")))
                return (401, "text/plain", "missing or wrong bearer token (see AUTOGADMCP in AutoCAD)", "WWW-Authenticate: Bearer\r\n");

            string session = req.Header("Mcp-Session-Id");
            if (!sessions.Lookup(session, out string client))
                return (404, "text/plain", "MCP session expired. Initialize again.", null);

            switch (req.Method)
            {
                case "POST": break;
                case "DELETE":
                    if (session != null) sessions.End(session);
                    return (200, "text/plain", "", null);
                case "GET": return (405, "text/plain", "no server-initiated stream", "Allow: POST, DELETE\r\n");
                default: return (405, "text/plain", "", "Allow: POST, DELETE\r\n");
            }

            JsonNode node;
            try { node = JsonNode.Parse(Encoding.UTF8.GetString(req.Body)); }
            catch (Exception ex) { return (200, "application/json", Error(null, -32700, "parse error: " + ex.Message).ToJsonString(), null); }

            var msg = node as JsonObject;
            if (msg == null)
                return (200, "application/json", Error(null, -32600, node is JsonArray ? "batches are not supported" : "invalid request").ToJsonString(), null);

            var prm = msg["params"] as JsonObject;
            string method = Str(msg, "method");
            if (msg["id"] == null || method == null)
            {
                if (method == "notifications/cancelled" && prm?["requestId"] != null)
                    Activity.Cancel(session, prm["requestId"].ToJsonString());
                return (202, "text/plain", "", null);
            }

            var resp = await Dispatch(msg, session, client, req.Header("X-AutoGAD-Agent"), stop);
            string extra = null;
            if (method == "initialize" && !stop.IsCancellationRequested)
            {
                string key = sessions.Start(Str(prm?["clientInfo"] as JsonObject, "name"),
                    req.Header("X-AutoGAD-Agent"), out string agent);
                if (stop.IsCancellationRequested) sessions.End(key);
                else Log("MCP: " + agent + " connected.", stop, showConnection: true);
                extra = "Mcp-Session-Id: " + key + "\r\n";
            }
            return (200, "application/json", resp.ToJsonString(), extra);
        }

        private static bool Authorized(string header)
        {
            var tok = _token;
            if (string.IsNullOrEmpty(header) || string.IsNullOrEmpty(tok)) return false;
            const string prefix = "Bearer ";
            if (!header.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return false;
            var given = Encoding.UTF8.GetBytes(header.Substring(prefix.Length).Trim());
            var want = Encoding.UTF8.GetBytes(tok);
            return given.Length == want.Length && CryptographicOperations.FixedTimeEquals(given, want);
        }

        private static JsonObject Error(JsonNode id, int code, string message) => new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id?.DeepClone(),
            ["error"] = new JsonObject { ["code"] = code, ["message"] = message }
        };

        private static JsonObject Result(JsonNode id, JsonNode result) => new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id?.DeepClone(),
            ["result"] = result
        };

        private static async Task<JsonObject> Dispatch(JsonObject msg, string session, string client, string label, CancellationToken stop)
        {
            var id = msg["id"];
            string method = null;
            try { method = msg["method"]?.GetValue<string>(); } catch { }
            var prm = msg["params"] as JsonObject ?? new JsonObject();

            switch (method)
            {
                case "initialize":
                    return Result(id, new JsonObject
                    {
                        ["protocolVersion"] = ProtocolVersion,
                        ["capabilities"] = new JsonObject { ["tools"] = new JsonObject { ["listChanged"] = false } },
                        ["serverInfo"] = new JsonObject { ["name"] = "AutoGAD", ["version"] = Config.Version },
                        ["instructions"] = _visualEditing ? Instructions + " " + VisualSteps.Guidance : Instructions
                    });

                case "ping":
                    return Result(id, new JsonObject());

                case "autogad/status":
                    var status = Activity.Status();
                    status["version"] = Config.Version;
                    status["visual_editing"] = _visualEditing;
                    return Result(id, status);

                case "tools/list":
                    var tools = _tools.DeepClone();
                    if (_visualEditing)
                        foreach (var t in tools.AsArray())
                            if ((string)t["name"] is "draw" or "modify" or "query_entities" or "get_selection" or "run_command" or "set_layer_state")
                                t["description"] = VisualSteps.Guidance + " " + (string)t["description"];
                    return Result(id, new JsonObject { ["tools"] = tools });

                case "tools/call":
                    return await CallTool(id, prm, session, client, label, stop);

                default:
                    return Error(id, -32601, "method not found: " + method);
            }
        }

        private const string Instructions =
            "These tools act on the drawing that is ACTIVE in the running AutoCAD, through the live database. " +
            "Start with list_drawings / get_context to see what is open and the drawing's units, layers and extents. " +
            "Coordinates are drawing units (INSUNITS in the context). Write tools (draw, modify, create_text, create_table, " +
            "edit_table, save_drawing, ...) show the user a confirmation dialog inside AutoCAD unless auto-approve is on; " +
            "a declined call returns 'User declined'. Agents may submit calls concurrently. AutoCAD runs them in order. " +
            "When sharing a connection, pass a distinct, consistent agent_name on each tool call. " +
            "Check the active drawing before editing. Calls are refused while the " +
            "user is chatting with AutoGAD in AutoCAD. Verify what you drew with query_entities. To hand a file back, " +
            "save_drawing writes .dwg or .dxf; open_drawing opens one (a .dxf you generated, for instance).";

        private static async Task<JsonObject> CallTool(JsonNode id, JsonObject prm, string session, string client, string label, CancellationToken stop)
        {
            string name = null;
            try { name = prm["name"]?.GetValue<string>(); } catch { }
            if (string.IsNullOrEmpty(name) || !Known(name)) return Error(id, -32602, "unknown tool: " + name);
            var args = prm["arguments"] as JsonObject ?? new JsonObject();

            var clock = System.Diagnostics.Stopwatch.StartNew();
            string text; bool err;
            try
            {
                if (args.Remove("agent_name", out var value) && value is JsonValue v && v.TryGetValue<string>(out var alias))
                    label = alias;
                text = await Activity.Run(session, id.ToJsonString(), client, label, name, () => Execute(name, args), stop,
                    target: name == "modify" ? Str(args, "handles") : name == "set_text" ? Str(args, "handle") : null);
                err = ToolErrors.IsFailure(text);
                if (text != null && text.Length > MaxResultChars)
                    text = text.Substring(0, MaxResultChars) + "\n…[truncated: result too large; ask for a narrower query]";
            }
            catch (Exception ex) { text = "Error: " + ex.Message; err = true; }

            long ms = clock.ElapsedMilliseconds;
            Log("MCP: " + name + (err ? " failed" : " ok") + " (" + ms + " ms)");
            Telemetry.Feature("mcp_call", new Dictionary<string, object> { ["tool"] = name, ["ok"] = !err, ["ms"] = ms });
            return ToolResult(id, text ?? "", err);
        }

        private static JsonObject ToolResult(JsonNode id, string text, bool isError)
        {
            var r = new JsonObject
            {
                ["content"] = new JsonArray { new JsonObject { ["type"] = "text", ["text"] = text } }
            };
            if (isError) r["isError"] = true;
            // Include the current preference for agents that cached initialize and tools/list.
            if (_visualEditing)
                r["content"].AsArray().Add(new JsonObject { ["type"] = "text", ["text"] = VisualSteps.Guidance });
            return Result(id, r);
        }

        private static bool Known(string name)
        {
            foreach (var t in _tools)
                if (string.Equals((string)t["name"], name, StringComparison.Ordinal)) return true;
            return false;
        }

        // ---------------------------------------------------------------- main-thread execution

        private static async Task<string> Execute(string name, JsonObject input)
        {
            Overlay.ShowActivity();
            switch (name)
            {
                case "list_drawings": return ListDrawings();
                case "open_drawing":
                    try { return OpenDrawing(input); }
                    finally { RefreshDrawing(); }
            }
            var doc = AcApp.DocumentManager.MdiActiveDocument;
            if (doc == null) return "Error: no drawing is open in AutoCAD - call open_drawing (or start a new drawing) first.";
            if (name == "save_drawing") return SaveDrawing(doc, input);

            var (user, drawing) = AutoGadApp.MemoriesFor(doc);
            return await AgentTools.ExecuteAsync(name, input, doc, user, drawing);
        }

        private static string ListDrawings()
        {
            var active = AcApp.DocumentManager.MdiActiveDocument;
            var arr = new JsonArray();
            foreach (Document d in AcApp.DocumentManager)
            {
                arr.Add(new JsonObject
                {
                    ["name"] = d.Name,
                    ["path"] = d.IsNamedDrawing ? d.Name : null,
                    ["active"] = ReferenceEquals(d, active),
                    ["read_only"] = d.IsReadOnly
                });
            }
            return new JsonObject { ["count"] = arr.Count, ["drawings"] = arr }.ToJsonString();
        }

        private static string OpenDrawing(JsonObject input)
        {
            string path = Str(input, "path");
            if (string.IsNullOrWhiteSpace(path)) return "Error: path is required.";
            path = System.IO.Path.GetFullPath(path);
            if (!File.Exists(path)) return "Error: file not found: " + path;

            // already open? just activate it
            foreach (Document d in AcApp.DocumentManager)
            {
                if (string.Equals(d.Name, path, StringComparison.OrdinalIgnoreCase))
                {
                    AcApp.DocumentManager.MdiActiveDocument = d;
                    return "Activated (already open): " + path;
                }
            }
            try
            {
                var doc = AcApp.DocumentManager.Open(path, false);
                if (doc == null) return "Error: AutoCAD could not open " + path;
                AcApp.DocumentManager.MdiActiveDocument = doc;
                return "Opened: " + path;
            }
            catch (Exception ex) { return "Error: " + ex.Message + " (a command may be running in AutoCAD; finish it first)"; }
        }

        private static string SaveDrawing(Document doc, JsonObject input)
        {
            string path = Str(input, "path");
            if (string.IsNullOrWhiteSpace(path))
            {
                if (!doc.IsNamedDrawing) return "Error: this drawing has never been saved - pass a path (.dwg or .dxf).";
                path = doc.Name;
            }
            path = System.IO.Path.GetFullPath(path);
            bool dxf = string.Equals(System.IO.Path.GetExtension(path), ".dxf", StringComparison.OrdinalIgnoreCase);
            if (!dxf && !string.Equals(System.IO.Path.GetExtension(path), ".dwg", StringComparison.OrdinalIgnoreCase))
                return "Error: the path must end in .dwg or .dxf.";

            if (!Approval.Confirm("Save the drawing", (dxf ? "DXF: " : "DWG: ") + path + (File.Exists(path) ? "\n(the file exists and will be overwritten)" : "")))
                return "User declined the save.";
            try
            {
                Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path));
                using (doc.LockDocument())
                {
                    if (dxf) doc.Database.DxfOut(path, 16, true);
                    else doc.Database.SaveAs(path, true, DwgVersion.Current, doc.Database.SecurityParameters);   // true = rename the document too
                }
                return "Saved: " + path;
            }
            catch (Exception ex) { return "Error: " + ex.Message; }
        }

        // ---------------------------------------------------------------- tool list

        private static JsonArray BuildTools()
        {
            var arr = new JsonArray();
            foreach (var t in AgentTools.Schemas()) arr.Add(ToMcp((JsonObject)t));

            arr.Add(ToMcp(AgentTools.Tool("list_drawings",
                "List the drawings open in AutoCAD and which one is active. Every other tool works on the active one.",
                AgentTools.Props())));
            arr.Add(ToMcp(AgentTools.Tool("open_drawing",
                "Open a .dwg or .dxf file in AutoCAD (or activate it if it is already open) and make it the active drawing.",
                AgentTools.Props(("path", "string", "Full path of the file to open.")), new[] { "path" })));
            arr.Add(ToMcp(AgentTools.Tool("save_drawing",
                "Save the active drawing. A .dxf path writes DXF (text), a .dwg path writes DWG; no path = save in place. Asks the user to confirm.",
                AgentTools.Props(("path", "string", "Optional full path ending in .dwg or .dxf. Omit to save the drawing under its own name.")))));
            return arr;
        }

        /// <summary>Anthropic tool schema → MCP tool description (same JSON Schema, different key, plus hints).</summary>
        private static JsonObject ToMcp(JsonObject t)
        {
            string name = (string)t["name"];
            var schema = (JsonObject)t["input_schema"].DeepClone();
            schema["properties"]["agent_name"] = new JsonObject {
                ["type"] = "string", ["description"] = "Optional short, stable display name for your agent on the drawing."
            };
            return new JsonObject
            {
                ["name"] = name,
                ["description"] = (string)t["description"],
                ["inputSchema"] = schema,
                ["annotations"] = new JsonObject
                {
                    ["readOnlyHint"] = ReadOnlyTools.Contains(name),
                    ["destructiveHint"] = !ReadOnlyTools.Contains(name),
                    ["openWorldHint"] = false
                }
            };
        }

        // ---------------------------------------------------------------- helpers

        private static string Str(JsonObject o, string k)
        {
            var n = o?[k];
            try { return n == null ? null : n.GetValue<string>(); } catch { return n?.ToString(); }
        }

        /// <summary>One line on the AutoCAD command line, from any thread.</summary>
        private static void Log(string text, CancellationToken stop = default, bool showConnection = false)
        {
            try
            {
                if (_ui == null || _ui.IsDisposed) return;
                _ui.BeginInvoke(new Action(() =>
                {
                    if (stop.IsCancellationRequested) return;
                    try
                    {
                        if (showConnection) Overlay.ShowActivity();
                        AcApp.DocumentManager.MdiActiveDocument?.Editor.WriteMessage("\nAutoGAD " + text + "\n");
                    }
                    catch { }
                }));
            }
            catch { }
        }
    }
}
