// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2026 Dmitriy Dobrovolskiy dima@dobrovolskiy.com

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Tasks;

using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.EditorInput;
using Autodesk.AutoCAD.Geometry;

using AcApp = Autodesk.AutoCAD.ApplicationServices.Application;

namespace AutoGAD
{
    /// <summary>
    /// Geometry creation and editing for the agent: <c>draw</c> (one confirmation per request
    /// with optional per-object commits), <c>modify</c> (move / copy / rotate / scale / mirror / offset / erase / properties by
    /// handle), <c>define_block</c>, <c>get_selection</c> and <c>trace_image</c> (raster → polylines through
    /// <see cref="Raster"/>). Coordinates are WCS model-space, 2D (z = 0), angles in degrees.
    /// </summary>
    internal static class DrawTools
    {
        public static IEnumerable<JsonObject> Schemas()
        {
            yield return new JsonObject
            {
                ["name"] = "draw",
                ["description"] =
                    "Create geometry in model space - the way to DRAW from a description or from an image you were shown. " +
                    "One confirmation per request. Coordinates are WCS drawing units (check INSUNITS in the " +
                    "context), angles in degrees counter-clockwise. Entity types and their fields:\n" +
                    "line {x1,y1,x2,y2} · polyline {points:[[x,y] or [x,y,bulge]...], closed, width} · rectangle {x,y,w,h} " +
                    "(x,y = lower-left; negative w/h allowed) · circle {x,y,r} · arc {x,y,r,start,end} (degrees, CCW) · " +
                    "ellipse {x,y,rx,ry,rotation} · spline {points} · point {x,y} · text {x,y,text,height,rotation,align " +
                    "(left|center|right|middle)} · mtext {x,y,text,height,width} · hatch {pattern (SOLID, ANSI31…), scale, angle, " +
                    "points:[...] closed boundary, or handles:[...] existing closed curves; color} · dim_aligned {x1,y1,x2,y2,offset} " +
                    "(offset = distance of the dimension line from the measured segment, sign = side) · dim_linear {x1,y1,x2,y2,offset,angle} " +
                    "(angle 0 = horizontal, 90 = vertical) · dim_radius {x,y,r} · leader {points:[[x,y]...], text, height} · " +
                    "insert {block, x, y, scale, rotation, attributes:{TAG:value}}.\n" +
                    "Common optional fields on every entity: layer (created if missing), color (ACI 1-255 or 'r,g,b'), linetype. " +
                    "Prefer closed polylines for outlines, real dimensions from the drawing's units, and put things on sensible " +
                    "layers. Returns the handles of what was created.",
                ["input_schema"] = new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject
                    {
                        ["entities"] = new JsonObject
                        {
                            ["type"] = "array", ["description"] = "Entities to create, in drawing order.",
                            ["items"] = new JsonObject { ["type"] = "object", ["properties"] = new JsonObject { ["type"] = new JsonObject { ["type"] = "string" } }, ["required"] = new JsonArray { "type" } }
                        },
                        ["layers"] = new JsonObject
                        {
                            ["type"] = "array", ["description"] = "Layers to create first: [{name, color (ACI), linetype}]. Layers named on entities are created automatically too.",
                            ["items"] = new JsonObject { ["type"] = "object" }
                        },
                        ["zoom"] = new JsonObject { ["type"] = "boolean", ["description"] = "Zoom to extents afterwards (default true when the drawing was empty, else false)." },
                        ["summary"] = new JsonObject { ["type"] = "string", ["description"] = "One line for the confirmation dialog: what this batch draws." }
                    },
                    ["required"] = new JsonArray { "entities" }
                }
            };

            yield return AgentTools.Tool("modify",
                "Edit existing entities by handle (from query_entities / get_selection / draw). action: move {dx,dy} · copy {dx,dy} · " +
                "rotate {angle, x,y base} · scale {factor, x,y base} · mirror {x1,y1,x2,y2 mirror line, keep (default true)} · " +
                "offset {distance; positive = to the left of the curve direction… try, then check} · erase · properties {layer, color, linetype}. " +
                "Base point defaults to the centre of the selection's extents. One confirmation per request.",
                AgentTools.Props(
                    ("handles", "string", "Comma-separated entity handles."),
                    ("action", "string", "move | copy | rotate | scale | mirror | offset | erase | properties"),
                    ("dx", "number", "X displacement (move/copy)."), ("dy", "number", "Y displacement (move/copy)."),
                    ("angle", "number", "Rotation angle, degrees CCW."), ("factor", "number", "Scale factor."),
                    ("x", "number", "Base point X (rotate/scale)."), ("y", "number", "Base point Y."),
                    ("x1", "number", "Mirror line start X."), ("y1", "number", "Mirror line start Y."),
                    ("x2", "number", "Mirror line end X."), ("y2", "number", "Mirror line end Y."),
                    ("keep", "boolean", "mirror: keep the original (default true)."),
                    ("distance", "number", "Offset distance."),
                    ("layer", "string", "properties: new layer (created if missing)."), ("color", "string", "properties: ACI or 'r,g,b' or 'bylayer'."),
                    ("linetype", "string", "properties: linetype name.")),
                new[] { "handles", "action" });

