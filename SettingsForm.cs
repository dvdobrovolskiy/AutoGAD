// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2026 Dmitriy Dobrovolskiy dima@dobrovolskiy.com

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Windows.Forms;

using AcApp = Autodesk.AutoCAD.ApplicationServices.Application;

namespace AutoGAD
{
    /// <summary>
    /// AUTOGADSET dialog, everything in one place: provider, its API key (tested against the API, stored encrypted),
    /// model, base URL, model price, effort, max output tokens, refusal fallback, auto-approve, usage statistics,
    /// local MCP server. Keys are kept per provider, so switching the provider later is just a setting.
    /// </summary>
    public class SettingsForm : Form
    {
        private const string AnthropicConsole = "https://console.anthropic.com/settings/keys";
        private const string OpenAiConsole = "https://platform.openai.com/api-keys";
        private const string OpenRouterConsole = "https://openrouter.ai/keys";

        private readonly ComboBox _provider;
        private readonly TextBox _key;
        private readonly CheckBox _showKey;
        private readonly Button _testKey, _removeKey;
        private readonly Label _keyStatus, _keyMsg;
        private readonly LinkLabel _keyLink;
        private readonly ComboBox _model;
        private readonly ComboBox _baseUrl;
        private readonly Label _baseUrlLabel;
        private readonly Label _priceLabel;
        private readonly TextBox _priceIn, _priceOut, _priceCached;
        private readonly Label[] _priceUnits;
        private readonly ComboBox _effort;
        private readonly Label _effortHint;
        private readonly NumericUpDown _maxTokens;
        private readonly CheckBox _fallbacks;
        private readonly CheckBox _auto;
        private readonly CheckBox _telemetry;
        private readonly CheckBox _mcp;
        private readonly CheckBox _visualEditing;
        private readonly Button _ok, _cancel;

        private Config _cfg;
        private string _anthropicModel, _openAiModel;   // remembered per provider while the user switches
        private string _anthropicKey = "", _openAiKey = "";   // keys typed in this dialog ("" = keep the stored one)
        private bool _switching;
        private readonly Dictionary<string, Config.ModelPrice> _prices;   // working copy of cfg.OpenAiPrices
        private string _pricedModel;                                       // model id the price boxes currently show
        private bool _priceDirty;                                          // the user typed in a price box since it was loaded

        /// <summary>Show the dialog; returns true when settings were saved.</summary>
        public static bool Prompt()
        {
            using (var f = new SettingsForm(Config.Load()))
            {
                DialogResult r;
                try { r = AcApp.ShowModalDialog(f); }
                catch { r = f.ShowDialog(); }
                if (r != DialogResult.OK) return false;
                McpServer.Apply(Config.Load());
                return true;
            }
        }

        private bool OpenAiSelected => _provider.SelectedIndex == 1;
        private string SelectedProvider => OpenAiSelected ? Config.ProviderOpenAi : Config.ProviderAnthropic;

