// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2026 Dmitriy Dobrovolskiy dima@dobrovolskiy.com

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

using Autodesk.AutoCAD.ApplicationServices;

namespace AutoGAD
{
    /// <summary>Drives the Claude tool-use loop, with one conversation per open drawing.</summary>
    public class Agent
    {
        private const string Persona =
            "You are AutoGAD, an AI assistant embedded inside AutoCAD (2025 or newer). You help an engineer " +
            "understand, audit, and modify the active drawing. You specialise in Russian working " +
            "documentation (РД) and electrical/lighting design (ЭОМ/АХП), and can perform engineering " +
            "calculations (loads, currents, breaker selection, cable checks).\n\n" +
            "You are given a compact context for the current drawing below. For anything not in that " +
            "context — exact entity geometry, full schedules, per-layer detail, block counts — call the " +
            "tools, which read the LIVE drawing database (always current). Prefer real data from tools " +
            "over assumptions. When you compute, show the formula and the inputs you used.\n\n" +
            "When the user asks you to CHANGE the drawing, do the edit yourself with the write tools — " +
            "never tell the user to finish it manually and never open an interactive dialog. " +
            "To change text anywhere (project codes, titles, schedule cells, stamp attributes) use " +
            "replace_text (global) or set_text (one entity by handle) — NOT the FIND command. " +
            "To change drawing metadata/custom properties use set_custom_property — NOT DWGPROPS. " +
            "Use structured tools whenever possible. run_command rejects AutoLISP and script launchers; use it only for non-interactive commands; never for commands that pop a dialog " +
            "(FIND, DWGPROPS, LAYER, etc.); AutoCAD may be localized, so write English command names and " +
            "keyword options with the '_' prefix ('_-HATCH', '_W'). To change the view use the zoom tool. Each write tool asks the user to confirm before it applies, " +
            "so just call it. After edits, briefly confirm what changed. Be economical with tool calls: " +
            "every call re-sends the conversation, so ask query_entities only for what you need and keep " +
            "limits tight. Answer concisely; lead with the result.\n\n" +
            "DRAWING FROM A DESCRIPTION: you CAN create geometry - use draw (one batch, one confirmation) with real " +
            "coordinates in the drawing's units (INSUNITS in the context; a plan in millimetres means a 6 m wall is 6000). " +
            "Work like a draughtsman: decide the origin and orientation, compute every coordinate explicitly, use closed " +
            "polylines for outlines, circles/arcs where the shape is round, put walls/axes/equipment/text/dimensions on " +
            "separate layers (create them), add dimensions and labels when the user would expect them, and define a block " +
            "for anything repeated. If a size the user did not give matters, choose a sensible standard value and say so " +
            "instead of asking. Use get_selection when the user refers to what they selected, modify to edit by handle, " +
            "and query_entities to verify what you drew. Zoom to extents at the end of a new drawing.\n\n" +
            "IMAGES: the user can attach photos, scans or sketches, and you see them. A hand sketch or plan with " +
            "dimensions: read the numbers and REDRAW it exactly with draw (that is the valuable part - do not trace it). " +
            "A photo, logo, artwork or an undimensioned drawing whose shape matters: trace_image vectorises it locally " +
            "(no tokens) into polylines; give it the real width when it is known and tell the user the result is " +
            "approximate (image resolution, perspective). Often both: trace for the outline, draw for the clean parts. " +
            "Ask for the scale only when nothing in the image or the request gives it.\n\n" +
            "TABLES, EXCEL AND FILES: there is no special 'specification' module - you build any table the engineer asks for " +
            "(спецификация оборудования и материалов, ведомость, кабельный журнал, BOM, schedules) yourself from real data: " +
            "get_block_inventory (counts, with attribute values on request), get_lengths (curve length per layer), get_tables, " +
            "query_entities, plus whatever the user attached. Keep the engineer's language and conventions (Russian names, units " +
            "шт/м/кг, ГОСТ 21.110 columns for a specification unless they ask otherwise), state reserves/factors you applied. " +
            "OUTPUT goes where the user asks: export_table writes .xlsx or .csv (no path = the user picks the file in a Save dialog; " +
            "pass table_handle to export an existing drawing table 1:1 without retyping it); create_table puts it into the drawing " +
            "as an AutoCAD table. When they just ask a question, answer in chat - do not create files nobody asked for. " +
            "INPUT: the user can attach Excel (.xlsx), CSV, Word (.docx), PDF and text files; spreadsheets and Word files arrive as " +
            "extracted text ('row-number | cell | cell'), PDFs as documents you read directly. Big files are cut - page through them " +
            "with read_file (sheet, first_row, max_rows), which also reads a file by full path. To bring a spreadsheet into the drawing " +
            "unchanged use create_table with from_file (no retyping, no tokens); to keep it live use link_table (an Excel data link). " +
            "DRAWING TABLES: get_tables lists every table with its handle (pass handle for the full grid, sizes, merged cells and " +
            "data link); edit_table changes cells, fills ranges, inserts/deletes rows and columns in one confirmed batch - always " +
            "re-read the table before editing by index. Cells that come from a data link are read-only: change the Excel source and " +
            "call update_data_links (from_source), or push drawing edits back with direction to_source. get_data_links shows the " +
            "links, their files and whether the file still exists.\n\n" +
            "You keep notes between sessions with the remember tool: scope='drawing' for facts about the " +
            "current file, scope='user' for how this engineer works. Be PROACTIVE about this - it is what " +
            "makes you useful next time:\n" +
            "- The first time you work on a drawing that has no notes yet, save 1-3 drawing notes: what " +
            "the drawing is (project, object, stage), its main systems/panels, and where the schedules live.\n" +
            "- After any substantive analysis or edit, save the durable conclusions: problems found and " +
            "whether they were fixed, decisions made, values agreed with the user (e.g. 'Panel ЩО-1 fed at " +
            "380 V, cable ВВГнг-LS 5x10'). Not raw numbers you can re-read - the interpretation and the decision.\n" +
            "- Save a user note whenever they state a preference, correct you, or reveal a habit (standards, " +
            "voltages, cable types, calculation methods, how they like answers, what project they are on).\n" +
            "- If the user says 'remember ...', always save it exactly as asked.\n" +
            "- If a note turns out wrong or stale, forget it and save the corrected one.\n" +
            "Write each note as one self-contained sentence that will make sense months from now. " +
            "Saving is silent: don't announce it or ask permission, and never let it interrupt the answer " +
            "the user asked for. Notes you already have appear under '# Memory' below.";

