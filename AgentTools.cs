// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2026 Dmitriy Dobrovolskiy dima@dobrovolskiy.com

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;

using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;

using AcApp = Autodesk.AutoCAD.ApplicationServices.Application;

namespace AutoGAD
{
    /// <summary>Defines the agent's tools and executes them against the live drawing.</summary>
    public static class AgentTools
    {
        /// <summary>JSON tool schemas sent to Claude.</summary>
        public static JsonArray Schemas()
        {
            var arr = new JsonArray
            {
                Tool("query_entities",
                    "Query entities in the drawing. Returns matching entities with geometry/properties. " +
                    "Filter by entity type (class name substring, e.g. 'Line','Circle','BlockReference','MText','Dimension','Hatch') and/or layer name. Use this to count or inspect real geometry.",
                    Props(
                        ("type", "string", "Entity class-name filter (substring, case-insensitive). Omit for all types."),
                        ("layer", "string", "Layer name filter (exact). Omit for all layers."),
                        ("handle", "string", "Inspect a single object by its hexadecimal handle."),
                        ("offset", "integer", "Skip this many matching entities. Use next_offset to continue."),
                        ("limit", "integer", "Max entities to return (default 100, capped at 48 during visual editing)."))),

                Tool("get_block_inventory",
                    "Counts of block references in model space, grouped by effective (real) block name. Use for fixture/equipment inventory " +
                    "and as the quantity source for specifications. attributes=true also groups by attribute values (type, power, mark...).",
                    Props(("attributes", "boolean", "true = one line per distinct set of attribute values within each block name."),
                          ("layer", "string", "Only blocks on this layer (exact name)."))),

                Tool("get_layers",
                    "Full layer table: name, color, on/frozen/locked state.",
                    Props()),

                Tool("get_context",
                    "Refresh and return the compact drawing context (meta, units, extents, layers, layouts, entity counts, block inventory, tables).",
                    Props()),

                Tool("zoom",
                    "Change the view of the active drawing (does not modify it, no confirmation). mode: 'extents' (everything), " +
                    "'window' (x1,y1,x2,y2 = two opposite corners, model coordinates) or 'center' (x,y + height = visible height). " +
                    "Prefer this over run_command ZOOM.",
                    Props(
                        ("mode", "string", "extents | window | center"),
                        ("x1", "number", "window: first corner X."), ("y1", "number", "window: first corner Y."),
                        ("x2", "number", "window: opposite corner X."), ("y2", "number", "window: opposite corner Y."),
                        ("x", "number", "center: X."), ("y", "number", "center: Y."),
                        ("height", "number", "center: visible height in drawing units.")), new[] { "mode" }),

                // ---- write tools (each prompts the user for confirmation unless auto-approve is on) ----
                Tool("run_command",
                    "Run one non-interactive command in the active drawing. Use the document tools to switch drawings. If execution is uncertain inspect the drawing before any further edit. AutoCAD may be localized (e.g. Russian), so use English names with the '_' prefix for the command AND its keyword options: '_.ZOOM\\n_E', '_-ZOOM\\n_W\\n0,0\\n100,100', '_REGEN'. Each \\n is Enter. Values (coordinates, layer/pattern names, numbers) take no prefix. The result reports unknown or cancelled commands and the new command-line text (prompts may be in the UI language - read the keyword list there); AutoLISP and script launchers are rejected. A command still active after 15 s without progress is sent Esc when AutoCAD is responsive; native busy operations cannot be forcibly interrupted. To move/copy/erase objects prefer modify (by handle) over command-line selection. Verify geometry changes with a query tool. The user is asked to confirm before it runs.",
                    Props(("command", "string", "The command-line text to execute, e.g. '_.ZOOM\\n_E'.")), new[] { "command" }),

                Tool("set_layer_state",
                    "Change a layer's state. action one of: on, off, freeze, thaw, lock, unlock. Optional color (ACI 1-255). User confirms first.",
                    Props(
                        ("name", "string", "Layer name."),
                        ("action", "string", "on | off | freeze | thaw | lock | unlock"),
                        ("color", "integer", "Optional ACI color index 1-255.")), new[] { "name", "action" }),

                Tool("create_text",
                    "Create a single-line text (DBText) in model space. User confirms first.",
                    Props(
                        ("text", "string", "The text string."),
                        ("x", "number", "Insertion X."),
                        ("y", "number", "Insertion Y."),
                        ("height", "number", "Text height (drawing units)."),
                        ("layer", "string", "Optional target layer (must exist; defaults to current).")),
                    new[] { "text", "x", "y", "height" }),

                Tool("replace_text",
                    "Programmatically find-and-replace a substring across the WHOLE drawing — MText, DBText, " +
                    "block attribute values, attribute definitions, MLeader text and table cells — in one pass, " +
                    "no dialog. This is the correct way to change text everywhere (e.g. a project code). " +
                    "The user confirms the count before it applies. Use this INSTEAD of the FIND command.",
                    Props(
                        ("find", "string", "Exact substring to find (case-sensitive)."),
                        ("replace", "string", "Replacement substring.")),
                    new[] { "find", "replace" }),

                Tool("set_custom_property",
                    "Set (or clear) a drawing custom property / metadata field (DWGPROPS Custom tab) directly, " +
                    "no dialog. e.g. name='ProjectCode'. Use this INSTEAD of the DWGPROPS command.",
                    Props(
                        ("name", "string", "Custom property name, e.g. ProjectCode."),
                        ("value", "string", "New value. Empty string removes the property.")),
                    new[] { "name", "value" }),

                Tool("set_text",
                    "Set the full text of one entity by its handle (DBText, MText, or a block AttributeReference). " +
                    "Use for surgical single edits; use replace_text for global changes.",
                    Props(
                        ("handle", "string", "Entity handle (hex, as returned by query_entities)."),
                        ("text", "string", "New text/contents.")),
                    new[] { "handle", "text" }),

                // ---- memory (no confirmation dialog: these write notes, never the drawing) ----
                Tool("remember",
                    "Save a durable note that will be given back to you in later sessions. Two scopes:\n" +
                    "  scope='drawing' — facts about THIS drawing: what it is, project/object code, which layers " +
                    "or blocks mean what, where the schedules live, quirks, decisions already made.\n" +
                    "  scope='user' — facts about THIS engineer that hold across drawings: standards and " +
                    "conventions they follow, preferred voltages/cable types/calculation methods, naming habits, " +
                    "how they like answers presented, ongoing projects.\n" +
                    "Save a note when you learn something durable and non-obvious that would save work next time — " +
                    "especially when the user corrects you or states a preference. Do NOT save the answer to a " +
                    "one-off question, anything you can re-read from the drawing at any time, or anything the user " +
                    "asked you to keep private. Write each note as one self-contained sentence that will still make " +
                    "sense months from now with no conversation around it.",
                    Props(
                        ("scope", "string", "'drawing' (this file only) or 'user' (all drawings)."),
                        ("text", "string", "The fact, as one self-contained sentence."),
                        ("category", "string", "Optional short tag, e.g. 'convention', 'project', 'correction', 'layout'.")),
                    new[] { "scope", "text" }),

                Tool("forget",
                    "Delete a remembered note by its id (the [id] shown in the memory listing). " +
                    "Use when a note is wrong or out of date - if it is merely incomplete, save a corrected one instead.",
                    Props(
                        ("scope", "string", "'drawing' or 'user' - which store the id belongs to."),
                        ("id", "string", "The note id to delete.")),
                    new[] { "scope", "id" }),
            };
            foreach (var t in DrawTools.Schemas()) arr.Add(t);   // draw / modify / blocks / selection / image tracing
            foreach (var t in TableTools.Schemas()) arr.Add(t);  // Excel / CSV export, attached files, drawing tables, data links
            return arr;
        }