        public SettingsForm(Config cfg)
        {
            _cfg = cfg;
            _anthropicModel = cfg.AnthropicModel;
            _openAiModel = cfg.OpenAiModel;
            _prices = new Dictionary<string, Config.ModelPrice>(cfg.OpenAiPrices, StringComparer.OrdinalIgnoreCase);

            Text = "AutoGAD — Settings";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = MinimizeBox = false;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(520, 594);
            BackColor = Color.FromArgb(37, 37, 38);
            ForeColor = Color.Gainsboro;
            Font = new Font("Segoe UI", 9f);

            int y = 16;
            Label L(string t) => new Label { Text = t, Location = new Point(14, y + 3), Size = new Size(130, 20), ForeColor = Color.Gainsboro };
            ComboBox Combo(int width, bool editable) => new ComboBox
            {
                Location = new Point(150, y), Size = new Size(width, 24),
                DropDownStyle = editable ? ComboBoxStyle.DropDown : ComboBoxStyle.DropDownList,
                BackColor = Color.FromArgb(45, 45, 48), ForeColor = Color.White, FlatStyle = FlatStyle.Flat
            };
            Button Btn(string text, int x, int w, int yy, Color back) => new Button
            {
                Text = text, Location = new Point(x, yy), Size = new Size(w, 24), FlatStyle = FlatStyle.Flat,
                BackColor = back, ForeColor = Color.White
            };

            var lProvider = L("Provider");
            _provider = Combo(356, false);
            _provider.Items.AddRange(new object[] { "Anthropic (Claude)", "OpenAI-compatible (OpenAI, OpenRouter, DeepSeek, local, …)" });
            _provider.SelectedIndex = cfg.IsOpenAi ? 1 : 0;
            _provider.SelectedIndexChanged += (s, e) => OnProviderChanged();
            y += 34;

            // API key of the provider shown above: tested with the Test button, saved encrypted with the dialog
            var lKey = L("API key");
            _key = new TextBox
            {
                Location = new Point(150, y), Size = new Size(226, 24), UseSystemPasswordChar = true,
                BackColor = Color.FromArgb(45, 45, 48), ForeColor = Color.White, BorderStyle = BorderStyle.FixedSingle
            };
            _key.TextChanged += (s, e) => { if (!_switching) _keyMsg.Text = ""; };
            _showKey = new CheckBox
            {
                Text = "Show", Location = new Point(382, y + 1), Size = new Size(56, 22),
                ForeColor = Color.Gainsboro, FlatStyle = FlatStyle.Flat
            };
            _showKey.CheckedChanged += (s, e) => _key.UseSystemPasswordChar = !_showKey.Checked;
            _testKey = Btn("Test", 444, 62, y, Color.FromArgb(60, 60, 63));
            _testKey.Click += OnTestKey;
            new ToolTip { AutoPopDelay = 30000 }.SetToolTip(_testKey, "Check provider, API root and advertised model support without generating a response");
            y += 26;
            _keyStatus = new Label { Location = new Point(150, y), Size = new Size(356, 18), ForeColor = Color.Silver };
            y += 20;
            _keyLink = new LinkLabel
            {
                Location = new Point(150, y), Size = new Size(356, 18),
                LinkColor = Color.FromArgb(80, 170, 240), ActiveLinkColor = Color.White, BackColor = Color.FromArgb(37, 37, 38)
            };
            _keyLink.LinkClicked += (s, e) => Open((string)e.Link.LinkData);
            y += 20;
            _keyMsg = new Label { Location = new Point(150, y), Size = new Size(356, 34), ForeColor = Color.Silver };
            y += 38;

            var lModel = L("Model");
            _model = Combo(356, true);
            y += 34;

            _baseUrlLabel = L("Base URL");
            _baseUrl = Combo(356, true);
            _baseUrl.Items.AddRange(Config.KnownBaseUrls);
            _baseUrl.Text = cfg.OpenAiBaseUrl;
            // The URL only applies to OpenAI-compatible servers, so touching it (typing or picking) selects that provider.
            _baseUrl.TextUpdate += (s, e) => _provider.SelectedIndex = 1;
            _baseUrl.SelectionChangeCommitted += (s, e) => _provider.SelectedIndex = 1;
            y += 34;

            // Price of the model in the Model box, USD per 1M tokens, for models the built-in table does not know
            // (OpenAI-compatible only; OpenRouter reports the real cost itself and wins over this).
            _priceLabel = L("Price, $ per 1M tokens");
            TextBox PriceBox(int x) => new TextBox
            {
                Location = new Point(x, y), Size = new Size(58, 24), TextAlign = HorizontalAlignment.Right,
                BackColor = Color.FromArgb(45, 45, 48), ForeColor = Color.White, BorderStyle = BorderStyle.FixedSingle
            };
            Label Unit(int x, int w, string t) => new Label { Text = t, Location = new Point(x, y + 3), Size = new Size(w, 20), ForeColor = Color.Silver };
            _priceUnits = new[] { Unit(150, 22, "in"), Unit(238, 28, "out"), Unit(334, 52, "cached") };
            _priceIn = PriceBox(174); _priceOut = PriceBox(268); _priceCached = PriceBox(388);
            foreach (var b in new[] { _priceIn, _priceOut, _priceCached }) b.TextChanged += (s, e) => _priceDirty = true;
            new ToolTip { AutoPopDelay = 30000 }.SetToolTip(_priceLabel,
                "List price of the model typed above, in US dollars per million tokens: input, output and cached input\n" +
                "(prompt-cache hits; leave empty to charge them as input). Used only to show the money spent under each\n" +
                "answer. Known OpenAI and Anthropic models need no entry; OpenRouter reports the real cost itself.");
            _model.TextChanged += (s, e) => { if (!_switching) ShowPriceFor(_model.Text); };
            y += 34;

            var lEffort = L("Effort");
            _effort = Combo(140, false);
            _effort.Items.AddRange(Config.Efforts);
            _effort.SelectedItem = cfg.Effort;
            _effortHint = new Label { Location = new Point(296, y + 3), Size = new Size(210, 20), ForeColor = Color.Silver, AutoEllipsis = true };
            y += 34;

            var lTokens = L("Max output tokens");
            _maxTokens = new NumericUpDown
            {
                Location = new Point(150, y), Size = new Size(140, 24),
                Minimum = 1024, Maximum = 128000, Increment = 1024,
                BackColor = Color.FromArgb(45, 45, 48), ForeColor = Color.White, BorderStyle = BorderStyle.FixedSingle,
                ThousandsSeparator = true
            };
            _maxTokens.Value = Math.Max(_maxTokens.Minimum, Math.Min(_maxTokens.Maximum, cfg.MaxTokens));
            y += 40;

            CheckBox Check(string text, bool on) => new CheckBox
            {
                Text = text, Location = new Point(14, y), Size = new Size(492, 22),
                Checked = on, ForeColor = Color.Gainsboro, FlatStyle = FlatStyle.Flat
            };
            _fallbacks = Check("Server-side refusal fallback to another model (Anthropic only)", cfg.Fallbacks);
            y += 28;
            _auto = Check("Auto-approve edits (no confirmation dialogs for write tools)", cfg.AutoApprove);
            y += 28;
            _telemetry = Check("Collect anonymous usage data", cfg.Telemetry);
            new ToolTip { AutoPopDelay = 30000 }.SetToolTip(_telemetry,
                "Sends token usage, latencies, tool timings, UI hangs and error classes keyed by a random install id,\n" +
                "plus which features are used (counts only). Never prompts, answers, file or layer names,\n" +
                "drawing contents or the API key.");
            y += 28;
            _mcp = Check("Local MCP server (http://127.0.0.1:" + cfg.McpPort + McpServer.Endpoint + ")", cfg.Mcp);
            new ToolTip { AutoPopDelay = 30000 }.SetToolTip(_mcp,
                "Lets MCP clients on this PC use AutoGAD tools on the active drawing.\n" +
                "Use the displayed URL and the mcpToken from config.json as the bearer token.\n" +
                "Edits require confirmation unless auto-approve is on.");
            y += 28;
            _visualEditing = Check("Visual editing — show MCP queries and edits one object at a time", cfg.VisualEditing);
            new ToolTip { AutoPopDelay = 30000 }.SetToolTip(_visualEditing,
                "Ask agents to use quick individual steps. Follow the pointer as AutoGAD inspects, draws or edits each object.\n" +
                "Each edit commits separately. Layer changes still affect the whole layer at once.");
            y += 30;

            var path = new Label
            {
                Text = "Config file: " + Config.FilePath + "\r\nKeys are stored there encrypted for this Windows user (one per provider); " +
                       "ANTHROPIC_API_KEY / OPENAI_API_KEY from the environment are used when nothing is stored.",
                Location = new Point(14, y), Size = new Size(492, 54), ForeColor = Color.Silver
            };
            y += 60;

            _removeKey = Btn("Remove stored key", 14, 130, y, Color.FromArgb(60, 60, 63));
            _removeKey.Size = new Size(130, 30);
            _removeKey.Click += OnRemoveKey;
            new ToolTip { AutoPopDelay = 30000 }.SetToolTip(_removeKey, "Delete the stored key of the selected provider from config.json");
            _ok = Btn("Save", 336, 84, y, Color.FromArgb(0, 122, 204));
            _ok.Size = new Size(84, 30);
            _ok.Click += OnOk;
            _cancel = Btn("Cancel", 426, 80, y, Color.FromArgb(60, 60, 63));
            _cancel.Size = new Size(80, 30);
            _cancel.DialogResult = DialogResult.Cancel;

            Controls.AddRange(new Control[] { lProvider, _provider, lKey, _key, _showKey, _testKey, _keyStatus, _keyLink, _keyMsg,
                                              lModel, _model, _baseUrlLabel, _baseUrl,
                                              _priceLabel, _priceUnits[0], _priceIn, _priceUnits[1], _priceOut, _priceUnits[2], _priceCached,
                                              lEffort, _effort, _effortHint, lTokens, _maxTokens, _fallbacks, _auto, _telemetry,
                                              _mcp, _visualEditing, path, _removeKey, _ok, _cancel });
            AcceptButton = _ok;
            CancelButton = _cancel;

            OnProviderChanged();
            Dpi.Apply(this);
        }

