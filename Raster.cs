// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2026 Dmitriy Dobrovolskiy dima@dobrovolskiy.com

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;

namespace AutoGAD
{
    /// <summary>
    /// A file the user attached: an image (for the model to look at and for the tracer to vectorise), a PDF
    /// (sent to the model as it is) or a document whose text was extracted locally (Excel, Word, CSV, text).
    /// </summary>
    public class Attachment
    {
        public string Name;
        public string MediaType;    // image/png, image/jpeg, image/gif, image/webp, application/pdf, text/plain
        public byte[] Bytes;        // images: as sent to the API (already downscaled); documents: the original file
        public int Width, Height;
        public string Text;         // documents: the extracted text that goes with the prompt
        public DateTime Added = DateTime.Now;

        public bool IsImage => MediaType != null && MediaType.StartsWith("image/", StringComparison.Ordinal);
        public bool IsPdf => MediaType == "application/pdf";

        /// <summary>Any supported file: image, PDF, .xlsx / .csv / .docx / text. Throws with a readable reason otherwise.</summary>
        public static Attachment FromFile(string path)
        {
            string name = Path.GetFileName(path);
            string why = DocReader.Unsupported(name);
            if (why != null) throw new NotSupportedException(why);
            var info = new FileInfo(path);
            if (info.Length > DocReader.MaxFileBytes) throw new NotSupportedException("the file is larger than " + DocReader.MaxFileBytes / (1024 * 1024) + " MB");

            byte[] raw = DocReader.ReadShared(path);

            if (DocReader.IsImage(name)) return FromBytes(raw, name);
            if (DocReader.Ext(name) == ".pdf") return new Attachment { Name = name, MediaType = "application/pdf", Bytes = raw };
            return new Attachment { Name = name, MediaType = "text/plain", Bytes = raw, Text = DocReader.Extract(raw, name) };
        }

        public const int MaxSide = 1568;        // Anthropic's recommended longest side
        public const int MaxBytes = 3 * 1024 * 1024;

        /// <summary>Decode, downscale to <see cref="MaxSide"/> and re-encode as JPEG when the original is too big.</summary>
        public static Attachment FromBytes(byte[] raw, string name)
        {
            using (var ms = new MemoryStream(raw))
            using (var img = Image.FromStream(ms))
            {
                string ext = (Path.GetExtension(name ?? "") ?? "").ToLowerInvariant();
                string media = ext == ".jpg" || ext == ".jpeg" ? "image/jpeg" : ext == ".gif" ? "image/gif" : ext == ".webp" ? "image/webp" : "image/png";
                bool small = Math.Max(img.Width, img.Height) <= MaxSide && raw.Length <= MaxBytes && (media == "image/png" || media == "image/jpeg" || media == "image/gif");
                if (small) return new Attachment { Name = name, MediaType = media, Bytes = raw, Width = img.Width, Height = img.Height };

                double k = Math.Min(1.0, (double)MaxSide / Math.Max(img.Width, img.Height));
                int w = Math.Max(1, (int)Math.Round(img.Width * k)), h = Math.Max(1, (int)Math.Round(img.Height * k));
                using (var bmp = new Bitmap(w, h, PixelFormat.Format24bppRgb))
                {
                    using (var g = Graphics.FromImage(bmp))
                    {
                        g.Clear(Color.White);
                        g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                        g.DrawImage(img, 0, 0, w, h);
                    }
                    return new Attachment { Name = name, MediaType = "image/jpeg", Bytes = Jpeg(bmp, 85L), Width = w, Height = h };
                }
            }
        }

        public static Attachment FromBitmap(Bitmap bmp, string name)
        {
            using (var ms = new MemoryStream())
            {
                bmp.Save(ms, ImageFormat.Png);
                return FromBytes(ms.ToArray(), name ?? "clipboard.png");
            }
        }