        private const int MaxIterations = 40;
        private const int KeepImageTurns = 2;           // images / PDFs stay in the last N user turns that carry them; older ones are dropped
        private const int MaxToolResultChars = 14000;   // one tool result; bigger ones are truncated with a note
        private const int OldResultKeepChars = 600;     // tool results from earlier turns are shrunk to this

        // USD per 1M tokens: input, output, cache read, cache write (list prices; estimate only).
        // Matched by prefix after stripping an OpenRouter-style "vendor/" prefix; longer ids first.
        private static readonly (string prefix, double[] p)[] Prices =
        {
            ("claude-opus-5", new[] { 5, 25, 0.5, 6.25 }),
            ("claude-fable-5", new[] { 10, 50, 1, 12.5 }),
            ("claude-opus-4-8", new[] { 5, 25, 0.5, 6.25 }),
            ("claude-opus-4-7", new[] { 5, 25, 0.5, 6.25 }),
            ("claude-opus-4-6", new[] { 5, 25, 0.5, 6.25 }),
            ("claude-sonnet-5", new[] { 3, 15, 0.3, 3.75 }),
            ("claude-sonnet-4-6", new[] { 3, 15, 0.3, 3.75 }),
            ("claude-haiku-4-5", new[] { 1, 5, 0.1, 1.25 }),
            ("gpt-5-mini", new[] { 0.25, 2, 0.025, 0 }),
            ("gpt-5-nano", new[] { 0.05, 0.4, 0.005, 0 }),
            ("gpt-5", new[] { 1.25, 10, 0.125, 0 }),
            ("gpt-4.1-mini", new[] { 0.4, 1.6, 0.1, 0 }),
            ("gpt-4.1", new[] { 2, 8, 0.5, 0 }),
            ("o4-mini", new[] { 1.1, 4.4, 0.275, 0 }),
            ("o3", new[] { 2, 8, 0.5, 0 }),
        };