        /// <summary>Execute a tool. Read tools run inline; write tools confirm then run in command context.</summary>
        /// <param name="userMem">Cross-drawing notes for this user.</param>
        /// <param name="drawingMem">Notes for the active drawing.</param>
        public static async Task<string> ExecuteAsync(string name, JsonObject input, Document doc,
                                                      Memory userMem = null, Memory drawingMem = null, Action<string> commandIssue = null)
        {
            switch (name)
            {
                case "query_entities": return await QueryEntities(doc, input);
                case "get_block_inventory": return BlockInventory(doc, input);
                case "get_layers": return GetLayers(doc);
                case "get_context": return CadJson.BuildContext(doc.Database);
                case "zoom": return await Zoom(doc, input);

                case "run_command": return await RunCommand(doc, input, commandIssue);
                case "set_layer_state": return await SetLayerState(doc, input);
                case "create_text": return await CreateText(doc, input);
                case "replace_text": return await ReplaceText(doc, input);
                case "set_custom_property": return await SetCustomProperty(doc, input);
                case "set_text": return await SetText(doc, input);

                case "remember": return Remember(input, userMem, drawingMem);
                case "forget": return Forget(input, userMem, drawingMem);

                case "draw":
                case "modify":
                case "define_block":
                case "get_selection":
                case "trace_image":
                case "list_images":
                    return await DrawTools.ExecuteAsync(name, input, doc);

                default:
                    if (TableTools.Handles(name)) return await TableTools.ExecuteAsync(name, input, doc);
                    return "Error: unknown tool '" + name + "'";
            }
        }

        // ---------------- memory ----------------

        /// <summary>Resolve the 'scope' argument to one of the two stores.</summary>
        private static Memory PickStore(JsonObject input, Memory userMem, Memory drawingMem, out string error)
        {
            error = null;
            string scope = (Str(input, "scope") ?? "").Trim().ToLowerInvariant();

            if (scope == "user")
            {
                if (userMem == null) { error = "Error: user memory is unavailable."; return null; }
                return userMem;
            }
            if (scope == "drawing")
            {
                if (drawingMem == null) { error = "Error: drawing memory is unavailable (no active drawing)."; return null; }
                return drawingMem;
            }
            error = "Error: scope must be 'drawing' or 'user'.";
            return null;
        }

