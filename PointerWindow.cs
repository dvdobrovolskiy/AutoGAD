// SPDX-License-Identifier: AGPL-3.0-or-later
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using Pixel = System.Drawing.Point;
using PixelRect = System.Drawing.Rectangle;
using PixelSize = System.Drawing.Size;
using Ink = System.Drawing.Color;

namespace AutoGAD
{
    // One transparent, non-activating surface for all agents. CAD projection happens on
    // the host timer, outside WPF rendering. Coordinates are relative to the DWG window.
    internal sealed class PointerWindow : Window
    {
        internal record CursorFrame(string Name, string Detail, Ink Color, Pixel Tip, List<Pixel[]> Paths);
        private readonly Surface _surface = new();
        private readonly IntPtr _handle;
        private PixelRect _bounds;

        [DllImport("user32.dll")] private static extern int GetWindowLongW(IntPtr hwnd, int index);
        [DllImport("user32.dll")] private static extern int SetWindowLongW(IntPtr hwnd, int index, int value);
        [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after,
            int x, int y, int width, int height, uint flags);

        public PointerWindow(IntPtr owner)
        {
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            ShowInTaskbar = ShowActivated = Focusable = IsHitTestVisible = false;
            AllowsTransparency = true;
            Background = Brushes.Transparent;
            Content = _surface;
            var helper = new WindowInteropHelper(this) { Owner = owner };
            _handle = helper.EnsureHandle();
            // WS_EX_NOACTIVATE | TOOLWINDOW | TRANSPARENT, layered by AllowsTransparency.
            int style = GetWindowLongW(_handle, -20);
            SetWindowLongW(_handle, -20, style | 0x08000000 | 0x80 | 0x20);
        }

        public void Display(PixelRect bounds, List<CursorFrame> frames)
        {
            _surface.Frames = frames;
            if (!IsVisible) Show();
            if (_bounds != bounds && SetWindowPos(_handle, IntPtr.Zero, bounds.X, bounds.Y,
                bounds.Width, bounds.Height, 0x14)) _bounds = bounds; // no activation or z-order change
            _surface.InvalidateVisual();
        }

        internal static CursorFrame Project(DrawingMotion motion, long now, Ink ink,
            Func<WorldPoint, Pixel> project, PixelSize size)
        {
            var f = motion.At(now);
            var tip = project(f.Tip);
            if (tip.X < 0 || tip.Y < 0 || tip.X >= size.Width || tip.Y >= size.Height) return null;
            var paths = new List<Pixel[]>();
            int budget = 640;
            for (int i = f.Current; i >= f.First && budget > 0; i--)
            {
                var src = motion.Strokes[i].Points;
                int last = i == f.Current ? f.Vertex : src.Length - 1;
                if (src.Length == 1) continue;
                int first = Math.Max(0, last + 1 - budget);
                var line = new Pixel[last - first + 1 + (i == f.Current ? 1 : 0)];
                for (int j = first; j <= last; j++) line[j - first] = project(src[j]);
                if (i == f.Current) line[^1] = tip;
                if (line.Length > 1) paths.Add(line);
                budget -= line.Length;
            }
            string count = motion.Strokes.Count > 1 ? $"   {f.Current + 1}/{motion.Strokes.Count}" : "";
            return new CursorFrame(motion.Agent.Agent, motion.Strokes[f.Current].Label + count, ink, tip, paths);
        }

        private sealed class Surface : FrameworkElement
        {
            internal List<CursorFrame> Frames = new();
            private static readonly Typeface Bold = new("Segoe UI Semibold");
            private static readonly Typeface Normal = new("Segoe UI");
            private static readonly Brush Dark = new SolidColorBrush(Color.FromArgb(242, 22, 29, 39));

            protected override void OnRender(DrawingContext dc)
            {
                var dpi = VisualTreeHelper.GetDpi(this);
                Point Dip(Pixel p) => new(p.X / dpi.DpiScaleX, p.Y / dpi.DpiScaleY);
                var labels = new List<Rect>();
                foreach (var frame in Frames)
                {
                    var c = frame.Color;
                    var accent = new SolidColorBrush(Color.FromRgb(c.R, c.G, c.B));
                    var stroke = new Pen(accent, 2.4) { LineJoin = PenLineJoin.Round };
                    var outline = new Pen(Dark, 4.5) { LineJoin = PenLineJoin.Round };
                    foreach (var path in frame.Paths)
                    {
                        var line = new StreamGeometry();
                        using (var ctx = line.Open())
                        {
                            ctx.BeginFigure(Dip(path[0]), false, false);
                            for (int j = 1; j < path.Length; j++) ctx.LineTo(Dip(path[j]), true, true);
                        }
                        dc.DrawGeometry(null, outline, line);
                        dc.DrawGeometry(null, stroke, line);
                    }

                    var tip = Dip(frame.Tip);
                    var name = new FormattedText(frame.Name, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                        Bold, 12, accent, dpi.PixelsPerDip);
                    var detail = new FormattedText(frame.Detail, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                        Normal, 11, Brushes.WhiteSmoke, dpi.PixelsPerDip);
                    double width = Math.Max(name.Width, detail.Width) + 18;
                    double dx = tip.X + 21 + width < ActualWidth ? 1 : -1;
                    double dy = tip.Y + 60 < ActualHeight ? 1 : -1;
                    var box = new Rect(Math.Max(0, dx > 0 ? tip.X + 18 : tip.X - width - 18),
                        Math.Max(0, dy > 0 ? tip.Y + 12 : tip.Y - 56), width, 44);
                    foreach (var used in labels)
                        if (box.IntersectsWith(used) && box.Y + dy * 48 >= 0 && box.Bottom + dy * 48 <= ActualHeight)
                            box.Offset(0, dy * 48);
                    labels.Add(box);
                    var arrow = new StreamGeometry();
                    using (var ctx = arrow.Open())
                    {
                        ctx.BeginFigure(tip, true, true);
                        ctx.LineTo(tip + new Vector(dx * 18, dy * 7), true, false);
                        ctx.LineTo(tip + new Vector(dx * 9, dy * 10), true, false);
                        ctx.LineTo(tip + new Vector(dx * 6, dy * 19), true, false);
                    }
                    dc.DrawGeometry(accent, new Pen(Dark, 1.6), arrow);
                    dc.DrawRoundedRectangle(Dark, new Pen(accent, 1), box, 6, 6);
                    dc.DrawText(name, new Point(box.X + 9, box.Y + 5));
                    dc.DrawText(detail, new Point(box.X + 9, box.Y + 22));
                }
            }
        }
    }
}