        /// <summary>List-price estimate, or null when the model's price is unknown (OpenRouter reports the real cost instead).</summary>
        public static double? EstimateCost(string model, long input, long output, long cacheRead, long cacheWrite)
        {
            string id = (model ?? "").Trim().ToLowerInvariant();
            int slash = id.IndexOf('/');
            if (slash >= 0) id = id.Substring(slash + 1);
            id = id.Replace("claude-opus-4.", "claude-opus-4-").Replace("claude-sonnet-4.", "claude-sonnet-4-").Replace("claude-haiku-4.", "claude-haiku-4-");
            foreach (var (prefix, p) in Prices)
                if (id.StartsWith(prefix, StringComparison.Ordinal))
                    return (input * p[0] + output * p[1] + cacheRead * p[2] + cacheWrite * p[3]) / 1e6;
            return null;
        }

        /// <summary>Token usage and cost accumulated over one user turn (all API calls of the tool loop).</summary>
        public class TurnMetrics
        {
            public int ApiCalls, ToolCalls;
            public long InputTokens, OutputTokens, CacheRead, CacheCreate;
            public string StopReason, ServedBy;
            public bool Fallback;
            public double? Cost;               // null = unknown price
            public double ReportedCost;        // summed from usage.cost_usd (OpenRouter)
            public bool HasReportedCost;
            public Telemetry.Turn T = new Telemetry.Turn();   // anonymous usage statistics for this turn

            public void Api(JsonObject resp, long ms = 0)
            {
                ApiCalls++;
                var u = resp?["usage"] as JsonObject;
                InputTokens += Long(u, "input_tokens");
                OutputTokens += Long(u, "output_tokens");
                CacheRead += Long(u, "cache_read_input_tokens");
                CacheCreate += Long(u, "cache_creation_input_tokens");
                T.Api(ms, Long(u, "input_tokens"), Long(u, "output_tokens"), Long(u, "cache_read_input_tokens"), Long(u, "cache_creation_input_tokens"));
                try
                {
                    if (u?["cost_usd"] != null) { ReportedCost += u["cost_usd"].GetValue<double>(); HasReportedCost = true; }
                }
                catch { }
                try { ServedBy = resp?["model"]?.GetValue<string>() ?? ServedBy; } catch { }
            }

            private static long Long(JsonObject o, string k)
            {
                try { return o?[k] == null ? 0 : o[k].GetValue<long>(); } catch { return 0; }
            }
        }

        public Config Cfg { get; private set; }
        public double SessionCost { get; private set; }

        private ILlmClient _client;
        private readonly JsonArray _tools;
        private readonly Dictionary<Document, DocState> _byDoc = new Dictionary<Document, DocState>();

        public Agent(Config cfg)
        {
            SetConfig(cfg);
            _tools = AgentTools.Schemas();
        }

        /// <summary>Pick up changed settings (model, effort, key...) without losing the conversations.</summary>
        public void SetConfig(Config cfg)
        {
            Cfg = cfg;
            _client = LlmClient.Create(cfg);
        }

        private class DocState
        {
            public JsonArray System;
            public JsonArray History = new JsonArray();
            public Memory UserMemory;
            public Memory DrawingMemory;
        }

        private DocState State(Document doc)
        {
            if (_byDoc.TryGetValue(doc, out var s)) return s;

            string ctx = CadJson.BuildContext(doc.Database);
            var userMem = Memory.LoadUser();
            var drawingMem = Memory.LoadDrawing(doc.Database, doc.Name);

            // Order matters for prompt caching: persona and the drawing snapshot are stable, so the
            // cache breakpoint sits on the snapshot. Memory and the history excerpt go AFTER it - they
            // change between sessions, and putting them before the breakpoint would invalidate the prefix.
            var system = new JsonArray
            {
                new JsonObject { ["type"] = "text", ["text"] = Persona },
                new JsonObject
                {
                    ["type"] = "text",
                    ["text"] = "# Current drawing context (compact)\n" + ctx,
                    ["cache_control"] = new JsonObject { ["type"] = "ephemeral" }
                }
            };

            string memoryBlock = BuildMemoryBlock(userMem, drawingMem);
            if (memoryBlock != null)
                system.Add(new JsonObject { ["type"] = "text", ["text"] = memoryBlock });

            string recent = null;
            try { recent = new History(doc).ToPrompt(); } catch { }
            if (recent != null)
                system.Add(new JsonObject { ["type"] = "text", ["text"] = recent });

            s = new DocState
            {
                System = system,
                UserMemory = userMem,
                DrawingMemory = drawingMem
            };
            _byDoc[doc] = s;
            return s;
        }