        private static string Remember(JsonObject input, Memory userMem, Memory drawingMem)
        {
            var store = PickStore(input, userMem, drawingMem, out string error);
            if (store == null) return error;

            string text = Str(input, "text");
            if (string.IsNullOrWhiteSpace(text)) return "Error: 'text' is required.";

            try
            {
                var entry = store.Add(text, Str(input, "category"));
                Telemetry.Feature("memory_used", new Dictionary<string, object> { ["scope"] = store.Scope });   // count only; the note never leaves the machine
                return "Saved to " + store.Scope + " memory as [" + entry.Id + "]. " +
                       "It will be in your context automatically next time.";
            }
            catch (Exception ex) { return "Error: could not save the note: " + ex.Message; }
        }

        private static string Forget(JsonObject input, Memory userMem, Memory drawingMem)
        {
            var store = PickStore(input, userMem, drawingMem, out string error);
            if (store == null) return error;

            string id = Str(input, "id");
            if (string.IsNullOrWhiteSpace(id)) return "Error: 'id' is required.";

            string removed = store.Remove(id.Trim());
            return removed == null
                ? "No note with id '" + id + "' in " + store.Scope + " memory."
                : "Deleted from " + store.Scope + " memory: " + removed;
        }

        // ---------------- reads ----------------

        private static async Task<string> QueryEntities(Document doc, JsonObject input)
        {
            string typeF = Str(input, "type");
            string layerF = Str(input, "layer");
            string handle = Str(input, "handle")?.Trim();
            int offset = Math.Max(0, Int(input, "offset", 0));
            int limit = Math.Max(0, Int(input, "limit", 100));
            bool visual = McpServer.VisualEditing;
            if (visual) limit = Math.Min(VisualSteps.Limit, limit);
            var targets = new List<ObjectId>();
            var results = new List<object>();
            int scanned = 0, matched = 0;

            using (doc.LockDocument())
            using (var tr = doc.Database.TransactionManager.StartTransaction())
            {
                var ms = (BlockTableRecord)tr.GetObject(
                    SymbolUtilityServices.GetBlockModelSpaceId(doc.Database), OpenMode.ForRead);
                IEnumerable<ObjectId> candidates = ms.Cast<ObjectId>();
                if (!string.IsNullOrEmpty(handle))
                {
                    // A client following visual-mode instructions may inspect hundreds of
                    // known handles. Resolve each directly instead of rescanning the DWG.
                    ObjectId target;
                    try { target = doc.Database.GetObjectId(false, new Handle(Convert.ToInt64(handle, 16)), 0); }
                    catch { return "Error: unknown entity handle."; }
                    candidates = target.IsNull || target.IsErased ? Array.Empty<ObjectId>() : new[] { target };
                }
                foreach (ObjectId id in candidates)
                {
                    var ent = tr.GetObject(id, OpenMode.ForRead) as Entity;
                    if (ent == null || ent.OwnerId != ms.ObjectId) continue;
                    scanned++;
                    if (typeF != null && ent.GetType().Name.IndexOf(typeF, StringComparison.OrdinalIgnoreCase) < 0) continue;
                    if (layerF != null && !string.Equals(ent.Layer, layerF, StringComparison.OrdinalIgnoreCase)) continue;
                    if (++matched <= offset) continue;
                    if (visual)
                    {
                        if (targets.Count < limit) targets.Add(id);
                    }
                    else if (results.Count < limit) results.Add(CadJson.DumpEntity(ent, tr));
                }
                tr.Commit();
            }
            if (visual) await InspectEntities(doc, targets, results);
            bool more = matched - offset > results.Count;
            return CadJson.Serialize(new Dictionary<string, object>
            {
                ["scanned"] = scanned,
                ["matched"] = matched,
                ["returned"] = results.Count,
                ["truncated"] = more,
                ["next_offset"] = more && results.Count > 0 ? offset + results.Count : null,
                ["entities"] = results
            });
        }

        internal static Task InspectEntities(Document doc, List<ObjectId> targets, List<object> results)
        {
            return McpServer.RunSteps(doc, targets.Count, VisualSteps.InspectMs, i =>
            {
                var progress = McpServer.Progress(doc);
                using (doc.LockDocument())
                using (var tr = doc.Database.TransactionManager.StartOpenCloseTransaction())
                {
                    if (tr.GetObject(targets[i], OpenMode.ForRead) is not Entity entity)
                        throw new InvalidOperationException("The selected object is no longer available. Query the drawing again.");
                    results.Add(CadJson.DumpEntity(entity, tr));
                    progress?.Inspect(entity, i, targets.Count);
                }
                progress?.Show(VisualSteps.InspectMs);
                return Task.CompletedTask;
            });
        }

