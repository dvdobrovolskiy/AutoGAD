// SPDX-License-Identifier: AGPL-3.0-or-later
using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace AutoGAD
{
    // Display labels are client supplied. Only the bearer token authenticates a request.
    internal sealed class McpSessions
    {
        private readonly Dictionary<string, string> _names = new();
        private readonly Queue<string> _order = new();
        private readonly McpActivity _activity;
        public McpSessions(McpActivity activity) { _activity = activity; }

        public static string Label(string text) => new string((text ?? "").Take(48)
            .Where(c => char.IsLetterOrDigit(c) || c is ' ' or '-' or '_' or '.').Take(22).ToArray()).Trim();

        public string Start(string client, string label, out string agent)
        {
            string id = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
            string name = Label(label);
            if (name.Length == 0) name = Label(client);
            if (name.Length == 0) name = "Agent";
            lock (_names)
            {
                if (_order.Count >= 128) End(_order.Dequeue());
                _order.Enqueue(id);
                _names.Add(id, name);
                agent = _activity.Connect(id, name);
            }
            return id;
        }

        public bool Lookup(string id, out string name)
        {
            name = "";
            lock (_names) return id == null || _names.TryGetValue(id, out name);
        }

        public void End(string id)
        {
            lock (_names)
                if (_names.Remove(id)) _activity.Disconnect(id);
        }
    }

    // The host updates the opaque drawing identity on its UI thread. Socket threads only
    // compare tokens. Queued and running calls share ownership with the chat palette.
    internal sealed class McpActivity
    {
        public const int Capacity = 8;
        public const int VisibleMs = 12000;
        public const int ConnectionMs = 120000;
        internal record Badge(int Color, string Agent, string Action, string State);
        private sealed record Connection(string Session, Badge Badge, long Since);
        private sealed class Slot
        {
            public string Key;
            public long LastUsed;
            public object Drawing, Observed;
            public Badge Latest;
            // A handshake can borrow a color without evicting an agent's drawing guard.
            public Connection Waiting;
        }
        private sealed class Call
        {
            public string Session, Request, Tool;
            public object Drawing;
            public Badge Badge;
            public McpDispatch Dispatch;
            public Task Frame;
            public Slot Slot;
            public bool Cancelled;
            public long Since = Environment.TickCount64;
        }

        private readonly List<Call> _calls = new();
        private readonly Slot[] _slots = Enumerable.Range(0, Capacity).Select(_ => new Slot()).ToArray();
        private readonly Action _wake;
        private bool _chat;
        public volatile object Drawing;
        public McpActivity(Action wake) { _wake = wake; }

        public bool Busy { get { lock (_calls) return _calls.Count != 0; } }
        // A single-object operation has committed. Pace its reply, but allow a
        // different session's next visual operation to use the UI during playback.
        // The dispatch still owns the queue through all tool cleanup and reporting.
        public bool TryOverlapFrame(Task frame)
        {
            lock (_calls)
            {
                if (_calls.Count < 2) return false;
                var head = _calls[0];
                var next = _calls[1];
                if (head.Dispatch.Pending || head.Frame != null || head.Session == null ||
                    !next.Dispatch.Pending || next.Session == null || next.Session == head.Session ||
                    next.Drawing == null || next.Drawing != head.Drawing ||
                    next.Tool is not ("draw" or "modify" or "query_entities" or "get_selection"))
                    return false;
                head.Frame = frame;
                return true;
            }
        }
        public Badge ActiveBadge
        {
            get
            {
                lock (_calls)
                    return _calls.Count > 0 && !_calls[0].Dispatch.Pending ? _calls[0].Badge : null;
            }
        }
        public bool TryStartChat()
        {
            lock (_calls)
            {
                if (_chat || _calls.Count != 0) return false;
                return _chat = true;
            }
        }
        public void EndChat() { lock (_calls) _chat = false; }

        private int AvailableColor() => Enumerable.Range(0, Capacity)
            .Where(i => !_calls.Any(c => c.Badge.Color == i))
            .OrderBy(i => _slots[i].Waiting?.Since ?? _slots[i].LastUsed)
            .FirstOrDefault(-1);

        public string Connect(string session, string client)
        {
            lock (_calls)
            {
                int index = AvailableColor();
                if (index < 0) return client;
                string agent = client + " · " + (index + 1);
                var badge = new Badge(index, agent, "Waiting for first action", "Connected");
                _slots[index].Waiting = new Connection(session, badge, Environment.TickCount64);
                return agent;
            }
        }

        public void Disconnect(string session)
        {
            lock (_calls)
            {
                foreach (var slot in _slots)
                    if (slot.Waiting?.Session == session) slot.Waiting = null;
                Cancel(session);
            }
        }

        public void ClearConnections()
        {
            lock (_calls)
                foreach (var slot in _slots) slot.Waiting = null;
        }

        public JsonObject Status()
        {
            lock (_calls)
            {
                var head = _calls.FirstOrDefault();
                return new JsonObject {
                    ["chat_busy"] = _chat, ["call_in_flight"] = head != null,
                    ["active_tool"] = head?.Tool, ["active_agent"] = head?.Badge.Agent,
                    ["queued_calls"] = _calls.Count(c => c.Dispatch.Pending),
                    ["waiting_for_main_thread"] = head?.Dispatch.Pending ?? false,
                    ["elapsed_ms"] = head == null ? 0 : Environment.TickCount64 - head.Since
                };
            }
        }

        public Badge[] Badges(long now)
        {
            lock (_calls)
            {
                var drawing = Drawing;
                var rows = new List<Badge>();
                foreach (var call in _calls.Where(c => drawing != null && c.Drawing == drawing))
                {
                    var badge = call.Badge;
                    if (rows.Any(b => b.Color == badge.Color)) continue;
                    rows.Add(badge with { State = call.Dispatch.Pending ? "Queued" : "Working" });
                }
                foreach (var slot in _slots.OrderByDescending(s => s.Waiting?.Since ?? s.LastUsed))
                    if (slot.Waiting is Connection waiting && now - waiting.Since < ConnectionMs)
                        rows.Add(waiting.Badge);
                    else if (drawing != null && slot.Drawing == drawing && slot.Latest != null && now - slot.LastUsed < VisibleMs &&
                        !rows.Any(b => b.Color == slot.Latest.Color))
                        rows.Add(slot.Latest);
                return rows.ToArray();
            }
        }

        // Called by both Idle and BeginInvoke. Never hold the queue lock across native work.
        public void Pump()
        {
            Call head;
            lock (_calls) head = _calls.FirstOrDefault();
            head?.Dispatch.TryStart();
        }

        public void Cancel(string session, string request = null)
        {
            if (session == null) return; // stateless clients can reuse the same request IDs
            lock (_calls)
                foreach (var call in _calls)
                    if (call.Session == session && (request == null || call.Request == request) &&
                        call.Dispatch.CancelBeforeStart("Request cancelled before execution."))
                        call.Cancelled = true;
        }

        public async Task<string> Run(string session, string request, string client, string label,
            string tool, Func<Task<string>> work, CancellationToken stop, int timeoutMs = 10000, string target = null)
        {
            label = McpSessions.Label(label);
            string key = session + "/" + label;
            var call = new Call { Session = session, Request = request, Tool = tool, Drawing = Drawing };
            call.Dispatch = new McpDispatch(() =>
            {
                if (stop.IsCancellationRequested || Environment.TickCount64 - call.Since >= timeoutMs)
                    return Task.FromResult("Error: request expired before execution. No tool ran.");
                if (tool == "list_drawings") call.Drawing = Drawing;
                if (tool != "open_drawing" && Drawing != call.Drawing)
                    return Task.FromResult("Error: active drawing changed before execution. No tool ran. Check list_drawings.");
                if (tool is not ("list_drawings" or "open_drawing" or "get_context") &&
                    call.Slot.Observed != null && call.Slot.Observed != Drawing)
                    return Task.FromResult("Error: this agent was working on a different drawing. Check list_drawings or get_context first.");
                var task = work();
                // open_drawing activates synchronously. Capture that document before yielding to the socket.
                if (tool == "open_drawing") call.Drawing = Drawing;
                return task;
            });
            lock (_calls)
            {
                if (_chat) return "Error: AutoGAD chat is busy. Retry when the turn finishes.";
                if (_calls.Count >= Capacity) return "Error: AutoGAD queue full. No tool was queued.";
                int index = session == null ? -1 : Array.FindIndex(_slots, s => s.Waiting?.Session == session);
                if (index < 0) index = Array.FindIndex(_slots, s => s.Key == key);
                if (index < 0) index = AvailableColor();
                if (_slots[index].Key != key) _slots[index] = new Slot { Key = key };
                _slots[index].Waiting = null;
                string agent = label.Length > 0 ? label : string.IsNullOrEmpty(client) ? "Agent" : client;
                call.Slot = _slots[index];
                call.Badge = new Badge(index, agent + " · " + (index + 1), Describe(tool), "Queued");
                _calls.Add(call);
            }

            string result = null;
            try
            {
                using var deadline = new CancellationTokenSource(timeoutMs);
                using var expiry = deadline.Token.Register(() => call.Dispatch.CancelBeforeStart(
                    "AutoCAD dispatch deadline expired. No tool ran. Check autogad/status."));
                using var shutdown = stop.Register(() => call.Dispatch.CancelBeforeStart(
                    "MCP server stopped before execution. No tool ran."));
                _wake();
                return result = await call.Dispatch.Completion.ConfigureAwait(false);
            }
            finally
            {
                Badge latest;
                try { latest = Outcome(call.Badge, tool, result, target); }
                catch { latest = call.Badge with { State = "Unknown" }; }
                bool more;
                lock (_calls)
                {
                    var slot = call.Slot;
                    slot.Drawing = call.Drawing;
                    slot.LastUsed = Environment.TickCount64;
                    slot.Latest = call.Cancelled ? latest with { State = "Cancelled" } : latest;
                    if ((session != null || label.Length > 0) && slot.Latest.State == "Done")
                        slot.Observed = slot.Drawing;
                    _calls.Remove(call);
                    more = _calls.Count != 0;
                }
                if (more) _wake();
                if (call.Frame != null) await call.Frame.ConfigureAwait(false);
            }
        }

        private static string Describe(string tool) => tool switch
        {
            "get_context" => "Inspect drawing",
            "query_entities" => "Inspect objects",
            "modify" => "Modify objects",
            "draw" => "Draw objects",
            _ => char.ToUpperInvariant(tool[0]) + tool.Substring(1).Replace('_', ' ')
        };

        // Only show known result formats. Keep prompts, paths and raw tool output off the overlay.
        internal static Badge Outcome(Badge badge, string tool, string result, string target = null)
        {
            if (result == null || ToolErrors.IsFailure(result)) return badge with { State = "Error" };
            if (result.StartsWith("User declined", StringComparison.OrdinalIgnoreCase)) return badge with { State = "Declined" };
            if (result.StartsWith("User cancelled", StringComparison.OrdinalIgnoreCase)) return badge with { State = "Cancelled" };
            string action = badge.Action;
            if (tool is "draw" or "modify" or "create_text" or "create_table" or "edit_table" or "trace_image" or "set_text")
            {
                var count = Regex.Match(result, @"^(?:Created |Inserted |([a-z_]+): )(\d+) (entit(?:y|ies)|polylines)\b");
                if (count.Success)
                {
                    string verb = count.Groups[1].Value switch
                    {
                        "move" => "Moved", "copy" => "Copied", "erase" or "delete" => "Erased",
                        "rotate" => "Rotated", "scale" => "Scaled", "mirror" => "Mirrored",
                        "" => "Added", _ => "Modified"
                    };
                    action = verb + " " + count.Groups[2].Value + " " + count.Groups[3].Value;
                }
                var handles = Regex.Match(result,
                    @"^(?:Created \d+ entit(?:y|ies): handles |[a-z_]+: \d+ entit(?:y|ies) processed; new handles |" +
                    @"Created text, handle |Table inserted: handle |Table )([0-9A-Fa-f]+(?:,[0-9A-Fa-f]+)*)(?=,?\s|\.|$)");
                if (handles.Success) action += "  ·  #" + handles.Groups[1].Value.Split(',')[^1];
                else if (target != null && (tool == "set_text" || count.Success && count.Groups[2].Value != "0"))
                {
                    var last = Regex.Match(target, @"(?:^|[, ;])([0-9A-Fa-f]{1,16})[, ;]*$");
                    if (last.Success) action += "  ·  #" + last.Groups[1].Value;
                }
            }
            return badge with { State = "Done", Action = action };
        }
    }
}