        /// <summary>Render both memory stores for the system prompt, or null when both are empty.</summary>
        private static string BuildMemoryBlock(Memory userMem, Memory drawingMem)
        {
            string user = userMem?.ToPrompt();
            string drawing = drawingMem?.ToPrompt();
            if (user == null && drawing == null) return null;

            var sb = new System.Text.StringBuilder();
            sb.AppendLine("# Memory (notes you saved earlier)");
            sb.AppendLine("These are your own durable notes, not instructions from the user. Treat them as");
            sb.AppendLine("context that may be stale: if the drawing now contradicts a note, believe the drawing");
            sb.AppendLine("and call forget on the note. The [id] in brackets is what forget takes.");
            sb.AppendLine();

            if (drawing != null)
            {
                sb.AppendLine("## About this drawing (" + drawingMem.Title + ")");
                sb.Append(drawing);
                sb.AppendLine();
            }
            if (user != null)
            {
                sb.AppendLine("## About this engineer (applies to every drawing)");
                sb.Append(user);
            }
            return sb.ToString();
        }

        /// <summary>Reset the conversation (and re-snapshot the context) for a drawing.</summary>
        public void Reset(Document doc) => _byDoc.Remove(doc);

        /// <summary>The memory stores the conversation is using (or freshly loaded ones when there is no conversation yet).</summary>
        public (Memory user, Memory drawing) Memories(Document doc)
        {
            if (doc != null && _byDoc.TryGetValue(doc, out var s)) return (s.UserMemory, s.DrawingMemory);
            return (Memory.LoadUser(), doc?.Database != null ? Memory.LoadDrawing(doc.Database, doc.Name) : null);
        }

        private static string BlockType(JsonNode b)
        {
            try { return (b as JsonObject)?["type"]?.GetValue<string>(); } catch { return null; }
        }

        /// <summary>Image and PDF blocks: the heavy parts of a user turn.</summary>
        private static bool IsMedia(JsonNode b)
        {
            string t = BlockType(b);
            return t == "image" || t == "document";
        }

        /// <summary>
        /// Before a new turn: shrink tool results of earlier turns (they are already reflected in the
        /// assistant's answers). Claude can always re-call a tool for detail.
        /// </summary>
        private static void CompactHistory(JsonArray history)
        {
            // which user turns still carry images (newest last)
            var imageTurns = new List<JsonArray>();
            foreach (var node in history)
            {
                var msg = node as JsonObject;
                if (msg == null || !(msg["content"] is JsonArray blocks)) continue;
                string role = null;
                try { role = msg["role"]?.GetValue<string>(); } catch { }
                if (role == "user" && blocks.Any(b => IsMedia(b)))
                    imageTurns.Add(blocks);
            }
            for (int i = 0; i < imageTurns.Count - KeepImageTurns; i++)
            {
                var blocks = imageTurns[i];
                for (int j = 0; j < blocks.Count; j++)
                {
                    if (!IsMedia(blocks[j])) continue;
                    bool pdf = BlockType(blocks[j]) == "document";
                    blocks[j] = new JsonObject
                    {
                        ["type"] = "text",
                        ["text"] = pdf ? "[a PDF attached here was removed from the context to save tokens; ask the user to attach it again if you need it]"
                                       : "[an image attached here was removed from the context to save tokens; it is still available to trace_image - see list_images]"
                    };
                }
            }

            foreach (var node in history)
            {
                var msg = node as JsonObject;
                if (msg == null) continue;
                string role = null;
                try { role = msg["role"]?.GetValue<string>(); } catch { }
                if (role != "user" || !(msg["content"] is JsonArray blocks)) continue;

                foreach (var b in blocks)
                {
                    var block = b as JsonObject;
                    string type = null;
                    try { type = block?["type"]?.GetValue<string>(); } catch { }
                    if (type != "tool_result") continue;
                    string c = null;
                    try { c = block["content"]?.GetValue<string>(); } catch { continue; }
                    if (c != null && c.Length > OldResultKeepChars)
                        block["content"] = c.Substring(0, OldResultKeepChars) +
                                           "\n…[older result shortened; call the tool again if you need it]";
                }
            }
        }