        private static string BlockInventory(Document doc, JsonObject input)
        {
            bool attrs = false;
            try { attrs = input?["attributes"]?.GetValue<bool>() ?? false; } catch { }
            string layerF = Str(input, "layer");
            var counts = new Dictionary<string, int>();
            using (doc.LockDocument())
            using (var tr = doc.Database.TransactionManager.StartTransaction())
            {
                var ms = (BlockTableRecord)tr.GetObject(
                    SymbolUtilityServices.GetBlockModelSpaceId(doc.Database), OpenMode.ForRead);
                foreach (ObjectId id in ms)
                {
                    var br = tr.GetObject(id, OpenMode.ForRead) as BlockReference;
                    if (br == null) continue;
                    if (layerF != null && !string.Equals(br.Layer, layerF, StringComparison.OrdinalIgnoreCase)) continue;
                    string key = CadJson.EffectiveBlockName(br, tr) ?? "?";
                    if (attrs)
                    {
                        var parts = new List<string>();
                        foreach (ObjectId aid in br.AttributeCollection)
                            if (tr.GetObject(aid, OpenMode.ForRead) is AttributeReference ar && !string.IsNullOrWhiteSpace(ar.TextString))
                                parts.Add(ar.Tag + "=" + ar.TextString.Trim());
                        if (parts.Count > 0) key += "  {" + string.Join("; ", parts) + "}";
                    }
                    CadJson.Bump(counts, key);
                }
                tr.Commit();
            }
            return CadJson.Serialize(counts.OrderByDescending(k => k.Value).ToDictionary(k => k.Key, k => (object)k.Value));
        }

        private static string GetLayers(Document doc)
        {
            var list = new List<object>();
            using (doc.LockDocument())
            using (var tr = doc.Database.TransactionManager.StartTransaction())
            {
                var lt = (LayerTable)tr.GetObject(doc.Database.LayerTableId, OpenMode.ForRead);
                foreach (ObjectId id in lt)
                {
                    var l = (LayerTableRecord)tr.GetObject(id, OpenMode.ForRead);
                    list.Add(new Dictionary<string, object>
                    {
                        ["name"] = l.Name, ["color"] = CadJson.ColorString(l.Color),
                        ["off"] = l.IsOff, ["frozen"] = l.IsFrozen, ["locked"] = l.IsLocked,
                        ["lineWeight"] = l.LineWeight.ToString()
                    });
                }
                tr.Commit();
            }
            return CadJson.Serialize(list);
        }

        // ---------------- gated writes ----------------

        /// <summary>Gate a write: auto-approve (setting or "allow all this session") or a confirm dialog.</summary>
        private static bool Confirm(string title, string detail) => Approval.Confirm(title, detail);