            yield return new JsonObject
            {
                ["name"] = "define_block",
                ["description"] = "Create (or overwrite) a block definition from entities given in the same format as draw, with coordinates relative to " +
                                  "the block base point (0,0). Add attribute definitions with type 'attdef' {tag, prompt, default, x, y, height}. " +
                                  "Then place it with draw → insert. Use for repeated symbols (fixtures, sockets, panels).",
                ["input_schema"] = new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject
                    {
                        ["name"] = new JsonObject { ["type"] = "string", ["description"] = "Block name." },
                        ["entities"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "object" }, ["description"] = "Entities (draw format), relative to (0,0)." },
                        ["overwrite"] = new JsonObject { ["type"] = "boolean", ["description"] = "Replace the definition if it exists (existing inserts update)." }
                    },
                    ["required"] = new JsonArray { "name", "entities" }
                }
            };

            yield return AgentTools.Tool("get_selection",
                "Handles, types and layers of the entities currently selected in AutoCAD (what the user has picked / grip-selected). " +
                "Use when the user says 'these', 'the selected', 'this line'.",
                AgentTools.Props());

            yield return AgentTools.Tool("trace_image",
                "Vectorise an attached image (photo of a sketch, scanned plan, logo) into polylines in the drawing - locally, no tokens. " +
                "mode 'sketch' follows the dark lines of line art (centre lines), 'edges' finds edges in photos, 'auto' picks. " +
                "The raster's width is mapped to 'width' drawing units (give the real size when the user knows it), placed with its " +
                "lower-left corner at x,y on 'layer'. Good for fidelity to an artwork; for a dimensioned sketch prefer to REDRAW it " +
                "with draw using the real numbers. Returns polyline count and the extents.",
                AgentTools.Props(
                    ("image", "string", "Attached image name or index (default: the latest attachment). Or a file path with 'path'."),
                    ("path", "string", "Image file on disk instead of an attachment."),
                    ("mode", "string", "auto | sketch | edges (default auto)."),
                    ("threshold", "integer", "0 = automatic. sketch: gray level 1-254 (lower = only darker lines); edges: gradient threshold (higher = fewer edges)."),
                    ("invert", "boolean", "sketch: light lines on dark background."),
                    ("simplify", "number", "Vertex reduction tolerance in pixels (default 1.2; higher = fewer vertices)."),
                    ("min_length", "number", "Drop paths shorter than this many pixels (default 8)."),
                    ("width", "number", "Target width in drawing units (default: 1 unit per pixel)."),
                    ("x", "number", "Insertion X of the lower-left corner (default 0)."), ("y", "number", "Insertion Y (default 0)."),
                    ("layer", "string", "Target layer (default TRACE)."), ("color", "string", "ACI colour for the layer (default 8).")));

            yield return AgentTools.Tool("list_images", "List the images attached in this session (name, size), for trace_image.", AgentTools.Props());
        }

        // ------------------------------------------------------------------ execute

        public static async Task<string> ExecuteAsync(string name, JsonObject input, Document doc)
        {
            switch (name)
            {
                case "draw": return await Draw(doc, input);
                case "modify": return await Modify(doc, input);
                case "define_block": return await DefineBlock(doc, input);
                case "get_selection": return await GetSelection(doc);
                case "trace_image": return await TraceImage(doc, input);
                case "list_images": return ImageStore.List();
                default: return "Error: unknown tool '" + name + "'";
            }
        }

        // ------------------------------------------------------------------ draw

        private const string StepNotice = "Visual editing commits one object at a time. Completed changes remain if interrupted.";

        private static async Task<string> ApplyEdits(Document doc, bool visual, int count, Action<int> change)
        {
            async Task Step(int index)
            {
                Exception failure = null;
                await AcApp.DocumentManager.ExecuteInCommandContextAsync(o =>
                {
                    // Never let an exception escape the native command callback.
                    try
                    {
                        if (!ReferenceEquals(doc, AcApp.DocumentManager.MdiActiveDocument) ||
                            (visual && !McpServer.VisualEditing))
                            throw new InvalidOperationException("The drawing or visual editing setting changed.");
                        change(index);
                    }
                    catch (Exception ex) { failure = ex; }
                    return Task.CompletedTask;
                }, null);
                if (failure != null) throw failure;
            }

            try
            {
                if (visual) await McpServer.RunSteps(doc, count, VisualSteps.EditMs, Step);
                else await Step(0);
                return null;
            }
            catch (Exception ex)
            {
                return "Error: " + ex.Message + (visual ?
                    " Visual editing stopped. Earlier changes may be committed. Check the drawing before retrying." : "");
            }
        }

        private static async Task<string> Draw(Document doc, JsonObject input)
        {
            var ents = input["entities"] as JsonArray;
            if (ents == null || ents.Count == 0) return "Error: 'entities' is empty.";
            bool visual = McpServer.VisualEditing;
            if (visual && VisualSteps.SizeError(ents.Count) is string limit) return limit;
            if (ents.Count > 5000) return "Error: too many entities in one call (max 5000) - split the batch.";

            var counts = new Dictionary<string, int>();
            foreach (var n in ents) CadJson.Bump(counts, (S(n as JsonObject, "type") ?? "?").ToLowerInvariant());
            string summary = S(input, "summary");
            var detail = new StringBuilder();
            if (visual && ents.Count > 1) detail.AppendLine(StepNotice);
            if (summary != null) detail.AppendLine(summary).AppendLine();
            detail.AppendLine(ents.Count + " entit" + (ents.Count == 1 ? "y" : "ies") + ": " + string.Join(", ", counts.Select(kv => kv.Value + " " + kv.Key)));
            var layers = ents.Select(n => S(n as JsonObject, "layer")).Where(l => l != null).Distinct().ToList();
            if (layers.Count > 0) detail.AppendLine("layers: " + string.Join(", ", layers));
            detail.AppendLine().AppendLine(Trunc(ents.ToJsonString(), 6000));
            if (!Approval.Confirm("Draw " + ents.Count + " entit" + (ents.Count == 1 ? "y" : "ies"), detail.ToString()))
                return "User declined the drawing. Ask what they would like changed.";

            bool? zoom = input["zoom"] == null ? (bool?)null : B(input, "zoom", false);
            var handles = new List<string>();
            var errors = new List<string>();
            bool wasEmpty = false;
            string failure = await ApplyEdits(doc, visual, ents.Count, index =>
            {
                var db = doc.Database;
                var progress = McpServer.Progress(doc);
                using (var tr = db.TransactionManager.StartTransaction())
                {
                    var ms = (BlockTableRecord)tr.GetObject(SymbolUtilityServices.GetBlockModelSpaceId(db), OpenMode.ForWrite);
                    if (index == 0)
                    {
                        wasEmpty = !ms.Cast<ObjectId>().Any();
                        foreach (var ln in input["layers"] as JsonArray ?? new JsonArray())
                        {
                            var lo = ln as JsonObject;
                            EnsureLayer(db, tr, S(lo, "name"), S(lo, "color"), S(lo, "linetype"));
                        }
                    }
                    CreateEntities(visual ? new[] { ents[index] } : ents, ms, tr, db, handles, errors, progress, index);
                    tr.Commit();
                }
                if (zoom ?? wasEmpty) { try { doc.Editor.Command("_.ZOOM", "_E"); } catch { } }
                if (!visual || index + 1 == ents.Count) doc.Editor.Regen();
                else doc.Editor.UpdateScreen();
                progress?.Show(visual ? VisualSteps.EditMs : 0, index, ents.Count);
            });
            if (failure != null) return failure;
            var sb = new StringBuilder();
            sb.Append("Created ").Append(handles.Count).Append(" entit").Append(handles.Count == 1 ? "y" : "ies");
            if (handles.Count > 0) sb.Append(": handles ").Append(string.Join(",", handles.Take(200))).Append(handles.Count > 200 ? ",…" : "");
            if (errors.Count > 0) sb.Append("\nErrors (").Append(errors.Count).Append("): ").Append(string.Join("; ", errors.Take(20)));
            return sb.ToString();
        }

        /// <summary>Create every entity of a draw batch inside <paramref name="owner"/>. Bad entities are reported, not fatal.</summary>
        private static void CreateEntities(IEnumerable<JsonNode> ents, BlockTableRecord owner, Transaction tr, Database db, List<string> handles, List<string> errors, DrawingProgress progress = null, int firstIndex = 0)
        {
            int idx = firstIndex;
            foreach (var n in ents)
            {
                idx++;
                var e = n as JsonObject;
                if (e == null) { errors.Add("#" + idx + ": not an object"); continue; }
                string type = (S(e, "type") ?? "").ToLowerInvariant().Replace("-", "_");
                try
                {
                    if (type == "hatch") { CreateHatch(e, owner, tr, db, handles, progress); continue; }
                    if (type == "insert") { CreateInsert(e, owner, tr, db, handles, progress); continue; }
                    var ent = Build(type, e, db, tr);
                    if (ent == null) { errors.Add("#" + idx + ": unknown type '" + type + "'"); continue; }
                    ApplyCommon(ent, e, db, tr);
                    owner.AppendEntity(ent);
                    tr.AddNewlyCreatedDBObject(ent, true);
                    if (ent is DBText t && t.Justify != AttachmentPoint.BaseLeft) { try { t.AdjustAlignment(db); } catch { } }
                    handles.Add(ent.Handle.ToString());
                    progress?.Add(ent);
                }
                catch (Exception ex) { errors.Add("#" + idx + " " + type + ": " + ex.Message); }
            }
        }

        private static Entity Build(string type, JsonObject e, Database db, Transaction tr)
        {
            switch (type)
            {
                case "line":
                    return new Line(P(e, "x1", "y1"), P(e, "x2", "y2"));

                case "polyline":
                case "pline":
                case "lwpolyline":
                {
                    var pts = Points(e["points"]);
                    if (pts.Count < 2) throw new ArgumentException("polyline needs at least 2 points");
                    var pl = new Polyline(pts.Count);
                    double w = D(e, "width") ?? 0;
                    for (int i = 0; i < pts.Count; i++) pl.AddVertexAt(i, new Point2d(pts[i].x, pts[i].y), pts[i].bulge, w, w);
                    pl.Closed = B(e, "closed", false);
                    return pl;
                }
                case "rectangle":
                case "rect":
                {
                    double x = D(e, "x") ?? 0, y = D(e, "y") ?? 0;
                    double w = D(e, "w") ?? D(e, "width") ?? ((D(e, "x2") ?? x) - x), h = D(e, "h") ?? D(e, "height") ?? ((D(e, "y2") ?? y) - y);
                    if (Math.Abs(w) < 1e-12 || Math.Abs(h) < 1e-12) throw new ArgumentException("rectangle needs w and h");
                    var pl = new Polyline(4);
                    pl.AddVertexAt(0, new Point2d(x, y), 0, 0, 0);
                    pl.AddVertexAt(1, new Point2d(x + w, y), 0, 0, 0);
                    pl.AddVertexAt(2, new Point2d(x + w, y + h), 0, 0, 0);
                    pl.AddVertexAt(3, new Point2d(x, y + h), 0, 0, 0);
                    pl.Closed = true;
                    return pl;
                }
                case "circle":
                    return new Circle(P(e, "x", "y"), Vector3d.ZAxis, Req(e, "r"));

                case "arc":
                    return new Arc(P(e, "x", "y"), Req(e, "r"), Rad(D(e, "start") ?? 0), Rad(D(e, "end") ?? 90));

                case "ellipse":
                {
                    double rx = Req(e, "rx"), ry = Req(e, "ry"), rot = Rad(D(e, "rotation") ?? 0);
                    if (ry > rx) { double t = rx; rx = ry; ry = t; rot += Math.PI / 2; }
                    return new Ellipse(P(e, "x", "y"), Vector3d.ZAxis, new Vector3d(rx * Math.Cos(rot), rx * Math.Sin(rot), 0), ry / rx, 0, Math.PI * 2);
                }
                case "spline":
                {
                    var pts = Points(e["points"]);
                    if (pts.Count < 2) throw new ArgumentException("spline needs at least 2 points");
                    var col = new Point3dCollection();
                    foreach (var p in pts) col.Add(new Point3d(p.x, p.y, 0));
                    return new Spline(col, 4, 0);
                }
                case "point":
                    return new DBPoint(P(e, "x", "y"));

                case "text":
                case "dbtext":
                {
                    var t = new DBText { TextString = S(e, "text") ?? "", Height = D(e, "height") ?? 2.5, Rotation = Rad(D(e, "rotation") ?? 0) };
                    var pos = P(e, "x", "y");
                    string style = S(e, "style");
                    if (style != null) { var st = (TextStyleTable)tr.GetObject(db.TextStyleTableId, OpenMode.ForRead); if (st.Has(style)) t.TextStyleId = st[style]; }
                    var align = (S(e, "align") ?? "left").ToLowerInvariant();
                    if (align == "left") t.Position = pos;
                    else
                    {
                        t.Justify = align == "center" ? AttachmentPoint.BaseCenter : align == "right" ? AttachmentPoint.BaseRight : AttachmentPoint.MiddleCenter;
                        t.AlignmentPoint = pos;
                    }
                    return t;
                }
                case "mtext":
                {
                    var m = new MText { Contents = S(e, "text") ?? "", TextHeight = D(e, "height") ?? 2.5, Location = P(e, "x", "y"), Rotation = Rad(D(e, "rotation") ?? 0) };
                    double? w = D(e, "width"); if (w != null) m.Width = w.Value;
                    return m;
                }
                case "dim_aligned":
                case "dimaligned":
                {
                    var p1 = P(e, "x1", "y1"); var p2 = P(e, "x2", "y2");
                    double off = D(e, "offset") ?? 5;
                    var v = p2 - p1; var nrm = v.Length < 1e-12 ? Vector3d.YAxis : new Vector3d(-v.Y, v.X, 0).GetNormal();
                    var mid = p1 + v * 0.5 + nrm * off;
                    return new AlignedDimension(p1, p2, mid, S(e, "text") ?? "", db.Dimstyle);
                }
                case "dim_linear":
                case "dimlinear":
                case "dim_rotated":
                {
                    var p1 = P(e, "x1", "y1"); var p2 = P(e, "x2", "y2");
                    double ang = Rad(D(e, "angle") ?? 0), off = D(e, "offset") ?? 5;
                    var nrm = new Vector3d(-Math.Sin(ang), Math.Cos(ang), 0);
                    var mid = p1 + (p2 - p1) * 0.5 + nrm * off;
                    return new RotatedDimension(ang, p1, p2, mid, S(e, "text") ?? "", db.Dimstyle);
                }
                case "dim_radius":
                case "dimradius":
                {
                    var c = P(e, "x", "y"); double r = Req(e, "r"); double a = Rad(D(e, "angle") ?? 45);
                    return new RadialDimension(c, c + new Vector3d(Math.Cos(a), Math.Sin(a), 0) * r, D(e, "leader") ?? r * 0.5, S(e, "text") ?? "", db.Dimstyle);
                }
                case "leader":
                case "mleader":
                {
                    var pts = Points(e["points"]);
                    if (pts.Count < 2) throw new ArgumentException("leader needs at least 2 points (arrow … text)");
                    var ml = new MLeader();
                    ml.SetDatabaseDefaults();
                    ml.ContentType = ContentType.MTextContent;
                    var mt = new MText { Contents = S(e, "text") ?? "", TextHeight = D(e, "height") ?? 2.5 };
                    mt.SetDatabaseDefaults();
                    mt.Location = new Point3d(pts[pts.Count - 1].x, pts[pts.Count - 1].y, 0);
                    ml.MText = mt;
                    int ld = ml.AddLeader();
                    int ln = ml.AddLeaderLine(ld);
                    ml.AddFirstVertex(ln, new Point3d(pts[0].x, pts[0].y, 0));
                    for (int i = 1; i < pts.Count - 1; i++) ml.AddLastVertex(ln, new Point3d(pts[i].x, pts[i].y, 0));
                    ml.AddLastVertex(ln, new Point3d(pts[pts.Count - 1].x, pts[pts.Count - 1].y, 0));
                    ml.TextLocation = new Point3d(pts[pts.Count - 1].x, pts[pts.Count - 1].y, 0);
                    return ml;
                }
                case "attdef":
                {
                    var ad = new AttributeDefinition(P(e, "x", "y"), S(e, "default") ?? "", S(e, "tag") ?? "TAG", S(e, "prompt") ?? S(e, "tag") ?? "Value", ObjectId.Null)
                    { Height = D(e, "height") ?? 2.5, Rotation = Rad(D(e, "rotation") ?? 0) };
                    return ad;
                }
                default: return null;
            }
        }

        private static void CreateHatch(JsonObject e, BlockTableRecord owner, Transaction tr, Database db, List<string> handles, DrawingProgress progress)
        {
            var ids = new ObjectIdCollection();
            var temp = new List<ObjectId>();
            foreach (string h in (S(e, "handles") ?? "").Split(new[] { ',', ' ' }, StringSplitOptions.RemoveEmptyEntries))
                ids.Add(Handle(db, h));
            if (e["handles"] is JsonArray ha) foreach (var hn in ha) ids.Add(Handle(db, hn.ToString()));
            var pts = Points(e["points"]);
            if (pts.Count >= 3)
            {
                var pl = new Polyline(pts.Count);
                for (int i = 0; i < pts.Count; i++) pl.AddVertexAt(i, new Point2d(pts[i].x, pts[i].y), pts[i].bulge, 0, 0);
                pl.Closed = true;
                owner.AppendEntity(pl); tr.AddNewlyCreatedDBObject(pl, true);
                ids.Add(pl.ObjectId);
                if (!B(e, "keep_boundary", false)) temp.Add(pl.ObjectId);
            }
            if (ids.Count == 0) throw new ArgumentException("hatch needs 'points' (closed boundary) or 'handles'");

            var hatch = new Hatch();
            hatch.SetDatabaseDefaults();
            string pattern = (S(e, "pattern") ?? "SOLID").ToUpperInvariant();
            hatch.SetHatchPattern(HatchPatternType.PreDefined, pattern);
            ApplyCommon(hatch, e, db, tr);
            owner.AppendEntity(hatch); tr.AddNewlyCreatedDBObject(hatch, true);
            if (pattern != "SOLID")
            {
                hatch.PatternScale = D(e, "scale") ?? 1;
                hatch.PatternAngle = Rad(D(e, "angle") ?? 0);
                hatch.SetHatchPattern(HatchPatternType.PreDefined, pattern);   // re-apply so scale/angle take effect
            }
            hatch.Associative = false;
            hatch.AppendLoop(HatchLoopTypes.Default, ids);
            hatch.EvaluateHatch(true);
            handles.Add(hatch.Handle.ToString());
            foreach (var id in temp) { var obj = tr.GetObject(id, OpenMode.ForWrite); obj.Erase(); }
            progress?.Add(hatch);
        }

        private static void CreateInsert(JsonObject e, BlockTableRecord owner, Transaction tr, Database db, List<string> handles, DrawingProgress progress)
        {
            string name = S(e, "block") ?? S(e, "name");
            if (string.IsNullOrEmpty(name)) throw new ArgumentException("insert needs 'block'");
            var bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);
            if (!bt.Has(name)) throw new ArgumentException("block '" + name + "' does not exist (define_block first, or check get_block_inventory)");
            var btr = (BlockTableRecord)tr.GetObject(bt[name], OpenMode.ForRead);
            var br = new BlockReference(P(e, "x", "y"), bt[name]) { Rotation = Rad(D(e, "rotation") ?? 0) };
            double s = D(e, "scale") ?? 1;
            br.ScaleFactors = new Scale3d(s, s, s);
            ApplyCommon(br, e, db, tr);
            owner.AppendEntity(br); tr.AddNewlyCreatedDBObject(br, true);

            var attrs = e["attributes"] as JsonObject;
            foreach (ObjectId id in btr)
            {
                var ad = tr.GetObject(id, OpenMode.ForRead) as AttributeDefinition;
                if (ad == null || ad.Constant) continue;
                var ar = new AttributeReference();
                ar.SetAttributeFromBlock(ad, br.BlockTransform);
                string v = null;
                if (attrs != null) foreach (var kv in attrs) if (string.Equals(kv.Key, ad.Tag, StringComparison.OrdinalIgnoreCase)) { v = kv.Value?.ToString(); break; }
                ar.TextString = v ?? ad.TextString;
                br.AttributeCollection.AppendAttribute(ar);
                tr.AddNewlyCreatedDBObject(ar, true);
            }
            handles.Add(br.Handle.ToString());
            progress?.Add(br);
        }

        private static void ApplyCommon(Entity ent, JsonObject e, Database db, Transaction tr)
        {
            string layer = S(e, "layer");
            if (layer != null) { EnsureLayer(db, tr, layer, S(e, "layer_color"), null); ent.Layer = layer; }
            string color = S(e, "color");
            if (color != null) SetColor(ent, color);
            string lt = S(e, "linetype");
            if (lt != null) { try { ent.Linetype = lt; } catch { } }
        }

        private static void SetColor(Entity ent, string color)
        {
            color = color.Trim().ToLowerInvariant();
            if (color == "bylayer") { ent.Color = Autodesk.AutoCAD.Colors.Color.FromColorIndex(Autodesk.AutoCAD.Colors.ColorMethod.ByLayer, 256); return; }
            if (color == "byblock") { ent.Color = Autodesk.AutoCAD.Colors.Color.FromColorIndex(Autodesk.AutoCAD.Colors.ColorMethod.ByBlock, 0); return; }
            var parts = color.Split(',');
            if (parts.Length == 3 && byte.TryParse(parts[0], out byte r) && byte.TryParse(parts[1], out byte g) && byte.TryParse(parts[2], out byte b))
            { ent.Color = Autodesk.AutoCAD.Colors.Color.FromRgb(r, g, b); return; }
            if (int.TryParse(color, out int aci) && aci >= 1 && aci <= 255) ent.ColorIndex = aci;
        }

        private static void EnsureLayer(Database db, Transaction tr, string name, string color, string linetype)
        {
            if (string.IsNullOrWhiteSpace(name)) return;
            var lt = (LayerTable)tr.GetObject(db.LayerTableId, OpenMode.ForRead);
            LayerTableRecord rec;
            if (lt.Has(name)) rec = (LayerTableRecord)tr.GetObject(lt[name], OpenMode.ForWrite);
            else
            {
                lt.UpgradeOpen();
                rec = new LayerTableRecord { Name = name };
                lt.Add(rec);
                tr.AddNewlyCreatedDBObject(rec, true);
            }
            if (color != null)
            {
                var parts = color.Split(',');
                if (parts.Length == 3 && byte.TryParse(parts[0], out byte r) && byte.TryParse(parts[1], out byte g) && byte.TryParse(parts[2], out byte b))
                    rec.Color = Autodesk.AutoCAD.Colors.Color.FromRgb(r, g, b);
                else if (int.TryParse(color, out int aci) && aci >= 1 && aci <= 255)
                    rec.Color = Autodesk.AutoCAD.Colors.Color.FromColorIndex(Autodesk.AutoCAD.Colors.ColorMethod.ByAci, (short)aci);
            }
            if (linetype != null)
            {
                var ltt = (LinetypeTable)tr.GetObject(db.LinetypeTableId, OpenMode.ForRead);
                if (ltt.Has(linetype)) rec.LinetypeObjectId = ltt[linetype];
            }
        }

        // ------------------------------------------------------------------ modify

        private static async Task<string> Modify(Document doc, JsonObject input)
        {
            var handles = (S(input, "handles") ?? "").Split(new[] { ',', ' ', ';' }, StringSplitOptions.RemoveEmptyEntries).ToList();
            string action = (S(input, "action") ?? "").Trim().ToLowerInvariant();
            if (handles.Count == 0) return "Error: no handles.";
            if (action.Length == 0) return "Error: no action.";
            bool visual = McpServer.VisualEditing;
            if (visual && VisualSteps.SizeError(handles.Count) is string limit) return limit;
            if (!Approval.Confirm(action + " " + handles.Count + " entit" + (handles.Count == 1 ? "y" : "ies"),
                                  (visual && handles.Count > 1 ? StepNotice + "\n" : "") +
                                  action + "\nhandles: " + string.Join(",", handles) + "\n" + Trunc(input.ToJsonString(), 2000)))
                return "User declined the change.";

            var created = new List<string>();
            var errors = new List<string>();
            int done = 0;
            Point3d? commonBase = null;
            string failure = await ApplyEdits(doc, visual, handles.Count, index =>
            {
                var db = doc.Database;
                var progress = McpServer.Progress(doc);
                using (var tr = db.TransactionManager.StartTransaction())
                {
                    var ms = (BlockTableRecord)tr.GetObject(SymbolUtilityServices.GetBlockModelSpaceId(db), OpenMode.ForWrite);
                    var ents = new List<Entity>();
                    foreach (var h in visual ? handles.Skip(index).Take(1) : handles)
                    {
                        try { if (tr.GetObject(Handle(db, h), OpenMode.ForWrite) is Entity en) ents.Add(en); else errors.Add(h + ": not an entity"); }
                        catch (Exception ex) { errors.Add(h + ": " + ex.Message); }
                    }
                    // Preserve the original selection centre across individual commits.
                    if (commonBase == null && action is "rotate" or "scale")
                    {
                        if (input["x"] != null && input["y"] != null) commonBase = P(input, "x", "y");
                        else
                        {
                            var ext = new Extents3d(); bool any = false;
                            foreach (var h in handles)
                            {
                                try
                                {
                                    if (tr.GetObject(Handle(db, h), OpenMode.ForRead) is not Entity en) continue;
                                    ext.AddExtents(en.GeometricExtents);
                                    any = true;
                                }
                                catch { /* Per-handle errors are reported when opening for write. */ }
                            }
                            var centre = any ? ext.MinPoint + (ext.MaxPoint - ext.MinPoint) * 0.5 : Point3d.Origin;
                            commonBase = new Point3d(centre.X, centre.Y, 0);
                        }
                    }
                    var basePt = commonBase ?? Point3d.Origin;

                    foreach (var en in ents)
                    {
                        try
                        {
                            int before = done, copies = created.Count;
                            bool erase = action is "erase" or "delete";
                            switch (action)
                            {
                                case "move":
                                    en.TransformBy(Matrix3d.Displacement(new Vector3d(D(input, "dx") ?? 0, D(input, "dy") ?? 0, 0))); done++; break;
                                case "copy":
                                {
                                    var c = (Entity)en.Clone();
                                    c.TransformBy(Matrix3d.Displacement(new Vector3d(D(input, "dx") ?? 0, D(input, "dy") ?? 0, 0)));
                                    ms.AppendEntity(c); tr.AddNewlyCreatedDBObject(c, true); created.Add(c.Handle.ToString());
                                    progress?.Add(c, action); done++; break;
                                }
                                case "rotate":
                                    en.TransformBy(Matrix3d.Rotation(Rad(D(input, "angle") ?? 0), Vector3d.ZAxis, basePt)); done++; break;
                                case "scale":
                                    en.TransformBy(Matrix3d.Scaling(D(input, "factor") ?? 1, basePt)); done++; break;
                                case "mirror":
                                {
                                    var line = new Line3d(P(input, "x1", "y1"), P(input, "x2", "y2"));
                                    var m = Matrix3d.Mirroring(line);
                                    if (B(input, "keep", true))
                                    {
                                        var c = (Entity)en.Clone(); c.TransformBy(m);
                                        ms.AppendEntity(c); tr.AddNewlyCreatedDBObject(c, true); created.Add(c.Handle.ToString());
                                        progress?.Add(c, action);
                                    }
                                    else en.TransformBy(m);
                                    done++; break;
                                }
                                case "offset":
                                {
                                    if (!(en is Curve cv)) { errors.Add(en.Handle + ": not a curve"); break; }
                                    foreach (DBObject ob in cv.GetOffsetCurves(D(input, "distance") ?? 1))
                                    {
                                        var c = (Entity)ob; ms.AppendEntity(c); tr.AddNewlyCreatedDBObject(c, true); created.Add(c.Handle.ToString());
                                        progress?.Add(c, action);
                                    }
                                    done++; break;
                                }
                                case "erase":
                                case "delete":
                                    var erased = progress?.Capture(en, "erase");
                                    en.Erase();
                                    progress?.Add(erased);
                                    done++; break;
                                case "properties":
                                case "props":
                                {
                                    string layer = S(input, "layer");
                                    if (layer != null) { EnsureLayer(db, tr, layer, null, null); en.Layer = layer; }
                                    string color = S(input, "color"); if (color != null) SetColor(en, color);
                                    string lt = S(input, "linetype"); if (lt != null) { try { en.Linetype = lt; } catch { } }
                                    done++; break;
                                }
                                default: errors.Add("unknown action '" + action + "'"); break;
                            }
                            if (done > before && !erase && action != "offset" && created.Count == copies) progress?.Add(en, action);
                        }
                        catch (Exception ex) { errors.Add(en.Handle + ": " + ex.Message); }
                    }
                    tr.Commit();
                }
                if (!visual || index + 1 == handles.Count) doc.Editor.Regen();
                else doc.Editor.UpdateScreen();
                progress?.Show(visual ? VisualSteps.EditMs : 0, index, handles.Count);
            });
            if (failure != null) return failure;
            return action + ": " + done + " entit" + (done == 1 ? "y" : "ies") + " processed" +
                     (created.Count > 0 ? "; new handles " + string.Join(",", created.Take(200)) : "") +
                     (errors.Count > 0 ? "; errors: " + string.Join("; ", errors.Take(10)) : "") + ".";
        }

        // ------------------------------------------------------------------ blocks

        private static async Task<string> DefineBlock(Document doc, JsonObject input)
        {
            string name = S(input, "name");
            var ents = input["entities"] as JsonArray;
            if (string.IsNullOrWhiteSpace(name)) return "Error: no block name.";
            if (ents == null || ents.Count == 0) return "Error: 'entities' is empty.";
            if (ents.Count > 5000) return "Error: too many entities in one block definition (max 5000). Split the geometry into smaller blocks. No changes were made.";
            if (!Approval.Confirm("Define block '" + name + "'", ents.Count + " entities\n" + Trunc(ents.ToJsonString(), 4000)))
                return "User declined.";

            string result = null;
            await AcApp.DocumentManager.ExecuteInCommandContextAsync(async (o) =>
            {
                try
                {
                    var db = doc.Database;
                    bool replacesExisting = false;
                    var handles = new List<string>(); var errors = new List<string>();
                    using (var tr = db.TransactionManager.StartTransaction())
                    {
                        var bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForWrite);
                        BlockTableRecord btr;
                        if (bt.Has(name))
                        {
                            if (!B(input, "overwrite", false)) { result = "Error: block '" + name + "' exists (pass overwrite=true to replace it)."; tr.Commit(); return; }
                            replacesExisting = true;
                            btr = (BlockTableRecord)tr.GetObject(bt[name], OpenMode.ForWrite);
                            foreach (ObjectId id in btr) { try { tr.GetObject(id, OpenMode.ForWrite).Erase(); } catch { } }
                        }
                        else
                        {
                            btr = new BlockTableRecord { Name = name, Origin = Point3d.Origin };
                            bt.Add(btr);
                            tr.AddNewlyCreatedDBObject(btr, true);
                        }
                        CreateEntities(ents, btr, tr, db, handles, errors);
                        tr.Commit();
                    }
                    if (replacesExisting) doc.Editor.Regen();
                    result = "Block '" + name + "' defined with " + handles.Count + " entities" + (errors.Count > 0 ? "; errors: " + string.Join("; ", errors.Take(10)) : "") +
                             ". Place it with draw → {type:'insert', block:'" + name + "', x, y}.";
                }
                catch (Exception ex) { result = "Error: " + ex.Message; }
                await Task.Yield();
            }, null);
            return result;
        }

        // ------------------------------------------------------------------ selection

        private static async Task<string> GetSelection(Document doc)
        {
            try
            {
                PromptSelectionResult psr;
                using (doc.LockDocument()) psr = doc.Editor.SelectImplied();
                if (psr.Status != PromptStatus.OK || psr.Value == null || psr.Value.Count == 0) return "Nothing is selected in AutoCAD.";
                var list = new List<object>();
                int selected = psr.Value.Count;
                if (McpServer.VisualEditing)
                {
                    var ids = psr.Value.GetObjectIds().Take(200).ToList();
                    await AgentTools.InspectEntities(doc, ids, list);
                    return CadJson.Serialize(new Dictionary<string, object> { ["selected"] = selected, ["entities"] = list });
                }
                using (doc.LockDocument())
                using (var tr = doc.Database.TransactionManager.StartTransaction())
                {
                    foreach (SelectedObject so in psr.Value)
                    {
                        var ent = tr.GetObject(so.ObjectId, OpenMode.ForRead) as Entity;
                        if (ent != null) list.Add(CadJson.DumpEntity(ent, tr));
                        if (list.Count >= 200) break;
                    }
                    tr.Commit();
                }
                return CadJson.Serialize(new Dictionary<string, object> { ["selected"] = psr.Value.Count, ["entities"] = list });
            }
            catch (Exception ex) { return "Error reading the selection: " + ex.Message; }
        }

        // ------------------------------------------------------------------ trace

        private static async Task<string> TraceImage(Document doc, JsonObject input)
        {
            Attachment att = null;
            string path = S(input, "path");
            try
            {
                if (path != null)
                {
                    if (!File.Exists(path)) return "Error: file not found: " + path;
                    att = Attachment.FromBytes(File.ReadAllBytes(path), Path.GetFileName(path));
                }
                else att = ImageStore.Find(S(input, "image"));
            }
            catch (Exception ex) { return "Error reading the image: " + ex.Message; }
            if (att == null) return "Error: no image attached. Ask the user to attach one (📎 in the palette) or pass 'path'. " + ImageStore.List();

            var opts = new Raster.Options
            {
                Mode = S(input, "mode") ?? "auto",
                Threshold = (int)(D(input, "threshold") ?? 0),
                Invert = B(input, "invert", false),
                Simplify = D(input, "simplify") ?? 1.2,
                MinLength = D(input, "min_length") ?? 8
            };
            Raster.Result res;
            using (var bmp = att.ToBitmap()) res = Raster.Trace(bmp, opts);
            if (res.Paths.Count == 0) return "Traced nothing (mode " + res.ModeUsed + ", threshold " + res.ThresholdUsed + ") - try the other mode, a different threshold, or invert.";

            double width = D(input, "width") ?? res.Width;
            double x0 = D(input, "x") ?? 0, y0 = D(input, "y") ?? 0;
            string layer = S(input, "layer") ?? "TRACE";
            string color = S(input, "color") ?? "8";
            string desc = att.Name + " → " + res.Paths.Count + " polylines, " + res.Vertices + " vertices (mode " + res.ModeUsed + ", threshold " + res.ThresholdUsed + ")\n" +
                          "width " + width + " units at (" + x0 + ", " + y0 + "), layer " + layer;
            if (!Approval.Confirm("Trace image into the drawing", desc)) return "User declined the trace.";

            string result = await InsertPaths(doc, res, width, x0, y0, layer, color, true);
            return result + " (" + desc.Replace("\n", "; ") + ")";
        }

        /// <summary>Insert traced paths as polylines (shared with the Trace dialog). Returns a summary.</summary>
        public static async Task<string> InsertPaths(Document doc, Raster.Result res, double width, double x0, double y0, string layer, string color, bool zoom, bool pickPoint = false)
        {
            string result = null;
            await AcApp.DocumentManager.ExecuteInCommandContextAsync(async (o) =>
            {
                try
                {
                    if (pickPoint)
                    {
                        PromptPointResult pr;
                        using (Telemetry.UserWait()) pr = doc.Editor.GetPoint("\nTrace - insertion point (lower-left corner): ");
                        if (pr.Status != PromptStatus.OK) { result = "User cancelled the insertion point."; return; }
                        x0 = pr.Value.X; y0 = pr.Value.Y;
                    }
                    double k = width / res.Width;
                    var db = doc.Database;
                    var progress = McpServer.Progress(doc);
                    int n = 0;
                    using (var tr = db.TransactionManager.StartTransaction())
                    {
                        var ms = (BlockTableRecord)tr.GetObject(SymbolUtilityServices.GetBlockModelSpaceId(db), OpenMode.ForWrite);
                        EnsureLayer(db, tr, layer, color, null);
                        for (int i = 0; i < res.Paths.Count; i++)
                        {
                            var pts = res.Paths[i];
                            var pl = new Polyline(pts.Count);
                            for (int j = 0; j < pts.Count; j++)
                                pl.AddVertexAt(j, new Point2d(x0 + pts[j].X * k, y0 + (res.Height - pts[j].Y) * k), 0, 0, 0);
                            pl.Closed = res.Closed[i];
                            pl.Layer = layer;
                            ms.AppendEntity(pl); tr.AddNewlyCreatedDBObject(pl, true);
                            progress?.Add(pl);
                            n++;
                        }
                        tr.Commit();
                    }
                    if (zoom) { try { doc.Editor.Command("_.ZOOM", "_E"); } catch { } }
                    doc.Editor.Regen();
                    progress?.Show();
                    result = "Inserted " + n + " polylines on layer " + layer + ", extents (" + F(x0) + ", " + F(y0) + ") - (" + F(x0 + width) + ", " + F(y0 + res.Height * k) + ").";
                }
                catch (Exception ex) { result = "Error: " + ex.Message; }
                await Task.Yield();
            }, null);
            return result;
        }

        // ------------------------------------------------------------------ helpers

        private static ObjectId Handle(Database db, string h) => db.GetObjectId(false, new Handle(Convert.ToInt64(h.Trim(), 16)), 0);

        private static Point3d P(JsonObject e, string kx, string ky) => new Point3d(D(e, kx) ?? 0, D(e, ky) ?? 0, 0);
        private static double Rad(double deg) => deg * Math.PI / 180.0;
        private static double Req(JsonObject e, string k) => D(e, k) ?? throw new ArgumentException("'" + k + "' is required");
        private static string F(double v) => v.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);
        private static string Trunc(string s, int n) => s.Length <= n ? s : s.Substring(0, n) + "…";

        /// <summary>[[x,y],[x,y,bulge],…] or [{x,y,bulge},…]</summary>
        private static List<(double x, double y, double bulge)> Points(JsonNode node)
        {
            var list = new List<(double, double, double)>();
            foreach (var n in node as JsonArray ?? new JsonArray())
            {
                if (n is JsonArray a && a.Count >= 2)
                    list.Add((Num(a[0]), Num(a[1]), a.Count > 2 ? Num(a[2]) : 0));
                else if (n is JsonObject o)
                    list.Add((D(o, "x") ?? 0, D(o, "y") ?? 0, D(o, "bulge") ?? 0));
            }
            return list;
        }

        private static double Num(JsonNode n)
        {
            try { return n.GetValue<double>(); }
            catch { return double.TryParse(n?.ToString().Trim('"'), System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out double d) ? d : 0; }
        }
        private static string S(JsonObject o, string k)
        {
            var n = o?[k]; if (n == null) return null;
            string s; try { s = n.GetValue<string>(); } catch { s = n.ToString(); }
            return string.IsNullOrWhiteSpace(s) ? null : s.Trim();
        }
        private static double? D(JsonObject o, string k)
        {
            var n = o?[k]; if (n == null) return null;
            try { return n.GetValue<double>(); }
            catch { return double.TryParse(n.ToString().Trim('"').Replace(',', '.'), System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out double d) ? d : (double?)null; }
        }
        private static bool B(JsonObject o, string k, bool def)
        {
            var n = o?[k]; if (n == null) return def;
            try { return n.GetValue<bool>(); } catch { return string.Equals(n.ToString(), "true", StringComparison.OrdinalIgnoreCase); }
        }
    }
}