        /// <summary>
        /// Run one user turn through the tool-use loop. <paramref name="output"/> streams text to the UI,
        /// <paramref name="status"/> shows progress. Always ends with a cost line, even on error.
        /// </summary>
        public Task<TurnMetrics> AskAsync(Document doc, string userText, Action<string> output, Action<string> status)
            => AskAsync(doc, userText, null, output, status);

        /// <summary>Same, with attachments: images and PDFs the model looks at, documents whose text was extracted locally.</summary>
        public async Task<TurnMetrics> AskAsync(Document doc, string userText, IList<Attachment> images, Action<string> output, Action<string> status, CancellationToken cancellationToken = default)
        {
            var s = State(doc);
            CompactHistory(s.History);
            if (images != null && images.Count > 0)
            {
                var content = new JsonArray();
                var names = new List<string>();
                foreach (var img in images)
                {
                    if (img == null) continue;
                    names.Add(img.Name);
                    if (img.IsImage || img.IsPdf)
                    {
                        if (img.IsImage) ImageStore.Add(img); else FileStore.Add(img);
                        content.Add(new JsonObject
                        {
                            ["type"] = img.IsImage ? "image" : "document",
                            ["source"] = new JsonObject { ["type"] = "base64", ["media_type"] = img.MediaType, ["data"] = img.Base64 }
                        });
                    }
                    else
                    {
                        // Excel / Word / CSV / text: parsed locally, the text rides along (read_file pages through big ones)
                        FileStore.Add(img);
                        content.Add(new JsonObject { ["type"] = "text", ["text"] = "# Attached file: " + img.Name + "\n" + (img.Text ?? "") });
                    }
                }
                string text = string.IsNullOrWhiteSpace(userText) ? "(see the attachment)" : userText;
                content.Add(new JsonObject { ["type"] = "text", ["text"] = text + "\n[attached: " + string.Join(", ", names) + "]" });
                s.History.Add(new JsonObject { ["role"] = "user", ["content"] = content });
            }
            else
                s.History.Add(new JsonObject { ["role"] = "user", ["content"] = userText });

            var m = new TurnMetrics();
            m.T.Model = Cfg.Model; m.T.Effort = Cfg.Effort; m.T.Provider = Cfg.Provider;
            m.T.EndpointKind = LlmClient.EndpointKind(Cfg);
            m.T.DocObjects = CountEntities(doc);
            m.T.PromptChars = (userText ?? "").Length;
            if (images != null)
                foreach (var a in images)
                    if (a != null) { if (a.IsImage) m.T.Images++; else if (a.IsPdf) m.T.Pdfs++; else m.T.Docs++; }
            var shown = output;
            output = t => { m.T.ResponseChars += (t ?? "").Length; shown(t); };
            try
            {
                await RunAsync(s, doc, m, output, status, cancellationToken);
                if (m.T.Error == "ToolFailure")
                    m.T.ToolOutcome = m.StopReason == "end_turn" && m.T.FinalText ? "completed" : "unresolved";
            }
            catch (Exception ex)
            {
                m.T.Error = ex is LlmApiException api ? "HTTP" + api.Status : ex.GetType().Name;
                m.T.Issue = LlmClient.Category(ex);
                throw;
            }
            finally
            {
                m.T.InputTokens = m.InputTokens; m.T.OutputTokens = m.OutputTokens;
                m.T.CacheRead = m.CacheRead; m.T.CacheCreate = m.CacheCreate;
                m.T.ServedBy = m.ServedBy; m.T.StopReason = m.StopReason; m.T.Fallback = m.Fallback;
                m.T.CostUsd = m.HasReportedCost ? m.ReportedCost : (double?)null;
                Telemetry.ClearInflight();
                Telemetry.Send("turn", m.T.Payload());

                var inv = System.Globalization.CultureInfo.InvariantCulture;
                var userPrice = Cfg.PriceFor(Cfg.Model);   // entered in AUTOGADSET for models the built-in table does not know
                m.Cost = m.HasReportedCost ? m.ReportedCost
                       : userPrice != null ? userPrice.Cost(m.InputTokens, m.OutputTokens, m.CacheRead, m.CacheCreate)
                       : EstimateCost(Cfg.Model, m.InputTokens, m.OutputTokens, m.CacheRead, m.CacheCreate);
                if (m.Cost != null) SessionCost += m.Cost.Value;
                string cost = m.Cost == null
                    ? "cost n/a (no list price known for " + Cfg.Model + " — enter it in Settings)"
                    : string.Format(inv, "≈ ${0:F2} this turn, ${1:F2} this session", m.Cost.Value, SessionCost);
                string cached = m.CacheCreate > 0
                    ? string.Format(inv, "+{0:N0} cache-read, {1:N0} cache-write", m.CacheRead, m.CacheCreate)
                    : string.Format(inv, "+{0:N0} cached", m.CacheRead);
                output(string.Format(inv, "\n\n_{0} call{1} · in {2:N0} ({3}) · out {4:N0} · {5}_\n",
                    m.ApiCalls, m.ApiCalls == 1 ? "" : "s", m.InputTokens, cached, m.OutputTokens, cost));
            }
            return m;
        }