        private static async Task<string> RunCommand(Document doc, JsonObject input, Action<string> issue)
        {
            string Error(string code, string detail)
            {
                issue?.Invoke(code);
                return "Error: " + detail;
            }
            var docs = AcApp.DocumentManager;
            bool Active() => doc != null && ReferenceEquals(docs.MdiActiveDocument, doc);
            string Preflight()
            {
                if (!Active()) return Error("drawing_changed", "The active drawing changed. No command was queued.");
                if (!string.IsNullOrEmpty(doc.CommandInProgress))
                    return Error("busy", "Finish the active AutoCAD command first. No command was queued.");
                return null;
            }
            string cmd = CommandPolicy.Normalize(Str(input, "command"));
            string problem = CommandPolicy.Problem(cmd);
            if (problem != null) return Error("blocked", problem + " No command was queued.");
            cmd = GlobalCommandName(cmd);
            if (Preflight() is string beforeApproval) return beforeApproval;
            if (!Confirm("Run AutoCAD command", cmd)) return "User declined to run this command. Ask them what they'd prefer instead.";
            if (Preflight() is string afterApproval) return afterApproval;

            // Watch what the command line does with the string, so the model sees failures instead of "queued".
            var unknown = new List<string>();
            var cancelled = new List<string>();
            int events = 0, commandDepth = 0, completed = 0;
            bool failed = false, switched = false, destroyed = false;
            var lastEvent = DateTime.UtcNow;
            void Touch() { events++; lastEvent = DateTime.UtcNow; }
            UnknownCommandEventHandler onUnknown = (s, e) => { unknown.Add(e.GlobalCommandName); Touch(); };
            CommandEventHandler onStart = (s, e) => { commandDepth++; Touch(); };
            CommandEventHandler onEnd = (s, e) => { if (commandDepth == 1) completed++; commandDepth = Math.Max(0, commandDepth - 1); Touch(); };
            CommandEventHandler onCancel = (s, e) => { cancelled.Add(e.GlobalCommandName); onEnd(s, e); };
            CommandEventHandler onFail = (s, e) => { failed = true; onCancel(s, e); };
            void Activated(object sender, DocumentCollectionEventArgs e) { if (!ReferenceEquals(e.Document, doc)) switched = true; }
            void Closing(object sender, DocumentCollectionEventArgs e)
            {
                if (!ReferenceEquals(e.Document, doc)) return;
                destroyed = true;
                Detach();
            }
            const string changed = "Drawing changed or closed during execution. Inspect the original drawing before retrying.";

            var before = CommandLines();
            var progress = McpServer.Progress(doc);
            var database = progress == null ? null : doc.Database;
            void Changed(object sender, ObjectEventArgs args)
            {
                if (!switched && !destroyed && commandDepth > 0) progress.OnChange(args);
            }
            void Detach()
            {
                if (progress != null)
                {
                    database.ObjectAppended -= Changed;
                    database.ObjectModified -= Changed;
                }
                doc.UnknownCommand -= onUnknown;
                doc.CommandWillStart -= onStart;
                doc.CommandEnded -= onEnd;
                doc.CommandCancelled -= onCancel;
                doc.CommandFailed -= onFail;
            }
            bool stuck = false, exceededDeadline = false;
            try
            {
                docs.DocumentActivated += Activated;
                docs.DocumentToBeDestroyed += Closing;
                doc.UnknownCommand += onUnknown;
                doc.CommandWillStart += onStart;
                doc.CommandEnded += onEnd;
                doc.CommandCancelled += onCancel;
                doc.CommandFailed += onFail;
                if (progress != null)
                {
                    database.ObjectAppended += Changed;
                    database.ObjectModified += Changed;
                }
                // With the AutoGAD palette focused, AutoCAD leaves the queued string unprocessed until the next
                // input arrives (the output then shows up one call late); focusing the drawing makes it run now.
                try { Autodesk.AutoCAD.Internal.Utils.SetFocusToDwgView(); } catch { }
                if (switched || destroyed) return Error("drawing_changed", "Drawing changed. No command was queued.");
                if (Preflight() is string beforeQueue) return beforeQueue;
                doc.SendStringToExecute(cmd.EndsWith("\n") ? cmd : cmd + "\n", false, false, true);
                var elapsed = System.Diagnostics.Stopwatch.StartNew();
                while (true)
                {
                    await Telemetry.Idle(100);   // yields to AutoCAD, which runs the queued string meanwhile
                    if (switched || destroyed || !Active()) return Error("drawing_changed", changed);
                    bool idle = string.IsNullOrEmpty(doc.CommandInProgress);
                    double total = elapsed.Elapsed.TotalSeconds;
                    if (total > 60) { exceededDeadline = true; stuck = !idle; break; }
                    if (idle && events > 0 && (DateTime.UtcNow - lastEvent).TotalMilliseconds > 400) break;
                    if (idle && events == 0 && total > 3) break;   // lisp / sysvar input fires no command events
                    // a long regen fires no events, so give up only after 15 s of silence (60 s at most)
                    if ((DateTime.UtcNow - lastEvent).TotalSeconds > 15 && total > 15 || total > 60) { stuck = !idle; break; }
                }
                // A later command could belong to the user. Never send Esc to it.
                if (stuck && commandDepth > 0 && completed == 0 && Active())
                {
                    doc.SendStringToExecute("\x03\x03", false, false, true);
                    await Telemetry.Idle(300);
                }
            }
            finally
            {
                docs.DocumentActivated -= Activated;
                docs.DocumentToBeDestroyed -= Closing;
                if (!destroyed) Detach();
            }
            if (switched || destroyed || !Active()) return Error("drawing_changed", changed);
            string code = CommandPolicy.Failure(exceededDeadline, stuck, unknown.Count > 0, failed,
                                                cancelled.Count > 0, completed > 0 && commandDepth == 0);
            if (code == null) progress?.ShowCommandChanges();
            else issue?.Invoke(code);

            var sb = new System.Text.StringBuilder();
            sb.Append(code == null ? "Command ran: " : "Error: command had problems: ").Append(cmd.TrimEnd('\n'));
            if (code == "unconfirmed") sb.Append("\nAutoCAD did not confirm completion. The input may still be queued. Inspect the drawing before retrying.");
            if (exceededDeadline) sb.Append("\nThe 60-second command budget was exceeded. AutoCAD may have blocked the watchdog while busy. The command may have changed the drawing; inspect it before retrying.");
            if (unknown.Count > 0)
                sb.Append("\nUnknown command(s): ").Append(string.Join(", ", unknown))
                  .Append(" - AutoCAD may be localized: use English names with '_' ('_-ZOOM', options '_W'); a failed line makes every later line run as a command.");
            if (cancelled.Count > 0) sb.Append("\nCancelled/failed: ").Append(string.Join(", ", cancelled));
            if (stuck) sb.Append("\nThe command stalled. Check the command prompt and inspect the drawing before retrying. Localized keywords need an underscore prefix.");
            string echo = NewLines(before, CommandLines());
            if (echo.Length > 0) sb.Append("\nCommand line:\n").Append(echo);
            return sb.ToString();
        }

        /// <summary>The last lines of the AutoCAD command-line history (internal API; empty if unavailable).</summary>
        private static List<string> CommandLines()
        {
            try { return Autodesk.AutoCAD.Internal.Utils.GetLastCommandLines(60, true) ?? new List<string>(); }
            catch { return new List<string>(); }
        }

        /// <summary>Lines of <paramref name="after"/> that were not yet in <paramref name="before"/> (longest overlap), capped.</summary>
        private static string NewLines(List<string> before, List<string> after)
        {
            int fresh = after.Count;
            for (int s = 0; s <= after.Count; s++)          // s = count of new lines at the end of 'after'
            {
                int keep = after.Count - s;
                if (keep > before.Count) continue;
                bool match = true;
                for (int i = 0; i < keep && match; i++)
                    match = after[i] == before[before.Count - keep + i];
                if (match) { fresh = s; break; }
            }
            var lines = after.Skip(after.Count - fresh).Where(l => !string.IsNullOrWhiteSpace(l)).ToList();
            if (lines.Count > 30) lines = lines.Skip(lines.Count - 30).ToList();
            string text = string.Join("\n", lines);
            return text.Length > 3000 ? text.Substring(text.Length - 3000) : text;
        }

