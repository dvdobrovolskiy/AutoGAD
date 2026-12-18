// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2026 Dmitriy Dobrovolskiy dima@dobrovolskiy.com

using System;

using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.EditorInput;
using Autodesk.AutoCAD.Runtime;
using Autodesk.AutoCAD.Windows;

using AcApp = Autodesk.AutoCAD.ApplicationServices.Application;

[assembly: ExtensionApplication(typeof(AutoGAD.AutoGadApp))]
[assembly: CommandClass(typeof(AutoGAD.AutoGadApp))]

namespace AutoGAD
{
    /// <summary>
    /// Entry point. On load: creates the AutoGAD ribbon tab + pull-down menu and prepares the config
    /// folder. Commands: AUTOGAD (chat), AUTOGADTRACE (image → lines), AUTOGADSET (settings incl. the API key;
    /// AUTOGADKEY opens the same dialog), AUTOGADMEM,
    /// AUTOGADMEMCLEAR, AUTOGADRESET, AUTOGADVER, AUTOGADCFG, AUTOGADMCP (Claude Code registration).
    /// </summary>
    public class AutoGadApp : IExtensionApplication
    {
        private static PaletteSet _ps;
        private static ChatControl _chat;
        private static readonly Guid PaletteId = new Guid("B6E9F1A2-7C44-4E0B-9A1D-A07A60000001");

        public void Initialize()
        {
            // The ribbon and the editor are not ready inside Initialize(); finish on the first idle tick.
            AcApp.Idle += OnFirstIdle;
        }

        public void Terminate()
        {
            McpServer.Stop();
            Telemetry.EndSession();
        }

        private static void OnFirstIdle(object sender, EventArgs e)
        {
            AcApp.Idle -= OnFirstIdle;
            Config cfg = null;
            try { cfg = Config.Load(); } catch { }  // creates %APPDATA%\AutoGAD + memory/history, migrates an installer-provided key
            RibbonUi.Install();
            RibbonUi.AddPulldownMenu();
            Telemetry.StartSession();               // anonymous usage statistics (opt-out in Settings)
            Editor()?.WriteMessage("\nAutoGAD " + Config.Version + " loaded. Ribbon tab: AutoGAD · command: AUTOGAD\n");
            if (Telemetry.RecoveryNotice != null) Editor()?.WriteMessage("\nAutoGAD recovery: " + Telemetry.RecoveryNotice + "\n");
            try { McpServer.Init(); McpServer.Apply(cfg); } catch { }   // local MCP server for Claude Code, if enabled
        }

        /// <summary>The memory stores the chat agent holds for this drawing, or fresh ones when no chat has run yet.</summary>
        internal static (Memory user, Memory drawing) MemoriesFor(Document doc)
        {
            var agent = _chat?.AgentOrNull;
            if (agent != null && doc != null) return agent.Memories(doc);
            return (Memory.LoadUser(), doc?.Database != null ? Memory.LoadDrawing(doc.Database, doc.Name) : null);
        }

        private static Editor Editor() => AcApp.DocumentManager.MdiActiveDocument?.Editor;

        private static ChatControl Chat
        {
            get
            {
                if (_ps == null)
                {
                    _ps = new PaletteSet("AutoGAD", PaletteId)
                    {
                        Style = PaletteSetStyles.ShowCloseButton | PaletteSetStyles.ShowAutoHideButton,
                        MinimumSize = new System.Drawing.Size(340, 460)
                    };
                    _chat = new ChatControl();
                    _ps.Add("Chat", _chat);
                }
                return _chat;
            }
        }

        [CommandMethod("AUTOGAD")]
        public void ShowPalette()
        {
            var chat = Chat;
            _ps.Visible = true;
            chat.OnDocumentChanged();
        }

        /// <summary>Open the chat palette and send a prompt, optionally with images (Trace dialog).</summary>
        public static void AskAi(string prompt, System.Collections.Generic.IList<Attachment> images = null)
        {
            var chat = Chat;
            _ps.Visible = true;
            chat.OnDocumentChanged();
            chat.Submit(prompt, images);
        }

        /// <summary>Image → polylines (local tracer with preview), or send the image to the AI to be redrawn.</summary>
        [CommandMethod("AUTOGADTRACE")]
        public void Trace() => TraceForm.Open();

        /// <summary>Kept for old habits and docs: the API key now lives in the Settings dialog (AUTOGADSET).</summary>
        [CommandMethod("AUTOGADKEY")]
        public void SetApiKey()
        {
            Editor()?.WriteMessage("\nAutoGAD: the API key is set in Settings (AUTOGADSET) - opening it.");
            Settings();
        }

        /// <summary>Model, effort, max tokens, refusal fallback, auto-approve.</summary>
        [CommandMethod("AUTOGADSET")]
        public void Settings()
        {
            var ed = Editor();
            if (!SettingsForm.Prompt()) { ed?.WriteMessage("\nAutoGAD: settings unchanged."); return; }
            _chat?.ReloadSettings();
            var cfg = Config.Load();
            ed?.WriteMessage("\nAutoGAD: " + cfg.ProviderLabel + " · " + cfg.Model + " · effort " + cfg.Effort + " · max " + cfg.MaxTokens +
                             " tokens · fallback " + (cfg.Fallbacks ? "on" : "off") + " · auto-approve " + (cfg.AutoApprove ? "on" : "off") +
                             " · MCP server " + (cfg.Mcp ? "on" : "off") +
                             " · visual editing " + (cfg.VisualEditing ? "on" : "off") + ".");
            if (cfg.Mcp && !McpServer.Running)
                ed?.WriteMessage("\nAutoGAD: the MCP server did not start: " + McpServer.LastError);
        }

