// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2026 Dmitriy Dobrovolskiy dima@dobrovolskiy.com

using System;
using System.Drawing;
using System.IO;
using System.Threading.Tasks;
using System.Windows.Forms;

using AcApp = Autodesk.AutoCAD.ApplicationServices.Application;

namespace AutoGAD
{
    /// <summary>
    /// AUTOGADTRACE: image → polylines without the AI. Pick a file (or paste from the clipboard), tune the
    /// tracer with a live preview, insert into the drawing at a picked point - or hand the image to the chat
    /// ("Send to AI") for a semantic redraw with real dimensions.
    /// </summary>
    public class TraceForm : Form
    {
        private static readonly Color Bg = Color.FromArgb(37, 37, 38);
        private static readonly Color Fg = Color.Gainsboro;

        private readonly PictureBox _view;
        private readonly TextBox _path, _layer, _prompt;
        private readonly ComboBox _mode;
        private readonly NumericUpDown _threshold, _blur, _simplify, _minLen, _width, _color, _x, _y;
        private readonly CheckBox _invert, _showOriginal, _pick, _zoom;
        private readonly Label _status;
        private readonly Button _insert, _send;

        private Attachment _image;
        private Bitmap _original, _preview;
        private Raster.Result _result;
        private bool _busy;

        public Attachment Image => _image;
        public Raster.Result Result => _result;
        public string SendPrompt { get; private set; }
        public double Width_ => (double)_width.Value;
        public double X0 => (double)_x.Value;
        public double Y0 => (double)_y.Value;
        public string Layer => _layer.Text.Trim().Length == 0 ? "TRACE" : _layer.Text.Trim();
        public string ColorAci => ((int)_color.Value).ToString();
        public bool PickPoint => _pick.Checked;
        public bool ZoomAfter => _zoom.Checked;

        /// <summary>Show the dialog; on Insert, put the polylines into the active drawing; on Send, hand the image to the chat.</summary>
        public static async void Open(Attachment preset = null)
        {
            var doc = AcApp.DocumentManager.MdiActiveDocument;
            if (doc == null) return;
            DialogResult r; Attachment image; Raster.Result res; double width, x0, y0; string layer, color, prompt; bool pick, zoom;
            using (var f = new TraceForm(preset))
            {
                try { r = AcApp.ShowModalDialog(f); } catch { r = f.ShowDialog(); }
                image = f.Image; res = f.Result; width = f.Width_; x0 = f.X0; y0 = f.Y0; layer = f.Layer; color = f.ColorAci;
                pick = f.PickPoint; zoom = f.ZoomAfter; prompt = f.SendPrompt;
            }
            if (r == DialogResult.OK && res != null && res.Paths.Count > 0)
            {
                string msg = await DrawTools.InsertPaths(doc, res, width, x0, y0, layer, color, zoom, pick);
                doc.Editor.WriteMessage("\nAutoGAD trace: " + msg + "\n");
            }
            else if (r == DialogResult.Yes && image != null)
            {
                AutoGadApp.AskAi(prompt, new[] { image });
            }
        }