        private static async Task<string> Zoom(Document doc, JsonObject input)
        {
            string mode = (Str(input, "mode") ?? "extents").Trim().ToLowerInvariant();
            double x1 = Dbl(input, "x1", double.NaN), y1 = Dbl(input, "y1", double.NaN);
            double x2 = Dbl(input, "x2", double.NaN), y2 = Dbl(input, "y2", double.NaN);
            double x = Dbl(input, "x", double.NaN), y = Dbl(input, "y", double.NaN), h = Dbl(input, "height", double.NaN);
            object[] args;
            switch (mode)
            {
                case "extents": args = new object[] { "_.ZOOM", "_E" }; break;
                case "window":
                    if (double.IsNaN(x1) || double.IsNaN(y1) || double.IsNaN(x2) || double.IsNaN(y2)) return "Error: window needs x1, y1, x2, y2.";
                    if (x1 == x2 || y1 == y2) return "Error: the window has zero width or height.";
                    args = new object[] { "_.ZOOM", "_W", new Point3d(x1, y1, 0), new Point3d(x2, y2, 0) }; break;
                case "center":
                    if (double.IsNaN(x) || double.IsNaN(y) || double.IsNaN(h) || h <= 0) return "Error: center needs x, y and a positive height.";
                    args = new object[] { "_.ZOOM", "_C", new Point3d(x, y, 0), h }; break;
                default: return "Error: mode must be extents, window or center.";
            }

            string result = null;
            await AcApp.DocumentManager.ExecuteInCommandContextAsync(async (o) =>
            {
                try { doc.Editor.Command(args); result = "Zoomed (" + mode + ")."; }
                catch (Exception ex) { result = "Error: " + ex.Message; }
                await Task.Yield();
            }, null);
            return result;
        }

        /// <summary>
        /// Localized AutoCAD (e.g. Russian) only accepts English command names with the '_' prefix:
        /// "ZOOM" / "-ZOOM" are "Unknown command" there, "_ZOOM" / "_-ZOOM" work everywhere. Prefixes the
        /// leading command name; options are left alone because a bare word may be a value (layer, pattern).
        /// </summary>
        internal static string GlobalCommandName(string cmd)
        {
            int i = 0;
            while (i < cmd.Length && char.IsWhiteSpace(cmd[i])) i++;
            int start = i;
            if (i < cmd.Length && cmd[i] == '\'') i++;                       // transparent: 'ZOOM
            int name = i;
            while (i < cmd.Length && (cmd[i] == '.' || cmd[i] == '-')) i++;  // .ZOOM, -ZOOM, .-INSERT
            if (i >= cmd.Length || !IsAsciiLetter(cmd[i])) return cmd.Substring(start);   // _ZOOM, (lisp), coordinates
            return cmd.Substring(start, name - start) + "_" + cmd.Substring(name);
        }