        /// <summary>Status of the local MCP server and the one-line command that registers it in Claude Code (also copied to the clipboard).</summary>
        [CommandMethod("AUTOGADMCP")]
        public void McpInfo()
        {
            var ed = Editor();
            var cfg = Config.Load();
            string cmd = McpServer.RegisterCommand(cfg);
            string state = McpServer.Running ? "running on http://127.0.0.1:" + McpServer.Port + McpServer.Endpoint
                         : cfg.Mcp ? "enabled but NOT running: " + (McpServer.LastError ?? "unknown error")
                         : "off - enable it in Settings (AUTOGADSET)";
            bool copied = false;
            try { System.Windows.Forms.Clipboard.SetText(cmd); copied = true; } catch { }
            ed?.WriteMessage("\nAutoGAD MCP server: " + state +
                             "\n  Register once in a terminal" + (copied ? " (copied to the clipboard)" : "") + ":" +
                             "\n  " + cmd +
                             "\n  Then in Claude Code: /mcp shows 'autogad' connected; its tools work on the active drawing." +
                             "\n  Remove with: claude mcp remove autogad\n");
            Telemetry.Feature("mcp_info", new System.Collections.Generic.Dictionary<string, object> { ["running"] = McpServer.Running });
        }

        /// <summary>Show and edit what the agent has remembered about this drawing and this user.</summary>
        [CommandMethod("AUTOGADMEM")]
        public void ShowMemory()
        {
            var doc = AcApp.DocumentManager.MdiActiveDocument;
            var (user, drawing) = MemoriesFor(doc);
            bool changed = MemoryForm.Prompt(user, drawing, _chat != null ? (Action)_chat.ClearHistory : null);
            if (changed && doc != null) _chat?.AgentOrNull?.Reset(doc);   // next turn rebuilds the system prompt from the edited stores
        }

        /// <summary>Erase remembered notes from the command line, after asking which store.</summary>
        [CommandMethod("AUTOGADMEMCLEAR")]
        public void ClearMemory()
        {
            var doc = AcApp.DocumentManager.MdiActiveDocument;
            var ed = doc?.Editor;
            if (ed == null) return;

            var opts = new PromptKeywordOptions("\nClear which memory?");
            opts.Keywords.Add("Drawing");
            opts.Keywords.Add("User");
            opts.Keywords.Add("Both");
            opts.Keywords.Add("Cancel");
            opts.Keywords.Default = "Cancel";
            opts.AllowNone = true;

            PromptResult res = ed.GetKeywords(opts);
            if (res.Status != PromptStatus.OK) return;

            bool clearDrawing = res.StringResult == "Drawing" || res.StringResult == "Both";
            bool clearUser = res.StringResult == "User" || res.StringResult == "Both";
            if (!clearDrawing && !clearUser) { ed.WriteMessage("\nCancelled."); return; }

            if (clearDrawing && doc.Database != null)
            {
                var m = Memory.LoadDrawing(doc.Database, doc.Name);
                int n = m.Entries.Count;
                m.Clear();
                ed.WriteMessage("\nCleared " + n + " note(s) for this drawing.");
            }
            if (clearUser)
            {
                var m = Memory.LoadUser();
                int n = m.Entries.Count;
                m.Clear();
                ed.WriteMessage("\nCleared " + n + " note(s) for this user.");
            }

            _chat?.AgentOrNull?.Reset(doc);   // drop the in-memory copy so the next question reloads
        }

        /// <summary>Forget the current chat and re-read the drawing on the next question.</summary>
        [CommandMethod("AUTOGADRESET")]
        public void ResetConversation()
        {
            var chat = Chat;
            _ps.Visible = true;
            chat.ResetConversation();
        }

        /// <summary>Print version, load path and key status — the first thing to ask for in a support report.</summary>
        [CommandMethod("AUTOGADVER")]
        public void Version()
        {
            var ed = Editor();
            var asm = System.Reflection.Assembly.GetExecutingAssembly();
            string location = string.IsNullOrEmpty(asm.Location) ? "(in memory)" : asm.Location;

            string key, settings;
            try
            {
                var cfg = Config.Load();
                key = !cfg.HasApiKey ? "not set"
                    : cfg.ApiKeySource == "env" ? "set (" + cfg.EnvVarName + ")"
                    : "set (encrypted in config.json)";
                settings = cfg.ProviderLabel + " · " + cfg.Model + " · effort " + cfg.Effort + " · max " + cfg.MaxTokens + " tokens" +
                           (cfg.AutoApprove ? " · auto-approve" : "") + " · usage statistics " + (cfg.Telemetry ? "on" : "off");
            }
            catch (System.Exception ex) { key = "unreadable: " + ex.Message; settings = "?"; }   // Autodesk.AutoCAD.Runtime also defines Exception

            string text = "\nAutoGAD " + Config.Version +
                          "\n  loaded from: " + location +
                          "\n  config:      " + Config.FilePath +
                          "\n  API key:     " + key +
                          "\n  settings:    " + settings;

            if (ed != null) ed.WriteMessage(text);
            else Console.WriteLine(text);   // core console / no active document
        }

        /// <summary>Open config.json in Notepad. The key is encrypted — AUTOGADSET edits it and the rest.</summary>
        [CommandMethod("AUTOGADCFG")]
        public void OpenConfig()
        {
            Config.Load();   // makes sure the file exists
            Editor()?.WriteMessage("\nAutoGAD config: " + Config.FilePath +
                                   "\nThe apiKeyEnc value is encrypted — change the key in Settings (AUTOGADSET).");
            try { System.Diagnostics.Process.Start("notepad.exe", Config.FilePath); } catch { }
        }
    }
}
