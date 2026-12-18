// SPDX-License-Identifier: AGPL-3.0-or-later
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.Geometry;
using AcApp = Autodesk.AutoCAD.ApplicationServices.Application;

namespace AutoGAD
{
    // Display-only window owned by AutoCAD. No entities, transients, focus changes or DWG edits.
    internal sealed class ActivityOverlay
    {
        private readonly McpActivity _activity;
        private Timer _timer;
        private BadgeWindow _window;
        private readonly List<DrawingMotion> _motions = new();
        private PointerWindow _pointers;

        public ActivityOverlay(McpActivity activity) { _activity = activity; }

        public void Play(Document doc, McpActivity.Badge agent, List<DrawingStroke> strokes, int stepMs = 0)
        {
            if (!ReferenceEquals(doc, AcApp.DocumentManager.MdiActiveDocument)) return;
            long now = Environment.TickCount64;
            var previous = _motions.LastOrDefault(m => m.Agent.Color == agent.Color);
            // Keep short successive edits in order. Never build an unbounded playback backlog.
            if (previous != null && (stepMs > 0 || !ReferenceEquals(previous.Drawing, doc) || previous.Agent.Agent != agent.Agent ||
                previous.End - now > 3500 || _motions.Count(m => m.Agent.Color == agent.Color) >= 8))
            {
                _motions.RemoveAll(m => m.Agent.Color == agent.Color);
                previous = null;
            }
            _motions.Add(new DrawingMotion(agent, doc, strokes, Math.Max(now, previous?.End ?? now), stepMs));
            ShowActivity();
        }

        public void ShowActivity()
        {
            if (_timer == null)
            {
                _timer = new Timer { Interval = 180 };
                _timer.Tick += (s, e) => Refresh();
                _timer.Start();
            }
            Refresh();
        }

