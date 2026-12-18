// SPDX-License-Identifier: AGPL-3.0-or-later
using System;
using System.Collections.Generic;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using AcApp = Autodesk.AutoCAD.ApplicationServices.Application;

namespace AutoGAD
{
    // Used inside approved command-context tools, never from socket workers.
    internal sealed class DrawingProgress
    {
        private readonly Document _doc;
        private readonly McpActivity.Badge _agent;
        private readonly ActivityOverlay _overlay;
        private readonly List<DrawingStroke> _strokes = new();
        private long _nextFlush;
        private int _flushes;
        private int _pointCount;

        public DrawingProgress(Document doc, McpActivity.Badge agent, ActivityOverlay overlay)
        {
            _doc = doc;
            _agent = agent;
            _overlay = overlay;
        }

        private static WorldPoint Point(Point3d p) => new(p.X, p.Y, p.Z);

        private static WorldPoint[] Shape(Entity entity)
        {
            if (entity is Line line) return new[] { Point(line.StartPoint), Point(line.EndPoint) };
            if (entity is Polyline pl && pl.NumberOfVertices > 1 && pl.NumberOfVertices <= 512)
            {
                var points = new List<WorldPoint> { Point(pl.GetPoint3dAt(0)) };
                int segments = pl.Closed ? pl.NumberOfVertices : pl.NumberOfVertices - 1;
                for (int i = 0; i < segments; i++)
                {
                    if (pl.GetBulgeAt(i) != 0)
                        for (int j = 1; j < 16; j++) points.Add(Point(pl.GetPointAtParameter(i + j / 16d)));
                    points.Add(Point(pl.GetPoint3dAt((i + 1) % pl.NumberOfVertices)));
                }
                return points.ToArray();
            }
            if (entity is Curve curve && entity is not Xline && entity is not Ray)
            {
                int steps = entity is Polyline ? 512 : 64;
                double start = curve.StartParam, end = curve.EndParam;
                var points = new WorldPoint[steps + 1];
                for (int i = 0; i <= steps; i++)
                    points[i] = Point(curve.GetPointAtParameter(i == steps ? end : start + (end - start) * i / steps));
                return points;
            }
            if (entity is DBText text) return new[] { Point(text.Position) };
            if (entity is MText mtext) return new[] { Point(mtext.Location) };
            if (entity is BlockReference block)
            {
                try
                {
                    var box = block.GeometricExtents;
                    return DrawingStroke.Footprint(Point(box.MinPoint), Point(box.MaxPoint));
                }
                catch { return new[] { Point(block.Position) }; }
            }
            var ext = entity.GeometricExtents;
            return new[] { Point(ext.MinPoint + (ext.MaxPoint - ext.MinPoint) * 0.5) };
        }

        public DrawingStroke Capture(Entity entity, string action = null)
        {
            try
            {
                if (Full || !entity.Visible) return null;
                var points = Shape(entity);
                string kind = entity switch
                {
                    Table => "Table", BlockReference => "Block", DBText or MText => "Text",
                    Dimension => "Dimension", _ => entity.GetType().Name
                };
                string label = (action == null ? "" : action + " ") + kind + "  #" + entity.Handle;
                return new DrawingStroke(label, points);
            }
            catch { return null; }
        }

        public void Add(Entity entity, string action = null) => Add(Capture(entity, action));

        private bool Full => _strokes.Count >= 5000 || _pointCount >= 160000;

        private void Record(DrawingStroke stroke)
        {
            if (stroke == null) return;
            _strokes.Add(stroke);
            _pointCount += stroke.Points.Length;
        }

        public void Add(DrawingStroke stroke)
        {
            if (stroke == null) return;
            Record(stroke);
            try
            {
                // Let AutoCAD publish intermediate graphics in this same transaction.
                // Never yield, sleep or pump arbitrary user input with a write transaction open.
                if (_flushes < 60 && Environment.TickCount64 >= _nextFlush)
                {
                    _flushes++;
                    _doc.TransactionManager.QueueForGraphicsFlush();
                    _doc.TransactionManager.FlushGraphics();
                    _doc.Editor.UpdateScreen();
                    _nextFlush = Environment.TickCount64 + (_flushes < 12 ? 0 : 45);
                }
            }
            catch { /* Missing extents or graphics must never turn a valid edit into an error. */ }
        }

        // For native commands, reactors only collect IDs. Inspect survivors once the
        // command has ended, outside the event callback and without flushing graphics.
        private readonly HashSet<ObjectId> _seen = new();
        private readonly List<ObjectId> _changed = new();
        private readonly HashSet<ObjectId> _layers = new();

        // A layer edit can redraw an entire room without a single ObjectModified
        // event for its members. Show membership, not a claim about each object's color.
        public void CaptureLayers(Transaction tr, ObjectId space, ObjectId directLayer = default)
        {
            try
            {
                if (!directLayer.IsNull) _layers.Add(directLayer);
                if (_layers.Count == 0 || Full) return;
                var current = (BlockTableRecord)tr.GetObject(space, OpenMode.ForRead);
                foreach (ObjectId id in current)
                {
                    if (Full) break;
                    if (_seen.Contains(id)) continue;
                    try
                    {
                        if (tr.GetObject(id, OpenMode.ForRead) is Entity member && _layers.Contains(member.LayerId))
                            Record(Capture(member, "Layer ·"));
                    }
                    catch { /* A proxy can lack readable geometry. */ }
                }
            }
            catch { /* Display failures cannot prevent an approved edit. */ }
        }

        public void OnChange(ObjectEventArgs e)
        {
            try
            {
                if (e.DBObject is LayerTableRecord layer) { _layers.Add(layer.ObjectId); return; }
                if (_changed.Count >= 5000 || e.DBObject is not Entity entity) return;
                var id = entity.ObjectId;
                if (!id.IsNull && _seen.Add(id)) _changed.Add(id);
            }
            catch { }
        }

        public void ShowCommandChanges()
        {
            if (_changed.Count == 0 && _layers.Count == 0) return;
            try
            {
                if (!ReferenceEquals(_doc, AcApp.DocumentManager.MdiActiveDocument)) return;
                var db = _doc.Database;
                using (_doc.LockDocument())
                using (var tr = db.TransactionManager.StartOpenCloseTransaction())
                {
                    var space = db.CurrentSpaceId;
                    foreach (var id in _changed)
                    {
                        if (Full) break;
                        try
                        {
                            if (!id.IsValid || id.IsErased || tr.GetObject(id, OpenMode.ForRead) is not Entity en || en.OwnerId != space) continue;
                            Record(Capture(en));
                        }
                        catch { /* A temporary command entity may already be gone. */ }
                    }
                    CaptureLayers(tr, space);
                }
                Show();
            }
            catch { /* Observation must not change the command's outcome. */ }
        }

        // Call only after Commit and any requested zoom. A rollback must not schedule a trail.
        public void Show(int stepMs = 0, int index = 0, int total = 0)
        {
            if (_strokes.Count == 0) return;
            try
            {
                if (stepMs > 0 && total > 1)
                    for (int i = 0; i < _strokes.Count; i++)
                        _strokes[i] = _strokes[i] with { Label = $"{index + 1}/{total} · " + _strokes[i].Label };
                _overlay.Play(_doc, _agent, _strokes, stepMs);
            }
            catch { /* A closed drawing needs no display. */ }
        }

        public void Inspect(Entity entity, int index, int total)
        {
            Record(Capture(entity, $"Inspect {index + 1}/{total} ·"));
        }
    }
}