        private static bool IsAsciiLetter(char c) => (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z');

        private static async Task<string> SetLayerState(Document doc, JsonObject input)
        {
            string lname = Str(input, "name");
            string action = (Str(input, "action") ?? "").ToLowerInvariant();
            int color = Int(input, "color", -1);
            if (string.IsNullOrWhiteSpace(lname)) return "Error: no layer name.";
            if (!Confirm($"Change layer '{lname}'", $"{lname}: {action}" + (color > 0 ? $", color {color}" : ""))) return "User declined the change.";

            string result = "ok";
            await AcApp.DocumentManager.ExecuteInCommandContextAsync(async (o) =>
            {
                var progress = McpServer.Progress(doc);
                using (var tr = doc.Database.TransactionManager.StartTransaction())
                {
                    var lt = (LayerTable)tr.GetObject(doc.Database.LayerTableId, OpenMode.ForRead);
                    if (!lt.Has(lname)) { result = "Error: layer not found."; tr.Commit(); return; }
                    var l = (LayerTableRecord)tr.GetObject(lt[lname], OpenMode.ForWrite);
                    switch (action)
                    {
                        case "on": l.IsOff = false; break;
                        case "off": l.IsOff = true; break;
                        case "freeze": l.IsFrozen = true; break;
                        case "thaw": l.IsFrozen = false; break;
                        case "lock": l.IsLocked = true; break;
                        case "unlock": l.IsLocked = false; break;
                        default: result = "Error: unknown action '" + action + "'"; break;
                    }
                    if (color >= 1 && color <= 255)
                        l.Color = Autodesk.AutoCAD.Colors.Color.FromColorIndex(Autodesk.AutoCAD.Colors.ColorMethod.ByAci, (short)color);
                    if (result == "ok" || color is >= 1 and <= 255)
                        progress?.CaptureLayers(tr, doc.Database.CurrentSpaceId, l.ObjectId);
                    tr.Commit();
                }
                progress?.Show();
                await Task.Yield();
            }, null);
            return result;
        }

        private static async Task<string> CreateText(Document doc, JsonObject input)
        {
            string text = Str(input, "text");
            double x = Dbl(input, "x", 0), y = Dbl(input, "y", 0), h = Dbl(input, "height", 2.5);
            string layer = Str(input, "layer");
            if (string.IsNullOrEmpty(text)) return "Error: no text.";
            if (!Confirm("Create text", $"\"{text}\"\n  at ({x}, {y}), height {h}" + (layer != null ? $", layer '{layer}'" : ""))) return "User declined the change.";

            string result = "created";
            await AcApp.DocumentManager.ExecuteInCommandContextAsync(async (o) =>
            {
                var progress = McpServer.Progress(doc);
                using (var tr = doc.Database.TransactionManager.StartTransaction())
                {
                    var ms = (BlockTableRecord)tr.GetObject(
                        SymbolUtilityServices.GetBlockModelSpaceId(doc.Database), OpenMode.ForWrite);
                    var t = new DBText { TextString = text, Position = new Point3d(x, y, 0), Height = h };
                    if (!string.IsNullOrEmpty(layer))
                    {
                        var lt = (LayerTable)tr.GetObject(doc.Database.LayerTableId, OpenMode.ForRead);
                        if (lt.Has(layer)) t.Layer = layer;
                    }
                    ms.AppendEntity(t);
                    tr.AddNewlyCreatedDBObject(t, true);
                    result = "Created text, handle " + t.Handle;
                    progress?.Add(t);
                    tr.Commit();
                }
                progress?.Show();
                await Task.Yield();
            }, null);
            return result;
        }

        private static async Task<string> ReplaceText(Document doc, JsonObject input)
        {
            string find = Str(input, "find");
            string repl = Str(input, "replace") ?? "";
            if (string.IsNullOrEmpty(find)) return "Error: 'find' is empty.";

            // dry-run count first
            int entities, occurrences;
            using (doc.LockDocument())
            using (var tr = doc.Database.TransactionManager.StartTransaction())
            {
                WalkText(doc.Database, tr, find, repl, false, out entities, out occurrences);
                tr.Commit();
            }
            if (occurrences == 0) return $"No occurrences of \"{find}\" found.";
            if (!Confirm("Replace text across the drawing", $"\"{find}\"  ->  \"{repl}\"\n{occurrences} occurrence(s) in {entities} object(s) across the whole drawing."))
                return "User declined the change.";

            int e2 = 0, o2 = 0;
            await AcApp.DocumentManager.ExecuteInCommandContextAsync(async (o) =>
            {
                var progress = McpServer.Progress(doc);
                using (var tr = doc.Database.TransactionManager.StartTransaction())
                {
                    WalkText(doc.Database, tr, find, repl, true, out e2, out o2, progress);
                    tr.Commit();
                }
                doc.Editor.Regen();
                progress?.Show();
                await Task.Yield();
            }, null);
            return $"Replaced {o2} occurrence(s) in {e2} object(s).";
        }

        /// <summary>Find/replace across every text-bearing object in every block record. Counts or writes.</summary>
        private static void WalkText(Database db, Transaction tr, string find, string repl, bool write,
            out int entities, out int occurrences, DrawingProgress progress = null)
        {
            entities = 0; occurrences = 0;
            var bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);
            foreach (ObjectId btrId in bt)
            {
                var btr = (BlockTableRecord)tr.GetObject(btrId, OpenMode.ForRead);
                // Definition-local coordinates are not insertion coordinates in the active view.
                var visible = progress != null && btrId == db.CurrentSpaceId ? progress : null;
                foreach (ObjectId id in btr)
                {
                    var obj = tr.GetObject(id, OpenMode.ForRead);
                    int hits;

                    if (obj is DBText t && (hits = Count(t.TextString, find)) > 0)
                    {
                        entities++; occurrences += hits;
                        if (write) ((DBText)tr.GetObject(id, OpenMode.ForWrite)).TextString = t.TextString.Replace(find, repl);
                        visible?.Add(t, "edit");
                    }
                    else if (obj is MText m && (hits = Count(m.Contents, find)) > 0)
                    {
                        entities++; occurrences += hits;
                        if (write) ((MText)tr.GetObject(id, OpenMode.ForWrite)).Contents = m.Contents.Replace(find, repl);
                        visible?.Add(m, "edit");
                    }
                    else if (obj is AttributeDefinition ad && (hits = Count(ad.TextString, find)) > 0)
                    {
                        entities++; occurrences += hits;
                        if (write) ((AttributeDefinition)tr.GetObject(id, OpenMode.ForWrite)).TextString = ad.TextString.Replace(find, repl);
                    }
                    else if (obj is MLeader ml && ml.MText != null && (hits = Count(ml.MText.Contents, find)) > 0)
                    {
                        entities++; occurrences += hits;
                        if (write)
                        {
                            var mlw = (MLeader)tr.GetObject(id, OpenMode.ForWrite);
                            var mt = mlw.MText;
                            mt.Contents = mt.Contents.Replace(find, repl);
                            mlw.MText = mt;
                            visible?.Add(mlw, "edit");
                        }
                    }
                    else if (obj is Table tb)
                    {
                        bool changed = false;
                        for (int r = 0; r < tb.Rows.Count; r++)
                            for (int c = 0; c < tb.Columns.Count; c++)
                            {
                                string cell = null;
                                try { cell = tb.Cells[r, c].TextString; } catch { }
                                int h = Count(cell, find);
                                if (h > 0)
                                {
                                    occurrences += h; entities++;
                                    if (write) { try { tb.UpgradeOpen(); tb.Cells[r, c].TextString = cell.Replace(find, repl); changed = true; } catch { } }
                                }
                            }
                        if (changed) visible?.Add(tb, "edit");
                    }
                    else if (obj is BlockReference br)
                    {
                        foreach (ObjectId aid in br.AttributeCollection)
                        {
                            var ar = tr.GetObject(aid, OpenMode.ForRead) as AttributeReference;
                            if (ar == null) continue;
                            int h = Count(ar.TextString, find);
                            if (h > 0)
                            {
                                entities++; occurrences += h;
                                if (write) ((AttributeReference)tr.GetObject(aid, OpenMode.ForWrite)).TextString = ar.TextString.Replace(find, repl);
                                visible?.Add(ar, "edit");
                            }
                        }
                    }
                }
            }
        }