        private TraceForm(Attachment preset)
        {
            Text = "AutoGAD — Trace image into the drawing";
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(1040, 640);
            MinimumSize = new Size(760, 480);
            BackColor = Bg; ForeColor = Fg;
            Font = new Font("Segoe UI", 9f);
            ShowInTaskbar = false;

            var side = new Panel { Dock = DockStyle.Right, Width = 330, BackColor = Bg, Padding = new Padding(10, 8, 10, 8), AutoScroll = true };
            int y = 8;
            Label L(string t) { var l = new Label { Text = t, Location = new Point(0, y + 3), Size = new Size(120, 20), ForeColor = Fg }; side.Controls.Add(l); return l; }
            NumericUpDown N(decimal min, decimal max, decimal val, int dec, decimal inc, int x = 124, int w = 90)
            {
                var n = new NumericUpDown { Location = new Point(x, y), Size = new Size(w, 24), Minimum = min, Maximum = max, DecimalPlaces = dec, Increment = inc,
                                            BackColor = Color.FromArgb(45, 45, 48), ForeColor = Color.White, BorderStyle = BorderStyle.FixedSingle };
                n.Value = Math.Max(min, Math.Min(max, val));
                side.Controls.Add(n); return n;
            }
            CheckBox C(string t, bool v) { var c = new CheckBox { Text = t, Location = new Point(0, y), Size = new Size(300, 22), Checked = v, ForeColor = Fg, FlatStyle = FlatStyle.Flat }; side.Controls.Add(c); return c; }
            Button Bt(string t, int x, int w, Action fn, Color? back = null)
            {
                var b = new Button { Text = t, Location = new Point(x, y), Size = new Size(w, 26), FlatStyle = FlatStyle.Flat, BackColor = back ?? Color.FromArgb(62, 62, 66), ForeColor = Color.White };
                b.FlatAppearance.BorderSize = 0; b.Click += (s, e) => fn(); side.Controls.Add(b); return b;
            }

            L("Image");
            _path = new TextBox { Location = new Point(0, y + 22), Size = new Size(300, 24), ReadOnly = true, BackColor = Color.FromArgb(45, 45, 48), ForeColor = Color.White, BorderStyle = BorderStyle.FixedSingle };
            side.Controls.Add(_path);
            y += 50;
            Bt("Browse…", 0, 96, OnBrowse); Bt("Paste", 102, 70, OnPaste); Bt("Preview", 178, 122, () => Retrace(), Color.FromArgb(0, 122, 204));
            y += 36;

            L("Mode");
            _mode = new ComboBox { Location = new Point(124, y), Size = new Size(176, 24), DropDownStyle = ComboBoxStyle.DropDownList, BackColor = Color.FromArgb(45, 45, 48), ForeColor = Color.White, FlatStyle = FlatStyle.Flat };
            _mode.Items.AddRange(new object[] { "auto", "sketch (line art)", "edges (photo)" });
            _mode.SelectedIndex = 0;
            side.Controls.Add(_mode);
            y += 30;
            L("Threshold (0 = auto)"); _threshold = N(0, 254, 0, 0, 5); y += 30;
            L("Blur passes"); _blur = N(0, 3, 1, 0, 1); y += 30;
            L("Simplify, px"); _simplify = N(0, 20, 1.2m, 1, 0.2m); y += 30;
            L("Min length, px"); _minLen = N(0, 500, 8, 0, 2); y += 30;
            _invert = C("Invert (light lines on dark)", false); y += 24;
            _showOriginal = C("Show the original image", false); _showOriginal.CheckedChanged += (s, e) => ShowImage(); y += 30;

            var sep = new Label { Location = new Point(0, y), Size = new Size(300, 1), BackColor = Color.FromArgb(85, 85, 85) }; side.Controls.Add(sep); y += 8;
            L("Width, drawing units"); _width = N(0.001m, 100000000, 1000, 3, 10); y += 30;
            L("Layer");
            _layer = new TextBox { Location = new Point(124, y), Size = new Size(176, 24), Text = "TRACE", BackColor = Color.FromArgb(45, 45, 48), ForeColor = Color.White, BorderStyle = BorderStyle.FixedSingle };
            side.Controls.Add(_layer); y += 30;
            L("Layer colour (ACI)"); _color = N(1, 255, 8, 0, 1); y += 30;
            _pick = C("Pick the insertion point in AutoCAD", true); _pick.CheckedChanged += (s, e) => { _x.Enabled = _y.Enabled = !_pick.Checked; }; y += 24;
            L("Insert at X / Y"); _x = N(-1000000000, 1000000000, 0, 3, 10, 124, 86); _y = N(-1000000000, 1000000000, 0, 3, 10, 214, 86); _x.Enabled = _y.Enabled = false; y += 30;
            _zoom = C("Zoom to extents afterwards", true); y += 30;

            _insert = Bt("Insert into drawing", 0, 300, OnInsert, Color.FromArgb(0, 122, 204)); y += 34;
            var sep2 = new Label { Location = new Point(0, y), Size = new Size(300, 1), BackColor = Color.FromArgb(85, 85, 85) }; side.Controls.Add(sep2); y += 8;
            L("Or ask the AI (spends tokens):"); y += 24;
            _prompt = new TextBox
            {
                Location = new Point(0, y), Size = new Size(300, 48), Multiline = true, BackColor = Color.FromArgb(45, 45, 48), ForeColor = Color.White, BorderStyle = BorderStyle.FixedSingle,
                Text = "Перечерти этот эскиз в чертёж с реальными размерами (единицы чертежа), стены/оси/оборудование на отдельных слоях."
            };
            side.Controls.Add(_prompt); y += 54;
            _send = Bt("Send image + prompt to AI", 0, 300, OnSend); y += 34;
            Bt("Cancel", 200, 100, () => { DialogResult = DialogResult.Cancel; Close(); });

            _view = new PictureBox { Dock = DockStyle.Fill, BackColor = Color.FromArgb(24, 24, 24), SizeMode = PictureBoxSizeMode.Zoom };
            _status = new Label { Dock = DockStyle.Bottom, Height = 22, ForeColor = Color.Silver, BackColor = Bg, Padding = new Padding(8, 3, 0, 0), AutoEllipsis = true };

            Controls.Add(_view);
            Controls.Add(_status);
            Controls.Add(side);
            CancelButton = null;

            if (preset != null) SetImage(preset);
            else _status.Text = "Browse for an image or paste one from the clipboard (Ctrl+V works in the dialog).";
            KeyPreview = true;
            KeyDown += (s, e) => { if (e.Control && e.KeyCode == Keys.V) { OnPaste(); e.Handled = true; } };
            Dpi.Apply(this);
        }