        public static byte[] Jpeg(Bitmap bmp, long quality)
        {
            var codec = ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == ImageFormat.Jpeg.Guid);
            using (var p = new EncoderParameters(1))
            using (var ms = new MemoryStream())
            {
                p.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, quality);
                bmp.Save(ms, codec, p);
                return ms.ToArray();
            }
        }

        public Bitmap ToBitmap()
        {
            using (var ms = new MemoryStream(Bytes)) return new Bitmap(Image.FromStream(ms));
        }

        /// <summary>Small JPEG thumbnail as a data: URI for the transcript.</summary>
        public string ThumbDataUri(int side = 160)
        {
            try
            {
                using (var src = ToBitmap())
                {
                    double k = Math.Min(1.0, (double)side / Math.Max(src.Width, src.Height));
                    int w = Math.Max(1, (int)(src.Width * k)), h = Math.Max(1, (int)(src.Height * k));
                    using (var bmp = new Bitmap(w, h, PixelFormat.Format24bppRgb))
                    {
                        using (var g = Graphics.FromImage(bmp)) { g.Clear(Color.White); g.DrawImage(src, 0, 0, w, h); }
                        return "data:image/jpeg;base64," + Convert.ToBase64String(Jpeg(bmp, 70L));
                    }
                }
            }
            catch { return null; }
        }

        public string Base64 => Convert.ToBase64String(Bytes);
    }

    /// <summary>Images attached during this AutoCAD session, newest last (the trace tool picks from here).</summary>
    public static class ImageStore
    {
        public const int Max = 12;
        private static readonly List<Attachment> _items = new List<Attachment>();

        public static void Add(Attachment a)
        {
            if (a == null) return;
            lock (_items)
            {
                _items.RemoveAll(x => x.Name == a.Name);
                _items.Add(a);
                if (_items.Count > Max) _items.RemoveRange(0, _items.Count - Max);
            }
        }

        public static Attachment Latest { get { lock (_items) return _items.Count == 0 ? null : _items[_items.Count - 1]; } }

        public static Attachment Find(string nameOrIndex)
        {
            lock (_items)
            {
                if (_items.Count == 0) return null;
                if (string.IsNullOrWhiteSpace(nameOrIndex) || nameOrIndex.Trim().ToLowerInvariant() == "last" || nameOrIndex.Trim().ToLowerInvariant() == "latest") return Latest;
                if (int.TryParse(nameOrIndex.Trim(), out int i)) return i >= 0 && i < _items.Count ? _items[i] : (i < 0 && _items.Count + i >= 0 ? _items[_items.Count + i] : null);
                return _items.LastOrDefault(x => string.Equals(x.Name, nameOrIndex.Trim(), StringComparison.OrdinalIgnoreCase))
                    ?? _items.LastOrDefault(x => (x.Name ?? "").IndexOf(nameOrIndex.Trim(), StringComparison.OrdinalIgnoreCase) >= 0);
            }
        }

        public static string List()
        {
            lock (_items)
            {
                if (_items.Count == 0) return "(no images attached this session)";
                return string.Join("; ", _items.Select((a, i) => "[" + i + "] " + a.Name + " " + a.Width + "x" + a.Height));
            }
        }
    }

    /// <summary>
    /// Raster → vector, with no external libraries and no tokens: a photo of a sketch or a scanned plan
    /// becomes polylines.
    ///   sketch mode: threshold (Otsu) → Zhang-Suen thinning → 1-px centre lines
    ///   edges mode:  Gaussian blur → Sobel → non-maximum suppression → hysteresis (Canny) → thinning
    /// then chains of pixels are followed into paths and simplified with Douglas-Peucker.
    /// Coordinates are pixels (origin top-left, y down); the caller maps them into the drawing.
    /// </summary>
    public static class Raster
    {
        public class Options
        {
            public string Mode = "auto";        // auto | sketch | edges
            public int Threshold = 0;           // 0 = automatic (Otsu); sketch: gray level, edges: gradient high threshold
            public bool Invert = false;         // sketch: light lines on dark paper
            public int MaxSide = 1200;          // downscale before tracing (speed + noise)
            public double Simplify = 1.2;       // Douglas-Peucker tolerance, px
            public double MinLength = 8;        // drop paths shorter than this, px
            public int Blur = 1;                // gaussian passes (0-3)
        }

        public class Result
        {
            public int Width, Height;
            public string ModeUsed;
            public int ThresholdUsed;
            public List<List<PointF>> Paths = new List<List<PointF>>();
            public List<bool> Closed = new List<bool>();
            public int Vertices => Paths.Sum(p => p.Count);
        }

        // ------------------------------------------------------------------ entry

        public static Result Trace(Bitmap src, Options o)
        {
            o = o ?? new Options();
            int w, h;
            byte[] gray = ToGray(src, o.MaxSide, out w, out h);
            var res = new Result { Width = w, Height = h };
            for (int i = 0; i < Math.Max(0, Math.Min(3, o.Blur)); i++) gray = Gauss3(gray, w, h);

            string mode = (o.Mode ?? "auto").ToLowerInvariant();
            if (mode == "auto") mode = LooksLikeLineArt(gray) ? "sketch" : "edges";
            res.ModeUsed = mode;

            bool[] bin;
            if (mode == "sketch")
            {
                int t = o.Threshold > 0 ? o.Threshold : Otsu(gray);
                res.ThresholdUsed = t;
                bin = new bool[w * h];
                for (int i = 0; i < bin.Length; i++) bin[i] = o.Invert ? gray[i] > t : gray[i] < t;
            }
            else
            {
                bin = Canny(gray, w, h, o.Threshold, out int used);
                res.ThresholdUsed = used;
            }
            ClearBorder(bin, w, h);
            Thin(bin, w, h);

            foreach (var path in Chains(bin, w, h))
            {
                var pts = path.Select(p => new PointF(p.X, p.Y)).ToList();
                bool closed = pts.Count > 3 && Dist(pts[0], pts[pts.Count - 1]) <= 2.0;
                if (closed) pts.RemoveAt(pts.Count - 1);
                var simp = Simplify(pts, o.Simplify);
                if (simp.Count < 2) continue;
                double len = 0;
                for (int i = 1; i < simp.Count; i++) len += Dist(simp[i - 1], simp[i]);
                if (closed) len += Dist(simp[simp.Count - 1], simp[0]);
                if (len < o.MinLength) continue;
                res.Paths.Add(simp);
                res.Closed.Add(closed && simp.Count >= 3);
            }
            return res;
        }

        // ------------------------------------------------------------------ pixels

        private static byte[] ToGray(Bitmap src, int maxSide, out int w, out int h)
        {
            double k = Math.Min(1.0, (double)maxSide / Math.Max(src.Width, src.Height));
            w = Math.Max(2, (int)Math.Round(src.Width * k)); h = Math.Max(2, (int)Math.Round(src.Height * k));
            using (var bmp = new Bitmap(w, h, PixelFormat.Format24bppRgb))
            {
                using (var g = Graphics.FromImage(bmp))
                {
                    g.Clear(Color.White);
                    g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                    g.DrawImage(src, 0, 0, w, h);
                }
                var data = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
                try
                {
                    var gray = new byte[w * h];
                    var row = new byte[data.Stride];
                    for (int y = 0; y < h; y++)
                    {
                        System.Runtime.InteropServices.Marshal.Copy(data.Scan0 + y * data.Stride, row, 0, data.Stride);
                        for (int x = 0; x < w; x++)
                        {
                            int b = row[x * 3], gg = row[x * 3 + 1], r = row[x * 3 + 2];
                            gray[y * w + x] = (byte)((r * 299 + gg * 587 + b * 114) / 1000);
                        }
                    }
                    return gray;
                }
                finally { bmp.UnlockBits(data); }
            }
        }

        private static byte[] Gauss3(byte[] g, int w, int h)
        {
            var o = new byte[g.Length];
            int[] k = { 1, 2, 1 };
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                {
                    int s = 0;
                    for (int dy = -1; dy <= 1; dy++)
                        for (int dx = -1; dx <= 1; dx++)
                        {
                            int xx = Math.Min(w - 1, Math.Max(0, x + dx)), yy = Math.Min(h - 1, Math.Max(0, y + dy));
                            s += g[yy * w + xx] * k[dx + 1] * k[dy + 1];
                        }
                    o[y * w + x] = (byte)(s / 16);
                }
            return o;
        }

        /// <summary>Line art has a strongly bimodal histogram with most pixels near white.</summary>
        private static bool LooksLikeLineArt(byte[] g)
        {
            int t = Otsu(g);
            long dark = 0, bright = 0, mid = 0;
            foreach (byte v in g) { if (v < t - 25) dark++; else if (v > t + 25) bright++; else mid++; }
            double n = g.Length;
            // thin dark lines on a light ground: little foreground, few in-between tones (photos and gradients have many)
            return bright / n > 0.6 && mid / n < 0.15 && dark / n < 0.15;
        }

        public static int Otsu(byte[] g)
        {
            var hist = new long[256];
            foreach (byte v in g) hist[v]++;
            long total = g.Length; double sum = 0;
            for (int i = 0; i < 256; i++) sum += i * (double)hist[i];
            double sumB = 0; long wB = 0; double best = -1; int th = 128;
            for (int t = 0; t < 256; t++)
            {
                wB += hist[t]; if (wB == 0) continue;
                long wF = total - wB; if (wF == 0) break;
                sumB += t * (double)hist[t];
                double mB = sumB / wB, mF = (sum - sumB) / wF;
                double between = wB * (double)wF * (mB - mF) * (mB - mF);
                if (between > best) { best = between; th = t; }
            }
            return th;
        }

        private static bool[] Canny(byte[] g, int w, int h, int highOpt, out int highUsed)
        {
            var mag = new float[w * h];
            var dir = new byte[w * h];    // 0: 0°, 1: 45°, 2: 90°, 3: 135°
            for (int y = 1; y < h - 1; y++)
                for (int x = 1; x < w - 1; x++)
                {
                    int i = y * w + x;
                    int gx = -g[i - w - 1] + g[i - w + 1] - 2 * g[i - 1] + 2 * g[i + 1] - g[i + w - 1] + g[i + w + 1];
                    int gy = -g[i - w - 1] - 2 * g[i - w] - g[i - w + 1] + g[i + w - 1] + 2 * g[i + w] + g[i + w + 1];
                    mag[i] = (float)Math.Sqrt(gx * gx + gy * gy);
                    double a = Math.Atan2(gy, gx) * 180 / Math.PI; if (a < 0) a += 180;
                    dir[i] = (byte)(a < 22.5 || a >= 157.5 ? 0 : a < 67.5 ? 1 : a < 112.5 ? 2 : 3);
                }

            // non-maximum suppression
            var nms = new float[w * h];
            for (int y = 1; y < h - 1; y++)
                for (int x = 1; x < w - 1; x++)
                {
                    int i = y * w + x; float m = mag[i]; if (m == 0) continue;
                    float a, b;
                    switch (dir[i])
                    {
                        case 0: a = mag[i - 1]; b = mag[i + 1]; break;
                        case 1: a = mag[i - w + 1]; b = mag[i + w - 1]; break;
                        case 2: a = mag[i - w]; b = mag[i + w]; break;
                        default: a = mag[i - w - 1]; b = mag[i + w + 1]; break;
                    }
                    if (m >= a && m >= b) nms[i] = m;
                }

            // thresholds: automatic high = 85th percentile of the surviving gradient magnitudes (keeps
            // weak-but-real edges in low-contrast photos), low = 35 % of high for the hysteresis
            int high = highOpt;
            if (high <= 0)
            {
                var vals = new List<float>();
                foreach (float v in nms) if (v > 4) vals.Add(v);
                if (vals.Count > 0)
                {
                    vals.Sort();
                    high = (int)Math.Round(vals[(int)(vals.Count * 0.85)]);
                }
                else high = 60;
                if (high < 20) high = 20;
            }
            highUsed = high;
            float low = high * 0.35f;

            var strong = new bool[w * h]; var weak = new bool[w * h];
            for (int i = 0; i < nms.Length; i++) { if (nms[i] >= high) strong[i] = true; else if (nms[i] >= low) weak[i] = true; }
            // hysteresis: weak pixels connected to strong ones survive
            var stack = new Stack<int>();
            for (int i = 0; i < strong.Length; i++) if (strong[i]) stack.Push(i);
            while (stack.Count > 0)
            {
                int i = stack.Pop(); int x = i % w, y = i / w;
                for (int dy = -1; dy <= 1; dy++)
                    for (int dx = -1; dx <= 1; dx++)
                    {
                        int xx = x + dx, yy = y + dy; if (xx < 0 || yy < 0 || xx >= w || yy >= h) continue;
                        int j = yy * w + xx;
                        if (weak[j] && !strong[j]) { strong[j] = true; stack.Push(j); }
                    }
            }
            return strong;
        }

        private static void ClearBorder(bool[] b, int w, int h)
        {
            for (int x = 0; x < w; x++) { b[x] = false; b[(h - 1) * w + x] = false; }
            for (int y = 0; y < h; y++) { b[y * w] = false; b[y * w + w - 1] = false; }
        }

        /// <summary>Zhang-Suen thinning to 1-pixel skeletons.</summary>
        private static void Thin(bool[] p, int w, int h)
        {
            var del = new List<int>();
            for (int iter = 0; iter < 200; iter++)
            {
                bool changed = false;
                for (int step = 0; step < 2; step++)
                {
                    del.Clear();
                    for (int y = 1; y < h - 1; y++)
                        for (int x = 1; x < w - 1; x++)
                        {
                            int i = y * w + x; if (!p[i]) continue;
                            bool p2 = p[i - w], p3 = p[i - w + 1], p4 = p[i + 1], p5 = p[i + w + 1], p6 = p[i + w], p7 = p[i + w - 1], p8 = p[i - 1], p9 = p[i - w - 1];
                            int bn = (p2 ? 1 : 0) + (p3 ? 1 : 0) + (p4 ? 1 : 0) + (p5 ? 1 : 0) + (p6 ? 1 : 0) + (p7 ? 1 : 0) + (p8 ? 1 : 0) + (p9 ? 1 : 0);
                            if (bn < 2 || bn > 6) continue;
                            int a = 0;
                            if (!p2 && p3) a++; if (!p3 && p4) a++; if (!p4 && p5) a++; if (!p5 && p6) a++;
                            if (!p6 && p7) a++; if (!p7 && p8) a++; if (!p8 && p9) a++; if (!p9 && p2) a++;
                            if (a != 1) continue;
                            bool c1 = step == 0 ? !(p2 && p4 && p6) : !(p2 && p4 && p8);
                            bool c2 = step == 0 ? !(p4 && p6 && p8) : !(p2 && p6 && p8);
                            if (c1 && c2) del.Add(i);
                        }
                    foreach (int i in del) p[i] = false;
                    if (del.Count > 0) changed = true;
                }
                if (!changed) break;
            }
        }

        // ------------------------------------------------------------------ chains

        private static readonly int[] Nx = { 1, 0, -1, 0, 1, -1, -1, 1 };   // 4-neighbours first, then diagonals
        private static readonly int[] Ny = { 0, 1, 0, -1, 1, 1, -1, -1 };

        private static int Neighbours(bool[] p, int w, int x, int y)
        {
            int n = 0;
            for (int k = 0; k < 8; k++) if (p[(y + Ny[k]) * w + x + Nx[k]]) n++;
            return n;
        }

        /// <summary>Follow skeleton pixels into paths: endpoints first, then junction branches, then loops.</summary>
        private static List<List<Point>> Chains(bool[] p, int w, int h)
        {
            var paths = new List<List<Point>>();
            var visited = new bool[w * h];
            var starts = new List<int>();
            var junctions = new List<int>();
            for (int y = 1; y < h - 1; y++)
                for (int x = 1; x < w - 1; x++)
                {
                    int i = y * w + x; if (!p[i]) continue;
                    int n = Neighbours(p, w, x, y);
                    if (n <= 1) starts.Add(i); else if (n >= 3) junctions.Add(i);
                }

            void Walk(int start)
            {
                var path = new List<Point>();
                int cur = start;
                visited[cur] = true;
                path.Add(new Point(cur % w, cur / w));
                while (true)
                {
                    int x = cur % w, y = cur / w, next = -1;
                    for (int k = 0; k < 8; k++)
                    {
                        int j = (y + Ny[k]) * w + x + Nx[k];
                        if (p[j] && !visited[j]) { next = j; break; }
                    }
                    if (next < 0)
                    {
                        // close a loop back to the start if adjacent
                        if (path.Count > 2 && Math.Abs(x - start % w) <= 1 && Math.Abs(y - start / w) <= 1) path.Add(path[0]);
                        break;
                    }
                    visited[next] = true;
                    path.Add(new Point(next % w, next / w));
                    cur = next;
                    if (Neighbours(p, w, cur % w, cur / w) >= 3) break;   // stop at a junction; branches start from it
                }
                if (path.Count >= 2) paths.Add(path);
            }

            foreach (int s in starts) if (!visited[s]) Walk(s);
            foreach (int j in junctions)
            {
                // every unvisited branch leaving the junction becomes its own path starting at the junction
                int x = j % w, y = j / w;
                for (int k = 0; k < 8; k++)
                {
                    int n = (y + Ny[k]) * w + x + Nx[k];
                    if (p[n] && !visited[n])
                    {
                        bool wasVisited = visited[j];
                        visited[j] = false;
                        Walk(j);
                        visited[j] = true || wasVisited;
                    }
                }
            }
            for (int i = 0; i < p.Length; i++) if (p[i] && !visited[i]) Walk(i);   // pure loops
            return paths;
        }

        // ------------------------------------------------------------------ simplification

        public static List<PointF> Simplify(List<PointF> pts, double tol)
        {
            if (pts.Count < 3 || tol <= 0) return new List<PointF>(pts);
            var keep = new bool[pts.Count];
            keep[0] = keep[pts.Count - 1] = true;
            var stack = new Stack<(int, int)>();
            stack.Push((0, pts.Count - 1));
            while (stack.Count > 0)
            {
                var (a, b) = stack.Pop();
                double maxD = 0; int idx = -1;
                for (int i = a + 1; i < b; i++)
                {
                    double d = PerpDist(pts[i], pts[a], pts[b]);
                    if (d > maxD) { maxD = d; idx = i; }
                }
                if (idx >= 0 && maxD > tol) { keep[idx] = true; stack.Push((a, idx)); stack.Push((idx, b)); }
            }
            var o = new List<PointF>();
            for (int i = 0; i < pts.Count; i++) if (keep[i]) o.Add(pts[i]);
            return o;
        }

        private static double PerpDist(PointF p, PointF a, PointF b)
        {
            double dx = b.X - a.X, dy = b.Y - a.Y, len2 = dx * dx + dy * dy;
            if (len2 < 1e-12) return Dist(p, a);
            double t = ((p.X - a.X) * dx + (p.Y - a.Y) * dy) / len2;
            t = Math.Max(0, Math.Min(1, t));
            double px = a.X + t * dx, py = a.Y + t * dy;
            return Math.Sqrt((p.X - px) * (p.X - px) + (p.Y - py) * (p.Y - py));
        }

        public static double Dist(PointF a, PointF b) => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y));

        // ------------------------------------------------------------------ preview

        /// <summary>Render the traced paths as an image (for the Trace dialog).</summary>
        public static Bitmap Preview(Result r, int maxSide)
        {
            double k = Math.Min(1.0, (double)maxSide / Math.Max(r.Width, r.Height));
            int w = Math.Max(1, (int)(r.Width * k)), h = Math.Max(1, (int)(r.Height * k));
            var bmp = new Bitmap(w, h, PixelFormat.Format24bppRgb);
            using (var g = Graphics.FromImage(bmp))
            using (var pen = new Pen(Color.FromArgb(40, 200, 255), 1f))
            using (var pen2 = new Pen(Color.FromArgb(255, 170, 40), 1f))
            {
                g.Clear(Color.FromArgb(24, 24, 24));
                g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                for (int i = 0; i < r.Paths.Count; i++)
                {
                    var pts = r.Paths[i].Select(p => new PointF((float)(p.X * k), (float)(p.Y * k))).ToArray();
                    if (pts.Length < 2) continue;
                    if (r.Closed[i]) g.DrawPolygon(pen2, pts); else g.DrawLines(pen, pts);
                }
            }
            return bmp;
        }
    }
}
