# AutoGAD — Use your AI agent to design in AutoCAD

Work on a drawing the way you work on a codebase with an AI agent. Open your project folder in the Codex desktop app, Claude Code in Claude Desktop, or a terminal agent. Connect it to AutoCAD through AutoGAD’s local MCP server. The agent can then read your project files, inspect the live DWG, make changes you approve, and check its work in the drawing.

## Eight agents draw a villa in AutoCAD

<a href="https://github.com/dvdobrovolskiy/AutoGAD/releases/download/v1.0.32/AutoGAD-Lebanon-02-8-agents.mp4">
  <picture>
    <source media="(prefers-reduced-motion: reduce)" srcset="docs/demo/lebanon-02-still.webp">
    <img src="docs/demo/lebanon-02.webp" width="960" alt="Eight colored agent pointers draw the Lebanon 02 villa floor plan, add furniture and plant the garden in AutoCAD.">
  </picture>
</a>

Each colored pointer follows one of eight scripted MCP sessions editing the same DWG in real time. [Download the 37-second video (MP4, 1080p, 60 fps)](https://github.com/dvdobrovolskiy/AutoGAD/releases/download/v1.0.32/AutoGAD-Lebanon-02-8-agents.mp4)

## Try it with your agent

Once you’ve connected your agent, you can start in an empty project folder with a request like this.

> Use AutoGAD. Check that you can see AutoCAD, then draw a lighting plan for a two-bedroom flat. Save it here as a new DWG.

Give it the same materials you would give a colleague: a marked-up plan, a reference drawing, your standard blocks, and an example of a finished sheet. Then give it a design task in your own words.

> Open the two-bedroom apartment plan and the marked-up PDF. Use the lighting blocks and layers from our reference DWG. Draft the lighting plan, flag any locations where the markup is unclear, and give me a fixture schedule. Save the result as a new drawing so I can review it against the original.

Keep working in the same project folder. When you settle on a layer convention, a standard detail, or a review checklist, ask the agent to record it there. The next drawing can start with those decisions already in place.

To get started, install AutoGAD, open AutoCAD 2025 or 2026, and enable **Settings → Local MCP server**. The docked chat palette is also available for quick questions and edits inside AutoCAD. [Connect your agent](https://github.com/dvdobrovolskiy/AutoGAD#claude-code-and-other-mcp-clients) · [Watch the demos](https://dobrovolskiy.com/autogad)

**Other plugins in the GAD family**

[FreeGAD for FreeCAD](https://github.com/dvdobrovolskiy/FreeGAD) · [ArchiGAD for Archicad](https://github.com/dvdobrovolskiy/ArchiGAD) · [KiGAD for KiCad](https://github.com/dvdobrovolskiy/KiGAD) · [RevitGAD for Revit](https://github.com/dvdobrovolskiy/RevitGAD)

What AI can do inside AutoCAD:

- **See the drawing** — a compact snapshot (meta, units, extents, layers, layouts, entity counts,
  block inventory, schedule text) goes into every conversation; tools read the live details
  (`query_entities`, `get_block_inventory`, `get_layers`, `get_tables`, `get_context`); `zoom`
  changes the view without a confirmation.
- **Modify the drawing** — `run_command`, `set_layer_state`, `create_text`, `replace_text` (global
  find/replace in text, attributes, MLeaders and table cells), `set_text`, `set_custom_property`.
  Every write tool shows a confirmation dialog with the exact change; tick **Auto-approve** in the
  palette (or click *Allow all this session*) to skip the dialogs.
- **Draw from a description** — `draw` creates any batch of geometry in one confirmed step (lines,
  polylines, rectangles, circles, arcs, ellipses, splines, text, MText, hatches, aligned / linear /
  radial dimensions, leaders, block inserts), `define_block` makes reusable symbols, `modify` moves /
  copies / rotates / scales / mirrors / offsets / erases / re-layers by handle, `get_selection` reads
  what you picked. "Нарисуй план помещения 6×4 м с дверью 900 в левой стене и окном 1500 напротив,
  проставь размеры" - and it does.
- **Image → drawing** — attach a photo, scan or hand sketch (📎, Ctrl+V or drop it on the input). The
  AI *sees* it: a dimensioned sketch is redrawn exactly from the numbers; a photo or artwork is
  vectorised locally by `trace_image` (no tokens). Enter `AUTOGADTRACE` at the AutoCAD command
  line to use the same tracer with a live preview and no AI.
- **Tables, Excel and files** — there is no fixed "specification module": ask for any table
  (*спецификация оборудования и материалов*, ведомость, кабельный журнал, a list of blocks, calculation
  results) and the AI builds it from the live drawing, then puts it where you say - an **Excel / CSV
  file** (`export_table`), an **AutoCAD table** (`create_table`) or just the chat. It reads what you
  attach - **Excel, CSV, Word, PDF**, images - and works with the **tables and data links** already in
  the drawing. See *Tables, Excel and files* below.
- **Remember** — notes saved with `remember` come back in later sessions: per-user notes
  (standards, voltages, cable types, how you like answers) and per-drawing notes (project code,
  which layers/blocks mean what, decisions made). Drawings are keyed by their fingerprint GUID, so
  notes survive renames/moves. Nothing is written into the DWG.
- **Report cost** — every answer ends with a line like
  `3 calls · in 1,234 (+18,000 cached) · out 800 · ≈ $0.05 this turn, $0.21 this session`
  (`+18,000 cache-read, 2,000 cache-write` when the server reports writes). Cache counts are read
  whichever way the server reports them: `prompt_tokens_details.cached_tokens` (OpenAI, OpenRouter,
  Groq), `prompt_cache_hit_tokens` (DeepSeek) or `cache_read_input_tokens` (LiteLLM and other proxies).
  Against api.openai.com every request of a conversation carries the same `prompt_cache_key`, so the
  tool iterations of a turn land on the same cache.
  (list-price estimate from the token usage the API returns; OpenRouter reports the real charge,
  unknown models show `cost n/a`).

## Install

### Option A — installer (end users)

Run `AutoGADSetup.exe`. It installs per-user (no admin) to `%APPDATA%\AutoGAD\bin`, registers the
plugin for demand-loading in every AutoCAD 2025/2026+ profile of your Windows account, and optionally
asks which provider to use and for your API key. Close AutoCAD first (the installer checks). Then start AutoCAD: an
**AutoGAD** tab appears on the ribbon (and an *AutoGAD* pull-down when `MENUBAR` is 1); `AUTOGAD`
opens the chat palette.

Build the installer with **`make_installer.bat`** (needs a .NET SDK and
[Inno Setup 6](https://jrsoftware.org/isinfo.php)). Like FreeGAD's, it bumps the patch version in
`version.txt` on every build, stamps it into `AutoGAD.csproj` (so `AUTOGADVER` and the palette show
it) and `bundle\PackageContents.xml`, builds `AutoGAD.dll`, and writes `dist\AutoGADSetup.exe`.

Uninstalling (Apps and Features → *AutoGAD for AutoCAD*) removes the DLL and the registry entries but
keeps `%APPDATA%\AutoGAD\config.json`, `memory\` and `history\`, so a reinstall keeps your key and notes.

### Option B — per-machine MSI

`make.cmd` (WiX v5) still builds `dist\AutoGAD-<version>-x64.msi`, which installs the Autodesk
Autoloader bundle for **all users** under `%ProgramFiles%\Autodesk\ApplicationPlugins\AutoGAD.bundle`
(admin, silent install with `/qn` for GPO/SCCM). See *Signing* below. **Do not install both the
MSI and the per-user installer** — AutoCAD would load the assembly twice and fail on duplicate
commands; `AutoGADSetup.exe` and `install.ps1` warn when they find the bundle. Note the bundle
autoloader only works when the AutoCAD system variable `APPAUTOLOAD` is not `0` (see
*Troubleshooting*); the per-user installer's registry demand-load works regardless.

### Option C — script (developers)

Same layout and registry entries as the installer, plus a build:

```
pwsh -File install.ps1                    # build + install + prompt for the key (if none stored)
pwsh -File install.ps1 -SetKey            # change the stored key only
pwsh -File install.ps1 -ApiKey sk-ant-... # non-interactive
pwsh -File install.ps1 -NoBuild           # install the DLL already in bin\Release
pwsh -File install.ps1 -SkipKey           # install without touching the key
pwsh -File install.ps1 -Uninstall         # unregister and remove installed files
```

## The AutoGAD menu

The **AutoGAD** ribbon and pull-down menu share these commands. The chat palette also has
Settings, Memory and Reset buttons.

| Item | Command | Does |
|---|---|---|
| Chat | `AUTOGAD` | Show the dockable chat palette |
| Settings | `AUTOGADSET` | Model, base URL, model price, effort (`low`…`max`), max output tokens, refusal fallback, auto-approve, local MCP server, visual editing |
| Memory | `AUTOGADMEM` | What AutoGAD remembers about this drawing and about you; delete / clear; clear chat history |
| Reset | `AUTOGADRESET` | Forget the current chat and re-read the drawing on the next question |

The command line also offers `AUTOGADTRACE` (trace an image with a live preview),
`AUTOGADMCP` (show server status and copy the Claude Code registration command),
`AUTOGADMEMCLEAR` (erase drawing notes, user notes or both), `AUTOGADVER`
(version, load path, key status, settings — ask for this in bug reports), `AUTOGADCFG` (open
`config.json` in Notepad), `GADEXPORT` (full drawing → JSON dump).

## The chat palette

WhatsApp-style transcript: your messages on the right, AutoGAD's on the left (Markdown rendered —
headings, tables, code, links), system notes centred. Type a prompt and press **Enter**
(Shift+Enter = newline). The top bar shows the active drawing, an **Auto-approve** toggle, the
**effort** selector and the Key / Settings / Memory / Reset buttons; the status line shows
*Thinking…* / *Calling query_entities…* while a turn runs.

Examples:
- "Calculate the panel load, design current, and breaker per outgoing line."
- "How many VPD projectors and SKR linear fixtures are installed?"
- "Replace the project code К2.АХП-2.2025 with К2.АХП-3.2025 everywhere." *(confirmation dialog)*
- "Remember that I always size cables for 380 V and cos φ 0.95."

## Drawing by prompt and from images

Describe what you want and the AI draws it in model space, in the drawing's units, with layers,
dimensions and labels, after one confirmation dialog that lists the batch. It computes every
coordinate itself, defines blocks for repeated symbols and can then edit by handle (`modify`) or work
on what you have selected (`get_selection`). Examples:

- "Нарисуй план помещения 6000×4000 мм, стены 200, дверь 900 в левой стене, окно 1500 в правой, размеры."
- "Сделай блок светильника SKR-2: прямоугольник 1000×28 с осевой линией, атрибут ПОЗ."
- "Расставь 6 таких светильников по стене с шагом 1200 начиная от точки 500,300."
- "Выдели линии - поверни их на 15° вокруг центра и скопируй на 2000 вправо."

**Images.** Attach one with the 📎 button, Ctrl+V or by dropping a file on the input (up to 6 per
message; they are downscaled to 1568 px before sending). What happens next depends on the image:

- a sketch or plan **with dimensions** - the model reads the numbers and redraws the geometry exactly;
- a photo, logo, scan **without usable dimensions** - `trace_image` vectorises it *locally* into polylines
  (auto / sketch / edges modes, Otsu thresholding, skeletonisation, Douglas-Peucker simplification),
  scaled to the width you give; the AI can then clean up, dimension or annotate the result.

The `AUTOGADTRACE` command shows a live preview while you tune
the mode, threshold, blur, simplification and minimum length, then inserts the polylines at a picked
point on a layer of your choice - or sends the image plus a prompt to the chat. Older images are
dropped from the conversation after two further image turns to save tokens; `list_images` /
`trace_image` still see every image attached in the session.

Limits worth knowing: the tracer gives you what is in the pixels (perspective, shading and paper
texture included), not a corrected drawing; the AI's redraw is only as accurate as the dimensions it
can read; neither replaces a survey.

## Tables, Excel and files

Everything here is done by the AI through general-purpose tools - you describe the table, it decides
the columns. Nothing is tied to one document type.

**Out of the drawing**

- `export_table` writes an `.xlsx` (bold frozen header, borders, numbers as numbers, optional bold
  group rows) or a `.csv` (semicolon, UTF-8 with BOM - opens correctly in Russian Excel). With no path
  the usual Save dialog opens next to the DWG. An existing drawing table is exported 1:1 by handle,
  without the model retyping it.
- Quantities come from `get_block_inventory` (counts; `attributes=true` splits a block by its attribute
  values), `get_lengths` (total curve length per layer - cables, pipes, trays; whole model or just the
  current selection), `get_tables` and `query_entities`.

**Into the chat / drawing**

- 📎 (or Ctrl+V / drag-and-drop) attaches **images, PDF, Excel (`.xlsx`, `.xlsm`), CSV, Word (`.docx`)
  and text files**, up to 6 per message. Spreadsheets and Word files are parsed locally (no Office
  needed) and reach the model as text; big ones are cut and the AI pages through the rest with
  `read_file`, which also opens a file by full path. PDFs are sent as they are, so the model sees the
  pages (scans included) - with an OpenAI-compatible provider this needs a server that accepts PDF
  `file` parts (OpenAI and OpenRouter do). Old binary `.xls` / `.doc` are refused with a hint to re-save.
- `create_table` inserts an AutoCAD table from rows the AI composed **or straight from an attached /
  on-disk `.xlsx` / `.csv`** (`from_file` - no tokens spent on the cells).

**Tables and data links in the drawing**

- `get_tables` lists the tables of model space and every layout (handle, position, size, data link) and
  returns one table in full by handle: cells, column widths, merged ranges.
- `edit_table` - set cells, fill a block of rows (the table grows), insert / delete rows and columns,
  column widths, text height - one confirmation per batch.
- `get_data_links` shows every DATALINK with its Excel file / sheet / range, whether the file still
  exists and which tables use it; `link_table` inserts a table linked to an Excel file (needs Microsoft
  Excel, like AutoCAD's own DATALINK); `update_data_links` refreshes linked tables from the file or
  writes drawing edits back to it. Linked cells are read-only in AutoCAD - the AI edits the source.

Examples: "Собери спецификацию по чертежу, кабель по слоям с запасом 10 %, сохрани в Excel." ·
"Вот ведомость от поставщика (📎 xlsx) - сверь количества с чертежом." · "Вставь этот лист Excel
таблицей рядом с рамкой." · "В таблице на листе А3 замени поз. 5 на ВВГнг-LS 5х10 и добавь строку
в конец." · "Какие связи данных в чертеже и не потерялись ли файлы?"

## API key and provider

AutoGAD talks to one of two kinds of API: **Anthropic** (Claude, the default) or any
**OpenAI-compatible** endpoint — OpenAI itself (`https://api.openai.com/v1`), OpenRouter
(`https://openrouter.ai/api/v1`, model ids like `anthropic/claude-opus-4.8`) or a local server. Pick
the provider in the key dialog or in Settings; both keys can be stored, so switching is just a
setting. A key is needed once per Windows user. Set or change it any time:

- inside AutoCAD: **AutoGAD → Settings** / `AUTOGADSET` / the **Settings** button — pick the provider,
  enter the key and model, then choose *Test*. This checks the API root and looks up the
  selected model without sending a generation request. For compatible servers it also checks
  advertised tool support where available. *Save* repeats the check for changed settings.
  If a private server hides its catalog you may save unverified settings after a warning.
  A successful lookup cannot guarantee generation permission or credit.
- during install (`AutoGADSetup.exe` asks; `install.ps1` prompts);
- `install.ps1 -SetKey`;
- or the `ANTHROPIC_API_KEY` / `OPENAI_API_KEY` environment variables (used when nothing is stored).

It is stored DPAPI-encrypted for the current Windows user in `%APPDATA%\AutoGAD\config.json`
(`apiKeyEnc`); a plain `apiKey` field written by hand is encrypted on first load. A changed key takes
effect on the next question — no AutoCAD restart. DPAPI ties the blob to your account: copying
`config.json` to another machine won't carry the key over.

## Settings

**AutoGAD → Settings** (`AUTOGADSET`), stored in `%APPDATA%\AutoGAD\config.json`:

```json
{ "provider": "anthropic",
  "apiKeyEnc": "AQAAANCMnd8B…", "model": "claude-opus-5",
  "openaiApiKeyEnc": "", "openaiModel": "gpt-5", "openaiBaseUrl": "https://api.openai.com/v1",
  "openaiPrices": { "deepseek-flash": { "in": 0.14, "out": 0.28, "cached": 0.014 } },
  "maxTokens": 16000, "effort": "high", "fallbacks": true, "autoApprove": false,
  "stream": true, "telemetry": true, "telemetryUrl": "",
  "mcp": false, "mcpPort": 7711, "mcpToken": "…" }
```

- **provider** — `anthropic` or `openai` (any OpenAI-compatible Chat Completions API).
- **model** — the Anthropic model (`claude-opus-5`, `claude-fable-5`, `claude-sonnet-5`, …).
- **openaiModel / openaiBaseUrl** — model id and endpoint for the OpenAI-compatible provider
  (`gpt-5` at `https://api.openai.com/v1`, or e.g. `anthropic/claude-opus-4.8` at `https://openrouter.ai/api/v1`).
  The Anthropic endpoint is fixed, so editing the base URL in the dialogs (or entering a custom URL with a
  non-`sk-ant-` key in the installer / AUTOGADKEY) switches the provider to OpenAI-compatible automatically.
- **openaiPrices** — list prices of OpenAI-compatible models the plugin does not know, in US dollars per
  million tokens (input, output, cached input), entered in the Settings dialog for the model shown in the
  Model box. The footer under each answer then shows the money spent this turn and this session instead of
  *cost n/a*. OpenAI and Anthropic models have built-in prices; OpenRouter reports the real cost itself.
- **effort** — `low` / `medium` / `high` / `xhigh` / `max`; the effort menu in the palette changes it too.
  For OpenAI-compatible APIs it is sent as `reasoning_effort` (low / medium / high) and dropped
  automatically if the server rejects it.
- **maxTokens** — max output tokens per API call (1,024 – 128,000).
- **fallbacks** — server-side refusal fallback: if a safety classifier declines, the request is re-run
  on the recommended substitute model instead of failing (the answer notes *served by fallback model*).
- **autoApprove** — no confirmation dialogs for write tools. *Allow all this session* in the dialog is
  the temporary variant (until AutoCAD closes) and does not change the saved setting.
- **stream** — OpenAI-compatible replies are read as a stream, so a long answer is not cut off by a
  proxy that drops silent connections, and a slow local model may take as long as it keeps producing
  (only 10 minutes of silence end a request). A server that refuses streaming is retried without it;
  set `false` (config file only) to always ask for the reply in one piece.
- **mcp / mcpPort / mcpToken** — the local MCP server for external agents (see below). The token is
  generated on first run and is the only secret a client needs.

## Memory

**AutoGAD → Memory** (`AUTOGADMEM`) lists notes with their ids and lets you delete or clear them.
Files live in `%APPDATA%\AutoGAD\memory\` (`user.json`, `drawings\<fingerprint-hash>.json`) as
plain JSON. Claude decides what to save (it is prompted to be proactive: describe a new drawing the
first time, record decisions after analyses/edits, note your preferences and corrections); you can
also just say *"remember that …"* or *"forget that …"*. Limits: 200 entries per store, 2,000 chars
per note, identical text updates the existing note.

## Claude Code and other MCP clients

AutoGAD can also be driven from outside AutoCAD: it runs a local **MCP server** (Model Context
Protocol, Streamable HTTP transport) that exposes every chat tool plus `list_drawings`,
`open_drawing` and `save_drawing`. A compatible MCP client can then draw, query, build tables and
save `.dwg`/`.dxf` in the AutoCAD that is running on the same PC, and verify what it produced.

1. **Settings → Local MCP server** (or `"mcp": true` in `config.json`), save. The command line
   prints `MCP server listening on http://127.0.0.1:7711/mcp`.
2. In your MCP client, use the displayed URL and the `mcpToken` from `config.json` as the bearer token.
   For Claude Code, type `AUTOGADMCP` at the AutoCAD command line to print and copy the registration command.
   ```
   claude mcp add --transport http autogad http://127.0.0.1:7711/mcp --header "Authorization: Bearer <token>"
   ```
   Paste it into a terminal once. `claude mcp remove autogad` undoes it.
3. In Claude Code, `/mcp` shows `autogad` connected. Ask for things like *"open C:\work\plan.dxf in
   AutoCAD and list its layers"* or *"draw a 6 × 4 m room with a door on the active drawing, then
   save it as room.dxf"*. The tools act on the **active** drawing of the running AutoCAD.

### Visual editing

**On by default.** To turn it off, open **Settings** (`AUTOGADSET`), clear
**Visual editing** under **Local MCP server** and save. AutoGAD respects a saved
`visualEditing` value when upgrading. It tells new MCP clients during connection
and reminds connected clients in tool replies while the option is on.

The pointer visits objects returned by `query_entities` and `get_selection` at about
95 ms per object, plus processing time. Use `handle` to inspect one object or filter
by layer or type. Visual queries return up to 48 objects per page. Pass `next_offset`
back as `offset` to continue. Selection reads keep their 200-object limit.

For `draw` and `modify`, AutoGAD asks agents to work one object at a time. If an agent
still sends several objects together, AutoGAD commits each entity or handle separately
with about 145 ms between steps. Requests over 48 are refused before editing.
Approval still covers the submitted request. Switching drawings or turning the option
off stops subsequent steps. **Completed changes remain** and may require multiple Undos.

For a change like “make the furniture blue”, the agent is asked to use individual
object colors. Changing a layer itself updates all inheriting objects together.
AutoGAD can trace the layer's members afterward, using block bounds for furniture.
Native commands, global replacements and specialized tools such as image tracing
retain their own transaction behavior. Edits outside AutoGAD's MCP server have no
agent pointer.

### Working with multiple agents

Connect each agent to the same local MCP server. As soon as an authenticated client initializes
a session, a **Connected** badge shows its name and color, even before a drawing is open.
With a drawing open, the AutoCAD command line also logs the connection. The waiting notice
clears on the first tool call, session close or after two minutes. This timeout only clears the
notice. It leaves the session available. Clients that skip initialization appear on their first call.

Each agent has a colored pointer in the drawing. Watch it follow lines, polyline segments,
arcs and circles, or point to a text edit, block or table. Its label shows the agent, object
type, handle and position in the batch. The overlay leaves the mouse free and works with the
chat palette closed. It adds no drawing objects.

With visual editing off, AutoGAD requests intermediate redraws as it writes. After the batch commits, the pointer
traces the captured geometry in order, even when AutoCAD displayed the whole batch at once.
The agent can keep working during playback. Large batches play faster and may skip details.
Native commands show a trace of surviving objects detected after a successful command.
Switching drawings clears the pointers. The upper-left badges still show connections,
queued tasks, off-screen work and results. Results disappear after 12 seconds.

Separate MCP sessions get distinct colors automatically, even for two copies of Codex.
If agents share a connection, give each one a short, consistent `agent_name` on every tool call,
such as `Walls` and `Lighting`. Clients can also send the `X-AutoGAD-Agent` HTTP header.
The tool argument takes precedence. Unnamed clients without a session share a single badge.
Names are supplied by clients and are only display labels. Check the actual edit in the approval dialog.

Agents can plan and send requests in parallel. AutoCAD runs tools in order on its main thread,
with room for eight calls including the active one. Give agents separate tasks and check current
geometry before editing the same objects. Each call sees the changes made by earlier calls.
The queue provides no object reservations or conflict resolution.

### Connection and execution details

- **Loopback only, token required.** The server binds to 127.0.0.1, every request must carry the
  bearer token from `config.json` (`mcpToken`, generated on first run), and requests with an
  `Origin` header are refused, so a web page cannot reach it. Delete `mcpToken` from the file to
  get a new one (then register again).
- **The same confirmation setting.** Write tools, including `save_drawing`, pop *AutoGAD wants to: …*
  unless Auto-approve is on; a declined call returns *User declined* to the client.
  Every call is logged on the command line (`AutoGAD MCP: draw ok (120 ms)`).
- **Drawing changes.** A queued edit is rejected if the active drawing differs when it starts.
  After a switch, check `list_drawings` or `get_context` before editing. The server remembers
  the last drawing for up to eight recent agent identities. Opening a file changes the active
  drawing for everyone.
- **Queue limits.** A full queue rejects new calls. Each call has 10 seconds to start, including
  time spent waiting for other agents. Expired calls cannot start later. Session clients can
  cancel queued requests with `notifications/cancelled`. A running tool keeps its turn through
  confirmation and completion. Palette chat and MCP tools still exclude each other.
- **Diagnostics without the UI thread.** The authenticated JSON-RPC method `autogad/status`
  returns the plugin version, active agent and tool, queue count, elapsed milliseconds and
  whether dispatch is pending.
  After a client timeout, inspect this status and the drawing before repeating a write.
- **Memory is shared** with the chat: `remember` / `forget` from Claude Code write the same notes.
- `mcpPort` in `config.json` changes the port (default 7711); if it is busy the command line says so
  at start-up and `AUTOGADMCP` shows the reason.

The server is written by hand on a `TcpListener` (`McpServer.cs`): `HttpListener` would need a URL
reservation and the official MCP SDK would pull the ASP.NET hosting stack into the AutoCAD process.
It answers `initialize`, `ping`, `tools/list` and `tools/call` with plain JSON (no SSE or batches).
Clients should return the [MCP session ID](https://modelcontextprotocol.io/specification/2025-06-18/basic/transports#session-management)
from `initialize` in the `Mcp-Session-Id` header. HTTP DELETE ends a session. Reinitialize after
an expired session returns HTTP 404. Direct requests without a session are still supported.

## Chat history

Transcripts are saved per drawing in `%APPDATA%\AutoGAD\history\` (the last 40 lines are restored
when the palette opens; a short excerpt of the last 16 lines is given to Claude for continuity).
Recycling: 400 entries / 400 KB per file, files idle for 180 days deleted, folder capped at 25 MB.
**Memory → Clear chat history** deletes the current drawing's file.

## Usage telemetry (on by default, opt-out)

**Settings → Collect anonymous usage data** (`"telemetry"` in `config.json`). Each turn sends:
provider / model / effort, token counts (input / output / cache, per API call), API and tool latencies,
how long a tool held AutoCAD's UI thread (hang ≥ 2 s; time you spend in a confirmation, Save dialog or
point prompt is not counted), process CPU time and memory growth per tool, error class,
plugin / AutoCAD / OS versions, entity count of the drawing, how many attachments of which kind - keyed
by a random `installId`. Never sent: prompts, answers, tool arguments or results, file / layer / block
names, drawing contents, attached files, the API key.
Diagnostics include the endpoint category (such as local or custom), request stage, retry count,
failed request duration, issue category and command family. They exclude endpoint addresses,
provider error text and command arguments. The dashboard separates turns that reached a final
reply after a tool error from failed turns. Always inspect the drawing after an uncertain command.

Events that fail to send are spooled in `%APPDATA%\AutoGAD\telemetry\` (≤ 512 KB) and retried. A turn
that dies with the AutoCAD process (crash, out of memory, reboot) is reported on the next start as a
turn with a `ProcessDied` error. The palette says so once per session in its welcome line.

> **Anonymous usage statistics.** With the same switch on, the plugin also sends a random install id,
> its version, OS version and which features are used (event names and counts: first run, session,
> turn, settings saved, memory note saved) to dobrovolskiy.com so I can see what to improve. It never
> sends file names, file contents, prompts, answers, or anything typed. Turn it off with
> **Settings → Collect anonymous usage data**, or set `"enabled": false` in
> `%APPDATA%\AutoGAD\metrics.json`, or set the environment variable `DM_DISABLE=1`.

The family dashboard at **https://autocad.dobrovolskiy.com/** shows usage and error classes across all five plugins. Select **AutoGAD** to inspect this plugin. Existing installations and anonymous IDs carry forward. The server and deployment scripts live in [GAD](../GAD/README.md). A custom collector can still be set with `telemetryUrl`.

## How it feeds AI (architecture)

- **System prompt, in cache order:** persona → compact drawing snapshot (**prompt-cached** with
  `cache_control`) → memory notes → recent-history excerpt. A second cache breakpoint sits on the
  last message, so each tool-use iteration re-reads the growing conversation from cache.
- **Loop:** manual tool-use loop (max 40 iterations), adaptive thinking, `output_config.effort`,
  `fallbacks: "default"`; tool results over 14,000 chars are truncated, and results from earlier
  turns are shrunk to 600 chars before each new turn. `refusal` and `max_tokens` stop reasons are
  reported in the answer. Raw `HttpClient` to `/v1/messages` (no NuGet — avoids AutoCAD assembly
  load conflicts).
- **Per-drawing conversation:** each open document keeps its own message history; closing the
  drawing drops it. Tools run on AutoCAD's main thread; writes go through `ExecuteInCommandContextAsync`.

## Signing (MSI / installer)

```
pwsh -File sign.ps1 -Thumbprint 1A2B3C...    # cert from your certificate store
pwsh -File sign.ps1 -PfxFile cert.pfx        # or a .pfx (prompts for the password)
pwsh -File sign.ps1 -Path dist\AutoGADSetup.exe
```

`sign.ps1` finds `signtool.exe` (or downloads it from the Windows SDK BuildTools NuGet package into
`tools\`, ~21 MB, no admin), signs SHA-256 with an RFC-3161 timestamp, then verifies with `/pa`.
A self-signed certificate does not remove the SmartScreen warning for end users — that needs an OV/EV
certificate from a CA (hardware token / cloud HSM since 2023; EV gets reputation immediately).

> WiX **v5** is used for the MSI on purpose: v6+ requires accepting the Open Source Maintenance Fee
> EULA, a paid licence for commercial use.

## Troubleshooting

- *No AutoGAD ribbon tab / `Unknown command "AUTOGAD"`* after the per-user installer — start
  AutoCAD once if it was never run under this Windows account (the installer registers under
  existing `HKCU\Software\Autodesk\AutoCAD\R25.x\<product>` profiles — R25.0 is AutoCAD 2025,
  R25.1 is 2026), then reinstall. Or load once
  with `NETLOAD` → `%APPDATA%\AutoGAD\bin\AutoGAD.dll` and run `AUTOGADVER`.
- Same symptom after the **MSI** — almost always `APPAUTOLOAD`: if it reports `0`, enter `14` on the
  AutoCAD command line and restart (the autoloader is off, so *no* bundle can load). Also check that
  `SECURELOAD` is not `2` and that a stale dev/per-user install isn't also present.
- *"No API key set"* — AutoGAD → Settings (`AUTOGADSET`), paste the key, Save.
- **Error:** in the chat — the first lines say what is wrong and which button fixes it (a model id the
  service does not have, a base URL that is not an API, a key that belongs to another service, no
  credits, a conversation too large for the model…); the quoted line below is the server's own reply.
  Key, base URL and model id must come from the same service: `gpt-5` at `https://api.openai.com/v1`
  with an OpenAI key, `openai/gpt-5` at `https://openrouter.ai/api/v1` with an `sk-or-…` key,
  `http://localhost:1234/v1` for LM Studio, `http://localhost:11434/v1` for Ollama.
- The ribbon tab disappears after switching workspaces — it is re-created automatically on the next
  idle tick; if not, run any AutoGAD command.
- Edits Claude made can be undone with normal **Undo** (each tool call is one transaction).

## Files

| File | Role |
|---|---|
| `AutoGadApp.cs` | Commands, palette, ribbon/menu creation on load |
| `RibbonUi.cs` | AutoGAD ribbon tab (AdWindows) + COM pull-down menu |
| `ChatControl.cs` | WhatsApp-style chat UI (WebBrowser transcript, toolbar, input) |
| `Markdown.cs` | Small Markdown → HTML renderer for the bubbles |
| `Agent.cs` | Tool-use loop, per-drawing conversation, cost metrics, history compaction |
| `ClaudeClient.cs` | Raw HTTP client for `/v1/messages` (cache breakpoints, fallbacks) |
| `LlmClient.cs` | OpenAI-compatible Chat Completions client (streaming, per-server adaptation), key check, history repair |
| `LlmErrors.cs` | Turns API / network failures into an explanation the user can act on |
| `AgentTools.cs` | Tool schemas + execution (reads + gated writes + remember/forget) |
| `McpServer.cs` | Local MCP server (Streamable HTTP on a `TcpListener`, loopback + bearer token) so Claude Code can use the tools; `open_drawing` / `save_drawing` / `list_drawings` |
| `TableTools.cs` | Excel / CSV export, `read_file`, drawing tables (read / create / edit), data links, `get_lengths` |
| `Documents.cs` | Local readers for attached files (Excel via `Xlsx`, Word, CSV / text) + the session's document store |
| `Xlsx.cs` | Dependency-free `.xlsx` writer and reader |
| `Telemetry.cs` | Anonymous per-turn usage metrics → autocad.dobrovolskiy.com (queue, spool, crashed-turn marker) |
| `Dm.cs` | Vendored `dm` metrics SDK (first run / session / feature counts → dobrovolskiy.com) |
| `deploy-server.ps1` | Calls the family collector deployment in the sibling GAD checkout |
| `Dpi.cs` | Scales the code-built dialogs to the Windows display scale (125-200 %) |
| `Approval.cs` | Confirmation dialog: Allow / Allow all this session / Deny; auto-approve gate |
| `SettingsForm.cs` | `AUTOGADSET` dialog: provider, API key (test / replace / remove), model, base URL, price, effort, limits, MCP |
| `MemoryForm.cs` | `AUTOGADMEM` dialog |
| `Config.cs` | `config.json` loader/saver, key migration, installer key hand-off, env fallback |
| `Memory.cs` | Per-drawing and per-user note stores |
| `History.cs` | Per-drawing chat transcripts with recycling |
| `CadJson.cs` | Compact context builder + live-DB read helpers |
| `DataProtection.cs` | DPAPI encrypt/decrypt for the stored API key |
| `ExportCommand.cs` | `GADEXPORT` full JSON exporter |
| `Installer.iss` / `make_installer.bat` / `version.txt` | Per-user Inno Setup installer and its one-click build |
| `install.ps1` | Dev install: build, register, key management, uninstall |
| `make.cmd` / `build-msi.ps1` / `installer/AutoGAD.wxs` / `bundle/PackageContents.xml` | Per-machine MSI (WiX v5, Autodesk bundle) |
| `sign.ps1` | Signs + timestamps an MSI/EXE; fetches `signtool` if missing |
| `NuGet.config` | Pins nuget.org (the machine-level config lists a source that doesn't exist) |

Building needs a .NET SDK (`net8.0-windows`, the runtime of AutoCAD 2025 and 2026; a .NET 9 SDK
builds it fine). The project references `acmgd`, `acdbmgd`, `accoremgd`, `AcWindows` and `AdWindows`
with `Private=false` from the oldest installed release under `C:\Program Files\Autodesk\AutoCAD 2025`,
`… 2026`, `… 2027` (override with `dotnet build -p:AcadDir="…"`). All R25.x releases share one
binary-compatible .NET 8 API, so a single `AutoGAD.dll` loads in AutoCAD 2025 and 2026 alike.

## Notes / current limits

- Responses are non-streaming (each API turn is shown when it completes; tool calls appear as they run).
- The API key is DPAPI-encrypted at rest, but any code running as your Windows user can decrypt it —
  it protects against copied files and casual snooping, not against local malware.
- Cost figures are estimates from list prices; the Anthropic console is authoritative.

## License

AGPL-3.0-or-later. Copyright (C) 2026 Dmitriy Dobrovolskiy. See `LICENSE`; every source file carries an SPDX header.

## Reliability and error reports (1.0.22)

The chat's Send button becomes Stop during a request. Stop cancels the network request and prevents
further tool calls; a native CAD operation already running must finish before the UI can respond.
OpenAI-compatible requests have a ten-minute total deadline, including streamed keep-alives and
parameter-adaptation attempts. Anthropic requests retain their ten-minute timeout and now accept Stop.

Tool failures and partial results are shown directly in chat with recovery instructions. API failures
include a report identifier, UTC time, plugin/provider/model context, exception details and inner errors.
Use the chat context menu's Copy all command to share a report. Configured credentials and common secret
formats are redacted; review local paths and server details before sharing. Detailed reports remain in
local chat history; telemetry receives the exception class or HTTP status and tool outcomes.
When an existing crash marker is available, the next session explains the interrupted request.

run_command rejects AutoLISP, script launchers, control characters and oversized command strings.
Use structured tools for geometry, or execute a reviewed script manually. Native AutoCAD operations
cannot be forcibly cancelled safely: the command watchdog reports an exceeded budget when control
returns, and sends Esc for a still-active command. New block definitions no longer regenerate the
whole drawing; replacement definitions still regenerate existing instances.

Regression checks: `dotnet run --project tests/Regression.csproj -c Release`.

## Shared development

Consult the [GAD runtime and synchronization workflow](../GAD/README.md) when changing providers, telemetry or another reusable controller.