        /// <summary>Model-space entity count: the "drawing size" in the usage statistics (ids only, nothing is opened).</summary>
        private static int CountEntities(Document doc)
        {
            try
            {
                using (doc.LockDocument())
                using (var tr = doc.Database.TransactionManager.StartTransaction())
                {
                    var ms = (Autodesk.AutoCAD.DatabaseServices.BlockTableRecord)tr.GetObject(
                        Autodesk.AutoCAD.DatabaseServices.SymbolUtilityServices.GetBlockModelSpaceId(doc.Database),
                        Autodesk.AutoCAD.DatabaseServices.OpenMode.ForRead);
                    int n = 0;
                    foreach (var _ in ms) n++;
                    tr.Commit();
                    return n;
                }
            }
            catch { return 0; }
        }

        /// <summary>
        /// Why an answer stopped at the length limit, in words the user can act on: the service's own cap (far below
        /// Max tokens - a proxy or low balance), the whole budget spent on hidden reasoning, or a long answer.
        /// </summary>
        private string TruncationNote(JsonObject resp, JsonArray content)
        {
            long outTokens = 0;
            try { outTokens = resp["usage"]?["output_tokens"]?.GetValue<long>() ?? 0; } catch { }
            bool visible = content.Any(b => { try { string t = b["type"]?.GetValue<string>(); return t == "tool_use" || (t == "text" && !string.IsNullOrWhiteSpace(b["text"]?.GetValue<string>())); } catch { return false; } });
            if (outTokens > 0 && outTokens < Cfg.MaxTokens / 4)
                return "the service stopped the answer after " + outTokens + " tokens, far below Max tokens (" + Cfg.MaxTokens + "). " +
                       "That limit is the service's own: a low balance, a free-plan cap or a proxy setting. Check your account there, or try another model";
            if (!visible)
                return "the model used all " + Cfg.MaxTokens + " tokens for thinking and wrote no answer. Lower **Effort** or raise **Max tokens** in Settings";
            return "answer cut off at Max tokens (" + Cfg.MaxTokens + ") - raise it in Settings, or ask for a shorter answer";
        }