        public void Stop()
        {
            _timer?.Dispose();
            _timer = null;
            _window?.Dispose();
            _window = null;
            _motions.Clear();
            _pointers?.Close();
            _pointers = null;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct Rect { public int Left, Top, Right, Bottom; }
        [DllImport("user32.dll")] private static extern bool GetClientRect(IntPtr hwnd, out Rect rect);
        [DllImport("user32.dll")] private static extern bool ClientToScreen(IntPtr hwnd, ref Point point);
        [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hwnd);
        [DllImport("user32.dll")] private static extern uint GetDpiForWindow(IntPtr hwnd);

        private void Refresh()
        {
            try
            {
                long now = Environment.TickCount64;
                var rows = _activity.Badges(now);
                var doc = AcApp.DocumentManager.MdiActiveDocument;
                _motions.RemoveAll(m => !ReferenceEquals(m.Drawing, doc) || now >= m.End + DrawingMotion.HoldMs);
                int interval = _motions.Count == 0 ? 180 : 30;
                if (_timer.Interval != interval) _timer.Interval = interval;
                if (rows.Length == 0 && _motions.Count == 0)
                {
                    if (!_activity.Busy) Stop();
                    else { _window?.Hide(); _pointers?.Hide(); }
                    return;
                }
                var owner = AcApp.MainWindow.Handle;
                var view = doc == null ? owner : doc.Window.Handle;
                var origin = new Point();
                if (IsIconic(owner) || !GetClientRect(view, out var area) || !ClientToScreen(view, ref origin))
                {
                    _window?.Hide();
                    _pointers?.Hide();
                    return;
                }
                var visible = DrawPointers(doc, owner, new Rectangle(origin.X, origin.Y, area.Right, area.Bottom), now);
                if (visible != 0)
                    rows = rows.Where(r => (visible & (1 << r.Color)) == 0 || r.State is not ("Working" or "Done")).ToArray();
                float scale = Math.Max(1f, GetDpiForWindow(view) / 96f);
                int pad = (int)(16 * scale), top = (int)((doc == null ? 180 : 60) * scale);
                int width = Math.Min((int)(274 * scale), area.Right - 2 * pad);
                int rowHeight = (int)(50 * scale);
                int count = Math.Min(rows.Length, (area.Bottom - top - pad) / rowHeight);
                if (width < 160 * scale || count < 1)
                {
                    _window?.Hide();
                    return;
                }
                if (_window == null || _window.IsDisposed) _window = new BadgeWindow();
                _window.Bounds = new Rectangle(origin.X + pad, origin.Y + top, width, rowHeight * count);
                _window.SetRows(rows.Take(count).ToArray());
                if (!_window.Visible) _window.Show(new Owner(owner));
                _window.Update();
            }
            catch { _window?.Hide(); _pointers?.Hide(); } // a document can close during a window transition
        }

        private int DrawPointers(Document doc, IntPtr owner, Rectangle bounds, long now)
        {
            int visible = 0;
            if (doc != null && _motions.Count > 0 && bounds.Width > 100 && bounds.Height > 60)
            {
                try
                {
                    int viewport = Convert.ToInt32(AcApp.GetSystemVariable("CVPORT"));
                    var editor = doc.Editor;
                    Point Project(WorldPoint p) => AcApp.ToSystemDrawingPoint(
                        editor.PointToScreen(new Point3d(p.X, p.Y, p.Z), viewport));
                    var cursors = new List<PointerWindow.CursorFrame>();
                    foreach (var m in _motions.AsEnumerable().Reverse())
                    {
                        if (now < m.Start || (visible & (1 << m.Agent.Color)) != 0) continue;
                        var frame = PointerWindow.Project(m, now, BadgeWindow.Colors[m.Agent.Color], Project, bounds.Size);
                        if (frame == null) continue;
                        cursors.Add(frame);
                        visible |= 1 << m.Agent.Color;
                    }
                    if (cursors.Count > 0)
                    {
                        _pointers ??= new PointerWindow(owner);
                        _pointers.Display(bounds, cursors);
                        return visible;
                    }
                }
                catch { /* Leave the regular status badge visible if projection is unavailable. */ }
            }
            _pointers?.Hide();
            return 0;
        }

        private sealed record Owner(IntPtr Handle) : IWin32Window;

        private sealed class BadgeWindow : Form
        {
            internal static readonly Color[] Colors = {
                Color.FromArgb(95, 205, 255), Color.FromArgb(255, 183, 85),
                Color.FromArgb(108, 226, 161), Color.FromArgb(200, 158, 255),
                Color.FromArgb(255, 135, 161), Color.FromArgb(226, 220, 93),
                Color.FromArgb(82, 226, 220), Color.FromArgb(255, 150, 102)
            };
            private readonly Font _heading = new Font("Segoe UI", 9f, FontStyle.Bold);
            private readonly Font _detail = new Font("Segoe UI", 9f);
            private McpActivity.Badge[] _rows = Array.Empty<McpActivity.Badge>();
            public BadgeWindow()
            {
                FormBorderStyle = FormBorderStyle.None;
                StartPosition = FormStartPosition.Manual;
                ShowInTaskbar = false;
                DoubleBuffered = true;
                BackColor = Color.FromArgb(26, 32, 41);
                Opacity = 0.96;
            }
            protected override bool ShowWithoutActivation => true;
            protected override CreateParams CreateParams
            {
                get
                {
                    var cp = base.CreateParams;
                    // WS_EX_NOACTIVATE | TOOLWINDOW | LAYERED | TRANSPARENT (mouse passes through)
                    cp.ExStyle |= 0x08000000 | 0x80 | 0x80000 | 0x20;
                    return cp;
                }
            }
            public void SetRows(McpActivity.Badge[] rows)
            {
                if (_rows.SequenceEqual(rows)) return;
                _rows = rows;
                Invalidate();
            }
            protected override void OnPaint(PaintEventArgs e)
            {
                if (_rows.Length == 0) return;
                int h = ClientSize.Height / _rows.Length, w = ClientSize.Width;
                int pad = h / 4, statusWidth = h * 8 / 5;
                const TextFormatFlags flags = TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter |
                    TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix;
                using var line = new Pen(Color.FromArgb(56, 65, 77));
                for (int i = 0; i < _rows.Length; i++)
                {
                    var row = _rows[i];
                    var color = Colors[row.Color];
                    using var accent = new SolidBrush(color);
                    int y = i * h;
                    if (i > 0) e.Graphics.DrawLine(line, 0, y, w, y);
                    e.Graphics.FillRectangle(accent, 0, y, Math.Max(3, h / 13), h);
                    TextRenderer.DrawText(e.Graphics, row.Agent, _heading,
                        new Rectangle(pad, y + 2, w - statusWidth - 2 * pad, h / 2), color, flags);
                    TextRenderer.DrawText(e.Graphics, row.State, _detail,
                        new Rectangle(w - statusWidth - pad, y + 2, statusWidth, h / 2),
                        row.State == "Error" ? Color.Salmon : Color.Silver, flags | TextFormatFlags.Right);
                    TextRenderer.DrawText(e.Graphics, row.Action, _detail,
                        new Rectangle(pad, y + h / 2 - 2, w - 2 * pad, h / 2), Color.WhiteSmoke, flags);
                }
            }
            protected override void Dispose(bool disposing)
            {
                if (disposing) { _heading.Dispose(); _detail.Dispose(); }
                base.Dispose(disposing);
            }
        }
    }
}