        private static void Open(string url)
        {
            try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true }); } catch { }
        }

        private void OnProviderChanged()
        {
            if (_switching) return;
            _switching = true;
            try
            {
                bool openai = OpenAiSelected;
                // remember the model and key typed for the provider we are leaving
                if (_model.Items.Count > 0)
                {
                    if (_model.Tag as string == Config.ProviderOpenAi) { _openAiModel = _model.Text.Trim(); _openAiKey = Config.CleanKey(_key.Text); }
                    else if (_model.Tag as string == Config.ProviderAnthropic) { _anthropicModel = _model.Text.Trim(); _anthropicKey = Config.CleanKey(_key.Text); }
                }
                _model.Items.Clear();
                _model.Items.AddRange(openai ? Config.KnownOpenAiModels : Config.KnownModels);
                _model.Text = openai ? _openAiModel : _anthropicModel;
                _model.Tag = openai ? Config.ProviderOpenAi : Config.ProviderAnthropic;

                _key.Text = openai ? _openAiKey : _anthropicKey;
                _key.PlaceholderText = openai ? "sk-… (the key of the service behind the base URL)" : "sk-ant-…";
                _keyMsg.Text = "";
                _keyLink.Links.Clear();
                if (openai)
                {
                    _keyLink.Text = "Get a key at platform.openai.com · openrouter.ai · or the service behind the base URL";
                    _keyLink.Links.Add(13, 20, OpenAiConsole);
                    _keyLink.Links.Add(36, 13, OpenRouterConsole);
                }
                else
                {
                    _keyLink.Text = "Get a key at console.anthropic.com";
                    _keyLink.Links.Add(13, 21, AnthropicConsole);
                }
                RefreshKeyStatus();

                // prices are kept per OpenAI-compatible model id; under Anthropic the row is greyed out and empty
                _priceLabel.ForeColor = openai ? Color.Gainsboro : Color.Gray;
                foreach (var u in _priceUnits) u.ForeColor = openai ? Color.Silver : Color.Gray;
                foreach (var b in new[] { _priceIn, _priceOut, _priceCached }) b.Enabled = openai;
                ShowPriceFor(openai ? _model.Text : null);

                // stays editable under Anthropic: editing it switches the provider (see the constructor)
                _baseUrlLabel.ForeColor = openai ? Color.Gainsboro : Color.Gray;
                _baseUrl.ForeColor = openai ? Color.White : Color.Gray;
                _fallbacks.Enabled = !openai;
                _effortHint.Text = openai ? "sent as reasoning_effort (low / medium / high)" : "low = fast … max = deepest";
            }
            finally { _switching = false; }
        }

        /// <summary>Describe what is stored for the selected provider, without revealing the key.</summary>
        private void RefreshKeyStatus()
        {
            bool openai = OpenAiSelected;
            string key = openai ? _cfg.OpenAiKey : _cfg.AnthropicKey;
            string src = openai ? _cfg.OpenAiKeySource : _cfg.AnthropicKeySource;
            bool stored = !string.IsNullOrEmpty(key) && src == "config";
            if (stored)
            {
                _keyStatus.Text = "Key: saved (encrypted). Paste a new one above to replace it.";
                _keyStatus.ForeColor = Color.FromArgb(140, 200, 140);
            }
            else if (!string.IsNullOrEmpty(key) && src == "env")
            {
                _keyStatus.Text = "Key: from " + (openai ? "OPENAI_API_KEY" : "ANTHROPIC_API_KEY") + " in the environment. A key saved here takes priority.";
                _keyStatus.ForeColor = Color.FromArgb(220, 200, 120);
            }
            else
            {
                _keyStatus.Text = "No key for this provider yet — paste it above and Save.";
                _keyStatus.ForeColor = Color.FromArgb(230, 160, 90);
            }
            _removeKey.Enabled = stored;
        }

        /// <summary>The key the dialog would use for the selected provider: typed here, else the stored / environment one.</summary>
        private string EffectiveKey()
        {
            string typed = Config.CleanKey(_key.Text);
            if (typed.Length > 0) return typed;
            return (OpenAiSelected ? _cfg.OpenAiKey : _cfg.AnthropicKey) ?? "";
        }

        private bool ConfirmDestination(string root, string typed)
        {
            if (typed.Length > 0 || root == Config.NormalizeBaseUrl(_cfg.OpenAiBaseUrl) || string.IsNullOrEmpty(_cfg.OpenAiKey)) return true;
            return MessageBox.Show(this, "Send the stored API key to the changed endpoint?\\r\\n" + root,
                "API settings", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) == DialogResult.Yes;
        }

        private async void OnTestKey(object sender, EventArgs e)
        {
            string key = EffectiveKey();
            string root = Config.NormalizeBaseUrl(_baseUrl.Text);
            if (key.Length == 0) { Msg("Enter a key first.", false); return; }
            if (OpenAiSelected && LlmClient.EndpointProblem(root) is string issue) { Msg(issue, false); return; }
            if (OpenAiSelected && !ConfirmDestination(root, Config.CleanKey(_key.Text))) return;
            string model = _model.Text.Trim();
            if (model.Length == 0) model = OpenAiSelected ? Config.DefaultOpenAiModel : Config.DefaultModel;
            string error = await Validate(SelectedProvider, key, root, model);
            if (!IsDisposed && error != null) MessageBox.Show(this, error, "Model check", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }

        private async System.Threading.Tasks.Task<string> Validate(string provider, string key, string root, string model)
        {
            Enabled = false;
            Msg("Checking the provider and model…", true);
            string error;
            try { error = await LlmClient.ValidateKeyAsync(provider, key, root, model); }
            catch (OperationCanceledException) { error = "Model lookup timed out. Check the API root and network."; }
            catch (Exception ex) { error = "Model lookup failed (" + ex.GetType().Name + "). Check the API root and network."; }
            finally { if (!IsDisposed) Enabled = true; }
            if (!IsDisposed) Msg(error ?? "Model listed. Generation access and credit still depend on the provider.", error == null);
            return error;
        }

        private void Msg(string text, bool ok)
        {
            _keyMsg.ForeColor = ok ? Color.Silver : Color.Salmon;
            _keyMsg.Text = text;
        }

        private void OnRemoveKey(object sender, EventArgs e)
        {
            string provider = SelectedProvider;
            if (MessageBox.Show(this, "Delete the saved " + (OpenAiSelected ? "OpenAI-compatible" : "Anthropic") + " API key from " + Config.FilePath + "?",
                    "AutoGAD", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
                return;
            try { Config.ClearApiKey(provider); }
            catch (Exception ex) { Msg("Could not remove the key: " + ex.Message, false); return; }
            _cfg = Config.Load();
            if (OpenAiSelected) _openAiKey = ""; else _anthropicKey = "";
            _key.Text = "";
            Msg("Stored key removed.", true);
            RefreshKeyStatus();
        }

        /// <summary>Store what the price boxes show (if the user edited them) under the model they were shown for.</summary>
        private void CommitPrice()
        {
            if (!_priceDirty || string.IsNullOrWhiteSpace(_pricedModel)) return;
            _priceDirty = false;
            var p = new Config.ModelPrice { In = ParsePrice(_priceIn.Text), Out = ParsePrice(_priceOut.Text), Cached = ParsePrice(_priceCached.Text) };
            if (p.In > 0 || p.Out > 0) _prices[_pricedModel.Trim()] = p;
            else _prices.Remove(_pricedModel.Trim());
        }

        /// <summary>Commit the previous model's price, then load the boxes for the given model id (null = clear).</summary>
        private void ShowPriceFor(string model)
        {
            CommitPrice();
            _pricedModel = model;
            Config.ModelPrice p = null;
            if (!string.IsNullOrWhiteSpace(model))
            {
                _prices.TryGetValue(model.Trim(), out p);
                if (p == null)
                {
                    int slash = model.IndexOf('/');   // "vendor/model" entered after the price was saved without the vendor
                    if (slash >= 0) _prices.TryGetValue(model.Substring(slash + 1).Trim(), out p);
                }
            }
            _priceIn.Text = FormatPrice(p?.In ?? 0);
            _priceOut.Text = FormatPrice(p?.Out ?? 0);
            _priceCached.Text = FormatPrice(p?.Cached ?? 0);
            _priceDirty = false;
        }

        private static double ParsePrice(string t)
        {
            t = (t ?? "").Trim().Replace(',', '.').TrimStart('$');
            return double.TryParse(t, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double v) && v > 0 ? v : 0;
        }

        private static string FormatPrice(double v) => v > 0 ? v.ToString("0.####", System.Globalization.CultureInfo.InvariantCulture) : "";

        private async void OnOk(object sender, EventArgs e)
        {
            bool openai = OpenAiSelected;
            string model = _model.Text.Trim();
            if (openai) CommitPrice();
            if (model.Length == 0) model = openai ? Config.DefaultOpenAiModel : Config.DefaultModel;
            if (openai) { _openAiModel = model; _openAiKey = Config.CleanKey(_key.Text); }
            else { _anthropicModel = model; _anthropicKey = Config.CleanKey(_key.Text); }
            if (string.IsNullOrWhiteSpace(_anthropicModel)) _anthropicModel = Config.DefaultModel;
            if (string.IsNullOrWhiteSpace(_openAiModel)) _openAiModel = Config.DefaultOpenAiModel;

            string baseUrl = Config.NormalizeBaseUrl(_baseUrl.Text);
            if (openai && LlmClient.EndpointProblem(baseUrl) is string issue)
            {
                MessageBox.Show(this, issue, "API settings", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            if (baseUrl.Length == 0) baseUrl = Config.DefaultOpenAiBaseUrl;

            // A custom base URL plus a key that is not Anthropic's: the user means the OpenAI-compatible server.
            if (!openai && Config.IsCustomBaseUrl(baseUrl) && _anthropicKey.Length > 0 && !Config.LooksLikeAnthropicKey(_anthropicKey))
            {
                MessageBox.Show(this, "This looks like an OpenAI-compatible configuration. Select that provider and enter its key and model.",
                    "API settings", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            string provider = openai ? Config.ProviderOpenAi : Config.ProviderAnthropic;

            if (_anthropicKey.Length > 0 && !Config.LooksLikeAnthropicKey(_anthropicKey) &&
                MessageBox.Show(this, "The Anthropic key doesn't look like one (sk-ant-…). Save it anyway?", "AutoGAD",
                    MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
                return;

            // the key that will be used right away: check it before saving
            string activeTyped = openai ? _openAiKey : _anthropicKey;
            string activeKey = activeTyped.Length > 0 ? activeTyped : (openai ? _cfg.OpenAiKey : _cfg.AnthropicKey);
            bool changed = activeTyped.Length > 0 || provider != _cfg.Provider || model != _cfg.Model
                           || (openai && baseUrl != Config.NormalizeBaseUrl(_cfg.OpenAiBaseUrl));
            if (changed && !string.IsNullOrEmpty(activeKey))
            {
                if (openai && !ConfirmDestination(baseUrl, activeTyped)) return;
                string error = await Validate(provider, activeKey, baseUrl, model);
                if (IsDisposed) return;
                if (error != null && MessageBox.Show(this, error + "\r\n\r\nSave these unverified settings anyway?", "API settings",
                        MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
                    return;
            }

            try
            {
                if (_anthropicKey.Length > 0) Config.SaveApiKey(_anthropicKey, Config.ProviderAnthropic, keepProvider: true);
                if (_openAiKey.Length > 0) Config.SaveApiKey(_openAiKey, Config.ProviderOpenAi, baseUrl, keepProvider: true);
                Config.SaveSettings(provider: provider,
                                    model: _anthropicModel,
                                    openAiModel: _openAiModel,
                                    openAiBaseUrl: baseUrl,
                                    effort: (string)_effort.SelectedItem ?? Config.DefaultEffort,
                                    maxTokens: (int)_maxTokens.Value,
                                    fallbacks: _fallbacks.Checked,
                                    autoApprove: _auto.Checked,
                                    telemetry: _telemetry.Checked,
                                    mcp: _mcp.Checked,
                                    visualEditing: _visualEditing.Checked,
                                    openAiPrices: _prices);
                Telemetry.Apply(_telemetry.Checked);
                Telemetry.Feature("settings", new Dictionary<string, object>
                {
                    ["provider"] = provider,
                    ["telemetry"] = _telemetry.Checked,
                    ["effort"] = (string)_effort.SelectedItem ?? Config.DefaultEffort,
                    ["auto_approve"] = _auto.Checked,
                    ["mcp"] = _mcp.Checked,
                    ["key_entered"] = _anthropicKey.Length > 0 || _openAiKey.Length > 0
                });
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "Could not save settings: " + ex.Message, "AutoGAD",
                    MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }
            var saved = Config.Load();
            if (!saved.HasApiKey)
                MessageBox.Show(this, "Settings saved, but there is no " + saved.ProviderLabel + " API key yet — AutoGAD cannot answer until you enter one here.",
                    "AutoGAD", MessageBoxButtons.OK, MessageBoxIcon.Information);
            DialogResult = DialogResult.OK;
            Close();
        }
    }
}