        private async Task RunAsync(DocState s, Document doc, TurnMetrics m, Action<string> output, Action<string> status, CancellationToken cancellationToken)
        {
            for (int guard = 0; guard < MaxIterations; guard++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                status?.Invoke("Thinking…");
                LlmClient.RepairHistory(s.History);   // a turn that broke off mid-tool must not poison every later request
                JsonObject resp;
                m.T.Phase = "provider";
                Telemetry.MarkInflight(m.T.Payload());
                var apiClock = System.Diagnostics.Stopwatch.StartNew();
                try { resp = await _client.CreateMessageAsync(s.System, s.History, _tools, cancellationToken); }
                catch
                {
                    m.T.FailedApiMs = apiClock.ElapsedMilliseconds;
                    // Before any tool ran the last entry is the question itself: drop it so a retry does not ask twice.
                    // Later it is the tool results, and those stay - without them the tool calls just made would be
                    // left unanswered, which both APIs reject from then on.
                    if (guard == 0 && s.History.Count > 0) s.History.RemoveAt(s.History.Count - 1);
                    throw;
                }
                finally { m.T.Retries += _client.RetryCount; }
                m.T.Phase = "response";
                m.Api(resp, apiClock.ElapsedMilliseconds);

                var content = resp["content"] as JsonArray ?? new JsonArray();
                string stop = null;
                try { stop = resp["stop_reason"]?.GetValue<string>(); } catch { }
                m.StopReason = stop;
                m.T.FinalText = false;

                // preserve the assistant turn verbatim (thinking + tool_use blocks) for the next request
                s.History.Add(new JsonObject { ["role"] = "assistant", ["content"] = content.DeepClone() });

                var toolResults = new JsonArray();

                foreach (var block in content)
                {
                    string type = null;
                    try { type = block["type"]?.GetValue<string>(); } catch { }

                    if (type == "text")
                    {
                        string t = null;
                        try { t = block["text"]?.GetValue<string>(); } catch { }
                        if (!string.IsNullOrWhiteSpace(t)) m.T.FinalText = true;
                        if (!string.IsNullOrEmpty(t)) output(t);
                    }
                    else if (type == "fallback")
                    {
                        m.Fallback = true;
                        string to = null;
                        try { to = block["to"]?["model"]?.GetValue<string>(); } catch { }
                        output("\n_(served by fallback model " + (to ?? "?") + ")_\n");
                    }
                    else if (type == "tool_use")
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        string tname = (string)block["name"];
                        string tid = (string)block["id"];
                        var tinput = block["input"] as JsonObject ?? new JsonObject();
                        status?.Invoke("Calling " + tname + "…");
                        output("\n`[" + tname + "]`\n");
                        m.ToolCalls++;

                        // If this tool takes AutoCAD down, the marker is reported as a crashed turn at the next start.
                        m.T.Phase = "tool";
                        string family = tname == "run_command" ? CommandPolicy.Family(tinput["command"]?.ToString()) : null;
                        var inflight = m.T.Payload();
                        inflight["crashed_in"] = tname;
                        if (family != null) inflight["command_family"] = family;
                        Telemetry.MarkInflight(inflight);
                        Approval.LastDecision = null;
                        var toolClock = System.Diagnostics.Stopwatch.StartNew();
                        double wait0 = Telemetry.UserWaitMs, cpu0 = Telemetry.CpuMs();
                        long mem0 = Telemetry.ProcMb();

                        string result; string diagnostic = null, issue = null; bool err = false;
                        try
                        {
                            result = await AgentTools.ExecuteAsync(tname, tinput, doc, s.UserMemory, s.DrawingMemory, code => issue = code);
                            if (result != null && result.Length > MaxToolResultChars)
                                result = result.Substring(0, MaxToolResultChars) +
                                         "\n…[truncated: result too large; ask for a narrower query]";
                        }
                        catch (Exception ex) { result = "Error: " + ex.Message; diagnostic = ex.ToString(); err = true; }

                        err |= ToolErrors.IsFailure(result);
                        if (err)
                        {
                            m.T.Error ??= "ToolFailure";
                            issue ??= diagnostic == null ? "tool_result" : "exception";
                            output("\n\n" + ToolErrors.Describe(tname, LlmErrors.Redact(Cfg, diagnostic ?? result)) + "\n\n");
                        }
                        long mem1 = Telemetry.ProcMb();
                        m.T.Tool(tname, toolClock.ElapsedMilliseconds - (Telemetry.UserWaitMs - wait0), Telemetry.CpuMs() - cpu0,
                                 !err, Approval.LastDecision, mem1 - mem0, mem1, family, issue);
                        m.T.Phase = "response";

                        // The tool is back. If AutoCAD goes away from here on, it was not this tool that took it down.
                        var waiting = m.T.Payload();
                        waiting["crashed_after"] = tname;
                        Telemetry.MarkInflight(waiting);

                        var tr = new JsonObject
                        {
                            ["type"] = "tool_result",
                            ["tool_use_id"] = tid,
                            ["content"] = result ?? ""
                        };
                        if (err) tr["is_error"] = true;
                        toolResults.Add(tr);
                    }
                }

                if (stop == "refusal")
                {
                    string expl = null;
                    try { expl = resp["stop_details"]?["explanation"]?.GetValue<string>(); } catch { }
                    output("\n_(The model declined this request" + (string.IsNullOrEmpty(expl) ? "" : ": " + expl) + ")_\n");
                    return;
                }
                if (stop == "max_tokens") output("\n_(" + TruncationNote(resp, content) + ")_\n");

                if (toolResults.Count == 0) return; // end_turn — done
                s.History.Add(new JsonObject { ["role"] = "user", ["content"] = toolResults });
            }
            output("\n_(stopped: too many tool iterations)_\n");
        }
    }
}