        // ------------------------------------------------------------------ image

        private void OnBrowse()
        {
            using (var dlg = new OpenFileDialog { Filter = "Images (*.png;*.jpg;*.jpeg;*.bmp;*.gif;*.tif;*.tiff;*.webp)|*.png;*.jpg;*.jpeg;*.bmp;*.gif;*.tif;*.tiff;*.webp|All files|*.*", Title = "AutoGAD — image to trace" })
            {
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                try { SetImage(Attachment.FromBytes(File.ReadAllBytes(dlg.FileName), Path.GetFileName(dlg.FileName))); }
                catch (Exception ex) { _status.Text = "Could not open the image: " + ex.Message; }
            }
        }

        private void OnPaste()
        {
            try
            {
                if (Clipboard.ContainsImage())
                {
                    using (var img = Clipboard.GetImage())
                    using (var bmp = new Bitmap(img)) SetImage(Attachment.FromBitmap(bmp, "clipboard-" + DateTime.Now.ToString("HHmmss") + ".png"));
                }
                else if (Clipboard.ContainsFileDropList() && Clipboard.GetFileDropList().Count > 0)
                {
                    string f = Clipboard.GetFileDropList()[0];
                    SetImage(Attachment.FromBytes(File.ReadAllBytes(f), Path.GetFileName(f)));
                }
                else _status.Text = "The clipboard holds no image.";
            }
            catch (Exception ex) { _status.Text = "Paste failed: " + ex.Message; }
        }

        private void SetImage(Attachment a)
        {
            _image = a;
            _path.Text = a.Name + "  (" + a.Width + "×" + a.Height + ")";
            _original?.Dispose();
            _original = a.ToBitmap();
            if (_width.Value == 1000) _width.Value = Math.Min(_width.Maximum, a.Width);   // 1 unit per pixel until the user says otherwise
            Retrace();
        }

        private Raster.Options Options() => new Raster.Options
        {
            Mode = _mode.SelectedIndex == 1 ? "sketch" : _mode.SelectedIndex == 2 ? "edges" : "auto",
            Threshold = (int)_threshold.Value,
            Blur = (int)_blur.Value,
            Simplify = (double)_simplify.Value,
            MinLength = (double)_minLen.Value,
            Invert = _invert.Checked
        };

        private async void Retrace()
        {
            if (_original == null || _busy) return;
            _busy = true; _insert.Enabled = false;
            _status.Text = "Tracing…";
            var opts = Options();
            Bitmap copy = new Bitmap(_original);
            try
            {
                _result = await Task.Run(() => { using (copy) return Raster.Trace(copy, opts); });
                _preview?.Dispose();
                _preview = Raster.Preview(_result, 2000);
                _status.Text = _result.Paths.Count + " polylines, " + _result.Vertices + " vertices · mode " + _result.ModeUsed + " · threshold " + _result.ThresholdUsed +
                               " · traced at " + _result.Width + "×" + _result.Height + " px";
                ShowImage();
            }
            catch (Exception ex) { _status.Text = "Trace failed: " + ex.Message; }
            finally { _busy = false; _insert.Enabled = _result != null && _result.Paths.Count > 0; }
        }

        private void ShowImage()
        {
            _view.Image = _showOriginal.Checked ? (Image)_original : _preview;
        }

        private void OnInsert()
        {
            if (_result == null || _result.Paths.Count == 0) { _status.Text = "Nothing to insert - trace an image first."; return; }
            DialogResult = DialogResult.OK;
            Close();
        }

        private void OnSend()
        {
            if (_image == null) { _status.Text = "Pick an image first."; return; }
            SendPrompt = _prompt.Text.Trim().Length == 0 ? "Draw this image in the drawing." : _prompt.Text.Trim();
            DialogResult = DialogResult.Yes;
            Close();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) { _original?.Dispose(); _preview?.Dispose(); }
            base.Dispose(disposing);
        }
    }
}