        private static int Count(string s, string find)
        {
            if (string.IsNullOrEmpty(s)) return 0;
            int n = 0, i = 0;
            while ((i = s.IndexOf(find, i, StringComparison.Ordinal)) >= 0) { n++; i += find.Length; }
            return n;
        }

        private static async Task<string> SetCustomProperty(Document doc, JsonObject input)
        {
            string name = Str(input, "name");
            string value = Str(input, "value") ?? "";
            if (string.IsNullOrWhiteSpace(name)) return "Error: no property name.";
            if (!Confirm("Set drawing metadata", $"{name} = '{value}'" + (value.Length == 0 ? "  (remove the property)" : ""))) return "User declined the change.";

            string result = "ok";
            await AcApp.DocumentManager.ExecuteInCommandContextAsync(async (o) =>
            {
                try
                {
                    var db = doc.Database;
                    var b = new DatabaseSummaryInfoBuilder(db.SummaryInfo);
                    var table = b.CustomPropertyTable;
                    if (value.Length == 0) { if (table.Contains(name)) table.Remove(name); }
                    else table[name] = value;
                    db.SummaryInfo = b.ToDatabaseSummaryInfo();
                    result = $"Metadata '{name}' set.";
                }
                catch (Exception ex) { result = "Error: " + ex.Message; }
                await Task.Yield();
            }, null);
            return result;
        }

        private static async Task<string> SetText(Document doc, JsonObject input)
        {
            string handle = Str(input, "handle");
            string text = Str(input, "text") ?? "";
            if (string.IsNullOrWhiteSpace(handle)) return "Error: no handle.";
            if (!Confirm($"Set text of entity {handle}", text)) return "User declined the change.";

            string result = "ok";
            await AcApp.DocumentManager.ExecuteInCommandContextAsync(async (o) =>
            {
                try
                {
                    var db = doc.Database;
                    long h = Convert.ToInt64(handle, 16);
                    ObjectId id = db.GetObjectId(false, new Handle(h), 0);
                    var progress = McpServer.Progress(doc);
                    using (var tr = db.TransactionManager.StartTransaction())
                    {
                        var obj = tr.GetObject(id, OpenMode.ForWrite);
                        if (obj is DBText t) t.TextString = text;
                        else if (obj is MText m) m.Contents = text;
                        else if (obj is AttributeReference ar) ar.TextString = text;
                        else { result = "Error: " + obj.GetType().Name + " is not editable text."; tr.Commit(); return; }
                        progress?.Add((Entity)obj, "edit");
                        tr.Commit();
                    }
                    doc.Editor.Regen();
                    progress?.Show();
                    result = "Text updated.";
                }
                catch (Exception ex) { result = "Error: " + ex.Message; }
                await Task.Yield();
            }, null);
            return result;
        }

        // ---------------- schema + input helpers ----------------

        internal static JsonObject Tool(string name, string desc, JsonObject props, string[] required = null)
        {
            var schema = new JsonObject { ["type"] = "object", ["properties"] = props };
            var req = new JsonArray();
            if (required != null) foreach (var r in required) req.Add(r);
            schema["required"] = req;
            return new JsonObject { ["name"] = name, ["description"] = desc, ["input_schema"] = schema };
        }

        internal static JsonObject Props(params (string name, string type, string desc)[] fields)
        {
            var o = new JsonObject();
            foreach (var f in fields)
                o[f.name] = new JsonObject { ["type"] = f.type, ["description"] = f.desc };
            return o;
        }

        private static string Str(JsonObject o, string k)
        {
            var n = o?[k];
            try { return n == null ? null : n.GetValue<string>(); } catch { return n?.ToString(); }
        }
        private static int Int(JsonObject o, string k, int d)
        { try { var n = o?[k]; return n == null ? d : n.GetValue<int>(); } catch { return d; } }
        private static double Dbl(JsonObject o, string k, double d)
        { try { var n = o?[k]; return n == null ? d : n.GetValue<double>(); } catch { return d; } }
    }
}
